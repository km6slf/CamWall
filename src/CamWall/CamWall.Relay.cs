// CamWall - camera relays for the add-ons (2.2), so CamWall AI can analyse cameras when no NVR records them (or the
// NVR is down) without a second connection to the camera across the radio.
//
//   GET /api/svc/relays (signed)  { ok, relays:[{ cameraId, stream, variant:"source", codec, kind, url, width, height }] }
//       Same shape as the NVR's. "source" is CamWall's pass-through of the camera's stream, re-served without
//       re-encoding: kind "http" = fragmented MP4 (H.264/H.265, from the camera's RTSP), kind "mjpeg" =
//       multipart JPEG (cameras without RTSP video: the pictures CamWall already pulls).
//   GET /api/relay/<camera>/<stream>?t=<token>
//       The stream itself. The token names the camera, stream and add-on, lasts 5 minutes (fetch the list again to
//       renew; a stream already open keeps running), and is signed with that add-on's pairing secret. Camera
//       logins never appear in relay URLs.
//   Same rule as camera logins: relays are listed and served only to add-ons on loopback or a local LAN, unless
//   the admin allowed logins across a routed link for that add-on (Settings > Add-ons).
//   While an add-on reads a relay, CamWall keeps that camera connection open, like a viewer. Viewers' video
//   encodes for the same stream then read CamWall's own relay instead of opening another camera connection.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;

namespace CamWall
{
    public static partial class Server
    {
        const int RelayTokenSec = 300;

        // Signed with the add-on's pairing secret; peer "local" (CamWall's own encoders) uses CamWall's session key.
        static string RelayToken(string peerId, byte[] secret, string camId, string role)
        {
            var d = new Dictionary<string, object> { { "c", camId }, { "s", role }, { "p", peerId }, { "exp", Crypto.NowMs() + RelayTokenSec * 1000L } };
            string body = Crypto.B64Url(Encoding.UTF8.GetBytes(Json.Serialize(d)));
            return body + "." + (secret == null ? Mac("relay." + body) : Crypto.Hmac(secret, "relay." + body));
        }

        static bool CheckRelayToken(WebContext ctx, string camId, string role, out string who)
        {
            who = null;
            string t = ctx.Request.QueryString["t"] ?? "";
            int dot = t.IndexOf('.');
            if (dot <= 0) return false;
            string body = t.Substring(0, dot), sig = t.Substring(dot + 1);
            Dictionary<string, object> d;
            try { d = Json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(Crypto.B64UrlDecode(body))); } catch { return false; }
            string pid = S(d, "p", "");
            if (pid == "local")
            {
                if (!ctx.Request.IsLoopback || !FixedEquals(Mac("relay." + body), sig)) return false;
            }
            else
            {
                Peer p = FindPeer(pid);
                if (p == null || !Crypto.FixedEquals(Crypto.Hmac(p.Secret, "relay." + body), sig)) return false;
                if (!Net.OnLocalLan(ctx.Request.RemoteAddress) && !MetaOf(p.Id).AllowRoutedLogins) return false;
                who = p.Name;
            }
            long exp;
            if (!long.TryParse(S(d, "exp", "0"), NumberStyles.Integer, CultureInfo.InvariantCulture, out exp) || exp < Crypto.NowMs()) return false;
            if (!string.Equals(S(d, "c", ""), camId, StringComparison.OrdinalIgnoreCase) || !string.Equals(S(d, "s", ""), role, StringComparison.OrdinalIgnoreCase)) return false;
            if (who == null) who = "CamWall";
            return true;
        }

        // The camera stream with this role that CamWall can pass through untouched (RTSP H.264/H.265).
        static StreamInfo PassThroughStream(Camera c, string role)
        {
            lock (c.Lock)
                foreach (var s in c.Streams)
                    if (SameRole(s.Role, role) && s.Rtsp != null && (s.Encoding == "H.264" || s.Encoding == "H.265")) return s;
            return null;
        }

