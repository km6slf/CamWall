// CamWall AI - the GPUs on this computer, which one the ONNX models use, and what they use it for.
//
// Detection does not depend on ONNX Runtime, so the Hardware page can say why a GPU is unused:
//   Windows: DXGI adapter enumeration (name, vendor, dedicated memory, LUID; the index is DirectML's device_id, since
//            ONNX Runtime's DirectML provider opens adapter <device_id> of IDXGIFactory::EnumAdapters1 too), the driver
//            version from the adapter (else the display class in the registry, the same data WMI's
//            Win32_VideoController shows). Software adapters (Microsoft Basic Render Driver) are skipped.
//   Linux:   /sys/bus/pci/devices (display controllers: vendor, device, kernel driver), lspci for names when present,
//            /dev/dri render nodes, /proc/driver/nvidia and nvidia-smi (name, memory, driver, CUDA device order),
//            amdgpu's mem_info_vram_total and mem_info_gtt_total (an APU's VRAM is only its carve-out; the GTT is the
//            system memory it shares), Intel xe's VRAM from its memory-region query on the render node (XeQuery: xe has
//            no VRAM size in sysfs), integrated GPUs by device id and memory (LinuxIntegrated).
// "auto" prefers a discrete GPU with the most free memory (Used: GpuStatus.FillUsed, nvidia-smi); "gpuExclude" keeps
// GPUs out of it.
//   macOS:   system_profiler SPDisplaysDataType.
//
// The choice (config.json "gpu", or CAMWALL_AI_GPU): "auto" (default: the discrete GPU with the most memory), a PCI
// location ("pci:04:00.0", what the Hardware page saves), an adapter number, part of a name ("nvidia", "arc"), or
// "off" (ONNX models on the CPU). Adapter numbers follow DXGI's order, which differs between a service and a user's
// session (and LUIDs change at every boot), so the PCI location is the GPU's lasting identity.
// The MemryX MX3 still comes first for detection (Backends.Create); the GPU takes the ONNX models.
// Every ONNX session that wants a GPU goes through OnnxBackend.TryGpu -> Gpus.Append, which appends the chosen device's
// execution provider (DirectML device_id, CUDA device id) and records what the session is for. Code that times its own
// runs may call Gpus.AddBusy(purpose, ms) so the Hardware page shows how busy CamWall AI keeps the GPU.
// New ONNX sessions (Embeddings.cs, ReId.cs, ...) reach the chosen GPU by calling
//   string provider = OnnxBackend.TryGpu(so, null, log, "search");   // or "reid"; null for the CPU
// before new InferenceSession(path, so), and keep one Run at a time per session when provider == "DirectML".
// Status, the web API and GPU utilisation counters are in GpuStatus.cs. This file uses only the BCL and ONNX Runtime
// (tools/mxbench compiles it too).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;

namespace CamWall.Ai
{
    public class GpuInfo
    {
        public int Index;              // Windows: DXGI adapter index (DirectML device_id); elsewhere the position in the list
        public int CudaIndex = -1;     // NVIDIA: CUDA device id (nvidia-smi order)
        public string Name = "", Vendor = "", Driver = "", Source = "", Pci = "", Luid = "", Node = "", KernelDriver = "";
        public int VendorId, DeviceId;
        public long Memory, Shared;    // bytes: dedicated video memory, shared system memory (0: unknown)
        public long Used = -1;         // bytes of dedicated memory in use by every program when last measured (-1: unknown)
        public bool Integrated;
        public bool Virtual;           // a virtual machine's display adapter (QEMU/bochs VGA, virtio-gpu, ...): never used

        // dedicated memory free when last measured, or -1
        public long Free { get { return Memory > 0 && Used >= 0 ? Math.Max(0, Memory - Used) : -1; } }

        // "04:00.0" (bus:device.function), or "" when unknown
        public string PciShort { get { return Pci == "" ? "" : Gpus.ShortPci(Pci); } }

        // what the Hardware page saves: the PCI location when known, else the adapter number
        public string Id { get { return Pci != "" ? "pci:" + PciShort : Index.ToString(CultureInfo.InvariantCulture); } }

        // "#1 NVIDIA GeForce RTX 5060 Ti (PCI 04:00.0)"
        public string Label { get { return "#" + Index + " " + Name + (Pci != "" ? " (PCI " + PciShort + ")" : ""); } }
    }

    public static class Gpus
    {
        public class Use { public string Purpose, Provider, Error; public int Gpu = -1; public long Utc; }

        static readonly object gate = new object();
        static List<GpuInfo> list;
        static string detectNote = "";
        static readonly Dictionary<string, Use> uses = new Dictionary<string, Use>(StringComparer.OrdinalIgnoreCase);
        static List<string> providers;

        public static string Setting = "auto";        // in effect since start: auto | off | <number> | <name part>
        public static string SettingFrom = "default"; // default | config.json | CAMWALL_AI_GPU
        public static GpuInfo Chosen;                 // null: none (off, none found, or no match)
        public static string ChoiceNote = "";
        public static List<string> Exclude = new List<string>();   // config.json "gpuExclude" / CAMWALL_AI_GPU_EXCLUDE: kept out of "auto"
        public static string ExcludeFrom = "default";
        // fills GpuInfo.Used where the program can measure it (GpuStatus.cs: Windows performance counters, amdgpu);
        // nvidia-smi fills the rest for NVIDIA GPUs
        public static Action<List<GpuInfo>> UsageProbe;
        public static bool Off { get { return Setting == "off"; } }

        public const int Nvidia = 0x10DE, Amd = 0x1002, Intel = 0x8086, Microsoft = 0x1414, Apple = 0x106B;

        public static string VendorName(int id)
        {
            switch (id)
            {
                case Nvidia: return "NVIDIA";
                case Amd: case 0x1022: return "AMD";
                case Intel: return "Intel";
                case Microsoft: return "Microsoft";
                case Apple: return "Apple";
                case 0x5143: return "Qualcomm";
                case 0x13B5: return "Arm";
                default: return id == 0 ? "" : "0x" + id.ToString("x4");
            }
        }

        // ---- the list (detected once; the hardware doesn't change while CamWall AI runs)
        public static List<GpuInfo> All
        {
            get
            {
                lock (gate)
                {
                    if (list == null)
                    {
                        var l = new List<GpuInfo>();
                        try
                        {
                            if (OperatingSystem.IsWindows()) l = DetectWindows();
                            else if (OperatingSystem.IsMacOS()) l = DetectMac();
                            else if (OperatingSystem.IsLinux()) l = DetectLinux();
                        }
                        catch (Exception e) { detectNote = "GPU detection failed: " + e.Message; }
                        foreach (var g in l) Classify(g, false);
                        list = l;
                    }
                    return list;
                }
            }
        }
        public static string DetectNote { get { lock (gate) return detectNote; } }

        // ONNX Runtime's execution providers in this build (cached)
        public static List<string> Providers
        {
            get
            {
                lock (gate)
                {
                    if (providers == null)
                        try { providers = OrtEnv.Instance().GetAvailableProviders().ToList(); } catch { providers = new List<string>(); }
                    return providers;
                }
            }
        }

