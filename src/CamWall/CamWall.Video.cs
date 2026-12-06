// CamWall - video for "Live" cameras: ffmpeg turns the camera's stream (RTSP or MJPEG) into AV1 / H.265 / H.264
// fragmented MP4, shared by every viewer that wants the same camera, size and codec. Each browser says which codecs
// its hardware decodes; the feed picks the most bandwidth-efficient one this computer can encode.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace CamWall
{
    public class VideoSession
    {
        public string Key, CamId, Codec, Encoder, CodecString, Quality, Source;
        public Process Proc;
        public byte[] Init;
        public readonly List<byte[]> Frags = new List<byte[]>();
        public long FragBase;                 // sequence number of Frags[0]
        public int Subscribers;
        public DateTime IdleSince = DateTime.MinValue, Started = DateTime.UtcNow;
        public volatile bool Dead;
        public string Error;
        public long Bytes;
        public readonly Queue<string> ErrLines = new Queue<string>();
        public long NextSeq { get { return FragBase + Frags.Count; } }
    }

    public static partial class Server
    {
        static string FfmpegPath;
        static string VideoStatus = "checking for ffmpeg...";
        // codec -> working encoders, best first (hardware before software)
        static readonly Dictionary<string, List<string>> Encoders = new Dictionary<string, List<string>>();
        static readonly Dictionary<string, VideoSession> Sessions = new Dictionary<string, VideoSession>();
        static readonly Dictionary<string, DateTime> SessionRetry = new Dictionary<string, DateTime>();
        static readonly object VideoLock = new object();
        static readonly string[] CodecOrder = { "av1", "hevc", "h264" };
        // Hardware encoders first, per operating system; software last (CPU-heavy, limited to MaxSwSessions).
        static Dictionary<string, string[]> EncoderCandidates
        {
            get
            {
                if (OperatingSystem.IsMacOS())
                    return new Dictionary<string, string[]> {
                        { "av1",  new[] { "libsvtav1" } },                       // Apple hardware doesn't encode AV1 (yet)
                        { "hevc", new[] { "hevc_videotoolbox", "libx265" } },
                        { "h264", new[] { "h264_videotoolbox", "libx264" } } };
                if (OperatingSystem.IsLinux())
                    return new Dictionary<string, string[]> {
                        { "av1",  new[] { "av1_nvenc", "av1_vaapi", "av1_qsv", "libsvtav1" } },
                        { "hevc", new[] { "hevc_nvenc", "hevc_vaapi", "hevc_qsv", "libx265" } },
                        { "h264", new[] { "h264_nvenc", "h264_vaapi", "h264_qsv", "libx264" } } };
                return new Dictionary<string, string[]> {
                    { "av1",  new[] { "av1_nvenc", "av1_qsv", "av1_amf", "libsvtav1" } },
                    { "hevc", new[] { "hevc_nvenc", "hevc_qsv", "hevc_amf", "libx265" } },
                    { "h264", new[] { "h264_nvenc", "h264_qsv", "h264_amf", "libx264" } } };
            }
        }
        // Simultaneous encodes per encoder family (consumer NVIDIA cards allow 8; software encoders are CPU-heavy).
        static int MaxHwSessions = 8, MaxSwSessions = 2;
        static string VaapiDevice = "/dev/dri/renderD128";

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

        // Options that must come before -i (hardware device setup).
        static string EncoderInputArgs(string enc)
        {
            return Family(enc) == "vaapi" ? "-vaapi_device " + VaapiDevice + " " : "";
        }

        // Filter steps after scaling, and encoder options, for a bitrate target (kbit/s).
        static string EncoderFilterTail(string enc) { return Family(enc) == "vaapi" ? ",format=nv12,hwupload" : ""; }

        static string EncoderArgs(string enc, int kbps)
        {
            string br = kbps + "k", max = (int)(kbps * 1.5) + "k", buf = kbps * 2 + "k";
            switch (Family(enc))
            {
                case "nvenc": return "-c:v " + enc + " -preset p4 -tune ll -rc vbr -b:v " + br + " -maxrate " + max + " -bufsize " + buf + " -pix_fmt yuv420p ";
                case "qsv": return "-c:v " + enc + " -preset veryfast -b:v " + br + " -maxrate " + max + " -bufsize " + buf + " -pix_fmt nv12 ";
                case "amf": return "-c:v " + enc + " -quality speed -rc vbr_peak -b:v " + br + " -maxrate " + max + " -pix_fmt nv12 ";
                case "vaapi": return "-c:v " + enc + " -rc_mode VBR -b:v " + br + " -maxrate " + max + " ";
                case "videotoolbox": return "-c:v " + enc + " -realtime 1 -b:v " + br + " -maxrate " + max + " -pix_fmt nv12 ";
                default:
                    if (enc == "libsvtav1") return "-c:v libsvtav1 -preset 10 -b:v " + br + " -pix_fmt yuv420p ";
                    return "-c:v " + enc + " -preset veryfast -tune zerolatency -b:v " + br + " -maxrate " + max + " -bufsize " + buf + " -pix_fmt yuv420p ";
            }
        }

        static void StopAllVideo()
        {
            List<VideoSession> all;
            lock (VideoLock) { all = new List<VideoSession>(Sessions.Values); Sessions.Clear(); }
            foreach (var s in all) { s.Dead = true; try { if (!s.Proc.HasExited) s.Proc.Kill(); } catch { } }
        }

        // ------------------------------------------------------------ startup: find ffmpeg and test the encoders
        static void InitVideo()
        {
            if (!B(Cfg, "video", true)) { VideoStatus = "off (\"video\": false in config.json)"; return; }
            MaxHwSessions = Math.Max(1, I(Cfg, "maxHardwareEncodes", 8));
            MaxSwSessions = Math.Max(0, I(Cfg, "maxSoftwareEncodes", 2));
            VaapiDevice = S(Cfg, "vaapiDevice", VaapiDevice);
            StartThread(delegate
            {
                try
                {
                    FfmpegPath = FindFfmpeg();
                    if (FfmpegPath == null) { VideoStatus = "ffmpeg not found - live cameras use MJPEG/JPEG pictures. Install ffmpeg or set \"ffmpeg\" in config.json."; Log("video: " + VideoStatus); return; }
                    var found = new List<string>();
                    foreach (var codec in CodecOrder)
                    {
                        var ok = new List<string>();
                        foreach (var enc in EncoderCandidates[codec])
                            if (TestEncoder(enc)) ok.Add(enc);
                        lock (VideoLock) Encoders[codec] = ok;
                        if (ok.Count > 0) found.Add(CodecLabel(codec) + ": " + string.Join(", ", ok));
                    }
                    VideoStatus = found.Count == 0 ? "ffmpeg found, but no encoder worked" : "ready (" + string.Join("; ", found) + ")";
                    Log("video: ffmpeg at " + FfmpegPath + " - " + VideoStatus);
                }
                catch (Exception e) { VideoStatus = "error: " + e.Message; Log("video setup failed: " + e.Message); }
            }, "video-init");
            StartThread(VideoJanitor, "video-janitor");
        }

        static string CodecLabel(string codec) { return codec == "av1" ? "AV1" : codec == "hevc" ? "H.265" : codec == "h264" ? "H.264" : codec; }

        // config "ffmpeg" > next to CamWall (installers may bundle it) > PATH > common install folders.
        static string FindFfmpeg()
        {
            bool win = OperatingSystem.IsWindows();
            string exe = win ? "ffmpeg.exe" : "ffmpeg";
            string cfg = S(Cfg, "ffmpeg", "");
            if (cfg.Length > 0 && File.Exists(cfg)) return cfg;
            foreach (var f in new[] { Path.Combine(AppDir, exe), Path.Combine(AppDir, "ffmpeg", exe), Path.Combine(AppDir, "ffmpeg", "bin", exe) })
                if (File.Exists(f)) return f;
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                try { string f = Path.Combine(dir.Trim().Trim('"'), exe); if (dir.Trim().Length > 0 && File.Exists(f)) return f; } catch { }
            }
            if (win)
            {
                // winget installs (a service doesn't see the user's PATH): user and machine-wide package folders
                foreach (var pk in new[] {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WinGet\Packages"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"WinGet\Packages") })
                {
                    try
                    {
                        if (Directory.Exists(pk))
                            foreach (var d in Directory.GetDirectories(pk, "*FFmpeg*"))
                                foreach (var f in Directory.GetFiles(d, "ffmpeg.exe", SearchOption.AllDirectories)) return f;
                    }
                    catch { }
                }
                foreach (var f in new[] { @"C:\ffmpeg\bin\ffmpeg.exe", @"C:\Program Files\ffmpeg\bin\ffmpeg.exe" }) if (File.Exists(f)) return f;
            }
            else
                foreach (var f in new[] { "/usr/bin/ffmpeg", "/usr/local/bin/ffmpeg", "/opt/homebrew/bin/ffmpeg", "/opt/local/bin/ffmpeg", "/snap/bin/ffmpeg" })
                    if (File.Exists(f)) return f;
            return null;
        }

        static bool TestEncoder(string enc)
        {
            if (Family(enc) == "vaapi" && !File.Exists(VaapiDevice)) return false;
            try
            {
                var p = Process.Start(new ProcessStartInfo {
                    FileName = FfmpegPath, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
                    Arguments = "-hide_banner -loglevel error -nostdin " + EncoderInputArgs(enc) + "-f lavfi -i color=c=gray:s=640x360:r=15 -frames:v 5 " +
                                (Family(enc) == "vaapi" ? "-vf format=nv12,hwupload " : "") + EncoderArgs(enc, 500) + "-f null -" });
                p.StandardOutput.ReadToEndAsync(); var err = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(20000)) { try { p.Kill(); } catch { } return false; }
                return p.ExitCode == 0;
            }
            catch { return false; }
        }

        static bool VideoReady() { lock (VideoLock) return FfmpegPath != null && Encoders.Count > 0; }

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

        static string WithLogin(string url, string user, string pass)
        {
            if (string.IsNullOrEmpty(user)) return url;
            try { return new UriBuilder(url) { UserName = Uri.EscapeDataString(user), Password = Uri.EscapeDataString(pass ?? "") }.Uri.AbsoluteUri; }
            catch { return url; }
        }

        // quality: "wall" | "full" (+ "-low" for viewers saving bandwidth). codecs: what the browser decodes in hardware, best first.
        static VideoSession AcquireVideo(Camera c, string quality, bool full, List<string> codecs)
        {
            if (!VideoReady() || codecs.Count == 0 || c.Speed != "live") return null;
            var src = VideoSourceStream(c, full);
            if (src == null) return null;
            bool low = quality.EndsWith("-low");
            foreach (var codec in codecs)
            {
                if (Array.IndexOf(CodecOrder, codec) < 0) continue;
                lock (VideoLock)
                {
                    // camera already sends this codec over RTSP and we want full quality: pass it through untouched
                    bool copy = src.Rtsp != null && !low && full && quality.StartsWith("full") &&
                                ((codec == "h264" && src.Encoding == "H.264") || (codec == "hevc" && src.Encoding == "H.265")) &&
                                !HasEncoder(codec);
                    string key = c.Id + "|" + quality + "|" + codec + "|" + (src.Rtsp ?? src.Mjpeg);
                    VideoSession s;
                    if (Sessions.TryGetValue(key, out s) && !s.Dead) { s.Subscribers++; s.IdleSince = DateTime.MinValue; return s; }
                    DateTime retry;
                    if (SessionRetry.TryGetValue(key, out retry) && retry > DateTime.UtcNow) continue;
                    string enc = copy ? "copy" : PickEncoder(codec);
                    if (enc == null) continue;
                    s = StartSession(c, src, key, quality, codec, enc);
                    if (s == null) { SessionRetry[key] = DateTime.UtcNow.AddSeconds(30); continue; }
                    s.Subscribers = 1;
                    Sessions[key] = s;
                    return s;
                }
            }
            return null;
        }

        static bool HasEncoder(string codec) { List<string> l; return Encoders.TryGetValue(codec, out l) && l.Count > 0; }

        // first working encoder for this codec whose family still has room (caller holds VideoLock)
        static string PickEncoder(string codec)
        {
            List<string> l;
            if (!Encoders.TryGetValue(codec, out l)) return null;
            foreach (var enc in l)
            {
                string fam = Family(enc);
                int used = 0;
                foreach (var s in Sessions.Values) if (!s.Dead && Family(s.Encoder) == fam) used++;
                if (used < (fam == "software" ? MaxSwSessions : MaxHwSessions)) return enc;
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
            int maxW = wall ? (low ? 426 : 640) : (low ? 854 : 1920);
            int fps = wall ? (low ? 4 : 10) : (low ? 8 : 25);
            int srcW = src.Width > 0 ? src.Width : maxW, srcH = src.Height > 0 ? src.Height : srcW * 9 / 16;
            int outW = Math.Min(maxW, srcW), outH = Math.Max(2, outW * srcH / Math.Max(1, srcW));
            // bitrate cap scaled from 1080p@25 by area and frame rate
            double baseK = codec == "av1" ? 1500 : codec == "hevc" ? 1800 : 3000;
            int kbps = (int)Math.Max(low ? 35 : 60, baseK * outW * outH / (1920.0 * 1080) * Math.Pow(fps / 25.0, 0.7));
            string user, pass;
            lock (c.Lock) { user = c.User; pass = c.Pass; }
            var a = new StringBuilder("-hide_banner -loglevel error -nostdin -fflags nobuffer -flags low_delay ");
            if (enc != "copy") a.Append(EncoderInputArgs(enc));
            string input;
            // Short stream analysis = video starts sooner. Give up on a silent camera after 15 s (RTSP and HTTP name it differently).
            if (src.Rtsp != null) { a.Append("-probesize 500000 -analyzeduration 500000 -timeout 15000000 -rtsp_transport tcp "); input = WithLogin(src.Rtsp, user, pass); }
            else { a.Append("-use_wallclock_as_timestamps 1 -probesize 65536 -analyzeduration 0 -rw_timeout 15000000 -f mjpeg "); input = WithLogin(src.Mjpeg, user, pass); }   // MJPEG has no timestamps: use arrival time
            a.Append("-i \"").Append(input.Replace("\"", "%22")).Append("\" -an -sn -dn ");
            if (enc == "copy") a.Append("-c:v copy ");
            else
            {
                a.Append("-vf \"scale='min(" + maxW + ",iw)':-2,fps=" + fps + EncoderFilterTail(enc) + "\" ");
                a.Append(EncoderArgs(enc, kbps));
                a.Append("-g " + fps + " -bf 0 ");   // a keyframe every second: viewers can join within a second
            }
            if (codec == "hevc") a.Append("-tag:v hvc1 ");   // Safari needs hvc1
            a.Append("-f mp4 -movflags frag_keyframe+empty_moov+default_base_moof pipe:1");

            var s = new VideoSession { Key = key, CamId = c.Id, Codec = codec, Encoder = enc, Quality = quality, Source = src.Rtsp != null ? "RTSP " + (src.Encoding ?? "") : "MJPEG" };
            try
            {
                s.Proc = Process.Start(new ProcessStartInfo {
                    FileName = FfmpegPath, Arguments = a.ToString(), UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = false });
            }
            catch (Exception e) { Log("video: could not start ffmpeg: " + e.Message); return null; }
            s.Proc.ErrorDataReceived += delegate(object o, DataReceivedEventArgs ev)
            {
                if (string.IsNullOrEmpty(ev.Data)) return;
                // ffmpeg repeats the input URL, login included: never let a camera password reach the log
                string line = System.Text.RegularExpressions.Regex.Replace(ev.Data, @"(\w+://)[^/@\s]+@", "$1***@");
                if (line.Contains("Input buffer exhausted before END element")) return;   // harmless audio decoder chatter
                lock (s.ErrLines) { s.ErrLines.Enqueue(line); while (s.ErrLines.Count > 10) s.ErrLines.Dequeue(); }
            };
            s.Proc.BeginErrorReadLine();
            StartThread(delegate { ReadFragments(s, c); }, "video-" + c.Id);
            Log("video: " + c.Name + " " + quality + " -> " + CodecLabel(codec) + " via " + enc + " (" + FamilyName(enc) + "), from " + s.Source +
                (enc == "copy" ? "" : ", " + outW + "x" + outH + "@" + fps + " max " + kbps + " kbit/s"));
            return s;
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
                        lock (VideoLock)
                        {
                            s.Frags.Add(frag);
                            if (s.Frags.Count > 4) { s.Frags.RemoveAt(0); s.FragBase++; }
                            s.Bytes += frag.Length;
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
                    lock (VideoLock) SessionRetry[s.Key] = DateTime.UtcNow.AddSeconds(30);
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
                var stop = new List<VideoSession>();
                lock (VideoLock)
                {
                    var keys = new List<string>(Sessions.Keys);
                    foreach (var k in keys)
                    {
                        var s = Sessions[k];
                        if (s.Dead) { if (s.Subscribers == 0) Sessions.Remove(k); continue; }
                        if (s.Subscribers == 0 && s.IdleSince != DateTime.MinValue && (DateTime.UtcNow - s.IdleSince).TotalSeconds > 15) { Sessions.Remove(k); stop.Add(s); }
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
            lock (VideoLock) foreach (var kv in Encoders) enc[CodecLabel(kv.Key)] = kv.Value;
            return new Dictionary<string, object> { { "status", VideoStatus }, { "ffmpeg", FfmpegPath }, { "encoders", enc }, { "sessions", list } };
        }
    }
}
