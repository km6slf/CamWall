// CamWall - video for "Live" cameras: ffmpeg turns the camera's stream (RTSP or MJPEG) into AV1 / H.265 / H.264
// fragmented MP4. Each encode is shared by every viewer that wants the same camera, tier and codec: one encode per
// (camera, codec, tier), never one per viewer. Each browser says which codecs its hardware decodes; the feed picks
// the most compact one this computer encodes in hardware without too much delay.
//
//  * Encoder probe (2.2): at startup every candidate encoder is tried with a short test encode; its speed (frames
//    per second at 1080p) and added latency (frame in -> fragment out) are measured and cached in
//    data/video-probe.json, and shown in Settings > Network > Video encoding. Software AV1/H.265 are used only if
//    they keep up with 1080p30; libx264 (ultrafast, zerolatency) is the last resort.
//    A result where nothing worked is never cached. If ffmpeg itself can't start (a fresh install whose libraries
//    aren't set up yet, for example), the status says why and the check runs again after 2, 5 and 15 minutes, then
//    every 15 minutes, until video works.
//  * Latency guard: if the best AV1 encoder adds more than "av1ExtraLatencyLimitMs" (default 500) over the best
//    H.264 encoder on this computer, Auto skips AV1 and uses the next codec.
//  * Tiers: LAN viewers get the source resolution (AV1 about 1.8 Mbit/s at 1080p25); viewers on AREDN mesh
//    addresses ("meshViewerRanges", default 10.0.0.0/8, unless they are on one of this computer's LANs) and
//    viewers who ticked "Save bandwidth" get 640x360 at 300-600 kbit/s. "Full quality" in the full-screen view
//    asks for the LAN tier anyway.
//  * Low latency everywhere: no B-frames, a keyframe every second (= one fMP4 fragment per second), NVENC p4 + ll,
//    QSV low_power + async_depth 1, SVT-AV1 preset 10 low-delay, x264 ultrafast + zerolatency.
//  * NVR relays: for a camera the paired NVR records, a view takes the NVR's relay (GET <nvr>/api/svc/relays) only
//    when the relayed stream is the one the view wants (same role, or same size): the wall's Sub when the NVR
//    records Sub, for example. Full screen wanting Main while the NVR records Sub reads the camera's own Main (or
//    CamWall's own relay of it, when an add-on already reads it). "Live video through the NVR" (the admin's choice,
//    for a camera across a radio link) takes every view from the NVR's relay, whatever stream it has. An
//    already-encoded variant the browser decodes is passed through untouched; otherwise the relay is transcoded.
//  * Main stream limits: some hubs and NVRs (Reolink: "503 Exceed the number of main streams") refuse another main
//    stream. Then full screen falls back to the sub stream for 10 minutes, and says so in the log and the view.
//    Others (the Reolink Home Hub) accept every main stream and then stall all of them, other programs' too. So
//    CamWall opens at most "Main streams CamWall may open at once" main streams per device (cameras sharing an
//    ONVIF address, i.e. the channels of one hub or NVR): default 1 for a multi-channel device, no limit for a
//    single camera. Views past the limit take the sub stream (NVR relay or camera) and say so. A main stream that
//    stalls (no data for 15 s) on a multi-channel device counts as a refusal: the sub stream for 10 minutes.
//  * Hardware sessions are spread over the encoder families present (NVIDIA, Intel, AMD...), each up to
//    "maxHardwareEncodes" (default 8, the consumer NVIDIA limit).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

namespace CamWall
{
    public class VideoSession
    {
        public string Key, CamId, Codec, Encoder, CodecString, Quality, Source;
        public string HwDecode = "";          // hardware decoder this session uses ("" = software decoding)
        public string SrcRole;                // the source stream's role (Main / Sub)
        public bool FromCamera;               // reads the camera's own RTSP (not a relay)
        public string Device;                 // the camera's device (MainDeviceKey): main stream reads are counted per device
        public DateTime LastData = DateTime.UtcNow;   // when the last fragment came
        public volatile bool Stalled;         // stopped by the janitor: no data for StallSec
        public Process Proc;
        public byte[] Init;
        public readonly List<byte[]> Frags = new List<byte[]>();
        public readonly List<long> FragUtc0 = new List<long>();   // per fragment: UTC (ms) of media time 0, or long.MinValue
        public long FragBase;                 // sequence number of Frags[0]
        public readonly StreamClock Clock = new StreamClock();   // when the source's packets arrived (overlay timing)
        public int Subscribers;
        public DateTime IdleSince = DateTime.MinValue, Started = DateTime.UtcNow;
        public volatile bool Dead;
        public volatile bool KeepLog;         // the ffmpeg log line being read (and its continuations) is an error
        public string Error;
        public long Bytes;
        public readonly Queue<string> ErrLines = new Queue<string>();
        public long NextSeq { get { return FragBase + Frags.Count; } }
    }

    // What the startup probe found out about one encoder.
    public class EncoderProbe
    {
        public string Encoder, Codec, Error = "";
        public bool Works, Usable, Simple;     // Simple: works only without the low-latency extras
        public double Fps1080 = -1, LatencyMs = -1;
        public string HwDecode = "", DecodeTests = "";   // hardware decoder that works with this encoder ("" = software), what was tried

        public Dictionary<string, object> ToDict()
        {
            return new Dictionary<string, object> {
                { "encoder", Encoder }, { "codec", Codec }, { "works", Works }, { "usable", Usable }, { "simple", Simple },
                { "fps1080", Math.Round(Fps1080, 1) }, { "latencyMs", Math.Round(LatencyMs) }, { "error", Error },
                { "hwDecode", HwDecode }, { "decodeTests", DecodeTests } };
        }

        public static EncoderProbe FromDict(Dictionary<string, object> d)
        {
            Func<string, object> g = k => { object v; return d.TryGetValue(k, out v) ? v : null; };
            Func<string, double> n = k => { try { return Convert.ToDouble(g(k) ?? -1, CultureInfo.InvariantCulture); } catch { return -1; } };
            return new EncoderProbe { Encoder = Convert.ToString(g("encoder")), Codec = Convert.ToString(g("codec")), Error = Convert.ToString(g("error") ?? ""),
                                      Works = g("works") is bool && (bool)g("works"), Usable = g("usable") is bool && (bool)g("usable"),
                                      Simple = g("simple") is bool && (bool)g("simple"), Fps1080 = n("fps1080"), LatencyMs = n("latencyMs"),
                                      HwDecode = Convert.ToString(g("hwDecode") ?? ""), DecodeTests = Convert.ToString(g("decodeTests") ?? "") };
        }
    }

    public static partial class Server
    {
        static string FfmpegPath;
        static string VideoStatus = "checking for ffmpeg...";
        // codec -> usable encoders, best first (hardware before software)
        static readonly Dictionary<string, List<string>> Encoders = new Dictionary<string, List<string>>();
        static readonly Dictionary<string, EncoderProbe> Probes = new Dictionary<string, EncoderProbe>();
        static readonly Dictionary<string, VideoSession> Sessions = new Dictionary<string, VideoSession>();
        static readonly Dictionary<string, DateTime> SessionRetry = new Dictionary<string, DateTime>();
        static readonly HashSet<string> SoftDecodeKeys = new HashSet<string>();   // sessions whose hardware decoding gave no picture
        static readonly object VideoLock = new object();
        static readonly string[] CodecOrder = { "av1", "hevc", "h264" };
        static string LiveCodec = "auto";            // settings: auto, av1, hevc, h264, original
        static int Av1ExtraLatencyLimitMs = 500;
        static bool Av1Allowed = true;
        static string Av1Note = "";
        static volatile bool VideoProbing;
        static List<string> MeshViewerRanges = new List<string> { "10.0.0.0/8" };
        const string ProbeVersion = "4";   // 4: hardware decoding test, delay measured without ffmpeg's read-ahead burst
        static string FfmpegStartError = "";             // why ffmpeg couldn't run, while it can't
        static DateTime VideoRetryAt = DateTime.MinValue; // next automatic check while video is unavailable
        static int VideoRetryStep;
        static readonly int[] VideoRetryMinutes = { 2, 5, 15 };

        // Hardware encoders first, per operating system; software last (CPU-heavy, limited to MaxSwSessions).
        static Dictionary<string, string[]> EncoderCandidates
        {
            get
            {
                if (OperatingSystem.IsMacOS())
                    return new Dictionary<string, string[]> {
                        { "av1",  new[] { "libsvtav1" } },                       // Apple hardware decodes AV1 (M3 and later) but doesn't encode it
                        { "hevc", new[] { "hevc_videotoolbox", "libx265" } },
                        { "h264", new[] { "h264_videotoolbox", "libx264" } } };
                if (OperatingSystem.IsLinux())
                    return new Dictionary<string, string[]> {
                        { "av1",  new[] { "av1_nvenc", "av1_qsv", "av1_vaapi", "libsvtav1" } },
                        { "hevc", new[] { "hevc_nvenc", "hevc_qsv", "hevc_vaapi", "libx265" } },
                        { "h264", new[] { "h264_nvenc", "h264_qsv", "h264_vaapi", "libx264" } } };
                return new Dictionary<string, string[]> {
                    { "av1",  new[] { "av1_nvenc", "av1_qsv", "av1_amf", "libsvtav1" } },
                    { "hevc", new[] { "hevc_nvenc", "hevc_qsv", "hevc_amf", "libx265" } },
                    { "h264", new[] { "h264_nvenc", "h264_qsv", "h264_amf", "libx264" } } };
            }
        }
        // Simultaneous encodes per encoder family (consumer NVIDIA cards allow 8; software encoders are CPU-heavy).
        static int MaxHwSessions = 8, MaxSwSessions = 2;
        static string VaapiDevice = "/dev/dri/renderD128";

