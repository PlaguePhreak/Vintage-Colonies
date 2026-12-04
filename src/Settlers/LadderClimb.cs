using System;
using System.Collections.Generic;
using CreateAColony.Colonies;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace CreateAColony.Settlers;

/// <summary>
/// Climbing ladders. The game's pathfinder only walks: it steps up one block and drops down a few, and never
/// plans a way up or down a ladder. So when a settler finds no path to a goal well above or below it,
/// SettlerTaskBase looks for a ladder nearby with Find, walks to its foot (or top) with the pathfinder, and
/// then this class steers the climb itself: it pushes the settler against the ladder and up (or down) it,
/// which the game's physics turns into climbing, then steps off at the other end.
/// Any block marked "climbable" counts as a ladder, so modded ladders and scaffolding that are climbable work too.
/// </summary>
public class LadderClimb
{
    /// <summary>A climb that has not moved the settler half a block in this long is given up.</summary>
    const long NoProgressMs = 3000;
    /// <summary>Ladders shorter than this are left to the pathfinder, which steps up one block on its own.</summary>
    const int MinHeight = 2;

    /// <summary>Where the settler stands before the climb (found with the pathfinder).</summary>
    public Vec3d Start = null!;
    /// <summary>Where it steps off at the other end.</summary>
    public Vec3d Exit = null!;
    /// <summary>The ladder column the settler climbs in.</summary>
    public BlockPos Column = null!;
    public bool Up;
    /// <summary>The climb ends at a floor the ladder runs past, not at the ladder's end (0.212.2).</summary>
    public bool MidExit;
    /// <summary>Ladders the settler puts up itself before climbing (see ColonyManager.Scaffold.cs), or null for a ladder already there.</summary>
    public List<BlockPos>? ToPlace;
    /// <summary>The side of the ladders the wall is on.</summary>
    public BlockFacing? WallSide;
    /// <summary>Set when the settler fell off the ladder on the way up, so the climb can be tried again.</summary>
    public bool Fell;

    /// <summary>A climb down that has not dropped at all in this long is set over the ladder's hole (0.200.0).</summary>
    const long NudgeMs = 1200;

    bool steppingOff;
    bool nudged;
    double lastY, highestY;
    long lastProgressMs;
    long beganMs;

    /// <summary>
    /// Set when the climb did not work but both ends are sound, so the settler was set down at the far end
    /// (0.200.0). In the overnight test the Mayor stood on top of the Residence's ladder for days: the push
    /// towards the ladder never got her off its top edge, and the climb was simply tried again every 40 seconds.
    /// </summary>
    public bool Carried;

