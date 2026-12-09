// CamWall AI - the search tables in ai.db (their own connection, WAL mode like AiDb), and the in-memory vector index.
//
//   crops               2-3 best crops per track: JPEG path (under data/search/crops), quality, clothing attributes,
//                       SigLIP embedding (768 x float16) and the optional re-identification embedding (512 x float16)
//   faces               up to 3 SFace embeddings per track (128 numbers) while the camera's deployment has face search on;
//                       embedding and 112 px face thumbnail encrypted with Secrets
//   search_deployments  the NVR's deployment policies as last seen (id, name, government, face mode and basis, re-id)
//   search_audit        every search, re-identification, face search, mode change and result opened (copied to the NVR)
//   face_searches       one row per face search: who, mode, basis, photo SHA-256 and the matches' track ids and scores
//                       (no photo, no embedding); deleted after 48 hours
// The tracks table (Db.cs) gets deployment_id and attributes_json for tracks that have crops.
//
// Vector search: brute-force cosine over float16 vectors held in memory (VecIndex). sqlite-vec (MIT/Apache-2.0, so
// GPL-compatible) was not used: it is a native loadable extension that would have to ship per platform next to
// Microsoft.Data.Sqlite's own SQLite build, while a scan of 100,000 crops x 768 numbers takes tens of milliseconds
// (docs/search.md has the measurement). Candidates are narrowed in SQLite first (time, camera, deployment, attributes).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace CamWall.Ai
{
    public class SearchDb : IDisposable
    {
        readonly SqliteConnection conn;
        readonly object gate = new object();
        static readonly JsonCompat Json = new JsonCompat();

        public SearchDb(string path)
        {
            conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Private }.ToString());
            conn.Open();
            Exec("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;");
            Init();
        }

        // The search tables: created here (CREATE TABLE IF NOT EXISTS), not in AiDb's list.
        void Init()
        {
            Exec(@"
CREATE TABLE IF NOT EXISTS crops (id TEXT PRIMARY KEY, track_id TEXT NOT NULL, camera_id TEXT, deployment_id TEXT, label TEXT, utc INTEGER,
    path TEXT, w INTEGER, h INTEGER, box TEXT, quality REAL, upper TEXT, lower TEXT, hat REAL, bag REAL, attrs_json TEXT, hist BLOB,
    embedding BLOB, reid BLOB, bytes INTEGER);
CREATE INDEX IF NOT EXISTS crops_track ON crops(track_id);
CREATE INDEX IF NOT EXISTS crops_cam_time ON crops(camera_id, utc);
CREATE INDEX IF NOT EXISTS crops_time ON crops(utc);
CREATE TABLE IF NOT EXISTS faces (id TEXT PRIMARY KEY, track_id TEXT NOT NULL, camera_id TEXT, deployment_id TEXT, utc INTEGER, quality REAL,
    embedding TEXT, thumb TEXT);
CREATE INDEX IF NOT EXISTS faces_track ON faces(track_id);
CREATE INDEX IF NOT EXISTS faces_dep ON faces(deployment_id, utc);
CREATE TABLE IF NOT EXISTS search_deployments (id TEXT PRIMARY KEY, name TEXT, state TEXT, is_government INTEGER, face_mode TEXT, face_basis TEXT,
    face_ref TEXT, reid_allowed INTEGER, start_utc INTEGER, end_utc INTEGER, seen_utc INTEGER, jurisdiction TEXT, face_ack INTEGER);
CREATE TABLE IF NOT EXISTS face_profiles (id TEXT PRIMARY KEY, label TEXT, purpose TEXT, deployment_id TEXT, created_by TEXT, created_utc INTEGER, expires_utc INTEGER);
CREATE TABLE IF NOT EXISTS face_photos (id TEXT PRIMARY KEY, kind TEXT NOT NULL, owner_id TEXT NOT NULL, utc INTEGER, photo_sha256 TEXT, embedding TEXT, thumb TEXT, quality_json TEXT);
CREATE INDEX IF NOT EXISTS face_photos_owner ON face_photos(kind, owner_id);
CREATE TABLE IF NOT EXISTS search_meta (k TEXT PRIMARY KEY, v TEXT);
CREATE TABLE IF NOT EXISTS search_audit (id INTEGER PRIMARY KEY AUTOINCREMENT, utc INTEGER, user TEXT, action TEXT, detail_json TEXT, nvr_sent INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS face_searches (id TEXT PRIMARY KEY, utc INTEGER, user TEXT, mode TEXT, deployment_id TEXT, basis TEXT, reference TEXT,
    photo_sha256 TEXT, results_json TEXT, expires_utc INTEGER);
");
        }

        public void Dispose() { lock (gate) conn.Dispose(); }

        void Exec(string sql) { lock (gate) using (var c = conn.CreateCommand()) { c.CommandText = sql; c.ExecuteNonQuery(); } }
        int Exec(string sql, params object[] kv) { lock (gate) using (var c = Cmd(sql, kv)) return c.ExecuteNonQuery(); }
        SqliteCommand Cmd(string sql, object[] kv)
        {
            var c = conn.CreateCommand();
            c.CommandText = sql;
            for (int i = 0; i + 1 < kv.Length; i += 2) c.Parameters.AddWithValue((string)kv[i], kv[i + 1] ?? DBNull.Value);
            return c;
        }
        public List<Dictionary<string, object>> Query(string sql, params object[] kv)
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

        // ---- float16 vectors
        public static byte[] F16(float[] v)
        {
            if (v == null) return null;
            var b = new byte[v.Length * 2];
            for (int i = 0; i < v.Length; i++) { ushort h = BitConverter.HalfToUInt16Bits((Half)v[i]); b[2 * i] = (byte)h; b[2 * i + 1] = (byte)(h >> 8); }
            return b;
        }
        public static Half[] HalfOf(byte[] b)
        {
            if (b == null || b.Length % 2 != 0) return null;
            var v = new Half[b.Length / 2];
            for (int i = 0; i < v.Length; i++) v[i] = BitConverter.UInt16BitsToHalf((ushort)(b[2 * i] | (b[2 * i + 1] << 8)));
            return v;
        }

        // ---- tracks (the table belongs to Db.cs; search adds deployment and attributes)
        public void TouchTrack(string id, string cam, string dep, string label, long start, long end, string zones)
        {
            lock (gate)
                using (var tx = conn.BeginTransaction())
                {
                    using (var c = Cmd("INSERT OR IGNORE INTO tracks(id,camera_id,deployment_id,label,start_utc,end_utc,zones) VALUES($i,$c,$d,$l,$s,$e,$z)",
                        new object[] { "$i", id, "$c", cam, "$d", dep, "$l", label, "$s", start, "$e", end, "$z", zones })) { c.Transaction = tx; c.ExecuteNonQuery(); }
                    using (var c = Cmd("UPDATE tracks SET end_utc=MAX(COALESCE(end_utc,0),$e), deployment_id=COALESCE(deployment_id,$d), zones=COALESCE($z,zones) WHERE id=$i",
                        new object[] { "$i", id, "$e", end, "$d", dep, "$z", zones })) { c.Transaction = tx; c.ExecuteNonQuery(); }
                    tx.Commit();
                }
        }
        public void SetTrackExtras(string id, string dep, string attrsJson)
        {
            Exec("UPDATE tracks SET deployment_id=COALESCE($d,deployment_id), attributes_json=COALESCE($a,attributes_json) WHERE id=$i", "$i", id, "$d", dep, "$a", attrsJson);
        }
        public Dictionary<string, object> Track(string id) { var r = Query("SELECT * FROM tracks WHERE id=$i", "$i", id ?? ""); return r.Count > 0 ? r[0] : null; }

        // ---- crops
        public void InsertCrop(Dictionary<string, object> c)
        {
            Exec(@"INSERT OR REPLACE INTO crops(id,track_id,camera_id,deployment_id,label,utc,path,w,h,box,quality,upper,lower,hat,bag,attrs_json,hist,embedding,reid,bytes)
                   VALUES($id,$t,$c,$d,$l,$u,$p,$w,$h,$b,$q,$up,$lo,$ha,$ba,$a,$hi,$e,$r,$by)",
                "$id", c["id"], "$t", c["track"], "$c", c["camera"], "$d", c["deployment"], "$l", c["label"], "$u", c["utc"], "$p", c["path"], "$w", c["w"], "$h", c["h"],
                "$b", c["box"], "$q", c["quality"], "$up", c["upper"], "$lo", c["lower"], "$ha", c["hat"], "$ba", c["bag"], "$a", c["attrs"], "$hi", c["hist"],
                "$e", c["embedding"], "$r", c["reid"], "$by", c["bytes"]);
        }
        public Dictionary<string, object> Crop(string id) { var r = Query("SELECT id,track_id,camera_id,deployment_id,label,utc,path,w,h,quality,upper,lower,hat,bag,attrs_json FROM crops WHERE id=$i", "$i", id ?? ""); return r.Count > 0 ? r[0] : null; }
        public List<Dictionary<string, object>> CropsOfTrack(string track) { return Query("SELECT id,utc,path,quality,upper,lower,hat,bag,attrs_json,w,h FROM crops WHERE track_id=$t ORDER BY utc", "$t", track ?? ""); }
        public void DeleteCrop(string id) { Exec("DELETE FROM crops WHERE id=$i", "$i", id); }
        public List<Dictionary<string, object>> AllCropVectors() { return Query("SELECT id,track_id,camera_id,deployment_id,label,utc,upper,lower,hat,bag,hist,embedding,reid,box FROM crops"); }
        // when a track was last seen (its end, extended when a later track of a parked vehicle is linked to it), or 0
        public long TrackEnd(string id) { var r = Query("SELECT end_utc FROM tracks WHERE id=$i", "$i", id ?? ""); return r.Count > 0 && r[0]["end_utc"] != null ? Convert.ToInt64(r[0]["end_utc"]) : 0; }

        // the crops (id, path) and faces of a camera in a span, for retention deletes; camera null = all cameras
        public List<Dictionary<string, object>> CropsIn(string cam, long from, long to, string dep)
        {
            if (dep != null) return Query("SELECT id,path,track_id FROM crops WHERE deployment_id=$d", "$d", dep);
            return cam == null ? Query("SELECT id,path,track_id FROM crops WHERE utc>=$f AND utc<$t", "$f", from, "$t", to)
                               : Query("SELECT id,path,track_id FROM crops WHERE camera_id=$c AND utc>=$f AND utc<$t", "$c", cam, "$f", from, "$t", to);
        }

        // Deletes crops, faces and tracks of a camera (or all) in [from, to), or of a deployment. Tracks go when they
        // started in the span, or have no crop left and ended in it. Returns (crops, faces, tracks).
        public (int, int, int) DeleteSpan(string cam, long from, long to, string dep)
        {
            int c, f, t;
            lock (gate)
                using (var tx = conn.BeginTransaction())
                {
                    Func<string, object[], int> run = (sql, kv) => { using (var cmd = Cmd(sql, kv)) { cmd.Transaction = tx; return cmd.ExecuteNonQuery(); } };
                    if (dep != null)
                    {
                        c = run("DELETE FROM crops WHERE deployment_id=$d", new object[] { "$d", dep });
                        f = run("DELETE FROM faces WHERE deployment_id=$d", new object[] { "$d", dep });
                        t = run("DELETE FROM tracks WHERE deployment_id=$d", new object[] { "$d", dep });
                    }
                    else
                    {
                        string cw = cam == null ? "" : " AND camera_id=$c";
                        var kv = new object[] { "$c", cam, "$f", from, "$t", to };
                        c = run("DELETE FROM crops WHERE utc>=$f AND utc<$t" + cw, kv);
                        f = run("DELETE FROM faces WHERE utc>=$f AND utc<$t" + cw, kv);
                        t = run("DELETE FROM tracks WHERE ((start_utc>=$f AND start_utc<$t) OR (end_utc>=$f AND end_utc<$t AND NOT EXISTS (SELECT 1 FROM crops k WHERE k.track_id=tracks.id)))" + cw, kv);
                    }
                    tx.Commit();
                }
            return (c, f, t);
        }

        // ---- faces
        public void InsertFace(string id, string track, string cam, string dep, long utc, double quality, string sealedEmb, string sealedThumb)
        {
            Exec("INSERT OR REPLACE INTO faces(id,track_id,camera_id,deployment_id,utc,quality,embedding,thumb) VALUES($i,$t,$c,$d,$u,$q,$e,$th)",
                "$i", id, "$t", track, "$c", cam, "$d", dep, "$u", utc, "$q", quality, "$e", sealedEmb, "$th", sealedThumb);
        }
        public void DeleteFace(string id) { Exec("DELETE FROM faces WHERE id=$i", "$i", id); }
        public List<Dictionary<string, object>> FacesOf(string dep) { return Query("SELECT id,track_id,camera_id,deployment_id,utc,quality,embedding FROM faces WHERE deployment_id=$d", "$d", dep ?? ""); }
        public Dictionary<string, object> Face(string id) { var r = Query("SELECT * FROM faces WHERE id=$i", "$i", id ?? ""); return r.Count > 0 ? r[0] : null; }
        public int FaceCount(string dep = null) { return Convert.ToInt32(dep == null ? Scalar("SELECT COUNT(*) FROM faces") : Scalar("SELECT COUNT(*) FROM faces WHERE deployment_id=$d", "$d", dep)); }

        // ---- deployments as the NVR describes them
        public void SaveDeployment(Dictionary<string, object> d)
        {
            Exec(@"INSERT INTO search_deployments(id,name,state,is_government,face_mode,face_basis,face_ref,reid_allowed,start_utc,end_utc,seen_utc,jurisdiction,face_ack)
                   VALUES($i,$n,$s,$g,$fm,$fb,$fr,$r,$st,$en,$u,$j,$a)
                   ON CONFLICT(id) DO UPDATE SET name=$n,state=$s,is_government=$g,face_mode=$fm,face_basis=$fb,face_ref=$fr,reid_allowed=$r,start_utc=$st,end_utc=$en,seen_utc=$u,jurisdiction=$j,face_ack=$a",
                "$j", d["jurisdiction"], "$a", d["faceAck"],
                "$i", d["id"], "$n", d["name"], "$s", d["state"], "$g", d["isGovernment"], "$fm", d["faceMode"], "$fb", d["faceBasis"], "$fr", d["faceRef"],
                "$r", d["reidAllowed"], "$st", d["startUtc"], "$en", d["endUtc"], "$u", Crypto.NowMs());
        }
        public Dictionary<string, object> Deployment(string id) { var r = Query("SELECT * FROM search_deployments WHERE id=$i", "$i", id ?? ""); return r.Count > 0 ? r[0] : null; }
        public List<Dictionary<string, object>> Deployments() { return Query("SELECT * FROM search_deployments ORDER BY seen_utc DESC LIMIT 50"); }

        // ---- audit
        public long Audit(string user, string action, Dictionary<string, object> detail)
        {
            lock (gate)
            {
                Exec("INSERT INTO search_audit(utc,user,action,detail_json,nvr_sent) VALUES($u,$us,$a,$d,0)", "$u", Crypto.NowMs(), "$us", user, "$a", action, "$d", Json.Serialize(detail ?? new Dictionary<string, object>()));
                return Convert.ToInt64(Scalar("SELECT last_insert_rowid()"));
            }
        }
        public List<Dictionary<string, object>> AuditRows(int limit) { return Query("SELECT * FROM search_audit ORDER BY id DESC LIMIT $n", "$n", limit); }
        public List<Dictionary<string, object>> UnsentAudit(int limit) { return Query("SELECT * FROM search_audit WHERE nvr_sent=0 ORDER BY id LIMIT $n", "$n", limit); }
        public void MarkAuditSent(long id) { Exec("UPDATE search_audit SET nvr_sent=1 WHERE id=$i", "$i", id); }

        // ---- face searches (no photo, no embedding)
        public void SaveFaceSearch(string id, string user, string mode, string dep, string basis, string reference, string sha, string resultsJson)
        {
            long now = Crypto.NowMs();
            Exec("INSERT INTO face_searches(id,utc,user,mode,deployment_id,basis,reference,photo_sha256,results_json,expires_utc) VALUES($i,$u,$us,$m,$d,$b,$r,$s,$j,$e)",
                "$i", id, "$u", now, "$us", user, "$m", mode, "$d", dep, "$b", basis, "$r", reference, "$s", sha, "$j", resultsJson, "$e", now + 48L * 3600 * 1000);
        }
        public Dictionary<string, object> FaceSearch(string id) { var r = Query("SELECT * FROM face_searches WHERE id=$i", "$i", id ?? ""); return r.Count > 0 ? r[0] : null; }
        public int PruneFaceSearches() { return Exec("DELETE FROM face_searches WHERE expires_utc < $n", "$n", Crypto.NowMs()); }

        // ---- face profiles (one person, several photos) and the photos' embeddings; kind "search" (owner: a profile) or
        // "watch" (owner: a live face watch: its additional photos)
        public void InsertFaceProfile(string id, string label, string purpose, string dep, string user, long utc, long expires)
        {
            Exec("INSERT INTO face_profiles(id,label,purpose,deployment_id,created_by,created_utc,expires_utc) VALUES($i,$l,$p,$d,$u,$c,$e)",
                "$i", id, "$l", label, "$p", purpose, "$d", dep, "$u", user, "$c", utc, "$e", expires);
        }
        public Dictionary<string, object> FaceProfile(string id) { var r = Query("SELECT * FROM face_profiles WHERE id=$i", "$i", id ?? ""); return r.Count > 0 ? r[0] : null; }
        public List<Dictionary<string, object>> FaceProfiles() { return Query("SELECT * FROM face_profiles ORDER BY created_utc DESC"); }
        public List<Dictionary<string, object>> ExpiredFaceProfiles(long now) { return Query("SELECT * FROM face_profiles WHERE expires_utc < $n", "$n", now); }
        public int DeleteFaceProfile(string id)
        {
            int n = DeleteFacePhotos("search", id);
            Exec("DELETE FROM face_profiles WHERE id=$i", "$i", id);
            return n;
        }
        public void InsertFacePhoto(string id, string kind, string owner, long utc, string sha, string sealedEmb, string sealedThumb, string qualityJson)
        {
            Exec("INSERT INTO face_photos(id,kind,owner_id,utc,photo_sha256,embedding,thumb,quality_json) VALUES($i,$k,$o,$u,$s,$e,$t,$q)",
                "$i", id, "$k", kind, "$o", owner, "$u", utc, "$s", sha, "$e", sealedEmb, "$t", sealedThumb, "$q", qualityJson);
        }
        public List<Dictionary<string, object>> FacePhotos(string kind, string owner) { return Query("SELECT * FROM face_photos WHERE kind=$k AND owner_id=$o ORDER BY utc", "$k", kind, "$o", owner ?? ""); }
        public Dictionary<string, object> FacePhoto(string id) { var r = Query("SELECT * FROM face_photos WHERE id=$i", "$i", id ?? ""); return r.Count > 0 ? r[0] : null; }
        public int DeleteFacePhotos(string kind, string owner) { return Exec("DELETE FROM face_photos WHERE kind=$k AND owner_id=$o", "$k", kind, "$o", owner ?? ""); }
        public int FacePhotoCount(string kind) { return Convert.ToInt32(Scalar("SELECT COUNT(*) FROM face_photos WHERE kind=$k", "$k", kind)); }

        public string Meta(string k) { var r = Scalar("SELECT v FROM search_meta WHERE k=$k", "$k", k); return r == null || r is DBNull ? null : (string)r; }
        public void SetMeta(string k, string v) { Exec("INSERT INTO search_meta(k,v) VALUES($k,$v) ON CONFLICT(k) DO UPDATE SET v=$v", "$k", k, "$v", v); }
        public int ClearReId() { return Exec("UPDATE crops SET reid=NULL WHERE reid IS NOT NULL", new object[0]); }

        // ---- housekeeping
        public List<Dictionary<string, object>> CropsBefore(long utc, bool onlyWithoutDeployment)
        {
            return Query("SELECT id,path,track_id FROM crops WHERE utc < $u" + (onlyWithoutDeployment ? " AND deployment_id IS NULL" : "") + " LIMIT 5000", "$u", utc);
        }
        public int DeleteFacesBefore(long utc) { return Exec("DELETE FROM faces WHERE utc < $u", "$u", utc); }
        public int DeleteOrphanTracksBefore(long utc) { return Exec("DELETE FROM tracks WHERE end_utc < $u AND NOT EXISTS (SELECT 1 FROM crops k WHERE k.track_id=tracks.id) AND attributes_json IS NOT NULL", "$u", utc); }

        public Dictionary<string, object> Stats()
        {
            var r = Query("SELECT COUNT(*) n, COALESCE(SUM(bytes),0) bytes, COUNT(DISTINCT track_id) tracks, MIN(utc) first, MAX(utc) last, SUM(reid IS NOT NULL) reid FROM crops");
            var d = r.Count > 0 ? r[0] : new Dictionary<string, object>();
            d["faces"] = FaceCount();
            return d;
        }
    }

    // The in-memory vectors: SigLIP (768 x float16) and re-identification (512 x float16) per crop.
    public class VecIndex
    {
        public class Entry
        {
            public string Id, Track, Camera, Deployment, Label, Upper, Lower;
            public long Utc;
            public double Hat, Bag;
            public Half[] Emb, ReId;
            public float[] Hist;    // colour histograms (Crops.cs: head, torso, legs x 11 colours)
            public bool HasBox; public Box Box;   // normalised, in the analysed picture
        }
        readonly Dictionary<string, Entry> byId = new Dictionary<string, Entry>(StringComparer.Ordinal);
        readonly object gate = new object();

        public int Count { get { lock (gate) return byId.Count; } }
        public void Add(Entry e) { lock (gate) byId[e.Id] = e; }
        public void Remove(string id) { lock (gate) byId.Remove(id); }
        public Entry Get(string id) { lock (gate) { Entry e; return byId.TryGetValue(id, out e) ? e : null; } }
        public List<Entry> All() { lock (gate) return new List<Entry>(byId.Values); }
        public List<Entry> OfTrack(string track) { lock (gate) { var l = new List<Entry>(); foreach (var e in byId.Values) if (e.Track == track) l.Add(e); return l; } }

        public static Entry FromRow(Dictionary<string, object> r)
        {
            var e = new Entry {
                Id = (string)r["id"], Track = r["track_id"] as string, Camera = r["camera_id"] as string, Deployment = r["deployment_id"] as string,
                Label = r["label"] as string, Utc = Convert.ToInt64(r["utc"]), Upper = r["upper"] as string, Lower = r["lower"] as string,
                Hat = r["hat"] == null ? 0 : Convert.ToDouble(r["hat"], CultureInfo.InvariantCulture), Bag = r["bag"] == null ? 0 : Convert.ToDouble(r["bag"], CultureInfo.InvariantCulture),
                Emb = SearchDb.HalfOf(r["embedding"] as byte[]), ReId = SearchDb.HalfOf(r["reid"] as byte[]), Hist = HistOf(r["hist"] as byte[]) };
            Box b; if (r.ContainsKey("box") && BoxOf(r["box"] as string, out b)) { e.Box = b; e.HasBox = true; }
            return e;
        }

        // "[x1,y1,x2,y2]" as the crops table keeps it
        public static bool BoxOf(string json, out Box b)
        {
            b = new Box();
            if (string.IsNullOrEmpty(json)) return false;
            var p = json.Trim('[', ']', ' ').Split(',');
            double[] v = new double[4];
            if (p.Length != 4) return false;
            for (int i = 0; i < 4; i++) if (!double.TryParse(p[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v[i])) return false;
            b = new Box(v[0], v[1], v[2], v[3]);
            return b.Area > 0;
        }

        public static byte[] HistBytes(float[] h) { if (h == null) return null; var b = new byte[h.Length * 4]; Buffer.BlockCopy(h, 0, b, 0, b.Length); return b; }
        public static float[] HistOf(byte[] b) { if (b == null || b.Length % 4 != 0) return null; var h = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, h, 0, b.Length); return h; }

        public static double Dot(Half[] a, float[] q)
        {
            if (a == null || q == null || a.Length != q.Length) return -1;
            float s = 0;
            for (int i = 0; i < a.Length; i++) s += (float)a[i] * q[i];
            return s;
        }

        public static float[] Floats(Half[] a) { if (a == null) return null; var f = new float[a.Length]; for (int i = 0; i < a.Length; i++) f[i] = (float)a[i]; return f; }

        // cosine of each candidate's vector against q (vectors are unit length); in parallel for large sets
        public static double[] Scores(List<Entry> cands, float[] q, bool reid)
        {
            var s = new double[cands.Count];
            if (cands.Count > 2000)
                Parallel.For(0, (cands.Count + 999) / 1000, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(8, Environment.ProcessorCount / 2)) }, b =>
                {
                    for (int i = b * 1000; i < Math.Min(cands.Count, b * 1000 + 1000); i++) s[i] = Dot(reid ? cands[i].ReId : cands[i].Emb, q);
                });
            else for (int i = 0; i < cands.Count; i++) s[i] = Dot(reid ? cands[i].ReId : cands[i].Emb, q);
            return s;
        }
    }
}
