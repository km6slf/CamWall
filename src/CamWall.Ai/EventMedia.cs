// CamWall AI - the pictures an AI event description gets (Narrator: NarratorMedia.cs), chosen as the spec says:
//   before  2 frames, about 5 s and 2 s before the event started, from a rolling in-memory buffer (10 s per camera,
//           3 frames a second, at most 480 px wide; only kept while descriptions or double checks with pictures are on)
//   during  the onset frame, the peak frame (the most of the event's people or objects, the highest rule score) and the
//           clearest crop (largest, most confident box) of each main track (at most two)
//   after   1 frame once activity settles (3 s after the event's last rule hit), else the latest one
// Frames are the analysed pictures, so privacy masks (Masks.cs) are already blacked out. Thin boxes, numbered to match
// the "objects" list in the facts, can be drawn around the event's tracks. The same frames make the storyboard (one
// 2 x 3 grid, each panel numbered) and, for models that take video, a clip (the buffered frames from 5 s before the
// event to the moment of the description, at most 20 s, MP4 via ffmpeg).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;

namespace CamWall.Ai
{
    public class MediaFrame
    {
        public byte[] Bgr; public int W, H; public long Utc;
        public string Role = "", Caption = "";   // before | onset | peak | crop | after | latest
        public int CropOf;                       // object number for a crop
        public List<(int id, string label, Box box)> Boxes;   // the analysed frame's tracks, when known
    }

    public class EventPack
    {
        public List<MediaFrame> Frames = new List<MediaFrame>();      // in order: before, onset, peak, crops, after
        public List<MediaFrame> Clip = new List<MediaFrame>();        // for a video, oldest first (same size)
        public Dictionary<int, int> Numbers = new Dictionary<int, int>();   // track id -> object number (1..)
        public List<Dictionary<string, object>> Objects = new List<Dictionary<string, object>>();
        public double ClipFps;
    }

    public class EventMedia
    {
        public int BufferSec = 10, MaxWidth = 480;
        public double BufferFps = 3;
        public Func<bool> Wanted = () => false;   // pictures may go to the model (Narrator.WantsMedia)
        readonly object gate = new object();

        class Cam
        {
            public readonly LinkedList<MediaFrame> Ring = new LinkedList<MediaFrame>();
            public long LastKept;
            public readonly LinkedList<(long utc, List<(int, string, Box)> boxes)> Recent = new LinkedList<(long, List<(int, string, Box)>)>();
            public MediaFrame LastAnalysed; public List<Track> LastTracks; public List<AlertHit> LastHits;   // the frame that may have opened an event
        }

        class Collect
        {
            public AiEvent E; public string Key; public bool Video;
            public MediaFrame Before5, Before2, Onset, Peak, After, Latest;
            public double PeakScore = -1;
            public long LastHit;
            public readonly Dictionary<int, (MediaFrame f, Box b, double q)> Best = new Dictionary<int, (MediaFrame, Box, double)>();
            public readonly Dictionary<int, int> HitCount = new Dictionary<int, int>();
            public readonly List<int> Order = new List<int>();
            public readonly List<MediaFrame> Clip = new List<MediaFrame>();
            public readonly Dictionary<int, (string label, double speed)> Info = new Dictionary<int, (string, double)>();
        }

        readonly Dictionary<string, Cam> cams = new Dictionary<string, Cam>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Collect> collecting = new Dictionary<string, Collect>();

        Cam CamOf(string id) { Cam c; if (!cams.TryGetValue(id, out c)) cams[id] = c = new Cam(); return c; }

        // The camera's privacy masks changed: pictures kept from before must not be sent, so drop them, and the
        // pictures being collected for its open events (those events fall back to text).
        public void Forget(string cam)
        {
            lock (gate)
            {
                cams.Remove(cam);
                foreach (var k in new List<string>(collecting.Keys)) if (string.Equals(collecting[k].E.CameraId, cam, StringComparison.OrdinalIgnoreCase)) collecting.Remove(k);
            }
        }

