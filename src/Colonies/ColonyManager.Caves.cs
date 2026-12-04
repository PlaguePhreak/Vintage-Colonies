using System;
using System.Collections.Generic;
using System.Linq;
using CreateAColony.Settlers;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CreateAColony.Colonies;

/// <summary>
/// Caves mode of the Explorer (0.210.1, Aaron, 4 Dec 2026). The explorer notes cave mouths while it looks over
/// the land. In Caves mode it walks into them and works its way through, nearest unseen floor first: it hangs a
/// wall torch about every CaveTorchSpacing blocks, hangs ladders down every drop of two blocks or more and
/// leaves them there, marks every ore it sees (map marker and a hint for the prospectors and miners), breaks
/// loot vessels and takes the loot home. There is no depth limit.
/// </summary>
public partial class ColonyManager
{
    public enum CaveWork { Walk, Ladders }

    /// <summary>What the cave explorer does next: where to stand, and for ladders the shaft cells to hang them in.</summary>
    public record CaveJob(CaveWork Kind, BlockPos Stand, List<BlockPos>? Shaft = null, BlockFacing? WallSide = null);

    const int CaveCellSize = 4;
    static long CaveCell(int x, int y, int z) =>
        ((long)Math.Floor(x / (double)CaveCellSize) & 0xFFFFFF) | (((long)Math.Floor(z / (double)CaveCellSize) & 0xFFFFFF) << 24) | (((long)(y / CaveCellSize) & 0xFFFF) << 48);
    static long CaveCell(BlockPos p) => CaveCell(p.X, p.Y, p.Z);
    public static long CaveCellOf(BlockPos p) => CaveCell(p.X, p.Y, p.Z);

    public bool IsUnderRoof(BlockPos pos) => sapi.World.BlockAccessor.GetChunkAtBlockPos(pos) != null && Roofed(sapi.World.BlockAccessor, pos);

    /// <summary>Ladders the longest drop it met needs, when it had too few.</summary>
    public int CaveLaddersShort(Building hut) => caveShort.GetValueOrDefault(hut.BuildingId);

    static bool IsLadderBlock(IBlockAccessor ba, BlockPos pos)
    {
        var block = ba.GetBlock(pos, BlockLayersAccess.Solid);
        return block.Id != 0 && (block.Climbable || block.HasBehavior<BlockBehaviorLadder>());
    }

    /// <summary>Under a roof of ground: at least three blocks under the top of the land there.</summary>
    bool Roofed(IBlockAccessor ba, BlockPos pos) => pos.Y <= ba.GetTerrainMapheightAt(pos) - 3;

    /// <summary>A cell a settler can be in: two open blocks.</summary>
    static bool Room(IBlockAccessor ba, BlockPos pos) => Open(ba, pos) && Open(ba, pos.UpCopy());

    /// <summary>Something to stand on under the cell: a floor, or a ladder in it or under it.</summary>
    static bool Supported(IBlockAccessor ba, BlockPos pos) => HasFloor(ba, pos) || IsLadderBlock(ba, pos) || IsLadderBlock(ba, pos.DownCopy());

    /// <summary>Remembers a cave mouth the explorer saw from the land: a roofed spot to stand on, one per CaveSpotSpacing blocks.</summary>
    void NoteCaveSpot(Building hut, IBlockAccessor ba, BlockPos pos)
    {
        if (hut.Type != BuildingTypes.Explorer || hut.CaveSpots.Count >= 200) return;
        if (!Room(ba, pos) || !HasFloor(ba, pos) || !Open(ba, pos.UpCopy(2))) return;
        int spacing = Math.Max(4, Config.CaveSpotSpacing);
        if (hut.CaveSpots.Any(s => s.HorDistanceSqTo(pos.X, pos.Z) < spacing * spacing && Math.Abs(s.Y - pos.Y) < spacing)) return;
        if (hut.CavesDone.Any(s => s.HorDistanceSqTo(pos.X, pos.Z) < spacing * spacing && Math.Abs(s.Y - pos.Y) < spacing)) return;
        hut.CaveSpots.Add(pos.Copy());
    }

    /// <summary>Sets whether an Explorer's Hut's explorer walks the land or goes into caves (ExploreModes).</summary>
    public string? SetExploreMode(Colony colony, Building hut, string mode)
    {
        if (hut.Type != BuildingTypes.Explorer || !ExploreModes.All.Contains(mode)) return "createacolony:bad-building";
        hut.ExploreMode = mode;
        // No cave known yet: it looks over its land again, this time noting the cave mouths.
        if (mode == ExploreModes.Caves && hut.CaveSpots.Count == 0 && hut.CavesDone.Count == 0) hut.Explored.Clear();
        MarkDirty(colony);
        return null;
    }

