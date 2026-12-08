// CamWall AI pages: status, hardware, profiles and zones, events. Plain JavaScript, no libraries.
"use strict";
const $ = s => document.querySelector(s);
const el = (tag, attrs, ...kids) => {
  const e = document.createElement(tag);
  for (const k in attrs || {}) { if (k === "class") e.className = attrs[k]; else if (k.startsWith("on")) e[k] = attrs[k]; else e.setAttribute(k, attrs[k]); }
  for (const c of kids) e.append(c instanceof Node ? c : document.createTextNode(c == null ? "" : String(c)));
  return e;
};
async function api(path, body) {
  const r = await fetch(path, body === undefined ? {} : { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) });
  if (r.status === 401) { showLogin(); throw new Error("signed out"); }
  return r.json();
}
const time = ms => ms ? new Date(ms).toLocaleTimeString() : "";
const ago = ms => { if (!ms) return "never"; const s = Math.round((Date.now() - ms) / 1000); return s < 60 ? s + " s ago" : s < 3600 ? Math.round(s / 60) + " min ago" : Math.round(s / 3600) + " h ago"; };
const SOURCE = { nvr: "NVR relay", camwall: "CamWall relay", camera: "camera", dev: "development" };
const KIND_COLOR = { zone: "#2563eb", door: "#16a34a", outofsight: "#9333ea", line: "#e08a00" };

let me = null, catalog = [], overview = null, tab = "status";

function showLogin() { $("#login").hidden = false; $("#app").hidden = true; }
$("#loginForm").onsubmit = async ev => {
  ev.preventDefault();
  const f = new FormData(ev.target);
  const r = await fetch("/api/login", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ user: f.get("user"), password: f.get("password") }) }).then(r => r.json());
  if (!r.ok) { $("#loginMsg").textContent = r.error; return; }
  start();
};

for (const b of document.querySelectorAll("nav button")) b.onclick = () => setTab(b.dataset.tab);
function setTab(t) {
  tab = t;
  for (const b of document.querySelectorAll("nav button")) b.classList.toggle("on", b.dataset.tab === t);
  for (const s of document.querySelectorAll("main > section")) s.hidden = s.id !== "tab-" + t;
  if (t === "profiles") loadProfile();
  if (t === "events") loadEvents();
  if (t === "facewatch") loadFaceWatch();
}

async function start() {
  me = await api("/api/whoami");
  $("#login").hidden = true; $("#app").hidden = false;
  $("#who").textContent = me.user + (me.canEdit ? "" : " (view only)");
  $("#fwTab").hidden = !me.admin;
  catalog = (await api("/api/catalog")).profiles;
  $("#pProfile").replaceChildren(...catalog.map(p => el("option", { value: p.key }, p.name)));
  const q = new URLSearchParams(location.search);
  await refresh();
  if (q.get("cam")) { $("#pCam").value = q.get("cam"); setTab("profiles"); }
  setInterval(refresh, 2000);
}