        static void SvcRelays(WebContext ctx, Peer caller, bool allowed)
        {
            var list = new List<object>();
            if (!allowed)
            {
                SendJson(ctx, 200, new Dictionary<string, object> { { "ok", true }, { "relays", list }, { "withheld", true },
                                                                    { "note", "relays are served only on a local LAN unless an admin allows this add-on across a routed link" } });
                return;
            }
            string bas = "http://" + ctx.Request.Host;   // the address the add-on used to reach us
            var cams = new List<Camera>();
            lock (CamsLock) cams.AddRange(Cams.Values);
            foreach (var c in cams)
            {
                var entries = new List<Dictionary<string, object>>();
                lock (c.Lock)
                    foreach (var s in c.Streams)
                    {
                        if (s.Rtsp == null || (s.Encoding != "H.264" && s.Encoding != "H.265") || string.IsNullOrEmpty(s.Role) || s.Role == OtherChannelRole) continue;
                        bool dup = false;
                        foreach (var e in entries) if (SameRole(S(e, "stream", ""), s.Role)) dup = true;
                        if (dup) continue;
                        entries.Add(new Dictionary<string, object> { { "cameraId", c.Id }, { "stream", s.Role }, { "variant", "source" },
                            { "codec", s.Encoding == "H.264" ? "h264" : "hevc" }, { "kind", "http" }, { "width", s.Width }, { "height", s.Height } });
                    }
                if (entries.Count == 0 || FfmpegPath == null)
                {
                    entries.Clear();
                    entries.Add(new Dictionary<string, object> { { "cameraId", c.Id }, { "stream", "Main" }, { "variant", "source" }, { "codec", "mjpeg" }, { "kind", "mjpeg" } });
                }
                foreach (var e in entries)
                {
                    string role = S(e, "stream", "Main");
                    e["url"] = bas + "/api/relay/" + Uri.EscapeDataString(c.Id) + "/" + Uri.EscapeDataString(role) + "?t=" + RelayToken(caller.Id, caller.Secret, c.Id, role);
                    list.Add(e);
                }
            }
            SendJson(ctx, 200, new Dictionary<string, object> { { "ok", true }, { "relays", list }, { "expiresInSec", RelayTokenSec } });
        }

        // GET /api/relay/<camera>/<stream>?t=
        static void ServeRelay(WebContext ctx, string rest)
        {
            int slash = rest.IndexOf('/');
            if (slash <= 0) { Send(ctx, 404, "text/plain", Encoding.UTF8.GetBytes("not found")); return; }
            string camId = Uri.UnescapeDataString(rest.Substring(0, slash)), role = Uri.UnescapeDataString(rest.Substring(slash + 1));
            string who;
            if (!CheckRelayToken(ctx, camId, role, out who)) { Send(ctx, 403, "text/plain", Encoding.UTF8.GetBytes("relay link expired or not allowed: fetch /api/svc/relays again")); return; }
            var c = FindRaw(camId);
            if (c == null) { Send(ctx, 404, "text/plain", Encoding.UTF8.GetBytes("no such camera")); return; }
            var si = FfmpegPath != null ? PassThroughStream(c, role) : null;
            if (si != null) ServeRelayVideo(ctx, c, si, role, who);
            else ServeRelayMjpeg(ctx, c, who);
        }

        static string RelayQuality(string role) { return "relay-" + role; }

        // CamWall's own relay of this stream, if one is running: viewers' encodes read it instead of the camera.
        static StreamInfo LocalRelayInput(Camera c, StreamInfo cam)
        {
            if (cam == null || cam.Rtsp == null || cam.Relay || string.IsNullOrEmpty(cam.Role)) return null;
            string prefix = c.Id + "|" + RelayQuality(cam.Role) + "|";
            bool live = false;
            lock (VideoLock) foreach (var kv in Sessions) if (kv.Key.StartsWith(prefix) && !kv.Value.Dead && kv.Value.Init != null) live = true;
            if (!live) return null;
            return new StreamInfo { Key = cam.Key, Name = cam.Name, Role = cam.Role, Encoding = cam.Encoding, Width = cam.Width, Height = cam.Height, Relay = true,
                                    HttpVideo = "http://127.0.0.1:" + NetPort + "/api/relay/" + Uri.EscapeDataString(c.Id) + "/" + Uri.EscapeDataString(cam.Role) +
                                                "?t=" + RelayToken("local", null, c.Id, cam.Role) };
        }

