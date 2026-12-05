using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CreateAColony.Colonies;

/// <summary>
/// The Explorer's and Gatherer's trades. The explorer walks out over the land around its hut, one square at a
/// time, nearest first, and marks what it sees on the colony's map: ore lying on the ground, clay, traders,
/// animals, danger and landmarks. The gatherer forages near its hut (ripe berries and fruit, edible mushrooms,
/// loose stones, flints, sticks, ore bits and seashells, reed tops, and clay and peat on the surface) and marks
/// the plants it passes. Markers: ColonyManager.Markers.cs.
/// </summary>
public partial class ColonyManager
{
    // ---- Explorer ----

    /// <summary>True when a spot on top of the solid ground has water or other liquid in it (a lake or sea bed).</summary>
    public bool IsUnderWater(BlockPos onGround)
    {
        var ba = sapi.World.BlockAccessor;
        return ba.GetBlock(onGround, BlockLayersAccess.Fluid).Id != 0 || ba.GetBlock(onGround.DownCopy(), BlockLayersAccess.Fluid).Id != 0;
    }

    /// <summary>Counts a square as looked over without going there (water seen from the shore).</summary>
    public void MarkExplored(Building hut, BlockPos spot)
    {
        long cell = ExploreCell(spot.X, spot.Z);
        if (!hut.Explored.Contains(cell)) hut.Explored.Add(cell);
    }

    /// <summary>The square of land (ExplorerStep wide) a spot is in, as one number for Building.Explored.</summary>
    public long ExploreCell(int x, int z)
    {
        int step = Math.Max(8, Config.ExplorerStep);
        return ((long)(int)Math.Floor(x / (double)step) << 32) | (uint)(int)Math.Floor(z / (double)step);
    }

    /// <summary>
    /// The middle of the nearest square of land the explorer has not looked over yet, within its hut's range, or
    /// null when it has seen it all. Squares it could not reach (skip) count as seen. Once everything is seen it
    /// starts over after ExplorerRevisitDays.
    /// </summary>
    public BlockPos? NextExploreSpot(Colony colony, Building hut, Vec3d from, System.Func<BlockPos, bool> skip)
    {
        var ba = sapi.World.BlockAccessor;
        int radius = Math.Max(1, GatherRadius(hut)), step = Math.Max(8, Config.ExplorerStep);
        var seen = new HashSet<long>(hut.Explored);
        double now = sapi.World.Calendar.TotalDays;
        if (hut.ExploreStartedTotalDays <= 0) hut.ExploreStartedTotalDays = now;

        int c0x = (int)Math.Floor((hut.HutPos.X - radius) / (double)step), c1x = (int)Math.Floor((hut.HutPos.X + radius) / (double)step);
        int c0z = (int)Math.Floor((hut.HutPos.Z - radius) / (double)step), c1z = (int)Math.Floor((hut.HutPos.Z + radius) / (double)step);
        BlockPos? best = null;
        double bestDist = double.MaxValue;
        var rand = sapi.World.Rand;
        for (int cx = c0x; cx <= c1x; cx++)
        for (int cz = c0z; cz <= c1z; cz++)
        {
            int x = cx * step + step / 2, z = cz * step + step / 2;
            double hx = x - hut.HutPos.X, hz = z - hut.HutPos.Z;
            if (hx * hx + hz * hz > (double)radius * radius) continue;
            if (seen.Contains(ExploreCell(x, z))) continue;
            // Mostly the nearest square to where the explorer stands, with a little wander in it.
            double dx = x - from.X, dz = z - from.Z;
            double dist = dx * dx + dz * dz + rand.NextDouble() * step * step;
            if (dist >= bestDist) continue;
            var pos = new BlockPos(x, hut.HutPos.Y + 1, z);
            if (ba.GetChunkAtBlockPos(pos) != null)
            {
                pos.Y = ba.GetTerrainMapheightAt(pos) + 1;
                // A lake or the sea is looked over from its shore, from the squares around it.
                // 0.211.1: the water lies ON the lake bed, so it is the spot itself that is checked (the old check
                // looked inside the bed block and never found water; the Explorer walked at the lake bed for days).
                if (IsUnderWater(pos) || !CanWorkAt(colony, pos))
                {
                    hut.Explored.Add(ExploreCell(x, z));
                    seen.Add(ExploreCell(x, z));
                    continue;
                }
            }
            if (skip(pos))
            {
                hut.Explored.Add(ExploreCell(x, z));
                seen.Add(ExploreCell(x, z));
                continue;
            }
            best = pos;
            bestDist = dist;
        }

        if (best == null && hut.Explored.Count > 0 && now - hut.ExploreStartedTotalDays >= Config.ExplorerRevisitDays)
        {
            // Traders and animals move on: go round again.
            hut.Explored.Clear();
            hut.ExploreStartedTotalDays = now;
            MarkDirty(colony);
        }
        return best;
    }

    /// <summary>The explorer looks around where it stands, marks what it sees, and counts the square as seen.</summary>
    public void Explore(Colony colony, Building hut, BlockPos spot)
    {
        LookAround(colony, hut, spot, Math.Max(4, Config.ExplorerLookRadius));
        LookForRuinsAndOre(colony, hut, spot, Math.Max(4, Config.ExplorerLookRadius));
        long cell = ExploreCell(spot.X, spot.Z);
        if (!hut.Explored.Contains(cell)) hut.Explored.Add(cell);
        AddStat(hut, "explored");
        MarkDirty(colony);
    }

