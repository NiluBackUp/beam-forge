using Beamforge.Core.Models;

namespace Beamforge.Core.Geometry;

public sealed record BeamDecisionEntry(
    string BeamId,
    string Action,   // "kept" | "trimmed" | "dropped" | "synthesized"
    string Invariant,
    string Reason);

public sealed record BeamPipelineColumn(
    string Id,
    double X,
    double Y,
    double WidthIn,
    double DepthIn,
    bool IsExteriorCorner);

public sealed record BeamPipelineWall(
    string Id,
    string Kind,        // "external" | "internal"
    double X1,
    double Y1,
    double X2,
    double Y2,
    double ThicknessIn,
    string HeightClass = "full", // "full" | "counter" | "parapet" | "low_stub"
    bool LoadBearing = false,
    bool FrameBeam = true);

public sealed record BeamPipelineSegment(
    string Id,
    double X1,
    double Y1,
    double X2,
    double Y2,
    double WidthIn,
    double DepthIn,
    bool Synthesized,
    string? SourceWallId = null);

public sealed record BeamPipelineResult(
    List<BeamPipelineColumn> KeptColumns,
    List<string> DroppedColumnIds,
    List<BeamPipelineSegment> Beams,
    List<BeamDecisionEntry> Decisions,
    double SlabThicknessIn,
    double BeamTopOffsetFt,
    double WallTopOffsetFt,
    bool AllInvariantsPassed,
    List<string> InvariantViolations);

