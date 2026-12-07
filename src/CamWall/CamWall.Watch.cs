// CamWall - "Watch for a person": the live face watch run by CamWall AI (see CamWall.Ai/FaceWatch.cs and
// docs/face-watch.md), for users with the face_search permission only.
//
// CamWall never stores the photo: the browser sends it here as JSON (base64), and CamWall passes the same bytes on to
// CamWall AI in one signed call and keeps nothing. Every call to the AI carries ?actor=<a 5-minute sign-on token for
// the acting user>; CamWall checks face_search before calling, and the AI checks it again against its account copy.
//
// Browser routes (signed-in users with face_search; 403 for everyone else):
//   GET  /watch                          the page (www/watch.html)
//   GET  /api/watch/list                 the AI's watches, alerts and settings
//   POST /api/watch/start                {photo, label, purpose, basis, reference} -> {ok, watchId} | {ok:false, reason}
//   POST /api/watch/<id>/confirm|dismiss {alertId};  /end;  /found;  /renew {basis, reference} (admin)
//   GET  /api/watch/<id>/thumb, /api/watch/alert/<alertId>/crop    images, passed through, never cached
//   GET  /api/watch/alerts?since=<ms>    possible matches pushed by the AI (memory only, 24 hours): the banner
//   GET  /api/watch/settings;  POST (admin) {threshold, government}
// Service route (CamWall AI -> CamWall): POST /api/svc/watch-alerts {alerts:[{id, watchId, label, camera, utc, score,
//   severity, faceMatch:true, text}]}. These never become tile badges: the badge path (/api/svc/events) drops any
//   event flagged faceMatch, so the label and crops reach face_search users only.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace CamWall
{
    public static partial class Server
    {
        static readonly object WatchLock = new object();
        static readonly List<Dictionary<string, object>> WatchAlerts = new List<Dictionary<string, object>>();

        static bool CanWatch(UserAcct u) { return u != null && Can(u, "face_search"); }

        // From CamWall AI: possible matches. Kept in memory for 24 hours for the banner of face_search users.
        static void SvcWatchAlerts(WebContext ctx, Peer caller, byte[] body)
        {
            if (caller.Kind != "ai") { SendJson(ctx, 403, Err("only CamWall AI sends face watch alerts")); return; }
            int used = 0;
            foreach (var a in Items(ParseJson(body), "alerts"))
            {
                string id = Cut(S(a, "id", null), 40), cam = S(a, "camera", null);
                if (id == null) continue;
                long utc = Crypto.NowMs();
                object uv;
                if (a.TryGetValue("utc", out uv) && uv != null) try { utc = Convert.ToInt64(uv, CultureInfo.InvariantCulture) - caller.ClockOffsetMs; } catch { }
                if (utc > Crypto.NowMs() + 60000) utc = Crypto.NowMs();
                var c = Find(cam ?? "");
                double score = 0; try { score = Convert.ToDouble(a["score"], CultureInfo.InvariantCulture); } catch { }
                var d = new Dictionary<string, object> {
                    { "id", id }, { "watchId", Cut(S(a, "watchId", ""), 40) }, { "label", Cut(S(a, "label", ""), 80) }, { "camera", cam },
                    { "cameraName", c == null ? cam : c.Name }, { "utc", utc }, { "score", Math.Round(score, 3) }, { "severity", "High" } };
                lock (WatchLock)
                {
                    if (WatchAlerts.Exists(x => S(x, "id", "") == id)) continue;
                    WatchAlerts.Add(d);
                    long cut = Crypto.NowMs() - 24L * 3600 * 1000;
                    WatchAlerts.RemoveAll(x => Convert.ToInt64(x["utc"]) < cut);
                    if (WatchAlerts.Count > 200) WatchAlerts.RemoveRange(0, WatchAlerts.Count - 200);
                }
                used++;
                Log("face watch: possible match on " + (c == null ? Clean(cam ?? "?") : c.Name) + " (shown to users with face search)");
            }
            SendJson(ctx, 200, new Dictionary<string, object> { { "ok", true }, { "count", used } });
        }

        static void WatchPage(WebContext ctx, UserAcct user)
        {
            if (CanWatch(user)) SendPage(ctx, "watch.html"); else Redirect(ctx, "/");
        }

        // /api/watch/<sub>
        static void HandleWatch(WebContext ctx, string sub, UserAcct user)
        {
            if (!CanWatch(user)) { SendJson(ctx, 403, Err("Watching for a person needs the face search permission.")); return; }
            bool post = ctx.Request.HttpMethod == "POST";
            if (sub == "alerts")
            {
                long since; long.TryParse(ctx.Request.QueryString["since"] ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out since);
                var list = new List<object>();
                lock (WatchLock) foreach (var a in WatchAlerts) if (Convert.ToInt64(a["utc"]) > since) list.Add(a);
                SendJson(ctx, 200, new Dictionary<string, object> { { "ok", true }, { "nowMs", Crypto.NowMs() }, { "alerts", list } });
                return;
            }
            var ai = PeerOfKind("ai");
            if (ai == null) { SendJson(ctx, 404, Err("CamWall AI is not paired.")); return; }
            byte[] body = new byte[0];
            if (post)
            {
                // JSON only (a cross-site form can't send it), up to 16 MB for a photo (Kestrel's limit is 1 MB elsewhere)
                var lim = ctx.Http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
                if (lim != null && !lim.IsReadOnly) lim.MaxRequestBodySize = 16L * 1024 * 1024 + 4096;
                string ct = ctx.Request.ContentType ?? "";
                if (!ct.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)) { SendJson(ctx, 400, Err("expected a JSON POST")); return; }
                using (var ms = new MemoryStream())
                {
                    var buf = new byte[8192]; int n;
                    while ((n = ctx.Request.InputStream.Read(buf, 0, buf.Length)) > 0)
                    {
                        ms.Write(buf, 0, n);
                        if (ms.Length > 16 * 1024 * 1024) { SendJson(ctx, 413, Err("The photo is too large (16 MB at most).")); return; }
                    }
                    body = ms.ToArray();
                }
                if (body.Length == 0) body = Encoding.UTF8.GetBytes("{}");
            }
            string actor = "actor=" + Uri.EscapeDataString(SignOn.Issue(ai, user.Name, user.Role, PermsOf(user), 300));
            string path = null; bool image = false;
            var seg = sub.Split('/');
            if (sub == "list" && !post) path = "/api/svc/watches";
            else if (sub == "start" && post) path = "/api/svc/watch";
            else if (sub == "settings")
            {
                if (post && !IsAdmin(user)) { SendJson(ctx, 403, Err("Only admins change face watch settings.")); return; }
                path = "/api/svc/watch-settings";
            }
            else if (seg.Length == 3 && seg[0] == "alert" && seg[2] == "crop" && !post) { path = "/api/svc/watch/alert/" + Uri.EscapeDataString(seg[1]) + "/crop"; image = true; }
            else if (seg.Length == 2 && seg[1] == "thumb" && !post) { path = "/api/svc/watch/" + Uri.EscapeDataString(seg[0]) + "/thumb"; image = true; }
            else if (seg.Length == 2 && post && (seg[1] == "confirm" || seg[1] == "dismiss" || seg[1] == "end" || seg[1] == "found" || seg[1] == "renew"))
                path = "/api/svc/watch/" + Uri.EscapeDataString(seg[0]) + "/" + seg[1];
            if (path == null) { SendJson(ctx, 404, Err("unknown face watch call")); return; }
            var r = Svc.Call(ai, MyPeerId, post ? "POST" : "GET", path + "?" + actor, body, sub == "start" ? 60000 : 15000);
            if (body.Length > 0) Array.Clear(body, 0, body.Length);   // the photo is not kept
            if (r.Error != null) { SendJson(ctx, 502, Err("CamWall AI did not answer: " + r.Error)); return; }
            if (sub == "start" || seg.Length == 2 && post)
                Log("face watch: '" + user.Name + "' " + (sub == "start" ? "start" : seg[1]) + " -> " + (r.Ok ? "ok" : "refused (HTTP " + r.Status + ")"));
            if (image && r.Ok) { Send(ctx, 200, "image/bmp", r.Body); return; }
            if (r.Status == 401) { SendJson(ctx, 502, Err("CamWall AI refused CamWall's call (" + Cut(r.Text, 200) + "): pair it again")); return; }
            Send(ctx, r.Status == 0 ? 502 : r.Status, "application/json", r.Body);
        }
    }
}
