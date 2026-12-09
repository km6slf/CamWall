// mxbench - compares the MemryX MX3 backend with ONNX Runtime (CPU) on recorded frames, and measures latency and
// throughput. See mxbench.csproj for usage. Guarded so that CamWall.Ai.csproj, which globs every .cs file, skips it.
#if MXBENCH
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CamWall.Ai
{
    static class Program
    {
        static int Main(string[] args)
        {
            if (args.Length < 3) { Console.Error.WriteLine("usage: mxbench <frames.bgr> <width> <height> [models folder] [throughput frames]"); return 2; }
            string framesFile = args[0];
            int w = int.Parse(args[1]), h = int.Parse(args[2]);
            string models = args.Length > 3 ? args[3] : Path.Combine(AppContext.BaseDirectory, "models");
            int tpFrames = args.Length > 4 ? int.Parse(args[4]) : 500;
            var all = File.ReadAllBytes(framesFile);
            int fsz = w * h * 3, n = all.Length / fsz;
            var frames = new List<byte[]>();
            for (int i = 0; i < n; i++) { var f = new byte[fsz]; Buffer.BlockCopy(all, i * fsz, f, 0, fsz); frames.Add(f); }
            Console.WriteLine($"{n} frames of {w}x{h} from {framesFile}");
            Action<string> log = s => Console.WriteLine("  " + s);

            if (!MemryXBackend.ShimAvailable(out string why)) { Console.Error.WriteLine("MemryX: " + why); return 1; }
            using var mx = new MemryXBackend(Path.Combine(models, "memryx", "yolox_s.dfp"), log);
            Console.WriteLine($"MemryX: {mx.Device}, {mx.Workers} workers, input {mx.InputWidth}x{mx.InputHeight}");
            using var cpu = new OnnxBackend(Path.Combine(models, "yolox_s.onnx"), false, log);

            var dMx = Run(mx, frames, w, h, "MemryX", out var latMx);
            var dCpu = Run(cpu, frames, w, h, "ONNX CPU", out var latCpu);
            Compare(dCpu, dMx);

            Throughput(mx, frames, w, h, tpFrames, "MemryX");
            Throughput(cpu, frames, w, h, Math.Min(tpFrames, 100), "ONNX CPU");
            Console.WriteLine($"MemryX temperature: {mx.Temperature:F1} C");
            return 0;
        }

        // One frame at a time (what a single camera sees): latency per frame.
        static List<List<Detection>> Run(IInferenceBackend b, List<byte[]> frames, int w, int h, string name, out double[] lat)
        {
            for (int i = 0; i < 3; i++) b.Detect(frames[i % frames.Count], w, h, 0);   // warm-up
            var res = new List<List<Detection>>();
            lat = new double[frames.Count];
            for (int i = 0; i < frames.Count; i++)
            {
                var sw = Stopwatch.StartNew();
                res.Add(b.Detect(frames[i], w, h, 0));
                lat[i] = sw.Elapsed.TotalMilliseconds;
            }
            var s = lat.OrderBy(x => x).ToArray();
            Console.WriteLine($"{name} latency per frame (ms): mean {lat.Average():F1}, median {s[s.Length / 2]:F1}, p95 {s[(int)(s.Length * 0.95)]:F1}, max {s[^1]:F1}; detections {res.Sum(r => r.Count)}");
            return res;
        }

        // Backend.Workers threads submitting frames continuously: frames per second for the whole module.
        static void Throughput(IInferenceBackend b, List<byte[]> frames, int w, int h, int total, string name)
        {
            int next = -1;
            var sw = Stopwatch.StartNew();
            var threads = Enumerable.Range(0, b.Workers).Select(k => new Thread(() =>
            {
                int i;
                while ((i = Interlocked.Increment(ref next)) < total) b.Detect(frames[i % frames.Count], w, h, k);
            })).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());
            double fps = total / sw.Elapsed.TotalSeconds;
            Console.WriteLine($"{name} throughput: {total} frames, {b.Workers} worker(s): {fps:F1} fps -> {Math.Floor(fps / 5)} cameras at 5 fps");
        }

        // Greedy matching per label at IoU >= 0.5, CPU as the reference.
        static void Compare(List<List<Detection>> refD, List<List<Detection>> testD)
        {
            int matched = 0, refOnly = 0, testOnly = 0, labelMismatch = 0;
            double iouSum = 0, scoreDiff = 0;
            var perFrame = new List<string>();
            for (int f = 0; f < refD.Count; f++)
            {
                var a = refD[f]; var b = testD[f];
                var used = new bool[b.Count];
                int m = 0;
                foreach (var d in a.OrderByDescending(x => x.Score))
                {
                    int best = -1; double bi = 0.5;
                    for (int j = 0; j < b.Count; j++)
                    {
                        if (used[j] || b[j].Label != d.Label) continue;
                        double iou = Box.IoU(d.Box, b[j].Box);
                        if (iou >= bi) { bi = iou; best = j; }
                    }
                    if (best >= 0) { used[best] = true; m++; iouSum += bi; scoreDiff += Math.Abs(d.Score - b[best].Score); }
                    else
                    {
                        refOnly++;
                        // same place, other label?
                        if (b.Any(x => x.Label != d.Label && Box.IoU(d.Box, x.Box) >= 0.5)) labelMismatch++;
                    }
                }
                matched += m;
                testOnly += used.Count(u => !u);
            }
            int refTotal = refD.Sum(r => r.Count), testTotal = testD.Sum(r => r.Count);
            Console.WriteLine($"Agreement (CPU reference {refTotal} boxes, MemryX {testTotal} boxes): matched {matched} " +
                $"({100.0 * matched / Math.Max(1, refTotal):F1}% of CPU, {100.0 * matched / Math.Max(1, testTotal):F1}% of MemryX), " +
                $"CPU only {refOnly} (of which {labelMismatch} with another label), MemryX only {testOnly}; " +
                $"mean IoU of matches {iouSum / Math.Max(1, matched):F3}, mean |score diff| {scoreDiff / Math.Max(1, matched):F3}");
            int persons = refD.Sum(r => r.Count(d => d.Label == "person")), mxPersons = testD.Sum(r => r.Count(d => d.Label == "person"));
            Console.WriteLine($"Persons: CPU {persons}, MemryX {mxPersons}");
        }
    }
}
#endif
