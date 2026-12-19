using System.Text.Json.Nodes;
using Beamforge.Core.Models;

namespace Beamforge.Core.AI;

/// <summary>
/// Deterministic structural layout rules applied across DWG, PDF, and image extractions:
/// - Places a default column at every wall intersection where 2 to 3 walls meet (2 &lt;= degree &lt;= 3),
///   spanning from the current floor level to the next floor level (heightFt = floorHeightFt).
/// - Connects walls with columns at junctions and ensures columns span floor-to-floor.
/// </summary>
public static class StructuralLayoutRules
{
    private const double MinWallLengthFt = 1.0;
    private const double ClusterToleranceFt = 0.65;
    private const double TJunctionToleranceFt = 0.45;
    private const double ExistingColumnSnapFt = 1.0;

    public static void ApplyWallIntersectionColumns(
        FloorExtraction extraction,
        double floorHeightFt,
        JsonObject? resolvedDefaults = null)
    {
        if (extraction.Walls.Count == 0)
            return;

        var defaultColWidthIn = resolvedDefaults?["structure"]?["columnWidthIn"]?.GetValue<double>() ?? 9.0;
        var defaultColDepthIn = resolvedDefaults?["structure"]?["columnDepthIn"]?.GetValue<double>() ?? 12.0;

        // If exterior walls have a unified thickness, make columns squarish matching the exterior wall width!
        var extWidths = extraction.Walls
            .Where(w => string.Equals(w.Kind, "external", StringComparison.OrdinalIgnoreCase) && w.ThicknessIn > 0)
            .Select(w => w.ThicknessIn)
            .OrderBy(x => x)
            .ToList();
        if (extWidths.Count > 0)
        {
            double extW = extWidths[extWidths.Count / 2];
            defaultColWidthIn = extW;
            defaultColDepthIn = extW;
        }

        // Normalize existing columns so every column is square matching exterior wall width and spans floor-to-floor
        for (int i = 0; i < extraction.Columns.Count; i++)
        {
            var c = extraction.Columns[i];
            extraction.Columns[i] = c with
            {
                WidthIn = defaultColWidthIn,
                DepthIn = defaultColDepthIn,
                HeightFt = floorHeightFt
            };
        }

        var intersections = FindWallIntersections(extraction.Walls);
        int nextIndex = extraction.Columns.Count + 1;
        var existingIds = extraction.Columns.Select(c => c.BfId).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var node in intersections)
        {
            // Rule: minimum 2 walls and maximum 3 walls meeting at an intersection point
            if (node.WallIds.Count < 2 || node.WallIds.Count > 3)
                continue;

            var alreadyCovered = extraction.Columns.Any(c =>
                GeometryValidator.Distance(c.CenterFt, node.Point) <= ExistingColumnSnapFt);
            if (alreadyCovered)
                continue;

            string bfId;
            do
            {
                bfId = $"COL-{nextIndex:00}";
                nextIndex++;
            } while (!existingIds.Add(bfId));

            var wallList = string.Join("+", node.WallIds.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
            extraction.Columns.Add(new ExtractedColumn(
                bfId,
                "COL",
                new Point2D(Math.Round(node.Point.X, 3), Math.Round(node.Point.Y, 3)),
                defaultColWidthIn,
                defaultColDepthIn,
                floorHeightFt,
                0.95,
                $"Auto-column at {node.WallIds.Count}-wall intersection ({wallList}), spanning floor-to-floor ({floorHeightFt:0.##} ft)"));
        }
    }

