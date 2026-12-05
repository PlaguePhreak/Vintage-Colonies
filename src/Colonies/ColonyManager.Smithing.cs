using Vintagestory.API.MathTools;
using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.GameContent;
using ItemMatch = System.Func<Vintagestory.API.Common.ItemStack, bool>;

namespace CreateAColony.Colonies;

/// <summary>
/// The blacksmith of a Blacksmith's Hut makes tool heads, tools and other metal pieces from ingots. It
/// heats the ingots in the game's forge by the hut, with charcoal, then works them on the anvil by the hut
/// with a hammer. The game's smithing recipes say what can be made and how many ingots each takes; the
/// blacksmith does not move voxels one by one like a player but strikes a number of times that grows with
/// the size of the piece. When the game has a crafting recipe that puts the piece on a stick (a pickaxe
/// head and a stick make a pickaxe), the blacksmith does that too and makes the finished tool. The anvil
/// must be of a high enough tier for the metal, as for a player. The Smithing tab says how many to keep.
/// </summary>
public partial class ColonyManager
{
    /// <summary>One thing the blacksmith can make: the smithing recipe, the ingots it takes, and the crafting step that finishes it, if any.</summary>
    public sealed class SmithKind
    {
        /// <summary>The finished thing's code: the tool when the piece is put on a handle, else the piece.</summary>
        public required string Key;
        public required ItemStack Sample;
        /// <summary>The game's smithing recipe; null for a bloom hammered into an ingot by the config's list.</summary>
        public SmithingRecipe? Recipe;
        /// <summary>Hammered from a bloom (iron bloom into an iron ingot), not from ingots.</summary>
        public bool FromBloom;
        public required AssetLocation Ingot;
        public required int Ingots;
        public required int Strikes;
        public required int Tier;
        /// <summary>What comes off the anvil.</summary>
        public required ItemStack Piece;
        /// <summary>The crafting recipe that puts the piece on a handle, and the handle it needs; null when the piece is the finished thing.</summary>
        public GridRecipe? Assembly;
        public CraftingRecipeIngredient? Handle;

        public bool IsIngot(ItemStack s) => s.Collectible.Code.Equals(Ingot);
        public bool IsMine(ItemStack s) => s.Collectible.Code.ToString() == Key;
        public bool IsHandle(ItemStack s) => Handle != null && Handle.SatisfiesAsIngredient(s, false);
        public string Metal => Ingot.Path.StartsWith("ingot-") ? Ingot.Path["ingot-".Length..] : Ingot.Path;
    }

    List<SmithKind>? smithKinds;

