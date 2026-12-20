using Beamforge.Core.Models;

namespace Beamforge.Core.Geometry;

public sealed record SyntheticStyleVariant(
    string Name,
    double PixelsPerFoot,
    double ExteriorThicknessIn,
    double InteriorThicknessIn,
    byte WallGrayLum,
    int NoiseAmplitude,
    int Seed);

public sealed record SyntheticBenchmarkCaseResult(
    string VariantName,
    int ImageWidthPx,
    int ImageHeightPx,
    DetectionBenchmarkReport Report,
    bool Passed,
    List<string> Failures);

/// <summary>
/// Deterministic synthetic floor-plan renderer and regression benchmark harness.
/// Renders normalized Beamforge FloorExtraction JSON across varied wall thicknesses,
/// poché gray levels, scales, and pixel noise with exact known ground truth (zero external libs,
/// zero NC dataset shipping).
/// </summary>
public static class SyntheticPlanBenchmark
{
    public static IReadOnlyList<SyntheticStyleVariant> DefaultVariants { get; } =
    [
        new("clean-standard", 16.0, 15.0, 7.5, 148, 0, 101),
        new("thick-masonry-noisy", 16.0, 18.0, 9.0, 138, 6, 202),
        new("light-compact", 14.0, 12.0, 6.0, 158, 4, 303)
    ];

    /// <summary>Builds a clean rectangular + T-partition reference plan with exact coordinates.</summary>
    public static FloorExtraction BuildCanonicalPlan(SyntheticStyleVariant v)
    {
        double extT = v.ExteriorThicknessIn;
        double intT = v.InteriorThicknessIn;
        var ext = new FloorExtraction
        {
            FloorName = $"Synthetic-{v.Name}",
            Scale = new ScaleInfo(
                $"Synthetic {v.PixelsPerFoot:0.#} px/ft", v.PixelsPerFoot, 30.0, 22.0, 1.0, "exact synthetic",
                new Point2D(32, 32), new ImageBoundsPx(1, 1)),
            ImageBoundsPx = new ImageBoundsPx(1, 1)
        };

        // 4 exterior walls forming 30x22 ft box
        ext.Walls.Add(new ExtractedWall("SY-WL-E01", "W1", "external", new(0, 0), new(30, 0), extT, 10, true, "W1", 1, "syn"));
        ext.Walls.Add(new ExtractedWall("SY-WL-E02", "W1", "external", new(30, 0), new(30, 22), extT, 10, true, "W1", 1, "syn"));
        ext.Walls.Add(new ExtractedWall("SY-WL-E03", "W1", "external", new(30, 22), new(0, 22), extT, 10, true, "W1", 1, "syn"));
        ext.Walls.Add(new ExtractedWall("SY-WL-E04", "W1", "external", new(0, 22), new(0, 0), extT, 10, true, "W1", 1, "syn"));
        // 2 interior partitions creating 3 rooms
        ext.Walls.Add(new ExtractedWall("SY-WL-I01", "W2", "internal", new(12, 0), new(12, 22), intT, 10, false, "W2", 1, "syn"));
        ext.Walls.Add(new ExtractedWall("SY-WL-I02", "W2", "internal", new(12, 11), new(30, 11), intT, 10, false, "W2", 1, "syn"));

        // 7 columns: 4 exterior corners + 2 exterior T-junctions + 1 isolated central pier
        ext.Columns.Add(new ExtractedColumn("SY-COL-01", "C1", new(0, 0), extT, extT, 10, 1, "syn"));
        ext.Columns.Add(new ExtractedColumn("SY-COL-02", "C1", new(30, 0), extT, extT, 10, 1, "syn"));
        ext.Columns.Add(new ExtractedColumn("SY-COL-03", "C1", new(30, 22), extT, extT, 10, 1, "syn"));
        ext.Columns.Add(new ExtractedColumn("SY-COL-04", "C1", new(0, 22), extT, extT, 10, 1, "syn"));
        ext.Columns.Add(new ExtractedColumn("SY-COL-05", "C1", new(12, 0), extT, extT, 10, 1, "syn"));
        ext.Columns.Add(new ExtractedColumn("SY-COL-06", "C1", new(12, 22), extT, extT, 10, 1, "syn"));
        ext.Columns.Add(new ExtractedColumn("SY-COL-07", "C1", new(30, 11), extT, extT, 10, 1, "syn"));

        // 4 blue-glazing exterior windows
        ext.Openings.Add(new ExtractedOpening("SY-WN-01", "WIN1", "window", "W1", "SY-WL-E01", new(6, 0), 48, 48, 48, 96, null, 1, "syn"));
        ext.Openings.Add(new ExtractedOpening("SY-WN-02", "WIN1", "window", "W2", "SY-WL-E01", new(21, 0), 60, 48, 48, 96, null, 1, "syn"));
        ext.Openings.Add(new ExtractedOpening("SY-WN-03", "WIN1", "window", "W3", "SY-WL-E02", new(30, 5.5), 42, 48, 48, 96, null, 1, "syn"));
        ext.Openings.Add(new ExtractedOpening("SY-WN-04", "WIN1", "window", "W4", "SY-WL-E03", new(21, 22), 54, 48, 48, 96, null, 1, "syn"));

        // 2 doors with swing arcs
        ext.Openings.Add(new ExtractedOpening("SY-DR-01", "D1", "door", "D1", "SY-WL-E03", new(6, 22), 36, 84, 0, 84, "inward", 1, "syn"));
        ext.Openings.Add(new ExtractedOpening("SY-DR-02", "D2", "door", "D2", "SY-WL-I01", new(12, 6), 32, 84, 0, 84, "inward", 1, "syn"));

        return ext;
    }

