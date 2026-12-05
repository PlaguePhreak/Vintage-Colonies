using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;
using ItemMatch = System.Func<Vintagestory.API.Common.ItemStack, bool>;

namespace CreateAColony.Colonies;

/// <summary>
/// The craftsman of a Primitive Craftsman's hut knaps flint and stones into tool heads (axe, knife, shovel,
/// hoe, spear and arrow heads) at the hut, then puts each head on a stick when the game has a crafting
/// recipe for that, making the finished stone tool. The game's knapping recipes say what can be made and
/// from which stone. The craftsman does not chip voxels one by one like a player but strikes a set number
/// of times. The Knapping tab says how many of each thing to keep. Finished tools go to the warehouse,
/// where the other workers pick up the tools they need.
/// </summary>
public partial class ColonyManager
{
    /// <summary>One thing the craftsman can make: the stones it is knapped from, the head, and the crafting step that finishes it, if any.</summary>
    public sealed class KnapKind
    {
        /// <summary>The finished thing's code: the tool when the head is put on a handle, else the head.</summary>
        public required string Key;
        public required ItemStack Sample;
        /// <summary>The stones the head can be knapped from (one per knapping), from every knapping recipe that makes it.</summary>
        public required List<CraftingRecipeIngredient> Stones;
        /// <summary>What comes off the knapping.</summary>
        public required ItemStack Piece;
        /// <summary>The crafting recipe that puts the head on a handle, and what else it takes; null when the head is the finished thing.</summary>
        public GridRecipe? Assembly;
        /// <summary>
        /// 0.210.0: a better thing the same head makes when its extra parts are on hand (a flint arrow with a
        /// feather instead of a crude arrow), and everything that recipe takes besides the head.
        /// </summary>
        public GridRecipe? Better;
        public List<(CraftingRecipeIngredient Part, int Quantity)> BetterHandles = new();
        public List<(CraftingRecipeIngredient Part, int Quantity)> Handles = new();

        public bool IsStone(ItemStack s) => Stones.Any(i => i.SatisfiesAsIngredient(s, false));
        public bool IsPiece(ItemStack s) => s.Collectible.Code.Equals(Piece.Collectible.Code);
        public bool IsMine(ItemStack s) => s.Collectible.Code.ToString() == Key || (Better?.Output?.ResolvedItemStack is { } b && b.Collectible.Code.Equals(s.Collectible.Code));
        public bool IsHandle(ItemStack s) => Handles.Any(h => h.Part.SatisfiesAsIngredient(s, false)) || BetterHandles.Any(h => h.Part.SatisfiesAsIngredient(s, false));
    }

    List<KnapKind>? knapKinds;

    /// <summary>Everything the game's knapping recipes make, finished on a handle where a crafting recipe allows it.</summary>
    public List<KnapKind> KnapKinds()
    {
        if (knapKinds != null) return knapKinds;
        var kinds = new Dictionary<string, KnapKind>();
        var assemblies = sapi.World.GridRecipes.Where(r => r?.Output?.ResolvedItemStack != null && r.Enabled && (r.RequiresTrait == null || Config.CraftsmanClassRecipes.Contains(r.RequiresTrait))
            && r.ResolvedIngredients != null && r.ResolvedIngredients.Count(i => i != null) >= 2).ToList();
        foreach (var recipe in sapi.GetKnappingRecipes())
        {
            var piece = recipe?.Output?.ResolvedItemstack;
            var stone = recipe?.Ingredient;
            if (recipe == null || piece == null || stone == null || piece.Collectible.Code.Domain == "createacolony") continue;
            var (assembly, handles) = FindHafting(assemblies, piece);
            // A class recipe (crude arrow) is the plain make; the recipe anyone can make with more parts is the better one.
            GridRecipe? better = null;
            List<(CraftingRecipeIngredient, int)> betterHandles = new();
            if (assembly?.RequiresTrait != null)
            {
                (better, betterHandles) = FindHafting(assemblies.Where(r => r.RequiresTrait == null).ToList(), piece);
                if (better != null && better.Output!.ResolvedItemStack!.Collectible.Code.Equals(assembly.Output!.ResolvedItemStack!.Collectible.Code)) better = null;
            }
            var finished = assembly?.Output?.ResolvedItemStack ?? piece;
            string key = finished.Collectible.Code.ToString();
            if (kinds.TryGetValue(key, out var known))
            {
                if (!known.Stones.Any(s => s.Code?.Equals(stone.Code) == true)) known.Stones.Add(stone);
                continue;
            }
            var sample = finished.Clone();
            sample.StackSize = Math.Max(1, finished.StackSize);
            kinds[key] = new KnapKind
            {
                Key = key,
                Sample = sample,
                Stones = new List<CraftingRecipeIngredient> { stone },
                Piece = piece.Clone(),
                Assembly = assembly,
                Handles = handles,
                Better = better,
                BetterHandles = better == null ? new() : betterHandles
            };
        }
        return knapKinds = kinds.Values.OrderBy(k => FirstPart(k.Sample.Collectible.Code)).ThenBy(k => k.Key).ToList();
    }

