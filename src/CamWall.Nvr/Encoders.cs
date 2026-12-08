// CamWall NVR - which video encoders this computer has, how fast they are, and which camera uses which.
//
// The NVR always compresses video to save storage. Preferred order per recorded stream:
//   AV1 hardware (NVENC, QSV, AMF, VAAPI) > HEVC hardware > H.264 hardware > libsvtav1 (only while the CPU probe
//   says it keeps up for the cameras on it) > -c copy (re-encoded to AV1 in the background, see Transcoder).
// At startup every candidate does a short lavfi test encode at 1080p30; the result (works or not, realtime speed)
// is stored in data/encoders.json and shown on the Status page. Hardware families have session limits (consumer
// NVIDIA cards allow about 8 NVENC sessions), so cameras are spread across families with room left.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace CamWall.Nvr
{
    public class EncoderInfo
    {
        public string Name, Codec, Family, Error = "";
        public bool Hardware, Ok;
        public double Speed;      // x realtime at 1080p30 in the probe
        public long ProbeKbps;
        public int InUse;
        public Dictionary<string, object> ToDict()
        {
            return new Dictionary<string, object> { { "name", Name }, { "codec", Codec }, { "family", Family }, { "hardware", Hardware },
                { "ok", Ok }, { "speed", Math.Round(Speed, 2) }, { "probeKbps", ProbeKbps }, { "error", Error }, { "inUse", InUse } };
        }
    }

    public class EncoderPool
    {
        public static readonly string[] Order = {
            "av1_nvenc", "av1_qsv", "av1_amf", "av1_vaapi",
            "hevc_nvenc", "hevc_qsv", "hevc_amf", "hevc_vaapi",
            "h264_nvenc", "h264_qsv", "h264_amf", "h264_vaapi",
            "libsvtav1" };

        readonly object gate = new object();
        public List<EncoderInfo> All = new List<EncoderInfo>();
        public bool Probed;
        public DateTime ProbedUtc = DateTime.MinValue;
        public string VaapiDevice = "/dev/dri/renderD128";
        public Dictionary<string, int> SessionLimit = new Dictionary<string, int> { { "nvenc", 8 }, { "qsv", 16 }, { "amf", 8 }, { "vaapi", 16 } };
        readonly Dictionary<string, int> familyUse = new Dictionary<string, int>();
        double svtLoad;
        public Action<string> Log = delegate { };

        public static string FamilyOf(string enc)
        {
            if (enc == null || enc == "copy") return "copy";
            if (enc.EndsWith("_nvenc")) return "nvenc";
            if (enc.EndsWith("_qsv")) return "qsv";
            if (enc.EndsWith("_amf")) return "amf";
            if (enc.EndsWith("_vaapi")) return "vaapi";
            if (enc == "libsvtav1") return "svt";
            if (enc == "libx264") return "x264";
            return "other";
        }
        public static string CodecOf(string enc)
        {
            if (enc == null || enc == "copy") return "copy";
            if (enc.StartsWith("av1") || enc == "libsvtav1") return "av1";
            if (enc.StartsWith("hevc") || enc == "libx265") return "hevc";
            return "h264";
        }

        // Bitrate cap in kbit/s: about 1.3 Mbit/s for 1080p main and 0.3 Mbit/s for a sub-stream in AV1 at Normal.
        public static int CapKbps(string role, int w, int h, string quality, string codec, int overrideKbps)
        {
            if (overrideKbps > 0) return overrideKbps;
            double px = w * (double)h;
            bool sub = role == "Sub" ? (px == 0 || px < 1280 * 720) : (px > 0 && px < 960 * 540);
            double k = sub ? 300 : 1300 * (px > 0 ? Math.Max(0.5, Math.Min(4.0, px / (1920.0 * 1080))) : 1);
            k *= quality == "Low" ? 0.6 : quality == "High" ? 1.8 : 1.0;
            k *= codec == "hevc" ? 1.4 : codec == "h264" ? 2.0 : 1.0;
            return (int)Math.Round(k);
        }

        // Encoder arguments (after the input). gop in seconds; keyframes are forced every gop so segments cut cleanly.
        public string Args(string enc, string quality, int capKbps, int gopSec = 2)
        {
            string codec = CodecOf(enc), fam = FamilyOf(enc);
            int qi = quality == "Low" ? 0 : quality == "High" ? 2 : 1;
            string cap = " -maxrate " + capKbps + "k -bufsize " + (capKbps * 2) + "k";
            string gop = " -force_key_frames \"expr:gte(t,n_forced*" + gopSec + ")\" -g " + (gopSec * 60);
            switch (fam)
            {
                case "nvenc":
                    int cq = codec == "av1" ? new[] { 44, 38, 32 }[qi] : codec == "hevc" ? new[] { 34, 30, 26 }[qi] : new[] { 32, 28, 24 }[qi];
                    return "-c:v " + enc + " -preset p5 -rc vbr -cq " + cq + " -b:v 0" + cap + " -bf 0 -forced-idr 1" + gop;
                case "qsv":
                    // av1_qsv has no QVBR on current drivers: capped VBR, the quality setting is folded into the cap
                    return "-c:v " + enc + " -preset medium -b:v " + (capKbps * 7 / 10) + "k" + cap + " -bf 0" + (codec != "av1" ? " -forced_idr 1" : "") + gop;
                case "amf":
                    return "-c:v " + enc + " -quality balanced -rc vbr_peak -b:v " + (capKbps * 7 / 10) + "k" + cap + gop;
                case "vaapi":
                    return "-vf format=nv12,hwupload -c:v " + enc + " -rc_mode QVBR -global_quality " + (codec == "av1" ? new[] { 160, 128, 96 }[qi] : new[] { 32, 28, 24 }[qi]) +
                           " -b:v " + (capKbps * 7 / 10) + "k" + cap + " -bf 0" + gop;
                case "svt":
                    // capped CRF: SVT-AV1 enforces mbr only with its temporal filter (TPL), which low-delay
                    // (pred-struct=1) turns off, so the cap was ignored there. Random access with no lookahead and
                    // mini-GOPs of 8 keeps the cap and adds well under a second. Capped CRF overshoots mbr by up to
                    // about 35% with keyframes every 2 s, so it is asked for 70% of the cap.
                    return "-c:v libsvtav1 -preset 10 -crf " + new[] { 44, 38, 32 }[qi] + " -svtav1-params mbr=" + (capKbps * 7 / 10) + ":lookahead=0:hierarchical-levels=3" + gop;
                case "x264":
                    return "-c:v libx264 -preset veryfast -tune zerolatency -crf " + new[] { 30, 26, 22 }[qi] + cap + " -bf 0" + gop;
            }
            return "-c:v copy";
        }

        // Before -i: hardware decoding where it helps the chosen encoder.
        public string InputArgs(string enc)
        {
            string fam = FamilyOf(enc);
            if (fam == "vaapi") return "-vaapi_device " + VaapiDevice + " ";
            if (fam == "copy") return "";
            return "-hwaccel auto ";
        }

        // ---- probe
        public void Load(string file, string ffmpegVersion)
        {
            try
            {
                if (!File.Exists(file)) return;
                var d = U.Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(file));
                if (U.S(d, "ffmpeg") != ffmpegVersion) return;
                var list = new List<EncoderInfo>();
                foreach (var o in U.A(d, "encoders"))
                {
                    var e = o as Dictionary<string, object>;
                    string name = U.S(e, "name");
                    list.Add(new EncoderInfo { Name = name, Codec = CodecOf(name), Family = FamilyOf(name), Hardware = FamilyOf(name) != "svt",
                        Ok = U.B(e, "ok"), Speed = U.D(e, "speed"), ProbeKbps = U.L(e, "probeKbps"), Error = U.S(e, "error", "") });
                }
                if (!list.Any(x => x.Ok)) return;   // a result where nothing worked isn't trusted (ffmpeg may not have been able to run)
                lock (gate) { All = list; Probed = true; ProbedUtc = DateTimeOffset.FromUnixTimeMilliseconds(U.L(d, "probedUtc")).UtcDateTime; }
            }
            catch { }
        }

        public void Probe(string file)
        {
            var list = new List<EncoderInfo>();
            if (Ff.Ffmpeg != null)
            {
                string encoders = Ff.Run(Ff.Ffmpeg, "-hide_banner -encoders", 15000).Out;
                string tmp = Path.Combine(Path.GetTempPath(), "camwall-nvr-probe-" + Environment.ProcessId + ".mp4");
                foreach (var name in Order)
                {
                    var e = new EncoderInfo { Name = name, Codec = CodecOf(name), Family = FamilyOf(name), Hardware = FamilyOf(name) != "svt" };
                    list.Add(e);
                    if (!encoders.Contains(" " + name + " ")) { e.Error = "not in this ffmpeg build"; continue; }
                    if (e.Family == "vaapi" && !File.Exists(VaapiDevice)) { e.Error = "no " + VaapiDevice; continue; }
                    // 2 s of 1080p30 through the real recorder arguments
                    string args = "-hide_banner -nostdin -loglevel error " + InputArgs(name).Replace("-hwaccel auto ", "") +
                                  "-f lavfi -i testsrc2=size=1920x1080:rate=30 -frames:v 60 -an " + Args(name, "Normal", 1300) + " -y " + Ff.Q(tmp);
                    var r = Ff.Run(Ff.Ffmpeg, args, 60000);
                    e.Ok = r.Exit == 0 && File.Exists(tmp) && new FileInfo(tmp).Length > 1000;
                    if (e.Ok) { e.Speed = 2000.0 / Math.Max(1, r.Ms); e.ProbeKbps = new FileInfo(tmp).Length * 8 / 2000; }
                    else e.Error = r.TimedOut ? "timed out" : Ff.LastLine(r.Err);
                    try { File.Delete(tmp); } catch { }
                }
            }
            lock (gate) { All = list; Probed = true; ProbedUtc = DateTime.UtcNow; }
            Log("encoders: " + string.Join(", ", list.Where(x => x.Ok).Select(x => x.Name + " " + x.Speed.ToString("0.0") + "x")) +
                (list.Any(x => x.Ok) ? "" : "none work: recording copies the camera stream"));
            // nothing worked (or ffmpeg couldn't run): not cached, so the next start tests again
            if (list.Any(x => x.Ok) && Ff.StartError.Length == 0) try
            {
                File.WriteAllText(file, U.Json.Serialize(new Dictionary<string, object> {
                    { "ffmpeg", Ff.Version }, { "probedUtc", Crypto.NowMs() }, { "encoders", list.Select(x => (object)x.ToDict()).ToList() } }));
            }
            catch { }
        }

        public List<object> Snapshot() { lock (gate) return All.Select(x => (object)x.ToDict()).ToList(); }

        // ---- assignment. load: this stream's share of 1080p30 (1.0 = one 1080p30 camera).
        // preferred: "auto", a specific encoder name, or "copy".
        public string Acquire(string preferred, double load, ICollection<string> exclude)
        {
            lock (gate)
            {
                if (preferred == "copy") return "copy";
                var ok = All.Where(x => x.Ok && (exclude == null || !exclude.Contains(x.Name))).ToList();
                if (!string.IsNullOrEmpty(preferred) && preferred != "auto")
                {
                    var p = ok.FirstOrDefault(x => x.Name == preferred);
                    if (p != null && HasRoom(p, load)) return Take(p, load);
                }
                foreach (var tier in new[] { "av1", "hevc", "h264" })
                {
                    // spread across hardware families with room: lowest fraction of sessions used first
                    var cands = ok.Where(x => x.Hardware && x.Codec == tier && HasRoom(x, load))
                                  .OrderBy(x => Used(x.Family) / (double)Limit(x.Family)).ThenBy(x => Array.IndexOf(Order, x.Name)).ToList();
                    if (cands.Count > 0) return Take(cands[0], load);
                }
                var svt = ok.FirstOrDefault(x => x.Name == "libsvtav1");
                if (svt != null && HasRoom(svt, load)) return Take(svt, load);
                return "copy";
            }
        }

        public void Release(string enc, double load)
        {
            lock (gate)
            {
                var e = All.FirstOrDefault(x => x.Name == enc);
                if (e == null) return;
                e.InUse = Math.Max(0, e.InUse - 1);
                if (e.Family == "svt") svtLoad = Math.Max(0, svtLoad - load);
                else familyUse[e.Family] = Math.Max(0, Used(e.Family) - 1);
            }
        }

        // The best AV1 encoder for background work (re-encoding copied segments), leaving live recording its room.
        public string BestAv1ForBackground()
        {
            lock (gate)
            {
                var hw = All.Where(x => x.Ok && x.Codec == "av1" && x.Hardware && Used(x.Family) < Limit(x.Family)).OrderBy(x => Used(x.Family) / (double)Limit(x.Family)).FirstOrDefault();
                if (hw != null) return hw.Name;
                var svt = All.FirstOrDefault(x => x.Ok && x.Name == "libsvtav1");
                return svt != null ? svt.Name : null;
            }
        }

        public string BestFor(string codec)
        {
            lock (gate)
            {
                var hw = All.Where(x => x.Ok && x.Codec == codec && x.Hardware).OrderBy(x => Used(x.Family) / (double)Limit(x.Family)).FirstOrDefault();
                if (hw != null) return hw.Name;
                if (codec == "av1") { var s = All.FirstOrDefault(x => x.Ok && x.Name == "libsvtav1"); if (s != null) return s.Name; }
                return codec == "h264" ? "libx264" : null;
            }
        }

        bool HasRoom(EncoderInfo e, double load)
        {
            // the CPU encoder only while the probe says it keeps up, with a margin for real camera content
            if (e.Family == "svt") return svtLoad + load <= e.Speed * 0.5;
            return Used(e.Family) < Limit(e.Family);
        }
        string Take(EncoderInfo e, double load)
        {
            e.InUse++;
            if (e.Family == "svt") svtLoad += load; else familyUse[e.Family] = Used(e.Family) + 1;
            return e.Name;
        }
        int Used(string fam) { int n; return familyUse.TryGetValue(fam, out n) ? n : 0; }
        int Limit(string fam) { int n; return SessionLimit.TryGetValue(fam, out n) ? Math.Max(1, n) : 8; }
    }
}
