// CamWall NVR - full-quality clips from the cameras' SD cards, for Medium and High events (the spec's "Fetching
// full-quality clips"), and the preflight's "SD card present, free space, recording on" check.
//
// Fetching: every event marked Medium or High on a camera whose main stream the NVR didn't record gets a fetch row.
// When the camera is quiet (no new event on it for sdFetch.quietSeconds, the event over for delaySeconds, and inside
// sdFetch.quietHours if set) the NVR asks the camera for the span (pre/post seconds around the event) in this order:
//   1. ONVIF Profile G: GetServices -> search: FindRecordings / GetRecordingSearchResults (a recording covering the
//      span) -> replay: GetReplayUri, then RTSP replay with "Require: onvif-replay", "Range: clock=<start>Z-<end>Z" and
//      "Rate-Control: no" (as fast as the cap allows);
//   2. Hikvision ISAPI: /ISAPI/ContentMgmt/search for the playback URI (rtsp .../Streaming/tracks/101?starttime=...);
//   3. Dahua/Amcrest: rtsp .../cam/playback?channel=1&starttime=YYYY_MM_DD_HH_MM_SS&endtime=...
// Camera times are the NVR's plus the camera's clock offset (vendor URLs in the camera's local time). The replay goes
// through a small RTSP proxy on loopback (RtspReplayProxy) that adds the ONVIF headers and the camera's login, and caps
// the rate to the camera's "sdFetchKbps" (config cameras.<id>.sdFetchKbps, else sdFetch.kbps, default 4000 kbit/s),
// so a fetch never fills an RF link. ffmpeg copies it into main-stream segments (source 'sd-fetch'), kept at full
// quality (not re-encoded by the archive job unless sdFetch.archive is true).
//
// Preflight: Profile G's GetRecordingSummary and search results say whether the card is recording (a recording whose
// status is "Recording", or footage in the last 15 minutes); Hikvision's /ISAPI/ContentMgmt/Storage and Dahua's
// storageDevice.cgi add the card's state and free space. A camera that answers none of these stays a manual check.
//
// API: GET /api/sd-fetch?camera=  (view recordings) | POST /api/sd-fetch {camera, from, to} (manage deployments) |
//      POST /api/sd-fetch/{id}/retry | GET /api/sd-fetch/check?camera=  (the SD check now)
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace CamWall.Nvr
{
    public partial class NvrServer
    {
        Dictionary<string, object> SdCfg { get { return U.O(Cfg, "sdFetch") ?? new Dictionary<string, object>(); } }
        public string SdFetchStatus = "idle";

        void StartSdFetch()
        {
            if (!U.B(SdCfg, "enabled", true)) { SdFetchStatus = "off (sdFetch.enabled is false)"; return; }
            new Thread(() =>
            {
                for (int i = 0; i < 15 && running; i++) Thread.Sleep(1000);
                while (running)
                {
                    try { QueueFetches(); RunFetches(); } catch (Exception e) { Log("sd fetch: " + e.Message); }
                    for (int i = 0; i < 20 && running; i++) Thread.Sleep(1000);
                }
            }) { IsBackground = true, Name = "sd-fetch" }.Start();
        }

        // new Medium and High events on cameras whose main stream the NVR doesn't have for that time
        void QueueFetches()
        {
            var c = SdCfg;
            long now = Crypto.NowMs(), pre = 1000 * U.L(c, "preSeconds", 10), post = 1000 * U.L(c, "postSeconds", 10), max = 1000 * U.L(c, "maxSeconds", 600);
            foreach (var e in Db.Query("SELECT id, camera_id, start_utc, end_utc FROM events WHERE LOWER(COALESCE(severity,'')) IN ('medium','high') AND COALESCE(review_state,'New')<>'Dismissed' " +
                                       "AND start_utc>@p0 AND id NOT IN (SELECT event_id FROM sd_fetches WHERE event_id IS NOT NULL) ORDER BY id LIMIT 100", now - (long)(U.D(c, "maxAgeHours", 48) * 3600000)))
            {
                string cam = U.S(e, "camera_id");
                long a = U.L(e, "start_utc") - pre, b = Math.Max(U.L(e, "end_utc", U.L(e, "start_utc")), U.L(e, "start_utc")) + post;
                if (b - a > max) b = a + max;
                string state = "queued", note = null;
                var cd = Camera(cam);
                long have = Db.Long("SELECT COALESCE(SUM(MIN(end_utc,@p2)-MAX(start_utc,@p1)),0) FROM segments WHERE camera_id=@p0 AND stream='Main' AND end_utc>@p1 AND start_utc<@p2", cam, a, b);
                if (have >= (b - a) * 9 / 10) { state = "not needed"; note = "the NVR has the main stream for this time"; }
                else if (cd == null) { state = "skipped"; note = "not in CamWall's camera list"; }
                else if (CameraHost(cd) == null) { state = "skipped"; note = "no camera address"; }
                Db.Exec("INSERT OR IGNORE INTO sd_fetches(event_id,camera_id,start_utc,end_utc,state,error,created_utc,next_utc) VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p6)",
                        U.L(e, "id"), cam, a, b, state, note, now);
            }
        }

        bool Quiet(string cam, Dictionary<string, object> f, out string why)
        {
            var c = SdCfg;
            long now = Crypto.NowMs();
            why = null;
            if (now < U.L(f, "end_utc") + 1000 * U.L(c, "delaySeconds", 60)) { why = "waiting for the event to end"; return false; }
            long recent = Db.Long("SELECT COUNT(*) FROM events WHERE camera_id=@p0 AND start_utc>@p1", cam, now - 1000 * U.L(c, "quietSeconds", 120));
            if (recent > 0) { why = "waiting for a quiet period on this camera"; return false; }
            string hours = U.S(c, "quietHours");   // "22:00-06:00", local time
            if (!string.IsNullOrEmpty(hours))
            {
                var m = Regex.Match(hours, @"^(\d{1,2}):(\d{2})\s*-\s*(\d{1,2}):(\d{2})$");
                if (m.Success)
                {
                    var t = DateTime.Now.TimeOfDay;
                    var a = new TimeSpan(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), 0); var b = new TimeSpan(int.Parse(m.Groups[3].Value), int.Parse(m.Groups[4].Value), 0);
                    bool inside = a <= b ? t >= a && t < b : t >= a || t < b;
                    if (!inside) { why = "waiting for the quiet hours " + hours; return false; }
                }
            }
            return true;
        }

        void RunFetches()
        {
            long now = Crypto.NowMs();
            int n = Db.Query("SELECT id FROM sd_fetches WHERE state='queued'").Count;
            if (n == 0) { SdFetchStatus = "idle"; return; }
            foreach (var f in Db.Query("SELECT * FROM sd_fetches WHERE state='queued' AND COALESCE(next_utc,0)<=@p0 ORDER BY id LIMIT 10", now))
            {
                if (!running) return;
                string cam = U.S(f, "camera_id"), why;
                if (!Quiet(cam, f, out why)) { Db.Exec("UPDATE sd_fetches SET error=@p1 WHERE id=@p0", U.L(f, "id"), why); continue; }
                SdFetchStatus = "fetching " + CamName(cam) + " " + U.Iso(U.L(f, "start_utc"));
                FetchOne(f);
            }
            SdFetchStatus = n + " waiting";
        }

        void FetchOne(Dictionary<string, object> f)
        {
            long id = U.L(f, "id");
            string cam = U.S(f, "camera_id");
            int attempts = (int)U.L(f, "attempts") + 1;
            Db.Exec("UPDATE sd_fetches SET state='fetching', attempts=@p1, error=NULL WHERE id=@p0", id, attempts);
            string method, err; long bytes; int segs; string uri;
            try { err = Fetch(cam, U.L(f, "start_utc"), U.L(f, "end_utc"), id, out method, out uri, out bytes, out segs); }
            catch (Exception e) { err = e.Message; method = null; uri = null; bytes = 0; segs = 0; }
            if (err == null)
            {
                Db.Exec("UPDATE sd_fetches SET state='done', method=@p1, uri=@p2, bytes=@p3, segments=@p4, done_utc=@p5, error=NULL WHERE id=@p0", id, method, uri, bytes, segs, Crypto.NowMs());
                Db.Audit("system", "sdfetch.done", new Dictionary<string, object> { { "fetch", id }, { "camera", cam }, { "method", method }, { "segments", segs }, { "bytes", bytes } });
                Log("sd fetch " + id + ": " + CamName(cam) + ": " + segs + " piece(s), " + bytes / 1024 + " KB over " + method);
                return;
            }
            bool last = attempts >= (int)U.L(SdCfg, "attempts", 5);
            Db.Exec("UPDATE sd_fetches SET state=@p1, method=@p2, error=@p3, next_utc=@p4 WHERE id=@p0", id, last ? "failed" : "queued", method, err, Crypto.NowMs() + 300000L * (1L << Math.Min(attempts, 6)));
            Log("sd fetch " + id + ": " + CamName(cam) + ": " + err + (last ? " (giving up)" : " (will try again)"));
        }

        // ---------------------------------------------------------------- the camera's addresses and clock
        static string CameraHost(Dictionary<string, object> c)
        {
            Uri u;
            string dev = U.S(c, "deviceUrl") ?? U.S(c, "onvif");
            if (!string.IsNullOrEmpty(dev) && Uri.TryCreate(dev, UriKind.Absolute, out u)) return u.Host;
            if (!string.IsNullOrEmpty(U.S(c, "ip"))) return U.S(c, "ip");
            foreach (var o in U.A(c, "streams")) if (Uri.TryCreate(U.S(o as Dictionary<string, object>, "rtsp") ?? "", UriKind.Absolute, out u)) return u.Host;
            return null;
        }
        static string DeviceUrl(Dictionary<string, object> c)
        {
            string url = U.S(c, "deviceUrl") ?? U.S(c, "onvif");
            if (string.IsNullOrEmpty(url) && CameraHost(c) != null) url = "http://" + CameraHost(c) + "/onvif/device_service";
            return url;
        }
        long CamOffsetAt(string cam, long nvrUtc)
        {
            var r = Db.Row("SELECT offset_ms FROM clock_offsets WHERE camera_id=@p0 ORDER BY ABS(measured_utc-@p1) LIMIT 1", cam, nvrUtc);
            return r == null ? 0 : U.L(r, "offset_ms");
        }
        static string Vendor(Dictionary<string, object> c)
        {
            string v = ((U.S(c, "make") ?? "") + " " + (U.S(c, "manufacturer") ?? "") + " " + (U.S(c, "vendor") ?? "") + " " + (U.S(c, "model") ?? "") + " " + (U.S(c, "source") ?? "")).ToLowerInvariant();
            if (v.Contains("hik") || v.Contains("annke") || v.Contains("ezviz")) return "hikvision";
            if (v.Contains("dahua") || v.Contains("amcrest") || v.Contains("lorex")) return "dahua";
            return null;
        }

        // ---------------------------------------------------------------- fetching one span
        string Fetch(string cam, long from, long to, long fetchId, out string method, out string uri, out long bytes, out int segs)
        {
            method = null; uri = null; bytes = 0; segs = 0;
            var c = Camera(cam);
            if (c == null) return "the camera is no longer in CamWall's list";
            string user = U.S(c, "user"), pass = U.S(c, "pass");
            long off = CamOffsetAt(cam, from);
            DateTime camFrom = DateTimeOffset.FromUnixTimeMilliseconds(from + off).UtcDateTime, camTo = DateTimeOffset.FromUnixTimeMilliseconds(to + off).UtcDateTime;
            var headers = new List<string>();
            var errs = new List<string>();
            string vendor = Vendor(c);

            // 1. ONVIF Profile G
            string pg = ProfileG.ReplayUri(DeviceUrl(c), user, pass, off, camFrom, camTo, out string pgErr);
            if (pg != null)
            {
                method = "onvif-profile-g"; uri = pg;
                headers.Add("Require: onvif-replay");
                headers.Add("Range: clock=" + camFrom.ToString("yyyyMMdd'T'HHmmss'Z'", U.Inv) + "-" + camTo.ToString("yyyyMMdd'T'HHmmss'Z'", U.Inv));
                headers.Add("Rate-Control: no");
            }
            else errs.Add("ONVIF Profile G: " + pgErr);
            // 2./3. vendor playback URLs (camera-local time)
            if (uri == null && vendor != "dahua")
            {
                string hk = Hikvision.PlaybackUri(CameraHost(c), user, pass, CamLocal(cam, camFrom), CamLocal(cam, camTo), out string hkErr);
                if (hk != null) { method = "hikvision-isapi"; uri = hk; } else errs.Add("Hikvision ISAPI: " + hkErr);
            }
            if (uri == null && vendor != "hikvision")
            {
                string dh = Dahua.PlaybackUri(CameraHost(c), user, pass, CamLocal(cam, camFrom), CamLocal(cam, camTo), out string dhErr);
                if (dh != null) { method = "dahua"; uri = dh; } else errs.Add("Dahua: " + dhErr);
            }
            if (uri == null) return string.Join("; ", errs);

            int kbps = (int)U.L(CamCfg(cam), "sdFetchKbps", U.L(c, "sdFetchKbps", U.L(SdCfg, "kbps", 4000)));
            string work = Path.Combine(CacheDir, "sd-fetch", fetchId.ToString(CultureInfo.InvariantCulture));
            try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch { }
            Directory.CreateDirectory(work);
            try
            {
                using (var proxy = new RtspReplayProxy(new Uri(uri), user, pass, headers, kbps, Log))
                {
                    double dur = (to - from) / 1000.0;
                    string frag = "+frag_keyframe+empty_moov+default_base_moof";
                    var r = Ff.Run(Ff.Ffmpeg, "-hide_banner -loglevel error -nostdin -rtsp_transport tcp -timeout 15000000 -i " + Ff.Q(proxy.LocalUrl) + " -t " + dur.ToString("0.###", U.Inv) +
                                   " -map 0:v:0 -an -c:v copy -f segment -segment_time " + SegmentSeconds + " -segment_format mp4 -segment_format_options movflags=" + frag +
                                   " -reset_timestamps 1 -segment_list list.csv -segment_list_type csv -y part_%05d.mp4", (int)Math.Max(90000, dur * 4000 + 60000), false, work);
                    bytes = proxy.BytesIn;
                    string list = Path.Combine(work, "list.csv");
                    if (!File.Exists(list)) return method + ": nothing came back (" + (proxy.Error ?? Ff.LastLine(r.Err)) + ")";
                    foreach (var line in File.ReadAllLines(list))
                    {
                        var parts = line.Split(',');
                        double s0, e0;
                        if (parts.Length < 3 || !double.TryParse(parts[1], NumberStyles.Float, U.Inv, out s0) || !double.TryParse(parts[2], NumberStyles.Float, U.Inv, out e0) || e0 <= s0) continue;
                        string pf = Path.Combine(work, parts[0].Trim('"'));
                        if (!File.Exists(pf)) continue;
                        long a = from + (long)Math.Round(s0 * 1000), b = from + (long)Math.Round(e0 * 1000);
                        long overlap = Db.Long("SELECT COALESCE(SUM(MIN(end_utc,@p2)-MAX(start_utc,@p1)),0) FROM segments WHERE camera_id=@p0 AND stream='Main' AND end_utc>@p1 AND start_utc<@p2", cam, a, b);
                        if (overlap * 2 > b - a) continue;
                        if (IndexFetched(pf, cam, a, b)) segs++;
                    }
                    if (segs == 0) return method + ": no usable footage came back (" + (proxy.Error ?? Ff.LastLine(r.Err)) + ")";
                    uri = Regex.Replace(uri, @"//[^/@]*@", "//");   // never store a login
                    return null;
                }
            }
            finally { try { Directory.Delete(work, true); } catch { } }
        }

        DateTime CamLocal(string cam, DateTime camUtc)
        {
            string tz = U.S(Db.Row("SELECT tz FROM clock_offsets WHERE camera_id=@p0 AND tz IS NOT NULL AND tz<>'' ORDER BY measured_utc DESC LIMIT 1", cam), "tz") ?? U.S(Camera(cam), "tz");
            var p = PosixTz.Parse(tz ?? "");
            if (p != null) { var l = camUtc + p.Std; return camUtc + p.OffsetAtLocal(l); }
            var f = ZoneFunc(tz);
            if (f == null) return camUtc.ToLocalTime();
            var z = U.Zone(tz);
            return TimeZoneInfo.ConvertTimeFromUtc(camUtc, z);
        }

        bool IndexFetched(string tmp, string cam, long a, long b)
        {
            try
            {
                var t = DateTimeOffset.FromUnixTimeMilliseconds(a).UtcDateTime;
                string dir = Path.Combine(RecDir, U.SafeName(cam), t.ToString("yyyy-MM-dd", U.Inv), t.ToString("HH", U.Inv));
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, a + "-sdfetch.mp4");
                if (File.Exists(path)) path = Path.Combine(dir, a + "-sdfetch-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".mp4");
                File.Move(tmp, path);
                long initBytes; int frags; string mime;
                Mp4.Inspect(path, out initBytes, out frags, out mime);
                double d; string codec; int w, h; long fr;
                Ff.Probe(path, false, out d, out codec, out w, out h, out fr);
                long bytes = new FileInfo(path).Length;
                Db.Insert("INSERT INTO segments(camera_id,stream,start_utc,end_utc,path,bytes,codec,mime,width,height,keyframes,init_bytes,source,encoder,bitrate,transcoded) " +
                          "VALUES(@p0,'Main',@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8,@p9,@p10,'sd-fetch','copy',@p11,@p12)",
                          cam, a, b, RelPath(path), bytes, Mp4.CodecName(mime) ?? codec, mime, w, h, frags, initBytes, bytes * 8000 / Math.Max(1, b - a), U.B(SdCfg, "archive", false) ? 0 : 2);
                return true;
            }
            catch (Exception e) { Log("sd fetch: index " + tmp + ": " + e.Message); return false; }
        }

        // ---------------------------------------------------------------- preflight: SD card checks
        readonly ConcurrentDictionary<string, Tuple<DateTime, string, string>> sdChecks = new ConcurrentDictionary<string, Tuple<DateTime, string, string>>(StringComparer.OrdinalIgnoreCase);

        // {state, detail} for one camera's SD card, cached for 2 minutes
        Tuple<string, string> SdCheck(string cam, bool fresh)
        {
            Tuple<DateTime, string, string> c;
            if (!fresh && sdChecks.TryGetValue(cam, out c) && (DateTime.UtcNow - c.Item1).TotalMinutes < 2) return Tuple.Create(c.Item2, c.Item3);
            string state, detail;
            var cd = Camera(cam);
            if (cd == null) { state = "manual"; detail = "not in CamWall's camera list: check the SD card by hand"; }
            else SdCheckCamera(cam, cd, out state, out detail);
            sdChecks[cam] = Tuple.Create(DateTime.UtcNow, state, detail);
            return Tuple.Create(state, detail);
        }

        void SdCheckCamera(string cam, Dictionary<string, object> c, out string state, out string detail)
        {
            string user = U.S(c, "user"), pass = U.S(c, "pass"), host = CameraHost(c), vendor = Vendor(c);
            long off = CamOffsetAt(cam, Crypto.NowMs());
            var notes = new List<string>();
            bool recording = false, answered = false, storageOk = true;
            var s = ProfileG.Summary(DeviceUrl(c), user, pass, off, out string pgErr);
            if (s != null)
            {
                answered = true;
                DateTime camNow = DateTime.UtcNow.AddMilliseconds(off);
                recording = s.Recording || (s.Latest > DateTime.MinValue && (camNow - s.Latest).TotalMinutes < 15);
                notes.Add("ONVIF Profile G: " + s.Count + " recording(s)" + (s.Earliest > DateTime.MinValue ? ", footage from " + s.Earliest.ToString("yyyy-MM-dd HH:mm", U.Inv) + " to " + s.Latest.ToString("yyyy-MM-dd HH:mm", U.Inv) + " (camera UTC)" : "") +
                          (recording ? ", recording now" : ", NOT recording now"));
            }
            bool silent = false;   // nothing answers HTTP at the camera's address: don't wait on the Dahua call as well
            if (vendor != "dahua" && host != null)
            {
                var hk = Hikvision.Storage(host, user, pass, out string hkErr);
                silent = hk == null && hkErr == "no answer";
                if (hk != null)
                {
                    answered = true; storageOk = hk.Item1;
                    notes.Add("SD card " + (hk.Item1 ? "ok" : "PROBLEM (" + hk.Item4 + ")") + ", " + (hk.Item3 / 1024.0).ToString("0.#", U.Inv) + " of " + (hk.Item2 / 1024.0).ToString("0.#", U.Inv) + " GB free (Hikvision)");
                    if (s == null) recording = Hikvision.RecentFootage(host, user, pass, CamLocal(cam, DateTime.UtcNow.AddMilliseconds(off)));
                }
            }
            if (vendor != "hikvision" && host != null && !answered && !silent)
            {
                var dh = Dahua.Storage(host, user, pass, out string dhErr);
                if (dh != null)
                {
                    answered = true; storageOk = dh.Item1;
                    notes.Add("SD card " + (dh.Item1 ? "ok" : "PROBLEM") + ", " + ((dh.Item2 - dh.Item3) / 1e9).ToString("0.#", U.Inv) + " of " + (dh.Item2 / 1e9).ToString("0.#", U.Inv) + " GB free (Dahua); recording not checked");
                }
            }
            if (!answered) { state = "manual"; detail = "The camera didn't answer ONVIF Profile G or a vendor API (" + pgErr + "): check its SD card by hand."; return; }
            state = recording && storageOk ? "ok" : (recording || storageOk) && notes.Any(n => n.Contains("recording not checked")) ? "warn" : "fail";
            detail = string.Join("; ", notes);
        }

        // the preflight item: one row for the kit, the worst camera's state
        void SdPreflight(List<Dictionary<string, object>> kit, Action<string, string, string, string> add)
        {
            if (kit.Count == 0) { add("sd", "SD cards present, free space, recording on", "manual", "No cameras in the kit."); return; }
            var res = new ConcurrentDictionary<string, Tuple<string, string>>();
            System.Threading.Tasks.Parallel.ForEach(kit, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 8 }, k => { string cam = U.S(k, "camera_id"); res[cam] = SdCheck(cam, false); });
            string[] order = { "fail", "manual", "warn", "ok" };
            string worst = res.Values.Select(v => v.Item1).OrderBy(v => Array.IndexOf(order, v)).FirstOrDefault() ?? "manual";
            add("sd", "SD cards present, free space, recording on", worst, string.Join(" | ", kit.Select(k => CamName(U.S(k, "camera_id")) + ": " + res[U.S(k, "camera_id")].Item2)));
        }

        // ---------------------------------------------------------------- API
        void SdFetchRoute(WebContext ctx, Session s, string[] seg, string method)
        {
            var qs = ctx.Request.QueryString;
            if (seg.Length > 1 && seg[1] == "check")
            {
                if (!Need(ctx, s, "view_recordings")) return;
                string cam = qs["camera"];
                var r = SdCheck(cam ?? "", true);
                S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "camera", cam }, { "state", r.Item1 }, { "detail", r.Item2 } });
                return;
            }
            if (method == "GET")
            {
                if (!Need(ctx, s, "view_recordings")) return;
                string cam = qs["camera"];
                var list = string.IsNullOrEmpty(cam) ? Db.Query("SELECT * FROM sd_fetches ORDER BY id DESC LIMIT 200") : Db.Query("SELECT * FROM sd_fetches WHERE camera_id=@p0 ORDER BY id DESC LIMIT 200", cam);
                S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "fetches", list }, { "status", SdFetchStatus } });
                return;
            }
            if (!Need(ctx, s, "manage_deployments")) return;
            if (seg.Length > 2 && seg[2] == "retry")
            {
                long id; long.TryParse(seg[1], out id);
                int n = Db.Exec("UPDATE sd_fetches SET state='queued', attempts=0, next_utc=0, error=NULL WHERE id=@p0 AND state IN ('failed','skipped','not needed','queued')", id);
                Reply(ctx, n == 0 ? "no such fetch, or it is running" : null);
                return;
            }
            var b = S.Parse(S.ReadBody(ctx));
            string c2 = U.S(b, "camera");
            long from = U.ParseUtc(U.S(b, "from"), 0), to = U.ParseUtc(U.S(b, "to"), 0);
            if (string.IsNullOrEmpty(c2) || from <= 0 || to <= from) { Reply(ctx, "camera, from and to are needed"); return; }
            if (to - from > 1000 * U.L(SdCfg, "maxSeconds", 600)) { Reply(ctx, "At most " + U.L(SdCfg, "maxSeconds", 600) + " seconds at a time."); return; }
            long fid = Db.Insert("INSERT INTO sd_fetches(event_id,camera_id,start_utc,end_utc,state,created_utc,next_utc) VALUES(NULL,@p0,@p1,@p2,'queued',@p3,0)", c2, from, to, Crypto.NowMs());
            Db.Audit(s.User, "sdfetch.request", new Dictionary<string, object> { { "fetch", fid }, { "camera", c2 }, { "from", from }, { "to", to } });
            Reply(ctx, null, new Dictionary<string, object> { { "id", fid } });
        }
    }

    // ---------------------------------------------------------------- ONVIF Profile G (search and replay)
    public static class ProfileG
    {
        public const string SearchNs = "http://www.onvif.org/ver10/search/wsdl", ReplayNs = "http://www.onvif.org/ver10/replay/wsdl";

        public class Info { public int Count; public bool Recording; public DateTime Earliest = DateTime.MinValue, Latest = DateTime.MinValue; public List<string[]> Recordings = new List<string[]>(); }   // {token, earliest, latest, status}

        static SoapReply Call(string url, string inner, string user, string pass, long off, int timeout = 8000)
        {
            var r = Onvif.Soap(url, inner, user, pass, DateTime.UtcNow.AddMilliseconds(off), timeout);
            return r;
        }

        // the search and replay service addresses
        static bool Services(string devUrl, string user, string pass, long off, out string search, out string replay, out string err)
        {
            search = replay = null; err = null;
            if (string.IsNullOrEmpty(devUrl)) { err = "no ONVIF address"; return false; }
            var r = Call(devUrl, "<GetServices xmlns=\"" + Onvif.DevNs + "\"><IncludeCapability>false</IncludeCapability></GetServices>", user, pass, off);
            if (r.Status != 200) { err = Onvif.Fault(r); return false; }
            foreach (Match m in Regex.Matches(r.Text, @"<(?:\w+:)?Service>(.*?)</(?:\w+:)?Service>", RegexOptions.Singleline))
            {
                string ns = Onvif.XmlText(m.Groups[1].Value, "Namespace"), x = Onvif.XmlText(m.Groups[1].Value, "XAddr");
                if (ns == SearchNs) search = x; else if (ns == ReplayNs) replay = x;
            }
            if (search == null) { err = "the camera has no ONVIF search service (not Profile G)"; return false; }
            return true;
        }

        static DateTime Dt(string s)
        {
            DateTime t;
            return s != null && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t) ? t : DateTime.MinValue;
        }

        static Info Find(string search, string user, string pass, long off, out string err)
        {
            err = null;
            var info = new Info();
            var sm = Call(search, "<GetRecordingSummary xmlns=\"" + SearchNs + "\"/>", user, pass, off);
            if (sm.Status == 200)
            {
                info.Earliest = Dt(Onvif.XmlText(sm.Text, "DataFrom")); info.Latest = Dt(Onvif.XmlText(sm.Text, "DataUntil"));
                int.TryParse(Onvif.XmlText(sm.Text, "NumberRecordings") ?? "0", out info.Count);
            }
            var f = Call(search, "<FindRecordings xmlns=\"" + SearchNs + "\"><Scope/><MaxMatches>20</MaxMatches><KeepAliveTime>PT10S</KeepAliveTime></FindRecordings>", user, pass, off);
            string tok = Onvif.XmlText(f.Text, "SearchToken");
            if (tok == null) { if (sm.Status == 200) return info; err = Onvif.Fault(f); return null; }
            for (int i = 0; i < 5; i++)
            {
                var g = Call(search, "<GetRecordingSearchResults xmlns=\"" + SearchNs + "\"><SearchToken>" + Onvif.XmlEsc(tok) + "</SearchToken><MinResults>1</MinResults><MaxResults>20</MaxResults><WaitTime>PT3S</WaitTime></GetRecordingSearchResults>", user, pass, off);
                if (g.Status != 200) { err = Onvif.Fault(g); break; }
                foreach (Match m in Regex.Matches(g.Text, @"<(?:\w+:)?RecordingInformation>(.*?)</(?:\w+:)?RecordingInformation>", RegexOptions.Singleline))
                {
                    string x = m.Groups[1].Value;
                    string t = Onvif.XmlText(x, "RecordingToken"), st = Onvif.XmlText(x, "RecordingStatus");
                    if (t == null || info.Recordings.Any(r => r[0] == t)) continue;
                    info.Recordings.Add(new[] { t, Onvif.XmlText(x, "EarliestRecording"), Onvif.XmlText(x, "LatestRecording"), st });
                    if (st == "Recording") info.Recording = true;
                    var e = Dt(Onvif.XmlText(x, "EarliestRecording")); var l = Dt(Onvif.XmlText(x, "LatestRecording"));
                    if (e > DateTime.MinValue && (info.Earliest == DateTime.MinValue || e < info.Earliest)) info.Earliest = e;
                    if (l > info.Latest) info.Latest = l;
                }
                if ((Onvif.XmlText(g.Text, "SearchState") ?? "Completed") == "Completed") break;
            }
            Call(search, "<EndSearch xmlns=\"" + SearchNs + "\"><SearchToken>" + Onvif.XmlEsc(tok) + "</SearchToken></EndSearch>", user, pass, off, 3000);
            if (info.Count == 0) info.Count = info.Recordings.Count;
            return info;
        }

        public static Info Summary(string devUrl, string user, string pass, long off, out string err)
        {
            string search, replay;
            if (!Services(devUrl, user, pass, off, out search, out replay, out err)) return null;
            return Find(search, user, pass, off, out err);
        }

        // the replay URI of a recording covering [from, to] (camera UTC), or null
        public static string ReplayUri(string devUrl, string user, string pass, long off, DateTime from, DateTime to, out string err)
        {
            string search, replay;
            if (!Services(devUrl, user, pass, off, out search, out replay, out err)) return null;
            if (replay == null) { err = "the camera has no ONVIF replay service"; return null; }
            var info = Find(search, user, pass, off, out err);
            if (info == null) return null;
            // a recording whose span covers the request (or overlaps it, best first); the first one if spans are unknown
            var rec = info.Recordings.OrderByDescending(r => Dt(r[1]) <= from && (Dt(r[2]) >= to || r[3] == "Recording") ? 2 : Dt(r[2]) >= from && Dt(r[1]) <= to ? 1 : 0).FirstOrDefault();
            if (rec == null) { err = "no recordings on the camera"; return null; }
            if (Dt(rec[2]) > DateTime.MinValue && Dt(rec[2]) < from && rec[3] != "Recording") { err = "the camera's recordings end before " + from.ToString("u"); return null; }
            var u = Call(replay, "<GetReplayUri xmlns=\"" + ReplayNs + "\"><StreamSetup><Stream xmlns=\"" + Onvif.SchemaNs + "\">RTP-Unicast</Stream><Transport xmlns=\"" + Onvif.SchemaNs + "\"><Protocol>RTSP</Protocol></Transport></StreamSetup>" +
                         "<RecordingToken>" + Onvif.XmlEsc(rec[0]) + "</RecordingToken></GetReplayUri>", user, pass, off);
            string uri = Onvif.XmlText(u.Text, "Uri");
            if (uri == null) { err = "GetReplayUri: " + Onvif.Fault(u); return null; }
            return uri;
        }
    }

    // ---------------------------------------------------------------- vendor APIs (HTTP Digest)
    static class VendorHttp
    {
        public static string Get(string url, string user, string pass, string postXml, out int status)
        {
            status = 0;
            try
            {
                var h = new HttpClientHandler { UseProxy = false, ServerCertificateCustomValidationCallback = delegate { return true; } };
                if (!string.IsNullOrEmpty(user)) h.Credentials = new NetworkCredential(user, pass ?? "");
                using (var c = new HttpClient(h) { Timeout = TimeSpan.FromSeconds(4) })
                {
                    HttpResponseMessage r = postXml == null ? c.GetAsync(url).GetAwaiter().GetResult() : c.PostAsync(url, new StringContent(postXml, Encoding.UTF8, "application/xml")).GetAwaiter().GetResult();
                    using (r) { status = (int)r.StatusCode; return r.Content.ReadAsStringAsync().GetAwaiter().GetResult(); }
                }
            }
            catch { return null; }
        }
    }

    public static class Hikvision
    {
        // {ok, capacity MB, free MB, status}
        public static Tuple<bool, double, double, string> Storage(string host, string user, string pass, out string err)
        {
            err = null; int st;
            string x = VendorHttp.Get("http://" + host + "/ISAPI/ContentMgmt/Storage", user, pass, null, out st);
            if (st != 200 || x == null || !x.Contains("<hdd")) { err = st == 0 ? "no answer" : "HTTP " + st; return null; }
            double cap = 0, free = 0; string status = "ok"; bool ok = true;
            foreach (Match m in Regex.Matches(x, @"<hdd(?:\s[^>]*)?>(.*?)</hdd>", RegexOptions.Singleline))
            {
                double a, b;
                if (double.TryParse(Onvif.XmlText(m.Groups[1].Value, "capacity") ?? "0", NumberStyles.Float, CultureInfo.InvariantCulture, out a)) cap += a;
                if (double.TryParse(Onvif.XmlText(m.Groups[1].Value, "freeSpace") ?? "0", NumberStyles.Float, CultureInfo.InvariantCulture, out b)) free += b;
                string s = Onvif.XmlText(m.Groups[1].Value, "status") ?? "ok";
                if (s != "ok") { ok = false; status = s; }
            }
            return Tuple.Create(ok && cap > 0, cap, free, cap > 0 ? status : "no card");
        }

        static string Search(string host, string user, string pass, DateTime fromLocal, DateTime toLocal, out int status)
        {
            string body = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><CMSearchDescription><searchID>" + Guid.NewGuid() + "</searchID><trackList><trackID>101</trackID></trackList>" +
                          "<timeSpanList><timeSpan><startTime>" + fromLocal.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) + "</startTime><endTime>" + toLocal.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) +
                          "</endTime></timeSpan></timeSpanList><maxResults>20</maxResults><searchResultPostion>0</searchResultPostion><metadataList><metadataDescriptor>//recordType.meta.std-cgi.com</metadataDescriptor></metadataList></CMSearchDescription>";
            return VendorHttp.Get("http://" + host + "/ISAPI/ContentMgmt/search", user, pass, body, out status);
        }

        public static bool RecentFootage(string host, string user, string pass, DateTime nowLocal)
        {
            int st; string x = Search(host, user, pass, nowLocal.AddMinutes(-15), nowLocal, out st);
            return st == 200 && x != null && x.Contains("playbackURI");
        }

        // Hikvision playback takes the camera's local time written with a Z
        public static string PlaybackUri(string host, string user, string pass, DateTime fromLocal, DateTime toLocal, out string err)
        {
            err = null;
            if (host == null) { err = "no address"; return null; }
            int st; string x = Search(host, user, pass, fromLocal, toLocal, out st);
            if (st != 200 || x == null) { err = st == 0 ? "no answer" : "HTTP " + st; return null; }
            if (!x.Contains("playbackURI")) { err = "no footage on the card for that time"; return null; }
            string f = fromLocal.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture), t = toLocal.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            return "rtsp://" + host + ":554/Streaming/tracks/101/?starttime=" + f + "&endtime=" + t;
        }
    }

    public static class Dahua
    {
        // {ok, total bytes, used bytes}
        public static Tuple<bool, double, double> Storage(string host, string user, string pass, out string err)
        {
            err = null; int st;
            string x = VendorHttp.Get("http://" + host + "/cgi-bin/storageDevice.cgi?action=getDeviceAllInfo", user, pass, null, out st);
            if (st != 200 || x == null || !x.Contains("TotalBytes")) { err = st == 0 ? "no answer" : "HTTP " + st; return null; }
            double total = 0, used = 0; bool ok = true;
            foreach (var line in x.Split('\n'))
            {
                var kv = line.Split('='); if (kv.Length != 2) continue;
                double v;
                if (kv[0].EndsWith(".TotalBytes") && double.TryParse(kv[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) total += v;
                else if (kv[0].EndsWith(".UsedBytes") && double.TryParse(kv[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) used += v;
                else if (kv[0].EndsWith(".State") && kv[1].Trim() != "Success") ok = false;
            }
            return Tuple.Create(ok && total > 0, total, used);
        }

        public static string PlaybackUri(string host, string user, string pass, DateTime fromLocal, DateTime toLocal, out string err)
        {
            err = null;
            if (host == null) { err = "no address"; return null; }
            // the card must answer the storage call; the playback itself is plain RTSP
            string e2;
            if (Storage(host, user, pass, out e2) == null) { err = e2; return null; }
            return "rtsp://" + host + ":554/cam/playback?channel=1&subtype=0&starttime=" + fromLocal.ToString("yyyy_MM_dd_HH_mm_ss", CultureInfo.InvariantCulture) +
                   "&endtime=" + toLocal.ToString("yyyy_MM_dd_HH_mm_ss", CultureInfo.InvariantCulture);
        }
    }

    // ---------------------------------------------------------------- RTSP replay proxy
    // ffmpeg connects to rtsp://127.0.0.1:<port>/<path>; this forwards to the camera, adding the camera's login (Digest or
    // Basic, answered here so the digest's URI is the camera's), extra headers (ONVIF replay: Require, Range: clock=...,
    // Rate-Control) and, once PLAY succeeded, passes the interleaved stream back at no more than kbps.
    public class RtspReplayProxy : IDisposable
    {
        readonly Uri target;
        readonly string user, pass, prefix, camBase;
        readonly List<string> extra;
        readonly long bytesPerSec;
        readonly TcpListener listener;
        readonly Action<string> log;
        TcpClient client, cam;
        volatile bool closed;
        public long BytesIn;
        public string Error;
        string authHeader;   // WWW-Authenticate challenge we answer
        readonly Dictionary<string, string> sentByCseq = new Dictionary<string, string>();
        readonly HashSet<string> retried = new HashSet<string>();
        readonly object sendLock = new object();
        public int Port { get { return ((IPEndPoint)listener.LocalEndpoint).Port; } }
        public string LocalUrl { get { return "rtsp://127.0.0.1:" + Port + target.PathAndQuery; } }

        public RtspReplayProxy(Uri target, string user, string pass, List<string> headers, int kbps, Action<string> log)
        {
            this.target = target; this.user = user; this.pass = pass; extra = headers; this.log = log ?? delegate { };
            bytesPerSec = Math.Max(16, kbps) * 125L;
            camBase = "rtsp://" + target.Host + ":" + (target.Port > 0 ? target.Port : 554);
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            prefix = "rtsp://127.0.0.1:" + Port;
            new Thread(Accept) { IsBackground = true, Name = "rtsp-proxy" }.Start();
        }

        void Accept()
        {
            try
            {
                client = listener.AcceptTcpClient();
                cam = new TcpClient();
                if (!cam.ConnectAsync(target.Host, target.Port > 0 ? target.Port : 554).Wait(8000)) { Error = "the camera's RTSP port didn't answer"; Dispose(); return; }
                new Thread(Upstream) { IsBackground = true, Name = "rtsp-proxy-up" }.Start();
                Downstream();
            }
            catch (Exception e) { if (!closed) Error = e.Message; Dispose(); }
        }

        static string ReadMessage(Stream s, List<byte> pending, out byte[] body)
        {
            body = new byte[0];
            var buf = new byte[4096];
            while (true)
            {
                int idx = IndexOfHeaderEnd(pending);
                if (idx >= 0)
                {
                    string head = Encoding.ASCII.GetString(pending.GetRange(0, idx).ToArray());
                    var m = Regex.Match(head, @"(?im)^Content-Length:\s*(\d+)");
                    int len = m.Success ? int.Parse(m.Groups[1].Value) : 0;
                    while (pending.Count < idx + 4 + len) { int n = s.Read(buf, 0, buf.Length); if (n <= 0) return null; for (int i = 0; i < n; i++) pending.Add(buf[i]); }
                    body = pending.GetRange(idx + 4, len).ToArray();
                    pending.RemoveRange(0, idx + 4 + len);
                    return head;
                }
                int r = s.Read(buf, 0, buf.Length);
                if (r <= 0) return null;
                for (int i = 0; i < r; i++) pending.Add(buf[i]);
            }
        }
        static int IndexOfHeaderEnd(List<byte> b) { for (int i = 0; i + 3 < b.Count; i++) if (b[i] == 13 && b[i + 1] == 10 && b[i + 2] == 13 && b[i + 3] == 10) return i; return -1; }

        // ffmpeg -> camera: rewrite the URL, add the headers and the login
        void Upstream()
        {
            var pending = new List<byte>();
            try
            {
                var cs = client.GetStream();
                while (!closed)
                {
                    byte[] body; string head = ReadMessage(cs, pending, out body);
                    if (head == null) break;
                    string req = Rewrite(head);
                    string cseq = Regex.Match(head, @"(?im)^CSeq:\s*(\S+)").Groups[1].Value;
                    lock (sentByCseq) sentByCseq[cseq] = req + "\u0000" + Encoding.ASCII.GetString(body);
                    Send(WithAuth(req), body);
                }
            }
            catch (Exception e) { if (!closed) Error = Error ?? e.Message; }
            Dispose();
        }

        string Rewrite(string head)
        {
            var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None).ToList();
            var first = lines[0].Split(' ');
            if (first.Length >= 3 && first[1].StartsWith(prefix)) first[1] = camBase + first[1].Substring(prefix.Length);
            lines[0] = string.Join(" ", first);
            string method = first[0].ToUpperInvariant();
            lines = lines.Where(l => !l.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)).ToList();
            if (extra.Count > 0)
            {
                if (method == "PLAY") lines = lines.Where(l => !l.StartsWith("Range:", StringComparison.OrdinalIgnoreCase)).ToList();
                foreach (var h in extra)
                {
                    bool require = h.StartsWith("Require:", StringComparison.OrdinalIgnoreCase);
                    if (require && (method == "DESCRIBE" || method == "SETUP" || method == "PLAY")) lines.Add(h);
                    else if (!require && method == "PLAY") lines.Add(h);
                }
            }
            return string.Join("\r\n", lines);
        }

        string WithAuth(string req)
        {
            if (authHeader == null || string.IsNullOrEmpty(user)) return req;
            var first = req.Substring(0, req.IndexOf("\r\n", StringComparison.Ordinal) < 0 ? req.Length : req.IndexOf("\r\n", StringComparison.Ordinal)).Split(' ');
            string method = first[0], uri = first.Length > 1 ? first[1] : "*";
            string auth;
            if (authHeader.StartsWith("Basic", StringComparison.OrdinalIgnoreCase)) auth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + pass));
            else
            {
                string realm = Param(authHeader, "realm"), nonce = Param(authHeader, "nonce");
                string ha1 = Md5(user + ":" + realm + ":" + pass), ha2 = Md5(method + ":" + uri);
                auth = "Digest username=\"" + user + "\", realm=\"" + realm + "\", nonce=\"" + nonce + "\", uri=\"" + uri + "\", response=\"" + Md5(ha1 + ":" + nonce + ":" + ha2) + "\"";
            }
            return req + "\r\nAuthorization: " + auth;
        }
        static string Param(string h, string k) { var m = Regex.Match(h, k + "=\"([^\"]*)\""); return m.Success ? m.Groups[1].Value : ""; }
        static string Md5(string s) { return Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant(); }

        void Send(string head, byte[] body)
        {
            lock (sendLock)
            {
                var ns = cam.GetStream();
                var h = Encoding.ASCII.GetBytes(head + "\r\n\r\n");
                ns.Write(h, 0, h.Length);
                if (body != null && body.Length > 0) ns.Write(body, 0, body.Length);
            }
        }

        // camera -> ffmpeg: answer login challenges here; after PLAY, pass everything on at the capped rate
        void Downstream()
        {
            var pending = new List<byte>();
            var camS = cam.GetStream(); var cs = client.GetStream();
            try
            {
                bool playing = false;
                while (!closed && !playing)
                {
                    // interleaved data before a reply ('$' frames) can't happen before PLAY; read whole replies
                    byte[] body; string head = ReadMessage(camS, pending, out body);
                    if (head == null) return;
                    string cseq = Regex.Match(head, @"(?im)^CSeq:\s*(\S+)").Groups[1].Value;
                    int status = 0; int.TryParse(Regex.Match(head, @"^RTSP/\d\.\d\s+(\d+)").Groups[1].Value, out status);
                    if (status == 401 && !string.IsNullOrEmpty(user) && !retried.Contains(cseq))
                    {
                        retried.Add(cseq);
                        var ch = Regex.Matches(head, @"(?im)^WWW-Authenticate:\s*(.+)$").Cast<Match>().Select(m => m.Groups[1].Value.Trim()).ToList();
                        authHeader = ch.FirstOrDefault(x => x.StartsWith("Digest", StringComparison.OrdinalIgnoreCase)) ?? ch.FirstOrDefault();
                        string sent; lock (sentByCseq) sentByCseq.TryGetValue(cseq, out sent);
                        if (sent != null && authHeader != null) { var p = sent.Split('\u0000'); Send(WithAuth(p[0]), Encoding.ASCII.GetBytes(p[1])); continue; }
                    }
                    if (status >= 400) Error = "camera answered " + head.Split('\r')[0];
                    var hb = Encoding.ASCII.GetBytes(head + "\r\n\r\n");
                    cs.Write(hb, 0, hb.Length);
                    if (body.Length > 0) cs.Write(body, 0, body.Length);
                    string sent2; lock (sentByCseq) sentByCseq.TryGetValue(cseq, out sent2);
                    if (status == 200 && sent2 != null && sent2.StartsWith("PLAY ", StringComparison.OrdinalIgnoreCase)) playing = true;
                }
                if (pending.Count > 0) { var p = pending.ToArray(); cs.Write(p, 0, p.Length); BytesIn += p.Length; }
                var buf = new byte[16384];
                var sw = System.Diagnostics.Stopwatch.StartNew();
                long sent3 = 0;
                while (!closed)
                {
                    int n = camS.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    cs.Write(buf, 0, n);
                    BytesIn += n; sent3 += n;
                    // token bucket: stay at or under the cap (TCP back-pressure slows the camera down)
                    double ahead = sent3 / (double)bytesPerSec - sw.Elapsed.TotalSeconds;
                    if (ahead > 0.05) Thread.Sleep((int)Math.Min(1000, ahead * 1000));
                }
            }
            catch (Exception e) { if (!closed) Error = Error ?? e.Message; }
            Dispose();
        }

        public void Dispose()
        {
            closed = true;
            try { listener.Stop(); } catch { }
            try { if (client != null) client.Close(); } catch { }
            try { if (cam != null) cam.Close(); } catch { }
        }
    }
}
