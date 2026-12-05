using System;
using System.Collections.Generic;
using System.Linq;
using CreateAColony.Settlers;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CreateAColony.Colonies;

/// <summary>
/// Settlers who are not guards run when a creature hurts them: home (their bed, else their work hut,
/// else the Town Hall) or to a guard, whichever is closer and does not mean running past the attacker.
/// The blow raises the alarm as before, so the nearest guard comes for the attacker. The running itself
/// is AiTaskSettlerFlee.
/// </summary>
public partial class ColonyManager
{
    /// <summary>Settlers running away right now, by entity id: who from, when they may stop (ms), and how many blows so far. Not saved.</summary>
    readonly Dictionary<long, (long Attacker, long Until, int Hits)> fleeing = new();

    /// <summary>True for settlers who run when hurt: everyone but guards, when FleeWhenAttacked is on.</summary>
    public bool FleesWhenHurt(CitizenRecord citizen) => (Config.FleeWhenAttacked || TraitFlag(citizen, "flees")) && citizen.JobCode != Jobs.Guard && !citizen.IsDowned;

    /// <summary>A creature that makes a settler run when it hurts it: any living creature but players and other settlers.</summary>
    static bool IsAttackerToFlee(Entity? e) => e is EntityAgent { Alive: true } && e is not EntityPlayer && e is not EntitySettler;

    /// <summary>
    /// Bug 29 (0.215.6, Aaron): a Hunter hurt by an animal that is not a predator (no wolf, bear, hyena or drifter)
    /// fights it instead of running, until its health drops under HunterFleeBelowHealth.
    /// </summary>
    public bool HunterStandsGround(CitizenRecord citizen, Entity settler, Entity? attacker)
    {
        if (citizen.JobCode != Jobs.Hunter || citizen.IsDowned || attacker == null || IsDangerous(attacker.Properties)) return false;
        return settler.GetBehavior<EntityBehaviorHealth>() is not { } hp || hp.Health >= hp.MaxHealth * Config.HunterFleeBelowHealth;
    }

    void StartFleeing(Colony colony, CitizenRecord citizen, EntitySettler settler, Entity attacker)
    {
        int hits = FleeState(settler) is { } running ? running.Hits + 1 : 1;
        bool stands = HunterStandsGround(citizen, settler, attacker);
        if (hits == 1 && !stands) LogEvent(colony, "event-fled", citizen.Name, attacker.GetName());
        if (hits == 1 && stands) Diary(citizen, $"hurt by {attacker.GetName()}: fights it");
        // Fresh start (0.214.0, Aaron): the attack spot is off limits to this settler for the rest of the day.
        // Not for a hunter fighting its prey (bug 29): it would leave the kill lying there unskinned.
        if (hits == 1 && !stands && Config.FreshStart && !IsOwnPlace(colony, citizen, settler.Pos.XYZ))
        {
            offLimits[citizen.CitizenId] = (settler.Pos.XYZ.Clone(), Math.Floor(sapi.World.Calendar.TotalDays) + 1);
            Diary(citizen, $"attacked by {attacker.GetName()} at {settler.Pos.AsBlockPos.ToLocalPosition(sapi)}: keeps away from there for the rest of the day");
        }
        fleeing[settler.EntityId] = (attacker.EntityId, sapi.World.ElapsedMilliseconds + (long)(Config.FleeSeconds * 1000), hits);
    }

    /// <summary>The creature this settler runs from, or null when it is not running (or the attacker is dead, gone, or long ago).</summary>
    public Entity? FleeingFrom(Entity settler) => FleeState(settler)?.Attacker;

    /// <summary>The creature this settler runs from and how many blows it has taken while running.</summary>
    public (Entity Attacker, int Hits)? FleeState(Entity settler)
    {
        if (!fleeing.TryGetValue(settler.EntityId, out var f)) return null;
        var attacker = sapi.World.GetEntityById(f.Attacker);
        if (!settler.Alive || f.Until < sapi.World.ElapsedMilliseconds || attacker == null || !attacker.Alive)
        {
            fleeing.Remove(settler.EntityId);
            return null;
        }
        return (attacker, f.Hits);
    }

