// CamWall NVR - the service: wires CamWall.Core's AddonServer to the NVR's own routes and data.
//
// MILESTONE 1 (see docs/nvr.md), split over these files:
//   Nvr.cs          startup, config, the cached camera list and account copy, sessions
//   Db.cs           nvr.db (SQLite WAL) and its migrations
//   Encoders.cs     encoder probe and assignment (AV1 hardware first; the NVR always compresses)
//   Recorder.cs     one ffmpeg per recorded stream: segments + live relay, restart within 5 s, gaps
//   Recording.cs    which streams to record, the segment index, motion events, background AV1 re-encode
//   Retention.cs    per-camera days / GB, per-deployment days after close-out, disk guard
//   Api.cs          the web API (timeline, playback, events, export, notes, relays, service calls)
//   Deployments.cs  plan, preflight, run, close-out (evidence package, ICS 214 draft)
//   Clock.cs        camera clock keeper while paired (ONVIF), offsets from CamWall
//   Import.cs       SD-card import: file times from names or metadata, corrected with the clock-offset log
//   SdFetch.cs      full-quality clips for Medium/High events from camera SD cards (ONVIF Profile G, ISAPI, Dahua)
//   Gps.cs          GPS time source (NMEA serial/TCP or gpsd) compared with the host clock
//   Contracts.cs    calls with CamWall AI: shift summary, deployment policy, retention outbox
//   Ics214.cs       the ICS 214 draft as text, HTML and PDF
//   Handoff.cs      face-recognition rules, language-model preflight, restroom notice, export to USB and deletion
// The pairing, account copy, sign-on and CamWall sync are provided by AddonServer.
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace CamWall.Nvr
{
    public partial class NvrServer
    {
        public readonly AddonServer S = new AddonServer();
        public readonly NvrDb Db = new NvrDb();
        public readonly EncoderPool Encoders = new EncoderPool();
        public int Port { get { return S.Port; } }
        public string Home, RecDir, ExportDir, CacheDir;
        public Dictionary<string, object> Cfg = new Dictionary<string, object>();
        public bool DevMode;            // CAMWALL_NVR_DEVCAMS is set: dev camera list, loopback requests are admin
        string devCamsFile;
        DateTime devCamsStamp;
        volatile bool running = true;

        // the camera list last synced from CamWall (id -> camera dict)
        readonly object camsLock = new object();
        readonly Dictionary<string, Dictionary<string, object>> cams = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);

        public void Log(string msg) { S.Log(msg); }

        public static NvrServer Create(string appDir, string home, int port)
        {
            var n = new NvrServer();
            n.Home = home;
            n.S.Log = Logger(home);
            n.LoadConfig();
            port = (int)U.L(n.Cfg, "port", port);
            n.S.Init(appDir, home, "nvr", "CamWall NVR", port, U.S(n.Cfg, "viewerUrl"));
            n.RecDir = Path.GetFullPath(U.S(n.Cfg, "recordings", Path.Combine(home, "recordings")));
            n.ExportDir = Path.Combine(home, "exports");
            n.CacheDir = Path.Combine(home, "cache");
            foreach (var d in new[] { n.RecDir, n.ExportDir, n.CacheDir }) Directory.CreateDirectory(d);
            n.Db.Open(Path.Combine(n.S.DataDir, "nvr.db"));
            n.LoadCachedCameras();

            n.devCamsFile = Environment.GetEnvironmentVariable("CAMWALL_NVR_DEVCAMS");
            n.DevMode = !string.IsNullOrEmpty(n.devCamsFile);
            if (n.DevMode) { n.Log("DEV MODE: cameras from " + n.devCamsFile + "; loopback requests are signed in as admin"); n.ReloadDevCams(); }

            n.S.OnCameras = n.CamerasChanged;
            n.S.OnAccounts = n.AccountsChanged;
            n.S.OnClockOffsets = n.OffsetsArrived;
            n.S.OnRequest = n.Route;
            n.S.OnServiceCall = n.OwnService;

            Ff.Log = n.Log;
            Ff.Find(appDir, U.S(n.Cfg, "ffmpeg"));
            n.Log(Ff.Ffmpeg == null ? "ffmpeg not found: nothing can be recorded. Install ffmpeg or set \"ffmpeg\" in config.json." :
                  Ff.StartError.Length > 0 ? "ffmpeg at " + Ff.Ffmpeg + " can't start: " + Ff.StartError + " (checking again in a few minutes)" :
                  "ffmpeg: " + Ff.Ffmpeg + " (" + Ff.Version + ")");
            if (Ff.VersionWarning != null) n.Log("WARNING: " + Ff.VersionWarning);
            n.StartRecording();
            n.StartRetention();
            n.StartLimits();
            n.StartClockKeeper();
            n.StartOutbox();      // calls to CamWall AI that must get through (Contracts.cs)
            n.StartGps();         // GPS time source, when configured (Gps.cs)
            n.StartImports();     // SD-card imports (Import.cs)
            n.StartSdFetch();     // full-quality clips from camera SD cards (SdFetch.cs)
            n.S.StartSync();
            if (U.B(n.Cfg, "mdns", true)) n.S.Advertise(typeof(NvrServer).Assembly.GetName().Version.ToString(3), U.S(n.Cfg, "mdnsName"));
            n.Log("CamWall NVR starting on port " + n.S.Port + (n.S.Peers.CamWall() == null ? " (not yet paired with CamWall)" : ""));
            return n;
        }

        static Action<string> Logger(string home)
        {
            string dir = Path.Combine(home, "data");
            object g = new object();
            return msg => { lock (g) { try { Directory.CreateDirectory(dir); File.AppendAllText(Path.Combine(dir, "nvr.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + msg + "\n"); } catch { } } Console.Error.WriteLine(msg); };
        }

        // config.json in the home folder (all optional):
        //   port, viewerUrl, ffmpeg, recordings, segmentSeconds (4-60, default 10), encoder ("auto" | name | "copy"),
        //   quality (Low/Normal/High), encoderSessions {nvenc, qsv, amf, vaapi}, vaapiDevice, motion ("auto" | true | false),
        //   motionFraction, retention {days, maxGb, totalGb, eventDays, diskGuardPercent}, cameras {<id>: {quality, maxKbps,
        //   encoder, days, maxGb, clockSync}}, clockSync (default true), meshNetworks (["10.0.0.0/8"]),
        //   mdns (default true: announce _camwall-nvr._tcp on the LAN), mdnsName
        void LoadConfig()
        {
            string f = Path.Combine(Home, "config.json");
            try { if (File.Exists(f)) Cfg = U.Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(f)); }
            catch (Exception e) { Log("config.json: " + e.Message + " (using defaults)"); }
        }

        public int SegmentSeconds { get { return (int)Math.Max(4, Math.Min(60, U.L(Cfg, "segmentSeconds", 10))); } }

        public Dictionary<string, object> CamCfg(string id) { return U.O(U.O(Cfg, "cameras"), id); }

        // ---- cameras: cached in nvr.db (encrypted: the dicts carry camera logins) so recording survives CamWall being away
        void LoadCachedCameras()
        {
            int n = 0;
            foreach (var r in Db.Query("SELECT id, data FROM cameras"))
            {
                try
                {
                    string json = Secrets.Unprotect(U.S(r, "data"));
                    if (json == null) continue;
                    var d = U.Json.Deserialize<Dictionary<string, object>>(json);
                    lock (camsLock) cams[U.S(r, "id")] = d;
                    n++;
                }
                catch { }
            }
            if (n > 0) Log("loaded " + n + " cached camera(s)");
        }

        void CamerasChanged(List<Dictionary<string, object>> list)
        {
            lock (camsLock) { cams.Clear(); foreach (var c in list) { string id = U.S(c, "id"); if (id != null) cams[id] = c; } }
            long now = Crypto.NowMs();
            Db.Tx(() =>
            {
                Db.Exec("DELETE FROM cameras");
                foreach (var c in list)
                {
                    string id = U.S(c, "id"); if (id == null) continue;
                    string mode = RecordModeOf(c);
                    Db.Exec("INSERT INTO cameras(id,name,record_mode,stream,profile,tz,version,synced_utc,data) VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8)",
                        id, U.S(c, "name"), mode, U.S(c, "recordStream"), U.S(c, "profile"), U.S(c, "tz"), S.CamWall.CamerasVersion, now, Secrets.Protect(U.Json.Serialize(c)));
                }
            });
            Log("camera list updated: " + list.Count + " camera(s)");
            Reconcile();
        }

        void ReloadDevCams()
        {
            try
            {
                var t = File.GetLastWriteTimeUtc(devCamsFile);
                if (t == devCamsStamp) return;
                devCamsStamp = t;
                var list = U.Json.Deserialize<List<Dictionary<string, object>>>(File.ReadAllText(devCamsFile));
                foreach (var c in list) c["dev"] = true;
                CamerasChanged(list);
            }
            catch (Exception e) { Log("dev cameras: " + e.Message); }
        }

        public List<Dictionary<string, object>> Cameras() { lock (camsLock) return new List<Dictionary<string, object>>(cams.Values); }
        public Dictionary<string, object> Camera(string id) { lock (camsLock) { Dictionary<string, object> c; return cams.TryGetValue(id ?? "", out c) ? c : null; } }
        public string CamName(string id) { var c = Camera(id); return c != null ? U.S(c, "name", id) : id; }

        // ---- accounts: the copy from CamWall, for signing in directly while CamWall is away
        void AccountsChanged(List<Dictionary<string, object>> users)
        {
            long now = Crypto.NowMs();
            Db.Tx(() =>
            {
                Db.Exec("DELETE FROM accounts");
                foreach (var u in users)
                    Db.Exec("INSERT OR REPLACE INTO accounts(user,role,permissions,password_hash,salt,stamp,synced_utc) VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6)",
                        U.S(u, "user"), U.S(u, "role"), U.Json.Serialize(U.A(u, "perms")), U.S(u, "hash"), U.S(u, "salt"), U.S(u, "stamp"), now);
            });
        }

        // ---- sessions: AddonServer's (a CamWall sign-on link, or POST /api/login with the account copy), or dev mode
        // on loopback.
        public Session CurrentSession(WebContext ctx)
        {
            var s = S.CurrentSession(ctx);
            if (s != null) return s;
            if (DevMode && ctx.Request.IsLoopback) return new Session { User = "dev", Role = "admin" };
            return null;
        }

        public void NotFound(WebContext ctx) { S.Bytes2(ctx, 404, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("not found")); }

        public bool Handle(WebContext ctx) { return S.Handle(ctx); }

        public void Shutdown()
        {
            running = false;
            S.Stop();
            StopRecording();
            Log("CamWall NVR stopped");
        }
    }
}
