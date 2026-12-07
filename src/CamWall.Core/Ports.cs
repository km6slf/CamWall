// CamWall Core - web port choice shared by CamWall and its add-ons.
//
// Each program has a configured port (CamWall: Settings > Network; add-ons: their own settings, kept in config.json
// "port"). At start, if another program already holds it, the next free port in steps of 10 is used instead (8088 ->
// 8098 -> 8108..., 8089 -> 8099..., 8090 -> 8100...), so the service still starts and can be reached to fix it. If what
// holds the port is another copy of the same program, nothing is changed: that start fails as before ("already running").
//
// The ports a program has run on are kept in data/ports.json, newest first. They go with every address announcement,
// so a peer only replaces an address whose port is one of them (a hand-set address through a proxy or port forward is
// left alone).
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace CamWall
{
    public static class Ports
    {
        static readonly JsonCompat Json = new JsonCompat();

        // true when nothing listens on the port, on all addresses or on loopback
        public static bool Free(int port)
        {
            if (port < 1 || port > 65535) return false;
            return CanBind(IPAddress.IPv6Any, port, true) && CanBind(IPAddress.Loopback, port, false);
        }

        static bool CanBind(IPAddress a, int port, bool dual)
        {
            TcpListener l = null;
            try
            {
                l = new TcpListener(a, port);
                if (dual) { try { l.Server.DualMode = true; } catch { } }
                l.Start();
                return true;
            }
            catch (SocketException e)
            {
                // no IPv6 on this computer: try IPv4 alone (but "in use" means in use: Windows would still let an
                // IPv4 socket bind beside another program's dual-stack one)
                if (dual && (e.SocketErrorCode == SocketError.AddressFamilyNotSupported || e.SocketErrorCode == SocketError.ProtocolNotSupported))
                    return CanBind(IPAddress.Any, port, false);
                return false;
            }
            finally { try { if (l != null) l.Stop(); } catch { } }
        }

        // What answers on http://127.0.0.1:<port><path> (body text), or null.
        public static string Probe(int port, string path)
        {
            try
            {
                using (var h = new HttpClient { Timeout = TimeSpan.FromMilliseconds(1500) })
                    return h.GetStringAsync("http://127.0.0.1:" + port + path).GetAwaiter().GetResult();
            }
            catch (HttpRequestException e) { return e.StatusCode != null ? "" : null; }   // something HTTP answered, not a program we know
            catch { return null; }
        }

        // The port to run on. isSameProgram(port) says whether what holds the port is another copy of this program.
        public static int Choose(int wanted, Func<int, bool> isSameProgram, Action<string> log, out string note)
        {
            note = null;
            if (Free(wanted)) return wanted;
            if (isSameProgram != null && isSameProgram(wanted))
            {
                note = "another copy of this program already runs on port " + wanted;
                return wanted;   // let the start fail as it always did
            }
            for (int i = 1; i <= 20; i++)
            {
                int p = wanted + 10 * i;
                if (p > 65535) break;
                if (!Free(p) && isSameProgram != null && isSameProgram(p))
                {
                    note = "another copy of this program already runs on port " + p;
                    return p;   // already running (moved here earlier): let this start fail
                }
                if (Free(p))
                {
                    note = "port " + wanted + " is used by another program, so this runs on port " + p + " for now. Choose a free port in the settings, or free port " + wanted + ".";
                    if (log != null) log("web port: " + note);
                    return p;
                }
            }
            note = "port " + wanted + " is used by another program and no free port was found near it";
            return wanted;
        }

        // The ports this program has run on, newest first, after recording this one.
        public static List<int> Record(string dataDir, int port)
        {
            string f = Path.Combine(dataDir, "ports.json");
            var l = new List<int>();
            try
            {
                if (File.Exists(f))
                {
                    var d = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(f));
                    object v; if (d != null && d.TryGetValue("ports", out v) && v is List<object>)
                        foreach (var o in (List<object>)v) { int p; if (int.TryParse(Convert.ToString(o, System.Globalization.CultureInfo.InvariantCulture), out p) && !l.Contains(p)) l.Add(p); }
                }
            }
            catch { }
            l.Remove(port); l.Insert(0, port);
            if (l.Count > 8) l.RemoveRange(8, l.Count - 8);
            try { File.WriteAllText(f, Json.Serialize(new Dictionary<string, object> { { "ports", l } })); } catch { }
            return l;
        }

        // url with its port replaced, if its port is one of oldPorts (and not already newPort); else null
        public static string Moved(string url, int newPort, IList<int> oldPorts)
        {
            Uri u;
            if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out u)) return null;
            if (u.Port == newPort || oldPorts == null || !oldPorts.Contains(u.Port)) return null;
            var b = new UriBuilder(u) { Port = newPort };
            string s = b.Uri.ToString();
            return url.EndsWith("/") ? s : s.TrimEnd('/');
        }

        // Ports a peer said it ran on (data/peer-ports.json, by peer id), for finding it again when it moved while
        // nobody could tell us.
        static readonly object peerLock = new object();
        public static void Remember(string dataDir, string peerId, List<int> ports)
        {
            if (string.IsNullOrEmpty(peerId) || ports == null || ports.Count == 0) return;
            lock (peerLock)
            {
                var all = LoadPeerPorts(dataDir);
                all[peerId] = ports.ConvertAll(x => (object)x);
                try { File.WriteAllText(Path.Combine(dataDir, "peer-ports.json"), Json.Serialize(all)); } catch { }
            }
        }
        public static List<int> Known(string dataDir, string peerId)
        {
            lock (peerLock) { object v; return LoadPeerPorts(dataDir).TryGetValue(peerId ?? "", out v) ? IntList(v) : new List<int>(); }
        }
        static Dictionary<string, object> LoadPeerPorts(string dataDir)
        {
            try { string f = Path.Combine(dataDir, "peer-ports.json"); if (File.Exists(f)) return Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(f)) ?? new Dictionary<string, object>(); }
            catch { }
            return new Dictionary<string, object>();
        }

        // A peer that no longer answers at its address may have moved (its port was taken, or changed while we were
        // away): try the ports it ran on and the usual ones with their fallbacks. A signed answer proves it's the same
        // peer (only it holds the pairing secret). Returns the address that answered, or null.
        public static string Find(Peer p, string myId, string path, IEnumerable<int> candidates)
        {
            Uri u;
            if (p == null || !Uri.TryCreate(p.ServiceUrl ?? "", UriKind.Absolute, out u)) return null;
            var tried = new HashSet<int> { u.Port };
            foreach (int port in candidates)
            {
                if (port < 1 || port > 65535 || !tried.Add(port)) continue;
                string url = Moved(p.ServiceUrl, port, new List<int> { u.Port });
                if (url == null) continue;
                var tmp = new Peer { Id = p.Id, Kind = p.Kind, Name = p.Name, ServiceUrl = url, ViewerUrl = p.ViewerUrl, Secret = p.Secret };
                var r = Svc.Call(tmp, myId, "GET", path, null, 3000);
                if (r.Error == null && r.Status != 401 && r.Status != 403 && r.Status != 0) return url;
            }
            return null;
        }

        public static List<int> Usual(string kind)
        {
            int b = kind == "nvr" ? 8089 : kind == "ai" ? 8090 : 8088;
            return new List<int> { b, b + 10, b + 20, b + 30 };
        }

        public static List<int> IntList(object v)
        {
            var l = new List<int>();
            if (v is List<object>)
                foreach (var o in (List<object>)v) { int p; if (int.TryParse(Convert.ToString(o, System.Globalization.CultureInfo.InvariantCulture), out p)) l.Add(p); }
            return l;
        }
    }
}
