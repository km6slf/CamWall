// CamWall AI - per-track crops for search: the 2-3 best pictures of each tracked person (and vehicle), their clothing
// attributes and embeddings, stored as JPEG thumbnails under <data>/search/crops.
//
// Choosing (on the detector's thread, after the tracker; cheap):
//   - people at least MinPersonPx (48 px) tall in the analysed picture, vehicles MinVehiclePx (24 px); confirmed tracks
//   - never from a "mask" (privacy mask) or "door" zone: a box that overlaps one is skipped
//   - each track keeps up to 3 crops, at least Gap apart (1.5 s, or a sixth of the track's age so far), so they spread
//     over its life; a later picture replaces the weakest kept one when it is clearly better (x1.25), at most every
//     20 s per track
//   - quality = size (height / 160 px) x sharpness (variance of the Laplacian) x frontal (pose: face keypoints seen)
//     x whole (not cut by the picture edge) x clear (not overlapping another person)
//   - at most CapPerFrame (8) a frame and camera, by novelty first (tracks with no crop yet, then fewer crops, then
//     replacements) and size; a camera is looked at about 2.5 times a second
//   - budgeted by the scheduler: at level 2 (detector overloaded) only a first crop per track, at most 2 a frame; nothing while the crop queue is full
// Processing (one worker thread, batches of up to 8): SigLIP image embedding, the optional re-identification
// embedding, attributes, JPEG, then ai.db and the in-memory index.
//
// Attributes without a trained attribute dataset:
//   colours  HSV colour names (black, white, grey, red, orange, yellow, green, blue, purple, pink, brown) counted in the
//            head, torso and legs; the regions come from the body pose when the track has a fresh one (shoulders, hips,
//            ankles), else fixed parts of the box. Upper and lower colour combine the torso/legs histogram (60%) with
//            SigLIP zero-shot prompts ("a photo of a person wearing a red shirt", 40%).
//   hat, bag SigLIP zero-shot: how much better "a person wearing a hat" ("carrying a bag") fits than "a photo of a person"; a bag the detector sees on the person adds to bag.
// Limits (shown in the UI): colours shift under night lighting and infrared; small or distant people have no usable crop.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;

namespace CamWall.Ai
{
    public class CropJob
    {
        public string Id, Cam, Track, Label, Deployment, ReplaceId, Zones;
        public long Utc, TrackStart;
        public byte[] Px; public int W, H;
        public Box Box;                 // normalised, in the analysed picture
        public double Quality;
        public bool BagNear;
        public float[] Kp;              // pose keypoints in crop pixels (x, y, c) x 17, or null
    }

    public class CropSelector
    {
        public int CapPerFrame = 8, MaxKept = 3, MinPersonPx = 48, MinVehiclePx = 24, QueueMax = 48;
        public long MinGapMs = 1500, ReplaceEveryMs = 20000, LookEveryMs = 400;
        public static readonly HashSet<string> Labels = new HashSet<string> { "person", "car", "truck", "bicycle", "motorcycle" };

        class Kept { public string Id; public long Utc; public double Q; }
        class TrackState { public string Key, Dep; public long Start, LastAccept, LastReplace; public List<Kept> Kept = new List<Kept>(); public int Jobs; }
        readonly Dictionary<string, Dictionary<int, TrackState>> state = new Dictionary<string, Dictionary<int, TrackState>>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, long> lastLook = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        public long Offered, Accepted, Replaced, SkippedMask, SkippedSmall, Paused, QueueFull;

