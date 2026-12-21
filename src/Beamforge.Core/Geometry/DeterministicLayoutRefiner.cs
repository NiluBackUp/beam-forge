namespace Beamforge.Core.Geometry;

public sealed record LayoutRoomRect(
    string RoomId,
    string RoomName,
    double MinXFt,
    double MinYFt,
    double MaxXFt,
    double MaxYFt,
    List<string> AdjacentRoomIds);

public sealed record LayoutDoorOpening(
    string DoorId,
    string RoomId,
    double CenterXFt,
    double CenterYFt,
    double SwingRadiusFt);

public sealed record FurniturePlacementRequest(
    string ItemId,
    string RoomId,
    string Category,
    double WidthFt,
    double DepthFt,
    bool RequiresWallBack,
    bool IsRequired,
    double MinClearanceFt = 1.0);

public sealed record PlacedFurnitureItem(
    string ItemId,
    string RoomId,
    string Category,
    double CenterXFt,
    double CenterYFt,
    double WidthFt,
    double DepthFt,
    bool WallAligned,
    int LegalSpotsBeforePlacement);

public sealed record LayoutValidationMetrics(
    int PlannedCount,
    int VerifiedPlacedCount,
    int UnplacedCount,
    double OverlapRate,
    double CirculationMinWidthFt,
    double CirculationReachableRatio,
    double SpaceEfficiency,
    List<string> RequiredFurnitureMissing,
    List<string> UnreachableRoomIds,
    List<string> Warnings);

public sealed record RefinedFurnitureLayoutResult(
    List<PlacedFurnitureItem> Placed,
    List<string> UnplacedItemIds,
    LayoutValidationMetrics Metrics);

