using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CreateAColony.Colonies;

/// <summary>
/// The Charcoal Burner (0.185.0): its burner makes charcoal the way a player does, in the game's own charcoal pit.
/// Each pit is a spot of soft ground near the hut. The burner digs it out (CharcoalPilesPerPit blocks deep), stacks a
/// firewood pile in each block, puts the game's charcoal pit block on top, seals it with the soil it dug and lights it.
/// The game burns it (about 18 hours) and turns the firewood into charcoal piles. The burner then opens the pit, takes
/// the charcoal, and fills the hole back in with what came out of it. More pits as the hut grows (CharcoalPitsByLevel),
/// and it stops once the colony has CharcoalKeep charcoal plus what other huts asked for.
/// </summary>
public partial class ColonyManager
{
    /// <summary>The block the game lights a charcoal pit with.</summary>
    Block? CharcoalPitBlock => sapi.World.GetBlock(new AssetLocation("game:charcoalpit"));
    Block? GroundStorageBlock => sapi.World.GetBlock(new AssetLocation("game:groundstorage"));

    static bool IsCharcoal(ItemStack s) => s.Collectible.Code.Path == "charcoal";

    /// <summary>Ground a pit can be dug in: soil, gravel and sand, and rock too since 0.214.0 (Aaron, 3 Dec).</summary>
    bool IsDiggable(Block block) => block.Code != null && (block.BlockMaterial is EnumBlockMaterial.Soil or EnumBlockMaterial.Gravel or EnumBlockMaterial.Sand
        || Config.CharcoalPitBySize && Config.CharcoalDigsRock && block.BlockMaterial == EnumBlockMaterial.Stone);

    /// <summary>How many pits the hut has at its level.</summary>
    public int CharcoalPitCount(Building hut)
    {
        if (Config.CharcoalPitBySize) return 1;
        var byLevel = Config.CharcoalPitsByLevel;
        if (byLevel.Length == 0) return 1;
        return Math.Max(1, byLevel[Math.Clamp(hut.Level, 0, byLevel.Length - 1)]);
    }

    /// <summary>How much charcoal the colony has: the warehouse, the hut and the burner.</summary>
    public int CharcoalStock(Colony colony, Building hut, CitizenRecord? burner)
    {
        int count = CountItems(WarehouseContainers(colony), IsCharcoal) + CountItems(HutStorage(colony, hut), IsCharcoal);
        if (burner != null) count += PackCount(burner, IsCharcoal);
        return count;
    }

    /// <summary>How much charcoal the burner works towards: the hut's keep plus what huts asked couriers for.</summary>
    public int CharcoalWant(Colony colony) =>
        Config.CharcoalKeep + colony.Requests.Where(r => r.Remaining > 0 && r.ItemCode.EndsWith(":charcoal")).Sum(r => r.Remaining);

    /// <summary>Firewood one pit takes: a full pile in each block of it.</summary>
    public int FirewoodPerPit()
    {
        var firewood = sapi.World.GetItem(new AssetLocation("game:firewood"));
        int pile = firewood?.GetBehavior<CollectibleBehaviorGroundStorable>()?.StorageProps?.StackingCapacity ?? 32;
        return Math.Max(1, Math.Min(pile, Config.CharcoalFirewoodPerPile)) * Math.Max(1, Config.CharcoalPilesPerPit);
    }

    /// <summary>The hut's pits, finding new spots when it has room for more (after an upgrade).</summary>
    public List<CharcoalPit> CharcoalPitsOf(Colony colony, Building hut)
    {
        int want = CharcoalPitCount(hut);
        // One pit that grows (0.214.0): idle pits from before go; burning ones are opened as usual.
        if (Config.CharcoalPitBySize && hut.CharcoalPits.Count > want && hut.CharcoalPits.RemoveAll(p => p.Stage == 0 && hut.CharcoalPits.Count > 1) > 0) MarkDirty(colony);
        if (hut.CharcoalPits.Count < want)
        {
            // Charcoal pit markers in the design (0.214.3): the pit starts at the markers; StartPit sizes and places it.
            var marks = CharcoalMarks(hut);
            var spots = marks.Count > 0 ? marks.Take(want - hut.CharcoalPits.Count).ToList() : FindPitSpots(colony, hut, want - hut.CharcoalPits.Count, 1, OldPitDepth);
            foreach (var spot in spots)
            {
                hut.CharcoalPits.Add(new CharcoalPit { Pos = spot });
                MarkDirty(colony);
            }
        }
        return hut.CharcoalPits;
    }

