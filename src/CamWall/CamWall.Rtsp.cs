// CamWall - RTSP-only cameras: testing RTSP addresses, wall pictures from an RTSP stream (ffmpeg), editing a camera's
// RTSP addresses, and the make/model templates (www/camera-templates.json) used by Add by URL, Inspect and the scan.
//
//   GET  /api/admin/templates      { ok, brands:[{ id, brand, match, ports, models:[{ id, name, rtspPort, httpPort, main, sub, snapshot, unsure, notes }] }], ffmpeg }
//   POST /api/admin/url-test       { snapUrl, hdUrl, mjpegUrl, rtspUrl, rtspSubUrl, user, password } -> data: { <field>: { ok, text, width, height, encoding } }
//   POST /api/admin/camera-rtsp    { id, mainUrl, subUrl, user?, password? }   test, then replace the camera's RTSP main/sub addresses
//
// A camera whose chosen wall (or full-screen) stream has an RTSP address but no snapshot or MJPEG address gets its
// pictures from ffmpeg: one frame now and then while nobody watches, a steady JPEG stream while someone does.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace CamWall
{
    // The result of testing one RTSP address.
    public class RtspCheck
    {
        public bool Ok;
        public int Status;                 // RTSP status of DESCRIBE (0 = no connection)
        public string Error, Encoding, User, Pass;
        public int Width, Height;
        public byte[] Jpeg;
    }

    public static partial class Server
    {
        const int RtspIdleMs = 10000;   // nobody watching: a picture from an RTSP-only camera every 10 s at most (each one opens the stream)
        static readonly int[] RtspPorts = { 554, 8554, 88, 7447, 10554 };

        // ------------------------------------------------------------ make/model templates
        static List<Dictionary<string, object>> templateBrands;
        static DateTime templatesStamp = DateTime.MinValue;
        static readonly object TemplatesLock = new object();

        static List<Dictionary<string, object>> TemplateBrands()
        {
            string f = Path.Combine(WwwDir, "camera-templates.json");
            lock (TemplatesLock)
            {
                DateTime m = File.Exists(f) ? File.GetLastWriteTimeUtc(f) : DateTime.MinValue;
                if (templateBrands == null || m != templatesStamp)
                {
                    templatesStamp = m;
                    try { templateBrands = Items(Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(f)), "brands"); }
                    catch (Exception e) { templateBrands = new List<Dictionary<string, object>>(); Log("camera templates: could not read " + f + ": " + e.Message); }
                }
                return templateBrands;
            }
        }

        static Dictionary<string, object> AdminTemplates()
        {
            return new Dictionary<string, object> { { "ok", true }, { "brands", TemplateBrands() }, { "ffmpeg", FfmpegPath != null } };
        }

        // {ch} = channel, {ch2} = channel as two digits, {ch-1} = channel counted from 0
        static string FillPath(string path, int ch)
        {
            return (path ?? "").Replace("{ch2}", ch.ToString("00", CultureInfo.InvariantCulture))
                               .Replace("{ch-1}", (ch - 1).ToString(CultureInfo.InvariantCulture))
                               .Replace("{ch}", ch.ToString(CultureInfo.InvariantCulture));
        }

        // The brand a device's self-description (web server, realm, title, RTSP banner, ONVIF model, host name) points to;
        // failing that, a brand's typical port (only with RTSP open too). null if nothing fits.
        static string GuessBrand(string text, List<int> ports)
        {
            foreach (var b in TemplateBrands())
            {
                string m = S(b, "match", "");
                if (m.Length == 0) continue;
                try { if (Regex.IsMatch(text ?? "", "(?i)" + m)) return S(b, "brand", null); } catch { }
            }
            if (ports != null && ports.Contains(554))
                foreach (var b in TemplateBrands())
                    foreach (var p in L(b, "ports", new string[0]))
                    {
                        int n;
                        if (int.TryParse(p, out n) && ports.Contains(n)) return S(b, "brand", null) + " (by its ports)";
                    }
            return null;
        }

        // ------------------------------------------------------------ RTSP addresses
        // "rtsp://user:pass@host/path" -> "rtsp://host/path", with the login handed back (unescaped). The last @ before the path counts.
        static string SplitLogin(string url, out string user, out string pass)
        {
            user = null; pass = null;
            var m = Regex.Match(url ?? "", @"^([a-z][a-z0-9+.-]*://)([^/?#]*)@([^@/?#]*(?:[/?#].*)?)$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (!m.Success) return url;
            string ui = m.Groups[2].Value;
            int i = ui.IndexOf(':');
            try { user = Uri.UnescapeDataString(i < 0 ? ui : ui.Substring(0, i)); pass = i < 0 ? "" : Uri.UnescapeDataString(ui.Substring(i + 1)); }
            catch { user = i < 0 ? ui : ui.Substring(0, i); pass = i < 0 ? "" : ui.Substring(i + 1); }
            return m.Groups[1].Value + m.Groups[3].Value;
        }

        static string CheckRtspUrl(string url)
        {
            if (url.Length == 0) return null;
            Uri u;
            if (!Uri.TryCreate(url, UriKind.Absolute, out u) || (u.Scheme != "rtsp" && u.Scheme != "rtsps") || u.Host.Length == 0)
                return "'" + url + "' isn't an rtsp:// address.";
            if (url.Contains("{")) return "'" + url + "' still has a {placeholder} from the template: replace it with the real value.";
            return null;
        }

        static string RedactUrl(string s)
        {
            return Regex.Replace(s ?? "", @"(\w+://)[^/@\s]+@", "$1***@");
        }

        // Logins to try on a camera's RTSP address: the one typed (or in the URL); otherwise none, then the saved logins in order.
        static List<Cred> RtspCreds(string user, string pass)
        {
            if (!string.IsNullOrEmpty(user)) return new List<Cred> { new Cred(user, pass) };
            var l = new List<Cred> { new Cred("", "") };
            foreach (var c in CredList()) if (c.User.Length > 0) l.Add(c);
            return l;
        }

        // RTSP DESCRIBE: the status (200, 401, 404...; 0 = no connection, -1 = not an RTSP server) and the SDP.
        static int RtspDescribe(string url, string user, string pass, int timeoutMs, out string sdp, out string error)
        {
            sdp = null; error = null;
            Uri u;
            if (!Uri.TryCreate(url, UriKind.Absolute, out u)) { error = "not a valid address"; return -1; }
            int port = u.Port > 0 ? u.Port : 554;
            try
            {
                using (var tcp = new TcpClient())
                {
                    var ar = tcp.BeginConnect(u.Host, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) { error = "nothing answered on port " + port; return 0; }
                    tcp.EndConnect(ar);
                    tcp.ReceiveTimeout = timeoutMs; tcp.SendTimeout = timeoutMs;
                    var rt = new Rtsp { Stream = tcp.GetStream(), User = user, Pass = pass };
                    var r = rt.Request("DESCRIBE", url, "Accept: application/sdp\r\n");
                    if (r.Status == 0) { error = "that port doesn't speak RTSP"; return -1; }
                    sdp = r.Body;
                    return r.Status;
                }
            }
            catch (Exception e) { error = e is SocketException ? "connection failed (" + e.Message + ")" : e.Message; return 0; }
        }

        // The video codec an SDP announces ("H.264", "H.265", "JPEG"...), or null.
        static string SdpEncoding(string sdp)
        {
            bool video = false;
            foreach (var raw in (sdp ?? "").Split('\n'))
            {
                string l = raw.Trim();
                if (l.StartsWith("m=")) video = l.StartsWith("m=video");
                else if (video && l.StartsWith("a=rtpmap:"))
                {
                    var m = Regex.Match(l, @"^a=rtpmap:\d+\s+([A-Za-z0-9-]+)/");
                    if (m.Success) return NormEncoding(m.Groups[1].Value);
                }
            }
            return null;
        }

        // ffmpeg input arguments for a picture or stream source (RTSP with its login, or one of CamWall's own HTTP relays).
        // The login never goes on ffmpeg's command line: CameraLogin gives ffmpeg a one-use loopback address instead.
        static string FfmpegInput(string url, string user, string pass, int timeoutMs)
        {
            bool rtsp = url.StartsWith("rtsp", StringComparison.OrdinalIgnoreCase);
            string input = CameraLogin.Url(url, rtsp ? user : null, rtsp ? pass : null);
            return (rtsp ? "-rtsp_transport tcp -timeout " : "-rw_timeout ") + (timeoutMs * 1000L).ToString(CultureInfo.InvariantCulture) +
                   " -i \"" + input.Replace("\"", "%22") + "\"";
        }

        // One frame of an RTSP stream as JPEG (ffmpeg), with the stream's codec and size. null + error on failure.
        static byte[] RtspGrab(string url, string user, string pass, int timeoutMs, out string encoding, out int width, out int height, out string error)
        {
            encoding = null; width = 0; height = 0; error = null;
            if (FfmpegPath == null) { error = "ffmpeg isn't available (needed for pictures from RTSP)"; return null; }
            Process p;
            try
            {
                p = ChildProcesses.Start(new ProcessStartInfo {
                    FileName = FfmpegPath, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    Arguments = "-hide_banner -nostdin -loglevel info " + FfmpegInput(url, user, pass, timeoutMs) +
                                " -an -sn -dn -frames:v 1 -q:v 3 -f image2pipe -c:v mjpeg pipe:1" });
            }
            catch (Exception e) { error = "could not start ffmpeg: " + e.Message; return null; }
            var outTask = Task.Run(() => { using (var ms = new MemoryStream()) { p.StandardOutput.BaseStream.CopyTo(ms); return ms.ToArray(); } });
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs + 5000)) { try { p.Kill(); } catch { } error = "no picture within " + (timeoutMs / 1000) + " s"; return null; }
            byte[] jpg;
            string err;
            try { jpg = outTask.Result; err = errTask.Result; } catch { jpg = null; err = ""; }
            // the input's video line, before ffmpeg describes its own output
            int o = err.IndexOf("Output #0", StringComparison.Ordinal);
            string inPart = o >= 0 ? err.Substring(0, o) : err;
            var m = Regex.Match(inPart, @"Stream #\d+:\d+[^\n]*?: Video: ([A-Za-z0-9_]+)[^\n]*?, (\d{2,5})x(\d{2,5})");
            if (m.Success)
            {
                encoding = NormEncoding(m.Groups[1].Value == "mjpeg" ? "JPEG" : m.Groups[1].Value);
                width = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                height = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            }
            if (IsJpeg(jpg)) return jpg;
            string last = "";
            foreach (var line in err.Split('\n')) { string t = line.Trim(); if (t.Length > 0 && !t.StartsWith("Stream #") && !t.StartsWith("Input #") && !t.StartsWith("Metadata")) last = t; }
            error = RedactUrl(last.Length > 0 ? last : "ffmpeg exited without a picture");
            if (error.Length > 200) error = error.Substring(0, 200);
            return null;
        }

        // Tests an RTSP address with the given logins: DESCRIBE (quick, tells a wrong path from a wrong login), then
        // one frame through ffmpeg (codec and size; proves pictures work). rtsps:// goes straight to ffmpeg.
        static RtspCheck TestRtsp(string url, List<Cred> creds)
        {
            var r = new RtspCheck();
            Cred ok = null;
            bool tls = url.StartsWith("rtsps:", StringComparison.OrdinalIgnoreCase);
            if (!tls)
            {
                int rejected = 0;
                foreach (var cr in creds)
                {
                    string sdp, err;
                    int st = RtspDescribe(url, cr.User, cr.Pass, 6000, out sdp, out err);
                    r.Status = st;
                    if (st == 200) { ok = cr; r.Encoding = SdpEncoding(sdp); break; }
                    if (st == 401 || st == 403) { rejected++; continue; }
                    r.Error = st == 404 ? "no stream at that path (RTSP 404 Not Found)"
                            : st > 0 ? "the camera answered RTSP " + st
                            : err ?? "no answer";
                    return r;   // not a login problem: other logins won't help
                }
                if (ok == null)
                {
                    r.Error = creds.Count == 1
                        ? (string.IsNullOrEmpty(creds[0].User) ? "the camera wants a login" : "the camera rejected the login '" + creds[0].User + "'")
                        : "the camera rejected every login tried (" + rejected + ")";
                    return r;
                }
            }
            else ok = creds.Count > 0 ? creds[0] : new Cred("", "");
            r.User = ok.User; r.Pass = ok.Pass;
            if (FfmpegPath == null)
            {
                if (tls) { r.Error = "rtsps:// addresses can only be checked with ffmpeg, which CamWall can't find"; return r; }
                r.Ok = true;   // the stream exists; size unknown without ffmpeg
                return r;
            }
            string enc, gerr;
            int w, h;
            var jpg = RtspGrab(url, ok.User, ok.Pass, 15000, out enc, out w, out h, out gerr);
            if (jpg == null) { r.Error = (tls ? "" : "the stream opened, but ") + "no picture came: " + gerr; return r; }
            r.Jpeg = jpg;
            r.Encoding = enc ?? r.Encoding;
            if (w > 0) { r.Width = w; r.Height = h; } else JpegSize(jpg, out r.Width, out r.Height);
            r.Ok = true;
            return r;
        }

        static string CheckText(RtspCheck r)
        {
            if (!r.Ok) return r.Error;
            var parts = new List<string>();
            if (r.Width > 0) parts.Add(r.Width + "×" + r.Height);
            if (r.Encoding != null) parts.Add(r.Encoding);
            if (!string.IsNullOrEmpty(r.User)) parts.Add("login '" + r.User + "'");
            return "works" + (parts.Count > 0 ? " (" + string.Join(", ", parts) + ")" : "") + (r.Jpeg == null && FfmpegPath == null ? "; no ffmpeg, so no picture check" : "");
        }

        static StreamInfo RtspStream(string role, string url, RtspCheck r)
        {
            return new StreamInfo { Key = "rtsp-" + role.ToLowerInvariant(), Name = "RTSP " + role.ToLowerInvariant(), Role = role, Rtsp = url,
                                    Encoding = r.Encoding, Width = r.Width, Height = r.Height };
        }

        // ------------------------------------------------------------ pictures from RTSP
        // The RTSP address this camera's pictures come from right now (the chosen stream has no snapshot or MJPEG address),
        // and whether a steady picture stream is wanted (someone watches, not mesh-friendly).
        static bool WantedRtspPictures(Camera c, out string url, out bool hd, out int fps)
        {
            DateTime now = DateTime.UtcNow;
            bool focus = c.FocusUntil > now;
            fps = focus ? 10 : 5;
            lock (c.Lock)
            {
                hd = c.HdUntil > now && (c.HiSnap != null || c.HiMjpeg != null || c.HiRtsp != null);
                bool http = hd ? (c.HiSnap != null || c.HiMjpeg != null) : (c.GridSnap != null || c.GridMjpeg != null);
                url = http ? null : hd ? c.HiRtsp : c.GridRtsp;
            }
            return url != null && FfmpegPath != null && c.Speed != "mesh" && (focus || c.JpegViewers > 0);
        }

        // An add-on already reads this stream through CamWall's relay: take pictures from that instead of a second camera connection.
        static string SharedRtspInput(Camera c, string url)
        {
            StreamInfo s = null;
            lock (c.Lock) foreach (var x in c.Streams) if (x.Rtsp == url) { s = x; break; }
            var rel = s == null ? null : LocalRelayInput(c, s);
            return rel != null ? rel.HttpVideo : null;
        }

        static HttpResult RtspSnapshot(Camera c, string url, string user, string pass, int timeoutMs)
        {
            string shared = SharedRtspInput(c, url);
            string enc, err; int w, h;
            var jpg = shared != null ? RtspGrab(shared, null, null, timeoutMs, out enc, out w, out h, out err)
                                     : RtspGrab(url, user, pass, timeoutMs, out enc, out w, out h, out err);
            return jpg != null ? new HttpResult { Status = 200, Body = jpg, ContentType = "image/jpeg" } : new HttpResult { Status = 0, Error = "RTSP: " + err };
        }

        // Keeps one ffmpeg reading the RTSP stream and writing JPEG frames while someone watches; returns when nobody
        // has for 10 seconds, the stream or rate should change, or on error. Like RunMjpeg for MJPEG cameras.
        static void RunRtspPictures(Camera c, string url, bool hd, int fps, string user, string pass)
        {
            Process p = null;
            var errs = new Queue<string>();
            try
            {
                string shared = SharedRtspInput(c, url);
                int maxW = hd || c.FocusUntil > DateTime.UtcNow ? 1920 : 960;
                p = ChildProcesses.Start(new ProcessStartInfo {
                    FileName = FfmpegPath, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    Arguments = "-hide_banner -loglevel error -nostdin -fflags nobuffer -flags low_delay " +
                                (shared != null ? FfmpegInput(shared, null, null, 15000) : FfmpegInput(url, user, pass, 15000)) +
                                " -an -sn -dn -vf \"fps=" + fps + ",scale='min(" + maxW + ",iw)':-2\" -q:v 5 -f image2pipe -c:v mjpeg pipe:1" });
                p.ErrorDataReceived += delegate(object o, DataReceivedEventArgs ev)
                {
                    if (string.IsNullOrEmpty(ev.Data)) return;
                    lock (errs) { errs.Enqueue(RedactUrl(ev.Data)); while (errs.Count > 5) errs.Dequeue(); }
                };
                p.BeginErrorReadLine();
                var rd = new JpegStreamReader(p.StandardOutput.BaseStream);
                c.LiveActive = true;
                DateTime idleSince = DateTime.MinValue;
                while (Running && !c.Removed)
                {
                    var f = rd.Next();
                    if (f == null)
                    {
                        string last = null;
                        lock (errs) foreach (var e in errs) last = e;
                        throw new IOException(last ?? "the stream ended");
                    }
                    if (!IsJpeg(f)) continue;
                    NewFrame(c, f, hd);
                    string want; bool wantHd; int wantFps;
                    bool wanted = WantedRtspPictures(c, out want, out wantHd, out wantFps);
                    if (want != url || wantFps != fps) break;
                    if (!wanted) { if (idleSince == DateTime.MinValue) idleSince = DateTime.UtcNow; else if ((DateTime.UtcNow - idleSince).TotalSeconds > 10) break; }
                    else idleSince = DateTime.MinValue;
                }
            }
            catch (Exception e)
            {
                string msg = "RTSP pictures: " + e.Message;
                if (msg.Length > 200) msg = msg.Substring(0, 200);
                int f;
                lock (c.Lock) { f = ++c.Failures; c.Error = msg; }
                if (f == 3) Log("camera " + c.Name + " offline: " + msg);
                c.Wake.WaitOne(Math.Min(30000, 2000 << Math.Min(f - 1, 4)));
            }
            finally
            {
                c.LiveActive = false;
                if (p != null) try { if (!p.HasExited) p.Kill(); } catch { }
            }
        }

        // ------------------------------------------------------------ Settings: test addresses, edit a camera's RTSP addresses
        // Tests every address given (in parallel) without adding anything.
        static string AdminUrlTest(Dictionary<string, object> b, out object data)
        {
            data = null;
            string user = S(b, "user", "").Trim(), pass = S(b, "password", "");
            var results = new Dictionary<string, object>();
            var threads = new List<Thread>();
            foreach (var field in new[] { "rtspUrl", "rtspSubUrl", "snapUrl", "hdUrl", "mjpegUrl" })
            {
                string raw = S(b, field, "").Trim();
                if (raw.Length == 0) continue;
                string f = field;
                threads.Add(StartThread(delegate
                {
                    var res = new Dictionary<string, object>();
                    try
                    {
                        string u, p, url = SplitLogin(raw, out u, out p);
                        if (u == null) { u = user; p = pass; }
                        if (f.StartsWith("rtsp"))
                        {
                            string bad = CheckRtspUrl(url);
                            if (bad != null) { res["ok"] = false; res["text"] = bad; }
                            else
                            {
                                var r = TestRtsp(url, RtspCreds(u, p));
                                res["ok"] = r.Ok; res["text"] = CheckText(r); res["width"] = r.Width; res["height"] = r.Height; res["encoding"] = r.Encoding;
                            }
                        }
                        else
                        {
                            string bad = CheckUrl(url, false);
                            if (bad != null) { res["ok"] = false; res["text"] = bad; }
                            else if (f == "mjpegUrl")
                            {
                                string err;
                                var fr = MjpegFirstFrame(url, u, p, 10000, out err);
                                int w = 0, h = 0;
                                if (fr != null) JpegSize(fr, out w, out h);
                                res["ok"] = fr != null; res["text"] = fr != null ? "works (" + w + "×" + h + " MJPEG)" : err;
                                res["width"] = w; res["height"] = h;
                            }
                            else
                            {
                                HttpResult r = null;
                                foreach (var cr in RtspCreds(u, p))
                                {
                                    r = Http("GET", url, CredOf(cr.User, cr.Pass), 20000, null, null);
                                    if (r.Status != 401) break;
                                }
                                bool ok = r != null && r.Status == 200 && IsJpeg(r.Body);
                                int w = 0, h = 0;
                                if (ok) JpegSize(r.Body, out w, out h);
                                res["ok"] = ok; res["text"] = ok ? "works (" + w + "×" + h + ", " + r.Body.Length / 1024 + " KB)" : "no JPEG picture (" + NotImage(r) + ")";
                                res["width"] = w; res["height"] = h;
                            }
                        }
                    }
                    catch (Exception e) { res["ok"] = false; res["text"] = "test failed: " + e.Message; }
                    lock (results) results[f] = res;
                }, "url-test"));
            }
            if (threads.Count == 0) return "Enter at least one address to test.";
            foreach (var t in threads) t.Join();
            data = results;
            return null;
        }

        // Points a camera's Main or Sub RTSP address at url (empty = remove it). Caller holds c.Lock.
        static void SetRtspStream(Camera c, string role, string url, RtspCheck r)
        {
            var s = StreamByKey(c, "rtsp-" + role.ToLowerInvariant());
            if (s == null) foreach (var x in c.Streams) if (x.Rtsp != null && SameRole(x.Role, role)) { s = x; break; }
            if (url.Length == 0)
            {
                if (s != null) { s.Rtsp = null; if (s.Snapshot == null && s.Mjpeg == null) c.Streams.Remove(s); }
                return;
            }
            if (s == null) { s = RtspStream(role, url, r); c.Streams.Add(s); return; }
            s.Rtsp = url;
            if (r.Encoding != null) s.Encoding = r.Encoding;
            if (r.Width > 0) { s.Width = r.Width; s.Height = r.Height; }
        }

        static string AdminCameraRtsp(Dictionary<string, object> b, out object data)
        {
            data = null;
            var c = FindRaw(S(b, "id", ""));
            if (c == null) return "No such camera.";
            string mu, mp, su, sp;
            string main = SplitLogin(S(b, "mainUrl", "").Trim(), out mu, out mp), sub = SplitLogin(S(b, "subUrl", "").Trim(), out su, out sp);
            string bad = CheckRtspUrl(main) ?? CheckRtspUrl(sub);
            if (bad != null) return bad;
            bool hasHttp = false;
            lock (c.Lock) foreach (var s in c.Streams) if (s.Snapshot != null || s.Mjpeg != null) hasHttp = true;
            if (main.Length == 0 && sub.Length == 0 && !hasHttp) return "This camera's pictures come from RTSP: keep at least one RTSP address.";
            if ((main.Length > 0 || sub.Length > 0) && !hasHttp && FfmpegPath == null) return "Pictures from RTSP need ffmpeg, which CamWall can't find.";
            // the login: typed in the editor, else in the address, else the camera's own (then the saved logins if it has none)
            string user = S(b, "user", "").Trim(), pass = S(b, "password", "");
            List<Cred> creds;
            if (user.Length > 0 && pass.Length > 0) creds = new List<Cred> { new Cred(user, pass) };
            else if (mu != null || su != null) creds = new List<Cred> { new Cred(mu ?? su, mu != null ? mp : sp) };
            else lock (c.Lock) creds = string.IsNullOrEmpty(c.User) ? RtspCreds("", "") : new List<Cred> { new Cred(c.User, c.Pass) };
            RtspCheck rm = null, rs = null;
            var t1 = main.Length > 0 ? StartThread(delegate { rm = TestRtsp(main, creds); }, "rtsp-test") : null;
            var t2 = sub.Length > 0 ? StartThread(delegate { rs = TestRtsp(sub, creds); }, "rtsp-test") : null;
            if (t1 != null) t1.Join();
            if (t2 != null) t2.Join();
            if (rm != null && !rm.Ok) return "Main stream: " + rm.Error + ". Nothing changed.";
            if (rs != null && !rs.Ok) return "Sub-stream: " + rs.Error + ". Nothing changed.";
            var found = rm ?? rs;
            lock (c.Lock)
            {
                SetRtspStream(c, "Main", main, rm);
                SetRtspStream(c, "Sub", sub, rs);
                if (found != null && (creds.Count == 1 || string.IsNullOrEmpty(c.User)) && found.User != null) { c.User = found.User; c.Pass = found.Pass; }
                AssignRoles(c.Streams);
                if (!hasHttp) ChooseDefaultStreams(c);   // RTSP-only: smallest stream on the wall, largest full screen
                else
                {
                    // snapshot/MJPEG pictures stay as they are; only RTSP picture addresses follow the change
                    var w = StreamByKey(c, c.WallStream);
                    var fs = StreamByKey(c, c.FocusStream);
                    c.GridRtsp = c.GridSnap == null && c.GridMjpeg == null && w != null ? w.Rtsp : null;
                    c.HiRtsp = c.HiSnap == null && c.HiMjpeg == null && c.HiRtsp != null && fs != null ? fs.Rtsp : null;
                    if (c.GridSnap == null && c.GridMjpeg == null && c.GridRtsp == null) ChooseDefaultStreams(c);
                }
                c.Failures = Math.Min(c.Failures, 1);
                var l = new List<object>();
                foreach (var s in c.Streams) l.Add(s.ToDict());
                data = new Dictionary<string, object> { { "streams", l }, { "main", rm == null ? null : CheckText(rm) }, { "sub", rs == null ? null : CheckText(rs) } };
            }
            c.Wake.Set();
            SaveState();
            Log("camera '" + c.Name + "': RTSP addresses changed from Settings (main " + (main.Length > 0 ? RedactUrl(main) : "none") + ", sub " + (sub.Length > 0 ? RedactUrl(sub) : "none") + ")");
            return null;
        }

        // ------------------------------------------------------------ Inspect: the templates' RTSP paths when ONVIF is absent
        // Tries each template's main path on the RTSP ports that answer (the guessed brand first), with the camera's login
        // first. Stops when one works (then adds its sub-stream if that works too), and stops early when every login is
        // rejected, so a camera that locks out bad logins isn't provoked.
        static bool ProbeRtspTemplates(Camera c, string ip, List<int> open, List<Cred> creds, Dictionary<string, object> info, Action<string> log, out bool authFailed)
        {
            authFailed = false;
            if (creds == null || creds.Count == 0) creds = new List<Cred> { new Cred("", "") };
            var ports = new List<int>();
            var banners = new List<string>();
            foreach (int p in open)
            {
                if (Array.IndexOf(RtspPorts, p) < 0 && Array.IndexOf(ScanPorts, p) >= 0) continue;   // a known non-RTSP port
                string banner = RtspServer(ip, p, 2500);
                if (banner == null) continue;
                ports.Add(p);
                if (banner.Length > 0) banners.Add(banner);
            }
            if (ports.Count == 0) { Note(log, "No RTSP port answered, so no RTSP paths to try."); return false; }
            string text = string.Join(" ", banners) + " " + (info != null && info.ContainsKey("httpIdentity") ? info["httpIdentity"] as string : "");
            string guess = GuessBrand(text, open);
            if (info != null) info["brandGuess"] = guess;
            Note(log, "RTSP answers on port " + string.Join(", ", ports) + (banners.Count > 0 ? " (" + string.Join("; ", banners) + ")" : "") +
                      (guess != null ? "; looks like " + guess : "") + ". Trying the make and model templates' RTSP paths...");

            var tried = new HashSet<string>();
            var cands = new List<KeyValuePair<Dictionary<string, object>, Dictionary<string, object>>>();
            foreach (bool first in new[] { true, false })
                foreach (var b in TemplateBrands())
                {
                    string bn = S(b, "brand", "");
                    bool isGuess = guess != null && guess.StartsWith(bn, StringComparison.Ordinal);
                    if (isGuess != first) continue;
                    foreach (var m in Items(b, "models")) cands.Add(new KeyValuePair<Dictionary<string, object>, Dictionary<string, object>>(b, m));
                }
            var order = CredOrder(c, creds);
            foreach (var kv in cands)
            {
                var m = kv.Value;
                string main = FillPath(S(m, "main", ""), 1);
                if (main.Length == 0 || main.Contains("{")) continue;
                int tp = I(m, "rtspPort", 554);
                int port = ports.Contains(tp) ? tp : ports[0];
                string bas = "rtsp://" + c.Ip + (port == 554 ? "" : ":" + port);
                string url = bas + main;
                if (!tried.Add(url)) continue;
                int rejected = 0, status = 0;
                Cred ok = null;
                foreach (var cr in order)
                {
                    string sdp, err;
                    status = RtspDescribe(url, cr.User, cr.Pass, 5000, out sdp, out err);
                    if (status == 401 || status == 403) { rejected++; continue; }
                    if (status > 0) { c.User = cr.User; c.Pass = cr.Pass; order = CredOrder(c, creds); }   // this login gets past the door: try it first from now on
                    if (status == 200) ok = cr;
                    break;
                }
                if (ok == null)
                {
                    if (rejected == order.Count)
                    {
                        authFailed = true;
                        Note(log, "RTSP " + main + " rejected every login; stopping to avoid locking the camera.");
                        return false;
                    }
                    if (status <= 0) { ports.Remove(port); if (ports.Count == 0) { Note(log, "The RTSP port stopped answering."); return false; } }
                    continue;
                }
                string brand = S(kv.Key, "brand", "") + " " + S(m, "name", "");
                Note(log, "RTSP stream found: " + url + " (" + brand.Trim() + " template, login " + Who(ok) + ")");
                var mr = TestRtsp(url, new List<Cred> { ok });
                if (!mr.Ok) { Note(log, "...but no picture came from it: " + mr.Error); continue; }
                c.Streams.Add(RtspStream("Main", url, mr));
                Note(log, "Main stream: " + CheckText(mr));
                string sub = FillPath(S(m, "sub", ""), 1);
                if (sub.Length > 0 && !sub.Contains("{"))
                {
                    var sr = TestRtsp(bas + sub, new List<Cred> { ok });
                    if (sr.Ok) { c.Streams.Add(RtspStream("Sub", bas + sub, sr)); Note(log, "Sub-stream " + bas + sub + ": " + CheckText(sr)); }
                    else Note(log, "Sub-stream " + bas + sub + " didn't work (" + sr.Error + ").");
                }
                if (info != null) { info["template"] = S(m, "id", null); info["templateName"] = brand.Trim(); }
                return true;
            }
            Note(log, "None of the templates' RTSP paths worked. If you know the camera's RTSP address, use Add by URL.");
            return false;
        }
    }
}