    /// <summary>Everything the game's smithing recipes make from a whole number of ingots.</summary>
    public List<SmithKind> SmithKinds()
    {
        if (smithKinds != null) return smithKinds;
        var kinds = new Dictionary<string, SmithKind>();
        var assemblies = sapi.World.GridRecipes.Where(r => r.Output?.ResolvedItemStack != null && r.ResolvedIngredients != null
            && r.ResolvedIngredients.Count(i => i != null) == 2).ToList();
        foreach (var item in sapi.World.Items)
        {
            if (item?.Code == null || item is not IAnvilWorkable workable || item.FirstCodePart() != "ingot") continue;
            var ingot = new ItemStack(item);
            List<SmithingRecipe> recipes;
            int perIngot, tier;
            try
            {
                recipes = workable.GetMatchingRecipes(ingot);
                perIngot = Math.Max(1, workable.VoxelCountForHandbook(ingot));
                tier = workable.GetRequiredAnvilTier(ingot);
            }
            catch (Exception)
            {
                continue;
            }
            foreach (var recipe in recipes)
            {
                var piece = recipe.Output?.ResolvedItemstack;
                if (piece == null || recipe.Voxels == null) continue;
                // Smithing Plus adds an "ingot into itself" recipe (its ingot.json): never a thing to make (0.213.14).
                if (piece.Collectible.FirstCodePart() == "ingot") continue;
                int voxels = recipe.Voxels.Cast<bool>().Count(v => v);
                int ingots = (int)Math.Ceiling(voxels / (double)perIngot);
                if (ingots <= 0 || ingots > Config.BlacksmithMaxIngots) continue;
                var (assembly, handle) = FindAssembly(assemblies, piece);
                var finished = assembly?.Output?.ResolvedItemStack ?? piece;
                string key = finished.Collectible.Code.ToString();
                if (kinds.TryGetValue(key, out var known) && known.Ingots <= ingots) continue;
                var sample = finished.Clone();
                sample.StackSize = Math.Max(1, finished.StackSize);
                kinds[key] = new SmithKind
                {
                    Key = key,
                    Sample = sample,
                    Recipe = recipe,
                    Ingot = item.Code,
                    Ingots = ingots,
                    Strikes = Math.Max(1, (int)Math.Ceiling(voxels / (double)Math.Max(1, Config.BlacksmithVoxelsPerStrike))),
                    Tier = tier,
                    Piece = piece.Clone(),
                    Assembly = assembly,
                    Handle = handle
                };
            }
        }
        foreach (var bloom in BloomSmithKinds())
        {
            if (!kinds.ContainsKey(bloom.Key)) kinds[bloom.Key] = bloom;
        }
        return smithKinds = kinds.Values.OrderBy(k => k.Metal).ThenBy(k => k.Key).ToList();
    }

    /// <summary>
    /// Which smith makes a thing (Aaron, TRADERS_DRAFT.md): "weapon" for the Weaponsmith (swords, spears, maces,
    /// shields, arrowheads and blades), "armor" for the Armourer (chains, scales, plates and lamellae for
    /// armor), "tools" for the Blacksmith (tools and everything else).
    /// </summary>
    public string SmithCategory(SmithKind kind)
    {
        foreach (var stack in new[] { kind.Sample, kind.Piece })
        {
            string part = FirstPart(stack.Collectible.Code);
            if (Config.ArmourerParts.Contains(part) || IsArmor(stack)) return "armor";
            if (Config.WeaponsmithParts.Contains(part) || stack.Collectible.Tool is { } tool && Config.WeaponTools.Contains(tool.ToString())) return "weapon";
        }
        return "tools";
    }

    static string SmithCategoryOf(string hutType) => hutType switch
    {
        BuildingTypes.Armourer => "armor",
        BuildingTypes.Weaponsmith => "weapon",
        _ => "tools"
    };

    /// <summary>
    /// What a smith's hut makes: its own kind of thing. Until the colony has built an Armourer or a Weaponsmith,
    /// the Blacksmith still makes their things too.
    /// </summary>
    public List<SmithKind> SmithKindsFor(Colony colony, string hutType)
    {
        string mine = SmithCategoryOf(hutType);
        if (mine != "tools") return SmithKinds().Where(k => SmithCategory(k) == mine).ToList();
        bool armourer = HasBuilt(colony, BuildingTypes.Armourer), weaponsmith = HasBuilt(colony, BuildingTypes.Weaponsmith);
        return SmithKinds().Where(k => SmithCategory(k) switch
        {
            "armor" => !armourer,
            "weapon" => !weaponsmith,
            _ => true
        }).ToList();
    }

    bool HasBuilt(Colony colony, string type) => colony.Buildings.Any(b => b.Type == type && b.Level > 0 && !b.Removing);

