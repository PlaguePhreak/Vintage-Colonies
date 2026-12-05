using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;
using ItemMatch = System.Func<Vintagestory.API.Common.ItemStack, bool>;

namespace CreateAColony.Colonies;

/// <summary>
/// The copper tool chain at level 0 (0.205.0, Aaron). Huts work from their hut block, so the colony reaches copper
/// before it has proper buildings:
/// 1. the Potter keeps fired tool molds (a pickaxe, a hammer and an anvil mold, config PotteryDefaultKeep);
/// 2. the Smelter sets a mold out by its fire pit and pours copper into it when the colony has no such tool
///    (config SmelterCasts), then takes the cast out and puts a head on a stick (pickaxe, hammer);
/// 3. the Blacksmith sets the anvil and a forge down by its hut block and smiths a saw while the colony has none,
///    so boards (and everything left to fill in later) can be made.
/// </summary>
public partial class ColonyManager
{
    public static bool IsToolMold(ItemStack? s) => s?.Block is BlockToolMold b && b.Code.Path.Contains("-fired-");

    /// <summary>What a tool mold casts: "pickaxe", "hammer", "anvil"...</summary>
    public static string? MoldType(Block? b) => b is BlockToolMold ? b.Variant?["tooltype"] : null;

    /// <summary>Metal units a tool mold takes when full (the block's "requiredUnits", 100 for most heads).</summary>
    static int MoldUnits(BlockEntityToolMold mold)
    {
        // The mold's own number first: Smithing Plus can change it per mold ("dynamic mold units", 0.213.14).
        try
        {
            if (MoldUnitsField?.GetValue(mold) is int own && own > 0) return own;
        }
        catch (Exception) { }
        return Math.Max(1, mold.Block?.Attributes?["requiredUnits"].AsInt(100) ?? 100);
    }
    static readonly System.Reflection.FieldInfo? MoldUnitsField = typeof(BlockEntityToolMold).GetField("requiredUnits", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);

    readonly Dictionary<(string Colony, string Type), (long Ms, bool Wanted)> castWanted = new();

    /// <summary>
    /// True when the colony should cast this tool: it is on config SmelterCasts and the colony has no metal one (nor a
    /// head waiting for its stick). An anvil is wanted while no Blacksmith's Hut has one by it and none is stored.
    /// </summary>
    public bool CastWanted(Colony colony, string type) =>
        // Once a Blacksmith works (hut with a worker, a forge and an anvil) tools are smithed, not cast (0.213.16,
        // Aaron): the Smelter still casts the hammer and the anvil, and goes back to molds when the Blacksmith stops.
        ToolWanted(colony, type) && (type is "hammer" or "anvil" || !BlacksmithWorks(colony));

    /// <summary>True when a Blacksmith's Hut has a living worker, a forge and an anvil (config SmithReplacesCasting).</summary>
    public bool BlacksmithWorks(Colony colony) => Config.SmithReplacesCasting && WorkingSmithy(colony) != null;

    Building? WorkingSmithy(Colony colony) => colony.Buildings.FirstOrDefault(b => b.Type == BuildingTypes.Blacksmith && !b.Removing
        && colony.Citizens.Any(c => c.Alive && !c.Visitor && c.JobCode == Jobs.Blacksmith && c.WorkplacePos != null && c.WorkplacePos.Equals(b.HutPos))
        && SmithForge(b) != null && AllNear<BlockEntityAnvil>(b.HutPos, Config.BlacksmithRadius).Count > 0);

    /// <summary>A tool was made: what the colony wants is worked out afresh.</summary>
    public void ForgetCastWants(Colony colony)
    {
        foreach (var key in castWanted.Keys.Where(k => k.Colony == colony.ColonyId).ToList()) castWanted.Remove(key);
    }

    /// <summary>
    /// The tools a working Blacksmith makes without being told (0.213.16): one of every tool the Smelter would have
    /// cast, in the best metal the colony has the ingots for that the anvil can work, copper when it has none.
    /// </summary>
    public List<SmithKind> AutoSmithing(Colony colony, Building hut, int anvilTier)
    {
        var made = new List<SmithKind>();
        if (hut.Type != BuildingTypes.Blacksmith || !BlacksmithWorks(colony)) return made;
        var stores = ColonyStores(colony).ToList();
        // 0.214.2 (review C1): ingots the smith already carries count too. Before, once it picked up the bronze for a
        // tool the chests looked short, it chose copper instead, put the bronze back and fetched it again, for ever.
        var smith = WorkerAt(colony, hut, Jobs.Blacksmith);
        bool HasIngots(SmithKind k) => CountItems(stores, k.IsIngot) + (smith != null ? PackCount(smith, k.IsIngot) : 0) >= k.Ingots;
        var kinds = SmithKindsFor(colony, hut.Type).Where(k => !k.FromBloom && k.Tier <= anvilTier && k.Sample.Collectible.Tool != null).ToList();
        var listed = (Config.SmelterCasts ?? Array.Empty<string>()).ToList();
        foreach (string type in listed.Concat(MoldTypes().Where(t => !listed.Contains(t))))
        {
            if (type is "hammer" or "anvil" || MoldTool(type) is not { } tool || !ToolWanted(colony, type)) continue;
            var fits = kinds.Where(k => k.Sample.Collectible.Tool == tool && (type == "prospectingpick") == IsProspectingPick(k.Sample)).ToList();
            var best = fits.Where(HasIngots).OrderByDescending(k => k.Tier).ThenByDescending(k => k.Sample.Collectible.ToolTier).FirstOrDefault()
                ?? fits.FirstOrDefault(k => k.Ingot.Path == "ingot-copper");
            if (best != null && !made.Contains(best)) made.Add(best);
        }
        // Its own tongs first, when it has none (0.214.0).
        if (TongsToSmith(colony, hut, smith, anvilTier) is { } tongs)
            made.Insert(0, tongs);
        return made;
    }