// ---------------------------------------------------------------- status + hardware
async function refresh() {
  try { overview = await api("/api/overview"); } catch (e) { return; }
  const o = overview, hw = o.hardware, st = o.status, d = o.delivery;
  const card = (k, v, s) => el("div", { class: "card" }, el("div", { class: "k" }, k), el("div", { class: "v" }, v), el("div", { class: "s" }, s || ""));
  const peer = kind => o.peers.find(p => p.kind === kind);
  const cw = peer("camwall"), nvr = peer("nvr");
  $("#statusCards").replaceChildren(
    card("CamWall", cw ? cw.name : "not paired", cw ? "seen " + ago(cw.lastSeenUtc) + (d.camwallError ? " - " + d.camwallError : "") : "pair below"),
    card("NVR", nvr ? nvr.name : "none", nvr ? (d.nvrReachable ? "reachable" : "unreachable, events queued") + (d.nvrError ? " - " + d.nvrError : "") : "events kept here 24 h"),
    card("Detector", hw.backend, hw.device),
    card("Cameras", o.cameras.length, o.cameras.filter(c => c.decoder === "running").length + " decoding"),
    card("Events delivered", d.camwallSent + " / " + d.nvrSent, "to CamWall / NVR"),
    card("Version", st.version, "up " + Math.round(o.uptimeSec / 60) + " min"));
  $("#pairBox").hidden = !!cw;
  $("#camTable tbody").replaceChildren(...o.cameras.map(c => el("tr", {},
    el("td", {}, c.name), el("td", {}, profileName(c.profile) + (c.enabled ? "" : " (off)")),
    el("td", { title: c.sourceNote }, (SOURCE[c.source] || c.source || "-") + (c.switches ? " (" + c.switches + " switches)" : "")),
    el("td", { title: c.decoderError }, c.decoder + (c.decoderError && c.decoder !== "running" ? ": " + c.decoderError : "")),
    el("td", {}, c.analysedFps + " fps"), el("td", {}, c.tracks), el("td", {}, c.highOpen ? "yes" : ""))));

  $("#hwCards").replaceChildren(
    card("Backend", hw.backend, hw.device),
    card("Model", hw.model, hw.input + ", " + hw.workers + " worker(s)"),
    card("Detection", (hw.inferMs || 0) + " ms", (hw.detectFps || 0) + " frames/s now"),
    card("Capacity", "about " + (hw.camerasAt5fps || 0) + " cameras at 5 fps", (hw.capacityFps || 0) + " frames/s measured"),
    card("Queue", (hw.queueLatencyMs || 0) + " ms", "scheduler level " + (hw.schedulerLevel || 0) + (hw.schedulerLevel ? (hw.schedulerLevel === 1 ? ": quiet cameras at 1 fps" : ": detection at 2 fps") : ": full rate")),
    card("Decoding", hw.hwDecode, hw.ffmpeg),
    ...(hw.temperatureC !== undefined ? [card("MX3 temperature", hw.temperatureC + " °C", "")] : []),
    ...(hw.pose ? [hw.pose.available
      ? card("Pose", hw.pose.backend, hw.pose.device + " - " + hw.pose.msPerPerson + " ms a person, " + hw.pose.peoplePerSec + " people/s, " + hw.pose.load + "% busy" + (hw.pose.note ? " (" + hw.pose.note + ")" : ""))
      : card("Pose", "off", hw.pose.note || "")] : []));
  $("#loadTable tbody").replaceChildren(...o.cameras.map(c => el("tr", {},
    el("td", {}, c.name), el("td", { title: c.sourceNote }, SOURCE[c.source] || c.source || "-"), el("td", {}, c.size),
    el("td", {}, c.decodeFps), el("td", {}, c.targetFps + (c.quiet ? " (quiet)" : "")), el("td", {}, c.analysedFps),
    el("td", {}, c.detectMs), el("td", {}, c.load + "%"), el("td", {}, c.motion + "%"), el("td", {}, c.dropped))));
  $("#hwNotes").replaceChildren(...(hw.notes.length ? hw.notes : ["none"]).concat(hw.hwTested.length ? ["hardware decoders tested: " + hw.hwTested.join(", ")] : []).map(n => el("li", {}, n)));
  if (window.gpuPanel) gpuPanel(hw.gpus || [], hw.gpu);   // gpu.js

  // camera pickers
  for (const sel of [$("#pCam"), $("#eCam")]) {
    const keep = sel.value, first = sel.id === "eCam" ? [el("option", { value: "" }, "All")] : [];
    const ids = o.cameras.map(c => c.id).join(",");
    if (sel.dataset.ids !== ids) {
      sel.dataset.ids = ids;
      sel.replaceChildren(...first, ...o.cameras.map(c => el("option", { value: c.id }, c.name)));
      sel.value = keep || (first.length ? "" : (o.cameras[0] || {}).id || "");
      if (sel.id === "pCam" && tab === "profiles" && !keep) loadProfile();
    }
  }
  const ev = await api("/api/events?limit=8");
  $("#recentEvents").replaceChildren(...(ev.events.length ? ev.events.map(eventLine) : [el("li", { class: "muted" }, "No events in the last 24 hours.")]));
  if (tab === "events" && $("#eAuto").checked) loadEvents();
}
const profileName = k => (catalog.find(p => p.key === k) || {}).name || k || "-";
const camName = id => ((overview && overview.cameras.find(c => c.id === id)) || {}).name || id;
const sev = s => el("span", { class: "sev " + s }, s);
const aiText = e => { try { const a = e.ai_json ? JSON.parse(e.ai_json) : {}; return (a.description || "") + (a.check && a.check.answer ? (a.description ? " · " : "") + "AI double check: " + a.check.answer : ""); } catch (x) { return ""; } };   // the language model's description (llm.js)
const eventLine = e => el("li", {}, sev(e.severity), " ", time(e.start_utc), " ", el("strong", {}, e.label), " on ", camName(e.camera_id), e.zone ? " [" + e.zone + "]" : "",
  aiText(e) ? el("div", { class: "hint" }, "AI: " + aiText(e)) : "");

