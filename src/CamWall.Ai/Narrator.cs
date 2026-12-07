// CamWall AI - AI descriptions of events and periodic situational summaries, from a language model server (Llm.cs).
//
// Settings (ai.db settings key "llm", admin only, on the AI's "Language model" page):
//   {kind: strata|lmstudio|ollama|openai, url, model, apiKey (Secrets.Protect), allowCloud (false), describe (true),
//    sendPictures (false), summaries (true), summaryMinutes 5|10|15|30|60 (15), summaryToWall (false), hosts [...]}
//
// Descriptions: each new Medium or High event is queued (at most 20 waiting; older than 5 minutes is dropped) with the
// facts at that moment: alert, zone, profile, the event's tracks, the people in view and their speeds, and - only when
// "send pictures" is on and the model has vision - the analysed frame shrunk to at most 640 px (PNG). One worker
// thread calls the model, at most one call every 2 s, 60 s timeout. A description (1-2 sentences, at most 300
// characters) goes into the event's ai_json, to CamWall as the event's text (EventHub.Resend) and to the NVR
// ({ai:{description,...}}). If the call fails, times out or is refused, the event keeps the rule's text. Detection never
// waits for any of this: EventHub.OnPublished only queues.
//
// Summaries: every N minutes on the clock (e.g. 10:00, 10:15...), the period's events across cameras: counts by alert
// and camera, the High events, review states and the change from the period before. Nothing happened: no summary.
// The model writes 3-5 sentences; if it can't be used, a facts-only summary is stored instead (marked as such).
// Kept 7 days in ai_summaries, shown on the AI's Status page, and sent to the NVR (POST /api/svc/summaries; the NVR ties
// it to its running deployment). With summaryToWall, a one-line Low "Summary" event also goes to CamWall's Alerts
// list (logged only, no badge); CamWall's alerts belong to a camera, so it is filed under the period's busiest camera.
//
// Privacy guard (see Llm.cs): with allowCloud off, nothing is sent to a cloud model or a server off this network;
// the refusal shows as the status's last error. With it on, every call to such a model is written to ai.log.
//
// Web API (session; admin unless noted):
//   GET  /api/llm                      settings (key never returned, only hasKey), status, probed models, summaries
//   POST /api/llm                      save settings (apiKey: new key; clearKey: true removes it)
//   POST /api/llm/find {hosts:[...]}   detection on the default ports of this computer and those hosts
//   POST /api/llm/probe {kind,url}     list a server's models and capabilities (stored in ai_models)
//   POST /api/llm/test                 one tiny call with the current settings
//   POST /api/llm/summarize {minutes}  a summary of the last N minutes now (also stored and sent)
//   GET  /api/llm/summaries?limit=     any signed-in user: recent summaries and a short status
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;

namespace CamWall.Ai
{
    public class Narrator
    {
        public static readonly int[] SummaryChoices = { 5, 10, 15, 30, 60 };
        static readonly string[] Kinds = { "strata", "lmstudio", "ollama", "openai" };
        static readonly JsonCompat Json = new JsonCompat();
        const int QueueMax = 20, MinGapMs = 2000, DescribeTimeoutMs = 60000, SummaryTimeoutMs = 90000, PictureSide = 640;

        readonly AiServer host;
        AiDb Db { get { return host.Db; } }
        volatile bool running = true;
        readonly object callGate = new object();   // one model call at a time

        // settings
        public string Kind = "", Url = "", Model = "";
        string keyProtected;
        public bool AllowCloud, Describe = true, SendPictures, Summaries = true, SummaryToWall;
        public int SummaryMinutes = 15;
        public List<string> Hosts = new List<string>();

        // status
        public long LastCallUtc, LastOkUtc, LastLatencyMs, LastErrorUtc, ReachCheckedUtc, Calls, Described, Fallbacks, Refused, Dropped, SummariesMade;
        public double LastTps; public bool LastTpsApprox;
        public string LastError = "", ReachError;
        public bool? Reachable;

        class Job { public AiEvent E; public Dictionary<string, object> Live, Postures; public byte[] Bmp; public long Queued; }
        readonly Queue<Job> jobs = new Queue<Job>();

        public Narrator(AiServer host) { this.host = host; Load(); }

        public bool Configured { get { return Url.Length > 0 && Model.Length > 0 && Array.IndexOf(Kinds, Kind) >= 0; } }
        string Key { get { return string.IsNullOrEmpty(keyProtected) ? null : Secrets.Unprotect(keyProtected); } }
        public int QueueLength { get { lock (jobs) return jobs.Count; } }

