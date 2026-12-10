// CamWall - web camera wall with PTZ control for IP cameras.
// Cameras come from AREDN mesh discovery, from the Settings page (inspect / network scan), or a snapshot URL.
// Compiled at startup by CamWall.ps1 together with CamWall.*.cs (Add-Type, C# 5 / .NET Framework 4.x;
// keep it C# 5 compatible: no $"", ?., out var, nameof, LINQ).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace CamWall
{
    public class HttpResult
    {
        public int Status;
        public string ContentType, Error, Server, Realm;
        public byte[] Body;
        public bool TimedOut;
        public string Text { get { return Body == null ? "" : Encoding.UTF8.GetString(Body); } }
    }

    public class Cred
    {
        public string User, Pass;
        public Cred() { }
        public Cred(string user, string pass) { User = user ?? ""; Pass = pass ?? ""; }
    }

    public partial class Camera
    {
        // persisted
        public string Id, Name, Ip, User, Pass, Source;
        public string Origin = "mesh";   // "mesh" (found by AREDN discovery) or "manual" (added in Settings)
        public string MeshName;          // mesh host name, for mesh cameras (Name may be renamed)
        public string DeviceUrl, MediaUrl, PtzUrl, PtzToken, GridSnap, HiSnap;
        public string GridMjpeg, HiMjpeg;           // live MJPEG for the wall / full screen (null = snapshots only)
        public string GridRtsp, HiRtsp;             // RTSP for the wall / full screen when that stream has no snapshot or MJPEG (pictures via ffmpeg)
        public string WallStream, FocusStream;      // StreamInfo keys chosen for the wall / full screen
        public List<StreamInfo> Streams = new List<StreamInfo>();
        public string Channel, ChannelName;         // one channel of a multi-channel device: its ONVIF video source token, "Channel 2"
        public Dictionary<string, string> ChannelPtz;   // runtime (inspect): each video source's PTZ profile token
        public string Speed = "mesh";               // "mesh" (gentle snapshots), "fast" (snapshots back to back), "live" (MJPEG)
        public bool Ptz;
        public bool ClockSync = true;              // keep the camera's clock right (when automatic sync is on)
        public bool HideOsd;                        // the camera's date/time overlay was hidden from Settings
        public string OsdBackup;                    // the overlays CamWall removed, to put them back
        public bool Record;                         // record with the NVR (shown only when an NVR is paired)
        public string RecordStream = "Sub";         // which stream the NVR records: "Sub", "Main", "Both" or "SD" (SD card only)
        public string RecordMainWhen = "always";    // when the NVR keeps the main stream: "always", "motion", "alerts" or "either"
        public bool LiveViaNvr;                     // take live video from the NVR's relay instead of the camera
        public bool RecordAudio;                    // the NVR records the camera's audio too (off by default: consent laws)
        public bool Overlays = true;                // CamWall AI detection overlays allowed on this camera (admin switch)
        public int OverlayDelayMs;                  // manual trim for the overlays' timing (+ later, - earlier), -2000..2000
        public string VideoCodec = "";              // live video codec override: "" (use the global choice), auto, av1, hevc, h264, original
        public int MainLimit = -1;                  // main streams CamWall may open at once on this camera's device (-1 default, 0 no limit)
        // runtime: the latest event an add-on reported, for the wall badge (kept 24 hours, in memory only)
        public string EventLabel, EventIcon, EventSeverity, EventId, EventText, EventFrom, EventUrl;
        public DateTime EventUtc = DateTime.MinValue;
        // runtime: the NVR's latest clock reading while it is clock keeper (POST /api/svc/clock)
        public Dictionary<string, object> NvrClock;
        public DateTime NvrClockUtc = DateTime.MinValue, NvrClockSyncedUtc = DateTime.MinValue;
        // runtime: camera clock (CamWall.Time.cs)
        public bool ClockKnown, ClockWaitingForHost, NtpByUs, NtpFailed;
        public long ClockOffsetMs;                  // camera UTC minus CamWall UTC
        public string ClockMethod, ClockTz, ClockMode, ClockNote = "", ClockApi;
        public string ClockReadOn;   // runtime only: the reading is the device's, taken on this other channel (null: on this camera)
        public DateTime ClockCheckedUtc = DateTime.MinValue, ClockSyncedUtc = DateTime.MinValue;
        public volatile bool ClockBusy, ClockDue = true;
        // runtime
        public int JpegViewers;   // feeds currently showing this camera as pictures (video viewers don't count)
        public volatile bool LiveActive;
        public readonly Queue<DateTime> FrameTimes = new Queue<DateTime>();
        public readonly object Lock = new object();
        public byte[] Jpeg;
        public int Seq;
        public DateTime LastOk = DateTime.MinValue, LastSaved = DateTime.MinValue, FirstSeen = DateTime.MinValue;
        public DateTime FocusUntil = DateTime.MinValue, HdUntil = DateTime.MinValue;
        public string Error = "";
        public string ProbeError;   // runtime (inspect): why the device's answer was incomplete (no media profiles); no fallback then
        public DateTime MainRefusedUntil = DateTime.MinValue;   // runtime: the camera refused another main stream (hub limit)
        public string MainRefusedWhy;
        public volatile VideoSession MainLimitedSession;   // runtime: a view on the sub stream because of the device's main stream limit
        public string MainLimitedNote;
        public int Failures;
        public bool LastWasHd;
        public volatile bool Removed;
        public readonly AutoResetEvent Wake = new AutoResetEvent(false);
        public bool PtzAvailable { get { return PtzUrl != null && PtzToken != null; } }
    }

    public static partial class Server
    {
        static string Root, DataDir, SnapDir, WwwDir;
        static Dictionary<string, object> Cfg;
        static readonly Dictionary<string, Camera> Cams = new Dictionary<string, Camera>(StringComparer.OrdinalIgnoreCase);
        static readonly object CamsLock = new object(), ProbeLock = new object(), StateLock = new object(), LogLock = new object();
        static readonly Dictionary<string, DateTime> ProbeAfter = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> Probing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly Semaphore ProbeSem = new Semaphore(8, 8);
        static readonly JsonCompat Json = new JsonCompat();
        // These can be changed from the Settings page; readers take a reference, writers replace the whole value.
        static string NoPtzPattern = "", ExcludePattern = "";
        static List<string> NodeUrls = new List<string>();
        static int GridMs = 3000;
        static List<string> ListenPrefixes;
        static int FocusMs, DiscoverySec, ReprobeSec;
        static string NodeStatus = "not checked yet";
        static DateTime LastDiscovery = DateTime.MinValue;
        static int MeshHostCount;
        static readonly AutoResetEvent DiscoveryWake = new AutoResetEvent(false);
        public static string ListenUrl = "", BrowserUrl = "";
        static string AppDir;
        public static readonly string Version = typeof(Server).Assembly.GetName().Version.ToString(3);
        public static bool ListenAll { get { return NetAccess != "local"; } }
        public static int Port { get { return RunPort; } }
        // The port this run listens on: Settings > Network's port, or a free one near it when another program holds it
        // (Ports.Choose); PortNote says why. PortHistory: the ports CamWall ran on, sent with introductions so add-ons
        // move their address for CamWall only from one of those.
        static int RunPort = 8088;
        static string PortNote;
        static List<int> PortHistory = new List<int>();
        public static void Stop() { Running = false; StopAllVideo(); }
        static volatile bool Running = true;

        static readonly string[] SnapPaths = {
            "/cgi-bin/snapshot.cgi?stream=0", "/cgi-bin/snapshot.cgi?stream=1", "/cgi-bin/snapshot.cgi",
            "/cgi-bin/api.cgi?cmd=onvifSnapPic&channel=0", "/snapshot.jpg", "/snap.jpg", "/image.jpg", "/jpg/image.jpg",
            "/axis-cgi/jpg/image.cgi", "/ISAPI/Streaming/channels/102/picture", "/ISAPI/Streaming/channels/101/picture",
            "/webcapture.jpg?command=snap&channel=1", "/tmpfs/auto.jpg" };

        // ------------------------------------------------------------ startup
        // appDir: the program and its www folder. homeDir: config.json and data/ (see Program.cs for where that is).
        public static void Start(string appDir, string homeDir)
        {
            AppDir = appDir;
            Root = homeDir;
            WwwDir = Path.Combine(appDir, "www");
            DataDir = Path.Combine(homeDir, "data");
            SnapDir = Path.Combine(DataDir, "snap");
            Directory.CreateDirectory(SnapDir);
            Cfg = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(Path.Combine(homeDir, "config.json")));
            ListenPrefixes = L(Cfg, "listen", new[] { "http://+:" + I(Cfg, "port", 8088) + "/" });
            FocusMs = I(Cfg, "focusIntervalMs", 1000);
            DiscoverySec = Math.Max(10, I(Cfg, "discoveryIntervalSec", 60));
            ReprobeSec = Math.Max(30, I(Cfg, "reprobeSec", 300));

            ServicePointManager.DefaultConnectionLimit = 64;
            ServicePointManager.Expect100Continue = false;
            // Cameras that redirect to HTTPS use self-signed certificates; accept them (private network, no other choice).
            ServicePointManager.ServerCertificateValidationCallback = delegate { return true; };

            Log("CamWall " + Version + " starting on " + System.Runtime.InteropServices.RuntimeInformation.OSDescription + ", data in " + homeDir);
            Secrets.Init(DataDir, Log);
            ChildProcesses.Init(DataDir, Log);
            LoadKey();
            LoadSettings();
            LoadState();
            LoadPeers();
            InitVideo();
            string pn;
            RunPort = Ports.Choose(NetPort, "CamWall", IsCamWall, Log, out pn);
            PortNote = pn;
            PortHistory = Ports.Record(DataDir, RunPort);
            ListenUrl = (NetAccess == "local" ? "http://localhost:" : "http://+:") + RunPort + "/";
            BrowserUrl = "http://localhost:" + RunPort + "/";
            Log("web interface on " + ListenUrl.Replace("+", "<all addresses>") + " - open " + BrowserUrl);
            InitMdns();
            AutoApplyNetwork();
            InitTime();
            StartThread(DiscoveryLoop, "discovery");
            InitAddonLaunch();   // CamWall.Launch.cs
        }

        static bool IsCamWall(int p) { string r = Ports.Probe(p, "/api/me"); return r != null && r.Contains("\"authRequired\""); }

        // The web server couldn't bind RunPort: move to the next candidate. false when there is none.
        public static bool NextPort()
        {
            string pn;
            int p = Ports.Next(NetPort, RunPort, "CamWall", IsCamWall, Log, out pn);
            if (p < 0) return false;
            RunPort = p; PortNote = pn;
            PortHistory = Ports.Record(DataDir, RunPort);
            ListenUrl = (NetAccess == "local" ? "http://localhost:" : "http://+:") + RunPort + "/";
            BrowserUrl = "http://localhost:" + RunPort + "/";
            if (Responder != null) foreach (var sv in Responder.Services) sv.Port = RunPort;
            Log("web interface on " + ListenUrl.Replace("+", "<all addresses>") + " - open " + BrowserUrl);
            return true;
        }

        static string S(Dictionary<string, object> d, string k, string def) { object v; return d != null && d.TryGetValue(k, out v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : def; }
        static int I(Dictionary<string, object> d, string k, int def)
        {
            object v;
            if (d == null || !d.TryGetValue(k, out v) || v == null) return def;
            try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); } catch { return def; }
        }
        static bool B(Dictionary<string, object> d, string k, bool def) { object v; return d != null && d.TryGetValue(k, out v) && v is bool ? (bool)v : def; }
        static List<string> L(Dictionary<string, object> d, string k, string[] def)
        {
            object v; var r = new List<string>();
            if (d != null && d.TryGetValue(k, out v) && v is IList) { foreach (var o in (IList)v) if (o != null) r.Add(Convert.ToString(o, CultureInfo.InvariantCulture)); }
            else r.AddRange(def);
            return r;
        }
        static List<Dictionary<string, object>> Items(Dictionary<string, object> d, string k)
        {
            object v; var r = new List<Dictionary<string, object>>();
            if (d != null && d.TryGetValue(k, out v) && v is IList)
                foreach (var o in (IList)v) { var od = o as Dictionary<string, object>; if (od != null) r.Add(od); }
            return r;
        }

        static Thread StartThread(ThreadStart fn, string name)
        {
            var t = new Thread(fn) { IsBackground = true, Name = name };
            t.Start();
            return t;
        }

        public static void Log(string msg)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg;
            lock (LogLock)
            {
                Console.WriteLine(line);
                try
                {
                    string f = Path.Combine(DataDir, "camwall.log");
                    if (File.Exists(f) && new FileInfo(f).Length > 5 * 1024 * 1024)
                    {
                        string old = f + ".old";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(f, old);
                    }
                    File.AppendAllText(f, line + Environment.NewLine);
                }
                catch { }
            }
        }

        // Text typed by users goes into the log; keep it to one short line.
        static string Clean(string s)
        {
            s = Regex.Replace(s ?? "", @"[\x00-\x1f\x7f]", "?");
            return s.Length > 80 ? s.Substring(0, 80) + "..." : s;
        }

        static void WriteAtomic(string f, string text)
        {
            string tmp = f + ".tmp";
            File.WriteAllText(tmp, text);
            if (File.Exists(f)) File.Delete(f);
            File.Move(tmp, f);
        }

        // ------------------------------------------------------------ HTTP client helpers
        public static HttpResult Http(string method, string url, ICredentials cred, int timeoutMs, byte[] body, string bodyType)
        {
            var res = new HttpResult();
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = method;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.Proxy = null;
                req.UserAgent = "CamWall/1.1";
                if (cred != null) { req.Credentials = cred; req.PreAuthenticate = true; }
                if (body != null)
                {
                    req.ContentType = bodyType;
                    req.ContentLength = body.Length;
                    using (var s = req.GetRequestStream()) s.Write(body, 0, body.Length);
                }
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    res.Status = (int)resp.StatusCode;
                    res.ContentType = resp.ContentType;
                    res.Server = resp.Headers["Server"];
                    res.Body = ReadAll(resp.GetResponseStream());
                }
            }
            catch (WebException we)
            {
                var r = we.Response as HttpWebResponse;
                if (r != null)
                {
                    res.Status = (int)r.StatusCode;
                    res.ContentType = r.ContentType;
                    res.Server = r.Headers["Server"];
                    res.Realm = Rx(r.Headers["WWW-Authenticate"] ?? "", "realm=\"([^\"]*)\"");
                    try { res.Body = ReadAll(r.GetResponseStream()); } catch { }
                    r.Close();
                    res.Error = "HTTP " + res.Status;
                }
                else
                {
                    res.Status = 0;
                    res.TimedOut = we.Status == WebExceptionStatus.Timeout;
                    res.Error = we.Status == WebExceptionStatus.Timeout ? "timed out" :
                                we.Status == WebExceptionStatus.ConnectFailure ? "connection failed" : we.Status.ToString();
                }
            }
            catch (Exception e) { res.Status = 0; res.Error = e.GetType().Name + ": " + e.Message; }
            return res;
        }

        static byte[] ReadAll(Stream s)
        {
            using (var ms = new MemoryStream())
            {
                var buf = new byte[32768]; int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    ms.Write(buf, 0, n);
                    if (ms.Length > 16 * 1024 * 1024) throw new IOException("response too large");
                }
                return ms.ToArray();
            }
        }

        static bool IsJpeg(byte[] b) { return b != null && b.Length > 1000 && b[0] == 0xFF && b[1] == 0xD8; }

        static string NotImage(HttpResult r)
        {
            if (r.Error != null) return r.Error;
            return "not an image" + (string.IsNullOrEmpty(r.ContentType) ? "" : " (" + r.ContentType + ")");
        }

        static ICredentials CredOf(string user, string pass) { return string.IsNullOrEmpty(user) ? null : new NetworkCredential(user, pass ?? ""); }

        static string XmlEsc(string s) { return Onvif.XmlEsc(s); }

        static HttpResult Soap(string url, string inner, string user, string pass, int timeoutMs)
        {
            return Soap(url, inner, user, pass, timeoutMs, NowUtc);
        }

        // createdUtc: the WS-Security timestamp, in the camera's time when its clock is known to be off (CamWall.Time.cs).
        // The envelope and WS-Security header are CamWall.Core's (Onvif.Envelope); the transport is CamWall's Http().
        static HttpResult Soap(string url, string inner, string user, string pass, int timeoutMs, DateTime createdUtc)
        {
            bool auth = !string.IsNullOrEmpty(user);
            return Http("POST", url, auth ? new NetworkCredential(user, pass ?? "") : null, timeoutMs,
                        Encoding.UTF8.GetBytes(Onvif.Envelope(inner, user, pass, createdUtc)), "application/soap+xml; charset=utf-8");
        }

        static string Rx(string text, string pattern)
        {
            var m = Regex.Match(text ?? "", pattern, RegexOptions.Singleline);
            return m.Success ? m.Groups[1].Value.Trim() : null;
        }

        static string XmlText(string xml, string tag)
        {
            string v = Rx(xml, @"<(?:\w+:)?" + tag + @">([^<]*)<");
            return string.IsNullOrEmpty(v) ? null : WebUtility.HtmlDecode(v);
        }

        // Cameras sometimes report URLs with an internal address; always talk to the address we reached them on.
        static string Rehost(string url, string host)
        {
            if (string.IsNullOrEmpty(url)) return url;
            Uri u;
            if (!Uri.TryCreate(WebUtility.HtmlDecode(url.Trim()), UriKind.Absolute, out u)) return null;
            var b = new UriBuilder(u) { Host = host };
            return b.Uri.AbsoluteUri;
        }

        static string HostPort(string host, int port, bool https)
        {
            return (https ? "https://" : "http://") + host + ((https ? port == 443 : port == 80) ? "" : ":" + port);
        }

        static string MakeId(string name) { return Regex.Replace((name ?? "").ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-'); }

        static void Note(Action<string> log, string msg) { if (log != null) log(msg); }

        static string Who(Cred c) { return string.IsNullOrEmpty(c.User) ? "(no login)" : "'" + c.User + "'"; }

        // The camera's last working login first, then the saved logins in order.
        static List<Cred> CredOrder(Camera c, List<Cred> creds)
        {
            var l = new List<Cred>();
            if (c.User != null) l.Add(new Cred(c.User, c.Pass));
            foreach (var cr in creds)
            {
                bool dup = false;
                foreach (var x in l) if (x.User == cr.User && x.Pass == cr.Pass) dup = true;
                if (!dup) l.Add(cr);
            }
            return l;
        }

        // ------------------------------------------------------------ mesh discovery
        static void DiscoveryLoop()
        {
            while (Running)
            {
                try { Discover(); } catch (Exception e) { Log("discovery error: " + e.Message); }
                DiscoveryWake.WaitOne(DiscoverySec * 1000);
            }
        }

        static void Discover()
        {
            List<KeyValuePair<string, string>> hosts = null;
            if (MeshEnabled)
            {
                string firstError = null;
                foreach (var nu in NodeUrls)
                {
                    // Older AREDN firmware: /cgi-bin/sysinfo.json; newer (e.g. OpenWrt One builds): /a/sysinfo. Same JSON.
                    foreach (var api in new[] { "/cgi-bin/sysinfo.json?hosts=1", "/a/sysinfo?hosts=1" })
                    {
                        var r = Http("GET", nu.TrimEnd('/') + api, null, 10000, null, null);
                        if (r.Status != 200)
                        {
                            if (firstError == null) firstError = nu + ": " + r.Error;
                            if (r.Status == 0) break;   // node not answering at all: don't try the other path
                            continue;
                        }
                        try
                        {
                            var d = Json.Deserialize<Dictionary<string, object>>(r.Text);
                            hosts = new List<KeyValuePair<string, string>>();
                            foreach (var hd in Items(d, "hosts"))
                                if (hd.ContainsKey("name") && hd.ContainsKey("ip"))
                                    hosts.Add(new KeyValuePair<string, string>(Convert.ToString(hd["name"]), Convert.ToString(hd["ip"])));
                            NodeStatus = "ok (" + S(d, "node", "?") + ")" + (hosts.Count <= 1 ? " - node sees no other mesh hosts; is it linked to the mesh?" : "");
                            MeshHostCount = hosts.Count;
                            if (!MeshNodeSeen) { MeshNodeSeen = true; SaveSettings(); }
                            break;
                        }
                        catch (Exception e) { if (firstError == null) firstError = nu + ": bad reply (" + e.Message + ")"; hosts = null; }
                    }
                    if (hosts != null) break;
                }
                if (hosts == null) NodeStatus = "unreachable (" + firstError + ")";
            }
            else { NodeStatus = "off"; MeshHostCount = 0; }

            foreach (var hd in Items(Cfg, "extraHosts"))
            {
                if (!hd.ContainsKey("name") || !hd.ContainsKey("ip")) continue;
                if (hosts == null) hosts = new List<KeyValuePair<string, string>>();
                hosts.Add(new KeyValuePair<string, string>(Convert.ToString(hd["name"]), Convert.ToString(hd["ip"])));
            }

            if (hosts == null) return; // node unreachable: keep everything we already know
            LastDiscovery = DateTime.UtcNow;
            string exclude = ExcludePattern;

            foreach (var h in hosts)
            {
                string name = h.Key, ip = h.Value;
                if (exclude.Length > 0 && Regex.IsMatch(name, exclude)) continue;
                lock (SettingsLock) if (Ignored.Contains(name)) continue;
                Camera c = null; bool known = false;
                lock (CamsLock)
                {
                    Cams.TryGetValue(MakeId(name), out c);
                    if (c != null && c.Origin != "mesh") { c = null; known = true; }
                    if (c == null)
                        foreach (var x in Cams.Values)
                            if (string.Equals(x.Ip, ip, StringComparison.OrdinalIgnoreCase) || string.Equals(x.Ip, name, StringComparison.OrdinalIgnoreCase)) { known = true; break; }
                }
                if (c != null)
                {
                    if (c.Ip != ip) UpdateIp(c, ip);
                    continue;
                }
                if (known) continue;   // already added by hand from Settings
                lock (ProbeLock)
                {
                    DateTime after;
                    if (Probing.Contains(name)) continue;
                    if (ProbeAfter.TryGetValue(name, out after) && after > DateTime.UtcNow) continue;
                    Probing.Add(name);
                }
                ThreadPool.QueueUserWorkItem(delegate
                {
                    ProbeSem.WaitOne();
                    try { Probe(name, ip); }
                    catch (Exception e) { Log("probe " + name + " failed: " + e.Message); SetProbeAfter(name, ReprobeSec); }
                    finally { ProbeSem.Release(); lock (ProbeLock) Probing.Remove(name); }
                });
            }
        }

        static void SetProbeAfter(string name, int sec) { lock (ProbeLock) ProbeAfter[name] = DateTime.UtcNow.AddSeconds(sec); }

        static void Probe(string name, string ip)
        {
            var c = new Camera { Id = MakeId(name), Name = name, MeshName = name, Ip = ip, Origin = "mesh" };
            bool authFailed, unreachable;
            bool ok = ProbeHost(c, CredList(), null, null, null, out authFailed, out unreachable);
            if (!ok)
            {
                // Unreachable hosts are likely just a bad mesh moment: check again soon.
                int again = unreachable ? 60 : ReprobeSec;
                if (authFailed) Log("camera " + name + " (" + ip + ") rejected all saved camera logins; will retry in " + again + "s");
                else Log("host " + name + " (" + ip + "): not a usable camera" + (unreachable ? " (not reachable)" : "") + (c.Error.Length > 0 ? " - " + c.Error.Trim() : "") + "; recheck in " + again + "s");
                SetProbeAfter(name, again);
                return;
            }
            string noPtz = NoPtzPattern;
            c.Ptz = c.PtzAvailable && !(noPtz.Length > 0 && Regex.IsMatch(name, noPtz));
            c.FirstSeen = DateTime.UtcNow;
            Log("found camera " + name + " (" + ip + ") via " + c.Source + (c.Ptz ? ", PTZ" : ", fixed") +
                " grid=" + c.GridSnap + (c.HiSnap != null ? " hd=" + c.HiSnap : ""));
            AddCamera(c);
            SaveState();
        }

        // ------------------------------------------------------------ probing one host (mesh discovery and the Settings "inspect" tool)
        static readonly int[] OnvifPorts = { 80, 8000, 8899, 2000, 8080, 5000, 8081, 10080, 8999 };
        static readonly int[] NonHttpPorts = { 554, 8554, 1935, 37777, 34567, 9000, 443, 8443 };

        // openPorts == null: mesh mode (no port scan; long timeouts for slow links).
        // info != null: collect details (model, streams) for the inspect tool. log: progress lines for the inspect tool.
        static bool ProbeHost(Camera c, List<Cred> creds, List<int> openPorts, Dictionary<string, object> info, Action<string> log,
                              out bool authFailed, out bool unreachable)
        {
            authFailed = false; unreachable = false;
            if (creds == null || creds.Count == 0) creds = new List<Cred> { new Cred("", "") };
            bool ok = ProbeOnvif(c, creds, openPorts, info, log, ref authFailed, ref unreachable);
            // ProbeError: the device answered but its reply can't be trusted (no media profiles): no snapshot-only fallback
            if (!ok && !unreachable && !authFailed && c.ProbeError == null) ok = ProbeHttp(c, creds, HttpBases(c.Ip, openPorts), log, ref authFailed);
            if (ok && openPorts != null) FindMjpeg(c, HttpBases(c.Ip, openPorts), log);   // inspect only: mesh links are too slow for live video
            if (ok)
            {
                AssignRoles(c.Streams);
                ChooseDefaultStreams(c);
                if (info != null)
                {
                    var l = new List<object>();
                    foreach (var s in c.Streams) l.Add(s.ToDict());
                    info["streams"] = l;
                }
            }
            return ok;
        }

        static void AddStream(Camera c, StreamInfo s)
        {
            // Cameras often list the same video several times (with/without audio, per codec): keep one of each.
            foreach (var x in c.Streams)
                if (x.Width == s.Width && x.Height == s.Height && x.Encoding == s.Encoding && x.Snapshot == s.Snapshot && x.Source == s.Source) return;
            if (s.Key == null) s.Key = "s" + (c.Streams.Count + 1);
            c.Streams.Add(s);
        }

        static List<string> HttpBases(string host, List<int> openPorts)
        {
            var l = new List<string>();
            if (openPorts == null) { l.Add("http://" + host); return l; }
            foreach (int p in new[] { 80, 8080, 81, 88, 8000, 8081, 8888, 443, 8443 })
                if (openPorts.Contains(p)) l.Add(HostPort(host, p, p == 443 || p == 8443));
            return l;
        }

        const int ProfilesTimeoutMs = 60000;   // GetProfiles: hubs can be slow (other ONVIF calls keep short timeouts)

        static bool ProbeOnvif(Camera c, List<Cred> creds, List<int> openPorts, Dictionary<string, object> info, Action<string> log,
                               ref bool authFailed, ref bool unreachable)
        {
            const string ns = "http://www.onvif.org/ver10/device/wsdl";
            var ports = new List<int>();
            if (openPorts == null) ports.AddRange(new[] { 80, 8000, 8899, 2000 });
            else
            {
                foreach (int p in OnvifPorts) if (openPorts.Contains(p)) ports.Add(p);
                foreach (int p in openPorts) if (!ports.Contains(p) && Array.IndexOf(NonHttpPorts, p) < 0) ports.Add(p);
            }
            string svc = null;
            for (int i = 0; i < ports.Count && svc == null; i++)
            {
                string url = HostPort(c.Ip, ports[i], false) + "/onvif/device_service";
                DateTime t0 = NowUtc;
                var r = Soap(url, "<GetSystemDateAndTime xmlns=\"" + ns + "\"/>", null, null, openPorts == null ? (i == 0 ? 25000 : 10000) : 8000);
                DateTime t1 = NowUtc;
                if (openPorts == null && i == 0 && r.TimedOut) { unreachable = true; return false; }
                if (r.Text.Contains("Envelope"))
                {
                    svc = url;
                    // Cameras reject ONVIF logins stamped far from their own clock: log in using the camera's time.
                    DateTime cam;
                    string utc = Rx(r.Text, @"<(?:\w+:)?UTCDateTime>(.*?)</(?:\w+:)?UTCDateTime>");
                    if (utc != null && ParseOnvifDateTime(utc, out cam))
                    {
                        var cr = new ClockReading(); Finish(cr, cam.AddMilliseconds(500), t0, t1);
                        c.ClockKnown = true; c.ClockOffsetMs = cr.OffsetMs; c.ClockMethod = "onvif";
                        if (Math.Abs(cr.OffsetMs) > SyncThresholdMs) Note(log, "The camera's clock is " + Describe(cr.OffsetMs, "onvif") + ".");
                    }
                }
                else if (i == 0) c.Error = "onvif:" + (r.Error ?? "HTTP " + r.Status);
            }
            if (svc == null) { Note(log, "No ONVIF service found; trying common snapshot addresses instead."); return false; }
            Note(log, "ONVIF service found at " + svc);

            HttpResult caps = null, devInfo = null;
            foreach (var cr in creds)
            {
                DateTime stamp = NowUtc.AddMilliseconds(c.ClockKnown ? c.ClockOffsetMs : 0);
                var r = Soap(svc, "<GetCapabilities xmlns=\"" + ns + "\"><Category>All</Category></GetCapabilities>", cr.User, cr.Pass, 25000, stamp);
                if (r.Status == 200 && r.Text.Contains("XAddr"))
                {
                    // Some devices (the Reolink hub) answer GetCapabilities without checking the login: the login counts
                    // only once a call that needs it works too.
                    var di = Soap(svc, "<GetDeviceInformation xmlns=\"" + ns + "\"/>", cr.User, cr.Pass, 15000, NowUtc.AddMilliseconds(c.ClockKnown ? c.ClockOffsetMs : 0));
                    if (NotAuthorized(di))
                    {
                        string why = SoapWhy(di);
                        c.Error = "GetDeviceInformation: " + why;
                        Note(log, "Login " + Who(cr) + " rejected: GetDeviceInformation answered " + why + " (the device answers GetCapabilities without checking the login).");
                        continue;
                    }
                    if (di.Status == 0) { c.Error = "GetDeviceInformation: " + di.Error; Note(log, "The device stopped answering (" + di.Error + ")."); unreachable = true; return false; }
                    c.User = cr.User; c.Pass = cr.Pass; caps = r;
                    if (di.Status == 200) { devInfo = di; Note(log, "Login " + Who(cr) + " accepted."); }
                    else Note(log, "Login " + Who(cr) + " accepted for GetCapabilities; GetDeviceInformation failed (" + SoapWhy(di) + "), so the login isn't confirmed yet.");
                    break;
                }
                c.Error = "GetCapabilities: " + (r.Error ?? "HTTP " + r.Status);
                Note(log, "Login " + Who(cr) + " rejected (" + SoapWhy(r) + ").");
                if (r.Status == 0) { unreachable = true; return false; }
            }
            if (caps == null) { authFailed = true; return false; }

            c.DeviceUrl = svc;
            c.MediaUrl = Rehost(Rx(caps.Text, @"<(?:\w+:)?Media>\s*<(?:\w+:)?XAddr>([^<]+)<"), c.Ip);
            c.PtzUrl = Rehost(Rx(caps.Text, @"<(?:\w+:)?PTZ>\s*<(?:\w+:)?XAddr>([^<]+)<"), c.Ip);
            c.Source = "onvif";
            Note(log, c.PtzUrl != null ? "Camera reports PTZ (pan/tilt/zoom) support." : "No PTZ: fixed camera.");

            if (info != null)
            {
                var di = devInfo ?? SoapCam(c, svc, "<GetDeviceInformation xmlns=\"" + ns + "\"/>", 15000);
                info["manufacturer"] = XmlText(di.Text, "Manufacturer");
                info["model"] = XmlText(di.Text, "Model");
                info["firmware"] = XmlText(di.Text, "FirmwareVersion");
                var sc = SoapCam(c, svc, "<GetScopes xmlns=\"" + ns + "\"/>", 15000);
                string nm = Rx(sc.Text, @"onvif://www\.onvif\.org/name/([^<\s]+)");
                if (!string.IsNullOrEmpty(nm)) info["onvifName"] = Uri.UnescapeDataString(nm).Replace('_', ' ');
                if (info["model"] != null) Note(log, "Device: " + info["manufacturer"] + " " + info["model"] + (info["firmware"] != null ? " (firmware " + info["firmware"] + ")" : ""));
            }

            var snaps = new List<KeyValuePair<string, int>>();
            var profiles = new List<Dictionary<string, object>>();
            if (c.MediaUrl != null)
            {
                const string mns = "http://www.onvif.org/ver10/media/wsdl";
                // Hubs can take long to list their streams while other programs read them (the Reolink Home Hub often
                // over 25 s): a long wait, and one more try when there was no answer.
                Note(log, "Waiting for the device to list its streams...");
                var prof = SoapCam(c, c.MediaUrl, "<GetProfiles xmlns=\"" + mns + "\"/>", ProfilesTimeoutMs);
                if (prof.Status == 0)
                {
                    Note(log, "No list after " + (prof.TimedOut ? ProfilesTimeoutMs / 1000 + " s" : "a while") + " (" + (prof.Error ?? "no answer") + "); asking once more...");
                    Log("camera " + c.Ip + ": ONVIF GetProfiles: " + (prof.Error ?? "no answer") + "; trying once more");
                    prof = SoapCam(c, c.MediaUrl, "<GetProfiles xmlns=\"" + mns + "\"/>", ProfilesTimeoutMs);
                }
                var ms = Regex.Matches(prof.Text, @"<(?:\w+:)?Profiles\b[^>]*\btoken=""([^""]+)""");
                if (ms.Count == 0)
                {
                    // The device has a media service but listed no profiles: a refused login, a busy hub or a bad reply.
                    // Never fall back to a snapshot-only camera here: that hides the video and the channels.
                    string why = prof.Status == 200 && !prof.Text.Contains("Fault") ? "the reply listed no profiles" : SoapWhy(prof);
                    c.Error = "GetProfiles: " + why;
                    Note(log, "GetProfiles failed: " + why + ".");
                    Log("camera " + c.Ip + ": ONVIF GetProfiles failed: " + why);
                    if (NotAuthorized(prof)) { authFailed = true; return false; }
                    if (prof.Status == 0 && prof.TimedOut)
                    {
                        c.ProbeError = "The device took too long to list its streams (over " + ProfilesTimeoutMs / 1000 + " s). Try again; hubs can be slow while other programs use them.";
                        return false;
                    }
                    if (prof.Status == 0) { unreachable = true; return false; }
                    c.ProbeError = "The device returned no media profiles: " + why + ". Try again in a moment; if it keeps happening, restart the device.";
                    return false;
                }
                var ptzBySource = new Dictionary<string, string>();
                var firstBySource = new Dictionary<string, string>();
                for (int i = 0; i < ms.Count; i++)
                {
                    string token = ms[i].Groups[1].Value;
                    int end = i + 1 < ms.Count ? ms[i + 1].Index : prof.Text.Length;
                    string seg = prof.Text.Substring(ms[i].Index, end - ms[i].Index);
                    if (c.PtzToken == null && seg.Contains("PTZConfiguration")) c.PtzToken = token;
                    // the video source: one per physical camera (channel) of an NVR or hub
                    string source = Onvif.VideoSourceToken(seg) ?? "";
                    if (!firstBySource.ContainsKey(source)) firstBySource[source] = token;
                    if (!ptzBySource.ContainsKey(source) && seg.Contains("PTZConfiguration")) ptzBySource[source] = token;
                    // the video encoder section holds the stream's real size and codec
                    string venc = Rx(seg, @"(<(?:\w+:)?VideoEncoderConfiguration\b.*?</(?:\w+:)?VideoEncoderConfiguration>)") ?? "";
                    if (venc.Length == 0) { Note(log, "Profile '" + token + "' has no video (audio only); skipped."); continue; }
                    var si = new StreamInfo { Key = token, Name = XmlText(seg, "Name") ?? token, Encoding = NormEncoding(XmlText(venc, "Encoding")),
                                              Source = source.Length > 0 ? source : null };
                    int.TryParse(Rx(venc, @"<(?:\w+:)?Width>(\d+)<") ?? "0", out si.Width);
                    int.TryParse(Rx(venc, @"<(?:\w+:)?Height>(\d+)<") ?? "0", out si.Height);
                    var pi = new Dictionary<string, object> { { "token", token } };
                    if (si.Width > 0) pi["resolution"] = si.Width + "x" + si.Height;
                    var su = SoapCam(c, c.MediaUrl, "<GetSnapshotUri xmlns=\"" + mns + "\"><ProfileToken>" + XmlEsc(token) + "</ProfileToken></GetSnapshotUri>", 25000);
                    string uri = Rehost(Rx(su.Text, @"<(?:\w+:)?Uri>([^<]+)<"), c.Ip);
                    if (info != null)
                    {
                        var st = SoapCam(c, c.MediaUrl, "<GetStreamUri xmlns=\"" + mns + "\"><StreamSetup><Stream xmlns=\"http://www.onvif.org/ver10/schema\">RTP-Unicast</Stream>" +
                                      "<Transport xmlns=\"http://www.onvif.org/ver10/schema\"><Protocol>RTSP</Protocol></Transport></StreamSetup><ProfileToken>" + XmlEsc(token) + "</ProfileToken></GetStreamUri>",
                                      15000);
                        si.Rtsp = Rehost(Rx(st.Text, @"<(?:\w+:)?Uri>([^<]+)<"), c.Ip);
                    }
                    profiles.Add(pi);
                    string label = "'" + si.Name + "'" + (si.Width > 0 ? " " + si.Width + "x" + si.Height : "") + (si.Encoding != null ? " " + si.Encoding : "");
                    if (uri == null) { c.Error += " snapuri(" + token + "):" + (su.Error ?? "none"); AddStream(c, si); continue; }
                    // several profiles often share one snapshot address: fetch it once
                    StreamInfo same = null;
                    foreach (var x in c.Streams) if (x.Snapshot == uri) same = x;
                    if (same != null) { si.Snapshot = uri; si.SnapKB = same.SnapKB; AddStream(c, si); Note(log, "Stream " + label + ": same snapshot as '" + same.Name + "'."); continue; }
                    var img = FetchSnap(c, uri, creds);
                    if (img.Status == 200 && IsJpeg(img.Body))
                    {
                        snaps.Add(new KeyValuePair<string, int>(uri, img.Body.Length));
                        si.Snapshot = uri; si.SnapKB = img.Body.Length / 1024;
                        int jw, jh;
                        if (si.Width == 0 && JpegSize(img.Body, out jw, out jh)) { si.Width = jw; si.Height = jh; }
                        Note(log, "Stream " + label + ": snapshot works (" + si.SnapKB + " KB).");
                    }
                    else
                    {
                        string why = NotImage(img);
                        c.Error += " snap(" + token + "):" + why;
                        Note(log, "Stream " + label + ": snapshot failed (" + why + ").");
                    }
                    AddStream(c, si);
                }
                if (c.PtzToken == null && ms.Count > 0) c.PtzToken = ms[0].Groups[1].Value;
                // Reolink hubs and NVRs: their own API says which slots hold a camera (an asleep battery camera too)
                var keepSources = new HashSet<string>();
                if (firstBySource.Count > 1 && IsReolink(devInfo, info))
                {
                    var hub = ReolinkChannels(c, log);
                    if (hub != null) keepSources = ApplyHubChannels(c, hub, log);
                }
                if (firstBySource.Count > 1) DropEmptyChannels(c, log, keepSources);
                if (firstBySource.Count > 1) PtzPerChannel(c, firstBySource, ptzBySource, log);
            }
            if (info != null) info["profiles"] = profiles;
            if (snaps.Count == 0)
            {
                Note(log, "ONVIF gave no working snapshot; trying common snapshot addresses.");
                bool af = false;
                if (!ProbeHttp(c, creds, HttpBases(c.Ip, openPorts), log, ref af)) { authFailed = af; return false; }
                c.Source = "onvif+http";
                return true;
            }
            ChooseSnaps(c, snaps);
            return true;
        }

        static bool IsReolink(HttpResult devInfo, Dictionary<string, object> info)
        {
            string m = (devInfo != null ? XmlText(devInfo.Text, "Manufacturer") : null) ?? (info != null && info.ContainsKey("manufacturer") ? info["manufacturer"] as string : null);
            return m != null && m.IndexOf("reolink", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // Why a SOAP call failed, in plain words: the HTTP status (401 named as a wrong login) and the fault text.
        static string SoapWhy(HttpResult r)
        {
            if (r.Status == 0) return r.Error ?? "no answer";
            string fault = Rx(r.Text, @"<(?:\w+:)?Text[^>]*>([^<]+)<") ?? Rx(r.Text, @"<(?:\w+:)?Subcode>.*?<(?:\w+:)?Value>([^<]+)<");
            if (fault != null) fault = WebUtility.HtmlDecode(fault);
            string head = r.Status == 401 ? "HTTP 401: wrong user name or password" : r.Status == 200 ? "" : "HTTP " + r.Status;
            if (fault == null) return head.Length > 0 ? head : "no reason given";
            return head.Length > 0 ? head + " (" + fault + ")" : fault;
        }

        // An ONVIF reply that means "wrong login": HTTP 401/403, or a SOAP fault NotAuthorized / sender not authorized.
        static bool NotAuthorized(HttpResult r)
        {
            if (r.Status == 401 || r.Status == 403) return true;
            string t = r.Text ?? "";
            return t.Contains("Fault") && Regex.IsMatch(t, @"NotAuthorized|not\s*authori[sz]ed|FailedAuthentication|Authority failure", RegexOptions.IgnoreCase);
        }

        // Snapshot with the camera's login; on 401 try the other saved logins (some cameras accept anything over ONVIF).
        static HttpResult FetchSnap(Camera c, string url, List<Cred> creds)
        {
            var r = Http("GET", url, CredOf(c.User, c.Pass), 45000, null, null);
            if (r.Status != 401 || creds == null) return r;
            foreach (var cr in creds)
            {
                if (cr.User == c.User && cr.Pass == c.Pass) continue;
                var r2 = Http("GET", url, CredOf(cr.User, cr.Pass), 45000, null, null);
                if (r2.Status == 200 && IsJpeg(r2.Body)) { c.User = cr.User; c.Pass = cr.Pass; return r2; }
                if (r2.Status != 401) return r2;
            }
            return r;
        }

        static bool ProbeHttp(Camera c, List<Cred> creds, List<string> bases, Action<string> log, ref bool authFailed)
        {
            var snaps = new List<KeyValuePair<string, int>>();
            foreach (var b in bases)
            {
                bool dead = false;
                foreach (var path in SnapPaths)
                {
                    string url = b + path;
                    bool got401 = false, gotOther = false;
                    foreach (var cr in CredOrder(c, creds))
                    {
                        var r = Http("GET", url, CredOf(cr.User, cr.Pass), 30000, null, null);
                        if (r.Status == 0) { c.Error += " http:" + r.Error; dead = true; break; }   // not answering HTTP here
                        if (r.Status == 200 && IsJpeg(r.Body))
                        {
                            c.User = cr.User; c.Pass = cr.Pass; gotOther = true;
                            snaps.Add(new KeyValuePair<string, int>(url, r.Body.Length));
                            var si = new StreamInfo { Key = "snap" + snaps.Count, Name = path, Encoding = "JPEG", Snapshot = url, SnapKB = r.Body.Length / 1024 };
                            JpegSize(r.Body, out si.Width, out si.Height);
                            AddStream(c, si);
                            Note(log, "Snapshot works: " + url + " (" + r.Body.Length / 1024 + " KB, login " + Who(cr) + ")");
                            break;
                        }
                        if (r.Status == 401) { got401 = true; continue; }
                        gotOther = true; break;                         // 404 etc: try next path
                    }
                    if (dead) break;
                    if (got401 && !gotOther) { authFailed = true; Note(log, "Snapshot address " + url + " rejected every login; stopping to avoid locking the camera."); break; }
                    if (snaps.Count >= 2) break;
                }
                if (authFailed || snaps.Count > 0) break;
            }
            if (snaps.Count == 0) { if (!authFailed) Note(log, "None of the common snapshot addresses returned an image."); return false; }
            if (c.Source == null) c.Source = "http";
            ChooseSnaps(c, snaps);
            return true;
        }

        static void ChooseSnaps(Camera c, List<KeyValuePair<string, int>> snaps)
        {
            // Firmware labels are unreliable, so pick by actual size: smallest for the wall, largest for HD view.
            snaps.Sort(delegate(KeyValuePair<string, int> a, KeyValuePair<string, int> b) { return a.Value.CompareTo(b.Value); });
            c.GridSnap = snaps[0].Key;
            var hi = snaps[snaps.Count - 1];
            c.HiSnap = (hi.Key != c.GridSnap && hi.Value > snaps[0].Value * 1.3) ? hi.Key : null;
        }

        static void UpdateIp(Camera c, string ip)
        {
            Log("camera " + c.Name + " moved " + c.Ip + " -> " + ip);
            lock (c.Lock)
            {
                c.Ip = ip;
                c.DeviceUrl = Rehost(c.DeviceUrl, ip); c.MediaUrl = Rehost(c.MediaUrl, ip); c.PtzUrl = Rehost(c.PtzUrl, ip);
                c.GridSnap = Rehost(c.GridSnap, ip); c.HiSnap = Rehost(c.HiSnap, ip);
                c.GridMjpeg = Rehost(c.GridMjpeg, ip); c.HiMjpeg = Rehost(c.HiMjpeg, ip);
                c.GridRtsp = Rehost(c.GridRtsp, ip); c.HiRtsp = Rehost(c.HiRtsp, ip);
                foreach (var s in c.Streams) { s.Snapshot = Rehost(s.Snapshot, ip); s.Mjpeg = Rehost(s.Mjpeg, ip); s.Rtsp = Rehost(s.Rtsp, ip); }
            }
            c.Wake.Set();
            SaveState();
        }

        static void AddCamera(Camera c)
        {
            lock (CamsLock)
            {
                if (Cams.ContainsKey(c.Id)) return;
                Cams[c.Id] = c;
            }
            string f = Path.Combine(SnapDir, c.Id + ".jpg");
            if (c.Jpeg == null && File.Exists(f))
            {
                try { c.Jpeg = File.ReadAllBytes(f); c.Seq = 1; c.LastOk = File.GetLastWriteTimeUtc(f); c.Failures = 1; c.Error = "waiting for first update"; }
                catch { }
            }
            StartThread(delegate { PollLoop(c); }, "poll-" + c.Id);
        }

        // ------------------------------------------------------------ polling
        // Speeds: "mesh" = a snapshot every GridMs on the wall, every FocusMs full screen (gentle on radio links);
        // "fast" = snapshots back to back while someone watches; "live" = an MJPEG stream while someone watches.
        // Nobody watching: every camera drops to one snapshot per GridMs, just to keep its status and last picture.
        static void PollLoop(Camera c)
        {
            while (Running && !c.Removed)
            {
                DateTime start = DateTime.UtcNow;
                string liveUrl; bool liveHd;
                if (WantedLive(c, out liveUrl, out liveHd))
                {
                    string u, p;
                    lock (c.Lock) { u = c.User; p = c.Pass; }
                    RunMjpeg(c, liveUrl, liveHd, u, p);
                    continue;
                }
                string rtspLive; bool rtspHd; int rtspFps;
                if (WantedRtspPictures(c, out rtspLive, out rtspHd, out rtspFps))
                {
                    string u, p;
                    lock (c.Lock) { u = c.User; p = c.Pass; }
                    RunRtspPictures(c, rtspLive, rtspHd, rtspFps, u, p);   // CamWall.Rtsp.cs
                    continue;
                }
                bool focus = c.FocusUntil > start;
                bool watched = focus || c.JpegViewers > 0;
                bool hd = c.HdUntil > start && (c.HiSnap != null || c.HiMjpeg != null || c.HiRtsp != null);
                string url, mjpeg, rtsp, user, pass;
                lock (c.Lock) { url = hd ? c.HiSnap : c.GridSnap; mjpeg = hd ? c.HiMjpeg : c.GridMjpeg; rtsp = hd ? c.HiRtsp : c.GridRtsp; user = c.User; pass = c.Pass; }
                HttpResult r = url != null ? Http("GET", url, CredOf(user, pass), hd ? 60000 : 30000, null, null)
                             : mjpeg != null ? MjpegSnapshot(mjpeg, user, pass, 15000)
                             : rtsp != null ? RtspSnapshot(c, rtsp, user, pass, 20000)
                             : new HttpResult { Error = "no picture address" };
                if (c.Removed) break;
                if (r.Status == 200 && IsJpeg(r.Body)) NewFrame(c, r.Body, hd);
                else
                {
                    int f;
                    lock (c.Lock) { f = ++c.Failures; c.Error = r.Status == 200 ? NotImage(r) : r.Error; }
                    if (f == 3) Log("camera " + c.Name + " offline: " + c.Error);
                    if (r.Status == 401 && f % 10 == 1 && url != null) RetryPasswords(c, url);
                }
                int wait;
                if (!watched) wait = GridMs;
                else if (c.Speed == "mesh") wait = focus ? FocusMs : GridMs;
                else wait = focus ? 0 : 500;   // fast (or live without a stream): as fast as the camera answers
                if (url == null && mjpeg == null && rtsp != null && (!watched || c.Speed == "mesh")) wait = Math.Max(wait, watched ? FocusMs : RtspIdleMs);   // each picture opens the stream
                if (c.Failures > 0) wait = Math.Min(30000, Math.Max(wait, 2000 << Math.Min(c.Failures - 1, 4)));
                int elapsed = (int)(DateTime.UtcNow - start).TotalMilliseconds;
                int sleep = focus && c.Failures == 0 ? Math.Max(c.Speed == "mesh" ? 50 : 30, wait - elapsed) : wait;
                c.Wake.WaitOne(sleep);
            }
        }

        static void RetryPasswords(Camera c, string url)
        {
            foreach (var cr in CredList())
            {
                if (cr.User == c.User && cr.Pass == c.Pass) continue;
                var r = Http("GET", url, CredOf(cr.User, cr.Pass), 30000, null, null);
                if (r.Status == 200 && IsJpeg(r.Body)) { Log("camera " + c.Name + " password changed; using another saved login"); lock (c.Lock) { c.User = cr.User; c.Pass = cr.Pass; } SaveState(); return; }
                if (r.Status != 401) return;
            }
        }

        static void SaveSnap(Camera c)
        {
            try
            {
                byte[] b; lock (c.Lock) b = c.Jpeg;
                string f = Path.Combine(SnapDir, c.Id + ".jpg"), tmp = f + ".tmp";
                File.WriteAllBytes(tmp, b);
                if (File.Exists(f)) File.Delete(f);
                File.Move(tmp, f);
                c.LastSaved = DateTime.UtcNow;
            }
            catch { }
        }

        // ------------------------------------------------------------ state persistence
        static void SaveState()
        {
            var list = new List<Dictionary<string, object>>();
            lock (CamsLock)
                foreach (var c in Cams.Values)
                    lock (c.Lock)
                    {
                        var streams = new List<object>();
                        foreach (var s in c.Streams) { var d = s.ToDict(); d.Remove("label"); streams.Add(d); }
                        list.Add(new Dictionary<string, object> {
                            {"id",c.Id},{"name",c.Name},{"ip",c.Ip},{"user",c.User},{"pass",Secrets.Protect(c.Pass)},{"source",c.Source},
                            {"origin",c.Origin},{"meshName",c.MeshName},{"speed",c.Speed},
                            {"deviceUrl",c.DeviceUrl},{"mediaUrl",c.MediaUrl},{"ptzUrl",c.PtzUrl},{"ptzToken",c.PtzToken},
                            {"gridSnap",c.GridSnap},{"hiSnap",c.HiSnap},{"gridMjpeg",c.GridMjpeg},{"hiMjpeg",c.HiMjpeg},{"gridRtsp",c.GridRtsp},{"hiRtsp",c.HiRtsp},
                            {"wallStream",c.WallStream},{"focusStream",c.FocusStream},{"streams",streams},{"ptz",c.Ptz},{"channel",c.Channel},{"channelName",c.ChannelName},
                            {"clockSync",c.ClockSync},{"hideOsd",c.HideOsd},{"osdBackup",c.OsdBackup},
                            {"record",c.Record},{"recordStream",c.RecordStream},{"recordMainWhen",c.RecordMainWhen},{"liveViaNvr",c.LiveViaNvr},{"videoCodec",c.VideoCodec},{"overlays",c.Overlays},
                            {"recordAudio",c.RecordAudio},{"mainLimit",c.MainLimit},{"overlayDelayMs",c.OverlayDelayMs} });
                    }
            BumpCameras();   // the add-ons re-pull the list when this version changes
            lock (StateLock)
            {
                try { WriteAtomic(Path.Combine(DataDir, "cameras.json"), Json.Serialize(list)); }
                catch (Exception e) { Log("could not save state: " + e.Message); }
            }
        }

        static void LoadState()
        {
            string f = Path.Combine(DataDir, "cameras.json");
            if (!File.Exists(f)) return;
            try
            {
                var list = Json.Deserialize<List<Dictionary<string, object>>>(File.ReadAllText(f));
                bool legacy = false;
                foreach (var d in list)
                {
                    var c = new Camera {
                        Id = S(d, "id", null), Name = S(d, "name", null), Ip = S(d, "ip", null), User = S(d, "user", ""), Pass = Secrets.Unprotect(S(d, "pass", null)),
                        Source = S(d, "source", null), Origin = S(d, "origin", "mesh"),
                        DeviceUrl = S(d, "deviceUrl", null), MediaUrl = S(d, "mediaUrl", null), PtzUrl = S(d, "ptzUrl", null), PtzToken = S(d, "ptzToken", null),
                        GridSnap = S(d, "gridSnap", null), HiSnap = S(d, "hiSnap", null),
                        GridMjpeg = S(d, "gridMjpeg", null), HiMjpeg = S(d, "hiMjpeg", null), GridRtsp = S(d, "gridRtsp", null), HiRtsp = S(d, "hiRtsp", null),
                        WallStream = S(d, "wallStream", null), FocusStream = S(d, "focusStream", null),
                        Channel = S(d, "channel", null), ChannelName = S(d, "channelName", null) };
                    c.MeshName = S(d, "meshName", c.Origin == "mesh" ? c.Name : null);
                    c.Speed = S(d, "speed", c.Origin == "mesh" ? "mesh" : "fast");
                    c.ClockSync = B(d, "clockSync", true); c.HideOsd = B(d, "hideOsd", false); c.OsdBackup = S(d, "osdBackup", null);
                    c.Record = B(d, "record", false); c.RecordStream = S(d, "recordStream", "Sub"); c.RecordMainWhen = MainWhen(S(d, "recordMainWhen", "always"));
                    c.LiveViaNvr = B(d, "liveViaNvr", false); c.VideoCodec = S(d, "videoCodec", ""); c.Overlays = B(d, "overlays", true);
                    c.RecordAudio = B(d, "recordAudio", false);
                    c.MainLimit = Math.Max(-1, Math.Min(16, I(d, "mainLimit", -1)));
                    c.OverlayDelayMs = Math.Max(-2000, Math.Min(2000, I(d, "overlayDelayMs", 0)));
                    foreach (var sd in Items(d, "streams")) c.Streams.Add(StreamInfo.FromDict(sd));
                    if (c.Streams.Count > 0) AssignRoles(c.Streams); else StreamsFromUrls(c);
                    string pw = S(d, "pass", null);
                    if (pw != null && !pw.StartsWith("dpapi:")) legacy = true;
                    bool saved = B(d, "ptz", false);
                    // mesh cameras: re-apply the no-PTZ name rule in case it was changed
                    c.Ptz = saved && c.PtzAvailable && !(c.Origin == "mesh" && NoPtzPattern.Length > 0 && Regex.IsMatch(c.Name, NoPtzPattern));
                    if (c.Id != null && (c.GridSnap != null || c.GridMjpeg != null || c.GridRtsp != null)) AddCamera(c);
                    string chw = c.Id != null ? ChannelWarning(c) : null;
                    if (chw != null) Log("camera '" + c.Name + "': " + chw);
                }
                Log("restored " + list.Count + " camera(s) from " + f);
                BumpCameras();   // an add-on that asked before the restore must see the list change
                if (legacy) SaveState();   // re-save so camera passwords are encrypted on disk
            }
            catch (Exception e) { Log("could not load state: " + e.Message); }
        }

        // ------------------------------------------------------------ PTZ
        const string PtzNs = "http://www.onvif.org/ver20/ptz/wsdl", SchemaNs = "http://www.onvif.org/ver10/schema";

        static string F(double v) { return Math.Max(-1, Math.Min(1, v)).ToString("0.###", CultureInfo.InvariantCulture); }

        static HttpResult PtzCall(Camera c, string inner) { return SoapCam(c, c.PtzUrl, inner, 25000); }

        static HttpResult PtzMove(Camera c, double x, double y, double z)
        {
            string vel = "";
            if (x != 0 || y != 0) vel += "<PanTilt xmlns=\"" + SchemaNs + "\" x=\"" + F(x) + "\" y=\"" + F(y) + "\"/>";
            if (z != 0) vel += "<Zoom xmlns=\"" + SchemaNs + "\" x=\"" + F(z) + "\"/>";
            // Timeout makes the camera stop by itself if our "stop" is lost on the network.
            return PtzCall(c, "<ContinuousMove xmlns=\"" + PtzNs + "\"><ProfileToken>" + XmlEsc(c.PtzToken) + "</ProfileToken><Velocity>" + vel + "</Velocity><Timeout>PT1S</Timeout></ContinuousMove>");
        }

        static HttpResult PtzStop(Camera c)
        {
            HttpResult r = null;
            for (int i = 0; i < 3; i++)
            {
                r = PtzCall(c, "<Stop xmlns=\"" + PtzNs + "\"><ProfileToken>" + XmlEsc(c.PtzToken) + "</ProfileToken><PanTilt>true</PanTilt><Zoom>true</Zoom></Stop>");
                if (r.Status == 200) break;
            }
            return r;
        }

        static List<Dictionary<string, object>> PtzPresets(Camera c, out string error)
        {
            var list = new List<Dictionary<string, object>>();
            var r = PtzCall(c, "<GetPresets xmlns=\"" + PtzNs + "\"><ProfileToken>" + XmlEsc(c.PtzToken) + "</ProfileToken></GetPresets>");
            error = r.Status == 200 ? null : (r.Error ?? "HTTP " + r.Status);
            foreach (Match m in Regex.Matches(r.Text, @"<(?:\w+:)?Preset\b[^>]*\btoken=""([^""]+)""[^>]*>(.*?)</(?:\w+:)?Preset>", RegexOptions.Singleline))
            {
                string nm = Rx(m.Groups[2].Value, @"<(?:\w+:)?Name>([^<]*)<");
                list.Add(new Dictionary<string, object> { { "token", m.Groups[1].Value }, { "name", string.IsNullOrEmpty(nm) ? m.Groups[1].Value : WebUtility.HtmlDecode(nm) } });
            }
            return list;
        }

        // ------------------------------------------------------------ web server
        // Kestrel hands every request here. The handlers are written as plain blocking code (camera calls can take
        // many seconds on a mesh), so each request gets its own thread rather than blocking Kestrel's pool.
        public static Task HandleRequest(Microsoft.AspNetCore.Http.HttpContext http)
        {
            return Task.Factory.StartNew(delegate { Handle(new WebContext(http)); }, CancellationToken.None,
                                         TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        static Camera Find(string id) { Camera c; lock (CamsLock) Cams.TryGetValue(Uri.UnescapeDataString(id ?? ""), out c); return c; }

        static Dictionary<string, object> Err(string e) { return new Dictionary<string, object> { { "ok", false }, { "error", e } }; }

        static void Handle(WebContext ctx)
        {
            try
            {
                string path = ctx.Request.Path;
                var q = ctx.Request.QueryString;
                var remote = ctx.Request.RemoteAddress;
                if (!ClientAllowed(remote)) { Denied(ctx, remote); return; }   // Settings > Network > allowed networks
                // Service calls from paired add-ons authenticate by signature, not by a login session.
                if (path.StartsWith("/api/svc/")) { if (HandleService(ctx, path.Substring(9))) return; }
                if (path.StartsWith("/api/relay/")) { ServeRelay(ctx, path.Substring(11)); return; }   // token in the URL (CamWall.Relay.cs)
                if (!AuthRequired() && !OpenWithoutAccounts(ctx) && path != "/favicon.ico")
                {
                    Send(ctx, 403, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(
                        "CamWall isn't set up yet. On the CamWall computer, open " + BrowserUrl + " and create an admin account (Settings > Users)."));
                    return;
                }

                // public
                if (path == "/login" || path == "/login.html") { SendPage(ctx, "login.html"); return; }
                if (path == "/api/login") { ApiLogin(ctx); return; }
                if (path == "/api/logout") { ApiLogout(ctx); return; }
                var user = CurrentUser(ctx);
                if (path == "/api/me") { var m = Me(user); m["meshViewer"] = IsMeshViewer(remote); SendJson(ctx, 200, m); return; }
                if (path == "/api/time" && user != null) { SendJson(ctx, 200, TimeStatus()); return; }
                if (path.StartsWith("/api/open/") && user != null) { OpenAddon(ctx, path.Substring(10), user); return; }
                if (user == null)
                {
                    if (path.StartsWith("/api/") || path.StartsWith("/snap/")) SendJson(ctx, 401, Err("login required"));
                    else Redirect(ctx, "/login?next=" + Uri.EscapeDataString(ctx.Request.PathAndQuery));   // come back to the camera link after login
                    return;
                }

                // logged in (or no accounts set up yet)
                if (path == "/" || path == "/index.html") SendPage(ctx, "index.html");
                else if (path == "/settings" || path == "/settings.html")
                {
                    if (IsAdmin(user)) SendPage(ctx, "settings.html"); else Redirect(ctx, "/");
                }
                else if (path == "/watch" || path == "/watch.html") WatchPage(ctx, user);
                else if (path.StartsWith("/api/watch/")) HandleWatch(ctx, path.Substring(11), user);
                else if (path.StartsWith("/api/admin/"))
                {
                    if (!IsAdmin(user)) SendJson(ctx, 403, Err("Only admins can change settings."));
                    else HandleAdmin(ctx, path.Substring(11), user);
                }
                else if (path.StartsWith("/api/snapshot/")) ApiSnapshot(ctx, path.Substring(14), user);
                else if (path == "/api/feed")
                {
                    // long-lived: give it its own thread so it doesn't tie up the request pool
                    ServeFeed(ctx);   // already on its own thread; returns when the browser leaves
                }
                else if (path == "/api/alerts") ApiAlerts(ctx);   // the wall's Alerts sidebar (CamWall.Alerts.cs)
                else if (path == "/api/cameras")
                {
                    var fc = Find(q["focus"]);
                    if (fc != null)
                    {
                        bool wasIdle = fc.FocusUntil < DateTime.UtcNow;
                        fc.FocusUntil = DateTime.UtcNow.AddSeconds(8);
                        fc.HdUntil = q["hd"] == "1" ? DateTime.UtcNow.AddSeconds(8) : DateTime.MinValue;
                        if (wasIdle) fc.Wake.Set();
                    }
                    SendJson(ctx, 200, Status());
                }
                else if (path.StartsWith("/snap/"))
                {
                    var c = Find(path.Substring(6));
                    byte[] b = null;
                    if (c != null) lock (c.Lock) b = c.Jpeg;
                    if (b == null) Send(ctx, 404, "text/plain", Encoding.UTF8.GetBytes("no image"));
                    else Send(ctx, 200, "image/jpeg", b);
                }
                else if (path.StartsWith("/api/presets/"))
                {
                    if (!CanPtz(user)) { SendJson(ctx, 403, Err("Your account can't control cameras.")); return; }
                    var c = Find(path.Substring(13));
                    if (c == null || !c.Ptz) { SendJson(ctx, 404, Err("no PTZ on this camera")); return; }
                    string err;
                    var list = PtzPresets(c, out err);
                    SendJson(ctx, 200, new Dictionary<string, object> { { "ok", err == null }, { "error", err }, { "presets", list } });
                }
                else if (path.StartsWith("/api/ptz/"))
                {
                    if (ctx.Request.HttpMethod != "POST") { SendJson(ctx, 405, Err("POST required")); return; }
                    if (!CanPtz(user)) { SendJson(ctx, 403, Err("Your account can't control cameras.")); return; }
                    var c = Find(path.Substring(9));
                    if (c == null || !c.Ptz) { SendJson(ctx, 404, Err("no PTZ on this camera")); return; }
                    string action = q["action"] ?? "";
                    HttpResult r;
                    if (action == "move") r = PtzMove(c, D(q["x"]), D(q["y"]), D(q["z"]));
                    else if (action == "stop") r = PtzStop(c);
                    else if (action == "preset") r = PtzCall(c, "<GotoPreset xmlns=\"" + PtzNs + "\"><ProfileToken>" + XmlEsc(c.PtzToken) + "</ProfileToken><PresetToken>" + XmlEsc(q["token"]) + "</PresetToken></GotoPreset>");
                    else if (action == "home") r = PtzCall(c, "<GotoHomePosition xmlns=\"" + PtzNs + "\"><ProfileToken>" + XmlEsc(c.PtzToken) + "</ProfileToken></GotoHomePosition>");
                    else { SendJson(ctx, 400, Err("unknown action")); return; }
                    bool ok = r.Status == 200;
                    if (!ok) Log("PTZ " + action + " on " + c.Name + " failed: " + (r.Error ?? "HTTP " + r.Status));
                    SendJson(ctx, 200, new Dictionary<string, object> { { "ok", ok }, { "error", ok ? null : (r.Error ?? "HTTP " + r.Status) } });
                }
                else Send(ctx, 404, "text/plain", Encoding.UTF8.GetBytes("not found"));
            }
            catch (Exception e)
            {
                if (!ctx.Aborted && !(e is IOException) && !(e is OperationCanceledException)) Log("request error: " + e.Message);
                ctx.Response.Abort();
            }
        }

        static double D(string s) { double v; return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : 0; }

        static Dictionary<string, object> Status()
        {
            var now = DateTime.UtcNow;
            bool aiUp = AiReachable;
            var cams = new List<Camera>();
            lock (CamsLock) cams.AddRange(Cams.Values);
            cams.Sort(delegate(Camera a, Camera b) { return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); });
            var list = new List<Dictionary<string, object>>();
            foreach (var c in cams)
                lock (c.Lock)
                    list.Add(new Dictionary<string, object> {
                        {"id",c.Id},{"name",c.Name},{"ip",c.Ip},{"ptz",c.Ptz},{"hasHd",c.HiSnap != null || c.HiMjpeg != null || c.HiRtsp != null},{"hd",c.LastWasHd},
                        {"speed",c.Speed},{"live",c.LiveActive},{"canLive",c.GridMjpeg != null || c.HiMjpeg != null || c.GridRtsp != null || c.HiRtsp != null},{"fps",Fps(c)},
                        {"status",CamStatus(c)},{"seq",c.Jpeg == null ? 0 : c.Seq},{"error",c.Error},
                        {"ageSec", c.LastOk == DateTime.MinValue ? -1 : (int)(now - c.LastOk).TotalSeconds},
                        {"newSec", c.FirstSeen == DateTime.MinValue ? -1 : (int)(now - c.FirstSeen).TotalSeconds},
                        {"record", c.Record}, {"viaNvr", c.LiveViaNvr}, {"videoNote", VideoNote(c)}, {"overlay", c.Overlays && aiUp}, {"overlayDelayMs", c.OverlayDelayMs},
                        {"event", c.EventUtc == DateTime.MinValue || (now - c.EventUtc).TotalHours >= 24 ? null : new Dictionary<string, object> {
                            {"label", c.EventLabel}, {"icon", c.EventIcon}, {"severity", c.EventSeverity}, {"text", c.EventText},
                            {"id", c.EventId}, {"from", c.EventFrom}, {"utc", (long)(c.EventUtc - DateTime.UnixEpoch).TotalMilliseconds},
                            {"ageSec", (int)(now - c.EventUtc).TotalSeconds} }} });
            return new Dictionary<string, object> {
                {"node", NodeStatus}, {"meshEnabled", MeshEnabled}, {"meshNodeSeen", MeshNodeSeen}, {"meshHosts", MeshHostCount},
                {"discoveryAgeSec", LastDiscovery == DateTime.MinValue ? -1 : (int)(now - LastDiscovery).TotalSeconds},
                {"gridIntervalMs", GridMs}, {"nvrPaired", NvrPaired}, {"aiPaired", AiPaired}, {"aiReachable", aiUp}, {"nowMs", (long)(NowUtc - DateTime.UnixEpoch).TotalMilliseconds}, {"cameras", list} };
        }

        static string CamStatus(Camera c) { return c.Failures == 0 && c.LastOk != DateTime.MinValue ? "live" : (c.Failures < 3 ? "unstable" : "offline"); }

        static void SendPage(WebContext ctx, string file)
        {
            Send(ctx, 200, "text/html; charset=utf-8", File.ReadAllBytes(Path.Combine(WwwDir, file)));
        }

        static void Redirect(WebContext ctx, string location) { ctx.Response.Redirect(location); }

        static void SendJson(WebContext ctx, int code, object o) { Send(ctx, code, "application/json", Encoding.UTF8.GetBytes(Json.Serialize(o))); }

        static void Send(WebContext ctx, int code, string type, byte[] body)
        {
            var resp = ctx.Response;
            resp.StatusCode = code;
            resp.ContentType = type;
            resp.SetHeader("Cache-Control", "no-store");
            resp.SetHeader("X-Content-Type-Options", "nosniff");
            resp.SetHeader("X-Frame-Options", "DENY");
            resp.SetHeader("Referrer-Policy", "same-origin");
            resp.ContentLength = body.Length;
            resp.OutputStream.Write(body, 0, body.Length);
        }

        // JSON request bodies only (a cross-site form can't send application/json without the browser asking first).
        static Dictionary<string, object> ReadBody(WebContext ctx)
        {
            if (ctx.Request.HttpMethod != "POST") return null;
            string ct = ctx.Request.ContentType ?? "";
            if (!ct.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)) return null;
            byte[] b;
            using (var ms = new MemoryStream())
            {
                var buf = new byte[8192]; int n;
                while ((n = ctx.Request.InputStream.Read(buf, 0, buf.Length)) > 0)
                {
                    ms.Write(buf, 0, n);
                    if (ms.Length > 256 * 1024) return null;
                }
                b = ms.ToArray();
            }
            try { return Json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(b)); }
            catch { return null; }
        }
    }
}
