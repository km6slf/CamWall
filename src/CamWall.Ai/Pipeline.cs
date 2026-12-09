// CamWall AI - one camera's analysis: source -> decode -> motion gate -> detector queue -> tracker -> rules -> events.
//
// Each camera is analysed once, from the best source available, re-picked automatically:
//   1. "nvr"      the NVR's relay of the camera (variant "source" preferred), while the NVR records it and has
//                 answered within the last 30 s
//   2. "camwall"  CamWall's relay of the camera (same shape, variant "source" preferred)
//   3. "camera"   the camera's own sub-stream (last resort: it crosses the radio link again)
// Each tier offers its smallest stream (Sub before Main, whatever order the relay list has), and a tier that only has
// the main stream goes after every tier with a smaller one (AiServer.Candidates), so a camera that refuses extra main
// stream readers (Reolink hubs: "Exceed the number of main streams") is read from its sub stream.
// When the source in use delivers no frame for 25 s (10 s if it never delivered one; the decoder retries meanwhile, so
// a relay that restarts in a few seconds doesn't move the camera), the next one is used. A source that failed isn't
// taken back for 3 minutes, doubling with each failure up to 30 minutes (reset once a source has run 10 minutes).
// Every 60 s a better source that is back is taken, at a quiet moment (no open event). A source that disappears from
// the candidates is kept for up to 30 s while it still delivers frames. A switch keeps the tracker and is treated as
// a short gap.
using System;
using System.Collections.Generic;
using System.IO;

namespace CamWall.Ai
{
    public class SourceCandidate
    {
        public string Tier;          // nvr | camwall | camera | dev
        public SourceSpec Spec;
        public bool Main;            // the camera's main stream: used only when no tier has a smaller one
    }

    public class Pipeline
    {
        public readonly string Id;
        public string Name;
        readonly AiServer host;
        readonly object stateLock = new object();
        public ProfileRow Profile;
        public double ProfileFps { get { return Profile == null ? 5 : Math.Max(0.2, Math.Min(15, Profile.Fps)); } }

        FrameSource src;
        public string Tier = "", SourceNote = "";
        int tierIndex = -1;
        readonly Dictionary<string, long> tierFailedUtc = new Dictionary<string, long>();
        readonly Dictionary<string, int> tierFailures = new Dictionary<string, int>();
        long lastBetterCheck, lastSwitchUtc, betterWaitingSince, goneSince;
        internal const long SilenceMs = 25000, NeverMs = 10000, HoldOffMs = 3 * 60000, HoldOffMaxMs = 30 * 60000, HealthyMs = 10 * 60000;
        public int Switches;

        readonly MotionGate gate = new MotionGate();
        readonly ByteTracker tracker = new ByteTracker();
        readonly RuleEngine rules;
        readonly EventBuilder builder;
        readonly Dictionary<int, long> trackStart = new Dictionary<int, long>();

        // stats for the Hardware page
        public long Dropped, Analysed, LastSubmitUtc;
        public double DetectMs, TargetFps;
        List<Detection> lastDets = new List<Detection>();
        List<Track> lastTracks = new List<Track>();
        long lastDetUtc;
        byte[] latest; int lw, lh; long latestUtc;
        readonly Queue<long> analysedTimes = new Queue<long>();

        public Pipeline(string id, string name, ProfileRow profile, AiServer host)
        {
            Id = id; Name = name; Profile = profile; this.host = host;
            rules = new RuleEngine(id, profile) { Pose = host.Pose };
            builder = new EventBuilder(id);
            tracker.OnRemoved = TrackDone;
            RuleEngine.PoseNeeds(profile, out poseAny, out poseEveryFrame);
            masks = new PrivacyMask.Spans(PrivacyMask.Polygons(profile));
        }

