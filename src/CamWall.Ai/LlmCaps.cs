// CamWall AI - the language model's capability check: run when the settings are saved and from the Test button;
// results are cached per model in ai_models and an admin can override them.
//
//   Metadata   Ollama: POST /api/show (capabilities contains "vision", model_info "<arch>.context_length": the model's
//              maximum), GET /api/ps (context_length: what the loaded model runs with, Ollama's num_ctx; read again
//              after the probes, which load the model).
//              LM Studio: GET /api/v0/models (type "vlm", loaded_context_length, else max_context_length).
//              vLLM and other OpenAI-compatible servers: GET /v1/models (max_model_len); llama.cpp: GET /props
//              (modalities.vision, default_generation_settings.n_ctx) when it answers.
//              Strata: GET /v1/models (architecture.input_modalities, max_model_len) and GET /health (images, max_context).
//   Probes     one at a time, through the same privacy guard and call gate as every other call:
//              1. a 64 x 64 picture of one colour, "what colour is it?" (vision: it answered, and named the colour)
//              2. 2, 4 and 8 such pictures of different colours in one request (max images: the most that were
//                 accepted with at least half the colours named; stops at the first failure)
//              3. a 1-second MP4 of one colour as a video_url part (accepts video: it answered and named the colour;
//                 a server that ignores the part answers something else, so that counts as no)
//   Stored     ai_models: accepts_video, max_images, context_len, avg_sec (average seconds per probe request), caps_json
//              (each step), caps_utc. Override: ai_models.override_json {acceptsVideo: yes|no, maxImages: n}.
// Web API (admins): GET /api/llm/caps; POST /api/llm/caps {run: true} runs the check;
//   POST /api/llm/caps {acceptsVideo: auto|yes|no, maxImages: auto|0|1|2|4|8} sets the override.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Threading;

namespace CamWall.Ai
{
    public partial class Narrator
    {
        readonly object capsGate = new object();
        public volatile bool CapsRunning;

        static readonly string[] ColourNames = { "red", "green", "blue", "yellow", "white", "black", "purple", "orange" };
        static readonly byte[][] ColourBgr = {
            new byte[] { 0, 0, 230 }, new byte[] { 0, 180, 0 }, new byte[] { 230, 0, 0 }, new byte[] { 0, 230, 230 },
            new byte[] { 255, 255, 255 }, new byte[] { 0, 0, 0 }, new byte[] { 160, 0, 140 }, new byte[] { 0, 140, 255 } };

        static byte[] Solid(int w, int h, byte[] bgr)
        {
            var o = new byte[w * h * 3];
            for (int i = 0; i < w * h; i++) { o[i * 3] = bgr[0]; o[i * 3 + 1] = bgr[1]; o[i * 3 + 2] = bgr[2]; }
            return o;
        }

        static string PngUrl(byte[] bgr, int w, int h) { return "data:image/png;base64," + Convert.ToBase64String(SmallPng.FromBmp(Picture.Bmp(bgr, w, h), Math.Max(w, h))); }

