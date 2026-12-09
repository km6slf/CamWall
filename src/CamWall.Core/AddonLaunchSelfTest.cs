// CamWall.Core - deterministic self-test of starting the local add-ons (AddonLaunch.cs): CamWall --selftest
//
// A fake operating system (files, commands, processes and answers on ports, all made up) goes through the real
// detection, decision and start code: which install is found (config.json, service, a copy next to CamWall), the
// "never a second copy" checks, services versus programs, a CamWall service versus a CamWall program, add-ons paired on
// another computer, CamWall in a container, "start when this computer starts" (BootStart.cs), and the parsers for
// sc.exe and systemctl output. Nothing is started or changed for real. Prints a table and
// returns the number of failures as the exit code.
using System;
using System.Collections.Generic;
using System.IO;

namespace CamWall
{
    public static class AddonLaunchSelfTest
    {
        static readonly List<string[]> rows = new List<string[]>();
        static int fails;

        static void Check(string area, string scenario, string expect, string got, bool pass)
        {
            if (!pass) fails++;
            rows.Add(new[] { area, scenario, expect, got ?? "(null)", pass ? "PASS" : "FAIL" });
        }
        static void Same(string area, string scenario, string expect, string got) { Check(area, scenario, expect, got, expect == got); }
        static void Has(string area, string scenario, string part, string got) { Check(area, scenario, "... " + part + " ...", got, got != null && got.Contains(part)); }

        // A made-up computer: files that exist, command answers by "file arg arg", a process list and port answers.
        class FakeOs
        {
            public readonly HashSet<string> Files = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> Dirs = new HashSet<string>(StringComparer.Ordinal);
            public readonly Dictionary<string, Tuple<int, string>> Commands = new Dictionary<string, Tuple<int, string>>();
            public readonly List<string> Ran = new List<string>();
            public readonly Dictionary<string, int> Procs = new Dictionary<string, int>();
            public readonly Dictionary<int, string> PortAnswers = new Dictionary<int, string>();
            public readonly List<int> Probed = new List<int>();

            public LaunchOs Make(string platform, bool root = false, bool container = false)
            {
                return new LaunchOs
                {
                    Platform = platform, IsRoot = root, InContainer = container,
                    FileExists = f => Files.Contains(f),
                    DirExists = d => Dirs.Contains(d),
                    Run = (file, args) =>
                    {
                        string key = Path.GetFileName(file) + " " + string.Join(" ", args);
                        Ran.Add(key);
                        Tuple<int, string> r;
                        return Commands.TryGetValue(key, out r) ? r : Tuple.Create(1, "unknown command");
                    },
                    RunningPid = n => { int p; return Procs.TryGetValue(n, out p) ? p : 0; },
                    Probe = (port, path) => { Probed.Add(port); string s; return PortAnswers.TryGetValue(port, out s) ? s : null; }
                };
            }
        }

        const string ScQcNvr =
            "[SC] QueryServiceConfig SUCCESS\r\n\r\nSERVICE_NAME: CamWallNVR\r\n        TYPE               : 10  WIN32_OWN_PROCESS\r\n" +
            "        START_TYPE         : 2   AUTO_START  (DELAYED)\r\n        ERROR_CONTROL      : 1   NORMAL\r\n" +
            "        BINARY_PATH_NAME   : \"C:\\Program Files\\CamWall NVR\\CamWallNVR.exe\" --home \"C:\\ProgramData\\CamWallNVR\"\r\n" +
            "        LOAD_ORDER_GROUP   :\r\n        TAG                : 0\r\n        DISPLAY_NAME       : CamWall NVR\r\n" +
            "        DEPENDENCIES       :\r\n        SERVICE_START_NAME : NT SERVICE\\CamWallNvr\r\n";
        static string ScQuery(int state, string name)
        {
            return "\r\nSERVICE_NAME: CamWallNVR\r\n        TYPE               : 10  WIN32_OWN_PROCESS\r\n        STATE              : " + state + "  " + name +
                   "\r\n                                (NOT_STOPPABLE, NOT_PAUSABLE, IGNORES_SHUTDOWN)\r\n        WIN32_EXIT_CODE    : 0  (0x0)\r\n";
        }
        static string SystemdShow(string load, string active, string ufs)
        {
            return "LoadState=" + load + "\nActiveState=" + active + "\nUnitFileState=" + ufs +
                   "\nExecStart={ path=/opt/camwall-nvr/CamWallNVR ; argv[]=/opt/camwall-nvr/CamWallNVR --home /var/lib/camwall-nvr ; ignore_errors=no ; start_time=[n/a] ; stop_time=[n/a] ; pid=0 ; code=(null) ; status=0/0 }\n";
        }
        const string NvrStatus = "{\"ok\":true,\"product\":\"CamWall NVR\",\"version\":\"0.1.0\"}";
        const string AiStatus = "{\"ok\":true,\"product\":\"CamWall AI\",\"id\":\"x\"}";