        public int Buffered { get { lock (gate) { int n = 0; foreach (var c in cams.Values) n += c.Ring.Count; return n; } } }

        // Every decoded (and already masked) picture of a camera; keeps BufferFps of them for BufferSec.
        public void OnFrame(string cam, byte[] bgr, int w, int h, long utc)
        {
            bool want = Wanted();
            lock (gate)
            {
                if (!want && collecting.Count == 0) { if (cams.Count > 0) cams.Clear(); return; }
                var c = CamOf(cam);
                if (utc - c.LastKept < 1000.0 / BufferFps - 30) return;
                c.LastKept = utc;
                var f = Shrink(bgr, w, h, utc);
                c.Ring.AddLast(f);
                while (c.Ring.Count > 0 && utc - c.Ring.First.Value.Utc > BufferSec * 1000L) c.Ring.RemoveFirst();
                foreach (var col in collecting.Values)
                {
                    if (!string.Equals(col.E.CameraId, cam, StringComparison.OrdinalIgnoreCase)) continue;
                    col.Latest = f;
                    if (col.After == null && col.LastHit > 0 && utc - col.LastHit >= 3000) col.After = f;
                    if (col.Video && col.Clip.Count < BufferFps * 20 && (col.Clip.Count == 0 || col.Clip[col.Clip.Count - 1].W == f.W)) col.Clip.Add(f);
                }
            }
        }

        MediaFrame Shrink(byte[] bgr, int w, int h, long utc)
        {
            if (w <= MaxWidth) return new MediaFrame { Bgr = bgr, W = w, H = h, Utc = utc };   // the pipeline never reuses a frame buffer
            int ow = MaxWidth, oh = Math.Max(2, (int)Math.Round((double)h * MaxWidth / w / 2) * 2);
            return new MediaFrame { Bgr = Render.Resize(bgr, w, h, ow, oh), W = ow, H = oh, Utc = utc };
        }

        // Every analysed frame with its tracks and this frame's rule hits (detector thread).
        public void OnAnalysed(string cam, byte[] frame, int w, int h, long utc, List<Track> tracks, List<AlertHit> hits)
        {
            lock (gate)
            {
                if (collecting.Count == 0 && !Wanted()) return;
                var c = CamOf(cam);
                var bl = new List<(int, string, Box)>();
                foreach (var t in tracks) bl.Add((t.Id, t.Label, t.Box));
                c.Recent.AddLast((utc, bl));
                while (c.Recent.Count > 0 && utc - c.Recent.First.Value.utc > 15000) c.Recent.RemoveFirst();
                if (frame == null) return;
                var af = new MediaFrame { Bgr = frame, W = w, H = h, Utc = utc, Boxes = bl };
                c.LastAnalysed = af; c.LastTracks = tracks; c.LastHits = hits;
                foreach (var col in collecting.Values)
                    if (string.Equals(col.E.CameraId, cam, StringComparison.OrdinalIgnoreCase)) Hits(col, af, tracks, hits);
            }
        }

        void Hits(Collect col, MediaFrame af, List<Track> tracks, List<AlertHit> hits)
        {
                {
                    long utc = af.Utc;
                    var mine = hits.FindAll(x => x.Alert + "|" + x.Zone == col.Key);
                    if (mine.Count == 0) return;
                    if (col.Onset == null) col.Onset = af;
                    col.LastHit = utc; col.After = null;
                    var ids = new HashSet<int>(); double score = 0;
                    foreach (var x in mine) { score = Math.Max(score, x.Score); foreach (var id in x.TrackIds) ids.Add(id); }
                    double peak = ids.Count + score;
                    if (peak > col.PeakScore) { col.PeakScore = peak; col.Peak = af; }
                    foreach (var id in ids)
                    {
                        if (!col.Order.Contains(id) && col.Order.Count < 9) col.Order.Add(id);
                        int n; col.HitCount.TryGetValue(id, out n); col.HitCount[id] = n + 1;
                        var t = tracks.Find(x => x.Id == id);
                        if (t == null) continue;
                        col.Info[id] = (t.Label, Math.Max(col.Info.ContainsKey(id) ? col.Info[id].speed : 0, t.SpeedBh));
                        double q = t.Box.Area * t.Score * (t.Box.X1 > 0.01 && t.Box.X2 < 0.99 && t.Box.Y1 > 0.01 && t.Box.Y2 < 0.99 ? 1 : 0.5);
                        (MediaFrame f, Box b, double q) best;
                        if (!col.Best.TryGetValue(id, out best) || q > best.q) col.Best[id] = (af, t.Box, q);
                    }
                }
        }