    /// <summary>About how much of the explorer's range it has looked over, from 0 to 100.</summary>
    public int ExploredPercent(Building hut)
    {
        int radius = Math.Max(1, GatherRadius(hut)), step = Math.Max(8, Config.ExplorerStep);
        var seen = new HashSet<long>(hut.Explored);
        int all = 0, done = 0;
        int c0x = (int)Math.Floor((hut.HutPos.X - radius) / (double)step), c1x = (int)Math.Floor((hut.HutPos.X + radius) / (double)step);
        int c0z = (int)Math.Floor((hut.HutPos.Z - radius) / (double)step), c1z = (int)Math.Floor((hut.HutPos.Z + radius) / (double)step);
        for (int cx = c0x; cx <= c1x; cx++)
        for (int cz = c0z; cz <= c1z; cz++)
        {
            int x = cx * step + step / 2, z = cz * step + step / 2;
            double hx = x - hut.HutPos.X, hz = z - hut.HutPos.Z;
            if (hx * hx + hz * hz > (double)radius * radius) continue;
            all++;
            if (seen.Contains(ExploreCell(x, z))) done++;
        }
        return all == 0 ? 100 : done * 100 / all;
    }

    /// <summary>The Explorer's Hut window line: how much it has seen and how many markers it put down.</summary>
    string ExplorerInfo(Colony colony, Building hut) =>
        Lang.Get("createacolony:explorer-progress", ExploredPercent(hut), MarkerCount(colony, hut));

    // ---- Gatherer ----

    /// <summary>When each Gatherer's Hut's gatherer last went for a look around, so it does not wander all the time.</summary>
    readonly Dictionary<int, long> lastForageWalk = new();

    /// <summary>What a gatherer could take from a block: "fruit", "mushroom", "crop", "loose", or null for nothing.</summary>
    string? Forage(Colony colony, BlockPos pos)
    {
        var ba = sapi.World.BlockAccessor;
        var be = ba.GetBlockEntity(pos);
        if (IsFruitBearer(be)) return IsRipeFruit(be) ? "fruit" : CanTakeCutting(be) && CanWorkAt(colony, pos) && !NearBuilding(colony, pos) ? "cutting" : null;
        var block = ba.GetBlock(pos);
        string path = block.Code?.Path ?? "";
        if (path.StartsWith("mushroom-")) return IsPoisonousMushroom(block) ? null : "mushroom";
        // A wild crop (not on farmland) only once it is fully grown.
        if (IsWildCrop(block, pos)) return IsFullyGrown((BlockCrop)block) && CanWorkAt(colony, pos) && !NearBuilding(colony, pos) ? "crop" : null;
        string? wild = WildKind(block);
        // Soil only while the colony asks for it (packed dirt for builds, 0.206.0): one surface layer, like clay.
        // Dug well away from every colony building, so floors, paths and gardens stay (0.208.1).
        // Since 0.209.0 (Aaron): on the outskirts of the land claim or outside it.
        if (wild == null && path.StartsWith("soil-") && SoilWanted(colony) && SoilSpotAllowed(colony, pos)) wild = "dig";
        // Sticks asked for and none lying about (0.209.0, Aaron): low leaves are broken for them, as a player does.
        if (wild == null && IsLowLeaves(block, pos) && SticksWanted(colony)) wild = "leaf";
        // Flowers only while a build asks for them (0.213.35, Aaron: any flower will do in a design).
        if (wild == null && IsFlower(block) && block.Variant["cover"] != "snow" && FlowersWanted(colony)) wild = "loose";
        if (wild == null && block is not BlockReeds) return null;
        // On open land or the colony's own, but not in or beside a building, so things placed on purpose stay.
        if (!CanWorkAt(colony, pos) || NearBuilding(colony, pos)) return null;
        // Food is low: the whole reed is dug up for its root (ColonyManager.Roots.cs).
        if (block is BlockReeds && DigsRoots(colony, pos)) return "root";
        if (wild == null) return null;
        // Seashells under water are out of reach.
        if (block is BlockSeashell && ba.GetBlock(pos, BlockLayersAccess.Fluid).Id != 0) return null;
        // Clay and peat only where the world made the ground, with open air above: one layer is taken, never a pit.
        if (wild == "dig" && (pos.Y != ba.GetTerrainMapheightAt(pos) || !OpenAbove(pos))) return null;
        return wild;
    }

    /// <summary>
    /// What else lies about that a gatherer can take, by how it is taken: "loose" (stones, flint, sticks, ore bits
    /// and seashells on the ground), "reed" (cattail, papyrus and tule tops, cut the way a knife does, so the plant
    /// stays), "dig" (clay and peat on the surface) or "herb" (horsetail and other plants for healing). Null for anything else.
    /// </summary>
    string? WildKind(Block block)
    {
        string path = block.Code?.Path ?? "";
        if (Config.GathererPicksUpStones && (path.StartsWith("loosestones-") || path.StartsWith("looseflints-") || path.StartsWith("loosestick")
            || path.StartsWith("looseores-") || block is BlockSeashell)) return "loose";
        if (Config.GathererCutsReeds && block is BlockReeds && block.Variant["state"] == "normal") return "reed";
        if (Config.GathererDigsClay && (path.StartsWith("rawclay-") || path.StartsWith("peat-"))) return "dig";
        // Horsetail and other plants for bandages and poultices (ColonyManager.Healing.cs).
        if (IsHerb(block)) return "herb";
        return null;
    }

    /// <summary>True when nothing solid and no water is on top of the block, only air or plants.</summary>
    bool OpenAbove(BlockPos pos)
    {
        var ba = sapi.World.BlockAccessor;
        var up = pos.UpCopy();
        if (ba.GetBlock(up, BlockLayersAccess.Fluid).Id != 0) return false;
        var above = ba.GetBlock(up);
        return above.Id == 0 || above.Replaceable >= 5000;
    }

    /// <summary>A crop growing in the wild: not on farmland, so no one's field.</summary>
    bool IsWildCrop(Block block, BlockPos pos) => block is BlockCrop { CropProps: not null }
        && sapi.World.BlockAccessor.GetBlockEntity(pos.DownCopy()) is not BlockEntityFarmland;

