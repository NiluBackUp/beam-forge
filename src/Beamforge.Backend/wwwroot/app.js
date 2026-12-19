const state = {
  projects: [],
  floors: [],
  activeProjectId: null,
  activeFloorId: null,
  activePlan: null,
  planImage: null,
  verification: null,
  elements: [],
  selectedElementId: null,
  zoom: 1.0,
  dragging: null,
  visibleLayers: new Set(["wall", "door", "window", "column", "beam", "footing", "slab", "stair", "room", "furniture", "fixture"])
};

const $ = (id) => document.getElementById(id);

async function api(path, options = {}) {
  const res = await fetch(path, options);
  const text = await res.text();
  let data = null;
  try { data = text ? JSON.parse(text) : null; } catch { data = text; }
  if (!res.ok) {
    throw new Error((data && data.error) || `HTTP ${res.status}`);
  }
  return data;
}

function toast(msg, isError = false) {
  const el = $("toast");
  el.textContent = msg;
  el.style.borderColor = isError ? "var(--danger)" : "var(--primary)";
  el.classList.remove("hidden");
  setTimeout(() => el.classList.add("hidden"), 3500);
}

function fmtFeet(ft) {
  const neg = ft < 0 ? "-" : "";
  const abs = Math.abs(Number(ft) || 0);
  const totalIn = Math.round(abs * 12 * 100) / 100;
  let wholeFt = Math.floor(totalIn / 12);
  let remIn = Math.round((totalIn - wholeFt * 12) * 10) / 10;
  if (remIn >= 12) { wholeFt += 1; remIn -= 12; }
  return `${neg}${wholeFt}'-${remIn}"`;
}

function switchTab(name) {
  document.querySelectorAll(".tab").forEach((b) => b.classList.toggle("active", b.dataset.tab === name));
  document.querySelectorAll(".panel").forEach((p) => p.classList.toggle("active", p.id === `tab-${name}`));
  if (name === "overlay") drawOverlay();
}

document.querySelectorAll(".tab").forEach((btn) => {
  btn.addEventListener("click", () => switchTab(btn.dataset.tab));
});

async function refreshHealth() {
  try {
    const h = await api("/api/health");
    setPill("pillBackend", "Backend OK", "ok");
    setPill("pillBridge", h.bridge?.reachable ? `Revit ${h.bridge.revitVersion || 2024} OK` : "Bridge Offline", h.bridge?.reachable ? "ok" : "warn");
    setPill("pillKey", h.hasGeminiApiKey ? "Gemini Key Set" : "No Gemini Key", h.hasGeminiApiKey ? "ok" : "warn");
    $("healthOutput").textContent = JSON.stringify(h, null, 2);
  } catch (err) {
    setPill("pillBackend", "Backend Error", "err");
  }
}

function setPill(id, label, kind) {
  const el = $(id);
  el.textContent = label;
  el.className = `pill pill-${kind === "ok" ? "ok" : kind === "err" ? "err" : "warn"}`;
}

async function loadSettings() {
  const s = await api("/api/settings");
  $("setGeminiModel").value = s.geminiModel || "";
  $("setGeminiUrl").value = s.geminiApiBaseUrl || "";
  $("setRoutesHost").value = s.pyRevitRoutesHost || "";
  $("setRoutesPort").value = s.pyRevitRoutesPort || 48884;
}

async function loadProjects() {
  state.projects = await api("/api/projects");
  const sel = $("projectSelect");
  sel.innerHTML = state.projects.map((p) => `<option value="${p.id}">${p.name} (Revit ${p.revitVersion})</option>`).join("");
  if (state.projects.length === 0) {
    const created = await api("/api/projects", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ name: "Sample Residence", templateName: "US Imperial", revitVersion: 2024 })
    });
    state.projects = [created];
    sel.innerHTML = `<option value="${created.id}">${created.name}</option>`;
  }
  state.activeProjectId = state.activeProjectId && state.projects.some((p) => p.id === state.activeProjectId)
    ? state.activeProjectId
    : state.projects[0].id;
  sel.value = state.activeProjectId;
  await loadFloors();
}