/// <summary>
/// Deterministic, greedy, dependency-ordered Phase 2 furniture refiner and layout validator.
/// Inspired by arXiv 2509.00543 (Text-to-Layout) &amp; PolyLayout principles —
/// ZERO LLM-generated code; strictly typed geometric constraints:
///   1. Place items with fewest legal spots first (most constrained first), recounting after each placement.
///   2. Prefer wall-seeking alignment when RequiresWallBack is true.
///   3. Enforce inside-room containment, >= 1.0 ft clearance envelopes, door-swing clearance, and zero overlap.
///   4. Compute overlap rate, circulation reachability (BFS), min circulation width, and space efficiency.
/// </summary>
public static class DeterministicLayoutRefiner
{
    public static RefinedFurnitureLayoutResult RefineAndValidate(
        IReadOnlyList<LayoutRoomRect> rooms,
        IReadOnlyList<LayoutDoorOpening> doors,
        IReadOnlyList<FurniturePlacementRequest> requests,
        double gridStepFt = 0.5)
    {
        var roomMap = rooms.ToDictionary(r => r.RoomId, StringComparer.OrdinalIgnoreCase);
        var doorsByRoom = doors.GroupBy(d => d.RoomId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var placed = new List<PlacedFurnitureItem>();
        var unplaced = new List<string>();
        var warnings = new List<string>();
        var remaining = requests.ToList();
        double step = Math.Max(0.25, Math.Min(1.0, gridStepFt));

        // Dependency-ordered greedy loop: always place the item with fewest legal spots first.
        while (remaining.Count > 0)
        {
            FurniturePlacementRequest? bestReq = null;
            List<(double Cx, double Cy, double W, double D, bool WallAligned, double Score)>? bestCandidates = null;
            int minLegal = int.MaxValue;

            foreach (var req in remaining)
            {
                if (!roomMap.TryGetValue(req.RoomId, out var room))
                {
                    bestReq = req;
                    bestCandidates = [];
                    minLegal = 0;
                    break;
                }

                var cands = EnumerateLegalCandidates(room, doorsByRoom.GetValueOrDefault(req.RoomId), placed, req, step);
                if (cands.Count < minLegal)
                {
                    minLegal = cands.Count;
                    bestReq = req;
                    bestCandidates = cands;
                }
            }

            if (bestReq is null) break;
            remaining.Remove(bestReq);

            if (bestCandidates is null || bestCandidates.Count == 0)
            {
                unplaced.Add(bestReq.ItemId);
                warnings.Add($"Unplaced '{bestReq.ItemId}' in room '{bestReq.RoomId}': 0 legal non-overlapping spots with clearance.");
                continue;
            }

            var chosen = bestCandidates.OrderByDescending(c => c.Score).First();
            placed.Add(new PlacedFurnitureItem(
                bestReq.ItemId, bestReq.RoomId, bestReq.Category,
                Math.Round(chosen.Cx, 2), Math.Round(chosen.Cy, 2),
                chosen.W, chosen.D, chosen.WallAligned, bestCandidates.Count));
        }

        // Compute validation metrics
        int overlapPairs = 0;
        int totalPairs = 0;
        for (int i = 0; i < placed.Count; i++)
        {
            for (int j = i + 1; j < placed.Count; j++)
            {
                if (!placed[i].RoomId.Equals(placed[j].RoomId, StringComparison.OrdinalIgnoreCase)) continue;
                totalPairs++;
                if (RectsOverlap(
                    placed[i].CenterXFt, placed[i].CenterYFt, placed[i].WidthFt, placed[i].DepthFt,
                    placed[j].CenterXFt, placed[j].CenterYFt, placed[j].WidthFt, placed[j].DepthFt,
                    pad: 0.0))
                {
                    overlapPairs++;
                }
            }
        }
        double overlapRate = totalPairs == 0 ? 0.0 : Math.Round((double)overlapPairs / totalPairs, 4);

        // Required furniture check
        var placedIds = placed.Select(p => p.ItemId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var reqMissing = requests.Where(r => r.IsRequired && !placedIds.Contains(r.ItemId))
            .Select(r => $"{r.RoomId}:{r.ItemId}").ToList();

        // Space efficiency (furniture area / total room area)
        double totalRoomArea = rooms.Sum(r => Math.Max(0.0, (r.MaxXFt - r.MinXFt) * (r.MaxYFt - r.MinYFt)));
        double totalFurnArea = placed.Sum(p => p.WidthFt * p.DepthFt);
        double spaceEff = totalRoomArea > 0.0 ? Math.Round(totalFurnArea / totalRoomArea, 4) : 0.0;

        // Circulation connectivity BFS from first room
        var unreachable = new List<string>();
        double reachRatio = 1.0;
        if (rooms.Count > 0)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var q = new Queue<string>();
            visited.Add(rooms[0].RoomId);
            q.Enqueue(rooms[0].RoomId);
            while (q.Count > 0)
            {
                var curId = q.Dequeue();
                if (!roomMap.TryGetValue(curId, out var cur)) continue;
                foreach (var adj in cur.AdjacentRoomIds ?? [])
                {
                    if (roomMap.ContainsKey(adj) && visited.Add(adj))
                        q.Enqueue(adj);
                }
            }
            foreach (var r in rooms)
                if (!visited.Contains(r.RoomId))
                    unreachable.Add(r.RoomId);
            reachRatio = Math.Round((double)visited.Count / rooms.Count, 4);
        }

        double minCircFt = ComputeMinClearanceEstimate(rooms, placed);
        if (minCircFt < 2.5 && placed.Count > 0)
            warnings.Add($"Tight circulation width estimate: {minCircFt:F2} ft (< 2.50 ft).");

        var metrics = new LayoutValidationMetrics(
            PlannedCount: requests.Count,
            VerifiedPlacedCount: placed.Count,
            UnplacedCount: unplaced.Count,
            OverlapRate: overlapRate,
            CirculationMinWidthFt: minCircFt,
            CirculationReachableRatio: reachRatio,
            SpaceEfficiency: spaceEff,
            RequiredFurnitureMissing: reqMissing,
            UnreachableRoomIds: unreachable,
            Warnings: warnings);

        return new RefinedFurnitureLayoutResult(placed, unplaced, metrics);
    }

    private static List<(double Cx, double Cy, double W, double D, bool WallAligned, double Score)> EnumerateLegalCandidates(
        LayoutRoomRect room,
        List<LayoutDoorOpening>? doors,
        List<PlacedFurnitureItem> alreadyPlaced,
        FurniturePlacementRequest req,
        double step)
    {
        var results = new List<(double, double, double, double, bool, double)>();
        var roomPlaced = alreadyPlaced.Where(p => p.RoomId.Equals(room.RoomId, StringComparison.OrdinalIgnoreCase)).ToList();
        var orientations = Math.Abs(req.WidthFt - req.DepthFt) < 0.05
            ? new[] { (req.WidthFt, req.DepthFt) }
            : new[] { (req.WidthFt, req.DepthFt), (req.DepthFt, req.WidthFt) };

        double pad = Math.Max(0.25, req.MinClearanceFt);
        double wallTol = 0.6;

        foreach (var (w, d) in orientations)
        {
            double xStart = room.MinXFt + w * 0.5 + 0.15;
            double xEnd = room.MaxXFt - w * 0.5 - 0.15;
            double yStart = room.MinYFt + d * 0.5 + 0.15;
            double yEnd = room.MaxYFt - d * 0.5 - 0.15;
            if (xStart > xEnd || yStart > yEnd) continue;

            for (double y = yStart; y <= yEnd + 1e-6; y += step)
            {
                for (double x = xStart; x <= xEnd + 1e-6; x += step)
                {
                    // Door-swing clearance check
                    if (doors is not null && doors.Any(dr =>
                        RectsOverlap(x, y, w, d, dr.CenterXFt, dr.CenterYFt, dr.SwingRadiusFt * 2.0, dr.SwingRadiusFt * 2.0, pad: 0.0)))
                        continue;

                    // Overlap + clearance check vs already placed items in same room
                    if (roomPlaced.Any(p => RectsOverlap(x, y, w, d, p.CenterXFt, p.CenterYFt, p.WidthFt, p.DepthFt, pad)))
                        continue;

                    double distWall = Math.Min(
                        Math.Min(Math.Abs((x - w * 0.5) - room.MinXFt), Math.Abs(room.MaxXFt - (x + w * 0.5))),
                        Math.Min(Math.Abs((y - d * 0.5) - room.MinYFt), Math.Abs(room.MaxYFt - (y + d * 0.5))));
                    bool aligned = distWall <= wallTol;
                    if (req.RequiresWallBack && !aligned) continue;

                    double score = (aligned ? 10.0 : 0.0) - distWall;
                    results.Add((x, y, w, d, aligned, score));
                }
            }
        }
        return results;
    }

    private static bool RectsOverlap(double ax, double ay, double aw, double ad, double bx, double by, double bw, double bd, double pad) =>
        Math.Abs(ax - bx) < (aw + bw) * 0.5 + pad &&
        Math.Abs(ay - by) < (ad + bd) * 0.5 + pad;

    private static double ComputeMinClearanceEstimate(IReadOnlyList<LayoutRoomRect> rooms, List<PlacedFurnitureItem> placed)
    {
        if (placed.Count == 0) return 3.0;
        double minGap = double.MaxValue;
        var roomMap = rooms.ToDictionary(r => r.RoomId, StringComparer.OrdinalIgnoreCase);
        foreach (var p in placed)
        {
            if (!roomMap.TryGetValue(p.RoomId, out var r)) continue;
            double gapX = Math.Max((p.CenterXFt - p.WidthFt * 0.5) - r.MinXFt, r.MaxXFt - (p.CenterXFt + p.WidthFt * 0.5));
            double gapY = Math.Max((p.CenterYFt - p.DepthFt * 0.5) - r.MinYFt, r.MaxYFt - (p.CenterYFt + p.DepthFt * 0.5));
            minGap = Math.Min(minGap, Math.Max(gapX, gapY));
        }
        return minGap == double.MaxValue ? 3.0 : Math.Round(minGap, 2);
    }
}
