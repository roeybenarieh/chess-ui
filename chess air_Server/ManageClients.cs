using System;
using chess;
using System.Linq;
using System.Net.Mail;
using System.Text;
using System.Threading.Tasks;
using System.Collections;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Collections.Generic;
using chess_air_Server.types_of_games;
using System.Threading;

namespace chess_air_Server
{
    public class ManageClient
    {
        // Store list of all clients connecting to the server
        // the list is static so all memebers of the chat will be able to obtain list
        // of current connected client
        public static Hashtable AllClients = new Hashtable();

        // information about the client
        public TcpClient _client;
        public string _clientIP;
        private RSA rsa;
        public int client_id; //used in DB
        private String mailcode;
        public Boolean ready_to_play = false;
        private string[] captcha = new string[3];
        public Boolean my_turn = true;
        public types_of_games.Game game;

        // used for sending and reciving data
        private byte[] data;

        /// <summary>
        /// constructor - When the client gets connected to the server the server will create an instance of the ChatClient and pass the TcpClient
        /// </summary>
        /// <param name="client"></param>
        public ManageClient(TcpClient client)
        {
            _client = client;
            // get the ip address of the client to register him with our client list
            _clientIP = client.Client.RemoteEndPoint.ToString();
            session = this;

            // Add the new client to our clients collection
            AllClients.Add(_clientIP, this);

            // Read data from the client async
            data = new byte[_client.ReceiveBufferSize];

            if (MainProgram.Not_spufing(_clientIP))
            {
                Console.WriteLine("new connection");
                MainProgram.Log_new_event("new connection", _clientIP);

                //initialize RSA
                this.rsa = new RSA();

                // BeginRead will begin async read from the NetworkStream
                // This allows the server to remain responsive and continue accepting new connections from other clients
                // When reading complete control will be transfered to the ReviveMessage() function.
                _client.GetStream().BeginRead(data,
                                                 0,
                                                 System.Convert.ToInt32(_client.ReceiveBufferSize),
                                                 ReceiveMessage,
                                                 _client);
            }

        }

        /// <summary>
        /// allow the server to send message to the client
        /// </summary>
        /// <param name="message"></param>
        /// <param name="incripted"></param>
        /// <returns></returns>
        public void SendMessage(string message, bool incripted = true) // send message only to the client.
        {
            if (incripted)
            {
                message = rsa.Encrypt(message);
            }
            //Thread.Sleep(300);
            try
            {
                // '\n' ends every message (the client splits on it: TCP can merge or split writes)
                byte[] bytesToSend = System.Text.Encoding.ASCII.GetBytes(message + "\n");

                // the opponent's thread also sends to this client (1v1), so a whole message is written under the lock
                lock (_client.GetStream())
                {
                    _client.GetStream().Write(bytesToSend, 0, bytesToSend.Length);
                }
            }
            catch (Exception ex)
            {
                //Console.WriteLine(ex.ToString());
                return;
            }
        }
        // bytes read from the client but not handled yet: every message ends with '\n', and TCP may merge or split messages
        private string received = "";
        private const int MaxPendingBytes = 8192;

        // session resume: a logged-in client whose connection drops keeps its login, captcha and game for ResumeGraceSeconds,
        // so a phone that suspends the browser can reconnect to the same session
        public const int ResumeGraceSeconds = 300;
        private static readonly object SessionLock = new object();

        private static readonly Dictionary<string, ManageClient> Sessions = new Dictionary<string, ManageClient>();
        private string session_token;
        private bool verified; // the email code and captcha were passed on this session; game messages need it
        private ManageClient session; // the object that reads this session's socket: this, or the connection it was resumed on
        private bool detached; // the socket was lost and the session is waiting for a resume
        private System.Threading.Timer grace_timer;

