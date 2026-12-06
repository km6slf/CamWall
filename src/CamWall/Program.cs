// CamWall - entry point.
//
//   CamWall [--home <dir>] [--open-browser]        run (as a service, or in a terminal)
//   CamWall --reset-admin <name>                      create or reset an admin account (asks for the password)
//   CamWall --version
//
// Home directory (config.json + data/), first match wins:
//   --home <dir>, CAMWALL_HOME environment variable,
//   the program's own folder if a config.json is there ("portable" copy),
//   Windows %ProgramData%\CamWall, Linux /var/lib/camwall, macOS /Library/Application Support/CamWall.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CamWall
{
    public static class Program
    {
        public static int Main(string[] args)
        {
            var a = new List<string>(args);
            if (a.Contains("--version")) { Console.WriteLine("CamWall " + Server.Version); return 0; }
            string appDir = AppContext.BaseDirectory;
            string home = ResolveHome(a, appDir);
            try { Directory.CreateDirectory(home); }
            catch (Exception e) { Console.Error.WriteLine("CamWall: can't use " + home + " (" + e.Message + "). Use --home <folder>."); return 2; }
            string cfg = Path.Combine(home, "config.json");
            if (!File.Exists(cfg))
            {
                string example = Path.Combine(appDir, "config.example.json");
                if (File.Exists(example)) File.Copy(example, cfg);
                else File.WriteAllText(cfg, "{}");
            }

            int ri = a.IndexOf("--reset-admin");
            if (ri >= 0) return ResetAdmin(appDir, home, ri + 1 < a.Count ? a[ri + 1] : null);

            Server.Start(appDir, home);
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = new string[0], ContentRootPath = appDir });
            builder.Host.UseWindowsService(o => o.ServiceName = "CamWall");
            builder.Host.UseSystemd();
            builder.Logging.ClearProviders();   // CamWall keeps its own log in data/camwall.log
            builder.WebHost.ConfigureKestrel(k =>
            {
                k.AddServerHeader = false;
                k.AllowSynchronousIO = true;          // the handlers write responses with plain blocking calls
                k.Limits.MaxRequestBodySize = 1024 * 1024;
                k.Limits.MinResponseDataRate = null;  // long-lived camera feeds can be slow on radio links
                if (Server.ListenAll) k.ListenAnyIP(Server.Port);   // IPv4 and IPv6
                else k.ListenLocalhost(Server.Port);
            });
            var app = builder.Build();
            app.Run(ctx => Server.HandleRequest(ctx));
            app.Lifetime.ApplicationStopping.Register(Server.Stop);
            if (a.Contains("--open-browser") && Environment.UserInteractive)
                app.Lifetime.ApplicationStarted.Register(() => OpenBrowser(Server.BrowserUrl));
            try { app.Run(); }
            catch (IOException e)
            {
                Server.Log("could not start the web server on port " + Server.Port + ": " + e.Message +
                           (e.Message.Contains("in use") ? " (another program, or another CamWall, uses this port)" : ""));
                if (a.Contains("--open-browser")) OpenBrowser(Server.BrowserUrl);   // probably CamWall is already running
                return 4;
            }
            return 0;
        }

        static string ResolveHome(List<string> a, string appDir)
        {
            int i = a.IndexOf("--home");
            if (i >= 0 && i + 1 < a.Count) return Path.GetFullPath(a[i + 1]);
            string env = Environment.GetEnvironmentVariable("CAMWALL_HOME");
            if (!string.IsNullOrEmpty(env)) return Path.GetFullPath(env);
            if (File.Exists(Path.Combine(appDir, "config.json"))) return appDir;   // portable
            if (OperatingSystem.IsWindows()) return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CamWall");
            if (OperatingSystem.IsMacOS()) return "/Library/Application Support/CamWall";
            return "/var/lib/camwall";
        }

        static void OpenBrowser(string url)
        {
            try
            {
                if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                else if (OperatingSystem.IsMacOS()) Process.Start("open", url);
                else Process.Start("xdg-open", url);
            }
            catch { }
        }

        static int ResetAdmin(string appDir, string home, string name)
        {
            if (string.IsNullOrEmpty(name)) { Console.Error.WriteLine("usage: CamWall --reset-admin <name>"); return 2; }
            Console.Write("New password for '" + name + "' (at least 6 characters): ");
            string pw = ReadSecret();
            Console.Write("Repeat it: ");
            if (ReadSecret() != pw) { Console.Error.WriteLine("The passwords don't match; nothing changed."); return 1; }
            string err = Server.CliSetAdmin(appDir, home, name, pw);
            if (err != null) { Console.Error.WriteLine(err); return 1; }
            Console.WriteLine("Admin account '" + name + "' saved. Restart CamWall if it is running.");
            return 0;
        }

        static string ReadSecret()
        {
            if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
            var s = new System.Text.StringBuilder();
            for (;;)
            {
                var k = Console.ReadKey(true);
                if (k.Key == ConsoleKey.Enter) { Console.WriteLine(); return s.ToString(); }
                if (k.Key == ConsoleKey.Backspace) { if (s.Length > 0) s.Length--; }
                else if (k.KeyChar != '\0') s.Append(k.KeyChar);
            }
        }
    }
}
