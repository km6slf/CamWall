// CamWall AI - live face watch ("Watch for a person"): one person per watch (a face profile: one photo to start, more can be added), checked against faces inside the
// people the tracker follows on the cameras an admin marked "Face watch camera". The main use is a missing child or
// vulnerable adult at an event. It raises possible matches for a person to confirm; nothing happens automatically.
//
// Start  CamWall (for a user with face_search) posts a photo, a label, a purpose and a basis. The photo passes the
//        quality gate (FaceModels.Check: exactly one face, at least 64 px wide, yaw under 35 degrees, sharp enough) or
//        the reply says why not. CamWall AI keeps the SFace embedding and a 128 px thumbnail, encrypted with Secrets,
//        and forgets the photo (it is only ever in memory). At most 10 watches are active.
// Basis  missing_person, exigent, warrant (reference required), court_order (reference required) or consent. A
//        deployment run for a government agency refuses consent and refuses a watch with no basis. Government or
//        not: the running NVR deployment's is_government flag when an NVR is paired and has one running, else the
//        site setting "Operating for a government agency" (admin only, default yes).
// Watch  While a watch is active, each face watch camera's main stream is decoded at 2 fps from a LAN source (the
//        NVR's relay of the main stream, else CamWall's; never across a routed link unless CamWall sends this add-on
//        camera logins, i.e. the admin set allowRoutedLogins). Person boxes from the sub-stream tracker are mapped
//        onto it (normalised coordinates: the streams must show the same view), YuNet looks for a face in the head
//        and shoulders of each, faces in door zones are skipped, and faces that pass the gate are aligned and embedded.
//        Each track keeps its best three embeddings in memory only; they are dropped 30 s after the track ends, and
//        all of them when no watch is active.
// Alert  Cosine similarity at or above the threshold (admin setting, default 0.45; OpenCV's published SFace threshold
//        is 0.363) raises "Possible match: <label>", High, at most once a minute per watch and camera. It goes to
//        CamWall on its own path (POST /api/svc/watch-alerts, flagged faceMatch), never to the event badges or the
//        NVR's event list. The alert keeps a 128 px crop of the live face (encrypted).
// End    After 12 hours (an admin may renew once, recording the basis again), when ended or marked found, or when the
//        NVR deployment it started in ends. A background timer enforces expiry, also after a restart. Ending deletes
//        the embedding, the thumbnail and the alert crops.
// Audit  Every step goes to watch_audit (who, when, label, basis and reference, photo SHA-256, alerts, confirmations,
//        end), copied to the NVR's audit log when one is paired (signed POST <nvr>/api/svc/audit).
//
// Service API (signed; CamWall is the caller and adds ?actor=<a 5-minute sign-on token for the acting user>, whose
// face_search permission CamWall checks before calling and this add-on checks again against its account copy):
//   POST /api/svc/watch                {photo (base64), label, purpose, basis, reference} -> {ok, watchId} | {ok:false, reason}
//   GET  /api/svc/watches              {ok, watches:[... alerts:[...]], settings}
//   POST /api/svc/watch/<id>/confirm   {alertId}   POST .../dismiss {alertId}   POST .../end   POST .../found
//   POST /api/svc/watch/<id>/renew     {basis, reference}   (admin)
//   POST /api/svc/watch/<id>/photo     {photo (base64), face?:[x,y,w,h]}  one more photo of the same person (a face
//                                      profile: at most 10 photos; each through the same gate, only its embedding and
//                                      thumbnail kept, encrypted, and deleted with the watch). Matching takes the best
//                                      score over all the watch's photos; an alert says which photo matched.
//   GET  /api/svc/watch/<id>/photo/<n>/thumb   image/jpeg (photo n >= 2; n = 1 is .../thumb)
//   GET  /api/svc/watch/<id>/thumb     image/bmp (active watches only)
//   GET  /api/svc/watch/alert/<alertId>/crop   image/bmp (until the watch ends)
//   GET  /api/svc/watch-settings       POST (admin) {threshold, government: "yes"|"no"}
//   GET  /api/svc/watch-audit?watch=   (admin) the audit rows
// To CamWall: POST /api/svc/watch-alerts {alerts:[{id, watchId, label, camera, utc, score, severity:"High", faceMatch:true, text}]}
// To the NVR: GET /api/svc/deployment (the running deployment and its is_government flag), POST /api/svc/audit {entries:[...]}
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace CamWall.Ai
{
    public class WatchService
    {
        public const int MaxActive = 10, CooldownMs = 60000;
        public const long LifetimeMs = 12L * 3600 * 1000;
        public const double DefaultThreshold = 0.45, FeedFps = 2;
        public static readonly string[] Bases = { "missing_person", "exigent", "warrant", "court_order", "consent" };

        readonly AiServer host;
        AiDb Db { get { return host.Db; } }
        public FaceModels Models;
        public string ModelNote = "";
        static readonly JsonCompat Json = new JsonCompat();
        readonly object gate = new object();
        volatile bool running = true;

        class Active { public string Id, Label, DeploymentId; public float[] Emb; public long Expires; public List<float[]> More = new List<float[]>(); }
        public const int MaxPhotos = 10;
        SearchDb Extra { get { return host.Search == null ? null : host.Search.Db; } }   // additional photos (face_photos, kind "watch")

        List<float[]> MorePhotos(string id)
        {
            var l = new List<float[]>();
            if (Extra == null) return l;
            foreach (var r in Extra.FacePhotos("watch", id)) { var e = FaceModels.EmbeddingOf(FaceEnrol.Unseal(r["embedding"] as string)); if (e != null) l.Add(e); }
            return l;
        }
        List<Active> active = new List<Active>();
        readonly Dictionary<string, long> lastAlert = new Dictionary<string, long>();      // watch|camera -> utc
        class TrackFaces { public List<(double rank, float[] emb)> Best = new List<(double, float[])>(); public long LastSeen; }
        readonly Dictionary<string, TrackFaces> trackFaces = new Dictionary<string, TrackFaces>();
        readonly Queue<(Dictionary<string, object> a, long queued)> toCamWall = new Queue<(Dictionary<string, object>, long)>();

        // one main-stream decoder per face watch camera while a watch is active
        class Feed
        {
            public string CamId, Tier = "", Note = "";
            public FrameSource Src;
            public byte[] Pending; public int W, H; public long Utc;
            public long Frames, Faces, GateRejected, DoorSkipped, Embedded, Matches;
            public double LastMs;
            public Dictionary<string, long> Failed = new Dictionary<string, long>();   // tier -> when it stalled
        }
        readonly Dictionary<string, Feed> feeds = new Dictionary<string, Feed>(StringComparer.OrdinalIgnoreCase);
        readonly AutoResetEvent work = new AutoResetEvent(false);

        public WatchService(AiServer host) { this.host = host; }

        public void Start()
        {
            Models = FaceModels.TryLoad(host.Log, out ModelNote);
            Reload();
            ExpireDue();   // a watch that ran out while the service was stopped ends now
            new Thread(TimerLoop) { IsBackground = true, Name = "watch-timer" }.Start();
            new Thread(FaceLoop) { IsBackground = true, Name = "watch-faces" }.Start();
            new Thread(AlertLoop) { IsBackground = true, Name = "watch-alerts" }.Start();
        }

        public void Stop()
        {
            running = false; work.Set();
            lock (feeds) { foreach (var f in feeds.Values) if (f.Src != null) f.Src.Stop(); feeds.Clear(); }
        }

        // ---- settings
        public double Threshold
        {
            get { double t; return double.TryParse(Db.Get("facewatch.threshold"), NumberStyles.Float, CultureInfo.InvariantCulture, out t) ? t : DefaultThreshold; }
        }
        public bool SiteGovernment { get { return Db.Get("site.government", "yes") != "no"; } }

        public HashSet<string> FaceCameras()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try { string js = Db.Get("facewatch.cameras"); if (!string.IsNullOrEmpty(js)) foreach (var o in Json.Deserialize<List<object>>(js)) set.Add(Convert.ToString(o)); } catch { }
            return set;
        }

        public void SetFaceCamera(string cam, bool on, string user)
        {
            var set = FaceCameras();
            if (on) set.Add(cam); else set.Remove(cam);
            Db.Set("facewatch.cameras", Json.Serialize(new List<string>(set)));
            Db.WatchAudit(null, "camera", user, null, null, null, null, new Dictionary<string, object> { { "camera", cam }, { "faceWatch", on } });
            host.Log("face watch: camera " + cam + " " + (on ? "marked" : "no longer marked") + " as a face watch camera by " + user);
        }

        void Reload()
        {
            var list = new List<Active>();
            foreach (var r in Db.ActiveWatches())
            {
                var emb = FaceModels.EmbeddingOf(Unseal(r["embedding"] as string));
                if (emb == null) { host.Log("face watch: the embedding of watch " + r["id"] + " can't be read; ending it"); Db.EndWatch((string)r["id"], "system", "unreadable"); continue; }
                list.Add(new Active { Id = (string)r["id"], Label = r["label"] as string, DeploymentId = r["deployment_id"] as string, Emb = emb, Expires = Convert.ToInt64(r["expires_utc"]), More = MorePhotos((string)r["id"]) });
            }
            lock (gate) { active = list; if (list.Count == 0) trackFaces.Clear(); }
        }

        public int ActiveCount { get { lock (gate) return active.Count; } }

        static string Seal(byte[] b) { return Secrets.Protect(Convert.ToBase64String(b)); }
        static byte[] Unseal(string s) { try { string b = Secrets.Unprotect(s); return string.IsNullOrEmpty(b) ? null : Convert.FromBase64String(b); } catch { return null; } }

        // ---- who is asking: CamWall's sign-on token for the acting user, re-checked against the account copy
        class Actor { public string User, Role; public bool Admin; }
        readonly Dictionary<string, long> marksAudited = new Dictionary<string, long>();   // user|camera -> last audited (at most every 10 min)

        Actor ActorOf(WebContext ctx, Peer caller, out string err, bool nvrMayAsk = false)
        {
            err = null;
            if (caller.Kind != "camwall" && !(nvrMayAsk && caller.Kind == "nvr")) { err = "only CamWall starts and manages face watches"; return null; }
            var claims = SignOn.Check(caller, ctx.Request.QueryString["actor"]);
            if (claims == null) { err = "the acting user's token is missing or expired"; return null; }
            string user = AddonServer.Str(claims, "u"), role = AddonServer.Str(claims, "r");
            bool tokenPerm = role == "admin";
            object pl; if (claims.TryGetValue("p", out pl) && pl is List<object>) foreach (var x in (List<object>)pl) if (Convert.ToString(x) == "face_search") tokenPerm = true;
            var acct = Db.FindAccount(user);
            if (acct == null) { err = "CamWall AI has no account copy for '" + user + "' (it gets one only on CamWall's computer or LAN)"; return null; }
            string arole = acct["role"] as string;
            bool copyPerm = arole == "admin";
            try { foreach (var x in Json.Deserialize<List<object>>((acct["permissions"] as string) ?? "[]")) if (Convert.ToString(x) == "face_search") copyPerm = true; } catch { }
            if (!tokenPerm || !copyPerm) { err = "'" + user + "' does not have the face search permission"; return null; }
            return new Actor { User = (string)acct["user"], Role = arole, Admin = arole == "admin" && role == "admin" };
        }

        // ---- government or not (and the running NVR deployment), asked of the NVR when one is paired
        long govCheckedUtc; bool govCached; string govSourceCached, depCached;

        void GovernmentNow(out bool gov, out string source, out string deploymentId, bool fresh)
        {
            long now = Crypto.NowMs();
            if (!fresh && now - govCheckedUtc < 30000) { gov = govCached; source = govSourceCached; deploymentId = depCached; return; }
            gov = SiteGovernment; source = "site setting"; deploymentId = null;
            bool reached;
            var dep = NvrDeployment(out reached);
            if (dep != null)
            {
                gov = dep.ContainsKey("isGovernment") && dep["isGovernment"] is bool && (bool)dep["isGovernment"];
                source = "NVR deployment '" + AddonServer.Str(dep, "name") + "'";
                deploymentId = AddonServer.Str(dep, "id");
            }
            else if (host.S.Peers.OfKind("nvr") != null) source = reached ? "site setting (no NVR deployment running)" : "site setting (the NVR did not answer)";
            govCheckedUtc = now; govCached = gov; govSourceCached = source; depCached = deploymentId;
        }

        // The NVR's running deployment, or null. reached: the NVR answered.
        Dictionary<string, object> NvrDeployment(out bool reached)
        {
            reached = false;
            var nvr = host.S.Peers.OfKind("nvr");
            if (nvr == null) return null;
            var r = Svc.Call(nvr, host.S.Peers.MyId, "GET", "/api/svc/deployment", null, 6000);
            var d = Svc.JsonOf(r);
            if (!r.Ok || d == null) return null;
            reached = true;
            return d.ContainsKey("deployment") ? d["deployment"] as Dictionary<string, object> : null;
        }

        // ---- the service API (AiServer.AiService routes every "watch..." name here)
        public bool Service(WebContext ctx, byte[] body, Peer caller, string name)
        {
            string err;
            // the NVR's playback timeline: when matches happened on one camera, for a user with face_search (token signed by
            // the NVR, re-checked against this account copy). Times, watch labels and review states only, never faces.
            if (name == "watch-marks")
            {
                var viewer = ActorOf(ctx, caller, out err, true);
                if (viewer == null) { host.S.WriteJson(ctx, 403, Refuse(err)); return true; }
                string cam = ctx.Request.QueryString["camera"];
                long f, t;
                long.TryParse(ctx.Request.QueryString["from"], out f); long.TryParse(ctx.Request.QueryString["to"], out t);
                if (string.IsNullOrEmpty(cam) || t <= f || t - f > 31L * 86400000) { host.S.WriteJson(ctx, 400, Refuse("camera, from and to (at most 31 days) are needed")); return true; }
                var marks = Db.WatchMarks(cam, f, t);
                if (marks.Count > 0)
                {
                    string ak = viewer.User + "|" + cam; long now = Crypto.NowMs(), last;
                    lock (gate) { if (!marksAudited.TryGetValue(ak, out last) || now - last > 600000) marksAudited[ak] = now; else last = -1; }
                    if (last != -1) Db.WatchAudit(null, "timeline", viewer.User, null, null, null, null, new Dictionary<string, object> { { "camera", cam }, { "from", f }, { "to", t }, { "matches", marks.Count }, { "via", "nvr" } });
                }
                host.S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "marks", marks } });
                return true;
            }
            var who = ActorOf(ctx, caller, out err);
            if (who == null) { host.S.WriteJson(ctx, 403, Refuse(err)); return true; }
            bool post = ctx.Request.HttpMethod == "POST";
            var b = host.S.Parse(body);
            if (name == "watch" && post) { Reply(ctx, StartWatch(who, b)); return true; }
            if (name == "watches") { host.S.Json200(ctx, List(who)); return true; }
            if (name == "watch-settings")
            {
                if (post)
                {
                    if (!who.Admin) { host.S.WriteJson(ctx, 403, Refuse("only an admin changes face watch settings")); return true; }
                    Reply(ctx, SaveSettings(who, b)); return true;
                }
                host.S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "settings", SettingsDict() } }); return true;
            }
            if (name == "watch-audit")
            {
                if (!who.Admin) { host.S.WriteJson(ctx, 403, Refuse("only an admin reads the face watch audit log")); return true; }
                host.S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "audit", Db.WatchAuditRows(500, ctx.Request.QueryString["watch"]) } }); return true;
            }
            var seg = name.Split('/');
            if (seg.Length == 4 && seg[0] == "watch" && seg[1] == "alert" && seg[3] == "crop") { Image(ctx, Db.GetWatchAlert(seg[2]), "crop"); return true; }
            if (seg.Length == 5 && seg[0] == "watch" && seg[2] == "photo" && seg[4] == "thumb")
            {
                int n; var more = Extra == null ? null : Extra.FacePhotos("watch", seg[1]);
                var jpg = more != null && int.TryParse(seg[3], out n) && n >= 2 && n - 2 < more.Count ? FaceEnrol.Unseal(more[n - 2]["thumb"] as string) : null;
                if (jpg == null) { host.S.WriteJson(ctx, 404, Refuse("no such photo")); return true; }
                ctx.Response.SetHeader("Cache-Control", "no-store");
                host.S.Bytes2(ctx, 200, "image/jpeg", jpg); return true;
            }
            if (seg.Length == 3 && seg[0] == "watch")
            {
                string id = seg[1], action = seg[2];
                var w = Db.GetWatch(id);
                if (w == null) { host.S.WriteJson(ctx, 404, Refuse("no such watch")); return true; }
                if (action == "thumb") { Image(ctx, w, "thumb"); return true; }
                if (action == "photo" && post) { Reply(ctx, AddPhoto(who, w, b)); return true; }
                if (!post) { host.S.WriteJson(ctx, 405, Refuse("POST required")); return true; }
                switch (action)
                {
                    case "confirm": case "dismiss": Reply(ctx, Review(who, w, AddonServer.Str(b, "alertId"), action == "confirm" ? "confirmed" : "dismissed")); return true;
                    case "end": Reply(ctx, EndBy(who, w, "ended")); return true;
                    case "found": Reply(ctx, EndBy(who, w, "found")); return true;
                    case "renew": Reply(ctx, Renew(who, w, b)); return true;
                }
            }
            host.S.WriteJson(ctx, 404, Refuse("unknown face watch call"));
            return true;
        }

        static Dictionary<string, object> Refuse(string why) { return new Dictionary<string, object> { { "ok", false }, { "reason", why }, { "error", why } }; }

        void Reply(WebContext ctx, Dictionary<string, object> d) { host.S.WriteJson(ctx, d.ContainsKey("ok") && d["ok"] is bool && (bool)d["ok"] ? 200 : 400, d); }

        void Image(WebContext ctx, Dictionary<string, object> row, string col)
        {
            var b = row == null ? null : Unseal(row[col] as string);
            if (b == null) { host.S.WriteJson(ctx, 404, Refuse("no picture (the watch has ended, or never had one)")); return; }
            ctx.Response.SetHeader("Cache-Control", "no-store");
            host.S.Bytes2(ctx, 200, "image/bmp", b);
        }

        static string Clean(string s, int max)
        {
            s = System.Text.RegularExpressions.Regex.Replace((s ?? "").Trim(), @"[\x00-\x1f\x7f]", " ");
            return s.Length > max ? s.Substring(0, max) : s;
        }

        // The basis rules. Returns an error, or null.
        string CheckBasis(string basis, string reference, bool gov)
        {
            if (string.IsNullOrEmpty(basis)) return gov ? "A watch for a government agency needs a recorded basis: a missing-person report, exigent circumstances, or a warrant or court order." : "Choose the basis for this watch.";
            if (Array.IndexOf(Bases, basis) < 0) return "Unknown basis '" + basis + "'.";
            if ((basis == "warrant" || basis == "court_order") && string.IsNullOrEmpty(reference)) return "Enter the " + (basis == "warrant" ? "warrant" : "court order") + " reference.";
            if (basis == "consent" && gov) return "Consent is not a basis for a deployment run for a government agency. Record a missing-person report, exigent circumstances, or a warrant or court order.";
            return null;
        }

        Dictionary<string, object> StartWatch(Actor who, Dictionary<string, object> b)
        {
            string label = Clean(AddonServer.Str(b, "label"), 80), purpose = Clean(AddonServer.Str(b, "purpose"), 200);
            string basis = Clean(AddonServer.Str(b, "basis"), 20), reference = Clean(AddonServer.Str(b, "reference"), 120);
            byte[] photo = null;
            try { string p64 = AddonServer.Str(b, "photo") ?? ""; int comma = p64.IndexOf(','); if (p64.StartsWith("data:") && comma > 0) p64 = p64.Substring(comma + 1); photo = Convert.FromBase64String(p64); } catch { }
            b.Remove("photo");
            string sha = photo == null || photo.Length == 0 ? null : Crypto.Sha256(photo);
            Func<string, Dictionary<string, object>, Dictionary<string, object>> refused = (why, extra) =>
            {
                var det = extra ?? new Dictionary<string, object>();
                det["reason"] = why;
                Db.WatchAudit(null, "start.refused", who.User, label, basis, reference, sha, det);
                host.Log("face watch: start refused for " + who.User + ": " + why);
                if (photo != null) Array.Clear(photo, 0, photo.Length);
                return Refuse(why);
            };
            if (Models == null) return refused("Face watch is not available: " + ModelNote, null);
            if (label.Length == 0) return refused("Enter a label, for example \"Missing child, 7, blue shirt\".", null);
            if (purpose.Length == 0) return refused("Enter the purpose of the watch.", null);
            if (photo == null || photo.Length == 0) return refused("Add a photo of the person.", null);
            if (ActiveCount >= MaxActive) return refused("There are already " + MaxActive + " active watches. End one first.", null);
            bool gov; string govSource, depId;
            GovernmentNow(out gov, out govSource, out depId, true);
            string be = CheckBasis(basis, reference, gov);
            if (be != null) return refused(be, new Dictionary<string, object> { { "government", gov }, { "governmentSource", govSource } });

            // the quality gate
            int w, h; string derr;
            var px = Picture.Decode(photo, 2000, out w, out h, out derr);
            Array.Clear(photo, 0, photo.Length);   // the photo is not kept
            photo = null;
            if (px == null) return refused(derr, null);
            List<FaceBox> faces;
            lock (Models) faces = Models.Detect(px, w, h, 0, 0, w, h, FaceModels.DetectScore);
            if (faces.Count == 0) return refused("No face was found in the photo. Use a clear photo of the person's face.", null);
            if (faces.Count > 1)
            {
                // Tell the page where the faces are (as fractions of the picture), so the operator can pick one and the
                // page sends a crop of just that face.
                var boxes = new List<object>();
                foreach (var fb in faces)
                    boxes.Add(new List<object> { Math.Round(fb.X / w, 4), Math.Round(fb.Y / h, 4), Math.Round(fb.W / w, 4), Math.Round(fb.H / h, 4) });
                Array.Clear(px, 0, px.Length);
                var many = refused(faces.Count + " faces were found. Click the person's face in the photo, or drag a box around it.",
                                   new Dictionary<string, object> { { "faces", faces.Count } });
                many["faces"] = boxes;
                return many;
            }
            var f = faces[0];
            var aligned = FaceModels.Align(px, w, h, f.Lm);
            var q = FaceModels.Check(f, aligned);
            var qd = new Dictionary<string, object> { { "widthPx", q.WidthPx }, { "yawDeg", Math.Round(q.YawDeg, 1) }, { "sharpness", Math.Round(q.Sharpness) }, { "score", Math.Round(f.Score, 2) } };
            if (!q.Ok) { var r = refused("The photo can't be used: " + q.Reason + ". Use a better photo.", new Dictionary<string, object> { { "quality", qd } }); r["quality"] = qd; return r; }
            float[] emb;
            lock (Models) emb = Models.Embed(aligned);
            var thumb = Picture.Bmp(FaceModels.FaceCrop(px, w, h, f, 128), 128, 128);
            Array.Clear(px, 0, px.Length); Array.Clear(aligned, 0, aligned.Length);

            string id = "w" + Crypto.NewToken(6).Replace("-", "x").Replace("_", "y");
            long now = Crypto.NowMs(), expires = now + LifetimeMs;
            lock (gate)
            {
                if (active.Count >= MaxActive) return refused("There are already " + MaxActive + " active watches. End one first.", null);
                Db.InsertWatch(new Dictionary<string, object> {
                    { "id", id }, { "label", label }, { "purpose", purpose }, { "basis", basis }, { "reference", reference }, { "government", gov ? 1 : 0 },
                    { "govSource", govSource }, { "deploymentId", depId }, { "createdBy", who.User }, { "createdUtc", now }, { "expiresUtc", expires },
                    { "photoSha256", sha }, { "embedding", Seal(FaceModels.EmbeddingBytes(emb)) }, { "thumb", Seal(thumb) } });
                active.Add(new Active { Id = id, Label = label, DeploymentId = depId, Emb = emb, Expires = expires });
            }
            Db.WatchAudit(id, "start", who.User, label, basis, reference, sha, new Dictionary<string, object> {
                { "purpose", purpose }, { "government", gov }, { "governmentSource", govSource }, { "deploymentId", depId }, { "expiresUtc", expires },
                { "quality", qd }, { "photo", "deleted after enrolment (never stored)" } });
            host.Log("face watch: " + who.User + " started watch " + id + " (" + basis + ", " + (gov ? "government" : "not government") + " by " + govSource + ")");
            var res = new Dictionary<string, object> { { "ok", true }, { "watchId", id }, { "expiresUtc", expires }, { "quality", qd }, { "government", gov }, { "governmentSource", govSource } };
            if (FaceCameras().Count == 0) res["warning"] = "But no camera is checked for faces yet, so it can't raise an alert: an admin chooses the cameras under Cameras checked for faces.";
            return res;
        }

        // one more photo of the person an active watch looks for
        Dictionary<string, object> AddPhoto(Actor who, Dictionary<string, object> w, Dictionary<string, object> b)
        {
            string id = (string)w["id"];
            byte[] photo = FaceEnrol.DecodePhoto(b);
            Func<string, Dictionary<string, object>> refused = why =>
            {
                Db.WatchAudit(id, "photo.refused", who.User, w["label"] as string, null, null, photo == null ? null : Crypto.Sha256(photo), new Dictionary<string, object> { { "reason", why } });
                if (photo != null) Array.Clear(photo, 0, photo.Length);
                return Refuse(why);
            };
            if ((w["state"] as string) != "active") return refused("This watch has ended.");
            if (Extra == null) return refused("Additional photos are not available yet (search is starting).");
            int have = 1 + Extra.FacePhotos("watch", id).Count;
            if (have >= MaxPhotos) return refused("A watch holds at most " + MaxPhotos + " photos.");
            var r = FaceEnrol.FromPhoto(Models, photo, b.ContainsKey("face") ? b["face"] as List<object> : null);
            photo = null;
            if (r.Emb == null)
            {
                Db.WatchAudit(id, "photo.refused", who.User, w["label"] as string, null, null, r.Sha, new Dictionary<string, object> { { "reason", r.Error } });
                var d = Refuse(r.Error); if (r.Faces != null) d["faces"] = r.Faces; if (r.Quality != null) d["quality"] = r.Quality;
                return d;
            }
            string pid = "ph" + Crypto.NewToken(6).Replace("-", "x").Replace("_", "y");
            Extra.InsertFacePhoto(pid, "watch", id, Crypto.NowMs(), r.Sha, FaceEnrol.Seal(FaceModels.EmbeddingBytes(r.Emb)), FaceEnrol.Seal(r.ThumbJpeg), Json.Serialize(r.Quality));
            lock (gate) foreach (var a in active) if (a.Id == id) a.More.Add(r.Emb);
            Db.WatchAudit(id, "photo", who.User, w["label"] as string, null, null, r.Sha, new Dictionary<string, object> {
                { "photo", have + 1 }, { "quality", r.Quality }, { "photoStored", false } });
            host.Log("face watch: " + who.User + " added photo " + (have + 1) + " to watch " + id);
            return new Dictionary<string, object> { { "ok", true }, { "photo", have + 1 }, { "photos", have + 1 }, { "quality", r.Quality } };
        }

        Dictionary<string, object> Review(Actor who, Dictionary<string, object> w, string alertId, string state)
        {
            var a = Db.GetWatchAlert(alertId);
            if (a == null || (string)a["watch_id"] != (string)w["id"]) return Refuse("no such alert for this watch");
            Db.ReviewWatchAlert(alertId, (string)w["id"], state, who.User);
            Db.WatchAudit((string)w["id"], state == "confirmed" ? "alert.confirmed" : "alert.dismissed", who.User, w["label"] as string, null, null, null,
                new Dictionary<string, object> { { "alertId", alertId }, { "camera", a["camera_id"] }, { "score", a["score"] } });
            host.Log("face watch: " + who.User + " marked alert " + alertId + " " + (state == "confirmed" ? "Confirmed" : "Not this person"));
            return AddonServer.Ok();
        }

        Dictionary<string, object> EndBy(Actor who, Dictionary<string, object> w, string reason)
        {
            if ((w["state"] as string) != "active") return Refuse("this watch has already ended");
            End((string)w["id"], who.User, reason);
            return AddonServer.Ok();
        }

        // Ends a watch and deletes its face data. reason: ended | found | expired | deployment ended | unreadable
        void End(string id, string user, string reason)
        {
            var w = Db.GetWatch(id);
            if (!Db.EndWatch(id, user, reason)) return;
            int extra = Extra == null ? 0 : Extra.DeleteFacePhotos("watch", id);
            int left = Db.CountWatchFaceData(id) + (Extra == null ? 0 : Extra.FacePhotos("watch", id).Count);
            lock (gate)
            {
                active.RemoveAll(a => a.Id == id);
                foreach (var k in new List<string>(lastAlert.Keys)) if (k.StartsWith(id + "|")) lastAlert.Remove(k);
                if (active.Count == 0) trackFaces.Clear();
            }
            Db.WatchAudit(id, "end", user, w == null ? null : w["label"] as string, null, null, null, new Dictionary<string, object> {
                { "reason", reason }, { "faceDataDeleted", left == 0 }, { "additionalPhotosDeleted", extra } });
            host.Log("face watch: watch " + id + " ended (" + reason + ") by " + user + "; embedding, thumbnail and alert crops deleted");
        }

        Dictionary<string, object> Renew(Actor who, Dictionary<string, object> w, Dictionary<string, object> b)
        {
            if (!who.Admin) return Refuse("only an admin can renew a watch");
            if ((w["state"] as string) != "active") return Refuse("this watch has already ended");
            if (w["renewed_utc"] != null) return Refuse("a watch can be renewed only once; start a new watch");
            string basis = Clean(AddonServer.Str(b, "basis"), 20), reference = Clean(AddonServer.Str(b, "reference"), 120);
            bool gov; string src, dep;
            GovernmentNow(out gov, out src, out dep, true);
            string be = CheckBasis(basis, reference, gov);
            if (be != null)
            {
                Db.WatchAudit((string)w["id"], "renew.refused", who.User, w["label"] as string, basis, reference, null, new Dictionary<string, object> { { "reason", be } });
                return Refuse(be);
            }
            long expires = Crypto.NowMs() + LifetimeMs;
            Db.RenewWatch((string)w["id"], who.User, basis, reference, expires);
            lock (gate) foreach (var a in active) if (a.Id == (string)w["id"]) a.Expires = expires;
            Db.WatchAudit((string)w["id"], "renew", who.User, w["label"] as string, basis, reference, null, new Dictionary<string, object> {
                { "expiresUtc", expires }, { "government", gov }, { "governmentSource", src } });
            return new Dictionary<string, object> { { "ok", true }, { "expiresUtc", expires } };
        }

        Dictionary<string, object> SaveSettings(Actor who, Dictionary<string, object> b)
        {
            var changed = new Dictionary<string, object>();
            if (b.ContainsKey("threshold"))
            {
                double t;
                if (!double.TryParse(AddonServer.Str(b, "threshold"), NumberStyles.Float, CultureInfo.InvariantCulture, out t) || t < 0.30 || t > 0.95)
                    return Refuse("The threshold must be between 0.30 and 0.95 (default " + DefaultThreshold.ToString(CultureInfo.InvariantCulture) + ").");
                Db.Set("facewatch.threshold", t.ToString("0.###", CultureInfo.InvariantCulture)); changed["threshold"] = t;
            }
            if (b.ContainsKey("government"))
            {
                string g = AddonServer.Str(b, "government");
                bool on = g == "yes" || g == "True" || g == "true";
                Db.Set("site.government", on ? "yes" : "no"); changed["government"] = on;
                govCheckedUtc = 0;
            }
            // {camera, faceWatch: true|false} marks a face watch camera (from CamWall's watch page; audited by SetFaceCamera)
            if (b.ContainsKey("camera") && b.ContainsKey("faceWatch"))
            {
                string cam = AddonServer.Str(b, "camera");
                if (string.IsNullOrEmpty(cam) || cam.Length > 80 || host.PipeOf(cam) == null) return Refuse("CamWall AI isn't analysing a camera called '" + cam + "'.");
                string v = AddonServer.Str(b, "faceWatch");
                SetFaceCamera(cam, v == "True" || v == "true" || v == "yes", who.User);
            }
            if (changed.Count > 0) Db.WatchAudit(null, "settings", who.User, null, null, null, null, changed);
            return new Dictionary<string, object> { { "ok", true }, { "settings", SettingsDict() } };
        }

        // An admin signed in on CamWall AI's own page changes the site settings there.
        public Dictionary<string, object> SaveSettingsLocal(string user, Dictionary<string, object> b) { return SaveSettings(new Actor { User = user, Admin = true }, b); }

        public Dictionary<string, object> SettingsDict()
        {
            bool gov; string src, dep;
            GovernmentNow(out gov, out src, out dep, false);
            var cams = new List<object>();
            foreach (var c in FaceCameras()) cams.Add(new Dictionary<string, object> { { "id", c }, { "name", host.CameraName(c) } });
            return new Dictionary<string, object> {
                { "threshold", Threshold }, { "defaultThreshold", DefaultThreshold }, { "siteGovernment", SiteGovernment }, { "government", gov },
                { "governmentSource", src }, { "deploymentId", dep }, { "faceCameras", cams }, { "cameras", host.AnalysedCameras() }, { "maxActive", MaxActive }, { "lifetimeHours", LifetimeMs / 3600000 },
                { "modelsReady", Models != null }, { "models", ModelNote }, { "bases", new List<string>(Bases) } };
        }

        Dictionary<string, object> List(Actor who)
        {
            long now = Crypto.NowMs();
            var list = new List<object>();
            foreach (var r in Db.RecentWatches(now - 7L * 24 * 3600 * 1000))
            {
                var alerts = new List<object>();
                foreach (var a in Db.WatchAlerts((string)r["id"]))
                    alerts.Add(new Dictionary<string, object> {
                        { "id", a["id"] }, { "camera", a["camera_id"] }, { "cameraName", host.CameraName(a["camera_id"] as string) }, { "utc", a["utc"] },
                        { "score", Math.Round(Convert.ToDouble(a["score"], CultureInfo.InvariantCulture), 3) }, { "state", a["state"] }, { "reviewer", a["reviewer"] },
                        { "hasCrop", Convert.ToInt64(a["has_crop"]) != 0 } });
                bool act = (r["state"] as string) == "active";
                long exp = Convert.ToInt64(r["expires_utc"]);
                list.Add(new Dictionary<string, object> {
                    { "id", r["id"] }, { "label", r["label"] }, { "purpose", r["purpose"] }, { "basis", r["basis"] }, { "reference", r["reference"] },
                    { "government", r["government"] != null && Convert.ToInt64(r["government"]) != 0 }, { "governmentSource", r["gov_source"] },
                    { "createdBy", r["created_by"] }, { "createdUtc", r["created_utc"] }, { "expiresUtc", exp }, { "secondsLeft", act ? Math.Max(0, (exp - now) / 1000) : 0 },
                    { "renewed", r["renewed_utc"] != null }, { "renewedBy", r["renewed_by"] }, { "state", r["state"] }, { "endedBy", r["ended_by"] },
                    { "endedUtc", r["ended_utc"] }, { "endReason", r["end_reason"] }, { "photoSha256", r["photo_sha256"] }, { "alerts", alerts },
                    { "photos", 1 + (Extra == null || !act ? 0 : Extra.FacePhotos("watch", (string)r["id"]).Count) } });
            }
            return new Dictionary<string, object> { { "ok", true }, { "nowUtc", now }, { "watches", list }, { "settings", SettingsDict() }, { "admin", who.Admin } };
        }

        // ---- the timer: expiry (every 5 s), the end of the NVR deployment (every 60 s), audit copies to the NVR
        void ExpireDue()
        {
            long now = Crypto.NowMs();
            List<Active> due;
            lock (gate) due = active.FindAll(a => a.Expires <= now);
            foreach (var a in due) End(a.Id, "system", "expired");
        }

        void TimerLoop()
        {
            long lastDep = 0, lastAudit = 0;
            while (running)
            {
                try
                {
                    ExpireDue();
                    long now = Crypto.NowMs();
                    if (now - lastDep > 60000)
                    {
                        lastDep = now;
                        List<Active> withDep;
                        lock (gate) withDep = active.FindAll(a => !string.IsNullOrEmpty(a.DeploymentId));
                        if (withDep.Count > 0)
                        {
                            bool reached;
                            var dep = NvrDeployment(out reached);
                            string runningId = dep == null ? null : AddonServer.Str(dep, "id");
                            if (reached) foreach (var a in withDep) if (a.DeploymentId != runningId) End(a.Id, "system", "deployment ended");
                        }
                    }
                    if (now - lastAudit > 5000) { lastAudit = now; if (!SendAudit()) lastAudit = now + 55000; }
                }
                catch (Exception e) { host.Log("face watch timer: " + e.Message); }
                for (int i = 0; i < 10 && running; i++) Thread.Sleep(500);
            }
        }

        // Copy new audit rows to the NVR's audit log. false: the NVR is paired but didn't take them (retry in a minute).
        bool SendAudit()
        {
            var nvr = host.S.Peers.OfKind("nvr");
            if (nvr == null) return true;
            var rows = Db.UnsentWatchAudit(100);
            if (rows.Count == 0) return true;
            var list = new List<object>(); long max = 0;
            foreach (var r in rows)
            {
                var detail = new Dictionary<string, object>();
                try { if (r["detail_json"] is string s && s.Length > 0) detail = Json.Deserialize<Dictionary<string, object>>(s); } catch { }
                detail["watchId"] = r["watch_id"]; detail["label"] = r["label"]; detail["basis"] = r["basis"]; detail["reference"] = r["reference"];
                detail["photoSha256"] = r["photo_sha256"]; detail["from"] = "CamWall AI"; detail["aiAuditId"] = r["id"];
                list.Add(new Dictionary<string, object> { { "utc", r["utc"] }, { "user", r["user"] }, { "action", "facewatch." + r["action"] }, { "detail", detail } });
                max = Math.Max(max, Convert.ToInt64(r["id"]));
            }
            var res = Svc.Call(nvr, host.S.Peers.MyId, "POST", "/api/svc/audit", new Dictionary<string, object> { { "entries", list } }, 10000);
            if (res.Ok) { Db.MarkWatchAuditSent(max); return true; }
            return false;
        }

        // ---- alerts to CamWall (their own path: never the event badges)
        void AlertLoop()
        {
            while (running)
            {
                Thread.Sleep(500);
                var batch = new List<object>(); var items = new List<(Dictionary<string, object>, long)>();
                long now = Crypto.NowMs();
                lock (toCamWall)
                    while (toCamWall.Count > 0 && batch.Count < 20)
                    {
                        var it = toCamWall.Dequeue();
                        if (now - it.queued > 10 * 60000) continue;
                        batch.Add(it.a); items.Add(it);
                    }
                var cw = host.S.Peers.CamWall();
                if (batch.Count == 0 || cw == null) continue;
                var r = Svc.Call(cw, host.S.Peers.MyId, "POST", "/api/svc/watch-alerts", new Dictionary<string, object> { { "alerts", batch } }, 10000);
                if (!r.Ok)
                {
                    lock (toCamWall) foreach (var it in items) toCamWall.Enqueue(it);
                    Thread.Sleep(3000);
                }
            }
        }

        // ---- the main-stream feeds, driven by the supervisor once a second
        public void Tick(long now)
        {
            var want = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Models != null && ActiveCount > 0)
                foreach (var c in FaceCameras()) if (host.PipeOf(c) != null) want.Add(c);
            lock (feeds)
            {
                foreach (var id in new List<string>(feeds.Keys))
                    if (!want.Contains(id)) { var f = feeds[id]; if (f.Src != null) f.Src.Stop(); feeds.Remove(id); host.Log("face watch: " + id + " main stream stopped"); }
                foreach (var id in want)
                {
                    Feed f;
                    if (!feeds.TryGetValue(id, out f)) { f = new Feed { CamId = id }; feeds[id] = f; }
                    var cands = host.MainCandidates(id);
                    if (cands.Count == 0) { if (f.Src != null) { f.Src.Stop(); f.Src = null; } f.Tier = ""; f.Note = "no main stream on this LAN (needs the NVR's or CamWall's relay)"; continue; }
                    int cur = f.Src == null ? -1 : cands.FindIndex(c => c.Tier == f.Tier && c.Spec.Place == f.Src.Spec.Place);
                    bool stalled = f.Src != null && now - Math.Max(f.Src.LastFrameUtc, f.Src.StartedUtc + 15000) > 20000;
                    if (stalled) f.Failed[f.Tier] = now;
                    // the NVR's relay first, then CamWall's; a source that stalled in the last minute is passed over
                    int pick = cands.FindIndex(c => { long t; return !(f.Failed.TryGetValue(c.Tier, out t) && now - t < 60000); });
                    if (pick < 0) pick = 0;
                    if (f.Src != null && !stalled && cur >= 0 && cur <= pick) continue;   // working, and nothing better is listed
                    if (f.Src != null) f.Src.Stop();
                    var c0 = cands[pick];
                    var feed = f; string tier = c0.Tier;
                    f.Tier = tier; f.Note = c0.Spec.Origin;
                    f.Src = new FrameSource(id + "-face", c0.Spec, 1920, 1080, FeedFps) {
                        Log = host.Log, NoUpscale = true, OnForbidden = host.RelaysStale,
                        OnFrame = (bgr, w, h, utc) => { var mp = host.PipeOf(id); if (mp != null) mp.ApplyMasksOther(bgr, w, h);   // privacy masks (Masks.cs)
                            lock (feeds) { feed.Pending = bgr; feed.W = w; feed.H = h; feed.Utc = utc; feed.Frames++; } work.Set(); },
                        Refresh = () => { var c = host.MainCandidates(id).Find(x => x.Tier == tier); return c == null ? null : c.Spec; } };
                    host.Log("face watch: " + id + " main stream from " + tier + " (" + c0.Spec.Origin + ")" + (stalled ? " - the previous source stalled" : cur > pick ? " - a better source is listed" : ""));
                    f.Src.Start();
                }
            }
        }

        public List<object> FeedStatus()
        {
            var l = new List<object>();
            lock (feeds)
                foreach (var f in feeds.Values)
                    l.Add(new Dictionary<string, object> {
                        { "camera", f.CamId }, { "source", f.Tier }, { "note", f.Note }, { "decoder", f.Src == null ? "stopped" : f.Src.State },
                        { "size", f.Src == null ? "" : f.Src.OutW + "x" + f.Src.OutH }, { "fps", f.Src == null ? 0 : Math.Round(f.Src.MeasuredFps, 1) },
                        { "frames", f.Frames }, { "faces", f.Faces }, { "gateRejected", f.GateRejected }, { "doorSkipped", f.DoorSkipped },
                        { "embedded", f.Embedded }, { "matches", f.Matches }, { "lastMs", Math.Round(f.LastMs, 1) } });
            return l;
        }

        void FaceLoop()
        {
            while (running)
            {
                work.WaitOne(1000);
                List<(Feed f, byte[] px, int w, int h, long utc)> jobs = new List<(Feed, byte[], int, int, long)>();
                lock (feeds) foreach (var f in feeds.Values) if (f.Pending != null) { jobs.Add((f, f.Pending, f.W, f.H, f.Utc)); f.Pending = null; }
                foreach (var j in jobs)
                {
                    var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    try { Process(j.f, j.px, j.w, j.h, j.utc); }
                    catch (Exception e) { host.Log("face watch " + j.f.CamId + ": " + e.Message); }
                    j.f.LastMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                }
                long now = Crypto.NowMs();
                lock (gate) foreach (var k in new List<string>(trackFaces.Keys)) if (now - trackFaces[k].LastSeen > 30000) trackFaces.Remove(k);
            }
        }

        // One main-stream frame: faces inside the tracked people, through the gate, embedded and compared.
        void Process(Feed feed, byte[] px, int w, int h, long utc)
        {
            List<Active> watches;
            lock (gate) watches = new List<Active>(active);
            if (watches.Count == 0 || Models == null) return;
            var pipe = host.PipeOf(feed.CamId);
            if (pipe == null) return;
            long tracksUtc; List<List<PointF>> doors;
            var tracks = pipe.PersonTracks(out tracksUtc, out doors);
            if (tracks.Count == 0 || Math.Abs(utc - tracksUtc) > 3000) return;
            tracks.Sort((a, b) => b.box.Area.CompareTo(a.box.Area));
            if (tracks.Count > 6) tracks.RemoveRange(6, tracks.Count - 6);
            double threshold = Threshold;
            foreach (var (tid, box) in tracks)
            {
                double bx1 = box.X1 * w, by1 = box.Y1 * h, bw = box.W * w, bh = box.H * h;
                int rx = (int)(bx1 - 0.15 * bw), ry = (int)(by1 - 0.10 * bh), rw = (int)(bw * 1.3), rh = (int)(bh * 0.95);   // head and shoulders (a close-up box is mostly head)
                List<FaceBox> faces;
                lock (Models) faces = Models.Detect(px, w, h, rx, ry, rw, rh, FaceModels.DetectScore);
                FaceBox f = null;
                foreach (var c in faces)
                    if (c.Cx >= bx1 && c.Cx <= bx1 + bw && c.Cy >= by1 - 0.1 * bh && c.Cy <= by1 + 0.6 * bh && (f == null || c.W > f.W)) f = c;
                if (f == null) continue;
                feed.Faces++;
                var centre = new PointF(f.Cx / w, f.Cy / h);
                bool inDoor = false;
                foreach (var d in doors) if (Geo.InPolygon(centre, d)) { inDoor = true; break; }
                if (inDoor) { feed.DoorSkipped++; continue; }
                var aligned = FaceModels.Align(px, w, h, f.Lm);
                var q = FaceModels.Check(f, aligned);
                if (!q.Ok) { feed.GateRejected++; continue; }
                float[] emb;
                lock (Models) emb = Models.Embed(aligned);
                feed.Embedded++;
                string key = feed.CamId + "|" + tid;
                List<float[]> compare = new List<float[]> { emb };
                lock (gate)
                {
                    TrackFaces tf;
                    if (!trackFaces.TryGetValue(key, out tf)) { tf = new TrackFaces(); trackFaces[key] = tf; }
                    tf.LastSeen = Crypto.NowMs();
                    foreach (var e in tf.Best) compare.Add(e.emb);
                    tf.Best.Add((q.Rank, emb));
                    tf.Best.Sort((a, b) => b.rank.CompareTo(a.rank));
                    if (tf.Best.Count > 3) tf.Best.RemoveRange(3, tf.Best.Count - 3);
                }
                foreach (var wa in watches)
                {
                    double best = 0; int photo = 1;
                    List<float[]> refs; lock (gate) { refs = new List<float[]> { wa.Emb }; refs.AddRange(wa.More); }
                    for (int pi = 0; pi < refs.Count; pi++) foreach (var e in compare) { double c = FaceModels.Cosine(refs[pi], e); if (c > best) { best = c; photo = pi + 1; } }
                    if (best < threshold) continue;
                    string ck = wa.Id + "|" + feed.CamId;
                    long now = Crypto.NowMs();
                    lock (gate)
                    {
                        long last;
                        if (lastAlert.TryGetValue(ck, out last) && now - last < CooldownMs) continue;
                        lastAlert[ck] = now;
                    }
                    feed.Matches++;
                    RaiseAlert(wa, feed.CamId, best, Picture.Bmp(FaceModels.FaceCrop(px, w, h, f, 128), 128, 128), utc, photo);
                }
            }
        }

        void RaiseAlert(Active wa, string cam, double score, byte[] crop, long utc, int photo = 1)
        {
            string id = "fa" + Crypto.NewToken(6).Replace("-", "x").Replace("_", "y");
            lock (gate) if (!active.Exists(a => a.Id == wa.Id)) return;   // ended meanwhile
            Db.InsertWatchAlert(id, wa.Id, cam, utc, Math.Round(score, 4), Seal(crop));
            Db.WatchAudit(wa.Id, "alert", "system", wa.Label, null, null, null, new Dictionary<string, object> {
                { "alertId", id }, { "camera", cam }, { "score", Math.Round(score, 3) }, { "threshold", Threshold }, { "matchedPhoto", photo } });
            host.Log("face watch: possible match for watch " + wa.Id + " on " + cam + " (score " + score.ToString("0.000", CultureInfo.InvariantCulture) + ")");
            var a = new Dictionary<string, object> {
                { "id", id }, { "watchId", wa.Id }, { "label", wa.Label }, { "camera", cam }, { "utc", utc }, { "score", Math.Round(score, 3) },
                { "severity", "High" }, { "faceMatch", true }, { "text", "Possible match: " + wa.Label }, { "matchedPhoto", photo } };
            lock (toCamWall) toCamWall.Enqueue((a, Crypto.NowMs()));
        }
    }
}
