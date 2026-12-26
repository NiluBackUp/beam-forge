# Sketch2BIM (`arXiv:2510.20838`) Learning & Beamforge Reconstruction Guide

> **Source Paper:** Ratul, A. K., Acharjee, S., Park, S., & Sakib, M. N. (2025). *Sketch2BIM: A Multi-Agent Human-AI Collaborative Pipeline to Convert Hand-Drawn Floor Plans to 3D BIM*. arXiv:2510.20838 (University of Texas at Arlington).
>
> **Purpose:** Capture the complete two-phase multi-agent logic from `2510.20838` in a generalized, reusable form so any future PDF, CAD, or hand-drawn floor plan uploaded to **Beamforge** (inside Revit 2024) follows the same extraction, validation, human-in-the-loop refinement, and deterministic 3D BIM synthesis workflow.

---

## 1. Core Architectural Principle: Separate Perception from Synthesis

Sketch2BIM splits BIM generation into **two decoupled phases** so uncertainty stays trapped inside a human-auditable JSON artifact (`J_final`), while Revit construction remains 100% deterministic:

```text
Input Image / PDF / CAD (I ∈ R^{H×W×3})
        │
        ▼
┌──────────────────────────────────────────────────────────┐
│  PHASE 1 — Structured Layout Extraction (Agents A1–A4)   │
│  A1: Perceptual Extraction  ──► J_0 + Semantic Summary S │
│  A2: Human Feedback Loop    ──► J_{i+1} (Accept/Edit)    │
│  A3: Schema & Topology Gate ──► V(J) ∈ {0,1} + C_i       │
│  A4: Orchestrator Memory    ──► M_i = (I_id, S, J, H, C) │
└───────────────────────────┬──────────────────────────────┘
                            │  Halt ONLY when Accept ∧ V(J)=1
                            ▼
                     Finalized JSON (J_final)
                            │
                            ▼
┌──────────────────────────────────────────────────────────┐
│  PHASE 2 — Deterministic Revit Synthesis (Agents A5–A6)  │
│  A5: API Compiler & Static Guard Γ_script  ──► V_P(P)    │
│  A6: Runtime Error-Correction Loop (E_t)   ──► BIM_3D    │
└──────────────────────────────────────────────────────────┘
```

### Beamforge Safety Mapping
- **No arbitrary AI Python execution:** In Beamforge, Agent `A5` compiles `J_final` into **strictly typed, parameterized Revit API calls** (via `builder.py` or `rvt-mcp` typed transactions with `SafeFailuresPreprocessor`), never unreviewed free-form AI Python.
- **Strict JSON patches for `A2`:** Natural-language user edits map via strict `responseSchema` (`temperature: 0`) to a confirmed JSON patch (`Move`, `Extend`, `Connect`, `Add`, `Remove`, `Resize`).

---

## 2. Phase 1 Rules & Mathematical Equations (`A1`–`A4`)

### 2.1 Representation (Eq. 1)
$$J_0 = \{e_k\}_{k=1}^{N}, \qquad e_k = (c_k, x_k, p_k)$$
- $c_k \in C$: element class (`wall`, `curved_wall`, `door`, `window`, `ventilator`, `column`, `beam`, `slab`, `stair`, `lift`, `room`, `parapet`).
- $x_k \in \mathbb{R}^d$: 2D coordinates (normalized to **feet** internally for Revit API; `1 m = 3.28084 ft`, angles in **radians**, closed polygons **counterclockwise (CCW)**).
- $p_k$: auxiliary attributes (`thickness`, `height`, `sillHeight`, `hostWallId`, `material`, `typeName`, `level`).
- $S$: compact semantic summary (topology, counts, adjacency, proportions) reused across iterations without re-encoding the image.

