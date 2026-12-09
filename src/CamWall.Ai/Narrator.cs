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
    public partial class Narrator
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
                DoubleCheck = B(d, "doubleCheck", true); DrawBoxes = B(d, "drawBoxes", true);
                int m; if (int.TryParse(AddonServer.Str(d, "summaryMinutes"), out m) && Array.IndexOf(SummaryChoices, m) >= 0) SummaryMinutes = m;
                Hosts = Strings(d, "hosts");
            }
            catch (Exception e) { host.Log("llm settings: " + e.Message); }
        }

        void Save()
        {
            Db.Set("llm", Json.Serialize(new Dictionary<string, object> {
                { "kind", Kind }, { "url", Url }, { "model", Model }, { "apiKey", keyProtected }, { "allowCloud", AllowCloud }, { "describe", Describe },
                { "sendPictures", SendPictures }, { "summaries", Summaries }, { "summaryMinutes", SummaryMinutes }, { "summaryToWall", SummaryToWall }, { "hosts", Hosts },
                { "doubleCheck", DoubleCheck }, { "drawBoxes", DrawBoxes } }));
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
                { "summaryMinutes", SummaryMinutes }, { "summaryChoices", new List<int>(SummaryChoices) }, { "summaryToWall", SummaryToWall }, { "hosts", Hosts },
                { "doubleCheck", DoubleCheck }, { "drawBoxes", DrawBoxes } };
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

        // waitMs: how long to wait for another call to finish first (-1: as long as it takes)
        ChatResult Call(List<object> messages, int maxTokens, int timeoutMs, string what, int waitMs = -1)
        {
            if (!Configured) return new ChatResult { Error = "no language model is set up in CamWall AI" };
            string cloud;
            string refuse = Guard(out cloud);
            if (refuse != null) { Refused++; NoteError(refuse); return new ChatResult { Error = refuse }; }
            ChatResult r;
            if (!Monitor.TryEnter(callGate, waitMs)) return new ChatResult { Error = "busy: another call to the model did not finish in time" };
            try
            {
                if (cloud != null) host.Log("llm: sending " + what + " to " + Model + " at " + Url + ", which is off this network (" + cloud + "); allowed by the admin setting");
                Calls++;
                r = LlmClient.Chat(Kind, Url, Key, Model, messages, maxTokens, timeoutMs);
                LastCallUtc = Crypto.NowMs();
            }
            finally { Monitor.Exit(callGate); }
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
            if (!isNew || e.Severity == "low" || e.LogOnly || !Configured) return;
            if (!Describe && !(DoubleCheck && e.Severity == "high")) return;
            var job = new Job { E = e, Queued = Crypto.NowMs() };
            // pictures before, during and after the event (EventMedia.cs); described once they are in (NarratorMedia.cs)
            try { if (host.Media != null && WantsMedia) host.Media.Begin(e, Tier(Caps()) == "video"); } catch (Exception x) { host.Log("llm: media: " + x.Message); }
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
            var made = Summarize(end - SummaryMinutes * 60000L, end);
            if (made != null && made["latencyMs"] is long lat && lat > SummaryMinutes * 60000L / 2) SlowSummaryUtc = Crypto.NowMs();
            RollupTick(end);   // hourly roll-up at each full hour (NarratorSummaries.cs)
        }

        // the model took more than half the period for a periodic summary: the settings page warns (until a faster one)
        public long SlowSummaryUtc;

        // Summarise [from, to) from its events. level: period | hour | request (ai_summaries.level). A period without
        // events gets a one-line "No activity" entry without calling the model. Events are cited as [<event id>].
        // timeoutMs under 10 s: facts only (a shift summary running out of time).
        public Dictionary<string, object> Summarize(long from, long to, string level = "period", int timeoutMs = SummaryTimeoutMs, TimeZoneInfo tz = null)
        {
            var evs = Db.EventsBetween(from, to);
            long len = to - from;
            Func<long, string> hm = ms => TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime, tz ?? TimeZoneInfo.Local).ToString("HH:mm", CultureInfo.InvariantCulture);
            string sid = (level == "period" ? "sum-" : level + "-") + to.ToString(CultureInfo.InvariantCulture) + "-" + (int)Math.Round(len / 60000.0);
            if (evs.Count == 0)
            {
                var s0 = new Dictionary<string, object> {
                    { "id", sid }, { "startUtc", from }, { "endUtc", to }, { "minutes", (int)Math.Round(len / 60000.0) }, { "text", "No activity from " + hm(from) + " to " + hm(to) + "." },
                    { "eventIds", "" }, { "counts", Json.Serialize(new Dictionary<string, object> { { "total", 0 } }) }, { "model", null }, { "latencyMs", 0L }, { "error", null } };
                Db.SaveSummary(s0); Db.SetSummaryLevel(sid, level);
                return s0;
            }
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
            f.Append("Period: ").Append(hm(from)).Append(" to ").Append(hm(to)).Append(" local time (").Append(minutes).Append(" minutes)\n");
            f.Append("Events: ").Append(evs.Count).Append(" (High ").Append(bySev["high"]).Append(", Medium ").Append(bySev["medium"]).Append(", Low ").Append(bySev["low"]).Append(")\n");
            f.Append("By alert: ").Append(Join(byAlert)).Append('\n');
            f.Append("By camera: ").Append(Join(byCam)).Append('\n');
            f.Append("Previous ").Append(minutes).Append(" minutes: ").Append(prev.Count).Append(" events").Append(prev.Count > 0 ? " (" + Join(prevByAlert) + ")" : "").Append('\n');
            var reviewText = new Dictionary<string, int>();
            foreach (var kv in review) reviewText[kv.Key == "new" ? "not yet reviewed" : kv.Key] = kv.Value;
            f.Append("Operator review: ").Append(Join(reviewText)).Append('\n');
            // the events, most important first (at most 30), each with a reference the summary cites
            var cite = new Cite();
            var ranked = new List<Dictionary<string, object>>(evs);
            Func<Dictionary<string, object>, int> rank = e => (e["severity"] as string) == "high" ? 0 : (e["severity"] as string) == "medium" ? 1 : 2;
            ranked.Sort((a, b) => rank(a) != rank(b) ? rank(a).CompareTo(rank(b)) : Convert.ToInt64(a["start_utc"]).CompareTo(Convert.ToInt64(b["start_utc"])));
            if (ranked.Count > 30) ranked = ranked.GetRange(0, 30);
            ranked.Sort((a, b) => Convert.ToInt64(a["start_utc"]).CompareTo(Convert.ToInt64(b["start_utc"])));
            foreach (var e in ranked)
            {
                string desc = null, check = null;
                try
                {
                    if (e["ai_json"] is string aj && aj.Length > 0)
                    {
                        var ai = Json.Deserialize<Dictionary<string, object>>(aj);
                        desc = AddonServer.Str(ai, "description");
                        object ck; if (ai.TryGetValue("check", out ck)) check = AddonServer.Str(ck as Dictionary<string, object>, "answer");
                    }
                }
                catch { }
                f.Append("[").Append(cite.Ref(e["id"] as string)).Append("] ").Append(hm(Convert.ToInt64(e["start_utc"]))).Append(", ").Append(EventHub.SeverityName(e["severity"] as string))
                 .Append(", ").Append(host.CameraName(e["camera_id"] as string)).Append(", ").Append(e["label"])
                 .Append(string.IsNullOrEmpty(e["zone"] as string) ? "" : " in " + e["zone"]).Append((e["review_state"] as string) == "new" ? "" : ", reviewed: " + e["review_state"])
                 .Append(desc != null ? ": " + desc : "").Append(check != null ? " (AI double check: " + check + ")" : "").Append('\n');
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
                    "period. Cite the events you mention by their reference in square brackets, e.g. [E2]. " +
                    "Alerts are prompts for people to review, not findings. Use only the facts given. Never guess anyone's identity, " +
                    "ethnicity, age, gender or intentions. No lists, no markdown." } },
                new Dictionary<string, object> { { "role", "user" }, { "content", facts + "\nWrite the summary." } } };
            var r = timeoutMs >= 10000 ? Call(msgs, 320, timeoutMs, "a summary of " + evs.Count + " events", timeoutMs) : new ChatResult { Error = "no time left" };
            string text, err = null;
            if (r.Error == null && !string.IsNullOrWhiteSpace(r.Text)) text = cite.FromModel(Clean(r.Text, 1200));
            else
            {
                err = r.Error ?? "empty answer";
                text = evs.Count + " events from " + hm(from) + " to " + hm(to) + " (High " + bySev["high"] + ", Medium " + bySev["medium"] + ", Low " + bySev["low"] + "): " +
                       Join(byAlert) + ". Cameras: " + Join(byCam) + ". Previous period: " + prev.Count + " events." +
                       (bySev["high"] > 0 ? " High: " + string.Join(" ", evs.FindAll(e => (e["severity"] as string) == "high").ConvertAll(e => "[" + e["id"] + "]")) + "." : "") +
                       " (Facts only: the language model was not used - " + err + ")";
            }
            var ids = new List<string>(); foreach (var e in evs) ids.Add(e["id"] as string);
            var s = new Dictionary<string, object> {
                { "id", sid }, { "startUtc", from }, { "endUtc", to }, { "minutes", minutes }, { "text", text },
                { "eventIds", string.Join(",", ids) },
                { "counts", Json.Serialize(new Dictionary<string, object> { { "total", evs.Count }, { "severity", bySev }, { "alerts", byAlert }, { "cameras", byCam }, { "previous", prev.Count } }) },
                { "model", err == null ? (r.Model ?? Model) : null }, { "latencyMs", r.LatencyMs }, { "error", err } };
            Db.SaveSummary(s);
            Db.SetSummaryLevel(sid, level);
            SummariesMade++;
            host.Log("llm: summary " + hm(from) + "-" + hm(to) + ": " + evs.Count + " events" + (err == null ? ", " + r.LatencyMs + " ms" : ", facts only (" + err + ")"));
            if (level == "period" && SummaryToWall && busiest != null && host.S.Peers.CamWall() != null)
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
                string lv = r.ContainsKey("level") ? r["level"] as string : null;
                list.Add(new Dictionary<string, object> { { "id", r["id"] }, { "level", lv == "hour" ? "hourly" : lv == "request" ? "request" : lv == "shift" ? "shift" : r["minutes"] + "min" }, { "startUtc", r["start_utc"] }, { "endUtc", r["end_utc"] },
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
                    Job j = NextReady(now);
                    if (j != null) DescribeEvent(j);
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
                { "lastErrorUtc", LastErrorUtc }, { "nextSummaryUtc", Configured && Summaries ? NextSummaryUtc : 0 }, { "nvrSummaryError", nvrSummaryError },
                { "slowSummary", SlowSummaryUtc > 0 && Crypto.NowMs() - SlowSummaryUtc < 6 * 3600000L }, { "slowSummaryUtc", SlowSummaryUtc },
                { "checks", checks }, { "checkFails", checkFails }, { "mediaFrames", host.Media == null ? 0 : host.Media.Buffered }, { "caps", Configured ? CapsDict() : null } };
        }

        // For GET /api/svc/health (the NVR's preflight): the model chosen for this deployment and what it can take.
        public Dictionary<string, object> HealthInfo()
        {
            var c = Configured ? Caps() : null;
            return new Dictionary<string, object> { { "configured", Configured }, { "kind", Kind }, { "url", Url }, { "model", Model }, { "reachable", Reachable },
                { "capabilities", c == null ? null : new Dictionary<string, object> { { "acceptsVideo", c.Video }, { "maxImages", c.MaxImages }, { "contextLength", c.ContextLen },
                    { "avgSeconds", c.AvgSec }, { "checked", c.Checked }, { "checkedUtc", c.CheckedUtc } } } };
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
                        // then the capability check (pictures, several pictures, video), stored for this model
                        var caps = r.Error == null ? CheckCaps() : null;
                        S.Json200(ctx, new Dictionary<string, object> { { "ok", r.Error == null }, { "error", r.Error }, { "text", r.Text }, { "latencyMs", r.LatencyMs },
                            { "tokensPerSec", r.TokensPerSec }, { "model", r.Model }, { "check", caps }, { "status", Status() } });
                        return true;
                    }
                case "/api/llm/summarize":
                    {
                        if (!Configured) { S.WriteJson(ctx, 400, AddonServer.Err("Choose a server and a model first.")); return true; }
                        var b = S.Parse(S.ReadBody(ctx));
                        int m; if (!int.TryParse(AddonServer.Str(b, "minutes"), out m) || m < 1 || m > 24 * 60) m = SummaryMinutes;
                        var sum = SummarizeLast(m);
                        S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "summary", sum } });
                        return true;
                    }
                case "/api/llm/caps": return CapsRoute(ctx, post);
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
            DoubleCheck = B(b, "doubleCheck", DoubleCheck); DrawBoxes = B(b, "drawBoxes", DrawBoxes); wantsMediaUtc = 0;
            if (m != SummaryMinutes) { SummaryMinutes = m; Db.Set("llm.lastSummaryEnd", PeriodEnd(Crypto.NowMs()).ToString(CultureInfo.InvariantCulture)); }
            if (b.ContainsKey("hosts")) Hosts = Strings(b, "hosts");
            Save();
            Reachable = null; LastError = "";
            host.Log("llm settings saved by " + user + ": " + (Configured ? Kind + " " + Url + " model " + Model : "no model") +
                     ", descriptions " + (Describe ? "on" : "off") + ", pictures " + (SendPictures ? "on" : "off") + ", summaries " + (Summaries ? "every " + SummaryMinutes + " min" : "off") +
                     ", cloud models " + (AllowCloud ? "ALLOWED" : "refused"));
            if (AllowCloud && !wasAllow) host.Log("llm: " + user + " allowed models that send camera event text (and pictures, if enabled) off this network");
            if (Configured)
                new Thread(() => { try { var sv = LlmClient.Probe(Kind, Url, Key, 6000); if (sv.Ok) Db.SaveAiModels(sv.Url, sv.Kind, sv.Models); CheckReach(); CheckCaps(); } catch { } }) { IsBackground = true }.Start();   // capability check on save (LlmCaps.cs)
            return null;
        }
    }
}
