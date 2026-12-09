// CamWall.Core - mDNS / DNS-SD (Bonjour) on the local network segment: a small responder that announces a host name
// and services, and a one-shot browser that finds services.
//   CamWall        announces "camwall.local" and an "_http._tcp" service; browses for the add-ons.
//   CamWall NVR    announces "_camwall-nvr._tcp" (TXT id=<peer id>, product, version).
//   CamWall AI     announces "_camwall-ai._tcp".
// It shares UDP port 5353 with the operating system's own responder (Windows DNS client, macOS mDNSResponder, Linux
// avahi). mDNS stays on one network segment: it doesn't cross routers or the AREDN mesh.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace CamWall
{
    public class MdnsService
    {
        public string Type;        // "_http._tcp", "_camwall-nvr._tcp"
        public string Instance;    // "CamWall", "CamWall NVR on HOST" (dots are replaced)
        public int Port;
        public List<string> Txt = new List<string>();   // "key=value"
        public string TypeFqdn { get { return Type + ".local"; } }
        public string InstanceFqdn { get { return Mdns.Label(Instance) + "." + Type + ".local"; } }
    }

    // A service found by Mdns.Browse.
    public class MdnsFound
    {
        public string Type, Instance, Label;   // Type "_camwall-nvr._tcp.local"; Label: the instance name without the type
        public IPAddress Address;
        public int Port;
        public Dictionary<string, string> Txt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    public class MdnsResponder
    {
        public string Host = "camwall";   // announced as <Host>.local
        public readonly List<MdnsService> Services = new List<MdnsService>();
        public Func<bool> Enabled = () => true;                  // false: stay quiet (for example "this computer only")
        public Func<IPAddress, bool> Allowed = a => true;        // answer only networks allowed to connect
        public Action<string> Log = delegate { };
        public string Status = "off";
        volatile bool running;

        public string HostFqdn { get { return Host + ".local"; } }

        public void Start()
        {
            running = true;
            new Thread(Loop) { IsBackground = true, Name = "mdns" }.Start();
        }

        public void Stop() { running = false; }

        // A host name label from free text: lower case letters, digits and dashes.
        public static string HostLabel(string s, string fallback)
        {
            string h = Regex.Replace((s ?? "").ToLowerInvariant(), "[^a-z0-9-]", "-").Trim('-');
            if (h.Length > 63) h = h.Substring(0, 63).Trim('-');
            return h.Length == 0 ? fallback : h;
        }

        void Loop()
        {
            Socket sock = null;
            try
            {
                sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                sock.Bind(new IPEndPoint(IPAddress.Any, 5353));
                sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
                var joined = new List<IPAddress>();
                foreach (var a in Mdns.Addresses())
                    try { sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Mdns.Group, a.Key)); joined.Add(a.Key); } catch { }
                if (joined.Count == 0) { Status = "no network to announce on"; return; }
                Status = "announcing " + HostFqdn + " on " + joined.Count + " network(s)";
                Log("mDNS: " + Status);
                DateTime nextAnnounce = DateTime.UtcNow;
                int announced = 0;
                var buf = new byte[9000];
                sock.ReceiveTimeout = 1000;
                while (running)
                {
                    if (DateTime.UtcNow >= nextAnnounce && Enabled())
                    {
                        foreach (var a in Mdns.Addresses()) Send(sock, a.Key, BuildAnswer(0, true, null, a.Key, true), new IPEndPoint(Mdns.Group, 5353));
                        announced++;
                        nextAnnounce = DateTime.UtcNow.AddSeconds(announced < 3 ? announced * 2 : 600);
                    }
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    int n;
                    try { n = sock.ReceiveFrom(buf, ref from); }
                    catch (SocketException) { continue; }   // timeout: loop to check announce time
                    if (!Enabled()) continue;
                    var src = (IPEndPoint)from;
                    ushort id; bool unicast, wantA;
                    var wanted = ParseQuestions(buf, n, out id, out unicast, out wantA);
                    if (wanted == null && !wantA) continue;
                    if (!Allowed(src.Address)) continue;
                    var local = Mdns.LocalFor(src.Address);
                    if (local == null) continue;
                    byte[] reply = BuildAnswer(src.Port != 5353 ? id : (ushort)0, wantA, wanted, local, false);
                    if (reply == null) continue;
                    // legacy (one-shot) queries and "unicast response" questions get a direct answer; others go to the group
                    Send(sock, local, reply, src.Port != 5353 || unicast ? src : new IPEndPoint(Mdns.Group, 5353));
                }
            }
            catch (Exception e) { Status = "not available: " + e.Message; Log("mDNS: " + Status); }
            finally { if (sock != null) try { sock.Close(); } catch { } }
        }

        static void Send(Socket sock, IPAddress via, byte[] data, IPEndPoint to)
        {
            if (data == null) return;
            try
            {
                if (to.Address.Equals(Mdns.Group)) sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, via.GetAddressBytes());
                sock.SendTo(data, to);
            }
            catch { }
        }

        // The services asked about (null if none) and whether our host name's A record was asked for.
        HashSet<MdnsService> ParseQuestions(byte[] b, int n, out ushort id, out bool unicast, out bool wantA)
        {
            id = 0; unicast = false; wantA = false;
            if (n < 12) return null;
            id = (ushort)(b[0] << 8 | b[1]);
            if ((b[2] & 0x80) != 0) return null;   // a response, not a query
            int qd = b[4] << 8 | b[5], pos = 12;
            HashSet<MdnsService> want = null;
            for (int q = 0; q < qd && pos < n; q++)
            {
                string name = Mdns.ReadName(b, n, ref pos);
                if (name == null || pos + 4 > n) return want;
                int type = b[pos] << 8 | b[pos + 1], cls = b[pos + 2] << 8 | b[pos + 3];
                pos += 4;
                if ((cls & 0x8000) != 0) unicast = true;
                name = name.ToLowerInvariant();
                if (name == HostFqdn && (type == 1 || type == 255)) wantA = true;
                foreach (var s in Services)
                {
                    bool hit = ((name == s.TypeFqdn.ToLowerInvariant() || name == "_services._dns-sd._udp.local") && (type == 12 || type == 255)) ||
                               (name == s.InstanceFqdn.ToLowerInvariant() && (type == 33 || type == 16 || type == 255));
                    if (hit) { if (want == null) want = new HashSet<MdnsService>(); want.Add(s); }
                }
            }
            return want;
        }

        // An mDNS response: the A record, and each service (PTR, SRV, TXT) asked for, or everything when announcing.
        byte[] BuildAnswer(ushort id, bool wantA, HashSet<MdnsService> want, IPAddress local, bool announce)
        {
            var records = new List<byte[]>();
            if (announce || wantA || want != null) records.Add(Mdns.Record(HostFqdn, 1, true, 120, local.GetAddressBytes()));
            foreach (var s in Services)
            {
                if (!announce && (want == null || !want.Contains(s))) continue;
                records.Add(Mdns.Record(s.TypeFqdn, 12, false, 4500, Mdns.Name(s.InstanceFqdn)));
                var srv = new MemoryStream();
                srv.Write(new byte[] { 0, 0, 0, 0, (byte)(s.Port >> 8), (byte)s.Port }, 0, 6);   // priority 0, weight 0, port
                var target = Mdns.Name(HostFqdn);
                srv.Write(target, 0, target.Length);
                records.Add(Mdns.Record(s.InstanceFqdn, 33, true, 120, srv.ToArray()));
                var txt = new MemoryStream();
                foreach (var t in s.Txt.Count > 0 ? s.Txt : new List<string> { "" })
                {
                    var tb = Encoding.UTF8.GetBytes(t);
                    int len = Math.Min(255, tb.Length);
                    txt.WriteByte((byte)len); txt.Write(tb, 0, len);
                }
                records.Add(Mdns.Record(s.InstanceFqdn, 16, true, 4500, txt.ToArray()));
            }
            if (records.Count == 0) return null;
            var m = new MemoryStream();
            m.Write(new byte[] { (byte)(id >> 8), (byte)id, 0x84, 0, 0, 0, (byte)(records.Count >> 8), (byte)records.Count, 0, 0, 0, 0 }, 0, 12);   // authoritative answer
            foreach (var r in records) m.Write(r, 0, r.Length);
            return m.ToArray();
        }
    }

    public static class Mdns
    {
        public static readonly IPAddress Group = IPAddress.Parse("224.0.0.251");

        // A DNS label from an instance name: dots would split it, so they become spaces.
        public static string Label(string s)
        {
            s = (s ?? "").Replace('.', ' ').Trim();
            var b = Encoding.UTF8.GetBytes(s);
            return b.Length <= 63 ? s : Encoding.UTF8.GetString(b, 0, 63).TrimEnd('�');
        }

        // This computer's IPv4 addresses with their netmasks (skipping loopback and link-local).
        public static List<KeyValuePair<IPAddress, IPAddress>> Addresses()
        {
            var l = new List<KeyValuePair<IPAddress, IPAddress>>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || !ni.SupportsMulticast) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !ua.Address.ToString().StartsWith("169.254."))
                            l.Add(new KeyValuePair<IPAddress, IPAddress>(ua.Address, ua.IPv4Mask ?? IPAddress.Parse("255.255.255.0")));
                }
            }
            catch { }
            return l;
        }

        // The local address on the asker's network (that's the one they can reach).
        public static IPAddress LocalFor(IPAddress remote)
        {
            if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
            if (remote.AddressFamily != AddressFamily.InterNetwork) return null;
            foreach (var a in Addresses())
            {
                uint m = ToUint(a.Value);
                if ((ToUint(a.Key) & m) == (ToUint(remote) & m)) return a.Key;
            }
            return null;
        }

        static uint ToUint(IPAddress a) { var b = a.GetAddressBytes(); return b.Length != 4 ? 0 : (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]); }

        public static string ReadName(byte[] b, int n, ref int pos)
        {
            var sb = new StringBuilder();
            int p = pos, jumps = 0;
            bool jumped = false;
            while (p < n)
            {
                int len = b[p];
                if (len == 0) { p++; break; }
                if ((len & 0xC0) == 0xC0)
                {
                    if (p + 1 >= n || ++jumps > 10) return null;
                    if (!jumped) pos = p + 2;
                    jumped = true;
                    p = (len & 0x3F) << 8 | b[p + 1];
                    continue;
                }
                if (p + 1 + len > n) return null;
                if (sb.Length > 0) sb.Append('.');
                sb.Append(Encoding.UTF8.GetString(b, p + 1, len));
                p += 1 + len;
            }
            if (!jumped) pos = p;
            return sb.ToString();
        }

        public static byte[] Name(string fqdn)
        {
            var m = new MemoryStream();
            foreach (var label in fqdn.Split('.'))
            {
                var l = Encoding.UTF8.GetBytes(label);
                m.WriteByte((byte)Math.Min(63, l.Length));
                m.Write(l, 0, Math.Min(63, l.Length));
            }
            m.WriteByte(0);
            return m.ToArray();
        }

        public static byte[] Record(string name, int type, bool cacheFlush, int ttl, byte[] data)
        {
            var m = new MemoryStream();
            var nm = Name(name);
            m.Write(nm, 0, nm.Length);
            int cls = cacheFlush ? 0x8001 : 1;
            m.Write(new byte[] { (byte)(type >> 8), (byte)type, (byte)(cls >> 8), (byte)cls,
                                 (byte)(ttl >> 24), (byte)(ttl >> 16), (byte)(ttl >> 8), (byte)ttl,
                                 (byte)(data.Length >> 8), (byte)data.Length }, 0, 10);
            m.Write(data, 0, data.Length);
            return m.ToArray();
        }

        public static byte[] Query(string[] names)
        {
            var m = new MemoryStream();
            m.Write(new byte[] { 0, 0, 0, 0, 0, (byte)names.Length, 0, 0, 0, 0, 0, 0 }, 0, 12);
            foreach (var n in names) { var nm = Name(n); m.Write(nm, 0, nm.Length); m.Write(new byte[] { 0, 12, 0, 1 }, 0, 4); }   // PTR, IN
            return m.ToArray();
        }

        // Ask the local networks for services of the given types ("_camwall-nvr._tcp.local") and collect the answers
        // for waitMs. A one-shot query from a random port gets direct answers; a listener on 5353 hears multicast ones.
        public static List<MdnsFound> Browse(string[] types, int waitMs)
        {
            var found = new Dictionary<string, MdnsFound>(StringComparer.OrdinalIgnoreCase);
            var hosts = new Dictionary<string, IPAddress>(StringComparer.OrdinalIgnoreCase);
            var srv = new Dictionary<string, KeyValuePair<string, int>>(StringComparer.OrdinalIgnoreCase);
            var txt = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            var socks = new List<Socket>();
            try
            {
                var q = Query(types);
                foreach (var a in Addresses())
                {
                    try
                    {
                        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                        s.Bind(new IPEndPoint(a.Key, 0));
                        s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, a.Key.GetAddressBytes());
                        s.SendTo(q, new IPEndPoint(Group, 5353));
                        socks.Add(s);
                    }
                    catch { }
                }
                try
                {
                    var l = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    l.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    l.Bind(new IPEndPoint(IPAddress.Any, 5353));
                    foreach (var a in Addresses()) try { l.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Group, a.Key)); } catch { }
                    socks.Add(l);
                }
                catch { }
                var buf = new byte[9000];
                var until = DateTime.UtcNow.AddMilliseconds(waitMs);
                while (DateTime.UtcNow < until && socks.Count > 0)
                {
                    var ready = new List<Socket>(socks);
                    Socket.Select(ready, null, null, 200000);
                    foreach (var s in ready)
                    {
                        EndPoint ep = new IPEndPoint(IPAddress.Any, 0);
                        int n;
                        try { n = s.ReceiveFrom(buf, ref ep); } catch { continue; }
                        ParseAnswer(buf, n, ((IPEndPoint)ep).Address, types, found, hosts, srv, txt);
                    }
                }
            }
            finally { foreach (var s in socks) try { s.Close(); } catch { } }

            var list = new List<MdnsFound>();
            foreach (var f in found.Values)
            {
                KeyValuePair<string, int> sv;
                if (srv.TryGetValue(f.Instance, out sv))
                {
                    f.Port = sv.Value;
                    IPAddress a; if (hosts.TryGetValue(sv.Key, out a)) f.Address = a;
                }
                Dictionary<string, string> t; if (txt.TryGetValue(f.Instance, out t)) f.Txt = t;
                if (f.Address != null && f.Port > 0) list.Add(f);
            }
            return list;
        }

        static void ParseAnswer(byte[] b, int n, IPAddress src, string[] types, Dictionary<string, MdnsFound> found,
                                Dictionary<string, IPAddress> hosts, Dictionary<string, KeyValuePair<string, int>> srv,
                                Dictionary<string, Dictionary<string, string>> txt)
        {
            if (n < 12 || (b[2] & 0x80) == 0) return;   // answers only
            int qd = b[4] << 8 | b[5], rr = (b[6] << 8 | b[7]) + (b[8] << 8 | b[9]) + (b[10] << 8 | b[11]), pos = 12;
            for (int i = 0; i < qd && pos < n; i++) { if (ReadName(b, n, ref pos) == null) return; pos += 4; }
            for (int i = 0; i < rr && pos < n; i++)
            {
                string name = ReadName(b, n, ref pos);
                if (name == null || pos + 10 > n) return;
                int type = b[pos] << 8 | b[pos + 1], len = b[pos + 8] << 8 | b[pos + 9];
                pos += 10;
                int start = pos;
                if (pos + len > n) return;
                if (type == 12)
                {
                    string t = name.ToLowerInvariant();
                    int p2 = pos;
                    string inst = ReadName(b, n, ref p2);
                    if (inst != null && Array.IndexOf(types, t) >= 0 && !found.ContainsKey(inst))
                    {
                        string label = inst.Length > t.Length + 1 ? inst.Substring(0, inst.Length - t.Length - 1) : inst;
                        found[inst] = new MdnsFound { Type = t, Instance = inst, Label = label, Address = src };
                    }
                }
                else if (type == 33 && len > 6)
                {
                    int port = b[pos + 4] << 8 | b[pos + 5];
                    int p2 = pos + 6;
                    string target = ReadName(b, n, ref p2);
                    if (target != null) srv[name] = new KeyValuePair<string, int>(target, port);
                }
                else if (type == 1 && len == 4)
                {
                    var a = new byte[4]; Buffer.BlockCopy(b, pos, a, 0, 4);
                    hosts[name] = new IPAddress(a);
                }
                else if (type == 16)
                {
                    var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    int p2 = pos;
                    while (p2 < start + len) { int l = b[p2]; string kv = Encoding.UTF8.GetString(b, p2 + 1, Math.Max(0, Math.Min(l, start + len - p2 - 1))); p2 += 1 + l; int eq = kv.IndexOf('='); if (eq > 0) d[kv.Substring(0, eq)] = kv.Substring(eq + 1); }
                    txt[name] = d;
                }
                pos = start + len;
            }
        }
    }
}
