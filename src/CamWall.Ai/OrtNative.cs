// CamWall AI - finding ONNX Runtime's native library.
//
// The managed API asks for "onnxruntime" (or "onnxruntime.dll"). The NuGet packages register their libraries as native
// assets, so .NET finds them. Builds with ONNX Runtime from a folder (-p:CamWallOrtNative=..., Linux OpenVINO and
// MIGraphX) copy libonnxruntime.so.* next to the program, where .NET's probing never looks for that name: this resolver
// maps the name to the file. If ONNX Runtime can't load at all, Check() logs which files were tried.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;

namespace CamWall.Ai
{
    public static class OrtNative
    {
        static bool set;
        static string loaded;
        static readonly List<string> tried = new List<string>();

        // Call once, before anything uses ONNX Runtime.
        public static void Setup()
        {
            if (set) return;
            set = true;
            if (OperatingSystem.IsWindows()) return;   // the packages' DLLs load as they are
            try { NativeLibrary.SetDllImportResolver(typeof(OrtEnv).Assembly, Resolve); } catch { }
        }

        static IntPtr Resolve(string name, Assembly asm, DllImportSearchPath? path)
        {
            string n = name;
            if (n.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) n = n.Substring(0, n.Length - 4);
            if (n != "onnxruntime") return IntPtr.Zero;
            foreach (var f in Candidates())
            {
                lock (tried) { if (!tried.Contains(f)) tried.Add(f); }
                IntPtr h;
                if (NativeLibrary.TryLoad(f, out h)) { loaded = f; return h; }
            }
            // the default probing (NuGet's native assets) still runs when this returns zero
            return IntPtr.Zero;
        }

        // libonnxruntime.so(.1, .1.x.y) next to the program, in the program's base folder, or in the folders .NET
        // searches for native libraries (the single-file extraction folder is one of them)
        static List<string> Candidates()
        {
            var dirs = new List<string>();
            try { string exe = Environment.ProcessPath; if (!string.IsNullOrEmpty(exe)) dirs.Add(Path.GetDirectoryName(exe)); } catch { }
            dirs.Add(AppContext.BaseDirectory);
            string search = AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string;
            if (!string.IsNullOrEmpty(search)) dirs.AddRange(search.Split(Path.PathSeparator));
            bool mac = OperatingSystem.IsMacOS();
            var files = new List<string>();
            foreach (var d0 in dirs)
            {
                if (string.IsNullOrEmpty(d0)) continue;
                string d = d0.TrimEnd('/');
                if (d.Length == 0 || !Directory.Exists(d)) continue;
                var here = new List<string>();
                if (mac) here.Add(Path.Combine(d, "libonnxruntime.dylib"));
                else
                {
                    here.Add(Path.Combine(d, "libonnxruntime.so"));
                    here.Add(Path.Combine(d, "libonnxruntime.so.1"));
                    try { here.AddRange(Directory.GetFiles(d, "libonnxruntime.so.1.*").OrderByDescending(x => x, StringComparer.Ordinal)); } catch { }
                }
                foreach (var f in here) if (File.Exists(f) && !files.Contains(f)) files.Add(f);
            }
            return files;
        }

        // Load ONNX Runtime now and log its providers, or a clear error naming the files that were tried.
        public static bool Check(Action<string> log)
        {
            try
            {
                var p = OrtEnv.Instance().GetAvailableProviders();
                log("ONNX Runtime " + SafeVersion() + (loaded != null ? " from " + loaded : "") + ", providers: " + string.Join(", ", p));
                return true;
            }
            catch (Exception e)
            {
                Exception inner = e;
                while (inner.InnerException != null) inner = inner.InnerException;
                string why = (inner.Message ?? "").Split('\n')[0].Trim();   // .NET's message goes on with advice over several lines
                string files;
                lock (tried) files = OperatingSystem.IsWindows() ? "onnxruntime.dll next to the program (" + AppContext.BaseDirectory + ")" : tried.Count == 0 ?"no libonnxruntime file was found next to the program (" + AppContext.BaseDirectory + ")" : "tried " + string.Join(", ", tried);
                log("ERROR: ONNX Runtime could not be loaded, so no models can run (not even on the CPU). Files: " + files
                    + ". Error: " + why + " A build with -p:CamWallOrtNative needs libonnxruntime.so.* and its provider libraries next to the program (docs/ai.md).");
                return false;
            }
        }

        static string SafeVersion() { try { return OrtEnv.Instance().GetVersionString(); } catch { return ""; } }
    }
}
