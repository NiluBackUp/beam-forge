using Beamforge.Core.AI;
using Beamforge.Core.Models;

namespace Beamforge.Core.Cad;

/// <summary>
/// Detects enclosed interior rooms from solid walls using a fast 2D occupancy grid flood-fill
/// and ensures every enclosed room has at least one door for interior/exterior movement.
/// </summary>
public static class RoomTopologyAnalyzer
{
    public sealed record RoomDetectionResult(int RoomsAdded, int DoorsAdded);

    public static RoomDetectionResult DetectRoomsAndEnsureDoors(
        FloorExtraction extraction,
        IReadOnlyList<CadTextEntity>? normalizedTexts = null,
        double floorHeightFt = 10.0)
    {
        if (extraction.Walls.Count < 3)
            return new RoomDetectionResult(0, 0);

        double minX = extraction.Walls.Min(w => Math.Min(w.StartFt.X, w.EndFt.X));
        double maxX = extraction.Walls.Max(w => Math.Max(w.StartFt.X, w.EndFt.X));
        double minY = extraction.Walls.Min(w => Math.Min(w.StartFt.Y, w.EndFt.Y));
        double maxY = extraction.Walls.Max(w => Math.Max(w.StartFt.Y, w.EndFt.Y));

        double spanW = Math.Max(1.0, maxX - minX);
        double spanH = Math.Max(1.0, maxY - minY);
        double cellFt = Math.Clamp(Math.Max(spanW, spanH) / 220.0, 0.25, 0.5);
        const int padCells = 3;

        int gridW = Math.Clamp((int)Math.Ceiling(spanW / cellFt) + padCells * 2, 16, 320);
        int gridH = Math.Clamp((int)Math.Ceiling(spanH / cellFt) + padCells * 2, 16, 320);
        double originX = minX - padCells * cellFt;
        double originY = minY - padCells * cellFt;

        // 0 = unvisited, -1 = solid wall, -2 = exterior, >= 1 = room ID
        var grid = new int[gridW * gridH];

        int ToGx(double x) => Math.Clamp((int)Math.Floor((x - originX) / cellFt), 0, gridW - 1);
        int ToGy(double y) => Math.Clamp((int)Math.Floor((y - originY) / cellFt), 0, gridH - 1);
        double ToWx(int gx) => originX + (gx + 0.5) * cellFt;
        double ToWy(int gy) => originY + (gy + 0.5) * cellFt;

        // Rasterize every solid wall as a sealed barrier (dilated to half wall thickness or ~0.75 cell)
        foreach (var wall in extraction.Walls)
        {
            double halfThickFt = Math.Max((wall.ThicknessIn / 12.0) * 0.5, cellFt * 0.65);
            int rx0 = Math.Max(0, ToGx(Math.Min(wall.StartFt.X, wall.EndFt.X) - halfThickFt));
            int rx1 = Math.Min(gridW - 1, ToGx(Math.Max(wall.StartFt.X, wall.EndFt.X) + halfThickFt));
            int ry0 = Math.Max(0, ToGy(Math.Min(wall.StartFt.Y, wall.EndFt.Y) - halfThickFt));
            int ry1 = Math.Min(gridH - 1, ToGy(Math.Max(wall.StartFt.Y, wall.EndFt.Y) + halfThickFt));

            for (int gy = ry0; gy <= ry1; gy++)
            {
                double wy = ToWy(gy);
                int row = gy * gridW;
                for (int gx = rx0; gx <= rx1; gx++)
                {
                    double wx = ToWx(gx);
                    if (GeometryValidator.PointToSegmentDistance(new Point2D(wx, wy), wall.StartFt, wall.EndFt, out _) <= halfThickFt)
                    {
                        grid[row + gx] = -1;
                    }
                }
            }
        }

        // Flood-fill exterior from grid boundary
        var queue = new Queue<int>();
        void EnqueueExterior(int gx, int gy)
        {
            int idx = gy * gridW + gx;
            if (grid[idx] == 0)
            {
                grid[idx] = -2;
                queue.Enqueue(idx);
            }
        }

        for (int gx = 0; gx < gridW; gx++)
        {
            EnqueueExterior(gx, 0);
            EnqueueExterior(gx, gridH - 1);
        }
        for (int gy = 0; gy < gridH; gy++)
        {
            EnqueueExterior(0, gy);
            EnqueueExterior(gridW - 1, gy);
        }

        ReadOnlySpan<int> dx4 = [1, -1, 0, 0];
        ReadOnlySpan<int> dy4 = [0, 0, 1, -1];
        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            int cx = cur % gridW;
            int cy = cur / gridW;
            for (int d = 0; d < 4; d++)
            {
                int nx = cx + dx4[d];
                int ny = cy + dy4[d];
                if ((uint)nx < (uint)gridW && (uint)ny < (uint)gridH)
                {
                    int nIdx = ny * gridW + nx;
                    if (grid[nIdx] == 0)
                    {
                        grid[nIdx] = -2;
                        queue.Enqueue(nIdx);
                    }
                }
            }
        }

