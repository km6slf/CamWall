// CamWall NVR - retention. Every 10 minutes:
//   1. deployments closed more than retention_days ago (and not on hold): delete their recordings, keep the report
//   2. per camera outside deployments: keep N days (retention.days, default 30) and at most X GB (retention.maxGb);
//      and all recordings outside running deployments together at most retention.totalGb (default: half of the
//      recordings drive, so a default install on the system disk can't fill it; 0 = no total limit)
//   3. disk guard: below 10% free, delete the oldest footage outside events and running deployments, and warn
// Footage that overlaps an event is kept for retention.eventDays (default 90). Every deletion is logged and audited,
// and CamWall AI is told so it can delete the matching tracks and crops.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace CamWall.Nvr
{
    public partial class NvrServer
    {
        public string DiskWarning;
        const long Day = 24L * 3600 * 1000;

        void StartRetention()
        {
            new Thread(() =>
            {
                for (int i = 0; i < 60 && running; i++) Thread.Sleep(1000);
                while (running)
                {
                    try { RetentionPass(); } catch (Exception e) { Log("retention: " + e.Message); }
                    for (int i = 0; i < 600 && running; i++) Thread.Sleep(1000);
                }
            }) { IsBackground = true, Name = "retention" }.Start();
        }

        class Win { public long From, To; public bool Running; }

        // retention.totalGb: all recordings together, in GB (1e9 bytes). Not set: half of the recordings drive, but
        // no more than fits (the recordings now plus free space, less the disk guard's reserve).
        public bool TotalCapIsDefault { get { var ret = U.O(Cfg, "retention"); return ret == null || !ret.ContainsKey("totalGb") || ret["totalGb"] == null; } }
        public double TotalCapGb() { bool capped; return TotalCapGb(out capped); }
        public double TotalCapGb(out bool cappedToRoom)
        {
            cappedToRoom = false;
            if (!TotalCapIsDefault) return Math.Max(0, U.D(U.O(Cfg, "retention"), "totalGb", 0));
            long total = TotalBytes(RecDir);
            if (total <= 0) return 0;
            double half = Math.Round(total * 0.5 / 1e9), room = RoomGb();
            if (room >= 0 && room < half) { cappedToRoom = true; return Math.Max(1, Math.Floor(room)); }
            return half;
        }

        // what the recordings could grow to before the disk guard starts deleting: recordings now plus free space,
        // less the guard's share of the drive (-1 when unknown)
        public double RoomGb()
        {
            long free = FreeBytes(), total = TotalBytes(RecDir);
            if (free < 0 || total <= 0) return -1;
            double guard = U.D(U.O(Cfg, "retention"), "diskGuardPercent", 10) / 100.0;
            return Math.Max(0, (free + Db.Long("SELECT COALESCE(SUM(bytes),0) FROM segments") - total * guard) / 1e9);
        }

        public Dictionary<string, object> RetentionPass()
        {
            var ret = U.O(Cfg, "retention");
            long now = Crypto.NowMs();
            double eventDays = U.D(ret, "eventDays", 90);
            var deleted = new Dictionary<string, long[]>();   // camera -> {count, bytes, from, to}
            int deps = 0;

            // 1. expired deployments
            foreach (var d in Db.Query("SELECT * FROM deployments WHERE state='closed' AND hold=0 AND deleted_utc IS NULL AND closed_utc IS NOT NULL"))
            {
                long closed = U.L(d, "closed_utc");
                if (closed + U.L(d, "retention_days", 30) * Day > now) continue;
                long id = U.L(d, "id"), from = U.L(d, "started_utc", U.L(d, "start_utc")), to = closed;
                var windows = Windows(now);
                foreach (var cam in Db.Query("SELECT camera_id FROM deployment_cameras WHERE deployment_id=@p0", id).Select(r => U.S(r, "camera_id")))
                {
                    var segs = Db.Query("SELECT id,path,bytes,start_utc,end_utc FROM segments WHERE camera_id=@p0 AND end_utc>@p1 AND start_utc<@p2", cam, from, to);
                    // other live deployments covering the same camera keep their footage
                    List<Win> w; windows.TryGetValue(cam, out w);
                    foreach (var s in segs.Where(s => w == null || !w.Any(x => Overlaps(x, s))))
                        DeleteSegment(cam, s, deleted);
                }
                Db.Exec("UPDATE deployments SET deleted_utc=@p1 WHERE id=@p0", id, now);
                Db.Audit("system", "retention.deployment", new Dictionary<string, object> { { "deployment", id }, { "name", U.S(d, "name") } });
                Log("retention: deployment " + id + " '" + U.S(d, "name") + "' recordings deleted (" + U.L(d, "retention_days") + " days after close-out)");
                deps++;
            }

            // 2. per camera: days and size
            var win2 = Windows(now);
            foreach (var cam in Db.Query("SELECT DISTINCT camera_id FROM segments").Select(r => U.S(r, "camera_id")).ToList())
            {
                var cc = CamCfg(cam);
                double days = U.D(cc, "days", U.D(ret, "days", 30));
                double maxGb = U.D(cc, "maxGb", U.D(ret, "maxGb", 0));
                long cutoff = now - (long)(days * Day);
                foreach (var s in Db.Query("SELECT id,path,bytes,start_utc,end_utc FROM segments WHERE camera_id=@p0 AND end_utc<@p1 ORDER BY start_utc LIMIT 20000", cam, cutoff))
                    if (!Protected(cam, s, win2, now, eventDays, false)) DeleteSegment(cam, s, deleted);
                if (maxGb > 0)
                {
                    long max = (long)(maxGb * 1024 * 1024 * 1024);
                    long total = Db.Long("SELECT COALESCE(SUM(bytes),0) FROM segments WHERE camera_id=@p0", cam);
                    if (total > max)
                        foreach (var s in Db.Query("SELECT id,path,bytes,start_utc,end_utc FROM segments WHERE camera_id=@p0 ORDER BY start_utc LIMIT 20000", cam))
                        {
                            if (total <= max) break;
                            if (Protected(cam, s, win2, now, eventDays, false)) continue;
                            DeleteSegment(cam, s, deleted);
                            total -= U.L(s, "bytes");
                        }
                }
                Db.Exec("DELETE FROM gaps WHERE camera_id=@p0 AND end_utc IS NOT NULL AND end_utc<@p1", cam, cutoff);
            }

            // 2b. total size: the oldest footage first (events and running deployments are kept)
            double capGb = TotalCapGb();
            if (capGb > 0)
            {
                long cap = (long)(capGb * 1e9);
                long total = Db.Long("SELECT COALESCE(SUM(bytes),0) FROM segments");
                if (total > cap)
                {
                    Log("retention: recordings " + (total / 1e9).ToString("0.##") + " GB, over the " + capGb.ToString("0.##") + " GB total limit (retention.totalGb" +
                        (TotalCapIsDefault ? ", default: half of the drive, at most what fits above the disk guard's reserve" : "") + "): deleting the oldest footage");
                    long after = 0;
                    for (int round = 0; round < 50 && total > cap; round++)
                    {
                        var batch = Db.Query("SELECT id,camera_id,path,bytes,start_utc,end_utc FROM segments WHERE start_utc>=@p0 ORDER BY start_utc LIMIT 500", after);
                        if (batch.Count == 0) break;
                        foreach (var s in batch)
                        {
                            after = U.L(s, "start_utc") + 1;
                            if (total <= cap) break;
                            string cam = U.S(s, "camera_id");
                            if (Protected(cam, s, win2, now, eventDays, false)) continue;
                            DeleteSegment(cam, s, deleted);
                            total -= U.L(s, "bytes");
                        }
                    }
                }
            }

            // 3. disk guard
            double guard = U.D(ret, "diskGuardPercent", 10);
            double free = FreePercent();
            if (free >= 0 && free < guard)
            {
                Log("retention: disk " + free.ToString("0.0") + "% free (below " + guard + "%): thinning the oldest footage outside events");
                for (int round = 0; round < 50 && FreePercent() < guard + 1; round++)
                {
                    var batch = Db.Query("SELECT id,camera_id,path,bytes,start_utc,end_utc FROM segments ORDER BY start_utc LIMIT 500");
                    int n = 0;
                    foreach (var s in batch)
                    {
                        string cam = U.S(s, "camera_id");
                        if (Protected(cam, s, win2, now, eventDays, true)) continue;
                        DeleteSegment(cam, s, deleted); n++;
                        if (n % 50 == 0 && FreePercent() >= guard + 1) break;
                    }
                    if (n == 0) break;
                }
                free = FreePercent();
            }
            DiskWarning = free >= 0 && free < guard ? "Disk space is low: " + free.ToString("0.0") + "% free on the recordings drive." : null;

            // log and tell CamWall AI
            var summary = new List<object>();
            foreach (var kv in deleted)
            {
                var d = new Dictionary<string, object> { { "cameraId", kv.Key }, { "count", kv.Value[0] }, { "bytes", kv.Value[1] }, { "fromUtc", kv.Value[2] }, { "toUtc", kv.Value[3] } };
                summary.Add(d);
                Log("retention: " + kv.Key + ": deleted " + kv.Value[0] + " segment(s), " + (kv.Value[1] / (1024 * 1024)) + " MB, " + U.Iso(kv.Value[2]) + " .. " + U.Iso(kv.Value[3]));
            }
            if (summary.Count > 0)
            {
                Db.Audit("system", "retention.delete", summary);
            }
            FlushDeletions(deps > 0 ? "deployment retention" : "retention");   // CamWall AI deletes its tracks and crops for these times (Contracts.cs)
            return new Dictionary<string, object> { { "ok", true }, { "deployments", deps }, { "deleted", summary }, { "freePercent", Math.Round(free, 1) } };
        }

        static bool Overlaps(Win w, Dictionary<string, object> s) { return U.L(s, "end_utc") > w.From && U.L(s, "start_utc") < w.To; }

        // deployment windows still under retention, per camera
        Dictionary<string, List<Win>> Windows(long now)
        {
            var m = new Dictionary<string, List<Win>>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in Db.Query("SELECT d.state, d.hold, d.start_utc, d.started_utc, d.closed_utc, d.end_utc, d.retention_days, dc.camera_id FROM deployments d " +
                                       "JOIN deployment_cameras dc ON dc.deployment_id=d.id WHERE d.deleted_utc IS NULL AND d.state IN ('running','closed')"))
            {
                bool run = U.S(r, "state") == "running";
                long from = U.L(r, "started_utc", U.L(r, "start_utc"));
                long to = run ? long.MaxValue : U.L(r, "closed_utc", U.L(r, "end_utc", now));
                if (!run && U.L(r, "hold") == 0 && to + U.L(r, "retention_days", 30) * Day <= now) continue;
                List<Win> l; string cam = U.S(r, "camera_id");
                if (!m.TryGetValue(cam, out l)) m[cam] = l = new List<Win>();
                l.Add(new Win { From = from, To = to, Running = run });
            }
            return m;
        }

        bool Protected(string cam, Dictionary<string, object> s, Dictionary<string, List<Win>> windows, long now, double eventDays, bool diskGuard)
        {
            long a = U.L(s, "start_utc"), b = U.L(s, "end_utc");
            List<Win> w;
            if (windows.TryGetValue(cam, out w) && w.Any(x => Overlaps(x, s) && (!diskGuard || x.Running))) return true;
            long pad = 30000;
            return Db.Long("SELECT COUNT(*) FROM events WHERE camera_id=@p0 AND start_utc<@p2 AND COALESCE(end_utc,start_utc)>@p1 AND COALESCE(review_state,'New')<>'Dismissed' AND created_utc>@p3",
                           cam, a - pad, b + pad, now - (long)(eventDays * Day)) > 0;
        }

        void DeleteSegment(string cam, Dictionary<string, object> s, Dictionary<string, long[]> acc)
        {
            string full = FullPath(U.S(s, "path"));
            try { if (File.Exists(full)) File.Delete(full); }
            catch (Exception e) { Log("retention: could not delete " + full + ": " + e.Message); return; }
            Db.Exec("DELETE FROM segments WHERE id=@p0", U.L(s, "id"));
            RecordDeletion(cam, U.L(s, "start_utc"), U.L(s, "end_utc"));
            try
            {
                // remove the hour and day folders once empty
                var dir = Path.GetDirectoryName(full);
                for (int i = 0; i < 2 && dir != null && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any(); i++) { Directory.Delete(dir); dir = Path.GetDirectoryName(dir); }
            }
            catch { }
            long[] a;
            if (!acc.TryGetValue(cam, out a)) acc[cam] = a = new long[] { 0, 0, long.MaxValue, 0 };
            a[0]++; a[1] += U.L(s, "bytes"); a[2] = Math.Min(a[2], U.L(s, "start_utc")); a[3] = Math.Max(a[3], U.L(s, "end_utc"));
        }

        public double FreePercent()
        {
            try { var d = new DriveInfo(Path.GetPathRoot(RecDir)); return d.TotalSize > 0 ? d.AvailableFreeSpace * 100.0 / d.TotalSize : -1; }
            catch { return -1; }
        }
        public long FreeBytes() { try { return new DriveInfo(Path.GetPathRoot(RecDir)).AvailableFreeSpace; } catch { return -1; } }
    }
}
