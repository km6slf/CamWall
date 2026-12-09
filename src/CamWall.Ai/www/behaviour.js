// CamWall AI pages: additions for the event profiles (settings of the newer profiles, the profile notice, new zone
// kinds, privacy masks, dragging zone corners), "Describe this scene" (the language model suggests the scene text and
// zones), and the questions box and "Summarize the last N minutes" on the Status and Events tabs. Plain JavaScript, no
// libraries; uses $, el, api, prof, cv, paint, renderProfile and friends from app.js. Server side: Assist.cs,
// NarratorSummaries.cs, Rules.cs, Masks.cs.
"use strict";
Object.assign(KIND_COLOR, { route: "#0891b2", restricted: "#dc2626", unit: "#65a30d", mask: "#000000" });

let suggested = [];          // zones the model suggested, not yet accepted
let dragging = null;         // { list, zi, pi } while a corner is being dragged

// ---------------------------------------------------------------- profile page
const baseRenderProfile = renderProfile;
renderProfile = function () {
  baseRenderProfile();
  const def = catalog.find(p => p.key === prof.profile) || catalog[0];
  const note = $("#restroomNote");
  note.textContent = def.notice || "";
  note.hidden = !def.notice;
  note.className = def.notice ? "warnbox" : "hint";
  const s = prof.settings || (prof.settings = {});
  const field = (key, label, type, ph) => el("label", {}, label + " ", el("input", { type, value: s[key] == null ? "" : s[key], placeholder: ph || "",
    onchange: ev => { s[key] = ev.target.value === "" ? null : (type === "number" ? Number(ev.target.value) : ev.target.value); } }));
  const pick = (key, label, opts) => el("label", {}, label + " ", el("select", { onchange: ev => { s[key] = ev.target.value || null; } },
    ...opts.map(([v, t]) => el("option", (s[key] || "") === v ? { value: v, selected: "" } : { value: v }, t))));
  const hint = t => el("p", { class: "hint" }, t);
  const extra = {
    parade_route: [hint("Draw the Route zone over the parade route. Crowd surge: 4 or more people stepping onto it within 5 s. Scatter and Fallen person as in Event space.")],
    race_course: [
      el("div", { class: "row" }, pick("courseDirection", "Runners go", [["", "learn it from the runners"], ["left", "left"], ["right", "right"], ["up", "up the picture"], ["down", "down the picture"]]),
        field("fallenSeconds", "Fallen runner after (s)", "number", "10")),
      hint("Draw the Route zone over the course. Wrong way: a runner going against the flow for 2 s. Crowd crossing: 3 or more people stepping onto the course within 10 s.")],
    shelter_entrance: [
      el("div", { class: "row" }, field("nightFrom", "Night from", "time"), field("nightTo", "until", "time"), field("lingerMinutes", "Lingering after (min)", "number", "10")),
      hint("Night defaults to 22:00-06:00. Draw a Zone at the entrance to watch only there.")],
    staging_parking: [
      el("div", { class: "row" }, field("openTime", "Open from", "time"), field("closeTime", "until", "time")),
      hint("People after hours: anyone on foot outside the opening hours (leave empty to turn it off). Draw Restricted zones (fire lanes, exits) for Vehicle in restricted zone.")],
    perimeter_night: [
      el("div", { class: "row" }, field("activeFrom", "Watch from", "time"), field("activeTo", "until", "time")),
      hint("Any person, or any vehicle that moves, raises a High alert. Leave the hours empty to watch all the time; draw Zones to watch only inside them.")]
  }[prof.profile];
  if (extra) $("#settingsBox").replaceChildren(...extra);
  renderScene();
};

$("#pProfile").addEventListener("change", () => {
  const def = catalog.find(p => p.key === $("#pProfile").value);
  if (def && def.notice) alert(def.name + "\n\n" + def.notice);
});

// "What's normal here" and "Describe this scene"
function renderScene() {
  let box = $("#sceneBox");
  if (!box) {
    box = el("div", { id: "sceneBox" });
    $("#pSave").before(box);
  }
  const ta = el("textarea", { id: "pScene", rows: 3, style: "width:100%", placeholder: "What's normal here (used when the language model describes events): e.g. a food court with tables; queues at the stalls at lunch." });
  ta.value = prof.sceneText || "";
  ta.disabled = !me.canEdit;
  ta.oninput = () => { prof.sceneText = ta.value; };
  box.replaceChildren(el("h3", {}, "What's normal here"), ta,
    el("div", { class: "row" }, me.canEdit ? el("button", { onclick: describeScene }, "Describe this scene") : "", el("span", { id: "sceneMsg", class: "hint" })),
    el("div", { id: "sceneSuggest" }));
  renderSuggestions(null);
}

