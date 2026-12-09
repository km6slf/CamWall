// CamWall AI - from rule hits to events, and their delivery.
//
// EventBuilder (one per camera) turns rule hits into events: a hit opens an event, further hits for the same alert
// and zone extend it, and it closes 30 s after the last hit. A new event for the same alert and zone is held back
// for the cool-down (2 minutes after the previous one's last hit); hits inside it extend the previous event instead.
//
// EventHub delivers them:
//   CamWall  POST /api/svc/events {events:[{camera, label, severity:"Low"|"Medium"|"High", utc, id, icon, text, logOnly}]}
//            logOnly: a minor alert for CamWall's Alerts list, not for tile badges or the banner
//            as soon as an event opens (wall badges; High also shows a banner). Low "logged only" alerts
//            are not sent. Undelivered badges older than 2 minutes are dropped: they are only useful live.
//   NVR      POST /api/svc/events, the same shape plus {alert, score, trackIds, eventId, endUtc, zone, profile, source,
//            deploymentId, reviewState, origin:"ai"} for every new or changed
//            event (an event is re-sent when it grows or closes; the NVR upserts by id). Events wait in ai.db while
//            the NVR is unreachable and are delivered when it returns (kept up to 24 hours without an NVR, 7 days
//            while one is paired but away).
// AI descriptions (Narrator.cs): OnPublished hands each event to the describer; when a description arrives it is stored
// in the event's ai_json, CamWall gets the event again with the same id and the description as its text (CamWall
// replaces an event it already has by id), and the NVR gets it again with {ai:{description, model, ...}}.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace CamWall.Ai
{
    public class AiEvent
    {
        public string Id, CameraId, Alert, Label, Severity, Icon, Zone, Profile, Source;
        public long StartUtc, EndUtc, LastHitUtc, LastSavedUtc;
        public double Score;
        public bool LogOnly, Closed;
        public string AiText;   // the language model's description, once there is one (Narrator.cs)
        public string AiCheck, AiCheckQuestion;   // High alerts: the double check's answer (yes|no|unclear) and question (NarratorMedia.cs)
        public HashSet<string> TrackIds = new HashSet<string>();
    }

    public class EventBuilder
    {
        public int CooldownMs = 120000, CloseAfterMs = 30000;
        readonly string cameraId;
        readonly Dictionary<string, AiEvent> open = new Dictionary<string, AiEvent>();
        readonly Dictionary<string, AiEvent> lastByKey = new Dictionary<string, AiEvent>();

        public EventBuilder(string cameraId) { this.cameraId = cameraId; }

        public bool HighOpen { get { foreach (var e in open.Values) if (e.Severity == "high") return true; return false; } }
        public bool AnyOpen { get { return open.Count > 0; } }
        // Medium or High open: what holds back a source switch (Low, logged-only alerts don't)
        public bool ImportantOpen { get { foreach (var e in open.Values) if (e.Severity != "low") return true; return false; } }

        // Returns events to store: (event, isNew). isNew events also go to CamWall.
        public List<(AiEvent, bool)> Process(List<AlertHit> hits, long now, string profile, string source, Func<int, string> trackKey)
        {
            var res = new List<(AiEvent, bool)>();
            foreach (var h in hits)
            {
                string key = h.Alert + "|" + h.Zone;
                AiEvent e;
                if (!open.TryGetValue(key, out e) && lastByKey.TryGetValue(key, out e) && now - e.LastHitUtc < CooldownMs)
                { e.Closed = false; open[key] = e; }   // inside the cool-down: grow the previous event
                else if (e == null || !open.ContainsKey(key))
                {
                    e = new AiEvent {
                        Id = "ai-" + cameraId + "-" + now.ToString(CultureInfo.InvariantCulture) + "-" + Crypto.NewToken(3),
                        CameraId = cameraId, Alert = h.Alert, Label = h.Label, Severity = h.Severity, Icon = h.Icon, Zone = h.Zone,
                        Profile = profile, Source = source, StartUtc = now, EndUtc = now, LastHitUtc = now, Score = h.Score, LogOnly = h.LogOnly };
                    foreach (var id in h.TrackIds) e.TrackIds.Add(trackKey(id));
                    open[key] = e; lastByKey[key] = e;
                    res.Add((e, true));
                    continue;
                }
                e.EndUtc = now; e.LastHitUtc = now;
                e.Score = Math.Max(e.Score, h.Score);
                foreach (var id in h.TrackIds) if (e.TrackIds.Count < 50) e.TrackIds.Add(trackKey(id));
                if (now - e.LastSavedUtc > 10000) res.Add((e, false));   // throttle updates
            }
            foreach (var kv in new List<KeyValuePair<string, AiEvent>>(open))
                if (now - kv.Value.LastHitUtc > CloseAfterMs)
                {
                    kv.Value.Closed = true;
                    open.Remove(kv.Key);
                    res.Add((kv.Value, false));
                }
            foreach (var kv in new List<KeyValuePair<string, AiEvent>>(lastByKey))
                if (!open.ContainsKey(kv.Key) && now - kv.Value.LastHitUtc > CooldownMs * 2) lastByKey.Remove(kv.Key);
            return res;
        }
    }

    public class EventHub
    {
        readonly AiDb db;
        readonly AddonServer S;
        readonly Queue<(AiEvent e, long queued)> toCamWall = new Queue<(AiEvent, long)>();
        readonly List<Dictionary<string, object>> recent = new List<Dictionary<string, object>>();
        volatile bool running = true;
        public long NvrLastOkUtc, CamWallLastOkUtc, NvrSent, CamWallSent;
        public string NvrError = "", CamWallError = "";
        public Func<bool> NvrReachable = () => false;
        public Action<string> Log = delegate { };
        public Action<AiEvent, bool> OnPublished = delegate { };   // the AI describer (Narrator.cs); must not block

        public EventHub(AiDb db, AddonServer s)
        {
            this.db = db; S = s;
            new Thread(CamWallLoop) { IsBackground = true, Name = "events-camwall" }.Start();
            new Thread(NvrLoop) { IsBackground = true, Name = "events-nvr" }.Start();
        }

        public void Stop() { running = false; }

        public void Publish(AiEvent e, bool isNew)
        {
            e.LastSavedUtc = Crypto.NowMs();
            db.UpsertEvent(e);
            if (isNew)
            {
                Log("event " + e.Severity + " " + e.Label + (string.IsNullOrEmpty(e.Zone) ? "" : " [" + e.Zone + "]") + " on " + e.CameraId + " (source " + e.Source + ")");
                lock (toCamWall) toCamWall.Enqueue((e, Crypto.NowMs()));   // log-only ones too: CamWall lists them in Alerts, without a badge
            }
            try { OnPublished(e, isNew); } catch (Exception x) { Log("describer: " + x.Message); }
        }

        // Send an event to CamWall again (same id: CamWall replaces its copy), e.g. with an AI description as its text.
        public void Resend(AiEvent e) { lock (toCamWall) toCamWall.Enqueue((e, Crypto.NowMs())); }

        // The text CamWall and the NVR show: the AI description when there is one, else the rule's sentence.
        public static string TextOf(string aiText, string alert, string label, string zone, string source, string check = null, string checkQuestion = null)
        {
            string t = string.IsNullOrEmpty(aiText) ? Describe(alert, label, zone, source) : aiText + " (AI description; behaviour alert for a person to review.)";
            // the High-alert double check, beside the alert; it never changes or suppresses it
            if (!string.IsNullOrEmpty(check)) t += " AI double check" + (string.IsNullOrEmpty(checkQuestion) ? "" : " (" + checkQuestion.TrimEnd('?') + "?)") + ": " + check + ".";
            return t;
        }

        public static string SeverityName(string s) { return s == "high" ? "High" : s == "medium" ? "Medium" : "Low"; }

        // A sentence for CamWall's banner and the NVR's event list.
        public static string Describe(string alert, string label, string zone, string source)
        {
            string d = null;
            foreach (var l in ProfileCatalog.Alerts.Values) foreach (var a in l) if (a.Key == alert) d = a.Description;
            return (label ?? alert) + (string.IsNullOrEmpty(zone) ? "" : " in " + zone) + (d != null ? ". " + d + "." : ".") +
                   " Behaviour alert for a person to review; analysed from the " + (source == "nvr" ? "NVR relay" : source == "camwall" ? "CamWall relay" : source == "camera" ? "camera" : source) + ".";
        }

        // CamWall: POST /api/svc/events {events:[{camera, label, severity, utc, id, icon, text}]}
        public static Dictionary<string, object> ForCamWall(AiEvent e)
        {
            return new Dictionary<string, object> {
                { "camera", e.CameraId }, { "label", e.Label }, { "severity", SeverityName(e.Severity) }, { "utc", e.StartUtc }, { "id", e.Id },
                { "icon", e.Icon }, { "text", TextOf(e.AiText, e.Alert, e.Label, e.Zone, e.Source, e.AiCheck, e.AiCheckQuestion) }, { "logOnly", e.LogOnly } };
        }

        // NVR: the same shape, plus the spec's event fields (optional keys for the NVR).
        public static Dictionary<string, object> ForNvr(Dictionary<string, object> r)
        {
            Func<string, object> g = k => r.TryGetValue(k, out var v) ? v : null;
            var tl = new List<object>(); var ts = g("track_ids") as string;
            if (!string.IsNullOrEmpty(ts)) foreach (var t in ts.Split(',')) tl.Add(t);
            string alert = g("alert") as string, label = g("label") as string, zone = g("zone") as string, source = g("source") as string;
            Dictionary<string, object> ai = null;
            try { if (g("ai_json") is string aj && aj.Length > 0) ai = new JsonCompat().Deserialize<Dictionary<string, object>>(aj); } catch { }
            object ck = null; if (ai != null) ai.TryGetValue("check", out ck);
            var check = ck as Dictionary<string, object>;
            var d = new Dictionary<string, object> {
                { "camera", g("camera_id") }, { "label", label }, { "severity", SeverityName(g("severity") as string) }, { "utc", g("start_utc") },
                { "id", g("id") }, { "icon", g("icon") }, { "text", TextOf(AddonServer.Str(ai, "description"), alert, label, zone, source, AddonServer.Str(check, "answer"), Narrator.CheckQuestion(alert)) },
                { "alert", alert }, { "score", g("score") }, { "trackIds", tl }, { "eventId", g("id") }, { "endUtc", g("end_utc") },
                { "zone", zone }, { "profile", g("profile") }, { "source", source }, { "deploymentId", g("deployment_id") }, { "reviewState", g("review_state") },
                { "origin", "ai" } };
            if (ai != null) d["ai"] = ai;   // the NVR keeps it in its events.ai_json
            return d;
        }

        void CamWallLoop()
        {
            while (running)
            {
                Thread.Sleep(500);
                var batch = new List<object>(); var items = new List<(AiEvent, long)>();
                long now = Crypto.NowMs();
                lock (toCamWall)
                    while (toCamWall.Count > 0 && batch.Count < 50)
                    {
                        var it = toCamWall.Dequeue();
                        if (now - it.queued > 120000) continue;   // stale badge
                        batch.Add(ForCamWall(it.e)); items.Add(it);
                    }
                if (batch.Count == 0 || S.Peers.CamWall() == null) continue;
                var r = S.CamWall.PostEvents(batch);
                if (r.Ok) { CamWallLastOkUtc = Crypto.NowMs(); CamWallSent += batch.Count; CamWallError = ""; }
                else
                {
                    CamWallError = r.Error ?? ("HTTP " + r.Status);
                    lock (toCamWall) foreach (var it in items) toCamWall.Enqueue(it);   // retried until stale
                    Thread.Sleep(3000);
                }
            }
        }

        void NvrLoop()
        {
            long lastPrune = 0;
            while (running)
            {
                Thread.Sleep(2000);
                try
                {
                    var nvr = S.Peers.OfKind("nvr");
                    long now = Crypto.NowMs();
                    if (now - lastPrune > 10 * 60000) { db.Prune(nvr != null); lastPrune = now; }
                    if (nvr == null) continue;
                    var rows = db.UnsentToNvr(100);
                    if (rows.Count == 0) continue;
                    var list = new List<object>(); var ids = new List<string>();
                    foreach (var r in rows) { list.Add(ForNvr(r)); ids.Add((string)r["id"]); }
                    var res = Svc.Call(nvr, S.Peers.MyId, "POST", "/api/svc/events", new Dictionary<string, object> { { "events", list } }, 15000);
                    if (res.Ok) { db.MarkNvrSent(ids, now); NvrLastOkUtc = now; NvrSent += ids.Count; NvrError = ""; }
                    else { NvrError = res.Error ?? ("HTTP " + res.Status); Thread.Sleep(8000); }
                }
                catch (Exception e) { NvrError = e.Message; }
            }
        }
    }
}
