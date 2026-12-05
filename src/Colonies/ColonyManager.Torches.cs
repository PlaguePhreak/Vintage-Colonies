using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace CreateAColony.Colonies;

/// <summary>
/// Lights in buildings (Aaron, 0.109.0). Lanterns take metal, so when the colony has none a builder puts up a torch
/// where the blueprint has a lantern. Torches burn out, so couriers bring a lit torch from the warehouse to every
/// torch in a finished building that has gone out or burned out, and put it up in its place.
/// </summary>
public partial class ColonyManager
{
    /// <summary>The colony has a lantern somewhere a builder can get one, checked at most every few seconds.</summary>
    readonly ConditionalWeakTable<Colony, StrongBox<(long At, bool Has)>> lanternStock = new();
    /// <summary>Torches in finished buildings that have gone out, found at most every TorchCheckSeconds.</summary>
    readonly ConditionalWeakTable<Colony, StrongBox<(long At, List<BlockPos> Out)>> torchesOut = new();
    /// <summary>The steps of a blueprint that put up a light (a torch or a lantern).</summary>
    readonly ConditionalWeakTable<Blueprint, List<BuildStep>> lightSteps = new();

    static readonly string[] TorchFaces = { "up", "north", "east", "south", "west" };

    /// <summary>A vanilla lantern block, any size, standing, hanging or on a wall.</summary>
    public static bool IsLantern(Block? block) => block?.Code?.Domain == "game" && block.Code.Path.StartsWith("lantern-");

    bool ColonyHasLantern(Colony colony)
    {
        long now = sapi.World.ElapsedMilliseconds;
        var box = lanternStock.GetOrCreateValue(colony);
        if (box.Value.At > 0 && now - box.Value.At < 10_000) return box.Value.Has;
        static bool IsLanternStack(ItemStack s) => IsLantern(s.Block);
        bool has = CountItems(WarehouseContainers(colony), IsLanternStack) > 0
            || colony.Buildings.Where(b => b.Type == BuildingTypes.Builder).Any(b => CountItems(HutStorage(colony, b), IsLanternStack) > 0)
            || colony.Citizens.Any(c => c.Alive && c.JobCode == Jobs.Builder && PackCount(c, IsLanternStack) > 0);
        box.Value = (now, has);
        return has;
    }

    /// <summary>
    /// A lit torch to put up instead of the blueprint's lantern when the colony has no lantern: on the same wall, or
    /// on the floor or another wall when the lantern hangs from the ceiling. Null to keep the lantern: the colony has
    /// one, or a torch would not hold anywhere there (yet).
    /// </summary>
    Block? TorchForLantern(Colony colony, Block lantern, BlockPos pos)
    {
        if (!Config.LanternTorchFallback || !IsLantern(lantern) || ColonyHasLantern(colony)) return null;
        var ba = sapi.World.BlockAccessor;
        string own = lantern.Variant.TryGetValue("orientation", out var o) ? o : lantern.LastCodePart();
        foreach (string face in TorchFaces.OrderBy(f => f == own ? 0 : 1))
        {
            if (sapi.World.GetBlock(new AssetLocation("game", "torch-basic-lit-" + face)) is not { } torch) continue;
            var facing = BlockFacing.FromCode(face);
            var on = pos.AddCopy(facing.Opposite);
            if (ba.GetBlock(on).CanAttachBlockAt(ba, torch, on, facing)) return torch;
        }
        return null;
    }

    /// <summary>What a torch put up in place of a lantern costs: one torch that is lit or has only gone out.</summary>
    MaterialCost? TorchCost(Block torch)
    {
        if (!Config.BuildersNeedMaterials) return null;
        var up = sapi.World.GetBlock(torch.CodeWithVariant("orientation", "up")) ?? torch;
        return new MaterialCost("game:torch-*-lit-up|game:torch-*-extinct-up", new ItemStack(up), 1);
    }

    // ---- Torches that went out --------------------------------------------------------------

