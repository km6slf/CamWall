// CamWall AI - face models for the live face watch (FaceWatch.cs): YuNet finds faces, SFace turns one into 128 numbers.
//
//   YuNet  face_detection_yunet_2023mar.onnx (OpenCV Zoo, MIT). Input 1x3x640x640 BGR 0..255, letterboxed top-left
//          with zeros. Outputs cls/obj/bbox/kps per stride 8, 16, 32, decoded as OpenCV's FaceDetectorYN does:
//          score = sqrt(cls * obj), box centre = (cell + d) * stride, size = exp(d) * stride, five landmarks
//          (right eye, left eye, nose tip, right and left mouth corner, as seen from the person, so the first eye is
//          the one on the left of the picture).
//   SFace  face_recognition_sface_2021dec.onnx (OpenCV Zoo, Apache-2.0). Input 1x3x112x112 RGB 0..255 of a face
//          aligned to the ArcFace five-point template; output 1x128. Faces are compared by cosine similarity; OpenCV
//          documents 0.363 as SFace's cosine threshold, FaceWatch uses a stricter default (0.45).
//
// Both run on ONNX Runtime's CPU provider: they are small (YuNet about 5 ms, SFace about 10 ms a face on a laptop).
// TODO(MX3): compile YuNet and SFace for the MemryX MX3 (mx_nc) and run them there when the detector does.
//
// Pictures in and out are BGR24 byte arrays, like the rest of CamWall AI. Photos are decoded with ffmpeg (the same
// program that decodes the video) from memory through a pipe; nothing is written to disk.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace CamWall.Ai
{
    // One face in picture pixels: box and the five landmarks (x, y pairs).
    public class FaceBox
    {
        public double X, Y, W, H;
        public float Score;
        public double[] Lm = new double[10];
        public double Cx { get { return X + W / 2; } }
        public double Cy { get { return Y + H / 2; } }
    }

    public class FaceQuality
    {
        public bool Ok;
        public string Reason;        // why not, in words for the operator
        public int WidthPx;
        public double YawDeg, Sharpness, Rank;   // Rank: higher is a better picture of the face
    }

    public class FaceModels : IDisposable
    {
        public const string DetectorFile = "face_detection_yunet_2023mar.onnx", RecognizerFile = "face_recognition_sface_2021dec.onnx";
        // the quality gate (enrolment and live)
        public static int MinWidthPx = 64;
        public static double MaxYawDeg = 35, MinSharpness = 60, MinScore = 0.80f;
        public static float DetectScore = 0.6f, NmsIou = 0.3f;

        readonly InferenceSession det, rec;
        readonly string detIn, recIn;
        readonly int detW, detH;
        public string Note { get; private set; }

        // The five-point template SFace was trained with (112 x 112).
        static readonly double[] Template = { 38.2946, 51.6963, 73.5318, 51.5014, 56.0252, 71.7366, 41.5493, 92.3655, 70.7299, 92.2041 };

        FaceModels(string detPath, string recPath, bool gpu, Action<string> log)
        {
            var so = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
            OnnxBackend.NoSpin(so);
            so.IntraOpNumThreads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 4));
            // the chosen GPU (Gpu.cs) when there is one; FaceWatch runs these under a lock, so one run at a time (DirectML)
            string provider = gpu ? OnnxBackend.TryGpu(so, null, log, "face") ?? "CPU" : "CPU";
            det = new InferenceSession(detPath, so);
            rec = new InferenceSession(recPath, so);
            // SFace lists its weights as graph inputs too: take the picture input by name
            detIn = det.InputMetadata.ContainsKey("input") ? "input" : det.InputMetadata.Keys.First();
            recIn = rec.InputMetadata.ContainsKey("data") ? "data" : rec.InputMetadata.Keys.First();
            var d = det.InputMetadata[detIn].Dimensions;
            detH = d.Length == 4 && d[2] > 0 ? d[2] : 640;
            detW = d.Length == 4 && d[3] > 0 ? d[3] : 640;
            Note = "YuNet " + detW + "x" + detH + " and SFace on ONNX Runtime (" + (provider == "CPU" ? "CPU, " + so.IntraOpNumThreads + " threads" : Gpus.DeviceText(provider)) + ")";
        }

        // null (with a note) when the model files are missing; tools/get-models fetches them.
        public static FaceModels TryLoad(Action<string> log, out string note)
        {
            string d = Models.Find(DetectorFile), r = Models.Find(RecognizerFile);
            if (d == null || r == null) { note = "face models missing (models/" + DetectorFile + ", models/" + RecognizerFile + "): run tools/get-models"; log("face watch: " + note); return null; }
            try { var m = new FaceModels(d, r, true, log); note = m.Note; log("face watch: " + note); return m; }
            catch (Exception e) when (!Gpus.Off) { log("face watch: face models failed on the GPU (" + e.Message + "), trying the CPU"); Gpus.Failed("face", e.Message); }
            catch (Exception e) { note = "face models failed to load: " + e.Message; log("face watch: " + note); return null; }
            try { var m = new FaceModels(d, r, false, log); note = m.Note; log("face watch: " + note); return m; }
            catch (Exception e) { note = "face models failed to load: " + e.Message; log("face watch: " + note); return null; }
        }

        public void Dispose() { det.Dispose(); rec.Dispose(); }

        // ---- detection: faces inside a region of the picture (x0, y0, rw, rh in pixels), in picture pixels
        public List<FaceBox> Detect(byte[] bgr, int w, int h, int x0, int y0, int rw, int rh, float minScore)
        {
            x0 = Math.Max(0, x0); y0 = Math.Max(0, y0);
            rw = Math.Min(rw, w - x0); rh = Math.Min(rh, h - y0);
            var res = new List<FaceBox>();
            if (rw < 16 || rh < 16) return res;
            double s = Math.Min((double)detW / rw, (double)detH / rh);
            if (s > 4) s = 4;   // a tiny region gains nothing from more enlargement
            int sw = Math.Min(detW, (int)(rw * s)), sh = Math.Min(detH, (int)(rh * s));
            var input = new float[3 * detW * detH];
            int plane = detW * detH;
            for (int y = 0; y < sh; y++)
            {
                double sy = y0 + (y + 0.5) / s - 0.5;
                for (int x = 0; x < sw; x++)
                {
                    double sx = x0 + (x + 0.5) / s - 0.5;
                    Sample(bgr, w, h, sx, sy, out float b, out float g, out float r);
                    int o = y * detW + x;
                    input[o] = b; input[plane + o] = g; input[2 * plane + o] = r;
                }
            }
            var t = new DenseTensor<float>(input, new[] { 1, 3, detH, detW });
            long t0 = Stopwatch.GetTimestamp();
            using (var outs = det.Run(new[] { NamedOnnxValue.CreateFromTensor(detIn, t) }))
            {
                Gpus.AddBusy("face", (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency);
                var byName = new Dictionary<string, float[]>();
                foreach (var o in outs) byName[o.Name] = o.AsTensor<float>().ToArray();
                foreach (int stride in new[] { 8, 16, 32 })
                {
                    float[] cls, obj, bb, kps;
                    if (!byName.TryGetValue("cls_" + stride, out cls) || !byName.TryGetValue("obj_" + stride, out obj) ||
                        !byName.TryGetValue("bbox_" + stride, out bb) || !byName.TryGetValue("kps_" + stride, out kps)) continue;
                    int cols = detW / stride, rows = detH / stride;
                    for (int r = 0; r < rows; r++)
                        for (int c = 0; c < cols; c++)
                        {
                            int i = r * cols + c;
                            if (i >= cls.Length) break;
                            float sc = (float)Math.Sqrt(Clamp01(cls[i]) * Clamp01(obj[i]));
                            if (sc < minScore) continue;
                            double cx = (c + bb[i * 4]) * stride, cy = (r + bb[i * 4 + 1]) * stride;
                            double bw = Math.Exp(bb[i * 4 + 2]) * stride, bh = Math.Exp(bb[i * 4 + 3]) * stride;
                            var f = new FaceBox { X = (cx - bw / 2) / s + x0, Y = (cy - bh / 2) / s + y0, W = bw / s, H = bh / s, Score = sc };
                            for (int n = 0; n < 5; n++)
                            {
                                f.Lm[2 * n] = (kps[i * 10 + 2 * n] + c) * stride / s + x0;
                                f.Lm[2 * n + 1] = (kps[i * 10 + 2 * n + 1] + r) * stride / s + y0;
                            }
                            res.Add(f);
                        }
                }
            }
            return Nms(res);
        }

        static float Clamp01(float v) { return v < 0 ? 0 : v > 1 ? 1 : v; }

        static List<FaceBox> Nms(List<FaceBox> c)
        {
            c.Sort((a, b) => b.Score.CompareTo(a.Score));
            var keep = new List<FaceBox>();
            foreach (var f in c)
            {
                bool dup = false;
                foreach (var k in keep) if (Box.IoU(new Box(f.X, f.Y, f.X + f.W, f.Y + f.H), new Box(k.X, k.Y, k.X + k.W, k.Y + k.H)) > NmsIou) { dup = true; break; }
                if (!dup) keep.Add(f);
                if (keep.Count >= 50) break;
            }
            return keep;
        }

        // ---- alignment: the five landmarks onto SFace's template (least-squares similarity), 112 x 112 BGR
        public static byte[] Align(byte[] bgr, int w, int h, double[] lm)
        {
            double msx = 0, msy = 0, mdx = 0, mdy = 0;
            for (int i = 0; i < 5; i++) { msx += lm[2 * i]; msy += lm[2 * i + 1]; mdx += Template[2 * i]; mdy += Template[2 * i + 1]; }
            msx /= 5; msy /= 5; mdx /= 5; mdy /= 5;
            double a = 0, b = 0, norm = 0;
            for (int i = 0; i < 5; i++)
            {
                double sx = lm[2 * i] - msx, sy = lm[2 * i + 1] - msy, dx = Template[2 * i] - mdx, dy = Template[2 * i + 1] - mdy;
                a += sx * dx + sy * dy; b += sx * dy - sy * dx; norm += sx * sx + sy * sy;
            }
            if (norm < 1e-6) norm = 1e-6;
            double c = a / norm, s = b / norm;               // template = [c -s; s c] * landmark + t
            double tx = mdx - (c * msx - s * msy), ty = mdy - (s * msx + c * msy);
            double det = c * c + s * s;
            var o = new byte[112 * 112 * 3];
            for (int v = 0; v < 112; v++)
                for (int u = 0; u < 112; u++)
                {
                    double px = u - tx, py = v - ty;
                    double sx = (c * px + s * py) / det, sy = (-s * px + c * py) / det;
                    Sample(bgr, w, h, sx, sy, out float bb, out float gg, out float rr);
                    int k = (v * 112 + u) * 3;
                    o[k] = (byte)bb; o[k + 1] = (byte)gg; o[k + 2] = (byte)rr;
                }
            return o;
        }

        // bilinear sample; black outside the picture
        static void Sample(byte[] p, int w, int h, double x, double y, out float b, out float g, out float r)
        {
            int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
            double fx = x - x0, fy = y - y0;
            b = g = r = 0;
            for (int j = 0; j < 2; j++)
                for (int i = 0; i < 2; i++)
                {
                    int xx = x0 + i, yy = y0 + j;
                    if (xx < 0 || yy < 0 || xx >= w || yy >= h) continue;
                    double wt = (i == 0 ? 1 - fx : fx) * (j == 0 ? 1 - fy : fy);
                    int k = (yy * w + xx) * 3;
                    b += (float)(p[k] * wt); g += (float)(p[k + 1] * wt); r += (float)(p[k + 2] * wt);
                }
        }

        // ---- the embedding: 128 numbers, scaled to length 1 so a dot product is the cosine similarity
        public float[] Embed(byte[] aligned)
        {
            var input = new float[3 * 112 * 112];
            int plane = 112 * 112;
            for (int i = 0; i < plane; i++)
            {
                input[i] = aligned[i * 3 + 2];               // R
                input[plane + i] = aligned[i * 3 + 1];       // G
                input[2 * plane + i] = aligned[i * 3];       // B
            }
            var t = new DenseTensor<float>(input, new[] { 1, 3, 112, 112 });
            long t0 = Stopwatch.GetTimestamp();
            using (var outs = rec.Run(new[] { NamedOnnxValue.CreateFromTensor(recIn, t) }))
            {
                Gpus.AddBusy("face", (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency);
                var e = outs.First().AsTensor<float>().ToArray();
                double n = 0; foreach (var v in e) n += v * v;
                n = Math.Sqrt(Math.Max(n, 1e-12));
                for (int i = 0; i < e.Length; i++) e[i] = (float)(e[i] / n);
                return e;
            }
        }

        public static double Cosine(float[] a, float[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return 0;
            double d = 0; for (int i = 0; i < a.Length; i++) d += a[i] * b[i];
            return d;
        }

        public static byte[] EmbeddingBytes(float[] e) { var b = new byte[e.Length * 4]; Buffer.BlockCopy(e, 0, b, 0, b.Length); return b; }
        public static float[] EmbeddingOf(byte[] b) { if (b == null || b.Length % 4 != 0) return null; var e = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, e, 0, b.Length); return e; }

        // ---- the quality gate: one usable face (the caller counts faces), wide enough, roughly frontal, sharp enough
        public static FaceQuality Check(FaceBox f, byte[] aligned)
        {
            var q = new FaceQuality { WidthPx = (int)Math.Round(f.W), YawDeg = Yaw(f.Lm), Sharpness = Sharpness(aligned) };
            if (f.Score < MinScore) q.Reason = "the face is not clear enough (detector score " + Math.Round(f.Score, 2) + ")";
            else if (q.WidthPx < MinWidthPx) q.Reason = "the face is too small (" + q.WidthPx + " px wide, at least " + MinWidthPx + " px needed)";
            else if (Math.Abs(q.YawDeg) > MaxYawDeg) q.Reason = "the face is turned too far to the side (about " + Math.Round(Math.Abs(q.YawDeg)) + " degrees; under " + MaxYawDeg + " needed)";
            else if (q.Sharpness < MinSharpness) q.Reason = "the face is blurred (sharpness " + Math.Round(q.Sharpness) + ", at least " + MinSharpness + " needed)";
            q.Ok = q.Reason == null;
            q.Rank = f.Score * Math.Min(1, q.WidthPx / 160.0) * Math.Min(1, q.Sharpness / 300.0) * (1 - Math.Abs(q.YawDeg) / 90);
            return q;
        }

        // Head turn from the landmarks: how far the nose tip sits from the middle of the eyes, along the eye line, in
        // half eye-distances; a nose tip about 0.75 half eye-distances in front of the eyes turns that into degrees.
        public static double Yaw(double[] lm)
        {
            double ex = lm[2] - lm[0], ey = lm[3] - lm[1];
            double iod = Math.Sqrt(ex * ex + ey * ey);
            if (iod < 1e-3) return 90;
            double mx = (lm[0] + lm[2]) / 2, my = (lm[1] + lm[3]) / 2;
            double r = ((lm[4] - mx) * ex + (lm[5] - my) * ey) / iod / (iod / 2);
            return Math.Atan(r / 0.75) * 180 / Math.PI;
        }

        // Variance of the Laplacian over the middle of the aligned face (grey levels): low means blurred.
        public static double Sharpness(byte[] a)
        {
            const int N = 112, M0 = 20, M1 = 92;
            var g = new double[N * N];
            for (int i = 0; i < N * N; i++) g[i] = 0.114 * a[i * 3] + 0.587 * a[i * 3 + 1] + 0.299 * a[i * 3 + 2];
            double sum = 0, sum2 = 0; int n = 0;
            for (int y = M0; y < M1; y++)
                for (int x = M0; x < M1; x++)
                {
                    double l = g[(y - 1) * N + x] + g[(y + 1) * N + x] + g[y * N + x - 1] + g[y * N + x + 1] - 4 * g[y * N + x];
                    sum += l; sum2 += l * l; n++;
                }
            double m = sum / n;
            return sum2 / n - m * m;
        }

        // A square crop around a face (1.6 x its size), resized to size x size: thumbnails for the operator.
        public static byte[] FaceCrop(byte[] bgr, int w, int h, FaceBox f, int size)
        {
            double side = Math.Max(f.W, f.H) * 1.6, x0 = f.Cx - side / 2, y0 = f.Cy - side / 2;
            var o = new byte[size * size * 3];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    Sample(bgr, w, h, x0 + (x + 0.5) * side / size - 0.5, y0 + (y + 0.5) * side / size - 0.5, out float b, out float g, out float r);
                    int k = (y * size + x) * 3;
                    o[k] = (byte)b; o[k + 1] = (byte)g; o[k + 2] = (byte)r;
                }
            return o;
        }
    }

    // Pictures without an image library: BMP out (browsers show it), and photos in through ffmpeg.
    public static class Picture
    {
        public static byte[] Bmp(byte[] bgr, int w, int h)
        {
            int stride = (w * 3 + 3) & ~3, size = 54 + stride * h;
            var o = new byte[size];
            o[0] = (byte)'B'; o[1] = (byte)'M';
            BitConverter.GetBytes(size).CopyTo(o, 2); BitConverter.GetBytes(54).CopyTo(o, 10);
            BitConverter.GetBytes(40).CopyTo(o, 14); BitConverter.GetBytes(w).CopyTo(o, 18); BitConverter.GetBytes(h).CopyTo(o, 22);
            BitConverter.GetBytes((short)1).CopyTo(o, 26); BitConverter.GetBytes((short)24).CopyTo(o, 28);
            BitConverter.GetBytes(stride * h).CopyTo(o, 34);
            for (int y = 0; y < h; y++) Buffer.BlockCopy(bgr, y * w * 3, o, 54 + (h - 1 - y) * stride, w * 3);
            return o;
        }

        // A 24-bit BMP (as ffmpeg's bmp encoder writes it) back to BGR24.
        static byte[] FromBmp(byte[] b, out int w, out int h)
        {
            w = h = 0;
            if (b == null || b.Length < 54 || b[0] != 'B' || b[1] != 'M') return null;
            int off = BitConverter.ToInt32(b, 10), bw = BitConverter.ToInt32(b, 18), bh = BitConverter.ToInt32(b, 22), bpp = BitConverter.ToInt16(b, 28);
            if (bpp != 24 || bw <= 0 || bh == 0) return null;
            bool topDown = bh < 0; bh = Math.Abs(bh);
            int stride = (bw * 3 + 3) & ~3;
            if (off + (long)stride * bh > b.Length) return null;
            var o = new byte[bw * bh * 3];
            for (int y = 0; y < bh; y++) Buffer.BlockCopy(b, off + (topDown ? y : bh - 1 - y) * stride, o, y * bw * 3, bw * 3);
            w = bw; h = bh;
            return o;
        }

        // Decode a photo (JPEG, PNG, WebP...) held in memory: ffmpeg reads it on stdin and writes a BMP on stdout, no
        // larger than maxSide on its long side. Returns null with a reason when it isn't a picture.
        public static byte[] Decode(byte[] photo, int maxSide, out int w, out int h, out string error)
        {
            w = h = 0; error = null;
            if (Ffmpeg.Path == null) { error = "ffmpeg is not available on the CamWall AI computer"; return null; }
            try
            {
                var p = ChildProcesses.Start(new ProcessStartInfo {
                    FileName = Ffmpeg.Path, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    Arguments = "-hide_banner -loglevel error -nostdin -i pipe:0 -frames:v 1 " +
                                "-vf \"scale=w='min(" + maxSide + ",iw)':h='min(" + maxSide + ",ih)':force_original_aspect_ratio=decrease\" " +
                                "-pix_fmt bgr24 -c:v bmp -f image2pipe pipe:1" });
                // ffmpeg is started with -nostdin for keyboard input only; pipe:0 still reads the photo
                var writer = Task.Run(() => { try { p.StandardInput.BaseStream.Write(photo, 0, photo.Length); p.StandardInput.Close(); } catch { } });
                var err = p.StandardError.ReadToEndAsync();
                var ms = new MemoryStream();
                var copy = Task.Run(() => p.StandardOutput.BaseStream.CopyTo(ms));
                if (!p.WaitForExit(20000)) { try { p.Kill(); } catch { } error = "the photo took too long to decode"; return null; }
                copy.Wait(5000); writer.Wait(1000);
                var px = FromBmp(ms.ToArray(), out w, out h);
                if (px == null) error = "this file is not a photo CamWall AI can read" + (err.Result.Length > 0 ? " (" + err.Result.Trim().Split('\n')[0] + ")" : "");
                return px;
            }
            catch (Exception e) { error = "the photo could not be decoded: " + e.Message; return null; }
        }
    }
}
