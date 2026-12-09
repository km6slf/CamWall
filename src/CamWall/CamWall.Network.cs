// CamWall - network access options.
//  * Who may connect (this computer only / other devices; any address / chosen networks): enforced by CamWall on
//    every request, no administrator rights needed, same on every OS.
//  * Port and the operating system's firewall: need administrator rights, so a small helper installed at setup does it:
//      Windows: scheduled task "CamWall Network Helper" (runs as SYSTEM; CamWall's account may only start it)
//      Linux:   /usr/lib/camwall/network-helper via one sudoers rule (ufw or firewalld, whichever is active)
//      macOS:   the application firewall is per app: setup allows CamWall once; nothing to change later.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;

namespace CamWall
{
    public static partial class Server
    {
        // persisted in settings.json "network"
        static string NetAccess = "network";             // "local" (this computer only) or "network"
        static int NetPort = 8088;
        static List<string> NetAllowed = new List<string>();   // CIDR ranges allowed to connect; empty = any
        // Windows network types the firewall rule covers: private and domain networks, as the add-ons' installers use
        static List<string> NetProfiles = new List<string> { "Private", "Domain" };
        static readonly string[] DefaultProfiles = { "Private", "Domain" };
        static bool NetConfigured;
        static string NetApplied = "";                   // NetSignature() last confirmed applied by the helper
        const string HelperTask = "CamWall Network Helper";
        const string LinuxHelper = "/usr/lib/camwall/network-helper";
        static readonly Dictionary<string, DateTime> DeniedLogged = new Dictionary<string, DateTime>();

        static readonly string[] PrivateRanges = { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "100.64.0.0/10", "fc00::/7", "fe80::/10" };

        // At startup: if the helper is installed and the firewall doesn't match the saved options yet, apply them
        // (new installs, or settings changed while CamWall was stopped). No prompt is involved. What was applied is
        // saved (with the default options too, as "networkApplied"), so this happens once, not at every start.
        static void AutoApplyNetwork()
        {
            if (NetApplied == NetSignature() || OperatingSystem.IsMacOS()) return;
            bool helper = OperatingSystem.IsLinux() ? File.Exists(LinuxHelper) : HelperTaskExists();
            if (!helper) return;
            StartThread(delegate
            {
                Thread.Sleep(5000);
                var j = NewJob("network");
                Log("network: the firewall doesn't have the " + (NetConfigured ? "saved" : "default") + " access settings yet; asking the network helper to apply them");
                RunNetworkApply(j, "helper");
            }, "network-autoapply");
        }

        static bool HelperTaskExists() { int exit; RunQuiet("schtasks", "/query /tn \"" + HelperTask + "\"", 10000, out exit); return exit == 0; }

