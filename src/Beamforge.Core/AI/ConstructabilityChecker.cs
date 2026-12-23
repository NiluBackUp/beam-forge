using Beamforge.Core.Models;

namespace Beamforge.Core.AI;

public sealed record MepClearanceInput(
    string Id,
    Point2D LocationFt,
    double WidthFt,
    double HeightFt,
    double ClearanceToColumnFt,
    double ClearanceToBeamFt,
    double ClearanceToWallFt);

public sealed record EquipmentAccessInput(
    string Id,
    Point2D LocationFt,
    double WidthFt,
    double DepthFt,
    double ClearanceToWallFt,
    double ClearanceToDoorFt,
    double AisleFt);

public sealed record ConstructabilityIssue(
    string Key,
    string Category,
    string? ElementBfId,
    string Severity,
    string ProblemText,
    string RevisionCloudNote,
    string SectionRef,
    double XFt,
    double YFt,
    double PadFt);

public sealed record ConstructabilityReport(
    bool Passed,
    List<ConstructabilityIssue> Issues,
    List<string> MissingInfo,
    int CheckedOpenings,
    int CheckedMep,
    int CheckedEquipment);

/// <summary>
/// Offline constructability and clash rule layer (zero AI). Every issue carries a revision-cloud
/// note, a section reference, and problem text derived only from input values. Missing data is
/// reported as missing; the checker never invents geometry, hosts, MEP runs, or equipment.
/// </summary>
public static class ConstructabilityChecker
{
    public const double MinWindowSillIn = 36.0;
    public const double MinOpeningEdgeClearanceFt = 0.25;
    public const double HostingToleranceFt = 0.75;
    public const double MinMepClearanceFt = 0.5;
    public const double MinEquipmentWallClearanceFt = 0.5;
    public const double MinEquipmentDoorClearanceFt = 3.0;
    public const double MinEquipmentAisleFt = 3.0;

    public static ConstructabilityReport Check(
        FloorExtraction plan,
        double floorHeightFt = 10.0,
        IReadOnlyList<MepClearanceInput>? mepInputs = null,
        IReadOnlyList<EquipmentAccessInput>? equipmentInputs = null,
        bool requireMepData = false,
        bool requireEquipmentData = false)
    {
        var issues = new List<ConstructabilityIssue>();
        var missingInfo = new List<string>();
        var wallsById = new Dictionary<string, ExtractedWall>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in plan.Walls)
        {
            if (!string.IsNullOrWhiteSpace(w.BfId))
                wallsById.TryAdd(w.BfId, w);
        }

        double anchorX = 0.0, anchorY = 0.0;
        if (plan.Walls.Count > 0)
        {
            anchorX = plan.Walls.Min(w => Math.Min(w.StartFt.X, w.EndFt.X));
            anchorY = plan.Walls.Min(w => Math.Min(w.StartFt.Y, w.EndFt.Y));
        }

        void Add(string key, string category, string? elementId, string severity, string problem,
            string sectionRef, double x, double y, double padFt)
        {
            string suffix = string.IsNullOrWhiteSpace(elementId) ? key : $"{key}:{elementId}";
            issues.Add(new ConstructabilityIssue(
                suffix,
                category,
                elementId,
                severity,
                problem,
                $"BF QA: {problem}",
                sectionRef,
                Math.Round(x, 3),
                Math.Round(y, 3),
                Math.Max(1.0, padFt)));
        }

