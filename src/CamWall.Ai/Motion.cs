// CamWall AI - motion gate: frame difference on a downscaled grey picture. Detection runs only while something
// moves, plus a hold time after, plus while tracks are alive (so a person who stops walking is still followed),
// plus a periodic check so a stationary new object is noticed. In busy scenes the gate simply stays open.
using System;

namespace CamWall.Ai
{
    public class MotionGate
    {
        public const int GW = 80, GH = 45;
        byte[] prev;
        public double Level;            // fraction of grid cells that changed in the last frame
        public long LastMotionUtc;
        public int PixelThreshold = 18; // grey levels
        public double AreaThreshold = 0.004;
        public int HoldMs = 3000, HeartbeatMs = 10000;
        long lastOpenUtc;

        // Returns true when this frame should go to the detector.
        public bool Check(byte[] bgr, int w, int h, long now, bool tracksAlive)
        {
            var g = Grey(bgr, w, h);
            bool moved = false;
            if (prev != null)
            {
                int changed = 0;
                for (int i = 0; i < g.Length; i++) if (Math.Abs(g[i] - prev[i]) > PixelThreshold) changed++;
                Level = (double)changed / g.Length;
                moved = Level >= AreaThreshold;
            }
            else moved = true;   // first frame: look once
            prev = g;
            if (moved) LastMotionUtc = now;
            bool open = moved || now - LastMotionUtc < HoldMs || tracksAlive || now - lastOpenUtc > HeartbeatMs;
            if (open) lastOpenUtc = now;
            return open;
        }

        // Box-filter the BGR frame down to GW x GH luma.
        static byte[] Grey(byte[] bgr, int w, int h)
        {
            var g = new byte[GW * GH];
            for (int gy = 0; gy < GH; gy++)
            {
                int y0 = gy * h / GH, y1 = Math.Max(y0 + 1, (gy + 1) * h / GH);
                for (int gx = 0; gx < GW; gx++)
                {
                    int x0 = gx * w / GW, x1 = Math.Max(x0 + 1, (gx + 1) * w / GW);
                    long sum = 0; int n = 0;
                    for (int y = y0; y < y1; y += 2)
                    {
                        int row = y * w * 3;
                        for (int x = x0; x < x1; x += 2)
                        {
                            int i = row + x * 3;
                            sum += (bgr[i] * 29 + bgr[i + 1] * 150 + bgr[i + 2] * 77) >> 8;
                            n++;
                        }
                    }
                    g[gy * GW + gx] = (byte)(n > 0 ? sum / n : 0);
                }
            }
            return g;
        }
    }
}