        static void ServeRelayVideo(WebContext ctx, Camera c, StreamInfo si, string role, string who)
        {
            string codec = si.Encoding == "H.265" ? "hevc" : "h264";
            var v = GetOrStartVideo(c, si, RelayQuality(role), codec, "copy");
            if (v == null) { Send(ctx, 503, "text/plain", Encoding.UTF8.GetBytes("the camera stream can't be opened right now")); return; }
            if (who != "CamWall") Log("relay: '" + Clean(who) + "' reads " + c.Name + " " + role);
            var resp = ctx.Response;
            try
            {
                resp.StatusCode = 200;
                resp.ContentType = "video/mp4";
                resp.SetHeader("Cache-Control", "no-store");
                var output = resp.OutputStream;
                bool initSent = false;
                long next = 0;
                var started = DateTime.UtcNow;
                while (Running && !ctx.Aborted && !v.Dead && !c.Removed)
                {
                    long seen;
                    lock (FrameSignal) seen = FrameCounter;
                    byte[] init; List<byte[]> frags; long fragBase;
                    lock (VideoLock) { init = v.Init; frags = new List<byte[]>(v.Frags); fragBase = v.FragBase; }
                    if (!initSent && init != null && frags.Count > 0)
                    {
                        output.Write(init, 0, init.Length);
                        initSent = true;
                        next = fragBase + frags.Count - 1;   // newest fragment: starts with a keyframe
                    }
                    if (initSent)
                    {
                        if (next < fragBase) next = fragBase;
                        for (; next < fragBase + frags.Count; next++) { var f = frags[(int)(next - fragBase)]; output.Write(f, 0, f.Length); }
                        output.Flush();
                    }
                    else if ((DateTime.UtcNow - started).TotalSeconds > 30) break;   // the camera never sent video
                    lock (FrameSignal) if (FrameCounter == seen) Monitor.Wait(FrameSignal, 2000);
                }
            }
            catch { }   // the reader went away
            finally { ReleaseVideo(v); try { resp.Abort(); } catch { } }
        }

        // Cameras without RTSP video: the JPEG pictures CamWall already pulls, as multipart MJPEG.
        static void ServeRelayMjpeg(WebContext ctx, Camera c, string who)
        {
            if (who != "CamWall") Log("relay: '" + Clean(who) + "' reads " + c.Name + " (pictures)");
            var resp = ctx.Response;
            Interlocked.Increment(ref c.JpegViewers);
            c.Wake.Set();
            try
            {
                resp.StatusCode = 200;
                resp.ContentType = "multipart/x-mixed-replace; boundary=camwallframe";
                resp.SetHeader("Cache-Control", "no-store");
                var output = resp.OutputStream;
                int sent = -1;
                while (Running && !ctx.Aborted && !c.Removed)
                {
                    long seen;
                    lock (FrameSignal) seen = FrameCounter;
                    byte[] jpg; int seq;
                    lock (c.Lock) { jpg = c.Jpeg; seq = c.Seq; }
                    if (jpg != null && seq != sent)
                    {
                        var h = Encoding.ASCII.GetBytes("--camwallframe\r\nContent-Type: image/jpeg\r\nContent-Length: " + jpg.Length + "\r\n\r\n");
                        output.Write(h, 0, h.Length); output.Write(jpg, 0, jpg.Length); output.Write(new byte[] { 13, 10 }, 0, 2);
                        output.Flush();
                        sent = seq;
                    }
                    lock (FrameSignal) if (FrameCounter == seen) Monitor.Wait(FrameSignal, 2000);
                }
            }
            catch { }
            finally { Interlocked.Decrement(ref c.JpegViewers); try { resp.Abort(); } catch { } }
        }
    }
}
