using System.Collections.Generic;
using System.Linq;
using CreateAColony.Colonies;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;
using ItemMatch = System.Func<Vintagestory.API.Common.ItemStack, bool>;

namespace CreateAColony.Settlers;

/// <summary>
/// A blacksmith works from a Blacksmith's Hut with the game's forge and anvil: it heats the ingots for a
/// piece in the forge with charcoal, carries them hot to the anvil and hammers them into the piece, then
/// puts the piece on a stick when the piece is a tool head. When the ingots cool before the piece is done
/// they go back in the forge. Ingots, sticks and charcoal come from the hut storage, which couriers fill
/// from the warehouse; what it makes goes to the hut storage and on to the warehouse.
/// </summary>
public class AiTaskSettlerBlacksmith : AiTaskSettlerWorker
{
    enum Work { Heat, Fuel, TakeHot, Smith, Repair }

    Work work;
    ColonyManager.SmithKind? kind;
    /// <summary>The piece it is still gathering ingots or a handle for (0.213.15): those stay in the pack, else they went straight back into the hut.</summary>
    ColonyManager.SmithKind? pending;
    int strikes;
    /// <summary>The piece in the making lies on the anvil for show (0.213.27).</summary>
    bool onAnvil;
    /// <summary>The colony's Fast crafting switch, read at each plan (0.215.0).</summary>
    bool fast;
    /// <summary>Strikes the piece takes, for the activity line.</summary>
    int totalStrikes;

    public AiTaskSettlerBlacksmith(EntityAgent entity, JsonObject taskConfig, JsonObject aiConfig) : base(entity, taskConfig, aiConfig) { }

    protected override string Job => Jobs.Blacksmith;
    protected override string HutType => BuildingTypes.Blacksmith;
    protected override EnumTool Tool => EnumTool.Hammer;
    protected override bool WorkNeedsTool => work == Work.Smith;
    protected override ItemMatch Stock => _ => false;
    protected override float WorkSeconds => work is Work.Smith or Work.Repair && !fast ? manager!.Config.StrikeSeconds
        : work == Work.Smith ? manager!.Config.BlacksmithSecondsPerStrike : manager!.Config.BlacksmithSecondsPerStep;
    protected override bool StrikeWork => work is Work.Smith or Work.Repair;

    /// <summary>It carries charcoal, and the ingots and handle for the piece it is making.</summary>
    protected override bool AlsoKeeps(ItemStack stack) =>
        ColonyManager.IsForgeFuel(stack) || ColonyManager.IsTongs(stack) || kind?.IsIngot(stack) == true || kind?.IsHandle(stack) == true
        || pending?.IsIngot(stack) == true || pending?.IsHandle(stack) == true
        || manager!.Config.RepairTools && ColonyManager.IsIngot(stack) && manager.PackItems(Citizen!).Any(manager.IsBrokenToolPiece)
        // Smithing Plus: broken tool pieces and the bits to mend them with (ColonyManager.ToolRepair.cs).
        || manager!.IsBrokenToolPiece(stack) || manager.Config.RepairTools && stack.Collectible.Code.Path.StartsWith("metalbit-") && manager.PackItems(Citizen!).Any(manager.IsBrokenToolPiece);

    protected override string WorkAnimation(ItemSlot? hand) => work is Work.Smith or Work.Repair && HoldsTool ? base.WorkAnimation(hand) : "interactstatic";

    /// <summary>Forge fuel this hut may burn (Fuel per cook, 0.213.26).</summary>
    bool ForgeFuel(ItemStack s) => ColonyManager.IsForgeFuel(s) && manager!.FuelChoiceOk(fuelHut, s);
    Building? fuelHut;

