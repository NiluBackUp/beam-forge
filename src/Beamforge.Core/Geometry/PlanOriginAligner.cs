using Beamforge.Core.Models;

namespace Beamforge.Core.Geometry;

public sealed record OuterWallBoundsPx(
    double WestCenterX,
    double EastCenterX,
    double NorthCenterY,
    double SouthCenterY,
    double AvgThicknessPx);

public sealed record AutoAlignResult(
    double OriginXPx,
    double OriginYPx,
    double PixelsPerFoot,
    int ImageWidthPx,
    int ImageHeightPx,
    double ScaleDriftPct,
    double OriginShiftXPx,
    double OriginShiftYPx,
    OuterWallBoundsPx ReferenceBoundsPx,
    OuterWallBoundsPx TargetBoundsPx,
    string Summary);

public sealed record LoadPathIssue(
    string Severity, // "info" | "warning" | "error"
    string ElementBfId,
    string Code,
    string Message);

public sealed record ColumnExtensionReport(
    int ExtendedExteriorCount,
    int SkippedInternalOrCanopyCount,
    int KeptUpperInternalCount,
    int AlreadyPresentCount,
    List<ExtractedColumn> ExtendedColumns,
    List<string> SkippedLowerColumnIds,
    List<string> OpeningClearanceWarnings);

public sealed record VerticalLoadPathReport(
    int UpperColumnCount,
    int DirectlySupportedColumns,
    int BeamSupportedColumns,
    int UnsupportedColumns,
    double MaxExteriorDriftIn,
    List<LoadPathIssue> Issues);

