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
        // Checks asked for and done (under LaunchLock): a check asked for while one runs makes that one go round again,
        // so every request gets a check that started after it.
        static int LaunchAsked, LaunchDone;
        static bool LaunchBusy;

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

        // Settings > Add-ons: { enabled } saves the switch; turning it on (or { check: true }) runs the check now. The
        // reply carries that check's result: it waits up to 20 s for it, and when an add-on is still starting after
        // that the reply says "running" with what is known so far (the page asks again until it is done). It never
        // carries an earlier check's result as if it were this one's.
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
                // turned off: the list says nothing rather than what an earlier check found
                if (!on) lock (LaunchLock) if (!LaunchBusy) LaunchReport = new List<Dictionary<string, object>>();
            }
            if (LaunchAddons && (B(b, "check", false) || B(b, "enabled", false)))
            {
                int ticket = AskAddonLaunch();
                var until = DateTime.UtcNow.AddSeconds(20);
                while (DateTime.UtcNow < until)
                {
                    lock (LaunchLock) if (LaunchDone >= ticket) break;
                    Thread.Sleep(250);
                }
            }
            return null;
        }

        static Dictionary<string, object> AddonLaunchInfo()
        {
            var boot = BootStartInfo();   // CamWall.Boot.cs (runs sc.exe / systemctl: outside the lock)
            lock (LaunchLock)
            {
                var report = new List<Dictionary<string, object>>();
                foreach (var r in LaunchReport) report.Add(new Dictionary<string, object>(r));
                return new Dictionary<string, object> { { "enabled", LaunchAddons }, { "running", LaunchBusy || LaunchDone < LaunchAsked }, { "report", report },
                                                        { "bootStart", boot } };
            }
        }

        static void InitAddonLaunch()
        {
            // after the web server is up and the add-ons' own installers or scripts had a moment to start them
            StartThread(delegate { Thread.Sleep(5000); if (Running) AskAddonLaunch(); }, "addon-launch");
        }

        // Ask for a check; returns its ticket (done when LaunchDone >= ticket).
        static int AskAddonLaunch()
        {
            int ticket;
            lock (LaunchLock) ticket = ++LaunchAsked;
            StartThread(RunAddonLaunch, "addon-launch");
            return ticket;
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

        static Dictionary<string, object> ReportLine(string kind, string action, string found, string result)
        {
            return new Dictionary<string, object> { { "kind", kind }, { "product", AddonLaunch.Product(kind) }, { "found", found ?? "" },
                                                    { "action", action }, { "result", result }, { "at", DateTime.UtcNow.ToString("o") } };
        }

        // the report fills in as the check goes: every add-on "checking..." first, then each line as it is known
        static void SetReportLine(int index, Dictionary<string, object> line)
        {
            lock (LaunchLock)
            {
                var l = new List<Dictionary<string, object>>(LaunchReport);
                if (index < l.Count) l[index] = line; else l.Add(line);
                LaunchReport = l;
            }
        }

        static void RunAddonLaunch()
        {
            lock (LaunchLock)
            {
                if (LaunchBusy) return;   // the check that runs goes round again for this request
                LaunchBusy = true;
            }
            try
            {
                while (true)
                {
                    int ticket;
                    lock (LaunchLock)
                    {
                        ticket = LaunchAsked;
                        var pending = new List<Dictionary<string, object>>();
                        foreach (var kind in AddonLaunch.Kinds) pending.Add(ReportLine(kind, "checking", "", "checking..."));
                        LaunchReport = pending;
                    }
                    if (Running) CheckAddonsOnce();
                    lock (LaunchLock)
                    {
                        LaunchDone = ticket;
                        if (LaunchAsked == ticket || !Running) { LaunchBusy = false; LaunchDone = LaunchAsked; return; }
                    }
                }
            }
            catch (Exception e)
            {
                Log("add-ons: check failed: " + e.Message);
                lock (LaunchLock) { LaunchBusy = false; LaunchDone = LaunchAsked; }
            }
        }

        static void CheckAddonsOnce()
        {
            var os = new LaunchOs();
            bool asService = HubIsService();
            object ap; Cfg.TryGetValue("addonPrograms", out ap);
            for (int k = 0; k < AddonLaunch.Kinds.Length; k++)
            {
                string kind = AddonLaunch.Kinds[k];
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
                        SetReportLine(k, ReportLine(kind, "skipped", found, result));
                        continue;
                    }
                    Log("add-ons: starting " + product + " (" + d.Reason + ")");
                    SetReportLine(k, ReportLine(kind, "starting", found, "starting it (" + d.Reason + ")..."));
                    string err = AddonLaunch.Start(d, f.Install, os);
                    if (err != null) { result = "could not start it: " + err; Log("add-ons: " + product + ": " + result); }
                    else result = WaitForAddon(kind, product, f, os);
                    SetReportLine(k, ReportLine(kind, "started", found, result));
                }
                catch (Exception e)
                {
                    Log("add-ons: " + product + ": check failed: " + e.Message);
                    SetReportLine(k, ReportLine(kind, "error", "", "check failed: " + e.Message));
                }
            }
        }

        // After a start: wait up to 60 s for it to run (a process with its name, or an answer on one of its ports).
        static string WaitForAddon(string kind, string product, LaunchFacts f, LaunchOs os)
        {
            string elsewhere; List<int> localPorts;
            PairedWhere(kind, out elsewhere, out localPorts);
            var ports = AddonLaunch.PortsToProbe(kind, localPorts, f.Install.Home);
            int pid = 0;
            // by the clock: on Windows each port where nothing listens takes the whole probe timeout
            var until = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < until && Running)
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
