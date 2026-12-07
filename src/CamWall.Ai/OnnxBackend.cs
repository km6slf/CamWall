// CamWall AI - ONNX Runtime backend.
//
// The package referenced is the CPU build of ONNX Runtime, which runs everywhere. Execution providers are picked
// from what the loaded native library reports (OrtEnv.GetAvailableProviders): DirectML on Windows, CUDA/TensorRT,
// OpenVINO, CoreML. A GPU build dropped in next to CamWallAI (or a platform package such as
// Microsoft.ML.OnnxRuntime.DirectML in a Windows-only build) is therefore used without code changes.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace CamWall.Ai
{
    public class OnnxBackend : IInferenceBackend
    {
        readonly InferenceSession session;
        readonly string inputName;
        readonly bool decoded;
        readonly int workers;
        public string Name { get; private set; }
        public string Device { get; private set; }
        public string Model { get; private set; }
        public int InputWidth { get; private set; }
        public int InputHeight { get; private set; }
        public int Workers { get { return workers; } }

        public OnnxBackend(string modelPath, bool preferGpu, Action<string> log)
        {
            Model = Path.GetFileName(modelPath);
            var so = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
            string provider = "CPU";
            var available = new List<string>();
            try { available = OrtEnv.Instance().GetAvailableProviders().ToList(); } catch { }
            if (preferGpu) provider = TryGpu(so, available, log) ?? "CPU";
            if (provider == "CPU")
            {
                // one session, several threads per frame; frames from different cameras run one after another
                so.IntraOpNumThreads = Math.Max(1, Math.Min(8, Environment.ProcessorCount / 2));
                so.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
                workers = 1;
            }
            // DirectML sessions must not run concurrently (two workers crashed with an access violation in Run)
            else workers = provider == "DirectML" ? 1 : 2;
            session = new InferenceSession(modelPath, so);
            var inMeta = session.InputMetadata.First();
            inputName = inMeta.Key;
            var dims = inMeta.Value.Dimensions;   // 1, 3, H, W
            InputHeight = dims.Length == 4 && dims[2] > 0 ? dims[2] : 640;
            InputWidth = dims.Length == 4 && dims[3] > 0 ? dims[3] : 640;
            var outDims = session.OutputMetadata.First().Value.Dimensions;
            decoded = false;
            Name = "ONNX Runtime (" + provider + ")";
            Device = provider == "CPU" ? Environment.ProcessorCount + " CPU threads (" + so.IntraOpNumThreads + " per frame)" : provider;
            log("backend: " + Name + ", model " + Model + " " + InputWidth + "x" + InputHeight + ", providers available: " + string.Join(", ", available));
        }

        // Ask for the best execution provider the native library has. Returns its name, or null for CPU.
        internal static string TryGpu(SessionOptions so, List<string> available, Action<string> log)
        {
            try
            {
                if (available.Contains("CUDAExecutionProvider")) { so.AppendExecutionProvider_CUDA(0); return "CUDA"; }
                if (OperatingSystem.IsWindows() && available.Contains("DmlExecutionProvider"))
                {
                    so.EnableMemoryPattern = false;                      // DirectML requirements
                    so.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
                    so.AppendExecutionProvider_DML(0);
                    return "DirectML";
                }
                if (available.Contains("OpenVINOExecutionProvider")) { so.AppendExecutionProvider_OpenVINO("AUTO"); return "OpenVINO"; }
                if (available.Contains("CoreMLExecutionProvider")) { so.AppendExecutionProvider_CoreML(); return "CoreML"; }
            }
            catch (Exception e) { log("backend: GPU execution provider failed, using CPU: " + e.Message); }
            return null;
        }

        [ThreadStatic] static float[] buf;

        public List<Detection> Detect(byte[] bgr, int w, int h, int worker)
        {
            int n = 3 * InputWidth * InputHeight;
            if (buf == null || buf.Length != n) buf = new float[n];
            Yolox.ToChw(bgr, w, h, buf, InputWidth, InputHeight);
            var t = new DenseTensor<float>(buf, new[] { 1, 3, InputHeight, InputWidth });
            using (var r = session.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, t) }))
            {
                var o = r.First().AsTensor<float>();
                var od = o.Dimensions.ToArray();   // 1, N, 85
                float[] raw = o is DenseTensor<float> dt ? dt.Buffer.ToArray() : o.ToArray();
                return Yolox.Decode(raw, od[1], od[2], InputWidth, InputHeight, w, h, decoded);
            }
        }

        public void Dispose() { session.Dispose(); }
    }
}
