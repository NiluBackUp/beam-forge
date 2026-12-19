using Beamforge.Core.Models;

namespace Beamforge.Core.AI;

/// <summary>
/// Pass 3 deterministic geometry validator (zero AI).
/// Checks wall closure, opening hosting, column/beam connectivity, slab depth offset,
/// stair riser/tread/headroom, sill/lintel heights, room closure, and furniture clearance.
/// </summary>
public static class GeometryValidator
{
    private const double EndpointSnapToleranceFt = 0.75;
    private const double HostingToleranceFt = 0.75;

    public static List<ValidationIssue> Validate(FloorExtraction plan, double floorHeightFt = 10.0, double slabThicknessIn = 5.0)
    {
        var issues = new List<ValidationIssue>();
        var wallsById = new Dictionary<string, ExtractedWall>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in plan.Walls)
        {
            if (!string.IsNullOrWhiteSpace(w.BfId))
                wallsById.TryAdd(w.BfId, w);
        }
        var colsById = new Dictionary<string, ExtractedColumn>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in plan.Columns)
        {
            if (!string.IsNullOrWhiteSpace(c.BfId))
                colsById.TryAdd(c.BfId, c);
        }
        var roomsById = new Dictionary<string, ExtractedRoom>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in plan.Rooms)
        {
            if (!string.IsNullOrWhiteSpace(r.BfId))
                roomsById.TryAdd(r.BfId, r);
        }

        // 1. Scale check
        if (plan.Scale.PixelsPerFoot <= 0)
        {
            issues.Add(new("SCALE_INVALID", "error", "scale", null, "Scale pixelsPerFoot must be positive."));
        }

        // 2. Wall lengths and exterior loop closure
        var exteriorWalls = plan.Walls.Where(w => string.Equals(w.Kind, "external", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var w in plan.Walls)
        {
            var len = Distance(w.StartFt, w.EndFt);
            if (len < 0.25)
            {
                issues.Add(new("WALL_TOO_SHORT", "error", "wall", w.BfId, $"Wall {w.BfId} length ({len:0.##} ft) is too short."));
            }
            if (w.ThicknessIn <= 0)
            {
                issues.Add(new("WALL_THICKNESS_INVALID", "error", "wall", w.BfId, $"Wall {w.BfId} has non-positive thickness."));
            }
        }

        if (exteriorWalls.Count >= 3)
        {
            var endpoints = new List<Point2D>();
            foreach (var ew in exteriorWalls)
            {
                endpoints.Add(ew.StartFt);
                endpoints.Add(ew.EndFt);
            }

            for (int i = 0; i < exteriorWalls.Count; i++)
            {
                var w = exteriorWalls[i];
                if (!HasMatchingNeighborEndpoint(w.StartFt, exteriorWalls, i) && !IsTerminatedAtColumnFace(w.StartFt, plan.Columns))
                {
                    issues.Add(new("EXTERIOR_LOOP_OPEN", "warning", "wall", w.BfId,
                        $"Exterior wall {w.BfId} start ({w.StartFt.X:0.##}, {w.StartFt.Y:0.##}) does not close cleanly onto another exterior wall."));
                }
                if (!HasMatchingNeighborEndpoint(w.EndFt, exteriorWalls, i) && !IsTerminatedAtColumnFace(w.EndFt, plan.Columns))
                {
                    issues.Add(new("EXTERIOR_LOOP_OPEN", "warning", "wall", w.BfId,
                        $"Exterior wall {w.BfId} end ({w.EndFt.X:0.##}, {w.EndFt.Y:0.##}) does not close cleanly onto another exterior wall."));
                }
            }
        }
        else if (plan.Walls.Count > 0)
        {
            issues.Add(new("NO_EXTERIOR_LOOP", "warning", "wall", null, "Fewer than 3 exterior walls found; exterior envelope may be incomplete."));
        }

        // 3. Openings hosted on walls + sill/lintel checks
        foreach (var op in plan.Openings)
        {
            if (string.IsNullOrWhiteSpace(op.HostWallBfId) || !wallsById.TryGetValue(op.HostWallBfId, out var host))
            {
                issues.Add(new("OPENING_UNHOSTED", "error", op.Kind, op.BfId,
                    $"Opening {op.BfId} ({op.BfCode}) references missing host wall '{op.HostWallBfId}'."));
            }
            else
            {
                var dist = PointToSegmentDistance(op.CenterFt, host.StartFt, host.EndFt, out var t);
                var wallLenFt = Distance(host.StartFt, host.EndFt);
                if (dist > HostingToleranceFt)
                {
                    issues.Add(new("OPENING_OFF_WALL", "error", op.Kind, op.BfId,
                        $"Opening {op.BfId} center is {dist:0.##} ft away from host wall {host.BfId}."));
                }
                var halfWidthFt = (op.WidthIn / 12.0) / 2.0;
                if (t * wallLenFt < halfWidthFt - 0.25 || (1.0 - t) * wallLenFt < halfWidthFt - 0.25)
                {
                    issues.Add(new("OPENING_EXCEEDS_WALL", "warning", op.Kind, op.BfId,
                        $"Opening {op.BfId} width ({op.WidthIn}\") extends near or past host wall {host.BfId} endpoints."));
                }
            }

            if (op.SillIn + op.HeightIn > op.LintelIn + 0.5)
            {
                issues.Add(new("SILL_LINTEL_CONFLICT", "error", op.Kind, op.BfId,
                    $"Opening {op.BfId}: sill ({op.SillIn}\") + height ({op.HeightIn}\") exceeds lintel ({op.LintelIn}\")."));
            }
            if (op.LintelIn / 12.0 > floorHeightFt)
            {
                issues.Add(new("LINTEL_ABOVE_FLOOR", "error", op.Kind, op.BfId,
                    $"Opening {op.BfId} lintel ({op.LintelIn}\") exceeds floor height ({floorHeightFt:0.##} ft)."));
            }
        }

        // 4. Columns near wall/grid intersections
        foreach (var col in plan.Columns)
        {
            var nearWall = plan.Walls.Any(w => PointToSegmentDistance(col.CenterFt, w.StartFt, w.EndFt, out _) <= 1.5);
            var nearGrid = plan.Grids.Any(g =>
                (string.Equals(g.Axis, "X", StringComparison.OrdinalIgnoreCase) && Math.Abs(col.CenterFt.X - g.PositionFt) <= 0.75) ||
                (string.Equals(g.Axis, "Y", StringComparison.OrdinalIgnoreCase) && Math.Abs(col.CenterFt.Y - g.PositionFt) <= 0.75));
            if (plan.Walls.Count > 0 && !nearWall && !nearGrid)
            {
                issues.Add(new("COLUMN_OFF_GRID_OR_WALL", "warning", "column", col.BfId,
                    $"Column {col.BfId} is not aligned with any wall or structural grid line."));
            }
        }

        // 5. Beams landing on columns and respecting slab depth
        foreach (var bm in plan.Beams)
        {
            var len = Distance(bm.StartFt, bm.EndFt);
            if (len < 0.5)
            {
                issues.Add(new("BEAM_TOO_SHORT", "error", "beam", bm.BfId, $"Beam {bm.BfId} is shorter than 0.5 ft."));
            }

            if (plan.Columns.Count > 0)
            {
                var startSupported = (!string.IsNullOrWhiteSpace(bm.StartColumnBfId) && colsById.ContainsKey(bm.StartColumnBfId))
                    || plan.Columns.Any(c => Distance(c.CenterFt, bm.StartFt) <= 1.0);
                var endSupported = (!string.IsNullOrWhiteSpace(bm.EndColumnBfId) && colsById.ContainsKey(bm.EndColumnBfId))
                    || plan.Columns.Any(c => Distance(c.CenterFt, bm.EndFt) <= 1.0);

                if (!startSupported || !endSupported)
                {
                    issues.Add(new("BEAM_UNSUPPORTED_END", "warning", "beam", bm.BfId,
                        $"Beam {bm.BfId} does not terminate cleanly on columns at both ends."));
                }
            }

            var clearUnderBeamFt = floorHeightFt - (slabThicknessIn / 12.0) - (bm.DepthIn / 12.0);
            if (clearUnderBeamFt < 6.5)
            {
                issues.Add(new("BEAM_CLEARANCE_LOW", "warning", "beam", bm.BfId,
                    $"Beam {bm.BfId} under {slabThicknessIn}\" slab leaves {clearUnderBeamFt:0.##} ft clear height."));
            }
        }

        // 6. Stair riser/tread/headroom check
        foreach (var st in plan.Stairs)
        {
            if (st.RiserIn < 4.0 || st.RiserIn > 8.25)
            {
                issues.Add(new("STAIR_RISER_OUT_OF_RANGE", "warning", "stair", st.BfId,
                    $"Stair {st.BfId} riser ({st.RiserIn}\") is outside typical 4\"-8.25\" residential range."));
            }
            if (st.TreadIn < 9.0 || st.TreadIn > 14.0)
            {
                issues.Add(new("STAIR_TREAD_OUT_OF_RANGE", "warning", "stair", st.BfId,
                    $"Stair {st.BfId} tread ({st.TreadIn}\") is outside typical 9\"-14\" range."));
            }
            var totalRiseFt = (st.RiserCount * st.RiserIn) / 12.0;
            if (Math.Abs(totalRiseFt - floorHeightFt) > 1.5)
            {
                issues.Add(new("STAIR_RISE_MISMATCH", "warning", "stair", st.BfId,
                    $"Stair {st.BfId} total rise ({totalRiseFt:0.##} ft from {st.RiserCount} risers) differs from floor height ({floorHeightFt:0.##} ft)."));
            }
        }

        // 7. Room closure + positive area
        foreach (var rm in plan.Rooms)
        {
            if (rm.PolygonFt.Count < 3 || PolygonArea(rm.PolygonFt) < 1.0)
            {
                issues.Add(new("ROOM_INVALID_POLYGON", "error", "room", rm.BfId,
                    $"Room {rm.BfId} ({rm.Name}) has invalid or degenerate polygon."));
            }
            else if (!PointInPolygon(rm.CenterFt, rm.PolygonFt))
            {
                issues.Add(new("ROOM_CENTER_OUTSIDE", "warning", "room", rm.BfId,
                    $"Room {rm.BfId} ({rm.Name}) label center is outside its room boundary."));
            }
        }

        // 8. Furniture & fixtures inside assigned room + clear of door swing zones
        var doorList = plan.Openings.Where(o => string.Equals(o.Kind, "door", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var item in plan.Furniture.Concat(plan.Fixtures))
        {
            if (string.IsNullOrWhiteSpace(item.RoomBfId) || !roomsById.TryGetValue(item.RoomBfId, out var room))
            {
                issues.Add(new("ITEM_MISSING_ROOM", "warning", "furniture", item.BfId,
                    $"{item.ItemType} ({item.BfId}) references unknown room '{item.RoomBfId}'."));
            }
            else if (!PointInPolygon(item.CenterFt, room.PolygonFt))
            {
                issues.Add(new("ITEM_OUTSIDE_ROOM", "error", "furniture", item.BfId,
                    $"{item.ItemType} ({item.BfId}) at ({item.CenterFt.X:0.##}, {item.CenterFt.Y:0.##}) falls outside room {room.Name}."));
            }

            foreach (var door in doorList)
            {
                var swingRadiusFt = (door.WidthIn / 12.0) * 0.85;
                if (Distance(item.CenterFt, door.CenterFt) < swingRadiusFt)
                {
                    issues.Add(new("ITEM_BLOCKS_DOOR_SWING", "warning", "furniture", item.BfId,
                        $"{item.ItemType} ({item.BfId}) encroaches on door {door.BfId} ({door.BfCode}) swing clearance."));
                }
            }
        }

        return issues;
    }

    private static bool IsTerminatedAtColumnFace(Point2D pt, List<ExtractedColumn> columns)
    {
        foreach (var col in columns)
        {
            double halfColFt = Math.Max(0.25, Math.Max(col.WidthIn, col.DepthIn) / 24.0);
            if (Distance(pt, col.CenterFt) <= halfColFt + 0.75)
                return true;
        }
        return false;
    }

    private static bool HasMatchingNeighborEndpoint(Point2D pt, List<ExtractedWall> walls, int selfIdx)
    {
        for (int i = 0; i < walls.Count; i++)
        {
            if (i == selfIdx) continue;
            if (Distance(pt, walls[i].StartFt) <= EndpointSnapToleranceFt ||
                Distance(pt, walls[i].EndFt) <= EndpointSnapToleranceFt ||
                PointToSegmentDistance(pt, walls[i].StartFt, walls[i].EndFt, out _) <= EndpointSnapToleranceFt)
            {
                return true;
            }
        }
        return false;
    }

    public static double Distance(Point2D a, Point2D b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    public static double PointToSegmentDistance(Point2D p, Point2D a, Point2D b, out double t)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-9)
        {
            t = 0;
            return Distance(p, a);
        }
        t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq, 0.0, 1.0);
        var proj = new Point2D(a.X + t * dx, a.Y + t * dy);
        return Distance(p, proj);
    }

    public static double PolygonArea(IReadOnlyList<Point2D> poly)
    {
        double area = 0;
        for (int i = 0; i < poly.Count; i++)
        {
            var j = (i + 1) % poly.Count;
            area += poly[i].X * poly[j].Y - poly[j].X * poly[i].Y;
        }
        return Math.Abs(area) * 0.5;
    }

    public static bool PointInPolygon(Point2D p, IReadOnlyList<Point2D> poly)
    {
        if (poly.Count < 3) return false;
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var xi = poly[i].X;
            var yi = poly[i].Y;
            var xj = poly[j].X;
            var yj = poly[j].Y;
            var intersect = ((yi > p.Y) != (yj > p.Y)) &&
                            (p.X < (xj - xi) * (p.Y - yi) / ((yj - yi) == 0 ? 1e-9 : (yj - yi)) + xi);
            if (intersect) inside = !inside;
        }
        return inside;
    }
}