async function loadFloors() {
  if (!state.activeProjectId) return;
  state.floors = await api(`/api/projects/${state.activeProjectId}/floors`);
  if (state.floors.length === 0) {
    const created = await api(`/api/projects/${state.activeProjectId}/floors`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ name: "First Floor", levelElevationFt: 0, floorHeightFt: 10, ceilingHeightFt: 9, sortOrder: 1 })
    });
    state.floors = [created];
  }
  const sel = $("floorSelect");
  sel.innerHTML = state.floors.map((f) => `<option value="${f.id}">${f.name} (${fmtFeet(f.levelElevationFt)})</option>`).join("");
  state.activeFloorId = state.activeFloorId && state.floors.some((f) => f.id === state.activeFloorId)
    ? state.activeFloorId
    : state.floors[0].id;
  sel.value = state.activeFloorId;
  await loadFloorState();
}

async function loadFloorState() {
  if (!state.activeFloorId) return;
  const [plans, extRes, elemItems, builds] = await Promise.all([
    api(`/api/floors/${state.activeFloorId}/plans`),
    api(`/api/floors/${state.activeFloorId}/extractions`),
    api(`/api/floors/${state.activeFloorId}/elements`),
    api(`/api/floors/${state.activeFloorId}/builds`)
  ]);

  state.activePlan = plans[0] || null;
  $("btnRunExtract").disabled = !state.activePlan;
  $("planFileStatus").textContent = state.activePlan
    ? `Loaded: ${state.activePlan.originalName} (SHA-256: ${state.activePlan.blobSha256.slice(0, 12)}...)`
    : "No plan uploaded for this floor yet.";

  state.planImage = null;
  if (state.activePlan) {
    const img = new Image();
    img.onload = () => { state.planImage = img; drawOverlay(); };
    img.src = `/api/plans/${state.activePlan.id}/image`;
  }

  state.elements = elemItems.map((x) => ({
    ...x.element,
    geometry: JSON.parse(x.element.geometryJson || "{}"),
    parameters: JSON.parse(x.element.parametersJson || "{}"),
    resolvedParameters: x.resolvedParameters || {}
  }));

  hydrateVerification(extRes);
  renderElementsTable();
  renderBuildStatus(builds);
  drawOverlay();
}

function hydrateVerification(extRes) {
  const exts = extRes.extractions || [];
  const p1 = exts.find((e) => e.passNumber === 1);
  const p2 = exts.find((e) => e.passNumber === 2);
  const p3 = exts.find((e) => e.passNumber === 3);

  let parsed1 = null, diffs = [], issues = [];
  if (p1) parsed1 = JSON.parse(p1.resultJson);
  if (p2) {
    const d2 = JSON.parse(p2.resultJson);
    diffs = d2.disagreements || [];
  }
  if (p3) issues = JSON.parse(p3.resultJson);

  state.verification = parsed1 ? { extraction: parsed1, disagreements: diffs, validationIssues: issues } : null;

  $("statScale").textContent = parsed1?.scale?.text || "—";
  $("statSystem").textContent = parsed1?.constructionSystem?.system || "—";
  $("statConf").textContent = p3?.confidence != null ? `${Math.round(p3.confidence * 100)}%` : "—";
  $("statDiffs").textContent = String(diffs.length);
  $("statIssues").textContent = String(issues.length);
  $("statElements").textContent = String(state.elements.length);

  $("planNotesList").innerHTML = (parsed1?.notes || []).map((n) => `<li>${n}</li>`).join("");
  $("disagreementsList").innerHTML = diffs.length
    ? diffs.map((d) => `<li class="issue-warning"><strong>${d.bfId}</strong>: ${d.message}</li>`).join("")
    : `<li class="muted">No Pass 1 vs Pass 2 disagreements.</li>`;
  $("validationList").innerHTML = issues.length
    ? issues.map((i) => `<li class="issue-${i.severity}"><strong>${i.code}</strong>: ${i.message}</li>`).join("")
    : `<li class="muted">All Pass 3 deterministic geometry checks passed.</li>`;
}

function getScalePxPerFt() {
  return state.verification?.extraction?.scale?.pixelsPerFoot || 24.0;
}