    static bool IsFullyGrown(BlockCrop crop) => crop.CurrentCropStage >= crop.CropProps.GrowthStages;

    /// <summary>Each colony's building footprints, two blocks wider all round, and when they were worked out.</summary>
    readonly Dictionary<string, (long Ms, List<Cuboidi> Boxes)> buildingBoxes = new();

    /// <summary>True when a spot is in a colony building or within two blocks of one.</summary>
    bool NearBuilding(Colony colony, BlockPos pos)
    {
        long now = sapi.World.ElapsedMilliseconds;
        if (!buildingBoxes.TryGetValue(colony.ColonyId, out var cached) || now - cached.Ms > 30_000)
        {
            var boxes = colony.Buildings.Select(b =>
            {
                var box = Footprint(b);
                return new Cuboidi(box.X1 - 2, box.Y1 - 2, box.Z1 - 2, box.X2 + 3, box.Y2 + 3, box.Z2 + 3);
            }).ToList();
            buildingBoxes[colony.ColonyId] = cached = (now, boxes);
        }
        return cached.Boxes.Any(b => b.Contains(pos.X, pos.Y, pos.Z));
    }

    /// <summary>True when a spot is within so many blocks (flat distance) of any colony building.</summary>
    bool CloseToColony(Colony colony, BlockPos pos, int blocks) =>
        colony.Buildings.Any(b => Math.Abs(b.HutPos.X - pos.X) <= blocks && Math.Abs(b.HutPos.Z - pos.Z) <= blocks);

    /// <summary>
    /// Where gatherers may dig soil (0.209.0, Aaron): outside the colony's land claim, or on its outskirts, within
    /// GathererSoilClaimEdge blocks of the claim's edge. Never close to a building either way.
    /// </summary>
    bool SoilSpotAllowed(Colony colony, BlockPos pos)
    {
        if (CloseToColony(colony, pos, 8)) return false;
        var areas = ClaimAreas(colony);
        bool Inside(int x, int z) => areas.Any(a => x >= a.X1 && x < a.X2 && z >= a.Z1 && z < a.Z2);
        if (!Inside(pos.X, pos.Z)) return true;
        int e = Math.Max(1, Config.GathererSoilClaimEdge);
        return !Inside(pos.X + e, pos.Z) || !Inside(pos.X - e, pos.Z) || !Inside(pos.X, pos.Z + e) || !Inside(pos.X, pos.Z - e);
    }

    /// <summary>Leaves a gatherer can reach from the ground: no more than 3 blocks above it.</summary>
    bool IsLowLeaves(Block block, BlockPos pos)
    {
        if (!Config.GathererBreaksLeaves || block.BlockMaterial != EnumBlockMaterial.Leaves) return false;
        int top = sapi.World.BlockAccessor.GetTerrainMapheightAt(pos);
        return pos.Y > top && pos.Y <= top + 3;
    }

    /// <summary>True while an open request asks for sticks. Uses the 5 second request cache.</summary>
    bool SticksWanted(Colony colony)
    {
        if (stickSample == null && sapi.World.GetItem(new AssetLocation("game:stick")) is { } stick) stickSample = new ItemStack(stick);
        return stickSample != null && OpenRequestMatchers(colony).Any(m => m(stickSample));
    }

    ItemStack? stickSample;
    readonly Dictionary<int, long> lastLeafPatch = new();

    /// <summary>
    /// While sticks are asked for, every 30 seconds notes the low leaves around the gatherer (the sweep never lists
    /// leaves: there are far too many), at most 12 at a time.
    /// </summary>
    void NoteLeafPatch(Colony colony, Building hut, Vec3d from)
    {
        long now = sapi.World.ElapsedMilliseconds;
        if (lastLeafPatch.TryGetValue(hut.BuildingId, out long last) && now - last < 30_000) return;
        lastLeafPatch[hut.BuildingId] = now;
        var scanner = Scanner(hut, "forage", ScanForage);
        var ba = sapi.World.BlockAccessor;
        var pos = new BlockPos(0);
        int found = 0;
        const int radius = 12;
        for (int dx = -radius; dx <= radius && found < 12; dx++)
        for (int dz = -radius; dz <= radius && found < 12; dz++)
        {
            pos.Set((int)from.X + dx, 0, (int)from.Z + dz);
            if (!scanner.InRange(pos.X, pos.Z) || ba.GetChunkAtBlockPos(pos) == null) continue;
            int top = ba.GetTerrainMapheightAt(pos);
            for (int y = top + 1; y <= top + 3; y++)
            {
                pos.Y = y;
                if (scanner.Found.ContainsKey(pos) || Forage(colony, pos) != "leaf") continue;
                scanner.Found[pos.Copy()] = true;
                found++;
                break;
            }
        }
    }

    /// <summary>Notes every berry bush, fruit tree branch, mushroom, loose stone, reed and surface clay in a chunk column.</summary>
    void ScanForage(int chunkX, int chunkZ, AreaScanner scanner)
    {
        var ba = sapi.World.BlockAccessor;
        int size = GlobalConstants.ChunkSize;
        for (int cy = 0; cy < ba.MapSizeY / size; cy++)
        {
            var chunk = ba.GetChunk(chunkX, cy, chunkZ);
            if (chunk?.BlockEntities == null) continue;
            foreach (var be in chunk.BlockEntities.Values)
            {
                if (IsFruitBearer(be) && scanner.InRange(be.Pos.X, be.Pos.Z)) scanner.Found[be.Pos.Copy()] = IsRipeFruit(be);
            }
        }
        var pos = new BlockPos(0);
        for (int x = 0; x < size; x++)
        for (int z = 0; z < size; z++)
        {
            int wx = chunkX * size + x, wz = chunkZ * size + z;
            if (!scanner.InRange(wx, wz)) continue;
            pos.Set(wx, 0, wz);
            int top = ba.GetTerrainMapheightAt(pos);
            // The height map is the ground as the world was made: dug or raised ground is a block or two off.
            for (int y = top - 2; y <= top + 2; y++)
            {
                pos.Y = y;
                var found = ba.GetBlock(pos);
                string path = found.Code?.Path ?? "";
                if (IsWildCrop(found, pos))
                {
                    scanner.Found[pos.Copy()] = IsFullyGrown((BlockCrop)found);
                    continue;
                }
                if (path.StartsWith("mushroom-") || WildKind(found) != null)
                {
                    scanner.Found[pos.Copy()] = true;
                }
            }
        }
    }

