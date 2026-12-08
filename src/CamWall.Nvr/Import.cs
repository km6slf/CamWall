// CamWall NVR - SD-card import (the spec's "Ingest" and "Correcting SD-card footage").
//
// An import copies a camera's own recordings in, from a folder on the NVR computer (a USB card reader) or from files
// uploaded through the page, and stores them as segments (source 'sd-import', the Main stream unless chosen otherwise)
// on the NVR's clock, so the timeline, playback and export treat them like the NVR's own footage. Copied (-c copy)
// pieces are re-encoded to AV1 later by the background archive job, as for the recorder's copy fallback.
//
// Each file's start time, in the CAMERA's clock and local time, comes from its name:
//   Reolink        RecM01_20260314_081200_082000_....mp4 (RecM = main, RecS = sub)
//   Hikvision      ch01_20260314081200_20260314082000.mp4, <ip>_01_20260314081200123.mp4
//   Dahua/Amcrest  .../2026-03-14/001/dav/08/08.12.00-08.20.00[M][0@0][0].dav (the date from a folder name)
//   generic        any 2026-03-14_08-12-00, 20260314_081200, 20260314T081200 ... in the name
// or, failing that, from the container's creation_time (taken as UTC, as the container says). The camera's local time
// becomes camera UTC with its time zone: the import's own setting, else the zone the camera reported over ONVIF (the
// clock-offset log), else CamWall's camera time zone, else the deployment's, else this computer's.
//
// Camera UTC becomes NVR UTC with the camera's clock-offset log (camera UTC minus NVR UTC, in intervals that a sync or
// a reset starts): the offset is interpolated linearly between the two nearest readings of the interval the file's
// camera time falls in (readings cover "importGraceMinutes", default 15, either side); a file that runs past a step
// change is split at the step, each part with its own interval; a file outside every interval keeps the nearest
// offset known (or none) and is flagged "time unverified", shown hatched on the timeline and written in exports.
//
// API [manage deployments]:
//   POST /api/import/sd {camera, path | upload:true, deployment?, stream? ("Main"|"Sub"), tz?, timeFrom? ("auto"|"name"|
//        "metadata"), cameraByFolder? {"<folder name>": "<camera id>"}, dryRun?}  -> {ok, id} (dryRun: {ok, files:[...]})
//   PUT  /api/import/{id}/file?name=<relative path>   the file's bytes (upload imports, before start)
//   POST /api/import/{id}/start | /cancel
//   GET  /api/import?deployment=&camera=  ,  GET /api/import/{id}   progress, files, times used
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace CamWall.Nvr
{
    public partial class NvrServer
    {
        static readonly string[] VideoExt = { ".mp4", ".mov", ".m4v", ".mkv", ".avi", ".dav", ".ts", ".mts", ".264", ".h264", ".265", ".h265", ".asf" };
        readonly BlockingCollection<long> importQueue = new BlockingCollection<long>();
        readonly HashSet<long> importCancel = new HashSet<long>();
        string ImportDir(long id) { return Path.Combine(CacheDir, "import", id.ToString(CultureInfo.InvariantCulture)); }

        void StartImports()
        {
            // imports interrupted by a restart start again from the files not yet done
            foreach (var r in Db.Query("SELECT id FROM imports WHERE state IN ('queued','running')")) importQueue.Add(U.L(r, "id"));
            new Thread(() =>
            {
                foreach (var id in importQueue.GetConsumingEnumerable())
                {
                    if (!running) break;
                    try { RunImport(id); }
                    catch (Exception e) { Log("import " + id + ": " + e); Db.Exec("UPDATE imports SET state='failed', error=@p1, finished_utc=@p2 WHERE id=@p0", id, e.Message, Crypto.NowMs()); }
                }
            }) { IsBackground = true, Name = "sd-import" }.Start();
        }

        void ImportRoute(WebContext ctx, Session s, string[] seg, string method)
        {
            if (!s.Can("manage_deployments")) { S.WriteJson(ctx, 403, AddonServer.Err("You don't have the manage deployments permission.")); return; }
            var qs = ctx.Request.QueryString;
            if (seg.Length == 1 || (seg.Length == 2 && seg[1] == ""))
            {
                var where = new List<string>(); var args = new List<object>();
                if (!string.IsNullOrEmpty(qs["deployment"])) { where.Add("deployment_id=@p" + args.Count); args.Add(U.ParseUtc(qs["deployment"], 0)); }
                if (!string.IsNullOrEmpty(qs["camera"])) { where.Add("camera_id=@p" + args.Count); args.Add(qs["camera"]); }
                S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "imports", Db.Query("SELECT * FROM imports" + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "") + " ORDER BY id DESC LIMIT 100", args.ToArray()) } });
                return;
            }
            if (seg[1] == "sd")
            {
                if (method != "POST") { S.WriteJson(ctx, 405, AddonServer.Err("POST required")); return; }
                object data; string err = CreateImport(s, S.Parse(S.ReadBody(ctx)), out data);
                Reply(ctx, err, data);
                return;
            }
            long id;
            if (!long.TryParse(seg[1], out id)) { S.WriteJson(ctx, 404, AddonServer.Err("no such import")); return; }
            var im = Db.Row("SELECT * FROM imports WHERE id=@p0", id);
            if (im == null) { S.WriteJson(ctx, 404, AddonServer.Err("no such import")); return; }
            string act = seg.Length > 2 ? seg[2] : "";
            switch (act)
            {
                case "":
                    S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "import", im }, { "files", Db.Query("SELECT * FROM import_files WHERE import_id=@p0 ORDER BY id", id) } });
                    return;
                case "file":
                    {
                        if (U.S(im, "state") != "uploading") { S.WriteJson(ctx, 400, AddonServer.Err("This import isn't taking uploads.")); return; }
                        string name = qs["name"];
                        string rel = SafeRelPath(name);
                        if (rel == null || !VideoExt.Contains(Path.GetExtension(rel).ToLowerInvariant())) { S.WriteJson(ctx, 400, AddonServer.Err("Not a video file: " + name)); return; }
                        string f = Path.Combine(ImportDir(id), rel);
                        Directory.CreateDirectory(Path.GetDirectoryName(f));
                        long n = 0;
                        using (var o = File.Create(f)) { var buf = new byte[1 << 16]; int k; while ((k = ctx.Request.InputStream.Read(buf, 0, buf.Length)) > 0) { o.Write(buf, 0, k); n += k; } }
                        S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "bytes", n } });
                        return;
                    }
                case "start":
                    if (U.S(im, "state") != "uploading") { Reply(ctx, "This import has already started."); return; }
                    Db.Exec("UPDATE imports SET state='queued' WHERE id=@p0", id);
                    importQueue.Add(id);
                    Reply(ctx, null, new Dictionary<string, object> { { "id", id } });
                    return;
                case "cancel":
                    lock (importCancel) importCancel.Add(id);
                    if (U.S(im, "state") == "uploading" || U.S(im, "state") == "queued")
                    {
                        Db.Exec("UPDATE imports SET state='cancelled', finished_utc=@p1 WHERE id=@p0", id, Crypto.NowMs());
                        try { Directory.Delete(ImportDir(id), true); } catch { }
                    }
                    Db.Audit(s.User, "import.cancel", new Dictionary<string, object> { { "import", id } });
                    Reply(ctx, null);
                    return;
            }
            S.WriteJson(ctx, 404, AddonServer.Err("unknown import action"));
        }

        // a relative path from an upload, without ".." or a drive
        static string SafeRelPath(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var parts = name.Replace('\\', '/').Split('/').Where(p => p.Length > 0 && p != "." && p != "..").Select(p => U.SafeName(p)).ToList();
            return parts.Count == 0 ? null : Path.Combine(parts.ToArray());
        }

        string CreateImport(Session s, Dictionary<string, object> b, out object data)
        {
            data = null;
            string cam = U.S(b, "camera");
            var map = U.O(b, "cameraByFolder");
            if (string.IsNullOrEmpty(cam) && (map == null || map.Count == 0)) return "Choose the camera this SD card came from.";
            string stream = U.S(b, "stream", "Main") == "Sub" ? "Sub" : "Main";
            string path = U.S(b, "path");
            bool upload = U.B(b, "upload");
            if (!upload)
            {
                if (string.IsNullOrWhiteSpace(path)) return "Give the folder the SD card is in (on the NVR computer), or upload the files.";
                path = path.Trim().Trim('"');
                if (!Directory.Exists(path) && !File.Exists(path)) return "There is no folder or file " + path + " on the NVR computer.";
                var roots = U.A(Cfg, "importRoots").Select(x => Convert.ToString(x, CultureInfo.InvariantCulture)).ToList();
                if (roots.Count > 0 && !roots.Any(r => Path.GetFullPath(path).StartsWith(Path.GetFullPath(r), StringComparison.OrdinalIgnoreCase)))
                    return "Imports are allowed only from " + string.Join(", ", roots) + " (importRoots in config.json).";
            }
            string tz = U.S(b, "tz");
            string timeFrom = U.S(b, "timeFrom", "auto");
            long dep = U.L(b, "deployment", 0);
            var opts = new Dictionary<string, object> { { "timeFrom", timeFrom }, { "cameraByFolder", map } };
            if (U.B(b, "dryRun"))
            {
                if (upload) return "A dry run needs a folder.";
                var files = ListImportFiles(path).Take(500).Select(f => (object)PlanFile(f, path, cam, map, tz, timeFrom, dep)).ToList();
                data = new Dictionary<string, object> { { "files", files } };
                return null;
            }
            long id = Db.Insert("INSERT INTO imports(deployment_id,camera_id,stream,source,path,state,tz,created_utc,created_by,options) VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8,@p9)",
                dep > 0 ? (object)dep : null, cam, stream, upload ? "upload" : "folder", upload ? null : path, upload ? "uploading" : "queued", tz, Crypto.NowMs(), s.User, U.Json.Serialize(opts));
            Db.Audit(s.User, "import.sd", new Dictionary<string, object> { { "import", id }, { "camera", cam }, { "path", path }, { "upload", upload }, { "deployment", dep } });
            if (!upload) importQueue.Add(id);
            data = new Dictionary<string, object> { { "id", id } };
            return null;
        }

        static IEnumerable<string> ListImportFiles(string path)
        {
            if (File.Exists(path)) return new[] { path };
            return Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                            .Where(f => VideoExt.Contains(Path.GetExtension(f).ToLowerInvariant()) && !Path.GetFileName(f).StartsWith("."))
                            .OrderBy(f => f, StringComparer.Ordinal);
        }

        string CameraFor(string file, string root, string cam, Dictionary<string, object> map)
        {
            if (map != null && map.Count > 0)
            {
                string rel = root == null || !file.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? file : file.Substring(root.Length);
                foreach (var part in rel.Replace('\\', '/').Split('/'))
                    foreach (var kv in map) if (string.Equals(kv.Key, part, StringComparison.OrdinalIgnoreCase)) return Convert.ToString(kv.Value, CultureInfo.InvariantCulture);
            }
            return cam;
        }

        // ---------------------------------------------------------------- one import
        void RunImport(long id)
        {
            var im = Db.Row("SELECT * FROM imports WHERE id=@p0", id);
            if (im == null || (U.S(im, "state") != "queued" && U.S(im, "state") != "running")) return;
            if (Ff.Ffmpeg == null) { Db.Exec("UPDATE imports SET state='failed', error='ffmpeg not found' WHERE id=@p0", id); return; }
            Dictionary<string, object> opts;
            try { opts = U.Json.Deserialize<Dictionary<string, object>>(U.S(im, "options") ?? "{}"); } catch { opts = new Dictionary<string, object>(); }
            var map = U.O(opts, "cameraByFolder");
            string timeFrom = U.S(opts, "timeFrom", "auto");
            string root = U.S(im, "source") == "upload" ? ImportDir(id) : U.S(im, "path");
            Db.Exec("UPDATE imports SET state='running', started_utc=COALESCE(started_utc,@p1) WHERE id=@p0", id, Crypto.NowMs());
            // the file list (kept, so a restart carries on where it stopped)
            if (Db.Long("SELECT COUNT(*) FROM import_files WHERE import_id=@p0", id) == 0)
            {
                var files = root != null && (Directory.Exists(root) || File.Exists(root)) ? ListImportFiles(root).ToList() : new List<string>();
                Db.Tx(() =>
                {
                    foreach (var f in files)
                        Db.Exec("INSERT INTO import_files(import_id,name,path,camera_id,bytes,state) VALUES(@p0,@p1,@p2,@p3,@p4,'waiting')",
                                id, Path.GetRelativePath(File.Exists(root) ? Path.GetDirectoryName(root) : root, f).Replace('\\', '/'), f, CameraFor(f, root, U.S(im, "camera_id"), map), new FileInfo(f).Length);
                });
                Db.Exec("UPDATE imports SET files=@p1, bytes=@p2 WHERE id=@p0", id, files.Count, files.Sum(f => new FileInfo(f).Length));
                if (files.Count == 0) { Db.Exec("UPDATE imports SET state='failed', error='no video files found', finished_utc=@p1 WHERE id=@p0", id, Crypto.NowMs()); return; }
            }
            Log("import " + id + ": " + Db.Long("SELECT COUNT(*) FROM import_files WHERE import_id=@p0 AND state='waiting'", id) + " file(s) to import from " + root);
            int errors = 0;
            foreach (var f in Db.Query("SELECT * FROM import_files WHERE import_id=@p0 AND state IN ('waiting','working') ORDER BY id", id))
            {
                lock (importCancel) if (importCancel.Contains(id)) { Db.Exec("UPDATE imports SET state='cancelled', finished_utc=@p1 WHERE id=@p0", id, Crypto.NowMs()); FinishImport(id); return; }
                long fid = U.L(f, "id");
                Db.Exec("UPDATE import_files SET state='working' WHERE id=@p0", fid);
                string err = null;
                try { err = ImportFile(im, f, root, U.S(im, "tz"), timeFrom); }
                catch (Exception e) { err = e.Message; }
                if (err != null) { errors++; Db.Exec("UPDATE import_files SET state='error', error=@p1 WHERE id=@p0", fid, err); Log("import " + id + ": " + U.S(f, "name") + ": " + err); }
                Db.Exec("UPDATE imports SET files_done=files_done+1, bytes_done=bytes_done+@p1 WHERE id=@p0", id, U.L(f, "bytes"));
            }
            Db.Exec("UPDATE imports SET state=@p1, finished_utc=@p2, segments=(SELECT COALESCE(SUM(segments),0) FROM import_files WHERE import_id=@p0), " +
                    "unverified=(SELECT COUNT(*) FROM import_files WHERE import_id=@p0 AND unverified=1) WHERE id=@p0", id, errors > 0 ? "done with errors" : "done", Crypto.NowMs());
            FinishImport(id);
        }

        void FinishImport(long id)
        {
            var im = Db.Row("SELECT * FROM imports WHERE id=@p0", id);
            if (U.S(im, "source") == "upload") try { Directory.Delete(ImportDir(id), true); } catch { }
            lock (importCancel) importCancel.Remove(id);
            // the deployment the footage falls in, when none was given
            if (im != null && im["deployment_id"] == null)
            {
                var first = Db.Row("SELECT camera_id, start_utc FROM segments WHERE import_id=@p0 ORDER BY start_utc LIMIT 1", id);
                long dep = first == null ? 0 : DeploymentAt(U.S(first, "camera_id"), U.L(first, "start_utc"));
                if (dep > 0) Db.Exec("UPDATE imports SET deployment_id=@p1 WHERE id=@p0", id, dep);
            }
            Db.Audit(U.S(im, "created_by"), "import.done", new Dictionary<string, object> { { "import", id }, { "state", U.S(im, "state") }, { "segments", U.L(im, "segments") }, { "unverified", U.L(im, "unverified") } });
            Log("import " + id + ": " + U.S(im, "state") + ", " + U.L(im, "segments") + " piece(s), " + U.L(im, "skipped") + " skipped (already recorded), " + U.L(im, "unverified") + " file(s) with time unverified");
        }

        class Piece { public long FileOffMs, LenMs, CamStart, NvrStart, OffsetMs, Interval; public bool Unverified; public string Note; }

        // What the import would do with one file (also the dry run's answer).
        Dictionary<string, object> PlanFile(string file, string root, string cam, Dictionary<string, object> map, string tz, string timeFrom, long dep)
        {
            string camId = CameraFor(file, root, cam, map);
            double dur; string codec; int w, h; long fr; string err;
            var t = FileTime(file, camId, tz, timeFrom, dep, out err);
            var d = new Dictionary<string, object> { { "file", file }, { "camera", camId } };
            if (t == null) { d["error"] = err; return d; }
            Ff.Probe(file, false, out dur, out codec, out w, out h, out fr);
            d["timeFrom"] = t.From; d["cameraLocal"] = t.Local; d["tz"] = t.TzBasis; d["cameraUtc"] = t.CamUtc; d["durationS"] = Math.Round(dur, 1); d["codec"] = codec;
            d["pieces"] = Correct(camId, t.CamUtc, (long)(dur * 1000)).Select(p => (object)new Dictionary<string, object> {
                { "nvrStartUtc", p.NvrStart }, { "nvrStart", U.Iso(p.NvrStart) }, { "seconds", p.LenMs / 1000.0 }, { "offsetMs", p.OffsetMs }, { "interval", p.Interval }, { "unverified", p.Unverified }, { "note", p.Note } }).ToList();
            return d;
        }

        string ImportFile(Dictionary<string, object> im, Dictionary<string, object> f, string root, string tz, string timeFrom)
        {
            long id = U.L(im, "id"), fid = U.L(f, "id");
            string file = U.S(f, "path"), cam = U.S(f, "camera_id"), stream = U.S(im, "stream", "Main");
            if (!File.Exists(file)) return "the file is gone";
            if (string.IsNullOrEmpty(cam)) return "no camera for this file (cameraByFolder)";
            string err;
            var t = FileTime(file, cam, tz, timeFrom, U.L(im, "deployment_id", 0), out err);
            if (t == null) return err;
            double dur; string codec; int w, h; long fr;
            if (!Ff.Probe(file, false, out dur, out codec, out w, out h, out fr) || dur <= 0.5)
            {
                if (t.EndCamUtc > t.CamUtc) dur = (t.EndCamUtc - t.CamUtc) / 1000.0;
                if (codec == null) return "not a video ffmpeg can read";
                if (dur <= 0.5) return "the file has no length";
            }
            var pieces = Correct(cam, t.CamUtc, (long)Math.Round(dur * 1000));
            bool unver = pieces.Any(p => p.Unverified);
            Db.Exec("UPDATE import_files SET time_from=@p1, camera_local=@p2, camera_utc=@p3, start_utc=@p4, end_utc=@p5, offset_ms=@p6, interval_id=@p7, pieces=@p8, unverified=@p9, note=@p10 WHERE id=@p0",
                    fid, t.From, t.Local + " (" + t.TzBasis + ")", t.CamUtc, pieces[0].NvrStart, pieces[pieces.Count - 1].NvrStart + pieces[pieces.Count - 1].LenMs, pieces[0].OffsetMs, pieces[0].Interval,
                    pieces.Count, unver ? 1 : 0, string.Join("; ", pieces.Where(p => p.Note != null).Select(p => p.Note).Distinct()));
            Db.Exec("UPDATE imports SET time_basis=COALESCE(time_basis,@p1) WHERE id=@p0", id, t.From + ", " + t.TzBasis);

            // cut into the usual segment length (and at each split point), on keyframes, without re-encoding
            string work = Path.Combine(CacheDir, "import-work", id + "-" + fid);
            try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch { }
            Directory.CreateDirectory(work);
            try
            {
                int segSec = SegmentSeconds;
                var cuts = new SortedSet<double>();
                for (double x = segSec; x < dur; x += segSec) cuts.Add(Math.Round(x, 3));
                foreach (var p in pieces.Skip(1)) cuts.Add(Math.Round(p.FileOffMs / 1000.0, 3));
                bool copyVideo = codec == "h264" || codec == "hevc" || codec == "av1";
                string venc = copyVideo ? null : (Encoders.BestAv1ForBackground() ?? Encoders.BestFor("h264") ?? "libx264");
                var c = Camera(cam);
                bool audio = U.B(c, "recordAudio");
                string audioArgs = "-an ";
                if (audio)
                {
                    string ac = AudioCodecOf(file);
                    audioArgs = ac == null ? "-an " : "-map 0:a:0 " + (ac == "aac" || ac == "opus" ? "-c:a copy " : Ff.AudioArgs + " ");
                }
                string frag = "+frag_keyframe+empty_moov+default_base_moof";
                // re-encoding: the encoder's device before -i (VA-API) and its filter chain (upload to the GPU); software decoding
                string args = "-hide_banner -loglevel error -nostdin " + (copyVideo ? "" : Encoders.InputArgs(venc, true)) + "-fflags +genpts -i " + Ff.Q(file) + " -map 0:v:0 " + audioArgs +
                              (copyVideo ? "-c:v copy " + (codec == "hevc" ? "-tag:v hvc1 " : "") : EncoderPool.Filter(venc, "") + Encoders.Args(venc, U.S(Cfg, "quality", "Normal"), EncoderPool.CapKbps(stream, w, h, U.S(Cfg, "quality", "Normal"), EncoderPool.CodecOf(venc), 0)) + " ") +
                              "-f segment " + (cuts.Count > 0 ? "-segment_times " + string.Join(",", cuts.Select(x => x.ToString("0.###", U.Inv))) + " " : "-segment_time 86400 ") +
                              "-segment_format mp4 -segment_format_options movflags=" + frag + " -reset_timestamps 1 -segment_list list.csv -segment_list_type csv -y part_%05d.mp4";
                var r = Ff.Run(Ff.Ffmpeg, args, (int)Math.Max(120000, dur * 4000), false, work);
                string list = Path.Combine(work, "list.csv");
                if (!File.Exists(list)) return "ffmpeg could not cut the file: " + Ff.LastLine(r.Err);
                int made = 0, skipped = 0;
                foreach (var line in File.ReadAllLines(list))
                {
                    var parts = line.Split(',');
                    double s0, e0;
                    if (parts.Length < 3 || !double.TryParse(parts[1], NumberStyles.Float, U.Inv, out s0) || !double.TryParse(parts[2], NumberStyles.Float, U.Inv, out e0)) continue;
                    string pf = Path.Combine(work, parts[0].Trim('"'));
                    if (!File.Exists(pf) || e0 <= s0) continue;
                    long so = (long)Math.Round(s0 * 1000), eo = (long)Math.Round(e0 * 1000);
                    var pc = pieces.LastOrDefault(p => p.FileOffMs <= so + 50) ?? pieces[0];
                    long a = pc.NvrStart + (so - pc.FileOffMs), b = a + (eo - so);
                    // footage already on the NVR for this camera and stream (more than half of this piece) is kept, not doubled
                    long overlap = Db.Long("SELECT COALESCE(SUM(MIN(end_utc,@p3)-MAX(start_utc,@p2)),0) FROM segments WHERE camera_id=@p0 AND stream=@p1 AND end_utc>@p2 AND start_utc<@p3", cam, stream, a, b);
                    if (overlap * 2 > b - a) { skipped++; try { File.Delete(pf); } catch { } continue; }
                    if (IndexImported(pf, cam, stream, a, b, copyVideo ? "copy" : venc, pc.Unverified, id, w, h)) made++;
                }
                Db.Exec("UPDATE import_files SET state='done', segments=@p1 WHERE id=@p0", fid, made);
                Db.Exec("UPDATE imports SET segments=segments+@p1, skipped=skipped+@p2, unverified=unverified+@p3 WHERE id=@p0", id, made, skipped, unver ? 1 : 0);
                if (made == 0 && skipped == 0) return "no pieces came out of the file: " + Ff.LastLine(r.Err);
                return null;
            }
            finally { try { Directory.Delete(work, true); } catch { } }
        }

        static string AudioCodecOf(string file)
        {
            if (Ff.Ffprobe == null) return null;
            var r = Ff.Run(Ff.Ffprobe, "-v error -select_streams a:0 -show_entries stream=codec_name -of default=nw=1:nk=1 " + Ff.Q(file), 30000);
            string c = r.Out.Trim();
            return r.Exit == 0 && c.Length > 0 ? c : null;
        }

        bool IndexImported(string tmp, string cam, string stream, long a, long b, string encoder, bool unverified, long importId, int w, int h)
        {
            try
            {
                var t = DateTimeOffset.FromUnixTimeMilliseconds(a).UtcDateTime;
                string dir = Path.Combine(RecDir, U.SafeName(cam), t.ToString("yyyy-MM-dd", U.Inv), t.ToString("HH", U.Inv));
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, a + "-sd" + (stream == "Sub" ? "-sub" : "") + ".mp4");
                if (File.Exists(path)) path = Path.Combine(dir, a + "-sd-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".mp4");
                File.Move(tmp, path);
                long initBytes; int frags; string mime;
                Mp4.Inspect(path, out initBytes, out frags, out mime);
                long bytes = new FileInfo(path).Length;
                Db.Insert("INSERT INTO segments(camera_id,stream,start_utc,end_utc,path,bytes,codec,mime,width,height,keyframes,init_bytes,source,encoder,bitrate,audio,time_unverified,import_id,transcoded) " +
                          "VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8,@p9,@p10,@p11,'sd-import',@p12,@p13,@p14,@p15,@p16,0)",
                          cam, stream, a, b, RelPath(path), bytes, Mp4.CodecName(mime), mime, w, h, frags, initBytes, encoder, bytes * 8000 / Math.Max(1, b - a), Mp4.AudioOf(mime), unverified ? 1 : 0, importId);
                return true;
            }
            catch (Exception e) { Log("import: index " + tmp + ": " + e.Message); return false; }
        }

        // ---------------------------------------------------------------- the file's time, on the camera's clock
        class FileTimeInfo { public string From, Local, TzBasis; public long CamUtc, EndCamUtc; }

        static readonly Regex RxReolink = new Regex(@"Rec[MS]\d*_(\d{8})_(\d{6})_(\d{6})", RegexOptions.IgnoreCase);
        static readonly Regex RxHikCh = new Regex(@"ch\d+_(\d{14})(?:_(\d{14}))?", RegexOptions.IgnoreCase);
        static readonly Regex RxHikIp = new Regex(@"_\d{2}_(\d{14})(\d{3})?(?=[_.]|$)");
        static readonly Regex RxDahuaName = new Regex(@"(?:^|[^\d])(\d{2})\.(\d{2})\.(\d{2})-(\d{2})\.(\d{2})\.(\d{2})");
        static readonly Regex RxDahuaDate = new Regex(@"(\d{4})-(\d{2})-(\d{2})");
        static readonly Regex RxStartEnd = new Regex(@"(?:^|[^\d])(\d{14})_(\d{14})(?:[^\d]|$)");
        static readonly Regex RxGeneric = new Regex(@"(?:^|[^\d])(20\d{2})-?(\d{2})-?(\d{2})[_T\- ]?(\d{2})[-_:.h]?(\d{2})[-_:.m]?(\d{2})(?:[^\d]|$)", RegexOptions.IgnoreCase);

        // the camera-local start (and end, when the name has it) from the name; pattern says which camera family
        public static bool TimeFromName(string file, out DateTime start, out DateTime end, out string pattern)
        {
            start = end = DateTime.MinValue; pattern = null;
            string name = Path.GetFileName(file);
            Match m;
            Func<string, DateTime> ymdhms = s => DateTime.ParseExact(s, "yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            try
            {
                if ((m = RxReolink.Match(name)).Success)
                {
                    start = ymdhms(m.Groups[1].Value + m.Groups[2].Value);
                    end = ymdhms(m.Groups[1].Value + m.Groups[3].Value); if (end < start) end = end.AddDays(1);
                    pattern = "Reolink file name"; return true;
                }
                if ((m = RxHikCh.Match(name)).Success)
                {
                    start = ymdhms(m.Groups[1].Value); if (m.Groups[2].Success) end = ymdhms(m.Groups[2].Value);
                    pattern = "Hikvision file name"; return true;
                }
                if ((m = RxHikIp.Match(name)).Success)
                {
                    start = ymdhms(m.Groups[1].Value); if (m.Groups[2].Success) start = start.AddMilliseconds(int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
                    pattern = "Hikvision file name"; return true;
                }
                if ((m = RxDahuaName.Match(name)).Success)
                {
                    // the date is a folder: .../2026-03-14/001/dav/08/08.12.00-08.20.00[M][0@0][0].dav
                    var dm = RxDahuaDate.Matches(file.Replace('\\', '/')).Cast<Match>().LastOrDefault();
                    if (dm != null)
                    {
                        var day = new DateTime(int.Parse(dm.Groups[1].Value), int.Parse(dm.Groups[2].Value), int.Parse(dm.Groups[3].Value));
                        start = day.AddHours(int.Parse(m.Groups[1].Value)).AddMinutes(int.Parse(m.Groups[2].Value)).AddSeconds(int.Parse(m.Groups[3].Value));
                        end = day.AddHours(int.Parse(m.Groups[4].Value)).AddMinutes(int.Parse(m.Groups[5].Value)).AddSeconds(int.Parse(m.Groups[6].Value));
                        if (end < start) end = end.AddDays(1);
                        pattern = "Dahua/Amcrest file name"; return true;
                    }
                }
                if ((m = RxStartEnd.Match(name)).Success)
                {
                    start = ymdhms(m.Groups[1].Value); end = ymdhms(m.Groups[2].Value);
                    pattern = "file name (start_end)"; return true;
                }
                if ((m = RxGeneric.Match(name)).Success)
                {
                    start = new DateTime(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value),
                                         int.Parse(m.Groups[4].Value), int.Parse(m.Groups[5].Value), int.Parse(m.Groups[6].Value));
                    pattern = "file name (date and time)"; return true;
                }
            }
            catch { }
            return false;
        }

        static bool TimeFromMetadata(string file, out DateTime utc)
        {
            utc = DateTime.MinValue;
            if (Ff.Ffprobe == null) return false;
            var r = Ff.Run(Ff.Ffprobe, "-v error -show_entries format_tags=creation_time:stream_tags=creation_time -of default=nw=1:nk=1 " + Ff.Q(file), 30000);
            foreach (var line in r.Out.Replace("\r", "").Split('\n'))
            {
                DateTimeOffset t;
                if (DateTimeOffset.TryParse(line.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out t) && t.Year > 2000)
                { utc = t.UtcDateTime; return true; }
            }
            return false;
        }

        FileTimeInfo FileTime(string file, string cam, string tz, string timeFrom, long dep, out string err)
        {
            err = null;
            DateTime start, end; string pattern;
            if (timeFrom != "metadata" && TimeFromName(file, out start, out end, out pattern))
            {
                string basis;
                Func<DateTime, long> toUtc = CameraZone(cam, tz, dep, out basis);
                return new FileTimeInfo { From = pattern, Local = start.ToString("yyyy-MM-dd HH:mm:ss.fff", U.Inv), TzBasis = basis, CamUtc = toUtc(start), EndCamUtc = end > start ? toUtc(end) : 0 };
            }
            DateTime utc;
            if (timeFrom != "name" && TimeFromMetadata(file, out utc))
                return new FileTimeInfo { From = "container creation_time", Local = utc.ToString("yyyy-MM-dd HH:mm:ss", U.Inv) + "Z", TzBasis = "UTC, as the container says", CamUtc = new DateTimeOffset(utc).ToUnixTimeMilliseconds() };
            err = "no start time: neither the file name nor the container has one";
            return null;
        }

        // camera-local time -> camera UTC, with the zone from (in order) the import, the camera's ONVIF report, CamWall's
        // camera setting, the deployment, this computer
        Func<DateTime, long> CameraZone(string cam, string tz, long dep, out string basis)
        {
            if (!string.IsNullOrWhiteSpace(tz)) { var f = ZoneFunc(tz.Trim()); if (f != null) { basis = "time zone " + tz.Trim() + " (set for the import)"; return f; } }
            var off = Db.Row("SELECT tz FROM clock_offsets WHERE camera_id=@p0 AND tz IS NOT NULL AND tz<>'' ORDER BY measured_utc DESC LIMIT 1", cam);
            if (off != null) { var f = ZoneFunc(U.S(off, "tz")); if (f != null) { basis = "time zone " + U.S(off, "tz") + " (the camera's own, over ONVIF)"; return f; } }
            string ctz = U.S(Camera(cam), "tz");
            if (!string.IsNullOrEmpty(ctz)) { var f = ZoneFunc(ctz); if (f != null) { basis = "time zone " + ctz + " (CamWall's camera setting)"; return f; } }
            var d = dep > 0 ? Db.Row("SELECT tz FROM deployments WHERE id=@p0", dep) : null;
            if (!string.IsNullOrEmpty(U.S(d, "tz"))) { var f = ZoneFunc(U.S(d, "tz")); if (f != null) { basis = "time zone " + U.S(d, "tz") + " (the deployment's)"; return f; } }
            basis = "time zone " + TimeZoneInfo.Local.Id + " (this computer's; no camera zone known)";
            return t => new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Unspecified), TimeZoneInfo.Local.GetUtcOffset(DateTime.SpecifyKind(t, DateTimeKind.Unspecified))).ToUnixTimeMilliseconds();
        }

        // "UTC", "+02:00", "UTC-7", an IANA or Windows zone, or a POSIX TZ string ("PST8PDT,M3.2.0,M11.1.0", "CST-8")
        public static Func<DateTime, long> ZoneFunc(string tz)
        {
            if (string.IsNullOrWhiteSpace(tz)) return null;
            var m = Regex.Match(tz, @"^(?:UTC|GMT)?\s*([+-])(\d{1,2})(?::?(\d{2}))?$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var off = new TimeSpan(int.Parse(m.Groups[2].Value), m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0, 0);
                if (m.Groups[1].Value == "-") off = -off;
                return t => new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Unspecified), off).ToUnixTimeMilliseconds();
            }
            if (tz.Equals("UTC", StringComparison.OrdinalIgnoreCase) || tz.Equals("GMT", StringComparison.OrdinalIgnoreCase) || tz == "Z")
                return t => new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Unspecified), TimeSpan.Zero).ToUnixTimeMilliseconds();
            TimeZoneInfo z = null;
            try { z = TimeZoneInfo.FindSystemTimeZoneById(tz); } catch { }
            if (z == null) try { string w; if (TimeZoneInfo.TryConvertIanaIdToWindowsId(tz, out w)) z = TimeZoneInfo.FindSystemTimeZoneById(w); } catch { }
            if (z != null) { var zz = z; return t => new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Unspecified), zz.GetUtcOffset(DateTime.SpecifyKind(t, DateTimeKind.Unspecified))).ToUnixTimeMilliseconds(); }
            var p = PosixTz.Parse(tz);
            if (p != null) return t => new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Unspecified), p.OffsetAtLocal(t)).ToUnixTimeMilliseconds();
            return null;
        }

        // ---------------------------------------------------------------- the clock-offset log -> NVR time
        class OffInterval { public long Id; public List<long[]> S = new List<long[]>(); public long CovStart, CovEnd; public bool StepAtEnd; public long NextFirstOff; }   // S: {camMs, offsetMs, nvrMs}

        List<OffInterval> OffsetIntervals(string cam)
        {
            var list = new List<OffInterval>();
            foreach (var r in Db.Query("SELECT measured_utc, offset_ms, COALESCE(interval_id,1) iv FROM clock_offsets WHERE camera_id=@p0 ORDER BY measured_utc", cam))
            {
                long n = U.L(r, "measured_utc"), o = U.L(r, "offset_ms"), iv = U.L(r, "iv");
                if (list.Count == 0 || list[list.Count - 1].Id != iv) list.Add(new OffInterval { Id = iv });
                list[list.Count - 1].S.Add(new[] { n + o, o, n });
            }
            long grace = (long)(U.D(Cfg, "importGraceMinutes", 15) * 60000);
            for (int i = 0; i < list.Count; i++)
            {
                var k = list[i];
                long cFirst = k.S.Min(x => x[0]), cLast = k.S.Max(x => x[0]);
                k.CovStart = cFirst - grace; k.CovEnd = cLast + grace;
                // a new interval starts at a step (a sync or a reset): the keeper reads the clock right after setting
                // it, so the interval covers camera times from its first reading on, not before
                if (i > 0) k.CovStart = Math.Max(k.CovStart, k.S[0][0]);
                if (i + 1 < list.Count)
                {
                    long stepCam = list[i + 1].S[0][2] + k.S[k.S.Count - 1][1];   // the next interval's first reading, on this interval's clock
                    if (stepCam < k.CovEnd) { k.CovEnd = stepCam; k.StepAtEnd = true; k.NextFirstOff = list[i + 1].S[0][1]; }
                }
            }
            return list;
        }

        static long Interp(OffInterval k, long c)
        {
            var s = k.S.OrderBy(x => x[0]).ToList();
            if (c <= s[0][0]) return s[0][1];
            if (c >= s[s.Count - 1][0]) return s[s.Count - 1][1];
            for (int i = 1; i < s.Count; i++)
                if (c <= s[i][0])
                {
                    double f = (c - s[i - 1][0]) / (double)Math.Max(1, s[i][0] - s[i - 1][0]);
                    return (long)Math.Round(s[i - 1][1] + f * (s[i][1] - s[i - 1][1]));
                }
            return s[s.Count - 1][1];
        }

        // Pieces of a file starting at camera time camUtc and lasting durMs, each with its NVR start.
        List<Piece> Correct(string cam, long camUtc, long durMs)
        {
            var ivs = OffsetIntervals(cam);
            var res = new List<Piece>();
            long fileOff = 0, c = camUtc;
            OffInterval forced = null;   // after a step in the file, the interval it stepped into
            while (fileOff < durMs && res.Count < 50)
            {
                var hits = ivs.Where(k => c >= k.CovStart && c < k.CovEnd).ToList();
                OffInterval k0 = forced ?? (hits.Count == 0 ? null : hits.OrderBy(k => k.S.Min(x => Math.Abs(x[0] - c))).First());
                if (forced != null) hits = new List<OffInterval> { forced };
                forced = null;
                var p = new Piece { FileOffMs = fileOff, CamStart = c };
                long len = durMs - fileOff;
                if (k0 != null)
                {
                    p.OffsetMs = Interp(k0, c); p.Interval = k0.Id;
                    if (hits.Count > 1) p.Note = "the camera's clock was set back here, so this time fits two offset intervals; the nearest readings were used";
                    len = Math.Min(len, Math.Max(1, k0.CovEnd - c));
                }
                else
                {
                    p.Unverified = true;
                    var next = ivs.Where(k => k.CovStart > c).OrderBy(k => k.CovStart).FirstOrDefault();
                    if (next != null) len = Math.Min(len, next.CovStart - c);
                    // the nearest offset known, as the best guess
                    var near = ivs.SelectMany(k => k.S).OrderBy(x => Math.Abs(x[0] - c)).FirstOrDefault();
                    p.OffsetMs = near != null ? near[1] : 0;
                    p.Note = ivs.Count == 0 ? "time unverified: no clock-offset readings for this camera" : "time unverified: no clock-offset reading within " + U.D(Cfg, "importGraceMinutes", 15) + " min of this footage";
                }
                p.NvrStart = c - p.OffsetMs; p.LenMs = len;
                // a piece under a second joins the one before
                if (res.Count > 0 && len < 1000 && fileOff + len >= durMs) { res[res.Count - 1].LenMs += len; break; }
                res.Add(p);
                fileOff += len;
                // after a step change the camera's clock jumped: carry on in the next interval's clock
                if (k0 != null && k0.StepAtEnd && c + len >= k0.CovEnd) { long nvrAtStep = k0.CovEnd - p.OffsetMs; c = nvrAtStep + k0.NextFirstOff; forced = ivs[ivs.IndexOf(k0) + 1]; p.Note = (p.Note == null ? "" : p.Note + "; ") + "split at a step change in the camera's clock"; }
                else c += len;
            }
            return res;
        }
    }

    // POSIX TZ strings as ONVIF cameras report them: "CST6CDT,M3.2.0,M11.1.0", "EST5EDT", "CET-1CEST,M3.5.0,M10.5.0/3",
    // "<+08>-8". Only the M (month.week.day) rule form; without rules, the US rules are assumed for a DST name.
    public class PosixTz
    {
        public TimeSpan Std, Dst;   // UTC offsets (local = UTC + offset)
        public bool HasDst;
        int[] r1 = { 3, 2, 0 }, r2 = { 11, 1, 0 };
        TimeSpan t1 = TimeSpan.FromHours(2), t2 = TimeSpan.FromHours(2);

        public static PosixTz Parse(string s)
        {
            var m = Regex.Match(s ?? "", @"^\s*(<[^>]+>|[A-Za-z]{3,})([+-]?\d{1,2}(?::\d{2})?)(?:(<[^>]+>|[A-Za-z]{3,})([+-]?\d{1,2}(?::\d{2})?)?)?(?:,(M[\d.]+(?:/[\d:]+)?),(M[\d.]+(?:/[\d:]+)?))?\s*$");
            if (!m.Success) return null;
            var p = new PosixTz { Std = -Hours(m.Groups[2].Value) };
            if (m.Groups[3].Success && m.Groups[3].Value.Length > 0)
            {
                p.HasDst = true;
                p.Dst = m.Groups[4].Success && m.Groups[4].Value.Length > 0 ? -Hours(m.Groups[4].Value) : p.Std + TimeSpan.FromHours(1);
                if (m.Groups[5].Success && m.Groups[5].Value.Length > 0) { p.Rule(m.Groups[5].Value, out p.r1, out p.t1); p.Rule(m.Groups[6].Value, out p.r2, out p.t2); }
            }
            return p;
        }

        static TimeSpan Hours(string v)
        {
            bool neg = v.StartsWith("-"); v = v.TrimStart('+', '-');
            var a = v.Split(':');
            var t = new TimeSpan(int.Parse(a[0], CultureInfo.InvariantCulture), a.Length > 1 ? int.Parse(a[1], CultureInfo.InvariantCulture) : 0, 0);
            return neg ? -t : t;
        }

        void Rule(string r, out int[] mwd, out TimeSpan at)
        {
            var parts = r.Substring(1).Split('/');
            var x = parts[0].Split('.');
            mwd = new[] { int.Parse(x[0]), int.Parse(x[1]), int.Parse(x[2]) };
            at = parts.Length > 1 ? Hours(parts[1]) : TimeSpan.FromHours(2);
        }

        static DateTime Nth(int year, int[] mwd, TimeSpan at)
        {
            var first = new DateTime(year, mwd[0], 1);
            int delta = ((mwd[2] - (int)first.DayOfWeek) + 7) % 7;
            var d = first.AddDays(delta + 7 * (mwd[1] - 1));
            if (mwd[1] == 5) while (d.Month != mwd[0]) d = d.AddDays(-7);
            return d + at;
        }

        public TimeSpan OffsetAtLocal(DateTime local)
        {
            if (!HasDst) return Std;
            DateTime a = Nth(local.Year, r1, t1), b = Nth(local.Year, r2, t2);   // DST starts at a (standard time), ends at b (daylight time)
            bool dst = a < b ? local >= a && local < b : local >= a || local < b;
            return dst ? Dst : Std;
        }
    }
}
