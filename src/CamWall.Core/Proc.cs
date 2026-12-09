// CamWall.Core - finding ffmpeg, and making sure the ffmpeg processes CamWall, CamWall NVR and CamWall AI start
// never outlive them.
//
// Child processes:
//   Windows        every child goes into one job object with "kill on job close": when the program exits for any
//                  reason (crash and Task Manager included) Windows ends the children.
//   Linux, macOS   .NET can't set a process group or PR_SET_PDEATHSIG for a child (it forks from whichever thread
//                  calls Process.Start, and PDEATHSIG fires when that THREAD ends, which would kill long-lived shared
//                  encoders started from a short request thread). Instead children are tracked: they are killed on a
//                  normal exit (SIGTERM, Ctrl+C, service stop), and their ids go to data/children.pids so that the next
//                  start ends any left behind by a crash or SIGKILL. Under systemd, KillMode=control-group in the
//                  units does the same at service stop.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace CamWall
{
    public static class FfmpegLocator
    {
        // Where the Windows installers put a copy of ffmpeg that every service account can run (Install-Ffmpeg.ps1).
        public static string SharedDir
        {
            get { return OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CamWall ffmpeg") : null; }
        }

        static readonly HashSet<string> logged = new HashSet<string>();

        public static string Find(string appDir, string configured) { return Find(appDir, configured, null); }

        // config "ffmpeg" > next to the program (installers may bundle it) > the installers' shared copy > PATH >
        // winget package folders (a service doesn't see the user's PATH) > common install folders. Links (winget's
        // Links folder holds symbolic links) are followed to the real file. A candidate counts only when this account
        // can open and start it ("ffmpeg -version"); one that starts but fails is kept as a last resort, so the caller
        // can report why. log gets each unusable candidate once (a configured one always says why). Null: none.
        public static string Find(string appDir, string configured, Action<string> log)
        {
            bool win = OperatingSystem.IsWindows();
            string exe = win ? "ffmpeg.exe" : "ffmpeg";
            var cands = new List<string>();
            if (!string.IsNullOrEmpty(appDir))
                cands.AddRange(new[] { Path.Combine(appDir, exe), Path.Combine(appDir, "ffmpeg", exe), Path.Combine(appDir, "ffmpeg", "bin", exe) });
            if (win) cands.Add(Path.Combine(SharedDir, exe));
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                try { string d = dir.Trim().Trim('"'); if (d.Length > 0) cands.Add(Path.Combine(d, exe)); } catch { }
            }
            if (win)
            {
                foreach (var pk in new[] {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"WinGet\Packages"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WinGet\Packages") })
                {
                    try
                    {
                        if (Directory.Exists(pk))
                            foreach (var d in Directory.GetDirectories(pk, "*FFmpeg*"))
                                cands.AddRange(Directory.GetFiles(d, "ffmpeg.exe", SearchOption.AllDirectories));
                    }
                    catch { }
                }
                cands.AddRange(new[] { @"C:\ffmpeg\bin\ffmpeg.exe", @"C:\Program Files\ffmpeg\bin\ffmpeg.exe" });
            }
            else cands.AddRange(new[] { "/usr/bin/ffmpeg", "/usr/local/bin/ffmpeg", "/opt/homebrew/bin/ffmpeg", "/opt/local/bin/ffmpeg", "/snap/bin/ffmpeg" });

            string fallback = null;
            if (!string.IsNullOrEmpty(configured))
            {
                string real, problem;
                int r = Check(configured, out real, out problem);
                if (r == 2) return real;
                if (r == 1) fallback = real;
                Note(log, "config.json \"ffmpeg\": " + configured + ": " + problem + "; looking for another ffmpeg", true);
            }
            var seen = new HashSet<string>(win ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var c in cands)
            {
                if (!seen.Add(c) || !Exists(c)) continue;
                string real, problem;
                int r = Check(c, out real, out problem);
                if (r == 2) return real;
                if (r == 1 && fallback == null) fallback = real;
                Note(log, "ffmpeg at " + c + (real != c ? " (" + real + ")" : "") + " can't be used: " + problem, false);
            }
            return fallback;
        }

        static bool Exists(string f)
        {
            try { return File.Exists(f) || new FileInfo(f).LinkTarget != null; } catch { return false; }
        }

        static void Note(Action<string> log, string msg, bool always)
        {
            if (log == null) return;
            lock (logged) { if (!logged.Add(msg) && !always) return; }
            log(msg);
        }

        // 2: usable (real: the file itself, links followed); 1: starts but "ffmpeg -version" fails (a missing library,
        // say); 0: missing, can't be read or can't be started (problem says why).
        public static int Check(string path, out string real, out string problem)
        {
            real = path; problem = null;
            try
            {
                var fi = new FileInfo(path);
                if (fi.LinkTarget != null)
                {
                    var t = fi.ResolveLinkTarget(true);
                    if (t == null || !t.Exists) { problem = "it is a link to " + (fi.LinkTarget ?? "?") + ", which doesn't exist"; return 0; }
                    real = t.FullName;
                }
                else if (!fi.Exists) { problem = "not found"; return 0; }
                using (new FileStream(real, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { }
            }
            catch (UnauthorizedAccessException) { problem = "access denied (this account, " + Environment.UserName + ", may not read it)"; return 0; }
            catch (Exception e) { problem = e.Message; return 0; }
            try
            {
                using (var p = ChildProcesses.Start(new ProcessStartInfo { FileName = real, Arguments = "-hide_banner -version", UseShellExecute = false, CreateNoWindow = true,
                                                                           RedirectStandardOutput = true, RedirectStandardError = true }))
                {
                    var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(15000)) { try { p.Kill(true); } catch { } problem = "\"ffmpeg -version\" didn't finish in 15 s"; return 1; }
                    if (p.ExitCode == 0 && o.Result.Contains("ffmpeg version")) return 2;
                    problem = "\"ffmpeg -version\" failed (exit code " + p.ExitCode + ")";
                    return 1;
                }
            }
            catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 5 || e.NativeErrorCode == 13)
            {
                problem = "access denied when starting it (this account, " + Environment.UserName + ", may not run it)"; return 0;
            }
            catch (Exception e) { problem = "can't be started: " + e.Message; return 0; }
        }

        // ffprobe next to ffmpeg, or null.
        public static string ProbeNextTo(string ffmpeg)
        {
            if (string.IsNullOrEmpty(ffmpeg)) return null;
            string p = Path.Combine(Path.GetDirectoryName(ffmpeg) ?? "", OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
            return File.Exists(p) ? p : null;
        }
    }

    public static class ChildProcesses
    {
        static readonly object gate = new object();
        static IntPtr job = IntPtr.Zero;
        static readonly Dictionary<int, Process> live = new Dictionary<int, Process>();
        static string pidFile;
        static bool hooked;
        public static Action<string> Log = delegate { };

        // Call once at startup with the data folder. On Linux and macOS this ends ffmpeg processes a crashed earlier
        // run left behind.
        public static void Init(string dataDir, Action<string> log)
        {
            if (log != null) Log = log;
            lock (gate)
            {
                if (!hooked) { AppDomain.CurrentDomain.ProcessExit += delegate { KillAll(); }; hooked = true; }
                if (OperatingSystem.IsWindows() || string.IsNullOrEmpty(dataDir)) return;
                pidFile = Path.Combine(dataDir, "children.pids");
            }
            SweepLeftovers();
        }

        // Start a process and tie its life to this one.
        public static Process Start(ProcessStartInfo psi)
        {
            var p = Process.Start(psi);
            Track(p);
            return p;
        }

        public static void Track(Process p)
        {
            if (p == null) return;
            if (OperatingSystem.IsWindows()) { AddToJob(p); return; }
            lock (gate)
            {
                live[p.Id] = p;
                SavePids();
            }
        }

        // Kill every tracked child (and its children). Safe to call more than once.
        public static void KillAll()
        {
            List<Process> all;
            lock (gate) { all = new List<Process>(live.Values); live.Clear(); }
            foreach (var p in all) { try { if (!p.HasExited) p.Kill(true); } catch { } }
            lock (gate) SavePids();
        }

        static void SavePids()
        {
            if (pidFile == null) return;
            var dead = new List<int>();
            var lines = new List<string>();
            foreach (var kv in live)
            {
                try { if (kv.Value.HasExited) { dead.Add(kv.Key); continue; } lines.Add(kv.Key + " " + kv.Value.ProcessName); }
                catch { dead.Add(kv.Key); }
            }
            foreach (var id in dead) live.Remove(id);
            try { File.WriteAllLines(pidFile, lines); } catch { }
        }

        static void SweepLeftovers()
        {
            string f;
            lock (gate) f = pidFile;
            if (f == null || !File.Exists(f)) return;
            DateTime me;
            try { me = Process.GetCurrentProcess().StartTime; } catch { me = DateTime.Now; }
            int n = 0;
            try
            {
                foreach (var line in File.ReadAllLines(f))
                {
                    var parts = line.Split(new[] { ' ' }, 2);
                    int pid;
                    if (parts.Length < 2 || !int.TryParse(parts[0], out pid)) continue;
                    try
                    {
                        var p = Process.GetProcessById(pid);
                        // only the same program name, started before this run (a reused id belongs to someone else)
                        if (p.ProcessName == parts[1] && p.StartTime < me) { p.Kill(true); n++; }
                    }
                    catch { }
                }
                File.WriteAllText(f, "");
            }
            catch { }
            if (n > 0) Log("ended " + n + " leftover child process(es) from an earlier run");
        }

        // ---- Windows job object
        static void AddToJob(Process p)
        {
            try
            {
                lock (gate)
                {
                    if (job == IntPtr.Zero)
                    {
                        job = CreateJobObject(IntPtr.Zero, null);
                        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                        info.BasicLimitInformation.LimitFlags = 0x2000;   // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                        int len = Marshal.SizeOf(info);
                        IntPtr ptr = Marshal.AllocHGlobal(len);
                        try
                        {
                            Marshal.StructureToPtr(info, ptr, false);
                            SetInformationJobObject(job, 9, ptr, (uint)len);   // JobObjectExtendedLimitInformation
                        }
                        finally { Marshal.FreeHGlobal(ptr); }
                    }
                    AssignProcessToJobObject(job, p.Handle);
                }
            }
            catch { }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct JOBOBJECT_BASIC_LIMIT_INFORMATION { public long PerProcessUserTimeLimit, PerJobUserTimeLimit; public uint LimitFlags; public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize; public uint ActiveProcessLimit; public UIntPtr Affinity; public uint PriorityClass, SchedulingClass; }
        [StructLayout(LayoutKind.Sequential)]
        struct IO_COUNTERS { public ulong a, b, c, d, e, f; }
        [StructLayout(LayoutKind.Sequential)]
        struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION { public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation; public IO_COUNTERS IoInfo; public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed; }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr a, string name);
        [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int cls, IntPtr info, uint len);
        [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr proc);
    }
}
