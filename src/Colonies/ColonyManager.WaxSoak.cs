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
/// Beeswax soaks at the Tannery (0.214.0, Aaron: "the Tanner soaks the sides"). Some barrel recipes take two solids and
/// no liquid: From Golden Combs soaks 4 planks with 1 beeswax for 48 hours into 4 Langstroth sides, linen into waxed
/// linen (for frame liners) and flax twine into waxed twine. The game's barrel only takes a liquid in its second slot,
/// so a player cannot load these either; the tanner does them by hand: it puts the planks (or linen) and the wax in an
/// empty barrel near the Tannery, and takes out what they became once the hours have passed. It only soaks what some hut
/// has asked for (the Sawmill for sides, the Apiary for waxed linen), read from the colony's requests.
/// </summary>
public partial class ColonyManager
{
    /// <summary>A barrel recipe of beeswax and one other solid.</summary>
    public sealed class WaxRecipe
    {
        public required BarrelRecipeIngredient Wax;
        public required BarrelRecipeIngredient Other;
        public required ItemStack Output;
        public double Hours;
        public int WaxQ => Math.Max(1, Wax.Quantity);
        public int OtherQ => Math.Max(1, Other.Quantity);
        public bool IsOther(ItemStack s) => Other.SatisfiesAsIngredient(s, false);
        public bool Makes(ItemStack s) => s.Collectible.Code.Equals(Output.Collectible.Code);
    }

    List<WaxRecipe>? waxRecipes;

    /// <summary>The game's (and other mods') barrel recipes of beeswax and one other solid, worked out once.</summary>
    public List<WaxRecipe> WaxRecipes()
    {
        if (waxRecipes != null) return waxRecipes;
        var list = new List<WaxRecipe>();
        foreach (var r in sapi.GetBarrelRecipes())
        {
            if (r.Ingredients is not { Length: 2 } ings || r.Output?.ResolvedItemStack is not { } output) continue;
            if (ings.Any(IsLiquidIngredient)) continue;
            var wax = ings.FirstOrDefault(i => i.Code?.ToString() == "game:beeswax");
            var other = ings.FirstOrDefault(i => i != wax);
            if (wax == null || other == null || other.Code?.Path.Contains('*') == true) continue;
            list.Add(new WaxRecipe { Wax = wax, Other = other, Output = output.Clone(), Hours = Math.Max(0, r.SealHours) });
        }
        return waxRecipes = list;
    }

    /// <summary>True for something that comes out of a beeswax soak (Langstroth sides, waxed linen, waxed twine).</summary>
    public bool IsWaxSoakOutput(ItemStack s) => WaxRecipes().Any(r => r.Makes(s));

    /// <summary>True for planks, linen or twine a beeswax soak some hut is waiting for takes, or the wax itself.</summary>
    public bool IsWaxSoakInput(Colony colony, ItemStack s) => IsBeeswax(s) || WaxWants(colony).Any(w => w.Recipe.IsOther(s));

    readonly Dictionary<string, (long At, List<(WaxRecipe Recipe, int Short)> Wants)> waxWants = new();

    /// <summary>
    /// The beeswax soaks the colony is waiting for: open requests for a soak's output, less what the warehouse has and
    /// what is already soaking. Worked out at most every few seconds.
    /// </summary>
    public List<(WaxRecipe Recipe, int Short)> WaxWants(Colony colony)
    {
        long now = sapi.World.ElapsedMilliseconds;
        if (waxWants.TryGetValue(colony.ColonyId, out var known) && now - known.At < 5000) return known.Wants;
        var wants = new List<(WaxRecipe, int)>();
        var recipes = WaxRecipes();
        if (Config.TannerWaxSoaks && recipes.Count > 0)
        {
            var warehouse = WarehouseContainers(colony).ToList();
            var soaking = colony.Buildings.SelectMany(b => b.WaxSoaks).ToList();
            foreach (var group in colony.Requests.Where(r => r.Remaining > 0).GroupBy(r => r.ItemCode))
            {
                var match = Matcher(group.Key);
                var recipe = recipes.FirstOrDefault(r => match(r.Output));
                if (recipe == null) continue;
                int asked = group.Sum(r => r.Remaining);
                int have = CountItems(warehouse, recipe.Makes) + soaking.Where(s => s.Output == recipe.Output.Collectible.Code.ToString()).Sum(s => s.Count);
                if (asked - have > 0) wants.Add((recipe, asked - have));
            }
        }
        waxWants[colony.ColonyId] = (now, wants);
        return wants;
    }

    /// <summary>True while some hut waits for a beeswax soak: the Cook then leaves the wax for the hives (Aaron: hives first, then candles).</summary>
    public bool BeeswaxForHives(Colony colony) => WaxWants(colony).Count > 0;