        // frame: BGR24 analysed picture; zones: the profile's zones; trackKey: the pipeline's stable key of a tracker id.
        // Returns the jobs to process (crop pixels copied out of the frame).
        public List<CropJob> Offer(string cam, byte[] frame, int w, int h, long utc, List<Track> tracks, List<ZoneRow> zones, Func<int, string> trackKey,
                                   Func<int, Pose> poseOf, string deployment, int schedulerLevel, int queued)
        {
            var jobs = new List<CropJob>();
            if (frame == null || tracks.Count == 0) return jobs;
            lock (state)
            {
                long last;
                if (lastLook.TryGetValue(cam, out last) && utc - last < LookEveryMs && utc >= last) return jobs;
                lastLook[cam] = utc;
                // overloaded detector (scheduler level 2): only a first crop per track, at most 2 a frame, short queue
                bool degraded = schedulerLevel >= 2;
                if (queued >= (degraded ? 8 : QueueMax)) { QueueFull++; return jobs; }
                Dictionary<int, TrackState> ts;
                if (!state.TryGetValue(cam, out ts)) state[cam] = ts = new Dictionary<int, TrackState>();
                var blocked = new List<List<PointF>>();
                if (zones != null) foreach (var z in zones) if ((z.Kind == "mask" || z.Kind == "door") && z.Points.Count >= 3) blocked.Add(z.Points);
                var people = new List<Box>(); var bags = new List<Box>();
                foreach (var t in tracks) { if (t.Label == "person") people.Add(t.Box); else if (t.Label == "bag") bags.Add(t.Box); }
                var cands = new List<(Track t, TrackState s, int prio, double q, bool replace)>();
                foreach (var t in tracks)
                {
                    if (!Labels.Contains(t.Label) || t.Hits < 3) continue;
                    Offered++;
                    double hpx = t.Box.H * h, wpx = t.Box.W * w;
                    if (hpx < (t.Label == "person" ? MinPersonPx : MinVehiclePx) || wpx < 12) { SkippedSmall++; continue; }
                    if (OverlapsAny(t.Box, blocked)) { SkippedMask++; continue; }
                    TrackState s;
                    if (!ts.TryGetValue(t.Id, out s) || s.Key != trackKey(t.Id)) { s = new TrackState { Key = trackKey(t.Id), Start = t.StartUtc, Dep = deployment }; ts[t.Id] = s; }
                    if (s.Dep == null) s.Dep = deployment;
                    if (degraded && s.Kept.Count > 0) { Paused++; continue; }
                    long gap = Math.Max(MinGapMs, (utc - s.Start) / 6);
                    if (utc - s.LastAccept < Math.Min(gap, 10000)) continue;
                    double q = Size(hpx, t.Label) * Whole(t.Box) * Clear(t, people);
                    bool replace = s.Kept.Count >= MaxKept;
                    if (replace)
                    {
                        if (utc - s.LastReplace < ReplaceEveryMs) continue;
                        double worst = double.MaxValue; foreach (var k in s.Kept) worst = Math.Min(worst, k.Q);
                        if (q < worst * 1.25) continue;   // sharpness can only lower q further
                    }
                    int prio = s.Kept.Count == 0 ? 3 : replace ? 1 : 2;
                    cands.Add((t, s, prio, q, replace));
                }
                cands.Sort((a, b) => a.prio != b.prio ? b.prio.CompareTo(a.prio) : b.t.Box.Area.CompareTo(a.t.Box.Area));
                foreach (var c in cands)
                {
                    if (jobs.Count >= (degraded ? Math.Min(2, CapPerFrame) : CapPerFrame)) break;
                    var job = Cut(frame, w, h, c.t.Box);
                    if (job == null) continue;
                    double sharp = Sharpness(job.Px, job.W, job.H);
                    var pose = c.t.Label == "person" ? poseOf(c.t.Id) : null;
                    double q = c.q * Math.Min(1, 0.35 + sharp / 150.0) * Frontal(pose);
                    string victim = null;
                    if (c.replace)
                    {
                        Kept worst = null; foreach (var k in c.s.Kept) if (worst == null || k.Q < worst.Q) worst = k;
                        if (worst == null || q < worst.Q * 1.25) continue;
                        // keep the spread: the new one must not sit right next to another kept crop
                        bool near = false; long g2 = Math.Max(MinGapMs, (utc - c.s.Start) / 6);
                        foreach (var k in c.s.Kept) if (k != worst && Math.Abs(k.Utc - utc) < g2) near = true;
                        if (near) continue;
                        victim = worst.Id; c.s.Kept.Remove(worst); c.s.LastReplace = utc; Replaced++;
                    }
                    job.Id = "c" + Crypto.NewToken(9).Replace("-", "x").Replace("_", "y");
                    job.Cam = cam; job.Track = c.s.Key; job.Label = c.t.Label; job.Utc = utc; job.TrackStart = c.s.Start; job.Box = c.t.Box;
                    job.Quality = Math.Round(q, 4); job.ReplaceId = victim; job.Deployment = c.s.Dep; job.Zones = string.Join(",", c.t.ZonesVisited);
                    if (c.t.Label == "person") foreach (var b in bags) if (Inter(b, Grow(c.t.Box, 0.15)) > 0.5 * b.Area) job.BagNear = true;
                    if (pose != null) job.Kp = KeypointsInCrop(pose, job, w, h);
                    c.s.Kept.Add(new Kept { Id = job.Id, Utc = utc, Q = q });
                    c.s.LastAccept = utc; c.s.Jobs++;
                    Accepted++;
                    jobs.Add(job);
                }
            }
            return jobs;
        }

