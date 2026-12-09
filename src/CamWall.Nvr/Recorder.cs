// CamWall NVR - one recorder per recorded camera stream: one ffmpeg that reads the camera once (RTSP over TCP),
// encodes once (see Encoders.cs) and writes, through the tee muxer,
//   - 10-second fragmented-MP4 segments cut on keyframes (segment muxer, with a CSV list of finished segments), and
//   - the same encoded stream as fragmented MP4 on stdout, for the live relay ("encoded" variant);
// plus, when encoding, an untouched copy of the camera stream to a loopback TCP socket ("source" relay variant,
// for CamWall AI analysis). The supervisor restarts a dead recorder within 5 seconds and records gaps.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace CamWall.Nvr
{
    // What to record: built from CamWall's camera dict (or a deployment's kit).
    public class RecSpec
    {
        public string CamId, CamName, Stream, Mode;      // Stream: "Main" or "Sub"; Mode: "Sub", "Main", "Both"
        public string InputArgs;                          // everything up to and including -i (with "<url>" when InputUrl is null)
        public string InputUrl, User, Pass;               // the camera's address and login: CameraLogin.Url at each start, so
                                                          // the login never appears on ffmpeg's command line
        public string Note;                               // a warning for the Status page (e.g. "Sub" looks like a main stream)
        public bool Mjpeg, Dev, DevEncodeOnly, DevBreakEncoder;   // DevBreakEncoder: dev-mode test of the copy fallback
        public bool RawInput;                             // dev mode: InputArgs are a "devInput" (no hardware decoding before it)
        public bool Audio;                                // the camera's "recordAudio": record its audio (as Opus) too
        public string Quality = "Normal", EncoderPref = "auto";
        public int MaxKbps, Width, Height;
        public double Fps;
        public string Key { get { return CamId + "/" + Stream; } }
        public string Signature { get { return string.Join("|", InputArgs, InputUrl, User, PassHash, Quality, EncoderPref, MaxKbps, Mode, Audio); } }
        string PassHash { get { return string.IsNullOrEmpty(Pass) ? "" : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Pass))); } }
        // share of a 1080p30 camera, for CPU-encoder capacity
        public double Load
        {
            get
            {
                double px = Width * (double)Height;
                if (px <= 0) px = Stream == "Sub" ? 640 * 360 : 1920 * 1080;
                double fps = Fps > 0 ? Fps : Stream == "Sub" ? 15 : 25;
                if (Mjpeg) fps = 5;
                return px * fps / (1920.0 * 1080 * 30);
            }
        }
    }

    // Fans a fragmented-MP4 byte stream out to HTTP clients: each new client gets the init segment and the latest
    // fragment (which starts on a keyframe), then every fragment as it arrives.
    public class RelayHub
    {
        readonly object gate = new object();
        byte[] init, lastFrag;
        readonly List<byte[]> gop = new List<byte[]>();   // the fragments since the last keyframe, replayed to a new viewer
        long gopBytes;
        readonly List<BlockingCollection<byte[]>> subs = new List<BlockingCollection<byte[]>>();
        public string Mime, Variant;
        public long Bytes, Fragments;
        public DateTime LastUtc = DateTime.MinValue;
        public volatile bool Closed;

        long rateBytes; DateTime rateSince = DateTime.UtcNow;
        public int Kbps;   // measured over the last 10 s or so
        public bool Live { get { return init != null && (DateTime.UtcNow - LastUtc).TotalSeconds < 15; } }
        public int Viewers { get { lock (gate) return subs.Count; } }

        // Read boxes until the stream ends. Never stops reading while ffmpeg runs (ffmpeg would block on a full pipe).
        public void Feed(Stream s)
        {
            var initBuf = new MemoryStream();
            byte[] moof = null;
            var hdr = new byte[16];
            try
            {
                while (true)
                {
                    if (!ReadFull(s, hdr, 0, 8)) break;
                    long size = Mp4.BE32(hdr, 0);
                    string type = Encoding.ASCII.GetString(hdr, 4, 4);
                    int hl = 8;
                    if (size == 1) { if (!ReadFull(s, hdr, 8, 8)) break; size = (long)Mp4.BE64(hdr, 8); hl = 16; }
                    if (size < hl || size > 256L * 1024 * 1024) break;   // not MP4 any more: give up on this run
                    var box = new byte[size];
                    Buffer.BlockCopy(hdr, 0, box, 0, hl);
                    if (!ReadFull(s, box, hl, (int)(size - hl))) break;
                    Bytes += size;
                    if (type == "ftyp") { initBuf.SetLength(0); initBuf.Write(box, 0, box.Length); }
                    else if (type == "moov")
                    {
                        initBuf.Write(box, 0, box.Length);
                        lock (gate) { init = initBuf.ToArray(); lastFrag = null; gop.Clear(); gopBytes = 0; Mime = Mp4.CodecString(box); }
                        Publish(init);
                    }
                    else if (type == "moof") moof = box;
                    else if (type == "mdat" && moof != null)
                    {
                        var frag = new byte[moof.Length + box.Length];
                        Buffer.BlockCopy(moof, 0, frag, 0, moof.Length); Buffer.BlockCopy(box, 0, frag, moof.Length, box.Length);
                        moof = null;
                        bool key = Mp4.StartsWithSync(moof);
                        lock (gate)
                        {
                            lastFrag = frag;
                            if (key || gopBytes > 32L * 1024 * 1024) { gop.Clear(); gopBytes = 0; }
                            if (key || gop.Count > 0) { gop.Add(frag); gopBytes += frag.Length; }
                        }
                        Fragments++; LastUtc = DateTime.UtcNow;
                        rateBytes += frag.Length;
                        double secs = (LastUtc - rateSince).TotalSeconds;
                        if (secs >= 10) { Kbps = (int)(rateBytes * 8 / 1000 / secs); rateBytes = 0; rateSince = LastUtc; }
                        Publish(frag);
                    }
                }
            }
            catch { }
        }

        static bool ReadFull(Stream s, byte[] b, int off, int n)
        {
            while (n > 0) { int r = s.Read(b, off, n); if (r <= 0) return false; off += r; n -= r; }
            return true;
        }

        void Publish(byte[] data)
        {
            lock (gate)
                for (int i = subs.Count - 1; i >= 0; i--)
                    if (!subs[i].TryAdd(data)) { subs[i].CompleteAdding(); subs.RemoveAt(i); }   // too slow: drop the viewer
        }

        public BlockingCollection<byte[]> Subscribe()
        {
            var q = new BlockingCollection<byte[]>(120);
            lock (gate)
            {
                if (init != null) q.Add(init);
                // from the last keyframe on, so the viewer's decoder can start at once (fragments are ~100 ms, not a GOP)
                if (init != null) foreach (var g in gop) if (!q.TryAdd(g)) break;
                subs.Add(q);
            }
            return q;
        }
        public void Unsubscribe(BlockingCollection<byte[]> q) { lock (gate) subs.Remove(q); }

        public void Close()
        {
            Closed = true;
            lock (gate) { foreach (var q in subs) q.CompleteAdding(); subs.Clear(); init = null; lastFrag = null; gop.Clear(); gopBytes = 0; }
        }
    }

    public class Recorder
    {
        public RecSpec Spec;
        readonly NvrServer N;
        Process p;
        public string Encoder = "copy";
        public RelayHub Encoded = new RelayHub { Variant = "encoded" }, Source;
        TcpListener srcListener;
        public string TmpDir;
        int listConsumed;
        long anchor = long.MinValue;
        readonly StreamClock clock = new StreamClock();   // when packets came off the network (-debug_ts), for segment times
        public long LastEndUtc;
        public string State = "starting", LastError = "";
        public long LastErrorMs;   // when LastError happened
        DateTime nextStart = DateTime.MinValue, runStarted;
        int fails, encFails;
        bool softDecode;   // hardware decoding failed twice for this recorder: software decoding, hardware encoding
        DateTime encFallbackUntil = DateTime.MinValue;
        bool gotSegment, stopping, firstStart = true;
        public int ProbedW, ProbedH;
        public string ProbedCodec;
        public long Segments;
        readonly Queue<string> errLines = new Queue<string>();
        public string Command = "";
        public string RunId = "";   // this ffmpeg run: its segments share one timeline and init (HLS joins them)

        public Recorder(NvrServer n, RecSpec spec, long lastEndUtc)
        {
            N = n; Spec = spec; LastEndUtc = lastEndUtc;
            TmpDir = Path.Combine(N.RecDir, U.SafeName(spec.CamId), ".tmp", spec.Stream.ToLowerInvariant());
        }

        // how the camera's video is decoded for the encoder: a hardware decoder's name, or "software"
        string Decoding
        {
            get
            {
                if (Spec.RawInput) return "software";
                string hw = softDecode ? "" : N.Encoders.HwAccelFor(Encoder);
                return hw.Length > 0 ? hw : "software";
            }
        }

        public bool Running { get { try { return p != null && !p.HasExited; } catch { return false; } } }

        public Dictionary<string, object> Info()
        {
            return new Dictionary<string, object> {
                { "camera", Spec.CamId }, { "name", Spec.CamName }, { "stream", Spec.Stream }, { "state", State }, { "encoder", Encoder },
                { "codec", ProbedCodec }, { "width", ProbedW }, { "height", ProbedH }, { "segments", Segments },
                // an old error is dropped once two minutes have been recorded since
                { "lastEndUtc", LastEndUtc }, { "error", LastErrorMs > 0 && LastEndUtc > LastErrorMs + 120000 ? "" : LastError }, { "errorUtc", LastErrorMs }, { "relayViewers", Encoded.Viewers + (Source != null ? Source.Viewers : 0) },
                { "decoding", Encoder == "copy" ? "" : Decoding },
                { "copyFallbackUntil", encFallbackUntil > DateTime.UtcNow ? (object)new DateTimeOffset(encFallbackUntil).ToUnixTimeMilliseconds() : null }, { "note", Spec.Note } };
        }

        // Called by the supervisor every 250 ms.
        public void Tick()
        {
            if (stopping) return;
            if (p != null)
            {
                ConsumeList();
                bool exited; try { exited = p.HasExited; } catch { exited = true; }
                if (exited) OnExit();
            }
            else if (DateTime.UtcNow >= nextStart) Start();
        }

        void Start()
        {
            try
            {
                Directory.CreateDirectory(TmpDir);
                Salvage();
                try { File.Delete(Path.Combine(TmpDir, "list.csv")); } catch { }
                if (firstStart)
                {
                    // after the NVR was stopped (or the camera wasn't recorded), the time since the last segment is a gap
                    firstStart = false;
                    if (LastEndUtc > 0 && Crypto.NowMs() - LastEndUtc > 2000)
                        N.OpenGap(Spec.CamId, Spec.Stream, LastEndUtc, "not recording (NVR stopped, or the camera was not set to record)");
                }
                listConsumed = 0; anchor = long.MinValue; gotSegment = false; runStarted = DateTime.UtcNow;
                RunId = Spec.Key + "-" + runStarted.Ticks;
                clock.Reset();
                lock (errLines) errLines.Clear();

                // encoder: the pool's choice, or copy while the encoder is in its 10-minute penalty
                string pref = Spec.EncoderPref;
                if (Spec.Dev && Spec.DevEncodeOnly && (pref == "copy")) pref = "auto";
                Encoder = encFallbackUntil > DateTime.UtcNow ? "copy" : N.Encoders.Acquire(pref, Spec.Load, null);
                if (Encoder == "copy" && (Spec.Mjpeg || Spec.DevEncodeOnly)) Encoder = "libx264";   // pictures can't be copied into MP4

                string codec = EncoderPool.CodecOf(Encoder);
                int cap = EncoderPool.CapKbps(Spec.Stream, ProbedW > 0 ? ProbedW : Spec.Width, ProbedH > 0 ? ProbedH : Spec.Height, Spec.Quality, codec, Spec.MaxKbps);
                // level-tagged info lines carry -debug_ts packet times (StreamClock); only warnings and errors are kept
                var a = new StringBuilder("-hide_banner -loglevel level+info -debug_ts -nostats ");
                bool encode = Encoder != "copy";
                if (encode && !Spec.RawInput) a.Append(N.Encoders.InputArgs(Encoder, softDecode));
                else if (encode) a.Append(N.Encoders.DeviceArgs(Encoder));
                a.Append(Spec.InputArgs).Append(' ');
                if (Spec.InputUrl != null) a.Append(Ff.Q(CameraLogin.Url(Spec.InputUrl, Spec.User, Spec.Pass))).Append(' ');

                // the untouched camera stream for analysis (only when we encode; with copy the relay already is the source)
                Source = null;
                if (encode && !Spec.Mjpeg && !Spec.DevEncodeOnly)
                {
                    srcListener = new TcpListener(IPAddress.Loopback, 0);
                    srcListener.Start();
                    int port = ((IPEndPoint)srcListener.LocalEndpoint).Port;
                    Source = new RelayHub { Variant = "source" };
                    var hub = Source; var lst = srcListener;
                    new Thread(() => { try { using (var c = lst.AcceptTcpClient()) using (var ns = c.GetStream()) hub.Feed(ns); } catch { } finally { try { lst.Stop(); } catch { } } })
                        { IsBackground = true, Name = "relay-src " + Spec.Key }.Start();
                    a.Append("-map 0:v:0 -c copy -an -f mp4 -movflags +frag_keyframe+empty_moov+default_base_moof -frag_duration 100000 tcp://127.0.0.1:" + port + " ");
                }

                // audio only when the camera is set to record it (consent laws): re-encoded to Opus, in the segments only
                bool audio = Spec.Audio && !Spec.Mjpeg && !Spec.DevEncodeOnly;
                a.Append("-map 0:v:0 ");
                if (audio) a.Append("-map 0:a:0? ").Append(Ff.AudioArgs).Append(' '); else a.Append("-an ");
                a.Append("-sn -dn ");
                // frame rate limit for encoded recordings (sub 15, main 30 fps): a 60 fps camera would otherwise need
                // about twice the bits for the same picture and run past its cap
                if (encode && !Spec.Mjpeg) a.Append("-fpsmax ").Append(Spec.Stream == "Sub" ? 15 : 30).Append(' ');
                if (encode) a.Append(EncoderPool.Filter(Encoder, "")).Append(N.Encoders.Args(Encoder, Spec.Quality, cap)).Append(" -flags +global_header ").Append(Spec.Dev && Spec.DevBreakEncoder ? "-no_such_encoder_option 1 " : "");
                else a.Append("-c:v copy ");
                if (Spec.Mjpeg) a.Append("-r 5 ");
                int segSec = N.SegmentSeconds;
                string frag = "+frag_keyframe+empty_moov+default_base_moof";
                a.Append("-f tee \"[f=segment:segment_time=" + segSec + ":segment_format=mp4:segment_format_options=movflags\\=" + frag +
                         ":reset_timestamps=1:segment_list=list.csv:segment_list_type=csv]seg_%09d.mp4|[" + (audio ? "select=v:" : "") + "f=mp4:onfail=ignore:movflags=" + frag + ":frag_duration=100000]pipe\\:1\"");
                Command = a.ToString();

                Encoded.Close();
                Encoded = new RelayHub { Variant = codec == "copy" ? "source" : codec };
                p = ChildProcesses.Start(Ff.Psi(Ff.Ffmpeg, Command, TmpDir));
                var proc = p; var enc = Encoded;
                new Thread(() => enc.Feed(proc.StandardOutput.BaseStream)) { IsBackground = true, Name = "relay " + Spec.Key }.Start();
                new Thread(() =>
                {
                    try
                    {
                        string line, rest; bool keep = false;
                        while ((line = proc.StandardError.ReadLine()) != null)
                        {
                            string level = StreamClock.Level(line, out rest);
                            if (level != "") keep = level == "warning" || level == "error" || level == "fatal" || level == "panic";
                            if (!keep) { clock.Feed(rest, Crypto.NowMs()); continue; }
                            lock (errLines) { errLines.Enqueue(rest); while (errLines.Count > 20) errLines.Dequeue(); }
                        }
                    }
                    catch { }
                }) { IsBackground = true, Name = "ffmpeg-err " + Spec.Key }.Start();
                State = "recording";
                N.Log("recorder " + Spec.Key + ": started with " + Encoder + (encode ? " (cap " + cap + " kbit/s, " + Spec.Quality + ", decoding: " + Decoding + ")" : ""));
            }
            catch (Exception e)
            {
                LastError = "could not start ffmpeg: " + e.Message; LastErrorMs = Crypto.NowMs();
                N.Log("recorder " + Spec.Key + ": " + LastError);
                p = null; State = "error";
                N.Encoders.Release(Encoder, Spec.Load);
                N.OpenGap(Spec.CamId, Spec.Stream, LastEndUtc > 0 ? LastEndUtc : Crypto.NowMs(), LastError);
                fails++; nextStart = DateTime.UtcNow.AddSeconds(Math.Min(4, 1 + fails));
            }
        }

        string LastErr() { lock (errLines) { var a = errLines.ToArray(); return a.Length > 0 ? a[a.Length - 1] : ""; } }

        void OnExit()
        {
            int code = -1; try { code = p.ExitCode; } catch { }
            ConsumeList();
            try { p.Dispose(); } catch { }
            p = null;
            Salvage();
            N.Encoders.Release(Encoder, Spec.Load);
            try { if (srcListener != null) srcListener.Stop(); } catch { }
            string why = LastErr();
            LastError = "ffmpeg exited (" + Ff.ExitText(code) + ")" + (why.Length > 0 ? ": " + why : ""); LastErrorMs = Crypto.NowMs();
            State = "restarting";
            if (!stopping) N.OpenGap(Spec.CamId, Spec.Stream, LastEndUtc > 0 ? LastEndUtc : new DateTimeOffset(runStarted).ToUnixTimeMilliseconds(), LastError);
            if (gotSegment) { fails = 0; encFails = 0; }
            else
            {
                fails++;
                if (Encoder != "copy" && !Spec.Mjpeg && !Spec.DevEncodeOnly && ++encFails >= 2 && !softDecode && !Spec.RawInput && N.Encoders.HwAccelFor(Encoder).Length > 0)
                {
                    // first step back: decode in software, still encode in hardware
                    softDecode = true;
                    encFails = 0;
                    N.Log("recorder " + Spec.Key + ": " + Encoder + " with " + N.Encoders.HwAccelFor(Encoder) + " decoding failed twice in a row; decoding in software from now on (" + why + ")");
                }
                else if (Encoder != "copy" && !Spec.Mjpeg && !Spec.DevEncodeOnly && encFails >= 2)
                {
                    encFallbackUntil = DateTime.UtcNow.AddMinutes(10);
                    encFails = 0;
                    N.Log("recorder " + Spec.Key + ": encoder " + Encoder + " failed twice in a row; recording a copy of the camera stream for 10 minutes (" + why + ")");
                }
            }
            nextStart = DateTime.UtcNow.AddSeconds(Math.Min(4, fails <= 1 ? 1 : fails));   // always back within 5 s
            N.Log("recorder " + Spec.Key + ": " + LastError + "; restarting");
        }

        // Finished segments, from the segment muxer's CSV list ("file,start,end" in stream seconds).
        void ConsumeList()
        {
            string list = Path.Combine(TmpDir, "list.csv");
            if (!File.Exists(list)) return;
            string[] lines;
            try
            {
                using (var f = new FileStream(list, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var r = new StreamReader(f)) lines = r.ReadToEnd().Replace("\r", "").Split('\n');
            }
            catch { return; }
            // the last element is "" after a complete line, or a partly written line: skip it
            for (int i = listConsumed; i < lines.Length - 1; i++)
            {
                listConsumed = i + 1;
                var parts = lines[i].Split(',');
                double s, e;
                if (parts.Length < 3 || !double.TryParse(parts[1], NumberStyles.Float, U.Inv, out s) || !double.TryParse(parts[2], NumberStyles.Float, U.Inv, out e)) continue;
                string file = Path.Combine(TmpDir, parts[0].Trim('"'));
                if (!File.Exists(file)) continue;
                // Stream times map to UTC by when the camera's packets arrived (StreamClock), so a segment's times
                // don't include the decoder's and encoder's delay; CamWall AI stamps its boxes the same way.
                // Without packet times: the list line is written when the segment closes, i.e. when the next segment's
                // first keyframe leaves the encoder, so "now" is the end of this segment. Delivery is never early, so
                // the smallest (now - stream time) seen is the best anchor; a stall of more than 3 s re-anchors.
                long now = Crypto.NowMs();
                long est = clock.Known(now) ? clock.Utc(e, now) - (long)Math.Round(e * 1000) : now - (long)Math.Round(e * 1000);
                if (anchor == long.MinValue || est < anchor || est > anchor + 3000 || clock.Known(now)) anchor = est;
                long startUtc = anchor + (long)Math.Round(s * 1000), endUtc = anchor + (long)Math.Round(e * 1000);
                if (LastEndUtc > 0 && startUtc < LastEndUtc && LastEndUtc - startUtc < 2000) startUtc = LastEndUtc;   // no overlaps from jitter
                Finish(file, startUtc, endUtc, e);
            }
        }

        // mediaEnd: where the segment ends on this run's timeline (s), NaN when unknown (salvaged)
        void Finish(string file, long startUtc, long endUtc, double mediaEnd)
        {
            if (endUtc <= startUtc) { try { File.Delete(file); } catch { } return; }
            // where it starts on the run's timeline: its end less the video it holds (the list's start time is 0 for
            // a run's first segment, whose first packet can come later)
            double dur = double.IsNaN(mediaEnd) ? -1 : Mp4.VideoSeconds(file);
            double mediaStart = dur > 0 ? Math.Max(0, mediaEnd - dur) : double.NaN;
            if (ProbedCodec == null)
            {
                double d; string c; int w, h; long fr;
                if (Ff.Probe(file, false, out d, out c, out w, out h, out fr)) { ProbedCodec = c; ProbedW = w; ProbedH = h; }
            }
            if (N.IndexSegment(this, file, startUtc, endUtc, mediaStart))
            {
                gotSegment = true; Segments++;
                LastEndUtc = endUtc;
            }
        }

        // Segments left behind by a crash or a kill: the list may not name them. Fragmented MP4 stays playable up to
        // the last whole fragment, so index what is there, ending at the file's last write.
        void Salvage()
        {
            try
            {
                if (!Directory.Exists(TmpDir)) return;
                var files = Directory.GetFiles(TmpDir, "seg_*.mp4");
                Array.Sort(files, StringComparer.Ordinal);
                foreach (var f in files)
                {
                    var fi = new FileInfo(f);
                    double dur; string c; int w, h; long fr;
                    if (fi.Length < 2048 || !Ff.Probe(f, false, out dur, out c, out w, out h, out fr) || dur < 0.5) { try { File.Delete(f); } catch { } continue; }
                    long end = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                    long start = end - (long)(dur * 1000);
                    if (LastEndUtc > 0 && start < LastEndUtc) start = LastEndUtc;
                    if (ProbedCodec == null) { ProbedCodec = c; ProbedW = w; ProbedH = h; }
                    Finish(f, start, end, double.NaN);
                }
            }
            catch (Exception e) { N.Log("recorder " + Spec.Key + ": salvage: " + e.Message); }
        }

        public void Stop()
        {
            stopping = true;
            State = "stopped";
            var proc = p;
            if (proc != null)
            {
                try { proc.StandardInput.Write("q"); proc.StandardInput.Flush(); } catch { }
                try { if (!proc.WaitForExit(6000)) proc.Kill(true); } catch { }
                try { proc.WaitForExit(3000); } catch { }
                ConsumeList();
                try { proc.Dispose(); } catch { }
                p = null;
                N.Encoders.Release(Encoder, Spec.Load);
            }
            Salvage();
            try { if (srcListener != null) srcListener.Stop(); } catch { }
            Encoded.Close();
            if (Source != null) Source.Close();
        }
    }
}