        public static int Run()
        {
            RunDecide();
            RunParsers();
            RunFind();
            RunGather();
            RunStart();
            RunBootStart();
            int w0 = 0, w1 = 0, w2 = 0, w3 = 0;
            foreach (var r in rows) { w0 = Math.Max(w0, r[0].Length); w1 = Math.Max(w1, r[1].Length); w2 = Math.Max(w2, r[2].Length); w3 = Math.Max(w3, Math.Min(90, r[3].Length)); }
            Console.WriteLine("| " + "Area".PadRight(w0) + " | " + "Scenario".PadRight(w1) + " | " + "Expected".PadRight(w2) + " | " + "Got".PadRight(w3) + " | Result |");
            Console.WriteLine("|" + new string('-', w0 + 2) + "|" + new string('-', w1 + 2) + "|" + new string('-', w2 + 2) + "|" + new string('-', w3 + 2) + "|--------|");
            foreach (var r in rows)
            {
                string got = r[3].Length > 90 ? r[3].Substring(0, 87) + "..." : r[3];
                Console.WriteLine("| " + r[0].PadRight(w0) + " | " + r[1].PadRight(w1) + " | " + r[2].PadRight(w2) + " | " + got.PadRight(w3) + " | " + r[4].PadRight(6) + " |");
            }
            Console.WriteLine();
            Console.WriteLine(rows.Count + " checks, " + fails + " failed");
            return fails;
        }

        static AddonInstall Svc(AddonInstallType t, string state, bool disabled = false)
        {
            string name = t == AddonInstallType.WindowsService ? "CamWallNVR" : t == AddonInstallType.Systemd ? "camwall-nvr.service" : "org.camwall.nvr";
            return new AddonInstall { Kind = "nvr", Type = t, Service = name, State = state, Disabled = disabled };
        }
        static AddonInstall Prog() { return new AddonInstall { Kind = "nvr", Type = AddonInstallType.Program, Program = "/apps/nvr/CamWallNVR", Source = "next to CamWall" }; }

        static string Act(LaunchFacts f) { var d = AddonLaunch.Decide(f); return d.Action + ": " + d.Reason; }