    public void StopFleeing(Entity settler) => fleeing.Remove(settler.EntityId);

    /// <summary>
    /// Fresh start (0.214.0): no time limit while the attacker is still near. Each look at it while running or
    /// hiding pushes the end on, so the state only ends when the attacker dies, goes, or stays away.
    /// </summary>
    public void KeepFleeing(Entity settler, Entity attacker)
    {
        if (!Config.FreshStart || !fleeing.TryGetValue(settler.EntityId, out var f)) return;
        double safe = Config.FleeSafeDistance;
        if (settler.Pos.SquareDistanceTo(attacker.Pos.XYZ) > safe * safe) return;
        fleeing[settler.EntityId] = (f.Attacker, Math.Max(f.Until, sapi.World.ElapsedMilliseconds + (long)(Config.FleeSeconds * 1000)), f.Hits);
    }

    // ---- Near home first (fresh start, 0.214.0) ----------------------------------------------------------------

    /// <summary>Until when (game hours) each settler looks for work near home first.</summary>
    readonly Dictionary<int, double> freshNearHome = new();
    /// <summary>The settler whose work planner is on its near-home pass right now, or 0.</summary>
    int nearHomePass;

    /// <summary>A fresh start: the settler forgets the far spot and looks for work near home first for a while.</summary>
    public void MarkFreshStart(CitizenRecord citizen, string why)
    {
        if (!Config.FreshStart || Config.FreshStartNearHours <= 0) return;
        freshNearHome[citizen.CitizenId] = sapi.World.Calendar.TotalHours + Config.FreshStartNearHours;
        Diary(citizen, "fresh start (" + why + "): work near home first");
    }

    /// <summary>True while the settler should look near home first.</summary>
    public bool FreshNearHome(CitizenRecord citizen)
    {
        if (!freshNearHome.TryGetValue(citizen.CitizenId, out double until)) return false;
        if (until >= sapi.World.Calendar.TotalHours) return true;
        freshNearHome.Remove(citizen.CitizenId);
        return false;
    }

    /// <summary>Nothing near home to do: the full range again.</summary>
    public void EndFreshNearHome(CitizenRecord citizen) => freshNearHome.Remove(citizen.CitizenId);

    /// <summary>Starts or ends the planner's near-home pass for this settler.</summary>
    public void NearHomePass(CitizenRecord? citizen) => nearHomePass = citizen?.CitizenId ?? 0;

    /// <summary>True when a goal is too far from home for the near-home pass.</summary>
    bool OutsideNearHomePass(Colony? colony, CitizenRecord citizen, Vec3d goal)
    {
        if (nearHomePass != citizen.CitizenId) return false;
        double r = Math.Max(8, Config.FreshStartNearBlocks);
        bool Near(BlockPos? b) => b != null && (b.X + 0.5 - goal.X) * (b.X + 0.5 - goal.X) + (b.Z + 0.5 - goal.Z) * (b.Z + 0.5 - goal.Z) <= r * r;
        return !Near(citizen.WorkplacePos) && !Near(citizen.HomeBedPos) && !(colony != null && Near(colony.TownHallPos));
    }

