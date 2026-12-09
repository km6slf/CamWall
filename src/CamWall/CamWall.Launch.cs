// CamWall - starting the add-ons installed on this computer when CamWall starts (2.2), so one start brings up
// CamWall, CamWall NVR and CamWall AI. The rules (what counts as installed here, never a second copy, services
// versus programs) are in CamWall.Core/AddonLaunch.cs; this file runs them once at startup, keeps the setting and a
// short report for Settings > Add-ons, and writes what it did to the log.
//
// Setting: "launchAddons" (default true). config.json sets the default; once changed in Settings > Add-ons, the
// choice is kept in data/settings.json. config.json "addonPrograms" names copies the usual places don't cover.
using System;
using System.Collections.Generic;
using System.Threading;

namespace CamWall
{
    public static partial class Server
    {
        static volatile bool LaunchAddons = true;
        static bool LaunchAddonsSaved;   // set in Settings > Add-ons (kept in settings.json); else config.json decides
        static readonly object LaunchLock = new object();
        static List<Dictionary<string, object>> LaunchReport = new List<Dictionary<string, object>>();
        static int LaunchRunning;

        static void LoadLaunchSetting(Dictionary<string, object> settings)
        {
            LaunchAddons = B(Cfg, "launchAddons", true);
            LaunchAddonsSaved = settings != null && settings.ContainsKey("launchAddons");
            if (LaunchAddonsSaved) LaunchAddons = B(settings, "launchAddons", LaunchAddons);
        }

        static void SaveLaunchSetting(Dictionary<string, object> d)
        {
            if (LaunchAddonsSaved) d["launchAddons"] = LaunchAddons;
        }

        // Settings > Add-ons: { enabled } saves the switch; turning it on (or { check: true }) runs the check now.
        static string AdminAddonLaunch(Dictionary<string, object> b)
        {
            if (b.ContainsKey("enabled"))
            {
                bool on = B(b, "enabled", LaunchAddons);
                if (on != LaunchAddons || !LaunchAddonsSaved)
                {
                    LaunchAddons = on; LaunchAddonsSaved = true;
                    SaveSettings();
                    Log("add-ons: starting add-ons with CamWall turned " + (on ? "on" : "off") + " in Settings");
                }
            }
            if (LaunchAddons && (B(b, "check", false) || B(b, "enabled", false))) StartThread(delegate { RunAddonLaunch(0); }, "addon-launch");
            return null;
        }

        static Dictionary<string, object> AddonLaunchInfo()
        {
            lock (LaunchLock)
                return new Dictionary<string, object> { { "enabled", LaunchAddons }, { "running", LaunchRunning > 0 }, { "report", new List<Dictionary<string, object>>(LaunchReport) } };
        }

        static void InitAddonLaunch()
        {
            // after the web server is up and the add-ons' own installers or scripts had a moment to start them
            StartThread(delegate { RunAddonLaunch(5000); }, "addon-launch");
        }

        static bool HubIsService()
        {
            try
            {
                if (OperatingSystem.IsWindows()) return Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService();
                if (OperatingSystem.IsMacOS()) return (Environment.GetEnvironmentVariable("XPC_SERVICE_NAME") ?? "").StartsWith("org.camwall.", StringComparison.Ordinal);
                return Microsoft.Extensions.Hosting.Systemd.SystemdHelpers.IsSystemdService();
            }
            catch { return false; }
        }