function drawOverlay() {
  const canvas = $("overlayCanvas");
  const ctx = canvas.getContext("2d");
  const w = canvas.width;
  const h = canvas.height;
  ctx.clearRect(0, 0, w, h);

  ctx.save();
  ctx.scale(state.zoom, state.zoom);

  if (state.planImage) {
    ctx.globalAlpha = 0.6;
    ctx.drawImage(state.planImage, 0, 0);
    ctx.globalAlpha = 1.0;
  } else {
    ctx.strokeStyle = "#1e293b";
    for (let x = 0; x < w; x += 24) {
      ctx.beginPath(); ctx.moveTo(x, 0); ctx.lineTo(x, h); ctx.stroke();
    }
    for (let y = 0; y < h; y += 24) {
      ctx.beginPath(); ctx.moveTo(0, y); ctx.lineTo(w, y); ctx.stroke();
    }
  }

  const pxPerFt = getScalePxPerFt();
  const offsetX = 60, offsetY = 60;

  for (const el of state.elements) {
    const cat = el.category;
    const layerKey = cat === "fixture" ? "furniture" : cat;
    if (!state.visibleLayers.has(layerKey)) continue;
    const selected = el.id === state.selectedElementId;
    const g = el.geometry || {};

    if (cat === "room" && Array.isArray(g.polygonFt)) {
      ctx.fillStyle = selected ? "rgba(56,189,248,0.22)" : "rgba(56,189,248,0.08)";
      ctx.strokeStyle = selected ? "#38bdf8" : "rgba(56,189,248,0.4)";
      ctx.beginPath();
      g.polygonFt.forEach((pt, idx) => {
        const px = offsetX + pt.x * pxPerFt;
        const py = offsetY + pt.y * pxPerFt;
        if (idx === 0) ctx.moveTo(px, py); else ctx.lineTo(px, py);
      });
      ctx.closePath();
      ctx.fill();
      ctx.stroke();
      if (g.centerFt) {
        ctx.fillStyle = "#bae6fd";
        ctx.font = "11px Segoe UI";
        ctx.fillText(el.parameters?.name || el.id, offsetX + g.centerFt.x * pxPerFt - 22, offsetY + g.centerFt.y * pxPerFt);
      }
    } else if ((cat === "wall" || cat === "beam" || cat === "stair") && g.startFt && g.endFt) {
      ctx.strokeStyle = selected ? "#f59e0b" : cat === "wall" ? "#e2e8f0" : cat === "beam" ? "#a855f7" : "#22d3ee";
      ctx.lineWidth = selected ? 5 : cat === "wall" ? 4 : 3;
      ctx.beginPath();
      ctx.moveTo(offsetX + g.startFt.x * pxPerFt, offsetY + g.startFt.y * pxPerFt);
      ctx.lineTo(offsetX + g.endFt.x * pxPerFt, offsetY + g.endFt.y * pxPerFt);
      ctx.stroke();
    } else if (g.centerFt) {
      const cx = offsetX + g.centerFt.x * pxPerFt;
      const cy = offsetY + g.centerFt.y * pxPerFt;
      ctx.fillStyle = selected ? "#f59e0b" : cat === "door" ? "#22c55e" : cat === "window" ? "#38bdf8" : cat === "column" || cat === "footing" ? "#f43f5e" : "#eab308";
      ctx.beginPath();
      ctx.arc(cx, cy, selected ? 7 : 5, 0, Math.PI * 2);
      ctx.fill();
      ctx.fillStyle = "#f8fafc";
      ctx.font = "10px Consolas";
      ctx.fillText(el.bfCode || el.id, cx + 7, cy + 3);
    }
  }
  ctx.restore();
}

$("overlayCanvas").addEventListener("click", (ev) => {
  const rect = ev.target.getBoundingClientRect();
  const pxPerFt = getScalePxPerFt();
  const xFt = ((ev.clientX - rect.left) / state.zoom - 60) / pxPerFt;
  const yFt = ((ev.clientY - rect.top) / state.zoom - 60) / pxPerFt;

  let best = null;
  let bestDist = 1.5;
  for (const el of state.elements) {
    const g = el.geometry || {};
    let d = Infinity;
    if (g.centerFt) d = Math.hypot(g.centerFt.x - xFt, g.centerFt.y - yFt);
    else if (g.startFt && g.endFt) {
      const mx = (g.startFt.x + g.endFt.x) / 2;
      const my = (g.startFt.y + g.endFt.y) / 2;
      d = Math.hypot(mx - xFt, my - yFt);
    }
    if (d < bestDist) { bestDist = d; best = el; }
  }
  state.selectedElementId = best ? best.id : null;
  renderSelectedElement();
  drawOverlay();
});