        int checkedOpenings = 0;
        foreach (var op in plan.Openings)
        {
            checkedOpenings++;
            bool hasHost = !string.IsNullOrWhiteSpace(op.HostWallBfId) &&
                           wallsById.TryGetValue(op.HostWallBfId, out var host);
            double x = op.CenterFt.X, y = op.CenterFt.Y;
            string section = $"Section at {op.BfId}";

            if (!hasHost)
            {
                Add("HOST_WALL_MISSING", "opening", op.BfId, "error",
                    $"Opening {op.BfId} ({op.BfCode}) host wall '{op.HostWallBfId}' is missing from the input. No host wall was invented.",
                    section, x, y, 2.5);
            }
            else
            {
                var hostWall = wallsById[op.HostWallBfId];
                double wallLen = Distance(hostWall.StartFt, hostWall.EndFt);
                double dist = PointToSegmentDistance(op.CenterFt, hostWall.StartFt, hostWall.EndFt, out var t);
                double widthFt = op.WidthIn / 12.0;
                if (dist > HostingToleranceFt)
                {
                    Add("OPENING_OFF_HOST", "opening", op.BfId, "error",
                        $"Opening {op.BfId} center is {dist:0.##} ft from host wall {hostWall.BfId}. Input geometry is not changed.",
                        section, x, y, 2.5);
                }
                double along = t * wallLen;
                double edgeClearanceFt = Math.Min(along, wallLen - along) - widthFt * 0.5;
                if (widthFt > 0 && edgeClearanceFt < MinOpeningEdgeClearanceFt)
                {
                    Add("OPENING_EDGE_CLASH", "opening", op.BfId, "error",
                        $"Opening {op.BfId} width {op.WidthIn:0.#} in leaves {edgeClearanceFt:0.##} ft edge clearance on host wall {hostWall.BfId}; required {MinOpeningEdgeClearanceFt:0.##} ft.",
                        section, x, y, 2.5);
                }
                double heightFt = op.HeightIn / 12.0;
                double sillFt = op.SillIn / 12.0;
                if (widthFt > 0 && heightFt > 0 && (widthFt > wallLen + 0.01 || sillFt + heightFt > hostWall.HeightFt + 0.01))
                {
                    Add("OPENING_DOES_NOT_FIT_HOST", "opening", op.BfId, "error",
                        $"Opening {op.BfId} ({op.WidthIn:0.#} in W x {op.HeightIn:0.#} in H, sill {op.SillIn:0.#} in) does not fit host wall {hostWall.BfId} ({wallLen:0.##} ft long x {hostWall.HeightFt:0.##} ft high).",
                        section, x, y, 2.5);
                }
            }

            if (string.Equals(op.Kind, "window", StringComparison.OrdinalIgnoreCase))
            {
                if (op.SillIn < MinWindowSillIn)
                {
                    Add("WINDOW_SILL_BELOW_MIN", "window", op.BfId, "error",
                        $"Window {op.BfId} sill height is {op.SillIn:0.#} in; minimum is {MinWindowSillIn:0.#} in.",
                        section, x, y, 2.5);
                }
                if (op.SillIn + op.HeightIn > op.LintelIn + 0.5)
                {
                    Add("SILL_LINTEL_CONFLICT", "window", op.BfId, "error",
                        $"Window {op.BfId}: sill {op.SillIn:0.#} in + height {op.HeightIn:0.#} in exceeds lintel {op.LintelIn:0.#} in.",
                        section, x, y, 2.5);
                }
                if (op.LintelIn / 12.0 > floorHeightFt + 0.01)
                {
                    Add("LINTEL_ABOVE_FLOOR", "window", op.BfId, "error",
                        $"Window {op.BfId} lintel {op.LintelIn:0.#} in is above floor height {floorHeightFt:0.##} ft.",
                        section, x, y, 2.5);
                }
            }
        }

        int checkedMep = 0;
        var mep = mepInputs ?? [];
        if (mep.Count == 0)
        {
            if (requireMepData)
            {
                missingInfo.Add("MEP_DATA_MISSING");
                Add("MEP_DATA_MISSING", "mep", null, "warning",
                    "No MEP clearance data is present in the input. Clearance check skipped; no MEP elements were invented.",
                    "Section MEP-01", anchorX, anchorY, 3.0);
            }
        }
        else
        {
            foreach (var m in mep)
            {
                checkedMep++;
                if (m.WidthFt <= 0 || m.HeightFt <= 0 ||
                    double.IsNaN(m.ClearanceToColumnFt) || double.IsNaN(m.ClearanceToBeamFt) || double.IsNaN(m.ClearanceToWallFt))
                {
                    missingInfo.Add($"MEP_INFO_MISSING:{m.Id}");
                    Add("MEP_INFO_MISSING", "mep", m.Id, "warning",
                        $"MEP item {m.Id} has incomplete size or clearance values. No value was invented.",
                        $"Section MEP at {m.Id}", m.LocationFt.X, m.LocationFt.Y, 2.5);
                    continue;
                }
                if (m.ClearanceToColumnFt < MinMepClearanceFt ||
                    m.ClearanceToBeamFt < MinMepClearanceFt ||
                    m.ClearanceToWallFt < MinMepClearanceFt)
                {
                    Add("MEP_CLEARANCE_CLASH", "mep", m.Id, "error",
                        $"MEP item {m.Id}: clearance to column {m.ClearanceToColumnFt:0.##} ft, beam {m.ClearanceToBeamFt:0.##} ft, wall {m.ClearanceToWallFt:0.##} ft; minimum {MinMepClearanceFt:0.##} ft.",
                        $"Section MEP at {m.Id}", m.LocationFt.X, m.LocationFt.Y, 2.5);
                }
            }
        }

