// CamWall AI - GPUs on the Hardware page, in /api/overview (hardware.gpus, hardware.gpu) and /api/svc/health (gpus),
// and the GPU choice for admins (Gpu.cs has the detection and the choice itself).
//
//   GET  /api/gpu                 {ok, setting (in effect), configured (config.json now), env, restartNeeded, choices}
//   POST /api/gpu {gpu}           admins: save "gpu" in config.json (auto | off | PCI location | adapter number | part
//                                 of a name); it applies after a restart. An adapter number is saved as that GPU's
//                                 PCI location ("pci:04:00.0"), since the numbering differs between the service and a
//                                 user's session; the same for numbers in {exclude}.
//   POST /api/gpu {restart:true}  admins: restart now (exit code 3, as the web port panel does: the Windows service
//                                 recovery settings, systemd Restart=always or the run script start it again)
//
// How busy the GPU is: CamWall AI's own model time (milliseconds of runs per second, per model), and where it is cheap
// the whole GPU: Windows' "GPU Engine" performance counters (all programs, and this process alone, per adapter LUID,
// read with PDH when the page asks, at most once a second), nvidia-smi on Linux, amdgpu's gpu_busy_percent.
// The GPU may be shared with a local language model server; these numbers show who is using it.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace CamWall.Ai
{
    public static class GpuStatus
    {
        static readonly JsonCompat Json = new JsonCompat();

        static readonly Dictionary<string, string> PurposeNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            { "detector", "detection" }, { "pose", "pose" }, { "face", "face models" }, { "other", "other models" },
            { "search", "search (SigLIP)" }, { "embeddings", "search (SigLIP)" }, { "reid", "re-identification" } };
        static string PurposeName(string p) { string n; return PurposeNames.TryGetValue(p, out n) ? n : p; }

        // full: the Hardware page; otherwise the short form for /api/svc/health
        public static List<object> Devices(AiServer a, bool full)
        {
            var l = new List<object>();
            var uses = Gpus.Uses;
            var util = full ? Utilisation() : UtilisationCached();
            foreach (var g in Gpus.All)
            {
                var mine = uses.Where(u => u.Gpu == g.Index && u.Provider != "CPU").OrderBy(u => u.Purpose == "detector" ? 0 : u.Purpose == "pose" ? 1 : 2).ToList();
                var load = new List<object>();
                double total = 0;
                foreach (var u in mine)
                {
                    double ms = MsPerSec(a, u.Purpose);
                    total += ms;
                    load.Add(new Dictionary<string, object> { { "purpose", u.Purpose }, { "name", PurposeName(u.Purpose) }, { "provider", u.Provider }, { "msPerSec", Math.Round(ms, 1) } });
                }
                var d = new Dictionary<string, object> {
                    { "index", g.Index }, { "name", g.Name }, { "vendor", g.Vendor }, { "memoryMB", Gpus.Mb(g.Memory) }, { "integrated", g.Integrated },
                    { "driver", g.Driver }, { "chosen", Gpus.Chosen == g }, { "uses", mine.Select(u => (object)u.Purpose).ToList() },
                    { "usedFor", string.Join(", ", mine.Select(u => PurposeName(u.Purpose))) }, { "note", Note(a, g, mine) },
                    { "aiMsPerSec", Math.Round(total, 1) }, { "sharedMB", Gpus.Mb(g.Shared) }, { "excluded", Gpus.IsExcluded(g, Gpus.Exclude) },
                    { "pci", g.PciShort }, { "id", g.Id }, { "virtual", g.Virtual } };
                Dictionary<string, object> u0;
                if (util.TryGetValue(Key(g), out u0)) foreach (var kv in u0) d[kv.Key] = kv.Value;
                object used;
                if (g.Memory > 0 && d.TryGetValue("memoryUsedMB", out used) && used != null) d["memoryFreeMB"] = Math.Max(0, Gpus.Mb(g.Memory) - Convert.ToInt64(used, CultureInfo.InvariantCulture));
                else if (g.Free >= 0) d["memoryFreeMB"] = Gpus.Mb(g.Free);   // measured at start (what the log says) when no newer reading
                if (full)
                {
                    d["vendorId"] = "0x" + g.VendorId.ToString("x4"); d["deviceId"] = "0x" + g.DeviceId.ToString("x4");
                    d["source"] = g.Source; d["load"] = load;
                    if (g.CudaIndex >= 0) d["cudaIndex"] = g.CudaIndex;
                    if (g.KernelDriver != "") d["system"] = g.KernelDriver;
                    if (g.Pci != "") d["pciFull"] = g.Pci;
                    if (g.Luid != "") d["luid"] = g.Luid;
                    if (g.Node != "") d["node"] = g.Node;
                }
                l.Add(d);
            }
            return l;
        }

        // the choice, the runtime and its providers (Hardware page)
        public static Dictionary<string, object> Summary()
        {
            return new Dictionary<string, object> {
                { "setting", Gpus.Setting }, { "from", Gpus.SettingFrom }, { "chosen", Gpus.Chosen == null ? -1 : Gpus.Chosen.Index },
                { "chosenName", Gpus.Chosen == null ? "" : Gpus.Chosen.Name }, { "chosenPci", Gpus.Chosen == null ? "" : Gpus.Chosen.PciShort }, { "note", Gpus.ChoiceNote }, { "detectNote", Gpus.DetectNote },
                { "exclude", Gpus.Exclude.Cast<object>().ToList() }, { "excludeFrom", Gpus.ExcludeFrom },
                { "onnxRuntime", RuntimeBuild() }, { "providers", Gpus.Providers.Select(p => (object)(p == "DmlExecutionProvider" ? "DirectML" : p.Replace("ExecutionProvider", ""))).ToList() },
                { "cpuUses", Gpus.Uses.Where(u => u.Provider == "CPU").Select(u => (object)new Dictionary<string, object> { { "purpose", u.Purpose }, { "name", PurposeName(u.Purpose) }, { "error", u.Error ?? "" } }).ToList() } };
        }

        // which ONNX Runtime package this build carries (CamWall.Ai.csproj: AssemblyMetadata "OnnxRuntime")
        public static string RuntimeBuild()
        {
            foreach (var o in typeof(GpuStatus).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false))
            {
                var m = (System.Reflection.AssemblyMetadataAttribute)o;
                if (m.Key == "OnnxRuntime") return m.Value;
            }
            return "";
        }

        // Work per model on whatever device it runs (GPU or CPU): milliseconds of runs per second, and this process's
        // share of the computer's CPU since the last call (at most every 2 s), so an admin can see what a CPU-only
        // computer spends its time on.
        static long cpuLastTicks, cpuLastMs; static double cpuPct;
        public static Dictionary<string, object> Load(AiServer a)
        {
            var d = new Dictionary<string, object>();
            foreach (var p in new[] { "detector", "pose", "face", "search", "reid" }) d[p] = Math.Round(MsPerSec(a, p), 1);
            try
            {
                long now = Environment.TickCount64, used = (long)System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime.TotalMilliseconds;
                lock (typeof(GpuStatus))
                {
                    if (cpuLastMs > 0 && now - cpuLastMs >= 2000) cpuPct = (used - cpuLastTicks) * 100.0 / ((now - cpuLastMs) * Environment.ProcessorCount);
                    if (cpuLastMs == 0 || now - cpuLastMs >= 2000) { cpuLastTicks = used; cpuLastMs = now; }
                    d["processCpuPercent"] = Math.Round(cpuPct, 1);
                }
            }
            catch { }
            d["cpuThreads"] = Environment.ProcessorCount;
            return d;
        }

        static double MsPerSec(AiServer a, string purpose)
        {
            if (purpose == "detector")
                return a.Queue != null && a.Backend is OnnxBackend ? a.Queue.InferMs * a.Queue.Fps : 0;
            if (purpose == "pose" && a.Poses != null)
            {
                var h = a.Poses.Health();
                return Convert.ToDouble(h["msPerPerson"], CultureInfo.InvariantCulture) * Convert.ToDouble(h["peoplePerSec"], CultureInfo.InvariantCulture);
            }
            return Gpus.BusyMsPerSec(purpose);
        }

        // In plain words: what the GPU does for CamWall AI, or why it does nothing.
        static string Note(AiServer a, GpuInfo g, List<Gpus.Use> mine)
        {
            var mx = a.Backend as MemryXBackend;
            bool poseOnMx = a.Poses != null && a.Poses.Available && Convert.ToString(a.Poses.Health()["backend"]) == "MemryX MX3";
            string mxText = mx == null ? "" : "the MemryX MX3 runs detection" + (poseOnMx ? " and pose" : "");
            if (g.Virtual) return "not usable: the virtual machine's display adapter (no compute); never chosen automatically";
            if (mine.Count > 0)
            {
                string s = "runs " + string.Join(" and ", mine.Select(u => PurposeName(u.Purpose))) + " (" + mine[0].Provider + ")";
                return mx != null ? mxText + "; this GPU " + s : s;
            }
            var failed = Gpus.Uses.Where(u => u.Provider == "CPU" && !string.IsNullOrEmpty(u.Error)).ToList();
            if (Gpus.Off) return "not used: GPU use is off (\"gpu\": \"off\"" + (Gpus.SettingFrom == "CAMWALL_AI_GPU" ? " from CAMWALL_AI_GPU" : "") + "), so the models run on the CPU";
            if (Gpus.Chosen != null && Gpus.Chosen != g)
                return "not used: CamWall AI uses " + Gpus.Chosen.Label + (Gpus.Setting == "auto" ? " (automatic: the discrete GPU with the most free memory" + (Gpus.IsExcluded(g, Gpus.Exclude) ? "; this one is excluded" : "") + ")" : " (setting \"" + Gpus.Setting + "\")");
            var prov = Gpus.Providers;
            bool canUse = prov.Contains("DmlExecutionProvider") && OperatingSystem.IsWindows() || prov.Contains("CUDAExecutionProvider") && g.VendorId == Gpus.Nvidia || prov.Contains("MIGraphXExecutionProvider") && g.VendorId == Gpus.Amd ||
                          prov.Contains("OpenVINOExecutionProvider") || prov.Contains("CoreMLExecutionProvider");
            if (!canUse)
            {
                if (g.VendorId == Gpus.Nvidia) return g.Name + " found; this build has no CUDA runtime (ONNX Runtime " + (RuntimeBuild() == "" ? "CPU" : RuntimeBuild()) + "), so the models run on the CPU";
                return g.Name + " found; this build's ONNX Runtime (" + (RuntimeBuild() == "" ? "CPU" : RuntimeBuild()) + ") has no execution provider for it, so the models run on the CPU";
            }
            if (failed.Count > 0) return "not used: " + string.Join("; ", failed.Select(u => PurposeName(u.Purpose) + " failed on it (" + u.Error + ")"));
            // usable, chosen, but nothing on it: say where each model is
            var parts = new List<string>();
            if (mx != null) parts.Add(mxText);
            else if (a.Backend == null) parts.Add("there is no detector model");
            else if (a.Backend is OnnxBackend) parts.Add("detection is set to the CPU (\"backend\": \"onnx-cpu\")");
            if (a.Poses != null && !poseOnMx)
            {
                var ph = a.Poses.Health();
                string setting = Convert.ToString(ph["setting"]);
                if (setting == "off") parts.Add("pose is off");
                else if (!a.Poses.Available) parts.Add("pose is not available");
                else if (setting == "onnx-cpu") parts.Add("pose is set to the CPU");
            }
            if (a.Watch != null && a.Watch.Models == null) parts.Add("the face models are not loaded");
            return "not used: " + (parts.Count > 0 ? string.Join("; ", parts) : "no model has asked for it yet");
        }

        // ---------------------------------------------------------------- the choice (admins)
        public static void Route(AiServer a, WebContext ctx, Session s, bool post)
        {
            var S = a.S;
            if (post)
            {
                if (!s.Admin) { S.WriteJson(ctx, 403, AddonServer.Err("Only an admin chooses the GPU.")); return; }
                var b = S.Parse(S.ReadBody(ctx));
                if (b.ContainsKey("restart"))
                {
                    a.Log("restarting at " + s.User + "'s request (GPU choice)");
                    new Thread(() => { Thread.Sleep(1500); Environment.Exit(3); }) { IsBackground = true }.Start();
                    S.Json200(ctx, AddonServer.Ok()); return;
                }
                bool hasGpu = b.ContainsKey("gpu"), hasEx = b.ContainsKey("exclude");
                string v = StableId(Gpus.Normalise(AddonServer.Str(b, "gpu")));
                string why;
                if (hasGpu && v != "auto" && v != "off") { Gpus.Choose(Gpus.All, v, out why); if (why != "") { S.WriteJson(ctx, 400, AddonServer.Err("No GPU matches \"" + v + "\".")); return; } }
                var ex = hasEx ? Gpus.ParseExclude(b["exclude"]).Select(StableId).ToList() : null;
                string f = Path.Combine(S.Home, "config.json");
                Dictionary<string, object> cfg = null;
                try { if (File.Exists(f)) cfg = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(f)); } catch (Exception e) { S.WriteJson(ctx, 500, AddonServer.Err("config.json can't be read: " + e.Message)); return; }
                if (cfg == null) cfg = new Dictionary<string, object>();
                if (hasGpu || !hasEx) cfg["gpu"] = v;
                if (hasEx) { if (ex.Count > 0) cfg["gpuExclude"] = ex.Cast<object>().ToList(); else cfg.Remove("gpuExclude"); }
                try { File.WriteAllText(f, Json.Serialize(cfg)); } catch (Exception e) { S.WriteJson(ctx, 500, AddonServer.Err("config.json can't be written: " + e.Message)); return; }
                if (hasGpu || !hasEx) a.Log("GPU set to \"" + v + "\" by " + s.User + " (applies after a restart)");
                if (hasEx) a.Log("GPUs excluded from the automatic choice set to [" + string.Join(", ", ex) + "] by " + s.User + " (applies after a restart)");
            }
            string configured = Configured(S.Home);
            var configuredEx = ConfiguredExclude(S.Home);
            string env = Environment.GetEnvironmentVariable("CAMWALL_AI_GPU");
            string envEx = Environment.GetEnvironmentVariable("CAMWALL_AI_GPU_EXCLUDE");
            var choices = new List<object> { new Dictionary<string, object> { { "value", "auto" }, { "label", "Automatic (the discrete GPU with the most free memory)" } } };
            foreach (var g in Gpus.All)
                choices.Add(new Dictionary<string, object> { { "value", g.Id }, { "label", g.Label + (g.Memory >= 1024L * 1024 * 1024 ? " (" + Math.Round(Gpus.Mb(g.Memory) / 1024.0, 1).ToString(CultureInfo.InvariantCulture) + " GB)" : g.Integrated ? " (integrated)" : "") } });
            choices.Add(new Dictionary<string, object> { { "value", "off" }, { "label", "Off (CPU only)" } });
            string ignored;
            bool exChanged = string.IsNullOrEmpty(envEx) && string.Join(",", configuredEx) != string.Join(",", Gpus.Exclude);
            var wouldBe = Gpus.Choose(Gpus.All, configured, out ignored, string.IsNullOrEmpty(envEx) ? configuredEx : Gpus.Exclude);
            bool restart = string.IsNullOrEmpty(env) && (configured != Gpus.Setting || exChanged) && (wouldBe != Gpus.Chosen || (configured == "off") != Gpus.Off);
            S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "setting", Gpus.Setting }, { "from", Gpus.SettingFrom }, { "configured", configured },
                { "env", env ?? "" }, { "restartNeeded", restart }, { "canEdit", s.Admin }, { "choices", choices },
                { "exclude", configuredEx.Cast<object>().ToList() }, { "excludeEnv", envEx ?? "" } });
        }

        // an adapter number as this process numbers them -> that GPU's PCI location (lasting); anything else unchanged
        static string StableId(string v)
        {
            int n;
            if (!int.TryParse((v ?? "").Trim().TrimStart('#'), NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) return v;
            var g = Gpus.All.FirstOrDefault(x => x.Index == n);
            return g != null && g.Pci != "" ? g.Id : v;
        }

        static List<string> ConfiguredExclude(string home)
        {
            try
            {
                string f = Path.Combine(home, "config.json");
                if (File.Exists(f))
                {
                    var cfg = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(f));
                    object v; if (cfg != null && cfg.TryGetValue("gpuExclude", out v)) return Gpus.ParseExclude(v);
                }
            }
            catch { }
            return new List<string>();
        }

        static string Configured(string home)
        {
            try
            {
                string f = Path.Combine(home, "config.json");
                if (File.Exists(f)) return Gpus.Normalise(AddonServer.Str(Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(f)), "gpu"));
            }
            catch { }
            return "auto";
        }

        // ---------------------------------------------------------------- utilisation
        static string Key(GpuInfo g) { return g.Luid != "" ? g.Luid : "#" + g.Index; }
        static readonly object utilGate = new object();
        static Dictionary<string, Dictionary<string, object>> lastUtil = new Dictionary<string, Dictionary<string, object>>();
        static long lastUtilTicks;

        static Dictionary<string, Dictionary<string, object>> UtilisationCached() { lock (utilGate) return lastUtil; }

        // at most once a second (the pages ask every 2 s)
        static Dictionary<string, Dictionary<string, object>> Utilisation()
        {
            lock (utilGate)
            {
                long now = Stopwatch.GetTimestamp();
                if ((now - lastUtilTicks) * 1.0 / Stopwatch.Frequency < 1) return lastUtil;
                lastUtilTicks = now;
                try
                {
                    if (OperatingSystem.IsWindows()) lastUtil = Pdh.Sample();
                    else if (OperatingSystem.IsLinux()) lastUtil = LinuxSample();
                }
                catch { }
                return lastUtil;
            }
        }

        // nvidia-smi (NVIDIA: utilisation and memory in use, at most every 5 s) and amdgpu's gpu_busy_percent
        static long lastSmiTicks;
        static Dictionary<string, Dictionary<string, object>> lastSmi = new Dictionary<string, Dictionary<string, object>>();
        static Dictionary<string, Dictionary<string, object>> LinuxSample()
        {
            var r = new Dictionary<string, Dictionary<string, object>>();
            var all = Gpus.All;
            if (all.Any(g => g.VendorId == Gpus.Nvidia))
            {
                long now = Stopwatch.GetTimestamp();
                if ((now - lastSmiTicks) * 1.0 / Stopwatch.Frequency >= 5)
                {
                    lastSmiTicks = now;
                    var m = new Dictionary<string, Dictionary<string, object>>();
                    string o = Gpus.Run("nvidia-smi", "--query-gpu=index,utilization.gpu,memory.used --format=csv,noheader,nounits", 3000);
                    if (o != null)
                        foreach (var line in o.Split('\n'))
                        {
                            var p = line.Split(',').Select(x => x.Trim()).ToArray();
                            int ci; double u, mem;
                            if (p.Length < 3 || !int.TryParse(p[0], out ci)) continue;
                            var g = all.FirstOrDefault(x => x.VendorId == Gpus.Nvidia && x.CudaIndex == ci);
                            if (g == null) continue;
                            var d = new Dictionary<string, object>();
                            if (double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out u)) d["busyPct"] = u;
                            if (double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out mem)) d["memoryUsedMB"] = (long)mem;
                            m[Key(g)] = d;
                        }
                    lastSmi = m;
                }
                foreach (var kv in lastSmi) r[kv.Key] = kv.Value;
            }
            foreach (var g in all.Where(x => x.VendorId == Gpus.Amd && x.Pci != ""))
                r[Key(g)] = AmdSample(Path.Combine("/sys/bus/pci/devices", g.Pci), Key(g), Environment.TickCount64);
            // Intel xe: VRAM in use from the render node's memory-region query, as at start (FillUsed); 0 means unknown
            foreach (var g in all.Where(x => x.KernelDriver == "xe" && x.Node != "" && x.Memory > 0))
            {
                long used;
                if (XeQuery.Vram(g.Node, out used) > 0 && used > 0) { g.Used = used; r[Key(g)] = new Dictionary<string, object> { { "memoryUsedMB", Gpus.Mb(used) } }; }
            }
            return r;
        }

        // amdgpu: gpu_busy_percent, and the memory in use (VRAM, and GTT: system memory mapped for the GPU).
        // busyPct is left out (busyNote says why) when the file can't be read, holds something that isn't 0..100, or
        // has said exactly 100 for over a minute: on some APUs and passed-through GPUs it sticks at 100 while idle.
        internal class BusyTrack { public double Last = -1; public long Since; }
        static readonly Dictionary<string, BusyTrack> amdBusy = new Dictionary<string, BusyTrack>();
        internal const long StuckMs = 60000;

        internal static Dictionary<string, object> AmdSample(string dir, string key, long nowMs)
        {
            var d = new Dictionary<string, object>();
            BusyTrack t;
            lock (amdBusy) { if (!amdBusy.TryGetValue(key, out t)) amdBusy[key] = t = new BusyTrack(); }
            string note;
            double? u = AmdBusy(ReadSys(Path.Combine(dir, "gpu_busy_percent")), t, nowMs, out note);
            if (u != null) d["busyPct"] = u.Value; else d["busyNote"] = note;
            long v;
            if (long.TryParse(ReadSys(Path.Combine(dir, "mem_info_vram_used")), out v)) d["memoryUsedMB"] = Gpus.Mb(v);
            if (long.TryParse(ReadSys(Path.Combine(dir, "mem_info_gtt_used")), out v)) d["sharedUsedMB"] = Gpus.Mb(v);
            return d;
        }

        internal static double? AmdBusy(string text, BusyTrack t, long nowMs, out string note)
        {
            note = "";
            double u;
            if (text == null) { note = "gpu_busy_percent can't be read"; return null; }
            if (!double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out u) || u < 0 || u > 100 || double.IsNaN(u))
            { note = "gpu_busy_percent reads \"" + text.Trim() + "\""; t.Last = -1; return null; }
            if (u != t.Last) { t.Last = u; t.Since = nowMs; }
            if (u >= 100 && nowMs - t.Since >= StuckMs) { note = "gpu_busy_percent has said 100% for " + ((nowMs - t.Since) / 1000) + " s; it looks stuck"; return null; }
            return u;
        }

        static string ReadSys(string f) { try { return File.Exists(f) ? File.ReadAllText(f).Trim() : null; } catch { return null; } }

        // Gpus.UsageProbe: dedicated memory in use now by every program (Windows performance counters; amdgpu)
        public static void FillUsed(List<GpuInfo> all)
        {
            if (OperatingSystem.IsWindows())
            {
                foreach (var kv in Pdh.AdapterMemory()) { var g = all.FirstOrDefault(x => x.Luid == kv.Key); if (g != null) g.Used = kv.Value; }
            }
            else if (OperatingSystem.IsLinux())
            {
                foreach (var g in all.Where(x => x.VendorId == Gpus.Amd && x.Pci != ""))
                {
                    long v; if (long.TryParse(ReadSys(Path.Combine("/sys/bus/pci/devices", g.Pci, "mem_info_vram_used")), out v)) g.Used = v;
                }
                // xe reports the VRAM in use only to privileged programs (root, CAP_PERFMON); 0 means unknown
                foreach (var g in all.Where(x => x.KernelDriver == "xe" && x.Node != "" && x.Memory > 0))
                {
                    long used; if (XeQuery.Vram(g.Node, out used) > 0 && used > 0) g.Used = used;
                }
            }
        }

        // Windows performance counters through PDH: GPU Engine utilisation (every program, and this process), and the
        // dedicated memory in use (the adapter, and this process). Keyed by the adapter LUID ("luid_0x..._0x...").
        static class Pdh
        {
            [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhOpenQueryW(string source, IntPtr user, out IntPtr query);
            [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
            [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(IntPtr query);
            [DllImport("pdh.dll")] static extern uint PdhCloseQuery(IntPtr query);
            [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr buffer);

            const uint FmtDouble = 0x00000200, FmtNoCap100 = 0x00008000, MoreData = 0x800007D2;
            static IntPtr query, engine, adapterMem, processMem;
            static bool failed;
            static readonly string pidTag = "pid_" + Environment.ProcessId + "_";

            public static Dictionary<string, Dictionary<string, object>> Sample()
            {
                var r = new Dictionary<string, Dictionary<string, object>>();
                if (failed) return r;
                if (query == IntPtr.Zero)
                {
                    if (PdhOpenQueryW(null, IntPtr.Zero, out query) != 0) { failed = true; return r; }
                    if (PdhAddEnglishCounterW(query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out engine) != 0) { failed = true; return r; }
                    PdhAddEnglishCounterW(query, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out adapterMem);
                    PdhAddEnglishCounterW(query, @"\GPU Process Memory(*)\Dedicated Usage", IntPtr.Zero, out processMem);
                    PdhCollectQueryData(query);   // rates need two samples: the next request has them
                    return r;
                }
                if (PdhCollectQueryData(query) != 0) return r;
                // engines: per adapter and engine type, the sum over processes; the adapter's busy = the busiest engine type
                var all = new Dictionary<string, Dictionary<string, double>>();
                var mine = new Dictionary<string, Dictionary<string, double>>();
                foreach (var kv in Read(engine))
                {
                    string luid = Luid(kv.Key);
                    int et = kv.Key.IndexOf("engtype_", StringComparison.Ordinal);
                    if (luid == null || et < 0) continue;
                    string type = kv.Key.Substring(et + 8);
                    Add(all, luid, type, kv.Value);
                    if (kv.Key.StartsWith(pidTag, StringComparison.Ordinal)) Add(mine, luid, type, kv.Value);
                }
                foreach (var kv in all)
                {
                    var d = Entry(r, kv.Key);
                    d["busyPct"] = Math.Round(Math.Min(100, kv.Value.Values.Max()), 1);
                    Dictionary<string, double> m;
                    d["aiBusyPct"] = Math.Round(mine.TryGetValue(kv.Key, out m) ? Math.Min(100, m.Values.Max()) : 0, 1);
                }
                if (adapterMem != IntPtr.Zero)
                    foreach (var kv in Read(adapterMem)) { string luid = Luid(kv.Key); if (luid != null) Entry(r, luid)["memoryUsedMB"] = (long)(kv.Value / (1024 * 1024)); }
                if (processMem != IntPtr.Zero)
                    foreach (var kv in Read(processMem))
                    {
                        string luid = Luid(kv.Key);
                        if (luid == null || !kv.Key.StartsWith(pidTag, StringComparison.Ordinal)) continue;
                        var d = Entry(r, luid);
                        object have; d.TryGetValue("aiMemoryMB", out have);
                        d["aiMemoryMB"] = (have == null ? 0 : (long)have) + (long)(kv.Value / (1024 * 1024));
                    }
                return r;
            }

            // a single reading of each adapter's dedicated memory in use (bytes), keyed by LUID
            public static Dictionary<string, long> AdapterMemory()
            {
                var r = new Dictionary<string, long>();
                IntPtr q, c;
                try
                {
                    if (PdhOpenQueryW(null, IntPtr.Zero, out q) != 0) return r;
                    try
                    {
                        if (PdhAddEnglishCounterW(q, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out c) != 0 || PdhCollectQueryData(q) != 0) return r;
                        foreach (var kv in Read(c)) { string luid = Luid(kv.Key); if (luid != null) r[luid] = (long)kv.Value; }
                    }
                    finally { PdhCloseQuery(q); }
                }
                catch { }
                return r;
            }

            static Dictionary<string, object> Entry(Dictionary<string, Dictionary<string, object>> r, string k)
            {
                Dictionary<string, object> d;
                if (!r.TryGetValue(k, out d)) r[k] = d = new Dictionary<string, object>();
                return d;
            }

            static void Add(Dictionary<string, Dictionary<string, double>> m, string luid, string type, double v)
            {
                Dictionary<string, double> t;
                if (!m.TryGetValue(luid, out t)) m[luid] = t = new Dictionary<string, double>();
                double have; t.TryGetValue(type, out have);
                t[type] = have + v;
            }

            // "pid_123_luid_0x00000000_0x0000D1B4_phys_0_eng_3_engtype_Compute" -> "luid_0x00000000_0x0000D1B4"
            static string Luid(string inst)
            {
                int i = inst.IndexOf("luid_0x", StringComparison.OrdinalIgnoreCase);
                if (i < 0 || inst.Length < i + 28) return null;
                return "luid_0x" + inst.Substring(i + 7, 8).ToUpperInvariant() + "_0x" + inst.Substring(i + 18, 8).ToUpperInvariant();
            }

            // PDH_FMT_COUNTERVALUE_ITEM_W: {szName pointer, {CStatus uint, (pad), double}}
            static List<KeyValuePair<string, double>> Read(IntPtr counter)
            {
                var l = new List<KeyValuePair<string, double>>();
                uint size = 0, count;
                uint st = PdhGetFormattedCounterArrayW(counter, FmtDouble | FmtNoCap100, ref size, out count, IntPtr.Zero);
                if (st != MoreData || size == 0) return l;
                IntPtr buf = Marshal.AllocHGlobal((int)size);
                try
                {
                    if (PdhGetFormattedCounterArrayW(counter, FmtDouble | FmtNoCap100, ref size, out count, buf) != 0) return l;
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr p = buf + i * 24;   // the value union is 8-byte aligned: name at 0, status at 8, value at 16
                        string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(p));
                        uint cs = (uint)Marshal.ReadInt32(p + 8);
                        if (cs != 0 && cs != 1) continue;   // PDH_CSTATUS_VALID_DATA / NEW_DATA
                        double v = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(p + 16));
                        if (name != null) l.Add(new KeyValuePair<string, double>(name, v));
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
                return l;
            }
        }
    }
}