    /// <summary>
    /// A crafting recipe without tools that takes this head once plus a few other things (a stick), and what
    /// else it takes. A recipe that makes a thing named after the head (axe from axehead) comes first, then
    /// the one that takes the fewest other things.
    /// </summary>
    (GridRecipe?, List<(CraftingRecipeIngredient, int)>) FindHafting(List<GridRecipe> recipes, ItemStack piece)
    {
        GridRecipe? best = null;
        List<(CraftingRecipeIngredient, int)> bestParts = new();
        int bestScore = int.MaxValue;
        string head = FirstPart(piece.Collectible.Code);
        foreach (var recipe in recipes)
        {
            var parts = recipe.ResolvedIngredients!.Where(i => i != null).Select(i => i!).ToList();
            var forPiece = parts.Where(i => i.SatisfiesAsIngredient(piece, false)).ToList();
            if (forPiece.Count != 1 || parts.Any(i => i.IsTool || !i.Consume)) continue;
            var output = recipe.Output!.ResolvedItemStack!;
            if (output.Collectible.Code.Equals(piece.Collectible.Code) || output.Collectible.Code.Domain == "createacolony") continue;
            var others = parts.Where(i => i != forPiece[0]).GroupBy(i => i.Type + ":" + i.Code)
                .Select(g => (Part: g.First(), Quantity: g.Sum(i => Math.Max(1, i.Quantity)))).ToList();
            int count = others.Sum(o => o.Quantity);
            if (count == 0 || count > Config.CraftsmanMaxHandleParts) continue;
            string made = FirstPart(output.Collectible.Code);
            int score = count + (head.StartsWith(made) ? 0 : 100);
            if (score >= bestScore) continue;
            best = recipe;
            bestParts = others.Select(o => (o.Part, o.Quantity)).ToList();
            bestScore = score;
        }
        return (best, bestParts);
    }

    /// <summary>How many of a thing are ready: at the hut, in the warehouse and with the craftsman.</summary>
    public int KnapStock(Colony colony, Building hut, KnapKind kind, CitizenRecord? craftsman)
    {
        ItemMatch mine = kind.IsMine;
        int count = CountItems(WarehouseContainers(colony), mine) + CountItems(HutStorage(colony, hut), mine);
        // Storage, and what the maker made and still carries in its inventory because the hut was full (0.209.1,
        // bug 188: a full hut meant endless making). Never its tool bar, nor what other settlers carry (bug 182).
        if (craftsman != null) count += PackItems(craftsman).Where(s => mine(s)).Sum(s => s.StackSize);
        return count;
    }

    /// <summary>The things there are too few of, most wanted first.</summary>
    public List<KnapKind> WantedKnapping(Colony colony, Building hut, CitizenRecord? craftsman) => ByPriority(hut, KnapKinds()
        .Select(k => (Kind: k, Want: CraftWant(colony, hut, k.Key)))
        .Where(k => k.Want > 0)
        .Select(k => (k.Kind, k.Kind.Key, Short: k.Want - KnapStock(colony, hut, k.Kind, craftsman)))
        .Where(k => k.Short > 0))
        .ToList();