        // the track ended: forget it; returns its deployment (the one its crops were tagged with)
        public string TrackDone(string cam, int id)
        {
            lock (state)
            {
                Dictionary<int, TrackState> ts; TrackState s;
                if (!state.TryGetValue(cam, out ts) || !ts.TryGetValue(id, out s)) return null;
                ts.Remove(id);
                return s.Dep;
            }
        }

        public void CameraGone(string cam) { lock (state) { state.Remove(cam); lastLook.Remove(cam); } }

        static double Size(double hpx, string label) { return Math.Min(1, hpx / (label == "person" ? 160.0 : 80.0)); }
        static double Whole(Box b) { return b.X1 <= 0.003 || b.Y1 <= 0.003 || b.X2 >= 0.997 || b.Y2 >= 0.997 ? 0.6 : 1; }
        static double Clear(Track t, List<Box> people)
        {
            if (t.Label != "person") return 1;
            double worst = 0;
            foreach (var p in people) { if (p.X1 == t.Box.X1 && p.Y1 == t.Box.Y1 && p.X2 == t.Box.X2) continue; worst = Math.Max(worst, Inter(p, t.Box) / Math.Max(1e-9, t.Box.Area)); }
            return worst > 0.3 ? 0.5 : worst > 0.1 ? 0.8 : 1;
        }
        // with a pose: face keypoints (nose, eyes) seen -> facing the camera; shoulders only -> from behind
        static double Frontal(Pose p)
        {
            if (p == null) return 0.85;
            double face = (p.C[0] + p.C[1] + p.C[2]) / 3, sh = (p.C[5] + p.C[6]) / 2;
            if (face > 0.5 && sh > 0.4) return 1;
            if (sh > 0.4) return 0.75;
            return 0.6;
        }

        static Box Grow(Box b, double f) { double dw = b.W * f, dh = b.H * f; return new Box(b.X1 - dw, b.Y1 - dh, b.X2 + dw, b.Y2 + dh); }
        static double Inter(Box a, Box b)
        {
            double ix = Math.Min(a.X2, b.X2) - Math.Max(a.X1, b.X1), iy = Math.Min(a.Y2, b.Y2) - Math.Max(a.Y1, b.Y1);
            return ix <= 0 || iy <= 0 ? 0 : ix * iy;
        }

        // Does the box overlap any polygon (a mask or door zone)? Corners inside, polygon points inside, or crossing edges.
        public static bool OverlapsAny(Box b, List<List<PointF>> polys)
        {
            foreach (var poly in polys)
            {
                var corners = new[] { new PointF(b.X1, b.Y1), new PointF(b.X2, b.Y1), new PointF(b.X2, b.Y2), new PointF(b.X1, b.Y2) };
                foreach (var c in corners) if (Geo.InPolygon(c, poly)) return true;
                foreach (var p in poly) if (p.X >= b.X1 && p.X <= b.X2 && p.Y >= b.Y1 && p.Y <= b.Y2) return true;
                for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
                    for (int k = 0; k < 4; k++)
                    {
                        int d;
                        if (Geo.Crosses(corners[k], corners[(k + 1) % 4], poly[j], poly[i], out d)) return true;
                    }
            }
            return false;
        }