        // ---- the choice
        public static void Configure(string configValue, Action<string> log, List<string> exclude = null)
        {
            string env = Environment.GetEnvironmentVariable("CAMWALL_AI_GPU");
            string v = !string.IsNullOrWhiteSpace(env) ? env : configValue;
            SettingFrom = !string.IsNullOrWhiteSpace(env) ? "CAMWALL_AI_GPU" : !string.IsNullOrWhiteSpace(configValue) ? "config.json" : "default";
            Setting = Normalise(v);
            string envEx = Environment.GetEnvironmentVariable("CAMWALL_AI_GPU_EXCLUDE");
            if (!string.IsNullOrWhiteSpace(envEx)) { Exclude = ParseExclude(envEx); ExcludeFrom = "CAMWALL_AI_GPU_EXCLUDE"; }
            else { Exclude = exclude ?? new List<string>(); ExcludeFrom = Exclude.Count > 0 ? "config.json" : "default"; }
            // CUDA numbers devices fastest first unless told otherwise; nvidia-smi (and so CudaIndex) uses PCI bus order.
            // ONNX Runtime's CUDA provider and ffmpeg (it inherits this) then agree on which card is which.
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CUDA_DEVICE_ORDER"))) Environment.SetEnvironmentVariable("CUDA_DEVICE_ORDER", "PCI_BUS_ID");
            var all = All;
            MeasureUsage(all);
            string why;
            Chosen = Choose(all, Setting, out why, Exclude);
            ChoiceNote = why;
            if (log == null) return;
            if (all.Count == 0) log("gpu: none found" + (DetectNote != "" ? " (" + DetectNote + ")" : ""));
            foreach (var g in all)
                log("gpu: " + g.Label + " (" + g.Vendor + (g.Memory > 0 ? ", " + Mb(g.Memory) + " MB" : "") + (g.Free >= 0 ? ", " + Mb(g.Free) + " MB free" : "") +
                    (g.Shared > 0 && g.Integrated ? ", " + Mb(g.Shared) + " MB shared" : "") + (g.Integrated ? ", integrated" : "") +
                    (g.Driver != "" ? ", driver " + g.Driver : "") + (g.CudaIndex >= 0 ? ", CUDA " + g.CudaIndex : "") + (g.Luid != "" ? ", " + g.Luid : "") +
                    (g.Virtual ? ", virtual display (not usable)" : "") + (IsExcluded(g, Exclude) ? ", excluded from auto" : "") + ", " + g.Source + ")");
            string mp = Chosen == null ? null : ModelProvider(Chosen, Providers);
            string models = Chosen == null ? "" : Providers.Count == 0 ? " for video decoding (ONNX Runtime didn't load, so no models run)" :
                mp == null ? " for video decoding; the models run on the CPU in this build" :
                mp == "OpenVINO" && Chosen.VendorId != Intel ? " for video decoding; the models use OpenVINO's AUTO device (an Intel GPU or NPU when there is one, else the CPU)" :
                " for the models (" + mp + ") and video decoding";
            // Seen through /sys, but its /dev/dri node isn't here (a container started without /dev/dri): no GPU decoding
            if (Chosen != null && Chosen.VendorId != Nvidia && !string.IsNullOrEmpty(Chosen.Node) && !File.Exists(Chosen.Node))
                models = mp != null && mp != "OpenVINO" ? " for the models (" + mp + ")" : "";
            if (Chosen != null && Chosen.VendorId != Nvidia && !string.IsNullOrEmpty(Chosen.Node) && !File.Exists(Chosen.Node))
                models += "; but " + Chosen.Node + " isn't available here (a container started without /dev/dri?), so video is decoded in software";
            log("gpu: setting \"" + Setting + "\" (" + SettingFrom + "): " + (Chosen == null ? "no GPU" : "using " + Chosen.Label + models) + (why != "" ? " - " + why : "") +
                "; ONNX Runtime providers: " + string.Join(", ", Providers));
        }

        // The execution provider the models would use on GPU g with these providers (as Append picks it), or null: CPU.
        public static string ModelProvider(GpuInfo g, List<string> available)
        {
            if (Off || available == null) return null;
            if (available.Contains("CUDAExecutionProvider") && (g == null || g.VendorId == Nvidia)) return "CUDA";
            if (OperatingSystem.IsWindows() && available.Contains("DmlExecutionProvider")) return "DirectML";
            if (available.Contains("MIGraphXExecutionProvider") && (g == null || g.VendorId == Amd)) return "MIGraphX";
            if (available.Contains("OpenVINOExecutionProvider")) return "OpenVINO";
            if (available.Contains("CoreMLExecutionProvider")) return "CoreML";
            return null;
        }
        public static bool ModelsOnGpu
        {
            get { string p = Chosen == null ? null : ModelProvider(Chosen, Providers); return p != null && (p != "OpenVINO" || Chosen.VendorId == Intel); }
        }

        public static string Normalise(string v)
        {
            v = (v ?? "").Trim();
            if (v == "" || v.Equals("auto", StringComparison.OrdinalIgnoreCase)) return "auto";
            if (v.Equals("off", StringComparison.OrdinalIgnoreCase) || v.Equals("none", StringComparison.OrdinalIgnoreCase) ||
                v.Equals("cpu", StringComparison.OrdinalIgnoreCase) || v.Equals("false", StringComparison.OrdinalIgnoreCase)) return "off";
            string pci = PciOf(v);
            return pci != null ? "pci:" + pci : v;
        }

        // "pci:04:00.0", "PCI 04:00.0", "0000:04:00.0" or "04:00.0" -> "04:00.0"; anything else -> null
        public static string PciOf(string v)
        {
            var m = Regex.Match((v ?? "").Trim().ToLowerInvariant(), @"^(?:pci[: ]\s*)?(?:[0-9a-f]{4}:)?([0-9a-f]{2}:[0-9a-f]{2}\.[0-7])$");
            return m.Success ? m.Groups[1].Value : null;
        }

