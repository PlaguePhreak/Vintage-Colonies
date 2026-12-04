using System.Linq;
using System.Collections.Generic;
using CreateAColony.Colonies;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;
using ItemMatch = System.Func<Vintagestory.API.Common.ItemStack, bool>;

namespace CreateAColony.Settlers;

/// <summary>
/// An explorer works from an Explorer's Hut: it walks out over the land around the hut, one square at a time,
/// nearest first, looks around at each stop, and puts what it sees on the colony's map (ore lying on the
/// ground, clay, traders, animals, danger and landmarks). It needs no tool.
/// Field trips (0.180.0, ColonyManager.FieldTrips.cs) come first: with a parchment it goes to a landmark the
/// Archive offers, studies it, writes Field notes and carries them to the Archive.
/// </summary>
public class AiTaskSettlerExplorer : AiTaskSettlerWorker
{
    public AiTaskSettlerExplorer(EntityAgent entity, JsonObject taskConfig, JsonObject aiConfig) : base(entity, taskConfig, aiConfig) { }

    protected override string Job => Jobs.Explorer;
    protected override string HutType => BuildingTypes.Explorer;
    protected override EnumTool Tool => EnumTool.Knife;
    protected override ItemMatch Stock => _ => false;
    protected override float WorkSeconds => manager!.Config.ExplorerSecondsPerLook;
    protected override bool NeedsTool => false;
    protected override bool WorkNeedsTool => false;

    enum Trip { None, Study, Deliver }
    Trip trip;
    int tripId;
    int archiveId;
    bool ruin;
    ColonyManager.CaveJob? cave;
    bool caveHome;
    bool fled;
    BlockPos? lastCaveGoal;

    protected override bool AlsoKeeps(ItemStack stack) => ColonyManager.IsFieldNotes(stack) || ColonyManager.IsParchment(stack)
        || InCavesMode && ColonyManager.IsTorchStack(stack);

    bool InCavesMode => Colony?.Buildings.Find(b => b.BuildingId == hutId)?.ExploreMode == ExploreModes.Caves;

