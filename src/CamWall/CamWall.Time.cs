// CamWall - time (2.1).
//  * Host time: CamWall's clock is this computer's clock plus a correction. The correction comes from an internet
//    time check (SNTP to public servers) or from an operator who sets the time from their phone or PC. The host time
//    counts as "trusted" when the internet check worked, the operating system says it is synced, or an operator
//    confirmed it. Cameras are only set from a trusted clock.
//  * Camera clocks: read every 10 minutes and on reconnect (ONVIF GetSystemDateAndTime; Hikvision/Dahua HTTP APIs for
//    cameras without ONVIF; RTCP sender reports as a last resort). Every reading goes to data/clock-offsets.jsonl.
//    When a camera is more than 2 seconds off it is set (ONVIF SetSystemDateAndTime, UTC, manual mode), and pointed
//    at CamWall's time server when that is on.
//  * Time server: SNTP on UDP 123, serving CamWall's clock (stratum 16 = "don't use me" while the time is unverified).
//    On Windows, Windows Time holds port 123: the network helper turns on Windows Time's own server instead.
//  * Date overlay: per camera, hide the camera's date/time text (ONVIF OSD) when its clock can't be fixed.
//  * Clock keeper (2.2): while a CamWall NVR is paired and reachable, the NVR measures and sets camera clocks (its
//    clock stamps the recordings) and posts its readings to POST /api/svc/clock; CamWall stops its own camera clock
//    work and shows the NVR's readings. After 15 minutes without contact CamWall takes over until the NVR returns
//    (see NvrIsClockKeeper in CamWall.Addons.cs).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace CamWall
{
    // ClockReading (one camera clock reading) is in CamWall.Core/Onvif.cs.

    public static partial class Server
    {
        // ------------------------------------------------------------ settings (settings.json "time")
        static bool ClockAutoSync = true, TimeServerOn, InternetTimeCheck;   // off unless turned on: CamWall contacts nothing on the internet by default
        static List<string> TimeCheckServers = new List<string> { "pool.ntp.org", "time.cloudflare.com" };
        const long SyncThresholdMs = 2000;
        const int ClockCheckMinutes = 10;

        static void LoadTime(Dictionary<string, object> d)
        {
            object tv;
            var t = d != null && d.TryGetValue("time", out tv) ? tv as Dictionary<string, object> : null;
            var src = t ?? Cfg;
            ClockAutoSync = B(src, "clockAutoSync", true);
            TimeServerOn = B(src, "timeServer", false);
            InternetTimeCheck = B(src, "internetTimeCheck", false);
            TimeCheckServers = L(src, "timeCheckServers", TimeCheckServers.ToArray());
            HypervisorConfirmed = t == null ? "" : S(t, "hypervisorConfirmed", "");
            CfgTimeSeen.Clear();
            object seenV;
            var seen = t != null && t.TryGetValue("configSeen", out seenV) ? seenV as Dictionary<string, object> : null;
            ClockAutoSync = FromConfig("clockAutoSync", ClockAutoSync, t, seen);
            TimeServerOn = FromConfig("timeServer", TimeServerOn, t, seen);
            InternetTimeCheck = FromConfig("internetTimeCheck", InternetTimeCheck, t, seen);
            if (EnvClockOff) ClockAutoSync = false;
        }

        // CAMWALL_CLOCK_SYNC=false in the environment (Docker: docker-compose.hub.yml) keeps camera clocks unset, whatever
        // Settings and config.json say. CamWall NVR reads the same variable.
        static bool EnvClockOff
        {
            get
            {
                string v = Environment.GetEnvironmentVariable("CAMWALL_CLOCK_SYNC");
                return v != null && Regex.IsMatch(v.Trim(), "^(?i:0|false|off|no)$");
            }
        }

        // config.json values of the time switches as last applied ("configSeen" in settings.json), so an edit of
        // config.json is noticed at the next start. Before 2.2.1 settings.json always won after the first start and an
        // edited config.json was silently ignored.
        static readonly Dictionary<string, object> CfgTimeSeen = new Dictionary<string, object>();
        static bool TimeSettingsChanged;

        static bool FromConfig(string key, bool saved, Dictionary<string, object> t, Dictionary<string, object> seen)
        {
            if (Cfg == null || !Cfg.ContainsKey(key)) return saved;
            bool cfg = B(Cfg, key, saved);
            CfgTimeSeen[key] = cfg;
            if (t == null) return cfg;   // first start: settings.json is made from config.json
            if (seen != null && seen.ContainsKey(key))
            {
                if (B(seen, key, cfg) == cfg) return saved;   // config.json unchanged: the saved choice (Settings > Time) stands
                TimeSettingsChanged = true;
                Log("time: config.json now says " + key + " " + (cfg ? "true" : "false") + "; applied (it was " + (saved ? "on" : "off") + " in Settings > Time)");
                return cfg;
            }
            // first start of a version that tracks this: when they disagree, take the setting that does less
            TimeSettingsChanged = true;
            if (cfg == saved) return saved;
            Log("time: config.json says " + key + " " + (cfg ? "true" : "false") + " but Settings > Time says " + (saved ? "on" : "off") +
                "; using off. Change it in Settings > Time (or edit config.json: a change there is applied at the next start)");
            return false;
        }

        static Dictionary<string, object> TimeDict()
        {
            return new Dictionary<string, object> {
                { "clockAutoSync", ClockAutoSync }, { "timeServer", TimeServerOn }, { "internetTimeCheck", InternetTimeCheck },
                { "timeCheckServers", TimeCheckServers }, { "hypervisorConfirmed", HypervisorConfirmed }, { "configSeen", new Dictionary<string, object>(CfgTimeSeen) } };
        }

        // A virtual machine whose clock the hypervisor sets: the operating system often reports no time sync of its own.
        // An operator confirms the time once; after that, while the same hypervisor time sync is present, CamWall
        // trusts it. "<provider>|<who>|<utc>", or "".
        static string HypervisorConfirmed = "";

        // ------------------------------------------------------------ CamWall's clock
        static long HostCorrectionMs;                 // added to this computer's clock
        static string HostSource = "unverified";      // "internet", "system", "operator" or "unverified"
        static string HostDetail = "not checked yet";
        static DateTime HostVerifiedUtc = DateTime.MinValue;
        static readonly object TimeLock = new object();
        static readonly AutoResetEvent ClockWake = new AutoResetEvent(false);

        static DateTime NowUtc { get { return DateTime.UtcNow.AddMilliseconds(Interlocked.Read(ref HostCorrectionMs)); } }
        static bool HostTimeTrusted { get { return HostSource != "unverified"; } }

        static void SetHostTime(string source, long correctionMs, string detail)
        {
            lock (TimeLock)
            {
                bool changed = source != HostSource || Math.Abs(correctionMs - HostCorrectionMs) > 1000;
                Interlocked.Exchange(ref HostCorrectionMs, correctionMs);
                HostSource = source; HostDetail = detail;
                if (source != "unverified") HostVerifiedUtc = NowUtc;
                clockGateAt = DateTime.MinValue;   // re-check at once whether camera clocks may be set
                if (changed) Log("time: " + source + " - " + detail);
            }
            if (source != "unverified") ClockWake.Set();   // cameras waiting for a trusted clock can be set now
        }

        // Internet first (it also measures how far off this computer is), then the operating system's own sync status.
        // An operator's confirmation outranks the operating system but not the internet.
        static void CheckHostTime()
        {
            if (InternetTimeCheck)
            {
                foreach (var server in TimeCheckServers)
                {
                    long off; string err;
                    if (!SntpQuery(server, 2500, out off, out err)) continue;
                    long corr = Math.Abs(off) > 1000 ? off : 0;
                    SetHostTime("internet", corr, "checked against " + server + ": " + (corr == 0
                        ? "this computer's clock is right (within " + Math.Abs(off) + " ms)"
                        : "this computer's clock is " + Span(Math.Abs(off)) + (off > 0 ? " behind" : " ahead") + "; CamWall corrects for it"));
                    return;
                }
            }
            if (HostSource == "operator" || (HostSource == "internet" && (NowUtc - HostVerifiedUtc).TotalHours < 24)) return;
            string why;
            string os = OsTimeSync(out why);
            string hv = os == null ? HypervisorTimeSync() : null;
            string[] conf = (HypervisorConfirmed ?? "").Split('|');
            if (os != null) SetHostTime("system", 0, os);
            else if (hv != null && conf.Length >= 2 && conf[0] == hv)
                SetHostTime("system", 0, "set by the hypervisor (" + hv + "); confirmed once by " + conf[1] + (conf.Length >= 3 ? " on " + conf[2] : ""));
            else if (HostSource != "unverified" && HostSource != "system") return;
            else if (hv != null)
                SetHostTime("unverified", 0, "this computer is a virtual machine (clock: " + hv + ") and reports no time sync of its own, which CamWall can't check" +
                                             (why != null ? " (" + why + ")" : "") + ". Confirm the time once in Settings > Time; CamWall then trusts the hypervisor's clock" +
                                             (InternetTimeCheck ? "" : ", or turn on the internet time check"));
            else SetHostTime("unverified", 0, (why ?? "the operating system's clock isn't synced") + (InternetTimeCheck ? " and internet time didn't answer" : "") +
                                              ". Confirm the time in Settings > Time" + (OperatingSystem.IsWindows() ? ", or start Windows Time (w32time)" :
                                              OperatingSystem.IsLinux() ? ", or turn on time sync (timedatectl set-ntp true)" : "") +
                                              (InternetTimeCheck ? "" : ", or turn on the internet time check"));
        }

        // null unless the operating system says its clock is synced; why: the reason it isn't, in plain words.
        static string OsTimeSync(out string why)
        {
            why = null;
            int exit;
            if (OperatingSystem.IsWindows())
            {
                string o = RunQuiet("w32tm", "/query /status", 10000, out exit);
                if (exit != 0)
                {
                    // 0x80070426: "The service has not been started"
                    string first = null;
                    foreach (var l in (o ?? "").Replace("\r", "").Split('\n')) if (l.Trim().Length > 0) { first = l.Trim(); break; }
                    why = o.Contains("0x80070426") || o.IndexOf("not been started", StringComparison.OrdinalIgnoreCase) >= 0
                        ? "the Windows Time service (w32time) isn't running" : "w32tm says: " + (first ?? "exit code " + exit);
                    return null;
                }
                string source = Rx(o, @"(?m)^Source:\s*(.+)$") ?? "";
                string last = Rx(o, @"(?m)^Last Successful Sync Time:\s*(.+)$") ?? "";
                DateTime t;
                if (source.Length == 0 || source.Contains("Local CMOS") || source.Contains("Free-running")) { why = "Windows Time isn't synced with a time server (source: " + (source.Trim().Length > 0 ? source.Trim() : "none") + ")"; return null; }
                if (source.Contains("VM IC Time Synchronization Provider")) { why = "Windows Time takes its time from the Hyper-V host"; return null; }
                if (!DateTime.TryParse(last, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out t)) { why = "Windows Time hasn't synced yet"; return null; }
                double h = (DateTime.Now - t).TotalHours;
                if (h >= -1 && h < 48) return "Windows Time synced with " + source.Trim().Split(',')[0] + " " + Ago(DateTime.Now - t);
                why = "Windows Time last synced " + Ago(DateTime.Now - t);
                return null;
            }
            if (OperatingSystem.IsLinux())
            {
                // the kernel's own sync state first (adjtimex): set by chrony, timesyncd or ntpd, and readable in a
                // container, where it is the host's
                long maxErr, estErr;
                bool? k = HostClock.KernelSynced(out maxErr, out estErr);
                if (k == true && maxErr >= 0 && maxErr <= HostClock.MaxErrorUs) return "the system clock is synced (kernel: max error " + (maxErr / 1000) + " ms)";
                string o = RunQuiet("timedatectl", "show -p NTPSynchronized -p NTP", 10000, out exit);
                if (exit == 0 && o.Contains("NTPSynchronized=yes")) return "the system clock is synced (timedatectl)";
                // chrony without the kernel's sync flag (in a container, for example)
                int ce;
                string c = RunQuiet("chronyc", "-n tracking", 5000, out ce);
                if (ce == 0 && Regex.IsMatch(c, @"(?m)^Leap status\s*:\s*Normal")) return "the system clock is synced (chrony)";
                if (k == true) { why = "the last time sync is too old (kernel max error " + (maxErr / 1000000.0).ToString("0.#", CultureInfo.InvariantCulture) + " s)"; return null; }
                if (k == false) { why = "the kernel reports the clock as not synced (no NTP sync" + (HostClock.InContainer() ? " on the host" : "") + ")"; return null; }
                why = exit != 0 ? "the system's time sync status can't be read (no timedatectl)" :
                      o.Contains("NTP=no") ? "no time sync service is on (timedatectl: NTP=no)" : "the time sync service hasn't synced yet";
                return null;
            }
            return null;   // macOS: the internet check covers it
        }

        // The hypervisor's time sync, when this is a virtual machine that has one; else null.
        static string HypervisorTimeSync()
        {
            try
            {
                int exit;
                if (OperatingSystem.IsWindows())
                {
                    foreach (var svc in new[] { new[] { "vmictimesync", "Hyper-V time sync" }, new[] { "QEMU-GA", "QEMU guest agent" }, new[] { "VMTools", "VMware Tools" } })
                    {
                        string o = RunQuiet("sc", "query " + svc[0], 5000, out exit);
                        if (exit == 0 && o.Contains("RUNNING")) return svc[1];
                    }
                    return null;
                }
                if (OperatingSystem.IsLinux())
                {
                    string cs = "";
                    try { cs = File.ReadAllText("/sys/devices/system/clocksource/clocksource0/current_clocksource").Trim(); } catch { }
                    if (File.Exists("/dev/ptp_kvm") || Directory.Exists("/sys/module/ptp_kvm")) return "KVM PTP clock";
                    if (cs == "kvm-clock") return "kvm-clock";
                    if (cs.StartsWith("hyperv")) return "Hyper-V clock";
                    if (cs == "xen") return "Xen clock";
                }
            }
            catch { }
            return null;
        }

        static string Ago(TimeSpan t)
        {
            if (t.TotalMinutes < 2) return "just now";
            if (t.TotalHours < 2) return (int)t.TotalMinutes + " minutes ago";
            if (t.TotalDays < 2) return (int)t.TotalHours + " hours ago";
            return (int)t.TotalDays + " days ago";
        }

        // "4 mo 3 d", "2 h 5 min", "12 s", "800 ms"
        static string Span(long ms)
        {
            ms = Math.Abs(ms);
            if (ms < 1000) return ms + " ms";
            double s = ms / 1000.0;
            if (s < 60) return s.ToString(s < 10 ? "0.#" : "0", CultureInfo.InvariantCulture) + " s";
            long m = (long)(s / 60);
            if (m < 60) return m + " min" + ((long)s % 60 > 0 ? " " + ((long)s % 60) + " s" : "");
            long h = m / 60;
            if (h < 48) return h + " h" + (m % 60 > 0 ? " " + (m % 60) + " min" : "");
            long d = h / 24;
            if (d < 60) return d + " d" + (h % 24 > 0 ? " " + (h % 24) + " h" : "");
            long mo = (long)(d / 30.44), y = mo / 12;
            if (y >= 1) return y + " y" + (mo % 12 > 0 ? " " + (mo % 12) + " mo" : "");
            return mo + " mo" + ((long)(d - mo * 30.44) > 0 ? " " + (long)(d - mo * 30.44) + " d" : "");
        }

        // ------------------------------------------------------------ SNTP (client and server)
        static readonly DateTime NtpEpoch = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        static void PutNtp(byte[] b, int at, DateTime t)
        {
            double s = (t - NtpEpoch).TotalSeconds;
            ulong sec = (ulong)Math.Floor(s), frac = (ulong)((s - Math.Floor(s)) * 4294967296.0);
            ulong v = (sec << 32) | (frac & 0xFFFFFFFF);
            for (int i = 7; i >= 0; i--) { b[at + i] = (byte)v; v >>= 8; }
        }

        static DateTime GetNtp(byte[] b, int at)
        {
            ulong v = 0;
            for (int i = 0; i < 8; i++) v = (v << 8) | b[at + i];
            return NtpEpoch.AddTicks((long)(v >> 32) * TimeSpan.TicksPerSecond + (long)((v & 0xFFFFFFFF) * (double)TimeSpan.TicksPerSecond / 4294967296.0));
        }

        // Offset of real time from this computer's clock (positive: this computer is behind).
        static bool SntpQuery(string server, int timeoutMs, out long offsetMs, out string error)
        {
            offsetMs = 0; error = null;
            try
            {
                IPAddress ip = null;
                if (!IPAddress.TryParse(server, out ip))
                {
                    var ips = Dns.GetHostAddresses(server);
                    foreach (var a in ips) if (a.AddressFamily == AddressFamily.InterNetwork) { ip = a; break; }
                    if (ip == null && ips.Length > 0) ip = ips[0];
                }
                if (ip == null) { error = "no address"; return false; }
                using (var u = new UdpClient(ip.AddressFamily))
                {
                    u.Client.ReceiveTimeout = timeoutMs;
                    u.Connect(ip, 123);
                    var req = new byte[48];
                    req[0] = 0x23;   // LI 0, version 4, mode 3 (client)
                    DateTime t0 = DateTime.UtcNow;
                    PutNtp(req, 40, t0);
                    u.Send(req, req.Length);
                    var from = new IPEndPoint(IPAddress.Any, 0);
                    byte[] r = u.Receive(ref from);
                    DateTime t3 = DateTime.UtcNow;
                    if (r.Length < 48 || (r[0] & 7) != 4 || r[1] == 0 || r[1] > 15 || (r[0] >> 6) == 3) { error = "unusable answer"; return false; }
                    for (int i = 0; i < 8; i++) if (r[24 + i] != req[40 + i]) { error = "answer doesn't match the question"; return false; }
                    DateTime t1 = GetNtp(r, 32), t2 = GetNtp(r, 40);
                    offsetMs = (long)Math.Round(((t1 - t0).TotalMilliseconds + (t2 - t3).TotalMilliseconds) / 2);
                    return true;
                }
            }
            catch (Exception e) { error = e.Message; return false; }
        }

        static Socket NtpSock;
        static string TimeServerStatus = "off";

        static void ApplyTimeServer()
        {
            if (!TimeServerOn) { StopTimeServer(); TimeServerStatus = "off"; return; }
            if (NtpSock != null) return;
            // Windows Time keeps UDP 123 for itself while it runs (even as a client); a second socket may bind but
            // never sees the requests. Its own server, turned on by the network helper, does the job instead.
            if (OperatingSystem.IsWindows())
            {
                int exit;
                if (RunQuiet("sc", "query W32Time", 10000, out exit).Contains("RUNNING"))
                {
                    TimeServerStatus = WindowsTimeServing() ? "windows" : "windows-off";
                    return;
                }
            }
            try
            {
                var s = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
                try { s.DualMode = true; s.Bind(new IPEndPoint(IPAddress.IPv6Any, 123)); }
                catch (SocketException) { s.Close(); s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); s.Bind(new IPEndPoint(IPAddress.Any, 123)); }
                NtpSock = s;
                TimeServerStatus = "running";
                Log("time server: answering on UDP 123");
                StartThread(delegate { NtpServerLoop(s); }, "ntp-server");
            }
            catch (SocketException e)
            {
                if (OperatingSystem.IsWindows() && WindowsTimeServing()) TimeServerStatus = "windows";
                else if (OperatingSystem.IsWindows()) TimeServerStatus = "windows-off";
                else TimeServerStatus = e.SocketErrorCode == SocketError.AccessDenied ? "denied" : "in-use";
                Log("time server: can't use UDP 123 (" + e.SocketErrorCode + ")" +
                    (TimeServerStatus == "windows" ? "; Windows Time serves time instead" : TimeServerStatus == "windows-off" ? "; Windows Time holds the port (apply the network settings to turn on its time server)" : ""));
            }
        }

        static void StopTimeServer()
        {
            var s = NtpSock; NtpSock = null;
            if (s != null) try { s.Close(); } catch { }
        }

        static bool WindowsTimeServing()
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                var v = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\W32Time\TimeProviders\NtpServer", "Enabled", 0);
                return v is int && (int)v == 1;
            }
            catch { return false; }
        }

        // Cameras, NVRs and anything else on the allowed networks may ask. While CamWall's time is unverified the answer
        // says "unsynchronized" (stratum 16, leap indicator 3), so well-behaved clients ignore it.
        static void NtpServerLoop(Socket s)
        {
            var buf = new byte[512];
            while (Running && NtpSock == s)
            {
                EndPoint from = new IPEndPoint(IPAddress.IPv6Any, 0);
                int n;
                try { n = s.ReceiveFrom(buf, ref from); }
                catch (SocketException e) { if (e.SocketErrorCode == SocketError.ConnectionReset) continue; break; }
                catch (ObjectDisposedException) { break; }
                DateTime rx = NowUtc;
                if (n < 48 || (buf[0] & 7) != 3) continue;
                var src = ((IPEndPoint)from).Address;
                if (!ClientAllowed(src)) continue;
                bool trusted = HostTimeTrusted;
                int stratum = !trusted ? 16 : HostSource == "internet" ? 3 : HostSource == "system" ? 4 : 8;
                var r = new byte[48];
                int vn = (buf[0] >> 3) & 7;
                r[0] = (byte)(((trusted ? 0 : 3) << 6) | ((vn == 0 ? 4 : vn) << 3) | 4);
                r[1] = (byte)stratum;
                r[2] = buf[2];
                r[3] = unchecked((byte)(-20));
                int disp = trusted ? 0x00000CCC : 0x00100000;   // root dispersion: 0.05 s, or 16 s when unverified
                r[8] = (byte)(disp >> 24); r[9] = (byte)(disp >> 16); r[10] = (byte)(disp >> 8); r[11] = (byte)disp;
                Encoding.ASCII.GetBytes("LOCL").CopyTo(r, 12);
                PutNtp(r, 16, HostVerifiedUtc == DateTime.MinValue ? rx : HostVerifiedUtc);
                Buffer.BlockCopy(buf, 40, r, 24, 8);
                PutNtp(r, 32, rx);
                PutNtp(r, 40, NowUtc);
                try { s.SendTo(r, from); } catch { }
            }
        }

        // The address this computer uses to reach a camera (what the camera should use as its time server).
        static IPAddress LocalAddressTo(string host)
        {
            try
            {
                IPAddress ip;
                if (!IPAddress.TryParse(host, out ip)) ip = Resolve(host);
                if (ip == null) return null;
                using (var s = new Socket(ip.AddressFamily, SocketType.Dgram, ProtocolType.Udp))
                {
                    s.Connect(ip, 123);
                    return ((IPEndPoint)s.LocalEndPoint).Address;
                }
            }
            catch { return null; }
        }

        // ------------------------------------------------------------ offset log
        static readonly object ClockLogLock = new object();
        static string ClockLogFile { get { return Path.Combine(DataDir, "clock-offsets.jsonl"); } }

        static void ClockLog(Camera c, string ev, long offsetMs, string method, string tz, Dictionary<string, object> extra)
        {
            var d = new Dictionary<string, object> {
                { "camera", c.Id }, { "at", NowUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture) },
                { "event", ev }, { "offsetMs", offsetMs }, { "method", method }, { "tz", tz }, { "hostTime", HostSource } };
            if (extra != null) foreach (var kv in extra) d[kv.Key] = kv.Value;
            lock (ClockLogLock)
            {
                try
                {
                    var f = ClockLogFile;
                    if (File.Exists(f) && new FileInfo(f).Length > 50L * 1024 * 1024)
                    {
                        string old = f + ".1";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(f, old);
                    }
                    File.AppendAllText(f, Json.Serialize(d) + "\n");
                }
                catch (Exception e) { Log("could not write the clock log: " + e.Message); }
            }
        }

        static List<object> ClockLogTail(int max, bool interestingOnly)
        {
            var l = new List<object>();
            try
            {
                string[] lines;
                lock (ClockLogLock) { if (!File.Exists(ClockLogFile)) return l; lines = File.ReadAllLines(ClockLogFile); }
                for (int i = lines.Length - 1; i >= 0 && l.Count < max; i--)
                {
                    if (lines[i].Length == 0 || (interestingOnly && lines[i].Contains("\"event\":\"measure\""))) continue;
                    try { l.Add(Json.Deserialize<Dictionary<string, object>>(lines[i])); } catch { }
                }
            }
            catch { }
            return l;
        }

        // Offset-log records newer than sinceMs (epoch ms of the "at" field), oldest first, for the service API.
        static List<object> ClockOffsetsSince(long sinceMs)
        {
            var l = new List<object>();
            try
            {
                string[] lines;
                lock (ClockLogLock) { if (!File.Exists(ClockLogFile)) return l; lines = File.ReadAllLines(ClockLogFile); }
                foreach (var line in lines)
                {
                    if (line.Length == 0) continue;
                    Dictionary<string, object> d;
                    try { d = Json.Deserialize<Dictionary<string, object>>(line); } catch { continue; }
                    object at;
                    if (d.TryGetValue("at", out at) && at != null)
                    {
                        DateTimeOffset t;
                        if (DateTimeOffset.TryParse(Convert.ToString(at, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture,
                                                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out t)
                            && t.ToUnixTimeMilliseconds() <= sinceMs) continue;
                    }
                    l.Add(d);
                }
            }
            catch { }
            return l;
        }

        // ------------------------------------------------------------ the clock loop
        static readonly Semaphore ClockSem = new Semaphore(4, 4);

        static void InitTime()
        {
            CameraLogin.Log = Log;
            ApplyTimeServer();
            StartThread(ClockLoop, "clocks");
        }

        static void ClockLoop()
        {
            Thread.Sleep(3000);
            DateTime nextHost = DateTime.MinValue;
            while (Running)
            {
                if (DateTime.UtcNow >= nextHost)
                {
                    try { CheckHostTime(); } catch (Exception e) { Log("time check failed: " + e.Message); }
                    nextHost = DateTime.UtcNow.AddMinutes(HostSource == "internet" ? 30 : 5);
                }
                if (ClockAutoSync && !NvrIsClockKeeper) ClockSetBlocked();   // re-checked at every pass (cached for a minute)
                var cams = new List<Camera>();
                if (!NvrIsClockKeeper) lock (CamsLock) cams.AddRange(Cams.Values);   // the NVR keeps camera clocks while reachable
                foreach (var c in cams)
                {
                    if (c.Removed || c.ClockBusy || c.Failures >= 3 || c.LastOk == DateTime.MinValue || ClockSiblingBusy(c)) continue;
                    bool due = c.ClockDue || (DateTime.UtcNow - c.ClockCheckedUtc).TotalMinutes >= ClockCheckMinutes ||
                               (c.ClockWaitingForHost && HostTimeTrusted && ClockSetBlocked() == null);
                    if (!due) continue;
                    c.ClockBusy = true;
                    var cam = c;
                    StartThread(delegate
                    {
                        ClockSem.WaitOne();
                        try { ClockWork(cam, ClockAutoSync && DeviceClockSync(cam), null, true); ShareClock(cam); }   // channels of one device: once
                        catch (Exception e) { Log("clock check of " + cam.Name + " failed: " + e.Message); }
                        finally { ClockSem.Release(); cam.ClockBusy = false; }
                    }, "clock-" + c.Id);
                }
                ClockWake.WaitOne(30000);
            }
        }

        // Read the camera's clock, log it, and set it when asked and needed. Returns a one-line summary.
        // auto: automatic sync, which sets a clock only while this computer's time is known good right now (ClockSetBlocked).
        static string ClockWork(Camera c, bool sync, Action<string> log, bool auto = false)
        {
            var r = ReadClock(c, log);
            c.ClockCheckedUtc = DateTime.UtcNow;
            c.ClockDue = false;
            if (!r.Ok)
            {
                lock (c.Lock) { c.ClockNote = r.Error; c.ClockMethod = null; c.ClockReadOn = null; }
                return c.Name + ": can't read the clock (" + r.Error + ")";
            }
            bool wasKnown; long prev; DateTime lastSync;
            lock (c.Lock)
            {
                wasKnown = c.ClockKnown; prev = c.ClockOffsetMs; lastSync = c.ClockSyncedUtc;
                c.ClockKnown = true; c.ClockOffsetMs = r.OffsetMs; c.ClockMethod = r.Method; c.ClockTz = r.Tz; c.ClockMode = r.Mode;
                c.ClockNote = ""; c.ClockReadOn = null;
            }
            // A jump CamWall didn't cause: power loss, battery reset, someone set it by hand, or the camera's own NTP.
            bool step = wasKnown && Math.Abs(r.OffsetMs - prev) > SyncThresholdMs && (DateTime.UtcNow - lastSync).TotalMinutes > 1;
            ClockLog(c, step ? "step" : "measure", r.OffsetMs, r.Method, r.Tz,
                     step ? new Dictionary<string, object> { { "previousOffsetMs", prev } } : new Dictionary<string, object> { { "rttMs", r.RttMs } });
            if (step) Log("camera " + c.Name + ": clock jumped by " + Span(r.OffsetMs - prev) + " (now " + Describe(r.OffsetMs, r.Method) + ")");

            // A camera CamWall pointed at its time server that still drifted off: that didn't work, set it directly from now on.
            if (Math.Abs(r.OffsetMs) > SyncThresholdMs && c.NtpByUs && !c.NtpFailed && r.Mode == "NTP")
            {
                c.NtpFailed = true;
                Log("camera " + c.Name + ": didn't follow CamWall's time server; setting its clock directly instead");
            }
            string summary = c.Name + ": " + Describe(r.OffsetMs, r.Method) + " (" + r.Method + ")";
            c.ClockWaitingForHost = false;
            if (!sync || Math.Abs(r.OffsetMs) <= SyncThresholdMs) return summary;
            if (!HostTimeTrusted)
            {
                c.ClockWaitingForHost = true;
                lock (c.Lock) c.ClockNote = "waiting for this computer's time to be confirmed (Settings > Time)";
                return summary + "; not set: confirm this computer's time first";
            }
            string blocked = auto ? ClockSetBlocked() : null;
            if (blocked != null)
            {
                c.ClockWaitingForHost = true;
                lock (c.Lock) c.ClockNote = "not set: " + blocked;
                return summary + "; not set: " + blocked;
            }
            return SetCameraClock(c, r, log);
        }

        // ------------------------------------------------------------ may automatic sync set camera clocks now?
        // Only from a time source that is known good right now, checked again at every pass: internet time checked
        // within 90 minutes, the operating system's sync (HostClock.Fresh: Linux kernel synced with a small error;
        // Windows Time synced within 12 hours), or an admin's confirmation within the last 4 hours (it can't notice
        // drift). Otherwise camera clocks are measured and logged but not set. "Sync clocks" stays a manual choice.
        const double TimeFreshHours = 12, OperatorFreshHours = 4;
        static string clockGate;
        static DateTime clockGateAt = DateTime.MinValue;
        static int clockGateLogged = -1;   // 1 allowed, 0 blocked, -1 not yet

        // null when automatic sync may set camera clocks now; otherwise why not.
        static string ClockSetBlocked()
        {
            lock (TimeLock) if ((DateTime.UtcNow - clockGateAt).TotalSeconds < 60) return clockGate;
            string why = null;
            if (!(HostSource == "internet" && (NowUtc - HostVerifiedUtc).TotalMinutes <= 90))
            {
                string src, os = HostClock.Fresh(TimeFreshHours, out src);
                bool op = HostSource == "operator" && (NowUtc - HostVerifiedUtc).TotalHours <= OperatorFreshHours;
                if (os != null && !op)
                    why = "this computer's time isn't confirmed (" + os + (HostSource == "operator" ? "; the admin confirmed it " + HostClock.Ago(NowUtc - HostVerifiedUtc) +
                          ", which counts for " + OperatorFreshHours + " hours" : "") + ")";
            }
            int state = why == null ? 1 : 0;
            lock (TimeLock) { clockGate = why; clockGateAt = DateTime.UtcNow; }
            if (state != clockGateLogged && (clockGateLogged != -1 || state == 0))
                Log(why == null ? "time: automatic camera clock setting can set clocks again (this computer's time is known good)" : "time: camera clocks not set automatically: " + why);
            clockGateLogged = state;
            return why;
        }

        // The Settings > Time line about camera clocks: who sets them, and whether they are set now.
        static string CameraClocksNote()
        {
            if (NvrIsClockKeeper) return ClockKeeperNote();
            if (!ClockAutoSync) return "Camera clocks: measured, not set (Keep camera clocks right is off).";
            string why;
            lock (TimeLock) { if (clockGateAt == DateTime.MinValue) return "Camera clocks: checking whether this computer's time is known good."; why = clockGate; }   // ClockLoop keeps it current
            return why == null ? "Camera clocks: set automatically when more than 2 s off." : "Camera clocks not set: " + why + ".";
        }

        static string Describe(long offsetMs) { return Describe(offsetMs, null); }

        // ONVIF (GetSystemDateAndTime) reports whole seconds, so its readings are only good to about half a second: "about".
        static string Describe(long offsetMs, string method)
        {
            string about = method != null && method.StartsWith("onvif", StringComparison.Ordinal) ? "about " : "";
            if (Math.Abs(offsetMs) <= SyncThresholdMs) return "on time (" + about + (offsetMs >= 0 ? "+" : "-") + Span(offsetMs) + ")";
            return about + Span(offsetMs) + (offsetMs < 0 ? " behind" : " ahead");
        }

        static ClockReading ReadClock(Camera c, Action<string> log)
        {
            ClockReading r = null;
            string deviceUrl; lock (c.Lock) deviceUrl = c.DeviceUrl;
            if (deviceUrl != null)
            {
                r = ReadOnvifClock(c, deviceUrl);
                if (r.Ok) return r;
                Note(log, c.Name + ": ONVIF clock: " + r.Error);
            }
            else if (c.Source != "url")   // a camera added by its RTSP address only has no HTTP clock API to try: RTCP alone
            {
                if (c.ClockApi == null || c.ClockApi == "hikvision")
                {
                    r = ReadHikClock(c);
                    if (r.Ok) { c.ClockApi = "hikvision"; return r; }
                }
                if (c.ClockApi == null || c.ClockApi == "dahua")
                {
                    r = ReadDahuaClock(c);
                    if (r.Ok) { c.ClockApi = "dahua"; return r; }
                }
                if (c.ClockApi != null) c.ClockApi = null;   // try both again next time
            }
            var rr = ReadRtcpClock(c);
            if (rr.Ok || r == null) return rr;
            r.Error = r.Error + (rr.Error != null ? "; RTCP: " + rr.Error : "");
            return r;
        }

        // ------------------------------------------------------------ ONVIF (the clock calls themselves are CamWall.Core's Onvif, shared with the NVR)
        const string DevNs = Onvif.DevNs, MediaNs = Onvif.MediaNs;

        // SOAP to a camera, with the WS-Security timestamp in the camera's own time (cameras reject logins whose
        // timestamp is far from their clock, which is exactly the case for a camera that's months off).
        static HttpResult SoapCam(Camera c, string url, string inner, int timeoutMs)
        {
            string u, p; long off; bool known;
            lock (c.Lock) { u = c.User; p = c.Pass; off = c.ClockOffsetMs; known = c.ClockKnown; }
            return Soap(url, inner, u, p, timeoutMs, NowUtc.AddMilliseconds(known ? off : 0));
        }

        static SoapReply Reply(HttpResult r) { return new SoapReply { Status = r.Status, Text = r.Text, Error = r.Error }; }

        // The camera's SOAP calls for Core's Onvif clock code: without a login, or with it in the camera's time.
        static SoapCall SoapFor(Camera c, string url)
        {
            return (inner, login) => Reply(login ? SoapCam(c, url, inner, 20000) : Soap(url, inner, null, null, 20000));
        }

        static string Fault(HttpResult r) { return Onvif.Fault(Reply(r)); }

        static ClockReading ReadOnvifClock(Camera c, string url) { return Onvif.ReadClock(SoapFor(c, url), () => NowUtc); }

        static void Finish(ClockReading res, DateTime camUtc, DateTime t0, DateTime t1) { Onvif.Finish(res, camUtc, t0, t1); }
        static bool ParseOnvifDateTime(string block, out DateTime t) { return Onvif.ParseDateTime(block, out t); }
        static bool PosixTzHours(string tz, bool dst, out double hours) { return Onvif.PosixTzHours(tz, dst, out hours); }
        static DateTime AlignToSecond(long rttMs) { return Onvif.AlignToSecond(rttMs, () => NowUtc); }

        static string SetCameraClock(Camera c, ClockReading before, Action<string> log)
        {
            string deviceUrl; lock (c.Lock) deviceUrl = c.DeviceUrl;
            string how, error = null;
            if (before.Method.StartsWith("onvif") && deviceUrl != null) error = SetOnvifClock(c, deviceUrl, before, log, out how);
            else if (before.Method == "hikvision") { error = SetHikClock(c, before); how = "Hikvision time API"; }
            else if (before.Method == "dahua") { error = SetDahuaClock(c, before); how = "Dahua time API"; }
            else { error = "this camera's clock can only be read (" + before.Method + "), not set"; how = null; }

            if (error != null)
            {
                lock (c.Lock) c.ClockNote = "couldn't set the clock: " + error;
                ClockLog(c, "sync-failed", before.OffsetMs, before.Method, before.Tz, new Dictionary<string, object> { { "error", error } });
                Log("camera " + c.Name + ": couldn't set the clock (" + Describe(before.OffsetMs, before.Method) + "): " + error);
                return c.Name + ": " + Describe(before.OffsetMs, before.Method) + "; couldn't set the clock: " + error;
            }
            Thread.Sleep(1500);
            var after = ReadClock(c, null);
            DateTime now = DateTime.UtcNow;
            lock (c.Lock)
            {
                c.ClockSyncedUtc = now;
                if (after.Ok) { c.ClockOffsetMs = after.OffsetMs; c.ClockMode = after.Mode; c.ClockKnown = true; }
                c.ClockNote = after.Ok && Math.Abs(after.OffsetMs) > SyncThresholdMs ? "set, but it still reads " + Describe(after.OffsetMs, after.Method) : "";
            }
            ClockLog(c, "sync", after.Ok ? after.OffsetMs : 0, before.Method, before.Tz, new Dictionary<string, object> {
                { "previousOffsetMs", before.OffsetMs }, { "how", how }, { "verified", after.Ok } });
            string res = c.Name + ": was " + Describe(before.OffsetMs, before.Method) + ", set via " + how + (after.Ok ? "; now " + Describe(after.OffsetMs, after.Method) : "");
            Log("camera " + res);
            return res;
        }

        static string SetOnvifClock(Camera c, string url, ClockReading before, Action<string> log, out string how)
        {
            how = "ONVIF";
            string tz = before.Tz != null ? "<TimeZone><TZ xmlns=\"http://www.onvif.org/ver10/schema\">" + XmlEsc(before.Tz) + "</TZ></TimeZone>" : "";
            string dst = "<DaylightSavings>" + (before.Dst ? "true" : "false") + "</DaylightSavings>";
            string err = Onvif.SetClock(SoapFor(c, url), before, () => NowUtc);
            if (err != null) return err;
            lock (c.Lock) { c.ClockOffsetMs = 0; c.ClockKnown = true; }   // its WS-Security clock is now ours

            // Keep it right: point it at CamWall's time server (when on and usable; on Windows only while CamWall's
            // clock equals the computer's, since Windows Time serves the computer's clock).
            bool serverUsable = TimeServerOn && (TimeServerStatus == "running" || (TimeServerStatus == "windows" && Interlocked.Read(ref HostCorrectionMs) == 0));
            if (!serverUsable || c.NtpFailed) return null;
            var me = LocalAddressTo(c.Ip);
            if (me == null) return null;
            string fam = me.AddressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4";
            var n = SoapCam(c, url, "<SetNTP xmlns=\"" + DevNs + "\"><FromDHCP>false</FromDHCP><NTPManual><Type xmlns=\"http://www.onvif.org/ver10/schema\">" + fam +
                                    "</Type><" + fam + "Address xmlns=\"http://www.onvif.org/ver10/schema\">" + me + "</" + fam + "Address></NTPManual></SetNTP>", 20000);
            if (n.Status != 200) { Note(log, c.Name + ": the camera didn't accept a time server (" + Fault(n) + ")"); c.NtpFailed = true; return null; }
            var m = SoapCam(c, url, "<SetSystemDateAndTime xmlns=\"" + DevNs + "\"><DateTimeType>NTP</DateTimeType>" + dst + tz + "</SetSystemDateAndTime>", 20000);
            if (m.Status != 200) { Note(log, c.Name + ": the camera didn't switch to the time server (" + Fault(m) + ")"); c.NtpFailed = true; return null; }
            c.NtpByUs = true;
            how = "ONVIF, then pointed at CamWall's time server (" + me + ")";
            return null;
        }

        // ------------------------------------------------------------ Hikvision and Dahua (cameras without ONVIF)
        static ClockReading ReadHikClock(Camera c)
        {
            var res = new ClockReading { Method = "hikvision" };
            string u, p; lock (c.Lock) { u = c.User; p = c.Pass; }
            DateTime t0 = NowUtc;
            var r = Http("GET", "http://" + c.Ip + "/ISAPI/System/time", CredOf(u, p), 15000, null, null);
            DateTime t1 = NowUtc;
            string lt = XmlText(r.Text, "localTime");
            DateTimeOffset dto;
            if (r.Status != 200 || lt == null) { res.Error = "no Hikvision time API (" + (r.Error ?? "HTTP " + r.Status) + ")"; return res; }
            res.Mode = XmlText(r.Text, "timeMode");
            res.Tz = XmlText(r.Text, "timeZone");
            if (Regex.IsMatch(lt, @"[+-]\d\d:?\d\d$|Z$") && DateTimeOffset.TryParse(lt, CultureInfo.InvariantCulture, DateTimeStyles.None, out dto))
            { Finish(res, dto.UtcDateTime.AddMilliseconds(500), t0, t1); return res; }
            DateTime local; double h;
            if (DateTime.TryParse(lt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out local) && PosixTzHours(res.Tz, false, out h))
            { Finish(res, local.AddHours(h).AddMilliseconds(500), t0, t1); return res; }
            res.Error = "couldn't read the Hikvision time '" + Clean(lt) + "'";
            return res;
        }

        static string SetHikClock(Camera c, ClockReading before)
        {
            string u, p; lock (c.Lock) { u = c.User; p = c.Pass; }
            var cur = Http("GET", "http://" + c.Ip + "/ISAPI/System/time", CredOf(u, p), 15000, null, null);
            string lt = XmlText(cur.Text, "localTime") ?? "";
            var om = Regex.Match(lt, @"([+-]\d\d):?(\d\d)$");
            TimeSpan zone = om.Success ? new TimeSpan(int.Parse(om.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(om.Groups[2].Value, CultureInfo.InvariantCulture) * Math.Sign(int.Parse(om.Groups[1].Value + "1", CultureInfo.InvariantCulture)), 0) : TimeSpan.Zero;
            if (!om.Success) { double h; if (PosixTzHours(before.Tz, false, out h)) zone = TimeSpan.FromHours(-h); }
            DateTime t = AlignToSecond(before.RttMs);
            string local = new DateTimeOffset(t.Ticks + zone.Ticks, zone).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
            string xml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Time version=\"2.0\" xmlns=\"http://www.isapi.org/ver20/XMLSchema\"><timeMode>manual</timeMode><localTime>" +
                         local + "</localTime>" + (before.Tz != null ? "<timeZone>" + XmlEsc(before.Tz) + "</timeZone>" : "") + "</Time>";
            var r = Http("PUT", "http://" + c.Ip + "/ISAPI/System/time", CredOf(u, p), 15000, Encoding.UTF8.GetBytes(xml), "application/xml");
            return r.Status == 200 ? null : (XmlText(r.Text, "statusString") ?? r.Error ?? "HTTP " + r.Status);
        }

        // Dahua reports local time without a zone: CamWall assumes the camera uses this computer's time zone.
        static ClockReading ReadDahuaClock(Camera c)
        {
            var res = new ClockReading { Method = "dahua" };
            string u, p; lock (c.Lock) { u = c.User; p = c.Pass; }
            DateTime t0 = NowUtc;
            var r = Http("GET", "http://" + c.Ip + "/cgi-bin/global.cgi?action=getCurrentTime", CredOf(u, p), 15000, null, null);
            DateTime t1 = NowUtc;
            string v = Rx(r.Text, @"result=([0-9: -]+)");
            DateTime local;
            if (r.Status != 200 || v == null || !DateTime.TryParseExact(v.Trim(), new[] { "yyyy-M-d H:m:s", "yyyy-MM-dd HH:mm:ss" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out local))
            { res.Error = "no Dahua time API (" + (r.Error ?? "HTTP " + r.Status) + ")"; return res; }
            var off = TimeZoneInfo.Local.GetUtcOffset(local);
            res.Tz = "this computer's (" + (off < TimeSpan.Zero ? "-" : "+") + off.ToString(@"hh\:mm") + ")";
            Finish(res, DateTime.SpecifyKind(local - off, DateTimeKind.Utc).AddMilliseconds(500), t0, t1);
            return res;
        }

        static string SetDahuaClock(Camera c, ClockReading before)
        {
            string u, p; lock (c.Lock) { u = c.User; p = c.Pass; }
            DateTime t = AlignToSecond(before.RttMs);
            DateTime local = TimeZoneInfo.ConvertTimeFromUtc(t, TimeZoneInfo.Local);
            var r = Http("GET", "http://" + c.Ip + "/cgi-bin/global.cgi?action=setCurrentTime&time=" + Uri.EscapeDataString(local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
                         CredOf(u, p), 15000, null, null);
            return r.Status == 200 && r.Text.Trim().StartsWith("OK") ? null : (r.Error ?? "camera answered '" + Clean(r.Text.Trim()) + "'");
        }

        // ------------------------------------------------------------ RTCP sender reports (read-only fallback)
        // Cameras stamp RTCP sender reports with their own clock. CamWall asks for the stream over RTSP (TCP, interleaved)
        // and reads the first sender report: accurate to the network delay, typically well under a second.
        static ClockReading ReadRtcpClock(Camera c)
        {
            var res = new ClockReading { Method = "rtcp" };
            string url = null, u, p;
            lock (c.Lock)
            {
                u = c.User; p = c.Pass;
                foreach (var s in c.Streams) if (!string.IsNullOrEmpty(s.Rtsp) && (url == null || s.Key == c.WallStream)) url = s.Rtsp;
            }
            if (url == null) { res.Error = "no RTSP address known for this camera (Re-check streams in its settings)"; return res; }
            DateTime camUtc, at; string err;
            if (!RtcpSenderTime(url, u, p, 15000, out camUtc, out at, out err)) { res.Error = err; return res; }
            Finish(res, camUtc, at, at);
            return res;
        }

        static bool RtcpSenderTime(string url, string user, string pass, int timeoutMs, out DateTime camUtc, out DateTime receivedAt, out string error)
        {
            camUtc = receivedAt = DateTime.MinValue; error = null;
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri)) { error = "bad RTSP address"; return false; }
            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                var ui = uri.UserInfo.Split(new[] { ':' }, 2);
                user = Uri.UnescapeDataString(ui[0]); pass = ui.Length > 1 ? Uri.UnescapeDataString(ui[1]) : "";
                url = new UriBuilder(uri) { UserName = "", Password = "" }.Uri.AbsoluteUri;
            }
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            try
            {
                using (var tcp = new TcpClient())
                {
                    var ar = tcp.BeginConnect(uri.Host, uri.Port > 0 ? uri.Port : 554, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(Math.Min(timeoutMs, 8000)) || !tcp.Connected) { error = "RTSP connection failed"; return false; }
                    tcp.EndConnect(ar);
                    tcp.ReceiveTimeout = 5000; tcp.SendTimeout = 5000;
                    var st = tcp.GetStream();
                    var rt = new Rtsp { Stream = st, User = user, Pass = pass };
                    var desc = rt.Request("DESCRIBE", url, "Accept: application/sdp\r\n");
                    if (desc.Status != 200) { error = "RTSP DESCRIBE: " + desc.Status; return false; }
                    string sdpBase = desc.Header("Content-Base") ?? url;
                    string control = null;
                    bool inVideo = false;
                    foreach (var line in desc.Body.Split('\n'))
                    {
                        string l = line.Trim();
                        if (l.StartsWith("m=")) { if (control != null && inVideo) break; inVideo = l.StartsWith("m=video"); control = null; }
                        else if (l.StartsWith("a=control:") && (inVideo || control == null)) control = l.Substring(10);
                        if (inVideo && control != null) break;
                    }
                    string track = control == null || control == "*" ? sdpBase : control.StartsWith("rtsp://") ? control : sdpBase.TrimEnd('/') + "/" + control;
                    var setup = rt.Request("SETUP", track, "Transport: RTP/AVP/TCP;unicast;interleaved=0-1\r\n");
                    if (setup.Status != 200) { error = "RTSP SETUP: " + setup.Status; return false; }
                    rt.Session = (setup.Header("Session") ?? "").Split(';')[0].Trim();
                    rt.Send("PLAY", sdpBase, "Range: npt=0.000-\r\n");
                    // read interleaved packets until an RTCP sender report arrives on channel 1
                    while (DateTime.UtcNow < deadline)
                    {
                        int b = st.ReadByte();
                        if (b < 0) { error = "the stream ended"; return false; }
                        if (b != '$') { rt.SkipResponse((byte)b); continue; }
                        int ch = st.ReadByte(), hi = st.ReadByte(), lo = st.ReadByte();
                        int len = (hi << 8) | lo;
                        var pkt = new byte[len];
                        if (!ReadExact(st, pkt, 0, len)) { error = "the stream ended"; return false; }
                        if (ch != 1) continue;
                        for (int o = 0; o + 16 <= len; )
                        {
                            int plen = ((pkt[o + 2] << 8) | pkt[o + 3]) * 4 + 4;
                            if (pkt[o + 1] == 200)
                            {
                                receivedAt = NowUtc;
                                camUtc = GetNtp(pkt, o + 8);
                                try { rt.Send("TEARDOWN", sdpBase, ""); } catch { }
                                if (camUtc.Year < 1990) { error = "the camera's sender reports carry no clock"; return false; }
                                return true;
                            }
                            if (plen <= 0) break;
                            o += plen;
                        }
                    }
                    error = "no RTCP sender report within " + (timeoutMs / 1000) + " s";
                    return false;
                }
            }
            catch (Exception e) { error = "RTSP: " + e.Message; return false; }
        }

        class RtspResponse
        {
            public int Status;
            public string Body = "";
            public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public string Header(string n) { string v; return Headers.TryGetValue(n, out v) ? v : null; }
        }

        class Rtsp
        {
            public Stream Stream;
            public string User, Pass, Session;
            int cseq;
            string realm, nonce; bool digest;

            public void Send(string method, string url, string extra)
            {
                string h = method + " " + url + " RTSP/1.0\r\nCSeq: " + (++cseq) + "\r\nUser-Agent: CamWall\r\n" + extra +
                           (Session != null ? "Session: " + Session + "\r\n" : "") + Authorization(method, url) + "\r\n";
                var b = Encoding.ASCII.GetBytes(h);
                Stream.Write(b, 0, b.Length);
            }

            public RtspResponse Request(string method, string url, string extra)
            {
                Send(method, url, extra);
                var r = Read(-1);
                if (r.Status == 401 && !string.IsNullOrEmpty(User) && realm == null)
                {
                    string wa = r.Header("WWW-Authenticate") ?? "";
                    digest = wa.StartsWith("Digest", StringComparison.OrdinalIgnoreCase);
                    realm = Rx(wa, "realm=\"([^\"]*)\"") ?? ""; nonce = Rx(wa, "nonce=\"([^\"]*)\"") ?? "";
                    Send(method, url, extra);
                    r = Read(-1);
                }
                return r;
            }

            string Authorization(string method, string url)
            {
                if (realm == null || string.IsNullOrEmpty(User)) return "";
                if (!digest) return "Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(User + ":" + Pass)) + "\r\n";
                string ha1 = Md5(User + ":" + realm + ":" + Pass), ha2 = Md5(method + ":" + url);
                return "Authorization: Digest username=\"" + User + "\", realm=\"" + realm + "\", nonce=\"" + nonce + "\", uri=\"" + url +
                       "\", response=\"" + Md5(ha1 + ":" + nonce + ":" + ha2) + "\"\r\n";
            }

            static string Md5(string s)
            {
                using (var m = MD5.Create())
                {
                    var sb = new StringBuilder();
                    foreach (var x in m.ComputeHash(Encoding.UTF8.GetBytes(s))) sb.Append(x.ToString("x2"));
                    return sb.ToString();
                }
            }

            string Line(int first)
            {
                var sb = new StringBuilder();
                if (first >= 0) sb.Append((char)first);
                int b;
                while ((b = Stream.ReadByte()) >= 0 && b != '\n') { if (b != '\r') sb.Append((char)b); if (sb.Length > 8192) break; }
                return sb.ToString();
            }

            public RtspResponse Read(int first)
            {
                var r = new RtspResponse();
                string status = Line(first);
                var m = Regex.Match(status, @"RTSP/\d\.\d\s+(\d+)");
                if (m.Success) r.Status = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                string l;
                while ((l = Line(-1)).Length > 0)
                {
                    int i = l.IndexOf(':');
                    if (i > 0) r.Headers[l.Substring(0, i).Trim()] = l.Substring(i + 1).Trim();
                }
                int len; int.TryParse(r.Header("Content-Length") ?? "0", out len);
                if (len > 0 && len < 1 << 20)
                {
                    var body = new byte[len];
                    ReadExact(Stream, body, 0, len);
                    r.Body = Encoding.UTF8.GetString(body);
                }
                return r;
            }

            public void SkipResponse(byte first) { Read(first); }
        }

        // ------------------------------------------------------------ date overlay (ONVIF OSD)
        // Hiding deletes the camera's date/time text overlays and keeps a copy; showing creates them again from the copy.
        static string SetDateOverlay(Camera c, bool hide)
        {
            string media, backup;
            lock (c.Lock) { media = c.MediaUrl; backup = c.OsdBackup; }
            if (media == null) return "This camera has no ONVIF media service, so CamWall can't change its overlay. Use the camera's own web page.";
            if (hide)
            {
                var r = SoapCam(c, media, "<GetOSDs xmlns=\"" + MediaNs + "\"/>", 20000);
                if (r.Status != 200) return "The camera doesn't support overlay control over ONVIF (" + Fault(r) + "). Use the camera's own web page.";
                var saved = new List<string>();
                foreach (Match m in Regex.Matches(r.Text, @"<(?:\w+:)?OSDs\b[^>]*\btoken=""([^""]+)""[^>]*>(.*?)</(?:\w+:)?OSDs>", RegexOptions.Singleline))
                {
                    string inner = m.Groups[2].Value;
                    string type = Rx(Rx(inner, @"<(?:\w+:)?TextString>(.*?)</(?:\w+:)?TextString>") ?? "", @"<(?:\w+:)?Type>([^<]+)<") ?? "";
                    if (type != "Date" && type != "Time" && type != "DateAndTime") continue;
                    var d = SoapCam(c, media, "<DeleteOSD xmlns=\"" + MediaNs + "\"><OSDToken>" + XmlEsc(m.Groups[1].Value) + "</OSDToken></DeleteOSD>", 20000);
                    if (d.Status != 200) return "The camera refused to remove its date overlay (" + Fault(d) + ").";
                    saved.Add(m.Groups[1].Value + "\n" + Regex.Replace(inner, @"<(/?)(?:\w+:)?(\w+)", "<$1tt:$2"));
                }
                if (saved.Count == 0 && backup == null) return "The camera reports no date or time overlay over ONVIF. Use the camera's own web page.";
                lock (c.Lock) { if (saved.Count > 0) c.OsdBackup = string.Join(((char)30).ToString(), saved); c.HideOsd = true; }
                return null;
            }
            if (backup == null) { lock (c.Lock) c.HideOsd = false; return null; }
            foreach (var s in backup.Split((char)30))
            {
                int nl = s.IndexOf('\n');
                var r = SoapCam(c, media, "<CreateOSD xmlns=\"" + MediaNs + "\"><OSD token=\"" + XmlEsc(s.Substring(0, nl)) + "\" xmlns:tt=\"http://www.onvif.org/ver10/schema\">" +
                                          s.Substring(nl + 1) + "</OSD></CreateOSD>", 20000);
                if (r.Status != 200) return "The camera refused to restore its date overlay (" + Fault(r) + "). Turn it on in the camera's own web page.";
            }
            lock (c.Lock) { c.OsdBackup = null; c.HideOsd = false; }
            return null;
        }

        // ------------------------------------------------------------ web API
        static Dictionary<string, object> ClockInfo(Camera c)
        {
            var now = DateTime.UtcNow;
            if (NvrIsClockKeeper) return NvrClockInfo(c);
            return new Dictionary<string, object> {
                { "known", c.ClockKnown }, { "offsetMs", c.ClockOffsetMs }, { "text", c.ClockKnown ? Describe(c.ClockOffsetMs, c.ClockMethod) : null },
                { "method", c.ClockMethod }, { "tz", c.ClockTz }, { "mode", c.ClockMode }, { "note", c.ClockNote }, { "readOn", c.ClockReadOn },
                { "checkedSec", c.ClockCheckedUtc == DateTime.MinValue ? -1 : (int)(now - c.ClockCheckedUtc).TotalSeconds },
                { "syncedSec", c.ClockSyncedUtc == DateTime.MinValue ? -1 : (int)(now - c.ClockSyncedUtc).TotalSeconds },
                { "sync", c.ClockSync }, { "hideOsd", c.HideOsd }, { "ntp", c.NtpByUs && !c.NtpFailed }, { "busy", c.ClockBusy }, { "keeper", "camwall" } };
        }

        // The Clock column while the NVR is clock keeper: its latest reading for the camera (offset against the NVR's clock).
        // Channels of one hub or NVR share one clock: a channel the NVR doesn't read (it reads only recorded cameras) shows
        // the device's reading, taken on another channel. Call outside c.Lock: it reads the other channels.
        static Dictionary<string, object> NvrClockInfo(Camera c)
        {
            var now = DateTime.UtcNow;
            Dictionary<string, object> r; DateTime at, synced;
            lock (c.Lock) { r = c.NvrClock; at = c.NvrClockUtc; synced = c.NvrClockSyncedUtc; }
            string readOn = r == null ? null : S(r, "readOn", null);   // the NVR's own copy of a sibling's reading
            if (readOn != null) { var leader = Find(readOn); readOn = leader != null ? leader.Name : null; }
            if (!NvrReadingKnown(r) && c.DeviceUrl != null)
            {
                // the freshest good reading of another channel of the same device
                Dictionary<string, object> best = null; DateTime bestAt = DateTime.MinValue, bestSynced = DateTime.MinValue; string bestOn = null;
                foreach (var x in DeviceCameras(MainDeviceKey(c)))
                {
                    if (x == c || x.DeviceUrl == null) continue;
                    Dictionary<string, object> xr; DateTime xat, xsynced;
                    lock (x.Lock) { xr = x.NvrClock; xat = x.NvrClockUtc; xsynced = x.NvrClockSyncedUtc; }
                    if (!NvrReadingKnown(xr) || xat <= bestAt) continue;
                    best = xr; bestAt = xat; bestSynced = xsynced;
                    string on = S(xr, "readOn", null);   // itself a copy: name the channel it was read on
                    var leader = on == null ? null : Find(on);
                    bestOn = leader != null ? leader.Name : x.Name;
                }
                if (best != null) { r = best; at = bestAt; synced = bestSynced; readOn = bestOn; }
            }
            bool known = NvrReadingKnown(r);
            long off = 0;
            if (known) try { off = Convert.ToInt64(r["offsetMs"], CultureInfo.InvariantCulture); } catch { known = false; }
            string err = r == null ? "no reading from the NVR yet" : S(r, "error", null);
            string method = r == null ? null : S(r, "method", null);
            return new Dictionary<string, object> {
                { "known", known }, { "offsetMs", off }, { "text", known ? Describe(off, method) : null },
                { "method", method }, { "tz", r == null ? null : S(r, "tz", null) }, { "mode", null }, { "readOn", known ? readOn : null },
                { "note", known ? "measured by the NVR" + (readOn != null ? " on " + readOn + " (the same device, one clock)" : "") : err },
                { "checkedSec", at == DateTime.MinValue ? -1 : (int)(now - at).TotalSeconds },
                { "syncedSec", synced == DateTime.MinValue ? -1 : (int)(now - synced).TotalSeconds },
                { "sync", c.ClockSync }, { "hideOsd", c.HideOsd }, { "ntp", false }, { "busy", false }, { "keeper", "nvr" } };
        }

        static bool NvrReadingKnown(Dictionary<string, object> r) { return r != null && S(r, "error", null) == null && r.ContainsKey("offsetMs"); }

        // For every logged-in page: the wall and Settings show a banner to admins while the time is unverified.
        static Dictionary<string, object> TimeStatus()
        {
            return new Dictionary<string, object> {
                { "ok", true }, { "nowMs", (long)(NowUtc - DateTime.UnixEpoch).TotalMilliseconds }, { "trusted", HostTimeTrusted },
                { "source", HostSource }, { "detail", HostDetail }, { "correctionMs", Interlocked.Read(ref HostCorrectionMs) },
                { "verifiedSec", HostVerifiedUtc == DateTime.MinValue ? -1 : (int)(NowUtc - HostVerifiedUtc).TotalSeconds },
                { "cameraClocks", CameraClocksNote() } };
        }

        static Dictionary<string, object> AdminTime()
        {
            if (TimeServerOn && NtpSock == null) ApplyTimeServer();   // e.g. the helper has turned on Windows Time's server since
            var st = TimeStatus();
            st["settings"] = TimeDict();
            st["server"] = TimeServerStatus;
            st["platform"] = PlatformName;
            st["helper"] = OperatingSystem.IsLinux() ? File.Exists(LinuxHelper) : OperatingSystem.IsWindows() && HelperTaskExists();
            st["firewallInSync"] = NetApplied == NetSignature();
            st["events"] = ClockLogTail(40, true);
            st["keeper"] = NvrIsClockKeeper ? "nvr" : "camwall";
            st["keeperNote"] = ClockKeeperNote();
            return st;
        }

        static string AdminTimeSettings(Dictionary<string, object> b, out object data)
        {
            data = null;
            var servers = new List<string>();
            foreach (var s in L(b, "timeCheckServers", TimeCheckServers.ToArray()))
            {
                string t = s.Trim();
                if (t.Length == 0) continue;
                if (!Regex.IsMatch(t, @"^[A-Za-z0-9.:-]{1,253}$")) return "'" + Clean(s) + "' isn't a server name or address.";
                if (!servers.Contains(t)) servers.Add(t);
            }
            if (servers.Count > 8) return "Up to 8 time servers.";
            if (EnvClockOff && B(b, "clockAutoSync", false))
                return "CAMWALL_CLOCK_SYNC=false is set in this CamWall's environment, which keeps camera clocks unset; remove it (and restart CamWall) to turn this on.";
            bool serverWas = TimeServerOn, syncWas = ClockAutoSync;
            ClockAutoSync = B(b, "clockAutoSync", ClockAutoSync);
            if (ClockAutoSync && !syncWas) lock (CamsLock) foreach (var c in Cams.Values) c.ClockDue = true;   // set them now, not in 10 minutes
            TimeServerOn = B(b, "timeServer", TimeServerOn);
            InternetTimeCheck = B(b, "internetTimeCheck", InternetTimeCheck);
            if (servers.Count > 0) TimeCheckServers = servers;
            SaveSettings();
            Log("time options saved: camera clock sync " + (ClockAutoSync ? "on" : "off") + ", time server " + (TimeServerOn ? "on" : "off") +
                ", internet time check " + (InternetTimeCheck ? "on (" + string.Join(", ", TimeCheckServers) + ")" : "off"));
            ApplyTimeServer();
            var d = new Dictionary<string, object>();
            // The firewall must open (or close) UDP 123: hand it to the network helper when there is one.
            if (serverWas != TimeServerOn && NetApplied != NetSignature() && !OperatingSystem.IsMacOS() &&
                (OperatingSystem.IsLinux() ? File.Exists(LinuxHelper) : HelperTaskExists()))
            {
                var j = NewJob("network");
                StartThread(delegate { RunNetworkApply(j, "helper"); Thread.Sleep(2000); ApplyTimeServer(); }, "network-apply");
                d["job"] = j.Id;
            }
            StartThread(delegate { CheckHostTime(); ClockWake.Set(); }, "time-check");
            data = d;
            return null;
        }

        static string AdminTimeConfirm(Dictionary<string, object> b, UserAcct me)
        {
            string who = me != null && !string.IsNullOrEmpty(me.Name) ? me.Name : "an admin";
            object v;
            if (b.TryGetValue("deviceMs", out v) && v != null && B(b, "set", false))
            {
                // The operator's device time wins: CamWall corrects its clock by the difference.
                long device;
                try { device = Convert.ToInt64(v, CultureInfo.InvariantCulture); } catch { return "Bad time."; }
                long host = (long)(DateTime.UtcNow - DateTime.UnixEpoch).TotalMilliseconds;
                long corr = device - host;
                if (Math.Abs(corr) > 20L * 365 * 86400 * 1000) return "That time is more than 20 years from this computer's clock.";
                SetHostTime("operator", Math.Abs(corr) < 500 ? 0 : corr, "set by " + who + " from their device" +
                            (Math.Abs(corr) >= 500 ? " (this computer's clock is " + Span(corr) + (corr > 0 ? " behind" : " ahead") + "; CamWall corrects for it)" : ""));
            }
            else SetHostTime("operator", Interlocked.Read(ref HostCorrectionMs), "confirmed by " + who);
            // a virtual machine without its own time sync: remember the confirmation for this hypervisor's time sync
            string why;
            if (OsTimeSync(out why) == null)
            {
                string hv = HypervisorTimeSync();
                if (hv != null && Interlocked.Read(ref HostCorrectionMs) == 0)
                {
                    HypervisorConfirmed = hv + "|" + who.Replace("|", "") + "|" + DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                    SaveSettings();
                    Log("time: " + who + " confirmed the clock set by the hypervisor (" + hv + "); trusted from now on while that time sync is present");
                }
            }
            return null;
        }

        static string StartClockJob(Dictionary<string, object> b, bool sync, out object data)
        {
            data = null;
            string id = S(b, "id", "");
            var cams = new List<Camera>();
            lock (CamsLock) { if (id.Length > 0) { Camera c; if (Cams.TryGetValue(id, out c)) cams.Add(c); } else cams.AddRange(Cams.Values); }
            if (cams.Count == 0) return id.Length > 0 ? "No such camera." : "No cameras yet.";
            cams = OnePerDevice(cams);   // channels of one device share its clock
            if (NvrIsClockKeeper) return "The paired NVR keeps camera clocks while it is reachable (its clock stamps the recordings). Check or sync clocks on the NVR.";
            if (sync && !HostTimeTrusted) return "First confirm this computer's time (Settings > Time): CamWall only sets cameras from a confirmed clock.";
            var j = NewJob(sync ? "clock-sync" : "clock-check");
            j.Total = cams.Count;
            var lines = new List<object>();
            StartThread(delegate
            {
                try
                {
                    var threads = new List<Thread>();
                    foreach (var cam in cams)
                    {
                        var c = cam;
                        threads.Add(StartThread(delegate
                        {
                            ClockSem.WaitOne();
                            try
                            {
                                while (c.ClockBusy) Thread.Sleep(200);
                                c.ClockBusy = true;
                                // "Sync" is an explicit request: it sets the camera even if its automatic sync is off.
                                string line = c.Removed ? null : ClockWork(c, sync, j.Log);
                                if (line != null) ShareClock(c);
                                if (line != null) { j.Log(line); lock (lines) lines.Add(line); }
                            }
                            catch (Exception e) { j.Log(c.Name + ": " + e.Message); }
                            finally { c.ClockBusy = false; ClockSem.Release(); lock (j) j.Progress++; }
                        }, "clockjob-" + c.Id));
                    }
                    foreach (var t in threads) t.Join();
                }
                finally { j.Result = new Dictionary<string, object> { { "lines", lines } }; j.Done = true; }
            }, "clock-job");
            data = new Dictionary<string, object> { { "job", j.Id } };
            return null;
        }

        // "The camera's overlay shows 2026-03-14 08:12 now": for cameras CamWall can't read.
        static string AdminClockManual(Dictionary<string, object> b)
        {
            var c = FindRaw(S(b, "id", ""));
            if (c == null) return "No such camera.";
            long cam, dev;
            try { cam = Convert.ToInt64(b["cameraMs"], CultureInfo.InvariantCulture); dev = Convert.ToInt64(b["deviceMs"], CultureInfo.InvariantCulture); }
            catch { return "Enter the date and time the camera shows."; }
            long off = cam - dev;   // both from the operator's device, so its own clock error cancels out
            lock (c.Lock) { c.ClockKnown = true; c.ClockOffsetMs = off; c.ClockMethod = "manual"; c.ClockCheckedUtc = DateTime.UtcNow; c.ClockNote = "entered by hand"; c.ClockReadOn = null; }
            ClockLog(c, "manual", off, "manual", null, null);
            Log("camera " + c.Name + ": clock entered by hand, " + Describe(off));
            return null;
        }

        static string AdminOverlay(Dictionary<string, object> b)
        {
            var c = FindRaw(S(b, "id", ""));
            if (c == null) return "No such camera.";
            bool hide = B(b, "hide", true);
            string e = SetDateOverlay(c, hide);
            if (e == null) { SaveState(); Log("camera " + c.Name + ": date overlay " + (hide ? "hidden" : "shown again")); }
            return e;
        }
    }
}