    /// <summary>
    /// Support allies: armed settlers near a settler that a creature hurt come to fight it too. They are marked
    /// as fighting the attacker with no blows taken, which AiTaskSettlerDefend reads as helping.
    /// </summary>
    void CallAllies(Colony colony, CitizenRecord hurt, EntitySettler settler, Entity attacker)
    {
        if (!SupportAllies(colony)) return;
        double radius = Config.SupportAllyRadius;
        long until = sapi.World.ElapsedMilliseconds + (long)(Config.FleeSeconds * 1000);
        foreach (var other in colony.Citizens)
        {
            if (other == hurt || !other.Alive) continue;
            if (sapi.World.GetEntityById(other.EntityId) is not EntitySettler { Alive: true } ally || ally.EntityId == settler.EntityId) continue;
            if (ally.Pos.SquareDistanceTo(settler.Pos.XYZ) > radius * radius || FleeState(ally) != null) continue;
            if (!FightsBack(colony, other, ally, helping: true)) continue;
            fleeing[ally.EntityId] = (attacker.EntityId, until, 0);
        }
    }

    /// <summary>The weapon a settler would fight with: the one in its hand, else the hardest-hitting one it carries.</summary>
    public ItemStack? BestWeapon(CitizenRecord citizen)
    {
        var held = sapi.World.GetEntityById(citizen.EntityId) is EntityAgent agent && Settlers.AiTaskSettlerEat.ToolInHand(agent) is { } h && IsWeapon(h) ? h : null;
        var carried = CarriedItems(citizen).Where(IsWeapon).OrderByDescending(WeaponDamage).FirstOrDefault();
        if (held == null) return carried;
        return carried != null && WeaponDamage(carried) > WeaponDamage(held) ? carried : held;
    }

    /// <summary>The colony's Self Defence switch (Colony militia tab).</summary>
    public bool SelfDefence(Colony colony) => colony.SelfDefence ?? Config.FightBackWhenAttacked;

    /// <summary>The colony's Support allies switch (Colony militia tab).</summary>
    public bool SupportAllies(Colony colony) => colony.SupportAllies ?? Config.SupportAllies;

    /// <summary>
    /// True when a settler hurt by a creature fights it instead of running (AiTaskSettlerDefend): not a guard
    /// or a child, it carries a weapon, it is not badly hurt, and no guard is near enough to deal with it.
    /// helping is for a settler that came to help another (Support allies) rather than one that was hurt itself.
    /// </summary>
    public bool FightsBack(Colony colony, CitizenRecord citizen, EntityAgent settler, bool helping = false)
    {
        if (!(helping ? SupportAllies(colony) || MilitiaEngaged(colony, settler) : SelfDefence(colony))) return false;
        if (citizen.JobCode == Jobs.Guard || citizen.IsDowned || citizen.IsChild || citizen.Visitor) return false;
        if (settler.GetBehavior<EntityBehaviorHealth>() is { } hp && hp.Health < hp.MaxHealth * Config.FightBackMinHealth) return false;
        // A Hunter keeps at it until under half its health (Aaron, 3 Dec), then runs.
        if (citizen.JobCode == Jobs.Hunter && Config.FreshStart && settler.GetBehavior<EntityBehaviorHealth>() is { } hhp
            && hhp.Health < hhp.MaxHealth * Config.HunterFleeBelowHealth) return false;
        // A melee weapon, or a bow or sling with something to shoot (Aaron, 0.178.0: ranged is the last choice, see CivilianWeapon).
        if (CivilianWeapon(citizen, Settlers.AiTaskSettlerEat.ToolInHand(settler)) == null) return false;
        // An armed hunter fights back whether a guard is near or not (0.209.6, Aaron).
        if (citizen.JobCode == Jobs.Hunter) return true;
        // Fresh start (0.214.0, Aaron): armed settlers fight back together, beside a guard too.
        if (Config.FreshStart && Config.FightBackWithGuards) return true;
        return !GuardNear(colony, settler.Pos.XYZ, Config.FightBackGuardRadius);
    }

