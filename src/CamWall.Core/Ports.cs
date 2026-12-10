// CamWall Core - web port choice shared by CamWall and its add-ons.
//
// Each program has a configured port (CamWall: Settings > Network; add-ons: their own settings, kept in config.json
// "port"). At start, if that port is taken, the next free one in steps of 10 is used instead (8088 -> 8098 -> 8108...,
// 8089 -> 8099..., 8090 -> 8100..., up to Steps tries), so the service still starts and can be reached to fix it. A port
// held by another copy of the same program (another install, a container on the host network) is taken like any other:
// it is logged ("used by another CamWall NVR") and skipped. Two copies on one data folder are stopped by LockData
// instead. The bind itself is the last test: if the web server can't bind the chosen port, Next gives the one after it.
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

        // how many steps of 10 are tried after the configured port (8089 ... 8289)
        public const int Steps = 20;

        // The port to run on: the configured one if free, else the next free one in steps of 10. isSameProgram(port)
        // says whether what holds a port is another copy of this program (only for the log and the note). note says why
        // the port isn't the configured one (null when it is).
        public static int Choose(int wanted, string product, Func<int, bool> isSameProgram, Action<string> log, out string note)
        {
            return From(wanted, wanted, product, isSameProgram, log, out note);
        }

        // The web server couldn't bind 'failed' (taken between the check and the start): the next candidate after it,
        // or -1 when there is none.
        public static int Next(int wanted, int failed, string product, Func<int, bool> isSameProgram, Action<string> log, out string note)
        {
            if (log != null) log("web port: port " + failed + " could not be bound (taken just now); trying the next one");
            if (failed < wanted || failed + 10 > wanted + 10 * Steps) { note = null; return -1; }
            int p = From(wanted, failed + 10, product, isSameProgram, log, out note);
            return p == wanted ? -1 : p;   // nothing free left
        }

        static int From(int wanted, int first, string product, Func<int, bool> isSameProgram, Action<string> log, out string note)
        {
            note = null;
            string why = null;   // why the configured port isn't used
            var also = new List<string>();   // the other taken ports skipped on the way, for the note
            for (int p = wanted; p <= wanted + 10 * Steps && p <= 65535; p += 10)
            {
                if (p < 1) continue;
                if (p < first && p != wanted) continue;   // tried already (Next)
                if (p >= first && Free(p))
                {
                    if (p == wanted) return p;
                    note = (why ?? "port " + wanted + " is taken") + (also.Count > 0 ? "; " + string.Join("; ", also) : "") + ", so this runs on port " + p + " for now. Choose a free port in the settings, or free port " + wanted + ".";
                    if (log != null) log("web port: " + note);
                    return p;
                }
                string by = isSameProgram != null && isSameProgram(p)
                    ? "port " + p + " is used by another " + (product ?? "copy of this program") + " (at http://127.0.0.1:" + p + "/)"
                    : "port " + p + " is used by another program";
                if (log != null && p >= first) log("web port: " + by);
                if (p == wanted) why = by;
                else if (p >= first) also.Add(by.Replace(" (at http://127.0.0.1:" + p + "/)", ""));
            }
            note = (why ?? "port " + wanted + " is taken") + " and no free port was found up to " + Math.Min(65535, wanted + 10 * Steps) + " (in steps of 10)";
            if (log != null) log("web port: " + note);
            return wanted;   // the start fails and says so
        }

        // Exception from the web server's start: true when the port was in use.
        public static bool InUse(Exception e)
        {
            for (; e != null; e = e.InnerException)
            {
                var se = e as SocketException;
                if (se != null && se.SocketErrorCode == SocketError.AddressAlreadyInUse) return true;
                if (e.GetType().Name == "AddressInUseException") return true;
                if ((e.Message ?? "").IndexOf("in use", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        // One running copy per data folder: holds data/run.lock open for the life of the process (an OS lock, so it
        // goes away with the process even after a crash). false when another copy already holds it.
        static FileStream dataLock;
        public static bool LockData(string dataDir)
        {
            try
            {
                Directory.CreateDirectory(dataDir);
                dataLock = new FileStream(Path.Combine(dataDir, "run.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return true; }   // can't tell: don't block the start (the port check still applies)
        }

        // The port this program ran on last (data/ports.json), or def.
        public static int Last(string dataDir, int def)
        {
            try
            {
                string f = Path.Combine(dataDir, "ports.json");
                if (File.Exists(f))
                {
                    var d = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(f));
                    object v; if (d != null && d.TryGetValue("ports", out v)) { var l = IntList(v); if (l.Count > 0) return l[0]; }
                }
            }
            catch { }
            return def;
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