        // The box with an 8% margin, copied out of the picture (BGR24).
        static CropJob Cut(byte[] frame, int w, int h, Box b)
        {
            double mx = b.W * 0.08, my = b.H * 0.05;
            int x0 = Math.Max(0, (int)Math.Floor((b.X1 - mx) * w)), y0 = Math.Max(0, (int)Math.Floor((b.Y1 - my) * h));
            int x1 = Math.Min(w, (int)Math.Ceiling((b.X2 + mx) * w)), y1 = Math.Min(h, (int)Math.Ceiling((b.Y2 + my) * h));
            int cw = x1 - x0, ch = y1 - y0;
            if (cw < 8 || ch < 8 || frame.Length < w * h * 3) return null;
            var px = new byte[cw * ch * 3];
            for (int y = 0; y < ch; y++) Buffer.BlockCopy(frame, ((y0 + y) * w + x0) * 3, px, y * cw * 3, cw * 3);
            return new CropJob { Px = px, W = cw, H = ch, Box = b };
        }

        static float[] KeypointsInCrop(Pose p, CropJob j, int w, int h)
        {
            // the crop's origin, as Cut placed it
            double mx = j.Box.W * 0.08, my = j.Box.H * 0.05;
            int x0 = Math.Max(0, (int)Math.Floor((j.Box.X1 - mx) * w)), y0 = Math.Max(0, (int)Math.Floor((j.Box.Y1 - my) * h));
            var k = new float[17 * 3];
            for (int i = 0; i < 17; i++) { k[3 * i] = (float)(p.X[i] * w - x0); k[3 * i + 1] = (float)(p.Y[i] * h - y0); k[3 * i + 2] = p.C[i]; }
            return k;
        }

        // Variance of the Laplacian on the grey picture, sampled to at most ~96 px wide.
        public static double Sharpness(byte[] px, int w, int h)
        {
            int step = Math.Max(1, w / 96);
            int gw = w / step, gh = h / step;
            if (gw < 5 || gh < 5) return 0;
            var g = new double[gw * gh];
            for (int y = 0; y < gh; y++) for (int x = 0; x < gw; x++) { int k = ((y * step) * w + x * step) * 3; g[y * gw + x] = 0.114 * px[k] + 0.587 * px[k + 1] + 0.299 * px[k + 2]; }
            double s = 0, s2 = 0; int n = 0;
            for (int y = 1; y < gh - 1; y++)
                for (int x = 1; x < gw - 1; x++)
                {
                    double l = g[(y - 1) * gw + x] + g[(y + 1) * gw + x] + g[y * gw + x - 1] + g[y * gw + x + 1] - 4 * g[y * gw + x];
                    s += l; s2 += l * l; n++;
                }
            double m = s / n;
            return s2 / n - m * m;
        }
    }

    // ---- clothing attributes
    public static class Attributes
    {
        public static readonly string[] Colours = { "black", "white", "grey", "red", "orange", "yellow", "green", "blue", "purple", "pink", "brown" };
        public const int Regions = 3, Bins = 11;   // head, torso, legs

        // colour name index of one BGR pixel
        public static int ColourOf(byte b, byte g, byte r)
        {
            double R = r / 255.0, G = g / 255.0, B = b / 255.0;
            double max = Math.Max(R, Math.Max(G, B)), min = Math.Min(R, Math.Min(G, B)), v = max, d = max - min, s = max <= 0 ? 0 : d / max;
            if (v < 0.22) return 0;                                    // black
            if (s < 0.20 || d < 0.08) return v > 0.72 ? 1 : 2;         // white / grey
            double hue;
            if (max == R) hue = 60 * (((G - B) / d) % 6); else if (max == G) hue = 60 * ((B - R) / d + 2); else hue = 60 * ((R - G) / d + 4);
            if (hue < 0) hue += 360;
            if (hue < 15 || hue >= 340) return s < 0.45 && v > 0.65 ? 9 : 3;    // pink / red
            if (hue < 42) return v < 0.6 ? 10 : 4;                              // brown / orange
            if (hue < 70) return v < 0.45 ? 10 : 5;                             // brown / yellow
            if (hue < 165) return 6;                                            // green
            if (hue < 255) return 7;                                            // blue (cyan included)
            if (hue < 290) return 8;                                            // purple
            return 9;                                                           // pink / magenta
        }

