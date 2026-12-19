using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beamforge.Core.AI;
using Beamforge.Core.Models;

namespace Beamforge.Core.Cad;

public sealed record CadLineEntity(string Layer, Point2D StartFt, Point2D EndFt);
public sealed record CadArcEntity(string Layer, Point2D CenterFt, double RadiusFt, double StartAngleDeg, double EndAngleDeg);
public sealed record CadInsertEntity(string Layer, string BlockName, Point2D PositionFt, double RotationDeg, double ScaleX, double ScaleY);
public sealed record CadTextEntity(string Layer, string Text, Point2D PositionFt);

public sealed class ParsedCadDrawing
{
    public string SourceFormat { get; set; } = "dxf";
    public List<CadLineEntity> Lines { get; set; } = [];
    public List<CadArcEntity> Arcs { get; set; } = [];
    public List<CadInsertEntity> Inserts { get; set; } = [];
    public List<CadTextEntity> Texts { get; set; } = [];
    public List<string> Notes { get; set; } = [];
}

/// <summary>
/// Parses AutoCAD DXF/DWG/DMG CAD drawings (ASCII DXF natively in pure C#, or binary DWG
/// via Revit 2024 ACADInterop/RealDWG bridge), detects walls, openings (doors, windows,
/// wall openings), rooms, and 2-3 wall intersection columns, and renders a local PNG preview.
/// </summary>
public static class AutoCadPlanParser
{
    public static bool IsAutoCadExtension(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext is ".dwg" or ".dxf" or ".dmg";
    }

    public static bool IsBinaryDwgHeader(byte[] bytes)
    {
        if (bytes.Length < 6) return false;
        var sig = Encoding.ASCII.GetString(bytes, 0, 6);
        return sig.StartsWith("AC10", StringComparison.Ordinal);
    }

