using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CreateAColony.Colonies;

/// <summary>
/// Trapping (0.208.0, Aaron): the hunter of a Hunter's Hut sets the game's own basket traps 60 to 100 blocks out from
/// the hut, baits them with cheap food, and walks round them a couple of times a day. A caught animal is let out and
/// killed on the spot, so it is skinned (or taken to the butcher) like any other kill. A trap that snapped shut empty
/// is set and baited again; a broken one is cleared away. Only traps the hunter put down itself (Building.Traps) are
/// touched: a player's own traps are left alone. The task side is in Settlers/AiTaskSettlerHunter.cs.
/// </summary>
public partial class ColonyManager
{
    /// <summary>What a visit to a trap did, for the hut's numbers and the hunter's note.</summary>
    public enum TrapVisit { Nothing, Caught, Rebaited, NoBait, Cleared, Gone }

    readonly Dictionary<int, bool> baitKnown = new();
    readonly Random trapRand = new();

    /// <summary>True for a small animal trap as an item: the game's basket trap, of reed or papyrus.</summary>
    public static bool IsTrapItem(ItemStack? stack) =>
        stack?.Block is BlockAnimalTrap trap && trap.Attributes?["traptype"].AsString("small") == "small" && stack.Attributes?.GetBool("destroyed") != true;

    /// <summary>How many traps the hut's hunter keeps out; 0 when trapping is off.</summary>
    public int TrapsWanted(Building hut) => hut.Type == BuildingTypes.Hunter ? Math.Max(0, Config.HunterTraps) : 0;

    /// <summary>
    /// Food a trap can be baited with: something the game says an animal would come for and that fits in the trap, and
    /// of a cheap kind (config TrapBaitCategories: vegetables, grain and fruit). Never a cooked meal.
    /// </summary>
    public bool IsTrapBait(ItemStack? stack)
    {
        if (stack?.Collectible == null || stack.Block is IBlockMealContainer || stack.Collectible is IBlockMealContainer) return false;
        int id = stack.Collectible.Id * 2 + (stack.Class == EnumItemClass.Block ? 1 : 0);
        if (baitKnown.TryGetValue(id, out bool known)) return known;
        bool bait = false;
        try
        {
            var props = stack.Collectible.GetNutritionProperties(sapi.World, stack, null);
            var kinds = Config.TrapBaitCategories ?? Array.Empty<string>();
            if (props != null && kinds.Contains(props.FoodCategory.ToString(), StringComparer.OrdinalIgnoreCase)
                && sapi.World.Blocks.FirstOrDefault(b => b is BlockAnimalTrap t && t.Attributes?["traptype"].AsString("small") == "small") is BlockAnimalTrap trap)
            {
                bait = trap.IsAppetizingBait(sapi, stack) && trap.CanFitBait(sapi, stack);
            }
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[createacolony] Could not tell whether {0} is trap bait: {1}", stack.Collectible.Code, e.Message);
        }
        return baitKnown[id] = bait;
    }

    /// <summary>The hut's traps that are still there, as far as loaded land shows; ones that are gone are forgotten.</summary>
    public List<BlockPos> HunterTraps(Colony colony, Building hut)
    {
        var ba = sapi.World.BlockAccessor;
        int before = hut.Traps.Count;
        hut.Traps.RemoveAll(p => ba.GetChunkAtBlockPos(p) != null && ba.GetBlockEntity(p) is not BlockEntityAnimalTrap);
        if (hut.Traps.Count != before) MarkDirty(colony);
        return hut.Traps;
    }

    /// <summary>True when a trap lies in the colony's storage or one is already out: a hunter can then work with no weapon.</summary>
    public bool TrapAtHand(Colony colony)
    {
        if (Config.HunterTraps <= 0) return false;
        if (colony.Buildings.Any(b => b.Type == BuildingTypes.Hunter && b.Traps.Count > 0)) return true;
        return CountItems(ColonyStores(colony), s => IsTrapItem(s)) > 0;
    }

