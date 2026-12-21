using System.Text.Json;
using System.Text.Json.Nodes;
using Beamforge.Core.Models;

namespace Beamforge.Core.Geometry;

/// <summary>
/// Generalized Phase 2 Architecture &amp; Envelope Synthesizer:
///   - Detects enclosed rooms from floor walls + matches OCR room labels (never hardcoded to any single file)
///   - Synthesizes room elements (RM-XX) + interior furniture/fixtures/appliances safely clear of doors &amp; stairs
///   - Emits sunken living/wet zone stepped S1 floor slabs (-550 mm / -5") + non-overlapping cutouts
///   - Emits top-floor overhangs/footPrint roofs + lower exposed L-wing roofs &amp; deck/stair railings
/// </summary>
public static class ArchitecturePhase2Synthesizer
{
    public sealed record DetectedRoomBox(
        string Id,
        string Name,
        string RoomKind, // "living" | "kitchen" | "dining" | "bedroom" | "bath" | "utility" | "corridor"
        double MinX,
        double MinY,
        double MaxX,
        double MaxY,
        double CenterX,
        double CenterY,
        double AreaSqFt);

    public sealed record Phase2SynthesisResult(
        List<ElementRecord> AddedElements,
        List<List<Point2D>> SteppedSlabCutoutsFt,
        List<DetectedRoomBox> Rooms,
        double? SunkenLivingOffsetIn,
        string Summary);

    private sealed record Seg2D(double X1, double Y1, double X2, double Y2, bool IsExt, string Id);

