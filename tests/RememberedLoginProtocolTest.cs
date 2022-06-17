using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using chess_air_Server;

// Uses real TCP sockets and the real database. Run after RememberedLoginDbTest
// against the same disposable database; the test supplies a known challenge
// so no SMTP account or human CAPTCHA is needed.
class RememberedLoginProtocolTest
{
    sealed class Peer : IDisposable
    {
        private readonly TcpClient socket;
        private readonly StreamReader reader;
        private readonly StreamWriter writer;
        private readonly RSACryptoServiceProvider rsa = new RSACryptoServiceProvider(2048);
        public readonly ManageClient ServerClient;

        public Peer()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            socket = new TcpClient();
            socket.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            socket.ReceiveTimeout = 10000;
            ServerClient = new ManageClient(listener.AcceptTcpClient());
            listener.Stop();
            reader = new StreamReader(socket.GetStream(), Encoding.ASCII);
            writer = new StreamWriter(socket.GetStream(), Encoding.ASCII) { AutoFlush = true };
            Send("public key:" + rsa.ToXmlString(false));
            Check(reader.ReadLine().StartsWith("public key:"), "Key exchange failed.");
        }

        public void Send(string message) { writer.Write(message + "\n"); }

        public string Read()
        {
            string line = reader.ReadLine();
            if (line == null) throw new Exception("Connection closed before response.");
            string[] values = line.Split(',');
            byte[] ciphertext = new byte[values.Length];
            for (int i = 0; i < values.Length; i++) ciphertext[i] = Byte.Parse(values[i]);
            return Encoding.Unicode.GetString(rsa.Decrypt(ciphertext, false));
        }

        public void Dispose()
        {
            Send("###quit###");
            socket.Close();
            rsa.Dispose();
        }
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static int Main()
    {
        using (var initial = new Peer())
        {
            initial.ServerClient.client_id = 1;
            // A caller who only knows a password cannot mint a persistent login.
            initial.Send("###remember-device###");
            initial.Send("###remembered-login###bad");
            Check(initial.Read() == "remembered login expired",
                  "An unverified connection must not issue a remembered credential.");

            var type = typeof(ManageClient);
            type.GetField("session_token", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(initial.ServerClient, "test-live-session");
            type.GetField("mailcode", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(initial.ServerClient, "test-code");
            type.GetField("captcha", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(initial.ServerClient, new[] { "pos", "neg", "pos" });
            initial.Send("###mail+capcha###wrong%True%False%True");
            Check(initial.Read() == "code incorect", "A wrong verification code must be rejected.");
            initial.Send("###mail+capcha###test-code%False%False%True");
            Check(initial.Read() == "captcha incorect", "A wrong CAPTCHA must be rejected.");
            initial.Send("###remember-device###");
            initial.Send("###mail+capcha###test-code%True%False%True");
            Check(initial.Read() == "code done",
                  "The credential must not be issued until email and CAPTCHA verification succeeds.");
            initial.Send("###remember-device###");
            string response = initial.Read();
            Check(response.StartsWith("remember:") && response.Length == 73,
                  "A verified user must receive a new credential.");
            string credential = response.Substring("remember:".Length);
            initial.Send("###remember-device###");
            string secondResponse = initial.Read();
            Check(secondResponse.StartsWith("remember:"), "A second credential should be issued.");
            string secondCredential = secondResponse.Substring("remember:".Length);
            Check(credential != secondCredential, "Separate credentials must be unpredictable and distinct.");

            using (var restored = new Peer())
            {
                restored.Send("###remembered-login###" + credential);
                Check(restored.Read().StartsWith("session:"), "Restore must create a fresh live session.");
                Check(restored.Read() == "remembered login done", "A valid credential must restore login.");
                Check(restored.ServerClient.client_id == 1, "Restore selected the wrong user.");
                restored.Send("###forget-remembered###");
                Check(restored.Read() == "remembered logout done", "Logout must revoke remembered logins.");

                using (var afterLogout = new Peer())
                {
                    afterLogout.Send("###remembered-login###" + credential);
                    Check(afterLogout.Read() == "remembered login expired",
                          "A revoked credential must not restore login.");
                }
                using (var secondDevice = new Peer())
                {
                    secondDevice.Send("###remembered-login###" + secondCredential);
                    Check(secondDevice.Read() == "remembered login expired",
                          "Signing out must revoke other remembered devices too.");
                }
            }
        }
        Console.WriteLine("Remembered-login protocol tests passed.");
        return 0;
    }
}