    bool ToolWanted(Colony colony, string type)
    {
        bool listed = (Config.SmelterCasts ?? Array.Empty<string>()).Contains(type);
        if (!Config.SmelterCastsTools || !listed && !Config.SmelterKeepsAllMolds) return false;
        long now = sapi.World.ElapsedMilliseconds;
        if (castWanted.TryGetValue((colony.ColonyId, type), out var known) && now - known.Ms < 20_000) return known.Wanted;
        var stores = ColonyStores(colony).ToList();
        bool Has(ItemMatch match) => CountItems(stores, match) > 0 || colony.Citizens.Any(c => c.Alive && !c.Visitor && PackCount(c, match) > 0);
        bool wanted;
        // The hammer and the anvil are the Blacksmith's: only once the colony has a Blacksmith's Hut (a hut block will do).
        bool smithy = colony.Buildings.Any(b => b.Type == BuildingTypes.Blacksmith && !b.Removing);
        // Without one they may still be cast early, last in line (0.213.0, Aaron): see CastQueue.
        if (type is "anvil" or "hammer" && !smithy && !(Config.SmelterKeepsAllMolds && Config.SmelterEarlySmithTools) && !(type == "hammer" && HammerForCrushing(colony))) wanted = false;
        // A prospecting pick only once a hut uses one: a Prospector's Hut or a Miner's Hut (0.212.8).
        else if (type == "prospectingpick" && !colony.Buildings.Any(b => b.Type is BuildingTypes.Prospector or BuildingTypes.Miner && !b.Removing)) wanted = false;
        else if (type == "anvil")
        {
            bool placed = colony.Buildings.Where(b => b.Type == BuildingTypes.Blacksmith && !b.Removing)
                .Any(b => AllNear<BlockEntityAnvil>(b.HutPos, Config.BlacksmithRadius).Count > 0);
            wanted = !placed && !Has(s => s.Block is BlockAnvil);
        }
        else
        {
            var tool = MoldTool(type);
            string head = (type == "prospectingpick" ? "prospectingpickhead" : type + "head") + "-";
            bool waiting = Has(s => s.Collectible.Code.Path.StartsWith(head));
            if (tool == null || waiting) wanted = false;
            // The tools on the list: one for the colony while it has no metal one.
            // A hammer for the Smelter's Hut itself while it has ore chunks to break and none to break them with (0.213.1).
            else if (type == "hammer" && HammerForCrushing(colony)) wanted = true;
            // A hammer each for the Smelter and every Blacksmith (0.213.21): one hammer in the colony was held by the
            // Smelter, so a new Blacksmith waited for a hammer that was never cast.
            else if (type == "hammer" && smithy)
            {
                int users = colony.Citizens.Count(c => c.Alive && !c.Visitor && c.JobCode is Jobs.Smelter or Jobs.Blacksmith);
                int have = CountItems(stores, s => ToolFits(s, EnumTool.Hammer, 0) && IsMetalTool(s))
                    + colony.Citizens.Where(c => c.Alive && !c.Visitor).Sum(c => CarriedItems(c).Count(s => ToolFits(s, EnumTool.Hammer, 0) && IsMetalTool(s)));
                wanted = have < Math.Max(1, users);
            }
            else if (listed) wanted = !Has(s => s.Collectible.Tool == tool && s.Collectible.ToolTier >= 2 && (type != "prospectingpick") == !IsProspectingPick(s));
            // Every other mold (0.213.0): only when a hut asks for the tool, or a worker still uses a stone one.
            else wanted = ToolAskedFor(colony, tool.Value, stores) || FlintToReplace(colony, type, tool.Value, stores);
        }
        castWanted[(colony.ColonyId, type)] = (now, wanted);
        return wanted;
    }

    /// <summary>The tool a mold type casts ("axe" is an axe; a prospecting pick is a pickaxe to the game); null for an anvil, a blade and the like.</summary>
    public static EnumTool? MoldTool(string type) =>
        type == "prospectingpick" ? EnumTool.Pickaxe : Enum.TryParse<EnumTool>(type, true, out var tool) ? tool : null;