    public static Phase2SynthesisResult Synthesize(
        string projectId,
        FloorRecord floor,
        IReadOnlyList<ElementRecord> baseElements,
        IReadOnlyList<OcrToken>? ocrTokens = null,
        IReadOnlyList<Point2D>? upperFloorPolyFt = null,
        bool isTopFloor = false,
        double? sunkenLivingOffsetIn = null)
    {
        var added = new List<ElementRecord>();
        var cutouts = new List<List<Point2D>>();
        var floorPrefix = DerivePrefix(baseElements, floor.Name);
        bool isUpper = floor.LevelElevationFt > 0.1;

        var walls = ExtractWallSegments(baseElements);
        var extWalls = walls.Where(w => w.IsExt).ToList();
        var stairs = ExtractBoxes(baseElements, "stair", padFt: 0.45);
        var doors = ExtractPoints(baseElements, "door");
        var windows = ExtractPoints(baseElements, "window");

        // 1. Auto-detect enclosed rooms via interior flood-fill cell decomposition over walls
        var rooms = DetectRoomsFromWalls(walls, ocrTokens ?? [], stairs, floor.Name);

        // If OCR explicitly notes a sunken Living room (-550 / -500) and none was passed, detect it here too
        double? effSunkenLivingIn = sunkenLivingOffsetIn;
        if (!isUpper && effSunkenLivingIn is null && ocrTokens is not null)
        {
            var hasLiving = ocrTokens.Any(t => t.Text.Contains("Living", StringComparison.OrdinalIgnoreCase));
            var has550 = ocrTokens.Any(t => t.Text.Contains("-550", StringComparison.OrdinalIgnoreCase) || t.Text.Contains("550", StringComparison.OrdinalIgnoreCase));
            if (hasLiving && has550)
                effSunkenLivingIn = -Math.Round(550.0 / 25.4, 2); // -21.65 in
        }

        // 2. Emit RM-XX Room elements + check for sunken zones (Living -550mm on GF, Bath -5" stepped slabs)
        int rmIdx = 1, furIdx = 1, fixIdx = 1, slbIdx = 1, railIdx = 1;
        var existingIds = baseElements.Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string NextId(string tag, ref int counter)
        {
            string cand;
            do { cand = $"{floorPrefix}-P2-{tag}-{counter++:00}"; } while (existingIds.Contains(cand));
            existingIds.Add(cand);
            return cand;
        }

        foreach (var rm in rooms)
        {
            // Skip placing a Room tag directly inside stairwell opening
            if (stairs.Any(sb => rm.CenterX >= sb.MinX && rm.CenterX <= sb.MaxX && rm.CenterY >= sb.MinY && rm.CenterY <= sb.MaxY))
                continue;

            var rmId = NextId("RM", ref rmIdx);
            added.Add(new ElementRecord
            {
                Id = rmId,
                ProjectId = projectId,
                FloorId = floor.Id,
                BfCode = "RM",
                Category = "room",
                FamilyName = "Room",
                TypeName = "Room",
                GeometryJson = JsonSerializer.Serialize(new
                {
                    centerFt = new { x = Math.Round(rm.CenterX, 3), y = Math.Round(rm.CenterY, 3) },
                    boundsFt = new { minX = rm.MinX, minY = rm.MinY, maxX = rm.MaxX, maxY = rm.MaxY },
                    roomKind = rm.RoomKind,
                    phase = 2
                }),
                ParametersJson = JsonSerializer.Serialize(new
                {
                    name = rm.Name,
                    areaSqFt = Math.Round(rm.AreaSqFt, 1),
                    phase = 2
                }),
                Status = "planned"
            });

            // Sunken floor slabs (generalized: Living Rm when elevation delta detected on GF; Bath/WC optional -5")
            double? stepOffIn = null;
            if (!isUpper && rm.RoomKind == "living" && effSunkenLivingIn.HasValue && Math.Abs(effSunkenLivingIn.Value) > 1.0)
                stepOffIn = effSunkenLivingIn.Value;
            else if (rm.RoomKind == "bath" && rm.AreaSqFt >= 20.0 && rm.AreaSqFt <= 160.0)
                stepOffIn = -5.0;

            if (stepOffIn.HasValue)
            {
                double x0 = Math.Round(rm.MinX + 0.15, 3), y0 = Math.Round(rm.MinY + 0.15, 3);
                double x1 = Math.Round(rm.MaxX - 0.15, 3), y1 = Math.Round(rm.MaxY - 0.15, 3);
                if (x1 - x0 >= 3.0 && y1 - y0 >= 3.0)
                {
                    var poly = new List<Point2D> { new(x0, y0), new(x1, y0), new(x1, y1), new(x0, y1) };
                    cutouts.Add(poly);
                    added.Add(new ElementRecord
                    {
                        Id = NextId("SLB-STEP", ref slbIdx),
                        ProjectId = projectId,
                        FloorId = floor.Id,
                        BfCode = "S1",
                        Category = "slab",
                        FamilyName = "Floor",
                        TypeName = "S1",
                        GeometryJson = JsonSerializer.Serialize(new
                        {
                            polygonFt = poly.Select(p => new { x = p.X, y = p.Y }),
                            kind = "interior_stepped",
                            roomName = rm.Name,
                            phase = 2
                        }),
                        ParametersJson = JsonSerializer.Serialize(new
                        {
                            thicknessIn = 5.0,
                            elevationOffsetIn = Math.Round(stepOffIn.Value, 2),
                            elevationOffsetFt = Math.Round(stepOffIn.Value / 12.0, 4),
                            roomName = rm.Name,
                            phase = 2
                        }),
                        Status = "planned"
                    });
                }
            }

            // 3. Synthesize clear-checked furniture/fixtures matched to RoomKind & Sample/US-Imperial Families
            double rw = rm.MaxX - rm.MinX, rh = rm.MaxY - rm.MinY;
            bool SafePt(double px, double py, double clearDoorFt = 2.4, double clearWallFt = 1.6)
            {
                if (px < rm.MinX + clearWallFt || px > rm.MaxX - clearWallFt || py < rm.MinY + clearWallFt || py > rm.MaxY - clearWallFt)
                    return false;
                if (doors.Any(d => Hypot(d.X - px, d.Y - py) < clearDoorFt)) return false;
                if (stairs.Any(sb => px >= sb.MinX - 0.8 && px <= sb.MaxX + 0.8 && py >= sb.MinY - 0.8 && py <= sb.MaxY + 0.8))
                    return false;
                return true;
            }

            void AddFurn(string cat, string bfCode, string famName, string typName, double px, double py, double rotDeg = 0.0)
            {
                if (!SafePt(px, py)) return;
                string fid = cat == "fixture" ? NextId("FIX", ref fixIdx) : NextId("FUR", ref furIdx);
                added.Add(new ElementRecord
                {
                    Id = fid,
                    ProjectId = projectId,
                    FloorId = floor.Id,
                    BfCode = bfCode,
                    Category = cat,
                    FamilyName = famName,
                    TypeName = typName,
                    GeometryJson = JsonSerializer.Serialize(new
                    {
                        centerFt = new { x = Math.Round(px, 3), y = Math.Round(py, 3) },
                        rotationDeg = rotDeg,
                        roomName = rm.Name,
                        roomKind = rm.RoomKind,
                        phase = 2
                    }),
                    ParametersJson = JsonSerializer.Serialize(new { roomName = rm.Name, phase = 2 }),
                    Status = "planned"
                });
            }

            if (rm.RoomKind == "living" && rw >= 8.0 && rh >= 8.0)
            {
                AddFurn("furniture", "FUR-SOFA", "Sofa-Corbu", "72\"", rm.CenterX, rm.CenterY + rh * 0.12, 0.0);
                AddFurn("furniture", "FUR-TBL", "Table-Coffee", "36\" x 48\"", rm.CenterX, rm.CenterY - rh * 0.12, 0.0);
                AddFurn("furniture", "FUR-TV", "Credenza", "60\" x 20\"", rm.CenterX, rm.MinY + 2.0, 0.0);
            }
            else if (rm.RoomKind is "kitchen" or "dining" && rw >= 8.0 && rh >= 7.0)
            {
                AddFurn("furniture", "FUR-DIN", "Table-Dining Round w Chairs", "48\" Diameter", rm.CenterX + rw * 0.12, rm.CenterY, 0.0);
                AddFurn("fixture", "FIX-SINK", "Sink Kitchen-Single", "30\" x 21\"", rm.MinX + 2.0, rm.CenterY, 90.0);
                AddFurn("fixture", "FIX-COOK", "Range-Gas", "30\"", rm.MinX + 2.0, rm.MinY + 2.2, 90.0);
                AddFurn("fixture", "FIX-FRG", "Refrigerator", "36\" x 30\"", rm.MinX + 2.0, rm.MaxY - 2.2, 90.0);
            }
            else if (rm.RoomKind == "bedroom" && rw >= 8.0 && rh >= 8.0)
            {
                AddFurn("furniture", "FUR-BED", "Bed-Box", "Queen", rm.CenterX, rm.CenterY, 0.0);
                AddFurn("furniture", "FUR-CHAIR", "Chair-Corbu", "Chair", rm.MinX + 2.0, rm.MaxY - 2.0, 0.0);
            }
            else if (rm.RoomKind == "bath" && rw >= 4.0 && rh >= 4.0)
            {
                AddFurn("fixture", "FIX-WC", "Toilet-Commercial-Wall-3D", "Private", rm.MinX + 1.8, rm.MinY + 1.8, 0.0);
                AddFurn("fixture", "FIX-LAV", "Sink Vanity-Round", "19\" x 19\"", rm.MaxX - 1.8, rm.MinY + 1.8, 0.0);
                if (Math.Max(rw, rh) >= 6.5)
                    AddFurn("fixture", "FIX-TUB", "Bathtub-Free Standing-3D", "60\" x 32\"", rm.CenterX, rm.MaxY - 1.9, 0.0);
            }
            else if (rm.RoomKind == "utility" && rw >= 4.5 && rh >= 4.5)
            {
                AddFurn("fixture", "FIX-WSH", "Washer", "27\" x 27\"", rm.CenterX, rm.MinY + 1.8, 0.0);
            }
        }

        // 4. Phase 2 Roof & Guardrails
        var floorExtPts = extWalls.SelectMany(w => new[] { (w.X1, w.Y1), (w.X2, w.Y2) }).ToList();
        if (isTopFloor && floorExtPts.Count >= 4)
        {
            double ex0 = floorExtPts.Min(p => p.Item1) - 1.25;
            double ey0 = floorExtPts.Min(p => p.Item2) - 1.25;
            double ex1 = floorExtPts.Max(p => p.Item1) + 1.25;
            double ey1 = floorExtPts.Max(p => p.Item2) + 1.25;
            var roofPoly = new[]
            {
                new { x = Math.Round(ex0, 3), y = Math.Round(ey0, 3) },
                new { x = Math.Round(ex1, 3), y = Math.Round(ey0, 3) },
                new { x = Math.Round(ex1, 3), y = Math.Round(ey1, 3) },
                new { x = Math.Round(ex0, 3), y = Math.Round(ey1, 3) },
            };
            added.Add(new ElementRecord
            {
                Id = $"{floorPrefix}-P2-ROOF-01",
                ProjectId = projectId,
                FloorId = floor.Id,
                BfCode = "R1",
                Category = "roof",
                FamilyName = "Basic Roof",
                TypeName = "R1-6IN",
                GeometryJson = JsonSerializer.Serialize(new { polygonFt = roofPoly, slopePct = 2.0, atTopLevel = true, phase = 2 }),
                ParametersJson = JsonSerializer.Serialize(new { thicknessIn = 6.0, slopePct = 2.0, overhangFt = 1.25, phase = 2 }),
                Status = "planned"
            });
        }
        else if (!isUpper && upperFloorPolyFt is { Count: >= 3 } && floorExtPts.Count >= 4)
        {
            // Exposed single-story L-wing roof over any lower wing extending >= 6 ft beyond upper floor polygon (N/S/E/W)
            double ux0 = upperFloorPolyFt.Min(p => p.X), ux1 = upperFloorPolyFt.Max(p => p.X);
            double uy0 = upperFloorPolyFt.Min(p => p.Y), uy1 = upperFloorPolyFt.Max(p => p.Y);
            var wingCandidates = new (string Tag, Func<(double X, double Y), bool> Pred, double? FixedX0, double? FixedY0, double? FixedX1, double? FixedY1)[]
            {
                ("N", p => p.Item2 > uy1 + 2.0, null, uy1 - 0.35, null, null),
                ("S", p => p.Item2 < uy0 - 2.0, null, null, null, uy0 + 0.35),
                ("E", p => p.Item1 > ux1 + 2.0, ux1 - 0.35, null, null, null),
                ("W", p => p.Item1 < ux0 - 2.0, null, null, ux0 + 0.35, null),
            };
            int wingSeq = 1;
            foreach (var wc in wingCandidates)
            {
                var wpts = floorExtPts.Where(wc.Pred).ToList();
                if (wpts.Count < 2) continue;
                double wx0 = wc.FixedX0 ?? (wpts.Min(p => p.Item1) - 1.0);
                double wy0 = wc.FixedY0 ?? (wpts.Min(p => p.Item2) - 1.0);
                double wx1 = wc.FixedX1 ?? (wpts.Max(p => p.Item1) + 1.0);
                double wy1 = wc.FixedY1 ?? (wpts.Max(p => p.Item2) + 1.0);
                if (wx1 - wx0 < 6.0 || wy1 - wy0 < 6.0) continue;
                var wingRoof = new[]
                {
                    new { x = Math.Round(wx0, 3), y = Math.Round(wy0, 3) },
                    new { x = Math.Round(wx1, 3), y = Math.Round(wy0, 3) },
                    new { x = Math.Round(wx1, 3), y = Math.Round(wy1, 3) },
                    new { x = Math.Round(wx0, 3), y = Math.Round(wy1, 3) },
                };
                added.Add(new ElementRecord
                {
                    Id = $"{floorPrefix}-P2-ROOF-WING-{wingSeq++:00}",
                    ProjectId = projectId,
                    FloorId = floor.Id,
                    BfCode = "R1",
                    Category = "roof",
                    FamilyName = "Basic Roof",
                    TypeName = "R1-6IN",
                    GeometryJson = JsonSerializer.Serialize(new { polygonFt = wingRoof, slopePct = 2.0, atTopLevel = true, phase = 2 }),
                    ParametersJson = JsonSerializer.Serialize(new { thicknessIn = 6.0, slopePct = 2.0, overhangFt = 1.0, phase = 2 }),
                    Status = "planned"
                });
            }
        }

        // Upper-floor stairwell anti-fall guardrail along open stair void
        if (isUpper)
        {
            foreach (var sb in stairs)
            {
                if (sb.MaxX - sb.MinX < 1.5 || sb.MaxY - sb.MinY < 2.0) continue;
                var railPts = new[]
                {
                    new { x = Math.Round(sb.MinX, 3), y = Math.Round(sb.MinY, 3) },
                    new { x = Math.Round(sb.MinX, 3), y = Math.Round(sb.MaxY, 3) },
                    new { x = Math.Round(sb.MaxX, 3), y = Math.Round(sb.MaxY, 3) },
                };
                added.Add(new ElementRecord
                {
                    Id = NextId("RAIL", ref railIdx),
                    ProjectId = projectId,
                    FloorId = floor.Id,
                    BfCode = "RL1",
                    Category = "railing",
                    FamilyName = "Railing",
                    TypeName = "Guardrail - Rectangular",
                    GeometryJson = JsonSerializer.Serialize(new { pathFt = railPts, closedLoop = false, phase = 2 }),
                    ParametersJson = JsonSerializer.Serialize(new { heightIn = 42.0, phase = 2 }),
                    Status = "planned"
                });
            }
        }

        var summary = $"Phase 2 synthesis for '{floor.Name}': rooms={added.Count(e => e.Category == "room")}, furniture={added.Count(e => e.Category == "furniture")}, fixtures={added.Count(e => e.Category == "fixture")}, sunkenSlabs={cutouts.Count}, roofs={added.Count(e => e.Category == "roof")}, railings={added.Count(e => e.Category == "railing")}";
        return new Phase2SynthesisResult(added, cutouts, rooms, effSunkenLivingIn, summary);
    }