    /// <summary>
    /// The rows of the Knapping tab: everything kept in stock, and everything that can be made from the
    /// stones the colony has (in the warehouse, the hut storage or with the craftsman).
    /// </summary>
    public List<KnapKind> KnapRows(Colony colony, Building hut, CitizenRecord? craftsman)
    {
        var stacks = WarehouseContainers(colony).Cast<BlockEntityContainer>().Concat(HutStorage(colony, hut))
            .SelectMany(c => c.Inventory).Where(s => !s.Empty).Select(s => s.Itemstack!).ToList();
        if (craftsman != null) stacks.AddRange(PackItems(craftsman));
        stacks = stacks.GroupBy(s => s.Collectible.Code).Select(g => g.First()).ToList();
        return KnapKinds().Where(k => CraftKeep(hut, k.Key) > 0 || stacks.Any(k.IsStone)).ToList();
    }

    /// <summary>True when the craftsman carries everything the hafting takes.</summary>
    public bool HasHandles(CitizenRecord craftsman, KnapKind kind) =>
        kind.Handles.All(h => PackCount(craftsman, s => h.Part.SatisfiesAsIngredient(s, false)) >= h.Quantity);

    /// <summary>The last strike: one stone becomes the head. False if the craftsman has no stone for it.</summary>
    public bool FinishKnapping(Colony colony, Building hut, CitizenRecord craftsman, KnapKind kind)
    {
        if (TakeFromPack(colony, craftsman, kind.IsStone, 1) == null) return false;
        GiveKnapped(colony, hut, craftsman, kind);
        return true;
    }

    void GiveKnapped(Colony colony, Building hut, CitizenRecord craftsman, KnapKind kind)
    {
        var made = kind.Piece.Clone();
        int count = made.StackSize;
        // A head still to be hafted stays with him; a finished thing goes to the hut storage (0.209.0, bug 182).
        if (kind.Assembly != null) AddToPack(colony, craftsman, made, toolBar: false);
        if (made.StackSize > 0) StoreMade(colony, hut, craftsman, made, hut.HutPos);
        AddStat(hut, "knapped", count);
    }

    // ---- Knapping on the ground, chip by chip (0.215.0, test 6 bug 8) ----------------------------------------------

    /// <summary>The game's knapping recipe that makes this head from this stone, or null.</summary>
    public KnappingRecipe? KnapRecipeFor(KnapKind kind, ItemStack stone) => sapi.GetKnappingRecipes().FirstOrDefault(r =>
        r?.Output?.ResolvedItemstack?.Collectible.Code.Equals(kind.Piece.Collectible.Code) == true && r.Ingredient?.SatisfiesAsIngredient(stone, false) == true);

    /// <summary>The knapping stone the Craftsman has on the ground with a recipe picked, or null.</summary>
    public BlockEntityKnappingSurface? KnapSurfaceOf(Building hut) =>
        hut.KnapPos != null && sapi.World.BlockAccessor.GetBlockEntity(hut.KnapPos) is BlockEntityKnappingSurface s && s.SelectedRecipe != null ? s : null;

    /// <summary>The head being knapped on the Craftsman's knapping stone, or null.</summary>
    public KnapKind? KnapKindOnSurface(Building hut) => KnapSurfaceOf(hut)?.SelectedRecipe?.Output?.ResolvedItemstack is { } piece
        ? KnapKinds().FirstOrDefault(k => k.Piece.Collectible.Code.Equals(piece.Collectible.Code)) : null;

    /// <summary>A free spot on the ground near the hut to lay a stone down for knapping.</summary>
    public BlockPos? FindKnapSpot(Colony colony, Building hut)
    {
        var ba = sapi.World.BlockAccessor;
        var surface = sapi.World.GetBlock(new AssetLocation("knappingsurface"));
        if (surface == null) return null;
        if (hut.KnapPos != null && ba.GetBlock(hut.KnapPos).IsReplacableBy(surface) && ba.GetBlock(hut.KnapPos.DownCopy()).SideSolid[BlockFacing.UP.Index]) return hut.KnapPos;
        return FindPotterySpot(colony, hut, ground =>
        {
            var pos = ground.UpCopy();
            if (hut.FormPos != null && pos.Equals(hut.FormPos)) return null;
            if (KilnsOf(hut).Any(k => pos.Equals(k) || pos.Equals(k.UpCopy()))) return null;
            if (!ba.GetBlock(pos).IsReplacableBy(surface) || ba.GetBlock(pos, BlockLayersAccess.Fluid).Id != 0) return null;
            return pos;
        });
    }

