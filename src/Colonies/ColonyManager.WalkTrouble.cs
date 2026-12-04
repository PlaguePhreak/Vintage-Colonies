using System;
using System.Collections.Generic;
using System.Linq;
using CreateAColony.Settlers;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;

namespace CreateAColony.Colonies;

/// <summary>One line of a settler's walking history: what it was doing, where to, and how the walk ended.</summary>
public class WalkNote
{
    public double Hours;
    public string Task = "";
    public string Result = "";
    public BlockPos At = new BlockPos(0);
    public BlockPos? Goal;
    public int Times = 1;
}

/// <summary>
/// Walks that fail (0.200.0, from the overnight test). Before, a task whose walk failed simply tried the same
/// walk again a little later, for ever: the Mayor on the Residence ladder, the courier at Builder's Hut 2, the
/// gatherer at a spot in a lake. Recall and reloading the world sent each one straight back.
///
/// Now every walk that fails for good is counted per goal. After WalkFailsBeforeHelp failures to the same goal the
/// settler is moved a little way towards it (the Willpower hop, or out of the front of the building it is in).
/// When that has been done WalkHelpsBeforeGiveUp times and the walk still fails, the settler gives the goal up
/// for WalkGiveUpDays: walks there end at once, the task does something else, and the settler window, the
/// report and the log say why. A short history of each settler's walks is kept for the report.
/// Kept in memory only.
/// </summary>
public partial class ColonyManager
{
    const int WalkNotesKept = 10;
    /// <summary>Goals this close together (blocks) count as the same goal.</summary>
    const double SameGoalDistance = 3;

    class FailedGoal
    {
        public Vec3d Goal = new();
        public int Fails;
        public int Helps;
        public double LastHours;
        public double GivenUpUntilDays;
        /// <summary>Workers do not pick a target here again before this game hour (0.211.1).</summary>
        public double RestUntilHours;
    }

    /// <summary>Walks of one game day, for the report's walks line (0.211.1). Kept in memory only.</summary>
    class WalkDay
    {
        public int Arrived, Failed, BroughtHome;
    }

    readonly Dictionary<string, SortedDictionary<int, WalkDay>> walkDays = new();
    readonly Dictionary<string, Dictionary<string, (int Count, BlockPos At)>> walkBlockers = new();

    WalkDay WalkDayOf(string colonyId)
    {
        if (!walkDays.TryGetValue(colonyId, out var days)) walkDays[colonyId] = days = new SortedDictionary<int, WalkDay>();
        int today = (int)Math.Floor(sapi.World.Calendar.TotalDays);
        if (!days.TryGetValue(today, out var day))
        {
            days[today] = day = new WalkDay();
            while (days.Count > 3) days.Remove(days.Keys.First());
        }
        return day;
    }

    /// <summary>Counts a walk for the report: "arrived", "failed" or "home" (brought home when lost).</summary>
    public void CountWalk(string? colonyId, string what)
    {
        if (colonyId == null) return;
        var day = WalkDayOf(colonyId);
        if (what == "arrived") day.Arrived++;
        else if (what == "failed") day.Failed++;
        else day.BroughtHome++;
    }

    /// <summary>The report's walks lines: one per game day kept, then the things that most often stood in the way.</summary>
    public List<string> WalkSummary(Colony colony)
    {
        var lines = new List<string>();
        if (walkDays.TryGetValue(colony.ColonyId, out var days))
        {
            int today = (int)Math.Floor(sapi.World.Calendar.TotalDays);
            foreach (var (dayNo, d) in days.Reverse())
            {
                int all = d.Arrived + d.Failed;
                lines.Add($"Walks {(dayNo == today ? "today" : "on day " + dayNo)}: {d.Arrived} arrived, {d.Failed} failed, {d.BroughtHome} brought home when lost"
                    + (all > 0 ? $" ({d.Failed * 100 / all}% failed, target under 10%)" : ""));
            }
        }
        if (lines.Count == 0) lines.Add("Walks: none counted yet this session.");
        if (walkBlockers.TryGetValue(colony.ColonyId, out var blockers) && blockers.Count > 0)
        {
            lines.Add("What stood in the way of failed walks (first thing on the straight line to the goal, this session):");
            foreach (var (what, (count, at)) in blockers.OrderByDescending(b => b.Value.Count).Take(8))
                lines.Add($"  {count}x {what}, last at {at.ToLocalPosition(sapi)}");
        }
        return lines;
    }

