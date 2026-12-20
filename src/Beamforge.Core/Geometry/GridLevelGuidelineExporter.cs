using System.Globalization;
using System.Text;
using Beamforge.Core.Models;

namespace Beamforge.Core.Geometry;

public sealed record GridLevelExportRow(
    string Axis,
    string Label,
    double PositionFt,
    double PositionMm,
    double? BayFromPrevFt,
    double? BayFromPrevMm,
    string HostRule,
    string SourceNote);

public sealed record LevelGuidelineRow(
    string LevelName,
    string Role,
    double ElevationFt,
    double ElevationIn,
    double ElevationMm,
    double FloorToFloorFt,
    double SlabThicknessIn,
    double BeamDepthIn,
    double BeamTopOffsetFt,
    double WallTopOffsetFt,
    bool FootingsAllowed,
    string RuleApplied);

public sealed record GridLevelExportBundle(
    string ProjectName,
    string GridsCsv,
    string LevelsCsv,
    string GuidelinesMarkdown,
    List<GridLevelExportRow> Grids,
    List<LevelGuidelineRow> Levels,
    string? GridsCsvPath = null,
    string? LevelsCsvPath = null,
    string? GuidelinesPath = null);

/// <summary>
/// Exports Excel-ready CSV spreadsheets of a project's grids &amp; level elevations PLUS
/// a project-agnostic guidelines markdown rulebook so future projects reuse ONLY the
/// modelling rules (never another project's coordinates, rooms, or walls).
/// </summary>
public static class GridLevelGuidelineExporter
{
    public const double MmPerFoot = 304.8;

