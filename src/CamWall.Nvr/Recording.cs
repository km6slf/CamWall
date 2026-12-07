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
            var lim = U.O(Cfg, "encoderSessions");
            if (lim != null) foreach (var kv in lim) Encoders.SessionLimit[kv.Key] = (int)U.L(lim, kv.Key, 8);
            if (Ff.Ffmpeg == null) return;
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
            new Thread(Supervisor) { IsBackground = true, Name = "recorder-supervisor" }.Start();
            new Thread(MotionLoop) { IsBackground = true, Name = "motion" }.Start();
            new Thread(TranscodeLoop) { IsBackground = true, Name = "av1-archive" }.Start();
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

        List<RecSpec> DesiredSpecs()
        {
            var modes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in Cameras()) { string m = RecordModeOf(c); if (m != null) modes[U.S(c, "id")] = m; }
            // cameras in a running deployment's kit record with the kit's mode
            foreach (var r in Db.Query("SELECT dc.camera_id, dc.record_mode FROM deployment_cameras dc JOIN deployments d ON d.id=dc.deployment_id WHERE d.state='running'"))
            {
                string m = r["record_mode"] == null ? "Sub" : RecordModeOf(new Dictionary<string, object> { { "record", U.S(r, "record_mode") } });
                if (m == null) modes.Remove(U.S(r, "camera_id")); else modes[U.S(r, "camera_id")] = m;
            }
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
            return specs;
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

            var cc = CamCfg(id);
            var spec = new RecSpec {
                CamId = id, CamName = U.S(c, "name", id), Stream = want, Mode = mode, Dev = dev,
                Width = (int)U.L(pick, "width"), Height = (int)U.L(pick, "height"), Fps = U.D(pick, "fps"),
                Quality = U.S(cc, "quality", U.S(c, "quality", U.S(Cfg, "quality", "Normal"))),
                EncoderPref = U.S(cc, "encoder", U.S(c, "encoder", U.S(Cfg, "encoder", "auto"))),
                MaxKbps = (int)U.L(cc, "maxKbps", U.L(c, "maxKbps", 0)) };
            string user = U.S(c, "user"), pass = U.S(c, "pass");
            string rtsp = U.S(pick, "rtsp"), mjpeg = U.S(pick, "mjpeg"), devIn = dev ? U.S(pick, "devInput") : null;
            if (!string.IsNullOrEmpty(devIn))
            {
                spec.InputArgs = devIn;   // raw ffmpeg input arguments, dev mode only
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
        public bool IndexSegment(Recorder r, string tmpFile, long startUtc, long endUtc)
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
                long id = Db.Insert("INSERT INTO segments(camera_id,stream,start_utc,end_utc,path,bytes,codec,mime,width,height,keyframes,init_bytes,source,encoder,bitrate) " +
                                    "VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8,@p9,@p10,@p11,'nvr',@p12,@p13)",
                                    spec.CamId, spec.Stream, startUtc, endUtc, RelPath(path), bytes, codec, mime, r.ProbedW, r.ProbedH, frags, initBytes, r.Encoder, bitrate);
                Db.Exec("UPDATE gaps SET end_utc=@p2 WHERE camera_id=@p0 AND stream=@p1 AND end_utc IS NULL", spec.CamId, spec.Stream, startUtc);
                motionQueue.Add(new MotionJob { SegId = id, Path = path, Cam = spec.CamId, Stream = spec.Stream, Start = startUtc, End = endUtc });
                return true;
            }
            catch (Exception e) { Log("index " + spec.Key + ": " + e.Message); return false; }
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
                    if (!MotionOn || Ff.Ffmpeg == null) continue;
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
                    if (maxFrac >= U.D(Cfg, "motionFraction", 0.02)) MotionAt(job.Cam, job.Start, job.End, maxFrac);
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

        // ---- background AV1: segments recorded with -c copy are re-encoded to AV1 as soon as possible, verified
        // (duration and frame count) and swapped in place. Exports and evidence packages are copies, never touched.
        readonly HashSet<long> transcodeTried = new HashSet<long>();
        public string TranscodeStatus = "idle";

        void TranscodeLoop()
        {
            while (running)
            {
                try
                {
                    if (!U.B(Cfg, "archiveAv1", true) || !Encoders.Probed) { Thread.Sleep(5000); continue; }
                    string enc = Encoders.BestAv1ForBackground();
                    if (enc == null) { TranscodeStatus = "no AV1 encoder"; Thread.Sleep(30000); continue; }
                    var seg = Db.Row("SELECT * FROM segments WHERE encoder='copy' AND transcoded=0 AND COALESCE(codec,'')<>'av1' ORDER BY id LIMIT 1");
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
            var r = Ff.Run(Ff.Ffmpeg, "-hide_banner -loglevel error -nostdin " + Encoders.InputArgs(enc) + "-i " + Ff.Q(src) + " -map 0:v:0 -an " +
                           Encoders.Args(enc, quality, cap) + " -flags +global_header -f mp4 -movflags +frag_keyframe+empty_moov+default_base_moof -y " + Ff.Q(tmp), 120000);
            bool ok = r.Exit == 0 && Ff.Probe(tmp, true, out d1, out c1, out w, out h, out f1) && c1 == "av1" && Math.Abs(d1 - d0) < 0.25 && f1 == f0;
            if (!ok)
            {
                try { File.Delete(tmp); } catch { }
                Db.Exec("UPDATE segments SET transcoded=-1 WHERE id=@p0", id);
                Log("av1 archive: segment " + id + " not replaced (" + (r.Exit != 0 ? Ff.LastLine(r.Err) : "verification failed: duration or frame count differ") + ")");
                return;
            }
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
    }
}
