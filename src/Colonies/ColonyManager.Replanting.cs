using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CreateAColony.Colonies;

/// <summary>
/// The Forester before it has an axe, where it plants, and the Replanting tab (0.215.0, test 6, Aaron 5 Dec):
/// - bug 3: with no axe it breaks leaves by hand, as a player does, for sticks and tree seeds. With an axe it fells
///   trees as before.
/// - bug 3: spare seeds are planted near other trees, not only where it felled one.
/// - Replanting tab (answers 09:43): "Replant with" (the stump gets a seed of its own wood when that wood is ticked,
///   else stays bare; a stump of an unticked wood gets a ticked kind it has), "Plant more of" (the kinds it plants near
///   other trees; all ticked at first), seed requests only for ticked kinds, and a switch to list every tree type.
/// </summary>
public partial class ColonyManager
{
    /// <summary>The wood of a tree seed or sapling ("oak"), or null.</summary>
    public static string? SeedWood(ItemStack s) => !IsTreeSeed(s) ? null
        : s.Collectible.Variant?["type"] ?? s.Collectible.Variant?["wood"];

    public static bool ReplantTicked(Building hut, string? wood) => wood != null && !hut.ReplantOff.Contains(wood);
    public static bool PlantMoreTicked(Building hut, string? wood) => wood != null && !hut.PlantMoreOff.Contains(wood);

    /// <summary>A seed of a kind ticked on either list: the only kinds it asks for (Aaron 09:43, answer 3).</summary>
    public static bool WantedSeed(Building hut, ItemStack s) => SeedWood(s) is { } wood && (ReplantTicked(hut, wood) || PlantMoreTicked(hut, wood));

    /// <summary>
    /// The seed to put where a tree of this wood was felled: its own wood when that is ticked (none on hand: the stump
    /// stays bare), or for a wood that is not ticked, any ticked kind it carries. Null for none.
    /// </summary>
    public ItemStack? ReplantSeed(Colony colony, Building hut, CitizenRecord worker, string? wood)
    {
        if (ReplantTicked(hut, wood)) return TakeFromPack(colony, worker, s => SeedWood(s) == wood, 1);
        return TakeFromPack(colony, worker, s => ReplantTicked(hut, SeedWood(s)), 1);
    }

    /// <summary>Every tree wood for the tab: those whose seeds the colony has (or all the game has), and any ticked off.</summary>
    public List<(string Wood, ItemStack Sample)> ReplantRows(Colony colony, Building hut)
    {
        var all = sapi.World.Items.Where(i => i is ItemTreeSeed && i.Code != null).Select(i => new ItemStack(i))
            .GroupBy(s => SeedWood(s)).Where(g => g.Key != null).Select(g => (Wood: g.Key!, Sample: g.First())).OrderBy(r => r.Wood).ToList();
        if (hut.ReplantShowAll) return all;
        var stores = WarehouseContainers(colony).Cast<BlockEntityContainer>().Concat(colony.Buildings.Where(b => HasOwnStorage(b.Type) && !b.IsStation).SelectMany(b => HutStorage(colony, b))).ToList();
        var have = stores.SelectMany(c => c.Inventory).Where(s => !s.Empty && IsTreeSeed(s.Itemstack)).Select(s => SeedWood(s.Itemstack)).ToHashSet();
        foreach (var w in WorkersAt(colony, hut)) foreach (var s in PackItems(w).Where(IsTreeSeed)) have.Add(SeedWood(s));
        return all.Where(r => have.Contains(r.Wood) || hut.ReplantOff.Contains(r.Wood) || hut.PlantMoreOff.Contains(r.Wood)).ToList();
    }

    /// <summary>Ticks or unticks a wood on one of the lists ("replant" or "more"). Returns a lang key on failure.</summary>
    public string? SetReplant(Colony colony, Building hut, string list, string wood, bool on)
    {
        var off = list == "replant" ? hut.ReplantOff : list == "more" ? hut.PlantMoreOff : null;
        if (off == null || hut.Type != BuildingTypes.Forester) return "createacolony:bad-building";
        off.Remove(wood);
        if (!on) off.Add(wood);
        MarkDirty(colony);
        return null;
    }

    // ---- By hand (bug 3) ----------------------------------------------------------------------

    /// <summary>
    /// Leaves a forester with no axe can break by hand: a bush near the hut, else low leaves (up to 3 above the
    /// ground) in its work area near where it stands. Null when there are none.
    /// </summary>
    public BlockPos? FindHandLeaves(Colony colony, Building hut, Vec3d from, System.Func<BlockPos, bool> skip)
    {
        if (FindBush(colony, hut, skip) is { } bush) return bush;
        var ba = sapi.World.BlockAccessor;
        int range = GatherRadius(hut);
        long rangeSq = (long)range * range;
        BlockPos? best = null;
        double bestDist = double.MaxValue;
        var pos = new BlockPos(hut.HutPos.dimension);
        const int r = 24;
        for (int dx = -r; dx <= r; dx++)
        for (int dz = -r; dz <= r; dz++)
        {
            int x = (int)from.X + dx, z = (int)from.Z + dz;
            long hx = x - hut.HutPos.X, hz = z - hut.HutPos.Z;
            if (hx * hx + hz * hz > rangeSq) continue;
            pos.Set(x, 0, z);
            if (ba.GetChunkAtBlockPos(pos) == null) continue;
            int top = ba.GetTerrainMapheightAt(pos);
            for (int y = top + 1; y <= top + 3; y++)
            {
                pos.Y = y;
                if (!IsWildLeaves(ba.GetBlock(pos))) continue;
                double dist = pos.DistanceSqTo(from.X, from.Y, from.Z);
                if (dist >= bestDist || skip(pos) || !CanWorkAt(colony, pos) || NearBuilding(colony, pos) || !MayCollect(hut, WoodKey(ba.GetBlock(pos)))) continue;
                best = pos.Copy();
                bestDist = dist;
                break;
            }
        }
        return best;
    }

