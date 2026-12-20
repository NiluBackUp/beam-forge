using System.Security.Cryptography;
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
    string? SheetNumber);

public sealed record DrawingRegisterResult(
    string RunId,
    string CreatedUtc,
    string? SourceFolder,
    IReadOnlyList<DrawingIntakeItem> Items,
    int PlanCount,
    int AmbiguousCount,
    int SkippedCount,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Tiered, deterministic drawing register classifier for Auto-Run batch intake.
/// Tiers: (1) filename keywords -> (2) sheet number (A102/A201/A301/A601) ->
///        (3) optional title-block / native text -> (4) mark ambiguous for vision tie-break.
/// Reuses LocalPdfRenderer (Windows.Data.Pdf) — no PDFium or extra license required.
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

    public static bool IsBuildableRole(string? role) =>
        !string.IsNullOrWhiteSpace(role) && BuildableRoles.Contains(role.Trim());

    [GeneratedRegex(@"\b([AS]-?\d{3}[A-Z]?)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SheetCodeRegex();

    [GeneratedRegex(@"\b(?:level|lvl|floor|flr)\s*[-_ ]?\s*(\d{1,2})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex FloorNumberRegex();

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

        // Tier 2: AIA / architectural sheet number prefixes
        if (sheetNumber is not null && sheetNumber.Length >= 4)
        {
            var digit = sheetNumber[1];
            if (sheetNumber.StartsWith("A") || sheetNumber.StartsWith("S"))
            {
                if (digit == '1')
                {
                    if (levelHint.HasValue && levelHint.Value >= 2)
                        return ("upper_plan", 0.86, "sheet_number", false, sheetNumber, levelHint);
                    if (levelHint == 0 || levelHint == 1 || sheetNumber.EndsWith("101") || sheetNumber.EndsWith("102"))
                        return ("ground_plan", 0.84, "sheet_number", false, sheetNumber, levelHint ?? 0);
                    return ("upper_plan", 0.72, "sheet_number", true, sheetNumber, levelHint);
                }
                if (digit == '2')
                    return ("elevation", 0.88, "sheet_number", false, sheetNumber, null);
                if (digit == '3')
                    return ("section", 0.88, "sheet_number", false, sheetNumber, null);
                if (digit == '6')
                    return ("schedule", 0.88, "sheet_number", false, sheetNumber, null);
                if (digit is '0' or '4' or '5' or '7' or '8' or '9')
                    return ("reference", 0.78, "sheet_number", false, sheetNumber, null);
            }
        }

        // Tier 3: Optional title-block / native text / OCR snippet
        if (!string.IsNullOrWhiteSpace(textLower))
        {
            var txtHit = MatchRoleFromText(textLower, "title_block_text");
            if (txtHit is not null)
            {
                return (txtHit.Value.Role, Math.Min(txtHit.Value.Conf, 0.82), txtHit.Value.Src, false, sheetNumber, levelHint);
            }
        }

        // Tier 4: Ambiguous -> flag honestly for vision tie-break (never invent high confidence)
        if (pageNumber == 1 && lower.Contains("plan"))
            return ("ground_plan", 0.55, "fallback_ambiguous", true, sheetNumber, 0);

        return ("reference", 0.35, "ambiguous", true, sheetNumber, levelHint);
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
        CancellationToken ct = default)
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

        var thumbDir = Path.Combine(outputWorkDir, "autorun", runId, "thumbs");
        Directory.CreateDirectory(thumbDir);

        var rawItems = new List<(DrawingIntakeItem Item, int? LevelHint)>();
        int seq = 0;

        foreach (var file in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var fi = new FileInfo(file);
            var ext = fi.Extension.ToLowerInvariant();
            var sha = ComputeFileSha256Hex(file);

            if (ext == ".pdf")
            {
                List<RenderedPage>? pages = null;
                if (renderPdfThumbs)
                {
                    try
                    {
                        pages = await LocalPdfRenderer.RenderPdfToPngPagesAsync(file, outputWorkDir, ct, destinationWidthOverride: 360);
                    }
                    catch (Exception ex)
                    {
                        warnings.Add($"PDF thumbnail render skipped for {fi.Name}: {ex.Message}");
                    }
                }

                int totalPages = pages?.Count ?? 1;
                for (int p = 1; p <= totalPages; p++)
                {
                    seq++;
                    var itemId = $"drw_{seq:D3}";
                    string? thumbPath = null;
                    if (pages is not null && p - 1 < pages.Count)
                    {
                        thumbPath = Path.Combine(thumbDir, $"{itemId}.png");
                        await File.WriteAllBytesAsync(thumbPath, pages[p - 1].PngBytes, ct);
                    }
                    var pageLabel = totalPages > 1 ? $"{Path.GetFileNameWithoutExtension(fi.Name)} p{p}{ext}" : fi.Name;
                    var (role, conf, src, needsVis, sheetNo, lvlHint) = Classify(pageLabel, p);
                    bool selected = role is "ground_plan" or "upper_plan";
                    rawItems.Add((new DrawingIntakeItem(
                        itemId, file, pageLabel, ext, p, totalPages, role, conf, -1, "", src, needsVis, selected, sha, thumbPath, fi.Length, sheetNo), lvlHint));
                }
            }
            else
            {
                seq++;
                var itemId = $"drw_{seq:D3}";
                string? thumbPath = null;
                if (ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" && fi.Length <= 8 * 1024 * 1024)
                {
                    // Reuse raster file directly as thumbnail source for fast zero-dependency preview
                    thumbPath = file;
                }
                var (role, conf, src, needsVis, sheetNo, lvlHint) = Classify(fi.Name, 1);
                bool selected = role is "ground_plan" or "upper_plan";
                rawItems.Add((new DrawingIntakeItem(
                    itemId, file, fi.Name, ext, 1, 1, role, conf, -1, "", src, needsVis, selected, sha, thumbPath, fi.Length, sheetNo), lvlHint));
            }
        }

        // Assign deterministic floor order: ground_plan = 0, upper_plan = 1..N sorted by level hint then name
        var plans = rawItems
            .Where(x => x.Item.Role is "ground_plan" or "upper_plan")
            .OrderBy(x => x.Item.Role == "ground_plan" ? 0 : 1)
            .ThenBy(x => x.LevelHint ?? 99)
            .ThenBy(x => x.Item.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var orderMap = new Dictionary<string, (int Order, string Name)>(StringComparer.OrdinalIgnoreCase);
        int floorIdx = 0;
        foreach (var (it, _) in plans)
        {
            var name = floorIdx == 0 ? "Ground Floor" : $"Level {floorIdx + 1}";
            orderMap[it.ItemId] = (floorIdx, name);
            floorIdx++;
        }

        var finalItems = rawItems
            .Select(x => orderMap.TryGetValue(x.Item.ItemId, out var ord)
                ? x.Item with { FloorOrder = ord.Order, SuggestedFloorName = ord.Name }
                : x.Item)
            .ToList();

        return new DrawingRegisterResult(
            RunId: runId,
            CreatedUtc: DateTimeOffset.UtcNow.ToString("O"),
            SourceFolder: string.IsNullOrWhiteSpace(folderPath) ? null : Path.GetFullPath(folderPath),
            Items: finalItems,
            PlanCount: finalItems.Count(x => x.Role is "ground_plan" or "upper_plan"),
            AmbiguousCount: finalItems.Count(x => x.NeedsVisionTieBreak),
            SkippedCount: skipped,
            Warnings: warnings);
    }

    private static string ComputeFileSha256Hex(string path)
    {
        using var fs = File.OpenRead(path);
        var hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
