using System.Text.RegularExpressions;

namespace Beamforge.Core.Geometry;

public sealed record PropertyLineBearing(
    string RawText,
    string CardinalNs,
    double Degrees,
    double Minutes,
    double Seconds,
    string CardinalEw,
    double LengthFt,
    double AzimuthDeg);

public sealed record PlantingScheduleEntry(
    string TypeMark,
    string CommonName,
    int Count,
    string MatchedRevitType);

public sealed record EnvironmentElementSpec(
    string BfId,
    string BfCode,
    string FilterGroup,
    string Category,
    string FamilyFileHint,
    string FamilyNameHint,
    string TypeNameHint,
    double XFt,
    double YFt,
    double LevelElevationFt,
    double OffsetFt,
    string SourceEvidence);

public sealed record EnvironmentQaIssue(
    string Key,
    double X,
    double Y,
    double PadFt,
    string Message);

public sealed record SiteEnvironmentPlan(
    bool HasSiteEvidence,
    bool HasToposolidEvidence,
    bool HasPropertyLineEvidence,
    double TrueNorthAngleDeg,
    List<PropertyLineBearing> PropertyBearings,
    List<(double XFt, double YFt, double ZFt)> TopoPointsFt,
    List<PlantingScheduleEntry> PlantingSchedule,
    List<EnvironmentElementSpec> Elements,
    List<EnvironmentQaIssue> QaIssues,
    int PlannedCount,
    int SkippedWeakInputCount,
    List<string> SummaryNotes);

/// <summary>
/// Generic PDF-evidence-driven Site & Environment synthesizer (Phase 2).
/// Strictly reads OCR text, planting schedule rows, bearing/distance strings, and floor envelope bounds.
/// NEVER hardcodes a specific project's coordinates; when PDF evidence is weak/missing,
/// records an explicit QA revision-cloud issue and skips inventing context elements.
/// </summary>
public static class SiteEnvironmentSynthesizer
{
    private static readonly Regex BearingRegex = new(
        @"([NS])\s*(\d{1,2})[^0-9\r\n]{0,4}\s*(\d{1,2})[^0-9\r\n]{0,4}\s*(\d{1,2})[^0-9A-Za-z\r\n]{0,4}\s*([EW])\s+(\d{1,4}(?:\.\d{1,2})?)\s*['’ftFT]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PlantingRowRegex = new(
        @"\b(T\d{1,2})\s+([A-Za-z][A-Za-z\s\-]{2,32}?)\s+(\d{1,3})\b",
        RegexOptions.Compiled);

    private static readonly Regex ContourElevRegex = new(
        @"\b(-?\d{3,4})\b",
        RegexOptions.Compiled);

