// CamWall NVR - which streams to record, the supervisor, the segment index and gaps, motion events, and the
// background job that re-encodes copied (-c copy) segments to AV1.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace CamWall.Nvr
{
    public partial class NvrServer
    {
        readonly object recLock = new object();
        readonly Dictionary<string, Recorder> recorders = new Dictionary<string, Recorder>(StringComparer.OrdinalIgnoreCase);
        string EncodersFile { get { return Path.Combine(S.DataDir, "encoders.json"); } }

        void StartRecording()
        {
            Encoders.Log = Log;
            Encoders.VaapiDevice = U.S(Cfg, "vaapiDevice", Encoders.VaapiDevice);   // e.g. /dev/dri/renderD129 with two GPUs
            var lim = U.O(Cfg, "encoderSessions");
            if (lim != null) foreach (var kv in lim) Encoders.SessionLimit[kv.Key] = (int)U.L(lim, kv.Key, 8);
            if (Ff.Ffmpeg == null) return;
            if (Ff.StartError.Length > 0)
            {
                // ffmpeg is there but can't run yet (a fresh install whose libraries aren't set up): nothing is
                // probed or cached; check again after 2, 5 and 15 minutes, then every 15 minutes
                new Thread(() =>
                {
                    int[] waits = { 2, 5, 15 };
                    for (int i = 0; running && Ff.StartError.Length > 0; i++)
                    {
                        Thread.Sleep(TimeSpan.FromMinutes(waits[Math.Min(i, waits.Length - 1)]));
                        Ff.Find(S.AppDir, U.S(Cfg, "ffmpeg"));
                        if (Ff.Ffmpeg == null || Ff.StartError.Length > 0) { Log("ffmpeg still can't start: " + (Ff.StartError.Length > 0 ? Ff.StartError : "not found")); continue; }
                        Log("ffmpeg: " + Ff.Ffmpeg + " (" + Ff.Version + ") runs now");
                        if (Ff.VersionWarning != null) Log("WARNING: " + Ff.VersionWarning);
                        Encoders.Probe(EncodersFile);
                        Reconcile();
                    }
                }) { IsBackground = true, Name = "ffmpeg-retry" }.Start();
            }
            else
            {
                Encoders.Load(EncodersFile, Ff.Version);
                bool cached = Encoders.Probed;
                var probe = new Thread(() =>
                {
                    // re-probe each start (drivers change), in the background when a recent result is already cached
                    Encoders.Probe(EncodersFile);
                    if (!cached) Reconcile();
                }) { IsBackground = true, Name = "encoder-probe" };
                probe.Start();
                if (cached) Reconcile();
            }
            new Thread(Supervisor) { IsBackground = true, Name = "recorder-supervisor" }.Start();
            new Thread(MotionLoop) { IsBackground = true, Name = "motion" }.Start();
            new Thread(TranscodeLoop) { IsBackground = true, Name = "av1-archive" }.Start();
            new Thread(HeldLoop) { IsBackground = true, Name = "main-keep" }.Start();
        }

        void Supervisor()
        {
            DateTime lastReconcile = DateTime.UtcNow;
            while (running)
            {
                List<Recorder> list;
                lock (recLock) list = recorders.Values.ToList();
                foreach (var r in list) { try { r.Tick(); } catch (Exception e) { Log("recorder " + r.Spec.Key + ": " + e.Message); } }
                if ((DateTime.UtcNow - lastReconcile).TotalSeconds >= 10)
                {
                    lastReconcile = DateTime.UtcNow;
                    if (DevMode) ReloadDevCams();
                    try { Reconcile(); } catch (Exception e) { Log("reconcile: " + e.Message); }
                }
                Thread.Sleep(250);
            }
        }

        void StopRecording()
        {
            List<Recorder> list;
            lock (recLock) { list = recorders.Values.ToList(); recorders.Clear(); }
            foreach (var r in list) r.Stop();
        }

        // ---- what to record
        // CamWall's camera dict: record (bool, or a mode string), recordStream ("Sub" | "Main" | "Both" | "SD"),
        // streams [{key, role, encoding, width, height, rtsp, mjpeg, snapshot}], user, pass. Missing fields are fine.
        public static string RecordModeOf(Dictionary<string, object> c)
        {
            object v; c.TryGetValue("record", out v);
            string mode = null;
            if (v is bool) mode = (bool)v ? U.S(c, "recordStream", "Sub") : null;
            else if (v != null)
            {
                string s = Convert.ToString(v);
                if (s == "true") mode = U.S(c, "recordStream", "Sub");
                else if (s != "false" && s != "" && s != "0") mode = s;
            }
            if (mode == null) return null;
            mode = mode.Trim();
            if (mode.Equals("main", StringComparison.OrdinalIgnoreCase)) return "Main";
            if (mode.Equals("both", StringComparison.OrdinalIgnoreCase)) return "Both";
            if (mode.StartsWith("sd", StringComparison.OrdinalIgnoreCase) || mode.Equals("off", StringComparison.OrdinalIgnoreCase)) return null;   // SD only: nothing on the NVR
            return "Sub";
        }

        // When the main stream is kept: "always", or only around "motion", "alerts" (CamWall AI events and operator notes)
        // or "either". The main stream is still recorded throughout, so the seconds before a trigger are there; segments
        // no trigger needs are deleted once there has been time to decide (HeldLoop).
        public static string MainWhenOf(string v)
        {
            v = (v ?? "").Trim().ToLowerInvariant();
            return v == "motion" || v == "alerts" || v == "either" ? v : "always";
        }
        readonly Dictionary<string, string> mainWhen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public string MainWhen(string cam) { lock (mainWhen) { string w; return mainWhen.TryGetValue(cam ?? "", out w) ? w : "always"; } }
        bool NeedsMotion(string cam) { string w = MainWhen(cam); return w == "motion" || w == "either"; }

        List<RecSpec> DesiredSpecs()
        {
            var modes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var whens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in Cameras()) { string m = RecordModeOf(c); if (m != null) { modes[U.S(c, "id")] = m; whens[U.S(c, "id")] = MainWhenOf(U.S(c, "recordMainWhen")); } }
            // cameras in a running deployment's kit record with the kit's mode
            foreach (var r in Db.Query("SELECT dc.camera_id, dc.record_mode, dc.main_when FROM deployment_cameras dc JOIN deployments d ON d.id=dc.deployment_id WHERE d.state='running'"))
            {
                string m = r["record_mode"] == null ? "Sub" : RecordModeOf(new Dictionary<string, object> { { "record", U.S(r, "record_mode") } });
                if (m == null) modes.Remove(U.S(r, "camera_id")); else { modes[U.S(r, "camera_id")] = m; whens[U.S(r, "camera_id")] = MainWhenOf(U.S(r, "main_when")); }
            }
            lock (mainWhen) { mainWhen.Clear(); foreach (var kv in whens) mainWhen[kv.Key] = kv.Value; }
            var specs = new List<RecSpec>();
            foreach (var kv in modes)
            {
                var c = Camera(kv.Key);
                if (c == null) continue;
                foreach (var st in kv.Value == "Both" ? new[] { "Main", "Sub" } : new[] { kv.Value })
                {
                    var spec = SpecFor(c, st, kv.Value);
                    if (spec != null && !specs.Any(x => x.Key == spec.Key)) specs.Add(spec);
                }
            }
            return StorageFilter(specs);   // deployment storage limits and the nearly-full drive (StorageLimit.cs)
        }

        // false for a camera with only snapshot (JPEG) addresses: no video stream, so no recorder. A camera whose ONVIF
        // streams aren't known yet counts as having video.
        public const string SnapshotOnlyNote = "Snapshot-only cameras can't be recorded (no video stream).";
        public bool HasVideo(Dictionary<string, object> c)
        {
            if (c == null) return true;
            if (U.B(c, "dev") && DevMode) return true;
            var streams = U.A(c, "streams").OfType<Dictionary<string, object>>().ToList();
            if (streams.Any(s => !string.IsNullOrEmpty(U.S(s, "rtsp")) || !string.IsNullOrEmpty(U.S(s, "mjpeg")))) return true;
            return streams.Count == 0 && !string.IsNullOrEmpty(U.S(c, "onvif"));
        }

        RecSpec SpecFor(Dictionary<string, object> c, string want, string mode)
        {
            string id = U.S(c, "id");
            bool dev = U.B(c, "dev") && DevMode;
            var streams = U.A(c, "streams").OfType<Dictionary<string, object>>().ToList();
            Func<Dictionary<string, object>, bool> usable = s => !string.IsNullOrEmpty(U.S(s, "rtsp")) || !string.IsNullOrEmpty(U.S(s, "mjpeg")) || (dev && !string.IsNullOrEmpty(U.S(s, "devInput")));
            var cands = streams.Where(usable).ToList();
            if (cands.Count == 0) return null;
            Func<Dictionary<string, object>, long> px = s => U.L(s, "width") * U.L(s, "height");
            // the stream whose role matches, preferring RTSP; otherwise the smallest (Sub) or largest (Main)
            var pick = cands.Where(s => string.Equals(U.S(s, "role"), want, StringComparison.OrdinalIgnoreCase))
                            .OrderBy(s => string.IsNullOrEmpty(U.S(s, "rtsp")) ? 1 : 0).FirstOrDefault()
                       ?? (want == "Sub" ? cands.OrderBy(px).FirstOrDefault() : cands.OrderByDescending(px).FirstOrDefault());
            if (mode == "Both" && want == "Sub" && cands.Count == 1) return null;   // one stream only: record it once, as Main
            string note = SubTooBig(id, want, pick, cands, px);

            var cc = CamCfg(id);
            var spec = new RecSpec {
                CamId = id, CamName = U.S(c, "name", id), Stream = want, Mode = mode, Dev = dev,
                Width = (int)U.L(pick, "width"), Height = (int)U.L(pick, "height"), Fps = U.D(pick, "fps"),
                Quality = U.S(cc, "quality", U.S(c, "quality", U.S(Cfg, "quality", "Normal"))),
                EncoderPref = U.S(cc, "encoder", U.S(c, "encoder", U.S(Cfg, "encoder", "auto"))),
                MaxKbps = (int)U.L(cc, "maxKbps", U.L(c, "maxKbps", 0)), Audio = U.B(c, "recordAudio"), Note = note };
            string user = U.S(c, "user"), pass = U.S(c, "pass");
            string rtsp = U.S(pick, "rtsp"), mjpeg = U.S(pick, "mjpeg"), devIn = dev ? U.S(pick, "devInput") : null;
            if (!string.IsNullOrEmpty(devIn))
            {
                spec.InputArgs = devIn;   // raw ffmpeg input arguments, dev mode only
                spec.RawInput = true;
                spec.DevEncodeOnly = devIn.Contains("lavfi");
                spec.DevBreakEncoder = U.B(c, "devBreakEncoder");
            }
            else if (!string.IsNullOrEmpty(rtsp))
                spec.InputArgs = "-rtsp_transport tcp -timeout 10000000 -fflags +genpts -i " + Ff.Q(WithLogin(rtsp, user, pass));
            else
            {
                spec.Mjpeg = true;
                spec.InputArgs = "-use_wallclock_as_timestamps 1 -rw_timeout 15000000 -f mjpeg -i " + Ff.Q(WithLogin(mjpeg, user, pass));
            }
            return spec;
        }

        // Safety net for multi-channel devices (NVRs, hubs) whose stream roles were ranked across channels: a "Sub" of
        // 1280x720 or more while the camera has a smaller stream, among many streams or next to another of the same size,
        // is probably another channel's main stream.
        readonly HashSet<string> subWarned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string SubTooBig(string id, string want, Dictionary<string, object> pick, List<Dictionary<string, object>> cands, Func<Dictionary<string, object>, long> px)
        {
            if (want != "Sub" || px(pick) < 1280L * 720) return null;
            var small = cands.Where(s => px(s) > 0 && px(s) < px(pick)).OrderBy(px).FirstOrDefault();
            if (small == null || (cands.Count < 4 && cands.Count(s => px(s) == px(pick)) < 2)) return null;
            string note = "\"Sub\" is " + U.L(pick, "width") + "x" + U.L(pick, "height") + " but the camera also has a " + U.L(small, "width") + "x" + U.L(small, "height") +
                          " stream: if this is one channel of an NVR or hub, split it into channels in CamWall (camera's Edit page)";
            lock (subWarned) if (subWarned.Add(id + "|" + note)) Log("WARNING: recorder " + id + "/Sub: " + note);
            return note;
        }

        static string WithLogin(string url, string user, string pass)
        {
            if (string.IsNullOrEmpty(user)) return url;
            try { return new UriBuilder(url) { UserName = Uri.EscapeDataString(user), Password = Uri.EscapeDataString(pass ?? "") }.Uri.AbsoluteUri; }
            catch { return url; }
        }

        public void Reconcile()
        {
            if (Ff.Ffmpeg == null || !Encoders.Probed) return;
            var want = DesiredSpecs().ToDictionary(s => s.Key, StringComparer.OrdinalIgnoreCase);
            var toStop = new List<Recorder>();
            lock (recLock)
            {
                foreach (var kv in recorders.ToList())
                {
                    RecSpec s;
                    if (!want.TryGetValue(kv.Key, out s) || s.Signature != kv.Value.Spec.Signature) { toStop.Add(kv.Value); recorders.Remove(kv.Key); }
                }
            }
            foreach (var r in toStop) { Log("recorder " + r.Spec.Key + ": stopping"); r.Stop(); }
            lock (recLock)
                foreach (var s in want.Values)
                    if (!recorders.ContainsKey(s.Key))
                    {
                        long lastEnd = Db.Long("SELECT MAX(end_utc) FROM segments WHERE camera_id=@p0 AND stream=@p1", s.CamId, s.Stream);
                        recorders[s.Key] = new Recorder(this, s, lastEnd);
                        Log("recorder " + s.Key + ": recording " + s.CamName + " (" + s.Stream + ")");
                    }
        }

        public List<Recorder> Recorders() { lock (recLock) return recorders.Values.ToList(); }
        public Recorder FindRecorder(string cam, string stream)
        {
            lock (recLock)
            {
                Recorder r;
                if (stream != null && recorders.TryGetValue(cam + "/" + stream, out r)) return r;
                return recorders.Values.Where(x => string.Equals(x.Spec.CamId, cam, StringComparison.OrdinalIgnoreCase)).OrderBy(x => x.Spec.Stream == "Sub" ? 0 : 1).FirstOrDefault();
            }
        }

        // ---- gaps
        public void OpenGap(string cam, string stream, long startUtc, string reason)
        {
            if (Db.Long("SELECT COUNT(*) FROM gaps WHERE camera_id=@p0 AND stream=@p1 AND end_utc IS NULL", cam, stream) > 0) return;
            Db.Exec("INSERT INTO gaps(camera_id,stream,start_utc,end_utc,reason) VALUES(@p0,@p1,@p2,NULL,@p3)", cam, stream, startUtc, reason);
        }

        // ---- the segment index
        public bool IndexSegment(Recorder r, string tmpFile, long startUtc, long endUtc, double mediaStart = double.NaN)
        {
            var spec = r.Spec;
            try
            {
                var t = DateTimeOffset.FromUnixTimeMilliseconds(startUtc).UtcDateTime;
                string dir = Path.Combine(RecDir, U.SafeName(spec.CamId), t.ToString("yyyy-MM-dd", U.Inv), t.ToString("HH", U.Inv));
                Directory.CreateDirectory(dir);
                string name = startUtc + (spec.Mode == "Both" ? "-" + spec.Stream.ToLowerInvariant() : "") + ".mp4";
                string path = Path.Combine(dir, name);
                if (File.Exists(path)) path = Path.Combine(dir, startUtc + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".mp4");
                File.Move(tmpFile, path);
                long initBytes; int frags; string mime;
                Mp4.Inspect(path, out initBytes, out frags, out mime);
                long bytes = new FileInfo(path).Length;
                string codec = Mp4.CodecName(mime) ?? r.ProbedCodec;
                long bitrate = bytes * 8000 / Math.Max(1, endUtc - startUtc);
                int held = spec.Stream == "Main" && MainWhen(spec.CamId) != "always" ? 1 : 0;
                bool known = !double.IsNaN(mediaStart) && initBytes > 0;
                long id = Db.Insert("INSERT INTO segments(camera_id,stream,start_utc,end_utc,path,bytes,codec,mime,width,height,keyframes,init_bytes,source,encoder,bitrate,held,audio,run_id,media_start,init_hash) " +
                                    "VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8,@p9,@p10,@p11,'nvr',@p12,@p13,@p14,@p15,@p16,@p17,@p18)",
                                    spec.CamId, spec.Stream, startUtc, endUtc, RelPath(path), bytes, codec, mime, r.ProbedW, r.ProbedH, frags, initBytes, r.Encoder, bitrate, held, Mp4.AudioOf(mime),
                                    known ? r.RunId : null, known ? (object)mediaStart : null, known ? InitHash(path, initBytes) : null);
                Db.Exec("UPDATE gaps SET end_utc=@p2 WHERE camera_id=@p0 AND stream=@p1 AND end_utc IS NULL", spec.CamId, spec.Stream, startUtc);
                motionQueue.Add(new MotionJob { SegId = id, Path = path, Cam = spec.CamId, Stream = spec.Stream, Start = startUtc, End = endUtc });
                return true;
            }
            catch (Exception e) { Log("index " + spec.Key + ": " + e.Message); return false; }
        }

        // a short hash of a segment's init part (ftyp + moov): equal for segments one encoder session made alike
        static string InitHash(string path, long initBytes)
        {
            try
            {
                var b = new byte[Math.Min(initBytes, 1 << 20)];
                using (var f = File.OpenRead(path)) f.ReadAtLeast(b, b.Length, false);
                return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(b)).Substring(0, 16).ToLowerInvariant();
            }
            catch { return null; }
        }

        // paths are stored relative to the recordings folder, so the folder can move
        public string RelPath(string full) { return Path.GetRelativePath(RecDir, full).Replace('\\', '/'); }
        public string FullPath(string rel) { return Path.IsPathRooted(rel) ? rel : Path.Combine(RecDir, rel.Replace('/', Path.DirectorySeparatorChar)); }

        // ---- motion events (only when no CamWall AI does detection): keyframe differences on a 64x36 grey picture
        class MotionJob { public long SegId, Start, End; public string Path, Cam, Stream; }
        readonly BlockingCollection<MotionJob> motionQueue = new BlockingCollection<MotionJob>(1000);
        readonly Dictionary<string, byte[]> motionPrev = new Dictionary<string, byte[]>();
        readonly Dictionary<string, long[]> motionOpen = new Dictionary<string, long[]>();   // cam -> {eventId, endUtc}

        bool MotionOn
        {
            get
            {
                string m = U.S(Cfg, "motion", "auto").ToLowerInvariant();
                return m == "true" || (m == "auto" && S.Peers.OfKind("ai") == null);
            }
        }

        void MotionLoop()
        {
            foreach (var job in motionQueue.GetConsumingEnumerable())
            {
                if (!running) break;
                try
                {
                    bool events = MotionOn;
                    if (!(events || NeedsMotion(job.Cam)) || Ff.Ffmpeg == null) continue;   // also measured when it decides what main stream to keep
                    // one stream per camera: the sub-stream when both are recorded
                    if (job.Stream == "Main") { bool hasSub; lock (recLock) hasSub = recorders.ContainsKey(job.Cam + "/Sub"); if (hasSub) continue; }
                    var r = Ff.Run(Ff.Ffmpeg, "-hide_banner -loglevel error -nostdin -skip_frame nokey -i " + Ff.Q(job.Path) +
                                   " -an -vf scale=64:36,format=gray -fps_mode passthrough -f rawvideo pipe:1", 30000, true);
                    const int F = 64 * 36;
                    int n = r.OutBytes.Length / F;
                    if (n == 0) continue;
                    double maxFrac = 0;
                    byte[] prev; motionPrev.TryGetValue(job.Cam, out prev);
                    for (int i = 0; i < n; i++)
                    {
                        var cur = new byte[F];
                        Buffer.BlockCopy(r.OutBytes, i * F, cur, 0, F);
                        if (prev != null)
                        {
                            int changed = 0;
                            for (int k = 0; k < F; k++) if (Math.Abs(cur[k] - prev[k]) > 25) changed++;
                            maxFrac = Math.Max(maxFrac, changed / (double)F);
                        }
                        prev = cur;
                    }
                    motionPrev[job.Cam] = prev;
                    Db.Exec("UPDATE segments SET motion=@p1 WHERE id=@p0", job.SegId, maxFrac);
                    if (events && maxFrac >= U.D(Cfg, "motionFraction", 0.02)) MotionAt(job.Cam, job.Start, job.End, maxFrac);
                }
                catch (Exception e) { Log("motion: " + e.Message); }
            }
        }

        void MotionAt(string cam, long start, long end, double score)
        {
            long[] open;
            if (motionOpen.TryGetValue(cam, out open) && start - open[1] <= 30000)
            {
                Db.Exec("UPDATE events SET end_utc=@p1, score=MAX(COALESCE(score,0),@p2) WHERE id=@p0", open[0], end, score);
                open[1] = end;
                return;
            }
            long dep = DeploymentAt(cam, start);
            long id = Db.Insert("INSERT INTO events(ext_id,source,deployment_id,camera_id,start_utc,end_utc,alert,severity,score,review_state,created_utc) VALUES(@p0,'nvr',@p1,@p2,@p3,@p4,'motion','low',@p5,'New',@p6)",
                Guid.NewGuid().ToString("N"), dep > 0 ? (object)dep : null, cam, start, end, score, Crypto.NowMs());
            motionOpen[cam] = new[] { id, end };
            // without CamWall AI, the NVR's motion events badge the wall in CamWall
            if (S.Peers.CamWall() != null && S.Peers.OfKind("ai") == null)
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    var res = S.CamWall.PostEvents(new List<object> { new Dictionary<string, object> {
                        { "id", "nvr-" + id }, { "camera", cam }, { "label", "Motion" }, { "icon", "motion" }, { "severity", "Low" },
                        { "utc", start }, { "text", "Motion on " + CamName(cam) } } });
                    if (!res.Ok) Log("could not send a motion event to CamWall: " + (res.Error ?? "HTTP " + res.Status));
                });
        }

        public long DeploymentAt(string cam, long utc)
        {
            return Db.Long("SELECT d.id FROM deployments d JOIN deployment_cameras dc ON dc.deployment_id=d.id WHERE dc.camera_id=@p0 AND d.state IN ('running','closed') " +
                           "AND COALESCE(d.started_utc,d.start_utc) <= @p1 AND (COALESCE(d.closed_utc,d.end_utc) IS NULL OR COALESCE(d.closed_utc,d.end_utc) >= @p1 OR d.state='running') ORDER BY d.id DESC LIMIT 1", cam, utc);
        }

        // ---- the held main stream: keep the segments a trigger needs, delete the rest
        // config: mainKeep {preSeconds (10), postSeconds (30), decideSeconds (60: wait for late AI events and motion)}
        public long HeldKept, HeldDropped, HeldBytesDropped;

        void HeldLoop()
        {
            while (running)
            {
                Thread.Sleep(5000);
                try { DecideHeld(); } catch (Exception e) { Log("main stream keep: " + e.Message); }
            }
        }

        void DecideHeld()
        {
            var mk = U.O(Cfg, "mainKeep");
            long pre = 1000 * U.L(mk, "preSeconds", 10), post = 1000 * U.L(mk, "postSeconds", 30), decide = 1000 * U.L(mk, "decideSeconds", 60);
            double frac = U.D(Cfg, "motionFraction", 0.02);
            long now = Crypto.NowMs();
            foreach (var s in Db.Query("SELECT id, camera_id, start_utc, end_utc, path, bytes FROM segments WHERE held=1 AND end_utc<@p0 ORDER BY end_utc LIMIT 200", now - post - decide))
            {
                string cam = U.S(s, "camera_id"), when = MainWhen(cam);
                long id = U.L(s, "id"), lo = U.L(s, "start_utc") - post, hi = U.L(s, "end_utc") + pre;   // a trigger from 'post' before to 'pre' after
                bool keep = when == "always";
                if (!keep && (when == "motion" || when == "either"))
                    keep = Db.Long("SELECT COUNT(*) FROM segments WHERE camera_id=@p0 AND motion>=@p1 AND start_utc<@p3 AND end_utc>@p2", cam, frac, lo, hi) > 0;
                if (!keep && (when == "alerts" || when == "either"))
                    keep = Db.Long("SELECT COUNT(*) FROM events WHERE camera_id=@p0 AND source<>'nvr' AND start_utc<@p2 AND COALESCE(end_utc,start_utc)>@p1", cam, lo, hi) > 0
                        || Db.Long("SELECT COUNT(*) FROM notes WHERE (camera_id=@p0 OR camera_id IS NULL) AND utc<@p2 AND utc>@p1", cam, lo, hi) > 0;
                if (keep) { Db.Exec("UPDATE segments SET held=0 WHERE id=@p0", id); HeldKept++; continue; }
                try { File.Delete(FullPath(U.S(s, "path"))); } catch (Exception e) { Log("main stream keep: segment " + id + " not deleted (" + e.Message + ")"); continue; }
                Db.Exec("DELETE FROM segments WHERE id=@p0", id);
                RecordDeletion(cam, U.L(s, "start_utc"), U.L(s, "end_utc"));
                HeldDropped++; HeldBytesDropped += U.L(s, "bytes");
            }
            FlushDeletions("main stream not kept");   // only times with no sub-stream left reach CamWall AI
        }

        // ---- background AV1: segments recorded with -c copy are re-encoded to AV1 as soon as possible, verified
        // (duration and frame count) and swapped in place. Exports and evidence packages are copies, never touched.
        readonly HashSet<long> transcodeTried = new HashSet<long>();
        public string TranscodeStatus = "idle";
        // failures: a segment is given up after 3 tries; the same ffmpeg error 3 times in a row (whatever the segment)
        // means something on this computer is wrong, so the job waits 1, 2, 4 ... up to 30 minutes between tries
        readonly Dictionary<long, int> transcodeFails = new Dictionary<long, int>();
        string transcodeLastErr = "";
        int transcodeSameErr;
        DateTime transcodePausedUntil = DateTime.MinValue;

        void TranscodeLoop()
        {
            while (running)
            {
                try
                {
                    if (!U.B(Cfg, "archiveAv1", true) || !Encoders.Probed) { Thread.Sleep(5000); continue; }
                    if (DateTime.UtcNow < transcodePausedUntil) { Thread.Sleep(5000); continue; }
                    string enc = Encoders.BestAv1ForBackground();
                    if (enc == null) { TranscodeStatus = "no AV1 encoder"; Thread.Sleep(30000); continue; }
                    var seg = Db.Row("SELECT * FROM segments WHERE encoder='copy' AND transcoded=0 AND COALESCE(codec,'')<>'av1' AND id NOT IN (" + TriedList() + ") ORDER BY id LIMIT 1");
                    if (seg == null || transcodeTried.Contains(U.L(seg, "id"))) { TranscodeStatus = "idle"; Thread.Sleep(3000); continue; }
                    TranscodeStatus = "re-encoding segment " + U.L(seg, "id") + " with " + enc;
                    TranscodeOne(seg, enc);
                }
                catch (Exception e) { Log("av1 archive: " + e.Message); Thread.Sleep(5000); }
            }
        }

        void TranscodeOne(Dictionary<string, object> seg, string enc)
        {
            long id = U.L(seg, "id");
            transcodeTried.Add(id);
            string src = FullPath(U.S(seg, "path"));
            if (!File.Exists(src)) { Db.Exec("UPDATE segments SET transcoded=-1 WHERE id=@p0", id); return; }
            double d0, d1; string c0, c1; int w, h; long f0, f1;
            if (!Ff.Probe(src, true, out d0, out c0, out w, out h, out f0)) { Db.Exec("UPDATE segments SET transcoded=-1 WHERE id=@p0", id); return; }
            var cc = CamCfg(U.S(seg, "camera_id"));
            string quality = U.S(cc, "quality", U.S(Cfg, "quality", "Normal"));
            int cap = EncoderPool.CapKbps(U.S(seg, "stream"), w, h, quality, "av1", (int)U.L(cc, "maxKbps", 0));
            string tmp = src + ".av1.tmp";
            Func<bool, ProcResult> run = soft => Ff.Run(Ff.Ffmpeg, "-hide_banner -loglevel error -nostdin " + Encoders.InputArgs(enc, soft) + "-i " + Ff.Q(src) + " -map 0:v:0 -map 0:a? -c:a copy " +
                           EncoderPool.Filter(enc, "") + Encoders.Args(enc, quality, cap) + " -flags +global_header -f mp4 -movflags +frag_keyframe+empty_moov+default_base_moof -y " + Ff.Q(tmp), 120000);
            var r = run(false);
            if (r.Exit != 0 && Encoders.InputArgs(enc).Contains("-hwaccel")) r = run(true);   // hardware decoding failed: software decoding
            if (r.Exit != 0)
            {
                // ffmpeg failed: the segment stays a copy and is tried again (3 tries at most)
                try { File.Delete(tmp); } catch { }
                string err = Ff.FirstError(r.Err, enc);
                if (err.Length == 0) err = "exit code " + Ff.ExitText(r.Exit);
                int n; transcodeFails.TryGetValue(id, out n); transcodeFails[id] = ++n;
                if (n >= 3) { Db.Exec("UPDATE segments SET transcoded=-1 WHERE id=@p0", id); transcodeFails.Remove(id); }
                else transcodeTried.Remove(id);
                transcodeSameErr = err == transcodeLastErr ? transcodeSameErr + 1 : 1;
                transcodeLastErr = err;
                if (transcodeSameErr >= 3)
                {
                    int min = Math.Min(30, 1 << Math.Min(5, transcodeSameErr - 3));
                    transcodePausedUntil = DateTime.UtcNow.AddMinutes(min);
                    TranscodeStatus = "paused for " + min + " min: the same error " + transcodeSameErr + " times in a row (" + err + ")";
                    Log("av1 archive: " + TranscodeStatus);
                }
                else { Log("av1 archive: segment " + id + " not replaced (" + err + ")" + (n >= 3 ? "; given up after 3 tries" : "; will try again")); Thread.Sleep(5000); }
                return;
            }
            transcodeSameErr = 0; transcodeLastErr = "";
            bool ok = Ff.Probe(tmp, true, out d1, out c1, out w, out h, out f1) && c1 == "av1" && Math.Abs(d1 - d0) < 0.25 && f1 == f0;
            if (!ok)
            {
                try { File.Delete(tmp); } catch { }
                Db.Exec("UPDATE segments SET transcoded=-1 WHERE id=@p0", id);
                Log("av1 archive: segment " + id + " not replaced (verification failed: duration or frame count differ)");
                return;
            }
            transcodeFails.Remove(id);
            long newBytes = new FileInfo(tmp).Length, oldBytes = new FileInfo(src).Length;
            try { File.Move(tmp, src, true); }
            catch (Exception e) { try { File.Delete(tmp); } catch { } transcodeTried.Remove(id); Log("av1 archive: segment " + id + " busy (" + e.Message + "), will retry"); Thread.Sleep(2000); return; }
            long initBytes; int frags; string mime;
            Mp4.Inspect(src, out initBytes, out frags, out mime);
            long dur = Math.Max(1, U.L(seg, "end_utc") - U.L(seg, "start_utc"));
            Db.Exec("UPDATE segments SET bytes=@p1, codec='av1', mime=@p2, init_bytes=@p3, keyframes=@p4, encoder=@p5, bitrate=@p6, frames=@p7, transcoded=1 WHERE id=@p0",
                id, newBytes, mime, initBytes, frags, enc, newBytes * 8000 / dur, f0);
            if (transcodeLogged++ % 50 == 0) Log("av1 archive: segment " + id + " " + (oldBytes / 1024) + " KB -> " + (newBytes / 1024) + " KB with " + enc);
        }
        int transcodeLogged;
        string TriedList() { lock (transcodeTried) return transcodeTried.Count == 0 ? "0" : string.Join(",", transcodeTried.Count > 500 ? transcodeTried.Take(500) : transcodeTried); }
    }
}