function renderSelectedElement() {
  const panel = $("selectedElementPanel");
  const el = state.elements.find((e) => e.id === state.selectedElementId);
  if (!el) {
    panel.innerHTML = `<span class="muted">Click any element on the overlay to edit coordinates, swap type, or remove it.</span>`;
    return;
  }
  panel.innerHTML = `
    <div class="form-stack">
      <div><strong>${el.id}</strong> · <span class="badge-muted">${el.category}</span></div>
      <label>BF_Code <input id="selBfCode" value="${el.bfCode}" /></label>
      <label>Family <input id="selFamily" value="${el.familyName || ""}" /></label>
      <label>Type <input id="selType" value="${el.typeName || ""}" /></label>
      <label>Geometry JSON <textarea id="selGeom" rows="4">${JSON.stringify(el.geometry, null, 2)}</textarea></label>
      <label>Parameters JSON <textarea id="selParams" rows="4">${JSON.stringify(el.parameters, null, 2)}</textarea></label>
      <div class="actions-row">
        <button class="btn btn-primary btn-sm" id="btnSaveSelected">Save Element</button>
        <button class="btn btn-danger btn-sm" id="btnDeleteSelected">Delete</button>
      </div>
    </div>
  `;
  $("btnSaveSelected").onclick = async () => {
    try {
      await api(`/api/elements/${encodeURIComponent(el.id)}`, {
        method: "PUT",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          bfCode: $("selBfCode").value,
          familyName: $("selFamily").value,
          typeName: $("selType").value,
          geometry: JSON.parse($("selGeom").value),
          parameters: JSON.parse($("selParams").value),
          applyToRevit: Boolean(el.revitUniqueId)
        })
      });
      toast(`Updated ${el.id}`);
      await loadFloorState();
    } catch (err) {
      toast(err.message, true);
    }
  };
  $("btnDeleteSelected").onclick = async () => {
    try {
      await api(`/api/elements/${encodeURIComponent(el.id)}?applyToRevit=${Boolean(el.revitUniqueId)}`, { method: "DELETE" });
      state.selectedElementId = null;
      toast(`Deleted ${el.id}`);
      await loadFloorState();
    } catch (err) {
      toast(err.message, true);
    }
  };
}

function renderElementsTable() {
  const q = ($("elementSearch").value || "").toLowerCase();
  const rows = state.elements.filter((e) =>
    `${e.id} ${e.bfCode} ${e.category} ${e.familyName || ""} ${e.revitUniqueId || ""}`.toLowerCase().includes(q)
  );
  $("elementsTableBody").innerHTML = rows.map((e) => `
    <tr>
      <td class="mono">${e.id}</td>
      <td>${e.bfCode}</td>
      <td>${e.category}</td>
      <td>${e.familyName || ""} / ${e.typeName || ""}</td>
      <td>${e.status}</td>
      <td class="mono">${e.revitUniqueId || "—"}</td>
      <td>
        <button class="btn btn-sm" onclick="window.__selectEl('${e.id}')">Edit</button>
        <button class="btn btn-danger btn-sm" onclick="window.__deleteEl('${e.id}', ${Boolean(e.revitUniqueId)})">Del</button>
      </td>
    </tr>
  `).join("");
}

window.__selectEl = (id) => {
  state.selectedElementId = id;
  switchTab("overlay");
  renderSelectedElement();
  drawOverlay();
};

window.__deleteEl = async (id, hasRevit) => {
  try {
    await api(`/api/elements/${encodeURIComponent(id)}?applyToRevit=${hasRevit}`, { method: "DELETE" });
    toast(`Removed ${id}`);
    await loadFloorState();
  } catch (err) {
    toast(err.message, true);
  }
};

function renderBuildStatus(builds) {
  const total = state.elements.length;
  const unapproved = state.elements.filter((e) => e.status === "planned" || e.status === "error").length;
  const banner = $("approvalGateBanner");
  if (total === 0) {
    banner.textContent = "No elements extracted yet.";
    $("btnBuildFloor").disabled = true;
  } else if (unapproved > 0) {
    banner.textContent = `Build locked: ${unapproved} of ${total} elements still require explicit coordinate approval on the Overlay tab.`;
    $("btnBuildFloor").disabled = true;
  } else {
    banner.textContent = `Ready to build: all ${total} elements approved.`;
    $("btnBuildFloor").disabled = false;
  }

  $("buildRunsList").innerHTML = (builds || []).map((b) => `
    <div class="status-box">
      <strong>${b.buildRun.id}</strong> · ${b.buildRun.status} · ${b.buildRun.startedAt || ""}
      ${b.errors?.length ? `<div class="issue-error">${b.errors.map((e) => e.message).join("; ")}</div>` : ""}
    </div>
  `).join("") || `<div class="muted">No build runs yet.</div>`;
}

