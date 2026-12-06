// CamWall - announce "camwall.local" and an "http" service on the local network (mDNS / Bonjour), so LAN users can
// open http://camwall.local:<port>/ without knowing the IP address. Works next to the operating system's own
// responder (Windows DNS client, macOS mDNSResponder, Linux avahi) by sharing UDP port 5353.
// mDNS stays on one network segment: it doesn't cross routers or the AREDN mesh (use an advertised service there).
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
    public static partial class Server
    {
        static string MdnsHost = "camwall", MdnsService = "CamWall", MdnsStatus = "off";
        static readonly IPAddress MdnsGroup = IPAddress.Parse("224.0.0.251");

        static void InitMdns()
        {
            if (!B(Cfg, "mdns", true)) { MdnsStatus = "off (\"mdns\": false in config.json)"; return; }
            MdnsHost = Regex.Replace(S(Cfg, "mdnsName", "camwall").ToLowerInvariant(), "[^a-z0-9-]", "");
            if (MdnsHost.Length == 0) MdnsHost = "camwall";
            MdnsService = S(Cfg, "mdnsServiceName", "CamWall");
            StartThread(MdnsLoop, "mdns");
        }

        static string MdnsFqdn { get { return MdnsHost + ".local"; } }
        static string ServiceFqdn { get { return MdnsService + "._http._tcp.local"; } }

        static void MdnsLoop()
        {
            Socket sock = null;
            try
            {
                sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                sock.Bind(new IPEndPoint(IPAddress.Any, 5353));
                sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
                var joined = new List<IPAddress>();
                foreach (var a in MdnsAddresses())
                    try { sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(MdnsGroup, a.Key)); joined.Add(a.Key); } catch { }
                if (joined.Count == 0) { MdnsStatus = "no network to announce on"; return; }
                MdnsStatus = "announcing " + MdnsFqdn + " on " + joined.Count + " network(s)";
                Log("mDNS: " + MdnsStatus + " (http://" + MdnsFqdn + ":" + NetPort + "/)");
                DateTime nextAnnounce = DateTime.UtcNow;
                int announced = 0;
                var buf = new byte[9000];
                sock.ReceiveTimeout = 1000;
                while (Running)
                {
                    if (DateTime.UtcNow >= nextAnnounce && NetAccess == "network")
                    {
                        foreach (var a in MdnsAddresses()) MdnsSend(sock, a.Key, BuildAnswer(0, null, a.Key, true), new IPEndPoint(MdnsGroup, 5353));
                        announced++;
                        nextAnnounce = DateTime.UtcNow.AddSeconds(announced < 3 ? announced * 2 : 600);
                    }
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    int n;
                    try { n = sock.ReceiveFrom(buf, ref from); }
                    catch (SocketException) { continue; }   // timeout: loop to check announce time
                    if (NetAccess != "network") continue;    // "this computer only": don't advertise
                    var src = (IPEndPoint)from;
                    ushort id; bool unicast;
                    var wanted = ParseQuestions(buf, n, out id, out unicast);
                    if (wanted == null) continue;
                    if (!ClientAllowed(src.Address)) continue;   // don't answer networks that aren't allowed to connect
                    var local = LocalFor(src.Address);
                    if (local == null) continue;
                    byte[] reply = BuildAnswer(src.Port != 5353 ? id : (ushort)0, wanted, local, false);
                    if (reply == null) continue;
                    // legacy (one-shot) queries and "unicast response" questions get a direct answer; others go to the group
                    MdnsSend(sock, local, reply, src.Port != 5353 || unicast ? src : new IPEndPoint(MdnsGroup, 5353));
                }
            }
            catch (Exception e) { MdnsStatus = "not available: " + e.Message; Log("mDNS: " + MdnsStatus); }
            finally { if (sock != null) try { sock.Close(); } catch { } }
        }

        static void MdnsSend(Socket sock, IPAddress via, byte[] data, IPEndPoint to)
        {
            if (data == null) return;
            try
            {
                if (to.Address.Equals(MdnsGroup)) sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, via.GetAddressBytes());
                sock.SendTo(data, to);
            }
            catch { }
        }

        // This computer's IPv4 addresses with their netmasks (skipping loopback and link-local).
        static List<KeyValuePair<IPAddress, IPAddress>> MdnsAddresses()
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
        static IPAddress LocalFor(IPAddress remote)
        {
            if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
            foreach (var a in MdnsAddresses())
            {
                uint m = ToUint(a.Value);
                if ((ToUint(a.Key) & m) == (ToUint(remote) & m)) return a.Key;
            }
            return null;
        }

        // Returns the record types asked for our names ("A", "PTR", "SRV", "TXT"), or null if nothing is for us.
        static HashSet<string> ParseQuestions(byte[] b, int n, out ushort id, out bool unicast)
        {
            id = 0; unicast = false;
            if (n < 12) return null;
            id = (ushort)(b[0] << 8 | b[1]);
            if ((b[2] & 0x80) != 0) return null;   // a response, not a query
            int qd = b[4] << 8 | b[5], pos = 12;
            HashSet<string> want = null;
            for (int q = 0; q < qd && pos < n; q++)
            {
                string name = ReadName(b, n, ref pos);
                if (name == null || pos + 4 > n) return want;
                int type = b[pos] << 8 | b[pos + 1], cls = b[pos + 2] << 8 | b[pos + 3];
                pos += 4;
                if ((cls & 0x8000) != 0) unicast = true;
                name = name.ToLowerInvariant();
                string t = null;
                if (name == MdnsFqdn && (type == 1 || type == 255)) t = "A";
                else if ((name == "_http._tcp.local" || name == "_services._dns-sd._udp.local") && (type == 12 || type == 255)) t = "PTR";
                else if (name == ServiceFqdn.ToLowerInvariant() && (type == 33 || type == 16 || type == 255)) t = "SRV";
                if (t != null) { if (want == null) want = new HashSet<string>(); want.Add(t); }
            }
            return want;
        }

        static string ReadName(byte[] b, int n, ref int pos)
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

        // An mDNS response: the A record, and the http service (PTR/SRV/TXT) when asked or announcing.
        static byte[] BuildAnswer(ushort id, HashSet<string> want, IPAddress local, bool announce)
        {
            var records = new List<byte[]>();
            bool all = announce || want == null;
            if (all || want.Contains("A") || want.Contains("SRV") || want.Contains("PTR"))
                records.Add(Record(MdnsFqdn, 1, true, 120, local.GetAddressBytes()));
            if (all || want.Contains("PTR") || want.Contains("SRV"))
            {
                records.Add(Record("_http._tcp.local", 12, false, 4500, Name(ServiceFqdn)));
                var srv = new MemoryStream();
                srv.Write(new byte[] { 0, 0, 0, 0, (byte)(NetPort >> 8), (byte)NetPort }, 0, 6);   // priority 0, weight 0, port
                var target = Name(MdnsFqdn);
                srv.Write(target, 0, target.Length);
                records.Add(Record(ServiceFqdn, 33, true, 120, srv.ToArray()));
                var txt = Encoding.ASCII.GetBytes("path=/");
                var t = new byte[txt.Length + 1]; t[0] = (byte)txt.Length; Buffer.BlockCopy(txt, 0, t, 1, txt.Length);
                records.Add(Record(ServiceFqdn, 16, true, 4500, t));
            }
            if (records.Count == 0) return null;
            var m = new MemoryStream();
            m.Write(new byte[] { (byte)(id >> 8), (byte)id, 0x84, 0, 0, 0, 0, (byte)records.Count, 0, 0, 0, 0 }, 0, 12);   // authoritative answer
            foreach (var r in records) m.Write(r, 0, r.Length);
            return m.ToArray();
        }

        static byte[] Name(string fqdn)
        {
            var m = new MemoryStream();
            foreach (var label in fqdn.Split('.'))
            {
                var l = Encoding.UTF8.GetBytes(label);
                m.WriteByte((byte)l.Length);
                m.Write(l, 0, l.Length);
            }
            m.WriteByte(0);
            return m.ToArray();
        }

        static byte[] Record(string name, int type, bool cacheFlush, int ttl, byte[] data)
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
    }
}