    /// <summary>
    /// A new Armourer or Weaponsmith was built: what the colony's Blacksmiths kept of its kind of thing moves
    /// over to it, so armor and weapons are made there from now on.
    /// </summary>
    public void TakeOverSmithing(Colony colony, Building hut)
    {
        string mine = SmithCategoryOf(hut.Type);
        if (mine == "tools" || hut.CraftChosen) return;
        var keys = SmithKinds().Where(k => SmithCategory(k) == mine).Select(k => k.Key).ToHashSet();
        var moved = new Dictionary<string, int>();
        foreach (var smith in colony.Buildings.Where(b => b.Type == BuildingTypes.Blacksmith && b.CraftChosen))
        {
            foreach (var (key, keep) in smith.CraftKeep.Where(e => keys.Contains(e.Key)).ToList())
            {
                moved[key] = Math.Max(moved.GetValueOrDefault(key), keep);
                smith.CraftKeep.Remove(key);
            }
        }
        if (moved.Count == 0) return;
        hut.CraftKeep = moved;
        hut.CraftChosen = true;
        MarkDirty(colony);
    }

    /// <summary>A two-ingredient crafting recipe that takes this piece and one other thing (a stick), and that other thing.</summary>
    static (GridRecipe?, CraftingRecipeIngredient?) FindAssembly(List<GridRecipe> recipes, ItemStack piece)
    {
        foreach (var recipe in recipes)
        {
            var parts = recipe.ResolvedIngredients!.Where(i => i != null).Select(i => i!).ToList();
            var forPiece = parts.FirstOrDefault(i => i.SatisfiesAsIngredient(piece, false));
            if (forPiece == null) continue;
            var other = parts.FirstOrDefault(i => i != forPiece);
            if (other == null || other.SatisfiesAsIngredient(piece, false) || other.IsTool) continue;
            var output = recipe.Output!.ResolvedItemStack!;
            if (output.Collectible.Code.Equals(piece.Collectible.Code) || output.Collectible.FirstCodePart() == "ingot") continue;
            return (recipe, other);
        }
        return (null, null);
    }

    /// <summary>True for any metal ingot.</summary>
    public static bool IsIngot(ItemStack s) => s.Collectible.FirstCodePart() == "ingot";

    /// <summary>True when the ingot is hot enough to work on the anvil.</summary>
    public static bool IsWorkable(ItemStack s) => s.Collectible is IAnvilWorkable w && w.CanWork(s);

    /// <summary>Fuel a forge takes: charcoal or coal.</summary>
    public static bool IsForgeFuel(ItemStack s) => s.Collectible.CombustibleProps is { BurnTemperature: > 1000, BurnDuration: > 0 } && s.Block == null;

    /// <summary>Which forge fuel a smith takes first (Aaron, 0.142.0): charcoal, then coke, black coal and brown coal.</summary>
    public static int ForgeFuelRank(ItemStack s) => s.Collectible.Code.Path switch
    {
        "charcoal" => 0,
        "coke" => 1,
        var p when p.Contains("anthracite") || p.Contains("bituminouscoal") => 2,
        var p when p.Contains("lignite") => 3,
        _ => 4
    };

/// <summary>True for a spot inside the hut's built design (0.213.30).</summary>
    public bool InDesign(Building hut, BlockPos p)
    {
        if (hut.Level < 1) return false;
        var (min, max) = BuildingBox(hut);
        if (max.X - min.X < 3 || max.Z - min.Z < 3) return false;
        return p.X >= min.X - 1 && p.X <= max.X + 1 && p.Z >= min.Z - 1 && p.Z <= max.Z + 1 && p.Y >= min.Y - 1 && p.Y <= max.Y + 1;
    }

    /// <summary>Every forge within reach of the hut, the one the smith should use first.</summary>
    public List<BlockEntityForge> SmithForges(Building hut)
    {
        var h = hut.HutPos;
        int r = Config.BlacksmithRadius;
        var area = new Cuboidi(h.X - r, h.Y - 4, h.Z - r, h.X + r, h.Y + 4, h.Z + r);
        // 0.213.30 (Aaron): the forge inside the design comes before one set down beside the hut block before the hut
        // was built. A forge that still holds ingots or a bloom comes first of all, so they are taken out.
        return FindBlockEntities<BlockEntityForge>(area)
            .OrderBy(f => f.WorkItemStack is { } w && (IsIngot(w) || IsBloom(w)) ? 0 : InDesign(hut, f.Pos) ? 1 : 2)
            .ThenBy(f => f.Pos.DistanceSqTo(h.X, h.Y, h.Z)).ToList();
    }

