// CamWall AI - summaries above the periodic level, and questions about a deployment.
//
// Levels (ai_summaries.level; each level reads only the level below it, so a small local model can summarise a
// 12-hour deployment):
//   period   every 5, 10, 15, 30 or 60 minutes from the events (Narrator.Summarize). A period with no events gets a
//            one-line "No activity" entry without calling the model.
//   hour     when the period is shorter than an hour, at each full hour the hour's period summaries are rolled up into
//            one hourly summary (Rollup). Missing hours are built on request.
//   shift    on request and at the NVR's close-out (POST /api/svc/shift-summary), from the hourly summaries.
//   request  "Summarise the last N minutes" (from events up to 60 minutes, from hourly roll-ups beyond).
// Citations: every summary cites its events as [<event id>] (ai-<camera>-<utc>-<tag>), so each statement links to the
// event and its clip. The model never sees the long ids: each prompt numbers what it cites ([E1], [E2]...) and the
// answer's references are mapped back (Cite); references the prompt didn't give are dropped.
//
// Shift summary contract (signed; the NVR calls it at close-out and waits; answered within 5 minutes, falling back to
// facts-only text for any part the model could not finish in time):
//   POST /api/svc/shift-summary {deployment, name, fromUtc, toUtc, tz}
//     -> {ok, text, eventIds:[...], hourly:[{fromUtc, toUtc, text}]}
//   fromUtc/toUtc: UTC ms (or ISO 8601) on the caller's clock; answered on the caller's clock too. tz: the deployment's
//   time zone (IANA or Windows id) for the hour boundaries and local times in the text; this computer's zone when
//   unknown.
// Questions (any signed-in user on the AI's pages; signed peers through POST /api/svc/ask):
//   POST /api/assist/ask {question, tz?} -> {ok, answer, fromUtc, toUtc, events:[{id, ...}], cited:[ids], model, note}
//   The question's time window ("after 21:00", "between 20:00 and 22:00", "last 30 minutes", "today", "yesterday"),
//   cameras, zones, area types and alert kinds are read from its words; the matching events and summaries go to the
//   model, which answers citing them.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace CamWall.Ai
{
    // Short references for the model, mapped back to event ids.
    public class Cite
    {
        readonly Dictionary<string, string> toId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> toRef = new Dictionary<string, string>();
        readonly string prefix;
        public Cite(string prefix = "E") { this.prefix = prefix; }

        public string Ref(string eventId)
        {
            string r;
            if (!toRef.TryGetValue(eventId, out r)) { r = prefix + (toRef.Count + 1); toRef[eventId] = r; toId[r] = eventId; }
            return r;
        }

        static readonly Regex IdTag = new Regex(@"\[(ai-[^\]\s,;]+)\]");
        static readonly Regex Bracket = new Regex(@"[\[(]([^\])\[(]{1,80})[\])]");

        // [ai-...] in a lower level's text -> [E3] for the prompt
        public string ToModel(string text) { return IdTag.Replace(text ?? "", m => "[" + Ref(m.Groups[1].Value) + "]"); }

        // [E3], [E3, E5], (E3) in the answer -> [id] [id]; unknown references are dropped
        public string FromModel(string text)
        {
            string s = Bracket.Replace(text ?? "", m =>
            {
                var toks = m.Groups[1].Value.Split(new[] { ',', ';', ' ', '&' }, StringSplitOptions.RemoveEmptyEntries);
                var ids = new List<string>(); bool allRefs = true;
                foreach (var t in toks)
                {
                    string k = t.Trim().TrimEnd('.');
                    if (k.Equals("and", StringComparison.OrdinalIgnoreCase)) continue;
                    string id;
                    if (toId.TryGetValue(k, out id)) ids.Add("[" + id + "]");
                    else if (Regex.IsMatch(k, "^" + prefix + @"\d+$", RegexOptions.IgnoreCase)) continue;   // a reference we never gave
                    else allRefs = false;
                }
                if (!allRefs) return m.Value;
                return string.Join(" ", ids);
            });
            while (s.Contains("  ")) s = s.Replace("  ", " ");
            return s.Replace(" .", ".").Replace(" ,", ",").Trim();
        }

        public static List<string> Cited(string text)
        {
            var l = new List<string>();
            foreach (Match m in IdTag.Matches(text ?? "")) if (!l.Contains(m.Groups[1].Value)) l.Add(m.Groups[1].Value);
            return l;
        }
    }

    public partial class Narrator
    {
        public static TimeZoneInfo FindTz(string id)
        {
            if (!string.IsNullOrEmpty(id))
            {
                try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch { }
                try { string w; if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out w)) return TimeZoneInfo.FindSystemTimeZoneById(w); } catch { }
            }
            return TimeZoneInfo.Local;
        }

        static string Hm(long ms, TimeZoneInfo tz) { return TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime, tz ?? TimeZoneInfo.Local).ToString("HH:mm", CultureInfo.InvariantCulture); }

        static List<string> EventIdsOf(Dictionary<string, object> s)
        {
            var l = new List<string>();
            string es = (s.ContainsKey("event_ids") ? s["event_ids"] : s.ContainsKey("eventIds") ? s["eventIds"] : null) as string;
            if (!string.IsNullOrEmpty(es)) foreach (var x in es.Split(',')) if (x.Length > 0) l.Add(x);
            return l;
        }

        static bool NoActivity(Dictionary<string, object> s) { return EventIdsOf(s).Count == 0; }

        // ---- hourly roll-up from the period summaries inside [from, to)
        public Dictionary<string, object> Rollup(long from, long to, int timeoutMs, TimeZoneInfo tz = null)
        {
            var parts = Db.SummariesIn("period", from, to);
            var ids = new List<string>();
            foreach (var p in parts) foreach (var id in EventIdsOf(p)) if (!ids.Contains(id)) ids.Add(id);
            string sid = "hour-" + to.ToString(CultureInfo.InvariantCulture) + "-" + (int)Math.Round((to - from) / 60000.0);
            string text, err = null, model = null; long latency = 0;
            if (parts.Count == 0 || ids.Count == 0)
                text = "No activity from " + Hm(from, tz) + " to " + Hm(to, tz) + ".";
            else
            {
                var cite = new Cite();
                var f = new StringBuilder();
                f.Append("Hour: ").Append(Hm(from, tz)).Append(" to ").Append(Hm(to, tz)).Append(" local time\n");
                foreach (var p in parts)
                    f.Append(Hm(Convert.ToInt64(p["start_utc"]), tz)).Append("-").Append(Hm(Convert.ToInt64(p["end_utc"]), tz)).Append(": ").Append(cite.ToModel(p["text"] as string)).Append('\n');
                var msgs = new List<object> {
                    new Dictionary<string, object> { { "role", "system" }, { "content",
                        "You combine the short situational summaries of one hour, written for the safety coordinator of an event, into one hourly summary. " +
                        "Write 2 to 5 plain sentences (at most 120 words): what happened, which cameras and alert types stood out, any High alerts, and how " +
                        "activity changed during the hour. Cite the events you mention with the references the summaries use, in square brackets, e.g. [E2]. " +
                        "Alerts are prompts for people to review, not findings. Use only what the summaries say. No lists, no markdown." } },
                    new Dictionary<string, object> { { "role", "user" }, { "content", f + "\nWrite the hourly summary." } } };
                var r = timeoutMs >= 10000 ? Call(msgs, 300, timeoutMs, "an hourly roll-up of " + parts.Count + " summaries", timeoutMs) : new ChatResult { Error = "no time left" };
                latency = r.LatencyMs;
                if (r.Error == null && !string.IsNullOrWhiteSpace(r.Text)) { text = cite.FromModel(Clean(r.Text, 1500)); model = r.Model ?? Model; }
                else
                {
                    err = r.Error ?? "empty answer";
                    var sb = new StringBuilder();
                    foreach (var p in parts) if (!NoActivity(p)) sb.Append(Hm(Convert.ToInt64(p["start_utc"]), tz)).Append("-").Append(Hm(Convert.ToInt64(p["end_utc"]), tz)).Append(": ").Append(FirstSentence(p["text"] as string)).Append(' ');
                    text = sb.ToString().Trim() + " (Facts only: the language model was not used - " + err + ")";
                }
            }
            var s = new Dictionary<string, object> {
                { "id", sid }, { "startUtc", from }, { "endUtc", to }, { "minutes", (int)Math.Round((to - from) / 60000.0) }, { "text", text },
                { "eventIds", string.Join(",", ids) }, { "counts", Json.Serialize(new Dictionary<string, object> { { "total", ids.Count }, { "periods", parts.Count } }) },
                { "model", model }, { "latencyMs", latency }, { "error", err } };
            Db.SaveSummary(s);
            Db.SetSummaryLevel(sid, "hour");
            host.Log("llm: hourly roll-up " + Hm(from, tz) + "-" + Hm(to, tz) + ": " + parts.Count + " period summaries, " + ids.Count + " events" + (err == null ? (model != null ? ", " + latency + " ms" : "") : ", facts only (" + err + ")"));
            return s;
        }

        static string FirstSentence(string t)
        {
            t = t ?? "";
            int i = t.IndexOf(". ");
            return i > 0 ? t.Substring(0, i + 1) : t;
        }

        // At each full hour (period summaries shorter than an hour), the hour that just ended.
        void RollupTick(long periodEnd)
        {
            if (SummaryMinutes >= 60 || periodEnd % 3600000L != 0) return;
            try { Rollup(periodEnd - 3600000L, periodEnd, SummaryTimeoutMs); } catch (Exception e) { host.Log("llm: hourly roll-up: " + e.Message); }
        }

        // ---- the hourly summaries of [from, to) on local hour boundaries (stored ones reused, missing ones built)
        List<Dictionary<string, object>> Hourly(long from, long to, TimeZoneInfo tz, long deadline)
        {
            var list = new List<Dictionary<string, object>>();
            long a = from;
            while (a < to)
            {
                var la = TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeMilliseconds(a).UtcDateTime, tz);
                var nextLocal = new DateTime(la.Year, la.Month, la.Day, la.Hour, 0, 0, DateTimeKind.Unspecified).AddHours(1);
                long b;
                try { b = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(nextLocal, tz)).ToUnixTimeMilliseconds(); } catch { b = (a / 3600000L + 1) * 3600000L; }
                if (b <= a) b = a + 3600000L;
                b = Math.Min(b, to);
                list.Add(OneHour(a, b, tz, deadline));
                a = b;
            }
            return list;
        }

        Dictionary<string, object> OneHour(long a, long b, TimeZoneInfo tz, long deadline)
        {
            int left = (int)Math.Min(SummaryTimeoutMs, deadline - Crypto.NowMs() - 15000);
            foreach (var lvl in new[] { "hour", "period" })
                foreach (var s in Db.SummariesIn(lvl, a, b))
                    if (Convert.ToInt64(s["start_utc"]) == a && Convert.ToInt64(s["end_utc"]) == b && (lvl == "hour" || Convert.ToInt64(s["minutes"]) >= 60)) return Row(s);
            // period summaries cover most of the hour: roll them up; else (summaries were off, or a partial hour) from events
            long covered = 0;
            foreach (var p in Db.SummariesIn("period", a, b)) covered += Convert.ToInt64(p["end_utc"]) - Convert.ToInt64(p["start_utc"]);
            if (covered >= (b - a) * 0.8) return Row(Rollup(a, b, left, tz));
            return Row(Summarize(a, b, "hour", left, tz));
        }

        static Dictionary<string, object> Row(Dictionary<string, object> s)
        {
            // SaveSummary's shape (startUtc...) or a database row (start_utc...)
            Func<string, string, object> g = (x, y) => s.ContainsKey(x) ? s[x] : s.ContainsKey(y) ? s[y] : null;
            return new Dictionary<string, object> { { "id", g("id", "id") }, { "fromUtc", Convert.ToInt64(g("startUtc", "start_utc")) }, { "toUtc", Convert.ToInt64(g("endUtc", "end_utc")) },
                { "text", g("text", "text") }, { "eventIds", string.Join(",", EventIdsOf(s)) }, { "model", g("model", "model") } };
        }

        // ---- shift summary from the hourly ones. deadline: UTC ms by which the answer must be ready.
        public Dictionary<string, object> Shift(long from, long to, string tzId, string name, long deadline)
        {
            var tz = FindTz(tzId);
            var hourly = Hourly(from, to, tz, deadline);
            var ids = new List<string>();
            foreach (var h in hourly) foreach (var id in EventIdsOf(h)) if (!ids.Contains(id)) ids.Add(id);
            string text, err = null, model = null; long latency = 0;
            if (ids.Count == 0) text = "No activity from " + Hm(from, tz) + " to " + Hm(to, tz) + (string.IsNullOrEmpty(name) ? "" : " during " + name) + ".";
            else
            {
                var cite = new Cite();
                var f = new StringBuilder();
                f.Append("Shift").Append(string.IsNullOrEmpty(name) ? "" : " of " + name).Append(": ").Append(Hm(from, tz)).Append(" to ").Append(Hm(to, tz))
                 .Append(" local time (").Append(Math.Round((to - from) / 3600000.0, 1).ToString(CultureInfo.InvariantCulture)).Append(" hours)\n");
                foreach (var h in hourly) f.Append(Hm((long)h["fromUtc"], tz)).Append("-").Append(Hm((long)h["toUtc"], tz)).Append(": ").Append(cite.ToModel(h["text"] as string)).Append('\n');
                var msgs = new List<object> {
                    new Dictionary<string, object> { { "role", "system" }, { "content",
                        "You write the end-of-shift summary for the safety coordinator of an event from its hourly summaries. Write 4 to 8 plain sentences " +
                        "(at most 200 words): the overall picture, the busiest times and places, the High alerts and what the reviews found, and anything to hand " +
                        "over. Cite the events you mention with the references the hourly summaries use, in square brackets, e.g. [E4]. Alerts are prompts for " +
                        "people to review, not findings. Use only what the summaries say. Never guess anyone's identity, ethnicity, age, gender or intentions. No lists, no markdown." } },
                    new Dictionary<string, object> { { "role", "user" }, { "content", f + "\nWrite the shift summary." } } };
                int left = (int)Math.Min(2 * SummaryTimeoutMs, deadline - Crypto.NowMs() - 5000);
                var r = left >= 10000 ? Call(msgs, 500, left, "a shift summary of " + hourly.Count + " hours", left) : new ChatResult { Error = "no time left" };
                latency = r.LatencyMs;
                if (r.Error == null && !string.IsNullOrWhiteSpace(r.Text)) { text = cite.FromModel(Clean(r.Text, 2500)); model = r.Model ?? Model; }
                else
                {
                    err = r.Error ?? "empty answer";
                    var sb = new StringBuilder();
                    foreach (var h in hourly) if (EventIdsOf(h).Count > 0) sb.Append(Hm((long)h["fromUtc"], tz)).Append("-").Append(Hm((long)h["toUtc"], tz)).Append(": ").Append(FirstSentence(h["text"] as string)).Append(' ');
                    text = sb.ToString().Trim() + " (Facts only: the language model was not used for the shift summary - " + err + ")";
                }
            }
            string sid = "shift-" + to.ToString(CultureInfo.InvariantCulture) + "-" + (int)Math.Round((to - from) / 60000.0);
            Db.SaveSummary(new Dictionary<string, object> {
                { "id", sid }, { "startUtc", from }, { "endUtc", to }, { "minutes", (int)Math.Round((to - from) / 60000.0) }, { "text", text }, { "eventIds", string.Join(",", ids) },
                { "counts", Json.Serialize(new Dictionary<string, object> { { "total", ids.Count }, { "hours", hourly.Count }, { "name", name } }) },
                { "model", model }, { "latencyMs", latency }, { "error", err } });
            Db.SetSummaryLevel(sid, "shift", true);   // the NVR asked for it and keeps the answer
            host.Log("llm: shift summary " + Hm(from, tz) + "-" + Hm(to, tz) + (string.IsNullOrEmpty(name) ? "" : " (" + name + ")") + ": " + hourly.Count + " hours, " + ids.Count + " events" + (err == null ? "" : ", facts only (" + err + ")"));
            var hl = new List<object>();
            foreach (var h in hourly) hl.Add(new Dictionary<string, object> { { "fromUtc", h["fromUtc"] }, { "toUtc", h["toUtc"] }, { "text", h["text"] } });
            return new Dictionary<string, object> { { "ok", true }, { "text", text }, { "eventIds", ids.ConvertAll(x => (object)x) }, { "hourly", hl }, { "model", model }, { "error", err } };
        }

        // ---- "summarise the last N minutes": from events up to an hour, from hourly roll-ups beyond
        public Dictionary<string, object> SummarizeLast(int minutes)
        {
            long to = Crypto.NowMs(), from = to - minutes * 60000L;
            if (minutes <= 60) return Summarize(from, to, "request", SummaryTimeoutMs);
            var r = Shift(from, to, null, null, to + 4 * 60000);
            Db.SetSummaryLevel("shift-" + to.ToString(CultureInfo.InvariantCulture) + "-" + minutes, "request");
            return new Dictionary<string, object> { { "id", "shift-" + to + "-" + minutes }, { "startUtc", from }, { "endUtc", to }, { "minutes", minutes }, { "text", r["text"] },
                { "eventIds", string.Join(",", (List<object>)r["eventIds"]) }, { "model", r["model"] }, { "error", r["error"] } };
        }

        // ---- questions
        static readonly Dictionary<string, string[]> AlertWords = new Dictionary<string, string[]> {
            { "fall", new[] { "fallen_person", "fallen_runner" } }, { "lying", new[] { "fallen_person", "fallen_runner" } },
            { "fight", new[] { "aggression" } }, { "aggress", new[] { "aggression" } }, { "violen", new[] { "aggression" } }, { "assault", new[] { "aggression" } },
            { "run", new[] { "group_running", "single_runner", "wrong_way" } }, { "medical", new[] { "medical_emergency", "fallen_person" } },
            { "crowd", new[] { "density_change", "crowd_surge", "crowd_crossing", "scatter", "ring_forming" } }, { "density", new[] { "density_change" } },
            { "surge", new[] { "crowd_surge" } }, { "cross", new[] { "crowd_crossing" } }, { "scatter", new[] { "scatter" } }, { "ring", new[] { "ring_forming" } },
            { "vehicle", new[] { "vehicle_restricted", "any_presence" } }, { "car", new[] { "vehicle_restricted", "any_presence" } }, { "truck", new[] { "vehicle_restricted", "any_presence" } },
            { "linger", new[] { "lingering", "lingering_night" } }, { "loiter", new[] { "lingering", "lingering_night" } }, { "after hours", new[] { "after_hours", "people_after_hours" } },
            { "behind", new[] { "behind_units" } }, { "tip", new[] { "tipping" } }, { "damage", new[] { "tipping" } }, { "follow", new[] { "following_in" } },
            { "wrong way", new[] { "wrong_way" } }, { "intru", new[] { "any_presence" } } };

        static readonly Regex TimeTok = new Regex(@"(\d{1,2})(?:[:.h](\d{2}))?\s*(am|pm|a\.m\.|p\.m\.)?", RegexOptions.IgnoreCase);

        // The window a question asks about, in UTC ms. Times are local (tz); a clock time later than now means yesterday.
        public static void Window(string q, long now, TimeZoneInfo tz, out long from, out long to, out string said)
        {
            to = now; from = now - 24L * 3600000; said = "the last 24 hours";
            string s = (q ?? "").ToLowerInvariant();
            var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeMilliseconds(now).UtcDateTime, tz);
            Func<DateTime, long> utc = d => { try { return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(d, DateTimeKind.Unspecified), tz)).ToUnixTimeMilliseconds(); } catch { return now; } };
            long midnight = utc(nowLocal.Date);
            Func<string, int, long?> clock = (text, at) =>
            {
                var m = TimeTok.Match(text, at);
                if (!m.Success || m.Index > at + 3) return null;
                int h = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), mi = m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
                string ap = m.Groups[3].Value.Replace(".", "");
                if (!m.Groups[2].Success && ap.Length == 0) return null;   // "camera 2" is not a time
                if (ap == "pm" && h < 12) h += 12; if (ap == "am" && h == 12) h = 0;
                if (h > 23 || mi > 59) return null;
                long t = midnight + (h * 60 + mi) * 60000L;
                if (t > now + 60000) t -= 24L * 3600000;
                return t;
            };
            var last = Regex.Match(s, @"(?:last|past)\s+(\d+)\s*(minutes?|mins?|hours?|hrs?|h)\b");
            if (last.Success)
            {
                int n = int.Parse(last.Groups[1].Value, CultureInfo.InvariantCulture);
                long ms = last.Groups[2].Value.StartsWith("h") ? n * 3600000L : n * 60000L;
                from = now - ms; said = "the last " + n + " " + last.Groups[2].Value; return;
            }
            if (Regex.IsMatch(s, @"\blast hour\b")) { from = now - 3600000L; said = "the last hour"; return; }
            if (s.Contains("yesterday")) { from = midnight - 24L * 3600000; to = midnight; said = "yesterday"; }
            else if (s.Contains("today") || s.Contains("tonight") || s.Contains("this morning") || s.Contains("this evening")) { from = midnight; said = "today"; }
            var between = Regex.Match(s, @"between\s+");
            if (between.Success)
            {
                long? a = clock(s, between.Index + between.Length);
                int and = s.IndexOf(" and ", between.Index, StringComparison.Ordinal);
                long? b = and > 0 ? clock(s, and + 5) : null;
                if (a != null && b != null) { from = a.Value; to = b.Value < a.Value ? b.Value + 24L * 3600000 : b.Value; to = Math.Min(to, now); said = "between " + Hm(from, tz) + " and " + Hm(to, tz); return; }
            }
            foreach (var kw in new[] { "after ", "since ", "from " })
            {
                int i = s.IndexOf(kw, StringComparison.Ordinal);
                if (i < 0) continue;
                long? a = clock(s, i + kw.Length);
                if (a != null) { from = a.Value; said = "after " + Hm(from, tz); break; }
            }
            foreach (var kw in new[] { "before ", "until ", "till " })
            {
                int i = s.IndexOf(kw, StringComparison.Ordinal);
                if (i < 0) continue;
                long? b = clock(s, i + kw.Length);
                if (b != null)
                {
                    to = b.Value; if (to < from) to = Math.Min(now, to + 24L * 3600000);
                    said = (said.StartsWith("after") ? said + " and " : "") + "before " + Hm(to, tz); break;
                }
            }
        }

        public Dictionary<string, object> Ask(string question, string tzId, long? fromUtc, long? toUtc, int timeoutMs = 120000)
        {
            question = (question ?? "").Trim();
            if (question.Length == 0) return new Dictionary<string, object> { { "ok", false }, { "error", "Ask a question." } };
            if (question.Length > 500) question = question.Substring(0, 500);
            var tz = FindTz(tzId);
            long now = Crypto.NowMs(), from, to; string said;
            Window(question, now, tz, out from, out to, out said);
            if (fromUtc != null) from = fromUtc.Value;
            if (toUtc != null) to = toUtc.Value;
            string ql = question.ToLowerInvariant();
            // cameras, by name, by area type or by zone name
            var cams = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var zones = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var why = new List<string>(); var camWords = new List<string>();
            foreach (var o in host.AnalysedCameras())
            {
                var c = o as Dictionary<string, object>;
                string id = AddonServer.Str(c, "id"), nm = (AddonServer.Str(c, "name") ?? id).ToLowerInvariant();
                string named = nm.Length >= 3 && ql.Contains(nm) ? nm : id != null && id.Length >= 3 && Regex.IsMatch(ql, @"\b" + Regex.Escape(id.ToLowerInvariant()) + @"\b") ? id.ToLowerInvariant() : null;
                if (named != null) { cams.Add(id); camWords.Add(named); why.Add("camera " + (AddonServer.Str(c, "name") ?? id)); continue; }
                var p = host.ProfileOf(id);
                string pn = (ProfileCatalog.NameOf(p.Profile) ?? "").ToLowerInvariant();
                string first = pn.Split(' ')[0];
                if (pn.Length > 0 && (ql.Contains(pn) || (first.Length >= 5 && ql.Contains(first)) || (p.Profile == "restroom_area" && (ql.Contains("toilet") || ql.Contains("portable")))))
                { cams.Add(id); why.Add(ProfileCatalog.NameOf(p.Profile) + " camera " + AddonServer.Str(c, "name")); }
                foreach (var z in p.Zones) if (!string.IsNullOrEmpty(z.Name) && z.Name.Length >= 3 && ql.Contains(z.Name.ToLowerInvariant())) { zones.Add(z.Name); cams.Add(id); why.Add("zone " + z.Name); }
            }
            var alerts = new HashSet<string>();
            // alert words, except those that are part of a camera's name ("crowd" in a camera called crowd)
            foreach (var kv in AlertWords) if (ql.Contains(kv.Key) && !camWords.Exists(w => w.Contains(kv.Key))) foreach (var a in kv.Value) alerts.Add(a);
            var all = Db.EventsBetween(from, to);
            var evs = all.FindAll(e => cams.Count == 0 || cams.Contains(e["camera_id"] as string));
            if (zones.Count > 0) { var inZone = evs.FindAll(e => zones.Contains((e["zone"] as string) ?? "")); if (inZone.Count > 0) evs = inZone; }
            string note = null;
            if (alerts.Count > 0)
            {
                var ofKind = evs.FindAll(e => alerts.Contains((e["alert"] as string) ?? ""));
                if (ofKind.Count > 0) evs = ofKind; else note = "No events of the kind asked about; all matching events are listed.";
            }
            // the most important first: High, Medium, then Low; newest first within each, at most 60
            Func<Dictionary<string, object>, int> rank = e => (e["severity"] as string) == "high" ? 0 : (e["severity"] as string) == "medium" ? 1 : 2;
            evs.Sort((a, b) => rank(a) != rank(b) ? rank(a).CompareTo(rank(b)) : Convert.ToInt64(b["start_utc"]).CompareTo(Convert.ToInt64(a["start_utc"])));
            if (evs.Count > 60) evs = evs.GetRange(0, 60);
            evs.Sort((a, b) => Convert.ToInt64(a["start_utc"]).CompareTo(Convert.ToInt64(b["start_utc"])));
            var sums = Db.SummariesOverlapping(from, to, 40);
            if (cams.Count > 0 || alerts.Count > 0) sums = sums.FindAll(x => !NoActivity(x));   // a filtered question: keep the summaries for context only when they say something
            // long windows: hourly and shift summaries rather than many period ones
            if (to - from > 3 * 3600000L) { var big = sums.FindAll(x => (x["level"] as string) == "hour" || (x["level"] as string) == "shift"); if (big.Count > 0) sums = big; }
            if (sums.Count > 8) sums = sums.GetRange(0, 8);
            sums.Reverse();
            var list = new List<object>();
            foreach (var e in evs) list.Add(EventBrief(e, tz));
            var res = new Dictionary<string, object> { { "ok", true }, { "question", question }, { "fromUtc", from }, { "toUtc", to }, { "window", said },
                { "filters", why }, { "events", list }, { "note", note } };
            if (evs.Count == 0 && sums.Count == 0)
            {
                res["answer"] = "No events were recorded" + (why.Count > 0 ? " for " + string.Join(", ", why) : "") + " in " + said + " (" + Hm(from, tz) + " to " + Hm(to, tz) + ").";
                res["cited"] = new List<object>();
                return res;
            }
            var cite = new Cite();
            var f = new StringBuilder();
            f.Append("Question: ").Append(question).Append('\n');
            f.Append("Records from ").Append(Hm(from, tz)).Append(" to ").Append(Hm(to, tz)).Append(" local time").Append(why.Count > 0 ? " (" + string.Join(", ", why) + ")" : "").Append(":\n");
            foreach (var e in evs)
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
                string cid = e["camera_id"] as string;
                f.Append("[").Append(cite.Ref(e["id"] as string)).Append("] ").Append(Hm(Convert.ToInt64(e["start_utc"]), tz)).Append(", camera ").Append(host.CameraName(cid))
                 .Append(" (").Append(ProfileCatalog.NameOf(e.ContainsKey("profile") ? e["profile"] as string : host.ProfileOf(cid).Profile)).Append("), ")
                 .Append(EventHub.SeverityName(e["severity"] as string)).Append(" ").Append(e["label"])
                 .Append(string.IsNullOrEmpty(e["zone"] as string) ? "" : " in " + e["zone"])
                 .Append(", review: ").Append((e["review_state"] as string) == "new" ? "not yet reviewed" : e["review_state"])
                 .Append(desc != null ? ". AI description: " + desc : "").Append(check != null ? " AI double check: " + check + "." : "").Append('\n');
            }
            foreach (var x in sums)
                f.Append("Summary ").Append(Hm(Convert.ToInt64(x["start_utc"]), tz)).Append("-").Append(Hm(Convert.ToInt64(x["end_utc"]), tz)).Append(": ").Append(cite.ToModel(x["text"] as string)).Append('\n');
            if (!Configured)
            {
                res["answer"] = evs.Count + " event(s) in " + said + (why.Count > 0 ? " for " + string.Join(", ", why) : "") + " (no language model is set up, so this is the list only).";
                res["cited"] = evs.ConvertAll(e => (object)(e["id"] as string));
                return res;
            }
            var msgs = new List<object> {
                new Dictionary<string, object> { { "role", "system" }, { "content",
                    "You answer questions about a safety deployment's camera alerts for its coordinator, using only the records given (events and summaries). " +
                    "Answer in at most 120 words of plain text. Cite every event you mention with its reference in square brackets, e.g. [E3]. If the records " +
                    "do not answer the question, say so. Times are local. Alerts are prompts for people to review, not findings. Never guess anyone's identity, " +
                    "ethnicity, age, gender or intentions. No lists, no markdown." } },
                new Dictionary<string, object> { { "role", "user" }, { "content", f + "\nAnswer the question." } } };
            var r = Call(msgs, 350, timeoutMs, "a question (" + evs.Count + " events, " + sums.Count + " summaries)", timeoutMs);
            if (r.Error != null || string.IsNullOrWhiteSpace(r.Text))
            {
                res["answer"] = evs.Count + " event(s) in " + said + ". The language model could not answer: " + (r.Error ?? "empty answer");
                res["cited"] = evs.ConvertAll(e => (object)(e["id"] as string));
                return res;
            }
            string answer = cite.FromModel(Clean(r.Text, 1500));
            res["answer"] = answer; res["cited"] = Cite.Cited(answer).ConvertAll(x => (object)x);
            res["model"] = r.Model ?? Model; res["latencyMs"] = r.LatencyMs;
            return res;
        }

        Dictionary<string, object> EventBrief(Dictionary<string, object> e, TimeZoneInfo tz)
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
            string cid = e["camera_id"] as string;
            return new Dictionary<string, object> { { "id", e["id"] }, { "camera", cid }, { "cameraName", host.CameraName(cid) }, { "startUtc", e["start_utc"] }, { "endUtc", e["end_utc"] },
                { "localTime", Hm(Convert.ToInt64(e["start_utc"]), tz) }, { "alert", e["alert"] }, { "label", e["label"] }, { "severity", e["severity"] }, { "zone", e["zone"] },
                { "review", e["review_state"] }, { "description", desc }, { "check", check } };
        }

        // signed service calls: shift-summary (the NVR's close-out) and ask
        public bool Service(WebContext ctx, byte[] body, Peer caller, string name)
        {
            var S = host.S;
            var b = S.Parse(body);
            Func<string, long?> utcOf = k =>
            {
                object v; if (b == null || !b.TryGetValue(k, out v) || v == null) return null;
                string s = Convert.ToString(v, CultureInfo.InvariantCulture);
                long ms; if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out ms)) return ms;
                double d; if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return (long)d;
                DateTimeOffset dt; if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out dt)) return dt.ToUnixTimeMilliseconds();
                return null;
            };
            long off = caller.ClockOffsetMs;   // their clock minus ours
            if (name == "shift-summary")
            {
                if (caller.Kind != "nvr" && caller.Kind != "camwall") { S.WriteJson(ctx, 403, AddonServer.Err("only the NVR or CamWall asks for shift summaries")); return true; }
                long? f = utcOf("fromUtc"), t = utcOf("toUtc");
                if (f == null || t == null || t.Value <= f.Value || t.Value - f.Value > 7L * 24 * 3600000) { S.WriteJson(ctx, 400, AddonServer.Err("fromUtc and toUtc (UTC ms, at most 7 days apart) are needed")); return true; }
                long started = Crypto.NowMs();
                string dep = AddonServer.Str(b, "deployment"), nm = AddonServer.Str(b, "name");
                host.Log("llm: shift summary asked by " + caller.Kind + " " + caller.Name + (nm != null ? " for " + nm : "") + (dep != null ? " (deployment " + dep + ")" : ""));
                var r = Shift(f.Value - off, t.Value - off, AddonServer.Str(b, "tz"), nm, started + 4 * 60000 + 30000);
                foreach (var h in (List<object>)r["hourly"]) { var hd = (Dictionary<string, object>)h; hd["fromUtc"] = (long)hd["fromUtc"] + off; hd["toUtc"] = (long)hd["toUtc"] + off; }
                r["deployment"] = dep; r["seconds"] = Math.Round((Crypto.NowMs() - started) / 1000.0, 1);
                S.Json200(ctx, r);
                return true;
            }
            if (name == "ask")
            {
                long? f = utcOf("fromUtc"), t = utcOf("toUtc");
                var r = Ask(AddonServer.Str(b, "question"), AddonServer.Str(b, "tz"), f == null ? (long?)null : f.Value - off, t == null ? (long?)null : t.Value - off);
                if (r.ContainsKey("fromUtc")) { r["fromUtc"] = (long)r["fromUtc"] + off; r["toUtc"] = (long)r["toUtc"] + off; }
                S.Json200(ctx, r);
                return true;
            }
            return false;
        }
    }
}