    /// <summary>
    /// The cave explorer's next job, or null when it knows no cave with anything left to see. Under ground it
    /// searches the cave from where it stands, the way a walker gets around (level steps, one block up, any drop
    /// down, ladders up), for the nearest floor it has not seen; a drop of two or more on the way without ladders
    /// becomes a ladder job first. On the land it goes to the nearest cave mouth it noted.
    /// </summary>
    public CaveJob? NextCaveJob(Colony colony, Building hut, CitizenRecord citizen, BlockPos from, System.Func<BlockPos, bool> skip)
    {
        var ba = sapi.World.BlockAccessor;
        var seen = new HashSet<long>(hut.CaveSeen);
        if (Roofed(ba, from) || hut.CaveSpots.Any(s => s.DistanceTo(from) < 6))
        {
            if (SearchCave(colony, hut, citizen, from, seen, skip) is { } job) return job;
            // Nothing left to see from here: this cave is done.
            int spacing = Math.Max(4, Config.CaveSpotSpacing) * 3;
            foreach (var done in hut.CaveSpots.Where(s => s.HorDistanceSqTo(from.X, from.Z) < spacing * spacing).ToList())
            {
                hut.CaveSpots.Remove(done);
                hut.CavesDone.Add(done);
            }
            AddStat(hut, "caves");
            MarkDirty(colony);
        }
        var next = hut.CaveSpots.Where(s => !skip(s)).OrderBy(s => s.DistanceTo(from)).FirstOrDefault();
        return next == null ? null : new CaveJob(CaveWork.Walk, next.Copy());
    }

    CaveJob? SearchCave(Colony colony, Building hut, CitizenRecord citizen, BlockPos from, HashSet<long> seen, System.Func<BlockPos, bool> skip)
    {
        var ba = sapi.World.BlockAccessor;
        int reach = Math.Max(16, Config.CaveSearchReach), limit = Math.Max(500, Config.CaveSearchCells);
        int ladders = PackCount(citizen, IsLadderStack);
        // Start on the floor under the explorer.
        var start = from.Copy();
        for (int i = 0; i < 4 && !Supported(ba, start) && Open(ba, start.DownCopy()); i++) start.Down();
        var parent = new Dictionary<BlockPos, BlockPos?> { [start] = null };
        var queue = new Queue<BlockPos>();
        queue.Enqueue(start);
        BlockPos? found = null;
        while (queue.Count > 0 && parent.Count < limit)
        {
            var c = queue.Dequeue();
            bool supported = Supported(ba, c);
            if (supported && !c.Equals(start) && !seen.Contains(CaveCell(c)) && !skip(c) && HasFloor(ba, c) && CanWorkAt(colony, c))
            {
                found = c;
                break;
            }
            void Try(BlockPos n)
            {
                if (parent.ContainsKey(n) || Math.Abs(n.X - from.X) > reach || Math.Abs(n.Z - from.Z) > reach || n.Y < 2) return;
                if (ba.GetChunkAtBlockPos(n) == null || !Room(ba, n) || !Roofed(ba, n)) return;
                parent[n] = c;
                queue.Enqueue(n);
            }
            if (supported)
            {
                foreach (var face in BlockFacing.HORIZONTALS)
                {
                    var n = c.AddCopy(face);
                    if (Open(ba, n)) Try(n);
                    else if (Open(ba, c.UpCopy(2))) Try(n.Up()); // one step up
                }
            }
            if (Open(ba, c.DownCopy()) && !HasFloor(ba, c)) Try(c.DownCopy());
            if (IsLadderBlock(ba, c) || IsLadderBlock(ba, c.UpCopy())) Try(c.UpCopy());
        }
        if (found == null) return null;

        // The way there, from the start; the first drop of two or more without ladders is laddered first.
        var path = new List<BlockPos>();
        for (BlockPos? p = found; p != null; p = parent[p]) path.Add(p);
        path.Reverse();
        for (int i = 1; i < path.Count; i++)
        {
            if (path[i].Y >= path[i - 1].Y || path[i].X != path[i - 1].X || path[i].Z != path[i - 1].Z) continue;
            int end = i;
            while (end + 1 < path.Count && path[end + 1].Y < path[end].Y && path[end + 1].X == path[i].X && path[end + 1].Z == path[i].Z) end++;
            var shaft = path.GetRange(i, end - i + 1); // the cells under the edge cell, top first
            int drop = shaft.Count;
            int at = i;
            i = end;
            if (drop < 2 || shaft.All(p => IsLadderBlock(ba, p))) continue;
            // Stand on the floor the walker stepped off, beside the top of the shaft.
            var edge = path[at - 1];
            var stand = at >= 2 ? path[at - 2] : null;
            if (stand == null || !HasFloor(ba, stand) || stand.Y != edge.Y) stand = BlockFacing.HORIZONTALS.Select(f => edge.AddCopy(f)).FirstOrDefault(p => Room(ba, p) && HasFloor(ba, p));
            var open = shaft.Where(p => !IsLadderBlock(ba, p)).ToList();
            if (stand == null || open.Count > ladders || open.Any(p => !CanWorkAt(colony, p)))
            {
                // No ladders for it (or nowhere to stand): leave what lies under this drop for now.
                caveShort[hut.BuildingId] = Math.Max(caveShort.GetValueOrDefault(hut.BuildingId), open.Count);
                return skip(edge) ? null : new CaveJob(CaveWork.Walk, FirstUnseenBefore(path, at - 1, seen) ?? edge);
            }
            var side = BlockFacing.HORIZONTALS.FirstOrDefault(f => edge.X + f.Normali.X == stand.X && edge.Z + f.Normali.Z == stand.Z) ?? BlockFacing.NORTH;
            return new CaveJob(CaveWork.Ladders, stand, open, side);
        }
        return new CaveJob(CaveWork.Walk, found);
    }