    /// <summary>
    /// Caves mode (0.210.1, Aaron): hurt, it goes home and rests; it tops up torches and ladders at its hut; then it
    /// goes on with the nearest cave. False when there is no cave work, so it explores the land (and finds caves).
    /// </summary>
    bool PlanCave(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage)
    {
        var m = manager!;
        var cfg = m.Config;
        float health = ColonyManager.HealthShare(entity);
        if (health < cfg.CaveFleeHealth) fled = true;
        else if (health >= cfg.CaveReturnHealth) fled = false;
        if (fled)
        {
            if (entity.Pos.AsBlockPos.DistanceTo(hut.HutPos) <= 6)
            {
                SetStatus("cave-resting");
                return false;
            }
            caveHome = true;
            SetStatus("cave-fleeing");
            workRange = 3f;
            m.Diary(citizen, "hurt in a cave, heading home");
            return GoWork(hut.HutPos);
        }
        // The last goal could not be reached: count it as seen, so the search moves on.
        if (lastCaveGoal != null && IsUnreachable(lastCaveGoal))
        {
            long cell = ColonyManager.CaveCellOf(lastCaveGoal);
            if (!hut.CaveSeen.Contains(cell)) hut.CaveSeen.Add(cell);
            hut.CaveSpots.RemoveAll(s => s.Equals(lastCaveGoal));
            lastCaveGoal = null;
        }
        if (hut.CaveSpots.Count == 0 && !m.IsUnderRoof(entity.Pos.AsBlockPos))
        {
            SetStatus("cave-none");
            return false;
        }
        int torches = m.PackCount(citizen, ColonyManager.IsTorchStack), ladders = m.PackCount(citizen, ColonyManager.IsLadderStack);
        bool atHome = entity.Pos.AsBlockPos.DistanceTo(hut.HutPos) <= 24;
        int torchesStored = m.CountItems(storage, ColonyManager.IsTorchStack), laddersStored = m.CountItems(storage, ColonyManager.IsLadderStack);
        int wantLadders = System.Math.Max(cfg.CaveLaddersCarried, m.CaveLaddersShort(hut));
        if (torches + torchesStored < cfg.CaveTorchesCarried || ladders + laddersStored < wantLadders)
            m.EnsureCaveSupplies(colony, hut, System.Math.Max(0, cfg.CaveTorchesCarried - torches - torchesStored), System.Math.Max(0, wantLadders - ladders - laddersStored));
        if (!m.PackFull(citizen) && (torches < cfg.CaveTorchesMin || atHome && torches < cfg.CaveTorchesCarried) && torchesStored > 0
            && storage.FirstOrDefault(c => c.Inventory.Any(s => ColonyManager.IsTorchStack(s.Itemstack))) is { } torchChest)
            return FetchSupplies(torchChest.Pos, ColonyManager.IsTorchStack, cfg.CaveTorchesCarried - torches);
        if (!m.PackFull(citizen) && atHome && ladders < wantLadders && laddersStored > 0
            && storage.FirstOrDefault(c => c.Inventory.Any(s => ColonyManager.IsLadderStack(s.Itemstack))) is { } ladderChest)
            return FetchSupplies(ladderChest.Pos, ColonyManager.IsLadderStack, wantLadders - ladders);
        if (torches < cfg.CaveTorchesMin)
        {
            SetStatus("cave-torches");
            return false;
        }
        cave = m.NextCaveJob(colony, hut, citizen, entity.Pos.AsBlockPos, IsUnreachable);
        if (cave == null)
        {
            SetStatus("cave-none");
            return false;
        }
        lastCaveGoal = cave.Stand.Copy();
        bool inside = m.IsUnderRoof(entity.Pos.AsBlockPos);
        SetStatus(cave.Kind == ColonyManager.CaveWork.Ladders ? "cave-ladders" : inside ? "cave-exploring" : "cave-going");
        workRange = 1.5f;
        return GoWork(cave.Stand);
    }

    protected override bool PlanWork(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage)
    {
        trip = Trip.None;
        ruin = false;
        cave = null;
        caveHome = false;
        var m = manager!;
        // Field notes go to the Archive first.
        if (m.PackCount(citizen, ColonyManager.IsFieldNotes) > 0 && m.NearestArchive(colony, hut.HutPos) is { } archive)
        {
            trip = Trip.Deliver;
            archiveId = archive.BuildingId;
            SetStatus("trip-delivering");
            workRange = 3f;
            return GoWork(archive.HutPos);
        }
        // Then a field trip, with a parchment to write on.
        if (m.FieldTripFor(colony, citizen) is { } next)
        {
            if (m.PackCount(citizen, ColonyManager.IsParchment) > 0)
            {
                trip = Trip.Study;
                tripId = next.TripId;
                SetStatus("trip-going");
                workRange = 4f;
                return GoWork(ColonyManager.TripPos(next));
            }
            foreach (var chest in storage)
            {
                foreach (var slot in chest.Inventory)
                {
                    if (!slot.Empty && ColonyManager.IsParchment(slot.Itemstack)) return FetchSupplies(chest.Pos, ColonyManager.IsParchment, 2);
                }
            }
            if (m.CodeInWarehouse(colony, ColonyManager.IsParchment) is { } code) m.EnsureCraftRequest(colony, hut, code, 2);
            SetStatus("trip-parchment");
            // Explores meanwhile.
        }
        // Hurt in Caves mode: home first, before anything else.
        if (hut.ExploreMode == ExploreModes.Caves && (fled || ColonyManager.HealthShare(entity) < m.Config.CaveFleeHealth))
            return PlanCave(colony, citizen, hut, storage);
        // Ruins nearby (0.210.0, Aaron): dig them out and break the loot vessels, loot goes home with it.
        if (!m.PackFull(citizen) && m.RuinJob(colony, entity.Pos.AsBlockPos, IsUnreachable) is { } job)
        {
            ruin = true;
            SetStatus("explorer-ruins");
            workRange = 3f;
            return GoWork(job);
        }
        if (hut.ExploreMode == ExploreModes.Caves && PlanCave(colony, citizen, hut, storage)) return true;
        if (fled) return false;
        var spot = manager!.NextExploreSpot(colony, hut, entity.Pos.XYZ, IsUnreachable);
        if (spot == null)
        {
            SetStatus("explored-all");
            return false;
        }
        SetStatus("exploring");
        workRange = 3f;
        return GoWork(spot);
    }