        static string NormLiveCodec(string s)
        {
            s = (s ?? "").Trim().ToLowerInvariant();
            return s == "av1" || s == "hevc" || s == "h264" || s == "original" ? s : "auto";
        }

        static string Family(string enc)
        {
            if (enc == "copy") return "copy";
            if (enc.EndsWith("_nvenc")) return "nvenc";
            if (enc.EndsWith("_qsv")) return "qsv";
            if (enc.EndsWith("_amf")) return "amf";
            if (enc.EndsWith("_vaapi")) return "vaapi";
            if (enc.EndsWith("_videotoolbox")) return "videotoolbox";
            return "software";
        }

        static string FamilyName(string enc)
        {
            switch (Family(enc))
            {
                case "nvenc": return "NVIDIA"; case "qsv": return "Intel"; case "amf": return "AMD";
                case "vaapi": return "VA-API (Intel/AMD)"; case "videotoolbox": return "Apple"; case "copy": return "passthrough";
                default: return "software";
            }
        }

        // Options that must come before -i: the encoder's device (VA-API) and, with hw, a hardware decoder.
        static string EncoderInputArgs(string enc, string hw = "")
        {
            // VA-API: one named device for the decoder and the filters (hwupload), like -vaapi_device
            string dev = Family(enc) == "vaapi" ? "-init_hw_device vaapi=va:" + VaapiDevice + " -filter_hw_device va " : "";
            if (string.IsNullOrEmpty(hw)) return dev;
            // VA-API decoding into a VA-API encoder: frames stay on the GPU; other decoders hand frames back to memory
            if (Family(enc) == "vaapi" && hw == "vaapi") return dev + "-hwaccel vaapi -hwaccel_device va -hwaccel_output_format vaapi ";
            return dev + "-hwaccel " + hw + " ";
        }

        // The one filter chain of a live encode: frame rate, then scaling to at most maxW wide (0: no scaling), then
        // what the encoder needs. VA-API: "format=nv12|vaapi,hwupload" uploads software frames and passes frames the
        // VA-API decoder left on the GPU (also when ffmpeg fell back to software decoding), and scales there.
        static string EncoderFilter(string enc, int maxW, int fps)
        {
            string rate = fps > 0 ? "fps=" + fps : "";
            if (Family(enc) == "vaapi")
                return (rate.Length > 0 ? rate + "," : "") + "format=nv12|vaapi,hwupload" + (maxW > 0 ? ",scale_vaapi=w='min(" + maxW + ",iw)':h=-2:format=nv12" : "");
            string sc = maxW > 0 ? "scale='min(" + maxW + ",iw)':-2" : "";
            return sc + (sc.Length > 0 && rate.Length > 0 ? "," : "") + rate;
        }

        static string HwDecodeFor(string enc) { lock (VideoLock) { EncoderProbe p; return Probes.TryGetValue(enc, out p) ? p.HwDecode ?? "" : ""; } }

        // hardware decoders worth trying with an encoder family, best first (the NVR tries the same ones)
        static string[] DecoderCandidates(string enc)
        {
            string fam = Family(enc);
            if (OperatingSystem.IsWindows())
                return fam == "nvenc" ? new[] { "cuda", "d3d11va" } : fam == "qsv" ? new[] { "qsv", "d3d11va" } : fam == "amf" ? new[] { "d3d11va", "dxva2" } : new string[0];
            if (OperatingSystem.IsLinux())
                return fam == "nvenc" ? new[] { "cuda" } : fam == "qsv" ? new[] { "qsv", "vaapi" } : fam == "vaapi" ? new[] { "vaapi" } : new string[0];
            if (OperatingSystem.IsMacOS()) return fam == "videotoolbox" ? new[] { "videotoolbox" } : new string[0];
            return new string[0];
        }

        static bool SimpleArgs(string enc) { lock (VideoLock) { EncoderProbe p; return Probes.TryGetValue(enc, out p) && p.Simple; } }

        static string EncoderArgs(string enc, int kbps) { return EncoderArgs(enc, kbps, SimpleArgs(enc)); }

        // Low-latency settings per encoder. "simple" leaves out the extras an older ffmpeg or driver may refuse.
        static string EncoderArgs(string enc, int kbps, bool simple)
        {
            string br = kbps + "k", max = (int)(kbps * 1.5) + "k", buf = kbps * 2 + "k";
            switch (Family(enc))
            {
                case "nvenc": return "-c:v " + enc + " -preset p4 -tune ll " + (simple ? "" : "-zerolatency 1 ") + "-rc vbr -b:v " + br + " -maxrate " + max + " -bufsize " + buf + " -pix_fmt yuv420p ";
                case "qsv": return "-c:v " + enc + " -preset veryfast " + (simple ? "" : "-low_power 1 -async_depth 1 ") + "-b:v " + br + " -maxrate " + max + " -bufsize " + buf + " -pix_fmt nv12 ";
                case "amf": return "-c:v " + enc + " -quality speed " + (simple ? "" : "-usage lowlatency ") + "-rc vbr_peak -b:v " + br + " -maxrate " + max + " -pix_fmt nv12 ";
                case "vaapi": return "-c:v " + enc + " -rc_mode VBR -b:v " + br + " -maxrate " + max + " ";
                case "videotoolbox": return "-c:v " + enc + " -realtime 1 " + (simple ? "" : "-prio_speed 1 ") + "-b:v " + br + " -maxrate " + max + " -pix_fmt nv12 ";
                default:
                    if (enc == "libsvtav1") return "-c:v libsvtav1 -preset 10 " + (simple ? "" : "-svtav1-params pred-struct=1:rc=2 ") + "-b:v " + br + " -pix_fmt yuv420p ";
                    return "-c:v " + enc + " -preset ultrafast -tune zerolatency -b:v " + br + " -maxrate " + max + " -bufsize " + buf + " -pix_fmt yuv420p ";
            }
        }

        static void StopAllVideo()
        {
            List<VideoSession> all;
            lock (VideoLock) { all = new List<VideoSession>(Sessions.Values); Sessions.Clear(); }
            foreach (var s in all) { s.Dead = true; try { if (!s.Proc.HasExited) s.Proc.Kill(); } catch { } }
        }

        // ------------------------------------------------------------ startup: find ffmpeg and probe the encoders
        static void InitVideo()
        {
            if (!B(Cfg, "video", true)) { VideoStatus = "off (\"video\": false in config.json)"; return; }
            MaxHwSessions = Math.Max(1, I(Cfg, "maxHardwareEncodes", 8));
            MaxSwSessions = Math.Max(0, I(Cfg, "maxSoftwareEncodes", 2));
            VaapiDevice = S(Cfg, "vaapiDevice", VaapiDevice);
            Av1ExtraLatencyLimitMs = Math.Max(0, I(Cfg, "av1ExtraLatencyLimitMs", 500));
            MeshViewerRanges = L(Cfg, "meshViewerRanges", MeshViewerRanges.ToArray());
            StartThread(VideoSetup, "video-init");
            StartThread(VideoJanitor, "video-janitor");
        }

        // Find ffmpeg, check that it runs, then use the cached encoder results or test the encoders. While video is
        // unavailable this runs again later (VideoJanitor).
        static void VideoSetup() { VideoSetup(false); }
        static void VideoSetup(bool retest)
        {
            try
            {
                FfmpegPath = FindFfmpeg();
                if (FfmpegPath == null)
                {
                    VideoStatus = "ffmpeg not found - live cameras use MJPEG/JPEG pictures. Install ffmpeg or set \"ffmpeg\" in config.json.";
                    if (VideoRetryStep == 0) Log("video: " + VideoStatus);
                    ScheduleVideoRetry(); return;
                }
                string err;
                if (!FfmpegRuns(out err)) { FfmpegCantStart(err); return; }
                FfmpegStartError = "";
                if (!retest && LoadProbeCache()) { ApplyProbes(); Log("video: ffmpeg at " + FfmpegPath + " - " + VideoStatus + " (encoder test results from data/video-probe.json)"); }
                else RunProbe();
                if (VideoReady()) { VideoRetryStep = 0; VideoRetryAt = DateTime.MinValue; }
                else if (FfmpegStartError.Length == 0) ScheduleVideoRetry();
            }
            catch (Exception e) { VideoStatus = "error: " + e.Message; Log("video setup failed: " + e.Message); ScheduleVideoRetry(); }
        }