        static void RunDecide()
        {
            const string A = "decide";
            Has(A, "turned off", "Skip: starting add-ons with CamWall is turned off", Act(new LaunchFacts { Kind = "nvr", Enabled = false, Install = Prog() }));
            Has(A, "nothing installed", "Skip: not installed on this computer", Act(new LaunchFacts { Kind = "nvr" }));
            Has(A, "paired on another computer", "Skip: CamWall is paired with the CamWall NVR at 10.0.0.5", Act(new LaunchFacts { Kind = "nvr", Install = Prog(), PairedElsewhere = "10.0.0.5" }));
            Has(A, "process already running", "Skip: already running (process 4242)", Act(new LaunchFacts { Kind = "nvr", Install = Prog(), RunningPid = 4242 }));
            Has(A, "answers on a port", "Skip: already running (it answers on port 8099)", Act(new LaunchFacts { Kind = "nvr", Install = Svc(AddonInstallType.WindowsService, "stopped"), AnswersOnPort = 8099 }));
            Has(A, "Windows service stopped", "StartService: its Windows service CamWallNVR is stopped", Act(new LaunchFacts { Kind = "nvr", Install = Svc(AddonInstallType.WindowsService, "stopped") }));
            Has(A, "Windows service stopped, CamWall a service", "StartService", Act(new LaunchFacts { Kind = "nvr", Install = Svc(AddonInstallType.WindowsService, "stopped"), HubIsService = true }));
            Has(A, "Windows service running", "Skip: its Windows service CamWallNVR is already running", Act(new LaunchFacts { Kind = "nvr", Install = Svc(AddonInstallType.WindowsService, "running") }));
            Has(A, "Windows service starting", "Skip: its Windows service CamWallNVR is already starting", Act(new LaunchFacts { Kind = "nvr", Install = Svc(AddonInstallType.WindowsService, "starting") }));
            Has(A, "Windows service stopping", "Skip: its Windows service CamWallNVR is stopping", Act(new LaunchFacts { Kind = "nvr", Install = Svc(AddonInstallType.WindowsService, "stopping") }));
            Has(A, "Windows service set to Disabled", "Skip: its Windows service CamWallNVR is set to Disabled, so it was turned off on purpose", Act(new LaunchFacts { Kind = "nvr", Install = Svc(AddonInstallType.WindowsService, "stopped", true) }));
            Has(A, "systemd unit failed", "StartService: its systemd unit camwall-nvr.service is stopped", Act(new LaunchFacts { Kind = "nvr", Install = Svc(AddonInstallType.Systemd, "stopped") }));
            Has(A, "systemd unit masked", "Skip: its systemd unit camwall-nvr.service is masked, so it was turned off on purpose", Act(new LaunchFacts { Kind = "nvr", Install = Svc(AddonInstallType.Systemd, "stopped", true) }));
            Has(A, "in a container, nothing found", "Skip: CamWall runs in a container, and add-ons are not started from inside a container", Act(new LaunchFacts { Kind = "nvr", InContainer = true }));
            Has(A, "not found, but answers on its port", "Skip: already running (it answers on port 8089)", Act(new LaunchFacts { Kind = "nvr", AnswersOnPort = 8089 }));
            Has(A, "container, answers on its port", "Skip: already running (it answers on port 8090)", Act(new LaunchFacts { Kind = "ai", InContainer = true, AnswersOnPort = 8090 }));
            Has(A, "container, a configured copy inside it", "StartProgram", Act(new LaunchFacts { Kind = "nvr", InContainer = true, Install = Prog() }));
            Has(A, "systemd state unknown", "StartService: its systemd unit camwall-nvr.service is not running", Act(new LaunchFacts { Kind = "nvr", Install = Svc(AddonInstallType.Systemd, "") }));
            Has(A, "launchd daemon not running", "sudo launchctl bootstrap system /Library/LaunchDaemons/org.camwall.nvr.plist", Act(new LaunchFacts { Kind = "nvr", Install = Svc(AddonInstallType.Launchd, "") }));
            Has(A, "program, CamWall a program", "StartProgram: found program /apps/nvr/CamWallNVR", Act(new LaunchFacts { Kind = "nvr", Install = Prog() }));
            Has(A, "program, CamWall a service", "Skip: CamWall runs as a service, which starts add-on services but not programs", Act(new LaunchFacts { Kind = "nvr", Install = Prog(), HubIsService = true }));
            Has(A, "AI product name", "CamWall AI at host-b", Act(new LaunchFacts { Kind = "ai", Install = Prog(), PairedElsewhere = "host-b" }));
        }

