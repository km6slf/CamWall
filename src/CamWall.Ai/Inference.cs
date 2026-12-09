// CamWall AI - the detector interface and the YOLOX model format shared by the backends.
//
// IInferenceBackend is chosen once at startup (MemryX MX3 when the shim, the runtime and a compiled DFP are present,
// else ONNX Runtime with the best execution provider it has, else CPU) and shown on the Hardware page.
// Other model kinds (pose, attributes, re-identification, CLIP, faces) get their own interfaces in later milestones;
// IPoseSource in Profiles.cs is the first of them (PoseService in Pose.cs, RTMPose).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace CamWall.Ai
{
    public struct Detection
    {
        public Box Box;          // normalised to the analysed picture (0..1)
        public string Label;     // person, car, truck, bicycle, motorcycle, bag, dog
        public float Score;
        public int ClassId;      // COCO class id
    }

    public interface IInferenceBackend : IDisposable
    {
        string Name { get; }          // "MemryX MX3", "ONNX Runtime (CPU)", ...
        string Device { get; }        // what it runs on, for the Hardware page
        string Model { get; }         // model file in use
        int InputWidth { get; }
        int InputHeight { get; }
        int Workers { get; }          // how many frames it can usefully work on at once
        // bgr: BGR24 picture of w x h, no larger than the input size; it is placed top-left and padded (YOLOX letterbox).
        List<Detection> Detect(byte[] bgr, int w, int h, int worker);
    }

    // YOLOX (Apache-2.0, Megvii): input 1x3xHxW float BGR 0..255, letterboxed top-left with grey 114; output
    // 1xNx85 = (cx, cy, log w, log h) per grid cell + objectness + 80 COCO class scores, decoded here.
    public static class Yolox
    {
        public static float ConfThreshold = 0.30f, NmsIou = 0.45f;

        // COCO ids kept, and the label they get. Bags are merged; buses count as trucks.
        static readonly Dictionary<int, string> Keep = new Dictionary<int, string> {
            { 0, "person" }, { 1, "bicycle" }, { 2, "car" }, { 3, "motorcycle" }, { 5, "truck" }, { 7, "truck" },
            { 16, "dog" }, { 24, "bag" }, { 26, "bag" }, { 28, "bag" } };

        // Fill a CHW float tensor (3 x inH x inW) from the BGR picture.
        public static void ToChw(byte[] bgr, int w, int h, float[] dst, int inW, int inH)
        {
            int plane = inW * inH;
            for (int i = 0; i < dst.Length; i++) dst[i] = 114f;
            for (int y = 0; y < h && y < inH; y++)
            {
                int src = y * w * 3, row = y * inW;
                for (int x = 0; x < w && x < inW; x++)
                {
                    int s = src + x * 3, d = row + x;
                    dst[d] = bgr[s]; dst[plane + d] = bgr[s + 1]; dst[2 * plane + d] = bgr[s + 2];
                }
            }
        }

        // Fill an HWC float tensor (inH x inW x 3), the layout the MemryX runtime uses.
        public static void ToHwc(byte[] bgr, int w, int h, float[] dst, int inW, int inH)
        {
            for (int i = 0; i < dst.Length; i++) dst[i] = 114f;
            for (int y = 0; y < h && y < inH; y++)
            {
                int src = y * w * 3, d = y * inW * 3;
                for (int x = 0; x < w * 3 && x < inW * 3; x++) dst[d + x] = bgr[src + x];
            }
        }

        // raw: N x (5 + classes) as the model emits it. decoded = true when the model already applied grids and exp.
        public static List<Detection> Decode(float[] raw, int n, int stride, int inW, int inH, int picW, int picH, bool decoded)
        {
            var cand = new List<Detection>();
            int[] strides = { 8, 16, 32 };
            int idx = 0;
            foreach (int s in strides)
            {
                int gw = inW / s, gh = inH / s;
                for (int gy = 0; gy < gh; gy++)
                    for (int gx = 0; gx < gw; gx++, idx++)
                    {
                        if (idx >= n) break;
                        int o = idx * stride;
                        float obj = raw[o + 4];
                        if (obj < ConfThreshold) continue;
                        int best = -1; float bestScore = 0;
                        for (int c = 0; c < stride - 5; c++)
                        {
                            if (!Keep.ContainsKey(c)) continue;
                            float sc = raw[o + 5 + c] * obj;
                            if (sc > bestScore) { bestScore = sc; best = c; }
                        }
                        if (best < 0 || bestScore < ConfThreshold) continue;
                        double cx, cy, bw, bh;
                        if (decoded) { cx = raw[o]; cy = raw[o + 1]; bw = raw[o + 2]; bh = raw[o + 3]; }
                        else
                        {
                            cx = (raw[o] + gx) * s; cy = (raw[o + 1] + gy) * s;
                            bw = Math.Exp(Math.Min(raw[o + 2], 10f)) * s; bh = Math.Exp(Math.Min(raw[o + 3], 10f)) * s;
                        }
                        var b = new Box((cx - bw / 2) / picW, (cy - bh / 2) / picH, (cx + bw / 2) / picW, (cy + bh / 2) / picH);
                        b = new Box(Clamp(b.X1), Clamp(b.Y1), Clamp(b.X2), Clamp(b.Y2));
                        if (b.W <= 0.002 || b.H <= 0.002) continue;
                        cand.Add(new Detection { Box = b, ClassId = best, Label = Keep[best], Score = bestScore });
                    }
            }
            return Nms(cand, NmsIou);
        }

        static double Clamp(double v) { return v < 0 ? 0 : v > 1 ? 1 : v; }

        // Per-label non-maximum suppression.
        public static List<Detection> Nms(List<Detection> c, float iou)
        {
            c.Sort((a, b) => b.Score.CompareTo(a.Score));
            var keep = new List<Detection>();
            var dead = new bool[c.Count];
            for (int i = 0; i < c.Count; i++)
            {
                if (dead[i]) continue;
                keep.Add(c[i]);
                for (int j = i + 1; j < c.Count; j++)
                    if (!dead[j] && c[j].Label == c[i].Label && Box.IoU(c[i].Box, c[j].Box) > iou) dead[j] = true;
            }
            return keep;
        }
    }

    // Finds model files: CAMWALL_AI_MODELS, then <home>/models (admin uploads), then <program>/models (shipped).
    public static class Models
    {
        public static List<string> Dirs = new List<string>();

        public static void Init(string home, string appDir)
        {
            string env = Environment.GetEnvironmentVariable("CAMWALL_AI_MODELS");
            if (!string.IsNullOrEmpty(env)) Dirs.Add(env);
            Dirs.Add(Path.Combine(home, "models"));
            Dirs.Add(Path.Combine(appDir, "models"));
            // a build folder (src/CamWall.Ai/bin/Release/net10.0): the project's own models folder too, for models
            // fetched after the build (the build copies them only when it runs)
            string src = SourceModels(appDir);
            if (src != null && !Dirs.Contains(src)) Dirs.Add(src);
        }

        // src/CamWall.Ai/models above a build folder, or null
        internal static string SourceModels(string appDir)
        {
            try
            {
                var d = new DirectoryInfo(appDir);
                for (int i = 0; i < 6 && d != null; i++, d = d.Parent)
                {
                    if (File.Exists(Path.Combine(d.FullName, "CamWall.Ai.csproj"))) return Path.Combine(d.FullName, "models");
                    string p = Path.Combine(d.FullName, "src", "CamWall.Ai");
                    if (File.Exists(Path.Combine(p, "CamWall.Ai.csproj"))) return Path.Combine(p, "models");
                }
            }
            catch { }
            return null;
        }

        // for "model missing" messages: what to do, and where CamWall AI looked
        public static string Help
        {
            get { return "run tools/get-models, and rebuild CamWall AI after get-models (looked in " + string.Join(", ", Dirs) + ")"; }
        }

        public static string Find(string relative)
        {
            foreach (var d in Dirs) { string f = Path.Combine(d, relative); if (File.Exists(f)) return f; }
            return null;
        }
    }

    public static class Backends
    {
        public const string DetPoseDfp = "yolox_s_rtmpose_s.dfp";

        // choice: auto | memryx | onnx | onnx-cpu. poseChoice (config "pose"): when it lets pose run on the MemryX module
        // (auto, memryx) and the combined DFP is there, the detector opens that one (YOLOX = model 0, RTMPose = model 1).
        // Opening the MemryX module can hang in the driver (seen after a process died while holding it in direct mode):
        // give it 30 s to open and detect one test frame (env CAMWALL_AI_MX_OPEN_S), then fall back to ONNX Runtime instead of never starting.
        // A late open is closed again so the module is free for the next start.
        static MemryXBackend OpenWithin(Func<MemryXBackend> open, Action<string> log)
        {
            int secs = 30; int v;
            if (int.TryParse(Environment.GetEnvironmentVariable("CAMWALL_AI_MX_OPEN_S"), out v) && v > 0) secs = v;
            MemryXBackend result = null; Exception error = null; bool abandoned = false; var gate = new object();
            var t = new System.Threading.Thread(() =>
            {
                MemryXBackend b = null; Exception e2 = null;
                try
                {
                    b = open();
                    // a module stuck from an earlier crash opens fine and then never answers: try one blank frame
                    try { b.Detect(new byte[640 * 352 * 3], 640, 352, 0); }
                    catch (Exception e) { try { b.Dispose(); } catch { } b = null; throw new Exception("the module opened but did not detect a test frame (" + e.Message + "); it may need a reset: restart the MemryX service as administrator, or restart the computer"); }
                }
                catch (Exception e) { e2 = e; }
                lock (gate)
                {
                    if (abandoned) { if (b != null) { log("backend: the MemryX module answered late; closing it"); try { b.Dispose(); } catch { } } return; }
                    result = b; error = e2;
                }
            }) { IsBackground = true, Name = "memryx open" };
            t.Start();
            if (!t.Join(TimeSpan.FromSeconds(secs)))
            {
                lock (gate)
                {
                    if (result == null && error == null)
                    {
                        abandoned = true;
                        throw new TimeoutException("the module did not answer within " + secs + " s (it may need a reset: restart the MemryX service as administrator, or restart the computer)");
                    }
                }
            }
            if (error != null) throw error;
            return result;
        }

        public static IInferenceBackend Create(string choice, Action<string> log, List<string> notes, string poseChoice = "off")
        {
            choice = (choice ?? "auto").ToLowerInvariant();
            poseChoice = (poseChoice ?? "auto").ToLowerInvariant();
            if (choice == "auto" || choice == "memryx")
            {
                string dfp = Models.Find(Path.Combine("memryx", "yolox_s.dfp"));
                string combined = Models.Find(Path.Combine("memryx", DetPoseDfp));
                string why;
                bool hung = false;
                if (dfp == null && combined == null) notes.Add("MemryX: no compiled model (models/memryx/yolox_s.dfp)");
                else if (!MemryXBackend.ShimAvailable(out why)) notes.Add("MemryX: " + why);
                else
                {
                    if (combined != null && (poseChoice == "auto" || poseChoice == "memryx"))
                    {
                        string pre = Models.Find(Path.Combine("memryx", "yolox_s_pre.onnx")), post = Models.Find(Path.Combine("memryx", "yolox_s_post.onnx"));
                        if (MemryXBackend.ShimVersion < 2) notes.Add("MemryX: " + DetPoseDfp + " needs memx_shim 2 (rebuild native/memx-shim); using yolox_s.dfp");
                        else if (pre == null || post == null) notes.Add("MemryX: " + DetPoseDfp + " needs memryx/yolox_s_pre.onnx and yolox_s_post.onnx");
                        else
                            try { var b = OpenWithin(() => new MemryXBackend(combined, log, pre, post), log); notes.Add("MemryX: ready (detector and pose model in " + DetPoseDfp + ")"); return b; }
                            catch (Exception e) { notes.Add("MemryX: " + DetPoseDfp + ": " + e.Message); log("backend: MemryX " + DetPoseDfp + " failed: " + e.Message); hung = e is TimeoutException; }
                    }
                }
                // a module that didn't answer won't answer the second model either: don't wait another 30 s for it
                if (hung) notes.Add("MemryX: not tried again with yolox_s.dfp (the module did not answer)");
                else if (dfp != null && MemryXBackend.ShimVersion > 0)
                {
                    try { var b = OpenWithin(() => new MemryXBackend(dfp, log), log); notes.Add("MemryX: ready"); return b; }
                    catch (Exception e) { notes.Add("MemryX: " + e.Message); log("backend: MemryX failed: " + e.Message); }
                }
                if (choice == "memryx") log("backend: MemryX was requested but is not usable; falling back to ONNX Runtime");
            }
            string onnx = Models.Find("yolox_s.onnx");
            if (onnx == null) { notes.Add("ONNX: no model (models/yolox_s.onnx); " + Models.Help); return null; }
            try { return new OnnxBackend(onnx, choice != "onnx-cpu", log); }
            catch (Exception e) when (choice != "onnx-cpu")
            {
                // the GPU session failed (Gpu.cs): the CPU still works
                notes.Add("ONNX on the GPU: " + e.Message + "; using the CPU"); log("backend: ONNX Runtime on the GPU failed (" + e.Message + "), trying the CPU");
                Gpus.Failed("detector", e.Message);
                try { return new OnnxBackend(onnx, false, log); }
                catch (Exception e2) { notes.Add("ONNX: " + e2.Message); log("backend: ONNX Runtime failed: " + e2.Message); return null; }
            }
            catch (Exception e) { notes.Add("ONNX: " + e.Message); log("backend: ONNX Runtime failed: " + e.Message); return null; }
        }
    }
}