    /// <summary>The longest drop each explorer's hut could not ladder for want of ladders, so it asks for enough.</summary>
    readonly Dictionary<int, int> caveShort = new();

    static BlockPos? FirstUnseenBefore(List<BlockPos> path, int upTo, HashSet<long> seen)
    {
        for (int i = 1; i <= upTo && i < path.Count; i++) if (!seen.Contains(CaveCell(path[i]))) return path[i];
        return null;
    }

    /// <summary>Hangs the explorer's ladders down a drop, against the wall under where it stands. They stay there.</summary>
    public bool HangCaveLadders(Colony colony, Building hut, CitizenRecord citizen, CaveJob job)
    {
        var ba = sapi.World.BlockAccessor;
        if (job.Shaft == null || job.WallSide == null) return false;
        var open = job.Shaft.Where(p => !IsLadderBlock(ba, p)).ToList();
        if (open.Count == 0) return true;
        if (open.Any(p => !Open(ba, p)) || PackCount(citizen, IsLadderStack) < open.Count) return false;
        var stack = TakeFromPack(colony, citizen, IsLadderStack, open.Count);
        if (stack?.Block == null) return false;
        var ladder = sapi.World.GetBlock(stack.Block.CodeWithVariant("side", job.WallSide.Code)) ?? stack.Block;
        int placed = 0;
        foreach (var pos in open)
        {
            if (placed >= stack.StackSize) break;
            ba.SetBlock(ladder.Id, pos);
            ba.MarkBlockDirty(pos);
            placed++;
        }
        stack.StackSize -= placed;
        if (stack.StackSize > 0) AddToPack(colony, citizen, stack);
        AddStat(hut, "cave-ladders", placed);
        Diary(citizen, $"hung {placed} ladder(s) down a drop at {job.Shaft[0]}");
        sapi.Logger.Notification("[createacolony] [caves] {0} hung {1} ladder(s) down a drop at {2}", citizen.Name, placed, job.Shaft[0]);
        MarkDirty(colony);
        return placed == open.Count;
    }

    /// <summary>
    /// What the explorer does where it stops in a cave: counts the place as seen, marks ore and ruins around it,
    /// and hangs a torch when none is near.
    /// </summary>
    public void LookInCave(Colony colony, Building hut, CitizenRecord citizen, BlockPos at)
    {
        var ba = sapi.World.BlockAccessor;
        var seen = new HashSet<long>(hut.CaveSeen);
        for (int dx = -CaveCellSize; dx <= CaveCellSize; dx += CaveCellSize)
        for (int dz = -CaveCellSize; dz <= CaveCellSize; dz += CaveCellSize)
        {
            long cell = CaveCell(at.X + dx, at.Y, at.Z + dz);
            if (seen.Add(cell)) hut.CaveSeen.Add(cell);
        }
        int radius = Math.Max(3, Config.CaveLookRadius);
        var pos = new BlockPos(at.dimension);
        var side = new BlockPos(at.dimension);
        bool torchNear = false;
        int nests = 0;
        BlockPos? firstNest = null;
        int torchReach = Math.Max(2, Config.CaveTorchSpacing);
        for (int dx = -radius; dx <= radius; dx++)
        for (int dz = -radius; dz <= radius; dz++)
        for (int dy = -radius; dy <= radius; dy++)
        {
            pos.Set(at.X + dx, at.Y + dy, at.Z + dz);
            if (pos.Y < 1) continue;
            var block = ba.GetBlock(pos);
            if (block.Id == 0) continue;
            if (IsTorch(block) && block.LightHsv[2] > 0 && dx * dx + dy * dy + dz * dz < torchReach * torchReach) torchNear = true;
            if (IsRuinBlock(block)) AddMarker(colony, hut, "landmark-ruins", pos.ToVec3d().Add(0.5, 0.5, 0.5));
            if (IsLocustNest(block))
            {
                if (!IsNestCore(block)) continue;
                nests++;
                firstNest ??= pos.Copy();
                continue;
            }
            if (block.BlockMaterial != EnumBlockMaterial.Ore || Map.MarkerSubjects.OreKey(block) is not { } ore) continue;
            foreach (var face in BlockFacing.ALLFACES)
            {
                side.Set(pos).Add(face);
                if (ba.GetBlock(side).Id != 0) continue;
                MarkCaveOre(colony, hut, pos, block, ore);
                break;
            }
        }
        if (firstNest != null) NoteNests(colony, hut, firstNest, nests);
        if (!torchNear && HangCaveTorch(colony, citizen, at)) AddStat(hut, "cave-torches");
        AddStat(hut, "cave-looks");
        MarkDirty(colony);
    }