/// <summary>
/// Deterministic multi-floor origin aligner and vertical load-path checker.
/// Locks upper-floor images (e.g., Level 2) onto Level 1's exact world origin (0,0)
/// by matching exterior poché wall centerlines — never copies stale Level 1 coordinates
/// or hard-codes image dimensions.
/// </summary>
public static class PlanOriginAligner
{
    public static OuterWallBoundsPx DetectOuterWallBounds(RgbImage image)
    {
        int w = image.Width, h = image.Height;
        // Identify dominant poché gray luminance peak (robust across light/dark CAD exports)
        var hist = new int[256];
        for (int y = 0; y < h; y += 2)
        {
            for (int x = 0; x < w; x += 2)
            {
                var (r, g, b) = image.GetPixel(x, y);
                int maxC = Math.Max(r, Math.Max(g, b));
                int minC = Math.Min(r, Math.Min(g, b));
                if (maxC - minC <= 18)
                {
                    int lum = (r + g + b) / 3;
                    if (lum >= 100 && lum <= 195) hist[lum]++;
                }
            }
        }
        int peakLum = 148, peakCnt = 0;
        for (int l = 105; l <= 185; l++)
        {
            if (hist[l] > peakCnt) { peakCnt = hist[l]; peakLum = l; }
        }
        int lo = Math.Max(100, peakLum - 18);
        int hi = Math.Min(195, peakLum + 18);

        var rowCounts = new int[h];
        var colCounts = new int[w];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                var (r, g, b) = image.GetPixel(x, y);
                int maxC = Math.Max(r, Math.Max(g, b));
                int minC = Math.Min(r, Math.Min(g, b));
                if (maxC - minC <= 18)
                {
                    int lum = (r + g + b) / 3;
                    if (lum >= lo && lum <= hi)
                    {
                        rowCounts[y]++;
                        colCounts[x]++;
                    }
                }
            }
        }

        // Find thick continuous vertical wall peaks (exterior west & main east walls)
        int minColHits = Math.Max(80, h / 6);
        var vBands = FindBands(colCounts, minColHits, minWidth: 10);
        // Find thick continuous horizontal wall peaks (north kitchen/bed & south garage/master walls)
        int minRowHits = Math.Max(60, w / 6);
        var hBands = FindBands(rowCounts, minRowHits, minWidth: 10);

        if (vBands.Count < 2 || hBands.Count < 2)
        {
            // Fallback to slightly lower hit ratio for stepped/narrow plans
            vBands = FindBands(colCounts, Math.Max(45, h / 10), minWidth: 8);
            hBands = FindBands(rowCounts, Math.Max(45, w / 10), minWidth: 8);
        }

        if (vBands.Count < 2 || hBands.Count < 2)
            throw new InvalidOperationException($"Could not detect outer poché wall bounds cleanly ({vBands.Count} vertical, {hBands.Count} horizontal bands).");

        // West = leftmost strong vertical band; East = rightmost strong main vertical band (skip tiny bump-out if narrower)
        var westBand = vBands[0];
        var eastBand = vBands[^1];
        if (vBands.Count >= 3 && eastBand.Peak < westBand.Peak * 0.60)
            eastBand = vBands[^2];

        var northBand = hBands[0];
        var southBand = hBands[^1];

        double avgT = (westBand.Width + eastBand.Width + northBand.Width + southBand.Width) * 0.25;
        return new OuterWallBoundsPx(westBand.Center, eastBand.Center, northBand.Center, southBand.Center, avgT);
    }

    private static List<(int Start, int End, double Center, int Width, int Peak)> FindBands(int[] counts, int threshold, int minWidth)
    {
        var bands = new List<(int, int, double, int, int)>();
        int s = -1, peak = 0;
        for (int i = 0; i < counts.Length; i++)
        {
            if (counts[i] >= threshold)
            {
                if (s < 0) { s = i; peak = counts[i]; }
                else if (counts[i] > peak) peak = counts[i];
            }
            else if (s >= 0)
            {
                int width = i - s;
                if (width >= minWidth)
                    bands.Add((s, i - 1, (s + i - 1) * 0.5, width, peak));
                s = -1; peak = 0;
            }
        }
        if (s >= 0 && (counts.Length - s) >= minWidth)
            bands.Add((s, counts.Length - 1, (s + counts.Length - 1) * 0.5, counts.Length - s, peak));
        return bands;
    }

    /// <summary>
    /// Computes the exact (originXPx, originYPx, pixelsPerFoot) for an upper-floor image so its
    /// West and North exterior wall centerlines map directly to Level 1's world coordinates.
    /// </summary>
    public static AutoAlignResult AlignToReference(
        RgbImage refImage,
        double refOriginXPx,
        double refOriginYPx,
        double refPixelsPerFoot,
        RgbImage targetImage)
    {
        var refB = DetectOuterWallBounds(refImage);
        var tgtB = DetectOuterWallBounds(targetImage);

        double refSpanX = Math.Max(1.0, refB.EastCenterX - refB.WestCenterX);
        double refSpanY = Math.Max(1.0, refB.SouthCenterY - refB.NorthCenterY);
        double tgtSpanX = Math.Max(1.0, tgtB.EastCenterX - tgtB.WestCenterX);
        double tgtSpanY = Math.Max(1.0, tgtB.SouthCenterY - tgtB.NorthCenterY);

        double scaleX = refPixelsPerFoot * (tgtSpanX / refSpanX);
        double scaleY = refPixelsPerFoot * (tgtSpanY / refSpanY);
        double effPpf = (scaleX + scaleY) * 0.5;
        double scaleDriftPct = Math.Abs(scaleX - scaleY) / Math.Max(1e-6, effPpf) * 100.0;

        // If span matches reference within 2%, keep exact reference pixelsPerFoot so grids align identically!
        if (Math.Abs(effPpf - refPixelsPerFoot) / refPixelsPerFoot <= 0.02)
            effPpf = refPixelsPerFoot;

        double refWestFt = (refB.WestCenterX - refOriginXPx) / refPixelsPerFoot;
        double refNorthFt = (refB.NorthCenterY - refOriginYPx) / refPixelsPerFoot;

        double targetOriginX = Math.Round(tgtB.WestCenterX - refWestFt * effPpf, 2);
        double targetOriginY = Math.Round(tgtB.NorthCenterY - refNorthFt * effPpf, 2);

        double dx = Math.Round(targetOriginX - refOriginXPx, 2);
        double dy = Math.Round(targetOriginY - refOriginYPx, 2);
        string summary =
            $"Auto-aligned origin ({refOriginXPx:0.##},{refOriginYPx:0.##}) -> ({targetOriginX:0.##},{targetOriginY:0.##}) px " +
            $"(shift dx={dx:+0.##;-0.##;0} px, dy={dy:+0.##;-0.##;0} px @ {effPpf:0.##} px/ft, scaleDrift={scaleDriftPct:0.00}%).";

        return new AutoAlignResult(
            targetOriginX, targetOriginY, Math.Round(effPpf, 4),
            targetImage.Width, targetImage.Height,
            Math.Round(scaleDriftPct, 3), dx, dy, refB, tgtB, summary);
    }

    /// <summary>
    /// Extends ONLY exterior perimeter columns upward from a lower floor onto an upper floor.
    /// Never copies internal/center columns, canopy posts, doors, or windows from the lower floor —
    /// internal columns and all openings come strictly from the upper floor's own plan.
    /// Also flags any upper-floor door/window with &lt; 0.90 ft jamb clearance from an extended column.
    /// </summary>
    public static ColumnExtensionReport ExtendExteriorColumnsForNextFloor(
        FloorExtraction lower,
        FloorExtraction upper,
        double upperFloorHeightFt = 10.0,
        double extWallTolFt = 1.0,
        double dedupTolFt = 1.0,
        double minOpeningClearanceFt = 0.90)
    {
        var lowerExtWalls = lower.Walls
            .Where(w => string.Equals(w.Kind, "external", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var upperExtWalls = upper.Walls
            .Where(w => string.Equals(w.Kind, "external", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var extended = new List<ExtractedColumn>();
        var skippedIds = new List<string>();
        int alreadyPresent = 0;

        bool IsExteriorColumn(ExtractedColumn c) =>
            lowerExtWalls.Any(w => PointToSegDist(c.CenterFt, w.StartFt, w.EndFt) <= extWallTolFt);

        int nextIdx = upper.Columns.Count + 1;
        foreach (var lc in lower.Columns)
        {
            if (!IsExteriorColumn(lc))
            {
                skippedIds.Add(lc.BfId);
                continue;
            }

            bool exists = upper.Columns.Any(uc => Dist(uc.CenterFt, lc.CenterFt) <= dedupTolFt);
            if (exists)
            {
                alreadyPresent++;
                continue;
            }

            var newCol = new ExtractedColumn(
                BfId: $"EXT-COL-{nextIdx++:D2}",
                BfCode: "C1",
                CenterFt: lc.CenterFt,
                WidthIn: lc.WidthIn,
                DepthIn: lc.DepthIn,
                HeightFt: upperFloorHeightFt,
                Confidence: Math.Max(0.95, lc.Confidence),
                Evidence: $"Extended upward from {lower.FloorName} exterior column '{lc.BfId}' (openings & internal columns kept from {upper.FloorName}).");
            extended.Add(newCol);
        }

        // Count upper floor's own internal columns (not lying on upper exterior walls)
        int keptUpperInternal = upper.Columns.Count(uc =>
            !upperExtWalls.Any(w => PointToSegDist(uc.CenterFt, w.StartFt, w.EndFt) <= extWallTolFt));

        // Check jamb clearance between ALL upper openings (Level 2's own doors/windows) and extended exterior columns
        var clearanceWarnings = new List<string>();
        var upperWallsById = upper.Walls.ToDictionary(w => w.BfId, StringComparer.OrdinalIgnoreCase);
        foreach (var col in extended)
        {
            double colHalfFt = Math.Max(col.WidthIn, col.DepthIn) / 24.0;
            foreach (var op in upper.Openings)
            {
                if (!upperWallsById.TryGetValue(op.HostWallBfId, out var host)) continue;
                if (!string.Equals(host.Kind, "external", StringComparison.OrdinalIgnoreCase)) continue;
                double opDist = PointToSegDist(col.CenterFt, host.StartFt, host.EndFt);
                if (opDist > extWallTolFt) continue;
                double centerDist = Dist(col.CenterFt, op.CenterFt);
                double opHalfFt = op.WidthIn / 24.0;
                double clearance = centerDist - (opHalfFt + colHalfFt);
                if (clearance < minOpeningClearanceFt)
                {
                    clearanceWarnings.Add(
                        $"Extended column '{col.BfId}' ({col.CenterFt.X:0.00},{col.CenterFt.Y:0.00}) is {clearance:0.00} ft from {upper.FloorName} {op.Kind} '{op.BfId}' (min {minOpeningClearanceFt:0.00} ft) — review opening position on {upper.FloorName}.");
                }
            }
        }

        return new ColumnExtensionReport(
            extended.Count,
            skippedIds.Count,
            keptUpperInternal,
            alreadyPresent,
            extended,
            skippedIds,
            clearanceWarnings);
    }

    /// <summary>
    /// Verifies that upper-floor columns transfer load cleanly onto lower-floor columns or beams
    /// and that exterior walls align vertically with Level 1's structural envelope.
    /// </summary>
    public static VerticalLoadPathReport VerifyVerticalLoadPath(FloorExtraction lower, FloorExtraction upper, double colTolFt = 1.0, double beamTolFt = 0.9)
    {
        var issues = new List<LoadPathIssue>();
        int direct = 0, beamSup = 0, unsupported = 0;

        foreach (var col in upper.Columns)
        {
            bool onLowerCol = lower.Columns.Any(lc => Dist(col.CenterFt, lc.CenterFt) <= colTolFt);
            if (onLowerCol) { direct++; continue; }

            bool onLowerBeam = lower.Beams.Any(b => PointToSegDist(col.CenterFt, b.StartFt, b.EndFt) <= beamTolFt);
            bool onLowerWall = lower.Walls.Any(w => w.IsStructural && PointToSegDist(col.CenterFt, w.StartFt, w.EndFt) <= beamTolFt);
            if (onLowerBeam || onLowerWall)
            {
                beamSup++;
                issues.Add(new("info", col.BfId, "COL_TRANSFER_SUPPORTED",
                    $"Upper column '{col.BfId}' at ({col.CenterFt.X:0.00},{col.CenterFt.Y:0.00}) transfers via Level 1 {(onLowerBeam ? "beam" : "bearing wall")}."));
                continue;
            }

            unsupported++;
            issues.Add(new("warning", col.BfId, "COL_FLOATING_UPPER",
                $"Upper column '{col.BfId}' at ({col.CenterFt.X:0.00},{col.CenterFt.Y:0.00}) has no direct column/beam/bearing wall below."));
        }

        double maxDriftIn = 0.0;
        var lowerExt = lower.Walls.Where(w => string.Equals(w.Kind, "external", StringComparison.OrdinalIgnoreCase)).ToList();
        var upperExt = upper.Walls.Where(w => string.Equals(w.Kind, "external", StringComparison.OrdinalIgnoreCase)).ToList();
        if (lowerExt.Count > 0 && upperExt.Count > 0)
        {
            double lMinX = lowerExt.Min(w => Math.Min(w.StartFt.X, w.EndFt.X));
            double lMaxX = lowerExt.Max(w => Math.Max(w.StartFt.X, w.EndFt.X));
            double lMinY = lowerExt.Min(w => Math.Min(w.StartFt.Y, w.EndFt.Y));
            double lMaxY = lowerExt.Max(w => Math.Max(w.StartFt.Y, w.EndFt.Y));
            double uMinX = upperExt.Min(w => Math.Min(w.StartFt.X, w.EndFt.X));
            double uMaxX = upperExt.Max(w => Math.Max(w.StartFt.X, w.EndFt.X));
            double uMinY = upperExt.Min(w => Math.Min(w.StartFt.Y, w.EndFt.Y));
            double uMaxY = upperExt.Max(w => Math.Max(w.StartFt.Y, w.EndFt.Y));
            maxDriftIn = Math.Max(
                Math.Max(Math.Abs(lMinX - uMinX), Math.Abs(lMaxX - uMaxX)),
                Math.Max(Math.Abs(lMinY - uMinY), Math.Abs(lMaxY - uMaxY))) * 12.0;
            if (maxDriftIn > 2.0)
            {
                issues.Add(new("warning", "ENVELOPE", "ENVELOPE_ORIGIN_DRIFT",
                    $"Upper-floor exterior envelope drifts {maxDriftIn:0.0}\" from Level 1 — re-align origin before building."));
            }
        }

        return new VerticalLoadPathReport(upper.Columns.Count, direct, beamSup, unsupported, Math.Round(maxDriftIn, 2), issues);
    }

    private static double Dist(Point2D a, Point2D b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static double PointToSegDist(Point2D p, Point2D a, Point2D b)
    {
        double vx = b.X - a.X, vy = b.Y - a.Y;
        double l2 = vx * vx + vy * vy;
        if (l2 <= 1e-9) return Dist(p, a);
        double t = Math.Clamp(((p.X - a.X) * vx + (p.Y - a.Y) * vy) / l2, 0, 1);
        return Dist(p, new Point2D(a.X + t * vx, a.Y + t * vy));
    }
}
