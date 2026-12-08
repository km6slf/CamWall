// CamWall AI search page: text and attribute search, find this person everywhere, face search in recordings, the audit
// log. Plain JavaScript, no libraries. Reached from the AI's pages and from the NVR (?deployment=&camera=).
"use strict";
const $ = s => document.querySelector(s);
const el = (tag, attrs, ...kids) => {
  const e = document.createElement(tag);
  for (const k in attrs || {}) {
    if (k === "class") e.className = attrs[k]; else if (k === "style") e.style.cssText = attrs[k];
    else if (k.startsWith("on")) e[k] = attrs[k]; else e.setAttribute(k, attrs[k]);
  }
  for (const c of kids) e.append(c instanceof Node ? c : document.createTextNode(c == null ? "" : String(c)));
  return e;
};
async function api(path, body) {
  const r = await fetch(path, body === undefined ? {} : { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) });
  if (r.status === 401) { showLogin(); throw new Error("signed out"); }
  return r.json();
}
const when = ms => ms ? new Date(ms).toLocaleString() : "";
const hhmm = ms => new Date(ms).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
const COLOUR_CSS = { black: "#111", white: "#fff", grey: "#888", red: "#d32f2f", orange: "#f57c00", yellow: "#fbc02d", green: "#388e3c",
  blue: "#1976d2", purple: "#7b1fa2", pink: "#e91e8c", brown: "#795548" };
const LABELS = { person: "People", car: "Cars", truck: "Trucks and vans", bicycle: "Bicycles", motorcycle: "Motorcycles" };
const BASIS = { warrant: "warrant", exigent: "exigent circumstances", court_order: "court order" };
const params = new URLSearchParams(location.search);
let meta = null, tab = "text", chips = { label: "", upper: "", lower: "", hat: null, bag: null }, profile = null, profiles = [];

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
  if (t === "face") loadProfiles();
  if (t === "audit") loadAudit();
}

async function start() {
  meta = await api("/api/search/meta" + (params.get("camera") ? "?camera=" + encodeURIComponent(params.get("camera")) : ""));
  if (!meta.ok) { $("#notReady").hidden = false; $("#notReady").textContent = meta.error; return; }
  $("#login").hidden = true; $("#app").hidden = false;
  $("#who").textContent = meta.user + (meta.role ? " (" + meta.role + ")" : "");
  $("#faceTab").hidden = !meta.canFace;
  $("#auditTab").hidden = !meta.admin;
  if (!meta.ready) { $("#notReady").hidden = false; $("#notReady").textContent = "Search is starting or unavailable: " + meta.models; }
  else if (!meta.canSearch) { $("#notReady").hidden = false; $("#notReady").textContent = "You need the view recordings permission to search."; }
  $("#limits").textContent = meta.limits;
  $("#cam").append(...meta.cameras.map(c => el("option", { value: c.id }, c.name || c.id)));
  $("#dep").append(...meta.deployments.map(d => el("option", { value: d.id }, d.name + (d.state ? " (" + d.state + ")" : ""))));
  if (params.get("camera")) $("#cam").value = params.get("camera");
  if (params.get("deployment")) $("#dep").value = params.get("deployment");
  buildChips();
  if (params.get("q")) { $("#q").value = params.get("q"); search(); }
}

// ---------------------------------------------------------------- attribute chips
function buildChips() {
  const chip = (group, value, text, colour) => {
    const c = el("span", { class: "chip" }, colour ? el("span", { class: "dot", style: "background:" + colour }) : "", text);
    c.onclick = () => { chips[group] = chips[group] === value ? (group === "hat" || group === "bag" ? null : "") : value; paintChips(); };
    c.dataset.group = group; c.dataset.value = String(value);
    return c;
  };
  $("#chipsLabel").replaceChildren(el("span", { class: "note" }, "Show "), ...Object.keys(LABELS).map(k => chip("label", k, LABELS[k])));
  $("#chipsUpper").replaceChildren(el("span", { class: "note" }, "Top / colour "), ...meta.colours.map(c => chip("upper", c, c, COLOUR_CSS[c])));
  $("#chipsLower").replaceChildren(el("span", { class: "note" }, "Trousers / skirt "), ...meta.colours.map(c => chip("lower", c, c, COLOUR_CSS[c])));
  $("#chipsMore").replaceChildren(chip("hat", true, "hat or cap"), chip("hat", false, "no hat"), chip("bag", true, "bag or backpack"), chip("bag", false, "no bag"));
  paintChips();
}
function paintChips() {
  for (const c of document.querySelectorAll(".chip")) c.classList.toggle("on", String(chips[c.dataset.group]) === c.dataset.value);
}

