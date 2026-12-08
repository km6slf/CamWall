// CamWall.Core - keeps camera logins off ffmpeg's and ffprobe's command line.
//
// Given rtsp://user:password@camera/..., any local user could read the password in the process list (ps,
// /proc/<pid>/cmdline, Task Manager). Instead ffmpeg gets a one-use loopback address,
//   rtsp://127.0.0.1:<port>/<token>/<camera path>     or     http://127.0.0.1:<port>/<token>/<camera path>
// and this relay opens the camera connection and answers the camera's login challenge (Digest or Basic) itself.
// The token is random, good for the first connection only and for one minute, so copying it from the process list
// gets nobody anything. RTSP must be interleaved over TCP (-rtsp_transport tcp, as everywhere in CamWall); the
// video is passed through untouched, so packet timing (-debug_ts, StreamClock) is the same as a direct connection.
// rtsps:// and https:// cameras: ffmpeg talks plain RTSP/HTTP to the relay on loopback, the relay uses TLS to the
// camera (without checking its certificate, like ffmpeg).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace CamWall
{
    public static class CameraLogin
    {
        const int LeaseSeconds = 60, ConnectMs = 10000;

        class Lease
        {
            public string Scheme, HostPort, Host, Rest, User, Pass;
            public int Port;
            public DateTime Expires;
            public string Target { get { return Scheme + "://" + HostPort + Rest; } }
        }

        static readonly Dictionary<string, Lease> leases = new Dictionary<string, Lease>();
        static readonly object gate = new object();
        static TcpListener listener;
        static int port;
        public static Action<string> Log = delegate { };

        // The address to give ffmpeg/ffprobe for this camera address and login. A login in the url itself (user:pass@)
        // is used when user is empty. Without any login: the url as it is. Never returns a password.
        public static string Url(string url, string user, string pass)
        {
            if (string.IsNullOrEmpty(url)) return url;
            var m = Regex.Match(url, @"^(rtsps?|https?)://([^/?#]*)(.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (!m.Success) return url;
            string scheme = m.Groups[1].Value.ToLowerInvariant(), auth = m.Groups[2].Value, rest = m.Groups[3].Value;
            int at = auth.LastIndexOf('@');
            string hostPort = at >= 0 ? auth.Substring(at + 1) : auth;
            if (at >= 0 && string.IsNullOrEmpty(user))
            {
                string ui = auth.Substring(0, at);
                int c = ui.IndexOf(':');
                try { user = Uri.UnescapeDataString(c >= 0 ? ui.Substring(0, c) : ui); pass = c >= 0 ? Uri.UnescapeDataString(ui.Substring(c + 1)) : ""; }
                catch { user = null; }
            }
            string plain = scheme + "://" + hostPort + rest;
            if (string.IsNullOrEmpty(user)) return plain;
            string host; int p;
            if (!SplitHost(hostPort, scheme, out host, out p) || !EnsureListener()) return plain;   // no login rather than a password in the arguments
            string token = Token();
            lock (gate)
            {
                var now = DateTime.UtcNow;
                var old = new List<string>();
                foreach (var kv in leases) if (kv.Value.Expires < now) old.Add(kv.Key);
                foreach (var k in old) leases.Remove(k);
                leases[token] = new Lease { Scheme = scheme, HostPort = hostPort, Host = host, Port = p, Rest = rest, User = user, Pass = pass ?? "", Expires = now.AddSeconds(LeaseSeconds) };
            }
            return (scheme.StartsWith("rtsp") ? "rtsp" : "http") + "://127.0.0.1:" + port + "/" + token + rest;
        }

        // A line of ffmpeg output or an address with any user:password@ and relay token (?t=) masked.
        public static string Redact(string s)
        {
            s = Regex.Replace(s ?? "", @"(\w+://)[^/@\s""']+@", "$1***@");
            return Regex.Replace(s, @"([?&]t=)[^&\s""']+", "$1***");
        }

        static bool SplitHost(string hostPort, string scheme, out string host, out int p)
        {
            host = hostPort; p = scheme == "rtsp" ? 554 : scheme == "rtsps" ? 322 : scheme == "https" ? 443 : 80;
            string ps = null;
            if (hostPort.StartsWith("["))
            {
                int e = hostPort.IndexOf(']');
                if (e < 0) return false;
                host = hostPort.Substring(1, e - 1);
                if (e + 1 < hostPort.Length && hostPort[e + 1] == ':') ps = hostPort.Substring(e + 2);
            }
            else
            {
                int c = hostPort.LastIndexOf(':');
                if (c >= 0) { host = hostPort.Substring(0, c); ps = hostPort.Substring(c + 1); }
            }
            if (!string.IsNullOrEmpty(ps) && (!int.TryParse(ps, NumberStyles.None, CultureInfo.InvariantCulture, out p) || p <= 0 || p > 65535)) return false;
            return host.Length > 0;
        }

        static string Token()
        {
            var b = new byte[16];
            RandomNumberGenerator.Fill(b);
            return Convert.ToHexString(b).ToLowerInvariant();
        }

        static bool EnsureListener()
        {
            lock (gate)
            {
                if (listener != null) return true;
                try
                {
                    var l = new TcpListener(IPAddress.Loopback, 0);
                    l.Start(64);
                    port = ((IPEndPoint)l.LocalEndpoint).Port;
                    listener = l;
                    new Thread(Accept) { IsBackground = true, Name = "camera-login" }.Start();
                    return true;
                }
                catch (Exception e) { Log("camera login relay: can't listen on loopback: " + e.Message); return false; }
            }
        }

        static void Accept()
        {
            while (true)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); }
                catch (ObjectDisposedException) { return; }
                catch (Exception) { Thread.Sleep(100); continue; }
                new Thread(() => Serve(c)) { IsBackground = true, Name = "camera-login-conn" }.Start();
            }
        }

        static Lease Take(string token)
        {
            lock (gate)
            {
                Lease l;
                if (token == null || !leases.TryGetValue(token, out l)) return null;
                leases.Remove(token);
                return l.Expires >= DateTime.UtcNow ? l : null;
            }
        }

        // "rtsp://127.0.0.1:1234/<token>/x" or "/<token>/x" -> token
        static string TokenOf(string uri)
        {
            if (uri == null) return null;
            int s = uri.IndexOf("://", StringComparison.Ordinal);
            string path = s >= 0 ? (uri.IndexOf('/', s + 3) >= 0 ? uri.Substring(uri.IndexOf('/', s + 3)) : "/") : uri;
            var m = Regex.Match(path, @"^/([0-9a-f]{32})(?=[/?]|$)");
            return m.Success ? m.Groups[1].Value : null;
        }

        static void Serve(TcpClient client)
        {
            TcpClient cam = null;
            try
            {
                client.NoDelay = true;
                var cs = client.GetStream();
                cs.ReadTimeout = 10000;
                var rd = new Reader(cs);
                if (rd.Next() != 2) return;
                var first = rd.Head.Split('\n')[0].Trim().Split(' ');
                if (first.Length < 3) return;
                bool rtsp = first[2].StartsWith("RTSP/", StringComparison.OrdinalIgnoreCase);
                string cseq = Header(rd.Head, "CSeq") ?? "1";
                var lease = Take(TokenOf(first[1]));
                if (lease == null)
                {
                    Reply(cs, rtsp, 403, "Forbidden (unknown or used camera link)", cseq);
                    return;
                }
                cs.ReadTimeout = Timeout.Infinite;
                if (!rtsp) { ServeHttp(cs, lease, first[0]); return; }

                string error;
                Stream camStream = ConnectCamera(lease, out cam, out error);
                if (camStream == null) { Reply(cs, true, 504, "Camera not reachable (" + error + ")", cseq); return; }
                new RtspSession(lease, cs, rd, camStream).Run();
            }
            catch (Exception) { }
            finally
            {
                try { client.Close(); } catch { }
                try { if (cam != null) cam.Close(); } catch { }
            }
        }

        static void Reply(Stream s, bool rtsp, int status, string reason, string cseq)
        {
            reason = Regex.Replace(reason, @"[\r\n]", " ");
            string r = rtsp ? "RTSP/1.0 " + status + " " + reason + "\r\nCSeq: " + cseq + "\r\n\r\n"
                            : "HTTP/1.1 " + status + " " + reason + "\r\nConnection: close\r\nContent-Length: 0\r\n\r\n";
            try { var b = Encoding.ASCII.GetBytes(r); s.Write(b, 0, b.Length); s.Flush(); } catch { }
        }

        static Stream ConnectCamera(Lease l, out TcpClient cam, out string error)
        {
            error = null;
            cam = new TcpClient();
            try
            {
                if (!cam.ConnectAsync(l.Host, l.Port).Wait(ConnectMs)) { error = "connection timed out"; return null; }
                cam.NoDelay = true;
                Stream s = cam.GetStream();
                if (l.Scheme == "rtsps")
                {
                    var ssl = new SslStream(s, false, (a, b, c, d) => true);
                    ssl.AuthenticateAsClient(l.Host);
                    s = ssl;
                }
                return s;
            }
            catch (Exception e)
            {
                var inner = e is AggregateException && e.InnerException != null ? e.InnerException : e;
                error = inner.Message;
                return null;
            }
        }

        static string Header(string head, string name)
        {
            var m = Regex.Match(head ?? "", @"(?im)^" + Regex.Escape(name) + @":[ \t]*(.*?)\r?$");
            return m.Success ? m.Groups[1].Value.Trim() : null;
        }

        // ---------------------------------------------------------------- HTTP (MJPEG streams, pictures)
        static void ServeHttp(Stream cs, Lease l, string method)
        {
            var h = new HttpClientHandler { Credentials = new NetworkCredential(l.User, l.Pass), PreAuthenticate = false, AllowAutoRedirect = true,
                                            ServerCertificateCustomValidationCallback = (a, b, c, d) => true };
            using (var http = new HttpClient(h) { Timeout = Timeout.InfiniteTimeSpan })
            using (var cts = new CancellationTokenSource(15000))
            {
                HttpResponseMessage resp;
                try
                {
                    var req = new HttpRequestMessage(string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase) ? HttpMethod.Head : HttpMethod.Get, l.Target);
                    resp = http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).GetAwaiter().GetResult();
                }
                catch (Exception e)
                {
                    var inner = e is AggregateException && e.InnerException != null ? e.InnerException : e;
                    Reply(cs, false, 504, "Camera not reachable (" + inner.Message + ")", null);
                    return;
                }
                using (resp)
                {
                    var head = new StringBuilder("HTTP/1.1 " + (int)resp.StatusCode + " " + (resp.ReasonPhrase ?? "") + "\r\n");
                    if (resp.Content.Headers.ContentType != null) head.Append("Content-Type: " + resp.Content.Headers.ContentType + "\r\n");
                    if (resp.Content.Headers.ContentLength.HasValue) head.Append("Content-Length: " + resp.Content.Headers.ContentLength.Value + "\r\n");
                    head.Append("Connection: close\r\n\r\n");
                    var hb = Encoding.ASCII.GetBytes(head.ToString());
                    cs.Write(hb, 0, hb.Length);
                    using (var body = resp.Content.ReadAsStream())
                    {
                        var buf = new byte[32768]; int n;
                        while ((n = body.Read(buf, 0, buf.Length)) > 0) { cs.Write(buf, 0, n); cs.Flush(); }
                    }
                }
            }
        }

        // ---------------------------------------------------------------- RTSP (interleaved over TCP)
        class RtspSession
        {
            readonly Lease l;
            readonly Stream cli, cam;
            readonly Reader cliRd, camRd;
            readonly string camBase;
            readonly object camWrite = new object();
            readonly Dictionary<string, KeyValuePair<string, byte[]>> sent = new Dictionary<string, KeyValuePair<string, byte[]>>();
            readonly HashSet<string> retried = new HashSet<string>();
            string challenge;   // the camera's WWW-Authenticate we answer
            int nc;
            volatile bool closed;

            public RtspSession(Lease l, Stream cli, Reader cliRd, Stream cam)
            {
                this.l = l; this.cli = cli; this.cliRd = cliRd; this.cam = cam;
                camRd = new Reader(cam);
                camBase = l.Scheme + "://" + l.HostPort;
            }

            string Prefix(string uri)
            {
                // the loopback address as ffmpeg writes it: rtsp://127.0.0.1:<port>/<token>
                int i = uri.IndexOf("/", uri.IndexOf("://", StringComparison.Ordinal) + 3, StringComparison.Ordinal);
                return i < 0 ? uri : uri.Substring(0, i) + "/" + TokenOf(uri);
            }

            public void Run()
            {
                string pfx = Prefix(cliRd.Head.Split('\n')[0].Trim().Split(' ')[1]);
                var down = new Thread(Downstream) { IsBackground = true, Name = "camera-login-down" };
                down.Start();
                try
                {
                    Forward(cliRd.Head, cliRd.Body, pfx);
                    while (!closed)
                    {
                        int k = cliRd.Next();
                        if (k == 0) break;
                        if (k == 1) lock (camWrite) cam.Write(cliRd.Buf, cliRd.Off, cliRd.Len);   // RTCP receiver reports
                        else Forward(cliRd.Head, cliRd.Body, pfx);
                    }
                }
                catch (Exception) { }
                Close();
                down.Join(2000);
            }

            void Close()
            {
                closed = true;
                try { cli.Dispose(); } catch { }
                try { cam.Dispose(); } catch { }
            }

            // ffmpeg -> camera: the camera's address instead of ours, our login instead of none
            void Forward(string head, byte[] body, string pfx)
            {
                var lines = new List<string>(head.Replace("\r\n", "\n").Split('\n'));
                var first = lines[0].Split(' ');
                if (first.Length >= 3 && first[1].StartsWith(pfx, StringComparison.Ordinal)) first[1] = camBase + first[1].Substring(pfx.Length);
                lines[0] = string.Join(" ", first);
                lines.RemoveAll(x => x.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase));
                string req = string.Join("\r\n", lines);
                string cseq = Header(req, "CSeq") ?? "";
                lock (sent) sent[cseq] = new KeyValuePair<string, byte[]>(req, body);
                Send(WithAuth(req), body);
            }

            void Send(string head, byte[] body)
            {
                var h = Encoding.UTF8.GetBytes(head + "\r\n\r\n");
                lock (camWrite)
                {
                    if (body != null && body.Length > 0)
                    {
                        var all = new byte[h.Length + body.Length];
                        Buffer.BlockCopy(h, 0, all, 0, h.Length); Buffer.BlockCopy(body, 0, all, h.Length, body.Length);
                        cam.Write(all, 0, all.Length);
                    }
                    else cam.Write(h, 0, h.Length);
                    cam.Flush();
                }
            }

            string WithAuth(string req)
            {
                string ch = challenge;
                if (ch == null) return req;
                var first = req.Substring(0, req.IndexOf("\r\n", StringComparison.Ordinal) < 0 ? req.Length : req.IndexOf("\r\n", StringComparison.Ordinal)).Split(' ');
                string method = first[0], uri = first.Length > 1 ? first[1] : "*";
                string auth;
                if (ch.StartsWith("Basic", StringComparison.OrdinalIgnoreCase)) auth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(l.User + ":" + l.Pass));
                else
                {
                    string realm = Param(ch, "realm"), nonce = Param(ch, "nonce"), opaque = Param(ch, "opaque"), algo = Param(ch, "algorithm"), qop = Param(ch, "qop");
                    bool sess = algo.Equals("MD5-sess", StringComparison.OrdinalIgnoreCase);
                    bool useQop = qop.Split(',').Length > 0 && Array.Exists(qop.Split(','), q => q.Trim().Equals("auth", StringComparison.OrdinalIgnoreCase));
                    string cnonce = Token().Substring(0, 16), ncs = (Interlocked.Increment(ref nc)).ToString("x8", CultureInfo.InvariantCulture);
                    string ha1 = Md5(l.User + ":" + realm + ":" + l.Pass);
                    if (sess) ha1 = Md5(ha1 + ":" + nonce + ":" + cnonce);
                    string ha2 = Md5(method + ":" + uri);
                    string resp = useQop ? Md5(ha1 + ":" + nonce + ":" + ncs + ":" + cnonce + ":auth:" + ha2) : Md5(ha1 + ":" + nonce + ":" + ha2);
                    auth = "Digest username=\"" + l.User + "\", realm=\"" + realm + "\", nonce=\"" + nonce + "\", uri=\"" + uri + "\", response=\"" + resp + "\"" +
                           (algo.Length > 0 ? ", algorithm=" + algo : "") + (opaque.Length > 0 ? ", opaque=\"" + opaque + "\"" : "") +
                           (useQop ? ", qop=auth, nc=" + ncs + ", cnonce=\"" + cnonce + "\"" : "");
                }
                return req + "\r\nAuthorization: " + auth;
            }

            static string Param(string h, string k)
            {
                var m = Regex.Match(h, @"(?i)\b" + k + @"=(?:""([^""]*)""|([^,\s]+))");
                return m.Success ? (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) : "";
            }

            static string Md5(string s) { return Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant(); }

            // camera -> ffmpeg: login challenges are answered here (once per request); everything else passes through
            void Downstream()
            {
                try
                {
                    while (!closed)
                    {
                        int k = camRd.Next();
                        if (k == 0) break;
                        if (k == 1) { cli.Write(camRd.Buf, camRd.Off, camRd.Len); continue; }
                        string head = camRd.Head;
                        byte[] body = camRd.Body;
                        if (head.StartsWith("RTSP/", StringComparison.OrdinalIgnoreCase))
                        {
                            string cseq = Header(head, "CSeq") ?? "";
                            int status = 0;
                            int.TryParse(Regex.Match(head, @"^RTSP/\d\.\d\s+(\d+)").Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out status);
                            KeyValuePair<string, byte[]> req;
                            bool known; lock (sent) known = sent.TryGetValue(cseq, out req);
                            if (status == 401 && known && !retried.Contains(cseq))
                            {
                                var chs = new List<string>();
                                foreach (Match m in Regex.Matches(head, @"(?im)^WWW-Authenticate:[ \t]*(.+?)\r?$")) chs.Add(m.Groups[1].Value.Trim());
                                string pick = chs.Find(x => x.StartsWith("Digest", StringComparison.OrdinalIgnoreCase)) ?? chs.Find(x => x.StartsWith("Basic", StringComparison.OrdinalIgnoreCase));
                                if (pick != null)
                                {
                                    retried.Add(cseq);
                                    challenge = pick;
                                    Send(WithAuth(req.Key), req.Value);
                                    continue;
                                }
                            }
                            lock (sent) sent.Remove(cseq);
                        }
                        var hb = Encoding.UTF8.GetBytes(head + "\r\n\r\n");
                        if (body.Length > 0)
                        {
                            var all = new byte[hb.Length + body.Length];
                            Buffer.BlockCopy(hb, 0, all, 0, hb.Length); Buffer.BlockCopy(body, 0, all, hb.Length, body.Length);
                            cli.Write(all, 0, all.Length);
                        }
                        else cli.Write(hb, 0, hb.Length);
                    }
                }
                catch (Exception) { }
                Close();
            }
        }

        // Reads RTSP over TCP: interleaved binary frames ('$', channel, 16-bit length, data) and text messages
        // (head up to the blank line, then Content-Length bytes). The same framing serves the first HTTP request.
        class Reader
        {
            const int MaxHead = 65536;
            readonly Stream s;
            byte[] buf = new byte[65536];
            int start, end;
            public string Head;
            public byte[] Body;
            public byte[] Buf { get { return buf; } }
            public int Off, Len;

            public Reader(Stream s) { this.s = s; }

            bool Fill(int need)
            {
                while (end - start < need)
                {
                    if (start + need > buf.Length)
                    {
                        if (need > buf.Length) Array.Resize(ref buf, Math.Max(need, buf.Length * 2));
                        Buffer.BlockCopy(buf, start, buf, 0, end - start);
                        end -= start; start = 0;
                    }
                    int n = s.Read(buf, end, buf.Length - end);
                    if (n <= 0) return false;
                    end += n;
                }
                return true;
            }

            // 0: the connection ended; 1: an interleaved frame in Buf[Off..Off+Len) (valid until the next call); 2: a message in Head/Body
            public int Next()
            {
                if (!Fill(1)) return 0;
                if (buf[start] == (byte)'$')
                {
                    if (!Fill(4)) return 0;
                    int len = (buf[start + 2] << 8) | buf[start + 3];
                    if (!Fill(4 + len)) return 0;
                    Off = start; Len = 4 + len; start += Len;
                    return 1;
                }
                int headLen, termLen;
                while (!FindEnd(out headLen, out termLen))
                {
                    if (end - start >= MaxHead) return 0;
                    if (!Fill(end - start + 1)) return 0;
                }
                Head = Encoding.UTF8.GetString(buf, start, headLen);
                int clen = 0;
                var m = Regex.Match(Head, @"(?im)^Content-Length:[ \t]*(\d+)");
                if (m.Success) int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out clen);
                if (clen > 16 * 1024 * 1024) return 0;
                if (!Fill(headLen + termLen + clen)) return 0;
                Body = new byte[clen];
                Buffer.BlockCopy(buf, start + headLen + termLen, Body, 0, clen);
                start += headLen + termLen + clen;
                return 2;
            }

            bool FindEnd(out int headLen, out int termLen)
            {
                for (int i = start; i < end; i++)
                {
                    if (buf[i] != 10) continue;
                    if (i + 2 < end && buf[i + 1] == 13 && buf[i + 2] == 10 && i > start && buf[i - 1] == 13) { headLen = i - 1 - start; termLen = 4; return true; }
                    if (i + 1 < end && buf[i + 1] == 10) { headLen = i - start; termLen = 2; return true; }
                }
                headLen = termLen = 0;
                return false;
            }
        }
    }
}