        // privacy masks (Masks.cs): blacked out of every picture first thing; a second set for the face watch's stream
        volatile PrivacyMask.Spans masks, otherMasks;
        public void ApplyMasksOther(byte[] bgr, int w, int h)
        {
            var m = otherMasks;
            if (m == null) { var p = Profile; otherMasks = m = new PrivacyMask.Spans(PrivacyMask.Polygons(p)); }
            m.Apply(bgr, w, h);
        }

        bool poseAny, poseEveryFrame;   // the profile has a rule reading poses; aggression (needs every analysed frame)

        public bool HighOpen { get { lock (stateLock) return builder.HighOpen; } }
        public bool Quiet(long now) { return now - gate.LastMotionUtc > 10000 && lastTracks.Count == 0; }

        public void SetProfile(ProfileRow p)
        {
            lock (stateLock) { Profile = p; rules.SetProfile(p); RuleEngine.PoseNeeds(p, out poseAny, out poseEveryFrame); }
            var nm = new PrivacyMask.Spans(PrivacyMask.Polygons(p));
            if (masks == null || !masks.SameAs(nm)) { latest = null; if (host.Media != null) host.Media.Forget(Id); }   // nothing from before the change is kept
            masks = nm; otherMasks = null;
            if (src != null && Math.Abs(src.Fps - ProfileFps) > 0.01) Restart("frame rate changed");
        }

        // ---- source supervision, called once a second
        public void Tick(long now)
        {
            List<SourceCandidate> cands = host.Candidates(Id);
            if (Profile != null && !Profile.Enabled) { if (src != null) StopSource("analysis off"); Tier = ""; SourceNote = "analysis off"; return; }
            if (cands.Count == 0) { if (src != null) StopSource("no source"); SourceNote = "no usable source"; return; }

            int cur = src == null ? -1 : cands.FindIndex(c => c.Tier == Tier);
            if (src != null && cur < 0)
            {
                // gone from the list (the NVR missed a status check, say): keep it while it still delivers, up to 30 s
                if (goneSince == 0) goneSince = now;
                if (now - src.LastFrameUtc < 5000 && now - goneSince < 30000) return;
                goneSince = 0;
                Switch(cands, now, "source " + Tier + " went away"); return;
            }
            goneSince = 0;
            if (src == null) { Switch(cands, now, null); return; }

            // the source in use stopped delivering frames
            if (SourceFailed(src.Frames, src.LastFrameUtc, src.StartedUtc, now))
            {
                MarkFailed(Tier, now);
                Switch(cands, now, "no frames from " + Tier + " for " + ((now - Math.Max(src.LastFrameUtc, src.StartedUtc)) / 1000) + " s" + (src.LastError.Length > 0 ? " (" + src.LastError + ")" : ""));
                return;
            }
            // healthy for a while: its earlier failures are forgiven
            if (now - lastSwitchUtc > HealthyMs && tierFailures.ContainsKey(Tier)) tierFailures.Remove(Tier);
            // the relay address changed (NVR or CamWall restarted on another port, say)
            if (cands[cur].Spec.Place != src.Spec.Place) { Switch(cands, now, "source address changed", cur); return; }
            // a better source is back: take it at a quiet moment
            if (cur > 0 && now - lastBetterCheck > 60000)
            {
                lastBetterCheck = now;
                bool busy; lock (stateLock) busy = builder.ImportantOpen;
                if (busy && betterWaitingSince == 0) betterWaitingSince = now;
                if (!busy || now - betterWaitingSince > 10 * 60000)   // a quiet moment, or 10 minutes at the latest
                    for (int i = 0; i < cur; i++)
                        if (!RecentlyFailed(cands[i].Tier, now)) { betterWaitingSince = 0; Switch(cands, now, cands[i].Tier + " is available again", i); return; }
            }
            // close events that stopped getting hits while the motion gate is shut; with nothing tracked and pictures
            // still coming, the rules get an idle tick (time-based alerts, zero people for the recent-activity comparison)
            List<(AiEvent, bool)> evs;
            lock (stateLock)
            {
                var idle = new List<AlertHit>();
                if (now - lastDetUtc > 1500 && !tracker.AnyAlive && now - src.LastFrameUtc < 2000) idle = rules.Idle(now, builder.HighOpen, latest, lw, lh);
                evs = builder.Process(idle, now, Profile.Profile, Tier, TrackKey);
            }
            foreach (var (e, isNew) in evs) host.Events.Publish(e, isNew);
        }