// ---------------------------------------------------------------- text and attribute search
$("#searchForm").onsubmit = ev => { ev.preventDefault(); search(); };
async function search() {
  const attrs = {};
  if (chips.label) attrs.label = chips.label;
  if (chips.upper) attrs.upper = chips.upper;
  if (chips.lower) attrs.lower = chips.lower;
  if (chips.hat !== null) attrs.hat = chips.hat;
  if (chips.bag !== null) attrs.bag = chips.bag;
  const body = { q: $("#q").value, attrs };
  if ($("#cam").value) body.camera = $("#cam").value;
  if ($("#dep").value) body.deployment = $("#dep").value;
  if ($("#from").value) body.from = new Date($("#from").value).getTime();
  if ($("#to").value) body.to = new Date($("#to").value).getTime();
  $("#parsed").textContent = "Searching...";
  const r = await api("/api/search", body);
  if (!r.ok) { $("#parsed").textContent = r.error; $("#results").replaceChildren(); return; }
  const p = r.parsed;
  $("#parsed").textContent = (p.notes.length ? "Understood: " + p.notes.join("; ") + ". " : "") + (p.prompt ? "Ranked by “" + p.prompt + "”. " : "") +
    r.results.length + " of " + r.tracks + " tracks (" + r.candidates + " crops in range) in " + r.tookMs + " ms.";
  $("#results").replaceChildren(...r.results.map(resultCard));
  if (!r.results.length) $("#results").append(el("p", { class: "note" }, "Nothing found. Try fewer words, another time range or camera."));
}

function resultCard(x, extra) {
  const a = x.attributes || {};
  const desc = [a.upper && (x.label === "person" ? a.upper + " top" : a.upper), a.lower && a.lower + " lower", a.hat >= 0.5 ? "hat" : "", a.bag >= 0.5 ? "bag" : ""].filter(Boolean).join(", ");
  const img = el("img", { src: x.cropUrl, loading: "lazy", alt: desc, title: "Show all crops of this track" });
  img.onclick = () => showTrack(x.track);
  const acts = el("div", { class: "acts" });
  if (x.clipUrl) acts.append(el("a", { href: x.clipUrl, target: "_blank", rel: "noopener" }, "Clip"));
  if (x.label === "person" && x.reidAllowed && !extra) acts.append(el("button", { onclick: () => everywhere(x.track) }, "Find everywhere"));
  return el("div", { class: "res" }, img,
    el("div", { class: "meta" }, el("b", {}, x.cameraName || x.camera), " · ", when(x.utc), el("br"), desc || x.label,
      el("br"), "score " + x.score.toFixed(3) + (x.crops > 1 ? " · " + x.crops + " crops" : "")),
    acts);
}

async function showTrack(id) {
  const r = await api("/api/search/track?id=" + encodeURIComponent(id));
  if (!r.ok) return;
  $("#tdTitle").textContent = (r.cameraName || r.camera) + " · " + r.label;
  const a = r.attributes || {};
  $("#tdMeta").textContent = when(r.startUtc) + " to " + when(r.endUtc) + (r.zones ? " · zones " + r.zones : "") +
    (a.upper ? " · " + a.upper + " top" : "") + (a.lower ? ", " + a.lower + " lower" : "");
  $("#tdStrip").replaceChildren(...r.crops.map(c => el("a", { href: c.clipUrl || "#", target: "_blank", rel: "noopener", title: when(c.utc) }, el("img", { src: c.url }))));
  $("#trackDlg").showModal();
}
$("#tdClose").onclick = () => $("#trackDlg").close();

// ---------------------------------------------------------------- find this person everywhere
function timeline(box, items, onPick) {
  box.replaceChildren();
  if (!items.length) { box.hidden = true; return; }
  box.hidden = false;
  const t0 = Math.min(...items.map(i => i.utc)), t1 = Math.max(...items.map(i => i.utc));
  const span = Math.max(60000, t1 - t0), pad = span * 0.04;
  const pos = t => ((t - t0 + pad) / (span + 2 * pad) * 100) + "%";
  const cams = [...new Set(items.map(i => i.camera))];
  for (const c of cams) {
    const first = items.find(i => i.camera === c);
    const lane = el("div", { class: "lane" }, el("span", { class: "name", title: first.cameraName || c }, first.cameraName || c));
    for (const i of items.filter(i => i.camera === c)) {
      const m = el("span", { class: "mark", title: when(i.utc) + " · score " + i.score.toFixed(3), style: "left:" + pos(i.utc) + (i.img ? ";background-image:url('" + i.img + "')" : "") });
      m.onclick = () => onPick(i);
      lane.append(m);
    }
    box.append(lane);
  }
  const axis = el("div", { class: "axis" });
  for (let k = 0; k <= 4; k++) { const t = t0 - pad + (span + 2 * pad) * k / 4; axis.append(el("span", { style: "left:" + (k * 25) + "%" }, hhmm(t))); }
  box.append(axis);
}

