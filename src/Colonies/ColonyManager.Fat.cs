using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CreateAColony.Colonies;

/// <summary>
/// Fat (0.209.20, Aaron). Raw fat from hunters and butchers rots in a few days. The cook renders it in a cooking pot
/// on the fire pit, with the game's own "rendered fat" pot recipes: rendered fat never rots. The cook keeps it and
/// seals every crock of meal it carries with one piece, as a player does, so the meal keeps far longer.
/// </summary>
public partial class ColonyManager
{
    public static bool IsRawFat(ItemStack s) => s.Collectible.Code.Domain == "game" && s.Collectible.Code.Path == "fat";

    public static bool IsRenderedFat(ItemStack s) => s.Collectible.Code.Domain == "game" && s.Collectible.Code.Path == "fat-rendered";

    List<CookingRecipe>? renderRecipes;

    /// <summary>The game's pot recipes that turn raw fat into rendered fat, one for each number of pot slots filled.</summary>
    List<CookingRecipe> RenderRecipes() => renderRecipes ??= (sapi.GetCookingRecipes() ?? new List<CookingRecipe>())
        .Where(r => r.Enabled && r.Ingredients?.Length > 0 && r.CooksInto?.ResolvedItemstack is { } made && IsRenderedFat(made))
        .ToList();

    /// <summary>Rendered fat the kitchen has: with the cook, in the kitchen and in the warehouse.</summary>
    public int RenderedFatStock(Colony colony, Building hut, CitizenRecord cook) =>
        PackCount(cook, IsRenderedFat) + CountItems(KitchenStores(colony, hut), IsRenderedFat) + CountItems(WarehouseContainers(colony), IsRenderedFat);

    /// <summary>A chest outside the kitchen with raw fat the cook may fetch: the Warehouse first, then a Hunter's or Butcher's Hut.</summary>
    public BlockPos? RawFatToFetch(Colony colony)
    {
        bool Has(BlockEntityContainer c) => c.Inventory.Any(s => !s.Empty && IsRawFat(s.Itemstack));
        return WarehouseContainers(colony).FirstOrDefault(Has)?.Pos
            ?? colony.Buildings.Where(b => b.Type is BuildingTypes.Hunter or BuildingTypes.Butcher).SelectMany(b => HutStorage(colony, b)).FirstOrDefault(Has)?.Pos;
    }

    /// <summary>
    /// A pot of raw fat to render, from the fat the cook carries and the kitchen holds: as many pot slots as there is
    /// fat for (up to four), the same number of pieces in each. Null with no fat, no pot or no recipe.
    /// </summary>
    public MealPlan? RenderPlan(Colony colony, Building hut, CitizenRecord cook, List<BlockEntityContainer> storage)
    {
        var sample = PackItems(cook).FirstOrDefault(IsRawFat)
            ?? storage.SelectMany(c => c.Inventory).FirstOrDefault(s => !s.Empty && IsRawFat(s.Itemstack))?.Itemstack;
        if (sample == null) return null;
        int fat = PackCount(cook, IsRawFat) + CountItems(storage, IsRawFat);
        var pot = FindCleanPot(colony, hut, cook) ?? DefaultPot();
        if (pot?.Block is not BlockCookingContainer potBlock) return null;
        int potSlots = pot.ItemAttributes?["cookingContainerSlots"].AsInt(4) ?? 4;
        for (int used = Math.Min(Math.Min(4, potSlots), fat); used >= 1; used--)
        {
            var recipe = RenderRecipes().FirstOrDefault(r => r.Ingredients!.Length == used && r.Ingredients.All(i => i.GetMatchingStack(sample) != null));
            if (recipe == null) continue;
            int each = Math.Clamp(fat / used, 1, Math.Max(1, potBlock.MaxServingSize));
            return new MealPlan { Recipe = recipe, Slots = Enumerable.Repeat((sample, each), used).ToList(), Servings = each };
        }
        return null;
    }

    /// <summary>
    /// True when the fire pit holds a pot of finished rendered fat. The game leaves the pot in the fire pit's input
    /// slot and the rendered fat in the pot's first slot; nothing goes to the output slot.
    /// </summary>
    public bool RenderedWaiting(BlockEntityFirepit pit) =>
        pit.inputSlot.Itemstack?.Block is BlockCookedContainer && pit.otherCookingSlots != null
        && pit.otherCookingSlots.Any(s => !s.Empty && IsRenderedFat(s.Itemstack));

    /// <summary>Takes the rendered fat and the pot off the fire pit. The pot is clean again, as when a player empties it.</summary>
    public void TakeRendered(Colony colony, CitizenRecord cook, BlockEntityFirepit pit)
    {
        if (!RenderedWaiting(pit) || pit.inputSlot.Itemstack is not { Block: BlockCookedContainer cooked } potStack) return;
        int got = 0;
        // The contents first: a fire pit drops whatever is in a pot taken off it.
        foreach (var slot in pit.otherCookingSlots)
        {
            if (slot.Empty) continue;
            if (IsRenderedFat(slot.Itemstack)) got += slot.StackSize;
            AddToPack(colony, cook, slot.Itemstack, false);
            slot.Itemstack = null;
            slot.MarkDirty();
        }
        var clean = cooked.Attributes?["emptiedBlockCode"].AsString() is { } code ? sapi.World.GetBlock(new AssetLocation(code)) : null;
        AddToPack(colony, cook, clean != null ? new ItemStack(clean) : potStack, false);
        pit.inputSlot.Itemstack = null;
        pit.inputSlot.MarkDirty();
        pit.MarkDirty(true);
        Tally(cook, "fat rendered", got);
        Diary(cook, $"took {got}x rendered fat off the fire");
    }

    /// <summary>
    /// Seals each crock of meal the cook carries with one rendered fat from its pack, as a player does at the crafting
    /// grid. Returns how many were sealed.
    /// </summary>
    public int SealCrocks(Colony colony, CitizenRecord cook)
    {
        var items = PackItems(cook);
        int done = 0;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].StackSize != 1 || items[i].Block is not BlockCrock crock || !crock.IsFullAndUnsealed(items[i]) || IsRottenMeal(items[i])) continue;
            int fat = items.FindIndex(s => IsRenderedFat(s) && s.StackSize > 0);
            if (fat < 0) break;
            items[fat].StackSize--;
            items[i].Attributes.SetBool("sealed", true);
            done++;
        }
        if (done == 0) return 0;
        SavePack(colony, cook, items.Where(s => s.StackSize > 0).ToList());
        Tally(cook, "crocks sealed", done);
        Diary(cook, $"sealed {done} crock(s) with rendered fat");
        return done;
    }
}
