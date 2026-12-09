// CamWall AI - MemryX MX3 backend, through native/memx-shim (a C wrapper over the MxAccl C++ runtime).
//
// Files in models/memryx/:
//   yolox_s.dfp              compiled by the MemryX Neural Compiler (mx_nc)
//   yolox_s_pre.onnx         optional: host-side pre-processing the compiler cut off (e.g. YOLOX's Focus slicing)
//   yolox_s_post.onnx        optional: host-side post-processing the compiler cut off (head reshapes/concats)
//   yolox_s_rtmpose_s.dfp    YOLOX-S (model 0) and the RTMPose-S body (model 1) compiled together, used instead of
//                            yolox_s.dfp when pose estimation may run on the module (Pose.cs; needs memx_shim 2)
//   rtmpose_s_post.onnx      RTMPose-S's SimCC head, run on the host after the module's part
// The pre and post parts run in ONNX Runtime on the CPU. The runtime is opened with use_model_shape, so the
// accelerator's buffers have the cropped model's own layout (NCHW) and pass between the parts without transposing.
//
// Shared mode: the runtime talks to MemryX's mxa_manager service (127.0.0.1:10000 on Windows, /run/mxa_manager/ on
// Linux; override with CAMWALL_AI_MXA=host:port), so other models and programs can use the module at the same time.
// Direct mode (CAMWALL_AI_MX_MODE=direct, or when the manager is not running) drives the module without the manager:
// faster to start, but nothing else may use the module meanwhile.
// When the shim or the runtime is missing, ShimAvailable() says why and CamWall AI uses ONNX Runtime instead.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace CamWall.Ai
{
    static class MemxNative
    {
        const string Lib = "memx_shim";
        [DllImport(Lib)] public static extern int mxs_shim_version();
        [DllImport(Lib)] public static extern IntPtr mxs_last_error();
        [DllImport(Lib, CharSet = CharSet.Ansi)] public static extern IntPtr mxs_open(string dfp, int device, string serverAddr, int port, int localMode);
        [DllImport(Lib)] public static extern int mxs_info(IntPtr m, out int nIn, out int nOut, out int nChips);
        [DllImport(Lib)] public static extern int mxs_shape(IntPtr m, int isOutput, int index, long[] hwzc4, out long elements, byte[] name, int nameLen);
        [DllImport(Lib)] public static extern int mxs_connect_stream(IntPtr m, int stream);
        [DllImport(Lib)] public static extern int mxs_submit(IntPtr m, int stream, IntPtr[] inputs, int nIn, int timeoutMs);
        [DllImport(Lib)] public static extern int mxs_read(IntPtr m, int stream, IntPtr[] outputs, int nOut, int timeoutMs);
        [DllImport(Lib)] public static extern float mxs_temperature(IntPtr m);
        [DllImport(Lib)] public static extern void mxs_close(IntPtr m);
        // shim version 2: several models in one DFP (the detector is model 0, the pose model 1; see Pose.cs)
        [DllImport(Lib)] public static extern int mxs_num_models(IntPtr m);
        [DllImport(Lib)] public static extern int mxs_model_info(IntPtr m, int model, out int nIn, out int nOut);
        [DllImport(Lib)] public static extern int mxs_model_shape(IntPtr m, int model, int isOutput, int index, long[] hwzc4, out long elements, byte[] name, int nameLen);
        [DllImport(Lib)] public static extern int mxs_model_submit(IntPtr m, int model, int stream, IntPtr[] inputs, int nIn, int timeoutMs);
        [DllImport(Lib)] public static extern int mxs_model_read(IntPtr m, int model, int stream, IntPtr[] outputs, int nOut, int timeoutMs);

        public static string LastError() { var p = mxs_last_error(); return p == IntPtr.Zero ? "" : Marshal.PtrToStringAnsi(p); }

        static bool resolverSet;
        // Look for the shim next to the program, and for the MemryX runtime DLLs in the SDK folder.
        public static void SetupResolver()
        {
            if (resolverSet) return;
            resolverSet = true;
            if (OperatingSystem.IsWindows())
            {
                string sdk = Environment.GetEnvironmentVariable("MEMRYX_ROOT");
                if (string.IsNullOrEmpty(sdk)) sdk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "MemryX");
                foreach (var dll in new[] { "udriver.dll", "memx-accl.dll" })
                {
                    string f = Path.Combine(sdk, "lib", dll);
                    if (File.Exists(f)) NativeLibrary.TryLoad(f, out _);
                }
            }
            NativeLibrary.SetDllImportResolver(typeof(MemxNative).Assembly, (name, asm, path) =>
            {
                if (name != Lib) return IntPtr.Zero;
                string file = OperatingSystem.IsWindows() ? "memx_shim.dll" : OperatingSystem.IsMacOS() ? "libmemx_shim.dylib" : "libmemx_shim.so";
                foreach (var dir in new[] { AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, "native") })
                {
                    string f = Path.Combine(dir, file);
                    if (File.Exists(f) && NativeLibrary.TryLoad(f, out IntPtr h)) return h;
                }
                return NativeLibrary.TryLoad(file, asm, path, out IntPtr h2) ? h2 : IntPtr.Zero;
            });
        }
    }

    public class MemryXBackend : IInferenceBackend
    {
        IntPtr model;
        readonly int nIn, nOut, chips;
        readonly long[] inSize, outSize;
        readonly string[] inNames, outNames;
        readonly InferenceSession pre, post;
        readonly string preInput;
        readonly int[][] postDims;     // NCHW dims of each post input, in post.InputMetadata order
        readonly int[] postSrc;        // which accelerator output feeds each post input
        readonly int workers;
        readonly Stream[] streams;
        readonly object closeLock = new object();
        public string Name { get { return "MemryX MX3"; } }
        public string Device { get; private set; }
        public string Model { get; private set; }
        public int InputWidth { get; private set; }
        public int InputHeight { get; private set; }
        public int Workers { get { return workers; } }
        public string Mode { get; private set; }   // shared | direct

        // One accelerator stream per worker, with its own buffers. A stream carries one frame at a time.
        class Stream
        {
            public readonly object Lock = new object();
            public float[] Chw;                 // letterboxed picture, 3 x H x W
            public float[][] In, Out;
            public GCHandle[] InH, OutH;
            public IntPtr[] InP, OutP;
        }

        public static int ShimVersion;   // 1: one model per DFP; 2: also several (detector + pose)

        public static bool ShimAvailable(out string why)
        {
            why = null;
            try
            {
                MemxNative.SetupResolver();
                int v = MemxNative.mxs_shim_version();
                if (v != 1 && v != 2) { why = "memx_shim version " + v + " is not supported"; return false; }
                ShimVersion = v;
                return true;
            }
            catch (DllNotFoundException) { why = "memx_shim or the MemryX runtime is not installed (build native/memx-shim)"; }
            catch (EntryPointNotFoundException) { why = "memx_shim is too old"; }
            catch (BadImageFormatException) { why = "memx_shim is for another platform"; }
            catch (Exception e) { why = e.Message; }
            return false;
        }

        // CAMWALL_AI_MX_MODE: shared (default: through mxa_manager, so other programs can use the module too; when the
        // manager cannot be reached, direct is tried), shared-only (no fallback), or direct (exclusive, no manager).
        // CAMWALL_AI_MX_STREAMS: streams = workers (default 8 direct, 1 shared).
        // A DFP may hold more models than the detector (yolox_s_rtmpose_s.dfp: model 1 is RTMPose, see Pose.cs); then
        // preF/postF name the detector's host parts, which otherwise sit next to the DFP as <stem>_pre/_post.onnx.
        public MemryXBackend(string dfpPath, Action<string> log, string preF = null, string postF = null)
        {
            Model = Path.GetFileName(dfpPath);
            string addr = null; int port = 0;
            string mxa = Environment.GetEnvironmentVariable("CAMWALL_AI_MXA");
            if (!string.IsNullOrEmpty(mxa)) { int c = mxa.LastIndexOf(':'); if (c > 0) { addr = mxa.Substring(0, c); int.TryParse(mxa.Substring(c + 1), out port); } else addr = mxa; }
            string mode = (Environment.GetEnvironmentVariable("CAMWALL_AI_MX_MODE") ?? "shared").Trim().ToLowerInvariant();
            if (mode != "direct")
            {
                model = MemxNative.mxs_open(dfpPath, -1, addr, port, 0);
                Mode = "shared";
                if (model == IntPtr.Zero && mode == "shared")
                {
                    log("backend: MemryX shared mode failed (" + MemxNative.LastError() + "); trying direct (exclusive) mode");
                    mode = "direct";
                }
            }
            if (mode == "direct") { model = MemxNative.mxs_open(dfpPath, -1, addr, port, 2); Mode = "direct"; }
            if (model == IntPtr.Zero) throw new Exception("could not open " + Model + ": " + MemxNative.LastError());

            MemxNative.mxs_info(model, out nIn, out nOut, out chips);
            inSize = new long[nIn]; inNames = new string[nIn];
            outSize = new long[nOut]; outNames = new string[nOut];
            var nb = new byte[256]; var hwzc = new long[4];
            for (int i = 0; i < nIn; i++) { MemxNative.mxs_shape(model, 0, i, hwzc, out inSize[i], nb, nb.Length); inNames[i] = Str(nb); }
            long[] in0 = (long[])hwzc.Clone();
            if (nIn > 0) MemxNative.mxs_shape(model, 0, 0, in0, out _, nb, nb.Length);
            for (int i = 0; i < nOut; i++) { MemxNative.mxs_shape(model, 1, i, hwzc, out outSize[i], nb, nb.Length); outNames[i] = Str(nb); }

            ModelCount = 1;
            if (ShimVersion >= 2) { int nm = MemxNative.mxs_num_models(model); if (nm > 1) ModelCount = nm; }
            string dir = Path.GetDirectoryName(dfpPath), stem = Path.GetFileNameWithoutExtension(dfpPath);
            if (preF == null) preF = Path.Combine(dir, stem + "_pre.onnx");
            if (postF == null) postF = Path.Combine(dir, stem + "_post.onnx");
            var so = new SessionOptions { IntraOpNumThreads = 1, GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
            OnnxBackend.NoSpin(so);
            try
            {
                if (File.Exists(preF)) pre = new InferenceSession(preF, so);
                if (File.Exists(postF)) post = new InferenceSession(postF, so);
            }
            catch { Close(); throw; }
            if (pre != null)
            {
                var m = pre.InputMetadata.First();
                preInput = m.Key; InputHeight = m.Value.Dimensions[2]; InputWidth = m.Value.Dimensions[3];
                if (pre.OutputMetadata.Count != nIn) { Close(); throw new Exception(Path.GetFileName(preF) + " does not match " + Model); }
            }
            else { InputHeight = (int)in0[0]; InputWidth = (int)in0[1]; }
            if (post != null)
            {
                var names = post.InputMetadata.Keys.ToList();
                postDims = new int[names.Count][]; postSrc = new int[names.Count];
                for (int i = 0; i < names.Count; i++)
                {
                    int k = Array.IndexOf(outNames, names[i]);
                    if (k < 0) k = i;   // names differ: fall back to order
                    postSrc[i] = k;
                    postDims[i] = post.InputMetadata[names[i]].Dimensions.Select(d => Math.Max(1, d)).ToArray();
                    if (k >= nOut || postDims[i].Aggregate(1L, (a, b) => a * b) != outSize[k])
                    { Close(); throw new Exception(Path.GetFileName(postF) + " does not match " + Model + " (" + names[i] + ")"); }
                }
            }

            // Frames in flight. Direct: 4 streams reach ~140 fps, 8 ~210 fps on a 4-chip MX3 (YOLOX-S). Shared: 1, because
            // mxa_manager (Windows SDK 2.0, udriver 2.10.1) crashed when acclBench ran 4 streams in shared mode.
            int want = Mode == "shared" ? 1 : 8;
            int.TryParse(Environment.GetEnvironmentVariable("CAMWALL_AI_MX_STREAMS"), out int envStreams);
            if (envStreams > 0) want = Math.Min(16, envStreams);
            workers = want;
            streams = new Stream[workers];
            for (int s = 0; s < workers; s++)
            {
                MemxNative.mxs_connect_stream(model, s);
                var st = new Stream
                {
                    Chw = new float[3 * InputWidth * InputHeight],
                    In = new float[nIn][], Out = new float[nOut][],
                    InH = new GCHandle[nIn], OutH = new GCHandle[nOut], InP = new IntPtr[nIn], OutP = new IntPtr[nOut]
                };
                for (int i = 0; i < nIn; i++) { st.In[i] = new float[inSize[i]]; st.InH[i] = GCHandle.Alloc(st.In[i], GCHandleType.Pinned); st.InP[i] = st.InH[i].AddrOfPinnedObject(); }
                for (int i = 0; i < nOut; i++) { st.Out[i] = new float[outSize[i]]; st.OutH[i] = GCHandle.Alloc(st.Out[i], GCHandleType.Pinned); st.OutP[i] = st.OutH[i].AddrOfPinnedObject(); }
                streams[s] = st;
            }
            Device = "MX3, " + chips + " chip(s), " + (Mode == "shared" ? "shared via mxa_manager" : "direct (exclusive, no mxa_manager)");
            log("backend: MemryX " + Model + " " + Mode + " mode, input " + InputWidth + "x" + InputHeight + ", " + nIn + " input(s), " + nOut +
                " output(s), " + workers + " streams" + (ModelCount > 1 ? ", " + ModelCount + " models in the DFP" : "") + (pre != null ? ", host pre-processing" : "") + (post != null ? ", host post-processing" : ""));
        }

        internal static string Str(byte[] nb) { int z = Array.IndexOf(nb, (byte)0); return Encoding.ASCII.GetString(nb, 0, z < 0 ? nb.Length : z); }

        // For the pose model in the same DFP (MemryXPoseModel in Pose.cs): models in the DFP, the open handle, and the
        // lock held while it is in use (Dispose closes it under this lock).
        public int ModelCount { get; private set; }
        internal IntPtr Handle { get { return model; } }
        internal object HandleLock { get { return closeLock; } }

        public float Temperature { get { lock (closeLock) return model == IntPtr.Zero ? -1 : MemxNative.mxs_temperature(model); } }

        public List<Detection> Detect(byte[] bgr, int w, int h, int worker)
        {
            var st = streams[(worker & int.MaxValue) % workers];
            lock (st.Lock)
            {
                if (model == IntPtr.Zero) throw new ObjectDisposedException(Name);
                int stream = Array.IndexOf(streams, st);
                // 1. picture -> accelerator input(s), in the model's layout (NCHW)
                Yolox.ToChw(bgr, w, h, st.Chw, InputWidth, InputHeight);
                if (pre != null)
                {
                    var t = new DenseTensor<float>(st.Chw, new[] { 1, 3, InputHeight, InputWidth });
                    using (var r = pre.Run(new[] { NamedOnnxValue.CreateFromTensor(preInput, t) }))
                    {
                        var outs = r.ToList();
                        for (int i = 0; i < nIn; i++)
                        {
                            var v = outs.FirstOrDefault(o => o.Name == inNames[i]) ?? outs[i];
                            CopyTo(v.AsTensor<float>(), st.In[i]);
                        }
                    }
                }
                else Array.Copy(st.Chw, st.In[0], Math.Min(st.Chw.Length, st.In[0].Length));
                // 2. run on the module
                int rc = MemxNative.mxs_submit(model, stream, st.InP, nIn, 2000);
                if (rc != 1) throw new Exception("MemryX submit: " + (rc == 0 ? "timed out" : MemxNative.LastError()));
                rc = MemxNative.mxs_read(model, stream, st.OutP, nOut, 5000);
                if (rc != 1) throw new Exception("MemryX read: " + (rc == 0 ? "timed out" : MemxNative.LastError()));
                // 3. accelerator output(s) -> 1 x N x 85, then the same decoding as the ONNX backend
                if (post != null)
                {
                    var names = post.InputMetadata.Keys.ToList();
                    var feeds = new List<NamedOnnxValue>(names.Count);
                    for (int i = 0; i < names.Count; i++)
                        feeds.Add(NamedOnnxValue.CreateFromTensor(names[i], new DenseTensor<float>(st.Out[postSrc[i]], postDims[i])));
                    using (var r = post.Run(feeds))
                    {
                        var o = r.First().AsTensor<float>();
                        var od = o.Dimensions.ToArray();
                        float[] raw = o is DenseTensor<float> dt ? dt.Buffer.ToArray() : o.ToArray();
                        return Yolox.Decode(raw, od[1], od[2], InputWidth, InputHeight, w, h, false);
                    }
                }
                // no post part: the model's single output is already 1 x N x 85
                int stride = 85, n = (int)(outSize[0] / stride);
                return Yolox.Decode(st.Out[0], n, stride, InputWidth, InputHeight, w, h, false);
            }
        }

        static void CopyTo(Tensor<float> t, float[] dst)
        {
            if (t is DenseTensor<float> d) { d.Buffer.Span.Slice(0, Math.Min(d.Buffer.Length, dst.Length)).CopyTo(dst); return; }
            var a = t.ToArray(); Array.Copy(a, dst, Math.Min(a.Length, dst.Length));
        }

        void Close()
        {
            lock (closeLock) { if (model != IntPtr.Zero) MemxNative.mxs_close(model); model = IntPtr.Zero; }
            if (pre != null) pre.Dispose();
            if (post != null) post.Dispose();
        }

        public void Dispose()
        {
            if (streams != null)
                foreach (var st in streams)
                    lock (st.Lock)
                    {
                        lock (closeLock) { if (model != IntPtr.Zero) { MemxNative.mxs_close(model); model = IntPtr.Zero; } }
                    }
            Close();
            if (streams != null)
                foreach (var st in streams)
                {
                    foreach (var g in st.InH) if (g.IsAllocated) g.Free();
                    foreach (var g in st.OutH) if (g.IsAllocated) g.Free();
                }
        }
    }
}