async function describeScene() {
  $("#sceneMsg").textContent = "Sending one picture (privacy masks blacked out) to the language model...";
  let r;
  try { r = await api("/api/assist/scene?cam=" + encodeURIComponent($("#pCam").value), {}); } catch (e) { $("#sceneMsg").textContent = e.message; return; }
  if (!r.ok) { $("#sceneMsg").textContent = r.error; return; }
  $("#sceneMsg").textContent = "Answered in " + (r.latencyMs / 1000).toFixed(1) + " s by " + (r.model || "the model") + ". Nothing is saved until you accept and Save.";
  suggested = (r.zones || []).map(z => Object.assign({}, z, { suggested: true }));
  renderSuggestions(r.normal);
  paint();
}

function renderSuggestions(text) {
  const box = $("#sceneSuggest");
  if (!box) return;
  const kids = [];
  if (text) kids.push(el("div", { class: "card" }, el("div", { class: "hint" }, "Suggested description"), el("p", {}, text),
    el("button", { onclick: () => { prof.sceneText = text; $("#pScene").value = text; } }, "Use this text")));
  if (suggested.length) {
    kids.push(el("p", { class: "hint" }, "Suggested zones are dashed on the picture. Drag a corner to adjust it, then accept the ones you want."));
    kids.push(el("ul", {}, ...suggested.map((z, i) => el("li", {},
      el("span", { class: "swatch", style: "background:" + (KIND_COLOR[z.kind] || "#fff") }), z.name + " - " + z.kind + " ",
      el("button", { onclick: () => { suggested.splice(i, 1); prof.zones.push({ name: z.name, kind: z.kind, points: z.points }); renderZones(); renderSuggestions(text); } }, "Accept"),
      el("button", { onclick: () => { suggested.splice(i, 1); renderSuggestions(text); paint(); } }, "Discard")))));
  }
  box.replaceChildren(...kids);
}

// suggested zones drawn dashed over the editor; the mask kind filled solid (what the analysis sees)
const basePaint = paint;
paint = function () {
  basePaint();
  if (!prof) return;
  const W = cv.width, H = cv.height;
  for (const z of prof.zones) if (z.kind === "mask" && z.points.length >= 3) {
    ctx.setLineDash([]); ctx.fillStyle = "rgba(0,0,0,0.8)"; ctx.beginPath();
    z.points.forEach((p, i) => i ? ctx.lineTo(p.x * W, p.y * H) : ctx.moveTo(p.x * W, p.y * H)); ctx.closePath(); ctx.fill();
    ctx.fillStyle = "#fff"; ctx.fillText((z.name || "mask") + " (privacy mask)", z.points[0].x * W + 4, z.points[0].y * H + 14);
  }
  for (const z of suggested) {
    const c = KIND_COLOR[z.kind] || "#fff";
    ctx.strokeStyle = c; ctx.setLineDash([10, 6]); ctx.beginPath();
    z.points.forEach((p, i) => i ? ctx.lineTo(p.x * W, p.y * H) : ctx.moveTo(p.x * W, p.y * H)); ctx.closePath(); ctx.stroke();
    ctx.fillStyle = c; ctx.fillText(z.name + " (suggested)", z.points[0].x * W + 4, z.points[0].y * H - 4);
    for (const p of z.points) ctx.fillRect(p.x * W - 3, p.y * H - 3, 6, 6);
  }
  ctx.setLineDash([]);
};

