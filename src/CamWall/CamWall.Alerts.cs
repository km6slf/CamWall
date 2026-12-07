// CamWall - the wall's Alerts sidebar (2.2): the recent events the add-ons reported, newest first.
//
// Every event that reaches POST /api/svc/events (CamWall.Addons.cs) is also kept here: the last 24 hours, at most
// 500, in memory only. An event is identified by (the add-on that sent it, its id): when the add-on sends the same id
// again, the new copy replaces the old one (and keeps its place in the browser's list). Events flagged faceMatch
// never get here: SvcEvents drops them first, and face watch alerts (/api/svc/watch-alerts) use their own list.
//
// Browsers get the alerts two ways, each with a sequence cursor (changes on every add or update, never reused across
// restarts because it starts from the clock):
//   - over the live feed they already hold (CamWall.Live.cs): /api/feed?as=<seq> sends "A <length>\n" + JSON
//     { nowMs, seq, alerts:[...] } with every alert changed after <seq>, then again whenever one changes;
//   - GET /api/alerts?since=<seq> answers the same JSON, for scripts and for browsers without the feed.
// Each alert: { id, seq, camera, cameraName, label, severity (Low|Medium|High), utc (ms, CamWall's clock),
//               text, icon, source ("ai"|"nvr"), eventId }
// Any signed-in wall user sees them all (CamWall doesn't restrict cameras per user); alerts on removed cameras are
// left out.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace CamWall
{
    public static partial class Server
    {
        class WallAlert
        {
            public string Id, Key, CamId, CamName, Label, Severity, Text, Icon, Source, EventId;
            public long Utc, Seq;
        }

        const int AlertsMax = 500;
        const long AlertsKeepMs = 24L * 3600 * 1000;
        static readonly object AlertsLock = new object();
        static readonly Dictionary<string, WallAlert> WallAlerts = new Dictionary<string, WallAlert>(StringComparer.Ordinal);
        static long AlertSeq = Crypto.NowMs();   // from the clock: a restarted CamWall never repeats a cursor a browser holds

        // Called by SvcEvents for each (non face-match) event on a known camera. utc: ms on CamWall's clock. False if
        // it is too old to keep.
        static bool AddWallAlert(Peer caller, Camera c, string eventId, string label, string severity, string text, string icon, long utc)
        {
            long now = Crypto.NowMs();
            if (utc < now - AlertsKeepMs) return false;
            string name; lock (c.Lock) name = c.Name;
            lock (AlertsLock)
            {
                long seq = ++AlertSeq;
                string key = eventId != null ? caller.Id + "\n" + eventId : null;
                WallAlert a;
                if (key == null || !WallAlerts.TryGetValue(key, out a))
                {
                    string id = "a" + seq.ToString(CultureInfo.InvariantCulture);
                    a = new WallAlert { Id = id, Key = key ?? "#" + id };
                    WallAlerts[a.Key] = a;
                }
                a.CamId = c.Id; a.CamName = name; a.Label = label; a.Severity = severity; a.Text = text; a.Icon = icon;
                a.Source = caller.Kind; a.EventId = eventId; a.Utc = utc; a.Seq = seq;
                PruneAlerts(now);
            }
            Pulse();   // wake the live feeds
            return true;
        }

        // Older than 24 hours, then the oldest beyond 500. Caller holds AlertsLock.
        static void PruneAlerts(long now)
        {
            var old = new List<string>();
            foreach (var a in WallAlerts.Values) if (a.Utc < now - AlertsKeepMs) old.Add(a.Key);
            foreach (var k in old) WallAlerts.Remove(k);
            if (WallAlerts.Count <= AlertsMax) return;
            var all = new List<WallAlert>(WallAlerts.Values);
            all.Sort((x, y) => x.Utc != y.Utc ? x.Utc.CompareTo(y.Utc) : x.Seq.CompareTo(y.Seq));
            for (int i = 0; i < all.Count - AlertsMax; i++) WallAlerts.Remove(all[i].Key);
        }

        static long LatestAlertSeq() { lock (AlertsLock) return AlertSeq; }

        // Alerts changed after <since>, newest first: the JSON answer of /api/alerts and of the feed's "A" records.
        static Dictionary<string, object> AlertsSince(long since)
        {
            var list = new List<WallAlert>();
            long seq, now = Crypto.NowMs();
            lock (AlertsLock)
            {
                PruneAlerts(now);
                seq = AlertSeq;
                if (since > seq) since = 0;   // a cursor from before a restart (or from elsewhere): send everything
                foreach (var a in WallAlerts.Values) if (a.Seq > since) list.Add(a);
            }
            list.Sort((x, y) => x.Utc != y.Utc ? y.Utc.CompareTo(x.Utc) : y.Seq.CompareTo(x.Seq));
            var outList = new List<object>();
            foreach (var a in list)
            {
                var c = Find(a.CamId);
                if (c == null) continue;   // camera removed since
                string name; lock (c.Lock) name = c.Name;
                outList.Add(new Dictionary<string, object> {
                    { "id", a.Id }, { "seq", a.Seq }, { "camera", a.CamId }, { "cameraName", name ?? a.CamName }, { "label", a.Label },
                    { "severity", a.Severity }, { "utc", a.Utc }, { "text", a.Text }, { "icon", a.Icon }, { "source", a.Source },
                    { "eventId", a.EventId } });
            }
            return new Dictionary<string, object> { { "ok", true }, { "nowMs", now }, { "seq", seq }, { "alerts", outList } };
        }

        // GET /api/alerts?since=<seq>
        static void ApiAlerts(WebContext ctx)
        {
            long since;
            long.TryParse(ctx.Request.QueryString["since"] ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out since);
            SendJson(ctx, 200, AlertsSince(since));
        }
    }
}