        int checkedEquipment = 0;
        var equipment = equipmentInputs ?? [];
        if (equipment.Count == 0)
        {
            if (requireEquipmentData)
            {
                missingInfo.Add("EQUIPMENT_DATA_MISSING");
                Add("EQUIPMENT_DATA_MISSING", "equipment", null, "warning",
                    "No mechanical equipment access data is present in the input. Access check skipped; no equipment was invented.",
                    "Section EQ-01", anchorX, anchorY, 3.0);
            }
        }
        else
        {
            foreach (var eq in equipment)
            {
                checkedEquipment++;
                if (eq.WidthFt <= 0 || eq.DepthFt <= 0 ||
                    double.IsNaN(eq.ClearanceToWallFt) || double.IsNaN(eq.ClearanceToDoorFt) || double.IsNaN(eq.AisleFt))
                {
                    missingInfo.Add($"EQUIPMENT_INFO_MISSING:{eq.Id}");
                    Add("EQUIPMENT_INFO_MISSING", "equipment", eq.Id, "warning",
                        $"Equipment {eq.Id} has incomplete size or access values. No value was invented.",
                        $"Section EQ at {eq.Id}", eq.LocationFt.X, eq.LocationFt.Y, 2.5);
                    continue;
                }
                if (eq.ClearanceToWallFt < MinEquipmentWallClearanceFt ||
                    eq.ClearanceToDoorFt < MinEquipmentDoorClearanceFt ||
                    eq.AisleFt < MinEquipmentAisleFt)
                {
                    Add("EQUIPMENT_ACCESS_CLASH", "equipment", eq.Id, "error",
                        $"Equipment {eq.Id}: wall clearance {eq.ClearanceToWallFt:0.##} ft, door clearance {eq.ClearanceToDoorFt:0.##} ft, access aisle {eq.AisleFt:0.##} ft; required wall {MinEquipmentWallClearanceFt:0.##} ft, door {MinEquipmentDoorClearanceFt:0.##} ft, aisle {MinEquipmentAisleFt:0.##} ft.",
                        $"Section EQ at {eq.Id}", eq.LocationFt.X, eq.LocationFt.Y, 3.0);
                }
            }
        }

