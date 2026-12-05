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
/// A gatherer works from a Gatherer's Hut: it forages around the hut by hand, picking ripe berries and fruit,
/// edible mushrooms, and loose stones, flints and sticks, and brings them to the hut storage. When the colony
/// is waiting for dry grass it cuts tall grass first. Wherever it works it puts the plants it sees on the
/// colony's map. With nothing to pick it walks out now and then just to look around.
/// </summary>
public class AiTaskSettlerGatherer : AiTaskSettlerWorker
{
    /// <summary>True while walking out only to look around, with nothing to pick there.</summary>
    bool looking;
    /// <summary>True while going to cut tall grass because the colony needs dry grass.</summary>
    bool cutting;
    /// <summary>Berry garden (0.205.0): walking to plant a cutting; keepCuttings = it holds on to its cuttings to plant them.</summary>
    bool planting, keepCuttings;
    /// <summary>Where it last looked around on the move, and when (ms), so it marks what it passes.</summary>
    Vec3d? lastLookPos;
    long lastLookMs;

    public AiTaskSettlerGatherer(EntityAgent entity, JsonObject taskConfig, JsonObject aiConfig) : base(entity, taskConfig, aiConfig) { }

    protected override string Job => Jobs.Gatherer;
    protected override string HutType => BuildingTypes.Gatherer;
    protected override EnumTool Tool => EnumTool.Knife;
    protected override ItemMatch Stock => _ => false;
    protected override float WorkSeconds => panning ? manager!.Config.PanSeconds : looking ? manager!.Config.ExplorerSecondsPerLook : manager!.Config.GathererSecondsPerPick;
    protected override bool NeedsTool => false;
    protected override bool WorkNeedsTool => false;

    /// <summary>
    /// It carries a knife if its hut has one, for recipes that take it (config HutRecipeTools), and while food is
    /// low the roots and firewood it is taking to the fire.
    /// </summary>
    protected override bool AlsoKeeps(ItemStack stack) => IsRecipeTool(stack) || ColonyManager.IsPan(stack) && InPanMode
        || (roasting && (manager!.IsCookableRoot(stack) || ColonyManager.IsCookingFuel(stack)))
        || (keepCuttings && manager!.IsCutting(stack));

    /// <summary>A knife in its hand or pack: for cutting grass and taking bush cuttings.</summary>
    bool HasKnife(CitizenRecord citizen) => ColonyManager.IsKnife(Hand?.Itemstack) || manager!.PackCount(citizen, s => ColonyManager.IsKnife(s)) > 0; // the tool bar too (bug 146: a delivered knife went there unseen)

    /// <summary>True while the colony's food is low and there are roots to roast.</summary>
    bool roasting;
    /// <summary>What it does at the fire pit it walks to: put roots on, or take roasted ones off.</summary>
    enum FireWork { None, Cook, Collect, Relight, Watch }
    FireWork fireWork;
    long nextPitTryMs;
    /// <summary>
    /// Bug 24 (0.215.6, Aaron): after putting roots on, the Gatherer stays by the fire until the batch is done and
    /// takes each roasted root off, so nothing chars; given up after GathererWatchMinutes in case the fire stalls.
    /// </summary>
    bool tendingBatch;
    long tendUntilMs;

    /// <summary>Fuel to fetch for the roots: enough for the batch (bug 24), at least one piece.</summary>
    int FuelToFetch(CitizenRecord citizen, BlockEntityContainer chest, BlockEntityFirepit pit)
    {
        var m = manager!;
        var fuel = chest.Inventory.Where(sl => !sl.Empty && ColonyManager.IsCookingFuel(sl.Itemstack)).Select(sl => sl.Itemstack)
            .OrderBy(ColonyManager.CookingFuelRank).FirstOrDefault();
        var roots = pit.inputSlot.Itemstack ?? m.PackItems(citizen).FirstOrDefault(m.IsCookableRoot);
        if (fuel == null || roots == null) return m.Config.CookFirewood;
        int count = pit.inputSlot.Itemstack != null ? roots.StackSize : System.Math.Min(m.Config.GathererRoastBatch, m.PackCount(citizen, m.IsCookableRoot));
        return System.Math.Max(1, ColonyManager.FuelFor(roots, count, fuel));
    }

