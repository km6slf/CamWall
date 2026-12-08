// CamWall AI - the GPUs on this computer, which one the ONNX models use, and what they use it for.
//
// Detection does not depend on ONNX Runtime, so the Hardware page can say why a GPU is unused:
//   Windows: DXGI adapter enumeration (name, vendor, dedicated memory, LUID; the index is DirectML's device_id, since
//            ONNX Runtime's DirectML provider opens adapter <device_id> of IDXGIFactory::EnumAdapters1 too), the driver
//            version from the adapter (else the display class in the registry, the same data WMI's
//            Win32_VideoController shows). Software adapters (Microsoft Basic Render Driver) are skipped.
//   Linux:   /sys/bus/pci/devices (display controllers: vendor, device, kernel driver), lspci for names when present,
//            /dev/dri render nodes, /proc/driver/nvidia and nvidia-smi (name, memory, driver, CUDA device order),
//            amdgpu's mem_info_vram_total.
//   macOS:   system_profiler SPDisplaysDataType.
//
// The choice (config.json "gpu", or CAMWALL_AI_GPU): "auto" (default: the discrete GPU with the most memory), an
// adapter number as the Hardware page lists it, part of a name ("nvidia", "arc"), or "off" (ONNX models on the CPU).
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
        public bool Integrated;

        public string Label { get { return "#" + Index + " " + Name; } }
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
        public static void Configure(string configValue, Action<string> log)
        {
            string env = Environment.GetEnvironmentVariable("CAMWALL_AI_GPU");
            string v = !string.IsNullOrWhiteSpace(env) ? env : configValue;
            SettingFrom = !string.IsNullOrWhiteSpace(env) ? "CAMWALL_AI_GPU" : !string.IsNullOrWhiteSpace(configValue) ? "config.json" : "default";
            Setting = Normalise(v);
            var all = All;
            string why;
            Chosen = Choose(all, Setting, out why);
            ChoiceNote = why;
            if (log == null) return;
            if (all.Count == 0) log("gpu: none found" + (DetectNote != "" ? " (" + DetectNote + ")" : ""));
            foreach (var g in all)
                log("gpu: " + g.Label + " (" + g.Vendor + (g.Memory > 0 ? ", " + Mb(g.Memory) + " MB" : "") + (g.Integrated ? ", integrated" : "") +
                    (g.Driver != "" ? ", driver " + g.Driver : "") + ", " + g.Source + ")");
            log("gpu: setting \"" + Setting + "\" (" + SettingFrom + "): " + (Chosen == null ? "no GPU" : "using " + Chosen.Label) + (why != "" ? " - " + why : "") +
                "; ONNX Runtime providers: " + string.Join(", ", Providers));
        }

        public static string Normalise(string v)
        {
            v = (v ?? "").Trim();
            if (v == "" || v.Equals("auto", StringComparison.OrdinalIgnoreCase)) return "auto";
            if (v.Equals("off", StringComparison.OrdinalIgnoreCase) || v.Equals("none", StringComparison.OrdinalIgnoreCase) ||
                v.Equals("cpu", StringComparison.OrdinalIgnoreCase) || v.Equals("false", StringComparison.OrdinalIgnoreCase)) return "off";
            return v;
        }

        // The GPU a setting picks. why: a note when the setting couldn't be followed as written.
        public static GpuInfo Choose(List<GpuInfo> all, string setting, out string why)
        {
            why = "";
            if (setting == "off") return null;
            if (all.Count == 0) { why = "no GPU found"; return null; }
            if (setting != "auto")
            {
                int n;
                if (int.TryParse(setting, NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
                {
                    var g = all.FirstOrDefault(x => x.Index == n);
                    if (g != null) return g;
                    why = "no GPU #" + n + "; chose automatically";
                }
                else
                {
                    var m = all.Where(x => x.Name.IndexOf(setting, StringComparison.OrdinalIgnoreCase) >= 0 || x.Vendor.Equals(setting, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (m.Count > 0) return Best(m);
                    why = "no GPU matches \"" + setting + "\"; chose automatically";
                }
            }
            return Best(all);
        }

        // discrete before integrated, then the most dedicated memory, then NVIDIA, AMD, Intel, then the lowest index
        static GpuInfo Best(List<GpuInfo> l)
        {
            return l.OrderBy(g => g.Integrated ? 1 : 0).ThenByDescending(g => g.Memory)
                .ThenBy(g => g.VendorId == Nvidia ? 0 : g.VendorId == Amd ? 1 : g.VendorId == Intel ? 2 : 3).ThenBy(g => g.Index).First();
        }

        // ---- sessions: append the chosen GPU's execution provider. Returns the provider ("CUDA", "DirectML", "OpenVINO",
        // "CoreML"), or null for the CPU. purpose: what the session is for ("detector", "pose", "face", ...).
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
                if (available.Contains("OpenVINOExecutionProvider")) { so.AppendExecutionProvider_OpenVINO(g != null && g.VendorId == Intel ? "GPU" : "AUTO"); Record(purpose, "OpenVINO", g, null); return "OpenVINO"; }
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
            try
            {
                var o = new OpenFromLuid { LuidLow = luidLow, LuidHigh = luidHigh };
                if (D3DKMTOpenAdapterFromLuid(ref o) != 0) return -1;
                IntPtr buf = Marshal.AllocHGlobal(4);
                try
                {
                    Marshal.WriteInt32(buf, 0);
                    var q = new QueryAdapterInfo { Handle = o.Handle, Type = 15, Data = buf, Size = 4 };   // KMTQAITYPE_ADAPTERTYPE
                    return D3DKMTQueryAdapterInfo(ref q) == 0 ? (uint)Marshal.ReadInt32(buf) : -1;
                }
                finally { Marshal.FreeHGlobal(buf); uint h = o.Handle; D3DKMTCloseAdapter(ref h); }
            }
            catch { return -1; }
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
                            Luid = "luid_0x" + d.LuidHigh.ToString("X8") + "_0x" + d.LuidLow.ToString("X8"), Source = "DXGI"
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
                int ci = 0;
                foreach (var g in l.Where(x => x.VendorId == Nvidia)) { g.CudaIndex = ci++; g.KernelDriver = cuda ? "CUDA driver installed" : "no CUDA driver (nvcuda.dll)"; }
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
            if (g.VendorId == Intel && !Regex.IsMatch(g.Name, @"Arc.*\b[AB]\d{3}", RegexOptions.IgnoreCase)) return true;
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
                        string cls = ReadTrim(Path.Combine(dir, "class"));
                        if (cls == null || !cls.StartsWith("0x03")) continue;     // display controllers
                        string addr = Path.GetFileName(dir);
                        var g = new GpuInfo { Index = l.Count, Pci = addr, Source = "/sys/bus/pci" };
                        g.VendorId = Hex(ReadTrim(Path.Combine(dir, "vendor"))); g.DeviceId = Hex(ReadTrim(Path.Combine(dir, "device")));
                        g.Vendor = VendorName(g.VendorId);
                        var drv = new DirectoryInfo(Path.Combine(dir, "driver"));
                        if (drv.Exists && drv.LinkTarget != null) g.KernelDriver = Path.GetFileName(drv.LinkTarget);
                        string name;
                        g.Name = names.TryGetValue(ShortPci(addr), out name) ? name : g.Vendor + " GPU (device " + g.DeviceId.ToString("x4") + ")";
                        string node; if (nodes.TryGetValue(addr, out node)) g.Node = node;
                        string vram = ReadTrim(Path.Combine(dir, "mem_info_vram_total"));      // amdgpu
                        long vb; if (vram != null && long.TryParse(vram, out vb)) g.Memory = vb;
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
                        g.Integrated = IntegratedGuess(g) || (g.VendorId == Amd && g.Memory > 0 && g.Memory < 1536L * 1024 * 1024);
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

        static string ReadTrim(string f) { try { return File.Exists(f) ? File.ReadAllText(f).Trim() : null; } catch { return null; } }
        static int Hex(string s) { int v; return s != null && int.TryParse(s.Replace("0x", ""), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v) ? v : 0; }
        // "0000:01:00.0" -> "01:00.0"
        static string ShortPci(string a) { a = a.Trim().ToLowerInvariant(); int i = a.IndexOf(':'); return i >= 0 && a.LastIndexOf(':') != i ? a.Substring(i + 1) : a; }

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
}