    /// <summary>
    /// Notes what a gatherer can take around the spot it stands at, so it goes for what it just saw instead of
    /// waiting for the next sweep of its area (Aaron saw gatherers walk past things, still "looking").
    /// </summary>
    public void NoteForageAround(Colony colony, Building hut, BlockPos center, int radius)
    {
        var scanner = Scanner(hut, "forage", ScanForage);
        var ba = sapi.World.BlockAccessor;
        var pos = new BlockPos(0);
        for (int dx = -radius; dx <= radius; dx++)
        for (int dz = -radius; dz <= radius; dz++)
        {
            if (dx * dx + dz * dz > radius * radius) continue;
            pos.Set(center.X + dx, center.Y, center.Z + dz);
            if (!scanner.InRange(pos.X, pos.Z) || ba.GetChunkAtBlockPos(pos) == null) continue;
            int top = ba.GetTerrainMapheightAt(pos);
            for (int y = Math.Min(top, center.Y) - 2; y <= Math.Max(top, center.Y) + 2; y++)
            {
                pos.Y = y;
                if (scanner.Found.ContainsKey(pos)) continue;
                if (IsFruitBearer(ba.GetBlockEntity(pos))) scanner.Found[pos.Copy()] = IsRipeFruit(ba.GetBlockEntity(pos));
                else if (Forage(colony, pos) != null) scanner.Found[pos.Copy()] = true;
            }
        }
    }

    /// <summary>
    /// The thing the gatherer takes next: the first kind on the hut's collecting order (GatherOrder) there is
    /// any of, and of those the nearest. Null when there is nothing; rank is its place on the order.
    /// </summary>
    public BlockPos? NextForage(Colony colony, Building hut, Vec3d from, System.Func<BlockPos, bool> skip, bool hasKnife, out int rank, Vintagestory.API.Common.Entities.Entity? walker = null)
    {
        var ba = sapi.World.BlockAccessor;
        var scanner = Scanner(hut, "forage", ScanForage);
        KeepGatherFound(colony, hut, scanner);
        // Soil is everywhere, so the sweep never lists it: while it is asked for, look over a patch of open ground near the hut.
        if (SoilWanted(colony)) NoteSoilPatch(colony, hut);
        if (SticksWanted(colony)) NoteLeafPatch(colony, hut, from);
        var order = GatherOrderNow(colony, hut);
        // Bug 26 (0.215.6, Aaron): with a day or more of food, the reed tops asked for (for binding and the like)
        // come before food; and while reeds within ReedsNearBlocks of the hut still have tops it may take, nothing
        // further out than FarTripCapBlocks is gone for.
        bool topsUrgent = FoodDays(colony) >= Config.CattailUrgentFoodDays;
        var candidates = new List<(BlockPos Pos, int Rank, int Sub, double Dist, double FromHut, bool NearTops)>();
        foreach (var (pos, ready) in scanner.Found.ToList())
        {
            // Out of loaded land, what it is cannot be told: after everything else.
            int spotRank = order.Count, sub = 0;
            string? kind = null;
            if (ba.GetChunkAtBlockPos(pos) != null)
            {
                kind = Forage(colony, pos);
                if (kind == null && !IsFruitBearer(ba.GetBlockEntity(pos)) && !IsWildCrop(ba.GetBlock(pos), pos))
                {
                    scanner.Found.Remove(pos); // picked, broken, or never worth it
                    continue;
                }
                scanner.Found[pos] = kind != null;
                if (kind == null || !MayForage(colony, hut, pos)) continue;
                if (kind == "herb" && HerbStocked(colony, hut, ba.GetBlock(pos))) continue;
                // Bug 128: a thing nobody asked for is left once the colony has enough of it (the hut filled with clay).
                // 0.215.0: per row "keep up to" numbers on the Allowed to collect tab; food has no limit unless one is set.
                if (kind is not ("herb" or "cutting" or "fruit" or "leaf") && !IsRequested(colony, ba.GetBlock(pos)) && ForageStocked(colony, hut, ba.GetBlock(pos), ForageKey(pos), kind)) continue;
                // Cuttings take a knife, and only as many as the colony keeps.
                if (kind == "cutting" && (!hasKnife || CuttingBlock(ba.GetBlockEntity(pos)) is not { } cutting || CuttingsStocked(colony, hut, cutting))) continue;
                spotRank = order.IndexOf(GatherCategory(colony, ba.GetBlock(pos), kind));
                // What a request asks for comes before the collecting order (0.214.0, test 5 bug 11: copper bits were
                // marked but not fetched while the Smelter waited for copper).
                if (Config.GatherRequestedFirst && kind is "loose" or "ore" && IsRequested(colony, ba.GetBlock(pos))) spotRank = -1;
                // 0.215.5 (bug 25): among requested things, the earliest request's first, then the nearest.
                if (kind != "fruit" && IsRequested(colony, ba.GetBlock(pos))) sub = RequestOrderOf(colony, RequestSamples(ba.GetBlock(pos)));
                if (kind == "reed" && topsUrgent && TopsWanted(colony, ba.GetBlock(pos))) spotRank = -1;
            }
            else if (!ready) continue;
            if (skip(pos) || !CanWorkAt(colony, pos)) continue;
            double dx = pos.X - hut.HutPos.X, dz = pos.Z - hut.HutPos.Z;
            double fromHut = System.Math.Sqrt(dx * dx + dz * dz);
            bool nearTops = fromHut <= Config.ReedsNearBlocks && kind == "reed";
            candidates.Add((pos.Copy(), spotRank, sub, pos.DistanceSqTo(from.X, from.Y, from.Z), fromHut, nearTops));
        }
        bool capFar = Config.FarTripCapBlocks > 0 && candidates.Any(c => c.NearTops);
        BlockPos? best = null;
        double bestDist = double.MaxValue;
        int bestRank = int.MaxValue, bestSub = int.MaxValue;
        foreach (var c in candidates.OrderBy(c => c.Rank).ThenBy(c => c.Sub).ThenBy(c => c.Dist))
        {
            if (capFar && c.FromHut > Config.FarTripCapBlocks) continue;
            // Nothing to stand on beside it but water (0.200.0): reeds out in a lake are left alone.
            if (walker != null && ba.GetChunkAtBlockPos(c.Pos) != null && !DryStandNear(walker, c.Pos)) continue;
            best = c.Pos;
            bestDist = c.Dist;
            bestRank = c.Rank;
            bestSub = c.Sub;
            break;
        }
        rank = bestRank;
        return best;
    }

