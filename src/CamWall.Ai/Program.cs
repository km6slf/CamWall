// CamWall AI - entry point.
//
//   CamWallAI [--home <dir>] [--backend auto|memryx|onnx-cpu|onnx] [--port <n>]   run (as a service, or in a terminal)
//   CamWallAI --selftest [--selftest-out <dir>]      deterministic test of the event rules and helpers (SelfTest.cs)
//   CamWallAI --timing-test [bar | <url>] [seconds] [fps]   frame stamps against a moving-bar picture (TimingTest.cs)
//   CamWallAI --llm-metadata <kind> <url> <model>    what a language model server says about a model
//   CamWallAI --version
//   CamWallAI [--home <dir>] --pair-code    print the running service's pairing code (asks it on 127.0.0.1) and exit
//
// Home directory, first match wins: --home, CAMWALL_AI_HOME, the program's folder if config.json is there,
// else %ProgramData%\CamWallAI (Windows), /var/lib/camwall-ai (Linux), /Library/Application Support/CamWallAI.
//
// Development: CAMWALL_AI_DEVCAMS='[{"id":"t1","name":"Test","url":"lavfi:testsrc2=size=1280x720:rate=10"}]' runs the
// pipeline on local inputs without pairing (see AiServer.LoadDevCams). Never set it on a deployed install.
using System;
using System.IO;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;

namespace CamWall.Ai
{
    public static class Program
    {
        public const int DefaultPort = 8090;

        public static string VersionText
        {
            get
            {
                var a = typeof(Program).Assembly;
                foreach (var o in a.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false))
                {
                    string v = ((System.Reflection.AssemblyInformationalVersionAttribute)o).InformationalVersion;
                    int plus = v.IndexOf('+');
                    return plus > 0 ? v.Substring(0, plus) : v;
                }
                return a.GetName().Version.ToString(3);
            }
        }