    /// <summary>
    /// The ladder within radius that best gets the settler towards goal's height, with a spot to stand at each
    /// end, or null. Only for goals at least two blocks higher or lower.
    /// </summary>
    /// <remarks>
    /// 0.212.0 (pathfinding plan, fix 2): around, when given, is where to look instead of around the settler (the
    /// goal: a cellar or an upper floor the settler is still far from), and startSlack is how many blocks higher or
    /// lower than the settler's feet the ladder's near end may be (the pathfinder walks there first).
    /// </remarks>
    public static LadderClimb? Find(ColonyManager manager, EntityAgent entity, Vec3d goal, int radius, ICollection<BlockPos> skip, Vec3d? around = null, int startSlack = 1)
    {
        var ba = entity.World.BlockAccessor;
        var here = entity.Pos.AsBlockPos;
        var centre = around?.AsBlockPos ?? here;
        int rise = (int)Math.Floor(goal.Y) - here.Y;
        if (Math.Abs(rise) < MinHeight) return null;
        bool up = rise > 0;
        int low = Math.Min(here.Y, (int)Math.Floor(goal.Y)) - 2, high = Math.Max(here.Y, (int)Math.Floor(goal.Y)) + 2;
        high = Math.Min(high, low + 40);

        LadderClimb? best = null;
        double bestScore = double.MaxValue;
        var pos = new BlockPos(here.dimension);
        for (int dx = -radius; dx <= radius; dx++)
        for (int dz = -radius; dz <= radius; dz++)
        {
            if (dx * dx + dz * dz > radius * radius) continue;
            int x = centre.X + dx, z = centre.Z + dz;
            if (ba.GetChunkAtBlockPos(x, here.Y, z) == null) continue;
            // Each run of climbable blocks in this column.
            int y = low;
            while (y <= high)
            {
                pos.Set(x, y, z);
                if (!IsLadder(ba, pos)) { y++; continue; }
                int bottom = y;
                while (y <= high + 20 && IsLadder(ba, pos.Set(x, y + 1, z))) y++;
                int top = y;
                y++;
                if (top - bottom + 1 < MinHeight) continue;
                // It has to start near the settler's feet and lead the right way.
                // 0.212.2 (Aaron's Cook's Hut): a ladder that runs past a floor, from the cellar to the upper floor,
                // is got on at that floor and left at the floor the goal is on, not only at its two ends.
                int goalY = (int)Math.Floor(goal.Y);
                bool midStart = here.Y > bottom && here.Y <= top;
                int startY = midStart ? here.Y : up ? bottom : top + 1;
                int endY = up ? (goalY > startY && goalY <= top ? goalY : top + 1) : (goalY < startY && goalY > bottom ? goalY : bottom);
                bool midExit = up ? endY != top + 1 : endY != bottom;
                if (Math.Abs(startY - here.Y) > startSlack || (up ? endY <= here.Y + 1 : endY >= here.Y - 1)) continue;

                var column = new BlockPos(x, bottom, z, here.dimension);
                var startAt = new BlockPos(x, startY, z, here.dimension);
                // Part-way up a ladder the settler stands on the floor beside the shaft, not over the hole.
                var start = (midStart ? manager.FreeSpotNear(entity, startAt, 1, minRadius: 1) : null) ?? manager.FreeSpotNear(entity, startAt, 1);
                if (midStart && start != null && Math.Abs(start.Y - startY) > 1.1) start = null;
                var endAt = new BlockPos(x, endY, z, here.dimension);
                // Going up, step off onto the block the ladder hangs on, so the settler never steps out into the air.
                var exit = (midExit ? manager.FreeSpotNear(entity, endAt, 1, minRadius: 1) : up ? OntoWall(manager, entity, x, top, z) : null)
                    // Beside the ladder when there is room, never the hole itself at the top: a settler set down over
                    // it dropped back onto the ladder (the builder at the Residence went up and down for minutes), and
                    // at the bottom the Cook worked hanging on the ladder (test 5).
                    ?? (manager.FreeSpotNear(entity, endAt, 1, minRadius: 1) is { } side && Math.Abs(side.Y - endY) < 0.6 ? side : null)
                    ?? manager.FreeSpotNear(entity, endAt, 1);
                if (start == null || exit == null || Math.Abs(exit.Y - endY) > 1.5) continue;
                double gained = Math.Min(Math.Abs(endY - here.Y), Math.Abs(rise));
                double score = start.DistanceTo(entity.Pos.XYZ) + Horizontal(exit, goal) + 2 * Math.Abs(goal.Y - exit.Y) - gained;
                if (skip.Contains(column) || score >= bestScore) continue;
                bestScore = score;
                best = new LadderClimb { Start = start, Exit = exit, Column = column, Up = up, MidExit = midExit };
            }
        }
        return best;
    }

    /// <summary>
    /// The spot on top of the block the ladder at the top of a column hangs on, or null if the settler cannot
    /// stand there. The ladder's "side" variant names the wall side (as ColonyManager.PlaceScaffold sets it);
    /// for ladders without it, any solid block beside the top ladder.
    /// </summary>
    static Vec3d? OntoWall(ColonyManager manager, EntityAgent entity, int x, int top, int z)
    {
        var ba = entity.World.BlockAccessor;
        int dim = entity.Pos.Dimension;
        var ladder = ba.GetBlock(new BlockPos(x, top, z, dim), BlockLayersAccess.Solid);
        var sides = new List<BlockFacing>();
        if (BlockFacing.FromCode(ladder.Variant["side"]) is { IsHorizontal: true } side) sides.Add(side);
        foreach (var face in BlockFacing.HORIZONTALS) if (!sides.Contains(face)) sides.Add(face);
        foreach (var face in sides)
        {
            var wall = new BlockPos(x + face.Normali.X, top, z + face.Normali.Z, dim);
            if (!ba.GetBlock(wall).SideSolid[face.Opposite.Index]) continue;
            var spot = wall.UpCopy();
            if (manager.CanStandAt(entity, spot)) return new Vec3d(spot.X + 0.5, spot.Y, spot.Z + 0.5);
        }
        return null;
    }

