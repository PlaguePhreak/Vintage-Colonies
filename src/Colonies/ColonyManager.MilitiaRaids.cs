using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CreateAColony.Colonies;

/// <summary>
/// The militia stands up in a raid (0.214.0, Aaron, test 5: "it would be nice if the colony militia would stand up to
/// fight"). With the colony's "Militia fights raids" switch on, every grown, healthy settler with a weapon gathers at
/// the Town Hall when a raid comes and fights the raiders that come near, beside the guards. One with no weapon fetches
/// a spare one from the Warehouse or the Town Hall first. Children, the Healer and badly hurt settlers hide as before.
/// The fighting itself is AiTaskSettlerDefend; the gathering is AiTaskSettlerMilitia.
/// </summary>
public partial class ColonyManager
{
    /// <summary>Settlers sent at a raider by the militia, by entity id, so the Support allies switch does not hold them back.</summary>
    readonly HashSet<long> militiaEngaged = new();

    /// <summary>The colony's "Militia fights raids" switch (Colony militia tab).</summary>
    public bool MilitiaFightsRaids(Colony colony) => colony.MilitiaFightsRaids ?? Config.MilitiaFightsRaids;

    /// <summary>A spare weapon in the common stores, as GiveSpareWeapons hands them out.</summary>
    bool IsSpareRaidWeapon(ItemStack s) => IsWeapon(s) && s.Collectible.Tool != EnumTool.Knife;

    /// <summary>
    /// True when this settler stands up in the raid going on now: the switch is on, it is grown, not a guard (guards
    /// fight anyway), not the Healer, not a visitor, not badly hurt, and it has a weapon or a spare one is in the stores.
    /// </summary>
    public bool MilitiaCalled(Colony colony, CitizenRecord citizen, EntityAgent? settler = null)
    {
        if (!MilitiaFightsRaids(colony) || RaidOn(colony) is not { Fleeing: false, Resting: false }) return false;
        if (!citizen.Alive || citizen.IsDowned || citizen.IsChild || citizen.Visitor || citizen.WaitingForRoom) return false;
        if (citizen.JobCode is Jobs.Guard or Jobs.Healer) return false;
        settler ??= sapi.World.GetEntityById(citizen.EntityId) as EntityAgent;
        if (settler == null || !settler.Alive) return false;
        if (settler.GetBehavior<EntityBehaviorHealth>() is { } hp && hp.Health < hp.MaxHealth * Config.RecoverBelowHealth) return false;
        return CivilianWeapon(citizen, Settlers.AiTaskSettlerEat.ToolInHand(settler)) != null || SpareRaidWeaponChest(colony) != null;
    }

    /// <summary>A chest in the Warehouse or the Town Hall's storage holding a spare weapon, or null.</summary>
    public BlockEntityContainer? SpareRaidWeaponChest(Colony colony) =>
        CommonStores(colony).FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && IsSpareRaidWeapon(s.Itemstack)));

    /// <summary>Takes a spare weapon (a spear first) from this chest into the settler's pack. True when it got one.</summary>
    public bool TakeRaidWeapon(Colony colony, CitizenRecord citizen, BlockEntityContainer chest)
    {
        var list = new List<BlockEntityContainer> { chest };
        var weapon = TakeItems(list, s => IsSpareRaidWeapon(s) && s.Collectible.Tool == EnumTool.Spear, 1) ?? TakeItems(list, IsSpareRaidWeapon, 1);
        if (weapon == null) return false;
        string name = weapon.GetName();
        if (AddToPack(colony, citizen, weapon) > 0) LogEvent(colony, "event-spare-weapon", citizen.Name, name);
        if (weapon.StackSize > 0) PutBack(list, weapon);
        return true;
    }

    /// <summary>Where the militia gathers: beside the Town Hall (Aaron's answer).</summary>
    public Vec3d MilitiaGatherSpot(Colony colony) => colony.TownHallPos.ToVec3d().Add(0.5, 1, 0.5);

    /// <summary>The nearest live raider within this many blocks of a spot, or null.</summary>
    public Entity? RaiderNear(Colony colony, Vec3d at, double radius)
    {
        if (RaidOn(colony) is not { } raid) return null;
        Entity? best = null;
        double bestSq = radius * radius;
        foreach (long id in raid.Raiders)
        {
            if (sapi.World.GetEntityById(id) is not { Alive: true } raider) continue;
            double sq = raider.Pos.SquareDistanceTo(at);
            if (sq > bestSq) continue;
            bestSq = sq;
            best = raider;
        }
        return best;
    }

    /// <summary>Sends a militia settler at a raider: AiTaskSettlerDefend fights it as a helper.</summary>
    public void EngageRaider(Colony colony, CitizenRecord citizen, EntityAgent settler, Entity raider)
    {
        if (FleeState(settler) != null) return;
        fleeing[settler.EntityId] = (raider.EntityId, sapi.World.ElapsedMilliseconds + (long)(Config.FleeSeconds * 1000), 0);
        if (militiaEngaged.Add(settler.EntityId))
        {
            Diary(citizen, "stands up to raider " + raider.GetName() + " (militia)");
            Mod.Logger.Notification("[createacolony] [raid] militia {0} fights {1} at {2}", citizen.Name, raider.GetName(), raider.Pos.AsBlockPos.ToLocalPosition(sapi));
        }
    }

    /// <summary>True for a settler the militia sent at a raider, while the raid lasts.</summary>
    bool MilitiaEngaged(Colony colony, EntityAgent settler)
    {
        if (!militiaEngaged.Contains(settler.EntityId)) return false;
        if (RaidOn(colony) != null) return true;
        militiaEngaged.Remove(settler.EntityId);
        return false;
    }
}