        // Start collecting for an event (Narrator.OnEvent, right after it opened): the before frames come from the buffer.
        public void Begin(AiEvent e, bool video)
        {
            lock (gate)
            {
                if (collecting.ContainsKey(e.Id)) return;
                var col = new Collect { E = e, Key = e.Alert + "|" + (e.Zone ?? ""), Video = video, LastHit = e.LastHitUtc };
                Cam c; cams.TryGetValue(e.CameraId, out c);
                if (c != null)
                {
                    col.Before5 = Nearest(c.Ring, e.StartUtc - 5000, 1500);
                    col.Before2 = Nearest(c.Ring, e.StartUtc - 2000, 1000);
                    if (col.Before2 == col.Before5) col.Before2 = null;
                    col.Latest = c.Ring.Count > 0 ? c.Ring.Last.Value : null;
                    if (video) foreach (var f in c.Ring) if (f.Utc >= e.StartUtc - 5000 && (col.Clip.Count == 0 || col.Clip[0].W == f.W)) col.Clip.Add(f);
                    // the analysed frame that opened the event went by before the event was handed here
                    if (c.LastAnalysed != null && c.LastAnalysed.Utc >= e.StartUtc && c.LastHits != null) Hits(col, c.LastAnalysed, c.LastTracks, c.LastHits);
                }
                collecting[e.Id] = col;
                // a forgotten collection (the describer was turned off meanwhile) must not grow: keep at most 30
                if (collecting.Count > 30) { string oldest = null; long t = long.MaxValue; foreach (var kv in collecting) if (kv.Value.E.StartUtc < t) { t = kv.Value.E.StartUtc; oldest = kv.Key; } collecting.Remove(oldest); }
            }
        }

        public bool Collecting(string eventId) { lock (gate) return collecting.ContainsKey(eventId); }

        static MediaFrame Nearest(IEnumerable<MediaFrame> l, long t, long tol)
        {
            MediaFrame best = null; long bd = long.MaxValue;
            foreach (var f in l) { long d = Math.Abs(f.Utc - t); if (d < bd) { bd = d; best = f; } }
            return bd <= tol ? best : null;
        }

