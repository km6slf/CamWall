// CamWall AI - box history: what the detector saw, kept so the NVR's player can draw it over recorded video.
//
// The pipeline hands every analysed frame's tracks to Add() (detector thread; it only copies a few numbers). Frames
// are kept at most ~5 per second per camera, and frames with no tracks are not kept at all (the player draws
// nothing when no frame is near). Frames collect in memory into one chunk per camera of up to 10 s; a background
// thread writes closed chunks to ai.db (table box_history, one row per camera per chunk) and prunes once an hour.
//
// Row: camera_id, start_utc, end_utc (first and last frame, this host's UTC ms), frames, data. data is Brotli'd JSON:
//   {"s":<start_utc>,"iv":<nominal ms between analysed frames>,"f":[[<ms after start_utc>,[[x1,y1,x2,y2,label,track,score(,severity,alert)],...]],...]}
// Boxes are normalised 0..1 corners (3 decimals), score 2 decimals. severity/alert are present only for a track
// that is part of an alert in that frame (as CamWall's live overlay colours it).
//
// Retention: config.json "boxHistoryDays" (default 7; 0 = keep no history). The NVR's own retention isn't mirrored:
// its deletion reports name time ranges that can contain kept (event or deployment-held) footage.
//
//   GET /api/svc/boxes?camera=&from=&to=   (signed, paired peers; Ai.cs)  span capped at 2 minutes
//     {ok, cameraId, from, to, intervalMs, frames:[{utc, boxes:[[x1,y1,x2,y2,label,track,score(,severity,alert)],...]}]}
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;

namespace CamWall.Ai
{
    public class BoxHistory
    {
        public class Box5 { public double X1, Y1, X2, Y2, Score; public string Label, Severity, Alert; public int Track; }
        class Frame { public long Utc; public Box5[] Boxes; }
        class Chunk { public string Cam; public long Start, End; public int IntervalMs; public readonly List<Frame> Frames = new List<Frame>(); }

        public const int ChunkMs = 10000, MaxSpanMs = 120000;
        const int MinGapMs = 190;   // ~5 frames a second at most
        readonly AiDb db;
        public Action<string> Log = s => { };
        public readonly double Days;
        readonly object gate = new object();
        readonly Dictionary<string, Chunk> open = new Dictionary<string, Chunk>(StringComparer.OrdinalIgnoreCase);
        readonly List<Chunk> pending = new List<Chunk>();   // closed, not yet in ai.db
        volatile bool running = true;
        public long FramesKept, ChunksWritten, Pruned, DroppedChunks;
        public string LastError = "";

        public BoxHistory(AiDb db, double days)
        {
            this.db = db; Days = Math.Max(0, days);
        }

        public bool On { get { return Days > 0; } }

        // runs with history off too, so turning it off (0 days) clears what was kept
        public void Start() { new Thread(Loop) { IsBackground = true, Name = "box history" }.Start(); }
        public void Stop() { running = false; }

        // Detector thread. tracks: what the live overlay shows; hits: the alerts raised by this frame.
        public void Add(string cam, long utc, List<Track> tracks, List<AlertHit> hits, double fps)
        {
            if (!On || tracks.Count == 0) return;
            lock (gate)
            {
                Chunk c;
                open.TryGetValue(cam, out c);
                if (c != null && utc >= c.End && utc - c.End < MinGapMs) return;
                if (c != null && (utc < c.End || utc - c.Start >= ChunkMs)) { pending.Add(c); open.Remove(cam); c = null; }
                var boxes = new Box5[tracks.Count];
                for (int i = 0; i < tracks.Count; i++)
                {
                    var t = tracks[i];
                    var b = new Box5 { X1 = t.Box.X1, Y1 = t.Box.Y1, X2 = t.Box.X2, Y2 = t.Box.Y2, Score = t.Score, Label = t.Label, Track = t.Id };
                    foreach (var h in hits)
                        if (h.TrackIds.Contains(t.Id) && (b.Severity == null || h.Severity == "High")) { b.Severity = h.Severity; b.Alert = h.Alert; }
                    boxes[i] = b;
                }
                if (c == null) { c = new Chunk { Cam = cam, Start = utc, IntervalMs = (int)Math.Round(1000 / Math.Max(0.2, Math.Min(5, fps))) }; open[cam] = c; }
                c.Frames.Add(new Frame { Utc = utc, Boxes = boxes });
                c.End = utc;
                FramesKept++;
                if (pending.Count > 5000) { pending.RemoveRange(0, 1000); DroppedChunks += 1000; }   // the writer is stuck: don't grow without end
            }
        }

        void Loop()
        {
            long lastPrune = 0;
            while (running)
            {
                Thread.Sleep(2000);
                try
                {
                    long now = Crypto.NowMs();
                    List<Chunk> todo;
                    lock (gate)
                    {
                        // a chunk whose camera stopped sending frames is closed by time
                        foreach (var k in new List<string>(open.Keys))
                            if (now - open[k].Start >= ChunkMs + 2000 || now - open[k].End > 3000) { pending.Add(open[k]); open.Remove(k); }
                        todo = new List<Chunk>(pending);
                    }
                    if (todo.Count > 0)
                    {
                        var rows = new List<(string, long, long, int, byte[])>();
                        foreach (var c in todo) rows.Add((c.Cam, c.Start, c.End, c.Frames.Count, Pack(Encode(c))));
                        db.SaveBoxChunks(rows);
                        lock (gate) foreach (var c in todo) pending.Remove(c);
                        ChunksWritten += todo.Count;
                        LastError = "";
                    }
                    if (now - lastPrune > 3600 * 1000)
                    {
                        lastPrune = now;
                        int n = db.PruneBoxes(now - (long)(Days * 24 * 3600 * 1000));
                        Pruned += n;
                        if (n > 0) Log("box history: pruned " + n + " chunk(s) older than " + Days.ToString(CultureInfo.InvariantCulture) + " day(s)");
                    }
                }
                catch (Exception e) { LastError = e.Message; Log("box history: " + e.Message); Thread.Sleep(5000); }
            }
        }

