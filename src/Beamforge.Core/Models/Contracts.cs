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

public sealed record CalibrationPoint(Point2D ImagePx, Point2D WorldFt, string? Label = null);

public sealed record ScaleInfo(
    string Text,
    double PixelsPerFoot,
    double? OverallWidthFt,
    double? OverallDepthFt,
    double Confidence,
    string? Evidence,
    Point2D? OriginPx = null,
    ImageBoundsPx? ImageSizePx = null,
    double RotationDeg = 0.0,
    List<CalibrationPoint>? CalibrationPoints = null)
{
    [JsonIgnore]
    public bool IsCalibrated =>
        PixelsPerFoot > 0 &&
        OriginPx is not null &&
        ImageSizePx is { Width: > 0, Height: > 0 };
}

public static class BeamforgeTypeCodes
{
    // Locked Phase 1 Structure decisions (2026-12-20)
    public const string ExteriorWall = "W1";
    public const string InteriorWall = "W2";
    public const string Column = "C1";
    public const string Beam = "B1";
    public const string Slab = "S1";
    public const string Footing = "F1";
    public const string DoorMain = "D1";
    public const string DoorInterior = "D2";
    public const string DoorBath = "D3";
    public const string WindowLarge = "WIN1";
    public const string WindowStandard = "WIN2";
    public const string WindowVent = "WIN3";

    public static string NormalizeWindowCode(string? legacyOrNew)
    {
        var up = (legacyOrNew ?? "").Trim().ToUpperInvariant();
        return up switch
        {
            "W1" or "WIN1" => WindowLarge,
            "W2" or "WIN2" => WindowStandard,
            "W3" or "WIN3" => WindowVent,
            _ => string.IsNullOrWhiteSpace(up) ? WindowStandard : up
        };
    }

    public static string? GetLegacyDisplayCode(string category, string bfCode)
    {
        if (string.Equals(category, "window", StringComparison.OrdinalIgnoreCase))
        {
            return bfCode.ToUpperInvariant() switch
            {
                "WIN1" => "W1 (legacy)",
                "WIN2" => "W2 (legacy)",
                "WIN3" => "W3 (legacy)",
                _ => null
            };
        }
        return null;
    }

    /// <summary>
    /// Allocates one distinct short wall type code per thickness per project (e.g. W1, W1B, W1C).
    /// Never maps two different thicknesses to the same code and never renames existing codes.
    /// </summary>
    public static string AllocateWallTypeCode(string baseCode, double thicknessIn, IDictionary<string, double> existingCodeThicknesses)
    {
        var normBase = baseCode.Trim().ToUpperInvariant();
        // Reuse existing code if same thickness within 0.05"
        foreach (var kv in existingCodeThicknesses)
        {
            if (kv.Key.StartsWith(normBase, StringComparison.OrdinalIgnoreCase) &&
                Math.Abs(kv.Value - thicknessIn) <= 0.05)
            {
                return kv.Key;
            }
        }
        if (!existingCodeThicknesses.ContainsKey(normBase))
        {
            existingCodeThicknesses[normBase] = thicknessIn;
            return normBase;
        }
        for (char suffix = 'B'; suffix <= 'Z'; suffix++)
        {
            var candidate = $"{normBase}{suffix}";
            if (!existingCodeThicknesses.ContainsKey(candidate))
            {
                existingCodeThicknesses[candidate] = thicknessIn;
                return candidate;
            }
        }
        var fallback = $"{normBase}-{Math.Round(thicknessIn * 10):0}";
        existingCodeThicknesses[fallback] = thicknessIn;
        return fallback;
    }

    public static string ComputePassCacheInputHash(string imageSha256, string model, string promptVersion, string parametersJson)
    {
        var raw = $"{imageSha256}|{model.Trim()}|{promptVersion.Trim()}|{parametersJson.Trim()}";
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static string NormalizeStructuralCode(string category, string? existingCode)
    {
        var cat = category.ToLowerInvariant();
        return cat switch
        {
            "column" => Column,
            "beam" => Beam,
            "slab" => Slab,
            "footing" => Footing,
            "window" => NormalizeWindowCode(existingCode),
            _ => string.IsNullOrWhiteSpace(existingCode) ? cat.ToUpperInvariant() : existingCode!
        };
    }
}

public sealed class FloorCalibrationRecord
{
    public string FloorId { get; set; } = "";
    public double PixelsPerFoot { get; set; }
    public double OriginXPx { get; set; }
    public double OriginYPx { get; set; }
    public int ImageWPx { get; set; }
    public int ImageHPx { get; set; }
    public double RotationDeg { get; set; }
    public string CalibrationPointsJson { get; set; } = "[]";
    public string Source { get; set; } = "user";
    public bool Confirmed { get; set; }
    public string UpdatedAt { get; set; } = "";
}

public sealed class ExtractionRunRecord
{
    public string Id { get; set; } = "";
    public string PlanFileId { get; set; } = "";
    public string? FloorId { get; set; }
    public string Status { get; set; } = "running"; // running | succeeded | failed | cancelled
    public string Phase { get; set; } = "Starting";
    public int CurrentPass { get; set; }
    public string StartedAt { get; set; } = "";
    public string HeartbeatAt { get; set; } = "";
    public string? FinishedAt { get; set; }
    public string? DeadlineAt { get; set; }
    public string? ErrorMessage { get; set; }
    public bool CancelRequested { get; set; }
}

public sealed class FamilyTypeMappingRecord
{
    public string UnitStandard { get; set; } = "imperial";
    public string BfCode { get; set; } = "";
    public string RevitCategory { get; set; } = "";
    public string FamilyName { get; set; } = "";
    public string TypeName { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
}

public sealed class LessonLearnedRecord
{
    public string Id { get; set; } = "";
    public string FloorPlanRef { get; set; } = "";
    public string Mistake { get; set; } = "";
    public string RootCause { get; set; } = "";
    public string RuleAdded { get; set; } = "";
    public string? VerifiedAt { get; set; }
    public string CreatedAt { get; set; } = "";
}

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
    public double FootingTopOffsetFt { get; set; } = -4.0;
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
    public double FootingTopOffsetFt { get; set; } = -4.0;
    public string? TemplatePath { get; set; }
    public string? DynPath { get; set; }
    public CadUnderlayInfo? CadUnderlay { get; set; }
    public bool CreateAnnotations { get; set; } = false;
    public bool AddRoofSlab { get; set; } = false;
    public string Units { get; set; } = "feet-inches";
    public List<string> TransactionOrder { get; set; } =
    [
        "foundation", "columns", "beams", "walls", "slabs", "openings", "stairs", "ceilings", "rooms", "furniture"
    ];
    public List<BridgeJobElement> Elements { get; set; } = [];
    public List<BridgeJobElement> LowerFloorColumns { get; set; } = [];
    public List<BridgeJobElement> LowerFloorExteriorWalls { get; set; } = [];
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