// ---------------------------------------------------------------- events
async function loadEvents() {
  const cam = $("#eCam").value;
  const r = await api("/api/events?limit=300" + (cam ? "&cam=" + encodeURIComponent(cam) : ""));
  $("#eventTable tbody").replaceChildren(...r.events.map(e => {
    const s = el("select", { onchange: async ev => { await api("/api/events/review", { id: e.id, state: ev.target.value }); } },
      ...["new", "reviewed", "escalated", "dismissed"].map(v => el("option", v === e.review_state ? { value: v, selected: "" } : { value: v }, v)));
    return el("tr", { "data-id": e.id }, el("td", {}, time(e.start_utc) + (e.end_utc > e.start_utc + 1000 ? " - " + time(e.end_utc) : "")), el("td", {}, camName(e.camera_id)),
      el("td", {}, e.label, aiText(e) ? el("div", { class: "hint" }, "AI: " + aiText(e)) : ""), el("td", {}, sev(e.severity)), el("td", {}, e.zone || ""), el("td", {}, e.score), el("td", {}, SOURCE[e.source] || e.source || ""), el("td", {}, s));
  }));
}
$("#eCam").onchange = loadEvents;

// ---------------------------------------------------------------- profiles and zones
let prof = null, drawing = null, liveTimer = null, live = null;
const cv = $("#draw"), ctx = cv.getContext("2d");

async function loadProfile() {
  const cam = $("#pCam").value;
  if (!cam) return;
  const r = await api("/api/profile?cam=" + encodeURIComponent(cam));
  prof = r.profile; drawing = null;
  $("#pProfile").value = prof.profile; $("#pFps").value = prof.fps; $("#pEnabled").checked = prof.enabled;
  $("#pStream").value = (prof.settings && prof.settings.detectStream) === "main" ? "main" : "sub";
  for (const i of ["#pProfile", "#pFps", "#pStream", "#pEnabled", "#pSave", "#zDraw"]) $(i).disabled = !me.canEdit;
  $("#pFace").disabled = !me.admin;
  $("#pFace").checked = !!(overview && (overview.faceWatchCameras || []).includes(cam));
  renderProfile();
  refreshSnap();
}
function refreshSnap() {
  const img = $("#snap");
  img.onload = () => { cv.width = img.naturalWidth; cv.height = img.naturalHeight; paint(); };
  img.src = "/api/snapshot?cam=" + encodeURIComponent($("#pCam").value) + "&t=" + Date.now();
}
$("#pCam").onchange = loadProfile;
$("#pProfile").onchange = () => { prof.profile = $("#pProfile").value; renderProfile(); };