        public Dictionary<string, object> CheckCaps()
        {
            if (!Configured) return new Dictionary<string, object> { { "ok", false }, { "error", "Choose a server and a model first." } };
            if (!Monitor.TryEnter(capsGate)) return new Dictionary<string, object> { { "ok", false }, { "error", "A capability check is already running." } };
            CapsRunning = true;
            try
            {
                string url = Url, model = Model, kind = Kind, key = Key;
                var steps = new List<object>();
                var lat = new List<long>();
                // metadata (and the model list, so the row exists)
                var sv = LlmClient.Probe(kind, url, key, 6000);
                if (sv.Ok) Db.SaveAiModels(sv.Url, sv.Kind, sv.Models);
                var meta = Metadata(kind, url, key, model);
                int ctx = 0; object cv;
                if (meta.TryGetValue("contextLen", out cv)) ctx = Convert.ToInt32(cv, CultureInfo.InvariantCulture);
                var lm = sv.Models.Find(m => m.Id == model);
                if (ctx == 0 && lm != null && kind != "ollama") ctx = lm.ContextLen;   // Ollama's list holds the maximum for a model not loaded

                // the result before this check (raw, without the override): a probe that times out or can't connect says
                // nothing about the model (a busy server), so the earlier answer is kept for it
                var row = Db.AiModel(url, model);
                bool hadCheck = row != null && row.ContainsKey("caps_utc") && row["caps_utc"] != null && Convert.ToInt64(row["caps_utc"]) > 0;
                int prevImages = hadCheck && row["max_images"] != null ? Convert.ToInt32(row["max_images"]) : 0;
                bool prevVideo = hadCheck && row["accepts_video"] != null && Convert.ToInt64(row["accepts_video"]) != 0;
                bool inconclusive = false;
                // 1. one picture
                int p1 = Probe(new List<int> { 0 }, steps, lat);
                if (p1 < 0) { inconclusive = true; p1 = prevImages > 0 ? 1 : 0; }
                bool vision = p1 > 0;
                int maxImages = vision ? 1 : 0;
                // 2. 2, 4 and 8 pictures
                if (vision && !inconclusive)
                    foreach (int n in new[] { 2, 4, 8 })
                    {
                        var idx = new List<int>(); for (int i = 0; i < n; i++) idx.Add(i);
                        int pr = Probe(idx, steps, lat);
                        if (pr < 0) { inconclusive = true; break; }
                        if (pr == 0) break;
                        maxImages = n;
                    }
                if (inconclusive && prevImages > maxImages) maxImages = prevImages;
                // the probes loaded the model: Ollama now reports the context it really runs it with
                if (kind == "ollama")
                {
                    int loadedCtx = LlmClient.OllamaLoadedContext(LlmClient.BaseUrl(url), key, model);
                    if (loadedCtx > 0) { ctx = loadedCtx; meta["contextLen"] = loadedCtx; meta["contextSource"] = "GET /api/ps (loaded)"; meta.Remove("contextNote"); }
                }
                // 3. a 1-second video
                bool video = false;
                if (vision)
                {
                    var frames = new List<MediaFrame>();
                    for (int i = 0; i < 10; i++) frames.Add(new MediaFrame { Bgr = Solid(128, 128, ColourBgr[2]), W = 128, H = 128, Utc = i * 100 });
                    var mp4 = Render.Mp4(frames, 10);
                    if (mp4 == null) steps.Add(new Dictionary<string, object> { { "probe", "video" }, { "ok", false }, { "error", "ffmpeg could not make the test clip" } });
                    else
                    {
                        var parts = new List<object> {
                            new Dictionary<string, object> { { "type", "video_url" }, { "video_url", new Dictionary<string, object> { { "url", "data:video/mp4;base64," + Convert.ToBase64String(mp4) } } } },
                            new Dictionary<string, object> { { "type", "text" }, { "text", "What colour is this video? Answer with one word." } } };
                        var r = Call(new List<object> { new Dictionary<string, object> { { "role", "user" }, { "content", parts } } }, 10, 90000, "a capability probe (video)");
                        bool seen = r.Error == null && (r.Text ?? "").ToLowerInvariant().Contains("blue");
                        if (r.Error == null) lat.Add(r.LatencyMs);
                        video = seen;
                        if (Unclear(r)) { inconclusive = true; video = prevVideo; }
                        steps.Add(new Dictionary<string, object> { { "probe", "video" }, { "ok", seen }, { "answered", r.Error == null }, { "answer", Cut(r.Text, 60) }, { "error", r.Error },
                            { "latencyMs", r.LatencyMs }, { "note", r.Error == null && !seen ? "the server answered but did not show that it saw the video" : null } });
                    }
                }
                double avg = 0; foreach (var l in lat) avg += l; avg = lat.Count > 0 ? Math.Round(avg / lat.Count / 1000.0, 2) : 0;
                if (inconclusive) steps.Add(new Dictionary<string, object> { { "probe", "result" }, { "ok", false },
                    { "note", "a probe timed out or could not connect (a busy server?): " + (hadCheck ? "kept the earlier result where it was higher" : "run Test again when the server is free") } });
                var res = new Dictionary<string, object> { { "ok", true }, { "inconclusive", inconclusive }, { "model", model }, { "url", url }, { "vision", vision }, { "acceptsVideo", video }, { "maxImages", maxImages },
                    { "contextLen", ctx }, { "avgSec", avg }, { "metadata", meta }, { "steps", steps }, { "utc", Crypto.NowMs() } };
                Db.SaveCaps(url, model, video, maxImages, ctx, avg, Json.Serialize(res));
                wantsMediaUtc = 0;
                host.Log("llm: capability check of " + model + ": vision " + (vision ? "yes" : "no") + ", up to " + maxImages + " picture(s) a request, video " + (video ? "yes" : "no") +
                         ", context " + ctx + ", " + avg.ToString(CultureInfo.InvariantCulture) + " s a request");
                return res;
            }
            catch (Exception e) { return new Dictionary<string, object> { { "ok", false }, { "error", e.Message } }; }
            finally { CapsRunning = false; Monitor.Exit(capsGate); }
        }

        // a timeout, a busy gate or no connection: says nothing about what the model accepts
        static bool Unclear(ChatResult r)
        {
            if (r.Error == null) return false;
            string e = r.Error.ToLowerInvariant();
            return e.StartsWith("timed out") || e.StartsWith("busy") || e.Contains("connect") || e.Contains("unreachable") || e.Contains("refused it");
        }