    readonly Dictionary<int, long> lastGatherSave = new();

    /// <summary>
    /// Test 5 bug 11: the Gatherer's list of found things was lost on a restart, and ore she had marked was never
    /// walked to. A new scanner starts from the saved list and the hut's own ore markers; the list is saved once a minute.
    /// </summary>
    void KeepGatherFound(Colony colony, Building hut, AreaScanner scanner)
    {
        if (scanner.Found.Count == 0 && (hut.GatherFound.Count > 0 || colony.Markers.Count > 0))
        {
            foreach (var pos in hut.GatherFound) scanner.Found[pos.Copy()] = true;
            foreach (var marker in colony.Markers.Where(m => m.BuildingId == hut.BuildingId && m.Kind.StartsWith("ore-")))
            {
                var pos = new BlockPos((int)Math.Floor(marker.X), (int)Math.Floor(marker.Y), (int)Math.Floor(marker.Z), hut.HutPos.dimension);
                if (scanner.InRange(pos.X, pos.Z)) scanner.Found[pos] = true;
            }
        }
        long now = sapi.World.ElapsedMilliseconds;
        if (lastGatherSave.TryGetValue(hut.BuildingId, out long last) && now - last < 60_000) return;
        lastGatherSave[hut.BuildingId] = now;
        hut.GatherFound = scanner.Found.Where(f => f.Value).Select(f => f.Key.Copy()).Take(2000).ToList();
        MarkDirty(colony);
    }

    readonly Dictionary<int, long> lastSoilPatch = new();

    /// <summary>
    /// True while an open request asks for soil that the colony does not hold yet (checked against a plain soil block,
    /// worked out again every 5 seconds). Since 0.209.0 (bug 176) the soil in the warehouse, in the Gatherers' Huts and
    /// in the gatherers' packs counts: once it covers what is asked for, the digging stops.
    /// </summary>
    bool SoilWanted(Colony colony) => Wanted(colony, "game:soil-medium-none");

    /// <summary>True while a request for flowers is open and the Gatherers do not already hold enough (0.213.35).</summary>
    bool FlowersWanted(Colony colony) => Wanted(colony, "game:flower-wilddaisy-free");

    bool Wanted(Colony colony, string sampleCode)
    {
        long now = sapi.World.ElapsedMilliseconds;
        string cacheKey = colony.ColonyId + "|" + sampleCode;
        if (soilWanted.TryGetValue(cacheKey, out var cached) && now - cached.Ms < 5000) return cached.Wanted;
        bool wanted = false;
        var soil = sapi.World.GetBlock(new AssetLocation(sampleCode));
        if (soil != null)
        {
            var sample = new ItemStack(soil);
            var asking = colony.Requests.Where(r => r.Remaining > 0 && Matcher(r.ItemCode)(sample)).ToList();
            if (asking.Count > 0)
            {
                var matchers = asking.Select(r => Matcher(r.ItemCode)).ToList();
                bool fits(ItemStack s) => matchers.Any(m => m(s));
                var huts = colony.Buildings.Where(b => b.Type == BuildingTypes.Gatherer).ToList();
                int have = CountItems(WarehouseContainers(colony), fits) + huts.Sum(h => CountItems(HutStorage(colony, h).ToList(), fits))
                    + colony.Citizens.Where(c => c.Alive && c.JobCode == Jobs.Gatherer).Sum(c => PackCount(c, fits));
                wanted = have < asking.Sum(r => r.Remaining);
            }
        }
        soilWanted[cacheKey] = (now, wanted);
        return wanted;
    }

    readonly Dictionary<string, (long Ms, bool Wanted)> soilWanted = new();

    /// <summary>
    /// Every 30 seconds, notes the soil at a random spot where digging is allowed (SoilSpotAllowed: the outskirts of
    /// the land claim or outside it), so the gatherer has some to dig without touching floors or paths.
    /// </summary>
    void NoteSoilPatch(Colony colony, Building hut)
    {
        long now = sapi.World.ElapsedMilliseconds;
        if (lastSoilPatch.TryGetValue(hut.BuildingId, out long last) && now - last < 30_000) return;
        lastSoilPatch[hut.BuildingId] = now;
        var rand = sapi.World.Rand;
        var ba = sapi.World.BlockAccessor;
        int radius = Math.Max(24, GatherRadius(hut));
        // The nearest allowed ground first: rings going out from the hut.
        for (int ring = 16; ring <= radius; ring += 12)
        {
            for (int tries = 0; tries < 6; tries++)
            {
                double angle = rand.NextDouble() * Math.PI * 2, dist = ring + rand.NextDouble() * 12;
                var at = new BlockPos((int)(hut.HutPos.X + Math.Cos(angle) * dist), hut.HutPos.Y, (int)(hut.HutPos.Z + Math.Sin(angle) * dist));
                if (ba.GetChunkAtBlockPos(at) == null || !SoilSpotAllowed(colony, at)) continue;
                at.Y = ba.GetTerrainMapheightAt(at);
                NoteForageAround(colony, hut, at, 3);
                return;
            }
        }
    }

