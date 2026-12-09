// CamWall - Settings > Add-ons "Start when this computer starts": whether CamWall's own service and the add-on
// services on this computer start with the computer. The installers leave it off; this shows it and changes it.
// What it reads and how it changes it (Windows: the "CamWall Startup Helper" task; Linux: sudo systemctl
// enable/disable) is in CamWall.Core/BootStart.cs.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace CamWall
{
    public static partial class Server
    {
        const string StartupHelperTask = "CamWall Startup Helper";
        static readonly object BootLock = new object();
        static Dictionary<string, object> BootCache;
        static DateTime BootCacheAt = DateTime.MinValue;

        // { available, why, services: [ { kind, product, service, on, state, canChange, note } ] }; kept 10 s (sc.exe /
        // systemctl run for each service)
        static Dictionary<string, object> BootStartInfo()
        {
            lock (BootLock)
            {
                if (BootCache != null && (DateTime.UtcNow - BootCacheAt).TotalSeconds < 10) return BootCache;
                var d = new Dictionary<string, object>();
                try
                {
                    var os = new LaunchOs();
                    string why = BootStart.Unavailable(os, HubIsService());
                    var list = new List<object>();
                    if (why == null) foreach (var e in BootStart.List(os)) list.Add(e.ToDict());
                    if (why == null && list.Count == 0) why = "CamWall's service was not found.";
                    d["available"] = why == null;
                    d["why"] = why ?? "";
                    d["services"] = list;
                }
                catch (Exception e) { d["available"] = false; d["why"] = "Could not read the services: " + e.Message; d["services"] = new List<object>(); }
                BootCache = d; BootCacheAt = DateTime.UtcNow;
                return d;
            }
        }

        // POST /api/admin/boot-start { kind: "camwall" | "nvr" | "ai", enabled: true | false }
        static string AdminBootStart(Dictionary<string, object> b, out object data)
        {
            data = null;
            string kind = S(b, "kind", "camwall");
            if (!BootStart.KnownKind(kind)) return "Unknown service.";
            if (!b.ContainsKey("enabled")) return "Say whether it should start with this computer (enabled).";
            bool on = B(b, "enabled", false);
            var os = new LaunchOs();
            string why = BootStart.Unavailable(os, HubIsService());
            if (why != null) return why;
            var e = BootStart.Query(kind, os);
            if (e == null) return BootStart.Product(kind) + " is not installed as a service on this computer.";
            if (!e.CanChange) return e.Note.Length > 0 ? e.Note : "Its startup can't be changed from here.";
            string err = null;
            if (e.On != on)
            {
                if (os.Windows) err = SetBootWindows(e, on);
                else err = BootStart.SetLinux(e, on, os);
            }
            lock (BootLock) BootCache = null;
            if (err != null) { Log("startup: " + e.Product + ": " + err); return err; }
            var now = BootStart.Query(kind, os);
            if (now != null && now.On != on)
                return "Asked to change it, but " + e.Product + " still " + (now.On ? "starts" : "doesn't start") + " with this computer.";
            Log("startup: " + e.Product + " (" + e.Service + ") " + (on ? "now starts" : "no longer starts") + " with this computer (changed in Settings)");
            data = BootStartInfo();
            return null;
        }

        // Windows: CamWall's service account may not change a service, so the Startup Helper task (SYSTEM, installed by
        // the CamWall installer) does it: it reads data/startup-request.json and writes its answer to
        // %ProgramData%\CamWall\helper\startup-result.json.
        static string SetBootWindows(BootEntry e, bool on)
        {
            string id = Guid.NewGuid().ToString("N").Substring(0, 16);
            string request = Path.Combine(DataDir, "startup-request.json");
            WriteAtomic(request, Json.Serialize(BootStart.WindowsRequest(id, e, on)));
            string result = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CamWall", "helper", "startup-result.json");
            int exit;
            RunQuiet("schtasks", "/run /tn \"" + StartupHelperTask + "\"", 15000, out exit);
            if (exit != 0)
                return "The CamWall Startup Helper isn't installed (install this version of CamWall again: its installer adds it). An administrator can also run: sc config " +
                       e.Service + " start= " + (on ? "delayed-auto" : "demand");
            for (int i = 0; i < 60; i++)
            {
                try
                {
                    if (File.Exists(result))
                    {
                        var r = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(result));
                        if (r != null && S(r, "id", "") == id)
                            return B(r, "ok", false) ? null : S(r, "error", "The Startup Helper couldn't change it.");
                    }
                }
                catch { }
                Thread.Sleep(500);
            }
            return "No answer from the CamWall Startup Helper within 30 seconds.";
        }
    }
}
