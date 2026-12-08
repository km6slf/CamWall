// CamWall.Core - ONVIF SOAP with WS-Security, and reading and setting a camera's clock over ONVIF
// (GetSystemDateAndTime / SetSystemDateAndTime). CamWall and CamWall NVR both keep camera clocks (CamWall until an
// NVR is paired and reachable, then the NVR as clock keeper), so they share this one implementation.
//
// The WS-Security timestamp must be in the CAMERA's time: cameras refuse logins whose "Created" is far from their own
// clock, which is exactly the case for a camera that is months off. Callers pass it in (their clock plus the last
// known camera offset).
using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace CamWall
{
    // One reading of a camera clock.
    public class ClockReading
    {
        public bool Ok;
        public long OffsetMs, RttMs;             // camera UTC minus the reader's UTC; the request's round trip
        public string Method, Tz, Mode, Error;   // Method: "onvif", "onvif-local", ...; Mode: the camera's DateTimeType ("Manual", "NTP")
        public bool Dst;
    }

    // A SOAP answer: HTTP status (0 when nothing answered), the body, and a transport error.
    public class SoapReply
    {
        public int Status;
        public string Text = "", Error;
    }

    // Sends one SOAP body to the camera, with (login = true) or without its login.
    public delegate SoapReply SoapCall(string inner, bool login);

    public static class Onvif
    {
        public const string DevNs = "http://www.onvif.org/ver10/device/wsdl", MediaNs = "http://www.onvif.org/ver10/media/wsdl",
                            SchemaNs = "http://www.onvif.org/ver10/schema";

        public static string XmlEsc(string s) { return System.Security.SecurityElement.Escape(s ?? ""); }

        public static string Rx(string text, string pattern)
        {
            var m = Regex.Match(text ?? "", pattern, RegexOptions.Singleline);
            return m.Success ? m.Groups[1].Value.Trim() : null;
        }

        public static string XmlText(string xml, string tag)
        {
            string v = Rx(xml, @"<(?:\w+:)?" + tag + @">([^<]*)<");
            return string.IsNullOrEmpty(v) ? null : WebUtility.HtmlDecode(v);
        }

        // The video source token of one media profile (GetProfiles, Media1 or Media2): profiles with the same source are
        // one physical camera. A multi-channel device (NVR, hub) has one source per channel.
        public static string VideoSourceToken(string profileXml)
        {
            string vsc = Rx(profileXml, @"(<(?:\w+:)?VideoSource(?:Configuration)?\b.*?</(?:\w+:)?VideoSource(?:Configuration)?>)");
            if (vsc == null) return null;
            string t = Rx(vsc, @"<(?:\w+:)?SourceToken>([^<]+)<");
            return string.IsNullOrEmpty(t) ? null : WebUtility.HtmlDecode(t);
        }

        // WS-Security UsernameToken with a password digest, timestamped createdUtc (the camera's time).
        public static string Wsse(string user, string pass, DateTime createdUtc)
        {
            var nonce = RandomNumberGenerator.GetBytes(16);
            string created = createdUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
            byte[] cb = Encoding.UTF8.GetBytes(created + (pass ?? ""));
            var all = new byte[nonce.Length + cb.Length];
            Buffer.BlockCopy(nonce, 0, all, 0, nonce.Length);
            Buffer.BlockCopy(cb, 0, all, nonce.Length, cb.Length);
            string digest = Convert.ToBase64String(SHA1.HashData(all));
            return "<s:Header><Security s:mustUnderstand=\"1\" xmlns=\"http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd\"><UsernameToken>" +
                   "<Username>" + XmlEsc(user) + "</Username>" +
                   "<Password Type=\"http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-username-token-profile-1.0#PasswordDigest\">" + digest + "</Password>" +
                   "<Nonce EncodingType=\"http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-soap-message-security-1.0#Base64Binary\">" + Convert.ToBase64String(nonce) + "</Nonce>" +
                   "<Created xmlns=\"http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd\">" + created + "</Created>" +
                   "</UsernameToken></Security></s:Header>";
        }

        // The SOAP 1.2 envelope, with WS-Security when a user is given.
        public static string Envelope(string inner, string user, string pass, DateTime createdUtc)
        {
            bool auth = !string.IsNullOrEmpty(user);
            return "<?xml version=\"1.0\" encoding=\"UTF-8\"?><s:Envelope xmlns:s=\"http://www.w3.org/2003/05/soap-envelope\">" +
                   (auth ? Wsse(user, pass ?? "", createdUtc) : "") + "<s:Body>" + inner + "</s:Body></s:Envelope>";
        }

        // POST one SOAP body. The login also goes as HTTP Digest/Basic credentials (some cameras want that instead).
        public static SoapReply Soap(string url, string inner, string user, string pass, DateTime createdUtc, int timeoutMs)
        {
            var r = new SoapReply();
            bool auth = !string.IsNullOrEmpty(user);
            try
            {
                var h = new HttpClientHandler { UseProxy = false, ServerCertificateCustomValidationCallback = delegate { return true; } };
                if (auth) { h.Credentials = new NetworkCredential(user, pass ?? ""); h.PreAuthenticate = true; }
                using (var c = new HttpClient(h) { Timeout = TimeSpan.FromMilliseconds(timeoutMs) })
                using (var content = new StringContent(Envelope(inner, user, pass, createdUtc), Encoding.UTF8, "application/soap+xml"))
                using (var resp = c.PostAsync(url, content).GetAwaiter().GetResult())
                {
                    r.Status = (int)resp.StatusCode;
                    r.Text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
                    if (r.Status != 200) r.Error = "HTTP " + r.Status;
                }
            }
            catch (Exception e) { r.Status = 0; r.Error = e is OperationCanceledException ?"timed out" : (e.InnerException ?? e).Message; }
            return r;
        }

        // A short reason for a failed call: the SOAP fault text, else the transport error.
        public static string Fault(SoapReply r)
        {
            string why = Rx(r.Text, @"<(?:\w+:)?Text[^>]*>([^<]+)<") ?? Rx(r.Text, @"<(?:\w+:)?Reason>\s*([^<]+)<");
            return why != null ? WebUtility.HtmlDecode(why) : (r.Error ?? "HTTP " + r.Status);
        }

        // ------------------------------------------------------------ the camera clock
        // GetSystemDateAndTime, first without a login (most cameras answer it openly), then with it. Offsets are
        // measured against now() at the middle of the round trip; the camera reports whole seconds, so its time is
        // taken as the middle of that second.
        public static ClockReading ReadClock(SoapCall soap, Func<DateTime> now)
        {
            var res = new ClockReading { Method = "onvif" };
            const string body = "<GetSystemDateAndTime xmlns=\"" + DevNs + "\"/>";
            DateTime t0 = now();
            var r = soap(body, false);
            DateTime t1 = now();
            if (!r.Text.Contains("DateTime"))
            {
                t0 = now(); r = soap(body, true); t1 = now();   // a few cameras want a login even for this
            }
            if (!r.Text.Contains("DateTime")) { res.Error = r.Status == 0 ? (r.Error ?? "no answer") : Fault(r); return res; }
            string x = r.Text;
            res.Mode = XmlText(x, "DateTimeType");
            res.Dst = (XmlText(x, "DaylightSavings") ?? "") == "true";
            res.Tz = XmlText(x, "TZ");
            DateTime cam;
            string utc = Rx(x, @"<(?:\w+:)?UTCDateTime>(.*?)</(?:\w+:)?UTCDateTime>");
            if (utc == null || !ParseDateTime(utc, out cam))
            {
                string local = Rx(x, @"<(?:\w+:)?LocalDateTime>(.*?)</(?:\w+:)?LocalDateTime>");
                double tzHours;
                if (local == null || !ParseDateTime(local, out cam) || !PosixTzHours(res.Tz, res.Dst, out tzHours))
                { res.Error = "the camera didn't report its time in a form CamWall understands"; return res; }
                cam = cam.AddHours(tzHours);
                res.Method = "onvif-local";
            }
            Finish(res, cam.AddMilliseconds(500), t0, t1);
            return res;
        }

        public static void Finish(ClockReading res, DateTime camUtc, DateTime t0, DateTime t1)
        {
            res.RttMs = (long)(t1 - t0).TotalMilliseconds;
            DateTime mid = t0.AddMilliseconds(res.RttMs / 2.0);
            res.OffsetMs = (long)Math.Round((camUtc - mid).TotalMilliseconds);
            res.Ok = true;
        }

        // SetSystemDateAndTime: manual mode, UTC, keeping the camera's time zone and DST flag. Returns null or the
        // camera's reason. soap is called with the login.
        public static string SetClock(SoapCall soap, ClockReading before, Func<DateTime> now)
        {
            string tz = before.Tz != null ? "<TimeZone><TZ xmlns=\"" + SchemaNs + "\">" + XmlEsc(before.Tz) + "</TZ></TimeZone>" : "";
            string dst = "<DaylightSavings>" + (before.Dst ? "true" : "false") + "</DaylightSavings>";
            DateTime t = AlignToSecond(before.RttMs, now);
            var r = soap("<SetSystemDateAndTime xmlns=\"" + DevNs + "\"><DateTimeType>Manual</DateTimeType>" + dst + tz +
                         "<UTCDateTime>" + DateTimeXml(t) + "</UTCDateTime></SetSystemDateAndTime>", true);
            return r.Status == 200 ? null : Fault(r);
        }

        public static bool ParseDateTime(string block, out DateTime t)
        {
            t = DateTime.MinValue;
            int y, mo, d, h, mi, s;
            if (!int.TryParse(Rx(block, @"<(?:\w+:)?Year>\s*(\d+)") ?? "", out y) || !int.TryParse(Rx(block, @"<(?:\w+:)?Month>\s*(\d+)") ?? "", out mo) ||
                !int.TryParse(Rx(block, @"<(?:\w+:)?Day>\s*(\d+)") ?? "", out d) || !int.TryParse(Rx(block, @"<(?:\w+:)?Hour>\s*(\d+)") ?? "", out h) ||
                !int.TryParse(Rx(block, @"<(?:\w+:)?Minute>\s*(\d+)") ?? "", out mi) || !int.TryParse(Rx(block, @"<(?:\w+:)?Second>\s*(\d+)") ?? "", out s)) return false;
            try { t = new DateTime(y, mo, d, h, mi, Math.Min(s, 59), DateTimeKind.Utc); return true; }
            catch { return false; }
        }

        // POSIX TZ ("CST6CDT,M3.2.0,M11.1.0", "CST-8", "<+08>-8"): hours to add to local time to get UTC.
        public static bool PosixTzHours(string tz, bool dst, out double hours)
        {
            hours = 0;
            var m = Regex.Match(tz ?? "", @"^\s*(?:<[^>]+>|[A-Za-z]{3,})([+-]?\d{1,2})(?::(\d{2}))?(?::\d{2})?(\S*)");
            if (!m.Success) return false;
            int h = Math.Abs(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
            int mins = m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            hours = (m.Groups[1].Value.StartsWith("-") ? -1 : 1) * (h + mins / 60.0);
            if (dst && Regex.IsMatch(m.Groups[3].Value, "^(?:<[^>]+>|[A-Za-z]{3,})")) hours -= 1;
            return true;
        }

        public static string DateTimeXml(DateTime t)
        {
            return "<Time xmlns=\"" + SchemaNs + "\"><Hour>" + t.Hour + "</Hour><Minute>" + t.Minute + "</Minute><Second>" + t.Second + "</Second></Time>" +
                   "<Date xmlns=\"" + SchemaNs + "\"><Year>" + t.Year + "</Year><Month>" + t.Month + "</Month><Day>" + t.Day + "</Day></Date>";
        }

        // Wait until the moment the request will reach the camera is near the start of a second, so setting whole
        // seconds is accurate to about a tenth of a second.
        public static DateTime AlignToSecond(long rttMs, Func<DateTime> now)
        {
            long half = Math.Max(0, rttMs / 2);
            DateTime target = now().AddMilliseconds(half);
            if (target.Millisecond > 50) Thread.Sleep(1000 - target.Millisecond + 10);
            target = now().AddMilliseconds(half);
            return new DateTime(target.Ticks - target.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        }
    }
}