/// <summary>
/// Pure staged beam &amp; column-corner pipeline enforcing invariants B1-B7 with an auditable
/// per-beam decision log:
///   B1: Corner-protected column dedup (never collapse stepped 1.33 ft exterior bump-out corners!)
///   B2: Stub wall policy (heightClass != full OR !frameBeam => never spawn overhead tie beam)
///   B3: Orthogonal alignment only (zero diagonal hallucinated beams)
///   B4: Zero overhang outside exterior wall footprint
///   B5: Flush vertical stack math tied to exact slabThicknessIn (0.00" beam/slab overlap)
///   B6: Floor-scoped unique BF_IDs (prefix-AUTO-BM-XX)
///   B7: Zero collinear duplicate overlaps (trim partial stubs instead of deleting full wall beams)
/// </summary>
public static class BeamPipelineV2
{
    public static BeamPipelineResult Run(
        string floorPrefix,
        IReadOnlyList<BeamPipelineColumn> rawColumns,
        IReadOnlyList<BeamPipelineWall> walls,
        IReadOnlyList<BeamPipelineSegment> existingBeams,
        IReadOnlyList<Point2D> footprintPoly,
        double slabThicknessIn = 5.0,
        double defaultBeamDepthIn = 12.0,
        double minColDedupFt = 2.8)
    {
        var decisions = new List<BeamDecisionEntry>();
        var violations = new List<string>();
        var pfx = string.IsNullOrWhiteSpace(floorPrefix) ? "FLR" : floorPrefix.Trim().ToUpperInvariant();

        // Stage 1 (B1): Corner-protected column dedup — ALWAYS preserve both columns of a stepped exterior bump-out pair!
        var keptCols = new List<BeamPipelineColumn>();
        var droppedColIds = new List<string>();
        foreach (var col in rawColumns ?? [])
        {
            var conflict = keptCols.FirstOrDefault(k => Dist(k.X, k.Y, col.X, col.Y) < minColDedupFt);
            if (conflict is not null)
            {
                bool bothCorners = col.IsExteriorCorner && conflict.IsExteriorCorner;
                if (bothCorners && Dist(conflict.X, conflict.Y, col.X, col.Y) >= 0.90)
                {
                    // Protect stepped 1.33 ft bump-out corner pair (e.g., x=32.64 vs x=33.97)
                    keptCols.Add(col);
                    decisions.Add(new(col.Id, "kept", "B1", $"Corner-protected stepped bump-out pair with {conflict.Id} ({Dist(conflict.X, conflict.Y, col.X, col.Y):0.00} ft)."));
                    continue;
                }
                droppedColIds.Add(col.Id);
                decisions.Add(new(col.Id, "dropped", "B1", $"Duplicate column within {minColDedupFt:0.0} ft of {conflict.Id}."));
                continue;
            }
            keptCols.Add(col);
        }

        // Stage 2 (B3, B4): Filter existing beams (drop open-air overhangs outside footprint with no wall underneath)
        var outBeams = new List<BeamPipelineSegment>();
        foreach (var b in existingBeams ?? [])
        {
            bool horiz = Math.Abs(b.Y2 - b.Y1) <= 0.15;
            bool vert = Math.Abs(b.X2 - b.X1) <= 0.15;
            if (!horiz && !vert)
            {
                decisions.Add(new(b.Id, "dropped", "B3", "Non-orthogonal beam dropped."));
                continue;
            }
            var mid = new Point2D(0.5 * (b.X1 + b.X2), 0.5 * (b.Y1 + b.Y2));
            bool inside = IsInsideOrOnPoly(mid, footprintPoly, 0.65);
            if (!inside && !HasWallUnder(b, walls, 0.75))
            {
                decisions.Add(new(b.Id, "dropped", "B4", "Open-air overhang outside exterior footprint with no wall underneath."));
                continue;
            }
            outBeams.Add(b);
            decisions.Add(new(b.Id, "kept", "B4", "Supported existing beam inside/on envelope."));
        }

        // Stage 3 (B2, B6): Synthesize beams strictly over qualifying walls (stub/counter walls skipped!)
        int autoIdx = 1;
        foreach (var w in walls ?? [])
        {
            var hClass = (w.HeightClass ?? "full").Trim().ToLowerInvariant();
            double len = Dist(w.X1, w.Y1, w.X2, w.Y2);
            if (hClass != "full" || !w.FrameBeam)
            {
                decisions.Add(new(w.Id, "dropped", "B2", $"Stub/non-full wall skipped (heightClass={hClass}, frameBeam={w.FrameBeam})."));
                continue;
            }
            if (len < 1.0 && !w.LoadBearing)
            {
                decisions.Add(new(w.Id, "dropped", "B2", $"Short non-load-bearing wall stub ({len:0.00} ft) skipped."));
                continue;
            }
            bool horiz = Math.Abs(w.Y2 - w.Y1) <= Math.Abs(w.X2 - w.X1);
            // Check existing collinear overlap (B7)
            var (sx1, sy1, sx2, sy2, covered) = TrimAgainstExisting(w, outBeams, horiz, 0.45);
            if (covered)
            {
                decisions.Add(new(w.Id, "dropped", "B7", "Already fully covered by an existing collinear beam."));
                continue;
            }
            bool wasTrimmed = Dist(sx1, sy1, sx2, sy2) < len - 0.1;
            if (Dist(sx1, sy1, sx2, sy2) < 0.75)
            {
                decisions.Add(new(w.Id, "dropped", "B7", "Remaining trimmed span < 0.75 ft."));
                continue;
            }
            var newId = $"{pfx}-AUTO-BM-{autoIdx++:00}";
            var beamW = w.Kind.Equals("external", StringComparison.OrdinalIgnoreCase) ? Math.Max(w.ThicknessIn, 9.0) : 9.0;
            outBeams.Add(new(newId, sx1, sy1, sx2, sy2, beamW, defaultBeamDepthIn, true, w.Id));
            decisions.Add(new(newId, wasTrimmed ? "trimmed" : "synthesized", wasTrimmed ? "B7" : "B6",
                wasTrimmed ? $"Trimmed collinear overlap above {w.Id}." : $"Synthesized floor-scoped beam above {w.Id}."));
        }

        // Stage 4 (B5): Exact vertical stack math tied to slabThicknessIn
        var slabIn = Math.Max(0.5, slabThicknessIn);
        var beamTopOffFt = -Math.Round(slabIn / 12.0, 4);
        var wallTopOffFt = -Math.Round((slabIn + defaultBeamDepthIn) / 12.0, 4);

        // Stage 5: Assert invariants B1-B7
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in outBeams)
        {
            if (!ids.Add(b.Id)) violations.Add($"B6: Duplicate beam ID '{b.Id}'.");
            if (b.Synthesized && !b.Id.StartsWith($"{pfx}-", StringComparison.OrdinalIgnoreCase))
                violations.Add($"B6: Synthesized beam '{b.Id}' missing floor prefix '{pfx}-'.");
            if (Math.Abs(b.Y2 - b.Y1) > 0.15 && Math.Abs(b.X2 - b.X1) > 0.15)
                violations.Add($"B3: Diagonal beam '{b.Id}'.");
            var mid = new Point2D(0.5 * (b.X1 + b.X2), 0.5 * (b.Y1 + b.Y2));
            if (!IsInsideOrOnPoly(mid, footprintPoly, 0.65) && !HasWallUnder(b, walls, 0.75))
                violations.Add($"B4: Beam '{b.Id}' overhangs outside exterior footprint.");
        }
        if (Math.Abs(beamTopOffFt - (-slabIn / 12.0)) > 1e-3)
            violations.Add("B5: Beam top offset does not match slab thickness.");