    public static bool IsAsciiDxf(byte[] bytes)
    {
        var sample = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 4096));
        return sample.Contains("SECTION", StringComparison.Ordinal) &&
               (sample.Contains("ENTITIES", StringComparison.Ordinal) ||
                sample.Contains("HEADER", StringComparison.Ordinal));
    }

    public static bool IsAppleDiskImage(byte[] bytes)
    {
        if (bytes.Length >= 512)
        {
            var tail = Encoding.ASCII.GetString(bytes, bytes.Length - 512, 4);
            if (tail == "koly") return true;
        }
        return false;
    }

    public static ParsedCadDrawing ParseAsciiDxf(byte[] bytes, string sourceFormat = "dxf")
    {
        var text = Encoding.UTF8.GetString(bytes);
        var rawLines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var pairs = new List<(int Code, string Value)>(rawLines.Length / 2);
        for (int i = 0; i + 1 < rawLines.Length; i += 2)
        {
            if (int.TryParse(rawLines[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var code))
            {
                pairs.Add((code, rawLines[i + 1].Trim()));
            }
        }

        // Determine unit scale from $INSUNITS (default: feet = 2, inches = 1, mm = 4, cm = 5, m = 6)
        double unitToFt = 1.0;
        for (int i = 0; i + 1 < pairs.Count; i++)
        {
            if (pairs[i].Code == 9 && pairs[i].Value == "$INSUNITS" && i + 1 < pairs.Count && pairs[i + 1].Code == 70)
            {
                if (int.TryParse(pairs[i + 1].Value, out var u))
                {
                    unitToFt = u switch
                    {
                        1 => 1.0 / 12.0,       // inches
                        2 => 1.0,              // feet
                        4 => 1.0 / 304.8,      // mm
                        5 => 1.0 / 30.48,      // cm
                        6 => 1.0 / 0.3048,     // meters
                        _ => 1.0
                    };
                }
                break;
            }
        }

        var drawing = new ParsedCadDrawing { SourceFormat = sourceFormat };
        bool inEntities = false;
        int idx = 0;
        while (idx < pairs.Count)
        {
            var (code, val) = pairs[idx];
            if (code == 2 && val == "ENTITIES")
            {
                inEntities = true;
                idx++;
                continue;
            }
            if (inEntities && code == 0 && val == "ENDSEC")
            {
                break;
            }
            if (!inEntities || code != 0)
            {
                idx++;
                continue;
            }

            var entityType = val.ToUpperInvariant();
            idx++;
            var props = new List<(int C, string V)>();
            while (idx < pairs.Count && pairs[idx].Code != 0)
            {
                props.Add(pairs[idx]);
                idx++;
            }

            string layer = GetProp(props, 8, "0");
            switch (entityType)
            {
                case "LINE":
                {
                    var x1 = GetDouble(props, 10) * unitToFt;
                    var y1 = GetDouble(props, 20) * unitToFt;
                    var x2 = GetDouble(props, 11) * unitToFt;
                    var y2 = GetDouble(props, 21) * unitToFt;
                    drawing.Lines.Add(new CadLineEntity(layer, new Point2D(x1, y1), new Point2D(x2, y2)));
                    break;
                }
                case "LWPOLYLINE":
                {
                    var pts = new List<Point2D>();
                    double? pendingX = null;
                    bool closed = (GetInt(props, 70) & 1) == 1;
                    foreach (var (c, v) in props)
                    {
                        if (c == 10 && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var px))
                            pendingX = px * unitToFt;
                        else if (c == 20 && pendingX.HasValue && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var py))
                        {
                            pts.Add(new Point2D(pendingX.Value, py * unitToFt));
                            pendingX = null;
                        }
                    }
                    for (int p = 0; p + 1 < pts.Count; p++)
                        drawing.Lines.Add(new CadLineEntity(layer, pts[p], pts[p + 1]));
                    if (closed && pts.Count >= 3)
                        drawing.Lines.Add(new CadLineEntity(layer, pts[^1], pts[0]));
                    break;
                }
                case "ARC":
                {
                    var cx = GetDouble(props, 10) * unitToFt;
                    var cy = GetDouble(props, 20) * unitToFt;
                    var r = GetDouble(props, 40) * unitToFt;
                    var a1 = GetDouble(props, 50);
                    var a2 = GetDouble(props, 51);
                    drawing.Arcs.Add(new CadArcEntity(layer, new Point2D(cx, cy), r, a1, a2));
                    break;
                }
                case "INSERT":
                {
                    var bname = GetProp(props, 2, "BLOCK");
                    var px = GetDouble(props, 10) * unitToFt;
                    var py = GetDouble(props, 20) * unitToFt;
                    var rot = GetDouble(props, 50);
                    var sx = GetDouble(props, 41, 1.0);
                    var sy = GetDouble(props, 42, 1.0);
                    drawing.Inserts.Add(new CadInsertEntity(layer, bname, new Point2D(px, py), rot, sx, sy));
                    break;
                }
                case "TEXT":
                case "MTEXT":
                {
                    var txt = GetProp(props, 1, "");
                    var px = GetDouble(props, 10) * unitToFt;
                    var py = GetDouble(props, 20) * unitToFt;
                    if (!string.IsNullOrWhiteSpace(txt))
                        drawing.Texts.Add(new CadTextEntity(layer, CleanMText(txt), new Point2D(px, py)));
                    break;
                }
            }
        }

        // Fallback: if unitToFt was 1.0 but coordinates look like inches (> 200 ft span), auto-normalize inches -> feet
        if (unitToFt == 1.0 && drawing.Lines.Count > 0)
        {
            var maxCoord = drawing.Lines.SelectMany(l => new[] { Math.Abs(l.StartFt.X), Math.Abs(l.StartFt.Y), Math.Abs(l.EndFt.X), Math.Abs(l.EndFt.Y) }).Max();
            var minLen = drawing.Lines.Select(l => GeometryValidator.Distance(l.StartFt, l.EndFt)).Where(d => d > 0.1).DefaultIfEmpty(10).Min();
            if (maxCoord > 250 && minLen >= 12.0)
            {
                drawing.Lines = drawing.Lines.Select(l => l with
                {
                    StartFt = new Point2D(l.StartFt.X / 12.0, l.StartFt.Y / 12.0),
                    EndFt = new Point2D(l.EndFt.X / 12.0, l.EndFt.Y / 12.0)
                }).ToList();
                drawing.Arcs = drawing.Arcs.Select(a => a with
                {
                    CenterFt = new Point2D(a.CenterFt.X / 12.0, a.CenterFt.Y / 12.0),
                    RadiusFt = a.RadiusFt / 12.0
                }).ToList();
                drawing.Inserts = drawing.Inserts.Select(ins => ins with
                {
                    PositionFt = new Point2D(ins.PositionFt.X / 12.0, ins.PositionFt.Y / 12.0)
                }).ToList();
                drawing.Texts = drawing.Texts.Select(t => t with
                {
                    PositionFt = new Point2D(t.PositionFt.X / 12.0, t.PositionFt.Y / 12.0)
                }).ToList();
                drawing.Notes.Add("Auto-scaled CAD drawing units from inches to decimal feet.");
            }
        }

        return drawing;
    }

    public static ParsedCadDrawing ParseFromBridgeJson(string json, string sourceFormat = "dwg")
    {
        var node = JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        var drawing = new ParsedCadDrawing { SourceFormat = sourceFormat };

        if (node["lines"] is JsonArray lines)
        {
            foreach (var item in lines)
            {
                if (item is not JsonObject obj) continue;
                var layer = obj["layer"]?.GetValue<string>() ?? "0";
                var s = obj["startFt"] as JsonObject;
                var e = obj["endFt"] as JsonObject;
                if (s is null || e is null) continue;
                drawing.Lines.Add(new CadLineEntity(
                    layer,
                    new Point2D(s["x"]!.GetValue<double>(), s["y"]!.GetValue<double>()),
                    new Point2D(e["x"]!.GetValue<double>(), e["y"]!.GetValue<double>())));
            }
        }

        if (node["arcs"] is JsonArray arcs)
        {
            foreach (var item in arcs)
            {
                if (item is not JsonObject obj) continue;
                var c = obj["centerFt"] as JsonObject;
                if (c is null) continue;
                drawing.Arcs.Add(new CadArcEntity(
                    obj["layer"]?.GetValue<string>() ?? "0",
                    new Point2D(c["x"]!.GetValue<double>(), c["y"]!.GetValue<double>()),
                    obj["radiusFt"]?.GetValue<double>() ?? 3.0,
                    obj["startAngleDeg"]?.GetValue<double>() ?? 0,
                    obj["endAngleDeg"]?.GetValue<double>() ?? 90));
            }
        }

        if (node["inserts"] is JsonArray inserts)
        {
            foreach (var item in inserts)
            {
                if (item is not JsonObject obj) continue;
                var p = obj["positionFt"] as JsonObject;
                if (p is null) continue;
                drawing.Inserts.Add(new CadInsertEntity(
                    obj["layer"]?.GetValue<string>() ?? "0",
                    obj["blockName"]?.GetValue<string>() ?? "BLOCK",
                    new Point2D(p["x"]!.GetValue<double>(), p["y"]!.GetValue<double>()),
                    obj["rotationDeg"]?.GetValue<double>() ?? 0,
                    obj["scaleX"]?.GetValue<double>() ?? 1.0,
                    obj["scaleY"]?.GetValue<double>() ?? 1.0));
            }
        }

        if (node["texts"] is JsonArray texts)
        {
            foreach (var item in texts)
            {
                if (item is not JsonObject obj) continue;
                var p = obj["positionFt"] as JsonObject;
                if (p is null) continue;
                drawing.Texts.Add(new CadTextEntity(
                    obj["layer"]?.GetValue<string>() ?? "0",
                    obj["text"]?.GetValue<string>() ?? "",
                    new Point2D(p["x"]!.GetValue<double>(), p["y"]!.GetValue<double>())));
            }
        }

        return drawing;
    }

    public static FloorExtraction BuildExtractionFromCad(
        ParsedCadDrawing cad,
        string floorName,
        double floorHeightFt = 10.0,
        JsonObject? defaults = null)
    {
        // Normalize coordinates using wall-layer geometry first (so title blocks/annotations don't skew bounds)
        var wallSeedPts = cad.Lines
            .Where(l => IsWallLayer(l.Layer))
            .SelectMany(l => new[] { l.StartFt, l.EndFt })
            .ToList();
        var allPts = wallSeedPts.Count > 0
            ? wallSeedPts
            : cad.Lines
                .Where(l => !IsExcludedNonWallLayer(l.Layer))
                .SelectMany(l => new[] { l.StartFt, l.EndFt })
                .Concat(cad.Arcs.Select(a => a.CenterFt))
                .Concat(cad.Inserts.Select(i => i.PositionFt))
                .ToList();

        double minX = allPts.Count > 0 ? allPts.Min(p => p.X) : 0;
        double minY = allPts.Count > 0 ? allPts.Min(p => p.Y) : 0;
        double maxX = allPts.Count > 0 ? allPts.Max(p => p.X) : 36;
        double maxY = allPts.Count > 0 ? allPts.Max(p => p.Y) : 28;

        Point2D Norm(Point2D p) => new(Math.Round(p.X - minX, 3), Math.Round(p.Y - minY, 3));

        var normLines = cad.Lines.Select(l => l with { StartFt = Norm(l.StartFt), EndFt = Norm(l.EndFt) }).ToList();
        var normArcs = cad.Arcs.Select(a => a with { CenterFt = Norm(a.CenterFt) }).ToList();
        var normInserts = cad.Inserts.Select(i => i with { PositionFt = Norm(i.PositionFt) }).ToList();
        var normTexts = cad.Texts.Select(t => t with { PositionFt = Norm(t.PositionFt) }).ToList();

        double spanW = Math.Max(1.0, maxX - minX);
        double spanH = Math.Max(1.0, maxY - minY);
        const double previewPadPx = 60.0;
        double pxPerFt = ComputePreviewPixelsPerFoot(spanW, spanH, previewPadPx);

        var extraction = new FloorExtraction
        {
            SchemaVersion = "1.0",
            FloorName = floorName,
            Scale = new ScaleInfo($"CAD ({cad.SourceFormat.ToUpperInvariant()}) 1:1 ft", pxPerFt, Math.Round(spanW, 2), Math.Round(spanH, 2), 0.98,
                $"AutoCAD {cad.SourceFormat.ToUpperInvariant()} vector entities"),
            ConstructionSystem = new ConstructionSystemInfo("unknown", cad.Notes, 0.9,
                $"Detected from AutoCAD {cad.SourceFormat.ToUpperInvariant()} layer geometry"),
            Units = "decimal-feet",
            ImageBoundsPx = new ImageBoundsPx(
                (int)Math.Clamp(Math.Ceiling(spanW * pxPerFt) + (int)(previewPadPx * 2), 640, 2000),
                (int)Math.Clamp(Math.Ceiling(spanH * pxPerFt) + (int)(previewPadPx * 2), 480, 1600))
        };

        // Record exact CAD normalization origin so Revit can align the imported CAD underlay directly underneath built walls
        extraction.Notes.Add($"CAD_ORIGIN_OFFSET_FT={Math.Round(minX, 4)},{Math.Round(minY, 4)}");

        // 1. Identify walls: prefer lines on wall layers (excluding non-wall tokens like FURN, DIM, HATCH, etc.);
        // fallback to non-excluded long lines if layer names are generic "0".
        var wallLines = normLines
            .Where(l => IsWallLayer(l.Layer) && GeometryValidator.Distance(l.StartFt, l.EndFt) >= 0.5)
            .ToList();

        if (wallLines.Count == 0)
        {
            wallLines = normLines
                .Where(l => !IsExcludedNonWallLayer(l.Layer) && GeometryValidator.Distance(l.StartFt, l.EndFt) >= 1.5)
                .ToList();
        }

        // Collapse parallel double-line walls (offset by 3" to 25.8", including 400mm/500mm masonry walls) into single solid centerlines
        var rawWallSegments = CollapseParallelWallPairs(wallLines, spanW, spanH, floorHeightFt, defaults);

        // Remove perpendicular door-jamb / wall-thickness end-cap stubs left between collapsed double-line wall faces
        var deStubbedWalls = RemoveWallThicknessEndCaps(rawWallSegments);

        // Stitch overlapping or nearly-touching collinear wall segments (<= 0.35 ft gap) BEFORE hosting openings
        var stitchedWalls = StitchCollinearWalls(deStubbedWalls, maxGapFt: 0.35);

        // Eliminate any surviving parallel dual walls closer than 1.85 ft with significant overlap
        var solidWalls = ConsolidateNearbyParallelWalls(stitchedWalls, maxCenterDistFt: 1.85);

        // Keep only meaningful solid walls (>= 1.0 ft) and assign clean contiguous IDs
        int finalWallIdx = 1;
        foreach (var w in solidWalls.Where(w => GeometryValidator.Distance(w.StartFt, w.EndFt) >= 1.0))
        {
            extraction.Walls.Add(w with { BfId = $"WL-{finalWallIdx:00}" });
            finalWallIdx++;
        }

        // 2. Detect Openings (ONLY doors and windows, plus explicit CAD opening blocks) from CAD blocks, arcs, and window layers
        int doorIdx = 1, winIdx = 1, openIdx = 1;

        foreach (var ins in normInserts)
        {
            var tagUpper = $"{ins.Layer} {ins.BlockName}".ToUpperInvariant();
            if (IsDoorTag(tagUpper) && !IsNonOpeningLayer(ins.Layer))
            {
                var host = FindClosestWall(ins.PositionFt, extraction.Walls, 1.8);
                if (host is not null)
                {
                    var widthIn = Math.Clamp(Math.Abs(ins.ScaleX) * 36.0, 24.0, 96.0);
                    var code = widthIn >= 35 ? "D1" : widthIn >= 29 ? "D2" : "D3";
                    extraction.Openings.Add(new ExtractedOpening(
                        $"DR-{doorIdx:00}", code, "door", $"D{doorIdx:00}", host.BfId,
                        ProjectOntoWall(ins.PositionFt, host), widthIn, 84.0, 0.0, 84.0, "inward", 0.94,
                        $"CAD INSERT block '{ins.BlockName}' on layer '{ins.Layer}'"));
                    doorIdx++;
                }
            }
            else if (IsWindowLayer(tagUpper) && !IsNonOpeningLayer(ins.Layer))
            {
                var host = FindClosestWall(ins.PositionFt, extraction.Walls, 1.8);
                if (host is not null)
                {
                    var widthIn = Math.Clamp(Math.Abs(ins.ScaleX) * 36.0, 20.0, 96.0);
                    var code = widthIn >= 44 ? "W1" : widthIn >= 30 ? "W2" : "W3";
                    var sill = code == "W3" ? 60.0 : 36.0;
                    var ht = code == "W3" ? 24.0 : 48.0;
                    extraction.Openings.Add(new ExtractedOpening(
                        $"WN-{winIdx:00}", code, "window", $"W{winIdx:00}", host.BfId,
                        ProjectOntoWall(ins.PositionFt, host), widthIn, ht, sill, sill + ht, null, 0.93,
                        $"CAD INSERT block '{ins.BlockName}' on layer '{ins.Layer}'"));
                    winIdx++;
                }
            }
            else if (tagUpper.Contains("OPEN", StringComparison.Ordinal) && !IsNonOpeningLayer(ins.Layer))
            {
                var host = FindClosestWall(ins.PositionFt, extraction.Walls, 1.8);
                if (host is not null)
                {
                    extraction.Openings.Add(new ExtractedOpening(
                        $"OP-{openIdx:00}", "OPENING", "opening", $"OP{openIdx:00}", host.BfId,
                        ProjectOntoWall(ins.PositionFt, host), 36.0, 84.0, 0.0, 84.0, null, 0.90,
                        $"CAD opening block '{ins.BlockName}' on layer '{ins.Layer}'"));
                    openIdx++;
                }
            }
        }

        // Detect doors from door-swing arcs (approx 70..110 deg sweep, radius 2.0..4.2 ft), skipping non-door excluded layers
        foreach (var arc in normArcs)
        {
            if (IsExcludedArcLayer(arc.Layer)) continue;
            var sweep = Math.Abs(arc.EndAngleDeg - arc.StartAngleDeg);
            if (sweep > 180) sweep = 360 - sweep;
            if (arc.RadiusFt >= 2.0 && arc.RadiusFt <= 4.2 && sweep >= 70 && sweep <= 110)
            {
                var host = FindClosestWall(arc.CenterFt, extraction.Walls, 1.6);
                if (host is not null)
                {
                    var widthIn = Math.Round(arc.RadiusFt * 12.0, 1);
                    var center = ComputeDoorCenterFromHingeArc(arc, host);
                    if (!extraction.Openings.Any(o => GeometryValidator.Distance(o.CenterFt, center) < 1.5))
                    {
                        var code = widthIn >= 35 ? "D1" : widthIn >= 29 ? "D2" : "D3";
                        extraction.Openings.Add(new ExtractedOpening(
                            $"DR-{doorIdx:00}", code, "door", $"D{doorIdx:00}", host.BfId,
                            center, widthIn, 84.0, 0.0, 84.0, "inward", 0.90,
                            $"CAD door swing arc (R={arc.RadiusFt:0.##} ft) on layer '{arc.Layer}'"));
                        doorIdx++;
                    }
                }
            }
        }

        // Detect windows from explicit window/glazing layer line segments hosted along walls
        foreach (var wl in normLines.Where(l => IsWindowLayer(l.Layer)))
        {
            var lenFt = GeometryValidator.Distance(wl.StartFt, wl.EndFt);
            if (lenFt < 1.2 || lenFt > 12.0) continue;
            var mid = new Point2D((wl.StartFt.X + wl.EndFt.X) / 2.0, (wl.StartFt.Y + wl.EndFt.Y) / 2.0);
            var host = FindClosestWall(mid, extraction.Walls, 1.6);
            if (host is null) continue;
            var center = ProjectOntoWall(mid, host);
            if (extraction.Openings.Any(o => GeometryValidator.Distance(o.CenterFt, center) < 1.5)) continue;

            var widthIn = Math.Round(lenFt * 12.0, 1);
            var code = widthIn >= 44 ? "W1" : widthIn >= 30 ? "W2" : "W3";
            var sill = code == "W3" ? 60.0 : 36.0;
            var ht = code == "W3" ? 24.0 : 48.0;
            extraction.Openings.Add(new ExtractedOpening(
                $"WN-{winIdx:00}", code, "window", $"W{winIdx:00}", host.BfId,
                center, widthIn, ht, sill, sill + ht, null, 0.91,
                $"CAD window segment on layer '{wl.Layer}'"));
            winIdx++;
        }

        // Bridge collinear wall gaps solidly (no wall gaps left in model!) and classify doorway gaps as Doors (D1/D2), NOT generic OPENINGs
        var wallIdRemap = DetectCollinearWallGapOpenings(extraction, ref doorIdx, ref openIdx);

        // Final safety pass: resolve any remapped host IDs, drop unhostable openings, clamp widths & centers within host wall bounds, and deduplicate within 1.5 ft.
        SanitizeAndClampOpenings(extraction, wallIdRemap);

        // 3. Enforce exterior-only windows & unified wall widths (interior wall = EXACTLY half of exterior wall!)
        UnifyExteriorAndInteriorWallWidths(extraction, defaults);
        EnforceExteriorOnlyWindows(extraction);

        // 4. Detect enclosed rooms bounded by solid walls and guarantee every enclosed room has at least one door for movement
        var roomResult = RoomTopologyAnalyzer.DetectRoomsAndEnsureDoors(extraction, normTexts, floorHeightFt);
        if (roomResult.DoorsAdded > 0)
        {
            SanitizeAndClampOpenings(extraction, []);
        }

        // 5. Place squarish columns matching exterior wall width at 2-to-3 wall intersections (floor-to-floor)
        //    and trim every wall flush to the face of each column so walls never cross corners!
        StructuralLayoutRules.ApplyWallIntersectionColumns(extraction, floorHeightFt, defaults);
        StructuralLayoutRules.TrimWallsToColumnFaces(extraction);
        SanitizeAndClampOpenings(extraction, []);

        // Tighten ImageBoundsPx and scale cleanly around final extracted walls/columns/openings with 60 px padding per side
        var extractedPts = extraction.Walls.SelectMany(w => new[] { w.StartFt, w.EndFt })
            .Concat(extraction.Columns.Select(c => c.CenterFt))
            .Concat(extraction.Openings.Select(o => o.CenterFt))
            .ToList();
        if (extractedPts.Count > 0)
        {
            double eSpanW = Math.Max(1.0, extractedPts.Max(p => p.X));
            double eSpanH = Math.Max(1.0, extractedPts.Max(p => p.Y));
            double fitPxPerFt = ComputePreviewPixelsPerFoot(eSpanW, eSpanH, previewPadPx);
            extraction.Scale = extraction.Scale with
            {
                PixelsPerFoot = fitPxPerFt,
                OverallWidthFt = Math.Round(extractedPts.Max(p => p.X) - extractedPts.Min(p => p.X), 2),
                OverallDepthFt = Math.Round(extractedPts.Max(p => p.Y) - extractedPts.Min(p => p.Y), 2)
            };
            extraction.ImageBoundsPx = new ImageBoundsPx(
                (int)Math.Clamp(Math.Ceiling(eSpanW * fitPxPerFt) + (int)(previewPadPx * 2), 640, 2000),
                (int)Math.Clamp(Math.Ceiling(eSpanH * fitPxPerFt) + (int)(previewPadPx * 2), 480, 1600));
        }

        extraction.Notes.Add($"Parsed {cad.Lines.Count} CAD lines, {cad.Arcs.Count} arcs, {cad.Inserts.Count} blocks -> {extraction.Walls.Count} solid walls (exact widths, zero dual walls), {extraction.Columns.Count} floor-to-floor columns, {extraction.Openings.Count(o => o.Kind == "door")} doors ({roomResult.DoorsAdded} added for connectivity), {extraction.Openings.Count(o => o.Kind == "window")} windows, {extraction.Rooms.Count} enclosed rooms.");
        return extraction;
    }

    private static double ComputePreviewPixelsPerFoot(double spanW, double spanH, double padPx)
    {
        const double maxW = 2000.0;
        const double maxH = 1600.0;
        double fitX = (maxW - padPx * 2.0) / Math.Max(1.0, spanW);
        double fitY = (maxH - padPx * 2.0) / Math.Max(1.0, spanH);
        return Math.Round(Math.Clamp(Math.Min(24.0, Math.Min(fitX, fitY)), 4.0, 24.0), 3);
    }

    private static double RoundToQuarterInch(double inches) =>
        Math.Round(Math.Round(inches * 4.0) / 4.0, 2);

    private static List<ExtractedWall> CollapseParallelWallPairs(
        List<CadLineEntity> wallLines,
        double spanW,
        double spanH,
        double floorHeightFt,
        JsonObject? defaults)
    {
        var extThick = defaults?["walls"]?["externalThicknessIn"]?.GetValue<double>() ?? 9.0;
        var intThick = defaults?["walls"]?["internalThicknessIn"]?.GetValue<double>() ?? 4.5;

        // Compute wall-only bounding box so title blocks/grid bubbles don't distort perimeter detection
        double wallMinX = 0, wallMinY = 0, wallMaxX = spanW, wallMaxY = spanH;
        if (wallLines.Count > 0)
        {
            wallMinX = wallLines.Min(l => Math.Min(l.StartFt.X, l.EndFt.X));
            wallMaxX = wallLines.Max(l => Math.Max(l.StartFt.X, l.EndFt.X));
            wallMinY = wallLines.Min(l => Math.Min(l.StartFt.Y, l.EndFt.Y));
            wallMaxY = wallLines.Max(l => Math.Max(l.StartFt.Y, l.EndFt.Y));
        }

        // Process longest lines first so centerlines stay aligned to the dominant wall face
        var ordered = wallLines
            .OrderByDescending(l => GeometryValidator.Distance(l.StartFt, l.EndFt))
            .ToList();

        var used = new bool[ordered.Count];
        var walls = new List<ExtractedWall>();
        int wallIdx = 1;

        for (int i = 0; i < ordered.Count; i++)
        {
            if (used[i]) continue;
            var a = ordered[i];
            used[i] = true;

            double dx = a.EndFt.X - a.StartFt.X;
            double dy = a.EndFt.Y - a.StartFt.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 0.5) continue;
            double ux = dx / len, uy = dy / len;

            Point2D s = a.StartFt;
            Point2D e = a.EndFt;
            double thickIn = 0.0;
            bool pairedOppositeFace = false;
            double shiftX = 0, shiftY = 0;

            // Gather parallel candidates sorted by perpendicular distance so we always pair with the true opposite face (up to 2.15 ft / ~25.8")
            var candidates = new List<(int Index, double PerpFt, double SignedOffset)>();
            double nx = -uy, ny = ux;
            for (int j = i + 1; j < ordered.Count; j++)
            {
                if (used[j]) continue;
                var b = ordered[j];
                if (!AreParallelAndOverlapping(a.StartFt, a.EndFt, b.StartFt, b.EndFt, out var perpDistFt))
                    continue;
                if (perpDistFt <= 2.15)
                {
                    double signedOffset = (b.StartFt.X - a.StartFt.X) * nx + (b.StartFt.Y - a.StartFt.Y) * ny;
                    candidates.Add((j, perpDistFt, signedOffset));
                }
            }
            candidates.Sort((x, y) => x.PerpFt.CompareTo(y.PerpFt));

            foreach (var cand in candidates)
            {
                if (cand.PerpFt < 0.25)
                {
                    // Duplicate or nearly coincident overlapping CAD line on the same face
                    used[cand.Index] = true;
                }
                else if (!pairedOppositeFace)
                {
                    pairedOppositeFace = true;
                    used[cand.Index] = true;
                    thickIn = Math.Round(cand.PerpFt * 12.0, 2);
                    shiftX = 0.5 * cand.SignedOffset * nx;
                    shiftY = 0.5 * cand.SignedOffset * ny;
                    s = new Point2D(a.StartFt.X + shiftX, a.StartFt.Y + shiftY);
                    e = new Point2D(a.EndFt.X + shiftX, a.EndFt.Y + shiftY);
                }
                else
                {
                    // Also consume collinear continuation segments lying on the same paired opposite face
                    double existingOffset = (shiftX * nx + shiftY * ny) * 2.0;
                    if (Math.Abs(cand.SignedOffset - existingOffset) <= 0.18)
                    {
                        used[cand.Index] = true;
                    }
                }
            }

            bool layerSaysExt = a.Layer.Contains("EXT", StringComparison.OrdinalIgnoreCase);
            bool layerSaysInt = a.Layer.Contains("INT", StringComparison.OrdinalIgnoreCase);
            // Account for collapsed double-line wall half-thickness so exterior wall centerlines match the perimeter
            double perimTol = Math.Max(0.6, (thickIn / 12.0) * 0.65 + 0.15);
            // Require BOTH endpoints on the same perimeter edge so interior partitions touching the perimeter stay internal
            bool onPerimeter =
                (s.X <= wallMinX + perimTol && e.X <= wallMinX + perimTol) ||
                (s.X >= wallMaxX - perimTol && e.X >= wallMaxX - perimTol) ||
                (s.Y <= wallMinY + perimTol && e.Y <= wallMinY + perimTol) ||
                (s.Y >= wallMaxY - perimTol && e.Y >= wallMaxY - perimTol);

            bool isExterior = layerSaysExt || (!layerSaysInt && onPerimeter);

            double rawThickIn = thickIn > 0 ? thickIn : (isExterior ? extThick : intThick);
            double exactThickIn = RoundToQuarterInch(rawThickIn);
            if (exactThickIn <= 0) exactThickIn = isExterior ? extThick : intThick;

            var kind = isExterior ? "external" : "internal";
            var code = isExterior ? "BF-EXT-9IN" : "BF-INT-4.5IN";
            var wallType = $"BF-CAD-{exactThickIn:0.##}IN";
            walls.Add(new ExtractedWall(
                $"WL-{wallIdx:00}",
                code,
                kind,
                new Point2D(Math.Round(s.X, 3), Math.Round(s.Y, 3)),
                new Point2D(Math.Round(e.X, 3), Math.Round(e.Y, 3)),
                exactThickIn,
                floorHeightFt,
                isExterior,
                wallType,
                0.95,
                $"CAD wall line(s) on layer '{a.Layer}' (width {exactThickIn:0.##}\")"));
            wallIdx++;
        }

        return walls;
    }

    /// <summary>
    /// Removes short perpendicular door-jamb / wall-thickness end-cap stubs left behind when
    /// double-line CAD walls are collapsed into single solid centerlines.
    /// </summary>
    private static List<ExtractedWall> RemoveWallThicknessEndCaps(List<ExtractedWall> input)
    {
        var result = new List<ExtractedWall>(input.Count);
        foreach (var candidate in input)
        {
            double len = GeometryValidator.Distance(candidate.StartFt, candidate.EndFt);
            if (len > 2.25)
            {
                result.Add(candidate);
                continue;
            }

            double cdx = candidate.EndFt.X - candidate.StartFt.X;
            double cdy = candidate.EndFt.Y - candidate.StartFt.Y;
            var mid = new Point2D((candidate.StartFt.X + candidate.EndFt.X) * 0.5, (candidate.StartFt.Y + candidate.EndFt.Y) * 0.5);

            bool isEndCap = false;
            foreach (var other in input)
            {
                if (ReferenceEquals(other, candidate)) continue;
                double oLen = GeometryValidator.Distance(other.StartFt, other.EndFt);
                if (oLen < Math.Max(3.0, len * 2.0)) continue;

                double odx = other.EndFt.X - other.StartFt.X;
                double ody = other.EndFt.Y - other.StartFt.Y;
                double dot = Math.Abs((cdx * odx + cdy * ody) / Math.Max(1e-6, len * oLen));
                if (dot > 0.25) continue;

                double maxBandFt = Math.Max(1.0, (other.ThicknessIn / 12.0) * 0.65 + 0.35);
                if (len <= (other.ThicknessIn / 12.0) + 0.45)
                {
                    var dMid = GeometryValidator.PointToSegmentDistance(mid, other.StartFt, other.EndFt, out _);
                    var dS = GeometryValidator.PointToSegmentDistance(candidate.StartFt, other.StartFt, other.EndFt, out _);
                    var dE = GeometryValidator.PointToSegmentDistance(candidate.EndFt, other.StartFt, other.EndFt, out _);
                    if (dMid <= maxBandFt && (dS <= maxBandFt || dE <= maxBandFt))
                    {
                        isEndCap = true;
                        break;
                    }
                }
            }

            if (!isEndCap)
                result.Add(candidate);
        }
        return result;
    }

    /// <summary>
    /// Consolidates any surviving closely-spaced parallel dual walls (&lt; maxCenterDistFt apart with overlap)
    /// into a single solid wall centerline so there are never dual/overlapping walls in the model.
    /// </summary>
    private static List<ExtractedWall> ConsolidateNearbyParallelWalls(List<ExtractedWall> input, double maxCenterDistFt = 1.85)
    {
        var walls = input
            .OrderByDescending(w => GeometryValidator.Distance(w.StartFt, w.EndFt))
            .ToList();

        bool merged = true;
        while (merged)
        {
            merged = false;
            for (int i = 0; i < walls.Count; i++)
            {
                var w1 = walls[i];
                double dx1 = w1.EndFt.X - w1.StartFt.X, dy1 = w1.EndFt.Y - w1.StartFt.Y;
                double len1 = Math.Sqrt(dx1 * dx1 + dy1 * dy1);
                if (len1 < 0.5) continue;
                double ux = dx1 / len1, uy = dy1 / len1;
                double nx = -uy, ny = ux;

                for (int j = i + 1; j < walls.Count; j++)
                {
                    var w2 = walls[j];
                    if (!AreParallelAndOverlapping(w1.StartFt, w1.EndFt, w2.StartFt, w2.EndFt, out var perpDistFt))
                        continue;
                    if (perpDistFt >= maxCenterDistFt)
                        continue;

                    double p1 = (w2.StartFt.X - w1.StartFt.X) * ux + (w2.StartFt.Y - w1.StartFt.Y) * uy;
                    double p2 = (w2.EndFt.X - w1.StartFt.X) * ux + (w2.EndFt.Y - w1.StartFt.Y) * uy;
                    double minP = Math.Min(p1, p2), maxP = Math.Max(p1, p2);
                    double overlap = Math.Min(len1, maxP) - Math.Max(0.0, minP);
                    double len2 = GeometryValidator.Distance(w2.StartFt, w2.EndFt);
                    if (overlap < Math.Min(1.5, Math.Min(len1, len2) * 0.5))
                        continue;

                    bool isExt = string.Equals(w1.Kind, "external", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(w2.Kind, "external", StringComparison.OrdinalIgnoreCase);
                    double signedOffset = (w2.StartFt.X - w1.StartFt.X) * nx + (w2.StartFt.Y - w1.StartFt.Y) * ny;
                    // Average centerline only if both represent similar-length paired faces; otherwise keep dominant centerline
                    double shift = (len2 >= len1 * 0.55 && perpDistFt >= 0.35) ? 0.5 * signedOffset : 0.0;
                    double newMinT = Math.Min(0.0, minP);
                    double newMaxT = Math.Max(len1, maxP);
                    var newStart = new Point2D(
                        Math.Round(w1.StartFt.X + newMinT * ux + shift * nx, 3),
                        Math.Round(w1.StartFt.Y + newMinT * uy + shift * ny, 3));
                    var newEnd = new Point2D(
                        Math.Round(w1.StartFt.X + newMaxT * ux + shift * nx, 3),
                        Math.Round(w1.StartFt.Y + newMaxT * uy + shift * ny, 3));

                    double mergedThick = perpDistFt >= 0.35 && len2 >= len1 * 0.55
                        ? RoundToQuarterInch(Math.Max(Math.Max(w1.ThicknessIn, w2.ThicknessIn), perpDistFt * 12.0))
                        : RoundToQuarterInch(Math.Max(w1.ThicknessIn, w2.ThicknessIn));

                    walls[i] = w1 with
                    {
                        StartFt = newStart,
                        EndFt = newEnd,
                        ThicknessIn = mergedThick,
                        Kind = isExt ? "external" : "internal",
                        BfCode = isExt ? "BF-EXT-9IN" : "BF-INT-4.5IN",
                        IsStructural = w1.IsStructural || w2.IsStructural || isExt,
                        WallType = $"BF-CAD-{mergedThick:0.##}IN"
                    };
                    walls.RemoveAt(j);
                    merged = true;
                    break;
                }
                if (merged) break;
            }
        }
        return walls;
    }

    /// <summary>
    /// Merges overlapping or nearly-touching collinear wall segments (gap &lt;= maxGapFt)
    /// into continuous wall segments BEFORE openings are hosted.
    /// </summary>
    private static List<ExtractedWall> StitchCollinearWalls(List<ExtractedWall> input, double maxGapFt = 0.35)
    {
        var walls = input.ToList();
        bool mergedAny = true;

        while (mergedAny)
        {
            mergedAny = false;
            for (int i = 0; i < walls.Count; i++)
            {
                var w1 = walls[i];
                for (int j = i + 1; j < walls.Count; j++)
                {
                    var w2 = walls[j];
                    if (!TryGetCollinearIntervalGap(w1, w2, 0.25, out _, out _, out var farA, out var farB, out var gapFt))
                        continue;

                    if (gapFt > maxGapFt)
                        continue;

                    bool isExt = string.Equals(w1.Kind, "external", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(w2.Kind, "external", StringComparison.OrdinalIgnoreCase);
                    var extTemplate = string.Equals(w1.Kind, "external", StringComparison.OrdinalIgnoreCase) ? w1 : w2;
                    double mergedThick = RoundToQuarterInch(Math.Max(w1.ThicknessIn, w2.ThicknessIn));
                    walls[i] = w1 with
                    {
                        StartFt = farA,
                        EndFt = farB,
                        ThicknessIn = mergedThick,
                        IsStructural = w1.IsStructural || w2.IsStructural,
                        Kind = isExt ? "external" : "internal",
                        BfCode = isExt ? extTemplate.BfCode : w1.BfCode,
                        WallType = $"BF-CAD-{mergedThick:0.##}IN"
                    };
                    walls.RemoveAt(j);
                    mergedAny = true;
                    break;
                }
                if (mergedAny) break;
            }
        }

        return walls;
    }

    private static Dictionary<string, string> DetectCollinearWallGapOpenings(FloorExtraction extraction, ref int doorIdx, ref int openIdx)
    {
        var walls = extraction.Walls.ToList();
        var remap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        bool mergedAny = true;
        while (mergedAny)
        {
            mergedAny = false;
            for (int i = 0; i < walls.Count; i++)
            {
                var w1 = walls[i];
                for (int j = i + 1; j < walls.Count; j++)
                {
                    var w2 = walls[j];
                    if (!TryGetCollinearIntervalGap(w1, w2, 0.25, out var p1, out var p2, out var farA, out var farB, out var gap))
                        continue;

                    if (gap < 1.75 || gap > 10.0)
                        continue;

                    if (HasWallInsideGap(walls, i, j, p1, p2))
                        continue;

                    var center = new Point2D(Math.Round((p1.X + p2.X) / 2.0, 3), Math.Round((p1.Y + p2.Y) / 2.0, 3));
                    bool gapAlreadyHasOpening = extraction.Openings.Any(o =>
                        GeometryValidator.Distance(o.CenterFt, center) < 1.5 ||
                        GeometryValidator.PointToSegmentDistance(o.CenterFt, p1, p2, out _) <= 0.75);

                    bool isExt = string.Equals(w1.Kind, "external", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(w2.Kind, "external", StringComparison.OrdinalIgnoreCase);

                    // Only bridge large gaps (> 4.5 ft) when an opening/door/window is actually inside them,
                    // so we never create false openings across courtyards or side-by-side plan spaces.
                    if (gap > 4.5 && !gapAlreadyHasOpening)
                        continue;

                    var extTemplate = string.Equals(w1.Kind, "external", StringComparison.OrdinalIgnoreCase) ? w1 : w2;
                    double bridgedThick = RoundToQuarterInch(Math.Max(w1.ThicknessIn, w2.ThicknessIn));
                    var bridged = w1 with
                    {
                        StartFt = farA,
                        EndFt = farB,
                        ThicknessIn = bridgedThick,
                        IsStructural = w1.IsStructural || w2.IsStructural,
                        Kind = isExt ? "external" : "internal",
                        BfCode = isExt ? extTemplate.BfCode : w1.BfCode,
                        WallType = $"BF-CAD-{bridgedThick:0.##}IN"
                    };

                    var deletedId = w2.BfId;
                    var survivingId = bridged.BfId;
                    remap[deletedId] = survivingId;

                    // Update any earlier remap entries that pointed at deletedId
                    foreach (var key in remap.Keys.ToList())
                    {
                        if (string.Equals(remap[key], deletedId, StringComparison.OrdinalIgnoreCase))
                            remap[key] = survivingId;
                    }

                    // Re-host ALL existing openings from BOTH w1 and w2 onto the bridged wall immediately
                    for (int k = 0; k < extraction.Openings.Count; k++)
                    {
                        var op = extraction.Openings[k];
                        if (string.Equals(op.HostWallBfId, w1.BfId, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(op.HostWallBfId, deletedId, StringComparison.OrdinalIgnoreCase))
                        {
                            extraction.Openings[k] = op with
                            {
                                HostWallBfId = survivingId,
                                CenterFt = ProjectOntoWall(op.CenterFt, bridged)
                            };
                        }
                    }

                    walls[i] = bridged;
                    walls.RemoveAt(j);

                    if (!gapAlreadyHasOpening)
                    {
                        // Classify doorway-sized gaps (1.75–4.5 ft) strictly as Door openings (D1 exterior / D2 interior)
                        var widthIn = Math.Round(Math.Clamp(gap * 12.0, 28.0, 48.0), 1);
                        var doorCode = isExt ? "D1" : "D2";
                        extraction.Openings.Add(new ExtractedOpening(
                            $"DR-{doorIdx:00}", doorCode, "door", $"D{doorIdx:00}", survivingId,
                            center, widthIn, 84.0, 0.0, 84.0, "inward", 0.90,
                            $"Doorway gap ({gap:0.##} ft) bridged in solid wall between {w1.BfId} and {deletedId}"));
                        doorIdx++;
                    }

                    mergedAny = true;
                    break;
                }
                if (mergedAny) break;
            }
        }

        extraction.Walls = walls;
        return remap;
    }

    private static void SanitizeAndClampOpenings(FloorExtraction extraction, Dictionary<string, string> remap)
    {
        var wallsById = extraction.Walls
            .Where(w => !string.IsNullOrWhiteSpace(w.BfId))
            .GroupBy(w => w.BfId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var cleaned = new List<ExtractedOpening>(extraction.Openings.Count);
        foreach (var raw in extraction.Openings)
        {
            var hostId = raw.HostWallBfId;
            if (!string.IsNullOrWhiteSpace(hostId))
            {
                // Follow transitive remap chains safely
                int guard = 0;
                while (remap.TryGetValue(hostId, out var nextId) && guard++ < 64 && !string.Equals(nextId, hostId, StringComparison.OrdinalIgnoreCase))
                    hostId = nextId;
            }

            if (string.IsNullOrWhiteSpace(hostId) || !wallsById.TryGetValue(hostId, out var host))
            {
                host = FindClosestWall(raw.CenterFt, extraction.Walls, 1.5);
                if (host is null)
                    continue; // Never keep an unhosted opening
                hostId = host.BfId;
            }

            var wallLenFt = GeometryValidator.Distance(host.StartFt, host.EndFt);
            if (wallLenFt < 1.0)
                continue;

            // Ensure opening fits strictly inside host wall length
            double maxWidthIn = Math.Floor((wallLenFt - 0.1) * 12.0 * 10.0) / 10.0;
            if (maxWidthIn < 12.0)
                continue;

            double widthIn = Math.Min(raw.WidthIn, maxWidthIn);
            if (widthIn < 12.0)
                continue;

            double halfWidthFt = (widthIn / 12.0) / 2.0;
            GeometryValidator.PointToSegmentDistance(raw.CenterFt, host.StartFt, host.EndFt, out var t);
            double marginFt = Math.Min(halfWidthFt, wallLenFt / 2.0);
            double minT = Math.Clamp(marginFt / wallLenFt, 0.0, 0.5);
            double maxT = Math.Clamp(1.0 - marginFt / wallLenFt, 0.5, 1.0);
            double clampedT = Math.Clamp(t, minT, maxT);

            var clampedCenter = new Point2D(
                Math.Round(host.StartFt.X + clampedT * (host.EndFt.X - host.StartFt.X), 3),
                Math.Round(host.StartFt.Y + clampedT * (host.EndFt.Y - host.StartFt.Y), 3));

            cleaned.Add(raw with
            {
                HostWallBfId = hostId,
                CenterFt = clampedCenter,
                WidthIn = widthIn
            });
        }

        // Deduplicate openings within 1.5 ft, preferring explicit doors/windows over inferred gap openings
        var deduped = new List<ExtractedOpening>(cleaned.Count);
        foreach (var op in cleaned.OrderBy(o => OpeningPriority(o.Kind)))
        {
            if (deduped.Any(existing => GeometryValidator.Distance(existing.CenterFt, op.CenterFt) < 1.5))
                continue;
            deduped.Add(op);
        }

        extraction.Openings = deduped;
    }

    private static int OpeningPriority(string kind) =>
        kind.Equals("door", StringComparison.OrdinalIgnoreCase) ? 0 :
        kind.Equals("window", StringComparison.OrdinalIgnoreCase) ? 1 : 2;

    /// <summary>
    /// Detects side-by-side floor plans in a single CAD sheet separated by a clear empty vertical band (&gt;= 4 ft).
    /// Returns plans ordered as: Right plan (Level 1), Left plan (Level 2), matching multi-storey stacking.
    /// </summary>
    public static List<(string SuggestedName, int LevelIndex, ParsedCadDrawing Drawing)> SplitSideBySidePlans(ParsedCadDrawing cad)
    {
        var wallLines = cad.Lines
            .Where(l => IsWallLayer(l.Layer) && GeometryValidator.Distance(l.StartFt, l.EndFt) >= 1.0)
            .ToList();
        if (wallLines.Count < 8)
            return [("Level 1", 0, cad)];

        double minX = wallLines.Min(l => Math.Min(l.StartFt.X, l.EndFt.X));
        double maxX = wallLines.Max(l => Math.Max(l.StartFt.X, l.EndFt.X));
        double totalW = maxX - minX;
        if (totalW < 28.0)
            return [("Level 1", 0, cad)];

        // Build X-occupancy histogram (0.5 ft bins) across wall segments
        const double binFt = 0.5;
        int bins = (int)Math.Ceiling(totalW / binFt) + 1;
        var occupied = new bool[bins];
        foreach (var l in wallLines)
        {
            int b0 = Math.Clamp((int)Math.Floor((Math.Min(l.StartFt.X, l.EndFt.X) - minX) / binFt), 0, bins - 1);
            int b1 = Math.Clamp((int)Math.Floor((Math.Max(l.StartFt.X, l.EndFt.X) - minX) / binFt), 0, bins - 1);
            for (int b = b0; b <= b1; b++) occupied[b] = true;
        }

        // Find the widest empty vertical band strictly inside the drawing (leaving >= 10 ft on both sides)
        int bestStart = -1, bestLen = 0;
        int curStart = -1;
        int marginBins = (int)Math.Ceiling(10.0 / binFt);
        for (int b = marginBins; b < bins - marginBins; b++)
        {
            if (!occupied[b])
            {
                if (curStart < 0) curStart = b;
                int len = b - curStart + 1;
                if (len > bestLen) { bestLen = len; bestStart = curStart; }
            }
            else
            {
                curStart = -1;
            }
        }

        if (bestLen * binFt < 4.0)
            return [("Level 1", 0, cad)];

        double splitX = minX + (bestStart + bestLen * 0.5) * binFt;

        ParsedCadDrawing FilterByX(bool isRight)
        {
            bool Keep(double x) => isRight ? x >= splitX : x < splitX;
            var sub = new ParsedCadDrawing
            {
                SourceFormat = cad.SourceFormat,
                Lines = cad.Lines.Where(l => Keep((l.StartFt.X + l.EndFt.X) * 0.5)).ToList(),
                Arcs = cad.Arcs.Where(a => Keep(a.CenterFt.X)).ToList(),
                Inserts = cad.Inserts.Where(i => Keep(i.PositionFt.X)).ToList(),
                Texts = cad.Texts.Where(t => Keep(t.PositionFt.X)).ToList(),
                Notes = [.. cad.Notes, isRight ? "Right plan assigned to Level 1 (base)." : "Left plan assigned to Level 2 (stacked over Level 1)."]
            };
            return sub;
        }

        var right = FilterByX(isRight: true);
        var left = FilterByX(isRight: false);
        if (right.Lines.Count < 4 || left.Lines.Count < 4)
            return [("Level 1", 0, cad)];

        // Right plan -> Level 1 (0'-0"), Left plan -> Level 2 (+floorHeightFt)
        return
        [
            ("Level 1", 0, right),
            ("Level 2", 1, left)
        ];
    }

    /// <summary>
    /// Prefixes all element IDs and internal references (hostWallBfId, columnBfId, etc.)
    /// with a unique floor tag (e.g. "L1", "L2") so multiple floors never collide in SQLite.
    /// </summary>
    public static void ApplyFloorIdPrefix(FloorExtraction extraction, string prefix)
    {
        var p = string.IsNullOrWhiteSpace(prefix) ? "F1" : prefix.Trim().TrimEnd('-').ToUpperInvariant();
        string Map(string id) => id.StartsWith(p + "-", StringComparison.OrdinalIgnoreCase) ? id : $"{p}-{id}";

        extraction.Walls = extraction.Walls.Select(w => w with { BfId = Map(w.BfId) }).ToList();
        extraction.Columns = extraction.Columns.Select(c => c with { BfId = Map(c.BfId) }).ToList();
        extraction.Openings = extraction.Openings.Select(o => o with
        {
            BfId = Map(o.BfId),
            HostWallBfId = string.IsNullOrWhiteSpace(o.HostWallBfId) ? o.HostWallBfId : Map(o.HostWallBfId)
        }).ToList();
        extraction.Rooms = extraction.Rooms.Select(r => r with { BfId = Map(r.BfId) }).ToList();
        extraction.Beams = extraction.Beams.Select(b => b with
        {
            BfId = Map(b.BfId),
            StartColumnBfId = string.IsNullOrWhiteSpace(b.StartColumnBfId) ? b.StartColumnBfId : Map(b.StartColumnBfId),
            EndColumnBfId = string.IsNullOrWhiteSpace(b.EndColumnBfId) ? b.EndColumnBfId : Map(b.EndColumnBfId)
        }).ToList();
        extraction.Footings = extraction.Footings.Select(f => f with
        {
            BfId = Map(f.BfId),
            ColumnBfId = string.IsNullOrWhiteSpace(f.ColumnBfId) ? f.ColumnBfId : Map(f.ColumnBfId)
        }).ToList();
        extraction.Slabs = extraction.Slabs.Select(s => s with { BfId = Map(s.BfId) }).ToList();
        extraction.Stairs = extraction.Stairs.Select(s => s with { BfId = Map(s.BfId) }).ToList();
        extraction.Ceilings = extraction.Ceilings.Select(c => c with { BfId = Map(c.BfId) }).ToList();
        extraction.Furniture = extraction.Furniture.Select(f => f with { BfId = Map(f.BfId), RoomBfId = string.IsNullOrWhiteSpace(f.RoomBfId) ? f.RoomBfId : Map(f.RoomBfId) }).ToList();
        extraction.Fixtures = extraction.Fixtures.Select(f => f with { BfId = Map(f.BfId), RoomBfId = string.IsNullOrWhiteSpace(f.RoomBfId) ? f.RoomBfId : Map(f.RoomBfId) }).ToList();
    }

    private static void UnifyExteriorAndInteriorWallWidths(FloorExtraction extraction, JsonObject? defaults)
    {
        var extWalls = extraction.Walls
            .Where(w => string.Equals(w.Kind, "external", StringComparison.OrdinalIgnoreCase) && w.ThicknessIn > 0)
            .OrderBy(w => w.ThicknessIn)
            .ToList();

        double extDefault = defaults?["walls"]?["externalThicknessIn"]?.GetValue<double>() ?? 10.0;
        double extThick = extWalls.Count > 0
            ? Math.Round(extWalls[extWalls.Count / 2].ThicknessIn * 2.0) / 2.0 // nearest 0.5"
            : extDefault;
        extThick = Math.Clamp(extThick, 3.0, 24.0);
        // Rule: interior wall thickness is always EXACTLY half of the exterior wall thickness
        double intThick = Math.Round((extThick * 0.5) * 4.0) / 4.0;

        for (int i = 0; i < extraction.Walls.Count; i++)
        {
            var w = extraction.Walls[i];
            bool isExt = string.Equals(w.Kind, "external", StringComparison.OrdinalIgnoreCase);
            double target = isExt ? extThick : intThick;
            extraction.Walls[i] = w with
            {
                ThicknessIn = target,
                WallType = $"BF-CAD-{target:0.##}IN",
                BfCode = isExt ? "BF-EXT-9IN" : "BF-INT-4.5IN"
            };
        }
    }

    private static void EnforceExteriorOnlyWindows(FloorExtraction extraction)
    {
        var extWalls = extraction.Walls
            .Where(w => string.Equals(w.Kind, "external", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (extWalls.Count == 0) return;

        var extIds = extWalls.Select(w => w.BfId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var kept = new List<ExtractedOpening>(extraction.Openings.Count);
        foreach (var op in extraction.Openings)
        {
            if (!op.Kind.Equals("window", StringComparison.OrdinalIgnoreCase))
            {
                kept.Add(op);
                continue;
            }
            if (extIds.Contains(op.HostWallBfId))
            {
                kept.Add(op);
                continue;
            }
            // Try reassigning to nearest exterior wall within 2.5 ft; otherwise drop interior window
            var nearestExt = FindClosestWall(op.CenterFt, extWalls, 2.5);
            if (nearestExt is not null)
            {
                kept.Add(op with { HostWallBfId = nearestExt.BfId, CenterFt = ProjectOntoWall(op.CenterFt, nearestExt) });
            }
        }
        extraction.Openings = kept;
    }

    public static byte[] RenderCadPreviewPng(FloorExtraction extraction, ParsedCadDrawing? rawCad = null, double originXFt = 0, double originYFt = 0)
    {
        int w = Math.Clamp(extraction.ImageBoundsPx.Width, 640, 2000);
        int h = Math.Clamp(extraction.ImageBoundsPx.Height, 480, 1600);
        double pxPerFt = extraction.Scale.PixelsPerFoot > 0 ? extraction.Scale.PixelsPerFoot : 24.0;
        const int pad = 60;

        // Crisp architectural drafting white background so imported AutoCAD drawing is unmistakably visible
        var pixels = new byte[w * h * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 252; pixels[i + 1] = 253; pixels[i + 2] = 255; pixels[i + 3] = 255;
        }

        // Draw high-contrast ORIGINAL AutoCAD linework & arcs directly underneath Revit walls
        if (rawCad is not null)
        {
            foreach (var l in rawCad.Lines)
            {
                if (IsAnnotationLayer(l.Layer)) continue;
                int x1 = (int)Math.Round(pad + (l.StartFt.X - originXFt) * pxPerFt);
                int y1 = (int)Math.Round(pad + (l.StartFt.Y - originYFt) * pxPerFt);
                int x2 = (int)Math.Round(pad + (l.EndFt.X - originXFt) * pxPerFt);
                int y2 = (int)Math.Round(pad + (l.EndFt.Y - originYFt) * pxPerFt);
                bool isWall = IsWallLayer(l.Layer);
                bool isWin = IsWindowLayer(l.Layer);
                var (r, g, b) = isWall
                    ? ((byte)55, (byte)85, (byte)130)      // crisp blueprint blue for CAD walls
                    : isWin
                        ? ((byte)14, (byte)116, (byte)144) // teal for CAD windows
                        : ((byte)148, (byte)163, (byte)184); // subtle slate for CAD furniture/stairs/detail
                DrawLineThick(pixels, w, h, x1, y1, x2, y2, 0, r, g, b);
            }

            foreach (var arc in rawCad.Arcs)
            {
                if (IsAnnotationLayer(arc.Layer)) continue;
                DrawArcThin(pixels, w, h,
                    pad + (arc.CenterFt.X - originXFt) * pxPerFt,
                    pad + (arc.CenterFt.Y - originYFt) * pxPerFt,
                    arc.RadiusFt * pxPerFt,
                    arc.StartAngleDeg, arc.EndAngleDeg,
                    90, 145, 110);
            }
        }
        else
        {
            // Fallback preview when no raw CAD lines are supplied
            foreach (var wall in extraction.Walls)
            {
                int x1 = (int)Math.Round(pad + wall.StartFt.X * pxPerFt);
                int y1 = (int)Math.Round(pad + wall.StartFt.Y * pxPerFt);
                int x2 = (int)Math.Round(pad + wall.EndFt.X * pxPerFt);
                int y2 = (int)Math.Round(pad + wall.EndFt.Y * pxPerFt);
                DrawLineThick(pixels, w, h, x1, y1, x2, y2, 1, 90, 115, 150);
            }
        }

        return EncodeRgbaPng(pixels, w, h);
    }

    private static void DrawArcThin(byte[] px, int w, int h, double cx, double cy, double r, double a1Deg, double a2Deg, byte cr, byte cg, byte cb)
    {
        if (r < 2 || r > 800) return;
        double start = a1Deg * Math.PI / 180.0;
        double end = a2Deg * Math.PI / 180.0;
        double sweep = end - start;
        if (sweep <= 0) sweep += Math.PI * 2.0;
        if (sweep > Math.PI * 2.0) sweep = Math.PI * 2.0;
        int steps = Math.Clamp((int)Math.Ceiling(r * sweep), 8, 120);
        for (int i = 0; i <= steps; i++)
        {
            double ang = start + sweep * i / steps;
            int x = (int)Math.Round(cx + Math.Cos(ang) * r);
            int y = (int)Math.Round(cy + Math.Sin(ang) * r);
            if ((uint)x < (uint)w && (uint)y < (uint)h)
            {
                int idx = (y * w + x) * 4;
                px[idx] = cr; px[idx + 1] = cg; px[idx + 2] = cb; px[idx + 3] = 255;
            }
        }
    }

    private static byte[] EncodeRgbaPng(byte[] rgba, int width, int height)
    {
        using var ms = new MemoryStream();
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]); // PNG signature

        using (var ihdr = new MemoryStream())
        {
            WriteInt32BE(ihdr, width);
            WriteInt32BE(ihdr, height);
            ihdr.WriteByte(8); // bit depth
            ihdr.WriteByte(6); // RGBA
            ihdr.WriteByte(0); ihdr.WriteByte(0); ihdr.WriteByte(0);
            WritePngChunk(ms, "IHDR", ihdr.ToArray());
        }

        byte[] compressed;
        using (var raw = new MemoryStream())
        {
            for (int y = 0; y < height; y++)
            {
                raw.WriteByte(0); // filter type 0
                raw.Write(rgba, y * width * 4, width * 4);
            }
            using var zms = new MemoryStream();
            using (var zlib = new ZLibStream(zms, CompressionLevel.Fastest, leaveOpen: true))
            {
                var buf = raw.ToArray();
                zlib.Write(buf, 0, buf.Length);
            }
            compressed = zms.ToArray();
        }
        WritePngChunk(ms, "IDAT", compressed);
        WritePngChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream dst, string type, byte[] data)
    {
        WriteInt32BE(dst, data.Length);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        dst.Write(typeBytes, 0, 4);
        dst.Write(data, 0, data.Length);
        uint crc = Crc32(typeBytes, data);
        WriteInt32BE(dst, unchecked((int)crc));
    }

    private static void WriteInt32BE(Stream s, int val)
    {
        s.WriteByte((byte)((val >> 24) & 0xFF));
        s.WriteByte((byte)((val >> 16) & 0xFF));
        s.WriteByte((byte)((val >> 8) & 0xFF));
        s.WriteByte((byte)(val & 0xFF));
    }

    private static uint Crc32(byte[] typeBytes, byte[] data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in typeBytes) crc = UpdateCrc(crc, b);
        foreach (byte b in data) crc = UpdateCrc(crc, b);
        return crc ^ 0xFFFFFFFFu;
    }

    private static uint UpdateCrc(uint crc, byte b)
    {
        crc ^= b;
        for (int k = 0; k < 8; k++)
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        return crc;
    }

    private static void DrawLineThick(byte[] px, int w, int h, int x0, int y0, int x1, int y1, int halfWidth, byte r, byte g, byte b)
    {
        int steps = Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0));
        if (steps == 0) { FillRect(px, w, h, x0 - halfWidth, y0 - halfWidth, halfWidth * 2 + 1, halfWidth * 2 + 1, r, g, b); return; }
        for (int s = 0; s <= steps; s++)
        {
            int x = x0 + (x1 - x0) * s / steps;
            int y = y0 + (y1 - y0) * s / steps;
            FillRect(px, w, h, x - halfWidth, y - halfWidth, halfWidth * 2 + 1, halfWidth * 2 + 1, r, g, b);
        }
    }

    private static void FillRect(byte[] px, int w, int h, int rx, int ry, int rw, int rh, byte r, byte g, byte b)
    {
        for (int y = Math.Max(0, ry); y < Math.Min(h, ry + rh); y++)
        {
            for (int x = Math.Max(0, rx); x < Math.Min(w, rx + rw); x++)
            {
                int i = (y * w + x) * 4;
                px[i] = r; px[i + 1] = g; px[i + 2] = b; px[i + 3] = 255;
            }
        }
    }

    private static readonly string[] ExcludedNonWallLayerTokens =
    [
        "FURN", "STAIR", "DIM", "HATCH", "GRID", "TEXT", "ANNO", "SAN",
        "PLUMB", "ELEC", "EQUIP", "TILE", "FIXT", "DOOR", "WIN", "GLAZ",
        "SLAB", "ROOF", "SEC", "ELEV", "SYMB", "DEFPOINTS", "CENTER",
        "TITLE", "BORDER"
    ];

    private static readonly string[] AnnotationLayerTokens =
    [
        "DIM", "TEXT", "ANNO", "HATCH", "SYMB", "TITLE", "BORDER", "DEFPOINTS"
    ];

    private static bool IsExcludedNonWallLayer(string layer)
    {
        foreach (var token in ExcludedNonWallLayerTokens)
        {
            if (layer.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsNonOpeningLayer(string layer)
    {
        foreach (var token in ExcludedNonWallLayerTokens)
        {
            if (token is "DOOR" or "WIN" or "GLAZ") continue;
            if (layer.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsExcludedArcLayer(string layer)
    {
        foreach (var token in ExcludedNonWallLayerTokens)
        {
            if (token == "DOOR") continue;
            if (layer.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsAnnotationLayer(string layer)
    {
        foreach (var token in AnnotationLayerTokens)
        {
            if (layer.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsWallLayer(string layer) =>
        !IsExcludedNonWallLayer(layer) &&
        (layer.Contains("WALL", StringComparison.OrdinalIgnoreCase) ||
         layer.Contains("PART", StringComparison.OrdinalIgnoreCase) ||
         layer.Contains("STRUCT", StringComparison.OrdinalIgnoreCase));

    private static bool IsWindowLayer(string layer) =>
        !IsAnnotationLayer(layer) &&
        (layer.Contains("WIN", StringComparison.OrdinalIgnoreCase) ||
         layer.Contains("GLAZ", StringComparison.OrdinalIgnoreCase));

    private static bool IsDoorTag(string tagUpper)
    {
        if (tagUpper.Contains("DOOR", StringComparison.Ordinal))
            return true;
        // Match standalone token "DR" (e.g. A-DR, DR-01, DR_SINGLE, DR1) without matching DRAIN/DRESSER/WARDROBE
        var tokens = tagUpper.Split([' ', '-', '_', '/', '\\', '.', ':', ';', ','], StringSplitOptions.RemoveEmptyEntries);
        foreach (var tok in tokens)
        {
            if (tok == "DR" || (tok.StartsWith("DR", StringComparison.Ordinal) && tok.Length > 2 && char.IsDigit(tok[2])))
                return true;
        }
        return false;
    }

    private static Point2D ComputeDoorCenterFromHingeArc(CadArcEntity arc, ExtractedWall host)
    {
        var hinge = ProjectOntoWall(arc.CenterFt, host);
        double dx = host.EndFt.X - host.StartFt.X;
        double dy = host.EndFt.Y - host.StartFt.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-6) return hinge;

        double ux = dx / len, uy = dy / len;
        double rad1 = arc.StartAngleDeg * Math.PI / 180.0;
        double rad2 = arc.EndAngleDeg * Math.PI / 180.0;
        double dot1 = Math.Cos(rad1) * ux + Math.Sin(rad1) * uy;
        double dot2 = Math.Cos(rad2) * ux + Math.Sin(rad2) * uy;
        double bestDot = Math.Abs(dot1) >= Math.Abs(dot2) ? dot1 : dot2;

        if (Math.Abs(bestDot) >= 0.7)
        {
            double sign = bestDot >= 0 ? 1.0 : -1.0;
            var shifted = new Point2D(
                hinge.X + sign * (arc.RadiusFt / 2.0) * ux,
                hinge.Y + sign * (arc.RadiusFt / 2.0) * uy);
            return ProjectOntoWall(shifted, host);
        }

        return hinge;
    }

    private static bool AreParallelAndOverlapping(Point2D a1, Point2D a2, Point2D b1, Point2D b2, out double perpDist)
    {
        perpDist = double.MaxValue;
        double dx1 = a2.X - a1.X, dy1 = a2.Y - a1.Y;
        double len1 = Math.Sqrt(dx1 * dx1 + dy1 * dy1);
        double dx2 = b2.X - b1.X, dy2 = b2.Y - b1.Y;
        double len2 = Math.Sqrt(dx2 * dx2 + dy2 * dy2);
        if (len1 < 0.5 || len2 < 0.5) return false;

        double dot = Math.Abs((dx1 * dx2 + dy1 * dy2) / (len1 * len2));
        if (dot < 0.995) return false;

        // Perpendicular distance from b1 to line a1-a2
        perpDist = Math.Abs((b1.X - a1.X) * dy1 - (b1.Y - a1.Y) * dx1) / len1;
        // Check projection overlap along a1->a2
        double ux = dx1 / len1, uy = dy1 / len1;
        double p1 = (b1.X - a1.X) * ux + (b1.Y - a1.Y) * uy;
        double p2 = (b2.X - a1.X) * ux + (b2.Y - a1.Y) * uy;
        double minP = Math.Min(p1, p2), maxP = Math.Max(p1, p2);
        return Math.Min(len1, maxP) - Math.Max(0.0, minP) >= 0.75;
    }

    private static bool TryGetCollinearIntervalGap(
        ExtractedWall w1,
        ExtractedWall w2,
        double maxPerpFt,
        out Point2D gapP1,
        out Point2D gapP2,
        out Point2D farA,
        out Point2D farB,
        out double gapFt)
    {
        gapP1 = gapP2 = farA = farB = new Point2D(0, 0);
        gapFt = double.MaxValue;

        double dx1 = w1.EndFt.X - w1.StartFt.X, dy1 = w1.EndFt.Y - w1.StartFt.Y;
        double len1 = Math.Sqrt(dx1 * dx1 + dy1 * dy1);
        double dx2 = w2.EndFt.X - w2.StartFt.X, dy2 = w2.EndFt.Y - w2.StartFt.Y;
        double len2 = Math.Sqrt(dx2 * dx2 + dy2 * dy2);
        if (len1 < 0.25 || len2 < 0.25) return false;

        if (Math.Abs((dx1 * dx2 + dy1 * dy2) / (len1 * len2)) < 0.995)
            return false;

        double ux = dx1 / len1, uy = dy1 / len1;
        double perpStart = Math.Abs((w2.StartFt.X - w1.StartFt.X) * uy - (w2.StartFt.Y - w1.StartFt.Y) * ux);
        double perpEnd = Math.Abs((w2.EndFt.X - w1.StartFt.X) * uy - (w2.EndFt.Y - w1.StartFt.Y) * ux);
        if (perpStart > maxPerpFt || perpEnd > maxPerpFt)
            return false;

        double a0 = 0.0, a1 = len1;
        double bRaw0 = (w2.StartFt.X - w1.StartFt.X) * ux + (w2.StartFt.Y - w1.StartFt.Y) * uy;
        double bRaw1 = (w2.EndFt.X - w1.StartFt.X) * ux + (w2.EndFt.Y - w1.StartFt.Y) * uy;
        double b0 = Math.Min(bRaw0, bRaw1);
        double b1 = Math.Max(bRaw0, bRaw1);

        if (b0 > a1)
        {
            gapFt = b0 - a1;
            gapP1 = new Point2D(Math.Round(w1.StartFt.X + a1 * ux, 3), Math.Round(w1.StartFt.Y + a1 * uy, 3));
            gapP2 = new Point2D(Math.Round(w1.StartFt.X + b0 * ux, 3), Math.Round(w1.StartFt.Y + b0 * uy, 3));
        }
        else if (a0 > b1)
        {
            gapFt = a0 - b1;
            gapP1 = new Point2D(Math.Round(w1.StartFt.X + b1 * ux, 3), Math.Round(w1.StartFt.Y + b1 * uy, 3));
            gapP2 = new Point2D(Math.Round(w1.StartFt.X + a0 * ux, 3), Math.Round(w1.StartFt.Y + a0 * uy, 3));
        }
        else
        {
            gapFt = 0.0;
            double mid = (Math.Max(a0, b0) + Math.Min(a1, b1)) / 2.0;
            gapP1 = gapP2 = new Point2D(Math.Round(w1.StartFt.X + mid * ux, 3), Math.Round(w1.StartFt.Y + mid * uy, 3));
        }

        double minT = Math.Min(a0, b0);
        double maxT = Math.Max(a1, b1);
        farA = new Point2D(Math.Round(w1.StartFt.X + minT * ux, 3), Math.Round(w1.StartFt.Y + minT * uy, 3));
        farB = new Point2D(Math.Round(w1.StartFt.X + maxT * ux, 3), Math.Round(w1.StartFt.Y + maxT * uy, 3));
        return true;
    }

    private static bool HasWallInsideGap(List<ExtractedWall> walls, int idxA, int idxB, Point2D gapP1, Point2D gapP2)
    {
        double gx = gapP2.X - gapP1.X, gy = gapP2.Y - gapP1.Y;
        double gLen = Math.Sqrt(gx * gx + gy * gy);
        if (gLen < 1e-6) return false;

        for (int k = 0; k < walls.Count; k++)
        {
            if (k == idxA || k == idxB) continue;
            var wk = walls[k];

            // Reject if any wall passes strictly through the interior of the gap segment
            double dx = wk.EndFt.X - wk.StartFt.X, dy = wk.EndFt.Y - wk.StartFt.Y;
            double denom = gx * dy - gy * dx;
            if (Math.Abs(denom) > 1e-6)
            {
                double t = ((wk.StartFt.X - gapP1.X) * dy - (wk.StartFt.Y - gapP1.Y) * dx) / denom;
                double u = ((wk.StartFt.X - gapP1.X) * gy - (wk.StartFt.Y - gapP1.Y) * gx) / denom;
                if (t > 0.15 && t < 0.85 && u >= -0.05 && u <= 1.05)
                    return true;
            }
            else
            {
                // Collinear intermediate wall sitting between gapP1 and gapP2
                var midK = new Point2D((wk.StartFt.X + wk.EndFt.X) / 2.0, (wk.StartFt.Y + wk.EndFt.Y) / 2.0);
                if (GeometryValidator.PointToSegmentDistance(midK, gapP1, gapP2, out var tk) <= 0.35 && tk > 0.05 && tk < 0.95)
                    return true;
            }
        }
        return false;
    }

    private static ExtractedWall? FindClosestWall(Point2D pt, List<ExtractedWall> walls, double maxDistFt)
    {
        ExtractedWall? best = null;
        double bestD = maxDistFt;
        foreach (var w in walls)
        {
            var d = GeometryValidator.PointToSegmentDistance(pt, w.StartFt, w.EndFt, out _);
            if (d <= bestD) { bestD = d; best = w; }
        }
        return best;
    }

    private static Point2D ProjectOntoWall(Point2D pt, ExtractedWall w)
    {
        GeometryValidator.PointToSegmentDistance(pt, w.StartFt, w.EndFt, out var t);
        return new Point2D(
            Math.Round(w.StartFt.X + t * (w.EndFt.X - w.StartFt.X), 3),
            Math.Round(w.StartFt.Y + t * (w.EndFt.Y - w.StartFt.Y), 3));
    }

    private static string GetProp(List<(int C, string V)> props, int code, string fallback) =>
        props.FirstOrDefault(p => p.C == code).V ?? fallback;

    private static double GetDouble(List<(int C, string V)> props, int code, double fallback = 0.0)
    {
        var item = props.FirstOrDefault(p => p.C == code);
        return item.V is not null && double.TryParse(item.V, NumberStyles.Float, CultureInfo.InvariantCulture, out var val)
            ? val
            : fallback;
    }

    private static int GetInt(List<(int C, string V)> props, int code, int fallback = 0)
    {
        var item = props.FirstOrDefault(p => p.C == code);
        return item.V is not null && int.TryParse(item.V, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val)
            ? val
            : fallback;
    }

    private static string CleanMText(string raw) =>
        raw.Replace("\\P", " ").Replace("{", "").Replace("}", "").Trim();
}
