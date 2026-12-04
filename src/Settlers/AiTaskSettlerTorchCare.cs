using System.Collections.Generic;
using CreateAColony.Colonies;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CreateAColony.Settlers;

/// <summary>
/// Any grown settler with nothing else to do looks after the colony's torches (Aaron, 0.212.4): a torch in a
/// building that went out is lit again, and one that burned out gets a fresh torch from the settler's pack. With no
/// torch on it, the settler first walks to the nearest chest that has torches (the warehouse or any hut) and takes
/// a few to keep. Before this only the Courier did it, as its very last job, and it never got that far.
/// The rules for which torches count are in ColonyManager.Torches.cs.
/// </summary>
public class AiTaskSettlerTorchCare : SettlerTaskBase
{
    const long CheckMs = 10_000;
    const long UnreachableForgetMs = 180_000;

    BlockPos torch = new(0);
    BlockPos? chest;
    BlockPos target = new(0);
    long nextCheckMs;
    bool walking;
    readonly Dictionary<BlockPos, long> unreachable = new();

    public AiTaskSettlerTorchCare(EntityAgent entity, JsonObject taskConfig, JsonObject aiConfig) : base(entity, taskConfig, aiConfig) { }

    public override bool ShouldExecute()
    {
        if (manager == null || !manager.Config.SettlersTendTorches || entity.World.ElapsedMilliseconds < nextCheckMs) return false;
        nextCheckMs = entity.World.ElapsedMilliseconds + CheckMs + entity.World.Rand.Next(4000);
        if (Colony is not { } colony || Citizen is not { } citizen || citizen.IsDowned || citizen.IsChild || citizen.Visitor
            || CalledToArms || manager.FleeingFrom(entity) != null) return false;
        if (manager.FindTorchToTend(colony, citizen, entity, AiTaskSettlerCourier.TorchesTaken, IsUnreachable) is not { } job) return false;
        torch = job.Torch.Copy();
        chest = job.Chest?.Copy();
        AiTaskSettlerCourier.TorchesTaken.Add(torch);
        return true;
    }

    bool IsUnreachable(BlockPos pos)
    {
        if (!unreachable.TryGetValue(pos, out long until)) return false;
        if (entity.World.ElapsedMilliseconds < until) return true;
        unreachable.Remove(pos);
        return false;
    }

    void Head(BlockPos to, float near)
    {
        target = to;
        walking = entity.Pos.XYZ.DistanceTo(to.ToVec3d().Add(0.5, 0.5, 0.5)) > near + 0.5f;
        if (walking) WalkTo(to.ToVec3d().Add(0.5, 0, 0.5), near);
    }

    public override void StartExecute()
    {
        base.StartExecute();
        if (chest != null) Head(chest, 1.5f);
        else Head(torch, 2.5f); // a torch may hang high on a wall: near enough to reach up to it
    }

    public override bool ContinueExecute(float dt)
    {
        if (Colony is not { } colony || Citizen is not { } citizen) return false;
        if (walking)
        {
            if (PathFailed)
            {
                unreachable[target.Copy()] = entity.World.ElapsedMilliseconds + UnreachableForgetMs;
                return false;
            }
            if (!Arrived)
            {
                KeepWalking();
                return true;
            }
            StopWalking();
            walking = false;
        }
        if (chest != null)
        {
            bool got = entity.World.BlockAccessor.GetBlockEntity(chest) is BlockEntityContainer box && manager!.TakeSpareTorches(colony, citizen, box);
            if (!got)
            {
                unreachable[chest.Copy()] = entity.World.ElapsedMilliseconds + UnreachableForgetMs;
                return false;
            }
            chest = null;
            Head(torch, 2.5f);
            return true;
        }
        if (manager!.RelightTorch(colony, citizen, torch)) manager.NoteTorchTended(colony, citizen, torch);
        nextCheckMs = entity.World.ElapsedMilliseconds + 2000;
        return false;
    }

    public override void FinishExecute(bool cancelled)
    {
        AiTaskSettlerCourier.TorchesTaken.Remove(torch);
        base.FinishExecute(cancelled);
    }

    protected override bool CountsForWillpower => false;

    public override string Describe(Colony colony, CitizenRecord citizen) =>
        Lang.Get(chest != null ? "createacolony:activity-torch-fetch-spare" : "createacolony:activity-torch-tend");
}