        // Histograms (Regions x Bins, each region summing to 1) of a person crop. kp: keypoints in crop pixels or null.
        public static float[] Histograms(byte[] px, int w, int h, float[] kp, bool person)
        {
            var hist = new float[Regions * Bins];
            // rows (as fractions of the crop) of the head, torso and legs, and the columns used
            double[] y0 = { 0.02, 0.20, 0.56 }, y1 = { 0.17, 0.52, 0.92 };
            double cx0 = 0.25, cx1 = 0.75;
            if (!person) { y0 = new[] { 0.0, 0.2, 0.0 }; y1 = new[] { 0.0, 0.8, 0.0 }; cx0 = 0.2; cx1 = 0.8; }
            else if (kp != null)
            {
                Func<int, bool> ok = k => kp[3 * k + 2] > 0.4f;
                double sy = (ok(5) && ok(6)) ? (kp[3 * 5 + 1] + kp[3 * 6 + 1]) / 2 / h : -1;
                double hy = (ok(11) && ok(12)) ? (kp[3 * 11 + 1] + kp[3 * 12 + 1]) / 2 / h : -1;
                double ay = (ok(15) || ok(16)) ? Math.Max(ok(15) ? kp[3 * 15 + 1] : 0, ok(16) ? kp[3 * 16 + 1] : 0) / h : -1;
                if (sy > 0.05 && hy > sy + 0.1)
                {
                    double torso = hy - sy;
                    y0 = new[] { Math.Max(0, sy - 0.6 * torso), sy + 0.08 * torso, hy + 0.1 * torso };
                    y1 = new[] { sy - 0.1 * torso, hy - 0.05 * torso, ay > hy + 0.1 ? ay : Math.Min(1, hy + 1.3 * torso) };
                    double lx = Math.Min(kp[15], kp[18]) / w, rx = Math.Max(kp[15], kp[18]) / w;   // shoulders' x
                    if (rx - lx > 0.15) { cx0 = Math.Max(0, lx + 0.1 * (rx - lx)); cx1 = Math.Min(1, rx - 0.1 * (rx - lx)); }
                }
            }
            for (int r = 0; r < Regions; r++)
            {
                int ya = (int)(Math.Max(0, Math.Min(1, y0[r])) * h), yb = (int)(Math.Max(0, Math.Min(1, y1[r])) * h);
                int xa = (int)(cx0 * w), xb = (int)(cx1 * w);
                if (r == 0) { xa = (int)(0.3 * w); xb = (int)(0.7 * w); }
                int n = 0;
                int step = Math.Max(1, (yb - ya) * (xb - xa) / 4000);
                for (int y = ya; y < yb; y++)
                    for (int x = xa + (y % step); x < xb; x += step)
                    {
                        int k = (y * w + x) * 3;
                        hist[r * Bins + ColourOf(px[k], px[k + 1], px[k + 2])]++; n++;
                    }
                if (n > 0) for (int i = 0; i < Bins; i++) hist[r * Bins + i] /= n;
            }
            return hist;
        }

        public static int Top(float[] hist, int region, out double share)
        {
            int best = 0; share = 0;
            for (int i = 0; i < Bins; i++) if (hist[region * Bins + i] > share) { share = hist[region * Bins + i]; best = i; }
            return best;
        }

        // Similarity of two histograms (histogram intersection over the three regions, 0..1)
        public static double HistSim(float[] a, float[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return 0;
            double s = 0; int regions = 0;
            for (int r = 0; r < Regions; r++)
            {
                double ra = 0, rb = 0, m = 0;
                for (int i = 0; i < Bins; i++) { ra += a[r * Bins + i]; rb += b[r * Bins + i]; m += Math.Min(a[r * Bins + i], b[r * Bins + i]); }
                if (ra > 0 && rb > 0) { s += m; regions++; }
            }
            return regions == 0 ? 0 : s / regions;
        }
    }