    /// <summary>
    /// One knapping strike, as a player's click: the first lays a stone on the ground at pos with the recipe picked;
    /// each one after knocks off one chip that is not part of the head, and any piece no longer joined to the head
    /// breaks off with it (the game's own rule). The strike that leaves the head's shape gives the head.
    /// Returns the chips still to come off, 0 when the head is made, or -1 when it cannot knap (no stone, no spot).
    /// </summary>
    public int KnapStrike(Colony colony, Building hut, CitizenRecord craftsman, KnapKind kind, BlockPos pos)
    {
        var ba = sapi.World.BlockAccessor;
        var surface = KnapSurfaceOf(hut);
        if (surface == null)
        {
            var block = sapi.World.GetBlock(new AssetLocation("knappingsurface"));
            if (block == null || !ba.GetBlock(pos).IsReplacableBy(block)) return -1;
            var stone = PackItems(craftsman).FirstOrDefault(s => kind.IsStone(s) && KnapRecipeFor(kind, s) != null);
            if (stone == null || KnapRecipeFor(kind, stone) is not { } recipe) return -1;
            var taken = TakeFromPack(colony, craftsman, s => s.Collectible.Code.Equals(stone.Collectible.Code), 1);
            if (taken == null) return -1;
            ba.SetBlock(block.BlockId, pos);
            ba.TriggerNeighbourBlockUpdate(pos);
            if (ba.GetBlockEntity(pos) is not BlockEntityKnappingSurface placed)
            {
                AddToPack(colony, craftsman, taken);
                return -1;
            }
            placed.CreateInitialWorkItem();
            var tree = new TreeAttribute();
            placed.ToTreeAttributes(tree);
            taken.StackSize = 1;
            tree.SetItemstack("baseMaterial", taken);
            tree.SetInt("selectedRecipeId", recipe.RecipeId);
            placed.FromTreeAttributes(tree, sapi.World);
            placed.MarkDirty(true);
            if (block.Sounds?.Place != null) sapi.World.PlaySoundAt(block.Sounds.Place, pos, -0.5);
            hut.KnapPos = pos.Copy();
            MarkDirty(colony);
            return ChipsLeft(placed.Voxels, recipe);
        }

        var want = surface.SelectedRecipe!;
        var v = surface.Voxels;
        // A chip from the edge, as a player knocks them off from the outside in.
        var chips = new List<(int X, int Z)>();
        for (int x = 0; x < 16; x++)
            for (int z = 0; z < 16; z++)
                if (v[x, z] && !want.Voxels[x, 0, z] && (x == 0 || z == 0 || x == 15 || z == 15 || !v[x - 1, z] || !v[x + 1, z] || !v[x, z - 1] || !v[x, z + 1]))
                    chips.Add((x, z));
        // 0.215.4 (test 6.1, Aaron): chips shut in by the head's shape (the six in the middle of the flint arrowhead)
        // have no open side, so the edge rule never reached them and she stopped with 6 chips left. Those go last.
        if (chips.Count == 0)
            for (int x = 0; x < 16; x++)
                for (int z = 0; z < 16; z++)
                    if (v[x, z] && !want.Voxels[x, 0, z]) chips.Add((x, z));
        if (chips.Count > 0)
        {
            var (cx, cz) = chips[sapi.World.Rand.Next(chips.Count)];
            v[cx, cz] = false;
            // The game's rule: a piece no longer joined to the head breaks off too.
            foreach (var (nx, nz) in new[] { (cx + 1, cz), (cx - 1, cz), (cx, cz + 1), (cx, cz - 1) })
                if (nx >= 0 && nz >= 0 && nx < 16 && nz < 16 && v[nx, nz]) BreakOffIfLoose(v, want, nx, nz);
            surface.MarkDirty(true);
            sapi.World.PlaySoundAt(new AssetLocation("sounds/player/knap" + (sapi.World.Rand.Next(2) + 1)), surface.Pos.X + 0.5, surface.Pos.Y + 0.1, surface.Pos.Z + 0.5, null, true, 16);
        }
        int left = ChipsLeft(v, want);
        if (left > 0) return left;
        // The head's shape: it comes off the ground into the craftsman's hands.
        ba.SetBlock(0, surface.Pos);
        ba.TriggerNeighbourBlockUpdate(surface.Pos);
        hut.KnapPos = null;
        MarkDirty(colony);
        GiveKnapped(colony, hut, craftsman, kind);
        return 0;
    }

