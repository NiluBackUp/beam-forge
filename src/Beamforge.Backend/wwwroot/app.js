const state = {
  projects: [],
  floors: [],
  activeProjectId: null,
  activeFloorId: null,
  activePlan: null,
  planImage: null,
  calibration: null,
  verification: null,
  elements: [],
  selectedElementId: null,
  zoom: 1.0,
  baseFitScale: 18.0,
  view: { cxFt: 18.0, cyFt: 14.0, scale: 18.0 },
  overlayViewport: { width: 1200, height: 820, dpr: 1 },
  needsFit: true,
  dragging: null,
  visibleLayers: new Set(["underlay", "wall", "door", "window", "opening", "column", "beam", "footing", "slab", "stair", "furniture", "fixture"])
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
  if ($("setRevitLibraryDir")) $("setRevitLibraryDir").value = s.revitLibraryDir || "";
  await refreshLibraryLink();
}

async function refreshLibraryLink() {
  const box = $("libraryLinkBox");
  if (!box) return null;
  try {
    const lib = await api("/api/library/status");
    box.innerHTML = lib.linked
      ? `<strong>Linked:</strong> <code>${escapeHtml(lib.effectivePath)}</code> · ${lib.totalRfaFiles} .rfa families · Curated SHA-256 valid: <strong>${lib.curatedValid}/${lib.curatedTotal}</strong>`
      : `<strong>Not Linked:</strong> Set <code>Revit Family Library Folder</code> to <code>D:\\New folder (2)\\beam-forge\\revit libs us</code> and save.`;
    return lib;
  } catch (err) {
    box.textContent = `Library check error: ${err.message}`;
    return null;
  }
}

let _progressTimer = null;
function stopProgressPolling() {
  if (_progressTimer) { clearInterval(_progressTimer); _progressTimer = null; }
}

function renderProgressSnapshot(prefix, snap) {
  const panel = $(`${prefix}ProgressPanel`);
  const phaseEl = $(`${prefix}ProgressPhase`);
  const pctEl = $(`${prefix}ProgressPct`);
  const barEl = $(`${prefix}ProgressBar`);
  const stepsEl = $(`${prefix}ProgressSteps`);
  if (!panel || !phaseEl || !pctEl || !barEl || !stepsEl) return;

  panel.classList.remove("hidden");
  phaseEl.textContent = snap.phase || "Working...";
  const pct = Math.max(0, Math.min(100, Number(snap.percent) || 0));
  pctEl.textContent = `${pct}%`;
  barEl.style.width = `${pct}%`;
  barEl.className = "ai-progress-bar";
  if (!snap.running) {
    if (snap.verdict === "error") barEl.classList.add("error");
    else if (snap.verdict === "warnings") barEl.classList.add("warn");
    else barEl.classList.add("done");
  }

  const iconFor = (st) => st === "done" ? "✓" : st === "warn" ? "⚠" : st === "error" ? "✕" : "⏳";
  stepsEl.innerHTML = (snap.steps || []).map((st) =>
    `<li class="step-${escapeHtml(st.status || "running")}"><span>${iconFor(st.status)}</span><span>${escapeHtml(st.label)}${st.timestamp ? ` <span class="muted">(${escapeHtml(st.timestamp)})</span>` : ""}</span></li>`
  ).join("");
}