    /// <summary>True when a hut's request for this tool is still open and nothing stored fills it.</summary>
    bool ToolAskedFor(Colony colony, EnumTool tool, List<BlockEntityContainer> stores) =>
        colony.Requests.Any(r => r.Remaining > 0 && ParseToolCode(r.ItemCode) is { } need && need.Type == tool
            && CountItems(stores, s => ToolFits(s, need.Type, need.Tier)) == 0);

    /// <summary>
    /// True when a settler's best tool of this type is still stone (config SmelterReplaceTools) and no spare metal one
    /// waits in a chest for it (0.213.0, Aaron: the Smelter replaces flint tools with copper).
    /// </summary>
    bool FlintToReplace(Colony colony, string type, EnumTool tool, List<BlockEntityContainer> stores)
    {
        if (!Config.SmelterReplacesFlint || !(Config.SmelterReplaceTools ?? Array.Empty<string>()).Contains(type)) return false;
        int stone = 0;
        foreach (var c in colony.Citizens.Where(c => c.Alive && !c.Visitor))
        {
            var mine = CarriedItems(c).Where(s => ToolFits(s, tool, 0)).ToList();
            if (mine.Count > 0 && !mine.Any(IsMetalTool)) stone++;
        }
        return stone > 0 && CountItems(stores, s => ToolFits(s, tool, 0) && IsMetalTool(s)) < stone;
    }

    /// <summary>Every kind of fired tool mold in the game, by what it casts ("pickaxe", "axe", "anvil"...).</summary>
    public List<string> MoldTypes() => moldTypes ??= sapi.World.Blocks
        .Where(b => b is BlockToolMold && b.Code != null && b.Code.Path.Contains("-fired-") && MoldType(b) != null)
        .Select(b => MoldType(b)!).Distinct().OrderBy(t => t).ToList();
    List<string>? moldTypes;

    /// <summary>The key of a tool mold type on the Smelter's tick list ("mold-pickaxe").</summary>
    public static string MoldKey(string type) => "mold-" + type;

    /// <summary>The rows of the Smelter's Molds tab: one fired mold of each type (0.214.0).</summary>
    List<CollectKind> MoldKinds() => MoldTypes()
        .Select(t => (Type: t, Block: sapi.World.Blocks.FirstOrDefault(b => b is BlockToolMold && b.Code != null && b.Code.Path.Contains("-fired-") && MoldType(b) == t)))
        .Where(m => m.Block != null).Select(m => new CollectKind(MoldKey(m.Type), new ItemStack(m.Block))).ToList();

    /// <summary>
    /// True when this Smelter's Hut keeps that mold (its Molds tab, 0.214.0). The hut asks for a mold that is ticked; one
    /// that is not ticked is not asked for, and its tool is only cast with a mold the hut already has.
    /// </summary>
    public static bool KeepsMold(Building hut, string type) => MayCollect(hut, MoldKey(type));

    /// <summary>
    /// What the Smelter casts, first things first. The list (config SmelterCasts) in its order, then every other mold
    /// type. With no Blacksmith's Hut the hammer and the anvil go to the very end (0.213.0, Aaron: they can be cast
    /// early, but come first only once there is a Blacksmith).
    /// </summary>
    public List<string> CastQueue(Colony colony)
    {
        var listed = (Config.SmelterCasts ?? Array.Empty<string>()).ToList();
        var order = Config.SmelterKeepsAllMolds ? listed.Concat(MoldTypes().Where(t => !listed.Contains(t))).ToList() : listed;
        if (!colony.Buildings.Any(b => b.Type == BuildingTypes.Blacksmith && !b.Removing))
            order = order.Where(t => t is not ("hammer" or "anvil")).Concat(order.Where(t => t is "hammer" or "anvil")).ToList();
        // Ore chunks waiting and no hammer to break them: the hammer comes first, or no more copper is made (0.213.1).
        if (order.Contains("hammer") && HammerForCrushing(colony)) order = new[] { "hammer" }.Concat(order.Where(t => t != "hammer")).ToList();
        return order.Where(t => CastWanted(colony, t)).ToList();
    }

    /// <summary>The first tool the colony should cast now, or null.</summary>
    public string? NextCast(Colony colony) => CastQueue(colony).FirstOrDefault();

    /// <summary>The request code for a fired mold of this type in any clay ("game:toolmold-*-fired-axe").</summary>
    public string? MoldCode(string type)
    {
        var block = sapi.World.Blocks.FirstOrDefault(b => b is BlockToolMold && b.Code != null && b.Code.Path.Contains("-fired-") && MoldType(b) == type);
        if (block == null) return null;
        var keep = new HashSet<string> { block.Code.Path.Split('-')[0], "fired" };
        keep.UnionWith(type.Split('-'));
        return block.Code.Domain + ":" + string.Join("-", block.Code.Path.Split('-').Select(p => keep.Contains(p) ? p : "*"));
    }