        static void RunParsers()
        {
            const string A = "parse";
            int st; string prog;
            AddonLaunch.ParseScQc(ScQcNvr, out st, out prog);
            Same(A, "sc qc start type (delayed auto)", "2", st.ToString());
            Same(A, "sc qc program (quoted, with --home)", @"C:\Program Files\CamWall NVR\CamWallNVR.exe", prog);
            AddonLaunch.ParseScQc(ScQcNvr.Replace("2   AUTO_START  (DELAYED)", "4   DISABLED"), out st, out prog);
            Same(A, "sc qc start type disabled", "4", st.ToString());
            Same(A, "unquoted path with spaces", @"C:\Program Files\CamWall AI\CamWallAI.exe", AddonLaunch.FirstToken(@"C:\Program Files\CamWall AI\CamWallAI.exe --port 8090"));
            Same(A, "plain path", "/opt/camwall-ai/CamWallAI", AddonLaunch.FirstToken("/opt/camwall-ai/CamWallAI --home /var/lib/camwall-ai"));
            Same(A, "sc query 1", "stopped", AddonLaunch.ScState(ScQuery(1, "STOPPED")));
            Same(A, "sc query 2", "starting", AddonLaunch.ScState(ScQuery(2, "START_PENDING")));
            Same(A, "sc query 3", "stopping", AddonLaunch.ScState(ScQuery(3, "STOP_PENDING")));
            Same(A, "sc query 4", "running", AddonLaunch.ScState(ScQuery(4, "RUNNING")));
            Same(A, "sc query garbage", "", AddonLaunch.ScState("[SC] EnumQueryServicesStatus:OpenService FAILED 1060:"));
            var kv = AddonLaunch.ParseKeyValues(SystemdShow("loaded", "failed", "enabled"));
            Same(A, "systemctl show LoadState", "loaded", kv["LoadState"]);
            Same(A, "systemctl failed", "stopped", AddonLaunch.SystemdState(kv["ActiveState"]));
            Same(A, "systemctl activating", "starting", AddonLaunch.SystemdState("activating"));
            Same(A, "systemctl active", "running", AddonLaunch.SystemdState("active"));
            Same(A, "systemctl unknown", "", AddonLaunch.SystemdState("weird"));
        }