function renderProfile() {
  const def = catalog.find(p => p.key === prof.profile) || catalog[0];
  $("#restroomNote").hidden = prof.profile !== "restroom_area";
  $("#alertTable tbody").replaceChildren(...def.alerts.map(a => {
    const cur = (prof.sensitivity || {})[a.key] || "normal";
    const sel = el("select", { onchange: ev => { prof.sensitivity = prof.sensitivity || {}; prof.sensitivity[a.key] = ev.target.value; } },
      ...["off", "low", "normal", "high"].map(v => el("option", v === cur ? { value: v, selected: "" } : { value: v }, v)));
    const unavailable = a.available !== undefined ? !a.available : (a.needsPose || a.notBuilt);
    sel.disabled = !me.canEdit || unavailable;
    const why = unavailable ? (a.notBuilt ? "not available yet" : "needs a pose model") : a.logOnly ? "logged only" : "";
    return el("tr", { title: a.description }, el("td", {}, a.label), el("td", {}, sev(a.severity)), el("td", {}, why ? el("span", { class: "muted" }, why) : sel));
  }));
  const s = prof.settings || (prof.settings = {});
  const field = (key, label, type, ph) => el("label", {}, label + " ", el("input", { type, value: s[key] == null ? "" : s[key], placeholder: ph || "",
    onchange: ev => { s[key] = ev.target.value === "" ? null : (type === "number" ? Number(ev.target.value) : ev.target.value); } }));
  $("#settingsBox").replaceChildren(...(prof.profile === "restroom_area" ? [
    el("div", { class: "row" }, field("emergencyMinutes", "Medical alert after (min)", "number", "20"), field("lingerMinutes", "Lingering after (min)", "number", "10")),
    el("div", { class: "row" }, field("openTime", "Open from", "time"), field("closeTime", "until", "time")),
    el("p", { class: "hint" }, "Outside the opening hours any activity raises After hours. Leave empty to turn it off.")] :
    [el("p", { class: "hint" }, "Density change compares the last 45 s with the 10-minute median, per zone (or the whole picture). It starts about 10 minutes after setup.")]));
  renderZones();
}

function renderZones() {
  $("#zoneList").replaceChildren(...prof.zones.map((z, i) => el("li", {},
    el("span", { class: "swatch", style: "background:" + KIND_COLOR[z.kind] }), (z.name || "(unnamed)") + " - " + z.kind,
    me.canEdit ? el("button", { onclick: () => { prof.zones.splice(i, 1); renderZones(); paint(); } }, "Remove") : "")));
  paint();
}

$("#zDraw").onclick = () => {
  drawing = { kind: $("#zKind").value, name: $("#zName").value || $("#zKind").selectedOptions[0].text.split(" ")[0] + " " + (prof.zones.length + 1), points: [] };
  $("#zFinish").hidden = $("#zCancel").hidden = false;
};
$("#zCancel").onclick = () => { drawing = null; $("#zFinish").hidden = $("#zCancel").hidden = true; paint(); };
$("#zFinish").onclick = finishZone;
function finishZone() {
  if (!drawing) return;
  const need = drawing.kind === "line" ? 2 : 3;
  if (drawing.points.length >= need) { if (drawing.kind === "line") drawing.points = drawing.points.slice(0, 2); prof.zones.push(drawing); }
  drawing = null; $("#zFinish").hidden = $("#zCancel").hidden = true; $("#zName").value = "";
  renderZones();
}
cv.onclick = ev => {
  if (!drawing) return;
  const r = cv.getBoundingClientRect();
  const p = { x: +((ev.clientX - r.left) / r.width).toFixed(4), y: +((ev.clientY - r.top) / r.height).toFixed(4) };
  const f = drawing.points[0];
  if (f && drawing.points.length >= 3 && Math.hypot((p.x - f.x) * r.width, (p.y - f.y) * r.height) < 10) { finishZone(); return; }
  drawing.points.push(p);
  if (drawing.kind === "line" && drawing.points.length === 2) { finishZone(); return; }
  paint();
};

