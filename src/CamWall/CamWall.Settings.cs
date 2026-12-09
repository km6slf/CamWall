// CamWall - settings (data/settings.json), user accounts and login sessions, encryption of stored camera passwords.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace CamWall
{
    public class UserAcct
    {
        public string Name, Role, Salt, Hash, Stamp;   // Stamp changes with the password, which ends old sessions
        public bool Ptz;
        public List<string> Perms;   // add-on permissions for a viewer (admins get all); null = none
    }

    public static partial class Server
    {
        static readonly object SettingsLock = new object();
        static readonly List<UserAcct> Users = new List<UserAcct>();
        static readonly List<Cred> Creds = new List<Cred>();
        static readonly HashSet<string> Ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static volatile bool MeshEnabled = true;
        static volatile bool MeshNodeSeen;   // a mesh node has answered at least once (data/settings.json); the wall shows the node line only then
        static byte[] HmacKey;
        static readonly UserAcct OpenAccess = new UserAcct { Name = "", Role = "admin", Ptz = true };
        const string CookieName = "camwall_session";
        const int SessionDays = 30;

        class Throttle { public int Count; public DateTime Until; }
        static readonly Dictionary<string, Throttle> LoginFails = new Dictionary<string, Throttle>();

        static string SettingsFile { get { return Path.Combine(DataDir, "settings.json"); } }

        // ------------------------------------------------------------ settings file
        // config.json supplies defaults; data/settings.json (written by the Settings page) overrides them.
        static void LoadSettings()
        {
            MeshEnabled = B(Cfg, "meshEnabled", true);
            NodeUrls = L(Cfg, "nodeUrls", new[] { "http://localnode.local.mesh" });
            ExcludePattern = S(Cfg, "excludeHostPattern", "");
            NoPtzPattern = S(Cfg, "noPtzPattern", "");
            GridMs = Clamp(I(Cfg, "gridIntervalMs", 3000), 500, 60000);
            LiveCodec = NormLiveCodec(S(Cfg, "liveCodec", "auto"));

            if (File.Exists(SettingsFile))
            {
                try
                {
                    var d = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(SettingsFile));
                    MeshEnabled = B(d, "meshEnabled", MeshEnabled);
                    MeshNodeSeen = B(d, "meshNodeSeen", false);
                    NodeUrls = L(d, "nodeUrls", NodeUrls.ToArray());
                    ExcludePattern = S(d, "excludeHostPattern", ExcludePattern);
                    NoPtzPattern = S(d, "noPtzPattern", NoPtzPattern);
                    GridMs = Clamp(I(d, "gridIntervalMs", GridMs), 500, 60000);
                    LiveCodec = NormLiveCodec(S(d, "liveCodec", LiveCodec));
                    foreach (var o in Items(d, "cameraLogins"))
                    {
                        string pw = Secrets.Unprotect(S(o, "pass", ""));
                        if (pw == null) Log("could not decrypt the saved password for camera login '" + S(o, "user", "") + "' - re-enter it in Settings");
                        Creds.Add(new Cred(S(o, "user", ""), pw ?? ""));
                    }
                    foreach (var o in Items(d, "users"))
                        Users.Add(new UserAcct { Name = S(o, "name", ""), Role = S(o, "role", "viewer") == "admin" ? "admin" : "viewer",
                                                 Salt = S(o, "salt", ""), Hash = S(o, "hash", ""), Stamp = S(o, "stamp", NewToken(8)), Ptz = B(o, "ptz", false), Perms = L(o, "perms", new string[0]) });
                    foreach (var s in L(d, "ignoredHosts", new string[0])) Ignored.Add(s);
                    LoadNetwork(d);
                    LoadTime(d);
                    LoadLaunchSetting(d);
                    if (TimeSettingsChanged) { TimeSettingsChanged = false; SaveSettings(); }
                    Log("settings loaded: " + Users.Count + " user account(s), " + Creds.Count + " camera login(s), mesh discovery " + (MeshEnabled ? "on" : "off"));
                    return;
                }
                catch (Exception e)
                {
                    // Keep the broken file for inspection instead of overwriting it.
                    string bad = SettingsFile + ".bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                    try { File.Move(SettingsFile, bad); } catch { }
                    Log("settings.json could not be read (" + e.Message + "); moved it to " + bad + " and started from config.json");
                    Creds.Clear(); Users.Clear(); Ignored.Clear();
                }
            }
            // First run: take the camera logins from config.json.
            LoadNetwork(null);
            LoadTime(null);
            LoadLaunchSetting(null);
            string u = S(Cfg, "user", "admin");
            foreach (var p in L(Cfg, "passwords", new string[0]))
                if (p.Length > 0 && p != "CHANGE-ME") Creds.Add(new Cred(u, p));
            SaveSettings();
            Log("created " + SettingsFile + " with " + Creds.Count + " camera login(s) from config.json");
        }

        static void SaveSettings()
        {
            var d = new Dictionary<string, object>();
            lock (SettingsLock)
            {
                var logins = new List<object>();
                foreach (var c in Creds) logins.Add(new Dictionary<string, object> { { "user", c.User }, { "pass", Secrets.Protect(c.Pass) } });
                var users = new List<object>();
                foreach (var u in Users)
                    users.Add(new Dictionary<string, object> { { "name", u.Name }, { "role", u.Role }, { "ptz", u.Ptz }, { "salt", u.Salt }, { "hash", u.Hash }, { "stamp", u.Stamp }, { "perms", u.Perms ?? new System.Collections.Generic.List<string>() } });
                d["meshEnabled"] = MeshEnabled;
                d["meshNodeSeen"] = MeshNodeSeen;
                d["nodeUrls"] = NodeUrls;
                d["excludeHostPattern"] = ExcludePattern;
                d["noPtzPattern"] = NoPtzPattern;
                d["gridIntervalMs"] = GridMs;
                d["liveCodec"] = LiveCodec;
                d["cameraLogins"] = logins;
                d["users"] = users;
                d["ignoredHosts"] = new List<string>(Ignored);
                if (NetConfigured) d["network"] = NetworkDict();
                else if (NetApplied != "") d["networkApplied"] = NetApplied;   // defaults in use, already applied to the firewall
                d["time"] = TimeDict();
                SaveLaunchSetting(d);
                try { WriteAtomic(SettingsFile, Json.Serialize(d)); }
                catch (Exception e) { Log("could not save settings: " + e.Message); }
            }
        }

        static List<Cred> CredList() { lock (SettingsLock) return new List<Cred>(Creds); }

        // "CamWall --reset-admin <name>": create or reset an admin account without the web page (forgotten password,
        // or a computer without a screen). It changes ONLY the accounts list in data/settings.json, in place, so it
        // works whatever account runs it (camera passwords are encrypted for the service account and are left
        // untouched) and the file keeps its owner. The running CamWall picks the change up on restart.
        public static string CliSetAdmin(string appDir, string homeDir, string name, string pw)
        {
            if (!Regex.IsMatch(name ?? "", @"^[A-Za-z0-9._@-]{1,40}$")) return "User names can use letters, digits and . _ @ - (up to 40 characters).";
            if ((pw ?? "").Length < 6) return "Passwords need at least 6 characters.";
            string dataDir = Path.Combine(homeDir, "data"), f = Path.Combine(dataDir, "settings.json");
            Dictionary<string, object> d;
            try { d = File.Exists(f) ? Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(f)) : new Dictionary<string, object>(); }
            catch (Exception e) { return "Can't read " + f + ": " + e.Message; }
            var users = Items(d, "users");
            Dictionary<string, object> u = null;
            foreach (var x in users) if (string.Equals(S(x, "name", ""), name, StringComparison.OrdinalIgnoreCase)) u = x;
            if (u == null) { u = new Dictionary<string, object> { { "name", name } }; users.Add(u); }
            string salt = NewToken(16);
            u["role"] = "admin"; u["ptz"] = true; u["salt"] = salt; u["hash"] = HashPassword(pw, salt); u["stamp"] = NewToken(8);
            var list = new List<object>();
            foreach (var x in users) list.Add(x);
            d["users"] = list;
            try
            {
                Directory.CreateDirectory(dataDir);
                File.WriteAllText(f, Json.Serialize(d));   // overwrite in place: keeps the file's owner and permissions
            }
            catch (Exception e) { return "Can't write " + f + ": " + e.Message + " (run it as the CamWall service account, root or an administrator)"; }
            return null;
        }

        static int Clamp(int v, int lo, int hi) { return Math.Max(lo, Math.Min(hi, v)); }

        // ------------------------------------------------------------ secrets
        // Camera passwords: see Secrets.cs. Login sessions are signed with data/session.key.
        static void LoadKey()
        {
            string f = Path.Combine(DataDir, "session.key");
            try
            {
                if (File.Exists(f)) { HmacKey = Convert.FromBase64String(File.ReadAllText(f).Trim()); if (HmacKey.Length >= 32) return; }
            }
            catch { }
            HmacKey = RandomNumberGenerator.GetBytes(32);
            File.WriteAllText(f, Convert.ToBase64String(HmacKey));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(f, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        static string NewToken(int bytes)
        {
            var b = new byte[bytes];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            return B64Url(b);
        }

        static string B64Url(byte[] b) { return Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_'); }

        static byte[] B64UrlDecode(string s)
        {
            s = s.Replace('-', '+').Replace('_', '/');
            while (s.Length % 4 != 0) s += "=";
            return Convert.FromBase64String(s);
        }

        static string HashPassword(string pw, string salt)
        {
            // PBKDF2-SHA1, 100,000 rounds: the same as CamWall 1.x, so existing accounts keep working
            return B64Url(Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pw ?? ""), B64UrlDecode(salt), 100000, HashAlgorithmName.SHA1, 32));
        }

        static string Mac(string s)
        {
            using (var h = new HMACSHA256(HmacKey)) return B64Url(h.ComputeHash(Encoding.UTF8.GetBytes(s)));
        }

        static bool FixedEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        // ------------------------------------------------------------ sessions
        // Cookie = name.expiry.mac; the mac covers the user's password stamp, so changing a password ends old sessions.
        static UserAcct CurrentUser(WebContext ctx)
        {
            // No accounts yet: open access, but only from this computer unless config.json says "openAccessWithoutAccounts": true
            // (a fresh install on a network shouldn't hand Settings to whoever finds it first).
            lock (SettingsLock) if (Users.Count == 0) return OpenWithoutAccounts(ctx) ? OpenAccess : null;
            string ck = ctx.Request.Cookie(CookieName);
            if (string.IsNullOrEmpty(ck)) return null;
            var parts = ck.Split('.');
            if (parts.Length != 3) return null;
            string name; long exp;
            try { name = Encoding.UTF8.GetString(B64UrlDecode(parts[0])); } catch { return null; }
            if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out exp) || exp < DateTime.UtcNow.Ticks) return null;
            UserAcct u = FindUser(name);
            if (u == null) return null;
            return FixedEquals(Mac(parts[0] + "." + parts[1] + "." + u.Stamp), parts[2]) ? u : null;
        }

        static bool OpenWithoutAccounts(WebContext ctx)
        {
            var ip = ctx.Request.RemoteAddress;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            return System.Net.IPAddress.IsLoopback(ip) || B(Cfg, "openAccessWithoutAccounts", false);
        }

        static UserAcct FindUser(string name)
        {
            lock (SettingsLock)
                foreach (var u in Users) if (string.Equals(u.Name, name, StringComparison.OrdinalIgnoreCase)) return u;
            return null;
        }

        static int AdminCount()
        {
            int n = 0;
            lock (SettingsLock) foreach (var u in Users) if (u.Role == "admin") n++;
            return n;
        }

        // Add-on permissions. Admins have all of them; a viewer has the ones an admin granted.
        public static readonly string[] AllPerms = { "view_recordings", "export_clips", "face_search", "manage_deployments", "manage_analysis" };

        static IEnumerable<string> PermsOf(UserAcct u)
        {
            if (u == null) return new string[0];
            if (u.Role == "admin") return AllPerms;
            return u.Perms ?? (IEnumerable<string>)new string[0];
        }

        static bool AuthRequired() { lock (SettingsLock) return Users.Count > 0; }
        static bool IsAdmin(UserAcct u) { return u != null && u.Role == "admin"; }
        static bool CanPtz(UserAcct u) { return u != null && (u.Role == "admin" || u.Ptz); }

        static void SetSessionCookie(WebContext ctx, UserAcct u)
        {
            string payload = B64Url(Encoding.UTF8.GetBytes(u.Name)) + "." + DateTime.UtcNow.AddDays(SessionDays).Ticks.ToString(CultureInfo.InvariantCulture);
            string v = payload + "." + Mac(payload + "." + u.Stamp);
            ctx.Response.AppendHeader("Set-Cookie", CookieName + "=" + v + "; Path=/; HttpOnly; SameSite=Strict; Max-Age=" + (SessionDays * 86400));
        }

        static void ClearSessionCookie(WebContext ctx)
        {
            ctx.Response.AppendHeader("Set-Cookie", CookieName + "=; Path=/; HttpOnly; SameSite=Strict; Max-Age=0");
        }

        static Dictionary<string, object> Me(UserAcct u)
        {
            return new Dictionary<string, object> {
                { "ok", true }, { "authRequired", AuthRequired() }, { "loggedIn", u != null },
                { "user", u == null ? null : u.Name }, { "role", u == null ? null : u.Role },
                { "admin", IsAdmin(u) }, { "ptz", CanPtz(u) }, { "perms", new List<string>(PermsOf(u)) },
                { "nvr", NvrPaired }, { "ai", AiPaired }, { "aiReachable", AiReachable }, { "recordings", NvrPaired && u != null && Can(u, "view_recordings") },
                { "faceWatch", AiPaired && u != null && Can(u, "face_search") } };
        }

        static void ApiLogin(WebContext ctx)
        {
            var b = ReadBody(ctx);
            if (b == null) { SendJson(ctx, 400, Err("expected a JSON POST")); return; }
            string ip = ctx.Request.RemoteAddress.ToString();
            lock (LoginFails)
            {
                Throttle t;
                if (LoginFails.TryGetValue(ip, out t) && t.Until > DateTime.UtcNow)
                {
                    SendJson(ctx, 429, Err("Too many failed logins. Try again in " + (int)Math.Ceiling((t.Until - DateTime.UtcNow).TotalSeconds) + " seconds."));
                    return;
                }
            }
            string name = S(b, "user", "").Trim(), pass = S(b, "password", "");
            var u = FindUser(name);
            bool ok = u != null && FixedEquals(HashPassword(pass, u.Salt), u.Hash);
            if (!ok)
            {
                if (u == null) HashPassword(pass, "c2FsdHNhbHRzYWx0c2FsdA");   // same time cost whether or not the user exists
                lock (LoginFails)
                {
                    Throttle t;
                    if (!LoginFails.TryGetValue(ip, out t)) LoginFails[ip] = t = new Throttle();
                    if (++t.Count >= 5) { t.Count = 0; t.Until = DateTime.UtcNow.AddMinutes(2); }
                }
                Log("failed login for '" + Clean(name) + "' from " + ip);
                Thread.Sleep(500);
                SendJson(ctx, 401, Err("Wrong user name or password."));
                return;
            }
            lock (LoginFails) LoginFails.Remove(ip);
            SetSessionCookie(ctx, u);
            Log("user '" + u.Name + "' logged in from " + ip);
            SendJson(ctx, 200, Me(u));
        }

        static void ApiLogout(WebContext ctx)
        {
            ClearSessionCookie(ctx);
            SendJson(ctx, 200, new Dictionary<string, object> { { "ok", true } });
        }
    }
}
