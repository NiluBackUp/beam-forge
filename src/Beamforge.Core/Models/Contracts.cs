using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Beamforge.Core.Models;

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

public static partial class UnitsHelper
{
    [GeneratedRegex(@"^\s*(-?\d+(?:\.\d+)?)\s*(?:ft|')\s*(?:-?\s*(\d+(?:\.\d+)?)\s*(?:in|"")?)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex FeetInchesRegex();

    [GeneratedRegex(@"^\s*(-?\d+(?:\.\d+)?)\s*(?:in|"")\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex InchesOnlyRegex();

    public static double ParseFeet(string input)
    {
        if (double.TryParse(input, NumberStyles.Float, CultureInfo.InvariantCulture, out var plain))
            return plain;

        var fi = FeetInchesRegex().Match(input);
        if (fi.Success)
        {
            var feet = double.Parse(fi.Groups[1].Value, CultureInfo.InvariantCulture);
            var inches = fi.Groups[2].Success
                ? double.Parse(fi.Groups[2].Value, CultureInfo.InvariantCulture)
                : 0.0;
            return feet + (feet < 0 ? -inches / 12.0 : inches / 12.0);
        }

        var inch = InchesOnlyRegex().Match(input);
        if (inch.Success)
            return double.Parse(inch.Groups[1].Value, CultureInfo.InvariantCulture) / 12.0;

        throw new FormatException($"Invalid feet-inches value: '{input}'");
    }

    public static string FormatFeetInches(double decimalFeet)
    {
        var sign = decimalFeet < 0 ? "-" : "";
        var abs = Math.Abs(decimalFeet);
        var totalInches = Math.Round(abs * 12.0, 2);
        var feet = (int)Math.Floor(totalInches / 12.0);
        var inches = Math.Round(totalInches - feet * 12.0, 2);
        if (inches >= 12.0)
        {
            feet += 1;
            inches -= 12.0;
        }
        return inches == Math.Floor(inches)
            ? $"{sign}{feet}'-{(int)inches}\""
            : $"{sign}{feet}'-{inches:0.##}\"";
    }

    public static string FormatInches(double inches)
    {
        return Math.Abs(inches - Math.Round(inches)) < 1e-6
            ? $"{(int)Math.Round(inches)}\""
            : $"{inches:0.##}\"";
    }
}

public sealed record Point2D(double X, double Y);

public sealed record ImageBoundsPx(int Width, int Height);

public sealed record ScaleInfo(
    string Text,
    double PixelsPerFoot,
    double? OverallWidthFt,
    double? OverallDepthFt,
    double Confidence,
    string? Evidence);

public sealed record ConstructionSystemInfo(
    string System,
    List<string> WallNotes,
    double Confidence,
    string Evidence);

public sealed record GridLine(
    string Id,
    string Label,
    string Axis,
    double PositionFt,
    double Confidence,
    string? Evidence);

public sealed record ExtractedWall(
    string BfId,
    string BfCode,
    string Kind,
    Point2D StartFt,
    Point2D EndFt,
    double ThicknessIn,
    double HeightFt,
    bool IsStructural,
    string? WallType,
    double Confidence,
    string Evidence);

public sealed record ExtractedOpening(
    string BfId,
    string BfCode,
    string Kind,
    string? Tag,
    string HostWallBfId,
    Point2D CenterFt,
    double WidthIn,
    double HeightIn,
    double SillIn,
    double LintelIn,
    string? SwingDirection,
    double Confidence,
    string Evidence);

public sealed record ExtractedRoom(
    string BfId,
    string BfCode,
    string Name,
    string? RoomType,
    List<Point2D> PolygonFt,
    Point2D CenterFt,
    double? CeilingHeightFt,
    double Confidence,
    string Evidence);

public sealed record ExtractedColumn(
    string BfId,
    string BfCode,
    Point2D CenterFt,
    double WidthIn,
    double DepthIn,
    double HeightFt,
    double Confidence,
    string Evidence);

public sealed record ExtractedBeam(
    string BfId,
    string BfCode,
    Point2D StartFt,
    Point2D EndFt,
    double WidthIn,
    double DepthIn,
    string? StartColumnBfId,
    string? EndColumnBfId,
    double Confidence,
    string Evidence);

public sealed record ExtractedFooting(
    string BfId,
    string BfCode,
    Point2D CenterFt,
    double LengthIn,
    double WidthIn,
    double DepthIn,
    string? ColumnBfId,
    double Confidence,
    string Evidence);

public sealed record ExtractedSlab(
    string BfId,
    string BfCode,
    string Kind,
    List<Point2D> PolygonFt,
    double ThicknessIn,
    double? ElevationOffsetFt,
    double Confidence,
    string Evidence);

public sealed record ExtractedStair(
    string BfId,
    string BfCode,
    Point2D StartFt,
    Point2D EndFt,
    double WidthIn,
    double RiserIn,
    double TreadIn,
    int RiserCount,
    string Direction,
    string? TargetFloor,
    double Confidence,
    string Evidence);

public sealed record ExtractedCeiling(
    string BfId,
    string BfCode,
    List<Point2D> PolygonFt,
    double HeightFt,
    double Confidence,
    string Evidence);

public sealed record ExtractedPlacedItem(
    string BfId,
    string BfCode,
    string ItemType,
    string RoomBfId,
    Point2D CenterFt,
    double RotationDeg,
    double Confidence,
    string Evidence);

public sealed class FloorExtraction
{
    public string SchemaVersion { get; set; } = "1.0";
    public string FloorName { get; set; } = "First Floor";
    public ScaleInfo Scale { get; set; } = new("1/4\" = 1'-0\"", 24.0, null, null, 0.9, null);
    public ConstructionSystemInfo ConstructionSystem { get; set; } = new("unknown", [], 0.5, "");
    public string Units { get; set; } = "decimal-feet";
    public ImageBoundsPx ImageBoundsPx { get; set; } = new(1600, 1200);
    public List<GridLine> Grids { get; set; } = [];
    public List<ExtractedWall> Walls { get; set; } = [];
    public List<ExtractedOpening> Openings { get; set; } = [];
    public List<ExtractedRoom> Rooms { get; set; } = [];
    public List<ExtractedColumn> Columns { get; set; } = [];
    public List<ExtractedBeam> Beams { get; set; } = [];
    public List<ExtractedFooting> Footings { get; set; } = [];
    public List<ExtractedSlab> Slabs { get; set; } = [];
    public List<ExtractedStair> Stairs { get; set; } = [];
    public List<ExtractedCeiling> Ceilings { get; set; } = [];
    public List<ExtractedPlacedItem> Furniture { get; set; } = [];
    public List<ExtractedPlacedItem> Fixtures { get; set; } = [];
    public List<string> Notes { get; set; } = [];
}

public sealed record DisagreementItem(
    string BfId,
    string Category,
    string Field,
    string Pass1Value,
    string Pass2Value,
    string Severity,
    string Message);

public sealed record ValidationIssue(
    string Code,
    string Severity,
    string Category,
    string? ElementBfId,
    string Message);

public sealed record VerificationBundle(
    FloorExtraction Extraction,
    FloorExtraction Pass2Extraction,
    List<DisagreementItem> Disagreements,
    List<ValidationIssue> ValidationIssues,
    double OverallConfidence,
    bool HasBlockingErrors);

public sealed class ProjectRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int RevitVersion { get; set; } = 2024;
    public string? TemplateName { get; set; }
    public string Units { get; set; } = "feet-inches";
    public string ParametersJson { get; set; } = "{}";
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
}

public sealed class FloorRecord
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string Name { get; set; } = "";
    public double LevelElevationFt { get; set; }
    public double FloorHeightFt { get; set; } = 10.0;
    public double? CeilingHeightFt { get; set; } = 9.0;
    public int SortOrder { get; set; }
}

public sealed class PlanFileRecord
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string? FloorId { get; set; }
    public string OriginalName { get; set; } = "";
    public string BlobSha256 { get; set; } = "";
    public string BlobPath { get; set; } = "";
    public string MimeType { get; set; } = "";
    public long SizeBytes { get; set; }
    public int PageCount { get; set; } = 1;
    public string CreatedAt { get; set; } = "";
}

public sealed class ExtractionRecord
{
    public string Id { get; set; } = "";
    public string PlanFileId { get; set; } = "";
    public int PassNumber { get; set; }
    public string? Model { get; set; }
    public string ResultJson { get; set; } = "{}";
    public double? Confidence { get; set; }
    public string Status { get; set; } = "draft";
    public string CreatedAt { get; set; } = "";
}

public sealed class ElementRecord
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string? FloorId { get; set; }
    public string BfCode { get; set; } = "";
    public string Category { get; set; } = "";
    public string? FamilyName { get; set; }
    public string? TypeName { get; set; }
    public string GeometryJson { get; set; } = "{}";
    public string ParametersJson { get; set; } = "{}";
    public string? RevitUniqueId { get; set; }
    public long? RevitElementId { get; set; }
    public string Status { get; set; } = "planned";
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
}

