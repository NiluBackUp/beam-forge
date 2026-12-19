// Beamforge single shared plan <-> world coordinate transform.
// Mirrors src/Beamforge.Core/Geometry/PlanTransform.cs and revit/Beamforge.extension/lib/beamforge/transform.py.
// Never invents silent origin (e.g. 60,60) or scale defaults (e.g. 24 px/ft).

function createPlanTransform(scale) {
  if (!scale) return null;
  const pxPerFt = Number(scale.pixelsPerFoot);
  const origin = scale.originPx;
  const imgSize = scale.imageSizePx;
  if (!(pxPerFt > 0) || !origin || !Number.isFinite(Number(origin.x)) || !Number.isFinite(Number(origin.y))) {
    return null;
  }
  const ox = Number(origin.x);
  const oy = Number(origin.y);
  const rotDeg = Number(scale.rotationDeg) || 0;
  const flipY = Boolean(scale.flipY);
  const rad = (rotDeg * Math.PI) / 180;
  const cos = Math.cos(rad);
  const sin = Math.sin(rad);

  const imageToWorld = (ix, iy) => {
    const dx = (Number(ix) - ox) / pxPerFt;
    const rawDy = (Number(iy) - oy) / pxPerFt;
    const dy = flipY ? -rawDy : rawDy;
    return {
      x: dx * cos + dy * sin,
      y: -dx * sin + dy * cos
    };
  };

  const worldToImage = (wx, wy) => {
    const x = Number(wx);
    const y = Number(wy);
    const rx = x * cos - y * sin;
    const ry = x * sin + y * cos;
    const dy = flipY ? -ry : ry;
    return {
      x: ox + rx * pxPerFt,
      y: oy + dy * pxPerFt
    };
  };

  const imageBoundsWorld = (fallbackW = 0, fallbackH = 0) => {
    const w = Number(imgSize?.width) || Number(fallbackW) || 0;
    const h = Number(imgSize?.height) || Number(fallbackH) || 0;
    if (!(w > 0 && h > 0)) return null;
    const corners = [
      imageToWorld(0, 0),
      imageToWorld(w, 0),
      imageToWorld(w, h),
      imageToWorld(0, h)
    ];
    return {
      minX: Math.min(...corners.map((c) => c.x)),
      maxX: Math.max(...corners.map((c) => c.x)),
      minY: Math.min(...corners.map((c) => c.y)),
      maxY: Math.max(...corners.map((c) => c.y)),
      topLeft: corners[0],
      widthFt: w / pxPerFt,
      heightFt: h / pxPerFt
    };
  };

  return {
    pixelsPerFoot: pxPerFt,
    originPx: { x: ox, y: oy },
    imageSizePx: imgSize ? { width: Number(imgSize.width), height: Number(imgSize.height) } : null,
    rotationDeg: rotDeg,
    flipY,
    imageToWorld,
    worldToImage,
    imageBoundsWorld
  };
}

function calibrateFromTwoPoints(p1Px, p2Px, realDistanceFt, originPx = null, imageSizePx = null) {
  const dx = Number(p2Px.x) - Number(p1Px.x);
  const dy = Number(p2Px.y) - Number(p1Px.y);
  const distPx = Math.hypot(dx, dy);
  const distFt = Number(realDistanceFt);
  if (!(distPx > 1) || !(distFt > 0)) {
    throw new Error("Calibration requires two distinct points and a positive real distance in feet.");
  }
  const pixelsPerFoot = distPx / distFt;
  const effOrigin = originPx || { x: Number(p1Px.x), y: Number(p1Px.y) };
  return {
    pixelsPerFoot,
    originPx: { x: Number(effOrigin.x), y: Number(effOrigin.y) },
    imageSizePx: imageSizePx || null,
    rotationDeg: 0,
    flipY: false,
    calibrationPoints: [
      { imagePx: { x: Number(p1Px.x), y: Number(p1Px.y) }, worldFt: { x: 0, y: 0 }, label: "Cal Pt 1" },
      { imagePx: { x: Number(p2Px.x), y: Number(p2Px.y) }, worldFt: { x: distFt, y: 0 }, label: "Cal Pt 2" }
    ]
  };
}

if (typeof window !== "undefined") {
  window.BeamforgeTransform = { createPlanTransform, calibrateFromTwoPoints };
}
if (typeof module !== "undefined" && module.exports) {
  module.exports = { createPlanTransform, calibrateFromTwoPoints };
}
