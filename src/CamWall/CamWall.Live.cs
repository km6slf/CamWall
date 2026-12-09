// CamWall - camera streams (main/sub/...), live MJPEG pulling, and the push feed that sends frames to browsers.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace CamWall
{
    // One picture source a camera offers. ONVIF profiles, snapshot paths and MJPEG paths are merged into these.
    public class StreamInfo
    {
        public string Key, Name, Role, Encoding, Snapshot, Mjpeg, Rtsp;
        public string Source;      // ONVIF video source token: one physical camera (channel) of the device
        public string HttpVideo;   // runtime only: an NVR relay served over HTTP (fMP4 / MPEG-TS), read by ffmpeg as is
        public bool Relay;         // runtime only: an NVR relay, which needs no camera login
        public int Width, Height, SnapKB;
        public long Pixels { get { return (long)Width * Height; } }

        public Dictionary<string, object> ToDict()
        {
            return new Dictionary<string, object> {
                { "key", Key }, { "name", Name }, { "role", Role }, { "encoding", Encoding }, { "width", Width }, { "height", Height },
                { "snapshot", Snapshot }, { "mjpeg", Mjpeg }, { "rtsp", Rtsp }, { "snapKB", SnapKB }, { "source", Source }, { "label", Label() } };
        }

        public static StreamInfo FromDict(Dictionary<string, object> d)
        {
            Func<string, string> g = delegate(string k) { object v; return d.TryGetValue(k, out v) && v != null ? Convert.ToString(v) : null; };
            Func<string, int> n = delegate(string k) { object v; int r; return d.TryGetValue(k, out v) && v != null && int.TryParse(Convert.ToString(v), out r) ? r : 0; };
            return new StreamInfo { Key = g("key"), Name = g("name"), Role = g("role"), Encoding = g("encoding"), Snapshot = g("snapshot"),
                                    Mjpeg = g("mjpeg"), Rtsp = g("rtsp"), Width = n("width"), Height = n("height"), SnapKB = n("snapKB"), Source = g("source") };
        }

        // e.g. "Sub · 640×360 · H.264 · live"
        public string Label()
        {
            var parts = new List<string> { Role ?? "Stream" };
            parts.Add(Width > 0 ? Width + "×" + Height : "size unknown");
            if (!string.IsNullOrEmpty(Encoding)) parts.Add(Encoding);
            if (Mjpeg != null) parts.Add("live");
            else if (Snapshot != null) parts.Add("snapshots");
            return string.Join(" · ", parts);
        }
    }

    // Pulls complete JPEG frames out of a byte stream (multipart MJPEG), by walking the JPEG structure
    // rather than trusting part headers, which many cameras get wrong.
    public class JpegStreamReader
    {
        readonly Stream s;
        byte[] buf = new byte[256 * 1024];
        int len;
        const int MaxFrame = 8 * 1024 * 1024;

        public JpegStreamReader(Stream stream) { s = stream; }

        bool Need(int n)
        {
            while (len < n)
            {
                if (n > MaxFrame) throw new IOException("frame too large");
                if (buf.Length < n || len == buf.Length) Array.Resize(ref buf, Math.Max(buf.Length * 2, n));
                int r = s.Read(buf, len, buf.Length - len);
                if (r <= 0) return false;
                len += r;
            }
            return true;
        }

        void Consume(int n) { Buffer.BlockCopy(buf, n, buf, 0, len - n); len -= n; }

        public byte[] Next()
        {
            for (;;)
            {
                // find start of image (FF D8)
                for (;;)
                {
                    if (!Need(2)) return null;
                    int soi = -1;
                    for (int k = 0; k + 1 < len; k++) if (buf[k] == 0xFF && buf[k + 1] == 0xD8) { soi = k; break; }
                    if (soi >= 0) { Consume(soi); break; }
                    Consume(len - 1);
                    if (!Need(2)) return null;
                }
                int i = 2;
                bool resync = false;
                while (!resync)
                {
                    if (!Need(i + 2)) return null;
                    if (buf[i] != 0xFF) { resync = true; break; }
                    byte m = buf[i + 1];
                    if (m == 0xFF) { i++; continue; }
                    if (m == 0xD9) return Take(i + 2);
                    if ((m >= 0xD0 && m <= 0xD7) || m == 0x01) { i += 2; continue; }
                    if (m == 0xD8) { resync = true; break; }
                    if (!Need(i + 4)) return null;
                    int seg = (buf[i + 2] << 8) | buf[i + 3];
                    i += 2 + seg;
                    if (m != 0xDA) continue;
                    // entropy-coded data after start-of-scan: ends at the next real marker
                    for (;;)
                    {
                        if (!Need(i + 2)) return null;
                        if (buf[i] == 0xFF)
                        {
                            byte x = buf[i + 1];
                            if (x == 0x00 || (x >= 0xD0 && x <= 0xD7)) { i += 2; continue; }
                            if (x == 0xFF) { i++; continue; }
                            break;   // a marker: EOI, or another scan in progressive JPEG
                        }
                        i++;
                    }
                }
                Consume(2);   // broken frame: skip this SOI and look for the next one
            }
        }

        byte[] Take(int n)
        {
            var f = new byte[n];
            Buffer.BlockCopy(buf, 0, f, 0, n);
            Consume(n);
            return f;
        }
    }

    public static partial class Server
    {
        static readonly object FrameSignal = new object();
        static long FrameCounter;

        // Common MJPEG (live motion-JPEG over HTTP) addresses: IP Webcam, Axis, Dahua/Amcrest, Hikvision, Panasonic, generic.
        static readonly string[] MjpegPaths = {
            "/video", "/videofeed", "/mjpg/video.mjpg", "/axis-cgi/mjpg/video.cgi",
            "/cgi-bin/mjpg/video.cgi?channel=1&subtype=1", "/cgi-bin/mjpg/video.cgi?channel=1&subtype=0",
            "/ISAPI/Streaming/channels/102/httpPreview", "/ISAPI/Streaming/channels/101/httpPreview",
            "/video.mjpg", "/mjpeg", "/mjpeg.cgi", "/videostream.cgi", "/stream.mjpg", "/video.cgi",
            "/nphMotionJpeg?Resolution=640x480&Quality=Standard" };

        // ------------------------------------------------------------ JPEG helpers
        // Width/height from the JPEG's start-of-frame marker.
        static bool JpegSize(byte[] b, out int w, out int h)
        {
            w = h = 0;
            if (b == null || b.Length < 4 || b[0] != 0xFF || b[1] != 0xD8) return false;
            int i = 2;
            while (i + 9 < b.Length)
            {
                if (b[i] != 0xFF) return false;
                byte m = b[i + 1];
                if (m == 0xFF) { i++; continue; }
                int seg = (b[i + 2] << 8) | b[i + 3];
                if (m >= 0xC0 && m <= 0xCF && m != 0xC4 && m != 0xC8 && m != 0xCC)
                {
                    h = (b[i + 5] << 8) | b[i + 6];
                    w = (b[i + 7] << 8) | b[i + 8];
                    return w > 0 && h > 0;
                }
                if (m == 0xDA) return false;
                i += 2 + seg;
            }
            return false;
        }

        // ------------------------------------------------------------ streams: naming, merging, choosing
        static string NormEncoding(string e)
        {
            if (string.IsNullOrEmpty(e)) return null;
            string u = e.ToUpperInvariant();
            if (u.Contains("264") || u == "AVC") return "H.264";
            if (u.Contains("265") || u.Contains("HEVC")) return "H.265";
            if (u.Contains("JPEG") || u == "MJPG") return "JPEG";
            return e;
        }

        // What camera makers call their streams. Used when resolutions don't tell main and sub apart.
        static string RoleFromName(string name)
        {
            string s = (name ?? "").ToLowerInvariant();
            if (Regex.IsMatch(s, @"third|mobile|\bext|stream_?3|channels/103")) return "Third";
            if (Regex.IsMatch(s, @"sub|minor|fluent|smooth|\bsd\b|_sd|low|second|stream_?2|subtype=1|channels/102|profile_?2|_001")) return "Sub";
            if (Regex.IsMatch(s, @"main|major|clear|\bhd\b|_hd|high|primary|stream_?1|subtype=0|channels/101|profile_?1|_000")) return "Main";
            return null;
        }

        // Role of a stream from another channel of a multi-channel device kept as one camera (not Main or Sub).
        const string OtherChannelRole = "Other channel";

        // Largest resolution = Main, next = Sub, next = Third. Names decide only when sizes are missing or equal.
        // Multi-channel devices (NVRs, hubs): roles are ranked within one channel (ONVIF video source) only; the
        // camera's channel is the first stream's, and streams of other channels get OtherChannelRole.
        static void AssignRoles(List<StreamInfo> streams)
        {
            string primary = null;
            foreach (var s in streams) if (s.Source != null) { primary = s.Source; break; }
            var mine = new List<StreamInfo>();
            foreach (var s in streams)
            {
                if (s.Source == null || s.Source == primary) mine.Add(s);
                else s.Role = OtherChannelRole;
            }
            var sizes = new List<long>();
            foreach (var s in mine) if (s.Pixels > 0 && !sizes.Contains(s.Pixels)) sizes.Add(s.Pixels);
            sizes.Sort(); sizes.Reverse();
            string[] names = { "Main", "Sub", "Third" };
            int n = 0;
            foreach (var s in mine)
            {
                n++;
                if (s.Pixels > 0 && sizes.Count > 1)
                {
                    int rank = sizes.IndexOf(s.Pixels);
                    s.Role = rank < names.Length ? names[rank] : "Stream " + (rank + 1);
                }
                else s.Role = RoleFromName(s.Name + " " + s.Key + " " + s.Mjpeg + " " + s.Snapshot) ?? (mine.Count == 1 || sizes.Count == 1 ? "Main" : "Stream " + n);
            }
        }

        // Smallest picture for the wall, largest for full screen; for live cameras prefer streams with MJPEG.
        static void ChooseDefaultStreams(Camera c)
        {
            var usable = new List<StreamInfo>();
            foreach (var s in c.Streams) if ((s.Snapshot != null || s.Mjpeg != null) && s.Role != OtherChannelRole) usable.Add(s);
            if (usable.Count == 0) foreach (var s in c.Streams) if (s.Rtsp != null && s.Role != OtherChannelRole) usable.Add(s);   // RTSP-only camera: pictures through ffmpeg
            if (usable.Count == 0) return;
            bool live = c.Speed == "live";
            Comparison<StreamInfo> cmp = delegate(StreamInfo a, StreamInfo b)
            {
                if (live && (a.Mjpeg != null) != (b.Mjpeg != null)) return a.Mjpeg != null ? -1 : 1;
                long pa = a.Pixels > 0 ? a.Pixels : a.SnapKB * 1000L, pb = b.Pixels > 0 ? b.Pixels : b.SnapKB * 1000L;
                return pa.CompareTo(pb);
            };
            usable.Sort(cmp);
            var wall = usable[0];
            var full = usable[0];
            foreach (var s in usable)
            {
                if (live && wall.Mjpeg != null && s.Mjpeg == null) continue;
                long ps = s.Pixels > 0 ? s.Pixels : s.SnapKB * 1000L, pf = full.Pixels > 0 ? full.Pixels : full.SnapKB * 1000L;
                if (ps > pf * 1.3) full = s;
            }
            ApplyStreams(c, wall.Key, full.Key);
        }

        static StreamInfo StreamByKey(Camera c, string key)
        {
            if (key == null) return null;
            foreach (var s in c.Streams) if (s.Key == key) return s;
            return null;
        }

        static void ApplyStreams(Camera c, string wallKey, string fullKey)
        {
            var w = StreamByKey(c, wallKey);
            if (w == null) return;
            var f = StreamByKey(c, fullKey) ?? w;
            c.WallStream = w.Key; c.FocusStream = f.Key;
            c.GridSnap = w.Snapshot; c.GridMjpeg = w.Mjpeg;
            c.GridRtsp = w.Snapshot == null && w.Mjpeg == null ? w.Rtsp : null;   // pictures from RTSP only when there's nothing else
            bool same = f == w || (f.Snapshot == w.Snapshot && f.Mjpeg == w.Mjpeg && (f.Snapshot != null || f.Mjpeg != null || f.Rtsp == w.Rtsp));
            c.HiSnap = same ? null : f.Snapshot;
            c.HiMjpeg = same ? null : f.Mjpeg;
            c.HiRtsp = same || f.Snapshot != null || f.Mjpeg != null ? null : f.Rtsp;
        }

        // Older saved cameras only have snapshot URLs: describe them as streams so Settings can show them.
        static void StreamsFromUrls(Camera c)
        {
            if (c.Streams.Count > 0) return;
            if (c.GridSnap != null || c.GridMjpeg != null) c.Streams.Add(new StreamInfo { Key = "wall", Name = "wall", Role = "Sub", Snapshot = c.GridSnap, Mjpeg = c.GridMjpeg });
            if (c.HiSnap != null || c.HiMjpeg != null) c.Streams.Add(new StreamInfo { Key = "full", Name = "full screen", Role = "Main", Snapshot = c.HiSnap, Mjpeg = c.HiMjpeg });
            if (c.Streams.Count == 1) c.Streams[0].Role = "Main";
            c.WallStream = "wall"; c.FocusStream = c.HiSnap != null || c.HiMjpeg != null ? "full" : "wall";
        }

        // ------------------------------------------------------------ MJPEG
        static HttpWebRequest MjpegRequest(string url, string user, string pass, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = Math.Max(timeoutMs, 10000);
            req.Proxy = null;
            req.UserAgent = "CamWall/1.2";
            req.KeepAlive = false;
            var cr = CredOf(user, pass);
            if (cr != null) { req.Credentials = cr; req.PreAuthenticate = true; }
            return req;
        }

        // Opens an MJPEG stream and returns its first frame (null if it isn't a working MJPEG stream).
        static byte[] MjpegFirstFrame(string url, string user, string pass, int timeoutMs, out string error)
        {
            error = null;
            HttpWebRequest req = null;
            var done = new ManualResetEvent(false);
            byte[] frame = null;
            string err = null;
            try
            {
                req = MjpegRequest(url, user, pass, timeoutMs);
                var r = req;
                // The read runs on its own thread so a camera that sends headers but no frames can't hang us.
                var t = StartThread(delegate
                {
                    try
                    {
                        using (var resp = (HttpWebResponse)r.GetResponse())
                        {
                            string ct = resp.ContentType ?? "";
                            if (ct.IndexOf("multipart", StringComparison.OrdinalIgnoreCase) < 0 && ct.IndexOf("mjpeg", StringComparison.OrdinalIgnoreCase) < 0)
                            { err = "not a stream (" + (ct.Length > 0 ? ct : "no content type") + ")"; return; }
                            var f = new JpegStreamReader(resp.GetResponseStream()).Next();
                            if (IsJpeg(f)) frame = f; else err = "no picture in stream";
                        }
                    }
                    catch (WebException we)
                    {
                        var hr = we.Response as HttpWebResponse;
                        err = hr != null ? "HTTP " + (int)hr.StatusCode : we.Status.ToString();
                    }
                    catch (Exception e) { err = e.Message; }
                    finally { done.Set(); }
                }, "mjpeg-test");
                if (!done.WaitOne(timeoutMs + 2000)) { err = "timed out"; try { req.Abort(); } catch { } }
            }
            catch (Exception e) { err = e.Message; }
            error = err;
            return frame;
        }

        // Tries the common MJPEG addresses and attaches what works to the matching stream (by resolution).
        static void FindMjpeg(Camera c, List<string> bases, Action<string> log)
        {
            var seen = new HashSet<string>();
            int found = 0;
            foreach (var b in bases)
            {
                foreach (var path in MjpegPaths)
                {
                    string url = b + path, err;
                    var f = MjpegFirstFrame(url, c.User, c.Pass, 3000, out err);
                    if (f == null) continue;
                    int w, h;
                    JpegSize(f, out w, out h);
                    string sizeKey = w + "x" + h;
                    if (!seen.Add(sizeKey)) continue;   // same picture as an address we already have
                    found++;
                    Note(log, "Live MJPEG stream works: " + url + (w > 0 ? " (" + w + "x" + h + ")" : ""));
                    StreamInfo match = null;
                    foreach (var s in c.Streams)
                        if (s.Mjpeg == null && s.Width == w && s.Height == h && (match == null || s.Encoding == "JPEG")) match = s;
                    if (match != null) match.Mjpeg = url;
                    else c.Streams.Add(new StreamInfo { Key = "mjpeg" + found, Name = path, Encoding = "MJPEG", Mjpeg = url, Width = w, Height = h });
                    if (found >= 3) break;
                }
                if (found > 0) break;
            }
            if (found == 0) Note(log, "No live MJPEG stream found (snapshots only).");
        }

        // Grab one frame from an MJPEG stream (for cameras whose chosen stream has no snapshot address).
        static HttpResult MjpegSnapshot(string url, string user, string pass, int timeoutMs)
        {
            string err;
            var f = MjpegFirstFrame(url, user, pass, timeoutMs, out err);
            return f != null ? new HttpResult { Status = 200, Body = f, ContentType = "image/jpeg" } : new HttpResult { Status = 0, Error = err };
        }

        // Keeps one MJPEG connection open while someone is watching; returns when nobody is, the stream should change, or on error.
        static void RunMjpeg(Camera c, string url, bool hd, string user, string pass)
        {
            HttpWebRequest req = null;
            try
            {
                req = MjpegRequest(url, user, pass, 15000);
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    var rd = new JpegStreamReader(resp.GetResponseStream());
                    c.LiveActive = true;
                    DateTime idleSince = DateTime.MinValue;
                    while (Running && !c.Removed)
                    {
                        var f = rd.Next();
                        if (f == null) throw new IOException("stream ended");
                        if (!IsJpeg(f)) continue;
                        NewFrame(c, f, hd);
                        if (c.Speed != "live") break;
                        string want; bool wantHd;
                        if (!WantedLive(c, out want, out wantHd) || want != url)
                        {
                            if (want == url) { if (idleSince == DateTime.MinValue) idleSince = DateTime.UtcNow; else if ((DateTime.UtcNow - idleSince).TotalSeconds > 10) break; }
                            else break;
                        }
                        else idleSince = DateTime.MinValue;
                    }
                }
            }
            catch (Exception e)
            {
                string msg = e is WebException && ((WebException)e).Response is HttpWebResponse
                    ? "live stream: HTTP " + (int)((HttpWebResponse)((WebException)e).Response).StatusCode : "live stream: " + e.Message;
                int f;
                lock (c.Lock) { f = ++c.Failures; c.Error = msg; }
                if (f == 3) Log("camera " + c.Name + " offline: " + msg);
                c.Wake.WaitOne(Math.Min(30000, 2000 << Math.Min(f - 1, 4)));
            }
            finally
            {
                c.LiveActive = false;
                if (req != null) try { req.Abort(); } catch { }
            }
        }

        // Which MJPEG stream (if any) this camera should be streaming right now.
        static bool WantedLive(Camera c, out string url, out bool hd)
        {
            DateTime now = DateTime.UtcNow;
            bool focus = c.FocusUntil > now;
            hd = c.HdUntil > now && (c.HiSnap != null || c.HiMjpeg != null);
            lock (c.Lock) url = hd ? c.HiMjpeg : c.GridMjpeg;
            if (hd && url == null) { hd = false; lock (c.Lock) url = c.GridMjpeg; }
            return c.Speed == "live" && url != null && (focus || c.JpegViewers > 0);
        }

        static void NewFrame(Camera c, byte[] f, bool hd)
        {
            DateTime now = DateTime.UtcNow;
            lock (c.Lock)
            {
                if (c.Failures > 0 && c.LastOk != DateTime.MinValue) Log("camera " + c.Name + " back online");
                if (c.Failures >= 3) c.ClockDue = true;   // it may have lost power: check its clock again
                c.Jpeg = f; c.Seq++; c.LastOk = now; c.Failures = 0; c.Error = ""; c.LastWasHd = hd;
                c.FrameTimes.Enqueue(now);
                while (c.FrameTimes.Count > 0 && (now - c.FrameTimes.Peek()).TotalSeconds > 5) c.FrameTimes.Dequeue();
            }
            if ((now - c.LastSaved).TotalSeconds > 60) SaveSnap(c);
            lock (FrameSignal) { FrameCounter++; Monitor.PulseAll(FrameSignal); }
        }

        static double Fps(Camera c)
        {
            DateTime now = DateTime.UtcNow;
            lock (c.Lock)
            {
                int n = 0;
                foreach (var t in c.FrameTimes) if ((now - t).TotalSeconds <= 5) n++;
                return Math.Round(n / 5.0, 1);
            }
        }

        // ------------------------------------------------------------ push feed to browsers
        // One long HTTP response per browser carries every camera's frames: "F <id> <seq> <length>\n" + JPEG bytes.
        // (One connection for the whole wall: browsers allow only ~6 connections per server.)
        // Per-camera state of one browser's feed.
        class FeedCam
        {
            public Camera Cam;
            public VideoSession Video;
            public bool InitSent, JpegCounted;
            public long NextFrag;
            public int SentSeq = -1;
            public DateTime SentAt = DateTime.MinValue, VideoRetry = DateTime.MinValue;
            public OverlaySub Ov;                     // CamWall AI detections for this camera (when the viewer wants them)
            public long OvSeq, ZSeq;
            public DateTime OvSentAt = DateTime.MinValue, OvRetry = DateTime.MinValue;
        }

        //   ?focus=<camera>&hd=1   only that camera (full screen), otherwise every camera (the wall)
        //   ?fps=N                 picture rate cap per camera     ?low=1  smaller video for slow links
        //   ?video=av1,hevc,h264   codecs this browser decodes in hardware, best first (omit for pictures only)
        //   ?fq=1                  full quality even from a mesh address      ?ov=1  CamWall AI overlays
        //   ?as=<seq>              Alerts sidebar: alerts changed after <seq>, then each new one (CamWall.Alerts.cs)
        // Records: "O <camera> <length>\n" + detection JSON, "Z <camera> <length>\n" + zones JSON (CamWall.Overlay.cs),
        //          "A <length>\n" + alerts JSON { nowMs, seq, alerts },
        //          "F <camera> <seq> <utc> <length>\n" + JPEG (utc: when CamWall got the picture),
        //          "V <camera> [<utc0>] <length>\n" + fMP4 fragment (utc0: UTC ms of media time 0, see MediaZeroUtc;
        //          the browser draws overlays for the picture's own time). The length is always the last field.
        static void ServeFeed(WebContext ctx)
        {
            var q = ctx.Request.QueryString;
            Camera focus = Find(q["focus"]);
            bool hd = q["hd"] == "1";
            // the small tier for "Save bandwidth" and for AREDN mesh viewers, unless they asked for full quality
            bool low = q["low"] == "1" || (IsMeshViewer(ctx.Request.RemoteAddress) && q["fq"] != "1");
            double maxFps = D(q["fps"]);
            if (maxFps <= 0) maxFps = focus != null ? 30 : 5;
            int gapMs = (int)(1000 / Math.Min(30, Math.Max(0.2, maxFps)));
            var codecs = new List<string>();
            foreach (var v in (q["video"] ?? "").Split(',')) if (Array.IndexOf(CodecOrder, v.Trim()) >= 0) codecs.Add(v.Trim());
            string quality = (focus != null ? "full" : "wall") + (low ? "-low" : "");
            bool overlays = q["ov"] == "1";
            int ovGapMs = low ? 500 : 0;   // mesh viewers: at most 2 overlay updates a second
            long alertsSent = -1;
            if (q["as"] != null && !long.TryParse(q["as"], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out alertsSent)) alertsSent = 0;

            var resp = ctx.Response;
            resp.StatusCode = 200;
            resp.ContentType = "application/octet-stream";
            resp.SetHeader("Cache-Control", "no-store");
            resp.SetHeader("X-Accel-Buffering", "no");   // in case a reverse proxy sits in front
            var output = resp.OutputStream;
            var state = new Dictionary<string, FeedCam>();
            DateTime lastWrite = DateTime.UtcNow;
            try
            {
                while (Running && !ctx.Aborted)
                {
                    long seen;
                    lock (FrameSignal) seen = FrameCounter;
                    DateTime now = DateTime.UtcNow;
                    var cams = new List<Camera>();
                    if (focus != null) { if (focus.Removed) break; cams.Add(focus); }
                    else lock (CamsLock) cams.AddRange(Cams.Values);
                    // forget cameras that were removed
                    foreach (var id in new List<string>(state.Keys))
                        if (!cams.Exists(x => x.Id == id)) { DropFeedCam(state[id]); state.Remove(id); }

                    // --- Alerts sidebar: whatever changed since the last record
                    if (alertsSent >= 0 && LatestAlertSeq() != alertsSent)
                    {
                        var ad = AlertsSince(alertsSent);
                        alertsSent = (long)ad["seq"];
                        if (((List<object>)ad["alerts"]).Count > 0)
                        {
                            var ab = Encoding.UTF8.GetBytes(Json.Serialize(ad));
                            Write(output, "A " + ab.Length + "\n", ab);
                            lastWrite = now;
                        }
                    }

                    bool waiting = false;
                    foreach (var c in cams)
                    {
                        FeedCam fc;
                        if (!state.TryGetValue(c.Id, out fc)) state[c.Id] = fc = new FeedCam { Cam = c };

                        // --- CamWall AI overlays: one upstream subscription per camera, shared by every viewer
                        if (overlays)
                        {
                            if (fc.Ov != null && (fc.Ov.Stop || !OverlayAvailable(c))) { ReleaseOverlay(fc.Ov); fc.Ov = null; fc.OvRetry = now.AddSeconds(10); }
                            if (fc.Ov == null && now >= fc.OvRetry && OverlayAvailable(c)) { fc.Ov = AcquireOverlay(c); fc.OvSeq = 0; fc.ZSeq = 0; }
                            if (fc.Ov != null)
                            {
                                byte[] zb = null, ob = null;
                                bool pend = false;
                                lock (OverlaySubs)
                                {
                                    if (fc.Ov.ZonesSeq != fc.ZSeq) { zb = fc.Ov.Zones; fc.ZSeq = fc.Ov.ZonesSeq; }
                                    if (fc.Ov.Seq != fc.OvSeq)
                                    {
                                        if ((now - fc.OvSentAt).TotalMilliseconds >= ovGapMs) { ob = fc.Ov.Latest; fc.OvSeq = fc.Ov.Seq; }
                                        else pend = true;
                                    }
                                }
                                if (zb != null) Write(output, "Z " + c.Id + " " + zb.Length + "\n", zb);
                                if (ob != null) { Write(output, "O " + c.Id + " " + ob.Length + "\n", ob); fc.OvSentAt = now; lastWrite = now; }
                                if (pend) waiting = true;
                            }
                        }

                        // --- video, when the camera is Live and this browser and computer share a codec
                        if (fc.Video != null && (fc.Video.Dead || c.Speed != "live"))
                        {
                            // the camera refused another main stream: try again at once (with the sub stream)
                            ReleaseVideo(fc.Video); fc.Video = null; fc.VideoRetry = now.AddSeconds(MainRefused(c) ? 1 : 30);
                            if (fc.InitSent) Write(output, "I " + c.Id + " none 0\n", null);   // tell the browser: back to pictures
                            fc.InitSent = false;
                        }
                        if (fc.Video == null && codecs.Count > 0 && c.Speed == "live" && now >= fc.VideoRetry)
                        {
                            fc.Video = AcquireVideo(c, quality, focus != null && hd, codecs);
                            if (fc.Video == null) fc.VideoRetry = now.AddSeconds(30);
                        }
                        if (fc.Video != null)
                        {
                            byte[] init; List<byte[]> frags; List<long> utc0s; long fragBase;
                            lock (VideoLock) { init = fc.Video.Init; frags = new List<byte[]>(fc.Video.Frags); utc0s = new List<long>(fc.Video.FragUtc0); fragBase = fc.Video.FragBase; }
                            if (!fc.InitSent && init != null && frags.Count > 0)
                            {
                                Write(output, "I " + c.Id + " " + fc.Video.CodecString + " " + init.Length + "\n", init);
                                fc.InitSent = true;
                                fc.NextFrag = fragBase + frags.Count - 1;   // newest fragment (each starts with a keyframe)
                            }
                            if (fc.InitSent)
                            {
                                if (fc.JpegCounted) { Interlocked.Decrement(ref c.JpegViewers); fc.JpegCounted = false; }
                                if (fc.NextFrag < fragBase) fc.NextFrag = fragBase;   // fell behind: skip ahead
                                for (; fc.NextFrag < fragBase + frags.Count; fc.NextFrag++)
                                {
                                    int fi = (int)(fc.NextFrag - fragBase);
                                    var f = frags[fi];
                                    long u0 = fi < utc0s.Count ? utc0s[fi] : long.MinValue;
                                    Write(output, "V " + c.Id + " " + (u0 != long.MinValue ? u0.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " : "") + f.Length + "\n", f);
                                    lastWrite = now;
                                }
                                continue;
                            }
                            // encoder still starting: keep showing pictures meanwhile
                        }

                        // --- pictures
                        if (!fc.JpegCounted) { Interlocked.Increment(ref c.JpegViewers); fc.JpegCounted = true; c.Wake.Set(); }
                        if (focus != null)
                        {
                            focus.FocusUntil = now.AddSeconds(8);
                            focus.HdUntil = hd ? now.AddSeconds(8) : DateTime.MinValue;
                        }
                        byte[] jpg; int seq; DateTime got;
                        lock (c.Lock) { jpg = c.Jpeg; seq = c.Seq; got = c.LastOk; }
                        if (jpg == null || seq == fc.SentSeq) continue;
                        if ((now - fc.SentAt).TotalMilliseconds < gapMs) { waiting = true; continue; }
                        Write(output, "F " + c.Id + " " + seq + " " + UnixMs(got) + " " + jpg.Length + "\n", jpg);
                        fc.SentSeq = seq; fc.SentAt = now; lastWrite = now;
                    }
                    if ((now - lastWrite).TotalSeconds >= 10) { Write(output, "H\n", null); lastWrite = now; }   // heartbeat: notices closed browsers
                    lock (FrameSignal) if (FrameCounter == seen) Monitor.Wait(FrameSignal, waiting ? Math.Min(gapMs, 200) : 2000);
                }
            }
            catch { }   // browser went away
            finally
            {
                foreach (var fc in state.Values) DropFeedCam(fc);
                try { resp.Abort(); } catch { }
            }
        }

        static void DropFeedCam(FeedCam fc)
        {
            if (fc.JpegCounted) { Interlocked.Decrement(ref fc.Cam.JpegViewers); fc.JpegCounted = false; }
            if (fc.Video != null) { ReleaseVideo(fc.Video); fc.Video = null; }
            if (fc.Ov != null) { ReleaseOverlay(fc.Ov); fc.Ov = null; }
        }

        // UTC milliseconds of a DateTime kept in UTC (0 for "never")
        static long UnixMs(DateTime utc) { return utc == DateTime.MinValue ? 0 : (long)(utc - DateTime.UnixEpoch).TotalMilliseconds; }

        static void Write(Stream output, string head, byte[] body)
        {
            var h = Encoding.ASCII.GetBytes(head);
            output.Write(h, 0, h.Length);
            if (body != null && body.Length > 0) output.Write(body, 0, body.Length);
            output.Flush();   // send each frame now, not when a buffer fills
        }
    }
}
