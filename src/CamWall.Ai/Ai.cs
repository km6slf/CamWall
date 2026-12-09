// CamWall AI - the service: wires CamWall.Core's AddonServer to the analysis pipeline, ai.db and the web pages.
//
// MILESTONE scope (CamWall AI 1.0, see the spec): MemryX and ONNX Runtime detection, ByteTrack tracking, the Event
// space and Restroom area profiles, live alerts to CamWall, events to the NVR when paired. Search, face search and
// AI descriptions are later milestones; their extension points are IInferenceBackend (more model kinds), IPoseSource,
// the tracks table (crops/embeddings hang off track ids) and EventHub (the AI describer reads Medium/High events).
//
// Web API (session from a CamWall link, a direct sign-in with the account copy, or loopback before pairing):
//   GET  /api/status                       public: product, version, paired, backend
//   GET  /api/overview                     everything the pages show (hardware, cameras, peers)
//   GET  /api/catalog                      profiles and their alerts
//   GET  /api/profile?cam=                 a camera's profile and zones;  POST (manage_analysis) saves it
//   GET  /api/snapshot?cam=  /api/live?cam= latest analysed picture (BMP) and detections
//   GET  /api/events?since=&cam=&limit=    recent events;  POST /api/events/review {id, state}
//   POST /api/login {user, password}, POST /api/logout   (AddonServer: direct sign-in with CamWall's account copy)
// Service API (signed, paired peers only):
//   GET  /api/svc/detections?cams=         live detections, text/event-stream (LiveFeed.cs)
//   GET  /api/svc/zones?cam=               {zones:[{name, kind: zone|line|door, role, points:[[x,y],...]}]} (0..1)
//   GET  /api/svc/health                   {ok, backend, cameras, fps, gpus, ...} for the NVR and CamWall
//   GET  /api/svc/boxes?camera=&from=&to=  recorded detection boxes for the NVR's playback overlays (BoxHistory.cs);
//                                          times in this host's UTC ms, span capped at 2 minutes
//   POST /api/svc/relays                   the NVR pushes its relay list (same shape as its GET /api/svc/relays)
//   /api/svc/watch...                      live face watch, from CamWall for users with face_search (FaceWatch.cs)
//   POST /api/svc/retention                from the NVR: delete search data for deleted recordings (Search.cs)
// Search (Search.cs, FaceSearch.cs): /search.html, /search.js, /api/search... - text, attribute, find-everywhere and face
//   search in recordings.
// Face watch on the AI's own page (admins): GET /api/facewatch (settings, face watch cameras, decoders);
//   POST /api/facewatch {camera, on} marks a face watch camera, {threshold, government} changes the site settings.
// Language model (Narrator.cs, Llm.cs): /api/llm... - AI descriptions of Medium/High events and periodic summaries from
//   a Strata, LM Studio, Ollama or OpenAI-compatible server (admin settings; GET /api/llm/summaries for everyone).
// GPUs (Gpu.cs, GpuStatus.cs): GET /api/gpu, POST /api/gpu {gpu} | {restart:true} (admins) - the GPU the ONNX models use.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace CamWall.Ai
{
    public class AiServer
    {
        public readonly AddonServer S = new AddonServer();
        public int Port { get { return S.Port; } }
        public Action<string> Log = msg => Console.Error.WriteLine(msg);
        public AiDb Db;
        public IInferenceBackend Backend;
        public InferenceQueue Queue;
        public Scheduler Scheduler;
        public EventHub Events;
        public WatchService Watch;
        public SearchService Search;   // Search.cs
        public BoxHistory Boxes;
        public Narrator Llm;
        public EventMedia Media;   // pictures for AI event descriptions (EventMedia.cs)
        public Assist Assist;      // scene description, questions, summaries on request (Assist.cs)
        public readonly DetectionBus Bus = new DetectionBus();
        public IPoseSource Pose = new NoPose();
        public PoseService Poses;   // body pose (Pose.cs); config "pose": auto | memryx | onnx | onnx-cpu | off
        readonly List<string> backendNotes = new List<string>();
        Dictionary<string, object> config = new Dictionary<string, object>();
        static readonly JsonCompat Json = new JsonCompat();
        volatile bool running = true;
        long startedUtc = Crypto.NowMs();

        // cameras: synced from CamWall (cached in ai.db) plus development inputs
        readonly object camsLock = new object();
        readonly Dictionary<string, Dictionary<string, object>> cams = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Dictionary<string, object>> devCams = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Pipeline> pipes = new Dictionary<string, Pipeline>(StringComparer.OrdinalIgnoreCase);

        // relay lists from the NVR and from CamWall: camera id -> best relay
        class RelaySet
        {
            public Dictionary<string, Dictionary<string, object>> Map = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, Dictionary<string, object>> MainMap = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);   // the main stream (face watch)
            public long LastOkUtc; public string Error = "";
        }
        readonly RelaySet nvrRelays = new RelaySet(), cwRelays = new RelaySet();

        public static AiServer Create(string appDir, string home, int port, string backendChoice)
        {
            var a = new AiServer();
            a.Log = Logger(home);
            a.S.Log = a.Log;
            a.LoadConfig(home);
            string viewer = Cfg(a.config, "viewerUrl");
            int cfgPort;
            if (port <= 0) port = int.TryParse(Cfg(a.config, "port"), NumberStyles.Integer, CultureInfo.InvariantCulture, out cfgPort) && cfgPort > 0 ? cfgPort : Program.DefaultPort;
            a.S.Init(appDir, home, "ai", "CamWall AI", port, viewer);
            a.S.OnCameras = a.CamerasChanged;
            a.S.OnAccounts = list => { try { a.Db.ReplaceAccounts(list); } catch (Exception e) { a.Log("accounts: " + e.Message); } };
            a.S.OnRequest = a.Route;
            a.S.OnServiceCall = a.AiService;
            a.S.OnPeersChanged = a.RelaysStale;   // paired or introduced: fetch the relay lists now
            a.Db = new AiDb(a.S.DataDir);
            double boxDays;
            if (!double.TryParse(Cfg(a.config, "boxHistoryDays"), NumberStyles.Float, CultureInfo.InvariantCulture, out boxDays)) boxDays = 7;
            a.Boxes = new BoxHistory(a.Db, boxDays) { Log = a.Log };
            a.Boxes.Start();
            a.home = home; a.appDir = appDir; a.backendChoice = backendChoice;
            return a;
        }

        string home, appDir, backendChoice;
        // True once Load has finished: until then requests get "starting" (Program.cs). Load is the slow part (GPUs,
        // the MemryX module, the models): as a Windows service it runs after the service has told Windows it started,
        // which allows only 30 s for that.
        public volatile bool Ready;
        public string LoadError;

        public void Load()
        {
            var a = this;
            Models.Init(home, appDir);
            Ffmpeg.Init(Cfg(a.config, "ffmpeg"), appDir, a.S.DataDir, a.Log);
            string poseChoice = Environment.GetEnvironmentVariable("CAMWALL_AI_POSE") ?? Cfg(a.config, "pose") ?? "auto";
            Gpus.UsageProbe = GpuStatus.FillUsed;
            object gpuEx; a.config.TryGetValue("gpuExclude", out gpuEx);
            OrtNative.Check(a.Log);   // ONNX Runtime's providers, or a clear error when it can't load
            Gpus.Configure(Cfg(a.config, "gpu"), a.Log, Gpus.ParseExclude(gpuEx));   // before any ONNX session: they all use the chosen GPU
            Ffmpeg.UseChosenGpu(a.Log);   // hardware decoding on the same GPU
            a.Backend = Backends.Create(backendChoice ?? Cfg(a.config, "backend"), a.Log, a.backendNotes, poseChoice);
            if (a.Backend == null) a.Log("no detector is available: " + string.Join("; ", a.backendNotes) + ". The service runs, but analyses nothing.");
            else { a.Queue = new InferenceQueue(a.Backend) { Log = a.Log }; a.Scheduler = new Scheduler(a.Queue); }
            a.Poses = PoseService.Create(poseChoice, a.Backend, a.Log);
            a.Poses.SchedulerLevel = () => a.Scheduler == null ? 0 : a.Scheduler.Level;
            a.Pose = a.Poses;
            a.Events = new EventHub(a.Db, a.S) { Log = a.Log };
            a.Llm = new Narrator(a);
            a.Media = new EventMedia { Wanted = () => a.Llm.WantsMedia };
            a.Assist = new Assist(a);
            a.Events.OnPublished = a.Llm.OnEvent;
            a.Llm.Start();
            a.Search = new SearchService(a, a.config);
            a.Search.Start();   // before the face watch: it keeps a watch's additional photos in the search tables
            a.Watch = new WatchService(a);
            a.Watch.Start();
            foreach (var c in a.Db.LoadCameras()) { string id = AddonServer.Str(c, "id"); if (id != null) a.cams[id] = c; }
            a.LoadDevCams();
            a.S.StartSync();
            if (!string.Equals(Cfg(a.config, "mdns"), "false", StringComparison.OrdinalIgnoreCase)) a.S.Advertise(Program.VersionText, Cfg(a.config, "mdnsName"));
            new Thread(a.Supervise) { IsBackground = true, Name = "supervisor" }.Start();
            new Thread(a.RelayLoop) { IsBackground = true, Name = "relays" }.Start();
            a.Log("CamWall AI " + Program.VersionText + " starting on port " + a.S.Port + (a.S.Peers.CamWall() == null ? " (not yet paired with CamWall)" : "") +
                  ", detector: " + (a.Backend == null ? "none" : a.Backend.Name));
            Ready = true;
        }

        static Action<string> Logger(string home)
        {
            string dir = Path.Combine(home, "data");
            object g = new object();
            return msg => { try { lock (g) { Directory.CreateDirectory(dir); File.AppendAllText(Path.Combine(dir, "ai.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + msg + "\n"); } } catch { } Console.Error.WriteLine(msg); };
        }

        void LoadConfig(string home)
        {
            string f = Path.Combine(home, "config.json");
            try { if (File.Exists(f)) config = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(f)); } catch (Exception e) { Log("config.json: " + e.Message); }
        }
        static string Cfg(Dictionary<string, object> d, string k) { return AddonServer.Str(d, k); }

        // Development inputs: CAMWALL_AI_DEVCAMS = JSON list of {id, name, url, profile?, fps?}. url: a local video file,
        // rtsp://..., or lavfi:<filter graph> (for example lavfi:testsrc2=size=1280x720:rate=10).
        void LoadDevCams()
        {
            string js = Environment.GetEnvironmentVariable("CAMWALL_AI_DEVCAMS");
            if (string.IsNullOrEmpty(js)) return;
            try
            {
                foreach (var d in Json.Deserialize<List<Dictionary<string, object>>>(js))
                {
                    string id = AddonServer.Str(d, "id");
                    if (string.IsNullOrEmpty(id)) continue;
                    devCams[id] = d;
                    if (Db.GetProfile(id) == null && (AddonServer.Str(d, "profile") != null || AddonServer.Str(d, "fps") != null))
                    {
                        var p = DefaultProfile(id);
                        if (AddonServer.Str(d, "profile") != null) p.Profile = AddonServer.Str(d, "profile");
                        if (AddonServer.Str(d, "fps") != null) p.Fps = double.Parse(AddonServer.Str(d, "fps"), CultureInfo.InvariantCulture);
                        Db.SaveProfile(p, null);
                    }
                }
                Log("development cameras: " + devCams.Count + " (CAMWALL_AI_DEVCAMS)");
            }
            catch (Exception e) { Log("CAMWALL_AI_DEVCAMS: " + e.Message); }
        }

        void CamerasChanged(List<Dictionary<string, object>> list)
        {
            lock (camsLock) { cams.Clear(); foreach (var c in list) { string id = AddonServer.Str(c, "id"); if (id != null) cams[id] = c; } }
            try { Db.ReplaceCameras(list, S.CamWall.CamerasVersion); } catch (Exception e) { Log("cameras: " + e.Message); }
            Log("camera list updated from CamWall: " + list.Count + " camera(s)");
        }

        ProfileRow DefaultProfile(string camId)
        {
            return new ProfileRow { CameraId = camId, Profile = Cfg(config, "defaultProfile") ?? "event_space", Fps = 5, Enabled = !string.Equals(Cfg(config, "analyseNewCameras"), "false", StringComparison.OrdinalIgnoreCase) };
        }

        public ProfileRow ProfileOf(string camId) { return Db.GetProfile(camId) ?? DefaultProfile(camId); }

        // ---- supervision: start and stop pipelines to match the camera list, and drive sources and the scheduler
        void Supervise()
        {
            while (running)
            {
                try
                {
                    long now = Crypto.NowMs();
                    if (Backend != null)
                    {
                        Scheduler.Tick(now);
                        var want = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        lock (camsLock)
                        {
                            foreach (var kv in cams) want[kv.Key] = AddonServer.Str(kv.Value, "name") ?? kv.Key;
                            foreach (var kv in devCams) want[kv.Key] = AddonServer.Str(kv.Value, "name") ?? kv.Key;
                        }
                        List<Pipeline> list;
                        lock (pipes)
                        {
                            foreach (var id in new List<string>(pipes.Keys))
                                if (!want.ContainsKey(id)) { pipes[id].Stop(); pipes.Remove(id); Log("camera " + id + " removed"); }
                            foreach (var kv in want)
                                if (!pipes.ContainsKey(kv.Key)) pipes[kv.Key] = new Pipeline(kv.Key, kv.Value, ProfileOf(kv.Key), this);
                                else pipes[kv.Key].Name = kv.Value;
                            list = new List<Pipeline>(pipes.Values);
                        }
                        foreach (var p in list) { try { p.Tick(now); } catch (Exception e) { Log("camera " + p.Id + ": " + e.Message); } }
                        try { Watch.Tick(now); } catch (Exception e) { Log("face watch: " + e.Message); }
                    }
                }
                catch (Exception e) { Log("supervisor: " + e); }
                Thread.Sleep(1000);
            }
        }

        // ---- sources
        // The stream a camera's detection reads: the profile's "detectStream" setting, "sub" (default: cheaper to decode,
        // enough for people at normal distances) or "main" (full resolution, for small or distant people; more decoding).
        public string DetectStream(string camId)
        {
            ProfileRow p = ProfileOf(camId);
            object v = null; if (p != null && p.Settings != null) p.Settings.TryGetValue("detectStream", out v);
            return (v as string) == "main" ? "main" : "sub";
        }

        public List<SourceCandidate> Candidates(string camId)
        {
            if (DetectStream(camId) == "main")
            {
                // the main stream's candidates under their own tier names, so changing the setting switches the source
                var m = MainCandidates(camId);
                foreach (var c in m) c.Tier = "main-" + c.Tier;
                if (m.Count > 0) return m;
            }
            var l = new List<SourceCandidate>();
            Dictionary<string, object> dev, cam;
            lock (camsLock) { devCams.TryGetValue(camId, out dev); cams.TryGetValue(camId, out cam); }
            if (dev != null)
            {
                l.Add(new SourceCandidate { Tier = "dev", Spec = new SourceSpec { Url = AddonServer.Str(dev, "url"), Origin = "development input",
                    Width = IntOf(dev, "width"), Height = IntOf(dev, "height") } });
                return l;
            }
            long now = Crypto.NowMs();
            Dictionary<string, object> r;
            var nvr = S.Peers.OfKind("nvr");
            lock (nvrRelays) if (nvr != null && now - nvrRelays.LastOkUtc < 30000 && nvrRelays.Map.TryGetValue(camId, out r))
                l.Add(new SourceCandidate { Tier = "nvr", Spec = RelaySpec(r, nvr, "NVR relay"), Main = IsMainRole(AddonServer.Str(r, "stream")) });
            var cw = S.Peers.CamWall();
            lock (cwRelays) if (cw != null && now - cwRelays.LastOkUtc < 90000 && cwRelays.Map.TryGetValue(camId, out r))
                l.Add(new SourceCandidate { Tier = "camwall", Spec = RelaySpec(r, cw, "CamWall relay"), Main = IsMainRole(AddonServer.Str(r, "stream")) });
            if (cam != null)
            {
                bool main;
                var s = SubStream(cam, out main);
                if (s != null) l.Add(new SourceCandidate { Tier = "camera", Spec = s, Main = main });
            }
            return SubFirst(l);
        }

        // Tiers with a smaller stream before tiers that only have the main one; otherwise the tier order (NVR, CamWall,
        // camera) stays.
        internal static List<SourceCandidate> SubFirst(List<SourceCandidate> l)
        {
            var r = new List<SourceCandidate>();
            foreach (var c in l) if (!c.Main) r.Add(c);
            foreach (var c in l) if (c.Main) r.Add(c);
            return r;
        }

        // The main stream for the face watch: the NVR's relay of it, else CamWall's, only from a peer on this LAN unless
        // CamWall sends this add-on camera logins across a routed link (the admin's allowRoutedLogins for it, seen as a
        // camera record without loginsWithheld). Development inputs use their "mainUrl" (else their url).
        public List<SourceCandidate> MainCandidates(string camId)
        {
            var l = new List<SourceCandidate>();
            Dictionary<string, object> dev, cam;
            lock (camsLock) { devCams.TryGetValue(camId, out dev); cams.TryGetValue(camId, out cam); }
            if (dev != null)
            {
                l.Add(new SourceCandidate { Tier = "dev", Spec = new SourceSpec { Url = AddonServer.Str(dev, "mainUrl") ?? AddonServer.Str(dev, "url"), Origin = "development input (main)" } });
                return l;
            }
            bool routedOk = cam != null && !(cam.ContainsKey("loginsWithheld") && cam["loginsWithheld"] is bool && (bool)cam["loginsWithheld"]);
            long now = Crypto.NowMs();
            Dictionary<string, object> r;
            var nvr = S.Peers.OfKind("nvr");
            if (nvr != null && (routedOk || Net.OnLocalLan(Net.HostAddress(nvr.ServiceUrl))))
                lock (nvrRelays) if (now - nvrRelays.LastOkUtc < 30000 && nvrRelays.MainMap.TryGetValue(camId, out r))
                    l.Add(new SourceCandidate { Tier = "nvr", Spec = RelaySpec(r, nvr, "NVR relay, main stream") });
            var cw = S.Peers.CamWall();
            if (cw != null && (routedOk || Net.OnLocalLan(Net.HostAddress(cw.ServiceUrl))))
                lock (cwRelays) if (now - cwRelays.LastOkUtc < 90000 && cwRelays.MainMap.TryGetValue(camId, out r))
                    l.Add(new SourceCandidate { Tier = "camwall", Spec = RelaySpec(r, cw, "CamWall relay, main stream") });
            return l;
        }

        // the cameras being analysed (id and name), for face watch camera choices
        public List<object> AnalysedCameras()
        {
            var l = new List<object>();
            List<string> ids; lock (pipes) ids = new List<string>(pipes.Keys);
            ids.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids) l.Add(new Dictionary<string, object> { { "id", id }, { "name", CameraName(id) } });
            return l;
        }

        public string CameraName(string camId)
        {
            if (camId == null) return null;
            Dictionary<string, object> c;
            lock (camsLock) { if (cams.TryGetValue(camId, out c) || devCams.TryGetValue(camId, out c)) return AddonServer.Str(c, "name") ?? camId; }
            return camId;
        }

        static int IntOf(Dictionary<string, object> d, string k) { int v; return int.TryParse(AddonServer.Str(d, k), out v) ? v : 0; }

        static SourceSpec RelaySpec(Dictionary<string, object> r, Peer p, string what)
        {
            string url = AddonServer.Str(r, "url") ?? "";
            if (url.StartsWith("/")) url = p.ServiceUrl.TrimEnd('/') + url;   // relative to the peer's address
            return new SourceSpec { Url = url, Codec = AddonServer.Str(r, "codec"),
                Origin = what + " (" + (AddonServer.Str(r, "stream") != null ? AddonServer.Str(r, "stream") + ", " : "") + (AddonServer.Str(r, "variant") ?? "?") + ", " + (AddonServer.Str(r, "codec") ?? "?") + ")",
                Width = IntOf(r, "width"), Height = IntOf(r, "height") };
        }

        // The camera's sub-stream (smallest picture with an RTSP address), else any RTSP or MJPEG stream. main: what was
        // found is the camera's main stream (nothing smaller has an address).
        internal static SourceSpec SubStream(Dictionary<string, object> cam, out bool main)
        {
            main = false;
            object sl; cam.TryGetValue("streams", out sl);
            Dictionary<string, object> best = null; long bestPx = long.MaxValue; bool bestSub = false;
            if (sl is List<object>)
                foreach (var o in (List<object>)sl)
                {
                    var s = o as Dictionary<string, object>;
                    if (s == null || string.IsNullOrEmpty(AddonServer.Str(s, "rtsp"))) continue;
                    string role = (AddonServer.Str(s, "role") ?? "") + " " + (AddonServer.Str(s, "key") ?? "");
                    bool sub = role.IndexOf("sub", StringComparison.OrdinalIgnoreCase) >= 0;
                    long px = (long)IntOf(s, "width") * IntOf(s, "height"); if (px == 0) px = long.MaxValue - 1;
                    if (best == null || (sub && !bestSub) || (sub == bestSub && px < bestPx)) { best = s; bestPx = px; bestSub = sub; }
                }
            string url = best != null ? AddonServer.Str(best, "rtsp") : null;
            if (url == null && sl is List<object>)
                foreach (var o in (List<object>)sl) { var s = o as Dictionary<string, object>; if (s != null && !string.IsNullOrEmpty(AddonServer.Str(s, "mjpeg"))) { best = s; url = AddonServer.Str(s, "mjpeg"); break; } }
            if (url == null) return null;
            main = IsMainRole(AddonServer.Str(best, "role")) || (AddonServer.Str(best, "role") == null && IsMainRole(AddonServer.Str(best, "key")));
            return new SourceSpec { Url = url, User = AddonServer.Str(cam, "user"), Pass = AddonServer.Str(cam, "pass"), Origin = "camera " + (AddonServer.Str(best, "key") ?? "stream") + " (" + (AddonServer.Str(best, "encoding") ?? "?") + ")",
                Width = IntOf(best, "width"), Height = IntOf(best, "height"), Codec = AddonServer.Str(best, "encoding") };
        }

        // Poll the relay lists: the NVR every 10 s (it counts as reachable for 30 s), CamWall every 30 s (and at once when a
        // pull is refused, since CamWall's relay URLs carry a 5-minute token).
        volatile bool relaysStale;
        // A relay pull was refused (CamWall's relay URLs carry a 5-minute token): fetch fresh lists now.
        public void RelaysStale() { relaysStale = true; }

        void RelayLoop()
        {
            int tick = 0;
            while (running)
            {
                try
                {
                    var nvr = S.Peers.OfKind("nvr");
                    if (nvr != null) FetchRelays(nvr, nvrRelays);
                    var cw = S.Peers.CamWall();
                    // every 30 s: CamWall's relay tokens last 5 minutes
                    if (cw != null && (tick % 3 == 0 || relaysStale)) FetchRelays(cw, cwRelays);
                    relaysStale = false;
                }
                catch (Exception e) { Log("relays: " + e.Message); }
                tick++;
                for (int i = 0; i < 10 && running && !relaysStale; i++) Thread.Sleep(1000);
            }
        }

        void FetchRelays(Peer p, RelaySet set)
        {
            var r = Svc.Call(p, S.Peers.MyId, "GET", "/api/svc/relays", null, 8000);
            var d = Svc.JsonOf(r);
            if (!r.Ok || d == null) { lock (set) set.Error = r.Error ?? ("HTTP " + r.Status); return; }
            ApplyRelays(set, d);
        }

        static bool IsMainRole(string role) { return string.Equals((role ?? "").Trim(), "Main", StringComparison.OrdinalIgnoreCase); }

        // How good a relay is for detection, lower is better: its stream (Sub, then other non-main streams, then Main),
        // then variant "source" (untouched), then the smaller picture. The list's order doesn't count: CamWall lists a
        // camera's streams Main first.
        static long RelayRank(Dictionary<string, object> x)
        {
            string st = AddonServer.Str(x, "stream") ?? "";
            long role = st.IndexOf("sub", StringComparison.OrdinalIgnoreCase) >= 0 ? 0 : IsMainRole(st) ? 2 : 1;
            long variant = AddonServer.Str(x, "variant") == "source" ? 0 : 1;
            long px = (long)IntOf(x, "width") * IntOf(x, "height");
            if (px <= 0 || px > 100000000) px = 99999999;   // unknown size: after known ones of the same kind
            return (role * 2 + variant) * 100000000 + px;
        }

        // The relay to analyse for each camera in a relay list (by camera id), and its main stream (face watch).
        internal static void PickRelays(List<object> relays, Dictionary<string, Dictionary<string, object>> map, Dictionary<string, Dictionary<string, object>> main)
        {
            foreach (var o in relays)
            {
                var x = o as Dictionary<string, object>;
                string cam = AddonServer.Str(x, "cameraId");
                if (cam == null || string.IsNullOrEmpty(AddonServer.Str(x, "url"))) continue;
                Dictionary<string, object> have;
                if (!map.TryGetValue(cam, out have) || RelayRank(x) < RelayRank(have)) map[cam] = x;
                if (IsMainRole(AddonServer.Str(x, "stream")) &&
                    (!main.TryGetValue(cam, out have) || (AddonServer.Str(x, "variant") == "source" && AddonServer.Str(have, "variant") != "source"))) main[cam] = x;
            }
        }

        // {relays:[{cameraId, stream, variant, codec, url, width, height}]}: per camera the smallest stream (PickRelays).
        void ApplyRelays(RelaySet set, Dictionary<string, object> d)
        {
            var map = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            var main = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            object rl;
            if (d.TryGetValue("relays", out rl) && rl is List<object>) PickRelays((List<object>)rl, map, main);
            lock (set) { set.Map = map; set.MainMap = main; set.LastOkUtc = Crypto.NowMs(); set.Error = ""; }
        }

        bool NvrReachable
        {
            get
            {
                long now = Crypto.NowMs();
                lock (nvrRelays) return S.Peers.OfKind("nvr") != null &&
                    ((now - nvrRelays.LastOkUtc < 30000 && nvrRelays.Error == "") || (now - Events.NvrLastOkUtc < 30000 && Events.NvrError == ""));
            }
        }

        // ---- requests
        public bool Handle(WebContext ctx) { return S.Handle(ctx); }

        // AddonServer's OnServiceCall: signed calls from CamWall and the NVR, already verified and time-stamped.
        bool AiService(WebContext ctx, byte[] body, Peer caller, string name)
        {
            if (name.StartsWith("watch")) return Watch.Service(ctx, body, caller, name);
            switch (name)
            {
                case "detections": Bus.Serve(ctx, ctx.Request.QueryString["cams"]); return true;
                case "health": S.Json200(ctx, Health()); return true;
                case "shift-summary": case "ask": return Llm.Service(ctx, body, caller, name);   // NarratorSummaries.cs
                case "boxes":
                    {
                        var q = ctx.Request.QueryString;
                        long bf, bt;
                        if (string.IsNullOrEmpty(q["camera"]) || !long.TryParse(q["from"], NumberStyles.Integer, CultureInfo.InvariantCulture, out bf) ||
                            !long.TryParse(q["to"], NumberStyles.Integer, CultureInfo.InvariantCulture, out bt))
                        { S.WriteJson(ctx, 400, AddonServer.Err("camera, from and to (UTC ms) are needed")); return true; }
                        S.Json200(ctx, Boxes.Query(q["camera"], bf, bt));
                        return true;
                    }
                case "zones":
                    {
                        string cam = ctx.Request.QueryString["cam"];
                        var p = ProfileOf(cam ?? "");
                        var zl = new List<object>();
                        foreach (var z in p.Zones)
                        {
                            var poly = new List<object>();
                            foreach (var pt in z.Points) poly.Add(new List<object> { Math.Round(pt.X, 4), Math.Round(pt.Y, 4) });
                            // CamWall draws zone, line and door; the other kinds (outofsight, route, restricted, unit and the privacy
                            // mask) are zones with that role
                            zl.Add(new Dictionary<string, object> { { "id", z.Id }, { "name", z.Name }, { "kind", z.Kind == "line" || z.Kind == "door" ? z.Kind : "zone" }, { "role", z.Kind }, { "points", poly } });
                        }
                        S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "cameraId", cam }, { "profile", p.Profile }, { "zones", zl } });
                        return true;
                    }
                case "relays":
                    if (caller.Kind == "nvr") ApplyRelays(nvrRelays, S.Parse(body)); else if (caller.Kind == "camwall") ApplyRelays(cwRelays, S.Parse(body));
                    S.Json200(ctx, AddonServer.Ok()); return true;
                case "retention":
                    {
                        var r = Search.Retention(caller, S.Parse(body));
                        S.WriteJson(ctx, r.ContainsKey("ok") && r["ok"] is bool && (bool)r["ok"] ? 200 : 400, r); return true;
                    }
            }
            return false;
        }

        bool Route(WebContext ctx)
        {
            string path = ctx.Request.Path;
            if (path == "/" || path == "/index.html") { SendFile(ctx, "index.html", "text/html; charset=utf-8"); return true; }
            if (path == "/app.js") { SendFile(ctx, "app.js", "text/javascript; charset=utf-8"); return true; }
            if (path == "/style.css") { SendFile(ctx, "style.css", "text/css; charset=utf-8"); return true; }
            if (path == "/llm.js") { SendFile(ctx, "llm.js", "text/javascript; charset=utf-8"); return true; }
            if (path == "/behaviour.js") { SendFile(ctx, "behaviour.js", "text/javascript; charset=utf-8"); return true; }
            if (path == "/gpu.js") { SendFile(ctx, "gpu.js", "text/javascript; charset=utf-8"); return true; }
            if (path == "/api/status") { S.Json200(ctx, PublicStatus()); return true; }
            if (Search.Page(ctx, SendFile)) return true;
            if (!path.StartsWith("/api/")) return false;
            var s = Who(ctx);
            if (s == null) { S.WriteJson(ctx, 401, AddonServer.Err("Sign in, or open CamWall AI from CamWall.")); return true; }
            string cam = ctx.Request.QueryString["cam"];
            bool post = ctx.Request.HttpMethod == "POST";
            if (path == "/api/llm" || path.StartsWith("/api/llm/")) return Llm.Route(ctx, s, path, post);
            if (path.StartsWith("/api/assist/")) return Assist.Route(ctx, s, path, post);
            if (path == "/api/search" || path.StartsWith("/api/search/")) return Search.Route(ctx, s, path, post);
            switch (path)
            {
                case "/api/whoami": S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "user", s.User }, { "role", s.Role }, { "canEdit", s.Can("manage_analysis") }, { "admin", s.Admin } }); return true;
                case "/api/overview": S.Json200(ctx, Overview()); return true;
                case "/api/gpu": GpuStatus.Route(this, ctx, s, post); return true;
                case "/api/catalog": S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "profiles", ProfileCatalog.Describe(Pose.Available) }, { "pose", Poses == null ? null : Poses.Health() } }); return true;
                case "/api/profile":
                    if (!post) { S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "profile", ProfileOf(cam ?? "").ToDict() } }); return true; }
                    if (!s.Can("manage_analysis")) { S.WriteJson(ctx, 403, AddonServer.Err("You need the manage analysis permission.")); return true; }
                    SaveProfile(ctx, cam, s); return true;
                case "/api/snapshot":
                    {
                        var p = Pipe(cam); var b = p == null ? null : p.SnapshotBmp();
                        if (b == null) { S.WriteJson(ctx, 404, AddonServer.Err("No picture yet.")); return true; }
                        ctx.Response.SetHeader("Cache-Control", "no-store");
                        S.Bytes2(ctx, 200, "image/bmp", b); return true;
                    }
                case "/api/live":
                    {
                        var p = Pipe(cam);
                        S.Json200(ctx, p == null ? AddonServer.Err("unknown camera") : p.Live()); return true;
                    }
                case "/api/events":
                    {
                        long since; long.TryParse(ctx.Request.QueryString["since"] ?? "0", out since);
                        if (since <= 0) since = Crypto.NowMs() - 24L * 3600 * 1000;
                        int limit; if (!int.TryParse(ctx.Request.QueryString["limit"] ?? "200", out limit)) limit = 200;
                        S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "events", Db.RecentEvents(since, Math.Min(1000, limit), string.IsNullOrEmpty(cam) ? null : cam) } });
                        return true;
                    }
                case "/api/facewatch":
                    {
                        if (!s.Admin) { S.WriteJson(ctx, 403, AddonServer.Err("Only an admin changes face watch settings.")); return true; }
                        if (post)
                        {
                            var b = S.Parse(S.ReadBody(ctx));
                            string c = AddonServer.Str(b, "camera");
                            if (c != null)
                            {
                                if (Pipe(c) == null) { S.WriteJson(ctx, 404, AddonServer.Err("unknown camera")); return true; }
                                Watch.SetFaceCamera(c, b.ContainsKey("on") && b["on"] is bool && (bool)b["on"], s.User);
                            }
                            else { var r = Watch.SaveSettingsLocal(s.User, b); if (!(r["ok"] is bool && (bool)r["ok"])) { S.WriteJson(ctx, 400, r); return true; } }
                        }
                        S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "settings", Watch.SettingsDict() }, { "feeds", Watch.FeedStatus() },
                            { "activeWatches", Watch.ActiveCount } });
                        return true;
                    }
                case "/api/events/review":
                    {
                        var b = S.Parse(S.ReadBody(ctx));
                        string st = AddonServer.Str(b, "state");
                        if (st != "new" && st != "reviewed" && st != "escalated" && st != "dismissed") { S.WriteJson(ctx, 400, AddonServer.Err("bad state")); return true; }
                        Db.SetReview(AddonServer.Str(b, "id"), st, s.User);
                        S.Json200(ctx, AddonServer.Ok()); return true;
                    }
            }
            S.WriteJson(ctx, 404, AddonServer.Err("unknown: " + path));
            return true;
        }

        public Pipeline PipeOf(string cam) { return Pipe(cam); }

        Pipeline Pipe(string cam) { if (cam == null) return null; lock (pipes) { Pipeline p; return pipes.TryGetValue(cam, out p) ? p : null; } }

        void SaveProfile(WebContext ctx, string cam, Session s)
        {
            if (string.IsNullOrEmpty(cam)) { S.WriteJson(ctx, 400, AddonServer.Err("cam missing")); return; }
            var b = S.Parse(S.ReadBody(ctx));
            var p = ProfileOf(cam);
            string prof = AddonServer.Str(b, "profile");
            if (prof != null) { if (!ProfileCatalog.Known(prof)) { S.WriteJson(ctx, 400, AddonServer.Err("unknown profile")); return; } p.Profile = prof; }
            if (AddonServer.Str(b, "fps") != null) p.Fps = Math.Max(0.2, Math.Min(15, Convert.ToDouble(b["fps"], CultureInfo.InvariantCulture)));
            if (b.ContainsKey("enabled")) p.Enabled = b["enabled"] is bool && (bool)b["enabled"];
            if (b.ContainsKey("sceneText")) p.SceneText = AddonServer.Str(b, "sceneText");
            if (b.TryGetValue("sensitivity", out var sv) && sv is Dictionary<string, object>) p.Sensitivity = (Dictionary<string, object>)sv;
            if (b.TryGetValue("settings", out var se) && se is Dictionary<string, object>) p.Settings = (Dictionary<string, object>)se;
            List<ZoneRow> zones = null;
            if (b.TryGetValue("zones", out var zl) && zl is List<object>)
            {
                zones = new List<ZoneRow>();
                foreach (var o in (List<object>)zl)
                {
                    var z = o as Dictionary<string, object>;
                    string kind = AddonServer.Str(z, "kind") ?? "zone";
                    if (!PrivacyMask.ZoneKinds.Contains(kind)) continue;   // zone, line, door, outofsight, route, restricted, unit, mask
                    var zr = new ZoneRow { Name = AddonServer.Str(z, "name"), Kind = kind };
                    if (z.TryGetValue("points", out var pts) && pts is List<object>)
                    {
                        var pl = new List<Dictionary<string, object>>();
                        foreach (var q in (List<object>)pts) if (q is Dictionary<string, object>) pl.Add((Dictionary<string, object>)q);
                        try { zr.Points = ZoneRow.ParsePoints(pl); } catch { }
                    }
                    if ((kind == "line" && zr.Points.Count >= 2) || zr.Points.Count >= 3) zones.Add(zr);
                }
            }
            var saved = Db.SaveProfile(p, zones);
            var pipe = Pipe(cam);
            if (pipe != null) pipe.SetProfile(saved);
            Log("profile of " + cam + " saved by " + s.User + ": " + saved.Profile + ", " + saved.Zones.Count + " zone(s)");
            S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "profile", saved.ToDict() } });
        }

        // ---- who is asking: AddonServer's session (a CamWall link, or POST /api/login with CamWall's account copy)
        Session Who(WebContext ctx)
        {
            var s = S.CurrentSession(ctx);
            if (s != null) return s;
            // Before pairing (or before CamWall has sent any accounts), the computer's own user may set things up.
            if (ctx.Request.IsLoopback && (S.Peers.CamWall() == null || S.AccountCount == 0))
                return new Session { User = "local", Role = "admin" };
            return null;
        }

        // ---- status
        Dictionary<string, object> PublicStatus()
        {
            var cw = S.Peers.CamWall();
            int n; lock (pipes) n = pipes.Count;
            return new Dictionary<string, object> {
                { "ok", true }, { "product", "CamWall AI" }, { "id", S.Peers.MyId }, { "version", Program.VersionText }, { "paired", cw != null }, { "camwall", cw == null ? null : cw.Name },
                { "nvr", S.Peers.OfKind("nvr") != null }, { "backend", Backend == null ? null : Backend.Name }, { "cameras", n } };
        }

        // GET /api/svc/health: {ok, backend, cameras, fps} (+ details)
        Dictionary<string, object> Health()
        {
            var d = PublicStatus();
            double fps = 0; int analysing = 0;
            lock (pipes) foreach (var p in pipes.Values) { double f = p.AnalysedFps; fps += f; if (f > 0) analysing++; }
            d["fps"] = Math.Round(fps, 1);
            d["analysing"] = analysing;
            d["queueLatencyMs"] = Queue == null ? 0 : Math.Round(Queue.LatencyMs);
            d["schedulerLevel"] = Scheduler == null ? 0 : Scheduler.Level;
            if (Poses != null) d["pose"] = Poses.Health();
            d["llm"] = Llm.HealthInfo();   // the language model chosen for this deployment (NVR preflight)
            d["gpus"] = GpuStatus.Devices(this, false);
            d["load"] = GpuStatus.Load(this);   // ms of model runs per second, per model, any device
            return d;
        }

        Dictionary<string, object> Overview()
        {
            long now = Crypto.NowMs();
            var camList = new List<object>();
            List<Pipeline> list; lock (pipes) list = new List<Pipeline>(pipes.Values);
            list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            foreach (var p in list) camList.Add(p.Status(now));
            var hw = new Dictionary<string, object> {
                { "backend", Backend == null ? "none" : Backend.Name }, { "device", Backend == null ? "" : Backend.Device }, { "model", Backend == null ? "" : Backend.Model },
                { "input", Backend == null ? "" : Backend.InputWidth + "x" + Backend.InputHeight }, { "workers", Backend == null ? 0 : Backend.Workers },
                { "notes", backendNotes }, { "ffmpeg", Ffmpeg.Status }, { "hwDecode", Ffmpeg.HwAccel ?? "software" }, { "hwTested", Ffmpeg.HwTested } };
            if (Queue != null)
            {
                hw["inferMs"] = Math.Round(Queue.InferMs, 1); hw["detectFps"] = Math.Round(Queue.Fps, 1); hw["queueLatencyMs"] = Math.Round(Queue.LatencyMs, 1);
                hw["waiting"] = Queue.Waiting; hw["dropped"] = Queue.Dropped; hw["errors"] = Queue.Errors; hw["lastError"] = Queue.LastError;
                hw["schedulerLevel"] = Scheduler.Level; hw["dropRatio"] = Math.Round(Scheduler.DropRatio, 2);
                // capacity: frames per second the detector can sustain with all its workers busy
                double cap = Queue.InferMs > 0 ? Backend.Workers * 1000.0 / Queue.InferMs : 0;
                hw["capacityFps"] = Math.Round(cap, 1);
                hw["camerasAt5fps"] = (int)Math.Floor(cap / 5);
            }
            if (Backend is MemryXBackend mx) hw["temperatureC"] = Math.Round(mx.Temperature, 1);
            var peers = new List<object>();
            foreach (var p in S.Peers.All())
                peers.Add(new Dictionary<string, object> { { "kind", p.Kind }, { "name", p.Name }, { "serviceUrl", p.ServiceUrl }, { "lastSeenUtc", p.LastSeenUtc == DateTime.MinValue ? 0 : new DateTimeOffset(p.LastSeenUtc).ToUnixTimeMilliseconds() }, { "error", p.LastError } });
            var delivery = new Dictionary<string, object> {
                { "camwallSent", Events.CamWallSent }, { "camwallError", Events.CamWallError }, { "nvrSent", Events.NvrSent }, { "nvrError", Events.NvrError },
                { "nvrReachable", NvrReachable }, { "nvrRelays", nvrRelays.Map.Count }, { "camwallRelays", cwRelays.Map.Count },
                { "nvrRelayError", nvrRelays.Error }, { "camwallRelayError", cwRelays.Error }, { "liveSubscribers", Bus.Count } };
            hw["faceModels"] = Watch.ModelNote;
            if (Poses != null) hw["pose"] = Poses.Status();
            hw["gpus"] = GpuStatus.Devices(this, true); hw["gpu"] = GpuStatus.Summary(); hw["load"] = GpuStatus.Load(this);
            delivery["boxHistory"] = Boxes.Status();
            hw["search"] = Search.Status();
            var faceCams = new List<string>(Watch.FaceCameras());
            return new Dictionary<string, object> {
                { "ok", true }, { "status", PublicStatus() }, { "hardware", hw }, { "faceWatchCameras", faceCams }, { "cameras", camList }, { "peers", peers }, { "delivery", delivery },
                { "uptimeSec", (now - startedUtc) / 1000 }, { "pairing", S.Pairer.Active } };
        }

        void SendFile(WebContext ctx, string name, string type)
        {
            string f = Path.Combine(S.AppDir, "www", name);
            if (!File.Exists(f)) { NotFound(ctx); return; }
            ctx.Response.SetHeader("Cache-Control", "no-cache");
            S.Bytes2(ctx, 200, type, File.ReadAllBytes(f));
        }

        public void NotFound(WebContext ctx) { S.Bytes2(ctx, 404, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("not found")); }

        public void Shutdown()
        {
            running = false;
            S.Stop();
            lock (pipes) foreach (var p in pipes.Values) p.Stop();
            if (Queue != null) Queue.Stop();
            Events.Stop();
            Llm.Stop();
            Watch.Stop();
            Search.Stop();
            Boxes.Stop();
            if (Poses != null) Poses.Dispose();   // before the detector: it may share the MemryX module
            if (Backend != null) try { Backend.Dispose(); } catch { }
        }
    }
}