        // The frames for the description, numbered and captioned; ends the collection. null when nothing was collected.
        public EventPack Take(string eventId, bool closed)
        {
            Collect col;
            lock (gate)
            {
                if (!collecting.TryGetValue(eventId, out col)) return null;
                collecting.Remove(eventId);
                Cam c; cams.TryGetValue(col.E.CameraId, out c);
                // boxes for buffered frames: the analysed frame nearest in time (within 0.4 s)
                if (c != null)
                    foreach (var f in new[] { col.Before5, col.Before2, col.After, col.Latest })
                        if (f != null && f.Boxes == null)
                        {
                            long bd = 401; List<(int, string, Box)> bl = null;
                            foreach (var r in c.Recent) { long d = Math.Abs(r.utc - f.Utc); if (d < bd) { bd = d; bl = r.boxes; } }
                            f.Boxes = bl;
                        }
            }
            var p = new EventPack();
            // object numbers: the event's tracks in order of appearance; the "main" tracks are the two hit most often
            for (int i = 0; i < col.Order.Count; i++) p.Numbers[col.Order[i]] = i + 1;
            foreach (var id in col.Order)
            {
                var o = new Dictionary<string, object> { { "n", p.Numbers[id] } };
                (string label, double speed) inf;
                if (col.Info.TryGetValue(id, out inf)) { o["label"] = inf.label; o["peakSpeedBhs"] = Math.Round(inf.speed, 1); }
                p.Objects.Add(o);
            }
            long start = col.E.StartUtc;
            Func<MediaFrame, string, string, MediaFrame> add = (f, role, what) =>
            {
                if (f == null) return null;
                var g = new MediaFrame { Bgr = f.Bgr, W = f.W, H = f.H, Utc = f.Utc, Boxes = f.Boxes, Role = role };
                double rel = (f.Utc - start) / 1000.0;
                g.Caption = what + ", " + Utc(f.Utc) + " (" + (rel >= 0 ? "+" : "") + rel.ToString("0.0", CultureInfo.InvariantCulture) + " s)";
                p.Frames.Add(g);
                return g;
            };
            add(col.Before5, "before", "before the alert");
            add(col.Before2, "before", "just before the alert");
            add(col.Onset, "onset", "the alert starts");
            if (col.Peak != null && col.Peak != col.Onset) add(col.Peak, "peak", "the most activity");
            var main = new List<int>(col.Order);
            main.Sort((a, b) => { int x, y; col.HitCount.TryGetValue(a, out x); col.HitCount.TryGetValue(b, out y); return y.CompareTo(x); });
            foreach (var id in main.GetRange(0, Math.Min(2, main.Count)))
            {
                (MediaFrame f, Box b, double q) best;
                if (!col.Best.TryGetValue(id, out best)) continue;
                int cw, ch;
                var crop = Render.Crop(best.f.Bgr, best.f.W, best.f.H, best.b, 0.25, 320, out cw, out ch);
                if (crop == null) continue;
                var g = new MediaFrame { Bgr = crop, W = cw, H = ch, Utc = best.f.Utc, Role = "crop", CropOf = p.Numbers[id],
                    Caption = "closest view of object " + p.Numbers[id] + ", " + Utc(best.f.Utc) };
                p.Frames.Add(g);
            }
            if (col.After != null) add(col.After, "after", "after activity settled");
            else if (col.Latest != null && col.Latest != col.Onset && col.Latest.Utc > start) add(col.Latest, closed ? "after" : "latest", closed ? "after the alert" : "latest picture");
            if (p.Frames.Count == 0 && col.Latest != null) add(col.Latest, "latest", "latest picture");
            if (col.Video && col.Clip.Count >= 3) { p.Clip.AddRange(col.Clip); p.ClipFps = BufferFps; }
            return p;
        }

        public static string Utc(long ms) { return DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("HH:mm:ss.f", CultureInfo.InvariantCulture) + " UTC"; }
    }

    // Pictures for the model: resize, crop, thin numbered boxes, the storyboard grid, JPEG/PNG and MP4 encoding.
    public static class Render
    {
        public static byte[] Resize(byte[] bgr, int w, int h, int ow, int oh)
        {
            var o = new byte[ow * oh * 3];
            for (int y = 0; y < oh; y++)
            {
                int y0 = (int)((long)y * h / oh), y1 = Math.Max(y0 + 1, (int)((long)(y + 1) * h / oh));
                for (int x = 0; x < ow; x++)
                {
                    int x0 = (int)((long)x * w / ow), x1 = Math.Max(x0 + 1, (int)((long)(x + 1) * w / ow));
                    int b = 0, g = 0, r = 0, n = 0;
                    for (int yy = y0; yy < y1 && yy < h; yy++)
                        for (int xx = x0; xx < x1 && xx < w; xx++) { int i = (yy * w + xx) * 3; b += bgr[i]; g += bgr[i + 1]; r += bgr[i + 2]; n++; }
                    int j = (y * ow + x) * 3; n = Math.Max(1, n);
                    o[j] = (byte)(b / n); o[j + 1] = (byte)(g / n); o[j + 2] = (byte)(r / n);
                }
            }
            return o;
        }

