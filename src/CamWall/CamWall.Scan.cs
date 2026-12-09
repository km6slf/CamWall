// CamWall - finding cameras: inspect one address, scan an address range for camera ports, ONVIF WS-Discovery.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace CamWall
{
    public class Job
    {
        public string Id, Kind, Error, ResolvedIp, SuggestedSpeed;
        public volatile bool Done, Cancel;
        public int Progress, Total;
        public object Result;
        public Camera Cam;   // inspect: the camera, ready to add
        public readonly DateTime Created = DateTime.UtcNow;
        public readonly List<string> Lines = new List<string>();
        public void Log(string s) { lock (Lines) if (Lines.Count < 1000) Lines.Add(s); }
    }

    public static partial class Server
    {
        // Ports cameras commonly listen on: web, RTSP, ONVIF, and vendor SDK ports.
        static readonly int[] ScanPorts = { 80, 443, 554, 8000, 8080, 8899, 2000, 37777, 34567, 9000, 81, 88, 8443, 8554, 5000, 1935 };
        const int MaxScanAddresses = 1024;
        static readonly Dictionary<string, Job> Jobs = new Dictionary<string, Job>();
        const string CameraWords = @"(?i)camera|ipcam|\bipc\b|\bnvr\b|\bdvr\b|hikvision|dahua|amcrest|reolink|axis|foscam|hipcam|uniview|vivotek|hanwha|wisenet|lorex|swann|annke|tapo|webcam|netsurveillance|\bnvt\b|onvif|surveillance|uc-httpd|boa/|dnvrs|app-webs|ipcamera|ptz";

        // ------------------------------------------------------------ jobs (long-running work polled by the Settings page)
        static Job NewJob(string kind)
        {
            lock (Jobs)
            {
                var old = new List<string>();
                foreach (var kv in Jobs) if (kv.Value.Done && (DateTime.UtcNow - kv.Value.Created).TotalHours > 1) old.Add(kv.Key);
                foreach (var k in old) Jobs.Remove(k);
                var j = new Job { Id = NewToken(9), Kind = kind };
                Jobs[j.Id] = j;
                return j;
            }
        }

        static Job GetJob(string id) { Job j; lock (Jobs) Jobs.TryGetValue(id ?? "", out j); return j; }

        static void JobStatus(WebContext ctx, string id)
        {
            var j = GetJob(id);
            if (j == null) { SendJson(ctx, 404, Err("That search has expired; start it again.")); return; }
            List<string> lines; lock (j.Lines) lines = new List<string>(j.Lines);
            SendJson(ctx, 200, new Dictionary<string, object> {
                { "ok", true }, { "kind", j.Kind }, { "done", j.Done }, { "progress", j.Progress }, { "total", j.Total },
                { "log", lines }, { "result", j.Done ? j.Result : null }, { "error", j.Done ? j.Error : null } });
        }

        static string CancelJob(Dictionary<string, object> b)
        {
            var j = GetJob(S(b, "job", ""));
            if (j != null) j.Cancel = true;
            return null;
        }

        // ------------------------------------------------------------ inspect one address
        static string StartInspect(Dictionary<string, object> b, out object data)
        {
            data = null;
            string host = S(b, "host", "").Trim();
            host = Regex.Replace(host, @"^[a-z]+://", "", RegexOptions.IgnoreCase);
            int slash = host.IndexOf('/');
            if (slash >= 0) host = host.Substring(0, slash);
            int port = I(b, "port", 0);
            var m = Regex.Match(host, @"^(.+):(\d{1,5})$");
            if (m.Success) { host = m.Groups[1].Value; port = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture); }
            if (!Regex.IsMatch(host, @"^[A-Za-z0-9][A-Za-z0-9._-]{0,252}$")) return "Enter an IP address or host name, like 192.168.1.64 or TCR-Cam-1.";
            if (port < 0 || port > 65535) return "Port must be between 1 and 65535.";
            string user = S(b, "user", "").Trim(), pass = S(b, "password", "");
            bool typed = user.Length > 0;
            var creds = typed ? new List<Cred> { new Cred(user, pass) } : CredList();
            var existing = FindRaw(S(b, "cameraId", ""));
            if (existing != null && !typed) lock (existing.Lock) creds.Insert(0, new Cred(existing.User, existing.Pass));   // re-check: its own login first
            var j = NewJob("inspect");
            StartThread(delegate { RunInspect(j, host, port, creds, typed); }, "inspect");
            data = new Dictionary<string, object> { { "job", j.Id } };
            Log("inspecting " + host + (port > 0 ? ":" + port : "") + " from Settings");
            return null;
        }

        static void RunInspect(Job j, string host, int port, List<Cred> creds, bool typed)
        {
            var result = new Dictionary<string, object> { { "host", host } };
            j.Result = result;
            try
            {
                j.Log("Looking up " + host + "...");
                var ip = Resolve(host);
                if (ip == null) { j.Error = "Couldn't find '" + host + "'. Check the spelling, or use its IP address."; return; }
                j.ResolvedIp = ip.ToString();
                result["ip"] = ip.ToString();
                if (ip.ToString() != host) j.Log(host + " is " + ip);

                var ports = new List<int>();
                if (port > 0) ports.Add(port);
                foreach (int p in ScanPorts) if (!ports.Contains(p)) ports.Add(p);
                foreach (int p in RtspPorts) if (!ports.Contains(p)) ports.Add(p);   // e.g. 7447 (UniFi Protect RTSP)
                j.Log("Checking camera ports...");
                var open = OpenPorts(ip, ports, 2500);
                result["openPorts"] = open;
                if (open.Count == 0)
                {
                    j.Error = "Nothing answered on the usual camera ports (" + string.Join(", ", ports) + "). Is it powered on and reachable from this computer?";
                    return;
                }
                j.Log("Open ports: " + DescribePorts(open));
                if (port > 0 && open.Contains(port)) { open.Remove(port); open.Insert(0, port); }

                if (creds.Count == 0) j.Log("No camera logins saved yet; trying without a login.");
                else if (!typed) j.Log("Trying " + creds.Count + " saved camera login(s) in order.");
                var c = new Camera { Name = host, Ip = host, Origin = "manual" };
                var info = new Dictionary<string, object>();
                bool authFailed, unreachable;
                bool ok = ProbeHost(c, creds, open, info, j.Log, out authFailed, out unreachable);
                // No ONVIF: after the snapshot guesses, try the make/model templates' RTSP paths (CamWall.Rtsp.cs).
                bool rtspOnly = false;
                if (!unreachable && !authFailed && c.DeviceUrl == null && c.ProbeError == null)
                {
                    bool haveRtsp = false;
                    foreach (var s in c.Streams) if (s.Rtsp != null) haveRtsp = true;
                    info["httpIdentity"] = HttpIdentity(ip.ToString(), open);
                    bool rtspAuthFailed = false;
                    if (!haveRtsp && ProbeRtspTemplates(c, ip.ToString(), open, creds, info, j.Log, out rtspAuthFailed))
                    {
                        if (!ok)
                        {
                            if (FfmpegPath == null)
                            {
                                j.Error = "This camera has RTSP video but no snapshot address, and CamWall needs ffmpeg to make pictures from RTSP. Install ffmpeg (see the README) and inspect it again.";
                                return;
                            }
                            ok = rtspOnly = true;
                            c.Source = "rtsp";
                        }
                        AssignRoles(c.Streams);
                        ChooseDefaultStreams(c);
                        var sl = new List<object>();
                        foreach (var s in c.Streams) sl.Add(s.ToDict());
                        info["streams"] = sl;
                    }
                    else if (!ok && rtspAuthFailed) authFailed = true;
                    info.Remove("httpIdentity");
                }
                foreach (var kv in info) result[kv.Key] = kv.Value;
                var known = CameraAt(host) ?? CameraAt(ip.ToString());
                // NVR or hub: each channel is its own camera (CamWall.Channels.cs)
                var channels = ok ? ChannelList(c, host, ip.ToString()) : null;
                if (channels != null)
                {
                    result["channels"] = channels;
                    result["streams"] = ChannelStreams(c);   // roles within each channel
                    known = WholeDeviceAt(host) ?? WholeDeviceAt(ip.ToString());
                }
                result["knownAs"] = known == null ? null : known.Name;
                if (!ok)
                {
                    j.Error = c.ProbeError != null ? c.ProbeError
                        : authFailed
                        ? (typed ? "The camera rejected that user name and password." : "The camera rejected every saved camera login. Type its login above, or add it under Camera logins.")
                        : unreachable ? "The device stopped answering during the check."
                        : "Couldn't get a picture or video from this device. It may not be a camera, or it may need its addresses entered by hand (use \"Add by URL\", which has make and model templates).";
                    return;
                }
                result["ok"] = true;
                result["source"] = c.Source;
                result["user"] = c.User;
                result["ptzAvailable"] = c.PtzAvailable;
                result["gridSnap"] = c.GridSnap;
                result["hiSnap"] = c.HiSnap;
                // Live MJPEG if the camera has it; gentle snapshots on the mesh (10.x with mesh discovery on); fast otherwise.
                bool hasLive = false;
                foreach (var s in c.Streams) if (s.Mjpeg != null) hasLive = true;
                bool mesh = MeshEnabled && ip.ToString().StartsWith("10.");
                string sp = hasLive ? "live" : mesh ? "mesh" : rtspOnly ? "live" : "fast";   // RTSP-only: video while watched, ffmpeg pictures otherwise
                c.Speed = sp;
                ChooseDefaultStreams(c);
                j.SuggestedSpeed = sp;
                result["suggestedSpeed"] = sp;
                result["wallStream"] = c.WallStream;
                result["focusStream"] = c.FocusStream;
                string model = info.ContainsKey("model") ? info["model"] as string : null;
                string onvifName = info.ContainsKey("onvifName") ? info["onvifName"] as string : null;
                IPAddress dummy;
                result["suggestedName"] = !IPAddress.TryParse(host, out dummy) ? host : (onvifName ?? (model != null ? model + " " + host : host));
                j.Cam = c;
                j.Log("Done: this camera can be added" + (known != null ? " (but it's already on the wall as '" + known.Name + "')" : "") + ".");
            }
            catch (Exception e) { j.Error = "Inspect failed: " + e.Message; }
            finally { j.Done = true; }
        }

        static IPAddress Resolve(string host)
        {
            IPAddress ip;
            if (IPAddress.TryParse(host, out ip)) return ip.AddressFamily == AddressFamily.InterNetwork ? ip : null;
            try
            {
                var ar = Dns.BeginGetHostAddresses(host, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(8000)) return null;
                foreach (var a in Dns.EndGetHostAddresses(ar)) if (a.AddressFamily == AddressFamily.InterNetwork) return a;
            }
            catch { }
            return null;
        }

        static string DescribePorts(List<int> ports)
        {
            var l = new List<string>();
            foreach (int p in ports) l.Add(p + PortName(p));
            return string.Join(", ", l);
        }

        static string PortName(int p)
        {
            switch (p)
            {
                case 80: case 81: case 88: case 8080: return " (web)";
                case 443: case 8443: return " (https)";
                case 554: case 8554: return " (RTSP video)";
                case 8000: return " (web/ONVIF/Hikvision)";
                case 8899: case 2000: return " (ONVIF)";
                case 37777: return " (Dahua/Amcrest)";
                case 34567: return " (XMEye DVR)";
                case 9000: return " (Reolink)";
                case 1935: return " (RTMP)";
                default: return "";
            }
        }

        static bool TryConnect(IPAddress ip, int port, int timeoutMs)
        {
            using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                try
                {
                    var ar = s.BeginConnect(ip, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return false;
                    s.EndConnect(ar);
                    return true;
                }
                catch { return false; }
            }
        }

        static List<int> OpenPorts(IPAddress ip, List<int> ports, int timeoutMs)
        {
            var open = new List<int>();
            var threads = new List<Thread>();
            foreach (int p in ports)
            {
                int port = p;
                threads.Add(StartThread(delegate { if (TryConnect(ip, port, timeoutMs)) lock (open) open.Add(port); }, "portcheck"));
            }
            foreach (var t in threads) t.Join();
            var sorted = new List<int>();
            foreach (int p in ports) if (open.Contains(p)) sorted.Add(p);
            return sorted;
        }

        // ------------------------------------------------------------ network scan
        static string StartScan(Dictionary<string, object> b, out object data)
        {
            data = null;
            lock (Jobs) foreach (var x in Jobs.Values) if (x.Kind == "scan" && !x.Done) return "A scan is already running. Stop it first.";
            List<IPAddress> targets;
            string err = ParseRange(S(b, "range", ""), out targets);
            if (err != null) return err;
            bool slow = B(b, "slow", false), wsd = B(b, "wsd", true);
            var j = NewJob("scan");
            j.Total = targets.Count * ScanPorts.Length;
            StartThread(delegate { RunScan(j, targets, slow ? 2500 : 800, wsd); }, "scan");
            data = new Dictionary<string, object> { { "job", j.Id }, { "addresses", targets.Count } };
            Log("network scan started from Settings: " + Clean(S(b, "range", "")) + " (" + targets.Count + " addresses)");
            return null;
        }

        static uint ToUint(IPAddress ip) { var b = ip.GetAddressBytes(); return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3]; }
        static IPAddress FromUint(uint v) { return new IPAddress(new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v }); }

        // Accepts "192.168.1.0/24", "192.168.1.10-60", "192.168.1.10-192.168.1.60", single addresses or host names, comma separated.
        static string ParseRange(string text, out List<IPAddress> targets)
        {
            targets = new List<IPAddress>();
            var seen = new HashSet<uint>();
            if (text.Trim().Length == 0) return "Enter an address range to scan, like 192.168.1.0/24.";
            foreach (var raw in text.Split(new[] { ',', ';', ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string part = raw.Trim();
                uint first, last;
                Match m;
                IPAddress a, z;
                if ((m = Regex.Match(part, @"^(\d+\.\d+\.\d+\.\d+)/(\d+)$")).Success)
                {
                    if (!IPAddress.TryParse(m.Groups[1].Value, out a)) return "'" + part + "' isn't a valid address.";
                    int prefix = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                    if (prefix < 22 || prefix > 32) return "'" + part + "' is too big to scan. Use /22 (1,024 addresses) or smaller, like /24.";
                    uint mask = prefix == 32 ? 0xFFFFFFFF : ~((1u << (32 - prefix)) - 1);
                    first = ToUint(a) & mask; last = first | ~mask;
                    if (prefix <= 30) { first++; last--; }   // skip network and broadcast addresses
                }
                else if ((m = Regex.Match(part, @"^(\d+\.\d+\.\d+\.\d+)-(\d+(?:\.\d+\.\d+\.\d+)?)$")).Success)
                {
                    if (!IPAddress.TryParse(m.Groups[1].Value, out a)) return "'" + part + "' isn't a valid range.";
                    string end = m.Groups[2].Value;
                    if (!end.Contains(".")) end = Regex.Replace(m.Groups[1].Value, @"\d+$", end);
                    if (!IPAddress.TryParse(end, out z)) return "'" + part + "' isn't a valid range.";
                    first = ToUint(a); last = ToUint(z);
                    if (last < first) return "'" + part + "' ends before it starts.";
                }
                else
                {
                    var ip = Resolve(part);
                    if (ip == null) return "Couldn't understand or find '" + part + "'. Use a range like 192.168.1.0/24 or 192.168.1.10-60.";
                    first = last = ToUint(ip);
                }
                if (last - first >= MaxScanAddresses) return "That's more than " + MaxScanAddresses + " addresses. Scan a smaller range.";
                for (uint v = first; v <= last && v >= first; v++)
                {
                    if (seen.Add(v)) targets.Add(FromUint(v));
                    if (targets.Count > MaxScanAddresses) return "That's more than " + MaxScanAddresses + " addresses. Scan a smaller range.";
                    if (v == uint.MaxValue) break;
                }
            }
            return null;
        }

        static void RunScan(Job j, List<IPAddress> targets, int timeoutMs, bool wsd)
        {
            try
            {
                j.Log("Checking " + targets.Count + " address(es) for camera ports: " + string.Join(", ", ScanPorts));
                var wsdFound = new Dictionary<string, Dictionary<string, object>>();
                Thread wsdThread = null;
                if (wsd) wsdThread = StartThread(delegate { WsDiscover(wsdFound, j); }, "ws-discovery");

                var open = new Dictionary<string, List<int>>();
                int total = targets.Count * ScanPorts.Length, next = -1;
                var workers = new List<Thread>();
                for (int w = 0; w < Math.Min(128, total); w++)
                    workers.Add(StartThread(delegate
                    {
                        while (!j.Cancel)
                        {
                            int k = Interlocked.Increment(ref next);
                            if (k >= total) break;
                            var ip = targets[k / ScanPorts.Length];
                            int port = ScanPorts[k % ScanPorts.Length];
                            if (TryConnect(ip, port, timeoutMs))
                                lock (open)
                                {
                                    List<int> l;
                                    if (!open.TryGetValue(ip.ToString(), out l)) open[ip.ToString()] = l = new List<int>();
                                    l.Add(port);
                                }
                            Interlocked.Increment(ref j.Progress);
                        }
                    }, "scan-worker"));
                foreach (var t in workers) t.Join();
                if (wsdThread != null) wsdThread.Join();
                j.Log("Port check " + (j.Cancel ? "stopped" : "done") + ": " + open.Count + " device(s) with open camera ports" +
                      (wsd ? "; " + wsdFound.Count + " answered the ONVIF discovery broadcast" : "") + ".");

                var ips = new List<string>(open.Keys);
                foreach (var k in wsdFound.Keys) if (!open.ContainsKey(k)) { ips.Add(k); open[k] = new List<int>(); }
                var results = new List<Dictionary<string, object>>();
                if (!j.Cancel && ips.Count > 0)
                {
                    j.Log("Identifying " + ips.Count + " device(s)...");
                    j.Total += ips.Count;
                    int idx = -1;
                    var fw = new List<Thread>();
                    for (int w = 0; w < Math.Min(16, ips.Count); w++)
                        fw.Add(StartThread(delegate
                        {
                            while (!j.Cancel)
                            {
                                int k = Interlocked.Increment(ref idx);
                                if (k >= ips.Count) break;
                                Dictionary<string, object> wi;
                                lock (wsdFound) wsdFound.TryGetValue(ips[k], out wi);
                                var h = Fingerprint(ips[k], open[ips[k]], wi);
                                lock (results) results.Add(h);
                                Interlocked.Increment(ref j.Progress);
                            }
                        }, "fingerprint"));
                    foreach (var t in fw) t.Join();
                }
                results.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> c)
                {
                    int r = ((bool)c["likely"]).CompareTo((bool)a["likely"]);
                    if (r != 0) return r;
                    IPAddress x, y;
                    IPAddress.TryParse((string)a["ip"], out x); IPAddress.TryParse((string)c["ip"], out y);
                    return x == null || y == null ? 0 : ToUint(x).CompareTo(ToUint(y));
                });
                int likely = 0;
                foreach (var h in results) if ((bool)h["likely"]) likely++;
                j.Log(j.Cancel ? "Scan stopped." : "Scan finished: " + likely + " likely camera(s), " + (results.Count - likely) + " other device(s).");
                j.Result = new Dictionary<string, object> { { "hosts", results }, { "scanned", targets.Count }, { "cancelled", j.Cancel } };
                Log("network scan finished: " + likely + " likely camera(s) among " + results.Count + " device(s)");
            }
            catch (Exception e) { j.Error = "Scan failed: " + e.Message; Log("network scan failed: " + e); }
            finally { j.Progress = j.Total; j.Done = true; }
        }

        static Dictionary<string, object> Fingerprint(string ip, List<int> ports, Dictionary<string, object> wsd)
        {
            ports.Sort();
            var h = new Dictionary<string, object> { { "ip", ip }, { "ports", ports } };
            var hints = new List<string>();
            string name = ReverseDns(ip, 1500), model = null, server = null, title = null, realm = null, rtsp = null;
            int onvifPort = 0;
            if (wsd != null)
            {
                if (name == null) name = wsd["name"] as string;
                model = wsd["hardware"] as string;
                onvifPort = (int)wsd["port"];
                hints.Add("answered ONVIF discovery");
            }
            if (onvifPort == 0)
                foreach (int p in OnvifPorts)
                {
                    if (!ports.Contains(p)) continue;
                    var r = Soap(HostPort(ip, p, false) + "/onvif/device_service", "<GetSystemDateAndTime xmlns=\"http://www.onvif.org/ver10/device/wsdl\"/>", null, null, 3000);
                    if (r.Text.Contains("Envelope")) { onvifPort = p; break; }
                }
            foreach (int p in new[] { 80, 8080, 81, 88, 8000, 443, 8443 })
            {
                if (!ports.Contains(p)) continue;
                var r = Http("GET", HostPort(ip, p, p == 443 || p == 8443) + "/", null, 3000, null, null);
                if (r.Status == 0) continue;
                server = r.Server; realm = r.Realm;
                string t = Rx(r.Body == null || r.Body.Length > 200000 ? "" : r.Text, @"<title[^>]*>([^<]*)</title>");
                title = string.IsNullOrEmpty(t) ? null : WebUtility.HtmlDecode(t).Trim();
                break;
            }
            foreach (int p in new[] { 554, 8554 })
                if (ports.Contains(p)) { rtsp = RtspServer(ip, p, 2500); if (rtsp != null) break; }

            if (onvifPort > 0 && wsd == null) hints.Add("ONVIF on port " + onvifPort);
            if (rtsp != null) hints.Add("RTSP video" + (rtsp.Length > 0 ? " (" + rtsp + ")" : ""));
            if (ports.Contains(37777)) hints.Add("Dahua/Amcrest-style port 37777");
            if (ports.Contains(34567)) hints.Add("XMEye-style port 34567");
            if (ports.Contains(9000) && ports.Contains(554)) hints.Add("Reolink-style ports");
            string all = string.Join(" ", new[] { server ?? "", realm ?? "", title ?? "", model ?? "", rtsp ?? "", name ?? "" });
            bool words = Regex.IsMatch(all, CameraWords);
            bool likely = onvifPort > 0 || wsd != null || rtsp != null || ports.Contains(37777) || ports.Contains(34567) || words;
            string brand = likely ? GuessBrand(all, ports) : null;   // from the make/model templates (CamWall.Rtsp.cs)

            var known = CameraAt(ip) ?? (name != null ? CameraAt(name) : null);
            h["name"] = name;
            h["device"] = model ?? realm ?? title ?? server;
            h["server"] = server;
            h["onvifPort"] = onvifPort;
            h["hints"] = hints;
            h["likely"] = likely;
            h["brand"] = brand;
            h["knownAs"] = known == null ? null : known.Name;
            return h;
        }

        static string ReverseDns(string ip, int timeoutMs)
        {
            try
            {
                var ar = Dns.BeginGetHostEntry(IPAddress.Parse(ip), null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return null;
                string n = Dns.EndGetHostEntry(ar).HostName;
                return string.IsNullOrEmpty(n) || n == ip ? null : n;
            }
            catch { return null; }
        }

        // What the device's web page says about itself (server header, login realm, page title), for the brand guess.
        static string HttpIdentity(string ip, List<int> ports)
        {
            foreach (int p in new[] { 80, 8080, 81, 88, 8000, 443, 8443 })
            {
                if (!ports.Contains(p)) continue;
                var r = Http("GET", HostPort(ip, p, p == 443 || p == 8443) + "/", null, 3000, null, null);
                if (r.Status == 0) continue;
                string t = Rx(r.Body == null || r.Body.Length > 200000 ? "" : r.Text, @"<title[^>]*>([^<]*)</title>");
                return string.Join(" ", new[] { r.Server ?? "", r.Realm ?? "", string.IsNullOrEmpty(t) ? "" : WebUtility.HtmlDecode(t).Trim() });
            }
            return "";
        }

        // Returns the RTSP server banner ("" if none), or null if the port doesn't speak RTSP.
        static string RtspServer(string ip, int port, int timeoutMs)
        {
            try
            {
                using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
                {
                    var ar = s.BeginConnect(IPAddress.Parse(ip), port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return null;
                    s.EndConnect(ar);
                    s.ReceiveTimeout = timeoutMs; s.SendTimeout = timeoutMs;
                    s.Send(Encoding.ASCII.GetBytes("OPTIONS rtsp://" + ip + ":" + port + "/ RTSP/1.0\r\nCSeq: 1\r\nUser-Agent: CamWall\r\n\r\n"));
                    var buf = new byte[2048];
                    int n = s.Receive(buf);
                    string text = Encoding.ASCII.GetString(buf, 0, n);
                    if (!text.StartsWith("RTSP/")) return null;
                    var m = Regex.Match(text, @"(?im)^Server:[ \t]*([^\r\n]+)");
                    return m.Success ? m.Groups[1].Value.Trim() : "";
                }
            }
            catch { return null; }
        }

        // ONVIF WS-Discovery: multicast a Probe on each local network and collect the cameras that answer.
        // Works on ordinary LANs; it doesn't cross routers (or the AREDN mesh), and Windows Firewall may drop replies.
        static void WsDiscover(Dictionary<string, Dictionary<string, object>> found, Job j)
        {
            string probe = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><e:Envelope xmlns:e=\"http://www.w3.org/2003/05/soap-envelope\" " +
                "xmlns:w=\"http://schemas.xmlsoap.org/ws/2004/08/addressing\" xmlns:d=\"http://schemas.xmlsoap.org/ws/2005/04/discovery\" " +
                "xmlns:dn=\"http://www.onvif.org/ver10/network/wsdl\"><e:Header><w:MessageID>uuid:" + Guid.NewGuid() + "</w:MessageID>" +
                "<w:To e:mustUnderstand=\"true\">urn:schemas-xmlsoap-org:ws:2005:04:discovery</w:To>" +
                "<w:Action e:mustUnderstand=\"true\">http://schemas.xmlsoap.org/ws/2005/04/discovery/Probe</w:Action></e:Header>" +
                "<e:Body><d:Probe><d:Types>dn:NetworkVideoTransmitter</d:Types></d:Probe></e:Body></e:Envelope>";
            byte[] msg = Encoding.UTF8.GetBytes(probe);
            var group = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 3702);
            var clients = new List<UdpClient>();
            foreach (var addr in LocalAddresses())
            {
                try
                {
                    var u = new UdpClient(new IPEndPoint(addr, 0));
                    u.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, addr.GetAddressBytes());
                    u.Send(msg, msg.Length, group);
                    u.Send(msg, msg.Length, group);   // UDP can drop; send twice
                    clients.Add(u);
                }
                catch { }
            }
            DateTime end = DateTime.UtcNow.AddSeconds(4);
            while (DateTime.UtcNow < end && !j.Cancel)
            {
                foreach (var u in clients)
                {
                    try
                    {
                        while (u.Available > 0)
                        {
                            IPEndPoint ep = null;
                            string text = Encoding.UTF8.GetString(u.Receive(ref ep));
                            string xaddrs = Rx(text, @"<(?:\w+:)?XAddrs>([^<]+)<") ?? "";
                            string scopes = WebUtility.HtmlDecode(Rx(text, @"<(?:\w+:)?Scopes[^>]*>([^<]+)<") ?? "");
                            string ip = ep.Address.ToString();
                            int port = 80;
                            foreach (var xa in xaddrs.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                            {
                                Uri x;
                                IPAddress xip;
                                if (Uri.TryCreate(xa, UriKind.Absolute, out x) && IPAddress.TryParse(x.Host, out xip) && xip.AddressFamily == AddressFamily.InterNetwork)
                                { ip = x.Host; port = x.Port; break; }
                            }
                            string nm = Rx(scopes, @"onvif://www\.onvif\.org/name/(\S+)"), hw = Rx(scopes, @"onvif://www\.onvif\.org/hardware/(\S+)");
                            lock (found)
                                found[ip] = new Dictionary<string, object> {
                                    { "name", nm == null ? null : Uri.UnescapeDataString(nm).Replace('_', ' ') },
                                    { "hardware", hw == null ? null : Uri.UnescapeDataString(hw).Replace('_', ' ') }, { "port", port } };
                        }
                    }
                    catch { }
                }
                Thread.Sleep(100);
            }
            foreach (var u in clients) try { u.Close(); } catch { }
        }

        static List<IPAddress> LocalAddresses()
        {
            var l = new List<IPAddress>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !l.Contains(ua.Address)) l.Add(ua.Address);
                }
            }
            catch { }
            return l;
        }

        // Suggestions for the scan box: this computer's networks (big networks narrowed to this computer's /24).
        static List<object> LocalSubnets()
        {
            var l = new List<object>();
            var seen = new HashSet<string>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                        if (ua.Address.ToString().StartsWith("169.254.")) continue;
                        int prefix = 0;
                        foreach (var b in ua.IPv4Mask.GetAddressBytes()) for (int i = 7; i >= 0; i--) if ((b >> i & 1) == 1) prefix++;
                        if (prefix < 24) prefix = 24;
                        if (prefix > 30) continue;
                        uint mask = ~((1u << (32 - prefix)) - 1);
                        string cidr = FromUint(ToUint(ua.Address) & mask) + "/" + prefix;
                        if (seen.Add(cidr))
                            l.Add(new Dictionary<string, object> { { "range", cidr }, { "adapter", ni.Name }, { "address", ua.Address.ToString() } });
                    }
                }
            }
            catch { }
            return l;
        }
    }
}