    public static (RgbImage Image, PlanTransform Transform) Render(FloorExtraction plan, SyntheticStyleVariant v, double padFt = 3.0)
    {
        double ppf = v.PixelsPerFoot;
        double minX = plan.Walls.Min(w => Math.Min(w.StartFt.X, w.EndFt.X)) - padFt;
        double minY = plan.Walls.Min(w => Math.Min(w.StartFt.Y, w.EndFt.Y)) - padFt;
        double maxX = plan.Walls.Max(w => Math.Max(w.StartFt.X, w.EndFt.X)) + padFt;
        double maxY = plan.Walls.Max(w => Math.Max(w.StartFt.Y, w.EndFt.Y)) + padFt;

        int imgW = (int)Math.Ceiling((maxX - minX) * ppf);
        int imgH = (int)Math.Ceiling((maxY - minY) * ppf);
        var tf = new PlanTransform(ppf, new Point2D(-minX * ppf, -minY * ppf), new ImageBoundsPx(imgW, imgH));

        var rgb = new byte[imgW * imgH * 3];
        Array.Fill(rgb, (byte)255);

        void FillRect(int x0, int y0, int x1, int y1, byte r, byte g, byte b)
        {
            x0 = Math.Clamp(x0, 0, imgW - 1); x1 = Math.Clamp(x1, 0, imgW - 1);
            y0 = Math.Clamp(y0, 0, imgH - 1); y1 = Math.Clamp(y1, 0, imgH - 1);
            for (int y = y0; y <= y1; y++)
            {
                int row = y * imgW * 3;
                for (int x = x0; x <= x1; x++)
                {
                    int i = row + x * 3;
                    rgb[i] = r; rgb[i + 1] = g; rgb[i + 2] = b;
                }
            }
        }

        // Draw walls as solid gray poché bands
        byte gVal = v.WallGrayLum;
        foreach (var wl in plan.Walls)
        {
            var s = tf.WorldToImage(wl.StartFt.X, wl.StartFt.Y);
            var e = tf.WorldToImage(wl.EndFt.X, wl.EndFt.Y);
            int halfT = Math.Max(2, (int)Math.Round((wl.ThicknessIn / 12.0) * ppf * 0.5));
            int x0 = (int)Math.Round(Math.Min(s.X, e.X));
            int x1 = (int)Math.Round(Math.Max(s.X, e.X));
            int y0 = (int)Math.Round(Math.Min(s.Y, e.Y));
            int y1 = (int)Math.Round(Math.Max(s.Y, e.Y));
            bool isH = (y1 - y0) <= (x1 - x0);
            if (isH) FillRect(x0 - halfT, y0 - halfT, x1 + halfT, y1 + halfT, gVal, gVal, gVal);
            else FillRect(x0 - halfT, y0 - halfT, x1 + halfT, y1 + halfT, gVal, gVal, gVal);
        }

        // Draw openings: clear gap + blue glazing (windows) or door leaf + swing arc (doors)
        foreach (var op in plan.Openings)
        {
            var host = plan.Walls.FirstOrDefault(w => w.BfId == op.HostWallBfId);
            bool isH = host is null || Math.Abs(host.EndFt.Y - host.StartFt.Y) <= Math.Abs(host.EndFt.X - host.StartFt.X);
            var c = tf.WorldToImage(op.CenterFt.X, op.CenterFt.Y);
            int halfSpan = Math.Max(6, (int)Math.Round((op.WidthIn / 12.0) * ppf * 0.5));
            int halfT = Math.Max(4, (int)Math.Round(((host?.ThicknessIn ?? 12.0) / 12.0) * ppf * 0.5) + 1);
            int cx = (int)Math.Round(c.X), cy = (int)Math.Round(c.Y);

            if (isH) FillRect(cx - halfSpan, cy - halfT, cx + halfSpan, cy + halfT, 255, 255, 255);
            else FillRect(cx - halfT, cy - halfSpan, cx + halfT, cy + halfSpan, 255, 255, 255);

            if (op.Kind == "window")
            {
                if (isH) FillRect(cx - halfSpan, cy - 3, cx + halfSpan, cy + 3, 155, 175, 235);
                else FillRect(cx - 3, cy - halfSpan, cx + 3, cy + halfSpan, 155, 175, 235);
            }
            else if (op.Kind == "door")
            {
                // Crisp black door leaf + quarter-circle swing arc inside room
                int r = Math.Max(18, halfSpan * 2);
                int hx = isH ? cx - halfSpan : cx - halfT;
                int hy = isH ? cy - halfT : cy - halfSpan;
                for (int k = 0; k <= r; k++)
                {
                    int lx = isH ? hx : hx - k;
                    int ly = isH ? hy - k : hy;
                    FillRect(lx, ly, lx + 1, ly + 1, 20, 20, 20);
                }
                for (int deg = 0; deg <= 90; deg += 2)
                {
                    double rad = deg * Math.PI / 180.0;
                    int ax = isH ? hx + (int)Math.Round(r * Math.Cos(rad)) : hx - (int)Math.Round(r * Math.Sin(rad));
                    int ay = isH ? hy - (int)Math.Round(r * Math.Sin(rad)) : hy + (int)Math.Round(r * Math.Cos(rad));
                    FillRect(ax, ay, ax + 1, ay + 1, 20, 20, 20);
                }
            }
        }

        // Apply subtle deterministic luminance noise when requested (tests noise robustness)
        if (v.NoiseAmplitude > 0)
        {
            var rng = new Random(v.Seed);
            for (int i = 0; i < rgb.Length; i += 3)
            {
                int d = rng.Next(-v.NoiseAmplitude, v.NoiseAmplitude + 1);
                rgb[i] = (byte)Math.Clamp(rgb[i] + d, 0, 255);
                rgb[i + 1] = (byte)Math.Clamp(rgb[i + 1] + d, 0, 255);
                rgb[i + 2] = (byte)Math.Clamp(rgb[i + 2] + d, 0, 255);
            }
        }

        return (new RgbImage(imgW, imgH, rgb), tf);
    }

