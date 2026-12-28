using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.IO;
using ACadSharp.Types.Units;
using Beamforge.Core.Models;

namespace Beamforge.Core.Cad;

public sealed record CadSheetSlice(
    int SheetIndex,
    string Title,
    double MinXFt,
    double MinYFt,
    double MaxXFt,
    double MaxYFt,
    IReadOnlyDictionary<string, int> LayerCounts,
    string ExtractedText,
    byte[] PreviewPngBytes,
    string SummaryJson);

public sealed record CadReadResult(
    ParsedCadDrawing Drawing,
    string UnitsLabel,
    string? UnitSystemHint,
    bool IsUnitless,
    IReadOnlyDictionary<string, int> LayerCounts,
    string ExtractedText,
    byte[] PreviewPngBytes,
    string SummaryJson,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<CadSheetSlice>? Sheets = null);

/// <summary>
/// Pure managed C# binary DWG &amp; DXF reader powered by ACadSharp (MIT License, zero Teigha DLLs).
/// Extracts vector entities (including nested INSERT blocks), layers, $INSUNITS, clean text/dimension
/// labels, detects framed sheets in Model Space, and renders Vision-ready high-contrast PNG previews.
/// </summary>
public static partial class ACadSharpDwgReader
{
    [GeneratedRegex(@"\{\\[^;]*;|\\[pP][xX][qQ][lcrjLCRJ][^;]*;|\\[A-Za-z][^;\\]*;|\\[pP]|\\~|\{|\}", RegexOptions.Compiled)]
    private static partial Regex MTextFormatRegex();

    public static CadReadResult ReadCadFile(string filePath)
    {
        var fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"CAD file not found: {fullPath}");

        var bytes = File.ReadAllBytes(fullPath);
        var ext = Path.GetExtension(fullPath).ToLowerInvariant();
        var warnings = new List<string>();

        CadDocument cadDoc;
        using (var ms = new MemoryStream(bytes))
        {
            if (ext == ".dwg" || AutoCadPlanParser.IsBinaryDwgHeader(bytes))
            {
                using var reader = new DwgReader(ms);
                reader.OnNotification += (_, e) =>
                {
                    if (warnings.Count < 12 && !string.IsNullOrWhiteSpace(e.Message))
                        warnings.Add(e.Message);
                };
                cadDoc = reader.Read();
            }
            else
            {
                using var reader = new DxfReader(ms);
                reader.OnNotification += (_, e) =>
                {
                    if (warnings.Count < 12 && !string.IsNullOrWhiteSpace(e.Message))
                        warnings.Add(e.Message);
                };
                cadDoc = reader.Read();
            }
        }

