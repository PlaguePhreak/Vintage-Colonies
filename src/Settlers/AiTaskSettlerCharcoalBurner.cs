using System;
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
/// A charcoal burner works from the Charcoal Burner's Hut (ColonyManager.Charcoal.cs). In order: it opens a pit that
/// has burnt out and takes the charcoal home; then, while the colony is short of charcoal, it fetches firewood and
/// builds and lights a new pit at a free spot. It digs with a shovel. Firewood comes from the hut storage, which
/// couriers fill from the warehouse (and the Forester's Hut, if it splits firewood).
/// </summary>
public class AiTaskSettlerCharcoalBurner : AiTaskSettlerWorker
{
    enum Work { None, Build, Open, Start, Dig, Stack, Shrink, Cover, Patch }

    Work work;
    CharcoalPit? pit;
    Vec3d? stand;
    BlockPos? hole;
    (int W, int D) size;

    public AiTaskSettlerCharcoalBurner(EntityAgent entity, JsonObject taskConfig, JsonObject aiConfig) : base(entity, taskConfig, aiConfig) { }

    protected override string Job => Jobs.CharcoalBurner;
    protected override string HutType => BuildingTypes.CharcoalBurner;
    protected override EnumTool Tool => EnumTool.Shovel;
    protected override ItemMatch Stock => _ => false;
    protected override float WorkSeconds => work is Work.Dig or Work.Stack or Work.Cover or Work.Patch or Work.Start
        ? manager!.Config.CharcoalBlockSeconds : manager!.Config.CharcoalWorkSeconds;

    /// <summary>It keeps the firewood for its next pit.</summary>
    protected override bool AlsoKeeps(ItemStack stack) => ColonyManager.IsFirewood(stack);

    /// <summary>It stands beside the pit, never on it, since the pit gets dug out and covered.</summary>
    protected override Vec3d WalkGoal() => stand ?? base.WalkGoal();

