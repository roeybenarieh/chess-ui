using System;
using System.Collections.Generic;
using System.Data.Odbc;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace chess_air_Server
{
    class DBH
    {
        private static readonly String connectionString = build_connection_string();

        // Every query opens its own connection. Each client is served on its own thread, and a shared
        // connection/command let one client's query run with another client's SQL (wrong user id, "already open").
        private static OdbcConnection Open()
        {
            OdbcConnection connection = new OdbcConnection(connectionString);
            connection.Open();
            return connection;
        }
        private static object Scalar(string stm)
        {
            using (OdbcConnection connection = Open())
            using (OdbcCommand cmd = new OdbcCommand(stm, connection))
                return cmd.ExecuteScalar();
        }
        private static int Execute(string stm)
        {
            using (OdbcConnection connection = Open())
            using (OdbcCommand cmd = new OdbcCommand(stm, connection))
                return cmd.ExecuteNonQuery();
        }

        // Idempotent migration: init.sql runs only for new PostgreSQL volumes.
        // Older installations may already have administrator-provisioned functions.
        // Only install missing ones; never replace an existing function or its grants.
        internal static void InitializeAuthenticationFunctions()
        {
            Execute(@"
                DO $migration$
                BEGIN
                    IF NOT EXISTS (
                        SELECT 1 FROM pg_catalog.pg_proc p
                        JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
                        WHERE n.nspname = 'public' AND p.proname = 'check_login' AND p.pronargs = 2
                    ) THEN
                        EXECUTE $create$
                            CREATE FUNCTION public.check_login(p_username text, p_password text)
                            RETURNS integer LANGUAGE sql SECURITY DEFINER
                            SET search_path = pg_catalog, public
                            AS $body$
                                SELECT COALESCE(
                                    (SELECT MIN(id) FROM public.users
                                     WHERE username = p_username AND password = p_password
                                     HAVING COUNT(*) = 1), -1)
                            $body$
                        $create$;
                        REVOKE ALL ON FUNCTION public.check_login(text, text) FROM PUBLIC;
                    END IF;
                    IF NOT EXISTS (
                        SELECT 1 FROM pg_catalog.pg_proc p
                        JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
                        WHERE n.nspname = 'public' AND p.proname = 'set_password' AND p.pronargs = 2
                    ) THEN
                        EXECUTE $create$
                            CREATE FUNCTION public.set_password(p_username text, p_password text)
                            RETURNS integer LANGUAGE plpgsql SECURITY DEFINER
                            SET search_path = pg_catalog, public
                            AS $body$
                            DECLARE affected integer;
                            BEGIN
                                UPDATE public.users SET password = p_password, change_password = CURRENT_DATE
                                WHERE username = p_username;
                                GET DIAGNOSTICS affected = ROW_COUNT;
                                RETURN affected;
                            END;
                            $body$
                        $create$;
                        REVOKE ALL ON FUNCTION public.set_password(text, text) FROM PUBLIC;
                    END IF;
                END
                $migration$");
        }

        internal static void InitializeRememberedLogins()
        {
            // Avoid CREATE IF NOT EXISTS on every start: PostgreSQL still checks
            // schema CREATE permissions even when the table already exists.
            if (Convert.ToInt32(Scalar("SELECT CASE WHEN to_regclass('public.remembered_logins') IS NULL THEN 1 ELSE 0 END")) == 1)
                Execute(@"CREATE TABLE IF NOT EXISTS public.remembered_logins (
                    token_hash VARCHAR(64) PRIMARY KEY,
                    user_id INTEGER NOT NULL REFERENCES public.users(id) ON DELETE CASCADE,
                    expires_at TIMESTAMP WITH TIME ZONE NOT NULL
                )");
            if (Convert.ToInt32(Scalar("SELECT CASE WHEN to_regclass('public.remembered_logins_expiry_idx') IS NULL THEN 1 ELSE 0 END")) == 1)
                Execute("CREATE INDEX IF NOT EXISTS remembered_logins_expiry_idx ON public.remembered_logins (expires_at)");
            if (Convert.ToInt32(Scalar("SELECT CASE WHEN to_regclass('public.remembered_logins_user_idx') IS NULL THEN 1 ELSE 0 END")) == 1)
                Execute("CREATE INDEX IF NOT EXISTS remembered_logins_user_idx ON public.remembered_logins (user_id)");
            Execute("DELETE FROM public.remembered_logins WHERE expires_at <= CURRENT_TIMESTAMP");
        }

        internal static void StoreRememberedLogin(int userId, string token)
        {
            if (!RememberedToken.IsValid(token))
                throw new ArgumentException("Invalid remembered-login token.", "token");
            using (OdbcConnection connection = Open())
            {
                using (OdbcCommand cleanup = new OdbcCommand(
                    "DELETE FROM public.remembered_logins WHERE expires_at <= CURRENT_TIMESTAMP", connection))
                    cleanup.ExecuteNonQuery();
                using (OdbcCommand cmd = new OdbcCommand(
                    @"INSERT INTO public.remembered_logins (token_hash, user_id, expires_at)
                      VALUES (?, ?, CURRENT_TIMESTAMP + (? * INTERVAL '1 day'))", connection))
                {
                    cmd.Parameters.Add("hash", OdbcType.VarChar, 64).Value = RememberedToken.Hash(token);
                    cmd.Parameters.Add("userId", OdbcType.Int).Value = userId;
                    cmd.Parameters.Add("days", OdbcType.Int).Value = RememberedToken.LifetimeDays;
                    cmd.ExecuteNonQuery();
                }
            }
        }

        internal static int FindRememberedUser(string token)
        {
            if (!RememberedToken.IsValid(token))
                return -1;
            using (OdbcConnection connection = Open())
            using (OdbcCommand cmd = new OdbcCommand(
                "SELECT user_id FROM public.remembered_logins WHERE token_hash = ? AND expires_at > CURRENT_TIMESTAMP", connection))
            {
                cmd.Parameters.Add("hash", OdbcType.VarChar, 64).Value = RememberedToken.Hash(token);
                object userId = cmd.ExecuteScalar();
                return userId == null || userId == DBNull.Value ? -1 : Convert.ToInt32(userId);
            }
        }

        internal static void RevokeRememberedLogins(int userId)
        {
            using (OdbcConnection connection = Open())
            using (OdbcCommand cmd = new OdbcCommand("DELETE FROM public.remembered_logins WHERE user_id = ?", connection))
            {
                cmd.Parameters.Add("userId", OdbcType.Int).Value = userId;
                cmd.ExecuteNonQuery();
            }
        }

        //username and password are hashed in the database

        /// <summary>
        /// check if the username and password are correct
        /// </summary>
        /// <param name="username_password"></param>
        /// <returns></returns>
        public static Boolean login(String[] username_password) //if their is a account with that username and password
        {
            for (int i = 0; i < username_password.Length; i++)
                if (checkForSQLInjection(username_password[i]))
                    return false;
            return get_id(username_password) != -1;
        }
        /// <summary>
        /// check if the username and password match an account and return its ID, or -1
        /// </summary>
        /// <param name="username_password"></param>
        /// <returns></returns>
        public static int get_id(String[] username_password) //get the id for future comunication with the DB- PK!
        {
            // the hashes are checked inside the database (check_login): the server never reads the password column
            String stm = "select check_login('" + gethash(username_password[0]) + "', '" + gethash(username_password[1]) + "')";
            return Convert.ToInt32(Scalar(stm));
        }

        /// <summary>
        /// return a string array of all of the latest 15 games from a specific game id
        /// </summary>
        /// <param name="client_id"></param>
        /// <param name="first_game_id"></param>
        internal static string[] getgamesinfo(int client_id, int gameswatched)
        {
            //retrieve the SQL Server instance version
            string stm = @"select * from Games where wplayerid = " + client_id + " or bplayerid = " + client_id + " ORDER BY game_id DESC";

            string[][] tmp = new string[15][];//15 games, for each one 3 peaces of information
            for (int i = 0; i < tmp.Length; i++)
            {
                tmp[i] = new string[4];

            }
            using (OdbcConnection connection = Open())
            using (OdbcCommand cmd = new OdbcCommand(stm, connection))
            using (OdbcDataReader dr = cmd.ExecuteReader())
            //check if there are records
            if (dr.HasRows)
            {
                int count = 0;
                while (count != gameswatched && dr.Read())//getting red of the unwanted games
                {
                    count++;
                }
                count = 0;
                while (count != 15 && dr.Read())//reading the wanted games
                {
                    int gameid = dr.GetInt32(0);
                    var gamedate = dr.GetDateTime(1);
                    int wplayerid = dr.GetInt32(2);
                    int bplayerid = dr.GetInt32(3);

                    tmp[count][0] = gamedate.ToString();
                    tmp[count][1] = wplayerid.ToString();
                    tmp[count][2] = bplayerid.ToString();
                    tmp[count][3] = gameid.ToString();

                    count++;
                }
            }

            string[] result = new string[15];
            for(int i=0; i < tmp.Length; i++)
            {
                if(tmp[i][0] != null)
                    result[i] = tmp[i][3] + "$" + get_nickname(Int32.Parse(tmp[i][1])) + " VS " + get_nickname(Int32.Parse(tmp[i][2])) + " AT " + tmp[i][0];

            }
            return result;
        }

        /// <summary>
        /// gets a game information according to its id
        /// </summary>
        /// <param name="client_id"></param>
        /// <param name="gameid"></param>
        /// <returns></returns>
        public static string[] getgame(int client_id, int gameid)
        {
            String stm = @"select date_time, wplayerid, bplayerid, moves from Games where game_id=" + gameid+ " AND (wplayerid=" + client_id + " OR bplayerid=" + client_id + ")";

            string[] result = new string[4];
            using (OdbcConnection connection = Open())
            using (OdbcCommand cmd = new OdbcCommand(stm, connection))
            using (OdbcDataReader dr = cmd.ExecuteReader())
            //check if there are records
            if (dr.HasRows)
            {
                while (dr.Read())
                {
                    result[0]= dr.GetDateTime(0).ToString();//var gamedate 
                    result[1] = dr.GetInt32(1).ToString();  //int wplayerid
                    result[2] = dr.GetInt32(2).ToString();  //int bplayerid
                    result[3]= dr.GetString(3);             //string moves
                }
            }

            return result;
        }

        /// <summary>
        /// check if the username is already in the database
        /// </summary>
        /// <param name="username"></param>
        /// <returns></returns>
        public static Boolean IsUsernameExist(String username) //if their is a username with that name
        {
            if (checkForSQLInjection(username))
                return false;
            String stm = "select count(username)::int from users where username='" + gethash(username) + "'";
            int count = Convert.ToInt32(Scalar(stm));//Executenonquery();
            if (count >= 1) { return true; }
            else { return false; }
        }
        /// <summary>
        /// gets a player ID and returns it's nickname
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        public static String get_nickname(int id)
        {
            if (id == -1)
                return "AI";
            String stm = "select nickname from users where Id='" + id + "'";
            String nickname = (string)Scalar(stm);
            return nickname;
        }
        
        /// <summary>
        /// check if the email is already in the database
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        public static String get_mail(int id)
        {
            String stm = "select mail from users where Id='" + id + "'";
            String mail = (string)Scalar(stm);
            return mail;
        }
        /// <summary>
        /// get player's ID and return when was the last time he changed password
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        public static string get_last_password_change(int id)
        {
            String stm = "select change_password from users where Id='" + id + "'";
            DateTime datetime = (DateTime)Scalar(stm);
            return datetime.ToShortDateString();
        }

        /// <summary>
        /// update a username's password
        /// </summary>
        /// <param name="username"></param>
        /// <param name="new_password"></param>
        /// <returns></returns>
        public static Boolean change_password(String username, String new_password)
        {
            if (checkForSQLInjection(username) || checkForSQLInjection(new_password))
                return false;
            // Keep the password change and revocation atomic: an old device must not
            // remain trusted if the second database operation fails.
            using (OdbcConnection connection = Open())
            using (OdbcTransaction transaction = connection.BeginTransaction())
            {
                using (OdbcCommand cmd = new OdbcCommand("select set_password(?, ?)", connection, transaction))
                {
                    cmd.Parameters.Add("username", OdbcType.VarChar, 128).Value = gethash(username);
                    cmd.Parameters.Add("password", OdbcType.VarChar, 128).Value = gethash(new_password);
                    if (Convert.ToInt32(cmd.ExecuteScalar()) != 1)
                    {
                        transaction.Rollback();
                        return false;
                    }
                }
                using (OdbcCommand cmd = new OdbcCommand(
                    "DELETE FROM public.remembered_logins WHERE user_id IN (SELECT id FROM users WHERE username = ?)",
                    connection, transaction))
                {
                    cmd.Parameters.Add("username", OdbcType.VarChar, 128).Value = gethash(username);
                    cmd.ExecuteNonQuery();
                }
                transaction.Commit();
                return true;
            }
        }

        /// <summary>
        /// builds the SQL Server connection string from environment variables
        /// </summary>
        /// <returns></returns>
        private static string build_connection_string()
        {
            string host = Environment.GetEnvironmentVariable("DB_HOST") ?? "localhost";
            string port = Environment.GetEnvironmentVariable("DB_PORT") ?? "1433";
            string name = Environment.GetEnvironmentVariable("DB_NAME") ?? "ChessDB";
            string user = Environment.GetEnvironmentVariable("DB_USER") ?? "sa";
            string password = Environment.GetEnvironmentVariable("DB_PASSWORD") ?? "";
            return String.Format(
                "Driver={{PostgreSQL Unicode}};Server={0};Port={1};Database={2};Uid={3};Pwd={4};",
                host, port, name, user, password);
        }

        private static byte[] GetHashbytes(string inputString)
        {
            HashAlgorithm algorithm = SHA512.Create(); ;
            return algorithm.ComputeHash(Encoding.UTF8.GetBytes(inputString));
        }
        /// <summary>
        /// get the hash of a string
        /// </summary>
        /// <param name="inputString"></param>
        /// <returns></returns>
        public static string gethash(string inputString)
        {
            StringBuilder sb = new StringBuilder();
            foreach (byte b in GetHashbytes(inputString))
                sb.Append(b.ToString("X2"));

            return sb.ToString();
        }

        /// <summary>
        /// insert new user data to the database
        /// </summary>
        /// <param name="client_data"></param>
        /// <returns></returns>
        public static Boolean InsertNewUser(String client_data) // inserting client data if he doesnt exist already // return if did the action
        {
            String[] usepass = client_data.Split('&');
            if (!IsUsernameExist(usepass[0]) && usepass.Length >= 2)
            {
                usepass[0] = gethash(usepass[0]);
                usepass[1] = gethash(usepass[1]);
                for (int i = 0; i < usepass.Length; i++)
                {
                    if (usepass[i] == "" || usepass[i] == null)
                    {
                        usepass[i] = "null";
                        if (i == 2)
                            usepass[i] = "'anonymous'";
                    }
                    else // doubling quotes keeps every value inside its string literal (no checkForSQLInjection: it rejects the '@' of every mail address)
                        usepass[i] = "'" + usepass[i].Replace("'", "''") + "'";
                }
                string stm = "insert into users (username,password,nickname,mail,age,country,city) values (" + usepass[0] + "," + usepass[1] + "," + usepass[2] + "," + usepass[3] + "," + usepass[4] + "," + usepass[5] + "," + usepass[6] + ")";

                try
                {
                    Execute(stm);
                    return true;
                }
                catch (Exception) // e.g. a value longer than its column; the client gets "there was a problem in the server"
                {
                    return false;
                }
            }
            return false;
        }

        /// <summary>
        /// inser new game data to the database
        /// </summary>
        /// <param name="white_player_id"></param>
        /// <param name="black_player_id"></param>
        /// <param name="game"></param>
        public static void insert_game(string white_player_id, string black_player_id, string game)
        {
            // the moves text is built from client messages: doubling quotes keeps it inside its string literal
            string stm = String.Format("insert into Games (wplayerid,bplayerid,moves) values ({0},{1},'{2}')", white_player_id, black_player_id, game.Replace("'", "''"));
            Execute(stm);
        }
        /// <summary>
        /// gets a string and check if it contain sql saved statments, if so it might can be sql injection
        /// </summary>
        /// <param name="userInput"></param>
        /// <returns></returns>
        public static Boolean checkForSQLInjection(string userInput)
        {

            bool isSQLInjection = false;

            string[] sqlCheckList = { "--",

                                       ";--",

                                       ";",

                                       "/*",

                                       "*/",

                                        "@@",

                                        "@",

                                        "char",

                                       "nchar",

                                       "varchar",

                                       "nvarchar",

                                       "alter",

                                       "begin",

                                       "cast",

                                       "create",

                                       "cursor",

                                       "declare",

                                       "delete",

                                       "drop",

                                       "end",

                                       "exec",

                                       "execute",

                                       "fetch",

                                            "insert",

                                          "kill",

                                             "select",

                                           "sys",

                                            "sysobjects",

                                            "syscolumns",

                                           "table",

                                           "update"

                                       };

            string CheckString = userInput.Replace("'", "''");

            for (int i = 0; i <= sqlCheckList.Length - 1; i++)
                if ((CheckString.IndexOf(sqlCheckList[i], StringComparison.OrdinalIgnoreCase) >= 0))
                    isSQLInjection = true;

            return isSQLInjection;
        }
    }
}