        bool RecentlyFailed(string tier, long now)
        {
            long t; int n;
            if (!tierFailedUtc.TryGetValue(tier, out t)) return false;
            tierFailures.TryGetValue(tier, out n);
            return now - t < HoldOff(n);
        }

        void MarkFailed(string tier, long now)
        {
            int n; tierFailures.TryGetValue(tier, out n);
            tierFailures[tier] = n + 1; tierFailedUtc[tier] = now;
        }

        // the source in use has failed: no frame for SilenceMs after it worked, or none within 15 s + NeverMs of starting
        internal static bool SourceFailed(long frames, long lastFrameUtc, long startedUtc, long now)
        {
            if (frames == 0) return now - startedUtc > 15000 + NeverMs;
            return now - lastFrameUtc > SilenceMs;
        }

        // how long a source that failed n times in a row is left alone: 3 min, 6, 12, ... up to 30 min
        internal static long HoldOff(int n) { return Math.Min(HoldOffMaxMs, HoldOffMs << Math.Max(0, Math.Min(4, n - 1))); }

        void Switch(List<SourceCandidate> cands, long now, string why, int forced = -1)
        {
            int pick = forced;
            if (pick < 0)
            {
                for (int i = 0; i < cands.Count; i++) if (!RecentlyFailed(cands[i].Tier, now) && cands[i].Tier != (src != null ? Tier : null)) { pick = i; break; }
                if (pick < 0) pick = cands.FindIndex(c => !RecentlyFailed(c.Tier, now));
                if (pick < 0) { tierFailedUtc.Clear(); pick = 0; }   // everything failed recently: start over from the best
            }
            var c = cands[pick];
            string old = Tier, oldOrigin = src != null ? src.Spec.Origin : "";
            if (src != null) src.Stop();
            lock (stateLock) tracker.Gap(now);
            src = NewSource(c.Spec);
            Tier = c.Tier; tierIndex = pick; SourceNote = c.Spec.Origin;
            lastSwitchUtc = now; lastBetterCheck = now;
            // the same tier again (its address changed, or every source failed): say so rather than "camwall instead of camwall"
            if (why != null && old == c.Tier) { Switches++; host.Log("camera " + Name + ": reconnecting to " + c.Tier + " (" + c.Spec.Origin + (oldOrigin != "" && oldOrigin != c.Spec.Origin ? ", was " + oldOrigin : "") + ") - " + why); }
            else if (why != null) { Switches++; host.Log("camera " + Name + ": analysing from " + c.Tier + " (" + c.Spec.Origin + ")" + (old.Length > 0 ? " instead of " + old + (oldOrigin != "" ? " (" + oldOrigin + ")" : "") : "") + " - " + why); }
            else host.Log("camera " + Name + ": analysing from " + c.Tier + " (" + c.Spec.Origin + ")");
            src.Start();
        }

        void Restart(string why)
        {
            if (src == null) return;
            var spec = src.Spec;
            src.Stop();
            src = NewSource(spec);
            host.Log("camera " + Name + ": decoder restarted - " + why);
            src.Start();
        }

        FrameSource NewSource(SourceSpec spec)
        {
            string tier = Tier;
            return new FrameSource(Id, spec, host.Backend.InputWidth, host.Backend.InputHeight, ProfileFps) {
                Log = host.Log, OnFrame = OnFrame, OnForbidden = host.RelaysStale,
                Refresh = () => { var c = host.Candidates(Id).Find(x => x.Tier == Tier); return c == null ? null : c.Spec; } };
        }

