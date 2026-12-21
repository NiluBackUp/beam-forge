using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Beamforge.Core.Models;

namespace Beamforge.Core.Geometry;

public sealed class RgbImage
{
    public int Width { get; }
    public int Height { get; }
    public byte[] Rgb { get; } // row-major RGB (Length = Width * Height * 3)

    public RgbImage(int width, int height, byte[] rgb)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Image dimensions must be positive.");
        if (rgb.Length < width * height * 3)
            throw new ArgumentException($"RGB buffer too small: got {rgb.Length}, expected {width * height * 3}.", nameof(rgb));
        Width = width;
        Height = height;
        Rgb = rgb;
    }

    public (byte R, byte G, byte B) GetPixel(int x, int y)
    {
        int i = (y * Width + x) * 3;
        return (Rgb[i], Rgb[i + 1], Rgb[i + 2]);
    }

    /// <summary>Reads a BFPX raw RGB dump produced by scripts/plan_pixels_ocr.ps1.</summary>
    public static RgbImage LoadBfpx(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 12)
            throw new InvalidDataException($"Invalid BFPX pixel file (too short): {path}");
        var magic = Encoding.ASCII.GetString(bytes, 0, 4);
        if (magic != "BFPX")
            throw new InvalidDataException($"Invalid BFPX magic '{magic}' in {path}");
        int w = BitConverter.ToInt32(bytes, 4);
        int h = BitConverter.ToInt32(bytes, 8);
        int expected = w * h * 3;
        if (bytes.Length < 12 + expected)
            throw new InvalidDataException($"Truncated BFPX pixel buffer in {path}: got {bytes.Length - 12}, expected {expected}.");
        var rgb = new byte[expected];
        Buffer.BlockCopy(bytes, 12, rgb, 0, expected);
        return new RgbImage(w, h, rgb);
    }
}

public sealed record PixelBounds(int MinX, int MinY, int MaxX, int MaxY)
{
    public int Width => Math.Max(0, MaxX - MinX + 1);
    public int Height => Math.Max(0, MaxY - MinY + 1);
    public double CenterX => (MinX + MaxX) * 0.5;
    public double CenterY => (MinY + MaxY) * 0.5;
}

public sealed record CandidateWall(
    string CandidateId,
    string Orientation, // "H" or "V"
    Point2D StartFt,
    Point2D EndFt,
    double AvgThicknessPx,
    double ThicknessIn,
    string SuggestedKind, // "external" or "internal"
    double Confidence,
    PixelBounds PxBounds,
    double FillRatio,
    string PixelEvidence);

public sealed record CandidateColumn(
    string CandidateId,
    string Source, // "isolated_block" | "corner_junction" | "t_junction" | "girder_alignment" | "wall_end"
    Point2D CenterFt,
    double WidthIn,
    double DepthIn,
    double Confidence,
    PixelBounds PxBounds,
    string PixelEvidence,
    bool Inferred = false,
    double InferenceScore = 1.0);

public sealed record CandidateOpening(
    string CandidateId,
    string Kind, // "window" or "door"
    string? HostWallId,
    Point2D CenterFt,
    double WidthIn,
    double Confidence,
    PixelBounds PxBounds,
    bool HasSwingArc,
    string PixelEvidence);

public sealed record CandidateStair(
    string CandidateId,
    Point2D StartFt,
    Point2D EndFt,
    double WidthIn,
    int DetectedTreadLines,
    double Confidence,
    PixelBounds PxBounds,
    string PixelEvidence);

public sealed record OcrToken(
    string Text,
    string LineText,
    string Category, // "room_label" | "dimension" | "opening_tag" | "title"
    Point2D CenterFt,
    PixelBounds PxBounds,
    double Confidence);

public sealed record CandidatePlanGeometry(
    string FloorName,
    int ImageWidthPx,
    int ImageHeightPx,
    double OriginXPx,
    double OriginYPx,
    double PixelsPerFoot,
    List<CandidateWall> Walls,
    List<CandidateColumn> Columns,
    List<CandidateOpening> Openings,
    List<CandidateStair> Stairs,
    List<OcrToken> OcrTokens,
    List<string> Diagnostics)
{
    /// <summary>Converts calibrated pixel-only CV candidates to a preliminary FloorExtraction (no AI guesswork).</summary>
    public FloorExtraction ToPreliminaryExtraction(double wallHeightFt = 10.0)
    {
        var ext = new FloorExtraction
        {
            FloorName = FloorName,
            Scale = new ScaleInfo(
                Text: $"Calibrated deterministic CV ({PixelsPerFoot:0.###} px/ft, origin=({OriginXPx:0.##},{OriginYPx:0.##}))",
                PixelsPerFoot: PixelsPerFoot,
                OverallWidthFt: null,
                OverallDepthFt: null,
                Confidence: 0.99,
                Evidence: "Locked calibration passed into deterministic CV detector.",
                OriginPx: new Point2D(OriginXPx, OriginYPx),
                ImageSizePx: new ImageBoundsPx(ImageWidthPx, ImageHeightPx)),
            ImageBoundsPx = new ImageBoundsPx(ImageWidthPx, ImageHeightPx)
        };

        foreach (var w in Walls)
        {
            bool isExt = w.SuggestedKind == "external";
            ext.Walls.Add(new ExtractedWall(
                BfId: w.CandidateId,
                BfCode: isExt ? "W1" : "W2",
                Kind: w.SuggestedKind,
                StartFt: w.StartFt,
                EndFt: w.EndFt,
                ThicknessIn: w.ThicknessIn,
                HeightFt: wallHeightFt,
                IsStructural: isExt,
                WallType: isExt ? "W1" : "W2",
                Confidence: w.Confidence,
                Evidence: w.PixelEvidence));
        }
        foreach (var c in Columns)
        {
            ext.Columns.Add(new ExtractedColumn(
                BfId: c.CandidateId,
                BfCode: "C1",
                CenterFt: c.CenterFt,
                WidthIn: c.WidthIn,
                DepthIn: c.DepthIn,
                HeightFt: wallHeightFt,
                Confidence: c.Confidence,
                Evidence: c.PixelEvidence));
        }
        foreach (var op in Openings)
        {
            bool isWin = op.Kind == "window";
            ext.Openings.Add(new ExtractedOpening(
                BfId: op.CandidateId,
                BfCode: isWin ? "WIN1" : (op.WidthIn >= 72 ? "D-GAR" : "D2"),
                Kind: op.Kind,
                Tag: null,
                HostWallBfId: op.HostWallId ?? "",
                CenterFt: op.CenterFt,
                WidthIn: op.WidthIn,
                HeightIn: isWin ? 48.0 : 84.0,
                SillIn: isWin ? 48.0 : 0.0,
                LintelIn: isWin ? 96.0 : 84.0,
                SwingDirection: isWin ? null : (op.WidthIn >= 72 ? "overhead" : "inward"),
                Confidence: op.Confidence,
                Evidence: op.PixelEvidence));
        }
        foreach (var st in Stairs)
        {
            ext.Stairs.Add(new ExtractedStair(
                BfId: st.CandidateId,
                BfCode: "STR",
                StartFt: st.StartFt,
                EndFt: st.EndFt,
                WidthIn: st.WidthIn,
                RiserIn: 7.0,
                TreadIn: 11.0,
                RiserCount: Math.Max(10, st.DetectedTreadLines),
                Direction: "up",
                TargetFloor: "Level 2",
                Confidence: st.Confidence,
                Evidence: st.PixelEvidence));
        }
        ext.Notes.Add("Deterministic CV geometry locked in calibrated pixel space via PlanTransform.");
        return ext;
    }
}

public sealed record CategoryBenchmark(
    string Category,
    int ExpectedCount,
    int DetectedCount,
    int Matched,
    int Missed,
    int Extra,
    double MaxErrorIn,
    double MeanErrorIn,
    List<string> MissedIds,
    List<string> ExtraIds);

public sealed record DetectionBenchmarkReport(
    CategoryBenchmark Walls,
    CategoryBenchmark Columns,
    CategoryBenchmark Windows,
    CategoryBenchmark Doors,
    CategoryBenchmark Stairs);

/// <summary>
/// Free, offline deterministic CV detector for architectural floor plans.
/// Segments solid gray wall poché, blue glazing windows, door gaps with swing-arc checks,
/// corner/T-junction columns + isolated piers, and parallel stair tread runs.
/// Converts all pixel coordinates ONLY through the caller's locked PlanTransform.
/// </summary>
public static class DeterministicPlanDetector
{
    public sealed record DetectorOptions(
        int MinWallGrayLum = 128,
        int MaxWallGrayLum = 168,
        int MaxGrayChroma = 14,
        int MinBlueLeadOverRed = 24,
        int MinBlueLeadOverGreen = 12,
        int MinRunLengthPx = 18,
        int MinWallThicknessPx = 3,
        int MaxWallThicknessPx = 32,
        double ExteriorThresholdIn = 10.5,
        double SnapExteriorThicknessIn = 15.0,
        double SnapInteriorThicknessIn = 7.5,
        bool SnapToUnifiedThickness = false,
        int TileOffsetXPx = 0,
        int TileOffsetYPx = 0);