    /// <summary>
    /// Spots of soft ground near the hut for new pits, nearest first: outside every building, far enough from the hut
    /// and from each other that solid ground stays between them, and with nothing that burns beside the hole.
    /// </summary>
    List<BlockPos> FindPitSpots(Colony colony, Building hut, int count, int width, int depth, CharcoalPit? moving = null)
    {
        var found = new List<BlockPos>();
        var ba = sapi.World.BlockAccessor;
        var boxes = colony.Buildings.Where(b => b != hut).Select(b => BuildingBox(b)).ToList();
        int range = Math.Max(Config.CharcoalPitMinDistance + 1, Config.CharcoalPitRange) + width / 2;
        int half = (width - 1) / 2, rest = width / 2;
        var candidates = new List<(BlockPos Pos, int Dist)>();
        for (int dx = -range; dx <= range; dx++)
        {
            for (int dz = -range; dz <= range; dz++)
            {
                int dist = dx * dx + dz * dz;
                if (dist < Config.CharcoalPitMinDistance * Config.CharcoalPitMinDistance || dist > range * range) continue;
                candidates.Add((new BlockPos(hut.HutPos.X + dx, hut.HutPos.Y, hut.HutPos.Z + dz, hut.HutPos.dimension), dist));
            }
        }
        foreach (var (column, _) in candidates.OrderBy(c => c.Dist))
        {
            if (found.Count >= count) break;
            var top = SurfaceAt(column);
            if (top == null) continue;
            if (hut.CharcoalPits.Any(p => p != moving && Near(p.Pos, top)) || found.Any(p => Near(p, top))) continue;
            var lo = top.AddCopy(-half, -depth, -half);
            var hi = top.AddCopy(rest, 1, rest);
            if (boxes.Any(b => Overlaps(lo, hi, b.Min.AddCopy(-1, -4, -1), b.Max.AddCopy(1, 2, 1)))) continue;
            if (!CanWorkAt(colony, lo) || !CanWorkAt(colony, hi) || !GoodPitSpot(ba, top, width, depth)) continue;
            found.Add(top);
        }
        return found;

        bool Near(BlockPos a, BlockPos b) => Math.Abs(a.X - b.X) <= 2 + width && Math.Abs(a.Z - b.Z) <= 2 + width;
        static bool Overlaps(BlockPos aMin, BlockPos aMax, BlockPos bMin, BlockPos bMax) =>
            aMin.X <= bMax.X && aMax.X >= bMin.X && aMin.Y <= bMax.Y && aMax.Y >= bMin.Y && aMin.Z <= bMax.Z && aMax.Z >= bMin.Z;
    }

    /// <summary>Cells deep of an old one-block-wide pit: the pit block and its piles.</summary>
    int OldPitDepth => Math.Max(1, Config.CharcoalPilesPerPit) + 1;

    /// <summary>The highest solid block of a column near the hut's height, with open air above it; null for none.</summary>
    BlockPos? SurfaceAt(BlockPos column)
    {
        var ba = sapi.World.BlockAccessor;
        var pos = column.UpCopy(6);
        for (int i = 0; i < 14; i++, pos.Down())
        {
            var block = ba.GetBlock(pos);
            if (block.Id == 0 || block.Replaceable >= 6000 || block.BlockMaterial == EnumBlockMaterial.Plant) continue;
            if (ba.GetBlock(pos, BlockLayersAccess.Fluid).Id != 0) return null;
            return block.SideSolid[BlockFacing.UP.Index] ? pos.Copy() : null;
        }
        return null;
    }

    /// <summary>
    /// True when a pit dug down from top (the middle of its top layer), width across and depth deep, would be sealed as
    /// the game wants: every block of it diggable ground, solid ground all round and below, nothing that burns next to
    /// it, and room above every top block for the cover.
    /// </summary>
    bool GoodPitSpot(IBlockAccessor ba, BlockPos top, int width, int depth)
    {
        int half = (width - 1) / 2, rest = width / 2;
        for (int dx = -half; dx <= rest; dx++)
        for (int dz = -half; dz <= rest; dz++)
        {
            var column = top.AddCopy(dx, 0, dz);
            var above = ba.GetBlock(column.UpCopy());
            if (!(above.Id == 0 || above.Replaceable >= 6000)) return false;
            if (ba.GetBlock(column.UpCopy(), BlockLayersAccess.Fluid).Id != 0) return false;
            for (int d = 0; d < depth; d++)
            {
                var pos = column.DownCopy(d);
                if (!IsDiggable(ba.GetBlock(pos)) || ba.GetBlockEntity(pos) != null || ba.GetBlock(pos, BlockLayersAccess.Fluid).Id != 0) return false;
                foreach (var face in BlockFacing.HORIZONTALS)
                {
                    int nx = dx + face.Normali.X, nz = dz + face.Normali.Z;
                    if (nx >= -half && nx <= rest && nz >= -half && nz <= rest) continue;
                    var side = pos.AddCopy(face);
                    var block = ba.GetBlock(side);
                    if (block.CombustibleProps != null || block.GetLiquidBarrierHeightOnSide(face.Opposite, side) != 1f) return false;
                    if (ba.GetBlockEntity(side) != null) return false;
                }
            }
            var below = ba.GetBlock(column.DownCopy(depth));
            if (below.CombustibleProps != null || !below.SideSolid[BlockFacing.UP.Index]) return false;
        }
        return true;
    }

