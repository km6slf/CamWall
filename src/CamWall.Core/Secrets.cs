// CamWall - encryption of stored camera passwords. They must be readable again (they are sent to cameras), so they
// are encrypted with AES-256-GCM under a key kept in data/secret.key:
//   Windows: the key file is itself protected with DPAPI for the account that runs CamWall.
//   Linux / macOS: the key file is readable only by the account that runs CamWall (mode 600).
// Values from CamWall 1.x ("dpapi:...") are still read on Windows when run by the same Windows account.
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace CamWall
{
    public static class Secrets
    {
        static byte[] key;
        static readonly byte[] LegacyEntropy = Encoding.UTF8.GetBytes("CamWall camera password");
        static readonly byte[] KeyEntropy = Encoding.UTF8.GetBytes("CamWall secret key");

        // A key file that can't be read (written by another Windows account, such as an earlier install that ran under a
        // different service account, or copied from another computer) is set aside and a new key made: CamWall still
        // starts, and the camera passwords it protected are asked for again, as after a move from another computer.
        public static void Init(string dataDir, Action<string> log = null)
        {
            string f = Path.Combine(dataDir, "secret.key");
            if (File.Exists(f))
            {
                string why;
                try
                {
                    byte[] raw = File.ReadAllBytes(f);
                    key = OperatingSystem.IsWindows() ? ProtectedData.Unprotect(raw, KeyEntropy, DataProtectionScope.CurrentUser) : raw;
                    if (key.Length == 32) return;
                    why = "it is damaged";
                }
                catch (CryptographicException) { why = "it was written by another Windows account or computer"; }
                string aside = f + ".unreadable-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                File.Move(f, aside);
                if (log != null)
                    log("the key that protects stored camera passwords (secret.key) could not be read, because " + why +
                        ". It was moved to " + Path.GetFileName(aside) + " and a new key made: enter the camera passwords again " +
                        "(Settings > Camera logins, and on a camera's Edit page if it has its own login).");
            }
            key = RandomNumberGenerator.GetBytes(32);
            byte[] stored = OperatingSystem.IsWindows() ? ProtectedData.Protect(key, KeyEntropy, DataProtectionScope.CurrentUser) : key;
            File.WriteAllBytes(f, stored);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(f, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        public static string Protect(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            byte[] plain = Encoding.UTF8.GetBytes(s), nonce = RandomNumberGenerator.GetBytes(12), tag = new byte[16], ct = new byte[plain.Length];
            using (var g = new AesGcm(key, 16)) g.Encrypt(nonce, plain, ct, tag);
            var all = new byte[12 + 16 + ct.Length];
            Buffer.BlockCopy(nonce, 0, all, 0, 12); Buffer.BlockCopy(tag, 0, all, 12, 16); Buffer.BlockCopy(ct, 0, all, 28, ct.Length);
            return "v2:" + Convert.ToBase64String(all);
        }

        // null if it can't be decrypted (copied from another computer or account): the user re-enters it.
        public static string Unprotect(string s)
        {
            if (s == null) return null;
            try
            {
                if (s.StartsWith("v2:"))
                {
                    byte[] all = Convert.FromBase64String(s.Substring(3));
                    byte[] nonce = new byte[12], tag = new byte[16], ct = new byte[all.Length - 28], plain = new byte[all.Length - 28];
                    Buffer.BlockCopy(all, 0, nonce, 0, 12); Buffer.BlockCopy(all, 12, tag, 0, 16); Buffer.BlockCopy(all, 28, ct, 0, ct.Length);
                    using (var g = new AesGcm(key, 16)) g.Decrypt(nonce, ct, tag, plain);
                    return Encoding.UTF8.GetString(plain);
                }
                if (s.StartsWith("dpapi:"))
                {
                    if (!OperatingSystem.IsWindows()) return null;
                    return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(s.Substring(6)), LegacyEntropy, DataProtectionScope.CurrentUser));
                }
                return s;   // stored in plain text (hand-edited file): use as is, encrypted on next save
            }
            catch { return null; }
        }
    }
}
