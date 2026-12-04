using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;
using ItemMatch = System.Func<Vintagestory.API.Common.ItemStack, bool>;

namespace CreateAColony.Colonies;

/// <summary>
/// Berry bush cuttings (Aaron, 0.151.0). A gatherer that carries a knife takes a cutting from a berry bush the way a
/// player does (sneak + right-click with a knife): one per bush a year, without harming the bush. It keeps config
/// GathererCuttingsKeep of each kind in the hut and warehouse, so players can plant new bushes.
/// </summary>
public partial class ColonyManager
{
    /// <summary>The cutting a berry bush gives (its "cuttingBlockCode"), or null when it gives none.</summary>
    Block? CuttingBlock(BlockEntity? be)
    {
        if (be?.GetBehavior<BEBehaviorFruitingBush>() == null) return null;
        string? code = be.Block.Attributes?["cuttingBlockCode"].AsString();
        return string.IsNullOrEmpty(code) ? null : sapi.World.GetBlock(AssetLocation.Create(code, be.Block.Code.Domain));
    }

    /// <summary>True when a cutting can be taken from this bush now: none was taken in the last year (as the game counts it).</summary>
    bool CanTakeCutting(BlockEntity? be)
    {
        if (!Config.GathererTakesCuttings || CuttingBlock(be) == null || be!.GetBehavior<BEBehaviorFruitingBush>() is not { } bush) return false;
        double years = (sapi.World.Calendar.TotalDays - bush.BState.LastCuttingTakenTotalDays) / sapi.World.Calendar.DaysPerYear;
        return years >= (YearsBetweenCuttingsField?.GetValue(bush) as double? ?? 1.0);
    }

    static readonly System.Reflection.FieldInfo? YearsBetweenCuttingsField =
        typeof(BEBehaviorFruitingBush).GetField("yearsBetweenCuttings", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);

    /// <summary>True when the colony has config GathererCuttingsKeep of this bush's cutting already (warehouse and hut). Checked every 30 seconds.</summary>
    bool CuttingsStocked(Colony colony, Building hut, Block cutting)
    {
        long now = sapi.World.ElapsedMilliseconds;
        string key = "cutting-" + cutting.Code;
        if (herbStock.TryGetValue((hut.BuildingId, key), out var cached) && now - cached.Ms < 30_000) return cached.Stocked;
        ItemMatch same = s => s.Collectible.Code == cutting.Code;
        bool stocked = CountItems(WarehouseContainers(colony), same) + CountItems(HutStorage(colony, hut), same)
            + colony.Buildings.Where(b => b.Type == BuildingTypes.Farmer).Sum(b => CountItems(HutStorage(colony, b), same)) >= Config.GathererCuttingsKeep;
        herbStock[(hut.BuildingId, key)] = (now, stocked);
        return stocked;
    }

    /// <summary>Takes a cutting from the bush into the gatherer's inventory, as BEBehaviorFruitingBush.SetHarvested does for a player.</summary>
    bool TakeCutting(Colony colony, Building hut, CitizenRecord worker, BlockPos pos)
    {
        var be = sapi.World.BlockAccessor.GetBlockEntity(pos);
        if (!CanTakeCutting(be) || CuttingBlock(be) is not { } cutting || be!.GetBehavior<BEBehaviorFruitingBush>() is not { } bush) return false;
        var stack = new ItemStack(cutting);
        stack.Attributes.SetString("traits", string.Join(",", bush.BState.Traits ?? Array.Empty<string>()));
        bush.BState.LastCuttingTakenTotalDays = sapi.World.Calendar.TotalDays;
        be.MarkDirty(true);
        herbStock.Remove((hut.BuildingId, "cutting-" + cutting.Code));
        StoreHarvest(colony, hut, worker, new[] { stack }, pos);
        return true;
    }

    HashSet<AssetLocation>? cuttingCodes;

    /// <summary>True for a berry bush cutting (any block a bush names as its "cuttingBlockCode").</summary>
    public bool IsCutting(ItemStack? stack)
    {
        if (stack?.Block == null) return false;
        if (cuttingCodes == null)
        {
            cuttingCodes = new HashSet<AssetLocation>();
            foreach (var block in sapi.World.Blocks)
            {
                if (block?.Code == null || block.Attributes?["cuttingBlockCode"].AsString() is not { Length: > 0 } code) continue;
                cuttingCodes.Add(AssetLocation.Create(code, block.Code.Domain));
            }
        }
        return cuttingCodes.Contains(stack.Block.Code);
    }

    /// <summary>True when the spot lies inside the square of any farm field of the colony.</summary>
    bool InAnyField(Colony colony, int x, int z)
    {
        int r = Math.Max(1, Config.FieldRadius);
        return colony.Fields.Any(f => Math.Abs(f.Pos.X - x) <= r && Math.Abs(f.Pos.Z - z) <= r);
    }