    private static List<DetectedRoomBox> DetectRoomsFromWalls(
        List<Seg2D> walls,
        IReadOnlyList<OcrToken> tokens,
        List<(string Id, double MinX, double MinY, double MaxX, double MaxY)> stairs,
        string floorName)
    {
        var outRooms = new List<DetectedRoomBox>();
        if (walls.Count < 3) return outRooms;

        double minX = walls.Min(w => Math.Min(w.X1, w.X2));
        double maxX = walls.Max(w => Math.Max(w.X1, w.X2));
        double minY = walls.Min(w => Math.Min(w.Y1, w.Y2));
        double maxY = walls.Max(w => Math.Max(w.Y1, w.Y2));
        if (maxX - minX < 6.0 || maxY - minY < 6.0) return outRooms;

        // Build occupancy grid at 1.0 ft resolution for fast room partitioning
        int gx = Math.Clamp((int)Math.Ceiling(maxX - minX) + 2, 8, 120);
        int gy = Math.Clamp((int)Math.Ceiling(maxY - minY) + 2, 8, 120);
        double stepX = (maxX - minX) / gx;
        double stepY = (maxY - minY) / gy;
        var blocked = new bool[gx, gy];

        for (int ix = 0; ix < gx; ix++)
        {
            double px = minX + (ix + 0.5) * stepX;
            for (int iy = 0; iy < gy; iy++)
            {
                double py = minY + (iy + 0.5) * stepY;
                foreach (var w in walls)
                {
                    if (DistToSeg(px, py, w.X1, w.Y1, w.X2, w.Y2) <= 0.52)
                    {
                        blocked[ix, iy] = true;
                        break;
                    }
                }
            }
        }

        // Mark exterior border cells via flood fill from outer edge
        var visited = new bool[gx, gy];
        var q = new Queue<(int X, int Y)>();
        for (int ix = 0; ix < gx; ix++) { if (!blocked[ix, 0]) { visited[ix, 0] = true; q.Enqueue((ix, 0)); } if (!blocked[ix, gy - 1]) { visited[ix, gy - 1] = true; q.Enqueue((ix, gy - 1)); } }
        for (int iy = 0; iy < gy; iy++) { if (!blocked[0, iy]) { visited[0, iy] = true; q.Enqueue((0, iy)); } if (!blocked[gx - 1, iy]) { visited[gx - 1, iy] = true; q.Enqueue((gx - 1, iy)); } }
        while (q.Count > 0)
        {
            var (cx, cy) = q.Dequeue();
            foreach (var (nx, ny) in new[] { (cx + 1, cy), (cx - 1, cy), (cx, cy + 1), (cx, cy - 1) })
            {
                if (nx >= 0 && nx < gx && ny >= 0 && ny < gy && !visited[nx, ny] && !blocked[nx, ny])
                {
                    visited[nx, ny] = true;
                    q.Enqueue((nx, ny));
                }
            }
        }

        // Group connected enclosed cells into distinct rooms
        int rSeq = 1;
        var roomLabelToks = tokens.Where(t => IsLikelyRoomWord(t.Text)).ToList();
        for (int ix = 1; ix < gx - 1; ix++)
        {
            for (int iy = 1; iy < gy - 1; iy++)
            {
                if (visited[ix, iy] || blocked[ix, iy]) continue;
                var comp = new List<(int X, int Y)>();
                visited[ix, iy] = true;
                q.Enqueue((ix, iy));
                while (q.Count > 0)
                {
                    var (cx, cy) = q.Dequeue();
                    comp.Add((cx, cy));
                    foreach (var (nx, ny) in new[] { (cx + 1, cy), (cx - 1, cy), (cx, cy + 1), (cx, cy - 1) })
                    {
                        if (nx >= 0 && nx < gx && ny >= 0 && ny < gy && !visited[nx, ny] && !blocked[nx, ny])
                        {
                            visited[nx, ny] = true;
                            q.Enqueue((nx, ny));
                        }
                    }
                }
                double area = comp.Count * stepX * stepY;
                if (area < 16.0) continue; // Ignore tiny wall-cavity pockets

                double rMinX = minX + comp.Min(c => c.X) * stepX;
                double rMaxX = minX + (comp.Max(c => c.X) + 1) * stepX;
                double rMinY = minY + comp.Min(c => c.Y) * stepY;
                double rMaxY = minY + (comp.Max(c => c.Y) + 1) * stepY;
                double rCx = minX + (comp.Average(c => c.X) + 0.5) * stepX;
                double rCy = minY + (comp.Average(c => c.Y) + 0.5) * stepY;

                // Match nearest OCR room label inside or closest to this bounding box
                var matched = roomLabelToks
                    .Where(t => t.CenterFt.X >= rMinX - 1.5 && t.CenterFt.X <= rMaxX + 1.5 && t.CenterFt.Y >= rMinY - 1.5 && t.CenterFt.Y <= rMaxY + 1.5)
                    .OrderBy(t => Hypot(t.CenterFt.X - rCx, t.CenterFt.Y - rCy))
                    .FirstOrDefault();

                string name = matched?.Text.Trim() ?? InferRoomNameHeuristic(rSeq, area, floorName, stairs, rCx, rCy);
                string kind = ClassifyRoomKind(name, area, floorName);
                outRooms.Add(new DetectedRoomBox(
                    $"RM-{rSeq++:00}", name, kind,
                    Math.Round(rMinX, 2), Math.Round(rMinY, 2), Math.Round(rMaxX, 2), Math.Round(rMaxY, 2),
                    Math.Round(rCx, 2), Math.Round(rCy, 2), Math.Round(area, 1)));
            }
        }
        return outRooms;
    }

