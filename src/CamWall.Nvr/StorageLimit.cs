// CamWall NVR - protecting the drive while deployments run. Every 15 s:
//   1. each running deployment with a storage limit (deployments.storage_gb): warn at 80%; when it's reached, by
//      deployments.when_full:
//        priority  delete the lowest-priority footage first, down to 95%: no alert, then Low, then Medium (oldest first
//                  within each, the main stream before the sub-stream). Footage near a High alert or a note is never
//                  deleted; if only that is left, recording stops.
//        oldest    delete the oldest footage first, whatever it shows.
//        stop      stop recording the kit's cameras (logged as a gap).
//      Raising the limit (or closing out) lets recording resume.
//   2. a last resort for the whole computer: below retention.criticalPercent free (default 3%), delete footage by
//      priority as above anywhere, running deployments included; if that isn't enough, stop all recording until the
//      drive is back above criticalPercent + 2.
// The ordinary retention pass (Retention.cs, every 10 min) never deletes a running deployment's footage; this does,
// so every deletion is logged, audited and reported to CamWall AI the same way.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace CamWall.Nvr
{
    public partial class NvrServer
    {
        readonly HashSet<long> limitStopped = new HashSet<long>();          // deployments whose cameras are stopped by their limit
        readonly Dictionary<long, string> limitStates = new Dictionary<long, string>();
        volatile bool criticalStop;
        public string StorageWarning;
        const long FreshMs = 15000;   // the newest footage (still being indexed and decided) is left alone

        void StartLimits() { new Thread(LimitLoop) { IsBackground = true, Name = "storage-limits" }.Start(); }

        void LimitLoop()
        {
            for (int i = 0; i < 20 && running; i++) Thread.Sleep(1000);
            while (running)
            {
                try { CheckLimits(); } catch (Exception e) { Log("storage limit: " + e.Message); }
                for (int i = 0; i < 15 && running; i++) Thread.Sleep(1000);
            }
        }

        static long TotalBytes(string dir) { try { return new DriveInfo(Path.GetPathRoot(dir)).TotalSize; } catch { return -1; } }

        // bytes of footage this deployment holds: its kit's cameras, from its start to close-out (or now)
        public long DeploymentBytes(long id)
        {
            var d = Db.Row("SELECT start_utc, started_utc, closed_utc FROM deployments WHERE id=@p0", id);
            if (d == null || d["started_utc"] == null) return 0;
            long from = U.L(d, "started_utc"), to = d["closed_utc"] == null ? long.MaxValue : U.L(d, "closed_utc");
            return Db.Long("SELECT COALESCE(SUM(bytes),0) FROM segments WHERE camera_id IN (SELECT camera_id FROM deployment_cameras WHERE deployment_id=@p0) AND end_utc>@p1 AND start_utc<@p2", id, from, to);
        }

        // the largest limit this drive can honour: free space plus what the deployment already holds, less the disk guard's share
        public double MaxDeploymentGb(long id)
        {
            long free = FreeBytes(), total = TotalBytes(RecDir);
            if (free < 0 || total <= 0) return double.MaxValue;
            double guard = U.D(U.O(Cfg, "retention"), "diskGuardPercent", 10) / 100.0;
            return Math.Max(0, (free + (id > 0 ? DeploymentBytes(id) : 0) - total * guard) / 1e9);
        }

        public string LimitState(long id) { lock (limitStates) { string s; return limitStates.TryGetValue(id, out s) ? s : null; } }

        void SetLimitState(long id, string state, string name)
        {
            string old;
            lock (limitStates) { limitStates.TryGetValue(id, out old); limitStates[id] = state; }
            if (old != state && state != null) { Log("storage limit: deployment " + id + " '" + name + "': " + state); Db.Audit("system", "storage.limit", new Dictionary<string, object> { { "deployment", id }, { "state", state } }); }
        }

        // recordings the limits don't allow right now (called from DesiredSpecs)
        List<RecSpec> StorageFilter(List<RecSpec> specs)
        {
            if (criticalStop) return new List<RecSpec>();
            HashSet<string> stopped;
            lock (limitStopped)
            {
                if (limitStopped.Count == 0) return specs;
                stopped = new HashSet<string>(Db.Query("SELECT camera_id FROM deployment_cameras WHERE deployment_id IN (" + string.Join(",", limitStopped) + ")")
                                             .Select(r => U.S(r, "camera_id")), StringComparer.OrdinalIgnoreCase);
            }
            return specs.Where(s => !stopped.Contains(s.CamId)).ToList();
        }

        public static string WhenFullOf(string v) { return v == "stop" || v == "oldest" ? v : "priority"; }   // 'thin' (early builds) = priority
        public static string WhenFullText(string v)
        {
            v = WhenFullOf(v);
            return v == "stop" ? "stop recording" : v == "oldest" ? "delete the oldest footage" : "delete the lowest-priority footage (no alert, then Low, then Medium)";
        }

        // How much a piece of footage matters: the highest alert within 30 s of it (0 none, 1 Low, 2 Medium, 3 High). A
        // note, or an alert an operator escalated, counts as High; a dismissed alert counts as none.
        int Priority(string cam, Dictionary<string, object> s)
        {
            long a = U.L(s, "start_utc") - 30000, b = U.L(s, "end_utc") + 30000;
            if (Db.Long("SELECT COUNT(*) FROM notes WHERE (camera_id=@p0 OR camera_id IS NULL) AND utc<@p2 AND utc>@p1", cam, a, b) > 0) return 3;
            int p = 0;
            foreach (var e in Db.Query("SELECT severity, review_state FROM events WHERE camera_id=@p0 AND start_utc<@p2 AND COALESCE(end_utc,start_utc)>@p1 AND COALESCE(review_state,'New')<>'Dismissed'", cam, a, b))
            {
                string sev = (U.S(e, "severity") ?? "").ToLowerInvariant();
                int v = U.S(e, "review_state") == "Escalated" || sev == "high" ? 3 : sev == "medium" ? 2 : 1;
                if (v > p) p = v;
            }
            return p;
        }

        // Deletes footage from 'segs' until 'over' bytes are gone. byPriority: lowest priority first, never High (3);
        // otherwise oldest first. Either way the main stream goes before the sub-stream of the same moment, and the
        // newest 15 s (still being indexed) is left alone. Returns the bytes deleted.
        long Thin(List<Dictionary<string, object>> segs, long over, bool byPriority, Dictionary<string, long[]> deleted)
        {
            var list = segs.Select(s => new { s, cam = U.S(s, "camera_id"), main = U.S(s, "stream") == "Main" ? 0 : 1, pr = byPriority ? Priority(U.S(s, "camera_id"), s) : 0 })
                           .Where(x => x.pr < 3)
                           .OrderBy(x => x.pr).ThenBy(x => byPriority ? x.main : 0).ThenBy(x => U.L(x.s, "start_utc")).ThenBy(x => x.main).ToList();
            long freed = 0;
            foreach (var x in list)
            {
                if (freed >= over) break;
                DeleteSegment(x.cam, x.s, deleted);
                freed += U.L(x.s, "bytes");
            }
            return freed;
        }

        void CheckLimits()
        {
            var deleted = new Dictionary<string, long[]>();
            bool changed = false;
            var warnings = new List<string>();
            var runningIds = new HashSet<long>();

            // 1. per-deployment limits
            foreach (var d in Db.Query("SELECT id, name, storage_gb, when_full, started_utc FROM deployments WHERE state='running'"))
            {
                long id = U.L(d, "id"); string name = U.S(d, "name");
                runningIds.Add(id);
                double gb = U.D(d, "storage_gb", 0);
                if (gb <= 0) { lock (limitStopped) if (limitStopped.Remove(id)) changed = true; SetLimitState(id, null, name); continue; }
                long limit = (long)(gb * 1e9), used = DeploymentBytes(id);
                bool stopped; lock (limitStopped) stopped = limitStopped.Contains(id);
                string policy = WhenFullOf(U.S(d, "when_full"));
                if (stopped && policy == "priority" && used >= limit * 0.95)
                    // an operator may have dismissed alerts since, which makes their footage deletable
                    used -= Thin(DeploymentSegments(id, U.L(d, "started_utc")), used - (long)(limit * 0.9), true, deleted);
                if (stopped)
                {
                    if (used < limit * 0.95) { lock (limitStopped) limitStopped.Remove(id); changed = true; SetLimitState(id, "below the limit again: recording resumed", name); }
                    else warnings.Add("Deployment '" + name + "' reached its " + gb + " GB storage limit: recording stopped.");
                    continue;
                }
                if (used < limit)
                {
                    if (used >= limit * 0.8) { SetLimitState(id, "over 80% of the " + gb + " GB limit", name); warnings.Add("Deployment '" + name + "' has used " + (used * 100 / limit) + "% of its " + gb + " GB storage limit."); }
                    else SetLimitState(id, null, name);
                    continue;
                }
                if (policy != "stop")
                {
                    used -= Thin(DeploymentSegments(id, U.L(d, "started_utc")), used - (long)(limit * 0.95), policy == "priority", deleted);
                    if (used < limit)
                    {
                        SetLimitState(id, "limit reached: " + WhenFullText(policy).Replace("delete", "deleting"), name);
                        warnings.Add("Deployment '" + name + "' is at its " + gb + " GB storage limit: " + WhenFullText(policy).Replace("delete", "deleting") + ".");
                        continue;
                    }
                }
                // stop (chosen, or thinning found nothing more it may delete)
                lock (limitStopped) limitStopped.Add(id);
                changed = true;
                long now = Crypto.NowMs();
                foreach (var r in Recorders().Where(r => Db.Long("SELECT COUNT(*) FROM deployment_cameras WHERE deployment_id=@p0 AND camera_id=@p1", id, r.Spec.CamId) > 0))
                    OpenGap(r.Spec.CamId, r.Spec.Stream, now, "deployment storage limit reached");
                SetLimitState(id, "limit reached: recording stopped" + (policy == "stop" ? "" : " (what's left is near High alerts or notes, or too new to delete)"), name);
                warnings.Add("Deployment '" + name + "' reached its " + gb + " GB storage limit: recording stopped.");
            }
            lock (limitStopped) if (limitStopped.RemoveWhere(x => !runningIds.Contains(x)) > 0) changed = true;   // closed out

            // 2. the computer's last resort
            var ret = U.O(Cfg, "retention");
            double crit = U.D(ret, "criticalPercent", 3), free = FreePercent();
            if (free >= 0 && free < crit)
            {
                Log("storage: only " + free.ToString("0.0") + "% free (below " + crit + "%): deleting the oldest footage away from events, running deployments included");
                long total = TotalBytes(RecDir), need = (long)(total * (crit + 1) / 100.0) - FreeBytes();
                if (need > 0)
                    Thin(Db.Query("SELECT id, camera_id, path, bytes, start_utc, end_utc, stream FROM segments WHERE end_utc<@p0 ORDER BY start_utc LIMIT 20000", Crypto.NowMs() - FreshMs), need, true, deleted);
                free = FreePercent();
                if (free >= 0 && free < crit && !criticalStop)
                {
                    criticalStop = true; changed = true;
                    long now = Crypto.NowMs();
                    foreach (var r in Recorders()) OpenGap(r.Spec.CamId, r.Spec.Stream, now, "disk nearly full");
                    Log("storage: still below " + crit + "% free: ALL RECORDING STOPPED until space is freed");
                    Db.Audit("system", "storage.critical", new Dictionary<string, object> { { "freePercent", Math.Round(free, 2) } });
                }
            }
            else if (criticalStop && free >= crit + 2) { criticalStop = false; changed = true; Log("storage: " + free.ToString("0.0") + "% free again: recording resumed"); }
            if (criticalStop) warnings.Insert(0, "The recordings drive is nearly full (" + free.ToString("0.0") + "% free): all recording is stopped until space is freed.");

            StorageWarning = warnings.Count == 0 ? null : string.Join(" ", warnings);
            if (deleted.Count > 0) ReportDeletions(deleted, "storage.delete");
            if (changed) Reconcile();
        }

        List<Dictionary<string, object>> DeploymentSegments(long id, long from)
        {
            return Db.Query("SELECT id, camera_id, path, bytes, start_utc, end_utc, stream FROM segments WHERE camera_id IN (SELECT camera_id FROM deployment_cameras WHERE deployment_id=@p0) " +
                            "AND end_utc>@p1 AND end_utc<@p2 ORDER BY start_utc LIMIT 20000", id, from, Crypto.NowMs() - FreshMs);
        }

        // log, audit, and tell CamWall AI (so it can delete the matching tracks and crops)
        void ReportDeletions(Dictionary<string, long[]> deleted, string action)
        {
            var summary = new List<object>();
            foreach (var kv in deleted)
            {
                summary.Add(new Dictionary<string, object> { { "cameraId", kv.Key }, { "count", kv.Value[0] }, { "bytes", kv.Value[1] }, { "fromUtc", kv.Value[2] }, { "toUtc", kv.Value[3] } });
                Log("storage: " + kv.Key + ": deleted " + kv.Value[0] + " segment(s), " + (kv.Value[1] / (1024 * 1024)) + " MB, " + U.Iso(kv.Value[2]) + " .. " + U.Iso(kv.Value[3]));
            }
            Db.Audit("system", action, summary);
            var ai = S.Peers.OfKind("ai");
            if (ai != null) ThreadPool.QueueUserWorkItem(_ => Svc.Call(ai, S.Peers.MyId, "POST", "/api/svc/retention", new Dictionary<string, object> { { "deletions", summary } }, 15000));
        }
    }
}