    static int ChipsLeft(bool[,] v, KnappingRecipe recipe)
    {
        int n = 0;
        for (int x = 0; x < 16; x++)
            for (int z = 0; z < 16; z++)
                if (v[x, z] && !recipe.Voxels[x, 0, z]) n++;
        return n;
    }

    /// <summary>Removes the stone joined to (x, z) if none of it is part of the head (the game's tryBfsRemove).</summary>
    static void BreakOffIfLoose(bool[,] v, KnappingRecipe recipe, int x, int z)
    {
        var seen = new HashSet<(int, int)> { (x, z) };
        var queue = new Queue<(int, int)>();
        queue.Enqueue((x, z));
        while (queue.Count > 0)
        {
            var (px, pz) = queue.Dequeue();
            if (recipe.Voxels[px, 0, pz]) return;
            foreach (var (nx, nz) in new[] { (px + 1, pz), (px - 1, pz), (px, pz + 1), (px, pz - 1) })
                if (nx >= 0 && nz >= 0 && nx < 16 && nz < 16 && v[nx, nz] && seen.Add((nx, nz))) queue.Enqueue((nx, nz));
        }
        foreach (var (px, pz) in seen) v[px, pz] = false;
    }

    /// <summary>Puts a head on its handle. False, taking nothing, if the head or a handle part is missing.</summary>
    public bool Haft(Colony colony, Building hut, CitizenRecord craftsman, KnapKind kind)
    {
        if (kind.Assembly == null || PackCount(craftsman, kind.IsPiece) < 1) return false;
        // The better make (flint arrow) when every part of it is in the pack, else the plain one (crude arrow).
        bool better = kind.Better != null && kind.BetterHandles.All(h => PackCount(craftsman, s => h.Part.SatisfiesAsIngredient(s, false)) >= h.Quantity);
        if (!better && !HasHandles(craftsman, kind)) return false;
        TakeFromPack(colony, craftsman, kind.IsPiece, 1);
        foreach (var (part, quantity) in better ? kind.BetterHandles : kind.Handles)
        {
            int left = quantity;
            while (left > 0 && TakeFromPack(colony, craftsman, s => part.SatisfiesAsIngredient(s, false), left) is { } taken) left -= taken.StackSize;
        }
        var made = (better ? kind.Better! : kind.Assembly).Output!.ResolvedItemStack!.Clone();
        int count = made.StackSize;
        StoreMade(colony, hut, craftsman, made, hut.HutPos);
        AddStat(hut, "hafted", count);
        return true;
    }

    /// <summary>At a Primitive Craftsman's hut stones, handles and unfinished heads stay; finished things go to the warehouse.</summary>
    ItemMatch CraftsmanHutJunk(Colony colony, Building hut)
    {
        var kept = KnapKinds().Where(k => CraftWant(colony, hut, k.Key) > 0).ToList();
        return s => !kept.Any(k => k.IsStone(s) || k.IsHandle(s) || (k.Assembly != null && k.IsPiece(s)));
    }

    /// <summary>A line about what the craftsman keeps, for the hut window.</summary>
    public string CraftsmanInfo(Building hut)
    {
        int kept = KnapKinds().Count(k => CraftKeep(hut, k.Key) > 0);
        return Lang.Get("createacolony:knapping-keeping", kept, KnapKinds().Count);
    }
}