    /// <summary>An empty barrel near the Tannery that no soak or tanning step is using, nearest the tanner first.</summary>
    public BlockEntityBarrel? FreeWaxBarrel(Building hut, Vec3d near, System.Func<BlockPos, bool> skip) =>
        AllNear<BlockEntityBarrel>(hut.HutPos, Math.Max(1, Config.TannerBarrelRadius))
            .Where(b => !b.Sealed && b.Inventory[0].Empty && b.Inventory[1].Empty && !hut.WaxSoaks.Any(s => s.Pos.Equals(b.Pos)) && !skip(b.Pos))
            .OrderBy(b => b.Pos.DistanceSqTo(near.X, near.Y, near.Z)).FirstOrDefault();

    /// <summary>
    /// How many batches of a soak the tanner can start now from what it carries (0 when none), up to what is asked
    /// for and what one barrel holds (one stack of the other solid).
    /// </summary>
    public int WaxUnits(CitizenRecord citizen, WaxRecipe recipe, int shortBy)
    {
        int wax = PackCount(citizen, IsBeeswax) / recipe.WaxQ;
        var other = PackItems(citizen).FirstOrDefault(recipe.IsOther);
        if (other == null) return 0;
        int others = PackCount(citizen, recipe.IsOther) / recipe.OtherQ;
        int byStack = Math.Max(1, other.Collectible.MaxStackSize / recipe.OtherQ);
        int wanted = Math.Max(1, (int)Math.Ceiling(shortBy / (double)Math.Max(1, recipe.Output.StackSize)));
        return Math.Min(Math.Min(wax, others), Math.Min(byStack, wanted));
    }

    /// <summary>Puts the other solid in the barrel, uses up the wax and notes when the soak is done. False when it cannot.</summary>
    public bool StartWaxSoak(Colony colony, CitizenRecord citizen, Building hut, BlockEntityBarrel barrel, WaxRecipe recipe, int shortBy)
    {
        if (!barrel.Inventory[0].Empty || !barrel.Inventory[1].Empty || barrel.Sealed) return false;
        int units = WaxUnits(citizen, recipe, shortBy);
        if (units <= 0) return false;
        var other = TakeFromPack(colony, citizen, recipe.IsOther, units * recipe.OtherQ);
        if (other == null) return false;
        units = other.StackSize / recipe.OtherQ;
        if (units <= 0 || TakeFromPack(colony, citizen, IsBeeswax, units * recipe.WaxQ) is not { } wax)
        {
            AddToPack(colony, citizen, other);
            return false;
        }
        if (wax.StackSize < units * recipe.WaxQ)
        {
            // Less wax than it thought: put back what the wax does not cover.
            int fit = wax.StackSize / recipe.WaxQ;
            var back = other.Clone();
            back.StackSize = other.StackSize - fit * recipe.OtherQ;
            other.StackSize = fit * recipe.OtherQ;
            if (back.StackSize > 0) AddToPack(colony, citizen, back);
            units = fit;
            if (units <= 0)
            {
                AddToPack(colony, citizen, other);
                AddToPack(colony, citizen, wax);
                return false;
            }
        }
        barrel.Inventory[0].Itemstack = other;
        barrel.Inventory[0].MarkDirty();
        barrel.MarkDirty(true);
        double now = sapi.World.Calendar.TotalHours;
        hut.WaxSoaks.Add(new WaxSoak
        {
            Pos = barrel.Pos.Copy(), Input = other.Collectible.Code.ToString(), Output = recipe.Output.Collectible.Code.ToString(),
            Count = units * Math.Max(1, recipe.Output.StackSize), ReadyHours = now + recipe.Hours, InputCount = other.StackSize
        });
        waxWants.Remove(colony.ColonyId);
        AddStat(hut, "barrel");
        Diary(citizen, $"put {other.StackSize}x {other.Collectible.Code.Path} in a barrel with {wax.StackSize} beeswax ({recipe.Hours:0} h)");
        sapi.Logger.Notification("[createacolony] [wax] {0} soaks {1}x {2} with beeswax at {3}, ready in {4:0} h", citizen.Name, other.StackSize, other.Collectible.Code, barrel.Pos, recipe.Hours);
        sapi.World.PlaySoundAt(new AssetLocation("sounds/block/barrel"), barrel.Pos.X + 0.5, barrel.Pos.Y + 0.5, barrel.Pos.Z + 0.5, null);
        MarkDirty(colony);
        return true;
    }

