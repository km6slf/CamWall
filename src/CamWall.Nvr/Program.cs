// CamWall NVR - entry point.
//
//   CamWallNVR [--home <dir>]         run (as a service, or in a terminal)
//   CamWallNVR --version
//   CamWallNVR [--home <dir>] --pair-code   print the running service's pairing code (asks it on 127.0.0.1) and exit
//
// Home directory, first match wins: --home, CAMWALL_NVR_HOME, the program's folder if config.json is there,
// else %ProgramData%\CamWallNVR (Windows), /var/lib/camwall-nvr (Linux), /Library/Application Support/CamWallNVR.
//
// This is the CamWall 2.2 / NVR milestone 1 skeleton: it pairs with CamWall and syncs the camera list, accounts
// and clock offsets through CamWall.Core's AddonServer. The recorder, segment index, timeline, playback, export,
// retention and deployments are built on top in Nvr.cs (see the TODO markers there).
using System;
using System.IO;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;

namespace CamWall.Nvr
{
    public static class Program
    {
        public const int DefaultPort = 8089;

        public static int Main(string[] args)
        {
            var a = new System.Collections.Generic.List<string>(args);
            if (a.Contains("--version")) { Console.WriteLine("CamWall NVR " + typeof(Program).Assembly.GetName().Version.ToString(3)); return 0; }
            string appDir = AppContext.BaseDirectory;
            string home = ResolveHome(a, appDir);
            if (a.Contains("--pair-code")) return CamWall.PairCodeCli.Run(home, "CamWall NVR", DefaultPort);
            try { Directory.CreateDirectory(home); }
            catch (Exception e) { Console.Error.WriteLine("CamWall NVR: can't use " + home + " (" + e.Message + "). Use --home <folder>."); return 2; }

            // one running copy per data folder (another copy elsewhere, e.g. in a container, just takes another port)
            string dataDir = Path.Combine(home, "data");
            if (!CamWall.Ports.LockData(dataDir))
            {
                Console.Error.WriteLine("CamWall NVR already runs with the data folder " + dataDir + " (last on port " + CamWall.Ports.Last(dataDir, DefaultPort) + "); not starting a second copy.");
                return 4;
            }
            var server = NvrServer.Create(appDir, home, DefaultPort);

            for (;;)
            {
                bool started = false;
                var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = new string[0], ContentRootPath = appDir });
                builder.Host.UseWindowsService(o => o.ServiceName = "CamWallNVR");
                builder.Host.UseSystemd();
                builder.Logging.ClearProviders();
                builder.WebHost.ConfigureKestrel(k =>
                {
                    k.AddServerHeader = false;
                    k.AllowSynchronousIO = true;
                    k.Limits.MaxRequestBodySize = 2L * 1024 * 1024 * 1024;   // SD-card imports can be large
                    k.Limits.MinResponseDataRate = null;
                    k.ListenAnyIP(server.Port);
                });
                var app = builder.Build();
                app.Run(ctx => System.Threading.Tasks.Task.Factory.StartNew(
                    () => { var wc = new WebContext(ctx); if (!server.Handle(wc)) server.NotFound(wc); },
                    System.Threading.CancellationToken.None, System.Threading.Tasks.TaskCreationOptions.LongRunning, System.Threading.Tasks.TaskScheduler.Default));
                app.Lifetime.ApplicationStarted.Register(() => started = true);
                app.Lifetime.ApplicationStopping.Register(() => { if (started) server.Shutdown(); });
                try { app.Run(); }
                catch (IOException e)
                {
                    // taken after it was checked: the bind is the last test, so try the next port (not as a Windows
                    // service: its service manager connection can't be made twice, the service restarts instead)
                    if (!started && CamWall.Ports.InUse(e) && !WindowsServiceHelpers.IsWindowsService() && server.S.NextPort()) continue;
                    Console.Error.WriteLine("CamWall NVR: could not start on port " + server.Port + ": " + e.Message);
                    try { server.Shutdown(); } catch { }
                    return 4;
                }
                return 0;
            }
        }

        static string ResolveHome(System.Collections.Generic.List<string> a, string appDir)
        {
            int i = a.IndexOf("--home");
            if (i >= 0 && i + 1 < a.Count) return Path.GetFullPath(a[i + 1]);
            string env = Environment.GetEnvironmentVariable("CAMWALL_NVR_HOME");
            if (!string.IsNullOrEmpty(env)) return Path.GetFullPath(env);
            if (File.Exists(Path.Combine(appDir, "config.json"))) return appDir;
            if (OperatingSystem.IsWindows()) return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CamWallNVR");
            if (OperatingSystem.IsMacOS()) return "/Library/Application Support/CamWallNVR";
            return "/var/lib/camwall-nvr";
        }
    }
}
