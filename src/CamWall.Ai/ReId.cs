using System.Diagnostics;
// CamWall AI - re-identification ("find this person everywhere"): an appearance embedding per person crop that is
// close for the same person seen again, on another camera or later.
//
// Shipped default: Intel Open Model Zoo person-reidentification-retail-0277 (Apache-2.0 by Intel's designation; an
// OSNet-style network, 1.99 GFLOPs, 256 numbers, Market-1501 rank-1 96.2 % / mAP 87.7 % as Intel reports; about 80 ms
// a crop on a busy CPU, a sixth of SigLIP's cost, and it separated people better than 0287 on the test clips). Intel does
// not disclose its training data; we rely on the Apache-2.0 designation. Intel publishes it as OpenVINO IR (xml + bin);
// tools/get-models converts that IR to ONNX with tools/omz-reid-to-onnx.py (an exact conversion: outputs match
// OpenVINO's to 1e-5) into models/person-reidentification-retail-0277.onnx. It takes a 256 x 128 BGR crop with values
// 0..255 (the mean and scale are inside the model).
//
// Pluggable: config.json "reidModel" names another ONNX file in models/ (an admin's choice, under that model's own
// licence and training-data terms). Its input size is read from the model (N x 3 x H x W, else 256 x 128). Open Model
// Zoo person-reidentification-retail-* models get raw BGR 0..255; DINOv2 (dinov2*.onnx, 224 x 224) and any other model
// get RGB scaled to 0..1 with ImageNet mean and std, unless a sidecar <model>.json says otherwise: {"width":128,
// "height":256, "bgr":false, "scale":255, "mean":[...], "std":[...]} (scale 255 with mean 0 and std 1 feeds raw 0..255
// values). Output N x D is used as is; N x T x D (a transformer's tokens, e.g. DINOv2) becomes the first token joined to
// the mean of the others.
//
// Do NOT ship re-identification weights trained on research-only or withdrawn datasets (Market-1501, DukeMTMC-reID,
// MSMT17, CUHK03 used for training: the Torchreid/OSNet model-zoo, InsightFace and similar checkpoints). See
// docs/search.md for the comparison of the candidates and their licence and data caveats.
//
// config.json "reid": auto | onnx | onnx-cpu | off.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace CamWall.Ai
{
    public class ReIdModel : IDisposable
    {
        public const string DefaultFile = "person-reidentification-retail-0277.onnx";
        readonly InferenceSession s;
        readonly string inName;
        readonly bool onePerRun;
        readonly bool bgr;
        readonly int w, h;
        readonly float scale;
        readonly float[] mean = { 0.485f, 0.456f, 0.406f }, std = { 0.229f, 0.224f, 0.225f };   // set in the constructor only
        public int Dim { get; private set; }
        public string Note { get; private set; }
        public string Name { get; private set; }
        readonly object runLock = new object();

        ReIdModel(string path, bool preferGpu, Action<string> log)
        {
            Name = Path.GetFileName(path);
            var so = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
            OnnxBackend.NoSpin(so);
            so.IntraOpNumThreads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 4));   // the default (every core) starved the detector on CPU-only computers
            var available = new List<string>();
            try { available = OrtEnv.Instance().GetAvailableProviders().ToList(); } catch { }
            string provider = preferGpu ? OnnxBackend.TryGpu(so, available, log, "reid") ?? "CPU" : "CPU";
            if (provider == "CPU") so.IntraOpNumThreads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 4));
            onePerRun = provider == "DirectML";
            s = new InferenceSession(path, so);
            var meta = s.InputMetadata.First();
            inName = meta.Key;
            var d = meta.Value.Dimensions;
            bool dino = Name.StartsWith("dinov2", StringComparison.OrdinalIgnoreCase);
            h = d.Length == 4 && d[2] > 0 ? d[2] : dino ? 224 : 256;
            w = d.Length == 4 && d[3] > 0 ? d[3] : dino ? 224 : 128;   // DINOv2 exports have a fixed 16 x 16 patch grid
            scale = 1f;
            if (Name.StartsWith("person-reidentification-retail", StringComparison.OrdinalIgnoreCase)) { bgr = true; scale = 255f; mean = new float[] { 0, 0, 0 }; std = new float[] { 1, 1, 1 }; }
            string side = Path.ChangeExtension(path, ".json");
            if (File.Exists(side))
                using (var doc = JsonDocument.Parse(File.ReadAllBytes(side)))
                {
                    var r = doc.RootElement; JsonElement v;
                    if (r.TryGetProperty("width", out v)) w = v.GetInt32();
                    if (r.TryGetProperty("height", out v)) h = v.GetInt32();
                    if (r.TryGetProperty("bgr", out v)) bgr = v.GetBoolean();
                    if (r.TryGetProperty("scale", out v)) scale = (float)v.GetDouble();
                    if (r.TryGetProperty("mean", out v)) mean = v.EnumerateArray().Select(x => (float)x.GetDouble()).ToArray();
                    if (r.TryGetProperty("std", out v)) std = v.EnumerateArray().Select(x => (float)x.GetDouble()).ToArray();
                }
            // one crop through, to learn the embedding's size
            var e = Embed(new List<(byte[], int, int)> { (new byte[16 * 32 * 3], 16, 32) });
            Dim = e[0].Length;
            Note = "re-identification: " + Name + " (" + w + "x" + h + ", " + Dim + " numbers) on ONNX Runtime (" + provider + ")";
        }

        public static ReIdModel TryLoad(string choice, string file, Action<string> log, out string note)
        {
            choice = string.IsNullOrWhiteSpace(choice) ? "auto" : choice.Trim().ToLowerInvariant();
            if (choice == "off") { note = "off (config.json \"reid\": \"off\"): find-everywhere compares SigLIP embeddings and colours"; return null; }
            file = string.IsNullOrWhiteSpace(file) ? DefaultFile : file.Trim();
            string f = Models.Find(file);
            if (f == null) { note = "no re-identification model (models/" + file + "; tools/get-models fetches " + DefaultFile + "; looked in " + string.Join(", ", Models.Dirs) + "; rebuild CamWall AI after get-models): find-everywhere compares SigLIP embeddings and colours"; return null; }
            try { var m = new ReIdModel(f, choice != "onnx-cpu", log); note = m.Note; return m; }
            catch (Exception e) { note = "re-identification model " + file + " failed to load: " + e.Message; return null; }
        }

        public void Dispose() { s.Dispose(); }

        // BGR24 person crops -> unit-length embeddings
        public List<float[]> Embed(List<(byte[] px, int w, int h)> crops)
        {
            var res = new List<float[]>();
            if (crops.Count == 0) return res;
            if (onePerRun && crops.Count > 1) { foreach (var c in crops) res.Add(Embed(new List<(byte[], int, int)> { c })[0]); return res; }
            int one = 3 * w * h, n = crops.Count, plane = w * h;
            var input = new float[n * one];
            for (int i = 0; i < n; i++)
            {
                var (px, cw, ch) = crops[i];
                double sx = (double)cw / w, sy = (double)ch / h;
                for (int v = 0; v < h; v++)
                    for (int u = 0; u < w; u++)
                    {
                        SigLip.Sample(px, cw, ch, (u + 0.5) * sx - 0.5, (v + 0.5) * sy - 0.5, out float b, out float g, out float r);
                        if (bgr) { float t = r; r = b; b = t; }
                        int d = i * one + v * w + u;
                        input[d] = (r / 255f * scale - mean[0]) / std[0];
                        input[plane + d] = (g / 255f * scale - mean[1]) / std[1];
                        input[2 * plane + d] = (b / 255f * scale - mean[2]) / std[2];
                    }
            }
            long busyT0 = Stopwatch.GetTimestamp();
            lock (runLock)
                using (var r = s.Run(new[] { NamedOnnxValue.CreateFromTensor(inName, new DenseTensor<float>(input, new[] { n, 3, h, w })) }))
                { Gpus.AddBusy("reid", (Stopwatch.GetTimestamp() - busyT0) * 1000.0 / Stopwatch.Frequency);
                    var o = r.First().AsTensor<float>();
                    var od = o.Dimensions.ToArray();
                    float[] all = o is DenseTensor<float> dt ? dt.Buffer.ToArray() : o.ToArray();
                    if (od.Length == 3)
                    {
                        // tokens: the class token and the mean of the rest
                        int tk = od[1], dm = od[2];
                        for (int i = 0; i < n; i++)
                        {
                            var e = new float[2 * dm];
                            int b0 = i * tk * dm;
                            for (int k = 0; k < dm; k++) e[k] = all[b0 + k];
                            for (int t = 1; t < tk; t++) for (int k = 0; k < dm; k++) e[dm + k] += all[b0 + t * dm + k] / (tk - 1);
                            res.Add(Normalise2(e, dm));
                        }
                    }
                    else
                    {
                        int dm = all.Length / n;
                        for (int i = 0; i < n; i++) { var e = new float[dm]; Array.Copy(all, i * dm, e, 0, dm); res.Add(SigLip.Normalise(e)); }
                    }
                }
            return res;
        }

        // each half (class token, patch mean) to length 1/sqrt(2), so both count equally and the whole has length 1
        static float[] Normalise2(float[] e, int dm)
        {
            for (int part = 0; part < 2; part++)
            {
                double n = 0; for (int k = 0; k < dm; k++) n += e[part * dm + k] * e[part * dm + k];
                n = Math.Sqrt(Math.Max(n, 1e-12)) * Math.Sqrt(2);
                for (int k = 0; k < dm; k++) e[part * dm + k] = (float)(e[part * dm + k] / n);
            }
            return e;
        }
    }
}
