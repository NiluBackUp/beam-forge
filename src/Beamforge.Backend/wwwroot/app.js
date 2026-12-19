const PLAN_IMAGE_PAD_PX = 60;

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
  baseFitScale: 18.0,
  view: { cxFt: 18.0, cyFt: 14.0, scale: 18.0 },
  overlayViewport: { width: 1200, height: 820, dpr: 1 },
  needsFit: true,
  dragging: null,
  visibleLayers: new Set(["wall", "door", "window", "opening", "column", "beam", "footing", "slab", "stair", "room", "furniture", "fixture"])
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
  if (name === "overlay") {
    requestAnimationFrame(() => fitOverlayToViewport());
  }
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
    img.onload = () => {
      state.planImage = img;
      if (state.elements.length === 0 || state.needsFit) {
        if (isOverlayActive()) fitOverlayToViewport();
        else state.needsFit = true;
      } else {
        drawOverlay();
      }
    };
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
  state.needsFit = true;
  if (isOverlayActive()) {
    requestAnimationFrame(() => fitOverlayToViewport());
  }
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

function isOverlayActive() {
  const panel = $("tab-overlay");
  return Boolean(panel && panel.classList.contains("active"));
}

function syncOverlayCanvasSize() {
  const stage = $("canvasStage");
  const canvas = $("overlayCanvas");
  if (!stage || !canvas) return false;
  const vw = stage.clientWidth;
  const vh = stage.clientHeight;
  if (vw <= 0 || vh <= 0) return false;
  const dpr = Math.max(1, window.devicePixelRatio || 1);
  const targetW = Math.round(vw * dpr);
  const targetH = Math.round(vh * dpr);
  if (canvas.width !== targetW || canvas.height !== targetH) {
    canvas.width = targetW;
    canvas.height = targetH;
  }
  state.overlayViewport = { width: vw, height: vh, dpr };
  return true;
}

function computePlanBounds() {
  const expand = (b, pt) => {
    if (!pt || !Number.isFinite(pt.x) || !Number.isFinite(pt.y)) return;
    if (pt.x < b.minX) b.minX = pt.x;
    if (pt.y < b.minY) b.minY = pt.y;
    if (pt.x > b.maxX) b.maxX = pt.x;
    if (pt.y > b.maxY) b.maxY = pt.y;
    b.hasPoint = true;
  };

  const scan = (onlyVisible) => {
    const b = { minX: Infinity, minY: Infinity, maxX: -Infinity, maxY: -Infinity, hasPoint: false };
    for (const el of state.elements) {
      if (onlyVisible) {
        const layerKey = el.category === "fixture" ? "furniture" : el.category;
        if (!state.visibleLayers.has(layerKey)) continue;
      }
      const g = el.geometry || {};
      expand(b, g.startFt);
      expand(b, g.endFt);
      expand(b, g.centerFt);
      if (Array.isArray(g.polygonFt)) {
        for (const pt of g.polygonFt) expand(b, pt);
      }
    }
    return b;
  };

  let bounds = scan(true);
  if (!bounds.hasPoint && state.elements.length > 0) {
    bounds = scan(false);
  }

  if (bounds.hasPoint) {
    if (bounds.maxX - bounds.minX < 1.0) { bounds.minX -= 5; bounds.maxX += 5; }
    if (bounds.maxY - bounds.minY < 1.0) { bounds.minY -= 5; bounds.maxY += 5; }
    return {
      minX: bounds.minX,
      minY: bounds.minY,
      maxX: bounds.maxX,
      maxY: bounds.maxY,
      width: bounds.maxX - bounds.minX,
      height: bounds.maxY - bounds.minY,
      hasElements: true
    };
  }

  if (state.planImage) {
    const pxPerFt = getScalePxPerFt();
    const imgW = state.planImage.naturalWidth || state.planImage.width || 1200;
    const imgH = state.planImage.naturalHeight || state.planImage.height || 820;
    const minX = -PLAN_IMAGE_PAD_PX / pxPerFt;
    const minY = -PLAN_IMAGE_PAD_PX / pxPerFt;
    const maxX = (imgW - PLAN_IMAGE_PAD_PX) / pxPerFt;
    const maxY = (imgH - PLAN_IMAGE_PAD_PX) / pxPerFt;
    return { minX, minY, maxX, maxY, width: Math.max(1, maxX - minX), height: Math.max(1, maxY - minY), hasElements: false };
  }

  return { minX: 0, minY: 0, maxX: 36, maxY: 28, width: 36, height: 28, hasElements: false };
}

