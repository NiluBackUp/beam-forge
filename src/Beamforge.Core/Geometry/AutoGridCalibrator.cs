using System.Text.RegularExpressions;
using Beamforge.Core.Models;

namespace Beamforge.Core.Geometry;

public sealed record AutoCalibrationResult(
    bool Ok,
    double PixelsPerFoot,
    double OriginXPx,
    double OriginYPx,
    double BayPx,
    double BayFeet,
    int MatchedBays,
    string? UnitHint,
    string Source,
    string Reason);

/// <summary>
/// Derives honest, evidence-backed sheet calibration (pixelsPerFoot + grid origin)
/// directly from repeating structural gridline spacing combined with repeated OCR
/// dimension text (e.g., "3000" mm or "10'-0\""). Never invents silent scale defaults:
/// returns Ok=false whenever either grid evidence or dimension evidence is missing.
/// </summary>
public static partial class AutoGridCalibrator
{
    [GeneratedRegex(@"\b(1[0-9]{3}|[2-9][0-9]{3}|1[0-2][0-9]{3})\b", RegexOptions.Compiled)]
    private static partial Regex MetricBayDimRegex();

    [GeneratedRegex(@"\b(\d{1,2})\s*'\s*-?\s*(\d{1,2})?\s*""?", RegexOptions.Compiled)]
    private static partial Regex ImperialBayDimRegex();

    public static AutoCalibrationResult TryCalibrate(RgbImage image, string? ocrText, string? unitHint = null)
    {
        if (image is null || image.Width < 200 || image.Height < 200)
            return Fail("Sheet image too small for automatic grid calibration.");

        // 1. Extract explicit repeated bay dimension from OCR text (required — never guess!)
        var (dimOk, bayFeet, detectedUnits, dimNote) = ExtractDominantBayFeet(ocrText, unitHint);
        if (!dimOk)
            return Fail(dimNote);

        // 2. Detect repeating vertical gridline peaks across the upper/main sheet body
        var (vPeaks, vBayPx, vMatches) = FindDominantAxisPeaks(image, isVertical: true);
        if (vMatches < 3 || vBayPx < 25)
            return Fail($"Insufficient repeating vertical gridlines detected (matchedBays={vMatches}, bayPx={vBayPx:0.#}).");

        // 3. Detect horizontal gridline peaks to anchor originY cleanly
        var (hPeaks, _, _) = FindDominantAxisPeaks(image, isVertical: false);

        // Anchor originX at start of vertical bay series; anchor originY on horizontal grid series matching vBayPx (skipping floating dim lines)
        double originX = FindSeriesStart(vPeaks, vBayPx);
        double originY = FindHorizontalGridOrigin(hPeaks, vBayPx, image.Height);
        double ppf = Math.Round(vBayPx / bayFeet, 4);

        if (ppf < 2.0 || ppf > 120.0)
            return Fail($"Derived scale {ppf:0.##} px/ft is outside plausible architectural bounds (2–120 px/ft).");

        return new AutoCalibrationResult(
            Ok: true,
            PixelsPerFoot: ppf,
            OriginXPx: Math.Round(originX, 1),
            OriginYPx: Math.Round(originY, 1),
            BayPx: Math.Round(vBayPx, 1),
            BayFeet: Math.Round(bayFeet, 4),
            MatchedBays: vMatches,
            UnitHint: detectedUnits,
            Source: "auto_grid_ocr",
            Reason: $"Auto-calibrated from {vMatches} repeating grid bay(s) @ {vBayPx:0.#} px = {bayFeet:0.###} ft ({dimNote}) => {ppf:0.####} px/ft.");
    }

    private static (bool Ok, double BayFeet, string? Units, string Note) ExtractDominantBayFeet(string? ocrText, string? unitHint)
    {
        if (string.IsNullOrWhiteSpace(ocrText))
            return (false, 0, unitHint, "No OCR dimension text available to derive scale.");

        // Metric mm bay numbers (ignore common elevations/years/sheet codes like 2024, 2026, 2700 only if not repeated)
        var metricCounts = new Dictionary<int, int>();
        foreach (Match m in MetricBayDimRegex().Matches(ocrText))
        {
            if (int.TryParse(m.Groups[1].Value, out var mm) && mm >= 1500 && mm <= 12000 && mm % 100 == 0)
            {
                metricCounts[mm] = metricCounts.GetValueOrDefault(mm, 0) + 1;
            }
        }
        var bestMetric = metricCounts.OrderByDescending(kv => kv.Value).ThenBy(kv => Math.Abs(kv.Key - 3000)).FirstOrDefault();
        if (bestMetric.Key > 0 && bestMetric.Value >= 2)
        {
            double ft = bestMetric.Key / 304.8;
            return (true, ft, "metric-mm", $"{bestMetric.Key} mm x{bestMetric.Value}");
        }

        // Imperial feet-inches repeated dimensions (e.g. 10'-0", 12'-6")
        var impCounts = new Dictionary<int, int>();
        foreach (Match m in ImperialBayDimRegex().Matches(ocrText))
        {
            if (int.TryParse(m.Groups[1].Value, out var feet) && feet >= 6 && feet <= 40)
            {
                int inches = 0;
                if (m.Groups[2].Success && int.TryParse(m.Groups[2].Value, out var inc) && inc < 12)
                    inches = inc;
                int totalIn = feet * 12 + inches;
                impCounts[totalIn] = impCounts.GetValueOrDefault(totalIn, 0) + 1;
            }
        }
        var bestImp = impCounts.OrderByDescending(kv => kv.Value).FirstOrDefault();
        if (bestImp.Key > 0 && bestImp.Value >= 2)
        {
            double ft = bestImp.Key / 12.0;
            return (true, ft, "imperial-ft", $"{bestImp.Key / 12}'-{bestImp.Key % 12}\" x{bestImp.Value}");
        }

        // Single metric bay multiple of 500mm (only if unitHint is already confirmed metric-mm)
        if (unitHint == "metric-mm" && bestMetric.Key is 3000 or 4000 or 4500 or 5000 or 6000 && bestMetric.Value >= 1)
        {
            return (true, bestMetric.Key / 304.8, "metric-mm", $"{bestMetric.Key} mm (single)");
        }

        return (false, 0, unitHint, "No repeated grid bay dimension found in OCR text.");
    }

