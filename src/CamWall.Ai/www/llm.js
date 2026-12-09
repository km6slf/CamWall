// CamWall AI pages: the "Language model" tab (admins) and the AI summaries on the Status tab. Plain JavaScript, no
// libraries; uses $, el and api from app.js. Server side: Narrator.cs (settings, descriptions, summaries), Llm.cs.
"use strict";
(() => {
  const KINDS = { strata: "Strata", lmstudio: "LM Studio", ollama: "Ollama", openai: "OpenAI-compatible (llama.cpp, vLLM...)" };
  const sec = $("#tab-llm");
  let cfg = null, found = null, opened = false, busy = false;

  const tags = m => [
    m.cloud ? el("span", { class: "tag cloud", title: m.cloudReason || "" }, "CLOUD") : "",
    m.vision ? el("span", { class: "tag vision" }, "vision") : (m.visionKnown ? "" : el("span", { class: "tag", title: "the server doesn't say" }, "vision?")),
    m.loaded ? el("span", { class: "tag" }, m.loaded) : "",
    m.contextLen ? el("span", { class: "tag" }, Math.round(m.contextLen / 1024) + "k context") : ""].filter(x => x).flatMap(x => [x, " "]);
  const ms = v => v ? (v >= 10000 ? (v / 1000).toFixed(1) + " s" : v + " ms") : "-";
  const agoT = v => v ? ago(v) : "never";

  // ---------------------------------------------------------------- the tab
  function render() {
    const s = cfg.settings, st = cfg.status;
    const card = (k, v, sub) => el("div", { class: "card" }, el("div", { class: "k" }, k), el("div", { class: "v" }, v), el("div", { class: "s" }, sub || ""));
    const kindSel = el("select", { id: "lKind" }, ...Object.keys(KINDS).map(k => el("option", k === s.kind ? { value: k, selected: "" } : { value: k }, KINDS[k])));
    const modelSel = el("select", { id: "lModel" });
    const models = (cfg.models || []).map(r => ({ id: r.model, vision: !!r.vision, visionKnown: !!r.vision_known, loaded: r.loaded, contextLen: r.context_len, cloud: !!r.cloud, cloudReason: r.cloud_reason }));
    fillModels(modelSel, models, s.model);
    const chk = (id, on, label, title) => el("label", title ? { title } : {}, el("input", on ? { type: "checkbox", id, checked: "" } : { type: "checkbox", id }), " " + label);
    const minutes = el("select", { id: "lMinutes" }, ...s.summaryChoices.map(m => el("option", m === s.summaryMinutes ? { value: m, selected: "" } : { value: m }, m + " minutes")));
    sec.replaceChildren(
      el("div", { class: "cards" },
        card("Server", st.configured ? KINDS[st.kind] || st.kind : "not set", st.url || "choose one below"),
        card("Model", st.model || "-", st.configured ? (st.vision ? "vision" : "text only") + (st.cloud ? " · CLOUD" : "") : ""),
        card("Reachable", st.reachable === true ? "yes" : st.reachable === false ? "no" : "-", st.reachError || (st.reachCheckedUtc ? "checked " + agoT(st.reachCheckedUtc) : "")),
        card("Last call", ms(st.lastLatencyMs), st.lastCallUtc ? agoT(st.lastCallUtc) + (st.tokensPerSec ? " · " + st.tokensPerSec + " tokens/s" + (st.tokensApprox ? " (approx.)" : "") : "") : ""),
        card("Descriptions", st.described + " written", "queue " + st.queue + " · " + st.fallbacks + " kept the rule text" + (st.refused ? " · " + st.refused + " refused" : "")),
        card("Summaries", s.summaries ? "every " + s.summaryMinutes + " min" : "off", st.nextSummaryUtc ? "next at " + time(st.nextSummaryUtc) : "")),
      el("p", { class: "hint" }, "There is no standard model: choose the model for each deployment to suit the computer it runs on, and run Test before every deployment."),
      st.slowSummary ? el("p", { class: "warnbox" }, "The last periodic summary took more than half its period (" + s.summaryMinutes + " min). Choose a longer period or a faster model.") : "",
      st.refusing ? el("p", { class: "warnbox" }, "This model sends data off this network (" + st.cloudReason + "). It is refused: nothing is sent to it unless you allow cloud models below.") : "",
      st.lastError ? el("p", { class: "err" }, "Last error " + agoT(st.lastErrorUtc) + ": " + st.lastError) : "",

      el("h2", {}, "Find a model server"),
      el("p", { class: "hint" }, "Looks for Strata (port 8080), LM Studio (1234) and Ollama (11434) on this computer and on the computers listed here (names or addresses, e.g. another computer on the mesh)."),
      el("div", { class: "row" }, el("label", {}, "Other computers ", el("input", { id: "lHosts", size: 40, value: (s.hosts || []).join(", "), placeholder: "e.g. 10.54.12.7, kn6xyz-laptop.local.mesh" })),
        el("button", { onclick: find }, "Find"), el("span", { id: "lFindMsg", class: "hint" })),
      el("div", { id: "lFound" }),

      el("h2", {}, "Server and model"),
      el("div", { class: "row" }, el("label", {}, "Kind ", kindSel), el("label", {}, "Address ", el("input", { id: "lUrl", size: 34, value: s.url || "", placeholder: "http://127.0.0.1:8080" })),
        el("button", { onclick: probe }, "List models")),
      el("div", { class: "row" }, el("label", {}, "Model ", modelSel), el("label", {}, "or type ", el("input", { id: "lModelText", size: 26, placeholder: "model name" })),
        el("label", {}, "API key ", el("input", { id: "lKey", type: "password", size: 18, autocomplete: "off", placeholder: s.hasKey ? "stored (encrypted)" : "none" })),
        s.hasKey ? chk("lClearKey", false, "remove the key") : ""),
      el("div", { id: "lProbeMsg", class: "hint" }),

      el("h2", {}, "Use"),
      el("div", { class: "row" }, chk("lDescribe", s.describe, "Describe Medium and High events", "a short description from the event's facts, shown in CamWall and the NVR instead of the rule text")),
      el("div", { class: "row" }, chk("lPictures", s.sendPictures, "Send pictures of the event to the model (vision models only; privacy masks are blacked out)")),
      el("div", { class: "row" }, chk("lCheck", s.doubleCheck, "Double-check High alerts", "asks the model a yes/no question about the event pictures (e.g. \"Is there physical aggression?\"); the answer is shown beside the alert and never hides it"),
        chk("lBoxes", s.drawBoxes, "Number the people and vehicles in the pictures", "thin numbered boxes that match the description's objects")),
      el("div", { class: "row" }, chk("lSummaries", s.summaries, "Write a summary every"), minutes,
        chk("lToWall", s.summaryToWall, "also list it in CamWall's Alerts", "as a Low, logged-only event under the period's busiest camera")),
      el("div", { class: "row" }, chk("lCloud", s.allowCloud, "Allow models that send data off this network")),
      el("p", { class: "hint" }, "Off by default: camera event text and pictures stay on this network (this computer, 10.x mesh, 172.16-31.x, 192.168.x, 169.254.x, fc00::/7, *.local.mesh). " +
        "Allowing it sends them to an outside service, such as Ollama's cloud models; every such call is logged."),
      el("div", { class: "row" }, el("button", { class: "primary", onclick: save }, "Save"), el("button", { onclick: test }, "Test"), el("span", { id: "lMsg" })),

      el("h2", {}, "What this model accepts"),
      capsBox(st.caps),

      el("h2", {}, "Recent summaries"),
      el("div", { class: "row" }, el("button", { onclick: summarizeNow }, "Summarise the last " + s.summaryMinutes + " minutes now"), el("span", { id: "lSumMsg", class: "hint" })),
      el("ul", { class: "events" }, ...(cfg.recent.length ? cfg.recent.map(summaryLine) : [el("li", { class: "muted" }, "None yet.")])));
    $("#lCloud").onchange = ev => { if (ev.target.checked && !confirm("Allow models that send camera event text (and pictures, if turned on) off this network?\n\nOnly do this if your deployment allows it. Every use is logged.")) ev.target.checked = false; };
    modelSel.onchange = () => { $("#lModelText").value = ""; };
    if (found) showFound();
  }

  function fillModels(sel, models, cur) {
    const opts = models.map(m => el("option", m.id === cur ? { value: m.id, selected: "" } : { value: m.id }, m.id + (m.cloud ? "  [CLOUD]" : "") + (m.vision ? "  [vision]" : "") + (m.loaded ? "  (" + m.loaded + ")" : "")));
    if (cur && !models.some(m => m.id === cur)) opts.unshift(el("option", { value: cur, selected: "" }, cur));
    sel.replaceChildren(...(opts.length ? opts : [el("option", { value: "" }, "(list the models first)")]));
  }

  const summaryLine = x => el("li", {}, el("strong", {}, time(x.start_utc) + " - " + time(x.end_utc)), " ", el("span", { class: "hint" }, x.model ? x.model + (x.latency_ms ? ", " + ms(x.latency_ms) : "") : "facts only"),
    el("div", {}, ...(typeof citeLinks === "function" ? citeLinks(x.text || "", []) : [x.text])));   // event ids as links (behaviour.js)

  function showFound() {
    const box = $("#lFound");
    if (!box) return;
    if (!found.length) { box.replaceChildren(el("p", { class: "muted" }, "No model server answered.")); return; }
    box.replaceChildren(el("table", {}, el("thead", {}, el("tr", {}, el("th", {}, "Server"), el("th", {}, "Address"), el("th", {}, "Model"), el("th", {}, ""), el("th", {}, ""))),
      el("tbody", {}, ...found.flatMap(sv => sv.error || !sv.models.length
        ? [el("tr", {}, el("td", {}, sv.name + (sv.version ? " " + sv.version : "")), el("td", {}, sv.url, ...(sv.cloud ? [" ", el("span", { class: "tag cloud", title: sv.cloudReason }, "CLOUD")] : [])), el("td", { class: "muted" }, sv.error || "no models"), el("td", {}), el("td", {}))]
        : sv.models.map(m => el("tr", {}, el("td", {}, sv.name + (sv.version ? " " + sv.version : "")), el("td", {}, sv.url), el("td", {}, m.id), el("td", {}, ...tags(m)),
            el("td", {}, el("button", { onclick: () => use(sv, m) }, "Use this"))))))));
  }

  // ---------------------------------------------------------------- actions
  async function load() { cfg = await api("/api/llm"); if (cfg.ok) render(); }

  async function find() {
    if (busy) return; busy = true;
    $("#lFindMsg").textContent = "Looking...";
    try {
      const hosts = $("#lHosts").value.split(/[\s,;]+/).filter(x => x);
      const r = await api("/api/llm/find", { hosts });
      found = r.servers || [];
      $("#lFindMsg").textContent = found.length + " server(s) answered";
      showFound();
    } finally { busy = false; }
  }

  async function probe() {
    $("#lProbeMsg").textContent = "Asking the server...";
    const r = await api("/api/llm/probe", { kind: $("#lKind").value, url: $("#lUrl").value, apiKey: $("#lKey").value || undefined });
    if (!r.ok) { $("#lProbeMsg").textContent = r.error; return; }
    const sv = r.server;
    if (sv.error) { $("#lProbeMsg").textContent = "No model list: " + sv.error; return; }
    fillModels($("#lModel"), sv.models, $("#lModel").value || cfg.settings.model);
    $("#lProbeMsg").textContent = sv.name + (sv.version ? " " + sv.version : "") + ": " + sv.models.length + " model(s), " + ms(sv.latencyMs) + (sv.cloud ? ". This server is off this network: " + sv.cloudReason : "");
  }

  function form() {
    const b = {
      kind: $("#lKind").value, url: $("#lUrl").value.trim(), model: ($("#lModelText").value.trim() || $("#lModel").value || ""),
      describe: $("#lDescribe").checked, sendPictures: $("#lPictures").checked, summaries: $("#lSummaries").checked, summaryMinutes: +$("#lMinutes").value,
      summaryToWall: $("#lToWall").checked, allowCloud: $("#lCloud").checked, doubleCheck: $("#lCheck").checked, drawBoxes: $("#lBoxes").checked, hosts: $("#lHosts").value.split(/[\s,;]+/).filter(x => x) };
    if ($("#lKey").value) b.apiKey = $("#lKey").value;
    if ($("#lClearKey") && $("#lClearKey").checked) b.clearKey = true;
    return b;
  }

  async function save(extra) {
    const r = await api("/api/llm", Object.assign(form(), extra && extra.kind ? extra : {}));
    if (!r.ok) { $("#lMsg").textContent = r.error; $("#lMsg").className = "err"; return; }
    cfg = r; render();
    $("#lMsg").textContent = "Saved."; $("#lMsg").className = "ok";
    setTimeout(load, 2500);   // the server re-lists the model's capabilities in the background
  }

  async function use(sv, m) {
    if (m.cloud && !$("#lCloud").checked &&
        !confirm(m.id + " sends data off this network (" + (m.cloudReason || sv.cloudReason) + ").\n\nIt will be refused until you allow cloud models. Choose it anyway?")) return;
    await save({ kind: sv.kind, url: sv.url, model: m.id });
  }

  async function test() {
    $("#lMsg").textContent = "Calling the model, then checking pictures and video (one request at a time; can take a few minutes)..."; $("#lMsg").className = "";
    const r = await api("/api/llm/test", {});
    if (r.ok) { cfg.status = r.status; render(); }
    $("#lMsg").textContent = r.ok ? "Answered \"" + r.text + "\" in " + ms(r.latencyMs) + (r.tokensPerSec ? ", " + r.tokensPerSec + " tokens/s" : "") +
      (r.check && r.check.ok ? ". Capability check done." : r.check ? ". Capability check: " + r.check.error : "") : (r.error || "failed");
    $("#lMsg").className = r.ok ? "ok" : "err";
  }

  // capabilities from the check (LlmCaps.cs), with the admin's override
  function capsBox(c) {
    if (!c) return el("p", { class: "muted" }, "Choose a model first.");
    const yn = v => v ? "yes" : "no";
    const tierText = { video: "a short video clip", frames: "numbered pictures before, during and after", storyboard: "one storyboard picture (6 panels)", text: "text only" };
    const vSel = el("select", { id: "lOvVideo" }, ...["auto", "yes", "no"].map(v => el("option", v === c.videoOverride ? { value: v, selected: "" } : { value: v }, v === "auto" ? "as checked" : v)));
    const iSel = el("select", { id: "lOvImages" }, ...["auto", "0", "1", "2", "4", "8"].map(v => el("option", v === String(c.imagesOverride) ? { value: v, selected: "" } : { value: v }, v === "auto" ? "as checked" : v)));
    const steps = c.last && c.last.steps ? c.last.steps : [];
    return el("div", {},
      el("div", { class: "cards" },
        el("div", { class: "card" }, el("div", { class: "k" }, "Pictures"), el("div", { class: "v" }, c.vision ? "up to " + c.maxImages : "no"), el("div", { class: "s" }, "per request")),
        el("div", { class: "card" }, el("div", { class: "k" }, "Video"), el("div", { class: "v" }, yn(c.acceptsVideo)), el("div", { class: "s" }, "video_url")),
        el("div", { class: "card" }, el("div", { class: "k" }, "Context"), el("div", { class: "v" }, c.contextLen ? Math.round(c.contextLen / 1024) + "k" : "-"), el("div", { class: "s" }, "tokens")),
        el("div", { class: "card" }, el("div", { class: "k" }, "Speed"), el("div", { class: "v" }, c.avgSec ? c.avgSec + " s" : "-"), el("div", { class: "s" }, "average per request")),
        el("div", { class: "card" }, el("div", { class: "k" }, "Events get"), el("div", { class: "v" }, tierText[c.tier] || c.tier), el("div", { class: "s" }, c.checked ? "checked " + agoT(c.checkedUtc) : "not checked yet: run Test"))),
      steps.length ? el("ul", { class: "hint" }, ...steps.map(x => el("li", {}, x.probe + ": " + (x.ok ? "ok" : x.inconclusive ? "inconclusive" : x.probe === "result" ? "note" : "no") + (x.answer ? " (\"" + x.answer + "\")" : "") + (x.error ? " - " + x.error : "") + (x.note ? " - " + x.note : "")))) : "",
      el("div", { class: "row" }, el("label", {}, "Video ", vSel), el("label", {}, "Pictures per request ", iSel),
        el("button", { onclick: async () => { const r = await api("/api/llm/caps", { acceptsVideo: $("#lOvVideo").value, maxImages: $("#lOvImages").value }); $("#lCapsMsg").textContent = r.ok ? "Saved." : r.error; if (r.ok) load(); } }, "Override"),
        el("span", { id: "lCapsMsg", class: "hint" })),
      el("p", { class: "hint" }, "Override only when the check is wrong for this server (for example a server that takes video but did not show it in the test)."));
  }

  async function summarizeNow() {
    $("#lSumMsg").textContent = "Writing...";
    const r = await api("/api/llm/summarize", { minutes: cfg.settings.summaryMinutes });
    $("#lSumMsg").textContent = r.ok ? (r.note || "Done.") : r.error;
    if (r.ok && r.summary) load();
  }

  // ---------------------------------------------------------------- wiring: admins get the tab; everyone sees summaries on Status
  $("#llmTab").addEventListener("click", async () => {
    await load();
    if (!opened) { opened = true; find(); }   // detection on first open
  });
  setInterval(() => { if (tab === "llm" && cfg && !busy && document.activeElement === document.body) load(); }, 10000);

  async function summaries() {
    if (typeof me === "undefined" || !me) return;
    $("#llmTab").hidden = !me.admin;
    try {
      const r = await api("/api/llm/summaries?limit=5");
      $("#aiSummaries").hidden = !r.summaries.length;
      $("#aiSummaryList").replaceChildren(...r.summaries.map(summaryLine));
    } catch (e) { }
  }
  setTimeout(summaries, 1500);
  setInterval(summaries, 30000);
})();