        // A box (normalised), padded, cut out and scaled so its long side is maxSide (enlarged or shrunk).
        public static byte[] Crop(byte[] bgr, int w, int h, Box b, double pad, int maxSide, out int ow, out int oh)
        {
            ow = oh = 0;
            double px = b.W * pad, py = b.H * pad;
            int x0 = Math.Max(0, (int)((b.X1 - px) * w)), y0 = Math.Max(0, (int)((b.Y1 - py) * h));
            int x1 = Math.Min(w, (int)Math.Ceiling((b.X2 + px) * w)), y1 = Math.Min(h, (int)Math.Ceiling((b.Y2 + py) * h));
            int cw = x1 - x0, ch = y1 - y0;
            if (cw < 4 || ch < 4) return null;
            var c = new byte[cw * ch * 3];
            for (int y = 0; y < ch; y++) Buffer.BlockCopy(bgr, ((y0 + y) * w + x0) * 3, c, y * cw * 3, cw * 3);
            double s = (double)maxSide / Math.Max(cw, ch);
            ow = Math.Max(2, (int)(cw * s)); oh = Math.Max(2, (int)(ch * s));
            return s >= 1 ? Upscale(c, cw, ch, ow, oh) : Resize(c, cw, ch, ow, oh);
        }

        static byte[] Upscale(byte[] bgr, int w, int h, int ow, int oh)
        {
            var o = new byte[ow * oh * 3];
            for (int y = 0; y < oh; y++)
            {
                double fy = Math.Max(0, (y + 0.5) * h / oh - 0.5); int y0 = Math.Min(h - 1, (int)fy), y1 = Math.Min(h - 1, y0 + 1); double ay = fy - y0;
                for (int x = 0; x < ow; x++)
                {
                    double fx = Math.Max(0, (x + 0.5) * w / ow - 0.5); int x0 = Math.Min(w - 1, (int)fx), x1 = Math.Min(w - 1, x0 + 1); double ax = fx - x0;
                    for (int k = 0; k < 3; k++)
                    {
                        double v = bgr[(y0 * w + x0) * 3 + k] * (1 - ax) * (1 - ay) + bgr[(y0 * w + x1) * 3 + k] * ax * (1 - ay) +
                                   bgr[(y1 * w + x0) * 3 + k] * (1 - ax) * ay + bgr[(y1 * w + x1) * 3 + k] * ax * ay;
                        o[(y * ow + x) * 3 + k] = (byte)Math.Round(v);
                    }
                }
            }
            return o;
        }

        // A copy with thin boxes around the numbered tracks, each with its number.
        public static byte[] WithBoxes(MediaFrame f, Dictionary<int, int> numbers)
        {
            var o = (byte[])f.Bgr.Clone();
            if (f.Boxes == null) return o;
            int t = Math.Max(1, f.W / 400), sc = Math.Max(2, f.W / 220);
            foreach (var (id, label, b) in f.Boxes)
            {
                int n; if (!numbers.TryGetValue(id, out n)) continue;
                byte[] col = label == "person" ? new byte[] { 0, 230, 255 } : new byte[] { 255, 200, 0 };   // BGR: amber people, light blue vehicles
                int x0 = (int)(b.X1 * f.W), y0 = (int)(b.Y1 * f.H), x1 = (int)(b.X2 * f.W), y1 = (int)(b.Y2 * f.H);
                Rect(o, f.W, f.H, x0, y0, x1, y1, t, col);
                Label(o, f.W, f.H, x0, Math.Max(0, y0 - 7 * sc - 4), n.ToString(CultureInfo.InvariantCulture), sc, new byte[] { 0, 0, 0 }, col);
            }
            return o;
        }