        return ConvertDocument(cadDoc, ext.TrimStart('.'), warnings);
    }

    public static CadReadResult ConvertDocument(CadDocument cadDoc, string sourceFormat, List<string>? warnings = null)
    {
        warnings ??= [];
        var (unitToFt, unitsLabel, unitSysHint, isUnitless) = ResolveInsUnits(cadDoc.Header.InsUnits);
        if (isUnitless)
        {
            warnings.Add("CAD $INSUNITS is Unitless (0); coordinates kept in drawing units — confirm units before building.");
        }

        var drawing = new ParsedCadDrawing { SourceFormat = sourceFormat };
        var layerCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var textSnippets = new List<string>();

        void BumpLayer(string layer)
        {
            var lk = string.IsNullOrWhiteSpace(layer) ? "0" : layer.Trim();
            layerCounts[lk] = layerCounts.TryGetValue(lk, out var c) ? c + 1 : 1;
        }

        void Collect(
            IEnumerable<Entity> entities,
            double tx, double ty, double rotRad, double sx, double sy,
            string? inheritedLayer,
            int depth,
            HashSet<string> activeBlocks)
        {
            if (depth > 3) return;
            double cosR = Math.Cos(rotRad);
            double sinR = Math.Sin(rotRad);

            Point2D Xform(double lx, double ly)
            {
                double x0 = lx * sx;
                double y0 = ly * sy;
                double rx = x0 * cosR - y0 * sinR + tx;
                double ry = x0 * sinR + y0 * cosR + ty;
                return new Point2D(rx * unitToFt, ry * unitToFt);
            }

            foreach (var ent in entities)
            {
                var layer = ent.Layer?.Name ?? "0";
                if (layer == "0" && !string.IsNullOrWhiteSpace(inheritedLayer))
                    layer = inheritedLayer;
                BumpLayer(layer);

                switch (ent)
                {
                    case Line ln:
                    {
                        var p0 = Xform(ln.StartPoint.X, ln.StartPoint.Y);
                        var p1 = Xform(ln.EndPoint.X, ln.EndPoint.Y);
                        drawing.Lines.Add(new CadLineEntity(layer, p0, p1));
                        break;
                    }
                    case LwPolyline lwp:
                    {
                        var verts = lwp.Vertices;
                        if (verts.Count >= 2)
                        {
                            for (int i = 0; i + 1 < verts.Count; i++)
                                drawing.Lines.Add(new CadLineEntity(layer, Xform(verts[i].Location.X, verts[i].Location.Y), Xform(verts[i + 1].Location.X, verts[i + 1].Location.Y)));
                            if (lwp.IsClosed && verts.Count >= 3)
                                drawing.Lines.Add(new CadLineEntity(layer, Xform(verts[^1].Location.X, verts[^1].Location.Y), Xform(verts[0].Location.X, verts[0].Location.Y)));
                        }
                        break;
                    }
                    case Polyline2D p2d:
                    {
                        var verts = p2d.Vertices.ToList();
                        if (verts.Count >= 2)
                        {
                            for (int i = 0; i + 1 < verts.Count; i++)
                                drawing.Lines.Add(new CadLineEntity(layer, Xform(verts[i].Location.X, verts[i].Location.Y), Xform(verts[i + 1].Location.X, verts[i + 1].Location.Y)));
                            if (p2d.IsClosed && verts.Count >= 3)
                                drawing.Lines.Add(new CadLineEntity(layer, Xform(verts[^1].Location.X, verts[^1].Location.Y), Xform(verts[0].Location.X, verts[0].Location.Y)));
                        }
                        break;
                    }
                    case Arc arc:
                    {
                        var c = Xform(arc.Center.X, arc.Center.Y);
                        var r = Math.Abs(arc.Radius * Math.Max(Math.Abs(sx), Math.Abs(sy)) * unitToFt);
                        double a1 = (arc.StartAngle + rotRad) * 180.0 / Math.PI;
                        double a2 = (arc.EndAngle + rotRad) * 180.0 / Math.PI;
                        drawing.Arcs.Add(new CadArcEntity(layer, c, r, a1, a2));
                        break;
                    }
                    case Circle cir:
                    {
                        var c = Xform(cir.Center.X, cir.Center.Y);
                        var r = Math.Abs(cir.Radius * Math.Max(Math.Abs(sx), Math.Abs(sy)) * unitToFt);
                        drawing.Arcs.Add(new CadArcEntity(layer, c, r, 0.0, 360.0));
                        break;
                    }
                    case TextEntity te:
                    {
                        var clean = CleanCadText(te.Value);
                        if (!string.IsNullOrWhiteSpace(clean))
                        {
                            var pt = Xform(te.InsertPoint.X, te.InsertPoint.Y);
                            drawing.Texts.Add(new CadTextEntity(layer, clean, pt));
                            if (textSnippets.Count < 400) textSnippets.Add(clean);
                        }
                        break;
                    }
                    case MText mt:
                    {
                        var clean = CleanCadText(mt.Value);
                        if (!string.IsNullOrWhiteSpace(clean))
                        {
                            var pt = Xform(mt.InsertPoint.X, mt.InsertPoint.Y);
                            drawing.Texts.Add(new CadTextEntity(layer, clean, pt));
                            if (textSnippets.Count < 400) textSnippets.Add(clean);
                        }
                        break;
                    }
                    case Dimension dim:
                    {
                        var raw = !string.IsNullOrWhiteSpace(dim.Text) && dim.Text != "<>"
                            ? CleanCadText(dim.Text)
                            : Math.Round(dim.Measurement, 2).ToString(CultureInfo.InvariantCulture);
                        if (!string.IsNullOrWhiteSpace(raw))
                        {
                            var pt = Xform(dim.TextMiddlePoint.X, dim.TextMiddlePoint.Y);
                            drawing.Texts.Add(new CadTextEntity(layer, raw, pt));
                            if (textSnippets.Count < 400) textSnippets.Add(raw);
                        }
                        break;
                    }
                    case Insert ins:
                    {
                        var blkName = ins.Block?.Name ?? "";
                        var insPt = Xform(ins.InsertPoint.X, ins.InsertPoint.Y);
                        drawing.Inserts.Add(new CadInsertEntity(
                            layer, blkName, insPt,
                            ins.Rotation * 180.0 / Math.PI,
                            ins.XScale, ins.YScale));
                        if (!string.IsNullOrWhiteSpace(blkName) &&
                            ins.Block?.Entities is not null &&
                            activeBlocks.Add(blkName))
                        {
                            try
                            {
                                double nextTx = tx + (ins.InsertPoint.X * sx * cosR - ins.InsertPoint.Y * sy * sinR);
                                double nextTy = ty + (ins.InsertPoint.X * sx * sinR + ins.InsertPoint.Y * sy * cosR);
                                Collect(
                                    ins.Block.Entities,
                                    nextTx, nextTy,
                                    rotRad + ins.Rotation,
                                    sx * ins.XScale, sy * ins.YScale,
                                    layer, depth + 1, activeBlocks);
                            }
                            finally
                            {
                                activeBlocks.Remove(blkName);
                            }
                        }
                        break;
                    }
                }
            }
        }

        Collect(cadDoc.Entities, 0, 0, 0, 1, 1, null, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        // Detect framed drawing sheets in Model Space (e.g. A1/A0 sheets laid out side-by-side)
        var sheetSlices = BuildModelSpaceSheets(cadDoc.Entities, drawing, unitToFt, sourceFormat, unitsLabel, unitSysHint, isUnitless);

        var previewPng = sheetSlices.Count > 0
            ? sheetSlices[0].PreviewPngBytes
            : RenderDwgPreviewPng(drawing, width: 1600, height: 1200);
        var extractedText = string.Join(" | ", textSnippets.Distinct(StringComparer.OrdinalIgnoreCase));
        if (layerCounts.Count > 0)
        {
            var topLayers = string.Join(", ", layerCounts.OrderByDescending(kv => kv.Value).Take(16).Select(kv => $"{kv.Key}:{kv.Value}"));
            extractedText = string.IsNullOrWhiteSpace(extractedText)
                ? $"LAYERS[{topLayers}]"
                : $"{extractedText} | LAYERS[{topLayers}]";
        }

        var prioritizedLines = drawing.Lines
            .OrderBy(l => (l.Layer ?? "").Contains("GRID", StringComparison.OrdinalIgnoreCase) || (l.Layer ?? "").Contains("AXIS", StringComparison.OrdinalIgnoreCase) ? 0
                : (l.Layer ?? "").Contains("COL", StringComparison.OrdinalIgnoreCase) || (l.Layer ?? "").Contains("WALL", StringComparison.OrdinalIgnoreCase)
                || (l.Layer ?? "").Contains("BEAM", StringComparison.OrdinalIgnoreCase) || (l.Layer ?? "").Contains("SLAB", StringComparison.OrdinalIgnoreCase)
                || (l.Layer ?? "").Contains("FOOT", StringComparison.OrdinalIgnoreCase) ? 1 : 2)
            .Take(10000);
        var prioritizedTexts = drawing.Texts
            .OrderBy(t => (t.Layer ?? "").Contains("GRID", StringComparison.OrdinalIgnoreCase) || (t.Layer ?? "").Contains("AXIS", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .Take(2000);
        var summaryObj = new
        {
            sourceFormat,
            unitsLabel,
            unitSystemHint = unitSysHint,
            isUnitless,
            sheetCount = sheetSlices.Count > 0 ? sheetSlices.Count : 1,
            counts = new
            {
                lines = drawing.Lines.Count,
                arcs = drawing.Arcs.Count,
                inserts = drawing.Inserts.Count,
                texts = drawing.Texts.Count,
                layers = layerCounts.Count,
            },
            layers = layerCounts,
            lines = prioritizedLines.Select(l => new { layer = l.Layer, s = new { x = Math.Round(l.StartFt.X, 4), y = Math.Round(l.StartFt.Y, 4) }, e = new { x = Math.Round(l.EndFt.X, 4), y = Math.Round(l.EndFt.Y, 4) } }),
            arcs = drawing.Arcs.Take(2000).Select(a => new { layer = a.Layer, c = new { x = Math.Round(a.CenterFt.X, 4), y = Math.Round(a.CenterFt.Y, 4) }, r = Math.Round(a.RadiusFt, 4), a1 = Math.Round(a.StartAngleDeg, 1), a2 = Math.Round(a.EndAngleDeg, 1) }),
            inserts = drawing.Inserts.Take(2000).Select(i => new { layer = i.Layer, block = i.BlockName, p = new { x = Math.Round(i.PositionFt.X, 4), y = Math.Round(i.PositionFt.Y, 4) }, rot = Math.Round(i.RotationDeg, 1) }),
            texts = prioritizedTexts.Select(t => new { layer = t.Layer, text = t.Text, p = new { x = Math.Round(t.PositionFt.X, 4), y = Math.Round(t.PositionFt.Y, 4) } }),
        };

        return new CadReadResult(
            drawing,
            unitsLabel,
            unitSysHint,
            isUnitless,
            layerCounts,
            extractedText,
            previewPng,
            JsonSerializer.Serialize(summaryObj),
            warnings,
            sheetSlices);
    }

    private sealed record SheetRect(double MinX, double MinY, double MaxX, double MaxY)
    {
        public double W => MaxX - MinX;
        public double H => MaxY - MinY;
        public double Area => W * H;
        public double Cx => 0.5 * (MinX + MaxX);
        public double Cy => 0.5 * (MinY + MaxY);
    }

    private static List<CadSheetSlice> BuildModelSpaceSheets(
        IEnumerable<Entity> modelEntities,
        ParsedCadDrawing fullDrawing,
        double unitToFt,
        string sourceFormat,
        string unitsLabel,
        string? unitSysHint,
        bool isUnitless)
    {
        var candidates = new List<SheetRect>();
        foreach (var e in modelEntities)
        {
            if (e is LwPolyline lp && lp.IsClosed && lp.Vertices.Count == 4)
            {
                double x0 = double.MaxValue, x1 = double.MinValue, y0 = double.MaxValue, y1 = double.MinValue;
                foreach (var v in lp.Vertices)
                {
                    double vx = v.Location.X * unitToFt;
                    double vy = v.Location.Y * unitToFt;
                    if (vx < x0) x0 = vx; if (vx > x1) x1 = vx;
                    if (vy < y0) y0 = vy; if (vy > y1) y1 = vy;
                }
                double w = x1 - x0, h = y1 - y0;
                double aspect = h > 0.1 ? w / h : 0;
                // Sheet frame range: covers A4..A0 across scales 1:20..1:200 & imperial D/E sheets
                if (w >= 40.0 && w <= 800.0 && h >= 30.0 && h <= 600.0 && aspect >= 0.5 && aspect <= 2.5)
                    candidates.Add(new SheetRect(x0, y0, x1, y1));
            }
        }
        if (candidates.Count == 0) return [];

        // Deduplicate concentric/nested sheet borders (keep outermost border per sheet)
        var deduped = new List<SheetRect>();
        foreach (var rc in candidates.OrderByDescending(r => r.Area))
        {
            bool nested = false;
            foreach (var kept in deduped)
            {
                double ix0 = Math.Max(rc.MinX, kept.MinX), iy0 = Math.Max(rc.MinY, kept.MinY);
                double ix1 = Math.Min(rc.MaxX, kept.MaxX), iy1 = Math.Min(rc.MaxY, kept.MaxY);
                if (ix1 > ix0 && iy1 > iy0)
                {
                    double inter = (ix1 - ix0) * (iy1 - iy0);
                    if (inter >= 0.72 * rc.Area)
                    {
                        nested = true;
                        break;
                    }
                }
            }
            if (!nested) deduped.Add(rc);
        }

        // Filter out empty boxes & build per-sheet drawing slices
        var populated = new List<(SheetRect Rect, ParsedCadDrawing Sub, Dictionary<string, int> Layers)>();
        foreach (var rc in deduped)
        {
            var padX = 2.0; var padY = 2.0;
            bool InRect(Point2D p) => p.X >= rc.MinX - padX && p.X <= rc.MaxX + padX && p.Y >= rc.MinY - padY && p.Y <= rc.MaxY + padY;
            var sub = new ParsedCadDrawing { SourceFormat = sourceFormat };
            var lyr = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            void Bump(string l)
            {
                var lk = string.IsNullOrWhiteSpace(l) ? "0" : l.Trim();
                lyr[lk] = lyr.TryGetValue(lk, out var c) ? c + 1 : 1;
            }
            foreach (var ln in fullDrawing.Lines)
            {
                if (InRect(ln.StartFt) || InRect(ln.EndFt))
                {
                    sub.Lines.Add(ln);
                    Bump(ln.Layer);
                }
            }
            if (sub.Lines.Count < 25) continue;
            foreach (var ar in fullDrawing.Arcs)
            {
                if (InRect(ar.CenterFt))
                {
                    sub.Arcs.Add(ar);
                    Bump(ar.Layer);
                }
            }
            foreach (var ins in fullDrawing.Inserts)
            {
                if (InRect(ins.PositionFt))
                    sub.Inserts.Add(ins);
            }
            foreach (var tx in fullDrawing.Texts)
            {
                if (InRect(tx.PositionFt))
                    sub.Texts.Add(tx);
            }
            populated.Add((rc, sub, lyr));
        }

        if (populated.Count == 0) return [];

        // Order sheets naturally: top-to-bottom rows (grouped by Y within 40% height), then left-to-right
        double avgH = populated.Average(x => x.Rect.H);
        var ordered = populated
            .OrderByDescending(x => Math.Round(x.Rect.Cy / Math.Max(20.0, avgH * 0.45)))
            .ThenBy(x => x.Rect.Cx)
            .ToList();

        var result = new List<CadSheetSlice>();
        for (int i = 0; i < ordered.Count; i++)
        {
            var (rc, sub, lyr) = ordered[i];
            var sheetTexts = sub.Texts.Select(t => t.Text).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var title = DeriveSheetTitle(sheetTexts, i + 1);
            var extText = string.Join(" | ", sheetTexts.Take(250));
            if (lyr.Count > 0)
            {
                var topL = string.Join(", ", lyr.OrderByDescending(kv => kv.Value).Take(12).Select(kv => $"{kv.Key}:{kv.Value}"));
                extText = string.IsNullOrWhiteSpace(extText) ? $"LAYERS[{topL}]" : $"{extText} | LAYERS[{topL}]";
            }
            var png = RenderDwgPreviewPng(sub, width: 1600, height: 1130, explicitBounds: (rc.MinX, rc.MinY, rc.MaxX, rc.MaxY));
            var subPrioritizedLines = sub.Lines
                .OrderBy(l => (l.Layer ?? "").Contains("GRID", StringComparison.OrdinalIgnoreCase) || (l.Layer ?? "").Contains("AXIS", StringComparison.OrdinalIgnoreCase) ? 0
                    : (l.Layer ?? "").Contains("COL", StringComparison.OrdinalIgnoreCase) || (l.Layer ?? "").Contains("WALL", StringComparison.OrdinalIgnoreCase)
                    || (l.Layer ?? "").Contains("BEAM", StringComparison.OrdinalIgnoreCase) || (l.Layer ?? "").Contains("SLAB", StringComparison.OrdinalIgnoreCase)
                    || (l.Layer ?? "").Contains("FOOT", StringComparison.OrdinalIgnoreCase) ? 1 : 2)
                .Take(8000);
            var subPrioritizedTexts = sub.Texts
                .OrderBy(t => (t.Layer ?? "").Contains("GRID", StringComparison.OrdinalIgnoreCase) || (t.Layer ?? "").Contains("AXIS", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .Take(1500);
            var summary = JsonSerializer.Serialize(new
            {
                sourceFormat,
                unitsLabel,
                unitSystemHint = unitSysHint,
                isUnitless,
                sheetIndex = i + 1,
                sheetTitle = title,
                boundsFt = new { minX = Math.Round(rc.MinX, 3), minY = Math.Round(rc.MinY, 3), maxX = Math.Round(rc.MaxX, 3), maxY = Math.Round(rc.MaxY, 3) },
                counts = new { lines = sub.Lines.Count, arcs = sub.Arcs.Count, inserts = sub.Inserts.Count, texts = sub.Texts.Count, layers = lyr.Count },
                layers = lyr,
                lines = subPrioritizedLines.Select(l => new { layer = l.Layer, s = new { x = Math.Round(l.StartFt.X - rc.MinX, 4), y = Math.Round(l.StartFt.Y - rc.MinY, 4) }, e = new { x = Math.Round(l.EndFt.X - rc.MinX, 4), y = Math.Round(l.EndFt.Y - rc.MinY, 4) } }),
                arcs = sub.Arcs.Take(1500).Select(a => new { layer = a.Layer, c = new { x = Math.Round(a.CenterFt.X - rc.MinX, 4), y = Math.Round(a.CenterFt.Y - rc.MinY, 4) }, r = Math.Round(a.RadiusFt, 4), a1 = Math.Round(a.StartAngleDeg, 1), a2 = Math.Round(a.EndAngleDeg, 1) }),
                texts = subPrioritizedTexts.Select(t => new { layer = t.Layer, text = t.Text, p = new { x = Math.Round(t.PositionFt.X - rc.MinX, 4), y = Math.Round(t.PositionFt.Y - rc.MinY, 4) } }),
            });
            result.Add(new CadSheetSlice(i + 1, title, rc.MinX, rc.MinY, rc.MaxX, rc.MaxY, lyr, extText, png, summary));
        }
        return result;
    }

    private static string DeriveSheetTitle(List<string> texts, int sheetIndex)
    {
        var viewTitles = new List<string>();
        foreach (var t in texts)
        {
            var u = t.ToUpperInvariant().Trim();
            if (u.Length < 4 || u.Length > 42) continue;
            if (u.Contains("AS PER") || u.Contains("RAILING") || u.Contains("DETAIL OF") || u.Contains("CHANGE IN")) continue;
            if (u.Contains("FLOOR PLAN") || u == "ROOF PLAN" || u.Contains("FOUNDATION PLAN") || u.Contains("FRAMING PLAN")
                || u == "PLANS" || u == "ELEVATIONS" || u == "SECTIONS" || u == "ROOF PLAN & SECTIONS"
                || Regex.IsMatch(u, @"^(ELEVATION|SECTION)\s+[A-Z0-9'\-]+$"))
            {
                if (!viewTitles.Contains(t.Trim(), StringComparer.OrdinalIgnoreCase))
                    viewTitles.Add(t.Trim());
            }
        }
        if (viewTitles.Count == 0) return $"Sheet {sheetIndex}";
        var specific = viewTitles.Where(v =>
            !v.Equals("PLANS", StringComparison.OrdinalIgnoreCase) &&
            !v.Equals("ELEVATIONS", StringComparison.OrdinalIgnoreCase) &&
            !v.Equals("SECTIONS", StringComparison.OrdinalIgnoreCase) &&
            !v.Equals("ROOF PLAN & SECTIONS", StringComparison.OrdinalIgnoreCase)).ToList();
        var chosen = specific.Count > 0 ? specific : viewTitles;
        var joined = string.Join(" & ", chosen.Take(2));
        return joined.Length > 52 ? joined[..52].TrimEnd() : joined;
    }

    private static (double UnitToFt, string Label, string? SystemHint, bool IsUnitless) ResolveInsUnits(UnitsType units) => units switch
    {
        UnitsType.Inches => (1.0 / 12.0, "in", "imperial-ft", false),
        UnitsType.Feet => (1.0, "ft", "imperial-ft", false),
        UnitsType.Millimeters => (1.0 / 304.8, "mm", "metric-mm", false),
        UnitsType.Centimeters => (1.0 / 30.48, "cm", "metric-mm", false),
        UnitsType.Meters => (1.0 / 0.3048, "m", "metric-mm", false),
        _ => (1.0, "unitless", null, true),
    };

    private static string CleanCadText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = MTextFormatRegex().Replace(raw, " ");
        s = s.Replace("%%P", "+/-").Replace("%%p", "+/-")
             .Replace("%%D", "DEG").Replace("%%d", "DEG")
             .Replace("%%C", "DIA").Replace("%%c", "DIA");
        s = Regex.Replace(s, @"\bxq[lcrj];", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s;
    }

    /// <summary>
    /// Renders a high-contrast, Y-up PNG preview tailored for both human Assign previews and Gemini Vision
    /// extraction of grids, columns, beams, walls, slabs, footings, and embedded text labels.
    /// Automatically rejects stray far-outlier coordinates (0.5%..99.5% core bounds) unless explicitBounds are supplied.
    /// </summary>
    public static byte[] RenderDwgPreviewPng(
        ParsedCadDrawing cad,
        int width = 1600,
        int height = 1200,
        (double MinX, double MinY, double MaxX, double MaxY)? explicitBounds = null)
    {
        double minX, maxX, minY, maxY;
        if (explicitBounds.HasValue)
        {
            minX = explicitBounds.Value.MinX;
            minY = explicitBounds.Value.MinY;
            maxX = explicitBounds.Value.MaxX;
            maxY = explicitBounds.Value.MaxY;
        }
        else
        {
            var xs = new List<double>();
            var ys = new List<double>();
            foreach (var l in cad.Lines)
            {
                if ((l.Layer ?? "").Equals("Defpoints", StringComparison.OrdinalIgnoreCase)) continue;
                xs.Add(l.StartFt.X); xs.Add(l.EndFt.X);
                ys.Add(l.StartFt.Y); ys.Add(l.EndFt.Y);
            }
            if (xs.Count == 0)
            {
                foreach (var t in cad.Texts) { xs.Add(t.PositionFt.X); ys.Add(t.PositionFt.Y); }
            }
            if (xs.Count >= 100)
            {
                xs.Sort();
                ys.Sort();
                minX = xs[(int)(0.005 * (xs.Count - 1))];
                maxX = xs[(int)(0.995 * (xs.Count - 1))];
                minY = ys[(int)(0.005 * (ys.Count - 1))];
                maxY = ys[(int)(0.995 * (ys.Count - 1))];
            }
            else if (xs.Count > 0)
            {
                minX = xs.Min(); maxX = xs.Max();
                minY = ys.Min(); maxY = ys.Max();
            }
            else
            {
                minX = 0; maxX = 40; minY = 0; maxY = 30;
            }
        }
        double spanX = Math.Max(1.0, maxX - minX);
        double spanY = Math.Max(1.0, maxY - minY);

        const int pad = 50;
        double scale = Math.Min((width - pad * 2) / spanX, (height - pad * 2) / spanY);
        double drawW = spanX * scale, drawH = spanY * scale;
        double offX = (width - drawW) * 0.5;
        double offY = (height - drawH) * 0.5;
        int ToX(double wx) => (int)Math.Round(offX + (wx - minX) * scale);
        int ToY(double wy) => (int)Math.Round(height - offY - (wy - minY) * scale); // Y-up Revit plan orientation!

        var px = new byte[width * height * 4];
        for (int i = 0; i < px.Length; i += 4)
        {
            px[i] = 255; px[i + 1] = 255; px[i + 2] = 255; px[i + 3] = 255;
        }

        // Layer-aware Z-ordered drawing so walls never hide beams or columns:
        //   0=slab/furn/hatch/other -> 1=grid -> 2=footing -> 3=wall -> 4=beam (dashed orange on top) -> 5=door/window -> 6=column (top!)
        static int LayerOrder(string layer)
        {
            var up = (layer ?? "").ToUpperInvariant();
            if (up.Contains("HATCH") || up.Contains("FURN") || up.Contains("FIXT")) return 0;
            if (up.Contains("SLAB") || up.Contains("FLOR")) return 0;
            if (up.Contains("GRID") || up.Contains("AXIS")) return 1;
            if (up.Contains("FNDN") || up.Contains("FOOT")) return 2;
            if (up.Contains("WALL")) return 3;
            if (up.Contains("BEAM") || up.Contains("FRAM")) return 4;
            if (up.Contains("DOOR") || up.Contains("GLAZ") || up.Contains("WIND") || up.Contains("WIN")) return 5;
            if (up.Contains("COL") || up.Contains("PIER")) return 6;
            return 1;
        }

        double clipPadX = spanX * 0.08, clipPadY = spanY * 0.08;
        bool InsideView(Point2D p) => p.X >= minX - clipPadX && p.X <= maxX + clipPadX && p.Y >= minY - clipPadY && p.Y <= maxY + clipPadY;

        foreach (var l in cad.Lines.OrderBy(x => LayerOrder(x.Layer)))
        {
            var up = (l.Layer ?? "").ToUpperInvariant();
            if (up == "DEFPOINTS") continue;
            if (!InsideView(l.StartFt) && !InsideView(l.EndFt)) continue;
            byte r = 70, g = 80, b = 95;
            int hw = 0;
            bool dashed = false;
            if (up.Contains("GRID") || up.Contains("AXIS")) { r = 205; g = 50; b = 50; hw = 0; dashed = true; }
            else if (up.Contains("HATCH") || up.Contains("FURN") || up.Contains("FIXT")) { r = 185; g = 192; b = 200; hw = 0; }
            else if (up.Contains("DIM")) { r = 130; g = 140; b = 155; hw = 0; }
            else if (up.Contains("FNDN") || up.Contains("FOOT")) { r = 25; g = 130; b = 65; hw = 1; }
            else if (up.Contains("COL") || up.Contains("PIER")) { r = 15; g = 15; b = 25; hw = 1; }
            else if (up.Contains("BEAM") || up.Contains("FRAM")) { r = 215; g = 110; b = 15; hw = 1; dashed = true; }
            else if (up.Contains("WALL")) { r = 22; g = 52; b = 115; hw = 1; }
            else if (up.Contains("SLAB") || up.Contains("FLOR")) { r = 140; g = 160; b = 185; hw = 0; }
            else if (up.Contains("DOOR")) { r = 0; g = 140; b = 130; hw = 0; }
            else if (up.Contains("GLAZ") || up.Contains("WIND") || up.Contains("WIN")) { r = 0; g = 160; b = 210; hw = 0; }
            else if (up.Contains("STAIR") || up.Contains("RAIL")) { r = 115; g = 85; b = 145; hw = 0; }
            DrawLine(px, width, height, ToX(l.StartFt.X), ToY(l.StartFt.Y), ToX(l.EndFt.X), ToY(l.EndFt.Y), hw, r, g, b, dashed);
        }

        foreach (var a in cad.Arcs)
        {
            var up = (a.Layer ?? "").ToUpperInvariant();
            if (up == "DEFPOINTS") continue;
            if (!InsideView(a.CenterFt)) continue;
            byte r = 60, g = 90, b = 110;
            if (up.Contains("GRID") || up.Contains("AXIS")) { r = 205; g = 50; b = 50; }
            else if (up.Contains("COL")) { r = 15; g = 15; b = 25; }
            else if (up.Contains("DOOR")) { r = 0; g = 140; b = 130; }
            DrawArc(px, width, height, ToX(a.CenterFt.X), ToY(a.CenterFt.Y), a.RadiusFt * scale, -a.EndAngleDeg, -a.StartAngleDeg, r, g, b);
        }

        // Draw crisp bitmap labels prioritizing grid bubbles, view titles, and level notes!
        static int TextPriority(CadTextEntity t)
        {
            var upLayer = (t.Layer ?? "").ToUpperInvariant();
            var upTxt = (t.Text ?? "").ToUpperInvariant();
            if (upLayer.Contains("GRID") || upLayer.Contains("AXIS")) return 0;
            if (upTxt.Contains("PLAN") || upTxt.Contains("ELEVATION") || upTxt.Contains("SECTION") || upTxt.Contains("LVL")) return 1;
            if (upLayer.Contains("TEXT") || upLayer.Contains("TXT")) return 2;
            return 3;
        }
        foreach (var t in cad.Texts.Where(x => InsideView(x.PositionFt)).OrderBy(TextPriority).Take(450))
        {
            int tx = ToX(t.PositionFt.X);
            int ty = ToY(t.PositionFt.Y);
            var label = t.Text.Length > 80 ? t.Text[..80] : t.Text;
            var up = (t.Layer ?? "").ToUpperInvariant();
            var upT = label.ToUpperInvariant();
            bool isGrid = up.Contains("GRID") || up.Contains("AXIS") || (label.Length <= 2 && (char.IsLetterOrDigit(label[0])));
            bool isTitle = upT.Contains("FLOOR PLAN") || upT == "ROOF PLAN" || upT.StartsWith("ELEVATION ") || upT.StartsWith("SECTION ");
            int tScale = isTitle ? 2 : (isGrid ? 2 : 1);
            byte tr = isGrid ? (byte)190 : (isTitle ? (byte)15 : (byte)30);
            byte tg = isGrid ? (byte)20 : (isTitle ? (byte)35 : (byte)35);
            byte tb = isGrid ? (byte)20 : (isTitle ? (byte)120 : (byte)50);
            DrawBitmapString(px, width, height, tx, ty - 7, upT, tScale, tr, tg, tb);
        }

        return EncodePng(px, width, height);
    }

    private static void DrawLine(byte[] px, int w, int h, int x0, int y0, int x1, int y1, int hw, byte r, byte g, byte b, bool dashed)
    {
        int steps = Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0));
        if (steps == 0) return;
        for (int i = 0; i <= steps; i++)
        {
            if (dashed && ((i / 8) % 2 == 1)) continue;
            int cx = x0 + (x1 - x0) * i / steps;
            int cy = y0 + (y1 - y0) * i / steps;
            for (int dy = -hw; dy <= hw; dy++)
                for (int dx = -hw; dx <= hw; dx++)
                {
                    int x = cx + dx, y = cy + dy;
                    if ((uint)x < (uint)w && (uint)y < (uint)h)
                    {
                        int idx = (y * w + x) * 4;
                        px[idx] = r; px[idx + 1] = g; px[idx + 2] = b; px[idx + 3] = 255;
                    }
                }
        }
    }

    private static void DrawArc(byte[] px, int w, int h, int cx, int cy, double rad, double a1Deg, double a2Deg, byte r, byte g, byte b)
    {
        if (rad < 1.5 || rad > 1200) return;
        double s = a1Deg * Math.PI / 180.0;
        double e = a2Deg * Math.PI / 180.0;
        double sweep = e - s;
        if (sweep <= 0) sweep += Math.PI * 2.0;
        if (sweep > Math.PI * 2.0) sweep = Math.PI * 2.0;
        int steps = Math.Clamp((int)Math.Ceiling(rad * sweep * 1.2), 12, 180);
        for (int i = 0; i <= steps; i++)
        {
            double ang = s + sweep * i / steps;
            int x = (int)Math.Round(cx + Math.Cos(ang) * rad);
            int y = (int)Math.Round(cy + Math.Sin(ang) * rad);
            for (int dy = 0; dy <= 1; dy++)
                for (int dx = 0; dx <= 1; dx++)
                {
                    int xx = x + dx, yy = y + dy;
                    if ((uint)xx < (uint)w && (uint)yy < (uint)h)
                    {
                        int idx = (yy * w + xx) * 4;
                        px[idx] = r; px[idx + 1] = g; px[idx + 2] = b; px[idx + 3] = 255;
                    }
                }
        }
    }

    // Minimal 3x5 uppercase glyph table so labels stay readable in PNG previews with zero font dependencies
    private static readonly Dictionary<char, string> Glyphs = new()
    {
        ['A'] = "010101111101101", ['B'] = "110101110101110", ['C'] = "011100100100011",
        ['D'] = "110101101101110", ['E'] = "111100110100111", ['F'] = "111100110100100",
        ['G'] = "011100101101011", ['H'] = "101101111101101", ['I'] = "111010010010111",
        ['J'] = "001001001101010", ['K'] = "101101110101101", ['L'] = "100100100100111",
        ['M'] = "101111111101101", ['N'] = "110101101101101", ['O'] = "010101101101010",
        ['P'] = "110101110100100", ['Q'] = "010101101111011", ['R'] = "110101110101101",
        ['S'] = "011100010001110", ['T'] = "111010010010010", ['U'] = "101101101101111",
        ['V'] = "101101101101010", ['W'] = "101101111111101", ['X'] = "101101010101101",
        ['Y'] = "101101010010010", ['Z'] = "111001010100111",
        ['0'] = "111101101101111", ['1'] = "010110010010111", ['2'] = "111001111100111",
        ['3'] = "111001111001111", ['4'] = "101101111001001", ['5'] = "111100111001111",
        ['6'] = "111100111101111", ['7'] = "111001001001001", ['8'] = "111101111101111",
        ['9'] = "111101111001111", ['-'] = "000000111000000", ['.'] = "000000000000010",
        [':'] = "000010000010000", ['/'] = "001001010100100", ['+'] = "000010111010000",
        ['('] = "010100100100010", [')'] = "010001001001010", [','] = "000000000010100",
        ['\''] = "010010000000000", ['&'] = "010101010101011",
    };

    private static void DrawBitmapString(byte[] px, int w, int h, int x0, int y0, string text, int scale, byte r, byte g, byte b)
    {
        int cx = x0;
        foreach (char ch in text)
        {
            if (Glyphs.TryGetValue(ch, out var pat))
            {
                for (int gy = 0; gy < 5; gy++)
                    for (int gx = 0; gx < 3; gx++)
                    {
                        if (pat[gy * 3 + gx] != '1') continue;
                        for (int sy = 0; sy < scale; sy++)
                            for (int sx = 0; sx < scale; sx++)
                            {
                                int x = cx + gx * scale + sx;
                                int y = y0 + gy * scale + sy;
                                if ((uint)x < (uint)w && (uint)y < (uint)h)
                                {
                                    int idx = (y * w + x) * 4;
                                    px[idx] = r; px[idx + 1] = g; px[idx + 2] = b; px[idx + 3] = 255;
                                }
                            }
                    }
            }
            cx += 4 * scale;
        }
    }

    private static byte[] EncodePng(byte[] rgba, int width, int height)
    {
        using var ms = new MemoryStream();
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        using (var ihdr = new MemoryStream())
        {
            WriteInt32BE(ihdr, width);
            WriteInt32BE(ihdr, height);
            ihdr.WriteByte(8); ihdr.WriteByte(6);
            ihdr.WriteByte(0); ihdr.WriteByte(0); ihdr.WriteByte(0);
            WriteChunk(ms, "IHDR", ihdr.ToArray());
        }
        byte[] comp;
        using (var raw = new MemoryStream())
        {
            for (int y = 0; y < height; y++)
            {
                raw.WriteByte(0);
                raw.Write(rgba, y * width * 4, width * 4);
            }
            using var zms = new MemoryStream();
            using (var zlib = new System.IO.Compression.ZLibStream(zms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            {
                var buf = raw.ToArray();
                zlib.Write(buf, 0, buf.Length);
            }
            comp = zms.ToArray();
        }
        WriteChunk(ms, "IDAT", comp);
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream dst, string type, byte[] data)
    {
        WriteInt32BE(dst, data.Length);
        var tb = Encoding.ASCII.GetBytes(type);
        dst.Write(tb, 0, 4);
        dst.Write(data, 0, data.Length);
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in tb) crc = CrcStep(crc, b);
        foreach (byte b in data) crc = CrcStep(crc, b);
        WriteInt32BE(dst, unchecked((int)(crc ^ 0xFFFFFFFFu)));
    }

    private static uint CrcStep(uint crc, byte b)
    {
        crc ^= b;
        for (int k = 0; k < 8; k++)
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        return crc;
    }

    private static void WriteInt32BE(Stream s, int val)
    {
        s.WriteByte((byte)((val >> 24) & 0xFF));
        s.WriteByte((byte)((val >> 16) & 0xFF));
        s.WriteByte((byte)((val >> 8) & 0xFF));
        s.WriteByte((byte)(val & 0xFF));
    }
}
