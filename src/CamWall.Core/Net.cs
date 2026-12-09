// CamWall.Core - network helpers shared by the three installs.
using System;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace CamWall
{
    public static class Net
    {
        // True when the address is this computer, or on a network one of its interfaces is directly attached to.
        // Used to keep camera logins and the account copy off routed links (such as AREDN RF links), where every
        // byte can be read: on a directly attached LAN the traffic doesn't cross the radio.
        public static bool OnLocalLink(IPAddress ip)
        {
            if (ip == null) return false;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip)) return true;
            if (ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.IsIPv6LinkLocal) return true;
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    foreach (var u in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (u.Address.AddressFamily != ip.AddressFamily) continue;
                        if (u.Address.Equals(ip)) return true;
                        if (SameNet(u.Address, ip, u.PrefixLength)) return true;
                    }
                }
            }
            catch { }
            return false;
        }

        // Stricter than OnLocalLink, for the account copy, camera logins and introduction secrets: also refuses
        // addresses that are "attached" only through a very wide network (an interface with a prefix shorter than
        // /16, such as a 10.0.0.0/8 mesh or tunnel interface), since such a network is routed in practice and may
        // include AREDN RF hops. Loopback and ordinary LANs (/16 to /30, and IPv6 /48 or longer) pass.
        public static bool OnLocalLan(IPAddress ip)
        {
            if (ip == null) return false;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip)) return true;
            if (ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.IsIPv6LinkLocal) return true;
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    foreach (var u in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (u.Address.AddressFamily != ip.AddressFamily) continue;
                        if (u.Address.Equals(ip)) return true;
                        int min = ip.AddressFamily == AddressFamily.InterNetworkV6 ? 48 : 16;
                        if (u.PrefixLength >= min && SameNet(u.Address, ip, u.PrefixLength)) return true;
                    }
                }
            }
            catch { }
            return false;
        }

        // The address a URL's host resolves to (first one), or null.
        public static IPAddress HostAddress(string url)
        {
            try
            {
                Uri u;
                if (!Uri.TryCreate(url, UriKind.Absolute, out u)) return null;
                IPAddress ip;
                if (IPAddress.TryParse(u.Host.Trim('[', ']'), out ip)) return ip;
                var all = Dns.GetHostAddresses(u.Host);
                return all.Length > 0 ? all[0] : null;
            }
            catch { return null; }
        }

        static bool SameNet(IPAddress a, IPAddress b, int bits)
        {
            byte[] x = a.GetAddressBytes(), y = b.GetAddressBytes();
            if (x.Length != y.Length || bits <= 0) return false;
            for (int i = 0; i < x.Length && bits > 0; i++, bits -= 8)
            {
                int mask = bits >= 8 ? 0xFF : (0xFF << (8 - bits)) & 0xFF;
                if ((x[i] & mask) != (y[i] & mask)) return false;
            }
            return true;
        }

        // The local address this computer would use to reach a host (no packets are sent).
        public static IPAddress LocalAddressTo(string host)
        {
            try
            {
                IPAddress target;
                if (!IPAddress.TryParse(host, out target))
                {
                    var all = Dns.GetHostAddresses(host);
                    if (all.Length == 0) return null;
                    target = all[0];
                }
                using (var s = new Socket(target.AddressFamily, SocketType.Dgram, ProtocolType.Udp))
                {
                    s.Connect(target, 9);
                    return ((IPEndPoint)s.LocalEndPoint).Address;
                }
            }
            catch { return null; }
        }

        // True when the address is one of this computer's own (loopback included).
        public static bool IsThisComputer(IPAddress ip)
        {
            if (ip == null) return false;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip)) return true;
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                        if (ua.Address.Equals(ip)) return true;
            }
            catch { }
            return false;
        }

        // This computer's address on its main LAN (the one with a default route, else the first private IPv4), or null.
        public static IPAddress MainLanAddress()
        {
            var via = LocalAddressTo("192.0.2.1");   // documentation address: only picks the default-route interface
            if (via != null && !IPAddress.IsLoopback(via) && via.AddressFamily == AddressFamily.InterNetwork) return via;
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address)) return ua.Address;
                }
            }
            catch { }
            return null;
        }

        public static string UrlHost(IPAddress ip)
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            return ip.AddressFamily == AddressFamily.InterNetworkV6 ? "[" + ip + "]" : ip.ToString();
        }
    }
}