    /// <summary>A worker carrying no weapon takes one from its hut's storage, to fight back with if attacked.</summary>
    public void TakeSpareWeapon(Colony colony, CitizenRecord citizen, IEnumerable<BlockEntityContainer> storage)
    {
        if (!Config.FightBackWhenAttacked || PackCount(citizen, IsWeapon) > 0) return;
        // A spear if there is one (Aaron, 0.178.0: settlers prefer spears), else any weapon.
        var list = storage.ToList();
        var weapon = TakeItems(list, s => IsWeapon(s) && s.Collectible.Tool == EnumTool.Spear, 1) ?? TakeItems(list, IsWeapon, 1);
        if (weapon != null) AddToPack(colony, citizen, weapon);
    }

    /// <summary>
    /// Where a hurt settler runs: home, or the guard it is safest to run to. Each choice costs its distance,
    /// three times as much when the way there leads towards the attacker or it ends next to it; a guard costs
    /// a quarter less, since it fights back. Home is the bed, else the work hut, else the Town Hall.
    /// </summary>
    public (Vec3d Spot, EntityAgent? Guard) FleeDestination(Colony colony, CitizenRecord citizen, EntityAgent settler, Entity attacker)
    {
        var here = settler.Pos.XYZ;
        var from = attacker.Pos.XYZ;
        BlockPos homePos = citizen.HomeBedPos ?? citizen.WorkplacePos ?? colony.TownHallPos;
        Vec3d best = homePos.ToVec3d().Add(0.5, 0, 0.5);
        double bestCost = FleeCost(here, from, best);
        EntityAgent? bestGuard = null;

        double reach = Config.FleeGuardRadius;
        foreach (var other in colony.Citizens)
        {
            if (!other.Alive || other.IsDowned || other.JobCode != Jobs.Guard) continue;
            if (sapi.World.GetEntityById(other.EntityId) is not EntityAgent { Alive: true } guard || GuardsRetreating.Contains(guard.EntityId)) continue;
            if (guard.Pos.SquareDistanceTo(here) > reach * reach) continue;
            double cost = FleeCost(here, from, guard.Pos.XYZ) * 0.75;
            if (cost < bestCost)
            {
                bestCost = cost;
                best = guard.Pos.XYZ;
                bestGuard = guard;
            }
        }
        return (best, bestGuard);
    }

    static double FleeCost(Vec3d here, Vec3d attacker, Vec3d to)
    {
        double tx = to.X - here.X, tz = to.Z - here.Z;
        double ax = attacker.X - here.X, az = attacker.Z - here.Z;
        double toLen = Math.Sqrt(tx * tx + tz * tz), atLen = Math.Sqrt(ax * ax + az * az);
        double cost = to.DistanceTo(here);
        // Running past the attacker: it stands between here and there, roughly in the way.
        bool pastIt = toLen > 1 && atLen > 0.1 && atLen < toLen && (tx * ax + tz * az) / (toLen * atLen) > 0.6;
        bool endsBesideIt = to.SquareDistanceTo(attacker) < 4 * 4;
        return pastIt || endsBesideIt ? cost * 3 : cost;
    }

    /// <summary>A spot about this far straight away from the attacker where the settler can stand, or null.</summary>
    public Vec3d? RunAwaySpot(EntityAgent settler, Entity attacker, double distance)
    {
        double dx = settler.Pos.X - attacker.Pos.X, dz = settler.Pos.Z - attacker.Pos.Z;
        double len = Math.Sqrt(dx * dx + dz * dz);
        if (len < 0.1) { dx = 1; dz = 0; len = 1; }
        var ba = sapi.World.BlockAccessor;
        var column = new BlockPos((int)Math.Floor(settler.Pos.X + dx / len * distance), (int)settler.Pos.Y, (int)Math.Floor(settler.Pos.Z + dz / len * distance));
        if (ba.GetChunkAtBlockPos(column) == null) return null;
        // Out in the open the ground may rise or fall on the way: look on the surface there too.
        return FreeSpotNear(settler, column, 3) ?? FreeSpotNear(settler, new BlockPos(column.X, ba.GetTerrainMapheightAt(column) + 1, column.Z), 3);
    }
}
