// CamWall AI - event profiles and their rules. No training: rules work in scene-independent units (speed in body
// heights per second, counts per zone) from the first minute, plus a recent-activity comparison (last 45 s against
// the median of the previous 10 minutes) once there is enough history.
//
// Profiles in this milestone: Event space and Restroom area. Every alert has a sensitivity (off, low, normal, high),
// a severity and a 2-minute cool-down per alert and zone (EventBuilder in Events.cs). All triggers are behaviour,
// never appearance.
//
// Rules that need body pose (aggression, ring forming) read it through IPoseSource (PoseService in Pose.cs, RTMPose)
// and stay off while no pose model is available. "Fallen person" uses the pose's torso when there is one, else the box
// shape, counting only a fall (seen standing in full view, then lying, whole body in frame), so seated or cut-off
// people do not trigger it.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace CamWall.Ai
{
    // ---- pose input (PoseService in Pose.cs fills it with RTMPose)
    public class Pose
    {
        // COCO-17 keypoints in normalised picture coordinates, with a confidence (about 0..1; RTMPose's SimCC maximum).
        public float[] X = new float[17], Y = new float[17], C = new float[17];
        public const int Nose = 0, LShoulder = 5, RShoulder = 6, LWrist = 9, RWrist = 10, LHip = 11, RHip = 12, LAnkle = 15, RAnkle = 16;
        public bool Ok(int k, double min) { return C[k] >= min; }
    }

    public interface IPoseSource
    {
        bool Available { get; }
        // Latest pose of a track, with the time it was measured, or null.
        Pose Get(string cameraId, int trackId, out long utc);
    }

    public class AlertHit
    {
        public string Alert, Label, Severity, Icon, Zone = "";
        public double Score;
        public List<int> TrackIds = new List<int>();
        public bool LogOnly;   // Low alerts such as a single runner: stored and sent to the NVR, no live badge
    }

    public class AlertDef
    {
        public string Key, Label, Severity, Icon, Description;
        public bool NeedsPose, NotBuilt, LogOnly;
        // available: the alert can run here (built, and a pose model is loaded when it needs one)
        public Dictionary<string, object> ToDict(bool poseReady = false)
        {
            return new Dictionary<string, object> {
                { "key", Key }, { "label", Label }, { "severity", Severity }, { "icon", Icon }, { "description", Description },
                { "needsPose", NeedsPose }, { "notBuilt", NotBuilt }, { "logOnly", LogOnly }, { "available", !NotBuilt && (!NeedsPose || poseReady) } };
        }
    }

    public static class ProfileCatalog
    {
        public static readonly Dictionary<string, string> Names = new Dictionary<string, string> {
            { "event_space", "Event space" }, { "restroom_area", "Restroom area" } };

        static AlertDef A(string k, string l, string s, string icon, string d, bool pose = false, bool notBuilt = false, bool logOnly = false)
        { return new AlertDef { Key = k, Label = l, Severity = s, Icon = icon, Description = d, NeedsPose = pose, NotBuilt = notBuilt, LogOnly = logOnly }; }

        static readonly AlertDef Aggression = A("aggression", "Aggressive pose", "high", "alert", "Fast arm movements towards another person close by, repeated over 2 s or more (hitting, shoving, grappling)", pose: true);
        static readonly AlertDef Fallen = A("fallen_person", "Fallen person", "high", "fall", "A person lying down for 30 s or more");

        public static readonly Dictionary<string, List<AlertDef>> Alerts = new Dictionary<string, List<AlertDef>> {
            { "event_space", new List<AlertDef> {
                Aggression,
                A("ring_forming", "Ring forming", "high", "ring", "People converge on one point, stop in a ring around it and face it, within about 10 s", pose: true),
                A("scatter", "Scatter", "high", "scatter", "Many people accelerate away from one point at the same time"),
                Fallen,
                A("density_change", "Density change", "medium", "crowd", "Zone density in the last 45 s differs from the 10-minute median"),
                A("group_running", "Group running", "medium", "run", "3 or more people running, especially in one direction"),
                A("single_runner", "Single runner", "low", "run", "One person running (logged only)", logOnly: true) } },
            { "restroom_area", new List<AlertDef> {
                A("medical_emergency", "Possible medical emergency", "high", "medical", "Someone entered a unit and nobody has left it after 20 minutes"),
                Aggression,
                Fallen,
                A("behind_units", "Behind the units", "medium", "hidden", "A person in a zone marked out of sight"),
                A("lingering", "Lingering", "medium", "clock", "Near the units more than 10 minutes without entering"),
                A("tipping", "Tipping or damage", "medium", "warning", "A unit's outline suddenly changes or leans", notBuilt: true),
                A("following_in", "Following in", "low", "door", "A second person enters a unit right behind someone"),
                A("after_hours", "After hours", "medium", "moon", "Any activity outside the opening hours") } },
        };

        public static bool Known(string p) { return Alerts.ContainsKey(p ?? ""); }

        public static List<object> Describe(bool poseReady = false)
        {
            var l = new List<object>();
            foreach (var kv in Alerts)
            {
                var al = new List<object>();
                foreach (var a in kv.Value) al.Add(a.ToDict(poseReady));
                l.Add(new Dictionary<string, object> { { "key", kv.Key }, { "name", Names[kv.Key] }, { "alerts", al } });
            }
            return l;
        }

        // Alerts that read poses: the pose-only ones plus fallen person (torso angle).
        public static readonly HashSet<string> UsesPose = new HashSet<string> { "aggression", "ring_forming", "fallen_person" };
    }

    // Per-camera rule state. Evaluate() is called after every tracker update, on the camera's own thread.
    public class RuleEngine
    {
        public readonly string CameraId;
        public ProfileRow Profile;
        public IPoseSource Pose;
        public double Aspect = 16.0 / 9;
        public Func<DateTime, DateTime> ToLocal = t => t.ToLocalTime();

        // density history per zone id (0 = whole picture): one sample per second
        class Bucket { public long Sec; public double Sum; public int N; public bool Learn; }
        readonly Dictionary<long, List<Bucket>> density = new Dictionary<long, List<Bucket>>();
        // doors
        class DoorState { public int In, Out, Occupied; public long LastInUtc; public long LastInForFollowUtc; public bool FollowFlag; }
        readonly Dictionary<long, DoorState> doors = new Dictionary<long, DoorState>();
        readonly List<AlertHit> pendingFromRemoval = new List<AlertHit>();
        public Dictionary<string, object> Stats = new Dictionary<string, object>();

        public RuleEngine(string cameraId, ProfileRow p) { CameraId = cameraId; Profile = p; }

        public void SetProfile(ProfileRow p)
        {
            bool zonesChanged = Profile == null || Profile.Profile != p.Profile || ZoneKey(Profile) != ZoneKey(p);
            Profile = p;
            if (zonesChanged) { density.Clear(); doors.Clear(); }
        }

        static string ZoneKey(ProfileRow p) { var s = new System.Text.StringBuilder(); foreach (var z in p.Zones) s.Append(z.Id).Append(z.Kind).Append(z.Points.Count).Append(';'); return s.ToString(); }

        // Sensitivity factor for an alert: thresholds are multiplied by it (bigger = harder to trigger). null = off.
        double? F(string alert)
        {
            object v;
            string s = Profile.Sensitivity != null && Profile.Sensitivity.TryGetValue(alert, out v) && v != null ? Convert.ToString(v).ToLowerInvariant() : "normal";
            switch (s) { case "off": return null; case "low": return 1.3; case "high": return 0.75; default: return 1.0; }
        }

        double Setting(string k, double def)
        {
            object v;
            if (Profile.Settings != null && Profile.Settings.TryGetValue(k, out v) && v != null)
                try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { }
            return def;
        }
        string SettingS(string k) { object v; return Profile.Settings != null && Profile.Settings.TryGetValue(k, out v) && v != null ? Convert.ToString(v) : null; }

        bool Enabled(AlertDef d) { return !d.NotBuilt && (!d.NeedsPose || (Pose != null && Pose.Available)); }

        // Which poses a camera with this profile wants (PoseService.Offer): any = a pose-reading alert is on;
        // everyFrame = aggression is on (it measures wrist speed between frames), else one pose a second is enough.
        public static void PoseNeeds(ProfileRow p, out bool any, out bool everyFrame)
        {
            any = everyFrame = false;
            List<AlertDef> defs;
            if (p == null || !p.Enabled || !ProfileCatalog.Alerts.TryGetValue(p.Profile ?? "", out defs)) return;
            foreach (var d in defs)
            {
                if (!ProfileCatalog.UsesPose.Contains(d.Key) || d.NotBuilt) continue;
                object v;
                string s = p.Sensitivity != null && p.Sensitivity.TryGetValue(d.Key, out v) && v != null ? Convert.ToString(v).ToLowerInvariant() : "normal";
                if (s == "off") continue;
                any = true;
                if (d.Key == "aggression") everyFrame = true;
            }
        }

        // Two people close enough to touch: within 1.5 body widths side by side and standing at about the same depth.
        public static bool Close(Box a, Box b)
        {
            double bw = Math.Max(a.W, b.W);
            return Math.Abs(a.Center.X - b.Center.X) <= bw * 1.5 && Math.Abs(a.Foot.Y - b.Foot.Y) <= Math.Max(a.H, b.H) * 0.3;
        }

        public List<AlertHit> Evaluate(List<Track> active, long now, bool highOpen)
        {
            var hits = new List<AlertHit>();
            if (Profile == null || !Profile.Enabled) return hits;
            ZoneUpdate(active, now);
            List<AlertDef> defs;
            if (!ProfileCatalog.Alerts.TryGetValue(Profile.Profile, out defs)) return hits;
            var people = active.FindAll(t => t.Label == "person");
            foreach (var d in defs)
            {
                if (!Enabled(d)) continue;
                double? f = F(d.Key);
                if (f == null) continue;
                switch (d.Key)
                {
                    case "aggression": Aggression(people, now, f.Value, d, hits); break;
                    case "ring_forming": RingForming(people, now, f.Value, d, hits); break;
                    case "scatter": Scatter(people, now, f.Value, d, hits); break;
                    case "fallen_person": FallenPerson(people, now, f.Value, d, hits); break;
                    case "density_change": Density(people, now, f.Value, d, hits, highOpen); break;
                    case "group_running": Running(people, now, f.Value, d, hits, true); break;
                    case "single_runner": Running(people, now, f.Value, d, hits, false); break;
                    case "medical_emergency": Medical(now, f.Value, d, hits); break;
                    case "behind_units": Behind(people, now, f.Value, d, hits); break;
                    case "lingering": Lingering(people, now, f.Value, d, hits); break;
                    case "following_in": Following(now, d, hits); break;
                    case "after_hours": AfterHours(active, now, d, hits); break;
                }
            }
            lock (pendingFromRemoval) { hits.AddRange(pendingFromRemoval); pendingFromRemoval.Clear(); }
            Stats["people"] = people.Count;
            Stats["tracks"] = active.Count;
            return hits;
        }

        AlertHit Hit(AlertDef d, double score, string zone, IEnumerable<int> ids)
        {
            var h = new AlertHit { Alert = d.Key, Label = d.Label, Severity = d.Severity, Icon = d.Icon, Zone = zone ?? "", Score = Math.Round(Math.Min(1, Math.Max(0, score)), 3), LogOnly = d.LogOnly };
            if (ids != null) h.TrackIds.AddRange(ids);
            return h;
        }

        // ---- zones: entries, exits, line crossings, door bookkeeping
        void ZoneUpdate(List<Track> active, long now)
        {
            foreach (var t in active)
            {
                t.ZoneEvents.Clear();
                var foot = t.Box.Foot;
                PointF prev = t.History.Count >= 2 ? t.History[t.History.Count - 2].Foot : foot;
                foreach (var z in Profile.Zones)
                {
                    if (z.Kind == "line")
                    {
                        if (z.Points.Count >= 2 && t.History.Count >= 2 && Geo.Crosses(z.Points[0], z.Points[1], prev, foot, out int dir))
                        { t.ZoneEvents.Add(new ZoneEventRec { ZoneId = z.Id, Kind = dir > 0 ? "cross+" : "cross-" }); t.ZonesVisited.Add(z.Name ?? ("line " + z.Id)); }
                        continue;
                    }
                    bool inside = Geo.InPolygon(foot, z.Points);
                    bool was = t.ZoneSince.ContainsKey(z.Id);
                    if (inside && !was)
                    {
                        t.ZoneSince[z.Id] = now; t.ZonesVisited.Add(z.Name ?? (z.Kind + " " + z.Id));
                        t.ZoneEvents.Add(new ZoneEventRec { ZoneId = z.Id, Kind = "enter" });
                        if (z.Kind == "door" && t.History.Count <= 1) t.FirstDoorId = z.Id;   // appeared in a doorway: came out of the unit
                    }
                    else if (!inside && was)
                    {
                        t.ZoneSince.Remove(z.Id);
                        t.ZoneEvents.Add(new ZoneEventRec { ZoneId = z.Id, Kind = "exit" });
                        if (z.Kind == "door" && t.FirstDoorId == z.Id && t.Label == "person")
                        {
                            var ds = Door(z.Id); ds.Out++; ds.Occupied = Math.Max(0, ds.Occupied - 1);
                            if (ds.Occupied == 0) ds.LastInUtc = 0;
                            t.FirstDoorId = -2;   // counted
                        }
                    }
                }
            }
        }

        DoorState Door(long id) { DoorState d; if (!doors.TryGetValue(id, out d)) doors[id] = d = new DoorState(); return d; }

        // A person track ended. If it ended in a doorway, they went into the unit.
        public void TrackRemoved(Track t, long now)
        {
            arms.Remove(t.Id);
            if (Profile == null || t.Label != "person") return;
            foreach (var z in Profile.Zones)
            {
                if (z.Kind != "door") continue;
                if (!t.ZoneSince.ContainsKey(z.Id) || t.FirstDoorId == z.Id) continue;
                var ds = Door(z.Id);
                ds.In++; ds.Occupied++;
                if (ds.Occupied == 1) ds.LastInUtc = t.LastSeenUtc;
                ds.FollowFlag = ds.LastInForFollowUtc > 0 && t.LastSeenUtc - ds.LastInForFollowUtc < 4000;
                ds.LastInForFollowUtc = t.LastSeenUtc;
                break;
            }
        }

        public List<object> DoorCounts()
        {
            var l = new List<object>();
            if (Profile == null) return l;
            foreach (var z in Profile.Zones)
                if (z.Kind == "door")
                {
                    var d = Door(z.Id);
                    l.Add(new Dictionary<string, object> { { "zone", z.Name }, { "in", d.In }, { "out", d.Out }, { "occupied", d.Occupied },
                        { "occupiedSinceUtc", d.LastInUtc > 0 ? (object)d.LastInUtc : null } });
                }
            return l;
        }

        // ---- running (group and single)
        bool IsRunning(Track t, long now, double f)
        {
            if (t.Hits < 5 || t.Box.H < 0.04) { t.RunningSinceUtc = 0; return false; }
            if (t.SpeedBh >= 1.8 * f) { if (t.RunningSinceUtc == 0) t.RunningSinceUtc = now; }
            else if (t.SpeedBh < 1.4 * f) t.RunningSinceUtc = 0;
            return t.RunningSinceUtc > 0 && now - t.RunningSinceUtc >= 1000;
        }

        void Running(List<Track> people, long now, double f, AlertDef d, List<AlertHit> hits, bool group)
        {
            var runners = people.FindAll(t => IsRunning(t, now, f));
            int need = Math.Max(2, (int)Math.Round(3 * f));
            if (group && runners.Count >= need)
            {
                // alignment: length of the mean direction vector (1 = all the same way)
                double sx = 0, sy = 0; foreach (var r in runners) { sx += r.Dir.X; sy += r.Dir.Y; }
                double align = Math.Sqrt(sx * sx + sy * sy) / runners.Count;
                hits.Add(Hit(d, 0.5 + 0.1 * (runners.Count - need) + 0.3 * align, "", runners.ConvertAll(r => r.Id)));
            }
            else if (!group && runners.Count >= 1 && runners.Count < need)
                hits.Add(Hit(d, 0.4 + 0.1 * runners[0].SpeedBh / 3, "", runners.ConvertAll(r => r.Id)));
        }

        // ---- fallen person: lying down, almost still, for 30 s.
        // With a pose model: the torso is closer to horizontal than vertical. Without one, the box shape stands in, and
        // a box alone can't tell lying from sitting or from a person cut off by the frame (a desk shot ends at the
        // chest: wider than tall). So the fallback counts only a fall: the whole box in frame, clearly wider than tall,
        // and the same person seen standing in full view in the 15 s before.
        const double EdgeMargin = 0.02, UprightMaxAspect = 0.75, LyingMinAspect = 1.4;
        const long FallWindowMs = 15000;

        void FallenPerson(List<Track> people, long now, double f, AlertDef d, List<AlertHit> hits)
        {
            foreach (var t in people)
            {
                double aspectPx = t.Box.W / Math.Max(1e-6, t.Box.H) * Aspect;
                bool clipped = t.Box.X1 < EdgeMargin || t.Box.Y1 < EdgeMargin || t.Box.X2 > 1 - EdgeMargin || t.Box.Y2 > 1 - EdgeMargin;
                if (!clipped && aspectPx <= UprightMaxAspect) t.UprightSeenUtc = now;
                bool lying = false;
                long pu;
                var pose = Pose != null && Pose.Available ? Pose.Get(CameraId, t.Id, out pu) : null;
                // only a pose whose shoulders and hips are all clearly seen
                if (pose != null && !(pose.Ok(CamWall.Ai.Pose.LShoulder, PoseMinC) && pose.Ok(CamWall.Ai.Pose.RShoulder, PoseMinC) &&
                                      pose.Ok(CamWall.Ai.Pose.LHip, PoseMinC) && pose.Ok(CamWall.Ai.Pose.RHip, PoseMinC))) pose = null;
                if (pose != null)
                {
                    // torso closer to horizontal than vertical, long enough to tell (not a foreshortened torso seen from
                    // above), and the whole body in frame
                    double sx = (pose.X[CamWall.Ai.Pose.LShoulder] + pose.X[CamWall.Ai.Pose.RShoulder]) / 2, sy = (pose.Y[CamWall.Ai.Pose.LShoulder] + pose.Y[CamWall.Ai.Pose.RShoulder]) / 2;
                    double hx = (pose.X[CamWall.Ai.Pose.LHip] + pose.X[CamWall.Ai.Pose.RHip]) / 2, hy = (pose.Y[CamWall.Ai.Pose.LHip] + pose.Y[CamWall.Ai.Pose.RHip]) / 2;
                    double tx = (hx - sx) * Aspect, ty = hy - sy, len = Math.Sqrt(tx * tx + ty * ty);
                    double size = Math.Max(t.Box.H, t.Box.W * Aspect);
                    lying = !clipped && len >= 0.2 * size && Math.Abs(tx) > Math.Abs(ty) * 1.2;
                }
                else
                {
                    bool shape = !clipped && aspectPx >= LyingMinAspect && t.Box.H > 0.02;
                    // starting to lie down needs a recent upright sighting; once lying, the shape alone keeps it going
                    lying = t.LyingSinceUtc == 0 ? shape && t.UprightSeenUtc > 0 && now - t.UprightSeenUtc <= FallWindowMs : shape;
                }
                if (lying && t.SpeedBh < 0.6) { if (t.LyingSinceUtc == 0) t.LyingSinceUtc = now; }
                else t.LyingSinceUtc = 0;
                if (t.LyingSinceUtc > 0 && now - t.LyingSinceUtc >= 30000 * f)
                    hits.Add(Hit(d, pose != null ? 0.8 : 0.6, "", new[] { t.Id }));
            }
        }

        // ---- scatter: many people speed up at once, moving away from a common point
        void Scatter(List<Track> people, long now, double f, AlertDef d, List<AlertHit> hits)
        {
            var cand = people.FindAll(t => t.Hits >= 5);
            int need = Math.Max(3, (int)Math.Round(4 * f));
            if (cand.Count < need) return;
            var acc = new List<Track>(); var before = new List<PointF>();
            foreach (var t in cand)
            {
                double vNow = t.SpeedBh, vThen = SpeedBetween(t, now - 3500, now - 1500, out PointF p0);
                if (vThen < 0) continue;
                if (vNow >= 1.5 * f && vThen < 0.9) { acc.Add(t); before.Add(p0); }
            }
            if (acc.Count < need || acc.Count < cand.Count * 0.4) return;
            double cx = 0, cy = 0; foreach (var p in before) { cx += p.X; cy += p.Y; } cx /= before.Count; cy /= before.Count;
            int away = 0;
            for (int i = 0; i < acc.Count; i++)
            {
                double ox = before[i].X - cx, oy = before[i].Y - cy, len = Math.Sqrt(ox * ox + oy * oy);
                if (len < 1e-4) continue;
                if ((ox * acc[i].Dir.X + oy * acc[i].Dir.Y) / len > 0.3) away++;
            }
            if (away >= acc.Count * 0.7) hits.Add(Hit(d, 0.5 + 0.5 * away / Math.Max(1.0, cand.Count), "", acc.ConvertAll(t => t.Id)));
        }

        // Average speed of a track between two times (body heights/s), and where it was at the start; -1 when unknown.
        double SpeedBetween(Track t, long from, long to, out PointF start)
        {
            start = t.Box.Foot;
            Track.Sample? a = null, b = null;
            foreach (var s in t.History) { if (s.T >= from && a == null) a = s; if (s.T <= to) b = s; }
            if (a == null || b == null || b.Value.T - a.Value.T < 500) return -1;
            start = a.Value.Foot;
            double dx = b.Value.Foot.X - a.Value.Foot.X, dy = b.Value.Foot.Y - a.Value.Foot.Y;
            double bh = Math.Max(1e-3, (a.Value.H + b.Value.H) / 2);
            return Math.Sqrt(dx * dx * Aspect * Aspect + dy * dy) / bh / ((b.Value.T - a.Value.T) / 1000.0);
        }

        // ---- density change against the recent median
        void Density(List<Track> people, long now, double f, AlertDef d, List<AlertHit> hits, bool highOpen)
        {
            var areas = Profile.Zones.FindAll(z => z.Kind == "zone");
            if (areas.Count == 0) areas.Add(new ZoneRow { Id = 0, Name = "whole picture", Kind = "zone" });
            long sec = now / 1000;
            foreach (var z in areas)
            {
                int n = 0;
                foreach (var t in people) if (z.Id == 0 || Geo.InPolygon(t.Box.Foot, z.Points)) n++;
                List<Bucket> l;
                if (!density.TryGetValue(z.Id, out l)) density[z.Id] = l = new List<Bucket>();
                var last = l.Count > 0 ? l[l.Count - 1] : null;
                if (last == null || last.Sec != sec) { last = new Bucket { Sec = sec, Learn = !highOpen }; l.Add(last); }
                last.Sum += n; last.N++;
                while (l.Count > 0 && sec - l[0].Sec > 20 * 60) l.RemoveAt(0);

                // recent: last 45 s; baseline: median of 10-second means over the 10 minutes before the last minute
                double rs = 0; int rn = 0;
                var tens = new Dictionary<long, (double s, int n)>();
                long oldest = long.MaxValue;
                foreach (var b in l)
                {
                    double v = b.Sum / Math.Max(1, b.N);
                    if (sec - b.Sec < 45) { rs += v; rn++; }
                    if (b.Learn && sec - b.Sec >= 60 && sec - b.Sec < 11 * 60)
                    {
                        oldest = Math.Min(oldest, b.Sec);
                        long k = b.Sec / 10;
                        tens.TryGetValue(k, out var acc); tens[k] = (acc.s + v, acc.n + 1);
                    }
                }
                var means = new List<double>(); foreach (var kv in tens.Values) means.Add(kv.s / kv.n);
                if (rn < 20 || means.Count < 30 || sec - oldest < 8 * 60) { Stats["densityLearning"] = true; continue; }   // not enough history yet
                Stats["densityLearning"] = false;
                double recent = rs / rn, baseline = Geo.Median(means);
                double diff = Math.Abs(recent - baseline), need = Math.Max(3 * f, 0.6 * f * Math.Max(1, baseline));
                Stats["density:" + (z.Name ?? z.Id.ToString())] = Math.Round(recent, 1) + " vs " + Math.Round(baseline, 1);
                if (diff >= need)
                {
                    var h = Hit(d, 0.4 + 0.3 * Math.Min(1, diff / (2 * need)), z.Id == 0 ? "" : z.Name, null);
                    h.Label = d.Label + (recent > baseline ? " (up: " : " (down: ") + Math.Round(recent, 1) + " vs " + Math.Round(baseline, 1) + " usual)";
                    hits.Add(h);
                }
            }
        }

        // ---- restroom rules
        void Medical(long now, double f, AlertDef d, List<AlertHit> hits)
        {
            double minutes = Setting("emergencyMinutes", 20) * f;
            foreach (var z in Profile.Zones)
            {
                if (z.Kind != "door") continue;
                var ds = Door(z.Id);
                if (ds.Occupied > 0 && ds.LastInUtc > 0 && now - ds.LastInUtc >= minutes * 60000)
                {
                    var h = Hit(d, 0.7, z.Name, null);
                    h.Label = d.Label + ": " + (z.Name ?? "unit") + " occupied " + (int)((now - ds.LastInUtc) / 60000) + " min";
                    hits.Add(h);
                }
            }
        }

        void Behind(List<Track> people, long now, double f, AlertDef d, List<AlertHit> hits)
        {
            foreach (var z in Profile.Zones)
            {
                if (z.Kind != "outofsight") continue;
                var ids = new List<int>();
                foreach (var t in people) { long since; if (t.ZoneSince.TryGetValue(z.Id, out since) && now - since >= 2000 * f) ids.Add(t.Id); }
                if (ids.Count > 0) hits.Add(Hit(d, 0.6, z.Name, ids));
            }
        }

        void Lingering(List<Track> people, long now, double f, AlertDef d, List<AlertHit> hits)
        {
            var near = Profile.Zones.FindAll(z => z.Kind == "zone");
            double limit = Setting("lingerMinutes", 10) * 60000 * f;
            foreach (var t in people)
            {
                if (t.FirstDoorId != -1) continue;   // came out of, or went through, a door
                if (near.Count > 0 && !near.Exists(z => t.ZoneSince.ContainsKey(z.Id))) continue;
                if (now - t.StartUtc >= limit) hits.Add(Hit(d, 0.5, near.Count > 0 ? near.Find(z => t.ZoneSince.ContainsKey(z.Id)).Name : "", new[] { t.Id }));
            }
        }

        void Following(long now, AlertDef d, List<AlertHit> hits)
        {
            foreach (var z in Profile.Zones)
            {
                if (z.Kind != "door") continue;
                var ds = Door(z.Id);
                if (ds.FollowFlag) { ds.FollowFlag = false; hits.Add(Hit(d, 0.4, z.Name, null)); }
            }
        }

        void AfterHours(List<Track> active, long now, AlertDef d, List<AlertHit> hits)
        {
            string open = SettingS("openTime"), close = SettingS("closeTime");
            if (string.IsNullOrEmpty(open) || string.IsNullOrEmpty(close)) return;
            TimeSpan o, c;
            if (!TimeSpan.TryParse(open, CultureInfo.InvariantCulture, out o) || !TimeSpan.TryParse(close, CultureInfo.InvariantCulture, out c)) return;
            var tod = ToLocal(DateTimeOffset.FromUnixTimeMilliseconds(now).UtcDateTime).TimeOfDay;
            bool inside = o <= c ? (tod >= o && tod < c) : (tod >= o || tod < c);
            if (inside) return;
            var ids = new List<int>();
            foreach (var t in active) if ((t.Label == "person" || t.Label == "car" || t.Label == "truck") && now - t.StartUtc >= 3000) ids.Add(t.Id);
            if (ids.Count > 0) hits.Add(Hit(d, 0.6, "", ids));
        }

        // ---- pose rules (enabled only when a pose model provides IPoseSource)
        // Keypoints count only with a confidence of PoseMinC or more (RTMPose's SimCC maximum: clearly seen joints score
        // about 0.6-1, guessed ones under 0.3). Distances are in body heights (the track's box height), x scaled by
        // the picture's aspect so both axes use the same unit.
        const float PoseMinC = 0.45f;

        // Arm movement per track, from consecutive poses: wrist positions relative to the shoulders (so walking and
        // the camera's view of the body do not count), and the fast moves seen in the last few seconds.
        class ArmState
        {
            public long PoseUtc;
            public double[] Rel = new double[4];      // left wrist x, y, right wrist x, y relative to the shoulder midpoint (body heights)
            public bool[] Seen = new bool[2];
            public readonly List<(long t, double vx, double vy, double speed, double wx, double wy)> Moves = new List<(long, double, double, double, double, double)>();
        }
        readonly Dictionary<int, ArmState> arms = new Dictionary<int, ArmState>();
        readonly Dictionary<string, long> aggressionSince = new Dictionary<string, long>();

        // Take each person's newest pose (if it is new) and record wrist moves faster than 1 body height per second.
        void UpdateArms(List<Track> people, long now)
        {
            foreach (var t in people)
            {
                long pu; var p = Pose.Get(CameraId, t.Id, out pu);
                ArmState st;
                if (!arms.TryGetValue(t.Id, out st)) arms[t.Id] = st = new ArmState();
                st.Moves.RemoveAll(m => now - m.t > 5000);
                if (p == null || pu <= st.PoseUtc) continue;
                if (!p.Ok(CamWall.Ai.Pose.LShoulder, PoseMinC) || !p.Ok(CamWall.Ai.Pose.RShoulder, PoseMinC)) { st.PoseUtc = pu; st.Seen[0] = st.Seen[1] = false; continue; }
                double bh = Math.Max(1e-3, t.Box.H);
                double smx = (p.X[CamWall.Ai.Pose.LShoulder] + p.X[CamWall.Ai.Pose.RShoulder]) / 2 * Aspect, smy = (p.Y[CamWall.Ai.Pose.LShoulder] + p.Y[CamWall.Ai.Pose.RShoulder]) / 2;
                double dt = (pu - st.PoseUtc) / 1000.0;
                bool consecutive = st.PoseUtc > 0 && dt > 0 && dt <= 0.6;
                int[] wrists = { CamWall.Ai.Pose.LWrist, CamWall.Ai.Pose.RWrist };
                for (int s = 0; s < 2; s++)
                {
                    int k = wrists[s];
                    bool ok = p.Ok(k, PoseMinC);
                    double rx = (p.X[k] * Aspect - smx) / bh, ry = (p.Y[k] - smy) / bh;
                    if (ok && consecutive && st.Seen[s])
                    {
                        double vx = (rx - st.Rel[2 * s]) / dt, vy = (ry - st.Rel[2 * s + 1]) / dt, v = Math.Sqrt(vx * vx + vy * vy);
                        // over 1.5 body heights between two poses is a keypoint jumping, not an arm
                        if (v >= 1.0 && v * dt <= 1.5) st.Moves.Add((pu, vx, vy, v, p.X[k] * Aspect, p.Y[k]));
                    }
                    st.Seen[s] = ok;
                    if (ok) { st.Rel[2 * s] = rx; st.Rel[2 * s + 1] = ry; }
                }
                st.PoseUtc = pu;
            }
        }

        // Aggression: two people close enough to touch, and fast arm moves (3 body heights a second or more, the wrist
        // half a body height further in a fifth of a second) by either of them towards the other, at least 3 such
        // moves spread over 2 s or more within the last 4 s. A wave, a handshake or pointing makes one or two quick
        // moves; keypoint jitter on a small person stays well under the speed.
        void Aggression(List<Track> people, long now, double f, AlertDef d, List<AlertHit> hits)
        {
            UpdateArms(people, now);
            double need = 3.0 * f;
            var live = new HashSet<string>();
            for (int i = 0; i < people.Count; i++)
                for (int j = i + 1; j < people.Count; j++)
                {
                    var a = people[i]; var b = people[j];
                    if (a.Hits < 5 || b.Hits < 5 || !Close(a.Box, b.Box)) continue;
                    var times = new List<long>(); double peak = 0;
                    foreach (var (me, other) in new[] { (a, b), (b, a) })
                    {
                        ArmState st;
                        if (!arms.TryGetValue(me.Id, out st)) continue;
                        double ox = other.Box.Center.X * Aspect, oy = other.Box.Center.Y;
                        foreach (var m in st.Moves)
                        {
                            if (now - m.t > 4000 || m.speed < need) continue;
                            // towards the other person: the move points at their body centre (within about 60 degrees)
                            double tx = ox - m.wx, ty = oy - m.wy, tl = Math.Sqrt(tx * tx + ty * ty);
                            if (tl > 1e-6 && (m.vx * tx + m.vy * ty) / (m.speed * tl) < 0.5) continue;
                            times.Add(m.t); peak = Math.Max(peak, m.speed);
                        }
                    }
                    string key = Math.Min(a.Id, b.Id) + ":" + Math.Max(a.Id, b.Id);
                    if (times.Count >= 3 && times.Max() - times.Min() >= 2000)
                    {
                        live.Add(key);
                        if (!aggressionSince.ContainsKey(key)) aggressionSince[key] = now;
                        hits.Add(Hit(d, 0.6 + 0.05 * Math.Min(4, times.Count - 3) + 0.05 * Math.Min(2, peak - need), "", new[] { a.Id, b.Id }));
                    }
                }
            foreach (var k in aggressionSince.Keys.Where(k => !live.Contains(k)).ToList()) aggressionSince.Remove(k);
            Stats["poseTracks"] = arms.Count;
        }

        // Which way a person faces, from the pose, on the ground as the picture shows it (x right, y towards the
        // camera); null when the shoulders are not clearly seen or the cues disagree. Facing the camera, a person's
        // left shoulder is on the right of the picture; in profile the nose is to one side of the shoulders.
        PointF? Facing(Pose p, Track t)
        {
            if (p == null || !p.Ok(CamWall.Ai.Pose.LShoulder, PoseMinC) || !p.Ok(CamWall.Ai.Pose.RShoulder, PoseMinC)) return null;
            double bh = Math.Max(1e-3, t.Box.H);
            double across = (p.X[CamWall.Ai.Pose.LShoulder] - p.X[CamWall.Ai.Pose.RShoulder]) * Aspect / bh;   // + facing the camera
            double front = Math.Max(-1, Math.Min(1, across / 0.2));
            double side = 0;
            if (p.Ok(CamWall.Ai.Pose.Nose, PoseMinC))
            {
                double smx = (p.X[CamWall.Ai.Pose.LShoulder] + p.X[CamWall.Ai.Pose.RShoulder]) / 2;
                side = Math.Max(-1, Math.Min(1, (p.X[CamWall.Ai.Pose.Nose] - smx) * Aspect / bh / 0.08));
            }
            else if (front > 0.3) return null;   // the shoulders say "facing the camera" but the face is not seen
            double len = Math.Sqrt(side * side + front * front);
            if (len < 0.5) return null;
            return new PointF(side / len, front / len);
        }

        // Ring forming: at least 5 people (sensitivity-scaled, never under 4) who each came half a body height or more
        // closer to a common point in the last 10 s, now stand around it at about the same distance (0.6-4 body heights:
        // a ring, not a queue or a crowd crossing), have nearly stopped, and most of those whose facing can be read
        // face the point. It must hold for 3 s.
        long ringSince;
        void RingForming(List<Track> people, long now, double f, AlertDef d, List<AlertHit> hits)
        {
            int need = Math.Max(4, (int)Math.Round(5 * f));
            var cand = people.FindAll(t => t.Hits >= 5);
            if (cand.Count < need) { ringSince = 0; return; }
            double cx = 0, cy = 0; foreach (var t in cand) { cx += t.Box.Foot.X; cy += t.Box.Foot.Y; } cx /= cand.Count; cy /= cand.Count;
            var members = new List<Track>();
            foreach (var t in cand)
            {
                double r = Math.Sqrt(Math.Pow((t.Box.Foot.X - cx) * Aspect, 2) + Math.Pow(t.Box.Foot.Y - cy, 2));
                PointF p0; double v = SpeedBetween(t, now - 10000, now, out p0);
                double r0 = Math.Sqrt(Math.Pow((p0.X - cx) * Aspect, 2) + Math.Pow(p0.Y - cy, 2));
                if (v >= 0 && r0 - r > t.Box.H * 0.5) members.Add(t);
            }
            bool ok = false; var ids = new List<int>();
            if (members.Count >= need)
            {
                // the ring's own centre and shape
                double mx = 0, my = 0, mh = 0; foreach (var t in members) { mx += t.Box.Foot.X; my += t.Box.Foot.Y; mh += t.Box.H; }
                mx /= members.Count; my /= members.Count; mh /= members.Count;
                var dists = new List<double>(); var speeds = new List<double>();
                int known = 0, facing = 0;
                foreach (var t in members)
                {
                    double dx = (mx - t.Box.Foot.X) * Aspect, dy = my - t.Box.Foot.Y, r = Math.Sqrt(dx * dx + dy * dy);
                    dists.Add(r); speeds.Add(t.SpeedBh);
                    long pu; var fc = Facing(Pose.Get(CameraId, t.Id, out pu), t);
                    if (fc != null && r > 1e-6) { known++; if ((fc.Value.X * dx + fc.Value.Y * dy) / r > 0.3) { facing++; ids.Add(t.Id); } }
                }
                double med = Geo.Median(dists), spread = 0; foreach (var r in dists) spread += Math.Abs(r - med); spread /= dists.Count;
                ok = spread < med * 0.35 && med >= 0.6 * mh && med <= 4.0 * mh && Geo.Median(speeds) < 0.5 &&
                     known >= Math.Max(3, (int)Math.Ceiling(need * 0.6)) && facing >= known * 0.7;
                Stats["ring"] = members.Count + " converging, " + facing + "/" + known + " facing";
            }
            if (!ok) { ringSince = 0; return; }
            if (ringSince == 0) ringSince = now;
            if (now - ringSince >= 3000) hits.Add(Hit(d, 0.6 + 0.05 * Math.Max(0, Math.Min(4, ids.Count - need)), "", ids));
        }
    }

    // No pose model installed: every pose rule stays off.
    public class NoPose : IPoseSource
    {
        public bool Available { get { return false; } }
        public Pose Get(string cameraId, int trackId, out long utc) { utc = 0; return null; }
    }
}
