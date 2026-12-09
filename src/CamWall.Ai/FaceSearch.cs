// CamWall AI - face search in recordings: faces stored per track while a deployment allows it, and searches by face
// profile (one person, one or more photos).
//
// Storing (only while the camera's NVR deployment has face search on, see FacesAllowed): faces are looked for only
// inside tracked people, in the main stream when a LAN source has it (the NVR's or CamWall's relay; decoded at 2 fps,
// like the live face watch), else in the analysed sub-stream picture. YuNet finds the face in the head and shoulders,
// faces in door or mask zones are skipped, the quality gate (FaceModels.Check: at least 64 px wide, sharp enough, yaw
// under about 35 degrees) applies, then SFace (128 numbers). Each track keeps its best 3 faces: the embedding and a
// 112 px face thumbnail, both encrypted (Secrets), in the faces table, deleted with the recordings (retention), and
// never exported.
//
// Face profiles: a person with the face_search permission (never a viewer) makes a profile on the search page: a label
// and the purpose, and one photo; more photos of the same person can be added later. Each photo goes through the same
// gate; only its embedding and a 112 px face thumbnail are kept (encrypted), the photo itself is never stored. Profiles
// and their embeddings are deleted 48 hours after they were made (or at once with Delete). A search compares every
// stored face with every photo of the profile and keeps the best score, so each result says which photo matched.
//
// Modes and the law. The deployment policy from the NVR carries "jurisdiction":
//   washington        RCW 43.386 (design guidance, not legal advice): Single lookup when the deployment's face mode is
//                     single, tracking or live; Tracking search only when it is tracking or live, with a basis (warrant,
//                     exigent circumstances, or a court order to locate a missing person or identify a deceased one) and a
//                     reference, and refused for a government-agency deployment that has no recorded basis.
//   california-other  (and "none") the admin must have acknowledged that local law may prohibit face recognition
//                     ("faceAck"); then Single lookup and Tracking search are both allowed, always with a warning that
//                     some states, counties and cities prohibit or restrict face recognition. Without faceAck: no face
//                     search and no face storage for that deployment.
// A missing jurisdiction counts as washington (the stricter rules).
// Single lookup shows separate possible sightings (best first, at most 20), no timeline. Tracking search shows every
// sighting over cameras and time. Every result is a "possible match" with its score and a link to the clip.
//
// Audit (search_audit, copied to the NVR): profile made, photo added, profile deleted or expired, every search (mode,
// basis, reference, deployment, photo SHA-256s, number of results), refusals, and every result opened.
//
// Web API (session):
//   GET  /api/search/face/profiles                  the profiles (no embeddings)
//   POST /api/search/face/profile {label, purpose, deployment?, photo, face?:[x,y,w,h]}       a new profile
//   POST /api/search/face/profile {profile, photo, face?}                                     one more photo
//   POST /api/search/face/profile/delete {profile}
//   GET  /api/search/face/photo?id=                 a profile photo's face thumbnail (JPEG)
//   POST /api/search/face {profile, mode: single|tracking, deployment?, basis?, reference?}
//   POST /api/search/face/open {search, track}      a result opened (audited); its clip link
//   GET  /api/search/face/thumb?search=&face=       the stored face of a result (JPEG)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace CamWall.Ai
{
    // One photo through the face quality gate: SFace embedding and a face thumbnail, or why not.
    public static class FaceEnrol
    {
        public class Result
        {
            public float[] Emb; public byte[] ThumbJpeg; public string Error; public string Sha;
            public Dictionary<string, object> Quality; public List<object> Faces;
        }

        // face: [x, y, w, h] as fractions of the photo, to choose one face when there are several
        public static Result FromPhoto(FaceModels models, byte[] photo, List<object> face)
        {
            var res = new Result();
            if (photo == null || photo.Length == 0) { res.Error = "Add a photo of the person."; return res; }
            res.Sha = Crypto.Sha256(photo);
            if (models == null) { res.Error = "Face search is not available: the face models are missing."; Array.Clear(photo, 0, photo.Length); return res; }
            int w, h; string derr;
            var px = Picture.Decode(photo, 2000, out w, out h, out derr);
            Array.Clear(photo, 0, photo.Length);   // the photo is not kept
            if (px == null) { res.Error = derr; return res; }
            try
            {
                List<FaceBox> faces;
                lock (models) faces = models.Detect(px, w, h, 0, 0, w, h, FaceModels.DetectScore);
                if (face != null && face.Count == 4)
                {
                    double fx = Convert.ToDouble(face[0], CultureInfo.InvariantCulture) * w, fy = Convert.ToDouble(face[1], CultureInfo.InvariantCulture) * h;
                    double fw = Convert.ToDouble(face[2], CultureInfo.InvariantCulture) * w, fh = Convert.ToDouble(face[3], CultureInfo.InvariantCulture) * h;
                    faces = faces.Where(f => f.Cx >= fx && f.Cx <= fx + fw && f.Cy >= fy && f.Cy <= fy + fh).ToList();
                }
                if (faces.Count == 0) { res.Error = "No face was found in the photo. Use a clear photo of the person's face."; return res; }
                if (faces.Count > 1)
                {
                    res.Faces = faces.Select(fb => (object)new List<object> { Math.Round(fb.X / w, 4), Math.Round(fb.Y / h, 4), Math.Round(fb.W / w, 4), Math.Round(fb.H / h, 4) }).ToList();
                    res.Error = faces.Count + " faces were found. Click the person's face in the photo.";
                    return res;
                }
                var f0 = faces[0];
                var aligned = FaceModels.Align(px, w, h, f0.Lm);
                var q = FaceModels.Check(f0, aligned);
                res.Quality = new Dictionary<string, object> { { "widthPx", q.WidthPx }, { "yawDeg", Math.Round(q.YawDeg, 1) }, { "sharpness", Math.Round(q.Sharpness) }, { "score", Math.Round(f0.Score, 2) } };
                if (!q.Ok) { res.Error = "The photo can't be used: " + q.Reason + ". Use a better photo."; return res; }
                lock (models) res.Emb = models.Embed(aligned);
                res.ThumbJpeg = Jpeg.Encode(FaceModels.FaceCrop(px, w, h, f0, 112), 112, 112, 85);
                Array.Clear(aligned, 0, aligned.Length);
            }
            finally { Array.Clear(px, 0, px.Length); }
            return res;
        }

        public static byte[] DecodePhoto(Dictionary<string, object> b)
        {
            try { string p64 = AddonServer.Str(b, "photo") ?? ""; int comma = p64.IndexOf(','); if (p64.StartsWith("data:") && comma > 0) p64 = p64.Substring(comma + 1); b.Remove("photo"); return Convert.FromBase64String(p64); }
            catch { return null; }
        }

        public static string Seal(byte[] b) { return Secrets.Protect(Convert.ToBase64String(b)); }
        public static byte[] Unseal(string s) { try { string b = Secrets.Unprotect(s); return string.IsNullOrEmpty(b) ? null : Convert.FromBase64String(b); } catch { return null; } }
    }

    public class FaceSearchService
    {
        public const double FeedFps = 2;
        public const long ProfileLifetimeMs = 48L * 3600 * 1000;
        public const int MaxPhotos = 10, KeepPerTrack = 3;
        public static readonly string[] TrackingBases = { "warrant", "exigent", "court_order" };
        public const string LawWarning = "Some states, counties and cities prohibit or restrict face recognition. Check that this search is lawful where the recordings were made before acting on a result.";
        readonly AiServer host;
        readonly SearchService search;
        SearchDb Db { get { return search.Db; } }
        FaceModels Models { get { return host.Watch == null ? null : host.Watch.Models; } }
        static readonly JsonCompat Json = new JsonCompat();
        volatile bool running = true;

        class Feed
        {
            public string CamId, Tier = "", Note = "";
            public FrameSource Src;
            public byte[] Pending; public int W, H; public long Utc;
            public Dictionary<string, long> Failed = new Dictionary<string, long>();
        }
        readonly Dictionary<string, Feed> feeds = new Dictionary<string, Feed>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, (byte[] px, int w, int h, long utc)> subPending = new Dictionary<string, (byte[], int, int, long)>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, long> subLast = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        readonly AutoResetEvent work = new AutoResetEvent(false);
        class Kept { public string Id; public double Rank; }
        readonly Dictionary<string, List<Kept>> perTrack = new Dictionary<string, List<Kept>>();
        public long Frames, Faces, GateRejected, ZoneSkipped, Stored, Replaced, Throttled;
        readonly Dictionary<string, long> degradedLast = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        double lastMs;

        public FaceSearchService(AiServer host, SearchService search) { this.host = host; this.search = search; }

        public void Start()
        {
            new Thread(Loop) { IsBackground = true, Name = "face-search" }.Start();
            new Thread(TickLoop) { IsBackground = true, Name = "face-search-feeds" }.Start();
        }

        public void Stop() { running = false; work.Set(); lock (feeds) { foreach (var f in feeds.Values) if (f.Src != null) f.Src.Stop(); feeds.Clear(); } }

        // ---- the rules
        public static bool FacesAllowed(DeploymentPolicy p)
        {
            if (p == null || !p.FacesOn) return false;
            return p.Jurisdiction == "washington" || p.FaceAck;
        }

        // null when allowed; warning: what the page must show beside the results
        public static string CheckMode(DeploymentPolicy p, string mode, string basis, string reference, out string warning)
        {
            warning = null;
            if (p == null) return "Face search works within an NVR deployment that has face search turned on; none was found.";
            if (!p.FacesOn) return "Face search is off for the deployment '" + p.Name + "'. An admin turns it on in the NVR's deployment settings.";
            if (mode != "single" && mode != "tracking") return "Choose Single lookup or Tracking search.";
            if (p.Jurisdiction != "washington")
            {
                if (!p.FaceAck) return "Face search is not available for '" + p.Name + "': an admin must first acknowledge, in the NVR's deployment settings, that local law may prohibit face recognition.";
                warning = LawWarning;
                return null;
            }
            if (mode == "single") return null;
            if (!p.TrackingAllowed) return "Tracking search is not enabled for '" + p.Name + "' (its face search mode is Single lookup). Under RCW 43.386 an admin enables it with a recorded basis.";
            if (string.IsNullOrEmpty(basis) || Array.IndexOf(TrackingBases, basis) < 0)
                return "Tracking search needs a basis: a warrant, exigent circumstances, or a court order to locate a missing person or identify a deceased person.";
            if (string.IsNullOrEmpty(reference)) return "Enter the reference for the " + (basis == "warrant" ? "warrant" : basis == "court_order" ? "court order" : "exigent circumstances (incident or case number)") + ".";
            if (p.IsGovernment && string.IsNullOrEmpty(p.FaceBasis))
                return "The deployment '" + p.Name + "' serves a government agency and has no recorded basis for tracking: RCW 43.386.080 does not allow tracking search without a warrant, exigent circumstances or a court order recorded for the deployment.";
            return null;
        }

        // ---- storing faces: main-stream feeds for cameras whose deployment allows faces
        void TickLoop()
        {
            while (running)
            {
                try { Tick(Crypto.NowMs()); } catch (Exception e) { host.Log("face search: " + e.Message); }
                for (int i = 0; i < 4 && running; i++) Thread.Sleep(250);
            }
        }

        void Tick(long now)
        {
            var want = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Models != null && search.Ready)
                foreach (Dictionary<string, object> c in host.AnalysedCameras())
                {
                    string id = (string)c["id"];
                    if (FacesAllowed(search.PolicyCached(id)) && host.PipeOf(id) != null) want.Add(id);
                }
            lock (feeds)
            {
                foreach (var id in feeds.Keys.ToList())
                    if (!want.Contains(id)) { var f = feeds[id]; if (f.Src != null) f.Src.Stop(); feeds.Remove(id); host.Log("face search: " + id + " main stream stopped"); }
                foreach (var id in want)
                {
                    Feed f;
                    if (!feeds.TryGetValue(id, out f)) { f = new Feed { CamId = id }; feeds[id] = f; }
                    var cands = host.MainCandidates(id);
                    if (cands.Count == 0) { if (f.Src != null) { f.Src.Stop(); f.Src = null; } f.Tier = ""; f.Note = "no main stream on this LAN: faces from the analysed picture"; continue; }
                    bool stalled = f.Src != null && now - Math.Max(f.Src.LastFrameUtc, f.Src.StartedUtc + 15000) > 20000;
                    if (stalled) f.Failed[f.Tier] = now;
                    int pick = cands.FindIndex(c => { long t; return !(f.Failed.TryGetValue(c.Tier, out t) && now - t < 60000); });
                    if (pick < 0) pick = 0;
                    int cur = f.Src == null ? -1 : cands.FindIndex(c => c.Tier == f.Tier && c.Spec.Place == f.Src.Spec.Place);
                    if (f.Src != null && !stalled && cur >= 0 && cur <= pick) continue;
                    if (f.Src != null) f.Src.Stop();
                    var c0 = cands[pick]; var feed = f; string tier = c0.Tier;
                    f.Tier = tier; f.Note = c0.Spec.Origin;
                    f.Src = new FrameSource(id + "-faces", c0.Spec, 1920, 1080, FeedFps) {
                        Log = host.Log, NoUpscale = true, OnForbidden = host.RelaysStale,
                        OnFrame = (bgr, w, h, utc) => { lock (feeds) { feed.Pending = bgr; feed.W = w; feed.H = h; feed.Utc = utc; } work.Set(); },
                        Refresh = () => { var c = host.MainCandidates(id).Find(x => x.Tier == tier); return c == null ? null : c.Spec; } };
                    host.Log("face search: " + id + " main stream from " + tier + " (" + c0.Spec.Origin + ")");
                    f.Src.Start();
                }
            }
        }

        // the analysed picture, used for faces when the camera has no main-stream feed
        public void OfferSub(string cam, byte[] frame, int w, int h, long utc)
        {
            lock (feeds) { Feed f; if (feeds.TryGetValue(cam, out f) && f.Src != null) return; }
            lock (subPending)
            {
                long last; if (subLast.TryGetValue(cam, out last) && utc - last < 1000 / FeedFps && utc >= last) return;
                subLast[cam] = utc; subPending[cam] = (frame, w, h, utc);
            }
            work.Set();
        }

        void Loop()
        {
            while (running)
            {
                work.WaitOne(1000);
                var jobs = new List<(string cam, byte[] px, int w, int h, long utc)>();
                lock (feeds) foreach (var f in feeds.Values) if (f.Pending != null) { jobs.Add((f.CamId, f.Pending, f.W, f.H, f.Utc)); f.Pending = null; }
                lock (subPending) { foreach (var kv in subPending) jobs.Add((kv.Key, kv.Value.px, kv.Value.w, kv.Value.h, kv.Value.utc)); subPending.Clear(); }
                foreach (var j in jobs)
                {
                    var t0 = Stopwatch.GetTimestamp();
                    try { Process(j.cam, j.px, j.w, j.h, j.utc); } catch (Exception e) { host.Log("face search " + j.cam + ": " + e.Message); }
                    lastMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                }
            }
        }

        void Process(string cam, byte[] px, int w, int h, long utc)
        {
            var models = Models;
            var pol = search.PolicyCached(cam);
            if (models == null || !FacesAllowed(pol)) return;
            var pipe = host.PipeOf(cam);
            if (pipe == null) return;
            // detector overloaded (scheduler level 2): faces at most every 2 s per camera
            if (host.Scheduler != null && host.Scheduler.Level >= 2)
                lock (degradedLast) { long last; if (degradedLast.TryGetValue(cam, out last) && Math.Abs(utc - last) < 2000) { Throttled++; return; } degradedLast[cam] = utc; }
            Frames++;
            long tUtc; List<List<PointF>> doors;
            var tracks = pipe.PersonTracks(out tUtc, out doors);
            if (tracks.Count == 0 || Math.Abs(utc - tUtc) > 3000) return;
            var blocked = new List<List<PointF>>(doors);
            var prof = pipe.Profile;
            if (prof != null) foreach (var z in prof.Zones) if (z.Kind == "mask" && z.Points.Count >= 3) blocked.Add(z.Points);
            tracks.Sort((a, b) => b.box.Area.CompareTo(a.box.Area));
            if (tracks.Count > 6) tracks.RemoveRange(6, tracks.Count - 6);
            foreach (var (tid, box) in tracks)
            {
                double bx1 = box.X1 * w, by1 = box.Y1 * h, bw = box.W * w, bh = box.H * h;
                if (bh < 80) continue;   // a face under 64 px wide can't come from a smaller person
                int rx = (int)(bx1 - 0.15 * bw), ry = (int)(by1 - 0.10 * bh), rw = (int)(bw * 1.3), rh = (int)(bh * 0.95);
                List<FaceBox> faces;
                lock (models) faces = models.Detect(px, w, h, rx, ry, rw, rh, FaceModels.DetectScore);
                FaceBox f = null;
                foreach (var c in faces) if (c.Cx >= bx1 && c.Cx <= bx1 + bw && c.Cy >= by1 - 0.1 * bh && c.Cy <= by1 + 0.6 * bh && (f == null || c.W > f.W)) f = c;
                if (f == null) continue;
                Faces++;
                if (CropSelector.OverlapsAny(new Box(f.X / w, f.Y / h, (f.X + f.W) / w, (f.Y + f.H) / h), blocked)) { ZoneSkipped++; continue; }
                var aligned = FaceModels.Align(px, w, h, f.Lm);
                var q = FaceModels.Check(f, aligned);
                if (!q.Ok) { GateRejected++; continue; }
                string key = pipe.TrackKeyOf(tid);
                List<Kept> kept;
                lock (perTrack) { if (!perTrack.TryGetValue(key, out kept)) perTrack[key] = kept = new List<Kept>(); }
                Kept worst = null;
                lock (perTrack)
                {
                    if (kept.Count >= KeepPerTrack)
                    {
                        worst = kept.OrderBy(k => k.Rank).First();
                        if (q.Rank <= worst.Rank * 1.1) continue;
                    }
                }
                float[] emb;
                lock (models) emb = models.Embed(aligned);
                var thumb = Jpeg.Encode(FaceModels.FaceCrop(px, w, h, f, 112), 112, 112, 85);
                string id = "f" + Crypto.NewToken(9).Replace("-", "x").Replace("_", "y");
                Db.InsertFace(id, key, cam, pol.Id, utc, Math.Round(q.Rank, 4), FaceEnrol.Seal(FaceModels.EmbeddingBytes(emb)), FaceEnrol.Seal(thumb));
                Stored++;
                lock (perTrack)
                {
                    kept.Add(new Kept { Id = id, Rank = q.Rank });
                    if (worst != null) { kept.Remove(worst); Replaced++; }
                }
                if (worst != null) Db.DeleteFace(worst.Id);
            }
        }

        public void TrackDone(string key) { lock (perTrack) perTrack.Remove(key); }
        public void Forget(string cam, long from, long to, string dep) { lock (perTrack) perTrack.Clear(); }

        public Dictionary<string, object> Status()
        {
            var fl = new List<object>();
            lock (feeds) foreach (var f in feeds.Values) fl.Add(new Dictionary<string, object> { { "camera", f.CamId }, { "source", f.Tier }, { "note", f.Note }, { "decoder", f.Src == null ? "none" : f.Src.State } });
            return new Dictionary<string, object> { { "feeds", fl }, { "frames", Frames }, { "faces", Faces }, { "gateRejected", GateRejected }, { "zoneSkipped", ZoneSkipped },
                { "stored", Stored }, { "replaced", Replaced }, { "throttled", Throttled }, { "lastMs", Math.Round(lastMs, 1) }, { "models", Models != null } };
        }

        // ---- the web API
        void Reply(WebContext ctx, Dictionary<string, object> d) { host.S.WriteJson(ctx, d.ContainsKey("ok") && d["ok"] is bool && (bool)d["ok"] ? 200 : 400, d); }
        static Dictionary<string, object> Refuse(string why, Dictionary<string, object> extra = null)
        {
            var d = extra ?? new Dictionary<string, object>();
            d["ok"] = false; d["error"] = why; d["reason"] = why;
            return d;
        }

        public bool Route(WebContext ctx, Session s, string path, bool post)
        {
            if (!SearchService.CanFace(s))
            {
                search.Audit(s.User, "search.face.refused", new Dictionary<string, object> { { "path", path }, { "reason", "no face_search permission (or a viewer)" } });
                host.S.WriteJson(ctx, 403, Refuse("Face search needs the face search permission, and is never available to viewers."));
                return true;
            }
            if (!search.Ready) { host.S.WriteJson(ctx, 503, Refuse("Search is not available: " + search.Note)); return true; }
            var q = ctx.Request.QueryString;
            switch (path)
            {
                case "/api/search/face/profiles": host.S.Json200(ctx, Profiles(s)); return true;
                case "/api/search/face/profile":
                    if (!post) break;
                    Reply(ctx, SaveProfile(s, host.S.Parse(host.S.ReadBody(ctx, 16 * 1024 * 1024)))); return true;
                case "/api/search/face/profile/delete":
                    {
                        var b = host.S.Parse(host.S.ReadBody(ctx));
                        Reply(ctx, DeleteProfile(s, AddonServer.Str(b, "profile"), "deleted")); return true;
                    }
                case "/api/search/face/photo":
                    {
                        var r = Db.FacePhoto(q["id"]);
                        var jpg = r == null ? null : FaceEnrol.Unseal(r["thumb"] as string);
                        if (jpg == null) { host.S.WriteJson(ctx, 404, Refuse("no such photo (deleted after 48 hours?)")); return true; }
                        ctx.Response.SetHeader("Cache-Control", "no-store");
                        host.S.Bytes2(ctx, 200, "image/jpeg", jpg); return true;
                    }
                case "/api/search/face":
                    if (!post) break;
                    Reply(ctx, Search(s, host.S.Parse(host.S.ReadBody(ctx)))); return true;
                case "/api/search/face/open":
                    Reply(ctx, Open(s, host.S.Parse(host.S.ReadBody(ctx)))); return true;
                case "/api/search/face/thumb":
                    {
                        // only faces that were a result of that search, by the user who ran it
                        var fs = Db.FaceSearch(q["search"]);
                        string face = q["face"];
                        if (fs == null || (string)fs["user"] != s.User || !((fs["results_json"] as string) ?? "").Contains("\"" + face + "\"")) { host.S.WriteJson(ctx, 404, Refuse("not a result of your search")); return true; }
                        var r = Db.Face(face);
                        var jpg = r == null ? null : FaceEnrol.Unseal(r["thumb"] as string);
                        if (jpg == null) { host.S.WriteJson(ctx, 404, Refuse("deleted")); return true; }
                        ctx.Response.SetHeader("Cache-Control", "no-store");
                        host.S.Bytes2(ctx, 200, "image/jpeg", jpg); return true;
                    }
            }
            host.S.WriteJson(ctx, 404, Refuse("unknown: " + path));
            return true;
        }

        static string Clean(string s, int max)
        {
            s = System.Text.RegularExpressions.Regex.Replace((s ?? "").Trim(), @"[\x00-\x1f\x7f]", " ");
            return s.Length > max ? s.Substring(0, max) : s;
        }

        Dictionary<string, object> ProfileDict(Dictionary<string, object> p)
        {
            var photos = Db.FacePhotos("search", (string)p["id"]).Select(r => (object)new Dictionary<string, object> {
                { "id", r["id"] }, { "utc", r["utc"] }, { "url", "/api/search/face/photo?id=" + r["id"] }, { "sha256", r["photo_sha256"] } }).ToList();
            return new Dictionary<string, object> { { "id", p["id"] }, { "label", p["label"] }, { "purpose", p["purpose"] }, { "deployment", p["deployment_id"] },
                { "createdBy", p["created_by"] }, { "createdUtc", p["created_utc"] }, { "expiresUtc", p["expires_utc"] }, { "photos", photos } };
        }

        Dictionary<string, object> Profiles(Session s)
        {
            var list = Db.FaceProfiles().Select(p => (object)ProfileDict(p)).ToList();
            return new Dictionary<string, object> { { "ok", true }, { "profiles", list }, { "lifetimeHours", ProfileLifetimeMs / 3600000 }, { "maxPhotos", MaxPhotos } };
        }

        Dictionary<string, object> SaveProfile(Session s, Dictionary<string, object> b)
        {
            byte[] photo = FaceEnrol.DecodePhoto(b);
            string pid = AddonServer.Str(b, "profile");
            Dictionary<string, object> prof = null;
            string label = Clean(AddonServer.Str(b, "label"), 80), purpose = Clean(AddonServer.Str(b, "purpose"), 200), dep = AddonServer.Str(b, "deployment");
            if (pid != null)
            {
                prof = Db.FaceProfile(pid);
                if (prof == null) { if (photo != null) Array.Clear(photo, 0, photo.Length); return Refuse("That face profile no longer exists (profiles are deleted after 48 hours)."); }
                if (Db.FacePhotos("search", pid).Count >= MaxPhotos) { if (photo != null) Array.Clear(photo, 0, photo.Length); return Refuse("A profile holds at most " + MaxPhotos + " photos."); }
            }
            else
            {
                if (label.Length == 0) return Refuse("Enter a label for the person, for example \"Missing child, 7, blue shirt\".");
                if (purpose.Length == 0) return Refuse("Enter the purpose of the search.");
            }
            var r = FaceEnrol.FromPhoto(Models, photo, b.ContainsKey("face") ? b["face"] as List<object> : null);
            if (r.Emb == null)
            {
                search.Audit(s.User, "search.face.photo.refused", new Dictionary<string, object> { { "profile", pid }, { "label", pid == null ? label : prof["label"] }, { "reason", r.Error }, { "photoSha256", r.Sha } });
                var d = Refuse(r.Error); if (r.Faces != null) d["faces"] = r.Faces; if (r.Quality != null) d["quality"] = r.Quality;
                return d;
            }
            long now = Crypto.NowMs();
            if (pid == null)
            {
                pid = "fp" + Crypto.NewToken(6).Replace("-", "x").Replace("_", "y");
                Db.InsertFaceProfile(pid, label, purpose, dep, s.User, now, now + ProfileLifetimeMs);
                prof = Db.FaceProfile(pid);
                search.Audit(s.User, "search.face.profile", new Dictionary<string, object> { { "profile", pid }, { "label", label }, { "purpose", purpose }, { "deployment", SearchService.DepJson(dep) }, { "expiresUtc", now + ProfileLifetimeMs } });
            }
            string phid = "ph" + Crypto.NewToken(6).Replace("-", "x").Replace("_", "y");
            Db.InsertFacePhoto(phid, "search", pid, now, r.Sha, FaceEnrol.Seal(FaceModels.EmbeddingBytes(r.Emb)), FaceEnrol.Seal(r.ThumbJpeg), Json.Serialize(r.Quality));
            search.Audit(s.User, "search.face.photo", new Dictionary<string, object> { { "profile", pid }, { "photo", phid }, { "label", prof["label"] }, { "photoSha256", r.Sha }, { "quality", r.Quality },
                { "photoStored", false } });
            var res = ProfileDict(prof);
            return new Dictionary<string, object> { { "ok", true }, { "profile", res }, { "photo", phid }, { "quality", r.Quality }, { "note", "The photo was not kept: only its face embedding and a small face thumbnail, deleted 48 hours after the profile was made." } };
        }

        Dictionary<string, object> DeleteProfile(Session s, string pid, string why)
        {
            var p = Db.FaceProfile(pid);
            if (p == null) return Refuse("no such profile");
            int n = Db.DeleteFaceProfile(pid);
            search.Audit(s == null ? "system" : s.User, "search.face.profile." + why, new Dictionary<string, object> { { "profile", pid }, { "label", p["label"] }, { "photosDeleted", n } });
            return AddonServer.Ok();
        }

        public void Expire()
        {
            foreach (var p in Db.ExpiredFaceProfiles(Crypto.NowMs())) DeleteProfile(null, (string)p["id"], "expired");
        }

        Dictionary<string, object> Search(Session s, Dictionary<string, object> b)
        {
            var sw = Stopwatch.StartNew();
            string pid = AddonServer.Str(b, "profile"), mode = AddonServer.Str(b, "mode") ?? "single";
            string basis = Clean(AddonServer.Str(b, "basis"), 20), reference = Clean(AddonServer.Str(b, "reference"), 120);
            var prof = Db.FaceProfile(pid);
            if (prof == null) return Refuse("Choose a face profile (or make one with a photo).");
            var photos = Db.FacePhotos("search", pid);
            var embs = new List<(string id, int n, float[] e, string sha)>();
            int idx = 1;
            foreach (var ph in photos) { var e = FaceModels.EmbeddingOf(FaceEnrol.Unseal(ph["embedding"] as string)); if (e != null) embs.Add(((string)ph["id"], idx, e, ph["photo_sha256"] as string)); idx++; }
            if (embs.Count == 0) return Refuse("The profile has no usable photo.");
            // the deployment: the one asked for, else the profile's, else the newest the NVR described
            string dep = AddonServer.Str(b, "deployment") ?? prof["deployment_id"] as string;
            DeploymentPolicy p = null;
            foreach (Dictionary<string, object> c in host.AnalysedCameras()) { var cp = search.PolicyFresh((string)c["id"]); if (cp != null && (dep == null || cp.Id == dep)) { p = cp; break; } }
            if (p == null) p = search.DeploymentById(dep);
            if (dep == null && p != null) dep = p.Id;
            string warning;
            var shas = embs.Select(x => x.sha).ToList();
            string err = CheckMode(p, mode, basis, reference, out warning);
            var audit = new Dictionary<string, object> { { "profile", pid }, { "label", prof["label"] }, { "mode", mode }, { "basis", basis }, { "reference", reference },
                { "deployment", SearchService.DepJson(dep) }, { "jurisdiction", p == null ? null : p.Jurisdiction }, { "government", p != null && p.IsGovernment },
                { "deploymentBasis", p == null ? null : p.FaceBasis }, { "deploymentRef", p == null ? null : p.FaceRef }, { "photoSha256", shas } };
            if (err != null)
            {
                audit["reason"] = err;
                search.Audit(s.User, "search.face.refused", audit);
                return Refuse(err, new Dictionary<string, object> { { "deployment", p == null ? null : p.ToDict() } });
            }
            if (mode == "tracking" && string.IsNullOrEmpty(basis) && p != null) { basis = p.FaceBasis; reference = reference.Length > 0 ? reference : p.FaceRef; }
            double threshold = host.Watch.Threshold;
            var matches = new List<(Dictionary<string, object> f, double score, int photo, string photoId)>();
            foreach (var f in Db.FacesOf(dep))
            {
                var e = FaceModels.EmbeddingOf(FaceEnrol.Unseal(f["embedding"] as string));
                if (e == null) continue;
                double best = -1; int bp = 0; string bpid = null;
                foreach (var x in embs) { double c = FaceModels.Cosine(x.e, e); if (c > best) { best = c; bp = x.n; bpid = x.id; } }
                Array.Clear(e, 0, e.Length);
                if (best >= threshold) matches.Add((f, best, bp, bpid));
            }
            // per track: its best face
            var byTrack = matches.GroupBy(m => (string)m.f["track_id"]).Select(g => g.OrderByDescending(m => m.score).First()).ToList();
            List<(Dictionary<string, object> f, double score, int photo, string photoId)> shown;
            if (mode == "single") shown = byTrack.OrderByDescending(m => m.score).Take(20).ToList();
            else shown = byTrack.OrderBy(m => Convert.ToInt64(m.f["utc"])).Take(500).ToList();
            string sid = "fs" + Crypto.NewToken(6).Replace("-", "x").Replace("_", "y");
            var results = new List<object>();
            foreach (var m in shown)
            {
                string track = (string)m.f["track_id"], cam = (string)m.f["camera_id"];
                long utc = Convert.ToInt64(m.f["utc"]);
                var crop = search.Index.OfTrack(track).OrderByDescending(c => c.Utc).FirstOrDefault();
                results.Add(new Dictionary<string, object> {
                    { "label", "possible match" }, { "track", track }, { "face", m.f["id"] }, { "camera", cam }, { "cameraName", host.CameraName(cam) }, { "utc", utc },
                    { "score", Math.Round(m.score, 3) }, { "matchedPhoto", m.photo }, { "matchedPhotoId", m.photoId },
                    { "faceUrl", "/api/search/face/thumb?search=" + sid + "&face=" + m.f["id"] }, { "cropUrl", crop == null ? null : "/api/search/crop?id=" + crop.Id },
                    { "clipUrl", search.ClipUrl(cam, utc) } });
            }
            Db.SaveFaceSearch(sid, s.User, mode, dep, basis, reference, string.Join(",", shas),
                Json.Serialize(shown.Select(m => (object)new Dictionary<string, object> { { "track", m.f["track_id"] }, { "face", m.f["id"] }, { "score", Math.Round(m.score, 3) } }).ToList()));
            audit["search"] = sid; audit["results"] = results.Count; audit["facesCompared"] = matches.Count; audit["threshold"] = threshold; audit["basisUsed"] = basis; audit["referenceUsed"] = reference;
            search.Audit(s.User, "search.face." + mode, audit);
            return new Dictionary<string, object> {
                { "ok", true }, { "search", sid }, { "mode", mode }, { "deployment", p.ToDict() }, { "warning", warning }, { "threshold", threshold }, { "results", results },
                { "photos", embs.Count }, { "tookMs", sw.ElapsedMilliseconds },
                { "note", mode == "single" ? "Single lookup: separate possible sightings, best first. Not a timeline: follow-up tracking needs Tracking search." :
                          "Tracking search: every possible sighting across cameras, in time order." } };
        }

        Dictionary<string, object> Open(Session s, Dictionary<string, object> b)
        {
            string sid = AddonServer.Str(b, "search"), track = AddonServer.Str(b, "track");
            var fs = Db.FaceSearch(sid);
            if (fs == null || (string)fs["user"] != s.User || !((fs["results_json"] as string) ?? "").Contains("\"" + track + "\"")) return Refuse("not a result of your search");
            var crop = search.Index.OfTrack(track ?? "").OrderByDescending(c => c.Utc).FirstOrDefault();
            search.Audit(s.User, "search.face.result_opened", new Dictionary<string, object> { { "search", sid }, { "track", track }, { "mode", fs["mode"] }, { "deployment", SearchService.DepJson(fs["deployment_id"] as string) } });
            var tr = search.Db.Track(track);
            string cam = tr == null ? (crop == null ? null : crop.Camera) : tr["camera_id"] as string;
            long utc = crop != null ? crop.Utc : tr != null && tr["start_utc"] != null ? Convert.ToInt64(tr["start_utc"]) : 0;
            return new Dictionary<string, object> { { "ok", true }, { "clipUrl", cam == null ? null : search.ClipUrl(cam, utc) } };
        }
    }
}