        static void RunAddonLaunch(int delayMs)
        {
            if (Interlocked.Increment(ref LaunchRunning) > 1) { Interlocked.Decrement(ref LaunchRunning); return; }
            try
            {
                if (delayMs > 0) Thread.Sleep(delayMs);
                if (!Running) return;
                var os = new LaunchOs();
                bool asService = HubIsService();
                object ap; Cfg.TryGetValue("addonPrograms", out ap);
                var report = new List<Dictionary<string, object>>();
                foreach (var kind in AddonLaunch.Kinds)
                {
                    string product = AddonLaunch.Product(kind);
                    try
                    {
                        string elsewhere; List<int> localPorts;
                        PairedWhere(kind, out elsewhere, out localPorts);
                        var f = AddonLaunch.Gather(kind, LaunchAddons, ap as Dictionary<string, object>, AppDir, asService, elsewhere, localPorts, os);
                        var d = AddonLaunch.Decide(f);
                        string result, found = f.Install == null ? "" : f.Install.Describe();
                        if (d.Action == LaunchAction.Skip)
                        {
                            result = "not started: " + d.Reason;
                            Log("add-ons: " + product + ": " + result);
                        }
                        else
                        {
                            Log("add-ons: starting " + product + " (" + d.Reason + ")");
                            string err = AddonLaunch.Start(d, f.Install, os);
                            if (err != null) { result = "could not start it: " + err; Log("add-ons: " + product + ": " + result); }
                            else result = WaitForAddon(kind, product, f, os);
                        }
                        report.Add(new Dictionary<string, object> { { "kind", kind }, { "product", product }, { "found", found },
                                                                    { "action", d.Action == LaunchAction.Skip ? "skipped" : "started" }, { "result", result },
                                                                    { "at", DateTime.UtcNow.ToString("o") } });
                    }
                    catch (Exception e)
                    {
                        Log("add-ons: " + product + ": check failed: " + e.Message);
                        report.Add(new Dictionary<string, object> { { "kind", kind }, { "product", product }, { "found", "" }, { "action", "error" },
                                                                    { "result", "check failed: " + e.Message }, { "at", DateTime.UtcNow.ToString("o") } });
                    }
                }
                lock (LaunchLock) LaunchReport = report;
            }
            finally { Interlocked.Decrement(ref LaunchRunning); }
        }

        // After a start: wait up to 60 s for it to run (a process with its name, or an answer on one of its ports).
        static string WaitForAddon(string kind, string product, LaunchFacts f, LaunchOs os)
        {
            string elsewhere; List<int> localPorts;
            PairedWhere(kind, out elsewhere, out localPorts);
            var ports = AddonLaunch.PortsToProbe(kind, localPorts, f.Install.Home);
            int pid = 0;
            for (int i = 0; i < 30 && Running; i++)
            {
                Thread.Sleep(2000);
                int port = AddonLaunch.AnsweringPort(kind, ports, os);
                if (port > 0)
                {
                    string r = "started; it answers on port " + port;
                    Log("add-ons: " + product + " " + r + " (http://localhost:" + port + "/)");
                    return r;
                }
                if (pid == 0) pid = os.RunningPid(AddonLaunch.ProgramBase(kind));
            }
            string res = pid > 0 ? "started (process " + pid + "), but it doesn't answer on its usual ports yet; see its log"
                                 : "asked to start, but it isn't running a minute later; see its log (it stops at once when another copy uses its data folder)";
            Log("add-ons: " + product + ": " + res);
            return res;
        }

        // Paired add-ons of this kind: elsewhere = the host of one on another computer when none is on this one (else
        // null); localPorts = the ports of those on this computer, and the ports they said they ran on.
        static void PairedWhere(string kind, out string elsewhere, out List<int> localPorts)
        {
            elsewhere = null; localPorts = new List<int>();
            string remote = null; bool local = false;
            foreach (var p in AllPeers())
            {
                if (p.Kind != kind) continue;
                Uri u;
                if (!Uri.TryCreate(p.ServiceUrl ?? "", UriKind.Absolute, out u)) continue;
                if (Net.IsThisComputer(Net.HostAddress(p.ServiceUrl)))
                {
                    local = true;
                    localPorts.Add(u.Port);
                    localPorts.AddRange(Ports.Known(DataDir, p.Id));
                }
                else if (remote == null) remote = u.Host;
            }
            if (!local) elsewhere = remote;
        }
    }
}