// Event bindings
$("projectSelect").addEventListener("change", (e) => { state.activeProjectId = e.target.value; state.activeFloorId = null; loadFloors(); });
$("floorSelect").addEventListener("change", (e) => { state.activeFloorId = e.target.value; loadFloorState(); });
$("elementSearch").addEventListener("input", renderElementsTable);

document.querySelectorAll(".layer-toggle").forEach((cb) => {
  cb.addEventListener("change", () => {
    if (cb.checked) state.visibleLayers.add(cb.value);
    else state.visibleLayers.delete(cb.value);
    drawOverlay();
  });
});

$("btnZoomIn").onclick = () => { state.zoom = Math.min(3.0, state.zoom + 0.2); $("zoomLabel").textContent = `${Math.round(state.zoom * 100)}%`; drawOverlay(); };
$("btnZoomOut").onclick = () => { state.zoom = Math.max(0.4, state.zoom - 0.2); $("zoomLabel").textContent = `${Math.round(state.zoom * 100)}%`; drawOverlay(); };
$("btnZoomReset").onclick = () => { state.zoom = 1.0; $("zoomLabel").textContent = "100%"; drawOverlay(); };

$("btnUploadPlan").onclick = async () => {
  const file = $("planFileInput").files[0];
  if (!file) return toast("Select an image or PDF floor plan first.", true);
  try {
    const fd = new FormData();
    fd.append("file", file);
    await api(`/api/floors/${state.activeFloorId}/plans`, { method: "POST", body: fd });
    toast(`Uploaded ${file.name}`);
    await loadFloorState();
  } catch (err) {
    toast(err.message, true);
  }
};

$("btnRunExtract").onclick = async () => {
  if (!state.activePlan) return;
  try {
    $("extractProgress").textContent = "Running Pass 1 extraction, Pass 2 re-read diff, and Pass 3 geometry check...";
    await api(`/api/plans/${state.activePlan.id}/extract`, { method: "POST" });
    toast("Three-pass verification complete.");
    await loadFloorState();
    switchTab("overlay");
  } catch (err) {
    $("extractProgress").textContent = `Extraction error: ${err.message}`;
    toast(err.message, true);
  }
};

$("btnApproveFloor").onclick = async () => {
  try {
    const res = await api(`/api/floors/${state.activeFloorId}/approve`, { method: "POST" });
    toast(`Approved ${res.approvedCount} elements.`);
    await loadFloorState();
  } catch (err) {
    toast(err.message, true);
  }
};

$("btnBuildFloor").onclick = async () => {
  try {
    const res = await api(`/api/floors/${state.activeFloorId}/build`, { method: "POST" });
    toast(res.bridgeResponse?.ok ? "Floor built in Revit 2024!" : "Build returned errors — check Build Runs.");
    const dynText = await (await fetch(`/api/floors/${state.activeFloorId}/dyn`)).text();
    $("dynPreview").textContent = dynText.slice(0, 8000);
    await loadFloorState();
  } catch (err) {
    toast(err.message, true);
  }
};

$("btnDownloadDyn").onclick = async () => {
  try {
    const res = await fetch(`/api/floors/${state.activeFloorId}/dyn`);
    if (!res.ok) throw new Error((await res.json()).error || "Cannot generate .dyn");
    const text = await res.text();
    $("dynPreview").textContent = text.slice(0, 8000);
    const blob = new Blob([text], { type: "application/json" });
    const a = document.createElement("a");
    a.href = URL.createObjectURL(blob);
    a.download = `beamforge_${state.activeFloorId}.dyn`;
    a.click();
  } catch (err) {
    toast(err.message, true);
  }
};

$("btnAiRepair").onclick = async () => {
  try {
    const res = await api(`/api/floors/${state.activeFloorId}/repair-ai`, { method: "POST" });
    $("dynPreview").textContent = JSON.stringify(res, null, 2);
    toast("AI repair proposal ready for review.");
  } catch (err) {
    toast(err.message, true);
  }
};