    /// <summary>
    /// A spot in the gatherer's range to walk to and look around, when there is nothing to pick; at most every
    /// two minutes, so it rests at the hut in between. Null when it is not time yet.
    /// </summary>
    public BlockPos? ForageWalk(Colony colony, Building hut, System.Func<BlockPos, bool> skip)
    {
        if (hut.GatherMode == GatherModes.Gather) return null;
        long now = sapi.World.ElapsedMilliseconds;
        // Set to only look around, it goes off again soon after.
        long wait = hut.GatherMode == GatherModes.Look ? 20_000 : 120_000;
        if (lastForageWalk.TryGetValue(hut.BuildingId, out long last) && now - last < wait) return null;
        lastForageWalk[hut.BuildingId] = now;
        var ba = sapi.World.BlockAccessor;
        var rand = sapi.World.Rand;
        int radius = Math.Max(4, GatherRadius(hut));
        for (int tries = 0; tries < 12; tries++)
        {
            double angle = rand.NextDouble() * Math.PI * 2, dist = radius * Math.Sqrt(rand.NextDouble());
            var pos = new BlockPos((int)(hut.HutPos.X + Math.Cos(angle) * dist), hut.HutPos.Y, (int)(hut.HutPos.Z + Math.Sin(angle) * dist));
            if (ba.GetChunkAtBlockPos(pos) == null) continue;
            pos.Y = ba.GetTerrainMapheightAt(pos) + 1;
            // Dry ground only: the terrain height is the lake bed, so the spot above it can be water (0.200.0).
            if (ba.GetBlock(pos, BlockLayersAccess.Fluid).IsLiquid() || ba.GetBlock(pos.DownCopy(), BlockLayersAccess.Fluid).Id != 0) continue;
            if (skip(pos) || !CanWorkAt(colony, pos)) continue;
            return pos;
        }
        return null;
    }

    /// <summary>Sets what a Gatherer's Hut's gatherer does (GatherModes).</summary>
    public string? SetGatherMode(Colony colony, Building hut, string mode)
    {
        if (hut.Type != BuildingTypes.Gatherer || !GatherModes.All.Contains(mode)) return "createacolony:bad-building";
        hut.GatherMode = mode;
        MarkDirty(colony);
        return null;
    }

    /// <summary>Picks what is at the spot into the gatherer's inventory. False when there was nothing to take.</summary>
    public bool Gather(Colony colony, Building hut, CitizenRecord worker, BlockPos pos)
    {
        string? kind = Forage(colony, pos);
        if (kind == null || !MayForage(colony, hut, pos)) return false;
        if (kind == "herb" && HerbStocked(colony, hut, sapi.World.BlockAccessor.GetBlock(pos))) return false;
        if (kind == "fruit")
        {
            if (!PickFruit(colony, hut, worker, pos)) return false;
        }
        else if (kind == "cutting")
        {
            if (!TakeCutting(colony, hut, worker, pos)) return false;
            WearCarriedTool(colony, worker, s => IsKnife(s)); // 0.215.0 (bug 9): a knife wears with each use
        }
        else
        {
            var block = sapi.World.BlockAccessor.GetBlock(pos);
            // Reeds drop their tops whatever the hand holds, as the game's own breaking does.
            var drops = kind == "reed" ? ToolDrops(block, null) : kind == "root" ? RootDrops(block, pos) : DropsOf(block, pos);
            if (Map.MarkerSubjects.OreKey(block) is { } ore) NoteOreHint(colony, hut, pos, ore);
            long brokeAt = sapi.World.ElapsedMilliseconds;
            if (kind == "reed")
            {
                CutReeds(block, pos);
                WearCarriedTool(colony, worker, s => IsKnife(s)); // 0.215.0 (bug 9)
            }
            else BreakQuietly(pos);
            if (kind == "crop") ForgetPickedCrops(colony, pos);
            StoreHarvest(colony, hut, worker, drops, pos);
            // 0.215.0 (test 6, bug 16): what fell on the ground anyway (a dug reed's tops) is picked up before it walks off.
            PickUpDropsNear(colony, hut, worker, pos, brokeAt - 500);
        }
        AddStat(hut, "gathered");
        gatherPicks[hut.BuildingId] = gatherPicks.GetValueOrDefault(hut.BuildingId) + 1;
        MarkDirty(colony);
        return true;
    }

    /// <summary>Takes the tops off reeds and leaves the cut plant, as the game does when a player uses a knife.</summary>
    void CutReeds(Block block, BlockPos pos)
    {
        var ba = sapi.World.BlockAccessor;
        var cut = sapi.World.GetBlock(block.CodeWithVariants(new[] { "habitat", "state" }, new[] { "land", "harvested" }));
        if (cut == null || cut.Id == 0) BreakQuietly(pos);
        else
        {
            ba.SetBlock(cut.BlockId, pos);
            ba.MarkBlockDirty(pos);
        }
    }