    /// <summary>True once the game has turned the pit's firewood into charcoal (or the pit went out some other way).</summary>
    public bool CharcoalPitDone(CharcoalPit pit)
    {
        if (pit.Stage != 1) return false;
        var ba = sapi.World.BlockAccessor;
        return ba.GetBlock(pit.LitPos ?? pit.Pos).Code?.Path != "charcoalpit";
    }

    /// <summary>Hours until a burning pit is done, or 0.</summary>
    public double CharcoalPitHoursLeft(CharcoalPit pit) =>
        pit.Stage != 1 ? 0 : Math.Max(0, pit.LitHours + Config.CharcoalBurnHours - sapi.World.Calendar.TotalHours);

    /// <summary>
    /// Digs the pit, stacks the burner's firewood in it, puts the charcoal pit block on top, seals it with the soil
    /// that came out and lights it. False, changing nothing, when the spot is no longer good or wood is short.
    /// </summary>
    public bool BuildCharcoalPit(Colony colony, Building hut, CitizenRecord burner, CharcoalPit pit)
    {
        var ba = sapi.World.BlockAccessor;
        var pitBlock = CharcoalPitBlock;
        var pileBlock = GroundStorageBlock;
        var firewood = sapi.World.GetItem(new AssetLocation("game:firewood"));
        if (pitBlock == null || pileBlock == null || firewood == null || pit.Stage != 0) return false;
        int piles = Math.Max(1, Config.CharcoalPilesPerPit);
        int perPile = FirewoodPerPit() / piles;
        if (PackCount(burner, IsFirewood) < perPile * piles) return false;
        if (!GoodPitSpot(ba, pit.Pos, 1, piles + 1))
        {
            // The ground changed (someone built here): find another spot later.
            hut.CharcoalPits.Remove(pit);
            MarkDirty(colony);
            return false;
        }

        pit.Dug.Clear();
        for (int d = 0; d <= piles; d++)
        {
            var pos = pit.Pos.DownCopy(d);
            pit.Dug.Add(ba.GetBlock(pos).Code.ToString());
            ba.SetBlock(0, pos);
        }
        // Firewood piles from the bottom up, then the pit block on top of them.
        for (int d = piles; d >= 1; d--)
        {
            var pos = pit.Pos.DownCopy(d);
            var wood = TakeFromPack(colony, burner, IsFirewood, perPile);
            if (wood == null) break;
            ba.SetBlock(pileBlock.BlockId, pos);
            if (ba.GetBlockEntity(pos) is BlockEntityGroundStorage pile)
            {
                pile.Inventory[0].Itemstack = wood;
                pile.Inventory[0].MarkDirty();
                pile.DetermineStorageProperties(null);
                pile.MarkDirty(true);
            }
        }
        ba.SetBlock(pitBlock.BlockId, pit.Pos);
        // Sealed with the top block that came out (soil), as a player covers a pit.
        pit.Cover = pit.Dug[0];
        var cover = sapi.World.GetBlock(new AssetLocation(pit.Cover));
        if (cover != null && (cover.BlockMaterial is EnumBlockMaterial.Soil or EnumBlockMaterial.Gravel or EnumBlockMaterial.Sand))
        {
            ba.SetBlock(cover.BlockId, pit.Pos.UpCopy());
        }
        ClearAroundFire(colony, burner, pit.Pos.UpCopy());
        if (ba.GetBlockEntity(pit.Pos) is BlockEntityCharcoalPit lit)
        {
            lit.Init(null);
            lit.IgniteNow();
        }
        pit.Stage = 1;
        pit.LitHours = sapi.World.Calendar.TotalHours;
        sapi.World.PlaySoundAt(new AssetLocation("game:sounds/block/dirt1"), pit.Pos.X + 0.5, pit.Pos.Y + 1, pit.Pos.Z + 0.5);
        LogEvent(colony, "event-charcoal-lit", burner.Name);
        MarkDirty(colony);
        return true;
    }

