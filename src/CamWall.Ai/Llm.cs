// CamWall AI - language model servers: Strata, LM Studio, Ollama, and any OpenAI-compatible server (llama.cpp, vLLM...).
//
// Calls: every kind gets POST <url>/v1/chat/completions (OpenAI style; Ollama and LM Studio serve /v1 as well), with
// "Authorization: Bearer <key>" when an API key is set. Never through a system proxy (the guard below checks the
// address the request really goes to). Thinking models are asked not to think (chat_template_kwargs.enable_thinking
// false for llama.cpp-based servers, reasoning_effort "none" for Ollama); if a server refuses those fields (HTTP 400)
// the call is repeated without them. <think>...</think> blocks are removed from answers.
//
// Listing and capability probing, per kind (all GETs with short timeouts, nothing is loaded or pulled):
//   strata    GET /v1/models: owned_by "strata", status.value "loaded", max_model_len / context_length,
//             architecture.input_modalities contains "image" (vision). GET /health answers service "strata".
//   lmstudio  GET /api/v0/models: type llm | vlm (vision) | embeddings (left out), state loaded | not-loaded,
//             max_context_length
//   ollama    GET /api/version and /api/tags, GET /api/ps (loaded models and the context they run with: Ollama's
//             num_ctx), POST /api/show {model} per model (at most 40): capabilities contains "vision", model_info
//             "<arch>.context_length" (the model's maximum, shown only while it isn't loaded), remote_host (a cloud model)
//   openai    GET /v1/models (ids only), plus llama.cpp's GET /props when it answers (modalities.vision, n_ctx)
//   auto      tries Ollama (/api/version), then LM Studio (/api/v0/models), then /v1/models (Strata when owned_by or
//             /health say so, else a generic OpenAI-compatible server)
//
// Detection (Find): this computer's default ports - Strata 8080, LM Studio 1234, Ollama 11434 - and the same ports on
// any extra hosts the admin lists. Each host:port first gets a TCP connect (1.5 s), then the auto probe. All at once.
//
// Privacy guard (LlmPrivacy): camera event text and pictures stay on the local network unless an admin allows
// otherwise. A server counts as local when every address its host resolves to is loopback, 10.0.0.0/8 (AREDN),
// 172.16.0.0/12, 192.168.0.0/16, 169.254.0.0/16, ::1, fc00::/7 or fe80::/10, or the host name is localhost or ends in
// .local.mesh. A model counts as cloud when its server is not local, when Ollama reports a remote_host for it, or when
// its name ends in ":cloud" / "-cloud".
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CamWall.Ai
{
    public class LlmModel
    {
        public string Id, Loaded = "", CloudReason;   // Loaded: "loaded" | "not loaded" | "" (the server doesn't say)
        public bool Vision, VisionKnown, Cloud;
        public int ContextLen;

        public Dictionary<string, object> ToDict()
        {
            return new Dictionary<string, object> { { "id", Id }, { "vision", Vision }, { "visionKnown", VisionKnown }, { "contextLen", ContextLen },
                { "loaded", Loaded }, { "cloud", Cloud }, { "cloudReason", CloudReason } };
        }
    }

    public class LlmServer
    {
        public string Kind, Url, Name, Version, Error, CloudReason;
        public long LatencyMs;
        public List<LlmModel> Models = new List<LlmModel>();
        public bool Ok { get { return Error == null; } }

        public Dictionary<string, object> ToDict()
        {
            var ml = new List<object>();
            foreach (var m in Models) ml.Add(m.ToDict());
            return new Dictionary<string, object> { { "kind", Kind }, { "url", Url }, { "name", Name }, { "version", Version }, { "error", Error },
                { "cloud", CloudReason != null }, { "cloudReason", CloudReason }, { "latencyMs", LatencyMs }, { "models", ml } };
        }
    }

    public static class LlmPrivacy
    {
        // null when the URL's host is on this network (see the header), else why not.
        public static string OffNetworkReason(string url)
        {
            Uri u;
            if (!Uri.TryCreate(url ?? "", UriKind.Absolute, out u) || (u.Scheme != "http" && u.Scheme != "https")) return "not an http(s) address";
            string host = u.IdnHost.TrimEnd('.').ToLowerInvariant();
            if (host == "localhost" || host.EndsWith(".localhost") || host.EndsWith(".local.mesh")) return null;
            IPAddress ip;
            if (IPAddress.TryParse(host.Trim('[', ']'), out ip)) return IsLocal(ip) ? null : "address " + ip + " is outside the local network";
            IPAddress[] all;
            try
            {
                var t = Dns.GetHostAddressesAsync(host);
                if (!t.Wait(3000)) return "the name " + host + " did not resolve in time";
                all = t.Result;
            }
            catch (Exception) { return "the name " + host + " does not resolve"; }
            if (all.Length == 0) return "the name " + host + " does not resolve";
            foreach (var a in all) if (!IsLocal(a)) return host + " resolves to " + a + ", outside the local network";
            return null;
        }

        public static bool IsLocal(IPAddress ip)
        {
            if (ip == null) return false;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip)) return true;
            var b = ip.GetAddressBytes();
            if (ip.AddressFamily == AddressFamily.InterNetwork)
                return b[0] == 10 || (b[0] == 172 && (b[1] & 0xF0) == 16) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
                return (b[0] & 0xFE) == 0xFC || ip.IsIPv6LinkLocal;
            return false;
        }

        // Ollama marks its cloud models with remote_host; their names end in ":cloud" (or "-cloud" in the tag).
        public static string ModelCloudReason(string id, string remoteHost)
        {
            if (!string.IsNullOrEmpty(remoteHost)) return "runs on " + remoteHost;
            string n = (id ?? "").ToLowerInvariant();
            if (n.EndsWith(":cloud") || n.EndsWith("-cloud")) return "a cloud model (name ends in cloud)";
            return null;
        }
    }

    public class ChatResult
    {
        public string Text, Error, Model;
        public long LatencyMs;
        public double TokensPerSec;   // 0: not reported
        public bool TokensApprox;
        public int PromptTokens, OutputTokens;
    }

    public static class LlmClient
    {
        static readonly JsonCompat Json = new JsonCompat();
        // no proxy: the privacy guard checks the address the request really goes to
        static readonly HttpClient Http = new HttpClient(new SocketsHttpHandler {
            UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(4), PooledConnectionLifetime = TimeSpan.FromMinutes(5), AllowAutoRedirect = false })
            { Timeout = Timeout.InfiniteTimeSpan };

        public static readonly int[] DefaultPorts = { 8080, 1234, 11434 };

        // "http://host:8080/v1/" -> "http://host:8080"
        public static string BaseUrl(string url)
        {
            string u = (url ?? "").Trim().TrimEnd('/');
            if (u.Length > 0 && !u.Contains("://")) u = "http://" + u;
            if (u.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) u = u.Substring(0, u.Length - 3);
            if (u.EndsWith("/api", StringComparison.OrdinalIgnoreCase)) u = u.Substring(0, u.Length - 4);
            return u.TrimEnd('/');
        }

        static HttpRequestMessage Req(HttpMethod m, string url, string key, object body)
        {
            var r = new HttpRequestMessage(m, url);
            if (!string.IsNullOrEmpty(key)) r.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
            if (body != null) r.Content = new StringContent(Json.Serialize(body), Encoding.UTF8, "application/json");
            return r;
        }

        // GET or POST, JSON answer, or null (error set).
        static Dictionary<string, object> Call(HttpMethod m, string url, string key, object body, int timeoutMs, out int status, out string error)
        {
            status = 0; error = null;
            try
            {
                using (var cts = new CancellationTokenSource(timeoutMs))
                using (var resp = Http.SendAsync(Req(m, url, key, body), cts.Token).GetAwaiter().GetResult())
                {
                    status = (int)resp.StatusCode;
                    string text = resp.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();
                    if (!resp.IsSuccessStatusCode) { error = "HTTP " + status + ErrText(text); return null; }
                    try { return Json.Deserialize<Dictionary<string, object>>(text); }
                    catch { error = "not a JSON answer"; return null; }
                }
            }
            catch (OperationCanceledException) { error = "timed out after " + (timeoutMs / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + " s"; return null; }
            catch (Exception e) { error = (e.InnerException ?? e).Message; return null; }
        }

        static string ErrText(string body)
        {
            if (string.IsNullOrEmpty(body)) return "";
            try
            {
                var d = Json.Deserialize<Dictionary<string, object>>(body);
                object e; d.TryGetValue("error", out e);
                var ed = e as Dictionary<string, object>;
                string m = ed != null ? AddonServer.Str(ed, "message") : e as string;
                if (!string.IsNullOrEmpty(m)) return ": " + (m.Length > 200 ? m.Substring(0, 200) : m);
            }
            catch { }
            body = body.Trim();
            return ": " + (body.Length > 120 ? body.Substring(0, 120) : body);
        }

        // For the capability check (LlmCaps.cs): one JSON request, no proxy.
        public static Dictionary<string, object> Request(HttpMethod m, string url, string key, object body, int timeoutMs, out int status, out string error) { return Call(m, url, key, body, timeoutMs, out status, out error); }

        static Dictionary<string, object> Get(string url, string key, int timeoutMs) { int s; string e; return Call(HttpMethod.Get, url, key, null, timeoutMs, out s, out e); }

        static List<Dictionary<string, object>> Items(Dictionary<string, object> d, string k)
        {
            var l = new List<Dictionary<string, object>>();
            object v;
            if (d != null && d.TryGetValue(k, out v) && v is List<object>) foreach (var o in (List<object>)v) if (o is Dictionary<string, object>) l.Add((Dictionary<string, object>)o);
            return l;
        }

        static Dictionary<string, object> Obj(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) ? v as Dictionary<string, object> : null; }
        static int Int(Dictionary<string, object> d, string k) { double v; return double.TryParse(AddonServer.Str(d, k), NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? (int)Math.Min(int.MaxValue, v) : 0; }

        // ---- probing
        public static LlmServer Probe(string kind, string url, string key, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            string b = BaseUrl(url);
            LlmServer s;
            switch (kind)
            {
                case "ollama": s = ProbeOllama(b, key, timeoutMs, true); break;
                case "lmstudio": s = ProbeLmStudio(b, key, timeoutMs) ?? ProbeOpenAi(b, key, timeoutMs, "lmstudio"); break;
                case "strata": s = ProbeOpenAi(b, key, timeoutMs, "strata"); break;
                case "openai": s = ProbeOpenAi(b, key, timeoutMs, "openai"); break;
                default:
                    {
                        // a host that accepts the connection but never answers: one timeout is enough
                        int st; string err;
                        Call(HttpMethod.Get, b + "/api/version", key, null, timeoutMs, out st, out err);
                        if (err != null && err.StartsWith("timed out")) { s = new LlmServer { Kind = "openai", Name = "OpenAI-compatible server", Error = err }; break; }
                        s = ProbeOllama(b, key, timeoutMs, false) ?? ProbeLmStudio(b, key, timeoutMs) ?? ProbeOpenAi(b, key, timeoutMs, null);
                        break;
                    }
            }
            s.Url = b;
            s.LatencyMs = sw.ElapsedMilliseconds;
            s.CloudReason = LlmPrivacy.OffNetworkReason(b);
            if (s.CloudReason != null) foreach (var m in s.Models) if (!m.Cloud) { m.Cloud = true; m.CloudReason = "the server is off this network: " + s.CloudReason; }
            return s;
        }

        // Ollama: /api/version then /api/tags. null (when !must) if it isn't Ollama.
        static LlmServer ProbeOllama(string b, string key, int t, bool must)
        {
            var v = Get(b + "/api/version", key, t);
            if (v == null || AddonServer.Str(v, "version") == null) { if (!must) return null; }
            int st; string err;
            var tags = Call(HttpMethod.Get, b + "/api/tags", key, null, t, out st, out err);
            if (tags == null || !tags.ContainsKey("models")) { if (!must) return null; return new LlmServer { Kind = "ollama", Name = "Ollama", Error = err ?? "no model list (GET /api/tags)" }; }
            var s = new LlmServer { Kind = "ollama", Name = "Ollama", Version = AddonServer.Str(v, "version") };
            var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var loadedCtx = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var ps = Get(b + "/api/ps", key, t);
            foreach (var m in Items(ps, "models"))
            {
                string n = AddonServer.Str(m, "name") ?? AddonServer.Str(m, "model");
                if (n == null) continue;
                loaded.Add(n);
                int c = Int(m, "context_length"); if (c > 0) loadedCtx[n] = c;
            }
            int shown = 0;
            foreach (var m in Items(tags, "models"))
            {
                string id = AddonServer.Str(m, "name") ?? AddonServer.Str(m, "model");
                if (id == null) continue;
                var lm = new LlmModel { Id = id, Loaded = ps == null ? "" : loaded.Contains(id) ? "loaded" : "not loaded" };
                string remote = AddonServer.Str(m, "remote_host");
                if (shown++ < 40)
                {
                    var show = Call(HttpMethod.Post, b + "/api/show", key, new Dictionary<string, object> { { "model", id } }, t, out st, out err);
                    if (show != null)
                    {
                        object caps; show.TryGetValue("capabilities", out caps);
                        if (caps is List<object>)
                        {
                            lm.VisionKnown = true;
                            foreach (var c in (List<object>)caps) if (string.Equals(c as string, "vision", StringComparison.OrdinalIgnoreCase)) lm.Vision = true;
                        }
                        var mi = Obj(show, "model_info");
                        if (mi != null) foreach (var kv in mi) if (kv.Key.EndsWith(".context_length")) lm.ContextLen = Int(mi, kv.Key);
                        remote = remote ?? AddonServer.Str(show, "remote_host");
                    }
                }
                // a loaded model runs with Ollama's num_ctx, usually far below the model's maximum from /api/show
                int lc; if (loadedCtx.TryGetValue(id, out lc)) lm.ContextLen = lc;
                lm.CloudReason = LlmPrivacy.ModelCloudReason(id, remote);
                lm.Cloud = lm.CloudReason != null;
                if (lm.Cloud && lm.Loaded == "not loaded") lm.Loaded = "";
                s.Models.Add(lm);
            }
            return s;
        }

        // LM Studio's REST API: /api/v0/models with type and state. null if it isn't LM Studio.
        static LlmServer ProbeLmStudio(string b, string key, int t)
        {
            var d = Get(b + "/api/v0/models", key, t);
            var items = Items(d, "data");
            if (d == null || !d.ContainsKey("data") || (items.Count > 0 && AddonServer.Str(items[0], "type") == null)) return null;
            var s = new LlmServer { Kind = "lmstudio", Name = "LM Studio" };
            foreach (var m in items)
            {
                string type = AddonServer.Str(m, "type") ?? "llm";
                if (type == "embeddings") continue;
                string id = AddonServer.Str(m, "id");
                if (id == null) continue;
                string state = AddonServer.Str(m, "state");
                var lm = new LlmModel { Id = id, Vision = type == "vlm", VisionKnown = true, ContextLen = Int(m, "max_context_length"),
                    Loaded = state == "loaded" ? "loaded" : state == null ? "" : "not loaded" };
                lm.CloudReason = LlmPrivacy.ModelCloudReason(id, null); lm.Cloud = lm.CloudReason != null;
                s.Models.Add(lm);
            }
            return s;
        }

        // /v1/models (Strata's extra fields when present; llama.cpp's /props for a single-model server).
        static LlmServer ProbeOpenAi(string b, string key, int t, string kind)
        {
            int st; string err;
            var d = Call(HttpMethod.Get, b + "/v1/models", key, null, t, out st, out err);
            if (d == null) return new LlmServer { Kind = kind ?? "openai", Name = kind == "strata" ? "Strata" : kind == "lmstudio" ? "LM Studio" : "OpenAI-compatible server", Error = err ?? "no answer" };
            var items = Items(d, "data");
            bool strata = kind == "strata";
            foreach (var m in items) if (AddonServer.Str(m, "owned_by") == "strata") strata = true;
            if (!strata && kind == null) { var h = Get(b + "/health", key, t); if (AddonServer.Str(h, "service") == "strata") strata = true; }
            string k = kind ?? (strata ? "strata" : "openai");
            var s = new LlmServer { Kind = k, Name = k == "strata" ? "Strata" : k == "lmstudio" ? "LM Studio" : "OpenAI-compatible server (llama.cpp, vLLM...)" };
            Dictionary<string, object> props = null;
            if (k == "openai" && items.Count <= 1) props = Get(b + "/props", key, t);
            foreach (var m in items)
            {
                string id = AddonServer.Str(m, "id");
                if (id == null) continue;
                var lm = new LlmModel { Id = id };
                lm.ContextLen = Int(m, "max_model_len");
                if (lm.ContextLen == 0) lm.ContextLen = Int(m, "context_length");
                if (lm.ContextLen == 0) lm.ContextLen = Int(m, "max_context_length");
                var arch = Obj(m, "architecture");
                object mods;
                if (arch != null && arch.TryGetValue("input_modalities", out mods) && mods is List<object>)
                {
                    lm.VisionKnown = true;
                    foreach (var x in (List<object>)mods) if (string.Equals(x as string, "image", StringComparison.OrdinalIgnoreCase)) lm.Vision = true;
                }
                var status = Obj(m, "status");
                string sv = AddonServer.Str(status, "value");
                if (sv != null) lm.Loaded = sv == "loaded" ? "loaded" : "not loaded";
                if (props != null)
                {
                    var pm = Obj(props, "modalities");
                    if (pm != null && pm.ContainsKey("vision")) { lm.VisionKnown = true; lm.Vision = pm["vision"] is bool && (bool)pm["vision"]; }
                    if (lm.ContextLen == 0) lm.ContextLen = Int(Obj(props, "default_generation_settings"), "n_ctx");
                    if (lm.Loaded == "") lm.Loaded = "loaded";
                }
                lm.CloudReason = LlmPrivacy.ModelCloudReason(id, null); lm.Cloud = lm.CloudReason != null;
                s.Models.Add(lm);
            }
            return s;
        }

        // ---- detection: default ports on this computer and on the listed hosts
        public static List<LlmServer> Find(IEnumerable<string> extraHosts, int timeoutMs)
        {
            var targets = new List<string>();
            var hosts = new List<string> { "127.0.0.1" };
            foreach (var h in extraHosts ?? new string[0])
            {
                string x = (h ?? "").Trim();
                if (x.Length == 0) continue;
                if (x.Contains("://")) { Uri u; if (Uri.TryCreate(x, UriKind.Absolute, out u)) { if (!u.IsDefaultPort) { targets.Add(BaseUrl(x)); continue; } x = u.Host; } }
                else if (x.LastIndexOf(':') > 0 && x.IndexOf(':') == x.LastIndexOf(':')) { targets.Add("http://" + x); continue; }   // host:port
                if (!hosts.Contains(x)) hosts.Add(x);
            }
            foreach (var h in hosts) foreach (var p in DefaultPorts) targets.Add("http://" + (h.Contains(":") && !h.StartsWith("[") ? "[" + h + "]" : h) + ":" + p);
            var tasks = new List<Task<LlmServer>>();
            foreach (var t in targets) { string url = t; tasks.Add(Task.Run(() => FindOne(url, timeoutMs))); }
            var found = new List<LlmServer>();
            foreach (var t in tasks) { try { var s = t.Result; if (s != null) found.Add(s); } catch { } }
            return found;
        }

        static LlmServer FindOne(string url, int timeoutMs)
        {
            var u = new Uri(url);
            try
            {
                using (var c = new TcpClient())
                using (var cts = new CancellationTokenSource(timeoutMs))
                    c.ConnectAsync(u.IdnHost.Trim('[', ']'), u.Port, cts.Token).AsTask().GetAwaiter().GetResult();
            }
            catch { return null; }   // nothing listening
            var s = Probe("auto", url, null, Math.Max(timeoutMs, 3000));
            if (!s.Ok && s.Kind == "openai") s.Name = "something answers on port " + u.Port + ", but not as a model server";
            return s;
        }

        // Ollama: the context the model is loaded with now (GET /api/ps "context_length", what "ollama ps" shows), or 0
        // when it isn't loaded or this Ollama doesn't say.
        public static int OllamaLoadedContext(string baseUrl, string key, string model)
        {
            try
            {
                int st; string err;
                var ps = Call(HttpMethod.Get, baseUrl + "/api/ps", key, null, 4000, out st, out err);
                foreach (var m in Items(ps, "models"))
                {
                    string n = AddonServer.Str(m, "name") ?? AddonServer.Str(m, "model");
                    if (n != null && (string.Equals(n, model, StringComparison.OrdinalIgnoreCase) || string.Equals(n, model + ":latest", StringComparison.OrdinalIgnoreCase)))
                        return Int(m, "context_length");
                }
            }
            catch { }
            return 0;
        }

        // Is the server there? GET /v1/models (lists, loads nothing).
        public static bool Ping(string url, string key, int timeoutMs, out string error)
        {
            int st;
            var d = Call(HttpMethod.Get, BaseUrl(url) + "/v1/models", key, null, timeoutMs, out st, out error);
            return d != null;
        }

        // ---- chat
        // messages: [{role, content}] where content is a string or a list of parts ({type:"text"} / {type:"image_url"}).
        public static ChatResult Chat(string kind, string url, string key, string model, List<object> messages, int maxTokens, int timeoutMs)
        {
            var body = new Dictionary<string, object> { { "model", model }, { "messages", messages }, { "max_tokens", maxTokens }, { "temperature", 0.2 }, { "stream", false } };
            // thinking off: Ollama and LM Studio honour reasoning_effort (LM Studio ignores chat_template_kwargs, and a
            // reasoning model such as Ternary Bonsai then spent the whole answer length thinking and returned nothing)
            if (kind == "ollama" || kind == "lmstudio") body["reasoning_effort"] = "none";
            else body["chat_template_kwargs"] = new Dictionary<string, object> { { "enable_thinking", false } };
            var r = ChatOnce(url, key, body, timeoutMs);
            if (r.Error != null && r.Error.StartsWith("HTTP 400"))
            {
                body.Remove("reasoning_effort"); body.Remove("chat_template_kwargs");
                var r2 = ChatOnce(url, key, body, timeoutMs);
                r2.LatencyMs += r.LatencyMs;
                return r2;
            }
            return r;
        }

        static ChatResult ChatOnce(string url, string key, Dictionary<string, object> body, int timeoutMs)
        {
            var res = new ChatResult { Model = AddonServer.Str(body, "model") };
            var sw = Stopwatch.StartNew();
            int st; string err;
            var d = Call(HttpMethod.Post, BaseUrl(url) + "/v1/chat/completions", key, body, timeoutMs, out st, out err);
            res.LatencyMs = sw.ElapsedMilliseconds;
            if (d == null) { res.Error = err; return res; }
            var ch = Items(d, "choices");
            var msg = ch.Count > 0 ? Obj(ch[0], "message") : null;
            string text = AddonServer.Str(msg, "content") ?? "";
            text = StripThinking(text).Trim();
            var usage = Obj(d, "usage");
            res.PromptTokens = Int(usage, "prompt_tokens"); res.OutputTokens = Int(usage, "completion_tokens");
            var timings = Obj(d, "timings");
            double tps;
            if (timings != null && double.TryParse(AddonServer.Str(timings, "predicted_per_second"), NumberStyles.Float, CultureInfo.InvariantCulture, out tps) && tps > 0) res.TokensPerSec = Math.Round(tps, 1);
            else if (res.OutputTokens > 0 && res.LatencyMs > 0) { res.TokensPerSec = Math.Round(res.OutputTokens * 1000.0 / res.LatencyMs, 1); res.TokensApprox = true; }
            res.Model = AddonServer.Str(d, "model") ?? res.Model;
            if (text.Length == 0)
                res.Error = ch.Count > 0 && AddonServer.Str(ch[0], "finish_reason") == "length" ? "the model used up its answer length (still thinking?)" : "the model gave an empty answer";
            else res.Text = text;
            return res;
        }

        public static string StripThinking(string s)
        {
            if (s == null) return null;
            int a;
            while ((a = s.IndexOf("<think>", StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                int e = s.IndexOf("</think>", a, StringComparison.OrdinalIgnoreCase);
                s = e < 0 ? s.Substring(0, a) : s.Substring(0, a) + s.Substring(e + 8);
            }
            return s;
        }
    }

    // A camera picture for a vision model: the analysed frame (BMP), shrunk to at most maxSide and written as PNG.
    public static class SmallPng
    {
        public static byte[] FromBmp(byte[] bmp, int maxSide)
        {
            if (bmp == null || bmp.Length < 54 || bmp[0] != 'B' || bmp[1] != 'M') return null;
            int off = BitConverter.ToInt32(bmp, 10), w = BitConverter.ToInt32(bmp, 18), h = BitConverter.ToInt32(bmp, 22), bpp = BitConverter.ToInt16(bmp, 28);
            if (bpp != 24 || w <= 0 || h == 0) return null;
            bool topDown = h < 0; h = Math.Abs(h);
            int stride = (w * 3 + 3) & ~3;
            if (off + (long)stride * h > bmp.Length) return null;
            double sc = Math.Min(1.0, (double)maxSide / Math.Max(w, h));
            int ow = Math.Max(1, (int)(w * sc)), oh = Math.Max(1, (int)(h * sc));
            var raw = new byte[(ow * 3 + 1) * oh];
            for (int y = 0; y < oh; y++)
            {
                int o = y * (ow * 3 + 1);
                raw[o++] = 0;   // filter: none
                int y0 = (int)((long)y * h / oh), y1 = Math.Max(y0 + 1, (int)((long)(y + 1) * h / oh));
                for (int x = 0; x < ow; x++)
                {
                    int x0 = (int)((long)x * w / ow), x1 = Math.Max(x0 + 1, (int)((long)(x + 1) * w / ow));
                    int r = 0, g = 0, b = 0, n = 0;
                    for (int yy = y0; yy < y1; yy++)
                    {
                        int row = off + (topDown ? yy : h - 1 - yy) * stride;
                        for (int xx = x0; xx < x1; xx++) { int p = row + xx * 3; b += bmp[p]; g += bmp[p + 1]; r += bmp[p + 2]; n++; }
                    }
                    raw[o++] = (byte)(r / n); raw[o++] = (byte)(g / n); raw[o++] = (byte)(b / n);
                }
            }
            using (var ms = new MemoryStream())
            {
                ms.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, 0, 8);
                var ihdr = new byte[13];
                BE(ihdr, 0, ow); BE(ihdr, 4, oh); ihdr[8] = 8; ihdr[9] = 2;   // 8-bit RGB
                Chunk(ms, "IHDR", ihdr);
                byte[] z;
                using (var zs = new MemoryStream())
                {
                    using (var zl = new ZLibStream(zs, CompressionLevel.Fastest, true)) zl.Write(raw, 0, raw.Length);
                    z = zs.ToArray();
                }
                Chunk(ms, "IDAT", z);
                Chunk(ms, "IEND", new byte[0]);
                return ms.ToArray();
            }
        }

        static void BE(byte[] a, int o, int v) { a[o] = (byte)(v >> 24); a[o + 1] = (byte)(v >> 16); a[o + 2] = (byte)(v >> 8); a[o + 3] = (byte)v; }

        static void Chunk(Stream s, string type, byte[] data)
        {
            var len = new byte[4]; BE(len, 0, data.Length); s.Write(len, 0, 4);
            var td = new byte[4 + data.Length];
            Encoding.ASCII.GetBytes(type).CopyTo(td, 0); data.CopyTo(td, 4);
            s.Write(td, 0, td.Length);
            var crc = new byte[4]; BE(crc, 0, (int)Crc(td)); s.Write(crc, 0, 4);
        }

        static uint[] table;
        static uint Crc(byte[] d)
        {
            if (table == null)
            {
                var t = new uint[256];
                for (uint n = 0; n < 256; n++) { uint c = n; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; t[n] = c; }
                table = t;
            }
            uint x = 0xFFFFFFFFu;
            foreach (var b in d) x = table[(x ^ b) & 0xFF] ^ (x >> 8);
            return x ^ 0xFFFFFFFFu;
        }
    }
}
