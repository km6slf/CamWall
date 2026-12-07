// CamWall NVR - signed calls between the NVR and CamWall AI beyond events and periodic summaries (Api.cs). Times are
// UTC ms on the SENDER's clock; the receiver converts with the measured Peer.ClockOffsetMs.
//
//   NVR -> AI  POST /api/svc/shift-summary {deployment, name, fromUtc, toUtc, tz}
//              at close-out (and from the deployment page's "Ask again"), in the background, allowed 5 minutes.
//              Reply {ok, text, eventIds:[...], hourly:[{fromUtc, toUtc, text}]} (times on the AI's clock). Stored as
//              summaries rows, level 'shift' (one per deployment) and 'hour', shown on the deployment page and put in
//              the ICS 214 (which is written again). 404 (an AI without shift summaries) and timeouts are noted, not retried.
//   AI -> NVR  GET /api/svc/deployment-policy?camera=<id>&utc=<ms>
//              -> {ok, deployment: {id, name, state, isGovernment, faceMode, faceBasis, faceRef, reidAllowed, jurisdiction,
//                 faceAck: {by, utc, jurisdiction} | null, startUtc, endUtc} | null}: the deployment running for that camera at that time, else the closed one whose span
//                 covers it (newest first). utc defaults to now. startUtc/endUtc are on the caller's clock; endUtc is
//                 null while it runs. reidAllowed: "Find this person everywhere" (default on; off for a government agency).
//                 jurisdiction: the face-recognition rules, "wa" (Washington, RCW 43.386: modes and basis as built), "ca"
//                 (California and other jurisdictions) or "other"; faceAck: who acknowledged the local-law warning when
//                 face search was turned on (null while it is off or not acknowledged).
//   NVR -> AI  POST /api/svc/retention {deletions:[{camera, fromUtc, toUtc, reason} | {camera, beforeUtc, reason}]}
//              whenever the NVR deletes footage (retention, storage limits, a deployment's deletion, main stream not
//              kept), for the times where no footage of that camera is left in any stream. beforeUtc: nothing older
//              than that is left. Queued in svc_outbox (500 ranges per call) and retried with back-off until the AI
//              takes it, for up to 7 days.
//   AI -> NVR  POST /api/svc/audit {user, action, detail} or {entries:[...]} (Api.cs)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace CamWall.Nvr
{
    public partial class NvrServer
    {
        // ---------------------------------------------------------------- shift summary
        readonly HashSet<long> summaryRunning = new HashSet<long>();

        void SetSummaryState(long id, string st) { Db.Exec("UPDATE deployments SET summary_state=@p1 WHERE id=@p0", id, st); }

        // null, or why it can't start
        string StartShiftSummary(long id, string by)
        {
            var ai = S.Peers.OfKind("ai");
            if (ai == null) { SetSummaryState(id, "no CamWall AI paired"); return "No CamWall AI is paired, so there is no shift summary."; }
            lock (summaryRunning) if (!summaryRunning.Add(id)) return null;
            SetSummaryState(id, "asked CamWall AI at " + U.Iso(Crypto.NowMs()));
            new Thread(() =>
            {
                try { ShiftSummary(ai, id, by); }
                catch (Exception e) { SetSummaryState(id, "failed: " + e.Message); Log("shift summary " + id + ": " + e); }
                finally { lock (summaryRunning) summaryRunning.Remove(id); }
            }) { IsBackground = true, Name = "shift-summary " + id }.Start();
            return null;
        }

        void ShiftSummary(Peer ai, long id, string by)
        {
            var d = Db.Row("SELECT * FROM deployments WHERE id=@p0", id);
            long from = U.L(d, "started_utc", U.L(d, "start_utc")), to = U.L(d, "closed_utc", U.L(d, "end_utc", Crypto.NowMs()));
            var body = new Dictionary<string, object> {
                { "deployment", id.ToString(CultureInfo.InvariantCulture) }, { "name", U.S(d, "name") }, { "fromUtc", from }, { "toUtc", to }, { "tz", U.S(d, "tz") ?? U.Zone(null).Id } };
            Log("shift summary " + id + ": asking CamWall AI '" + ai.Name + "'");
            var r = Svc.Call(ai, S.Peers.MyId, "POST", "/api/svc/shift-summary", body, (int)Math.Max(10000, U.L(Cfg, "shiftSummaryTimeoutMs", 300000)));
            var j = Svc.JsonOf(r);
            if (r.Status == 404) { SetSummaryState(id, "CamWall AI makes no shift summaries (HTTP 404)"); Log("shift summary " + id + ": the AI has no shift summaries (404)"); return; }
            if (!r.Ok || j == null || !U.B(j, "ok"))
            {
                string why = r.Error ?? (j != null ? U.S(j, "error") : null) ?? "HTTP " + r.Status;
                SetSummaryState(id, "no summary: " + why);
                Log("shift summary " + id + ": " + why);
                return;
            }
            long off = ai.ClockOffsetMs;   // their clock minus ours
            int hours = 0;
            Db.Tx(() =>
            {
                foreach (var o in U.A(j, "hourly"))
                {
                    var h = o as Dictionary<string, object>;
                    string text = U.S(h, "text");
                    long a = U.L(h, "fromUtc"), b = U.L(h, "toUtc");
                    if (string.IsNullOrWhiteSpace(text) || a <= 0 || b < a) continue;
                    a -= off; b -= off;
                    Db.Exec("DELETE FROM summaries WHERE deployment_id=@p0 AND level='hour' AND start_utc=@p1 AND end_utc=@p2", id, a, b);
                    Db.Exec("INSERT INTO summaries(deployment_id,level,start_utc,end_utc,text,event_ids) VALUES(@p0,'hour',@p1,@p2,@p3,@p4)", id, a, b, Clip(text, 4000),
                            U.Json.Serialize(new Dictionary<string, object> { { "source", "shift-summary" } }));
                    hours++;
                }
                string shift = U.S(j, "text");
                if (!string.IsNullOrWhiteSpace(shift))
                {
                    var ids = U.A(j, "eventIds").Select(x => Convert.ToString(x, CultureInfo.InvariantCulture)).ToList();
                    var nvrIds = new List<object>();
                    foreach (var x in ids) { var e = Db.Row("SELECT id FROM events WHERE ext_id=@p0 AND source<>'nvr'", x); if (e != null) nvrIds.Add(e["id"]); }
                    Db.Exec("DELETE FROM summaries WHERE deployment_id=@p0 AND level='shift'", id);
                    Db.Exec("INSERT INTO summaries(deployment_id,level,start_utc,end_utc,text,event_ids) VALUES(@p0,'shift',@p1,@p2,@p3,@p4)", id, from, to, Clip(shift, 20000),
                            U.Json.Serialize(new Dictionary<string, object> { { "source", "shift-summary" }, { "eventIds", ids }, { "nvrEventIds", nvrIds } }));
                }
            });
            SetSummaryState(id, "done " + U.Iso(Crypto.NowMs()) + " (" + hours + " hourly)");
            Db.Audit("system", "deployment.shift-summary", new Dictionary<string, object> { { "deployment", id }, { "hourly", hours }, { "ai", ai.Id } });
            Log("shift summary " + id + ": stored (" + hours + " hourly)");
            try { RewriteIcs214(id, by); } catch (Exception e) { Log("shift summary " + id + ": ICS 214 not rewritten: " + e.Message); }
        }

        static string Clip(string s, int n) { return s.Length > n ? s.Substring(0, n) : s; }

        // ---------------------------------------------------------------- deployment policy (AI -> NVR)
        void SvcDeploymentPolicy(WebContext ctx, Peer caller)
        {
            string cam = ctx.Request.QueryString["camera"];
            long utc = U.ParseUtc(ctx.Request.QueryString["utc"], 0);
            utc = utc > 0 ? utc - caller.ClockOffsetMs : Crypto.NowMs();
            Dictionary<string, object> pick = null;
            var rows = string.IsNullOrEmpty(cam)
                ? Db.Query("SELECT * FROM deployments WHERE deleted_utc IS NULL AND state IN ('running','closed') ORDER BY CASE state WHEN 'running' THEN 0 ELSE 1 END, id DESC LIMIT 200")
                : Db.Query("SELECT d.* FROM deployments d JOIN deployment_cameras dc ON dc.deployment_id=d.id WHERE dc.camera_id=@p0 AND d.deleted_utc IS NULL AND d.state IN ('running','closed') " +
                           "ORDER BY CASE d.state WHEN 'running' THEN 0 ELSE 1 END, d.id DESC LIMIT 200", cam);
            foreach (var d in rows)
            {
                bool run = U.S(d, "state") == "running";
                long a = U.L(d, "started_utc", U.L(d, "start_utc")), b = run ? long.MaxValue : U.L(d, "closed_utc", U.L(d, "end_utc", long.MaxValue));
                if (utc >= a && utc <= b) { pick = d; break; }
            }
            object dep = null;
            if (pick != null)
            {
                long off = caller.ClockOffsetMs;
                bool run = U.S(pick, "state") == "running";
                long a = U.L(pick, "started_utc", U.L(pick, "start_utc"));
                long b = U.L(pick, "closed_utc", U.L(pick, "end_utc"));
                dep = new Dictionary<string, object> {
                    { "id", Convert.ToString(pick["id"], CultureInfo.InvariantCulture) }, { "name", pick["name"] }, { "state", pick["state"] },
                    { "isGovernment", pick["is_government"] != null && Convert.ToInt64(pick["is_government"]) != 0 },
                    { "faceMode", U.S(pick, "face_mode", "off") }, { "faceBasis", pick["face_basis"] }, { "faceRef", pick["face_ref"] }, { "reidAllowed", ReidAllowed(pick) }, { "jurisdiction", JurisdictionOf(pick) }, { "faceAck", FaceAckOf(pick) },
                    { "startUtc", a > 0 ? (object)(a + off) : null }, { "endUtc", run || b <= 0 ? null : (object)(b + off) } };
            }
            S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "deployment", dep } });
        }

        // ---------------------------------------------------------------- retention deletions -> CamWall AI
        readonly List<object[]> deletedRanges = new List<object[]>();   // {camera, startUtc, endUtc}, since the last flush

        void RecordDeletion(string cam, long a, long b) { lock (deletedRanges) deletedRanges.Add(new object[] { cam, a, b }); }

        // Turns what was deleted since the last call into ranges with no footage of that camera left (in any stream), and
        // queues them for CamWall AI.
        void FlushDeletions(string reason)
        {
            List<object[]> list;
            lock (deletedRanges) { list = new List<object[]>(deletedRanges); deletedRanges.Clear(); }
            if (list.Count == 0 || S.Peers.OfKind("ai") == null) return;
            var items = new List<object>();
            foreach (var g in list.GroupBy(x => (string)x[0], StringComparer.OrdinalIgnoreCase))
            {
                var runs = new List<long[]>();
                foreach (var x in g.OrderBy(x => (long)x[1]))
                {
                    long a = (long)x[1], b = (long)x[2];
                    if (runs.Count > 0 && a - runs[runs.Count - 1][1] <= 2000) runs[runs.Count - 1][1] = Math.Max(runs[runs.Count - 1][1], b);
                    else runs.Add(new[] { a, b });
                }
                long first = Db.Long("SELECT COALESCE(MIN(start_utc),0) FROM segments WHERE camera_id=@p0", g.Key);
                foreach (var run in runs)
                {
                    // nothing older is left: one "before" item covers it
                    if (first == 0 || first >= run[1]) { items.Add(new Dictionary<string, object> { { "camera", g.Key }, { "beforeUtc", run[1] }, { "reason", reason } }); continue; }
                    long at = run[0];
                    foreach (var k in Db.Query("SELECT start_utc, end_utc FROM segments WHERE camera_id=@p0 AND end_utc>@p1 AND start_utc<@p2 ORDER BY start_utc", g.Key, run[0], run[1]))
                    {
                        long ka = U.L(k, "start_utc"), kb = U.L(k, "end_utc");
                        if (ka - at >= 1000) items.Add(new Dictionary<string, object> { { "camera", g.Key }, { "fromUtc", at }, { "toUtc", ka }, { "reason", reason } });
                        at = Math.Max(at, kb);
                    }
                    if (run[1] - at >= 1000) items.Add(new Dictionary<string, object> { { "camera", g.Key }, { "fromUtc", at }, { "toUtc", run[1] }, { "reason", reason } });
                }
            }
            for (int i = 0; i < items.Count; i += 500)
                Db.Exec("INSERT INTO svc_outbox(kind,path,body,created_utc,attempts,next_utc) VALUES('retention','/api/svc/retention',@p0,@p1,0,@p1)",
                        U.Json.Serialize(new Dictionary<string, object> { { "deletions", items.Skip(i).Take(500).ToList() } }), Crypto.NowMs());
            if (items.Count > 0) { Log("retention: " + items.Count + " deleted range(s) queued for CamWall AI"); outboxWake.Set(); }
        }

        readonly AutoResetEvent outboxWake = new AutoResetEvent(false);
        public string OutboxStatus = "";

        void StartOutbox() { new Thread(OutboxLoop) { IsBackground = true, Name = "ai-outbox" }.Start(); }

        void OutboxLoop()
        {
            while (running)
            {
                try { OutboxPass(); } catch (Exception e) { Log("outbox: " + e.Message); }
                outboxWake.WaitOne(30000);
            }
        }

        public void OutboxPass()
        {
            long now = Crypto.NowMs();
            var rows = Db.Query("SELECT * FROM svc_outbox WHERE next_utc<=@p0 ORDER BY id LIMIT 20", now);
            long waiting = Db.Long("SELECT COUNT(*) FROM svc_outbox");
            OutboxStatus = waiting == 0 ? "" : waiting + " call(s) to CamWall AI waiting";
            foreach (var r in rows)
            {
                long id = U.L(r, "id");
                if (now - U.L(r, "created_utc") > 7 * Day)
                {
                    Db.Exec("DELETE FROM svc_outbox WHERE id=@p0", id);
                    Log("outbox: gave up on " + U.S(r, "kind") + " call " + id + " after 7 days (" + U.S(r, "last_error") + ")");
                    continue;
                }
                var ai = S.Peers.OfKind("ai");
                if (ai == null) { Db.Exec("UPDATE svc_outbox SET next_utc=@p1, last_error='no CamWall AI paired' WHERE id=@p0", id, now + 600000); continue; }
                var res = Svc.Call(ai, S.Peers.MyId, "POST", U.S(r, "path"), System.Text.Encoding.UTF8.GetBytes(U.S(r, "body") ?? "{}"), 15000);
                if (res.Ok) { Db.Exec("DELETE FROM svc_outbox WHERE id=@p0", id); continue; }
                long att = U.L(r, "attempts") + 1;
                long wait = Math.Min(3600000L, 30000L << (int)Math.Min(att, 7));
                Db.Exec("UPDATE svc_outbox SET attempts=@p1, next_utc=@p2, last_error=@p3 WHERE id=@p0", id, att, now + wait, res.Error ?? "HTTP " + res.Status);
                if (att == 1 || att % 10 == 0) Log("outbox: CamWall AI didn't take " + U.S(r, "kind") + " call " + id + " (" + (res.Error ?? "HTTP " + res.Status) + "); retrying in " + wait / 1000 + " s");
            }
        }
    }
}