    public static GridLevelExportBundle BuildProjectExport(
        string projectName,
        IReadOnlyList<GridLine> grids,
        IReadOnlyList<FloorRecord> floors,
        double defaultSlabThicknessIn = 5.0,
        double defaultBeamDepthIn = 12.0,
        double footingOffsetBelowGroundFt = -4.0)
    {
        var inv = CultureInfo.InvariantCulture;
        var gridRows = new List<GridLevelExportRow>();
        var orderedGrids = (grids ?? [])
            .OrderBy(g => (g.Axis ?? "").ToUpperInvariant())
            .ThenBy(g => g.PositionFt)
            .ToList();

        string? lastAxis = null;
        double? lastPos = null;
        foreach (var g in orderedGrids)
        {
            var axis = (g.Axis ?? "X").ToUpperInvariant();
            double? bayFt = (lastAxis == axis && lastPos.HasValue) ? Math.Round(g.PositionFt - lastPos.Value, 4) : null;
            double? bayMm = bayFt.HasValue ? Math.Round(bayFt.Value * MmPerFoot, 1) : null;
            gridRows.Add(new GridLevelExportRow(
                Axis: axis,
                Label: g.Label ?? g.Id,
                PositionFt: Math.Round(g.PositionFt, 4),
                PositionMm: Math.Round(g.PositionFt * MmPerFoot, 1),
                BayFromPrevFt: bayFt,
                BayFromPrevMm: bayMm,
                HostRule: "Column-hosting structural axis only (no orphan grids)",
                SourceNote: g.Evidence ?? "Calibrated plan centerline"));
            lastAxis = axis;
            lastPos = g.PositionFt;
        }

        var gCsv = new StringBuilder();
        gCsv.AppendLine("Axis,Label,PositionFt,PositionMm,BayFromPrevFt,BayFromPrevMm,HostRule,SourceNote");
        foreach (var r in gridRows)
        {
            gCsv.AppendLine(string.Join(",",
                Csv(r.Axis),
                Csv(r.Label),
                r.PositionFt.ToString("0.####", inv),
                r.PositionMm.ToString("0.#", inv),
                r.BayFromPrevFt?.ToString("0.####", inv) ?? "",
                r.BayFromPrevMm?.ToString("0.#", inv) ?? "",
                Csv(r.HostRule),
                Csv(r.SourceNote)));
        }

        var levelRows = new List<LevelGuidelineRow>();
        var orderedFloors = (floors ?? [])
            .OrderBy(f => f.LevelElevationFt)
            .ThenBy(f => f.SortOrder)
            .ToList();

        var slabIn = Math.Max(0.5, defaultSlabThicknessIn);
        var beamIn = Math.Max(1.0, defaultBeamDepthIn);
        var beamOffFt = -Math.Round(slabIn / 12.0, 4);
        var wallOffFt = -Math.Round((slabIn + beamIn) / 12.0, 4);

        var groundFloor = orderedFloors.FirstOrDefault();
        if (groundFloor is not null && groundFloor.LevelElevationFt <= 0.1)
        {
            var tofElev = Math.Round(groundFloor.LevelElevationFt + footingOffsetBelowGroundFt, 4);
            levelRows.Add(new LevelGuidelineRow(
                LevelName: "Top of Footing",
                Role: "foundation",
                ElevationFt: tofElev,
                ElevationIn: Math.Round(tofElev * 12.0, 2),
                ElevationMm: Math.Round(tofElev * MmPerFoot, 1),
                FloorToFloorFt: Math.Round(Math.Abs(footingOffsetBelowGroundFt), 4),
                SlabThicknessIn: 0.0,
                BeamDepthIn: 0.0,
                BeamTopOffsetFt: 0.0,
                WallTopOffsetFt: 0.0,
                FootingsAllowed: true,
                RuleApplied: "Ground-floor footing datum only; F1 top flush (offset = 0)"));
        }

        foreach (var f in orderedFloors)
        {
            bool isUpper = f.LevelElevationFt > 0.1;
            var elev = Math.Round(f.LevelElevationFt, 4);
            levelRows.Add(new LevelGuidelineRow(
                LevelName: f.Name,
                Role: isUpper ? "upper" : "ground",
                ElevationFt: elev,
                ElevationIn: Math.Round(elev * 12.0, 2),
                ElevationMm: Math.Round(elev * MmPerFoot, 1),
                FloorToFloorFt: Math.Round(f.FloorHeightFt, 4),
                SlabThicknessIn: slabIn,
                BeamDepthIn: beamIn,
                BeamTopOffsetFt: beamOffFt,
                WallTopOffsetFt: wallOffFt,
                FootingsAllowed: !isUpper,
                RuleApplied: isUpper
                    ? "Upper floor: zero footings, column base on this level, walls stop at beam soffit"
                    : "Ground floor: primary calibration origin; footings snapped to Top of Footing"));
        }

        if (orderedFloors.Count > 0)
        {
            var topFloor = orderedFloors[^1];
            var roofElev = Math.Round(topFloor.LevelElevationFt + Math.Max(1.0, topFloor.FloorHeightFt), 4);
            levelRows.Add(new LevelGuidelineRow(
                LevelName: $"Level {orderedFloors.Count + 1}",
                Role: "roof",
                ElevationFt: roofElev,
                ElevationIn: Math.Round(roofElev * 12.0, 2),
                ElevationMm: Math.Round(roofElev * MmPerFoot, 1),
                FloorToFloorFt: 0.0,
                SlabThicknessIn: slabIn,
                BeamDepthIn: beamIn,
                BeamTopOffsetFt: beamOffFt,
                WallTopOffsetFt: wallOffFt,
                FootingsAllowed: false,
                RuleApplied: "Top datum terminating upper-floor columns/beams/slab (zero footings)"));
        }

        var lCsv = new StringBuilder();
        lCsv.AppendLine("LevelName,Role,ElevationFt,ElevationIn,ElevationMm,FloorToFloorFt,SlabThicknessIn,BeamDepthIn,BeamTopOffsetFt,WallTopOffsetFt,FootingsAllowed,RuleApplied");
        foreach (var r in levelRows)
        {
            lCsv.AppendLine(string.Join(",",
                Csv(r.LevelName),
                Csv(r.Role),
                r.ElevationFt.ToString("0.####", inv),
                r.ElevationIn.ToString("0.##", inv),
                r.ElevationMm.ToString("0.#", inv),
                r.FloorToFloorFt.ToString("0.####", inv),
                r.SlabThicknessIn.ToString("0.##", inv),
                r.BeamDepthIn.ToString("0.##", inv),
                r.BeamTopOffsetFt.ToString("0.####", inv),
                r.WallTopOffsetFt.ToString("0.####", inv),
                r.FootingsAllowed ? "true" : "false",
                Csv(r.RuleApplied)));
        }

        // Project-agnostic rules summary (intentionally omits raw coordinates so future projects stay unique!)
        var md = new StringBuilder();
        md.AppendLine("# Grid & Level Guidelines (Rules Only — No Copied Coordinates)");
        md.AppendLine();
        md.AppendLine($"- Derived from workflow run of `{projectName}` ({gridRows.Count} gridlines, {orderedFloors.Count} storey(s)).");
        md.AppendLine("- **Rule 1 (Grids):** Generate `A..Z` / `1..N` strictly on column-hosting structural axes. Zero orphan grids, zero extra columns at empty intersections.");
        md.AppendLine("- **Rule 2 (Units):** Verify bay spacing across both Plans and Sections; always convert metric (`mm`) to US Imperial (`ft = mm / 304.8`) explicitly.");
        md.AppendLine("- **Rule 3 (Multi-Floor Origin):** Align every upper floor `(originPx, pixelsPerFoot)` to Ground Floor exterior walls before approving overlay.");
        md.AppendLine($"- **Rule 4 (Vertical Stack):** Exact `FloorType` thickness (`slabIn = {slabIn:0.##}\"`), beam drop = `-{slabIn:0.##}/12 = {beamOffFt:0.####} ft`, wall top offset = `-({slabIn:0.##}+{beamIn:0.##})/12 = {wallOffFt:0.####} ft` (zero beam/slab overlap).");
        md.AppendLine("- **Rule 5 (Upper Floors):** Levels with `elevationFt > 0.1` ALWAYS set `FootingsAllowed = false` and seat columns on the upper level.");
        md.AppendLine("- **Rule 6 (Split-Level Slabs):** Record sunken/stepped slabs as distinct slab entries with explicit `elevationOffsetFt`.");
        md.AppendLine("- **Rule 7 (Uniqueness):** Never import another project's `*-grids.csv` / `*-levels.csv` coordinates directly — reuse ONLY the template rules in `docs/guidelines/`.");

        return new GridLevelExportBundle(
            projectName,
            gCsv.ToString(),
            lCsv.ToString(),
            md.ToString(),
            gridRows,
            levelRows);
    }