function paint() {
  const W = cv.width, H = cv.height;
  ctx.clearRect(0, 0, W, H);
  if (!prof) return;
  ctx.lineWidth = Math.max(2, W / 320); ctx.font = Math.round(W / 50) + "px system-ui";
  const shape = (z, dashed) => {
    const c = KIND_COLOR[z.kind] || "#fff";
    ctx.strokeStyle = c; ctx.fillStyle = c + "33"; ctx.setLineDash(dashed ? [8, 6] : []);
    ctx.beginPath();
    z.points.forEach((p, i) => i ? ctx.lineTo(p.x * W, p.y * H) : ctx.moveTo(p.x * W, p.y * H));
    if (z.kind !== "line" && !dashed) { ctx.closePath(); ctx.fill(); }
    ctx.stroke();
    if (z.points[0]) { ctx.fillStyle = c; ctx.fillText(z.name || z.kind, z.points[0].x * W + 4, z.points[0].y * H - 4); }
  };
  prof.zones.forEach(z => shape(z, false));
  if (drawing) { shape(drawing, true); for (const p of drawing.points) { ctx.fillStyle = "#fff"; ctx.fillRect(p.x * W - 3, p.y * H - 3, 6, 6); } }
  if (live) for (const t of live.tracks) {
    const [x1, y1, x2, y2] = t.box;
    ctx.setLineDash([]); ctx.strokeStyle = t.label === "person" ? "#22d3ee" : "#facc15";
    ctx.strokeRect(x1 * W, y1 * H, (x2 - x1) * W, (y2 - y1) * H);
    ctx.fillStyle = ctx.strokeStyle; ctx.fillText(t.label + " " + t.id + (t.speed > 0.3 ? " " + t.speed + " bh/s" : ""), x1 * W, y1 * H - 3);
  }
}

// keep the picture and boxes fresh while the editor is open (not while drawing)
setInterval(async () => {
  if (tab !== "profiles" || !prof) return;
  try { live = await api("/api/live?cam=" + encodeURIComponent($("#pCam").value)); } catch (e) { return; }
  if (!drawing) refreshSnap(); else paint();
}, 1500);

$("#pSave").onclick = async () => {
  prof.profile = $("#pProfile").value; prof.fps = Number($("#pFps").value) || 5; prof.enabled = $("#pEnabled").checked;
  prof.settings = Object.assign({}, prof.settings || {}, { detectStream: $("#pStream").value });
  const r = await api("/api/profile?cam=" + encodeURIComponent($("#pCam").value), {
    profile: prof.profile, fps: prof.fps, enabled: prof.enabled, sensitivity: prof.sensitivity, settings: prof.settings, sceneText: prof.sceneText || "",
    zones: prof.zones.map(z => ({ name: z.name, kind: z.kind, points: z.points })) });
  $("#pMsg").textContent = r.ok ? "Saved." : r.error; $("#pMsg").className = r.ok ? "ok" : "err";
  if (r.ok) { prof = r.profile; renderZones(); }
};

