// CamWall AI - ai.db: SQLite in WAL mode. All times are UTC milliseconds.
//
//   cameras     cached from CamWall (the full camera record, logins included, is stored encrypted in `data`)
//   accounts    cached from CamWall for direct sign-in while CamWall is away
//   profiles    one per camera: profile name, sensitivity per alert, frame rate, scene text
//   zones       per profile: zone / line / door / outofsight, polygon in normalised 0..1 picture coordinates
//   tracks      finished tracks (one row per tracked person or object)
//   events      alerts; kept 24 hours here (the NVR is their long-term home when paired)
//   ai_models   what the language model probe found per endpoint and model (Llm.cs): vision, context length, loaded, cloud
//   ai_summaries the periodic situational summaries (Narrator.cs), kept 7 days; nvr_sent once the NVR has them
//   settings    small key/value store (after-hours window, backend choice, face watch threshold and cameras)
//   watches     live face watch (FaceWatch.cs): one enrolled face per watch. The SFace embedding and the thumbnail are
//               encrypted (Secrets) and set to NULL when the watch ends; the rest stays as the record of the watch.
//   watch_alerts possible matches; the live crop is encrypted and deleted with the watch's embedding
//   watch_audit every step of every watch (copied to the NVR's audit log when one is paired)
//   box_history detection boxes for the NVR's playback overlays: one row per camera per ~10 s chunk (BoxHistory.cs)
// sqlite-vec tables (crops, faces) come with search in a later milestone.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;

namespace CamWall.Ai
{
    public partial class AiDb : IDisposable
    {
        readonly SqliteConnection conn;
        readonly object gate = new object();
        public readonly string Path;
        static readonly JsonCompat Json = new JsonCompat();