    public static List<SyntheticBenchmarkCaseResult> RunSuite(IReadOnlyList<SyntheticStyleVariant>? variants = null)
    {
        var list = variants ?? DefaultVariants;
        var results = new List<SyntheticBenchmarkCaseResult>();
        foreach (var v in list)
        {
            var plan = BuildCanonicalPlan(v);
            var (img, tf) = Render(plan, v);
            var detected = DeterministicPlanDetector.Detect(img, tf, plan.FloorName);
            var report = DeterministicPlanDetector.CompareAgainstFixture(detected, plan);

            var failures = new List<string>();
            if (report.Walls.Matched < report.Walls.ExpectedCount)
                failures.Add($"walls {report.Walls.Matched}/{report.Walls.ExpectedCount}");
            if (report.Walls.Extra > 1)
                failures.Add($"extraWalls={report.Walls.Extra}");
            if (report.Columns.Matched < report.Columns.ExpectedCount - 1)
                failures.Add($"columns {report.Columns.Matched}/{report.Columns.ExpectedCount}");
            if (report.Windows.Matched < report.Windows.ExpectedCount || report.Windows.Extra > 0)
                failures.Add($"windows {report.Windows.Matched}/{report.Windows.ExpectedCount} extra={report.Windows.Extra}");
            if (report.Doors.Matched < report.Doors.ExpectedCount)
                failures.Add($"doors {report.Doors.Matched}/{report.Doors.ExpectedCount}");

            results.Add(new SyntheticBenchmarkCaseResult(v.Name, img.Width, img.Height, report, failures.Count == 0, failures));
        }
        return results;
    }
}
