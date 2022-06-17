using System;
using System.Data.Odbc;
using chess_air_Server;

// Run only against an empty disposable PostgreSQL database.
class RememberedLoginDbTest
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static void Main()
    {
        string connectionString = String.Format(
            "Driver={{PostgreSQL Unicode}};Server={0};Port={1};Database={2};Uid={3};Pwd={4};",
            Environment.GetEnvironmentVariable("DB_HOST"), Environment.GetEnvironmentVariable("DB_PORT"),
            Environment.GetEnvironmentVariable("DB_NAME"), Environment.GetEnvironmentVariable("DB_USER"),
            Environment.GetEnvironmentVariable("DB_PASSWORD"));
        string first = RememberedToken.Create();
        string second = RememberedToken.Create();
        string other = RememberedToken.Create();

        using (var connection = new OdbcConnection(connectionString))
        {
            connection.Open();
            using (var setup = new OdbcCommand(
                @"CREATE TABLE users (id INTEGER PRIMARY KEY, username TEXT NOT NULL, password TEXT NOT NULL,
                    change_password DATE NOT NULL DEFAULT CURRENT_DATE);", connection))
                setup.ExecuteNonQuery();
            using (var insert = new OdbcCommand(
                "INSERT INTO users (id, username, password) VALUES (1, ?, ?), (2, ?, ?)", connection))
            {
                insert.Parameters.Add("user1", OdbcType.VarChar, 128).Value = DBH.gethash("player1");
                insert.Parameters.Add("password1", OdbcType.VarChar, 128).Value = DBH.gethash("password1");
                insert.Parameters.Add("user2", OdbcType.VarChar, 128).Value = DBH.gethash("player2");
                insert.Parameters.Add("password2", OdbcType.VarChar, 128).Value = DBH.gethash("password2");
                insert.ExecuteNonQuery();
            }
        }

        DBH.InitializeAuthenticationFunctions();
        DBH.InitializeAuthenticationFunctions(); // Existing functions and grants are not replaced.
        DBH.InitializeRememberedLogins();
        Check(DBH.login(new[] { "player1", "password1" }), "A fresh database must support password login.");
        Check(!DBH.login(new[] { "player1", "wrong" }), "Incorrect passwords must be rejected.");
        DBH.StoreRememberedLogin(1, first);
        DBH.StoreRememberedLogin(1, second);
        DBH.StoreRememberedLogin(2, other);
        DBH.InitializeRememberedLogins(); // Existing installations must be migrated without losing sessions.
        Check(DBH.FindRememberedUser(first) == 1, "A valid credential must restore its owner.");
        Check(DBH.FindRememberedUser(other) == 2, "Credentials must stay associated with their owner.");
        Check(DBH.FindRememberedUser("invalid") == -1, "Malformed credentials must be rejected.");
        Check(DBH.FindRememberedUser(RememberedToken.Create()) == -1, "Unknown credentials must be rejected.");

        using (var connection = new OdbcConnection(connectionString))
        {
            connection.Open();
            using (var query = new OdbcCommand(
                "SELECT token_hash, expires_at > CURRENT_TIMESTAMP FROM remembered_logins WHERE user_id = 1", connection))
            using (var reader = query.ExecuteReader())
            {
                Check(reader.Read(), "Credential was not saved.");
                Check(reader.GetString(0) != first && reader.GetString(0) != second,
                      "The database must never contain a raw bearer token.");
                Check(reader.GetBoolean(1), "New credentials must expire in the future.");
            }
            using (var expire = new OdbcCommand(
                "UPDATE remembered_logins SET expires_at = CURRENT_TIMESTAMP - INTERVAL '1 second' WHERE token_hash = ?", connection))
            {
                expire.Parameters.Add("hash", OdbcType.VarChar, 64).Value = RememberedToken.Hash(first);
                expire.ExecuteNonQuery();
            }
        }
        Check(DBH.FindRememberedUser(first) == -1, "Expired credentials must not authenticate.");
        Check(DBH.change_password("player1", "new-password"), "The test password should change.");
        Check(DBH.login(new[] { "player1", "new-password" }), "The changed password must work.");
        Check(!DBH.login(new[] { "player1", "password1" }), "The old password must stop working.");
        Check(DBH.FindRememberedUser(second) == -1, "Changing a password must revoke remembered devices.");
        Check(DBH.FindRememberedUser(other) == 2, "Password changes must not revoke other users' devices.");
        DBH.RevokeRememberedLogins(2);
        Check(DBH.FindRememberedUser(other) == -1, "Signing out must revoke remembered devices.");
        using (var connection = new OdbcConnection(connectionString))
        {
            connection.Open();
            using (var custom = new OdbcCommand(
                "CREATE OR REPLACE FUNCTION public.set_password(p_username text, p_password text) RETURNS INTEGER AS 'SELECT 42' LANGUAGE SQL",
                connection))
                custom.ExecuteNonQuery();
            DBH.InitializeAuthenticationFunctions();
            using (var query = new OdbcCommand("SELECT set_password('user', 'password')", connection))
                Check(Convert.ToInt32(query.ExecuteScalar()) == 42, "Existing authentication functions must not be replaced.");
        }
        Console.WriteLine("Remembered-login database tests passed.");
    }
}