    private static bool IsLikelyRoomWord(string? txt)
    {
        if (string.IsNullOrWhiteSpace(txt)) return false;
        var l = txt.ToLowerInvariant();
        return l.Contains("living") || l.Contains("kitchen") || l.Contains("dining") || l.Contains("bed")
            || l.Contains("bath") || l.Contains("toilet") || l.Contains("wc") || l.Contains("laundry")
            || l.Contains("utility") || l.Contains("foyer") || l.Contains("porch") || l.Contains("closet")
            || l.Contains("study") || l.Contains("office") || l.Contains("garage");
    }

    private static string InferRoomNameHeuristic(int seq, double areaSqFt, string floorName, List<(string Id, double MinX, double MinY, double MaxX, double MaxY)> stairs, double cx, double cy)
    {
        bool upper = floorName.Contains("2", StringComparison.OrdinalIgnoreCase) || floorName.Contains("upper", StringComparison.OrdinalIgnoreCase);
        if (stairs.Any(sb => cx >= sb.MinX && cx <= sb.MaxX && cy >= sb.MinY && cy <= sb.MaxY))
            return "Stairwell";
        if (areaSqFt <= 65.0) return $"Bath {seq}";
        if (upper) return areaSqFt >= 130.0 ? $"Bedroom {seq}" : $"Closet {seq}";
        return areaSqFt >= 180.0 ? "Living / Dining" : $"Room {seq}";
    }