        static void RunFind()
        {
            const string A = "find";
            // Windows: the NVR service, stopped, delayed auto start
            var w = new FakeOs();
            w.Commands["sc.exe qc CamWallNVR"] = Tuple.Create(0, ScQcNvr);
            w.Commands["sc.exe query CamWallNVR"] = Tuple.Create(0, ScQuery(1, "STOPPED"));
            w.Commands["sc.exe qc CamWallAi"] = Tuple.Create(1060, "[SC] OpenService FAILED 1060:");
            var i = AddonLaunch.Find("nvr", null, @"C:\Program Files\CamWall", w.Make("windows"));
            Same(A, "Windows NVR service", "WindowsService CamWallNVR stopped disabled=False", i == null ? null : i.Type + " " + i.Service + " " + i.State + " disabled=" + i.Disabled);
            Same(A, "Windows NVR service program", @"C:\Program Files\CamWall NVR\CamWallNVR.exe", i == null ? null : i.Program);
            var wm = new FakeOs();
            wm.Commands["sc.exe qc CamWallNVR"] = Tuple.Create(0, ScQcNvr.Replace("2   AUTO_START  (DELAYED)", "3   DEMAND_START"));
            wm.Commands["sc.exe query CamWallNVR"] = Tuple.Create(0, ScQuery(1, "STOPPED"));
            i = AddonLaunch.Find("nvr", null, @"C:\Program Files\CamWall", wm.Make("windows"));
            Same(A, "Windows Manual (demand) service: startable", "StartService disabled=False", i == null ? null : AddonLaunch.Decide(new LaunchFacts { Kind = "nvr", Install = i }).Action + " disabled=" + i.Disabled);
            wm.Commands["sc.exe qc CamWallNVR"] = Tuple.Create(0, ScQcNvr.Replace("2   AUTO_START  (DELAYED)", "4   DISABLED"));
            i = AddonLaunch.Find("nvr", null, @"C:\Program Files\CamWall", wm.Make("windows"));
            Same(A, "Windows Disabled service: left alone", "Skip disabled=True", i == null ? null : AddonLaunch.Decide(new LaunchFacts { Kind = "nvr", Install = i }).Action + " disabled=" + i.Disabled);
            var none = AddonLaunch.Find("ai", null, @"C:\Program Files\CamWall", w.Make("windows"));
            Check(A, "Windows AI: no service, no copy", "null", none == null ? "null" : none.Describe(), none == null);

            // Linux: units
            var l = new FakeOs();
            l.Files.Add("/usr/bin/systemctl");
            l.Commands["systemctl show camwall-nvr.service --property=LoadState,ActiveState,UnitFileState,ExecStart"] = Tuple.Create(0, SystemdShow("loaded", "inactive", "enabled"));
            l.Commands["systemctl show camwall-ai.service --property=LoadState,ActiveState,UnitFileState,ExecStart"] = Tuple.Create(0, "LoadState=not-found\nActiveState=inactive\nUnitFileState=\n");
            i = AddonLaunch.Find("nvr", null, "/opt/camwall", l.Make("linux"));
            Same(A, "Linux NVR unit", "Systemd camwall-nvr.service stopped disabled=False /opt/camwall-nvr/CamWallNVR",
                 i == null ? null : i.Type + " " + i.Service + " " + i.State + " disabled=" + i.Disabled + " " + i.Program);
            var nf = AddonLaunch.Find("ai", null, "/opt/camwall", l.Make("linux"));
            Check(A, "Linux AI unit not-found", "null", nf == null ? "null" : nf.Describe(), nf == null);
            l.Commands["systemctl show camwall-nvr.service --property=LoadState,ActiveState,UnitFileState,ExecStart"] = Tuple.Create(0, SystemdShow("masked", "inactive", "masked"));
            i = AddonLaunch.Find("nvr", null, "/opt/camwall", l.Make("linux"));
            Same(A, "Linux NVR unit masked", "disabled=True", i == null ? null : "disabled=" + i.Disabled);
            l.Commands["systemctl show camwall-nvr.service --property=LoadState,ActiveState,UnitFileState,ExecStart"] = Tuple.Create(0, SystemdShow("loaded", "inactive", "disabled"));
            i = AddonLaunch.Find("nvr", null, "/opt/camwall", l.Make("linux"));
            Same(A, "Linux unit not enabled (the default): startable", "StartService disabled=False", i == null ? null : AddonLaunch.Decide(new LaunchFacts { Kind = "nvr", Install = i }).Action + " disabled=" + i.Disabled);
            var n = new FakeOs();
            var ns = AddonLaunch.Find("nvr", null, "/opt/camwall", n.Make("linux"));
            Check(A, "Linux without systemd", "null", ns == null ? "null" : ns.Describe(), ns == null);

            // macOS: launchd plist
            var m = new FakeOs();
            m.Files.Add("/Library/LaunchDaemons/org.camwall.ai.plist");
            i = AddonLaunch.Find("ai", null, "/Library/CamWall", m.Make("macos"));
            Same(A, "macOS AI daemon", "Launchd org.camwall.ai", i == null ? null : i.Type + " " + i.Service);

            // a copy next to CamWall (portable zips unpacked side by side), program names per platform
            string hub = Path.Combine("apps", "CamWall");
            var p = new FakeOs();
            string sib = Path.Combine("apps", "CamWall NVR", "CamWallNVR.exe");
            p.Files.Add(sib);
            i = AddonLaunch.Find("nvr", null, hub, p.Make("windows"));
            Same(A, "sibling folder 'CamWall NVR' (Windows)", sib, i == null ? null : i.Program);
            Same(A, "sibling: plain program, own home", "Program home=null", i == null ? null : i.Type + " home=" + (i.Home ?? "null"));
            var p2 = new FakeOs();
            string same = Path.Combine(hub, "CamWallAI");
            p2.Files.Add(same); p2.Files.Add(Path.Combine("apps", "ai", "CamWallAI"));
            i = AddonLaunch.Find("ai", null, hub + Path.DirectorySeparatorChar, p2.Make("linux"));
            Same(A, "CamWall's own folder first (Linux name)", same, i == null ? null : i.Program);
            var c = AddonLaunch.ProgramCandidates("ai", hub, true);
            Same(A, "candidates (AI, Windows)", string.Join("|", new[] { Path.Combine(hub, "CamWallAI.exe"), Path.Combine("apps", "CamWall AI", "CamWallAI.exe"),
                 Path.Combine("apps", "CamWallAI", "CamWallAI.exe"), Path.Combine("apps", "camwall-ai", "CamWallAI.exe"), Path.Combine("apps", "ai", "CamWallAI.exe") }), string.Join("|", c));

            // config.json addonPrograms wins over a service and a sibling
            var cfg = new Dictionary<string, object> { { "nvr", new Dictionary<string, object> { { "program", "D:/x/CamWallNVR.exe" }, { "home", "D:/homes/nvr" } } }, { "ai", "D:/ai" } };
            i = AddonLaunch.Find("nvr", cfg, @"C:\Program Files\CamWall", w.Make("windows"));
            Same(A, "config program + home beats the service", "Program D:/x/CamWallNVR.exe home=D:/homes/nvr", i == null ? null : i.Type + " " + i.Program + " home=" + i.Home);
            var fo = new FakeOs(); fo.Dirs.Add("D:/ai");
            i = AddonLaunch.Find("ai", cfg, @"C:\Program Files\CamWall", fo.Make("windows"));
            Same(A, "config folder: program inside it", Path.Combine("D:/ai", "CamWallAI.exe"), i == null ? null : i.Program);
            var ce = AddonLaunch.Configured("nvr", new Dictionary<string, object> { { "nvr", "" } }, fo.Make("windows"));
            Check(A, "config empty string: ignored", "null", ce == null ? "null" : ce.Describe(), ce == null);
        }