        // "ffmpeg -version": false, with the first line of what it printed, when ffmpeg can't start at all.
        static bool FfmpegRuns(out string error)
        {
            error = null;
            try
            {
                var p = StartFfmpeg("-hide_banner -version", true);
                var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } error = "ffmpeg -version didn't finish in 15 s"; return false; }
                if (p.ExitCode == 0 && (o.Result ?? "").Contains("ffmpeg version")) return true;
                error = FirstLine(e.Result) ?? FirstLine(o.Result) ?? "exit code " + p.ExitCode;
                return false;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        static string FirstLine(string text)
        {
            foreach (var l in (text ?? "").Replace("\r", "").Split('\n'))
                if (l.Trim().Length > 0) { string t = l.Trim(); return t.Length > 200 ? t.Substring(0, 200) : t; }
            return null;
        }

        static void FfmpegCantStart(string err)
        {
            FfmpegStartError = err ?? "unknown error";
            lock (VideoLock) { Probes.Clear(); }
            ApplyProbes();
            VideoStatus = "ffmpeg can't start: " + FfmpegStartError;
            Log("video: ffmpeg at " + FfmpegPath + " can't start: " + FfmpegStartError + " (nothing cached; checking again later)");
            ScheduleVideoRetry();
        }

        static void ScheduleVideoRetry()
        {
            int min = VideoRetryMinutes[Math.Min(VideoRetryStep, VideoRetryMinutes.Length - 1)];
            VideoRetryStep++;
            VideoRetryAt = DateTime.UtcNow.AddMinutes(min);
            if (VideoRetryStep <= VideoRetryMinutes.Length) Log("video: checking ffmpeg again in " + min + " min" + (VideoRetryStep == VideoRetryMinutes.Length ? ", then every " + min + " min" : ""));
        }

        static string CodecLabel(string codec) { return codec == "av1" ? "AV1" : codec == "hevc" ? "H.265" : codec == "h264" ? "H.264" : codec; }

        static string ProbeFile { get { return Path.Combine(DataDir, "video-probe.json"); } }

        static string FfmpegSignature()
        {
            try { var fi = new FileInfo(FfmpegPath); return FfmpegPath + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks + "|" + ProbeVersion; }
            catch { return FfmpegPath; }
        }

        static bool LoadProbeCache()
        {
            try
            {
                if (!File.Exists(ProbeFile)) return false;
                var d = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(ProbeFile));
                if (S(d, "signature", "") != FfmpegSignature()) return false;
                var list = new List<EncoderProbe>();
                foreach (var o in Items(d, "probes")) list.Add(EncoderProbe.FromDict(o));
                // a result where nothing worked isn't trusted (older versions cached one when ffmpeg couldn't start)
                if (!list.Exists(x => x.Works)) return false;
                lock (VideoLock) { Probes.Clear(); foreach (var p in list) Probes[p.Encoder] = p; }
                return Probes.Count > 0;
            }
            catch { return false; }
        }

        // Tries every candidate encoder; run at startup when ffmpeg is new or changed, and from Settings.
        static void RunProbe()
        {
            if (VideoProbing) return;
            VideoProbing = true;
            try
            {
                VideoStatus = "testing encoders (speed and delay)...";
                Log("video: ffmpeg at " + FfmpegPath + " - testing encoders");
                var found = new Dictionary<string, EncoderProbe>();
                ProbeSample = MakeProbeSample();
                try
                {
                    foreach (var codec in CodecOrder)
                        foreach (var enc in EncoderCandidates[codec])
                        {
                            var p = ProbeEncoder(enc, codec);
                            found[enc] = p;
                            if (p.Works) Log("video: " + enc + " (" + FamilyName(enc) + "): " + (p.Fps1080 > 0 ? Math.Round(p.Fps1080) + " fps at 1080p" : "speed unknown") +
                                             ", adds " + (p.LatencyMs >= 0 ? Math.Round(p.LatencyMs) + " ms" : "? ms") + (p.Usable ? "" : " - not used: " + p.Error) +
                                             (p.Simple ? " (without low-latency extras)" : "") +
                                             (Family(enc) == "software" ? "" : p.HwDecode.Length > 0 ? ", decoding: " + p.HwDecode : ", decoding: software" + (p.DecodeTests.Length > 0 ? " (" + p.DecodeTests + ")" : "")));
                            else Log("video: " + enc + " (" + FamilyName(enc) + "): not available: " + p.Error);
                        }
                }
                finally
                {
                    if (ProbeSample != null) try { File.Delete(ProbeSample); } catch { }
                    ProbeSample = null;
                }
                // every encoder failing with one and the same error: ffmpeg itself can't run (a missing library)
                var errs = new HashSet<string>();
                bool any = false;
                foreach (var p in found.Values) { if (p.Works) any = true; else errs.Add(p.Error ?? ""); }
                if (!any && errs.Count == 1 && found.Count > 1) { string fe; FfmpegCantStart(FfmpegRuns(out fe) ? new List<string>(errs)[0] : fe); return; }
                lock (VideoLock) { Probes.Clear(); foreach (var kv in found) Probes[kv.Key] = kv.Value; }
                if (any) try
                {
                    var list = new List<object>();
                    foreach (var p in found.Values) list.Add(p.ToDict());
                    WriteAtomic(ProbeFile, Json.Serialize(new Dictionary<string, object> { { "signature", FfmpegSignature() }, { "probedUtc", DateTime.UtcNow.ToString("o") }, { "probes", list } }));
                }
                catch (Exception e) { Log("video: could not save the encoder test results: " + e.Message); }
                ApplyProbes();
                Log("video: " + VideoStatus + (Av1Note.Length > 0 ? "; " + Av1Note : ""));
            }
            finally { VideoProbing = false; }
        }

        static void ApplyProbes()
        {
            var found = new List<string>();
            double bestAv1 = -1, bestH264 = -1;
            lock (VideoLock)
            {
                foreach (var codec in CodecOrder)
                {
                    var ok = new List<string>();
                    foreach (var enc in EncoderCandidates[codec])
                    {
                        EncoderProbe p;
                        if (!Probes.TryGetValue(enc, out p) || !p.Usable) continue;
                        ok.Add(enc);
                        if (p.LatencyMs >= 0)
                        {
                            if (codec == "av1" && (bestAv1 < 0 || p.LatencyMs < bestAv1)) bestAv1 = p.LatencyMs;
                            if (codec == "h264" && (bestH264 < 0 || p.LatencyMs < bestH264)) bestH264 = p.LatencyMs;
                        }
                    }
                    Encoders[codec] = ok;
                    if (ok.Count > 0) found.Add(CodecLabel(codec) + ": " + string.Join(", ", ok));
                }
            }
            Av1Allowed = !(bestAv1 >= 0 && bestH264 >= 0 && bestAv1 - bestH264 > Av1ExtraLatencyLimitMs);
            Av1Note = bestAv1 >= 0 && bestH264 >= 0 ? "AV1 adds " + Math.Round(bestAv1 - bestH264) + " ms over H.264 on this computer (limit " + Av1ExtraLatencyLimitMs + " ms)" +
                      (Av1Allowed ? "" : ": Auto uses H.265 or H.264 instead") : "";
            VideoStatus = found.Count == 0 ? "ffmpeg found, but no encoder worked" : "ready (" + string.Join("; ", found) + ")";
        }

        // config "ffmpeg" > next to CamWall (installers may bundle it) > the installers' shared copy > PATH > common
        // install folders, only one this account can open and start (CamWall.Core's FfmpegLocator, shared with the
        // add-ons; winget folders included, since a service doesn't see the user's PATH). Every ffmpeg goes through
        // ChildProcesses, so none outlives CamWall.
        static string FindFfmpeg() { return FfmpegLocator.Find(AppDir, S(Cfg, "ffmpeg", ""), m => Log("video: " + m)); }

        static Process StartFfmpeg(string args, bool readStdout)
        {
            var p = ChildProcesses.Start(new ProcessStartInfo {
                FileName = FfmpegPath, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
                Arguments = args });
            if (!readStdout) p.StandardOutput.ReadToEndAsync();
            return p;
        }

        static string ProbeVf(string enc) { string f = EncoderFilter(enc, 0, 0); return f.Length > 0 ? "-vf \"" + f + "\" " : ""; }

