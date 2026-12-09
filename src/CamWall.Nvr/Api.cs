// CamWall NVR - the web API (sessions from CamWall sign-on, a direct sign-in, or dev mode on loopback):
//   GET  /api/status                                   public: product, pairing, disk warning
//   POST /api/login, /api/logout                       direct sign-in from the account copy (AddonServer)
//   GET  /api/cameras, /api/hardware                   [view_recordings]
//   GET  /api/timeline?camera=&from=&to=&stream=       spans, gaps, events, notes [view_recordings]
//   GET  /api/segments?camera=&stream=&from=&to=       segment list for the MSE player [view_recordings]
//   GET  /api/play/{camera}/{utc}.m3u8?stream=&dur=&tc= HLS for Safari [view_recordings]
//   GET  /api/seg/{id}.mp4|.init.mp4|.m4s?tc=h264|av1&low=1&full=1  one segment (mesh viewers get low unless full=1) (or its HLS init/media part), HTTP ranges, optional transcode [view_recordings]
//   GET  /api/events?..., PATCH /api/events/{id}       [view_recordings]
//   POST /api/export, GET /api/exports, /api/exports/{id}/file|sidecar   [export_clips]
//   POST /api/notes, GET /api/notes                    [view_recordings]
//   GET  /api/clock?camera=                            offsets [view_recordings]
//   GET  /api/boxes?camera=&from=&to=                  CamWall AI's recorded detection boxes, for playback overlays [view_recordings]
//   /api/deployments...                                see Deployments.cs and Handoff.cs (usb, purge) [manage_deployments]
//   /api/import...                                     SD-card import, see Import.cs [manage_deployments]
//   /api/sd-fetch...                                   clips from camera SD cards, see SdFetch.cs
//   GET  /api/gps                                      GPS time source state (Gps.cs) [view_recordings]
//   GET  /relay/{camera}/{stream}/{variant}.mp4?k=     live fMP4 relay (token from /api/svc/relays, or a session)
// Signed service calls answered here: GET /api/svc/relays, POST /api/svc/events, POST /api/svc/audit (CamWall AI's face
// watch audit rows, copied into this audit log), GET /api/svc/deployment (the running deployment and its is_government flag),
// POST /api/svc/summaries (CamWall AI's periodic situational summaries, shown on the deployment page),
// GET /api/svc/deployment-policy (Contracts.cs).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;