// drag a corner of a zone (saved or suggested) when not drawing a new one
function cornerAt(ev) {
  const r = cv.getBoundingClientRect();
  for (const list of [suggested, prof ? prof.zones : []])
    for (let zi = 0; zi < list.length; zi++)
      for (let pi = 0; pi < list[zi].points.length; pi++) {
        const p = list[zi].points[pi];
        if (Math.hypot(p.x * r.width - (ev.clientX - r.left), p.y * r.height - (ev.clientY - r.top)) < 9) return { list, zi, pi };
      }
  return null;
}
cv.addEventListener("mousedown", ev => {
  if (drawing || !prof || !me.canEdit) return;
  dragging = cornerAt(ev);
  if (dragging) ev.preventDefault();
});
cv.addEventListener("mousemove", ev => {
  if (!dragging) { cv.style.cursor = !drawing && prof && cornerAt(ev) ? "move" : ""; return; }
  const r = cv.getBoundingClientRect();
  const x = Math.min(1, Math.max(0, (ev.clientX - r.left) / r.width)), y = Math.min(1, Math.max(0, (ev.clientY - r.top) / r.height));
  dragging.list[dragging.zi].points[dragging.pi] = { x: +x.toFixed(4), y: +y.toFixed(4) };
  paint();
});
window.addEventListener("mouseup", () => { if (dragging) { dragging = null; paint(); } });

// ---------------------------------------------------------------- questions and summaries (Status and Events)
function citeLinks(text, events) {
  const byId = {}; for (const e of events || []) byId[e.id] = e;
  const out = [];
  let last = 0;
  const re = /\[(ai-[A-Za-z0-9_.:-]+)\]/g;
  let m;
  while ((m = re.exec(text))) {
    out.push(text.slice(last, m.index));
    const e = byId[m[1]];
    out.push(el("a", { href: "#", class: "cite", title: e ? e.localTime + " " + e.label + " on " + e.cameraName + (e.description ? ": " + e.description : "") : m[1],
      onclick: ev => { ev.preventDefault(); showEvent(m[1], e); } }, e ? "[" + e.localTime + " " + e.label + "]" : "[event]"));
    last = re.lastIndex;
  }
  out.push(text.slice(last));
  return out;
}

async function showEvent(id, e) {
  setTab("events");              // which reloads the table itself; highlight once that is done
  await loadEvents();
  await new Promise(r => setTimeout(r, 600));
  const rows = document.querySelectorAll("#eventTable tbody tr");
  for (const r of rows) r.classList.toggle("hl", r.dataset.id === id);
  const hit = document.querySelector('#eventTable tbody tr[data-id="' + CSS.escape(id) + '"]');
  if (hit) hit.scrollIntoView({ block: "center" });
  else if (e) alert(e.localTime + " " + e.label + " on " + e.cameraName + (e.zone ? " [" + e.zone + "]" : "") + (e.description ? "\n\n" + e.description : "") + "\n\n" + id);
}

function askBox(where) {
  const id = "ask-" + where;
  const input = el("input", { size: 50, placeholder: "e.g. what happened at the restroom area after 21:00?" });
  const out = el("div", { class: "answer" });
  const minutes = el("input", { type: "number", min: 1, max: 720, value: 60, style: "width:70px" });
  const go = async () => {
    if (!input.value.trim()) return;
    out.replaceChildren(el("span", { class: "hint" }, "Looking through the events..."));
    let r; try { r = await api("/api/assist/ask", { question: input.value, tz: Intl.DateTimeFormat().resolvedOptions().timeZone }); } catch (e) { out.textContent = e.message; return; }
    if (!r.ok) { out.textContent = r.error || "No answer."; return; }
    out.replaceChildren(el("p", {}, ...citeLinks(r.answer || "", r.events)),
      el("p", { class: "hint" }, "From " + r.events.length + " event(s) " + (r.window || "") + (r.model ? " · " + r.model : "") + (r.note ? " · " + r.note : "") +
        ". Alerts are prompts for people to check, not findings."));
  };
  input.onkeydown = ev => { if (ev.key === "Enter") go(); };
  const sum = async () => {
    out.replaceChildren(el("span", { class: "hint" }, "Writing the summary (this can take a minute)..."));
    let r; try { r = await api("/api/assist/summarize", { minutes: +minutes.value }); } catch (e) { out.textContent = e.message; return; }
    if (!r.ok) { out.textContent = r.error; return; }
    const s = r.summary;
    out.replaceChildren(el("p", {}, ...citeLinks(s.text || "", [])), el("p", { class: "hint" }, (s.model ? s.model : "facts only") + (s.error ? " · " + s.error : "")));
  };
  return el("div", { id, class: "askbox" }, el("h2", {}, "Ask about the events"),
    el("div", { class: "row" }, input, el("button", { onclick: go }, "Ask")),
    el("div", { class: "row" }, el("button", { onclick: sum }, "Summarize the last"), minutes, el("span", {}, "minutes")), out);
}
$("#pairBox").before(askBox("status"));
$("#eventTable").before(askBox("events"));
