// CamWall - CamWall AI detection overlays on live tiles (2.2).
//
// CamWall AI offers, signed:
//   GET <ai>/api/svc/detections?cams=<id,id>   server-sent events; each "data:" line is
//       { cameraId, utcMs, w, h, tracks:[{ id, label, score, box:[x,y,w,h] (0-1), zone, speedBhs, keypoints? }],
//         (keypoints: x, y, score for the 17 COCO body keypoints, 0-1; the wall draws them as a skeleton)
//         alerts:[{ alert, severity, trackIds, zone }] }
//   GET <ai>/api/svc/zones?cam=<id>            { zones:[{ name, kind ("zone"|"line"|"door"), points:[[x,y],...] (0-1) }] }
// CamWall holds ONE upstream subscription per camera that at least one viewer watches with overlays on, converts
// utcMs to CamWall's clock, and fans the messages out over each viewer's live feed ("O" and "Z" records, see
// CamWall.Live.cs). Mesh viewers get at most 2 updates a second. Overlays appear only while CamWall AI is paired
// and reachable, and an admin can turn them off per camera.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace CamWall
{
    public static partial class Server
    {
        class OverlaySub
        {
            public string CamId;
            public int Refs;
            public DateTime IdleSince = DateTime.MinValue;
            public byte[] Latest, Zones;
            public long Seq, ZonesSeq;
            public volatile bool Stop;
            public string Status = "starting";
        }

        static readonly Dictionary<string, OverlaySub> OverlaySubs = new Dictionary<string, OverlaySub>(StringComparer.OrdinalIgnoreCase);

        static bool AiReachable { get { return Reachable(PeerOfKind("ai")); } }

        static bool OverlayAvailable(Camera c) { return c.Overlays && AiReachable; }

        static OverlaySub AcquireOverlay(Camera c)
        {
            if (!OverlayAvailable(c)) return null;
            lock (OverlaySubs)
            {
                OverlaySub s;
                if (OverlaySubs.TryGetValue(c.Id, out s) && !s.Stop) { s.Refs++; s.IdleSince = DateTime.MinValue; return s; }
                s = new OverlaySub { CamId = c.Id, Refs = 1 };
                OverlaySubs[c.Id] = s;
                var sub = s;
                StartThread(delegate { OverlayLoop(sub); }, "overlay-" + c.Id);
                return s;
            }
        }

        static void ReleaseOverlay(OverlaySub s)
        {
            if (s == null) return;
            lock (OverlaySubs) { if (--s.Refs <= 0) { s.Refs = 0; s.IdleSince = DateTime.UtcNow; } }
        }

        // One upstream SSE connection per camera, kept while someone watches (and 10 s after, to ride out page reloads).
        static void OverlayLoop(OverlaySub s)
        {
            DateTime zonesAt = DateTime.MinValue;
            try
            {
                while (Running && !s.Stop)
                {
                    lock (OverlaySubs) if (s.Refs == 0 && s.IdleSince != DateTime.MinValue && (DateTime.UtcNow - s.IdleSince).TotalSeconds > 10) break;
                    var ai = PeerOfKind("ai");
                    var c = FindRaw(s.CamId);
                    if (ai == null || c == null || !c.Overlays) break;
                    if ((DateTime.UtcNow - zonesAt).TotalMinutes >= 5)
                    {
                        zonesAt = DateTime.UtcNow;
                        var zr = Svc.Call(ai, MyPeerId, "GET", "/api/svc/zones?cam=" + Uri.EscapeDataString(s.CamId), null, 10000);
                        if (zr.Ok) { Contact(ai); lock (OverlaySubs) { s.Zones = zr.Body; s.ZonesSeq++; } Pulse(); }
                    }
                    int status; string err;
                    var st = Svc.OpenStream(ai, MyPeerId, "/api/svc/detections?cams=" + Uri.EscapeDataString(s.CamId), 15000, out status, out err);
                    if (st == null) { s.Status = "CamWall AI: " + err; Sleep(s, 5000); continue; }
                    s.Status = "connected";
                    Contact(ai);
                    using (st)
                    using (var rd = new StreamReader(st, Encoding.UTF8))
                    {
                        var data = new StringBuilder();
                        while (Running && !s.Stop)
                        {
                            lock (OverlaySubs) if (s.Refs == 0 && s.IdleSince != DateTime.MinValue && (DateTime.UtcNow - s.IdleSince).TotalSeconds > 10) { s.Stop = true; break; }
                            string line = rd.ReadLine();
                            if (line == null) break;
                            if (line.StartsWith("data:")) { data.Append(line.Substring(5).Trim()); continue; }
                            if (line.Length > 0 || data.Length == 0) continue;
                            byte[] msg = ConvertDetection(data.ToString(), ai);
                            data.Clear();
                            if (msg == null) continue;
                            lock (OverlaySubs) { s.Latest = msg; s.Seq++; }
                            Contact(ai);
                            Pulse();
                        }
                    }
                    s.Status = "reconnecting";
                    Sleep(s, 2000);
                }
            }
            catch (Exception e) { Log("overlay " + s.CamId + ": " + e.Message); }
            finally
            {
                s.Stop = true;
                lock (OverlaySubs) { OverlaySub cur; if (OverlaySubs.TryGetValue(s.CamId, out cur) && cur == s) OverlaySubs.Remove(s.CamId); }
            }
        }

        static void Sleep(OverlaySub s, int ms) { for (int i = 0; i < ms / 250 && Running && !s.Stop; i++) Thread.Sleep(250); }

        static void Pulse() { lock (FrameSignal) { FrameCounter++; Monitor.PulseAll(FrameSignal); } }

        // The AI's message, with utcMs moved to CamWall's clock (the browser compares it with CamWall's time).
        static byte[] ConvertDetection(string json, Peer ai)
        {
            try
            {
                var d = Json.Deserialize<Dictionary<string, object>>(json);
                object u;
                if (d.TryGetValue("utcMs", out u) && u != null) d["utcMs"] = Convert.ToInt64(u, CultureInfo.InvariantCulture) - ai.ClockOffsetMs;
                else d["utcMs"] = Crypto.NowMs();
                return Encoding.UTF8.GetBytes(Json.Serialize(d));
            }
            catch { return null; }
        }
    }
}