namespace CamWall.Nvr
{
    public partial class NvrServer
    {
        bool Route(WebContext ctx)
        {
            string path = ctx.Request.Path, method = ctx.Request.HttpMethod;
            if (path == "/" || path == "/index.html") { SendFile(ctx, "index.html", "text/html; charset=utf-8"); return true; }
            if (path == "/api/status") { S.Json200(ctx, Status(ctx)); return true; }
            if (path.StartsWith("/relay/")) { Relay(ctx, path); return true; }
            if (!path.StartsWith("/api/")) return false;

            var s = CurrentSession(ctx);
            if (s == null) { S.WriteJson(ctx, 401, AddonServer.Err("Sign in, or open the NVR from a CamWall Recordings link.")); return true; }
            string[] seg = path.Substring(5).Split('/');
            try
            {
                switch (seg[0])
                {
                    case "cameras": if (Need(ctx, s, "view_recordings")) S.Json200(ctx, CamerasApi()); return true;
                    case "hardware": if (Need(ctx, s, "view_recordings")) S.Json200(ctx, Hardware()); return true;
                    case "search-link":
                        // the header's Search link: CamWall AI's search page with a 5-minute, one-use sign-on token for this
                        // user, so it works where a password sign-in is refused (across a radio link)
                        if (Need(ctx, s, "view_recordings"))
                        {
                            var ai = S.Peers.OfKind("ai");
                            if (ai == null) { S.WriteJson(ctx, 404, AddonServer.Err("CamWall AI is not paired.")); return true; }
                            var perms = s.Admin ? new List<string> { "view_recordings", "export_clips", "manage_deployments" } : new List<string>(s.Perms);
                            string token = SignOn.Issue(ai, s.User, s.Role, perms, 300);
                            var q = new List<string> { "t=" + Uri.EscapeDataString(token) };
                            foreach (var k in new[] { "deployment", "camera" }) { string v = ctx.Request.QueryString[k]; if (!string.IsNullOrEmpty(v)) q.Add(k + "=" + Uri.EscapeDataString(v)); }
                            S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "url", (ai.ViewerUrl ?? ai.ServiceUrl).TrimEnd('/') + "/search.html?" + string.Join("&", q) } });
                        }
                        return true;
                    case "camera-record":
                        // what a camera records, changed here but kept in CamWall's camera list (CamWall re-checks the admin)
                        if (method != "POST") { S.WriteJson(ctx, 405, AddonServer.Err("POST required")); return true; }
                        if (!s.Admin) { S.WriteJson(ctx, 403, AddonServer.Err("Only admins change what is recorded.")); return true; }
                        {
                            var b = S.Parse(S.ReadBody(ctx));
                            var body = new Dictionary<string, object> { { "camera", U.S(b, "camera") }, { "user", s.User ?? "" } };
                            if (U.B(b, "record") && !HasVideo(Camera(U.S(b, "camera")))) { Reply(ctx, SnapshotOnlyNote); return true; }
                            foreach (var k in new[] { "record", "recordStream", "recordMainWhen", "recordAudio" }) if (b.ContainsKey(k)) body[k] = b[k];
                            var r = S.CamWall.PostCameraRecord(body);
                            var d = Svc.JsonOf(r);
                            if (!r.Ok) { Reply(ctx, d != null && d.ContainsKey("error") ? U.S(d, "error") : "CamWall did not accept the change (" + (r.Error ?? "HTTP " + r.Status) + ")."); return true; }
                            Db.Audit(s.User, "camera.record", body);
                            S.SyncNow();   // fetch the new camera list now rather than at the next poll
                            Reply(ctx, null, d);
                        }
                        return true;
                    case "timeline": if (Need(ctx, s, "view_recordings")) S.Json200(ctx, Timeline(ctx)); return true;
                    case "segments": if (Need(ctx, s, "view_recordings")) S.Json200(ctx, SegmentsApi(ctx)); return true;
                    case "play": if (Need(ctx, s, "view_recordings")) Playlist(ctx, seg); return true;
                    case "seg": if (Need(ctx, s, "view_recordings")) Segment(ctx, seg); return true;
                    case "events":
                        if (!Need(ctx, s, "view_recordings")) return true;
                        if (seg.Length > 1 && (method == "PATCH" || method == "POST")) Reply(ctx, PatchEvent(s, seg[1], S.Parse(S.ReadBody(ctx))));
                        else S.Json200(ctx, EventsApi(ctx));
                        return true;
                    case "export":
                        if (Need(ctx, s, "export_clips") && method == "POST") { object data; string err = Export(s, S.Parse(S.ReadBody(ctx)), out data); Reply(ctx, err, data); }
                        return true;
                    case "exports":
                        if (!s.Can("export_clips") && !s.Can("manage_deployments")) { S.WriteJson(ctx, 403, AddonServer.Err("You don't have permission to export clips.")); return true; }
                        if (seg.Length >= 3) ExportFile(ctx, s, seg[1], seg[2]); else S.Json200(ctx, ExportsApi(ctx));
                        return true;
                    case "notes":
                        if (!Need(ctx, s, "view_recordings")) return true;
                        if (method == "POST") { object data; string err = AddNote(s, S.Parse(S.ReadBody(ctx)), out data); Reply(ctx, err, data); }
                        else S.Json200(ctx, NotesApi(ctx));
                        return true;
                    case "clock": if (Need(ctx, s, "view_recordings")) S.Json200(ctx, ClockApi(ctx)); return true;
                    case "boxes": if (Need(ctx, s, "view_recordings")) BoxesApi(ctx); return true;
                    case "deployments": DeploymentsRoute(ctx, s, seg, method); return true;
                    case "import": ImportRoute(ctx, s, seg, method); return true;            // SD-card import (Import.cs)
                    case "sd-fetch": SdFetchRoute(ctx, s, seg, method); return true;         // clips fetched from camera SD cards (SdFetch.cs)
                    case "gps": if (Need(ctx, s, "view_recordings")) S.Json200(ctx, GpsApi()); return true;
                    case "retention":
                        if (!s.Admin) { S.WriteJson(ctx, 403, AddonServer.Err("admins only")); return true; }
                        S.Json200(ctx, RetentionPass()); return true;
                    case "audit":
                        if (!s.Admin) { S.WriteJson(ctx, 403, AddonServer.Err("admins only")); return true; }
                        S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "audit", Db.Query("SELECT * FROM audit ORDER BY id DESC LIMIT 500") } }); return true;
                }
            }
            catch (Exception e) { Log("api " + path + ": " + e); try { S.WriteJson(ctx, 500, AddonServer.Err(e.Message)); } catch { } return true; }
            S.WriteJson(ctx, 404, AddonServer.Err("unknown: " + path));
            return true;
        }

        bool Need(WebContext ctx, Session s, string perm)
        {
            if (s.Can(perm)) return true;
            S.WriteJson(ctx, 403, AddonServer.Err("You don't have the " + perm.Replace('_', ' ') + " permission."));
            return false;
        }

        void Reply(WebContext ctx, string err, object data = null)
        {
            if (err != null) { S.WriteJson(ctx, 400, AddonServer.Err(err)); return; }
            var d = data as Dictionary<string, object> ?? new Dictionary<string, object> { { "data", data } };
            d["ok"] = true;
            S.Json200(ctx, d);
        }

        void SendFile(WebContext ctx, string name, string type)
        {
            string f = Path.Combine(S.AppDir, "www", name);
            if (!File.Exists(f)) { NotFound(ctx); return; }
            ctx.Response.SetHeader("Cache-Control", "no-cache");
            S.Bytes2(ctx, 200, type, File.ReadAllBytes(f));
        }

        static long Q(WebContext ctx, string k, long def) { return U.ParseUtc(ctx.Request.QueryString[k], def); }

        // ---------------------------------------------------------------- status and hardware
        Dictionary<string, object> Status(WebContext ctx)
        {
            var cw = S.Peers.CamWall();
            var s = CurrentSession(ctx);
            var running = Db.Row("SELECT id,name,time_confirm FROM deployments WHERE state='running' ORDER BY id DESC LIMIT 1");
            return new Dictionary<string, object> {
                { "ok", true }, { "product", "CamWall NVR" }, { "version", typeof(NvrServer).Assembly.GetName().Version.ToString(3) },
                { "id", S.Peers.MyId }, { "paired", cw != null }, { "camwall", cw == null ? null : cw.Name },
                { "ai", S.Peers.OfKind("ai") != null }, { "canPair", ctx.Request.IsLoopback },
                { "cameras", Cameras().Count }, { "recording", Recorders().Count(r => r.Running) },
                { "diskWarning", StorageWarning != null ? (DiskWarning != null ? DiskWarning + " " : "") + StorageWarning : DiskWarning }, { "freeGb", Math.Round(FreeBytes() / 1e9, 1) },
                { "streamGbPerHour", new Dictionary<string, object> { { "Main", Math.Round(EncoderPool.CapKbps("Main", 0, 0, U.S(Cfg, "quality", "Normal"), "av1", 0) * 3600 / 8e6, 3) },
                    { "Sub", Math.Round(EncoderPool.CapKbps("Sub", 0, 0, U.S(Cfg, "quality", "Normal"), "av1", 0) * 3600 / 8e6, 3) } } }, { "freePercent", Math.Round(FreePercent(), 1) }, { "devMode", DevMode },
                { "nowUtc", Crypto.NowMs() }, { "hostTime", HostTimeSource() }, { "gps", GpsSummary() }, { "mesh", IsMeshViewer(ctx) },
                // CamWall AI's viewer address, for the header's Search link (the AI's /search.html)
                { "aiViewerUrl", S.Peers.OfKind("ai") == null ? null : (S.Peers.OfKind("ai").ViewerUrl ?? S.Peers.OfKind("ai").ServiceUrl) },
                { "deployment", running == null ? null : new Dictionary<string, object> { { "id", running["id"] }, { "name", running["name"] } } },
                { "loggedIn", s != null }, { "user", s == null ? null : s.User }, { "role", s == null ? null : s.Role },
                { "perms", s == null ? new List<string>() : (s.Admin ? new List<string> { "view_recordings", "export_clips", "manage_deployments" } : s.Perms) } };
        }

        string HostTimeSource()
        {
            string gps = GpsTimeSource();
            if (gps != null) return gps;
            var r = Db.Row("SELECT time_confirm FROM deployments WHERE time_confirm IS NOT NULL ORDER BY id DESC LIMIT 1");
            if (r != null)
                try { var d = U.Json.Deserialize<Dictionary<string, object>>(U.S(r, "time_confirm")); return U.S(d, "source", "operator") + ", confirmed " + U.Iso(U.L(d, "utc")) + " by " + U.S(d, "by"); } catch { }
            return "host clock (not confirmed in a deployment)";
        }

        Dictionary<string, object> Hardware()
        {
            return new Dictionary<string, object> {
                { "ok", true }, { "ffmpeg", Ff.Ffmpeg }, { "ffmpegVersion", Ff.Version }, { "ffprobe", Ff.Ffprobe },
                { "ffmpegWarning", Ff.StartError.Length > 0 ? "ffmpeg can't start: " + Ff.StartError + " (checking again every few minutes)" : Ff.VersionWarning },
                { "encodersProbedUtc", Encoders.Probed ? new DateTimeOffset(Encoders.ProbedUtc).ToUnixTimeMilliseconds() : 0 },
                { "encoders", Encoders.Snapshot() }, { "sessionLimits", Encoders.SessionLimit },
                { "recorders", Recorders().Select(r => (object)r.Info()).ToList() }, { "archive", TranscodeStatus },
                { "mainKeep", new Dictionary<string, object> { { "kept", HeldKept }, { "dropped", HeldDropped }, { "mbFreed", HeldBytesDropped / 1048576 },
                    { "waiting", Db.Long("SELECT COUNT(*) FROM segments WHERE held=1") } } },
                { "copySegmentsWaiting", Db.Long("SELECT COUNT(*) FROM segments WHERE encoder='copy' AND transcoded=0 AND COALESCE(codec,'')<>'av1'") },
                { "clock", ClockStatus }, { "segmentSeconds", SegmentSeconds }, { "recordings", RecDir }, { "freePercent", Math.Round(FreePercent(), 1) },
                { "storage", StorageSummary() } };
        }

        // Recording rate over the last hour (or since recording began, if less), in GB per hour: all cameras, or a
        // deployment's kit.
        double RateGbPerHour(long? deployment)
        {
            long now = Crypto.NowMs(), since = now - 3600000;
            string cams = deployment == null ? "" : " AND camera_id IN (SELECT camera_id FROM deployment_cameras WHERE deployment_id=" + deployment.Value + ")";
            long bytes = Db.Long("SELECT COALESCE(SUM(bytes),0) FROM segments WHERE end_utc>@p0" + cams, since);
            long first = Db.Long("SELECT COALESCE(MIN(start_utc),0) FROM segments WHERE end_utc>@p0" + cams, since);
            long span = now - Math.Max(since, first);
            return bytes == 0 || span < 60000 ? 0 : bytes / 1e9 * 3600000.0 / span;
        }

        // used, limit and the estimates for one deployment: rate, hours until its limit, total at its planned end
        public Dictionary<string, object> DeploymentStorage(long id)
        {
            var d = Db.Row("SELECT name, state, storage_gb, when_full, end_utc FROM deployments WHERE id=@p0", id);
            double used = DeploymentBytes(id) / 1e9, limit = U.D(d, "storage_gb", 0);
            bool run = U.S(d, "state") == "running";
            double rate = run ? RateGbPerHour(id) : 0;
            long end = U.L(d, "end_utc", 0), now = Crypto.NowMs();
            return new Dictionary<string, object> {
                { "id", id }, { "name", U.S(d, "name") }, { "usedGb", Math.Round(used, 2) }, { "limitGb", d == null ? null : d["storage_gb"] }, { "whenFull", d == null ? null : d["when_full"] },
                { "state", LimitState(id) }, { "rateGbPerHour", Math.Round(rate, 3) },
                { "hoursToLimit", run && limit > 0 && rate > 0.0001 ? (object)Math.Round(Math.Max(0, limit - used) / rate, 1) : null },
                { "projectedGb", run && end > now && rate > 0 ? (object)Math.Round(used + rate * (end - now) / 3600000.0, 1) : null } };
        }

        // what the recordings use, per camera and stream, against the drive
        Dictionary<string, object> StorageSummary()
        {
            var cams = Db.Query("SELECT camera_id, stream, COUNT(*) n, SUM(bytes) bytes, MIN(start_utc) first FROM segments GROUP BY camera_id, stream ORDER BY SUM(bytes) DESC")
                         .Select(r => (object)new Dictionary<string, object> { { "camera", r["camera_id"] }, { "name", CamName(U.S(r, "camera_id")) }, { "stream", r["stream"] },
                             { "gb", Math.Round(U.L(r, "bytes") / 1e9, 2) }, { "segments", r["n"] }, { "firstUtc", r["first"] } }).ToList();
            var deps = Db.Query("SELECT id, name, storage_gb, when_full FROM deployments WHERE state='running'")
                         .Select(d => (object)DeploymentStorage(U.L(d, "id"))).ToList();
            long free = FreeBytes(), total = TotalBytes(RecDir);
            double rate = RateGbPerHour(null);
            double usable = (free - total * U.D(U.O(Cfg, "retention"), "diskGuardPercent", 10) / 100.0) / 1e9;   // before the disk guard starts deleting
            // what the retention settings mean at the current rate: the size of retention.days of footage, and how
            // many days the total limit (or the drive) actually leaves room for
            bool capped;
            double days = U.D(U.O(Cfg, "retention"), "days", 30), cap = TotalCapGb(out capped);
            double atLimit = rate * 24 * days;
            double room = cap > 0 ? cap : Math.Max(0, usable + Db.Long("SELECT COALESCE(SUM(bytes),0) FROM segments") / 1e9);
            return new Dictionary<string, object> {
                { "retentionDays", days }, { "totalCapGb", cap }, { "totalCapDefault", TotalCapIsDefault }, { "totalCapToRoom", capped },
                { "halfDriveGb", total > 0 ? (object)Math.Round(total * 0.5 / 1e9) : null }, { "guardPercent", U.D(U.O(Cfg, "retention"), "diskGuardPercent", 10) },
                { "estimateAtRetentionGb", rate > 0.0001 ? (object)Math.Round(atLimit, 1) : null },
                { "daysKept", rate > 0.0001 ? (object)Math.Round(Math.Min(days, room / (rate * 24)), 1) : null },
                { "rateGbPerHour", Math.Round(rate, 3) }, { "hoursUntilGuard", rate > 0.0001 ? (object)Math.Round(Math.Max(0, usable) / rate, 1) : null },
                { "recordingsGb", Math.Round(Db.Long("SELECT COALESCE(SUM(bytes),0) FROM segments") / 1e9, 2) }, { "freeGb", Math.Round(free / 1e9, 1) },
                { "totalGb", Math.Round(total / 1e9, 1) }, { "cameras", cams }, { "running", deps }, { "warning", StorageWarning ?? DiskWarning } };
        }

        Dictionary<string, object> CamerasApi()
        {
            var list = new List<object>();
            var stored = Db.Query("SELECT camera_id, stream, COUNT(*) n, MIN(start_utc) first, MAX(end_utc) last, SUM(bytes) bytes FROM segments GROUP BY camera_id, stream");
            var ids = new HashSet<string>(Cameras().Select(c => U.S(c, "id")), StringComparer.OrdinalIgnoreCase);
            foreach (var r in stored) ids.Add(U.S(r, "camera_id"));
            foreach (var id in ids.OrderBy(x => CamName(x)))
            {
                var c = Camera(id);
                list.Add(new Dictionary<string, object> {
                    { "id", id }, { "name", CamName(id) }, { "recordMode", c == null ? null : RecordModeOf(c) }, { "tz", c == null ? null : U.S(c, "tz") },
                    { "mainWhen", MainWhen(id) }, { "noVideo", c != null && !HasVideo(c) },
                    // CamWall's own recording settings for the camera, and the running deployment whose kit overrides them
                    { "record", c == null ? null : (object)U.B(c, "record") }, { "recordStream", c == null ? null : U.S(c, "recordStream", "Sub") },
                    { "recordMainWhen", c == null ? null : MainWhenOf(U.S(c, "recordMainWhen")) }, { "recordAudio", c == null ? null : (object)U.B(c, "recordAudio") },
                    { "kitOverride", Db.Row("SELECT d.name, dc.record_mode, dc.main_when FROM deployment_cameras dc JOIN deployments d ON d.id=dc.deployment_id WHERE d.state='running' AND dc.camera_id=@p0 ORDER BY d.id DESC LIMIT 1", id) },
                    // the continuous stream first (the player opens the first): Sub when the main stream is kept only around triggers
                    { "streams", stored.Where(r => string.Equals(U.S(r, "camera_id"), id, StringComparison.OrdinalIgnoreCase))
                        .OrderBy(r => MainWhen(id) != "always" && U.S(r, "stream") == "Main" ? 1 : 0).Select(r => (object)new Dictionary<string, object> {
                        { "stream", r["stream"] }, { "segments", r["n"] }, { "firstUtc", r["first"] }, { "lastUtc", r["last"] }, { "bytes", r["bytes"] } }).ToList() },
                    { "recorders", Recorders().Where(x => string.Equals(x.Spec.CamId, id, StringComparison.OrdinalIgnoreCase)).Select(x => (object)x.Info()).ToList() } });
            }
            return new Dictionary<string, object> { { "ok", true }, { "cameras", list } };
        }

        // ---------------------------------------------------------------- timeline
        string StreamFor(string cam, string want)
        {
            if (!string.IsNullOrEmpty(want)) return want;
            var streams = Db.Query("SELECT DISTINCT stream FROM segments WHERE camera_id=@p0", cam).Select(r => U.S(r, "stream")).ToList();
            return streams.Contains("Main") ? "Main" : streams.FirstOrDefault() ?? "Sub";
        }

        Dictionary<string, object> Timeline(WebContext ctx)
        {
            string cam = ctx.Request.QueryString["camera"];
            long now = Crypto.NowMs(), to = Q(ctx, "to", now), from = Q(ctx, "from", to - Day);
            string stream = StreamFor(cam, ctx.Request.QueryString["stream"]);
            var spans = new List<object>();
            long ss = -1, se = -1, bytes = 0;
            foreach (var r in Db.Query("SELECT start_utc, end_utc, bytes FROM segments WHERE camera_id=@p0 AND stream=@p1 AND end_utc>@p2 AND start_utc<@p3 ORDER BY start_utc", cam, stream, from, to))
            {
                long a = U.L(r, "start_utc"), b = U.L(r, "end_utc");
                bytes += U.L(r, "bytes");
                if (ss >= 0 && a - se <= 1500) { se = Math.Max(se, b); continue; }
                if (ss >= 0) spans.Add(new object[] { ss, se });
                ss = a; se = b;
            }
            if (ss >= 0) spans.Add(new object[] { ss, se });
            var gaps = Db.Query("SELECT start_utc, COALESCE(end_utc,@p3) end_utc, reason FROM gaps WHERE camera_id=@p0 AND (stream=@p1 OR stream IS NULL) AND COALESCE(end_utc,@p3)>@p2 AND start_utc<@p4",
                                cam, stream, from, now, to);
            var events = Db.Query("SELECT id, start_utc, end_utc, alert, severity, review_state, score, source FROM events WHERE camera_id=@p0 AND COALESCE(end_utc,start_utc)>=@p1 AND start_utc<@p2 ORDER BY start_utc LIMIT 2000", cam, from, to);
            var notes = Db.Query("SELECT id, utc, author, text, deployment_id FROM notes WHERE (camera_id=@p0 OR camera_id IS NULL) AND utc>=@p1 AND utc<@p2 ORDER BY utc", cam, from, to);
            // imported footage whose time couldn't be checked against the camera's clock-offset log
            var unverified = Db.Query("SELECT start_utc, end_utc, import_id FROM segments WHERE camera_id=@p0 AND stream=@p1 AND time_unverified=1 AND end_utc>@p2 AND start_utc<@p3 ORDER BY start_utc LIMIT 2000", cam, stream, from, to)
                               .Select(r => (object)new object[] { r["start_utc"], r["end_utc"] }).ToList();
            var streams = Db.Query("SELECT DISTINCT stream FROM segments WHERE camera_id=@p0", cam).Select(r => (object)U.S(r, "stream")).ToList();
            return new Dictionary<string, object> {
                { "ok", true }, { "camera", cam }, { "name", CamName(cam) }, { "stream", stream }, { "streams", streams }, { "from", from }, { "to", to }, { "nowUtc", now },
                { "spans", spans }, { "bytes", bytes }, { "gaps", gaps }, { "events", events }, { "notes", notes }, { "unverified", unverified }, { "faceMarks", FaceMarks(ctx, cam, from, to) } };
        }

        // Face watch matches on this camera, for users with face_search only: asked of CamWall AI with a token for the
        // user, which the AI re-checks against its own account copy. Null when the user may not see them or no AI answers.
        List<object> FaceMarks(WebContext ctx, string cam, long from, long to)
        {
            var s = CurrentSession(ctx);
            var ai = S.Peers.OfKind("ai");
            if (s == null || ai == null || !s.Can("face_search") || string.IsNullOrEmpty(cam)) return null;
            var perms = new List<string>(s.Perms); if (!perms.Contains("face_search")) perms.Add("face_search");
            string actor = SignOn.Issue(ai, s.User, s.Role, perms, 120);
            var r = Svc.Call(ai, S.Peers.MyId, "GET", "/api/svc/watch-marks?camera=" + Uri.EscapeDataString(cam) + "&from=" + from + "&to=" + to +
                             "&actor=" + Uri.EscapeDataString(actor), null, 5000);
            var d = r.Ok ? Svc.JsonOf(r) : null;
            return d != null && d.ContainsKey("marks") ? d["marks"] as List<object> : null;
        }

        Dictionary<string, object> SegmentsApi(WebContext ctx)
        {
            string cam = ctx.Request.QueryString["camera"];
            long now = Crypto.NowMs(), from = Q(ctx, "from", now - 600000), to = Q(ctx, "to", from + 600000);
            string stream = StreamFor(cam, ctx.Request.QueryString["stream"]);
            var list = Db.Query("SELECT id, start_utc, end_utc, mime, codec, bytes, init_bytes, width, height, encoder, audio, source, time_unverified FROM segments WHERE camera_id=@p0 AND stream=@p1 AND end_utc>@p2 AND start_utc<@p3 ORDER BY start_utc LIMIT 500",
                                cam, stream, from, to);
            return new Dictionary<string, object> { { "ok", true }, { "camera", cam }, { "stream", stream }, { "segments", list }, { "mesh", IsMeshViewer(ctx) } };
        }

        // ---------------------------------------------------------------- HLS (Safari) and segments (MSE)
        void Playlist(WebContext ctx, string[] seg)
        {
            if (seg.Length < 3 || !seg[2].EndsWith(".m3u8")) { NotFound(ctx); return; }
            string cam = Uri.UnescapeDataString(seg[1]);
            long utc = U.ParseUtc(seg[2].Substring(0, seg[2].Length - 5), Crypto.NowMs() - 60000);
            long dur = (long)Math.Min(4 * 3600, Math.Max(60, U.L(new Dictionary<string, object> { { "d", ctx.Request.QueryString["dur"] } }, "d", 1800))) * 1000;
            string stream = StreamFor(cam, ctx.Request.QueryString["stream"]);
            var list = Db.Query("SELECT id, start_utc, end_utc, run_id, media_start, init_hash FROM segments WHERE camera_id=@p0 AND stream=@p1 AND end_utc>@p2 AND start_utc<@p3 ORDER BY start_utc LIMIT 2000", cam, stream, utc, utc + dur);
            string q = "";
            foreach (var k in new[] { "tc", "low", "full" }) if (!string.IsNullOrEmpty(ctx.Request.QueryString[k])) q += "&" + k + "=" + Uri.EscapeDataString(ctx.Request.QueryString[k]);
            var sb = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:7\n");
            double maxDur = 1;
            foreach (var r in list) maxDur = Math.Max(maxDur, (U.L(r, "end_utc") - U.L(r, "start_utc")) / 1000.0);
            sb.Append("#EXT-X-TARGETDURATION:" + (int)Math.Ceiling(maxDur) + "\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-INDEPENDENT-SEGMENTS\n");
            // Every segment file restarts its timestamps at 0. Consecutive segments of one recorder run with the same
            // init part play as one timeline: one EXT-X-MAP, no discontinuity, and their media parts are served with
            // the run's own decode times (hls=1). A new run, another init or a gap starts over with a discontinuity
            // and its own MAP, which makes players reset decoders. Transcodes (tc, low) of one run share an init too:
            // the same encoder and settings for the whole run (TranscodedSegment), so they join the same way.
            string prevRun = null, prevHash = null; long prevEnd = 0;
            bool first = true;
            foreach (var r in list)
            {
                long id = U.L(r, "id"), a = U.L(r, "start_utc"), b = U.L(r, "end_utc");
                string run = U.S(r, "run_id"), hash = U.S(r, "init_hash");
                bool timed = run != null && hash != null && r.ContainsKey("media_start") && r["media_start"] != null;
                bool cont = timed && !first && run == prevRun && hash == prevHash && Math.Abs(a - prevEnd) <= 1500;
                if (!first && !cont) sb.Append("#EXT-X-DISCONTINUITY\n");
                first = false;
                sb.Append("#EXT-X-PROGRAM-DATE-TIME:" + U.Iso(a) + "\n");
                if (!cont) sb.Append("#EXT-X-MAP:URI=\"/api/seg/" + id + ".mp4?part=init" + q + "\"\n");
                sb.Append("#EXTINF:" + ((b - a) / 1000.0).ToString("0.000", U.Inv) + ",\n/api/seg/" + id + ".mp4?part=media" + (timed ? "&hls=1" : "") + q + "\n");
                prevRun = timed ? run : null; prevHash = hash; prevEnd = b;
            }
            sb.Append("#EXT-X-ENDLIST\n");
            ctx.Response.SetHeader("Cache-Control", "no-cache");
            S.Bytes2(ctx, 200, "application/vnd.apple.mpegurl", Encoding.UTF8.GetBytes(sb.ToString()));
        }

        void Segment(WebContext ctx, string[] seg)
        {
            // /api/seg/{id}.mp4 (whole segment), {id}.init.mp4 and {id}.m4s (HLS init and media parts)
            long id;
            string part = ctx.Request.QueryString["part"];
            string idText = seg.Length < 2 ? "" : seg[1];
            if (idText.EndsWith(".init.mp4")) { part = "init"; idText = idText.Substring(0, idText.Length - 9); }
            else if (idText.EndsWith(".m4s")) { part = "media"; idText = idText.Substring(0, idText.Length - 4); }
            else if (idText.EndsWith(".mp4")) idText = idText.Substring(0, idText.Length - 4);
            if (!long.TryParse(idText, out id)) { NotFound(ctx); return; }
            var r = Db.Row("SELECT * FROM segments WHERE id=@p0", id);
            if (r == null) { NotFound(ctx); return; }
            string file = FullPath(U.S(r, "path"));
            string mime = U.S(r, "mime");
            string tc = ctx.Request.QueryString["tc"];
            // mesh viewers get the reduced transcode unless they asked for full quality
            bool low = ctx.Request.QueryString["full"] != "1" && (ctx.Request.QueryString["low"] == "1" || IsMeshViewer(ctx));
            string codec = U.S(r, "codec");
            if (low && string.IsNullOrEmpty(tc)) tc = codec == "av1" ? "av1" : "h264";
            if ((!string.IsNullOrEmpty(tc) && tc != codec) || low)
            {
                string err;
                file = TranscodedSegment(r, tc, low, out err);
                if (file == null) { S.WriteJson(ctx, 500, AddonServer.Err(err)); return; }
                long ib; int fr; Mp4.Inspect(file, out ib, out fr, out mime);
            }
            // HLS media part of a recorder run (see Playlist): on the run's timeline, not from 0 (a transcode starts at
            // 0 like its segment)
            double shift = 0;
            if (part == "media" && ctx.Request.QueryString["hls"] == "1" && r["media_start"] != null && U.S(r, "run_id") != null)
                shift = Math.Max(0, U.D(r, "media_start"));
            ServeFile(ctx, file, part == "media" ? "video/iso.segment" : "video/mp4", part, mime, shift);
        }

        // Serve a file with HTTP range support. part=init|media splits a fragmented MP4 at its first moof (HLS).
        // shiftSec: the media part's decode times are moved that much later (HLS, one timeline per recorder run).
        void ServeFile(WebContext ctx, string file, string type, string part, string mime, double shiftSec = 0)
        {
            Stream f;
            try { f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch { NotFound(ctx); return; }
            using (f)
            {
                long baseOff = 0, len = f.Length;
                if (part == "init" || part == "media")
                {
                    long ib; int fr; string m;
                    Mp4.Inspect(file, out ib, out fr, out m);
                    if (ib <= 0) ib = len;
                    if (part == "init") len = ib; else { baseOff = ib; len -= ib; }
                    if (part == "media" && shiftSec > 0 && ib < f.Length && len < 256L << 20)
                    {
                        // a segment is a few MB: patched in memory
                        var all = new byte[f.Length];
                        f.Position = 0; f.ReadAtLeast(all, all.Length, false);
                        var init = new byte[ib]; Buffer.BlockCopy(all, 0, init, 0, (int)ib);
                        var media = new byte[len]; Buffer.BlockCopy(all, (int)ib, media, 0, (int)len);
                        Mp4.ShiftDecodeTimes(media, Mp4.Timescales(init), shiftSec);
                        f.Dispose();   // the file is closed here; the in-memory copy needs no disposing
#pragma warning disable CS0728
                        f = new MemoryStream(media, false);
#pragma warning restore CS0728
                        baseOff = 0;
                    }
                }
                long start = 0, end = len - 1;
                string range = ctx.Request.Header("Range");
                bool partial = false;
                if (!string.IsNullOrEmpty(range) && range.StartsWith("bytes="))
                {
                    var p = range.Substring(6).Split(',')[0].Split('-');
                    long a, b;
                    if (p[0].Length == 0 && long.TryParse(p[1], out b)) { start = Math.Max(0, len - b); }
                    else if (long.TryParse(p[0], out a)) { start = a; if (p.Length > 1 && long.TryParse(p[1], out b)) end = Math.Min(b, len - 1); }
                    if (start >= len || start > end)
                    {
                        ctx.Response.SetHeader("Content-Range", "bytes */" + len);
                        S.Bytes2(ctx, 416, "text/plain", new byte[0]); return;
                    }
                    partial = true;
                }
                ctx.Response.StatusCode = partial ? 206 : 200;
                ctx.Response.ContentType = type;
                ctx.Response.SetHeader("Accept-Ranges", "bytes");
                ctx.Response.SetHeader("Cache-Control", "private, max-age=3600");
                if (mime != null) ctx.Response.SetHeader("X-Mime", mime);
                if (partial) ctx.Response.SetHeader("Content-Range", "bytes " + start + "-" + end + "/" + len);
                ctx.Response.ContentLength = end - start + 1;
                f.Position = baseOff + start;
                var buf = new byte[65536];
                long left = end - start + 1;
                while (left > 0)
                {
                    int n = f.Read(buf, 0, (int)Math.Min(buf.Length, left));
                    if (n <= 0) break;
                    ctx.Response.OutputStream.Write(buf, 0, n);
                    left -= n;
                }
            }
        }

        // The reduced (mesh) tier's bit rate: meshKbpsAv1 (150) / meshKbpsH264 (300) at 360p, scaled by picture area
        // for another meshHeight, and never more than half of the segment's own rate, so it is always much smaller.
        // The recording's rate is the run's first segment's, so every segment of a run gets the same settings (one init).
        int LowKbps(Dictionary<string, object> r, string codec)
        {
            double conf = codec == "h264" ? U.L(Cfg, "meshKbpsH264", 300) : U.L(Cfg, "meshKbpsAv1", 150) * (codec == "hevc" ? 1.4 : 1.0);
            conf *= Math.Pow(MeshHeight / 360.0, 2);
            string run = U.S(r, "run_id");
            if (run != null)
            {
                var f = Db.Row("SELECT start_utc, end_utc, bytes FROM segments WHERE camera_id=@p0 AND stream=@p1 AND run_id=@p2 ORDER BY start_utc LIMIT 1",
                               U.S(r, "camera_id"), U.S(r, "stream"), run);
                if (f != null) r = f;
            }
            long ms = U.L(r, "end_utc") - U.L(r, "start_utc"), bytes = U.L(r, "bytes");
            if (ms > 0 && bytes > 0) conf = Math.Min(conf, Math.Max(40, bytes * 8.0 / ms * 0.5));   // bytes per ms * 8 = kbit/s
            return (int)Math.Max(40, Math.Round(conf));
        }

        // On-the-fly transcode of one segment (browsers that can't decode the stored codec, and mesh viewers),
        // cached for an hour. Mesh viewers get 640x360 at 150-300 kbit/s (at most half of the recording's own rate).
        readonly SemaphoreSlim tcSem = new SemaphoreSlim(2);
        readonly Dictionary<string, object> tcLocks = new Dictionary<string, object>();
        int tcCount;

        string TranscodedSegment(Dictionary<string, object> r, string codec, bool low, out string err)
        {
            err = null;
            if (codec != "h264" && codec != "av1" && codec != "hevc") codec = "h264";
            long id = U.L(r, "id");
            string dir = Path.Combine(CacheDir, "tc");
            Directory.CreateDirectory(dir);
            string key = id + "-" + codec + (low ? "-low" : "") + "-r";   // -r: run-stable settings (older cached files lack it)
            string outFile = Path.Combine(dir, key + ".mp4");
            object l;
            lock (tcLocks) { if (!tcLocks.TryGetValue(key, out l)) tcLocks[key] = l = new object(); }
            lock (l)
            {
                if (File.Exists(outFile)) return outFile;
                string enc = Encoders.BestFor(codec, true);
                if (enc == null) { err = "no " + codec + " encoder"; return null; }
                int cap = low ? LowKbps(r, codec) : EncoderPool.CapKbps(U.S(r, "stream"), (int)U.L(r, "width"), (int)U.L(r, "height"), "High", codec, 0);
                tcSem.Wait();
                try
                {
                    string tmp = outFile + ".tmp";
                    Func<bool, ProcResult> run = soft => Ff.Run(Ff.Ffmpeg, "-hide_banner -loglevel error -nostdin " + Encoders.InputArgs(enc, soft) + "-i " + Ff.Q(FullPath(U.S(r, "path"))) + " -map 0:v:0 -map 0:a? -c:a copy " +
                                     EncoderPool.Filter(enc, "", low ? MeshHeight : 0) + Encoders.Args(enc, "Normal", cap) + " -flags +global_header -video_track_timescale 90000 " +
                                     "-f mp4 -movflags +frag_keyframe+empty_moov+default_base_moof -y " + Ff.Q(tmp), 60000);
                    var res = run(false);
                    if (res.Exit != 0 && Encoders.InputArgs(enc).Contains("-hwaccel")) res = run(true);   // hardware decoding failed: software decoding
                    if (res.Exit != 0 || !File.Exists(tmp)) { err = "transcode failed: " + Ff.FirstError(res.Err, enc); try { File.Delete(tmp); } catch { } return null; }
                    File.Move(tmp, outFile, true);
                }
                finally { tcSem.Release(); }
            }
            if (Interlocked.Increment(ref tcCount) % 50 == 0)
                try { foreach (var f in Directory.GetFiles(dir)) if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddHours(-1)) File.Delete(f); } catch { }
            return outFile;
        }

        // Viewers in the AREDN ranges (meshNetworks, default 10.0.0.0/8) that aren't on a directly attached network,
        // the same idea as CamWall's allowed-networks lists. "meshLoopback": true treats this computer as a mesh
        // viewer too (for testing the reduced playback without a second computer).
        int MeshHeight { get { return (int)Math.Max(144, Math.Min(1080, U.L(Cfg, "meshHeight", 360))); } }
        bool IsMeshViewer(WebContext ctx)
        {
            var ip = ctx.Request.RemoteAddress;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip)) return U.B(Cfg, "meshLoopback");
            if (Net.OnLocalLan(ip)) return false;
            var nets = U.A(Cfg, "meshNetworks").Select(x => Convert.ToString(x)).ToList();
            if (!Cfg.ContainsKey("meshNetworks")) nets.Add("10.0.0.0/8");
            foreach (var n in nets)
                try { if (IPNetwork.Parse(n).Contains(ip)) return true; } catch { }
            return false;
        }

        // ---------------------------------------------------------------- events
        Dictionary<string, object> EventsApi(WebContext ctx)
        {
            var qs = ctx.Request.QueryString;
            var where = new List<string>(); var args = new List<object>();
            Action<string, object> add = (cond, v) => { where.Add(cond.Replace("?", "@p" + args.Count)); args.Add(v); };
            if (!string.IsNullOrEmpty(qs["deployment"])) add("deployment_id=?", long.Parse(qs["deployment"]));
            if (!string.IsNullOrEmpty(qs["camera"])) add("camera_id=?", qs["camera"]);
            if (!string.IsNullOrEmpty(qs["severity"])) add("severity=?", qs["severity"]);
            if (!string.IsNullOrEmpty(qs["state"])) add("review_state=?", qs["state"]);
            if (!string.IsNullOrEmpty(qs["label"])) add("alert=?", qs["label"]);
            if (!string.IsNullOrEmpty(qs["from"])) add("COALESCE(end_utc,start_utc)>=?", Q(ctx, "from", 0));
            if (!string.IsNullOrEmpty(qs["to"])) add("start_utc<?", Q(ctx, "to", 0));
            long limit = Math.Min(2000, U.L(new Dictionary<string, object> { { "l", qs["limit"] } }, "l", 500));
            var list = Db.Query("SELECT * FROM events" + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "") + " ORDER BY start_utc DESC LIMIT " + limit, args.ToArray());
            foreach (var e in list) e["cameraName"] = CamName(U.S(e, "camera_id"));
            return new Dictionary<string, object> { { "ok", true }, { "events", list } };
        }

        static readonly string[] ReviewStates = { "New", "Reviewed", "Escalated", "Dismissed" };

        string PatchEvent(Session s, string idStr, Dictionary<string, object> b)
        {
            long id; if (!long.TryParse(idStr, out id)) return "bad event id";
            string st = U.S(b, "state");
            if (!ReviewStates.Contains(st)) return "state must be one of " + string.Join(", ", ReviewStates);
            if (Db.Exec("UPDATE events SET review_state=@p1, reviewer=@p2, reviewed_utc=@p3 WHERE id=@p0", id, st, s.User, Crypto.NowMs()) == 0) return "no such event";
            Db.Audit(s.User, "event.review", new Dictionary<string, object> { { "event", id }, { "state", st } });
            return null;
        }

        // CamWall AI (or another peer) posts events: {events:[{id, camera|cameraId, startUtc, endUtc, label|alert,
        // severity, score, trackIds, ai|description}]}. Upserted by (source, id).
        int StoreEvents(Peer from, Dictionary<string, object> b)
        {
            int n = 0;
            foreach (var o in U.A(b, "events"))
            {
                var e = o as Dictionary<string, object>;
                if (e == null) continue;
                string cam = U.S(e, "cameraId", U.S(e, "camera"));
                long start = U.ParseUtc(U.S(e, "startUtc", U.S(e, "start", U.S(e, "utc"))), 0);
                if (cam == null || start == 0) continue;
                long end = U.ParseUtc(U.S(e, "endUtc", U.S(e, "end")), start);
                string ext = U.S(e, "id", cam + "-" + start);
                string src = from.Kind ?? from.Id;
                object ai = e.ContainsKey("ai") ? e["ai"] : e.ContainsKey("description") ? e["description"] : null;
                object tracks = e.ContainsKey("trackIds") ? e["trackIds"] : null;
                long dep = DeploymentAt(cam, start);
                var existing = Db.Row("SELECT id FROM events WHERE source=@p0 AND ext_id=@p1", src, ext);
                if (existing != null)
                    Db.Exec("UPDATE events SET end_utc=@p1, alert=@p2, severity=@p3, score=COALESCE(@p4, score), track_ids=COALESCE(@p5, track_ids), ai_json=COALESCE(@p6, ai_json) WHERE id=@p0",
                            U.L(existing, "id"), end, U.S(e, "label", U.S(e, "alert")), U.S(e, "severity", "low"), e.ContainsKey("score") ? (object)U.D(e, "score") : null,
                            tracks == null ? null : U.Json.Serialize(tracks), ai == null ? null : U.Json.Serialize(ai));
                else
                    Db.Exec("INSERT INTO events(ext_id,source,deployment_id,camera_id,start_utc,end_utc,alert,severity,score,track_ids,review_state,ai_json,created_utc) VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8,@p9,'New',@p10,@p11)",
                            ext, src, dep > 0 ? (object)dep : null, cam, start, end, U.S(e, "label", U.S(e, "alert")), U.S(e, "severity", "low"), U.D(e, "score"),
                            tracks == null ? null : U.Json.Serialize(tracks), ai == null ? null : U.Json.Serialize(ai), Crypto.NowMs());
                n++;
            }
            return n;
        }

        // ---------------------------------------------------------------- service calls answered by the NVR
        // AddonServer's OnServiceCall: the call is already verified and time-stamped.
        bool OwnService(WebContext ctx, byte[] body, Peer caller, string name)
        {
            if (name == "audit") { SvcAudit(ctx, caller, body); return true; }
            if (name == "deployment") { SvcDeployment(ctx); return true; }
            if (name.StartsWith("deployment-policy")) { SvcDeploymentPolicy(ctx, caller); return true; }   // Contracts.cs
            if (name == "summaries") { SvcSummaries(ctx, caller, body); return true; }
            if (name != "relays" && name != "events") return false;
            if (name == "relays") { S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "relays", Relays(ctx) } }); return true; }
            int n = StoreEvents(caller, S.Parse(body));
            S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "stored", n } });
            return true;
        }

        // POST /api/svc/audit {entries:[{utc, user, action, detail}]} from CamWall AI (face watch steps). Stored as they
        // are, each action prefixed with nothing more than what the AI sent ("facewatch.start", "facewatch.alert"...).
        void SvcAudit(WebContext ctx, Peer caller, byte[] body)
        {
            if (caller.Kind != "ai") { S.WriteJson(ctx, 403, AddonServer.Err("only CamWall AI sends audit rows")); return; }
            object el; var b = S.Parse(body);
            int n = 0;
            // one row {user, action, detail, utc?} (CamWall AI's search entries), or a batch {entries:[...]}
            if (!b.ContainsKey("entries") && b.ContainsKey("action")) b["entries"] = new List<object> { new Dictionary<string, object>(b) };
            if (b.TryGetValue("entries", out el) && el is List<object>)
                foreach (var o in (List<object>)el)
                {
                    var e = o as Dictionary<string, object>;
                    string action = U.S(e, "action");
                    if (e == null || string.IsNullOrEmpty(action)) continue;
                    if (action.Length > 60) action = action.Substring(0, 60);
                    long utc = U.L(e, "utc");
                    if (utc <= 0) utc = Crypto.NowMs();
                    object det; e.TryGetValue("detail", out det);
                    var d = det as Dictionary<string, object> ?? new Dictionary<string, object>();
                    if (det != null && !(det is Dictionary<string, object>)) d["text"] = Convert.ToString(det, CultureInfo.InvariantCulture);
                    d["aiUtc"] = utc; d["aiPeer"] = caller.Id;
                    Db.Exec("INSERT INTO audit(utc,user,action,detail_json) VALUES(@p0,@p1,@p2,@p3)", utc - caller.ClockOffsetMs, U.S(e, "user", "system"), action, U.Json.Serialize(d));
                    n++;
                }
            S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "stored", n } });
        }

        // POST /api/svc/summaries {summaries:[{id, level ("15min"...), startUtc, endUtc, text, eventIds:[...], model, deploymentId?}]}
        // from CamWall AI. Stored in summaries, tied to the deployment given, else the one running; the same period and
        // level again replaces the earlier text. Times are the AI's, like its events.
        void SvcSummaries(WebContext ctx, Peer caller, byte[] body)
        {
            if (caller.Kind != "ai") { S.WriteJson(ctx, 403, AddonServer.Err("only CamWall AI sends summaries")); return; }
            var running = Db.Row("SELECT id FROM deployments WHERE state='running' ORDER BY id DESC LIMIT 1");
            int n = 0;
            foreach (var o in U.A(S.Parse(body), "summaries"))
            {
                var e = o as Dictionary<string, object>;
                string text = U.S(e, "text");
                long start = U.L(e, "startUtc"), end = U.L(e, "endUtc");
                if (e == null || string.IsNullOrWhiteSpace(text) || start <= 0 || end < start) continue;
                if (text.Length > 4000) text = text.Substring(0, 4000);
                string level = U.S(e, "level", "summary");
                if (level.Length > 20) level = level.Substring(0, 20);
                long dep = U.L(e, "deploymentId", 0);
                if (dep <= 0 && running != null) dep = U.L(running, "id");
                object ev = e.ContainsKey("eventIds") ? e["eventIds"] : null;
                var meta = new Dictionary<string, object> { { "id", U.S(e, "id") }, { "model", U.S(e, "model") }, { "eventIds", ev } };
                var have = Db.Row("SELECT id FROM summaries WHERE start_utc=@p0 AND end_utc=@p1 AND level=@p2", start, end, level);
                if (have != null) Db.Exec("UPDATE summaries SET text=@p1, event_ids=@p2, deployment_id=@p3 WHERE id=@p0", U.L(have, "id"), text, U.Json.Serialize(meta), dep > 0 ? (object)dep : null);
                else Db.Exec("INSERT INTO summaries(deployment_id,level,start_utc,end_utc,text,event_ids) VALUES(@p0,@p1,@p2,@p3,@p4,@p5)",
                             dep > 0 ? (object)dep : null, level, start, end, text, U.Json.Serialize(meta));
                n++;
            }
            S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "stored", n } });
        }

        // GET /api/svc/deployment: {ok, deployment: {id, name, isGovernment, agency, faceMode, faceBasis, faceRef} | null}
        void SvcDeployment(WebContext ctx)
        {
            var d = Db.Row("SELECT id,name,is_government,agency,face_mode,face_basis,face_ref,reid_allowed,jurisdiction,face_ack FROM deployments WHERE state='running' ORDER BY id DESC LIMIT 1");
            object dep = d == null ? null : new Dictionary<string, object> {
                { "id", Convert.ToString(d["id"], CultureInfo.InvariantCulture) }, { "name", d["name"] }, { "isGovernment", d["is_government"] != null && Convert.ToInt64(d["is_government"]) != 0 },
                { "agency", d["agency"] }, { "faceMode", d["face_mode"] }, { "faceBasis", d["face_basis"] }, { "faceRef", d["face_ref"] }, { "reidAllowed", ReidAllowed(d) },
                { "jurisdiction", JurisdictionOf(d) }, { "faceAck", FaceAckOf(d) } };
            S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "deployment", dep } });
        }

        // ---------------------------------------------------------------- live relay
        byte[] relayKey;
        byte[] RelayKey
        {
            get
            {
                if (relayKey != null) return relayKey;
                string f = Path.Combine(S.DataDir, "relay.key");
                try
                {
                    string stored = File.Exists(f) ? Secrets.Unprotect(File.ReadAllText(f)) : null;
                    if (stored != null) relayKey = Crypto.B64UrlDecode(stored);
                }
                catch { }
                if (relayKey == null || relayKey.Length != 32)
                {
                    relayKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
                    try { File.WriteAllText(f, Secrets.Protect(Crypto.B64Url(relayKey))); } catch { }
                }
                return relayKey;
            }
        }
        string RelayToken(string cam, string stream, string variant) { return Crypto.Hmac(RelayKey, "relay|" + cam + "|" + stream + "|" + variant).Substring(0, 22); }

        // {cameraId, stream, variant: "source" | "av1" | "hevc" | "h264", codec, mime, url}. "source" is the camera's own
        // stream (for analysis); the encoded variant is the recorder's single encode (for viewers through CamWall).
        List<object> Relays(WebContext ctx)
        {
            string host = ctx.Request.Host;
            if (string.IsNullOrEmpty(host)) host = "127.0.0.1:" + Port;
            var list = new List<object>();
            foreach (var r in Recorders())
            {
                if (!r.Running) continue;
                var hubs = new List<RelayHub> { r.Encoded };
                if (r.Source != null) hubs.Insert(0, r.Source);
                foreach (var h in hubs)
                {
                    string variant = h.Variant;
                    string codec = variant == "source" ? (Mp4.CodecName(h.Mime) ?? r.ProbedCodec) : variant;
                    string path = "/relay/" + Uri.EscapeDataString(r.Spec.CamId) + "/" + r.Spec.Stream + "/" + variant + ".mp4";
                    list.Add(new Dictionary<string, object> {
                        { "cameraId", r.Spec.CamId }, { "stream", r.Spec.Stream }, { "variant", variant }, { "codec", codec }, { "mime", h.Mime }, { "live", h.Live },
                        { "width", r.ProbedW > 0 ? (object)r.ProbedW : null }, { "height", r.ProbedH > 0 ? (object)r.ProbedH : null }, { "kbps", h.Kbps > 0 ? (object)h.Kbps : null },
                        { "url", "http://" + host + path + "?k=" + RelayToken(r.Spec.CamId, r.Spec.Stream, variant) } });
                }
            }
            return list;
        }

        void Relay(WebContext ctx, string path)
        {
            var p = path.Substring(7).Split('/');
            if (p.Length < 3 || !p[2].EndsWith(".mp4")) { NotFound(ctx); return; }
            string cam = Uri.UnescapeDataString(p[0]), stream = p[1], variant = p[2].Substring(0, p[2].Length - 4);
            bool ok = Crypto.FixedEquals(RelayToken(cam, stream, variant), ctx.Request.QueryString["k"] ?? "");
            if (!ok) { var s = CurrentSession(ctx); ok = s != null && s.Can("view_recordings"); }
            if (!ok) { S.WriteJson(ctx, 403, AddonServer.Err("relay token required")); return; }
            var r = FindRecorder(cam, stream);
            RelayHub hub = r == null ? null : variant == "source" && r.Source != null ? r.Source : r.Encoded.Variant == variant || variant == "encoded" || (variant == "source" && r.Encoder == "copy") ? r.Encoded : null;
            if (hub == null) { NotFound(ctx); return; }
            var q = hub.Subscribe();
            try
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "video/mp4";
                ctx.Response.SetHeader("Cache-Control", "no-store");
                if (hub.Mime != null) ctx.Response.SetHeader("X-Mime", hub.Mime);
                while (!ctx.Aborted && !hub.Closed)
                {
                    byte[] data;
                    if (!q.TryTake(out data, 5000)) { if (q.IsAddingCompleted) break; continue; }
                    ctx.Response.OutputStream.Write(data, 0, data.Length);
                    ctx.Response.Flush();
                }
            }
            catch { }
            finally { hub.Unsubscribe(q); }
        }

        // ---------------------------------------------------------------- notes and clock
        string AddNote(Session s, Dictionary<string, object> b, out object data)
        {
            data = null;
            string text = (U.S(b, "text") ?? "").Trim();
            if (text.Length == 0) return "Write a note first.";
            long utc = U.ParseUtc(U.S(b, "utc"), Crypto.NowMs());
            string cam = U.S(b, "camera");
            long dep = U.L(b, "deployment", 0);
            if (dep == 0 && cam != null) dep = DeploymentAt(cam, utc);
            if (dep == 0) dep = Db.Long("SELECT id FROM deployments WHERE state='running' ORDER BY id DESC LIMIT 1");
            long id = Db.Insert("INSERT INTO notes(deployment_id,camera_id,utc,author,text) VALUES(@p0,@p1,@p2,@p3,@p4)", dep > 0 ? (object)dep : null, cam, utc, s.User, text);
            Db.Audit(s.User, "note", new Dictionary<string, object> { { "note", id }, { "deployment", dep }, { "camera", cam }, { "utc", utc } });
            data = new Dictionary<string, object> { { "id", id }, { "deployment", dep } };
            return null;
        }

        Dictionary<string, object> NotesApi(WebContext ctx)
        {
            var qs = ctx.Request.QueryString;
            List<Dictionary<string, object>> list;
            if (!string.IsNullOrEmpty(qs["deployment"])) list = Db.Query("SELECT * FROM notes WHERE deployment_id=@p0 ORDER BY utc", long.Parse(qs["deployment"]));
            else list = Db.Query("SELECT * FROM notes WHERE utc>=@p0 AND utc<@p1 ORDER BY utc LIMIT 1000", Q(ctx, "from", 0), Q(ctx, "to", long.MaxValue));
            return new Dictionary<string, object> { { "ok", true }, { "notes", list } };
        }

        Dictionary<string, object> ClockApi(WebContext ctx)
        {
            string cam = ctx.Request.QueryString["camera"];
            var list = string.IsNullOrEmpty(cam)
                ? Db.Query("SELECT c.* FROM clock_offsets c JOIN (SELECT camera_id, MAX(measured_utc) m FROM clock_offsets GROUP BY camera_id) x ON x.camera_id=c.camera_id AND x.m=c.measured_utc")
                : Db.Query("SELECT * FROM clock_offsets WHERE camera_id=@p0 ORDER BY measured_utc DESC LIMIT 500", cam);
            return new Dictionary<string, object> { { "ok", true }, { "offsets", list }, { "status", ClockStatus } };
        }

        // ---------------------------------------------------------------- AI overlays for playback
        // GET /api/boxes?camera=&from=&to= (this NVR's UTC ms, the recordings' clock): CamWall AI's recorded boxes,
        // fetched with a signed GET /api/svc/boxes. The AI stamps frames with its own clock, so times go out plus and
        // come back minus the measured Peer.ClockOffsetMs (AI clock minus ours), as CamWall does for live overlays.
        // Both stamp a picture with when its packets came off the network (Core's StreamClock): the AI reads this NVR's
        // relay, so its times match the recording's. config.json "aiBoxLagMs" (default 0) is a manual trim, taken off
        // the AI's times: raise it if boxes trail moving people, lower it (below 0) if they lead.
        // {ok, frames:[{utc, boxes:[[x1,y1,x2,y2,label,track,score(,severity,alert)],...]}], intervalMs, note?}
        void BoxesApi(WebContext ctx)
        {
            var empty = new Dictionary<string, object> { { "ok", true }, { "frames", new List<object>() } };
            var ai = S.Peers.OfKind("ai");
            if (ai == null) { empty["note"] = "no CamWall AI paired"; S.Json200(ctx, empty); return; }
            string cam = ctx.Request.QueryString["camera"];
            long from = Q(ctx, "from", 0), to = Q(ctx, "to", 0);
            if (string.IsNullOrEmpty(cam) || from <= 0 || to <= from) { S.WriteJson(ctx, 400, AddonServer.Err("camera, from and to are needed")); return; }
            to = Math.Min(to, from + 120000);   // the AI caps a request at 2 minutes too
            // the offset is measured on calls; measure it first if the AI hasn't been called for a while
            if ((DateTime.UtcNow - ai.LastSeenUtc).TotalMinutes > 5) Svc.Call(ai, S.Peers.MyId, "GET", "/api/svc/health", null, 5000);
            long lag = U.L(Cfg, "aiBoxLagMs", 0), off = ai.ClockOffsetMs + lag;
            var r = Svc.Call(ai, S.Peers.MyId, "GET", "/api/svc/boxes?camera=" + Uri.EscapeDataString(cam) +
                "&from=" + (from + off).ToString(CultureInfo.InvariantCulture) + "&to=" + (to + off).ToString(CultureInfo.InvariantCulture), null, 10000);
            var d = Svc.JsonOf(r);
            if (!r.Ok || d == null) { empty["note"] = "CamWall AI: " + (r.Error ?? (d != null ? U.S(d, "error") : null) ?? "HTTP " + r.Status); S.Json200(ctx, empty); return; }
            var frames = new List<object>();
            if (d.TryGetValue("frames", out var fl) && fl is List<object>)
                foreach (var o in (List<object>)fl)
                {
                    var f = o as Dictionary<string, object>;
                    if (f == null) continue;
                    f["utc"] = U.L(f, "utc") - off;
                    frames.Add(f);
                }
            S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "camera", cam }, { "from", from }, { "to", to }, { "intervalMs", U.L(d, "intervalMs", 200) },
                { "clockOffsetMs", off - lag }, { "lagMs", lag }, { "frames", frames } });
        }
    }
}