    /// <summary>
    /// Opens a burnt-out pit: takes off the cover, takes the charcoal (into the burner's inventory or the hut), and fills
    /// the hole back in with the blocks that came out of it. Returns how much charcoal it took.
    /// </summary>
    public int OpenCharcoalPit(Colony colony, Building hut, CitizenRecord burner, CharcoalPit pit)
    {
        var ba = sapi.World.BlockAccessor;
        var made = new List<ItemStack>();
        foreach (var coverPos in PitCoverCells(pit))
        {
            if (pit.Cover.Length > 0 && ba.GetBlock(coverPos).Code?.ToString() == pit.Cover) ba.SetBlock(0, coverPos);
        }
        var cells = PitCells(pit);
        foreach (var pos in cells)
        {
            var block = ba.GetBlock(pos);
            if (block.Id == 0) continue;
            string path = block.Code?.Path ?? "";
            if (path.StartsWith("charcoalpile") || path == "charcoalpit")
            {
                // A charcoal pile is layers: for a player each break takes one layer off and drops its charcoal. Taking
                // the block's drops once and clearing it (as before 0.212.7) gave 1 charcoal per pile and lost the rest.
                int layers = block is BlockLayeredSlowDig layered ? Math.Max(1, layered.CountLayers()) : 1;
                for (int n = 0; n < layers; n++) made.AddRange(DropsOf(block, pos));
                ba.SetBlock(0, pos);
            }
            else if (ba.GetBlockEntity(pos) is BlockEntityGroundStorage pile)
            {
                // Wood that did not burn (the pit went out): it comes back.
                foreach (var slot in pile.Inventory) if (!slot.Empty) made.Add(slot.Itemstack.Clone());
                ba.SetBlock(0, pos);
            }
        }
        RefillPit(pit, cells, 0);
        int charcoal = made.Where(IsCharcoal).Sum(s => s.StackSize);
        StoreHarvest(colony, hut, burner, made, pit.Pos.UpCopy());
        pit.Stage = 0;
        pit.Dug.Clear();
        pit.Cover = "";
        pit.Done = 0;
        pit.LitPos = null;
        pit.Piles = 0;
        if (charcoal > 0)
        {
            AddStat(hut, "charcoal", charcoal);
            LogEvent(colony, "event-charcoal-done", burner.Name, charcoal.ToString());
        }
        sapi.World.PlaySoundAt(new AssetLocation("game:sounds/block/dirt1"), pit.Pos.X + 0.5, pit.Pos.Y + 1, pit.Pos.Z + 0.5);
        MarkDirty(colony);
        return charcoal;
    }

    /// <summary>Puts back the blocks that came out of the pit's cells, from the given cell on, bottom first, where the cell is empty.</summary>
    void RefillPit(CharcoalPit pit, List<BlockPos> cells, int from)
    {
        var ba = sapi.World.BlockAccessor;
        for (int i = Math.Min(cells.Count, pit.Dug.Count) - 1; i >= from; i--)
        {
            var pos = cells[i];
            if (ba.GetBlock(pos).Id != 0) continue;
            var block = sapi.World.GetBlock(new AssetLocation(pit.Dug[i]));
            if (block != null) ba.SetBlock(block.BlockId, pos);
        }
    }

    // ---- Pits sized to need (0.214.0, Aaron 3 Dec) -------------------------------------------------------------

    /// <summary>Pit shapes, width across and depth, smallest first. One cell of each holds the game's pit block.</summary>
    static readonly (int W, int D)[] PitShapes = { (1, 2), (1, 3), (2, 1), (2, 2), (3, 1), (3, 2), (3, 3), (4, 2), (4, 3), (5, 2), (5, 3), (5, 4) };

    static int PitPiles(int w, int d) => w * w * d - 1;

    // ---- Charcoal pit markers (0.214.3, Aaron 5 Dec 08:16) ------------------------------------------------------

    /// <summary>
    /// The Charcoal pit markers of the hut's design, as world spots (the top ground block of each square the pit may
    /// use). Empty before the hut has a level, or when the design has none: the burner then picks its own spot.
    /// </summary>
    public List<BlockPos> CharcoalMarks(Building hut)
    {
        if (hut.Level < 1 || !Config.CharcoalPitBySize) return new List<BlockPos>();
        foreach (int level in Enumerable.Range(1, Math.Max(hut.Level, Blueprints.MaxLevel(hut))).OrderBy(l => l == hut.Level ? 0 : 1))
        {
            if (Blueprints.Get(hut, level)?.CharcoalSpots is { Count: > 0 } spots)
                return spots.Select(at => hut.HutPos.AddCopy(at.Dx + hut.XOffset, at.Dy + hut.YOffset, at.Dz + hut.ZOffset)).ToList();
        }
        return new List<BlockPos>();
    }

    /// <summary>True when every top square of a pit this wide, centred on top (as PitCells lays it out), is a marker.</summary>
    static bool SquareInMarks(HashSet<BlockPos> marks, BlockPos top, int width)
    {
        int half = (width - 1) / 2, rest = width / 2;
        for (int dx = -half; dx <= rest; dx++)
        for (int dz = -half; dz <= rest; dz++)
            if (!marks.Contains(top.AddCopy(dx, 0, dz))) return false;
        return true;
    }