        // Precompute cell distance to any wall (-1) for pole-of-inaccessibility interior label placement
        var wallDist = ComputeManhattanWallDistance(grid, gridW, gridH);

        // Extract connected interior room components
        var detectedRooms = new List<RoomComponent>();
        int compId = 1;
        for (int gy = 1; gy < gridH - 1; gy++)
        {
            for (int gx = 1; gx < gridW - 1; gx++)
            {
                int startIdx = gy * gridW + gx;
                if (grid[startIdx] != 0) continue;

                var cells = new List<int>();
                grid[startIdx] = compId;
                queue.Enqueue(startIdx);

                int cMinX = gx, cMaxX = gx, cMinY = gy, cMaxY = gy;
                int bestCell = startIdx;
                int bestDist = wallDist[startIdx];

                while (queue.Count > 0)
                {
                    int cur = queue.Dequeue();
                    cells.Add(cur);
                    int x = cur % gridW;
                    int y = cur / gridW;
                    if (x < cMinX) cMinX = x;
                    if (x > cMaxX) cMaxX = x;
                    if (y < cMinY) cMinY = y;
                    if (y > cMaxY) cMaxY = y;
                    if (wallDist[cur] > bestDist)
                    {
                        bestDist = wallDist[cur];
                        bestCell = cur;
                    }

                    for (int d = 0; d < 4; d++)
                    {
                        int nx = x + dx4[d];
                        int ny = y + dy4[d];
                        if ((uint)nx < (uint)gridW && (uint)ny < (uint)gridH)
                        {
                            int nIdx = ny * gridW + nx;
                            if (grid[nIdx] == 0)
                            {
                                grid[nIdx] = compId;
                                queue.Enqueue(nIdx);
                            }
                        }
                    }
                }

                double areaSqFt = cells.Count * cellFt * cellFt;
                double roomW = (cMaxX - cMinX + 1) * cellFt;
                double roomH = (cMaxY - cMinY + 1) * cellFt;
                if (areaSqFt >= 16.0 && Math.Min(roomW, roomH) >= 2.5)
                {
                    var center = new Point2D(Math.Round(ToWx(bestCell % gridW), 3), Math.Round(ToWy(bestCell / gridW), 3));
                    var poly = BuildRoomPolygon(grid, gridW, gridH, compId, cMinX, cMaxX, cMinY, cMaxY, originX, originY, cellFt);
                    detectedRooms.Add(new RoomComponent(compId, cells, cMinX, cMaxX, cMinY, cMaxY, areaSqFt, center, poly));
                }
                else
                {
                    // Tiny sliver or cavity — treat as wall mass for door-connectivity checks
                    foreach (var idx in cells) grid[idx] = -3;
                }
                compId++;
            }
        }

        // Order rooms deterministically top-to-bottom, left-to-right
        detectedRooms = detectedRooms
            .OrderBy(r => Math.Round(r.CenterFt.Y / 4.0))
            .ThenBy(r => r.CenterFt.X)
            .ToList();