        static void RunGather()
        {
            const string A = "gather";
            string hub = Path.Combine("apps", "CamWall");
            string sib = Path.Combine("apps", "nvr", "CamWallNVR.exe");
            Func<FakeOs> mk = () => { var o = new FakeOs(); o.Files.Add(sib); o.Commands["sc.exe qc CamWallNVR"] = Tuple.Create(1060, ""); return o; };

            var a = mk();
            var f = AddonLaunch.Gather("nvr", true, null, hub, false, null, null, a.Make("windows"));
            Same(A, "found, idle: start the program", "StartProgram", AddonLaunch.Decide(f).Action.ToString());
            Same(A, "probes usual ports + fallbacks", "8089,8099,8109,8119", string.Join(",", a.Probed));

            var b = mk(); b.Procs["CamWallNVR"] = 777;
            f = AddonLaunch.Gather("nvr", true, null, hub, false, null, null, b.Make("windows"));
            Has(A, "same program name running", "already running (process 777)", AddonLaunch.Decide(f).Reason);

            var c = mk(); c.PortAnswers[8109] = NvrStatus;
            f = AddonLaunch.Gather("nvr", true, null, hub, false, null, null, c.Make("windows"));
            Has(A, "answers on a fallback port", "already running (it answers on port 8109)", AddonLaunch.Decide(f).Reason);

            var d = mk(); d.PortAnswers[8089] = AiStatus; d.PortAnswers[8099] = "<html>something else</html>";
            f = AddonLaunch.Gather("nvr", true, null, hub, false, null, null, d.Make("windows"));
            Same(A, "another program on its port doesn't count", "StartProgram", AddonLaunch.Decide(f).Action.ToString());

            var e = mk(); e.PortAnswers[18089] = NvrStatus;
            f = AddonLaunch.Gather("nvr", true, null, hub, false, null, new[] { 18089 }, e.Make("windows"));
            Has(A, "paired copy's own port checked first", "port 18089", AddonLaunch.Decide(f).Reason);
            Same(A, "paired port probed before usual ones", "18089", e.Probed.Count > 0 ? e.Probed[0].ToString() : "");

            var g = mk();
            f = AddonLaunch.Gather("nvr", false, null, hub, false, null, null, g.Make("windows"));
            Check(A, "turned off: nothing looked at", "no probes, no commands", g.Probed.Count + " probes, " + g.Ran.Count + " commands", g.Probed.Count == 0 && g.Ran.Count == 0);
            Has(A, "turned off: reason", "turned off", AddonLaunch.Decide(f).Reason);

            var h = mk();
            f = AddonLaunch.Gather("nvr", true, null, hub, false, "192.168.1.30", null, h.Make("windows"));
            Has(A, "paired elsewhere: left alone", "on another computer", AddonLaunch.Decide(f).Reason);
            Check(A, "paired elsewhere: no probing", "0 probes", h.Probed.Count + " probes", h.Probed.Count == 0);

            // CamWall in a container with host networking, the add-ons as .deb services on the host (B60 2.2.1, R3)
            var k = new FakeOs(); k.PortAnswers[8089] = NvrStatus;
            f = AddonLaunch.Gather("nvr", true, null, "/opt/camwall", false, null, null, k.Make("linux", false, true));
            Has(A, "container, NVR on the host answers", "already running (it answers on port 8089)", AddonLaunch.Decide(f).Reason);
            var k2 = new FakeOs();
            f = AddonLaunch.Gather("ai", true, null, "/opt/camwall", false, null, null, k2.Make("linux", false, true));
            Has(A, "container, nothing answers", "not started from inside a container", AddonLaunch.Decide(f).Reason);
            var k3 = new FakeOs(); k3.PortAnswers[18089] = NvrStatus;
            f = AddonLaunch.Gather("nvr", true, null, "/opt/camwall", false, null, new[] { 18089 }, k3.Make("linux"));
            Has(A, "not found here, a paired copy here answers", "already running (it answers on port 18089)", AddonLaunch.Decide(f).Reason);
            var k4 = new FakeOs();
            f = AddonLaunch.Gather("nvr", true, null, "/opt/camwall", false, null, null, k4.Make("linux"));
            Has(A, "not found, nothing answers", "not installed on this computer", AddonLaunch.Decide(f).Reason);
            Same(A, "not found: only the usual port probed", "8089", string.Join(",", k4.Probed));
        }