    /// <summary>
    /// Ore bits on the ground (native copper in claystone) mean a deposit is likely right below: the spot is
    /// marked "Underground copper deposit" on the colony's map, and the prospectors go and take a reading there
    /// first, so the miners can dig it if it is good. One hint per ore within OreHintSpacing blocks.
    /// </summary>
    void NoteOreHint(Colony colony, Building hut, BlockPos pos, string ore)
    {
        double near = Math.Max(1, Config.OreHintSpacing);
        if (colony.OreHints.Any(h => h.Ore == ore && h.Pos.HorDistanceSqTo(pos.X, pos.Z) < near * near)) return;
        if (ReadNear(colony, pos.X, pos.Z, HintReadRange)) return;
        colony.OreHints.Add(new OreHint { Pos = pos.Copy(), Ore = ore, TotalDays = sapi.World.Calendar.TotalDays });
        string kind = OreMarkerKind(ore);
        string metal = kind == "ore-any" ? OreName(ore) : Lang.Get("createacolony:marker-" + kind);
        AddMarker(colony, hut, kind, pos.ToVec3d().Add(0.5, 0.5, 0.5), Lang.Get("createacolony:marker-ore-hint", metal));
        AddStat(hut, "ore-hints");
    }

    /// <summary>The Gatherer's Hut window line: how many markers it put down.</summary>
    string GathererInfo(Colony colony, Building hut)
    {
        int ready = scanners.TryGetValue((hut.BuildingId, "forage"), out var scanner) ? scanner.Found.Count(f => f.Value) : 0;
        return Lang.Get("createacolony:gatherer-progress", MarkerCount(colony, hut), ready, hut.StatTotals.GetValueOrDefault("planted"));
    }
    // ---- Ruins and ore in the open (0.210.0, Aaron) ---------------------------------------

    static bool IsLootVessel(Block block) => block.Code?.Path.StartsWith("lootvessel") == true;
    static bool IsRuinBlock(Block block) => block.Code?.Path is { } path && (path.StartsWith("lootvessel") || path.StartsWith("brickruin"));
    static bool IsLooseCover(Block block) => block.Code?.Path is { } path && (path.StartsWith("soil-") || path.StartsWith("sand-") || path.StartsWith("gravel-") || path.StartsWith("forestfloor"));

    /// <summary>
    /// What the explorer also sees at a stop: ruins (loot vessels and ruin bricks) get a Ruins marker, and ore
    /// that shows in a cliff or cave mouth (ore with air beside it, down to ExplorerOreDepth under the ground)
    /// gets its ore marker. Returns how many markers it put down.
    /// </summary>
    public int LookForRuinsAndOre(Colony colony, Building hut, BlockPos center, int radius)
    {
        bool ruins = !hut.MarkersOff.Contains("landmarks"), ores = !hut.MarkersOff.Contains("ore");
        if (!ruins && !ores) return 0;
        var ba = sapi.World.BlockAccessor;
        var pos = new BlockPos(0);
        var side = new BlockPos(0);
        int placed = 0, depth = Math.Max(0, Config.ExplorerOreDepth);
        for (int dx = -radius; dx <= radius; dx++)
        for (int dz = -radius; dz <= radius; dz++)
        {
            if (dx * dx + dz * dz > radius * radius) continue;
            pos.Set(center.X + dx, center.Y, center.Z + dz);
            if (ba.GetChunkAtBlockPos(pos) == null) continue;
            int top = ba.GetTerrainMapheightAt(pos);
            for (int y = Math.Max(1, top - depth); y <= top + 4; y++)
            {
                pos.Y = y;
                var block = ba.GetBlock(pos);
                if (block.Id == 0)
                {
                    // A roofed place to stand, open to the side: a cave mouth (one in four columns is enough).
                    if (y <= top - 3 && ((pos.X ^ pos.Z) & 1) == 0 && (pos.X & 1) == 0) NoteCaveSpot(hut, ba, pos);
                    continue;
                }
                if (ruins && IsRuinBlock(block))
                {
                    if (AddMarker(colony, hut, "landmark-ruins", pos.ToVec3d().Add(0.5, 0.5, 0.5))) placed++;
                    continue;
                }
                if (!ores || y >= top - 1 || block.BlockMaterial != EnumBlockMaterial.Ore) continue;
                bool open = false;
                foreach (var face in BlockFacing.ALLFACES)
                {
                    side.Set(pos).Add(face);
                    if (ba.GetBlock(side).Id == 0) { open = true; break; }
                }
                if (!open || Map.MarkerSubjects.OreKey(block) is not { } oreKey) continue;
                int before = colony.Markers.Count;
                MarkCaveOre(colony, hut, pos, block, oreKey); // marker, and a hint for the prospectors and miners
                if (colony.Markers.Count > before) placed++;
            }
        }
        return placed;
    }

    /// <summary>
    /// The next block of a ruin for the explorer to work on near it: loose earth lying on a ruin or against a
    /// loot vessel is dug away first, then the vessel is broken for its loot. Never inside a colony building or
    /// someone else's claim. Null when there is nothing.
    /// </summary>
    readonly HashSet<BlockPos> ruinLeftAlone = new();

