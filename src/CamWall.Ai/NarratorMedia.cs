// CamWall AI - event descriptions in the richest form the model accepts, and the High-alert double check.
//
// Media tiers, best supported first (the model's capability check, LlmCaps.cs, says which it takes; an admin can
// override it on the Language model page):
//   video       a clip from the rolling buffer (from 5 s before the event, at most 20 s, MP4) as a video_url part
//   frames      4-8 numbered frames with UTC times (EventMedia.cs: 2 before, onset, peak, the clearest crop of each
//               main track, 1 after), each an image_url part after its caption
//   storyboard  one 2 x 3 grid image of the same frames, panels numbered, with a caption list
//   text        only the detector's findings as JSON
// Pictures go only when "send pictures" is on and the model has vision. Thin numbered boxes around the event's tracks
// (drawBoxes, default on) match the "objects" list in the facts. When a call with media fails (not a timeout), the
// next tier down is tried once.
//
// The model is asked for JSON: {"description": "...", "objects": [{"n": 1, "doing": "..."}]}. A reply that is not
// valid JSON is retried once with a stricter instruction (text only, the earlier reply attached), then stored as plain
// text. ai_json: {description, model, server, picture, tier, images, format: json|text, details, cloud, latencyMs, utc}.
//
// Double check (High alerts, doubleCheck default on, needs pictures): one short question adapted to the alert, e.g.
// "Is there physical aggression? Answer yes, no or unclear.", with the event's pictures. The answer goes into
// ai_json.check {question, answer: yes|no|unclear, model, tier, latencyMs, utc}, beside the alert in CamWall AI's
// pages, in CamWall's alert text and on the NVR event. It never suppresses or changes the alert.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace CamWall.Ai
{
    public class ModelCaps
    {
        public bool Vision, Video, Checked;
        public int MaxImages, ContextLen;
        public double AvgSec;
        public long CheckedUtc;
        public string VideoOverride, ImagesOverride;   // null = as checked
    }

    public partial class Narrator
    {
        public bool DoubleCheck = true, DrawBoxes = true;
        public ChatResult CallPublic(List<object> messages, int maxTokens, int timeoutMs, string what) { return Call(messages, maxTokens, timeoutMs, what); }
        public static string CleanText(string s, int max) { return Clean(s, max); }
        public const int ReadyMs = 12000, HighReadyMs = 8000;
        const int CheckTimeoutMs = 45000;
        long checks, checkFails;

        bool wantsMedia; long wantsMediaUtc;
        // Should the cameras keep pictures for the model? (cached a few seconds: it is asked for every decoded frame)
        public bool WantsMedia
        {
            get
            {
                long now = Crypto.NowMs();
                if (now - wantsMediaUtc > 5000)
                {
                    wantsMediaUtc = now;
                    bool w = false;
                    try { w = Configured && SendPictures && (Describe || DoubleCheck) && Caps().Vision; } catch { }
                    wantsMedia = w;
                }
                return wantsMedia;
            }
        }

        // The current model's capabilities: the last check, with an admin's override on top.
        public ModelCaps Caps() { return CapsOf(Url, Model); }

        public ModelCaps CapsOf(string url, string model)
        {
            var c = new ModelCaps();
            var row = Db.AiModel(url, model);
            if (row == null) return c;
            Func<string, long> L = k => row.ContainsKey(k) && row[k] != null ? Convert.ToInt64(row[k], CultureInfo.InvariantCulture) : 0;
            c.Vision = L("vision") != 0;
            c.Checked = L("caps_utc") > 0; c.CheckedUtc = L("caps_utc");
            c.Video = L("accepts_video") != 0;
            c.MaxImages = (int)L("max_images");
            c.ContextLen = (int)L("context_len");
            c.AvgSec = row.ContainsKey("avg_sec") && row["avg_sec"] != null ? Convert.ToDouble(row["avg_sec"], CultureInfo.InvariantCulture) : 0;
            if (c.Checked) c.Vision = c.MaxImages > 0;
            try
            {
                if (row.ContainsKey("override_json") && row["override_json"] is string oj && oj.Length > 0)
                {
                    var o = Json.Deserialize<Dictionary<string, object>>(oj);
                    string v = AddonServer.Str(o, "acceptsVideo"), m = AddonServer.Str(o, "maxImages");
                    if (v == "yes" || v == "true") { c.Video = true; c.VideoOverride = "yes"; } else if (v == "no" || v == "false") { c.Video = false; c.VideoOverride = "no"; }
                    int mi; if (m != null && int.TryParse(m, out mi) && mi >= 0 && mi <= 16) { c.MaxImages = mi; c.Vision = mi > 0; c.ImagesOverride = m; }
                }
            }
            catch { }
            return c;
        }

        public string Tier(ModelCaps c)
        {
            if (!SendPictures || !c.Vision) return "text";
            if (c.Video && Ffmpeg.Path != null) return "video";
            if (c.MaxImages >= 2) return "frames";
            return "storyboard";
        }

        static string Lower(string tier, ModelCaps c)
        {
            if (tier == "video") return c.MaxImages >= 2 ? "frames" : "storyboard";
            if (tier == "frames") return "storyboard";
            return "text";
        }

        // ---- the queue: an event is described once its pictures are in (it closed, or 8 s / 12 s passed)
        Job NextReady(long now)
        {
            lock (jobs)
            {
                Job pick = null;
                var rest = new List<Job>();
                while (jobs.Count > 0)
                {
                    var j = jobs.Dequeue();
                    if (pick == null && Ready(j, now)) pick = j; else rest.Add(j);
                }
                foreach (var j in rest) jobs.Enqueue(j);
                return pick;
            }
        }

        bool Ready(Job j, long now)
        {
            if (host.Media == null || !host.Media.Collecting(j.E.Id) || j.E.Closed) return true;
            return now - j.E.StartUtc >= (j.E.Severity == "high" ? HighReadyMs : ReadyMs) || now - j.Queued >= 25000;
        }

        void DescribeEvent(Job j)
        {
            var e = j.E;
            var pack = host.Media == null ? null : host.Media.Take(e.Id, e.Closed);
            if (Crypto.NowMs() - j.Queued > 5 * 60000) { Fallbacks++; return; }
            var caps = Caps();
            string tier = Tier(caps);
            if (tier != "text" && (pack == null || pack.Frames.Count == 0))
            {
                // no buffered pictures (buffer just turned on, or the camera was quiet): the snapshot at the alert
                if (j.Bmp != null)
                {
                    pack = pack ?? new EventPack();
                    int w = BitConverter.ToInt32(j.Bmp, 18), h = Math.Abs(BitConverter.ToInt32(j.Bmp, 22));
                    var bgr = BmpToBgr(j.Bmp, w, h);
                    if (bgr != null) pack.Frames.Add(new MediaFrame { Bgr = bgr, W = w, H = h, Utc = e.StartUtc, Role = "onset", Caption = "the alert starts, " + EventMedia.Utc(e.StartUtc) });
                }
                if (pack == null || pack.Frames.Count == 0) tier = "text";
            }
            if (tier == "video" && (pack.Clip.Count < 3)) tier = Lower(tier, caps);
            var facts = Facts(j, pack);
            if (e.Severity == "high" && DoubleCheck && tier != "text") RunCheck(e, pack, tier, caps);
            if (Describe) RunDescribe(e, pack, tier, caps, facts);
        }

        public static byte[] BmpToBgrPublic(byte[] bmp, int w, int h) { return BmpToBgr(bmp, w, h); }
        static byte[] BmpToBgr(byte[] bmp, int w, int h)
        {
            try
            {
                int off = BitConverter.ToInt32(bmp, 10), stride = (w * 3 + 3) & ~3;
                bool topDown = BitConverter.ToInt32(bmp, 22) < 0;
                var o = new byte[w * h * 3];
                for (int y = 0; y < h; y++) Buffer.BlockCopy(bmp, off + (topDown ? y : h - 1 - y) * stride, o, y * w * 3, w * 3);
                return o;
            }
            catch { return null; }
        }

        // The detector's findings as JSON (the text-only tier sends just this).
        Dictionary<string, object> Facts(Job j, EventPack pack)
        {
            var e = j.E;
            string alertDesc = null;
            foreach (var l in ProfileCatalog.Alerts.Values) foreach (var a in l) if (a.Key == e.Alert) alertDesc = a.Description;
            var prof = host.ProfileOf(e.CameraId);
            string normal; ProfileCatalog.Normal.TryGetValue(prof.Profile ?? "", out normal);
            var f = new Dictionary<string, object> {
                { "alert", e.Label }, { "severity", EventHub.SeverityName(e.Severity) }, { "rule", alertDesc }, { "camera", host.CameraName(e.CameraId) },
                { "areaType", ProfileCatalog.NameOf(prof.Profile) }, { "usuallyHere", normal },
                { "startUtc", DateTimeOffset.FromUnixTimeMilliseconds(e.StartUtc).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fZ", CultureInfo.InvariantCulture) },
                { "localTime", DateTimeOffset.FromUnixTimeMilliseconds(e.StartUtc).ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture) },
                { "durationSec", Math.Round((Math.Max(e.EndUtc, e.LastHitUtc) - e.StartUtc) / 1000.0) }, { "ruleConfidence", Math.Round(e.Score, 2) },
                { "trackedObjectsInAlert", e.TrackIds.Count } };
            if (!string.IsNullOrEmpty(prof.SceneText)) f["sceneFromAdmin"] = Cut(prof.SceneText, 300);
            if (!string.IsNullOrEmpty(e.Zone)) f["zone"] = e.Zone;
            if (pack != null && pack.Objects.Count > 0) f["objects"] = pack.Objects;
            if (j.Live != null)
            {
                object tl; j.Live.TryGetValue("tracks", out tl);
                int people = 0, vehicles = 0; var speeds = new List<double>();
                if (tl is List<object>)
                    foreach (var o in (List<object>)tl)
                    {
                        var t = o as Dictionary<string, object>;
                        string lab = AddonServer.Str(t, "label");
                        if (lab == "person") { people++; double sp; if (double.TryParse(AddonServer.Str(t, "speed"), NumberStyles.Float, CultureInfo.InvariantCulture, out sp)) speeds.Add(sp); }
                        else if (RuleEngine.VehicleLabels.Contains(lab)) vehicles++;
                    }
                speeds.Sort(); speeds.Reverse();
                f["peopleInViewAtStart"] = people;
                if (vehicles > 0) f["vehiclesInViewAtStart"] = vehicles;
                if (speeds.Count > 0)
                {
                    f["fastestSpeedsBodyHeightsPerSec"] = speeds.GetRange(0, Math.Min(5, speeds.Count)).ConvertAll(x => (object)Math.Round(x, 1));
                    f["speedNote"] = "about 0.5-1 body heights per second is walking, 1.5 or more is running";
                }
            }
            if (j.Postures != null) f["bodyPostures"] = j.Postures;
            return f;
        }

        // The user message's media parts for a tier, after a lead text. images: pictures sent (a video counts 0).
        // Time allowed for a request with this many pictures: local vision models take seconds per picture (Strata
        // with a 35B model about 2 s for a small one, much longer for a camera frame), so the budget grows with them.
        // Measured with Strata (35B, one slot, shared): a 320 px frame 4-60 s, 480 px 40-160 s depending on load.
        static int TimeoutFor(int baseMs, int images) { return Math.Min(300000, baseMs + Math.Max(0, images) * 30000); }

        List<object> MediaParts(string tier, EventPack pack, ModelCaps caps, string lead, out int images, out string intro, int maxFrames = 8, int maxWidth = 384)
        {
            images = 0; intro = "";
            var parts = new List<object> { new Dictionary<string, object> { { "type", "text" }, { "text", lead } } };
            if (tier == "text" || pack == null) { intro = "No pictures are attached."; return parts; }
            if (tier == "video")
            {
                var mp4 = Render.Mp4(pack.Clip, pack.ClipFps);
                if (mp4 == null) return null;
                long a = pack.Clip[0].Utc, b = pack.Clip[pack.Clip.Count - 1].Utc;
                intro = "The video shows " + Math.Round((b - a) / 1000.0) + " s from " + EventMedia.Utc(a) + " to " + EventMedia.Utc(b) + ", starting about 5 s before the alert.";
                parts.Add(new Dictionary<string, object> { { "type", "text" }, { "text", intro } });
                parts.Add(new Dictionary<string, object> { { "type", "video_url" }, { "video_url", new Dictionary<string, object> { { "url", "data:video/mp4;base64," + Convert.ToBase64String(mp4) } } } });
                return parts;
            }
            var frames = Choose(pack.Frames, tier == "frames" ? Math.Min(maxFrames, Math.Max(2, caps.MaxImages)) : 6);
            var sb = new StringBuilder();
            if (tier == "frames")
            {
                intro = frames.Count + " numbered frames follow, oldest first" + (DrawBoxes ? "; thin boxes numbered like the facts' objects mark the tracked people and vehicles" : "") + ".";
                parts.Add(new Dictionary<string, object> { { "type", "text" }, { "text", intro } });
                for (int i = 0; i < frames.Count; i++)
                {
                    var f = frames[i];
                    parts.Add(new Dictionary<string, object> { { "type", "text" }, { "text", "Frame " + (i + 1) + ": " + f.Caption } });
                    var bgr = DrawBoxes && f.Role != "crop" ? Render.WithBoxes(f, pack.Numbers) : f.Bgr;
                    int fw = f.W, fh = f.H;
                    if (fw > maxWidth) { int nh = Math.Max(2, fh * maxWidth / fw / 2 * 2); bgr = Render.Resize(bgr, fw, fh, maxWidth, nh); fw = maxWidth; fh = nh; }   // after the boxes, so they stay sharp enough
                    parts.Add(new Dictionary<string, object> { { "type", "image_url" }, { "image_url", new Dictionary<string, object> { { "url", Render.DataUrl(bgr, fw, fh) } } } });
                    images++;
                }
                return parts;
            }
            // storyboard
            var pics = new List<(byte[], int, int)>();
            for (int i = 0; i < frames.Count; i++)
            {
                var f = frames[i];
                pics.Add((DrawBoxes && f.Role != "crop" ? Render.WithBoxes(f, pack.Numbers) : f.Bgr, f.W, f.H));
                sb.Append(i + 1).Append(" = ").Append(f.Caption).Append("; ");
            }
            int w, h; var grid = Render.Storyboard(pics, out w, out h);
            if (w > maxWidth * 2.5) { int nw = (int)(maxWidth * 2.5) / 2 * 2, nh = Math.Max(2, h * nw / w / 2 * 2); grid = Render.Resize(grid, w, h, nw, nh); w = nw; h = nh; }   // 960 x 360 by default
            intro = "One storyboard picture: a 2 x 3 grid read left to right, top row first, panels numbered: " + sb.ToString().TrimEnd(' ', ';') + "." +
                    (DrawBoxes ? " Thin numbered boxes mark the tracked people and vehicles, numbered like the facts' objects." : "");
            parts.Add(new Dictionary<string, object> { { "type", "text" }, { "text", intro } });
            parts.Add(new Dictionary<string, object> { { "type", "image_url" }, { "image_url", new Dictionary<string, object> { { "url", Render.DataUrl(grid, w, h) } } } });
            images = 1;
            return parts;
        }

        // At most max frames, keeping onset and after first: dropped first are the second crop, the first crop, the
        // earlier before frame, the peak, the later before frame.
        public static List<MediaFrame> Choose(List<MediaFrame> all, int max)
        {
            var l = new List<MediaFrame>(all);
            Func<Predicate<MediaFrame>, bool> drop = p => { for (int i = l.Count - 1; i >= 0; i--) if (p(l[i])) { l.RemoveAt(i); return true; } return false; };
            while (l.Count > max)
            {
                if (drop(f => f.Role == "crop")) continue;
                int firstBefore = l.FindIndex(f => f.Role == "before");
                if (firstBefore >= 0 && l.FindAll(f => f.Role == "before").Count > 1) { l.RemoveAt(firstBefore); continue; }
                if (drop(f => f.Role == "peak")) continue;
                if (drop(f => f.Role == "before")) continue;
                l.RemoveAt(l.Count - 1);
            }
            return l;
        }

        const string DescribeJsonSystem =
            "You write the text of a camera alert for safety volunteers at an event. The alert was raised by automatic " +
            "behaviour rules; it is a prompt for a person to look, not a finding. Use only the facts given and the pictures " +
            "or video, if any. Never guess or mention anyone's identity, name, ethnicity, race, skin colour, age, gender, " +
            "religion, health, disability or intentions. Do not accuse anyone or say a crime happened. Do not invent details. " +
            "Describe people only by position, movement and clothing colour if a picture shows it. " +
            "Reply with one JSON object only, no other text and no markdown: " +
            "{\"description\": \"one or two short plain sentences, at most 45 words, saying what the alert is about\", " +
            "\"objects\": [{\"n\": 1, \"doing\": \"a few words on what object 1 does\"}]}";

        void RunDescribe(AiEvent e, EventPack pack, string tier, ModelCaps caps, Dictionary<string, object> facts)
        {
            string factsJson = Json.Serialize(facts);
            ChatResult r = null; int images = 0; string used = tier, intro = "";
            List<object> parts = null;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                parts = MediaParts(used, pack, caps, "Facts from the detector (JSON):\n" + factsJson, out images, out intro);
                if (parts == null) { used = Lower(used, caps); continue; }
                parts.Add(new Dictionary<string, object> { { "type", "text" }, { "text", "Write the alert text as the JSON object described." } });
                object content = used == "text" ? (object)("Facts from the detector (JSON):\n" + factsJson + "\nNo pictures are attached.\nWrite the alert text as the JSON object described.") : parts;
                var msgs = new List<object> {
                    new Dictionary<string, object> { { "role", "system" }, { "content", DescribeJsonSystem } },
                    new Dictionary<string, object> { { "role", "user" }, { "content", content } } };
                r = Call(msgs, 260, TimeoutFor(DescribeTimeoutMs, images), "event " + e.Id + " (" + used + (images > 0 ? ", " + images + " picture(s)" : "") + ")");
                // a timeout with several pictures tries the one-picture storyboard; other timeouts give up
                if (r.Error == null || used == "text" || r.Error.StartsWith("refused") || (r.Error.StartsWith("timed out") && used != "frames" && used != "video")) break;
                host.Log("llm: " + used + " for " + e.Id + " failed (" + r.Error + "); trying " + Lower(used, caps));
                used = Lower(used, caps);
            }
            if (r == null || r.Error != null) { Fallbacks++; host.Log("llm: no description for " + e.Id + ": " + (r == null ? "no media" : r.Error)); return; }
            long latency = r.LatencyMs;
            var parsed = ParseJsonReply(r.Text);
            string format = "json";
            if (parsed == null || string.IsNullOrWhiteSpace(AddonServer.Str(parsed, "description")))
            {
                // once more, stricter, without the pictures: the model only has to reformat what it wrote
                var retry = new List<object> {
                    new Dictionary<string, object> { { "role", "system" }, { "content", DescribeJsonSystem } },
                    new Dictionary<string, object> { { "role", "user" }, { "content", "Facts from the detector (JSON):\n" + factsJson + "\nWrite the alert text as the JSON object described." } },
                    new Dictionary<string, object> { { "role", "assistant" }, { "content", Cut(r.Text, 2000) } },
                    new Dictionary<string, object> { { "role", "user" }, { "content", "That was not valid JSON. Reply again with exactly one JSON object and nothing else: it must start with { and end with }, " +
                        "with a \"description\" string and an \"objects\" list, no markdown, no code fences." } } };
                var r2 = Call(retry, 260, DescribeTimeoutMs, "event " + e.Id + " (JSON retry)");
                if (r2.Error == null) { latency += r2.LatencyMs; parsed = ParseJsonReply(r2.Text); }
                if (parsed == null || string.IsNullOrWhiteSpace(AddonServer.Str(parsed, "description"))) { parsed = null; format = "text"; }
            }
            string text = Clean(parsed != null ? AddonServer.Str(parsed, "description") : r.Text, 300);
            if (text.Length == 0) { Fallbacks++; return; }
            var ai = new Dictionary<string, object> { { "description", text }, { "model", r.Model ?? Model }, { "server", Kind }, { "picture", used != "text" },
                { "tier", used }, { "images", images }, { "format", format }, { "cloud", CloudReason() != null }, { "latencyMs", latency }, { "utc", Crypto.NowMs() } };
            object objs;
            if (parsed != null && parsed.TryGetValue("objects", out objs) && objs is List<object>) ai["details"] = new Dictionary<string, object> { { "objects", objs } };
            Db.MergeEventAi(e.Id, ai);
            e.AiText = text;
            host.Events.Resend(e);
            Described++;
        }

        // The first {...} of a reply (code fences and text around it ignored), or null.
        public static Dictionary<string, object> ParseJsonReply(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            int a = s.IndexOf('{'), b = s.LastIndexOf('}');
            if (a < 0 || b <= a) return null;
            try { return Json.Deserialize<Dictionary<string, object>>(s.Substring(a, b - a + 1)); } catch { return null; }
        }

        // ---- the High-alert double check
        public static string CheckQuestion(string alert)
        {
            switch (alert)
            {
                case "fallen_person": case "fallen_runner": return "Is a person lying on the ground?";
                case "medical_emergency": return "Is there any sign of a medical emergency, such as a person lying down or people helping someone?";
                case "ring_forming": return "Are people standing in a ring around someone or something?";
                case "scatter": return "Are people running away from one place?";
                case "crowd_surge": return "Is a crowd pushing or surging onto the route?";
                case "vehicle_restricted": return "Is a vehicle inside the marked restricted area?";
                case "any_presence": return "Is there a person or a vehicle in the picture?";
                default: return "Is there physical aggression?";
            }
        }

        public static string ParseYesNo(string s)
        {
            string t = (s ?? "").Trim().ToLowerInvariant();
            var sb = new StringBuilder();
            foreach (char c in t) { if (char.IsLetter(c)) sb.Append(c); else if (sb.Length > 0) break; }
            string w = sb.ToString();
            return w == "yes" || w == "no" || w == "unclear" ? w : "unclear";
        }

        void RunCheck(AiEvent e, EventPack pack, string tier, ModelCaps caps)
        {
            string q = CheckQuestion(e.Alert);
            ChatResult r = null; string used = tier; int images = 0; string intro;
            for (int attempt = 0; attempt < 3 && used != "text"; attempt++)
            {
                // at most 4 pictures: a quick yes/no, not a description
                var parts = MediaParts(used, pack, caps, "A camera alert, \"" + e.Label + "\", was raised by automatic rules at " + EventMedia.Utc(e.StartUtc) + ".", out images, out intro, 4, 320);
                if (parts == null) { used = Lower(used, caps); continue; }
                parts.Add(new Dictionary<string, object> { { "type", "text" }, { "text", q + " Answer yes, no or unclear." } });
                var msgs = new List<object> {
                    new Dictionary<string, object> { { "role", "system" }, { "content", "You check camera pictures for safety volunteers. Answer with one word: yes, no or unclear. " +
                        "Say unclear when the pictures do not show it clearly. Never guess anyone's identity." } },
                    new Dictionary<string, object> { { "role", "user" }, { "content", parts } } };
                r = Call(msgs, 8, TimeoutFor(CheckTimeoutMs, images), "double check of " + e.Id + " (" + used + ")");
                if (r.Error == null || r.Error.StartsWith("refused") || (r.Error.StartsWith("timed out") && used != "frames" && used != "video")) break;
                used = Lower(used, caps);
            }
            checks++;
            if (r == null || r.Error != null) { checkFails++; host.Log("llm: no double check for " + e.Id + ": " + (r == null ? "no pictures" : r.Error)); return; }
            string answer = ParseYesNo(r.Text);
            var check = new Dictionary<string, object> { { "question", q }, { "answer", answer }, { "raw", Cut(r.Text, 60) },
                { "model", r.Model ?? Model }, { "tier", used }, { "images", images }, { "latencyMs", r.LatencyMs }, { "utc", Crypto.NowMs() } };
            Db.MergeEventAi(e.Id, new Dictionary<string, object> { { "check", check } });
            e.AiCheck = answer; e.AiCheckQuestion = q;
            host.Events.Resend(e);
            host.Log("llm: double check of " + e.Label + " " + e.Id + ": " + q + " -> " + answer + " (" + r.LatencyMs + " ms, " + used + ")");
        }
    }
}