    /// <summary>
    /// A spot for a new trap: open dry ground 60 to 100 blocks from the hut (config), outside every building and away
    /// from the hut's other traps. When the land out there is not loaded, a spot on the way instead (Far = false), so
    /// the hunter walks out and the land wakes up around it. Null when nothing was found.
    /// </summary>
    public (BlockPos Pos, bool Far)? TrapSpot(Colony colony, Building hut, Vec3d from)
    {
        var ba = sapi.World.BlockAccessor;
        int min = Math.Max(8, Config.HunterTrapMinDistance), max = Math.Max(min + 8, Config.HunterTrapMaxDistance);
        int spacing = Math.Max(2, Config.HunterTrapSpacing);
        BlockPos? onTheWay = null;
        double onTheWayDist = 0;
        for (int tries = 0; tries < 24; tries++)
        {
            double angle = trapRand.NextDouble() * Math.PI * 2;
            // From the ring inwards along one line: the first loaded column counts.
            for (double dist = min + trapRand.NextDouble() * (max - min); dist >= 16; dist -= 16)
            {
                int x = hut.HutPos.X + (int)(Math.Cos(angle) * dist), z = hut.HutPos.Z + (int)(Math.Sin(angle) * dist);
                var column = new BlockPos(x, hut.HutPos.Y, z, hut.HutPos.dimension);
                if (!ba.IsValidPos(column) || ba.GetChunkAtBlockPos(column) == null) continue;
                int top = ba.GetRainMapHeightAt(x, z);
                if (top <= 0 || Math.Abs(top - hut.HutPos.Y) > 30) break;
                var ground = new BlockPos(x, top, z, hut.HutPos.dimension);
                var spot = ground.UpCopy();
                if (ba.GetBlock(ground, BlockLayersAccess.Fluid).Id != 0 || !ba.GetBlock(ground).SideSolid[BlockFacing.UP.Index]) break;
                if (ba.GetBlock(spot).Replaceable < 6000 || ba.GetBlock(spot, BlockLayersAccess.Fluid).Id != 0) break;
                if (ZoneAt(colony, spot) != null) break;
                if (dist >= min)
                {
                    if (hut.Traps.Any(t => t.HorDistanceSqTo(spot.X, spot.Z) < spacing * spacing)) break;
                    return (spot, true);
                }
                // Not far enough yet: remember the furthest such spot that still takes the hunter outwards.
                if (dist > onTheWayDist && spot.HorDistanceSqTo(from.X, from.Z) > 12 * 12)
                {
                    onTheWay = spot;
                    onTheWayDist = dist;
                }
                break;
            }
        }
        return onTheWay == null ? null : (onTheWay, false);
    }

    /// <summary>The hunter puts a trap from its pack down at the spot. False when it has none or the spot is taken.</summary>
    public bool PlaceTrap(Colony colony, Building hut, CitizenRecord hunter, BlockPos pos)
    {
        var ba = sapi.World.BlockAccessor;
        if (ba.GetBlock(pos).Replaceable < 6000 || !ba.GetBlock(pos.DownCopy()).SideSolid[BlockFacing.UP.Index]) return false;
        var item = TakeFromPack(colony, hunter, s => IsTrapItem(s), 1);
        if (item?.Block == null) return false;
        ba.SetBlock(item.Block.BlockId, pos);
        if (ba.GetBlockEntity(pos) is not BlockEntityAnimalTrap)
        {
            ba.SetBlock(0, pos);
            AddToPack(colony, hunter, item);
            return false;
        }
        hut.Traps.Add(pos.Copy());
        AddStat(hut, "trap-set");
        MarkDirty(colony);
        return true;
    }

    /// <summary>
    /// The hunter looks after one of its traps: takes out a catch (the animal is let out and killed beside the trap),
    /// clears a broken trap away, and sets and baits an empty one with bait from its pack.
    /// </summary>
    public TrapVisit TendTrap(Colony colony, Building hut, CitizenRecord hunter, EntityAgent settler, BlockPos pos)
    {
        var ba = sapi.World.BlockAccessor;
        if (ba.GetBlockEntity(pos) is not BlockEntityAnimalTrap trap)
        {
            if (ba.GetChunkAtBlockPos(pos) != null && hut.Traps.RemoveAll(p => p.Equals(pos)) > 0) MarkDirty(colony);
            return TrapVisit.Gone;
        }
        var slot = trap.Inventory[0];
        var result = TrapVisit.Nothing;
        if (trap.TrapState == EnumTrapState.Destroyed)
        {
            ba.SetBlock(0, pos);
            hut.Traps.RemoveAll(p => p.Equals(pos));
            AddStat(hut, "trap-broken");
            MarkDirty(colony);
            return TrapVisit.Cleared;
        }
        if (trap.TrapState == EnumTrapState.Trapped)
        {
            if (!slot.Empty && slot.Itemstack.Attributes.HasAttribute("animalSerialized"))
            {
                if (!KillTrapped(colony, hut, settler, slot.Itemstack, pos)) return TrapVisit.Nothing; // no room to let it out: next round
                result = TrapVisit.Caught;
            }
            // The basket the game put in the trap is the trap's own: the trap is simply set again.
            slot.Itemstack = null;
            trap.TrapState = EnumTrapState.Empty;
            trap.MarkDirty(true);
        }
        if (trap.TrapState == EnumTrapState.Empty)
        {
            var bait = TakeFromPack(colony, hunter, s => IsTrapBait(s), 1);
            if (bait == null) return result == TrapVisit.Caught ? result : TrapVisit.NoBait;
            slot.Itemstack = bait;
            slot.MarkDirty();
            trap.TrapState = EnumTrapState.Ready;
            trap.MarkDirty(true);
            if (result == TrapVisit.Nothing) result = TrapVisit.Rebaited;
        }
        return result;
    }

