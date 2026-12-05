using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;
using ItemMatch = System.Func<Vintagestory.API.Common.ItemStack, bool>;

namespace CreateAColony.Colonies;

/// <summary>
/// Loose things on the ground (0.215.0, test 6, Aaron 5 Dec):
/// - bug 2: a worker waiting for loose sticks, flint or stones its hut asked for picks them up nearby itself, like a
///   player, instead of waiting for the Gatherer. A new colony no longer starts "stunned".
/// - bug 16: what a worker breaks goes into its pack, and anything the block dropped on the ground beside it anyway
///   (the tops of a dug reed) is picked up before it walks off.
/// </summary>
public partial class ColonyManager
{
    /// <summary>When each settler may look for loose things again (not saved).</summary>
    readonly Dictionary<long, long> nextLooseLookMs = new();

    /// <summary>True for a loose block a player picks up by hand: sticks, flint, stones on the ground.</summary>
    public static bool IsLooseBlock(Block block)
    {
        string path = block.Code?.Path ?? "";
        return path.StartsWith("loosestick") || path.StartsWith("looseflints-") || path.StartsWith("loosestones-");
    }

    /// <summary>
    /// The nearest loose block within WorkerLooseRadius of the worker that gives something its hut is waiting for
    /// (an open request of the hut), or null. Looked for at most every WorkerLooseLookSeconds per settler.
    /// </summary>
    public BlockPos? LooseSpotFor(Colony colony, Building hut, CitizenRecord worker, Entity entity, System.Func<BlockPos, bool>? skip = null)
    {
        if (!Config.WorkersPickUpLoose) return null;
        long now = sapi.World.ElapsedMilliseconds;
        if (nextLooseLookMs.TryGetValue(worker.EntityId, out long next) && now < next) return null;
        nextLooseLookMs[worker.EntityId] = now + (long)(System.Math.Max(5, Config.WorkerLooseLookSeconds) * 1000);
        if (PackFull(worker)) return null;
        var needs = colony.Requests.Where(r => r.Remaining > 0 && ParseToolCode(r.ItemCode) == null && RequestHut(colony, r) == hut)
            .Select(r => Matcher(r.ItemCode)).ToList();
        if (needs.Count == 0) return null;
        var ba = sapi.World.BlockAccessor;
        int r = System.Math.Max(4, Config.WorkerLooseRadius);
        var from = entity.Pos.AsBlockPos;
        BlockPos? best = null;
        double bestDist = double.MaxValue;
        var pos = new BlockPos(from.dimension);
        for (int dx = -r; dx <= r; dx++)
        for (int dz = -r; dz <= r; dz++)
        {
            if (dx * dx + dz * dz > r * r) continue;
            pos.Set(from.X + dx, 0, from.Z + dz);
            if (ba.GetChunkAtBlockPos(pos.X, from.Y, pos.Z) == null) continue;
            int top = ba.GetTerrainMapheightAt(pos);
            for (int y = top - 1; y <= top + 2; y++)
            {
                pos.Y = y;
                var block = ba.GetBlock(pos);
                if (!IsLooseBlock(block)) continue;
                double dist = from.DistanceSqTo(pos.X, pos.Y, pos.Z);
                if (dist >= bestDist || skip?.Invoke(pos) == true || !CanWorkAt(colony, pos) || NearBuilding(colony, pos)) continue;
                var drops = DropsOf(block, pos);
                if (!drops.Any(d => needs.Any(n => n(d)))) continue;
                best = pos.Copy();
                bestDist = dist;
            }
        }
        return best;
    }