        public AiDb(string dataDir)
        {
            Path = System.IO.Path.Combine(dataDir, "ai.db");
            conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Private }.ToString());
            conn.Open();
            Exec("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;");
            Exec(@"
CREATE TABLE IF NOT EXISTS cameras (id TEXT PRIMARY KEY, name TEXT, record_mode TEXT, stream TEXT, profile TEXT, tz TEXT,
    version INTEGER, synced_utc INTEGER, data TEXT);
CREATE TABLE IF NOT EXISTS accounts (user TEXT PRIMARY KEY, role TEXT, permissions TEXT, password_hash TEXT, salt TEXT, stamp TEXT, synced_utc INTEGER);
CREATE TABLE IF NOT EXISTS profiles (id INTEGER PRIMARY KEY AUTOINCREMENT, camera_id TEXT UNIQUE NOT NULL, profile TEXT NOT NULL,
    sensitivity_json TEXT, scene_text TEXT, fps REAL DEFAULT 5, enabled INTEGER DEFAULT 1, settings_json TEXT, updated_utc INTEGER);
CREATE TABLE IF NOT EXISTS zones (id INTEGER PRIMARY KEY AUTOINCREMENT, profile_id INTEGER NOT NULL REFERENCES profiles(id) ON DELETE CASCADE,
    name TEXT, kind TEXT NOT NULL, polygon_json TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS tracks (id TEXT PRIMARY KEY, camera_id TEXT, deployment_id TEXT, label TEXT, start_utc INTEGER, end_utc INTEGER,
    zones TEXT, peak_speed_bh_s REAL, attributes_json TEXT);
CREATE INDEX IF NOT EXISTS tracks_cam_time ON tracks(camera_id, start_utc);
CREATE TABLE IF NOT EXISTS events (id TEXT PRIMARY KEY, deployment_id TEXT, camera_id TEXT, start_utc INTEGER, end_utc INTEGER,
    alert TEXT, label TEXT, icon TEXT, severity TEXT, score REAL, track_ids TEXT, zone TEXT, profile TEXT, source TEXT, review_state TEXT DEFAULT 'new',
    reviewer TEXT, ai_json TEXT, nvr_sent INTEGER DEFAULT 0, updated_utc INTEGER);
CREATE INDEX IF NOT EXISTS events_time ON events(start_utc);
CREATE INDEX IF NOT EXISTS events_nvr ON events(nvr_sent);
CREATE TABLE IF NOT EXISTS ai_models (endpoint TEXT, model TEXT, accepts_video INTEGER, max_images INTEGER, context_len INTEGER, probed_utc INTEGER,
    PRIMARY KEY (endpoint, model));
CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, value TEXT);
CREATE TABLE IF NOT EXISTS watches (id TEXT PRIMARY KEY, label TEXT, purpose TEXT, basis TEXT, reference TEXT, government INTEGER,
    gov_source TEXT, deployment_id TEXT, created_by TEXT, created_utc INTEGER, expires_utc INTEGER, renewed_by TEXT, renewed_utc INTEGER,
    renew_basis TEXT, renew_reference TEXT, state TEXT DEFAULT 'active', ended_by TEXT, ended_utc INTEGER, end_reason TEXT,
    photo_sha256 TEXT, embedding TEXT, thumb TEXT);
CREATE TABLE IF NOT EXISTS watch_alerts (id TEXT PRIMARY KEY, watch_id TEXT, camera_id TEXT, utc INTEGER, score REAL, crop TEXT,
    state TEXT DEFAULT 'new', reviewer TEXT, reviewed_utc INTEGER);
CREATE INDEX IF NOT EXISTS watch_alerts_watch ON watch_alerts(watch_id, utc);
CREATE TABLE IF NOT EXISTS watch_audit (id INTEGER PRIMARY KEY AUTOINCREMENT, utc INTEGER, watch_id TEXT, action TEXT, user TEXT,
    label TEXT, basis TEXT, reference TEXT, photo_sha256 TEXT, detail_json TEXT, nvr_sent INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS box_history (camera_id TEXT NOT NULL, start_utc INTEGER NOT NULL, end_utc INTEGER NOT NULL, frames INTEGER,
    data BLOB NOT NULL, PRIMARY KEY (camera_id, start_utc));
CREATE INDEX IF NOT EXISTS box_history_end ON box_history(end_utc);
");
            MigrateLlm();
            InitBehaviour();   // DbBehaviour.cs
        }

        public void Dispose() { lock (gate) conn.Dispose(); }

        // ---- low-level helpers
        void Exec(string sql) { lock (gate) using (var c = conn.CreateCommand()) { c.CommandText = sql; c.ExecuteNonQuery(); } }

        int Exec(string sql, params object[] kv)
        {
            lock (gate) using (var c = Cmd(sql, kv)) return c.ExecuteNonQuery();
        }

        SqliteCommand Cmd(string sql, object[] kv)
        {
            var c = conn.CreateCommand();
            c.CommandText = sql;
            for (int i = 0; i + 1 < kv.Length; i += 2) c.Parameters.AddWithValue((string)kv[i], kv[i + 1] ?? DBNull.Value);
            return c;
        }

        List<Dictionary<string, object>> Query(string sql, params object[] kv)
        {
            var rows = new List<Dictionary<string, object>>();
            lock (gate)
                using (var c = Cmd(sql, kv))
                using (var r = c.ExecuteReader())
                    while (r.Read())
                    {
                        var d = new Dictionary<string, object>();
                        for (int i = 0; i < r.FieldCount; i++) d[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
                        rows.Add(d);
                    }
            return rows;
        }

        object Scalar(string sql, params object[] kv) { lock (gate) using (var c = Cmd(sql, kv)) return c.ExecuteScalar(); }

        static string S(Dictionary<string, object> d, string k) { return AddonServer.Str(d, k); }

        // ---- settings
        public string Get(string key, string def = null) { var v = Scalar("SELECT value FROM settings WHERE key=$k", "$k", key); return v == null || v is DBNull ? def : (string)v; }
        public void Set(string key, string value) { Exec("INSERT INTO settings(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=$v", "$k", key, "$v", value); }

        // ---- cameras (cached from CamWall). The camera record carries logins, so it is stored encrypted.
        public void ReplaceCameras(List<Dictionary<string, object>> cams, long version)
        {
            long now = Crypto.NowMs();
            lock (gate)
                using (var tx = conn.BeginTransaction())
                {
                    using (var c = conn.CreateCommand()) { c.Transaction = tx; c.CommandText = "DELETE FROM cameras"; c.ExecuteNonQuery(); }
                    foreach (var cam in cams)
                        using (var c = Cmd("INSERT OR REPLACE INTO cameras(id,name,record_mode,stream,tz,version,synced_utc,data) VALUES($id,$n,$rm,$st,$tz,$v,$u,$d)",
                            new object[] { "$id", S(cam, "id"), "$n", S(cam, "name"), "$rm", S(cam, "record"), "$st", S(cam, "recordStream"), "$tz", S(cam, "tz"),
                                           "$v", version, "$u", now, "$d", Secrets.Protect(Json.Serialize(cam)) }))
                        { c.Transaction = tx; c.ExecuteNonQuery(); }
                    tx.Commit();
                }
        }

        public List<Dictionary<string, object>> LoadCameras()
        {
            var list = new List<Dictionary<string, object>>();
            foreach (var r in Query("SELECT data FROM cameras ORDER BY name"))
            {
                string js = Secrets.Unprotect(r["data"] as string);
                if (string.IsNullOrEmpty(js)) continue;
                try { list.Add(Json.Deserialize<Dictionary<string, object>>(js)); } catch { }
            }
            return list;
        }

        // ---- accounts (cached from CamWall)
        public void ReplaceAccounts(List<Dictionary<string, object>> users)
        {
            long now = Crypto.NowMs();
            lock (gate)
                using (var tx = conn.BeginTransaction())
                {
                    using (var c = conn.CreateCommand()) { c.Transaction = tx; c.CommandText = "DELETE FROM accounts"; c.ExecuteNonQuery(); }
                    foreach (var u in users)
                    {
                        object pl; u.TryGetValue("perms", out pl);
                        using (var c = Cmd("INSERT OR REPLACE INTO accounts(user,role,permissions,password_hash,salt,stamp,synced_utc) VALUES($u,$r,$p,$h,$s,$st,$t)",
                            new object[] { "$u", S(u, "user"), "$r", S(u, "role"), "$p", Json.Serialize(pl ?? new List<object>()), "$h", S(u, "hash"), "$s", S(u, "salt"), "$st", S(u, "stamp"), "$t", now }))
                        { c.Transaction = tx; c.ExecuteNonQuery(); }
                    }
                    tx.Commit();
                }
        }

        public Dictionary<string, object> FindAccount(string user)
        {
            var r = Query("SELECT * FROM accounts WHERE user=$u COLLATE NOCASE", "$u", user ?? "");
            return r.Count > 0 ? r[0] : null;
        }

        public int AccountCount() { return Convert.ToInt32(Scalar("SELECT COUNT(*) FROM accounts")); }

        // ---- profiles and zones
        public ProfileRow GetProfile(string cameraId)
        {
            var r = Query("SELECT * FROM profiles WHERE camera_id=$c", "$c", cameraId);
            if (r.Count == 0) return null;
            var p = ProfileRow.From(r[0]);
            foreach (var z in Query("SELECT * FROM zones WHERE profile_id=$p ORDER BY id", "$p", p.Id)) p.Zones.Add(ZoneRow.From(z));
            return p;
        }

        public List<ProfileRow> AllProfiles()
        {
            var list = new List<ProfileRow>();
            foreach (var r in Query("SELECT camera_id FROM profiles ORDER BY camera_id")) list.Add(GetProfile((string)r["camera_id"]));
            return list;
        }

        // Insert or update a camera's profile, replacing its zones when zones != null.
        public ProfileRow SaveProfile(ProfileRow p, List<ZoneRow> zones)
        {
            long now = Crypto.NowMs();
            lock (gate)
                using (var tx = conn.BeginTransaction())
                {
                    using (var c = Cmd(@"INSERT INTO profiles(camera_id,profile,sensitivity_json,scene_text,fps,enabled,settings_json,updated_utc)
                                         VALUES($c,$p,$s,$t,$f,$e,$x,$u)
                                         ON CONFLICT(camera_id) DO UPDATE SET profile=$p, sensitivity_json=$s, scene_text=$t, fps=$f, enabled=$e, settings_json=$x, updated_utc=$u",
                        new object[] { "$c", p.CameraId, "$p", p.Profile, "$s", Json.Serialize(p.Sensitivity), "$t", p.SceneText, "$f", p.Fps, "$e", p.Enabled ? 1 : 0,
                                       "$x", Json.Serialize(p.Settings), "$u", now }))
                    { c.Transaction = tx; c.ExecuteNonQuery(); }
                    long id;
                    using (var c = Cmd("SELECT id FROM profiles WHERE camera_id=$c", new object[] { "$c", p.CameraId })) { c.Transaction = tx; id = Convert.ToInt64(c.ExecuteScalar()); }
                    if (zones != null)
                    {
                        using (var c = Cmd("DELETE FROM zones WHERE profile_id=$p", new object[] { "$p", id })) { c.Transaction = tx; c.ExecuteNonQuery(); }
                        foreach (var z in zones)
                            using (var c = Cmd("INSERT INTO zones(profile_id,name,kind,polygon_json) VALUES($p,$n,$k,$j)",
                                new object[] { "$p", id, "$n", z.Name, "$k", z.Kind, "$j", Json.Serialize(z.PointsAsList()) }))
                            { c.Transaction = tx; c.ExecuteNonQuery(); }
                    }
                    tx.Commit();
                }
            return GetProfile(p.CameraId);
        }

        public void DeleteProfile(string cameraId) { Exec("DELETE FROM profiles WHERE camera_id=$c", "$c", cameraId); }

        // ---- tracks
        public void SaveTrack(string id, string cameraId, string label, long startUtc, long endUtc, IEnumerable<string> zones, double peakSpeed, string attributesJson)
        {
            Exec(@"INSERT OR REPLACE INTO tracks(id,camera_id,deployment_id,label,start_utc,end_utc,zones,peak_speed_bh_s,attributes_json)
                   VALUES($i,$c,NULL,$l,$s,$e,$z,$p,$a)",
                "$i", id, "$c", cameraId, "$l", label, "$s", startUtc, "$e", endUtc, "$z", string.Join(",", zones), "$p", peakSpeed, "$a", attributesJson);
        }

        // ---- events
        public void UpsertEvent(AiEvent e)
        {
            Exec(@"INSERT INTO events(id,deployment_id,camera_id,start_utc,end_utc,alert,label,icon,severity,score,track_ids,zone,profile,source,nvr_sent,updated_utc)
                   VALUES($i,NULL,$c,$s,$e,$a,$l,$ic,$sv,$sc,$t,$z,$p,$src,0,$u)
                   ON CONFLICT(id) DO UPDATE SET end_utc=$e, label=$l, score=MAX(score,$sc), track_ids=$t, nvr_sent=0, updated_utc=$u",
                "$i", e.Id, "$c", e.CameraId, "$s", e.StartUtc, "$e", e.EndUtc, "$a", e.Alert, "$l", e.Label, "$ic", e.Icon, "$sv", e.Severity, "$sc", e.Score,
                "$t", string.Join(",", e.TrackIds), "$z", e.Zone, "$p", e.Profile, "$src", e.Source, "$u", Crypto.NowMs());
        }

        public List<Dictionary<string, object>> RecentEvents(long sinceUtc, int limit, string cameraId = null)
        {
            return cameraId == null
                ? Query("SELECT * FROM events WHERE start_utc >= $s ORDER BY start_utc DESC LIMIT $n", "$s", sinceUtc, "$n", limit)
                : Query("SELECT * FROM events WHERE start_utc >= $s AND camera_id=$c ORDER BY start_utc DESC LIMIT $n", "$s", sinceUtc, "$c", cameraId, "$n", limit);
        }

        public List<Dictionary<string, object>> UnsentToNvr(int limit) { return Query("SELECT * FROM events WHERE nvr_sent=0 ORDER BY updated_utc LIMIT $n", "$n", limit); }

        public void MarkNvrSent(IEnumerable<string> ids, long upToUpdated)
        {
            lock (gate)
                using (var tx = conn.BeginTransaction())
                {
                    foreach (var id in ids)
                        using (var c = Cmd("UPDATE events SET nvr_sent=1 WHERE id=$i AND updated_utc <= $u", new object[] { "$i", id, "$u", upToUpdated })) { c.Transaction = tx; c.ExecuteNonQuery(); }
                    tx.Commit();
                }
        }

        public void SetReview(string id, string state, string reviewer) { Exec("UPDATE events SET review_state=$s, reviewer=$r, nvr_sent=0, updated_utc=$u WHERE id=$i", "$s", state, "$r", reviewer, "$u", Crypto.NowMs(), "$i", id); }

        // ---- live face watch (FaceWatch.cs). Biometric columns hold Secrets.Protect(base64) values.
        public void InsertWatch(Dictionary<string, object> w)
        {
            Exec(@"INSERT INTO watches(id,label,purpose,basis,reference,government,gov_source,deployment_id,created_by,created_utc,expires_utc,state,photo_sha256,embedding,thumb)
                   VALUES($i,$l,$p,$b,$r,$g,$gs,$d,$cb,$cu,$e,'active',$ph,$em,$th)",
                "$i", w["id"], "$l", w["label"], "$p", w["purpose"], "$b", w["basis"], "$r", w["reference"], "$g", w["government"], "$gs", w["govSource"],
                "$d", w["deploymentId"], "$cb", w["createdBy"], "$cu", w["createdUtc"], "$e", w["expiresUtc"], "$ph", w["photoSha256"], "$em", w["embedding"], "$th", w["thumb"]);
        }

        public Dictionary<string, object> GetWatch(string id) { var r = Query("SELECT * FROM watches WHERE id=$i", "$i", id ?? ""); return r.Count > 0 ? r[0] : null; }
        public List<Dictionary<string, object>> ActiveWatches() { return Query("SELECT * FROM watches WHERE state='active' ORDER BY created_utc"); }
        public List<Dictionary<string, object>> RecentWatches(long sinceUtc)
        {
            return Query("SELECT id,label,purpose,basis,reference,government,gov_source,deployment_id,created_by,created_utc,expires_utc,renewed_by,renewed_utc,renew_basis,renew_reference,state,ended_by,ended_utc,end_reason,photo_sha256 FROM watches WHERE state='active' OR ended_utc >= $s ORDER BY created_utc DESC", "$s", sinceUtc);
        }
        public void RenewWatch(string id, string user, string basis, string reference, long expires)
        {
            Exec("UPDATE watches SET renewed_by=$u, renewed_utc=$t, renew_basis=$b, renew_reference=$r, expires_utc=$e WHERE id=$i AND state='active'",
                "$u", user, "$t", Crypto.NowMs(), "$b", basis, "$r", reference, "$e", expires, "$i", id);
        }
        // Ends a watch and deletes its face data: the embedding, the thumbnail and every alert crop. Returns false if it
        // was not active.
        public bool EndWatch(string id, string user, string reason)
        {
            lock (gate)
                using (var tx = conn.BeginTransaction())
                {
                    int n;
                    using (var c = Cmd("UPDATE watches SET state='ended', ended_by=$u, ended_utc=$t, end_reason=$r, embedding=NULL, thumb=NULL WHERE id=$i AND state='active'",
                        new object[] { "$u", user, "$t", Crypto.NowMs(), "$r", reason, "$i", id })) { c.Transaction = tx; n = c.ExecuteNonQuery(); }
                    using (var c = Cmd("UPDATE watch_alerts SET crop=NULL WHERE watch_id=$i", new object[] { "$i", id })) { c.Transaction = tx; c.ExecuteNonQuery(); }
                    tx.Commit();
                    return n > 0;
                }
        }
        public int CountWatchFaceData(string id)
        {
            return Convert.ToInt32(Scalar("SELECT (SELECT COUNT(*) FROM watches WHERE id=$i AND (embedding IS NOT NULL OR thumb IS NOT NULL)) + (SELECT COUNT(*) FROM watch_alerts WHERE watch_id=$i AND crop IS NOT NULL)", "$i", id));
        }

        public void InsertWatchAlert(string id, string watchId, string cam, long utc, double score, string crop)
        {
            Exec("INSERT INTO watch_alerts(id,watch_id,camera_id,utc,score,crop,state) VALUES($i,$w,$c,$u,$s,$cr,'new')", "$i", id, "$w", watchId, "$c", cam, "$u", utc, "$s", score, "$cr", crop);
        }
        // face watch match times for the NVR's timeline: no crop, no face data
        public List<Dictionary<string, object>> WatchMarks(string cam, long from, long to)
        {
            return Query("SELECT a.id, a.utc, a.score, a.state, w.label, a.watch_id watch FROM watch_alerts a LEFT JOIN watches w ON w.id=a.watch_id " +
                         "WHERE a.camera_id=$c AND a.utc>=$f AND a.utc<$t ORDER BY a.utc LIMIT 500", "$c", cam ?? "", "$f", from, "$t", to);
        }
        public Dictionary<string, object> GetWatchAlert(string id) { var r = Query("SELECT * FROM watch_alerts WHERE id=$i", "$i", id ?? ""); return r.Count > 0 ? r[0] : null; }
        public List<Dictionary<string, object>> WatchAlerts(string watchId)
        {
            return Query("SELECT id,watch_id,camera_id,utc,score,state,reviewer,reviewed_utc,(crop IS NOT NULL) AS has_crop FROM watch_alerts WHERE watch_id=$w ORDER BY utc DESC LIMIT 200", "$w", watchId);
        }
        public bool ReviewWatchAlert(string id, string watchId, string state, string user)
        {
            return Exec("UPDATE watch_alerts SET state=$s, reviewer=$u, reviewed_utc=$t WHERE id=$i AND watch_id=$w", "$s", state, "$u", user, "$t", Crypto.NowMs(), "$i", id, "$w", watchId) > 0;
        }

        public void WatchAudit(string watchId, string action, string user, string label, string basis, string reference, string photoSha, Dictionary<string, object> detail)
        {
            Exec("INSERT INTO watch_audit(utc,watch_id,action,user,label,basis,reference,photo_sha256,detail_json,nvr_sent) VALUES($u,$w,$a,$us,$l,$b,$r,$p,$d,0)",
                "$u", Crypto.NowMs(), "$w", watchId, "$a", action, "$us", user, "$l", label, "$b", basis, "$r", reference, "$p", photoSha, "$d", detail == null ? null : Json.Serialize(detail));
        }
        public List<Dictionary<string, object>> WatchAuditRows(int limit, string watchId = null)
        {
            return watchId == null ? Query("SELECT * FROM watch_audit ORDER BY id DESC LIMIT $n", "$n", limit)
                                   : Query("SELECT * FROM watch_audit WHERE watch_id=$w ORDER BY id DESC LIMIT $n", "$w", watchId, "$n", limit);
        }
        public List<Dictionary<string, object>> UnsentWatchAudit(int limit) { return Query("SELECT * FROM watch_audit WHERE nvr_sent=0 ORDER BY id LIMIT $n", "$n", limit); }
        public void MarkWatchAuditSent(long upToId) { Exec("UPDATE watch_audit SET nvr_sent=1 WHERE id <= $i AND nvr_sent=0", "$i", upToId); }

        // ---- box history (BoxHistory.cs): Brotli'd JSON chunks
        public void SaveBoxChunks(List<(string cam, long start, long end, int frames, byte[] data)> rows)
        {
            lock (gate)
                using (var tx = conn.BeginTransaction())
                {
                    foreach (var r in rows)
                        using (var c = Cmd("INSERT OR REPLACE INTO box_history(camera_id,start_utc,end_utc,frames,data) VALUES($c,$s,$e,$n,$d)",
                            new object[] { "$c", r.cam, "$s", r.start, "$e", r.end, "$n", r.frames, "$d", r.data }))
                        { c.Transaction = tx; c.ExecuteNonQuery(); }
                    tx.Commit();
                }
        }

        // chunks that start between startFrom and to (a chunk is at most BoxHistory.ChunkMs long)
        public List<byte[]> BoxChunks(string cam, long startFrom, long to)
        {
            var l = new List<byte[]>();
            foreach (var r in Query("SELECT data FROM box_history WHERE camera_id=$c AND start_utc>=$f AND start_utc<=$t ORDER BY start_utc", "$c", cam ?? "", "$f", startFrom, "$t", to))
                if (r["data"] is byte[]) l.Add((byte[])r["data"]);
            return l;
        }

        public int PruneBoxes(long beforeUtc) { return Exec("DELETE FROM box_history WHERE end_utc < $b", "$b", beforeUtc); }

        // Events and tracks are kept 24 hours here (with an NVR, tracks with search crops: see Search.cs). Events not yet delivered to a paired NVR are kept up to 7 days.
        public void Prune(bool nvrPaired)
        {
            long day = Crypto.NowMs() - 24L * 3600 * 1000, week = Crypto.NowMs() - 7L * 24 * 3600 * 1000;
            if (nvrPaired) Exec("DELETE FROM events WHERE (start_utc < $d AND nvr_sent=1) OR start_utc < $w", "$d", day, "$w", week);
            else Exec("DELETE FROM events WHERE start_utc < $d", "$d", day);
            // with an NVR, tracks that have search crops follow the search retention instead (Search.cs)
            if (nvrPaired) Exec("DELETE FROM tracks WHERE end_utc < $d AND NOT EXISTS (SELECT 1 FROM crops c WHERE c.track_id = tracks.id)", "$d", day);
            else Exec("DELETE FROM tracks WHERE end_utc < $d", "$d", day);
            Exec("DELETE FROM ai_summaries WHERE end_utc < $w", "$w", week);
        }

        // ---- language model (Llm.cs, Narrator.cs): probed models, AI descriptions on events, periodic summaries
        void MigrateLlm()
        {
            foreach (var col in new[] { "kind TEXT", "vision INTEGER", "vision_known INTEGER", "loaded TEXT", "cloud INTEGER", "cloud_reason TEXT" })
                try { Exec("ALTER TABLE ai_models ADD COLUMN " + col); } catch (SqliteException) { }   // already there
            Exec(@"CREATE TABLE IF NOT EXISTS ai_summaries (id TEXT PRIMARY KEY, start_utc INTEGER, end_utc INTEGER, minutes INTEGER, text TEXT,
    event_ids TEXT, counts_json TEXT, model TEXT, latency_ms INTEGER, error TEXT, nvr_sent INTEGER DEFAULT 0, created_utc INTEGER);
CREATE INDEX IF NOT EXISTS ai_summaries_end ON ai_summaries(end_utc);");
        }

        public void SaveAiModels(string endpoint, string kind, List<LlmModel> models)
        {
            long now = Crypto.NowMs();
            lock (gate)
                using (var tx = conn.BeginTransaction())
                {
                    // models gone from the server are dropped; the others keep their capability check (accepts_video,
                    // max_images, avg_sec, overrides: DbBehaviour.cs)
                    var keep = new List<string>(); foreach (var m in models) keep.Add(m.Id);
                    using (var c = Cmd("DELETE FROM ai_models WHERE endpoint=$e AND model NOT IN (SELECT value FROM json_each($l))", new object[] { "$e", endpoint, "$l", Json.Serialize(keep) })) { c.Transaction = tx; c.ExecuteNonQuery(); }
                    foreach (var m in models)
                        using (var c = Cmd(@"INSERT INTO ai_models(endpoint,model,accepts_video,max_images,context_len,probed_utc,kind,vision,vision_known,loaded,cloud,cloud_reason)
                                             VALUES($e,$m,0,$mi,$cl,$u,$k,$v,$vk,$l,$c,$cr)
                                             ON CONFLICT(endpoint,model) DO UPDATE SET context_len=CASE WHEN $cl > 0 THEN $cl ELSE context_len END, probed_utc=$u, kind=$k,
                                                 vision=$v, vision_known=$vk, loaded=$l, cloud=$c, cloud_reason=$cr,
                                                 max_images=CASE WHEN caps_utc IS NULL THEN $mi ELSE max_images END",
                            new object[] { "$e", endpoint, "$m", m.Id, "$mi", m.Vision ? 1 : 0, "$cl", m.ContextLen, "$u", now, "$k", kind, "$v", m.Vision ? 1 : 0,
                                           "$vk", m.VisionKnown ? 1 : 0, "$l", m.Loaded, "$c", m.Cloud ? 1 : 0, "$cr", m.CloudReason }))
                        { c.Transaction = tx; c.ExecuteNonQuery(); }
                    tx.Commit();
                }
        }

        public List<Dictionary<string, object>> AiModels(string endpoint) { return Query("SELECT * FROM ai_models WHERE endpoint=$e ORDER BY model", "$e", endpoint ?? ""); }

        public Dictionary<string, object> AiModel(string endpoint, string model)
        {
            var r = Query("SELECT * FROM ai_models WHERE endpoint=$e AND model=$m", "$e", endpoint ?? "", "$m", model ?? "");
            return r.Count > 0 ? r[0] : null;
        }

        // An AI description for an event: stored with it and re-sent to the NVR.
        public void SetEventAi(string id, string aiJson) { Exec("UPDATE events SET ai_json=$a, nvr_sent=0, updated_utc=$u WHERE id=$i", "$a", aiJson, "$u", Crypto.NowMs(), "$i", id); }

        public List<Dictionary<string, object>> EventsBetween(long from, long to)
        {
            return Query("SELECT id,camera_id,start_utc,end_utc,alert,label,severity,zone,score,track_ids,review_state,ai_json FROM events WHERE start_utc >= $f AND start_utc < $t ORDER BY start_utc", "$f", from, "$t", to);
        }

        public void SaveSummary(Dictionary<string, object> s)
        {
            Exec(@"INSERT OR REPLACE INTO ai_summaries(id,start_utc,end_utc,minutes,text,event_ids,counts_json,model,latency_ms,error,nvr_sent,created_utc)
                   VALUES($i,$s,$e,$m,$t,$ev,$c,$mo,$l,$er,0,$u)",
                "$i", s["id"], "$s", s["startUtc"], "$e", s["endUtc"], "$m", s["minutes"], "$t", s["text"], "$ev", s["eventIds"], "$c", s["counts"],
                "$mo", s["model"], "$l", s["latencyMs"], "$er", s["error"], "$u", Crypto.NowMs());
        }

        public List<Dictionary<string, object>> Summaries(int limit) { return Query("SELECT * FROM ai_summaries ORDER BY end_utc DESC LIMIT $n", "$n", limit); }
        public List<Dictionary<string, object>> UnsentSummaries(int limit) { return Query("SELECT * FROM ai_summaries WHERE nvr_sent=0 ORDER BY end_utc LIMIT $n", "$n", limit); }
        public void MarkSummariesSent(IEnumerable<string> ids) { foreach (var id in ids) Exec("UPDATE ai_summaries SET nvr_sent=1 WHERE id=$i", "$i", id); }
    }

    public class ProfileRow
    {
        public long Id;
        public string CameraId, Profile = "event_space", SceneText;
        public double Fps = 5;
        public bool Enabled = true;
        public Dictionary<string, object> Sensitivity = new Dictionary<string, object>();   // alert -> "low" | "normal" | "high" | "off"
        public Dictionary<string, object> Settings = new Dictionary<string, object>();      // profile options (e.g. emergencyMinutes, openHour, closeHour)
        public List<ZoneRow> Zones = new List<ZoneRow>();
        static readonly JsonCompat Json = new JsonCompat();

        public static ProfileRow From(Dictionary<string, object> r)
        {
            var p = new ProfileRow
            {
                Id = Convert.ToInt64(r["id"]), CameraId = (string)r["camera_id"], Profile = (string)r["profile"], SceneText = r["scene_text"] as string,
                Fps = r["fps"] == null ? 5 : Convert.ToDouble(r["fps"], CultureInfo.InvariantCulture), Enabled = r["enabled"] == null || Convert.ToInt64(r["enabled"]) != 0
            };
            try { if (r["sensitivity_json"] is string s && s.Length > 0) p.Sensitivity = Json.Deserialize<Dictionary<string, object>>(s); } catch { }
            try { if (r["settings_json"] is string s && s.Length > 0) p.Settings = Json.Deserialize<Dictionary<string, object>>(s); } catch { }
            return p;
        }

        public Dictionary<string, object> ToDict()
        {
            var zl = new List<object>();
            foreach (var z in Zones) zl.Add(z.ToDict());
            return new Dictionary<string, object> {
                { "id", Id }, { "cameraId", CameraId }, { "profile", Profile }, { "fps", Fps }, { "enabled", Enabled },
                { "sensitivity", Sensitivity }, { "settings", Settings }, { "sceneText", SceneText }, { "zones", zl } };
        }
    }

    public class ZoneRow
    {
        public long Id;
        public string Name, Kind = "zone";   // zone | line | door | outofsight
        public List<PointF> Points = new List<PointF>();
        static readonly JsonCompat Json = new JsonCompat();

        public static ZoneRow From(Dictionary<string, object> r)
        {
            var z = new ZoneRow { Id = Convert.ToInt64(r["id"]), Name = r["name"] as string, Kind = (string)r["kind"] };
            try { z.Points = ParsePoints(Json.Deserialize<List<Dictionary<string, object>>>((string)r["polygon_json"])); } catch { }
            return z;
        }

        public static List<PointF> ParsePoints(List<Dictionary<string, object>> l)
        {
            var pts = new List<PointF>();
            foreach (var d in l)
                pts.Add(new PointF(Clamp01(Convert.ToDouble(d["x"], CultureInfo.InvariantCulture)), Clamp01(Convert.ToDouble(d["y"], CultureInfo.InvariantCulture))));
            return pts;
        }

        static double Clamp01(double v) { return v < 0 ? 0 : v > 1 ? 1 : v; }

        public List<object> PointsAsList()
        {
            var l = new List<object>();
            foreach (var p in Points) l.Add(new Dictionary<string, object> { { "x", Math.Round(p.X, 4) }, { "y", Math.Round(p.Y, 4) } });
            return l;
        }

        public Dictionary<string, object> ToDict() { return new Dictionary<string, object> { { "id", Id }, { "name", Name }, { "kind", Kind }, { "points", PointsAsList() } }; }
    }
}