        static void RunBootStart()
        {
            const string A = "boot start";
            var w = new FakeOs();
            Has(A, "portable copy: not offered", "runs as a program here", BootStart.Unavailable(w.Make("windows"), false));
            Has(A, "container: not offered", "restart policy", BootStart.Unavailable(w.Make("linux", false, true), true));
            Has(A, "macOS: not offered", "launchctl disable system/org.camwall.camwall", BootStart.Unavailable(w.Make("macos"), true));
            Same(A, "Windows service: offered", "null", BootStart.Unavailable(w.Make("windows"), true) ?? "null");

            w.Commands["sc.exe qc CamWall"] = Tuple.Create(0, ScQcNvr.Replace("CamWallNVR", "CamWall").Replace("2   AUTO_START  (DELAYED)", "3   DEMAND_START"));
            w.Commands["sc.exe qc CamWallNVR"] = Tuple.Create(0, ScQcNvr);
            w.Commands["sc.exe qc CamWallAi"] = Tuple.Create(0, ScQcNvr.Replace("2   AUTO_START  (DELAYED)", "4   DISABLED"));
            var list = BootStart.List(w.Make("windows"));
            Func<BootEntry, string> show = e => e.Kind + ":" + e.Service + ":" + e.State + (e.CanChange ? "" : "(fixed)");
            var shown = new List<string>(); foreach (var e in list) shown.Add(show(e));
            Same(A, "Windows: Manual / delayed auto / Disabled", "camwall:CamWall:off|nvr:CamWallNVR:on|ai:CamWallAi:disabled(fixed)", string.Join("|", shown));
            Same(A, "Windows request", "{id=x, service=CamWall, start=auto}",
                 "{" + string.Join(", ", new List<string>(Pairs(BootStart.WindowsRequest("x", list[0], true)))) + "}");
            w.Commands["sc.exe qc CamWallAi"] = Tuple.Create(1060, "");
            Same(A, "Windows: add-on not installed is left out", "2", BootStart.List(w.Make("windows")).Count.ToString());

            var l = new FakeOs(); l.Files.Add("/usr/bin/systemctl");
            l.Commands["systemctl show camwall.service --property=LoadState,UnitFileState"] = Tuple.Create(0, "LoadState=loaded\nUnitFileState=disabled\n");
            l.Commands["systemctl show camwall-nvr.service --property=LoadState,UnitFileState"] = Tuple.Create(0, "LoadState=loaded\nUnitFileState=enabled\n");
            l.Commands["systemctl show camwall-ai.service --property=LoadState,UnitFileState"] = Tuple.Create(0, "LoadState=masked\nUnitFileState=masked\n");
            shown.Clear(); foreach (var e in BootStart.List(l.Make("linux"))) shown.Add(show(e));
            Same(A, "Linux: disabled / enabled / masked", "camwall:camwall.service:off|nvr:camwall-nvr.service:on|ai:camwall-ai.service:masked(fixed)", string.Join("|", shown));
            l.Commands["systemctl show camwall-ai.service --property=LoadState,UnitFileState"] = Tuple.Create(0, "LoadState=not-found\nUnitFileState=\n");
            Same(A, "Linux: add-on not installed is left out", "2", BootStart.List(l.Make("linux")).Count.ToString());
            var hub = BootStart.Query("camwall", l.Make("linux"));
            l.Commands["sudo -n /usr/bin/systemctl enable camwall.service"] = Tuple.Create(0, "Created symlink");
            Same(A, "Linux: enable through sudo -n (the sudoers command exactly)", "null", BootStart.SetLinux(hub, true, l.Make("linux")) ?? "null");
            Same(A, "Linux: the command run", "sudo -n /usr/bin/systemctl enable camwall.service", l.Ran[l.Ran.Count - 1]);
            Has(A, "Linux: sudo refused explained", "sudo systemctl disable camwall.service", BootStart.SetLinux(hub, false, l.Make("linux")));
            l.Commands["systemctl disable camwall.service"] = Tuple.Create(0, "Removed");
            Same(A, "Linux as root: systemctl itself", "null", BootStart.SetLinux(hub, false, l.Make("linux", true)) ?? "null");
        }

