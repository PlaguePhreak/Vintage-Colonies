using System.Collections.Generic;
using CreateAColony.Settlers;
using System;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Server;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CreateAColony.Colonies;

/// <summary>
/// Lost settlers (0.198.0). In Aaron's offline play test four settlers ended up 15 to 25 blocks underground and over
/// 100 blocks from home, marked "unreachable" for days. A settler who cannot find the way home at bedtime, or who has
/// been "unreachable" for a whole game day, is brought back to bed. Then they are reset: what they were doing is
/// dropped, and the land around where they got lost is off limits for a few days, so they do not walk back into it.
/// Kept in memory only.
/// </summary>
public partial class ColonyManager
{
    /// <summary>
    /// Per settler (by citizen id): the spot they have stayed near since when (game days), and whether they were
    /// "unreachable" in that time. A settler who keeps saying "unreachable" while never getting away from one spot far
    /// from home is lost; one that wanders off again is not.
    /// </summary>
    readonly Dictionary<int, (Vec3d At, double Since, bool Unreachable)> lostWatch = new();
    /// <summary>Since when (game days) each settler has stood in unloaded land far from home.</summary>
    readonly Dictionary<int, double> farOutSince = new();
    /// <summary>Where each settler got lost and until when (game days) they keep away from it.</summary>
    readonly Dictionary<int, (Vec3d At, double Until)> offLimits = new();

    /// <summary>True when a walk to this spot would take the settler back where they got lost.</summary>
    public bool IsOffLimits(Colony? colony, CitizenRecord citizen, Vec3d goal)
    {
        if (!offLimits.TryGetValue(citizen.CitizenId, out var zone)) return false;
        // Never the settler's own hut, home or build site (0.200.0).
        if (IsOwnPlace(colony, citizen, goal)) return false;
        if (sapi.World.Calendar.TotalDays > zone.Until)
        {
            offLimits.Remove(citizen.CitizenId);
            return false;
        }
        double r = Config.LostOffLimitsRadius;
        return zone.At.SquareDistanceTo(goal) < r * r;
    }

    /// <summary>Where a settler may not go for now and until which game day, or null (for the report and the settler window).</summary>
    public (BlockPos At, double UntilDays)? OffLimitsZone(int citizenId) =>
        offLimits.TryGetValue(citizenId, out var zone) && zone.Until > sapi.World.Calendar.TotalDays ? (zone.At.AsBlockPos, zone.Until) : null;

    /// <summary>Brings home settlers who have been lost for too long. Called from the colony tick.</summary>
    void TickLostSettlers(Colony colony, double now)
    {
        foreach (var citizen in colony.Citizens)
        {
            if (!citizen.Alive || citizen.IsDowned || citizen.Visitor) continue;
            if (sapi.World.GetEntityById(citizen.EntityId) is not EntitySettler entity || !entity.Alive)
            {
                lostWatch.Remove(citizen.CitizenId);
                continue;
            }
            var here = entity.Pos.XYZ;
            var home = citizen.HomeBedPos?.ToVec3d() ?? colony.TownHallPos.ToVec3d();
            // Far out in land nobody keeps loaded, a settler stands still for ever (0.205.0, notes 97, 99, 101).
            double farOut = Config.FarOutRescueBlocks;
            if (entity.State != EnumEntityState.Active && here.HorizontalSquareDistanceTo(home.X, home.Z) > farOut * farOut)
            {
                if (!farOutSince.TryGetValue(citizen.CitizenId, out double since)) farOutSince[citizen.CitizenId] = since = now;
                if ((now - since) * 24 >= Config.FarOutRescueHours)
                {
                    farOutSince.Remove(citizen.CitizenId);
                    BringHome(colony, citizen, entity);
                }
                continue;
            }
            farOutSince.Remove(citizen.CitizenId);
            if (StuckTooLong(colony, citizen, entity, here, home, now)) continue;
            bool unreachable = WorkerStatus.GetValueOrDefault(citizen.CitizenId) == "unreachable";
            double near = Config.LostOffLimitsRadius;
            if (here.SquareDistanceTo(home) < near * near * 4
                || !lostWatch.TryGetValue(citizen.CitizenId, out var watch) || watch.At.SquareDistanceTo(here) > near * near)
            {
                lostWatch[citizen.CitizenId] = (here.Clone(), now, unreachable);
                continue;
            }
            if (unreachable && !watch.Unreachable) lostWatch[citizen.CitizenId] = watch = (watch.At, watch.Since, true);
            if (watch.Unreachable && now - watch.Since >= Config.LostRescueDays) BringHome(colony, citizen, entity);
        }
    }

    /// <summary>Per settler: the spot it has been stuck around, since when and when it was last seen stuck (game days).</summary>
    readonly Dictionary<int, (Vec3d At, double Since, double LastStuck)> stuckWatch = new();