function worldToScreen(xFt, yFt) {
  const { width, height } = state.overlayViewport;
  const { cxFt, cyFt, scale } = state.view;
  return {
    x: width / 2 + (xFt - cxFt) * scale,
    y: height / 2 + (yFt - cyFt) * scale
  };
}

function screenToWorld(sx, sy) {
  const { width, height } = state.overlayViewport;
  const { cxFt, cyFt, scale } = state.view;
  const s = scale > 0 ? scale : 1;
  return {
    x: cxFt + (sx - width / 2) / s,
    y: cyFt + (sy - height / 2) / s
  };
}

function pointToSegmentDist(px, py, x1, y1, x2, y2) {
  const dx = x2 - x1;
  const dy = y2 - y1;
  const lenSq = dx * dx + dy * dy;
  if (lenSq < 1e-9) return Math.hypot(px - x1, py - y1);
  const t = Math.max(0, Math.min(1, ((px - x1) * dx + (py - y1) * dy) / lenSq));
  return Math.hypot(px - (x1 + t * dx), py - (y1 + t * dy));
}

function fitOverlayToViewport() {
  if (!syncOverlayCanvasSize()) {
    state.needsFit = true;
    return;
  }
  const { width, height } = state.overlayViewport;
  const bounds = computePlanBounds();
  const pad = Math.min(56, Math.floor(Math.min(width, height) * 0.12));
  const availW = Math.max(40, width - pad * 2);
  const availH = Math.max(40, height - pad * 2);
  const fitScale = Math.min(availW / Math.max(bounds.width, 1), availH / Math.max(bounds.height, 1));
  const clamped = Math.max(0.25, Math.min(fitScale, 120));

  state.baseFitScale = clamped;
  state.zoom = 1.0;
  state.view.cxFt = (bounds.minX + bounds.maxX) / 2;
  state.view.cyFt = (bounds.minY + bounds.maxY) / 2;
  state.view.scale = clamped;
  state.needsFit = false;

  const lbl = $("zoomLabel");
  if (lbl) lbl.textContent = "100%";
  drawOverlay();
}