    protected override bool PlanWork(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage)
    {
        var m = manager!;
        work = Work.None;
        pit = null;
        workRange = 3f;
        var pits = m.CharcoalPitsOf(colony, hut);

        // A pit that has burnt out comes first, so the charcoal is not left lying in the ground.
        var done = pits.FirstOrDefault(p => m.CharcoalPitDone(p) && !IsUnreachable(p.Pos));
        if (done != null)
        {
            work = Work.Open;
            pit = done;
            SetStatus("charcoal-opening");
            return GoTo(done, done.LitPos ?? done.Pos);
        }

        // A burnt-out pit it cannot get to right now (0.212.6): say so, not "waiting for the pits to burn".
        if (pits.Any(p => m.CharcoalPitDone(p)))
        {
            SetStatus("unreachable");
            return false;
        }

        // A gap in a burning pit's cover is filled at once (0.214.0), so it stays sealed.
        foreach (var burning in pits.Where(p => p.Stage == 1))
        {
            if (m.PitHole(burning) is not { } gap || IsUnreachable(gap)) continue;
            work = Work.Patch;
            pit = burning;
            hole = gap;
            SetStatus("charcoal-patching");
            return GoTo(burning, gap);
        }

        // A pit under way (0.214.0): dug, stacked and covered block by block.
        if (pits.FirstOrDefault(p => p.Stage >= 2) is { } busy)
        {
            if (IsUnreachable(busy.Pos))
            {
                SetStatus("charcoal-cannot-reach");
                return false;
            }
            pit = busy;
            var cell = m.PitNextCell(busy) ?? busy.Pos;
            if (IsUnreachable(cell))
            {
                SetStatus("charcoal-cannot-reach");
                return false;
            }
            if (busy.Stage == 2)
            {
                work = Work.Dig;
                SetStatus("charcoal-digging");
                return GoTo(busy, cell);
            }
            if (busy.Stage == 4)
            {
                work = Work.Cover;
                SetStatus("charcoal-covering");
                return GoTo(busy, cell);
            }
            int perPile = m.FirewoodPerPile();
            if (m.PackCount(citizen, ColonyManager.IsFirewood) >= perPile)
            {
                work = Work.Stack;
                SetStatus("charcoal-stacking");
                return GoTo(busy, cell);
            }
            var woodChest = storage.FirstOrDefault(c => !IsUnreachable(c.Pos) && c.Inventory.Any(s => !s.Empty && ColonyManager.IsFirewood(s.Itemstack)));
            if (woodChest != null && !m.PackFull(citizen))
            {
                SetStatus("charcoal-fetching-wood");
                return FetchSupplies(woodChest.Pos, ColonyManager.IsFirewood, perPile * 8);
            }
            double now = entity.World.Calendar.TotalHours;
            if (busy.WaitingSince <= 0) busy.WaitingSince = now;
            m.EnsureCraftRequest(colony, hut, "game:firewood", perPile * 4);
            // Waited long enough: light what is stacked (Aaron: a small pit now rather than none).
            if (now - busy.WaitingSince >= m.Config.CharcoalWaitHours && busy.Done >= 2)
            {
                work = Work.Shrink;
                SetStatus("charcoal-stacking");
                return GoTo(busy, cell);
            }
            SetStatus("charcoal-waiting-wood");
            return false;
        }

        if (pits.Count == 0)
        {
            SetStatus("charcoal-no-spot");
            return false;
        }
        if (m.CharcoalStock(colony, hut, citizen) >= m.CharcoalWant(colony))
        {
            SetStatus("charcoal-stocked");
            return false;
        }
        var free = pits.FirstOrDefault(p => p.Stage == 0 && !IsUnreachable(p.Pos));
        if (free == null)
        {
            // 0.214.0 (test 5): a pit it cannot get to is not "burning".
            SetStatus(pits.Any(p => p.Stage == 0) ? "charcoal-cannot-reach" : "charcoal-burning");
            return false;
        }

        if (m.Config.CharcoalPitBySize)
        {
            // Sized to need (Aaron, 3 Dec): as many piles as the charcoal short, as far as the firewood goes.
            if (m.PitSizeFor(colony, hut, citizen) is { } want)
            {
                work = Work.Start;
                pit = free;
                size = want;
                SetStatus("charcoal-digging");
                return GoTo(free, free.Pos);
            }
            int onePile = m.FirewoodPerPile() - m.BurnerFirewood(colony, hut, citizen);
            if (onePile > 0) m.EnsureCraftRequest(colony, hut, "game:firewood", m.FirewoodPerPile() * 2);
            SetStatus("charcoal-needs-wood");
            return false;
        }

        int need = m.FirewoodPerPit();
        int have = m.PackCount(citizen, ColonyManager.IsFirewood);
        if (have >= need)
        {
            work = Work.Build;
            pit = free;
            SetStatus("charcoal-building");
            return GoTo(free, free.Pos);
        }
        var chest = storage.FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && ColonyManager.IsFirewood(s.Itemstack)));
        if (chest != null && !m.PackFull(citizen))
        {
            SetStatus("charcoal-fetching-wood");
            return FetchSupplies(chest.Pos, ColonyManager.IsFirewood, need - have);
        }
        m.EnsureCraftRequest(colony, hut, "game:firewood", need - have);
        SetStatus("charcoal-needs-wood");
        return false;
    }

    /// <summary>
    /// Walks to the ground beside the pit, on the edge nearest the block it works on, never onto the pit (it gets dug
    /// out and covered). Its reach covers the whole pit from the edge.
    /// </summary>
    bool GoTo(CharcoalPit target, BlockPos cell)
    {
        var ba = entity.World.BlockAccessor;
        stand = null;
        int w = Math.Max(1, target.Width);
        int half = (w - 1) / 2, rest = w / 2;
        workRange = 3f + w + Math.Max(1, target.Width > 0 ? target.Depth : target.Dug.Count);
        double best = double.MaxValue;
        for (int dx = -half - 1; dx <= rest + 1; dx++)
        for (int dz = -half - 1; dz <= rest + 1; dz++)
        {
            if (dx >= -half && dx <= rest && dz >= -half && dz <= rest) continue;
            var feet = target.Pos.AddCopy(dx, 1, dz);
            if (ba.GetBlock(feet).CollisionBoxes?.Length > 0 || ba.GetBlock(feet.UpCopy()).CollisionBoxes?.Length > 0) continue;
            if (!(ba.GetBlock(feet.DownCopy()).CollisionBoxes?.Length > 0)) continue;
            double dist = feet.DistanceSqTo(cell.X, cell.Y, cell.Z);
            if (dist >= best) continue;
            best = dist;
            stand = feet.ToVec3d().Add(0.5, 0, 0.5);
        }
        return GoWork(cell);
    }

    protected override void DoWork(Colony colony, CitizenRecord citizen, Building hut)
    {
        var m = manager!;
        if (pit == null) return;
        if (Hand is { } hand && HoldsTool) m.WearTool(entity, hand);
        if (work == Work.Build)
        {
            if (!m.BuildCharcoalPit(colony, hut, citizen, pit)) MarkUnreachable(pit.Pos);
        }
        else if (work == Work.Start)
        {
            if (m.StartPit(colony, hut, citizen, pit, size.W, size.D)) m.DigPitBlock(colony, citizen, pit);
            else MarkUnreachable(pit.Pos);
        }
        else if (work == Work.Dig) m.DigPitBlock(colony, citizen, pit);
        else if (work == Work.Stack) m.StackPitPile(colony, citizen, pit);
        else if (work == Work.Shrink) m.ShrinkPit(colony, citizen, pit);
        else if (work == Work.Cover) m.CoverPitBlock(colony, citizen, pit);
        else if (work == Work.Patch && hole != null) m.PatchPit(colony, pit, hole);
        else if (work == Work.Open)
        {
            m.OpenCharcoalPit(colony, hut, citizen, pit);
        }
        work = Work.None;
    }

    protected override string DescribeWork() => work switch
    {
        Work.Build => Lang.Get("createacolony:activity-charcoalburner-build"),
        Work.Open => Lang.Get("createacolony:activity-charcoalburner-open"),
        Work.Start or Work.Dig => Lang.Get("createacolony:activity-charcoalburner-dig"),
        Work.Stack or Work.Shrink => Lang.Get("createacolony:activity-charcoalburner-stack"),
        Work.Cover => Lang.Get("createacolony:activity-charcoalburner-cover"),
        Work.Patch => Lang.Get("createacolony:activity-charcoalburner-patch"),
        _ => Lang.Get("createacolony:activity-charcoalburner-idle")
    };
}