        static IEnumerable<string> Pairs(Dictionary<string, object> d) { foreach (var kv in d) yield return kv.Key + "=" + kv.Value; }

        static void RunStart()
        {
            const string A = "start";
            var w = new FakeOs();
            w.Commands["sc.exe start CamWallNVR"] = Tuple.Create(0, "START_PENDING");
            var svc = Svc(AddonInstallType.WindowsService, "stopped");
            var go = new LaunchDecision(LaunchAction.StartService, "");
            Same(A, "Windows service starts", "null", AddonLaunch.Start(go, svc, w.Make("windows")) ?? "null");
            Same(A, "Windows: sc.exe start used", "sc.exe start CamWallNVR", w.Ran.Count > 0 ? w.Ran[w.Ran.Count - 1] : "");
            w.Commands["sc.exe start CamWallNVR"] = Tuple.Create(1056, "already running");
            Same(A, "Windows: already running is fine", "null", AddonLaunch.Start(go, svc, w.Make("windows")) ?? "null");
            w.Commands["sc.exe start CamWallNVR"] = Tuple.Create(5, "Access is denied.");
            Has(A, "Windows: access denied explained", "access denied", AddonLaunch.Start(go, svc, w.Make("windows")));

            var l = new FakeOs(); l.Files.Add("/bin/systemctl");
            l.Commands["sudo -n /bin/systemctl start camwall-nvr.service"] = Tuple.Create(0, "");
            var unit = Svc(AddonInstallType.Systemd, "stopped");
            Same(A, "Linux: through sudo -n", "null", AddonLaunch.Start(go, unit, l.Make("linux")) ?? "null");
            l.Commands["systemctl start camwall-nvr.service"] = Tuple.Create(0, "");
            AddonLaunch.Start(go, unit, l.Make("linux", true));
            Same(A, "Linux as root: systemctl itself", "systemctl start camwall-nvr.service", l.Ran[l.Ran.Count - 1]);
            l.Commands["sudo -n /bin/systemctl start camwall-nvr.service"] = Tuple.Create(1, "sudo: a password is required");
            Has(A, "Linux: sudo refused explained", "sudo systemctl start camwall-nvr.service", AddonLaunch.Start(go, unit, l.Make("linux")));

            Has(A, "program missing", "program not found", AddonLaunch.Start(new LaunchDecision(LaunchAction.StartProgram, ""), Prog(), new FakeOs().Make("linux")));
            Same(A, "skip starts nothing", "turned off", AddonLaunch.Start(new LaunchDecision(LaunchAction.Skip, "turned off"), Prog(), new FakeOs().Make("linux")));
        }
    }
}