// ---------------------------------------------------------------- pairing
// ---- web port (admins): GET/POST /api/addon/port
async function portPanel(box) {
  let r; try { r = await (await fetch('/api/addon/port')).json(); } catch (e) { return; }
  if (!r.ok) { box.innerHTML = ''; return; }
  const esc2 = s => String(s == null ? '' : s).replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' })[c]);
  box.innerHTML = '<h3>Web port</h3><p class="small">Answering on port <b>' + r.port + '</b>' + (r.configured !== r.port ? ' (set: ' + r.configured + ')' : '') + '. Usual port: ' + r.usual + '.' +
    (r.note ? '<br><span style="color:#e0a040">' + esc2(r.note) + '</span>' : '') +
    '<br>Change it if another program needs this port. CamWall and the other add-ons are told the new port when this restarts.</p>' +
    '<label>Port <input type="number" min="1" max="65535" value="' + r.configured + '" data-portin style="width:90px"></label> <button data-portsave>Save</button>' +
    (r.restartNeeded ? ' <button data-portrestart>Restart now to use port ' + r.configured + '</button>' : '') + ' <span class="small" data-portmsg></span>';
  const msg = t => box.querySelector('[data-portmsg]').textContent = t;
  box.querySelector('[data-portsave]').onclick = async () => {
    const x = await (await fetch('/api/addon/port', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ port: box.querySelector('[data-portin]').value }) })).json();
    if (!x.ok) { msg(x.error || 'Failed'); return; }
    await portPanel(box); msg('Saved. It takes effect after a restart.');
  };
  const rb = box.querySelector('[data-portrestart]');
  if (rb) rb.onclick = async () => {
    await fetch('/api/addon/port', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ restart: true }) });
    const p = r.configured;
    msg('Restarting... this page moves to port ' + p + ' when it answers.');
    const url = location.protocol + '//' + location.hostname + ':' + p + location.pathname;
    for (let i = 0; i < 40; i++) { await new Promise(z => setTimeout(z, 1500)); try { await fetch(url.replace(/\/?$/, '') + '/api/me', { mode: 'no-cors' }); location.href = url; return; } catch (e) { } }
    msg('It did not come back on port ' + p + '. If it runs as a service it restarts by itself; otherwise start it again.');
  };
}
portPanel(document.getElementById("portBox"));
$("#pairBtn").onclick = async () => {
  const r = await fetch("/api/pair/code").then(r => r.json());
  $("#pairCode").textContent = r.ok ? r.code + " (valid 5 minutes)" : r.error;
};

start().catch(() => showLogin());

// ---------------------------------------------------------------- face watch (admins): cameras and site settings
$("#pFace").onchange = async () => {
  const r = await api("/api/facewatch", { camera: $("#pCam").value, on: $("#pFace").checked });
  if (!r.ok) { alert(r.error); return; }
  overview.faceWatchCameras = r.settings.faceCameras.map(c => c.id);
};
async function loadFaceWatch(r) {
  r = r || await api("/api/facewatch");
  if (!r.ok) { $("#fwMsg").textContent = r.error || r.reason; return; }
  const s = r.settings;
  $("#fwThreshold").value = s.threshold; $("#fwGov").value = s.siteGovernment ? "yes" : "no";
  $("#fwInfo").textContent = "Default threshold " + s.defaultThreshold + " (OpenCV's published SFace threshold is 0.363; higher means fewer, surer alerts). " +
    "Government agency now: " + (s.government ? "yes" : "no") + " (" + s.governmentSource + "). Face watch cameras: " +
    (s.faceCameras.length ? s.faceCameras.map(c => c.name).join(", ") : "none") + ". Active watches: " + r.activeWatches + ". Models: " + s.models;
  $("#fwTable tbody").replaceChildren(...r.feeds.map(f => el("tr", {}, el("td", {}, f.camera), el("td", {}, (SOURCE[f.source] || f.source) + " " + f.note), el("td", {}, f.decoder),
    el("td", {}, f.size), el("td", {}, f.fps), el("td", {}, f.faces), el("td", {}, f.gateRejected), el("td", {}, f.doorSkipped), el("td", {}, f.embedded), el("td", {}, f.matches), el("td", {}, f.lastMs))));
  if (tab === "facewatch") setTimeout(() => { if (tab === "facewatch") loadFaceWatch(); }, 3000);
}
$("#fwSave").onclick = async () => {
  const r = await api("/api/facewatch", { threshold: $("#fwThreshold").value.trim(), government: $("#fwGov").value });
  $("#fwMsg").textContent = r.ok ? "Saved." : (r.error || r.reason);
  if (r.ok) loadFaceWatch(r);
};
