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
using System.Linq;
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
        static string workDir;
        public static void Init(string configured, string appDir, string workDir, Action<string> log) { Init(configured, appDir, workDir, log, 0); }

        static void Init(string configured, string appDir, string workDir, Action<string> log, int attempt)
        {
            Ffmpeg.workDir = workDir;
            Path = FfmpegLocator.Find(appDir, configured, m => log("decode: " + m));
            if (Path == null) { Status = "ffmpeg not found: install ffmpeg 6 or later, or set \"ffmpeg\" in config.json"; log("decode: " + Status); return; }
            ProbePath = FfmpegLocator.ProbeNextTo(Path);
            // ffmpeg there but unable to run (a fresh install whose libraries aren't set up yet): nothing is tested
            // now; try again after 2, 5 and 15 minutes, then every 15 minutes
            string startErr = StartError();
            if (startErr != null)
            {
                Status = "ffmpeg can't start: " + startErr + " (checking again in a few minutes)";
                log("decode: ffmpeg at " + Path + " - " + Status);
                int[] waits = { 2, 5, 15 };
                int wait = waits[Math.Min(attempt, waits.Length - 1)];
                new Thread(() => { Thread.Sleep(TimeSpan.FromMinutes(wait)); Init(configured, appDir, workDir, log, attempt + 1); }) { IsBackground = true, Name = "ffmpeg-retry" }.Start();
                return;
            }
            HwTested.Clear(); HwAccel = null;
            string sample = System.IO.Path.Combine(workDir, "hwtest.mp4");
            try
            {
                if (File.Exists(sample) && new FileInfo(sample).Length < 1000) File.Delete(sample);   // a broken sample from an earlier failure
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

        // null when "ffmpeg -version" works, else the first line of what it printed
        static string StartError()
        {
            try
            {
                var p = ChildProcesses.Start(new ProcessStartInfo { FileName = Path, Arguments = "-hide_banner -version", UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true });
                var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } return "ffmpeg -version didn't finish in 15 s"; }
                if (p.ExitCode == 0 && o.Result.Contains("ffmpeg version")) return null;
                foreach (var l in (e.Result + "\n" + o.Result).Replace("\r", "").Split('\n')) if (l.Trim().Length > 0) return l.Trim();
                return "exit code " + p.ExitCode;
            }
            catch (Exception ex) { return ex.Message; }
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
        public static string HwArgs(string hw) { return hw == null ? "" : "-hwaccel " + hw + " " + (hw == HwAccel && HwDevice != null ? "-hwaccel_device " + HwDevice + " " : ""); }

        // The decoding GPU: the one the models use (Gpu.cs), so frames don't cross between cards. Set after the GPU
        // choice (Ai.cs); null keeps ffmpeg's default device.
        public static string HwDevice;

        // cuda: the CUDA device number (CUDA_DEVICE_ORDER=PCI_BUS_ID, set in Gpus.Configure, is inherited by ffmpeg);
        // d3d11va: the DXGI adapter number; vaapi: the render node. qsv and the others keep their default.
        public static void UseChosenGpu(Action<string> log)
        {
            HwDevice = null;
            var g = Gpus.Chosen;
            if (HwAccel == null || g == null || Path == null) return;
            string dev = null;
            if (HwAccel == "cuda" && g.VendorId == Gpus.Nvidia && g.CudaIndex >= 0) dev = g.CudaIndex.ToString(CultureInfo.InvariantCulture);
            else if (HwAccel == "d3d11va" && OperatingSystem.IsWindows()) dev = g.Index.ToString(CultureInfo.InvariantCulture);
            else if (HwAccel == "vaapi" && g.Node != "") dev = g.Node;
            string models = Gpus.ModelsOnGpu ? "the GPU the models use" : Gpus.ModelProvider(g, Gpus.Providers) == null ? "for decoding only: the models run on the CPU in this build" : "for decoding only: the models use OpenVINO's AUTO device";
            if (dev == null) { log("decode: " + HwAccel + " decoding uses ffmpeg's default device (chosen GPU: " + g.Label + "; " + models + ")"); return; }
            if (Gpus.All.Count(x => HwAccel != "cuda" || x.VendorId == Gpus.Nvidia) <= 1) return;   // only one such GPU: nothing to choose
            HwDevice = dev;
            string sample = System.IO.Path.Combine(workDir ?? "", "hwtest.mp4");
            if (File.Exists(sample) && !TestHw(HwAccel, sample)) { log("decode: " + HwAccel + " decoding on device " + dev + " (" + g.Label + ") failed its test; using ffmpeg's default device"); HwDevice = null; return; }
            log("decode: " + HwAccel + " decoding on device " + dev + " (" + g.Label + "), " + models);
        }

        // Cameras whose hardware decoding failed (NVDEC out of surfaces, say): software decoding from then on.
        public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> SoftwareOnly =
            new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        // a line of ffmpeg's log that says hardware decoding went wrong (2), or a decoding error that may come from it
        // or from a damaged stream (1), or neither (0)
        public static int HwErrorLine(string line)
        {
            if (string.IsNullOrEmpty(line)) return 0;
            if (Regex.IsMatch(line, @"No decoder surfaces left|Failed to (execute|map|create|get|transfer)|hwaccel (initialisation|initialization) returned error|CUDA_ERROR|hardware accelerator failed|Failed setup for format|vaEndPicture", RegexOptions.IgnoreCase)) return 2;
            if (Regex.IsMatch(line, @"Error while decoding|decode_slice_header error|error while decoding MB|concealing \d+ (DC|AC|MV) errors", RegexOptions.IgnoreCase)) return 1;
            return 0;
        }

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
        int hwErrors; volatile bool surfaceWarning;
        string lastLogged = ""; long lastLoggedUtc; int repeats;

        // hardware decoding unless it failed for this camera
        string Hw { get { return Ffmpeg.SoftwareOnly.ContainsKey(CameraId) ? null : Ffmpeg.HwAccel; } }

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
                a.Append(Ffmpeg.HwArgs(Hw));
                a.Append("-flags low_delay -probesize 1000000 -analyzeduration 1000000 -timeout 15000000 -rtsp_transport tcp ");   // low_delay: no reorder wait (as CamWall's live video)
                input = WithLogin(url, Spec.User, Spec.Pass);
            }
            else if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                a.Append(Ffmpeg.HwArgs(Hw)).Append("-flags low_delay -rw_timeout 15000000 ");
                input = WithLogin(url, Spec.User, Spec.Pass);
            }
            else { a.Append(Ffmpeg.HwArgs(Hw)).Append("-re -stream_loop -1 "); input = url; }   // local file (development)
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
                string startErr = null;
                runError = null;
                try { RunOnce(); }
                catch (Exception e) { startErr = e.Message; }
                if (!running) break;
                // why: the start error, or what ffmpeg said last (its stderr tail), with its exit code
                string why, tail;
                lock (errLines) tail = string.Join(" | ", errLines.ToArray());
                if (startErr != null) why = "could not start ffmpeg (" + Ffmpeg.Path + "): " + startErr;
                else
                {
                    string code = ExitText();
                    why = (runError ?? "ffmpeg exited" + (code != "" ? " (" + code + ")" : "")) + (tail.Length > 0 ? ": " + tail : "");
                }
                LastError = Ffmpeg.Redact(why);
                State = "reconnecting";
                if (why.Contains("403") || why.Contains("401")) { OnForbidden(); backoff = Math.Min(backoff, 3); }
                bool hwFailed = Hw != null && (hwErrors >= 3 || (surfaceWarning && hwErrors > 0) || (framesThisRun == 0 && hwErrors > 0));
                if (hwFailed)
                {
                    Ffmpeg.SoftwareOnly[CameraId] = LastError;
                    Log("decode " + CameraId + ": hardware decoding (" + Ffmpeg.HwAccel + ") failed for this camera" + (surfaceWarning ? " (the decoder ran out of surfaces)" : "") + "; using software decoding from now on");
                    backoff = 1;
                }
                // the same error again: logged once, then every 5 minutes with a count
                long nowLog = Crypto.NowMs();
                if (LastError != lastLogged || nowLog - lastLoggedUtc > 300000)
                {
                    Log("decode " + CameraId + ": " + LastError + (repeats > 0 ? " (and " + repeats + " times before)" : "") + "; retrying in " + backoff + " s");
                    lastLogged = LastError; lastLoggedUtc = nowLog; repeats = 0;
                }
                else repeats++;
                if (framesThisRun > 0) { backoff = Math.Min(backoff, 3); lastLogged = ""; }   // it was working: retry soon
                if (Crypto.NowMs() - started > 60000) backoff = Math.Min(backoff, 5);
                Sleep(backoff);
                backoff = Math.Min(60, backoff * 2);
            }
            State = "stopped";
        }

        long framesThisRun;
        string runError;   // set by RunOnce when it ends the run itself

        // "exit code 1", "exit code 0xC0000005" (a crash), or "" while it hasn't exited
        string ExitText()
        {
            try
            {
                if (proc == null || !proc.HasExited) return "";
                int c = proc.ExitCode;
                return "exit code " + (c < -0xFFFF || c > 0xFFFF ? "0x" + c.ToString("X8") : c.ToString(CultureInfo.InvariantCulture));
            }
            catch { return ""; }
        }

        void Sleep(int s) { for (int i = 0; i < s * 10 && running; i++) Thread.Sleep(100); }

        void RunOnce()
        {
            lock (errLines) errLines.Clear();
            hwErrors = 0; surfaceWarning = false; framesThisRun = 0;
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
                if (ev.Data.Contains("decode surfaces, exceeding the hardware limit")) surfaceWarning = true;   // NVDEC: may fail for this stream
                int hwe = Hw == null ? 0 : Ffmpeg.HwErrorLine(ev.Data);
                if (hwe == 2 || (hwe == 1 && surfaceWarning))
                {
                    hwErrors++;
                    // decoding errors after NVDEC capped its surfaces: stop and restart in software
                    if (surfaceWarning && hwErrors >= 2 || hwErrors >= 20) { try { proc.Kill(); } catch { } }
                }
                if (ev.Data.StartsWith(" ") || ev.Data.StartsWith("Input #") || ev.Data.StartsWith("Output #") || ev.Data.StartsWith("Stream mapping")) return;   // stream info chatter
                lock (errLines) { errLines.Enqueue(Ffmpeg.Redact(ev.Data)); while (errLines.Count > 5) errLines.Dequeue(); }
            };
            proc.BeginErrorReadLine();
            State = "opening";
            // frames are raw: their size comes from ffmpeg's description of its output (the scaler keeps the aspect)
            for (int i = 0; i < 60 && running && !proc.HasExited && !sizeKnown.IsSet; i++) sizeKnown.Wait(500);
            if (!sizeKnown.IsSet) { if (running && !proc.HasExited) runError = "no video from the source within 30 s"; try { proc.Kill(); } catch { } try { proc.WaitForExit(2000); } catch { } return; }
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
                Frames++; framesThisRun++; windowFrames++; LastFrameUtc = now;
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
