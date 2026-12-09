// CamWall.Core - the add-on side of pairing and the client that pulls data from CamWall.
//
// Both add-ons (CamWall NVR and CamWall AI) use this. CamWall is always the pairing hub and the source of the
// camera list, the account copy and the clock-offset log. An add-on:
//   - shows a pairing code and accepts CamWall's /api/pair and /api/pair/confirm (PairingCallee),
//   - stores paired peers (PeerStore), including the other add-on once CamWall introduces them,
//   - pulls cameras, accounts and offsets from CamWall and posts events back (CamWallClient),
//   - verifies incoming service calls with Svc.Verify(req, body, store.Find, out err).
// AddonServer (AddonServer.cs) wires these together for both add-ons: pairing routes, /open sign-on links, direct
// sign-in (POST /api/login against the encrypted account copy, AddonServer.SignIn), the sync loop (cameras and
// accounts are pulled at once after pairing and after an introduction, then every 60 s), the app's own signed
// routes (OnServiceCall(ctx, body, caller, name), false = not mine), and mDNS (Advertise: _camwall-nvr._tcp or
// _camwall-ai._tcp with TXT id, product, version, path; CamWall's "Find add-ons" browses for them).
//
// Service API contracts (CamWall 2.2). All calls are signed (Svc.Call); times are UTC epoch milliseconds in the
// SENDER's clock unless noted (the receiver converts with the measured Peer.ClockOffsetMs).
//
//   On CamWall (add-on -> CamWall):
//   GET  /api/svc/cameras?since=<version>  { ok, version, changed, tz, camwallVersion, clockAutoSync (CamWall's "Keep camera
//            clocks right", in every answer; the NVR sets clocks only while it is on), cameras:[{ id, name, ip, ptz,
//            tz, record, recordStream ("Sub"|"Main"|"Both"|"SD"), liveViaNvr, clockSync, hideOsd, deviceUrl (ONVIF device
//            service URL; also sent as "onvif" for early 2.2 add-ons),
//            source, streams:[{ key, role ("Main"|"Sub"|"Third"), encoding, width, height, rtsp, mjpeg, snapshot }],
//            user, pass (only to a caller on a local LAN, or when the admin allowed logins for that add-on),
//            loginsWithheld (true when they were left out) }] }
//   GET  /api/svc/accounts                 { ok, users:[{ user, role, ptz, perms[], salt, hash, stamp }] }
//            PBKDF2-SHA1 100,000 rounds, 32 bytes, base64url (Crypto.HashPassword). Loopback or local LAN only;
//            403 across a routed link (AREDN RF).
//   GET  /api/svc/clock-offsets?since=<ms> { ok, lines:[ CamWall's data/clock-offsets.jsonl records ] }
//   GET  /api/svc/peers                    { ok, peers:[{ id, kind, name, serviceUrl, viewerUrl, secret }] } (local LAN only)
//   GET  /api/svc/token?user=<name>[&for=<peerId>]  { ok, token, user, role, perms } a 5-minute sign-on token for
//            that CamWall user, signed for peer <for> (default: the caller). Check it with SignOn.Check(camwallPeer, t).
//   POST /api/svc/events  { events:[{ camera, label, severity ("Low"|"Medium"|"High"), icon?, text?, utc?, id?,
//            url? (path on the sender's viewer address, e.g. "/events/123") }] }  -> { ok, count }
//            CamWall keeps the latest event per camera for 24 hours (wall badge; High = banner).
//   POST /api/svc/clock   { readings:[{ camera, offsetMs (camera UTC minus NVR UTC), method ("onvif"|"rtcp"|
//            "isapi"|"dahua"|"manual"), tz?, measuredUtc?, syncedUtc?, error?,
//            readOn? (another channel of the same device whose reading this is) }] }  -> { ok, count }
//            Sent by the NVR while it is clock keeper; CamWall shows the readings in its Clock column. Also clockNote:
//            whether the NVR sets camera clocks now, and if not why ("Camera clocks not set: ...").
//
//   On CamWall (add-on -> CamWall), for add-ons that want CamWall's camera connection instead of their own:
//   GET  /api/svc/relays  same shape as the NVR's below; CamWall offers variant "source" only (the camera's own
//            stream passed through without re-encoding: fragmented MP4 for H.264/H.265, multipart JPEG otherwise).
//            URLs carry a signed token valid 5 minutes (call again to renew; a stream already open keeps going), never
//            a camera login. Answered only to add-ons on a local LAN unless the admin allows routed logins for that add-on.
//
//   On the NVR (CamWall -> NVR):
//   GET  /api/svc/relays  { ok, relays:[{ cameraId, stream ("Main"|"Sub"|"Third"), variant ("source"|"av1"|"hevc"|"h264"),
//            codec ("h264"|"hevc"|"av1"|"mjpeg"), url, width?, height?, kbps? }] }
//            "source" is the camera's stream passed through without re-encoding; the others are encoded once by the NVR
//            and shared by every viewer. CamWall uses these for cameras set to "Live video through the NVR": it copies
//            a variant the viewer's browser can decode at the viewer's tier (mesh viewers: about 640x360, 300-600 kbit/s)
//            and otherwise encodes from the "source" relay. The url must work without the camera's login (put any
//            short-lived access token in the url; CamWall re-reads the list every 60 seconds). This poll is also CamWall's
//            reachability check for the 15-minute clock-keeper handoff (any signed answer, even 404, counts).
//
//   On CamWall AI (CamWall -> AI):
//   GET  /api/svc/health  every 60 seconds (any signed answer counts as reachable).
//   GET  /api/svc/detections?cams=<id,id>  text/event-stream; each event's "data:" is
//            { cameraId, utcMs, w, h, tracks:[{ id, label, score, box:[x,y,w,h] (0-1 of the frame), zone, speedBhs }],
//              alerts:[{ alert, severity, trackIds, zone }] }   CamWall holds one subscription per camera being viewed
//            with overlays on (Svc.OpenStream) and fans it out to browsers.
//   GET  /api/svc/zones?cam=<id>  { ok, zones:[{ name, kind ("zone"|"line"|"door"), points:[[x,y],...] (0-1) }] }
//            CamWall re-reads it every 5 minutes while overlays are shown.
//   Live face watch (CamWall.Ai/FaceWatch.cs, docs/face-watch.md). Every call carries ?actor=<a 5-minute sign-on token
//   for the acting user (SignOn.Issue)>; CamWall checks face_search first and the AI checks it again in its account copy.
//   POST /api/svc/watch  { photo (base64 JPEG/PNG), label, purpose, basis ("missing_person"|"exigent"|"warrant"|
//            "court_order"|"consent"), reference }  -> { ok, watchId, expiresUtc } | { ok:false, reason }
//   GET  /api/svc/watches  { ok, watches:[{ id, label, ..., state, alerts:[{ id, camera, utc, score, state }] }], settings }
//   POST /api/svc/watch/<id>/confirm|dismiss { alertId };  .../end;  .../found;  .../renew { basis, reference } (admin)
//   GET  /api/svc/watch/<id>/thumb, /api/svc/watch/alert/<alertId>/crop   image/bmp
//   GET  /api/svc/watch-settings;  POST (admin) { threshold, government:"yes"|"no" };  GET /api/svc/watch-audit (admin)
//
//   On CamWall (AI -> CamWall), face watch alerts on their own path, never as badges (CamWall drops events flagged
//   faceMatch from /api/svc/events): POST /api/svc/watch-alerts { alerts:[{ id, watchId, label, camera, utc, score,
//            severity:"High", faceMatch:true, text }] } -> { ok, count }   shown only to users with face_search.
//
//   On the NVR (AI -> NVR):
//   GET  /api/svc/deployment  { ok, deployment: { id, name, isGovernment, agency, faceMode, faceBasis, faceRef } | null }
//   POST /api/svc/audit  { entries:[{ utc, user, action ("facewatch.*"), detail }] } -> { ok, stored }
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace CamWall
{
    // Persisted set of paired installs, plus this install's own id and kind.
    public class PeerStore
    {
        readonly object gate = new object();
        readonly Dictionary<string, Peer> peers = new Dictionary<string, Peer>(StringComparer.OrdinalIgnoreCase);
        readonly JsonCompat json = new JsonCompat();
        string file;
        public string MyId { get; private set; }
        public string MyKind { get; private set; }   // "nvr" or "ai"
        public Action<string> Log = delegate { };

        public void Load(string dataDir, string myKind)
        {
            MyKind = myKind;
            file = Path.Combine(dataDir, "peers.json");
            lock (gate)
            {
                if (File.Exists(file))
                    try
                    {
                        var d = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(file));
                        object v; MyId = d.TryGetValue("myId", out v) ? Convert.ToString(v) : null;
                        object pl;
                        if (d.TryGetValue("peers", out pl) && pl is List<object>)
                            foreach (var o in (List<object>)pl) { var p = Peer.FromDict(o as Dictionary<string, object>); if (p != null) peers[p.Id] = p; }
                    }
                    catch (Exception e) { Log("could not read peers.json: " + e.Message); }
                if (string.IsNullOrEmpty(MyId)) MyId = (myKind == "ai" ? "ai_" : "nvr_") + Crypto.NewToken(9);
            }
        }

        public void Save()
        {
            lock (gate)
            {
                var list = new List<object>();
                foreach (var p in peers.Values) list.Add(p.ToDict());
                var d = new Dictionary<string, object> { { "myId", MyId }, { "peers", list } };
                try
                {
                    string tmp = file + ".tmp";
                    File.WriteAllText(tmp, json.Serialize(d));
                    if (File.Exists(file)) File.Replace(tmp, file, null); else File.Move(tmp, file);
                }
                catch (Exception e) { Log("could not save peers.json: " + e.Message); }
            }
        }

        public Peer Find(string id) { lock (gate) { Peer p; return peers.TryGetValue(id ?? "", out p) ? p : null; } }
        public List<Peer> All() { lock (gate) return new List<Peer>(peers.Values); }
        public Peer CamWall() { lock (gate) foreach (var p in peers.Values) if (p.Kind == "camwall") return p; return null; }
        public Peer OfKind(string kind) { lock (gate) foreach (var p in peers.Values) if (p.Kind == kind) return p; return null; }
        public void Upsert(Peer p) { lock (gate) peers[p.Id] = p; Save(); }
        public void Remove(string id) { lock (gate) peers.Remove(id ?? ""); Save(); }
    }

    // Accepts pairing from CamWall. The add-on shows Code to the operator; CamWall sends it back out of band.
    public class PairingCallee
    {
        readonly object gate = new object();
        Pairing dh;
        string code, callerPub, callerId, callerKind, callerName, callerUrl;
        DateTime until;

        public string Kind, Name, ViewerUrl;   // this add-on's identity, set once at startup
        public Action<Peer> OnPaired;          // called with the fully-built CamWall peer once confirmed

        // Begin a pairing window and return the code to display (valid 5 minutes).
        public string Begin()
        {
            lock (gate)
            {
                dh = new Pairing();
                code = Pairing.NewCode();
                callerPub = callerId = null;
                until = DateTime.UtcNow.AddMinutes(5);
                return code;
            }
        }

        public bool Active { get { lock (gate) return code != null && DateTime.UtcNow < until; } }

        // POST /api/pair  { id, kind, name, pub } -> { id, kind, name, pub, viewerUrl, proof } or (null, error)
        public Dictionary<string, object> OnPair(Dictionary<string, object> b, string myId, string serviceUrlOfCaller, out string error)
        {
            lock (gate)
            {
                error = null;
                if (code == null || DateTime.UtcNow >= until) { error = "No pairing is in progress. Click Pair on the add-on first."; return null; }
                string theirPub = Str(b, "pub"), theirId = Str(b, "id"), theirKind = Str(b, "kind");
                if (string.IsNullOrEmpty(theirPub) || string.IsNullOrEmpty(theirId)) { error = "bad pairing request"; return null; }
                if (theirKind != "camwall") { error = "only CamWall can pair an add-on"; return null; }
                callerPub = theirPub; callerId = theirId; callerKind = theirKind; callerName = Str(b, "name");
                callerUrl = Str(b, "url") ?? serviceUrlOfCaller;   // CamWall tells us the address to call it back on
                byte[] secret = dh.Derive(theirPub, code, theirId, myId);
                return new Dictionary<string, object> {
                    { "id", myId }, { "kind", Kind }, { "name", Name }, { "pub", dh.PublicKey }, { "viewerUrl", ViewerUrl },
                    { "proof", Pairing.Proof(secret, "callee", theirPub, dh.PublicKey) } };
            }
        }

        // POST /api/pair/confirm { id, proof } -> stores the CamWall peer. The caller's service URL comes from where
        // the request originated (passed in), since CamWall doesn't advertise its own address to the add-on.
        public bool OnConfirm(Dictionary<string, object> b, string myId, string callerServiceUrl, out string error)
        {
            lock (gate)
            {
                error = null;
                if (callerPub == null || DateTime.UtcNow >= until) { error = "pairing expired"; return false; }
                if (Str(b, "id") != callerId) { error = "pairing id mismatch"; return false; }
                byte[] secret = dh.Derive(callerPub, code, callerId, myId);
                if (!Crypto.FixedEquals(Pairing.Proof(secret, "caller", callerPub, dh.PublicKey), Str(b, "proof"))) { error = "pairing proof failed"; return false; }
                string url = callerUrl ?? callerServiceUrl;
                var peer = new Peer { Id = callerId, Kind = "camwall", Name = callerName ?? "CamWall", ServiceUrl = url, ViewerUrl = url, Secret = secret };
                if (OnPaired != null) OnPaired(peer);
                code = null; callerPub = null;
                return true;
            }
        }

        static string Str(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : null; }
    }

    // Pulls cameras, the account copy and the clock-offset log from CamWall, and posts events.
    public class CamWallClient
    {
        readonly PeerStore store;
        readonly JsonCompat json = new JsonCompat();
        public long CamerasVersion;
        // CamWall's "Keep camera clocks right" from the last camera list: 1 on, 0 off, -1 not sent (CamWall before 2.2.1)
        public int CamWallClockAutoSync = -1;

        public CamWallClient(PeerStore store) { this.store = store; }

        public SvcResult GetCameras(out bool changed, out List<Dictionary<string, object>> cameras)
        {
            changed = false; cameras = new List<Dictionary<string, object>>();
            Peer cw = store.CamWall();
            if (cw == null) return new SvcResult { Error = "not paired with CamWall" };
            var r = Svc.Call(cw, store.MyId, "GET", "/api/svc/cameras?since=" + CamerasVersion, null);
            var d = Svc.JsonOf(r);
            if (r.Ok && d != null)
            {
                object ver; if (d.TryGetValue("version", out ver)) CamerasVersion = Convert.ToInt64(ver, CultureInfo.InvariantCulture);
                object ch; changed = d.TryGetValue("changed", out ch) && ch is bool && (bool)ch;
                object cs; CamWallClockAutoSync = d.TryGetValue("clockAutoSync", out cs) && cs is bool ? ((bool)cs ? 1 : 0) : -1;
                object cl; if (changed && d.TryGetValue("cameras", out cl) && cl is List<object>)
                    foreach (var o in (List<object>)cl) if (o is Dictionary<string, object>) cameras.Add((Dictionary<string, object>)o);
            }
            return r;
        }

        public SvcResult GetAccounts(out List<Dictionary<string, object>> users)
        {
            users = new List<Dictionary<string, object>>();
            Peer cw = store.CamWall();
            if (cw == null) return new SvcResult { Error = "not paired with CamWall" };
            var r = Svc.Call(cw, store.MyId, "GET", "/api/svc/accounts", null);
            var d = Svc.JsonOf(r);
            object ul; if (r.Ok && d != null && d.TryGetValue("users", out ul) && ul is List<object>)
                foreach (var o in (List<object>)ul) if (o is Dictionary<string, object>) users.Add((Dictionary<string, object>)o);
            return r;
        }

        public SvcResult GetClockOffsets(long sinceMs, out List<object> lines)
        {
            lines = new List<object>();
            Peer cw = store.CamWall();
            if (cw == null) return new SvcResult { Error = "not paired with CamWall" };
            var r = Svc.Call(cw, store.MyId, "GET", "/api/svc/clock-offsets?since=" + sinceMs, null);
            var d = Svc.JsonOf(r);
            object ll; if (r.Ok && d != null && d.TryGetValue("lines", out ll) && ll is List<object>) lines = (List<object>)ll;
            return r;
        }

        // NVR: change a camera's recording settings in CamWall (the camera list's owner) for a CamWall admin:
        // POST /api/svc/camera-record {camera, user, record, recordStream, recordMainWhen}. CamWall checks the user itself.
        public SvcResult PostCameraRecord(Dictionary<string, object> body)
        {
            Peer cw = store.CamWall();
            if (cw == null) return new SvcResult { Error = "not paired with CamWall" };
            return Svc.Call(cw, store.MyId, "POST", "/api/svc/camera-record", body);
        }

        // NVR, while clock keeper: POST /api/svc/clock { readings:[...] } (see the contract above).
        // An add-on tells CamWall the port it now runs on, and the ports it ran on before: CamWall moves its address
        // for this add-on only from one of those (POST /api/svc/address {port, ports}).
        public SvcResult PostAddress(int port, List<int> ports)
        {
            Peer cw = store.CamWall();
            if (cw == null) return new SvcResult { Error = "not paired with CamWall" };
            return Svc.Call(cw, store.MyId, "POST", "/api/svc/address", new Dictionary<string, object> { { "port", port }, { "ports", ports } });
        }

        public SvcResult PostClock(List<object> readings, string note = null)
        {
            Peer cw = store.CamWall();
            if (cw == null) return new SvcResult { Error = "not paired with CamWall" };
            var body = new Dictionary<string, object> { { "readings", readings } };
            if (note != null) body["clockNote"] = note;
            return Svc.Call(cw, store.MyId, "POST", "/api/svc/clock", body);
        }

        // The other paired add-ons, as CamWall lists them (the same data CamWall pushes to POST /api/svc/peers).
        public SvcResult GetPeers(out List<Dictionary<string, object>> peers)
        {
            peers = new List<Dictionary<string, object>>();
            Peer cw = store.CamWall();
            if (cw == null) return new SvcResult { Error = "not paired with CamWall" };
            var r = Svc.Call(cw, store.MyId, "GET", "/api/svc/peers", null);
            var d = Svc.JsonOf(r);
            object pl; if (r.Ok && d != null && d.TryGetValue("peers", out pl) && pl is List<object>)
                foreach (var o in (List<object>)pl) if (o is Dictionary<string, object>) peers.Add((Dictionary<string, object>)o);
            return r;
        }

        // A sign-on token for a CamWall user, to present to another add-on (forPeerId) or to this add-on itself (null).
        public SvcResult GetToken(string user, string forPeerId, out string token)
        {
            token = null;
            Peer cw = store.CamWall();
            if (cw == null) return new SvcResult { Error = "not paired with CamWall" };
            string q = "/api/svc/token?user=" + Uri.EscapeDataString(user ?? "") + (string.IsNullOrEmpty(forPeerId) ? "" : "&for=" + Uri.EscapeDataString(forPeerId));
            var r = Svc.Call(cw, store.MyId, "GET", q, null);
            var d = Svc.JsonOf(r);
            object t; if (r.Ok && d != null && d.TryGetValue("token", out t) && t != null) token = Convert.ToString(t, CultureInfo.InvariantCulture);
            return r;
        }

        public SvcResult PostEvents(List<object> events)
        {
            Peer cw = store.CamWall();
            if (cw == null) return new SvcResult { Error = "not paired with CamWall" };
            return Svc.Call(cw, store.MyId, "POST", "/api/svc/events", new Dictionary<string, object> { { "events", events } });
        }
    }
}