function drawOverlay() {
  if (!syncOverlayCanvasSize()) return;
  const canvas = $("overlayCanvas");
  const ctx = canvas.getContext("2d");
  const { width, height, dpr } = state.overlayViewport;
  const pxPerFt = getScalePxPerFt();
  const scale = state.view.scale || 1;

  ctx.save();
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  ctx.clearRect(0, 0, width, height);

  if (state.planImage) {
    const imgW = state.planImage.naturalWidth || state.planImage.width;
    const imgH = state.planImage.naturalHeight || state.planImage.height;
    const tl = worldToScreen(-PLAN_IMAGE_PAD_PX / pxPerFt, -PLAN_IMAGE_PAD_PX / pxPerFt);
    const drawW = (imgW / pxPerFt) * scale;
    const drawH = (imgH / pxPerFt) * scale;
    ctx.save();
    ctx.globalAlpha = 0.65;
    ctx.drawImage(state.planImage, tl.x, tl.y, drawW, drawH);
    ctx.restore();
    ctx.strokeStyle = "rgba(148,163,184,0.28)";
    ctx.lineWidth = 1;
    ctx.strokeRect(tl.x, tl.y, drawW, drawH);
  } else {
    const step = 32;
    ctx.strokeStyle = "#1a2330";
    ctx.lineWidth = 1;
    for (let x = 0; x < width; x += step) {
      ctx.beginPath(); ctx.moveTo(x, 0); ctx.lineTo(x, height); ctx.stroke();
    }
    for (let y = 0; y < height; y += step) {
      ctx.beginPath(); ctx.moveTo(0, y); ctx.lineTo(width, y); ctx.stroke();
    }
  }

  for (const el of state.elements) {
    const cat = el.category;
    const layerKey = cat === "fixture" ? "furniture" : cat;
    if (!state.visibleLayers.has(layerKey)) continue;
    const selected = el.id === state.selectedElementId;
    const g = el.geometry || {};

    if (cat === "room" && Array.isArray(g.polygonFt)) {
      ctx.fillStyle = selected ? "rgba(56,189,248,0.22)" : "rgba(56,189,248,0.08)";
      ctx.strokeStyle = selected ? "#38bdf8" : "rgba(56,189,248,0.4)";
      ctx.lineWidth = selected ? 2 : 1;
      ctx.beginPath();
      g.polygonFt.forEach((pt, idx) => {
        const sp = worldToScreen(pt.x, pt.y);
        if (idx === 0) ctx.moveTo(sp.x, sp.y); else ctx.lineTo(sp.x, sp.y);
      });
      ctx.closePath();
      ctx.fill();
      ctx.stroke();
      if (g.centerFt) {
        const sc = worldToScreen(g.centerFt.x, g.centerFt.y);
        ctx.fillStyle = "#bae6fd";
        ctx.font = "11px Segoe UI";
        ctx.fillText(el.parameters?.name || el.id, sc.x - 22, sc.y);
      }
    } else if ((cat === "wall" || cat === "beam" || cat === "stair") && g.startFt && g.endFt) {
      const s = worldToScreen(g.startFt.x, g.startFt.y);
      const e = worldToScreen(g.endFt.x, g.endFt.y);
      ctx.strokeStyle = selected ? "#f59e0b" : cat === "wall" ? "#e2e8f0" : cat === "beam" ? "#a855f7" : "#22d3ee";
      ctx.lineWidth = selected ? 5 : cat === "wall" ? 3.5 : 2.5;
      ctx.beginPath();
      ctx.moveTo(s.x, s.y);
      ctx.lineTo(e.x, e.y);
      ctx.stroke();
    } else if (g.centerFt) {
      const sc = worldToScreen(g.centerFt.x, g.centerFt.y);
      ctx.fillStyle = selected ? "#f59e0b" : cat === "door" ? "#22c55e" : cat === "window" ? "#38bdf8" : cat === "opening" ? "#fb923c" : cat === "column" || cat === "footing" ? "#f43f5e" : "#eab308";
      ctx.beginPath();
      ctx.arc(sc.x, sc.y, selected ? 7 : 5, 0, Math.PI * 2);
      ctx.fill();
      ctx.fillStyle = "#f8fafc";
      ctx.font = "10px Consolas";
      ctx.fillText(el.bfCode || el.id, sc.x + 7, sc.y + 3);
    }
  }
  ctx.restore();
}

