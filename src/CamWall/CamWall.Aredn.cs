// CamWall - AREDN setup assistant: looks at the local AREDN node and works out what is still needed for mesh users
// to reach this CamWall (routing mode, DHCP reservation, advertised services, firewall/allowed networks), and the
// exact values to enter on the node. CamWall never changes the node itself (that needs the node's admin login).
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace CamWall
{
    public static partial class Server
    {
        static Dictionary<string, object> ArednInfo()
        {
            var r = new Dictionary<string, object> { { "ok", true } };
            Dictionary<string, object> sys = null;
            string nodeUrl = null, fetchError = null;
            foreach (var nu in NodeUrls)
            {
                foreach (var api in new[] { "/a/sysinfo?hosts=1&services=1", "/cgi-bin/sysinfo.json?hosts=1&services=1" })
                {
                    var h = Http("GET", nu.TrimEnd('/') + api, null, 10000, null, null);
                    if (h.Status != 200) { if (fetchError == null) fetchError = nu + ": " + (h.Error ?? "HTTP " + h.Status); if (h.Status == 0) break; continue; }
                    try { sys = Json.Deserialize<Dictionary<string, object>>(h.Text); nodeUrl = nu; break; } catch { }
                }
                if (sys != null) break;
            }
            if (sys == null)
            {
                r["found"] = false;
                r["error"] = "No AREDN node answered (" + (fetchError ?? "no node addresses set") + "). Is this computer plugged into an AREDN node's LAN port? Node addresses are under Network > AREDN mesh discovery.";
                return r;
            }
            r["found"] = true;
            r["nodeUrl"] = nodeUrl;
            r["node"] = S(sys, "node", "?");
            object nd; var details = sys.TryGetValue("node_details", out nd) ? nd as Dictionary<string, object> : null;
            r["model"] = S(details, "model", null);
            r["firmware"] = S(details, "firmware_version", null);

            // This computer's addresses, and which one sits on the node's LAN.
            var mine = new List<IPAddress>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                    if (ni.OperationalStatus == OperationalStatus.Up)
                        foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                            if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address)) mine.Add(ua.Address);
            }
            catch { }
            string lanIp = null, nodeLan = null;
            foreach (var iface in Items(sys, "interfaces"))
            {
                string name = S(iface, "name", ""), ip = S(iface, "ip", "");
                if (name == "br-lan" || name == "lan" || name.StartsWith("br-lan")) nodeLan = ip;
            }
            IPAddress nl;
            foreach (var a in mine)
            {
                // same /24 as the node's LAN address (AREDN LANs are /29../24), or any mesh-routable 10.x
                if (nodeLan != null && IPAddress.TryParse(nodeLan, out nl) && (ToUint(a) & 0xFFFFFF00) == (ToUint(nl) & 0xFFFFFF00)) { lanIp = a.ToString(); break; }
            }
            if (lanIp == null) foreach (var a in mine) if (a.ToString().StartsWith("10.")) { lanIp = a.ToString(); break; }
            r["nodeLanIp"] = nodeLan;
            r["thisComputer"] = lanIp;
            // Direct mode: LAN hosts get mesh-routable 10.x addresses. NAT mode: a private LAN (e.g. 172.27.0.x) behind the node.
            string mode = lanIp == null ? "unknown" : lanIp.StartsWith("10.") ? "direct" : "nat";
            r["lanMode"] = mode;

            // Is this computer in the mesh host list (= it has a DHCP reservation the node advertises)?
            string meshName = null;
            int hostCount = 0;
            foreach (var h in Items(sys, "hosts"))
            {
                hostCount++;
                if (lanIp != null && S(h, "ip", "") == lanIp) meshName = S(h, "name", null);
            }
            r["meshHosts"] = hostCount;
            r["meshName"] = meshName;
            r["nodeLinked"] = hostCount > 1;

            // Already advertised services that point here?
            var ours = new List<object>();
            foreach (var s in Items(sys, "services"))
            {
                string link = S(s, "link", ""), sip = S(s, "ip", "");
                Uri u;
                bool here = Uri.TryCreate(link, UriKind.Absolute, out u) && u.Port == NetPort &&
                            ((meshName != null && u.Host.StartsWith(meshName, StringComparison.OrdinalIgnoreCase)) || u.Host == lanIp || sip == lanIp);
                if (here) ours.Add(new Dictionary<string, object> { { "name", S(s, "name", "") }, { "link", link } });
            }
            r["advertised"] = ours;

            // Will mesh users get through CamWall's own "who may connect" check?
            bool allowsMesh = NetAccess == "network" && (NetAllowed.Count == 0 || AllowedBy(IPAddress.Parse("10.1.2.3"), NetAccess, NetAllowed));
            r["allowsMesh"] = allowsMesh;
            r["port"] = NetPort;
            r["meshUrl"] = meshName != null ? "http://" + meshName + ".local.mesh" + (NetPort == 80 ? "" : ":" + NetPort) + "/" : null;

            // What to enter on the node: one service for CamWall, and optionally one per camera.
            var sugg = new List<object> { new Dictionary<string, object> { { "name", "CamWall" }, { "protocol", "http" }, { "port", NetPort }, { "path", "/" } } };
            var cams = new List<Camera>();
            lock (CamsLock) cams.AddRange(Cams.Values);
            cams.Sort(delegate(Camera a, Camera b) { return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); });
            foreach (var c in cams)
                sugg.Add(new Dictionary<string, object> { { "name", "CamWall " + c.Name }, { "protocol", "http" }, { "port", NetPort }, { "path", "/?cam=" + Uri.EscapeDataString(c.Id) } });
            r["suggestedServices"] = sugg;
            return r;
        }
    }
}
