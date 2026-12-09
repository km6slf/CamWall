// CamWall NVR - nvr.db: SQLite in WAL mode. Media lives on disk; the database holds paths and metadata.
// All times are UTC milliseconds. Migrations are numbered and recorded in schema_version.
using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;

namespace CamWall.Nvr
{
    public class NvrDb : IDisposable
    {
        readonly object gate = new object();
        SqliteConnection conn;
        public string Path { get; private set; }

        // Each entry is one migration; never edit a shipped one, add a new one instead.
        static readonly string[] Migrations = {
            // 1: milestone 1 tables (see the spec's "Data model and APIs")
            @"
CREATE TABLE cameras(id TEXT PRIMARY KEY, name TEXT, record_mode TEXT, stream TEXT, profile TEXT, tz TEXT,
    version INTEGER, synced_utc INTEGER, data TEXT);
CREATE TABLE accounts(user TEXT PRIMARY KEY COLLATE NOCASE, role TEXT, permissions TEXT, password_hash TEXT, salt TEXT,
    stamp TEXT, synced_utc INTEGER);
CREATE TABLE deployments(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, location TEXT, start_utc INTEGER, end_utc INTEGER,
    tz TEXT, agency TEXT, is_government INTEGER DEFAULT 0, races_contact TEXT, net_control TEXT,
    face_mode TEXT DEFAULT 'off', face_basis TEXT, face_ref TEXT, ai_on INTEGER DEFAULT 0,
    retention_days INTEGER DEFAULT 30, hold INTEGER DEFAULT 0, state TEXT DEFAULT 'plan',
    created_utc INTEGER, started_utc INTEGER, closed_utc INTEGER, deleted_utc INTEGER,
    time_confirm TEXT, waivers TEXT, notes TEXT);
CREATE TABLE deployment_cameras(deployment_id INTEGER NOT NULL, camera_id TEXT NOT NULL, position TEXT, profile_id TEXT,
    record_mode TEXT, notes TEXT, PRIMARY KEY(deployment_id, camera_id));
CREATE TABLE segments(id INTEGER PRIMARY KEY AUTOINCREMENT, camera_id TEXT NOT NULL, stream TEXT NOT NULL,
    start_utc INTEGER NOT NULL, end_utc INTEGER NOT NULL, path TEXT NOT NULL, bytes INTEGER, codec TEXT, mime TEXT,
    width INTEGER, height INTEGER, keyframes INTEGER, init_bytes INTEGER, source TEXT DEFAULT 'nvr', motion REAL,
    encoder TEXT, bitrate INTEGER, frames INTEGER, transcoded INTEGER DEFAULT 0);
CREATE INDEX segments_copy ON segments(encoder, transcoded);
CREATE INDEX segments_cam ON segments(camera_id, stream, start_utc);
CREATE INDEX segments_start ON segments(start_utc);
CREATE TABLE gaps(id INTEGER PRIMARY KEY AUTOINCREMENT, camera_id TEXT NOT NULL, stream TEXT, start_utc INTEGER NOT NULL,
    end_utc INTEGER, reason TEXT);
CREATE INDEX gaps_cam ON gaps(camera_id, start_utc);
CREATE TABLE clock_offsets(id INTEGER PRIMARY KEY AUTOINCREMENT, camera_id TEXT NOT NULL, measured_utc INTEGER NOT NULL,
    offset_ms INTEGER NOT NULL, method TEXT, interval_id INTEGER, keeper TEXT, synced INTEGER DEFAULT 0, tz TEXT);
CREATE INDEX clock_cam ON clock_offsets(camera_id, measured_utc);
CREATE TABLE events(id INTEGER PRIMARY KEY AUTOINCREMENT, ext_id TEXT, source TEXT, deployment_id INTEGER, camera_id TEXT,
    start_utc INTEGER, end_utc INTEGER, alert TEXT, severity TEXT, score REAL, track_ids TEXT,
    review_state TEXT DEFAULT 'New', reviewer TEXT, reviewed_utc INTEGER, ai_json TEXT, created_utc INTEGER);
CREATE UNIQUE INDEX events_ext ON events(source, ext_id);
CREATE INDEX events_cam ON events(camera_id, start_utc);
CREATE TABLE summaries(id INTEGER PRIMARY KEY AUTOINCREMENT, deployment_id INTEGER, level TEXT, start_utc INTEGER,
    end_utc INTEGER, text TEXT, event_ids TEXT);
CREATE TABLE notes(id INTEGER PRIMARY KEY AUTOINCREMENT, deployment_id INTEGER, camera_id TEXT, utc INTEGER, author TEXT, text TEXT);
CREATE TABLE audit(id INTEGER PRIMARY KEY AUTOINCREMENT, utc INTEGER, user TEXT, action TEXT, detail_json TEXT);
CREATE TABLE exports(id INTEGER PRIMARY KEY AUTOINCREMENT, deployment_id INTEGER, kind TEXT, path TEXT, sha256 TEXT,
    created_utc INTEGER, created_by TEXT, camera_id TEXT, start_utc INTEGER, end_utc INTEGER, bytes INTEGER);
",
            // 2: conditional main stream (main_when: always | motion | alerts | either); held = recorded, kept only if a trigger needs it
            @"
ALTER TABLE deployment_cameras ADD COLUMN main_when TEXT;
ALTER TABLE segments ADD COLUMN held INTEGER DEFAULT 0;
CREATE INDEX segments_held ON segments(held, end_utc);
",
            // 3: per-deployment storage limit (GB; NULL = none) and what to do when it's reached ('thin' or 'stop')
            @"
ALTER TABLE deployments ADD COLUMN storage_gb REAL;
ALTER TABLE deployments ADD COLUMN when_full TEXT DEFAULT 'priority';
",
            // 4: SD-card import and fetch, audio, body re-identification setting, the time source at start, shift
            // summaries, and the outbox for calls to CamWall AI that must not be lost (retention deletions)
            @"
ALTER TABLE deployments ADD COLUMN reid_allowed INTEGER;
ALTER TABLE deployments ADD COLUMN time_source TEXT;
ALTER TABLE deployments ADD COLUMN summary_state TEXT;
ALTER TABLE segments ADD COLUMN audio TEXT;
ALTER TABLE segments ADD COLUMN time_unverified INTEGER DEFAULT 0;
ALTER TABLE segments ADD COLUMN import_id INTEGER;
CREATE TABLE imports(id INTEGER PRIMARY KEY AUTOINCREMENT, deployment_id INTEGER, camera_id TEXT, stream TEXT, source TEXT, path TEXT,
    state TEXT, tz TEXT, time_basis TEXT, created_utc INTEGER, created_by TEXT, started_utc INTEGER, finished_utc INTEGER,
    files INTEGER DEFAULT 0, files_done INTEGER DEFAULT 0, bytes INTEGER DEFAULT 0, bytes_done INTEGER DEFAULT 0,
    segments INTEGER DEFAULT 0, skipped INTEGER DEFAULT 0, unverified INTEGER DEFAULT 0, error TEXT, options TEXT);
CREATE TABLE import_files(id INTEGER PRIMARY KEY AUTOINCREMENT, import_id INTEGER NOT NULL, name TEXT, path TEXT, camera_id TEXT,
    bytes INTEGER, state TEXT, time_from TEXT, camera_local TEXT, camera_utc INTEGER, start_utc INTEGER, end_utc INTEGER,
    offset_ms INTEGER, interval_id INTEGER, pieces INTEGER, unverified INTEGER DEFAULT 0, segments INTEGER DEFAULT 0, note TEXT, error TEXT);
CREATE INDEX import_files_imp ON import_files(import_id);
CREATE TABLE sd_fetches(id INTEGER PRIMARY KEY AUTOINCREMENT, event_id INTEGER, camera_id TEXT NOT NULL, start_utc INTEGER, end_utc INTEGER,
    state TEXT, method TEXT, attempts INTEGER DEFAULT 0, next_utc INTEGER, error TEXT, created_utc INTEGER, done_utc INTEGER,
    bytes INTEGER, segments INTEGER, uri TEXT);
CREATE UNIQUE INDEX sd_fetches_event ON sd_fetches(event_id);
CREATE TABLE svc_outbox(id INTEGER PRIMARY KEY AUTOINCREMENT, kind TEXT NOT NULL, path TEXT NOT NULL, body TEXT, created_utc INTEGER,
    attempts INTEGER DEFAULT 0, next_utc INTEGER, last_error TEXT);
CREATE INDEX summaries_dep ON summaries(deployment_id, level, start_utc);
ALTER TABLE deployments ADD COLUMN jurisdiction TEXT;
ALTER TABLE deployments ADD COLUMN face_ack TEXT;
ALTER TABLE deployments ADD COLUMN llm TEXT;
ALTER TABLE deployments ADD COLUMN report_json TEXT;
CREATE TABLE usb_exports(id INTEGER PRIMARY KEY AUTOINCREMENT, deployment_id INTEGER NOT NULL, target TEXT, folder TEXT, state TEXT,
    files INTEGER DEFAULT 0, files_done INTEGER DEFAULT 0, bytes INTEGER DEFAULT 0, bytes_done INTEGER DEFAULT 0, verified INTEGER DEFAULT 0,
    error TEXT, created_utc INTEGER, created_by TEXT, finished_utc INTEGER, manifest_sha256 TEXT);
",
            // 5: which recorder run a segment came from, where it starts on that run's timeline (s), and a hash of its
            // init part: HLS joins consecutive segments of one run without a discontinuity
            @"
ALTER TABLE segments ADD COLUMN run_id TEXT;
ALTER TABLE segments ADD COLUMN media_start REAL;
ALTER TABLE segments ADD COLUMN init_hash TEXT;
",
        };