        // n pictures of the given colours in one request: 1 when accepted and at least half the colours were named,
        // 0 when refused or answered wrongly, -1 when it timed out or could not connect (inconclusive)
        int Probe(List<int> colours, List<object> steps, List<long> lat)
        {
            var parts = new List<object>();
            foreach (var c in colours) parts.Add(new Dictionary<string, object> { { "type", "image_url" }, { "image_url", new Dictionary<string, object> { { "url", PngUrl(Solid(64, 64, ColourBgr[c]), 64, 64) } } } });
            string q = colours.Count == 1 ? "What colour is this picture? Answer with one word."
                                          : "Here are " + colours.Count + " small pictures, each one a single colour. Name the colour of each picture in order, separated by commas, and nothing else.";
            parts.Add(new Dictionary<string, object> { { "type", "text" }, { "text", q } });
            var r = Call(new List<object> { new Dictionary<string, object> { { "role", "user" }, { "content", parts } } }, 12 + 6 * colours.Count, 90000, "a capability probe (" + colours.Count + " picture(s))");
            int named = 0;
            string a = (r.Text ?? "").ToLowerInvariant();
            foreach (var c in colours) if (a.Contains(ColourNames[c])) named++;
            bool ok = r.Error == null && named * 2 >= colours.Count && named > 0;
            if (r.Error == null) lat.Add(r.LatencyMs);
            steps.Add(new Dictionary<string, object> { { "probe", colours.Count + " picture(s)" }, { "ok", ok }, { "answered", r.Error == null }, { "named", named }, { "answer", Cut(r.Text, 80) },
                { "error", r.Error }, { "latencyMs", r.LatencyMs }, { "inconclusive", Unclear(r) } });
            return ok ? 1 : Unclear(r) ? -1 : 0;
        }

        // What the server says about the model, per kind (see the header).
        public static Dictionary<string, object> Metadata(string kind, string url, string key, string model)
        {
            var d = new Dictionary<string, object> { { "kind", kind } };
            string b = LlmClient.BaseUrl(url);
            int st; string err;
            try
            {
                if (kind == "ollama")
                {
                    var show = LlmClient.Request(HttpMethod.Post, b + "/api/show", key, new Dictionary<string, object> { { "model", model } }, 6000, out st, out err);
                    if (show != null)
                    {
                        object caps; show.TryGetValue("capabilities", out caps);
                        if (caps is List<object>) { d["capabilities"] = caps; d["vision"] = ((List<object>)caps).Exists(x => string.Equals(x as string, "vision", StringComparison.OrdinalIgnoreCase)); }
                        var mi = show.ContainsKey("model_info") ? show["model_info"] as Dictionary<string, object> : null;
                        if (mi != null) foreach (var kv in mi) if (kv.Key.EndsWith(".context_length")) d["maxContextLen"] = d["contextLen"] = Convert.ToInt32(kv.Value, CultureInfo.InvariantCulture);
                        d["source"] = "POST /api/show";
                    }
                    else d["error"] = err;
                    // the model's maximum is not what Ollama runs it with (its num_ctx, from OLLAMA_CONTEXT_LENGTH or the
                    // Modelfile): GET /api/ps has the loaded model's context. The /v1 API we call can't set num_ctx.
                    int loadedCtx = LlmClient.OllamaLoadedContext(b, key, model);
                    if (loadedCtx > 0) { d["contextLen"] = loadedCtx; d["contextSource"] = "GET /api/ps (loaded)"; }
                    else if (d.ContainsKey("contextLen")) { d.Remove("contextLen"); d["contextNote"] = "not loaded: Ollama chooses the context when it loads the model (OLLAMA_CONTEXT_LENGTH), not the model's maximum"; }
                }
                else if (kind == "lmstudio")
                {
                    var m = LlmClient.Request(HttpMethod.Get, b + "/api/v0/models", key, null, 6000, out st, out err);
                    object data; if (m != null && m.TryGetValue("data", out data) && data is List<object>)
                        foreach (var o in (List<object>)data)
                        {
                            var x = o as Dictionary<string, object>;
                            if (AddonServer.Str(x, "id") != model) continue;
                            d["type"] = AddonServer.Str(x, "type"); d["vision"] = AddonServer.Str(x, "type") == "vlm";
                            // the context the model is loaded with (what a request may use), else the most it can be loaded with
                            int c; if ((int.TryParse(AddonServer.Str(x, "loaded_context_length"), out c) && c > 0) || int.TryParse(AddonServer.Str(x, "max_context_length"), out c)) d["contextLen"] = c;
                            d["source"] = "GET /api/v0/models";
                        }
                    if (!d.ContainsKey("source")) d["error"] = err ?? "the model is not in /api/v0/models";
                }
                else
                {
                    var m = LlmClient.Request(HttpMethod.Get, b + "/v1/models", key, null, 6000, out st, out err);
                    object data; if (m != null && m.TryGetValue("data", out data) && data is List<object>)
                        foreach (var o in (List<object>)data)
                        {
                            var x = o as Dictionary<string, object>;
                            if (AddonServer.Str(x, "id") != model) continue;
                            int c;
                            if (int.TryParse(AddonServer.Str(x, "max_model_len"), out c) && c > 0) d["contextLen"] = c;
                            else if (int.TryParse(AddonServer.Str(x, "context_length"), out c) && c > 0) d["contextLen"] = c;
                            var arch = x.ContainsKey("architecture") ? x["architecture"] as Dictionary<string, object> : null;
                            object mods; if (arch != null && arch.TryGetValue("input_modalities", out mods) && mods is List<object>) d["vision"] = ((List<object>)mods).Exists(y => (y as string) == "image");
                            d["source"] = "GET /v1/models";
                        }
                    var props = LlmClient.Request(HttpMethod.Get, b + "/props", key, null, 4000, out st, out err);
                    if (props != null)
                    {
                        var pm = props.ContainsKey("modalities") ? props["modalities"] as Dictionary<string, object> : null;
                        if (pm != null && pm.ContainsKey("vision")) d["vision"] = pm["vision"] is bool && (bool)pm["vision"];
                        var gs = props.ContainsKey("default_generation_settings") ? props["default_generation_settings"] as Dictionary<string, object> : null;
                        int c; if (!d.ContainsKey("contextLen") && gs != null && int.TryParse(AddonServer.Str(gs, "n_ctx"), out c) && c > 0) d["contextLen"] = c;
                        d["props"] = true;
                    }
                    if (kind == "strata")
                    {
                        var h = LlmClient.Request(HttpMethod.Get, b + "/health", key, null, 4000, out st, out err);
                        if (h != null)
                        {
                            if (h.ContainsKey("images") && h["images"] is bool) d["vision"] = (bool)h["images"];
                            int c; if (!d.ContainsKey("contextLen") && int.TryParse(AddonServer.Str(h, "max_context"), out c) && c > 0) d["contextLen"] = c;
                            d["health"] = true;
                        }
                    }
                }
            }
            catch (Exception e) { d["error"] = e.Message; }
            return d;
        }

