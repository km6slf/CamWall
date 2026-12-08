// CamWall - pairing with the add-ons (CamWall NVR and CamWall AI) and the signed service API they call (2.2).
//
// CamWall is the hub: an admin pairs each add-on once, and CamWall introduces paired add-ons to each other so
// nobody pairs the NVR and CamWall AI by hand. The add-ons read the camera list, the account copy and the clock
// offsets from CamWall, and post events and (the NVR) camera clock readings back. Every call is signed (see
// CamWall.Core/Svc.cs, and the contracts in CamWall.Core/Addon.cs). The account copy, camera logins and
// introduction secrets are served only to an add-on on a local LAN (Net.OnLocalLan), never across a routed link
// such as an AREDN RF hop, where Part 97 forbids encryption and everything sent can be read.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace CamWall
{
    public static partial class Server
    {
        static readonly object PeersLock = new object();
        static readonly Dictionary<string, Peer> Peers = new Dictionary<string, Peer>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, PeerMeta> Meta = new Dictionary<string, PeerMeta>(StringComparer.OrdinalIgnoreCase);
        // bumped whenever the camera list changes, so add-ons cache cheaply. Starts from the clock, so a restart (with
        // cameras.json changed meanwhile) never repeats a version an add-on already holds.
        static long CamerasVersion = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        static byte[] IntroKey;            // derives the secret CamWall hands to each pair of add-ons it introduces
        static readonly AutoResetEvent AddonWake = new AutoResetEvent(false);
        static readonly DateTime StartedUtc = DateTime.UtcNow;
        static bool KeeperWasNvr;
        const int KeeperMinutes = 15;      // the NVR stays clock keeper this long after the last contact

        // CamWall's own notes about a paired add-on (kept in peers.json next to the peer itself)
        class PeerMeta
        {
            public bool AllowRoutedLogins;            // admin allowed camera logins to this add-on across a routed link
            public DateTime ContactUtc = DateTime.MinValue;   // last successful signed exchange, either direction
            public DateTime LastFindUtc = DateTime.MinValue;  // last search for it on other ports (Ports.Find)
            public string IntroNote = "";
            public bool Introduced;
            public List<Dictionary<string, object>> Relays = new List<Dictionary<string, object>>();   // NVR only
            public DateTime RelaysUtc = DateTime.MinValue;
        }

        static string PeersFile { get { return Path.Combine(DataDir, "peers.json"); } }
        public static string MyPeerId;   // this CamWall's id to the add-ons, created once

        static PeerMeta MetaOf(string id)
        {
            lock (PeersLock) { PeerMeta m; if (!Meta.TryGetValue(id ?? "", out m)) { m = new PeerMeta(); Meta[id ?? ""] = m; } return m; }
        }

        static void LoadPeers()
        {
            lock (PeersLock)
            {
                MyPeerId = S(Cfg, "peerId", null);
                string f = PeersFile;
                if (File.Exists(f))
                    try
                    {
                        var d = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(f));
                        MyPeerId = S(d, "myId", MyPeerId);
                        foreach (var o in Items(d, "peers"))
                        {
                            var p = Peer.FromDict(o);
                            if (p == null) { Log("an add-on's pairing secret can't be decrypted (copied from another computer?): pair it again"); continue; }
                            Peers[p.Id] = p;
                            var m = MetaOf(p.Id);
                            m.AllowRoutedLogins = B(o, "allowRoutedLogins", false);
                            m.ContactUtc = StartedUtc;   // a paired NVR stays clock keeper for 15 minutes after a restart
                        }
                        string k = Secrets.Unprotect(S(d, "introKey", null));
                        if (!string.IsNullOrEmpty(k)) IntroKey = Crypto.B64UrlDecode(k);
                    }
                    catch (Exception e) { Log("could not read peers.json: " + e.Message); }
                if (string.IsNullOrEmpty(MyPeerId)) MyPeerId = "cw_" + Crypto.NewToken(9);
                if (IntroKey == null || IntroKey.Length != 32) IntroKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
                if (Peers.Count > 0) Log("paired with " + Peers.Count + " add-on(s)");
            }
            KeeperWasNvr = NvrIsClockKeeper;
            StartThread(AddonLoop, "addons");
        }

        static void SavePeers()
        {
            lock (PeersLock)
            {
                var peers = new List<object>();
                foreach (var p in Peers.Values)
                {
                    var d = p.ToDict();
                    d["allowRoutedLogins"] = MetaOf(p.Id).AllowRoutedLogins;
                    peers.Add(d);
                }
                var all = new Dictionary<string, object> { { "myId", MyPeerId }, { "introKey", Secrets.Protect(Crypto.B64Url(IntroKey)) }, { "peers", peers } };
                try { WriteAtomic(PeersFile, Json.Serialize(all)); }
                catch (Exception e) { Log("could not save peers.json: " + e.Message); }
            }
        }

        static Peer FindPeer(string id) { lock (PeersLock) { Peer p; return Peers.TryGetValue(id ?? "", out p) ? p : null; } }
        static Peer PeerOfKind(string kind) { lock (PeersLock) foreach (var p in Peers.Values) if (p.Kind == kind) return p; return null; }
        static List<Peer> AllPeers() { lock (PeersLock) return new List<Peer>(Peers.Values); }

        public static void BumpCameras() { Interlocked.Increment(ref CamerasVersion); }

        public static bool NvrPaired { get { return PeerOfKind("nvr") != null; } }
        public static bool AiPaired { get { return PeerOfKind("ai") != null; } }

        static void Contact(Peer p) { var m = MetaOf(p.Id); lock (PeersLock) m.ContactUtc = DateTime.UtcNow; }

        static bool Reachable(Peer p)
        {
            if (p == null) return false;
            var m = MetaOf(p.Id);
            lock (PeersLock) return (DateTime.UtcNow - m.ContactUtc).TotalMinutes < KeeperMinutes;
        }

        // One clock keeper per site: the NVR while it is paired and was reached within the last 15 minutes.
        static bool NvrIsClockKeeper { get { return Reachable(PeerOfKind("nvr")); } }

        static string ClockKeeperNote()
        {
            var nvr = PeerOfKind("nvr");
            if (nvr == null) return "CamWall keeps camera clocks (no NVR is paired).";
            if (NvrIsClockKeeper)
            {
                string note = NvrClockNote;
                // an older NVR names only its own switch: say that CamWall's is off too
                if (!ClockAutoSync && (note == null || !note.Contains("off in CamWall")))
                {
                    const string nvrOnly = "off in this NVR's config.json (clockSync)";
                    if (note != null && note.Contains(nvrOnly)) note = note.Replace(nvrOnly, "off in CamWall (Settings > Time: Keep camera clocks right) and " + nvrOnly.Replace("off in this", "in this"));
                    else note = (note != null ? note + " " : "") + "Keep camera clocks right is off in CamWall (Settings > Time), so the NVR doesn't set camera clocks.";
                }
                return "The NVR '" + nvr.Name + "' keeps camera clocks while it is reachable; CamWall shows its readings." + (note != null ? " " + note : "");
            }
            return "The NVR '" + nvr.Name + "' hasn't been reachable for " + KeeperMinutes + " minutes: CamWall keeps camera clocks until it returns.";
        }

        // ------------------------------------------------------------ background: reachability, relays, introductions
        static void AddonLoop()
        {
            Thread.Sleep(5000);
            while (Running)
            {
                try { CheckPeers(); } catch (Exception e) { Log("add-on check failed: " + e.Message); }
                bool keeper = NvrIsClockKeeper;
                if (keeper != KeeperWasNvr)
                {
                    KeeperWasNvr = keeper;
                    Log(ClockKeeperNote());
                    if (!keeper) { lock (CamsLock) foreach (var c in Cams.Values) c.ClockDue = true; ClockWake.Set(); }
                }
                AddonWake.WaitOne(60000);
            }
        }

        static void CheckPeers()
        {
            bool reintroduce = false;
            foreach (var p in AllPeers())
            {
                bool before = Reachable(p);
                // Any signed answer (even 404 from an add-on that doesn't offer the call) proves it is there and paired.
                var r = Svc.Call(p, MyPeerId, "GET", p.Kind == "nvr" ? "/api/svc/relays" : "/api/svc/health", null, 15000);
                bool ok = r.Error == null && r.Status != 401 && r.Status != 403;
                if (ok) Contact(p);
                var m = MetaOf(p.Id);
                if (p.Kind == "nvr" && r.Ok)
                {
                    var d = Svc.JsonOf(r);
                    var l = Items(d, "relays");
                    lock (PeersLock) { m.Relays = l; m.RelaysUtc = DateTime.UtcNow; }
                }
                if (r.Error != null && DateTime.UtcNow - m.LastFindUtc > TimeSpan.FromMinutes(5))
                {
                    // no answer at all: it may have moved to another port while CamWall couldn't be told
                    m.LastFindUtc = DateTime.UtcNow;
                    var cand = Ports.Known(DataDir, p.Id); cand.AddRange(Ports.Usual(p.Kind));
                    string url = Ports.Find(p, MyPeerId, p.Kind == "nvr" ? "/api/svc/relays" : "/api/svc/health", cand);
                    if (url != null)
                    {
                        int op = PortOf(p.ServiceUrl);
                        lock (PeersLock) { string v = Ports.Moved(p.ViewerUrl, PortOf(url), new List<int> { op }); p.ServiceUrl = url; if (v != null) p.ViewerUrl = v; }
                        SavePeers();
                        Log("add-on '" + Clean(p.Name) + "' found again at " + url);
                        ok = true; Contact(p); reintroduce = true;
                    }
                }
                if (ok && (!before || !m.Introduced)) reintroduce = true;
                if (r.Status == 401) p.LastError = "the add-on doesn't recognise this CamWall: pair it again";
            }
            if (reintroduce) IntroducePeers();
        }

        // The NVR's relay for this camera's stream ("Main", "Sub"...), if it reported one in the last 3 minutes.
        static Dictionary<string, object> RelayFor(string camId, string role)
        {
            var nvr = PeerOfKind("nvr");
            if (nvr == null || !Reachable(nvr)) return null;
            var m = MetaOf(nvr.Id);
            lock (PeersLock)
            {
                if ((DateTime.UtcNow - m.RelaysUtc).TotalMinutes > 3) return null;
                Dictionary<string, object> any = null;
                foreach (var r in m.Relays)
                {
                    if (!string.Equals(S(r, "cameraId", S(r, "camera", "")), camId, StringComparison.OrdinalIgnoreCase) || S(r, "url", null) == null) continue;
                    if (role == null || string.Equals(S(r, "stream", ""), role, StringComparison.OrdinalIgnoreCase)) return r;
                    if (any == null) any = r;
                }
                return role == null ? any : null;
            }
        }

        static List<Dictionary<string, object>> RelaysFor(string camId)
        {
            var l = new List<Dictionary<string, object>>();
            var nvr = PeerOfKind("nvr");
            if (nvr == null || !Reachable(nvr)) return l;
            var m = MetaOf(nvr.Id);
            lock (PeersLock)
            {
                if ((DateTime.UtcNow - m.RelaysUtc).TotalMinutes > 3) return l;
                foreach (var r in m.Relays)
                    if (string.Equals(S(r, "cameraId", S(r, "camera", "")), camId, StringComparison.OrdinalIgnoreCase) && S(r, "url", null) != null) l.Add(r);
            }
            return l;
        }

        // ------------------------------------------------------------ pairing (CamWall is the caller)
        // The admin enters the add-on's service URL and the pairing code it shows. CamWall POSTs its public key to
        // the add-on, the add-on returns its own key and a proof, CamWall checks the proof and confirms.
        static string AdminPair(Dictionary<string, object> b, out object data)
        {
            data = null;
            string url = NormalizeAddonUrl(S(b, "url", ""));
            string code = S(b, "code", "");
            if (url.Length == 0) return "Enter the add-on's address.";
            if (Pairing.NormalizeCode(code).Length != 8) return "Enter the 8-character pairing code the add-on shows.";

            var dh = new Pairing();
            var hello = new Dictionary<string, object> { { "id", MyPeerId }, { "kind", "camwall" }, { "name", InstanceName() }, { "pub", dh.PublicKey },
                                                         { "url", OwnUrlFor(url) } };
            Peer tmp = new Peer { Id = "pairing", ServiceUrl = url, Secret = new byte[32] };
            var r = Svc.Call(tmp, MyPeerId, "POST", "/api/pair", hello, 15000);
            if (r.Error != null) return "Could not reach the add-on at " + url + ": " + r.Error;
            var resp = Svc.JsonOf(r);
            if (resp == null || !r.Ok) return "The add-on refused pairing" + (resp != null && resp.ContainsKey("error") ? ": " + S(resp, "error", "") : " (HTTP " + r.Status + ").");

            string peerId = S(resp, "id", ""), kind = S(resp, "kind", ""), peerPub = S(resp, "pub", ""), proof = S(resp, "proof", "");
            string name = S(resp, "name", kind);
            if (kind != "nvr" && kind != "ai") return "This doesn't look like a CamWall add-on (kind '" + kind + "').";
            if (peerId.Length == 0 || peerPub.Length == 0) return "The add-on's answer was incomplete.";
            byte[] secret;
            try { secret = dh.Derive(peerPub, code, MyPeerId, peerId); } catch { return "The add-on's key couldn't be read."; }
            if (!Crypto.FixedEquals(Pairing.Proof(secret, "callee", dh.PublicKey, peerPub), proof))
                return "The pairing code didn't match. Check the code the add-on shows and try again.";

            // Prove to the add-on that we derived the same secret, then it is paired.
            string viewer = S(resp, "viewerUrl", null);
            if (string.IsNullOrEmpty(viewer)) viewer = S(b, "viewerUrl", null);   // one-click pairing on this computer suggests its LAN address
            var peer = new Peer { Id = peerId, Kind = kind, Name = name, ServiceUrl = url, ViewerUrl = string.IsNullOrEmpty(viewer) ? url : viewer.TrimEnd('/'), Secret = secret };
            var confirm = new Dictionary<string, object> { { "id", MyPeerId }, { "proof", Pairing.Proof(secret, "caller", dh.PublicKey, peerPub) } };
            var cr = Svc.Call(peer, MyPeerId, "POST", "/api/pair/confirm", confirm, 15000);
            if (!cr.Ok) return "The add-on did not confirm pairing" + (cr.Error != null ? ": " + cr.Error : " (HTTP " + cr.Status + ").");

            lock (PeersLock) Peers[peer.Id] = peer;
            Contact(peer);
            SavePeers();
            Log("paired with " + kind + " add-on '" + Clean(name) + "' at " + url);
            if (kind == "nvr") { KeeperWasNvr = true; Log(ClockKeeperNote()); }
            StartThread(delegate { IntroducePeers(); AddonWake.Set(); }, "introduce");
            data = PeerDict(peer);
            return null;
        }

        static string NormalizeAddonUrl(string url)
        {
            url = (url ?? "").Trim().TrimEnd('/');
            if (url.Length == 0) return "";
            if (!url.StartsWith("http://") && !url.StartsWith("https://")) url = "http://" + url;
            Uri u;
            if (!Uri.TryCreate(url, UriKind.Absolute, out u)) return "";
            return u.GetLeftPart(UriPartial.Authority);
        }

        // The address the add-on should use to call CamWall back: our local address on the way to it.
        static string OwnUrlFor(string addonUrl)
        {
            try
            {
                var host = new Uri(addonUrl).Host;
                var local = Net.LocalAddressTo(host.Trim('[', ']'));
                if (local == null || IPAddress.IsLoopback(local) || host == "localhost" || host == "127.0.0.1") return "http://127.0.0.1:" + RunPort;
                return "http://" + Net.UrlHost(local) + ":" + RunPort;
            }
            catch { return "http://127.0.0.1:" + RunPort; }
        }

        static string AdminUnpair(Dictionary<string, object> b)
        {
            string id = S(b, "id", "");
            Peer p = FindPeer(id);
            if (p == null) return "No such add-on.";
            lock (PeersLock) { Peers.Remove(id); Meta.Remove(id); }
            SavePeers();
            Log("unpaired add-on '" + Clean(p.Name) + "'" + (p.Kind == "nvr" ? "; CamWall keeps camera clocks again" : ""));
            if (p.Kind == "nvr") { lock (CamsLock) foreach (var c in Cams.Values) c.ClockDue = true; ClockWake.Set(); }
            StartThread(IntroducePeers, "introduce");   // the others forget it
            return null;
        }

        static string AdminAddonUpdate(Dictionary<string, object> b)
        {
            Peer p = FindPeer(S(b, "id", ""));
            if (p == null) return "No such add-on.";
            string viewer = S(b, "viewerUrl", p.ViewerUrl ?? "").Trim();
            string service = S(b, "serviceUrl", p.ServiceUrl ?? "").Trim();
            viewer = viewer.Length == 0 ? NormalizeAddonUrl(service) : NormalizeAddonUrl(viewer);
            service = NormalizeAddonUrl(service);
            if (service.Length == 0) return "Enter the address CamWall uses to reach the add-on.";
            if (viewer.Length == 0) return "The viewer address isn't a valid http:// address.";
            lock (PeersLock) { p.ViewerUrl = viewer; p.ServiceUrl = service; }
            MetaOf(p.Id).AllowRoutedLogins = B(b, "allowRoutedLogins", MetaOf(p.Id).AllowRoutedLogins);
            SavePeers();
            Log("add-on '" + Clean(p.Name) + "': service " + service + ", viewers open " + viewer);
            StartThread(delegate { IntroducePeers(); AddonWake.Set(); }, "introduce");
            return null;
        }

        static string AdminAddonIntroduce(out object data)
        {
            CheckPeers();
            IntroducePeers();
            data = PeerList();
            return null;
        }

        // The secret for one pair of add-ons: the same whichever side asks, so each can verify the other's calls.
        static byte[] PairSecret(string a, string b)
        {
            string x = string.CompareOrdinal(a, b) < 0 ? a + "|" + b : b + "|" + a;
            return Crypto.B64UrlDecode(Crypto.Hmac(IntroKey, "introduce|" + x));
        }

        static List<object> PeersFor(Peer p)
        {
            var others = new List<object>();
            foreach (var q in AllPeers())
            {
                if (q.Id == p.Id || q.Kind == p.Kind) continue;   // an NVR needs CamWall AI, and the other way round
                others.Add(new Dictionary<string, object> {
                    { "id", q.Id }, { "kind", q.Kind }, { "name", q.Name }, { "serviceUrl", q.ServiceUrl }, { "viewerUrl", q.ViewerUrl },
                    { "secret", Crypto.B64Url(PairSecret(p.Id, q.Id)) } });
            }
            return others;
        }

        // Tell each paired add-on about the others, so they can call each other directly (NVR <-> CamWall AI). The
        // introduction secret is sent in clear (Part 97: no encryption on RF), so only to add-ons on a local LAN,
        // unless config.json says "introduceAcrossRoutedLinks": true.
        static void IntroducePeers()
        {
            bool anyLink = B(Cfg, "introduceAcrossRoutedLinks", false);
            foreach (var p in AllPeers())
            {
                var m = MetaOf(p.Id);
                var ip = Net.HostAddress(p.ServiceUrl);
                if (!anyLink && !Net.OnLocalLan(ip))
                {
                    m.Introduced = false;
                    m.IntroNote = "not introduced: it is across a routed link (introduce from a CamWall on its LAN)";
                    continue;
                }
                var r = Introduce(p);
                if (r.Ok) continue;
                // no answer at all (the add-on restarting, say): try again a few times over about 30 s before logging
                if (r.Status == 0) RetryIntroduction(p);
                else Log("could not introduce peers to '" + Clean(p.Name) + "': " + (r.Error ?? "HTTP " + r.Status));
            }
        }

        static SvcResult Introduce(Peer p)
        {
            var m = MetaOf(p.Id);
            var r = Svc.Call(p, MyPeerId, "POST", "/api/svc/peers", new Dictionary<string, object> { { "peers", PeersFor(p) },
                { "camwallPort", RunPort }, { "camwallPorts", PortHistory } }, 10000);
            m.Introduced = r.Ok;
            m.IntroNote = r.Ok ? "" : "introduction failed: " + (r.Error ?? "HTTP " + r.Status);
            if (r.Ok) Contact(p);
            return r;
        }

        static readonly HashSet<string> IntroRetrying = new HashSet<string>();

        static void RetryIntroduction(Peer p)
        {
            lock (IntroRetrying) if (!IntroRetrying.Add(p.Id)) return;
            StartThread(delegate
            {
                SvcResult r = null;
                try
                {
                    foreach (int wait in new[] { 5, 10, 15 })
                    {
                        Thread.Sleep(wait * 1000);
                        var now = AllPeers().Find(x => x.Id == p.Id);
                        if (now == null) return;   // unpaired meanwhile
                        r = Introduce(now);
                        if (r.Ok) return;
                        if (r.Status != 0) break;
                    }
                    if (r != null) Log("could not introduce peers to '" + Clean(p.Name) + "' (tried for 30 s): " + (r.Error ?? "HTTP " + r.Status));
                }
                finally { lock (IntroRetrying) IntroRetrying.Remove(p.Id); }
            }, "introduce-retry");
        }

        static string InstanceName()
        {
            string n = S(Cfg, "instanceName", null);
            return !string.IsNullOrEmpty(n) ? n : "CamWall on " + Environment.MachineName;
        }

        static Dictionary<string, object> PeerDict(Peer p)
        {
            var m = MetaOf(p.Id);
            int relays; lock (PeersLock) relays = m.Relays.Count;
            return new Dictionary<string, object> {
                { "id", p.Id }, { "kind", p.Kind }, { "name", p.Name }, { "serviceUrl", p.ServiceUrl }, { "viewerUrl", p.ViewerUrl },
                { "lastSeenSec", m.ContactUtc == DateTime.MinValue ? -1 : (int)(DateTime.UtcNow - m.ContactUtc).TotalSeconds },
                { "reachable", Reachable(p) }, { "clockOffsetMs", p.ClockOffsetMs }, { "error", p.LastError },
                { "introduced", m.Introduced }, { "introNote", m.IntroNote }, { "allowRoutedLogins", m.AllowRoutedLogins },
                { "localLan", Net.OnLocalLan(Net.HostAddress(p.ServiceUrl)) }, { "relays", relays },
                { "clockKeeper", p.Kind == "nvr" && NvrIsClockKeeper } };
        }

        static List<object> PeerList()
        {
            var list = new List<object>();
            foreach (var p in AllPeers()) list.Add(PeerDict(p));
            return list;
        }

        // ------------------------------------------------------------ discovery (mDNS _camwall-nvr._tcp, _camwall-ai._tcp)
        // Add-ons found on the LAN (mDNS) and on this computer (its usual ports, and any port mDNS reported for it).
        // Each entry: kind, name, url (what a person would open), port, id, version, thisComputer (pairable in one
        // click), paired (with this CamWall), pairedElsewhere (with another CamWall: pairing here adds this one).
        const int NvrDefaultPort = 8089, AiDefaultPort = 8090;

        static string AdminAddonDiscover(out object data)
        {
            var list = new List<Dictionary<string, object>>();
            var lan = Net.MainLanAddress();
            foreach (var f in Mdns.Browse(new[] { "_camwall-nvr._tcp.local", "_camwall-ai._tcp.local" }, 2500))
            {
                bool mine = Net.IsThisComputer(f.Address);
                string id = f.Txt.ContainsKey("id") ? f.Txt["id"] : null;
                // one entry per add-on: mDNS answers once per network it announces on
                if (id != null && list.Exists(x => (string)x["id"] == id)) continue;
                list.Add(new Dictionary<string, object> {
                    { "kind", f.Type.StartsWith("_camwall-nvr") ? "nvr" : "ai" }, { "name", f.Label }, { "port", f.Port }, { "id", id },
                    { "url", "http://" + Net.UrlHost(mine && lan != null ? lan : f.Address) + ":" + f.Port },
                    { "version", f.Txt.ContainsKey("version") ? f.Txt["version"] : null }, { "thisComputer", mine }, { "pairedElsewhere", false } });
            }

            // This computer: ask each candidate port directly, which also works when mDNS is off or blocked.
            var ports = new List<int> { NvrDefaultPort, AiDefaultPort };
            for (int k = 1; k <= 3; k++) { ports.Add(NvrDefaultPort + 10 * k); ports.Add(AiDefaultPort + 10 * k); }   // where they go when their port is taken
            foreach (var e in list) if ((bool)e["thisComputer"] && !ports.Contains((int)e["port"])) ports.Add((int)e["port"]);
            foreach (int port in ports)
            {
                if (port == RunPort) continue;
                var st = LocalAddonStatus(port);
                if (st == null) continue;
                string product = S(st, "product", ""), id = S(st, "id", null);
                string kind = product == "CamWall NVR" ? "nvr" : product == "CamWall AI" ? "ai" : null;
                if (kind == null) continue;
                var e = list.Find(x => (id != null && (string)x["id"] == id) || ((bool)x["thisComputer"] && (int)x["port"] == port));
                if (e == null)
                {
                    e = new Dictionary<string, object> { { "kind", kind }, { "name", product + " on this computer" }, { "port", port }, { "id", id },
                        { "url", "http://" + (lan != null ? Net.UrlHost(lan) : "127.0.0.1") + ":" + port }, { "version", S(st, "version", null) } };
                    list.Add(e);
                }
                e["thisComputer"] = true;
                if (id != null) e["id"] = id;
                e["pairedElsewhere"] = B(st, "paired", false);   // corrected below if the CamWall it's paired with is this one
            }

            foreach (var e in list)
            {
                bool paired = false;
                foreach (var p in AllPeers())
                {
                    if (e["id"] != null && p.Id == (string)e["id"]) paired = true;
                    else if (string.Equals(p.ServiceUrl, (string)e["url"], StringComparison.OrdinalIgnoreCase)) paired = true;
                    else if ((bool)e["thisComputer"] && p.Kind == (string)e["kind"] && PortOf(p.ServiceUrl) == (int)e["port"] && Net.IsThisComputer(Net.HostAddress(p.ServiceUrl))) paired = true;
                }
                e["paired"] = paired;
                if (paired) e["pairedElsewhere"] = false;
            }
            list.Sort((a, b) => ((bool)b["thisComputer"]).CompareTo((bool)a["thisComputer"]) != 0 ? ((bool)b["thisComputer"]).CompareTo((bool)a["thisComputer"])
                                                                                              : string.Compare((string)a["kind"], (string)b["kind"], StringComparison.Ordinal));
            data = list;
            return null;
        }

        // when the NVR keeps the main stream (it records it throughout and drops the parts no trigger needs)
        static string MainWhen(string v) { return v == "motion" || v == "alerts" || v == "either" ? v : "always"; }

        static int PortOf(string url) { Uri u; return Uri.TryCreate(url ?? "", UriKind.Absolute, out u) ? u.Port : -1; }

        // GET http://127.0.0.1:<port>/api/status (unsigned and public on both add-ons), or null if nothing answers.
        static Dictionary<string, object> LocalAddonStatus(int port)
        {
            var tmp = new Peer { Id = "probe", ServiceUrl = "http://127.0.0.1:" + port, Secret = new byte[32] };
            var r = Svc.Call(tmp, MyPeerId, "GET", "/api/status", null, 2000);
            return r.Ok ? Svc.JsonOf(r) : null;
        }

        // One-click pairing for an add-on on this computer. The add-on hands its pairing code only to a request from
        // its own computer (/api/pair/code is loopback-only), so CamWall can ask for it itself: anyone able to do
        // that could already read the code off the add-on's screen. Add-ons elsewhere still need the code typed in.
        static string AdminPairLocal(Dictionary<string, object> b, out object data)
        {
            data = null;
            int port = (int)I(b, "port", 0);
            if (port <= 0 || port > 65535) port = PortOf(NormalizeAddonUrl(S(b, "url", "")));
            if (port <= 0) return "Which add-on? Its port is missing.";
            var st = LocalAddonStatus(port);
            if (st == null) return "No add-on answers on this computer at port " + port + ". Is it running?";
            string loop = "http://127.0.0.1:" + port;
            var tmp = new Peer { Id = "pairing", ServiceUrl = loop, Secret = new byte[32] };
            var r = Svc.Call(tmp, MyPeerId, "GET", "/api/pair/code", null, 5000);
            var d = Svc.JsonOf(r);
            string code = d == null ? null : S(d, "code", null);
            if (!r.Ok || string.IsNullOrEmpty(code))
                return "The add-on didn't give a pairing code" + (d != null && d.ContainsKey("error") ? ": " + S(d, "error", "") : " (HTTP " + r.Status + ")") + ".";
            // CamWall calls it on loopback; browsers on other computers open it at this computer's LAN address.
            var lan = Net.MainLanAddress();
            var pb = new Dictionary<string, object> { { "url", loop }, { "code", code } };
            if (lan != null) pb["viewerUrl"] = "http://" + Net.UrlHost(lan) + ":" + port;
            return AdminPair(pb, out data);
        }

        // ------------------------------------------------------------ the service API (add-ons are the callers)
        // Routed from Handle() for paths under /api/svc/. Returns true if it handled the request.
        static bool HandleService(WebContext ctx, string path)
        {
            byte[] body = ReadRawBody(ctx);
            string error;
            Peer caller = Svc.Verify(ctx.Request, body, FindPeer, out error);
            Svc.StampTime(ctx.Response);
            if (caller == null) { SendJson(ctx, 401, Err(error)); return true; }
            Contact(caller);

            bool lan = Net.OnLocalLan(ctx.Request.RemoteAddress);
            bool post = ctx.Request.HttpMethod == "POST";
            switch (path)
            {
                case "cameras": SvcCameras(ctx, lan || MetaOf(caller.Id).AllowRoutedLogins); return true;
                case "accounts":
                    if (!lan) { SendJson(ctx, 403, Err("The account copy is served only on a local LAN, not across a routed link.")); return true; }
                    SvcAccounts(ctx); return true;
                case "clock-offsets": SvcClockOffsets(ctx); return true;
                case "peers":
                    if (!lan && !B(Cfg, "introduceAcrossRoutedLinks", false)) { SendJson(ctx, 403, Err("Introductions are served only on a local LAN.")); return true; }
                    SendJson(ctx, 200, new Dictionary<string, object> { { "ok", true }, { "peers", PeersFor(caller) } }); return true;
                case "token": SvcToken(ctx, caller); return true;
                case "relays": SvcRelays(ctx, caller, lan || MetaOf(caller.Id).AllowRoutedLogins); return true;
                case "events":
                    if (!post) { SendJson(ctx, 405, Err("POST required")); return true; }
                    SvcEvents(ctx, caller, body); return true;
                case "address":
                    if (!post) { SendJson(ctx, 405, Err("POST required")); return true; }
                    SvcAddress(ctx, caller, body); return true;
                case "camera-record":
                    if (!post) { SendJson(ctx, 405, Err("POST required")); return true; }
                    SvcCameraRecord(ctx, caller, body); return true;
                case "watch-alerts":
                    if (!post) { SendJson(ctx, 405, Err("POST required")); return true; }
                    SvcWatchAlerts(ctx, caller, body); return true;
                case "clock":
                    if (!post) { SendJson(ctx, 405, Err("POST required")); return true; }
                    SvcClock(ctx, caller, body); return true;
                default: SendJson(ctx, 404, Err("unknown service call")); return true;
            }
        }

        static void SvcCameras(WebContext ctx, bool logins)
        {
            long since;
            long.TryParse(ctx.Request.QueryString["since"] ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out since);
            long ver = Interlocked.Read(ref CamerasVersion);
            var cams = new List<object>();
            if (ver != since)
            {
                List<Camera> list;
                lock (CamsLock) list = new List<Camera>(Cams.Values);
                foreach (var c in list)
                    lock (c.Lock)
                    {
                        var streams = new List<object>();
                        foreach (var s in c.Streams)
                            if (s.Role != OtherChannelRole)   // another channel's streams aren't this camera's
                            streams.Add(new Dictionary<string, object> {
                                { "key", s.Key }, { "role", s.Role }, { "encoding", s.Encoding },
                                { "width", s.Width }, { "height", s.Height }, { "rtsp", s.Rtsp }, { "mjpeg", s.Mjpeg }, { "snapshot", s.Snapshot } });
                        var d = new Dictionary<string, object> {
                            { "id", c.Id }, { "name", c.Name }, { "ip", c.Ip }, { "ptz", c.Ptz }, { "tz", c.ClockTz }, { "source", c.Source },
                            { "onvif", c.DeviceUrl }, { "deviceUrl", c.DeviceUrl }, { "media", c.MediaUrl }, { "clockApi", c.ClockApi }, { "clockSync", c.ClockSync }, { "hideOsd", c.HideOsd },
                            { "record", c.Record }, { "recordStream", c.RecordStream }, { "recordMainWhen", c.RecordMainWhen }, { "liveViaNvr", c.LiveViaNvr }, { "speed", c.Speed },
                            { "recordAudio", c.RecordAudio }, { "channel", c.Channel },
                            { "wallStream", c.WallStream }, { "focusStream", c.FocusStream }, { "streams", streams } };
                        // Camera logins only on a local LAN: across a routed link they would travel in clear.
                        if (logins) { d["user"] = c.User; d["pass"] = c.Pass; }
                        else d["loginsWithheld"] = true;
                        cams.Add(d);
                    }
            }
            SendJson(ctx, 200, new Dictionary<string, object> {
                { "ok", true }, { "version", ver }, { "changed", ver != since }, { "cameras", cams },
                { "tz", TimeZoneInfo.Local.Id }, { "camwallVersion", Version },
                // "Keep camera clocks right" (Settings > Time): the NVR, as clock keeper, sets clocks only while this is on
                { "clockAutoSync", ClockAutoSync } });
        }

        static void SvcAccounts(WebContext ctx)
        {
            var users = new List<object>();
            lock (SettingsLock)
                foreach (var u in Users)
                    users.Add(new Dictionary<string, object> {
                        { "user", u.Name }, { "role", u.Role }, { "ptz", u.Role == "admin" || u.Ptz }, { "perms", new List<string>(PermsOf(u)) },
                        { "salt", u.Salt }, { "hash", u.Hash }, { "stamp", u.Stamp } });
            SendJson(ctx, 200, new Dictionary<string, object> { { "ok", true }, { "users", users }, { "hash", "pbkdf2-sha1-100000-32" } });
        }

        static void SvcClockOffsets(WebContext ctx)
        {
            long since;
            long.TryParse(ctx.Request.QueryString["since"] ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out since);
            SendJson(ctx, 200, new Dictionary<string, object> { { "ok", true }, { "lines", ClockOffsetsSince(since) } });
        }

        // A 5-minute sign-on token for a CamWall user (?user=), for the caller or for another paired add-on (?for=).
        // ?session=<CamWall cookie> is still accepted (early 2.2 builds).
        static void SvcToken(WebContext ctx, Peer caller)
        {
            var q = ctx.Request.QueryString;
            UserAcct u = q["user"] != null ? FindUser(q["user"]) : q["session"] != null ? UserFromCookie(q["session"]) : null;
            if (u == null) { SendJson(ctx, 404, Err("no such user")); return; }
            Peer to = string.IsNullOrEmpty(q["for"]) ? caller : FindPeer(q["for"]);
            if (to == null) { SendJson(ctx, 404, Err("no such add-on")); return; }
            var perms = new List<string>(PermsOf(u));
            string token = SignOn.Issue(to, u.Name, u.Role, perms, 300);
            SendJson(ctx, 200, new Dictionary<string, object> { { "ok", true }, { "token", token }, { "user", u.Name }, { "role", u.Role }, { "perms", perms } });
        }

        static string Cut(string s, int max) { if (s == null) return null; s = s.Replace('\n', ' ').Replace('\r', ' '); return s.Length > max ? s.Substring(0, max) : s; }

        static string Severity(string s)
        {
            switch ((s ?? "").ToLowerInvariant())
            {
                case "high": case "critical": return "High";
                case "medium": case "warn": case "warning": return "Medium";
                default: return "Low";
            }
        }

        // An add-on reported events: keep the latest per camera (24 hours, memory only) for the wall's badges, and every one
        // for the Alerts sidebar.
        static void SvcEvents(WebContext ctx, Peer caller, byte[] body)
        {
            var events = Items(ParseJson(body), "events");
            int used = 0;
            foreach (var e in events)
            {
                if (B(e, "faceMatch", false)) continue;   // face watch matches go to face_search users only (/api/svc/watch-alerts), never to badges
                var c = Find(S(e, "camera", S(e, "cameraId", "")));
                if (c == null) continue;
                DateTime at = DateTime.UtcNow;
                object uv;
                if (e.TryGetValue("utc", out uv) && uv != null)
                    try { at = DateTime.UnixEpoch.AddMilliseconds(Convert.ToInt64(uv, CultureInfo.InvariantCulture) - caller.ClockOffsetMs); } catch { }
                if (at > DateTime.UtcNow.AddMinutes(1)) at = DateTime.UtcNow;
                string url = S(e, "url", null);
                if (url != null && !url.StartsWith("/")) url = null;   // a path on the add-on's viewer address only
                // every event goes to the wall's Alerts list (CamWall.Alerts.cs); the badge shows the latest only
                if (AddWallAlert(caller, c, Cut(S(e, "id", null), 80), Cut(S(e, "label", "event"), 60), Severity(S(e, "severity", null)),
                             Cut(S(e, "text", null), 300), Cut(S(e, "icon", null), 8), (long)(at - DateTime.UnixEpoch).TotalMilliseconds)) used++;
                if (B(e, "logOnly", false)) continue;   // a minor alert (e.g. one person running): the Alerts list only, no badge or banner
                lock (c.Lock)
                {
                    if (at < c.EventUtc) continue;   // older than what we show
                    c.EventLabel = Cut(S(e, "label", "event"), 60);
                    c.EventIcon = Cut(S(e, "icon", null), 8);
                    c.EventSeverity = Severity(S(e, "severity", null));
                    c.EventText = Cut(S(e, "text", null), 300);
                    c.EventId = Cut(S(e, "id", null), 80);
                    c.EventFrom = caller.Kind;
                    c.EventUrl = url;
                    c.EventUtc = at;
                }
            }
            if (used > 0 && events.Count < 20)
                foreach (var e in events) if (Severity(S(e, "severity", null)) == "High" && !B(e, "logOnly", false)) Log("HIGH event from '" + Clean(caller.Name) + "' on " + Clean(S(e, "camera", "")) + ": " + Clean(S(e, "label", "")));
            SendJson(ctx, 200, new Dictionary<string, object> { { "ok", true }, { "count", used } });
        }

        // An add-on now runs on another port (changed in its settings, or its usual port was taken): move this CamWall's
        // addresses for it, but only from a port it says it ran on, so a hand-set address (proxy, port forward) stays.
        static void SvcAddress(WebContext ctx, Peer caller, byte[] body)
        {
            var b = ParseJson(body);
            int port = (int)I(b, "port", 0);
            var olds = Ports.IntList(b.ContainsKey("ports") ? b["ports"] : null);
            if (port < 1 || port > 65535) { SendJson(ctx, 400, Err("bad port")); return; }
            Ports.Remember(DataDir, caller.Id, olds);
            string s, v;
            lock (PeersLock)
            {
                s = Ports.Moved(caller.ServiceUrl, port, olds); v = Ports.Moved(caller.ViewerUrl, port, olds);
                if (s != null) caller.ServiceUrl = s;
                if (v != null) caller.ViewerUrl = v;
            }
            if (s != null || v != null)
            {
                SavePeers();
                Log("add-on '" + Clean(caller.Name) + "' now on port " + port + ": " + caller.ServiceUrl);
                StartThread(delegate { IntroducePeers(); AddonWake.Set(); }, "introduce");   // the other add-ons learn the new address
            }
            SendJson(ctx, 200, new Dictionary<string, object> { { "ok", true }, { "serviceUrl", caller.ServiceUrl } });
        }

        // The NVR changes a camera's recording settings for one of CamWall's admins (checked here, in CamWall's own
        // accounts). The same fields as the camera editor's CamWall NVR section; the change reaches the add-ons as a new
        // camera-list version.
        static void SvcCameraRecord(WebContext ctx, Peer caller, byte[] body)
        {
            if (caller.Kind != "nvr") { SendJson(ctx, 403, Err("only the NVR changes recording settings")); return; }
            var b = ParseJson(body);
            string user = S(b, "user", "");
            var u = FindUser(user);
            if (!IsAdmin(u) && AuthRequired()) { SendJson(ctx, 403, Err("Only CamWall admins change what is recorded.")); return; }
            var c = Find(S(b, "camera", ""));
            if (c == null) { SendJson(ctx, 404, Err("no such camera")); return; }
            if (B(b, "record", false) && SnapshotOnly(c)) { SendJson(ctx, 400, Err(SnapshotOnlyNote)); return; }
            if (b.ContainsKey("record")) c.Record = B(b, "record", c.Record);
            if (b.ContainsKey("recordStream")) { string rs = S(b, "recordStream", c.RecordStream); c.RecordStream = (rs == "Main" || rs == "Both" || rs == "SD") ? rs : "Sub"; }
            if (b.ContainsKey("recordMainWhen")) c.RecordMainWhen = MainWhen(S(b, "recordMainWhen", c.RecordMainWhen));
            if (b.ContainsKey("recordAudio")) c.RecordAudio = B(b, "recordAudio", c.RecordAudio);
            SaveState(); BumpCameras();
            Log("camera " + Clean(c.Name) + ": recording set from the NVR by '" + Clean(user) + "': " + (c.Record ? c.RecordStream + ", keep main " + c.RecordMainWhen + (c.RecordAudio ? ", with audio" : "") : "off"));
            SendJson(ctx, 200, new Dictionary<string, object> { { "ok", true }, { "record", c.Record }, { "recordStream", c.RecordStream }, { "recordMainWhen", c.RecordMainWhen }, { "recordAudio", c.RecordAudio } });
        }

        // What the NVR, as clock keeper, says about setting camera clocks ("Camera clocks not set: ..."), or null.
        static string NvrClockNote;

        // The NVR, as clock keeper, reports its readings of the camera clocks.
        static void SvcClock(WebContext ctx, Peer caller, byte[] body)
        {
            if (caller.Kind != "nvr") { SendJson(ctx, 403, Err("only the NVR keeps camera clocks")); return; }
            var bd = ParseJson(body);
            string note = S(bd, "clockNote", null);
            if (note != null) { note = System.Text.RegularExpressions.Regex.Replace(note, @"[\x00-\x1f\x7f]", " "); NvrClockNote = "NVR: " + (note.Length > 300 ? note.Substring(0, 300) : note); }
            var readings = Items(bd, "readings");
            int used = 0;
            foreach (var r in readings)
            {
                var c = Find(S(r, "camera", S(r, "cameraId", "")));
                if (c == null) continue;
                DateTime synced = DateTime.MinValue;
                object sv;
                if (r.TryGetValue("syncedUtc", out sv) && sv != null)
                    try { synced = DateTime.UnixEpoch.AddMilliseconds(Convert.ToInt64(sv, CultureInfo.InvariantCulture) - caller.ClockOffsetMs); } catch { }
                lock (c.Lock) { c.NvrClock = r; c.NvrClockUtc = DateTime.UtcNow; if (synced != DateTime.MinValue) c.NvrClockSyncedUtc = synced; }
                used++;
            }
            SendJson(ctx, 200, new Dictionary<string, object> { { "ok", true }, { "count", used } });
        }

        static byte[] ReadRawBody(WebContext ctx)
        {
            using (var ms = new MemoryStream())
            {
                var buf = new byte[8192]; int n;
                while ((n = ctx.Request.InputStream.Read(buf, 0, buf.Length)) > 0)
                {
                    ms.Write(buf, 0, n);
                    if (ms.Length > 1024 * 1024) break;
                }
                return ms.ToArray();
            }
        }

        static Dictionary<string, object> ParseJson(byte[] body)
        {
            try { return body != null && body.Length > 0 ? Json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(body)) : new Dictionary<string, object>(); }
            catch { return new Dictionary<string, object>(); }
        }

        static bool Can(UserAcct u, string perm) { foreach (var p in PermsOf(u)) if (p == perm) return true; return false; }

        // A signed-in user clicked "Recordings" (or an event). Build the add-on's viewer URL for this camera and time,
        // carrying a 5-minute sign-on token. GET /api/open/<camera>?kind=nvr|ai&utc=<ms, CamWall's clock>&event=<id>
        static void OpenAddon(WebContext ctx, string camId, UserAcct u)
        {
            var q = ctx.Request.QueryString;
            string kind = q["kind"] == "ai" ? "ai" : "nvr";
            Peer target = PeerOfKind(kind);
            // /api/open/<add-on peer id>: that add-on, no camera
            camId = Uri.UnescapeDataString(camId ?? "");
            Peer byId = camId.Length > 0 && Find(camId) == null ? FindPeer(camId) : null;
            if (byId != null && (byId.Kind == "nvr" || byId.Kind == "ai")) { target = byId; kind = byId.Kind; camId = ""; }
            if (target == null) { SendJson(ctx, 404, Err("No " + (kind == "ai" ? "CamWall AI" : "NVR") + " is paired.")); return; }
            bool allowed = kind == "nvr" ? Can(u, "view_recordings") : (Can(u, "view_recordings") || Can(u, "manage_analysis") || Can(u, "face_search"));
            if (!allowed) { SendJson(ctx, 403, Err("Your account can't open recordings. Ask an admin for the \"view recordings\" permission.")); return; }
            if (camId.Length > 0 && Find(camId) == null) { SendJson(ctx, 404, Err("No such camera.")); return; }
            long at = Crypto.NowMs();
            long given;
            if (long.TryParse(q["utc"] ?? "", NumberStyles.Integer, CultureInfo.InvariantCulture, out given) && given > 0) at = given;
            at += target.ClockOffsetMs;   // the add-on's clock stamps its recordings: convert
            string token = SignOn.Issue(target, u.Name, u.Role, PermsOf(u), 300);
            string url = (target.ViewerUrl ?? target.ServiceUrl).TrimEnd('/') + "/open?t=" + Uri.EscapeDataString(token) +
                         (camId.Length > 0 ? "&cam=" + Uri.EscapeDataString(camId) : "") + "&utc=" + at.ToString(CultureInfo.InvariantCulture);
            if (!string.IsNullOrEmpty(q["event"])) url += "&event=" + Uri.EscapeDataString(q["event"]);
            SendJson(ctx, 200, new Dictionary<string, object> { { "ok", true }, { "url", url } });
        }

        static UserAcct UserFromCookie(string cookie)
        {
            if (string.IsNullOrEmpty(cookie)) return null;
            var parts = cookie.Split('.');
            if (parts.Length != 3) return null;
            string name; long exp;
            try { name = Encoding.UTF8.GetString(B64UrlDecode(parts[0])); } catch { return null; }
            if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out exp) || exp < DateTime.UtcNow.Ticks) return null;
            UserAcct u = FindUser(name);
            if (u == null) return null;
            return FixedEquals(Mac(parts[0] + "." + parts[1] + "." + u.Stamp), parts[2]) ? u : null;
        }
    }
}
