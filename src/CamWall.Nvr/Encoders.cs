// CamWall NVR - which video encoders this computer has, how fast they are, and which camera uses which.
//
// The NVR always compresses video to save storage. Preferred order per recorded stream:
//   AV1 hardware (NVENC, QSV, AMF, VAAPI) > HEVC hardware > H.264 hardware > libsvtav1 (only while the CPU probe
//   says it keeps up for the cameras on it) > -c copy (re-encoded to AV1 in the background, see Transcoder).
// At startup every candidate re-encodes a short 1080p30 H.264 clip (and an H.265 one when this ffmpeg can make it)
// with the real recorder arguments: first with software decoding, then with each hardware decoder that suits the
// encoder (NVENC: cuda, d3d11va; QSV: qsv, d3d11va; AMF: d3d11va, dxva2; VA-API: vaapi). The first hardware decoder that works is
// what recordings use ("-hwaccel <name>", never "auto": under a service account "auto" picked a device that couldn't
// be created and ffmpeg crashed); none working means software decoding with hardware encoding. The result (works or
// not, decoder, realtime speed) is stored in data/encoders.json and shown on the Status page. Hardware families have session limits (consumer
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
        public string HwAccel = "";   // the decoder recordings use with this encoder: "cuda", "d3d11va", "qsv"... or "" (software)
        public string DecodeTests = "";   // what the probe tried, e.g. "cuda ok" or "d3d11va failed (...), cuda ok"
        public string RcMode = "";        // VA-API rate control that worked: "QVBR" or "VBR"
        public string RcNote = "";        // why QVBR wasn't used, when it wasn't
        public bool Hardware, Ok;
        public double Speed;      // x realtime at 1080p30 in the probe
        public long ProbeKbps;
        public int InUse;
        public Dictionary<string, object> ToDict()
        {
            return new Dictionary<string, object> { { "name", Name }, { "codec", Codec }, { "family", Family }, { "hardware", Hardware },
                { "ok", Ok }, { "speed", Math.Round(Speed, 2) }, { "probeKbps", ProbeKbps }, { "error", Error }, { "inUse", InUse },
                { "hwaccel", HwAccel }, { "decodeTests", DecodeTests }, { "rcMode", RcMode }, { "rcNote", RcNote } };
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

        // Encoder arguments (after the input), without any -vf: callers put Filter() in front (one filter chain, with
        // the encoder's upload step last) and InputArgs() before -i. gop in seconds; keyframes are forced every gop so
        // segments cut cleanly. rcMode: VA-API rate control to use ("" = what the probe found to work).
        public string Args(string enc, string quality, int capKbps, int gopSec = 2, string rcMode = "")
        {
            string codec = CodecOf(enc), fam = FamilyOf(enc);
            int qi = quality == "Low" ? 0 : quality == "High" ? 2 : 1;
            // The cap is a peak over one second (buffer = 1 s of the cap): with a 2 s buffer VBR encoders (av1_vaapi
            // on Intel, QSV) ran 10-20% over the cap on a busy picture. NVENC, QSV, VA-API, AMF and x264 all take
            // -maxrate/-bufsize as their HRD (VBV) limit; SVT-AV1 has its own (mbr, below).
            string cap = " -maxrate " + capKbps + "k -bufsize " + capKbps + "k";
            string gop = " -force_key_frames \"expr:gte(t,n_forced*" + gopSec + ")\" -g " + (gopSec * 60);
            switch (fam)
            {
                case "nvenc":
                    // NVENC's VBR ends up about 15-20 kbit/s over -maxrate (measured with av1_nvenc at 60-300 kbit/s):
                    // asked for that much less, at most 15% less
                    int cq = codec == "av1" ? new[] { 44, 38, 32 }[qi] : codec == "hevc" ? new[] { 34, 30, 26 }[qi] : new[] { 32, 28, 24 }[qi];
                    int nv = capKbps - (int)Math.Min(capKbps * 0.15, 30);
                    return "-c:v " + enc + " -preset p5 -rc vbr -cq " + cq + " -b:v 0 -maxrate " + nv + "k -bufsize " + nv + "k -bf 0 -forced-idr 1" + gop;
                case "qsv":
                    // av1_qsv has no QVBR on current drivers: capped VBR, the quality setting is folded into the cap
                    return "-c:v " + enc + " -preset medium -b:v " + (capKbps * 7 / 10) + "k" + cap + " -bf 0" + (codec != "av1" ? " -forced_idr 1" : "") + gop;
                case "amf":
                    return "-c:v " + enc + " -quality balanced -rc vbr_peak -b:v " + (capKbps * 7 / 10) + "k" + cap + gop;
                case "vaapi":
                    // QVBR (quality within the cap) where the driver has it; Intel's iHD has no QVBR for AV1 (only
                    // CQP, CBR, VBR, ICQ), so the probe falls back to capped VBR, as CamWall uses for live video
                    if (rcMode.Length == 0) rcMode = RcModeFor(enc);
                    // Capped VBR on Intel (av1_vaapi on the Arc B60) still averaged about 7% over -maxrate on a busy
                    // night picture (320 kbit/s at a 300 cap): asked for 10% less, as for NVENC
                    if (rcMode == "VBR")
                    {
                        int vb = capKbps * 9 / 10;
                        return "-c:v " + enc + " -rc_mode VBR -b:v " + (capKbps * 6 / 10) + "k -maxrate " + vb + "k -bufsize " + vb + "k -bf 0" + gop;
                    }
                    return "-c:v " + enc + " -rc_mode QVBR -global_quality " + (codec == "av1" ? new[] { 160, 128, 96 }[qi] : new[] { 32, 28, 24 }[qi]) +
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

        // Before -i: the encoder's device (VA-API) and the hardware decoder the probe found working with this encoder,
        // or no decoder (software decoding; also when software is asked for: after hardware decoding failed for a
        // recorder, or when the caller has software filters such as drawtext, which can't take GPU frames).
        public string InputArgs(string enc, bool software = false)
        {
            if (FamilyOf(enc) == "copy") return "";
            return DecodeArgs(enc, software ? "" : HwAccelFor(enc));
        }

        // Only the device the encoder needs (VA-API), no hardware decoding.
        public string DeviceArgs(string enc) { return DecodeArgs(enc, ""); }

        string DecodeArgs(string enc, string hw)
        {
            string fam = FamilyOf(enc);
            // VA-API: one named device for both the decoder and the filters (hwupload), like -vaapi_device
            string dev = fam == "vaapi" ? "-init_hw_device vaapi=va:" + VaapiDevice + " -filter_hw_device va " : "";
            if (hw.Length == 0) return dev;
            // VA-API decoding into VA-API encoding: frames stay on the GPU (Filter() passes them through)
            if (fam == "vaapi" && hw == "vaapi") return dev + "-hwaccel vaapi -hwaccel_device va -hwaccel_output_format vaapi ";
            return dev + "-hwaccel " + hw + " ";
        }

        // The -vf for an encoder: the caller's software filters (may be ""), an optional scale to a height, then what
        // the encoder needs last. VA-API: "format=nv12|vaapi,hwupload" uploads software frames and passes frames
        // the VA-API decoder already left on the GPU (also when ffmpeg fell back to software decoding), and
        // scales on the GPU. One chain only: a second -vf would replace the first (a burned-in stamp got lost).
        public static string Filter(string enc, string filters, int scaleH = 0)
        {
            var f = new List<string>();
            if (!string.IsNullOrEmpty(filters)) f.Add(filters);
            if (FamilyOf(enc) == "vaapi")
            {
                f.Add("format=nv12|vaapi,hwupload");
                if (scaleH > 0) f.Add("scale_vaapi=w=-2:h=" + scaleH + ":format=nv12");
            }
            else if (scaleH > 0) f.Add("scale=-2:" + scaleH);
            return f.Count > 0 ? "-vf \"" + string.Join(",", f) + "\" " : "";
        }

        public string HwAccelFor(string enc)
        {
            lock (gate) { var e = All.FirstOrDefault(x => x.Name == enc); return e != null && e.Ok ? e.HwAccel ?? "" : ""; }
        }

        // VA-API rate control the probe found working: "QVBR" or "VBR" (not probed yet: VBR for AV1, else QVBR)
        public string RcModeFor(string enc)
        {
            lock (gate)
            {
                var e = All.FirstOrDefault(x => x.Name == enc);
                if (e != null && e.RcMode.Length > 0) return e.RcMode;
                return CodecOf(enc) == "av1" ? "VBR" : "QVBR";
            }
        }

        // hardware decoders worth trying with an encoder family, best first
        static string[] DecoderCandidates(string fam)
        {
            if (OperatingSystem.IsWindows())
                return fam == "nvenc" ? new[] { "cuda", "d3d11va" } : fam == "qsv" ? new[] { "qsv", "d3d11va" } : fam == "amf" ? new[] { "d3d11va", "dxva2" } : new string[0];
            if (OperatingSystem.IsLinux())
                return fam == "nvenc" ? new[] { "cuda" } : fam == "qsv" ? new[] { "qsv", "vaapi" } : fam == "amf" ? new[] { "vaapi" } : fam == "vaapi" ? new[] { "vaapi" } : new string[0];
            return new string[0];
        }

        // ---- probe
        public void Load(string file, string ffmpegVersion)
        {
            try
            {
                if (!File.Exists(file)) return;
                var d = U.Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(file));
                if (U.S(d, "ffmpeg") != ffmpegVersion) return;
                if (U.L(d, "probeVersion") < ProbeVersion) return;   // older results were tested without the real decoders
                var list = new List<EncoderInfo>();
                foreach (var o in U.A(d, "encoders"))
                {
                    var e = o as Dictionary<string, object>;
                    string name = U.S(e, "name");
                    list.Add(new EncoderInfo { Name = name, Codec = CodecOf(name), Family = FamilyOf(name), Hardware = FamilyOf(name) != "svt",
                        Ok = U.B(e, "ok"), Speed = U.D(e, "speed"), ProbeKbps = U.L(e, "probeKbps"), Error = U.S(e, "error", ""),
                        HwAccel = U.S(e, "hwaccel", ""), DecodeTests = U.S(e, "decodeTests", ""), RcMode = U.S(e, "rcMode", ""), RcNote = U.S(e, "rcNote", "") });
                }
                if (!list.Any(x => x.Ok)) return;   // a result where nothing worked isn't trusted (ffmpeg may not have been able to run)
                lock (gate) { All = list; Probed = true; ProbedUtc = DateTimeOffset.FromUnixTimeMilliseconds(U.L(d, "probedUtc")).UtcDateTime; }
            }
            catch { }
        }

        const int ProbeVersion = 3;   // 3: VA-API rate control fallback and VA-API decoding

        public void Probe(string file)
        {
            var list = new List<EncoderInfo>();
            string dir = Path.Combine(Path.GetTempPath(), "camwall-nvr-probe-" + Environment.ProcessId);
            if (Ff.Ffmpeg != null)
            {
                string encoders = Ff.Run(Ff.Ffmpeg, "-hide_banner -encoders", 15000).Out;
                string hwaccels = Ff.Run(Ff.Ffmpeg, "-hide_banner -hwaccels", 15000).Out;
                try { Directory.CreateDirectory(dir); } catch { }
                string tmp = Path.Combine(dir, "out.mp4");
                // camera-like samples: 2 s of 1080p30 H.264, and H.265 when this ffmpeg can make it
                var samples = new List<string>();
                foreach (var s in new[] { new[] { "libx264", "h264.mp4" }, new[] { "libx265", "h265.mp4" } })
                {
                    if (!encoders.Contains(" " + s[0] + " ")) continue;
                    string f = Path.Combine(dir, s[1]);
                    var r = Ff.Run(Ff.Ffmpeg, "-hide_banner -nostdin -loglevel error -f lavfi -i testsrc2=size=1920x1080:rate=30 -frames:v 60 -an -c:v " + s[0] +
                                   " -preset ultrafast -pix_fmt yuv420p -g 30" + (s[0] == "libx265" ? " -x265-params log-level=error" : "") + " -y " + Ff.Q(f), 60000);
                    if (r.Exit == 0 && File.Exists(f) && new FileInfo(f).Length > 1000) samples.Add(f);
                }
                // no software H.264 encoder: the test picture itself (decoders can't be tested then)
                string input = samples.Count > 0 ? "-i " + Ff.Q(samples[0]) : "-f lavfi -i testsrc2=size=1920x1080:rate=30";
                foreach (var name in Order)
                {
                    var e = new EncoderInfo { Name = name, Codec = CodecOf(name), Family = FamilyOf(name), Hardware = FamilyOf(name) != "svt" };
                    list.Add(e);
                    if (!encoders.Contains(" " + name + " ")) { e.Error = "not in this ffmpeg build"; continue; }
                    if (e.Family == "vaapi" && !File.Exists(VaapiDevice)) { e.Error = "no " + VaapiDevice; continue; }
                    // 2 s of 1080p30 through the real recorder arguments, software decoding first
                    string pre = DecodeArgs(name, "");
                    long ms = 0; string err = null;
                    bool works = false;
                    // VA-API: QVBR, else capped VBR (drivers differ per codec: iHD has no QVBR for AV1)
                    foreach (var rc in e.Family == "vaapi" ? new[] { "QVBR", "VBR" } : new[] { "" })
                    {
                        string err1;
                        if (TryEncode(pre, input, name, rc, tmp, out ms, out err1)) { works = true; e.RcMode = rc; break; }
                        if (err == null) err = err1;
                        if (rc == "QVBR") e.RcNote = "QVBR: " + err1;
                    }
                    if (!works) { e.Error = err; continue; }
                    if (e.RcMode != "VBR") e.RcNote = "";
                    e.Ok = true;
                    e.Speed = 2000.0 / Math.Max(1, ms); e.ProbeKbps = new FileInfo(tmp).Length * 8 / 2000;
                    // then the hardware decoders, on every sample: the first that works is what recordings use
                    var tests = new List<string>();
                    if (samples.Count > 0)
                        foreach (var hw in DecoderCandidates(e.Family))
                        {
                            if (!System.Text.RegularExpressions.Regex.IsMatch(hwaccels, @"(?m)^\s*" + hw + @"\s*$")) continue;
                            bool ok = true; long hms = 0;
                            foreach (var smp in samples)
                            {
                                long m1;
                                if (!TryEncode(DecodeArgs(name, hw), "-i " + Ff.Q(smp), name, e.RcMode, tmp, out m1, out err)) { ok = false; break; }
                                if (smp == samples[0]) hms = m1;
                            }
                            tests.Add(hw + (ok ? " ok" : " failed (" + err + ")"));
                            if (ok) { e.HwAccel = hw; e.Speed = 2000.0 / Math.Max(1, hms); e.ProbeKbps = new FileInfo(tmp).Length * 8 / 2000; break; }
                        }
                    e.DecodeTests = string.Join(", ", tests);
                }
                try { Directory.Delete(dir, true); } catch { }
            }
            lock (gate) { All = list; Probed = true; ProbedUtc = DateTime.UtcNow; }
            Log("encoders: " + string.Join(", ", list.Where(x => x.Ok).Select(x => x.Name + " " + x.Speed.ToString("0.0") + "x" +
                (x.HwAccel.Length > 0 ? " (decoding: " + x.HwAccel + ")" : " (decoding: software" + (x.DecodeTests.Length > 0 ? "; " + x.DecodeTests : "") + ")") +
                (x.RcMode == "VBR" ? " (VBR; " + x.RcNote + ")" : ""))) +
                (list.Any(x => x.Ok) ? "" : "none work: recording copies the camera stream") +
                // why the others failed: ffmpeg's telling line (VA-API only counts on Linux, where it exists)
                string.Concat(list.Where(x => !x.Ok && x.Error.Length > 0 && x.Error != "not in this ffmpeg build" && (x.Family != "vaapi" || OperatingSystem.IsLinux()))
                    .Select(x => "; " + x.Name + " failed: " + x.Error)));
            // nothing worked (or ffmpeg couldn't run): not cached, so the next start tests again
            if (list.Any(x => x.Ok) && Ff.StartError.Length == 0) try
            {
                File.WriteAllText(file, U.Json.Serialize(new Dictionary<string, object> { { "probeVersion", ProbeVersion },
                    { "ffmpeg", Ff.Version }, { "probedUtc", Crypto.NowMs() }, { "encoders", list.Select(x => (object)x.ToDict()).ToList() } }));
            }
            catch { }
        }

        // One test encode (60 frames); false with ffmpeg's first telling error line (or how it ended) when it fails.
        bool TryEncode(string pre, string input, string enc, string rcMode, string tmp, out long ms, out string err)
        {
            try { File.Delete(tmp); } catch { }
            var r = Ff.Run(Ff.Ffmpeg, "-hide_banner -nostdin -loglevel error " + pre + input + " -frames:v 60 -an " + Filter(enc, "") + Args(enc, "Normal", 1300, 2, rcMode) + " -y " + Ff.Q(tmp), 60000);
            ms = r.Ms; err = null;
            if (r.Exit == 0 && File.Exists(tmp) && new FileInfo(tmp).Length > 1000) return true;
            string last = Ff.FirstError(r.Err, enc);
            err = r.TimedOut ? "timed out" : (last.Length > 0 ? last : "") + (r.Exit != 0 ? (last.Length > 0 ? "; " : "") + "exit code " + Ff.ExitText(r.Exit) : "");
            if (err.Length == 0) err = "no output";
            return false;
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

        // stable: always the same encoder for this codec (the first working one), not the least busy: segments of one
        // playback timeline must share one init (same encoder, same settings).
        public string BestFor(string codec, bool stable = false)
        {
            lock (gate)
            {
                var hw = stable ? All.FirstOrDefault(x => x.Ok && x.Codec == codec && x.Hardware)
                                : All.Where(x => x.Ok && x.Codec == codec && x.Hardware).OrderBy(x => Used(x.Family) / (double)Limit(x.Family)).FirstOrDefault();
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
