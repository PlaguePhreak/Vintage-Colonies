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
/// A forester works from a Forester's Hut: it fells the trees around the hut, nearest first, with an
/// axe, and plants a tree seed or sapling where each one stood, so the forest grows back. It clears wild
/// bushes near the hut too, which give sticks.
/// </summary>
public class AiTaskSettlerForester : AiTaskSettlerWorker
{
    public AiTaskSettlerForester(EntityAgent entity, JsonObject taskConfig, JsonObject aiConfig) : base(entity, taskConfig, aiConfig) { }

    protected override string Job => Jobs.Forester;
    protected override string HutType => BuildingTypes.Forester;
    protected override EnumTool Tool => EnumTool.Axe;
    protected override ItemMatch Stock => ColonyManager.IsTreeSeed;
    protected override float WorkSeconds => planting ? 2f : clearingBush || byHand ? manager!.Config.ForesterSecondsPerBush : manager!.Config.ForesterSecondsPerTree;

    /// <summary>True while the work is a bush, not a tree.</summary>
    bool clearingBush;
    /// <summary>0.215.0 (test 6, bug 3): breaking leaves by hand, with no axe yet.</summary>
    bool byHand;
    /// <summary>0.215.0 (bug 3): planting a spare seed near other trees.</summary>
    bool planting;

    protected override bool WorkNeedsTool => !byHand && !planting;

    /// <summary>
    /// No axe yet (0.215.0, test 6, bug 3, Aaron): it breaks leaves by hand for sticks and tree seeds, as a player does,
    /// and plants its spare seeds near other trees, while the axe it asked for is made.
    /// </summary>
    protected override bool PlanWithoutTool(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage)
    {
        var m = manager!;
        m.EnsureTreeSeedRequest(colony, hut, citizen);
        byHand = planting = clearingBush = false;
        if (PlanPlanting(colony, citizen, hut)) return true;
        if (m.FindHandLeaves(colony, hut, entity.Pos.XYZ, IsUnreachable) is { } leaves)
        {
            byHand = true;
            workRange = 2.5f;
            SetStatus("forester-by-hand");
            return GoWork(leaves);
        }
        if (!m.StillSearching(hut, "trees") && m.FindTree(colony, hut, IsUnreachable) == null) m.ForesterGoFurther(hut);
        return false;
    }

    /// <summary>A spare seed of a "Plant more of" kind goes in the ground near other trees (bug 3).</summary>
    bool PlanPlanting(Colony colony, CitizenRecord citizen, Building hut)
    {
        if (manager!.PlantSpotNearTrees(colony, hut, citizen, IsUnreachable) is not { } spot) return false;
        planting = true;
        workRange = 2.5f;
        SetStatus("forester-planting");
        return GoWork(spot);
    }

    protected override bool PlanWork(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage)
    {
        byHand = planting = false;
        manager!.EnsureTreeSeedRequest(colony, hut, citizen);
        if (PlanPlanting(colony, citizen, hut)) return true;
        var tree = manager!.FindTree(colony, hut, IsUnreachable);
        var bush = manager.FindBush(colony, hut, IsUnreachable);
        // Whichever is nearer the hut, so the bushes around it get cleared as the forest is worked.
        if (bush != null && (tree == null || bush.DistanceSqTo(hut.HutPos.X, hut.HutPos.Y, hut.HutPos.Z) < tree.DistanceSqTo(hut.HutPos.X, hut.HutPos.Y, hut.HutPos.Z)))
        {
            clearingBush = true;
            SetStatus("clearing-bushes");
            return GoWork(bush);
        }
        if (tree == null && !manager.StillSearching(hut, "trees") && manager.ForesterGoFurther(hut))
        {
            // The trees near the hut are gone: it looks further out (note 114).
            SetStatus("forester-further");
            return false;
        }
        if (tree == null)
        {
            SetStatus(manager.StillSearching(hut, "trees") || manager.StillSearching(hut, "bushes") ? "searching" : "no-trees");
            return false;
        }
        clearingBush = false;
        SetStatus("felling");
        return GoWork(tree);
    }

    protected override void DoWork(Colony colony, CitizenRecord citizen, Building hut)
    {
        if (planting)
        {
            planting = false;
            if (!manager!.PlantMoreAt(colony, hut, citizen, target)) MarkUnreachable(target);
            return;
        }
        if (byHand)
        {
            byHand = false;
            if (!manager!.ClearLeavesByHand(colony, hut, citizen, entity, target)) MarkUnreachable(target);
            return;
        }
        var axe = Hand;
        if (axe == null || !HoldsTool) return;
        if (clearingBush)
        {
            manager!.ClearBush(colony, hut, citizen, entity, target, axe);
            SyncHand();
            return;
        }
        string? wood = manager!.FellTree(colony, hut, citizen, entity, target, axe);
        SyncHand(); // an axe that broke on the last log must vanish from the model too
        // The Replanting tab decides what goes on the stump and what is planted beside it (0.215.0).
        if (wood != null || entity.World.BlockAccessor.GetBlock(target).Id == 0) manager.Replant(colony, citizen, target, wood, hut);
        if (wood != null) manager.PlantSpareSeed(colony, citizen, target, wood, hut);
    }

    protected override string DescribeWork() => Lang.Get(planting ? "createacolony:activity-forester-plant" : byHand ? "createacolony:activity-forester-hand"
        : clearingBush ? "createacolony:activity-forester-bush" : "createacolony:activity-forester-fell");
}