        public void Start()
        {
            if (Db.Get("llm.lastSummaryEnd") == null) Db.Set("llm.lastSummaryEnd", PeriodEnd(Crypto.NowMs()).ToString(CultureInfo.InvariantCulture));
            new Thread(Loop) { IsBackground = true, Name = "llm" }.Start();
        }

        public void Stop() { running = false; }

        // ---- settings
        void Load()
        {
            try
            {
                string js = Db.Get("llm");
                if (string.IsNullOrEmpty(js)) return;
                var d = Json.Deserialize<Dictionary<string, object>>(js);
                Kind = AddonServer.Str(d, "kind") ?? ""; Url = AddonServer.Str(d, "url") ?? ""; Model = AddonServer.Str(d, "model") ?? "";
                keyProtected = AddonServer.Str(d, "apiKey");
                AllowCloud = B(d, "allowCloud", false); Describe = B(d, "describe", true); SendPictures = B(d, "sendPictures", false);
                Summaries = B(d, "summaries", true); SummaryToWall = B(d, "summaryToWall", false);
                int m; if (int.TryParse(AddonServer.Str(d, "summaryMinutes"), out m) && Array.IndexOf(SummaryChoices, m) >= 0) SummaryMinutes = m;
                Hosts = Strings(d, "hosts");
            }
            catch (Exception e) { host.Log("llm settings: " + e.Message); }
        }

        void Save()
        {
            Db.Set("llm", Json.Serialize(new Dictionary<string, object> {
                { "kind", Kind }, { "url", Url }, { "model", Model }, { "apiKey", keyProtected }, { "allowCloud", AllowCloud }, { "describe", Describe },
                { "sendPictures", SendPictures }, { "summaries", Summaries }, { "summaryMinutes", SummaryMinutes }, { "summaryToWall", SummaryToWall }, { "hosts", Hosts } }));
        }

        static bool B(Dictionary<string, object> d, string k, bool def) { object v; return d != null && d.TryGetValue(k, out v) && v is bool ? (bool)v : def; }
        static List<string> Strings(Dictionary<string, object> d, string k)
        {
            var l = new List<string>(); object v;
            if (d != null && d.TryGetValue(k, out v) && v is List<object>) foreach (var o in (List<object>)v) { string s = Convert.ToString(o, CultureInfo.InvariantCulture); if (!string.IsNullOrWhiteSpace(s) && l.Count < 20) l.Add(s.Trim()); }
            return l;
        }

        Dictionary<string, object> SettingsDict()
        {
            return new Dictionary<string, object> { { "kind", Kind }, { "url", Url }, { "model", Model }, { "hasKey", !string.IsNullOrEmpty(keyProtected) },
                { "allowCloud", AllowCloud }, { "describe", Describe }, { "sendPictures", SendPictures }, { "summaries", Summaries },
                { "summaryMinutes", SummaryMinutes }, { "summaryChoices", new List<int>(SummaryChoices) }, { "summaryToWall", SummaryToWall }, { "hosts", Hosts } };
        }

        // ---- privacy guard: is the active model a cloud one? (the server's address is checked at most once a minute)
        string cloudUrl, cloudUrlReason; long cloudCheckedUtc;
        public string CloudReason()
        {
            if (!Configured) return null;
            long now = Crypto.NowMs();
            if (cloudUrl != Url || now - cloudCheckedUtc > 60000) { cloudUrlReason = LlmPrivacy.OffNetworkReason(Url); cloudUrl = Url; cloudCheckedUtc = now; }
            if (cloudUrlReason != null) return "the server is off this network: " + cloudUrlReason;
            var row = Db.AiModel(Url, Model);
            if (row != null && row["cloud"] != null && Convert.ToInt64(row["cloud"]) != 0) return (row["cloud_reason"] as string) ?? "a cloud model";
            return LlmPrivacy.ModelCloudReason(Model, null);
        }

        bool ModelVision()
        {
            var row = Db.AiModel(Url, Model);
            return row != null && row["vision"] != null && Convert.ToInt64(row["vision"]) != 0;
        }

        // null: go ahead (cloud says whether it leaves the network); else why the call is refused
        string Guard(out string cloud)
        {
            cloud = CloudReason();
            if (cloud != null && !AllowCloud) return "refused: " + cloud + ". An admin can allow models that send data off this network.";
            return null;
        }

        void NoteError(string e) { LastError = e; LastErrorUtc = Crypto.NowMs(); }

