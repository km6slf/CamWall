// CamWall AI - deterministic self-test of the event rules: CamWallAI --selftest [--selftest-out <folder>]
//
// Synthetic people and vehicles (boxes, and body poses where a rule reads them) go through the real ByteTracker,
// RuleEngine and EventBuilder at 5 frames a second on a simulated clock, the way Pipeline.cs drives them (detections
// while anything is tracked, an idle tick once a second when nothing is). Every alert is checked both ways: it fires
// when the behaviour happens and stays quiet for a look-alike that should not count. Then the recent-activity
// comparison (and its pause while a High alert is open), cool-downs, sensitivity, privacy masks, the storyboard and
// numbered boxes, JSON reply parsing, citations and the question time windows. Prints a table and returns the number
// of failures as the exit code. With --selftest-out, the storyboard and a masked frame are written there as PNG.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace CamWall.Ai
{
    public static class SelfTest
    {
        const double Aspect = 16.0 / 9;
        static readonly List<string[]> rows = new List<string[]>();
        static int fails;
        static readonly string Debug = Environment.GetEnvironmentVariable("CAMWALL_SELFTEST_DEBUG");

        class Actor
        {
            public string Label = "person";
            public Func<double, Box?> At;                // where it is at t seconds (null: not in view)
            public Func<double, Box, Pose> PoseAt;       // its body pose, when a rule reads one
        }

        class FakePose : IPoseSource
        {
            public Dictionary<int, Actor> Map = new Dictionary<int, Actor>();
            public double T; public long Utc;
            public bool Available { get { return true; } }
            public Pose Get(string cameraId, int trackId, out long utc)
            {
                utc = Utc; Actor a;
                if (!Map.TryGetValue(trackId, out a) || a.PoseAt == null) return null;
                var b = a.At(T); if (b == null) return null;
                return a.PoseAt(T, b.Value);
            }
        }

        class Result
        {
            public Dictionary<string, int> Hits = new Dictionary<string, int>();
            public Dictionary<string, double> First = new Dictionary<string, double>();
            public List<AiEvent> Events = new List<AiEvent>();
            public int Count(string a) { int n; return Hits.TryGetValue(a, out n) ? n : 0; }
        }

        // Run a scene for seconds; highOpen: force "a High alert is open" (else the builder's own state).
        static Result Run(string profile, List<ZoneRow> zones, List<Actor> actors, double seconds, Dictionary<string, object> sens = null,
                          Dictionary<string, object> settings = null, long startUtc = 1765112400000L /* 2025-12-07 13:00 UTC */,
                          Func<double, bool?> highOpen = null, Func<double, List<Track>, byte[]> frame = null, bool pose = false)
        {
            // fresh copies with their own ids (the same zone objects are shared between scenarios)
            var zl = new List<ZoneRow>(); long zid = 1;
            if (zones != null) foreach (var z in zones) zl.Add(new ZoneRow { Id = zid++, Name = z.Name, Kind = z.Kind, Points = new List<PointF>(z.Points) });
            var p = new ProfileRow { CameraId = "test", Profile = profile, Zones = zl, Sensitivity = sens ?? new Dictionary<string, object>(),
                Settings = settings ?? new Dictionary<string, object>() };
            var fp = new FakePose();
            var rules = new RuleEngine("test", p) { Pose = pose ? (IPoseSource)fp : new NoPose(), Aspect = Aspect, ToLocal = t => t };
            var tracker = new ByteTracker { Aspect = Aspect };
            var builder = new EventBuilder("test");
            tracker.OnRemoved = t => rules.TrackRemoved(t, t.LastSeenUtc + 4000);
            var res = new Result();
            long lastIdle = 0;
            for (int i = 0; i <= seconds * 5; i++)
            {
                double ts = i / 5.0; long now = startUtc + i * 200L;
                var dets = new List<Detection>();
                foreach (var a in actors) { var b = a.At(ts); if (b != null) dets.Add(new Detection { Box = b.Value, Label = a.Label, Score = 0.9f }); }
                bool? ho = highOpen == null ? null : highOpen(ts);
                List<AlertHit> hits;
                if (dets.Count == 0 && !tracker.AnyAlive)
                {
                    if (now - lastIdle < 1000) continue;
                    lastIdle = now;
                    hits = frame != null ? rules.Idle(now, ho ?? builder.HighOpen, frame(ts, new List<Track>()), 320, 180) : rules.Idle(now, ho ?? builder.HighOpen);
                }
                else
                {
                    var tracks = tracker.Update(dets, now);
                    fp.T = ts; fp.Utc = now; fp.Map.Clear();
                    foreach (var t in tracks)
                    {
                        Actor best = null; double bi = 0.3;
                        foreach (var a in actors) { var b = a.At(ts); if (b == null || a.Label != t.Label) continue; double iou = Box.IoU(b.Value, t.Box); if (iou > bi) { bi = iou; best = a; } }
                        if (best != null) fp.Map[t.Id] = best;
                    }
                    if (frame != null) { rules.Frame = frame(ts, tracks); rules.FrameW = 320; rules.FrameH = 180; }
                    hits = rules.Evaluate(tracks, now, ho ?? builder.HighOpen);
                    rules.Frame = null;
                    if (Debug != null && Debug == profile + ":" + (int)seconds && i % 5 == 0)
                        foreach (var t in tracks) Console.WriteLine(ts + " id " + t.Id + " " + t.Label + " box " + t.Box.W.ToString("0.000") + "x" + t.Box.H.ToString("0.000") + " v " + t.SpeedBh.ToString("0.00") + " hits " + t.Hits + " up " + t.UprightSeenUtc + " lying " + t.LyingSinceUtc + " door " + t.FirstDoorId + " zones " + string.Join(",", t.ZoneSince.Keys) + " start " + t.StartUtc);
                }
                foreach (var h in hits)
                {
                    res.Hits[h.Alert] = res.Count(h.Alert) + 1;
                    if (!res.First.ContainsKey(h.Alert)) res.First[h.Alert] = ts;
                }
                foreach (var (e, isNew) in builder.Process(hits, now, profile, "test", id => "test:" + id)) if (isNew) res.Events.Add(e);
            }
            return res;
        }

        // ---- actors
        static Box PersonBox(double fx, double fy, double h) { double w = 0.35 * h / Aspect; return new Box(fx - w / 2, fy - h, fx + w / 2, fy); }

        // from (x0, y0) at t0 moving vx, vy body heights a second until t1 (then standing), in view from tIn to tOut
        static Actor Walker(double x0, double y0, double vx, double vy, double h = 0.2, double t0 = 0, double t1 = 1e9, double tIn = 0, double tOut = 1e9, string label = "person")
        {
            return new Actor {
                Label = label,
                At = t =>
                {
                    if (t < tIn || t > tOut) return null;
                    double d = Math.Max(0, Math.Min(t, t1) - t0);
                    double fx = x0 + vx * d * h / Aspect, fy = y0 + vy * d * h;
                    if (label == "person") return PersonBox(fx, fy, h);
                    return new Box(fx - h * 1.2, fy - h, fx + h * 1.2, fy);   // a vehicle: wider than tall
                } };
        }

        static Actor Path(Func<double, PointF?> foot, double h = 0.2)
        {
            return new Actor { At = t => { var f = foot(t); return f == null ? (Box?)null : PersonBox(f.Value.X, f.Value.Y, h); } };
        }

        // a pose in body units: offsets from the top centre of the box, x in body heights (scaled to the picture), y down
        static void Kp(Pose p, int k, Box b, double ux, double uy) { p.X[k] = (float)(b.Center.X + ux * b.H / Aspect); p.Y[k] = (float)(b.Y1 + uy * b.H); p.C[k] = 0.9f; }

        // standing, facing the ground direction (fx, fy) (x right, y towards the camera)
        static Pose Standing(Box b, double fx, double fy)
        {
            var p = new Pose();
            for (int k = 0; k < 17; k++) Kp(p, k, b, 0, 0.5);
            double half = 0.1 * fy;   // facing the camera: left shoulder on the picture's right
            Kp(p, Pose.LShoulder, b, half, 0.2); Kp(p, Pose.RShoulder, b, -half, 0.2);
            Kp(p, Pose.Nose, b, 0.08 * fx, 0.07);
            Kp(p, Pose.LHip, b, half * 0.8, 0.5); Kp(p, Pose.RHip, b, -half * 0.8, 0.5);
            Kp(p, Pose.LWrist, b, 0.12, 0.45); Kp(p, Pose.RWrist, b, -0.12, 0.45);
            Kp(p, Pose.LAnkle, b, 0.05, 0.98); Kp(p, Pose.RAnkle, b, -0.05, 0.98);
            return p;
        }

        static void Check(string rule, string scenario, bool expectFire, Result r, string alert, string extra = null)
        {
            int n = r.Count(alert);
            bool fired = n > 0;
            bool pass = fired == expectFire;
            if (!pass) fails++;
            string got = fired ? "fired" + (r.First.ContainsKey(alert) ? " at " + r.First[alert].ToString("0.#", CultureInfo.InvariantCulture) + " s" : "") : "quiet";
            rows.Add(new[] { rule, scenario, expectFire ? "fires" : "quiet", got + (extra != null ? " (" + extra + ")" : ""), pass ? "PASS" : "FAIL" });
        }

        static void Check(string rule, string scenario, string expect, string got, bool pass)
        {
            if (!pass) fails++;
            rows.Add(new[] { rule, scenario, expect, got, pass ? "PASS" : "FAIL" });
        }

        static ZoneRow Zone(string kind, string name, params double[] xy)
        {
            var z = new ZoneRow { Kind = kind, Name = name };
            for (int i = 0; i + 1 < xy.Length; i += 2) z.Points.Add(new PointF(xy[i], xy[i + 1]));
            return z;
        }
        static List<ZoneRow> Zones(params ZoneRow[] z) { return new List<ZoneRow>(z); }
        static Dictionary<string, object> D(params object[] kv) { var d = new Dictionary<string, object>(); for (int i = 0; i + 1 < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1]; return d; }
        static long At(int hour, int minute = 0) { return new DateTimeOffset(2025, 12, 7, hour, minute, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(); }

        public static int Run(string outDir)
        {
            RunRules();
            RunHelpers(outDir);
            RunGpus();
            RunSearch();
            RunSources();
            int w0 = 0, w1 = 0, w2 = 0, w3 = 0;
            foreach (var r in rows) { w0 = Math.Max(w0, r[0].Length); w1 = Math.Max(w1, r[1].Length); w2 = Math.Max(w2, r[2].Length); w3 = Math.Max(w3, r[3].Length); }
            Console.WriteLine("| " + "Rule".PadRight(w0) + " | " + "Scenario".PadRight(w1) + " | " + "Expected".PadRight(w2) + " | " + "Got".PadRight(w3) + " | Result |");
            Console.WriteLine("|" + new string('-', w0 + 2) + "|" + new string('-', w1 + 2) + "|" + new string('-', w2 + 2) + "|" + new string('-', w3 + 2) + "|--------|");
            foreach (var r in rows) Console.WriteLine("| " + r[0].PadRight(w0) + " | " + r[1].PadRight(w1) + " | " + r[2].PadRight(w2) + " | " + r[3].PadRight(w3) + " | " + r[4].PadRight(6) + " |");
            Console.WriteLine();
            Console.WriteLine(rows.Count + " checks, " + fails + " failed");
            return fails;
        }

        static void RunRules()
        {
            // ---------------- aggressive pose: two people close; one strikes towards the other's body
            Func<double, Box, Pose> striker = (t, b) =>
            {
                var p = Standing(b, 1, 0);
                // from 2 s: a punch every 0.4 s (out 0.2 s, back 0.2 s), the wrist 0.75 body heights further each time
                bool outNow = t >= 2 && t <= 6 && ((int)Math.Round(t * 5) % 2 == 1);
                Kp(p, Pose.LWrist, b, outNow ? 0.95 : 0.2, 0.3);
                return p;
            };
            Func<double, Box, Pose> still = (t, b) => Standing(b, -1, 0);
            var a1 = new Actor { At = t => PersonBox(0.45, 0.7, 0.3), PoseAt = striker };
            var a2 = new Actor { At = t => PersonBox(0.52, 0.7, 0.3), PoseAt = still };
            Check("Aggressive pose", "repeated strikes towards a person close by for 4 s", true, Run("event_space", null, new List<Actor> { a1, a2 }, 10, pose: true), "aggression");
            Func<double, Box, Pose> wave = (t, b) =>
            {
                var p = Standing(b, 1, 0);
                Kp(p, Pose.LWrist, b, t >= 3 && t < 3.2 ? 0.95 : 0.2, 0.3);   // one quick move (a handshake, pointing)
                Kp(p, Pose.RWrist, b, -0.12, 0.2 + 0.1 * Math.Sin(t * 3));     // a slow wave
                return p;
            };
            var a3 = new Actor { At = t => PersonBox(0.45, 0.7, 0.3), PoseAt = wave };
            Check("Aggressive pose", "one quick move and a slow wave, close by", false, Run("event_space", null, new List<Actor> { a3, a2 }, 10, pose: true), "aggression");
            var far = new Actor { At = t => PersonBox(0.15, 0.7, 0.3), PoseAt = striker };
            Check("Aggressive pose", "same strikes with nobody within reach", false, Run("event_space", null, new List<Actor> { far, a2 }, 10, pose: true), "aggression");

            // ---------------- ring forming: 6 people converge on a point, stop around it, face it
            var ring = new List<Actor>(); var line = new List<Actor>();
            for (int i = 0; i < 6; i++)
            {
                double ang = i * Math.PI * 2 / 6 + 0.3;
                double cx = 0.5, cy = 0.6, h = 0.1;
                ring.Add(new Actor {
                    At = t => { double r = (t < 6 ? 3.5 - (3.5 - 1.6) * t / 6 : 1.6) * h; return PersonBox(cx + r * Math.Cos(ang) / Aspect, cy + r * Math.Sin(ang), h); },
                    PoseAt = (t, b) => { double fx = -Math.Cos(ang), fy = -Math.Sin(ang); return Standing(b, fx, fy); } });
                int k = i;
                line.Add(new Actor { At = t => PersonBox(0.1 + 0.05 * k + 0.6 * 0.1 * t / Aspect, 0.6, 0.1), PoseAt = (t, b) => Standing(b, 1, 0) });
            }
            Check("Ring forming", "6 people converge, stop in a ring and face the middle", true, Run("event_space", null, ring, 14, pose: true), "ring_forming");
            Check("Ring forming", "6 people walking together in a line", false, Run("event_space", null, line, 14, pose: true), "ring_forming");

            // ---------------- scatter: 8 people standing around a point run away from it at once
            var scatter = new List<Actor>(); var sameWay = new List<Actor>();
            for (int i = 0; i < 8; i++)
            {
                double ang = i * Math.PI * 2 / 8;
                double h = 0.1, x0 = 0.5 + 1.2 * h * Math.Cos(ang) / Aspect, y0 = 0.55 + 1.2 * h * Math.Sin(ang);
                scatter.Add(Walker(x0, y0, 2.5 * Math.Cos(ang), 2.5 * Math.Sin(ang), h, t0: 6));
                sameWay.Add(Walker(x0, y0, 2.5, 0, h, t0: 6));
            }
            Check("Scatter", "8 people standing, then all run away from the middle", true, Run("event_space", null, scatter, 9), "scatter");
            Check("Scatter", "8 people standing, then all run the same way", false, Run("event_space", null, sameWay, 9), "scatter");

            // ---------------- fallen person: walks upright, falls (1 s), lies still
            Func<double, double, double, Actor> faller = (tFall, tUp, xFoot) => new Actor {
                At = t =>
                {
                    double h0 = 0.2, w0 = 0.35 * h0 / Aspect, w1 = 0.2, h1 = 0.05;
                    double x = xFoot + (t < tFall ? (t - tFall) * 0.6 * h0 / Aspect : 0);
                    double k = t < tFall ? 0 : t < tFall + 1 ? t - tFall : t < tUp ? 1 : t < tUp + 1 ? 1 - (t - tUp) : 0;
                    double w = w0 + (w1 - w0) * k, hh = h0 + (h1 - h0) * k;
                    return new Box(x - w / 2, 0.8 - hh, x + w / 2, 0.8);
                } };
            Check("Fallen person", "falls and lies still for 35 s (box shape)", true, Run("event_space", null, new List<Actor> { faller(5, 1e9, 0.5) }, 42), "fallen_person");
            Check("Fallen person", "falls, lies 20 s, gets up", false, Run("event_space", null, new List<Actor> { faller(5, 25, 0.5) }, 42), "fallen_person");
            var sitter = new Actor { At = t => { double h = t < 5 ? 0.2 : 0.12, w = t < 5 ? 0.04 : 0.065; return new Box(0.5 - w / 2, 0.8 - h, 0.5 + w / 2, 0.8); } };
            Check("Fallen person", "sits down for 40 s", false, Run("event_space", null, new List<Actor> { sitter }, 45), "fallen_person");
            var desk = new Actor { At = t => new Box(0.2, 0.5, 0.8, 1.0) };
            Check("Fallen person", "desk shot: wide box cut off by the frame", false, Run("event_space", null, new List<Actor> { desk }, 45), "fallen_person");
            Func<double, Box, Pose> lyingPose = (t, b) =>
            {
                var p = Standing(b, 0, 1);
                if (b.W > b.H * 1.5 / Aspect)   // lying: shoulders on the left, hips on the right of the box
                {
                    for (int k = 0; k < 17; k++) { p.X[k] = (float)b.Center.X; p.Y[k] = (float)b.Center.Y; }
                    p.X[Pose.LShoulder] = p.X[Pose.RShoulder] = (float)(b.X1 + b.W * 0.25); p.X[Pose.LHip] = p.X[Pose.RHip] = (float)(b.X1 + b.W * 0.6);
                    p.Y[Pose.LShoulder] = (float)(b.Center.Y - 0.005); p.Y[Pose.RShoulder] = (float)(b.Center.Y + 0.005);
                }
                return p;
            };
            var fpose = faller(5, 1e9, 0.5); fpose.PoseAt = lyingPose;
            Check("Fallen person", "falls and lies 35 s (pose: torso horizontal)", true, Run("event_space", null, new List<Actor> { fpose }, 42, pose: true), "fallen_person");

            // ---------------- density change against the recent median (recent-activity comparison)
            Func<int, int, double, double, List<Actor>> crowd = (n1, n2, tSwitch, total) =>
            {
                var l = new List<Actor>();
                for (int i = 0; i < Math.Max(n1, n2); i++)
                {
                    int k = i;
                    l.Add(new Actor { At = t => { bool inView = t < tSwitch ? k < n1 : k < n2; if (!inView) return null; return PersonBox(0.08 + 0.07 * k, 0.5 + 0.03 * Math.Sin(t / 7 + k), 0.12); } });
                }
                return l;
            };
            var dUp = Run("event_space", null, crowd(3, 12, 12 * 60, 13 * 60), 13 * 60);
            Check("Density change", "3 people for 12 min, then 12 (up)", true, dUp, "density_change", "first after the jump: " + (dUp.First.ContainsKey("density_change") ? Math.Round(dUp.First["density_change"] - 720) + " s" : "-"));
            Check("Density change", "3 people steady for 13 min", false, Run("event_space", null, crowd(3, 3, 0, 13 * 60), 13 * 60), "density_change");
            Check("Density change", "12 people for 12 min, then 2 (down)", true, Run("event_space", null, crowd(12, 2, 12 * 60, 13 * 60), 13 * 60), "density_change");
            Check("Density change", "a jump in the first 5 minutes (still learning)", false, Run("event_space", null, crowd(3, 12, 4 * 60, 5 * 60), 5 * 60), "density_change");
            // empty scene: idle ticks teach the baseline (zero), then a crowd arrives
            Check("Density change", "empty for 12 min (idle ticks), then 8 people", true, Run("event_space", null, crowd(0, 8, 12 * 60, 13 * 60), 13 * 60), "density_change");
            // learning pauses while a High alert is open: 12 people during a 6-minute High alert do not become normal
            Func<double, bool?> highFrom = t => t >= 12 * 60 && t < 18 * 60;
            var paused = Run("event_space", null, crowd(3, 12, 12 * 60, 19 * 60), 19 * 60, highOpen: highFrom);
            bool afterClose = false; foreach (var e in paused.Events) if (e.Alert == "density_change" && e.StartUtc >= 1765112400000L + 18 * 60000L) afterClose = true;
            bool firedAfter = paused.Count("density_change") > 0;
            Check("Recent-activity pause", "12 people during a 6-min High alert, still unusual after it closes", "fires after close", firedAfter ? "fired" + (afterClose ? " (new event after close)" : " (event kept open)") : "quiet", firedAfter);
            var learned = Run("event_space", null, crowd(3, 12, 12 * 60, 19 * 60), 19 * 60, highOpen: t => false);
            // without the pause the 12 become the usual by the end: no hits in the last minute
            var lastMin = Run("event_space", null, crowd(3, 12, 12 * 60, 19 * 60), 19 * 60, highOpen: t => false);
            Check("Recent-activity pause", "same crowd with no High alert open: learned as normal", "quiet at the end", learned.Count("density_change") > 0 ? "fired early, then " + (EndsQuiet(lastMin, "density_change", 19 * 60) ? "quiet at the end" : "still firing") : "quiet", EndsQuiet(lastMin, "density_change", 19 * 60));

            // ---------------- group running / single runner
            Func<int, double, List<Actor>> runners = (n, v) => { var l = new List<Actor>(); for (int i = 0; i < n; i++) l.Add(Walker(0.1, 0.4 + 0.12 * i, v, 0, 0.12)); return l; };
            Check("Group running", "4 people running the same way (2.5 bh/s)", true, Run("event_space", null, runners(4, 2.5), 6), "group_running");
            Check("Group running", "4 people walking (0.8 bh/s)", false, Run("event_space", null, runners(4, 0.8), 6), "group_running");
            Check("Group running", "1 runner", false, Run("event_space", null, runners(1, 2.5), 6), "group_running");
            Check("Single runner", "1 runner (logged only)", true, Run("event_space", null, runners(1, 2.5), 6), "single_runner");
            Check("Single runner", "4 runners (that is a group)", false, Run("event_space", null, runners(4, 2.5), 6), "single_runner");
            Check("Single runner", "1 walker", false, Run("event_space", null, runners(1, 0.8), 6), "single_runner");
            // a walking pace seen through a feed that repeats frames (the picture changes every third frame, then jumps):
            // speed comes from the frames' times, so the jumps don't read as running
            Func<Actor, double, Actor> jerky = (w, every) => new Actor { Label = w.Label, At = t => w.At(Math.Floor(t / every + 1e-9) * every) };
            Check("Single runner", "1 walker (1.3 bh/s) through a feed repeating frames", false, Run("event_space", null, new List<Actor> { jerky(Walker(0.1, 0.4, 1.3, 0, 0.12), 0.6) }, 8), "single_runner");
            // sensitivity
            Check("Sensitivity", "3 runners, group running at normal (needs 3)", true, Run("event_space", null, runners(3, 2.5), 6), "group_running");
            Check("Sensitivity", "3 runners, group running at low (needs 4)", false, Run("event_space", null, runners(3, 2.5), 6, sens: D("group_running", "low")), "group_running");
            Check("Sensitivity", "2 runners, group running at high (needs 2)", true, Run("event_space", null, runners(2, 2.5), 6, sens: D("group_running", "high")), "group_running");
            Check("Sensitivity", "4 runners, group running off", false, Run("event_space", null, runners(4, 2.5), 6, sens: D("group_running", "off")), "group_running");
            Check("Sensitivity", "jogger at 2.0 bh/s: low raises the running speed to 2.34", false, Run("event_space", null, runners(1, 2.0), 6, sens: D("single_runner", "low")), "single_runner");

            // ---------------- restroom area: doors, medical emergency, following in, behind, lingering, after hours
            var door = Zone("door", "Unit 1", 0.45, 0.5, 0.55, 0.5, 0.55, 0.62, 0.45, 0.62);
            Func<double, Actor> goesIn = tIn => Path(t => t < tIn - 3 ? (PointF?)null : t <= tIn ? new PointF(0.5, 0.75 - (0.75 - 0.6) * (t - (tIn - 3)) / 3) : (PointF?)null, 0.2);
            var comesOut = Path(t => t < 300 ? (PointF?)null : t < 304 ? new PointF(0.5, 0.6 + 0.04 * (t - 300)) : (PointF?)null, 0.2);
            Check("Medical emergency", "someone enters a unit, nobody leaves for 21 min", true, Run("restroom_area", Zones(door), new List<Actor> { goesIn(10) }, 21 * 60 + 20), "medical_emergency");
            Check("Medical emergency", "someone enters, comes out after 5 min", false, Run("restroom_area", Zones(door), new List<Actor> { goesIn(10), comesOut }, 21 * 60 + 20), "medical_emergency");
            Check("Medical emergency", "minutes setting 5: occupied 6 min", true, Run("restroom_area", Zones(door), new List<Actor> { goesIn(10) }, 6 * 60 + 20, settings: D("emergencyMinutes", 5)), "medical_emergency");
            Check("Following in", "a second person enters right behind (2 s)", true, Run("restroom_area", Zones(door), new List<Actor> { goesIn(10), Shift(goesIn(12), 0.02) }, 30), "following_in");
            Check("Following in", "a second person enters 40 s later", false, Run("restroom_area", Zones(door), new List<Actor> { goesIn(10), goesIn(50) }, 70), "following_in");
            var behind = Zone("outofsight", "Behind units", 0.7, 0.3, 0.95, 0.3, 0.95, 0.6, 0.7, 0.6);
            Check("Behind the units", "a person standing in the out-of-sight zone", true, Run("restroom_area", Zones(behind), new List<Actor> { Walker(0.8, 0.5, 0, 0, 0.15) }, 8), "behind_units");
            Check("Behind the units", "a person walking past outside it", false, Run("restroom_area", Zones(behind), new List<Actor> { Walker(0.1, 0.8, 1, 0, 0.15) }, 8), "behind_units");
            var near = Zone("zone", "Near units", 0.2, 0.6, 0.8, 0.6, 0.8, 0.95, 0.2, 0.95);
            Check("Lingering", "a person near the units for 11 min without entering", true, Run("restroom_area", Zones(near, door), new List<Actor> { Walker(0.3, 0.85, 0, 0, 0.15) }, 11 * 60), "lingering");
            Check("Lingering", "a person near the units for 5 min, then leaves", false, Run("restroom_area", Zones(near, door), new List<Actor> { Walker(0.3, 0.85, 0, 0, 0.15, tOut: 300) }, 11 * 60), "lingering");
            Check("Lingering", "a person standing outside the near zone 11 min", false, Run("restroom_area", Zones(near, door), new List<Actor> { Walker(0.1, 0.4, 0, 0, 0.15) }, 11 * 60), "lingering");
            var hours = D("openTime", "08:00", "closeTime", "20:00");
            Check("After hours", "a person at 21:00 (open 08:00-20:00)", true, Run("restroom_area", null, new List<Actor> { Walker(0.3, 0.8, 0.5, 0, 0.15) }, 10, settings: hours, startUtc: At(21)), "after_hours");
            Check("After hours", "a person at 12:00", false, Run("restroom_area", null, new List<Actor> { Walker(0.3, 0.8, 0.5, 0, 0.15) }, 10, settings: hours, startUtc: At(12)), "after_hours");
            Check("After hours", "no hours set", false, Run("restroom_area", null, new List<Actor> { Walker(0.3, 0.8, 0.5, 0, 0.15) }, 10, startUtc: At(23)), "after_hours");

            // ---------------- tipping or damage: a unit's outline leans
            var unit = Zone("unit", "Unit 1", 0.4, 0.2, 0.6, 0.2, 0.6, 0.8, 0.4, 0.8);
            Func<double, double, double, Func<double, List<Track>, byte[]>> scene = (tLean, tDark, tPerson) => (t, tracks) =>
            {
                double lean = t >= tLean ? 0.35 : 0, light = t >= tDark ? 0.55 : 1;
                var f = new byte[320 * 180 * 3];
                for (int y = 0; y < 180; y++)
                    for (int x = 0; x < 320; x++)
                    {
                        double ny = y / 180.0, nx = x / 320.0;
                        double shift = lean * (0.8 - ny) * 0.3;   // the top moves sideways: leaning
                        bool inUnit = ny > 0.25 && ny < 0.78 && nx > 0.44 + shift && nx < 0.56 + shift;
                        bool stripe = inUnit && Math.Abs(nx - (0.5 + shift)) < 0.006;
                        int v = stripe ? 230 : inUnit ? 60 : 150 + (int)(20 * Math.Sin(nx * 30));
                        bool person = t >= tPerson && t < tPerson + 6 && nx > 0.42 && nx < 0.5 && ny > 0.3 && ny < 0.85;
                        if (person) v = 200;
                        v = (int)(v * light);
                        int i = (y * 320 + x) * 3; f[i] = f[i + 1] = f[i + 2] = (byte)v;
                    }
                return f;
            };
            var passer = Path(t => t >= 20 && t < 26 ? new PointF(0.46, 0.85) : (PointF?)null, 0.55);
            Check("Tipping or damage", "the unit leans at 15 s", true, Run("restroom_area", Zones(unit), new List<Actor>(), 25, frame: scene(15, 1e9, 1e9)), "tipping");
            Check("Tipping or damage", "the light drops to 55% at 15 s", false, Run("restroom_area", Zones(unit), new List<Actor>(), 25, frame: scene(1e9, 15, 1e9)), "tipping");
            Check("Tipping or damage", "a person passes in front of it", false, Run("restroom_area", Zones(unit), new List<Actor> { passer }, 30, frame: scene(1e9, 1e9, 20)), "tipping");
            Check("Tipping or damage", "no unit or door zone drawn", false, Run("restroom_area", null, new List<Actor>(), 25, frame: scene(15, 1e9, 1e9)), "tipping");

            // ---------------- parade route: crowd surge onto the route
            var route = Zone("route", "Route", 0.0, 0.45, 1.0, 0.45, 1.0, 0.65, 0.0, 0.65);
            var surge = new List<Actor>(); var parade = new List<Actor>();
            for (int i = 0; i < 6; i++)
            {
                double x = 0.15 + 0.12 * i;
                surge.Add(Walker(x, 0.4, 0, 0, 0.1, tIn: 0));                                 // spectators at the side...
                surge[i] = SurgeAt(x, 10 + 0.4 * i);                                          // ...stepping onto the route at 10-12 s
                parade.Add(Walker(0.02 + 0.1 * i, 0.55, 0.8, 0, 0.1));                         // marchers along the route
            }
            var spect = new List<Actor>(); for (int i = 0; i < 6; i++) spect.Add(Walker(0.15 + 0.12 * i, 0.4, 0, 0, 0.1));
            Check("Crowd surge onto route", "6 spectators step onto the route within 2 s", true, Run("parade_route", Zones(route), Concat(surge, parade), 16), "crowd_surge");
            var oneCrosser = Concat(spect, parade); oneCrosser.Add(SurgeAt(0.9, 10));
            Check("Crowd surge onto route", "parade moving, 1 spectator steps on", false, Run("parade_route", Zones(route), oneCrosser, 16), "crowd_surge");
            Check("Crowd surge onto route", "no Route zone drawn", false, Run("parade_route", null, Concat(surge, parade), 16), "crowd_surge");
            Check("Scatter (parade)", "8 people run away from one point", true, Run("parade_route", Zones(route), scatter, 9), "scatter");
            Check("Fallen person (parade)", "falls and lies still 35 s", true, Run("parade_route", Zones(route), new List<Actor> { faller(5, 1e9, 0.5) }, 42), "fallen_person");

            // ---------------- race course: fallen runner, wrong way, crowd crossing
            var course = Zone("route", "Course", 0.0, 0.5, 1.0, 0.5, 1.0, 0.85, 0.0, 0.85);
            Func<int, double, List<Actor>> field = (n, v) => { var l = new List<Actor>(); for (int i = 0; i < n; i++) { int k = i; l.Add(Walker(0.02 - 0.15 * (k % 4), 0.6 + 0.06 * (k % 4), v, 0, 0.1, t0: k * 1.5, tIn: k * 1.5)); } return l; };
            var wrong = Concat(field(8, 2.2), new List<Actor> { Walker(0.95, 0.7, -2.2, 0, 0.1, t0: 12, tIn: 12) });
            Check("Wrong-way runner", "runners going right, one runs left (2.2 bh/s)", true, Run("race_course", Zones(course), wrong, 18), "wrong_way");
            Check("Wrong-way runner", "all runners going right", false, Run("race_course", Zones(course), field(8, 2.2), 18), "wrong_way");
            var slowBack = Concat(field(8, 2.2), new List<Actor> { Walker(0.95, 0.7, -0.5, 0, 0.1, t0: 12, tIn: 12) });
            Check("Wrong-way runner", "a spectator walking back slowly (0.5 bh/s)", false, Run("race_course", Zones(course), slowBack, 18), "wrong_way");
            Check("Wrong-way runner", "courseDirection=left set: runners going right are wrong", true, Run("race_course", Zones(course), field(3, 2.2), 8, settings: D("courseDirection", "left")), "wrong_way");
            var crossers = new List<Actor>(); for (int i = 0; i < 3; i++) crossers.Add(Walker(0.3 + 0.15 * i, 0.42, 0, 1.0, 0.1, t0: 6 + i * 2));
            Check("Crowd crossing course", "3 people cross the course within 10 s", true, Run("race_course", Zones(course), Concat(field(6, 2.2), crossers), 16), "crowd_crossing");
            Check("Crowd crossing course", "1 person crosses", false, Run("race_course", Zones(course), Concat(field(6, 2.2), new List<Actor> { crossers[0] }), 16), "crowd_crossing");
            Check("Crowd crossing course", "runners only", false, Run("race_course", Zones(course), field(6, 2.2), 16), "crowd_crossing");
            Func<double, double, double, double, Actor> runnerFalls = (tFall, tUp, yFoot, x0) => new Actor {
                At = t =>
                {
                    double h0 = 0.1, w0 = 0.35 * h0 / Aspect, w1 = 0.11, h1 = 0.03;
                    double x = x0 + Math.Min(t, tFall) * 2.0 * h0 / Aspect;
                    double k = t < tFall ? 0 : t < tFall + 1 ? t - tFall : t < tUp ? 1 : t < tUp + 1 ? 1 - (t - tUp) : 0;
                    double w = w0 + (w1 - w0) * k, hh = h0 + (h1 - h0) * k;
                    return new Box(x - w / 2, yFoot - hh, x + w / 2, yFoot);
                } };
            Check("Fallen runner", "falls on the course, lies 12 s", true, Run("race_course", Zones(course), new List<Actor> { runnerFalls(4, 1e9, 0.7, 0.1) }, 18), "fallen_runner");
            Check("Fallen runner", "falls, back up after 5 s", false, Run("race_course", Zones(course), new List<Actor> { runnerFalls(4, 9, 0.7, 0.1) }, 18), "fallen_runner");
            Check("Fallen runner", "lies down 12 s off the course (spectators)", false, Run("race_course", Zones(course), new List<Actor> { runnerFalls(4, 1e9, 0.35, 0.1) }, 18), "fallen_runner");

            // ---------------- shelter entrance
            Check("Lingering at night", "a person stays 11 min at 23:00", true, Run("shelter_entrance", null, new List<Actor> { Walker(0.5, 0.8, 0, 0, 0.15) }, 11 * 60, startUtc: At(23)), "lingering_night");
            Check("Lingering at night", "the same at 14:00", false, Run("shelter_entrance", null, new List<Actor> { Walker(0.5, 0.8, 0, 0, 0.15) }, 11 * 60, startUtc: At(14)), "lingering_night");
            Check("Lingering at night", "5 min at 23:00", false, Run("shelter_entrance", null, new List<Actor> { Walker(0.5, 0.8, 0, 0, 0.15, tOut: 300) }, 11 * 60, startUtc: At(23)), "lingering_night");
            Check("Aggressive pose (shelter)", "repeated strikes close by", true, Run("shelter_entrance", null, new List<Actor> { a1, a2 }, 10, pose: true), "aggression");
            Check("Fallen person (shelter)", "falls and lies still 35 s", true, Run("shelter_entrance", null, new List<Actor> { faller(5, 1e9, 0.5) }, 42), "fallen_person");

            // ---------------- staging and parking
            var shours = D("openTime", "07:00", "closeTime", "19:00");
            Check("People after hours", "a person at 22:00 (open 07:00-19:00)", true, Run("staging_parking", null, new List<Actor> { Walker(0.3, 0.8, 0.6, 0, 0.15) }, 10, settings: shours, startUtc: At(22)), "people_after_hours");
            Check("People after hours", "a car driving at 22:00", false, Run("staging_parking", null, new List<Actor> { Walker(0.3, 0.8, 0.6, 0, 0.15, label: "car") }, 10, settings: shours, startUtc: At(22)), "people_after_hours");
            Check("People after hours", "a person at 12:00", false, Run("staging_parking", null, new List<Actor> { Walker(0.3, 0.8, 0.6, 0, 0.15) }, 10, settings: shours, startUtc: At(12)), "people_after_hours");
            var restricted = Zone("restricted", "Fire lane", 0.5, 0.5, 0.9, 0.5, 0.9, 0.95, 0.5, 0.95);
            Check("Vehicle in restricted zone", "a car drives into the fire lane and stays", true, Run("staging_parking", Zones(restricted), new List<Actor> { Walker(0.2, 0.8, 1.5, 0, 0.12, t1: 4, label: "car") }, 10), "vehicle_restricted");
            Check("Vehicle in restricted zone", "a person walks in the fire lane", false, Run("staging_parking", Zones(restricted), new List<Actor> { Walker(0.6, 0.8, 0.5, 0, 0.15) }, 10), "vehicle_restricted");
            Check("Vehicle in restricted zone", "a car parked outside it", false, Run("staging_parking", Zones(restricted), new List<Actor> { Walker(0.2, 0.8, 0, 0, 0.12, label: "car") }, 10), "vehicle_restricted");

            // ---------------- perimeter at night
            Check("Person or vehicle", "a person walks along the fence", true, Run("perimeter_night", null, new List<Actor> { Walker(0.1, 0.7, 0.8, 0, 0.15) }, 8), "any_presence");
            Check("Person or vehicle", "a car drives past", true, Run("perimeter_night", null, new List<Actor> { Walker(0.1, 0.8, 1.5, 0, 0.12, label: "car") }, 8), "any_presence");
            Check("Person or vehicle", "a parked car (part of the scene)", false, Run("perimeter_night", null, new List<Actor> { Walker(0.3, 0.8, 0, 0, 0.12, label: "car") }, 20), "any_presence");
            Check("Person or vehicle", "a person at 12:00, watch hours 20:00-06:00", false, Run("perimeter_night", null, new List<Actor> { Walker(0.1, 0.7, 0.8, 0, 0.15) }, 8,
                settings: D("activeFrom", "20:00", "activeTo", "06:00"), startUtc: At(12)), "any_presence");
            Check("Person or vehicle", "a person at 02:00, watch hours 20:00-06:00", true, Run("perimeter_night", null, new List<Actor> { Walker(0.1, 0.7, 0.8, 0, 0.15) }, 8,
                settings: D("activeFrom", "20:00", "activeTo", "06:00"), startUtc: At(2)), "any_presence");

            // ---------------- cool-down (EventBuilder): 2 minutes per alert and zone after the last hit
            var b = new EventBuilder("test");
            long t0 = 1765112400000L; int opened = 0;
            Action<long, string> hit = (t, zone) =>
            {
                foreach (var (e, isNew) in b.Process(new List<AlertHit> { new AlertHit { Alert = "x", Label = "X", Severity = "medium", Zone = zone, Score = 0.5 } }, t, "event_space", "test", id => "k" + id)) if (isNew) opened++;
            };
            Action<long> tick = t => { foreach (var (e, isNew) in b.Process(new List<AlertHit>(), t, "event_space", "test", id => "k" + id)) if (isNew) opened++; };
            for (int i = 0; i <= 50; i++) hit(t0 + i * 200, "A");            // hits for 10 s
            for (int i = 1; i <= 50; i++) tick(t0 + 10000 + i * 1000);        // quiet 50 s: closes after 30 s
            hit(t0 + 70000, "A");                                              // 60 s after the last hit: inside the cool-down
            int afterRepeat = opened;
            hit(t0 + 70000, "B");                                              // another zone: its own event
            int otherZone = opened;
            for (int i = 1; i <= 200; i++) tick(t0 + 70000 + i * 1000);       // 200 s quiet
            hit(t0 + 280000, "A");                                             // 210 s after the last hit: a new event
            Check("Cool-down", "same alert and zone again 60 s after the last hit", "no new event", (afterRepeat - 1) + " new", afterRepeat == 1);
            Check("Cool-down", "same alert, another zone", "new event", (otherZone - afterRepeat) + " new", otherZone == 2);
            Check("Cool-down", "same alert and zone 210 s after the last hit", "new event", (opened - otherZone) + " new", opened == 3);
            // a long event (5 min of hits) that just closed: a repeat 40 s later must not open a new one
            var b2 = new EventBuilder("test"); int o2 = 0;
            for (int i = 0; i <= 300; i++) foreach (var (e, isNew) in b2.Process(new List<AlertHit> { new AlertHit { Alert = "y", Label = "Y", Severity = "medium", Zone = "", Score = 0.5 } }, t0 + i * 1000L, "event_space", "test", id => "k")) if (isNew) o2++;
            for (int i = 1; i <= 40; i++) foreach (var (e, isNew) in b2.Process(new List<AlertHit>(), t0 + 300000 + i * 1000L, "event_space", "test", id => "k")) if (isNew) o2++;
            foreach (var (e, isNew) in b2.Process(new List<AlertHit> { new AlertHit { Alert = "y", Label = "Y", Severity = "medium", Zone = "", Score = 0.5 } }, t0 + 341000, "event_space", "test", id => "k")) if (isNew) o2++;
            Check("Cool-down", "a 5-minute event closed; repeat 41 s after its last hit", "no new event", (o2 - 1) + " new", o2 == 1);
        }

        static bool EndsQuiet(Result r, string alert, double total)
        {
            // the builder's events: the last one ended well before the end
            foreach (var e in r.Events) if (e.Alert == alert && e.LastHitUtc >= 1765112400000L + (long)((total - 30) * 1000)) return false;
            return true;
        }

        static Actor SurgeAt(double x, double tStep)
        {
            return Path(t => new PointF(x, t < tStep ? 0.4 : Math.Min(0.58, 0.4 + (t - tStep) * 0.12)), 0.1);
        }

        static Actor Shift(Actor a, double dx)
        {
            return new Actor { Label = a.Label, PoseAt = a.PoseAt, At = t => { var b = a.At(t); return b == null ? (Box?)null : new Box(b.Value.X1 + dx, b.Value.Y1, b.Value.X2 + dx, b.Value.Y2); } };
        }

        static List<Actor> Concat(List<Actor> a, List<Actor> b) { var l = new List<Actor>(a); l.AddRange(b); return l; }

        // ---- non-rule helpers
        static void RunHelpers(string outDir)
        {
            // privacy mask: a triangle blacked out, the rest untouched; Covers()
            int w = 320, h = 180;
            var f = new byte[w * h * 3]; for (int i = 0; i < f.Length; i++) f[i] = 200;
            var p = new ProfileRow(); p.Zones.Add(Zone("mask", "Window", 0.1, 0.1, 0.5, 0.1, 0.1, 0.6));
            PrivacyMask.Apply(f, w, h, PrivacyMask.Polygons(p));
            Func<double, double, byte> px = (x, y) => f[((int)(y * h) * w + (int)(x * w)) * 3];
            bool maskOk = px(0.15, 0.15) == 0 && px(0.45, 0.5) == 200 && px(0.9, 0.9) == 200 && px(0.2, 0.3) == 0;
            Check("Privacy mask", "polygon blacked out, outside untouched", "inside 0, outside 200", "inside " + px(0.15, 0.15) + ", outside " + px(0.9, 0.9), maskOk);
            bool cov = PrivacyMask.Covers(p, new Box(0.12, 0.12, 0.2, 0.25)) && !PrivacyMask.Covers(p, new Box(0.6, 0.6, 0.7, 0.8));
            Check("Privacy mask", "Covers(): box inside / outside the mask", "true / false", cov ? "true / false" : "wrong", cov);

            // storyboard with numbered boxes, and the frame choice
            var frames = new List<MediaFrame>();
            var numbers = new Dictionary<int, int> { { 7, 1 }, { 9, 2 } };
            for (int i = 0; i < 7; i++)
            {
                var g = new byte[w * h * 3];
                for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) { int k = (y * w + x) * 3; g[k] = (byte)(40 + i * 25); g[k + 1] = (byte)(x * 255 / w); g[k + 2] = (byte)(y * 255 / h); }
                PrivacyMask.Apply(g, w, h, PrivacyMask.Polygons(p));
                frames.Add(new MediaFrame { Bgr = g, W = w, H = h, Utc = 1765112400000L + i * 1000, Role = i < 2 ? "before" : i == 2 ? "onset" : i == 3 ? "peak" : i < 6 ? "crop" : "after",
                    Boxes = new List<(int, string, Box)> { (7, "person", new Box(0.55 + i * 0.03, 0.4, 0.65 + i * 0.03, 0.9)), (9, "car", new Box(0.1, 0.7, 0.35, 0.95)), (11, "person", new Box(0.8, 0.2, 0.85, 0.4)) } });
            }
            var chosen = Narrator.Choose(frames, 6);
            bool chooseOk = chosen.Count == 6 && chosen.Exists(x => x.Role == "onset") && chosen.Exists(x => x.Role == "after") && chosen.FindAll(x => x.Role == "crop").Count == 1;
            Check("Event frames", "7 frames trimmed to 6 (one crop dropped)", "onset+after kept", string.Join(",", chosen.ConvertAll(x => x.Role)), chooseOk);
            var four = Narrator.Choose(frames, 4);
            Check("Event frames", "7 frames trimmed to 4", "before, onset, peak, after", string.Join(",", four.ConvertAll(x => x.Role)), string.Join(",", four.ConvertAll(x => x.Role)) == "before,onset,peak,after");
            var pics = new List<(byte[], int, int)>();
            foreach (var c in chosen) pics.Add((Render.WithBoxes(c, numbers), c.W, c.H));
            int sw, sh; var grid = Render.Storyboard(pics, out sw, out sh);
            Check("Storyboard", "2 x 3 grid of 400 x 225 panels", "1200 x 450", sw + " x " + sh, sw == 1200 && sh == 450);
            var boxed = Render.WithBoxes(frames[2], numbers);
            int bx = (int)(0.55 * w + 0.06 * w), by = (int)(0.9 * h);   // the person box's bottom edge, amber
            bool boxOk = boxed[(by * w + (bx + 3)) * 3 + 1] == 230 && boxed[(by * w + (bx + 3)) * 3 + 2] == 255;
            bool unnumbered = boxed[((int)(0.3 * h) * w + (int)(0.8 * w)) * 3 + 1] == frames[2].Bgr[((int)(0.3 * h) * w + (int)(0.8 * w)) * 3 + 1];
            Check("Numbered boxes", "event tracks boxed, other tracks not", "boxed / untouched", (boxOk ? "boxed" : "missing") + " / " + (unnumbered ? "untouched" : "drawn"), boxOk && unnumbered);
            if (!string.IsNullOrEmpty(outDir))
            {
                Directory.CreateDirectory(outDir);
                File.WriteAllBytes(System.IO.Path.Combine(outDir, "storyboard.png"), SmallPng.FromBmp(Picture.Bmp(grid, sw, sh), 1200));
                File.WriteAllBytes(System.IO.Path.Combine(outDir, "masked.png"), SmallPng.FromBmp(Picture.Bmp(f, w, h), 640));
                File.WriteAllBytes(System.IO.Path.Combine(outDir, "boxed.png"), SmallPng.FromBmp(Picture.Bmp(boxed, w, h), 640));
            }

            // JSON replies
            var j1 = Narrator.ParseJsonReply("```json\n{\"description\": \"Two people push each other.\", \"objects\": [{\"n\": 1, \"doing\": \"pushing\"}]}\n```");
            var j2 = Narrator.ParseJsonReply("Two people push each other near the stage.");
            Check("JSON reply", "fenced JSON / plain text", "parsed / null", (j1 != null && AddonServer.Str(j1, "description") == "Two people push each other." ? "parsed" : "wrong") + " / " + (j2 == null ? "null" : "parsed"),
                j1 != null && j2 == null);
            Check("Double check", "answers: 'Yes.', 'no', 'Unclear - dark', 'maybe'", "yes,no,unclear,unclear",
                string.Join(",", new[] { "Yes.", "no", "Unclear - dark", "maybe" }.Select2(Narrator.ParseYesNo)),
                string.Join(",", new[] { "Yes.", "no", "Unclear - dark", "maybe" }.Select2(Narrator.ParseYesNo)) == "yes,no,unclear,unclear");
            Check("Double check", "question for a fall / ring / aggression", "adapted", Narrator.CheckQuestion("fallen_person") + " | " + Narrator.CheckQuestion("aggression"),
                Narrator.CheckQuestion("fallen_person").Contains("lying") && Narrator.CheckQuestion("ring_forming").Contains("ring") && Narrator.CheckQuestion("aggression") == "Is there physical aggression?");

            // citations
            var cite = new Cite();
            string sent = cite.ToModel("Busy at the gate [ai-cam1-1765112400000-abc] and later [ai-cam2-1765112460000-xyz].");
            string back = cite.FromModel("A fall [E1] and a fight [E2, E1]; also [E9] and (see E2).");
            bool citeOk = sent.Contains("[E1]") && sent.Contains("[E2]") && back.Contains("[ai-cam1-1765112400000-abc]") && back.Contains("[ai-cam2-1765112460000-xyz] [ai-cam1-1765112400000-abc]") && !back.Contains("E9");
            Check("Citations", "[E1] -> event id, unknown [E9] dropped", "mapped", back, citeOk);

            // question windows (local time = UTC here)
            var tz = TimeZoneInfo.Utc; long now = At(23, 30); long a, b; string said;
            Narrator.Window("what happened at the restroom area after 21:00?", now, tz, out a, out b, out said);
            bool w1 = a == At(21) && b == now;
            Narrator.Window("anything between 20:00 and 22:15?", now, tz, out long a2, out long b2, out said);
            bool w2 = a2 == At(20) && b2 == At(22, 15);
            Narrator.Window("falls in the last 30 minutes", now, tz, out long a3, out long b3, out said);
            bool w3 = a3 == now - 30 * 60000L;
            Narrator.Window("what happened on camera 2?", now, tz, out long a4, out long b4, out said);
            bool w4 = a4 == now - 24 * 3600000L;
            Narrator.Window("after 9pm", At(1, 0), tz, out long a5, out long b5, out said);
            bool w5 = a5 == At(21) - 24 * 3600000L;
            Check("Question window", "after 21:00 / between / last 30 min / no time / after 9pm past midnight", "right windows",
                (w1 ? "ok" : "bad") + "," + (w2 ? "ok" : "bad") + "," + (w3 ? "ok" : "bad") + "," + (w4 ? "ok" : "bad") + "," + (w5 ? "ok" : "bad"), w1 && w2 && w3 && w4 && w5);

            // scene zones: thousandths and fractions
            var pts = Assist.ParsePoints(new List<object> { new List<object> { 100.0, 200.0 }, new List<object> { 500.0, 200.0 }, new List<object> { 500.0, 900.0 } });
            var pts2 = Assist.ParsePoints(new List<object> { new List<object> { 0.1, 0.2 }, new List<object> { 0.5, 0.2 }, new List<object> { 0.5, 0.9 } });
            bool ptOk = pts.Count == 3 && Math.Abs(Convert.ToDouble(((Dictionary<string, object>)pts[2])["y"]) - 0.9) < 1e-9 && Math.Abs(Convert.ToDouble(((Dictionary<string, object>)pts2[0])["x"]) - 0.1) < 1e-9;
            Check("Scene zones", "points in thousandths and in fractions", "both 0..1", ptOk ? "both 0..1" : "wrong", ptOk);
        }

        // ---- GPUs: a fake Linux sysfs tree (an AMD APU passed through to a VM, a discrete AMD card, Intel iGPU and Arc)
        // PCI addresses have colons, which Windows doesn't allow in folder names
        static string Pci(string root, string addr) { return System.IO.Path.Combine(root, OperatingSystem.IsWindows() ? addr.Replace(':', '-') : addr); }

        static void Sys(string dir, params string[] kv)
        {
            Directory.CreateDirectory(dir);
            for (int i = 0; i + 1 < kv.Length; i += 2) File.WriteAllText(System.IO.Path.Combine(dir, kv[i]), kv[i + 1] + "\n");
        }

        static void RunGpus()
        {
            string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "camwall-selftest-sysfs-" + Environment.ProcessId);
            try
            {
                const long G = 1024L * 1024 * 1024;
                string apu = Pci(root, "0000:00:10.0"), dgpu = Pci(root, "0000:03:00.0"),
                       unknownApu = Pci(root, "0000:04:00.0"), igpu = Pci(root, "0000:00:02.0"),
                       arc = Pci(root, "0000:05:00.0"), nic = Pci(root, "0000:06:00.0");
                Sys(apu, "class", "0x038000", "vendor", "0x1002", "device", "0x1586", "mem_info_vram_total", (4 * G).ToString(), "mem_info_gtt_total", (50 * G).ToString());
                Sys(dgpu, "class", "0x030000", "vendor", "0x1002", "device", "0x744c", "mem_info_vram_total", (24 * G).ToString(), "mem_info_gtt_total", (48 * G).ToString(), "mem_info_vram_vendor", "samsung");
                Sys(unknownApu, "class", "0x030000", "vendor", "0x1002", "device", "0x1999", "mem_info_vram_total", (2 * G).ToString(), "mem_info_gtt_total", (30 * G).ToString());
                Sys(igpu, "class", "0x030000", "vendor", "0x8086", "device", "0x7d55");
                Sys(arc, "class", "0x030000", "vendor", "0x8086", "device", "0xe211");
                Sys(nic, "class", "0x020000", "vendor", "0x8086", "device", "0x125c");
                var a = Gpus.ReadPciDevice(apu, 0, null);
                bool apuOk = a != null && a.Integrated && Gpus.Mb(a.Memory) == 4096 && Gpus.Mb(a.Shared) == 50 * 1024;
                Check("GPU (Linux)", "AMD APU passed through as class 0x0380, 4 GB carve-out, 50 GB GTT", "integrated, 4096 + 51200 MB",
                    a == null ? "not found" : (a.Integrated ? "integrated" : "discrete") + ", " + Gpus.Mb(a.Memory) + " + " + Gpus.Mb(a.Shared) + " MB", apuOk);
                var d = Gpus.ReadPciDevice(dgpu, 1, null); var u = Gpus.ReadPciDevice(unknownApu, 2, null);
                Check("GPU (Linux)", "discrete Radeon (24 GB, own memory) / unknown AMD with 2 GB VRAM, 30 GB GTT", "discrete / integrated",
                    (d != null && !d.Integrated ? "discrete" : "wrong") + " / " + (u != null && u.Integrated ? "integrated" : "wrong"), d != null && !d.Integrated && u != null && u.Integrated);
                var i = Gpus.ReadPciDevice(igpu, 3, null); var b = Gpus.ReadPciDevice(arc, 4, null);
                bool notGpu = Gpus.ReadPciDevice(nic, 5, null) == null;
                Check("GPU (Linux)", "Intel Meteor Lake iGPU / Arc Pro B60 (no lspci names) / a network card", "integrated / discrete / skipped",
                    (i != null && i.Integrated ? "integrated" : "wrong") + " / " + (b != null && !b.Integrated ? "discrete" : "wrong") + " / " + (notGpu ? "skipped" : "listed"),
                    i != null && i.Integrated && b != null && !b.Integrated && notGpu);
                // names (lspci's by the folder's address): an older pci.ids (Debian trixie) / a more specific one / none; the VM's bochs VGA next to the B60
                string qemu = Pci(root, "0000:00:01.0");
                Sys(qemu, "class", "0x030000", "vendor", "0x1234", "device", "0x1111");
                var oldIds = Gpus.ReadPciDevice(arc, 4, new Dictionary<string, string> { { Gpus.ShortPci(System.IO.Path.GetFileName(arc)), "Intel Battlemage G21 [Intel Graphics]" } });
                var newIds = Gpus.ReadPciDevice(arc, 4, new Dictionary<string, string> { { Gpus.ShortPci(System.IO.Path.GetFileName(arc)), "Intel Battlemage G21 [Arc Pro B60 24GB]" } });
                var vga = Gpus.ReadPciDevice(qemu, 6, new Dictionary<string, string> { { Gpus.ShortPci(System.IO.Path.GetFileName(qemu)), "Vendor 1234 Device 1111" } });
                string names = oldIds.Name + " / " + newIds.Name + " / " + b.Name + " / " + vga.Name + (vga.Virtual ? " (virtual)" : "");
                Check("GPU names (Linux)", "B60 with old pci.ids / newer, more specific / no lspci; QEMU VGA", "built-in name, lspci's, built-in; virtual",
                    names, names == "Intel Battlemage G21 [Arc Pro B60] / Intel Battlemage G21 [Arc Pro B60 24GB] / Intel Battlemage G21 [Arc Pro B60] / QEMU/Bochs standard VGA (virtual)");
                string vwhy;
                var vchoice = Gpus.Choose(new List<GpuInfo> { vga, b }, "auto", out vwhy);
                var vonly = Gpus.Choose(new List<GpuInfo> { vga }, "auto", out vwhy);
                Check("GPU choice", "auto with the QEMU VGA (0 MB, not integrated) and the B60 / the QEMU VGA alone", "the B60 / none",
                    (vchoice == null ? "none" : vchoice.Name) + " / " + (vonly == null ? "none" : vonly.Name), vchoice == b && vonly == null);
                Check("GPU (OpenVINO)", "device for the Arc next to an Intel iGPU / for the iGPU", "GPU.1 / GPU.0",
                    Gpus.OpenVinoDevice(b, new List<GpuInfo> { i, b }) + " / " + Gpus.OpenVinoDevice(i, new List<GpuInfo> { i, b }),
                    Gpus.OpenVinoDevice(b, new List<GpuInfo> { i, b }) == "GPU.1" && Gpus.OpenVinoDevice(i, new List<GpuInfo> { i, b }) == "GPU.0");
            }
            finally { try { Directory.Delete(root, true); } catch { } }

            // xe memory regions: system memory, then one VRAM tile of 24 GB (Arc Pro B60) with 1 GB in use
            {
                var xb = new byte[8 + 2 * 88];
                BitConverter.GetBytes(2u).CopyTo(xb, 0);
                BitConverter.GetBytes((ushort)0).CopyTo(xb, 8); BitConverter.GetBytes(64L << 30).CopyTo(xb, 16);
                BitConverter.GetBytes((ushort)1).CopyTo(xb, 8 + 88); BitConverter.GetBytes(24L << 30).CopyTo(xb, 16 + 88); BitConverter.GetBytes(1L << 30).CopyTo(xb, 24 + 88);
                long xu; long xt = XeQuery.ParseRegions(xb, out xu);
                Check("GPU (Linux)", "xe memory regions: system memory + a 24 GB VRAM tile, 1 GB used", "24576 MB, 1024 MB used",
                    Gpus.Mb(xt) + " MB, " + Gpus.Mb(xu) + " MB used", xt == 24L << 30 && xu == 1L << 30);
            }

            // search: a crop's stored box, read back for the parked-vehicle check
            {
                Box pb; bool okb = VecIndex.BoxOf("[0.1,0.2,0.5,0.6]", out pb); Box nb; bool bad = VecIndex.BoxOf("[0.1,x,0.5,0.6]", out nb);
                Check("Search", "a crop's box \"[0.1,0.2,0.5,0.6]\" / a damaged one", "read / refused",
                    (okb ? "read" : "refused") + " / " + (bad ? "read" : "refused"), okb && !bad && Math.Abs(pb.X2 - 0.5) < 1e-9 && Box.IoU(pb, new Box(0.1, 0.2, 0.5, 0.6)) > 0.99);
            }

            // gpu_busy_percent: a normal reading, unreadable, out of range, and 100% that never moves
            var t = new GpuStatus.BusyTrack(); string note;
            double? v1 = GpuStatus.AmdBusy("37", t, 0, out note);
            double? v2 = GpuStatus.AmdBusy(null, t, 1000, out note);
            double? v3 = GpuStatus.AmdBusy("255", t, 2000, out note);
            var t2 = new GpuStatus.BusyTrack();
            double? s0 = GpuStatus.AmdBusy("100", t2, 0, out note), s1 = GpuStatus.AmdBusy("100", t2, 30000, out note), s2 = GpuStatus.AmdBusy("100", t2, GpuStatus.StuckMs + 1000, out note);
            double? s3 = GpuStatus.AmdBusy("42", t2, GpuStatus.StuckMs + 2000, out note);
            Func<double?, string> f = x => x == null ? "unknown" : x.Value.ToString(CultureInfo.InvariantCulture);
            Check("GPU busy (amdgpu)", "37 / unreadable / 255 / 100 at 0 s, 30 s, 61 s / then 42", "37,unknown,unknown,100,100,unknown,42",
                string.Join(",", new[] { v1, v2, v3, s0, s1, s2, s3 }.Select2(f)), string.Join(",", new[] { v1, v2, v3, s0, s1, s2, s3 }.Select2(f)) == "37,unknown,unknown,100,100,unknown,42");

            // automatic choice: free memory, and GPUs kept out of it
            const long GB = 1024L * 1024 * 1024;
            var l = new List<GpuInfo> {
                new GpuInfo { Index = 0, Name = "NVIDIA GeForce RTX 4070", VendorId = Gpus.Nvidia, Memory = 12 * GB, Used = 1 * GB },
                new GpuInfo { Index = 1, Name = "NVIDIA GeForce RTX 5060 Ti", VendorId = Gpus.Nvidia, Memory = 16 * GB, Used = 0 },
                new GpuInfo { Index = 2, Name = "NVIDIA GeForce RTX 5060 Ti", VendorId = Gpus.Nvidia, Memory = 16 * GB, Used = 11 * GB + GB / 2 },
                new GpuInfo { Index = 3, Name = "AMD Radeon 8060S", VendorId = Gpus.Amd, Memory = 4 * GB, Shared = 50 * GB, Integrated = true } };
            string why;
            var c1 = Gpus.Choose(l, "auto", out why);
            var c2 = Gpus.Choose(l, "auto", out why, new List<string> { "1" });
            var c3 = Gpus.Choose(l, "1", out why, new List<string> { "1" });
            var c4 = Gpus.Choose(l, "auto", out why, Gpus.ParseExclude(new List<object> { "RTX", 3L }));
            Check("GPU choice", "auto: 16 GB free / 11 GB free / 11.5 of 16 GB used; then #1 excluded; #1 by number; all excluded", "#1, #0, #1, none",
                (c1 == null ? "none" : "#" + c1.Index) + ", " + (c2 == null ? "none" : "#" + c2.Index) + ", " + (c3 == null ? "none" : "#" + c3.Index) + ", " + (c4 == null ? "none" : "#" + c4.Index),
                c1 != null && c1.Index == 1 && c2 != null && c2.Index == 0 && c3 != null && c3.Index == 1 && c4 == null);
            // by PCI location (what the Hardware page saves; DXGI numbering differs between a service and a user)
            l[0].Pci = "02:00.0"; l[1].Pci = "03:00.0"; l[2].Pci = "04:00.0";
            var p1 = Gpus.Choose(l, Gpus.Normalise("pci:04:00.0"), out why);
            var p2 = Gpus.Choose(l, Gpus.Normalise("PCI 0000:02:00.0"), out why);
            var p3 = Gpus.Choose(l, "auto", out why, Gpus.ParseExclude("pci:03:00.0"));
            Check("GPU choice by PCI", "pci:04:00.0 / PCI 0000:02:00.0 / auto without pci:03:00.0", "#2 NVIDIA GeForce RTX 5060 Ti (PCI 04:00.0), #0, #0",
                (p1 == null ? "none" : p1.Label) + ", " + (p2 == null ? "none" : "#" + p2.Index) + ", " + (p3 == null ? "none" : "#" + p3.Index),
                p1 != null && p1.Index == 2 && p1.Label == "#2 NVIDIA GeForce RTX 5060 Ti (PCI 04:00.0)" && p2 != null && p2.Index == 0 && p3 != null && p3.Index == 0);
        }

        // ---- search: query words, the attribute filter and SigLIP, colour leakage
        static VecIndex.Entry Crop(string id, string upper, string lower, double hat, double bag, int upperBin, int lowerBin)
        {
            var h = new float[Attributes.Regions * Attributes.Bins];
            h[1 * Attributes.Bins + upperBin] = 1; h[2 * Attributes.Bins + lowerBin] = 1;
            return new VecIndex.Entry { Id = id, Track = "t" + id, Label = "person", Upper = upper, Lower = lower, Hat = hat, Bag = bag, Hist = h };
        }

        static void RunSearch()
        {
            var cams = new List<(string, string)>(); var zones = new List<string>(); var now = new DateTime(2026, 12, 7, 12, 0, 0);
            var q1 = QueryParser.Parse("teal top", now, cams, zones);
            Check("Search words", "\"teal top\": no hard colour, prefers green/blue", "upper -, near green,blue",
                "upper " + (q1.Upper ?? "-") + ", near " + string.Join(",", q1.UpperNear), q1.Upper == null && q1.UpperNear.Contains("green") && q1.UpperNear.Contains("blue"));
            var q2 = QueryParser.Parse("backpack", now, cams, zones);
            Check("Search words", "\"backpack\": text prompt", "a person carrying a backpack", q2.Prompt, q2.Prompt == "a photo of a person carrying a backpack" && q2.Bag == true);
            var q3 = QueryParser.Parse("man in a red jacket and navy pants", now, cams, zones);
            Check("Search words", "\"red jacket and navy pants\"", "upper red, lower near blue,black", "upper " + q3.Upper + ", lower near " + string.Join(",", q3.LowerNear),
                q3.Upper == "red" && q3.Lower == null && q3.LowerNear.Count == 2 && q3.LowerNear[0] == "blue");

            // 20 people; SigLIP likes #0 best, but its top was counted blue; the filter asks for green
            int blue = Array.IndexOf(Attributes.Colours, "blue"), green = Array.IndexOf(Attributes.Colours, "green"), grey = Array.IndexOf(Attributes.Colours, "grey");
            var cands = new List<VecIndex.Entry>(); var sims = new double[20];
            for (int k = 0; k < 20; k++) { cands.Add(k == 0 ? Crop("0", "blue", "grey", 0, 0, blue, grey) : Crop(k.ToString(), k < 5 ? "green" : "grey", "grey", 0, k == 7 ? 0.9 : 0.1, k < 5 ? green : grey, grey)); sims[k] = 0.12 - k * 0.002; }
            var green1 = QueryParser.Parse("green top", now, cams, zones);
            int n;
            var r1 = SearchService.Rank(cands, sims, green1, 60, out n);
            bool kept = r1.Exists(x => x.e.Id == "0"), cut = !r1.Exists(x => x.e.Id == "19");
            Check("Search filter", "\"green top\": SigLIP's best (pixels said blue) / a grey top ranked last", "kept / filtered", (kept ? "kept" : "filtered") + " / " + (cut ? "filtered" : "kept"), kept && cut);
            var r2 = SearchService.Rank(cands, sims, q1, 60, out n);
            Check("Search filter", "\"teal top\": nothing filtered, best SigLIP match first", "20 kept, #0 first", n + " kept, #" + r2.OrderByDescending(x => x.score).First().e.Id + " first",
                n == 20 && r2.OrderByDescending(x => x.score).First().e.Id == "0");
            var r3 = SearchService.Rank(cands, sims, q2, 60, out n);
            var top3 = r3.OrderByDescending(x => x.score).First();
            Check("Search filter", "\"backpack\": a high bag score doesn't outrank much better text similarity", "#0 first, 20 kept", "#" + top3.e.Id + " first, " + n + " kept", top3.e.Id == "0" && n == 20);

            // lower-body colour: SigLIP (whole crop) says red because of a red top; the leg pixels are blue
            var hist = new float[Attributes.Regions * Attributes.Bins];
            int red = Array.IndexOf(Attributes.Colours, "red");
            hist[1 * Attributes.Bins + red] = 0.8f; hist[1 * Attributes.Bins + grey] = 0.2f;
            hist[2 * Attributes.Bins + blue] = 0.55f; hist[2 * Attributes.Bins + grey] = 0.45f;
            var zs = new double[Attributes.Bins]; zs[red] = 0.9; zs[blue] = 0.05; zs[grey] = 0.05;
            double share;
            string lowerColour = Attributes.Colours[SearchService.Combine(hist, 2, zs, out share)];
            Check("Clothing colour", "red top, blue jeans; SigLIP's lower vote says red", "lower blue", "lower " + lowerColour, lowerColour == "blue");
        }

        // ---- video sources: failover grace, hold-off, hardware decoding errors, the models folder
        static void RunSources()
        {
            bool shortGap = !Pipeline.SourceFailed(500, 100000, 0, 100000 + 12000);
            bool longGap = Pipeline.SourceFailed(500, 100000, 0, 100000 + 26000);
            bool never = Pipeline.SourceFailed(0, 0, 100000, 100000 + 26000);
            Check("Source failover", "12 s without frames / 26 s / never delivered after 26 s", "stay / switch / switch",
                (shortGap ? "stay" : "switch") + " / " + (longGap ? "switch" : "stay") + " / " + (never ? "switch" : "stay"), shortGap && longGap && never);
            Check("Source failover", "hold-off after 1, 2, 3 and 9 failures (minutes)", "3, 6, 12, 30",
                Pipeline.HoldOff(1) / 60000 + ", " + Pipeline.HoldOff(2) / 60000 + ", " + Pipeline.HoldOff(3) / 60000 + ", " + Pipeline.HoldOff(9) / 60000,
                Pipeline.HoldOff(1) == 180000 && Pipeline.HoldOff(2) == 360000 && Pipeline.HoldOff(3) == 720000 && Pipeline.HoldOff(9) == 1800000);
            // the stream analysed: Sub before Main whatever the list order (CamWall lists Main first; a Reolink hub refuses
            // extra main-stream readers), the NVR's sub relay first, a tier with only Main last, Main when nothing smaller
            {
                Func<string, string, string, string, int, int, Dictionary<string, object>> R = (cam, st, variant, url, w, h) =>
                    D("cameraId", cam, "stream", st, "variant", variant, "codec", "h264", "url", url, "width", (object)w, "height", (object)h);
                var cwList = new List<object> { R("garage", "Main", "source", "cw/garage/Main", 2880, 1616), R("garage", "Sub", "source", "cw/garage/Sub", 896, 512),
                                                R("bell", "Main", "source", "cw/bell/Main", 2560, 1920) };
                var nvrList = new List<object> { R("garage", "Main", "source", "nvr/garage/Main/source", 2880, 1616), R("garage", "Main", "av1", "nvr/garage/Main/av1", 1280, 720),
                                                 R("garage", "Sub", "av1", "nvr/garage/Sub/av1", 896, 512), R("garage", "Sub", "source", "nvr/garage/Sub/source", 896, 512) };
                var m1 = new Dictionary<string, Dictionary<string, object>>(); var mm1 = new Dictionary<string, Dictionary<string, object>>();
                AiServer.PickRelays(cwList, m1, mm1);
                var m2 = new Dictionary<string, Dictionary<string, object>>(); var mm2 = new Dictionary<string, Dictionary<string, object>>();
                AiServer.PickRelays(nvrList, m2, mm2);
                string got = AddonServer.Str(m1["garage"], "url") + ", " + AddonServer.Str(m1["bell"], "url") + ", " + AddonServer.Str(m2["garage"], "url") + ", main " + AddonServer.Str(mm2["garage"], "url");
                Check("Source choice", "CamWall relays Main, Sub / only Main / NVR: Main source+AV1, Sub AV1+source", "Sub, Main, Sub source, main Main source", got,
                    got == "cw/garage/Sub, cw/bell/Main, nvr/garage/Sub/source, main nvr/garage/Main/source");
                var cam = D("streams", new List<object> { D("key", "main", "role", "Main", "rtsp", "rtsp://c/main", "width", (object)2880, "height", (object)1616),
                                                          D("key", "sub", "role", "Sub", "rtsp", "rtsp://c/sub", "width", (object)896, "height", (object)512) });
                var camMain = D("streams", new List<object> { D("key", "main", "role", "Main", "rtsp", "rtsp://c/main", "width", (object)1920, "height", (object)1080) });
                bool mainA, mainB;
                var sa = AiServer.SubStream(cam, out mainA); var sb = AiServer.SubStream(camMain, out mainB);
                var order = AiServer.SubFirst(new List<SourceCandidate> { new SourceCandidate { Tier = "nvr", Main = true }, new SourceCandidate { Tier = "camwall", Main = false },
                                                                          new SourceCandidate { Tier = "camera", Main = mainA } });
                var only = AiServer.SubFirst(new List<SourceCandidate> { new SourceCandidate { Tier = "nvr", Main = true }, new SourceCandidate { Tier = "camera", Main = mainB } });
                string got2 = sa.Url + (mainA ? " (main)" : "") + ", " + sb.Url + (mainB ? " (main)" : "") + "; " + string.Join(" ", order.ConvertAll(x => x.Tier)) + "; " + string.Join(" ", only.ConvertAll(x => x.Tier));
                Check("Source choice", "camera Main+Sub / Main only; tiers NVR (Main only), CamWall Sub, camera Sub; NVR Main, camera Main",
                    "sub, main (main); camwall camera nvr; nvr camera", got2, got2 == "rtsp://c/sub, rtsp://c/main (main); camwall camera nvr; nvr camera");
            }
            int a = Ffmpeg.HwErrorLine("[h264 @ 0x1] No decoder surfaces left"), b = Ffmpeg.HwErrorLine("[h264 @ 0x1] error while decoding MB 3 4"),
                c = Ffmpeg.HwErrorLine("[rtsp @ 0x1] method DESCRIBE failed: 503 Service Unavailable");
            Check("Hardware decoding", "out of surfaces / damaged stream / relay 503", "2, 1, 0", a + ", " + b + ", " + c, a == 2 && b == 1 && c == 0);
            string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "camwall-selftest-src-" + Environment.ProcessId);
            try
            {
                string proj = System.IO.Path.Combine(root, "src", "CamWall.Ai"), bin = System.IO.Path.Combine(proj, "bin", "Release", "net10.0");
                Directory.CreateDirectory(bin); File.WriteAllText(System.IO.Path.Combine(proj, "CamWall.Ai.csproj"), "<Project />");
                string found = Models.SourceModels(bin), none = Models.SourceModels(System.IO.Path.GetTempPath());
                bool ok = found == System.IO.Path.Combine(proj, "models") && none == null;
                Check("Models folder", "run from bin/Release/net10.0 / from elsewhere", "src/CamWall.Ai/models / none", (found != null ? "found" : "none") + " / " + (none ?? "none"), ok);
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        static List<string> Select2<T>(this T[] a, Func<T, string> f) { var l = new List<string>(); foreach (var x in a) l.Add(f(x)); return l; }

        static List<string> Select2(this string[] a, Func<string, string> f) { var l = new List<string>(); foreach (var x in a) l.Add(f(x)); return l; }
    }
}