    /// <summary>
    /// Trims wall endpoints flush to the face of square intersection columns so exterior/interior walls
    /// stop cleanly at column faces and never cross or overhang corners.
    /// </summary>
    public static void TrimWallsToColumnFaces(FloorExtraction extraction)
    {
        if (extraction.Walls.Count == 0 || extraction.Columns.Count == 0)
            return;

        for (int i = 0; i < extraction.Walls.Count; i++)
        {
            var w = extraction.Walls[i];
            double dx = w.EndFt.X - w.StartFt.X;
            double dy = w.EndFt.Y - w.StartFt.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1.5) continue;

            double ux = dx / len, uy = dy / len;
            double startTrim = 0.0;
            double endTrim = 0.0;

            foreach (var col in extraction.Columns)
            {
                double halfColFt = Math.Max(0.25, (Math.Max(col.WidthIn, col.DepthIn) / 12.0) * 0.5);
                double ds = GeometryValidator.Distance(w.StartFt, col.CenterFt);
                double de = GeometryValidator.Distance(w.EndFt, col.CenterFt);

                if (ds <= halfColFt + 0.6)
                {
                    // Project column center onto wall axis and trim past column center to its inner face
                    double proj = (col.CenterFt.X - w.StartFt.X) * ux + (col.CenterFt.Y - w.StartFt.Y) * uy;
                    double targetTrim = proj + halfColFt;
                    if (targetTrim > startTrim && targetTrim < len * 0.4)
                        startTrim = targetTrim;
                }
                if (de <= halfColFt + 0.6)
                {
                    double proj = (w.EndFt.X - col.CenterFt.X) * ux + (w.EndFt.Y - col.CenterFt.Y) * uy;
                    double targetTrim = proj + halfColFt;
                    if (targetTrim > endTrim && targetTrim < len * 0.4)
                        endTrim = targetTrim;
                }
            }

            if (startTrim > 0.01 || endTrim > 0.01)
            {
                double remaining = len - startTrim - endTrim;
                if (remaining >= 0.75)
                {
                    var newStart = new Point2D(Math.Round(w.StartFt.X + startTrim * ux, 3), Math.Round(w.StartFt.Y + startTrim * uy, 3));
                    var newEnd = new Point2D(Math.Round(w.EndFt.X - endTrim * ux, 3), Math.Round(w.EndFt.Y - endTrim * uy, 3));
                    extraction.Walls[i] = w with { StartFt = newStart, EndFt = newEnd };
                }
            }
        }
    }

    public static List<WallIntersection> FindWallIntersections(IReadOnlyList<ExtractedWall> walls)
    {
        var rawTouches = new List<(Point2D Point, string WallId)>();

        for (int i = 0; i < walls.Count; i++)
        {
            var w = walls[i];
            if (GeometryValidator.Distance(w.StartFt, w.EndFt) < MinWallLengthFt)
                continue;

            rawTouches.Add((w.StartFt, w.BfId));
            rawTouches.Add((w.EndFt, w.BfId));

            // Detect T-junctions where wall i's endpoint lands on the interior of wall j,
            // and crossing intersections between wall i and wall j.
            for (int j = i + 1; j < walls.Count; j++)
            {
                var w2 = walls[j];
                if (GeometryValidator.Distance(w2.StartFt, w2.EndFt) < MinWallLengthFt)
                    continue;

                if (TrySegmentIntersection(w.StartFt, w.EndFt, w2.StartFt, w2.EndFt, out var cross))
                {
                    rawTouches.Add((cross, w.BfId));
                    rawTouches.Add((cross, w2.BfId));
                }

                CheckEndpointOnWallInterior(w.StartFt, w.BfId, w2, rawTouches);
                CheckEndpointOnWallInterior(w.EndFt, w.BfId, w2, rawTouches);
                CheckEndpointOnWallInterior(w2.StartFt, w2.BfId, w, rawTouches);
                CheckEndpointOnWallInterior(w2.EndFt, w2.BfId, w, rawTouches);
            }
        }

        // Cluster nearby touch points into single intersection vertices
        var clusters = new List<ClusterBuilder>();
        foreach (var (pt, wallId) in rawTouches)
        {
            ClusterBuilder? match = null;
            double bestDist = ClusterToleranceFt;
            foreach (var c in clusters)
            {
                var d = GeometryValidator.Distance(pt, c.Centroid);
                if (d <= bestDist)
                {
                    bestDist = d;
                    match = c;
                }
            }

            if (match is null)
            {
                match = new ClusterBuilder(pt);
                clusters.Add(match);
            }
            match.Add(pt, wallId);
        }

        return clusters
            .Select(c => new WallIntersection(c.Centroid, c.WallIds.ToList()))
            .ToList();
    }

    private static void CheckEndpointOnWallInterior(
        Point2D endpoint,
        string sourceWallId,
        ExtractedWall targetWall,
        List<(Point2D Point, string WallId)> rawTouches)
    {
        var targetLen = GeometryValidator.Distance(targetWall.StartFt, targetWall.EndFt);
        if (targetLen < MinWallLengthFt) return;
        var dist = GeometryValidator.PointToSegmentDistance(endpoint, targetWall.StartFt, targetWall.EndFt, out var t);
        var distFromEnd = Math.Min(t, 1.0 - t) * targetLen;
        if (dist <= TJunctionToleranceFt && distFromEnd > 0.15)
        {
            var proj = new Point2D(
                targetWall.StartFt.X + t * (targetWall.EndFt.X - targetWall.StartFt.X),
                targetWall.StartFt.Y + t * (targetWall.EndFt.Y - targetWall.StartFt.Y));
            rawTouches.Add((proj, sourceWallId));
            rawTouches.Add((proj, targetWall.BfId));
        }
    }

    private static bool TrySegmentIntersection(Point2D a1, Point2D a2, Point2D b1, Point2D b2, out Point2D intersection)
    {
        intersection = new Point2D(0, 0);
        double dx1 = a2.X - a1.X, dy1 = a2.Y - a1.Y;
        double dx2 = b2.X - b1.X, dy2 = b2.Y - b1.Y;
        double len1 = Math.Sqrt(dx1 * dx1 + dy1 * dy1);
        double len2 = Math.Sqrt(dx2 * dx2 + dy2 * dy2);
        if (len1 < MinWallLengthFt || len2 < MinWallLengthFt)
            return false;

        double denom = dx1 * dy2 - dy1 * dx2;
        if (Math.Abs(denom) < 1e-6)
            return false;

        double t = ((b1.X - a1.X) * dy2 - (b1.Y - a1.Y) * dx2) / denom;
        double u = ((b1.X - a1.X) * dy1 - (b1.Y - a1.Y) * dx1) / denom;
        double tolT = 0.25 / len1;
        double tolU = 0.25 / len2;
        if (t >= -tolT && t <= 1.0 + tolT && u >= -tolU && u <= 1.0 + tolU)
        {
            intersection = new Point2D(a1.X + Math.Clamp(t, 0, 1) * dx1, a1.Y + Math.Clamp(t, 0, 1) * dy1);
            return true;
        }
        return false;
    }

    private sealed class ClusterBuilder(Point2D seed)
    {
        private double _sumX;
        private double _sumY;
        private int _count;
        public Point2D Centroid { get; private set; } = seed;
        public HashSet<string> WallIds { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void Add(Point2D pt, string wallId)
        {
            if (WallIds.Add(wallId))
            {
                _sumX += pt.X;
                _sumY += pt.Y;
                _count++;
                Centroid = new Point2D(_sumX / _count, _sumY / _count);
            }
        }
    }
}

public sealed record WallIntersection(Point2D Point, List<string> WallIds);