$("btnSyncRevit").onclick = async () => {
  try {
    const res = await api(`/api/floors/${state.activeFloorId}/sync`, { method: "POST" });
    toast(`Synced ${res.checkedCount} elements (${res.deletedInRevitCount} deleted in Revit).`);
    await loadFloorState();
  } catch (err) {
    toast(err.message, true);
  }
};

$("btnApplyParam").onclick = async () => {
  try {
    const res = await api("/api/parameters", {
      method: "PUT",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        scope: $("paramScope").value,
        targetId: $("paramTargetId").value,
        projectId: state.activeProjectId,
        floorId: state.activeFloorId,
        applyToRevit: $("paramApplyToRevit").checked,
        overrides: JSON.parse($("paramOverridesJson").value)
      })
    });
    $("paramResultBox").textContent = JSON.stringify(res, null, 2);
    toast(`Updated ${res.affectedCount} affected elements.`);
    await loadFloorState();
  } catch (err) {
    toast(err.message, true);
  }
};

$("btnLoadDefaultParams").onclick = async () => {
  const d = await api("/api/parameters/defaults");
  $("paramResultBox").textContent = JSON.stringify(d, null, 2);
};

$("btnSaveSettings").onclick = async () => {
  try {
    const payload = {
      geminiModel: $("setGeminiModel").value,
      geminiApiBaseUrl: $("setGeminiUrl").value,
      pyRevitRoutesHost: $("setRoutesHost").value,
      pyRevitRoutesPort: Number($("setRoutesPort").value)
    };
    if ($("setGeminiKey").value.trim()) payload.geminiApiKey = $("setGeminiKey").value.trim();
    await api("/api/settings", { method: "PUT", headers: { "Content-Type": "application/json" }, body: JSON.stringify(payload) });
    $("setGeminiKey").value = "";
    toast("Settings saved locally to .env");
    await refreshHealth();
  } catch (err) {
    toast(err.message, true);
  }
};

$("btnRefreshHealth").onclick = refreshHealth;
$("btnRepairFamilies").onclick = async () => {
  try {
    const res = await api("/api/families/repair", { method: "POST" });
    $("healthOutput").textContent = JSON.stringify(res, null, 2);
    toast("Curated families verified.");
  } catch (err) {
    toast(err.message, true);
  }
};
$("btnCheckUpdates").onclick = async () => {
  const res = await api("/api/updates/check");
  $("healthOutput").textContent = JSON.stringify(res, null, 2);
};

// Simple modal helper for new project / floor
function openModal(title, html, onSave) {
  $("modalTitle").textContent = title;
  $("modalBody").innerHTML = html;
  $("modalBackdrop").classList.remove("hidden");
  $("modalConfirm").onclick = async () => { await onSave(); $("modalBackdrop").classList.add("hidden"); };
  $("modalCancel").onclick = () => $("modalBackdrop").classList.add("hidden");
}

$("btnNewProject").onclick = () => openModal("New Project (Revit 2024)",
  `<label>Project Name <input id="mProjName" value="New Residence" /></label>
   <label>Template <input id="mProjTpl" value="US Imperial" /></label>`,
  async () => {
    const created = await api("/api/projects", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ name: $("mProjName").value, templateName: $("mProjTpl").value, revitVersion: 2024 })
    });
    state.activeProjectId = created.id;
    state.activeFloorId = null;
    await loadProjects();
  });

$("btnNewFloor").onclick = () => openModal("Add Floor",
  `<label>Floor Name <input id="mFloorName" value="Second Floor" /></label>
   <label>Level Elevation (ft) <input id="mFloorElev" type="number" step="0.5" value="10" /></label>
   <label>Floor Height (ft) <input id="mFloorHt" type="number" step="0.5" value="10" /></label>
   <label>Ceiling Height (ft) <input id="mCeilHt" type="number" step="0.5" value="9" /></label>`,
  async () => {
    const created = await api(`/api/projects/${state.activeProjectId}/floors`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        name: $("mFloorName").value,
        levelElevationFt: Number($("mFloorElev").value),
        floorHeightFt: Number($("mFloorHt").value),
        ceilingHeightFt: Number($("mCeilHt").value),
        sortOrder: state.floors.length + 1
      })
    });
    state.activeFloorId = created.id;
    await loadFloors();
  });

(async function init() {
  await refreshHealth();
  await loadSettings();
  await loadProjects();
})();
