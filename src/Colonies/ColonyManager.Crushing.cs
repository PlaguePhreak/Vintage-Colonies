using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.GameContent;
using ItemMatch = System.Func<Vintagestory.API.Common.ItemStack, bool>;

namespace CreateAColony.Colonies;

/// <summary>
/// Ore chunks into nuggets (0.213.1, Aaron: "we need a hammer to smash the ores"). A miner brings ore chunks, but a
/// crucible only takes nuggets. A player breaks a chunk with a hammer in the crafting grid; the Smelter does the same
/// with the game's own recipes: she fetches chunks from any hut, and with a hammer in her pack or hut she breaks them.
/// </summary>
public partial class ColonyManager
{
    readonly Dictionary<AssetLocation, (GridRecipe Recipe, CraftingRecipeIngredient Ore, CraftingRecipeIngredient Hammer)?> crushRecipes = new();
    readonly Dictionary<int, long> crushChecked = new();

    /// <summary>The game's grid recipe that breaks this with a hammer into something a crucible melts; null when there is none.</summary>
    (GridRecipe Recipe, CraftingRecipeIngredient Ore, CraftingRecipeIngredient Hammer)? CrushRecipe(ItemStack stack)
    {
        var code = stack.Collectible.Code;
        if (crushRecipes.TryGetValue(code, out var known)) return known;
        (GridRecipe, CraftingRecipeIngredient, CraftingRecipeIngredient)? found = null;
        // Never metal that is already made: the game's ingot + chisel recipe gives metal bits, and since any tool
        // counted as the hammer (0.213.2) the smelter chopped her own ingots back into bits (0.213.13, test 5 day 76).
        bool madeMetal = code.Path.StartsWith("ingot-") || code.Path.StartsWith("metal");
        if (!IsSmeltable(stack) && !madeMetal)
        {
            foreach (var recipe in sapi.World.GridRecipes)
            {
                var output = recipe.Output?.ResolvedItemStack;
                if (output == null || recipe.ResolvedIngredients == null || !IsSmeltable(output) || output.Collectible.Code.Path.StartsWith("metalbit")) continue;
                var parts = recipe.ResolvedIngredients.Where(i => i != null).Select(i => i!).ToList();
                if (parts.Count != 2) continue;
                // The game names the hammer by tag ("tool-hammer"), with no item code: any tool part will do (0.213.2).
                var hammer = parts.FirstOrDefault(i => i.IsTool);
                var ore = parts.FirstOrDefault(i => i != hammer && !i.IsTool);
                if (hammer == null || ore == null || !ore.SatisfiesAsIngredient(stack, false)) continue;
                found = (recipe, ore, hammer);
                break;
            }
        }
        crushRecipes[code] = found;
        return found;
    }

    /// <summary>True for an ore chunk a hammer breaks into nuggets.</summary>
    public bool IsCrushable(ItemStack? stack) => stack != null && Config.SmelterCrushesOre && CrushRecipe(stack) != null;

    static bool IsCrushHammer(ItemStack? s) => ToolFits(s, EnumTool.Hammer, 0);

    /// <summary>
    /// A second hammer the smelter carries goes into the hut's storage (0.213.24): the one cast for the Blacksmith
    /// stayed on the Smelter's tool bar, so the Blacksmith never got it. True when one was put away.
    /// </summary>
    public bool StoreSpareHammer(Colony colony, Building hut, CitizenRecord smelter)
    {
        if (CarriedItems(smelter).Count(IsCrushHammer) < 2) return false;
        var stores = HutStorage(colony, hut).Cast<BlockEntityContainer>().ToList();
        if (stores.Count == 0) return false;
        var spare = TakeFromPack(colony, smelter, IsCrushHammer, 1) ?? TakeFromToolBar(colony, smelter, IsCrushHammer);
        if (spare == null) return false;
        PutBack(stores, spare);
        return true;
    }

    /// <summary>True when the Smelter of this hut carries a hammer, so one lying in the hut's storage is a spare.</summary>
    bool SmelterHasOwnHammer(Colony colony, Building hut) => WorkersAt(colony, hut).Any(w => CarriedItems(w).Any(IsCrushHammer));

    /// <summary>True when the smelter has a hammer: in her pack or her hut's storage.</summary>
    public bool SmelterHasHammer(Colony colony, Building hut, CitizenRecord? smelter) =>
        smelter != null && PackCount(smelter, IsCrushHammer) > 0 || CountItems(HutStorage(colony, hut).Cast<BlockEntityContainer>().ToList(), IsCrushHammer) > 0;

    /// <summary>A chest in another hut or the Warehouse with ore chunks to break, so the smelter goes for them herself.</summary>
    public BlockEntityContainer? CrushOreChest(Colony colony, Building hut)
    {
        if (!Config.SmelterCrushesOre) return null;
        var own = HutStorage(colony, hut).Cast<BlockEntityContainer>().ToHashSet();
        return ColonyStores(colony).FirstOrDefault(c => !own.Contains(c) && c.Inventory.Any(s => !s.Empty && IsCrushable(s.Itemstack)));
    }

