using System;
using System.Security.Cryptography;
using System.Text;

namespace chess_air_Server
{
    // This credential is distinct from the short-lived live-game reconnect token.
    internal static class RememberedToken
    {
        internal const int LifetimeDays = 30;

        internal static string Create()
        {
            byte[] bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(bytes);
            return ToHex(bytes);
        }

        internal static bool IsValid(string token)
        {
            if (token == null || token.Length != 64)
                return false;
            foreach (char c in token)
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                    return false;
            return true;
        }

        internal static string Hash(string token)
        {
            using (var sha = SHA256.Create())
                return ToHex(sha.ComputeHash(Encoding.ASCII.GetBytes(token)));
        }

        private static string ToHex(byte[] bytes)
        {
            var result = new StringBuilder(bytes.Length * 2);
            foreach (byte value in bytes)
                result.Append(value.ToString("x2"));
            return result.ToString();
        }
    }
}
