// CamWall AI - decoding. One ffmpeg per analysed camera turns its stream into raw BGR frames on stdout, already at
// the analysis frame rate and scaled to fit the detector's input, so .NET never touches compressed video.
//
// Source, best first: the NVR's relay of the camera (variant "source", the untouched camera stream; any other
// variant if that one is missing), else the camera's sub-stream from CamWall's camera list. H.264, H.265 and AV1
// all decode; hardware decoding (NVDEC, QSV, D3D11VA, VAAPI, VideoToolbox) is used when ffmpeg has one that works.
//
// Frame times: each frame is stamped with when it came off the network (its stream time mapped with Core's
// StreamClock, from ffmpeg's -debug_ts), not when the decoder delivered it: decoders hold pictures back (about a
// second for an H.264 stream that doesn't declare "no B-frames"), and CamWall and the NVR stamp their video the same
// way, so the boxes line up with the picture. Frames are thinned to the analysis rate with "select", which keeps each
// frame's own time (the "fps" filter moved times onto its grid and held every frame until the next one arrived).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace CamWall.Ai
{
    public static class Ffmpeg
    {
        public static string Path, ProbePath;
        public static string HwAccel;            // "cuda", "qsv", "d3d11va", "vaapi", "videotoolbox", "dxva2" or null (software)
        public static string Status = "checking for ffmpeg...";
        public static List<string> HwTested = new List<string>();

        // Find ffmpeg (CamWall.Core's FfmpegLocator, the same search as CamWall's) and the first hardware decoder that
        // actually decodes on this computer. A short H.264 clip is made with whatever encoder exists, then decoded with
        // each candidate; ffmpeg errors out on a broken one. Every ffmpeg goes through Core's ChildProcesses, so none
        // outlives the service.
        public static void Init(string configured, string appDir, string workDir, Action<string> log)
        {
            Path = FfmpegLocator.Find(appDir, configured);
            if (Path == null) { Status = "ffmpeg not found: install ffmpeg 6 or later, or set \"ffmpeg\" in config.json"; log("decode: " + Status); return; }
            ProbePath = FfmpegLocator.ProbeNextTo(Path);
            string sample = System.IO.Path.Combine(workDir, "hwtest.mp4");
            try
            {
                if (!File.Exists(sample))
                    Run("-hide_banner -loglevel error -nostdin -y -f lavfi -i testsrc2=size=640x360:rate=10 -frames:v 20 -c:v libx264 -pix_fmt yuv420p \"" + sample + "\"", 30000);
                if (!File.Exists(sample))
                    Run("-hide_banner -loglevel error -nostdin -y -f lavfi -i testsrc2=size=640x360:rate=10 -frames:v 20 -c:v mpeg4 \"" + sample + "\"", 30000);
            }
            catch { }
            var candidates = OperatingSystem.IsWindows() ? new[] { "cuda", "qsv", "d3d11va", "dxva2" }
                           : OperatingSystem.IsMacOS() ? new[] { "videotoolbox" } : new[] { "cuda", "vaapi", "qsv" };
            string available = "";
            try { available = Run("-hide_banner -hwaccels", 10000); } catch { }
            foreach (var hw in candidates)
            {
                if (!available.Contains(hw)) continue;
                if (hw == "vaapi" && !File.Exists("/dev/dri/renderD128")) continue;
                bool ok = File.Exists(sample) && TestHw(hw, sample);
                HwTested.Add(hw + (ok ? " ok" : " failed"));
                if (ok) { HwAccel = hw; break; }
            }
            Status = "ready, " + (HwAccel != null ? "hardware decoding with " + HwAccel : "software decoding");
            log("decode: ffmpeg at " + Path + " - " + Status + (HwTested.Count > 0 ? " (tested: " + string.Join(", ", HwTested) + ")" : ""));
        }

        static bool TestHw(string hw, string sample)
        {
            try
            {
                var p = ChildProcesses.Start(new ProcessStartInfo {
                    FileName = Path, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
                    Arguments = "-hide_banner -loglevel error -nostdin " + HwArgs(hw) + "-i \"" + sample + "\" -f null -" });
                p.StandardOutput.ReadToEndAsync(); var err = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(20000)) { try { p.Kill(); } catch { } return false; }
                return p.ExitCode == 0 && err.Result.IndexOf("fail", StringComparison.OrdinalIgnoreCase) < 0;
            }
            catch { return false; }
        }

        // Hardware decoding with frames copied back to system memory, so the software scaler can follow; ffmpeg falls
        // back to software decoding for a codec the hardware doesn't support (AV1 on older GPUs, for example).
        public static string HwArgs(string hw) { return hw == null ? "" : "-hwaccel " + hw + " "; }

        public static string Run(string args, int timeoutMs)
        {
            var p = ChildProcesses.Start(new ProcessStartInfo { FileName = Path, Arguments = args, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true });
            var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } }
            return o.Result + e.Result;
        }

        // Picture size of a source (ffprobe), or 0x0 when unknown.
        public static void Probe(string url, out int w, out int h)
        {
            w = h = 0;
            if (url.StartsWith("lavfi:"))
            {
                var m = Regex.Match(url, @"size=(\d+)x(\d+)");
                if (m.Success) { w = int.Parse(m.Groups[1].Value); h = int.Parse(m.Groups[2].Value); } else { w = 320; h = 240; }
                return;
            }
            if (ProbePath == null) return;
            try
            {
                string pre = url.StartsWith("rtsp", StringComparison.OrdinalIgnoreCase) ? "-rtsp_transport tcp -timeout 10000000 " : "";
                var p = ChildProcesses.Start(new ProcessStartInfo {
                    FileName = ProbePath, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    Arguments = "-v error " + pre + "-select_streams v:0 -show_entries stream=width,height -of csv=p=0:s=x \"" + url.Replace("\"", "%22") + "\"" });
                var o = p.StandardOutput.ReadToEndAsync(); p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } return; }
                var m = Regex.Match(o.Result, @"(\d+)x(\d+)");
                if (m.Success) { w = int.Parse(m.Groups[1].Value); h = int.Parse(m.Groups[2].Value); }
            }
            catch { }
        }

        public static string Redact(string s) { return Regex.Replace(s ?? "", @"(\w+://)[^/@\s]+@", "$1***@"); }
    }

    // Where one camera's analysis video comes from.
    public class SourceSpec
    {
        public string Url, User, Pass, Origin;   // Origin: "nvr-relay (source)", "camera sub-stream", "dev"
        public int Width, Height;                 // picture size if known
        public string Codec;
        public string Key { get { return Url + "|" + User; } }
        // the address without its query (CamWall relay URLs carry a short-lived ?t= token that changes on every fetch)
        public string Place { get { int q = (Url ?? "").IndexOf('?'); return (q < 0 ? Url : Url.Substring(0, q)) + "|" + User; } }
    }

    // A running ffmpeg producing frames for one camera. Restarts itself after a failure (5 s, growing to 60 s).
    public class FrameSource
    {
        public readonly string CameraId;
        public SourceSpec Spec;
        public int OutW, OutH;          // frame size delivered (fits inside the detector input, aspect kept)
        public double Fps;
        public Action<byte[], int, int, long> OnFrame;   // BGR24 picture, width, height, capture time (UTC ms)
        public long LastFrameUtc, StartedUtc;
        readonly int maxW, maxH;
        public Action<string> Log = delegate { };
        public Func<SourceSpec> Refresh;       // the current address (fresh relay token) before each (re)connect
        public Action OnForbidden = delegate { };
        public string State = "starting", LastError = "";
        public long Frames, Repeats;      // Repeats: frames identical to the one before, not passed on
        public double MeasuredFps;
        public bool NoUpscale;          // only shrink to fit (the face watch wants the main stream's own pixels)

        Process proc;
        Thread thread;
        volatile bool running;
        readonly Queue<string> errLines = new Queue<string>();

        public FrameSource(string cameraId, SourceSpec spec, int maxW, int maxH, double fps)
        {
            CameraId = cameraId; Spec = spec; Fps = fps; this.maxW = maxW; this.maxH = maxH; StartedUtc = Crypto.NowMs();
            SetSize(spec.Width, spec.Height, maxW, maxH);
        }

        void SetSize(int w, int h, int maxW, int maxH)
        {
            if (w <= 0 || h <= 0) { w = 16; h = 9; }
            double s = Math.Min((double)maxW / w, (double)maxH / h);
            OutW = Math.Max(2, (int)Math.Round(w * s / 2) * 2);
            OutH = Math.Max(2, (int)Math.Round(h * s / 2) * 2);
            if (OutW > maxW) OutW = maxW;
            if (OutH > maxH) OutH = maxH;
        }

        public void Start()
        {
            running = true;
            thread = new Thread(Loop) { IsBackground = true, Name = "decode-" + CameraId };
            thread.Start();
        }

        public void Stop()
        {
            running = false;
            try { if (proc != null && !proc.HasExited) proc.Kill(); } catch { }
        }

        string Args()
        {
            // info: showinfo reports each frame's timestamp; -debug_ts each packet's (StreamClock)
            var a = new StringBuilder("-hide_banner -loglevel info -nostats -nostdin -debug_ts ");
            string url = Spec.Url;
            string input;
            if (url.StartsWith("lavfi:")) { a.Append("-re -f lavfi "); input = url.Substring(6); }
            else if (url.StartsWith("rtsp", StringComparison.OrdinalIgnoreCase))
            {
                a.Append(Ffmpeg.HwArgs(Ffmpeg.HwAccel));
                a.Append("-flags low_delay -probesize 1000000 -analyzeduration 1000000 -timeout 15000000 -rtsp_transport tcp ");   // low_delay: no reorder wait (as CamWall's live video)
                input = WithLogin(url, Spec.User, Spec.Pass);
            }
            else if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                a.Append(Ffmpeg.HwArgs(Ffmpeg.HwAccel)).Append("-flags low_delay -rw_timeout 15000000 ");
                input = WithLogin(url, Spec.User, Spec.Pass);
            }
            else { a.Append(Ffmpeg.HwArgs(Ffmpeg.HwAccel)).Append("-re -stream_loop -1 "); input = url; }   // local file (development)
            a.Append("-i \"").Append(input.Replace("\"", "%22")).Append("\" -an -sn -dn ");
            string size = NoUpscale ? "'min(" + maxW + ",iw)':'min(" + maxH + ",ih)'" : maxW + ":" + maxH;
            // the first frame in each 1/fps slot, with its own time (after a jump back in time, the next frame); every
            // frame when the stream has no times. passthrough: each filtered frame is written once, never repeated.
            string f = Fps.ToString("0.###", CultureInfo.InvariantCulture);
            a.Append("-vf \"select='if(isnan(prev_selected_t)+isnan(t),1,gt(floor(t*" + f + "),floor(prev_selected_t*" + f + "))+lt(t,prev_selected_t))'");
            a.Append(",scale=" + size + ":force_original_aspect_ratio=decrease:force_divisible_by=2:flags=bilinear,showinfo\" ");
            a.Append("-fps_mode passthrough -pix_fmt bgr24 -f rawvideo pipe:1");
            return a.ToString();
        }

        static string WithLogin(string url, string user, string pass)
        {
            if (string.IsNullOrEmpty(user)) return url;
            try { return new UriBuilder(url) { UserName = Uri.EscapeDataString(user), Password = Uri.EscapeDataString(pass ?? "") }.Uri.AbsoluteUri; }
            catch { return url; }
        }

        void Loop()
        {
            int backoff = 5;
            while (running)
            {
                if (Ffmpeg.Path == null) { State = "no ffmpeg"; Sleep(10); continue; }
                long started = Crypto.NowMs();
                if (Refresh != null) { var fresh = Refresh(); if (fresh != null && fresh.Place == Spec.Place) Spec = fresh; }
                try { RunOnce(); }
                catch (Exception e) { LastError = e.Message; }
                if (!running) break;
                string why;
                lock (errLines) why = errLines.Count > 0 ? string.Join(" | ", errLines.ToArray()) : "ffmpeg exited";
                LastError = Ffmpeg.Redact(why);
                State = "reconnecting";
                if (why.Contains("403") || why.Contains("401")) { OnForbidden(); backoff = Math.Min(backoff, 3); }
                Log("decode " + CameraId + ": " + LastError + "; retrying in " + backoff + " s");
                if (Crypto.NowMs() - started > 60000) backoff = 5;
                Sleep(backoff);
                backoff = Math.Min(60, backoff * 2);
            }
            State = "stopped";
        }

        void Sleep(int s) { for (int i = 0; i < s * 10 && running; i++) Thread.Sleep(100); }

        void RunOnce()
        {
            lock (errLines) errLines.Clear();
            outputSection = false;
            sizeKnown.Reset();
            while (ptsQueue.TryDequeue(out _)) { }
            offsetMs = double.NaN; lastPtsMs = double.NaN; lastPt = double.NaN; Interlocked.Exchange(ref skipLines, 0);
            Clock.Reset();
            Clock.HttpInput = (Spec.Url ?? "").StartsWith("http", StringComparison.OrdinalIgnoreCase);
            proc = ChildProcesses.Start(new ProcessStartInfo {
                FileName = Ffmpeg.Path, Arguments = Args(), UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true });
            proc.ErrorDataReceived += (o, ev) =>
            {
                if (string.IsNullOrEmpty(ev.Data)) return;
                if (ev.Data.Contains("Parsed_showinfo"))
                {
                    var m = PtsTime.Match(ev.Data);
                    if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double pt))
                    {
                        if (Interlocked.Read(ref skipLines) > 0) Interlocked.Decrement(ref skipLines);   // its frame already used an estimate
                        else ptsQueue.Enqueue(pt);
                    }
                    return;
                }
                if (Clock.Feed(ev.Data, Crypto.NowMs())) return;   // -debug_ts packet times
                if (outputSection && !sizeKnown.IsSet)
                {
                    // "    Stream #0:0: Video: rawvideo (BGR[24] ...), bgr24(...), 640x360, ..." under "Output #0": the frame size
                    var m = OutSize.Match(ev.Data);
                    if (ev.Data.Contains("Video:") && m.Success) { OutW = int.Parse(m.Groups[1].Value); OutH = int.Parse(m.Groups[2].Value); sizeKnown.Set(); }
                }
                if (ev.Data.StartsWith("Output #")) outputSection = true;
                if (ev.Data.StartsWith(" ") || ev.Data.StartsWith("Input #") || ev.Data.StartsWith("Output #") || ev.Data.StartsWith("Stream mapping")) return;   // stream info chatter
                lock (errLines) { errLines.Enqueue(Ffmpeg.Redact(ev.Data)); while (errLines.Count > 5) errLines.Dequeue(); }
            };
            proc.BeginErrorReadLine();
            State = "opening";
            // frames are raw: their size comes from ffmpeg's description of its output (the scaler keeps the aspect)
            for (int i = 0; i < 60 && running && !proc.HasExited && !sizeKnown.IsSet; i++) sizeKnown.Wait(500);
            if (!sizeKnown.IsSet) { if (running && !proc.HasExited) LastError = "no video from the source within 30 s"; try { proc.Kill(); } catch { } return; }
            State = "running";
            var st = proc.StandardOutput.BaseStream;
            int size = OutW * OutH * 3;
            long windowStart = Crypto.NowMs(); int windowFrames = 0;
            byte[] prev = null;
            while (running)
            {
                var buf = new byte[size];
                if (!ReadExact(st, buf, size)) break;
                long now = Crypto.NowMs();
                Frames++; windowFrames++; LastFrameUtc = now;
                long capture = CaptureTime(now);
                // a frame identical to the one before is a repeat (a camera or encoder filling in frames): what it shows
                // happened at the earlier frame's time, so it isn't analysed again (it would read as "stopped, then jumped")
                // (a copy is kept: the frame handler paints privacy masks into the buffer)
                bool repeat = prev != null && buf.AsSpan().SequenceEqual(prev);
                if (prev == null) prev = new byte[size];
                Buffer.BlockCopy(buf, 0, prev, 0, size);
                if (repeat) { Repeats++; continue; }
                if (now - windowStart >= 5000) { MeasuredFps = windowFrames * 1000.0 / (now - windowStart); windowStart = now; windowFrames = 0; }
                try { if (OnFrame != null) OnFrame(buf, OutW, OutH, capture); } catch (Exception e) { Log("frame handler " + CameraId + ": " + e.Message); }
            }
            try { if (!proc.HasExited) proc.Kill(); } catch { }
            try { proc.WaitForExit(2000); } catch { }
        }

        // Capture time of a frame: its presentation time from the stream, mapped to this computer's UTC clock by the
        // StreamClock (when its packet arrived). Until the clock knows (or with an ffmpeg that doesn't log packet times),
        // the smallest frame-arrival-minus-PTS seen stands in; that mapping may slide 1 ms per second, so it follows
        // clock drift and a restarted stream without jumping, but it includes the decoder's delay.
        public readonly StreamClock Clock = new StreamClock();
        static readonly Regex OutSize = new Regex(@", (\d{2,5})x(\d{2,5})[, \[]");
        readonly ManualResetEventSlim sizeKnown = new ManualResetEventSlim(false);
        volatile bool outputSection;
        static readonly Regex PtsTime = new Regex(@"pts_time:\s*(-?[0-9.]+)");
        readonly System.Collections.Concurrent.ConcurrentQueue<double> ptsQueue = new System.Collections.Concurrent.ConcurrentQueue<double>();
        double offsetMs = double.NaN, lastPtsMs = double.NaN; long lastOffsetUtc;

        // showinfo lines and frames come in the same order, but a line can trail its frame by a moment. A frame whose
        // line hasn't arrived takes its time from the previous frame plus one frame interval, and that late line is
        // dropped when it comes, so later frames stay matched to their own lines. Never waits.
        double lastPt = double.NaN;
        long skipLines;

        long CaptureTime(long arrival)
        {
            double pt;
            if (!ptsQueue.TryDequeue(out pt))
            {
                Interlocked.Increment(ref skipLines);
                if (double.IsNaN(lastPt)) return arrival;
                pt = lastPt + 1.0 / Math.Max(0.1, Fps);
            }
            lastPt = pt;
            double ptsMs = pt * 1000, off = arrival - ptsMs;
            if (double.IsNaN(offsetMs) || (!double.IsNaN(lastPtsMs) && ptsMs < lastPtsMs - 1000)) offsetMs = off;   // first frame, or the stream restarted
            else
            {
                offsetMs += (arrival - lastOffsetUtc) / 1000.0;   // the mapping may slide 1 ms per second (clock drift)
                if (off < offsetMs) offsetMs = off;
            }
            lastPtsMs = ptsMs; lastOffsetUtc = arrival;
            long t = Clock.Utc(pt, arrival);
            if (t == long.MinValue) t = (long)Math.Round(ptsMs + offsetMs);
            return t > arrival ? arrival : t;
        }


        static bool ReadExact(Stream st, byte[] b, int n)
        {
            int off = 0;
            while (off < n)
            {
                int r = st.Read(b, off, n - off);
                if (r <= 0) return false;
                off += r;
            }
            return true;
        }
    }
}
