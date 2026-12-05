using CreateAColony.Colonies;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CreateAColony.Settlers;

/// <summary>
/// The militia in a raid (0.214.0, ColonyManager.MilitiaRaids.cs): a settler with no weapon first fetches a spare one
/// from the Warehouse or the Town Hall's storage, then all gather beside the Town Hall. A raider that comes within
/// MilitiaEngageRadius of the settler (or of the Town Hall) is handed to AiTaskSettlerDefend to fight. When the raid
/// ends, or the settler is badly hurt, the task ends and work (or rest) goes on.
/// </summary>
public class AiTaskSettlerMilitia : SettlerTaskBase
{
    const long LookMs = 1000;

    BlockPos? weaponChest;
    bool gathering;
    long nextLookMs;

    protected override bool CanGiveUp => false;

    public AiTaskSettlerMilitia(EntityAgent entity, JsonObject taskConfig, JsonObject aiConfig) : base(entity, taskConfig, aiConfig) { }

    public override bool ShouldExecute() =>
        manager != null && Colony is { } colony && Citizen is { } citizen && manager.FleeState(entity) == null
        && manager.MilitiaCalled(colony, citizen, entity);

    public override void StartExecute()
    {
        base.StartExecute();
        nextLookMs = 0;
        Plan();
    }

    /// <summary>A weapon first, then the Town Hall.</summary>
    void Plan()
    {
        var m = manager!;
        var colony = Colony!;
        var citizen = Citizen!;
        weaponChest = null;
        gathering = false;
        if (m.CivilianWeapon(citizen, AiTaskSettlerEat.ToolInHand(entity)) == null && m.SpareRaidWeaponChest(colony) is { } chest)
        {
            weaponChest = chest.Pos.Copy();
            WalkTo(chest.Pos.ToVec3d().Add(0.5, 0, 0.5), 2f);
            return;
        }
        gathering = true;
        WalkTo(m.MilitiaGatherSpot(colony), 4f);
    }

    public override bool ContinueExecute(float dt)
    {
        var m = manager!;
        if (Colony is not { } colony || Citizen is not { } citizen || !m.MilitiaCalled(colony, citizen, entity)) return false;
        // Sent at a raider: AiTaskSettlerDefend (higher up) fights it.
        if (m.FleeState(entity) != null) return false;

        if (weaponChest != null)
        {
            if (Arrived || PathFailed)
            {
                StopWalking();
                if (entity.World.BlockAccessor.GetBlockEntity(weaponChest) is BlockEntityContainer chest && Arrived) m.TakeRaidWeapon(colony, citizen, chest);
                Plan();
                return true;
            }
            KeepWalking();
            return true;
        }

        if (entity.World.ElapsedMilliseconds >= nextLookMs)
        {
            nextLookMs = entity.World.ElapsedMilliseconds + LookMs;
            double r = m.Config.MilitiaEngageRadius;
            var raider = m.RaiderNear(colony, entity.Pos.XYZ, r) ?? m.RaiderNear(colony, m.MilitiaGatherSpot(colony), r);
            if (raider != null)
            {
                m.EngageRaider(colony, citizen, entity, raider);
                return false;
            }
        }
        if (Arrived || PathFailed)
        {
            StopWalking();
            return true;
        }
        KeepWalking();
        return true;
    }

    public override string Describe(Colony colony, CitizenRecord citizen) =>
        Lang.Get(weaponChest != null ? "createacolony:activity-militia-weapon"
            : gathering && !Arrived ? "createacolony:activity-militia-gathering" : "createacolony:activity-militia-waiting");
}