    /// <summary>
    /// A walk failed for good: notes the first thing on the straight line from the settler to its goal that a
    /// walker could not pass (0.211.1, pathfinding plan fix 1: find the block first). A guide to the cause, not
    /// proof: the pathfinder may have failed somewhere else. Returns the note for the settler's walking history.
    /// </summary>
    public string NoteWalkBlocker(string? colonyId, Entity entity, Vec3d goal)
    {
        var (what, at) = FirstBlocker(entity, goal);
        if (colonyId != null)
        {
            if (!walkBlockers.TryGetValue(colonyId, out var list)) walkBlockers[colonyId] = list = new();
            list[what] = (list.TryGetValue(what, out var had) ? had.Count + 1 : 1, at);
            if (list.Count > 60) list.Remove(list.OrderBy(b => b.Value.Count).First().Key);
        }
        return what;
    }

    (string What, BlockPos At) FirstBlocker(Entity entity, Vec3d goal)
    {
        var ba = sapi.World.BlockAccessor;
        var from = entity.Pos.XYZ;
        int dim = entity.Pos.Dimension;
        double dx = goal.X - from.X, dz = goal.Z - from.Z;
        double dist = Math.Sqrt(dx * dx + dz * dz);
        int y = (int)Math.Floor(from.Y + 0.3);
        var p = new BlockPos(dim);
        // How high the block's collision reaches: 0 for nothing in the way.
        double High(int x, int yy, int z)
        {
            p.Set(x, yy, z);
            var block = ba.GetBlock(p);
            var boxes = block.GetCollisionBoxes(ba, p);
            if (boxes == null || boxes.Length == 0) return 0;
            return boxes.Max(b => (double)b.Y2);
        }
        string Name(int x, int yy, int z)
        {
            p.Set(x, yy, z);
            var code = ba.GetBlock(p).Code;
            if (code == null) return "unknown block";
            var parts = code.Path.Split('-');
            return (code.Domain == "game" ? "" : code.Domain + ":") + string.Join("-", parts.Take(Math.Min(2, parts.Length)));
        }
        bool Wet(int x, int yy, int z)
        {
            p.Set(x, yy, z);
            return ba.GetBlock(p, BlockLayersAccess.Fluid).Id != 0;
        }
        int lastX = (int)Math.Floor(from.X), lastZ = (int)Math.Floor(from.Z);
        var here = new BlockPos(lastX, y, lastZ, dim);
        if (dist > 0.01)
        {
            double reach = Math.Min(dist, 48);
            for (double t = 0.5; t <= reach; t += 0.5)
            {
                int x = (int)Math.Floor(from.X + dx / dist * t), z = (int)Math.Floor(from.Z + dz / dist * t);
                if (x == lastX && z == lastZ) continue;
                lastX = x;
                lastZ = z;
                here = new BlockPos(x, y, z, dim);
                if (ba.GetChunkAtBlockPos(here) == null) return ("land not loaded", here);
                double feet = High(x, y, z);
                bool head = High(x, y + 1, z) > 0;
                if (feet <= 0 && !head)
                {
                    if (Wet(x, y, z) || Wet(x, y - 1, z)) return ("water", here);
                    if (High(x, y - 1, z) > 0) continue;
                    int drop = 1;
                    while (drop <= 4 && High(x, y - 1 - drop, z) <= 0 && !Wet(x, y - 1 - drop, z)) drop++;
                    if (drop > 3) return ("a drop of more than 3 blocks", here);
                    y -= drop;
                    if (Wet(x, y, z) || Wet(x, y - 1, z)) return ("water", new BlockPos(x, y, z, dim));
                    continue;
                }
                if (feet > 0 && feet <= 1.01 && !head && High(x, y + 2, z) <= 0)
                {
                    y++; // a step up
                    continue;
                }
                if (feet > 1.01) return (Name(x, y, z) + " (too high to step over)", here);
                if (feet > 0) return (Name(x, y, z) + " (2 or more blocks high)", here);
                return (Name(x, y + 1, z) + " (at head height)", here);
            }
        }
        int levels = (int)Math.Round(goal.Y - y);
        if (Math.Abs(levels) >= 2) return ("nothing on the straight line, but the goal is 2 or more blocks " + (levels > 0 ? "up" : "down"), here);
        return (dist > 48 ? "nothing in the first 48 blocks" : "nothing on the straight line (the search gave up some other way)", here);
    }