$("overlayCanvas").addEventListener("click", (ev) => {
  const rect = ev.target.getBoundingClientRect();
  const sx = ev.clientX - rect.left;
  const sy = ev.clientY - rect.top;
  const world = screenToWorld(sx, sy);
  const scale = state.view.scale || 1;
  let best = null;
  let bestDist = Math.max(0.6, Math.min(3.0, 14 / scale));

  for (const el of state.elements) {
    const layerKey = el.category === "fixture" ? "furniture" : el.category;
    if (!state.visibleLayers.has(layerKey)) continue;
    const g = el.geometry || {};
    let d = Infinity;
    if (g.startFt && g.endFt) {
      d = pointToSegmentDist(world.x, world.y, g.startFt.x, g.startFt.y, g.endFt.x, g.endFt.y);
    } else if (g.centerFt) {
      d = Math.hypot(g.centerFt.x - world.x, g.centerFt.y - world.y);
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

function escapeHtml(str) {
  return String(str ?? "")
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;")
    .replaceAll("'", "&#39;");
}

function parseBuildErrorInfo(err) {
  let group = err?.group || "";
  let bfId = err?.elementId || err?.bfId || "";
  let message = String(err?.message ?? "");

  if (err?.detailJson) {
    try {
      const detail = typeof err.detailJson === "string" ? JSON.parse(err.detailJson) : err.detailJson;
      if (!group && detail?.group) group = String(detail.group);
      if (!bfId && detail?.bfId) bfId = String(detail.bfId);
    } catch { /* ignore malformed detailJson */ }
  }

  const trimmed = message.trim();
  if (trimmed.startsWith("{") && trimmed.endsWith("}")) {
    try {
      const parsed = JSON.parse(trimmed);
      if (parsed && typeof parsed === "object") {
        if (!group && parsed.group) group = String(parsed.group);
        if (!bfId && (parsed.bfId || parsed.elementId)) bfId = String(parsed.bfId || parsed.elementId);
        if (parsed.message) message = String(parsed.message);
      }
    } catch { /* keep original message */ }
  }

  return {
    group: group || "general",
    bfId: bfId || "",
    message: message || "Unknown error"
  };
}

function groupBuildErrors(errors) {
  const map = new Map();
  for (const raw of errors || []) {
    const info = parseBuildErrorInfo(raw);
    const key = `${info.group}\0${info.message}`;
    let entry = map.get(key);
    if (!entry) {
      entry = { group: info.group, message: info.message, count: 0, ids: [], idSet: new Set() };
      map.set(key, entry);
    }
    entry.count += 1;
    if (info.bfId && !entry.idSet.has(info.bfId)) {
      entry.idSet.add(info.bfId);
      entry.ids.push(info.bfId);
    }
  }
  return Array.from(map.values()).sort((a, b) => b.count - a.count || a.group.localeCompare(b.group));
}

function renderGroupedErrors(errors, openByDefault = false) {
  if (!errors || errors.length === 0) return "";
  const groups = groupBuildErrors(errors);
  const rowsHtml = groups.map((g) => {
    const sampleIds = g.ids.slice(0, 6);
    const remaining = g.ids.length - sampleIds.length;
    const idSuffix = sampleIds.length
      ? ` — <span class="error-group-ids">${escapeHtml(sampleIds.join(", "))}${remaining > 0 ? ` (+${remaining} more)` : ""}</span>`
      : "";
    return `<div class="error-group-row"><strong>${escapeHtml(g.group)}</strong> (${g.count}x): ${escapeHtml(g.message)}${idSuffix}</div>`;
  }).join("");

  return `
    <details class="error-groups-details"${openByDefault ? " open" : ""}>
      <summary>${errors.length} error${errors.length === 1 ? "" : "s"} across ${groups.length} group${groups.length === 1 ? "" : "s"}</summary>
      <div class="error-groups-scroll">${rowsHtml}</div>
    </details>
  `;
}

function formatDynPreview(rawText) {
  let dyn = null;
  try {
    dyn = JSON.parse(rawText);
  } catch {
    return rawText.slice(0, 8000);
  }

  const nodes = dyn?.nodes || dyn?.Nodes;
  if (!Array.isArray(nodes)) {
    return JSON.stringify(dyn, null, 2);
  }

  const connectors = dyn?.connectors || dyn?.Connectors || [];
  const graphName = dyn?.name || dyn?.Name || "Beamforge Dynamo Graph";
  const graphDesc = dyn?.description || dyn?.Description || "";
  const dynVersion = dyn?.view?.dynamo?.version || dyn?.View?.Dynamo?.Version || "2.x";

  const inputs = dyn?.inputs || dyn?.Inputs || [];
  let jobJsonText = null;
  const approvedInput = inputs.find((i) => (i?.name || i?.Name) === "ApprovedJobJson");
  if (approvedInput) {
    jobJsonText = approvedInput.value ?? approvedInput.Value ?? null;
  }
  if (!jobJsonText) {
    const strNode = nodes.find((n) => (n?.nodeType || n?.NodeType) === "StringInputNode" && typeof (n?.inputValue ?? n?.InputValue) === "string" && (n?.inputValue ?? n?.InputValue).includes("\"elements\""));
    if (strNode) jobJsonText = strNode.inputValue ?? strNode.InputValue;
  }

  let parsedJob = null;
  if (typeof jobJsonText === "string") {
    try { parsedJob = JSON.parse(jobJsonText); } catch { parsedJob = null; }
  }

  const sizeKb = (new Blob([rawText]).size / 1024).toFixed(1);
  const lines = [
    `Graph:      ${graphName}`,
    `Dynamo:     ${dynVersion} (${sizeKb} KB full .dyn file)`,
    `Nodes:      ${nodes.length} (${nodes.map((n) => n?.nodeType || n?.NodeType || "Node").join(", ")})`,
    `Connectors: ${connectors.length}`
  ];
  if (graphDesc) lines.push(`Notes:      ${graphDesc}`);

  if (parsedJob && Array.isArray(parsedJob.elements)) {
    const counts = new Map();
    for (const el of parsedJob.elements) {
      const cat = el?.category || "unknown";
      counts.set(cat, (counts.get(cat) || 0) + 1);
    }
    const sortedCounts = Array.from(counts.entries()).sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0]));

    lines.push("");
    lines.push(`Floor:      ${parsedJob.floorName || "—"} (elev ${parsedJob.levelElevationFt ?? 0} ft, height ${parsedJob.floorHeightFt ?? 10} ft)`);
    lines.push(`Units:      ${parsedJob.units || "feet-inches"}`);
    lines.push(`Elements:   ${parsedJob.elements.length} total`);
    if (sortedCounts.length) {
      lines.push("By Category:");
      for (const [cat, count] of sortedCounts) {
        lines.push(`  - ${cat}: ${count}`);
      }
    }

    const samplePayload = {
      jobId: parsedJob.jobId,
      action: parsedJob.action,
      floorName: parsedJob.floorName,
      levelElevationFt: parsedJob.levelElevationFt,
      floorHeightFt: parsedJob.floorHeightFt,
      units: parsedJob.units,
      transactionOrder: parsedJob.transactionOrder,
      elementSampleCount: `${Math.min(3, parsedJob.elements.length)} of ${parsedJob.elements.length}`,
      elements: parsedJob.elements.slice(0, 3)
    };
    lines.push("");
    lines.push("ApprovedJobJson Sample (unescaped):");
    lines.push(JSON.stringify(samplePayload, null, 2));
  } else {
    lines.push("");
    lines.push("Dynamo Graph Preview:");
    lines.push(JSON.stringify(dyn, null, 2).slice(0, 6000));
  }

  return lines.join("\n");
}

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

  $("buildRunsList").innerHTML = (builds || []).map((b, idx) => {
    const run = b.buildRun || {};
    const status = String(run.status || "unknown").toLowerCase();
    const statusCls = status === "succeeded" ? "badge-succeeded" : status === "failed" ? "badge-failed" : status === "running" ? "badge-running" : "";
    return `
      <div class="status-box build-run-card">
        <div class="build-run-header">
          <strong class="mono">${escapeHtml(run.id)}</strong>
          <span class="badge-status ${statusCls}">${escapeHtml(run.status)}</span>
          <span class="build-run-time">${escapeHtml(run.startedAt || "")}</span>
        </div>
        ${renderGroupedErrors(b.errors, idx === 0)}
      </div>
    `;
  }).join("") || `<div class="muted">No build runs yet.</div>`;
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

function applyOverlayZoom(nextZoom) {
  state.zoom = Math.max(0.4, Math.min(5.0, nextZoom));
  state.view.scale = state.baseFitScale * state.zoom;
  $("zoomLabel").textContent = `${Math.round(state.zoom * 100)}%`;
  drawOverlay();
}

$("btnZoomIn").onclick = () => applyOverlayZoom(state.zoom + 0.25);
$("btnZoomOut").onclick = () => applyOverlayZoom(state.zoom - 0.25);
$("btnZoomReset").onclick = () => fitOverlayToViewport();

window.addEventListener("resize", () => {
  if (isOverlayActive()) fitOverlayToViewport();
  else state.needsFit = true;
});

if (typeof ResizeObserver !== "undefined") {
  const stage = $("canvasStage");
  if (stage) {
    new ResizeObserver(() => {
      if (isOverlayActive()) fitOverlayToViewport();
      else state.needsFit = true;
    }).observe(stage);
  }
}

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
    $("dynPreview").textContent = formatDynPreview(dynText);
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
    $("dynPreview").textContent = formatDynPreview(text);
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
