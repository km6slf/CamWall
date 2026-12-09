// CamWall AI - ai.db additions for the language model features (capability check, event media, summaries roll-ups,
// questions). Columns are added here, not in the shared migration list:
//   ai_models     + avg_sec (average seconds per request in the last capability check), caps_json (what each probe
//                   did), caps_utc (when), override_json ({acceptsVideo: true|false, maxImages: n} set by an admin)
//                 accepts_video, max_images and context_len (already there) hold the check's results.
//   ai_summaries  + level: period (every N minutes) | hour (hourly roll-up) | shift | request ("the last N minutes")
using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;

namespace CamWall.Ai
{
    public partial class AiDb
    {
        void InitBehaviour()
        {
            foreach (var col in new[] { "avg_sec REAL", "caps_json TEXT", "caps_utc INTEGER", "override_json TEXT" })
                try { Exec("ALTER TABLE ai_models ADD COLUMN " + col); } catch (SqliteException) { }   // already there
            try { Exec("ALTER TABLE ai_summaries ADD COLUMN level TEXT"); } catch (SqliteException) { }
            Exec("CREATE INDEX IF NOT EXISTS ai_summaries_level ON ai_summaries(level, end_utc)");
        }

        // ---- capability check (LlmCaps.cs)
        public void SaveCaps(string endpoint, string model, bool acceptsVideo, int maxImages, int contextLen, double avgSec, string capsJson)
        {
            long now = Crypto.NowMs();
            int n = Exec(@"UPDATE ai_models SET accepts_video=$v, max_images=$mi, context_len=CASE WHEN $cl > 0 THEN $cl ELSE context_len END, avg_sec=$a,
                           caps_json=$j, caps_utc=$u WHERE endpoint=$e AND model=$m",
                "$v", acceptsVideo ? 1 : 0, "$mi", maxImages, "$cl", contextLen, "$a", avgSec, "$j", capsJson, "$u", now, "$e", endpoint, "$m", model);
            if (n == 0)
                Exec(@"INSERT INTO ai_models(endpoint,model,accepts_video,max_images,context_len,probed_utc,vision,avg_sec,caps_json,caps_utc)
                       VALUES($e,$m,$v,$mi,$cl,$u,$vi,$a,$j,$u)",
                    "$e", endpoint, "$m", model, "$v", acceptsVideo ? 1 : 0, "$mi", maxImages, "$cl", contextLen, "$u", now, "$vi", maxImages > 0 ? 1 : 0, "$a", avgSec, "$j", capsJson);
        }

        public void SetCapsOverride(string endpoint, string model, string overrideJson)
        {
            int n = Exec("UPDATE ai_models SET override_json=$o WHERE endpoint=$e AND model=$m", "$o", overrideJson, "$e", endpoint, "$m", model);
            if (n == 0) Exec("INSERT INTO ai_models(endpoint,model,override_json) VALUES($e,$m,$o)", "$e", endpoint, "$m", model, "$o", overrideJson);
        }

        // ---- events
        public Dictionary<string, object> EventById(string id)
        {
            var r = Query("SELECT * FROM events WHERE id=$i", "$i", id ?? "");
            return r.Count > 0 ? r[0] : null;
        }

        // Add keys to an event's ai_json (the description and the double check arrive separately).
        public Dictionary<string, object> MergeEventAi(string id, Dictionary<string, object> add)
        {
            lock (gate)
            {
                var row = EventById(id);
                Dictionary<string, object> ai = null;
                try { if (row != null && row["ai_json"] is string s && s.Length > 0) ai = Json.Deserialize<Dictionary<string, object>>(s); } catch { }
                if (ai == null) ai = new Dictionary<string, object>();
                foreach (var kv in add) ai[kv.Key] = kv.Value;
                SetEventAi(id, Json.Serialize(ai));
                return ai;
            }
        }

        // ---- summaries
        public void SetSummaryLevel(string id, string level, bool nvrSent = false)
        {
            Exec("UPDATE ai_summaries SET level=$l" + (nvrSent ? ", nvr_sent=1" : "") + " WHERE id=$i", "$l", level, "$i", id);
        }

        // Summaries of one level ending in (from, to] whose start is at or after from (period: level NULL or 'period').
        public List<Dictionary<string, object>> SummariesIn(string level, long from, long to)
        {
            return level == "period"
                ? Query("SELECT * FROM ai_summaries WHERE (level IS NULL OR level='period') AND start_utc >= $f AND end_utc <= $t ORDER BY start_utc", "$f", from, "$t", to)
                : Query("SELECT * FROM ai_summaries WHERE level=$l AND start_utc >= $f AND end_utc <= $t ORDER BY start_utc", "$l", level, "$f", from, "$t", to);
        }

        // Summaries overlapping [from, to) of the given levels, newest first (questions).
        public List<Dictionary<string, object>> SummariesOverlapping(long from, long to, int limit)
        {
            return Query("SELECT * FROM ai_summaries WHERE end_utc > $f AND start_utc < $t AND (level IS NULL OR level IN ('period','hour','shift')) ORDER BY end_utc DESC LIMIT $n",
                "$f", from, "$t", to, "$n", limit);
        }
    }
}