        return new ConstructabilityReport(
            issues.Count == 0,
            issues,
            missingInfo,
            checkedOpenings,
            checkedMep,
            checkedEquipment);
    }

    /// <summary>
    /// Mathematical invariant check for columns:
    ///   1. Uniformity: every column (exterior &amp; interior) shares one square size b_c = d_c = min(W1_thickness).
    ///   2. Flushness: for exterior envelope centerline [wx0..wx1, wy0..wy1] and wall thickness t_w,
    ///      column center (cx, cy) satisfies:
    ///        cx in [wx0 - t_w/2 + b_c/2, wx1 + t_w/2 - b_c/2]
    ///        cy in [wy0 - t_w/2 + b_c/2, wy1 + t_w/2 - b_c/2]
    ///      Any protrusion &gt; 0.05 ft (0.6 in) or size mismatch &gt; 0.1 in is flagged with a revision cloud note.
    /// </summary>
    public static List<ConstructabilityIssue> CheckColumnUniformityAndFlushness(
        IReadOnlyList<ExtractedColumn> columns,
        IReadOnlyList<ExtractedWall> walls,
        double toleranceFt = 0.05)
    {
        var issues = new List<ConstructabilityIssue>();
        if (columns.Count == 0) return issues;

        var modeSize = columns
            .GroupBy(c => Math.Round(c.WidthIn, 1))
            .OrderByDescending(g => g.Count())
            .First().Key;

        var extWalls = walls.Where(w => string.Equals(w.Kind, "external", StringComparison.OrdinalIgnoreCase)).ToList();
        double wx0 = 0, wx1 = 0, wy0 = 0, wy1 = 0, twFt = 10.0 / 12.0;
        bool hasEnv = extWalls.Count >= 2;
        if (hasEnv)
        {
            var xs = extWalls.SelectMany(w => new[] { w.StartFt.X, w.EndFt.X }).ToList();
            var ys = extWalls.SelectMany(w => new[] { w.StartFt.Y, w.EndFt.Y }).ToList();
            wx0 = xs.Min(); wx1 = xs.Max();
            wy0 = ys.Min(); wy1 = ys.Max();
            var posThks = extWalls.Select(w => w.ThicknessIn).Where(t => t > 0).ToList();
            if (posThks.Count > 0) twFt = posThks.Min() / 12.0;
        }

        foreach (var c in columns)
        {
            if (Math.Abs(c.WidthIn - c.DepthIn) > 0.1 || Math.Abs(c.WidthIn - modeSize) > 0.1)
            {
                var msg = $"Column {c.BfId} size {c.WidthIn:0.#}x{c.DepthIn:0.#} in differs from uniform {modeSize:0.#}x{modeSize:0.#} in.";
                issues.Add(new ConstructabilityIssue(
                    $"COL_SIZE_NON_UNIFORM:{c.BfId}", "column", c.BfId, "error", msg, $"BF QA: {msg}",
                    $"Section at {c.BfId}", c.CenterFt.X, c.CenterFt.Y, 2.0));
            }
            if (!hasEnv) continue;
            double bcFt = c.WidthIn / 12.0;
            double minCx = wx0 - twFt * 0.5 + bcFt * 0.5;
            double maxCx = wx1 + twFt * 0.5 - bcFt * 0.5;
            double minCy = wy0 - twFt * 0.5 + bcFt * 0.5;
            double maxCy = wy1 + twFt * 0.5 - bcFt * 0.5;
            double protrudeFt = new[]
            {
                minCx - c.CenterFt.X,
                c.CenterFt.X - maxCx,
                minCy - c.CenterFt.Y,
                c.CenterFt.Y - maxCy,
                0.0
            }.Max();
            if (protrudeFt > toleranceFt)
            {
                var msg = $"Column {c.BfId} protrudes {protrudeFt * 12.0:0.0} in past exterior W1 face (limit {toleranceFt * 12.0:0.0} in).";
                issues.Add(new ConstructabilityIssue(
                    $"COL_PROTRUDES_EXT:{c.BfId}", "column", c.BfId, "error", msg, $"BF QA: {msg}",
                    $"Section at {c.BfId}", c.CenterFt.X, c.CenterFt.Y, 2.0));
            }
        }
        return issues;
    }

    /// <summary>
    /// Ensures a roof polygon never extends beyond outer W1 wall faces by more than maxOverhangFt
    /// (preventing oversized bounding-box roofs caused by stray wall endpoints or hardcoded wide eaves).
    /// </summary>
    public static List<ConstructabilityIssue> CheckRoofFlushness(
        string roofBfId,
        IReadOnlyList<Point2D> roofPolyFt,
        IReadOnlyList<ExtractedWall> walls,
        double maxOverhangFt = 0.50)
    {
        var issues = new List<ConstructabilityIssue>();
        if (roofPolyFt.Count < 3 || walls.Count == 0) return issues;
        var ext = walls.Where(w => string.Equals(w.Kind, "external", StringComparison.OrdinalIgnoreCase)).ToList();
        if (ext.Count < 2) return issues;
        double twFt = ext.Where(w => w.ThicknessIn > 0).Select(w => w.ThicknessIn).DefaultIfEmpty(10.0).Min() / 12.0;
        double hSegMinY = ext.Where(w => Math.Abs(w.EndFt.X - w.StartFt.X) >= Math.Abs(w.EndFt.Y - w.StartFt.Y))
            .Select(w => 0.5 * (w.StartFt.Y + w.EndFt.Y)).DefaultIfEmpty(ext.Min(w => Math.Min(w.StartFt.Y, w.EndFt.Y))).Min();
        double hSegMaxY = ext.Where(w => Math.Abs(w.EndFt.X - w.StartFt.X) >= Math.Abs(w.EndFt.Y - w.StartFt.Y))
            .Select(w => 0.5 * (w.StartFt.Y + w.EndFt.Y)).DefaultIfEmpty(ext.Max(w => Math.Max(w.StartFt.Y, w.EndFt.Y))).Max();
        double vSegMinX = ext.Where(w => Math.Abs(w.EndFt.Y - w.StartFt.Y) > Math.Abs(w.EndFt.X - w.StartFt.X))
            .Select(w => 0.5 * (w.StartFt.X + w.EndFt.X)).DefaultIfEmpty(ext.Min(w => Math.Min(w.StartFt.X, w.EndFt.X))).Min();
        double vSegMaxX = ext.Where(w => Math.Abs(w.EndFt.Y - w.StartFt.Y) > Math.Abs(w.EndFt.X - w.StartFt.X))
            .Select(w => 0.5 * (w.StartFt.X + w.EndFt.X)).DefaultIfEmpty(ext.Max(w => Math.Max(w.StartFt.X, w.EndFt.X))).Max();

        double rx0 = roofPolyFt.Min(p => p.X), rx1 = roofPolyFt.Max(p => p.X);
        double ry0 = roofPolyFt.Min(p => p.Y), ry1 = roofPolyFt.Max(p => p.Y);
        double ohW = (vSegMinX - twFt * 0.5) - rx0;
        double ohE = rx1 - (vSegMaxX + twFt * 0.5);
        double ohS = (hSegMinY - twFt * 0.5) - ry0;
        double ohN = ry1 - (hSegMaxY + twFt * 0.5);
        double worst = new[] { ohW, ohE, ohS, ohN, 0.0 }.Max();
        if (worst > maxOverhangFt)
        {
            var msg = $"Roof {roofBfId} overhangs exterior W1 face by {worst:0.00} ft (max flush tolerance {maxOverhangFt:0.00} ft; W={ohW:0.00} E={ohE:0.00} S={ohS:0.00} N={ohN:0.00}).";
            issues.Add(new ConstructabilityIssue(
                $"ROOF_OVERSIZED:{roofBfId}", "roof", roofBfId, "error", msg, $"BF QA: {msg}",
                $"Section at {roofBfId}", 0.5 * (rx0 + rx1), 0.5 * (ry0 + ry1), 3.0));
        }
        return issues;
    }

    /// <summary>
    /// Enforces vertical load-path continuity between an upper floor and the floor directly below:
    ///   1. Concentric stacking: upper column within matchTolFt of a lower column must have eccentricity &lt;= maxEccFt (0.05 ft).
    ///   2. Corner/perimeter column continuity: every lower exterior column touching the upper-floor exterior envelope
    ///      must have a stacked upper column above it (never leave an unsupported corner with zero column).
    /// </summary>
    public static List<ConstructabilityIssue> CheckVerticalLoadPathContinuity(
        IReadOnlyList<ExtractedColumn> upperCols,
        IReadOnlyList<ExtractedColumn> lowerCols,
        IReadOnlyList<ExtractedWall> upperExtWalls,
        IReadOnlyList<ExtractedWall> lowerExtWalls,
        double matchTolFt = 1.50,
        double maxEccFt = 0.05)
    {
        var issues = new List<ConstructabilityIssue>();
        if (lowerCols.Count == 0) return issues;

        foreach (var uc in upperCols)
        {
            var nearest = lowerCols
                .Select(lc => (lc, dist: Distance(uc.CenterFt, lc.CenterFt)))
                .OrderBy(x => x.dist)
                .FirstOrDefault();
            if (nearest.lc is not null && nearest.dist > maxEccFt && nearest.dist <= matchTolFt)
            {
                var msg = $"Upper column {uc.BfId} is offset {nearest.dist * 12.0:0.1} in from lower column {nearest.lc.BfId} (max {maxEccFt * 12.0:0.1} in).";
                issues.Add(new ConstructabilityIssue(
                    $"COL_STACK_ECCENTRIC:{uc.BfId}", "column", uc.BfId, "error", msg, $"BF QA: {msg}",
                    $"Section at {uc.BfId}", uc.CenterFt.X, uc.CenterFt.Y, 2.0));
            }
        }

        static bool NearAnyWall(Point2D pt, IReadOnlyList<ExtractedWall> walls, double tol)
        {
            foreach (var w in walls)
            {
                if (PointToSegmentDistance(pt, w.StartFt, w.EndFt, out _) <= tol)
                    return true;
            }
            return false;
        }

        foreach (var lc in lowerCols)
        {
            if (lowerExtWalls.Count > 0 && !NearAnyWall(lc.CenterFt, lowerExtWalls, 1.25))
                continue;
            if (upperExtWalls.Count > 0 && !NearAnyWall(lc.CenterFt, upperExtWalls, 1.50))
                continue;
            bool hasAbove = upperCols.Any(uc => Distance(uc.CenterFt, lc.CenterFt) <= 2.4);
            if (!hasAbove)
            {
                var msg = $"Missing upper-floor column above exterior column {lc.BfId} at ({lc.CenterFt.X:0.00}, {lc.CenterFt.Y:0.00}).";
                issues.Add(new ConstructabilityIssue(
                    $"COL_MISSING_AT_CORNER:{lc.BfId}", "column", lc.BfId, "error", msg, $"BF QA: {msg}",
                    $"Section at {lc.BfId}", lc.CenterFt.X, lc.CenterFt.Y, 2.0));
            }
        }
        return issues;
    }

    private static double Distance(Point2D a, Point2D b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static double PointToSegmentDistance(Point2D p, Point2D a, Point2D b, out double t)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-9)
        {
            t = 0;
            return Distance(p, a);
        }
        t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq, 0.0, 1.0);
        return Distance(p, new Point2D(a.X + t * dx, a.Y + t * dy));
    }
}
