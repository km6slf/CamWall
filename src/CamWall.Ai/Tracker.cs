// CamWall AI - tracking: a C# port of ByteTrack (Zhang et al., MIT licence, github.com/ifzhang/ByteTrack).
//
// Detections above the high threshold are matched to tracks first (IoU on Kalman-predicted boxes, Hungarian
// assignment); the low-score ones then recover tracks that went unmatched (occluded people in crowds). Lost tracks
// are kept for a few seconds so a person walking behind a pole keeps the same id. Frames arrive at an uneven rate
// (the scheduler thins them), so time-outs are in milliseconds, not frames.
//
// On top of ByteTrack each track keeps a short history for the profile rules: speed and direction in body heights
// per second, dwell time per zone, zone entries and exits, and line crossings.
using System;
using System.Collections.Generic;

namespace CamWall.Ai
{
    public enum TrackState { New, Tracked, Lost, Removed }

    public class Track
    {
        public int Id;
        public string Label;
        public float Score;
        public TrackState State = TrackState.New;
        public bool Confirmed;
        public long StartUtc, LastSeenUtc;
        public int Hits;
        internal Kalman.State K;
        public Box Box;

        // ---- metrics for the rules
        public readonly List<Sample> History = new List<Sample>();     // last ~10 s
        public double SpeedBh, PeakSpeedBh;                              // body heights per second
        public PointF Dir;                                               // unit direction of travel
        public readonly Dictionary<long, long> ZoneSince = new Dictionary<long, long>();   // zone id -> entered at
        public readonly HashSet<string> ZonesVisited = new HashSet<string>();
        public readonly List<ZoneEventRec> ZoneEvents = new List<ZoneEventRec>();          // this frame's entries/exits/crossings
        public long RunningSinceUtc, LyingSinceUtc;
        public long UprightSeenUtc;        // last time the whole body was in frame and clearly upright (fallen-person rule)
        public PointF FirstFoot;
        public long FirstDoorId = -1;      // door zone the track first appeared in (someone coming out)
        public string Tag;                 // free use by rules

        public struct Sample { public long T; public PointF Foot; public double H; public double Aspect; }

        public double AgeSec(long now) { return (now - StartUtc) / 1000.0; }
    }

    public struct ZoneEventRec
    {
        public long ZoneId;
        public string Kind;   // "enter", "exit", "cross+" or "cross-"
    }

    public class ByteTracker
    {
        public float HighThresh = 0.5f, LowThresh = 0.15f, NewTrackThresh = 0.55f, MatchIou = 0.2f;
        public int LostMs = 4000;
        public double Aspect = 16.0 / 9;   // picture width / height, so x and y distances compare
        int nextId = 1;
        readonly List<Track> tracked = new List<Track>();
        readonly List<Track> lost = new List<Track>();
        public Action<Track> OnRemoved = delegate { };

        public List<Track> Active
        {
            get { var l = new List<Track>(); foreach (var t in tracked) if (t.Confirmed && t.State == TrackState.Tracked) l.Add(t); return l; }
        }
        public bool AnyAlive { get { return tracked.Count > 0 || lost.Count > 0; } }

        // A source switch or long pause: keep ids, but let tracks expire normally (treated as a gap).
        public void Gap(long now) { foreach (var t in tracked) t.LastSeenUtc = Math.Min(t.LastSeenUtc, now); }