    /// <summary>Spots where a torch stands in for a lantern the design has, and the lantern block that goes there (0.210.0).</summary>
    readonly Dictionary<BlockPos, int> lanternAt = new();

    /// <summary>True when the light job at this spot is putting a lantern up, not a torch.</summary>
    public bool WantsLantern(BlockPos pos) => lanternAt.ContainsKey(pos);

    /// <summary>A lantern, as an item in a pack or chest.</summary>
    public static bool IsLanternStack(ItemStack? s) => s != null && IsLantern(s.Block);

    /// <summary>A placed torch that gives no light any more: gone out or burned out.</summary>
    static bool IsOutTorch(Block block) => IsTorch(block) && !block.Code.Path.Contains("-lit-");

    List<BuildStep> LightSteps(Blueprint blueprint) => lightSteps.GetValue(blueprint, b => b.Steps
        .Where(s => sapi.World.GetBlock(s.BlockId) is { } block && (IsTorch(block) || IsLantern(block))).ToList());

    /// <summary>Torches in the colony's finished buildings that have gone out, nearest the warehouse first.</summary>
    /// <summary>A player put up a torch: on a colony's land, the colony looks after it from now on.</summary>
    void NoteHandTorch(IServerPlayer player, int oldBlockId, BlockSelection selection, ItemStack withItemStack)
    {
        if (!Config.RelightHandTorches || selection?.Position is not { } pos) return;
        var block = sapi.World.BlockAccessor.GetBlock(pos);
        if (!IsTorch(block)) return;
        foreach (var colony in colonies.Values)
        {
            if (!CanWorkAt(colony, pos) || colony.HandTorches.Any(p => p.Equals(pos))) continue;
            colony.HandTorches.Add(pos.Copy());
            if (colony.HandTorches.Count > 500) colony.HandTorches.RemoveAt(0);
            MarkDirty(colony);
            return;
        }
    }

    List<BlockPos> TorchesOut(Colony colony)
    {
        long now = sapi.World.ElapsedMilliseconds;
        var box = torchesOut.GetOrCreateValue(colony);
        if (box.Value.Out != null && now - box.Value.At < Config.TorchCheckSeconds * 1000) return box.Value.Out;
        var found = new List<BlockPos>();
        var ba = sapi.World.BlockAccessor;
        foreach (var building in colony.Buildings.Where(b => b.Level > 0 && (!b.HasWorkOrder || Config.SettlersTendTorches) && !b.Removing))
        {
            if (Blueprints.Get(building, building.Level) is not { } blueprint) continue;
            foreach (var step in LightSteps(blueprint))
            {
                var pos = StepPos(building, step);
                if (ba.GetChunkAtBlockPos(pos) != null && IsOutTorch(ba.GetBlock(pos)) && CanWorkAt(colony, pos)) found.Add(pos);
            }
            // 0.210.0 (Aaron): a lantern goes up where this level's design, or a later level's, has one and a torch
            // stands in for it, once the colony has a lantern.
            if (Config.LanternUpgrade && ColonyHasLantern(colony))
            {
                for (int level = building.Level; level <= Blueprints.MaxLevel(building); level++)
                {
                    if (Blueprints.Get(building, level) is not { } design) continue;
                    foreach (var step in LightSteps(design))
                    {
                        if (sapi.World.GetBlock(step.BlockId) is not { } wanted || !IsLantern(wanted)) continue;
                        var pos = StepPos(building, step);
                        if (ba.GetChunkAtBlockPos(pos) == null || !IsTorch(ba.GetBlock(pos)) || !CanWorkAt(colony, pos)) continue;
                        lanternAt[pos] = wanted.Id;
                        if (!found.Contains(pos)) found.Add(pos);
                    }
                }
            }
            // 0.210.0 (Aaron): torches put up by hand inside a building are looked after too.
            if (Config.RelightHandTorches)
            {
                var (min, max) = BuildingBox(building);
                if ((long)(max.X - min.X + 1) * (max.Y - min.Y + 1) * (max.Z - min.Z + 1) <= 40_000)
                {
                    var p = new BlockPos(min.dimension);
                    for (int x = min.X; x <= max.X; x++)
                    for (int y = min.Y; y <= max.Y; y++)
                    for (int z = min.Z; z <= max.Z; z++)
                    {
                        p.Set(x, y, z);
                        if (!IsOutTorch(ba.GetBlock(p)) || found.Contains(p) || !CanWorkAt(colony, p)) continue;
                        found.Add(p.Copy());
                    }
                }
            }
        }
        // Torches a player put up anywhere on the colony's land (0.214.0, test 5 bug 12). One that is gone is forgotten.
        if (Config.RelightHandTorches && colony.HandTorches.Count > 0)
        {
            int before = colony.HandTorches.Count;
            colony.HandTorches.RemoveAll(p => ba.GetChunkAtBlockPos(p) != null && !IsTorch(ba.GetBlock(p)));
            if (colony.HandTorches.Count != before) MarkDirty(colony);
            foreach (var p in colony.HandTorches)
            {
                if (ba.GetChunkAtBlockPos(p) != null && IsOutTorch(ba.GetBlock(p)) && !found.Contains(p) && CanWorkAt(colony, p)) found.Add(p.Copy());
            }
        }
        if (colony.WarehousePos is { } w) found = found.OrderBy(p => p.DistanceSqTo(w.X, w.Y, w.Z)).ToList();
        box.Value = (now, found);
        return found;
    }