    /// <summary>The deepest pit the game lights: its pit block's maxSize (11 in 1.22), counted with the pit block's own layer.</summary>
    int GamePitMaxSize => Math.Max(1, CharcoalPitBlock?.Attributes?["maxSize"].AsInt(11) ?? 11);

    /// <summary>
    /// With markers: every pit shape that fits them, smallest first and wide before deep (a pit goes deeper than one
    /// less than its width only once it is as wide as the markers allow). Empty without markers.
    /// </summary>
    List<(int W, int D)> MarkerPitShapes(Building hut)
    {
        var marks = CharcoalMarks(hut);
        if (marks.Count == 0) return new List<(int W, int D)>();
        var set = marks.ToHashSet();
        int maxW = 1;
        for (int w = 2; w <= 11; w++) if (marks.Any(m => SquareInMarks(set, m, w))) maxW = w;
        int maxD = GamePitMaxSize;
        var shapes = new List<(int W, int D)>();
        for (int w = 1; w <= maxW; w++)
        for (int d = 1; d <= maxD; d++)
        {
            if (PitPiles(w, d) < 1) continue;
            if (d > Math.Max(1, w - 1) && w < maxW) continue;
            shapes.Add((w, d));
        }
        return shapes.OrderBy(sh => PitPiles(sh.W, sh.D)).ThenByDescending(sh => sh.W).ToList();
    }

    /// <summary>Where a pit of this shape goes in the markers: the spot nearest the middle of the marked area where it fits and the ground is good.</summary>
    BlockPos? MarkerPitSpot(Colony colony, Building hut, int width, int depth)
    {
        var marks = CharcoalMarks(hut);
        if (marks.Count == 0) return null;
        var set = marks.ToHashSet();
        double cx = marks.Average(m => m.X), cz = marks.Average(m => m.Z);
        var ba = sapi.World.BlockAccessor;
        int half = (width - 1) / 2, rest = width / 2;
        foreach (var top in marks.OrderBy(m => (m.X - cx) * (m.X - cx) + (m.Z - cz) * (m.Z - cz)))
        {
            if (!SquareInMarks(set, top, width)) continue;
            if (!CanWorkAt(colony, top.AddCopy(-half, -depth, -half)) || !CanWorkAt(colony, top.AddCopy(rest, 1, rest))) continue;
            if (GoodPitSpot(ba, top, width, depth)) return top.Copy();
        }
        return null;
    }

    /// <summary>The blocks of the pit, top layer first (the old one-wide pits: the pit block, then the piles below it).</summary>
    public List<BlockPos> PitCells(CharcoalPit pit)
    {
        int w = pit.Width > 0 ? pit.Width : 1;
        int d = pit.Width > 0 ? pit.Depth : Math.Max(1, pit.Dug.Count);
        int half = (w - 1) / 2, rest = w / 2;
        var cells = new List<BlockPos>();
        for (int dy = 0; dy < d; dy++)
        for (int dx = -half; dx <= rest; dx++)
        for (int dz = -half; dz <= rest; dz++)
        {
            var pos = pit.Pos.AddCopy(dx, -dy, dz);
            // The middle of the top layer comes first, so a one-wide pit keeps its old order.
            if (dy == 0 && dx == 0 && dz == 0) cells.Insert(0, pos);
            else cells.Add(pos);
        }
        return cells;
    }

    /// <summary>The blocks over the pit's top layer that seal it.</summary>
    public List<BlockPos> PitCoverCells(CharcoalPit pit) => PitCells(pit).Where(c => c.Y == pit.Pos.Y).Select(c => c.UpCopy()).ToList();

    /// <summary>The cells that get a firewood pile, bottom first: every cell but the pit block's.</summary>
    List<BlockPos> PitPileCells(CharcoalPit pit) => PitCells(pit).Skip(1).OrderBy(c => c.Y).ToList();

    /// <summary>Firewood in one pile.</summary>
    public int FirewoodPerPile()
    {
        var firewood = sapi.World.GetItem(new AssetLocation("game:firewood"));
        int pile = firewood?.GetBehavior<CollectibleBehaviorGroundStorable>()?.StorageProps?.StackingCapacity ?? 32;
        return Math.Max(1, Math.Min(pile, Config.CharcoalFirewoodPerPile));
    }

    /// <summary>Firewood the burner has to hand: its pack and its hut.</summary>
    public int BurnerFirewood(Colony colony, Building hut, CitizenRecord burner) =>
        PackCount(burner, IsFirewood) + CountItems(HutStorage(colony, hut), IsFirewood);