        // The GPU a setting picks. why: a note when the setting couldn't be followed as written. exclude: GPUs (numbers
        // or parts of names) that an automatic or name choice skips; a GPU chosen by number is used anyway.
        public static GpuInfo Choose(List<GpuInfo> all, string setting, out string why, List<string> exclude = null)
        {
            why = "";
            if (setting == "off") return null;
            if (all.Count == 0) { why = "no GPU found"; return null; }
            var allowed = all.Where(g => !IsExcluded(g, exclude) && !g.Virtual).ToList();
            if (setting != "auto")
            {
                int n;
                string pci = PciOf(setting);
                if (pci != null)
                {
                    var g = all.FirstOrDefault(x => x.PciShort == pci);
                    if (g != null) return g;
                    why = "no GPU at PCI " + pci + "; chose automatically";
                }
                else if (int.TryParse(setting, NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
                {
                    var g = all.FirstOrDefault(x => x.Index == n);
                    if (g != null) return g;
                    why = "no GPU #" + n + "; chose automatically";
                }
                else
                {
                    var m = allowed.Where(x => x.Name.IndexOf(setting, StringComparison.OrdinalIgnoreCase) >= 0 || x.Vendor.Equals(setting, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (m.Count > 0) return Best(m);
                    why = "no GPU matches \"" + setting + "\"; chose automatically";
                }
            }
            if (allowed.Count == 0)
            {
                why = (why == "" ? "" : why + "; ") + (all.All(g => g.Virtual) ? "only a virtual display adapter, which can't run the models" : "every GPU is excluded from the automatic choice");
                return null;
            }
            return Best(allowed);
        }

        public static bool IsExcluded(GpuInfo g, List<string> exclude)
        {
            if (exclude == null) return false;
            foreach (var x in exclude)
            {
                string e = (x ?? "").Trim().TrimStart('#');
                if (e == "") continue;
                int n;
                string pci = PciOf(e);
                if (pci != null) { if (g.PciShort == pci) return true; }
                else if (int.TryParse(e, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) { if (g.Index == n) return true; }
                else if (g.Name.IndexOf(e, StringComparison.OrdinalIgnoreCase) >= 0 || (g.Pci != "" && g.Pci.EndsWith(e, StringComparison.OrdinalIgnoreCase))) return true;
            }
            return false;
        }

        // "1, 2" or ["1", "RTX 4070"] (config.json) -> list
        public static List<string> ParseExclude(object v)
        {
            var l = new List<string>();
            if (v == null) return l;
            if (v is string) { foreach (var p in ((string)v).Split(',', ';')) if (p.Trim() != "") l.Add(p.Trim()); return l; }
            if (v is System.Collections.IEnumerable)
                foreach (var o in (System.Collections.IEnumerable)v) { string t = Convert.ToString(o, CultureInfo.InvariantCulture); if (!string.IsNullOrWhiteSpace(t)) l.Add(t.Trim()); }
            else l.Add(Convert.ToString(v, CultureInfo.InvariantCulture));
            return l;
        }

        // Discrete before integrated, then the most free dedicated memory (another program may hold most of a card;
        // when it can't be measured, the card's size), then NVIDIA, AMD, Intel, then the lowest index.
        static GpuInfo Best(List<GpuInfo> l)
        {
            return l.OrderBy(g => g.Integrated ? 1 : 0).ThenByDescending(g => g.Free >= 0 ? g.Free : g.Memory).ThenByDescending(g => g.Memory)
                .ThenBy(g => g.VendorId == Nvidia ? 0 : g.VendorId == Amd ? 1 : g.VendorId == Intel ? 2 : 3).ThenBy(g => g.Index).First();
        }

        // Memory in use per GPU now (all programs): the probe GpuStatus.cs sets, then nvidia-smi for NVIDIA cards.
        public static void MeasureUsage(List<GpuInfo> all)
        {
            try { if (UsageProbe != null) UsageProbe(all); } catch { }
            if (!all.Any(g => g.VendorId == Nvidia && g.Used < 0)) return;
            string o = Run("nvidia-smi", "--query-gpu=index,memory.used,pci.bus_id --format=csv,noheader,nounits", 5000);
            if (o == null) return;
            foreach (var line in o.Split('\n'))
            {
                var p = line.Split(',').Select(x => x.Trim()).ToArray();
                int ci; long mib;
                if (p.Length < 3 || !int.TryParse(p[0], out ci) || !long.TryParse(p[1], out mib)) continue;
                string bus = ShortPci(p[2]);
                var g = all.FirstOrDefault(x => x.VendorId == Nvidia && x.Pci != "" && ShortPci(x.Pci) == bus) ?? all.FirstOrDefault(x => x.VendorId == Nvidia && x.Pci == "" && x.CudaIndex == ci);
                if (g != null && g.Used < 0) g.Used = mib * 1024 * 1024;
            }
        }

        // ---- sessions: append the chosen GPU's execution provider. Returns the provider ("CUDA", "DirectML", "MIGraphX",
        // "OpenVINO", "CoreML"), or null for the CPU. purpose: what the session is for ("detector", "pose", "face", ...).
        public static string Append(SessionOptions so, List<string> available, Action<string> log, string purpose)
        {
            purpose = string.IsNullOrEmpty(purpose) ? "other" : purpose;
            if (available == null || available.Count == 0) available = Providers;
            if (Off) { Record(purpose, "CPU", null, null); return null; }
            var g = Chosen;
            try
            {
                if (available.Contains("CUDAExecutionProvider") && (g == null || g.VendorId == Nvidia))
                {
                    so.AppendExecutionProvider_CUDA(g != null && g.CudaIndex >= 0 ? g.CudaIndex : 0);
                    Record(purpose, "CUDA", g, null); return "CUDA";
                }
                if (OperatingSystem.IsWindows() && available.Contains("DmlExecutionProvider"))
                {
                    so.EnableMemoryPattern = false;                      // DirectML requirements
                    so.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
                    so.AppendExecutionProvider_DML(g != null ? g.Index : 0);
                    Record(purpose, "DirectML", g, null); return "DirectML";
                }
                if (available.Contains("MIGraphXExecutionProvider") && (g == null || g.VendorId == Amd))
                {
                    so.AppendExecutionProvider_MIGraphX(g != null ? AmdIndex(g) : 0);
                    Record(purpose, "MIGraphX", g, null); return "MIGraphX";
                }
                if (available.Contains("OpenVINOExecutionProvider"))
                {
                    // provider options (the older call logs "Empty OV Config Map" for every session)
                    try { so.AppendExecutionProvider("OpenVINO", new Dictionary<string, string> { { "device_type", OpenVinoDevice(g) } }); }
                    catch (Exception) { so.AppendExecutionProvider_OpenVINO(OpenVinoDevice(g)); }
                    Record(purpose, "OpenVINO", g, null); return "OpenVINO";
                }
                if (available.Contains("CoreMLExecutionProvider")) { so.AppendExecutionProvider_CoreML(); Record(purpose, "CoreML", g, null); return "CoreML"; }
            }
            catch (Exception e)
            {
                if (log != null) log("backend: GPU execution provider failed for " + purpose + ", using CPU: " + e.Message);
                Record(purpose, "CPU", null, e.Message);
                return null;
            }
            Record(purpose, "CPU", null, null);
            return null;
        }

        // OpenVINO's name for a GPU: GPU.0 is the integrated Intel GPU when there is one, then the discrete Intel GPUs
        // in PCI order; "AUTO" when the chosen GPU isn't Intel (OpenVINO then picks its own)
        public static string OpenVinoDevice(GpuInfo g) { return OpenVinoDevice(g, All); }
        internal static string OpenVinoDevice(GpuInfo g, List<GpuInfo> all)
        {
            if (g == null || g.VendorId != Intel) return "AUTO";
            var intel = all.Where(x => x.VendorId == Intel).OrderBy(x => x.Integrated ? 0 : 1).ThenBy(x => x.Pci, StringComparer.Ordinal).ThenBy(x => x.Index).ToList();
            if (intel.Count <= 1) return "GPU";
            return "GPU." + intel.IndexOf(g);
        }

        // ROCm/MIGraphX device number: AMD GPUs in PCI order
        static int AmdIndex(GpuInfo g)
        {
            var amd = All.Where(x => x.VendorId == Amd).OrderBy(x => x.Pci, StringComparer.Ordinal).ThenBy(x => x.Index).ToList();
            return Math.Max(0, amd.IndexOf(g));
        }

        // A session that asked for a GPU couldn't be made with it (and may have gone to the CPU).
        public static void Failed(string purpose, string error) { Record(purpose, "CPU", null, error); }

        static void Record(string purpose, string provider, GpuInfo g, string error)
        {
            int idx = provider == "CPU" ? -1 : g != null ? g.Index : OnlyIndex();
            lock (uses) uses[purpose] = new Use { Purpose = purpose, Provider = provider, Gpu = idx, Error = error, Utc = DateTime.UtcNow.Ticks };
        }
        static int OnlyIndex() { var l = All; return l.Count == 1 ? l[0].Index : -1; }

        public static List<Use> Uses { get { lock (uses) return uses.Values.ToList(); } }

        // what a session runs on, for the Hardware page: "DirectML, NVIDIA GeForce RTX 5070 Ti Laptop GPU"
        public static string DeviceText(string provider)
        {
            if (provider == null || provider == "CPU") return "CPU";
            var g = Chosen;
            return g == null ? provider : provider + ", " + g.Label;
        }

        // ---- busy time per purpose: milliseconds of model runs per second, over the last 5-10 s
        class Busy { public long WinStart; public double WinMs, Rate; public long Last; }
        static readonly Dictionary<string, Busy> busy = new Dictionary<string, Busy>(StringComparer.OrdinalIgnoreCase);

        public static void AddBusy(string purpose, double ms)
        {
            long now = Stopwatch.GetTimestamp();
            lock (busy)
            {
                Busy b;
                if (!busy.TryGetValue(purpose, out b)) busy[purpose] = b = new Busy { WinStart = now };
                b.WinMs += ms; b.Last = now;
                double el = (now - b.WinStart) * 1.0 / Stopwatch.Frequency;
                if (el >= 5) { b.Rate = b.WinMs / el; b.WinMs = 0; b.WinStart = now; }
            }
        }

        public static double BusyMsPerSec(string purpose)
        {
            long now = Stopwatch.GetTimestamp();
            lock (busy)
            {
                Busy b;
                if (!busy.TryGetValue(purpose, out b)) return 0;
                if ((now - b.Last) * 1.0 / Stopwatch.Frequency > 10) return 0;
                return b.Rate;
            }
        }

        public static long Mb(long bytes) { return bytes / (1024 * 1024); }

        // ---------------------------------------------------------------- Windows
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DxgiAdapterDesc1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
            public uint VendorId, DeviceId, SubSysId, Revision;
            public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
            public uint LuidLow; public int LuidHigh;
            public uint Flags;
        }
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int EnumAdapters1Fn(IntPtr self, uint index, out IntPtr adapter);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetDesc1Fn(IntPtr self, out DxgiAdapterDesc1 desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CheckInterfaceSupportFn(IntPtr self, ref Guid iid, out long umdVersion);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint ReleaseFn(IntPtr self);
        [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);

        // the kernel's view of an adapter (d3dkmthk.h): D3DKMT_ADAPTERTYPE bits
        [StructLayout(LayoutKind.Sequential)] struct OpenFromLuid { public uint LuidLow; public int LuidHigh; public uint Handle; }
        [StructLayout(LayoutKind.Sequential)] struct QueryAdapterInfo { public uint Handle; public int Type; public IntPtr Data; public uint Size; }
        [DllImport("gdi32.dll")] static extern int D3DKMTOpenAdapterFromLuid(ref OpenFromLuid a);
        [DllImport("gdi32.dll")] static extern int D3DKMTQueryAdapterInfo(ref QueryAdapterInfo q);
        [DllImport("gdi32.dll")] static extern int D3DKMTCloseAdapter(ref uint handle);
        const uint RenderSupported = 1, SoftwareDevice = 4, HybridDiscrete = 16, HybridIntegrated = 32, IndirectDisplay = 64;

        // D3DKMT_ADAPTERTYPE of an adapter, or -1 when the kernel interface doesn't answer
        static long AdapterType(uint luidLow, int luidHigh)
        {
            var b = QueryKmt(luidLow, luidHigh, 15, 4);   // KMTQAITYPE_ADAPTERTYPE
            return b == null ? -1 : BitConverter.ToUInt32(b, 0);
        }

        // the adapter's PCI address "bb:dd.f" (KMTQAITYPE_ADAPTERADDRESS: bus, device, function), or ""
        static string AdapterAddress(uint luidLow, int luidHigh)
        {
            var b = QueryKmt(luidLow, luidHigh, 6, 12);
            if (b == null) return "";
            uint bus = BitConverter.ToUInt32(b, 0), dev = BitConverter.ToUInt32(b, 4), fn = BitConverter.ToUInt32(b, 8);
            if (bus > 255 || dev > 31 || fn > 7) return "";
            return bus.ToString("x2") + ":" + dev.ToString("x2") + "." + fn;
        }

        static byte[] QueryKmt(uint luidLow, int luidHigh, int type, int size)
        {
            try
            {
                var o = new OpenFromLuid { LuidLow = luidLow, LuidHigh = luidHigh };
                if (D3DKMTOpenAdapterFromLuid(ref o) != 0) return null;
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    for (int i = 0; i < size; i++) Marshal.WriteByte(buf, i, 0);
                    var q = new QueryAdapterInfo { Handle = o.Handle, Type = type, Data = buf, Size = (uint)size };
                    if (D3DKMTQueryAdapterInfo(ref q) != 0) return null;
                    var r = new byte[size]; Marshal.Copy(buf, r, 0, size); return r;
                }
                finally { Marshal.FreeHGlobal(buf); uint h = o.Handle; D3DKMTCloseAdapter(ref h); }
            }
            catch { return null; }
        }

        static T Method<T>(IntPtr obj, int slot) where T : Delegate
        {
            IntPtr vtbl = Marshal.ReadIntPtr(obj);
            return Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size));
        }

        static List<GpuInfo> DetectWindows()
        {
            var l = new List<GpuInfo>();
            var drivers = RegistryDisplayAdapters();
            IntPtr factory = IntPtr.Zero;
            try
            {
                Guid iidFactory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
                int hr = CreateDXGIFactory1(ref iidFactory1, out factory);
                if (hr < 0 || factory == IntPtr.Zero) throw new Exception("CreateDXGIFactory1 0x" + hr.ToString("x8"));
                var enumAdapters = Method<EnumAdapters1Fn>(factory, 12);       // IDXGIFactory1::EnumAdapters1
                for (uint i = 0; i < 32; i++)
                {
                    IntPtr ad;
                    hr = enumAdapters(factory, i, out ad);
                    if (hr < 0 || ad == IntPtr.Zero) break;                     // DXGI_ERROR_NOT_FOUND: no more
                    try
                    {
                        DxgiAdapterDesc1 d;
                        if (Method<GetDesc1Fn>(ad, 10)(ad, out d) < 0) continue;  // IDXGIAdapter1::GetDesc1
                        if ((d.Flags & 2) != 0 || (d.VendorId == Microsoft && d.DeviceId == 0x8c)) continue;   // software adapter
                        // virtual displays (indirect display drivers such as remote or tablet displays) show up as more
                        // adapters with the rendering GPU's name; they render nothing themselves
                        long type = AdapterType(d.LuidLow, d.LuidHigh);
                        if (type >= 0 && ((type & IndirectDisplay) != 0 || (type & RenderSupported) == 0 || (type & SoftwareDevice) != 0)) continue;
                        var g = new GpuInfo
                        {
                            Index = (int)i, Name = (d.Description ?? "").Trim(), VendorId = (int)d.VendorId, DeviceId = (int)d.DeviceId,
                            Memory = (long)d.DedicatedVideoMemory.ToUInt64(), Shared = (long)d.SharedSystemMemory.ToUInt64(),
                            Luid = "luid_0x" + d.LuidHigh.ToString("X8") + "_0x" + d.LuidLow.ToString("X8"), Source = "DXGI",
                            Pci = AdapterAddress(d.LuidLow, d.LuidHigh)
                        };
                        g.Vendor = VendorName(g.VendorId);
                        // the user-mode driver version (IDXGIAdapter::CheckInterfaceSupport with IDXGIDevice's IID)
                        Guid iidDevice = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
                        long umd;
                        if (Method<CheckInterfaceSupportFn>(ad, 9)(ad, ref iidDevice, out umd) >= 0 && umd != 0)
                            g.Driver = ((umd >> 48) & 0xFFFF) + "." + ((umd >> 32) & 0xFFFF) + "." + ((umd >> 16) & 0xFFFF) + "." + (umd & 0xFFFF);
                        string regDriver;
                        if (g.Driver == "" && drivers.TryGetValue(Key(g.VendorId, g.DeviceId), out regDriver)) g.Driver = regDriver;
                        g.Driver = WithNvidiaVersion(g);
                        g.Integrated = type >= 0 && (type & (HybridIntegrated | HybridDiscrete)) != 0 ? (type & HybridIntegrated) != 0 : IntegratedGuess(g);
                        l.Add(g);
                    }
                    finally { Method<ReleaseFn>(ad, 2)(ad); }
                }
            }
            catch (Exception e)
            {
                detectNote = "DXGI: " + e.Message + "; listed from the registry";
                l.Clear();
                l.AddRange(RegistryFallback());
            }
            finally { if (factory != IntPtr.Zero) Method<ReleaseFn>(factory, 2)(factory); }
            if (l.Any(g => g.VendorId == Nvidia))
            {
                bool cuda = File.Exists(Path.Combine(Environment.SystemDirectory, "nvcuda.dll"));
                // CUDA device numbers (PCI bus order, see Configure) from nvidia-smi by PCI address; else DXGI's order
                var smi = NvidiaSmi();
                int ci = 0;
                foreach (var g in l.Where(x => x.VendorId == Nvidia))
                {
                    string[] row; int n;
                    g.CudaIndex = g.Pci != "" && smi.TryGetValue(ShortPci(g.Pci), out row) && int.TryParse(row[0], out n) ? n : ci;
                    ci++;
                    g.KernelDriver = cuda ? "CUDA driver installed" : "no CUDA driver (nvcuda.dll)";
                }
            }
            return l;
        }

        static string Key(int ven, int dev) { return ven.ToString("x4") + ":" + dev.ToString("x4"); }

        // NVIDIA's own version from the Windows one: 32.0.16.2140 -> 621.40
        static string WithNvidiaVersion(GpuInfo g)
        {
            if (g.VendorId != Nvidia || g.Driver == "") return g.Driver;
            var p = g.Driver.Split('.');
            int a, b;
            if (p.Length == 4 && int.TryParse(p[2], out a) && int.TryParse(p[3], out b))
            {
                int v = (a % 10) * 10000 + b;
                return g.Driver + " (NVIDIA " + (v / 100) + "." + (v % 100).ToString("00") + ")";
            }
            return g.Driver;
        }

        static bool IntegratedGuess(GpuInfo g)
        {
            if (g.VendorId == Apple || g.VendorId == 0x5143 || g.VendorId == 0x13B5) return true;
            if (g.VendorId == Intel) return !IntelDiscrete(g.DeviceId) && !Regex.IsMatch(g.Name, @"Arc.*\b[AB]\d{2,3}\b", RegexOptions.IgnoreCase);   // "Arc(TM) Pro B60"
            return g.Memory > 0 && g.Memory < 1536L * 1024 * 1024;
        }

        // the display adapter class: "vvvv:dddd" -> driver version
        static Dictionary<string, string> RegistryDisplayAdapters()
        {
            var d = new Dictionary<string, string>();
            foreach (var r in RegistryRows()) if (r.Item1 != null && !d.ContainsKey(r.Item1)) d[r.Item1] = r.Item3;
            return d;
        }

        // (vendor:device, name, driver version, memory bytes) per display adapter in the registry
        static List<Tuple<string, string, string, long>> RegistryRows()
        {
            var l = new List<Tuple<string, string, string, long>>();
            if (!OperatingSystem.IsWindows()) return l;
            try
            {
                using (var cls = global::Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
                {
                    if (cls == null) return l;
                    foreach (var sub in cls.GetSubKeyNames())
                    {
                        if (!Regex.IsMatch(sub, @"^\d{4}$")) continue;
                        try
                        {
                            using (var k = cls.OpenSubKey(sub))
                            {
                                if (k == null) continue;
                                string match = (k.GetValue("MatchingDeviceId") as string ?? "").ToLowerInvariant();
                                var m = Regex.Match(match, @"ven_([0-9a-f]{4})&dev_([0-9a-f]{4})");
                                string key = m.Success ? m.Groups[1].Value + ":" + m.Groups[2].Value : null;
                                long mem = 0;
                                object mv = k.GetValue("HardwareInformation.qwMemorySize");
                                if (mv is long) mem = (long)mv; else if (mv is byte[] && ((byte[])mv).Length >= 8) mem = BitConverter.ToInt64((byte[])mv, 0);
                                else if (mv is byte[] && ((byte[])mv).Length >= 4) mem = BitConverter.ToUInt32((byte[])mv, 0);
                                l.Add(Tuple.Create(key, k.GetValue("DriverDesc") as string ?? "", k.GetValue("DriverVersion") as string ?? "", mem));
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return l;
        }

        static List<GpuInfo> RegistryFallback()
        {
            var l = new List<GpuInfo>();
            foreach (var r in RegistryRows())
            {
                if (r.Item1 == null) continue;
                var g = new GpuInfo { Index = l.Count, Name = r.Item2, Driver = r.Item3, Memory = r.Item4, Source = "registry" };
                g.VendorId = int.Parse(r.Item1.Substring(0, 4), NumberStyles.HexNumber); g.DeviceId = int.Parse(r.Item1.Substring(5, 4), NumberStyles.HexNumber);
                if (g.VendorId == Microsoft) continue;
                g.Vendor = VendorName(g.VendorId);
                g.Driver = WithNvidiaVersion(g);
                g.Integrated = IntegratedGuess(g);
                l.Add(g);
            }
            return l;
        }

        // ---------------------------------------------------------------- Linux
        static List<GpuInfo> DetectLinux()
        {
            var l = new List<GpuInfo>();
            string pci = "/sys/bus/pci/devices";
            var names = LspciNames();
            var smi = NvidiaSmi();
            string nvVersion = "";
            try
            {
                if (File.Exists("/proc/driver/nvidia/version"))
                {
                    var m = Regex.Match(File.ReadAllText("/proc/driver/nvidia/version"), @"Kernel Module\s+(?:for \S+\s+)?([0-9.]+)");
                    if (m.Success) nvVersion = m.Groups[1].Value;
                }
            }
            catch { }
            // render nodes by PCI address
            var nodes = new Dictionary<string, string>();
            try
            {
                if (Directory.Exists("/sys/class/drm"))
                    foreach (var d in Directory.GetDirectories("/sys/class/drm", "renderD*"))
                    {
                        var dev = new DirectoryInfo(Path.Combine(d, "device"));
                        string target = dev.LinkTarget != null ? Path.GetFileName(dev.LinkTarget) : null;
                        if (target != null) nodes[target] = "/dev/dri/" + Path.GetFileName(d);
                    }
            }
            catch { }
            if (Directory.Exists(pci))
                foreach (var dir in Directory.GetDirectories(pci).OrderBy(x => x, StringComparer.Ordinal))
                {
                    try
                    {
                        var g = ReadPciDevice(dir, l.Count, names);
                        if (g == null) continue;
                        string addr = g.Pci;
                        string node; if (nodes.TryGetValue(addr, out node)) g.Node = node;
                        if (g.VendorId == Nvidia)
                        {
                            string[] row;
                            if (smi.TryGetValue(ShortPci(addr), out row))
                            {
                                int ci; if (int.TryParse(row[0], out ci)) g.CudaIndex = ci;
                                g.Name = row[1];
                                long mib; if (long.TryParse(row[2], out mib)) g.Memory = mib * 1024 * 1024;
                                g.Driver = row[3];
                            }
                            else
                            {
                                string info = Path.Combine("/proc/driver/nvidia/gpus", addr, "information");
                                if (File.Exists(info)) { var m = Regex.Match(File.ReadAllText(info), @"Model:\s*(.+)"); if (m.Success) g.Name = m.Groups[1].Value.Trim(); }
                                g.CudaIndex = l.Count(x => x.VendorId == Nvidia);
                            }
                            if (g.Driver == "") g.Driver = nvVersion;
                        }
                        if (g.Driver == "" && g.KernelDriver != "") g.Driver = g.KernelDriver;
                        // Intel's xe driver (Arc B, Arc Pro B60) has no VRAM size in sysfs: ask the render node
                        if (g.Memory <= 0 && g.KernelDriver == "xe" && g.Node != "")
                        {
                            long used; long total = XeQuery.Vram(g.Node, out used);
                            if (total > 0) { g.Memory = total; g.Integrated = LinuxIntegrated(g, true); }
                        }
                        l.Add(g);
                    }
                    catch { }
                }
            if (l.Any(g => g.VendorId == Nvidia))
            {
                IntPtr h;
                bool cuda = NativeLibrary.TryLoad("libcuda.so.1", out h);
                if (cuda) NativeLibrary.Free(h);
                foreach (var g in l.Where(x => x.VendorId == Nvidia))
                    g.KernelDriver = (g.KernelDriver == "" ? "" : g.KernelDriver + ", ") + (cuda ? "CUDA driver installed" : "no CUDA driver (libcuda.so.1)");
            }
            return l;
        }

        // One PCI device folder (/sys/bus/pci/devices/<addr>, the same folder as /sys/class/drm/card*/device): a GPU,
        // or null when it isn't a display controller. Every 0x03 class counts: 0x0300 VGA, 0x0302 3D, 0x0380 Display
        // (an AMD APU passed through to a virtual machine shows as 0x0380). names: lspci names by short address.
        internal static GpuInfo ReadPciDevice(string dir, int index, Dictionary<string, string> names)
        {
            string cls = ReadTrim(Path.Combine(dir, "class"));
            if (!IsDisplayClass(cls)) return null;
            string addr = Path.GetFileName(dir);
            var g = new GpuInfo { Index = index, Pci = addr, Source = "/sys/bus/pci" };
            g.VendorId = Hex(ReadTrim(Path.Combine(dir, "vendor"))); g.DeviceId = Hex(ReadTrim(Path.Combine(dir, "device")));
            g.Vendor = VendorName(g.VendorId);
            try { var drv = new DirectoryInfo(Path.Combine(dir, "driver")); if (drv.Exists && drv.LinkTarget != null) g.KernelDriver = Path.GetFileName(drv.LinkTarget); } catch { }
            string name;
            g.Name = names != null && names.TryGetValue(ShortPci(addr), out name) ? name : g.Vendor + " GPU (device " + g.DeviceId.ToString("x4") + ")";
            Classify(g, true);
            // amdgpu: VRAM (on an APU only the BIOS carve-out) and GTT (system memory the GPU can map)
            long vb, gb;
            if (long.TryParse(ReadTrim(Path.Combine(dir, "mem_info_vram_total")), out vb)) g.Memory = vb;
            if (long.TryParse(ReadTrim(Path.Combine(dir, "mem_info_gtt_total")), out gb)) g.Shared = gb;
            g.Integrated = LinuxIntegrated(g, File.Exists(Path.Combine(dir, "mem_info_vram_vendor")));
            return g;
        }

        // ---- names of recent GPUs, and virtual display adapters
        // Names by vendor and device id for GPUs newer than the pci.ids a distribution ships (Debian trixie names the
        // Arc Pro B60 "Battlemage G21 [Intel Graphics]"), worded as lspci words them so a host and a container agree.
        // Source: the PCI ID Repository, https://pci-ids.ucw.cz (pci.ids version 2026.12.08). Only the cards people are
        // likely to put next to CamWall AI: Intel Arc (Alchemist, Battlemage), AMD Radeon RX 7000/9000 and NVIDIA RTX 50
        // (NVIDIA cards usually get their name from nvidia-smi anyway).
        static readonly Dictionary<uint, string> KnownNames = new Dictionary<uint, string> {
            // Intel Alchemist (DG2) and Flex
            { 0x808656a0, "DG2 [Arc A770]" }, { 0x808656a1, "DG2 [Arc A750]" }, { 0x808656a2, "DG2 [Arc A580]" }, { 0x808656a5, "DG2 [Arc A380]" },
            { 0x808656a6, "DG2 [Arc A310]" }, { 0x80865690, "DG2 [Arc A770M]" }, { 0x80865691, "DG2 [Arc A730M]" }, { 0x80865692, "DG2 [Arc A550M]" },
            { 0x80865693, "DG2 [Arc A370M]" }, { 0x80865694, "DG2 [Arc A350M]" }, { 0x808656b0, "DG2 [Arc Pro A30M]" }, { 0x808656b1, "DG2 [Arc Pro A40/A50]" },
            { 0x808656b3, "DG2 [Arc Pro A60]" }, { 0x808656c0, "ATS-M [Data Center GPU Flex 170]" }, { 0x808656c1, "ATS-M [Data Center GPU Flex 140]" },
            // Intel Battlemage
            { 0x8086e20b, "Battlemage G21 [Arc B580]" }, { 0x8086e20c, "Battlemage G21 [Arc B570]" },
            { 0x8086e211, "Battlemage G21 [Arc Pro B60]" }, { 0x8086e212, "Battlemage G21 [Arc Pro B50]" },
            { 0x8086e222, "Battlemage G31 [Arc Pro B65]" }, { 0x8086e223, "Battlemage G31 [Arc Pro B70]" },
            // AMD Radeon RX 7000 (Navi 31/32/33) and RX 9000 (Navi 44/48)
            { 0x1002744c, "Navi 31 [Radeon RX 7900 XT/7900 XTX/7900 GRE/7900M]" }, { 0x10027448, "Navi 31 [Radeon Pro W7900]" },
            { 0x1002747e, "Navi 32 [Radeon RX 7700 XT / 7800 XT]" }, { 0x10027470, "Navi 32 [Radeon PRO W7700]" },
            { 0x10027480, "Navi 33 [Radeon RX 7600/7600 XT/7600M XT/7600S/7700S / PRO W7600]" },
            { 0x10027550, "Navi 48 [Radeon RX 9070/9070 XT/9070 GRE]" }, { 0x10027551, "Navi 48 [Radeon AI PRO R9700]" }, { 0x10027590, "Navi 44 [Radeon RX 9050 / 9060 XT]" },
            // NVIDIA GeForce RTX 50 and RTX PRO 6000 Blackwell
            { 0x10de2b85, "GB202 [GeForce RTX 5090]" }, { 0x10de2b87, "GB202 [GeForce RTX 5090 D]" }, { 0x10de2c02, "GB203 [GeForce RTX 5080]" },
            { 0x10de2c05, "GB203 [GeForce RTX 5070 Ti]" }, { 0x10de2f04, "GB205 [GeForce RTX 5070]" }, { 0x10de2d04, "GB206 [GeForce RTX 5060 Ti]" },
            { 0x10de2d05, "GB206 [GeForce RTX 5060]" }, { 0x10de2d83, "GB207 [GeForce RTX 5050]" }, { 0x10de2bb1, "GB202GL [RTX PRO 6000 Blackwell Workstation Edition]" } };

        // Display adapters that virtual machines emulate (seen next to a passed-through GPU). They have no compute and
        // are never chosen. Same source: QEMU/bochs standard VGA 1234:1111 (not in pci.ids), virtio-gpu 1af4:1050, QXL
        // 1b36:0100, VMware SVGA II 15ad:0405/0406, Hyper-V 1414:5353, Cirrus GD 5446 1013:00b8, VirtualBox 80ee:beef.
        static readonly Dictionary<uint, string> VirtualDisplays = new Dictionary<uint, string> {
            { 0x12341111, "QEMU/Bochs standard VGA" }, { 0x1af41050, "Virtio GPU" }, { 0x1b360100, "QXL paravirtual graphic card" },
            { 0x15ad0405, "VMware SVGA II Adapter" }, { 0x15ad0406, "VMware SVGA II Adapter (Fusion)" }, { 0x14145353, "Hyper-V virtual VGA" },
            { 0x101300b8, "Cirrus Logic GD 5446" }, { 0x80eebeef, "VirtualBox Graphics Adapter" } };

        // Marks virtual display adapters; names: also replace a generic name (Linux: lspci's, or none) with a known one.
        internal static void Classify(GpuInfo g, bool names)
        {
            uint key = ((uint)g.VendorId << 16) | (uint)(g.DeviceId & 0xFFFF);
            string v;
            if (VirtualDisplays.TryGetValue(key, out v))
            {
                g.Virtual = true; g.Integrated = false;
                if (names && GenericName(g.Name, v)) g.Name = v;
                return;
            }
            if (names && KnownNames.TryGetValue(key, out v) && GenericName(g.Name, v)) g.Name = (VendorName(g.VendorId) + " " + v).Trim();
        }

        // true when name says less than known: no name, "Device e211", no [model], or a [generic] one
        internal static bool GenericName(string name, string known)
        {
            name = name ?? "";
            if (name == "" || Regex.IsMatch(name, @"\bDevice [0-9a-fA-F]{4}\b|\(device [0-9a-f]{4}\)")) return true;
            var m = Regex.Match(name, @"\[([^\]]+)\]\s*$");
            if (!m.Success) return known.Contains("[");
            string model = m.Groups[1].Value.Trim();
            return model == "Intel Graphics" || model == "Radeon Graphics" || model == "Arc Xe Graphics" || model == "AMD/ATI";
        }

        internal static bool IsDisplayClass(string cls)
        {
            return cls != null && cls.StartsWith("0x03", StringComparison.OrdinalIgnoreCase);
        }

        // AMD APUs (Radeon graphics in Ryzen processors), by PCI device id: Strix Halo 1586, Strix Point 150e,
        // Krackan 1114, Phoenix 15bf/15c8, Hawk Point 1900/1901, Raphael/Granite Ridge 164e/13c0, Rembrandt 1681,
        // Renoir/Cezanne/Lucienne/Barcelo 1636/1638/164c/15e7, Raven/Picasso 15dd/15d8, Van Gogh 163f, Mendocino 1506,
        // Sephiroth 1435, Stoney 98e4, Carrizo 9874
        static readonly HashSet<int> AmdApus = new HashSet<int> { 0x1586, 0x150e, 0x1114, 0x15bf, 0x15c8, 0x1900, 0x1901, 0x164e, 0x13c0,
            0x1681, 0x1636, 0x1638, 0x164c, 0x15e7, 0x15dd, 0x15d8, 0x163f, 0x1506, 0x1435, 0x98e4, 0x9874 };

        // Intel discrete GPUs by device id: DG1 4905-4909, Alchemist/Arc A and Flex 5690-56cf, Battlemage/Arc B e200-e2ff,
        // Ponte Vecchio 0bd0-0bdf. Every other Intel GPU is integrated.
        static bool IntelDiscrete(int dev)
        {
            return (dev >= 0x4905 && dev <= 0x4909) || (dev >= 0x5690 && dev <= 0x56cf) || (dev >= 0xe200 && dev <= 0xe2ff) || (dev >= 0x0bd0 && dev <= 0x0bdf);
        }

        // Linux: is this GPU integrated (shares the computer's memory)? vramVendor: amdgpu shows mem_info_vram_vendor
        // only when the card has its own memory chips.
        internal static bool LinuxIntegrated(GpuInfo g, bool vramVendor)
        {
            if (g.VendorId == Intel)
                return !IntelDiscrete(g.DeviceId) && !Regex.IsMatch(g.Name, @"Arc(\s+Pro)?\s+[AB]\d{2,3}", RegexOptions.IgnoreCase);
            if (g.VendorId == Amd)
            {
                if (AmdApus.Contains(g.DeviceId)) return true;
                if (g.Memory > 0 && g.Memory < 1536L * 1024 * 1024) return true;
                // a small carve-out next to a much larger GTT, and no memory chips of its own: an APU we don't know yet
                if (!vramVendor && g.Memory > 0 && g.Memory <= 16L * 1024 * 1024 * 1024 && g.Shared >= 4 * g.Memory) return true;
                return false;
            }
            return IntegratedGuess(g);
        }

        static string ReadTrim(string f) { try { return File.Exists(f) ? File.ReadAllText(f).Trim() : null; } catch { return null; } }
        static int Hex(string s) { int v; return s != null && int.TryParse(s.Replace("0x", ""), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v) ? v : 0; }
        // "0000:01:00.0" -> "01:00.0"
        internal static string ShortPci(string a) { a = a.Trim().ToLowerInvariant(); int i = a.IndexOf(':'); return i >= 0 && a.LastIndexOf(':') != i ? a.Substring(i + 1) : a; }

        // lspci -mm: 01:00.0 "VGA compatible controller" "NVIDIA Corporation" "AD104 [GeForce RTX 4070]" ...
        static Dictionary<string, string> LspciNames()
        {
            var d = new Dictionary<string, string>();
            string o = Run("lspci", "-mm", 3000);
            if (o == null) return d;
            foreach (var line in o.Split('\n'))
            {
                var q = Regex.Matches(line, "\"([^\"]*)\"");
                if (q.Count < 3) continue;
                string cls = q[0].Groups[1].Value;
                if (cls.IndexOf("VGA", StringComparison.OrdinalIgnoreCase) < 0 && cls.IndexOf("3D", StringComparison.OrdinalIgnoreCase) < 0 && cls.IndexOf("Display", StringComparison.OrdinalIgnoreCase) < 0) continue;
                string addr = line.Split(' ')[0];
                string vendor = q[1].Groups[1].Value.Replace(" Corporation", "").Replace(", Inc.", "").Replace(" [AMD/ATI]", "");
                d[ShortPci(addr)] = vendor + " " + q[2].Groups[1].Value;
            }
            return d;
        }

        // nvidia-smi: short PCI address -> [index, name, memory MiB, driver]
        static Dictionary<string, string[]> NvidiaSmi()
        {
            var d = new Dictionary<string, string[]>();
            string o = Run("nvidia-smi", "--query-gpu=index,name,memory.total,driver_version,pci.bus_id --format=csv,noheader,nounits", 5000);
            if (o == null) return d;
            foreach (var line in o.Split('\n'))
            {
                var p = line.Split(',').Select(x => x.Trim()).ToArray();
                if (p.Length < 5) continue;
                d[ShortPci(p[4])] = p;
            }
            return d;
        }

        // ---------------------------------------------------------------- macOS
        static List<GpuInfo> DetectMac()
        {
            var l = new List<GpuInfo>();
            string o = Run("system_profiler", "SPDisplaysDataType -json", 15000);
            if (o == null) { detectNote = "system_profiler did not answer"; return l; }
            using (var doc = JsonDocument.Parse(o))
            {
                JsonElement arr;
                if (!doc.RootElement.TryGetProperty("SPDisplaysDataType", out arr) || arr.ValueKind != JsonValueKind.Array) return l;
                foreach (var e in arr.EnumerateArray())
                {
                    string model = Prop(e, "sppci_model") ?? Prop(e, "_name") ?? "GPU";
                    string vendor = Prop(e, "spdisplays_vendor") ?? "";
                    var g = new GpuInfo { Index = l.Count, Name = model, Source = "system_profiler" };
                    var vm = Regex.Match(vendor, @"0x([0-9a-fA-F]{4})");
                    if (vm.Success) g.VendorId = int.Parse(vm.Groups[1].Value, NumberStyles.HexNumber);
                    else if (vendor.IndexOf("apple", StringComparison.OrdinalIgnoreCase) >= 0 || model.StartsWith("Apple")) g.VendorId = Apple;
                    else if (vendor.IndexOf("intel", StringComparison.OrdinalIgnoreCase) >= 0) g.VendorId = Intel;
                    else if (vendor.IndexOf("amd", StringComparison.OrdinalIgnoreCase) >= 0 || vendor.IndexOf("ati", StringComparison.OrdinalIgnoreCase) >= 0) g.VendorId = Amd;
                    g.Vendor = VendorName(g.VendorId);
                    var mm = Regex.Match(Prop(e, "spdisplays_vram") ?? Prop(e, "spdisplays_vram_shared") ?? "", @"(\d+)\s*(GB|MB)", RegexOptions.IgnoreCase);
                    if (mm.Success) g.Memory = long.Parse(mm.Groups[1].Value) * (mm.Groups[2].Value.ToUpperInvariant() == "GB" ? 1024L * 1024 * 1024 : 1024L * 1024);
                    string cores = Prop(e, "sppci_cores");
                    if (cores != null) g.Driver = cores + " GPU cores, Metal " + (Prop(e, "spdisplays_mtlgpufamilysupport") ?? "").Replace("spdisplays_metal", "");
                    g.Integrated = g.VendorId == Apple || IntegratedGuess(g) || Prop(e, "spdisplays_vram_shared") != null;
                    l.Add(g);
                }
            }
            return l;
        }

        static string Prop(JsonElement e, string k) { JsonElement v; return e.TryGetProperty(k, out v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null; }

        // Run a tool and return what it printed, or null (missing, failed or too slow).
        internal static string Run(string file, string args, int timeoutMs)
        {
            try
            {
                var psi = new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                using (var p = Process.Start(psi))
                {
                    if (p == null) return null;
                    var outTask = p.StandardOutput.ReadToEndAsync();
                    var errTask = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return null; }
                    return p.ExitCode == 0 ? outTask.Result : null;
                }
            }
            catch { return null; }
        }
    }

    // Intel's xe kernel driver: the VRAM of a discrete GPU, from DRM_IOCTL_XE_DEVICE_QUERY (DRM_XE_DEVICE_QUERY_MEM_REGIONS)
    // on its render node (include/uapi/drm/xe_drm.h). xe has no sysfs file with the size (amdgpu's mem_info_vram_total).
    // "used" is only filled for privileged callers (CAP_PERFMON); 0 otherwise. Returns 0 when the query fails.
    public static class XeQuery
    {
        [StructLayout(LayoutKind.Sequential)]
        struct DeviceQuery { public ulong Extensions; public uint Query; public uint Size; public ulong Data; public ulong Reserved0; public ulong Reserved1; }

        [DllImport("libc", SetLastError = true)] static extern int open([MarshalAs(UnmanagedType.LPStr)] string path, int flags);
        [DllImport("libc", SetLastError = true)] static extern int close(int fd);
        [DllImport("libc", SetLastError = true)] static extern int ioctl(int fd, ulong request, ref DeviceQuery q);

        // _IOWR('d', 0x40 + DRM_XE_DEVICE_QUERY, struct drm_xe_device_query): read|write, 40 bytes, type 'd', nr 0x40
        const ulong IoctlDeviceQuery = (3UL << 30) | (40UL << 16) | (0x64UL << 8) | 0x40;
        const uint QueryMemRegions = 1;
        const int RegionSize = 88;          // struct drm_xe_mem_region
        const int VramClass = 1;            // DRM_XE_MEM_REGION_CLASS_VRAM

        public static long Vram(string renderNode, out long used)
        {
            used = 0;
            if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(renderNode)) return 0;
            int fd = -1;
            try
            {
                fd = open(renderNode, 2 | 0x80000);   // O_RDWR | O_CLOEXEC
                if (fd < 0) return 0;
                var q = new DeviceQuery { Query = QueryMemRegions };
                if (ioctl(fd, IoctlDeviceQuery, ref q) != 0 || q.Size < 8 || q.Size > 1 << 20) return 0;   // first call: the size
                var buf = new byte[q.Size];
                var h = GCHandle.Alloc(buf, GCHandleType.Pinned);
                try
                {
                    q.Data = (ulong)h.AddrOfPinnedObject().ToInt64();
                    if (ioctl(fd, IoctlDeviceQuery, ref q) != 0) return 0;
                }
                finally { h.Free(); }
                return ParseRegions(buf, out used);
            }
            catch { return 0; }
            finally { if (fd >= 0) try { close(fd); } catch { } }
        }

        // struct drm_xe_query_mem_regions: u32 count, u32 pad, then the regions (u16 class, u16 instance, u32 min page,
        // u64 total_size, u64 used, ...). The VRAM regions summed (one per tile).
        internal static long ParseRegions(byte[] buf, out long used)
        {
            used = 0;
            if (buf == null || buf.Length < 8) return 0;
            uint n = BitConverter.ToUInt32(buf, 0);
            long total = 0;
            for (int i = 0; i < n && 8 + (i + 1) * RegionSize <= buf.Length; i++)
            {
                int o = 8 + i * RegionSize;
                if (BitConverter.ToUInt16(buf, o) != VramClass) continue;
                total += (long)BitConverter.ToUInt64(buf, o + 8);
                used += (long)BitConverter.ToUInt64(buf, o + 16);
            }
            return total;
        }
    }
}