    /// <summary>
    /// Lets the animal in a trap's basket out beside the trap and kills it there, as the hunter's kill (the game's own
    /// release, without a player). False when the animal's kind is unknown or there is no room for it.
    /// </summary>
    bool KillTrapped(Colony colony, Building hut, EntityAgent settler, ItemStack basket, BlockPos trapPos)
    {
        var world = sapi.World;
        string? className = basket.Attributes.GetString("classname");
        string? code = basket.Attributes.GetString("creaturecode");
        byte[]? bytes = basket.Attributes.GetBytes("animalSerialized");
        if (className == null || code == null || bytes == null) return true; // nothing in it after all
        if (world.RemappedEntities.TryGetValue(code, out var remapped)) code = remapped;
        var type = world.EntityTypes.FirstOrDefault(t => t.Code.ToShortString() == code);
        if (type == null) return true;
        Entity animal;
        try
        {
            animal = world.Api.ClassRegistry.CreateEntity(className);
            using var input = new MemoryStream(bytes);
            animal.FromBytes(new BinaryReader(input), false, world.RemappedEntities);
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[createacolony] A trapped {0} could not be read: {1}", code, e.Message);
            return true;
        }
        var box = type.SpawnCollisionBox.OmniNotDownGrowBy(0.1f);
        Vec3d? at = null;
        foreach (var face in BlockFacing.HORIZONTALS)
        {
            var beside = trapPos.AddCopy(face);
            var spot = new Vec3d(beside.X + 0.5, beside.Y, beside.Z + 0.5);
            if (world.CollisionTester.IsColliding(world.BlockAccessor, box, spot, false)) continue;
            at = spot;
            break;
        }
        if (at == null) return false;
        animal.Pos.SetPos(at);
        animal.Pos.Yaw = (float)(world.Rand.NextDouble() * Math.PI * 2);
        animal.PositionBeforeFalling.Set(at.X, at.Y, at.Z);
        animal.Attributes.SetString("origin", "trapped");
        animal.WatchedAttributes.SetString(HuntedByAttr, colony.ColonyId);
        world.SpawnEntity(animal);
        sapi.Event.EnqueueMainThreadTask(() =>
        {
            if (!animal.Alive) return;
            animal.Die(EnumDespawnReason.Death, new DamageSource { Source = EnumDamageSource.Entity, SourceEntity = settler, CauseEntity = settler, Type = EnumDamageType.PiercingAttack });
            animal.WatchedAttributes.SetString(HuntedByAttr, colony.ColonyId);
        }, "createacolony-trapped");
        AddStat(hut, "trapped");
        return true;
    }

    /// <summary>Asks for traps while the hut has fewer than it keeps out, counting the ones in its storage and the hunter's pack.</summary>
    public void EnsureTrapRequest(Colony colony, Building hut, CitizenRecord hunter, List<BlockEntityContainer> storage)
    {
        int have = hut.Traps.Count + CountItems(storage, s => IsTrapItem(s)) + PackCount(hunter, s => IsTrapItem(s));
        int missing = TrapsWanted(hut) - have;
        if (missing > 0) EnsureCraftRequest(colony, hut, Config.HunterTrapCode, missing);
        // Enough traps again (put in by hand, or fewer wanted): a request nobody is carrying for is dropped.
        else if (colony.Requests.RemoveAll(r => r.RequestedBy == RequestTag(hut) && r.ItemCode == Config.HunterTrapCode && r.LeasedByCitizenId == 0) > 0) MarkDirty(colony);
    }

    /// <summary>Lines about its traps for the Hunter's Hut window.</summary>
    public List<string> HunterTrapInfo(Colony colony, Building hut)
    {
        var lines = new List<string>();
        int wanted = TrapsWanted(hut);
        if (wanted <= 0 && hut.Traps.Count == 0) return lines;
        var ba = sapi.World.BlockAccessor;
        int ready = 0, caught = 0, empty = 0, broken = 0, unseen = 0;
        foreach (var pos in HunterTraps(colony, hut))
        {
            if (ba.GetBlockEntity(pos) is not BlockEntityAnimalTrap trap) unseen++;
            else if (trap.TrapState == EnumTrapState.Ready) ready++;
            else if (trap.TrapState == EnumTrapState.Destroyed) broken++;
            else if (trap.TrapState == EnumTrapState.Trapped && !trap.Inventory[0].Empty) caught++;
            else empty++;
        }
        lines.Add(Lang.Get("createacolony:hunter-traps", hut.Traps.Count, wanted, ready, caught, empty, broken, unseen));
        var storage = HutStorage(colony, hut).Cast<BlockEntityContainer>().ToList();
        if (hut.Traps.Count < wanted && CountItems(storage, s => IsTrapItem(s)) == 0) lines.Add(Lang.Get("createacolony:hunter-traps-none"));
        if (CountItems(storage, s => IsTrapBait(s)) == 0) lines.Add(Lang.Get("createacolony:hunter-traps-no-bait"));
        return lines;
    }
}
