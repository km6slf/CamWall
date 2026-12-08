// CamWall AI pages: the GPUs on the Hardware tab - each one, what CamWall AI uses it for (or why not), how busy it
// keeps it - and the GPU choice for admins. Plain JavaScript, no libraries; uses $, el, api and me from app.js.
// Server side: Gpu.cs (detection, choice), GpuStatus.cs (status, GET/POST /api/gpu).
"use strict";
(() => {
  const box = $("#gpuBox");
  if (!box) return;
  const summary = el("p", { class: "hint" });
  const tbody = el("tbody");
  const table = el("table", { id: "gpuTable" }, el("thead", {}, el("tr", {},
    ...["#", "GPU", "Memory", "Driver", "CamWall AI uses it for", "CamWall AI load", "GPU busy (every program)", "Note"].map(h => el("th", {}, h)))), tbody);
  const setBox = el("div", { class: "row" });
  box.replaceChildren(el("h2", {}, "GPUs"), summary, table, setBox);
  const size = mb => !mb ? "-" : mb >= 1024 ? (mb / 1024).toFixed(1).replace(/\.0$/, "") + " GB" : mb + " MB";
  let settingLoaded = false;

  window.gpuPanel = (gpus, sum) => {
    sum = sum || {};
    const cpu = (sum.cpuUses || []).map(u => u.name + (u.error ? " (GPU failed: " + u.error + ")" : ""));
    summary.textContent = "Setting: " + (sum.setting || "auto") + (sum.from && sum.from !== "default" ? " (" + sum.from + ")" : "") +
      (sum.chosen >= 0 ? " - using #" + sum.chosen + " " + sum.chosenName + (sum.chosenPci ? " (PCI " + sum.chosenPci + ")" : "") : " - no GPU in use") + (sum.note ? " (" + sum.note + ")" : "") +
      ". ONNX Runtime build: " + (sum.onnxRuntime || "?") + ", providers: " + (sum.providers || []).join(", ") + "." +
      (cpu.length ? " On the CPU: " + cpu.join(", ") + "." : "") + (sum.detectNote ? " " + sum.detectNote : "");
    tbody.replaceChildren(...(gpus.length ? gpus.map(g => {
      const load = (g.load || []).filter(x => x.msPerSec > 0).map(x => x.name + " " + x.msPerSec + " ms/s");
      // model time: milliseconds of runs per second, summed over the models (they run side by side, so it can pass 1000)
      const ai = (g.uses || []).length ? Math.round(g.aiMsPerSec) + " ms of runs a second" : "-";
      const counters = g.aiBusyPct !== undefined ? "GPU " + g.aiBusyPct + "% busy for CamWall AI" + (g.aiMemoryMB ? ", " + size(g.aiMemoryMB) + " memory" : "") : "";
      return el("tr", g.chosen ? { class: "on" } : {},
        el("td", {}, g.index), el("td", {}, g.name, el("div", { class: "hint" }, g.vendor + (g.pci ? ", PCI " + g.pci : "") + (g.virtual ? ", virtual display (not usable)" : g.integrated ? ", integrated" : "") + (g.system ? ", " + g.system : "") + (g.excluded ? ", excluded from automatic choice" : ""))),
        el("td", {}, size(g.memoryMB), g.integrated && g.sharedMB ? el("div", { class: "hint" }, "+ " + size(g.sharedMB) + " shared") : "",
          g.memoryFreeMB !== undefined ? el("div", { class: "hint" }, size(g.memoryFreeMB) + " free") : ""), el("td", {}, g.driver || "-"), el("td", {}, g.usedFor || "-"),
        el("td", { title: load.join(", ") }, ai, counters ? el("div", { class: "hint" }, counters) : ""),
        el("td", g.busyNote ? { title: g.busyNote } : {}, g.busyPct !== undefined && g.busyPct !== null ? g.busyPct + "%" : g.busyNote ? "unknown" : "-",
          g.busyNote ? el("div", { class: "hint" }, g.busyNote) : "",
          g.memoryUsedMB ? el("div", { class: "hint" }, size(g.memoryUsedMB) + " of " + size(g.memoryMB) + " in use") : "",
          g.sharedUsedMB ? el("div", { class: "hint" }, size(g.sharedUsedMB) + " shared in use") : ""),
        el("td", {}, g.note || ""));
    }) : [el("tr", {}, el("td", { colspan: 8 }, "No GPU found."))]));
    if (!settingLoaded && me) { settingLoaded = true; loadSetting(); }
  };

  async function loadSetting(msg) {
    const r = await api("/api/gpu");
    if (!r.ok || !r.canEdit) { setBox.replaceChildren(); return; }
    const sel = el("select", {}, ...r.choices.map(c => el("option", c.value === r.configured ? { value: c.value, selected: "" } : { value: c.value }, c.label)));
    if (![...sel.options].some(o => o.value === r.configured)) sel.prepend(el("option", { value: r.configured, selected: "" }, "\"" + r.configured + "\""));
    const note = el("span", { class: "hint" }, msg || "");
    const save = el("button", { onclick: async () => {
      const x = await api("/api/gpu", { gpu: sel.value });
      if (!x.ok) { note.textContent = x.error || "Failed"; return; }
      loadSetting("Saved. It takes effect after a restart.");
    } }, "Save");
    const restart = r.restartNeeded ? el("button", { onclick: async () => {
      await api("/api/gpu", { restart: true });
      note.textContent = "Restarting...";
      for (let i = 0; i < 40; i++) {
        await new Promise(z => setTimeout(z, 1500));
        try { const p = await fetch("/api/status"); if (p.ok) { location.reload(); return; } } catch (e) { }
      }
      note.textContent = "It did not come back. If it runs as a service it restarts by itself; otherwise start it again.";
    } }, "Restart now to use it") : "";
    // GPUs kept out of the automatic choice (numbers or parts of names), e.g. a card another program uses
    const ex = el("input", { type: "text", size: 14, value: (r.exclude || []).join(", "), placeholder: "e.g. 1, RTX 4070, pci:03:00.0" });
    const saveEx = el("button", { onclick: async () => {
      const x = await api("/api/gpu", { exclude: ex.value.split(",").map(v => v.trim()).filter(v => v) });
      if (!x.ok) { note.textContent = x.error || "Failed"; return; }
      loadSetting("Saved. It takes effect after a restart.");
    } }, "Save");
    setBox.replaceChildren(el("label", { title: "The GPU the ONNX models (detection when the MemryX MX3 doesn't run it, pose, face models) use. Automatic picks the discrete GPU with the most free memory." }, "GPU for the models ", sel),
      " ", save, " ", el("label", { title: "GPU numbers, PCI locations (pci:03:00.0) or parts of names that Automatic never picks (a GPU chosen by itself is still used). Numbers are saved as the GPU's PCI location, which stays the same when the numbering changes." }, " Leave out of automatic ", ex), " ", saveEx,
      " ", restart, " ", note,
      r.env ? el("span", { class: "hint" }, " CAMWALL_AI_GPU=" + r.env + " is set and wins over this setting.") : "",
      r.excludeEnv ? el("span", { class: "hint" }, " CAMWALL_AI_GPU_EXCLUDE=" + r.excludeEnv + " is set and wins over the list.") : "");
  }
})();