    /// <summary>
    /// The first soak that is done, after forgetting soaks whose barrel was emptied or taken away (by a player).
    /// </summary>
    public WaxSoak? WaxSoakDone(Colony colony, Building hut)
    {
        if (hut.WaxSoaks.Count == 0) return null;
        var ba = sapi.World.BlockAccessor;
        int before = hut.WaxSoaks.Count;
        hut.WaxSoaks.RemoveAll(s => ba.GetBlockEntity(s.Pos) is not BlockEntityBarrel b || b.Inventory[0].Itemstack is not { } inside
            || inside.Collectible.Code.ToString() != s.Input && inside.Collectible.Code.ToString() != s.Output);
        if (hut.WaxSoaks.Count != before) MarkDirty(colony);
        double now = sapi.World.Calendar.TotalHours;
        return hut.WaxSoaks.FirstOrDefault(s => s.ReadyHours <= now);
    }

    /// <summary>Takes a finished soak out of its barrel into the tanner's inventory. What does not fit stays in the barrel for later.</summary>
    public void FinishWaxSoak(Colony colony, CitizenRecord citizen, Building hut, WaxSoak soak)
    {
        if (sapi.World.BlockAccessor.GetBlockEntity(soak.Pos) is not BlockEntityBarrel barrel) return;
        var slot = barrel.Inventory[0];
        if (slot.Itemstack?.Collectible.Code.ToString() == soak.Input)
        {
            // The soak is done: what went in becomes what comes out.
            var made = sapi.World.GetItem(new AssetLocation(soak.Output)) as CollectibleObject ?? sapi.World.GetBlock(new AssetLocation(soak.Output));
            if (made == null)
            {
                hut.WaxSoaks.Remove(soak);
                return;
            }
            // 0.214.2 (review W8): some taken out by hand while it soaked means less comes out.
            int count = soak.InputCount > 0 ? Math.Min(soak.Count, soak.Count * slot.StackSize / soak.InputCount) : soak.Count;
            if (count <= 0)
            {
                hut.WaxSoaks.Remove(soak);
                return;
            }
            slot.Itemstack = new ItemStack(made, count);
        }
        if (slot.Itemstack == null)
        {
            hut.WaxSoaks.Remove(soak);
            return;
        }
        var stack = slot.Itemstack;
        int n = AddToPack(colony, citizen, stack, false);
        slot.Itemstack = stack.StackSize > 0 ? stack : null;
        slot.MarkDirty();
        barrel.MarkDirty(true);
        if (slot.Itemstack == null) hut.WaxSoaks.Remove(soak);
        if (n > 0)
        {
            AddStat(hut, "waxed", n);
            Diary(citizen, $"took {n}x {soak.Output} out of a barrel");
            sapi.Logger.Notification("[createacolony] [wax] {0} took {1}x {2} out of the barrel at {3}", citizen.Name, n, soak.Output, soak.Pos);
        }
        waxWants.Remove(colony.ColonyId);
        MarkDirty(colony);
    }

    /// <summary>Asks couriers for the beeswax and the planks or linen of the soaks the colony waits for, when the Tannery has none.</summary>
    public void RequestWaxSupplies(Colony colony, Building hut, IEnumerable<BlockEntityContainer> storage, CitizenRecord citizen)
    {
        var wants = WaxWants(colony);
        if (wants.Count == 0) return;
        var stores = storage.ToList();
        int waxNeed = 0;
        foreach (var (recipe, shortBy) in wants)
        {
            int units = Math.Max(1, (int)Math.Ceiling(shortBy / (double)Math.Max(1, recipe.Output.StackSize)));
            waxNeed += units * recipe.WaxQ;
            int otherNeed = units * recipe.OtherQ - PackCount(citizen, recipe.IsOther) - CountItems(stores, recipe.IsOther);
            if (otherNeed <= 0) continue;
            string? code = CodeInWarehouse(colony, recipe.IsOther) ?? recipe.Other.Code?.ToString();
            if (code != null) EnsureCraftRequest(colony, hut, code, otherNeed);
        }
        if (PackCount(citizen, IsBeeswax) + CountItems(stores, IsBeeswax) < waxNeed) EnsureCraftRequest(colony, hut, "game:beeswax", waxNeed);
    }

    /// <summary>The Tannery window line for its soaks: how many barrels are soaking and the next one done.</summary>
    public string? WaxSoakInfo(Building hut)
    {
        if (hut.WaxSoaks.Count == 0) return null;
        double now = sapi.World.Calendar.TotalHours;
        double next = Math.Max(0, hut.WaxSoaks.Min(s => s.ReadyHours) - now);
        return Lang.Get("createacolony:tanner-wax-soaks", hut.WaxSoaks.Count, Math.Ceiling(next));
    }
}