    /// <summary>
    /// True when the settler should not pick this place as a target now (0.211.1): it is off limits, given up, or a
    /// walk there failed a moment ago (WalkRetryRestHours).
    /// </summary>
    public bool WalkBlocked(Colony? colony, CitizenRecord citizen, BlockPos pos)
    {
        var goal = new Vec3d(pos.X + 0.5, pos.Y, pos.Z + 0.5);
        if (IsOffLimits(colony, citizen, goal) || GaveUpOn(citizen, goal, out _)) return true;
        return FailedGoalAt(citizen.CitizenId, goal, false) is { } f && f.RestUntilHours > sapi.World.Calendar.TotalHours;
    }

    readonly Dictionary<int, List<WalkNote>> walkNotes = new();
    readonly Dictionary<int, List<FailedGoal>> failedGoals = new();

    /// <summary>A settler's last walks, oldest first (for the report and the settler window).</summary>
    public IReadOnlyList<WalkNote> WalkNotes(int citizenId) => walkNotes.TryGetValue(citizenId, out var notes) ? notes : Array.Empty<WalkNote>();

    /// <summary>Writes a line into a settler's walking history; a repeat of the last line only counts up.</summary>
    public bool NoteWalk(CitizenRecord citizen, Entity entity, string task, string result, Vec3d? goal)
    {
        if (!walkNotes.TryGetValue(citizen.CitizenId, out var notes)) walkNotes[citizen.CitizenId] = notes = new List<WalkNote>();
        var goalPos = goal?.AsBlockPos;
        var last = notes.Count > 0 ? notes[^1] : null;
        double hours = sapi.World.Calendar.TotalHours;
        if (last != null && last.Task == task && last.Result == result && SamePlace(last.Goal, goalPos))
        {
            last.Times++;
            last.Hours = hours;
            last.At = entity.Pos.AsBlockPos;
            return false;
        }
        notes.Add(new WalkNote { Hours = hours, Task = task, Result = result, At = entity.Pos.AsBlockPos, Goal = goalPos });
        if (notes.Count > WalkNotesKept) notes.RemoveAt(0);
        return true;
    }

    static bool SamePlace(BlockPos? a, BlockPos? b) =>
        a == null || b == null ? a == b : Math.Abs(a.X - b.X) <= SameGoalDistance && Math.Abs(a.Y - b.Y) <= SameGoalDistance && Math.Abs(a.Z - b.Z) <= SameGoalDistance;

    FailedGoal? FailedGoalAt(int citizenId, Vec3d goal, bool add)
    {
        if (!failedGoals.TryGetValue(citizenId, out var list))
        {
            if (!add) return null;
            failedGoals[citizenId] = list = new List<FailedGoal>();
        }
        double hours = sapi.World.Calendar.TotalHours, days = sapi.World.Calendar.TotalDays;
        // Old trouble is forgotten: a goal that has not failed for a while starts from nothing.
        list.RemoveAll(f => f.GivenUpUntilDays < days && hours - f.LastHours > Math.Max(1, Config.WalkFailMemoryHours));
        var found = list.Find(f => f.Goal.SquareDistanceTo(goal) <= SameGoalDistance * SameGoalDistance);
        if (found == null && add)
        {
            found = new FailedGoal { Goal = goal.Clone() };
            list.Add(found);
            if (list.Count > 12) list.RemoveAt(0);
        }
        return found;
    }

    /// <summary>True while the settler has given this goal up (see the class notes). until: the game day it ends.</summary>
    public bool GaveUpOn(CitizenRecord citizen, Vec3d goal, out double until)
    {
        until = 0;
        if (FailedGoalAt(citizen.CitizenId, goal, false) is not { } f || f.GivenUpUntilDays <= sapi.World.Calendar.TotalDays) return false;
        until = f.GivenUpUntilDays;
        return true;
    }