    /// <summary>A torch that went out and a warehouse chest with a lit torch for it, for a courier; null when there is none.</summary>
    public (BlockPos Torch, BlockEntityContainer Source)? FindTorchToRelight(Colony colony, ICollection<BlockPos> taken)
    {
        if (!Config.RelightTorches) return null;
        var ba = sapi.World.BlockAccessor;
        var spot = TorchesOut(colony).FirstOrDefault(p => !taken.Contains(p) && (IsOutTorch(ba.GetBlock(p)) || WantsLantern(p)));
        if (spot == null) return null;
        bool lantern = WantsLantern(spot) && !IsOutTorch(ba.GetBlock(spot)) || WantsLantern(spot) && ColonyHasLantern(colony);
        var source = lantern
            ? WarehouseContainers(colony).FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && IsLantern(s.Itemstack.Block)))
            : WarehouseContainers(colony).FirstOrDefault(c => c.Inventory.Any(s => IsTorch(s.Itemstack)));
        if (source == null && lantern)
        {
            lanternAt.Remove(spot);
            if (IsOutTorch(ba.GetBlock(spot))) source = WarehouseContainers(colony).FirstOrDefault(c => c.Inventory.Any(s => IsTorch(s.Itemstack)));
        }
        return source == null ? null : (spot, source);
    }

    /// <summary>Puts a lit torch from the settler's inventory up where a torch went out. False when there is nothing to do or no torch.</summary>
    public bool RelightTorch(Colony colony, CitizenRecord citizen, BlockPos pos)
    {
        var ba = sapi.World.BlockAccessor;
        var old = ba.GetBlock(pos);
        // A lantern where the design has one (0.210.0): the torch comes down and goes back in the pack.
        if (lanternAt.TryGetValue(pos, out int lanternId) && IsTorch(old) && TakeFromPack(colony, citizen, s => IsLantern(s.Block), 1) != null)
        {
            lanternAt.Remove(pos);
            ba.SetBlock(lanternId, pos);
            ba.MarkBlockDirty(pos);
            if (!IsOutTorch(old) && ba.GetBlock(LitTorch(old.Code)) is { } spare) AddToPack(colony, citizen, new ItemStack(spare), toolBar: false);
            return true;
        }
        if (!IsOutTorch(old) || ba.GetBlock(LitTorch(old.Code)) is not { } lit) return false;
        // A torch that only went out (rain) is lit again; one that burned out takes a new torch (0.210.0).
        bool wentOut = old.Code.Path.Contains("extinct");
        if (!wentOut && TakeFromPack(colony, citizen, IsTorch, 1) == null) return false;
        ba.SetBlock(lit.Id, pos);
        ba.MarkBlockDirty(pos);
        if (lit.Sounds?.Place != null) sapi.World.PlaySoundAt(lit.Sounds.Place, pos, 0);
        return true;
    }

    // ---- Any free settler looks after torches (0.212.4) ---------------------------------------

    /// <summary>Every chest of the colony a settler may take a torch from: the warehouses, then every hut's storage.</summary>
    IEnumerable<BlockEntityContainer> TorchChests(Colony colony) =>
        WarehouseContainers(colony).Cast<BlockEntityContainer>()
            .Concat(colony.Buildings.Where(b => b.Level > 0 && !b.Removing).SelectMany(b => HutStorage(colony, b)))
            .Where(c => c.Inventory.Any(s => IsTorch(s.Itemstack)));

    /// <summary>The nearest chest with a lit torch within reach of the settler, or null.</summary>
    public BlockEntityContainer? NearestTorchChest(Colony colony, EntityAgent settler, int range, System.Func<BlockPos, bool>? skip = null) =>
        TorchChests(colony)
            .Where(c => (skip == null || !skip(c.Pos)) && c.Pos.DistanceSqTo(settler.Pos.X, settler.Pos.Y, settler.Pos.Z) <= (double)range * range)
            .OrderBy(c => c.Pos.DistanceSqTo(settler.Pos.X, settler.Pos.Y, settler.Pos.Z)).FirstOrDefault();

    /// <summary>
    /// A dead torch for a free settler: the nearest one within TorchTendRange that nobody is on the way to. Chest is
    /// where to get torches first, when the torch burned out and the settler carries none; null when it can go straight there.
    /// Spots that wait for a lantern are left to the Courier.
    /// </summary>
    public (BlockPos Torch, BlockPos? Chest)? FindTorchToTend(Colony colony, CitizenRecord citizen, EntityAgent settler, ICollection<BlockPos> taken, System.Func<BlockPos, bool> skip)
    {
        if (!Config.RelightTorches) return null;
        var ba = sapi.World.BlockAccessor;
        double range = (double)Config.TorchTendRange * Config.TorchTendRange;
        bool carries = PackCount(citizen, IsTorch) > 0;
        BlockEntityContainer? source = null;
        bool looked = false;
        foreach (var pos in TorchesOut(colony).Where(p => !taken.Contains(p) && !skip(p) && p.DistanceSqTo(settler.Pos.X, settler.Pos.Y, settler.Pos.Z) <= range)
            .OrderBy(p => p.DistanceSqTo(settler.Pos.X, settler.Pos.Y, settler.Pos.Z)))
        {
            var block = ba.GetBlock(pos);
            if (!IsOutTorch(block)) continue;
            // One that only went out is lit again where it hangs; a burned out one takes a new torch.
            if (carries || block.Code.Path.Contains("extinct")) return (pos, null);
            if (!looked)
            {
                looked = true;
                source = NearestTorchChest(colony, settler, Config.TorchTendRange * 2, skip);
            }
            if (source != null) return (pos, source.Pos);
        }
        return null;
    }

    /// <summary>At a chest: takes torches until the settler carries TorchSpares of them. True when it now carries one.</summary>
    public bool TakeSpareTorches(Colony colony, CitizenRecord citizen, BlockEntityContainer chest)
    {
        int want = Math.Max(1, Config.TorchSpares) - PackCount(citizen, IsTorch);
        while (want > 0 && TakeOne(chest, IsTorch) is { } one)
        {
            AddToPack(colony, citizen, one, false);
            want--;
        }
        chest.MarkDirty(true);
        return PackCount(citizen, IsTorch) > 0;
    }

    /// <summary>Diary and log line for a torch a settler looked after.</summary>
    public void NoteTorchTended(Colony colony, CitizenRecord citizen, BlockPos pos)
    {
        torchesOut.Remove(colony);
        Diary(citizen, "put a fresh torch up at " + pos);
        sapi.Logger.Notification("[createacolony] [torches] {0} put a fresh torch up at {1}", citizen.Name, pos);
    }
}
