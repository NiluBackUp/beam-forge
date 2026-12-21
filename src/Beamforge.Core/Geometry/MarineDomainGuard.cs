using System.Text.RegularExpressions;

namespace Beamforge.Core.Geometry;

public sealed record MarineDomainCheckResult(
    bool IsMarineDomain,
    string Domain,
    int SignalCount,
    List<string> MatchedSignals,
    string Message,
    string RevisionCloudNote,
    int FakeWallsColumnsFootings);

/// <summary>
/// Detects marine / naval vessel General Arrangement (GA) drawings so Beamforge's
/// rectilinear building pipeline fails cleanly instead of inventing walls, columns,
/// or concrete footings inside a ship hull.
/// </summary>
public static class MarineDomainGuard
{
    private static readonly (string Key, Regex Pattern)[] MarineSignals =
    [
        ("LOA", new Regex(@"\b(LOA|LENGTH\s+OVERALL)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("LBP", new Regex(@"\b(LBP|LENGTH\s+BETWEEN\s+PERPENDICULARS)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("ABL", new Regex(@"\b(ABL|ABOVE\s+BASELINE)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("BHD", new Regex(@"\b(BHD|BULKHEAD|WATERTIGHT\s+DOOR|WTD)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("FR_FRAMES", new Regex(@"\b(FRAME\s+SPACING|FR\.?\s*\d{1,3}\s*(?:TO|-)\s*\d{1,3}|\d+\s*mm\s+FRAME\s+SPACING)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("FIRE_ZONES", new Regex(@"\bFZ\s*[1-5]\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("TANK_TOP", new Regex(@"\b(TANK\s+TOP|INNER\s+BOTTOM|DOUBLE\s+BOTTOM|DB\s+(?:WBT|FWBT|SWBT|VOID))\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("MAIN_DECK", new Regex(@"\b(MAIN\s+DECK|2ND\s+DECK|3RD\s+DECK|4TH\s+DECK|QUARTERDECK)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("INBOARD_PROFILE", new Regex(@"\b(INBOARD\s+PROFILE|OUTBOARD\s+PROFILE|WATERLINE\s+PROFILE)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("NAVAL_MISC", new Regex(@"\b(BOW\s+THRUSTER|STERN\s+THRUSTER|PORT\s*&\s*STARBOARD|MARITIME|RO/RO|CADET\s+BERTHING)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
    ];

    public const int DetectionThreshold = 3;

    public static MarineDomainCheckResult Inspect(IEnumerable<string> ocrLines, string? fileNameHint = null)
    {
        var parts = (ocrLines ?? []).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        if (!string.IsNullOrWhiteSpace(fileNameHint))
            parts.Add(fileNameHint!);
        var text = string.Join("\n", parts);

        var matched = new List<string>();
        foreach (var (key, rx) in MarineSignals)
        {
            if (rx.IsMatch(text))
                matched.Add(key);
        }

        // Also match NSMV ship drawing identifier cleanly
        if (Regex.IsMatch(text, @"\bNSMV\b", RegexOptions.IgnoreCase) && !matched.Contains("NAVAL_MISC"))
            matched.Add("NSMV");

        bool isMarine = matched.Count >= DetectionThreshold;
        if (!isMarine)
        {
            return new MarineDomainCheckResult(
                IsMarineDomain: false,
                Domain: "building",
                SignalCount: matched.Count,
                MatchedSignals: matched,
                Message: "Building domain check passed.",
                RevisionCloudNote: "",
                FakeWallsColumnsFootings: 0);
        }

        var sigStr = string.Join(", ", matched);
        return new MarineDomainCheckResult(
            IsMarineDomain: true,
            Domain: "marine_vessel_ga",
            SignalCount: matched.Count,
            MatchedSignals: matched,
            Message: $"Unsupported domain: Marine/Vessel GA detected ({matched.Count} signals: {sigStr}). Refused building walls, columns, beams, and footings.",
            RevisionCloudNote: $"BF QA: Unsupported marine/vessel GA ({sigStr}). Zero walls/columns/footings built.",
            FakeWallsColumnsFootings: 0);
    }
}