    /// <summary>
    /// For a settler hanging part-way on a ladder (0.209.12): the spot to stand on at the end of that ladder nearer
    /// the goal's height, or null when the settler is not on a ladder. The game's pathfinder treats a ladder shaft
    /// as a drop and walks settlers into it; the ladder then catches them half-way, where no path starts and where
    /// Find does not look (it wants the settler at one end). Aaron saw the cook stand in the Cook's Hut shaft, two
    /// blocks under the floor, for good.
    /// </summary>
    public static Vec3d? OffLadderSpot(ColonyManager manager, EntityAgent entity, Vec3d goal)
    {
        var ba = entity.World.BlockAccessor;
        var here = entity.Pos.AsBlockPos;
        var at = here.Copy();
        if (!IsLadder(ba, at))
        {
            // Standing on the top edge of a ladder: the ladder is the block under the feet.
            at.Y--;
            if (!IsLadder(ba, at)) return null;
        }
        else
        {
            // At the foot of a ladder, on solid ground: nothing to do.
            var under = here.DownCopy();
            if (!IsLadder(ba, under) && ba.GetBlock(under).GetCollisionBoxes(ba, under) is { Length: > 0 }) return null;
        }
        int x = at.X, z = at.Z, dim = at.dimension;
        int bottom = at.Y, top = at.Y;
        var p = new BlockPos(dim);
        while (bottom > at.Y - 40 && IsLadder(ba, p.Set(x, bottom - 1, z))) bottom--;
        while (top < at.Y + 40 && IsLadder(ba, p.Set(x, top + 1, z))) top++;

        Vec3d? Upper()
        {
            var spot = OntoWall(manager, entity, x, top, z) ?? manager.FreeSpotNear(entity, new BlockPos(x, top + 1, z, dim), 1);
            return spot != null && Math.Abs(spot.Y - (top + 1)) <= 1.5 && !(Math.Abs(spot.X - (x + 0.5)) < 0.1 && Math.Abs(spot.Z - (z + 0.5)) < 0.1) ? spot : null;
        }
        Vec3d? Lower()
        {
            var foot = new BlockPos(x, bottom, z, dim);
            var spot = (manager.FreeSpotNear(entity, foot, 1, minRadius: 1) is { } side && Math.Abs(side.Y - bottom) < 0.6 ? side : null) ?? manager.FreeSpotNear(entity, foot, 1);
            return spot != null && Math.Abs(spot.Y - bottom) <= 1.5 ? spot : null;
        }
        bool up = goal.Y > entity.Pos.Y + 0.75;
        // The floor the goal is on, when the ladder runs past it (0.212.2).
        int goalY = (int)Math.Floor(goal.Y);
        if (goalY > bottom && goalY <= top && manager.FreeSpotNear(entity, new BlockPos(x, goalY, z, dim), 1, minRadius: 1) is { } floorSpot && Math.Abs(floorSpot.Y - goalY) <= 1.1)
            return floorSpot;
        // Else the end nearer the goal's height (0.212.2): a goal just above a settler hanging near the top sent it
        // back to the bottom, and it climbed again, for ever.
        up = Math.Abs(goal.Y - (top + 1)) < Math.Abs(goal.Y - bottom);
        return up ? Upper() ?? Lower() : Lower() ?? Upper();
    }