        public static int Main(string[] args)
        {
            var a = new System.Collections.Generic.List<string>(args);
            OrtNative.Setup();   // before anything uses ONNX Runtime (OrtNative.cs)
            if (a.Contains("--version")) { Console.WriteLine("CamWall AI " + VersionText); return 0; }
            // diagnostics: what a model server says about a model (LlmCaps.cs): --llm-metadata <kind> <url> <model>
            int mi = a.IndexOf("--llm-metadata");
            if (mi >= 0 && mi + 3 < a.Count) { Console.WriteLine(new JsonCompat().Serialize(Narrator.Metadata(a[mi + 1], a[mi + 2], null, a[mi + 3]))); return 0; }
            if (a.Contains("--timing-test")) return TimingTest.Run(a);   // frame stamps against a moving-bar picture (TimingTest.cs)
            if (a.Contains("--selftest")) { int oi = a.IndexOf("--selftest-out"); return SelfTest.Run(oi >= 0 && oi + 1 < a.Count ? a[oi + 1] : null); }   // SelfTest.cs
            string appDir = AppContext.BaseDirectory;
            string home = ResolveHome(a, appDir);
            if (a.Contains("--pair-code")) return CamWall.PairCodeCli.Run(home, "CamWall AI", DefaultPort);
            try { Directory.CreateDirectory(home); }
            catch (Exception e) { Console.Error.WriteLine("CamWall AI: can't use " + home + " (" + e.Message + "). Use --home <folder>."); return 2; }
            int bi = a.IndexOf("--backend");
            string backend = bi >= 0 && bi + 1 < a.Count ? a[bi + 1] : Environment.GetEnvironmentVariable("CAMWALL_AI_BACKEND");
            int pi = a.IndexOf("--port");
            int port = pi >= 0 && pi + 1 < a.Count ? int.Parse(a[pi + 1]) : 0;   // 0: config.json "port", else 8090

            // one running copy per data folder (another copy elsewhere, e.g. in a container, just takes another port)
            string dataDir = Path.Combine(home, "data");
            if (!CamWall.Ports.LockData(dataDir))
            {
                Console.Error.WriteLine("CamWall AI already runs with the data folder " + dataDir + " (last on port " + CamWall.Ports.Last(dataDir, DefaultPort) + "); not starting a second copy.");
                return 4;
            }
            AiServer server;
            bool asService = OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService();
            try
            {
                server = AiServer.Create(appDir, home, port, backend);
                if (!asService) server.Load();   // as a Windows service: after the service has started (below)
            }
            catch (Exception e) { Console.Error.WriteLine("CamWall AI: could not start: " + e); return 3; }

            for (;;)
            {
                bool started = false;
                var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = new string[0], ContentRootPath = appDir });
                builder.Host.UseWindowsService(o => o.ServiceName = "CamWallAi");
                builder.Host.UseSystemd();
                builder.Logging.ClearProviders();
                builder.WebHost.ConfigureKestrel(k =>
                {
                    k.AddServerHeader = false;
                    k.AllowSynchronousIO = true;
                    k.Limits.MaxRequestBodySize = 64L * 1024 * 1024;   // model uploads
                    k.Limits.MinResponseDataRate = null;
                    k.ListenAnyIP(server.Port);
                });
                var app = builder.Build();
                app.Run(ctx => System.Threading.Tasks.Task.Factory.StartNew(
                    () =>
                    {
                        var wc = new WebContext(ctx);
                        if (!server.Ready) { Starting(ctx, server); return; }
                        if (!server.Handle(wc)) server.NotFound(wc);
                    },
                    System.Threading.CancellationToken.None, System.Threading.Tasks.TaskCreationOptions.LongRunning, System.Threading.Tasks.TaskScheduler.Default));
                app.Lifetime.ApplicationStarted.Register(() =>
                {
                    started = true;
                    if (!server.Ready && server.LoadError == null)
                        new System.Threading.Thread(() =>
                        {
                            try { server.Load(); }
                            catch (Exception e) { server.LoadError = e.Message; server.Log("could not start: " + e); }
                        }) { IsBackground = true, Name = "load" }.Start();
                });
                app.Lifetime.ApplicationStopping.Register(() => { if (started && server.Ready) server.Shutdown(); });
                try { app.Run(); }
                catch (IOException e)
                {
                    // taken after it was checked: the bind is the last test, so try the next port (not as a Windows
                    // service: its service manager connection can't be made twice, the service restarts instead)
                    if (!started && CamWall.Ports.InUse(e) && !WindowsServiceHelpers.IsWindowsService() && server.S.NextPort()) continue;
                    Console.Error.WriteLine("CamWall AI: could not start on port " + server.Port + ": " + e.Message);
                    try { server.Shutdown(); } catch { }
                    return 4;
                }
                return 0;
            }
        }

        // While the models load (as a Windows service, Load runs after the service has started): 503 with a note.
        static void Starting(Microsoft.AspNetCore.Http.HttpContext ctx, AiServer server)
        {
            ctx.Response.StatusCode = 503;
            ctx.Response.Headers["Retry-After"] = "5";
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            string text = server.LoadError == null ? "CamWall AI is starting (finding GPUs and loading its models). Try again in a few seconds."
                                                   : "CamWall AI could not start: " + server.LoadError + " (see the log in the data folder).";
            byte[] b = System.Text.Encoding.UTF8.GetBytes(text);
            ctx.Response.Body.Write(b, 0, b.Length);
        }

        static string ResolveHome(System.Collections.Generic.List<string> a, string appDir)
        {
            int i = a.IndexOf("--home");
            if (i >= 0 && i + 1 < a.Count) return Path.GetFullPath(a[i + 1]);
            string env = Environment.GetEnvironmentVariable("CAMWALL_AI_HOME");
            if (!string.IsNullOrEmpty(env)) return Path.GetFullPath(env);
            if (File.Exists(Path.Combine(appDir, "config.json"))) return appDir;
            if (OperatingSystem.IsWindows()) return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CamWallAI");
            if (OperatingSystem.IsMacOS()) return "/Library/Application Support/CamWallAI";
            return "/var/lib/camwall-ai";
        }
    }
}