        static bool TestEncoder(string enc, bool simple, out string error)
        {
            error = null;
            if (Family(enc) == "vaapi" && !File.Exists(VaapiDevice)) { error = "no " + VaapiDevice; return false; }
            try
            {
                var p = StartFfmpeg("-hide_banner -loglevel error -nostdin " + EncoderInputArgs(enc) + "-f lavfi -i color=c=gray:s=640x360:r=15 -frames:v 5 " +
                                    ProbeVf(enc) + EncoderArgs(enc, 500, simple) + "-g 15 -bf 0 -f null -", false);
                var err = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(20000)) { try { p.Kill(); } catch { } error = "timed out"; return false; }
                if (p.ExitCode == 0) return true;
                error = FfmpegError(err.Result, enc);
                if (error.Length > 160) error = error.Substring(0, 160);
                if (error.Length == 0) error = "exit code " + p.ExitCode;
                return false;
            }
            catch (Exception e) { error = e.Message; return false; }
        }

        static EncoderProbe ProbeEncoder(string enc, string codec)
        {
            var r = new EncoderProbe { Encoder = enc, Codec = codec };
            string err;
            if (!TestEncoder(enc, false, out err))
            {
                string err2;
                if (Family(enc) != "vaapi" && TestEncoder(enc, true, out err2)) r.Simple = true;
                else { r.Error = err ?? "not available"; return r; }
            }
            r.Works = true;
            r.Fps1080 = MeasureSpeed(enc, r.Simple);
            r.LatencyMs = MeasureLatency(enc, r.Simple);
            ProbeDecoders(r);
            bool soft = Family(enc) == "software";
            if (!soft || enc == "libx264") r.Usable = true;
            else if (r.Fps1080 >= 30) r.Usable = true;
            else r.Error = "too slow on this CPU (" + Math.Round(Math.Max(0, r.Fps1080)) + " fps at 1080p, needs 30)";
            return r;
        }

        // The line that says why ffmpeg failed: the first one naming the encoder ("[av1_vaapi] Driver does not support
        // QVBR...") or an error, rather than the last, which is usually only the consequence.
        static string FfmpegError(string text, string enc)
        {
            var lines = new List<string>();
            foreach (var l in (text ?? "").Replace("\r", "").Split('\n')) if (l.Trim().Length > 0) lines.Add(l.Trim());
            string hit = null;
            if (!string.IsNullOrEmpty(enc)) hit = lines.Find(x => x.Contains("[" + enc));
            if (hit == null) hit = lines.Find(x => x.IndexOf("not support", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                   x.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                   x.IndexOf("failed", StringComparison.OrdinalIgnoreCase) >= 0 || x.IndexOf("cannot", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                   x.IndexOf("not found", StringComparison.OrdinalIgnoreCase) >= 0 || x.IndexOf("unable", StringComparison.OrdinalIgnoreCase) >= 0 || x.Contains("[AVHWDeviceContext"));
            if (hit == null) hit = lines.Count > 0 ? lines[lines.Count - 1] : "";
            return hit;
        }

        static string ProbeSample;   // a short camera-like H.264 clip for the decoder test, while the probe runs

        static string MakeProbeSample()
        {
            try
            {
                string f = Path.Combine(Path.GetTempPath(), "camwall-probe-" + Environment.ProcessId + ".mp4");
                var p = StartFfmpeg("-hide_banner -loglevel error -nostdin -f lavfi -i testsrc2=s=1280x720:r=25 -frames:v 50 -an -c:v libx264 -preset ultrafast " +
                                    "-pix_fmt yuv420p -g 25 -y \"" + f + "\"", false);
                p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(30000)) { try { p.Kill(); } catch { } return null; }
                return p.ExitCode == 0 && File.Exists(f) && new FileInfo(f).Length > 1000 ? f : null;
            }
            catch { return null; }
        }

        // Hardware decoding for a hardware encoder: each decoder that suits it decodes the sample into the real live
        // filter chain and encoder; the first that works is used for live video (none: software decoding).
        static void ProbeDecoders(EncoderProbe r)
        {
            if (ProbeSample == null || Family(r.Encoder) == "software") return;
            var tests = new List<string>();
            foreach (var hw in DecoderCandidates(r.Encoder))
            {
                string err;
                try
                {
                    var p = StartFfmpeg("-hide_banner -loglevel error -nostdin " + EncoderInputArgs(r.Encoder, hw) + "-i \"" + ProbeSample + "\" -an " +
                                        "-vf \"" + EncoderFilter(r.Encoder, 640, 15) + "\" " + EncoderArgs(r.Encoder, 500, r.Simple) + "-g 15 -bf 0 -f null -", false);
                    var e = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(30000)) { try { p.Kill(); } catch { } err = "timed out"; }
                    else err = p.ExitCode == 0 ? null : FfmpegError(e.Result, r.Encoder);
                }
                catch (Exception ex) { err = ex.Message; }
                if (err != null && err.Length > 120) err = err.Substring(0, 120);
                tests.Add(hw + (err == null ? " ok" : " failed (" + err + ")"));
                if (err == null) { r.HwDecode = hw; break; }
            }
            r.DecodeTests = string.Join(", ", tests);
        }

        // Frames per second at 1080p, as fast as the encoder goes.
        static double MeasureSpeed(string enc, bool simple)
        {
            try
            {
                const int frames = 150;
                var sw = Stopwatch.StartNew();
                var p = StartFfmpeg("-hide_banner -loglevel error -nostdin " + EncoderInputArgs(enc) + "-f lavfi -i testsrc2=s=1920x1080:r=30 -frames:v " + frames + " " +
                                    ProbeVf(enc) + EncoderArgs(enc, 3000, simple) + "-g 30 -bf 0 -f null -", false);
                p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(60000)) { try { p.Kill(); } catch { } return 0; }
                if (p.ExitCode != 0) return -1;
                return frames / Math.Max(0.05, sw.Elapsed.TotalSeconds);
            }
            catch { return -1; }
        }

        // Added delay: a real-time 720p25 source with a keyframe every second, written as fragmented MP4 like a live
        // session. The muxer writes fragment i (moof) when the next keyframe, frame 25*(i+1), comes out of the encoder:
        // (i+1) seconds after the start plus the encoder's delay; the smallest excess over three fragments is the delay
        // (plus ffmpeg's own start-up, a few tens of ms and the same for every encoder, so encoders compare fairly).
        // ffmpeg 7+ reads the first 0.5 s at once ("-re" initial burst), which made every fragment come 0.5 s early:
        // the delay was always negative, shown as 0 ms. "-readrate_initial_burst 0" means "the default" (0.5 s), so a
        // tiny burst is asked for instead; older ffmpeg (no such option, and no burst) runs without it.
        // Opening the encoder is not per-frame delay: a first NVENC session under a service account took over 4 s,
        // and QSV takes about 1 s. While it opens, ffmpeg 7.1+ stops reading and afterwards catches up at only 5%
        // over real time, so the input itself lagged (QSV measured 650-770 ms, falling 50 ms a second, against
        // about 60 ms with the input caught up): "-readrate_catchup" lets it catch up at once. And only fragments
        // that close at least a second after the header (written once the encoder is open) count, when the header
        // comes late; a result over the AV1 limit is measured once more and the lower one kept.
        // The raw values go to the log.
        static double MeasureLatency(string enc, bool simple)
        {
            double r = MeasureLatencyOnce(enc, simple);
            if (r > Av1ExtraLatencyLimitMs) { double r2 = MeasureLatencyOnce(enc, simple); if (r2 >= 0 && r2 < r) r = r2; }
            return r;
        }

        static double MeasureLatencyOnce(string enc, bool simple)
        {
            // ffmpeg 7.1+, 7.0 (no catch-up option), older (neither option): an unknown option fails at once
            double r = MeasureLatency(enc, simple, "-readrate_initial_burst 0.001 -readrate_catchup 1000 ");
            if (r < 0) r = MeasureLatency(enc, simple, "-readrate_initial_burst 0.001 ");
            return r >= 0 ? r : MeasureLatency(enc, simple, "");
        }

        static double MeasureLatency(string enc, bool simple, string extra)
        {
            var raw = new List<string>();
            Process p = null;
            try
            {
                var sw = Stopwatch.StartNew();
                p = StartFfmpeg("-hide_banner -loglevel error -nostdin " + EncoderInputArgs(enc) + "-re " + extra + "-f lavfi -i testsrc2=s=1280x720:r=25 -t 12 " +
                                ProbeVf(enc) + EncoderArgs(enc, 1500, simple) + "-g 25 -bf 0 -f mp4 -movflags frag_keyframe+empty_moov+default_base_moof pipe:1", true);
                p.StandardError.ReadToEndAsync();
                var st = p.StandardOutput.BaseStream;
                var hdr = new byte[8];
                var skip = new byte[65536];
                int frag = 0, counted = 0;
                double best = double.MaxValue, early = double.MaxValue, header = -1;
                var until = DateTime.UtcNow.AddSeconds(35);
                while (DateTime.UtcNow < until && counted < 3)
                {
                    if (!ReadExact(st, hdr, 0, 8)) break;
                    long size = ((long)hdr[0] << 24) | ((long)hdr[1] << 16) | ((long)hdr[2] << 8) | hdr[3];
                    string type = Encoding.ASCII.GetString(hdr, 4, 4);
                    if (size < 8) break;
                    double t = sw.Elapsed.TotalMilliseconds;
                    if (type == "moov" && header < 0) header = t;
                    if (type == "moof")
                    {
                        double due = (frag + 1) * 1000.0;   // when the next fragment's keyframe was read
                        raw.Add(Math.Round(t - due).ToString(CultureInfo.InvariantCulture));
                        if (frag >= 1 && frag <= 3) early = Math.Min(early, t - due);
                        // counts once the encoder was open before the frame came (a late header: a second later)
                        if (frag >= 1 && (header < 1000 || due >= header + 1000)) { best = Math.Min(best, t - due); counted++; }
                        frag++;
                    }
                    long left = size - 8;
                    while (left > 0) { int n = st.Read(skip, 0, (int)Math.Min(skip.Length, left)); if (n <= 0) { left = -1; break; } left -= n; }
                    if (left < 0) break;
                }
                if (best == double.MaxValue) best = early;
                if (best == double.MaxValue) return -1;
                // the raw values (ms after each fragment was due; header = when the encoder was open) go to the log;
                // a clearly negative one means the input was still read ahead, and the result is not trusted
                Log("video: " + enc + " delay test" + (extra.Length > 0 ? "" : " (no -readrate_initial_burst)") + ": header " + Math.Round(header) +
                    " ms, fragments " + string.Join(" ", raw) + " ms -> " + Math.Round(best) + " ms");
                if (best < -100) return -1;
                return Math.Max(0, best);
            }
            catch { return -1; }
            finally { if (p != null) try { if (!p.HasExited) p.Kill(); } catch { } }
        }

        static bool VideoReady() { lock (VideoLock) { if (FfmpegPath == null) return false; foreach (var l in Encoders.Values) if (l.Count > 0) return true; return false; } }

        // Viewers on AREDN mesh addresses get the small tier, unless they are on one of this computer's own LANs.
        static bool IsMeshViewer(IPAddress ip)
        {
            if (ip == null) return false;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip) || Net.OnLocalLan(ip)) return false;
            foreach (var r in MeshViewerRanges) if (InCidr(ip, r)) return true;
            return false;
        }

        // ------------------------------------------------------------ sessions
        // Where a camera's video comes from: the chosen stream's RTSP (preferred: compact H.264/H.265) or MJPEG.
        static StreamInfo VideoSourceStream(Camera c, bool full)
        {
            lock (c.Lock)
            {
                var s = StreamByKey(c, full ? c.FocusStream : c.WallStream);
                // The camera's own H.264/H.265 is far smaller than JPEG frames: use it when it has the same picture size.
                if (s != null && !(s.Rtsp != null && (s.Encoding == "H.264" || s.Encoding == "H.265")))
                    foreach (var x in c.Streams)
                        if (x.Rtsp != null && (x.Encoding == "H.264" || x.Encoding == "H.265") && x.Width == s.Width && x.Height == s.Height) { s = x; break; }
                if (s != null && (s.Rtsp != null || s.Mjpeg != null)) return s;
                // chosen stream has no video address: closest stream that does (smallest for the wall, largest full screen)
                StreamInfo best = null;
                foreach (var x in c.Streams)
                {
                    if (x.Rtsp == null && x.Mjpeg == null) continue;
                    if (best == null || (full ? x.Pixels > best.Pixels : x.Pixels < best.Pixels)) best = x;
                }
                return best;
            }
        }

        static string NormCodec(string s)
        {
            s = (s ?? "").Trim().ToLowerInvariant().Replace(".", "");
            if (s == "h264" || s == "avc" || s == "avc1") return "h264";
            if (s == "h265" || s == "hevc" || s == "hvc1") return "hevc";
            if (s == "av1" || s == "av01") return "av1";
            return s;
        }

        // An NVR relay entry as a stream CamWall can read: { cameraId, stream, variant, codec, url, kind?, width?, height? }
        static StreamInfo RelayStream(Dictionary<string, object> r)
        {
            string url = S(r, "url", null);
            if (url == null) return null;
            string codec = NormCodec(S(r, "codec", S(r, "encoding", null)));
            if (codec.Length == 0 && S(r, "variant", "source") != "source") codec = NormCodec(S(r, "variant", ""));
            var s = new StreamInfo { Key = "nvr-" + S(r, "stream", "") + "-" + S(r, "variant", "source"), Name = "NVR relay", Role = S(r, "stream", null),
                                     Encoding = codec == "h264" ? "H.264" : codec == "hevc" ? "H.265" : codec == "av1" ? "AV1" : null, Relay = true,
                                     Width = I(r, "width", 0), Height = I(r, "height", 0) };
            if (url.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("rtsps://", StringComparison.OrdinalIgnoreCase)) s.Rtsp = url;
            else if (S(r, "kind", "") == "mjpeg") s.Mjpeg = url;
            else s.HttpVideo = url;
            return s;
        }

        static bool SameRole(string a, string b) { return a != null && b != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }

        // The NVR relays this stream: same role, or (no role on one side) the same picture size.
        static bool RelayCarries(StreamInfo relay, StreamInfo want, string role)
        {
            if (relay.Role != null && role != null) return SameRole(relay.Role, role);
            return want != null && relay.Width > 0 && relay.Width == want.Width && relay.Height == want.Height;
        }

        // An ffmpeg error that means "no more main streams" (Reolink hubs: 503 Exceed the number of main streams).
        static readonly System.Text.RegularExpressions.Regex MainLimitRx = new System.Text.RegularExpressions.Regex(
            @"number of main streams|use small streams|(DESCRIBE|SETUP|PLAY)[^|]*?\b(453|503)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        const int MainLimitMinutes = 10;
        // ffmpeg's words for a read that got no data in time (-timeout)
        static readonly System.Text.RegularExpressions.Regex StallRx = new System.Text.RegularExpressions.Regex(
            @"timed out|timeout", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // The camera refused another main stream lately: full screen uses the sub stream meanwhile.
        static bool MainRefused(Camera c) { lock (c.Lock) return c.MainRefusedUntil > DateTime.UtcNow; }

        const int StallSec = 15;   // a camera main stream with no data this long counts as stalled (ffmpeg's -timeout too)

        // The physical device a camera belongs to: its ONVIF address (host:port), else its main RTSP address, else its
        // host. Channels of one hub or NVR share it.
        static string MainDeviceKey(Camera c)
        {
            string u = c.DeviceUrl;
            if (u == null)
                lock (c.Lock)
                    foreach (var s in c.Streams)
                        if (s.Rtsp != null && !s.Relay) { u = s.Rtsp; if (SameRole(s.Role, "Main")) break; }
            Uri uri;
            if (u != null && Uri.TryCreate(u, UriKind.Absolute, out uri)) return (uri.Host + ":" + uri.Port).ToLowerInvariant();
            return (c.Ip ?? c.Id ?? "").ToLowerInvariant();
        }

        // The cameras on one device.
        static List<Camera> DeviceCameras(string key)
        {
            var all = new List<Camera>();
            lock (CamsLock) all.AddRange(Cams.Values);
            var l = new List<Camera>();
            foreach (var x in all) if (!x.Removed && MainDeviceKey(x) == key) l.Add(x);
            return l;
        }

        // A channel of a hub or NVR: it has a channel token, or another camera shares its device.
        static bool MultiChannel(Camera c, List<Camera> same)
        {
            if (c.Channel != null) return true;
            foreach (var x in same) if (x != c && x.Id != c.Id) return true;
            return false;
        }

        // Main streams CamWall may open at once on this camera's device (0 = no limit). The setting is stored on each
        // camera and saved on all channels of the device together (Settings), so they agree; this camera's own value
        // wins if they don't. Default: 1 for a multi-channel device, no limit for a single camera.
        static int MainLimitOf(Camera c, out string key, out bool multi)
        {
            key = MainDeviceKey(c);
            var same = DeviceCameras(key);
            multi = MultiChannel(c, same);
            if (c.MainLimit >= 0) return c.MainLimit;
            foreach (var x in same) if (x.MainLimit >= 0) return x.MainLimit;
            return multi ? 1 : 0;
        }

        // CamWall's own main stream reads on a device: live sessions and relays reading the camera's main RTSP.
        // Caller holds VideoLock.
        static int MainReadsOn(string key)
        {
            int n = 0;
            foreach (var s in Sessions.Values) if (!s.Dead && s.FromCamera && !SameRole(s.SrcRole, "Sub") && s.Device == key) n++;
            return n;
        }

        // For the wall and full screen: why the view shows another stream than chosen (null when it doesn't).
        static string VideoNote(Camera c)
        {
            var ls = c.MainLimitedSession;
            if (ls != null && !ls.Dead && ls.Subscribers > 0) return c.MainLimitedNote;
            lock (c.Lock)
                return c.MainRefusedUntil <= DateTime.UtcNow ? null
                     : (c.MainRefusedWhy ?? "").StartsWith("no data") ? "Full screen shows the sub stream: a main stream of this device stopped sending (" + c.MainRefusedWhy + ")."
                     : "Full screen shows the sub stream: the camera refused another main stream (" + c.MainRefusedWhy + ").";
        }

        // A smaller stream of the camera to use instead of cam (its sub stream), or null.
        static StreamInfo SubInstead(Camera c, StreamInfo cam)
        {
            var sub = VideoSourceStream(c, false);
            return sub != null && sub != cam && sub.Pixels < cam.Pixels ? sub : null;
        }

        // quality: "wall" | "full" (+ "-low" for the mesh tier). codecs: what the browser decodes in hardware, best first.
        static VideoSession AcquireVideo(Camera c, string quality, bool full, List<string> codecs)
        {
            if (!VideoReady() || codecs.Count == 0 || c.Speed != "live") return null;
            var cam = VideoSourceStream(c, full);
            string role = cam != null ? cam.Role : (quality.StartsWith("wall") ? "Sub" : "Main");
            // The camera refused another main stream (hub limit): the sub stream instead, for now.
            if (MainRefused(c) && cam != null && !SameRole(role, "Sub"))
            {
                var sub = SubInstead(c, cam);
                if (sub != null) { cam = sub; role = sub.Role ?? "Sub"; }
            }
            string dev; bool multi;
            int limit = MainLimitOf(c, out dev, out multi);
            bool limited;
            var v = AcquireFrom(c, quality, codecs, cam, role, limit, dev, out limited);
            if (v != null || !limited) { if (v != null && c.MainLimitedSession != null && c.MainLimitedSession.Dead) c.MainLimitedSession = null; return v; }
            // Past the device's main stream limit: the sub stream (from the NVR or the camera), and say why.
            var alt = SubInstead(c, cam);
            int inUse;
            lock (VideoLock) inUse = MainReadsOn(dev);
            Log("video: " + c.Name + " " + quality + ": main stream limit for this " + (multi ? "hub" : "camera") + " (" + limit + ") reached, " +
                inUse + " in use; " + (alt != null ? "using the sub stream" : "no sub stream, pictures instead"));
            if (alt == null) return null;
            v = AcquireFrom(c, quality, codecs, alt, alt.Role ?? "Sub", 0, dev, out limited);
            if (v != null)
            {
                c.MainLimitedNote = (quality.StartsWith("wall") ? "The wall" : "Full screen") + " shows the sub stream (main stream limit for this " +
                                    (multi ? "hub" : "camera") + ": " + inUse + " in use).";
                c.MainLimitedSession = v;
            }
            return v;
        }

        // One try at a view's video from this camera stream. limited: the device's main stream limit stopped a new read.
        static VideoSession AcquireFrom(Camera c, string quality, List<string> codecs, StreamInfo cam, string role, int limit, string dev, out bool limited)
        {
            limited = false;
            bool low = quality.EndsWith("-low"), wall = quality.StartsWith("wall");
            string pref = !string.IsNullOrEmpty(c.VideoCodec) ? NormLiveCodec(c.VideoCodec) : LiveCodec;

            // The NVR's relays, for the stream this view wants (the camera's stream already crossed the radio once,
            // to the NVR). "Live video through the NVR" takes any stream the NVR has, the wanted one first.
            var relays = new List<Dictionary<string, object>>();
            if (c.LiveViaNvr || c.Record)
                foreach (var r in RelaysFor(c.Id))
                {
                    var rs = RelayStream(r);
                    if (rs != null && (c.LiveViaNvr || RelayCarries(rs, cam, role))) relays.Add(r);
                }
            StreamInfo relaySource = null;
            foreach (var r in relays)
            {
                if (S(r, "variant", "source") != "source") continue;
                var rs = RelayStream(r);
                if (rs == null) continue;
                if (relaySource == null || RelayCarries(rs, cam, role)) relaySource = rs;
            }
            var input = relaySource ?? LocalRelayInput(c, cam) ?? cam;   // an add-on already pulls this stream through CamWall: share it

            // Codec order: the per-camera or global choice first, then what the browser decodes (AV1 only if fast enough here).
            var plan = new List<string>();
            if ((pref == "av1" || pref == "hevc" || pref == "h264") && codecs.Contains(pref)) plan.Add(pref);
            foreach (var x in codecs) if (!plan.Contains(x) && Array.IndexOf(CodecOrder, x) >= 0 && (x != "av1" || Av1Allowed)) plan.Add(x);

            foreach (var codec in plan)
            {
                // 1. The NVR already encodes this codec: pass its variant through (if it is small enough for the tier).
                foreach (var r in relays)
                {
                    var rs = RelayStream(r);
                    if (rs == null || rs.Mjpeg != null || NormCodec(rs.Encoding) != codec) continue;
                    bool fits = !low && !wall ? true : rs.Width > 0 ? rs.Width <= (low ? 640 : 960) : (wall && !low && SameRole(rs.Role, "Sub"));
                    if (!fits) continue;
                    var s = GetOrStartVideo(c, rs, quality, codec, "copy", 0, dev, out limited);
                    if (s != null) return s;
                }
                if (input == null) continue;
                // 2. "Original": pass the camera's own H.264/H.265 through untouched (not for the mesh tier).
                bool srcMatches = (input.Rtsp != null || input.HttpVideo != null) &&
                                  ((codec == "h264" && input.Encoding == "H.264") || (codec == "hevc" && input.Encoding == "H.265"));
                bool copy = srcMatches && !low && (pref == "original" || (!wall && !HasEncoder(codec)));
                var v = GetOrStartVideo(c, input, quality, codec, copy ? "copy" : null, limit, dev, out limited);
                if (v != null) return v;
                if (limited) return null;
            }
            return null;
        }

        // Relays (CamWall.Relay.cs): counted against the device's main stream limit, never stopped by it.
        static VideoSession GetOrStartVideo(Camera c, StreamInfo src, string quality, string codec, string enc)
        {
            bool limited;
            return GetOrStartVideo(c, src, quality, codec, enc, 0, MainDeviceKey(c), out limited);
        }

        // limit > 0: a new read of the camera's own main stream starts only while the device has fewer than limit.
        static VideoSession GetOrStartVideo(Camera c, StreamInfo src, string quality, string codec, string enc, int limit, string dev, out bool limited)
        {
            limited = false;
            string url = src.Rtsp ?? src.HttpVideo ?? src.Mjpeg;
            url = System.Text.RegularExpressions.Regex.Replace(url, @"([?&])t=[^&]*", "$1t=");   // relay tokens rotate: share the session anyway
            bool mainRead = !src.Relay && src.Rtsp != null && !SameRole(src.Role, "Sub");
            lock (VideoLock)
            {
                string key = c.Id + "|" + quality + "|" + codec + "|" + (enc == "copy" ? "copy|" : "") + url;
                VideoSession s;
                if (Sessions.TryGetValue(key, out s) && !s.Dead) { s.Subscribers++; s.IdleSince = DateTime.MinValue; return s; }
                if (limit > 0 && mainRead && MainReadsOn(dev) >= limit) { limited = true; return null; }
                DateTime retry;
                if (SessionRetry.TryGetValue(key, out retry) && retry > DateTime.UtcNow) return null;
                string e = enc ?? PickEncoder(codec);
                if (e == null) return null;
                s = StartSession(c, src, key, quality, codec, e);
                if (s == null) { SessionRetry[key] = DateTime.UtcNow.AddSeconds(30); return null; }
                s.Device = dev;
                s.Subscribers = 1;
                Sessions[key] = s;
                return s;
            }
        }

        static bool HasEncoder(string codec) { List<string> l; return Encoders.TryGetValue(codec, out l) && l.Count > 0; }

        // The hardware encoder for this codec whose family is least busy (spreads sessions over e.g. an NVIDIA card and
        // an Intel iGPU), then software if it has room. Caller holds VideoLock.
        static string PickEncoder(string codec)
        {
            List<string> l;
            if (!Encoders.TryGetValue(codec, out l)) return null;
            string best = null; double bestLoad = double.MaxValue;
            foreach (var enc in l)
            {
                string fam = Family(enc);
                if (fam == "software") continue;
                int used = 0;
                foreach (var s in Sessions.Values) if (!s.Dead && Family(s.Encoder) == fam) used++;
                if (used >= MaxHwSessions) continue;
                double load = (double)used / MaxHwSessions;
                if (load < bestLoad) { best = enc; bestLoad = load; }
            }
            if (best != null) return best;
            foreach (var enc in l)
            {
                if (Family(enc) != "software") continue;
                int used = 0;
                foreach (var s in Sessions.Values) if (!s.Dead && Family(s.Encoder) == "software") used++;
                if (used < MaxSwSessions) return enc;
            }
            return null;
        }

        static void ReleaseVideo(VideoSession s)
        {
            if (s == null) return;
            lock (VideoLock) { if (--s.Subscribers <= 0) { s.Subscribers = 0; s.IdleSince = DateTime.UtcNow; } }
        }

        static VideoSession StartSession(Camera c, StreamInfo src, string key, string quality, string codec, string enc)
        {
            bool low = quality.EndsWith("-low"), wall = quality.StartsWith("wall");
            int srcW0 = src.Width > 0 ? src.Width : 1920;
            // LAN tier: the source's own size full screen; mesh tier: 640x360.
            int maxW = wall ? (low ? 426 : 640) : (low ? 640 : Math.Min(3840, srcW0));
            int fps = wall ? (low ? 5 : 10) : (low ? 15 : 25);
            int srcW = src.Width > 0 ? src.Width : maxW, srcH = src.Height > 0 ? src.Height : srcW * 9 / 16;
            int outW = Math.Min(maxW, srcW), outH = Math.Max(2, outW * srcH / Math.Max(1, srcW));
            // bitrate scaled from 1080p@25 by area and frame rate (AV1 about 1.8 Mbit/s at 1080p25)
            double baseK = codec == "av1" ? 1800 : codec == "hevc" ? 2200 : 3500;
            int kbps = (int)(baseK * outW * outH / (1920.0 * 1080) * Math.Pow(fps / 25.0, 0.7));
            if (low && !wall) kbps = codec == "av1" ? 350 : codec == "hevc" ? 450 : 600;   // mesh tier: 300-600 kbit/s
            else kbps = Math.Max(low ? 40 : 60, kbps);
            string user, pass;
            lock (c.Lock) { user = c.User; pass = c.Pass; }
            if (src.Relay) { user = null; pass = null; }   // relays carry their own access in the URL
            // level-tagged info lines carry -debug_ts packet times (StreamClock); only errors are kept for the log
            var a = new StringBuilder("-hide_banner -loglevel level+info -debug_ts -nostdin -fflags nobuffer -flags low_delay ");
            // hardware decoding (the probe's choice for this encoder) for camera video, unless it failed for this session
            string hw = "";
            if (enc != "copy" && (src.Rtsp != null || src.HttpVideo != null))
                lock (VideoLock) if (!SoftDecodeKeys.Contains(key)) hw = HwDecodeFor(enc);
            if (enc != "copy") a.Append(EncoderInputArgs(enc, hw));
            string input;
            // Short stream analysis = video starts sooner. Give up on a silent camera after 15 s (RTSP and HTTP name it differently).
            if (src.Rtsp != null) { a.Append("-probesize 500000 -analyzeduration 500000 -timeout 15000000 -rtsp_transport tcp "); input = CameraLogin.Url(src.Rtsp, user, pass); }   // login through CameraLogin, never on the command line
            else if (src.HttpVideo != null) { a.Append("-probesize 500000 -analyzeduration 500000 -rw_timeout 15000000 "); input = src.HttpVideo; }
            else { a.Append("-use_wallclock_as_timestamps 1 -probesize 65536 -analyzeduration 0 -rw_timeout 15000000 -f mjpeg "); input = CameraLogin.Url(src.Mjpeg, user, pass); }   // MJPEG has no timestamps: use arrival time
            a.Append("-i \"").Append(input.Replace("\"", "%22")).Append("\" -an -sn -dn ");
            if (enc == "copy") a.Append("-c:v copy ");
            else
            {
                a.Append("-vf \"" + EncoderFilter(enc, maxW, fps) + "\" ");
                a.Append(EncoderArgs(enc, kbps));
                a.Append("-g " + fps + " -bf 0 ");   // a keyframe (and fragment) every second: viewers join within a second
            }
            if (codec == "hevc") a.Append("-tag:v hvc1 ");   // Safari needs hvc1
            a.Append("-f mp4 -movflags frag_keyframe+empty_moov+default_base_moof pipe:1");

            bool local = src.HttpVideo != null && src.HttpVideo.StartsWith("http://127.0.0.1:" + RunPort + "/api/relay/", StringComparison.Ordinal);
            string from = (local ? "CamWall relay " : src.Relay ? "NVR relay " : src.Rtsp != null ? "RTSP " : "MJPEG ") + (src.Role != null ? src.Role + " " : "") + (src.Mjpeg == null ? src.Encoding ?? "" : "");
            var s = new VideoSession { Key = key, CamId = c.Id, Codec = codec, Encoder = enc, Quality = quality, Source = from.Trim(), HwDecode = hw,
                                       SrcRole = src.Role, FromCamera = !src.Relay && src.Rtsp != null };
            s.Clock.HttpInput = src.Rtsp == null && src.HttpVideo != null;
            try
            {
                s.Proc = ChildProcesses.Start(new ProcessStartInfo {
                    FileName = FfmpegPath, Arguments = a.ToString(), UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = false });
            }
            catch (Exception e) { Log("video: could not start ffmpeg: " + e.Message); return null; }
            s.Proc.ErrorDataReceived += delegate(object o, DataReceivedEventArgs ev)
            {
                if (string.IsNullOrEmpty(ev.Data)) return;
                string rest, level = StreamClock.Level(ev.Data, out rest);
                if (level != "") s.KeepLog = level == "error" || level == "fatal" || level == "panic";
                if (!s.KeepLog) { s.Clock.Feed(rest, Crypto.NowMs()); return; }
                // ffmpeg repeats the input URL, login included: never let a camera password or relay token reach the log
                string line = System.Text.RegularExpressions.Regex.Replace(rest, @"(\w+://)[^/@\s]+@", "$1***@");
                line = System.Text.RegularExpressions.Regex.Replace(line, @"([?&]t=)[^&\s""]+", "$1***");
                if (line.Contains("Input buffer exhausted before END element")) return;   // harmless audio decoder chatter
                lock (s.ErrLines) { s.ErrLines.Enqueue(line); while (s.ErrLines.Count > 10) s.ErrLines.Dequeue(); }
            };
            s.Proc.BeginErrorReadLine();
            StartThread(delegate { ReadFragments(s, c); }, "video-" + c.Id);
            Log("video: " + c.Name + " " + quality + " -> " + CodecLabel(codec) + " via " + enc + " (" + FamilyName(enc) + "), from " + s.Source +
                (enc == "copy" ? "" : ", " + outW + "x" + outH + "@" + fps + " max " + kbps + " kbit/s, decoding: " + (hw.Length > 0 ? hw : "software")));
            return s;
        }

        // UTC (ms, this computer's clock) of the session's media time 0, so a browser can tell when the picture it shows
        // came off the network (and draw CamWall AI's boxes from that moment): MP4 output starts its timeline at the
        // first packet the muxer took, and stream time maps to UTC by when the source's packets arrived (StreamClock,
        // the same way CamWall AI and the NVR stamp theirs). long.MinValue while unknown.
        static long MediaZeroUtc(VideoSession s)
        {
            double first = s.Clock.FirstMuxDts;
            if (double.IsNaN(first)) return long.MinValue;
            return s.Clock.Utc(first, Crypto.NowMs());
        }

        // Splits ffmpeg's fragmented MP4 into the init segment (ftyp+moov) and fragments (moof+mdat).
        static void ReadFragments(VideoSession s, Camera c)
        {
            try
            {
                var st = s.Proc.StandardOutput.BaseStream;
                var init = new MemoryStream();
                byte[] moof = null;
                var hdr = new byte[16];
                while (!s.Dead)
                {
                    if (!ReadExact(st, hdr, 0, 8)) break;
                    long size = ((long)hdr[0] << 24) | ((long)hdr[1] << 16) | ((long)hdr[2] << 8) | hdr[3];
                    string type = Encoding.ASCII.GetString(hdr, 4, 4);
                    int head = 8;
                    if (size == 1)
                    {
                        if (!ReadExact(st, hdr, 8, 8)) break;
                        size = 0; for (int i = 8; i < 16; i++) size = (size << 8) | hdr[i];
                        head = 16;
                    }
                    if (size < head || size > 64 * 1024 * 1024) throw new IOException("bad MP4 box " + type + " size " + size);
                    var box = new byte[size];
                    Buffer.BlockCopy(hdr, 0, box, 0, head);
                    if (!ReadExact(st, box, head, (int)size - head)) break;
                    if (type == "ftyp") init.Write(box, 0, box.Length);
                    else if (type == "moov")
                    {
                        init.Write(box, 0, box.Length);
                        s.CodecString = CodecString(s.Codec, box);
                        s.Init = init.ToArray();
                    }
                    else if (type == "moof") moof = box;
                    else if (type == "mdat" && moof != null)
                    {
                        var frag = new byte[moof.Length + box.Length];
                        Buffer.BlockCopy(moof, 0, frag, 0, moof.Length);
                        Buffer.BlockCopy(box, 0, frag, moof.Length, box.Length);
                        moof = null;
                        long utc0 = MediaZeroUtc(s);
                        lock (VideoLock)
                        {
                            s.Frags.Add(frag); s.FragUtc0.Add(utc0);
                            if (s.Frags.Count > 4) { s.Frags.RemoveAt(0); s.FragUtc0.RemoveAt(0); s.FragBase++; }
                            s.Bytes += frag.Length;
                            s.LastData = DateTime.UtcNow;
                        }
                        lock (FrameSignal) { FrameCounter++; Monitor.PulseAll(FrameSignal); }
                    }
                }
            }
            catch (Exception e) { s.Error = e.Message; }
            finally
            {
                bool wasDead = s.Dead;
                s.Dead = true;
                try { if (!s.Proc.HasExited) s.Proc.Kill(); } catch { }
                if (!wasDead)
                {
                    string why;
                    lock (s.ErrLines) why = s.ErrLines.Count > 0 ? string.Join(" | ", s.ErrLines.ToArray()) : (s.Error ?? "ffmpeg exited");
                    s.Error = why;
                    Log("video: " + c.Name + " " + CodecLabel(s.Codec) + " stopped: " + why);
                    // a hub that allows only so many main streams: the sub stream for a while, and say so
                    bool mainFromCam = s.FromCamera && !SameRole(s.SrcRole, "Sub");
                    bool limit = s.Init == null && mainFromCam && MainLimitRx.IsMatch(why);
                    string reason = why;
                    if (limit)
                    {
                        foreach (var l in why.Split(new[] { " | " }, StringSplitOptions.None)) if (MainLimitRx.IsMatch(l)) { reason = l; break; }
                        reason = System.Text.RegularExpressions.Regex.Replace(reason, @"^\[[^\]]*\]\s*", "");
                        if (reason.Length > 140) reason = reason.Substring(0, 140) + "...";
                    }
                    // a hub that takes the stream and then stops sending (the Reolink Home Hub with too many main streams):
                    // the same, for the channels of a hub or NVR
                    else if (mainFromCam && (s.Stalled || StallRx.IsMatch(why)))
                    {
                        var same = DeviceCameras(s.Device ?? MainDeviceKey(c));
                        if (MultiChannel(c, same)) { limit = true; reason = "no data for " + StallSec + " s"; }
                    }
                    if (limit)
                    {
                        // the limit is the device's: every channel of it takes its sub stream meanwhile
                        var until = DateTime.UtcNow.AddMinutes(MainLimitMinutes);
                        foreach (var x in DeviceCameras(s.Device ?? MainDeviceKey(c)))
                            lock (x.Lock) { x.MainRefusedUntil = until; x.MainRefusedWhy = reason; }
                        lock (c.Lock) { c.MainRefusedUntil = until; c.MainRefusedWhy = reason; }
                        Log("video: " + c.Name + ": the camera " + (s.Stalled || reason.StartsWith("no data") ? "stopped sending its " : "refused another ") + (s.SrcRole ?? "main") +
                            " stream (" + reason + "); live views of this device use the sub stream for the next " + MainLimitMinutes + " minutes");
                    }
                    lock (VideoLock)
                    {
                        SessionRetry[s.Key] = DateTime.UtcNow.AddSeconds(30);
                        if (limit || s.Stalled) { }   // the camera said no or stopped sending: not the decoder's fault
                        else if (s.Init == null && s.HwDecode.Length > 0)
                        {
                            // no picture with hardware decoding: the next try decodes in software, at once
                            SoftDecodeKeys.Add(s.Key);
                            SessionRetry[s.Key] = DateTime.UtcNow.AddSeconds(1);
                            Log("video: " + c.Name + ": " + s.HwDecode + " decoding gave no picture; decoding in software for this stream");
                        }
                        else if (s.Init == null) SoftDecodeKeys.Remove(s.Key);   // software failed too: not the decoder, try hardware again next time
                    }
                }
                lock (FrameSignal) { FrameCounter++; Monitor.PulseAll(FrameSignal); }
            }
        }

        static bool ReadExact(Stream st, byte[] b, int off, int n)
        {
            while (n > 0)
            {
                int r = st.Read(b, off, n);
                if (r <= 0) return false;
                off += r; n -= r;
            }
            return true;
        }

        static int FindBox(byte[] b, string type)
        {
            var t = Encoding.ASCII.GetBytes(type);
            for (int i = 4; i + 4 <= b.Length; i++)
                if (b[i] == t[0] && b[i + 1] == t[1] && b[i + 2] == t[2] && b[i + 3] == t[3]) return i + 4;   // start of box payload
            return -1;
        }

        // RFC 6381 codec string for MediaSource, read from the init segment where possible.
        static string CodecString(string codec, byte[] moov)
        {
            if (codec == "h264")
            {
                int p = FindBox(moov, "avcC");
                if (p > 0 && p + 4 <= moov.Length) return "avc1." + moov[p + 1].ToString("X2") + moov[p + 2].ToString("X2") + moov[p + 3].ToString("X2");
                return "avc1.640029";
            }
            if (codec == "hevc")
            {
                int p = FindBox(moov, "hvcC");
                if (p > 0 && p + 13 <= moov.Length)
                {
                    int profile = moov[p + 1] & 0x1F, tier = (moov[p + 1] >> 5) & 1, level = moov[p + 12];
                    return "hvc1." + profile + ".6." + (tier == 1 ? "H" : "L") + level + ".B0";
                }
                return "hvc1.1.6.L120.B0";
            }
            if (codec == "av1")
            {
                int p = FindBox(moov, "av1C");
                if (p > 0 && p + 3 <= moov.Length)
                {
                    int profile = moov[p + 1] >> 5, level = moov[p + 1] & 0x1F, tier = moov[p + 2] >> 7;
                    bool high = ((moov[p + 2] >> 6) & 1) == 1, twelve = ((moov[p + 2] >> 5) & 1) == 1;
                    return "av01." + profile + "." + level.ToString("00") + (tier == 1 ? "H" : "M") + "." + (twelve ? "12" : high ? "10" : "08");
                }
                return "av01.0.08M.08";
            }
            return codec;
        }

        // Stops encodes nobody has watched for 15 seconds.
        static void VideoJanitor()
        {
            while (Running)
            {
                Thread.Sleep(5000);
                if (VideoRetryAt != DateTime.MinValue && DateTime.UtcNow >= VideoRetryAt && !VideoProbing) { VideoRetryAt = DateTime.MinValue; StartThread(VideoSetup, "video-retry"); }
                var stop = new List<VideoSession>();
                lock (VideoLock)
                {
                    var keys = new List<string>(Sessions.Keys);
                    foreach (var k in keys)
                    {
                        var s = Sessions[k];
                        if (s.Dead) { if (s.Subscribers == 0) Sessions.Remove(k); continue; }
                        if (s.Subscribers == 0 && s.IdleSince != DateTime.MinValue && (DateTime.UtcNow - s.IdleSince).TotalSeconds > 15) { Sessions.Remove(k); stop.Add(s); continue; }
                        // a camera main stream that stopped sending: end it (ReadFragments decides what that means)
                        if (s.FromCamera && !SameRole(s.SrcRole, "Sub") && (DateTime.UtcNow - s.LastData).TotalSeconds > StallSec + 5 && !s.Stalled)
                        {
                            s.Stalled = true;
                            try { if (!s.Proc.HasExited) s.Proc.Kill(); } catch { }
                        }
                    }
                }
                foreach (var s in stop)
                {
                    s.Dead = true;
                    try { if (!s.Proc.HasExited) s.Proc.Kill(); } catch { }
                    Camera c = FindRaw(s.CamId);
                    Log("video: " + (c != null ? c.Name : s.CamId) + " " + CodecLabel(s.Codec) + " encode stopped (no viewers)");
                }
            }
        }

        static Dictionary<string, object> VideoInfo()
        {
            var list = new List<object>();
            lock (VideoLock)
                foreach (var s in Sessions.Values)
                {
                    if (s.Dead) continue;
                    double secs = Math.Max(1, (DateTime.UtcNow - s.Started).TotalSeconds);
                    var c = FindRaw(s.CamId);
                    list.Add(new Dictionary<string, object> {
                        { "camera", c != null ? c.Name : s.CamId }, { "quality", s.Quality }, { "codec", CodecLabel(s.Codec) },
                        { "encoder", s.Encoder + " (" + FamilyName(s.Encoder) + ")" }, { "source", s.Source }, { "viewers", s.Subscribers },
                        { "kbps", (int)(s.Bytes * 8 / 1000 / secs) } });
                }
            var enc = new Dictionary<string, object>();
            var probes = new List<object>();
            lock (VideoLock)
            {
                foreach (var kv in Encoders) enc[CodecLabel(kv.Key)] = kv.Value;
                foreach (var codec in CodecOrder)
                    foreach (var e in EncoderCandidates[codec])
                    {
                        EncoderProbe p;
                        if (!Probes.TryGetValue(e, out p)) continue;
                        var d = p.ToDict(); d["family"] = FamilyName(e); d["codecLabel"] = CodecLabel(codec);
                        probes.Add(d);
                    }
            }
            return new Dictionary<string, object> {
                { "status", VideoStatus }, { "ffmpeg", FfmpegPath }, { "encoders", enc }, { "sessions", list }, { "probes", probes },
                { "probing", VideoProbing }, { "liveCodec", LiveCodec }, { "ffmpegError", FfmpegStartError },
                { "retryInSec", VideoRetryAt == DateTime.MinValue ? 0 : (int)Math.Max(0, (VideoRetryAt - DateTime.UtcNow).TotalSeconds) }, { "av1Allowed", Av1Allowed }, { "av1Note", Av1Note },
                { "av1ExtraLatencyLimitMs", Av1ExtraLatencyLimitMs }, { "maxHardwareEncodes", MaxHwSessions }, { "maxSoftwareEncodes", MaxSwSessions },
                { "meshViewerRanges", MeshViewerRanges } };
        }

        // Settings > Network > Video encoding: the live codec choice, and "Test encoders again".
        static string AdminVideoSettings(Dictionary<string, object> b, out object data)
        {
            data = null;
            string was = LiveCodec;
            LiveCodec = NormLiveCodec(S(b, "liveCodec", LiveCodec));
            if (LiveCodec != was) { SaveSettings(); Log("live video codec: " + LiveCodec + " (new video sessions use it)"); }
            if (B(b, "reprobe", false))
            {
                if (FfmpegPath == null && FindFfmpeg() == null) return "ffmpeg wasn't found, so there is nothing to test.";
                if (VideoProbing) return "The encoders are being tested already.";
                VideoRetryStep = 0; VideoRetryAt = DateTime.MinValue;
                StartThread(delegate { VideoSetup(true); }, "video-probe");
            }
            data = VideoInfo();
            return null;
        }
    }
}