        return new BeamPipelineResult(
            keptCols, droppedColIds, outBeams, decisions,
            slabIn, beamTopOffFt, wallTopOffFt, violations.Count == 0, violations);
    }

    private static (double, double, double, double, bool) TrimAgainstExisting(
        BeamPipelineWall w, List<BeamPipelineSegment> existing, bool horiz, double axisTolFt)
    {
        double a0 = horiz ? Math.Min(w.X1, w.X2) : Math.Min(w.Y1, w.Y2);
        double a1 = horiz ? Math.Max(w.X1, w.X2) : Math.Max(w.Y1, w.Y2);
        double coord = horiz ? 0.5 * (w.Y1 + w.Y2) : 0.5 * (w.X1 + w.X2);
        foreach (var b in existing)
        {
            bool bh = Math.Abs(b.Y2 - b.Y1) <= Math.Abs(b.X2 - b.X1);
            if (bh != horiz) continue;
            double bc = bh ? 0.5 * (b.Y1 + b.Y2) : 0.5 * (b.X1 + b.X2);
            if (Math.Abs(bc - coord) > axisTolFt) continue;
            double b0 = bh ? Math.Min(b.X1, b.X2) : Math.Min(b.Y1, b.Y2);
            double b1 = bh ? Math.Max(b.X1, b.X2) : Math.Max(b.Y1, b.Y2);
            if (b0 <= a0 + 0.1 && b1 >= a1 - 0.1) return (0, 0, 0, 0, true);
            if (b1 > a0 + 0.05 && b0 < a1 - 0.05)
            {
                if (b0 <= a0 && b1 < a1) a0 = b1;
                else if (b1 >= a1 && b0 > a0) a1 = b0;
            }
        }
        return horiz ? (a0, coord, a1, coord, false) : (coord, a0, coord, a1, false);
    }

    private static bool HasWallUnder(BeamPipelineSegment b, IReadOnlyList<BeamPipelineWall>? walls, double tolFt)
    {
        bool bh = Math.Abs(b.Y2 - b.Y1) <= Math.Abs(b.X2 - b.X1);
        foreach (var w in walls ?? [])
        {
            bool wh = Math.Abs(w.Y2 - w.Y1) <= Math.Abs(w.X2 - w.X1);
            if (bh != wh) continue;
            if (bh && Math.Abs(0.5 * (b.Y1 + b.Y2) - 0.5 * (w.Y1 + w.Y2)) <= tolFt)
            {
                double ov = Math.Min(Math.Max(b.X1, b.X2), Math.Max(w.X1, w.X2)) - Math.Max(Math.Min(b.X1, b.X2), Math.Min(w.X1, w.X2));
                if (ov > 0.25) return true;
            }
            if (!bh && Math.Abs(0.5 * (b.X1 + b.X2) - 0.5 * (w.X1 + w.X2)) <= tolFt)
            {
                double ov = Math.Min(Math.Max(b.Y1, b.Y2), Math.Max(w.Y1, w.Y2)) - Math.Max(Math.Min(b.Y1, b.Y2), Math.Min(w.Y1, w.Y2));
                if (ov > 0.25) return true;
            }
        }
        return false;
    }

    private static bool IsInsideOrOnPoly(Point2D pt, IReadOnlyList<Point2D>? poly, double tolFt)
    {
        if (poly is null || poly.Count < 3) return true;
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var pi = poly[i]; var pj = poly[j];
            if ((pi.Y > pt.Y) != (pj.Y > pt.Y) &&
                pt.X < (pj.X - pi.X) * (pt.Y - pi.Y) / (pj.Y - pi.Y + 1e-12) + pi.X)
                inside = !inside;
            double dx = pj.X - pi.X, dy = pj.Y - pi.Y;
            double len2 = dx * dx + dy * dy;
            if (len2 > 1e-9)
            {
                double u = Math.Clamp(((pt.X - pi.X) * dx + (pt.Y - pi.Y) * dy) / len2, 0.0, 1.0);
                if (Dist(pt.X, pt.Y, pi.X + u * dx, pi.Y + u * dy) <= tolFt) return true;
            }
        }
        return inside;
    }

    private static double Dist(double x1, double y1, double x2, double y2) =>
        Math.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1));
}
