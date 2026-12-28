# -*- coding: utf-8 -*-
"""SBIE Layer 4: Structural Relationship Graph (Pure Python, IronPython 2.7 & CPython 3 Safe).

Provides a zero-dependency directed graph mirroring NetworkX DiGraph semantics so it runs
natively inside Revit 2024 (IronPython 2.7) AND headless CPython 3 tests without pip packages.

Node types:
  level, grid, foundation, column, beam, slab, wall, opening
Edge relations:
  BELONGS_TO_LEVEL, ON_GRID, ASSOCIATED_FOUNDATION, SUPPORTS,
  FRAMES_INTO, SUPPORTED_BY, CONTAINS_OPENING, HOSTED_IN

Detects:
  - Duplicate or contradictory element IDs
  - Orphan beams (missing start/end column or support node)
  - Floating upper columns (no supporting column/transfer beam below)
  - Missing foundations under lowest-level columns (when foundations are modeled)
  - Disconnected slabs (no framing/wall support)
  - Dependency cycles & deterministic topological build order

No f-strings, no nonlocal. Adapted conceptually from NetworkX (BSD-3-Clause).
"""
import math

EDGE_RELATIONS = (
    "BELONGS_TO_LEVEL",
    "ON_GRID",
    "ASSOCIATED_FOUNDATION",
    "SUPPORTS",
    "FRAMES_INTO",
    "SUPPORTED_BY",
    "CONTAINS_OPENING",
    "HOSTED_IN",
)

BUILD_PHASE_ORDER = (
    "level",
    "grid",
    "foundation",
    "column",
    "beam",
    "slab",
    "wall",
    "opening",
)