        void StopSource(string why) { if (src != null) { src.Stop(); src = null; host.Log("camera " + Name + ": stopped - " + why); } }

        public void Stop()
        {
            if (src != null) src.Stop();
            src = null;
            lock (stateLock) tracker.Flush();
            if (host.Poses != null) host.Poses.CameraGone(Id);
            if (host.Search != null) host.Search.CameraGone(Id);
        }

        // ---- frames (decoder thread)
        void OnFrame(byte[] bgr, int w, int h, long utc)
        {
            var m = masks; if (m != null) m.Apply(bgr, w, h);
            latest = bgr; lw = w; lh = h; latestUtc = utc;
            if (host.Media != null) host.Media.OnFrame(Id, bgr, w, h, utc);
            if (Profile != null && !Profile.Enabled) return;
            bool alive; lock (stateLock) alive = tracker.AnyAlive;
            if (!gate.Check(bgr, w, h, utc, alive)) return;
            if (!host.Scheduler.Allow(this, utc)) return;
            host.Queue.Submit(new InferenceQueue.Job { Cam = this, Frame = bgr, W = w, H = h, CaptureUtc = utc });
        }

        // ---- detections (detector thread)
        // frame: the analysed picture (BGR24), for the pose model (Pose.cs), which runs on its own thread
        public void OnDetections(List<Detection> dets, long utc, int w, int h, byte[] frame = null)
        {
            List<(AiEvent, bool)> evs;
            Dictionary<string, object> live = null;
            lock (stateLock)
            {
                if (utc < lastDetUtc) return;   // an older frame finished after a newer one
                lastDetUtc = utc;
                tracker.Aspect = rules.Aspect = (double)w / Math.Max(1, h);
                var tracks = tracker.Update(dets, utc);
                foreach (var t in tracks) if (!trackStart.ContainsKey(t.Id)) trackStart[t.Id] = t.StartUtc;
                if (poseAny && host.Poses != null && host.Poses.Available) host.Poses.Offer(Id, frame, w, h, utc, tracks, poseEveryFrame, rules.Aspect);
                rules.Frame = frame; rules.FrameW = w; rules.FrameH = h;
                if (host.Search != null && Profile != null) host.Search.Offer(Id, frame, w, h, utc, tracks, Profile.Zones, TrackKey);   // search crops (Search.cs)
                var hits = rules.Evaluate(tracks, utc, builder.HighOpen);
                rules.Frame = null;
                evs = builder.Process(hits, utc, Profile.Profile, Tier, TrackKey);
                if (host.Media != null) host.Media.OnAnalysed(Id, frame, w, h, utc, tracks, hits);
                lastDets = dets; lastTracks = tracks;
                if (host.Bus.Wanted(Id)) live = LiveMessage(tracks, hits, utc, w, h);
                host.Boxes.Add(Id, utc, tracks, hits, ProfileFps);   // copies the boxes; written to ai.db later (BoxHistory.cs)
                Analysed++;
                analysedTimes.Enqueue(utc);
                while (analysedTimes.Count > 0 && utc - analysedTimes.Peek() > 10000) analysedTimes.Dequeue();
            }
            foreach (var (e, isNew) in evs) host.Events.Publish(e, isNew);
            if (live != null) host.Bus.Publish(Id, live);
        }