        static void Rect(byte[] o, int w, int h, int x0, int y0, int x1, int y1, int t, byte[] c)
        {
            for (int k = 0; k < t; k++)
            {
                HLine(o, w, h, x0, x1, y0 + k, c); HLine(o, w, h, x0, x1, y1 - k, c);
                VLine(o, w, h, x0 + k, y0, y1, c); VLine(o, w, h, x1 - k, y0, y1, c);
            }
        }
        static void HLine(byte[] o, int w, int h, int x0, int x1, int y, byte[] c) { if (y < 0 || y >= h) return; for (int x = Math.Max(0, x0); x <= Math.Min(w - 1, x1); x++) Put(o, w, x, y, c); }
        static void VLine(byte[] o, int w, int h, int x, int y0, int y1, byte[] c) { if (x < 0 || x >= w) return; for (int y = Math.Max(0, y0); y <= Math.Min(h - 1, y1); y++) Put(o, w, x, y, c); }
        static void Put(byte[] o, int w, int x, int y, byte[] c) { int i = (y * w + x) * 3; o[i] = c[0]; o[i + 1] = c[1]; o[i + 2] = c[2]; }

        // 5 x 7 digits, bit 4 is the leftmost column
        static readonly int[][] Digits = {
            new[] { 0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E }, new[] { 0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E },
            new[] { 0x0E, 0x11, 0x01, 0x02, 0x04, 0x08, 0x1F }, new[] { 0x1F, 0x02, 0x04, 0x02, 0x01, 0x11, 0x0E },
            new[] { 0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02 }, new[] { 0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E },
            new[] { 0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E }, new[] { 0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08 },
            new[] { 0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E }, new[] { 0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C } };

        // Digits on a filled background box, top-left at x, y.
        public static void Label(byte[] o, int w, int h, int x, int y, string digits, int sc, byte[] fg, byte[] bg)
        {
            int bw = digits.Length * 6 * sc + 2 * sc, bh = 7 * sc + 2 * sc;
            for (int yy = y; yy < y + bh; yy++) HLine(o, w, h, x, x + bw - 1, yy, bg);
            int cx = x + sc + sc / 2;
            foreach (char ch in digits)
            {
                if (ch < '0' || ch > '9') { cx += 6 * sc; continue; }
                var g = Digits[ch - '0'];
                for (int r = 0; r < 7; r++)
                    for (int col = 0; col < 5; col++)
                        if ((g[r] >> (4 - col) & 1) != 0)
                            for (int dy = 0; dy < sc; dy++) for (int dx = 0; dx < sc; dx++)
                                { int px = cx + col * sc + dx, py = y + sc + r * sc + dy; if (px >= 0 && px < w && py >= 0 && py < h) Put(o, w, px, py, fg); }
                cx += 6 * sc;
            }
        }

        // One 2 x 3 grid (two rows of three panels, 400 x 225 each), each picture fitted into its panel and numbered 1-6.
        public const int CellW = 400, CellH = 225;
        public static byte[] Storyboard(List<(byte[] bgr, int w, int h)> pics, out int ow, out int oh)
        {
            ow = CellW * 3; oh = CellH * 2;
            var o = new byte[ow * oh * 3];
            for (int i = 0; i < pics.Count && i < 6; i++)
            {
                var (bgr, w, h) = pics[i];
                double s = Math.Min((double)(CellW - 4) / w, (double)(CellH - 4) / h);
                int fw = Math.Max(2, (int)(w * s)), fh = Math.Max(2, (int)(h * s));
                var fit = s >= 1 ? Upscale(bgr, w, h, fw, fh) : Resize(bgr, w, h, fw, fh);
                int ox = (i % 3) * CellW + (CellW - fw) / 2, oy = (i / 3) * CellH + (CellH - fh) / 2;
                for (int y = 0; y < fh; y++) Buffer.BlockCopy(fit, y * fw * 3, o, ((oy + y) * ow + ox) * 3, fw * 3);
                // panel borders, then the number
                Rect(o, ow, oh, (i % 3) * CellW, (i / 3) * CellH, (i % 3) * CellW + CellW - 1, (i / 3) * CellH + CellH - 1, 1, new byte[] { 90, 90, 90 });
                Label(o, ow, oh, (i % 3) * CellW + 3, (i / 3) * CellH + 3, (i + 1).ToString(CultureInfo.InvariantCulture), 4, new byte[] { 255, 255, 255 }, new byte[] { 0, 0, 0 });
            }
            return o;
        }