        public static string PlatformName { get { return OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux"; } }

        static string NetSignature()
        {
            var a = new List<string>(NetAllowed); a.Sort(StringComparer.Ordinal);
            var p = new List<string>(NetProfiles); p.Sort(StringComparer.Ordinal);
            return NetAccess == "local" ? "local" : NetAccess + "|" + NetPort + "|" + string.Join(",", a) + (OperatingSystem.IsWindows() ? "|" + string.Join(",", p) : "") +
                   (TimeServerOn ? "|ntp" : "");
        }

        // Called from LoadSettings: defaults from config.json ("port", or a 1.x "listen" list), then settings.json "network".
        static void LoadNetwork(Dictionary<string, object> d)
        {
            foreach (var p in ListenPrefixes)
            {
                var m = Regex.Match(p, @":(\d+)/");
                if (m.Success) { NetPort = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture); break; }
            }
            NetAccess = ListenPrefixes.Exists(p => p.Contains("//+") || p.Contains("//*") || p.Contains("0.0.0.0")) ? "network" : "local";
            object nv;
            var n = d != null && d.TryGetValue("network", out nv) ? nv as Dictionary<string, object> : null;
            // New installs: private addresses only (LAN, AREDN mesh 10.x, VPN/CGNAT, IPv6 local), not the whole internet.
            if (n == null) { NetAllowed = new List<string>(PrivateRanges); NetApplied = d != null ? S(d, "networkApplied", "") : ""; return; }
            NetConfigured = true;
            NetAccess = S(n, "access", NetAccess) == "local" ? "local" : "network";
            NetPort = Clamp(I(n, "port", NetPort), 1, 65535);
            NetAllowed = L(n, "allowed", new string[0]);
            NetProfiles = L(n, "profiles", DefaultProfiles);
            NetApplied = S(n, "applied", "");
        }

        static Dictionary<string, object> NetworkDict()
        {
            int runningPort = Port;   // what the web server is bound to now (settings may differ until restart)
            bool runningAll = ListenUrl.Contains("+");
            return new Dictionary<string, object> {
                { "access", NetAccess }, { "port", NetPort }, { "allowed", NetAllowed }, { "profiles", NetProfiles },
                { "applied", NetApplied }, { "inSync", NetApplied == NetSignature() }, { "platform", PlatformName }, { "timeServer", TimeServerOn },
                { "listenMatches", ListenUrl.Contains(":" + NetPort + "/") && runningAll == (NetAccess == "network") } };
        }

        // ------------------------------------------------------------ who may connect (checked on every request)
        static bool ClientAllowed(IPAddress ip) { return AllowedBy(ip, NetAccess, NetAllowed); }

        static bool AllowedBy(IPAddress ip, string access, List<string> allowed)
        {
            if (ip == null) return false;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip)) return true;           // this computer can always reach Settings
            if (access == "local") return false;
            if (allowed.Count == 0) return true;
            foreach (var cidr in allowed) if (InCidr(ip, cidr)) return true;
            return false;
        }