public sealed class BuildRunRecord
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string? FloorId { get; set; }
    public string? DynBlobPath { get; set; }
    public string Status { get; set; } = "queued";
    public string? StartedAt { get; set; }
    public string? FinishedAt { get; set; }
    public string SummaryJson { get; set; } = "{}";
}

public sealed class BuildErrorRecord
{
    public string Id { get; set; } = "";
    public string BuildRunId { get; set; } = "";
    public string? ElementId { get; set; }
    public string Severity { get; set; } = "error";
    public string Message { get; set; } = "";
    public string DetailJson { get; set; } = "{}";
    public string CreatedAt { get; set; } = "";
}

public sealed class CadUnderlayInfo
{
    public string FilePath { get; set; } = "";
    public double OffsetXFt { get; set; }
    public double OffsetYFt { get; set; }
}

public sealed class BridgeJob
{
    public string JobId { get; set; } = Guid.NewGuid().ToString("N");
    public string Action { get; set; } = "build_floor";
    public string ProjectId { get; set; } = "";
    public string FloorId { get; set; } = "";
    public string FloorName { get; set; } = "";
    public double LevelElevationFt { get; set; }
    public double FloorHeightFt { get; set; } = 10.0;
    public double? CeilingHeightFt { get; set; } = 9.0;
    public string? TemplatePath { get; set; }
    public string? DynPath { get; set; }
    public CadUnderlayInfo? CadUnderlay { get; set; }
    public string Units { get; set; } = "feet-inches";
    public List<string> TransactionOrder { get; set; } =
    [
        "foundation", "columns", "beams", "walls", "slabs", "openings", "stairs", "ceilings", "rooms", "furniture"
    ];
    public List<BridgeJobElement> Elements { get; set; } = [];
}

public sealed class BridgeJobElement
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string? FloorId { get; set; }
    public string BfCode { get; set; } = "";
    public string Category { get; set; } = "";
    public string? FamilyName { get; set; }
    public string? TypeName { get; set; }
    public JsonElement Geometry { get; set; }
    public JsonElement Parameters { get; set; }
    public string? RevitUniqueId { get; set; }
    public long? RevitElementId { get; set; }
    public string Status { get; set; } = "approved";
}
