// CamWall AI - search: text and attribute search over tracked people and vehicles, "find this person everywhere"
// (re-identification across the deployment's cameras), face search in recordings (FaceSearch.cs), and the contracts
// with the NVR that govern them.
//
// Web API (session; the page is /search.html, also reached from the NVR's header link with ?deployment=&camera=):
//   GET  /api/search/meta                   cameras, zones, deployments, models, the user's permissions, limits
//   POST /api/search {q, camera?, deployment?, from?, to?, attrs?:{upper, lower, hat, bag, label}, limit?}
//   GET  /api/search?q=&camera=&...&upper=&lower=&label=&hat=&bag=   the same as query parameters (405 without any)
//                                           [view_recordings] -> {parsed, results:[track, best crop, camera, time, clip]}
//   GET  /api/search/track?id=              a track's crops and attributes [view_recordings]
//   GET  /api/search/crop?id=               a crop's JPEG [view_recordings]
//   POST /api/search/reid {track}           find this person everywhere: a timeline of sightings across the
//                                           deployment's cameras [view_recordings, and the deployment allows re-id]
//   POST /api/search/face ...               face search, see FaceSearch.cs [face_search, never viewers]
//   GET  /api/search/audit                  the search audit log [admin]
//   GET  /search.html?t=<token>             a 5-minute sign-on token from the NVR or CamWall signs the browser in
// Service API (signed):
//   POST /api/svc/retention {camera?, beforeUtc} | {camera?, fromUtc, toUtc} | {deployment}   (from the NVR)
//        deletes tracks, crops (files too), embeddings and faces in the span; times on the NVR's clock
// Calls to the NVR (signed):
//   GET  /api/svc/deployment-policy?camera=<id>&utc=<ms>  -> {ok, deployment: {id, name, state, isGovernment, faceMode,
//        faceBasis, faceRef, reidAllowed, startUtc, endUtc, jurisdiction, faceAck} | null}, cached a minute per camera.
//        It tags tracks with their deployment, decides whether faces are stored (faceMode not "off", and for a
//        jurisdiction other than "washington" only once faceAck is true), which face modes are allowed (FaceSearch.cs)
//        and whether re-id is allowed (reidAllowed: the NVR turns it on by default and off for government deployments). No NVR (or no answer for 5 minutes): no deployment, no faces, no re-id, and crops
//        and tracks are kept 24 hours.
//   POST /api/svc/audit {utc, user, action, detail}       one per search-audit row (also kept in search_audit). An
//        NVR that answers {stored: 0} gets the row again in its older form {entries:[{utc, user, action, detail}]}.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace CamWall.Ai
{
    public class DeploymentPolicy
    {
        public string Id, Name, State, FaceMode = "off", FaceBasis, FaceRef, Jurisdiction = "washington";
        public bool IsGovernment, ReidAllowed, FaceAck;
        public long StartUtc, EndUtc;
        public bool FacesOn { get { return FaceMode == "single" || FaceMode == "tracking" || FaceMode == "live"; } }
        public bool TrackingAllowed { get { return FaceMode == "tracking" || FaceMode == "live"; } }

        public Dictionary<string, object> ToDict()
        {
            return new Dictionary<string, object> { { "id", Id }, { "name", Name }, { "state", State }, { "isGovernment", IsGovernment }, { "faceMode", FaceMode },
                { "faceBasis", FaceBasis }, { "faceRef", FaceRef }, { "reidAllowed", ReidAllowed }, { "startUtc", StartUtc }, { "endUtc", EndUtc },
                { "jurisdiction", Jurisdiction }, { "faceAck", FaceAck } };
        }

        public static DeploymentPolicy FromNvr(Dictionary<string, object> d, long offsetMs)
        {
            if (d == null || AddonServer.Str(d, "id") == null) return null;
            Func<string, bool> b = k => d.ContainsKey(k) && d[k] is bool && (bool)d[k];
            Func<string, long> l = k => { long v; return long.TryParse(AddonServer.Str(d, k), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) && v > 0 ? v - offsetMs : 0; };
            string fm = (AddonServer.Str(d, "faceMode") ?? "off").Trim().ToLowerInvariant();
            if (fm != "single" && fm != "tracking" && fm != "live") fm = "off";
            return new DeploymentPolicy { Id = AddonServer.Str(d, "id"), Name = AddonServer.Str(d, "name"), State = AddonServer.Str(d, "state"), IsGovernment = b("isGovernment"),
                FaceMode = fm, FaceBasis = AddonServer.Str(d, "faceBasis"), FaceRef = AddonServer.Str(d, "faceRef"), ReidAllowed = b("reidAllowed"),
                StartUtc = l("startUtc"), EndUtc = l("endUtc"), Jurisdiction = JurisdictionOf(AddonServer.Str(d, "jurisdiction")), FaceAck = b("faceAck") || (d.ContainsKey("faceAck") && d["faceAck"] is Dictionary<string, object>) };   // the NVR sends {by, utc, jurisdiction} or null
        }

        // "washington" | "california-other" | "none"; missing or unknown counts as washington (the stricter rules)
        public static string JurisdictionOf(string j)
        {
            j = (j ?? "").Trim().ToLowerInvariant();
            // the NVR sends "wa" | "ca" | "other"; the long names are accepted too
            if (j == "ca" || j == "california" || j == "california-other") return "california-other";
            if (j == "other" || j == "none") return "none";
            return "washington";
        }

        public static DeploymentPolicy FromRow(Dictionary<string, object> r)
        {
            if (r == null) return null;
            Func<string, long> l = k => r[k] == null ? 0 : Convert.ToInt64(r[k]);
            return new DeploymentPolicy { Id = (string)r["id"], Name = r["name"] as string, State = r["state"] as string, IsGovernment = l("is_government") != 0,
                FaceMode = (r["face_mode"] as string) ?? "off", FaceBasis = r["face_basis"] as string, FaceRef = r["face_ref"] as string, ReidAllowed = l("reid_allowed") != 0,
                StartUtc = l("start_utc"), EndUtc = l("end_utc"), Jurisdiction = JurisdictionOf(r["jurisdiction"] as string), FaceAck = l("face_ack") != 0 };
        }
    }

    public class SearchService
    {
        readonly AiServer host;
        public SearchDb Db;
        public readonly VecIndex Index = new VecIndex();
        public SigLip Clip;
        public ReIdModel ReId;
        public PromptBank Prompts;
        public readonly CropSelector Selector = new CropSelector();
        public FaceSearchService Faces;
        public string Note = "starting", ReIdNote = "";
        public volatile bool Ready;
        public string CropDir;
        static readonly JsonCompat Json = new JsonCompat();
        volatile bool running = true;
        Dictionary<string, object> config;

        // crop work
        readonly Queue<CropJob> jobs = new Queue<CropJob>();
        readonly AutoResetEvent work = new AutoResetEvent(false);
        public long Stored, Deleted, Errors, Bytes; public string LastError = "";
        double msPerCrop, msEmbed, msReId; long busyTicks, winStart = Stopwatch.GetTimestamp(); int winCrops; double load;
        readonly Queue<long> storedTimes = new Queue<long>();

        public SearchService(AiServer host, Dictionary<string, object> config) { this.host = host; this.config = config ?? new Dictionary<string, object>(); }

        string Cfg(string k) { return AddonServer.Str(config, k); }

        public void Start()
        {
            Db = new SearchDb(host.Db.Path);
            CropDir = Path.Combine(host.S.DataDir, "search", "crops");
            Directory.CreateDirectory(CropDir);
            int cap; if (int.TryParse(Cfg("searchCropsPerFrame"), out cap) && cap > 0) Selector.CapPerFrame = Math.Min(32, cap);
            Faces = new FaceSearchService(host, this);
            new Thread(Load) { IsBackground = true, Name = "search-load" }.Start();
            new Thread(Worker) { IsBackground = true, Name = "search-crops" }.Start();
            new Thread(Housekeeping) { IsBackground = true, Name = "search-housekeeping" }.Start();
            new Thread(PolicyLoop) { IsBackground = true, Name = "search-policy" }.Start();
            Faces.Start();
        }

        public void Stop() { running = false; work.Set(); if (Faces != null) Faces.Stop(); }

        void Load()
        {
            try
            {
                string choice = Environment.GetEnvironmentVariable("CAMWALL_AI_SEARCH") ?? Cfg("search") ?? "auto";
                string note;
                Clip = SigLip.TryLoad(choice, host.Log, out note);
                Note = note;
                host.Log("search: " + note);
                if (Clip == null) return;
                var sw = Stopwatch.StartNew();
                Prompts = PromptBank.Build(Clip);
                host.Log("search: " + (3 * Attributes.Colours.Length + 8) + " attribute prompts embedded in " + sw.ElapsedMilliseconds + " ms");
                ReId = ReIdModel.TryLoad(Environment.GetEnvironmentVariable("CAMWALL_AI_REID") ?? Cfg("reid") ?? "auto", Cfg("reidModel"), host.Log, out ReIdNote);
                host.Log("search: " + ReIdNote);
                // re-identification embeddings of another model can't be compared with this one's
                string reidName = ReId == null ? "" : ReId.Name + "/" + ReId.Dim;
                string had = Db.Meta("reidModel");
                if (had != null && had != reidName && ReId != null) { int n = Db.ClearReId(); host.Log("search: re-identification model changed (" + had + " -> " + reidName + "): " + n + " old embedding(s) dropped"); }
                if (ReId != null) Db.SetMeta("reidModel", reidName);
                sw.Restart();
                foreach (var r in Db.AllCropVectors()) Index.Add(VecIndex.FromRow(r));
                host.Log("search: " + Index.Count + " crops in the index (" + sw.ElapsedMilliseconds + " ms)");
                Ready = true;
            }
            catch (Exception e) { Note = "search failed to start: " + e.Message; host.Log("search: " + e); }
        }

        // ---- from the pipelines (detector thread)
        public void Offer(string cam, byte[] frame, int w, int h, long utc, List<Track> tracks, List<ZoneRow> zones, Func<int, string> trackKey)
        {
            if (!Ready || frame == null) return;
            var pol = PolicyCached(cam);
            int q; lock (jobs) q = jobs.Count;
            int level = host.Scheduler == null ? 0 : host.Scheduler.Level;
            Func<int, Pose> poseOf = id =>
            {
                if (host.Poses == null || !host.Poses.Available) return null;
                long pu; Box pb; var p = host.Poses.Get(cam, id, out pu, out pb);
                return p != null && utc - pu < 1500 ? p : null;
            };
            var list = Selector.Offer(cam, frame, w, h, utc, tracks, zones, trackKey, poseOf, pol == null ? null : pol.Id, level, q);
            if (list.Count > 0) { lock (jobs) foreach (var j in list) jobs.Enqueue(j); work.Set(); }
            if (FaceSearchService.FacesAllowed(pol)) Faces.OfferSub(cam, frame, w, h, utc);
        }

        public void TrackDone(string cam, Track t, string key)
        {
            string dep = Selector.TrackDone(cam, t.Id);
            Faces.TrackDone(key);
            if (!Ready) return;
            // a parked vehicle's later track: the earlier one was seen until now
            string twin; lock (twinOf) { if (twinOf.TryGetValue(key, out twin)) twinOf.Remove(key); }
            if (!string.IsNullOrEmpty(twin) && t.LastSeenUtc > 0)
                try { Db.TouchTrack(twin, cam, dep, t.Label, t.StartUtc, t.LastSeenUtc, null); } catch (Exception e) { host.Log("search: track " + twin + ": " + e.Message); }
            // Pipeline.TrackDone has just written the track row (deployment and attributes empty): put them back
            var crops = Index.OfTrack(key);
            if (crops.Count == 0 && dep == null) return;
            try { Db.SetTrackExtras(key, dep ?? (crops.Count > 0 ? crops[0].Deployment : null), crops.Count > 0 ? TrackAttrs(crops) : null); } catch (Exception e) { host.Log("search: track " + key + ": " + e.Message); }
        }

        public void CameraGone(string cam) { Selector.CameraGone(cam); }

        // majority of the track's crops
        static string TrackAttrs(List<VecIndex.Entry> crops)
        {
            Func<Func<VecIndex.Entry, string>, string> major = f => crops.Where(c => f(c) != null).GroupBy(f).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
            return Json.Serialize(new Dictionary<string, object> {
                { "upper", major(c => c.Upper) }, { "lower", major(c => c.Lower) },
                { "hat", Math.Round(crops.Average(c => c.Hat), 3) }, { "bag", Math.Round(crops.Average(c => c.Bag), 3) }, { "crops", crops.Count } });
        }

        // ---- the crop worker
        void Worker()
        {
            while (running)
            {
                work.WaitOne(1000);
                while (running && Ready)
                {
                    var batch = new List<CropJob>();
                    lock (jobs) while (jobs.Count > 0 && batch.Count < 8) batch.Add(jobs.Dequeue());
                    if (batch.Count == 0) break;
                    long t0 = Stopwatch.GetTimestamp();
                    try { Process(batch); }
                    catch (Exception e) { Errors++; LastError = e.Message; if (Errors % 20 == 1) host.Log("search: crops: " + e); Thread.Sleep(200); }
                    long t1 = Stopwatch.GetTimestamp();
                    double ms = (t1 - t0) * 1000.0 / Stopwatch.Frequency;
                    lock (storedTimes)
                    {
                        msPerCrop = msPerCrop == 0 ? ms / batch.Count : msPerCrop * 0.9 + ms / batch.Count * 0.1;
                        busyTicks += t1 - t0; winCrops += batch.Count;
                        double el = (t1 - winStart) * 1.0 / Stopwatch.Frequency;
                        if (el >= 10) { load = busyTicks * 1.0 / (t1 - winStart); busyTicks = 0; winCrops = 0; winStart = t1; }
                    }
                }
            }
        }

        void Process(List<CropJob> batch)
        {
            var imgs = batch.Select(j => (j.Px, j.W, j.H)).ToList();
            long t0 = Stopwatch.GetTimestamp();
            var embs = Clip.EmbedImages(imgs);
            double em = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency / batch.Count;
            List<float[]> reids = null;
            var people = batch.Where(j => j.Label == "person").ToList();
            if (ReId != null && people.Count > 0)
            {
                t0 = Stopwatch.GetTimestamp();
                var r = ReId.Embed(people.Select(j => (j.Px, j.W, j.H)).ToList());
                double rm = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency / people.Count;
                msReId = msReId == 0 ? rm : msReId * 0.9 + rm * 0.1;
                reids = new List<float[]>();
                int k = 0;
                foreach (var j in batch) reids.Add(j.Label == "person" ? r[k++] : null);
            }
            msEmbed = msEmbed == 0 ? em : msEmbed * 0.9 + em * 0.1;
            for (int i = 0; i < batch.Count; i++)
            {
                var j = batch[i];
                var e = embs[i];
                bool person = j.Label == "person";
                // a parked vehicle seen again (a new track after a restart, or after the tracker lost it): no new crops
                if (!person)
                {
                    string prior = StationaryTwin(j, e);
                    if (prior != null) { Db.TouchTrack(prior, j.Cam, j.Deployment, j.Label, j.TrackStart, j.Utc, j.Zones); Linked++; continue; }
                }
                var hist = Attributes.Histograms(j.Px, j.W, j.H, j.Kp, person);
                string upper, lower = null; double hat = 0, bag = 0;
                double share;
                var attrs = new Dictionary<string, object>();
                if (person)
                {
                    upper = Attributes.Colours[Combine(hist, 1, PromptBank.Relative(Prompts.Upper, e), out share)];
                    attrs["upperShare"] = Math.Round(share, 3);
                    lower = Attributes.Colours[Combine(hist, 2, PromptBank.Relative(Prompts.Lower, e), out share)];
                    attrs["lowerShare"] = Math.Round(share, 3);
                    hat = Prompts.HatScore(e);
                    bag = Prompts.BagScore(e);
                    if (j.BagNear) bag = Math.Max(bag, 0.8);
                    attrs["posed"] = j.Kp != null;
                }
                else upper = Attributes.Colours[Combine(hist, 1, PromptBank.Relative(Prompts.Vehicle, e), out share)];
                attrs["upper"] = upper; attrs["lower"] = lower; attrs["hat"] = Math.Round(hat, 3); attrs["bag"] = Math.Round(bag, 3); attrs["bagSeen"] = j.BagNear;
                // the thumbnail: the crop as it was analysed, no taller than 256 px
                byte[] jpg = Thumb(j.Px, j.W, j.H, 256, out int tw, out int th);
                string rel = Path.Combine(SafeName(j.Cam), DateTimeOffset.FromUnixTimeMilliseconds(j.Utc).UtcDateTime.ToString("yyyyMMddHH", CultureInfo.InvariantCulture), j.Id + ".jpg");
                string full = Path.Combine(CropDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(full));
                File.WriteAllBytes(full, jpg);
                var row = new Dictionary<string, object> {
                    { "id", j.Id }, { "track", j.Track }, { "camera", j.Cam }, { "deployment", j.Deployment }, { "label", j.Label }, { "utc", j.Utc }, { "path", rel.Replace('\\', '/') },
                    { "w", tw }, { "h", th }, { "box", Json.Serialize(new List<object> { Math.Round(j.Box.X1, 4), Math.Round(j.Box.Y1, 4), Math.Round(j.Box.X2, 4), Math.Round(j.Box.Y2, 4) }) },
                    { "quality", j.Quality }, { "upper", upper }, { "lower", lower }, { "hat", Math.Round(hat, 3) }, { "bag", Math.Round(bag, 3) }, { "attrs", Json.Serialize(attrs) },
                    { "hist", VecIndex.HistBytes(hist) }, { "embedding", SearchDb.F16(e) }, { "reid", reids == null ? null : SearchDb.F16(reids[i]) }, { "bytes", jpg.Length } };
                Db.InsertCrop(row);
                Db.TouchTrack(j.Track, j.Cam, j.Deployment, j.Label, j.TrackStart, j.Utc, j.Zones);
                Index.Add(new VecIndex.Entry { Id = j.Id, Track = j.Track, Camera = j.Cam, Deployment = j.Deployment, Label = j.Label, Utc = j.Utc, Upper = upper, Lower = lower,
                    Hat = hat, Bag = bag, Emb = HalfOf(e), ReId = reids == null || reids[i] == null ? null : HalfOf(reids[i]), Hist = hist, Box = j.Box, HasBox = true });
                if (j.ReplaceId != null) DeleteCrop(j.ReplaceId);
                Stored++; Bytes += jpg.Length;
                lock (storedTimes) { storedTimes.Enqueue(j.Utc); while (storedTimes.Count > 0 && j.Utc - storedTimes.Peek() > 60000) storedTimes.Dequeue(); }
                var crops = Index.OfTrack(j.Track);
                Db.SetTrackExtras(j.Track, j.Deployment, TrackAttrs(crops));
            }
        }

        // Stationary vehicles: a new vehicle track whose first crop shows the same thing (SigLIP cosine >= 0.9) in the same
        // place (box IoU >= 0.7) on the same camera as a track seen within the last searchStationaryHours (default 24;
        // 0 turns this off) is that track again: it is linked (the earlier track's end moves on) and stores no crops.
        // Decided once per track, on its first crop; a track that already has crops of its own stays itself.
        public long Linked;
        readonly Dictionary<string, string> twinOf = new Dictionary<string, string>(StringComparer.Ordinal);
        internal const double TwinSim = 0.9, TwinIou = 0.7;

        string StationaryTwin(CropJob j, float[] e)
        {
            lock (twinOf) { string known; if (twinOf.TryGetValue(j.Track, out known)) return known == "" ? null : known; }
            string twin = null;
            double hours = 24; double hv;
            if (double.TryParse(Cfg("searchStationaryHours"), NumberStyles.Float, CultureInfo.InvariantCulture, out hv) && hv >= 0) hours = hv;
            if (hours > 0 && Index.OfTrack(j.Track).Count == 0)
            {
                long since = j.Utc - (long)(hours * 3600000);
                var best = new Dictionary<string, double>(StringComparer.Ordinal);   // earlier track -> best cosine
                foreach (var x in Index.All())
                {
                    if (!x.HasBox || x.Camera != j.Cam || x.Label != j.Label || x.Track == j.Track || x.Track == null) continue;
                    if (Box.IoU(x.Box, j.Box) < TwinIou) continue;
                    double sim = VecIndex.Dot(x.Emb, e);
                    double had; if (sim >= TwinSim && (!best.TryGetValue(x.Track, out had) || sim > had)) best[x.Track] = sim;
                }
                foreach (var kv in best.OrderByDescending(kv => kv.Value))
                {
                    long end = Db.TrackEnd(kv.Key);
                    if (end >= since) { twin = kv.Key; break; }
                }
            }
            lock (twinOf)
            {
                if (twinOf.Count > 20000) twinOf.Clear();
                twinOf[j.Track] = twin ?? "";
            }
            return twin;
        }

        // The colour of a region: 60% its histogram, 40% SigLIP's opinion among the colours. SigLIP sees the whole crop,
        // so "red pants" scores high for a person in a red top and blue jeans: its vote only counts for colours the
        // region's own pixels show (full weight from a 10% share), so a colour can't leak from the top to the legs.
        internal static int Combine(float[] hist, int region, double[] zs, out double share)
        {
            int best = 0; double bestV = -1; share = 0;
            for (int i = 0; i < Attributes.Bins; i++)
            {
                double h = hist[region * Attributes.Bins + i];
                double v = 0.6 * h + 0.4 * zs[i] * Math.Min(1, h / 0.10);
                if (v > bestV) { bestV = v; best = i; share = hist[region * Attributes.Bins + i]; }
            }
            return best;
        }

        static Half[] HalfOf(float[] f) { var h = new Half[f.Length]; for (int i = 0; i < f.Length; i++) h[i] = (Half)f[i]; return h; }
        static string SafeName(string s) { return Regex.Replace(s ?? "camera", @"[^A-Za-z0-9_.-]", "_"); }

        static byte[] Thumb(byte[] px, int w, int h, int maxH, out int tw, out int th)
        {
            if (h <= maxH) { tw = w; th = h; return Jpeg.Encode(px, w, h, 82); }
            double s = (double)h / maxH;
            th = maxH; tw = Math.Max(8, (int)Math.Round(w / s));
            var o = new byte[tw * th * 3];
            for (int y = 0; y < th; y++)
                for (int x = 0; x < tw; x++)
                {
                    // box filter over the source pixels this one covers
                    int sx0 = (int)(x * s), sx1 = Math.Max(sx0 + 1, Math.Min(w, (int)((x + 1) * s))), sy0 = (int)(y * s), sy1 = Math.Max(sy0 + 1, Math.Min(h, (int)((y + 1) * s)));
                    int b = 0, g = 0, r = 0, n = 0;
                    for (int yy = sy0; yy < sy1; yy++) for (int xx = sx0; xx < sx1; xx++) { int k = (yy * w + xx) * 3; b += px[k]; g += px[k + 1]; r += px[k + 2]; n++; }
                    int d = (y * tw + x) * 3; o[d] = (byte)(b / n); o[d + 1] = (byte)(g / n); o[d + 2] = (byte)(r / n);
                }
            return Jpeg.Encode(o, tw, th, 82);
        }

        void DeleteCrop(string id)
        {
            var c = Db.Crop(id);
            if (c != null && c["path"] is string p) TryDelete(Path.Combine(CropDir, p));
            Db.DeleteCrop(id);
            Index.Remove(id);
            Deleted++;
        }

        static void TryDelete(string f) { try { if (File.Exists(f)) File.Delete(f); } catch { } }

        // ---- deployment policy (the NVR's), cached per camera
        class PolicyEntry { public DeploymentPolicy P; public long FetchedUtc, OkUtc; public bool Wanted; }
        readonly Dictionary<string, PolicyEntry> policies = new Dictionary<string, PolicyEntry>(StringComparer.OrdinalIgnoreCase);
        readonly AutoResetEvent policyWake = new AutoResetEvent(false);
        public const long PolicyTtlMs = 60000, PolicyStaleMs = 5 * 60000;

        // never blocks: the cached policy (null without an NVR or deployment), refreshed in the background
        public DeploymentPolicy PolicyCached(string cam)
        {
            long now = Crypto.NowMs();
            lock (policies)
            {
                PolicyEntry e;
                if (!policies.TryGetValue(cam, out e)) { policies[cam] = e = new PolicyEntry { Wanted = true }; policyWake.Set(); return null; }
                if (now - e.FetchedUtc > PolicyTtlMs && !e.Wanted) { e.Wanted = true; policyWake.Set(); }
                return now - e.OkUtc > PolicyStaleMs ? null : e.P;
            }
        }

        // asks the NVR now (a search wants the newest policy)
        public DeploymentPolicy PolicyFresh(string cam)
        {
            Fetch(cam);
            return PolicyCached(cam);
        }

        void PolicyLoop()
        {
            while (running)
            {
                policyWake.WaitOne(1000);
                List<string> want;
                lock (policies) want = policies.Where(kv => kv.Value.Wanted).Select(kv => kv.Key).ToList();
                foreach (var cam in want) { try { Fetch(cam); } catch (Exception e) { host.Log("search: policy " + cam + ": " + e.Message); } }
            }
        }

        void Fetch(string cam)
        {
            var nvr = host.S.Peers.OfKind("nvr");
            long now = Crypto.NowMs();
            DeploymentPolicy p = null; bool ok = false;
            if (nvr != null)
            {
                var r = Svc.Call(nvr, host.S.Peers.MyId, "GET", "/api/svc/deployment-policy?camera=" + Uri.EscapeDataString(cam) + "&utc=" + (now + nvr.ClockOffsetMs), null, 6000);
                var d = Svc.JsonOf(r);
                if (r.Ok && d != null)
                {
                    ok = true;
                    p = DeploymentPolicy.FromNvr(d.ContainsKey("deployment") ? d["deployment"] as Dictionary<string, object> : null, nvr.ClockOffsetMs);
                }
            }
            if (p != null) NoteDeployment(p);
            lock (policies)
            {
                PolicyEntry e;
                if (!policies.TryGetValue(cam, out e)) policies[cam] = e = new PolicyEntry();
                e.FetchedUtc = now; e.Wanted = false;
                if (ok || nvr == null) { e.P = p; e.OkUtc = now; }
            }
        }

        // a deployment as the NVR described it: stored, and a change of its face mode is audited
        void NoteDeployment(DeploymentPolicy p)
        {
            var old = DeploymentPolicy.FromRow(Db.Deployment(p.Id));
            Db.SaveDeployment(p.ToDict());
            if (old == null || old.FaceMode != p.FaceMode || old.FaceBasis != p.FaceBasis || old.ReidAllowed != p.ReidAllowed || old.Jurisdiction != p.Jurisdiction || old.FaceAck != p.FaceAck || old.IsGovernment != p.IsGovernment || old.FaceRef != p.FaceRef)
                Audit("system", old == null ? "search.deployment.seen" : "search.face.mode", new Dictionary<string, object> {
                    { "deployment", DepJson(p.Id) }, { "name", p.Name }, { "faceMode", p.FaceMode }, { "previousFaceMode", old == null ? null : old.FaceMode },
                    { "faceBasis", p.FaceBasis }, { "faceRef", p.FaceRef }, { "reidAllowed", p.ReidAllowed }, { "government", p.IsGovernment },
                    { "jurisdiction", p.Jurisdiction }, { "faceAck", p.FaceAck } });
        }

        public DeploymentPolicy DeploymentById(string id) { return id == null ? null : DeploymentPolicy.FromRow(Db.Deployment(id)); }

        // deployment ids are numbers on the NVR: keep them numbers in audit details (the NVR's report counts by them)
        public static object DepJson(string id) { long v; return id != null && long.TryParse(id, out v) ? (object)v : id; }

        // ---- audit: kept here and copied to the NVR
        public void Audit(string user, string action, Dictionary<string, object> detail)
        {
            try { Db.Audit(user, action, detail); } catch (Exception e) { host.Log("search: audit: " + e.Message); }
        }

        bool SendAudit()
        {
            var nvr = host.S.Peers.OfKind("nvr");
            if (nvr == null) return true;
            foreach (var r in Db.UnsentAudit(50))
            {
                var detail = new Dictionary<string, object>();
                try { if (r["detail_json"] is string s && s.Length > 0) detail = Json.Deserialize<Dictionary<string, object>>(s); } catch { }
                detail["from"] = "CamWall AI"; detail["aiAuditId"] = r["id"];
                long utc = Convert.ToInt64(r["utc"]) + nvr.ClockOffsetMs;
                var entry = new Dictionary<string, object> { { "utc", utc }, { "user", r["user"] }, { "action", r["action"] }, { "detail", detail } };
                var res = Svc.Call(nvr, host.S.Peers.MyId, "POST", "/api/svc/audit", entry, 10000);
                if (!res.Ok) return false;
                var d = Svc.JsonOf(res);
                if (d != null && AddonServer.Str(d, "stored") == "0")
                {
                    res = Svc.Call(nvr, host.S.Peers.MyId, "POST", "/api/svc/audit", new Dictionary<string, object> { { "entries", new List<object> { entry } } }, 10000);
                    if (!res.Ok) return false;
                }
                Db.MarkAuditSent(Convert.ToInt64(r["id"]));
            }
            return true;
        }

        // ---- housekeeping: retention without an NVR (24 h), the backstop with one, face searches after 48 h, audit
        void Housekeeping()
        {
            long lastPrune = 0, lastAudit = 0, lastExpire = 0;
            while (running)
            {
                try
                {
                    long now = Crypto.NowMs();
                    if (Db != null && Ready && now - lastExpire > 15000) { lastExpire = now; Faces.Expire(); }   // face profiles after 48 hours
                    if (Db != null && now - lastAudit > 5000) { lastAudit = now; if (!SendAudit()) lastAudit = now + 55000; }
                    if (Db != null && now - lastPrune > 10 * 60000)
                    {
                        lastPrune = now;
                        Db.PruneFaceSearches();
                        bool nvr = host.S.Peers.OfKind("nvr") != null;
                        double keepDays; if (!double.TryParse(Cfg("searchKeepDays"), NumberStyles.Float, CultureInfo.InvariantCulture, out keepDays)) keepDays = 31;
                        long cut = nvr ? now - (long)(keepDays * 86400000) : now - 24L * 3600 * 1000;
                        int n = 0;
                        for (int guard = 0; guard < 50; guard++)
                        {
                            var old = Db.CropsBefore(cut, false);
                            if (old.Count == 0) break;
                            foreach (var c in old) { if (c["path"] is string p) TryDelete(Path.Combine(CropDir, p)); Index.Remove((string)c["id"]); }
                            Db.DeleteSpan(null, 0, cut, null);
                            n += old.Count;
                        }
                        int f = Db.DeleteFacesBefore(cut);
                        if (n > 0 || f > 0) host.Log("search: " + n + " crop(s) and " + f + " face(s) older than " + (nvr ? keepDays + " days" : "24 hours (no NVR)") + " deleted");
                        CleanEmptyDirs();
                    }
                }
                catch (Exception e) { host.Log("search: housekeeping: " + e.Message); }
                for (int i = 0; i < 10 && running; i++) Thread.Sleep(500);
            }
        }

        void CleanEmptyDirs()
        {
            try
            {
                foreach (var cam in Directory.GetDirectories(CropDir))
                    foreach (var hour in Directory.GetDirectories(cam))
                        if (Directory.GetFileSystemEntries(hour).Length == 0 && Directory.GetLastWriteTimeUtc(hour) < DateTime.UtcNow.AddHours(-2)) Directory.Delete(hour);
            }
            catch { }
        }

        // ---- retention from the NVR: POST /api/svc/retention
        public Dictionary<string, object> Retention(Peer caller, Dictionary<string, object> b)
        {
            if (caller.Kind != "nvr") return AddonServer.Err("only the NVR sends retention deletes");
            // the NVR batches: {deletions:[{camera, fromUtc, toUtc, reason} | {camera, beforeUtc, reason}, ...]}
            if (b != null && b.ContainsKey("deletions") && b["deletions"] is List<object>)
            {
                long sc = 0, sf = 0, st = 0;
                foreach (var o in (List<object>)b["deletions"])
                {
                    var one = o as Dictionary<string, object>;
                    if (one == null) continue;
                    var r = Retention(caller, one);
                    var del = r.ContainsKey("deleted") ? r["deleted"] as Dictionary<string, object> : null;
                    if (del == null) continue;
                    sc += Convert.ToInt64(del["crops"], CultureInfo.InvariantCulture); sf += Convert.ToInt64(del["faces"], CultureInfo.InvariantCulture); st += Convert.ToInt64(del["tracks"], CultureInfo.InvariantCulture);
                }
                return new Dictionary<string, object> { { "ok", true }, { "deleted", new Dictionary<string, object> { { "crops", sc }, { "faces", sf }, { "tracks", st } } } };
            }
            string cam = AddonServer.Str(b, "camera"), dep = AddonServer.Str(b, "deployment");
            if (cam == "" || cam == "*") cam = null;
            Func<string, long> t = k => { long v; return long.TryParse(AddonServer.Str(b, k), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v - caller.ClockOffsetMs : long.MinValue; };
            long from, to;
            long before = t("beforeUtc"), f0 = t("fromUtc"), t0 = t("toUtc");
            if (dep != null) { from = 0; to = 0; }
            else if (before != long.MinValue) { from = 0; to = before; }
            else if (f0 != long.MinValue && t0 != long.MinValue && t0 > f0) { from = f0; to = t0; }
            else return AddonServer.Err("camera with beforeUtc, or fromUtc and toUtc, or deployment, is needed");
            var files = Db.CropsIn(cam, from, to, dep);
            foreach (var c in files) { if (c["path"] is string p) TryDelete(Path.Combine(CropDir, p)); Index.Remove((string)c["id"]); }
            var (nc, nf, nt) = Db.DeleteSpan(cam, from, to, dep);
            Faces.Forget(cam, from, to, dep);
            var det = new Dictionary<string, object> { { "camera", cam }, { "fromUtc", from }, { "toUtc", to }, { "deployment", DepJson(dep) }, { "crops", nc }, { "faces", nf }, { "tracks", nt } };
            Audit("system", "search.retention", det);
            host.Log("search: retention from the NVR (" + (dep != null ? "deployment " + dep : (cam ?? "all cameras") + " " + from + ".." + to) + "): " + nc + " crop(s), " + nf + " face(s), " + nt + " track(s) deleted");
            return new Dictionary<string, object> { { "ok", true }, { "deleted", new Dictionary<string, object> { { "crops", nc }, { "faces", nf }, { "tracks", nt } } } };
        }

        // ---- web
        readonly Dictionary<string, long> usedTokens = new Dictionary<string, long>();

        // /search.html and /search.js, the ?t= sign-on. true when handled.
        public bool Page(WebContext ctx, Action<WebContext, string, string> sendFile)
        {
            string path = ctx.Request.Path;
            if (path == "/search.js") { sendFile(ctx, "search.js", "text/javascript; charset=utf-8"); return true; }
            if (path != "/search.html") return false;
            string t = ctx.Request.QueryString["t"];
            if (!string.IsNullOrEmpty(t))
            {
                Dictionary<string, object> claims = null;
                foreach (var p in host.S.Peers.All()) if (p.Kind == "nvr" || p.Kind == "camwall") { claims = SignOn.Check(p, t); if (claims != null) break; }
                string nonce = AddonServer.Str(claims, "n") ?? "";
                bool fresh = false;
                lock (usedTokens)
                {
                    long now = Crypto.NowMs();
                    foreach (var k in usedTokens.Where(kv => kv.Value < now).Select(kv => kv.Key).ToList()) usedTokens.Remove(k);
                    if (claims != null && (nonce.Length == 0 || !usedTokens.ContainsKey(nonce))) { fresh = true; if (nonce.Length > 0) usedTokens[nonce] = now + 10 * 60000; }
                }
                if (claims != null && fresh)
                {
                    var s = new Session { User = AddonServer.Str(claims, "u"), Role = AddonServer.Str(claims, "r") };
                    object pl; if (claims.TryGetValue("p", out pl) && pl is List<object>) foreach (var x in (List<object>)pl) s.Perms.Add(Convert.ToString(x, CultureInfo.InvariantCulture));
                    host.S.SignIn(ctx, s);
                }
                var q = new List<string>();
                foreach (string k in ctx.Request.QueryString.Keys) if (k != null && k != "t") q.Add(Uri.EscapeDataString(k) + "=" + Uri.EscapeDataString(ctx.Request.QueryString[k] ?? ""));
                ctx.Response.Redirect("/search.html" + (q.Count > 0 ? "?" + string.Join("&", q) : ""));
                host.S.Bytes2(ctx, 302, "text/plain", new byte[0]);
                return true;
            }
            sendFile(ctx, "search.html", "text/html; charset=utf-8");
            return true;
        }

        static bool Viewer(Session s) { return string.Equals(s.Role, "viewer", StringComparison.OrdinalIgnoreCase); }
        public static bool CanFace(Session s) { return s != null && !Viewer(s) && s.Can("face_search"); }

        public bool Route(WebContext ctx, Session s, string path, bool post)
        {
            if (path == "/api/search/meta") { host.S.Json200(ctx, Meta(s, ctx.Request.QueryString["camera"])); return true; }
            if (path.StartsWith("/api/search/face")) return Faces.Route(ctx, s, path, post);
            if (path == "/api/search/audit")
            {
                if (!s.Admin) { host.S.WriteJson(ctx, 403, AddonServer.Err("Only an admin reads the search audit log.")); return true; }
                host.S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "audit", Db.AuditRows(500) } }); return true;
            }
            if (!s.Can("view_recordings")) { host.S.WriteJson(ctx, 403, AddonServer.Err("You need the view recordings permission to search.")); return true; }
            if (!Ready) { host.S.WriteJson(ctx, 503, AddonServer.Err("Search is not available: " + Note)); return true; }
            switch (path)
            {
                case "/api/search":
                    {
                        if (post) { host.S.Json200(ctx, TextSearch(s, host.S.Parse(host.S.ReadBody(ctx)))); return true; }
                        // GET ?q=...&camera=&deployment=&from=&to=&limit=&upper=&lower=&label=&hat=&bag= (the same search)
                        var qs = ctx.Request.QueryString;
                        if (string.IsNullOrEmpty(qs["q"]) && string.IsNullOrEmpty(qs["camera"]) && string.IsNullOrEmpty(qs["label"]) && string.IsNullOrEmpty(qs["upper"]) && string.IsNullOrEmpty(qs["lower"]))
                        {
                            ctx.Response.SetHeader("Allow", "GET, POST");
                            host.S.WriteJson(ctx, 405, AddonServer.Err("Search with POST /api/search {\"q\": \"...\"} or GET /api/search?q=..."));
                            return true;
                        }
                        var b = new Dictionary<string, object>();
                        foreach (var k in new[] { "q", "camera", "deployment", "from", "to", "limit" }) if (!string.IsNullOrEmpty(qs[k])) b[k] = qs[k];
                        var at = new Dictionary<string, object>();
                        foreach (var k in new[] { "upper", "lower", "label" }) if (!string.IsNullOrEmpty(qs[k])) at[k] = qs[k];
                        foreach (var k in new[] { "hat", "bag" }) if (!string.IsNullOrEmpty(qs[k])) at[k] = qs[k] == "true" || qs[k] == "1";
                        if (at.Count > 0) b["attrs"] = at;
                        host.S.Json200(ctx, TextSearch(s, b));
                        return true;
                    }
                case "/api/search/reid": { var r = ReIdSearch(s, host.S.Parse(host.S.ReadBody(ctx))); host.S.WriteJson(ctx, r.ContainsKey("ok") && (bool)r["ok"] ? 200 : 400, r); return true; }
                case "/api/search/track": host.S.Json200(ctx, TrackDetail(ctx.Request.QueryString["id"])); return true;
                case "/api/search/crop":
                    {
                        var c = Db.Crop(ctx.Request.QueryString["id"]);
                        string f = c == null ? null : Path.Combine(CropDir, (string)c["path"]);
                        if (f == null || !File.Exists(f)) { host.S.WriteJson(ctx, 404, AddonServer.Err("no such crop (deleted by retention?)")); return true; }
                        ctx.Response.SetHeader("Cache-Control", "private, max-age=3600");
                        host.S.Bytes2(ctx, 200, "image/jpeg", File.ReadAllBytes(f));
                        return true;
                    }
            }
            host.S.WriteJson(ctx, 404, AddonServer.Err("unknown: " + path));
            return true;
        }

        Dictionary<string, object> Meta(Session s, string cam)
        {
            var cams = new List<object>();
            foreach (Dictionary<string, object> c in host.AnalysedCameras())
            {
                string id = (string)c["id"];
                var p = PolicyCached(id);
                var zones = host.ProfileOf(id).Zones.Where(z => z.Kind != "mask").Select(z => z.Name).Where(n => !string.IsNullOrEmpty(n)).ToList();
                cams.Add(new Dictionary<string, object> { { "id", id }, { "name", c["name"] }, { "zones", zones }, { "deployment", p == null ? null : p.ToDict() } });
            }
            var nvr = host.S.Peers.OfKind("nvr");
            var deps = Db.Deployments().Select(r => (object)DeploymentPolicy.FromRow(r).ToDict()).ToList();
            var st = Db.Stats();
            return new Dictionary<string, object> {
                { "ok", true }, { "user", s.User }, { "role", s.Role }, { "canSearch", s.Can("view_recordings") }, { "canFace", CanFace(s) }, { "admin", s.Admin },
                { "ready", Ready }, { "models", Note }, { "reid", ReIdNote }, { "reidModel", ReId != null }, { "nvr", nvr != null }, { "nvrName", nvr == null ? null : nvr.Name },
                { "cameras", cams }, { "deployments", deps }, { "colours", Attributes.Colours }, { "stats", st }, { "faceThreshold", host.Watch.Threshold },
                { "limits", "Results are ranked suggestions for a person to check. Colours shift under night lighting and infrared; small or distant people may have no usable crop." +
                            (nvr == null ? " Without an NVR, crops are kept 24 hours and there is no face search or re-identification." : "") } };
        }

        public Dictionary<string, object> Status()
        {
            var d = new Dictionary<string, object> { { "ready", Ready }, { "models", Note }, { "reid", ReIdNote }, { "indexed", Index.Count } };
            lock (storedTimes)
            {
                d["cropsPerMin"] = storedTimes.Count; d["msPerCrop"] = Math.Round(msPerCrop, 1); d["msEmbed"] = Math.Round(msEmbed, 1); d["msReId"] = Math.Round(msReId, 1);
                d["load"] = Math.Round(load * 100, 1);
            }
            int q; lock (jobs) q = jobs.Count;
            d["queued"] = q; d["stored"] = Stored; d["stationaryLinked"] = Linked; d["replacedDeleted"] = Deleted; d["errors"] = Errors; d["lastError"] = LastError; d["bytesWritten"] = Bytes;
            d["offered"] = Selector.Offered; d["accepted"] = Selector.Accepted; d["skippedMaskOrDoor"] = Selector.SkippedMask; d["skippedSmall"] = Selector.SkippedSmall;
            d["pausedOverload"] = Selector.Paused; d["queueFull"] = Selector.QueueFull; d["capPerFrame"] = Selector.CapPerFrame;
            if (Faces != null) d["faces"] = Faces.Status();
            return d;
        }

        // ---- text and attribute search
        Dictionary<string, object> TextSearch(Session s, Dictionary<string, object> b)
        {
            var sw = Stopwatch.StartNew();
            string q = (AddonServer.Str(b, "q") ?? "").Trim();
            if (q.Length > 300) q = q.Substring(0, 300);
            var camList = host.AnalysedCameras().Cast<Dictionary<string, object>>().Select(c => ((string)c["id"], (string)c["name"])).ToList();
            var zoneNames = new List<string>();
            foreach (var c in camList) foreach (var z in host.ProfileOf(c.Item1).Zones) if (z.Kind != "mask" && !string.IsNullOrEmpty(z.Name) && !zoneNames.Contains(z.Name)) zoneNames.Add(z.Name);
            var pq = QueryParser.Parse(q, DateTime.Now, camList, zoneNames);
            // explicit filters from the page's chips and pickers win over words in the text
            string cam = AddonServer.Str(b, "camera"), dep = AddonServer.Str(b, "deployment");
            if (!string.IsNullOrEmpty(cam)) pq.Cameras = new List<string> { cam };
            long v;
            if (long.TryParse(AddonServer.Str(b, "from"), out v) && v > 0) pq.From = v;
            if (long.TryParse(AddonServer.Str(b, "to"), out v) && v > 0) pq.To = v;
            var a = b.ContainsKey("attrs") ? b["attrs"] as Dictionary<string, object> : null;
            if (a != null)
            {
                if (!string.IsNullOrEmpty(AddonServer.Str(a, "upper"))) pq.Upper = AddonServer.Str(a, "upper");
                if (!string.IsNullOrEmpty(AddonServer.Str(a, "lower"))) pq.Lower = AddonServer.Str(a, "lower");
                if (!string.IsNullOrEmpty(AddonServer.Str(a, "label"))) pq.Label = AddonServer.Str(a, "label");
                if (a.ContainsKey("hat") && a["hat"] is bool) pq.Hat = (bool)a["hat"];
                if (a.ContainsKey("bag") && a["bag"] is bool) pq.Bag = (bool)a["bag"];
            }
            int limit = 60; if (int.TryParse(AddonServer.Str(b, "limit"), out int lim)) limit = Math.Max(1, Math.Min(200, lim));

            // candidates: time, camera, deployment, label, zone
            HashSet<string> zoneTracks = null;
            if (pq.Zones.Count > 0)
            {
                zoneTracks = new HashSet<string>();
                foreach (var z in pq.Zones) foreach (var r in Db.Query("SELECT id FROM tracks WHERE ',' || zones || ',' LIKE $z", "$z", "%," + z + ",%")) zoneTracks.Add((string)r["id"]);
            }
            string label = pq.Label ?? "person";
            var cands = Index.All().Where(e => e.Utc >= pq.From && e.Utc < pq.To && (pq.Cameras.Count == 0 || pq.Cameras.Contains(e.Camera, StringComparer.OrdinalIgnoreCase))
                && (dep == null || e.Deployment == dep) && (label == "any" || e.Label == label) && (zoneTracks == null || zoneTracks.Contains(e.Track))).ToList();
            int total = cands.Count;
            float[] te = null;
            long embedMs = 0;
            if (pq.Text.Length > 0)
            {
                var t0 = Stopwatch.StartNew();
                te = Clip.EmbedText(pq.Prompt);
                embedMs = t0.ElapsedMilliseconds;
            }
            var t1 = Stopwatch.StartNew();
            double[] sims = te == null ? null : VecIndex.Scores(cands, te, false);
            long scanMs = t1.ElapsedMilliseconds;
            int narrowed;
            var scored = Rank(cands, sims, pq, limit, out narrowed);
            // group by track: its best crop
            var byTrack = new Dictionary<string, (VecIndex.Entry e, double score, double sim, int n)>();
            foreach (var x in scored)
            {
                (VecIndex.Entry e, double score, double sim, int n) have;
                if (!byTrack.TryGetValue(x.e.Track, out have)) byTrack[x.e.Track] = (x.e, x.score, x.sim, 1);
                else byTrack[x.e.Track] = x.score > have.score ? (x.e, x.score, x.sim, have.n + 1) : (have.e, have.score, have.sim, have.n + 1);
            }
            var ranked = byTrack.Values.OrderByDescending(x => x.score).Take(limit).ToList();
            var results = new List<object>();
            foreach (var x in ranked) results.Add(ResultOf(x.e, x.score, x.sim, x.n));
            long took = sw.ElapsedMilliseconds;
            Audit(s.User, "search.text", new Dictionary<string, object> { { "query", q }, { "parsed", pq.Summary() }, { "results", results.Count }, { "deployment", DepJson(dep) }, { "camera", cam } });
            return new Dictionary<string, object> {
                { "ok", true }, { "query", q }, { "parsed", pq.ToDict() }, { "results", results }, { "candidates", total }, { "afterAttributes", narrowed },
                { "tracks", byTrack.Count }, { "tookMs", took }, { "embedMs", embedMs }, { "scanMs", scanMs } };
        }

        // Attribute narrowing and scoring. Drops crops that clearly lack a colour asked for (no share of it in the region
        // and not its named colour) or clearly have no hat when one is asked for, except the tracks SigLIP ranks highest
        // for the text: the attributes are guesses, and the text similarity often knows better (a teal top whose
        // pixels counted as blue). Colours near the attribute colours ("teal", "navy") and carried things ("backpack")
        // only add to the score. sims: each candidate's SigLIP similarity to the text, or null without text.
        public static List<(VecIndex.Entry e, double score, double sim)> Rank(List<VecIndex.Entry> cands, double[] sims, ParsedQuery pq, int limit, out int narrowed)
        {
            double keep = double.MaxValue;
            if (sims != null && cands.Count > 0)
            {
                var best = new Dictionary<string, double>(StringComparer.Ordinal);
                for (int i = 0; i < cands.Count; i++) { double b; string k = cands[i].Track ?? cands[i].Id; if (!best.TryGetValue(k, out b) || sims[i] > b) best[k] = sims[i]; }
                var top = best.Values.OrderByDescending(x => x).ToList();
                keep = top[Math.Min(Math.Max(5, limit / 4), top.Count) - 1];
            }
            var scored = new List<(VecIndex.Entry e, double score, double sim)>();
            narrowed = 0;
            for (int i = 0; i < cands.Count; i++)
            {
                var e = cands[i];
                double sim = sims == null ? 0 : sims[i];
                bool pass = HasColour(e, 1, pq.Upper) && HasColour(e, 2, pq.Lower) && (pq.Hat != true || e.Hat >= 0.25);
                if (!pass && sim < keep) continue;
                narrowed++;
                double bonus = 0;
                if (pq.Upper != null) bonus += ColourBonus(e, 1, pq.Upper);
                if (pq.Lower != null) bonus += ColourBonus(e, 2, pq.Lower);
                if (pq.UpperNear.Count > 0) bonus += 0.6 * pq.UpperNear.Max(c => ColourBonus(e, 1, c));
                if (pq.LowerNear.Count > 0) bonus += 0.6 * pq.LowerNear.Max(c => ColourBonus(e, 2, c));
                if (pq.Hat != null) bonus += 0.03 * (pq.Hat == true ? e.Hat - 0.5 : 0.5 - e.Hat) * 2;
                // the bag score is a weak guess (a jacket's shape passes for a backpack): a light touch; the text
                // similarity does the ranking
                if (pq.Bag != null) bonus += 0.005 * (pq.Bag == true ? e.Bag - 0.5 : 0.5 - e.Bag) * 2;
                scored.Add((e, sim + bonus, sim));
            }
            return scored;
        }

        static bool HasColour(VecIndex.Entry e, int region, string c)
        {
            if (c == null) return true;
            if ((region == 1 ? e.Upper : e.Lower) == c) return true;
            int ci = Array.IndexOf(Attributes.Colours, c);
            return ci < 0 || e.Hist == null || e.Hist[region * Attributes.Bins + ci] >= 0.06;
        }

        static double ColourBonus(VecIndex.Entry e, int region, string c)
        {
            int ci = Array.IndexOf(Attributes.Colours, c);
            double share = ci < 0 || e.Hist == null ? 0 : e.Hist[region * Attributes.Bins + ci];
            return ((region == 1 ? e.Upper : e.Lower) == c ? 0.02 : 0) + 0.03 * Math.Min(1, share * 2);
        }

        Dictionary<string, object> ResultOf(VecIndex.Entry e, double score, double sim, int n)
        {
            var tr = Db.Track(e.Track);
            long start = tr != null && tr["start_utc"] != null ? Convert.ToInt64(tr["start_utc"]) : e.Utc, end = tr != null && tr["end_utc"] != null ? Convert.ToInt64(tr["end_utc"]) : e.Utc;
            var dp = DeploymentById(e.Deployment);
            return new Dictionary<string, object> {
                { "track", e.Track }, { "camera", e.Camera }, { "cameraName", host.CameraName(e.Camera) }, { "label", e.Label }, { "utc", e.Utc }, { "startUtc", start }, { "endUtc", end },
                { "score", Math.Round(score, 4) }, { "similarity", Math.Round(sim, 4) }, { "crop", e.Id }, { "cropUrl", "/api/search/crop?id=" + e.Id }, { "crops", n },
                { "attributes", new Dictionary<string, object> { { "upper", e.Upper }, { "lower", e.Lower }, { "hat", Math.Round(e.Hat, 2) }, { "bag", Math.Round(e.Bag, 2) } } },
                { "deployment", e.Deployment }, { "reidAllowed", dp != null && dp.ReidAllowed }, { "clipUrl", ClipUrl(e.Camera, e.Utc) } };
        }

        // the NVR's player at that camera and moment (3 s before), on the NVR's viewer address and clock
        public string ClipUrl(string cam, long utc)
        {
            var nvr = host.S.Peers.OfKind("nvr");
            if (nvr == null) return null;
            string bas = (string.IsNullOrEmpty(nvr.ViewerUrl) ? nvr.ServiceUrl : nvr.ViewerUrl).TrimEnd('/');
            return bas + "/?cam=" + Uri.EscapeDataString(cam) + "&utc=" + (utc + nvr.ClockOffsetMs - 3000).ToString(CultureInfo.InvariantCulture);
        }

        Dictionary<string, object> TrackDetail(string id)
        {
            var tr = Db.Track(id);
            if (tr == null) return AddonServer.Err("no such track");
            var crops = Db.CropsOfTrack(id).Select(c => (object)new Dictionary<string, object> {
                { "id", c["id"] }, { "utc", c["utc"] }, { "url", "/api/search/crop?id=" + c["id"] }, { "quality", c["quality"] }, { "upper", c["upper"] }, { "lower", c["lower"] },
                { "hat", c["hat"] }, { "bag", c["bag"] }, { "clipUrl", ClipUrl((string)tr["camera_id"], Convert.ToInt64(c["utc"])) } }).ToList();
            object attrs = null; try { if (tr["attributes_json"] is string js) attrs = Json.Deserialize<Dictionary<string, object>>(js); } catch { }
            return new Dictionary<string, object> { { "ok", true }, { "track", id }, { "camera", tr["camera_id"] }, { "cameraName", host.CameraName(tr["camera_id"] as string) },
                { "label", tr["label"] }, { "startUtc", tr["start_utc"] }, { "endUtc", tr["end_utc"] }, { "zones", tr["zones"] }, { "deployment", tr["deployment_id"] },
                { "attributes", attrs }, { "crops", crops } };
        }

        // ---- find this person everywhere
        Dictionary<string, object> ReIdSearch(Session s, Dictionary<string, object> b)
        {
            var sw = Stopwatch.StartNew();
            string track = AddonServer.Str(b, "track");
            var mine = Index.OfTrack(track ?? "");
            if (mine.Count == 0) return AddonServer.Err("no crops for that track");
            string dep = mine[0].Deployment;
            var dp = DeploymentById(dep);
            // the newest word from the NVR on this deployment
            var fresh = PolicyFresh(mine[0].Camera);
            if (fresh != null && fresh.Id == dep) dp = fresh;
            if (dp == null)
            {
                Audit(s.User, "search.reid.refused", new Dictionary<string, object> { { "track", track }, { "reason", "no deployment" } });
                return AddonServer.Err("Find this person everywhere works within an NVR deployment: this track was not recorded in one.");
            }
            if (!dp.ReidAllowed)
            {
                Audit(s.User, "search.reid.refused", new Dictionary<string, object> { { "track", track }, { "deployment", DepJson(dep) }, { "reason", "the deployment does not allow re-identification" } });
                return AddonServer.Err("The deployment '" + dp.Name + "' does not allow re-identification (find this person everywhere). An admin sets this on the NVR.");
            }
            bool useReid = ReId != null && mine.Any(m => m.ReId != null);
            var qReid = mine.Where(m => m.ReId != null).Select(m => VecIndex.Floats(m.ReId)).ToList();
            var qEmb = mine.Select(m => VecIndex.Floats(m.Emb)).ToList();
            var cands = Index.All().Where(e => e.Deployment == dep && e.Label == "person" && e.Track != track).ToList();
            var scores = new double[cands.Count];
            for (int i = 0; i < cands.Count; i++)
            {
                var e = cands[i];
                double best = -1;
                if (useReid) { if (e.ReId != null) foreach (var q in qReid) best = Math.Max(best, VecIndex.Dot(e.ReId, q)); }   // crops without one (older model) are skipped
                else
                {
                    // appearance: SigLIP similarity (rescaled: same person ~0.85+) and colour histograms
                    double cs = -1; foreach (var q in qEmb) cs = Math.Max(cs, VecIndex.Dot(e.Emb, q));
                    double hs = 0; foreach (var m in mine) hs = Math.Max(hs, Attributes.HistSim(m.Hist, e.Hist));
                    best = 0.7 * cs + 0.3 * hs;
                }
                scores[i] = best;
            }
            double threshold = useReid ? 0.60 : 0.80;
            double th; if (double.TryParse(AddonServer.Str(b, "threshold"), NumberStyles.Float, CultureInfo.InvariantCulture, out th) && th > 0 && th < 1) threshold = th;
            var byTrack = new Dictionary<string, (VecIndex.Entry e, double score)>();
            for (int i = 0; i < cands.Count; i++)
            {
                if (scores[i] < threshold) continue;
                (VecIndex.Entry e, double score) have;
                if (!byTrack.TryGetValue(cands[i].Track, out have) || scores[i] > have.score) byTrack[cands[i].Track] = (cands[i], scores[i]);
            }
            var top = byTrack.Values.OrderByDescending(x => x.score).Take(100).OrderBy(x => x.e.Utc).ToList();
            var sightings = top.Select(x => (object)ResultOf(x.e, x.score, x.score, 1)).ToList();
            var self = ResultOf(mine.OrderByDescending(m => m.Utc).First(), 1, 1, mine.Count);
            Audit(s.User, "search.reid", new Dictionary<string, object> { { "track", track }, { "deployment", DepJson(dep) }, { "method", useReid ? "osnet" : "appearance" }, { "results", sightings.Count } });
            return new Dictionary<string, object> { { "ok", true }, { "track", track }, { "self", self }, { "deployment", dp.ToDict() }, { "method", useReid ? "re-identification model (" + ReId.Name + ")" : "appearance (SigLIP and colours; no re-identification model installed)" },
                { "threshold", threshold }, { "sightings", sightings }, { "candidates", cands.Count }, { "tookMs", sw.ElapsedMilliseconds },
                { "note", "Possible sightings of the same person, ranked by appearance: check each one against the recording." } };
        }
    }

    // ---- the query: time words, camera and zone names, attribute words; the rest is text for SigLIP
    public class ParsedQuery
    {
        public long From = 0, To = long.MaxValue;
        public List<string> Cameras = new List<string>(), Zones = new List<string>(), Notes = new List<string>();
        public string Upper, Lower, Label, Text = "", Prompt = "";
        public List<string> UpperNear = new List<string>(), LowerNear = new List<string>();   // colours close to a word ("teal": green, blue): no filter, a bonus
        public bool? Hat, Bag;

        public Dictionary<string, object> ToDict()
        {
            return new Dictionary<string, object> { { "fromUtc", From == 0 ? (object)null : From }, { "toUtc", To == long.MaxValue ? (object)null : To }, { "cameras", Cameras }, { "zones", Zones },
                { "upper", Upper }, { "lower", Lower }, { "upperNear", UpperNear }, { "lowerNear", LowerNear }, { "hat", Hat }, { "bag", Bag }, { "label", Label }, { "text", Text }, { "prompt", Prompt }, { "notes", Notes } };
        }
        public string Summary() { return string.Join("; ", Notes); }
    }

    public static class QueryParser
    {
        // the attribute colours (a filter), and words for colours between them (a preference for the nearest ones)
        static readonly Dictionary<string, string> ColourWords = new Dictionary<string, string> {
            { "black", "black" }, { "white", "white" }, { "grey", "grey" }, { "gray", "grey" }, { "red", "red" }, { "orange", "orange" }, { "yellow", "yellow" },
            { "green", "green" }, { "blue", "blue" }, { "purple", "purple" }, { "pink", "pink" }, { "brown", "brown" } };
        static readonly Dictionary<string, string[]> NearColourWords = new Dictionary<string, string[]> {
            { "teal", new[] { "green", "blue" } }, { "turquoise", new[] { "green", "blue" } }, { "aqua", new[] { "blue", "green" } }, { "cyan", new[] { "blue", "green" } },
            { "navy", new[] { "blue", "black" } }, { "indigo", new[] { "blue", "purple" } }, { "maroon", new[] { "red", "brown" } }, { "burgundy", new[] { "red", "purple", "brown" } },
            { "crimson", new[] { "red" } }, { "scarlet", new[] { "red" } }, { "coral", new[] { "pink", "orange", "red" } }, { "salmon", new[] { "pink", "orange" } },
            { "magenta", new[] { "pink", "purple" } }, { "violet", new[] { "purple" } }, { "lavender", new[] { "purple", "pink", "white" } }, { "lilac", new[] { "purple", "pink" } },
            { "gold", new[] { "yellow", "orange" } }, { "mustard", new[] { "yellow", "brown" } }, { "lime", new[] { "green", "yellow" } }, { "olive", new[] { "green", "brown" } },
            { "mint", new[] { "green", "white" } }, { "beige", new[] { "brown", "white", "grey" } }, { "tan", new[] { "brown", "orange" } }, { "khaki", new[] { "brown", "green", "yellow" } },
            { "camel", new[] { "brown", "orange" } }, { "cream", new[] { "white", "yellow" } }, { "ivory", new[] { "white" } }, { "silver", new[] { "grey", "white" } },
            { "charcoal", new[] { "grey", "black" } } };
        static readonly HashSet<string> UpperWords = new HashSet<string> { "shirt", "tshirt", "t-shirt", "top", "jacket", "coat", "hoodie", "sweater", "jumper", "blouse", "vest", "dress", "sweatshirt", "jersey", "uniform", "tee" };
        static readonly HashSet<string> LowerWords = new HashSet<string> { "pants", "trousers", "jeans", "shorts", "skirt", "leggings", "slacks" };
        static readonly HashSet<string> HatWords = new HashSet<string> { "hat", "cap", "beanie", "helmet", "hood", "headscarf" };
        static readonly HashSet<string> BagWords = new HashSet<string> { "backpack", "bag", "handbag", "purse", "suitcase", "rucksack", "knapsack" };
        static readonly Dictionary<string, string> LabelWords = new Dictionary<string, string> {
            { "person", "person" }, { "people", "person" }, { "man", "person" }, { "woman", "person" }, { "men", "person" }, { "women", "person" }, { "child", "person" }, { "kid", "person" },
            { "boy", "person" }, { "girl", "person" }, { "someone", "person" }, { "car", "car" }, { "cars", "car" }, { "vehicle", "car" }, { "suv", "car" }, { "sedan", "car" },
            { "truck", "truck" }, { "van", "truck" }, { "bus", "truck" }, { "pickup", "truck" }, { "bicycle", "bicycle" }, { "bike", "bicycle" }, { "cyclist", "bicycle" },
            { "motorcycle", "motorcycle" }, { "motorbike", "motorcycle" } };
        static readonly string TimeRx = @"(\d{1,2})(?::(\d{2}))?\s*(am|pm|a\.m\.|p\.m\.)?";

        public static ParsedQuery Parse(string q, DateTime nowLocal, List<(string id, string name)> cams, List<string> zones)
        {
            var p = new ParsedQuery();
            string s = " " + (q ?? "").ToLowerInvariant().Replace(",", " , ") + " ";
            DateTime day = nowLocal.Date; bool dayGiven = false;
            Func<string, string> cut = rx => { var m = Regex.Match(s, rx); if (m.Success) s = s.Remove(m.Index, m.Length).Insert(m.Index, " "); return m.Success ? m.Value.Trim() : null; };
            Func<DateTime, long> ms = d => new DateTimeOffset(DateTime.SpecifyKind(d, DateTimeKind.Local)).ToUnixTimeMilliseconds();
            Func<Match, int, DateTime, DateTime?> at = (m, g, d) =>
            {
                int hh = int.Parse(m.Groups[g].Value), mm = m.Groups[g + 1].Success ? int.Parse(m.Groups[g + 1].Value) : 0;
                string ap = m.Groups[g + 2].Value.Replace(".", "");
                if (ap == "pm" && hh < 12) hh += 12; if (ap == "am" && hh == 12) hh = 0;
                if (hh > 23 || mm > 59) return null;
                return d.AddHours(hh).AddMinutes(mm);
            };
            // relative spans
            var rel = Regex.Match(s, @"\b(?:in the )?(?:last|past)\s+(\d+|an?|one)?\s*(minutes?|mins?|hours?|hrs?)\b");
            if (rel.Success)
            {
                int n = rel.Groups[1].Success && int.TryParse(rel.Groups[1].Value, out int nn) ? nn : 1;
                bool hours = rel.Groups[2].Value.StartsWith("h");
                p.From = ms(nowLocal.AddMinutes(-(hours ? 60 : 1) * n)); p.To = ms(nowLocal.AddMinutes(1));
                p.Notes.Add("last " + n + (hours ? " hour(s)" : " minute(s)"));
                s = s.Remove(rel.Index, rel.Length).Insert(rel.Index, " ");
            }
            if (cut(@"\byesterday\b") != null) { day = nowLocal.Date.AddDays(-1); dayGiven = true; p.Notes.Add("yesterday"); }
            else if (cut(@"\btoday\b") != null) { dayGiven = true; p.Notes.Add("today"); }
            if (cut(@"\blast night\b|\bovernight\b") != null)
            {
                p.From = ms(nowLocal.Date.AddDays(-1).AddHours(20)); p.To = ms(nowLocal.Date.AddHours(6)); p.Notes.Add("last night (20:00-06:00)");
            }
            string part = cut(@"\b(?:this |in the )?(morning|afternoon|evening|night|tonight)\b");
            if (part != null)
            {
                int a = 5, z = 12;
                if (part.Contains("afternoon")) { a = 12; z = 17; } else if (part.Contains("evening")) { a = 17; z = 22; } else if (part.Contains("night")) { a = 20; z = 30; }
                p.From = ms(day.AddHours(a)); p.To = ms(day.AddHours(z)); p.Notes.Add(part.Replace("this ", "").Replace("in the ", "") + " (" + a.ToString("00") + ":00-" + (z % 24).ToString("00") + ":00)");
            }
            else if (dayGiven) { p.From = ms(day); p.To = ms(day.AddDays(1)); }
            var bet = Regex.Match(s, @"\b(?:between|from)\s+" + TimeRx + @"\s+(?:and|to|-)\s+" + TimeRx + @"\b");
            if (bet.Success)
            {
                var a = at(bet, 1, day); var z = at(bet, 4, day);
                if (a != null && z != null)
                {
                    if (z <= a) z = z.Value.AddDays(1);
                    if (!dayGiven && a > nowLocal) { a = a.Value.AddDays(-1); z = z.Value.AddDays(-1); }
                    p.From = ms(a.Value); p.To = ms(z.Value); p.Notes.Add("between " + a.Value.ToString("HH:mm") + " and " + z.Value.ToString("HH:mm"));
                    s = s.Remove(bet.Index, bet.Length).Insert(bet.Index, " ");
                }
            }
            var aft = Regex.Match(s, @"\b(?:after|since)\s+" + TimeRx + @"\b");
            if (aft.Success)
            {
                var a = at(aft, 1, day);
                if (a != null)
                {
                    if (!dayGiven && a > nowLocal) a = a.Value.AddDays(-1);
                    p.From = ms(a.Value); if (p.To == long.MaxValue || p.To <= p.From) p.To = dayGiven ? ms(day.AddDays(1)) : long.MaxValue;
                    p.Notes.Add("after " + a.Value.ToString("HH:mm") + (dayGiven || a.Value.Date != nowLocal.Date ? " on " + a.Value.ToString("yyyy-MM-dd") : ""));
                    s = s.Remove(aft.Index, aft.Length).Insert(aft.Index, " ");
                }
            }
            var bef = Regex.Match(s, @"\b(?:before|until|till)\s+" + TimeRx + @"\b");
            if (bef.Success)
            {
                var z = at(bef, 1, day);
                if (z != null)
                {
                    if (!dayGiven && z > nowLocal && p.From == 0) z = z.Value.AddDays(-1);
                    p.To = ms(z.Value); if (p.From == 0 || p.From >= p.To) p.From = dayGiven ? ms(day) : 0;
                    p.Notes.Add("before " + z.Value.ToString("HH:mm"));
                    s = s.Remove(bef.Index, bef.Length).Insert(bef.Index, " ");
                }
            }
            // cameras and zones by name (longest names first), with "on/at/camera" in front
            foreach (var c in cams.OrderByDescending(c => (c.name ?? c.id).Length))
                foreach (var name in new[] { c.name, c.id }.Where(n => !string.IsNullOrEmpty(n)).Distinct())
                {
                    var m = Regex.Match(s, @"\b(?:(?:on|at|from)\s+)?(?:the\s+)?(?:camera\s+|cam\s+)?" + Regex.Escape(name.ToLowerInvariant()) + @"(?:\s+camera)?\b");
                    if (!m.Success) continue;
                    if (!p.Cameras.Contains(c.id)) { p.Cameras.Add(c.id); p.Notes.Add("camera " + (c.name ?? c.id)); }
                    s = s.Remove(m.Index, m.Length).Insert(m.Index, " ");
                    break;
                }
            foreach (var z in zones.OrderByDescending(z => z.Length))
            {
                var m = Regex.Match(s, @"\b(?:(?:in|at|near|by)\s+)?(?:the\s+)?" + Regex.Escape(z.ToLowerInvariant()) + @"(?:\s+zone)?\b");
                if (!m.Success) continue;
                p.Zones.Add(z); p.Notes.Add("zone " + z);
                s = s.Remove(m.Index, m.Length).Insert(m.Index, " ");
            }
            // attributes (the words stay in the text: they also help the embedding)
            var words = Regex.Matches(s, @"[a-z][a-z\-]*").Cast<Match>().Select(m => m.Value).ToList();
            for (int i = 0; i < words.Count; i++)
            {
                string w = words[i], lw;
                if (LabelWords.TryGetValue(w, out lw) && p.Label == null) p.Label = lw;
                bool neg = i > 0 && (words[i - 1] == "no" || words[i - 1] == "without" || (i > 1 && words[i - 2] == "without"));
                if (HatWords.Contains(w)) p.Hat = !neg;
                if (BagWords.Contains(w)) p.Bag = !neg;
                string col; string[] near;
                bool exact = ColourWords.TryGetValue(w, out col);
                if (!exact && !NearColourWords.TryGetValue(w, out near)) continue;
                if (!exact) near = NearColourWords[w]; else near = null;
                // the garment a colour describes: the next word or two ("red top", "dark blue jeans")
                string garment = null;
                for (int k = i + 1; k < Math.Min(words.Count, i + 3); k++) if (UpperWords.Contains(words[k]) || LowerWords.Contains(words[k]) || HatWords.Contains(words[k]) || BagWords.Contains(words[k]) || LabelWords.ContainsKey(words[k])) { garment = words[k]; break; }
                if (garment != null && (HatWords.Contains(garment) || BagWords.Contains(garment))) continue;
                bool lower = garment != null && LowerWords.Contains(garment);   // else upper-body garments, a vehicle's colour, or a colour on its own
                if (exact) { if (lower) p.Lower = p.Lower ?? col; else p.Upper = p.Upper ?? col; }
                else foreach (var c in near) { var l = lower ? p.LowerNear : p.UpperNear; if (!l.Contains(c)) l.Add(c); }
            }
            string area = p.Label != null && p.Label != "person" ? "colour " : "upper body ";
            if (p.Upper != null) p.Notes.Add(area + p.Upper);
            else if (p.UpperNear.Count > 0) p.Notes.Add(area + "near " + string.Join("/", p.UpperNear) + " (preferred, not required)");
            if (p.Lower != null) p.Notes.Add("lower body " + p.Lower);
            else if (p.LowerNear.Count > 0) p.Notes.Add("lower body near " + string.Join("/", p.LowerNear) + " (preferred, not required)");
            if (p.Hat != null) p.Notes.Add(p.Hat == true ? "hat" : "no hat");
            if (p.Bag != null) p.Notes.Add(p.Bag == true ? "bag (preferred)" : "no bag (preferred)");
            if (p.Label != null && p.Label != "person") p.Notes.Add(p.Label);
            string text = Regex.Replace(s, @"\s+", " ").Trim(' ', ',', '.', '-');
            text = Regex.Replace(text, @"^(?:show me|find|search for|look for|any|all)\s+", "");
            p.Text = Regex.Replace(text, @"\s+,", ",").Trim();
            if (p.Text.Length > 0)
            {
                bool subject = words.Any(w => LabelWords.ContainsKey(w));
                // "backpack" -> "a person carrying a backpack" (not "wearing backpack")
                string first = p.Text.Split(' ')[0];
                string verb = Regex.IsMatch(p.Text, @"^(in|with|wearing|carrying|holding)\b") ? "" : BagWords.Contains(first) ? "carrying a " : "wearing ";
                p.Prompt = "a photo of " + (subject ? (Regex.IsMatch(p.Text, @"^(a|an|the|someone|people)\b") ? "" : "a ") + p.Text : "a person " + verb + p.Text);
            }
            return p;
        }
    }
}