    /// <summary>
    /// The pit to dig for what the colony needs (Aaron: "need 10 = small pit, need 50 = bigger"): enough piles for the
    /// charcoal short, no more than the firewood to hand plus what the Warehouse has over CharcoalLeaveFirewood, and the
    /// biggest shape that this fills. Null when there is not one pile of firewood.
    /// </summary>
    public (int W, int D)? PitSizeFor(Colony colony, Building hut, CitizenRecord burner)
    {
        int short_ = CharcoalWant(colony) - CharcoalStock(colony, hut, burner);
        if (short_ <= 0) return null;
        int needPiles = (short_ + Math.Max(1, Config.CharcoalPerPile) - 1) / Math.Max(1, Config.CharcoalPerPile);
        int spare = Math.Max(0, CountItems(WarehouseContainers(colony), IsFirewood) - Config.CharcoalLeaveFirewood);
        int affordPiles = (BurnerFirewood(colony, hut, burner) + spare) / FirewoodPerPile();
        int target = Math.Min(needPiles, affordPiles);
        if (target < 1) return null;
        if (MarkerPitShapes(hut) is { Count: > 0 } marked)
        {
            // With markers (0.214.3, Aaron: a 5 by 5 area, 8 charcoal needed = a 2 by 2 pit, 40 = bigger): the smallest
            // shape that gives what is needed, wide before deep, and never more piles than the firewood to hand.
            var afford = marked.Where(sh => PitPiles(sh.W, sh.D) <= affordPiles).ToList();
            if (afford.Count == 0) return null;
            return afford.FirstOrDefault(sh => PitPiles(sh.W, sh.D) >= needPiles) is { W: > 0 } enough ? enough : afford[afford.Count - 1];
        }
        var fits = PitShapes.Where(s => s.W <= Math.Max(1, Config.CharcoalPitMaxWidth) && s.D <= Math.Max(1, Config.CharcoalPitMaxDepth)).ToList();
        if (fits.Count == 0) return PitShapes[0];
        var best = fits[0];
        foreach (var shape in fits) if (PitPiles(shape.W, shape.D) <= target && PitPiles(shape.W, shape.D) >= PitPiles(best.W, best.D)) best = shape;
        return best;
    }

    /// <summary>
    /// Starts a pit of this size: moves it to a spot where it fits (smaller if none fits), asks for the firewood it
    /// still needs and sets it to digging. False when no spot fits even the smallest pit.
    /// </summary>
    public bool StartPit(Colony colony, Building hut, CitizenRecord burner, CharcoalPit pit, int width, int depth)
    {
        var ba = sapi.World.BlockAccessor;
        var marked = MarkerPitShapes(hut);
        var shapes = marked.Count > 0 ? marked : PitShapes.ToList();
        foreach (var shape in shapes.Where(s => PitPiles(s.W, s.D) <= PitPiles(width, depth)).Reverse())
        {
            BlockPos? spot = marked.Count > 0 ? MarkerPitSpot(colony, hut, shape.W, shape.D)
                : GoodPitSpot(ba, pit.Pos, shape.W, shape.D) && CanWorkAt(colony, pit.Pos) ? pit.Pos
                : FindPitSpots(colony, hut, 1, shape.W, shape.D, pit).FirstOrDefault();
            if (spot == null) continue;
            pit.Pos = spot.Copy();
            pit.Width = shape.W;
            pit.Depth = shape.D;
            pit.Stage = 2;
            pit.Done = 0;
            pit.Piles = 0;
            pit.Dug.Clear();
            pit.LitPos = null;
            pit.WaitingSince = 0;
            int wood = PitPiles(shape.W, shape.D) * FirewoodPerPile() - BurnerFirewood(colony, hut, burner);
            if (wood > 0) EnsureCraftRequest(colony, hut, "game:firewood", wood);
            LogEvent(colony, "event-charcoal-dig", burner.Name, shape.W.ToString(), shape.D.ToString(), PitPiles(shape.W, shape.D).ToString());
            MarkDirty(colony);
            return true;
        }
        return false;
    }

    /// <summary>The next block to dig, stack or cover, for the burner to walk to; null when the step is done.</summary>
    public BlockPos? PitNextCell(CharcoalPit pit) => pit.Stage switch
    {
        2 => PitCells(pit).ElementAtOrDefault(pit.Done),
        3 => PitPileCells(pit).ElementAtOrDefault(pit.Done),
        4 => PitCoverCells(pit).ElementAtOrDefault(pit.Done),
        _ => null
    };