    private static string ClassifyRoomKind(string name, double areaSqFt, string floorName)
    {
        var l = (name ?? "").ToLowerInvariant();
        if (l.Contains("living") || l.Contains("lounge") || l.Contains("family")) return "living";
        if (l.Contains("kitchen") || l.Contains("dining")) return "kitchen";
        if (l.Contains("bath") || l.Contains("toilet") || l.Contains("wc") || l.Contains("powder")) return "bath";
        if (l.Contains("laundry") || l.Contains("utility")) return "utility";
        if (l.Contains("bed") || l.Contains("master") || l.Contains("guest")) return "bedroom";
        if (areaSqFt <= 65.0) return "bath";
        return floorName.Contains("2", StringComparison.OrdinalIgnoreCase) ? "bedroom" : "living";
    }

    private static string DerivePrefix(IReadOnlyList<ElementRecord> elems, string floorName)
    {
        foreach (var e in elems)
        {
            if (e.Id.Contains('-'))
            {
                var p = e.Id.Split('-', 2)[0].Trim().ToUpperInvariant();
                if (p.Length is >= 2 and <= 8) return p;
            }
        }
        var clean = new string(floorName.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
        return clean.Length > 0 ? clean[..Math.Min(6, clean.Length)] : "FLR";
    }

    private static List<Seg2D> ExtractWallSegments(IReadOnlyList<ElementRecord> elems)
    {
        var list = new List<Seg2D>();
        foreach (var e in elems)
        {
            if (!e.Category.Equals("wall", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var g = JsonNode.Parse(e.GeometryJson);
                var s = g?["startFt"]; var en = g?["endFt"];
                if (s is null || en is null) continue;
                bool ext = string.Equals(g?["kind"]?.GetValue<string>(), "external", StringComparison.OrdinalIgnoreCase) || e.BfCode.StartsWith("W1", StringComparison.OrdinalIgnoreCase);
                list.Add(new Seg2D(
                    s["x"]!.GetValue<double>(), s["y"]!.GetValue<double>(),
                    en["x"]!.GetValue<double>(), en["y"]!.GetValue<double>(), ext, e.Id));
            }
            catch { }
        }
        return list;
    }

    private static List<(string Id, double MinX, double MinY, double MaxX, double MaxY)> ExtractBoxes(IReadOnlyList<ElementRecord> elems, string category, double padFt)
    {
        var list = new List<(string, double, double, double, double)>();
        foreach (var e in elems)
        {
            if (!e.Category.Equals(category, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var g = JsonNode.Parse(e.GeometryJson);
                var s = g?["startFt"]; var en = g?["endFt"];
                if (s is null || en is null) continue;
                double x1 = s["x"]!.GetValue<double>(), y1 = s["y"]!.GetValue<double>();
                double x2 = en["x"]!.GetValue<double>(), y2 = en["y"]!.GetValue<double>();
                list.Add((e.Id, Math.Min(x1, x2) - padFt, Math.Min(y1, y2) - padFt, Math.Max(x1, x2) + padFt, Math.Max(y1, y2) + padFt));
            }
            catch { }
        }
        return list;
    }

    private static List<Point2D> ExtractPoints(IReadOnlyList<ElementRecord> elems, string category)
    {
        var list = new List<Point2D>();
        foreach (var e in elems)
        {
            if (!e.Category.Equals(category, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var g = JsonNode.Parse(e.GeometryJson);
                var c = g?["centerFt"];
                if (c is not null) list.Add(new Point2D(c["x"]!.GetValue<double>(), c["y"]!.GetValue<double>()));
            }
            catch { }
        }
        return list;
    }

    private static double Hypot(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);

    private static double DistToSeg(double px, double py, double x1, double y1, double x2, double y2)
    {
        double dx = x2 - x1, dy = y2 - y1;
        double l2 = dx * dx + dy * dy;
        if (l2 < 1e-6) return Math.Sqrt((px - x1) * (px - x1) + (py - y1) * (py - y1));
        double u = Math.Clamp(((px - x1) * dx + (py - y1) * dy) / l2, 0.0, 1.0);
        double qx = x1 + u * dx, qy = y1 + u * dy;
        return Math.Sqrt((px - qx) * (px - qx) + (py - qy) * (py - qy));
    }
}