    /// <summary>The goals a settler has given up for now, for the report and the settler window.</summary>
    public IEnumerable<(BlockPos Goal, double UntilDays)> GivenUpGoals(int citizenId)
    {
        double days = sapi.World.Calendar.TotalDays;
        return failedGoals.TryGetValue(citizenId, out var list)
            ? list.Where(f => f.GivenUpUntilDays > days).Select(f => (f.Goal.AsBlockPos, f.GivenUpUntilDays))
            : Enumerable.Empty<(BlockPos, double)>();
    }

    /// <summary>A settler arrived: whatever trouble it had with this goal is over.</summary>
    public void WalkArrived(CitizenRecord citizen, Vec3d goal)
    {
        if (failedGoals.TryGetValue(citizen.CitizenId, out var list)) list.RemoveAll(f => f.Goal.SquareDistanceTo(goal) <= SameGoalDistance * SameGoalDistance);
    }

    /// <summary>Recall, or a new job: the settler starts again with a clean slate.</summary>
    public void ForgetWalkTrouble(int citizenId)
    {
        failedGoals.Remove(citizenId);
        offLimits.Remove(citizenId);
        stuckPlaces.Remove(citizenId);
        stuckWatch.Remove(citizenId);
    }

    /// <summary>Where each settler's walks got stuck lately, and when (game hours). Kept in memory only.</summary>
    readonly Dictionary<int, List<(Vec3d At, double Hours)>> stuckPlaces = new();

    /// <summary>
    /// Counts a stuck walk by where the settler stands (0.209.0, bug 183: the Gatherer stood at one lake shore with a
    /// new goal behind it each time, so the count per goal always started again). After StuckPlaceFails of them within
    /// LostOffLimitsRadius blocks, the area is off limits for the rest of the day and this goal is given up for a
    /// day. True when that happened: the walk should end now.
    /// </summary>
    public bool NoteStuckPlace(Colony? colony, CitizenRecord citizen, Entity entity, Vec3d? goal)
    {
        if (Config.StuckPlaceFails <= 0) return false;
        var here = entity.Pos.XYZ;
        if (IsOwnPlace(colony, citizen, here)) return false;
        // On its way to its own hut, home, the Town Hall or the Warehouse (0.209.1, bug 190): never given up. The
        // Gatherer gave up her own drop-off spot at home this way and stood far out with a full pack.
        if (goal != null && IsOwnPlace(colony, citizen, goal)) return false;
        var home = citizen.HomeBedPos?.ToVec3d() ?? colony?.TownHallPos.ToVec3d();
        double r = Config.LostOffLimitsRadius;
        if (home != null && here.SquareDistanceTo(home) < r * r * 4) return false;
        double hours = sapi.World.Calendar.TotalHours, days = sapi.World.Calendar.TotalDays;
        if (!stuckPlaces.TryGetValue(citizen.CitizenId, out var list)) stuckPlaces[citizen.CitizenId] = list = new();
        list.RemoveAll(s => hours - s.Hours > Math.Max(1, Config.StuckPlaceHours));
        list.Add((here.Clone(), hours));
        if (list.Count > 24) list.RemoveAt(0);
        if (list.Count(s => s.At.SquareDistanceTo(here) <= r * r) < Config.StuckPlaceFails) return false;
        list.RemoveAll(s => s.At.SquareDistanceTo(here) <= r * r);
        // Off limits until the next morning.
        offLimits[citizen.CitizenId] = (here.Clone(), Math.Floor(days) + 1 + 6.0 / 24);
        if (goal != null && FailedGoalAt(citizen.CitizenId, goal, true) is { } f)
        {
            f.Fails = f.Helps = 0;
            f.LastHours = hours;
            f.GivenUpUntilDays = days + Math.Max(0.05, Config.WalkGiveUpDays);
        }
        NoteWalk(citizen, entity, "Walking", "stuck here " + Config.StuckPlaceFails + " times, area off limits for the day", goal);
        if (PathDebug) Mod.Logger.Notification("[pathing] {0} got stuck {1} times around {2}: off limits for the day, gives up on {3}", citizen.Name, Config.StuckPlaceFails, here.AsBlockPos, goal?.AsBlockPos.ToString() ?? "its goal");
        return true;
    }