    /// <summary>True when the colony has ore chunks but a Smelter's Hut has no hammer to break them: a hammer is cast for it.</summary>
    bool HammerForCrushing(Colony colony)
    {
        if (!Config.SmelterCrushesOre) return false;
        var smelters = colony.Buildings.Where(b => b.Type == BuildingTypes.Smelter && !b.Removing).ToList();
        if (smelters.Count == 0) return false;
        bool ore = ColonyStores(colony).Any(c => c.Inventory.Any(s => !s.Empty && IsCrushable(s.Itemstack)))
            || colony.Citizens.Any(c => c.Alive && !c.Visitor && PackCount(c, s => IsCrushable(s)) > 0);
        if (!ore) return false;
        return smelters.Any(h => !SmelterHasHammer(colony, h, colony.Citizens.FirstOrDefault(c => c.Alive && c.JobCode == Jobs.Smelter && c.WorkplacePos != null && c.WorkplacePos.Equals(h.HutPos))));
    }

    /// <summary>
    /// True when the smelter has a hammer and ore chunks in her pack or hut, and the last go was 20 seconds ago or more,
    /// so she stands and breaks them (0.214.0: a work step with a swing, before it happened at once).
    /// </summary>
    public bool CrushReady(Colony colony, Building hut, CitizenRecord smelter)
    {
        if (!Config.SmelterCrushesOre || !SmelterHasHammer(colony, hut, smelter)) return false;
        if (crushChecked.TryGetValue(hut.BuildingId, out long last) && sapi.World.ElapsedMilliseconds - last < 20_000) return false;
        return PackCount(smelter, s => IsCrushable(s)) > 0
            || HutStorage(colony, hut).Cast<BlockEntityContainer>().Any(c => c.Inventory.Any(s => !s.Empty && IsCrushable(s.Itemstack)));
    }

    /// <summary>
    /// Moves a hammer from the smelter's pack or hut into her hand for the swing. True when she holds one.
    /// </summary>
    public bool HammerInHand(Colony colony, Building hut, CitizenRecord smelter, ItemSlot hand)
    {
        if (IsCrushHammer(hand.Itemstack)) return true;
        var hammer = TakeFromPack(colony, smelter, IsCrushHammer, 1)
            ?? TakeItems(HutStorage(colony, hut).Cast<BlockEntityContainer>().ToList(), IsCrushHammer, 1);
        if (hammer == null) return false;
        if (!hand.Empty)
        {
            AddToPack(colony, smelter, hand.Itemstack);
            if (hand.Itemstack is { StackSize: > 0 } left) PutBack(HutStorage(colony, hut).Cast<BlockEntityContainer>().ToList(), left);
        }
        hand.Itemstack = hammer;
        hand.MarkDirty();
        return true;
    }

    /// <summary>
    /// Breaks ore chunks in the smelter's pack and hut into nuggets with her hammer, up to config SmelterCrushPerGo
    /// chunks a go. The nuggets go into the hut. Each chunk wears the hammer once, as the game's grid recipe does
    /// (0.214.0). Returns how many chunks were broken.
    /// </summary>
    public int CrushOre(Colony colony, Building hut, CitizenRecord smelter, EntityAgent? worker = null, ItemSlot? hand = null)
    {
        if (!Config.SmelterCrushesOre) return 0;
        crushChecked[hut.BuildingId] = sapi.World.ElapsedMilliseconds;
        if (!SmelterHasHammer(colony, hut, smelter) && !IsCrushHammer(hand?.Itemstack)) return 0;
        var stores = HutStorage(colony, hut).Cast<BlockEntityContainer>().ToList();
        int left = Math.Max(1, Config.SmelterCrushPerGo), done = 0;
        string? name = null;
        while (left > 0)
        {
            // A worn-out hammer ends the go.
            if (hand != null && !IsCrushHammer(hand.Itemstack) && !SmelterHasHammer(colony, hut, smelter)) break;
            var chunk = TakeFromPack(colony, smelter, s => IsCrushable(s), 1) ?? TakeItems(stores, s => IsCrushable(s), 1);
            if (chunk == null || CrushRecipe(chunk) is not { } how) break;
            int need = Math.Max(1, how.Ore.Quantity);
            if (need > 1)
            {
                var more = TakeFromPack(colony, smelter, s => how.Ore.SatisfiesAsIngredient(s, false), need - 1)
                    ?? TakeItems(stores, s => how.Ore.SatisfiesAsIngredient(s, false), need - 1);
                if (more == null || more.StackSize < need - 1)
                {
                    PutBack(stores, chunk);
                    if (more != null) PutBack(stores, more);
                    break;
                }
            }
            name ??= chunk.GetName();
            var nuggets = how.Recipe.Output!.ResolvedItemStack!.Clone();
            // As the game does (ItemNugget.OnCreatedByCrafting): a chunk gives its metal units / 5 nuggets.
            if (chunk.Collectible is ItemOre) nuggets.StackSize = Math.Max(1, (chunk.ItemAttributes?["metalUnits"].AsInt(5) ?? 5) / 5);
            PutBack(stores, nuggets);
            if (worker != null && hand != null && IsCrushHammer(hand.Itemstack)) WearTool(worker, hand);
            left -= need;
            done += need;
        }
        if (done > 0)
        {
            AddStat(hut, "crushed", done);
            LogEvent(colony, "event-smelter-crushed", smelter.Name, done.ToString(), name ?? "");
            sapi.World.PlaySoundAt(new AssetLocation("sounds/block/rock-hit-pickaxe"), hut.HutPos, 0);
            MarkDirty(colony);
        }
        return done;
    }
}