    /// <summary>
    /// Roasting roots (ColonyManager.Roots.cs): roasted roots on the fire pit by the hut are taken off first. While
    /// food is low, roots it carries or the hut holds go on the fire, with firewood from the hut or the warehouse.
    /// </summary>
    bool PlanRoast(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage)
    {
        var m = manager!;
        fireWork = FireWork.None;
        roasting = false;
        if (!m.Config.GathererDigsRoots) return false;
        long nowMs = entity.World.ElapsedMilliseconds;
        if (tendingBatch && nowMs > tendUntilMs) tendingBatch = false;
        // 0.215.4 (test 6.1, Aaron): the fire only at the start and the end of her day, not in the middle of her work;
        // once a batch is on she sees it through (bug 24).
        if (!tendingBatch && !m.FireTendingTime(colony, citizen)) return false;
        var pit = m.HomeFirepit(colony, hut);
        if (pit == null) tendingBatch = false;
        if (pit == null)
        {
            // No fire pit by the hut (0.209.0, Aaron): with roots to roast and food low, it lays one itself from
            // firewood, as a player does. Nobody else places one in a new colony, so roots were never cooked.
            if (entity.World.ElapsedMilliseconds < nextPitTryMs || !m.FoodLow(colony, entity)) return false;
            nextPitTryMs = entity.World.ElapsedMilliseconds + 60_000;
            bool hasRoots = m.PackCount(citizen, m.IsCookableRoot) > 0 || storage.Any(c => c.Inventory.Any(s => !s.Empty && m.IsCookableRoot(s.Itemstack)));
            if (!hasRoots || !m.SetUpFirepit(colony, hut, citizen)) return false;
            pit = m.HomeFirepit(colony, hut);
        }
        if (pit == null || IsUnreachable(pit.Pos))
        {
            tendingBatch = false;
            return false;
        }
        workRange = 2.5f;
        // 0.215.3 (bug 22, Aaron): anything finished on the fire is taken off, also while raw food still sits on a cold fire.
        // While she watches a batch (bug 24), each roasted root comes off as soon as it is done.
        if (ColonyManager.FireHasOutput(pit) && (tendingBatch || pit.inputSlot.Empty || !pit.IsBurning) && !m.PackFull(citizen))
        {
            fireWork = FireWork.Collect;
            SetStatus("roots-collect");
            return GoWork(pit.Pos);
        }
        // 0.215.2 (test 6.1, bug 22): a fire that went out with raw food still on it is fed and lit again, as a player
        // would; before, a cold pit with one raw tule root on it was left alone for good.
        if (ColonyManager.FireWentOutWithFood(pit))
        {
            roasting = true; // the fuel it fetches for this stays in its pack
            if (!m.CanFuel(colony, hut, citizen, pit))
            {
                SetStatus("roots-no-firewood");
                return false;
            }
            if (pit.fuelSlot.Empty && m.PackCount(citizen, ColonyManager.IsCookingFuel) == 0)
            {
                var fuelChest = storage.Where(c => c.Inventory.Any(s => !s.Empty && ColonyManager.IsCookingFuel(s.Itemstack)))
                    .OrderBy(c => c.Inventory.Where(s => !s.Empty && ColonyManager.IsCookingFuel(s.Itemstack)).Min(s => ColonyManager.CookingFuelRank(s.Itemstack))).FirstOrDefault()
                    ?? m.HomeSupply(colony, hut, ColonyManager.IsCookingFuel);
                if (fuelChest == null || m.PackFull(citizen)) return false;
                SetStatus("roots-fetch");
                return FetchSupplies(fuelChest.Pos, ColonyManager.IsCookingFuel, FuelToFetch(citizen, fuelChest, pit));
            }
            fireWork = FireWork.Relight;
            SetStatus("roots-roast");
            return GoWork(pit.Pos);
        }
        // Bug 24: a batch still on a burning fire is watched, standing by the pit.
        if (tendingBatch && !pit.inputSlot.Empty && pit.IsBurning && m.IsCookableRoot(pit.inputSlot.Itemstack!))
        {
            fireWork = FireWork.Watch;
            SetStatus("roots-watch");
            return GoWork(pit.Pos);
        }
        if (tendingBatch && pit.inputSlot.Empty && !ColonyManager.FireHasOutput(pit))
        {
            tendingBatch = false;
            m.Diary(citizen, "roasted a batch of roots and took it off the fire");
        }
        if (!m.FoodLow(colony, entity) || !pit.inputSlot.Empty) return false;
        bool carries = m.PackCount(citizen, m.IsCookableRoot) > 0;
        var rootChest = carries ? null : storage.FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && m.IsCookableRoot(s.Itemstack)));
        if (!carries && rootChest == null) return false;
        roasting = true;
        if (!m.CanFuel(colony, hut, citizen, pit))
        {
            SetStatus("roots-no-firewood");
            return false;
        }
        if (rootChest != null && !m.PackFull(citizen))
        {
            SetStatus("roots-fetch");
            return FetchSupplies(rootChest.Pos, m.IsCookableRoot, m.Config.GathererRoastBatch);
        }
        if (!carries) return false;
        // 0.215.0 (test 6, bug 14): any cooking fuel, the hut's own peat or sticks first, then home or warehouse.
        if (!pit.IsBurning && pit.fuelSlot.Empty && m.PackCount(citizen, ColonyManager.IsCookingFuel) == 0
            && (storage.Where(c => c.Inventory.Any(s => !s.Empty && ColonyManager.IsCookingFuel(s.Itemstack)))
                .OrderBy(c => c.Inventory.Where(s => !s.Empty && ColonyManager.IsCookingFuel(s.Itemstack)).Min(s => ColonyManager.CookingFuelRank(s.Itemstack))).FirstOrDefault()
                ?? m.HomeSupply(colony, hut, ColonyManager.IsCookingFuel)) is { } wood)
        {
            SetStatus("roots-fetch");
            return FetchSupplies(wood.Pos, ColonyManager.IsCookingFuel, FuelToFetch(citizen, wood, pit));
        }
        fireWork = FireWork.Cook;
        SetStatus("roots-roast");
        return GoWork(pit.Pos);
    }

    void StartTending()
    {
        tendingBatch = true;
        tendUntilMs = entity.World.ElapsedMilliseconds + (long)(manager!.Config.GathererWatchMinutes * 60_000);
    }

    protected override bool PlanFirst(Colony colony, CitizenRecord citizen, Building hut) =>
        FetchRecipeTools(colony, citizen, hut, manager!.HutStorage(colony, hut).Cast<BlockEntityContainer>().ToList());

    BlockPos? resinLog;
    bool panning;
    bool InPanMode => Colony?.Buildings.Find(b => b.BuildingId == hutId)?.GatherMode == GatherModes.Pan;

    /// <summary>Pan for copper (0.210.1): needs a wooden pan; walks to sand or gravel by water and pans it.</summary>
    bool PlanPan(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage, System.Func<BlockPos, bool> skip)
    {
        var m = manager!;
        if (m.PackCount(citizen, s => ColonyManager.IsPan(s)) == 0)
        {
            var chest = storage.FirstOrDefault(c => c.Inventory.Any(s => ColonyManager.IsPan(s.Itemstack)));
            if (chest != null) return FetchSupplies(chest.Pos, s => ColonyManager.IsPan(s), 1);
            m.EnsureCraftRequest(colony, hut, ColonyManager.PanCode, 1);
            SetStatus("needs-pan");
            return false;
        }
        if (m.PackFull(citizen) && storage.Count > 0)
        {
            SetStatus("heading-home");
            return GoDeposit(storage[0].Pos);
        }
        var spot = m.NextPanSpot(colony, hut, entity.Pos.XYZ, skip);
        if (spot == null)
        {
            SetStatus("pan-nowhere");
            return false;
        }
        panning = true;
        looking = false;
        workRange = 2.5f;
        SetStatus("panning");
        return GoWork(spot);
    }

    protected override bool PlanWork(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage)
    {
        bool lookOnly = hut.GatherMode == GatherModes.Look;
        if (!lookOnly && PlanRoast(colony, citizen, hut, storage))
        {
            looking = cutting = false;
            return true;
        }
        // 0.215.0 (test 6, bug 4, Aaron): home as soon as it carries what a hut is waiting for, not only with a full pack.
        if (!lookOnly && storage.Count > 0 && HutDistance(hut, entity.Pos.AsBlockPos) > 6 && manager!.RequestPackCanFill(colony, citizen, hut) is { } filled)
        {
            looking = cutting = false;
            SetStatus("heading-home-request");
            if (manager.PathDebug) manager.Mod.Logger.Notification("[requests] {0}: heads home with {1} for request {2}", citizen.Name, filled.ItemCode, filled.RequestId);
            return GoDeposit(storage[0].Pos);
        }
        // Home before dark (0.200.0): as bedtime nears it only goes as far out as it can still walk back from, and
        // when it is farther out than that already it turns for home. Near the hut it works until bedtime.
        double reach = System.Math.Max(24, manager!.HomeReach(colony, citizen));
        if (HutDistance(hut, entity.Pos.AsBlockPos) > reach && storage.Count > 0)
        {
            looking = cutting = false;
            SetStatus("heading-home");
            return GoDeposit(storage[0].Pos);
        }
        bool Skip(BlockPos p) => IsUnreachable(p) || HutDistance(hut, p) > reach;
        panning = false;
        if (hut.GatherMode == GatherModes.Pan)
        {
            cutting = planting = false;
            resinLog = null;
            if (PlanPan(colony, citizen, hut, storage, Skip)) return true;
            // No pan yet, or nowhere to pan: it gathers as usual meanwhile.
        }
        int rank = int.MaxValue;
        bool knife = HasKnife(citizen);
        var spot = lookOnly ? null : manager!.NextForage(colony, hut, entity.Pos.XYZ, Skip, knife, out rank, entity);
        // Dry grass the colony is waiting for is one of its requests: it goes where requests are on the collecting order.
        // 0.215.5 (test 6.1, bug 25): with other requested things about too, grass only when the dry grass was asked for
        // first. Before, grass always won, and the soil for the Builder's packed dirt was never dug.
        int requestsAt = manager.GatherOrderNow(colony, hut).IndexOf(ColonyManager.GatherRequests);
        bool grassFirst = spot == null || requestsAt < rank
            || (requestsAt == rank && manager.GrassRequestOrder(colony) <= manager.RequestOrderAt(colony, spot));
        if (!lookOnly && grassFirst && manager!.GrassShort(colony) > 0 && !knife)
        {
            // Cutting grass takes a knife: the colony's starting kit has one (0.201.0), else ask for one, and pick other things meanwhile.
            if (!manager.GiveStarterTool(colony, citizen, EnumTool.Knife, 0)) manager.EnsureToolRequest(colony, hut, hut, new ColonyManager.ToolNeed(EnumTool.Knife, 0));
            if (spot == null)
            {
                SetStatus("needs-tool-knife");
                return false;
            }
        }
        else if (!lookOnly && grassFirst && manager!.GrassShort(colony) > 0 && manager.NextGrass(colony, hut, entity.Pos.XYZ, Skip) is { } grass)
        {
            looking = false;
            cutting = true;
            workRange = 2.5f;
            SetStatus("cutting-grass");
            return GoWork(grass);
        }
        cutting = false;
        planting = false;
        resinLog = null;
        // 0.209.17 (Aaron): the Gatherer no longer plants its cuttings. It stores them, and a Farmer plants them by its fields.
        keepCuttings = false;
        if (spot != null)
        {
            looking = false;
            workRange = 2.5f;
            SetStatus("gathering");
            return GoWork(spot);
        }
        // Resin from the trees it marked, while the colony is short of it (0.210.1).
        resinLog = lookOnly ? null : manager!.NextResin(colony, hut, entity.Pos.XYZ, Skip);
        if (resinLog != null)
        {
            var ba = entity.World.BlockAccessor;
            var foot = new BlockPos(resinLog.X, ba.GetTerrainMapheightAt(resinLog) + 1, resinLog.Z, resinLog.dimension);
            looking = false;
            workRange = 3f;
            SetStatus("gathering-resin");
            return GoWork(manager.FreeSpotNear(entity, foot, 2, minRadius: 1)?.AsBlockPos ?? foot);
        }
        spot = manager!.ForageWalk(colony, hut, Skip);
        if (spot != null)
        {
            looking = true;
            workRange = 3f;
            SetStatus("foraging-look");
            return GoWork(spot);
        }
        SetStatus("gathered-all");
        return false;
    }

    static double HutDistance(Building hut, BlockPos p)
    {
        double dx = p.X - hut.HutPos.X, dz = p.Z - hut.HutPos.Z;
        return System.Math.Sqrt(dx * dx + dz * dz);
    }

    protected override void DoWork(Colony colony, CitizenRecord citizen, Building hut)
    {
        var m = manager!;
        if (fireWork != FireWork.None)
        {
            var work = fireWork;
            fireWork = FireWork.None;
            if (entity.World.BlockAccessor.GetBlockEntity(target) is not BlockEntityFirepit pit) return;
            if (work == FireWork.Collect && ColonyManager.FireHasOutput(pit)) m.EmptyFirepit(colony, citizen, pit);
            else if (work == FireWork.Relight && !pit.IsBurning)
            {
                m.FuelFirepit(colony, citizen, pit, forBatch: true);
                if (pit.IsBurning && pit.inputSlot.Itemstack is { } onFire && m.IsCookableRoot(onFire)) StartTending();
            }
            else if (work == FireWork.Cook && pit.inputSlot.Empty
                && m.PackItems(citizen).FirstOrDefault(m.IsCookableRoot) is { } root && m.KitchenKindOf(root) is { } kind)
            {
                m.LoadFirepit(colony, citizen, pit, kind, m.Config.GathererRoastBatch, fuelForBatch: true);
                if (!pit.inputSlot.Empty) StartTending();
            }
            return;
        }
        if (panning)
        {
            if (!m.PanOnce(colony, hut, citizen, target)) MarkUnreachable(target);
            return;
        }
        if (resinLog != null)
        {
            var log = resinLog;
            resinLog = null;
            if (!m.TapResin(colony, hut, citizen, log)) MarkUnreachable(log);
            return;
        }
        if (planting)
        {
            planting = false;
            if (!m.PlantCutting(colony, hut, citizen, target)) MarkUnreachable(target);
            return;
        }
        if (cutting)
        {
            if (!manager!.CutGrass(colony, hut, citizen, target)) MarkUnreachable(target);
        }
        else if (!looking && !manager!.Gather(colony, hut, citizen, target)) MarkUnreachable(target);
        manager!.LookAround(colony, hut, target, LookRadius(hut));
        manager.NoteForageAround(colony, hut, target, System.Math.Max(4, manager.Config.GathererLookRadius));
    }

    /// <summary>
    /// On the move it keeps looking around: every few seconds, once it has gone a few blocks, it marks what it
    /// sees on the map, so a walk out to look (or to pick something) marks everything along the way.
    /// </summary>
    public override bool ContinueExecute(float dt)
    {
        long now = entity.World.ElapsedMilliseconds;
        if (now - lastLookMs >= LookEveryMs && (lastLookPos == null || lastLookPos.SquareDistanceTo(entity.Pos.XYZ) >= LookEveryBlocks * LookEveryBlocks))
        {
            lastLookMs = now;
            lastLookPos = entity.Pos.XYZ;
            if (Colony is { } colony && colony.Buildings.Find(b => b.BuildingId == hutId) is { } hut)
            {
                manager!.LookAround(colony, hut, entity.Pos.AsBlockPos, LookRadius(hut));
            }
        }
        return base.ContinueExecute(dt);
    }

    const long LookEveryMs = 3000;
    const int LookEveryBlocks = 5;

    /// <summary>Set to only look around, it looks farther.</summary>
    int LookRadius(Building hut) => System.Math.Max(2, manager!.Config.GathererLookRadius) * (hut.GatherMode == GatherModes.Look ? 2 : 1);

    protected override string DescribeWork() => Lang.Get(panning ? "createacolony:activity-gatherer-pan" : planting ? "createacolony:activity-gatherer-plant" : cutting ? "createacolony:activity-gatherer-grass"
        : looking ? "createacolony:activity-gatherer-look" : "createacolony:activity-gatherer-pick") + GatherWhat();

    /// <summary>What it is picking and where (0.214.0, for the report and the hut window).</summary>
    string GatherWhat()
    {
        if (panning || looking || target == null) return "";
        var block = entity.World.BlockAccessor.GetBlock(target);
        if (block.Id == 0) return "";
        return ": " + block.GetPlacedBlockName(entity.World, target) + " at " + target.ToLocalPosition(entity.World.Api);
    }
}