        // One frame for CamWall's overlay (see LiveFeed.cs). Boxes are x, y, w, h normalised.
        Dictionary<string, object> LiveMessage(List<Track> tracks, List<AlertHit> hits, long utc, int w, int h)
        {
            var tl = new List<object>();
            foreach (var t in tracks)
            {
                string zone = null;
                if (Profile != null) foreach (var z in Profile.Zones) if (t.ZoneSince.ContainsKey(z.Id)) { zone = z.Name; break; }
                var td = new Dictionary<string, object> {
                    { "id", t.Id }, { "label", t.Label }, { "score", Math.Round(t.Score, 2) },
                    { "box", new List<object> { Math.Round(t.Box.X1, 4), Math.Round(t.Box.Y1, 4), Math.Round(t.Box.W, 4), Math.Round(t.Box.H, 4) } },
                    { "zone", zone }, { "speedBhs", Math.Round(t.SpeedBh, 2) } };
                var kp = t.Label == "person" ? Keypoints(t, utc) : null;
                if (kp != null) td["keypoints"] = kp;
                tl.Add(td);
            }
            var al = new List<object>();
            foreach (var a in hits)
                al.Add(new Dictionary<string, object> { { "alert", a.Alert }, { "severity", a.Severity }, { "trackIds", a.TrackIds }, { "zone", a.Zone } });
            return new Dictionary<string, object> { { "cameraId", Id }, { "utcMs", utc }, { "w", w }, { "h", h }, { "tracks", tl }, { "alerts", al } };
        }

        // The track's latest pose (at most 1.5 s old) as a flat list x, y, score for the 17 COCO keypoints, normalised to
        // the picture. Poses are measured a frame or so behind the boxes, so the keypoints are moved and scaled from the
        // box they were measured in to the track's box now.
        List<object> Keypoints(Track t, long utc)
        {
            if (host.Poses == null || !host.Poses.Available) return null;
            long pu; Box pb;
            var p = host.Poses.Get(Id, t.Id, out pu, out pb);
            if (p == null || utc - pu > 1500 || pb.W <= 0 || pb.H <= 0) return null;
            double sx = t.Box.W / pb.W, sy = t.Box.H / pb.H;
            var l = new List<object>(3 * RtmPose.K);
            for (int k = 0; k < RtmPose.K; k++)
            {
                l.Add(Math.Round(t.Box.X1 + (p.X[k] - pb.X1) * sx, 4));
                l.Add(Math.Round(t.Box.Y1 + (p.Y[k] - pb.Y1) * sy, 4));
                l.Add(Math.Round(p.C[k], 2));
            }
            return l;
        }

        // Postures of the people in view now, for the narrator (Narrator.cs): counts only. null when this camera gets no
        // poses (no pose rule on, or no pose model).
        public Dictionary<string, object> Postures()
        {
            if (!poseAny || host.Poses == null || !host.Poses.Available) return null;
            int posed = 0, lying = 0, low = 0, up = 0;
            lock (stateLock)
            {
                foreach (var t in lastTracks)
                {
                    if (t.Label != "person") continue;
                    long pu; Box pb;
                    var p = host.Poses.Get(Id, t.Id, out pu, out pb);
                    if (p == null || lastDetUtc - pu > 2000) continue;
                    posed++;
                    int f = Posture.Of(p, pb, rules.Aspect);
                    if ((f & Posture.Lying) != 0) lying++;
                    if ((f & Posture.Low) != 0) low++;
                    if ((f & Posture.ArmsUp) != 0) up++;
                }
            }
            return Posture.Counts(posed, lying, low, up);
        }

        string TrackKey(int id) { long s; trackStart.TryGetValue(id, out s); return Id + ":" + s + ":" + id; }
        public string TrackKeyOf(int id) { lock (stateLock) return TrackKey(id); }

        void TrackDone(Track t)
        {
            long now = Crypto.NowMs();
            rules.TrackRemoved(t, now);
            if (t.Hits >= 3)
                try { host.Db.SaveTrack(TrackKey(t.Id), Id, t.Label, t.StartUtc, t.LastSeenUtc, t.ZonesVisited, Math.Round(t.PeakSpeedBh, 2), null); }
                catch (Exception e) { host.Log("track save: " + e.Message); }
            if (host.Search != null) host.Search.TrackDone(Id, t, TrackKey(t.Id));
            trackStart.Remove(t.Id);
        }

