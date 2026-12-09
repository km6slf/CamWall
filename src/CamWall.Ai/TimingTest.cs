// CamWall AI - frame time check: CamWallAI --timing-test [bar | <url>] [seconds] [fps] [--no-hw | --hw <name>]
//
// Decodes a "moving bar" picture through the real FrameSource and compares the time each frame is stamped with
// (what the overlays and the recorded boxes carry) with the time the frame was made. The bar's position is the
// wall-clock time when the frame was made: a white bar 8 px wide (soft edges, read to a fraction of a pixel) on a
// 320x180 black picture, its left edge at (unix seconds * 25) mod 312 px: a pixel is 40 ms, the cycle 12.48 s. "bar" makes the picture here (no network); for a camera-like
// test, publish the same picture to an RTSP server and give its address:
//
//   ffmpeg -f lavfi -i "color=c=black:s=320x180:r=15,realtime,setpts=RTCTIME/(1000000*TB),
//     geq=lum='16+219*clip(4.5-abs(X+0.5-mod(T*25\,312)-4)\,0\,1)':cb=128:cr=128,setpts=N/(15*TB),format=yuv420p"
//     -c:v libx264 -tune zerolatency -g 15 -f rtsp -rtsp_transport tcp rtsp://127.0.0.1:8554/bar
//
// Prints, per second, the stamp error (stamp minus the time the frame was made) and the arrival error (when .NET got
// the frame minus that time), then the median and spread. The source's own encode and network delay are in both.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;

namespace CamWall.Ai
{
    public static class TimingTest
    {
        public const string BarSource = "lavfi:color=c=black:s=320x180:r=15,realtime,setpts=RTCTIME/(1000000*TB)," +
            "geq=lum='16+219*clip(4.5-abs(X+0.5-mod(T*25\\,312)-4)\\,0\\,1)':cb=128:cr=128,setpts=N/(15*TB),format=yuv420p";

        public static int Run(List<string> a)
        {
            int i = a.IndexOf("--timing-test");
            string url = i + 1 < a.Count && !a[i + 1].StartsWith("--") ? a[i + 1] : "bar";
            if (url == "bar") url = BarSource;
            double secs = i + 2 < a.Count ? double.Parse(a[i + 2], CultureInfo.InvariantCulture) : 20;
            double fps = i + 3 < a.Count ? double.Parse(a[i + 3], CultureInfo.InvariantCulture) : 5;
            string work = Path.Combine(Path.GetTempPath(), "camwall-ai-timing");
            Directory.CreateDirectory(work);
            Ffmpeg.Init(null, AppContext.BaseDirectory, work, Console.WriteLine);
            if (a.Contains("--no-hw")) Ffmpeg.HwAccel = null;
            int hi = a.IndexOf("--hw");
            if (hi >= 0 && hi + 1 < a.Count) Ffmpeg.HwAccel = a[hi + 1];
            if (Ffmpeg.Path == null) return 2;

            var stampErr = new List<double>(); var arriveErr = new List<double>(); var gaps = new List<double>();
            long lastStamp = 0; int unreadable = 0;
            var src = new FrameSource("timing", new SourceSpec { Url = url, Width = 320, Height = 180 }, 640, 640, fps) { Log = Console.WriteLine };
            src.OnFrame = (bgr, w, h, stamp) =>
            {
                long arrival = Crypto.NowMs();
                double m = BarLeft(bgr, w, h);
                if (double.IsNaN(m)) { unreadable++; return; }
                double made = MadeAt(m, stamp);
                if (Environment.GetEnvironmentVariable("CAMWALL_TIMING_DEBUG") != null) Console.WriteLine("    bar " + m.ToString("0.00") + " stamp " + stamp + " arrival " + arrival + " err " + (stamp - made).ToString("0"));
                lock (stampErr)
                {
                    stampErr.Add(stamp - made); arriveErr.Add(arrival - made);
                    if (lastStamp > 0) gaps.Add(stamp - lastStamp);
                    lastStamp = stamp;
                }
            };
            Console.WriteLine("source: " + (url == BarSource ? "bar (made here)" : url) + ", " + fps + " fps, " + (Ffmpeg.HwAccel ?? "software") + " decoding");
            src.Start();
            var until = DateTime.UtcNow.AddSeconds(secs);
            int shown = 0;
            while (DateTime.UtcNow < until)
            {
                Thread.Sleep(1000);
                lock (stampErr)
                {
                    if (stampErr.Count == shown) { Console.WriteLine("  (no frames yet: " + src.State + " " + src.LastError + ")"); continue; }
                    var s = stampErr.GetRange(shown, stampErr.Count - shown); var r = arriveErr.GetRange(shown, arriveErr.Count - shown);
                    shown = stampErr.Count;
                    Console.WriteLine("  " + s.Count + " frames: stamp error " + Median(s).ToString("0") + " ms (" + Min(s).ToString("0") + ".." + Max(s).ToString("0") +
                        "), arrival " + Median(r).ToString("0") + " ms");
                }
            }
            src.Stop();
            lock (stampErr)
            {
                if (stampErr.Count < 10) { Console.WriteLine("too few frames (" + stampErr.Count + ", unreadable " + unreadable + ")"); return 1; }
                // the first seconds settle the stream-to-clock mapping: report the rest
                int skip = stampErr.Count / 4;
                var s = stampErr.GetRange(skip, stampErr.Count - skip); var r = arriveErr.GetRange(skip, arriveErr.Count - skip);
                Console.WriteLine("frames " + stampErr.Count + " (unreadable " + unreadable + "), after settling: stamp error median " + Median(s).ToString("0") +
                    " ms, 10-90% " + Pct(s, 0.1).ToString("0") + ".." + Pct(s, 0.9).ToString("0") + " ms; arrival median " + Median(r).ToString("0") +
                    " ms; stamp steps " + Pct(gaps, 0.1).ToString("0") + ".." + Pct(gaps, 0.9).ToString("0") + " ms");
            }
            return 0;
        }

        // The bar's left edge in source pixels (320 wide), from the brightness-weighted centre of the middle row of a BGR
        // picture (pixel X covers X..X+1, the bar m..m+8); NaN if not found.
        public static double BarLeft(byte[] bgr, int w, int h)
        {
            int row = h / 2 * w * 3;
            double sum = 0, n = 0; int lit = 0;
            for (int x = 0; x < w; x++)
            {
                double v = Math.Max(0, bgr[row + x * 3 + 1] - 20);
                if (v > 0) { sum += (x + 0.5) * v; n += v; }
                if (v > 100) lit++;
            }
            if (lit == 0 || lit > w / 10) return double.NaN;
            return sum / n * 320.0 / w - 4;
        }

        // When a frame with this bar position was made, taking the cycle (12.48 s) nearest the stamp.
        public static double MadeAt(double left, long stamp)
        {
            double d = left - (stamp / 40.0) % 312;
            while (d >= 156) d -= 312;
            while (d < -156) d += 312;
            return stamp + d * 40;
        }

        static double Median(List<double> l) { return Pct(l, 0.5); }
        static double Pct(List<double> l, double p) { if (l.Count == 0) return double.NaN; var c = new List<double>(l); c.Sort(); return c[Math.Min(c.Count - 1, (int)(p * c.Count))]; }
        static double Min(List<double> l) { double m = double.MaxValue; foreach (var x in l) m = Math.Min(m, x); return m; }
        static double Max(List<double> l) { double m = double.MinValue; foreach (var x in l) m = Math.Max(m, x); return m; }
    }
}