    /// <summary>
    /// A walk failed for good. Counts it; after enough failures to the same goal the settler is helped a little way
    /// towards it, and after enough help the goal is given up for a while (never when mayGiveUp is false: a bed,
    /// food, shelter). Returns what was done, for the settler's walking history.
    /// </summary>
    public string WalkFailed(Colony? colony, CitizenRecord citizen, EntityAgent entity, Vec3d goal, bool mayGiveUp)
    {
        var f = FailedGoalAt(citizen.CitizenId, goal, true)!;
        f.Fails++;
        f.LastHours = sapi.World.Calendar.TotalHours;
        if (mayGiveUp && Config.WalkRetryRestHours > 0 && !IsOwnPlace(colony, citizen, goal)) f.RestUntilHours = f.LastHours + Config.WalkRetryRestHours;
        if (mayGiveUp && NoteStuckPlace(colony, citizen, entity, goal)) return "gave up, area off limits";
        if (f.Fails < Math.Max(1, Config.WalkFailsBeforeHelp)) return "no way";
        f.Fails = 0;
        if (mayGiveUp && f.Helps >= Math.Max(0, Config.WalkHelpsBeforeGiveUp))
        {
            f.Helps = 0;
            // Its own hut, home, the Town Hall or the Warehouse: only a short rest, it has to get there to work at all.
            bool own = colony != null && IsOwnPlace(colony, citizen, goal);
            f.GivenUpUntilDays = sapi.World.Calendar.TotalDays + (own ? Math.Min(2.0 / 24, Config.WalkGiveUpDays) : Math.Max(0.05, Config.WalkGiveUpDays));
            if (PathDebug) Mod.Logger.Notification("[pathing] {0} at {1} gives up on {2} until day {3:0.0}", citizen.Name, entity.Pos.AsBlockPos, goal.AsBlockPos, f.GivenUpUntilDays);
            return "gave up";
        }
        f.Helps++;
        var will = entity.GetBehavior<EntityBehaviorColonyCitizen>()?.Willpower;
        if (will == null || !Config.Willpower) return "no way";
        will.Aim(goal);
        return Relocate(entity, will, citizen) ? "no way, moved closer" : "no way";
    }

    /// <summary>
    /// True for a spot at one of the settler's own places: its hut, its home, a building it is building. These are
    /// never off limits and a lost spot near them closes nothing (in the test a builder was locked out of his own
    /// build site for three days).
    /// </summary>
    public bool IsOwnPlace(Colony? colony, CitizenRecord citizen, Vec3d spot)
    {
        double r = Config.LostOffLimitsRadius;
        bool Near(BlockPos? p) => p != null && Sq(p.X + 0.5 - spot.X) + Sq(p.Z + 0.5 - spot.Z) <= r * r && Math.Abs(p.Y - spot.Y) <= r;
        if (Near(citizen.WorkplacePos) || Near(citizen.HomeBedPos)) return true;
        if (colony == null) return false;
        if (Near(colony.TownHallPos) || Near(colony.WarehousePos)) return true;
        return colony.Buildings.Any(b => b.BuilderCitizenId == citizen.CitizenId && b.HasWorkOrder && Near(b.HutPos));
    }

    /// <summary>The building whose outline the spot is inside, or null.</summary>
    public Building? BuildingAround(Colony colony, Vec3d spot)
    {
        int x = (int)Math.Floor(spot.X), y = (int)Math.Floor(spot.Y), z = (int)Math.Floor(spot.Z);
        foreach (var b in colony.Buildings)
        {
            if (b.IsStation || b.Level < 1 || Math.Abs(b.HutPos.X - x) > 48 || Math.Abs(b.HutPos.Z - z) > 48) continue;
            var box = Footprint(b);
            if (x >= box.X1 && x <= box.X2 && z >= box.Z1 && z <= box.Z2 && y >= box.Y1 - 1 && y <= box.Y2 + 1) return b;
        }
        return null;
    }