    public BlockEntityForge? SmithForge(Building hut) => SmithForges(hut).FirstOrDefault();

    /// <summary>
    /// The best anvil by the hut that is free (no player's work on it). The piece a smith laid there for show
    /// (0.213.27) does not count as work on it (0.213.29). An anvil inside the design comes first (0.213.30).
    /// </summary>
    public BlockEntityAnvil? SmithAnvil(Building hut, CitizenRecord? smith = null) =>
        AllNear<BlockEntityAnvil>(hut.HutPos, Config.BlacksmithRadius).Where(a => AnvilFreeFor(a, smith))
            .OrderBy(a => AnvilShowsOurs(a) ? 0 : InDesign(hut, a.Pos) ? 1 : 2).ThenByDescending(a => a.OwnMetalTier).FirstOrDefault();

    /// <summary>How many of a thing are ready: at the hut, in the warehouse and with the blacksmith.</summary>
    public int SmithStock(Colony colony, Building hut, SmithKind kind, CitizenRecord? smith)
    {
        ItemMatch mine = kind.IsMine;
        int count = CountItems(WarehouseContainers(colony), mine) + CountItems(HutStorage(colony, hut), mine);
        // Storage, and what the maker made and still carries in its inventory because the hut was full (0.209.1,
        // bug 188: a full hut meant endless making). Never its tool bar, nor what other settlers carry (bug 182).
        if (smith != null) count += PackItems(smith).Where(s => mine(s)).Sum(s => s.StackSize);
        return count;
    }

    /// <summary>The things there are too few of that the anvil by the hut can make, most wanted first.</summary>
    public List<SmithKind> WantedSmithing(Colony colony, Building hut, CitizenRecord? smith, int anvilTier)
    {
        var kept = ByPriority(hut, SmithKindsFor(colony, hut.Type)
            .Where(k => k.Tier <= anvilTier)
            .Select(k => (Kind: k, Want: CraftWant(colony, hut, k.Key)))
            .Where(k => k.Want > 0)
            .Select(k => (k.Kind, k.Kind.Key, Short: k.Want - SmithStock(colony, hut, k.Kind, smith)))
            .Where(k => k.Short > 0))
            .ToList();
        // The tools the colony needs come first (0.213.16): the Blacksmith makes them in place of the Smelter's molds.
        var auto = AutoSmithing(colony, hut, anvilTier);
        return auto.Concat(kept.Where(k => !auto.Contains(k))).ToList();
    }

    /// <summary>True while a piece is still to be made: the tab or an order wants more, or the colony needs the tool.</summary>
    public bool SmithStillWanted(Colony colony, Building hut, SmithKind kind, CitizenRecord? smith, int anvilTier) =>
        CraftWant(colony, hut, kind.Key) > SmithStock(colony, hut, kind, smith) || AutoSmithing(colony, hut, anvilTier).Contains(kind);

    /// <summary>
    /// The rows of the Smithing tab: everything kept in stock, and everything that can be made from the
    /// metals the colony has ingots of, that the anvil (if there is one) can work.
    /// </summary>
    public List<SmithKind> SmithRows(Colony colony, Building hut, CitizenRecord? smith)
    {
        var metals = new HashSet<AssetLocation>();
        void Add(IEnumerable<ItemStack> stacks)
        {
            foreach (var s in stacks) if (IsIngot(s) || IsBloom(s)) metals.Add(s.Collectible.Code);
        }
        Add(WarehouseContainers(colony).SelectMany(c => c.Inventory).Where(s => !s.Empty).Select(s => s.Itemstack));
        Add(HutStorage(colony, hut).SelectMany(c => c.Inventory).Where(s => !s.Empty).Select(s => s.Itemstack));
        if (smith != null) Add(PackItems(smith));
        int tier = SmithAnvil(hut)?.OwnMetalTier ?? int.MaxValue;
        return SmithKindsFor(colony, hut.Type).Where(k => CraftKeep(hut, k.Key) > 0 || ((k.FromBloom || metals.Contains(k.Ingot)) && k.Tier <= tier)).ToList();
    }