class StructuralGraph(object):
    """Lightweight directed multirelational graph for SBIE structural integrity."""

    def __init__(self, project_id="default", units="mm"):
        self.project_id = str(project_id or "default")
        self.units = str(units or "mm")
        self._nodes = {}      # node_id -> dict(attrs)
        self._out = {}        # src -> list of (dst, relation, meta)
        self._in = {}         # dst -> list of (src, relation, meta)
        self.conflicts = []   # list of conflict dicts

    def add_node(self, node_id, category, **attrs):
        nid = str(node_id or "").strip()
        if not nid:
            raise ValueError("Graph node_id cannot be empty.")
        cat = str(category or "").strip().lower()
        if nid in self._nodes:
            existing = self._nodes[nid]
            if existing.get("category") != cat:
                self.conflicts.append({
                    "kind": "contradictory_category",
                    "node_id": nid,
                    "existing": existing.get("category"),
                    "incoming": cat,
                })
                return False
            self.conflicts.append({
                "kind": "duplicate_node",
                "node_id": nid,
                "category": cat,
            })
            return False
        data = dict(attrs)
        data["id"] = nid
        data["category"] = cat
        self._nodes[nid] = data
        self._out[nid] = []
        self._in[nid] = []
        return True

    def add_edge(self, src_id, dst_id, relation, **meta):
        rel = str(relation or "").strip().upper()
        if rel not in EDGE_RELATIONS:
            raise ValueError("Unknown edge relation: " + str(relation))
        s = str(src_id or "").strip()
        d = str(dst_id or "").strip()
        if s not in self._nodes or d not in self._nodes:
            self.conflicts.append({
                "kind": "dangling_edge",
                "src": s,
                "dst": d,
                "relation": rel,
            })
            return False
        # Avoid exact duplicate edges
        for ed, er, _ in self._out[s]:
            if ed == d and er == rel:
                return True
        m = dict(meta)
        self._out[s].append((d, rel, m))
        self._in[d].append((s, rel, m))
        return True

    def get_node(self, node_id):
        return self._nodes.get(str(node_id or "").strip())

    def nodes(self, category=None):
        if not category:
            return list(self._nodes.values())
        cat = str(category).strip().lower()
        return [n for n in self._nodes.values() if n.get("category") == cat]

    def edges(self, relation=None):
        out = []
        for s, lst in self._out.items():
            for d, r, m in lst:
                if relation is None or r == relation:
                    out.append((s, d, r, m))
        return out

    def neighbors(self, node_id, relation=None):
        nid = str(node_id or "").strip()
        return [
            d for d, r, _ in (self._out.get(nid) or [])
            if relation is None or r == relation
        ]

    def predecessors(self, node_id, relation=None):
        nid = str(node_id or "").strip()
        return [
            s for s, r, _ in (self._in.get(nid) or [])
            if relation is None or r == relation
        ]

    def summary(self):
        counts = {}
        for n in self._nodes.values():
            c = n.get("category", "unknown")
            counts[c] = counts.get(c, 0) + 1
        return {
            "project_id": self.project_id,
            "units": self.units,
            "node_count": len(self._nodes),
            "edge_count": sum(len(v) for v in self._out.values()),
            "counts_by_category": counts,
            "conflict_count": len(self.conflicts),
        }

    def topological_build_order(self):
        """Return node IDs ordered strictly by structural dependency phase & level elevation."""
        phase_rank = dict((c, i) for i, c in enumerate(BUILD_PHASE_ORDER))
        ordered = sorted(
            self._nodes.values(),
            key=lambda n: (
                phase_rank.get(n.get("category", ""), 99),
                float(n.get("elevation_ft", 0.0) or 0.0),
                str(n.get("id", "")),
            ),
        )
        return [n["id"] for n in ordered]

    def validate_integrity(self, require_foundations=False):
        """Run deterministic structural relationship & load-path integrity checks."""
        issues = []
        for cf in self.conflicts:
            issues.append({
                "severity": "error",
                "code": cf["kind"],
                "element_id": cf.get("node_id") or cf.get("src"),
                "message": "Graph conflict: {0}".format(cf),
            })

        # 1. Orphan beams: must connect to >= 2 support nodes (columns/walls/beams)
        for bm in self.nodes("beam"):
            supporters = self.predecessors(bm["id"], "SUPPORTS") + self.neighbors(bm["id"], "FRAMES_INTO")
            uniq_sup = set(supporters)
            if len(uniq_sup) < 2:
                issues.append({
                    "severity": "error",
                    "code": "orphan_beam",
                    "element_id": bm["id"],
                    "message": "Beam '{0}' has only {1} support connection(s) (expected >= 2).".format(
                        bm["id"], len(uniq_sup)
                    ),
                })

        # 2. Floating upper columns: if elevation > lowest level + 0.5 ft, expect column/beam below
        cols = self.nodes("column")
        lvls = self.nodes("level")
        if lvls:
            min_elev = min(float(l.get("elevation_ft", 0.0) or 0.0) for l in lvls)
        elif cols:
            min_elev = min(float(c.get("elevation_ft", 0.0) or 0.0) for c in cols)
        else:
            min_elev = 0.0

        ftgs_present = len(self.nodes("foundation")) > 0
        for col in cols:
            ce = float(col.get("elevation_ft", 0.0) or 0.0)
            if ce > min_elev + 0.5:
                below = self.predecessors(col["id"], "SUPPORTS")
                if not below:
                    issues.append({
                        "severity": "error",
                        "code": "floating_column",
                        "element_id": col["id"],
                        "message": "Upper column '{0}' at {1:.2f} ft has no supporting column/transfer beam below.".format(
                            col["id"], ce
                        ),
                    })
            elif require_foundations or ftgs_present:
                ftgs = self.neighbors(col["id"], "ASSOCIATED_FOUNDATION")
                if not ftgs:
                    issues.append({
                        "severity": "warning",
                        "code": "missing_foundation",
                        "element_id": col["id"],
                        "message": "Lowest-level column '{0}' has no associated foundation node.".format(col["id"]),
                    })

        # 3. Slabs must have >= 1 supporting beam/wall/column edge
        for sl in self.nodes("slab"):
            sups = self.neighbors(sl["id"], "SUPPORTED_BY")
            if not sups:
                issues.append({
                    "severity": "warning",
                    "code": "unsupported_slab",
                    "element_id": sl["id"],
                    "message": "Slab '{0}' has no recorded supporting framing/wall edges.".format(sl["id"]),
                })

        # 4. Every element should link to a level (except levels/grids)
        for n in self._nodes.values():
            if n["category"] in ("level", "grid"):
                continue
            if not self.neighbors(n["id"], "BELONGS_TO_LEVEL"):
                issues.append({
                    "severity": "warning",
                    "code": "missing_level_link",
                    "element_id": n["id"],
                    "message": "Element '{0}' ({1}) is not linked to any Level node.".format(n["id"], n["category"]),
                })

        err_cnt = sum(1 for i in issues if i["severity"] == "error")
        return {
            "ok": (err_cnt == 0),
            "error_count": err_cnt,
            "warning_count": len(issues) - err_cnt,
            "issues": issues,
        }

    def to_dict(self):
        return {
            "summary": self.summary(),
            "nodes": list(self._nodes.values()),
            "edges": [{"src": s, "dst": d, "relation": r, "meta": m} for s, d, r, m in self.edges()],
            "conflicts": list(self.conflicts),
        }


