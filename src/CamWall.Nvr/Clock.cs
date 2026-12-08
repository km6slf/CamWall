// CamWall NVR - camera clock keeper. While the NVR is paired with CamWall it is the site's clock keeper (its clock
// stamps the recordings): every 10 minutes it reads each recorded camera's clock over ONVIF, stores the offset
// (camera UTC minus NVR UTC) in clock_offsets with keeper='nvr', sets the clock when it is more than 2 s off, and
// posts the readings to CamWall (POST /api/svc/clock) for its Clock column. Offsets CamWall logged while it was
// keeper arrive through the sync loop and are stored with keeper='camwall', converted to this computer's clock.
//
// The ONVIF calls (GetSystemDateAndTime / SetSystemDateAndTime with WS-Security) are CamWall.Core's Onvif, the same
// code CamWall uses while it keeps the clocks itself.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace CamWall.Nvr
{
    public partial class NvrServer
    {
        const long SyncThresholdMs = 2000;
        public DateTime ClockLastRun = DateTime.MinValue;
        public string ClockStatus = "waiting";
        readonly HashSet<string> noClockLogged = new HashSet<string>();   // cameras already logged as having no clock interface

        void StartClockKeeper()
        {
            new Thread(() =>
            {
                for (int i = 0; i < 30 && running; i++) Thread.Sleep(1000);
                while (running)
                {
                    try
                    {
                        if (S.Peers.CamWall() != null || U.B(Cfg, "clockKeeper", false)) ClockPass();
                        else ClockStatus = "not paired with CamWall: CamWall keeps camera clocks";
                    }
                    catch (Exception e) { Log("clock: " + e.Message); }
                    for (int i = 0; i < 600 && running; i++) Thread.Sleep(1000);
                }
            }) { IsBackground = true, Name = "clock-keeper" }.Start();
        }

        public List<object> ClockPass()
        {
            var readings = new List<object>();
            bool syncOn = U.B(Cfg, "clockSync", true);
            // channels of one NVR or hub share the device's clock: read and set it once, the others take that reading
            var byDevice = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in Cameras())
            {
                if (RecordModeOf(c) == null || U.B(c, "dev")) continue;
                string id = U.S(c, "id"), ip = U.S(c, "ip");
                // the camera's ONVIF device address from CamWall's camera list (deviceUrl; "onvif" from early 2.2 builds)
                string url = U.S(c, "deviceUrl") ?? U.S(c, "onvif");
                if (string.IsNullOrEmpty(url))
                {
                    // a camera added by its RTSP address only has no ONVIF service to read or set the clock
                    if (string.IsNullOrEmpty(ip) || U.S(c, "source") == "url")
                    {
                        lock (noClockLogged) if (noClockLogged.Add(id)) Log("clock " + id + ": no clock interface (RTSP-only camera, no ONVIF); not checked");
                        readings.Add(Reading(id, Crypto.NowMs(), 0, "none", null, 0, "no clock interface"));
                        continue;
                    }
                    url = "http://" + ip + "/onvif/device_service";
                }
                string leader;
                if (byDevice.TryGetValue(url, out leader)) { SharedReading(id, leader, readings); continue; }
                byDevice[url] = id;
                string user = U.S(c, "user"), pass = U.S(c, "pass");
                long lastOff = Db.Long("SELECT offset_ms FROM clock_offsets WHERE camera_id=@p0 ORDER BY measured_utc DESC LIMIT 1", id);
                var r = Onvif.ReadClock(SoapFor(url, user, pass, lastOff), () => DateTime.UtcNow);
                if (!r.Ok) { Log("clock " + id + ": " + r.Error); readings.Add(Reading(id, Crypto.NowMs(), 0, "onvif", null, 0, r.Error)); continue; }
                long interval = Db.Long("SELECT COALESCE(MAX(interval_id),1) FROM clock_offsets WHERE camera_id=@p0", id);
                // a jump of more than 2 s from the last reading without a sync of ours means the camera was reset: new interval
                if (Db.Long("SELECT COUNT(*) FROM clock_offsets WHERE camera_id=@p0", id) > 0 && Math.Abs(r.OffsetMs - lastOff) > SyncThresholdMs) interval++;
                long now = Crypto.NowMs();
                Db.Exec("INSERT INTO clock_offsets(camera_id,measured_utc,offset_ms,method,interval_id,keeper,synced,tz) VALUES(@p0,@p1,@p2,@p3,@p4,'nvr',0,@p5)", id, now, r.OffsetMs, r.Method, interval, r.Tz);

                var camCfg = CamCfg(id);
                bool reported = false;
                if (syncOn && U.B(c, "clockSync", U.B(camCfg, "clockSync", true)) && Math.Abs(r.OffsetMs) > SyncThresholdMs)
                {
                    string err = Onvif.SetClock(SoapFor(url, user, pass, r.OffsetMs), r, () => DateTime.UtcNow);
                    if (err == null)
                    {
                        Thread.Sleep(1500);
                        var after = Onvif.ReadClock(SoapFor(url, user, pass, 0), () => DateTime.UtcNow);
                        if (after.Ok)
                        {
                            Db.Exec("INSERT INTO clock_offsets(camera_id,measured_utc,offset_ms,method,interval_id,keeper,synced,tz) VALUES(@p0,@p1,@p2,@p3,@p4,'nvr',1,@p5)",
                                    id, Crypto.NowMs(), after.OffsetMs, after.Method, interval + 1, after.Tz);
                            Log("clock " + id + ": was " + r.OffsetMs + " ms off, set over ONVIF; now " + after.OffsetMs + " ms");
                            readings.Add(Reading(id, Crypto.NowMs(), after.OffsetMs, after.Method, after.Tz, Crypto.NowMs(), null));
                            reported = true;   // CamWall shows the reading after the sync, not the one before
                        }
                    }
                    else { Log("clock " + id + ": couldn't set the clock: " + err); readings.Add(Reading(id, now, r.OffsetMs, r.Method, r.Tz, 0, "couldn't set the clock: " + err)); reported = true; }
                }
                if (!reported) readings.Add(Reading(id, now, r.OffsetMs, r.Method, r.Tz, 0, null));
            }
            ClockLastRun = DateTime.UtcNow;
            ClockStatus = "measured " + readings.Count + " reading(s)";
            var cw = S.Peers.CamWall();
            if (cw != null && readings.Count > 0)
            {
                var res = S.CamWall.PostClock(readings);
                if (!res.Ok) ClockStatus += "; CamWall did not take them (" + (res.Error ?? "HTTP " + res.Status) + ")";
            }
            return readings;
        }

        // Another channel of a device already read this pass: this camera takes the same reading.
        void SharedReading(string id, string leader, List<object> readings)
        {
            var last = readings.OfType<Dictionary<string, object>>().LastOrDefault(r => U.S(r, "camera") == leader);
            if (last == null) return;
            var copy = new Dictionary<string, object>(last);
            copy["camera"] = id;
            readings.Add(copy);
            if (U.S(last, "error") == null)
                Db.Exec("INSERT INTO clock_offsets(camera_id,measured_utc,offset_ms,method,interval_id,keeper,synced,tz) VALUES(@p0,@p1,@p2,@p3,(SELECT COALESCE(MAX(interval_id),1) FROM clock_offsets WHERE camera_id=@p0),'nvr',0,@p4)",
                        id, U.L(last, "measuredUtc"), U.L(last, "offsetMs"), U.S(last, "method"), U.S(last, "tz"));
        }

        // SOAP to one camera; the WS-Security timestamp is in the camera's time (our clock plus its last known offset).
        static SoapCall SoapFor(string url, string user, string pass, long cameraOffsetMs)
        {
            return (inner, login) => Onvif.Soap(url, inner, login ? user : null, pass, DateTime.UtcNow.AddMilliseconds(cameraOffsetMs), 20000);
        }

        // CamWall's POST /api/svc/clock reading: {camera, offsetMs, method, tz?, measuredUtc?, syncedUtc?, error?}
        static Dictionary<string, object> Reading(string cam, long at, long off, string method, string tz, long syncedUtc, string error)
        {
            var d = new Dictionary<string, object> { { "camera", cam }, { "offsetMs", off }, { "method", method }, { "measuredUtc", at } };
            if (tz != null) d["tz"] = tz;
            if (syncedUtc > 0) d["syncedUtc"] = syncedUtc;
            if (error != null) d["error"] = error;
            return d;
        }

        // CamWall's offset log lines: {camera, at (ISO UTC), event, offsetMs, method, tz}. CamWall's offsets are
        // against CamWall's clock; ours are against the NVR's: add (CamWall clock - NVR clock).
        void OffsetsArrived(List<object> lines)
        {
            var cw = S.Peers.CamWall();
            long hostOff = cw != null ? cw.ClockOffsetMs : 0;
            int n = 0;
            foreach (var o in lines)
            {
                var d = o as Dictionary<string, object>;
                string cam = U.S(d, "camera");
                if (cam == null || !d.ContainsKey("offsetMs")) continue;
                long at = U.ParseUtc(U.S(d, "at"), 0);
                if (at == 0) continue;
                at -= hostOff;   // their timestamp on our clock
                if (Db.Long("SELECT COUNT(*) FROM clock_offsets WHERE camera_id=@p0 AND measured_utc=@p1 AND keeper='camwall'", cam, at) > 0) continue;
                long interval = Db.Long("SELECT COALESCE(MAX(interval_id),1) FROM clock_offsets WHERE camera_id=@p0", cam);
                bool sync = U.S(d, "event") == "sync";
                if (sync) interval++;
                Db.Exec("INSERT INTO clock_offsets(camera_id,measured_utc,offset_ms,method,interval_id,keeper,synced,tz) VALUES(@p0,@p1,@p2,@p3,@p4,'camwall',@p5,@p6)",
                        cam, at, U.L(d, "offsetMs") + hostOff, U.S(d, "method"), interval, sync ? 1 : 0, U.S(d, "tz"));
                n++;
            }
            if (n > 0) Log("clock offsets from CamWall: " + n + " new line(s)");
        }
    }
}