### 2.2 Preprocessing & Non-Manhattan Geometry (`A1`)
1. **Deskew without forcing Manhattan alignment:** Estimate global skew angle $\varphi$ via Hough peaks and subtract from detected lines.
2. **Scale calibration:** Compute pixel-to-foot ratio from annotated dimensions via anisotropic least-squares regularized toward isotropy (or Beamforge's locked 2-point / auto-calibration: `worldFt = (imagePx - originPx) / pixelsPerFoot`).
3. **Orientation clustering (`BIC` / `AIC`):** Cluster wall angles into $K \in [1, 8]$ directions automatically so diagonal/angled walls are preserved.
4. **Local wall-merge tolerances:**
   - Angle difference $\le 1^\circ$
   - Endpoint distance $\le 3.0\text{ ft}$
   - Perpendicular offset $\le 0.50\text{ ft}$
   - Segment overlap $\ge 60\%$
   - Deviation $> 5^\circ$ starts a new angled wall cluster.
5. **Short stub preservation:** Retain angled stubs if length $\ge 1.25\text{ ft}$, connecting two longer walls with turning angle $\ge 12^\circ$, and closing a bounded room polygon.
6. **Curved walls (`arc3pt`):** Use `(center, radius, startAngle, endAngle)` or 3-point sagitta midpoint; normalize sweep $0 < \Delta\theta < 2\pi$; sagitta error $\le 0.10\text{ ft}$.
7. **Openings (doors, windows, ventilators):**
   - Assign host wall by nearest adjacency + tangent consistency.
   - Default fallback sizes (when unlabeled): Door `3.0 ft` (`2.5–3.5 ft`), Window `4.5 ft` (`4.0–5.0 ft`).
   - Clearances: **$\ge 0.75\text{ ft}$** from wall ends, **$\ge 0.50\text{ ft}$** apart; never overlap or cross vertices.
8. **Room extraction (half-edge planar graph):**
   - Build planar graph from uncut wall centerlines; enumerate bounded faces; discard exterior face.
   - Merge sliver polygons narrower than **`2.0 ft`** into adjacent rooms.
   - All room polygons must be **closed, CCW, non-self-intersecting, and positive area**.

### 2.3 Human Feedback Loop (`A2`, Eq. 2)
$$J_{i+1} = \begin{cases} J_i & F_i = \text{Accept} \\ A_2(J_i, F_i, S_i) & \text{Otherwise (Reject / Edit)} \end{cases}$$
Deterministic ID assignment rules:
1. Exterior boundary walls numbered first (`W1-E01..En`).
2. Interior walls ordered left→right, bottom→top (`W2-I01..In`).
3. Openings grouped under their host wall (`MD`, `D`, `D1`, `W`, `W1`, `V`).
4. Rooms ordered left→right, bottom→top.

### 2.4 Schema & Topology Validator (`A3`, Eq. 3)
$$V(J) = \Big[\text{schema}(J) \land \text{closed\_polygons}(\text{rooms}) \land \text{openings} \subseteq \text{walls} \land \forall w \in \text{walls},\; \text{connected}(p_{\text{start}}(w)) \land \text{connected}(p_{\text{end}}(w))\Big]$$
If $V(J) = 0$, return constraint violation set $C_i$ with suggested repairs (re-attach orphaned openings, trim corner-crossing openings, snap dangling walls, round excessive decimals, merge collinear overlaps).

### 2.5 Orchestrator Memory & Termination Policy (`A4`, Eq. 4–5)
$$M_i = (I_{\text{id}}, S, J_i, H_i, C_i)$$
$$\pi_1(J_i, F_i, C_i) = \begin{cases} \text{halt},\; J_{\text{final}} = J_i & F_i = \text{Accept} \land V(J_i) = 1 \\ A_2(J_i, F_i, C_i) & F_i \in \{\text{Reject}, \text{Edit}\} \land V(J_i) = 1 \\ A_2(A_3(J_i), F_i, C_i) & V(J_i) = 0 \end{cases}$$

---

## 3. Quantitative Evaluation Metrics (Benchmarking Any Extraction)

1. **ID-first + Hungarian one-to-one pairing** within each category (`wall↔wall`, `door↔door`, `window↔window`), gated by midpoint proximity, length similarity, orientation difference, and arc radius consistency.
2. **Detection quality (Eq. 12):**
   - $\text{Precision} = TP / (TP + FP)$
   - $\text{Recall} = TP / (TP + FN)$
   - $F_1 = 2 \cdot \text{Precision} \cdot \text{Recall} / (\text{Precision} + \text{Recall})$
3. **Geometric fidelity (Eq. 13–14):**
   - Length error: $\text{RMSE} = \sqrt{\frac{1}{N}\sum_{i=1}^N (L_i^{\text{pred}} - L_i^{\text{GT}})^2}$
   - Midpoint drift: $\text{MAE} = \frac{1}{N}\sum_{i=1}^N \|m_i^{\text{pred}} - m_i^{\text{GT}}\|_2$

> Paper benchmark (10 Manhattan + non-Manhattan sketches): doors reach `F1 = 1.0` immediately, walls start ≥ `0.83–0.85` and converge to `F1 = 1.0` in 3–4 iterations, and both `RMSE` and `MAE` converge to `0.00 ft`.

---

## 4. Phase 2 Rules: Deterministic Revit Synthesis (`A5`–`A6`)

### 4.1 Dependency-Consistent Creation Order
1. **Levels** (read from section/elevation datums, never guessed)
2. **Grids** (strictly along column-hosting axes)
3. **Foundations** (Ground Floor only — never upper floors!)
4. **Columns** (uniform/matched sizes, stacked concentrically `0.00 in` eccentricity)
5. **Beams** (connecting column tops, flush beneath slabs)
6. **Floor Slabs** (continuous closed footprint per storey; stair/lift shaft openings cut out cleanly)
7. **Exterior Walls (`W1`)** (closed footprint, outward orientation, corner-snapped)
8. **Interior Walls (`W2`)** (exact thickness from drawing note, e.g. `125 mm`, top tucked below slab/beam)
9. **Openings (`MD`, `D`, `D1`, `W`, `W1`, `V`)** (hosted on valid walls, clamped clearances **against BOTH structural columns AND perpendicular joined walls**, explicit sill height — never let an opening intersect a column face: preferred `>= 0.90 ft`, hard floor `>= 0.16 ft`; shift to nearest unobstructed free bay center or shrink/flag before commit)
10. **Stairs & Lift Core** (`StairsEditScope` outside normal `Transaction`)
11. **Roof Slab, Parapet & Mumty / Lift Machine Room** (flush outer wall alignment; split roof parapet around Mumty walls to prevent overlaps; offset beams `-slabThickness` below slab top to prevent Z-fighting)
12. **Rooms & Verification Read-Back** (`BF_ID` / element counts, zero disconnected/dangling elements, **zero hard opening–column clashes**)

### 4.2 Static Guard (`A5`, Eq. 8) & Closed-Loop Repair (`A6`, Eq. 9–10)
$$V_P(P) = [\text{imports}(P) \land \text{syntax}(P) \land \text{api\_bindings}(P) \land \text{dependency\_order}(P)]$$
$$P_{t+1} = A_6(P_t, E_t) \quad \text{until } V(P_t) = 1 \land E_t = \emptyset$$

---

## 5. Extending Beamforge Using This Exact Logic

To reconstruct or extend the **Beamforge** extension (`src/Beamforge.Core` + `revit/Beamforge.extension`) for any future CAD/PDF/sketch upload:
1. **Phase 1 Intake (`DrawingIntake` + `DeterministicPlanDetector`):** Add `K`-cluster angle grouping (BIC/AIC) + `arc3pt` curved wall support + half-edge room polygonization + sliver merge (`< 2.0 ft`).
2. **Phase 1 Human-in-the-Loop (`wizard_ui.py` Step 3 Overlay + `A2`):** Map natural-language edit prompts (`Move`, `Extend`, `Connect`, `Add`, `Remove`) to strict schema-validated JSON patches applied to `J_i` and re-checked by `A3` (`ConstructabilityChecker`).
3. **Phase 1 Metrics:** Track `Precision`, `Recall`, `F1`, length `RMSE`, and midpoint `MAE` across every iteration in `verify-*/`.
4. **Phase 2 Compiler (`builder.py` / `rvt-mcp`):** Always emit elements in the locked dependency order with `SafeFailuresPreprocessor` / `_SuppressWarningsPreprocessor`, multi-floor concentric stacking, exact schedule-matched door/window types, and post-build read-back verification (`disconnected == 0`).

---

## 6. Case Study Applied: `d.pdf` — Proposed G+4 Residential Apartment Building

- **Source Drawing:** municipal sanction plan sample (1-page PDF, units: **meters**; keep actual test paths local and untracked; scale 1:100 plans/sections)
- **Footprint:** `9.87 m` (X: West→East) × `19.90 m` (Y: South→North) — covered area `194.65 m²`/floor (`973.25 m²` total)
- **Levels (from `SECTION ON A-B` & `SECTION ON C-D`):**
  - `Level 0` (Ground / Parking): `0.00 m`
  - `Level 1` (1st Floor): `3.05 m`
  - `Level 2` (2nd Floor): `6.10 m`
  - `Level 3` (3rd Floor): `9.15 m`
  - `Level 4` (4th Floor): `12.20 m`
  - `Roof Level`: `15.25 m` (parapet top `16.25 m`, `1.00 m` high)
  - `Mumty Roof`: `17.65 m` (`2.40 m` above roof for Staircase Headroom & Lift Machine Room)
- **Schedule (from sheet):**
  - Doors: `M.D = 1200×2100`, `D = 1050×2100`, `D1 = 900×2100` mm
  - Windows: `W = 1500×1350`, `W1 = 1500×1800`, `V = 600×700` mm
  - Walls: `215 mm` exterior brick (`Wall-Ext_215Bwk`), `125 mm` interior partition (`Wall-Int_12P-100Blk-12P`)
  - Structural grid: `300×300 mm` RCC columns aligned vertically across all 6 levels (zero eccentricity)
- **Core:** Lift shaft `1.60×1.60 m` (West) + Dog-leg Staircase well (`2.70 m` deep, East), continuous from Ground Floor to Mumty/Lift Machine Room.
- **Typical Floor Units (Floors 1–4):**
  - **Flat C (North):** 2 Bedrooms + Toilet + Balcony/W.C. + Kitchen-cum-Dining
  - **Flat B (South-West):** 3 Bedrooms + Toilet + Kitchen-cum-Dining
  - **Flat A (South-East):** 3 Bedrooms + Toilet + Kitchen-cum-Dining
- **Ground Floor:** 6 Stilt Car Parking bays (open South bay) + Pump Room (`3.12×2.65 m`), Guard Room (`3.13×2.65 m`), Electric Room (`3.12×2.65 m`) along North wall.
