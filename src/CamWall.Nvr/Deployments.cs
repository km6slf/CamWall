// CamWall NVR - clip export and the deployment lifecycle.
//
// Export: segments joined with ffmpeg's concat demuxer and -c copy (no quality loss, seconds), trimmed with
// inpoint/outpoint (to the nearest keyframe), with a sidecar .json: camera, UTC start and end, time source, the
// clock-offset interval used, gaps, and the SHA-256 of the clip.
//
// Deployments: plan (fields and camera kit) -> preflight (every item green or waived) -> run (kit cameras record
// with the kit's mode) -> close-out (stop, evidence package zip with manifest and SHA256SUMS.txt, ICS 214 draft as
// text and HTML) -> retention deletes recordings N days after close-out unless on hold; the report is kept.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CamWall.Nvr
{
    public partial class NvrServer
    {
        // ---------------------------------------------------------------- export
        string Export(Session s, Dictionary<string, object> b, out object data)
        {
            data = null;
            string cam = U.S(b, "camera");
            long from = U.ParseUtc(U.S(b, "from"), 0), to = U.ParseUtc(U.S(b, "to"), 0);
            if (string.IsNullOrEmpty(cam) || from <= 0 || to <= from) return "Choose a camera and a time range.";
            if (to - from > 6 * 3600 * 1000L) return "Export at most 6 hours at a time.";
            long dep = U.L(b, "deployment", 0);
            if (dep == 0) dep = DeploymentAt(cam, from);
            Dictionary<string, object> info;
            string err = ExportClip(s.User, cam, U.S(b, "stream"), from, to, dep, "clip", ExportDir, null, out info);
            data = info;
            return err;
        }

        public string ExportClip(string user, string cam, string stream, long from, long to, long dep, string kind, string outDir, string baseName, out Dictionary<string, object> info)
        {
            info = null;
            stream = StreamFor(cam, stream);
            var segs = Db.Query("SELECT * FROM segments WHERE camera_id=@p0 AND stream=@p1 AND end_utc>@p2 AND start_utc<@p3 ORDER BY start_utc", cam, stream, from, to);
            if (segs.Count == 0) return "Nothing was recorded on " + CamName(cam) + " in that time.";
            Directory.CreateDirectory(outDir);
            string name = baseName ?? (U.SafeName(CamName(cam)) + "_" + DateTimeOffset.FromUnixTimeMilliseconds(from).UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", U.Inv) + "_" + ((to - from) / 1000) + "s");
            string outFile = Path.Combine(outDir, name + ".mp4");
            for (int i = 2; File.Exists(outFile); i++) outFile = Path.Combine(outDir, name + "-" + i + ".mp4");

            // one codec in the clip: segments in another codec (copied ones not yet archived) are transcoded first
            string codec = segs.GroupBy(x => U.S(x, "codec")).OrderByDescending(g => g.Count()).First().Key;
            var list = new StringBuilder("ffconcat version 1.0\n");
            var gaps = new List<object>();
            long prevEnd = -1, actualFrom = -1, actualTo = 0;
            foreach (var sgm in segs)
            {
                long a = U.L(sgm, "start_utc"), e = U.L(sgm, "end_utc");
                string file = FullPath(U.S(sgm, "path"));
                if (U.S(sgm, "codec") != codec)
                {
                    string err2; file = TranscodedSegment(sgm, codec, false, out err2);
                    if (file == null) return "Could not prepare a segment for export: " + err2;
                }
                if (prevEnd > 0 && a - prevEnd > 1500) gaps.Add(new Dictionary<string, object> { { "fromUtc", prevEnd }, { "toUtc", a }, { "seconds", (a - prevEnd) / 1000.0 } });
                prevEnd = e;
                list.Append("file '").Append(file.Replace('\\', '/').Replace("'", "'\\''")).Append("'\n");
                double inp = Math.Max(0, (from - a) / 1000.0), outp = (to - a) / 1000.0;
                if (inp > 0) list.Append("inpoint ").Append(inp.ToString("0.000", U.Inv)).Append('\n');
                if (to < e) list.Append("outpoint ").Append(outp.ToString("0.000", U.Inv)).Append('\n');
                if (actualFrom < 0) actualFrom = Math.Max(a, from);
                actualTo = Math.Min(e, to);
            }
            string listFile = outFile + ".txt";
            File.WriteAllText(listFile, list.ToString());
            var r = Ff.Run(Ff.Ffmpeg, "-hide_banner -loglevel error -nostdin -f concat -safe 0 -i " + Ff.Q(listFile) + " -map 0:v:0 -c copy -movflags +faststart -y " + Ff.Q(outFile), 300000);
            try { File.Delete(listFile); } catch { }
            if (r.Exit != 0 || !File.Exists(outFile)) return "Export failed: " + Ff.LastLine(r.Err);

            string sha = U.Sha256File(outFile);
            long bytes = new FileInfo(outFile).Length;
            var offsets = Db.Query("SELECT measured_utc, offset_ms, method, interval_id, keeper FROM clock_offsets WHERE camera_id=@p0 AND measured_utc<=@p1 ORDER BY measured_utc DESC LIMIT 1", cam, to);
            var sidecar = new Dictionary<string, object> {
                { "product", "CamWall NVR" }, { "nvr", S.Peers.MyId }, { "camera", cam }, { "cameraName", CamName(cam) }, { "stream", stream },
                { "startUtc", U.Iso(actualFrom) }, { "endUtc", U.Iso(actualTo) }, { "startUtcMs", actualFrom }, { "endUtcMs", actualTo },
                { "requestedStartUtc", U.Iso(from) }, { "requestedEndUtc", U.Iso(to) },
                { "timeSource", "NVR host clock (" + HostTimeSource() + "); segments stamped at recording" },
                { "clockOffset", offsets.Count > 0 ? (object)offsets[0] : "no camera clock reading (footage stamped by the NVR, camera clock not needed)" },
                { "gaps", gaps }, { "gapsNote", gaps.Count > 0 ? "gaps are joined: playback time does not equal wall time across a gap" : null },
                { "codec", codec }, { "segments", segs.Count }, { "file", Path.GetFileName(outFile) }, { "bytes", bytes }, { "sha256", sha },
                { "deployment", dep > 0 ? (object)dep : null }, { "createdBy", user }, { "createdUtc", U.Iso(Crypto.NowMs()) },
                { "kind", kind }, { "note", "Exported without re-encoding (-c copy); cut at keyframes" } };
            File.WriteAllText(outFile + ".json", U.Json.Serialize(sidecar));
            long id = Db.Insert("INSERT INTO exports(deployment_id,kind,path,sha256,created_utc,created_by,camera_id,start_utc,end_utc,bytes) VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8,@p9)",
                                dep > 0 ? (object)dep : null, kind, outFile, sha, Crypto.NowMs(), user, cam, actualFrom, actualTo, bytes);
            Db.Audit(user, "export." + kind, new Dictionary<string, object> { { "export", id }, { "camera", cam }, { "from", from }, { "to", to }, { "sha256", sha } });
            info = new Dictionary<string, object> { { "id", id }, { "file", Path.GetFileName(outFile) }, { "sha256", sha }, { "bytes", bytes }, { "gaps", gaps.Count },
                { "url", "/api/exports/" + id + "/file" }, { "sidecarUrl", "/api/exports/" + id + "/sidecar" }, { "path", outFile } };
            return null;
        }

        Dictionary<string, object> ExportsApi(WebContext ctx)
        {
            string dep = ctx.Request.QueryString["deployment"];
            var list = string.IsNullOrEmpty(dep) ? Db.Query("SELECT * FROM exports ORDER BY id DESC LIMIT 200") : Db.Query("SELECT * FROM exports WHERE deployment_id=@p0 ORDER BY id DESC", long.Parse(dep));
            foreach (var e in list) { e["file"] = Path.GetFileName(U.S(e, "path")); e.Remove("path"); e["url"] = "/api/exports/" + e["id"] + "/file"; }
            return new Dictionary<string, object> { { "ok", true }, { "exports", list } };
        }

        void ExportFile(WebContext ctx, Session s, string idStr, string what)
        {
            long id; if (!long.TryParse(idStr, out id)) { NotFound(ctx); return; }
            var e = Db.Row("SELECT * FROM exports WHERE id=@p0", id);
            if (e == null) { NotFound(ctx); return; }
            string path = U.S(e, "path");
            if (what == "sidecar") path += ".json";
            if (!File.Exists(path)) { NotFound(ctx); return; }
            string ext = Path.GetExtension(path).ToLowerInvariant();
            string type = ext == ".mp4" ? "video/mp4" : ext == ".zip" ? "application/zip" : ext == ".json" ? "application/json" : ext == ".html" ? "text/html; charset=utf-8" : "text/plain; charset=utf-8";
            if (ext != ".html") ctx.Response.SetHeader("Content-Disposition", "attachment; filename=\"" + Path.GetFileName(path) + "\"");
            Db.Audit(s.User, "export.download", new Dictionary<string, object> { { "export", id }, { "file", Path.GetFileName(path) } });
            ServeFile(ctx, path, type, null, null);
        }

        // ---------------------------------------------------------------- deployments
        static readonly string[] DepFields = { "name", "location", "tz", "agency", "races_contact", "net_control", "face_mode", "face_basis", "face_ref", "notes" };

        void DeploymentsRoute(WebContext ctx, Session s, string[] seg, string method)
        {
            bool write = method != "GET";
            if (!s.Can(write ? "manage_deployments" : "view_recordings") && !s.Can("manage_deployments"))
            { S.WriteJson(ctx, 403, AddonServer.Err("You don't have the manage deployments permission.")); return; }
            if (write && !s.Can("manage_deployments")) { S.WriteJson(ctx, 403, AddonServer.Err("You don't have the manage deployments permission.")); return; }
            if (seg.Length == 1)
            {
                if (method == "POST") { object data; string err = SaveDeployment(s, S.Parse(S.ReadBody(ctx)), out data); Reply(ctx, err, data); }
                else S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "deployments", Db.Query("SELECT * FROM deployments ORDER BY id DESC").Select(r =>
                    { r["storage"] = r["deleted_utc"] == null ? DeploymentStorage(U.L(r, "id")) : null; return (object)r; }).ToList() } });
                return;
            }
            long id; if (!long.TryParse(seg[1], out id) || Db.Row("SELECT id FROM deployments WHERE id=@p0", id) == null) { S.WriteJson(ctx, 404, AddonServer.Err("no such deployment")); return; }
            string action = seg.Length > 2 ? seg[2] : "";
            var b = write ? S.Parse(S.ReadBody(ctx)) : new Dictionary<string, object>();
            switch (action)
            {
                case "":
                    if (write) { b["id"] = id; object data; string err = SaveDeployment(s, b, out data); Reply(ctx, err, data); }
                    else S.Json200(ctx, DeploymentDetail(id));
                    return;
                case "preflight":
                    if (write) PreflightUpdate(s, id, b);
                    S.Json200(ctx, Preflight(id)); return;
                case "start": Reply(ctx, StartDeployment(s, id, U.B(b, "force"))); return;
                case "close": { object data; string err = CloseDeployment(s, id, out data); Reply(ctx, err, data); return; }
                case "hold":
                    Db.Exec("UPDATE deployments SET hold=@p1 WHERE id=@p0", id, U.B(b, "hold") ? 1 : 0);
                    Db.Audit(s.User, "deployment.hold", new Dictionary<string, object> { { "deployment", id }, { "hold", U.B(b, "hold") } });
                    Reply(ctx, null); return;
                case "report": S.Json200(ctx, Report(id)); return;
            }
            S.WriteJson(ctx, 404, AddonServer.Err("unknown deployment action"));
        }

        string SaveDeployment(Session s, Dictionary<string, object> b, out object data)
        {
            data = null;
            long id = U.L(b, "id", 0);
            long copyFrom = U.L(b, "copyFrom", 0);
            if (copyFrom > 0 && id == 0)
            {
                var src = Db.Row("SELECT * FROM deployments WHERE id=@p0", copyFrom);
                if (src == null) return "no deployment to copy from";
                foreach (var f in DepFields.Concat(new[] { "is_government", "ai_on", "retention_days", "storage_gb", "when_full" })) if (!b.ContainsKey(f) && src[f] != null) b[f] = src[f];
                if (!b.ContainsKey("cameras"))
                    b["cameras"] = Db.Query("SELECT camera_id camera, position, profile_id profile, record_mode recordMode, main_when mainWhen, notes FROM deployment_cameras WHERE deployment_id=@p0", copyFrom).Select(x => (object)x).ToList();
                b["name"] = U.S(b, "name", U.S(src, "name") + " (copy)");
            }
            string name = (U.S(b, "name") ?? "").Trim();
            if (id == 0 && name.Length == 0) return "Give the deployment a name.";
            long start = U.ParseUtc(U.S(b, "start", U.S(b, "start_utc")), 0), end = U.ParseUtc(U.S(b, "end", U.S(b, "end_utc")), 0);
            if (start > 0 && end > 0 && end <= start) return "The planned end must be after the start.";
            if (U.S(b, "face_mode") == "tracking" && U.B(b, "is_government") && string.IsNullOrEmpty(U.S(b, "face_basis")))
                return "Tracking search for a government agency needs a recorded basis (warrant, exigent circumstances or court order).";
            // the storage limit must fit on the drive, leaving the disk guard's share free (checked before anything is saved)
            double gb = b.ContainsKey("storage_gb") ? U.D(b, "storage_gb", 0) : 0;
            if (gb < 0) return "The storage limit can't be negative.";
            if (gb > 0)
            {
                double maxGb = MaxDeploymentGb(id);
                if (gb > maxGb) return "The storage limit is more than this drive can hold: at most " + maxGb.ToString("0.#") + " GB (free space now plus what this deployment already uses, less the " +
                                       U.D(U.O(Cfg, "retention"), "diskGuardPercent", 10) + "% kept free).";
            }
            if (id == 0)
                id = Db.Insert("INSERT INTO deployments(name,created_utc,state) VALUES(@p0,@p1,'plan')", name, Crypto.NowMs());
            else if (Db.Row("SELECT id FROM deployments WHERE id=@p0", id) == null) return "no such deployment";
            foreach (var f in DepFields) if (b.ContainsKey(f)) Db.Exec("UPDATE deployments SET " + f + "=@p1 WHERE id=@p0", id, U.S(b, f));
            if (b.ContainsKey("is_government")) Db.Exec("UPDATE deployments SET is_government=@p1 WHERE id=@p0", id, U.B(b, "is_government") ? 1 : 0);
            if (b.ContainsKey("ai_on")) Db.Exec("UPDATE deployments SET ai_on=@p1 WHERE id=@p0", id, U.B(b, "ai_on") ? 1 : 0);
            if (b.ContainsKey("storage_gb")) Db.Exec("UPDATE deployments SET storage_gb=@p1 WHERE id=@p0", id, gb > 0 ? (object)Math.Round(gb, 3) : null);
            if (b.ContainsKey("when_full")) Db.Exec("UPDATE deployments SET when_full=@p1 WHERE id=@p0", id, WhenFullOf(U.S(b, "when_full")));
            if (b.ContainsKey("retention_days")) Db.Exec("UPDATE deployments SET retention_days=@p1 WHERE id=@p0", id, Math.Max(1, U.L(b, "retention_days", 30)));
            if (b.ContainsKey("hold")) Db.Exec("UPDATE deployments SET hold=@p1 WHERE id=@p0", id, U.B(b, "hold") ? 1 : 0);
            if (start > 0) Db.Exec("UPDATE deployments SET start_utc=@p1 WHERE id=@p0", id, start);
            if (end > 0) Db.Exec("UPDATE deployments SET end_utc=@p1 WHERE id=@p0", id, end);
            if (b.ContainsKey("cameras"))
            {
                Db.Exec("DELETE FROM deployment_cameras WHERE deployment_id=@p0", id);
                foreach (var o in U.A(b, "cameras"))
                {
                    var c = o as Dictionary<string, object>;
                    string cam = c != null ? U.S(c, "camera", U.S(c, "camera_id")) : Convert.ToString(o);
                    if (string.IsNullOrEmpty(cam)) continue;
                    Db.Exec("INSERT OR REPLACE INTO deployment_cameras(deployment_id,camera_id,position,profile_id,record_mode,notes,main_when) VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6)",
                            id, cam, U.S(c, "position"), U.S(c, "profile"), U.S(c, "recordMode", "Sub"), U.S(c, "notes"), MainWhenOf(U.S(c, "mainWhen")));
                }
            }
            Db.Audit(s.User, "deployment.save", new Dictionary<string, object> { { "deployment", id }, { "name", name } });
            if (Db.Long("SELECT COUNT(*) FROM deployments WHERE id=@p0 AND state='running'", id) > 0) Reconcile();
            data = DeploymentDetail(id);
            return null;
        }

        Dictionary<string, object> StorageWithMax(long id) { var s = DeploymentStorage(id); s["maxGb"] = Math.Round(MaxDeploymentGb(id), 1); return s; }

        Dictionary<string, object> DeploymentDetail(long id)
        {
            var d = Db.Row("SELECT * FROM deployments WHERE id=@p0", id);
            var cams = Db.Query("SELECT * FROM deployment_cameras WHERE deployment_id=@p0", id);
            foreach (var c in cams) c["name"] = CamName(U.S(c, "camera_id"));
            var counts = Db.Query("SELECT severity, review_state, COUNT(*) n FROM events WHERE deployment_id=@p0 GROUP BY severity, review_state", id);
            var exports = Db.Query("SELECT id, kind, sha256, created_utc, created_by, bytes FROM exports WHERE deployment_id=@p0 ORDER BY id", id);
            foreach (var e in exports) e["url"] = "/api/exports/" + e["id"] + "/file";
            var summaries = Db.Query("SELECT id, level, start_utc, end_utc, text FROM summaries WHERE deployment_id=@p0 ORDER BY end_utc DESC LIMIT 48", id);   // CamWall AI's
            return new Dictionary<string, object> { { "ok", true }, { "deployment", d }, { "cameras", cams }, { "eventCounts", counts }, { "exports", exports }, { "summaries", summaries },
                { "storage", StorageWithMax(id) } };
        }

        // ---- preflight: one screen, every item green or explicitly waived
        void PreflightUpdate(Session s, long id, Dictionary<string, object> b)
        {
            var conf = U.O(b, "confirmTime");
            if (conf != null)
                Db.Exec("UPDATE deployments SET time_confirm=@p1 WHERE id=@p0", id, U.Json.Serialize(new Dictionary<string, object> {
                    { "source", U.S(conf, "source", "operator") }, { "by", s.User }, { "utc", Crypto.NowMs() }, { "note", U.S(conf, "note") } }));
            var waive = U.O(b, "waive");
            if (waive != null)
            {
                var d = Db.Row("SELECT waivers FROM deployments WHERE id=@p0", id);
                Dictionary<string, object> w;
                try { w = U.Json.Deserialize<Dictionary<string, object>>(U.S(d, "waivers", "{}")); } catch { w = new Dictionary<string, object>(); }
                foreach (var kv in waive)
                {
                    if (kv.Value == null || (kv.Value is bool && !(bool)kv.Value)) w.Remove(kv.Key);
                    else w[kv.Key] = new Dictionary<string, object> { { "by", s.User }, { "utc", Crypto.NowMs() }, { "reason", kv.Value is bool ? "waived" : Convert.ToString(kv.Value) } };
                }
                Db.Exec("UPDATE deployments SET waivers=@p1 WHERE id=@p0", id, U.Json.Serialize(w));
            }
            Db.Audit(s.User, "deployment.preflight", new Dictionary<string, object> { { "deployment", id }, { "change", b } });
        }

        Dictionary<string, object> Preflight(long id)
        {
            var d = Db.Row("SELECT * FROM deployments WHERE id=@p0", id);
            Dictionary<string, object> waivers;
            try { waivers = U.Json.Deserialize<Dictionary<string, object>>(U.S(d, "waivers", "{}")); } catch { waivers = new Dictionary<string, object>(); }
            var items = new List<Dictionary<string, object>>();
            Action<string, string, string, string> add = (key, label, state, detail) =>
                items.Add(new Dictionary<string, object> { { "key", key }, { "label", label }, { "state", state }, { "detail", detail }, { "waived", waivers.ContainsKey(key) ? waivers[key] : null } });

            string tc = U.S(d, "time_confirm");
            add("time", "NVR time source confirmed", tc != null ? "ok" : "fail", tc != null ? HostTimeSource() : "Check the NVR's clock against a phone: " + U.Iso(Crypto.NowMs()) + " UTC now");

            var kit = Db.Query("SELECT * FROM deployment_cameras WHERE deployment_id=@p0", id);
            if (kit.Count == 0) add("kit", "Camera kit", "fail", "Add cameras to the deployment.");
            double gbPerHour = 0;
            foreach (var k in kit)
            {
                string cam = U.S(k, "camera_id");
                var c = Camera(cam);
                string reach;
                string state = "fail";
                var rec = FindRecorder(cam, null);
                if (rec != null && rec.Running && Crypto.NowMs() - rec.LastEndUtc < 3000L * SegmentSeconds) { state = "ok"; reach = "recording (" + rec.Encoder + ")"; }
                else if (c == null) reach = "not in CamWall's camera list";
                else { bool ok = Reachable(c, out reach); state = ok ? "ok" : "fail"; }
                var off = Db.Row("SELECT offset_ms, measured_utc, synced FROM clock_offsets WHERE camera_id=@p0 ORDER BY measured_utc DESC LIMIT 1", cam);
                string clock = off == null ? "clock not measured yet" : "clock " + (Math.Abs(U.L(off, "offset_ms")) <= 2000 ? "on time" : "off by " + (U.L(off, "offset_ms") / 1000) + " s (offset logged)") + " at " + U.Iso(U.L(off, "measured_utc"));
                if (state == "ok" && off == null && !U.B(c, "dev")) state = "warn";
                add("camera:" + cam, CamName(cam) + (U.S(k, "position") != null ? " - " + U.S(k, "position") : ""), state, reach + "; " + clock);
                // storage estimate from the encoder's bitrate cap (AV1 at the camera's quality)
                string mode = RecordModeOf(new Dictionary<string, object> { { "record", U.S(k, "record_mode", "Sub") } });
                if (mode != null)
                    foreach (var st in mode == "Both" ? new[] { "Main", "Sub" } : new[] { mode })
                        gbPerHour += EncoderPool.CapKbps(st, 0, 0, U.S(CamCfg(cam), "quality", "Normal"), "av1", 0) * 1000.0 / 8 * 3600 / 1e9;
            }
            add("sd", "SD cards present, free space, recording on", "manual", "Check each camera's SD card (Profile G / vendor API checks come later).");
            long start = U.L(d, "start_utc"), end = U.L(d, "end_utc");
            double hours = start > 0 && end > start ? (end - start) / 3600000.0 : 12;
            double needGb = gbPerHour * hours, freeGb = FreeBytes() / 1e9;
            add("disk", "NVR disk space for the planned hours", freeGb > needGb * 1.2 ? "ok" : freeGb > needGb ? "warn" : "fail",
                "need about " + needGb.ToString("0.0") + " GB for " + hours.ToString("0.#") + " h; " + freeGb.ToString("0.0") + " GB free");
            double limit = U.D(d, "storage_gb", 0);
            if (limit <= 0) add("limit", "Storage limit for this deployment", "warn", "No limit set: footage from a running deployment is never deleted to make room, so it can fill the drive. Set one in Edit.");
            else add("limit", "Storage limit for this deployment", needGb <= limit ? "ok" : "warn", limit.ToString("0.#") + " GB" +
                     (needGb <= limit ? ", enough for the planned hours" : "; the planned hours need about " + needGb.ToString("0.0") + " GB, so after about " + (gbPerHour > 0 ? (limit / gbPerHour).ToString("0.#") : "?") +
                      " h it will " + WhenFullText(U.S(d, "when_full"))));
            add("rf", "RF link capacity vs planned streams", "manual", "Check AREDN link data for each camera's link (sub-stream about 0.5 Mbit/s from the camera).");
            bool ai = S.Peers.OfKind("ai") != null;
            add("zones", "Zones drawn and AI scene description accepted", ai ? "manual" : "na", ai ? "Check in CamWall AI." : "No CamWall AI paired: motion events only.");
            add("accel", "Accelerator found and analysis load under 80%", ai ? "manual" : "na", ai ? "Check CamWall AI's Hardware page." : "No CamWall AI paired.");
            bool green = items.All(i => (string)i["state"] == "ok" || (string)i["state"] == "na" || i["waived"] != null);
            return new Dictionary<string, object> { { "ok", true }, { "deployment", id }, { "items", items }, { "allGreen", green }, { "nowUtc", Crypto.NowMs() } };
        }

        static bool Reachable(Dictionary<string, object> c, out string detail)
        {
            string host = U.S(c, "ip"); int port = 554;
            foreach (var o in U.A(c, "streams"))
            {
                Uri u;
                if (Uri.TryCreate(U.S(o as Dictionary<string, object>, "rtsp") ?? "", UriKind.Absolute, out u)) { host = u.Host; port = u.Port > 0 ? u.Port : 554; break; }
            }
            if (string.IsNullOrEmpty(host)) { detail = "no address"; return false; }
            try
            {
                using (var t = new TcpClient())
                {
                    if (t.ConnectAsync(host, port).Wait(3000) && t.Connected) { detail = "reachable at " + host + ":" + port; return true; }
                }
            }
            catch { }
            detail = "not reachable at " + host + ":" + port;
            return false;
        }

        string StartDeployment(Session s, long id, bool force)
        {
            var d = Db.Row("SELECT * FROM deployments WHERE id=@p0", id);
            if (U.S(d, "state") == "running") return null;
            if (U.S(d, "state") != "plan") return "This deployment is already closed.";
            var pf = Preflight(id);
            if (!(bool)pf["allGreen"] && !force) return "Preflight is not all green: fix or waive the remaining items (or start anyway with force).";
            Db.Exec("UPDATE deployments SET state='running', started_utc=@p1 WHERE id=@p0", id, Crypto.NowMs());
            Db.Audit(s.User, "deployment.start", new Dictionary<string, object> { { "deployment", id }, { "preflightGreen", pf["allGreen"] } });
            Log("deployment " + id + " '" + U.S(d, "name") + "' started by " + s.User);
            Reconcile();
            return null;
        }

        // ---- close-out
        string CloseDeployment(Session s, long id, out object data)
        {
            data = null;
            var d = Db.Row("SELECT * FROM deployments WHERE id=@p0", id);
            string st = U.S(d, "state");
            if (st == "closed" && U.L(d, "deleted_utc") > 0) return "This deployment's recordings were already deleted.";
            long now = Crypto.NowMs();
            if (st != "closed")
            {
                Db.Exec("UPDATE deployments SET state='closed', closed_utc=@p1, end_utc=COALESCE(end_utc,@p1), started_utc=COALESCE(started_utc,start_utc,@p1) WHERE id=@p0", id, now);
                Db.Audit(s.User, "deployment.close", new Dictionary<string, object> { { "deployment", id } });
                Log("deployment " + id + " '" + U.S(d, "name") + "' closed by " + s.User);
                Reconcile();   // kit cameras recorded only for the deployment stop
                d = Db.Row("SELECT * FROM deployments WHERE id=@p0", id);
            }
            string err;
            var res = BuildEvidence(s, d, out err);
            if (res == null) return err;
            data = res;
            return null;
        }

        Dictionary<string, object> BuildEvidence(Session s, Dictionary<string, object> d, out string err)
        {
            err = null;
            long id = U.L(d, "id");
            long from = U.L(d, "started_utc", U.L(d, "start_utc")), to = U.L(d, "closed_utc", U.L(d, "end_utc", Crypto.NowMs()));
            var z = U.Zone(U.S(d, "tz"));
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", U.Inv);
            string baseName = "deployment-" + id + "-" + U.SafeName(U.S(d, "name")) + "-" + stamp;
            string work = Path.Combine(ExportDir, baseName);
            Directory.CreateDirectory(work);
            var kit = Db.Query("SELECT * FROM deployment_cameras WHERE deployment_id=@p0", id);
            var events = Db.Query("SELECT * FROM events WHERE deployment_id=@p0 OR (camera_id IN (SELECT camera_id FROM deployment_cameras WHERE deployment_id=@p0) AND COALESCE(end_utc,start_utc)>=@p1 AND start_utc<=@p2) ORDER BY start_utc", id, from, to);
            var notes = Db.Query("SELECT * FROM notes WHERE deployment_id=@p0 ORDER BY utc", id);
            var audit = Db.Query("SELECT * FROM audit WHERE utc>=@p0 AND utc<=@p1 ORDER BY id", from - 7 * Day, Crypto.NowMs());

            // escalated clips (10 s before and after)
            var clips = new List<object>();
            Directory.CreateDirectory(Path.Combine(work, "clips"));
            foreach (var e in events.Where(x => U.S(x, "review_state") == "Escalated"))
            {
                Dictionary<string, object> info;
                long a = U.L(e, "start_utc") - 10000, b = Math.Max(U.L(e, "end_utc", U.L(e, "start_utc")), U.L(e, "start_utc")) + 10000;
                string cerr = ExportClip(s.User, U.S(e, "camera_id"), null, a, b, id, "evidence-clip", Path.Combine(work, "clips"), "event-" + U.L(e, "id") + "-" + U.SafeName(CamName(U.S(e, "camera_id"))), out info);
                clips.Add(new Dictionary<string, object> { { "event", U.L(e, "id") }, { "file", info == null ? null : "clips/" + info["file"] }, { "error", cerr } });
            }
            File.WriteAllText(Path.Combine(work, "events.json"), U.Json.Serialize(events));
            File.WriteAllText(Path.Combine(work, "notes.json"), U.Json.Serialize(notes));
            File.WriteAllText(Path.Combine(work, "audit.json"), U.Json.Serialize(audit));
            var csv = new StringBuilder("camera_id,measured_utc,offset_ms,method,interval_id,keeper,synced,tz\n");
            foreach (var k in kit)
                foreach (var o in Db.Query("SELECT * FROM clock_offsets WHERE camera_id=@p0 ORDER BY measured_utc", U.S(k, "camera_id")))
                    csv.Append(string.Join(",", U.S(o, "camera_id"), U.Iso(U.L(o, "measured_utc")), U.L(o, "offset_ms"), U.S(o, "method"), U.L(o, "interval_id"), U.S(o, "keeper"), U.L(o, "synced"), "\"" + (U.S(o, "tz") ?? "") + "\"")).Append('\n');
            File.WriteAllText(Path.Combine(work, "clock-offsets.csv"), csv.ToString());
            string icsText, icsHtml;
            Ics214(d, kit, events, notes, z, s.User, out icsText, out icsHtml);
            File.WriteAllText(Path.Combine(work, "ics214.txt"), icsText);
            File.WriteAllText(Path.Combine(work, "ics214.html"), icsHtml);
            File.WriteAllText(Path.Combine(work, "report.json"), U.Json.Serialize(Report(id)));

            // manifest and checksums over every file
            var files = Directory.GetFiles(work, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToList();
            var sums = new StringBuilder();
            var contents = new List<object>();
            foreach (var f in files)
            {
                string rel = Path.GetRelativePath(work, f).Replace('\\', '/');
                string h = U.Sha256File(f);
                sums.Append(h).Append("  ").Append(rel).Append('\n');
                contents.Add(new Dictionary<string, object> { { "file", rel }, { "bytes", new FileInfo(f).Length }, { "sha256", h } });
            }
            var manifest = new Dictionary<string, object> {
                { "product", "CamWall NVR" }, { "nvr", S.Peers.MyId }, { "deployment", d }, { "cameras", kit }, { "createdUtc", U.Iso(Crypto.NowMs()) }, { "createdBy", s.User },
                { "timeSource", HostTimeSource() }, { "clips", clips }, { "contents", contents },
                { "note", "SHA256SUMS.txt lists every file except itself and manifest.json; the zip's own SHA-256 is recorded in the NVR's exports table and audit log." } };
            File.WriteAllText(Path.Combine(work, "manifest.json"), U.Json.Serialize(manifest));
            File.WriteAllText(Path.Combine(work, "SHA256SUMS.txt"), sums.ToString());

            string zip = Path.Combine(ExportDir, baseName + ".zip");
            try { ZipFile.CreateFromDirectory(work, zip, CompressionLevel.Fastest, false); }
            catch (Exception e) { err = "Could not write the evidence package: " + e.Message; return null; }
            string zipSha = U.Sha256File(zip);
            long now = Crypto.NowMs();
            long zipId = Db.Insert("INSERT INTO exports(deployment_id,kind,path,sha256,created_utc,created_by,start_utc,end_utc,bytes) VALUES(@p0,'evidence',@p1,@p2,@p3,@p4,@p5,@p6,@p7)", id, zip, zipSha, now, s.User, from, to, new FileInfo(zip).Length);
            // the ICS 214 draft also stays outside the zip, for the RACES officer to edit and sign
            string htmlOut = Path.Combine(ExportDir, baseName + "-ics214.html"), txtOut = Path.Combine(ExportDir, baseName + "-ics214.txt");
            File.Copy(Path.Combine(work, "ics214.html"), htmlOut, true); File.Copy(Path.Combine(work, "ics214.txt"), txtOut, true);
            long htmlId = Db.Insert("INSERT INTO exports(deployment_id,kind,path,sha256,created_utc,created_by,bytes) VALUES(@p0,'ics214-html',@p1,@p2,@p3,@p4,@p5)", id, htmlOut, U.Sha256File(htmlOut), now, s.User, new FileInfo(htmlOut).Length);
            long txtId = Db.Insert("INSERT INTO exports(deployment_id,kind,path,sha256,created_utc,created_by,bytes) VALUES(@p0,'ics214-text',@p1,@p2,@p3,@p4,@p5)", id, txtOut, U.Sha256File(txtOut), now, s.User, new FileInfo(txtOut).Length);
            try { Directory.Delete(work, true); } catch { }
            Db.Audit(s.User, "deployment.evidence", new Dictionary<string, object> { { "deployment", id }, { "export", zipId }, { "sha256", zipSha }, { "clips", clips.Count } });
            return new Dictionary<string, object> {
                { "evidence", new Dictionary<string, object> { { "id", zipId }, { "url", "/api/exports/" + zipId + "/file" }, { "sha256", zipSha }, { "file", Path.GetFileName(zip) } } },
                { "ics214Html", "/api/exports/" + htmlId + "/file" }, { "ics214Text", "/api/exports/" + txtId + "/file" }, { "clips", clips } };
        }

        // ICS 214 Activity Log draft: incident, operational period, resources (cameras and positions), and an activity
        // log built from reviewed/escalated events and operator notes. For the RACES officer to review and sign.
        void Ics214(Dictionary<string, object> d, List<Dictionary<string, object>> kit, List<Dictionary<string, object>> events, List<Dictionary<string, object>> notes,
                    TimeZoneInfo z, string preparer, out string text, out string html)
        {
            long from = U.L(d, "started_utc", U.L(d, "start_utc")), to = U.L(d, "closed_utc", U.L(d, "end_utc", Crypto.NowMs()));
            var log = new List<KeyValuePair<long, string>>();
            foreach (var e in events.Where(x => U.S(x, "review_state") == "Reviewed" || U.S(x, "review_state") == "Escalated"))
                log.Add(new KeyValuePair<long, string>(U.L(e, "start_utc"), (U.S(e, "review_state") == "Escalated" ? "ESCALATED: " : "") + (U.S(e, "alert") ?? "event") +
                        " (" + (U.S(e, "severity") ?? "-") + ") on " + CamName(U.S(e, "camera_id")) + ", event " + U.L(e, "id") + (U.S(e, "reviewer") != null ? ", reviewed by " + U.S(e, "reviewer") : "")));
            foreach (var n in notes) log.Add(new KeyValuePair<long, string>(U.L(n, "utc"), "Note (" + U.S(n, "author") + "): " + U.S(n, "text")));
            log.Add(new KeyValuePair<long, string>(from, "Deployment started; " + kit.Count + " camera(s) recording"));
            log.Add(new KeyValuePair<long, string>(to, "Deployment closed"));
            log = log.OrderBy(x => x.Key).ToList();
            string tzName = z.Id;
            string period = U.Local(from, z, "yyyy-MM-dd HH:mm") + " to " + U.Local(to, z, "yyyy-MM-dd HH:mm") + " (" + tzName + ")";

            var t = new StringBuilder();
            t.Append("ACTIVITY LOG (ICS 214) - DRAFT generated by CamWall NVR, review and sign before use\n\n");
            t.Append("1. Incident Name: ").Append(U.S(d, "name")).Append('\n');
            t.Append("2. Operational Period: ").Append(period).Append('\n');
            t.Append("3. Name: ").Append(U.S(d, "races_contact") ?? "").Append("    4. ICS Position: RACES / camera monitoring    5. Home Agency: ").Append(U.S(d, "agency") ?? "").Append('\n');
            t.Append("   Location: ").Append(U.S(d, "location") ?? "").Append("    Net control: ").Append(U.S(d, "net_control") ?? "").Append('\n');
            t.Append("6. Resources Assigned:\n");
            foreach (var k in kit) t.Append("   - ").Append(CamName(U.S(k, "camera_id"))).Append(" | position: ").Append(U.S(k, "position") ?? "-").Append(" | record: ").Append(RecordText(k)).Append('\n');
            t.Append("7. Activity Log:\n");
            foreach (var l in log) t.Append("   ").Append(U.Local(l.Key, z, "MM/dd HH:mm")).Append("  ").Append(l.Value).Append('\n');
            t.Append("8. Prepared by: ").Append(preparer).Append("    Date/Time: ").Append(U.Local(Crypto.NowMs(), z, "yyyy-MM-dd HH:mm")).Append("    Signature: ______________\n");
            text = t.ToString();

            Func<string, string> H = WebUtility.HtmlEncode;
            var h = new StringBuilder("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>ICS 214 - " + H(U.S(d, "name")) + "</title><style>" +
                "body{font:13px Arial,sans-serif;margin:24px}table{border-collapse:collapse;width:100%;margin:6px 0}td,th{border:1px solid #333;padding:4px 6px;text-align:left;vertical-align:top}" +
                "h1{font-size:18px}.draft{color:#a00}@media print{.draft{display:none}}</style></head><body>");
            h.Append("<h1>ACTIVITY LOG (ICS 214)</h1><p class=\"draft\">Draft generated by CamWall NVR. Review, edit and sign before use. Print to PDF from the browser.</p>");
            h.Append("<table><tr><th>1. Incident Name</th><td>" + H(U.S(d, "name")) + "</td><th>2. Operational Period</th><td>" + H(period) + "</td></tr>");
            h.Append("<tr><th>3. Name</th><td contenteditable>" + H(U.S(d, "races_contact") ?? "") + "</td><th>4. ICS Position</th><td contenteditable>RACES / camera monitoring</td></tr>");
            h.Append("<tr><th>5. Home Agency</th><td contenteditable>" + H(U.S(d, "agency") ?? "") + "</td><th>Location / Net control</th><td contenteditable>" + H((U.S(d, "location") ?? "") + " / " + (U.S(d, "net_control") ?? "")) + "</td></tr></table>");
            h.Append("<h3>6. Resources Assigned</h3><table><tr><th>Name</th><th>ICS Position</th><th>Home Agency (and Unit)</th></tr>");
            foreach (var k in kit) h.Append("<tr><td>" + H(CamName(U.S(k, "camera_id"))) + "</td><td>" + H(U.S(k, "position") ?? "") + "</td><td>Camera, record " + H(RecordText(k)) + "</td></tr>");
            h.Append("</table><h3>7. Activity Log</h3><table><tr><th style=\"width:110px\">Date/Time</th><th>Notable Activities</th></tr>");
            foreach (var l in log) h.Append("<tr><td>" + H(U.Local(l.Key, z, "MM/dd HH:mm")) + "</td><td contenteditable>" + H(l.Value) + "</td></tr>");
            h.Append("</table><table><tr><th>8. Prepared by</th><td contenteditable>" + H(preparer) + "</td><th>Date/Time</th><td>" + H(U.Local(Crypto.NowMs(), z, "yyyy-MM-dd HH:mm")) + "</td><th>Signature</th><td style=\"width:160px\"></td></tr></table>");
            h.Append("<p>ICS 214, Page 1</p></body></html>");
            html = h.ToString();
        }

        // Deployment report: kept after the recordings are deleted.
        Dictionary<string, object> Report(long id)
        {
            var d = Db.Row("SELECT * FROM deployments WHERE id=@p0", id);
            long from = U.L(d, "started_utc", U.L(d, "start_utc")), to = U.L(d, "closed_utc", U.L(d, "end_utc", Crypto.NowMs()));
            var kit = Db.Query("SELECT camera_id, position, record_mode FROM deployment_cameras WHERE deployment_id=@p0", id);
            double hours = 0;
            foreach (var k in kit)
                hours += Db.Long("SELECT COALESCE(SUM(MIN(end_utc,@p2)-MAX(start_utc,@p1)),0) FROM segments WHERE camera_id=@p0 AND end_utc>@p1 AND start_utc<@p2", U.S(k, "camera_id"), from, to) / 3600000.0;
            return new Dictionary<string, object> {
                { "ok", true }, { "deployment", d }, { "cameras", kit }, { "hoursRecorded", Math.Round(hours, 2) },
                { "eventsBySeverity", Db.Query("SELECT severity, COUNT(*) n FROM events WHERE deployment_id=@p0 GROUP BY severity", id) },
                { "faceSearch", U.S(d, "face_mode", "off") }, { "faceSearches", Db.Long("SELECT COUNT(*) FROM audit WHERE action LIKE 'search.face%' AND detail_json LIKE @p0", "%\"deployment\":" + id + "%") },
                { "evidencePackages", Db.Query("SELECT id, created_utc, created_by, sha256 FROM exports WHERE deployment_id=@p0 AND kind='evidence'", id) },
                { "deletedUtc", d == null ? null : d["deleted_utc"] } };
        }

        // "Both, main stream kept only around motion" etc., for the ICS 214 and the evidence package: says plainly that
        // main-stream footage outside the triggers was not kept
        static string RecordText(Dictionary<string, object> k)
        {
            string mode = U.S(k, "record_mode") ?? "Sub", w = MainWhenOf(U.S(k, "main_when"));
            if (w == "always" || !(mode == "Main" || mode == "Both")) return mode;
            return mode + ", main stream kept only around " + (w == "motion" ? "motion" : w == "alerts" ? "alerts and notes" : "motion, alerts and notes");
        }
    }
}