        var existingTexts = normalizedTexts ?? [];
        var usedRoomNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rooms = new List<ExtractedRoom>(detectedRooms.Count);
        var roomIdByComp = new Dictionary<int, string>();

        for (int i = 0; i < detectedRooms.Count; i++)
        {
            var comp = detectedRooms[i];
            string bfId = $"RM-{i + 1:00}";
            roomIdByComp[comp.CompId] = bfId;

            string? cadLabel = MatchRoomText(comp, existingTexts, grid, gridW, gridH, originX, originY, cellFt);
            string name = !string.IsNullOrWhiteSpace(cadLabel) ? cadLabel : $"Room {i + 1:00}";
            if (!usedRoomNames.Add(name))
            {
                int suffix = 2;
                while (!usedRoomNames.Add($"{name} {suffix}")) suffix++;
                name = $"{name} {suffix}";
            }

            string roomType = InferRoomType(name);
            rooms.Add(new ExtractedRoom(
                bfId,
                "ROOM",
                name,
                roomType,
                comp.PolygonFt,
                comp.CenterFt,
                Math.Max(8.0, floorHeightFt - 1.0),
                0.92,
                $"Enclosed space bounded by solid walls (~{Math.Round(comp.AreaSqFt)} sq ft)"));
        }

        extraction.Rooms = rooms;