        // ---- for the web pages
        public double AnalysedFps { get { lock (stateLock) return analysedTimes.Count < 2 ? 0 : (analysedTimes.Count - 1) * 1000.0 / Math.Max(1, analysedTimes.ToArray()[analysedTimes.Count - 1] - analysedTimes.Peek()); } }

        public Dictionary<string, object> Status(long now)
        {
            var s = src;
            return new Dictionary<string, object> {
                { "id", Id }, { "name", Name }, { "profile", Profile == null ? null : Profile.Profile }, { "enabled", Profile == null || Profile.Enabled },
                { "source", Tier }, { "sourceNote", SourceNote }, { "switches", Switches },
                { "decoder", s == null ? "stopped" : s.State }, { "decoderError", s == null ? "" : s.LastError },
                { "decodeFps", s == null ? 0 : Math.Round(s.MeasuredFps, 1) }, { "size", s == null ? "" : s.OutW + "x" + s.OutH },
                { "profileFps", ProfileFps }, { "targetFps", Math.Round(TargetFps, 1) }, { "analysedFps", Math.Round(AnalysedFps, 1) },
                { "detectMs", Math.Round(DetectMs, 1) }, { "load", Math.Round(AnalysedFps * DetectMs / 10.0, 1) },   // % of one detector worker
                { "motion", Math.Round(gate.Level * 100, 2) }, { "quiet", Quiet(now) }, { "dropped", Dropped }, { "analysed", Analysed },
                { "tracks", lastTracks.Count }, { "highOpen", HighOpen }, { "doors", rules.DoorCounts() }, { "rules", rules.Stats } };
        }

        public Dictionary<string, object> Live()
        {
            var dl = new List<object>(); var tl = new List<object>();
            lock (stateLock)
            {
                foreach (var d in lastDets) dl.Add(new Dictionary<string, object> { { "label", d.Label }, { "score", Math.Round(d.Score, 2) }, { "box", BoxList(d.Box) } });
                foreach (var t in lastTracks)
                {
                    var td = new Dictionary<string, object> { { "id", t.Id }, { "label", t.Label }, { "box", BoxList(t.Box) }, { "speed", Math.Round(t.SpeedBh, 2) },
                        { "ageSec", Math.Round(t.AgeSec(lastDetUtc), 1) }, { "zones", new List<string>(t.ZonesVisited) } };
                    var kp = t.Label == "person" ? Keypoints(t, lastDetUtc) : null;
                    if (kp != null) td["keypoints"] = kp;
                    tl.Add(td);
                }
            }
            return new Dictionary<string, object> { { "ok", true }, { "utc", lastDetUtc }, { "detections", dl }, { "tracks", tl } };
        }

        // For the face watch (FaceWatch.cs): the people tracked in the latest analysed frame (normalised boxes, the same
        // view as the main stream) and the profile's door zones, where faces are not checked.
        public List<(int id, Box box)> PersonTracks(out long utc, out List<List<PointF>> doors)
        {
            var l = new List<(int, Box)>();
            doors = new List<List<PointF>>();
            lock (stateLock)
            {
                utc = lastDetUtc;
                foreach (var t in lastTracks) if (t.Label == "person") l.Add((t.Id, t.Box));
                if (Profile != null) foreach (var z in Profile.Zones) if (z.Kind == "door" && z.Points.Count >= 3) doors.Add(new List<PointF>(z.Points));
            }
            return l;
        }

        static List<object> BoxList(Box b) { return new List<object> { Math.Round(b.X1, 4), Math.Round(b.Y1, 4), Math.Round(b.X2, 4), Math.Round(b.Y2, 4) }; }

        // The latest analysed picture as a BMP (no image library needed; browsers show it).
        public byte[] SnapshotBmp()
        {
            var b = latest;
            return b == null ? null : Picture.Bmp(b, lw, lh);
        }
    }
}