    /// <summary>
    /// The air block above this column's ground when a berry bush may go there: soil with open air (or grass) above,
    /// not in a field, clear of buildings and a block away from anything else. Null when not.
    /// </summary>
    BlockPos? BushSpotAt(Colony colony, int x, int z, BlockPos near)
    {
        var ba = sapi.World.BlockAccessor;
        var ground = new BlockPos(x, near.Y, z, near.dimension);
        if (ba.GetChunkAtBlockPos(ground) == null || InAnyField(colony, x, z)) return null;
        ground.Y = ba.GetTerrainMapheightAt(ground);
        if (Math.Abs(ground.Y - near.Y) > 6) return null;
        var soil = ba.GetBlock(ground);
        if (soil.Code == null || !(soil.Code.Path.StartsWith("soil-") || soil.Code.Path.StartsWith("forestfloor"))) return null;
        var above = ground.UpCopy();
        var on = ba.GetBlock(above);
        if (on.Id != 0 && on.Replaceable < 6000) return null;
        if (ba.GetBlock(above, BlockLayersAccess.Fluid).Id != 0) return null;
        if (NearBuilding(colony, above) || ZoneAt(colony, above) != null || !CanWorkAt(colony, above)) return null;
        for (int ox = -1; ox <= 1; ox++)
        for (int oz = -1; oz <= 1; oz++)
        {
            if (ox == 0 && oz == 0) continue;
            var beside = ba.GetBlock(above.AddCopy(ox, 0, oz));
            if (beside.Id != 0 && beside.Replaceable < 6000) return null;
        }
        return above;
    }

    /// <summary>
    /// Where a farmer plants its next berry cutting (0.209.17, Aaron): in a row two blocks outside the edge of one of
    /// its fields, every other block, nearest the hut first; with no free edge, around the Farmer's Hut. No limit on
    /// bushes. Null when there is no spot.
    /// </summary>
    public BlockPos? FarmerBushSpot(Colony colony, Building hut, IEnumerable<FieldRecord> fields, System.Func<BlockPos, bool> skip)
    {
        BlockPos? best = null;
        double bestDist = double.MaxValue;
        void Try(int x, int z, BlockPos near)
        {
            double d = hut.HutPos.DistanceSqTo(x, hut.HutPos.Y, z);
            if (d >= bestDist || BushSpotAt(colony, x, z, near) is not { } spot || skip(spot)) return;
            best = spot;
            bestDist = d;
        }
        int ring = Math.Max(1, Config.FieldRadius) + 2;
        foreach (var f in fields)
        {
            for (int i = -ring; i <= ring; i += 2)
            {
                Try(f.Pos.X + i, f.Pos.Z - ring, f.Pos);
                Try(f.Pos.X + i, f.Pos.Z + ring, f.Pos);
                Try(f.Pos.X - ring, f.Pos.Z + i, f.Pos);
                Try(f.Pos.X + ring, f.Pos.Z + i, f.Pos);
            }
        }
        if (best != null) return best;
        int r = Math.Max(5, Config.BerryGardenRadius);
        for (int dx = -r; dx <= r; dx += 2)
        for (int dz = -r; dz <= r; dz += 2)
        {
            int d = dx * dx + dz * dz;
            if (d > r * r || d < 9) continue;
            Try(hut.HutPos.X + dx, hut.HutPos.Z + dz, hut.HutPos);
        }
        return best;
    }

    /// <summary>A chest with berry cuttings a farmer may take: the Warehouse first, then any Gatherer's Hut.</summary>
    public BlockPos? CuttingsToFetch(Colony colony)
    {
        bool Has(BlockEntityContainer c) => c.Inventory.Any(s => !s.Empty && IsCutting(s.Itemstack));
        return WarehouseContainers(colony).FirstOrDefault(Has)?.Pos
            ?? colony.Buildings.Where(b => b.Type == BuildingTypes.Gatherer).SelectMany(b => HutStorage(colony, b)).FirstOrDefault(Has)?.Pos;
    }

    /// <summary>Plants a cutting from the gatherer's pack at the spot. False when it had none or the spot is taken.</summary>
    public bool PlantCutting(Colony colony, Building hut, CitizenRecord worker, BlockPos spot)
    {
        var ba = sapi.World.BlockAccessor;
        var on = ba.GetBlock(spot);
        if (on.Id != 0 && on.Replaceable < 6000) return false;
        if (TakeFromPack(colony, worker, IsCutting, 1) is not { Block: { } cutting } stack) return false;
        ba.SetBlock(cutting.Id, spot, stack);
        ba.MarkBlockDirty(spot);
        AddStat(hut, "planted");
        MarkDirty(colony);
        return true;
    }
}