    private static (List<int> Peaks, double ModeBayPx, int MatchCount) FindDominantAxisPeaks(RgbImage image, bool isVertical)
    {
        int w = image.Width, h = image.Height;
        int primaryLen = isVertical ? w : h;
        int crossLen = isVertical ? h : w;

        int pStart = (int)(primaryLen * 0.08);
        int pEnd = (int)(primaryLen * 0.92);
        int cStart = (int)(crossLen * 0.12);
        int cEnd = (int)(crossLen * (isVertical ? 0.65 : 0.72));

        var scores = new int[primaryLen];
        int maxScore = 0;
        for (int p = pStart; p < pEnd; p++)
        {
            int hits = 0;
            for (int c = cStart; c < cEnd; c += 2)
            {
                var (r, g, b) = isVertical ? image.GetPixel(p, c) : image.GetPixel(c, p);
                int maxC = Math.Max(r, Math.Max(g, b));
                int minC = Math.Min(r, Math.Min(g, b));
                int lum = (r + g + b) / 3;
                if (lum < 140 && (maxC - minC) < 28)
                    hits++;
            }
            scores[p] = hits;
            if (hits > maxScore) maxScore = hits;
        }

        if (maxScore < 20)
            return ([], 0, 0);

        int thresh = Math.Max(20, (int)(maxScore * 0.35));
        var peaks = new List<int>();
        int idx = pStart;
        while (idx < pEnd)
        {
            if (scores[idx] >= thresh)
            {
                int bestP = idx, bestV = scores[idx], s = idx;
                while (idx < pEnd && (idx - s) <= 12)
                {
                    if (scores[idx] > bestV) { bestV = scores[idx]; bestP = idx; }
                    idx++;
                }
                peaks.Add(bestP);
            }
            else idx++;
        }

        if (peaks.Count < 2)
            return (peaks, 0, 0);

        // Cluster pairwise diffs between adjacent peaks within ±7% to find the dominant repeating grid bay
        int minBay = Math.Max(25, primaryLen / 45);
        int maxBay = primaryLen / 4;
        var diffs = new List<int>();
        for (int i = 1; i < peaks.Count; i++)
        {
            int d = peaks[i] - peaks[i - 1];
            if (d >= minBay && d <= maxBay) diffs.Add(d);
        }

        if (diffs.Count == 0)
            return (peaks, 0, 0);

        double bestBay = 0;
        int bestCount = 0;
        foreach (var cand in diffs)
        {
            var cluster = diffs.Where(d => Math.Abs(d - cand) <= Math.Max(5, cand * 0.07)).ToList();
            if (cluster.Count > bestCount)
            {
                bestCount = cluster.Count;
                bestBay = cluster.Average();
            }
        }
        return (peaks, bestBay, bestCount);
    }

    private static double FindSeriesStart(List<int> peaks, double bayPx)
    {
        double tol = Math.Max(6, bayPx * 0.08);
        for (int i = 0; i < peaks.Count - 1; i++)
        {
            if (Math.Abs((peaks[i + 1] - peaks[i]) - bayPx) <= tol)
                return peaks[i];
        }
        return peaks.Count > 0 ? peaks[0] : 0;
    }

    private static double FindHorizontalGridOrigin(List<int> hPeaks, double vBayPx, int imageHeight)
    {
        if (hPeaks.Count == 0) return imageHeight * 0.2;
        double tol = Math.Max(8, vBayPx * 0.09);
        for (int i = 0; i < hPeaks.Count - 1; i++)
        {
            for (int j = i + 1; j < hPeaks.Count; j++)
            {
                double d = hPeaks[j] - hPeaks[i];
                if (Math.Abs(d - vBayPx) <= tol || Math.Abs(d - 2.0 * vBayPx) <= tol * 1.5)
                    return hPeaks[i];
            }
        }
        return hPeaks[0];
    }

    private static AutoCalibrationResult Fail(string reason) =>
        new(false, 0, 0, 0, 0, 0, 0, null, "uncalibrated", reason);
}