    readonly Dictionary<int, long> moldsAsked = new();

    /// <summary>
    /// The Smelter's Hut keeps one of every tool mold (0.213.0, Aaron): it asks for the ones it has none of, the ones
    /// needed now first, a few at a time (config SmelterMoldRequestsAtOnce) so the Potter is not swamped. Once a minute.
    /// </summary>
    public void EnsureMoldRequests(Colony colony, Building hut, CitizenRecord smelter)
    {
        if (!Config.SmelterCastsTools || !Config.SmelterKeepsAllMolds) return;
        long now = sapi.World.ElapsedMilliseconds;
        if (moldsAsked.TryGetValue(hut.BuildingId, out long last) && now - last < 60_000) return;
        moldsAsked[hut.BuildingId] = now;
        var stores = HutStorage(colony, hut).Cast<BlockEntityContainer>().ToList();
        if (stores.Count == 0) return;
        // Molds standing in the hut's mold racks count as kept (0.213.13).
        stores = stores.Concat(MoldRacks(hut)).ToList();
        var setOut = SmelterToolMolds(hut).Where(m => !m.Shattered).Select(m => MoldType(m.Block)).ToHashSet();
        bool Have(string type) => setOut.Contains(type)
            || CountItems(stores, s => IsToolMold(s) && MoldType(s.Block) == type) > 0
            || PackCount(smelter, s => IsToolMold(s) && MoldType(s.Block) == type) > 0;
        string tag = RequestTag(hut);
        var queue = CastQueue(colony);
        var missing = queue.Concat(MoldTypes().Where(t => !queue.Contains(t))).Where(t => !Have(t) && KeepsMold(hut, t)).ToList();
        int open = colony.Requests.Count(r => r.RequestedBy == tag && r.Remaining > 0 && r.ItemCode.Contains("toolmold"));
        foreach (var type in missing)
        {
            // The mold of a tool the colony wants now is always asked for, whatever else is open (0.213.4: the anvil
            // mold was never asked for while the spare axe and hoe molds held both places).
            if (open >= Math.Max(1, Config.SmelterMoldRequestsAtOnce) && !queue.Contains(type)) break;
            if (MoldCode(type) is not { } code || colony.Requests.Any(r => r.RequestedBy == tag && r.ItemCode == code)) continue;
            AddRequest(colony, code, 1, stores[0].Pos, tag);
            open++;
        }
    }

    /// <summary>The game's mold racks in or by a Smelter's Hut (5 molds each).</summary>
    public List<BlockEntityContainer> MoldRacks(Building hut) => InOrByHut<BlockEntityMoldRack>(hut).Cast<BlockEntityContainer>().ToList();

    /// <summary>True when the game lets this stand on a mold rack.</summary>
    static bool IsRackable(ItemStack s) => s.Collectible.Attributes?["moldrackable"].AsBool(false) == true;

    /// <summary>
    /// Tool molds lying in the hut's storage that are not needed now go onto the hut's mold racks, one to a place
    /// (0.213.13, Aaron: "have them put moulds they dont use currently into them"). The smelter takes a mold off the
    /// rack again when its tool is wanted. Ingot molds stay in the storage: they are in use all the time.
    /// </summary>
    public void RackSpareMolds(Colony colony, Building hut)
    {
        var racks = MoldRacks(hut);
        if (racks.Count == 0) return;
        var wanted = CastQueue(colony);
        foreach (var chest in HutStorage(colony, hut))
        {
            foreach (var slot in chest.Inventory)
            {
                if (slot.Empty || !IsToolMold(slot.Itemstack) || !IsRackable(slot.Itemstack) || wanted.Contains(MoldType(slot.Itemstack.Block) ?? "")) continue;
                while (slot.Itemstack is { StackSize: > 0 })
                {
                    var rack = racks.FirstOrDefault(r => r.Inventory.Any(s => s.Empty));
                    if (rack == null) return;
                    var free = rack.Inventory.First(s => s.Empty);
                    free.Itemstack = slot.TakeOut(1);
                    free.MarkDirty();
                    slot.MarkDirty();
                    rack.MarkDirty(true);
                    chest.MarkDirty(true);
                }
            }
        }
    }