        ChatResult Call(List<object> messages, int maxTokens, int timeoutMs, string what)
        {
            string cloud;
            string refuse = Guard(out cloud);
            if (refuse != null) { Refused++; NoteError(refuse); return new ChatResult { Error = refuse }; }
            ChatResult r;
            lock (callGate)
            {
                if (cloud != null) host.Log("llm: sending " + what + " to " + Model + " at " + Url + ", which is off this network (" + cloud + "); allowed by the admin setting");
                Calls++;
                r = LlmClient.Chat(Kind, Url, Key, Model, messages, maxTokens, timeoutMs);
                LastCallUtc = Crypto.NowMs();
            }
            LastLatencyMs = r.LatencyMs;
            if (r.Error != null)
            {
                NoteError(r.Error);
                if (r.Error.StartsWith("HTTP")) Reachable = true;                 // it answered, with an error
                else if (!r.Error.StartsWith("timed out")) Reachable = false;     // no connection
                return r;
            }
            LastOkUtc = LastCallUtc; Reachable = true; ReachCheckedUtc = LastCallUtc;
            if (r.TokensPerSec > 0) { LastTps = r.TokensPerSec; LastTpsApprox = r.TokensApprox; }
            return r;
        }

        // ---- descriptions
        // EventHub.OnPublished: queue new Medium/High events; never blocks.
        public void OnEvent(AiEvent e, bool isNew)
        {
            if (!isNew || e.Severity == "low" || e.LogOnly || !Configured || !Describe) return;
            var job = new Job { E = e, Queued = Crypto.NowMs() };
            try
            {
                var pipe = host.PipeOf(e.CameraId);
                if (pipe != null)
                {
                    job.Live = pipe.Live();
                    job.Postures = pipe.Postures();   // body pose counts (Pose.cs); null when poses don't run there
                    if (SendPictures && ModelVision()) job.Bmp = pipe.SnapshotBmp();
                }
            }
            catch { }
            lock (jobs)
            {
                while (jobs.Count >= QueueMax) { jobs.Dequeue(); Dropped++; Fallbacks++; }
                jobs.Enqueue(job);
            }
        }

        const string DescribeSystem =
            "You write the text of a camera alert for safety volunteers at an event. The alert was raised by automatic " +
            "behaviour rules; it is a prompt for a person to look, not a finding. Write one or two short, plain sentences " +
            "(at most 45 words) saying what the alert is about, using only the facts given (and the picture, if there is one). " +
            "Never guess or mention anyone's identity, name, ethnicity, race, skin colour, age, gender, religion, health, " +
            "disability or intentions. Do not accuse anyone or say a crime happened. Do not invent details. Describe people " +
            "only by position, movement and clothing colour if a picture shows it. No lists, no markdown, no quotes.";

