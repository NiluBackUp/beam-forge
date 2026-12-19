using System.Text.Json;
using System.Text.Json.Serialization;
using Beamforge.Core.Models;

namespace Beamforge.Core.AI;

public sealed record CachedPoint2D(double X, double Y);

public sealed record CachedWallContext(
    string BfId,
    string Kind,
    CachedPoint2D StartFt,
    CachedPoint2D EndFt,
    double ThicknessIn,
    string WallType);

public sealed record CachedColumnContext(
    string BfId,
    CachedPoint2D CenterFt,
    double WidthIn,
    double DepthIn,
    double HeightFt);

public sealed record CachedOpeningContext(
    string BfId,
    string BfCode,
    string Kind,
    string HostWallBfId,
    CachedPoint2D CenterFt,
    double WidthIn,
    double HeightIn,
    double SillIn,
    double LintelIn);

public sealed record CachedRoomContext(
    string BfId,
    string Name,
    string? RoomType,
    CachedPoint2D CenterFt,
    List<CachedPoint2D> PolygonFt);

public sealed record CachedScaleContext(
    string Text,
    double PixelsPerFoot,
    double? OverallWidthFt,
    double? OverallDepthFt,
    double Confidence);

public sealed class CachedPlanContext
{
    public string PlanSha256 { get; set; } = "";
    public string FloorName { get; set; } = "";
    public double FloorHeightFt { get; set; } = 10.0;
    public CachedScaleContext Scale { get; set; } = new("cached", 24.0, null, null, 0.95);
    public List<double> WallThicknessesIn { get; set; } = [];
    public List<CachedWallContext> Walls { get; set; } = [];
    public List<CachedColumnContext> Columns { get; set; } = [];
    public List<CachedOpeningContext> Openings { get; set; } = [];
    public List<CachedRoomContext> Rooms { get; set; } = [];
    public bool Approved { get; set; }
    public string UpdatedAt { get; set; } = "";
}

/// <summary>
/// Persists a compact JSON context cache per plan SHA-256 under {DataDir}/gemini-context/{sha256}.json
/// (never inside the git repository) so approved geometry, exact wall widths, columns, and openings
/// can be reused cleanly without repeating extraction errors or wasting Gemini calls.
/// </summary>
public sealed class PlanContextCache
{
    private static readonly JsonSerializerOptions CacheJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public string CacheDirectory { get; }

    public PlanContextCache(string dataDir)
    {
        CacheDirectory = Path.Combine(dataDir, "gemini-context");
    }

    public string? GetContextPath(string? planSha256)
    {
        var safeHash = NormalizeSha256(planSha256);
        if (safeHash is null) return null;
        return Path.Combine(CacheDirectory, $"{safeHash}.json");
    }

