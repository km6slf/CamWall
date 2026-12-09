// CamWall Core - "--pair-code" for the add-ons: print the pairing code of the running add-on and exit.
//
// The code lives only in the running service (a pairing window of 5 minutes, see PairingCallee), so this asks it
// the same way the add-on's own page does: GET http://127.0.0.1:<port>/api/pair/code, which answers only on
// loopback. The port is the one the service last ran on (data/ports.json, newest first), then config.json "port",
// then the default and its fallbacks. Useful headless: docker exec <container> /opt/camwall-nvr/CamWallNVR --pair-code
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;

namespace CamWall
{
    public static class PairCodeCli
    {
        public static int Run(string home, string product, int defaultPort)
        {
            var json = new JsonCompat();
            var ports = new List<int>();
            try
            {
                string f = Path.Combine(home, "data", "ports.json");
                if (File.Exists(f))
                {
                    var d = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(f));
                    object v; if (d != null && d.TryGetValue("ports", out v)) ports.AddRange(Ports.IntList(v));
                }
            }
            catch { }
            try
            {
                string f = Path.Combine(home, "config.json");
                if (File.Exists(f))
                {
                    var d = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(f));
                    object v; int p;
                    if (d != null && d.TryGetValue("port", out v) && int.TryParse(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture), out p)) ports.Add(p);
                }
            }
            catch { }
            for (int i = 0; i <= 3; i++) ports.Add(defaultPort + 10 * i);

            var tried = new List<int>();
            foreach (int port in ports)
            {
                if (port < 1 || port > 65535 || tried.Contains(port)) continue;
                tried.Add(port);
                string st = Ports.Probe(port, "/api/status");
                if (st == null || !st.Contains("\"" + product + "\"")) continue;
                try
                {
                    using (var h = new HttpClient { Timeout = TimeSpan.FromSeconds(5) })
                    {
                        var r = h.GetAsync("http://127.0.0.1:" + port + "/api/pair/code").GetAwaiter().GetResult();
                        string body = r.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        var d = json.Deserialize<Dictionary<string, object>>(body);
                        object code;
                        if (r.IsSuccessStatusCode && d != null && d.TryGetValue("code", out code) && code != null)
                        {
                            Console.WriteLine(Convert.ToString(code));
                            Console.Error.WriteLine(product + " on port " + port + ": enter this code in CamWall (Settings > Add-ons > Pair an add-on) within 5 minutes.");
                            return 0;
                        }
                        object err; d = d ?? new Dictionary<string, object>();
                        Console.Error.WriteLine(product + " on port " + port + " didn't give a code: " + (d.TryGetValue("error", out err) ? Convert.ToString(err) : "HTTP " + (int)r.StatusCode));
                        return 3;
                    }
                }
                catch (Exception e) { Console.Error.WriteLine(product + " on port " + port + ": " + e.Message); return 3; }
            }
            Console.Error.WriteLine(product + " isn't running on this computer (nothing answered on port " + string.Join(", ", tried) +
                                    "). The pairing code comes from the running service: start it first.");
            return 3;
        }
    }
}