    /// <summary>The spot to stand on; a spot that was out of sight gets its real height once its land loads.</summary>
    protected override Vec3d WalkGoal()
    {
        if (trip == Trip.Deliver || ruin || cave != null || caveHome) return target.ToVec3d().Add(0.5, 0, 0.5);
        var ba = entity.World.BlockAccessor;
        if (ba.GetChunkAtBlockPos(target) != null)
        {
            target.Y = ba.GetTerrainMapheightAt(target) + 1;
            // A far square that turns out to be a lake or the sea (0.211.1): it counts as seen from the shore, and
            // the goal is the water's surface, never the lake bed.
            if (manager!.IsUnderWater(target))
            {
                if (Colony?.Buildings.Find(b => b.BuildingId == hutId) is { } hut) manager.MarkExplored(hut, target);
                MarkUnreachable(target);
                int top = target.Y;
                var up = target.Copy();
                while (up.Y < top + 64 && ba.GetBlock(up, BlockLayersAccess.Fluid).Id != 0) up.Y++;
                return new Vec3d(target.X + 0.5, up.Y, target.Z + 0.5);
            }
        }
        return target.ToVec3d().Add(0.5, 0, 0.5);
    }

    /// <summary>Looking around, not working with the hands.</summary>
    protected override string WorkAnimation(ItemSlot? hand) => trip == Trip.Study ? "interactstatic" : ruin ? "breakhand" : "idle";

    protected override void DoWork(Colony colony, CitizenRecord citizen, Building hut)
    {
        var m = manager!;
        switch (trip)
        {
            case Trip.Deliver:
                if (colony.Buildings.Find(b => b.BuildingId == archiveId) is { } archive) m.DeliverFieldNotes(colony, citizen, archive);
                return;
            case Trip.Study:
                if (colony.FieldTrips.Find(t => t.TripId == tripId) is { } onTrip) m.StudyFieldTrip(colony, citizen, onTrip);
                return;
        }
        if (caveHome) return;
        if (cave != null)
        {
            if (cave.Kind == ColonyManager.CaveWork.Ladders)
            {
                if (!m.HangCaveLadders(colony, hut, citizen, cave)) MarkUnreachable(cave.Stand);
            }
            else
            {
                long here = ColonyManager.CaveCellOf(entity.Pos.AsBlockPos);
                if (!hut.CaveSeen.Contains(here)) hut.CaveSeen.Add(here);
                m.LookInCave(colony, hut, citizen, cave.Stand);
            }
            lastCaveGoal = null;
            return;
        }
        if (ruin)
        {
            m.WorkRuin(colony, hut, citizen, target);
            return;
        }
        WalkGoal(); // the height of a far spot is only known once there
        m.Explore(colony, hut, target);
    }

    protected override string DescribeWork()
    {
        if (trip == Trip.Deliver) return Lang.Get("createacolony:activity-explorer-deliver");
        if (trip == Trip.Study && Colony?.FieldTrips.Find(t => t.TripId == tripId) is { } onTrip)
            return Lang.Get("createacolony:activity-explorer-trip", ColonyManager.TripTitle(onTrip));
        if (caveHome) return Lang.Get("createacolony:activity-explorer-cave-home");
        if (cave != null) return Lang.Get(cave.Kind == ColonyManager.CaveWork.Ladders ? "createacolony:activity-explorer-cave-ladders" : "createacolony:activity-explorer-cave");
        if (ruin) return Lang.Get("createacolony:activity-explorer-ruins");
        return Lang.Get("createacolony:activity-explorer-look");
    }
}