    // Zero-shot prompts, embedded once when the models load.
    public class PromptBank
    {
        public float[][] Upper = new float[Attributes.Colours.Length][], Lower = new float[Attributes.Colours.Length][], Vehicle = new float[Attributes.Colours.Length][];
        public float[] Hat, NoHat, Backpack, Bag, NoBag, Person, Handbag, Cap;

        public static PromptBank Build(SigLip m)
        {
            var b = new PromptBank();
            var texts = new List<string>();
            foreach (var c in Attributes.Colours) texts.Add("a photo of a person wearing a " + c + " shirt");
            foreach (var c in Attributes.Colours) texts.Add("a photo of a person wearing " + c + " pants");
            foreach (var c in Attributes.Colours) texts.Add("a photo of a " + c + " car");
            texts.Add("a photo of a person wearing a hat"); texts.Add("a photo of a person with bare head");
            texts.Add("a photo of a person wearing a backpack"); texts.Add("a photo of a person carrying a bag"); texts.Add("a photo of a person with empty hands");
            texts.Add("a photo of a person"); texts.Add("a photo of a person with a handbag"); texts.Add("a photo of a person wearing a cap");
            var e = m.EmbedTexts(texts);
            int n = Attributes.Colours.Length;
            for (int i = 0; i < n; i++) { b.Upper[i] = e[i]; b.Lower[i] = e[n + i]; b.Vehicle[i] = e[2 * n + i]; }
            b.Hat = e[3 * n]; b.NoHat = e[3 * n + 1]; b.Backpack = e[3 * n + 2]; b.Bag = e[3 * n + 3]; b.NoBag = e[3 * n + 4];
            b.Person = e[3 * n + 5]; b.Handbag = e[3 * n + 6]; b.Cap = e[3 * n + 7];
            return b;
        }

        // softmax of SigLIP logits over a prompt set: how much each colour fits, relative to the others
        public static double[] Relative(float[][] prompts, float[] img)
        {
            var l = new double[prompts.Length]; double max = double.MinValue, sum = 0;
            for (int i = 0; i < l.Length; i++) { l[i] = SigLip.Dot(prompts[i], img) * SigLip.LogitScale; max = Math.Max(max, l[i]); }
            for (int i = 0; i < l.Length; i++) { l[i] = Math.Exp(l[i] - max); sum += l[i]; }
            for (int i = 0; i < l.Length; i++) l[i] /= sum;
            return l;
        }

        // Hat and bag: how much better the crop fits "a person wearing a hat / cap" ("carrying a bag / with a handbag /
        // wearing a backpack") than plain "a photo of a person", as 0..1. A pair of opposite prompts ("with empty hands")
        // was biased: nearly every crop scored a bag. The margins (0.005 hat, 0.012 bag in cosine) were set on 30 crops
        // of the test clips checked by eye (bags: 8 of 8 above, 10 of 11 without below).
        public double HatScore(float[] img) { return Margin(Math.Max(SigLip.Dot(Hat, img), SigLip.Dot(Cap, img)) - SigLip.Dot(Person, img), 0.005); }
        public double BagScore(float[] img)
        {
            double best = Math.Max(SigLip.Dot(Bag, img), Math.Max(SigLip.Dot(Handbag, img), SigLip.Dot(Backpack, img)));
            return Margin(best - SigLip.Dot(Person, img), 0.012);
        }
        static double Margin(double d, double at) { return 1.0 / (1.0 + Math.Exp(-(d - at) * 150)); }

        // P(yes) / (P(yes) + P(no)) from SigLIP logits
        public static double YesNo(float[] yes, float[] no, float[] img)
        {
            double a = SigLip.Dot(yes, img) * SigLip.LogitScale, c = SigLip.Dot(no, img) * SigLip.LogitScale;
            return 1.0 / (1.0 + Math.Exp(c - a));
        }
    }
}
