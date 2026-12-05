using System;
using System.Collections.Generic;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CreateAColony.Colonies;

/// <summary>
/// 0.215.0 "crafting you can watch" (Aaron, 5 Dec: the game's real anvil rules). Picks a smith's next hammer strike the
/// way a player would, using the game's own anvil moves on the real anvil: a plain hit (spreads metal down and out), an
/// upset towards one of four sides (pushes one voxel over), or a split (cuts one voxel off). Each strike is tried on a
/// copy of the work and the one that brings it closest to the recipe is chosen. When no move helps, extra metal is
/// split off; when metal is short, another ingot is laid on. The game decides what each move does, so the piece
/// changes exactly as it would under a player's hammer.
/// </summary>
public static class SmithPlanner
{
    public enum Op { Hit, UpsetNorth, UpsetEast, UpsetSouth, UpsetWest, Split, AddIngot, Shift, Done }

    /// <summary>One strike: what and where. A Shift (the last resort, see Next) also says where the metal goes.</summary>
    public readonly record struct Strike(Op Op, int X, int Y, int Z, int ToX = 0, int ToY = 0, int ToZ = 0);

    static readonly Op[] Moves = { Op.Hit, Op.UpsetNorth, Op.UpsetEast, Op.UpsetSouth, Op.UpsetWest };

    /// <summary>The recipe shape as the anvil wants it (16 x 6 x 16).</summary>
    public static bool[,,] Goal(bool[,,] recipeVoxels)
    {
        var goal = new bool[16, 6, 16];
        for (int x = 0; x < 16 && x < recipeVoxels.GetLength(0); x++)
            for (int y = 0; y < 6 && y < recipeVoxels.GetLength(1); y++)
                for (int z = 0; z < 16 && z < recipeVoxels.GetLength(2); z++)
                    goal[x, y, z] = recipeVoxels[x, y, z];
        return goal;
    }

    public static bool Matches(byte[,,] v, bool[,,] goal)
    {
        for (int x = 0; x < 16; x++)
            for (int y = 0; y < 6; y++)
                for (int z = 0; z < 16; z++)
                    if ((v[x, y, z] == 1) != goal[x, y, z] || v[x, y, z] == 2) return false;
        return true;
    }

    /// <summary>Voxels that differ from the recipe (missing or extra), for the progress shown in the window.</summary>
    public static int Mismatch(byte[,,] v, bool[,,] goal)
    {
        int n = 0;
        for (int x = 0; x < 16; x++)
            for (int y = 0; y < 6; y++)
                for (int z = 0; z < 16; z++)
                    if ((v[x, y, z] == 1) != goal[x, y, z] || v[x, y, z] == 2) n++;
        return n;
    }