    /// <summary>Puts the ingots for a piece in the forge, adds fuel if it has little, and lights it.</summary>
    public bool HeatIngots(Colony colony, CitizenRecord smith, BlockEntityForge forge, SmithKind kind)
    {
        if (forge.WorkItemSlot.Empty)
        {
            var ingots = TakeFromPack(colony, smith, kind.IsIngot, kind.Ingots);
            if (ingots == null) return false;
            forge.WorkItemSlot.Itemstack = ingots;
            forge.WorkItemSlot.MarkDirty();
        }
        FuelForge(colony, smith, forge);
        return true;
    }

    /// <summary>Tops the forge up with charcoal and lights it.</summary>
    public void FuelForge(Colony colony, CitizenRecord smith, BlockEntityForge forge)
    {
        var workHut = WorkHutOf(colony, smith);
        int want = FuelPer(workHut, Config.BlacksmithFuel) - forge.FuelSlot.StackSize;
        // The best fuel the smith carries that the forge can take (it holds one kind at a time).
        var pick = PackItems(smith).Where(s => IsForgeFuel(s) && FuelChoiceOk(workHut, s) && (forge.FuelSlot.Empty || s.Collectible.Code.Equals(forge.FuelSlot.Itemstack.Collectible.Code)))
            .OrderBy(ForgeFuelRank).FirstOrDefault();
        if (want > 0 && pick != null && TakeFromPack(colony, smith, s => s.Collectible.Code.Equals(pick.Collectible.Code), want) is { } fuel)
        {
            if (forge.FuelSlot.Empty) forge.FuelSlot.Itemstack = fuel;
            else forge.FuelSlot.Itemstack.StackSize += fuel.StackSize;
            forge.FuelSlot.MarkDirty();
            SaveFuel(colony, smith, fuel); // Efficient Smelting
        }
        if (!forge.IsBurning && forge.FuelLevel > 0) forge.TryIgnite();
        forge.MarkDirty(true);
    }

    /// <summary>Takes the hot ingots out of the forge.</summary>
    public void TakeFromForge(Colony colony, CitizenRecord smith, BlockEntityForge forge)
    {
        var stack = forge.WorkItemSlot.Itemstack;
        if (stack == null) return;
        WearTongs(colony, smith);
        forge.WorkItemSlot.Itemstack = null;
        forge.WorkItemSlot.MarkDirty();
        AddToPack(colony, smith, stack);
        if (stack.StackSize > 0)
        {
            forge.WorkItemSlot.Itemstack = stack;
            forge.WorkItemSlot.MarkDirty();
        }
        // The ingots are hot and out (0.213.22, Aaron): whole pieces of fuel not yet burnt come back out. The piece
        // that is burning stays and the forge goes out when it is gone.
        if (Config.TakeSpareFuelBack && forge.WorkItemSlot.Empty && !forge.FuelSlot.Empty)
        {
            int whole = (int)Math.Floor(forge.FuelLevel);
            if (whole >= forge.FuelSlot.StackSize) whole = forge.FuelSlot.StackSize - (forge.IsBurning ? 1 : 0);
            if (whole > 0)
            {
                var spare = forge.FuelSlot.TakeOut(whole);
                AddToPack(colony, smith, spare, toolBar: false);
                // 0.214.2 (review C5): the slot is empty when all of it came out of a cold forge, so put the rest back whole.
                if (spare.StackSize > 0)
                {
                    if (forge.FuelSlot.Empty) forge.FuelSlot.Itemstack = spare;
                    else forge.FuelSlot.Itemstack.StackSize += spare.StackSize;
                }
                forge.FuelSlot.MarkDirty();
            }
        }
        forge.MarkDirty(true);
        sapi.World.PlaySoundAt(new AssetLocation("sounds/block/ingot"), forge.Pos, 0);
    }

