// CamWall AI - the rules of the Parade route, Race course and finish, Shelter entrance, Staging and parking and
// Perimeter at night profiles, plus "Tipping or damage" (Restroom area). The rest of the engine is in Profiles.cs.
//
// Zone kinds these rules read (drawn in the zone editor, stored like every zone):
//   route       the parade route or the race course (crowd surge, crowd crossing, wrong way, fallen runner)
//   restricted  an area vehicles must not enter (vehicle in a restricted zone)
//   unit        the outline of a portable toilet or other unit (tipping or damage; door zones stand in when none)
//   zone        an ordinary area; where one is drawn, lingering and "person or vehicle" only count people inside one
// Settings (profile settings_json): nightFrom/nightTo (shelter, default 22:00-06:00), lingerMinutes (10),
// openTime/closeTime (staging), activeFrom/activeTo (perimeter; empty = always), fallenSeconds (race, 10),
// courseDirection (race: auto | left | right | up | down, the way runners move in the picture).
//
// All of them are behaviour: where people and vehicles are, how they move and for how long. Never appearance.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace CamWall.Ai
{
    public partial class RuleEngine
    {
        // The analysed picture (BGR24) of this Evaluate call, for rules that look at the scene itself (tipping);
        // null when the caller has none (idle ticks, tests without pictures).
        public byte[] Frame; public int FrameW, FrameH;

        // per-track memory of the route rules: when the person was last seen outside every route zone, since when
        readonly Dictionary<int, long> outsideSince = new Dictionary<int, long>(), outsideLast = new Dictionary<int, long>();
        readonly List<(long t, int id)> routeEntries = new List<(long, int)>();
        readonly Dictionary<int, long> wrongSince = new Dictionary<int, long>();
        double flowX, flowY; int flowN;   // the runners' usual direction (unit vectors averaged), race course

        class UnitState { public double[] Hist, Grid; public int N; public long ChangedSince; }
        readonly Dictionary<long, UnitState> units = new Dictionary<long, UnitState>();
        public static readonly HashSet<string> VehicleLabels = new HashSet<string> { "car", "truck", "motorcycle", "bus" };

        // Upright sightings of person tracks (last one per track, 15 s). A fall changes the box so much in a second that
        // the tracker often starts a new track for the person on the ground; that track inherits the upright sighting
        // of a person who was standing within about a body height of it moments before (FallenPerson in Profiles.cs).
        readonly Dictionary<int, (PointF Foot, double H, long Utc)> uprightSeen = new Dictionary<int, (PointF, double, long)>();

        void NoteUpright(Track t, long now) { uprightSeen[t.Id] = (t.Box.Foot, t.Box.H, now); }

        long UprightNear(Track t, long now)
        {
            long best = 0; List<int> old = null;
            foreach (var kv in uprightSeen)
            {
                if (now - kv.Value.Utc > FallWindowMs) { (old ?? (old = new List<int>())).Add(kv.Key); continue; }
                if (kv.Key == t.Id) continue;
                double dx = (kv.Value.Foot.X - t.Box.Center.X) * Aspect, dy = kv.Value.Foot.Y - t.Box.Y2;
                if (Math.Sqrt(dx * dx + dy * dy) <= kv.Value.H && kv.Value.Utc > best) best = kv.Value.Utc;
            }
            if (old != null) foreach (var k in old) uprightSeen.Remove(k);
            return best;
        }

        void ResetExtra() { uprightSeen.Clear(); outsideSince.Clear(); outsideLast.Clear(); routeEntries.Clear(); wrongSince.Clear(); units.Clear(); flowX = flowY = 0; flowN = 0; }

        // No detection ran: the scene is empty (no track is alive) while the camera still delivers pictures. The time-based
        // rules still run (a unit occupied for 20 minutes) and the recent-activity comparison records zero people, so a
        // quiet scene learns its baseline too. Called by the pipeline about once a second.
        // frame: the newest picture (masked), so a unit can be watched for tipping with nobody around.
        public List<AlertHit> Idle(long now, bool highOpen, byte[] frame = null, int w = 0, int h = 0)
        {
            Frame = frame; FrameW = w; FrameH = h;
            try { return Evaluate(new List<Track>(), now, highOpen); }
            finally { Frame = null; }
        }

        void EvaluateExtra(AlertDef d, List<Track> active, List<Track> people, long now, double f, List<AlertHit> hits)
        {
            switch (d.Key)
            {
                case "crowd_surge": RouteEntries(people, now); CrowdSurge(now, f, d, hits); break;
                case "crowd_crossing": RouteEntries(people, now); CrowdCrossing(people, now, f, d, hits); break;
                case "wrong_way": WrongWay(people, now, f, d, hits); break;
                case "fallen_runner":
                    {
                        var route = Profile.Zones.FindAll(z => z.Kind == "route");
                        FallenPerson(people, now, f, d, hits, Setting("fallenSeconds", 10), route.Count > 0 ? route : null);
                        break;
                    }
                case "lingering_night": LingeringNight(people, now, f, d, hits); break;
                case "people_after_hours": PeopleAfterHours(people, now, d, hits); break;
                case "vehicle_restricted": VehicleRestricted(active, now, f, d, hits); break;
                case "any_presence": AnyPresence(active, now, f, d, hits); break;
                case "tipping": Tipping(active, now, f, d, hits); break;
            }
        }

        // ---- route bookkeeping: who stepped onto the route (or course) from the side
        // A person counts as coming from the side when they were seen outside every route zone for 1.5 s or more before
        // stepping in. People who appear on the route (marchers, runners coming along it) never count.
        long lastEntriesUtc = -1;
        void RouteEntries(List<Track> people, long now)
        {
            if (lastEntriesUtc == now) return;   // crowd surge and crowd crossing share it
            lastEntriesUtc = now;
            var route = Profile.Zones.FindAll(z => z.Kind == "route");
            routeEntries.RemoveAll(e => now - e.t > 15000);
            if (route.Count == 0) { Stats["route"] = "no Route zone drawn"; return; }
            var seen = new HashSet<int>();
            foreach (var t in people)
            {
                seen.Add(t.Id);
                if (t.Hits < 3) continue;
                bool inside = route.Exists(z => Geo.InPolygon(t.Box.Foot, z.Points));
                if (!inside)
                {
                    if (!outsideSince.ContainsKey(t.Id)) outsideSince[t.Id] = now;
                    outsideLast[t.Id] = now;
                    continue;
                }
                long s, l;
                if (outsideSince.TryGetValue(t.Id, out s) && outsideLast.TryGetValue(t.Id, out l))
                {
                    if (l - s >= 1500) routeEntries.Add((now, t.Id));
                    outsideSince.Remove(t.Id); outsideLast.Remove(t.Id);
                }
            }
            foreach (var id in new List<int>(outsideSince.Keys)) if (!seen.Contains(id)) { outsideSince.Remove(id); outsideLast.Remove(id); }
        }

        string RouteName() { var z = Profile.Zones.Find(x => x.Kind == "route"); return z == null ? "" : (z.Name ?? "route"); }

        // Crowd surge onto route: 4 people or more (sensitivity-scaled, never under 3) step onto the route from the sides
        // within 5 s.
        void CrowdSurge(long now, double f, AlertDef d, List<AlertHit> hits)
        {
            int need = Math.Max(3, (int)Math.Round(4 * f));
            var ids = new HashSet<int>();
            foreach (var e in routeEntries) if (now - e.t <= 5000) ids.Add(e.id);
            if (ids.Count >= need) hits.Add(Hit(d, 0.6 + 0.05 * Math.Min(6, ids.Count - need), RouteName(), ids));
        }

        // Crowd crossing course: 3 people or more (never under 2) step onto the course from the sides within 10 s,
        // moving across it rather than along the runners' direction when that is known.
        void CrowdCrossing(List<Track> people, long now, double f, AlertDef d, List<AlertHit> hits)
        {
            int need = Math.Max(2, (int)Math.Round(3 * f));
            PointF flow; bool known = Flow(out flow);
            var ids = new HashSet<int>();
            foreach (var e in routeEntries)
            {
                if (now - e.t > 10000) continue;
                var t = people.Find(x => x.Id == e.id);
                if (t != null && known && t.SpeedBh > 0.3 && Math.Abs(t.Dir.X * flow.X + t.Dir.Y * flow.Y) > 0.8) continue;   // moving with the race
                ids.Add(e.id);
            }
            if (ids.Count >= need) hits.Add(Hit(d, 0.5 + 0.05 * Math.Min(6, ids.Count - need), RouteName(), ids));
        }

        // The runners' direction: the "courseDirection" setting, else learned from people moving at 1.2 body heights a
        // second or more on the course (known once 30 samples agree well enough).
        bool Flow(out PointF flow)
        {
            string set = (SettingS("courseDirection") ?? "auto").ToLowerInvariant();
            switch (set)
            {
                case "left": flow = new PointF(-1, 0); return true;
                case "right": flow = new PointF(1, 0); return true;
                case "up": flow = new PointF(0, -1); return true;
                case "down": flow = new PointF(0, 1); return true;
            }
            double len = Math.Sqrt(flowX * flowX + flowY * flowY);
            flow = len > 1e-6 ? new PointF(flowX / len, flowY / len) : new PointF(0, 0);
            return flowN >= 30 && len >= 0.5;
        }

        void LearnFlow(Track t, bool known, PointF flow)
        {
            // once known, a mover clearly against it does not teach it (a wrong-way runner must not turn the course)
            if (known && t.Dir.X * flow.X + t.Dir.Y * flow.Y < -0.2) return;
            double a = flowN < 30 ? 1.0 / (flowN + 1) : 0.02;
            flowX += (t.Dir.X - flowX) * a; flowY += (t.Dir.Y - flowY) * a;
            flowN++;
        }

        // Wrong-way runner: on the course (or anywhere when no Route zone is drawn), moving at 1 body height a second or
        // more against the runners' direction for 2 s.
        void WrongWay(List<Track> people, long now, double f, AlertDef d, List<AlertHit> hits)
        {
            var route = Profile.Zones.FindAll(z => z.Kind == "route");
            PointF flow; bool known = Flow(out flow);
            var ids = new List<int>(); var live = new HashSet<int>();
            foreach (var t in people)
            {
                if (t.Hits < 5) continue;
                if (route.Count > 0 && !route.Exists(z => Geo.InPolygon(t.Box.Foot, z.Points))) continue;
                if (t.SpeedBh >= 1.2) LearnFlow(t, known, flow);
                if (!known || t.SpeedBh < 1.0 * f) continue;
                if (t.Dir.X * flow.X + t.Dir.Y * flow.Y > -0.6) continue;
                live.Add(t.Id);
                long s; if (!wrongSince.TryGetValue(t.Id, out s)) wrongSince[t.Id] = s = now;
                if (now - s >= 2000) ids.Add(t.Id);
            }
            foreach (var k in new List<int>(wrongSince.Keys)) if (!live.Contains(k)) wrongSince.Remove(k);
            Stats["courseFlow"] = known ? Math.Round(flow.X, 2) + "," + Math.Round(flow.Y, 2) : "learning";
            if (ids.Count > 0) hits.Add(Hit(d, 0.6, route.Count > 0 ? RouteName() : "", ids));
        }

        // Is the local time of now inside [from, to)? null when either is unset or unreadable (the window wraps midnight).
        bool? InWindow(string fromKey, string toKey, long now, string defFrom = null, string defTo = null)
        {
            string a = SettingS(fromKey), b = SettingS(toKey);
            if (string.IsNullOrEmpty(a)) a = defFrom;
            if (string.IsNullOrEmpty(b)) b = defTo;
            TimeSpan o, c;
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) ||
                !TimeSpan.TryParse(a, CultureInfo.InvariantCulture, out o) || !TimeSpan.TryParse(b, CultureInfo.InvariantCulture, out c)) return null;
            var tod = ToLocal(DateTimeOffset.FromUnixTimeMilliseconds(now).UtcDateTime).TimeOfDay;
            return o <= c ? (tod >= o && tod < c) : (tod >= o || tod < c);
        }

        // Lingering at night (shelter entrance): a person in view (inside a drawn zone when there is one) for more than
        // lingerMinutes during the night hours.
        void LingeringNight(List<Track> people, long now, double f, AlertDef d, List<AlertHit> hits)
        {
            if (InWindow("nightFrom", "nightTo", now, "22:00", "06:00") != true) return;
            var near = Profile.Zones.FindAll(z => z.Kind == "zone");
            double limit = Setting("lingerMinutes", 10) * 60000 * f;
            foreach (var t in people)
            {
                long since = t.StartUtc; string zone = "";
                if (near.Count > 0)
                {
                    var z = near.Find(x => t.ZoneSince.ContainsKey(x.Id));
                    if (z == null) continue;
                    since = t.ZoneSince[z.Id]; zone = z.Name ?? "";
                }
                if (now - since >= limit) hits.Add(Hit(d, 0.5, zone, new[] { t.Id }));
            }
        }

        // People after hours (staging and parking): a person in view 3 s or more outside openTime-closeTime.
        void PeopleAfterHours(List<Track> people, long now, AlertDef d, List<AlertHit> hits)
        {
            if (InWindow("openTime", "closeTime", now) != false) return;
            var ids = new List<int>();
            foreach (var t in people) if (now - t.StartUtc >= 3000 && t.Hits >= 5) ids.Add(t.Id);
            if (ids.Count > 0) hits.Add(Hit(d, 0.6, "", ids));
        }

        // Vehicle in a restricted zone: a car, truck, bus or motorcycle with its ground point inside a restricted zone
        // for 2 s or more.
        void VehicleRestricted(List<Track> active, long now, double f, AlertDef d, List<AlertHit> hits)
        {
            foreach (var z in Profile.Zones)
            {
                if (z.Kind != "restricted") continue;
                var ids = new List<int>();
                foreach (var t in active)
                {
                    long s;
                    if (VehicleLabels.Contains(t.Label) && t.ZoneSince.TryGetValue(z.Id, out s) && now - s >= 2000 * f) ids.Add(t.Id);
                }
                if (ids.Count > 0) hits.Add(Hit(d, 0.7, z.Name ?? "restricted", ids));
            }
        }

        // Person or vehicle (perimeter at night): inside the watch hours (activeFrom-activeTo; always when unset), any
        // person seen 2 s or more, or any vehicle that moved (a parked one is part of the scene), inside a drawn zone
        // when there is one.
        void AnyPresence(List<Track> active, long now, double f, AlertDef d, List<AlertHit> hits)
        {
            if (InWindow("activeFrom", "activeTo", now) == false) return;
            var areas = Profile.Zones.FindAll(z => z.Kind == "zone");
            var ids = new List<int>(); string zone = "";
            foreach (var t in active)
            {
                bool person = t.Label == "person", vehicle = VehicleLabels.Contains(t.Label);
                if (!person && !vehicle) continue;
                if (t.Hits < 5 || now - t.StartUtc < 2000 * f) continue;
                if (vehicle)
                {
                    double moved = Math.Sqrt(Math.Pow((t.Box.Foot.X - t.FirstFoot.X) * Aspect, 2) + Math.Pow(t.Box.Foot.Y - t.FirstFoot.Y, 2));
                    if (moved < 0.5 * Math.Max(0.01, t.Box.H)) continue;
                }
                if (areas.Count > 0)
                {
                    var z = areas.Find(x => Geo.InPolygon(t.Box.Foot, x.Points));
                    if (z == null) continue;
                    zone = z.Name ?? "";
                }
                ids.Add(t.Id);
            }
            if (ids.Count > 0) hits.Add(Hit(d, 0.7, areas.Count > 0 ? zone : "", ids));
        }

        // ---- tipping or damage: the outline of a unit suddenly changes or leans.
        // Each unit (a "unit" zone, else each door zone) gets a signature of its part of the picture: the direction of
        // its edges (8-bin histogram of gradient orientation, weighted by strength) and its brightness pattern (8 x 8 grid,
        // mean and contrast removed, so lighting changes don't count). The usual signature is learned slowly while nobody
        // stands in front of the unit. A difference of 0.25 or more (sensitivity-scaled) held for 3 s raises the alert;
        // after 60 s the new look becomes the usual one.
        void Tipping(List<Track> active, long now, double f, AlertDef d, List<AlertHit> hits)
        {
            if (Frame == null || FrameW < 16 || FrameH < 16) return;
            var list = Profile.Zones.FindAll(z => z.Kind == "unit");
            if (list.Count == 0) list = Profile.Zones.FindAll(z => z.Kind == "door");
            foreach (var z in list)
            {
                if (z.Points.Count < 3) continue;
                double x1 = 1, y1 = 1, x2 = 0, y2 = 0;
                foreach (var p in z.Points) { x1 = Math.Min(x1, p.X); y1 = Math.Min(y1, p.Y); x2 = Math.Max(x2, p.X); y2 = Math.Max(y2, p.Y); }
                if (x2 - x1 < 0.01 || y2 - y1 < 0.01) continue;
                var ub = new Box(x1, y1, x2, y2);
                UnitState st; if (!units.TryGetValue(z.Id, out st)) units[z.Id] = st = new UnitState();
                // somebody (or a vehicle) in front of the unit: neither learn nor judge
                bool occluded = active.Exists(t => t.Box.X2 > ub.X1 && t.Box.X1 < ub.X2 && t.Box.Y2 > ub.Y1 && t.Box.Y1 < ub.Y2);
                if (occluded) { st.ChangedSince = 0; continue; }
                double[] hist, grid;
                UnitSignature(Frame, FrameW, FrameH, ub, out hist, out grid);
                if (st.N < 10)
                {
                    if (st.Hist == null) { st.Hist = hist; st.Grid = grid; }
                    else for (int i = 0; i < hist.Length; i++) { st.Hist[i] += (hist[i] - st.Hist[i]) / (st.N + 1); }
                    if (st.N > 0) for (int i = 0; i < grid.Length; i++) st.Grid[i] += (grid[i] - st.Grid[i]) / (st.N + 1);
                    st.N++;
                    continue;
                }
                double dist = UnitDistance(st.Hist, st.Grid, hist, grid);
                Stats["unit:" + (z.Name ?? z.Id.ToString())] = Math.Round(dist, 2);
                if (dist >= 0.25 * f)
                {
                    if (st.ChangedSince == 0) st.ChangedSince = now;
                    if (now - st.ChangedSince >= 60000) { st.Hist = hist; st.Grid = grid; st.ChangedSince = 0; continue; }   // the new look is the usual one now
                    if (now - st.ChangedSince >= 3000) hits.Add(Hit(d, Math.Min(1, 0.4 + dist), z.Name ?? "unit", null));
                }
                else
                {
                    st.ChangedSince = 0;
                    for (int i = 0; i < hist.Length; i++) st.Hist[i] += (hist[i] - st.Hist[i]) * 0.05;
                    for (int i = 0; i < grid.Length; i++) st.Grid[i] += (grid[i] - st.Grid[i]) * 0.05;
                    st.N++;
                }
            }
        }

        public static double UnitDistance(double[] h0, double[] g0, double[] h1, double[] g1)
        {
            double l1 = 0; for (int i = 0; i < h0.Length; i++) l1 += Math.Abs(h0[i] - h1[i]);
            double corr = 0; for (int i = 0; i < g0.Length; i++) corr += g0[i] * g1[i];
            corr /= g0.Length;
            return 0.5 * l1 / 2 + 0.5 * (1 - Math.Max(-1, Math.Min(1, corr)));
        }

        // The unit's box resampled to 32 x 48 grey, then the edge-direction histogram and the normalised 8 x 8 grid.
        public static void UnitSignature(byte[] bgr, int w, int h, Box b, out double[] hist, out double[] grid)
        {
            const int SW = 32, SH = 48;
            var g = new double[SW * SH];
            for (int y = 0; y < SH; y++)
            {
                int py = Math.Min(h - 1, Math.Max(0, (int)((b.Y1 + (y + 0.5) / SH * b.H) * h)));
                for (int x = 0; x < SW; x++)
                {
                    int px = Math.Min(w - 1, Math.Max(0, (int)((b.X1 + (x + 0.5) / SW * b.W) * w)));
                    int i = (py * w + px) * 3;
                    g[y * SW + x] = (bgr[i] * 29 + bgr[i + 1] * 150 + bgr[i + 2] * 77) / 256.0;
                }
            }
            hist = new double[8];
            double total = 0;
            for (int y = 1; y < SH - 1; y++)
                for (int x = 1; x < SW - 1; x++)
                {
                    double gx = g[y * SW + x + 1] - g[y * SW + x - 1], gy = g[(y + 1) * SW + x] - g[(y - 1) * SW + x];
                    double m = Math.Sqrt(gx * gx + gy * gy);
                    if (m < 4) continue;
                    double a = Math.Atan2(gy, gx); if (a < 0) a += Math.PI;   // unsigned orientation 0..pi
                    int bin = Math.Min(7, (int)(a / Math.PI * 8));
                    hist[bin] += m; total += m;
                }
            if (total > 0) for (int i = 0; i < 8; i++) hist[i] /= total;
            grid = new double[64];
            for (int gy = 0; gy < 8; gy++)
                for (int gx = 0; gx < 8; gx++)
                {
                    double s = 0; int n = 0;
                    for (int y = gy * SH / 8; y < (gy + 1) * SH / 8; y++) for (int x = gx * SW / 8; x < (gx + 1) * SW / 8; x++) { s += g[y * SW + x]; n++; }
                    grid[gy * 8 + gx] = s / Math.Max(1, n);
                }
            double mean = 0; foreach (var v in grid) mean += v; mean /= 64;
            double var = 0; foreach (var v in grid) var += (v - mean) * (v - mean); double sd = Math.Sqrt(var / 64);
            for (int i = 0; i < 64; i++) grid[i] = sd < 2 ? 0 : (grid[i] - mean) / sd;
        }
    }
}