        public void Open(string path)
        {
            Path = path;
            conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Private }.ToString());
            conn.Open();
            Exec("PRAGMA journal_mode=WAL");
            Exec("PRAGMA synchronous=NORMAL");
            Exec("PRAGMA busy_timeout=5000");
            Migrate();
        }

        public int Version { get { return Convert.ToInt32(Scalar("SELECT COALESCE(MAX(version),0) FROM schema_version")); } }

        void Migrate()
        {
            Exec("CREATE TABLE IF NOT EXISTS schema_version(version INTEGER NOT NULL)");
            int have = Version;
            for (int v = have + 1; v <= Migrations.Length; v++)
                lock (gate)
                    using (var tx = conn.BeginTransaction())
                    {
                        using (var cmd = conn.CreateCommand()) { cmd.Transaction = tx; cmd.CommandText = Migrations[v - 1]; cmd.ExecuteNonQuery(); }
                        using (var cmd = conn.CreateCommand()) { cmd.Transaction = tx; cmd.CommandText = "INSERT INTO schema_version(version) VALUES(" + v + ")"; cmd.ExecuteNonQuery(); }
                        tx.Commit();
                    }
        }

        SqliteCommand Cmd(string sql, object[] args)
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            for (int i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue("@p" + i, args[i] ?? DBNull.Value);
            return cmd;
        }

        // Parameters are @p0, @p1, ... in the order given.
        public int Exec(string sql, params object[] args) { lock (gate) using (var c = Cmd(sql, args)) return c.ExecuteNonQuery(); }

        public long Insert(string sql, params object[] args)
        {
            lock (gate)
            {
                using (var c = Cmd(sql, args)) c.ExecuteNonQuery();
                using (var c = Cmd("SELECT last_insert_rowid()", new object[0])) return Convert.ToInt64(c.ExecuteScalar());
            }
        }

        public object Scalar(string sql, params object[] args)
        {
            lock (gate) using (var c = Cmd(sql, args)) { var v = c.ExecuteScalar(); return v == DBNull.Value ? null : v; }
        }

        public long Long(string sql, params object[] args) { var v = Scalar(sql, args); return v == null ? 0 : Convert.ToInt64(v); }

        public List<Dictionary<string, object>> Query(string sql, params object[] args)
        {
            var list = new List<Dictionary<string, object>>();
            lock (gate)
                using (var c = Cmd(sql, args))
                using (var r = c.ExecuteReader())
                    while (r.Read())
                    {
                        var d = new Dictionary<string, object>(r.FieldCount);
                        for (int i = 0; i < r.FieldCount; i++) d[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
                        list.Add(d);
                    }
            return list;
        }

        public Dictionary<string, object> Row(string sql, params object[] args) { var l = Query(sql, args); return l.Count > 0 ? l[0] : null; }

        // Run several statements atomically.
        public void Tx(Action body)
        {
            lock (gate)
            {
                Exec("BEGIN IMMEDIATE");
                try { body(); Exec("COMMIT"); }
                catch { try { Exec("ROLLBACK"); } catch { } throw; }
            }
        }

        public void Audit(string user, string action, object detail)
        {
            try { Exec("INSERT INTO audit(utc,user,action,detail_json) VALUES(@p0,@p1,@p2,@p3)", Crypto.NowMs(), user ?? "system", action, detail == null ? null : new JsonCompat().Serialize(detail)); }
            catch { }
        }

        public void Dispose() { lock (gate) { if (conn != null) { conn.Dispose(); conn = null; } } }
    }
}