async function everywhere(track) {
  $("#everywhere").hidden = false;
  $("#evNote").textContent = "Looking...";
  $("#evGrid").replaceChildren(); $("#evTimeline").replaceChildren();
  const r = await api("/api/search/reid", { track });
  if (!r.ok) { $("#evNote").textContent = r.error; return; }
  $("#evTitle").textContent = "Find this person everywhere · " + r.deployment.name;
  $("#evNote").textContent = r.note + " Method: " + r.method + ", threshold " + r.threshold + ". " + r.sightings.length + " possible sightings among " + r.candidates + " crops (" + r.tookMs + " ms).";
  const all = [Object.assign({}, r.self, { score: 1 }), ...r.sightings];
  timeline($("#evTimeline"), all.map(s => Object.assign({}, s, { img: s.cropUrl })), s => s.clipUrl ? window.open(s.clipUrl, "_blank", "noopener") : showTrack(s.track));
  $("#evGrid").replaceChildren(...r.sightings.map(s => resultCard(s, true)));
  $("#everywhere").scrollIntoView({ behavior: "smooth" });
}
$("#evClose").onclick = () => { $("#everywhere").hidden = true; };

// ---------------------------------------------------------------- face search
let pickFaces = null, pickFile = null, pickChoice = null;
async function loadProfiles() {
  const r = await api("/api/search/face/profiles");
  if (!r.ok) { $("#profiles").replaceChildren(el("p", { class: "err" }, r.error)); return; }
  profiles = r.profiles;
  if (profile && !profiles.find(p => p.id === profile)) profile = null;
  $("#profiles").replaceChildren(...profiles.map(p => {
    const d = el("div", { class: "profile" + (p.id === profile ? " on" : "") },
      el("div", {}, el("b", {}, p.label), " · ", p.photos.length + " photo" + (p.photos.length === 1 ? "" : "s")),
      el("div", {}, ...p.photos.map((ph, i) => el("img", { src: ph.url, title: "Photo " + (i + 1) }))),
      el("div", { class: "note" }, p.purpose + " · by " + p.createdBy + " · deleted " + when(p.expiresUtc)),
      el("button", { onclick: async ev => { ev.stopPropagation(); if (!confirm("Delete this face profile and its embeddings?")) return; await api("/api/search/face/profile/delete", { profile: p.id }); loadProfiles(); } }, "Delete"));
    d.onclick = () => { profile = p.id; loadProfiles(); };
    return d;
  }));
  if (!profiles.length) $("#profiles").append(el("p", { class: "note" }, "No face profiles yet."));
  const cur = profiles.find(p => p.id === profile);
  $("#newTitle").textContent = cur ? "Add a photo to “" + cur.label + "”" : "New face profile";
  $("#newFields").hidden = !!cur; $("#pNew").hidden = !cur;
  $("#pSave").textContent = cur ? "Add the photo" : "Make the profile";
  faceDeployment();
}
$("#pNew").onclick = () => { profile = null; loadProfiles(); };

function faceDeployment() {
  const dep = meta.cameras.map(c => c.deployment).find(d => d && ($("#dep").value === "" || d.id === $("#dep").value));
  const box = $("#faceDep"), warn = $("#lawWarn");
  warn.hidden = true;
  if (!dep) { box.textContent = "No NVR deployment with these cameras right now: face search works within a deployment that has it turned on."; return; }
  box.textContent = "Deployment: " + dep.name + " · face search " + dep.faceMode + (dep.isGovernment ? " · government agency" : "") +
    " · jurisdiction " + dep.jurisdiction + (dep.faceBasis ? " · basis " + (BASIS[dep.faceBasis] || dep.faceBasis) + " " + (dep.faceRef || "") : "");
  if (dep.jurisdiction !== "washington") {
    warn.hidden = false;
    warn.textContent = dep.faceAck ? "Some states, counties and cities prohibit or restrict face recognition. Check that a search is lawful where the recordings were made."
      : "Face search is not available for this deployment: an admin must first acknowledge, in the NVR's deployment settings, that local law may prohibit face recognition.";
  }
}

$("#pPhoto").onchange = () => { pickFile = $("#pPhoto").files[0] || null; pickFaces = null; pickChoice = null; $("#facePick").hidden = true; };
const readAsDataUrl = f => new Promise((ok, no) => { const r = new FileReader(); r.onload = () => ok(r.result); r.onerror = no; r.readAsDataURL(f); });

