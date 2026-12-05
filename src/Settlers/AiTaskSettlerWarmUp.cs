using CreateAColony.Colonies;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;

namespace CreateAColony.Settlers;

/// <summary>
/// A freezing settler (ColonyManager.Cold.cs, cold for hours) stops what it does and goes to warm up: at its home's
/// fire pit, which the family lights for it, else at the nearest burning fire on the colony's land, else at home.
/// It stays until it is warm, then goes back to work, so on the coldest days work comes in short shifts. With no
/// fire to be found it gives up after a while and tries again later. Guards stay at their post.
/// </summary>
public class AiTaskSettlerWarmUp : SettlerTaskBase
{
    const long CheckMs = 3_000;
    long nextCheckMs;
    double startHours;
    bool there;
    bool foundFire;

    public AiTaskSettlerWarmUp(EntityAgent entity, JsonObject taskConfig, JsonObject aiConfig) : base(entity, taskConfig, aiConfig) { }

    public override bool ShouldExecute()
    {
        if (manager == null || entity.World.ElapsedMilliseconds < nextCheckMs) return false;
        nextCheckMs = entity.World.ElapsedMilliseconds + CheckMs;
        return Colony != null && Citizen is { } citizen && manager.NeedsWarmth(citizen) && !Interrupted(citizen);
    }

    bool Interrupted(CitizenRecord citizen) =>
        manager!.FleeingFrom(entity) != null || CalledToArms
        || (citizen.Saturation >= 0 && citizen.Saturation < manager.Config.SaturationMax * 0.1f);

    public override void StartExecute()
    {
        base.StartExecute();
        there = false;
        foundFire = false;
        startHours = entity.World.Calendar.TotalHours;
        var spot = manager!.WarmSpot(Colony!, Citizen!, entity);
        WalkTo(spot.ToVec3d().Add(0.5, 0, 0.5), 2.5f);
    }

    public override bool ContinueExecute(float dt)
    {
        var colony = Colony;
        var citizen = Citizen;
        if (colony == null || citizen == null || citizen.IsDowned || Interrupted(citizen)) return false;
        double hours = entity.World.Calendar.TotalHours - startHours;
        if (!there)
        {
            if (!Arrived && !PathFailed)
            {
                KeepWalking();
                return hours < manager!.Config.ColdWarmUpMaxHours;
            }
            StopWalking();
            there = true;
        }
        if (manager!.WarmBy(colony, citizen, entity)) foundFire = true;
        if (manager.WarmEnough(citizen)) return false;
        // No fire here after a good wait: back to work, and try again later.
        if (!foundFire && hours > 1) return false;
        return hours < manager.Config.ColdWarmUpMaxHours;
    }

    public override void FinishExecute(bool cancelled)
    {
        if (Citizen is { } citizen) manager?.StopWarming(citizen, foundFire);
        base.FinishExecute(cancelled);
    }

    protected override bool CountsForWillpower => false;

    public override string Describe(Colony colony, CitizenRecord citizen) =>
        Lang.Get(there && foundFire ? "createacolony:activity-warming" : "createacolony:activity-warming-going");
}