        public List<Track> Update(List<Detection> dets, long now)
        {
            var high = new List<Detection>(); var low = new List<Detection>();
            foreach (var d in dets) { if (d.Score >= HighThresh) high.Add(d); else if (d.Score >= LowThresh) low.Add(d); }

            var pool = new List<Track>(tracked); pool.AddRange(lost);
            foreach (var t in pool) { Kalman.Predict(ref t.K, t.State != TrackState.Tracked); t.Box = Kalman.ToBox(t.K); }

            // 1. high detections against all tracks (tracked and lost)
            var m1 = Match(pool, high, MatchIou, true, out var uTracks, out var uHigh);
            foreach (var (ti, di) in m1) Apply(pool[ti], high[di], now);
            // 2. low detections against the still-unmatched tracked ones
            var remain = new List<Track>(); foreach (var i in uTracks) if (pool[i].State == TrackState.Tracked) remain.Add(pool[i]);
            var m2 = Match(remain, low, 0.5f, false, out var uRemain, out _);
            foreach (var (ti, di) in m2) Apply(remain[ti], low[di], now);
            var matched = new HashSet<Track>(); foreach (var (ti, _) in m1) matched.Add(pool[ti]); foreach (var (ti, _) in m2) matched.Add(remain[ti]);

            // 3. unmatched tracks: unconfirmed ones die at once, others become lost
            foreach (var t in pool)
            {
                if (matched.Contains(t)) continue;
                if (!t.Confirmed) t.State = TrackState.Removed;
                else if (t.State == TrackState.Tracked) t.State = TrackState.Lost;
                if (t.State == TrackState.Lost && now - t.LastSeenUtc > LostMs) t.State = TrackState.Removed;
            }
            // 4. new tracks from confident unmatched detections
            foreach (var di in uHigh)
            {
                var d = high[di];
                if (d.Score < NewTrackThresh) continue;
                var t = new Track { Id = nextId++, Label = d.Label, Score = d.Score, StartUtc = now, LastSeenUtc = now, Box = d.Box, K = Kalman.Init(d.Box), Hits = 1, State = TrackState.Tracked };
                t.FirstFoot = d.Box.Foot;
                pool.Add(t);
            }
            tracked.Clear(); lost.Clear();
            foreach (var t in pool)
            {
                if (t.State == TrackState.Removed) { if (t.Confirmed) OnRemoved(t); continue; }
                if (t.State == TrackState.Lost) lost.Add(t); else tracked.Add(t);
                if (t.State == TrackState.Tracked) Measure(t, now);
            }
            return Active;
        }

        // Remove everything (camera removed); tracks are reported as finished.
        public void Flush() { foreach (var t in tracked) if (t.Confirmed) OnRemoved(t); foreach (var t in lost) OnRemoved(t); tracked.Clear(); lost.Clear(); }

        void Apply(Track t, Detection d, long now)
        {
            Kalman.Update(ref t.K, d.Box);
            t.Box = d.Box;   // the detector's box is what the rules see; the filter only bridges gaps
            t.Score = d.Score; t.LastSeenUtc = now; t.Hits++;
            t.State = TrackState.Tracked;
            if (!t.Confirmed && t.Hits >= 2) t.Confirmed = true;
        }

        void Measure(Track t, long now)
        {
            var b = t.Box;
            t.History.Add(new Track.Sample { T = now, Foot = b.Foot, H = b.H, Aspect = b.H > 0 ? b.W / b.H : 0 });
            while (t.History.Count > 2 && now - t.History[0].T > 10000) t.History.RemoveAt(0);
            // speed over the last ~1.5 s, in body heights per second (scene independent): the least-squares slope of the
            // foot against each frame's own time (its capture stamp), not a frame count, so uneven frames, a frame that
            // repeats the one before (no motion, then a jump) or one jittery box move it far less than two end points
            Track.Sample a = t.History[0];
            for (int i = t.History.Count - 1; i >= 0; i--) if (now - t.History[i].T >= 1500) { a = t.History[i]; break; }
            double dt = (now - a.T) / 1000.0;
            if (dt >= 0.4)
            {
                double hs = 0, st = 0, sx = 0, sy = 0; int n = 0;
                foreach (var s in t.History) if (s.T >= a.T) { hs += s.H; st += (s.T - a.T) / 1000.0; sx += s.Foot.X; sy += s.Foot.Y; n++; }
                double bh = Math.Max(1e-3, hs / Math.Max(1, n));
                double mt = st / n, mx = sx / n, my = sy / n, stt = 0, stx = 0, sty = 0;
                foreach (var s in t.History)
                    if (s.T >= a.T) { double u = (s.T - a.T) / 1000.0 - mt; stt += u * u; stx += u * (s.Foot.X - mx); sty += u * (s.Foot.Y - my); }
                double vx = stt > 0 ? stx / stt : 0, vy = stt > 0 ? sty / stt : 0;   // picture widths / heights per second
                double dx = vx * dt, dy = vy * dt;
                // pictures are wider than tall: x is in picture widths, so scale it to heights by the aspect of the frame
                double dist = Math.Sqrt(dx * dx * Aspect * Aspect + dy * dy);
                t.SpeedBh = dist / bh / dt;
                if (t.Label == "person" && t.Hits > 4) t.PeakSpeedBh = Math.Max(t.PeakSpeedBh, t.SpeedBh);
                double len = Math.Sqrt(dx * dx + dy * dy);
                t.Dir = len > 1e-6 ? new PointF(dx / len, dy / len) : new PointF(0, 0);
            }
        }

