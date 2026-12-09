// CamWall.Core - starting the add-ons installed on THIS computer when CamWall starts, so one start brings up all
// three (CamWall 2.2). CamWall calls AddonLaunch.Check for "nvr" and "ai" once, a few seconds after it starts.
//
// What counts as installed here (first match wins):
//   1. config.json "addonPrograms": { "nvr": "<program or its folder>" | { "program": ..., "home": ... }, "ai": ... }
//      for copies the rules below can't find (another folder, or a separate --home)
//   2. the add-on's own service, as its installer registers it:
//        Windows   service CamWallNVR / CamWallAi (sc.exe qc / query)
//        Linux     systemd unit camwall-nvr.service / camwall-ai.service (systemctl show)
//        macOS     launchd daemon /Library/LaunchDaemons/org.camwall.nvr.plist / org.camwall.ai.plist
//   3. a copy of the program next to CamWall's own: in CamWall's folder, or in a sibling folder named
//      "CamWall NVR", "CamWallNVR", "camwall-nvr" or "nvr" ("CamWall AI", "CamWallAI", "camwall-ai", "ai"), as when the
//      portable zips are unpacked side by side
//
// Never a second copy: nothing is started while a process with the add-on's program name runs on this computer (a
// container with host networking included), while the add-on answers /api/status on 127.0.0.1 at one of its ports,
// or while its service is running or starting. The add-ons also refuse to run twice on one data folder.
//
// CamWall in a container (/.dockerenv, /run/.containerenv) can't see or start the add-ons on the host: when none is
// found inside the container it says so (or that the add-on already answers on its port), not "not installed".
//
// How it is started:
//   a service      the service is started (sc.exe start / sudo -n systemctl start). Services don't start with the
//                  computer by default, so a Manual (demand) Windows service and a systemd unit that
//                  isn't enabled are started like any other. Only a service turned off on purpose is left alone: a
//                  Windows service set to Disabled, a masked systemd unit. launchd daemons need root, so CamWall only
//                  says how to start one.
//   a program      started detached, as if started by hand: its own folder as the working folder, "--home <dir>"
//                  only when configured. On Windows it gets its own minimized console window (close it to stop the
//                  add-on); on Linux and macOS it runs in its own session (setsid, else nohup), output discarded
//                  (the add-ons keep their own log in data/). Only when CamWall itself runs as a program: a CamWall
//                  service doesn't start programs (they'd run under the service account, without a desktop).
//
// Add-ons on other computers are never started: when CamWall is paired with an add-on of a kind and none of those is
// on this computer, a local copy is left alone too. Starting an add-on doesn't pair it.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace CamWall
{
    public enum AddonInstallType { WindowsService, Systemd, Launchd, Program }

    // An add-on install found on this computer.
    public class AddonInstall
    {
        public string Kind;
        public AddonInstallType Type;
        public string Service;          // service name, systemd unit or launchd label (services only)
        public string Program;          // the program file, when known
        public string Home;             // --home to pass to a program (null: the add-on chooses, as when started by hand)
        public string State = "";       // services: "running", "starting", "stopping", "stopped" or "" (unknown)
        public bool Disabled;           // services: turned off on purpose (Windows start type Disabled, systemd unit masked)
        public string Source = "";      // how it was found ("config.json addonPrograms", "next to CamWall"...)

        public string Describe()
        {
            switch (Type)
            {
                case AddonInstallType.WindowsService: return "Windows service " + Service;
                case AddonInstallType.Systemd: return "systemd unit " + Service;
                case AddonInstallType.Launchd: return "launchd daemon " + Service;
                default: return "program " + Program + (Home != null ? " --home " + Home : "") + (Source.Length > 0 ? " (" + Source + ")" : "");
            }
        }
    }

    // Everything the decision needs, gathered by AddonLaunch.Gather (or set by hand in the self-test).
    public class LaunchFacts
    {
        public string Kind;
        public bool Enabled = true;
        public AddonInstall Install;     // null: not installed on this computer
        public int RunningPid;           // a process with the add-on's program name, else 0
        public int AnswersOnPort;        // it answers /api/status on 127.0.0.1 at this port, else 0
        public bool HubIsService;        // CamWall runs as a Windows service, systemd unit or launchd daemon
        public string PairedElsewhere;   // the host of a paired add-on of this kind on another computer, when none is paired here
        public bool InContainer;         // CamWall runs in a container (Docker, Podman)
    }

    public enum LaunchAction { Skip, StartService, StartProgram }

    public class LaunchDecision
    {
        public LaunchAction Action;
        public string Reason;
        public LaunchDecision(LaunchAction a, string r) { Action = a; Reason = r; }
    }

    // The operating system, as AddonLaunch sees it; the self-test swaps in a fake.
    public class LaunchOs
    {
        public string Platform = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
        public Func<string, bool> FileExists = File.Exists;
        public Func<string, bool> DirExists = Directory.Exists;
        // run a short command: exit code and standard output (-1 and the error when it can't be started)
        public Func<string, string[], Tuple<int, string>> Run = RunCommand;
        // id of a running process with this name (no extension), else 0
        public Func<string, int> RunningPid = FindProcess;
        // body of http://127.0.0.1:<port><path>, or null when nothing answers
        public Func<int, string, string> Probe = Ports.Probe;
        public bool IsRoot = !OperatingSystem.IsWindows() && Environment.UserName == "root";
        public bool InContainer = HostClock.InContainer();

        public bool Windows { get { return Platform == "windows"; } }

        public static Tuple<int, string> RunCommand(string file, string[] args)
        {
            try
            {
                var psi = new ProcessStartInfo { FileName = file, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var a in args) psi.ArgumentList.Add(a);
                using (var p = Process.Start(psi))
                {
                    var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(20000)) { try { p.Kill(true); } catch { } return Tuple.Create(-1, "timed out"); }
                    p.WaitForExit();
                    string text = o.Result;
                    if (p.ExitCode != 0 && text.Trim().Length == 0) text = e.Result;
                    return Tuple.Create(p.ExitCode, text ?? "");
                }
            }
            catch (Exception e) { return Tuple.Create(-1, e.Message); }
        }

        static int FindProcess(string name)
        {
            int me = Environment.ProcessId;
            try
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try { if (p.Id != me) return p.Id; } finally { p.Dispose(); }
                }
            }
            catch { }
            return 0;
        }
    }

    public static class AddonLaunch
    {
        public static readonly string[] Kinds = { "nvr", "ai" };

        public static string Product(string kind) { return kind == "nvr" ? "CamWall NVR" : "CamWall AI"; }
        public static string ProgramBase(string kind) { return kind == "nvr" ? "CamWallNVR" : "CamWallAI"; }
        public static string ProgramFile(string kind, bool windows) { return ProgramBase(kind) + (windows ? ".exe" : ""); }

        // the name each installer registers the add-on's service under
        public static string ServiceName(string kind, string platform)
        {
            if (platform == "windows") return kind == "nvr" ? "CamWallNVR" : "CamWallAi";
            if (platform == "macos") return kind == "nvr" ? "org.camwall.nvr" : "org.camwall.ai";
            return kind == "nvr" ? "camwall-nvr.service" : "camwall-ai.service";
        }

        public static string[] SiblingFolders(string kind)
        {
            return kind == "nvr" ? new[] { "CamWall NVR", "CamWallNVR", "camwall-nvr", "nvr" } : new[] { "CamWall AI", "CamWallAI", "camwall-ai", "ai" };
        }

        // ------------------------------------------------------------ the decision (no side effects)
        public static LaunchDecision Decide(LaunchFacts f)
        {
            string product = Product(f.Kind);
            if (!f.Enabled) return Skip("starting add-ons with CamWall is turned off (Settings > Add-ons)");
            if (f.Install == null)
            {
                if (f.AnswersOnPort > 0) return Skip("already running (it answers on port " + f.AnswersOnPort + ")");
                if (f.InContainer)
                    return Skip("CamWall runs in a container, and add-ons are not started from inside a container; start them on the host (their service or program) or in their own containers");
                return Skip("not installed on this computer");
            }
            if (f.PairedElsewhere != null)
                return Skip("CamWall is paired with the " + product + " at " + f.PairedElsewhere + ", on another computer, so the copy here (" + f.Install.Describe() + ") is left alone");
            if (f.RunningPid > 0) return Skip("already running (process " + f.RunningPid + ")");
            if (f.AnswersOnPort > 0) return Skip("already running (it answers on port " + f.AnswersOnPort + ")");
            var i = f.Install;
            switch (i.Type)
            {
                case AddonInstallType.WindowsService:
                case AddonInstallType.Systemd:
                    if (i.State == "running" || i.State == "starting") return Skip("its " + i.Describe() + " is already " + i.State);
                    if (i.State == "stopping") return Skip("its " + i.Describe() + " is stopping; it is left alone");
                    if (i.Disabled)
                        return Skip(i.Type == AddonInstallType.WindowsService
                            ? "its " + i.Describe() + " is set to Disabled, so it was turned off on purpose; set its startup type to Manual or Automatic (Services, services.msc) to have it start"
                            : "its " + i.Describe() + " is masked, so it was turned off on purpose; run 'sudo systemctl unmask " + i.Service + "' to have it start");
                    return new LaunchDecision(LaunchAction.StartService, "its " + i.Describe() + " is " + (i.State.Length > 0 ? i.State : "not running"));
                case AddonInstallType.Launchd:
                    return Skip("its " + i.Describe() + " is not running, and only root can start it: " + LaunchdHint(i.Service));
                default:
                    if (f.HubIsService)
                        return Skip("CamWall runs as a service, which starts add-on services but not programs (" + i.Describe() + "); start it yourself, or install the add-on as a service");
                    return new LaunchDecision(LaunchAction.StartProgram, "found " + i.Describe());
            }
        }

        static LaunchDecision Skip(string why) { return new LaunchDecision(LaunchAction.Skip, why); }

        public static string LaunchdHint(string label)
        {
            return "sudo launchctl bootstrap system /Library/LaunchDaemons/" + label + ".plist (or, if it is loaded, sudo launchctl kickstart system/" + label + ")";
        }

        // ------------------------------------------------------------ finding the install
        // configured: config.json "addonPrograms" (whole object, may be null). hubAppDir: CamWall's own program folder.
        public static AddonInstall Find(string kind, Dictionary<string, object> configured, string hubAppDir, LaunchOs os)
        {
            var c = Configured(kind, configured, os);
            if (c != null) return c;
            var s = FindService(kind, os);
            if (s != null) return s;
            foreach (var p in ProgramCandidates(kind, hubAppDir, os.Windows))
                if (os.FileExists(p)) return new AddonInstall { Kind = kind, Type = AddonInstallType.Program, Program = p, Source = "next to CamWall" };
            return null;
        }

        // "addonPrograms": { "nvr": "C:\\Apps\\CamWall NVR" } or { "nvr": { "program": "...", "home": "..." } }. A folder
        // means the add-on's program in it. Missing files are reported by Check as "not found".
        public static AddonInstall Configured(string kind, Dictionary<string, object> addonPrograms, LaunchOs os)
        {
            object v;
            if (addonPrograms == null || !addonPrograms.TryGetValue(kind, out v) || v == null) return null;
            string prog = null, home = null;
            var d = v as Dictionary<string, object>;
            if (d != null)
            {
                object x;
                if (d.TryGetValue("program", out x) && x != null) prog = Convert.ToString(x, CultureInfo.InvariantCulture);
                if (d.TryGetValue("home", out x) && x != null) home = Convert.ToString(x, CultureInfo.InvariantCulture);
            }
            else prog = Convert.ToString(v, CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(prog)) return null;
            prog = prog.Trim();
            if (os.DirExists(prog)) prog = Path.Combine(prog, ProgramFile(kind, os.Windows));
            return new AddonInstall { Kind = kind, Type = AddonInstallType.Program, Program = prog, Home = string.IsNullOrWhiteSpace(home) ? null : home.Trim(), Source = "config.json addonPrograms" };
        }

        // Where a copy of the add-on next to CamWall would be, in order.
        public static List<string> ProgramCandidates(string kind, string hubAppDir, bool windows)
        {
            var l = new List<string>();
            if (string.IsNullOrEmpty(hubAppDir)) return l;
            string exe = ProgramFile(kind, windows);
            string dir = hubAppDir.TrimEnd('/', '\\');
            l.Add(Path.Combine(dir, exe));
            string parent = Path.GetDirectoryName(dir);
            if (!string.IsNullOrEmpty(parent))
                foreach (var n in SiblingFolders(kind)) l.Add(Path.Combine(parent, n, exe));
            return l;
        }

        public static AddonInstall FindService(string kind, LaunchOs os)
        {
            string name = ServiceName(kind, os.Platform);
            if (os.Platform == "windows")
            {
                string sc = ScExe();
                var qc = os.Run(sc, new[] { "qc", name });
                if (qc.Item1 != 0) return null;   // 1060: no such service (or sc.exe can't be run)
                var i = new AddonInstall { Kind = kind, Type = AddonInstallType.WindowsService, Service = name, Source = "service" };
                int startType;
                ParseScQc(qc.Item2, out startType, out i.Program);
                i.Disabled = startType == 4;
                var q = os.Run(sc, new[] { "query", name });
                i.State = q.Item1 == 0 ? ScState(q.Item2) : "";
                return i;
            }
            if (os.Platform == "macos")
            {
                string plist = "/Library/LaunchDaemons/" + name + ".plist";
                if (!os.FileExists(plist)) return null;
                return new AddonInstall { Kind = kind, Type = AddonInstallType.Launchd, Service = name, Program = kind == "nvr" ? "/Library/CamWallNVR/CamWallNVR" : "/Library/CamWallAI/CamWallAI", Source = "service" };
            }
            string systemctl = Systemctl(os);
            if (systemctl == null) return null;
            var r = os.Run(systemctl, new[] { "show", name, "--property=LoadState,ActiveState,UnitFileState,ExecStart" });
            if (r.Item1 != 0) return null;
            var props = ParseKeyValues(r.Item2);
            string load = Get(props, "LoadState");
            if (load == "not-found" || load == "") return null;
            var u = new AddonInstall { Kind = kind, Type = AddonInstallType.Systemd, Service = name, Source = "service" };
            u.State = SystemdState(Get(props, "ActiveState"));
            string ufs = Get(props, "UnitFileState");
            // not enabled (doesn't start at boot) is the default and is started; only a masked unit is off on purpose
            u.Disabled = load == "masked" || ufs == "masked" || ufs == "masked-runtime";
            var m = Regex.Match(Get(props, "ExecStart"), @"path=([^ ;]+)");
            if (m.Success) u.Program = m.Groups[1].Value;
            return u;
        }

        static string ScExe() { return Path.Combine(Environment.SystemDirectory ?? @"C:\Windows\System32", "sc.exe"); }

        public static string Systemctl(LaunchOs os)
        {
            foreach (var p in new[] { "/usr/bin/systemctl", "/bin/systemctl" }) if (os.FileExists(p)) return p;
            return null;
        }

        // sc.exe qc: START_TYPE (2 auto, 3 demand, 4 disabled) and the program from BINARY_PATH_NAME.
        public static void ParseScQc(string text, out int startType, out string program)
        {
            startType = -1; program = null;
            foreach (var raw in (text ?? "").Split('\n'))
            {
                string line = raw.Trim();
                int colon = line.IndexOf(':');
                if (colon < 0) continue;
                string key = line.Substring(0, colon).Trim(), val = line.Substring(colon + 1).Trim();
                if (key == "START_TYPE")
                {
                    var m = Regex.Match(val, @"^\d+");
                    if (m.Success) startType = int.Parse(m.Value, CultureInfo.InvariantCulture);
                }
                else if (key == "BINARY_PATH_NAME") program = FirstToken(val);
            }
        }

        // the program in a command line: a quoted first token, else everything up to ".exe", else the first word
        public static string FirstToken(string cmd)
        {
            cmd = (cmd ?? "").Trim();
            if (cmd.StartsWith("\"")) { int e = cmd.IndexOf('"', 1); return e > 0 ? cmd.Substring(1, e - 1) : cmd.Substring(1); }
            int x = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (x > 0) return cmd.Substring(0, x + 4);
            int sp = cmd.IndexOf(' ');
            return sp > 0 ? cmd.Substring(0, sp) : cmd;
        }

        // sc.exe query: "STATE : 4  RUNNING" (1 stopped, 2 start pending, 3 stop pending, 4 running, 5-7 continue/pause)
        public static string ScState(string text)
        {
            var m = Regex.Match(text ?? "", @"STATE\s*:\s*(\d+)");
            if (!m.Success) return "";
            switch (m.Groups[1].Value)
            {
                case "1": return "stopped";
                case "2": return "starting";
                case "3": return "stopping";
                case "4": case "5": case "6": case "7": return "running";
                default: return "";
            }
        }

        public static string SystemdState(string active)
        {
            switch (active ?? "")
            {
                case "active": case "reloading": case "refreshing": return "running";
                case "activating": return "starting";
                case "deactivating": return "stopping";
                case "inactive": case "failed": return "stopped";
                default: return "";
            }
        }

        public static Dictionary<string, string> ParseKeyValues(string text)
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var raw in (text ?? "").Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                int eq = line.IndexOf('=');
                if (eq > 0) d[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
            return d;
        }

        static string Get(Dictionary<string, string> d, string k) { string v; return d.TryGetValue(k, out v) ? v : ""; }

        // ------------------------------------------------------------ is it running?
        // Ports where a running copy may answer: the usual ones with their fallbacks, extra (the ports of paired copies
        // on this computer), and the ports the install itself ran on (its data/ports.json and config.json "port", when
        // readable: a service's data folder usually isn't).
        public static List<int> PortsToProbe(string kind, IEnumerable<int> extra, string home)
        {
            var l = new List<int>();
            Action<int> add = p => { if (p > 0 && p <= 65535 && !l.Contains(p)) l.Add(p); };
            if (extra != null) foreach (var p in extra) add(p);
            if (!string.IsNullOrEmpty(home))
            {
                try { add(Ports.Last(Path.Combine(home, "data"), 0)); } catch { }
                try
                {
                    string f = Path.Combine(home, "config.json");
                    if (File.Exists(f))
                    {
                        var d = new JsonCompat().Deserialize<Dictionary<string, object>>(File.ReadAllText(f));
                        object v; int p;
                        if (d != null && d.TryGetValue("port", out v) && int.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out p)) add(p);
                    }
                }
                catch { }
            }
            foreach (var p in Ports.Usual(kind)) add(p);
            return l;
        }

        // the first port where this add-on answers /api/status on 127.0.0.1, else 0
        public static int AnsweringPort(string kind, IEnumerable<int> ports, LaunchOs os)
        {
            string marker = "\"" + Product(kind) + "\"";
            foreach (var p in ports)
            {
                string st = os.Probe(p, "/api/status");
                if (st != null && st.Contains(marker)) return p;
            }
            return 0;
        }

        // Gather the facts for one kind. extraPorts: ports of paired copies on this computer.
        public static LaunchFacts Gather(string kind, bool enabled, Dictionary<string, object> configured, string hubAppDir, bool hubIsService,
                                         string pairedElsewhere, IEnumerable<int> extraPorts, LaunchOs os)
        {
            var f = new LaunchFacts { Kind = kind, Enabled = enabled, HubIsService = hubIsService, PairedElsewhere = pairedElsewhere, InContainer = os.InContainer };
            if (!enabled) return f;
            f.Install = Find(kind, configured, hubAppDir, os);
            if (f.Install == null)
            {
                // not found here, but it may run anyway (on the host of CamWall's container, or a copy CamWall can't
                // find): the ports of paired copies here and its usual port only (on Windows a port where nothing
                // listens takes the whole probe timeout, so not every fallback)
                if (pairedElsewhere == null)
                {
                    var ports = new List<int>();
                    if (extraPorts != null) ports.AddRange(extraPorts);
                    ports.Add(Ports.Usual(kind)[0]);
                    f.AnswersOnPort = AnsweringPort(kind, ports, os);
                }
                return f;
            }
            f.RunningPid = os.RunningPid(ProgramBase(kind));
            if (f.RunningPid == 0 && pairedElsewhere == null) f.AnswersOnPort = AnsweringPort(kind, PortsToProbe(kind, extraPorts, f.Install.Home), os);
            return f;
        }

        // ------------------------------------------------------------ starting it
        // Returns null when started (or asked to start), else why not.
        public static string Start(LaunchDecision d, AddonInstall i, LaunchOs os)
        {
            if (d.Action == LaunchAction.StartService) return StartService(i, os);
            if (d.Action == LaunchAction.StartProgram) return StartProgram(i, os);
            return d.Reason;
        }

        static string StartService(AddonInstall i, LaunchOs os)
        {
            if (i.Type == AddonInstallType.WindowsService)
            {
                var r = os.Run(ScExe(), new[] { "start", i.Service });
                if (r.Item1 == 0 || r.Item1 == 1056) return null;   // 1056: already running
                if (r.Item1 == 5)
                    return "Windows refused to start the service (access denied): this account may not start it. An administrator can start it in Services (services.msc). The CamWall service may start it once the add-on was installed by version 2.2 or later (install it again to update an older one)";
                return "sc.exe start " + i.Service + " failed (code " + r.Item1 + "): " + Squash(r.Item2);
            }
            if (i.Type == AddonInstallType.Systemd)
            {
                string systemctl = Systemctl(os);
                if (systemctl == null) return "systemctl not found";
                var r = os.IsRoot ? os.Run(systemctl, new[] { "start", i.Service }) : os.Run("sudo", new[] { "-n", systemctl, "start", i.Service });
                if (r.Item1 == 0) return null;
                return "could not start " + i.Service + " (" + Squash(r.Item2) + "). The CamWall package lets its service account start the add-on units (/etc/sudoers.d/camwall); otherwise run: sudo systemctl start " + i.Service;
            }
            return "only root can start " + i.Describe() + ": " + LaunchdHint(i.Service);
        }

        static string StartProgram(AddonInstall i, LaunchOs os)
        {
            if (string.IsNullOrEmpty(i.Program) || !os.FileExists(i.Program)) return "program not found: " + i.Program;
            string dir = Path.GetDirectoryName(i.Program);
            try
            {
                if (os.Windows)
                {
                    // its own console window, minimized: visible in the taskbar, closing it stops the add-on; not tied
                    // to CamWall (not in CamWall's job object), so it keeps running when CamWall stops
                    var psi = new ProcessStartInfo { FileName = i.Program, WorkingDirectory = dir, UseShellExecute = true, WindowStyle = ProcessWindowStyle.Minimized };
                    if (i.Home != null) psi.Arguments = "--home \"" + i.Home.TrimEnd('\\') + "\"";
                    using (Process.Start(psi)) { }
                    return null;
                }
                // its own session, so a Ctrl+C or a closed terminal that ends CamWall leaves it running
                string setsid = os.FileExists("/usr/bin/setsid") ? "/usr/bin/setsid" : os.FileExists("/bin/setsid") ? "/bin/setsid" : null;
                var sh = new ProcessStartInfo { FileName = "/bin/sh", WorkingDirectory = dir, UseShellExecute = false };
                sh.ArgumentList.Add("-c");
                sh.ArgumentList.Add("\"$0\" \"$@\" </dev/null >/dev/null 2>&1 &");
                sh.ArgumentList.Add(setsid ?? "nohup");
                sh.ArgumentList.Add(i.Program);
                if (i.Home != null) { sh.ArgumentList.Add("--home"); sh.ArgumentList.Add(i.Home); }
                using (var p = Process.Start(sh)) { p.WaitForExit(10000); }
                return null;
            }
            catch (Exception e) { return "could not start " + i.Program + ": " + e.Message; }
        }

        static string Squash(string s)
        {
            s = Regex.Replace((s ?? "").Trim(), @"\s+", " ");
            return s.Length > 200 ? s.Substring(0, 200) + "..." : s;
        }
    }
}