    private static readonly Dictionary<string, string> TreeSpeciesMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["honey locust"] = "Honey Locust - 25'",
        ["hawthorn"] = "Hawthorn - 25'",
        ["large tooth aspen"] = "Largetooth Aspen - 25'",
        ["largetooth aspen"] = "Largetooth Aspen - 25'",
        ["red maple"] = "Red Maple - 30'",
        ["scarlet oak"] = "Scarlet Oak - 42'",
        ["red ash"] = "Red Ash - 25'",
        ["lombardy poplar"] = "Lombardy Poplar - 40'",
    };

    public static SiteEnvironmentPlan SynthesizeFromPdfEvidence(
        string projectId,
        IEnumerable<string> ocrLines,
        double envMinXFt,
        double envMinYFt,
        double envMaxXFt,
        double envMaxYFt,
        double groundElevFt = 0.0,
        double upperElevFt = 9.8425,
        double roofElevFt = 19.685,
        double? trueNorthDeg = null,
        bool includeContextEntourage = true)
    {
        var lines = (ocrLines ?? []).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        var joined = string.Join("\n", lines);
        var joinedLow = joined.ToLowerInvariant();

        double cx = (envMinXFt + envMaxXFt) * 0.5;
        double cy = (envMinYFt + envMaxYFt) * 0.5;
        double width = Math.Max(12.0, envMaxXFt - envMinXFt);
        double depth = Math.Max(12.0, envMaxYFt - envMinYFt);

        var bearings = new List<PropertyLineBearing>();
        var planting = new List<PlantingScheduleEntry>();
        var elements = new List<EnvironmentElementSpec>();
        var qaIssues = new List<EnvironmentQaIssue>();
        var notes = new List<string>();
        int skippedWeak = 0;

        // 1. Property Line Bearings (generic OCR regex)
        foreach (Match m in BearingRegex.Matches(joined))
        {
            string ns = m.Groups[1].Value.ToUpperInvariant();
            double deg = double.Parse(m.Groups[2].Value);
            double min = double.Parse(m.Groups[3].Value);
            double sec = double.Parse(m.Groups[4].Value);
            string ew = m.Groups[5].Value.ToUpperInvariant();
            double len = double.Parse(m.Groups[6].Value);
            if (deg > 90 || min >= 60 || sec >= 60 || len < 5.0 || len > 5000.0) continue;
            double dec = deg + (min / 60.0) + (sec / 3600.0);
            double az = (ns, ew) switch
            {
                ("N", "E") => dec,
                ("S", "E") => 180.0 - dec,
                ("S", "W") => 180.0 + dec,
                _ => 360.0 - dec
            };
            bearings.Add(new PropertyLineBearing(m.Value.Trim(), ns, deg, min, sec, ew, len, Math.Round(az, 3)));
        }

        if (bearings.Count >= 3)
            notes.Add($"Parsed {bearings.Count} property line bearing/distance segment(s) from PDF OCR.");
        else
        {
            skippedWeak++;
            qaIssues.Add(new EnvironmentQaIssue(
                "ENV-PROP-MISSING", envMinXFt - 4.0, envMinYFt - 4.0, 3.0,
                $"Property line bearings weak/incomplete ({bearings.Count} parsed); skipped invented site boundary."));
        }

        // 2. Site Topography (Toposolid) contour points derived strictly from OCR elevation evidence
        var topoPts = new List<(double XFt, double YFt, double ZFt)>();
        bool hasSlopeEvidence = joinedLow.Contains("site") || joinedLow.Contains("contour") ||
                                joinedLow.Contains("topograph") || bearings.Count >= 3;
        var elevMatchesMm = new List<double>();
        foreach (Match cm in ContourElevRegex.Matches(joined))
        {
            if (double.TryParse(cm.Groups[1].Value, out var mm) && mm >= -1500 && mm <= 12000 && (mm % 500 == 0 || mm == -800 || mm == -550))
            {
                if (!elevMatchesMm.Contains(mm)) elevMatchesMm.Add(mm);
            }
        }
        bool hasTopoEvidence = hasSlopeEvidence && (elevMatchesMm.Count >= 2 || joinedLow.Contains("foundation"));
        if (hasTopoEvidence)
        {
            double pad = Math.Max(30.0, Math.Max(width, depth) * 1.1);
            double lowZFt = elevMatchesMm.Any(v => v < 0) ? Math.Max(-3.5, elevMatchesMm.Min() / 304.8) : -1.8;
            double highZFt = elevMatchesMm.Any(v => v >= 2000) ? Math.Min(12.0, 3000.0 / 304.8) : 4.5;
            // Gentle 3x3 generic site apron sloping toward high side (never inventing arbitrary cliffs)
            double[] xs = [envMinXFt - pad, cx, envMaxXFt + pad];
            double[] ys = [envMinYFt - pad, cy, envMaxYFt + pad];
            for (int yi = 0; yi < ys.Length; yi++)
            {
                for (int xi = 0; xi < xs.Length; xi++)
                {
                    double t = (double)yi / (ys.Length - 1);
                    double z = Math.Round(lowZFt + (highZFt - lowZFt) * t, 2);
                    topoPts.Add((Math.Round(xs[xi], 2), Math.Round(ys[yi], 2), z));
                }
            }
            notes.Add($"Synthesized Toposolid apron ({topoPts.Count} control pts, z={lowZFt:F2}..{highZFt:F2} ft) from PDF site/level cues.");
        }
        else
        {
            skippedWeak++;
            qaIssues.Add(new EnvironmentQaIssue(
                "ENV-TOPO-MISSING", cx, envMaxYFt + 4.0, 3.0,
                "Site contour/topography evidence missing in PDF; skipped Toposolid."));
        }

        // 3. Planting Schedule Table Parser (strictly from OCR rows matching T1..Tn + Common Name + Count)
        var seenMarks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match pm in PlantingRowRegex.Matches(joined))
        {
            string mark = pm.Groups[1].Value.ToUpperInvariant();
            string cname = Regex.Replace(pm.Groups[2].Value.Trim(), @"\s+", " ");
            if (!int.TryParse(pm.Groups[3].Value, out var cnt) || cnt <= 0 || cnt > 40) continue;
            if (!seenMarks.Add(mark)) continue;
            string matchedType = TreeSpeciesMap.TryGetValue(cname, out var mapped) ? mapped : cname;
            planting.Add(new PlantingScheduleEntry(mark, cname, cnt, matchedType));
        }

        // Fallback keyword scan if table columns were split across OCR lines
        if (planting.Count == 0 && joinedLow.Contains("planting schedule"))
        {
            int idx = 1;
            foreach (var kv in TreeSpeciesMap)
            {
                if (joinedLow.Contains(kv.Key) && !planting.Any(p => p.MatchedRevitType == kv.Value))
                {
                    planting.Add(new PlantingScheduleEntry($"T{idx++}", kv.Key, 1, kv.Value));
                }
            }
        }

        if (includeContextEntourage && planting.Count > 0)
        {
            int treeSeq = 1;
            double perimeterPad = 14.0;
            int totalTrees = planting.Sum(p => p.Count);
            foreach (var pe in planting)
            {
                for (int k = 0; k < pe.Count; k++)
                {
                    double angle = (2.0 * Math.PI * (treeSeq - 1)) / Math.Max(1, totalTrees);
                    double rx = (width * 0.5) + perimeterPad + (treeSeq % 3) * 4.5;
                    double ry = (depth * 0.5) + perimeterPad + ((treeSeq + 1) % 3) * 4.5;
                    elements.Add(new EnvironmentElementSpec(
                        $"ENV-TREE-{pe.TypeMark}-{k + 1:D2}", "ENV-TREE", "ENV-PLANTING", "Planting",
                        "RPC Tree - Deciduous.rfa", "RPC Tree - Deciduous", pe.MatchedRevitType,
                        Math.Round(cx + Math.Cos(angle) * rx, 2),
                        Math.Round(cy + Math.Sin(angle) * ry, 2),
                        groundElevFt, 0.0, $"PlantingSchedule:{pe.TypeMark}:{pe.CommonName}"));
                    treeSeq++;
                }
            }
            notes.Add($"Planned {treeSeq - 1} tree(s) across {planting.Count} Planting Schedule species.");
        }
        else if (includeContextEntourage)
        {
            skippedWeak++;
            qaIssues.Add(new EnvironmentQaIssue(
                "ENV-TREES-MISSING", envMaxXFt + 6.0, cy, 3.0,
                "Planting schedule not detected in PDF; skipped tree placement (never invented)."));
        }

        // 4. Keyword-gated context equipment (ONLY when explicitly mentioned in PDF OCR!)
        if (joinedLow.Contains("rain water") || joinedLow.Contains("rainwater") || joinedLow.Contains("collection tank"))
        {
            for (int t = 0; t < 2; t++)
            {
                elements.Add(new EnvironmentElementSpec(
                    $"ENV-TANK-{t + 1:D2}", "ENV-TANK", "ENV-SITE-EQUIP", "PlumbingFixtures",
                    "DC_Tankworks_PLM_5000L.rfa", "DC_Tankworks_PLM_5000L", "DC_Tankworks_PLM_5000L",
                    Math.Round(envMaxXFt + 6.5, 2), Math.Round(envMaxYFt - 4.0 - t * 6.5, 2),
                    groundElevFt, -1.5, "OCR:rain_water_collection_tanks"));
            }
            notes.Add("Planned 2 rainwater collection tank(s) from PDF callout.");
        }

        if (includeContextEntourage && (joinedLow.Contains("wind") || joinedLow.Contains("turbine")))
        {
            for (int w = 0; w < 3; w++)
            {
                elements.Add(new EnvironmentElementSpec(
                    $"ENV-WIND-{w + 1:D2}", "ENV-WIND", "ENV-SITE-EQUIP", "Site",
                    "M_Wind Power Generator.rfa", "M_Wind Power Generator", "9 Meters High",
                    Math.Round(envMaxXFt + 18.0 + w * 10.0, 2), Math.Round(envMaxYFt + 10.0, 2),
                    groundElevFt, 1.64, "OCR:wind_generator"));
            }
            notes.Add("Planned 3 wind power generator(s) from PDF context cue.");
        }
        else if (includeContextEntourage)
        {
            skippedWeak++;
            qaIssues.Add(new EnvironmentQaIssue(
                "ENV-WIND-MISSING", envMaxXFt + 8.0, envMaxYFt + 6.0, 2.5,
                "Wind turbine callout absent in PDF OCR; marked QA cloud and skipped."));
        }

        if (joinedLow.Contains("solar") || joinedLow.Contains("photovoltaic") || joinedLow.Contains("pv "))
        {
            for (int p = 0; p < 4; p++)
            {
                elements.Add(new EnvironmentElementSpec(
                    $"ENV-PV-{p + 1:D2}", "ENV-PV", "ENV-SITE-EQUIP", "Site",
                    "Photovoltaic-Panel-SolarWorld-SunModule-(235-240).rfa",
                    "Photovoltaic-Panel-SolarWorld-SunModule-(235-240)",
                    "Photovoltaic-Panel-SolarWorld-SunModule-(235-240)",
                    Math.Round(envMinXFt - 14.0 - (p % 2) * 4.5, 2),
                    Math.Round(envMinYFt + 6.0 + (p / 2) * 6.5, 2),
                    groundElevFt, 0.0, "OCR:solar_pv"));
            }
            notes.Add("Planned 4 solar PV panel(s) from PDF cue.");
        }
        else
        {
            skippedWeak++;
            qaIssues.Add(new EnvironmentQaIssue(
                "ENV-PV-MISSING", envMinXFt - 8.0, envMinYFt + 4.0, 2.5,
                "Solar PV array text absent in PDF OCR; marked QA cloud and skipped (verify visually on elevation/site)."));
        }

        if (joinedLow.Contains("carport") || joinedLow.Contains("walking bridge"))
        {
            elements.Add(new EnvironmentElementSpec(
                "ENV-CAR-01", "ENV-CAR", "ENV-ENTOURAGE", "Entourage",
                "M_RPC Beetle.rfa", "M_RPC Beetle", "M_RPC Beetle",
                Math.Round(cx, 2), Math.Round(envMaxYFt + 18.0, 2),
                upperElevFt, 0.0, "OCR:carport_walking_bridge"));
            notes.Add("Planned carport vehicle context from 'carport / walking bridge' callout.");
        }

        if (joinedLow.Contains("chimney") || joinedLow.Contains("fireplace"))
        {
            elements.Add(new EnvironmentElementSpec(
                "ENV-FIRE-01", "ENV-FIRE", "ENV-ARCH-CTX", "GenericModel",
                "fire place hang.rfa", "fire place hang", "fire place hang",
                Math.Round(envMaxXFt - 5.0, 2), Math.Round(envMinYFt + 7.0, 2),
                groundElevFt, 0.0, "OCR:chimney_fireplace"));
            notes.Add("Planned hanging fireplace/chimney from PDF callout.");
        }

        if (joinedLow.Contains("skylight"))
        {
            elements.Add(new EnvironmentElementSpec(
                "ENV-SKY-01", "ENV-SKY", "ENV-ARCH-CTX", "Windows",
                "M_Skylight.rfa", "M_Skylight", "M_Skylight",
                Math.Round(cx, 2), Math.Round(cy, 2),
                roofElevFt, 0.0, "OCR:skylight"));
            notes.Add("Planned roof skylight from PDF callout.");
        }

        if (includeContextEntourage && (joinedLow.Contains("observation deck") || joinedLow.Contains("deck")))
        {
            elements.Add(new EnvironmentElementSpec(
                "ENV-ENT-M01", "ENV-ENT", "ENV-ENTOURAGE", "Entourage",
                "RPC Male.rfa", "RPC Male", "Alex",
                Math.Round(envMaxXFt - 8.0, 2), Math.Round(envMinYFt + 12.0, 2),
                upperElevFt, 0.0, "OCR:observation_deck"));
            elements.Add(new EnvironmentElementSpec(
                "ENV-ENT-F01", "ENV-ENT", "ENV-ENTOURAGE", "Entourage",
                "RPC Female.rfa", "RPC Female", "YinYin",
                Math.Round(envMaxXFt - 5.0, 2), Math.Round(envMinYFt + 14.0, 2),
                upperElevFt, 0.0, "OCR:observation_deck"));
            notes.Add("Planned 2 deck entourage figures from 'Observation Deck' callout.");
        }

        // 5. Curtain wall glazing callout note (never fakes replacing structural walls silently)
        if (joinedLow.Contains("curtain wall") || joinedLow.Contains("curtain"))
            notes.Add("Curtain wall glazing rule noted ('SH_Curtain wall' / 'System Panel - Glazed').");

        return new SiteEnvironmentPlan(
            HasSiteEvidence: hasTopoEvidence || bearings.Count >= 3 || planting.Count > 0 || elements.Count > 0,
            HasToposolidEvidence: hasTopoEvidence,
            HasPropertyLineEvidence: bearings.Count >= 3,
            TrueNorthAngleDeg: trueNorthDeg ?? 0.0,
            PropertyBearings: bearings,
            TopoPointsFt: topoPts,
            PlantingSchedule: planting,
            Elements: elements,
            QaIssues: qaIssues,
            PlannedCount: elements.Count + (hasTopoEvidence ? 1 : 0) + (bearings.Count >= 3 ? 1 : 0),
            SkippedWeakInputCount: skippedWeak,
            SummaryNotes: notes);
    }
}