    public BlockPos? RuinJob(Colony colony, BlockPos from, System.Func<BlockPos, bool> skip)
    {
        int radius = Math.Max(0, Config.ExplorerRuinRadius);
        if (radius == 0) return null;
        var ba = sapi.World.BlockAccessor;
        var boxes = colony.Buildings.Select(b => BuildingBox(b)).ToList();
        var pos = new BlockPos(0);
        var near = new BlockPos(0);
        BlockPos? best = null;
        double bestDist = double.MaxValue;
        for (int dx = -radius; dx <= radius; dx++)
        for (int dz = -radius; dz <= radius; dz++)
        for (int dy = -8; dy <= 8; dy++)
        {
            pos.Set(from.X + dx, from.Y + dy, from.Z + dz);
            if (pos.Y < 1) continue;
            var block = ba.GetBlock(pos);
            if (block.Id == 0 || !IsRuinBlock(block)) continue;
            double dist = dx * dx + dz * dz + dy * dy;
            if (dist >= bestDist) continue;
            if (boxes.Any(b => pos.X >= b.Item1.X && pos.X <= b.Item2.X && pos.Y >= b.Item1.Y && pos.Y <= b.Item2.Y && pos.Z >= b.Item1.Z && pos.Z <= b.Item2.Z)) continue;
            bool vessel = IsLootVessel(block);
            BlockPos? job = null;
            // Earth on top, highest first.
            for (int up = 2; up >= 1 && job == null; up--)
            {
                near.Set(pos.X, pos.Y + up, pos.Z);
                if (IsLooseCover(ba.GetBlock(near)) && (up == 1 || IsLooseCover(ba.GetBlock(near.DownCopy())))) job = near.Copy();
            }
            // Earth against a vessel.
            if (job == null && vessel)
            {
                foreach (var face in BlockFacing.HORIZONTALS)
                {
                    near.Set(pos).Add(face);
                    if (IsLooseCover(ba.GetBlock(near))) { job = near.Copy(); break; }
                }
            }
            job ??= vessel ? pos.Copy() : null;
            if (job == null || skip(job) || ruinLeftAlone.Contains(job) || !CanWorkAt(colony, job)) continue;
            best = job;
            bestDist = dist;
        }
        return best;
    }

    /// <summary>The explorer digs away one block of earth from a ruin, or breaks a loot vessel and takes what was in it.</summary>
    public bool WorkRuin(Colony colony, Building hut, CitizenRecord worker, BlockPos pos)
    {
        var block = sapi.World.BlockAccessor.GetBlock(pos);
        bool vessel = IsLootVessel(block);
        if (!vessel && !IsLooseCover(block)) return false;
        ItemStack[] drops;
        if (vessel)
        {
            // A vessel whose loot cannot be worked out without a player stays whole, for the player to break.
            try
            {
                drops = block.GetDrops(sapi.World, pos, null) ?? Array.Empty<ItemStack>();
            }
            catch (Exception e)
            {
                sapi.Logger.Warning("[createacolony] [explorer] Could not take the loot of {0} at {1}, left alone: {2}", block.Code, pos, e.Message);
                ruinLeftAlone.Add(pos.Copy());
                return false;
            }
        }
        else drops = DropsOf(block, pos);
        BreakQuietly(pos);
        StoreHarvest(colony, hut, worker, drops, pos);
        AddStat(hut, vessel ? "looted" : "dugout");
        if (vessel) sapi.Logger.Notification("[createacolony] [explorer] {0} broke a loot vessel at {1} and took {2} stack(s).", worker.Name, pos, drops.Length);
        MarkDirty(colony);
        return true;
    }

    // ---- Resin (0.210.1, Aaron) -----------------------------------------------------------

    public static bool IsResin(ItemStack s) => s.Collectible.Code.Path == "resin";
    static bool IsResinLog(Block block) => block.Code?.Path.StartsWith("log-resin-") == true;

    /// <summary>
    /// A resin tree the gatherer marked that has resin on it now, nearest first, while the colony holds less than
    /// GathererResinStock resin. Null when there is none, or the stock is full.
    /// </summary>
    public BlockPos? NextResin(Colony colony, Building hut, Vec3d from, System.Func<BlockPos, bool> skip)
    {
        int keep = Config.GathererResinStock;
        if (keep <= 0) return null;
        if (CountItems(WarehouseContainers(colony), IsResin) + CountItems(HutStorage(colony, hut), IsResin) >= keep) return null;
        var ba = sapi.World.BlockAccessor;
        int r = GatherRadius(hut);
        BlockPos? best = null;
        double bestDist = double.MaxValue;
        foreach (var marker in colony.Markers)
        {
            if (marker.Kind != "resin-tree") continue;
            var pos = new BlockPos((int)Math.Floor(marker.X), (int)Math.Floor(marker.Y), (int)Math.Floor(marker.Z), 0);
            if (pos.HorDistanceSqTo(hut.HutPos.X, hut.HutPos.Z) > (double)r * r || skip(pos)) continue;
            if (ba.GetChunkAtBlockPos(pos) == null || !IsResinLog(ba.GetBlock(pos)) || !CanWorkAt(colony, pos)) continue;
            double dist = pos.DistanceSqTo(from.X, from.Y, from.Z);
            if (dist >= bestDist) continue;
            best = pos;
            bestDist = dist;
        }
        return best;
    }

    /// <summary>Takes the resin off a resin log and the ones right by it; the logs stay and grow resin again, as for a player.</summary>
    public bool TapResin(Colony colony, Building hut, CitizenRecord worker, BlockPos log)
    {
        var ba = sapi.World.BlockAccessor;
        var pos = new BlockPos(log.dimension);
        int tapped = 0;
        for (int dx = -2; dx <= 2; dx++)
        for (int dz = -2; dz <= 2; dz++)
        for (int dy = -6; dy <= 6; dy++)
        {
            pos.Set(log.X + dx, log.Y + dy, log.Z + dz);
            var block = ba.GetBlock(pos);
            if (!IsResinLog(block) || block.GetBehavior<BlockBehaviorHarvestable>() is not { harvestedStacks: { } stacks }) continue;
            var bare = sapi.World.GetBlock(new AssetLocation(block.Code.Domain, block.Code.Path.Replace("log-resin-", "log-resinharvested-")));
            if (bare == null || bare.Id == 0) continue;
            var drops = new List<ItemStack>();
            foreach (var drop in stacks)
            {
                if (drop.GetNextItemStack() is { } stack) drops.Add(stack);
            }
            ba.SetBlock(bare.Id, pos);
            ba.MarkBlockDirty(pos);
            StoreHarvest(colony, hut, worker, drops, pos);
            tapped++;
        }
        if (tapped == 0) return false;
        AddStat(hut, "gathered", tapped);
        MarkDirty(colony);
        return true;
    }
}
