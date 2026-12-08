// CamWall AI - body pose: RTMPose-S (MMPose, Apache-2.0), top-down, 17 COCO keypoints per tracked person.
//
// Model: rtmpose-s_simcc-body7_pt-body7_420e-256x192 (models/rtmpose_s.onnx, see models/README.md). Input 1x3x256x192
// RGB, normalised with ImageNet mean/std, from a crop around the person's box (padded 1.25x, widened or heightened to
// 3:4); outputs simcc_x 17x384 and simcc_y 17x512, one score per half pixel of the crop. The keypoint is the best
// bin / 2 and its score the lower of the two maxima (MMPose's get_simcc_maximum).
//
// Where it runs, config.json "pose" (or CAMWALL_AI_POSE): auto | memryx | onnx | onnx-cpu | off (default auto).
//   memryx    the RTMPose body (backbone + final conv) is model 1 of models/memryx/yolox_s_rtmpose_s.dfp, compiled
//             together with the detector so both share the MX3; its SimCC head (memryx/rtmpose_s_post.onnx: GAU
//             attention, which the MX3 does not run) runs on the CPU.
//   onnx      models/rtmpose_s.onnx on ONNX Runtime with the detector's choice of execution provider (CUDA, DirectML,
//             OpenVINO, CoreML, else CPU); all the people of a frame go in one batch.
//   onnx-cpu  the same, CPU only.
//   auto      memryx when the detector opened the combined DFP, else onnx.
// When the model is missing or fails to load, Available stays false: the pose rules stay off and the Hardware page
// says why.
//
// What gets a pose (never on the detector's thread; one worker of its own, the newest frame per camera, older ones
// dropped): people tracked on cameras whose profile has a pose rule on (aggression, ring forming, fallen person), at
// most MaxPeople (6) a frame, none under MinHeightPx (40 px) tall in the analysed picture. Aggression needs every
// analysed frame (wrist speed); otherwise a camera gets poses once a second. When more people are in view, those
// close to someone else come first (aggression), then the ones whose pose is oldest. At scheduler level 2 (the
// detector is overloaded) poses pause.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace CamWall.Ai
{
    // One person's crop: the model input and where the crop sits in the picture (pixels).
    public class PoseCrop
    {
        public float[] Chw = new float[3 * RtmPose.InH * RtmPose.InW];
        public double Cx, Cy, Sw, Sh;
    }

    public interface IPoseModel : IDisposable
    {
        string Name { get; }       // "MemryX MX3", "ONNX Runtime (DirectML)", ...
        string Device { get; }
        string Model { get; }
        // SimCC outputs for each crop: x (17 x 384) and y (17 x 512), filled in place.
        void Run(List<PoseCrop> crops, List<float[]> simX, List<float[]> simY);
    }

    public static class RtmPose
    {
        public const int InW = 192, InH = 256, K = 17, BinsX = InW * 2, BinsY = InH * 2;
        public const string OnnxFile = "rtmpose_s.onnx", HeadFile = "rtmpose_s_post.onnx";
        const double Padding = 1.25;
        static readonly float[] Mean = { 123.675f, 116.28f, 103.53f }, Std = { 58.395f, 57.12f, 57.375f };

        // COCO-17 skeleton (pairs of keypoint indices), for drawing.
        public static readonly int[] Skeleton = { 15, 13, 13, 11, 16, 14, 14, 12, 11, 12, 5, 11, 6, 12, 5, 6, 5, 7, 6, 8, 7, 9, 8, 10, 1, 2, 0, 1, 0, 2, 1, 3, 2, 4, 3, 5, 4, 6 };

        // Crop around a normalised box of a BGR picture into c (RGB, normalised, 3 x 256 x 192). Outside the picture: 0
        // before normalisation, as MMPose's warpAffine pads.
        public static void Prepare(byte[] bgr, int w, int h, Box b, PoseCrop c)
        {
            double bw = b.W * w, bh = b.H * h;
            c.Cx = (b.X1 + b.X2) / 2 * w; c.Cy = (b.Y1 + b.Y2) / 2 * h;
            double aspect = (double)InW / InH;
            if (bw > aspect * bh) bh = bw / aspect; else bw = bh * aspect;
            c.Sw = bw * Padding; c.Sh = bh * Padding;
            double sx = c.Sw / InW, sy = c.Sh / InH;
            int plane = InW * InH;
            var dst = c.Chw;
            for (int v = 0; v < InH; v++)
            {
                double y = c.Cy + (v + 0.5 - InH / 2.0) * sy - 0.5;
                int y0 = (int)Math.Floor(y); double fy = y - y0;
                for (int u = 0; u < InW; u++)
                {
                    double x = c.Cx + (u + 0.5 - InW / 2.0) * sx - 0.5;
                    int x0 = (int)Math.Floor(x); double fx = x - x0;
                    double B = 0, G = 0, R = 0;
                    for (int k = 0; k < 4; k++)
                    {
                        int xx = x0 + (k & 1), yy = y0 + (k >> 1);
                        if (xx < 0 || yy < 0 || xx >= w || yy >= h) continue;
                        double wt = ((k & 1) == 1 ? fx : 1 - fx) * ((k >> 1) == 1 ? fy : 1 - fy);
                        int o = (yy * w + xx) * 3;
                        B += wt * bgr[o]; G += wt * bgr[o + 1]; R += wt * bgr[o + 2];
                    }
                    int d = v * InW + u;
                    dst[d] = (float)((R - Mean[0]) / Std[0]);
                    dst[plane + d] = (float)((G - Mean[1]) / Std[1]);
                    dst[2 * plane + d] = (float)((B - Mean[2]) / Std[2]);
                }
            }
        }

        // SimCC maxima -> keypoints in normalised picture coordinates.
        public static Pose Decode(float[] simX, float[] simY, PoseCrop c, int picW, int picH)
        {
            var p = new Pose();
            for (int k = 0; k < K; k++)
            {
                int bx = 0, by = 0; float mx = float.MinValue, my = float.MinValue;
                int ox = k * BinsX, oy = k * BinsY;
                for (int i = 0; i < BinsX; i++) if (simX[ox + i] > mx) { mx = simX[ox + i]; bx = i; }
                for (int i = 0; i < BinsY; i++) if (simY[oy + i] > my) { my = simY[oy + i]; by = i; }
                double u = bx / 2.0, v = by / 2.0;
                double x = c.Cx + (u - InW / 2.0) * c.Sw / InW, y = c.Cy + (v - InH / 2.0) * c.Sh / InH;
                p.X[k] = (float)(x / picW); p.Y[k] = (float)(y / picH);
                p.C[k] = Math.Max(0, Math.Min(mx, my));
            }
            return p;
        }
    }

    // ---- postures for the narrator (Narrator.cs): plain counts, from clearly seen keypoints only
    public static class Posture
    {
        public const int Lying = 1, Low = 2, ArmsUp = 4;   // flags
        const float MinC = 0.45f;

        // aspect: picture width / height. Lying: torso closer to horizontal than vertical (as the fallen-person rule).
        // Low (crouching, kneeling or sitting low): upright torso, ankles seen, hips to ankles under 0.8 torso lengths
        // (standing legs are about 1.5). Arms up: a wrist clearly above the nose, so a hand at the face does not count (or
        // well above the shoulders if the face is not seen). 0 when the shoulders or hips are not clearly seen.
        public static int Of(Pose p, Box b, double aspect)
        {
            if (p == null) return 0;
            int ls = CamWall.Ai.Pose.LShoulder, rs = CamWall.Ai.Pose.RShoulder, lh = CamWall.Ai.Pose.LHip, rh = CamWall.Ai.Pose.RHip;
            if (!p.Ok(ls, MinC) || !p.Ok(rs, MinC) || !p.Ok(lh, MinC) || !p.Ok(rh, MinC)) return 0;
            double sx = (p.X[ls] + p.X[rs]) / 2 * aspect, sy = (p.Y[ls] + p.Y[rs]) / 2, hx = (p.X[lh] + p.X[rh]) / 2 * aspect, hy = (p.Y[lh] + p.Y[rh]) / 2;
            double tx = hx - sx, ty = hy - sy, torso = Math.Sqrt(tx * tx + ty * ty);
            if (torso < 0.2 * Math.Max(b.H, b.W * aspect)) return 0;
            if (Math.Abs(tx) > Math.Abs(ty) * 1.2) return Lying;
            if (ty < Math.Abs(tx)) return 0;   // torso upside down or unclear
            int f = 0;
            int la = CamWall.Ai.Pose.LAnkle, ra = CamWall.Ai.Pose.RAnkle;
            double ay = -1;
            if (p.Ok(la, MinC) && p.Ok(ra, MinC)) ay = Math.Max(p.Y[la], p.Y[ra]); else if (p.Ok(la, MinC)) ay = p.Y[la]; else if (p.Ok(ra, MinC)) ay = p.Y[ra];
            if (ay >= 0 && b.Y2 < 0.98 && ay - hy < 0.8 * torso) f |= Low;
            int nose = CamWall.Ai.Pose.Nose;
            foreach (int w in new[] { CamWall.Ai.Pose.LWrist, CamWall.Ai.Pose.RWrist })
            {
                if (!p.Ok(w, MinC)) continue;
                if (p.Ok(nose, MinC) ? p.Y[w] < p.Y[nose] - 0.2 * torso : p.Y[w] < sy - 0.6 * torso) { f |= ArmsUp; break; }
            }
            return f;
        }

        public static Dictionary<string, object> Counts(int posed, int lying, int low, int armsUp)
        {
            return new Dictionary<string, object> { { "posed", posed }, { "lying", lying }, { "low", low }, { "armsUp", armsUp } };
        }
    }

    // ---- ONNX Runtime: the whole model, every person of a frame in one batch
    public class OnnxPoseModel : IPoseModel
    {
        readonly InferenceSession session;
        readonly string inputName;
        readonly bool onePerRun;   // DirectML: batch fixed at 1 (a free batch dimension made it 7x slower per person)
        public string Name { get; private set; }
        public string Device { get; private set; }
        public string Model { get; private set; }

        public OnnxPoseModel(string path, bool preferGpu, Action<string> log)
        {
            Model = Path.GetFileName(path);
            var so = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
            OnnxBackend.NoSpin(so);
            var available = new List<string>();
            try { available = OrtEnv.Instance().GetAvailableProviders().ToList(); } catch { }
            string provider = preferGpu ? OnnxBackend.TryGpu(so, available, log, "pose") ?? "CPU" : "CPU";
            if (provider == "CPU") so.IntraOpNumThreads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 4));
            if (provider == "DirectML") { so.AddFreeDimensionOverrideByName("batch", 1); onePerRun = true; }
            session = new InferenceSession(path, so);
            inputName = session.InputMetadata.Keys.First();
            Name = "ONNX Runtime (" + provider + ")";
            Device = provider == "CPU" ? "CPU, " + so.IntraOpNumThreads + " thread(s)" : Gpus.DeviceText(provider);
        }

        public void Run(List<PoseCrop> crops, List<float[]> simX, List<float[]> simY)
        {
            if (onePerRun && crops.Count > 1)
            {
                for (int i = 0; i < crops.Count; i++)
                    Run(crops.GetRange(i, 1), simX.GetRange(i, 1), simY.GetRange(i, 1));
                return;
            }
            int n = crops.Count, one = 3 * RtmPose.InH * RtmPose.InW;
            var input = new float[n * one];
            for (int i = 0; i < n; i++) Array.Copy(crops[i].Chw, 0, input, i * one, one);
            var t = new DenseTensor<float>(input, new[] { n, 3, RtmPose.InH, RtmPose.InW });
            using (var r = session.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, t) }))
                CopyOut(r, n, simX, simY);
        }

        // simcc_x (n x 17 x 384) and simcc_y (n x 17 x 512) -> one array per person
        internal static void CopyOut(IDisposableReadOnlyCollection<DisposableNamedOnnxValue> r, int n, List<float[]> simX, List<float[]> simY)
        {
            var ox = r.First(o => o.Name == "simcc_x").AsTensor<float>();
            var oy = r.First(o => o.Name == "simcc_y").AsTensor<float>();
            float[] ax = ox is DenseTensor<float> dx ? dx.Buffer.ToArray() : ox.ToArray();
            float[] ay = oy is DenseTensor<float> dy ? dy.Buffer.ToArray() : oy.ToArray();
            int sx = RtmPose.K * RtmPose.BinsX, sy = RtmPose.K * RtmPose.BinsY;
            if (ax.Length < n * sx || ay.Length < n * sy) throw new Exception("pose model output has an unexpected size");
            for (int i = 0; i < n; i++) { Array.Copy(ax, i * sx, simX[i], 0, sx); Array.Copy(ay, i * sy, simY[i], 0, sy); }
        }

        public void Dispose() { session.Dispose(); }
    }

    // ---- MemryX MX3: model 1 of the detector's DFP for the body, the SimCC head on the CPU
    public class MemryXPoseModel : IPoseModel
    {
        const int ModelIndex = 1, MaxInFlight = 8;
        readonly int stream;               // its own stream id, after the detector's (0 .. workers-1)
        int outstanding;                   // frames submitted and not read back (after a time-out)
        readonly MemryXBackend mx;
        readonly InferenceSession head;
        readonly string headIn;
        readonly int[] headDims;           // per person, e.g. 17 x 8 x 6
        readonly long outSize;
        readonly float[][] inBuf, outBuf;
        readonly GCHandle[] pins;
        readonly IntPtr[] inPtr, outPtr;
        public string Name { get { return "MemryX MX3"; } }
        public string Device { get; private set; }
        public string Model { get; private set; }

        public MemryXPoseModel(MemryXBackend mx, string headPath, Action<string> log)
        {
            this.mx = mx;
            if (mx.ModelCount < 2) throw new Exception("the detector's DFP has no pose model");
            IntPtr h = mx.Handle;
            int nIn, nOut;
            if (MemxNative.mxs_model_info(h, ModelIndex, out nIn, out nOut) != 0) throw new Exception(MemxNative.LastError());
            if (nIn != 1 || nOut != 1) throw new Exception("pose model in the DFP has " + nIn + " inputs and " + nOut + " outputs (1 and 1 expected)");
            var hwzc = new long[4]; var nb = new byte[256];
            long inSize;
            MemxNative.mxs_model_shape(h, ModelIndex, 0, 0, hwzc, out inSize, nb, nb.Length);
            MemxNative.mxs_model_shape(h, ModelIndex, 1, 0, hwzc, out outSize, nb, nb.Length);
            string outName = MemryXBackend.Str(nb);
            if (inSize != 3L * RtmPose.InH * RtmPose.InW) throw new Exception("pose model input is " + inSize + " values, not 3x256x192");
            var so = new SessionOptions { IntraOpNumThreads = 1, GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
            OnnxBackend.NoSpin(so);
            head = new InferenceSession(headPath, so);
            var meta = head.InputMetadata.First();
            headIn = meta.Key;
            headDims = meta.Value.Dimensions.Skip(1).Select(d => Math.Max(1, d)).ToArray();
            if (headDims.Aggregate(1L, (a, b) => a * b) != outSize)
            { head.Dispose(); throw new Exception(Path.GetFileName(headPath) + " does not match the DFP's pose output " + outName); }
            inBuf = new float[MaxInFlight][]; outBuf = new float[MaxInFlight][];
            pins = new GCHandle[2 * MaxInFlight]; inPtr = new IntPtr[MaxInFlight]; outPtr = new IntPtr[MaxInFlight];
            for (int i = 0; i < MaxInFlight; i++)
            {
                inBuf[i] = new float[inSize]; outBuf[i] = new float[outSize];
                pins[2 * i] = GCHandle.Alloc(inBuf[i], GCHandleType.Pinned); pins[2 * i + 1] = GCHandle.Alloc(outBuf[i], GCHandleType.Pinned);
                inPtr[i] = pins[2 * i].AddrOfPinnedObject(); outPtr[i] = pins[2 * i + 1].AddrOfPinnedObject();
            }
            stream = Math.Max(1, mx.Workers);
            MemxNative.mxs_connect_stream(h, stream);
            Model = Backends.DetPoseDfp + " (model 1) + " + Path.GetFileName(headPath);
            Device = "MX3, shared with the detector (" + mx.Mode + " mode); SimCC head on the CPU";
            log("pose: RTMPose-S on the MemryX MX3 (" + Backends.DetPoseDfp + " model 1, output " + outName + " " + string.Join("x", headDims) + "), head on the CPU");
        }

        public void Run(List<PoseCrop> crops, List<float[]> simX, List<float[]> simY)
        {
            int n = crops.Count;
            var all = new float[n * outSize];
            lock (mx.HandleLock)
            {
                IntPtr h = mx.Handle;
                if (h == IntPtr.Zero) throw new ObjectDisposedException("MemryX");
                // results left over from a time-out come first on the stream: read them away, or give up
                while (outstanding > 0)
                {
                    if (MemxNative.mxs_model_read(h, ModelIndex, stream, new[] { outPtr[0] }, 1, 200) != 1) throw new Exception("MemryX pose: the stream is stuck (" + outstanding + " results missing)");
                    outstanding--;
                }
                // queue up to MaxInFlight crops, then collect them in order: the module works on several at once
                for (int start = 0; start < n; start += MaxInFlight)
                {
                    int m = Math.Min(MaxInFlight, n - start), sent = 0;
                    string err = null;
                    for (int i = 0; i < m; i++)
                    {
                        Array.Copy(crops[start + i].Chw, inBuf[i], inBuf[i].Length);
                        int rc = MemxNative.mxs_model_submit(h, ModelIndex, stream, new[] { inPtr[i] }, 1, 2000);
                        if (rc != 1) { err = "MemryX pose submit: " + (rc == 0 ? "timed out" : MemxNative.LastError()); break; }
                        sent++; outstanding++;
                    }
                    for (int i = 0; i < sent; i++)
                    {
                        int rc = MemxNative.mxs_model_read(h, ModelIndex, stream, new[] { outPtr[i] }, 1, 5000);
                        if (rc != 1) throw new Exception("MemryX pose read: " + (rc == 0 ? "timed out" : MemxNative.LastError()));
                        outstanding--;
                        Array.Copy(outBuf[i], 0, all, (start + i) * outSize, outSize);
                    }
                    if (err != null) throw new Exception(err);
                }
            }
            var dims = new int[headDims.Length + 1]; dims[0] = n; Array.Copy(headDims, 0, dims, 1, headDims.Length);
            using (var r = head.Run(new[] { NamedOnnxValue.CreateFromTensor(headIn, new DenseTensor<float>(all, dims)) }))
                OnnxPoseModel.CopyOut(r, n, simX, simY);
        }

        public void Dispose()
        {
            head.Dispose();
            foreach (var p in pins) if (p.IsAllocated) p.Free();
        }
    }

    // ---- the service: picks the people, runs the model on its own thread, keeps the latest pose per track
    public class PoseService : IPoseSource, IDisposable
    {
        public int MaxPeople = 6, MinHeightPx = 40;
        public long MaxAgeMs = 3000, SlowIntervalMs = 1000;
        public Func<int> SchedulerLevel = () => 0;
        public Action<string> Log = delegate { };

        IPoseModel model;
        readonly List<IPoseModel> retired = new List<IPoseModel>();   // a MemryX model given up on: kept, never freed while the module may still write
        int failsInRow;
        public string Choice { get; private set; }
        public string Note { get; private set; }
        public bool Available { get { return model != null; } }

        class Entry { public Pose P; public long Utc; public Box Box; }

        // Postures per camera over time, for the narrator's period summaries: (time, track, flags), at most one record
        // per track a minute, in memory for 3 hours. Track ids are the pipeline's own (never stored or sent).
        const long PostureKeepMs = 3 * 3600 * 1000L;
        readonly Dictionary<string, List<(long utc, int track, int flags)>> postures = new Dictionary<string, List<(long, int, int)>>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, long> postureLast = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        readonly long startedUtc = Crypto.NowMs();
        class Job { public string Cam; public byte[] Frame; public int W, H; public long Utc, QueuedTicks; public List<(int id, Box box)> People; }

        readonly object gate = new object();
        readonly Dictionary<string, Job> pending = new Dictionary<string, Job>(StringComparer.OrdinalIgnoreCase);
        readonly LinkedList<string> order = new LinkedList<string>();
        readonly Dictionary<string, long> lastOffer = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Dictionary<int, Entry>> latest = new Dictionary<string, Dictionary<int, Entry>>(StringComparer.OrdinalIgnoreCase);
        volatile bool running = true;
        Thread worker;

        // stats
        double msPerPerson, msPerFrame;
        long frames, people, dropped, errors, paused;
        string lastError = "";
        long winStart = Stopwatch.GetTimestamp(), winBusyTicks; int winPeople;
        double load, peoplePerSec;

        PoseService() { }

        public static PoseService Create(string choice, IInferenceBackend detector, Action<string> log)
        {
            var s = new PoseService { Log = log };
            choice = string.IsNullOrWhiteSpace(choice) ? "auto" : choice.Trim().ToLowerInvariant();
            if (choice != "auto" && choice != "memryx" && choice != "onnx" && choice != "onnx-cpu" && choice != "off")
            { log("pose: unknown setting \"" + choice + "\", using auto"); choice = "auto"; }
            s.Choice = choice;
            if (choice == "off") { s.Note = "off (config.json \"pose\": \"off\"); the pose rules stay off"; log("pose: " + s.Note); return s; }
            if (detector == null) { s.Note = "no detector, so no people to estimate poses for"; return s; }
            var notes = new List<string>();
            var mx = detector as MemryXBackend;
            if (choice == "auto" || choice == "memryx")
            {
                string headF = Models.Find(Path.Combine("memryx", RtmPose.HeadFile));
                if (mx == null) notes.Add("MemryX: the detector is not on the MX3");
                else if (mx.ModelCount < 2) notes.Add("MemryX: the detector's DFP has no pose model (models/memryx/" + Backends.DetPoseDfp + ")");
                else if (headF == null) notes.Add("MemryX: models/memryx/" + RtmPose.HeadFile + " is missing");
                else
                    try { s.model = new MemryXPoseModel(mx, headF, log); }
                    catch (Exception e) { notes.Add("MemryX: " + e.Message); log("pose: MemryX failed: " + e.Message); }
                if (s.model == null && choice == "memryx") log("pose: MemryX was requested but is not usable (" + string.Join("; ", notes) + "); trying ONNX Runtime");
            }
            if (s.model == null)
            {
                string f = Models.Find(RtmPose.OnnxFile);
                if (f == null) notes.Add("no pose model (models/" + RtmPose.OnnxFile + "): run tools/get-models; the pose rules stay off");
                else
                    try { s.model = new OnnxPoseModel(f, choice != "onnx-cpu", log); }
                    catch (Exception e) { notes.Add("ONNX: " + e.Message); log("pose: ONNX Runtime failed: " + e.Message); }
            }
            if (s.model == null) { s.Note = string.Join("; ", notes); log("pose: not available - " + s.Note); return s; }
            s.Note = notes.Count > 0 && s.model.Name != "MemryX MX3" && (choice == "auto" || choice == "memryx") ? "not on the MX3: " + string.Join("; ", notes) : "";
            log("pose: " + s.model.Name + ", " + s.model.Device + ", model " + s.model.Model);
            s.worker = new Thread(s.Work) { IsBackground = true, Name = "pose" };
            s.worker.Start();
            return s;
        }

        // ---- from the pipelines (detector thread, after the tracker): offer this frame's people
        public void Offer(string cam, byte[] frame, int w, int h, long utc, List<Track> tracks, bool everyFrame, double aspect)
        {
            if (model == null || !running || frame == null) return;
            long last;
            lock (gate) { if (!everyFrame && lastOffer.TryGetValue(cam, out last) && utc - last < SlowIntervalMs && utc >= last) return; }
            if (SchedulerLevel() >= 2) { Interlocked.Increment(ref paused); return; }
            var cand = new List<Track>();
            foreach (var t in tracks) if (t.Label == "person" && t.Box.H * h >= MinHeightPx && t.Box.W * w >= MinHeightPx / 4) cand.Add(t);
            if (cand.Count == 0) return;
            var posed = new Dictionary<int, long>();
            lock (latest) { Dictionary<int, Entry> m; if (latest.TryGetValue(cam, out m)) foreach (var kv in m) posed[kv.Key] = kv.Value.Utc; }
            // order: close to someone else first (aggression), then the oldest pose, then the biggest
            var close = new HashSet<int>();
            if (everyFrame)
                for (int i = 0; i < cand.Count; i++)
                    for (int j = i + 1; j < cand.Count; j++)
                        if (RuleEngine.Close(cand[i].Box, cand[j].Box)) { close.Add(cand[i].Id); close.Add(cand[j].Id); }
            cand.Sort((a, b) =>
            {
                int c = close.Contains(b.Id).CompareTo(close.Contains(a.Id));
                if (c != 0) return c;
                long pa, pb; posed.TryGetValue(a.Id, out pa); posed.TryGetValue(b.Id, out pb);
                if (pa != pb) return pa.CompareTo(pb);
                return b.Box.H.CompareTo(a.Box.H);
            });
            var job = new Job { Cam = cam, Frame = frame, W = w, H = h, Utc = utc, QueuedTicks = Stopwatch.GetTimestamp(), People = new List<(int, Box)>() };
            for (int i = 0; i < cand.Count && i < MaxPeople; i++) job.People.Add((cand[i].Id, cand[i].Box));
            lock (gate)
            {
                lastOffer[cam] = utc;
                if (pending.ContainsKey(cam)) { dropped++; pending[cam] = job; return; }
                pending[cam] = job; order.AddLast(cam);
                Monitor.Pulse(gate);
            }
        }

        void Work()
        {
            var crops = new List<PoseCrop>(); var sx = new List<float[]>(); var sy = new List<float[]>();
            while (running)
            {
                Job j;
                lock (gate)
                {
                    while (running && order.Count == 0) Monitor.Wait(gate, 1000);
                    if (!running) return;
                    string cam = order.First.Value; order.RemoveFirst();
                    j = pending[cam]; pending.Remove(cam);
                }
                long t0 = Stopwatch.GetTimestamp();
                int n = j.People.Count;
                while (crops.Count < n) { crops.Add(new PoseCrop()); sx.Add(new float[RtmPose.K * RtmPose.BinsX]); sy.Add(new float[RtmPose.K * RtmPose.BinsY]); }
                var use = crops.GetRange(0, n);
                try
                {
                    for (int i = 0; i < n; i++) RtmPose.Prepare(j.Frame, j.W, j.H, j.People[i].box, use[i]);
                    model.Run(use, sx, sy);
                }
                catch (Exception e)
                {
                    errors++; lastError = e.Message;
                    if (errors % 50 == 1) Log("pose: " + e.Message);
                    if (++failsInRow >= 5 && model is MemryXPoseModel) FallBack(e.Message);
                    Thread.Sleep(200);
                    continue;
                }
                failsInRow = 0;
                var res = new List<(int, Entry)>();
                for (int i = 0; i < n; i++) res.Add((j.People[i].id, new Entry { P = RtmPose.Decode(sx[i], sy[i], use[i], j.W, j.H), Utc = j.Utc, Box = j.People[i].box }));
                lock (latest)
                {
                    Dictionary<int, Entry> m;
                    if (!latest.TryGetValue(j.Cam, out m)) latest[j.Cam] = m = new Dictionary<int, Entry>();
                    foreach (var (id, e) in res) { Entry old; if (!m.TryGetValue(id, out old) || old.Utc <= e.Utc) m[id] = e; }
                    foreach (var id in m.Where(kv => j.Utc - kv.Value.Utc > 10000).Select(kv => kv.Key).ToList()) m.Remove(id);
                }
                RecordPostures(j, res);
                long t1 = Stopwatch.GetTimestamp();
                double ms = (t1 - t0) * 1000.0 / Stopwatch.Frequency;
                lock (gate)
                {
                    frames++; people += n;
                    msPerFrame = frames == 1 ? ms : msPerFrame * 0.9 + ms * 0.1;
                    msPerPerson = frames == 1 ? ms / n : msPerPerson * 0.9 + ms / n * 0.1;
                    winBusyTicks += t1 - t0; winPeople += n;
                    double el = (t1 - winStart) * 1.0 / Stopwatch.Frequency;
                    if (el >= 5) { load = winBusyTicks * 1.0 / (t1 - winStart); peoplePerSec = winPeople / el; winBusyTicks = 0; winPeople = 0; winStart = t1; }
                }
            }
        }

        // The MX3 pose path keeps failing: carry on with ONNX Runtime (GPU first) rather than without poses.
        void FallBack(string why)
        {
            retired.Add(model);
            IPoseModel next = null;
            string f = Models.Find(RtmPose.OnnxFile);
            if (f != null)
                try { next = new OnnxPoseModel(f, Choice != "onnx-cpu", Log); } catch (Exception e) { why += "; ONNX Runtime: " + e.Message; }
            Note = "MemryX pose failed (" + why + ")" + (next != null ? "; using " + next.Name + " instead" : "; no ONNX model to fall back to (models/" + RtmPose.OnnxFile + ")");
            Log("pose: " + Note);
            failsInRow = 0;
            model = next;
            if (model == null) running = false;
        }

        void RecordPostures(Job j, List<(int, Entry)> res)
        {
            double aspect = (double)j.W / Math.Max(1, j.H);
            lock (postures)
            {
                List<(long, int, int)> l;
                if (!postures.TryGetValue(j.Cam, out l)) postures[j.Cam] = l = new List<(long, int, int)>();
                foreach (var (id, e) in res)
                {
                    int f = Posture.Of(e.P, e.Box, aspect);
                    string key = j.Cam + ":" + id + ":" + f;
                    long last;
                    if (postureLast.TryGetValue(key, out last) && j.Utc - last < 60000) continue;
                    postureLast[key] = j.Utc;
                    l.Add((j.Utc, id, f));
                }
                if (l.Count > 0 && j.Utc - l[0].Item1 > PostureKeepMs)
                {
                    l.RemoveAll(x => j.Utc - x.Item1 > PostureKeepMs);
                    foreach (var k in postureLast.Where(kv => j.Utc - kv.Value > 120000).Select(kv => kv.Key).ToList()) postureLast.Remove(k);
                }
            }
        }

        // Distinct people (tracks) with a readable pose on a camera in [from, to), and how many of them were seen lying,
        // low (crouching, kneeling or sitting) and with arms up. null when poses did not run there then, or the period
        // reaches back further than what is kept.
        public Dictionary<string, object> PeriodPostures(string cam, long from, long to)
        {
            if (model == null || from < Math.Max(startedUtc, Crypto.NowMs() - PostureKeepMs) - 60000) return null;
            var seen = new HashSet<int>(); var lying = new HashSet<int>(); var low = new HashSet<int>(); var up = new HashSet<int>();
            lock (postures)
            {
                List<(long utc, int track, int flags)> l;
                if (!postures.TryGetValue(cam, out l)) return null;
                foreach (var x in l)
                {
                    if (x.utc < from || x.utc >= to) continue;
                    if (x.flags == 0 && !seen.Contains(x.track)) { seen.Add(x.track); continue; }
                    seen.Add(x.track);
                    if ((x.flags & Posture.Lying) != 0) lying.Add(x.track);
                    if ((x.flags & Posture.Low) != 0) low.Add(x.track);
                    if ((x.flags & Posture.ArmsUp) != 0) up.Add(x.track);
                }
            }
            return seen.Count == 0 ? null : Posture.Counts(seen.Count, lying.Count, low.Count, up.Count);
        }

        // ---- IPoseSource
        public Pose Get(string cameraId, int trackId, out long utc)
        {
            Box b; return Get(cameraId, trackId, out utc, out b);
        }

        // The latest pose of a track, the time of its frame and the track's box in that frame; null when none or
        // older than MaxAgeMs.
        public Pose Get(string cameraId, int trackId, out long utc, out Box box)
        {
            utc = 0; box = new Box();
            if (model == null) return null;
            Entry e = null;
            lock (latest) { Dictionary<int, Entry> m; if (latest.TryGetValue(cameraId, out m)) m.TryGetValue(trackId, out e); }
            if (e == null || Crypto.NowMs() - e.Utc > MaxAgeMs) return null;
            utc = e.Utc; box = e.Box;
            return e.P;
        }

        public void CameraGone(string cam) { lock (latest) latest.Remove(cam); lock (gate) lastOffer.Remove(cam); }

        // ---- status: the Hardware page (full) and /api/svc/health (short)
        public Dictionary<string, object> Status()
        {
            var d = Health();
            lock (gate)
            {
                d["frames"] = frames; d["people"] = people; d["dropped"] = dropped; d["errors"] = errors; d["lastError"] = lastError;
                d["pausedFrames"] = Interlocked.Read(ref paused); d["msPerFrame"] = Math.Round(msPerFrame, 1); d["waiting"] = pending.Count;
                d["maxPeople"] = MaxPeople; d["minHeightPx"] = MinHeightPx;
            }
            return d;
        }

        public Dictionary<string, object> Health()
        {
            bool busyRecently;
            lock (gate) busyRecently = (Stopwatch.GetTimestamp() - winStart) * 1.0 / Stopwatch.Frequency < 15;
            lock (gate)
                return new Dictionary<string, object> {
                    { "available", model != null }, { "setting", Choice }, { "backend", model == null ? "none" : model.Name },
                    { "device", model == null ? "" : model.Device }, { "model", model == null ? "" : model.Model }, { "note", Note ?? "" },
                    { "msPerPerson", Math.Round(msPerPerson, 2) }, { "peoplePerSec", Math.Round(busyRecently ? peoplePerSec : 0, 1) },
                    { "load", Math.Round((busyRecently ? load : 0) * 100, 1) } };   // % of the pose worker's time
        }

        public void Dispose()
        {
            running = false;
            lock (gate) Monitor.PulseAll(gate);
            if (worker != null) worker.Join(3000);
            if (model != null) { try { model.Dispose(); } catch { } model = null; }
        }
    }
}