    /// <summary>
    /// Digs the next block of the pit. When the ground there changed (someone built on it), what was dug goes back and
    /// the pit starts over. When every block is out it moves on to stacking.
    /// </summary>
    public void DigPitBlock(Colony colony, CitizenRecord burner, CharcoalPit pit)
    {
        var ba = sapi.World.BlockAccessor;
        var cells = PitCells(pit);
        if (pit.Done >= cells.Count) { pit.Stage = 3; pit.Done = 0; MarkDirty(colony); return; }
        var pos = cells[pit.Done];
        var block = ba.GetBlock(pos);
        if (block.Id != 0 && (!IsDiggable(block) || ba.GetBlockEntity(pos) != null))
        {
            RefillPit(pit, cells, 0);
            pit.Stage = 0;
            pit.Dug.Clear();
            pit.Done = 0;
            MarkDirty(colony);
            return;
        }
        pit.Dug.Add(block.Id == 0 ? "game:soil-medium-none" : block.Code.ToString());
        if (block.Id != 0)
        {
            ba.SetBlock(0, pos);
            sapi.World.PlaySoundAt(block.Sounds?.Break.Location ?? new AssetLocation("game:sounds/block/dirt1"), pos.X + 0.5, pos.Y + 0.5, pos.Z + 0.5);
        }
        if (++pit.Done >= cells.Count)
        {
            pit.Stage = 3;
            pit.Done = 0;
        }
        MarkDirty(colony);
    }

    /// <summary>
    /// Stacks one firewood pile from the burner's pack in the next cell, bottom first. Once every cell but the top
    /// middle one is full, the game's pit block goes there and covering starts. False when the burner has too little firewood.
    /// </summary>
    public bool StackPitPile(Colony colony, CitizenRecord burner, CharcoalPit pit)
    {
        var ba = sapi.World.BlockAccessor;
        var pileBlock = GroundStorageBlock;
        var cells = PitPileCells(pit);
        int perPile = FirewoodPerPile();
        if (pileBlock == null) return false;
        if (pit.Done < cells.Count)
        {
            if (PackCount(burner, IsFirewood) < perPile) return false;
            var wood = TakeFromPack(colony, burner, IsFirewood, perPile);
            if (wood == null) return false;
            var pos = cells[pit.Done];
            ba.SetBlock(pileBlock.BlockId, pos);
            if (ba.GetBlockEntity(pos) is BlockEntityGroundStorage pile)
            {
                pile.Inventory[0].Itemstack = wood;
                pile.Inventory[0].MarkDirty();
                pile.DetermineStorageProperties(null);
                pile.MarkDirty(true);
            }
            sapi.World.PlaySoundAt(new AssetLocation("game:sounds/block/planks"), pos.X + 0.5, pos.Y + 0.5, pos.Z + 0.5);
            pit.Done++;
            pit.Piles = pit.Done;
            pit.WaitingSince = 0;
        }
        if (pit.Done >= cells.Count) PlacePitBlock(colony, pit, pit.Pos);
        MarkDirty(colony);
        return true;
    }

    /// <summary>
    /// Waited too long for firewood (Aaron: light a small pit now): the cells still empty get their ground back, the last
    /// pile stacked becomes the pit block (its wood back to the burner) and covering starts. False with under 2 piles.
    /// </summary>
    public bool ShrinkPit(Colony colony, CitizenRecord burner, CharcoalPit pit)
    {
        var ba = sapi.World.BlockAccessor;
        if (pit.Stage != 3 || pit.Done < 2) return false;
        var piles = PitPileCells(pit);
        var cells = PitCells(pit);
        var last = piles[pit.Done - 1];
        if (ba.GetBlockEntity(last) is BlockEntityGroundStorage pile)
        {
            foreach (var slot in pile.Inventory) if (!slot.Empty) AddToPack(colony, burner, slot.Itemstack.Clone());
        }
        ba.SetBlock(0, last);
        // Every cell that holds no pile now gets its ground back (the top middle one too).
        var stacked = piles.Take(pit.Done - 1).ToHashSet();
        for (int i = 0; i < cells.Count && i < pit.Dug.Count; i++)
        {
            if (stacked.Contains(cells[i]) || cells[i].Equals(last) || ba.GetBlock(cells[i]).Id != 0) continue;
            if (sapi.World.GetBlock(new AssetLocation(pit.Dug[i])) is { } back) ba.SetBlock(back.BlockId, cells[i]);
        }
        pit.Piles = pit.Done - 1;
        PlacePitBlock(colony, pit, last);
        LogEvent(colony, "event-charcoal-smaller", burner.Name, pit.Piles.ToString());
        MarkDirty(colony);
        return true;
    }

    void PlacePitBlock(Colony colony, CharcoalPit pit, BlockPos at)
    {
        if (CharcoalPitBlock is not { } pitBlock) return;
        sapi.World.BlockAccessor.SetBlock(pitBlock.BlockId, at);
        pit.LitPos = at.Copy();
        pit.Stage = 4;
        pit.Done = 0;
        // Sealed with the top block that came out (soil), as a player covers a pit.
        var top = pit.Dug.Count > 0 ? sapi.World.GetBlock(new AssetLocation(pit.Dug[0])) : null;
        pit.Cover = top != null && top.BlockMaterial is EnumBlockMaterial.Soil or EnumBlockMaterial.Gravel or EnumBlockMaterial.Sand
            ? pit.Dug[0] : "game:soil-medium-none";
    }