        ///<summary>
        /// recieve and handel incomming streem 
        /// Asynchrom
        /// </summary>
        /// <param name="ar">IAsyncResult Interface</param>
        public void ReceiveMessage(IAsyncResult ar) // recieve message only from the client
        {
            int bytesRead;
            try
            {
                // a read started on a socket this object no longer uses (it was resumed on a new one) is stale
                if (!ReferenceEquals(ar.AsyncState, _client))
                    return;

                lock (_client.GetStream())
                {
                    // call EndRead to handle the end of an async read.
                    bytesRead = _client.GetStream().EndRead(ar);
                }
                if (bytesRead < 1) // the client disconnected
                {
                    OnSocketLost(); // the session stays for a resume
                    return;
                }
                received += System.Text.Encoding.ASCII.GetString(data, 0, bytesRead);
                if (received.Length > MaxPendingBytes) // no line end for this long: not a chess client
                {
                    _client.Close();
                    OnSocketLost();
                    return;
                }
                int end;
                while ((end = received.IndexOf('\n')) >= 0)
                {
                    string messageReceived = received.Substring(0, end);
                    received = received.Substring(end + 1);
                    if (messageReceived == "###quit###")
                    {
                        AllClients.Remove(_clientIP);
                        session.EndSession();
                        return;
                    }
                    if (messageReceived.StartsWith("###resume###"))
                        ResumeSession(messageReceived.Remove(0, 12));
                    else
                        session.HandleMessage(messageReceived);
                }
                lock (_client.GetStream())
                {
                    // continue reading form the client
                    _client.GetStream().BeginRead(data, 0, System.Convert.ToInt32(_client.ReceiveBufferSize), ReceiveMessage, _client);
                }
            }
            catch (Exception e)
            {
                OnSocketLost();
                Console.WriteLine(this.client_id.ToString() + " has left: " + e.Message);
            }
        }

        /// <summary>
        /// the socket this object reads was lost: a logged-in session is kept for ResumeGraceSeconds, others are removed
        /// </summary>
        private void OnSocketLost()
        {
            // a socket that a resume already replaced must not detach the session
            if (session._client == _client)
                session.Detach();
        }

        private void Detach()
        {
            lock (SessionLock)
            {
                if (detached)
                    return;
                if (session_token == null) // not logged in: nothing to keep
                {
                    AllClients.Remove(_clientIP);
                    return;
                }
                detached = true;
                grace_timer = new System.Threading.Timer(delegate (object s) { ExpireSession(); }, null, ResumeGraceSeconds * 1000, Timeout.Infinite);
            }
            Console.WriteLine(client_id.ToString() + " connection lost, session kept for resume");
        }

        private void ExpireSession()
        {
            lock (SessionLock)
            {
                if (!detached)
                    return; // the client came back in time
                Sessions.Remove(session_token);
            }
            AllClients.Remove(_clientIP);
            Console.WriteLine(client_id.ToString() + " session expired");
        }

        /// <summary>
        /// the client quit: forget its session
        /// </summary>
        private void EndSession()
        {
            lock (SessionLock)
            {
                if (grace_timer != null)
                {
                    grace_timer.Dispose();
                    grace_timer = null;
                }
                if (session_token != null)
                    Sessions.Remove(session_token);
            }
            AllClients.Remove(_clientIP);
        }

        /// <summary>
        /// the client reconnected with the token it got at login: continue that session on this connection
        /// </summary>
        private void ResumeSession(string token)
        {
            ManageClient old = null;
            lock (SessionLock)
            {
                if (token != null && Sessions.TryGetValue(token, out old))
                    old.Reattach(this);
                else
                    old = null;
            }
            if (old == null)
            {
                SendMessage("resume failed");
                return;
            }
            AllClients.Remove(_clientIP); // this connection now belongs to the old session
            session = old;
            SendMessage("resumed");
        }

        /// <summary>
        /// called under SessionLock: the session continues on the socket and key of a new connection
        /// </summary>
        private void Reattach(ManageClient fresh)
        {
            if (grace_timer != null)
            {
                grace_timer.Dispose();
                grace_timer = null;
            }
            detached = false;
            _client = fresh._client;
            rsa = fresh.rsa;
            received = "";
        }

        // A browser requests this only after the ordinary email/CAPTCHA check.
        // The desktop protocol is unchanged and never receives a remembered credential.
        private void RememberDevice()
        {
            if (!verified)
                return;
            try
            {
                string token = RememberedToken.Create();
                DBH.StoreRememberedLogin(client_id, token);
                SendMessage("remember:" + token);
            }
            catch (Exception)
            {
                // Remembering is optional; an outage must not break the current login.
                SendMessage("remember unavailable");
            }
        }