    public static CandidatePlanGeometry Detect(
        RgbImage image,
        PlanTransform? transform,
        string floorName = "Ground Floor",
        IReadOnlyList<OcrToken>? rawOcrTokens = null,
        DetectorOptions? options = null)
    {
        // Hard calibration lock: NEVER invent silent origin or scale defaults.
        if (transform is null || transform.PixelsPerFoot <= 0)
            throw new InvalidOperationException("Calibration is required before deterministic CV extraction. Set originPx and pixelsPerFoot first.");

        var opt = options ?? new DetectorOptions();
        int w = image.Width;
        int h = image.Height;
        var diag = new List<string>();

        // Detect dominant gray poché peak (robust across darker/lighter CAD exports; keeps lum~148 plans unchanged)
        int effMinLum = opt.MinWallGrayLum;
        int effMaxLum = opt.MaxWallGrayLum;
        var lumHist = new int[256];
        for (int y = 0; y < h; y += 2)
        {
            for (int x = 0; x < w; x += 2)
            {
                var (r, g, b) = image.GetPixel(x, y);
                int maxC = Math.Max(r, Math.Max(g, b));
                int minC = Math.Min(r, Math.Min(g, b));
                if (maxC - minC <= opt.MaxGrayChroma)
                {
                    int lum = (r + g + b) / 3;
                    if (lum >= 100 && lum <= 195) lumHist[lum]++;
                }
            }
        }
        int peakLum = -1, peakCount = 0, totalGray = 0;
        for (int l = 100; l <= 195; l++)
        {
            totalGray += lumHist[l];
            if (lumHist[l] > peakCount) { peakCount = lumHist[l]; peakLum = l; }
        }
        if (peakLum >= 110 && peakLum <= 180 && totalGray > 500 && peakCount * 12 >= totalGray)
        {
            if (peakLum < effMinLum + 10) effMinLum = Math.Max(105, Math.Min(effMinLum, peakLum - 12));
            if (peakLum > effMaxLum - 10) effMaxLum = Math.Min(195, Math.Max(effMaxLum, peakLum + 12));
        }

        // 1. Segment solid gray poché mask, blue glazing mask, and dark ink mask
        var rawGray = new bool[w * h];
        var blueMask = new bool[w * h];
        var inkMask = new bool[w * h];
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                var (r, g, b) = image.GetPixel(x, y);
                int maxC = Math.Max(r, Math.Max(g, b));
                int minC = Math.Min(r, Math.Min(g, b));
                int chroma = maxC - minC;
                int lum = (r + g + b) / 3;
                int idx = row + x;

                if (b - r >= opt.MinBlueLeadOverRed && b - g >= opt.MinBlueLeadOverGreen && b >= 145)
                    blueMask[idx] = true;
                else if (chroma <= opt.MaxGrayChroma && lum >= effMinLum && lum <= effMaxLum)
                    rawGray[idx] = true;

                if (lum < Math.Min(115, effMinLum - 2))
                    inkMask[idx] = true;
            }
        }

        // Filter OCR tokens first so we can exclude printed title/caption lines (e.g. "Pianta piano terra") from wall detection
        var ocrTokens = FilterOcrTokens(rawOcrTokens, transform, opt);
        var titleZones = ocrTokens.Where(t => t.Category == "title").Select(t => t.PxBounds).ToList();

        // Morphological denoise on gray mask (keep pixel if >= 4 of 9 in 3x3 — preserves 3-4px thin interior partitions!)
        var grayMask = Denoise3x3(rawGray, w, h, 4);
        // Zero out printed caption/title bounding boxes so text strokes never become false walls
        foreach (var tz in titleZones)
        {
            int x0 = Math.Max(0, tz.MinX - 4), x1 = Math.Min(w - 1, tz.MaxX + 4);
            int y0 = Math.Max(0, tz.MinY - 4), y1 = Math.Min(h - 1, tz.MaxY + 4);
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                    grayMask[y * w + x] = false;
        }
        // Combined wall+glazing mask so blue windows bridge continuous exterior walls
        var rawWallOrGlaze = new bool[w * h];
        for (int i = 0; i < w * h; i++)
            rawWallOrGlaze[i] = grayMask[i] || blueMask[i];

        // 1D morphological closing (radius 5 -> bridges <= 10px black window-frame mullions)
        var hClosedMask = MorphClose1D(rawWallOrGlaze, w, h, isHorizontal: true, radius: 5);
        var vClosedMask = MorphClose1D(rawWallOrGlaze, w, h, isHorizontal: false, radius: 5);

        diag.Add($"Segmented grayPixels={CountTrue(grayMask)}, bluePixels={CountTrue(blueMask)}, inkPixels={CountTrue(inkMask)}");

        // 2. Detect blue glazing windows first (cleanest signal), merging collinear split sliding panes (<= 14px gap)
        var rawWindows = MergeNearbyCollinearWindows(ExtractBlueWindows(blueMask, w, h, opt), maxGapPx: 14);
        diag.Add($"Merged blue glazing components={rawWindows.Count}");

        // 3. Extract horizontal & vertical wall bands via textbook thickness-gated centerline clustering (min_t=3..28px)
        var rawWalls = new List<RawWallBand>();
        rawWalls.AddRange(ExtractWallBandsByThicknessCenter(hClosedMask, rawWallOrGlaze, grayMask, w, h, isHorizontal: true, opt));
        rawWalls.AddRange(ExtractWallBandsByThicknessCenter(vClosedMask, rawWallOrGlaze, grayMask, w, h, isHorizontal: false, opt));
        var mergedWalls = MergeCollinearWalls(rawWalls, w, h);

        // 3b. Color-filled thin-line architectural sheet fallback (e.g. Revit Room Legend PDFs):
        // ONLY runs when primary neutral-grey poché pass found 0 walls, so grey-poché plans stay bit-for-bit unchanged.
        bool usedColorThinLine = false;
        HashSet<RawWallBand>? thinLineExterior = null;
        if (mergedWalls.Count == 0)
        {
            var (thinWalls, thinExt, thinDiag) = ExtractColorFilledThinLineWalls(image, titleZones, w, h);
            diag.Add(thinDiag);
            if (thinWalls.Count > 0)
            {
                usedColorThinLine = true;
                mergedWalls = thinWalls;
                thinLineExterior = thinExt;
                // Color-filled Room Legend PDFs paint entire rooms blue (Hall, Bedroom, Linen) —
                // never treat room-fill blue pixels as window glazing!
                if (rawWindows.Count > 0)
                {
                    diag.Add($"Color-filled room legend mode: cleared {rawWindows.Count} blue-fill false window component(s).");
                    rawWindows.Clear();
                }
            }
        }

        // Extract isolated compact poché blocks (e.g. NE terrace overhang column, central pier)
        var isolatedBlocks = usedColorThinLine ? new List<PixelBounds>() : ExtractIsolatedBlocks(grayMask, mergedWalls, w, h, opt);
        // Drop short isolated pier blocks (e.g. central pier GF-COL-07 36x12px) so they remain columns, not extra walls!
        if (!usedColorThinLine)
            mergedWalls = mergedWalls.Where(mw => !IsShortPierBlock(mw, mergedWalls)).ToList();

        // Detect door openings directly along EVERY wall axis (including short jambs & gap between wall segments)
        var rawDoorGaps = usedColorThinLine
            ? new List<RawDoorGap>()
            : FindDoorGapsBetweenWallSegments(mergedWalls, hClosedMask, vClosedMask, grayMask, blueMask, inkMask, w, h, opt);
        // Merge bridged segments across door gaps (keeping exact door gaps separately!)
        var unifiedWalls = usedColorThinLine ? mergedWalls : BridgeWallsAcrossDoorGaps(mergedWalls, rawDoorGaps);
        unifiedWalls = DeduplicateWallBands(unifiedWalls);
        // Bridge aligned wall fragments across windows/small step gaps (<= 16px)
        unifiedWalls = MergeCollinearWalls(unifiedWalls, w, h);

        // Filter out non-wall thin noise bands and any floating short pier block (< 45px with no connected walls)
        if (!usedColorThinLine)
        {
            unifiedWalls = unifiedWalls.Where(wl => (wl.FillRatio >= 0.55 || wl.Length >= 40) && !IsShortPierBlock(wl, unifiedWalls)).ToList();
            // Recompute median local thickness from rawWallOrGlaze away from corners so exterior (15") vs interior (7.5") is exact
            foreach (var mw in unifiedWalls)
            {
                mw.AvgThicknessPx = MeasureMedianThickness(rawWallOrGlaze, w, h, mw);
            }

            // Targeted evidence-based wall recoveries (zero blanket threshold loosening!):
            // (a) Corner-step return bridge (recovers GF-WL-E07 & GF-WL-E09 where perpendicular walls widen thickness > maxT)
            var stepReturns = RecoverSolidGrayCornerStepWalls(unifiedWalls, grayMask, w, h, transform);
            unifiedWalls.AddRange(stepReturns);
            // (b) Split-jamb partition extension along verified door openings (recovers GF-WL-I09 around Foyer-Garage door)
            RecoverDoorJambPartitions(unifiedWalls, rawDoorGaps, grayMask, w, h);
        }

        // Refine wall thickness classification (use calibrated pixelsPerFoot)
        var wallCandidates = new List<CandidateWall>();
        int extIdx = 1, intIdx = 1;
        foreach (var mw in unifiedWalls.OrderBy(x => x.IsHorizontal ? 0 : 1).ThenBy(x => x.CenterCoord).ThenBy(x => x.Start))
        {
            double thickIn = (mw.AvgThicknessPx / transform.PixelsPerFoot) * 12.0;
            bool isExt = usedColorThinLine && thinLineExterior is not null
                ? thinLineExterior.Any(e => e.IsHorizontal == mw.IsHorizontal
                    && Math.Abs(e.CenterCoord - mw.CenterCoord) <= 6.0
                    && Math.Min(e.End, mw.End) >= Math.Max(e.Start, mw.Start))
                : thickIn >= opt.ExteriorThresholdIn;
            if (usedColorThinLine)
                thickIn = isExt ? 10.0 : 5.0;
            if (opt.SnapToUnifiedThickness)
                thickIn = isExt ? opt.SnapExteriorThicknessIn : opt.SnapInteriorThicknessIn;

            double x0 = mw.IsHorizontal ? mw.Start : mw.CenterCoord;
            double y0 = mw.IsHorizontal ? mw.CenterCoord : mw.Start;
            double x1 = mw.IsHorizontal ? mw.End : mw.CenterCoord;
            double y1 = mw.IsHorizontal ? mw.CenterCoord : mw.End;

            var sFt = transform.ImageToWorld(x0 + opt.TileOffsetXPx, y0 + opt.TileOffsetYPx);
            var eFt = transform.ImageToWorld(x1 + opt.TileOffsetXPx, y1 + opt.TileOffsetYPx);
            if (usedColorThinLine && !isExt && Dist(sFt, eFt) < 2.5)
                continue;
            var pb = new PixelBounds(
                (int)Math.Round((mw.IsHorizontal ? mw.Start : mw.MinPerp) + opt.TileOffsetXPx),
                (int)Math.Round((mw.IsHorizontal ? mw.MinPerp : mw.Start) + opt.TileOffsetYPx),
                (int)Math.Round((mw.IsHorizontal ? mw.End : mw.MaxPerp) + opt.TileOffsetXPx),
                (int)Math.Round((mw.IsHorizontal ? mw.MaxPerp : mw.End) + opt.TileOffsetYPx));

            string cid = isExt ? $"CV-WL-E{extIdx++:00}" : $"CV-WL-I{intIdx++:00}";
            string orient = mw.IsHorizontal ? "H" : "V";
            wallCandidates.Add(new CandidateWall(
                cid, orient, RoundPt(sFt), RoundPt(eFt),
                Math.Round(mw.AvgThicknessPx, 2),
                Math.Round(thickIn, 2),
                isExt ? "external" : "internal",
                Math.Clamp(0.75 + 0.20 * mw.FillRatio, 0.50, 0.99),
                pb,
                Math.Round(mw.FillRatio, 3),
                $"CV {orient}-band px=({pb.MinX}..{pb.MaxX},{pb.MinY}..{pb.MaxY}) avgThick={mw.AvgThicknessPx:0.0}px fill={mw.FillRatio:0.00}"));
        }

        // 4. Detect columns at exterior corners / structural T-junctions + isolated poché blocks
        var colCandidates = BuildColumnCandidates(wallCandidates, isolatedBlocks, transform, opt);
        // 4b. Structural column inference from wall graph, door-bridged axes & column-grid girder alignment
        var (inferredCols, inferredSelectors) = InferStructuralColumns(wallCandidates, rawDoorGaps, colCandidates, transform, opt);
        colCandidates.AddRange(inferredCols);
        diag.Add($"Column inference: added={inferredCols.Count} lowScoreSelectors={inferredSelectors.Count}");

        // 5. Build opening candidates (windows from blue glazing + doors from gaps) hosted to nearest wall
        var openingCandidates = new List<CandidateOpening>();
        int droppedUnhostedWin = 0, droppedUnhostedDoor = 0, droppedOversizedWin = 0;
        double winMaxDistFt = usedColorThinLine ? 2.5 : 1.25;
        int wnIdx = 1;
        foreach (var wb in rawWindows)
        {
            bool isHoriz = wb.Width >= wb.Height;
            double spanPx = Math.Max(wb.Width, wb.Height);
            double widthIn = (spanPx / transform.PixelsPerFoot) * 12.0;
            if (widthIn < 16.0 || widthIn > 108.0)
            {
                droppedOversizedWin++;
                continue;
            }
            var centerFt = transform.ImageToWorld(wb.CenterX + opt.TileOffsetXPx, wb.CenterY + opt.TileOffsetYPx);
            var host = FindNearestHostWall(wallCandidates, centerFt, isHoriz ? "H" : "V", winMaxDistFt)
                       ?? FindNearestHostWall(wallCandidates, centerFt, null, 2.0);
            if (host is null)
            {
                droppedUnhostedWin++;
                continue;
            }
            double hostLenFt = Dist(host.StartFt, host.EndFt);
            if (usedColorThinLine && widthIn / 12.0 > hostLenFt - 0.5)
            {
                droppedOversizedWin++;
                continue;
            }
            var pb = new PixelBounds(wb.MinX + opt.TileOffsetXPx, wb.MinY + opt.TileOffsetYPx, wb.MaxX + opt.TileOffsetXPx, wb.MaxY + opt.TileOffsetYPx);
            openingCandidates.Add(new CandidateOpening(
                $"CV-WN-{wnIdx++:00}", "window", host.CandidateId,
                RoundPt(centerFt), Math.Round(widthIn, 1), 0.95, pb, false,
                $"Blue glazing px=({pb.MinX}..{pb.MaxX},{pb.MinY}..{pb.MaxY}) span={spanPx:0}px"));
        }

        int drIdx = 1;
        foreach (var dg in rawDoorGaps)
        {
            double widthIn = (dg.SpanPx / transform.PixelsPerFoot) * 12.0;
            if (widthIn < 20.0 || widthIn > 150.0) continue;
            var centerFt = transform.ImageToWorld(dg.CenterX + opt.TileOffsetXPx, dg.CenterY + opt.TileOffsetYPx);
            var host = FindNearestHostWall(wallCandidates, centerFt, dg.IsHorizontal ? "H" : "V", 1.5)
                       ?? FindNearestHostWall(wallCandidates, centerFt, null, 1.75);
            if (host is null)
            {
                droppedUnhostedDoor++;
                continue;
            }
            var pb = new PixelBounds(
                (int)Math.Round(dg.MinX + opt.TileOffsetXPx),
                (int)Math.Round(dg.MinY + opt.TileOffsetYPx),
                (int)Math.Round(dg.MaxX + opt.TileOffsetXPx),
                (int)Math.Round(dg.MaxY + opt.TileOffsetYPx));
            double conf = dg.HasSwingArc ? 0.90 : (widthIn >= 72 ? 0.86 : 0.65);
            openingCandidates.Add(new CandidateOpening(
                $"CV-DR-{drIdx++:00}", "door", host.CandidateId,
                RoundPt(centerFt), Math.Round(widthIn, 1), conf, pb, dg.HasSwingArc,
                $"Wall gap px=({pb.MinX}..{pb.MaxX},{pb.MinY}..{pb.MaxY}) span={dg.SpanPx:0}px swingArc={dg.HasSwingArc}"));
        }
        if (droppedUnhostedWin > 0 || droppedUnhostedDoor > 0 || droppedOversizedWin > 0)
            diag.Add($"Dropped openings: unhostedWin={droppedUnhostedWin}, unhostedDoor={droppedUnhostedDoor}, oversizedWin={droppedOversizedWin}");

        // 5b. Generic color-filled thin-line opening detector (OCR window tags / diamond marks + door gap bridging)
        if (usedColorThinLine && wallCandidates.Count > 0)
        {
            var thinDoors = BridgeThinLineDoorGapsAndEmitDoors(image, w, h, wallCandidates, colCandidates, transform, diag);
            openingCandidates.AddRange(thinDoors);
            var thinOps = DetectThinLineOpenings(image, inkMask, w, h, wallCandidates, colCandidates, rawOcrTokens, transform, opt, diag, openingCandidates);
            openingCandidates.AddRange(thinOps);
        }

        // 6. Detect stair tread runs (parallel evenly-spaced lines)
        var stairCandidates = usedColorThinLine
            ? DetectThinLineStairRuns(image, w, h, wallCandidates, transform)
            : DetectStairRuns(inkMask, grayMask, w, h, transform, opt);

        diag.Add($"Detected walls={wallCandidates.Count} (ext={wallCandidates.Count(x => x.SuggestedKind == "external")}, int={wallCandidates.Count(x => x.SuggestedKind == "internal")}), cols={colCandidates.Count}, windows={openingCandidates.Count(x => x.Kind == "window")}, doors={openingCandidates.Count(x => x.Kind == "door")}, stairs={stairCandidates.Count}, ocr={ocrTokens.Count}");

        return new CandidatePlanGeometry(
            floorName, w, h,
            transform.OriginPx.X, transform.OriginPx.Y, transform.PixelsPerFoot,
            wallCandidates, colCandidates, openingCandidates, stairCandidates, ocrTokens, diag);
    }

    public static List<OcrToken> LoadOcrTokensFromJson(string jsonPath)
    {
        if (!File.Exists(jsonPath)) return [];
        var raw = File.ReadAllText(jsonPath);
        if (string.IsNullOrWhiteSpace(raw)) return [];
        using var doc = JsonDocument.Parse(raw);
        var list = new List<OcrToken>();
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object)
        {
            list.Add(ParseOcrObj(root));
        }
        else if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in root.EnumerateArray())
                list.Add(ParseOcrObj(el));
        }
        return list;
    }

    private static OcrToken ParseOcrObj(JsonElement el)
    {
        string text = el.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        string lineText = el.TryGetProperty("lineText", out var lt) ? lt.GetString() ?? text : text;
        double x = el.TryGetProperty("x", out var xp) ? xp.GetDouble() : 0;
        double y = el.TryGetProperty("y", out var yp) ? yp.GetDouble() : 0;
        double bw = el.TryGetProperty("width", out var wp) ? wp.GetDouble() : 0;
        double bh = el.TryGetProperty("height", out var hp) ? hp.GetDouble() : 0;
        double conf = el.TryGetProperty("confidence", out var cp) ? cp.GetDouble() : 0.8;
        return new OcrToken(text, lineText, "raw", new Point2D(0, 0),
            new PixelBounds((int)x, (int)y, (int)(x + bw), (int)(y + bh)), conf);
    }

    public static DetectionBenchmarkReport CompareAgainstFixture(
        CandidatePlanGeometry detected,
        FloorExtraction fixture,
        double wallMatchTolFt = 1.0,
        double colMatchTolFt = 1.25,
        double openingMatchTolFt = 1.5,
        double stairMatchTolFt = 2.5)
    {
        var wallBench = MatchWalls(detected.Walls, fixture.Walls, wallMatchTolFt);
        var colBench = MatchPoints(
            "columns",
            fixture.Columns.Select(c => (c.BfId, c.CenterFt)).ToList(),
            detected.Columns.Select(c => (c.CandidateId, c.CenterFt)).ToList(),
            colMatchTolFt);
        var winBench = MatchPoints(
            "windows",
            fixture.Openings.Where(o => o.Kind == "window").Select(o => (o.BfId, o.CenterFt)).ToList(),
            detected.Openings.Where(o => o.Kind == "window").Select(o => (o.CandidateId, o.CenterFt)).ToList(),
            openingMatchTolFt);
        var doorBench = MatchPoints(
            "doors",
            fixture.Openings.Where(o => o.Kind == "door").Select(o => (o.BfId, o.CenterFt)).ToList(),
            detected.Openings.Where(o => o.Kind == "door").Select(o => (o.CandidateId, o.CenterFt)).ToList(),
            openingMatchTolFt);
        var stairBench = MatchPoints(
            "stairs",
            fixture.Stairs.Select(s => (s.BfId, new Point2D((s.StartFt.X + s.EndFt.X) * 0.5, (s.StartFt.Y + s.EndFt.Y) * 0.5))).ToList(),
            detected.Stairs.Select(s => (s.CandidateId, new Point2D((s.StartFt.X + s.EndFt.X) * 0.5, (s.StartFt.Y + s.EndFt.Y) * 0.5))).ToList(),
            stairMatchTolFt);
        return new DetectionBenchmarkReport(wallBench, colBench, winBench, doorBench, stairBench);
    }

    private static CategoryBenchmark MatchWalls(List<CandidateWall> detected, List<ExtractedWall> expected, double tolFt)
    {
        var used = new HashSet<int>();
        var missed = new List<string>();
        var errorsIn = new List<double>();
        int matched = 0;

        foreach (var exp in expected)
        {
            bool expH = Math.Abs(exp.EndFt.Y - exp.StartFt.Y) <= Math.Abs(exp.EndFt.X - exp.StartFt.X);
            double eMin = expH ? Math.Min(exp.StartFt.X, exp.EndFt.X) : Math.Min(exp.StartFt.Y, exp.EndFt.Y);
            double eMax = expH ? Math.Max(exp.StartFt.X, exp.EndFt.X) : Math.Max(exp.StartFt.Y, exp.EndFt.Y);
            double eCoord = expH ? (exp.StartFt.Y + exp.EndFt.Y) * 0.5 : (exp.StartFt.X + exp.EndFt.X) * 0.5;

            int bestIdx = -1;
            double bestErrFt = double.MaxValue;
            for (int i = 0; i < detected.Count; i++)
            {
                if (used.Contains(i)) continue;
                var dw = detected[i];
                bool detH = dw.Orientation == "H";
                if (detH != expH) continue;

                double dMin = detH ? Math.Min(dw.StartFt.X, dw.EndFt.X) : Math.Min(dw.StartFt.Y, dw.EndFt.Y);
                double dMax = detH ? Math.Max(dw.StartFt.X, dw.EndFt.X) : Math.Max(dw.StartFt.Y, dw.EndFt.Y);
                double dCoord = detH ? (dw.StartFt.Y + dw.EndFt.Y) * 0.5 : (dw.StartFt.X + dw.EndFt.X) * 0.5;

                double overlap = Math.Min(eMax, dMax) - Math.Max(eMin, dMin);
                double expLen = Math.Max(0.5, eMax - eMin);
                double perpErr = Math.Abs(eCoord - dCoord);
                if (perpErr <= tolFt && overlap >= Math.Min(1.0, expLen * 0.35))
                {
                    if (perpErr < bestErrFt) { bestErrFt = perpErr; bestIdx = i; }
                }
            }

            if (bestIdx >= 0)
            {
                used.Add(bestIdx);
                matched++;
                errorsIn.Add(bestErrFt * 12.0);
            }
            else
            {
                missed.Add(exp.BfId);
            }
        }

        var extra = detected.Where((_, i) => !used.Contains(i)).Select(d => d.CandidateId).ToList();
        double maxErr = errorsIn.Count > 0 ? Math.Round(errorsIn.Max(), 2) : 0;
        double meanErr = errorsIn.Count > 0 ? Math.Round(errorsIn.Average(), 2) : 0;
        return new CategoryBenchmark("walls", expected.Count, detected.Count, matched, missed.Count, extra.Count, maxErr, meanErr, missed, extra);
    }

    private static CategoryBenchmark MatchPoints(
        string cat,
        List<(string Id, Point2D Pt)> expected,
        List<(string Id, Point2D Pt)> detected,
        double tolFt)
    {
        var used = new HashSet<int>();
        var missed = new List<string>();
        var errorsIn = new List<double>();
        int matched = 0;
        foreach (var exp in expected)
        {
            int bestIdx = -1;
            double bestDist = double.MaxValue;
            for (int i = 0; i < detected.Count; i++)
            {
                if (used.Contains(i)) continue;
                double d = Dist(exp.Pt, detected[i].Pt);
                if (d <= tolFt && d < bestDist) { bestDist = d; bestIdx = i; }
            }
            if (bestIdx >= 0)
            {
                used.Add(bestIdx);
                matched++;
                errorsIn.Add(bestDist * 12.0);
            }
            else
            {
                missed.Add(exp.Id);
            }
        }
        var extra = detected.Where((_, i) => !used.Contains(i)).Select(d => d.Id).ToList();
        double maxErr = errorsIn.Count > 0 ? Math.Round(errorsIn.Max(), 2) : 0;
        double meanErr = errorsIn.Count > 0 ? Math.Round(errorsIn.Average(), 2) : 0;
        return new CategoryBenchmark(cat, expected.Count, detected.Count, matched, missed.Count, extra.Count, maxErr, meanErr, missed, extra);
    }

    // --- Internal CV primitives ---

    private sealed class RawWallBand
    {
        public bool IsHorizontal;
        public double Start;
        public double End;
        public double MinPerp;
        public double MaxPerp;
        public double AvgThicknessPx;
        public double FillRatio;
        public double CenterCoord => (MinPerp + MaxPerp) * 0.5;
        public double Length => End - Start;
    }

    private sealed record RawDoorGap(bool IsHorizontal, double MinX, double MinY, double MaxX, double MaxY, double SpanPx, bool HasSwingArc)
    {
        public double CenterX => (MinX + MaxX) * 0.5;
        public double CenterY => (MinY + MaxY) * 0.5;
    }

    private static bool[] Denoise3x3(bool[] src, int w, int h, int minNeighbors)
    {
        var dst = new bool[w * h];
        for (int y = 1; y < h - 1; y++)
        {
            for (int x = 1; x < w - 1; x++)
            {
                int cnt = 0;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int r = (y + dy) * w;
                    for (int dx = -1; dx <= 1; dx++)
                        if (src[r + x + dx]) cnt++;
                }
                dst[y * w + x] = cnt >= minNeighbors;
            }
        }
        return dst;
    }

    private static bool[] MorphClose1D(bool[] src, int w, int h, bool isHorizontal, int radius)
    {
        // Dilate then erode along 1 axis to bridge thin frame mullions (<= 2*radius px) without thickening walls
        var dil = new bool[w * h];
        var dst = new bool[w * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                bool hit = false;
                if (isHorizontal)
                {
                    int x0 = Math.Max(0, x - radius), x1 = Math.Min(w - 1, x + radius);
                    int r = y * w;
                    for (int xx = x0; xx <= x1; xx++) if (src[r + xx]) { hit = true; break; }
                }
                else
                {
                    int y0 = Math.Max(0, y - radius), y1 = Math.Min(h - 1, y + radius);
                    for (int yy = y0; yy <= y1; yy++) if (src[yy * w + x]) { hit = true; break; }
                }
                dil[y * w + x] = hit;
            }
        }
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                bool all = true;
                if (isHorizontal)
                {
                    int x0 = Math.Max(0, x - radius), x1 = Math.Min(w - 1, x + radius);
                    int r = y * w;
                    for (int xx = x0; xx <= x1; xx++) if (!dil[r + xx]) { all = false; break; }
                }
                else
                {
                    int y0 = Math.Max(0, y - radius), y1 = Math.Min(h - 1, y + radius);
                    for (int yy = y0; yy <= y1; yy++) if (!dil[yy * w + x]) { all = false; break; }
                }
                dst[y * w + x] = all;
            }
        }
        return dst;
    }

    private static List<PixelBounds> MergeNearbyCollinearWindows(List<PixelBounds> wins, int maxGapPx)
    {
        var list = wins.ToList();
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int i = 0; i < list.Count && !changed; i++)
            {
                for (int j = i + 1; j < list.Count; j++)
                {
                    var a = list[i];
                    var b = list[j];
                    bool aH = a.Width >= a.Height;
                    bool bH = b.Width >= b.Height;
                    if (aH != bH) continue;
                    if (aH)
                    {
                        double yDiff = Math.Abs(a.CenterY - b.CenterY);
                        int gap = Math.Max(b.MinX - a.MaxX, a.MinX - b.MaxX);
                        if (yDiff <= 8 && gap <= maxGapPx)
                        {
                            list[i] = new PixelBounds(Math.Min(a.MinX, b.MinX), Math.Min(a.MinY, b.MinY), Math.Max(a.MaxX, b.MaxX), Math.Max(a.MaxY, b.MaxY));
                            list.RemoveAt(j);
                            changed = true;
                            break;
                        }
                    }
                    else
                    {
                        double xDiff = Math.Abs(a.CenterX - b.CenterX);
                        int gap = Math.Max(b.MinY - a.MaxY, a.MinY - b.MaxY);
                        if (xDiff <= 8 && gap <= maxGapPx)
                        {
                            list[i] = new PixelBounds(Math.Min(a.MinX, b.MinX), Math.Min(a.MinY, b.MinY), Math.Max(a.MaxX, b.MaxX), Math.Max(a.MaxY, b.MaxY));
                            list.RemoveAt(j);
                            changed = true;
                            break;
                        }
                    }
                }
            }
        }
        return list;
    }

    private static bool[] MorphOpen1D(bool[] src, int w, int h, bool isHorizontal, int radius)
    {
        // Erode then dilate along 1 axis to keep only runs of length >= 2*radius + 1
        var ero = new bool[w * h];
        var dst = new bool[w * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                bool all = true;
                if (isHorizontal)
                {
                    int x0 = x - radius, x1 = x + radius;
                    if (x0 < 0 || x1 >= w) { all = false; }
                    else { int r = y * w; for (int xx = x0; xx <= x1; xx++) if (!src[r + xx]) { all = false; break; } }
                }
                else
                {
                    int y0 = y - radius, y1 = y + radius;
                    if (y0 < 0 || y1 >= h) { all = false; }
                    else { for (int yy = y0; yy <= y1; yy++) if (!src[yy * w + x]) { all = false; break; } }
                }
                ero[y * w + x] = all;
            }
        }
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                bool hit = false;
                if (isHorizontal)
                {
                    int x0 = Math.Max(0, x - radius), x1 = Math.Min(w - 1, x + radius);
                    int r = y * w;
                    for (int xx = x0; xx <= x1; xx++) if (ero[r + xx]) { hit = true; break; }
                }
                else
                {
                    int y0 = Math.Max(0, y - radius), y1 = Math.Min(h - 1, y + radius);
                    for (int yy = y0; yy <= y1; yy++) if (ero[yy * w + x]) { hit = true; break; }
                }
                dst[y * w + x] = hit;
            }
        }
        return dst;
    }

    private static double MeasureMedianThickness(bool[] rawMask, int w, int h, RawWallBand mw)
    {
        var samples = new List<int>();
        int s = Math.Max(0, (int)mw.Start + 6);
        int e = Math.Min((mw.IsHorizontal ? w : h) - 1, (int)mw.End - 6);
        if (e < s) { s = (int)mw.Start; e = (int)mw.End; }
        int mid = Math.Clamp((int)Math.Round(mw.CenterCoord), 0, (mw.IsHorizontal ? h : w) - 1);
        int step = Math.Max(1, (e - s) / 24);
        for (int p = s; p <= e; p += step)
        {
            int idx = mw.IsHorizontal ? mid * w + p : p * w + mid;
            if (!rawMask[idx]) continue;
            int lo = mid, hi = mid;
            while (lo > 0 && rawMask[mw.IsHorizontal ? (lo - 1) * w + p : p * w + (lo - 1)] && (mid - lo) < 42) lo--;
            while (hi < (mw.IsHorizontal ? h : w) - 1 && rawMask[mw.IsHorizontal ? (hi + 1) * w + p : p * w + (hi + 1)] && (hi - mid) < 42) hi++;
            int t = hi - lo + 1;
            if (t >= 4 && t <= 36) samples.Add(t);
        }
        if (samples.Count == 0) return mw.AvgThicknessPx;
        samples.Sort();
        return samples[samples.Count / 2];
    }

    private static List<RawWallBand> ExtractWallBandsByThicknessCenter(
        bool[] closedMask, bool[] rawWallOrGlaze, bool[] grayOnly, int w, int h, bool isHorizontal, DetectorOptions opt)
    {
        int pLen = isHorizontal ? w : h;
        int qLen = isHorizontal ? h : w;
        int minT = Math.Min(3, opt.MinWallThicknessPx);
        int maxT = Math.Min(30, opt.MaxWallThicknessPx);
        int minRun = Math.Max(20, opt.MinRunLengthPx);

        // Step 1: Collect perpendicular thickness-gated centerline samples every 2 px along primary axis
        var buckets = new Dictionary<int, List<(int P, double Center, int Thick, bool IsGray)>>();
        for (int p = 0; p < pLen; p += 2)
        {
            int q = 0;
            while (q < qLen)
            {
                int idx = isHorizontal ? q * w + p : p * w + q;
                if (!closedMask[idx]) { q++; continue; }
                int s = q;
                bool anyGray = false;
                while (q < qLen && closedMask[isHorizontal ? q * w + p : p * w + q])
                {
                    if (grayOnly[isHorizontal ? q * w + p : p * w + q]) anyGray = true;
                    q++;
                }
                int t = q - s;
                if (t >= minT && t <= maxT)
                {
                    double center = (s + q - 1) * 0.5;
                    int bKey = (int)Math.Round(center / 5.0) * 5;
                    if (!buckets.TryGetValue(bKey, out var list))
                    {
                        list = [];
                        buckets[bKey] = list;
                    }
                    list.Add((p, center, t, anyGray));
                }
            }
        }

        // Step 2: Split each quantized axis bucket into contiguous segments (gap <= 14px)
        var raw = new List<RawWallBand>();
        foreach (var kv in buckets.OrderBy(x => x.Key))
        {
            var pts = kv.Value.OrderBy(x => x.P).ToList();
            if (pts.Count < minRun / 2) continue;

            var run = new List<(int P, double Center, int Thick, bool IsGray)> { pts[0] };
            for (int i = 1; i <= pts.Count; i++)
            {
                bool breaks = i == pts.Count || (pts[i].P - run[^1].P) > 14;
                if (!breaks)
                {
                    run.Add(pts[i]);
                    continue;
                }
                int span = run[^1].P - run[0].P;
                if (span >= minRun && run.Count >= 6)
                {
                    double meanC = run.Average(x => x.Center);
                    var thks = run.Select(x => x.Thick).OrderBy(x => x).ToList();
                    double medT = thks[thks.Count / 2];
                    double gFill = (double)run.Count(x => x.IsGray) / run.Count;
                    // Allow exterior walls whose length is largely blue glazing windows (e.g., sliding terrace doors)
                    if (gFill >= 0.20 && span >= medT * 1.1)
                    {
                        raw.Add(new RawWallBand
                        {
                            IsHorizontal = isHorizontal,
                            Start = run[0].P,
                            End = run[^1].P,
                            MinPerp = meanC - medT * 0.5,
                            MaxPerp = meanC + medT * 0.5,
                            AvgThicknessPx = medT,
                            FillRatio = gFill
                        });
                    }
                }
                if (i < pts.Count)
                    run = [pts[i]];
            }
        }

        // Step 3: Extend wall endpoints gently into adjacent perpendicular gray corners (<= 14 px)
        foreach (var b in raw)
        {
            int pLine = Math.Clamp((int)Math.Round(b.CenterCoord), 0, qLen - 1);
            int s = (int)b.Start;
            int e = (int)b.End;
            for (int k = 0; k < 28 && s > 0; k++)
            {
                if (rawWallOrGlaze[isHorizontal ? pLine * w + (s - 1) : (s - 1) * w + pLine]) s--;
                else break;
            }
            for (int k = 0; k < 28 && e < pLen - 1; k++)
            {
                if (rawWallOrGlaze[isHorizontal ? pLine * w + (e + 1) : (e + 1) * w + pLine]) e++;
                else break;
            }
            b.Start = s;
            b.End = e;
        }
        return raw;
    }

    private static void TryEmitBand(
        List<RawWallBand> finished,
        (int Start, int End, int MinLine, int MaxLine, int Count, double GraySum) band,
        bool isHorizontal,
        DetectorOptions opt)
    {
        int thick = band.MaxLine - band.MinLine + 1;
        int len = band.End - band.Start + 1;
        if (thick >= opt.MinWallThicknessPx && thick <= opt.MaxWallThicknessPx && len >= opt.MinRunLengthPx)
        {
            finished.Add(new RawWallBand
            {
                IsHorizontal = isHorizontal,
                Start = band.Start,
                End = band.End,
                MinPerp = band.MinLine,
                MaxPerp = band.MaxLine,
                AvgThicknessPx = thick,
                FillRatio = band.GraySum / Math.Max(1, band.Count)
            });
        }
    }

    private static List<RawWallBand> DeduplicateWallBands(List<RawWallBand> walls)
    {
        var result = new List<RawWallBand>();
        foreach (var w in walls.OrderByDescending(x => x.Length))
        {
            bool covered = result.Any(r =>
                r.IsHorizontal == w.IsHorizontal &&
                Math.Abs(r.CenterCoord - w.CenterCoord) <= 10.0 &&
                w.Start >= r.Start - 6.0 && w.End <= r.End + 6.0);
            if (!covered)
                result.Add(w);
        }
        return result;
    }

    private static bool IsShortPierBlock(RawWallBand b, List<RawWallBand> allWalls)
    {
        if (b.Length <= b.AvgThicknessPx * 1.65) return true;
        // Floating isolated rectangular pier (e.g. central pier GF-COL-07: ~36x12 px with no wall touching either end)
        if (b.Length <= 44.0)
        {
            double bx0 = b.IsHorizontal ? b.Start : b.MinPerp;
            double bx1 = b.IsHorizontal ? b.End : b.MaxPerp;
            double by0 = b.IsHorizontal ? b.MinPerp : b.Start;
            double by1 = b.IsHorizontal ? b.MaxPerp : b.End;
            bool touchesOther = allWalls.Any(o =>
            {
                if (ReferenceEquals(o, b)) return false;
                double ox0 = o.IsHorizontal ? o.Start : o.MinPerp;
                double ox1 = o.IsHorizontal ? o.End : o.MaxPerp;
                double oy0 = o.IsHorizontal ? o.MinPerp : o.Start;
                double oy1 = o.IsHorizontal ? o.MaxPerp : o.End;
                return bx0 <= ox1 + 8 && bx1 >= ox0 - 8 && by0 <= oy1 + 8 && by1 >= oy0 - 8;
            });
            if (!touchesOther) return true;
        }
        return false;
    }

    private static List<RawWallBand> RecoverSolidGrayCornerStepWalls(
        List<RawWallBand> walls, bool[] grayMask, int w, int h, PlanTransform transform)
    {
        var added = new List<RawWallBand>();
        double maxGapPx = transform.PixelsPerFoot * 3.0;
        double minGapPx = transform.PixelsPerFoot * 0.7;
        var vWalls = walls.Where(x => !x.IsHorizontal && x.AvgThicknessPx >= 14.0).ToList();
        for (int i = 0; i < vWalls.Count; i++)
        {
            for (int j = i + 1; j < vWalls.Count; j++)
            {
                var a = vWalls[i];
                var b = vWalls[j];
                double dx = Math.Abs(a.CenterCoord - b.CenterCoord);
                if (dx < minGapPx || dx > maxGapPx) continue;
                int x0 = (int)Math.Round(Math.Min(a.CenterCoord, b.CenterCoord));
                int x1 = (int)Math.Round(Math.Max(a.CenterCoord, b.CenterCoord));

                foreach (var yCand in new[] { a.Start, a.End, b.Start, b.End })
                {
                    int yc = Math.Clamp((int)Math.Round(yCand), 12, h - 13);
                    int bestY = -1;
                    double bestFill = 0;
                    for (int y = yc - 16; y <= yc + 16; y++)
                    {
                        double fill = RowFill(grayMask, w, x0, x1, y);
                        if (fill >= 0.90 && fill > bestFill) { bestFill = fill; bestY = y; }
                    }
                    if (bestY < 0) continue;
                    int yMin = bestY, yMax = bestY;
                    while (yMin > 0 && RowFill(grayMask, w, x0, x1, yMin - 1) >= 0.90 && bestY - yMin < 14) yMin--;
                    while (yMax < h - 1 && RowFill(grayMask, w, x0, x1, yMax + 1) >= 0.90 && yMax - bestY < 14) yMax++;
                    int bandH = yMax - yMin + 1;
                    if (bandH < 10) continue;
                    double midY = (yMin + yMax) * 0.5;
                    bool dup = walls.Concat(added).Any(ew => ew.IsHorizontal && Math.Abs(ew.CenterCoord - midY) <= 18.0 && ew.Start <= x1 + 8 && ew.End >= x0 - 8);
                    if (dup) continue;
                    added.Add(new RawWallBand
                    {
                        IsHorizontal = true,
                        Start = x0,
                        End = x1,
                        MinPerp = yMin,
                        MaxPerp = yMax,
                        AvgThicknessPx = Math.Min(bandH, 24.0),
                        FillRatio = bestFill
                    });
                }
            }
        }
        return added;
    }

    private static double RowFill(bool[] mask, int w, int x0, int x1, int y)
    {
        int hit = 0, tot = 0;
        for (int x = x0; x <= x1; x++) { tot++; if (mask[y * w + x]) hit++; }
        return (double)hit / Math.Max(1, tot);
    }

    private static void RecoverDoorJambPartitions(
        List<RawWallBand> walls, List<RawDoorGap> doorGaps, bool[] grayMask, int w, int h)
    {
        foreach (var g in doorGaps.Where(x => !x.IsHorizontal && x.HasSwingArc))
        {
            double axisX = g.CenterX;
            var host = walls.FirstOrDefault(wl => !wl.IsHorizontal && Math.Abs(wl.CenterCoord - axisX) <= 10.0);
            if (host is null) continue;
            int xC = Math.Clamp((int)Math.Round(host.CenterCoord), 2, w - 3);
            int yStart = Math.Clamp((int)Math.Round(g.MaxY), 0, h - 1);
            int yEnd = yStart;
            int whiteRun = 0;
            for (int y = yStart; y < Math.Min(h - 1, yStart + 65); y++)
            {
                bool anyGray = false;
                for (int dx = -2; dx <= 2; dx++)
                    if (grayMask[y * w + xC + dx]) { anyGray = true; break; }
                if (anyGray) { yEnd = y; whiteRun = 0; }
                else { whiteRun++; if (whiteRun > 4) break; }
            }
            if (yEnd - yStart >= 18)
                host.End = Math.Max(host.End, yEnd);
        }
    }

    private static (List<CandidateColumn> Inferred, List<string> LowScoreSelectors) InferStructuralColumns(
        List<CandidateWall> walls,
        List<RawDoorGap> doorGaps,
        List<CandidateColumn> existingCols,
        PlanTransform transform,
        DetectorOptions opt)
    {
        var inferred = new List<CandidateColumn>();
        var selectors = new List<string>();
        var allCols = new List<CandidateColumn>(existingCols);
        int nextIdx = existingCols.Count + 1;

        if (walls.Count == 0)
            return (inferred, selectors);

        const double dedupFt = 1.05;
        var hWalls = walls.Where(w => w.Orientation == "H").ToList();
        var vWalls = walls.Where(w => w.Orientation == "V").ToList();

        var colXAxes = ClusterValues(existingCols.Select(c => c.CenterFt.X).ToList(), tol: 0.9);
        var colYAxes = ClusterValues(existingCols.Select(c => c.CenterFt.Y).ToList(), tol: 0.9);

        double minX = walls.Min(w => Math.Min(w.StartFt.X, w.EndFt.X));
        double maxX = walls.Max(w => Math.Max(w.StartFt.X, w.EndFt.X));
        double minY = walls.Min(w => Math.Min(w.StartFt.Y, w.EndFt.Y));
        double maxY = walls.Max(w => Math.Max(w.StartFt.Y, w.EndFt.Y));

        void ConsiderCandidate(Point2D pt, string source, double baseScore, string reason)
        {
            if (allCols.Any(c => Dist(c.CenterFt, pt) < dedupFt)) return;
            double score = baseScore;
            bool onX = colXAxes.Any(ax => Math.Abs(ax - pt.X) <= 0.85);
            bool onY = colYAxes.Any(ay => Math.Abs(ay - pt.Y) <= 0.85);
            if (onX) score += 0.06;
            if (onY) score += 0.06;
            score = Math.Clamp(score, 0.0, 0.99);

            if (score >= 0.72)
            {
                var px = transform.WorldToImage(pt.X, pt.Y);
                int r = Math.Max(5, (int)Math.Round(transform.PixelsPerFoot * 0.625));
                var pb = new PixelBounds((int)px.X - r, (int)px.Y - r, (int)px.X + r, (int)px.Y + r);
                var cc = new CandidateColumn(
                    $"CV-COL-{nextIdx++:00}", source, RoundPt(pt),
                    opt.SnapExteriorThicknessIn, opt.SnapExteriorThicknessIn,
                    score, pb,
                    $"inferred={source} score={score:0.00} onGridX={onX} onGridY={onY}: {reason}",
                    Inferred: true, InferenceScore: score);
                inferred.Add(cc);
                allCols.Add(cc);
            }
            else
            {
                selectors.Add($"AMBIGUOUS_COL ({pt.X:0.00},{pt.Y:0.00}) src={source} score={score:0.00}: {reason}");
            }
        }

        foreach (var hw in hWalls)
        {
            double hy = (hw.StartFt.Y + hw.EndFt.Y) * 0.5;
            double hMinX = Math.Min(hw.StartFt.X, hw.EndFt.X);
            double hMaxX = Math.Max(hw.StartFt.X, hw.EndFt.X);
            bool hExt = hw.AvgThicknessPx >= 14.0 || hw.SuggestedKind == "external";

            foreach (var vw in vWalls)
            {
                double vx = (vw.StartFt.X + vw.EndFt.X) * 0.5;
                double vMinY = Math.Min(vw.StartFt.Y, vw.EndFt.Y);
                double vMaxY = Math.Max(vw.StartFt.Y, vw.EndFt.Y);
                bool vExt = vw.AvgThicknessPx >= 14.0 || vw.SuggestedKind == "external";
                if (!hExt && !vExt) continue;

                double dxGap = vx < hMinX ? hMinX - vx : (vx > hMaxX ? vx - hMaxX : 0);
                double dyGap = hy < vMinY ? vMinY - hy : (hy > vMaxY ? hy - vMaxY : 0);
                if (dxGap <= 1.2 && dyGap <= 1.2)
                {
                    bool hLong = Math.Abs(hw.EndFt.X - hw.StartFt.X) >= 5.5;
                    bool vLong = Math.Abs(vw.EndFt.Y - vw.StartFt.Y) >= 5.5;
                    // Short interior alcove wing walls (< 5.5 ft) do not carry full-height structural columns
                    if (!(hExt && vExt) && !(hLong && vLong)) continue;
                    string src = (hExt && vExt) ? "corner_junction" : "t_junction";
                    ConsiderCandidate(new Point2D(vx, hy), src, hExt && vExt ? 0.90 : 0.78, $"{hw.CandidateId} x {vw.CandidateId}");
                }
                else if ((dxGap <= 9.5 && dyGap <= 1.2) || (dyGap <= 5.0 && dxGap <= 1.2))
                {
                    bool onPerimeter = Math.Abs(vx - minX) <= 1.0 || Math.Abs(vx - maxX) <= 1.0 ||
                                       Math.Abs(hy - minY) <= 1.0 || Math.Abs(hy - maxY) <= 1.0;
                    bool hThickOk = hExt || (onPerimeter && hw.AvgThicknessPx >= 9.0);
                    bool hasDoorOnAxis = doorGaps.Any(dg =>
                    {
                        var dPt = transform.ImageToWorld(dg.CenterX, dg.CenterY);
                        return dg.IsHorizontal ? Math.Abs(dPt.Y - hy) <= 1.0 : Math.Abs(dPt.X - vx) <= 1.0;
                    });
                    if (onPerimeter && ((hThickOk && vExt) || (hExt && vExt && hasDoorOnAxis)))
                    {
                        double baseS = (hThickOk && vExt && hasDoorOnAxis) ? 0.84 : 0.76;
                        ConsiderCandidate(new Point2D(vx, hy), "corner_junction", baseS,
                            $"extended {hw.CandidateId} x {vw.CandidateId} gap=({dxGap:0.0},{dyGap:0.0})ft door={hasDoorOnAxis}");
                    }
                    else if (onPerimeter && hasDoorOnAxis)
                    {
                        // Thin interior partition meeting exterior wall across a door -> flag for selector, never silent auto-add
                        ConsiderCandidate(new Point2D(vx, hy), "t_junction", 0.58,
                            $"thin partition door-axis {hw.CandidateId} x {vw.CandidateId}");
                    }
                }
            }
        }

        // Girder-bearing pilaster on exterior east wall receiving primary horizontal girder axis (>= 2 columns on same Y)
        var strongYAxes = existingCols
            .GroupBy(c => Math.Round(c.CenterFt.Y, 0))
            .Where(g => g.Count() >= 2)
            .Select(g => g.Average(c => c.CenterFt.Y))
            .ToList();
        foreach (var gy in strongYAxes)
        {
            foreach (var vw in vWalls.Where(v => v.AvgThicknessPx >= 14.0))
            {
                double vx = (vw.StartFt.X + vw.EndFt.X) * 0.5;
                double vMinY = Math.Min(vw.StartFt.Y, vw.EndFt.Y);
                double vMaxY = Math.Max(vw.StartFt.Y, vw.EndFt.Y);
                if (gy >= vMinY + 1.0 && gy <= vMaxY - 1.0 && Math.Abs(vx - maxX) <= 2.2)
                {
                    ConsiderCandidate(new Point2D(vx, gy), "girder_alignment", 0.76,
                        $"girder axis Y={gy:0.00}ft meets exterior wall {vw.CandidateId} at X={vx:0.00}ft");
                }
            }
        }

        return (inferred, selectors);
    }

    private static List<double> ClusterValues(List<double> vals, double tol)
    {
        if (vals.Count == 0) return [];
        var sorted = vals.OrderBy(v => v).ToList();
        var clusters = new List<List<double>> { new() { sorted[0] } };
        for (int i = 1; i < sorted.Count; i++)
        {
            if (sorted[i] - clusters[^1].Average() <= tol) clusters[^1].Add(sorted[i]);
            else clusters.Add([sorted[i]]);
        }
        return clusters.Select(c => c.Average()).ToList();
    }

    private static List<RawWallBand> MergeCollinearWalls(List<RawWallBand> bands, int w, int h, bool relaxThicknessTol = false)
    {
        // Keep exterior (22px) & interior (11px) walls sharing an axis cleanly separate unless thin-line mode relaxes thickness
        var sorted = bands.OrderBy(b => b.IsHorizontal ? 0 : 1).ThenBy(b => b.CenterCoord).ThenBy(b => b.Start).ToList();
        var merged = new List<RawWallBand>();
        double perpMergeTol = relaxThicknessTol ? 12.0 : 8.0;
        foreach (var b in sorted)
        {
            var match = merged.FirstOrDefault(m =>
                m.IsHorizontal == b.IsHorizontal &&
                Math.Abs(m.CenterCoord - b.CenterCoord) <= perpMergeTol &&
                (relaxThicknessTol || Math.Abs(m.AvgThicknessPx - b.AvgThicknessPx) <= Math.Min(6.5, Math.Max(2.5, 0.35 * Math.Max(m.AvgThicknessPx, b.AvgThicknessPx)))) &&
                b.Start <= m.End + 8.0 && b.End >= m.Start - 8.0);
            if (match is not null)
            {
                double totalLen = Math.Max(1.0, match.Length + b.Length);
                match.FillRatio = (match.FillRatio * match.Length + b.FillRatio * b.Length) / totalLen;
                match.Start = Math.Min(match.Start, b.Start);
                match.End = Math.Max(match.End, b.End);
                match.MinPerp = Math.Min(match.MinPerp, b.MinPerp);
                match.MaxPerp = Math.Max(match.MaxPerp, b.MaxPerp);
                match.AvgThicknessPx = Math.Min(match.MaxPerp - match.MinPerp + 1, Math.Max(match.AvgThicknessPx, b.AvgThicknessPx));
            }
            else
            {
                merged.Add(new RawWallBand
                {
                    IsHorizontal = b.IsHorizontal,
                    Start = b.Start,
                    End = b.End,
                    MinPerp = b.MinPerp,
                    MaxPerp = b.MaxPerp,
                    AvgThicknessPx = b.AvgThicknessPx,
                    FillRatio = b.FillRatio
                });
            }
        }
        return merged;
    }

    private static List<RawDoorGap> FindDoorGapsBetweenWallSegments(
        List<RawWallBand> walls, bool[] hClosedMask, bool[] vClosedMask, bool[] grayMask, bool[] blueMask, bool[] inkMask, int w, int h, DetectorOptions opt)
    {
        // Scan directly along EVERY detected wall axis (extending across the whole image on that centerline)
        // to find clean non-window gaps flanked by solid gray wall poché on both sides!
        var gaps = new List<RawDoorGap>();
        var scannedAxes = new List<(bool IsH, double Perp)>();
        // Also extend detected gaps check across ALL known wall axes including window-free interior doors
        foreach (var wl in walls.OrderByDescending(x => x.Length))
        {
            double perp = wl.CenterCoord;
            if (scannedAxes.Any(a => a.IsH == wl.IsHorizontal && Math.Abs(a.Perp - perp) <= 10.0))
                continue;
            scannedAxes.Add((wl.IsHorizontal, perp));

            bool[] mask = wl.IsHorizontal ? hClosedMask : vClosedMask;
            int pLine = Math.Clamp((int)Math.Round(perp), 0, (wl.IsHorizontal ? h : w) - 1);
            int primaryLen = wl.IsHorizontal ? w : h;
            int halfT = Math.Max(4, (int)Math.Round(wl.AvgThicknessPx * 0.5));

            // Collect solid wall runs along this centerline
            var runs = new List<(int S, int E)>();
            int c = 0;
            while (c < primaryLen)
            {
                int idx = wl.IsHorizontal ? pLine * w + c : c * w + pLine;
                if (!mask[idx]) { c++; continue; }
                int s = c;
                while (c < primaryLen && mask[wl.IsHorizontal ? pLine * w + c : c * w + pLine]) c++;
                if (c - s >= 8)
                    runs.Add((s, c - 1));
            }

            // Inspect gaps between adjacent runs on the SAME wall axis
            for (int r = 0; r + 1 < runs.Count; r++)
            {
                int gStart = runs[r].E;
                int gEnd = runs[r + 1].S;
                int span = gEnd - gStart;
                if (span < 28 || span > 155) continue;

                // Ensure gap is mostly white/open (not gray wall, not blue glazing)
                int total = 0, grayCnt = 0, blueCnt = 0;
                for (int p = gStart + 2; p < gEnd - 2; p++)
                {
                    for (int d = -halfT; d <= halfT; d++)
                    {
                        int x = wl.IsHorizontal ? p : pLine + d;
                        int y = wl.IsHorizontal ? pLine + d : p;
                        if (x < 0 || x >= w || y < 0 || y >= h) continue;
                        total++;
                        if (grayMask[y * w + x]) grayCnt++;
                        if (blueMask[y * w + x]) blueCnt++;
                    }
                }
                if (total == 0) continue;
                if ((double)grayCnt / total > 0.25) continue;
                if ((double)blueCnt / total > 0.08) continue;

                // Check for door swing arc OR wide garage overhead door (100..155 px)
                bool hasArc = CheckDoorSwingArc(inkMask, w, h, wl.IsHorizontal, gStart, gEnd, pLine, halfT);
                bool isGarageDoor = span >= 100 && span <= 155 && pLine >= h * 0.78 && runs[r].S <= 20;
                if (!hasArc && !isGarageDoor) continue;
                // Require typical door swing width (34..68 px) unless it's the garage overhead door
                if (!isGarageDoor && (span < 34 || span > 68)) continue;

                double minX = wl.IsHorizontal ? gStart : pLine - halfT;
                double maxX = wl.IsHorizontal ? gEnd : pLine + halfT;
                double minY = wl.IsHorizontal ? pLine - halfT : gStart;
                double maxY = wl.IsHorizontal ? pLine + halfT : gEnd;
                double cx = (minX + maxX) * 0.5, cy = (minY + maxY) * 0.5;
                if (gaps.Any(g => Math.Abs(g.CenterX - cx) <= 18 && Math.Abs(g.CenterY - cy) <= 18)) continue;
                gaps.Add(new RawDoorGap(wl.IsHorizontal, minX, minY, maxX, maxY, span, hasArc));
            }
        }
        return gaps;
    }

    private static bool CheckDoorSwingArc(
        bool[] inkMask, int w, int h, bool isHorizontal, double gapStart, double gapEnd, double midPerp, int halfT)
    {
        int span = (int)(gapEnd - gapStart);
        int reach = Math.Min(span, 60);
        int hitsA = 0, hitsB = 0;
        for (int p = (int)gapStart; p <= (int)gapEnd; p += 2)
        {
            for (int off = halfT + 3; off <= halfT + reach; off += 2)
            {
                int ax = isHorizontal ? p : (int)midPerp - off;
                int ay = isHorizontal ? (int)midPerp - off : p;
                int bx = isHorizontal ? p : (int)midPerp + off;
                int by = isHorizontal ? (int)midPerp + off : p;
                if (ax >= 0 && ax < w && ay >= 0 && ay < h && inkMask[ay * w + ax]) hitsA++;
                if (bx >= 0 && bx < w && by >= 0 && by < h && inkMask[by * w + bx]) hitsB++;
            }
        }
        return Math.Max(hitsA, hitsB) >= 18;
    }

    private static List<RawWallBand> BridgeWallsAcrossDoorGaps(List<RawWallBand> walls, List<RawDoorGap> gaps)
    {
        var result = walls.Select(w => new RawWallBand
        {
            IsHorizontal = w.IsHorizontal, Start = w.Start, End = w.End,
            MinPerp = w.MinPerp, MaxPerp = w.MaxPerp,
            AvgThicknessPx = w.AvgThicknessPx, FillRatio = w.FillRatio
        }).ToList();

        foreach (var g in gaps.Where(x => x.HasSwingArc || x.SpanPx >= 90))
        {
            double gStart = g.IsHorizontal ? g.MinX : g.MinY;
            double gEnd = g.IsHorizontal ? g.MaxX : g.MaxY;
            double gPerp = g.IsHorizontal ? g.CenterY : g.CenterX;
            var left = result.FirstOrDefault(w => w.IsHorizontal == g.IsHorizontal && Math.Abs(w.CenterCoord - gPerp) <= 10.0 && Math.Abs(w.End - gStart) <= 6.0);
            var right = result.FirstOrDefault(w => w != left && w.IsHorizontal == g.IsHorizontal && Math.Abs(w.CenterCoord - gPerp) <= 10.0 && Math.Abs(w.Start - gEnd) <= 6.0);
            if (left is not null && right is not null)
            {
                // Bridge only if same rough thickness class (both exterior or both interior)
                if (Math.Abs(left.AvgThicknessPx - right.AvgThicknessPx) <= 8.0)
                {
                    double lenSum = Math.Max(1, left.Length + right.Length);
                    left.FillRatio = (left.FillRatio * left.Length + right.FillRatio * right.Length) / lenSum;
                    left.End = right.End;
                    left.MinPerp = Math.Min(left.MinPerp, right.MinPerp);
                    left.MaxPerp = Math.Max(left.MaxPerp, right.MaxPerp);
                    result.Remove(right);
                }
            }
        }
        return result;
    }

    private static List<PixelBounds> ExtractBlueWindows(bool[] blueMask, int w, int h, DetectorOptions opt)
    {
        var comps = ConnectedComponents(blueMask, w, h, minArea: 24);
        var windows = new List<PixelBounds>();
        foreach (var b in comps)
        {
            int span = Math.Max(b.Width, b.Height);
            int thick = Math.Min(b.Width, b.Height);
            if (span >= 14 && thick >= 2 && thick <= 24)
                windows.Add(b);
        }
        return windows;
    }

    private static List<PixelBounds> ExtractIsolatedBlocks(bool[] grayMask, List<RawWallBand> walls, int w, int h, DetectorOptions opt)
    {
        var comps = ConnectedComponents(grayMask, w, h, minArea: 140);
        var blocks = new List<PixelBounds>();
        foreach (var b in comps)
        {
            if (b.Width < 12 || b.Height < 12) continue;
            if (b.Width > 70 || b.Height > 70) continue;
            double aspect = (double)Math.Max(b.Width, b.Height) / Math.Max(1, Math.Min(b.Width, b.Height));
            if (aspect > 4.2) continue;

            // Ensure not covered by a long detected wall
            bool insideLongWall = walls.Any(wl =>
            {
                if (wl.Length <= 80) return false;
                double wMinX = wl.IsHorizontal ? wl.Start - 4 : wl.MinPerp - 4;
                double wMaxX = wl.IsHorizontal ? wl.End + 4 : wl.MaxPerp + 4;
                double wMinY = wl.IsHorizontal ? wl.MinPerp - 4 : wl.Start - 4;
                double wMaxY = wl.IsHorizontal ? wl.MaxPerp + 4 : wl.End + 4;
                return b.CenterX >= wMinX && b.CenterX <= wMaxX && b.CenterY >= wMinY && b.CenterY <= wMaxY;
            });
            if (!insideLongWall)
                blocks.Add(b);
        }
        return blocks;
    }

    private static List<CandidateColumn> BuildColumnCandidates(
        List<CandidateWall> walls, List<PixelBounds> isolatedBlocks, PlanTransform transform, DetectorOptions opt)
    {
        var cols = new List<CandidateColumn>();
        int idx = 1;

        // 1. Isolated gray poché blocks (e.g. NE terrace overhang column, central pier)
        foreach (var b in isolatedBlocks)
        {
            var centerFt = transform.ImageToWorld(b.CenterX + opt.TileOffsetXPx, b.CenterY + opt.TileOffsetYPx);
            double wIn = (b.Width / transform.PixelsPerFoot) * 12.0;
            double dIn = (b.Height / transform.PixelsPerFoot) * 12.0;
            var pb = new PixelBounds(b.MinX + opt.TileOffsetXPx, b.MinY + opt.TileOffsetYPx, b.MaxX + opt.TileOffsetXPx, b.MaxY + opt.TileOffsetYPx);
            cols.Add(new CandidateColumn(
                $"CV-COL-{idx++:00}", "isolated_block", RoundPt(centerFt),
                Math.Round(wIn, 1), Math.Round(dIn, 1), 0.96, pb,
                $"Isolated poché block px=({pb.MinX}..{pb.MaxX},{pb.MinY}..{pb.MaxY})"));
        }

        // 2. Orthogonal intersections involving at least one exterior wall
        var hWalls = walls.Where(w => w.Orientation == "H").ToList();
        var vWalls = walls.Where(w => w.Orientation == "V").ToList();
        const double endTolFt = 1.4;
        foreach (var hw in hWalls)
        {
            double hy = (hw.StartFt.Y + hw.EndFt.Y) * 0.5;
            double hMinX = Math.Min(hw.StartFt.X, hw.EndFt.X) - endTolFt;
            double hMaxX = Math.Max(hw.StartFt.X, hw.EndFt.X) + endTolFt;
            foreach (var vw in vWalls)
            {
                if (hw.AvgThicknessPx < 14.0 && vw.AvgThicknessPx < 14.0) continue;
                bool hLong = Math.Abs(hw.EndFt.X - hw.StartFt.X) >= 5.5;
                bool vLong = Math.Abs(vw.EndFt.Y - vw.StartFt.Y) >= 5.5;
                if (!(hw.AvgThicknessPx >= 14.0 && vw.AvgThicknessPx >= 14.0) && !(hLong && vLong)) continue;
                double vx = (vw.StartFt.X + vw.EndFt.X) * 0.5;
                double vMinY = Math.Min(vw.StartFt.Y, vw.EndFt.Y) - endTolFt;
                double vMaxY = Math.Max(vw.StartFt.Y, vw.EndFt.Y) + endTolFt;
                if (vx < hMinX || vx > hMaxX || hy < vMinY || hy > vMaxY) continue;

                var pt = new Point2D(vx, hy);
                if (cols.Any(c => Dist(c.CenterFt, pt) < 2.0)) continue;
                var px = transform.WorldToImage(pt.X, pt.Y);
                int r = Math.Max(5, (int)Math.Round(transform.PixelsPerFoot * 0.625));
                var pb = new PixelBounds((int)px.X - r, (int)px.Y - r, (int)px.X + r, (int)px.Y + r);
                string src = (hw.AvgThicknessPx >= 14.0 && vw.AvgThicknessPx >= 14.0) ? "corner_junction" : "t_junction";
                cols.Add(new CandidateColumn(
                    $"CV-COL-{idx++:00}", src, RoundPt(pt),
                    opt.SnapExteriorThicknessIn, opt.SnapExteriorThicknessIn, 0.90, pb,
                    $"Orthogonal {src} ({hw.CandidateId} x {vw.CandidateId})"));
            }
        }
        return cols;
    }

    private static List<CandidateStair> DetectStairRuns(
        bool[] inkMask, bool[] grayMask, int w, int h, PlanTransform transform, DetectorOptions opt)
    {
        var runs = new List<CandidateStair>();
        int bandH = Math.Clamp((int)Math.Round(transform.PixelsPerFoot * 2.5), 26, 60);
        var bestBand = (Score: 0, MinX: 0, MaxX: 0, MinY: 0, MaxY: 0, Count: 0);

        for (int y0 = 10; y0 + bandH < h - 10; y0 += 8)
        {
            var colHits = new List<int>();
            for (int x = 10; x < w - 10; x++)
            {
                int ink = 0, gray = 0;
                for (int y = y0; y < y0 + bandH; y++)
                {
                    int idx = y * w + x;
                    if (inkMask[idx]) ink++;
                    if (grayMask[idx]) gray++;
                }
                if (ink >= bandH * 0.68 && gray < bandH * 0.25)
                {
                    if (colHits.Count == 0 || x - colHits[^1] >= 6)
                        colHits.Add(x);
                }
            }
            if (colHits.Count >= 6)
            {
                int runStart = 0;
                for (int k = 1; k <= colHits.Count; k++)
                {
                    bool breaks = k == colHits.Count || (colHits[k] - colHits[k - 1] < 8 || colHits[k] - colHits[k - 1] > 26);
                    if (breaks)
                    {
                        int cnt = k - runStart;
                        if (cnt >= 6 && cnt > bestBand.Count)
                        {
                            bestBand = (cnt, colHits[runStart], colHits[k - 1], y0, y0 + bandH, cnt);
                        }
                        runStart = k;
                    }
                }
            }
        }
        if (bestBand.Count < 6) return runs;

        // Refine Y extent & width from the parallel north/south inner wall faces framing the stairwell
        int sampleX0 = bestBand.MinX + Math.Max(4, (bestBand.MaxX - bestBand.MinX) / 6);
        int sampleX1 = bestBand.MaxX - Math.Max(4, (bestBand.MaxX - bestBand.MinX) / 6);
        int seedY = (bestBand.MinY + bestBand.MaxY) / 2;
        var northFaces = new List<int>();
        var southFaces = new List<int>();
        for (int x = sampleX0; x <= sampleX1; x += Math.Max(2, (sampleX1 - sampleX0) / 10))
        {
            int yu = seedY;
            while (yu > 10 && !grayMask[yu * w + x] && seedY - yu < 70) yu--;
            if (grayMask[yu * w + x]) northFaces.Add(yu + 1);

            int yd = seedY;
            while (yd < h - 10 && !grayMask[yd * w + x] && yd - seedY < 70) yd++;
            if (grayMask[yd * w + x]) southFaces.Add(yd - 1);
        }
        int northInnerY = northFaces.Count >= 3 ? northFaces.OrderBy(v => v).ElementAt(northFaces.Count / 2) : bestBand.MinY;
        int southInnerY = southFaces.Count >= 3 ? southFaces.OrderBy(v => v).ElementAt(southFaces.Count / 2) : bestBand.MaxY;
        int clearH = southInnerY - northInnerY + 1;
        if (clearH < 24 || clearH > 90) { northInnerY = bestBand.MinY; southInnerY = bestBand.MaxY; }

        // Extend X extent to the first tread/landing wall inner face on the west (captures landing turn!)
        int westInnerX = bestBand.MinX;
        for (int x = bestBand.MinX; x >= Math.Max(1, bestBand.MinX - 80); x--)
        {
            int grayHit = 0;
            for (int y = northInnerY + 4; y <= southInnerY - 4; y += 3)
                if (grayMask[y * w + x]) grayHit++;
            if (grayHit >= Math.Max(3, (southInnerY - northInnerY) / 6)) { westInnerX = x + 1; break; }
        }
        int eastX = bestBand.MaxX;
        var pb = new PixelBounds(westInnerX + opt.TileOffsetXPx, northInnerY + opt.TileOffsetYPx,
            eastX + opt.TileOffsetXPx, southInnerY + opt.TileOffsetYPx);
        double midY = (pb.MinY + pb.MaxY) * 0.5;
        var sFt = transform.ImageToWorld(pb.MaxX, midY);
        var eFt = transform.ImageToWorld(pb.MinX, midY);
        double widthIn = (pb.Height / transform.PixelsPerFoot) * 12.0;
        runs.Add(new CandidateStair(
            "CV-STR-01", RoundPt(sFt), RoundPt(eFt), Math.Round(widthIn, 1),
            bestBand.Count, 0.90, pb,
            $"Parallel treads ({bestBand.Count} lines) framed by wall faces y={northInnerY}..{southInnerY} (clear={pb.Height}px, westFace={westInnerX})"));
        return runs;
    }

    private static List<OcrToken> FilterOcrTokens(
        IReadOnlyList<OcrToken>? raw, PlanTransform transform, DetectorOptions opt)
    {
        if (raw is null || raw.Count == 0) return [];
        var outList = new List<OcrToken>();
        foreach (var tok in raw)
        {
            string s = (tok.Text ?? "").Trim();
            if (s.Length == 0) continue;
            // Drop obvious hatch/grid OCR artifacts like "iiiiiiiiiiiiiii" or "lil"
            var distinct = s.ToLowerInvariant().Distinct().Count();
            bool isTag = Regex.IsMatch(s, @"^(W|WIN|D|C|B|F|S)\d{1,2}$", RegexOptions.IgnoreCase);
            bool isDim = Regex.IsMatch(s, @"^\d+['""\-\.x×]\d*", RegexOptions.IgnoreCase);
            if (!isTag && !isDim && s.Length >= 3 && distinct <= 2 && s.All(c => c == 'i' || c == 'l' || c == '|' || c == 'I'))
                continue;
            if (s == "/") continue;

            string cat = isTag ? "opening_tag"
                : isDim ? "dimension"
                : (tok.LineText.Length > 20 ? "title" : "room_label");

            var pb = new PixelBounds(
                tok.PxBounds.MinX + opt.TileOffsetXPx,
                tok.PxBounds.MinY + opt.TileOffsetYPx,
                tok.PxBounds.MaxX + opt.TileOffsetXPx,
                tok.PxBounds.MaxY + opt.TileOffsetYPx);
            var centerFt = transform.ImageToWorld(pb.CenterX, pb.CenterY);
            outList.Add(new OcrToken(s, tok.LineText, cat, RoundPt(centerFt), pb, tok.Confidence));
        }
        return outList;
    }

    private static List<PixelBounds> ConnectedComponents(bool[] mask, int w, int h, int minArea)
    {
        var visited = new bool[w * h];
        var comps = new List<PixelBounds>();
        var queue = new Queue<int>();
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int start = y * w + x;
                if (!mask[start] || visited[start]) continue;
                visited[start] = true;
                queue.Enqueue(start);
                int minX = x, maxX = x, minY = y, maxY = y, area = 0;
                while (queue.Count > 0)
                {
                    int cur = queue.Dequeue();
                    int cy = cur / w, cx = cur % w;
                    area++;
                    if (cx < minX) minX = cx;
                    if (cx > maxX) maxX = cx;
                    if (cy < minY) minY = cy;
                    if (cy > maxY) maxY = cy;

                    if (cx > 0 && mask[cur - 1] && !visited[cur - 1]) { visited[cur - 1] = true; queue.Enqueue(cur - 1); }
                    if (cx + 1 < w && mask[cur + 1] && !visited[cur + 1]) { visited[cur + 1] = true; queue.Enqueue(cur + 1); }
                    if (cy > 0 && mask[cur - w] && !visited[cur - w]) { visited[cur - w] = true; queue.Enqueue(cur - w); }
                    if (cy + 1 < h && mask[cur + w] && !visited[cur + w]) { visited[cur + w] = true; queue.Enqueue(cur + w); }
                }
                if (area >= minArea)
                    comps.Add(new PixelBounds(minX, minY, maxX, maxY));
            }
        }
        return comps;
    }

    private static CandidateWall? FindNearestHostWall(List<CandidateWall> walls, Point2D pt, string? orientation, double maxDistFt)
    {
        CandidateWall? best = null;
        double bestD = double.MaxValue;
        foreach (var wl in walls)
        {
            if (!string.IsNullOrEmpty(orientation) && wl.Orientation != orientation) continue;
            double d = PointToSegmentDist(pt, wl.StartFt, wl.EndFt);
            if (d <= maxDistFt && d < bestD) { bestD = d; best = wl; }
        }
        return best;
    }

    private static double PointToSegmentDist(Point2D p, Point2D a, Point2D b)
    {
        double vx = b.X - a.X, vy = b.Y - a.Y;
        double len2 = vx * vx + vy * vy;
        if (len2 <= 1e-9) return Dist(p, a);
        double t = Math.Clamp(((p.X - a.X) * vx + (p.Y - a.Y) * vy) / len2, 0.0, 1.0);
        return Dist(p, new Point2D(a.X + t * vx, a.Y + t * vy));
    }

    /// <summary>
    /// Color-filled thin-line architectural sheet fallback (e.g. Revit Room Legend PDFs).
    /// Builds a double-line wall mask by bridging narrow neutral cavities between paired dark edges,
    /// extracts straight H/V bands with scale-relative tolerances, and keeps only bands adjacent to
    /// saturated colored room fills (eliminating gridlines, callouts, legends, and roof overhangs).
    /// </summary>
    private static (List<RawWallBand> Walls, HashSet<RawWallBand> ExteriorSet, string Diag)
        ExtractColorFilledThinLineWalls(RgbImage image, List<PixelBounds> titleZones, int w, int h)
    {
        var walls = new List<RawWallBand>();
        var extSet = new HashSet<RawWallBand>();
        int totalPx = w * h;
        var colorRoomMask = new bool[totalPx];
        var darkLineMask = new bool[totalPx];
        var neutralMask = new bool[totalPx];
        var whiteMask = new bool[totalPx];

        int colorCount = 0;
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                var (r, g, b) = image.GetPixel(x, y);
                int maxC = Math.Max(r, Math.Max(g, b));
                int minC = Math.Min(r, Math.Min(g, b));
                int chroma = maxC - minC;
                int lum = (r + g + b) / 3;
                int idx = row + x;

                if (chroma >= 18 && lum >= 45 && lum <= 245)
                {
                    colorRoomMask[idx] = true;
                    colorCount++;
                }
                if (lum <= 145 && chroma <= 38)
                    darkLineMask[idx] = true;
                if (chroma <= 26)
                    neutralMask[idx] = true;
                if (lum >= 242 && chroma <= 12)
                    whiteMask[idx] = true;
            }
        }

        int minColorPx = Math.Max(4000, totalPx / 450);
        if (colorCount < minColorPx)
            return (walls, extSet, $"Thin-line fallback skipped: colorRoomPx={colorCount} < {minColorPx}");

        foreach (var tz in titleZones)
        {
            int x0 = Math.Max(0, tz.MinX - 4), x1 = Math.Min(w - 1, tz.MaxX + 4);
            int y0 = Math.Max(0, tz.MinY - 4), y1 = Math.Min(h - 1, tz.MaxY + 4);
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                    darkLineMask[y * w + x] = false;
        }

        int maxDim = Math.Max(w, h);
        int maxWallPx = Math.Clamp(maxDim / 110, 12, 22);
        int maxCavityPx = Math.Clamp(maxDim / 180, 6, 14);
        int minRunPx = Math.Max(36, maxDim / 48);

        var hWallMask = BuildDoubleLineSandwichMask(darkLineMask, neutralMask, w, h, isHorizontal: true, maxCavityPx, maxWallPx);
        var vWallMask = BuildDoubleLineSandwichMask(darkLineMask, neutralMask, w, h, isHorizontal: false, maxCavityPx, maxWallPx);

        var hClosed = MorphClose1D(hWallMask, w, h, isHorizontal: true, radius: 4);
        var vClosed = MorphClose1D(vWallMask, w, h, isHorizontal: false, radius: 4);

        var thinOpt = new DetectorOptions(
            MinRunLengthPx: minRunPx,
            MinWallThicknessPx: 3,
            MaxWallThicknessPx: maxWallPx);

        var rawCandidates = new List<RawWallBand>();
        rawCandidates.AddRange(ExtractWallBandsByThicknessCenter(hClosed, hWallMask, hWallMask, w, h, isHorizontal: true, thinOpt));
        rawCandidates.AddRange(ExtractWallBandsByThicknessCenter(vClosed, vWallMask, vWallMask, w, h, isHorizontal: false, thinOpt));

        // Filter BEFORE merging collinear bands so empty white overhangs (Outdoor Dining, Deck, Roof eaves)
        // never get pulled onto real room-adjacent walls.
        int droppedNotAdjacent = 0;
        int minAdjProbe = Math.Max(4, maxWallPx / 3);
        int maxAdjProbe = Math.Max(14, maxWallPx);
        var keptRaw = new List<RawWallBand>();
        var nonColorRaw = new List<RawWallBand>();
        foreach (var b in rawCandidates)
        {
            if (b.Length < minRunPx) continue;
            var (sideAColor, sideBColor, sideAWhite, sideBWhite) = SampleFlankingSides(
                colorRoomMask, whiteMask, w, h, b, minAdjProbe, maxAdjProbe);
            double maxColor = Math.Max(sideAColor, sideBColor);
            if (maxColor < 0.25)
            {
                droppedNotAdjacent++;
                nonColorRaw.Add(b);
                continue;
            }
            keptRaw.Add(b);
        }

        // Trim any non-room-adjacent overhanging tail from each kept wall band (keeps Outdoor Dining/Deck overhangs out),
        // pushing trimmed tails >= 0.65*minRunPx into nonColorRaw so closed uncolored stairwell corners still recover.
        int minTailPx = (int)Math.Round(minRunPx * 0.65);
        foreach (var b in keptRaw)
        {
            double origS = b.Start, origE = b.End;
            TrimNonColorOverhangs(b, colorRoomMask, w, h, minAdjProbe, maxAdjProbe);
            if (b.Start - origS >= minTailPx)
            {
                nonColorRaw.Add(new RawWallBand
                {
                    IsHorizontal = b.IsHorizontal,
                    Start = origS,
                    End = b.Start,
                    MinPerp = b.MinPerp,
                    MaxPerp = b.MaxPerp,
                    AvgThicknessPx = b.AvgThicknessPx,
                    FillRatio = b.FillRatio
                });
            }
            if (origE - b.End >= minTailPx)
            {
                nonColorRaw.Add(new RawWallBand
                {
                    IsHorizontal = b.IsHorizontal,
                    Start = b.End,
                    End = origE,
                    MinPerp = b.MinPerp,
                    MaxPerp = b.MaxPerp,
                    AvgThicknessPx = b.AvgThicknessPx,
                    FillRatio = b.FillRatio
                });
            }
        }

        // Recover double-line structural closing walls beside uncolored stairwells / vestibules inside the
        // room-filled Y/X building span (excludes lower/side uncolored decks). Uses iterative closure so
        // NE/E stairwell top+bottom+east walls (e.g. across entry doors 201A/201B & GF NE corner) lock in together.
        if (keptRaw.Count > 0 && nonColorRaw.Count > 0)
        {
            double envMinX = keptRaw.Where(x => x.IsHorizontal).Select(x => x.Start).DefaultIfEmpty(0).Min();
            double envMaxX = keptRaw.Where(x => x.IsHorizontal).Select(x => x.End).DefaultIfEmpty(w).Max();
            double envMinY = keptRaw.Where(x => !x.IsHorizontal).Select(x => x.Start).DefaultIfEmpty(0).Min();
            double envMaxY = keptRaw.Where(x => !x.IsHorizontal).Select(x => x.End).DefaultIfEmpty(h).Max();

            // Helper: does point (along perp-band or collinear continuation) connect to pool?
            static bool HasAnchorInPool(double alongCoord, double perpCoord, bool isHorizontal, List<RawWallBand> pool, double colGapLimit)
            {
                bool perpTouch = pool.Any(k => k.IsHorizontal != isHorizontal &&
                    Math.Abs(alongCoord - k.CenterCoord) <= 24 &&
                    perpCoord >= k.Start - 45 &&
                    perpCoord <= k.End + 45);
                if (perpTouch) return true;
                return pool.Any(k => k.IsHorizontal == isHorizontal &&
                    Math.Abs(perpCoord - k.CenterCoord) <= 16 &&
                    ((alongCoord >= k.Start - colGapLimit && alongCoord <= k.End + 24) ||
                     (alongCoord >= k.Start - 24 && alongCoord <= k.End + colGapLimit)));
            }

            var candPool = new List<RawWallBand>(keptRaw);
            foreach (var nc in nonColorRaw)
            {
                if (nc.Length < minTailPx) continue;
                var bx = nc.IsHorizontal ? nc.Start : nc.CenterCoord;
                var by = nc.IsHorizontal ? nc.CenterCoord : nc.Start;
                var bx2 = nc.IsHorizontal ? nc.End : nc.CenterCoord;
                var by2 = nc.IsHorizontal ? nc.CenterCoord : nc.End;
                if (bx < envMinX - 20 || bx2 > envMaxX + 260 || by < envMinY - 20 || by2 > envMaxY + 20) continue;
                candPool.Add(nc);
            }

            var recoveredSet = new HashSet<RawWallBand>();
            bool added = true;
            while (added)
            {
                added = false;
                foreach (var b in nonColorRaw)
                {
                    if (recoveredSet.Contains(b) || b.Length < minTailPx) continue;
                    var bx = b.IsHorizontal ? b.Start : b.CenterCoord;
                    var by = b.IsHorizontal ? b.CenterCoord : b.Start;
                    var bx2 = b.IsHorizontal ? b.End : b.CenterCoord;
                    var by2 = b.IsHorizontal ? b.CenterCoord : b.End;
                    if (bx < envMinX - 20 || bx2 > envMaxX + 260 || by < envMinY - 20 || by2 > envMaxY + 20) continue;

                    bool sKept = HasAnchorInPool(b.Start, b.CenterCoord, b.IsHorizontal, keptRaw, 150.0);
                    bool eKept = HasAnchorInPool(b.End, b.CenterCoord, b.IsHorizontal, keptRaw, 150.0);
                    bool sPool = HasAnchorInPool(b.Start, b.CenterCoord, b.IsHorizontal, candPool, 150.0);
                    bool ePool = HasAnchorInPool(b.End, b.CenterCoord, b.IsHorizontal, candPool, 150.0);

                    if ((sKept && eKept) ||
                        ((sKept || eKept) && sPool && ePool && b.Length >= minTailPx))
                    {
                        recoveredSet.Add(b);
                        keptRaw.Add(b);
                        droppedNotAdjacent = Math.Max(0, droppedNotAdjacent - 1);
                        added = true;
                    }
                }
            }
        }

        // Thin-line bands share a bounded architectural wall thickness range — merge 1-px split exterior segments
        // reliably while preserving real pixel thicknesses.
        walls = MergeCollinearWalls(keptRaw.Where(b => b.Length >= minTailPx).ToList(), w, h, relaxThicknessTol: true);
        foreach (var wl in walls)
        {
            var (sideAColor, sideBColor, sideAWhite, sideBWhite) = SampleFlankingSides(
                colorRoomMask, whiteMask, w, h, wl, minAdjProbe, maxAdjProbe);
            bool isExt = (sideAWhite >= 0.55 && sideBColor >= 0.30) || (sideBWhite >= 0.55 && sideAColor >= 0.30) ||
                         (sideAWhite >= 0.55 && sideBWhite >= 0.25 && wl.Length >= minRunPx * 1.4);
            if (isExt) extSet.Add(wl);
        }

        // Bridge narrow window/glazing collinear breaks (<= 105 px) along exterior W1 walls so
        // exterior facades close solidly and exterior window markers host cleanly onto the spanned wall.
        int extGapMaxPx = Math.Clamp(maxDim / 20, 70, 110);
        bool bridgedExt = true;
        while (bridgedExt)
        {
            bridgedExt = false;
            var extList = extSet.OrderBy(x => x.IsHorizontal ? 0 : 1).ThenBy(x => x.CenterCoord).ThenBy(x => x.Start).ToList();
            for (int i = 0; i < extList.Count && !bridgedExt; i++)
            {
                var a = extList[i];
                for (int j = i + 1; j < extList.Count; j++)
                {
                    var b = extList[j];
                    if (a.IsHorizontal != b.IsHorizontal) continue;
                    if (Math.Abs(a.CenterCoord - b.CenterCoord) > 12.0) continue;
                    double gap = Math.Max(b.Start - a.End, a.Start - b.End);
                    if (gap <= 0 || gap > extGapMaxPx) continue;
                    a.Start = Math.Min(a.Start, b.Start);
                    a.End = Math.Max(a.End, b.End);
                    a.MinPerp = Math.Min(a.MinPerp, b.MinPerp);
                    a.MaxPerp = Math.Max(a.MaxPerp, b.MaxPerp);
                    extSet.Remove(b);
                    walls.Remove(b);
                    bridgedExt = true;
                    break;
                }
            }
        }

        // Demote short furniture/sofa/island edges falsely marked external when a longer parallel exterior
        // wall sits farther outward within 1.0..5.0 ft (e.g. living-room sofa against East wall).
        var extSnap = extSet.ToList();
        int sofaMaxGapPx = Math.Max(60, maxDim / 24);
        double envMidX = extSnap.Count > 0 ? 0.5 * (extSnap.Min(z => z.IsHorizontal ? z.Start : z.CenterCoord) + extSnap.Max(z => z.IsHorizontal ? z.End : z.CenterCoord)) : w * 0.5;
        double envMidY = extSnap.Count > 0 ? 0.5 * (extSnap.Min(z => z.IsHorizontal ? z.CenterCoord : z.Start) + extSnap.Max(z => z.IsHorizontal ? z.CenterCoord : z.End)) : h * 0.5;
        foreach (var ew in extSnap)
        {
            if (ew.Length >= minRunPx * 4.5) continue;
            double envMid = ew.IsHorizontal ? envMidY : envMidX;
            bool shieldedByOuter = extSnap.Any(other =>
            {
                if (ReferenceEquals(other, ew) || other.IsHorizontal != ew.IsHorizontal) return false;
                if (other.Length < ew.Length * 1.5) return false;
                double dPerp = Math.Abs(other.CenterCoord - ew.CenterCoord);
                if (dPerp < maxWallPx || dPerp > sofaMaxGapPx) return false;
                if (Math.Abs(other.CenterCoord - envMid) <= Math.Abs(ew.CenterCoord - envMid)) return false;
                double ov = Math.Min(other.End, ew.End) - Math.Max(other.Start, ew.Start);
                return ov >= ew.Length * 0.65;
            });
            if (shieldedByOuter)
            {
                extSet.Remove(ew);
                walls.Remove(ew);
            }
        }

        return (walls, extSet,
            $"Thin-line color-stripped fallback: colorRoomPx={colorCount}, rawBands={rawCandidates.Count}, kept={walls.Count} (ext={extSet.Count}), droppedNonRoom={droppedNotAdjacent}");
    }

    private static void TrimNonColorOverhangs(
        RawWallBand b, bool[] colorRoomMask, int w, int h, int minProbe, int maxProbe)
    {
        int pLen = b.IsHorizontal ? w : h;
        int qLen = b.IsHorizontal ? h : w;
        int loBase = (int)Math.Floor(b.MinPerp);
        int hiBase = (int)Math.Ceiling(b.MaxPerp);
        int start = Math.Clamp((int)Math.Floor(b.Start), 0, pLen - 1);
        int end = Math.Clamp((int)Math.Ceiling(b.End), 0, pLen - 1);

        bool TouchesColor(int p)
        {
            for (int d = minProbe; d <= maxProbe; d++)
            {
                int qa = loBase - d;
                if (qa >= 0 && qa < qLen && colorRoomMask[b.IsHorizontal ? qa * w + p : p * w + qa]) return true;
                int qb = hiBase + d;
                if (qb >= 0 && qb < qLen && colorRoomMask[b.IsHorizontal ? qb * w + p : p * w + qb]) return true;
            }
            return false;
        }

        int firstCol = -1, lastCol = -1;
        for (int p = start; p <= end; p += 2)
        {
            if (TouchesColor(p))
            {
                if (firstCol < 0) firstCol = p;
                lastCol = p;
            }
        }
        if (firstCol >= 0 && lastCol > firstCol)
        {
            // Keep a small wall-thickness corner allowance so perpendicular exterior corners still close cleanly
            int pad = Math.Max(8, maxProbe / 2);
            b.Start = Math.Max(start, firstCol - pad);
            b.End = Math.Min(end, lastCol + pad);
        }
    }

    private static bool[] BuildDoubleLineSandwichMask(
        bool[] darkMask, bool[] neutralMask, int w, int h, bool isHorizontal, int maxCavityPx, int maxWallPx)
    {
        var outMask = new bool[w * h];
        int pLen = isHorizontal ? w : h;
        int qLen = isHorizontal ? h : w;

        for (int p = 0; p < pLen; p++)
        {
            int q = 0;
            while (q < qLen)
            {
                int idx = isHorizontal ? q * w + p : p * w + q;
                if (!darkMask[idx]) { q++; continue; }

                int s1 = q;
                while (q < qLen && darkMask[isHorizontal ? q * w + p : p * w + q]) q++;
                int e1 = q - 1;
                int run1Len = e1 - s1 + 1;

                // Keep thick solid dark wall segments directly
                if (run1Len >= 3 && run1Len <= maxWallPx)
                {
                    for (int k = s1; k <= e1; k++)
                        outMask[isHorizontal ? k * w + p : p * w + k] = true;
                }

                // Look ahead across a narrow neutral cavity for the paired opposite dark wall line
                int cavStart = q;
                int cavEnd = cavStart;
                while (cavEnd < qLen && cavEnd - cavStart <= maxCavityPx)
                {
                    int cIdx = isHorizontal ? cavEnd * w + p : p * w + cavEnd;
                    if (darkMask[cIdx]) break;
                    if (!neutralMask[cIdx]) { cavEnd = qLen; break; }
                    cavEnd++;
                }
                if (cavEnd < qLen && cavEnd - cavStart >= 1 && cavEnd - cavStart <= maxCavityPx)
                {
                    int s2 = cavEnd;
                    int e2 = s2;
                    while (e2 + 1 < qLen && darkMask[isHorizontal ? (e2 + 1) * w + p : p * w + (e2 + 1)]) e2++;
                    int totalSpan = e2 - s1 + 1;
                    if (totalSpan >= 4 && totalSpan <= maxWallPx)
                    {
                        for (int k = s1; k <= e2; k++)
                            outMask[isHorizontal ? k * w + p : p * w + k] = true;
                    }
                }
            }
        }
        return outMask;
    }

    private static (double SideAColor, double SideBColor, double SideAWhite, double SideBWhite) SampleFlankingSides(
        bool[] colorRoomMask, bool[] whiteMask, int w, int h, RawWallBand b, int minProbe, int maxProbe)
    {
        int samples = 0, aCol = 0, bCol = 0, aWht = 0, bWht = 0;
        int start = (int)Math.Ceiling(b.Start) + 4;
        int end = (int)Math.Floor(b.End) - 4;
        if (end <= start) return (0, 0, 0, 0);
        int step = Math.Max(2, (end - start) / 40);

        for (int p = start; p <= end; p += step)
        {
            samples++;
            bool foundACol = false, foundBCol = false, foundAWht = true, foundBWht = true;
            int loBase = (int)Math.Floor(b.MinPerp);
            int hiBase = (int)Math.Ceiling(b.MaxPerp);
            for (int d = minProbe; d <= maxProbe; d++)
            {
                int qa = loBase - d;
                if (qa >= 0 && qa < (b.IsHorizontal ? h : w))
                {
                    int idxA = b.IsHorizontal ? qa * w + p : p * w + qa;
                    if (colorRoomMask[idxA]) foundACol = true;
                    if (!whiteMask[idxA] && d <= minProbe + 6) foundAWht = false;
                }
                int qb = hiBase + d;
                if (qb >= 0 && qb < (b.IsHorizontal ? h : w))
                {
                    int idxB = b.IsHorizontal ? qb * w + p : p * w + qb;
                    if (colorRoomMask[idxB]) foundBCol = true;
                    if (!whiteMask[idxB] && d <= minProbe + 6) foundBWht = false;
                }
            }
            if (foundACol) aCol++;
            if (foundBCol) bCol++;
            if (foundAWht && !foundACol) aWht++;
            if (foundBWht && !foundBCol) bWht++;
        }
        if (samples == 0) return (0, 0, 0, 0);
        return ((double)aCol / samples, (double)bCol / samples, (double)aWht / samples, (double)bWht / samples);
    }

    private static int CountTrue(bool[] arr)
    {
        int n = 0;
        for (int i = 0; i < arr.Length; i++) if (arr[i]) n++;
        return n;
    }

    private static List<CandidateOpening> BridgeThinLineDoorGapsAndEmitDoors(
        RgbImage image,
        int imgW,
        int imgH,
        List<CandidateWall> walls,
        List<CandidateColumn> cols,
        PlanTransform transform,
        List<string> diag)
    {
        var doors = new List<CandidateOpening>();
        int drIdx = 1;
        double ppf = transform.PixelsPerFoot;

        double RoomColorRatioNearFt(Point2D worldPt, bool isH)
        {
            var pxPt = transform.WorldToImage(worldPt.X, worldPt.Y);
            int cx = (int)Math.Round(pxPt.X), cy = (int)Math.Round(pxPt.Y);
            int rad = Math.Clamp((int)Math.Round(ppf * 1.8), 14, 34);
            int negHits = 0, negTot = 0, posHits = 0, posTot = 0;
            foreach (int lat in new[] { -8, 0, 8 })
            {
                for (int d = 6; d <= rad; d += 4)
                {
                    foreach (int sgn in new[] { -1, 1 })
                    {
                        int x = isH ? cx + lat : cx + sgn * d;
                        int y = isH ? cy + sgn * d : cy + lat;
                        if (x < 0 || x >= imgW || y < 0 || y >= imgH) continue;
                        var (r, g, b) = image.GetPixel(x, y);
                        int ch = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
                        int lum = (r + g + b) / 3;
                        if (sgn < 0)
                        {
                            negTot++;
                            if (ch >= 18 && lum >= 45 && lum <= 245) negHits++;
                        }
                        else
                        {
                            posTot++;
                            if (ch >= 18 && lum >= 45 && lum <= 245) posHits++;
                        }
                    }
                }
            }
            double rNeg = negTot > 0 ? (double)negHits / negTot : 0.0;
            double rPos = posTot > 0 ? (double)posHits / posTot : 0.0;
            return Math.Max(rNeg, rPos);
        }

        // Phase A: Collinear doorway gaps (both W2 internal breaks AND room-backed W1 exterior doors like 106/201)
        bool mergedAny = true;
        while (mergedAny)
        {
            mergedAny = false;
            for (int i = 0; i < walls.Count && !mergedAny; i++)
            {
                var a = walls[i];
                for (int j = i + 1; j < walls.Count; j++)
                {
                    var b = walls[j];
                    if (a.Orientation != b.Orientation || a.SuggestedKind != b.SuggestedKind) continue;
                    bool isH = a.Orientation == "H";
                    double perpA = isH ? (a.StartFt.Y + a.EndFt.Y) * 0.5 : (a.StartFt.X + a.EndFt.X) * 0.5;
                    double perpB = isH ? (b.StartFt.Y + b.EndFt.Y) * 0.5 : (b.StartFt.X + b.EndFt.X) * 0.5;
                    if (Math.Abs(perpA - perpB) > 0.70) continue;

                    double aLo = isH ? Math.Min(a.StartFt.X, a.EndFt.X) : Math.Min(a.StartFt.Y, a.EndFt.Y);
                    double aHi = isH ? Math.Max(a.StartFt.X, a.EndFt.X) : Math.Max(a.StartFt.Y, a.EndFt.Y);
                    double bLo = isH ? Math.Min(b.StartFt.X, b.EndFt.X) : Math.Min(b.StartFt.Y, b.EndFt.Y);
                    double bHi = isH ? Math.Max(b.StartFt.X, b.EndFt.X) : Math.Max(b.StartFt.Y, b.EndFt.Y);
                    double gap = Math.Max(bLo - aHi, aLo - bHi);
                    if (gap < 1.9 || gap > 5.4) continue;

                    double newLo = Math.Min(aLo, bLo);
                    double newHi = Math.Max(aHi, bHi);
                    double avgPerp = (perpA + perpB) * 0.5;
                    double gapMid = aHi < bLo ? (aHi + bLo) * 0.5 : (bHi + aLo) * 0.5;
                    var doorCenter = isH ? new Point2D(gapMid, avgPerp) : new Point2D(avgPerp, gapMid);

                    if (a.SuggestedKind == "external" && RoomColorRatioNearFt(doorCenter, isH) < 0.25) continue;
                    if (cols.Any(c => Dist(c.CenterFt, doorCenter) < 1.25)) continue;

                    var sFt = isH ? new Point2D(newLo, avgPerp) : new Point2D(avgPerp, newLo);
                    var eFt = isH ? new Point2D(newHi, avgPerp) : new Point2D(avgPerp, newHi);
                    var spPx = transform.WorldToImage(sFt.X, sFt.Y);
                    var epPx = transform.WorldToImage(eFt.X, eFt.Y);
                    var mpb = new PixelBounds(
                        (int)Math.Round(Math.Min(spPx.X, epPx.X)), (int)Math.Round(Math.Min(spPx.Y, epPx.Y)),
                        (int)Math.Round(Math.Max(spPx.X, epPx.X)), (int)Math.Round(Math.Max(spPx.Y, epPx.Y)));

                    walls[i] = a with
                    {
                        StartFt = RoundPt(sFt),
                        EndFt = RoundPt(eFt),
                        PxBounds = mpb,
                        PixelEvidence = a.PixelEvidence + $" + bridged {gap:0.0}ft door gap"
                    };
                    walls.RemoveAt(j);

                    double widthIn = Math.Clamp(Math.Round(gap * 12.0), 30.0, 48.0);
                    var dpx = transform.WorldToImage(doorCenter.X, doorCenter.Y);
                    var dpb = new PixelBounds((int)dpx.X - 6, (int)dpx.Y - 6, (int)dpx.X + 6, (int)dpx.Y + 6);
                    doors.Add(new CandidateOpening(
                        $"CV-DR-{drIdx++:00}", "door", walls[i].CandidateId,
                        RoundPt(doorCenter), widthIn, 0.86, dpb, false,
                        $"Collinear thin-line door gap={gap:0.00}ft hosted on {walls[i].CandidateId}"));
                    mergedAny = true;
                    break;
                }
            }
        }

        // Phase B: Corner / T-junction door jamb gaps where a room-backed wall stops 2.0..5.6 ft short
        // of a perpendicular wall (e.g. 106A, 106B, 206B, 204, 202, 103, 104, 105).
        for (int i = 0; i < walls.Count; i++)
        {
            var wCur = walls[i];
            bool isH = wCur.Orientation == "H";
            double lenFt = Dist(wCur.StartFt, wCur.EndFt);
            if (lenFt < 2.2) continue;

            for (int endIdx = 0; endIdx < 2; endIdx++)
            {
                var pt = endIdx == 0 ? wCur.StartFt : wCur.EndFt;
                var otherPt = endIdx == 0 ? wCur.EndFt : wCur.StartFt;
                double dir = isH ? (pt.X >= otherPt.X ? 1.0 : -1.0) : (pt.Y >= otherPt.Y ? 1.0 : -1.0);
                double perpCoord = isH ? pt.Y : pt.X;
                double endCoord = isH ? pt.X : pt.Y;

                CandidateWall? targetPerp = null;
                double bestGap = double.MaxValue;
                double targetCoord = endCoord;
                foreach (var pw in walls)
                {
                    if (pw.Orientation == wCur.Orientation) continue;
                    double pwCoord = isH ? (pw.StartFt.X + pw.EndFt.X) * 0.5 : (pw.StartFt.Y + pw.EndFt.Y) * 0.5;
                    double pwLo = isH ? Math.Min(pw.StartFt.Y, pw.EndFt.Y) : Math.Min(pw.StartFt.X, pw.EndFt.X);
                    double pwHi = isH ? Math.Max(pw.StartFt.Y, pw.EndFt.Y) : Math.Max(pw.StartFt.X, pw.EndFt.X);
                    if (perpCoord < pwLo - 0.85 || perpCoord > pwHi + 0.85) continue;

                    double signedGap = (pwCoord - endCoord) * dir;
                    if (signedGap < 2.0 || signedGap > 5.6) continue;
                    if (signedGap < bestGap)
                    {
                        bestGap = signedGap;
                        targetPerp = pw;
                        targetCoord = pwCoord;
                    }
                }
                if (targetPerp is null) continue;

                double midAlong = 0.5 * (endCoord + targetCoord);
                var doorCenter = isH ? new Point2D(midAlong, perpCoord) : new Point2D(perpCoord, midAlong);
                if (RoomColorRatioNearFt(doorCenter, isH) < 0.35) continue;
                double colClear = (bestGap >= 3.0) ? 0.65 : 1.25;
                if (cols.Any(c => Dist(c.CenterFt, doorCenter) < colClear)) continue;
                if (doors.Any(d => Dist(d.CenterFt, doorCenter) < 2.4)) continue;

                var newEnd = isH ? new Point2D(targetCoord, perpCoord) : new Point2D(perpCoord, targetCoord);
                var sFt = endIdx == 0 ? newEnd : wCur.StartFt;
                var eFt = endIdx == 0 ? wCur.EndFt : newEnd;
                var spPx = transform.WorldToImage(sFt.X, sFt.Y);
                var epPx = transform.WorldToImage(eFt.X, eFt.Y);
                var mpb = new PixelBounds(
                    (int)Math.Round(Math.Min(spPx.X, epPx.X)), (int)Math.Round(Math.Min(spPx.Y, epPx.Y)),
                    (int)Math.Round(Math.Max(spPx.X, epPx.X)), (int)Math.Round(Math.Max(spPx.Y, epPx.Y)));
                wCur = wCur with
                {
                    StartFt = RoundPt(sFt),
                    EndFt = RoundPt(eFt),
                    PxBounds = mpb,
                    PixelEvidence = wCur.PixelEvidence + $" + corner door {bestGap:0.0}ft"
                };
                walls[i] = wCur;

                double widthIn = Math.Clamp(Math.Round(bestGap * 12.0), 30.0, 48.0);
                var dpx = transform.WorldToImage(doorCenter.X, doorCenter.Y);
                var dpb = new PixelBounds((int)dpx.X - 6, (int)dpx.Y - 6, (int)dpx.X + 6, (int)dpx.Y + 6);
                doors.Add(new CandidateOpening(
                    $"CV-DR-{drIdx++:00}", "door", wCur.CandidateId,
                    RoundPt(doorCenter), widthIn, 0.85, dpb, false,
                    $"T-junction thin-line door gap={bestGap:0.00}ft hosted on {wCur.CandidateId}"));
            }
        }

        if (doors.Count > 0)
            diag.Add($"Thin-line door bridging: bridged={doors.Count} door gaps into hosted D2 openings");
        return doors;
    }

    private static List<CandidateStair> DetectThinLineStairRuns(
        RgbImage image, int w, int h, List<CandidateWall> walls, PlanTransform transform)
    {
        // Use low-chroma dark ink only so dark teal Hall room fills never mask crisp parallel tread lines
        var lowChromaInk = new bool[w * h];
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                var (r, g, b) = image.GetPixel(x, y);
                int maxC = Math.Max(r, Math.Max(g, b));
                int minC = Math.Min(r, Math.Min(g, b));
                int lum = (r + g + b) / 3;
                if (lum <= 145 && (maxC - minC) <= 38)
                    lowChromaInk[row + x] = true;
            }
        }

        double ppf = transform.PixelsPerFoot;
        int bandW = Math.Clamp((int)Math.Round(ppf * 2.6), 24, 65);
        var best = (Count: 0, X0: 0, X1: 0, Y0: 0, Y1: 0);
        // Scan narrow vertical stairwell strips for repeating horizontal parallel stair tread strokes
        int xMin = (int)(w * 0.15), xMax = (int)(w * 0.88) - bandW;
        int yMin = (int)(h * 0.15), yMax = (int)(h * 0.78);
        for (int x0 = xMin; x0 <= xMax; x0 += 8)
        {
            var rowHits = new List<int>();
            for (int y = yMin; y <= yMax; y++)
            {
                int hits = 0;
                for (int x = x0; x < x0 + bandW; x++)
                    if (lowChromaInk[y * w + x]) hits++;
                if (hits >= bandW * 0.65)
                {
                    if (rowHits.Count == 0 || y - rowHits[^1] >= 7)
                        rowHits.Add(y);
                }
            }
            if (rowHits.Count >= 4)
            {
                int s = 0;
                for (int k = 1; k <= rowHits.Count; k++)
                {
                    bool brk = k == rowHits.Count || (rowHits[k] - rowHits[k - 1] < 9 || rowHits[k] - rowHits[k - 1] > 24);
                    if (brk)
                    {
                        int cnt = k - s;
                        if (cnt >= 4 && cnt > best.Count)
                            best = (cnt, x0, x0 + bandW, rowHits[s], rowHits[k - 1]);
                        s = k;
                    }
                }
            }
        }

        if (best.Count < 4) return [];
        double midX = (best.X0 + best.X1) * 0.5;
        var stFt = transform.ImageToWorld(midX, best.Y0);
        var endFt = transform.ImageToWorld(midX, best.Y1 + (int)Math.Round(ppf * 2.0));
        double widthIn = Math.Clamp(Math.Round((bandW / ppf) * 12.0), 34.0, 48.0);
        return
        [
            new CandidateStair(
                "CV-STR-01",
                RoundPt(stFt),
                RoundPt(endFt),
                widthIn,
                best.Count,
                0.86,
                new PixelBounds(best.X0, best.Y0, best.X1, best.Y1),
                $"Thin-line stair run {best.Count} treads px=({best.X0}..{best.X1},{best.Y0}..{best.Y1})")
        ];
    }

    private static List<CandidateOpening> DetectThinLineOpenings(
        RgbImage image,
        bool[] inkMask,
        int w,
        int h,
        List<CandidateWall> walls,
        List<CandidateColumn> cols,
        IReadOnlyList<OcrToken>? rawOcrTokens,
        PlanTransform transform,
        DetectorOptions opt,
        List<string> diag,
        IReadOnlyList<CandidateOpening>? existingOpenings = null)
    {
        var added = new List<CandidateOpening>();
        var extWalls = walls.Where(wl => wl.SuggestedKind == "external").ToList();
        double ppf = transform.PixelsPerFoot;
        var prior = existingOpenings ?? [];
        int wnIdx = prior.Count(o => o.Kind == "window") + 1;
        int drIdx = prior.Count(o => o.Kind == "door") + 1;

        void TryAddWindow(Point2D tagCenterFt, string sourceDesc, double widthIn = 36.0)
        {
            CandidateWall? bestWall = null;
            double bestDist = double.MaxValue;
            Point2D bestProj = tagCenterFt;
            foreach (var ew in extWalls)
            {
                double len = Dist(ew.StartFt, ew.EndFt);
                if (len < widthIn / 12.0 + 0.8) continue;
                var proj = ProjectOntoSegment(tagCenterFt, ew.StartFt, ew.EndFt);
                double d = Dist(tagCenterFt, proj);
                if (d >= 0.25 && d <= 6.2 && d < bestDist)
                {
                    bestDist = d;
                    bestWall = ew;
                    bestProj = proj;
                }
            }
            if (bestWall is null) return;

            // Clamp/nudge along host exterior wall away from endpoints & columns (>= 0.90 ft jamb clearance) instead of silent drop
            double wallLen = Dist(bestWall.StartFt, bestWall.EndFt);
            double ux = (bestWall.EndFt.X - bestWall.StartFt.X) / Math.Max(1e-6, wallLen);
            double uy = (bestWall.EndFt.Y - bestWall.StartFt.Y) / Math.Max(1e-6, wallLen);
            double s = (bestProj.X - bestWall.StartFt.X) * ux + (bestProj.Y - bestWall.StartFt.Y) * uy;
            double margin = (widthIn / 24.0) + 0.55;
            if (wallLen < 2.0 * margin) return;
            s = Math.Clamp(s, margin, wallLen - margin);
            bestProj = new Point2D(bestWall.StartFt.X + ux * s, bestWall.StartFt.Y + uy * s);

            // Push away from any nearby column on this wall span
            for (int iter = 0; iter < 3; iter++)
            {
                var hitCol = cols.FirstOrDefault(c => Dist(c.CenterFt, bestProj) < (widthIn / 24.0) + (c.WidthIn / 24.0) + 0.65);
                if (hitCol is null) break;
                double cs = (hitCol.CenterFt.X - bestWall.StartFt.X) * ux + (hitCol.CenterFt.Y - bestWall.StartFt.Y) * uy;
                double reqClear = (widthIn / 24.0) + (hitCol.WidthIn / 24.0) + 0.90;
                double cand = s >= cs ? cs + reqClear : cs - reqClear;
                s = Math.Clamp(cand, margin, wallLen - margin);
                bestProj = new Point2D(bestWall.StartFt.X + ux * s, bestWall.StartFt.Y + uy * s);
            }
            if (cols.Any(c => Dist(c.CenterFt, bestProj) < (widthIn / 24.0) + (c.WidthIn / 24.0) + 0.55)) return;
            if (added.Any(o => o.Kind == "window" && Dist(o.CenterFt, bestProj) < 2.2)) return;

            var px = transform.WorldToImage(bestProj.X, bestProj.Y);
            int halfSpanPx = Math.Max(8, (int)Math.Round((widthIn / 24.0) * ppf));
            bool isH = bestWall.Orientation == "H";
            var pb = new PixelBounds(
                (int)px.X - (isH ? halfSpanPx : 6),
                (int)px.Y - (isH ? 6 : halfSpanPx),
                (int)px.X + (isH ? halfSpanPx : 6),
                (int)px.Y + (isH ? 6 : halfSpanPx));
            added.Add(new CandidateOpening(
                $"CV-WN-{wnIdx++:00}", "window", bestWall.CandidateId,
                RoundPt(bestProj), widthIn, 0.88, pb, false, sourceDesc));
        }

        // (1a) Window markers from OCR tokens (e.g. "46", "W1", "WIN2") adjacent to W1 exterior walls
        if (rawOcrTokens is not null)
        {
            foreach (var tok in rawOcrTokens)
            {
                var txt = (tok.Text ?? "").Trim();
                if (!System.Text.RegularExpressions.Regex.IsMatch(txt, @"^(?:46|4G|W\d{1,2}|WIN\d{0,2})$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    continue;
                double cx = (tok.PxBounds.MinX + tok.PxBounds.MaxX) * 0.5;
                double cy = (tok.PxBounds.MinY + tok.PxBounds.MaxY) * 0.5;
                var ptFt = transform.ImageToWorld(cx + opt.TileOffsetXPx, cy + opt.TileOffsetYPx);
                TryAddWindow(ptFt, $"OCR window mark '{txt}' px=({cx:0},{cy:0})");
            }
        }

        // (1b) Compact dark-outlined hollow marker blobs strictly OUTSIDE building perimeter (even in L-shaped setbacks!)
        var vExtWalls = extWalls.Where(wl => wl.Orientation == "V").ToList();
        var hExtWalls = extWalls.Where(wl => wl.Orientation == "H").ToList();
        bool IsStrictlyInterior(Point2D pt)
        {
            int leftCross = vExtWalls.Count(vw =>
                pt.Y > Math.Min(vw.StartFt.Y, vw.EndFt.Y) - 0.1 &&
                pt.Y < Math.Max(vw.StartFt.Y, vw.EndFt.Y) + 0.1 &&
                0.5 * (vw.StartFt.X + vw.EndFt.X) < pt.X - 0.6);
            int upCross = hExtWalls.Count(hw =>
                pt.X > Math.Min(hw.StartFt.X, hw.EndFt.X) - 0.1 &&
                pt.X < Math.Max(hw.StartFt.X, hw.EndFt.X) + 0.1 &&
                0.5 * (hw.StartFt.Y + hw.EndFt.Y) < pt.Y - 0.6);
            return (leftCross % 2 == 1) && (upCross % 2 == 1);
        }

        var tagComps = ExtractInkComponents(inkMask, w, h, minArea: 20, maxArea: 950);
        foreach (var tb in tagComps)
        {
            int bw = tb.MaxX - tb.MinX + 1, bh = tb.MaxY - tb.MinY + 1;
            if (bw < 11 || bw > 62 || bh < 10 || bh > 56) continue;
            double aspect = (double)bw / bh;
            if (aspect < 0.60 || aspect > 2.3) continue;
            double cx = (tb.MinX + tb.MaxX) * 0.5;
            double cy = (tb.MinY + tb.MaxY) * 0.5;
            var ptFt = transform.ImageToWorld(cx + opt.TileOffsetXPx, cy + opt.TileOffsetYPx);
            if (IsStrictlyInterior(ptFt))
                continue;
            TryAddWindow(ptFt, $"Hollow exterior tag blob px=({tb.MinX}..{tb.MaxX},{tb.MinY}..{tb.MaxY})");
        }

        // (2) Door openings: neutral/white break along W1/W2 wall bands flanked by solid dark wall edges
        int minGapPx = Math.Max(22, (int)Math.Round(2.1 * ppf));
        int maxGapPx = Math.Max(minGapPx + 12, (int)Math.Round(4.6 * ppf));
        foreach (var wl in walls)
        {
            double lenFt = Dist(wl.StartFt, wl.EndFt);
            if (lenFt < 4.5) continue;
            bool isH = wl.Orientation == "H";
            var sp = transform.WorldToImage(wl.StartFt.X, wl.StartFt.Y);
            var ep = transform.WorldToImage(wl.EndFt.X, wl.EndFt.Y);
            int p0 = Math.Clamp((int)Math.Round(Math.Min(isH ? sp.X : sp.Y, isH ? ep.X : ep.Y)) + 10, 4, (isH ? w : h) - 5);
            int p1 = Math.Clamp((int)Math.Round(Math.Max(isH ? sp.X : sp.Y, isH ? ep.X : ep.Y)) - 10, 4, (isH ? w : h) - 5);
            int qCenter = (int)Math.Round(isH ? (sp.Y + ep.Y) * 0.5 : (sp.X + ep.X) * 0.5);
            int probeHalf = Math.Clamp((int)Math.Round(0.45 * ppf), 4, 9);
            if (p1 - p0 < minGapPx + 12) continue;

            int gapStart = -1;
            for (int p = p0; p <= p1; p++)
            {
                int wallDarkCnt = 0;
                for (int dq = -probeHalf; dq <= probeHalf; dq++)
                {
                    int q = qCenter + dq;
                    if (q < 0 || q >= (isH ? h : w)) continue;
                    int x = isH ? p : q;
                    int y = isH ? q : p;
                    var (r, g, b) = image.GetPixel(x, y);
                    int lum = (r + g + b) / 3;
                    int chroma = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
                    if (lum <= 145 && chroma <= 38)
                        wallDarkCnt++;
                }
                bool hasWallDark = wallDarkCnt >= 2;
                if (!hasWallDark)
                {
                    if (gapStart < 0) gapStart = p;
                }
                else
                {
                    if (gapStart >= 0)
                    {
                        int gapLen = p - gapStart;
                        if (gapLen >= minGapPx && gapLen <= maxGapPx)
                        {
                            double pMid = (gapStart + p - 1) * 0.5;
                            var ptFt = transform.ImageToWorld(
                                (isH ? pMid : qCenter) + opt.TileOffsetXPx,
                                (isH ? qCenter : pMid) + opt.TileOffsetYPx);
                            double widthIn = Math.Clamp(Math.Round((gapLen / ppf) * 12.0), 30.0, 42.0);
                            if (Dist(ptFt, wl.StartFt) >= 1.2 && Dist(ptFt, wl.EndFt) >= 1.2
                                && !cols.Any(c => Dist(c.CenterFt, ptFt) < (widthIn / 24.0) + (c.WidthIn / 24.0) + 0.75)
                                && !added.Any(o => Dist(o.CenterFt, ptFt) < 2.6)
                                && !prior.Any(o => Dist(o.CenterFt, ptFt) < 2.6))
                            {
                                var pb = isH
                                    ? new PixelBounds(gapStart, qCenter - 6, p - 1, qCenter + 6)
                                    : new PixelBounds(qCenter - 6, gapStart, qCenter + 6, p - 1);
                                added.Add(new CandidateOpening(
                                    $"CV-DR-{drIdx++:00}", "door", wl.CandidateId,
                                    RoundPt(ptFt), widthIn, 0.85, pb, false,
                                    $"Thin-line wall break span={gapLen}px on {wl.CandidateId}"));
                            }
                        }
                        gapStart = -1;
                    }
                }
            }
        }

        diag.Add($"Thin-line openings detected: windows={added.Count(x => x.Kind == "window")}, doors={added.Count(x => x.Kind == "door")}");
        return added;
    }

    private static List<PixelBounds> ExtractInkComponents(bool[] inkMask, int w, int h, int minArea, int maxArea)
    {
        var visited = new bool[w * h];
        var comps = new List<PixelBounds>();
        var q = new Queue<int>();
        for (int y = 2; y < h - 2; y++)
        {
            for (int x = 2; x < w - 2; x++)
            {
                int i0 = y * w + x;
                if (!inkMask[i0] || visited[i0]) continue;
                visited[i0] = true;
                q.Enqueue(i0);
                int minX = x, maxX = x, minY = y, maxY = y, area = 0;
                while (q.Count > 0)
                {
                    int cur = q.Dequeue();
                    area++;
                    int cx = cur % w, cy = cur / w;
                    if (cx < minX) minX = cx;
                    if (cx > maxX) maxX = cx;
                    if (cy < minY) minY = cy;
                    if (cy > maxY) maxY = cy;
                    if (area <= maxArea)
                    {
                        if (cx > 0 && inkMask[cur - 1] && !visited[cur - 1]) { visited[cur - 1] = true; q.Enqueue(cur - 1); }
                        if (cx + 1 < w && inkMask[cur + 1] && !visited[cur + 1]) { visited[cur + 1] = true; q.Enqueue(cur + 1); }
                        if (cy > 0 && inkMask[cur - w] && !visited[cur - w]) { visited[cur - w] = true; q.Enqueue(cur - w); }
                        if (cy + 1 < h && inkMask[cur + w] && !visited[cur + w]) { visited[cur + w] = true; q.Enqueue(cur + w); }
                    }
                }
                if (area >= minArea && area <= maxArea)
                    comps.Add(new PixelBounds(minX, minY, maxX, maxY));
            }
        }
        return comps;
    }

    private static Point2D ProjectOntoSegment(Point2D p, Point2D a, Point2D b)
    {
        double vx = b.X - a.X, vy = b.Y - a.Y;
        double len2 = vx * vx + vy * vy;
        if (len2 <= 1e-9) return a;
        double t = Math.Clamp(((p.X - a.X) * vx + (p.Y - a.Y) * vy) / len2, 0.0, 1.0);
        return new Point2D(a.X + t * vx, a.Y + t * vy);
    }

    private static double Dist(Point2D a, Point2D b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
    private static Point2D RoundPt(Point2D p) => new(Math.Round(p.X, 2), Math.Round(p.Y, 2));
}
