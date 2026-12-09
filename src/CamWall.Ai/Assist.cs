// CamWall AI - the language model at setup and for operators (web API, session):
//   POST /api/assist/scene?cam=        (manage_analysis) one frame (privacy masks already blacked out) goes to the model,
//                                      which describes what is normal here and suggests zones for the camera's profile
//                                      -> {ok, normal, zones:[{name, kind, points:[{x,y}...]}], model, latencyMs}
//                                      The operator accepts the text into the scene field ("what's normal here", used in
//                                      later prompts) and accepts or adjusts each zone in the editor; nothing is saved here.
//   POST /api/assist/ask {question}    any signed-in user: an answer citing events (NarratorSummaries.cs)
//   POST /api/assist/summarize {minutes} any signed-in user: "summarise the last N minutes" (1-720)
// Signed: POST /api/svc/shift-summary, POST /api/svc/ask (NarratorSummaries.cs).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace CamWall.Ai
{
    public class Assist
    {
        readonly AiServer host;
        static readonly JsonCompat Json = new JsonCompat();
        public Assist(AiServer host) { this.host = host; }

        // Zone kinds the model may suggest, per profile (the ones its rules read).
        public static readonly Dictionary<string, string[]> SuggestKinds = new Dictionary<string, string[]> {
            { "event_space", new[] { "zone" } }, { "restroom_area", new[] { "door", "unit", "outofsight", "zone" } },
            { "parade_route", new[] { "route", "zone" } }, { "race_course", new[] { "route", "zone" } }, { "shelter_entrance", new[] { "zone", "door" } },
            { "staging_parking", new[] { "restricted", "zone" } }, { "perimeter_night", new[] { "zone" } } };

        static readonly Dictionary<string, string> KindMeaning = new Dictionary<string, string> {
            { "zone", "an area to count or watch" }, { "door", "the doorway of one portable toilet or unit (one per unit)" },
            { "unit", "the outline of one portable toilet or other unit" }, { "outofsight", "a hidden area behind or between units" },
            { "route", "the parade route or race course itself (where marchers or runners go)" }, { "restricted", "an area vehicles must not enter" } };

        public bool Route(WebContext ctx, Session s, string path, bool post)
        {
            var S = host.S;
            var llm = host.Llm;
            if (!post) { S.WriteJson(ctx, 405, AddonServer.Err("POST")); return true; }
            var b = S.Parse(S.ReadBody(ctx));
            switch (path)
            {
                case "/api/assist/scene":
                    {
                        if (!s.Can("manage_analysis")) { S.WriteJson(ctx, 403, AddonServer.Err("You need the manage analysis permission.")); return true; }
                        S.Json200(ctx, DescribeScene(ctx.Request.QueryString["cam"]));
                        return true;
                    }
                case "/api/assist/ask":
                    S.Json200(ctx, llm.Ask(AddonServer.Str(b, "question"), AddonServer.Str(b, "tz"), null, null));
                    return true;
                case "/api/assist/summarize":
                    {
                        if (!llm.Configured) { S.WriteJson(ctx, 400, AddonServer.Err("No language model is set up.")); return true; }
                        int m; if (!int.TryParse(AddonServer.Str(b, "minutes"), out m) || m < 1 || m > 720) m = llm.SummaryMinutes;
                        host.Log("llm: " + s.User + " asked for a summary of the last " + m + " minutes");
                        S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "summary", llm.SummarizeLast(m) } });
                        return true;
                    }
            }
            S.WriteJson(ctx, 404, AddonServer.Err("unknown: " + path));
            return true;
        }

        public Dictionary<string, object> DescribeScene(string cam)
        {
            var llm = host.Llm;
            var pipe = host.PipeOf(cam);
            if (pipe == null) return AddonServer.Err("unknown camera");
            if (!llm.Configured) return AddonServer.Err("No language model is set up (Language model page).");
            if (!llm.Caps().Vision) return AddonServer.Err("The model " + llm.Model + " does not take pictures (run Test on the Language model page, or choose a vision model).");
            var bmp = pipe.SnapshotBmp();
            if (bmp == null) return AddonServer.Err("No picture from this camera yet.");
            // JPEG at most 640 px wide (much smaller than PNG; local vision models are slow with big pictures)
            int bw = BitConverter.ToInt32(bmp, 18), bh = Math.Abs(BitConverter.ToInt32(bmp, 22));
            var bgr = Narrator.BmpToBgrPublic(bmp, bw, bh);
            string url;
            if (bw > 640) { int nh = Math.Max(2, bh * 640 / bw / 2 * 2); bgr = Render.Resize(bgr, bw, bh, 640, nh); bw = 640; bh = nh; }
            url = Render.DataUrl(bgr, bw, bh);
            var p = host.ProfileOf(cam);
            string[] kinds; if (!SuggestKinds.TryGetValue(p.Profile ?? "", out kinds)) kinds = new[] { "zone" };
            string normal; ProfileCatalog.Normal.TryGetValue(p.Profile ?? "", out normal);
            var kd = new List<string>(); foreach (var k in kinds) kd.Add("\"" + k + "\" = " + KindMeaning[k]);
            string prompt =
                "This is one picture from a fixed safety camera at an event. The camera's area type is \"" + ProfileCatalog.NameOf(p.Profile) + "\"" +
                (normal != null ? " (usually: " + normal + ")" : "") + ". Some areas may be blacked out for privacy; ignore them.\n" +
                "1. In 2 or 3 plain sentences, describe the scene and what normal activity here looks like: the layout, where people walk or wait, " +
                "entrances, vehicles. Never describe or guess anyone's identity, ethnicity, age or gender.\n" +
                "2. Suggest up to 5 zones for the camera's rules. Allowed kinds: " + string.Join("; ", kd) + ". Give each zone's outline as 3 to 8 corner points " +
                "with x and y as whole numbers from 0 to 1000 (thousandths of the picture's width and height, from the top-left corner).\n" +
                "Reply with one JSON object only, no other text: {\"normal\": \"...\", \"zones\": [{\"name\": \"...\", \"kind\": \"" + kinds[0] + "\", \"points\": [[x, y], [x, y], [x, y]]}]}";
            var parts = new List<object> {
                new Dictionary<string, object> { { "type", "image_url" }, { "image_url", new Dictionary<string, object> { { "url", url } } } },
                new Dictionary<string, object> { { "type", "text" }, { "text", prompt } } };
            var r = llm.CallPublic(new List<object> { new Dictionary<string, object> { { "role", "user" }, { "content", parts } } }, 700, 240000, "a scene description of " + cam);
            if (r.Error != null) return AddonServer.Err("The model did not answer: " + r.Error);
            var d = Narrator.ParseJsonReply(r.Text);
            string text = d != null ? AddonServer.Str(d, "normal") : null;
            var zones = new List<object>();
            if (d != null && d.TryGetValue("zones", out var zl) && zl is List<object>)
                foreach (var o in (List<object>)zl)
                {
                    var z = o as Dictionary<string, object>;
                    if (z == null || zones.Count >= 8) continue;
                    string kind = AddonServer.Str(z, "kind") ?? "zone";
                    if (Array.IndexOf(kinds, kind) < 0) kind = "zone";
                    var pts = ParsePoints(z.ContainsKey("points") ? z["points"] as List<object> : null);
                    if (pts.Count < 3) continue;
                    zones.Add(new Dictionary<string, object> { { "name", AddonServer.Str(z, "name") ?? kind }, { "kind", kind }, { "points", pts } });
                }
            host.Log("llm: scene description for " + cam + ": " + zones.Count + " zone(s) suggested, " + r.LatencyMs + " ms");
            return new Dictionary<string, object> { { "ok", true }, { "normal", text ?? Narrator.CleanText(r.Text, 600) }, { "zones", zones }, { "json", d != null },
                { "model", r.Model }, { "latencyMs", r.LatencyMs }, { "kinds", new List<string>(kinds) } };
        }

        // [[x,y],...] or [{x,y},...] in thousandths (0-1000) or fractions (0-1) -> [{x,y}] fractions
        public static List<object> ParsePoints(List<object> l)
        {
            var pts = new List<double[]>();
            if (l == null) return new List<object>();
            foreach (var o in l)
            {
                double x, y;
                if (o is List<object> a && a.Count >= 2 && Num(a[0], out x) && Num(a[1], out y)) pts.Add(new[] { x, y });
                else if (o is Dictionary<string, object> d && d.ContainsKey("x") && d.ContainsKey("y") && Num(d["x"], out x) && Num(d["y"], out y)) pts.Add(new[] { x, y });
            }
            double max = 0; foreach (var p in pts) max = Math.Max(max, Math.Max(p[0], p[1]));
            double scale = max <= 1.0 ? 1 : 1000;
            var res = new List<object>();
            foreach (var p in pts)
                if (res.Count < 12)
                    res.Add(new Dictionary<string, object> { { "x", Math.Round(Math.Max(0, Math.Min(1, p[0] / scale)), 4) }, { "y", Math.Round(Math.Max(0, Math.Min(1, p[1] / scale)), 4) } });
            return res;
        }

        static bool Num(object o, out double v) { return double.TryParse(Convert.ToString(o, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out v); }
    }
}
