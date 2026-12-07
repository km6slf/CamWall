// CamWall - announce "camwall.local" and an "http" service on the local network (mDNS / Bonjour), so LAN users can
// open http://camwall.local:<port>/ without knowing the IP address. The responder itself is CamWall.Core's
// MdnsResponder (shared with the add-ons, which announce _camwall-nvr._tcp and _camwall-ai._tcp for the Add-ons tab).
// mDNS stays on one network segment: it doesn't cross routers or the AREDN mesh (use an advertised service there).
using System.Collections.Generic;

namespace CamWall
{
    public static partial class Server
    {
        static string MdnsHost = "camwall", MdnsStatusOff = "off";
        static MdnsResponder Responder;

        static string MdnsStatus { get { return Responder != null ? Responder.Status : MdnsStatusOff; } }

        static void InitMdns()
        {
            if (!B(Cfg, "mdns", true)) { MdnsStatusOff = "off (\"mdns\": false in config.json)"; return; }
            MdnsHost = MdnsResponder.HostLabel(S(Cfg, "mdnsName", "camwall"), "camwall");
            Responder = new MdnsResponder {
                Host = MdnsHost, Log = Log,
                Enabled = () => NetAccess == "network",       // "this computer only": don't advertise
                Allowed = a => ClientAllowed(a) };             // don't answer networks that aren't allowed to connect
            Responder.Services.Add(new MdnsService { Type = "_http._tcp", Instance = S(Cfg, "mdnsServiceName", "CamWall"), Port = NetPort, Txt = new List<string> { "path=/" } });
            Responder.Start();
        }

        static string MdnsFqdn { get { return MdnsHost + ".local"; } }
    }
}
