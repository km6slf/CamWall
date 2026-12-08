using System.Diagnostics;
// CamWall AI - search embeddings: SigLIP (google/siglip-base-patch16-224, Apache-2.0) image and text encoders on ONNX
// Runtime, and its SentencePiece (Unigram) tokenizer, so a text query and a person crop land in the same 768-number
// space. Cosine similarity ranks crops for a query; zero-shot prompts ("a person wearing a hat") give clothing
// attributes without a trained attribute dataset (Crops.cs).
//
// Files (models/, see models/README.md; tools/get-models fetches them):
//   siglip_vision.onnx     image encoder, pixel_values Nx3x224x224 RGB, (x/255 - 0.5) / 0.5  ->  pooler_output Nx768
//   siglip_text.onnx       text encoder, input_ids Nx64 int64 (padded with </s> = 1 to 64)  ->  pooler_output Nx768
//   siglip_tokenizer.json  the tokenizer (Hugging Face tokenizers format, Unigram model, 32,000 pieces)
// ONNX exports by Xenova (Transformers.js) of Google's weights; get-models takes the 8-bit (dynamically quantised)
// pair by default (99 + 111 MB; on this laptop's CPU about 50-90 ms an image). The float32 export (372 + 441 MB) can
// replace them under the same names (see models/README.md).
//
// Where it runs, config.json "search" (or CAMWALL_AI_SEARCH): auto | onnx | onnx-cpu | off (default auto). auto and
// onnx use the detector's choice of GPU execution provider (DirectML, CUDA, OpenVINO, CoreML) for the image encoder,
// else the CPU; the text encoder always runs on the CPU (a query or a prompt now and then). The MemryX MX3 does not
// run SigLIP: its attention multiplies two activations, which the MX3 compiler rejects (see docs/search.md).
//
// Logit scale and bias (exp(4.76500) = 117.33 and -12.9324, read from google/siglip-base-patch16-224's weights) turn a
// cosine into SigLIP's own match probability: sigmoid(cos * 117.33 - 12.93).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace CamWall.Ai
{
    public class SigLip : IDisposable
    {
        public const string VisionFile = "siglip_vision.onnx", TextFile = "siglip_text.onnx", TokenizerFile = "siglip_tokenizer.json";
        public const int Size = 224, Dim = 768, TextLen = 64;
        public const double LogitScale = 117.3308, LogitBias = -12.9324;

        readonly InferenceSession vis, txt;
        readonly string visIn, txtIn;
        readonly bool onePerRun;
        readonly SigLipTokenizer tok;
        readonly object visLock = new object(), txtLock = new object();
        public string Provider { get; private set; }
        public string Note { get; private set; }

        SigLip(string visPath, string txtPath, string tokPath, bool preferGpu, Action<string> log)
        {
            tok = new SigLipTokenizer(tokPath);
            var so = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
            OnnxBackend.NoSpin(so);
            var available = new List<string>();
            try { available = OrtEnv.Instance().GetAvailableProviders().ToList(); } catch { }
            string provider = preferGpu ? OnnxBackend.TryGpu(so, available, log, "search") ?? "CPU" : "CPU";
            if (provider == "CPU") so.IntraOpNumThreads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 4));
            if (provider == "DirectML") { so.AddFreeDimensionOverrideByName("batch_size", 1); onePerRun = true; }
            vis = new InferenceSession(visPath, so);
            visIn = vis.InputMetadata.Keys.First();
            var tso = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
            OnnxBackend.NoSpin(tso);
            tso.IntraOpNumThreads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 4));
            txt = new InferenceSession(txtPath, tso);
            txtIn = txt.InputMetadata.Keys.First();
            Provider = provider;
            Note = "SigLIP base/16 (" + Path.GetFileName(visPath) + ", " + new FileInfo(visPath).Length / 1048576 + " MB) on ONNX Runtime (" + provider +
                   (provider == "CPU" ? ", " + so.IntraOpNumThreads + " threads" : "") + "); text encoder on the CPU";
        }

        // null (with a note) when off or the files are missing.
        public static SigLip TryLoad(string choice, Action<string> log, out string note)
        {
            choice = string.IsNullOrWhiteSpace(choice) ? "auto" : choice.Trim().ToLowerInvariant();
            if (choice == "off") { note = "off (config.json \"search\": \"off\")"; return null; }
            string v = Models.Find(VisionFile), t = Models.Find(TextFile), k = Models.Find(TokenizerFile);
            if (v == null || t == null || k == null) { note = "search models missing (models/" + VisionFile + ", " + TextFile + ", " + TokenizerFile + "): run tools/get-models"; return null; }
            // CPU unless "search": "gpu": the int8 SigLIP model crashes the whole process (access violation, not an
            // exception) when DirectML 1.24 loads it, so a GPU is opt-in, for a float model or another runtime
            try { var s = new SigLip(v, t, k, choice == "gpu", log); note = s.Note; return s; }
            catch (Exception e) { note = "search models failed to load: " + e.Message; return null; }
        }

        public void Dispose() { vis.Dispose(); txt.Dispose(); }

        // ---- images: each crop (BGR24) padded to a square with mid grey, resized to 224 x 224
        public List<float[]> EmbedImages(List<(byte[] px, int w, int h)> crops)
        {
            var res = new List<float[]>();
            if (crops.Count == 0) return res;
            if (onePerRun && crops.Count > 1)
            {
                foreach (var c in crops) res.Add(EmbedImages(new List<(byte[], int, int)> { c })[0]);
                return res;
            }
            int one = 3 * Size * Size, n = crops.Count;
            var input = new float[n * one];
            for (int i = 0; i < n; i++) Prepare(crops[i].px, crops[i].w, crops[i].h, input, i * one);
            var tensor = new DenseTensor<float>(input, new[] { n, 3, Size, Size });
            long busyT0 = Stopwatch.GetTimestamp();
            lock (visLock)
                using (var r = vis.Run(new[] { NamedOnnxValue.CreateFromTensor(visIn, tensor) }))
                { Gpus.AddBusy("search", (Stopwatch.GetTimestamp() - busyT0) * 1000.0 / Stopwatch.Frequency);
                    var o = r.First(x => x.Name == "pooler_output").AsTensor<float>();
                    float[] all = o is DenseTensor<float> dt ? dt.Buffer.ToArray() : o.ToArray();
                    for (int i = 0; i < n; i++) { var e = new float[Dim]; Array.Copy(all, i * Dim, e, 0, Dim); res.Add(Normalise(e)); }
                }
            return res;
        }

        public static void Prepare(byte[] bgr, int w, int h, float[] dst, int off)
        {
            int side = Math.Max(w, h);
            double s = (double)side / Size, ox = (side - w) / 2.0, oy = (side - h) / 2.0;
            int plane = Size * Size;
            for (int v = 0; v < Size; v++)
            {
                double y = (v + 0.5) * s - 0.5 - oy;
                for (int u = 0; u < Size; u++)
                {
                    double x = (u + 0.5) * s - 0.5 - ox;
                    float b = 127, g = 127, r = 127;
                    if (x >= -0.5 && y >= -0.5 && x <= w - 0.5 && y <= h - 0.5) Sample(bgr, w, h, x, y, out b, out g, out r);
                    int d = off + v * Size + u;
                    dst[d] = r / 127.5f - 1f; dst[plane + d] = g / 127.5f - 1f; dst[2 * plane + d] = b / 127.5f - 1f;
                }
            }
        }

        // bilinear, edges clamped
        internal static void Sample(byte[] p, int w, int h, double x, double y, out float b, out float g, out float r)
        {
            if (x < 0) x = 0; if (y < 0) y = 0; if (x > w - 1) x = w - 1; if (y > h - 1) y = h - 1;
            int x0 = (int)x, y0 = (int)y, x1 = Math.Min(w - 1, x0 + 1), y1 = Math.Min(h - 1, y0 + 1);
            float fx = (float)(x - x0), fy = (float)(y - y0);
            int a = (y0 * w + x0) * 3, bq = (y0 * w + x1) * 3, c = (y1 * w + x0) * 3, d = (y1 * w + x1) * 3;
            float w00 = (1 - fx) * (1 - fy), w01 = fx * (1 - fy), w10 = (1 - fx) * fy, w11 = fx * fy;
            b = p[a] * w00 + p[bq] * w01 + p[c] * w10 + p[d] * w11;
            g = p[a + 1] * w00 + p[bq + 1] * w01 + p[c + 1] * w10 + p[d + 1] * w11;
            r = p[a + 2] * w00 + p[bq + 2] * w01 + p[c + 2] * w10 + p[d + 2] * w11;
        }

        // ---- text
        public float[] EmbedText(string text) { return EmbedTexts(new List<string> { text })[0]; }

        public List<float[]> EmbedTexts(List<string> texts)
        {
            var res = new List<float[]>();
            for (int start = 0; start < texts.Count; start += 16)
            {
                int n = Math.Min(16, texts.Count - start);
                var ids = new long[n * TextLen];
                for (int i = 0; i < n; i++) { var t = tok.Encode(texts[start + i], TextLen); for (int j = 0; j < TextLen; j++) ids[i * TextLen + j] = t[j]; }
                var tensor = new DenseTensor<long>(ids, new[] { n, TextLen });
                long busyT0 = Stopwatch.GetTimestamp();
                lock (txtLock)
                    using (var r = txt.Run(new[] { NamedOnnxValue.CreateFromTensor(txtIn, tensor) }))
                    { Gpus.AddBusy("search", (Stopwatch.GetTimestamp() - busyT0) * 1000.0 / Stopwatch.Frequency);
                        var o = r.First(x => x.Name == "pooler_output").AsTensor<float>();
                        float[] all = o is DenseTensor<float> dt ? dt.Buffer.ToArray() : o.ToArray();
                        for (int i = 0; i < n; i++) { var e = new float[Dim]; Array.Copy(all, i * Dim, e, 0, Dim); res.Add(Normalise(e)); }
                    }
            }
            return res;
        }

        public int[] Tokens(string text) { return tok.Encode(text, TextLen); }

        // SigLIP's own match probability for a cosine similarity
        public static double Prob(double cos) { return 1.0 / (1.0 + Math.Exp(-(cos * LogitScale + LogitBias))); }

        public static float[] Normalise(float[] e)
        {
            double n = 0; foreach (var v in e) n += v * v;
            n = Math.Sqrt(Math.Max(n, 1e-12));
            for (int i = 0; i < e.Length; i++) e[i] = (float)(e[i] / n);
            return e;
        }

        public static double Dot(float[] a, float[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return 0;
            double d = 0; for (int i = 0; i < a.Length; i++) d += a[i] * b[i];
            return d;
        }
    }

    // SigLIP's tokenizer: lower case, punctuation to spaces (as Hugging Face's SiglipTokenizer canonicalises text),
    // "▁" for spaces with one in front (Metaspace), then the most probable split into pieces (Viterbi over the Unigram
    // model's log probabilities), </s> (1) at the end, padded with </s> to the fixed length the model was trained with.
    public class SigLipTokenizer
    {
        const int Eos = 1, Unk = 2;
        readonly Dictionary<string, (int id, float score)> pieces = new Dictionary<string, (int, float)>(StringComparer.Ordinal);
        readonly int maxLen;
        readonly float unkScore;

        public SigLipTokenizer(string path)
        {
            using (var doc = JsonDocument.Parse(File.ReadAllBytes(path)))
            {
                var model = doc.RootElement.GetProperty("model");
                if (model.GetProperty("type").GetString() != "Unigram") throw new Exception("not a Unigram tokenizer");
                int id = 0; float min = 0;
                foreach (var e in model.GetProperty("vocab").EnumerateArray())
                {
                    string p = e[0].GetString(); float sc = (float)e[1].GetDouble();
                    if (!pieces.ContainsKey(p)) pieces[p] = (id, sc);
                    maxLen = Math.Max(maxLen, p.Length); min = Math.Min(min, sc);
                    id++;
                }
                unkScore = min - 10;
            }
        }

        public static string Canonical(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in (s ?? "").ToLowerInvariant()) sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : ' ');
            return System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
        }

        public int[] Encode(string text, int len)
        {
            string s = "▁" + Canonical(text).Replace(' ', '▁');
            int n = s.Length;
            var best = new float[n + 1]; var from = new int[n + 1]; var idAt = new int[n + 1];
            for (int i = 1; i <= n; i++) best[i] = float.NegativeInfinity;
            for (int i = 0; i < n; i++)
            {
                if (float.IsNegativeInfinity(best[i])) continue;
                bool any = false;
                for (int l = 1; l <= maxLen && i + l <= n; l++)
                {
                    (int id, float score) p;
                    if (!pieces.TryGetValue(s.Substring(i, l), out p)) continue;
                    any |= l == 1;
                    float v = best[i] + p.score;
                    if (v > best[i + l]) { best[i + l] = v; from[i + l] = i; idAt[i + l] = p.id; }
                }
                if (!any && best[i] + unkScore > best[i + 1]) { best[i + 1] = best[i] + unkScore; from[i + 1] = i; idAt[i + 1] = Unk; }
            }
            var ids = new List<int>();
            for (int i = n; i > 0; i = from[i]) ids.Add(idAt[i]);
            ids.Reverse();
            if (ids.Count > len - 1) ids.RemoveRange(len - 1, ids.Count - (len - 1));
            ids.Add(Eos);
            while (ids.Count < len) ids.Add(Eos);
            return ids.ToArray();
        }
    }
}