        private void LoginWithRememberedToken(string token)
        {
            // Never replace a partially or fully authenticated live session.
            if (session_token != null || verified)
                return;
            if (String.IsNullOrEmpty(token))
            {
                SendMessage("remembered login absent");
                return;
            }
            try
            {
                int userId = DBH.FindRememberedUser(token);
                if (userId < 0)
                {
                    SendMessage("remembered login expired");
                    return;
                }

                // A remembered login creates a fresh game session. The persistent
                // credential never becomes the short-lived game reconnect token.
                client_id = userId;
                verified = true;
                session_token = Guid.NewGuid().ToString("N");
                lock (SessionLock) { Sessions[session_token] = this; }
                SendMessage("session:" + session_token);
                SendMessage("remembered login done");
            }
            catch (Exception)
            {
                // Do not delete a valid cookie during a temporary database outage.
                SendMessage("remembered login unavailable");
            }
        }

        private void ForgetRememberedDevices()
        {
            if (!verified)
                return;
            try
            {
                DBH.RevokeRememberedLogins(client_id);
                SendMessage("remembered logout done");
            }
            catch (Exception)
            {
                SendMessage("remembered logout failed");
            }
        }

        /// <summary>
        /// handle one message from the client
        /// </summary>
        /// <param name="messageReceived"></param>
        private void HandleMessage(string messageReceived)
        {
            if (messageReceived.StartsWith("public key:"))
            {
                rsa.setPublicKey(messageReceived.Remove(0, 11));
                Console.WriteLine("RSA initialized at server for the new connection");
                SendMessage("public key:" + rsa.GetPublicKey(), incripted: false);
            }
            else // client still connected
            {
                //messageReceived = rsa.Decrypt(messageReceived);
                // Once a challenge has started, queued login requests must not
                // generate additional codes or send more emails on this session.
                if (messageReceived.StartsWith("###login###") && session_token != null)
                    return;
                // Authentication messages may contain passwords or bearer tokens; do not log them.
                if (messageReceived == "###remember-device###")
                    RememberDevice();
                else if (messageReceived.StartsWith("###remembered-login###"))
                    LoginWithRememberedToken(messageReceived.Substring("###remembered-login###".Length));
                else if (messageReceived == "###forget-remembered###")
                    ForgetRememberedDevices();
                else if (messageReceived.StartsWith("###login###"))// window1- login
                {
                    String userdatatmp = messageReceived.Remove(0, 11);
                    String[] userdata = userdatatmp.Split('&');
                    if (DBH.login(userdata))
                    {
                        this.client_id = DBH.get_id(userdata);
                        this.session_token = Guid.NewGuid().ToString("N");
                        this.verified = false;
                        lock (SessionLock) { Sessions[session_token] = this; }
                        SendMessage("session:" + session_token);
                        var chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
                        var stringChars = new char[10];
                        // cryptographic RNG: System.Random is predictable from its seed
                        using (var rng = new System.Security.Cryptography.RNGCryptoServiceProvider())
                        {
                            var bytes = new byte[stringChars.Length];
                            rng.GetBytes(bytes);
                            for (int i = 0; i < stringChars.Length; i++)
                            {
                                stringChars[i] = chars[bytes[i] % chars.Length];
                            }
                        }
                        this.mailcode = new String(stringChars);
                        if (send_email("chessair - confirmation code", "your confirmation code: \n" + mailcode, DBH.get_mail(this.client_id)) || true)/////////////email doesnt count!!!!!!
                        {
                            SendMessage("login done"); Thread.Sleep(50);
                            for (int i = 0; i < 3; i++)
                            {
                                string[] tmp = MainProgram.Get_random_captcha();
                                captcha[i] = tmp[1];
                                //message += "%" + tmp[0];
                                SendMessage("captcha%" + i + "%" + tmp[0], incripted: false);
                            }
                        }
                        else
                            SendMessage("coudnt send mail");
                    }
                    else
                    {
                        SendMessage("login not done");
                    }
                }
                else if (messageReceived.StartsWith("###mail+capcha###"))// window1- confirm email
                {
                    String message = messageReceived.Remove(0, 17);
                    string[] data = message.Split('%');
                    for (int i = 1; i < data.Length; i++)
                    {
                        if (data[i] == "True")
                            data[i] = "pos";
                        else
                            data[i] = "neg";
                    }
                    bool captchaCorrect = data[1].Equals(captcha[0]) && data[2].Equals(captcha[1]) && data[3].Equals(captcha[2]);
                    if (mailcode.Equals(data[0]) && captchaCorrect)
                    {
                        verified = true;
                        string[] today_date = DateTime.Now.ToString("dd/MM/yyyy").Split('/');
                        string[] last_date = DBH.get_last_password_change(this.client_id).Split('/');
                        if (!today_date[1].Equals(last_date[1]) && false)//every start of a new month new password need to be created.
                            SendMessage("code done - change password");
                        else
                            SendMessage("code done");
                    }
                    else if (!mailcode.Equals(data[0]))
                        SendMessage("code incorect");
                    else
                        SendMessage("captcha incorect");
                }
                //
                else if (messageReceived.StartsWith("###regist###"))// window2- registration
                {
                    String userdatatmp = messageReceived.Remove(0, 12);
                    String[] userdata = userdatatmp.Split('&');

                    if (userdata[0].Length >4 && userdata[1].Length > 4) //making sure the username and password is in the right length
                    {
                        if (!DBH.IsUsernameExist(userdata[0]))
                        {
                            if (DBH.InsertNewUser(userdatatmp))
                            {
                                string message = "your registration completed!";
                                if (send_email("welcome to chessair", message, userdata[3]))
                                {
                                    SendMessage("regist complited"); //was able to create new user and send comfirmation mail
                                }
                                else
                                    SendMessage("regist mail incorrect");
                            }
                            else
                            {
                                SendMessage("there was a problem in the server, please try again later");//coudnt create new user, problem with the database
                            }
                        }
                        else
                        {
                            SendMessage("username already exist!");
                        }
                    }
                }
                else if (messageReceived.StartsWith("###change_password###"))// window3- change password
                {
                    String userdatatmp = messageReceived.Remove(0, 21);
                    String[] userdata = userdatatmp.Split('$');
                    if (userdata[2].Length >4) //the new password is in the correct length
                    {
                        if (DBH.login(userdata))
                        {
                            if (Computediff(userdata[1], userdata[2]) <= 3)
                                SendMessage("bad password");
                            else
                            {
                                if (!userdata[2].Equals(userdata[3]))
                                    SendMessage("repeated password isn't correct");
                                else
                                {
                                    if (DBH.change_password(userdata[0], userdata[2]))
                                        SendMessage("password changed");
                                    else
                                        SendMessage("there is a problemo");
                                }
                            }
                        }
                        else
                        {
                            SendMessage("username or current password are incorect!");
                        }
                    }
                }
                else // window3- game
                {
                    if (!verified) // password alone is not enough: the email code must be confirmed first
                        return;
                    if (messageReceived.StartsWith("###getplayedgames###"))
                    {//gets the last 15 games
                        messageReceived = messageReceived.Remove(0, 20);
                        if(! int.TryParse(messageReceived, out int gameswatched))//if there isnt any id number, use id=1
                        {
                            gameswatched = 0;
                        }
                        //get the 15 latest games from the id (or less ir there arent enough played games

                        string[] gamesinfos = DBH.getgamesinfo(client_id,gameswatched);
                        foreach (string game in gamesinfos)
                            if(game != null)
                            {
                                SendMessage("###gamedata###" + game);
                                Thread.Sleep(100);
                            }
                    }
                    else if (messageReceived.StartsWith("###getgame###")) //id"
                    {//gets the last 15 games
                        messageReceived = messageReceived.Remove(0, 13);
                        //brodcast the whole new game to the client
                        string[] game = DBH.getgame(client_id, Int32.Parse(messageReceived));
                        SendMessage("###start_game###" + DBH.get_nickname(Int32.Parse(game[1])) + "&" + DBH.get_nickname(Int32.Parse(game[2])) + "&" + ((game[1].Equals(client_id.ToString())) ? "white":"black") + "&oldgame");
                        Thread.Sleep(300);
                        foreach (string move in game[3].Split('-'))
                        {//X,Y cordinates of moves
                            SendMessage("###move###" + move);//remove the ',' from the string
                            Thread.Sleep(100);
                        }
                        
                    }
                    else if (messageReceived == "###ready_to_play_vs_friend###")
                    {
                        Boolean search_player = true;
                        if (AllClients.Count > 1)
                        {
                            foreach (DictionaryEntry client in AllClients)
                            {
                                if (search_player)
                                {
                                    if (((ManageClient)(client.Value))._client != this._client && !((ManageClient)(client.Value)).detached && ((ManageClient)(client.Value)).ready_to_play)
                                    {
                                        ((ManageClient)(client.Value)).ready_to_play = false;//
                                        this.ready_to_play = false;// both players cant play right now, they are already in a game
                                        search_player = false;
                                        this.game = new _1v1(((ManageClient)(client.Value)), this);
                                        ((ManageClient)(client.Value)).game = this.game;
                                    }
                                }
                            }
                        }
                        if (search_player == true) // didnt found a opponent to play with
                            ready_to_play = true;
                    }
                    else if (messageReceived.StartsWith("###ready_to_play_vs_ai###"))
                    {
                        this.ready_to_play = false;
                        this.game = new _1vsAI(this);
                    }
                    else if(this.game != null)//in the middle of a game..
                    {
                        if (messageReceived.Equals("###resignation###"))
                        {
                            this.game.ResignationHandler(this);
                        }
                        else if(this.my_turn) //if it is this clients turn
                            this.game.GameMessageHandler(messageReceived);
                    }
                }
            }
        }
        /// <summary>
        /// send message to the client about why the game is over
        /// </summary>
        /// <param name="message"></param>
        public void endgame(string message)
        {
            Thread.Sleep(50);//making sure the client is ready to receive the message
            this.SendMessage("###endgame###"+message);
            this.game = null;
        }
        public TcpClient get_tcp()
        {
            return this._client;
        }
        public string get_nick()
        {
            return DBH.get_nickname(this.client_id);
        }
        public void changeturn()
        {
            my_turn = !my_turn;
        }
        /// <summary>
        /// send email message to the client
        /// </summary>
        /// <param name="subject"></param>
        /// <param name="message"></param>
        /// <param name="reciver_mail"></param>
        /// <returns></returns>
        public Boolean send_email(string subject, string message, string reciver_mail) //return if mail have been sent
        {
            try
            {
                string smtpUser = Environment.GetEnvironmentVariable("SMTP_USER");
                string smtpPassword = Environment.GetEnvironmentVariable("SMTP_PASSWORD");
                string smtpHost = Environment.GetEnvironmentVariable("SMTP_HOST") ?? "smtp.gmail.com";
                int smtpPort = int.Parse(Environment.GetEnvironmentVariable("SMTP_PORT") ?? "587");

                MailMessage fmessage = new MailMessage();
                SmtpClient smtp = new SmtpClient();
                fmessage.From = new MailAddress(smtpUser);
                fmessage.To.Add(new MailAddress(reciver_mail));
                fmessage.Subject = subject;
                fmessage.IsBodyHtml = true; //to make message body as html
                fmessage.Body = message;
                smtp.Port = smtpPort;
                smtp.Host = smtpHost;
                smtp.EnableSsl = true;
                smtp.UseDefaultCredentials = false;
                smtp.Credentials = new NetworkCredential(smtpUser, smtpPassword);
                smtp.DeliveryMethod = SmtpDeliveryMethod.Network;
                smtp.Send(fmessage);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// compute the difference between two strings
        /// </summary>
        /// <param name="s"></param>
        /// <param name="t"></param>
        /// <returns></returns>
        public static int Computediff(string s, string t)
        {
            //LevenshteinDistance - how match characters we need to change in one of the strings to get the second string
            if (string.IsNullOrEmpty(s))
            {
                if (string.IsNullOrEmpty(t))
                    return 0;
                return t.Length;
            }

            if (string.IsNullOrEmpty(t))
            {
                return s.Length;
            }

            int n = s.Length;
            int m = t.Length;
            int[,] d = new int[n + 1, m + 1];

            // initialize the top and right of the table to 0, 1, 2, ...
            for (int i = 0; i <= n; d[i, 0] = i++) ;
            for (int j = 1; j <= m; d[0, j] = j++) ;

            for (int i = 1; i <= n; i++)
            {
                for (int j = 1; j <= m; j++)
                {
                    int cost = (t[j - 1] == s[i - 1]) ? 0 : 1;
                    int min1 = d[i - 1, j] + 1;
                    int min2 = d[i, j - 1] + 1;
                    int min3 = d[i - 1, j - 1] + cost;
                    d[i, j] = Math.Min(Math.Min(min1, min2), min3);
                }
            }
            return d[n, m];
        }

    }
}