    /// <summary>The side a building's front faces now it is turned (BlockFacing's HorizontalAngleIndex), or null without a door or marker.</summary>
    public int? FrontSide(Building b)
    {
        if (Blueprints.Get(Blueprints.StyleFor(b), b.Type, 1, 0, b.Variant)?.Front is not { } front) return null;
        return GameMath.Mod(front - b.Rotation / 90, 4);
    }

    /// <summary>
    /// False when a building has a front and there is nowhere dry to stand just outside it (0.200.0): the wand warns,
    /// so a hut is not left with its door against a cliff or in a pond. True when it has no front to check.
    /// </summary>
    public bool FrontWalkable(Building b, Entity entity)
    {
        if (FrontSide(b) is not { } side) return true;
        var box = Footprint(b);
        var face = BlockFacing.HORIZONTALS_ANGLEORDER[side];
        var ba = sapi.World.BlockAccessor;
        var p = new BlockPos(entity.Pos.Dimension);
        // The strip two and three blocks outside the front, along the whole side.
        for (int outBy = 1; outBy <= 3; outBy++)
        {
            bool alongX = face == BlockFacing.NORTH || face == BlockFacing.SOUTH;
            int from = alongX ? box.X1 : box.Z1, to = alongX ? box.X2 : box.Z2;
            for (int i = from; i <= to; i++)
            {
                int x = alongX ? i : face == BlockFacing.WEST ? box.X1 - outBy : box.X2 + outBy;
                int z = alongX ? (face == BlockFacing.NORTH ? box.Z1 - outBy : box.Z2 + outBy) : i;
                for (int dy = -2; dy <= 2; dy++)
                {
                    p.Set(x, b.HutPos.Y + dy, z);
                    if (ba.GetChunkAtBlockPos(p) == null) return true; // can't tell
                    if (IsDryStand(entity, p)) return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// A spot to stand on just outside a building's front (the side its door or "Front of build" marker is on),
    /// nearest the middle of that side; without a front, outside the side nearest towards. Null when there is none.
    /// </summary>
    public Vec3d? FrontSpot(Building b, Entity entity, Vec3d? towards = null)
    {
        var box = Footprint(b);
        var sides = new List<BlockFacing>();
        if (FrontSide(b) is { } side) sides.Add(BlockFacing.HORIZONTALS_ANGLEORDER[side]);
        if (towards != null)
        {
            double cx = (box.X1 + box.X2 + 1) / 2.0, cz = (box.Z1 + box.Z2 + 1) / 2.0;
            double dx = towards.X - cx, dz = towards.Z - cz;
            var facing = Math.Abs(dx) > Math.Abs(dz) ? (dx > 0 ? BlockFacing.EAST : BlockFacing.WEST) : (dz > 0 ? BlockFacing.SOUTH : BlockFacing.NORTH);
            if (!sides.Contains(facing)) sides.Add(facing);
        }
        foreach (var face in BlockFacing.HORIZONTALS) if (!sides.Contains(face)) sides.Add(face);
        foreach (var face in sides)
        {
            int x = face == BlockFacing.WEST ? box.X1 - 2 : face == BlockFacing.EAST ? box.X2 + 2 : (box.X1 + box.X2) / 2;
            int z = face == BlockFacing.NORTH ? box.Z1 - 2 : face == BlockFacing.SOUTH ? box.Z2 + 2 : (box.Z1 + box.Z2) / 2;
            var around = new BlockPos(x, b.HutPos.Y, z, entity.Pos.Dimension);
            if (sapi.World.BlockAccessor.GetChunkAtBlockPos(around) == null) continue;
            around.Y = sapi.World.BlockAccessor.GetTerrainMapheightAt(around) + 1;
            if (Math.Abs(around.Y - b.HutPos.Y) > 6) continue;
            for (int r = 0; r <= 3; r++)
            {
                if (FreeSpotNear(entity, around, r) is not { } spot) continue;
                var feet = spot.AsBlockPos;
                // Outside the building, on dry ground.
                if (feet.X >= box.X1 && feet.X <= box.X2 && feet.Z >= box.Z1 && feet.Z <= box.Z2) continue;
                if (sapi.World.BlockAccessor.GetBlock(feet, BlockLayersAccess.Fluid).IsLiquid()) continue;
                return spot;
            }
        }
        return null;
    }
}
