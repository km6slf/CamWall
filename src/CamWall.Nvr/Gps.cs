// CamWall NVR - a GPS receiver as a time source. config.json "gps":
//   "COM3", "serial:COM3", "serial:/dev/ttyACM0:4800"   NMEA from a serial port (default 9600 baud, or "gpsBaud")
//   "tcp:<host>:<port>"                                   raw NMEA over TCP (a serial-to-network bridge, a phone app)
//   "gpsd", "gpsd:<host>[:<port>]"                        gpsd's JSON (default 127.0.0.1:2947), with PPS when gpsd has it
// The NVR doesn't set the computer's clock: it compares GPS UTC with it and shows the state and the offset in the
// page header, uses it as the time source in deployment preflight and the deployment log, and warns when the host
// clock is more than "gpsMaxOffsetMs" (default 1000) off. To discipline the clock itself, use chrony with gpsd on
// Linux (docs/nvr.md "GPS time").
//
// Accuracy: NMEA sentences arrive some time after the second they describe (typically 50-500 ms), so the offset from
// NMEA alone is the largest of recent (GPS time - arrival time) samples, good to about half a second. gpsd's PPS or
// TOFF reports (real time vs. this computer's clock at the pulse) are accurate to about a millisecond.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace CamWall.Nvr
{
    public class GpsReader
    {
        public string Source, Kind, Error = "";
        public volatile bool Connected;
        public int Fix, Sats;                 // Fix: 0 none, 2 2D, 3 3D
        public DateTime LastDataUtc = DateTime.MinValue, LastFixUtc = DateTime.MinValue;
        public long OffsetMs;                 // GPS UTC minus this computer's UTC
        public bool Precise;                  // from PPS / TOFF
        public long Samples;
        readonly object gate = new object();
        readonly Queue<long> recent = new Queue<long>();
        DateTime lastDate = DateTime.MinValue, lastSecond = DateTime.MinValue, lastPrecise = DateTime.MinValue;
        public Action<string> Log = delegate { };

        public bool Live { get { return Connected && (DateTime.UtcNow - LastDataUtc).TotalSeconds < 10; } }
        public bool HasFix { get { return Live && Fix >= 2 && (DateTime.UtcNow - LastFixUtc).TotalSeconds < 10; } }

        public string Text()
        {
            if (Source == null) return "not configured";
            if (!Connected) return "not connected (" + Source + (Error.Length > 0 ? ": " + Error : "") + ")";
            if (!Live) return "no data from " + Source;
            if (!HasFix) return "no fix yet" + (Sats > 0 ? " (" + Sats + " satellites)" : "");
            return (Fix == 3 ? "3D" : "2D") + " fix" + (Sats > 0 ? ", " + Sats + " satellites" : "") + "; host clock " + Signed(-OffsetMs) + " ms vs GPS" + (Precise ? " (PPS)" : " (NMEA, about +/-0.5 s)");
        }
        static string Signed(long v) { return (v >= 0 ? "+" : "") + v.ToString(CultureInfo.InvariantCulture); }

        // one sample of (GPS time - arrival on this clock); NMEA offsets are the largest recent sample (least delayed)
        void Sample(DateTime gpsUtc, DateTime arrival)
        {
            if (gpsUtc == lastSecond) return;   // only the first sentence of each second
            lastSecond = gpsUtc;
            long s = (long)Math.Round((gpsUtc - arrival).TotalMilliseconds);
            lock (gate)
            {
                recent.Enqueue(s);
                while (recent.Count > 30) recent.Dequeue();
                Samples++;
                if ((DateTime.UtcNow - lastPrecise).TotalSeconds > 10) { OffsetMs = recent.Max(); Precise = false; }
            }
        }

        void PreciseSample(long offsetMs) { lock (gate) { OffsetMs = offsetMs; Precise = true; lastPrecise = DateTime.UtcNow; Samples++; } }

        // ---- NMEA 0183
        public void Nmea(string line, DateTime arrival)
        {
            line = line.Trim();
            int star = line.IndexOf('*');
            if (!line.StartsWith("$") || star < 0) return;
            byte sum = 0;
            for (int i = 1; i < star; i++) sum ^= (byte)line[i];
            if (line.Length >= star + 3 && !string.Equals(sum.ToString("X2"), line.Substring(star + 1, 2), StringComparison.OrdinalIgnoreCase)) return;
            var f = line.Substring(1, star - 1).Split(',');
            if (f[0].Length < 5) return;
            string type = f[0].Substring(f[0].Length - 3);
            LastDataUtc = DateTime.UtcNow;
            if (type == "RMC" && f.Length > 9)
            {
                DateTime t;
                if (f[2] == "A" && ParseDate(f[9], out lastDate) && Time(lastDate, f[1], out t)) { LastFixUtc = DateTime.UtcNow; if (Fix < 2) Fix = 2; Sample(t, arrival); }
                else if (f[2] == "V") Fix = 0;
            }
            else if (type == "ZDA" && f.Length > 4)
            {
                int d, m, y;
                if (int.TryParse(f[2], out d) && int.TryParse(f[3], out m) && int.TryParse(f[4], out y)) try { lastDate = new DateTime(y, m, d, 0, 0, 0, DateTimeKind.Utc); } catch { }
            }
            else if (type == "GGA" && f.Length > 7)
            {
                int q, n;
                if (int.TryParse(f[6], out q)) { if (q == 0) Fix = 0; else { LastFixUtc = DateTime.UtcNow; if (Fix < 2) Fix = 2; } }
                if (int.TryParse(f[7], out n)) Sats = n;
                DateTime t;
                if (q > 0 && lastDate != DateTime.MinValue && Time(lastDate, f[1], out t)) Sample(t, arrival);
            }
            else if (type == "GSA" && f.Length > 2)
            {
                int mode; if (int.TryParse(f[2], out mode)) Fix = mode >= 2 ? mode : 0;
            }
        }

        static bool ParseDate(string ddmmyy, out DateTime d)
        {
            d = DateTime.MinValue;
            if (ddmmyy == null || ddmmyy.Length != 6) return false;
            try { d = new DateTime(2000 + int.Parse(ddmmyy.Substring(4, 2)), int.Parse(ddmmyy.Substring(2, 2)), int.Parse(ddmmyy.Substring(0, 2)), 0, 0, 0, DateTimeKind.Utc); return true; }
            catch { return false; }
        }

        static bool Time(DateTime date, string hhmmss, out DateTime t)
        {
            t = DateTime.MinValue;
            if (hhmmss == null || hhmmss.Length < 6) return false;
            int h, m; double s;
            if (!int.TryParse(hhmmss.Substring(0, 2), out h) || !int.TryParse(hhmmss.Substring(2, 2), out m) ||
                !double.TryParse(hhmmss.Substring(4), NumberStyles.Float, CultureInfo.InvariantCulture, out s)) return false;
            t = date.AddHours(h).AddMinutes(m).AddMilliseconds(Math.Round(s * 1000));
            return true;
        }

        // ---- gpsd JSON
        public void Gpsd(string line, DateTime arrival)
        {
            Dictionary<string, object> d;
            try { d = U.Json.Deserialize<Dictionary<string, object>>(line); } catch { return; }
            if (d == null) return;
            LastDataUtc = DateTime.UtcNow;
            string cls = U.S(d, "class");
            if (cls == "TPV")
            {
                int mode = (int)U.L(d, "mode");
                Fix = mode >= 2 ? mode : 0;
                DateTimeOffset t;
                if (mode >= 2 && DateTimeOffset.TryParse(U.S(d, "time") ?? "", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out t)) { LastFixUtc = DateTime.UtcNow; Sample(t.UtcDateTime, arrival); }
            }
            else if (cls == "SKY")
            {
                if (d.ContainsKey("uSat")) Sats = (int)U.L(d, "uSat");
                else Sats = U.A(d, "satellites").Count(o => U.B(o as Dictionary<string, object>, "used"));
            }
            else if ((cls == "PPS" || cls == "TOFF") && d.ContainsKey("real_sec"))
            {
                // real: the GPS time of the pulse; clock: gpsd's (this computer's) clock at the pulse
                double real = U.L(d, "real_sec") * 1000.0 + U.L(d, "real_nsec") / 1e6, clock = U.L(d, "clock_sec") * 1000.0 + U.L(d, "clock_nsec") / 1e6;
                PreciseSample((long)Math.Round(real - clock));
            }
        }

        // ---- the reader thread
        public void Run(Func<bool> running, string source, int baud)
        {
            Source = source;
            string s = source.Trim();
            bool gpsd = s.StartsWith("gpsd", StringComparison.OrdinalIgnoreCase);
            bool tcp = gpsd || s.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase);
            Kind = gpsd ? "gpsd" : tcp ? "nmea-tcp" : "nmea-serial";
            string wasText = null;
            while (running())
            {
                try
                {
                    if (tcp)
                    {
                        string rest = gpsd ? s.Substring(4).TrimStart(':') : s.Substring(4);
                        string host = gpsd ? "127.0.0.1" : null; int port = gpsd ? 2947 : 0;
                        if (rest.Length > 0)
                        {
                            int c = rest.LastIndexOf(':');
                            if (c > 0) { host = rest.Substring(0, c); int.TryParse(rest.Substring(c + 1), out port); } else if (gpsd) host = rest;
                        }
                        if (host == null || port <= 0) { Error = "use tcp:<host>:<port>"; Thread.Sleep(10000); continue; }
                        using (var c = new TcpClient())
                        {
                            if (!c.ConnectAsync(host, port).Wait(5000)) throw new IOException("no answer at " + host + ":" + port);
                            var ns = c.GetStream();
                            ns.ReadTimeout = 10000;
                            if (gpsd) { var w = Encoding.ASCII.GetBytes("?WATCH={\"enable\":true,\"json\":true,\"pps\":true};\n"); ns.Write(w, 0, w.Length); }
                            Connected = true; Error = "";
                            Log("gps: connected to " + source);
                            using (var r = new StreamReader(ns, Encoding.ASCII))
                            {
                                string line;
                                while (running() && (line = r.ReadLine()) != null)
                                {
                                    if (gpsd) Gpsd(line, DateTime.UtcNow); else Nmea(line, DateTime.UtcNow);
                                    wasText = Report(wasText);
                                }
                            }
                        }
                    }
                    else
                    {
                        string port = s.StartsWith("serial:", StringComparison.OrdinalIgnoreCase) ? s.Substring(7) : s;
                        int b = baud;
                        // "serial:/dev/ttyACM0:4800" or "COM3:4800"
                        int c = port.LastIndexOf(':');
                        if (c > 0 && int.TryParse(port.Substring(c + 1), out int pb) && pb >= 1200) { b = pb; port = port.Substring(0, c); }
                        using (var sp = new SerialPort(port, b) { ReadTimeout = 10000, NewLine = "\n" })
                        {
                            sp.Open();
                            Connected = true; Error = "";
                            Log("gps: reading " + port + " at " + b + " baud");
                            while (running())
                            {
                                string line = sp.ReadLine();
                                Nmea(line, DateTime.UtcNow);
                                wasText = Report(wasText);
                            }
                        }
                    }
                    Connected = false;
                }
                catch (Exception e)
                {
                    if (Connected || Error != e.Message) Log("gps: " + source + ": " + e.Message);
                    Connected = false; Error = e.Message;
                }
                for (int i = 0; i < 5 && running(); i++) Thread.Sleep(1000);
            }
        }

        // log fix changes (not every second)
        string Report(string was)
        {
            string now = HasFix ? "fix" : Live ? "no fix" : "no data";
            if (now != was) Log("gps: " + Text());
            return now;
        }
    }

    public partial class NvrServer
    {
        public readonly GpsReader GpsState = new GpsReader();

        void StartGps()
        {
            string src = U.S(Cfg, "gps");
            if (string.IsNullOrWhiteSpace(src)) return;
            GpsState.Log = Log;
            int baud = (int)U.L(Cfg, "gpsBaud", 9600);
            new Thread(() => GpsState.Run(() => running, src, baud)) { IsBackground = true, Name = "gps" }.Start();
        }

        // The time source line, when GPS has a fix and agrees with the host clock; else null.
        public string GpsTimeSource()
        {
            var g = GpsState;
            if (g.Source == null || !g.HasFix || Math.Abs(g.OffsetMs) > U.L(Cfg, "gpsMaxOffsetMs", 1000)) return null;
            return "GPS (" + g.Text() + ")";
        }

        Dictionary<string, object> GpsSummary()
        {
            var g = GpsState;
            if (g.Source == null) return null;
            bool ok = GpsTimeSource() != null;
            return new Dictionary<string, object> {
                { "source", g.Source }, { "kind", g.Kind }, { "connected", g.Connected }, { "fix", g.HasFix ? g.Fix : 0 }, { "sats", g.Sats }, { "offsetMs", g.HasFix ? (object)g.OffsetMs : null },
                { "precise", g.Precise }, { "ok", ok }, { "text", g.Text() },
                { "warning", g.HasFix && !ok ? "The computer's clock is " + Math.Abs(g.OffsetMs) / 1000.0 + " s " + (g.OffsetMs > 0 ? "behind" : "ahead of") + " GPS time: set it (see docs/nvr.md, GPS time)." : null } };
        }

        Dictionary<string, object> GpsApi()
        {
            var d = GpsSummary();
            return new Dictionary<string, object> { { "ok", true }, { "gps", d }, { "hostUtc", Crypto.NowMs() }, { "configured", d != null } };
        }
    }
}