    /// <summary>
    /// Breaks leaves by hand at this spot: a whole bush's leaves, or the low leaves around it (up to 6), each as a
    /// player breaks them, for sticks and seeds. Logs are left: they take an axe. True when anything came away.
    /// </summary>
    public bool ClearLeavesByHand(Colony colony, Building hut, CitizenRecord worker, EntityAgent entity, BlockPos spot)
    {
        var empty = new DummySlot();
        if (BushBlocks(spot) != null) return ClearBush(colony, hut, worker, entity, spot, empty);
        var ba = sapi.World.BlockAccessor;
        if (!IsWildLeaves(ba.GetBlock(spot))) return false;
        var drops = new List<ItemStack>();
        int cleared = 0;
        var sound = ba.GetBlock(spot).Sounds?.Break;
        int top = ba.GetTerrainMapheightAt(spot);
        foreach (var pos in new[] { spot }.Concat(BlockFacing.ALLFACES.Select(f => spot.AddCopy(f))).ToList())
        {
            if (cleared >= 6 || pos.Y > top + 3 || pos.Y <= top) continue;
            var block = ba.GetBlock(pos);
            if (!IsWildLeaves(block)) continue;
            drops.AddRange(DropsOf(block, pos));
            BreakQuietly(pos);
            cleared++;
        }
        if (cleared == 0) return false;
        if (sound is { } s) sapi.World.PlaySoundAt(s, spot, 0);
        StoreHarvest(colony, hut, worker, drops, spot);
        AddStat(hut, "leaves-by-hand", cleared);
        return true;
    }

    // ---- Planting near trees (bug 3) -------------------------------------------------------------

    /// <summary>
    /// Where a forester with more seeds than it keeps back plants one of a ticked "Plant more of" kind: beside a tree
    /// it knows (3 to 5 blocks from the trunk), at least ForesterPlantAway from every colony building, with room to grow.
    /// Null when it has no spare seed or no such spot.
    /// </summary>
    public BlockPos? PlantSpotNearTrees(Colony colony, Building hut, CitizenRecord worker, System.Func<BlockPos, bool> skip)
    {
        if (!Config.ForesterPlantsNearTrees || PackCount(worker, IsTreeSeed) <= Config.ForesterSeedReserve) return null;
        if (!PackItems(worker).Any(s => PlantMoreTicked(hut, SeedWood(s)))) return null;
        var ba = sapi.World.BlockAccessor;
        var scanner = Scanner(hut, "trees", ScanTrees);
        var rand = sapi.World.Rand;
        int away = Math.Max(0, Config.ForesterPlantAway);
        foreach (var trunk in scanner.Nearest().Take(12))
        {
            if (ba.GetChunkAtBlockPos(trunk) == null || skip(trunk)) continue;
            if (away > 0 && colony.Buildings.Any(b => b.HutPos.HorDistanceSqTo(trunk.X, trunk.Z) < away * away)) continue;
            for (int tries = 0; tries < 8; tries++)
            {
                int dx = rand.Next(-5, 6), dz = rand.Next(-5, 6);
                if (Math.Abs(dx) < 3 && Math.Abs(dz) < 3) continue;
                for (int dy = 3; dy >= -3; dy--)
                {
                    var spot = trunk.AddCopy(dx, dy, dz);
                    if (ba.GetBlock(spot).Id != 0 || ba.GetBlock(spot.DownCopy()).Fertility <= 0) continue;
                    if (ba.GetBlock(spot.UpCopy()).Id != 0 || !CanWorkAt(colony, spot) || skip(spot)) break;
                    bool crowded = false;
                    for (int ax = -2; ax <= 2 && !crowded; ax++)
                    for (int az = -2; az <= 2 && !crowded; az++)
                    {
                        var near = ba.GetBlock(spot.AddCopy(ax, 0, az)).Code?.Path ?? "";
                        crowded = near.StartsWith("log-") || near.StartsWith("sapling-");
                    }
                    if (crowded) break;
                    return spot;
                }
            }
        }
        return null;
    }

    /// <summary>Plants one seed of a ticked "Plant more of" kind at the spot. True when it went in the ground.</summary>
    public bool PlantMoreAt(Colony colony, Building hut, CitizenRecord worker, BlockPos spot)
    {
        var seed = PackItems(worker).FirstOrDefault(s => PlantMoreTicked(hut, SeedWood(s)));
        if (seed == null) return false;
        if (!Replant(colony, worker, spot, SeedWood(seed), hut, anyTicked: false)) return false;
        Tally(worker, "seeds planted near trees");
        AddStat(hut, "seeds-planted");
        return true;
    }
}