    /// <summary>Ore seen in a cave: its marker on the map, and a hint so the prospectors read the spot and the miners can dig it.</summary>
    void MarkCaveOre(Colony colony, Building hut, BlockPos pos, Block block, string ore)
    {
        if (BlockMarker(block, pos) is var (kind, subject)) AddMarker(colony, hut, kind, pos.ToVec3d().Add(0.5, 0.5, 0.5), subject: subject);
        double near = Math.Max(1, Config.OreHintSpacing);
        if (colony.OreHints.Any(h => h.Ore == ore && h.Pos.HorDistanceSqTo(pos.X, pos.Z) < near * near)) return;
        colony.OreHints.Add(new OreHint { Pos = pos.Copy(), Ore = ore, TotalDays = sapi.World.Calendar.TotalDays });
        AddStat(hut, "ore-hints");
    }

    /// <summary>A lit torch from the pack on a wall beside the explorer, at head height; on the floor when no wall holds one.</summary>
    bool HangCaveTorch(Colony colony, CitizenRecord worker, BlockPos at)
    {
        var ba = sapi.World.BlockAccessor;
        if (PackCount(worker, IsTorchStack) == 0) return false;
        Block? lit = null;
        BlockPos? spot = null;
        foreach (var cell in new[] { at.UpCopy(), at }.Concat(BlockFacing.HORIZONTALS.Select(f => at.AddCopy(f).Up())))
        {
            if (ba.GetBlock(cell).Id != 0 || ba.GetBlock(cell, BlockLayersAccess.Fluid).Id != 0 || !CanWorkAt(colony, cell)) continue;
            foreach (var facing in BlockFacing.HORIZONTALS)
            {
                // A torch named for a side hangs on the block on the other side of it (as TorchForLantern does).
                if (sapi.World.GetBlock(new AssetLocation("game", "torch-basic-lit-" + facing.Code)) is not { } torch) continue;
                var on = cell.AddCopy(facing.Opposite);
                if (!ba.GetBlock(on).CanAttachBlockAt(ba, torch, on, facing)) continue;
                lit = torch;
                spot = cell;
                break;
            }
            if (lit != null) break;
        }
        if (lit == null || spot == null)
        {
            if (ba.GetBlock(at).Id != 0 || !ba.GetBlock(at.DownCopy()).SideSolid[BlockFacing.UP.Index] || !CanWorkAt(colony, at)) return false;
            lit = sapi.World.GetBlock(new AssetLocation("game", "torch-basic-lit-up"));
            spot = at;
            if (lit == null) return false;
        }
        var taken = TakeFromPack(colony, worker, IsTorchStack, 1);
        if (taken == null) return false;
        ba.SetBlock(lit.Id, spot, new ItemStack(lit));
        ba.TriggerNeighbourBlockUpdate(spot);
        if (lit.Sounds?.Place != null) sapi.World.PlaySoundAt(lit.Sounds.Place, spot, 0);
        return true;
    }

    /// <summary>Asks couriers for torches and ladders for the cave explorer, enough to carry its full load.</summary>
    public void EnsureCaveSupplies(Colony colony, Building hut, int torches, int ladders)
    {
        var chest = HutStorage(colony, hut).FirstOrDefault();
        if (chest == null) return;
        string tag = RequestTag(hut);
        if (torches > 0 && !colony.Requests.Any(r => r.RequestedBy == tag && r.ItemCode == "game:torch-*")) AddRequest(colony, "game:torch-*", torches, chest.Pos, tag);
        // Any ladder will do (0.211.1, Aaron): the old request named board ladders, which need a saw.
        colony.Requests.RemoveAll(r => r.RequestedBy == tag && r.ItemCode == "game:ladder-wood-*");
        if (ladders > 0 && !colony.Requests.Any(r => r.RequestedBy == tag && r.ItemCode == "game:ladder-*")) AddRequest(colony, "game:ladder-*", ladders, chest.Pos, tag);
    }
}
