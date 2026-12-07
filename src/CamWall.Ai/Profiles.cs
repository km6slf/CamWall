// CamWall AI - event profiles and their rules. No training: rules work in scene-independent units (speed in body
// heights per second, counts per zone) from the first minute, plus a recent-activity comparison (last 45 s against
// the median of the previous 10 minutes) once there is enough history.
//
// Profiles in this milestone: Event space and Restroom area. Every alert has a sensitivity (off, low, normal, high),
// a severity and a 2-minute cool-down per alert and zone (EventBuilder in Events.cs). All triggers are behaviour,
// never appearance.
//
// Rules that need body pose (aggression, ring forming) are written against IPoseSource and stay disabled until a pose
// model (RTMPose) is installed; until then "fallen person" is approximated from the box shape, counting only a fall
// (seen standing in full view, then lying, whole body in frame), so seated or cut-off people do not trigger it.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace CamWall.Ai
{
    // ---- pose input (extension point for RTMPose in a later milestone)
    public class Pose
    {
        // COCO-17 keypoints in normalised picture coordinates, with confidence 0..1.
        public float[] X = new float[17], Y = new float[17], C = new float[17];
        public const int Nose = 0, LShoulder = 5, RShoulder = 6, LWrist = 9, RWrist = 10, LHip = 11, RHip = 12, LAnkle = 15, RAnkle = 16;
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
        public Dictionary<string, object> ToDict()
        {
            return new Dictionary<string, object> {
                { "key", Key }, { "label", Label }, { "severity", Severity }, { "icon", Icon }, { "description", Description },
                { "needsPose", NeedsPose }, { "notBuilt", NotBuilt }, { "logOnly", LogOnly } };
        }
    }

    public static class ProfileCatalog
    {
        public static readonly Dictionary<string, string> Names = new Dictionary<string, string> {
            { "event_space", "Event space" }, { "restroom_area", "Restroom area" } };

        static AlertDef A(string k, string l, string s, string icon, string d, bool pose = false, bool notBuilt = false, bool logOnly = false)
        { return new AlertDef { Key = k, Label = l, Severity = s, Icon = icon, Description = d, NeedsPose = pose, NotBuilt = notBuilt, LogOnly = logOnly }; }

        static readonly AlertDef Aggression = A("aggression", "Aggressive pose", "high", "alert", "Fast arm movement towards another person, shoving or grappling for 2 s or more", pose: true);
        static readonly AlertDef Fallen = A("fallen_person", "Fallen person", "high", "fall", "A person lying down for 30 s or more");

        public static readonly Dictionary<string, List<AlertDef>> Alerts = new Dictionary<string, List<AlertDef>> {
            { "event_space", new List<AlertDef> {
                Aggression,
                A("ring_forming", "Ring forming", "high", "ring", "People converge and form a ring around one point within about 30 s", pose: true),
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

        public static List<object> Describe()
        {
            var l = new List<object>();
            foreach (var kv in Alerts)
            {
                var al = new List<object>();
                foreach (var a in kv.Value) al.Add(a.ToDict());
                l.Add(new Dictionary<string, object> { { "key", kv.Key }, { "name", Names[kv.Key] }, { "alerts", al } });
            }
            return l;
        }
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
                if (pose != null)
                {
                    // torso closer to horizontal than vertical
                    double sx = (pose.X[CamWall.Ai.Pose.LShoulder] + pose.X[CamWall.Ai.Pose.RShoulder]) / 2, sy = (pose.Y[CamWall.Ai.Pose.LShoulder] + pose.Y[CamWall.Ai.Pose.RShoulder]) / 2;
                    double hx = (pose.X[CamWall.Ai.Pose.LHip] + pose.X[CamWall.Ai.Pose.RHip]) / 2, hy = (pose.Y[CamWall.Ai.Pose.LHip] + pose.Y[CamWall.Ai.Pose.RHip]) / 2;
                    lying = Math.Abs((hx - sx) * Aspect) > Math.Abs(hy - sy) * 1.2;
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
        void Aggression(List<Track> people, long now, double f, AlertDef d, List<AlertHit> hits)
        {
            // two people within about one body width, at least one with fast wrist movement, for 2 s or more
            for (int i = 0; i < people.Count; i++)
                for (int j = i + 1; j < people.Count; j++)
                {
                    var a = people[i]; var b = people[j];
                    double bw = Math.Max(a.Box.W, b.Box.W);
                    if (Math.Abs(a.Box.Center.X - b.Box.Center.X) > bw * 1.5 || Math.Abs(a.Box.Foot.Y - b.Box.Foot.Y) > Math.Max(a.Box.H, b.Box.H) * 0.3) continue;
                    double wa = WristSpeed(a, now), wb = WristSpeed(b, now);
                    string key = "agg:" + Math.Min(a.Id, b.Id) + ":" + Math.Max(a.Id, b.Id);
                    if (Math.Max(wa, wb) >= 3.0 * f)
                    {
                        long since = AggressionSince.TryGetValue(key, out var s) ? s : (AggressionSince[key] = now);
                        if (now - since >= 2000) hits.Add(Hit(d, 0.6 + 0.1 * Math.Min(3, Math.Max(wa, wb) - 3), "", new[] { a.Id, b.Id }));
                    }
                    else AggressionSince.Remove(key);
                }
        }
        readonly Dictionary<string, long> AggressionSince = new Dictionary<string, long>();
        readonly Dictionary<int, (long t, float lx, float ly, float rx, float ry)> lastWrists = new Dictionary<int, (long, float, float, float, float)>();

        double WristSpeed(Track t, long now)
        {
            long pu; var p = Pose.Get(CameraId, t.Id, out pu);
            if (p == null) return 0;
            double v = 0;
            if (lastWrists.TryGetValue(t.Id, out var w) && pu > w.t)
            {
                double dt = (pu - w.t) / 1000.0, bh = Math.Max(1e-3, t.Box.H);
                double l = Math.Sqrt(Math.Pow((p.X[CamWall.Ai.Pose.LWrist] - w.lx) * Aspect, 2) + Math.Pow(p.Y[CamWall.Ai.Pose.LWrist] - w.ly, 2));
                double r = Math.Sqrt(Math.Pow((p.X[CamWall.Ai.Pose.RWrist] - w.rx) * Aspect, 2) + Math.Pow(p.Y[CamWall.Ai.Pose.RWrist] - w.ry, 2));
                v = Math.Max(l, r) / bh / dt;
            }
            lastWrists[t.Id] = (pu, p.X[CamWall.Ai.Pose.LWrist], p.Y[CamWall.Ai.Pose.LWrist], p.X[CamWall.Ai.Pose.RWrist], p.Y[CamWall.Ai.Pose.RWrist]);
            return v;
        }

        void RingForming(List<Track> people, long now, double f, AlertDef d, List<AlertHit> hits)
        {
            // 5+ people whose feet sit on a rough circle around a point, most of them facing (moving) inwards over the last 30 s
            int need = Math.Max(4, (int)Math.Round(5 * f));
            if (people.Count < need) return;
            double cx = 0, cy = 0; foreach (var t in people) { cx += t.Box.Foot.X; cy += t.Box.Foot.Y; } cx /= people.Count; cy /= people.Count;
            var dists = new List<double>(); int inward = 0; var ids = new List<int>();
            foreach (var t in people)
            {
                double dx = (t.Box.Foot.X - cx) * Aspect, dy = t.Box.Foot.Y - cy, r = Math.Sqrt(dx * dx + dy * dy);
                dists.Add(r);
                PointF p0; double v = SpeedBetween(t, now - 30000, now, out p0);
                double r0 = Math.Sqrt(Math.Pow((p0.X - cx) * Aspect, 2) + Math.Pow(p0.Y - cy, 2));
                if (v >= 0 && r0 - r > t.Box.H * 0.5) { inward++; ids.Add(t.Id); }
            }
            double med = Geo.Median(dists), spread = 0; foreach (var r in dists) spread += Math.Abs(r - med); spread /= dists.Count;
            if (inward >= need && spread < med * 0.35) hits.Add(Hit(d, 0.6, "", ids));
        }
    }

    // No pose model installed: every pose rule stays off.
    public class NoPose : IPoseSource
    {
        public bool Available { get { return false; } }
        public Pose Get(string cameraId, int trackId, out long utc) { utc = 0; return null; }
    }
}
