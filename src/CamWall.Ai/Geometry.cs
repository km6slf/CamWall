// CamWall AI - small geometry helpers. Zones and boxes use normalised picture coordinates (0..1, origin top left)
// so they survive a change of stream resolution.
using System;
using System.Collections.Generic;

namespace CamWall.Ai
{
    public struct PointF
    {
        public double X, Y;
        public PointF(double x, double y) { X = x; Y = y; }
    }

    // An axis-aligned box in normalised coordinates.
    public struct Box
    {
        public double X1, Y1, X2, Y2;
        public Box(double x1, double y1, double x2, double y2) { X1 = x1; Y1 = y1; X2 = x2; Y2 = y2; }
        public double W { get { return X2 - X1; } }
        public double H { get { return Y2 - Y1; } }
        public double Area { get { return Math.Max(0, W) * Math.Max(0, H); } }
        public PointF Center { get { return new PointF((X1 + X2) / 2, (Y1 + Y2) / 2); } }
        public PointF Foot { get { return new PointF((X1 + X2) / 2, Y2); } }   // where a person stands

        public static double IoU(Box a, Box b)
        {
            double ix = Math.Min(a.X2, b.X2) - Math.Max(a.X1, b.X1), iy = Math.Min(a.Y2, b.Y2) - Math.Max(a.Y1, b.Y1);
            if (ix <= 0 || iy <= 0) return 0;
            double inter = ix * iy;
            return inter / (a.Area + b.Area - inter + 1e-12);
        }
    }

    public static class Geo
    {
        public static bool InPolygon(PointF p, List<PointF> poly)
        {
            if (poly == null || poly.Count < 3) return false;
            bool inside = false;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            {
                if (((poly[i].Y > p.Y) != (poly[j].Y > p.Y)) &&
                    (p.X < (poly[j].X - poly[i].X) * (p.Y - poly[i].Y) / (poly[j].Y - poly[i].Y + 1e-12) + poly[i].X))
                    inside = !inside;
            }
            return inside;
        }

        // Which side of the directed line a->b the point is on: +1 left, -1 right, 0 on it.
        public static int Side(PointF a, PointF b, PointF p)
        {
            double c = (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);
            return c > 1e-9 ? 1 : c < -1e-9 ? -1 : 0;
        }

        // True when segment p0->p1 crosses segment a->b. dir is +1 when moving from the left side to the right side.
        public static bool Crosses(PointF a, PointF b, PointF p0, PointF p1, out int dir)
        {
            dir = 0;
            int s0 = Side(a, b, p0), s1 = Side(a, b, p1);
            if (s0 == 0 || s1 == 0 || s0 == s1) return false;
            int t0 = Side(p0, p1, a), t1 = Side(p0, p1, b);
            if (t0 == t1) return false;
            dir = s0 > 0 ? 1 : -1;
            return true;
        }

        // Area of a polygon in normalised units.
        public static double Area(List<PointF> poly)
        {
            double s = 0;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++) s += (poly[j].X + poly[i].X) * (poly[j].Y - poly[i].Y);
            return Math.Abs(s) / 2;
        }

        public static double Dist(PointF a, PointF b) { double dx = a.X - b.X, dy = a.Y - b.Y; return Math.Sqrt(dx * dx + dy * dy); }

        public static double Median(List<double> v)
        {
            if (v.Count == 0) return 0;
            var c = new List<double>(v); c.Sort();
            return c.Count % 2 == 1 ? c[c.Count / 2] : (c[c.Count / 2 - 1] + c[c.Count / 2]) / 2;
        }
    }
}