        // ---- reading: frames of one camera between from and to (this host's clock), oldest first
        public Dictionary<string, object> Query(string cam, long from, long to)
        {
            if (to < from) { long x = from; from = to; to = x; }
            if (to - from > MaxSpanMs) to = from + MaxSpanMs;
            var frames = new SortedDictionary<long, object>();
            int iv = 0;
            var blobs = new List<byte[]>();
            foreach (var r in db.BoxChunks(cam, from - ChunkMs - 5000, to)) blobs.Add(r);
            var texts = new List<string>();
            foreach (var b in blobs) try { texts.Add(Unpack(b)); } catch { }
            lock (gate)
            {
                foreach (var c in pending) if (string.Equals(c.Cam, cam, StringComparison.OrdinalIgnoreCase) && c.End >= from && c.Start <= to) texts.Add(Encode(c));
                Chunk oc; if (open.TryGetValue(cam, out oc) && oc.End >= from && oc.Start <= to) texts.Add(Encode(oc));
            }
            foreach (var t in texts)
            {
                Dictionary<string, object> d;
                try { d = Json.Deserialize<Dictionary<string, object>>(t); } catch { continue; }
                long start = Convert.ToInt64(d["s"], CultureInfo.InvariantCulture);
                iv = Math.Max(iv, Convert.ToInt32(d["iv"], CultureInfo.InvariantCulture));
                foreach (var fo in (List<object>)d["f"])
                {
                    var f = (List<object>)fo;
                    long utc = start + Convert.ToInt64(f[0], CultureInfo.InvariantCulture);
                    if (utc < from || utc > to) continue;
                    frames[utc] = new Dictionary<string, object> { { "utc", utc }, { "boxes", f[1] } };
                }
            }
            return new Dictionary<string, object> { { "ok", true }, { "cameraId", cam }, { "from", from }, { "to", to }, { "intervalMs", iv == 0 ? 200 : iv },
                { "frames", new List<object>(frames.Values) } };
        }

        static readonly JsonCompat Json = new JsonCompat();

        // {"s":start,"iv":ms,"f":[[dt,[[x1,y1,x2,y2,"label",track,score(,"sev","alert")],...]],...]}  ("s" is in the row too)
        static string Encode(Chunk c)
        {
            var sb = new StringBuilder(64 + c.Frames.Count * 60);
            sb.Append("{\"s\":").Append(c.Start.ToString(CultureInfo.InvariantCulture)).Append(",\"iv\":").Append(c.IntervalMs.ToString(CultureInfo.InvariantCulture)).Append(",\"f\":[");
            for (int i = 0; i < c.Frames.Count; i++)
            {
                var f = c.Frames[i];
                if (i > 0) sb.Append(',');
                sb.Append('[').Append((f.Utc - c.Start).ToString(CultureInfo.InvariantCulture)).Append(",[");
                for (int j = 0; j < f.Boxes.Length; j++)
                {
                    var b = f.Boxes[j];
                    if (j > 0) sb.Append(',');
                    sb.Append('[').Append(N(b.X1, 3)).Append(',').Append(N(b.Y1, 3)).Append(',').Append(N(b.X2, 3)).Append(',').Append(N(b.Y2, 3)).Append(',')
                      .Append(Str(b.Label)).Append(',').Append(b.Track.ToString(CultureInfo.InvariantCulture)).Append(',').Append(N(b.Score, 2));
                    if (b.Severity != null) sb.Append(',').Append(Str(b.Severity)).Append(',').Append(Str(b.Alert));
                    sb.Append(']');
                }
                sb.Append("]]");
            }
            return sb.Append("]}").ToString();
        }

        static string N(double v, int dec)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) v = 0;
            return Math.Round(v, dec).ToString("0.####", CultureInfo.InvariantCulture);
        }
        static string Str(string s) { return System.Text.Json.JsonSerializer.Serialize(s ?? ""); }

        // Brotli at its smallest (on the writer thread): about a fifth of the JSON; a crowded 10 s chunk is ~7 KB
        static byte[] Pack(string s)
        {
            var m = new MemoryStream();
            using (var z = new BrotliStream(m, CompressionLevel.SmallestSize, true)) { var b = Encoding.UTF8.GetBytes(s); z.Write(b, 0, b.Length); }
            return m.ToArray();
        }

        static string Unpack(byte[] b)
        {
            using (var z = new BrotliStream(new MemoryStream(b), CompressionMode.Decompress))
            using (var r = new StreamReader(z, Encoding.UTF8)) return r.ReadToEnd();
        }

        public Dictionary<string, object> Status()
        {
            int openN, pend; lock (gate) { openN = open.Count; pend = pending.Count; }
            return new Dictionary<string, object> { { "days", Days }, { "framesKept", FramesKept }, { "chunksWritten", ChunksWritten }, { "open", openN }, { "pending", pend },
                { "pruned", Pruned }, { "dropped", DroppedChunks }, { "error", LastError } };
        }
    }
}
