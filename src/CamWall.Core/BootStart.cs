// CamWall.Core - "Start when this computer starts" for CamWall and the add-on services on the same computer
// (the installers no longer set the services to start with the computer; Settings > Add-ons can).
//
// What it reads and changes:
//   Windows   the service's start type: Automatic (delayed) = on, Manual = off, Disabled = off and left alone.
//             Read with sc.exe qc (any service account may). Changed by the "CamWall Startup Helper" task, which runs
//             as SYSTEM and does only this, for these three services only (packaging/windows/StartupHelper.ps1):
//             CamWall's service account may start the task but has no right to change a service itself (that right
//             would let it run any program as SYSTEM).
//   Linux     whether the systemd unit is enabled. Read with systemctl show. Changed with
//             "sudo -n systemctl enable|disable <unit>", allowed for exactly those commands by /etc/sudoers.d/camwall.
//             A masked unit is left alone.
//   elsewhere not offered: a portable copy (CamWall not a service) starts when you start it, a container follows its
//             restart policy, and on a Mac the launchd daemons start with the Mac.
using System;
using System.Collections.Generic;

namespace CamWall
{
    public class BootEntry
    {
        public string Kind;            // "camwall", "nvr", "ai"
        public string Product;
        public string Service;         // service name or systemd unit
        public bool On;                // starts with the computer
        public string State = "";      // "on", "off", "disabled" (Windows), "masked" (Linux), "unknown"
        public bool CanChange;
        public string Note = "";

        public Dictionary<string, object> ToDict()
        {
            return new Dictionary<string, object> { { "kind", Kind }, { "product", Product }, { "service", Service }, { "on", On },
                                                    { "state", State }, { "canChange", CanChange }, { "note", Note } };
        }
    }

    public static class BootStart
    {
        public static readonly string[] Kinds = { "camwall", "nvr", "ai" };

        public static string Product(string kind) { return kind == "camwall" ? "CamWall" : AddonLaunch.Product(kind); }

        public static string ServiceName(string kind, string platform)
        {
            if (kind != "camwall") return AddonLaunch.ServiceName(kind, platform);
            if (platform == "windows") return "CamWall";
            if (platform == "macos") return "org.camwall.camwall";
            return "camwall.service";
        }

        // Why the option isn't offered here, or null when it is.
        public static string Unavailable(LaunchOs os, bool hubIsService)
        {
            if (os.InContainer)
                return "CamWall runs in a container: whether it starts with the computer is set by the container's restart policy (for example docker run --restart unless-stopped, or restart: unless-stopped in docker-compose.yml).";
            if (os.Platform == "macos")
                return "On a Mac, CamWall and its add-ons run as launchd daemons, which start with the Mac. To stop that: sudo launchctl disable system/org.camwall.camwall (and system/org.camwall.nvr, system/org.camwall.ai); \"enable\" undoes it.";
            if (!hubIsService)
                return "CamWall runs as a program here, not as a service, so it starts when you start it. Install CamWall with its installer (Windows) or package (Linux) to have a service that can start with the computer.";
            if (os.Platform == "linux" && AddonLaunch.Systemctl(os) == null)
                return "systemctl was not found on this computer.";
            return null;
        }

        // CamWall's own service, then the add-on services installed on this computer (missing ones are left out).
        public static List<BootEntry> List(LaunchOs os)
        {
            var l = new List<BootEntry>();
            foreach (var k in Kinds)
            {
                var e = Query(k, os);
                if (e != null) l.Add(e);
            }
            return l;
        }

        public static BootEntry Query(string kind, LaunchOs os)
        {
            string name = ServiceName(kind, os.Platform);
            var e = new BootEntry { Kind = kind, Product = Product(kind), Service = name };
            if (os.Windows)
            {
                var qc = os.Run(ScExe(), new[] { "qc", name });
                if (qc.Item1 != 0) return null;
                int startType; string prog;
                AddonLaunch.ParseScQc(qc.Item2, out startType, out prog);
                switch (startType)
                {
                    case 0: case 1: case 2: e.State = "on"; e.On = true; e.CanChange = true; break;
                    case 3: e.State = "off"; e.CanChange = true; break;
                    case 4: e.State = "disabled"; e.Note = "Its startup type is Disabled (turned off on purpose); change it in Services (services.msc)."; break;
                    default: e.State = "unknown"; e.Note = "Could not read its startup type."; break;
                }
                return e;
            }
            if (os.Platform == "linux")
            {
                string systemctl = AddonLaunch.Systemctl(os);
                if (systemctl == null) return null;
                var r = os.Run(systemctl, new[] { "show", name, "--property=LoadState,UnitFileState" });
                if (r.Item1 != 0) return null;
                var p = AddonLaunch.ParseKeyValues(r.Item2);
                string load, ufs;
                p.TryGetValue("LoadState", out load); p.TryGetValue("UnitFileState", out ufs);
                load = load ?? ""; ufs = ufs ?? "";
                if (load == "" || load == "not-found") return null;
                if (load == "masked" || ufs.StartsWith("masked", StringComparison.Ordinal))
                {
                    e.State = "masked"; e.Note = "The unit is masked (turned off on purpose): sudo systemctl unmask " + name + " undoes that.";
                }
                else if (ufs == "enabled" || ufs == "enabled-runtime") { e.State = "on"; e.On = true; e.CanChange = true; }
                else if (ufs == "disabled") { e.State = "off"; e.CanChange = true; }
                else { e.State = "unknown"; e.Note = "Its unit file state is \"" + ufs + "\"; change it with systemctl."; }
                return e;
            }
            return null;
        }

        // Linux: enable or disable the unit (not start or stop it). Returns null when done, else why not.
        public static string SetLinux(BootEntry e, bool on, LaunchOs os)
        {
            string systemctl = AddonLaunch.Systemctl(os);
            if (systemctl == null) return "systemctl not found";
            string verb = on ? "enable" : "disable";
            var r = os.IsRoot ? os.Run(systemctl, new[] { verb, e.Service }) : os.Run("sudo", new[] { "-n", systemctl, verb, e.Service });
            if (r.Item1 == 0) return null;
            string why = System.Text.RegularExpressions.Regex.Replace((r.Item2 ?? "").Trim(), @"\s+", " ");
            if (why.Length > 200) why = why.Substring(0, 200) + "...";
            return "could not " + verb + " " + e.Service + " (" + why + "). The CamWall package lets its service account do this (/etc/sudoers.d/camwall, from this version on); otherwise run: sudo systemctl " + verb + " " + e.Service;
        }

        // Windows: what the Startup Helper task is asked to do (data/startup-request.json).
        public static Dictionary<string, object> WindowsRequest(string id, BootEntry e, bool on)
        {
            return new Dictionary<string, object> { { "id", id }, { "service", e.Service }, { "start", on ? "auto" : "manual" } };
        }

        public static bool KnownKind(string kind) { return Array.IndexOf(Kinds, kind) >= 0; }

        static string ScExe() { return System.IO.Path.Combine(Environment.SystemDirectory ?? @"C:\Windows\System32", "sc.exe"); }
    }
}