    /// <summary>
    /// Rescue by stuck time, not by work status (0.209.0, Aaron, bug 183): a settler whose walk is stuck (no path, or
    /// no progress) around one spot for StuckRescueHours game hours, FarOutRescueBlocks or more from home, is brought
    /// home. The Gatherer stood at a lake for hours with the status "gathering", so the day-long rescue never began.
    /// </summary>
    bool StuckTooLong(Colony colony, CitizenRecord citizen, EntitySettler entity, Vec3d here, Vec3d home, double now)
    {
        if (Config.StuckRescueHours <= 0) return false;
        double far = Config.FarOutRescueBlocks, near = Config.LostOffLimitsRadius;
        if (here.HorizontalSquareDistanceTo(home.X, home.Z) <= far * far)
        {
            stuckWatch.Remove(citizen.CitizenId);
            return false;
        }
        bool stuck = entity.GetBehavior<EntityBehaviorColonyCitizen>()?.Willpower.Reason is { } reason && reason != StuckReason.None
            || WorkerStatus.GetValueOrDefault(citizen.CitizenId) == "unreachable";
        bool watched = stuckWatch.TryGetValue(citizen.CitizenId, out var watch);
        if (watched && watch.At.SquareDistanceTo(here) > near * near)
        {
            stuckWatch.Remove(citizen.CitizenId);
            watched = false;
        }
        if (!stuck)
        {
            // Got going again for half a game hour: not stuck any more.
            if (watched && (now - watch.LastStuck) * 24 > 0.5) stuckWatch.Remove(citizen.CitizenId);
            return false;
        }
        if (!watched)
        {
            stuckWatch[citizen.CitizenId] = (here.Clone(), now, now);
            return false;
        }
        stuckWatch[citizen.CitizenId] = (watch.At, watch.Since, now);
        if ((now - watch.Since) * 24 < Config.StuckRescueHours) return false;
        stuckWatch.Remove(citizen.CitizenId);
        if (PathDebug) Mod.Logger.Notification("[pathing] {0} was stuck around {1} for {2:0.#} game hours: brought home", citizen.Name, here.AsBlockPos, Config.StuckRescueHours);
        BringHome(colony, citizen, entity);
        return true;
    }

    /// <summary>
    /// Teleports a lost settler to their bed (or beside the Town Hall without one) and resets them. Returns the spot
    /// they were put on.
    /// </summary>
    public Vec3d BringHome(Colony colony, CitizenRecord citizen, EntitySettler entity, bool stopTasks = true)
    {
        var lostAt = entity.Pos.XYZ.Clone();
        var bed = citizen.HomeBedPos;
        var spot = bed != null ? new Vec3d(bed.X + 0.5, bed.Y + 1, bed.Z + 0.5) : Beside(colony.TownHallPos);
        // Land near where they got lost is off limits for a while; never their own home, hut or build site, though.
        if ((bed == null || lostAt.SquareDistanceTo(spot) > Config.LostOffLimitsRadius * Config.LostOffLimitsRadius * 4) && !IsOwnPlace(colony, citizen, lostAt))
            offLimits[citizen.CitizenId] = (lostAt, sapi.World.Calendar.TotalDays + Config.LostOffLimitsDays);
        if (stopTasks) entity.GetBehavior<EntityBehaviorTaskAI>()?.TaskManager?.StopTasks();
        // Bug 147 (likely cause): a teleport into land that is not loaded left a second copy of the settler when that
        // land loaded ("duplicate entity id"). The land at home is loaded first, then the settler is moved.
        var at = spot.AsBlockPos;
        if (sapi.World.BlockAccessor.GetChunkAtBlockPos(at) == null)
        {
            int size = GlobalConstants.ChunkSize;
            sapi.WorldManager.LoadChunkColumnPriority(at.X / size, at.Z / size, new ChunkLoadOptions
            {
                OnLoaded = () => { if (entity.Alive) FarJump(entity, spot); }
            });
        }
        else FarJump(entity, spot);
        lostWatch.Remove(citizen.CitizenId);
        WorkerStatus.Remove(citizen.CitizenId);
        citizen.LastSeenPos = spot.Clone();
        Mod.Logger.Notification("[createacolony] {0} was lost at {1} and was brought home to {2}", citizen.Name, lostAt.AsBlockPos, spot.AsBlockPos);
        Diary(citizen, $"was lost at {lostAt.AsBlockPos} and was jumped home to {spot.AsBlockPos}");
        Tally(citizen, "jumped home when lost");
        CountWalk(colony.ColonyId, "home");
        LogEvent(colony, "event-lost-home", citizen.Name);
        MarkDirty(colony);
        return spot;
    }
    /// <summary>
    /// Moves a settler a long way at once (0.209.1, bug 184). The game only notes which piece of land an entity is in
    /// once a second, and a settler whose old land was saved in between was written into it a second time: the log said
    /// "duplicate entityid" and the player saw the settler vanish or glide. Here the move from the old land to the new
    /// is noted the moment the settler lands.
    /// </summary>
    public void FarJump(Entity entity, Vec3d spot)
    {
        var from = entity.Pos.AsBlockPos;
        entity.TeleportToDouble(spot.X, spot.Y, spot.Z, () =>
        {
            try
            {
                const int size = GlobalConstants.ChunkSize;
                var to = entity.Pos.AsBlockPos;
                if (from.X / size == to.X / size && from.Y / size == to.Y / size && from.Z / size == to.Z / size) return;
                var ba = sapi.World.BlockAccessor;
                var newChunk = ba.GetChunkAtBlockPos(to);
                if (newChunk == null) return; // the game moves it once that land is loaded
                ba.GetChunkAtBlockPos(from)?.RemoveEntity(entity.EntityId);
                newChunk.RemoveEntity(entity.EntityId); // never twice in one list
                newChunk.AddEntity(entity);
                entity.InChunkIndex3d = ((long)(to.Y / size) * 2097152L + to.Z / size) * 2097152L + to.X / size;
                if (PathDebug) Mod.Logger.Notification("[pathing] far jump: {0} moved from land at {1} to land at {2}", entity.GetName(), from, to);
            }
            catch (Exception e)
            {
                Mod.Logger.Warning("Far jump: could not note the new land for {0}: {1}", entity.GetName(), e.Message);
            }
        });
    }
}