        void DescribeJob(Job j)
        {
            var e = j.E;
            if (Crypto.NowMs() - j.Queued > 5 * 60000) { Fallbacks++; return; }
            var facts = new StringBuilder();
            string alertDesc = null;
            foreach (var l in ProfileCatalog.Alerts.Values) foreach (var a in l) if (a.Key == e.Alert) alertDesc = a.Description;
            var prof = host.ProfileOf(e.CameraId);
            facts.Append("Alert: ").Append(e.Label).Append(" (").Append(EventHub.SeverityName(e.Severity)).Append(" severity)\n");
            if (alertDesc != null) facts.Append("Rule: ").Append(alertDesc).Append('\n');
            facts.Append("Camera: ").Append(host.CameraName(e.CameraId)).Append('\n');
            facts.Append("Area type: ").Append(prof.Profile == "restroom_area" ? "restroom area" : "event space").Append('\n');
            if (!string.IsNullOrEmpty(prof.SceneText)) facts.Append("Scene (from the admin): ").Append(Cut(prof.SceneText, 200)).Append('\n');
            if (!string.IsNullOrEmpty(e.Zone)) facts.Append("Zone: ").Append(e.Zone).Append('\n');
            facts.Append("Local time: ").Append(DateTimeOffset.FromUnixTimeMilliseconds(e.StartUtc).ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)).Append('\n');
            facts.Append("Duration so far: ").Append(Math.Round((e.EndUtc - e.StartUtc) / 1000.0)).Append(" s\n");
            facts.Append("Tracked objects in the alert: ").Append(e.TrackIds.Count).Append('\n');
            facts.Append("Rule confidence: ").Append(Math.Round(e.Score, 2).ToString(CultureInfo.InvariantCulture)).Append('\n');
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
                        else if (lab == "car" || lab == "truck" || lab == "bus" || lab == "motorcycle") vehicles++;
                    }
                speeds.Sort(); speeds.Reverse();
                facts.Append("People in view now: ").Append(people).Append('\n');
                if (vehicles > 0) facts.Append("Vehicles in view now: ").Append(vehicles).Append('\n');
                if (speeds.Count > 0)
                {
                    var top = speeds.GetRange(0, Math.Min(5, speeds.Count)).ConvertAll(x => Math.Round(x, 1).ToString(CultureInfo.InvariantCulture));
                    int running = speeds.FindAll(x => x >= 1.5).Count;
                    facts.Append("Fastest walking speeds (body heights per second; about 0.5-1 is walking, 1.5 or more is running): ").Append(string.Join(", ", top)).Append('\n');
                    facts.Append("People moving at running speed: ").Append(running).Append('\n');
                }
            }
            if (j.Postures != null) AppendPostures(facts, j.Postures, "now");
            bool picture = false;
            object content = "Facts about the alert:\n" + facts + "\nWrite the alert text.";
            if (j.Bmp != null)
            {
                var png = SmallPng.FromBmp(j.Bmp, PictureSide);
                if (png != null)
                {
                    picture = true;
                    content = new List<object> {
                        new Dictionary<string, object> { { "type", "text" }, { "text", "Facts about the alert:\n" + facts + "\nThe picture is the camera's view when the alert started. Write the alert text." } },
                        new Dictionary<string, object> { { "type", "image_url" }, { "image_url", new Dictionary<string, object> { { "url", "data:image/png;base64," + Convert.ToBase64String(png) } } } } };
                }
            }
            var msgs = new List<object> {
                new Dictionary<string, object> { { "role", "system" }, { "content", DescribeSystem } },
                new Dictionary<string, object> { { "role", "user" }, { "content", content } } };
            var r = Call(msgs, 120, DescribeTimeoutMs, "event " + e.Id + (picture ? " (facts and a picture)" : " (facts)"));
            if (r.Error != null) { Fallbacks++; host.Log("llm: no description for " + e.Id + ": " + r.Error); return; }
            string text = Clean(r.Text, 300);
            if (text.Length == 0) { Fallbacks++; return; }
            string cloud = CloudReason();
            var ai = new Dictionary<string, object> { { "description", text }, { "model", r.Model ?? Model }, { "server", Kind }, { "picture", picture },
                { "cloud", cloud != null }, { "latencyMs", r.LatencyMs }, { "utc", Crypto.NowMs() } };
            Db.SetEventAi(e.Id, Json.Serialize(ai));
            e.AiText = text;
            host.Events.Resend(e);
            Described++;
        }

        // one line, no markdown, at most max characters (cut at a sentence or word end)
        static string Clean(string s, int max)
        {
            s = (s ?? "").Replace("\r", " ").Replace("\n", " ").Replace("**", "").Replace("`", "").Replace("#", "").Trim().Trim('"', '\'', ' ');
            while (s.Contains("  ")) s = s.Replace("  ", " ");
            if (s.Length <= max) return s;
            string c = s.Substring(0, max);
            int dot = c.LastIndexOf(". ");
            if (dot > max / 2) return c.Substring(0, dot + 1);
            int sp = c.LastIndexOf(' ');
            return (sp > max / 2 ? c.Substring(0, sp) : c) + "...";
        }

        static string Cut(string s, int n) { return s == null || s.Length <= n ? s : s.Substring(0, n); }

        // ---- summaries
        long PeriodEnd(long now) { long p = SummaryMinutes * 60000L; return now / p * p; }

        public long NextSummaryUtc
        {
            get
            {
                long last; long.TryParse(Db.Get("llm.lastSummaryEnd") ?? "0", out last);
                long p = SummaryMinutes * 60000L, next = PeriodEnd(Crypto.NowMs()) + p;
                long due = PeriodEnd(Crypto.NowMs());
                return due > last ? due : next;
            }
        }

        void SummaryTick(long now)
        {
            if (!Configured || !Summaries) return;
            long end = PeriodEnd(now - 5000);   // 5 s grace after the boundary
            long last; long.TryParse(Db.Get("llm.lastSummaryEnd") ?? "0", out last);
            if (end <= last) return;
            Db.Set("llm.lastSummaryEnd", end.ToString(CultureInfo.InvariantCulture));
            Summarize(end - SummaryMinutes * 60000L, end);
        }

        // Summarise [from, to). Returns the stored summary, or null when nothing happened.
        public Dictionary<string, object> Summarize(long from, long to)
        {
            var evs = Db.EventsBetween(from, to);
            if (evs.Count == 0) return null;
            long len = to - from;
            var prev = Db.EventsBetween(from - len, from);
            var byAlert = Count(evs, "label"); var byCam = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var bySev = new Dictionary<string, int> { { "high", 0 }, { "medium", 0 }, { "low", 0 } };
            var review = Count(evs, "review_state");
            string busiest = null; var camCount = new Dictionary<string, int>();
            foreach (var e in evs)
            {
                string cid = e["camera_id"] as string ?? "?";
                string cn = host.CameraName(cid);
                byCam[cn] = byCam.TryGetValue(cn, out var n) ? n + 1 : 1;
                camCount[cid] = camCount.TryGetValue(cid, out var m) ? m + 1 : 1;
                if (busiest == null || camCount[cid] > camCount[busiest]) busiest = cid;
                string sv = e["severity"] as string ?? "low"; if (bySev.ContainsKey(sv)) bySev[sv]++;
            }
            var prevByAlert = Count(prev, "label");
            int minutes = (int)Math.Round(len / 60000.0);
            var f = new StringBuilder();
            Func<long, string> hm = ms => DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
            f.Append("Period: ").Append(hm(from)).Append(" to ").Append(hm(to)).Append(" local time (").Append(minutes).Append(" minutes)\n");
            f.Append("Events: ").Append(evs.Count).Append(" (High ").Append(bySev["high"]).Append(", Medium ").Append(bySev["medium"]).Append(", Low ").Append(bySev["low"]).Append(")\n");
            f.Append("By alert: ").Append(Join(byAlert)).Append('\n');
            f.Append("By camera: ").Append(Join(byCam)).Append('\n');
            f.Append("Previous ").Append(minutes).Append(" minutes: ").Append(prev.Count).Append(" events").Append(prev.Count > 0 ? " (" + Join(prevByAlert) + ")" : "").Append('\n');
            var reviewText = new Dictionary<string, int>();
            foreach (var kv in review) reviewText[kv.Key == "new" ? "not yet reviewed" : kv.Key] = kv.Value;
            f.Append("Operator review: ").Append(Join(reviewText)).Append('\n');
            int shown = 0;
            foreach (var e in evs)
            {
                if ((e["severity"] as string) != "high" || shown >= 8) continue;
                shown++;
                string desc = null;
                try { if (e["ai_json"] is string aj && aj.Length > 0) desc = AddonServer.Str(Json.Deserialize<Dictionary<string, object>>(aj), "description"); } catch { }
                f.Append("High event: ").Append(hm(Convert.ToInt64(e["start_utc"]))).Append(", ").Append(host.CameraName(e["camera_id"] as string)).Append(", ").Append(e["label"])
                 .Append(string.IsNullOrEmpty(e["zone"] as string) ? "" : " in " + e["zone"]).Append(desc != null ? ": " + desc : "").Append('\n');
            }
            // body postures per camera over the period (Pose.cs keeps 3 hours of counts in memory)
            if (host.Poses != null && host.Poses.Available)
                foreach (var c in host.AnalysedCameras())
                {
                    string cid = AddonServer.Str(c as Dictionary<string, object>, "id");
                    var pc = cid == null ? null : host.Poses.PeriodPostures(cid, from, to);
                    if (pc == null) continue;
                    f.Append("Body postures on ").Append(host.CameraName(cid)).Append(" in the period (different tracked people): ")
                     .Append(PostureText(pc)).Append('\n');
                }
            string facts = f.ToString();
            var msgs = new List<object> {
                new Dictionary<string, object> { { "role", "system" }, { "content",
                    "You write short situational summaries for the safety coordinator of an event, from the alerts that automatic camera " +
                    "behaviour rules raised in one period. Write 3 to 5 plain sentences (at most 110 words): what happened overall, the " +
                    "cameras and alert types that stood out, any High alerts, and whether activity rose or fell compared with the previous " +
                    "period. Alerts are prompts for people to review, not findings. Use only the facts given. Never guess anyone's identity, " +
                    "ethnicity, age, gender or intentions. No lists, no markdown." } },
                new Dictionary<string, object> { { "role", "user" }, { "content", facts + "\nWrite the summary." } } };
            var r = Call(msgs, 260, SummaryTimeoutMs, "a summary of " + evs.Count + " events");
            string text, err = null;
            if (r.Error == null && !string.IsNullOrWhiteSpace(r.Text)) text = Clean(r.Text, 1200);
            else
            {
                err = r.Error ?? "empty answer";
                text = evs.Count + " events from " + hm(from) + " to " + hm(to) + " (High " + bySev["high"] + ", Medium " + bySev["medium"] + ", Low " + bySev["low"] + "): " +
                       Join(byAlert) + ". Cameras: " + Join(byCam) + ". Previous period: " + prev.Count + " events. (Facts only: the language model was not used - " + err + ")";
            }
            var ids = new List<string>(); foreach (var e in evs) ids.Add(e["id"] as string);
            var s = new Dictionary<string, object> {
                { "id", "sum-" + to.ToString(CultureInfo.InvariantCulture) + "-" + minutes }, { "startUtc", from }, { "endUtc", to }, { "minutes", minutes }, { "text", text },
                { "eventIds", string.Join(",", ids) },
                { "counts", Json.Serialize(new Dictionary<string, object> { { "total", evs.Count }, { "severity", bySev }, { "alerts", byAlert }, { "cameras", byCam }, { "previous", prev.Count } }) },
                { "model", err == null ? (r.Model ?? Model) : null }, { "latencyMs", r.LatencyMs }, { "error", err } };
            Db.SaveSummary(s);
            SummariesMade++;
            host.Log("llm: summary " + hm(from) + "-" + hm(to) + ": " + evs.Count + " events" + (err == null ? ", " + r.LatencyMs + " ms" : ", facts only (" + err + ")"));
            if (SummaryToWall && busiest != null && host.S.Peers.CamWall() != null)
            {
                var ev = new Dictionary<string, object> { { "camera", busiest }, { "label", "Summary " + hm(from) + "-" + hm(to) }, { "severity", "Low" }, { "utc", to },
                    { "id", s["id"] }, { "icon", "info" }, { "text", Clean(text, 290) }, { "logOnly", true } };
                var pr = host.S.CamWall.PostEvents(new List<object> { ev });
                if (!pr.Ok) host.Log("llm: summary to CamWall: " + (pr.Error ?? "HTTP " + pr.Status));
            }
            return s;
        }

        // Posture counts from the pose model as plain facts: how many people, never who or where exactly.
        static string PostureText(Dictionary<string, object> pc)
        {
            return "with a readable body pose " + pc["posed"] + ", lying down " + pc["lying"] + ", crouching, kneeling or sitting low " + pc["low"] +
                   ", arms raised above the head " + pc["armsUp"];
        }

        static void AppendPostures(StringBuilder facts, Dictionary<string, object> pc, string when)
        {
            facts.Append("People with a readable body pose ").Append(when).Append(": ").Append(pc["posed"]).Append('\n');
            if (Convert.ToInt32(pc["posed"]) == 0) return;
            facts.Append("People lying down: ").Append(pc["lying"]).Append('\n');
            facts.Append("People crouching, kneeling or sitting low: ").Append(pc["low"]).Append('\n');
            facts.Append("People with arms raised above the head: ").Append(pc["armsUp"]).Append('\n');
        }

        static Dictionary<string, int> Count(List<Dictionary<string, object>> evs, string key)
        {
            var d = new Dictionary<string, int>();
            foreach (var e in evs) { string k = e[key] as string ?? "?"; d[k] = d.TryGetValue(k, out var n) ? n + 1 : 1; }
            return d;
        }

        static string Join(IEnumerable<KeyValuePair<string, int>> d)
        {
            var l = new List<KeyValuePair<string, int>>(d);
            l.Sort((a, b) => b.Value != a.Value ? b.Value.CompareTo(a.Value) : string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase));
            var parts = new List<string>(); foreach (var kv in l) parts.Add(kv.Key + " " + kv.Value);
            return parts.Count == 0 ? "none" : string.Join(", ", parts);
        }

        // summaries to the NVR: {summaries:[{id, level, startUtc, endUtc, text, eventIds:[...], model}]}
        void DeliverSummaries()
        {
            var nvr = host.S.Peers.OfKind("nvr");
            if (nvr == null) return;
            var rows = Db.UnsentSummaries(20);
            if (rows.Count == 0) return;
            var list = new List<object>(); var ids = new List<string>();
            foreach (var r in rows)
            {
                var ev = new List<object>(); string es = r["event_ids"] as string;
                if (!string.IsNullOrEmpty(es)) foreach (var x in es.Split(',')) ev.Add(x);
                list.Add(new Dictionary<string, object> { { "id", r["id"] }, { "level", r["minutes"] + "min" }, { "startUtc", r["start_utc"] }, { "endUtc", r["end_utc"] },
                    { "text", r["text"] }, { "eventIds", ev }, { "model", r["model"] } });
                ids.Add(r["id"] as string);
            }
            var res = Svc.Call(nvr, host.S.Peers.MyId, "POST", "/api/svc/summaries", new Dictionary<string, object> { { "summaries", list } }, 15000);
            if (res.Ok) Db.MarkSummariesSent(ids);
            else nvrSummaryError = res.Error ?? ("HTTP " + res.Status);
        }
        string nvrSummaryError = "";

        // ---- the worker: summaries when due, NVR delivery, then descriptions (one call at a time, at most one every 2 s)
        void Loop()
        {
            long lastDeliver = 0, lastReach = 0;
            while (running)
            {
                Thread.Sleep(500);
                try
                {
                    long now = Crypto.NowMs();
                    SummaryTick(now);
                    if (now - lastDeliver > 15000) { lastDeliver = now; DeliverSummaries(); }
                    if (Configured && now - lastReach > 60000 && now - LastCallUtc > 60000) { lastReach = now; CheckReach(); }
                    if (now - LastCallUtc < MinGapMs) continue;
                    Job j = null;
                    lock (jobs) if (jobs.Count > 0) j = jobs.Dequeue();
                    if (j != null) DescribeJob(j);
                }
                catch (Exception e) { host.Log("llm: " + e.Message); }
            }
        }

        // reachable? a GET /v1/models (no model is loaded by it)
        void CheckReach()
        {
            string err; bool ok = LlmClient.Ping(Url, Key, 4000, out err);
            Reachable = ok; ReachError = ok ? null : err; ReachCheckedUtc = Crypto.NowMs();
        }

        public Dictionary<string, object> Status()
        {
            string cloud = Configured ? CloudReason() : null;
            return new Dictionary<string, object> {
                { "configured", Configured }, { "kind", Kind }, { "url", Url }, { "model", Model }, { "reachable", Reachable }, { "reachError", ReachError },
                { "reachCheckedUtc", ReachCheckedUtc }, { "cloud", cloud != null }, { "cloudReason", cloud }, { "refusing", cloud != null && !AllowCloud },
                { "vision", Configured && ModelVision() }, { "lastCallUtc", LastCallUtc }, { "lastOkUtc", LastOkUtc }, { "lastLatencyMs", LastLatencyMs },
                { "tokensPerSec", LastTps }, { "tokensApprox", LastTpsApprox }, { "queue", QueueLength }, { "calls", Calls }, { "described", Described },
                { "fallbacks", Fallbacks }, { "refused", Refused }, { "dropped", Dropped }, { "summaries", SummariesMade }, { "lastError", LastError },
                { "lastErrorUtc", LastErrorUtc }, { "nextSummaryUtc", Configured && Summaries ? NextSummaryUtc : 0 }, { "nvrSummaryError", nvrSummaryError } };
        }

        // ---- web API
        public bool Route(WebContext ctx, Session s, string path, bool post)
        {
            var S = host.S;
            if (path == "/api/llm/summaries")
            {
                int limit; if (!int.TryParse(ctx.Request.QueryString["limit"] ?? "20", out limit)) limit = 20;
                var st = new Dictionary<string, object> { { "configured", Configured }, { "summaries", Summaries }, { "minutes", SummaryMinutes },
                    { "nextSummaryUtc", Configured && Summaries ? NextSummaryUtc : 0 } };
                S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "status", st }, { "summaries", Db.Summaries(Math.Max(1, Math.Min(200, limit))) } });
                return true;
            }
            if (!s.Admin) { S.WriteJson(ctx, 403, AddonServer.Err("Only an admin sets up the language model.")); return true; }
            switch (path)
            {
                case "/api/llm":
                    if (post)
                    {
                        string err = SaveSettings(S.Parse(S.ReadBody(ctx)), s.User);
                        if (err != null) { S.WriteJson(ctx, 400, AddonServer.Err(err)); return true; }
                    }
                    S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "settings", SettingsDict() }, { "status", Status() },
                        { "models", Db.AiModels(Url) }, { "recent", Db.Summaries(10) } });
                    return true;
                case "/api/llm/find":
                    {
                        var b = S.Parse(S.ReadBody(ctx));
                        if (b.ContainsKey("hosts")) { Hosts = Strings(b, "hosts"); Save(); }
                        var found = LlmClient.Find(Hosts, 1500);
                        var l = new List<object>();
                        foreach (var sv in found) { if (sv.Ok) Db.SaveAiModels(sv.Url, sv.Kind, sv.Models); l.Add(sv.ToDict()); }
                        S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "servers", l }, { "hosts", Hosts }, { "ports", new List<int>(LlmClient.DefaultPorts) } });
                        return true;
                    }
                case "/api/llm/probe":
                    {
                        var b = S.Parse(S.ReadBody(ctx));
                        string url = LlmClient.BaseUrl(AddonServer.Str(b, "url"));
                        if (url.Length == 0) { S.WriteJson(ctx, 400, AddonServer.Err("Enter the server's address.")); return true; }
                        string key = AddonServer.Str(b, "apiKey");
                        if (string.IsNullOrEmpty(key) && url == Url) key = Key;
                        var sv = LlmClient.Probe(AddonServer.Str(b, "kind") ?? "auto", url, key, 6000);
                        if (sv.Ok) Db.SaveAiModels(sv.Url, sv.Kind, sv.Models);
                        S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "server", sv.ToDict() } });
                        return true;
                    }
                case "/api/llm/test":
                    {
                        if (!Configured) { S.WriteJson(ctx, 400, AddonServer.Err("Choose a server and a model first.")); return true; }
                        var r = Call(new List<object> { new Dictionary<string, object> { { "role", "user" }, { "content", "Reply with the single word OK." } } }, 10, 60000, "a test message");
                        S.Json200(ctx, new Dictionary<string, object> { { "ok", r.Error == null }, { "error", r.Error }, { "text", r.Text }, { "latencyMs", r.LatencyMs },
                            { "tokensPerSec", r.TokensPerSec }, { "model", r.Model }, { "status", Status() } });
                        return true;
                    }
                case "/api/llm/summarize":
                    {
                        if (!Configured) { S.WriteJson(ctx, 400, AddonServer.Err("Choose a server and a model first.")); return true; }
                        var b = S.Parse(S.ReadBody(ctx));
                        int m; if (!int.TryParse(AddonServer.Str(b, "minutes"), out m) || m < 1 || m > 24 * 60) m = SummaryMinutes;
                        long to = Crypto.NowMs();
                        var sum = Summarize(to - m * 60000L, to);
                        S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "summary", sum }, { "note", sum == null ? "No events in the last " + m + " minutes: nothing to summarise." : null } });
                        return true;
                    }
            }
            S.WriteJson(ctx, 404, AddonServer.Err("unknown: " + path));
            return true;
        }

        string SaveSettings(Dictionary<string, object> b, string user)
        {
            string kind = AddonServer.Str(b, "kind") ?? Kind;
            string url = b.ContainsKey("url") ? LlmClient.BaseUrl(AddonServer.Str(b, "url")) : Url;
            string model = (AddonServer.Str(b, "model") ?? Model).Trim();
            if (url.Length > 0 && Array.IndexOf(Kinds, kind) < 0) return "Choose the kind of server: Strata, LM Studio, Ollama or OpenAI-compatible.";
            Uri u;
            if (url.Length > 0 && (!Uri.TryCreate(url, UriKind.Absolute, out u) || (u.Scheme != "http" && u.Scheme != "https"))) return "The address must start with http:// or https://.";
            int m = SummaryMinutes;
            if (b.ContainsKey("summaryMinutes") && (!int.TryParse(AddonServer.Str(b, "summaryMinutes"), out m) || Array.IndexOf(SummaryChoices, m) < 0)) return "Summaries every 5, 10, 15, 30 or 60 minutes.";
            bool wasAllow = AllowCloud;
            if (url != Url && !b.ContainsKey("apiKey")) keyProtected = null;   // a key belongs to its server
            Kind = kind; Url = url; Model = model;
            string key = AddonServer.Str(b, "apiKey");
            if (!string.IsNullOrEmpty(key)) keyProtected = Secrets.Protect(key.Trim());
            if (B(b, "clearKey", false)) keyProtected = null;
            AllowCloud = B(b, "allowCloud", AllowCloud); Describe = B(b, "describe", Describe); SendPictures = B(b, "sendPictures", SendPictures);
            Summaries = B(b, "summaries", Summaries); SummaryToWall = B(b, "summaryToWall", SummaryToWall);
            if (m != SummaryMinutes) { SummaryMinutes = m; Db.Set("llm.lastSummaryEnd", PeriodEnd(Crypto.NowMs()).ToString(CultureInfo.InvariantCulture)); }
            if (b.ContainsKey("hosts")) Hosts = Strings(b, "hosts");
            Save();
            Reachable = null; LastError = "";
            host.Log("llm settings saved by " + user + ": " + (Configured ? Kind + " " + Url + " model " + Model : "no model") +
                     ", descriptions " + (Describe ? "on" : "off") + ", pictures " + (SendPictures ? "on" : "off") + ", summaries " + (Summaries ? "every " + SummaryMinutes + " min" : "off") +
                     ", cloud models " + (AllowCloud ? "ALLOWED" : "refused"));
            if (AllowCloud && !wasAllow) host.Log("llm: " + user + " allowed models that send camera event text (and pictures, if enabled) off this network");
            if (Configured)
                new Thread(() => { try { var sv = LlmClient.Probe(Kind, Url, Key, 6000); if (sv.Ok) Db.SaveAiModels(sv.Url, sv.Kind, sv.Models); CheckReach(); } catch { } }) { IsBackground = true }.Start();
            return null;
        }
    }
}
