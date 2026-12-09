// CamWall.Core - a ready-to-run add-on web service: pairing, the signed service API, the CamWall sync loop, sign-on
// from CamWall links, direct sign-in from CamWall's account copy, and the mDNS announcement. CamWall NVR and
// CamWall AI each own one of these and add their own routes through the OnRequest and OnServiceCall hooks; they never
// re-implement pairing, sessions or the service protocol.
//
// Routes this base answers (checked before the app's own OnRequest):
//   POST /api/pair, POST /api/pair/confirm      pairing from CamWall (guarded by the one-time code, not a signature)
//   GET  /api/pair/code    (loopback only)      begin a pairing window and return the code to show the operator
//   GET/POST /api/svc/*  (signed)               peer introductions here; every other name goes to OnServiceCall
//   GET  /open?t=&cam=&utc=                      a CamWall link: verify the sign-on token, set a session, redirect to /
//   POST /api/login {user, password}             direct sign-in with CamWall's account copy (while CamWall is away too)
//   POST /api/logout                             end the session
//   GET  /api/me                                 who the current session belongs to
// Everything else goes to the app's OnRequest, which returns true once it has answered.
//
// Sessions are one signed cookie (HMAC with a key made at startup, so a restart signs everybody out). A session from
// the account copy carries the account's stamp: when the password changes in CamWall, the next sync ends it.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace CamWall
{
    // A signed-in user on an add-on: from a CamWall sign-on token, or a direct sign-in with the account copy.
    public class Session
    {
        public string User, Role, Stamp;   // Stamp: the account copy's stamp for a direct sign-in, else null
        public List<string> Perms = new List<string>();
        public bool Admin { get { return Role == "admin"; } }
        public bool Can(string perm) { return Admin || Perms.Contains(perm); }
    }

    public class AddonServer
    {
        public readonly PeerStore Peers = new PeerStore();
        public readonly PairingCallee Pairer = new PairingCallee();
        public CamWallClient CamWall;
        public string AppDir, DataDir, Home, Kind, Product, ViewerUrl;
        public int Port;
        public int ConfiguredPort;            // the port asked for (config.json "port"); Port differs when that one was taken
        public string PortNote;               // why Port isn't ConfiguredPort, for the settings screen
        public List<int> PortHistory = new List<int>();   // ports this add-on ran on, newest first (data/ports.json)
        volatile bool addressAnnounced;
        long lastFindMs = -10 * 60000;
        public Action<string> Log = msg => Console.Error.WriteLine(msg);
        readonly JsonCompat Json = new JsonCompat();
        byte[] sessionKey;
        const string CookieName = "camwall_addon";

        // App hooks. OnRequest returns true once it has answered a request the base did not handle.
        public Func<WebContext, bool> OnRequest;
        public Action<List<Dictionary<string, object>>> OnCameras;     // the camera list changed
        public Action<List<Dictionary<string, object>>> OnAccounts;    // the account copy arrived (every sync)
        public Action<List<object>> OnClockOffsets;                     // new offset-log lines
        public Action OnPeersChanged;                                   // paired, or CamWall introduced/forgot an add-on
        // Signed /api/svc/<name> calls other than "peers": (ctx, body, caller, name). The call is already verified and
        // the reply carries this computer's time; return true once the request has been answered (streams included).
        public Func<WebContext, byte[], Peer, string, bool> OnServiceCall;

        volatile bool running;
        long offsetsSinceMs;
        readonly AutoResetEvent syncWake = new AutoResetEvent(false);
        MdnsResponder mdns;

        // the account copy from CamWall (user name -> {user, role, perms, salt, hash, stamp}), kept encrypted on disk so
        // direct sign-in works while CamWall is away
        readonly object accountsLock = new object();
        Dictionary<string, Dictionary<string, object>> accounts = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
        string accountsFile;

        public void Init(string appDir, string home, string kind, string product, int port, string viewerUrl)
        {
            AppDir = appDir; Home = home; Kind = kind; Product = product; ViewerUrl = viewerUrl;
            DataDir = Path.Combine(home, "data");
            Directory.CreateDirectory(DataDir);
            ConfiguredPort = port;
            string note;
            Port = Ports.Choose(port, product, IsSameProduct, Log, out note);
            PortNote = note;
            PortHistory = Ports.Record(DataDir, Port);
            Secrets.Init(DataDir, Log);
            ChildProcesses.Init(DataDir, Log);
            sessionKey = RandomNumberGenerator.GetBytes(32);   // sessions last until the service restarts
            Peers.Log = Log;
            Peers.Load(DataDir, kind);
            Pairer.Kind = kind; Pairer.Name = product + " on " + Environment.MachineName; Pairer.ViewerUrl = viewerUrl;
            Pairer.OnPaired = p =>
            {
                Peers.Upsert(p);
                Log("paired with " + p.Kind + " '" + p.Name + "' at " + p.ServiceUrl);
                CamWall.CamerasVersion = 0;   // fetch the whole camera list from this CamWall
                SyncNow();
                PeersChanged();
            };
            CamWall = new CamWallClient(Peers);
            accountsFile = Path.Combine(DataDir, "accounts.json");
            LoadAccounts();
        }

        bool IsSameProduct(int p) { string st = Ports.Probe(p, "/api/status"); return st != null && st.Contains("\"" + Product + "\""); }

        // The web server couldn't bind Port: move to the next candidate (ports.json and the mDNS announcement follow).
        // false when there is none.
        public bool NextPort()
        {
            string note;
            int p = Ports.Next(ConfiguredPort, Port, Product, IsSameProduct, Log, out note);
            if (p < 0) return false;
            Port = p; PortNote = note;
            PortHistory = Ports.Record(DataDir, Port);
            if (mdns != null)
                foreach (var sv in mdns.Services) { sv.Port = p; }
            return true;
        }

        // ---- the sync loop: cameras, accounts and clock offsets from CamWall every 60 seconds, and at once after
        // pairing or an introduction (SyncNow)
        public void StartSync()
        {
            running = true;
            new Thread(SyncLoop) { IsBackground = true, Name = "camwall-sync" }.Start();
        }
        public void Stop() { running = false; syncWake.Set(); if (mdns != null) mdns.Stop(); }
        public void SyncNow() { syncWake.Set(); }

        void PeersChanged() { if (OnPeersChanged != null) try { OnPeersChanged(); } catch (Exception e) { Log("peers changed: " + e.Message); } }

        void SyncLoop()
        {
            while (running)
            {
                try
                {
                    if (Peers.CamWall() != null)
                    {
                        bool changed; List<Dictionary<string, object>> cams;
                        var cr = CamWall.GetCameras(out changed, out cams);
                        if (cr.Error != null && Environment.TickCount64 - lastFindMs > 5 * 60000) { FindMovedCamWall(); cr = CamWall.GetCameras(out changed, out cams); }
                        if (cr.Ok && changed && OnCameras != null) OnCameras(cams);
                        if (!addressAnnounced && cr.Error == null && CamWall.PostAddress(Port, PortHistory).Ok) addressAnnounced = true;
                        List<Dictionary<string, object>> users;
                        if (CamWall.GetAccounts(out users).Ok) { StoreAccounts(users); if (OnAccounts != null) OnAccounts(users); }
                        List<object> lines;
                        if (CamWall.GetClockOffsets(offsetsSinceMs, out lines).Ok && lines.Count > 0)
                        {
                            offsetsSinceMs = Crypto.NowMs();
                            if (OnClockOffsets != null) OnClockOffsets(lines);
                        }
                    }
                }
                catch (Exception e) { Log("sync: " + e.Message); }
                syncWake.WaitOne(60000);
            }
        }

        // ---- mDNS: announce this add-on as _camwall-<kind>._tcp so CamWall's Add-ons tab finds it (local segment only).
        // hostName: the announced <name>.local (default camwall-<kind>-<computer name>).
        public void Advertise(string version, string hostName)
        {
            mdns = new MdnsResponder { Log = Log, Host = MdnsResponder.HostLabel(hostName ?? ("camwall-" + Kind + "-" + Environment.MachineName), "camwall-" + Kind) };
            // The instance name must be unique on the network: a second copy on this computer (another port) gets the port in it.
            int usual = Kind == "nvr" ? 8089 : Kind == "ai" ? 8090 : Port;
            mdns.Services.Add(new MdnsService {
                Type = "_camwall-" + Kind + "._tcp", Instance = Pairer.Name + (Port != usual ? " (port " + Port + ")" : ""), Port = Port,
                Txt = new List<string> { "id=" + Peers.MyId, "product=" + Product, "version=" + (version ?? ""), "path=/" } });
            mdns.Start();
        }
        public string MdnsStatus { get { return mdns == null ? "off" : mdns.Status; } }

        // ---- request handling. Returns true if this request has been answered.
        public bool Handle(WebContext ctx)
        {
            string path = ctx.Request.Path;
            try
            {
                switch (path)
                {
                    case "/api/pair": Pair(ctx); return true;
                    case "/api/pair/confirm": PairConfirm(ctx); return true;
                    case "/api/pair/code": PairCode(ctx); return true;
                    case "/open": Open(ctx); return true;
                    case "/api/me": Json200(ctx, Me(ctx)); return true;
                    case "/api/login":
                        if (ctx.Request.HttpMethod != "POST") { WriteJson(ctx, 405, Err("POST required")); return true; }
                        Login(ctx); return true;
                    case "/api/logout": SignOut(ctx); Json200(ctx, Ok()); return true;
                    case "/api/addon/port": PortApi(ctx); return true;
                }
                if (path.StartsWith("/api/svc/")) { Service(ctx, path.Substring(9)); return true; }
                if (OnRequest != null) return OnRequest(ctx);
            }
            catch (Exception e) { Log("request " + path + ": " + e.Message); try { ctx.Response.Abort(); } catch { } return true; }
            return false;
        }

        // GET: the web port (admins). POST {port}: save it in config.json; POST {restart:true}: restart to use it (exit
        // code 3: the Windows service recovery settings, systemd Restart=always or the run script start it again).
        // CamWall doesn't answer at its address: it may have moved to another port while this add-on couldn't be told.
        void FindMovedCamWall()
        {
            lastFindMs = Environment.TickCount64;
            Peer cw = Peers.CamWall();
            if (cw == null) return;
            var cand = Ports.Known(DataDir, cw.Id); cand.AddRange(Ports.Usual("camwall"));
            string url = Ports.Find(cw, Peers.MyId, "/api/svc/clock-offsets?since=" + Crypto.NowMs(), cand);
            if (url == null) return;
            Uri old = new Uri(cw.ServiceUrl), nu = new Uri(url);
            string v = Ports.Moved(cw.ViewerUrl, nu.Port, new List<int> { old.Port });
            Log("CamWall '" + cw.Name + "' found again at " + url);
            cw.ServiceUrl = url; if (v != null) cw.ViewerUrl = v;
            Peers.Upsert(cw);
        }

        void PortApi(WebContext ctx)
        {
            var s = CurrentSession(ctx);
            bool loopAdmin = s == null && ctx.Request.IsLoopback && Peers.CamWall() == null;   // not paired yet: its own screen
            if ((s == null || !s.Admin) && !loopAdmin) { WriteJson(ctx, 403, Err("Only admins change the port.")); return; }
            if (ctx.Request.HttpMethod == "POST")
            {
                var b = Parse(ReadBody(ctx));
                if (b.ContainsKey("restart"))
                {
                    Log("restarting at an admin's request (web port)");
                    new Thread(() => { Thread.Sleep(1500); Environment.Exit(3); }) { IsBackground = true }.Start();
                    Json200(ctx, Ok()); return;
                }
                int p;
                if (!int.TryParse(Str(b, "port") ?? "", NumberStyles.Integer, CultureInfo.InvariantCulture, out p) || p < 1 || p > 65535) { WriteJson(ctx, 400, Err("The port must be a number from 1 to 65535.")); return; }
                if (p < 1024 && !OperatingSystem.IsWindows()) { WriteJson(ctx, 400, Err("Ports below 1024 need extra rights on Linux and macOS: choose 1024 or above.")); return; }
                if (p != Port && !Ports.Free(p)) { WriteJson(ctx, 400, Err("Port " + p + " is already in use by another program on this computer.")); return; }
                string f = Path.Combine(Home, "config.json");
                Dictionary<string, object> cfg = null;
                try { if (File.Exists(f)) cfg = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(f)); } catch (Exception e) { WriteJson(ctx, 500, Err("config.json can't be read: " + e.Message)); return; }
                if (cfg == null) cfg = new Dictionary<string, object>();
                cfg["port"] = p;
                try { File.WriteAllText(f, Json.Serialize(cfg)); } catch (Exception e) { WriteJson(ctx, 500, Err("config.json can't be written: " + e.Message)); return; }
                ConfiguredPort = p;
                Log("web port set to " + p + " by " + (s != null ? s.User : "the local screen") + " (applies after a restart)");
            }
            Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "port", Port }, { "configured", ConfiguredPort }, { "note", PortNote },
                { "restartNeeded", ConfiguredPort != Port && (PortNote == null || Ports.Free(ConfiguredPort)) },
                { "usual", Kind == "nvr" ? 8089 : Kind == "ai" ? 8090 : Port } });
        }

        void Pair(WebContext ctx)
        {
            var b = Parse(ReadBody(ctx));
            string hint = "http://" + ctx.Request.RemoteAddress + ":" + Port;   // only a fallback; CamWall sends its own url
            string err;
            var resp = Pairer.OnPair(b, Peers.MyId, hint, out err);
            if (resp == null) { WriteJson(ctx, 400, Err(err)); return; }
            Json200(ctx, resp);
        }

        void PairConfirm(WebContext ctx)
        {
            var b = Parse(ReadBody(ctx));
            string err;
            if (!Pairer.OnConfirm(b, Peers.MyId, null, out err)) { WriteJson(ctx, 400, Err(err)); return; }
            Json200(ctx, Ok());
        }

        void PairCode(WebContext ctx)
        {
            if (!ctx.Request.IsLoopback) { WriteJson(ctx, 403, Err("Start pairing from the add-on's own screen.")); return; }
            string code = Pairer.Begin();
            Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "code", code } });
        }

        void Service(WebContext ctx, string name)
        {
            byte[] body = ReadBody(ctx, name.StartsWith("watch") ? 16 * 1024 * 1024 : 1024 * 1024);   // a face watch photo can be several MB
            string err;
            Peer caller = Svc.Verify(ctx.Request, body, Peers.Find, out err);
            Svc.StampTime(ctx.Response);
            if (caller == null) { WriteJson(ctx, 401, Err(err)); return; }
            if (name == "peers") { ReceivePeers(body, caller); Json200(ctx, Ok()); return; }
            if (OnServiceCall != null && OnServiceCall(ctx, body, caller, name)) return;
            WriteJson(ctx, 404, Err("unknown service call"));
        }

        // CamWall introduced the other add-ons: store them with the introduction secret, which CamWall sends to both
        // sides of each pair. When several CamWall installs are paired, the first one to introduce a pair keeps it
        // (while it is still paired), so two hubs don't keep replacing each other's secret. Peers this CamWall
        // introduced earlier but no longer lists were unpaired in CamWall: they are forgotten.
        void ReceivePeers(byte[] body, Peer from)
        {
            var b = Parse(body);
            object cp;
            if (from.Kind == "camwall" && b.TryGetValue("camwallPort", out cp))
            {
                int np; var olds = Ports.IntList(b.ContainsKey("camwallPorts") ? b["camwallPorts"] : null);
                Ports.Remember(DataDir, from.Id, olds);
                if (int.TryParse(Convert.ToString(cp, CultureInfo.InvariantCulture), out np))
                {
                    string s = Ports.Moved(from.ServiceUrl, np, olds), v = Ports.Moved(from.ViewerUrl, np, olds);
                    if (s != null || v != null)
                    {
                        Log("CamWall '" + from.Name + "' moved to port " + np + ": " + (s ?? from.ServiceUrl));
                        if (s != null) from.ServiceUrl = s;
                        if (v != null) from.ViewerUrl = v;
                        Peers.Upsert(from);
                    }
                }
            }
            object pl;
            if (!b.TryGetValue("peers", out pl) || !(pl is List<object>)) return;
            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int n = 0, gone = 0;
            foreach (var o in (List<object>)pl)
            {
                var d = o as Dictionary<string, object>;
                string id = Str(d, "id"), kind = Str(d, "kind"), secret = Str(d, "secret");
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(secret) || id == Peers.MyId || kind == "camwall") continue;
                listed.Add(id);
                var old = Peers.Find(id);
                if (old != null && old.Kind == "camwall") continue;   // never let an introduction replace a real pairing
                if (old != null && !string.IsNullOrEmpty(old.IntroducedBy) && old.IntroducedBy != from.Id && Peers.Find(old.IntroducedBy) != null) continue;
                bool same = old != null && old.ServiceUrl == Str(d, "serviceUrl") && old.ViewerUrl == Str(d, "viewerUrl") && old.Name == Str(d, "name") &&
                            old.Secret != null && Crypto.B64Url(old.Secret) == secret && old.IntroducedBy == from.Id;
                if (same) continue;
                Peers.Upsert(new Peer { Id = id, Kind = kind, Name = Str(d, "name"), ServiceUrl = Str(d, "serviceUrl"), ViewerUrl = Str(d, "viewerUrl"),
                                        Secret = Crypto.B64UrlDecode(secret), IntroducedBy = from.Id,
                                        ClockOffsetMs = old != null ? old.ClockOffsetMs : 0 });
                n++;
            }
            foreach (var p in Peers.All())
                if (p.Kind != "camwall" && p.IntroducedBy == from.Id && !listed.Contains(p.Id)) { Peers.Remove(p.Id); gone++; Log("forgot " + p.Kind + " '" + p.Name + "': CamWall no longer lists it"); }
            if (n > 0) Log("learned of " + n + " peer(s) from CamWall '" + from.Name + "'");
            if (n > 0 || gone > 0) { SyncNow(); PeersChanged(); }
        }

        // A CamWall link: /open?t=<token>&cam=&utc=. Verify the token against the CamWall pairing secret, set a
        // session cookie, and send the browser to the app's UI (which reads cam/utc from the query it preserves).
        readonly Dictionary<string, long> usedLinks = new Dictionary<string, long>();   // sign-on nonces seen -> forget after (ms)

        void Open(WebContext ctx)
        {
            var cw = Peers.CamWall();
            var claims = cw == null ? null : SignOn.Check(cw, ctx.Request.QueryString["t"]);
            if (claims == null) { ctx.Response.StatusCode = 403; Bytes(ctx, "text/plain", Encoding.UTF8.GetBytes("This link has expired. Open it again from CamWall.")); return; }
            // each link signs in once: a copy left in browser history or a proxy log is no use to anyone else
            string nonce = Str(claims, "n") ?? "";
            lock (usedLinks)
            {
                long now = Crypto.NowMs();
                var stale = new List<string>();
                foreach (var kv in usedLinks) if (kv.Value < now) stale.Add(kv.Key);
                foreach (var k in stale) usedLinks.Remove(k);
                if (nonce.Length > 0 && usedLinks.ContainsKey(nonce)) { ctx.Response.StatusCode = 403; Bytes(ctx, "text/plain", Encoding.UTF8.GetBytes("This link was already used. Open it again from CamWall.")); return; }
                if (nonce.Length > 0) usedLinks[nonce] = now + 10 * 60000;
            }
            var s = new Session { User = Str(claims, "u"), Role = Str(claims, "r") };
            object pl; if (claims.TryGetValue("p", out pl) && pl is List<object>) foreach (var x in (List<object>)pl) s.Perms.Add(Convert.ToString(x));
            SignIn(ctx, s);
            string cam = ctx.Request.QueryString["cam"], utc = ctx.Request.QueryString["utc"], ev = ctx.Request.QueryString["event"];
            var q = new List<string>();
            if (!string.IsNullOrEmpty(cam)) q.Add("cam=" + Uri.EscapeDataString(cam));
            if (!string.IsNullOrEmpty(utc)) q.Add("utc=" + Uri.EscapeDataString(utc));
            if (!string.IsNullOrEmpty(ev)) q.Add("event=" + Uri.EscapeDataString(ev));
            ctx.Response.Redirect("/" + (q.Count > 0 ? "?" + string.Join("&", q) : ""));
        }

        // ---- the account copy and direct sign-in
        void LoadAccounts()
        {
            try
            {
                if (!File.Exists(accountsFile)) return;
                string js = Secrets.Unprotect(File.ReadAllText(accountsFile));
                if (string.IsNullOrEmpty(js)) return;
                var list = Json.Deserialize<List<object>>(js);
                var map = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
                foreach (var o in list) { var d = o as Dictionary<string, object>; string u = Str(d, "user"); if (u != null) map[u] = d; }
                lock (accountsLock) accounts = map;
            }
            catch (Exception e) { Log("could not read the account copy: " + e.Message); }
        }

        void StoreAccounts(List<Dictionary<string, object>> users)
        {
            var map = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            var list = new List<object>();
            foreach (var u in users) { string n = Str(u, "user"); if (n == null) continue; map[n] = u; list.Add(u); }
            string js = Json.Serialize(list);
            lock (accountsLock)
            {
                bool same = map.Count == accounts.Count;
                if (same) foreach (var kv in map) { Dictionary<string, object> o; if (!accounts.TryGetValue(kv.Key, out o) || Json.Serialize(o) != Json.Serialize(kv.Value)) { same = false; break; } }
                accounts = map;
                if (same && File.Exists(accountsFile)) return;
            }
            try
            {
                string tmp = accountsFile + ".tmp";
                File.WriteAllText(tmp, Secrets.Protect(js));
                if (File.Exists(accountsFile)) File.Replace(tmp, accountsFile, null); else File.Move(tmp, accountsFile);
            }
            catch (Exception e) { Log("could not save the account copy: " + e.Message); }
        }

        public int AccountCount { get { lock (accountsLock) return accounts.Count; } }

        Dictionary<string, object> Account(string user)
        {
            lock (accountsLock) { Dictionary<string, object> d; return accounts.TryGetValue(user ?? "", out d) ? d : null; }
        }

        static Session SessionOf(Dictionary<string, object> acct)
        {
            var s = new Session { User = Str(acct, "user"), Role = Str(acct, "role"), Stamp = Str(acct, "stamp") };
            object pl; if (acct.TryGetValue("perms", out pl) && pl is List<object>) foreach (var x in (List<object>)pl) s.Perms.Add(Convert.ToString(x, CultureInfo.InvariantCulture));
            return s;
        }

        class Throttle { public int Count; public DateTime Until; }
        readonly Dictionary<string, Throttle> loginFails = new Dictionary<string, Throttle>();

        // POST /api/login {user, password}: the same check CamWall makes (PBKDF2-SHA1, 100,000 rounds, against the
        // salted hash in CamWall's account copy), with the same throttle (5 failures from an address: 2 minutes).
        void Login(WebContext ctx)
        {
            // Across a routed (AREDN RF) link, people sign in only through CamWall links (a 5-minute token), so no
            // password crosses the radio in clear text; the account copy never crosses it either.
            if (!ctx.Request.IsLoopback && !Net.OnLocalLan(ctx.Request.RemoteAddress))
            {
                WriteJson(ctx, 403, Err("From across a radio link, open " + Product + " from CamWall (the Recordings or add-on links), so no password crosses the link."));
                return;
            }
            string ip = ctx.Request.RemoteAddress.ToString();
            lock (loginFails)
            {
                Throttle t;
                if (loginFails.TryGetValue(ip, out t) && t.Until > DateTime.UtcNow)
                {
                    WriteJson(ctx, 429, Err("Too many failed sign-ins. Try again in " + (int)Math.Ceiling((t.Until - DateTime.UtcNow).TotalSeconds) + " seconds."));
                    return;
                }
            }
            var b = Parse(ReadBody(ctx));
            string name = (Str(b, "user") ?? "").Trim(), pass = Str(b, "password") ?? "";
            var acct = Account(name);
            string salt = Str(acct, "salt"), hash = Str(acct, "hash");
            bool ok = acct != null && !string.IsNullOrEmpty(salt) && !string.IsNullOrEmpty(hash) && Crypto.FixedEquals(Crypto.HashPassword(pass, salt), hash);
            if (!ok)
            {
                if (acct == null) Crypto.HashPassword(pass, "c2FsdHNhbHRzYWx0c2FsdA");   // same time cost whether or not the user exists
                lock (loginFails)
                {
                    Throttle t;
                    if (!loginFails.TryGetValue(ip, out t)) loginFails[ip] = t = new Throttle();
                    if (++t.Count >= 5) { t.Count = 0; t.Until = DateTime.UtcNow.AddMinutes(2); }
                }
                Log("failed sign-in for '" + Clean(name) + "' from " + ip);
                Thread.Sleep(500);
                WriteJson(ctx, 401, Err(AccountCount == 0 ? "No accounts yet: pair with CamWall first, or open this page from CamWall." : "Wrong user name or password."));
                return;
            }
            lock (loginFails) loginFails.Remove(ip);
            SignIn(ctx, SessionOf(acct));
            Log("user '" + Clean(name) + "' signed in from " + ip);
            Json200(ctx, Me(ctx, SessionOf(acct)));
        }

        static string Clean(string s) { s = System.Text.RegularExpressions.Regex.Replace(s ?? "", @"[\x00-\x1f\x7f]", "?"); return s.Length > 80 ? s.Substring(0, 80) + "..." : s; }

        // ---- sessions (signed cookie, HMAC with an in-memory key)
        // Sign a user in on this add-on (12 hours, or until the service restarts).
        public void SignIn(WebContext ctx, Session s)
        {
            var d = new Dictionary<string, object> { { "u", s.User }, { "r", s.Role }, { "p", s.Perms }, { "exp", Crypto.NowMs() + 12L * 3600 * 1000 } };
            if (s.Stamp != null) d["st"] = s.Stamp;
            string body = Crypto.B64Url(Encoding.UTF8.GetBytes(Json.Serialize(d)));
            string v = body + "." + Crypto.Hmac(sessionKey, body);
            ctx.Response.AppendHeader("Set-Cookie", CookieName + "=" + v + "; Path=/; HttpOnly; SameSite=Lax; Max-Age=" + (12 * 3600));
        }

        public void SignOut(WebContext ctx) { ctx.Response.AppendHeader("Set-Cookie", CookieName + "=; Path=/; HttpOnly; SameSite=Lax; Max-Age=0"); }

        public Session CurrentSession(WebContext ctx)
        {
            string ck = ctx.Request.Cookie(CookieName);
            if (string.IsNullOrEmpty(ck)) return null;
            int dot = ck.LastIndexOf('.');
            if (dot <= 0) return null;
            string body = ck.Substring(0, dot);
            if (!Crypto.FixedEquals(Crypto.Hmac(sessionKey, body), ck.Substring(dot + 1))) return null;
            try
            {
                var d = Json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(Crypto.B64UrlDecode(body)));
                object exp;
                if (!d.TryGetValue("exp", out exp) || Convert.ToInt64(exp, CultureInfo.InvariantCulture) < Crypto.NowMs()) return null;
                string st = Str(d, "st");
                if (st != null)
                {
                    // a direct sign-in: the account must still exist with the same stamp; its role and permissions are the copy's
                    var acct = Account(Str(d, "u"));
                    if (acct == null || Str(acct, "stamp") != st) return null;
                    return SessionOf(acct);
                }
                var s = new Session { User = Str(d, "u"), Role = Str(d, "r") };
                object pl; if (d.TryGetValue("p", out pl) && pl is List<object>) foreach (var x in (List<object>)pl) s.Perms.Add(Convert.ToString(x));
                return s;
            }
            catch { return null; }
        }

        Dictionary<string, object> Me(WebContext ctx) { return Me(ctx, CurrentSession(ctx)); }

        Dictionary<string, object> Me(WebContext ctx, Session s)
        {
            return new Dictionary<string, object> {
                { "ok", true }, { "product", Product }, { "paired", Peers.CamWall() != null },
                { "loggedIn", s != null }, { "user", s == null ? null : s.User }, { "role", s == null ? null : s.Role },
                { "perms", s == null ? (object)new List<string>() : s.Perms } };
        }

        // ---- small helpers the app can reuse
        public byte[] ReadBody(WebContext ctx) { return ReadBody(ctx, 1024 * 1024); }
        public byte[] ReadBody(WebContext ctx, int max)
        {
            using (var ms = new MemoryStream())
            {
                var buf = new byte[8192]; int n;
                while ((n = ctx.Request.InputStream.Read(buf, 0, buf.Length)) > 0) { ms.Write(buf, 0, n); if (ms.Length > max) break; }
                return ms.ToArray();
            }
        }
        public Dictionary<string, object> Parse(byte[] body) { try { return body != null && body.Length > 0 ? Json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(body)) : new Dictionary<string, object>(); } catch { return new Dictionary<string, object>(); } }
        public static string Str(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : null; }
        public static Dictionary<string, object> Err(string e) { return new Dictionary<string, object> { { "ok", false }, { "error", e } }; }
        public static Dictionary<string, object> Ok() { return new Dictionary<string, object> { { "ok", true } }; }
        public void Json200(WebContext ctx, object o) { WriteJson(ctx, 200, o); }
        public void WriteJson(WebContext ctx, int code, object o) { Bytes2(ctx, code, "application/json", Encoding.UTF8.GetBytes(Json.Serialize(o))); }
        public void Bytes(WebContext ctx, string type, byte[] b) { Bytes2(ctx, ctx.Response.StatusCode == 0 ? 200 : ctx.Response.StatusCode, type, b); }
        public void Bytes2(WebContext ctx, int code, string type, byte[] b)
        {
            ctx.Response.StatusCode = code; ctx.Response.ContentType = type; ctx.Response.ContentLength = b.Length;
            ctx.Response.OutputStream.Write(b, 0, b.Length);
        }
    }
}
