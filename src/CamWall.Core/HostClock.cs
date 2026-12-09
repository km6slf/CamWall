// CamWall.Core - is this computer's clock known good right now? Used by CamWall and the NVR before they set a
// camera's clock automatically (a camera set from a drifting clock is worse than one left alone).
//
// Linux: the kernel's own sync state (adjtimex, read only), which an NTP client (chrony, systemd-timesyncd, ntpd)
// keeps up to date. It works inside containers too, where it shows the host's kernel. Synced means STA_UNSYNC is
// clear and the kernel's maximum error is small; the maximum error grows by 0.5 ms every second without an update,
// so a client that stopped syncing turns "not synced" by itself. A clocksource such as kvm-clock is not a sync.
// Windows: w32tm /query /status: last successful sync recent enough and a small root dispersion.
using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace CamWall
{
    public static class HostClock
    {
        public const long MaxErrorUs = 1500000;   // kernel maximum error that still counts as synced (1.5 s)

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int AdjtimexFn(IntPtr timex);
        static AdjtimexFn adjtimex;
        static bool adjtimexTried;

        // The kernel's sync state, or null when it can't be read (not Linux, not 64-bit, no libc).
        // maxErrorUs / estErrorUs: the kernel's maximum and estimated error in microseconds.
        public static bool? KernelSynced(out long maxErrorUs, out long estErrorUs)
        {
            maxErrorUs = estErrorUs = -1;
            if (!OperatingSystem.IsLinux() || IntPtr.Size != 8) return null;
            lock (typeof(HostClock))
            {
                if (!adjtimexTried)
                {
                    adjtimexTried = true;
                    foreach (var lib in new[] { "libc.so.6", "libc.so", "libc.musl-x86_64.so.1", "libc.musl-aarch64.so.1" })
                    {
                        IntPtr h, f;
                        if (NativeLibrary.TryLoad(lib, out h) && NativeLibrary.TryGetExport(h, "adjtimex", out f)) { adjtimex = Marshal.GetDelegateForFunctionPointer<AdjtimexFn>(f); break; }
                    }
                }
            }
            if (adjtimex == null) return null;
            // struct timex on 64-bit Linux (208 bytes): modes@0 (0 = read only), maxerror@24, esterror@32, status@40
            IntPtr buf = Marshal.AllocHGlobal(512);
            try
            {
                for (int i = 0; i < 512; i += 8) Marshal.WriteInt64(buf, i, 0);
                int state = adjtimex(buf);
                if (state < 0) return null;
                maxErrorUs = Marshal.ReadInt64(buf, 24);
                estErrorUs = Marshal.ReadInt64(buf, 32);
                int status = Marshal.ReadInt32(buf, 40);
                const int STA_UNSYNC = 0x0040;
                return (status & STA_UNSYNC) == 0 && state != 5;   // 5 = TIME_ERROR
            }
            catch { return null; }
            finally { Marshal.FreeHGlobal(buf); }
        }

        // null when the clock is known good now (source: how we know); otherwise the reason, in plain words.
        // maxAgeHours: how old the last sync may be (Windows; on Linux the kernel's error bound covers it).
        public static string Fresh(double maxAgeHours, out string source)
        {
            source = null;
            if (OperatingSystem.IsLinux())
            {
                long maxErr, estErr;
                bool? k = KernelSynced(out maxErr, out estErr);
                if (k == true && maxErr >= 0 && maxErr <= MaxErrorUs)
                {
                    source = "the system clock is synced (kernel: max error " + (maxErr / 1000) + " ms)";
                    return null;
                }
                if (k == true) return "the last time sync is too old (kernel max error " + (maxErr / 1000000.0).ToString("0.#", CultureInfo.InvariantCulture) + " s)";
                if (k == false) return "the system clock isn't synced (no NTP sync reported by the kernel" + (InContainer() ? " of the host" : "") + ")";
                int exit;
                string o = Run("timedatectl", "show -p NTPSynchronized", 10000, out exit);
                if (exit == 0 && o.Contains("NTPSynchronized=yes")) { source = "the system clock is synced (timedatectl)"; return null; }
                return exit == 0 ? "the system clock isn't synced (timedatectl)" : "the system's time sync status can't be read";
            }
            if (OperatingSystem.IsWindows())
            {
                int exit;
                string o = Run("w32tm", "/query /status", 10000, out exit);
                if (exit != 0) return "the Windows Time service (w32time) isn't running";
                string src = (Rx(o, @"(?m)^Source:\s*(.+)$") ?? "").Trim();
                if (src.Length == 0 || src.Contains("Local CMOS") || src.Contains("Free-running")) return "Windows Time isn't synced with a time server";
                if (src.Contains("VM IC Time Synchronization Provider")) return "Windows Time takes its time from the Hyper-V host, which CamWall can't check";
                DateTime t;
                if (!DateTime.TryParse(Rx(o, @"(?m)^Last Successful Sync Time:\s*(.+)$") ?? "", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out t))
                    return "Windows Time hasn't synced yet";
                double h = (DateTime.Now - t).TotalHours;
                if (h > maxAgeHours || h < -1) return "the last time sync was " + Ago(DateTime.Now - t) + " (Windows Time)";
                double disp;
                string ds = Rx(o, @"(?m)^Root Dispersion:\s*([0-9.]+)s");
                if (ds != null && double.TryParse(ds, NumberStyles.Float, CultureInfo.InvariantCulture, out disp) && disp > 2.0)
                    return "Windows Time's error estimate is " + disp.ToString("0.#", CultureInfo.InvariantCulture) + " s (root dispersion)";
                source = "Windows Time synced with " + src.Split(',')[0] + " " + Ago(DateTime.Now - t);
                return null;
            }
            return "this computer's time sync status can't be read on this system";
        }

        public static bool InContainer()
        {
            try { return System.IO.File.Exists("/.dockerenv") || System.IO.File.Exists("/run/.containerenv"); } catch { return false; }
        }

        public static string Ago(TimeSpan t)
        {
            if (t.TotalMinutes < 2) return "just now";
            if (t.TotalHours < 2) return (int)t.TotalMinutes + " minutes ago";
            if (t.TotalDays < 2) return (int)t.TotalHours + " hours ago";
            return (int)t.TotalDays + " days ago";
        }

        static string Rx(string s, string p) { var m = Regex.Match(s ?? "", p); return m.Success ? m.Groups[1].Value : null; }

        static string Run(string exe, string args, int timeoutMs, out int exit)
        {
            exit = -1;
            try
            {
                using (var p = Process.Start(new ProcessStartInfo { FileName = exe, Arguments = args, UseShellExecute = false, CreateNoWindow = true,
                                                                    RedirectStandardOutput = true, RedirectStandardError = true }))
                {
                    var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return ""; }
                    exit = p.ExitCode;
                    return o.Result + e.Result;
                }
            }
            catch { return ""; }
        }
    }
}