        // Ensure every enclosed room has at least one door for interior/exterior movement
        int doorsAdded = EnsureEveryRoomHasDoor(extraction, detectedRooms, grid, gridW, gridH, originX, originY, cellFt);
        return new RoomDetectionResult(rooms.Count, doorsAdded);
    }

    private static int EnsureEveryRoomHasDoor(
        FloorExtraction extraction,
        List<RoomComponent> rooms,
        int[] grid,
        int gridW,
        int gridH,
        double originX,
        double originY,
        double cellFt)
    {
        if (rooms.Count == 0 || extraction.Walls.Count == 0)
            return 0;

        int nextDoorNum = extraction.Openings
            .Where(o => o.Kind.Equals("door", StringComparison.OrdinalIgnoreCase))
            .Count() + 1;
        var existingIds = extraction.Openings.Select(o => o.BfId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int added = 0;

        foreach (var room in rooms)
        {
            if (RoomHasDoor(room, extraction, grid, gridW, gridH, originX, originY, cellFt))
                continue;

            var candidate = FindBestDoorPlacement(room, extraction.Walls, extraction.Openings, grid, gridW, gridH, originX, originY, cellFt);
            if (candidate is null)
                continue;

            string bfId;
            do
            {
                bfId = $"DR-{nextDoorNum:00}";
                nextDoorNum++;
            } while (!existingIds.Add(bfId));

            var isExt = string.Equals(candidate.Wall.Kind, "external", StringComparison.OrdinalIgnoreCase) && !candidate.IsSharedWithAnotherRoom;
            var code = isExt ? "D1" : "D2";
            var widthIn = isExt ? 36.0 : 30.0;
            extraction.Openings.Add(new ExtractedOpening(
                bfId,
                code,
                "door",
                $"D{nextDoorNum - 1:00}",
                candidate.Wall.BfId,
                candidate.PointFt,
                widthIn,
                84.0,
                0.0,
                84.0,
                "inward",
                0.86,
                candidate.IsSharedWithAnotherRoom
                    ? $"Added interior transition door so enclosed room has access ({candidate.Wall.BfId})"
                    : $"Added exterior access door so enclosed room is not trapped ({candidate.Wall.BfId})"));
            added++;
        }

        return added;
    }

    private static bool RoomHasDoor(
        RoomComponent room,
        FloorExtraction extraction,
        int[] grid,
        int gridW,
        int gridH,
        double originX,
        double originY,
        double cellFt)
    {
        var wallsById = extraction.Walls
            .GroupBy(w => w.BfId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var op in extraction.Openings)
        {
            if (!op.Kind.Equals("door", StringComparison.OrdinalIgnoreCase))
                continue;

            double probeOffset = 0.75;
            if (wallsById.TryGetValue(op.HostWallBfId, out var host))
            {
                double halfThick = Math.Max(0.45, (host.ThicknessIn / 12.0) * 0.5);
                probeOffset = halfThick + cellFt * 1.1;

                double dx = host.EndFt.X - host.StartFt.X;
                double dy = host.EndFt.Y - host.StartFt.Y;
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len > 1e-6)
                {
                    double nx = -dy / len;
                    double ny = dx / len;
                    if (CellBelongsToRoom(op.CenterFt.X + nx * probeOffset, op.CenterFt.Y + ny * probeOffset, room.CompId, grid, gridW, gridH, originX, originY, cellFt) ||
                        CellBelongsToRoom(op.CenterFt.X - nx * probeOffset, op.CenterFt.Y - ny * probeOffset, room.CompId, grid, gridW, gridH, originX, originY, cellFt))
                    {
                        return true;
                    }
                }
            }

            // Fallback radial check around the door center
            for (int a = 0; a < 8; a++)
            {
                double ang = a * Math.PI / 4.0;
                if (CellBelongsToRoom(op.CenterFt.X + Math.Cos(ang) * probeOffset, op.CenterFt.Y + Math.Sin(ang) * probeOffset, room.CompId, grid, gridW, gridH, originX, originY, cellFt))
                    return true;
            }
        }
        return false;
    }

    private static DoorCandidate? FindBestDoorPlacement(
        RoomComponent room,
        IReadOnlyList<ExtractedWall> walls,
        IReadOnlyList<ExtractedOpening> openings,
        int[] grid,
        int gridW,
        int gridH,
        double originX,
        double originY,
        double cellFt)
    {
        DoorCandidate? best = null;

        foreach (var wall in walls)
        {
            double dx = wall.EndFt.X - wall.StartFt.X;
            double dy = wall.EndFt.Y - wall.StartFt.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 3.6) continue;

            double ux = dx / len, uy = dy / len;
            double nx = -uy, ny = ux;
            double probeOffset = Math.Max(0.45, (wall.ThicknessIn / 12.0) * 0.5) + cellFt * 1.1;

            // Sample along the wall strictly away from corners (>= 1.6 ft from endpoints)
            int steps = Math.Max(3, (int)Math.Floor((len - 3.2) / 0.5) + 1);
            double runStart = -1;
            double bestSpanLen = 0;
            double bestSpanMidS = 0;
            bool bestSpanShared = false;

            void FlushRun(double sStart, double sEnd, bool isShared)
            {
                double span = sEnd - sStart;
                if (span > bestSpanLen)
                {
                    bestSpanLen = span;
                    bestSpanMidS = (sStart + sEnd) * 0.5;
                    bestSpanShared = isShared;
                }
            }

            bool runShared = false;
            double prevS = 0;
            for (int k = 0; k < steps; k++)
            {
                double s = 1.6 + (len - 3.2) * k / Math.Max(1, steps - 1);
                double px = wall.StartFt.X + s * ux;
                double py = wall.StartFt.Y + s * uy;
                var pt = new Point2D(px, py);

                int cPos = SampleCell(px + nx * probeOffset, py + ny * probeOffset, grid, gridW, gridH, originX, originY, cellFt);
                int cNeg = SampleCell(px - nx * probeOffset, py - ny * probeOffset, grid, gridW, gridH, originX, originY, cellFt);

                bool touchesRoom = cPos == room.CompId || cNeg == room.CompId;
                int other = cPos == room.CompId ? cNeg : cPos;
                bool isShared = other > 0 && other != room.CompId;
                bool blockedByOpening = openings.Any(o => GeometryValidator.Distance(o.CenterFt, pt) < 2.5);

                if (touchesRoom && !blockedByOpening && (isShared || other == -2))
                {
                    if (runStart < 0 || runShared != isShared)
                    {
                        if (runStart >= 0) FlushRun(runStart, prevS, runShared);
                        runStart = s;
                        runShared = isShared;
                    }
                    prevS = s;
                }
                else if (runStart >= 0)
                {
                    FlushRun(runStart, prevS, runShared);
                    runStart = -1;
                }
            }
            if (runStart >= 0) FlushRun(runStart, prevS, runShared);

            if (bestSpanLen >= 0.5 || (len >= 3.8 && bestSpanMidS >= 1.6))
            {
                double score = (bestSpanShared ? 100.0 : 0.0) + bestSpanLen;
                if (best is null || score > best.Score)
                {
                    var center = new Point2D(
                        Math.Round(wall.StartFt.X + bestSpanMidS * ux, 3),
                        Math.Round(wall.StartFt.Y + bestSpanMidS * uy, 3));
                    best = new DoorCandidate(wall, center, bestSpanShared, score);
                }
            }
        }

        return best;
    }

    private static List<Point2D> BuildRoomPolygon(
        int[] grid,
        int gridW,
        int gridH,
        int compId,
        int cMinX,
        int cMaxX,
        int cMinY,
        int cMaxY,
        double originX,
        double originY,
        double cellFt)
    {
        // Use clean bounding box if the room fills >= 85% of its bbox (typical rectangular room);
        // otherwise sample a simplified orthogonal envelope polygon.
        int count = 0;
        for (int gy = cMinY; gy <= cMaxY; gy++)
        {
            int row = gy * gridW;
            for (int gx = cMinX; gx <= cMaxX; gx++)
            {
                if (grid[row + gx] == compId) count++;
            }
        }
        int bboxCount = Math.Max(1, (cMaxX - cMinX + 1) * (cMaxY - cMinY + 1));
        double x0 = Math.Round(originX + cMinX * cellFt, 3);
        double x1 = Math.Round(originX + (cMaxX + 1) * cellFt, 3);
        double y0 = Math.Round(originY + cMinY * cellFt, 3);
        double y1 = Math.Round(originY + (cMaxY + 1) * cellFt, 3);

        if ((double)count / bboxCount >= 0.85)
        {
            return [new Point2D(x0, y0), new Point2D(x1, y0), new Point2D(x1, y1), new Point2D(x0, y1)];
        }

        // For non-rectangular (L-shaped) rooms, trace left & right edges row-by-row and simplify collinear points
        var leftPts = new List<Point2D>();
        var rightPts = new List<Point2D>();
        for (int gy = cMinY; gy <= cMaxY; gy++)
        {
            int row = gy * gridW;
            int minRx = -1, maxRx = -1;
            for (int gx = cMinX; gx <= cMaxX; gx++)
            {
                if (grid[row + gx] == compId)
                {
                    if (minRx < 0) minRx = gx;
                    maxRx = gx;
                }
            }
            if (minRx < 0) continue;
            double wy = Math.Round(originY + (gy + 0.5) * cellFt, 3);
            leftPts.Add(new Point2D(Math.Round(originX + minRx * cellFt, 3), wy));
            rightPts.Add(new Point2D(Math.Round(originX + (maxRx + 1) * cellFt, 3), wy));
        }

        var poly = new List<Point2D>(rightPts.Count + leftPts.Count);
        poly.AddRange(rightPts);
        for (int i = leftPts.Count - 1; i >= 0; i--) poly.Add(leftPts[i]);
        return SimplifyCollinear(poly);
    }

    private static List<Point2D> SimplifyCollinear(List<Point2D> pts)
    {
        if (pts.Count <= 4) return pts;
        var outPts = new List<Point2D>(pts.Count);
        for (int i = 0; i < pts.Count; i++)
        {
            var prev = pts[(i - 1 + pts.Count) % pts.Count];
            var cur = pts[i];
            var next = pts[(i + 1) % pts.Count];
            double cross = Math.Abs((cur.X - prev.X) * (next.Y - cur.Y) - (cur.Y - prev.Y) * (next.X - cur.X));
            if (cross > 0.05) outPts.Add(cur);
        }
        return outPts.Count >= 3 ? outPts : pts;
    }

    private static int[] ComputeManhattanWallDistance(int[] grid, int w, int h)
    {
        int inf = w + h;
        var dist = new int[w * h];
        for (int i = 0; i < dist.Length; i++)
            dist[i] = grid[i] == -1 ? 0 : inf;

        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                int i = row + x;
                if (dist[i] == 0) continue;
                if (x > 0) dist[i] = Math.Min(dist[i], dist[i - 1] + 1);
                if (y > 0) dist[i] = Math.Min(dist[i], dist[i - w] + 1);
            }
        }
        for (int y = h - 1; y >= 0; y--)
        {
            int row = y * w;
            for (int x = w - 1; x >= 0; x--)
            {
                int i = row + x;
                if (dist[i] == 0) continue;
                if (x + 1 < w) dist[i] = Math.Min(dist[i], dist[i + 1] + 1);
                if (y + 1 < h) dist[i] = Math.Min(dist[i], dist[i + w] + 1);
            }
        }
        return dist;
    }

    private static string? MatchRoomText(
        RoomComponent comp,
        IReadOnlyList<CadTextEntity> texts,
        int[] grid,
        int gridW,
        int gridH,
        double originX,
        double originY,
        double cellFt)
    {
        foreach (var t in texts)
        {
            var cleaned = t.Text.Trim();
            if (cleaned.Length < 3 || cleaned.Length > 32) continue;
            if (!cleaned.Any(char.IsLetter)) continue;
            // Skip dimension/code-like strings
            if (cleaned.Contains('\'') || cleaned.Contains('"') || cleaned.StartsWith("D-", StringComparison.OrdinalIgnoreCase) || cleaned.StartsWith("W-", StringComparison.OrdinalIgnoreCase))
                continue;
            if (CellBelongsToRoom(t.PositionFt.X, t.PositionFt.Y, comp.CompId, grid, gridW, gridH, originX, originY, cellFt))
                return cleaned;
        }
        return null;
    }

    private static string InferRoomType(string name)
    {
        var up = name.ToUpperInvariant();
        if (up.Contains("BED")) return "bedroom";
        if (up.Contains("BATH") || up.Contains("WC") || up.Contains("TOILET") || up.Contains("SHOWER")) return "bathroom";
        if (up.Contains("KITCH")) return "kitchen";
        if (up.Contains("LIVING") || up.Contains("LOUNGE") || up.Contains("HALL")) return "living";
        if (up.Contains("DIN")) return "dining";
        if (up.Contains("GARAG")) return "garage";
        if (up.Contains("STAIR")) return "stair";
        if (up.Contains("STORE") || up.Contains("CLOSET")) return "storage";
        return "room";
    }

    private static int SampleCell(double wx, double wy, int[] grid, int gridW, int gridH, double originX, double originY, double cellFt)
    {
        int gx = (int)Math.Floor((wx - originX) / cellFt);
        int gy = (int)Math.Floor((wy - originY) / cellFt);
        if ((uint)gx >= (uint)gridW || (uint)gy >= (uint)gridH) return -2;
        return grid[gy * gridW + gx];
    }

    private static bool CellBelongsToRoom(double wx, double wy, int compId, int[] grid, int gridW, int gridH, double originX, double originY, double cellFt) =>
        SampleCell(wx, wy, grid, gridW, gridH, originX, originY, cellFt) == compId;

    private sealed record RoomComponent(
        int CompId,
        List<int> Cells,
        int MinX,
        int MaxX,
        int MinY,
        int MaxY,
        double AreaSqFt,
        Point2D CenterFt,
        List<Point2D> PolygonFt);

    private sealed record DoorCandidate(
        ExtractedWall Wall,
        Point2D PointFt,
        bool IsSharedWithAnotherRoom,
        double Score);
}