    /// <summary>
    /// The last strike: the hot ingots become the piece, and the piece goes on its handle if the blacksmith
    /// has one. False if the ingots are not there.
    /// </summary>
    public bool FinishPiece(Colony colony, Building hut, CitizenRecord smith, SmithKind kind)
    {
        if (PackCount(smith, kind.IsIngot) < kind.Ingots) return false;
        TakeFromPack(colony, smith, kind.IsIngot, kind.Ingots);
        var made = kind.Piece.Clone();
        bool finished = kind.Assembly == null;
        if (kind.Assembly != null && kind.Handle != null && TakeFromPack(colony, smith, kind.IsHandle, Math.Max(1, kind.Handle.Quantity)) != null)
        {
            made = kind.Assembly.Output!.ResolvedItemStack!.Clone();
            finished = true;
        }
        // No handle in the pack: a stick from any storage will do (0.213.19), else heads piled up unfinished.
        else if (kind.Assembly != null && OnAStick(colony, hut, smith, made) is { } onStick)
        {
            made = onStick;
            finished = true;
        }
        int count = made.StackSize;
        // A head without its handle stays with the smith as before; a finished thing goes to the hut storage (0.209.0, bug 182).
        if (!finished) AddToPack(colony, smith, made, toolBar: false);
        if (made.StackSize > 0) StoreMade(colony, hut, smith, made, hut.HutPos);
        AddStat(hut, kind.FromBloom ? "blooms-hammered" : "smithed", count);
        ForgetCastWants(colony);
        return true;
    }

    /// <summary>True for a piece off the anvil that still waits for its handle (a pickaxe head, a saw blade).</summary>
    public bool IsUnfinishedPiece(Colony colony, Building hut, ItemStack s) =>
        s.Item != null && SmithKindsFor(colony, hut.Type).Any(k => k.Assembly != null && k.Piece.Collectible.Code.Equals(s.Collectible.Code));

    /// <summary>
    /// At a Blacksmith's, Armourer's or Weaponsmith's hut ingots, handles and forge fuel stay, and at an
    /// Armourer's what its armor recipes take and worn metal armor; what was made goes to the warehouse.
    /// </summary>
    ItemMatch BlacksmithHutJunk(Colony colony, Building hut)
    {
        var kinds = SmithKindsFor(colony, hut.Type);
        var recipeInputs = HasHutRecipes(hut.Type) ? HutRecipeInputs(colony, hut) : _ => false;
        bool armourer = hut.Type == BuildingTypes.Armourer;
        return s => !IsIngot(s) && !IsBloom(s) && !IsForgeFuel(s) && !IsBrokenToolPiece(s) && !IsUnfinishedPiece(colony, hut, s) && !(Config.RepairTools && s.Collectible.Code.Path.StartsWith("metalbit-")) && !kinds.Any(k => k.IsHandle(s)) && !recipeInputs(s)
            && !(armourer && (ArmourerMendLeft(s) > 1 - Config.ArmourerMendBelow || IsArmourPart(s)));
    }

    /// <summary>A line about the forge and the anvil for the hut window.</summary>
    public string BlacksmithInfo(Building hut)
    {
        var forge = SmithForge(hut);
        var anvil = SmithAnvil(hut);
        string forgeLine = forge == null ? Lang.Get("createacolony:smith-no-forge", Config.BlacksmithRadius)
            : Lang.Get(forge.IsBurning ? "createacolony:smith-forge-lit" : "createacolony:smith-forge-cold", Math.Round(forge.FuelLevel, 1));
        string anvilLine = anvil == null ? Lang.Get("createacolony:smith-no-anvil", Config.BlacksmithRadius)
            : Lang.Get("createacolony:smith-anvil", anvil.OwnMetalTier);
        return forgeLine + "<br>" + anvilLine;
    }
}