        // Hungarian assignment on 1 - IoU (same label only); pairs under the IoU floor are not matched.
        // Fast movers at a few frames per second (a runner moves a third of a body height per frame at 5 fps, more when
        // the scheduler thins frames) can lose all overlap; with distanceFallback a same-label, similar-size detection
        // within one body height of the predicted box is still accepted, ranked behind every IoU match.
        List<(int, int)> Match(List<Track> tracks, List<Detection> dets, float minIou, bool distanceFallback, out List<int> uTracks, out List<int> uDets)
        {
            var res = new List<(int, int)>();
            uTracks = new List<int>(); uDets = new List<int>();
            int n = tracks.Count, m = dets.Count;
            if (n == 0 || m == 0) { for (int i = 0; i < n; i++) uTracks.Add(i); for (int j = 0; j < m; j++) uDets.Add(j); return res; }
            var cost = new double[n, m];
            for (int i = 0; i < n; i++)
                for (int j = 0; j < m; j++)
                {
                    double iou = tracks[i].Label == dets[j].Label ? Box.IoU(tracks[i].Box, dets[j].Box) : 0;
                    cost[i, j] = iou >= minIou ? 1 - iou : 1e3;
                    if (cost[i, j] >= 1e3 && distanceFallback && tracks[i].Label == dets[j].Label)
                    {
                        Box a = tracks[i].Box, b = dets[j].Box;
                        double hr = b.H / Math.Max(1e-6, a.H);
                        double dx = (a.Center.X - b.Center.X) * Aspect, dy = a.Center.Y - b.Center.Y;
                        double d = Math.Sqrt(dx * dx + dy * dy) / Math.Max(1e-6, (a.H + b.H) / 2);
                        if (hr > 0.7 && hr < 1.4 && d < 1.0) cost[i, j] = 1.0 + d;
                    }
                }
            var assign = Hungarian.Solve(cost);
            var dUsed = new bool[m];
            for (int i = 0; i < n; i++)
            {
                int j = assign[i];
                if (j >= 0 && cost[i, j] < 1e3) { res.Add((i, j)); dUsed[j] = true; } else uTracks.Add(i);
            }
            for (int j = 0; j < m; j++) if (!dUsed[j]) uDets.Add(j);
            return res;
        }
    }

    // Minimal-cost assignment (Kuhn-Munkres, O(n^3)) for a rectangular cost matrix. Returns row -> column or -1.
    public static class Hungarian
    {
        public static int[] Solve(double[,] a)
        {
            int n = a.GetLength(0), m = a.GetLength(1), sz = Math.Max(n, m);
            var c = new double[sz + 1, sz + 1];
            for (int i = 1; i <= sz; i++) for (int j = 1; j <= sz; j++) c[i, j] = i <= n && j <= m ? a[i - 1, j - 1] : 1e3;
            var u = new double[sz + 1]; var v = new double[sz + 1]; var p = new int[sz + 1]; var way = new int[sz + 1];
            for (int i = 1; i <= sz; i++)
            {
                p[0] = i; int j0 = 0;
                var minv = new double[sz + 1]; var used = new bool[sz + 1];
                for (int j = 0; j <= sz; j++) minv[j] = double.MaxValue;
                do
                {
                    used[j0] = true; int i0 = p[j0], j1 = 0; double delta = double.MaxValue;
                    for (int j = 1; j <= sz; j++)
                        if (!used[j])
                        {
                            double cur = c[i0, j] - u[i0] - v[j];
                            if (cur < minv[j]) { minv[j] = cur; way[j] = j0; }
                            if (minv[j] < delta) { delta = minv[j]; j1 = j; }
                        }
                    for (int j = 0; j <= sz; j++) if (used[j]) { u[p[j]] += delta; v[j] -= delta; } else minv[j] -= delta;
                    j0 = j1;
                } while (p[j0] != 0);
                do { int j1 = way[j0]; p[j0] = p[j1]; j0 = j1; } while (j0 != 0);
            }
            var r = new int[n];
            for (int i = 0; i < n; i++) r[i] = -1;
            for (int j = 1; j <= sz; j++) if (p[j] >= 1 && p[j] <= n && j <= m) r[p[j] - 1] = j - 1;
            return r;
        }
    }

    // ByteTrack's Kalman filter: state (cx, cy, aspect, h) and their velocities; noise scaled by box height.
    public static class Kalman
    {
        public struct State { public double[] X; public double[,] P; }
        const double Wp = 1.0 / 20, Wv = 1.0 / 160;