    /// <summary>Picks up a loose block by hand: what it drops goes into the pack, the rest into the hut storage.</summary>
    public bool PickLoose(Colony colony, Building hut, CitizenRecord worker, BlockPos pos)
    {
        var block = sapi.World.BlockAccessor.GetBlock(pos);
        if (!IsLooseBlock(block)) return false;
        var drops = DropsOf(block, pos);
        long before = sapi.World.ElapsedMilliseconds;
        BreakQuietly(pos);
        foreach (var drop in drops)
        {
            if (drop == null || drop.StackSize <= 0) continue;
            AddToPack(colony, worker, drop, toolBar: false);
            if (drop.StackSize > 0) StoreMade(colony, hut, worker, drop, pos);
        }
        PickUpDropsNear(colony, hut, worker, pos, before - 500);
        AddStat(hut, "picked-up");
        if (block.Sounds?.Break is { } sound) sapi.World.PlaySoundAt(sound, pos, 0);
        return true;
    }

    /// <summary>
    /// Bug 16: items lying within 2 blocks of where a worker just broke something, that appeared since sinceMs, go
    /// into its pack (or the hut storage), as a player picks up what fell. Returns how many were picked up.
    /// </summary>
    public int PickUpDropsNear(Colony colony, Building hut, CitizenRecord worker, BlockPos at, long sinceMs)
    {
        int picked = 0;
        var center = at.ToVec3d().Add(0.5, 0.5, 0.5);
        var items = sapi.World.GetEntitiesAround(center, 2.5f, 2.5f, e => e is EntityItem { Alive: true } item && item.Itemstack != null && item.itemSpawnedMilliseconds >= sinceMs);
        foreach (var e in items)
        {
            var item = (EntityItem)e;
            var stack = item.Itemstack.Clone();
            int had = stack.StackSize;
            AddToPack(colony, worker, stack, toolBar: false);
            if (stack.StackSize > 0) StoreMade(colony, hut, worker, stack, at);
            picked += had - System.Math.Max(0, stack.StackSize);
            item.Die(EnumDespawnReason.PickedUp);
        }
        return picked;
    }
}

public partial class ColonyManager
{
    /// <summary>
    /// 0.215.0 (test 6, bug 9, Aaron): one use of a tool the worker carries, as for a player: the tool in its hand if
    /// it fits, else the first one in its pack. Nothing when it carries none.
    /// </summary>
    public void WearCarriedTool(Colony colony, CitizenRecord worker, ItemMatch tool)
    {
        if (sapi.World.GetEntityById(worker.EntityId) is not EntityAgent agent) return;
        if (agent.RightHandItemSlot is { Itemstack: { } held } hand && tool(held))
        {
            WearTool(agent, hand);
            return;
        }
        if (TakeFromPack(colony, worker, tool, 1) is not { } taken) return;
        var slot = new DummySlot(taken);
        WearTool(agent, slot);
        if (slot.Itemstack != null) AddToPack(colony, worker, slot.Itemstack, toolBar: true);
    }
}

public partial class ColonyManager
{
    /// <summary>
    /// 0.215.0 (test 6, bug 17, Aaron): the storage of worker huts holding something that passes the test and that
    /// the hut can spare, such as the baskets and straw hats a Craftsman made. Settlers take baskets and clothes from
    /// there too, not only from the Warehouse and the Town Hall.
    /// </summary>
    public List<BlockEntityContainer> MakerStores(Colony colony, ItemMatch what)
    {
        var found = new List<BlockEntityContainer>();
        foreach (var hut in colony.Buildings.Where(b => !b.IsStation && !b.Removing && b.Type != BuildingTypes.Builder && b.Type != BuildingTypes.TownHall
            && b.Type != BuildingTypes.Warehouse && IsWorkerHut(b.Type) && HasOwnStorage(b.Type)))
        {
            var storage = HutStorage(colony, hut).ToList();
            if (!storage.Any(c => c.Inventory.Any(s => !s.Empty && what(s.Itemstack)))) continue;
            var spare = SpareForOthers(colony, hut);
            found.AddRange(storage.Where(c => c.Inventory.Any(s => !s.Empty && what(s.Itemstack) && spare(s.Itemstack))));
        }
        return found;
    }
}