    public static GridLevelExportBundle WriteExportFiles(GridLevelExportBundle bundle, string dataDir)
    {
        var dir = Path.Combine(dataDir, "guidelines");
        Directory.CreateDirectory(dir);
        var slug = SanitizeSlug(bundle.ProjectName);
        var gPath = Path.Combine(dir, $"{slug}-grids.csv");
        var lPath = Path.Combine(dir, $"{slug}-levels.csv");
        var mPath = Path.Combine(dir, $"{slug}-guidelines.md");
        File.WriteAllText(gPath, bundle.GridsCsv, Encoding.UTF8);
        File.WriteAllText(lPath, bundle.LevelsCsv, Encoding.UTF8);
        File.WriteAllText(mPath, bundle.GuidelinesMarkdown, Encoding.UTF8);
        return bundle with { GridsCsvPath = gPath, LevelsCsvPath = lPath, GuidelinesPath = mPath };
    }

    private static string SanitizeSlug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in (name ?? "project").ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(ch) ? ch : '-');
        var s = sb.ToString().Trim('-');
        while (s.Contains("--")) s = s.Replace("--", "-");
        return string.IsNullOrEmpty(s) ? "project" : s;
    }

    private static string Csv(string? value)
    {
        var v = value ?? "";
        if (v.Contains(',') || v.Contains('"') || v.Contains('\n') || v.Contains('\r'))
            return $"\"{v.Replace("\"", "\"\"")}\"";
        return v;
    }
}