    public CachedPlanContext? TryLoad(string? planSha256)
    {
        var path = GetContextPath(planSha256);
        if (path is null || !File.Exists(path)) return null;
        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<CachedPlanContext>(json, CacheJsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public CachedPlanContext? TryLoadApproved(string? planSha256)
    {
        var ctx = TryLoad(planSha256);
        return ctx is { Approved: true } ? ctx : null;
    }

    public CachedPlanContext? SaveFromExtraction(
        string? planSha256,
        string floorName,
        double floorHeightFt,
        FloorExtraction extraction,
        bool approved)
    {
        var safeHash = NormalizeSha256(planSha256);
        if (safeHash is null) return null;

        var walls = extraction.Walls
            .Select(w =>
            {
                var thick = RoundQuarterInch(w.ThicknessIn > 0 ? w.ThicknessIn : 4.5);
                var wType = !string.IsNullOrWhiteSpace(w.WallType) ? w.WallType : $"BF-CAD-{thick:0.##}IN";
                return new CachedWallContext(
                    w.BfId,
                    w.Kind,
                    new CachedPoint2D(Math.Round(w.StartFt.X, 3), Math.Round(w.StartFt.Y, 3)),
                    new CachedPoint2D(Math.Round(w.EndFt.X, 3), Math.Round(w.EndFt.Y, 3)),
                    thick,
                    wType);
            })
            .ToList();

        var columns = extraction.Columns
            .Select(c => new CachedColumnContext(
                c.BfId,
                new CachedPoint2D(Math.Round(c.CenterFt.X, 3), Math.Round(c.CenterFt.Y, 3)),
                c.WidthIn,
                c.DepthIn,
                c.HeightFt > 0 ? c.HeightFt : floorHeightFt))
            .ToList();

        var openings = extraction.Openings
            .Select(o => new CachedOpeningContext(
                o.BfId,
                o.BfCode,
                o.Kind,
                o.HostWallBfId,
                new CachedPoint2D(Math.Round(o.CenterFt.X, 3), Math.Round(o.CenterFt.Y, 3)),
                o.WidthIn,
                o.HeightIn,
                o.SillIn,
                o.LintelIn))
            .ToList();

        var rooms = extraction.Rooms
            .Select(r => new CachedRoomContext(
                r.BfId,
                r.Name,
                r.RoomType,
                new CachedPoint2D(Math.Round(r.CenterFt.X, 3), Math.Round(r.CenterFt.Y, 3)),
                r.PolygonFt.Select(pt => new CachedPoint2D(Math.Round(pt.X, 3), Math.Round(pt.Y, 3))).ToList()))
            .ToList();

        var context = new CachedPlanContext
        {
            PlanSha256 = safeHash,
            FloorName = floorName,
            FloorHeightFt = floorHeightFt,
            Scale = new CachedScaleContext(
                extraction.Scale.Text,
                extraction.Scale.PixelsPerFoot,
                extraction.Scale.OverallWidthFt,
                extraction.Scale.OverallDepthFt,
                extraction.Scale.Confidence),
            WallThicknessesIn = walls.Select(w => w.ThicknessIn).Distinct().OrderBy(x => x).ToList(),
            Walls = walls,
            Columns = columns,
            Openings = openings,
            Rooms = rooms,
            Approved = approved,
            UpdatedAt = DateTimeOffset.UtcNow.ToString("O")
        };

        WriteContext(context);
        return context;
    }

    public CachedPlanContext? SaveFromElements(
        string? planSha256,
        string floorName,
        double floorHeightFt,
        IReadOnlyList<ElementRecord> elements,
        ScaleInfo? scale,
        bool approved)
    {
        var safeHash = NormalizeSha256(planSha256);
        if (safeHash is null) return null;

        var walls = new List<CachedWallContext>();
        var columns = new List<CachedColumnContext>();
        var openings = new List<CachedOpeningContext>();
        var rooms = new List<CachedRoomContext>();

        foreach (var el in elements)
        {
            using var geomDoc = ParseDoc(el.GeometryJson);
            using var parmDoc = ParseDoc(el.ParametersJson);
            var g = geomDoc.RootElement;
            var p = parmDoc.RootElement;

            var cat = el.Category?.ToLowerInvariant() ?? "";
            if (cat == "wall")
            {
                if (!TryReadPoint(g, "startFt", out var s) || !TryReadPoint(g, "endFt", out var e))
                    continue;
                var kind = ReadString(g, "kind") ?? "internal";
                var thick = RoundQuarterInch(ReadDouble(p, "thicknessIn", kind == "external" ? 9.0 : 4.5));
                var wallType = ReadString(p, "wallType") ?? (!string.IsNullOrWhiteSpace(el.TypeName) ? el.TypeName : $"BF-CAD-{thick:0.##}IN");
                walls.Add(new CachedWallContext(el.Id, kind, s, e, thick, wallType));
            }
            else if (cat == "column")
            {
                if (!TryReadPoint(g, "centerFt", out var c))
                    continue;
                columns.Add(new CachedColumnContext(
                    el.Id,
                    c,
                    ReadDouble(p, "widthIn", 9.0),
                    ReadDouble(p, "depthIn", 12.0),
                    ReadDouble(p, "heightFt", floorHeightFt)));
            }
            else if (cat is "door" or "window" or "opening")
            {
                if (!TryReadPoint(g, "centerFt", out var c))
                    continue;
                var hostId = ReadString(g, "hostWallBfId") ?? "";
                var widthIn = ReadDouble(p, "widthIn", 36.0);
                var heightIn = ReadDouble(p, "heightIn", cat == "window" ? 48.0 : 84.0);
                var sillIn = ReadDouble(p, "sillIn", cat == "window" ? 36.0 : 0.0);
                var lintelIn = ReadDouble(p, "lintelIn", sillIn + heightIn);
                openings.Add(new CachedOpeningContext(el.Id, el.BfCode, cat, hostId, c, widthIn, heightIn, sillIn, lintelIn));
            }
            else if (cat == "room")
            {
                if (!TryReadPoint(g, "centerFt", out var c))
                    continue;
                var poly = new List<CachedPoint2D>();
                if (g.TryGetProperty("polygonFt", out var polyArr) && polyArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in polyArr.EnumerateArray())
                    {
                        if (TryReadDouble(item, "x", out var px) && TryReadDouble(item, "y", out var py))
                            poly.Add(new CachedPoint2D(Math.Round(px, 3), Math.Round(py, 3)));
                    }
                }
                rooms.Add(new CachedRoomContext(el.Id, ReadString(p, "name") ?? el.TypeName ?? el.Id, ReadString(p, "roomType"), c, poly));
            }
        }

        double? spanW = null, spanH = null;
        if (walls.Count > 0)
        {
            var minX = walls.Min(w => Math.Min(w.StartFt.X, w.EndFt.X));
            var maxX = walls.Max(w => Math.Max(w.StartFt.X, w.EndFt.X));
            var minY = walls.Min(w => Math.Min(w.StartFt.Y, w.EndFt.Y));
            var maxY = walls.Max(w => Math.Max(w.StartFt.Y, w.EndFt.Y));
            spanW = Math.Round(Math.Max(1.0, maxX - minX), 2);
            spanH = Math.Round(Math.Max(1.0, maxY - minY), 2);
        }

        var existing = TryLoad(safeHash);
        var scaleCtx = scale is not null
            ? new CachedScaleContext(scale.Text, scale.PixelsPerFoot, scale.OverallWidthFt ?? spanW, scale.OverallDepthFt ?? spanH, scale.Confidence)
            : existing?.Scale ?? new CachedScaleContext("approved-cache", 24.0, spanW, spanH, 0.98);

        var context = new CachedPlanContext
        {
            PlanSha256 = safeHash,
            FloorName = floorName,
            FloorHeightFt = floorHeightFt,
            Scale = scaleCtx,
            WallThicknessesIn = walls.Select(w => w.ThicknessIn).Distinct().OrderBy(x => x).ToList(),
            Walls = walls,
            Columns = columns,
            Openings = openings,
            Rooms = rooms,
            Approved = approved,
            UpdatedAt = DateTimeOffset.UtcNow.ToString("O")
        };

        WriteContext(context);
        return context;
    }

    public static FloorExtraction ToFloorExtraction(CachedPlanContext ctx)
    {
        var ext = new FloorExtraction
        {
            SchemaVersion = "1.0",
            FloorName = ctx.FloorName,
            Scale = new ScaleInfo(
                ctx.Scale.Text,
                ctx.Scale.PixelsPerFoot > 0 ? ctx.Scale.PixelsPerFoot : 24.0,
                ctx.Scale.OverallWidthFt,
                ctx.Scale.OverallDepthFt,
                ctx.Scale.Confidence,
                "Loaded from approved Beamforge plan context cache"),
            ConstructionSystem = new ConstructionSystemInfo(
                "unknown",
                ctx.WallThicknessesIn.Select(t => $"Wall thickness {t:0.##}\"").ToList(),
                0.95,
                $"Cached approved plan context ({ctx.PlanSha256[..Math.Min(12, ctx.PlanSha256.Length)]})"),
            Units = "decimal-feet",
            ImageBoundsPx = ComputeTightImageBounds(ctx)
        };

        foreach (var w in ctx.Walls)
        {
            var isExt = string.Equals(w.Kind, "external", StringComparison.OrdinalIgnoreCase);
            var code = isExt ? "BF-EXT-9IN" : "BF-INT-4.5IN";
            ext.Walls.Add(new ExtractedWall(
                w.BfId, code, w.Kind,
                new Point2D(w.StartFt.X, w.StartFt.Y),
                new Point2D(w.EndFt.X, w.EndFt.Y),
                w.ThicknessIn,
                ctx.FloorHeightFt,
                isExt,
                w.WallType,
                0.98,
                $"Cached approved wall ({w.WallType})"));
        }

        foreach (var c in ctx.Columns)
        {
            ext.Columns.Add(new ExtractedColumn(
                c.BfId, "COL",
                new Point2D(c.CenterFt.X, c.CenterFt.Y),
                c.WidthIn, c.DepthIn,
                c.HeightFt > 0 ? c.HeightFt : ctx.FloorHeightFt,
                0.98,
                "Cached approved floor-to-floor column"));
        }

        foreach (var o in ctx.Openings)
        {
            ext.Openings.Add(new ExtractedOpening(
                o.BfId, o.BfCode, o.Kind, o.BfId, o.HostWallBfId,
                new Point2D(o.CenterFt.X, o.CenterFt.Y),
                o.WidthIn, o.HeightIn, o.SillIn, o.LintelIn,
                string.Equals(o.Kind, "door", StringComparison.OrdinalIgnoreCase) ? "inward" : null,
                0.98,
                "Cached approved opening"));
        }

        foreach (var r in ctx.Rooms ?? [])
        {
            ext.Rooms.Add(new ExtractedRoom(
                r.BfId, "ROOM", r.Name, r.RoomType ?? "room",
                r.PolygonFt.Select(pt => new Point2D(pt.X, pt.Y)).ToList(),
                new Point2D(r.CenterFt.X, r.CenterFt.Y),
                Math.Max(8.0, ctx.FloorHeightFt - 1.0),
                0.98,
                "Cached approved room"));
        }

        ext.Notes.Add($"Loaded from cached {(ctx.Approved ? "approved" : "extracted")} context ({ctx.Walls.Count} walls, {ctx.Columns.Count} columns, {ctx.Openings.Count} openings, {ext.Rooms.Count} rooms).");
        return ext;
    }

    public static string BuildPromptSummary(CachedPlanContext ctx)
    {
        var summary = new
        {
            planSha256 = ctx.PlanSha256[..Math.Min(12, ctx.PlanSha256.Length)],
            floorName = ctx.FloorName,
            floorHeightFt = ctx.FloorHeightFt,
            pixelsPerFoot = ctx.Scale.PixelsPerFoot,
            wallThicknessesIn = ctx.WallThicknessesIn,
            wallCount = ctx.Walls.Count,
            columnCount = ctx.Columns.Count,
            openingCount = ctx.Openings.Count,
            wallTypes = ctx.Walls.Select(w => w.WallType).Distinct().OrderBy(x => x).ToList(),
            sampleOpenings = ctx.Openings.Take(20).Select(o => new
            {
                o.BfId, o.BfCode, o.Kind, o.HostWallBfId, o.WidthIn, o.HeightIn, o.SillIn
            }).ToList()
        };
        return JsonSerializer.Serialize(summary, CompactJsonOptions);
    }

    private static ImageBoundsPx ComputeTightImageBounds(CachedPlanContext ctx)
    {
        var pxPerFt = ctx.Scale.PixelsPerFoot > 0 ? ctx.Scale.PixelsPerFoot : 24.0;
        double spanW = ctx.Scale.OverallWidthFt ?? 36.0;
        double spanH = ctx.Scale.OverallDepthFt ?? 28.0;
        if (ctx.Walls.Count > 0)
        {
            var minX = ctx.Walls.Min(w => Math.Min(w.StartFt.X, w.EndFt.X));
            var maxX = ctx.Walls.Max(w => Math.Max(w.StartFt.X, w.EndFt.X));
            var minY = ctx.Walls.Min(w => Math.Min(w.StartFt.Y, w.EndFt.Y));
            var maxY = ctx.Walls.Max(w => Math.Max(w.StartFt.Y, w.EndFt.Y));
            spanW = Math.Max(1.0, maxX - minX);
            spanH = Math.Max(1.0, maxY - minY);
        }
        return new ImageBoundsPx(
            (int)Math.Clamp(Math.Ceiling(spanW * pxPerFt) + 120, 640, 2000),
            (int)Math.Clamp(Math.Ceiling(spanH * pxPerFt) + 120, 480, 1600));
    }

    private void WriteContext(CachedPlanContext context)
    {
        Directory.CreateDirectory(CacheDirectory);
        var path = Path.Combine(CacheDirectory, $"{context.PlanSha256}.json");
        var json = JsonSerializer.Serialize(context, CacheJsonOptions);
        File.WriteAllText(path, json);
    }

    private static string? NormalizeSha256(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim().ToLowerInvariant();
        if (trimmed.Length < 8 || trimmed.Length > 128) return null;
        foreach (var ch in trimmed)
        {
            if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f')))
                return null;
        }
        return trimmed;
    }

    private static double RoundQuarterInch(double inches) =>
        Math.Round(Math.Round(inches * 4.0) / 4.0, 2);

    private static JsonDocument ParseDoc(string? json)
    {
        try
        {
            return JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        }
        catch
        {
            return JsonDocument.Parse("{}");
        }
    }

    private static bool TryReadPoint(JsonElement obj, string prop, out CachedPoint2D pt)
    {
        pt = new CachedPoint2D(0, 0);
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var node) || node.ValueKind != JsonValueKind.Object)
            return false;
        if (!TryReadDouble(node, "x", out var x) || !TryReadDouble(node, "y", out var y))
            return false;
        pt = new CachedPoint2D(Math.Round(x, 3), Math.Round(y, 3));
        return true;
    }

    private static string? ReadString(JsonElement obj, string prop)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var node) && node.ValueKind == JsonValueKind.String)
            return node.GetString();
        return null;
    }

    private static double ReadDouble(JsonElement obj, string prop, double fallback)
    {
        return TryReadDouble(obj, prop, out var v) ? v : fallback;
    }

    private static bool TryReadDouble(JsonElement obj, string prop, out double value)
    {
        value = 0;
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var node))
            return false;
        if (node.ValueKind == JsonValueKind.Number && node.TryGetDouble(out value))
            return true;
        if (node.ValueKind == JsonValueKind.String && double.TryParse(node.GetString(), out value))
            return true;
        return false;
    }
}