    /// <summary>Tongs first (0.213.28): null when the settler has a pair, else the plan to get one or to wait for it.</summary>
    bool? PlanTongs(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage)
    {
        var m = manager!;
        if (m.HasTongs(citizen)) return null;
        // No tongs anywhere: the Blacksmith smiths its own first pair bare-handed (0.214.0).
        var anvilHere = m.SmithAnvil(hut, citizen);
        if (anvilHere != null && m.TongsToSmith(colony, hut, citizen, anvilHere.OwnMetalTier) != null) return null;
        var chest = storage.FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && ColonyManager.IsTongs(s.Itemstack)))
            ?? m.SpareToolChest(colony, s => ColonyManager.IsTongs(s), hut);
        if (chest != null && !m.PackFull(citizen) && !IsUnreachable(chest.Pos))
        {
            SetStatus("fetching-tongs");
            return FetchSupplies(chest.Pos, s => ColonyManager.IsTongs(s), 1);
        }
        m.EnsureCraftRequest(colony, hut, "game:tongs", 1);
        SetStatus("needs-tongs");
        return false;
    }

    protected override bool PlanWork(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage)
    {
        var m = manager!;
        fuelHut = hut;
        fast = colony.FastCrafting;
        // A forge or anvil it set down before the hut was built goes back once the hut has its own (0.214.0).
        m.TakeBackStations(colony, hut, citizen);
        var forge = m.SmithForge(hut);
        // Working from the hut block (0.205.0): it sets a forge and an anvil down beside it when the colony has them.
        if (forge == null && m.SetUpStation(colony, hut, citizen, false)) forge = m.SmithForge(hut);
        if (forge == null)
        {
            SetStatus("smith-no-forge");
            return false;
        }
        var anvil = m.SmithAnvil(hut, citizen);
        if (anvil == null && m.SetUpStation(colony, hut, citizen, true)) anvil = m.SmithAnvil(hut, citizen);
        if (anvil == null)
        {
            SetStatus("smith-no-anvil");
            return false;
        }

        // A half-done piece it left on the anvil (0.215.0): the same smith goes on where it stopped.
        if (kind == null && m.HalfDoneOnAnvil(anvil, citizen) is { } halfDone)
        {
            kind = halfDone.Kind;
            strikes = halfDone.Step;
            onAnvil = true;
        }
        // The strikes for the piece are worked out ahead, while the metal heats (ColonyManager.SmithWatch.cs).
        if (kind != null && !fast) m.SmithPlanFor(kind);

        // No hot metal work without tongs (0.213.28, Aaron).
        if (PlanTongs(colony, citizen, hut, storage) is { } tongs) return tongs;

        // Ingots in the forge: take them out once hot, else keep the fire going.
        if (forge.WorkItemStack is { } heating)
        {
            if (!ColonyManager.IsIngot(heating) && !ColonyManager.IsBloom(heating))
            {
                SetStatus("smith-forge-busy");
                return false;
            }
            if (ColonyManager.IsWorkable(heating) && !m.PackFull(citizen)) return Go(Work.TakeHot, forge.Pos, "smith-taking-hot");
            if (forge.IsBurning)
            {
                SetStatus("smith-heating");
                return false;
            }
            return PlanFuel(colony, citizen, hut, storage, forge);
        }

        // The piece being made, if the ingots for it are on hand.
        if (kind != null && m.PackCount(citizen, kind.IsIngot) >= kind.Ingots && kind.Tier <= anvil.OwnMetalTier
            && m.SmithStillWanted(colony, hut, kind, citizen, anvil.OwnMetalTier))
        {
            var hot = m.PackItems(citizen).FirstOrDefault(kind.IsIngot);
            if (hot != null && ColonyManager.IsWorkable(hot)) return Go(Work.Smith, anvil.Pos, "smith-hammering");
            if (forge.FuelLevel > 0 || m.PackCount(citizen, ForgeFuel) > 0) return Go(Work.Heat, forge.Pos, "smith-heating");
            return FetchFuel(colony, hut, storage);
        }
        kind = null;
        pending = null;
        strikes = 0;
        // Nothing in the making: a piece left on the anvil for show comes off.
        onAnvil = false;
        m.ClearAnvilShow(anvil);

        // Heads and blades made earlier without a handle are finished once a stick is to be had (0.213.19).
        m.FinishHeads(colony, hut, citizen, s => m.IsUnfinishedPiece(colony, hut, s));

        if (PlanRepair(colony, citizen, hut, storage, anvil) is { } repairing) return repairing;

        var wanted = m.WantedSmithing(colony, hut, citizen, anvil.OwnMetalTier);
        if (wanted.Count == 0)
        {
            SetStatus("smith-stocked");
            return false;
        }

        // Fuel is asked for ahead, with the ingots and handles (0.208.2).
        if (forge.FuelLevel <= 0 && m.PackCount(citizen, ForgeFuel) == 0 && m.BestStack(storage, ForgeFuel, ColonyManager.ForgeFuelRank) == null)
        {
            string fuel = m.BestStack(m.WarehouseContainers(colony), ForgeFuel, ColonyManager.ForgeFuelRank)?.Collectible.Code.ToString() ?? m.Config.SmelterFuelCode;
            fuel = m.FuelRequestCode(hut, fuel);
            m.EnsureCraftRequest(colony, hut, fuel, m.FuelPer(hut, m.Config.BlacksmithFuel) * 4);
        }

        foreach (var want in wanted)
        {
            // The handle first, so a tool head is not made without the stick to finish it.
            if (want.Handle != null && m.PackCount(citizen, want.IsHandle) == 0)
            {
                var handleChest = storage.FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && want.IsHandle(s.Itemstack)));
                if (handleChest != null && !m.PackFull(citizen))
                {
                    pending = want;
                    SetStatus("smith-fetching-handle");
                    return FetchSupplies(handleChest.Pos, want.IsHandle, 4);
                }
                string? handleCode = m.CodeInWarehouse(colony, want.IsHandle)
                    ?? (want.Handle.Code is { } c && !c.Path.Contains('*') ? c.ToString() : null);
                if (handleCode != null) m.EnsureCraftRequest(colony, hut, handleCode, 4);
            }

            int have = m.PackCount(citizen, want.IsIngot);
            if (have >= want.Ingots)
            {
                kind = want;
                strikes = 0;
                if (forge.FuelLevel > 0 || m.PackCount(citizen, ForgeFuel) > 0) return Go(Work.Heat, forge.Pos, "smith-heating");
                return FetchFuel(colony, hut, storage);
            }
            var chest = storage.FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && want.IsIngot(s.Itemstack)));
            if (chest != null && !m.PackFull(citizen))
            {
                pending = want;
                SetStatus("smith-fetching-ingots");
                return FetchSupplies(chest.Pos, want.IsIngot, want.Ingots - have);
            }
            // Blooms are asked for even when the warehouse has none: the smelter makes them in the bloomery.
            // The ingots for a tool the colony needs are asked for too (0.213.16): the Smelter pours them.
            if (want.FromBloom || m.CodeInWarehouse(colony, want.IsIngot) != null || m.BlacksmithWorks(colony) && want.Sample.Collectible.Tool != null)
            {
                m.EnsureCraftRequest(colony, hut, want.Ingot.ToString(), want.Ingots - have);
                pending = want;
                SetStatus("smith-waiting-ingots");
                return false;
            }
        }
        SetStatus("smith-needs-ingots");
        return false;
    }

    /// <summary>
    /// Smithing Plus (ColonyManager.ToolRepair.cs): a broken tool piece it carries is repaired at the anvil once it
    /// has the metal; else the metal, then broken pieces lying in the colony's chests, are fetched. Null when there
    /// is nothing to repair.
    /// </summary>
    bool? PlanRepair(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage, BlockEntityAnvil anvil)
    {
        var m = manager!;
        if (!m.Config.RepairTools) return null;
        var piece = m.PackItems(citizen).FirstOrDefault(m.IsBrokenToolPiece);
        if (piece == null)
        {
            if (m.PackFull(citizen)) return null;
            var chest = storage.FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && m.IsBrokenToolPiece(s.Itemstack))) ?? m.BrokenPieceChest(colony, hut, IsUnreachable);
            if (chest == null) return null;
            SetStatus("smith-fetching-broken");
            return FetchSupplies(chest.Pos, m.IsBrokenToolPiece, 4);
        }
        if (m.RepairMetal(colony, citizen, piece) is not { } metal)
        {
            SetStatus("smith-repair-needs-metal");
            return null;
        }
        int have = m.PackCount(citizen, s => metal.Match(s));
        if (have >= metal.Count)
        {
            // The strikes are counted across plans (0.213.17): setting them back here meant a repair never ended.
            return Go(Work.Repair, anvil.Pos, "smith-repairing");
        }
        ItemMatch fits = s => metal.Match(s);
        var metalChest = storage.FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && fits(s.Itemstack)))
            ?? m.BrewSupplyChest(colony, hut, fits, IsUnreachable);
        if (metalChest != null && !m.PackFull(citizen))
        {
            SetStatus("smith-fetching-repair-metal");
            return FetchSupplies(metalChest.Pos, fits, metal.Count - have);
        }
        return null;
    }

    int repairStrikes;

    bool PlanFuel(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage, BlockEntityForge forge)
    {
        if (forge.FuelLevel > 0 || manager!.PackCount(citizen, ForgeFuel) > 0) return Go(Work.Fuel, forge.Pos, "smith-lighting");
        return FetchFuel(colony, hut, storage);
    }

    bool FetchFuel(Colony colony, Building hut, List<BlockEntityContainer> storage)
    {
        var m = manager!;
        // Charcoal first, then whatever other forge fuel there is (ColonyManager.ForgeFuelRank).
        if (m.BestStack(storage, ForgeFuel, ColonyManager.ForgeFuelRank) is { } best)
        {
            var code0 = best.Collectible.Code;
            System.Func<ItemStack, bool> same = s => s.Collectible.Code.Equals(code0);
            var chest = storage.First(c => c.Inventory.Any(s => !s.Empty && same(s.Itemstack)));
            SetStatus("smith-fetching-fuel");
            return FetchSupplies(chest.Pos, same, m.FuelPer(hut, m.Config.BlacksmithFuel) * 2);
        }
        string code = m.BestStack(m.WarehouseContainers(colony), ForgeFuel, ColonyManager.ForgeFuelRank)?.Collectible.Code.ToString() ?? m.Config.SmelterFuelCode;
        code = m.FuelRequestCode(hut, code);
        m.EnsureCraftRequest(colony, hut, code, m.FuelPer(hut, m.Config.BlacksmithFuel) * 4);
        SetStatus("smith-needs-fuel");
        return false;
    }

    bool Go(Work next, BlockPos pos, string status)
    {
        work = next;
        SetStatus(status);
        return GoWork(pos);
    }

    protected override void DoWork(Colony colony, CitizenRecord citizen, Building hut)
    {
        var m = manager!;
        var ba = entity.World.BlockAccessor;
        switch (work)
        {
            case Work.Heat:
                if (ba.GetBlockEntity(target) is BlockEntityForge heatForge && kind != null) m.HeatIngots(colony, citizen, heatForge, kind);
                break;
            case Work.Fuel:
                if (ba.GetBlockEntity(target) is BlockEntityForge fuelForge) m.FuelForge(colony, citizen, fuelForge);
                break;
            case Work.TakeHot:
                if (ba.GetBlockEntity(target) is BlockEntityForge hotForge) m.TakeFromForge(colony, citizen, hotForge);
                break;
            case Work.Repair:
            {
                if (Hand is { } repairHand && HoldsTool) m.WearTool(entity, repairHand);
                entity.World.PlaySoundAt(new AssetLocation("sounds/effect/anvilhit"), target.X + 0.5, target.Y + 0.5, target.Z + 0.5, null, true, 16);
                var repairAnvil = ba.GetBlockEntity(target) as BlockEntityAnvil;
                ++repairStrikes;
                // 0.215.0 (bug 8): the broken piece lies on the anvil and is mended voxel by voxel.
                int need = !fast && repairAnvil != null ? m.ShowRepair(repairAnvil, citizen, repairStrikes) : 0;
                if (need <= 0) need = System.Math.Max(1, m.Config.ToolRepairStrikes);
                totalStrikes = need;
                if (repairStrikes < need) break;
                repairStrikes = 0;
                m.ClearAnvilShow(repairAnvil);
                if (!m.FinishRepair(colony, hut, citizen)) MarkUnreachable(target);
                break;
            }
            case Work.Smith:
                if (kind == null) break;
                if (Hand is { } hand && HoldsTool) m.WearTool(entity, hand);
                entity.World.PlaySoundAt(new AssetLocation("sounds/effect/anvilhit"), target.X + 0.5, target.Y + 0.5, target.Z + 0.5, null, true, 16);
                totalStrikes = m.SmithStrikes(colony, kind);
                bool last = ++strikes >= totalStrikes;
                // The work lies on the anvil while it is hammered (0.213.27, ColonyManager.AnvilShow.cs).
                if (ba.GetBlockEntity(target) is BlockEntityAnvil showAnvil)
                {
                    if (onAnvil && !m.AnvilShowsOurs(showAnvil) && !m.AnvilShowCleared(showAnvil))
                    {
                        // A player took the piece off the anvil: the ingots went with it.
                        m.TakeFromPack(colony, citizen, kind.IsIngot, kind.Ingots);
                        onAnvil = false;
                        strikes = 0;
                        break;
                    }
                    if (last)
                    {
                        m.ClearAnvilShow(showAnvil);
                        onAnvil = false;
                    }
                    else onAnvil = m.ShowOnAnvil(showAnvil, kind, m.PackItems(citizen).FirstOrDefault(kind.IsIngot), strikes, citizen, fast);
                }
                if (!last) break;
                if (m.FinishPiece(colony, hut, citizen, kind)) strikes = 0;
                break;
        }
    }

    protected override string DescribeWork() => work == Work.Smith && kind != null
        ? Lang.Get("createacolony:activity-blacksmith-smith", kind.Sample.GetName(), strikes, totalStrikes > 0 ? totalStrikes : kind.Strikes)
        : Lang.Get("createacolony:activity-blacksmith-" + work.ToString().ToLowerInvariant());
}
