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

        // Normalize existing columns so every column connects floor-to-floor (level to next level)
        for (int i = 0; i < extraction.Columns.Count; i++)
        {
            var c = extraction.Columns[i];
            if (Math.Abs(c.HeightFt - floorHeightFt) > 1e-3 || c.HeightFt <= 0)
            {
                extraction.Columns[i] = c with { HeightFt = floorHeightFt };
            }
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