        static bool ParseCidr(string cidr, out IPAddress net, out int prefix)
        {
            net = null; prefix = -1;
            var parts = (cidr ?? "").Trim().Split('/');
            if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out net)) return false;
            int max = net.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
            if (parts.Length == 1) { prefix = max; return true; }
            return int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out prefix) && prefix >= 0 && prefix <= max;
        }

        static bool InCidr(IPAddress ip, string cidr)
        {
            IPAddress net; int prefix;
            if (!ParseCidr(cidr, out net, out prefix) || net.AddressFamily != ip.AddressFamily) return false;
            byte[] a = ip.GetAddressBytes(), b = net.GetAddressBytes();
            for (int i = 0; i < a.Length && prefix > 0; i++, prefix -= 8)
            {
                int bits = Math.Min(8, prefix), mask = (0xFF << (8 - bits)) & 0xFF;
                if ((a[i] & mask) != (b[i] & mask)) return false;
            }
            return true;
        }

        static void Denied(WebContext ctx, IPAddress ip)
        {
            string k = ip.ToString();
            bool log;
            lock (DeniedLogged)
            {
                DateTime t;
                log = !DeniedLogged.TryGetValue(k, out t) || (DateTime.UtcNow - t).TotalMinutes > 10;
                if (log) DeniedLogged[k] = DateTime.UtcNow;
            }
            if (log) Log("refused a connection from " + k + " (not in the allowed networks)");
            Send(ctx, 403, "text/plain; charset=utf-8", System.Text.Encoding.UTF8.GetBytes("CamWall isn't available from your network. Ask its administrator to allow it in Settings > Network."));
        }

        // ------------------------------------------------------------ suggestions for the Settings page
        static List<object> NetworkSuggestions()
        {
            var l = new List<object>();
            var seen = new HashSet<string>();
            bool mesh = MeshEnabled, tailscale = false;
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                        string a = ua.Address.ToString();
                        if (a.StartsWith("169.254.")) continue;
                        if (a.StartsWith("10.")) { mesh = true; continue; }                       // covered by the mesh range
                        if (InCidr(ua.Address, "100.64.0.0/10")) { tailscale = true; continue; }  // covered by the Tailscale range
                        int prefix = 0;
                        foreach (var b in ua.IPv4Mask.GetAddressBytes()) for (int i = 7; i >= 0; i--) if ((b >> i & 1) == 1) prefix++;
                        if (prefix == 0) prefix = 24;
                        uint mask = ~((1u << (32 - prefix)) - 1);
                        string cidr = FromUint(ToUint(ua.Address) & mask) + "/" + prefix;
                        string desc = (ni.Description ?? "") + " " + ni.Name;
                        bool virt = Regex.IsMatch(desc, @"(?i)virtualbox|vmware|hyper-v|virtual|docker|vEthernet|br-|veth|loopback") || a.StartsWith("192.168.137.") || a.StartsWith("172.17.");
                        if (seen.Add(cidr))
                            l.Add(new Dictionary<string, object> { { "cidr", cidr }, { "label", ni.Name + " (this computer: " + a + ")" },
                                                                   { "note", virt ? "virtual adapter, container or hotspot; usually not needed" : "" } });
                    }
                }
            }
            catch { }
            if (mesh) l.Insert(0, new Dictionary<string, object> { { "cidr", "10.0.0.0/8" }, { "label", "AREDN mesh (all 10.x addresses)" }, { "note", "" } });
            if (tailscale) l.Add(new Dictionary<string, object> { { "cidr", "100.64.0.0/10" }, { "label", "Tailscale / CGNAT VPN (100.64.x - 100.127.x)" }, { "note", "" } });
            return l;
        }

        static string RunQuiet(string exe, string args, int timeoutMs, out int exit)
        {
            exit = -1;
            try
            {
                var p = Process.Start(new ProcessStartInfo { FileName = exe, Arguments = args, UseShellExecute = false, CreateNoWindow = true,
                                                             RedirectStandardOutput = true, RedirectStandardError = true });
                var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return ""; }
                exit = p.ExitCode;
                return o.Result + e.Result;
            }
            catch { return ""; }
        }

        // ------------------------------------------------------------ what the OS currently has (no admin rights needed)
        static Dictionary<string, object> NetworkStatus()
        {
            var st = new Dictionary<string, object> { { "platform", PlatformName }, { "listening", ListenUrl }, { "runPort", RunPort }, { "portNote", PortNote } };
            int exit;
            if (OperatingSystem.IsWindows())
            {
                string fw = RunQuiet("netsh", "advfirewall firewall show rule name=CamWall verbose", 10000, out exit);
                bool rule = exit == 0 && fw.Contains("CamWall");
                Func<string, string> field = delegate(string name) { var m = Regex.Match(fw, "(?m)^" + name + @":\s*(.+)$"); return m.Success ? m.Groups[1].Value.Trim() : null; };
                RunQuiet("schtasks", "/query /tn \"" + HelperTask + "\"", 10000, out exit);
                st["helper"] = exit == 0;
                st["firewall"] = rule ? "rule 'CamWall': port " + field("LocalPort") + ", " + field("Profiles") + " networks, from " + field("RemoteIP") : "no CamWall rule";
                st["firewallOk"] = rule;
                st["canPrompt"] = Environment.UserInteractive;   // a service can't show an admin prompt
            }
            else if (OperatingSystem.IsLinux())
            {
                bool helper = File.Exists(LinuxHelper);
                st["helper"] = helper;
                st["canPrompt"] = false;
                if (helper)
                {
                    string o = RunQuiet("sudo", "-n " + LinuxHelper + " status", 15000, out exit);
                    st["firewall"] = exit == 0 ? o.Trim() : "helper not permitted (sudoers rule missing?): " + o.Trim();
                    st["firewallOk"] = exit == 0 && !o.Contains("missing");
                }
                else { st["firewall"] = "unknown (network helper not installed)"; st["firewallOk"] = false; }
            }
            else
            {
                string g = RunQuiet("/usr/libexec/ApplicationFirewall/socketfilterfw", "--getglobalstate", 10000, out exit);
                bool on = g.Contains("enabled") && !g.Contains("disabled");
                string exe = Environment.ProcessPath ?? "";
                string blocked = on ? RunQuiet("/usr/libexec/ApplicationFirewall/socketfilterfw", "--getappblocked \"" + exe + "\"", 10000, out exit) : "";
                st["helper"] = false;
                st["canPrompt"] = false;
                st["firewall"] = !on ? "macOS firewall is off (all apps can accept connections)" :
                                 blocked.Contains("permitted") ? "macOS firewall is on; CamWall is allowed" : "macOS firewall is on; CamWall may be blocked: " + blocked.Trim();
                st["firewallOk"] = !on || blocked.Contains("permitted");
            }
            return st;
        }

        // ------------------------------------------------------------ Settings actions
        static string AdminNetwork(Dictionary<string, object> b, IPAddress requester, out object data)
        {
            data = null;
            string access = S(b, "access", NetAccess);
            if (access != "local" && access != "network") return "Unknown access choice.";
            int port = I(b, "port", NetPort);
            if (port < 1 || port > 65535) return "Port must be between 1 and 65535.";
            if (port != RunPort && !Ports.Free(port)) return "Port " + port + " is already in use by another program on this computer.";
            var allowed = new List<string>();
            foreach (var c in L(b, "allowed", NetAllowed.ToArray()))
            {
                string t = c.Trim();
                if (t.Length == 0) continue;
                IPAddress ip; int prefix;
                if (!ParseCidr(t, out ip, out prefix)) return "'" + c + "' isn't an address or range like 192.168.1.0/24.";
                if (!allowed.Contains(t)) allowed.Add(t);
            }
            if (allowed.Count > 32) return "Up to 32 address ranges.";
            var profiles = new List<string>();
            foreach (var p in L(b, "profiles", NetProfiles.ToArray()))
                if ((p == "Private" || p == "Domain" || p == "Public") && !profiles.Contains(p)) profiles.Add(p);
            if (OperatingSystem.IsWindows() && access == "network" && profiles.Count == 0) return "Choose at least one network type.";
            if (!AllowedBy(requester, access, allowed) && !B(b, "lockMeOut", false))
                return "This would lock out your own connection (from " + requester + "). Include your network, or make this change on the CamWall computer.";
            bool restart = access != NetAccess || port != RunPort;
            NetAccess = access; NetPort = port; NetAllowed = allowed; NetProfiles = profiles.Count > 0 ? profiles : new List<string>(DefaultProfiles); NetConfigured = true;
            SaveSettings();
            Log("network options saved: " + (access == "local" ? "this computer only" : "port " + port + ", allowed " +
                (allowed.Count == 0 ? "any address" : string.Join(", ", allowed)) + (OperatingSystem.IsWindows() ? ", " + string.Join("+", NetProfiles) + " networks" : "")));
            data = new Dictionary<string, object> { { "restart", restart }, { "status", NetworkStatus() } };
            return null;
        }

        static string StartNetworkApply(Dictionary<string, object> b, out object data)
        {
            data = null;
            string method = S(b, "method", "helper");
            var j = NewJob("network");
            StartThread(delegate { RunNetworkApply(j, method); }, "network-apply");
            data = new Dictionary<string, object> { { "job", j.Id } };
            return null;
        }

        static void RunNetworkApply(Job j, string method)
        {
            try
            {
                string request = Path.Combine(DataDir, "network-request.json");
                var req = NetworkDict();
                req["id"] = j.Id;
                WriteAtomic(request, Json.Serialize(req));
                bool ok;
                if (OperatingSystem.IsLinux())
                {
                    // The Linux helper is a root shell script: give it one simple key=value line per setting to validate.
                    string plain = Path.Combine(DataDir, "network-request.txt");
                    WriteAtomic(plain, "access=" + NetAccess + "\nport=" + NetPort + "\nallowed=" + string.Join(" ", NetAllowed) +
                                       "\nntp=" + (TimeServerOn ? "1" : "0") + "\n");
                    ok = ApplyLinux(j, plain);
                }
                else if (OperatingSystem.IsWindows()) ok = ApplyWindows(j, request, method);
                else { j.Log("macOS: the firewall works per app; CamWall was allowed at install. Who may connect is enforced by CamWall itself."); ok = true; }
                if (ok) { NetApplied = NetSignature(); SaveSettings(); }
            }
            catch (Exception e) { j.Error = e.Message; }
            finally
            {
                j.Result = new Dictionary<string, object> { { "status", NetworkStatus() } };
                j.Done = true;
                Log("network apply (" + method + "): " + (j.Error ?? "done"));
            }
        }

        // Linux: the helper reads the request, validates it, changes ufw/firewalld and prints what it did.
        static bool ApplyLinux(Job j, string request)
        {
            if (!File.Exists(LinuxHelper)) { j.Error = "The network helper isn't installed (" + LinuxHelper + "). Install CamWall from the .deb package or run packaging/linux/install.sh."; return false; }
            j.Log("Asking the network helper to update the firewall...");
            int exit;
            string o = RunQuiet("sudo", "-n " + LinuxHelper + " apply \"" + request + "\"", 60000, out exit);
            foreach (var line in o.Split('\n')) if (line.Trim().Length > 0) j.Log(line.Trim());
            if (exit != 0) { j.Error = exit == 1 && o.Contains("password") ? "sudo refused: the sudoers rule for CamWall's network helper is missing." : "The helper couldn't apply the settings."; return false; }
            return true;
        }

        // Windows: the helper task (no prompt), or - only when CamWall runs on the desktop, not as a service - an admin prompt.
        static bool ApplyWindows(Job j, string request, string method)
        {
            string resultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CamWall", "helper");
            string result = Path.Combine(resultDir, "network-result.json");
            DateTime started = DateTime.UtcNow;
            if (method == "prompt")
            {
                if (!Environment.UserInteractive) { j.Error = "CamWall runs as a service, which can't show an admin prompt. Install the network helper (run the CamWall installer again)."; return false; }
                j.Log("Asking for administrator approval on this computer's screen...");
                string script = Path.Combine(AppDir, "tools", "windows", "Enable-NetworkAccess.ps1");
                var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -File \"" + script + "\" -ApplyRequest \"" + request +
                                                                 "\" -Program \"" + Environment.ProcessPath + "\"") {
                    UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
                Process p;
                try { p = Process.Start(psi); }
                catch { j.Error = "Administrator approval was declined (or nobody was at the CamWall computer to approve it)."; return false; }
                if (!p.WaitForExit(180000)) { j.Error = "Timed out waiting for approval."; return false; }
            }
            else
            {
                int exit;
                j.Log("Asking the CamWall Network Helper to apply the settings...");
                RunQuiet("schtasks", "/run /tn \"" + HelperTask + "\"", 15000, out exit);
                if (exit != 0) { j.Error = "The CamWall Network Helper isn't installed. Run the CamWall installer, or use \"Ask for approval on this computer\"."; return false; }
            }
            for (int i = 0; i < 60; i++)
            {
                try
                {
                    if (File.Exists(result) && File.GetLastWriteTimeUtc(result) >= started.AddSeconds(-1))
                    {
                        var r = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(result));
                        if (S(r, "id", "") == j.Id)
                        {
                            foreach (var line in L(r, "log", new string[0])) j.Log(line);
                            if (B(r, "ok", false)) return true;
                            j.Error = S(r, "error", "The helper couldn't apply the settings.");
                            return false;
                        }
                    }
                }
                catch { }
                Thread.Sleep(500);
            }
            j.Error = "No answer from the helper within 30 seconds.";
            return false;
        }

        // Restart so the web server binds the new port / addresses. Exit code 3 = "restart me": the Windows service
        // recovery settings, systemd (Restart=always), launchd (KeepAlive) or the portable run script start CamWall again.
        static string AdminRestart()
        {
            Log("restarting at an admin's request (network settings)");
            StartThread(delegate { Thread.Sleep(1500); Stop(); Environment.Exit(3); }, "restart");
            return null;
        }
    }
}
