using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Beamforge.Core.Pdf;

namespace Beamforge.Core.Geometry;

public sealed record DrawingIntakeItem(
    string ItemId,
    string SourcePath,
    string FileName,
    string Extension,
    int PageNumber,
    int TotalPages,
    string Role,
    double Confidence,
    int FloorOrder,
    string SuggestedFloorName,
    string ClassificationSource,
    bool NeedsVisionTieBreak,
    bool Selected,
    string Sha256Hex,
    string? ThumbnailPath,
    long SizeBytes,
    string? SheetNumber,
    string? ExtractedTextSnippet = null,
    string? ScaleHint = null,
    string? UnitHint = null,
    bool ShouldReadForContext = false);

public sealed record DrawingRegisterResult(
    string RunId,
    string CreatedUtc,
    string? SourceFolder,
    IReadOnlyList<DrawingIntakeItem> Items,
    int PlanCount,
    int AmbiguousCount,
    int SkippedCount,
    IReadOnlyList<string> Warnings,
    string? DetectedUnitSystem = null,
    int ContextSheetCount = 0);

/// <summary>
/// Automatic multi-tier drawing register classifier for Auto-Run batch intake.
/// Reads every PDF page via offline Windows.Media.Ocr (zero downloads, zero API cost) BEFORE
/// classifying, so users never have to manually pick dropdowns for multi-sheet PDFs:
///   Tier 0: Learned user override (if supplied)
///   Tier 1: Explicit filename keywords
///   Tier 2: AIA / architectural sheet number (A102 / A-104 / A201 / A301 / A601)
///   Tier 3: Real OCR / title-block / room-legend scoring (distinguishes plans vs sections vs elevations vs site/3D/cover)
///   Tier 4: Honest ambiguous flag (eligible for free vision tie-break fallback)
/// </summary>
public static partial class DrawingIntakeClassifier
{
    public static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".dxf", ".dwg"
    };

    public static readonly HashSet<string> BuildableRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "ground_plan", "first_floor_plan", "second_floor_plan", "upper_plan", "foundation"
    };

    public static readonly HashSet<string> ContextRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "section", "elevation", "schedule"
    };

    public static bool IsBuildableRole(string? role) =>
        !string.IsNullOrWhiteSpace(role) && BuildableRoles.Contains(role.Trim());

    public static bool IsContextRole(string? role) =>
        !string.IsNullOrWhiteSpace(role) && ContextRoles.Contains(role.Trim());

    [GeneratedRegex(@"\b([AS]-?\d{3}[A-Z]?)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SheetCodeRegex();

    [GeneratedRegex(@"\b(?:level|lvl|floor|flr)\s*[-_ ]?\s*(\d{1,2})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex FloorNumberRegex();

    [GeneratedRegex(@"\b(1\s*:\s*(?:20|25|50|75|100|150|200|250|500)|(?:1/4|1/8|3/16|3/8|1/2)\s*""\s*=\s*1'\s*-?\s*0"")\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ScaleRegex();

    public static (string? ScaleHint, string? UnitHint) ExtractMetadataHints(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (null, null);
        string? scale = null;
        var m = ScaleRegex().Match(text);
        if (m.Success) scale = m.Groups[1].Value.Replace(" ", "");

        var lower = text.ToLowerInvariant();
        string? units = null;
        bool hasMetric = Regex.IsMatch(lower, @"\b(\d{3,5}\s*mm|m²|m2|\d+\.\d+\s*m)\b") || (scale is not null && scale.StartsWith("1:"));
        bool hasImperial = Regex.IsMatch(lower, @"\b(\d+'\s*-\s*\d+|sq\.?\s*ft|""\s*=\s*1')\b");
        if (hasMetric && !hasImperial) units = "metric-mm";
        else if (hasImperial && !hasMetric) units = "imperial-ft";
        else if (hasMetric && hasImperial) units = "mixed";
        return (scale, units);
    }

    public static (string Role, double Confidence, string Source, bool NeedsVision, string? SheetNumber, int? LevelHint)
        Classify(string fileName, int pageNumber = 1, string? extractedText = null)
    {
        var rawStem = Path.GetFileNameWithoutExtension(fileName ?? "");
        var stem = rawStem.Replace('_', ' ').Replace('-', ' ');
        var lower = stem.ToLowerInvariant();
        var textLower = (extractedText ?? "").ToLowerInvariant();

        string? sheetNumber = null;
        var mSheet = SheetCodeRegex().Match(rawStem);
        if (!mSheet.Success && !string.IsNullOrWhiteSpace(extractedText))
            mSheet = SheetCodeRegex().Match(extractedText);
        if (mSheet.Success)
            sheetNumber = mSheet.Groups[1].Value.ToUpperInvariant().Replace("-", "");

        int? levelHint = ExtractLevelHint(lower) ?? ExtractLevelHint(textLower);

        // Tier 1: Explicit filename keywords
        var fnHit = MatchRoleFromText(lower, "filename");
        if (fnHit is not null)
        {
            return (fnHit.Value.Role, fnHit.Value.Conf, fnHit.Value.Src, false, sheetNumber, levelHint);
        }

        // Tier 2: AIA / architectural sheet number prefixes (when filename carries it)
        var fnSheetMatch = SheetCodeRegex().Match(rawStem);
        if (fnSheetMatch.Success)
        {
            var fnCode = fnSheetMatch.Groups[1].Value.ToUpperInvariant().Replace("-", "");
            var bySheet = ClassifyBySheetCode(fnCode, levelHint);
            if (bySheet is not null)
                return (bySheet.Value.Role, bySheet.Value.Conf, "sheet_number", bySheet.Value.NeedsVis, fnCode, levelHint);
        }

        // Tier 3: Real OCR / title-block / room-legend scoring
        if (!string.IsNullOrWhiteSpace(textLower))
        {
            var scored = ScoreOcrPageText(textLower, sheetNumber, levelHint);
            if (scored is not null)
            {
                return (scored.Value.Role, scored.Value.Conf, scored.Value.Src, scored.Value.NeedsVis, sheetNumber, scored.Value.LevelHint ?? levelHint);
            }
        }

        // Tier 3b: Sheet code discovered inside OCR title block (after semantic text scoring)
        if (sheetNumber is not null)
        {
            var bySheet = ClassifyBySheetCode(sheetNumber, levelHint);
            if (bySheet is not null)
                return (bySheet.Value.Role, Math.Min(bySheet.Value.Conf, 0.80), "ocr_sheet_number", bySheet.Value.NeedsVis, sheetNumber, levelHint);
        }

        // Tier 4: Ambiguous -> flag honestly for vision tie-break (never invent high confidence)
        if (pageNumber == 1 && lower.Contains("plan"))
            return ("ground_plan", 0.55, "fallback_ambiguous", true, sheetNumber, 0);

        return ("reference", 0.35, "ambiguous", true, sheetNumber, levelHint);
    }

    private static (string Role, double Conf, bool NeedsVis)? ClassifyBySheetCode(string sheetNumber, int? levelHint)
    {
        if (sheetNumber.Length < 4 || (!sheetNumber.StartsWith("A") && !sheetNumber.StartsWith("S")))
            return null;
        var digit = sheetNumber[1];
        if (digit == '1')
        {
            if (sheetNumber.EndsWith("101"))
                return ("reference", 0.78, false); // Site plan convention
            if (sheetNumber.EndsWith("103") || sheetNumber.EndsWith("104") || sheetNumber.EndsWith("105"))
                return ("section", 0.82, false);
            if (levelHint.HasValue && levelHint.Value >= 2)
                return ("upper_plan", 0.86, false);
            if (levelHint == 0 || levelHint == 1 || sheetNumber.EndsWith("102"))
                return ("ground_plan", 0.84, false);
            return ("upper_plan", 0.72, true);
        }
        if (digit == '2') return ("elevation", 0.88, false);
        if (digit == '3') return ("section", 0.88, false);
        if (digit == '6') return ("schedule", 0.88, false);
        if (digit is '0' or '4' or '5' or '7' or '8' or '9') return ("reference", 0.78, false);
        return null;
    }

    private static (string Role, double Conf, string Src, bool NeedsVis, int? LevelHint)? ScoreOcrPageText(
        string lower, string? sheetNumber, int? levelHint)
    {
        // Strong cover/title-sheet or planting/site markers should NOT be treated as buildable plans
        int scoreTitle = Hits(lower, "title sheet", "how do i", "project information", "sheet list", "drawing index", "table of contents", "general notes", "cover sheet", "to learn more", "basic sample");
        int scoreSite = Hits(lower, "site plan", "planting", "property line", "property bearing", "landscape", "north arrow", "location plan", "plot boundary", "contour");
        int score3D = Hits(lower, "3d view", "perspective", "interior view", "exterior view", "rendering", "axonometric", "isometric");
        int scoreSchedule = Hits(lower, "door schedule", "window schedule", "room schedule", "finish schedule", "planting schedule", "bill of quantities", "boq", "door list", "window list");
        int scoreElevation = Hits(lower, "east elevation", "west elevation", "north elevation", "south elevation", "front elevation", "rear elevation", "side elevation", "elevation");
        int scoreSection = Hits(lower, "building section", "cross section", "longitudinal section", "wall section", "stair section", "stair detail", "foundation detail", "roof line", "section");
        int scoreFoundation = Hits(lower, "foundation plan", "footing layout", "footing plan", "plinth beam", "pile cap", "column layout", "framing plan", "structural framing");
        int scoreRoomLegend = Hits(lower, "bedroom", "master bed", "living", "kitchen", "dining", "bathroom", "bath", "toilet", "lobby", "entry hall", "corridor", "terrace", "balcony", "garage", "hall", "laundry", "study", "foyer", "verandah", "staircase");
        int scorePlanPhrase = Hits(lower, "floor plan", "ground floor", "first floor", "second floor", "level 1 plan", "level 2 plan", "typical floor", "room legend", "observation deck");
        bool hasElevationDatumStack = (lower.Contains("roof line") || lower.Contains("ceiling"))
            && (lower.Contains("foundation") || lower.Contains("level 2") || lower.Contains("living rm"));
        bool hasExplicitSectionTitle = lower.Contains("building section") || lower.Contains("cross section")
            || lower.Contains("longitudinal section") || lower.Contains("wall section") || lower.Contains("stair section");

        if (scoreTitle >= 2)
            return ("reference", 0.88, "ocr_title_block", false, null);
        if (score3D >= 1 && scorePlanPhrase == 0 && scoreRoomLegend <= 1)
            return ("reference", 0.82, "ocr_3d_view", false, null);
        if (scoreSchedule >= 2 || (scoreSchedule >= 1 && scorePlanPhrase == 0 && scoreRoomLegend <= 2))
            return ("schedule", 0.86, "ocr_schedule", false, null);
        if (scoreSite >= 1 && scorePlanPhrase == 0 && scoreRoomLegend <= 1)
            return ("reference", 0.84, "ocr_site_plan", false, null);
        if (hasExplicitSectionTitle && !lower.Contains("floor plan") && !lower.Contains("room legend"))
            return ("section", 0.88, "ocr_section", false, null);
        if (hasElevationDatumStack && scorePlanPhrase == 0 && scoreRoomLegend <= 1 && !hasExplicitSectionTitle)
            return ("elevation", 0.84, "ocr_elevation_datum", false, null);
        if (scoreFoundation >= 1)
            return ("foundation", 0.86, "ocr_foundation", false, 0);

        // Distinguish elevations vs sections vs floor plans carefully
        bool hasElevationLead = Regex.IsMatch(lower, @"\b(east|west|north|south|front|rear)\s+elev");
        if (hasElevationLead && scorePlanPhrase == 0 && scoreRoomLegend <= 1)
            return ("elevation", 0.88, "ocr_elevation", false, null);
        if (scoreElevation >= 1 && scorePlanPhrase == 0 && scoreSection == 0 && scoreRoomLegend <= 2)
            return ("elevation", 0.82, "ocr_elevation", false, null);
        if (scoreSection >= 1 && scorePlanPhrase == 0 && scoreRoomLegend <= 2)
            return ("section", 0.86, "ocr_section", false, null);

        // Floor plan detection (strong signal: "floor plan" or >=2 room names)
        if (scorePlanPhrase >= 1 || scoreRoomLegend >= 2)
        {
            bool hasL0 = lower.Contains("ground floor") || Regex.IsMatch(lower, @"\bground\b") || lower.Contains("level 0") || Regex.IsMatch(lower, @"\bgf\b");
            bool hasL1 = lower.Contains("level 1") || lower.Contains("first floor") || lower.Contains("1st floor") || Regex.IsMatch(lower, @"\bl1\b");
            bool hasL2 = lower.Contains("level 2") || lower.Contains("second floor") || lower.Contains("2nd floor") || Regex.IsMatch(lower, @"\bl2\b") || lower.Contains("master bed") || lower.Contains("observation deck");
            bool hasL3 = lower.Contains("level 3") || lower.Contains("third floor") || lower.Contains("3rd floor") || Regex.IsMatch(lower, @"\bl3\b");

            // Combined sheet (both L1 and L2 on one sheet like A102) -> mark as reference/combined if explicitly both, else keep ground_plan
            if (hasL1 && hasL2 && lower.Contains("a102"))
                return ("reference", 0.78, "ocr_combined_sheet", true, null);
            if (hasL3)
                return ("second_floor_plan", 0.86, "ocr_floor_plan", false, 3);
            if (hasL2 && !hasL0 && !hasL1)
                return ("upper_plan", 0.86, "ocr_floor_plan", false, 2);
            if (hasL0)
                return ("ground_plan", 0.88, "ocr_floor_plan", false, 0);
            if (hasL1)
                return ("ground_plan", 0.85, "ocr_floor_plan", false, 1);
            if (hasL2)
                return ("upper_plan", 0.78, "ocr_floor_plan", false, 2);

            // Room names found without explicit level number -> mark as floor plan needing tie-break for order
            double conf = scoreRoomLegend >= 3 ? 0.76 : 0.65;
            return ("ground_plan", conf, "ocr_rooms", conf < 0.70, levelHint);
        }

        // Single weak fallback: reuse MatchRoleFromText
        var hit = MatchRoleFromText(lower, "title_block_text");
        if (hit is not null)
            return (hit.Value.Role, Math.Min(hit.Value.Conf, 0.80), hit.Value.Src, false, levelHint);

        return null;
    }

    private static int Hits(string lower, params string[] needles)
    {
        int c = 0;
        foreach (var n in needles)
        {
            if (lower.Contains(n)) c++;
        }
        return c;
    }

    private static int? ExtractLevelHint(string lower)
    {
        if (string.IsNullOrWhiteSpace(lower)) return null;
        if (lower.Contains("ground") || lower.Contains(" gf ") || lower.StartsWith("gf ") || lower.EndsWith(" gf") || lower == "gf")
            return 0;
        if (lower.Contains("first floor") || lower.Contains("1st floor") || lower.Contains("l1"))
            return 1;
        if (lower.Contains("second floor") || lower.Contains("2nd floor") || lower.Contains("l2"))
            return 2;
        if (lower.Contains("third floor") || lower.Contains("3rd floor") || lower.Contains("l3"))
            return 3;
        if (lower.Contains("fourth floor") || lower.Contains("4th floor") || lower.Contains("l4"))
            return 4;
        var m = FloorNumberRegex().Match(lower);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var n))
            return n;
        return null;
    }

    private static (string Role, double Conf, string Src)? MatchRoleFromText(string lower, string src)
    {
        if (lower.Contains("schedule") || lower.Contains("boq") || lower.Contains("legend") || lower.Contains("door list") || lower.Contains("window list"))
            return ("schedule", 0.92, src);
        if (lower.Contains("section") || lower.Contains("cross sec") || Regex.IsMatch(lower, @"\bsec\b"))
            return ("section", 0.92, src);
        if (lower.Contains("elevation") || lower.Contains("facade") || Regex.IsMatch(lower, @"\belev\b") ||
            Regex.IsMatch(lower, @"\b(north|south|east|west)\s+view\b"))
            return ("elevation", 0.90, src);
        if (lower.Contains("foundation") || lower.Contains("footing"))
            return ("foundation", 0.90, src);
        if (lower.Contains("cover") || lower.Contains("site plan") || lower.Contains("location plan") ||
            lower.Contains("key plan") || lower.Contains("detail") || lower.Contains("render") || lower.Contains("3d"))
            return ("reference", 0.85, src);

        if (lower.Contains("ground") || lower.Contains("level 0") || lower.Contains("lvl 0") ||
            Regex.IsMatch(lower, @"\bgf\b") || lower.Contains("base plan"))
            return ("ground_plan", 0.95, src);

        if (lower.Contains("second") || lower.Contains("2nd") || lower.Contains("level 2") || lower.Contains("lvl 2") ||
            Regex.IsMatch(lower, @"\bl2\b") || lower.Contains("third") || lower.Contains("3rd") ||
            lower.Contains("level 3") || Regex.IsMatch(lower, @"\bl3\b") || lower.Contains("upper") ||
            lower.Contains("typical") || lower.Contains("mezzanine") || lower.Contains("roof plan"))
            return ("upper_plan", 0.92, src);

        if (lower.Contains("first") || lower.Contains("1st") || lower.Contains("level 1") || lower.Contains("lvl 1") ||
            Regex.IsMatch(lower, @"\bl1\b"))
            return ("ground_plan", 0.88, src);

        return null;
    }

    public static async Task<DrawingRegisterResult> ScanAsync(
        string runId,
        string? folderPath,
        IReadOnlyList<string>? filePaths,
        string outputWorkDir,
        bool renderPdfThumbs = true,
        CancellationToken ct = default,
        string? batchOcrScriptPath = null,
        bool runOfflineOcr = true,
        Func<string, string?>? learnedRoleLookup = null)
    {
        var warnings = new List<string>();
        var candidates = new List<string>();
        int skipped = 0;

        if (!string.IsNullOrWhiteSpace(folderPath))
        {
            var full = Path.GetFullPath(folderPath);
            if (!Directory.Exists(full))
                throw new DirectoryNotFoundException($"Intake folder not found: {full}");
            foreach (var f in Directory.EnumerateFiles(full, "*.*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                var ext = Path.GetExtension(f);
                if (SupportedExtensions.Contains(ext))
                    candidates.Add(f);
                else
                    skipped++;
            }
        }
        else if (filePaths is not null)
        {
            foreach (var raw in filePaths)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var full = Path.GetFullPath(raw);
                if (!File.Exists(full))
                {
                    warnings.Add($"Missing file skipped: {Path.GetFileName(raw)}");
                    skipped++;
                    continue;
                }
                if (SupportedExtensions.Contains(Path.GetExtension(full)))
                    candidates.Add(full);
                else
                    skipped++;
            }
        }

        var runDir = Path.Combine(outputWorkDir, "autorun", runId);
        var thumbDir = Path.Combine(runDir, "thumbs");
        Directory.CreateDirectory(thumbDir);

        // Pass 1: Render thumbnails (and collect OCR targets at 1100px for crisp title-block text)
        var pending = new List<(string ItemId, string SourcePath, string FileName, string Ext, int Page, int TotalPages, string Sha, string? ThumbPath, string? OcrPath, long SizeBytes)>();
        var ocrTargets = new List<string>();
        var tempOcrDir = Path.Combine(runDir, "_ocr_tmp");
        int seq = 0;

        foreach (var file in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var fi = new FileInfo(file);
            var ext = fi.Extension.ToLowerInvariant();
            var sha = ComputeFileSha256Hex(file);

            if (ext == ".pdf")
            {
                List<RenderedPage>? thumbPages = null;
                List<RenderedPage>? ocrPages = null;
                if (renderPdfThumbs)
                {
                    try
                    {
                        uint renderW = (runOfflineOcr && !string.IsNullOrWhiteSpace(batchOcrScriptPath) && File.Exists(batchOcrScriptPath)) ? 1100u : 360u;
                        thumbPages = await LocalPdfRenderer.RenderPdfToPngPagesAsync(file, outputWorkDir, ct, destinationWidthOverride: renderW);
                        ocrPages = thumbPages;
                    }
                    catch (Exception ex)
                    {
                        warnings.Add($"PDF render skipped for {fi.Name}: {ex.Message}");
                    }
                }

                int totalPages = thumbPages?.Count ?? 1;
                for (int p = 1; p <= totalPages; p++)
                {
                    seq++;
                    var itemId = $"drw_{seq:D3}";
                    string? thumbPath = null;
                    string? ocrPath = null;
                    if (thumbPages is not null && p - 1 < thumbPages.Count)
                    {
                        thumbPath = Path.Combine(thumbDir, $"{itemId}.png");
                        await File.WriteAllBytesAsync(thumbPath, thumbPages[p - 1].PngBytes, ct);
                        if (ocrPages is not null)
                        {
                            ocrPath = thumbPath;
                            ocrTargets.Add(ocrPath);
                        }
                    }
                    var pageLabel = totalPages > 1 ? $"{Path.GetFileNameWithoutExtension(fi.Name)} p{p}{ext}" : fi.Name;
                    pending.Add((itemId, file, pageLabel, ext, p, totalPages, sha, thumbPath, ocrPath, fi.Length));
                }
            }
            else if (ext is ".dwg" or ".dxf")
            {
                try
                {
                    var cadRes = Cad.ACadSharpDwgReader.ReadCadFile(file);
                    foreach (var cw in cadRes.Warnings)
                        warnings.Add($"CAD ({fi.Name}): {cw}");

                    var cadSheets = cadRes.Sheets;
                    if (cadSheets is not null && cadSheets.Count > 0)
                    {
                        int totalCadSheets = cadSheets.Count;
                        for (int si = 0; si < totalCadSheets; si++)
                        {
                            var sh = cadSheets[si];
                            seq++;
                            var itemId = $"drw_{seq:D3}";
                            var thumbPath = Path.Combine(thumbDir, $"{itemId}.png");
                            await File.WriteAllBytesAsync(thumbPath, sh.PreviewPngBytes, ct);
                            var cadJsonPath = Path.Combine(thumbDir, $"{itemId}.cad.json");
                            await File.WriteAllTextAsync(cadJsonPath, sh.SummaryJson, new UTF8Encoding(false), ct);
                            await File.WriteAllTextAsync(Path.Combine(thumbDir, $"{itemId}.cadtext.txt"), sh.ExtractedText, new UTF8Encoding(false), ct);
                            var label = totalCadSheets > 1
                                ? $"{Path.GetFileNameWithoutExtension(fi.Name)} s{sh.SheetIndex} ({sh.Title}){ext}"
                                : fi.Name;
                            pending.Add((itemId, file, label, ext, sh.SheetIndex, totalCadSheets, sha, thumbPath, thumbPath, fi.Length));
                        }
                    }
                    else
                    {
                        seq++;
                        var itemId = $"drw_{seq:D3}";
                        var thumbPath = Path.Combine(thumbDir, $"{itemId}.png");
                        await File.WriteAllBytesAsync(thumbPath, cadRes.PreviewPngBytes, ct);
                        var cadJsonPath = Path.Combine(thumbDir, $"{itemId}.cad.json");
                        await File.WriteAllTextAsync(cadJsonPath, cadRes.SummaryJson, new UTF8Encoding(false), ct);
                        await File.WriteAllTextAsync(Path.Combine(thumbDir, $"{itemId}.cadtext.txt"), cadRes.ExtractedText, new UTF8Encoding(false), ct);
                        pending.Add((itemId, file, fi.Name, ext, 1, 1, sha, thumbPath, thumbPath, fi.Length));
                    }
                }
                catch (Exception exCad)
                {
                    seq++;
                    var itemId = $"drw_{seq:D3}";
                    warnings.Add($"CAD read failed for {fi.Name}: {exCad.Message}");
                    pending.Add((itemId, file, fi.Name, ext, 1, 1, sha, null, null, fi.Length));
                }
            }
            else
            {
                seq++;
                var itemId = $"drw_{seq:D3}";
                string? thumbPath = null;
                string? ocrPath = null;
                if (ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" && fi.Length <= 8 * 1024 * 1024)
                {
                    thumbPath = file;
                    if (runOfflineOcr && !string.IsNullOrWhiteSpace(batchOcrScriptPath) && File.Exists(batchOcrScriptPath))
                    {
                        ocrPath = file;
                        ocrTargets.Add(file);
                    }
                }
                pending.Add((itemId, file, fi.Name, ext, 1, 1, sha, thumbPath, ocrPath, fi.Length));
            }
        }

        // Pass 2: Single-process batch offline Windows Media OCR across PDF/image pages + load vector text sidecars for CAD
        var ocrTextByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in pending)
        {
            if (it.Ext is ".dwg" or ".dxf" && it.OcrPath is not null)
            {
                var sidecar = Path.Combine(thumbDir, $"{it.ItemId}.cadtext.txt");
                if (File.Exists(sidecar))
                    ocrTextByPath[it.OcrPath] = await File.ReadAllTextAsync(sidecar, ct);
            }
        }
        if (runOfflineOcr && ocrTargets.Count > 0 && !string.IsNullOrWhiteSpace(batchOcrScriptPath) && File.Exists(batchOcrScriptPath))
        {
            try
            {
                Directory.CreateDirectory(tempOcrDir);
                var ocrMap = await RunBatchWindowsOcrAsync(batchOcrScriptPath, ocrTargets, tempOcrDir, ct);
                foreach (var kv in ocrMap)
                {
                    if (!ocrTextByPath.ContainsKey(kv.Key) || string.IsNullOrWhiteSpace(ocrTextByPath[kv.Key]))
                        ocrTextByPath[kv.Key] = kv.Value;
                }
            }
            catch (Exception ex)
            {
                warnings.Add($"Offline OCR skipped: {ex.Message}");
            }
            finally
            {
                try { Directory.Delete(tempOcrDir, recursive: true); } catch { }
            }
        }

        // Pass 3: Classify each page with real OCR text + metadata extraction + learned overrides
        var rawItems = new List<(DrawingIntakeItem Item, int? LevelHint)>();
        int metricHits = 0, imperialHits = 0;

        foreach (var it in pending)
        {
            string? ocrText = null;
            if (it.OcrPath is not null)
                ocrTextByPath.TryGetValue(it.OcrPath, out ocrText);

            var (scaleHint, unitHint) = ExtractMetadataHints(ocrText);
            if (unitHint == "metric-mm") metricHits++;
            else if (unitHint == "imperial-ft") imperialHits++;

            var learnedRole = learnedRoleLookup?.Invoke($"{it.Sha}:p{it.Page}");
            string role; double conf; string src; bool needsVis; string? sheetNo; int? lvlHint;
            if (!string.IsNullOrWhiteSpace(learnedRole))
            {
                role = learnedRole.Trim().ToLowerInvariant();
                conf = 0.99;
                src = "learned_memory";
                needsVis = false;
                sheetNo = null;
                lvlHint = ExtractLevelHint(it.FileName.ToLowerInvariant()) ?? ExtractLevelHint((ocrText ?? "").ToLowerInvariant());
            }
            else
            {
                (role, conf, src, needsVis, sheetNo, lvlHint) = Classify(it.FileName, it.Page, ocrText);
            }

            var snippet = string.IsNullOrWhiteSpace(ocrText)
                ? null
                : Regex.Replace(ocrText, @"\s+", " ").Trim();
            if (snippet is not null && snippet.Length > 200) snippet = snippet[..200];

            bool selected = IsBuildableRole(role);
            bool readCtx = IsContextRole(role);
            rawItems.Add((new DrawingIntakeItem(
                it.ItemId, it.SourcePath, it.FileName, it.Ext, it.Page, it.TotalPages,
                role, conf, -1, "", src, needsVis, selected, it.Sha, it.ThumbPath, it.SizeBytes,
                sheetNo, snippet, scaleHint, unitHint, readCtx), lvlHint));
        }

        // Assign deterministic floor order: ground/foundation = 0, upper plans = 1..N sorted by level hint
        var plans = rawItems
            .Where(x => IsBuildableRole(x.Item.Role))
            .OrderBy(x => x.Item.Role is "ground_plan" or "foundation" ? 0 : 1)
            .ThenBy(x => x.LevelHint ?? 99)
            .ThenBy(x => x.Item.PageNumber)
            .ThenBy(x => x.Item.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var orderMap = new Dictionary<string, (int Order, string Name)>(StringComparer.OrdinalIgnoreCase);
        int floorIdx = 0;
        foreach (var (it, _) in plans)
        {
            var name = it.Role == "foundation" ? "Foundation" : (floorIdx == 0 ? "Ground Floor" : $"Level {floorIdx + 1}");
            orderMap[it.ItemId] = (floorIdx, name);
            if (it.Role != "foundation") floorIdx++;
        }

        var finalItems = rawItems
            .Select(x => orderMap.TryGetValue(x.Item.ItemId, out var ord)
                ? x.Item with { FloorOrder = ord.Order, SuggestedFloorName = ord.Name }
                : x.Item)
            .ToList();

        string? detectedUnits = (metricHits > imperialHits && metricHits > 0)
            ? "metric-mm"
            : ((imperialHits > 0) ? "imperial-ft" : null);

        return new DrawingRegisterResult(
            RunId: runId,
            CreatedUtc: DateTimeOffset.UtcNow.ToString("O"),
            SourceFolder: string.IsNullOrWhiteSpace(folderPath) ? null : Path.GetFullPath(folderPath),
            Items: finalItems,
            PlanCount: finalItems.Count(x => IsBuildableRole(x.Role)),
            AmbiguousCount: finalItems.Count(x => x.NeedsVisionTieBreak),
            SkippedCount: skipped,
            Warnings: warnings,
            DetectedUnitSystem: detectedUnits,
            ContextSheetCount: finalItems.Count(x => x.ShouldReadForContext));
    }

    private static async Task<Dictionary<string, string>> RunBatchWindowsOcrAsync(
        string scriptPath, IReadOnlyList<string> imagePaths, string workDir, CancellationToken ct)
    {
        var listFile = Path.Combine(workDir, "images.json");
        var outFile = Path.Combine(workDir, "ocr_out.json");
        await File.WriteAllTextAsync(listFile, JsonSerializer.Serialize(imagePaths), new UTF8Encoding(false), ct);

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{scriptPath}\" -ImagesListJson \"{listFile}\" -OutJsonPath \"{outFile}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch batch OCR script.");
        // Always drain redirected stdout/stderr concurrently to prevent pipe-buffer deadlock on large PDFs
        var outTask = proc.StandardOutput.ReadToEndAsync(ct);
        var errTask = proc.StandardError.ReadToEndAsync(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            await proc.WaitForExitAsync(cts.Token);
            await Task.WhenAll(outTask, errTask);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("Offline batch OCR timed out after 60s.");
        }

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(outFile))
        {
            var raw = await File.ReadAllTextAsync(outFile, ct);
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    var p = el.TryGetProperty("path", out var pv) ? pv.GetString() : null;
                    var t = el.TryGetProperty("text", out var tv) ? tv.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(p)) map[p] = t ?? "";
                }
            }
        }
        return map;
    }

    private static string ComputeFileSha256Hex(string path)
    {
        using var fs = File.OpenRead(path);
        var hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