        // JPEG through ffmpeg (much smaller than PNG for camera pictures), else PNG. Returns a data URL.
        // Development: CAMWALL_AI_LLM_DUMP=<folder> keeps a copy of every picture sent to the language model.
        static readonly string DumpDir = Environment.GetEnvironmentVariable("CAMWALL_AI_LLM_DUMP");
        static int dumpN;

        public static string DataUrl(byte[] bgr, int w, int h)
        {
            var j = Jpeg(bgr, w, h);
            if (!string.IsNullOrEmpty(DumpDir) && j != null)
                try { System.IO.Directory.CreateDirectory(DumpDir); System.IO.File.WriteAllBytes(System.IO.Path.Combine(DumpDir, DateTime.UtcNow.ToString("HHmmss") + "-" + System.Threading.Interlocked.Increment(ref dumpN) + ".jpg"), j); } catch { }
            if (j != null) return "data:image/jpeg;base64," + Convert.ToBase64String(j);
            var png = SmallPng.FromBmp(Picture.Bmp(bgr, w, h), Math.Max(w, h));
            return "data:image/png;base64," + Convert.ToBase64String(png);
        }

        public static byte[] Jpeg(byte[] bgr, int w, int h)
        {
            return Pipe("-hide_banner -loglevel error -nostdin -f rawvideo -pix_fmt bgr24 -s " + w + "x" + h + " -i pipe:0 -frames:v 1 -q:v 4 -f image2pipe -c:v mjpeg pipe:1", bgr, 15000);
        }

        // An MP4 (H.264, else MPEG-4 part 2) of same-size frames at fps; null without ffmpeg.
        public static byte[] Mp4(List<MediaFrame> frames, double fps)
        {
            if (frames.Count == 0 || Ffmpeg.Path == null) return null;
            int w = frames[0].W, h = frames[0].H;
            var raw = new MemoryStream();
            foreach (var f in frames) if (f.W == w && f.H == h) raw.Write(f.Bgr, 0, f.Bgr.Length);
            string tmp = Path.Combine(Path.GetTempPath(), "camwall-ai-" + Guid.NewGuid().ToString("N") + ".mp4");
            try
            {
                string rate = fps.ToString("0.###", CultureInfo.InvariantCulture);
                foreach (var codec in new[] { "-c:v libx264 -preset veryfast -crf 28 -pix_fmt yuv420p", "-c:v mpeg4 -q:v 6 -pix_fmt yuv420p" })
                {
                    Pipe("-hide_banner -loglevel error -nostdin -y -f rawvideo -pix_fmt bgr24 -s " + w + "x" + h + " -r " + rate + " -i pipe:0 -vf \"scale=trunc(iw/2)*2:trunc(ih/2)*2\" " +
                         codec + " -movflags +faststart \"" + tmp + "\"", raw.ToArray(), 60000);
                    if (File.Exists(tmp) && new FileInfo(tmp).Length > 0) return File.ReadAllBytes(tmp);
                }
                return null;
            }
            finally { try { File.Delete(tmp); } catch { } }
        }

        static byte[] Pipe(string args, byte[] input, int timeoutMs)
        {
            if (Ffmpeg.Path == null) return null;
            try
            {
                var p = ChildProcesses.Start(new ProcessStartInfo { FileName = Ffmpeg.Path, Arguments = args, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true });
                var ms = new MemoryStream();
                var copy = Task.Run(() => p.StandardOutput.BaseStream.CopyTo(ms));
                var err = p.StandardError.ReadToEndAsync();
                try { p.StandardInput.BaseStream.Write(input, 0, input.Length); p.StandardInput.Close(); } catch { }
                if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return null; }
                copy.Wait(5000);
                return ms.Length > 0 ? ms.ToArray() : null;
            }
            catch { return null; }
        }
    }
}
