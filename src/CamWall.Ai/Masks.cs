// CamWall AI - privacy masks: zones of kind "mask", drawn in the zone editor like any zone.
//
// Contract (shared with the search add-ons in this program and with the NVR):
//   - A masked area is blacked out (BGR 0,0,0) of every analysed picture before anything reads it: the motion gate,
//     the detector, the pose model, the rolling picture buffer, snapshots (/api/snapshot), the pictures and clips sent
//     to the language model, and the face watch's main-stream pictures. Pipeline.OnFrame applies it first thing.
//   - Nothing is saved from inside a mask: PrivacyMask.Covers(profile, box) says whether a box lies mostly (by default
//     half or more of its area) inside a mask, and crops, embeddings and faces of such boxes are not kept.
//   - GET /api/svc/zones lists masks as {kind:"zone", role:"mask"}.
// Polygons are in normalised picture coordinates, so one mask fits every stream of the camera (sub, main, relay).
using System;
using System.Collections.Generic;

namespace CamWall.Ai
{
    public static class PrivacyMask
    {
        // every zone kind the editor saves
        public static readonly HashSet<string> ZoneKinds = new HashSet<string> { "zone", "line", "door", "outofsight", "route", "restricted", "unit", "mask" };

        public static List<List<PointF>> Polygons(ProfileRow p)
        {
            var l = new List<List<PointF>>();
            if (p == null) return l;
            foreach (var z in p.Zones) if (z.Kind == "mask" && z.Points.Count >= 3) l.Add(new List<PointF>(z.Points));
            return l;
        }

        // A box lies (by default) half or more inside the profile's masks: nothing from it may be kept.
        public static bool Covers(ProfileRow p, Box b, double minFraction = 0.5) { return Covers(Polygons(p), b, minFraction); }

        public static bool Covers(List<List<PointF>> polys, Box b, double minFraction = 0.5)
        {
            if (polys == null || polys.Count == 0 || b.W <= 0 || b.H <= 0) return false;
            int inside = 0, n = 0;
            for (int i = 0; i < 8; i++)
                for (int j = 0; j < 8; j++)
                {
                    var pt = new PointF(b.X1 + (j + 0.5) / 8 * b.W, b.Y1 + (i + 0.5) / 8 * b.H);
                    n++;
                    foreach (var poly in polys) if (Geo.InPolygon(pt, poly)) { inside++; break; }
                }
            return inside >= minFraction * n;
        }

        // Black out the masks in a BGR24 picture, in place.
        public static void Apply(byte[] bgr, int w, int h, List<List<PointF>> polys)
        {
            if (polys == null || polys.Count == 0) return;
            new Spans(polys).Apply(bgr, w, h);
        }

        // Row spans of the masks for one picture size, computed once (a pipeline keeps one per profile).
        public class Spans
        {
            readonly List<List<PointF>> polys;
            int sw = -1, sh = -1;
            List<int>[] rows;   // per row: x0, x1 pairs (x1 exclusive)
            public Spans(List<List<PointF>> polys) { this.polys = polys; }
            public bool Empty { get { return polys == null || polys.Count == 0; } }

            public bool SameAs(Spans o)
            {
                int a = polys == null ? 0 : polys.Count, b = o == null || o.polys == null ? 0 : o.polys.Count;
                if (a != b) return false;
                for (int i = 0; i < a; i++)
                {
                    if (polys[i].Count != o.polys[i].Count) return false;
                    for (int k = 0; k < polys[i].Count; k++) if (polys[i][k].X != o.polys[i][k].X || polys[i][k].Y != o.polys[i][k].Y) return false;
                }
                return true;
            }

            public void Apply(byte[] bgr, int w, int h)
            {
                if (Empty || bgr == null || bgr.Length < w * h * 3) return;
                if (w != sw || h != sh) Build(w, h);
                for (int y = 0; y < h; y++)
                {
                    var r = rows[y];
                    if (r == null) continue;
                    for (int k = 0; k + 1 < r.Count; k += 2) Array.Clear(bgr, (y * w + r[k]) * 3, (r[k + 1] - r[k]) * 3);
                }
            }

            void Build(int w, int h)
            {
                rows = new List<int>[h];
                var xs = new List<double>();
                for (int y = 0; y < h; y++)
                {
                    double py = (y + 0.5) / h;
                    var spans = new List<(int, int)>();
                    foreach (var poly in polys)
                    {
                        xs.Clear();
                        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
                        {
                            var a = poly[i]; var b = poly[j];
                            if ((a.Y > py) != (b.Y > py)) xs.Add(a.X + (py - a.Y) / (b.Y - a.Y) * (b.X - a.X));
                        }
                        xs.Sort();
                        for (int k = 0; k + 1 < xs.Count; k += 2)
                        {
                            int x0 = Math.Max(0, (int)Math.Ceiling(xs[k] * w - 0.5)), x1 = Math.Min(w, (int)Math.Ceiling(xs[k + 1] * w - 0.5));
                            if (x1 > x0) spans.Add((x0, x1));
                        }
                    }
                    if (spans.Count == 0) continue;
                    spans.Sort((p, q) => p.Item1.CompareTo(q.Item1));
                    var merged = new List<int>();
                    foreach (var (a, b) in spans)
                    {
                        if (merged.Count > 0 && a <= merged[merged.Count - 1]) merged[merged.Count - 1] = Math.Max(merged[merged.Count - 1], b);
                        else { merged.Add(a); merged.Add(b); }
                    }
                    rows[y] = merged;
                }
                sw = w; sh = h;
            }
        }
    }
}
