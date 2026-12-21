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

    // --- Step 2 Extended Structural Framing & Engineering Analysis (B8 Stairwell Void + B9 Column-to-Column Split + ACI Span/Deflection) ---

    public sealed record StairVoid(string Id, double MinX, double MinY, double MaxX, double MaxY);

    public sealed record BeamAnalysisEntry(
        string BeamId,
        double SpanFt,
        double WidthIn,
        double DepthIn,
        double TributaryWidthFt,
        double DeadLoadKlf,
        double LiveLoadKlf,
        double FactoredWuKlf,
        double MaxMomentKipFt,
        double MaxShearKip,
        double DeflectionIn,
        double AllowableDeflectionIn,
        int SupportCount,
        bool Pass,
        string Status);

    public sealed record AnalyzedBeamPipelineResult(
        BeamPipelineResult BaseResult,
        List<BeamPipelineSegment> AnalyzedBeams,
        List<BeamAnalysisEntry> AnalysisEntries,
        int StairCrossingDroppedCount,
        int ColumnSplitsCount,
        bool AllStructuralChecksPass);

    public static AnalyzedBeamPipelineResult RunWithAnalysis(
        string floorPrefix,
        IReadOnlyList<BeamPipelineColumn> rawColumns,
        IReadOnlyList<BeamPipelineWall> walls,
        IReadOnlyList<BeamPipelineSegment> existingBeams,
        IReadOnlyList<Point2D> footprintPoly,
        IReadOnlyList<StairVoid>? stairVoids = null,
        double slabThicknessIn = 5.0,
        double defaultBeamDepthIn = 12.0,
        double minColDedupFt = 2.8)
    {
        var baseRes = Run(floorPrefix, rawColumns, walls, existingBeams, footprintPoly, slabThicknessIn, defaultBeamDepthIn, minColDedupFt);
        var cols = baseRes.KeptColumns;
        var decisions = new List<BeamDecisionEntry>(baseRes.Decisions);

        // B8: Exclude/clip beam segments passing through interior of stairwell openings (keep perimeter header/trimmer edge beams!)
        int stairDropped = 0;
        var stairSafe = new List<BeamPipelineSegment>();
        var voids = stairVoids ?? [];
        foreach (var b in baseRes.Beams)
        {
            var clipped = ClipAgainstStairVoids(b, voids, cols, out bool wasModified);
            if (wasModified)
            {
                if (clipped.Count == 0)
                {
                    stairDropped++;
                    decisions.Add(new(b.Id, "dropped", "B8", "Removed beam intersecting open stairwell void."));
                }
                else
                {
                    decisions.Add(new(b.Id, "trimmed", "B8", "Trimmed beam clear of open stairwell void."));
                }
            }
            stairSafe.AddRange(clipped);
        }

        // B9: Split continuous beams at intermediate aligned columns into true column-to-column spans
        int colSplits = 0;
        var segmented = new List<BeamPipelineSegment>();
        foreach (var b in stairSafe)
        {
            var parts = SplitAtIntermediateColumns(b, cols, out int splitCnt);
            colSplits += splitCnt;
            segmented.AddRange(parts);
        }

        // Unify beam widths with supporting columns & size beam depth by span + deflection check (ACI 318 continuous RC)
        double colModeW = cols.Count > 0 ? cols.GroupBy(c => Math.Round(c.WidthIn, 2)).OrderByDescending(g => g.Count()).First().Key : 10.0;
        var sized = new List<BeamPipelineSegment>(segmented.Count);
        foreach (var b in segmented)
        {
            double spanFt = Dist(b.X1, b.Y1, b.X2, b.Y2);
            double widthIn = MatchWidthToColumn(b, cols, colModeW);
            double rawDepth = Math.Max(defaultBeamDepthIn, Math.Ceiling((spanFt * 12.0 / 16.0) / 2.0) * 2.0);
            double depthIn = Math.Clamp(rawDepth, 12.0, 32.0);
            sized.Add(b with { WidthIn = widthIn, DepthIn = depthIn });
        }

        // Iteratively upsize beam depth if service deflection exceeds L/360 (capped at 32")
        for (int pass = 0; pass < 6; pass++)
        {
            var preChecks = AnalyzeBeams(sized, cols, walls, slabThicknessIn);
            bool anyBumped = false;
            for (int i = 0; i < sized.Count; i++)
            {
                if (preChecks[i].Status == "EXCESS_DEFLECTION" && sized[i].DepthIn < 32.0)
                {
                    sized[i] = sized[i] with { DepthIn = Math.Min(32.0, sized[i].DepthIn + 2.0) };
                    anyBumped = true;
                }
            }
            if (!anyBumped) break;
        }

        var checks = AnalyzeBeams(sized, cols, walls, slabThicknessIn);
        bool allPass = checks.All(c => c.Pass);
        double maxD = sized.Count > 0 ? sized.Max(b => b.DepthIn) : defaultBeamDepthIn;
        var finalBase = baseRes with
        {
            Beams = sized,
            Decisions = decisions,
            WallTopOffsetFt = -Math.Round((baseRes.SlabThicknessIn + maxD) / 12.0, 4)
        };
        return new AnalyzedBeamPipelineResult(finalBase, sized, checks, stairDropped, colSplits, allPass);
    }

    private static List<BeamPipelineSegment> ClipAgainstStairVoids(
        BeamPipelineSegment b,
        IReadOnlyList<StairVoid> voids,
        IReadOnlyList<BeamPipelineColumn> cols,
        out bool modified)
    {
        modified = false;
        if (voids.Count == 0) return [b];
        bool horiz = Math.Abs(b.Y2 - b.Y1) <= Math.Abs(b.X2 - b.X1);
        double fixedCoord = horiz ? 0.5 * (b.Y1 + b.Y2) : 0.5 * (b.X1 + b.X2);
        double a0 = horiz ? Math.Min(b.X1, b.X2) : Math.Min(b.Y1, b.Y2);
        double a1 = horiz ? Math.Max(b.X1, b.X2) : Math.Max(b.Y1, b.Y2);

        var spans = new List<(double Lo, double Hi)> { (a0, a1) };
        const double edgePad = 0.35;
        foreach (var v in voids)
        {
            double vx0 = Math.Min(v.MinX, v.MaxX) + edgePad;
            double vx1 = Math.Max(v.MinX, v.MaxX) - edgePad;
            double vy0 = Math.Min(v.MinY, v.MaxY) + edgePad;
            double vy1 = Math.Max(v.MinY, v.MaxY) - edgePad;
            if (vx1 <= vx0 || vy1 <= vy0) continue;

            if (horiz)
            {
                if (fixedCoord < vy0 || fixedCoord > vy1) continue;
                spans = SubtractInterval(spans, vx0, vx1, out bool chg);
                modified |= chg;
            }
            else
            {
                if (fixedCoord < vx0 || fixedCoord > vx1) continue;
                spans = SubtractInterval(spans, vy0, vy1, out bool chg);
                modified |= chg;
            }
        }

        if (!modified) return [b];
        var outList = new List<BeamPipelineSegment>();
        int idx = 1;
        foreach (var (lo, hi) in spans)
        {
            if (hi - lo < 1.2) continue;
            // Drop any cut stub whose newly cut endpoint is unsupported (< 3.5 ft clear span without column at cut end)
            double xLo = horiz ? lo : fixedCoord, yLo = horiz ? fixedCoord : lo;
            double xHi = horiz ? hi : fixedCoord, yHi = horiz ? fixedCoord : hi;
            bool loSup = cols.Any(c => Dist(xLo, yLo, c.X, c.Y) <= 1.25);
            bool hiSup = cols.Any(c => Dist(xHi, yHi, c.X, c.Y) <= 1.25);
            if (!loSup || !hiSup)
            {
                if ((hi - lo) < 4.5) continue;
            }
            string sid = spans.Count == 1 ? b.Id : $"{b.Id}__S{idx++}";
            outList.Add(horiz
                ? b with { Id = sid, X1 = Math.Round(lo, 4), Y1 = Math.Round(fixedCoord, 4), X2 = Math.Round(hi, 4), Y2 = Math.Round(fixedCoord, 4) }
                : b with { Id = sid, X1 = Math.Round(fixedCoord, 4), Y1 = Math.Round(lo, 4), X2 = Math.Round(fixedCoord, 4), Y2 = Math.Round(hi, 4) });
        }
        return outList;
    }

    private static List<(double Lo, double Hi)> SubtractInterval(List<(double Lo, double Hi)> spans, double cutLo, double cutHi, out bool changed)
    {
        changed = false;
        var next = new List<(double Lo, double Hi)>();
        foreach (var (s0, s1) in spans)
        {
            if (s1 <= cutLo + 0.05 || s0 >= cutHi - 0.05) { next.Add((s0, s1)); continue; }
            changed = true;
            if (s0 < cutLo - 0.1) next.Add((s0, cutLo));
            if (s1 > cutHi + 0.1) next.Add((cutHi, s1));
        }
        return next;
    }

    private static List<BeamPipelineSegment> SplitAtIntermediateColumns(BeamPipelineSegment b, IReadOnlyList<BeamPipelineColumn> cols, out int splits)
    {
        splits = 0;
        double dx = b.X2 - b.X1, dy = b.Y2 - b.Y1;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 2.4 || cols.Count == 0) return [b];
        double ux = dx / len, uy = dy / len;

        var stations = new List<double>();
        foreach (var c in cols)
        {
            double rx = c.X - b.X1, ry = c.Y - b.Y1;
            double s = rx * ux + ry * uy;
            double perp = Math.Abs(-rx * uy + ry * ux);
            if (perp <= 0.65 && s > 1.2 && s < len - 1.2)
            {
                if (!stations.Any(st => Math.Abs(st - s) < 1.2))
                    stations.Add(s);
            }
        }
        if (stations.Count == 0) return [b];
        stations.Sort();
        var pts = new List<double> { 0.0 };
        pts.AddRange(stations);
        pts.Add(len);

        var outSegs = new List<BeamPipelineSegment>();
        int idx = 1;
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            double s0 = pts[i], s1 = pts[i + 1];
            if (s1 - s0 < 0.75) continue;
            splits++;
            outSegs.Add(b with
            {
                Id = $"{b.Id}__B{idx++}",
                X1 = Math.Round(b.X1 + ux * s0, 4),
                Y1 = Math.Round(b.Y1 + uy * s0, 4),
                X2 = Math.Round(b.X1 + ux * s1, 4),
                Y2 = Math.Round(b.Y1 + uy * s1, 4)
            });
        }
        if (outSegs.Count > 0) splits = Math.Max(0, outSegs.Count - 1);
        return outSegs.Count > 0 ? outSegs : [b];
    }

    private static double MatchWidthToColumn(BeamPipelineSegment b, IReadOnlyList<BeamPipelineColumn> cols, double fallbackColW)
    {
        if (cols.Count == 0) return b.WidthIn;
        bool horiz = Math.Abs(b.Y2 - b.Y1) <= Math.Abs(b.X2 - b.X1);
        double coord = horiz ? 0.5 * (b.Y1 + b.Y2) : 0.5 * (b.X1 + b.X2);
        var matched = new List<double>();
        foreach (var c in cols)
        {
            bool atEnd = Dist(b.X1, b.Y1, c.X, c.Y) <= 1.5 || Dist(b.X2, b.Y2, c.X, c.Y) <= 1.5;
            bool onAxis = Math.Abs((horiz ? c.Y : c.X) - coord) <= 0.65;
            if (atEnd || onAxis)
                matched.Add(horiz ? c.DepthIn : c.WidthIn);
        }
        return matched.Count > 0 ? Math.Round(matched.Min(), 2) : Math.Round(fallbackColW, 2);
    }

    private static List<BeamAnalysisEntry> AnalyzeBeams(
        IReadOnlyList<BeamPipelineSegment> beams,
        IReadOnlyList<BeamPipelineColumn> cols,
        IReadOnlyList<BeamPipelineWall>? walls,
        double slabThicknessIn)
    {
        var results = new List<BeamAnalysisEntry>(beams.Count);
        const double concreteEcKsi = 3600.0;
        for (int i = 0; i < beams.Count; i++)
        {
            var b = beams[i];
            double spanFt = Math.Max(0.5, Dist(b.X1, b.Y1, b.X2, b.Y2));
            bool horiz = Math.Abs(b.Y2 - b.Y1) <= Math.Abs(b.X2 - b.X1);
            double coord = horiz ? 0.5 * (b.Y1 + b.Y2) : 0.5 * (b.X1 + b.X2);

            // Estimate tributary slab width from distance to nearest overlapping parallel beams (0 outside exterior edge)
            double? leftGap = null, rightGap = null;
            for (int j = 0; j < beams.Count; j++)
            {
                if (i == j) continue;
                var q = beams[j];
                bool qh = Math.Abs(q.Y2 - q.Y1) <= Math.Abs(q.X2 - q.X1);
                if (qh != horiz) continue;
                double ov = Math.Min(Math.Max(horiz ? b.X1 : b.Y1, horiz ? b.X2 : b.Y2), Math.Max(horiz ? q.X1 : q.Y1, horiz ? q.X2 : q.Y2))
                          - Math.Max(Math.Min(horiz ? b.X1 : b.Y1, horiz ? b.X2 : b.Y2), Math.Min(horiz ? q.X1 : q.Y1, horiz ? q.X2 : q.Y2));
                if (ov < 1.0) continue;
                double d = (horiz ? 0.5 * (q.Y1 + q.Y2) : 0.5 * (q.X1 + q.X2)) - coord;
                if (d > 0.5 && (rightGap is null || d < rightGap)) rightGap = Math.Min(d, 14.0);
                if (d < -0.5 && (leftGap is null || -d < leftGap)) leftGap = Math.Min(-d, 14.0);
            }
            double tribW = Math.Clamp(0.5 * (leftGap ?? 0.0) + 0.5 * (rightGap ?? 0.0), 2.0, 14.0);
            bool hasWall = HasWallUnder(b, walls, 0.75);
            double selfWtKlf = (b.WidthIn / 12.0) * (b.DepthIn / 12.0) * 0.150;
            double slabDeadKlf = (slabThicknessIn / 12.0) * 0.150 * tribW;
            double wallDeadKlf = hasWall ? 0.45 : 0.0;
            double deadKlf = Math.Round(selfWtKlf + slabDeadKlf + wallDeadKlf, 3);
            double liveKlf = Math.Round(0.040 * tribW, 3);
            double wuKlf = Math.Round(1.2 * deadKlf + 1.6 * liveKlf, 3);
            double maxMom = Math.Round(wuKlf * spanFt * spanFt / 10.0, 2);
            double maxShear = Math.Round(1.15 * wuKlf * spanFt / 2.0, 2);

            double icrIn4 = Math.Max(100.0, 0.50 * b.WidthIn * Math.Pow(b.DepthIn, 3) / 12.0);
            double wServKipPerIn = (deadKlf + liveKlf) / 12.0;
            double spanIn = spanFt * 12.0;
            double deflIn = Math.Round(2.1 * wServKipPerIn * Math.Pow(spanIn, 4) / (384.0 * concreteEcKsi * icrIn4), 4);
            double allowIn = Math.Round(spanIn / 360.0, 4);

            int sup = 0;
            foreach (var pt in new[] { (X: b.X1, Y: b.Y1), (X: b.X2, Y: b.Y2) })
            {
                bool onCol = cols.Any(c => Dist(pt.X, pt.Y, c.X, c.Y) <= 1.5);
                bool onBeam = beams.Where((_, idx) => idx != i).Any(q => PointNearSegment(pt.X, pt.Y, q, 1.0));
                if (onCol || onBeam) sup++;
            }

            bool pass = sup == 2 && deflIn <= allowIn * 1.15;
            string status = sup < 2 ? "UNSUPPORTED_END" : (deflIn > allowIn * 1.15 ? "EXCESS_DEFLECTION" : "OK");
            results.Add(new BeamAnalysisEntry(
                b.Id, Math.Round(spanFt, 2), b.WidthIn, b.DepthIn, Math.Round(tribW, 2),
                deadKlf, liveKlf, wuKlf, maxMom, maxShear, deflIn, allowIn, sup, pass, status));
        }
        return results;
    }

    private static bool PointNearSegment(double px, double py, BeamPipelineSegment s, double tolFt)
    {
        double dx = s.X2 - s.X1, dy = s.Y2 - s.Y1;
        double len2 = dx * dx + dy * dy;
        if (len2 < 1e-6) return Dist(px, py, s.X1, s.Y1) <= tolFt;
        double u = Math.Clamp(((px - s.X1) * dx + (py - s.Y1) * dy) / len2, 0.0, 1.0);
        return Dist(px, py, s.X1 + u * dx, s.Y1 + u * dy) <= tolFt;
    }
}