    /// <summary>
    /// The next strike on this anvil's work, or Done when it matches. First the game's own moves (hit and upset) that
    /// bring the work closer; when none does, the extra metal that is hardest to use is split off while there is more
    /// than the gaps need. When the metal left is just enough but no move gets it into the gaps, the smith works one
    /// voxel of it across into a gap per strike (a Shift), so a piece never gets stuck and no metal is lost or made.
    /// More metal is only laid on (AddIngot) when there is less than the recipe needs.
    /// </summary>
    public static Strike Next(BlockEntityAnvil anvil, bool[,,] goal, bool mayAddIngot, HashSet<ulong>? seen = null, bool strict = false)
    {
        var now = anvil.Voxels;
        if (Matches(now, goal)) return new Strike(Op.Done, 0, 0, 0);
        int need = 0, metal = 0;
        foreach (bool g in goal) if (g) need++;
        foreach (byte b in now) if (b == 1) metal++;
        // Short of metal: the next ingot goes on as soon as all of it fits, as a player lays one on after hammering down.
        if (mayAddIngot && metal < need)
        {
            var test = (byte[,,])now.Clone();
            if (ItemIngot.AddVoxelsFromIngot(ref test) >= ItemIngot.VoxelCount) return new Strike(Op.AddIngot, 0, 0, 0);
        }
        double best = Score(now, goal, need);
        Strike? pick = null;
        try
        {
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 6; y++)
                    for (int z = 0; z < 16; z++)
                    {
                        byte m = now[x, y, z];
                        if (m != 1) continue;
                        foreach (var op in Moves)
                        {
                            if (op == Op.Hit && y == 0) continue;
                            if (op != Op.Hit && y < 5 && now[x, y + 1, z] != 0) continue;
                            Try(anvil, now, goal, need, new Strike(op, x, y, z), ref best, ref pick, seen, strict ? Mismatch(now, goal) : int.MaxValue);
                        }
                    }
        }
        finally
        {
            anvil.Voxels = now;
        }
        if (pick is { } chosen) return chosen;
        // Slag from a bloom always comes off first.
        for (int y = 5; y >= 0; y--)
            for (int x = 0; x < 16; x++)
                for (int z = 0; z < 16; z++)
                    if (now[x, y, z] == 2) return new Strike(Op.Split, x, y, z);
        int extras = Extras(now, goal), missing = Missing(now, goal);
        if (extras > 0 && (extras > missing || missing == 0) && HardestExtra(now, goal) is { } spare) return new Strike(Op.Split, spare.X, spare.Y, spare.Z);
        if (missing > 0 && extras > 0 && HardestExtra(now, goal) is { } from && NearestGap(now, goal, from) is { } to)
            return new Strike(Op.Shift, from.X, from.Y, from.Z, to.X, to.Y, to.Z);
        return mayAddIngot && missing > 0 ? new Strike(Op.AddIngot, 0, 0, 0) : new Strike(Op.Done, 0, 0, 0);
    }

    static void Try(BlockEntityAnvil anvil, byte[,,] now, bool[,,] goal, int need, Strike strike, ref double best, ref Strike? pick, HashSet<ulong>? seen, int wrongBefore)
    {
        var copy = (byte[,,])now.Clone();
        anvil.Voxels = copy;
        Apply(anvil, strike);
        // Never back to a shape it already had: that would go round in circles.
        if (seen != null && seen.Contains(Hash(anvil.Voxels))) return;
        // Finishing (strict): only a move that puts more voxels right.
        if (wrongBefore != int.MaxValue && Mismatch(anvil.Voxels, goal) >= wrongBefore) return;
        double score = Score(anvil.Voxels, goal, need);
        if (score < best - 1e-6)
        {
            best = score;
            pick = strike;
        }
    }

    /// <summary>A fingerprint of the work's shape.</summary>
    public static ulong Hash(byte[,,] v)
    {
        ulong h = 1469598103934665603UL;
        foreach (byte b in v)
        {
            h ^= b;
            h *= 1099511628211UL;
        }
        return h;
    }

    /// <summary>
    /// Every strike from this shape to the recipe, worked out on a spare anvil (away from the game, so it can take its
    /// time). At most maxStrikes; the list ends with the strike that finishes the piece, or is cut short.
    /// </summary>
    public static List<Strike> Plan(byte[,,] start, bool[,,] goal, int maxStrikes, int ingotsToAdd = 0)
    {
        var anvil = new BlockEntityAnvil { Voxels = (byte[,,])start.Clone() };
        var plan = new List<Strike>();
        var seen = new HashSet<ulong> { Hash(anvil.Voxels) };
        bool finishing = false;
        while (plan.Count < maxStrikes)
        {
            var s = Next(anvil, goal, ingotsToAdd > 0, seen, finishing);
            // Once no move of the hammer helps, it finishes the piece voxel by voxel and never goes back to shaping.
            if (s.Op is Op.Split or Op.Shift or Op.AddIngot) finishing = true;
            if (s.Op == Op.Done) break;
            if (s.Op == Op.AddIngot) ingotsToAdd--;
            Apply(anvil, s);
            seen.Add(Hash(anvil.Voxels));
            plan.Add(s);
        }
        return plan;
    }

    /// <summary>Does the strike on the anvil's own voxels, by the game's own rules.</summary>
    public static void Apply(BlockEntityAnvil anvil, Strike s)
    {
        var at = new Vec3i(s.X, s.Y, s.Z);
        switch (s.Op)
        {
            case Op.Hit: anvil.OnHit(at); break;
            case Op.UpsetNorth: anvil.OnUpset(at, BlockFacing.NORTH); break;
            case Op.UpsetEast: anvil.OnUpset(at, BlockFacing.EAST); break;
            case Op.UpsetSouth: anvil.OnUpset(at, BlockFacing.SOUTH); break;
            case Op.UpsetWest: anvil.OnUpset(at, BlockFacing.WEST); break;
            case Op.Split: anvil.OnSplit(at); break;
            case Op.AddIngot: ItemIngot.AddVoxelsFromIngot(ref anvil.Voxels); break;
            case Op.Shift:
                if (anvil.Voxels[s.X, s.Y, s.Z] == 1 && anvil.Voxels[s.ToX, s.ToY, s.ToZ] == 0)
                {
                    anvil.Voxels[s.X, s.Y, s.Z] = 0;
                    anvil.Voxels[s.ToX, s.ToY, s.ToZ] = 1;
                }
                break;
        }
    }

    /// <summary>
    /// How much work is left, in strikes, roughly: the metal that must travel to the gaps counts its distance (one strike
    /// a step), every other extra voxel one strike to split off, and metal short of the recipe a lot (a whole new ingot).
    /// So a split is only worth it for metal that is truly spare, and needed metal is pushed towards the gaps.
    /// </summary>
    static double Score(byte[,,] v, bool[,,] goal, int need)
    {
        int slag = 0;
        var gaps = new List<(int X, int Y, int Z)>();
        var extras = new List<(int X, int Y, int Z)>();
        for (int x = 0; x < 16; x++)
            for (int y = 0; y < 6; y++)
                for (int z = 0; z < 16; z++)
                {
                    byte m = v[x, y, z];
                    if (m == 2) slag++;
                    else if (goal[x, y, z] && m != 1) gaps.Add((x, y, z));
                    else if (m == 1 && !goal[x, y, z]) extras.Add((x, y, z));
                }
        int missing = gaps.Count;
        double score = slag * 2.0 + missing * 0.25;
        if (missing > extras.Count) score += (missing - extras.Count) * 40.0;
        if (extras.Count == 0) return score;
        var costs = new List<int>(extras.Count);
        foreach (var e in extras)
        {
            if (missing == 0)
            {
                costs.Add(0);
                continue;
            }
            // Metal lying under other metal has to wait for that to move first.
            int above = 0;
            for (int y = e.Y + 1; y < 6; y++) if (v[e.X, y, e.Z] != 0) above++;
            int best = int.MaxValue;
            foreach (var g in gaps)
            {
                // Pushed along the top of the work one step a strike, then over the edge into the gap.
                // A gap on the bottom is filled from the layer above it (over the edge); a higher gap from its own layer.
                int travel = Math.Max(1, g.Y);
                int c = Math.Abs(e.X - g.X) + Math.Abs(e.Z - g.Z) + 2 * Math.Abs(e.Y - travel) + 2 * above;
                if (c < best) best = c;
            }
            costs.Add(best);
        }
        costs.Sort();
        for (int i = 0; i < costs.Count; i++)
        {
            // The cheapest extras fill the gaps; the rest are split off, one strike each.
            score += i < missing ? Math.Min(costs[i], 60) : 0.9;
        }
        return score;
    }

    static int Extras(byte[,,] v, bool[,,] goal)
    {
        int n = 0;
        for (int x = 0; x < 16; x++) for (int y = 0; y < 6; y++) for (int z = 0; z < 16; z++) if (v[x, y, z] == 1 && !goal[x, y, z] || v[x, y, z] == 2) n++;
        return n;
    }

    static int Missing(byte[,,] v, bool[,,] goal)
    {
        int n = 0;
        for (int x = 0; x < 16; x++) for (int y = 0; y < 6; y++) for (int z = 0; z < 16; z++) if (goal[x, y, z] && v[x, y, z] != 1) n++;
        return n;
    }

    /// <summary>The extra metal that is costliest to bring to a gap (by the same reckoning as Score): top layers first.</summary>
    static Vec3i? HardestExtra(byte[,,] v, bool[,,] goal) => HardestExtra(v, goal, true) ?? HardestExtra(v, goal, false);

    static Vec3i? HardestExtra(byte[,,] v, bool[,,] goal, bool topOnly)
    {
        Vec3i? best = null;
        int bestCost = -1;
        for (int y = 5; y >= 0; y--)
            for (int x = 0; x < 16; x++)
                for (int z = 0; z < 16; z++)
                {
                    if (v[x, y, z] != 1 || goal[x, y, z]) continue;
                    // Only metal with nothing on top: a split or a shift never leaves metal hanging in the air.
                    if (topOnly && y < 5 && v[x, y + 1, z] != 0) continue;
                    int cost = 0;
                    var gap = NearestGap(v, goal, new Vec3i(x, y, z));
                    if (gap != null) cost = Math.Abs(gap.X - x) + Math.Abs(gap.Z - z) + 2 * Math.Abs(y - Math.Max(1, gap.Y));
                    if (cost > bestCost)
                    {
                        bestCost = cost;
                        best = new Vec3i(x, y, z);
                    }
                }
        return best;
    }

    /// <summary>The gap nearest to a voxel that has something under it (or is on the bottom), so metal put there rests.</summary>
    static Vec3i? NearestGap(byte[,,] v, bool[,,] goal, Vec3i from) => NearestGap(v, goal, from, true) ?? NearestGap(v, goal, from, false);

    /// <summary>
    /// The nearest gap; with <paramref name="restingOnly"/> only one with metal under it (or on the bottom). Pieces with
    /// overhangs (a hoe's socket, a boss's rim) have gaps over nothing: the anvil keeps metal there as a player gets it,
    /// by building up and cutting away underneath.
    /// </summary>
    static Vec3i? NearestGap(byte[,,] v, bool[,,] goal, Vec3i from, bool restingOnly)
    {
        Vec3i? best = null;
        int bestD = int.MaxValue;
        for (int x = 0; x < 16; x++)
            for (int y = 0; y < 6; y++)
                for (int z = 0; z < 16; z++)
                {
                    if (!goal[x, y, z] || v[x, y, z] == 1) continue;
                    if (restingOnly && y > 0 && v[x, y - 1, z] == 0) continue;
                    int d = Math.Abs(x - from.X) + Math.Abs(y - from.Y) + Math.Abs(z - from.Z);
                    if (d < bestD)
                    {
                        bestD = d;
                        best = new Vec3i(x, y, z);
                    }
                }
        return best;
    }
}