$("#profileForm").onsubmit = async ev => {
  ev.preventDefault();
  if (!pickFile) { $("#pMsg").textContent = "Choose a photo."; return; }
  const body = { photo: await readAsDataUrl(pickFile) };
  if (pickChoice) body.face = pickChoice;
  if (profile) body.profile = profile; else { body.label = $("#pLabel").value; body.purpose = $("#pPurpose").value; const d = $("#dep").value; if (d) body.deployment = d; }
  $("#pMsg").textContent = "Checking the photo...";
  const r = await api("/api/search/face/profile", body);
  if (!r.ok) {
    $("#pMsg").textContent = r.error + (r.quality ? " (face " + r.quality.widthPx + " px, yaw " + r.quality.yawDeg + "°)" : "");
    if (r.faces) showFacePick(r.faces);
    return;
  }
  profile = r.profile.id; pickFile = null; pickChoice = null; $("#pPhoto").value = ""; $("#facePick").hidden = true;
  $("#pMsg").textContent = r.note;
  loadProfiles();
};

// several faces in a photo: click the person's face
function showFacePick(faces) {
  pickFaces = faces;
  const img = $("#pickImg"), cv = $("#pickCanvas");
  img.src = URL.createObjectURL(pickFile);
  img.onload = () => {
    $("#facePick").hidden = false;
    cv.width = img.clientWidth; cv.height = img.clientHeight;
    const g = cv.getContext("2d"); g.strokeStyle = "#ffcc00"; g.lineWidth = 2;
    for (const f of faces) g.strokeRect(f[0] * cv.width, f[1] * cv.height, f[2] * cv.width, f[3] * cv.height);
  };
  cv.onclick = e => {
    const b = cv.getBoundingClientRect(), x = (e.clientX - b.left) / b.width, y = (e.clientY - b.top) / b.height;
    const f = pickFaces.find(f => x >= f[0] && x <= f[0] + f[2] && y >= f[1] && y <= f[1] + f[3]);
    if (!f) return;
    pickChoice = f;
    $("#pMsg").textContent = "Face chosen. Press the button again.";
  };
}

$("#fMode").onchange = () => { $("#basisBox").hidden = $("#fMode").value !== "tracking"; };
$("#fGo").onclick = async () => {
  if (!profile) { $("#fMsg").textContent = "Choose or make a face profile first."; return; }
  const body = { profile, mode: $("#fMode").value };
  if ($("#dep").value) body.deployment = $("#dep").value;
  if (body.mode === "tracking") { body.basis = $("#fBasis").value; body.reference = $("#fRef").value; }
  $("#fMsg").textContent = "Searching...";
  $("#fResults").replaceChildren(); $("#fTimeline").hidden = true;
  const r = await api("/api/search/face", body);
  if (!r.ok) { $("#fMsg").textContent = r.error; return; }
  if (r.warning) { $("#lawWarn").hidden = false; $("#lawWarn").textContent = r.warning; }
  $("#fMsg").textContent = r.note + " " + r.results.length + " possible match" + (r.results.length === 1 ? "" : "es") + " at or above " + r.threshold + " (" + r.tookMs + " ms, " + r.photos + " photo" + (r.photos === 1 ? "" : "s") + ").";
  const open = async x => {
    const o = await api("/api/search/face/open", { search: r.search, track: x.track });
    if (o.ok && o.clipUrl) window.open(o.clipUrl, "_blank", "noopener"); else if (o.ok) showTrack(x.track); else alert(o.error);
  };
  if (r.mode === "tracking") timeline($("#fTimeline"), r.results.map(x => Object.assign({}, x, { img: x.faceUrl })), open);
  $("#fResults").replaceChildren(...r.results.map(x => el("div", { class: "res" },
    el("img", { src: x.faceUrl, alt: "possible match", onclick: () => open(x) }),
    el("div", { class: "meta" }, el("span", { class: "possible" }, "possible match"), " score " + x.score.toFixed(3), el("br"),
      el("b", {}, x.cameraName || x.camera), " · ", when(x.utc), el("br"), "matched photo " + x.matchedPhoto),
    el("div", { class: "acts" }, el("button", { onclick: () => open(x) }, "Open clip")))));
};

// ---------------------------------------------------------------- audit
async function loadAudit() {
  const r = await api("/api/search/audit");
  if (!r.ok) { $("#auditRows").replaceChildren(el("tr", {}, el("td", { colspan: 5 }, r.error))); return; }
  $("#auditRows").replaceChildren(...r.audit.map(a => el("tr", {}, el("td", {}, when(a.utc)), el("td", {}, a.user), el("td", {}, a.action),
    el("td", { style: "font-size:12px;word-break:break-all" }, a.detail_json), el("td", {}, a.nvr_sent ? "sent" : ""))));
}

start().catch(() => {});