        public static State Init(Box b)
        {
            double h = b.H;
            var s = new State { X = new double[] { b.Center.X, b.Center.Y, b.W / Math.Max(1e-6, h), h, 0, 0, 0, 0 }, P = new double[8, 8] };
            double[] std = { 2 * Wp * h, 2 * Wp * h, 1e-2, 2 * Wp * h, 10 * Wv * h, 10 * Wv * h, 1e-5, 10 * Wv * h };
            for (int i = 0; i < 8; i++) s.P[i, i] = std[i] * std[i];
            return s;
        }

        public static Box ToBox(State s)
        {
            double h = Math.Max(1e-4, s.X[3]), w = s.X[2] * h;
            return new Box(s.X[0] - w / 2, s.X[1] - h / 2, s.X[0] + w / 2, s.X[1] + h / 2);
        }

        public static void Predict(ref State s, bool freezeHeightVelocity)
        {
            if (freezeHeightVelocity) s.X[7] = 0;
            for (int i = 0; i < 4; i++) s.X[i] += s.X[i + 4];
            double h = s.X[3];
            double[] q = { Wp * h, Wp * h, 1e-2, Wp * h, Wv * h, Wv * h, 1e-5, Wv * h };
            // P = F P F' + Q with F = [[I, I], [0, I]]
            var P = s.P; var np = new double[8, 8];
            for (int i = 0; i < 8; i++)
                for (int j = 0; j < 8; j++)
                {
                    double v = P[i, j];
                    if (i < 4) v += P[i + 4, j];
                    if (j < 4) v += P[i, j + 4];
                    if (i < 4 && j < 4) v += P[i + 4, j + 4];
                    np[i, j] = v;
                }
            for (int i = 0; i < 8; i++) np[i, i] += q[i] * q[i];
            s.P = np;
        }

        public static void Update(ref State s, Box b)
        {
            double h = s.X[3];
            double[] z = { b.Center.X, b.Center.Y, b.W / Math.Max(1e-6, b.H), b.H };
            double[] r = { Wp * h, Wp * h, 1e-1, Wp * h };
            // S = H P H' + R (H selects the first 4 states)
            var S = new double[4, 4];
            for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) S[i, j] = s.P[i, j] + (i == j ? r[i] * r[i] : 0);
            var Si = Inv4(S);
            // K = P H' S^-1 (8x4)
            var K = new double[8, 4];
            for (int i = 0; i < 8; i++) for (int j = 0; j < 4; j++) { double v = 0; for (int k = 0; k < 4; k++) v += s.P[i, k] * Si[k, j]; K[i, j] = v; }
            var y = new double[4];
            for (int i = 0; i < 4; i++) y[i] = z[i] - s.X[i];
            for (int i = 0; i < 8; i++) { double v = 0; for (int j = 0; j < 4; j++) v += K[i, j] * y[j]; s.X[i] += v; }
            // P = (I - K H) P
            var np = new double[8, 8];
            for (int i = 0; i < 8; i++)
                for (int j = 0; j < 8; j++)
                {
                    double v = s.P[i, j];
                    for (int k = 0; k < 4; k++) v -= K[i, k] * s.P[k, j];
                    np[i, j] = v;
                }
            s.P = np;
        }

        static double[,] Inv4(double[,] a)
        {
            int n = 4; var m = new double[n, 2 * n];
            for (int i = 0; i < n; i++) { for (int j = 0; j < n; j++) m[i, j] = a[i, j]; m[i, n + i] = 1; }
            for (int c = 0; c < n; c++)
            {
                int piv = c; for (int r = c + 1; r < n; r++) if (Math.Abs(m[r, c]) > Math.Abs(m[piv, c])) piv = r;
                if (piv != c) for (int j = 0; j < 2 * n; j++) { var t = m[c, j]; m[c, j] = m[piv, j]; m[piv, j] = t; }
                double d = m[c, c]; if (Math.Abs(d) < 1e-12) d = 1e-12;
                for (int j = 0; j < 2 * n; j++) m[c, j] /= d;
                for (int r = 0; r < n; r++) if (r != c) { double f = m[r, c]; if (f != 0) for (int j = 0; j < 2 * n; j++) m[r, j] -= f * m[c, j]; }
            }
            var inv = new double[n, n];
            for (int i = 0; i < n; i++) for (int j = 0; j < n; j++) inv[i, j] = m[i, n + j];
            return inv;
        }
    }
}