    /// <summary>
    /// Puts one block of cover over the pit. Once it is all covered the burner clears plants round it and lights it
    /// (covered first, so the game never finds a hole while it warms up).
    /// </summary>
    public void CoverPitBlock(Colony colony, CitizenRecord burner, CharcoalPit pit)
    {
        var ba = sapi.World.BlockAccessor;
        var covers = PitCoverCells(pit);
        var cover = sapi.World.GetBlock(new AssetLocation(pit.Cover.Length > 0 ? pit.Cover : "game:soil-medium-none"));
        if (pit.Done < covers.Count && cover != null)
        {
            var pos = covers[pit.Done];
            var here = ba.GetBlock(pos);
            if (here.Id == 0 || here.Replaceable >= 6000) ba.SetBlock(cover.BlockId, pos);
            sapi.World.PlaySoundAt(new AssetLocation("game:sounds/block/dirt1"), pos.X + 0.5, pos.Y + 0.5, pos.Z + 0.5);
            pit.Done++;
        }
        if (pit.Done >= covers.Count)
        {
            var lit = pit.LitPos ?? pit.Pos;
            ClearAroundFire(colony, burner, pit.Pos.UpCopy());
            if (ba.GetBlockEntity(lit) is BlockEntityCharcoalPit fire)
            {
                fire.Init(null);
                fire.IgniteNow();
            }
            pit.Stage = 1;
            pit.Done = 0;
            pit.LitHours = sapi.World.Calendar.TotalHours;
            LogEvent(colony, "event-charcoal-lit-size", burner.Name, pit.Width.ToString(), pit.Depth.ToString(), pit.Piles.ToString());
        }
        MarkDirty(colony);
    }

    /// <summary>A gap in a burning pit's cover (an animal dug, a player broke it), for the burner to fill; null when sealed.</summary>
    public BlockPos? PitHole(CharcoalPit pit)
    {
        if (pit.Stage != 1 || pit.Cover.Length == 0) return null;
        var ba = sapi.World.BlockAccessor;
        return PitCoverCells(pit).FirstOrDefault(c => ba.GetBlock(c) is var b && (b.Id == 0 || b.Replaceable >= 6000));
    }

    /// <summary>Fills a gap in a burning pit's cover.</summary>
    public void PatchPit(Colony colony, CharcoalPit pit, BlockPos hole)
    {
        var cover = sapi.World.GetBlock(new AssetLocation(pit.Cover));
        if (cover == null) return;
        sapi.World.BlockAccessor.SetBlock(cover.BlockId, hole);
        sapi.World.PlaySoundAt(new AssetLocation("game:sounds/block/dirt1"), hole.X + 0.5, hole.Y + 0.5, hole.Z + 0.5);
        LogEvent(colony, "event-charcoal-patched", hole.X.ToString(), hole.Z.ToString());
    }

    /// <summary>The hut window's lines: pits and charcoal.</summary>
    public List<string> CharcoalInfo(Colony colony, Building hut)
    {
        var pits = CharcoalPitsOf(colony, hut);
        int burning = pits.Count(p => p.Stage == 1);
        var lines = new List<string>();
        if (Config.CharcoalPitBySize)
        {
            foreach (var p in pits)
            {
                lines.Add(p.Width == 0 ? Lang.Get("createacolony:charcoal-pit-old", p.Stage == 1 ? Lang.Get("createacolony:charcoal-stage-1") : Lang.Get("createacolony:charcoal-stage-0"))
                    : Lang.Get("createacolony:charcoal-pit-size", p.Width, p.Depth, Lang.Get("createacolony:charcoal-stage-" + p.Stage), p.Stage == 3 ? p.Done : p.Piles, PitPiles(p.Width, p.Depth)));
            }
        }
        else lines.Add(Lang.Get("createacolony:charcoal-pits", pits.Count, CharcoalPitCount(hut), burning));
        lines.AddRange(new[]
        {
            Lang.Get("createacolony:charcoal-stock", CharcoalStock(colony, hut, WorkerAt(colony, hut, Jobs.CharcoalBurner)), CharcoalWant(colony))
        });
        if (pits.Count < CharcoalPitCount(hut)) lines.Add(Lang.Get("createacolony:charcoal-no-spot"));
        var next = pits.Where(p => p.Stage == 1).OrderBy(CharcoalPitHoursLeft).FirstOrDefault();
        if (next != null) lines.Add(Lang.Get("createacolony:charcoal-next", Math.Ceiling(CharcoalPitHoursLeft(next))));
        return lines;
    }
}
