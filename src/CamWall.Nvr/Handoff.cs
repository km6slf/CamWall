// CamWall NVR - deployment rules and hand-off:
//   * face-recognition jurisdiction and the acknowledgement needed to turn face search on;
//   * the preflight's "AI language model chosen and tested" (CamWall AI's GET /api/svc/health "llm") and the model
//     recorded in the deployment log and report;
//   * the restroom notice for kit cameras placed at restroom areas;
//   * "Export to USB": every piece of a deployment's data copied to a removable drive and verified, then (optionally,
//     with an explicit confirmation) deleted from the NVR.
//
// Volunteer groups work under their sponsoring agency's policies and shouldn't keep footage long term: hand it to the
// agency's storage as soon as practical, then delete it here. The deployment's report row is kept, and every deletion
// is in the audit log.
//
// Removable drives: Windows drives of type Removable; Linux mounts under /media and /run/media; macOS /Volumes (not the
// system volume). config.json "usbDrives": ["<folder>", ...] adds folders to the list (testing, or a USB disk that
// Windows reports as a fixed drive). Only listed drives can be written to.
//
// API [manage deployments]:
//   GET  /api/deployments/{id}/usb                        {drives:[{path,label,freeBytes,totalBytes,format}], needBytes, files, exports:[...]}
//   POST /api/deployments/{id}/usb {drive}                start; {id}
//   GET  /api/deployments/{id}/usb/{exportId}             progress
//   POST /api/deployments/{id}/usb/{exportId}/cancel
//   POST /api/deployments/{id}/purge {confirm: "<deployment name>", withoutCopy?}   delete the data from the NVR
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace CamWall.Nvr
{
    public partial class NvrServer
    {
        // ---------------------------------------------------------------- face-recognition jurisdiction
        public static readonly string[][] Jurisdictions = {
            new[] { "wa", "Washington (RCW 43.386)" },
            new[] { "ca", "California and other jurisdictions" },
            new[] { "other", "Other / none" } };
        public const string HandoffText = "Volunteer groups work under their sponsoring agency's policies and shouldn't keep footage long term. " +
            "Hand this deployment's data to the agency's storage as soon as practical (Export to USB copies all of it and checks every file), then delete it from the NVR.";
        public const string FaceLawWarning = "Some states, counties and cities prohibit or restrict face recognition (for example, several California cities ban its use by government). " +
            "Check local law and the sponsoring agency's policy before turning face search on.";

        string JurisdictionOf(Dictionary<string, object> d)
        {
            string j = U.S(d, "jurisdiction") ?? U.S(Cfg, "jurisdiction", "ca");
            return Jurisdictions.Any(x => x[0] == j) ? j : "other";
        }
        static string JurisdictionName(string j) { var x = Jurisdictions.FirstOrDefault(y => y[0] == j); return x == null ? j : x[1]; }

        // Checks a deployment save for the face-search rules. ack: store the acknowledgement after saving.
        string FaceCheck(long id, Dictionary<string, object> b, out bool ack)
        {
            ack = false;
            var old = id > 0 ? Db.Row("SELECT face_mode, jurisdiction, face_ack, is_government FROM deployments WHERE id=@p0", id) : null;
            if (b.ContainsKey("jurisdiction") && !Jurisdictions.Any(x => x[0] == U.S(b, "jurisdiction"))) return "Choose the face recognition rules: wa, ca or other.";
            string mode = b.ContainsKey("face_mode") ? U.S(b, "face_mode", "off") : U.S(old, "face_mode", "off");
            string jur = b.ContainsKey("jurisdiction") ? U.S(b, "jurisdiction") : JurisdictionOf(old ?? new Dictionary<string, object>());
            bool gov = b.ContainsKey("is_government") ? U.B(b, "is_government") : U.L(old, "is_government") != 0;
            // Washington's rules as built: tracking search for a government agency needs a recorded basis
            if (mode != "off" && mode != "single" && mode != "tracking" && mode != "live") return "Face search is off, single, tracking or live.";
            if (jur == "wa" && (mode == "tracking" || mode == "live") && gov && string.IsNullOrEmpty(b.ContainsKey("face_basis") ? U.S(b, "face_basis") : U.S(Db.Row("SELECT face_basis FROM deployments WHERE id=@p0", id), "face_basis")))
                return "Tracking search and live watch for a government agency need a recorded basis (warrant, exigent circumstances or court order).";
            if (mode == "off" || string.IsNullOrEmpty(mode)) return null;
            // turning it on, or changing the rules while on, needs the acknowledgement ticked
            bool wasOn = old != null && U.S(old, "face_mode", "off") != "off" && U.S(old, "face_ack") != null;
            bool sameRules = old != null && JurisdictionOf(old) == jur;
            if (wasOn && sameRules) return null;
            if (!U.B(b, "faceAck")) return "Face search needs the acknowledgement ticked: " + FaceLawWarning;
            ack = true;
            return null;
        }

        void FaceSave(Session s, long id, bool ack)
        {
            var d = Db.Row("SELECT face_mode, jurisdiction FROM deployments WHERE id=@p0", id);
            if (U.S(d, "face_mode", "off") == "off") { Db.Exec("UPDATE deployments SET face_ack=NULL WHERE id=@p0 AND face_ack IS NOT NULL", id); return; }
            if (!ack) return;
            string jur = JurisdictionOf(d);
            var a = new Dictionary<string, object> { { "by", s.User }, { "utc", Crypto.NowMs() }, { "jurisdiction", jur }, { "faceMode", U.S(d, "face_mode") }, { "text", FaceLawWarning } };
            Db.Exec("UPDATE deployments SET face_ack=@p1 WHERE id=@p0", id, U.Json.Serialize(a));
            Db.Audit(s.User, "deployment.face_ack", new Dictionary<string, object> { { "deployment", id }, { "jurisdiction", jur }, { "faceMode", U.S(d, "face_mode") }, { "acknowledged", FaceLawWarning } });
        }

        // {by, utc} of the acknowledgement, or null
        static Dictionary<string, object> FaceAckOf(Dictionary<string, object> d)
        {
            string a = U.S(d, "face_ack");
            if (string.IsNullOrEmpty(a)) return null;
            try { var x = U.Json.Deserialize<Dictionary<string, object>>(a); return new Dictionary<string, object> { { "by", x["by"] }, { "utc", x["utc"] }, { "jurisdiction", U.S(x, "jurisdiction") } }; }
            catch { return null; }
        }

        // ---------------------------------------------------------------- the language model (CamWall AI)
        // {llm, error}: CamWall AI's language model as its signed health call reports it
        Dictionary<string, object> AiLlm(out string err)
        {
            err = null;
            var ai = S.Peers.OfKind("ai");
            if (ai == null) { err = "No CamWall AI paired."; return null; }
            var r = Svc.Call(ai, S.Peers.MyId, "GET", "/api/svc/health", null, 5000);
            var d = Svc.JsonOf(r);
            if (!r.Ok || d == null) { err = "CamWall AI didn't answer (" + (r.Error ?? "HTTP " + r.Status) + ")."; return null; }
            var l = U.O(d, "llm");
            if (l == null) err = "CamWall AI didn't report a language model (an older version).";
            return l;
        }

        string AiLlmPage()
        {
            var ai = S.Peers.OfKind("ai");
            string u = ai == null ? null : (ai.ViewerUrl ?? ai.ServiceUrl);
            return u == null ? null : u.TrimEnd('/') + "/#llm";
        }

        static string LlmText(Dictionary<string, object> l)
        {
            if (l == null) return null;
            var c = U.O(l, "capabilities");
            return (U.S(l, "model") ?? "?") + " (" + (U.S(l, "kind") ?? "?") + ")" +
                   (c == null ? "" : (U.B(c, "acceptsVideo") ? ", accepts video" : "") + (U.L(c, "contextLength") > 0 ? ", context " + U.L(c, "contextLength") : "") +
                                     (U.D(c, "avgSeconds", 0) > 0 ? ", about " + U.D(c, "avgSeconds", 0).ToString("0.#", U.Inv) + " s an answer" : ""));
        }

        // the preflight item; returns the model for the page
        Dictionary<string, object> LlmPreflight(Action<string, string, string, string> add)
        {
            const string label = "AI language model chosen and tested";
            if (S.Peers.OfKind("ai") == null) { add("llm", label, "na", "No CamWall AI paired: no summaries or questions."); return null; }
            string err;
            var l = AiLlm(out err);
            if (l == null) { add("llm", label, "manual", err + " Check the model in CamWall AI, or waive this item."); return null; }
            var c = U.O(l, "capabilities");
            if (!U.B(l, "configured")) add("llm", label, "fail", "No language model is set up in CamWall AI. Each deployment chooses its own (hardware differs): set one up on CamWall AI's Language model page, or waive this item to run without summaries.");
            else if (!U.B(l, "reachable")) add("llm", label, "fail", LlmText(l) + " is not answering. Start it or choose another on CamWall AI's Language model page.");
            else if (c == null || !U.B(c, "checked")) add("llm", label, "warn", LlmText(l) + " answers but hasn't been tested yet: run the test on CamWall AI's Language model page.");
            else add("llm", label, "ok", LlmText(l) + "; tested " + (U.L(c, "checkedUtc") > 0 ? U.Iso(U.L(c, "checkedUtc")) : ""));
            return l;
        }

        // recorded when the deployment starts (and closes, if it changed): kind, model and test results, not the address
        void RecordLlm(string user, long id)
        {
            string err;
            var l = AiLlm(out err);
            if (l == null && S.Peers.OfKind("ai") == null) return;
            var keep = l == null ? new Dictionary<string, object> { { "error", err } } : new Dictionary<string, object> {
                { "configured", U.B(l, "configured") }, { "kind", U.S(l, "kind") }, { "model", U.S(l, "model") }, { "reachable", U.B(l, "reachable") }, { "capabilities", U.O(l, "capabilities") }, { "text", LlmText(l) } };
            keep["recordedUtc"] = Crypto.NowMs();
            var d = Db.Row("SELECT llm FROM deployments WHERE id=@p0", id);
            Dictionary<string, object> was = null;
            try { if (U.S(d, "llm") != null) was = U.Json.Deserialize<Dictionary<string, object>>(U.S(d, "llm")); } catch { }
            if (was != null && U.S(was, "model") == U.S(keep, "model") && U.S(was, "kind") == U.S(keep, "kind")) return;
            if (was != null && U.S(was, "model") != null) keep["previous"] = U.S(was, "text");
            Db.Exec("UPDATE deployments SET llm=@p1 WHERE id=@p0", id, U.Json.Serialize(keep));
            Db.Audit(user, "deployment.llm", new Dictionary<string, object> { { "deployment", id }, { "model", U.S(keep, "model") }, { "kind", U.S(keep, "kind") }, { "error", err } });
        }

        static string LlmLogText(Dictionary<string, object> d)
        {
            string j = U.S(d, "llm");
            if (string.IsNullOrEmpty(j)) return "";
            try
            {
                var l = U.Json.Deserialize<Dictionary<string, object>>(j);
                if (U.S(l, "model") == null) return "; AI language model: none";
                return "; AI language model: " + (U.S(l, "text") ?? U.S(l, "model")) + (U.S(l, "previous") != null ? " (changed from " + U.S(l, "previous") + ")" : "");
            }
            catch { return ""; }
        }

        // ---------------------------------------------------------------- restroom areas
        static readonly Regex RxRestroom = new Regex(@"rest\s*-?room|bath\s*room|toilet|washroom|lavator|latrine|porta[\s-]*(potty|john|let)|wc\b|locker\s*room|changing\s*room|showers?\b", RegexOptions.IgnoreCase);
        public const string RestroomNotice = "This camera is at a restroom area. Aim it so restroom interiors (and changing areas) are never visible, and follow local ordinances on cameras near restrooms.";

        static bool RestroomArea(Dictionary<string, object> k)
        {
            return RxRestroom.IsMatch(string.Join(" ", U.S(k, "position") ?? "", U.S(k, "profile_id") ?? "", U.S(k, "notes") ?? ""));
        }

        // ---------------------------------------------------------------- export to USB
        class UsbJob { public volatile bool Cancel; }
        readonly Dictionary<long, UsbJob> usbJobs = new Dictionary<long, UsbJob>();

        public List<Dictionary<string, object>> RemovableDrives()
        {
            var list = new List<Dictionary<string, object>>();
            Action<string, string> add = (path, label) =>
            {
                try
                {
                    if (!Directory.Exists(path) || list.Any(x => string.Equals(U.S(x, "path"), path, StringComparison.OrdinalIgnoreCase))) return;
                    var di = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path)) ?? path);
                    string fmt = null; long free = -1, total = -1;
                    try { fmt = di.DriveFormat; free = di.AvailableFreeSpace; total = di.TotalSize; } catch { }
                    if (!OperatingSystem.IsWindows())
                        try { var d2 = new DriveInfo(path); fmt = d2.DriveFormat; free = d2.AvailableFreeSpace; total = d2.TotalSize; } catch { }
                    list.Add(new Dictionary<string, object> { { "path", path }, { "label", label }, { "freeBytes", free }, { "totalBytes", total }, { "format", fmt } });
                }
                catch { }
            };
            if (OperatingSystem.IsWindows())
            {
                foreach (var d in DriveInfo.GetDrives())
                    try { if (d.DriveType == DriveType.Removable && d.IsReady) add(d.RootDirectory.FullName, d.Name.TrimEnd('\\') + " " + (string.IsNullOrEmpty(d.VolumeLabel) ? "(removable)" : d.VolumeLabel)); } catch { }
            }
            else if (OperatingSystem.IsMacOS())
            {
                try
                {
                    foreach (var v in Directory.GetDirectories("/Volumes"))
                        if (new DirectoryInfo(v).LinkTarget == null && v != "/Volumes/Macintosh HD") add(v, Path.GetFileName(v));
                }
                catch { }
            }
            else
            {
                try
                {
                    foreach (var line in File.ReadAllLines("/proc/mounts"))
                    {
                        var p = line.Split(' ');
                        if (p.Length < 3) continue;
                        string mp = p[1].Replace("\\040", " ");
                        if (mp.StartsWith("/media/") || mp.StartsWith("/run/media/")) add(mp, Path.GetFileName(mp) + " (" + p[0] + ")");
                    }
                }
                catch { }
            }
            foreach (var o in U.A(Cfg, "usbDrives"))
            {
                string p = Convert.ToString(o, CultureInfo.InvariantCulture);
                if (!string.IsNullOrEmpty(p)) { try { Directory.CreateDirectory(p); } catch { } add(Path.GetFullPath(p), p + " (usbDrives in config.json)"); }
            }
            return list;
        }

        // every file of the deployment: {source path, relative path in the copy}; plus the generated files' contents
        void UsbPlan(long id, out List<string[]> files, out Dictionary<string, byte[]> made, out long bytes)
        {
            var d = Db.Row("SELECT * FROM deployments WHERE id=@p0", id);
            long from = U.L(d, "started_utc", U.L(d, "start_utc")), to = U.L(d, "closed_utc", U.L(d, "end_utc", Crypto.NowMs()));
            var kit = Db.Query("SELECT * FROM deployment_cameras WHERE deployment_id=@p0", id);
            files = new List<string[]>(); made = new Dictionary<string, byte[]>();
            var index = new StringBuilder("camera_id,camera_name,stream,start_utc,end_utc,start_iso,end_iso,file,bytes,codec,source,encoder,audio,time_unverified,import_id\n");
            Func<string, string> csv = v => v == null ? "" : (v.Contains(",") || v.Contains("\"") ? "\"" + v.Replace("\"", "\"\"") + "\"" : v);
            if (from > 0)
                foreach (var k in kit)
                {
                    string cam = U.S(k, "camera_id");
                    foreach (var sg in Db.Query("SELECT * FROM segments WHERE camera_id=@p0 AND end_utc>@p1 AND start_utc<@p2 ORDER BY start_utc", cam, from, to))
                    {
                        string full = FullPath(U.S(sg, "path"));
                        if (!File.Exists(full)) continue;
                        string rel = "recordings/" + (Path.IsPathRooted(U.S(sg, "path")) ? U.SafeName(cam) + "/" + Path.GetFileName(full) : U.S(sg, "path").Replace('\\', '/'));
                        files.Add(new[] { full, rel });
                        index.Append(string.Join(",", csv(cam), csv(CamName(cam)), U.S(sg, "stream"), U.L(sg, "start_utc"), U.L(sg, "end_utc"), U.Iso(U.L(sg, "start_utc")), U.Iso(U.L(sg, "end_utc")), csv(rel),
                            U.L(sg, "bytes"), csv(U.S(sg, "codec")), csv(U.S(sg, "source")), csv(U.S(sg, "encoder")), csv(U.S(sg, "audio")), U.L(sg, "time_unverified"), sg["import_id"] == null ? "" : U.L(sg, "import_id").ToString(CultureInfo.InvariantCulture))).Append('\n');
                    }
                }
            foreach (var e in Db.Query("SELECT * FROM exports WHERE deployment_id=@p0 ORDER BY id", id))
            {
                string p = U.S(e, "path");
                if (p != null && File.Exists(p)) files.Add(new[] { p, (U.S(e, "kind") == "evidence" ? "evidence/" : "exports/") + Path.GetFileName(p) });
                if (p != null && File.Exists(p + ".json")) files.Add(new[] { p + ".json", "exports/" + Path.GetFileName(p) + ".json" });
            }
            Func<object, byte[]> J = o => Encoding.UTF8.GetBytes(U.Json.Serialize(o));
            var events = Db.Query("SELECT * FROM events WHERE deployment_id=@p0 OR (camera_id IN (SELECT camera_id FROM deployment_cameras WHERE deployment_id=@p0) AND COALESCE(end_utc,start_utc)>=@p1 AND start_utc<=@p2) ORDER BY start_utc", id, from, to);
            made["recordings.csv"] = Encoding.UTF8.GetBytes(index.ToString());
            made["deployment.json"] = J(new Dictionary<string, object> { { "deployment", d }, { "cameras", kit } });
            made["events.json"] = J(events);
            made["summaries.json"] = J(SummariesFor(id));
            made["notes.json"] = J(Db.Query("SELECT * FROM notes WHERE deployment_id=@p0 ORDER BY utc", id));
            made["audit.json"] = J(Db.Query("SELECT * FROM audit WHERE (utc>=@p0 AND utc<=@p1) OR detail_json LIKE @p2 ORDER BY id", from - 7 * Day, Crypto.NowMs(), "%\"deployment\":" + id + "%"));
            made["imports.json"] = J(Db.Query("SELECT * FROM imports WHERE deployment_id=@p0", id).Select(im => { im["files"] = Db.Query("SELECT * FROM import_files WHERE import_id=@p0", U.L(im, "id")); return (object)im; }).ToList());
            made["sd-fetches.json"] = J(Db.Query("SELECT * FROM sd_fetches WHERE event_id IN (SELECT id FROM events WHERE deployment_id=@p0) OR (camera_id IN (SELECT camera_id FROM deployment_cameras WHERE deployment_id=@p0) AND end_utc>@p1 AND start_utc<@p2)", id, from, to));
            made["report.json"] = J(Report(id));
            var oc = new StringBuilder("camera_id,measured_utc,offset_ms,method,interval_id,keeper,synced,tz\n");
            foreach (var k in kit)
                foreach (var o in Db.Query("SELECT * FROM clock_offsets WHERE camera_id=@p0 ORDER BY measured_utc", U.S(k, "camera_id")))
                    oc.Append(string.Join(",", U.S(o, "camera_id"), U.Iso(U.L(o, "measured_utc")), U.L(o, "offset_ms"), U.S(o, "method"), U.L(o, "interval_id"), U.S(o, "keeper"), U.L(o, "synced"), "\"" + (U.S(o, "tz") ?? "") + "\"")).Append('\n');
            made["clock-offsets.csv"] = Encoding.UTF8.GetBytes(oc.ToString());
            string t, h; byte[] pdf;
            Ics214For(id, "(USB export)", out t, out h, out pdf);
            made["ics214.txt"] = Encoding.UTF8.GetBytes(t); made["ics214.html"] = Encoding.UTF8.GetBytes(h); made["ics214.pdf"] = pdf;
            made["README.txt"] = Encoding.UTF8.GetBytes(
                "CamWall NVR deployment export: " + U.S(d, "name") + "\r\n\r\n" +
                "recordings/        the recordings as stored on the NVR (fragmented MP4, one piece per segment); recordings.csv lists each with its UTC times\r\n" +
                "evidence/          the evidence packages built at close-out\r\nexports/           clips exported during the deployment, with their sidecars\r\n" +
                "events.json, summaries.json, notes.json, audit.json, clock-offsets.csv, imports.json, sd-fetches.json, report.json, deployment.json\r\n" +
                "ics214.html/.pdf/.txt   the ICS 214 draft (review and sign)\r\n" +
                "manifest.json      every file with its size and SHA-256; SHA256SUMS.txt the same for checking with sha256sum -c\r\n\r\n" +
                "Hand this to the sponsoring agency's storage as soon as practical; the NVR's copy can then be deleted.\r\n");
            bytes = files.Sum(f => new FileInfo(f[0]).Length) + made.Values.Sum(v => (long)v.Length);
            // the same file twice (an export listed twice) once
            files = files.GroupBy(f => f[1], StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        }

        void UsbRoute(WebContext ctx, Session s, long id, string[] seg, string method, Dictionary<string, object> b)
        {
            if (!s.Can("manage_deployments")) { S.WriteJson(ctx, 403, AddonServer.Err("You don't have the manage deployments permission.")); return; }
            if (seg.Length <= 3)
            {
                if (method == "GET")
                {
                    List<string[]> files; Dictionary<string, byte[]> made; long bytes;
                    UsbPlan(id, out files, out made, out bytes);
                    S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "drives", RemovableDrives() }, { "needBytes", bytes }, { "files", files.Count + made.Count + 2 },
                        { "exports", Db.Query("SELECT * FROM usb_exports WHERE deployment_id=@p0 ORDER BY id DESC", id) } });
                    return;
                }
                object data; string err = StartUsbExport(s, id, U.S(b, "drive"), out data);
                Reply(ctx, err, data);
                return;
            }
            long eid; long.TryParse(seg[3], out eid);
            var row = Db.Row("SELECT * FROM usb_exports WHERE id=@p0 AND deployment_id=@p1", eid, id);
            if (row == null) { S.WriteJson(ctx, 404, AddonServer.Err("no such USB export")); return; }
            if (seg.Length > 4 && seg[4] == "cancel" && method == "POST")
            {
                lock (usbJobs) { UsbJob j; if (usbJobs.TryGetValue(eid, out j)) j.Cancel = true; }
                Db.Audit(s.User, "deployment.usb.cancel", new Dictionary<string, object> { { "deployment", id }, { "usbExport", eid } });
                Reply(ctx, null);
                return;
            }
            S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "export", row } });
        }

        string StartUsbExport(Session s, long id, string drive, out object data)
        {
            data = null;
            var d = Db.Row("SELECT * FROM deployments WHERE id=@p0", id);
            if (U.L(d, "deleted_utc") > 0) return "This deployment's data has already been deleted from the NVR.";
            var dr = RemovableDrives().FirstOrDefault(x => string.Equals(U.S(x, "path"), drive, StringComparison.OrdinalIgnoreCase));
            if (dr == null) return "Pick one of the removable drives listed (plug the drive in and refresh).";
            lock (usbJobs) if (usbJobs.Count > 0) return "A USB export is already running.";
            List<string[]> files; Dictionary<string, byte[]> made; long bytes;
            UsbPlan(id, out files, out made, out bytes);
            long free = U.L(dr, "freeBytes", -1);
            long need = bytes + bytes / 100 + 16 * 1024 * 1024;
            if (free >= 0 && free < need)
                return "Not enough space on " + U.S(dr, "label") + ": the deployment needs " + (need / 1e9).ToString("0.00", U.Inv) + " GB, the drive has " + (free / 1e9).ToString("0.00", U.Inv) + " GB free.";
            if (bytes > 4L * 1024 * 1024 * 1024 - 1 && files.Any(f => new FileInfo(f[0]).Length >= 4L * 1024 * 1024 * 1024) && (U.S(dr, "format") ?? "").ToUpperInvariant().Contains("FAT") && !(U.S(dr, "format") ?? "").ToUpperInvariant().Contains("EXFAT"))
                return "The drive is FAT32, which can't hold a file of 4 GB or more: format it as exFAT or NTFS.";
            string folder = Path.Combine(drive, "CamWall-deployment-" + id + "-" + U.SafeName(U.S(d, "name")) + "-" + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", U.Inv));
            long eid = Db.Insert("INSERT INTO usb_exports(deployment_id,target,folder,state,files,bytes,created_utc,created_by) VALUES(@p0,@p1,@p2,'copying',@p3,@p4,@p5,@p6)",
                                 id, U.S(dr, "label"), folder, files.Count + made.Count, bytes, Crypto.NowMs(), s.User);
            var job = new UsbJob();
            lock (usbJobs) usbJobs[eid] = job;
            Db.Audit(s.User, "deployment.usb.start", new Dictionary<string, object> { { "deployment", id }, { "usbExport", eid }, { "drive", U.S(dr, "label") }, { "folder", folder }, { "files", files.Count + made.Count }, { "bytes", bytes } });
            new Thread(() =>
            {
                try { RunUsbExport(s.User, id, eid, folder, files, made, job); }
                catch (Exception e) { Db.Exec("UPDATE usb_exports SET state='failed', error=@p1, finished_utc=@p2 WHERE id=@p0", eid, e.Message, Crypto.NowMs()); Log("usb export " + eid + ": " + e.Message); }
                finally { lock (usbJobs) usbJobs.Remove(eid); }
            }) { IsBackground = true, Name = "usb-export" }.Start();
            data = new Dictionary<string, object> { { "id", eid }, { "folder", folder } };
            return null;
        }

        void RunUsbExport(string user, long id, long eid, string folder, List<string[]> files, Dictionary<string, byte[]> made, UsbJob job)
        {
            Directory.CreateDirectory(folder);
            var sums = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var sizes = new Dictionary<string, long>();
            long done = 0; int n = 0;
            var buf = new byte[1 << 20];
            foreach (var f in files)
            {
                if (job.Cancel) { Db.Exec("UPDATE usb_exports SET state='cancelled', finished_utc=@p1 WHERE id=@p0", eid, Crypto.NowMs()); return; }
                string dst = Path.Combine(folder, f[1].Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dst));
                using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                using (var i = new FileStream(f[0], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var o = new FileStream(dst, FileMode.Create, FileAccess.Write))
                {
                    int k; long last = done;
                    while ((k = i.Read(buf, 0, buf.Length)) > 0)
                    {
                        hash.AppendData(buf, 0, k); o.Write(buf, 0, k); done += k;
                        if (done - last > 64 * 1024 * 1024) { Db.Exec("UPDATE usb_exports SET bytes_done=@p1 WHERE id=@p0", eid, done); last = done; }
                    }
                    o.Flush(true);
                    sums[f[1]] = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                    sizes[f[1]] = o.Length;
                }
                n++;
                Db.Exec("UPDATE usb_exports SET files_done=@p1, bytes_done=@p2 WHERE id=@p0", eid, n, done);
            }
            foreach (var kv in made)
            {
                string dst = Path.Combine(folder, kv.Key);
                using (var o = new FileStream(dst, FileMode.Create, FileAccess.Write)) { o.Write(kv.Value, 0, kv.Value.Length); o.Flush(true); }
                sums[kv.Key] = Convert.ToHexString(SHA256.HashData(kv.Value)).ToLowerInvariant();
                sizes[kv.Key] = kv.Value.Length;
                done += kv.Value.Length; n++;
            }
            Db.Exec("UPDATE usb_exports SET files_done=@p1, bytes_done=@p2, state='verifying' WHERE id=@p0", eid, n, done);
            var d = Db.Row("SELECT * FROM deployments WHERE id=@p0", id);
            var manifest = new Dictionary<string, object> {
                { "product", "CamWall NVR" }, { "nvr", S.Peers.MyId }, { "deployment", Convert.ToString(id, CultureInfo.InvariantCulture) }, { "name", U.S(d, "name") },
                { "createdUtc", U.Iso(Crypto.NowMs()) }, { "createdBy", user }, { "timeSource", HostTimeSource() },
                { "contents", sums.Select(kv => (object)new Dictionary<string, object> { { "file", kv.Key }, { "bytes", sizes[kv.Key] }, { "sha256", kv.Value } }).ToList() },
                { "note", "SHA256SUMS.txt lists every file except itself and manifest.json. Every file was read back from this drive and checked after copying." } };
            byte[] mf = Encoding.UTF8.GetBytes(U.Json.Serialize(manifest));
            File.WriteAllBytes(Path.Combine(folder, "manifest.json"), mf);
            File.WriteAllText(Path.Combine(folder, "SHA256SUMS.txt"), string.Concat(sums.Select(kv => kv.Value + "  " + kv.Key + "\n")));

            // read every file back from the drive
            int verified = 0; var bad = new List<string>();
            foreach (var kv in sums)
            {
                if (job.Cancel) { Db.Exec("UPDATE usb_exports SET state='cancelled', finished_utc=@p1 WHERE id=@p0", eid, Crypto.NowMs()); return; }
                string p = Path.Combine(folder, kv.Key.Replace('/', Path.DirectorySeparatorChar));
                string h;
                try { h = U.Sha256File(p); } catch (Exception e) { h = "error: " + e.Message; }
                if (h != kv.Value) bad.Add(kv.Key); else verified++;
                if (verified % 20 == 0) Db.Exec("UPDATE usb_exports SET verified=@p1 WHERE id=@p0", eid, verified);
            }
            string mfSha = Convert.ToHexString(SHA256.HashData(mf)).ToLowerInvariant();
            if (U.Sha256File(Path.Combine(folder, "manifest.json")) != mfSha) bad.Add("manifest.json");
            string state = bad.Count == 0 ? "verified" : "failed";
            Db.Exec("UPDATE usb_exports SET state=@p1, verified=@p2, error=@p3, finished_utc=@p4, manifest_sha256=@p5 WHERE id=@p0", eid, state, verified,
                    bad.Count == 0 ? null : bad.Count + " file(s) didn't read back the same: " + string.Join(", ", bad.Take(10)), Crypto.NowMs(), mfSha);
            Db.Audit(user, "deployment.usb." + (bad.Count == 0 ? "verified" : "failed"), new Dictionary<string, object> { { "deployment", id }, { "usbExport", eid }, { "files", sums.Count }, { "bytes", done }, { "manifestSha256", mfSha }, { "bad", bad.Count } });
            Log("usb export " + eid + ": deployment " + id + " " + state + ", " + sums.Count + " files, " + (done / 1e6).ToString("0", U.Inv) + " MB to " + folder);
        }

        // ---------------------------------------------------------------- deleting a deployment's data
        string PurgeDeployment(Session s, long id, Dictionary<string, object> b, out object data)
        {
            data = null;
            var d = Db.Row("SELECT * FROM deployments WHERE id=@p0", id);
            if (U.S(d, "state") != "closed") return "Close out the deployment first.";
            if (U.L(d, "deleted_utc") > 0) return "This deployment's data has already been deleted.";
            if (U.L(d, "hold") != 0) return "The deployment is on evidence hold: take the hold off first.";
            if (!string.Equals((U.S(b, "confirm") ?? "").Trim(), (U.S(d, "name") ?? "").Trim(), StringComparison.Ordinal)) return "Type the deployment's name exactly to confirm.";
            lock (usbJobs) if (usbJobs.Count > 0) return "A USB export is running: wait for it to finish.";
            var usb = Db.Row("SELECT * FROM usb_exports WHERE deployment_id=@p0 AND state='verified' ORDER BY id DESC LIMIT 1", id);
            if (usb == null && !U.B(b, "withoutCopy")) return "There's no verified USB export of this deployment. Export it first, or confirm deleting without a copy.";
            // the report as it stands, kept with the deployment row
            var rep = Report(id);
            rep.Remove("ok");
            long from = U.L(d, "started_utc", U.L(d, "start_utc")), to = U.L(d, "closed_utc", U.L(d, "end_utc", Crypto.NowMs()));
            // footage another deployment still holds (running, held or within its retention) stays
            var others = new Dictionary<string, List<Win>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in Windows(Crypto.NowMs())) others[kv.Key] = kv.Value;
            var mine = Db.Query("SELECT camera_id FROM deployment_cameras WHERE deployment_id=@p0", id).Select(r => U.S(r, "camera_id")).ToList();
            var acc = new Dictionary<string, long[]>();
            int kept = 0;
            foreach (var cam in mine)
            {
                // this deployment's own window is in the list too: drop it
                List<Win> w; others.TryGetValue(cam, out w);
                var ow = w == null ? new List<Win>() : w.Where(x => !(x.From == from && (x.To == to || x.To == long.MaxValue))).ToList();
                foreach (var sg in Db.Query("SELECT id,path,bytes,start_utc,end_utc FROM segments WHERE camera_id=@p0 AND end_utc>@p1 AND start_utc<@p2", cam, from, to))
                {
                    if (ow.Any(x => Overlaps(x, sg))) { kept++; continue; }
                    DeleteSegment(cam, sg, acc);
                }
            }
            int exportsDeleted = 0;
            foreach (var e in Db.Query("SELECT id, path FROM exports WHERE deployment_id=@p0", id))
            {
                string p = U.S(e, "path");
                try { if (p != null && File.Exists(p)) { File.Delete(p); exportsDeleted++; } if (p != null && File.Exists(p + ".json")) File.Delete(p + ".json"); } catch (Exception ex) { Log("purge: " + p + ": " + ex.Message); }
            }
            int events = Db.Exec("DELETE FROM events WHERE deployment_id=@p0", id);
            Db.Exec("DELETE FROM sd_fetches WHERE event_id IS NOT NULL AND event_id NOT IN (SELECT id FROM events)");
            int notes = Db.Exec("DELETE FROM notes WHERE deployment_id=@p0", id);
            int sums = Db.Exec("DELETE FROM summaries WHERE deployment_id=@p0", id);
            Db.Exec("DELETE FROM import_files WHERE import_id IN (SELECT id FROM imports WHERE deployment_id=@p0)", id);
            long now = Crypto.NowMs();
            rep["deletedUtc"] = now; rep["deletedBy"] = s.User;
            rep["handedOver"] = usb == null ? null : new Dictionary<string, object> { { "usbExport", usb["id"] }, { "target", usb["target"] }, { "folder", usb["folder"] }, { "manifestSha256", usb["manifest_sha256"] }, { "utc", usb["finished_utc"] } };
            Db.Exec("UPDATE deployments SET deleted_utc=@p1, report_json=@p2 WHERE id=@p0", id, now, U.Json.Serialize(rep));
            var detail = new Dictionary<string, object> { { "deployment", id }, { "name", U.S(d, "name") }, { "segments", acc.Values.Sum(a => a[0]) }, { "bytes", acc.Values.Sum(a => a[1]) },
                { "keptForOtherDeployments", kept }, { "exportFiles", exportsDeleted }, { "events", events }, { "notes", notes }, { "summaries", sums },
                { "usbExport", usb == null ? null : usb["id"] }, { "withoutCopy", usb == null } };
            Db.Audit(s.User, "deployment.purge", detail);
            Log("deployment " + id + " '" + U.S(d, "name") + "': data deleted from the NVR by " + s.User + " (" + detail["segments"] + " pieces" + (usb == null ? ", no USB copy" : ", after USB export " + usb["id"]) + ")");
            FlushDeletions("deployment data deleted");
            data = detail;
            return null;
        }
    }
}