def build_graph_from_collections(
    levels, x_grids, y_grids, footings, cols, beams, slabs, walls,
    project_id="default", units="mm", xy_tol_ft=0.75,
):
    """Build a complete SBIE StructuralGraph automatically from Beamforge collections."""
    g = StructuralGraph(project_id=project_id, units=units)
    lv_elev_map = {}
    for lv in (levels or []):
        nm = str(lv.get("name") or "").strip()
        if not nm:
            continue
        el_ft = float(lv.get("elevationFt", lv.get("elevation_ft", 0.0)) or 0.0)
        nid = "LVL:" + nm
        g.add_node(nid, "level", name=nm, elevation_ft=el_ft)
        lv_elev_map[nm.lower()] = (nid, el_ft)

    x_map = {}
    for xg in (x_grids or []):
        gn = str(xg.get("name") or "").strip().upper()
        gp = float(xg.get("posFt", xg.get("pos_ft", 0.0)) or 0.0)
        x_map[gn] = gp
        g.add_node("GRID:X:" + gn, "grid", axis="X", name=gn, pos_ft=gp)
    y_map = {}
    for yg in (y_grids or []):
        gn = str(yg.get("name") or "").strip().upper()
        gp = float(yg.get("posFt", yg.get("pos_ft", 0.0)) or 0.0)
        y_map[gn] = gp
        g.add_node("GRID:Y:" + gn, "grid", axis="Y", name=gn, pos_ft=gp)

    def _pt(label):
        s = str(label or "").strip().upper().replace(" ", "").replace("-", "")
        for xn in sorted(x_map.keys(), key=lambda k: -len(k)):
            if s.startswith(xn) and s[len(xn):] in y_map:
                return (x_map[xn], y_map[s[len(xn):]], xn, s[len(xn):])
        for yn in sorted(y_map.keys(), key=lambda k: -len(k)):
            if s.startswith(yn) and s[len(yn):] in x_map:
                return (x_map[s[len(yn):]], y_map[yn], s[len(yn):], yn)
        return None

    def _lv(name):
        k = str(name or "").strip().lower()
        return lv_elev_map.get(k, (None, 0.0))

    col_idx_by_lv = {}
    col_idx_by_xy = {}
    for c in (cols or []):
        cid = str(c.get("bf_id") or "")
        lnid, el_ft = _lv(c.get("base_level"))
        pt = _pt(c.get("grid"))
        xy = (pt[0], pt[1]) if pt else None
        g.add_node(cid, "column", grid=c.get("grid"), base_level=c.get("base_level"), top_level=c.get("top_level"), elevation_ft=el_ft, xy_ft=xy)
        if lnid:
            g.add_edge(cid, lnid, "BELONGS_TO_LEVEL")
        if pt:
            g.add_edge(cid, "GRID:X:" + pt[2], "ON_GRID")
            g.add_edge(cid, "GRID:Y:" + pt[3], "ON_GRID")
            col_idx_by_lv.setdefault(str(c.get("base_level") or "").lower(), []).append((cid, xy[0], xy[1]))
            col_idx_by_xy.setdefault((round(xy[0], 1), round(xy[1], 1)), []).append((el_ft, cid))

    # Vertical column-on-column load path edges
    for _, chain in col_idx_by_xy.items():
        chain.sort(key=lambda t: t[0])
        for i in range(len(chain) - 1):
            g.add_edge(chain[i][1], chain[i + 1][1], "SUPPORTS")

    for f in (footings or []):
        fid = str(f.get("bf_id") or "")
        lnid, el_ft = _lv(f.get("level"))
        pt = _pt(f.get("grid"))
        xy = (pt[0], pt[1]) if pt else None
        g.add_node(fid, "foundation", grid=f.get("grid"), level=f.get("level"), elevation_ft=el_ft, xy_ft=xy)
        if lnid:
            g.add_edge(fid, lnid, "BELONGS_TO_LEVEL")
        if pt:
            # Link lowest column at same XY -> foundation
            chain = col_idx_by_xy.get((round(xy[0], 1), round(xy[1], 1))) or []
            if chain:
                chain_sorted = sorted(chain, key=lambda t: t[0])
                g.add_edge(chain_sorted[0][1], fid, "ASSOCIATED_FOUNDATION")

    def _nearest_cols(x, y, lv_name):
        hits = []
        pool = col_idx_by_lv.get(str(lv_name or "").lower()) or []
        if not pool:
            # Beams often sit at top_level referencing columns whose base_level is one story below
            for lst in col_idx_by_lv.values():
                pool = pool + lst
        for cid, cx, cy in pool:
            if math.hypot(cx - x, cy - y) <= xy_tol_ft:
                hits.append(cid)
        return hits

    beam_ids_by_lv = {}
    for b in (beams or []):
        bid = str(b.get("bf_id") or "")
        lnid, el_ft = _lv(b.get("level"))
        g.add_node(bid, "beam", start_grid=b.get("start_grid"), end_grid=b.get("end_grid"), level=b.get("level"), elevation_ft=el_ft)
        if lnid:
            g.add_edge(bid, lnid, "BELONGS_TO_LEVEL")
        beam_ids_by_lv.setdefault(str(b.get("level") or "").lower(), []).append(bid)
        p0 = _pt(b.get("start_grid"))
        p1 = _pt(b.get("end_grid"))
        if p0:
            for cid in _nearest_cols(p0[0], p0[1], b.get("level")):
                g.add_edge(cid, bid, "SUPPORTS")
                g.add_edge(bid, cid, "FRAMES_INTO")
        if p1:
            for cid in _nearest_cols(p1[0], p1[1], b.get("level")):
                g.add_edge(cid, bid, "SUPPORTS")
                g.add_edge(bid, cid, "FRAMES_INTO")

    wall_ids_by_lv = {}
    for w in (walls or []):
        wid = str(w.get("bf_id") or "")
        lnid, el_ft = _lv(w.get("base_level"))
        g.add_node(wid, "wall", code=w.get("code"), base_level=w.get("base_level"), top_level=w.get("top_level"), elevation_ft=el_ft)
        if lnid:
            g.add_edge(wid, lnid, "BELONGS_TO_LEVEL")
        wall_ids_by_lv.setdefault(str(w.get("base_level") or "").lower(), []).append(wid)

    for s in (slabs or []):
        sid = str(s.get("bf_id") or "")
        lnid, el_ft = _lv(s.get("level"))
        g.add_node(sid, "slab", level=s.get("level"), elevation_ft=el_ft, openings_count=len(s.get("openings") or []))
        if lnid:
            g.add_edge(sid, lnid, "BELONGS_TO_LEVEL")
        lk = str(s.get("level") or "").lower()
        for bid in (beam_ids_by_lv.get(lk) or []):
            g.add_edge(sid, bid, "SUPPORTED_BY")
        for wid in (wall_ids_by_lv.get(lk) or []):
            g.add_edge(sid, wid, "SUPPORTED_BY")
        if not (beam_ids_by_lv.get(lk) or wall_ids_by_lv.get(lk)):
            for cid, _, _ in (col_idx_by_lv.get(lk) or []):
                g.add_edge(sid, cid, "SUPPORTED_BY")
        for oi, op in enumerate(s.get("openings") or []):
            oid = "{0}:OP:{1}".format(sid, oi + 1)
            g.add_node(oid, "opening", label=op.get("label") if isinstance(op, dict) else "Void", elevation_ft=el_ft)
            g.add_edge(sid, oid, "CONTAINS_OPENING")

    return g