    static double Horizontal(Vec3d a, Vec3d b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

    static bool IsLadder(IBlockAccessor ba, BlockPos pos)
    {
        var block = ba.GetBlock(pos, BlockLayersAccess.Solid);
        return block.Id != 0 && (block.Climbable || block.IsClimbable(pos));
    }

    public void Begin(EntityAgent entity)
    {
        steppingOff = false;
        nudged = false;
        Carried = false;
        lastY = highestY = entity.Pos.Y;
        Fell = false;
        lastProgressMs = beganMs = entity.World.ElapsedMilliseconds;
        entity.Pos.Yaw = (float)Math.Atan2(Column.X + 0.5 - entity.Pos.X, Column.Z + 0.5 - entity.Pos.Z);
    }

    /// <summary>Steers one step of the climb. Returns true when done, false while climbing; sets failed when it got nowhere.</summary>
    public bool Tick(EntityAgent entity, float speed, out bool failed)
    {
        failed = false;
        var pos = entity.Pos;
        var controls = entity.Controls;
        long now = entity.World.ElapsedMilliseconds;
        if (Math.Abs(pos.Y - lastY) > 0.5 || steppingOff)
        {
            if (Math.Abs(pos.Y - lastY) > 0.5) lastY = pos.Y;
            if (!steppingOff) lastProgressMs = now;
        }
        if (now - lastProgressMs > NoProgressMs)
        {
            controls.WalkVector.Set(0, 0, 0);
            failed = !CarryToExit(entity);
            return true;
        }
        // Going down and still on the ladder's top edge: stand over the hole, so the ladder takes hold.
        if (!Up && !steppingOff && !nudged && now - beganMs > NudgeMs && Math.Abs(pos.Y - highestY) < 0.2)
        {
            nudged = true;
            SettlerJump.To(entity, Column.X + 0.5, pos.Y, Column.Z + 0.5);
        }

        // Fell off on the way up: stop, so the walk is planned again from where it landed.
        highestY = Math.Max(highestY, pos.Y);
        if (Up && highestY - pos.Y > 1.5)
        {
            controls.WalkVector.Set(0, 0, 0);
            Fell = failed = true;
            return true;
        }

        bool atHeight = Up ? pos.Y >= Exit.Y - 0.05 : pos.Y <= Exit.Y + 0.3 && (entity.OnGround || MidExit);
        if (atHeight && !steppingOff)
        {
            steppingOff = true;
            lastProgressMs = now;
        }

        // Towards the ladder while climbing; towards the exit spot when stepping off.
        double tx = steppingOff ? Exit.X : Column.X + 0.5, tz = steppingOff ? Exit.Z : Column.Z + 0.5;
        double dx = tx - pos.X, dz = tz - pos.Z;
        double dist = Math.Sqrt(dx * dx + dz * dz);
        // Done only once it stands on the exit block, not while it still hangs at the ladder's top.
        if (steppingOff && dist < 0.35 && Math.Abs(pos.Y - Exit.Y) < (Up ? 0.3 : 0.8) && (!Up || entity.OnGround))
        {
            controls.WalkVector.Set(0, 0, 0);
            return true;
        }
        if (steppingOff && now - lastProgressMs > NoProgressMs)
        {
            failed = !CarryToExit(entity);
            return true;
        }
        // Never slower than half speed: easing off close to the ladder left a settler creeping on its top edge.
        double sideways = dist < 0.05 ? 0 : Math.Max(0.5, Math.Min(1, dist)) * speed / dist;
        double vertical = steppingOff ? (Up ? speed * 0.5 : 0) : (Up ? speed : -speed);
        controls.WalkVector.Set(dx * sideways, vertical, dz * sideways);
        if (dist > 0.05) pos.Yaw = (float)Math.Atan2(dx, dz);
        return false;
    }

    /// <summary>
    /// The climb got nowhere: when the far end is still a spot to stand on and no more than a short ladder
    /// away, the settler is set down there, as if it had climbed. False when the far end is no good.
    /// </summary>
    bool CarryToExit(EntityAgent entity)
    {
        if (Fell || ToPlace != null) return false;
        if (Math.Abs(Exit.Y - entity.Pos.Y) > 24 || Horizontal(Exit, entity.Pos.XYZ) > 4) return false;
        var feet = new BlockPos((int)Math.Floor(Exit.X), (int)Math.Floor(Exit.Y + 0.01), (int)Math.Floor(Exit.Z), entity.Pos.Dimension);
        var ba = entity.World.BlockAccessor;
        if (entity.World.CollisionTester.IsColliding(ba, entity.CollisionBox, new Vec3d(Exit.X, Exit.Y + 0.01, Exit.Z), false)) return false;
        var below = feet.DownCopy();
        var floor = ba.GetBlock(below).GetCollisionBoxes(ba, below);
        if (floor == null || floor.Length == 0) return false;
        entity.Controls.WalkVector.Set(0, 0, 0);
        entity.Pos.Motion.Set(0, 0, 0);
        SettlerJump.To(entity, Exit.X, Exit.Y + 0.01, Exit.Z);
        Carried = true;
        return true;
    }
}