        public Dictionary<string, object> CapsDict()
        {
            var c = Caps();
            var row = Db.AiModel(Url, Model);
            object last = null;
            try { if (row != null && row.ContainsKey("caps_json") && row["caps_json"] is string cj && cj.Length > 0) last = Json.Deserialize<Dictionary<string, object>>(cj); } catch { }
            return new Dictionary<string, object> { { "model", Model }, { "vision", c.Vision }, { "acceptsVideo", c.Video }, { "maxImages", c.MaxImages }, { "contextLen", c.ContextLen },
                { "avgSec", c.AvgSec }, { "checked", c.Checked }, { "checkedUtc", c.CheckedUtc }, { "videoOverride", c.VideoOverride ?? "auto" }, { "imagesOverride", c.ImagesOverride ?? "auto" },
                { "tier", Tier(c) }, { "running", CapsRunning }, { "last", last } };
        }

        bool CapsRoute(WebContext ctx, bool post)
        {
            var S = host.S;
            if (!post) { S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "caps", CapsDict() } }); return true; }
            if (!Configured) { S.WriteJson(ctx, 400, AddonServer.Err("Choose a server and a model first.")); return true; }
            var b = S.Parse(S.ReadBody(ctx));
            if (b.ContainsKey("run"))
            {
                var r = CheckCaps();
                S.Json200(ctx, new Dictionary<string, object> { { "ok", r.ContainsKey("ok") && (bool)r["ok"] }, { "error", r.ContainsKey("error") ? r["error"] : null }, { "check", r }, { "caps", CapsDict() } });
                return true;
            }
            string v = AddonServer.Str(b, "acceptsVideo") ?? "auto", m = AddonServer.Str(b, "maxImages") ?? "auto";
            int mi;
            if (v != "auto" && v != "yes" && v != "no") { S.WriteJson(ctx, 400, AddonServer.Err("acceptsVideo: auto, yes or no")); return true; }
            if (m != "auto" && (!int.TryParse(m, out mi) || mi < 0 || mi > 16)) { S.WriteJson(ctx, 400, AddonServer.Err("maxImages: auto or 0 to 16")); return true; }
            var o = new Dictionary<string, object>();
            if (v != "auto") o["acceptsVideo"] = v;
            if (m != "auto") o["maxImages"] = m;
            Db.SetCapsOverride(Url, Model, o.Count == 0 ? null : Json.Serialize(o));
            wantsMediaUtc = 0;
            host.Log("llm: capability override for " + Model + ": video " + v + ", pictures " + m);
            S.Json200(ctx, new Dictionary<string, object> { { "ok", true }, { "caps", CapsDict() } });
            return true;
        }
    }
}