function startProgressPolling(floorId, prefix, initialLabel) {
  stopProgressPolling();
  renderProgressSnapshot(prefix, {
    running: true,
    phase: initialLabel,
    percent: 6,
    verdict: "running",
    steps: [{ label: initialLabel, status: "running", timestamp: "" }]
  });
  _progressTimer = setInterval(async () => {
    try {
      const snap = await api(`/api/floors/${floorId}/progress`);
      renderProgressSnapshot(prefix, snap);
      if (!snap.running) stopProgressPolling();
    } catch { /* ignore transient poll failure */ }
  }, 300);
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
  const [plans, extRes, elemItems, builds, calResp] = await Promise.all([
    api(`/api/floors/${state.activeFloorId}/plans`),
    api(`/api/floors/${state.activeFloorId}/extractions`),
    api(`/api/floors/${state.activeFloorId}/elements`),
    api(`/api/floors/${state.activeFloorId}/builds`),
    api(`/api/floors/${state.activeFloorId}/calibration`).catch(() => ({ calibrated: false, calibration: null }))
  ]);
  state.calibration = calResp?.calibrated ? calResp.calibration : null;
  updateCalibrationBanner();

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
    img.src = `/api/plans/${state.activePlan.id}/image?v=${encodeURIComponent(state.activePlan.id)}_${Date.now()}`;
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
  const exts = (extRes.extractions || []).slice().sort((a, b) =>
    String(a.createdAt || "").localeCompare(String(b.createdAt || ""))
  );
  const p1 = exts.filter((e) => e.passNumber === 1).pop();
  const p2 = exts.filter((e) => e.passNumber === 2).pop();
  const p3 = exts.filter((e) => e.passNumber === 3).pop();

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

function getActivePlanTransform() {
  const tfApi = window.BeamforgeTransform;
  if (!tfApi) return null;
  if (state.calibration && state.calibration.pixelsPerFoot > 0) {
    return tfApi.createPlanTransform({
      pixelsPerFoot: state.calibration.pixelsPerFoot,
      originPx: { x: state.calibration.originXPx, y: state.calibration.originYPx },
      imageSizePx: { width: state.calibration.imageWPx, height: state.calibration.imageHPx },
      rotationDeg: state.calibration.rotationDeg || 0,
      flipY: Boolean(state.calibration.flipY)
    });
  }
  const s = state.verification?.extraction?.scale;
  if (s && s.pixelsPerFoot > 0 && s.originPx && s.imageSizePx) {
    return tfApi.createPlanTransform(s);
  }
  return null;
}

function updateCalibrationBanner() {
  const banner = $("calibrationBanner");
  if (!banner) return;
  const tr = getActivePlanTransform();
  if (!state.activePlan) {
    banner.textContent = "Upload a floor plan in Revit 2024 to calibrate (read-only preview here).";
    banner.className = "status-box muted";
    banner.style.borderColor = "";
  } else if (tr) {
    const src = state.calibration?.confirmed ? "confirmed" : (state.calibration?.source || "AI-proposed");
    banner.textContent = `Calibrated (${src}, read-only): ${tr.pixelsPerFoot.toFixed(2)} px/ft · origin (${tr.originPx.x.toFixed(1)}, ${tr.originPx.y.toFixed(1)}) px · rot ${tr.rotationDeg.toFixed(1)}°`;
    banner.className = "status-box";
    banner.style.borderColor = "";
  } else {
    banner.textContent = "Calibration required: missing originPx / pixelsPerFoot. Calibrate and approve inside the Revit 2024 Beamforge panel (silent defaults disabled).";
    banner.className = "status-box";
    banner.style.borderColor = "var(--danger)";
  }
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
    const tr = getActivePlanTransform();
    if (tr) {
      const imgW = state.planImage.naturalWidth || state.planImage.width || 1200;
      const imgH = state.planImage.naturalHeight || state.planImage.height || 820;
      const ib = tr.imageBoundsWorld(imgW, imgH);
      if (ib) {
        return { minX: ib.minX, minY: ib.minY, maxX: ib.maxX, maxY: ib.maxY, width: Math.max(1, ib.maxX - ib.minX), height: Math.max(1, ib.maxY - ib.minY), hasElements: false };
      }
    }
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
  const planTr = getActivePlanTransform();
  const scale = state.view.scale || 1;

  ctx.save();
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  ctx.clearRect(0, 0, width, height);

  ctx.fillStyle = "#f8fafc";
  ctx.fillRect(0, 0, width, height);

  if (state.planImage && state.visibleLayers.has("underlay") && planTr) {
    const imgW = state.planImage.naturalWidth || state.planImage.width;
    const imgH = state.planImage.naturalHeight || state.planImage.height;
    const ib = planTr.imageBoundsWorld(imgW, imgH);
    const tl = worldToScreen(ib.topLeft.x, ib.topLeft.y);
    const drawW = ib.widthFt * scale;
    const drawH = ib.heightFt * scale;
    ctx.save();
    ctx.globalAlpha = 0.92;
    ctx.translate(tl.x, tl.y);
    if (planTr.rotationDeg) ctx.rotate((planTr.rotationDeg * Math.PI) / 180);
    ctx.drawImage(state.planImage, 0, 0, drawW, drawH);
    ctx.restore();
    ctx.strokeStyle = "rgba(71,85,105,0.45)";
    ctx.lineWidth = 1;
    ctx.strokeRect(tl.x, tl.y, drawW, drawH);
  } else {
    const step = 32;
    ctx.strokeStyle = "#e2e8f0";
    ctx.lineWidth = 1;
    for (let x = 0; x < width; x += step) {
      ctx.beginPath(); ctx.moveTo(x, 0); ctx.lineTo(x, height); ctx.stroke();
    }
    for (let y = 0; y < height; y += step) {
      ctx.beginPath(); ctx.moveTo(0, y); ctx.lineTo(width, y); ctx.stroke();
    }
    if (!planTr) {
      ctx.fillStyle = "#fef2f2";
      ctx.fillRect(16, 16, Math.min(width - 32, 620), 68);
      ctx.strokeStyle = "#dc2626";
      ctx.lineWidth = 2;
      ctx.strokeRect(16, 16, Math.min(width - 32, 620), 68);
      ctx.fillStyle = "#991b1b";
      ctx.font = "bold 14px Segoe UI, sans-serif";
      ctx.fillText("Calibration Required — Plan Underlay Hidden", 32, 42);
      ctx.font = "12px Segoe UI, sans-serif";
      ctx.fillStyle = "#7f1d1d";
      ctx.fillText("Missing originPx / pixelsPerFoot. Calibrate and approve inside the Revit 2024 Beamforge panel.", 32, 64);
    }
  }

  const showTags = state.visibleLayers.has("tags");
  const wallsById = new Map();
  let bMinX = Infinity, bMinY = Infinity, bMaxX = -Infinity, bMaxY = -Infinity;
  const activeElements = state.elements.filter((el) => !el.floorId || el.floorId === state.activeFloorId);
  for (const el of activeElements) {
    if (el.category === "wall") {
      wallsById.set(el.id, el);
      const wg = el.geometry || {};
      if (wg.startFt && wg.endFt) {
        bMinX = Math.min(bMinX, wg.startFt.x, wg.endFt.x);
        bMaxX = Math.max(bMaxX, wg.startFt.x, wg.endFt.x);
        bMinY = Math.min(bMinY, wg.startFt.y, wg.endFt.y);
        bMaxY = Math.max(bMaxY, wg.startFt.y, wg.endFt.y);
      }
    }
  }
  const bCx = Number.isFinite(bMinX) ? (bMinX + bMaxX) * 0.5 : 0;
  const bCy = Number.isFinite(bMinY) ? (bMinY + bMaxY) * 0.5 : 0;

  // Pass 1: Optional room fills (hidden by default — annotations removed until toggled on)
  if (state.visibleLayers.has("room")) {
    for (const el of activeElements) {
      if (el.category !== "room") continue;
      const selected = el.id === state.selectedElementId;
      const g = el.geometry || {};
      if (!Array.isArray(g.polygonFt) || g.polygonFt.length < 3) continue;
      ctx.fillStyle = selected ? "rgba(56,189,248,0.20)" : "rgba(14,165,233,0.06)";
      ctx.strokeStyle = selected ? "#0284c7" : "rgba(14,165,233,0.32)";
      ctx.lineWidth = selected ? 2 : 1;
      ctx.beginPath();
      g.polygonFt.forEach((pt, idx) => {
        const sp = worldToScreen(pt.x, pt.y);
        if (idx === 0) ctx.moveTo(sp.x, sp.y); else ctx.lineTo(sp.x, sp.y);
      });
      ctx.closePath();
      ctx.fill();
      ctx.stroke();
    }
  }

  // Pass 2: Revit Basic Wall graphics (butt-ended flush to column faces, crisp cut lines, semi-transparent poché so CAD underlay shows through!)
  for (const el of activeElements) {
    const cat = el.category;
    if ((cat !== "wall" && cat !== "beam" && cat !== "stair") || !state.visibleLayers.has(cat)) continue;
    const selected = el.id === state.selectedElementId;
    const g = el.geometry || {};
    if (!g.startFt || !g.endFt) continue;
    const s = worldToScreen(g.startFt.x, g.startFt.y);
    const e = worldToScreen(g.endFt.x, g.endFt.y);

    if (cat === "wall") {
      const thickIn = Number(el.parameters?.thicknessIn || (g.kind === "external" ? 10 : 5));
      const pxThick = Math.max(3, (thickIn / 12) * scale);
      ctx.save();
      ctx.lineCap = "butt";
      ctx.strokeStyle = selected ? "#d97706" : "#0f172a";
      ctx.lineWidth = pxThick;
      ctx.beginPath(); ctx.moveTo(s.x, s.y); ctx.lineTo(e.x, e.y); ctx.stroke();

      ctx.strokeStyle = selected ? "rgba(254,243,199,0.88)" : g.kind === "external" ? "rgba(180,192,208,0.68)" : "rgba(214,221,230,0.68)";
      ctx.lineWidth = Math.max(1.2, pxThick - 2.2);
      ctx.beginPath(); ctx.moveTo(s.x, s.y); ctx.lineTo(e.x, e.y); ctx.stroke();
      ctx.restore();
    } else {
      ctx.strokeStyle = selected ? "#d97706" : cat === "beam" ? "#7e22ce" : "#0891b2";
      ctx.lineWidth = selected ? 4 : 2;
      ctx.beginPath(); ctx.moveTo(s.x, s.y); ctx.lineTo(e.x, e.y); ctx.stroke();
    }
  }

  // Pass 3: Exact Revit library family plan symbols (Square Concrete Columns, Single-Panel Doors, Double/Single-Hung/Fixed Windows)
  for (const el of activeElements) {
    const cat = el.category;
    const layerKey = cat === "fixture" ? "furniture" : cat;
    if (cat === "wall" || cat === "beam" || cat === "stair" || cat === "room") continue;
    if (!state.visibleLayers.has(layerKey)) continue;
    const selected = el.id === state.selectedElementId;
    const g = el.geometry || {};
    if (!g.centerFt) continue;
    const sc = worldToScreen(g.centerFt.x, g.centerFt.y);

    if (cat === "column") {
      // Revit Concrete-Rectangular-Column (square matching exterior wall width, dark cut border + diagonal cross hatch)
      const wPx = Math.max(6, (Number(el.parameters?.widthIn || 10) / 12) * scale);
      const dPx = Math.max(6, (Number(el.parameters?.depthIn || 10) / 12) * scale);
      const x0 = sc.x - wPx / 2, y0 = sc.y - dPx / 2;
      ctx.save();
      ctx.fillStyle = selected ? "#fef3c7" : "#64748b";
      ctx.strokeStyle = selected ? "#d97706" : "#0f172a";
      ctx.lineWidth = 1.5;
      ctx.fillRect(x0, y0, wPx, dPx);
      ctx.strokeRect(x0, y0, wPx, dPx);
      // Subtle concrete/structural X diagonal inside square column
      ctx.strokeStyle = "rgba(15,23,42,0.45)";
      ctx.lineWidth = 0.8;
      ctx.beginPath();
      ctx.moveTo(x0, y0); ctx.lineTo(x0 + wPx, y0 + dPx);
      ctx.moveTo(x0 + wPx, y0); ctx.lineTo(x0, y0 + dPx);
      ctx.stroke();
      ctx.restore();
    } else if (cat === "door" || cat === "window" || cat === "opening") {
      const host = wallsById.get(g.hostWallBfId);
      const openFt = Math.max(1.5, Number(el.parameters?.widthIn || 36) / 12);
      const widthPx = openFt * scale;
      const halfPx = widthPx / 2;
      let ux = 1, uy = 0;
      if (host?.geometry?.startFt && host?.geometry?.endFt) {
        const hs = host.geometry.startFt, he = host.geometry.endFt;
        const hLen = Math.hypot(he.x - hs.x, he.y - hs.y) || 1;
        ux = (he.x - hs.x) / hLen;
        uy = (he.y - hs.y) / hLen;
      }
      const nx = -uy, ny = ux;
      const wallThickPx = Math.max(4, (Number(host?.parameters?.thicknessIn || 10) / 12) * scale);
      const halfWall = wallThickPx / 2;
      const a = { x: sc.x - ux * halfPx, y: sc.y - uy * halfPx };
      const b = { x: sc.x + ux * halfPx, y: sc.y + uy * halfPx };

      ctx.save();
      // Cut clean opening gap through the host wall (white break erasing wall poché)
      ctx.strokeStyle = "#f8fafc";
      ctx.lineWidth = wallThickPx + 1.2;
      ctx.lineCap = "butt";
      ctx.beginPath(); ctx.moveTo(a.x, a.y); ctx.lineTo(b.x, b.y); ctx.stroke();

      // Draw thin wall jamb cap lines at both edges of the opening
      ctx.strokeStyle = selected ? "#d97706" : "#0f172a";
      ctx.lineWidth = 1.2;
      ctx.beginPath();
      ctx.moveTo(a.x - nx * halfWall, a.y - ny * halfWall); ctx.lineTo(a.x + nx * halfWall, a.y + ny * halfWall);
      ctx.moveTo(b.x - nx * halfWall, b.y - ny * halfWall); ctx.lineTo(b.x + nx * halfWall, b.y + ny * halfWall);
      ctx.stroke();

      if (cat === "window") {
        // Authentic Revit Window plan symbol (Window-Double-Hung / Single-Hung / Fixed): sill lines + double glazing lines
        ctx.strokeStyle = selected ? "#d97706" : "#0f172a";
        ctx.lineWidth = 1.0;
        ctx.beginPath();
        // Outer & inner sill lines
        ctx.moveTo(a.x - nx * halfWall, a.y - ny * halfWall); ctx.lineTo(b.x - nx * halfWall, b.y - ny * halfWall);
        ctx.moveTo(a.x + nx * halfWall, a.y + ny * halfWall); ctx.lineTo(b.x + nx * halfWall, b.y + ny * halfWall);
        ctx.stroke();
        // Center double glazing glass panes
        ctx.strokeStyle = selected ? "#d97706" : "#0284c7";
        ctx.lineWidth = 1.1;
        const paneOff = Math.max(1.2, wallThickPx * 0.14);
        ctx.beginPath();
        ctx.moveTo(a.x - nx * paneOff, a.y - ny * paneOff); ctx.lineTo(b.x - nx * paneOff, b.y - ny * paneOff);
        ctx.moveTo(a.x + nx * paneOff, a.y + ny * paneOff); ctx.lineTo(b.x + nx * paneOff, b.y + ny * paneOff);
        ctx.stroke();
      } else if (cat === "door") {
        // Authentic Revit Door plan symbol: orient swing arc INWARD toward building centroid so exterior doors never swing outside!
        const toCenterX = bCx - g.centerFt.x;
        const toCenterY = bCy - g.centerFt.y;
        const inwardSign = (nx * toCenterX + ny * toCenterY) >= 0 ? 1 : -1;
        const snx = nx * inwardSign;
        const sny = ny * inwardSign;

        const hinge = { x: a.x + snx * halfWall, y: a.y + sny * halfWall };
        const tip = { x: hinge.x + snx * widthPx, y: hinge.y + sny * widthPx };
        const leafThick = Math.max(2.0, (1.75 / 12) * scale);

        // Door leaf panel rectangle
        ctx.fillStyle = selected ? "#fef3c7" : "#f1f5f9";
        ctx.strokeStyle = selected ? "#d97706" : "#0f172a";
        ctx.lineWidth = 1.1;
        ctx.beginPath();
        ctx.moveTo(hinge.x, hinge.y);
        ctx.lineTo(hinge.x + ux * leafThick, hinge.y + uy * leafThick);
        ctx.lineTo(tip.x + ux * leafThick, tip.y + uy * leafThick);
        ctx.lineTo(tip.x, tip.y);
        ctx.closePath();
        ctx.fill();
        ctx.stroke();

        // Thin Revit 90° door swing arc
        const startAng = Math.atan2(uy, ux);
        const endAng = Math.atan2(sny, snx);
        let diff = endAng - startAng;
        while (diff > Math.PI) diff -= Math.PI * 2;
        while (diff < -Math.PI) diff += Math.PI * 2;
        ctx.strokeStyle = selected ? "#d97706" : "rgba(15,23,42,0.55)";
        ctx.lineWidth = 0.85;
        ctx.beginPath();
        ctx.arc(hinge.x, hinge.y, widthPx, startAng, endAng, diff < 0);
        ctx.stroke();
      }
      ctx.restore();
    } else {
      ctx.fillStyle = selected ? "#d97706" : cat === "footing" ? "#dc2626" : "#ca8a04";
      ctx.beginPath();
      ctx.arc(sc.x, sc.y, selected ? 6 : 4, 0, Math.PI * 2);
      ctx.fill();
    }
  }

  // Pass 4: Revit-library style annotation tag badges (Room Tag, Door Tag, Window Tag, Wall Tag, Column Tag)
  if (showTags) {
    const drawTagPill = (x, y, text, bg, border, fg, subText = null) => {
      ctx.save();
      ctx.font = "bold 9px Segoe UI, sans-serif";
      const tw = ctx.measureText(text).width;
      const sw = subText ? (ctx.font = "8px Consolas, monospace", ctx.measureText(subText).width) : 0;
      const bw = Math.max(tw, sw) + 10;
      const bh = subText ? 23 : 14;
      const rx = x - bw / 2;
      const ry = y - bh / 2;
      ctx.fillStyle = bg;
      ctx.strokeStyle = border;
      ctx.lineWidth = 1.1;
      ctx.beginPath();
      ctx.roundRect ? ctx.roundRect(rx, ry, bw, bh, 3) : ctx.rect(rx, ry, bw, bh);
      ctx.fill();
      ctx.stroke();
      ctx.fillStyle = fg;
      ctx.textAlign = "center";
      ctx.textBaseline = "middle";
      ctx.font = "bold 9px Segoe UI, sans-serif";
      ctx.fillText(text, x, subText ? y - 4.5 : y + 0.5);
      if (subText) {
        ctx.font = "8px Consolas, monospace";
        ctx.fillText(subText, x, y + 6);
      }
      ctx.restore();
    };

    for (const el of activeElements) {
      const cat = el.category;
      const g = el.geometry || {};
      if (cat === "room" && state.visibleLayers.has("room") && g.centerFt) {
        const sc = worldToScreen(g.centerFt.x, g.centerFt.y);
        drawTagPill(sc.x, sc.y, el.parameters?.name || el.id, "rgba(255,255,255,0.92)", "#0284c7", "#0f172a", el.id);
      } else if (cat === "door" && state.visibleLayers.has("door") && g.centerFt) {
        const sc = worldToScreen(g.centerFt.x, g.centerFt.y);
        drawTagPill(sc.x, sc.y - 10, el.bfCode || "D", "rgba(240,253,244,0.95)", "#16a34a", "#14532d");
      } else if (cat === "window" && state.visibleLayers.has("window") && g.centerFt) {
        const sc = worldToScreen(g.centerFt.x, g.centerFt.y);
        drawTagPill(sc.x, sc.y + 10, el.bfCode || "W", "rgba(240,249,255,0.95)", "#0284c7", "#0c4a6e");
      } else if (cat === "wall" && state.visibleLayers.has("wall") && g.startFt && g.endFt && scale >= 10) {
        const s = worldToScreen(g.startFt.x, g.startFt.y);
        const e = worldToScreen(g.endFt.x, g.endFt.y);
        if (Math.hypot(e.x - s.x, e.y - s.y) >= 85) {
          const mx = (s.x + e.x) / 2, my = (s.y + e.y) / 2;
          const thk = Number(el.parameters?.thicknessIn || 0);
          if (thk > 0) drawTagPill(mx, my, `${thk}"`, "rgba(15,23,42,0.82)", "#64748b", "#f8fafc");
        }
      } else if (cat === "column" && state.visibleLayers.has("column") && g.centerFt && scale >= 11) {
        const sc = worldToScreen(g.centerFt.x, g.centerFt.y);
        drawTagPill(sc.x + 12, sc.y - 8, "C", "rgba(254,242,242,0.92)", "#dc2626", "#7f1d1d");
      }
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

function parseBuildErrorList(err) {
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
  const jsonStart = trimmed.indexOf("{");
  if (jsonStart >= 0 && trimmed.endsWith("}")) {
    const jsonSlice = trimmed.slice(jsonStart);
    try {
      const parsed = JSON.parse(jsonSlice);
      if (parsed && typeof parsed === "object") {
        if (Array.isArray(parsed.errors) && parsed.errors.length > 0) {
          return parsed.errors.map((inner) => ({
            group: String(inner?.group || group || "bridge"),
            bfId: String(inner?.bfId || inner?.elementId || ""),
            message: String(inner?.message || "Bridge error")
          }));
        }
        if (!group && parsed.group) group = String(parsed.group);
        if (!bfId && (parsed.bfId || parsed.elementId)) bfId = String(parsed.bfId || parsed.elementId);
        if (parsed.message) message = String(parsed.message);
        else if (parsed.error) message = String(parsed.error);
      }
    } catch { /* keep original message */ }
  }

  return [{
    group: group || "general",
    bfId: bfId || "",
    message: message || "Unknown error"
  }];
}

function groupBuildErrors(errors) {
  const map = new Map();
  let totalCount = 0;
  for (const raw of errors || []) {
    for (const info of parseBuildErrorList(raw)) {
      totalCount += 1;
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
  }
  return { totalCount, groups: Array.from(map.values()).sort((a, b) => b.count - a.count || a.group.localeCompare(b.group)) };
}

function renderGroupedErrors(errors, openByDefault = false) {
  if (!errors || errors.length === 0) return "";
  const { totalCount, groups } = groupBuildErrors(errors);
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
      <summary>${totalCount} error${totalCount === 1 ? "" : "s"} across ${groups.length} group${groups.length === 1 ? "" : "s"}</summary>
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
  const buildBtn = $("btnBuildFloor");
  if (total === 0) {
    banner.textContent = "No elements extracted yet.";
    if (buildBtn) buildBtn.disabled = true;
  } else if (unapproved > 0) {
    banner.textContent = `Build locked: ${unapproved} of ${total} elements still require explicit coordinate approval in the Revit 2024 panel.`;
    if (buildBtn) buildBtn.disabled = true;
  } else {
    banner.textContent = `Ready in Revit 2024 panel: all ${total} elements approved.`;
    if (buildBtn) buildBtn.disabled = false;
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
  $("btnRunExtract").disabled = true;
  startProgressPolling(state.activeFloorId, "extract", "Starting plan extraction & AI checks...");
  try {
    $("extractProgress").textContent = "Running extraction, solid-wall unification, square columns, rooms & geometry checks...";
    const res = await api(`/api/plans/${state.activePlan.id}/extract?force=true`, { method: "POST" });
    stopProgressPolling();
    try { renderProgressSnapshot("extract", await api(`/api/floors/${state.activeFloorId}/progress`)); } catch {}
    if (res.multiLevelDetected) {
      $("extractProgress").textContent = "Split side-by-side CAD plan: Right -> Level 1 (0'-0\"), Left -> Level 2.";
      toast("Multi-plan CAD split: Right -> Level 1, Left -> Level 2.");
      await loadFloors();
    } else {
      $("extractProgress").textContent = "Extraction and verification complete.";
      toast("Three-pass verification complete.");
      await loadFloorState();
    }
    switchTab("overlay");
  } catch (err) {
    stopProgressPolling();
    try { renderProgressSnapshot("extract", await api(`/api/floors/${state.activeFloorId}/progress`)); } catch {}
    $("extractProgress").textContent = `Extraction error: ${err.message}`;
    toast(err.message, true);
  } finally {
    $("btnRunExtract").disabled = false;
  }
};

if ($("btnApproveFloor")) {
  $("btnApproveFloor").onclick = async () => {
    try {
      const res = await api(`/api/floors/${state.activeFloorId}/approve`, { method: "POST" });
      toast(`Approved ${res.approvedCount} elements.`);
      await loadFloorState();
    } catch (err) {
      toast(err.message, true);
    }
  };
}

if ($("btnVerifyBeforeBuild")) {
  $("btnVerifyBeforeBuild").onclick = async () => {
    if (!state.activeFloorId) return;
    $("btnVerifyBeforeBuild").disabled = true;
    const summaryEl = $("buildVerifySummary");
    if (summaryEl) { summaryEl.classList.add("hidden"); summaryEl.innerHTML = ""; }
    startProgressPolling(state.activeFloorId, "build", "Checking linked Revit library & build sequence...");
    try {
      const res = await api(`/api/floors/${state.activeFloorId}/verify-before-build`, { method: "POST" });
      stopProgressPolling();
      try { renderProgressSnapshot("build", await api(`/api/floors/${state.activeFloorId}/progress`)); } catch {}
      if (summaryEl) {
        const ai = res.aiReview || {};
        const steps = Array.isArray(ai.thinkingSteps) ? ai.thinkingSteps : [];
        const warns = Array.isArray(res.warnings) ? res.warnings : [];
        const recs = Array.isArray(ai.recommendations) ? ai.recommendations : [];
        summaryEl.innerHTML = `
          <div><strong>AI Pre-Build Verdict:</strong> ${escapeHtml(String(res.verdict || "ready").toUpperCase())} ${ai.confidence != null ? `(${Math.round(ai.confidence * 100)}% confidence)` : ""}</div>
          ${steps.length ? `<div style="margin-top:4px"><strong>AI Thinking:</strong><ul>${steps.map((x) => `<li>${escapeHtml(x)}</li>`).join("")}</ul></div>` : ""}
          ${warns.length ? `<div style="margin-top:4px;color:#fde047"><strong>Warnings:</strong><ul>${warns.map((x) => `<li>${escapeHtml(x)}</li>`).join("")}</ul></div>` : ""}
          ${recs.length ? `<div style="margin-top:4px;color:#7dd3fc"><strong>Recommendations:</strong><ul>${recs.map((x) => `<li>${escapeHtml(x)}</li>`).join("")}</ul></div>` : ""}
        `;
        summaryEl.classList.remove("hidden");
      }
      toast(res.verdict === "ready" ? "AI pre-build verification passed!" : "Verification finished with warnings.");
    } catch (err) {
      stopProgressPolling();
      toast(err.message, true);
    } finally {
      $("btnVerifyBeforeBuild").disabled = false;
    }
  };
}

if ($("btnBuildFloor")) {
  $("btnBuildFloor").onclick = async () => {
    $("btnBuildFloor").disabled = true;
    startProgressPolling(state.activeFloorId, "build", "Starting Revit 2024 build (Columns → Walls → Doors & Windows)...");
    try {
      const res = await api(`/api/floors/${state.activeFloorId}/build`, { method: "POST" });
      stopProgressPolling();
      try { renderProgressSnapshot("build", await api(`/api/floors/${state.activeFloorId}/progress`)); } catch {}
      toast(res.bridgeResponse?.ok ? "Floor built in Revit 2024!" : "Build returned errors — check Build Runs.");
      const dynText = await (await fetch(`/api/floors/${state.activeFloorId}/dyn`)).text();
      $("dynPreview").textContent = formatDynPreview(dynText);
      await loadFloorState();
    } catch (err) {
      stopProgressPolling();
      toast(err.message, true);
    } finally {
      $("btnBuildFloor").disabled = false;
    }
  };
}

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
      pyRevitRoutesPort: Number($("setRoutesPort").value),
      revitLibraryDir: $("setRevitLibraryDir") ? $("setRevitLibraryDir").value.trim() : ""
    };
    if ($("setGeminiKey").value.trim()) payload.geminiApiKey = $("setGeminiKey").value.trim();
    await api("/api/settings", { method: "PUT", headers: { "Content-Type": "application/json" }, body: JSON.stringify(payload) });
    $("setGeminiKey").value = "";
    toast("Settings saved locally to .env");
    await refreshLibraryLink();
    await refreshHealth();
  } catch (err) {
    toast(err.message, true);
  }
};

$("btnRefreshHealth").onclick = refreshHealth;
async function loadLessons() {
  const list = $("lessonsList");
  if (!list) return;
  try {
    const items = await api("/api/lessons");
    list.innerHTML = items.length
      ? items.map((l) => `<li><strong>${escapeHtml(l.floorPlanRef)}</strong>: ${escapeHtml(l.mistake)} — <em>Rule:</em> ${escapeHtml(l.ruleAdded)}</li>`).join("")
      : `<li class="muted">No database lessons recorded yet (see lessons-learned.md).</li>`;
  } catch (err) {
    list.innerHTML = `<li class="muted">Could not load lessons: ${escapeHtml(err.message)}</li>`;
  }
}

if ($("btnVerifyModel")) {
  $("btnVerifyModel").onclick = async () => {
    try {
      const res = await api("/api/gemini/verify-model");
      $("healthOutput").textContent = JSON.stringify(res, null, 2);
      toast(res.ok ? `Gemini model verified: ${res.model}` : res.message, !res.ok);
    } catch (err) {
      toast(err.message, true);
    }
  };
}

if ($("btnClearBuildRuns")) {
  $("btnClearBuildRuns").onclick = async () => {
    if (!state.activeFloorId) return;
    try {
      const cnt = await api(`/api/floors/${state.activeFloorId}/builds/count`);
      if (!cnt.count) { toast("No build runs to clear for this floor."); return; }
      const ok = window.confirm(`Delete EXACTLY ${cnt.count} build run record(s) for this floor? This cannot be undone.`);
      if (!ok) return;
      toast(`Confirmed count (${cnt.count}). Use the Revit 2024 panel (bridge token required) to execute destructive history deletion.`);
    } catch (err) {
      toast(err.message, true);
    }
  };
}

if ($("btnCheckLibrary")) {
  $("btnCheckLibrary").onclick = async () => {
    const lib = await refreshLibraryLink();
    if (lib) $("healthOutput").textContent = JSON.stringify(lib, null, 2);
  };
}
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
  await loadLessons();
  await loadProjects();
})();