    /// <summary>A chest anywhere in the colony with a metal tool a worker with a stone one can take.</summary>
    public BlockEntityContainer? MetalToolChest(Colony colony, ItemMatch better) =>
        ColonyStores(colony).FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && better(s.Itemstack!)));

    /// <summary>A chest anywhere in the colony with a fired mold of this type, so the smelter fetches it itself.</summary>
    public BlockEntityContainer? MoldChest(Colony colony, string type) =>
        ColonyStores(colony).FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && IsToolMold(s.Itemstack) && MoldType(s.Itemstack!.Block) == type));

    /// <summary>The smelter's own hut when the colony casts this thing (a request for a pickaxe, a prospecting pick, an axe...); for wording.</summary>
    public Building? CastMaker(Colony colony, string code)
    {
        if (!Config.SmelterCastsTools) return null;
        var hut = colony.Buildings.FirstOrDefault(b => b.Type == BuildingTypes.Smelter && !b.Removing);
        if (hut == null) return null;
        var types = Config.SmelterKeepsAllMolds ? MoldTypes() : (Config.SmelterCasts ?? Array.Empty<string>()).ToList();
        bool fits = ParseToolCode(code) is { } need
            ? types.Any(t => t != "prospectingpick" && MoldTool(t) == need.Type)
            : types.Any(t => code.Contains(":" + t + "-") || code.Contains(":" + t + "head-"));
        return fits ? hut : null;
    }

    /// <summary>Report lines (0.214.0): every tool mold set out by the Smelter's fire, with its metal, and the molds its hut does not keep.</summary>
    public List<string> SmelterMoldLines(Building hut, ICoreAPI api)
    {
        var lines = new List<string>();
        foreach (var mold in SmelterToolMolds(hut))
        {
            string metal = mold.MetalContent == null ? "empty" : $"{mold.FillLevel} of {MoldUnits(mold)} units of {mold.MetalContent.GetName()}";
            lines.Add($"Tool mold ({MoldType(mold.Block)}) by the fire at {mold.Pos.ToLocalPosition(api)}: {metal}{(mold.Shattered ? ", BROKEN" : "")}");
        }
        foreach (var mold in SmelterMolds(hut))
            lines.Add($"Ingot mold by the fire at {mold.Pos.ToLocalPosition(api)}: left {(mold.ContentsLeft == null ? "empty" : mold.FillLevelLeft + " units " + mold.ContentsLeft.GetName())}, right {(mold.ContentsRight == null ? "empty" : mold.FillLevelRight + " units " + mold.ContentsRight.GetName())}");
        var off = MoldTypes().Where(t => !KeepsMold(hut, t)).ToList();
        if (off.Count > 0) lines.Add("Molds not kept (Molds tab): " + string.Join(", ", off));
        return lines;
    }

    /// <summary>Tool molds set out by the smelter's fire pit (or its hut).</summary>
    public List<BlockEntityToolMold> SmelterToolMolds(Building hut)
    {
        var at = SmelterFirepit(hut)?.Pos ?? hut.HutPos;
        return AllNear<BlockEntityToolMold>(at, Config.SmelterMoldRadius);
    }

    /// <summary>
    /// A tool mold that takes metal now: not broken, not full, and its tool still wanted. A mold part full of metal
    /// that has set hard still takes more of the same metal, as it does for a player (0.213.4: an anvil takes 900
    /// units, more than one pour, and was left for ever at the first 300).
    /// </summary>
    bool CastMoldOpen(Colony colony, BlockEntityToolMold mold) =>
        !mold.Shattered && !mold.IsFull && MoldType(mold.Block) is { } type
        // A mold already part full is finished whatever else changes: the metal in it is not wasted.
        && (mold.FillLevel > 0 && mold.MetalContent != null || CastWanted(colony, type));

    /// <summary>Tool molds by the fire that take metal now.</summary>
    public List<BlockEntityToolMold> OpenCastMolds(Colony colony, Building hut)
    {
        var queue = CastQueue(colony);
        // First things first (0.213.0): the metal goes into the mold of the tool that is first in line.
        return SmelterToolMolds(hut).Where(m => CastMoldOpen(colony, m)).OrderBy(m => queue.IndexOf(MoldType(m.Block) ?? "") is var i && i < 0 ? 99 : i).ToList();
    }

    /// <summary>Ingots' worth of metal the open tool molds still take (an anvil takes 9).</summary>
    public int CastIngots(Colony colony, Building hut) =>
        (int)Math.Ceiling(OpenCastMolds(colony, hut).Sum(m => MoldUnits(m) - m.FillLevel) / 100.0);

    /// <summary>A tool mold with a hard, full cast in it to take out.</summary>
    public BlockEntityToolMold? CastReady(Building hut) => SmelterToolMolds(hut).FirstOrDefault(m => m.IsFull && m.IsHardened && !m.Shattered);

    /// <summary>The kind of metal to melt for the tool molds: copper first.</summary>
    public SmeltKind? CastMetal() => SmeltKinds().FirstOrDefault(k => k.Key == "game:ingot-copper" && k.Alloy == null && !k.Bloomery);

    /// <summary>Pours molten metal into the open tool molds first. Returns the units left in the crucible.</summary>
    int PourIntoToolMolds(Colony colony, Building hut, ItemStack metal, int units, float temp, ref int poured)
    {
        foreach (var mold in OpenCastMolds(colony, hut))
        {
            if (units <= 0) break;
            if (!mold.CanReceive(metal)) continue;
            int amount = Math.Min(units, MoldUnits(mold) - mold.FillLevel);
            if (amount <= 0) continue;
            int before = amount;
            mold.ReceiveLiquidMetal(metal, ref amount, temp);
            units -= before - amount;
            if (before - amount > 0) poured++;
            mold.MarkDirty(true);
        }
        return units;
    }

    /// <summary>
    /// Takes the cast out of a tool mold, as a player does: the mold is ready again (unless it breaks when filled), and
    /// a head goes on a stick at once when there is one in the smelter's pack, its hut or the warehouse.
    /// </summary>
    public void TakeCast(Colony colony, Building hut, CitizenRecord smelter, BlockEntityToolMold mold)
    {
        if (!mold.IsFull || !mold.IsHardened) return;
        var stacks = mold.GetStateAwareMoldedStacks() ?? Array.Empty<ItemStack>();
        if (stacks.Length == 0) return;
        if (mold.BreaksWhenFilled) sapi.World.BlockAccessor.SetBlock(0, mold.Pos);
        else if (Config.SmelterKeepsAllMolds && mold.Block != null)
        {
            // Back into the hut (0.213.0): the mold is set out only while it is used, so the fire has room for the next one.
            var kept = new ItemStack(mold.Block);
            sapi.World.BlockAccessor.SetBlock(0, mold.Pos);
            PutBack(HutStorage(colony, hut).Cast<BlockEntityContainer>().ToList(), kept);
        }
        else
        {
            mold.MetalContent = null;
            mold.FillLevel = 0;
            mold.MarkDirty(true);
        }
        foreach (var cast in stacks)
        {
            var made = OnAStick(colony, hut, smelter, cast) ?? cast;
            if (AddToPack(colony, smelter, made) == 0 || made.StackSize > 0) PutBack(HutStorage(colony, hut).Cast<BlockEntityContainer>().ToList(), made);
            AddStat(hut, "cast:" + made.Collectible.Code.Path);
            LogEvent(colony, "event-smelter-cast", smelter.Name, made.GetName());
        }
        foreach (var type in Config.SmelterCasts ?? Array.Empty<string>()) castWanted.Remove((colony.ColonyId, type));
        MarkDirty(colony);
    }

    readonly Dictionary<int, long> headsChecked = new();

    /// <summary>
    /// A cast head left in the Smelter's Hut or the smelter's pack (no stick at the time) goes on a stick now (0.212.9).
    /// Checked every 20 seconds; true when a tool was made.
    /// </summary>
    public bool FinishHeads(Colony colony, Building hut, CitizenRecord smelter, ItemMatch? pieces = null)
    {
        long now = sapi.World.ElapsedMilliseconds;
        if (headsChecked.TryGetValue(hut.BuildingId, out long last) && now - last < 20_000) return false;
        headsChecked[hut.BuildingId] = now;
        var stores = HutStorage(colony, hut).Cast<BlockEntityContainer>().ToList();
        // A Blacksmith names its own pieces (0.213.19): a saw blade is no "head" by name but goes on a stick too.
        ItemMatch isHead = pieces ?? (s => s.Item != null && s.Collectible.Tool == null && s.Collectible.FirstCodePart().EndsWith("head"));
        var head = TakeFromPack(colony, smelter, isHead, 1) ?? TakeItems(stores, isHead, 1);
        if (head == null) return false;
        var tool = OnAStick(colony, hut, smelter, head);
        if (tool == null)
        {
            PutBack(stores, head);
            return false;
        }
        PutBack(stores, tool);
        if (pieces != null) ForgetCastWants(colony);
        else
        {
            AddStat(hut, "cast:" + tool.Collectible.Code.Path);
            LogEvent(colony, "event-smelter-cast", smelter.Name, tool.GetName());
        }
        MarkDirty(colony);
        return true;
    }

    /// <summary>A head put on a stick, as the game's grid recipe does (pickaxe head and stick make a pickaxe); null when it needs none or there is no stick.</summary>
    ItemStack? OnAStick(Colony colony, Building hut, CitizenRecord worker, ItemStack head)
    {
        var assemblies = sapi.World.GridRecipes.Where(r => r.Output?.ResolvedItemStack != null && r.ResolvedIngredients != null
            && r.ResolvedIngredients.Count(i => i != null) == 2).ToList();
        var (recipe, handle) = FindAssembly(assemblies, head);
        if (recipe == null || handle == null) return null;
        ItemMatch isHandle = s => handle.SatisfiesAsIngredient(s, false);
        int need = Math.Max(1, handle.Quantity);
        var stick = TakeFromPack(colony, worker, isHandle, need)
            ?? TakeItems(HutStorage(colony, hut).Cast<BlockEntityContainer>().ToList(), isHandle, need)
            ?? TakeItems(WarehouseContainers(colony).Cast<BlockEntityContainer>().ToList(), isHandle, need)
            // Any other hut's storage (0.212.9): sticks often sit with the Builder or Forester, not in the Warehouse.
            ?? TakeItems(ColonyStores(colony).ToList(), isHandle, need);
        if (stick == null || stick.StackSize < need)
        {
            EnsureCraftRequest(colony, hut, "game:stick", need);
            if (stick != null) AddToPack(colony, worker, stick);
            return null;
        }
        var tool = recipe.Output!.ResolvedItemStack!.Clone();
        // The head's metal: the recipe's {metal} comes from the head's own code.
        if (head.Collectible.Variant?["metal"] is { } metal)
        {
            var code = tool.Collectible.Code.Path.Contains('-') ? tool.Collectible.CodeWithVariant("metal", metal) : null;
            if (code != null && sapi.World.GetItem(code) is { } item) tool = new ItemStack(item);
        }
        return tool;
    }

    /// <summary>Sets a fired tool mold of this type down at the spot, as a player does.</summary>
    public bool PlaceToolMold(Colony colony, CitizenRecord smelter, BlockPos pos, string type)
    {
        var mold = TakeFromPack(colony, smelter, s => IsToolMold(s) && MoldType(s.Block) == type, 1);
        if (mold?.Block == null) return false;
        var ba = sapi.World.BlockAccessor;
        if (!ba.GetBlock(pos).IsReplacableBy(mold.Block))
        {
            AddToPack(colony, smelter, mold);
            return false;
        }
        ba.SetBlock(mold.Block.BlockId, pos, mold);
        ba.MarkBlockDirty(pos);
        if (mold.Block.Sounds?.Place != null) sapi.World.PlaySoundAt(mold.Block.Sounds.Place, pos, -0.5);
        return true;
    }

    /// <summary>A spot beside a hut block to set a work block (an anvil, a forge) down: free, on solid ground, in the colony.</summary>
    public BlockPos? StationSpot(Colony colony, Building hut, Block block)
    {
        var ba = sapi.World.BlockAccessor;
        for (int ring = 2; ring <= 4; ring++)
        for (int dx = -ring; dx <= ring; dx++)
        for (int dz = -ring; dz <= ring; dz++)
        {
            if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != ring) continue;
            for (int dy = 1; dy >= -1; dy--)
            {
                var pos = hut.HutPos.AddCopy(dx, dy, dz);
                if (!ba.GetBlock(pos).IsReplacableBy(block) || ba.GetBlock(pos, BlockLayersAccess.Fluid).Id != 0) continue;
                if (!ba.GetBlock(pos.UpCopy()).IsReplacableBy(block)) continue;
                var below = pos.DownCopy();
                if (!ba.GetBlock(below).SideSolid[BlockFacing.UP.Index]) continue;
                if (ba.GetBlock(pos.UpCopy()) is BlockDoor || ba.GetBlock(pos) is BlockDoor) continue;
                if (GetAt(pos) != colony || !CanWorkAt(colony, pos) || NearBuildingOtherThan(colony, pos, hut)) continue;
                return pos;
            }
        }
        return null;
    }

    /// <summary>True when a spot is inside another building's space (a level 0 hut's own spot is free to use).</summary>
    bool NearBuildingOtherThan(Colony colony, BlockPos pos, Building hut) =>
        colony.Buildings.Any(b => b.BuildingId != hut.BuildingId && !b.Removing && Footprint(b).Contains(pos.X, pos.Y, pos.Z));

    /// <summary>
    /// A level 0 Blacksmith sets its own work blocks down (Aaron): an anvil or a forge from its pack, its hut storage or
    /// the warehouse goes beside the hut block. Returns true when it set one down; asks for a forge when there is none.
    /// </summary>
    public bool SetUpStation(Colony colony, Building hut, CitizenRecord smith, bool anvil)
    {
        if (!Config.BlacksmithSetsUpStations) return false;
        ItemMatch match = anvil ? s => s.Block is BlockAnvil : s => s.Block is BlockForge;
        var stack = TakeFromPack(colony, smith, match, 1)
            ?? TakeItems(HutStorage(colony, hut).Cast<BlockEntityContainer>().ToList(), match, 1)
            ?? TakeItems(WarehouseContainers(colony).Cast<BlockEntityContainer>().ToList(), match, 1);
        if (stack?.Block is not { } block)
        {
            // The Stonemason makes a forge from cobblestone; the Smelter casts the anvil.
            if (!anvil) EnsureCraftRequest(colony, hut, "game:forge", 1);
            return false;
        }
        var spot = StationSpot(colony, hut, block);
        if (spot == null)
        {
            AddToPack(colony, smith, stack);
            return false;
        }
        var ba = sapi.World.BlockAccessor;
        ba.SetBlock(block.BlockId, spot, stack);
        ba.MarkBlockDirty(spot);
        if (block.Sounds?.Place != null) sapi.World.PlaySoundAt(block.Sounds.Place, spot, -0.5);
        hut.SetDownStations.Add(spot.Copy());
        Mod.Logger.Notification("[createacolony] {0} set a {1} down by {2} at {3}", smith.Name, block.Code, BuildingName(hut), spot);
        LogEvent(colony, "event-smith-station", smith.Name, stack.GetName(), BuildingName(hut));
        MarkDirty(colony);
        return true;
    }

    /// <summary>
    /// A forge or anvil the smith set down (SetUpStation) is taken back once the built hut has its own of that kind
    /// inside the design, and it is cold and empty (0.214.0, after test 5: Aaron broke Cecily's stray forge by hand).
    /// The block goes into the smith's pack, its fuel too. True when one was taken back.
    /// </summary>
    public bool TakeBackStations(Colony colony, Building hut, CitizenRecord smith)
    {
        if (hut.SetDownStations.Count == 0 || hut.Level < 1) return false;
        var ba = sapi.World.BlockAccessor;
        foreach (var pos in hut.SetDownStations.ToList())
        {
            if (ba.GetChunkAtBlockPos(pos) == null) continue;
            if (InDesign(hut, pos)) { hut.SetDownStations.Remove(pos); continue; }
            var be = ba.GetBlockEntity(pos);
            var block = ba.GetBlock(pos);
            if (be is BlockEntityForge forge)
            {
                if (!SmithForges(hut).Any(f => !f.Pos.Equals(pos) && InDesign(hut, f.Pos))) continue;
                if (forge.IsBurning || !forge.WorkItemSlot.Empty) continue;
                // 0.214.2 (review C4): what does not fit in the pack goes into the hut storage, never lost.
                if (!forge.FuelSlot.Empty) StoreMade(colony, hut, smith, forge.FuelSlot.TakeOutWhole(), pos);
            }
            else if (be is BlockEntityAnvil anvil)
            {
                if (!AllNear<BlockEntityAnvil>(hut.HutPos, Config.BlacksmithRadius).Any(a => !a.Pos.Equals(pos) && InDesign(hut, a.Pos))) continue;
                if (anvil.WorkItemStack != null && !AnvilShowsOurs(anvil)) continue;
                ClearAnvilShow(anvil);
            }
            else { hut.SetDownStations.Remove(pos); continue; }
            var item = block.OnPickBlock(sapi.World, pos) ?? new ItemStack(block);
            ba.SetBlock(0, pos);
            ba.MarkBlockDirty(pos);
            StoreMade(colony, hut, smith, item, pos);
            hut.SetDownStations.Remove(pos);
            Mod.Logger.Notification("[createacolony] {0} took back the {1} set down at {2}: {3} has its own now", smith.Name, block.Code, pos, BuildingName(hut));
            Diary(smith, "took back the " + item.GetName() + " set down by the hut");
            MarkDirty(colony);
            return true;
        }
        return false;
    }

    /// <summary>
    /// A level 0 Smelter lays its own fire pit beside the hut block from firewood (FirepitFirewood pieces, as a player
    /// builds one up), so it can smelt before its building is up. False when there is no firewood or no spot.
    /// </summary>
    public bool SetUpFirepit(Colony colony, Building hut, CitizenRecord smelter)
    {
        if (!(hut.Type == BuildingTypes.Gatherer ? Config.GathererLaysFirepit : Config.SmelterLaysFirepit)) return false;
        var block = sapi.World.GetBlock(new AssetLocation("game:firepit-cold"));
        if (block == null || block.Id == 0) return false;
        int need = Math.Max(1, Config.FirepitFirewood);
        var spot = StationSpot(colony, hut, block);
        if (spot == null) return false;
        var hutStores = HutStorage(colony, hut).Cast<BlockEntityContainer>().ToList();
        var warehouse = WarehouseContainers(colony).Cast<BlockEntityContainer>().ToList();
        if (PackCount(smelter, IsFirewood) + CountItems(hutStores, IsFirewood) + CountItems(warehouse, IsFirewood) < need)
        {
            EnsureCraftRequest(colony, hut, "game:firewood", need);
            return false;
        }
        int left = need;
        while (left > 0 && (TakeFromPack(colony, smelter, IsFirewood, left) ?? TakeItems(hutStores, IsFirewood, left) ?? TakeItems(warehouse, IsFirewood, left)) is { } part)
        {
            left -= part.StackSize;
        }
        var ba = sapi.World.BlockAccessor;
        ba.SetBlock(block.BlockId, spot);
        ba.MarkBlockDirty(spot);
        LogEvent(colony, "event-smith-station", smelter.Name, block.GetPlacedBlockName(sapi.World, spot), BuildingName(hut));
        MarkDirty(colony);
        return true;
    }

    /// <summary>One saw is wanted at the Blacksmith's Hut while the colony has none (Aaron: the saw opens up boards).</summary>
    public int SawWant(Colony colony, Building hut, string key) =>
        Config.BlacksmithMakesSaw && hut.Type == BuildingTypes.Blacksmith && key == "game:saw-copper" && !ColonyHasSaw(colony) ? 1 : 0;
}
