using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CreateAColony.Colonies;

/// <summary>
/// Juice and cider at the Cook's Hut (0.213.11; Aaron, 2026-12-05: "the cook for now", "it stays there to ripen and
/// the cook can give it to people with low mood", "fruit should always be turned to juice", "cider and wine for now").
///
/// At a fruit press in or by the hut the cook presses fruit whose juice some drink recipe takes (the game's
/// juiceableProperties: litres per item, the juice, the pressed mash). The cook carries the juice itself, with no
/// bucket, to a barrel: a Food Shelves barrel rack with a barrel in it, or one of the game's barrels by the hut
/// (ColonyManager.Brewing.cs, which seals it so the game ferments it). The rack cannot seal or ferment, so the mod
/// ripens juice in it: CookRipenHours after the first juice went in, it turns into what the game's barrel recipe
/// makes of it (cider). A rack with no barrel gets one from the hut storage or the warehouse, else the cook asks.
/// The cook pours a cup for each settler whose happiness is under CookDrinkMoodBelow (thought "cookdrink").
/// </summary>
public partial class ColonyManager
{
    const string JuiceSinceAttr = "caJuiceSince";

    /// <summary>What pressing one kind of fruit gives.</summary>
    public sealed class JuiceKind
    {
        public float LitresPerItem;
        public ItemStack Liquid = null!;
        public ItemStack? Mash;
        public float DryRatio = 1f;
        /// <summary>What the dry mash turns into, per litre pressed (honeycomb: 5 beeswax), as the game's press does it (0.214.1).</summary>
        public ItemStack? Return;
        /// <summary>True when some drink recipe takes the juice; false for honeycomb pressed only for its wax.</summary>
        public bool Brew = true;
    }

    readonly Dictionary<string, JuiceKind?> juiceKinds = new();

    /// <summary>What pressing this gives, or null when it cannot be pressed or no drink is made from its juice.</summary>
    public JuiceKind? JuiceOf(ItemStack? stack)
    {
        if (stack?.Collectible?.Code is not { } code) return null;
        string key = code.ToString();
        if (juiceKinds.TryGetValue(key, out var known)) return known;
        JuiceKind? kind = null;
        try
        {
            if (stack.ItemAttributes?["juiceableProperties"] is { Exists: true } json
                && json.AsObject<JuiceableProperties>(null!, code.Domain) is { LitresPerItem: > 0 } props && props.LiquidStack != null
                && props.LiquidStack.Resolve(sapi.World, "createacolony juice", code, false) && props.LiquidStack.ResolvedItemstack is { } liquid)
            {
                ItemStack? mash = null, ret = null;
                if (props.PressedStack != null && props.PressedStack.Resolve(sapi.World, "createacolony mash", code, false)) mash = props.PressedStack.ResolvedItemstack;
                // 0.214.1: honeycomb leaves beeswax in the press, not mash (juiceableProperties returnStack).
                if (props.ReturnStack != null && props.ReturnStack.Resolve(sapi.World, "createacolony press return", code, false)) ret = props.ReturnStack.ResolvedItemstack;
                bool brew = IsBrewLiquid(liquid);
                if (brew || ret != null)
                    kind = new JuiceKind { LitresPerItem = props.LitresPerItem.Value, Liquid = liquid, Mash = mash, DryRatio = props.PressedDryRatio, Return = ret, Brew = brew };
            }
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[createacolony] could not read how {0} is pressed: {1}", key, e.Message);
        }
        return juiceKinds[key] = kind;
    }

    /// <summary>True for fruit the cook presses.</summary>
    public bool IsJuiceable(ItemStack? stack) => JuiceOf(stack) != null;

    /// <summary>True for juice (or another brew liquid) carried as it is, not in a jug or bucket.</summary>
    public bool IsLooseBrewLiquid(ItemStack? s) => s != null && s.Collectible is not BlockLiquidContainerBase && IsBrewLiquid(s);

    /// <summary>True for an empty barrel item, for a barrel rack.</summary>
    public static bool IsEmptyBarrel(ItemStack? s) => s?.Collectible is BlockBarrel barrel && barrel.GetContent(s) == null;

    /// <summary>Block entities of a kind inside the hut's building or by its hut block.</summary>
    public List<T> InOrByHut<T>(Building hut, System.Func<T, bool>? match = null) where T : BlockEntity
    {
        var (min, max) = BuildingBox(hut);
        return FindBlockEntities<T>(new Cuboidi(min.X, min.Y, min.Z, max.X, max.Y, max.Z))
            .Concat(AllNear<T>(hut.HutPos, Math.Max(1, Config.CookBrewRadius)))
            .Where(b => match == null || match(b))
            .GroupBy(b => b.Pos).Select(g => g.First())
            .OrderBy(b => b.Pos.DistanceSqTo(hut.HutPos.X, hut.HutPos.Y, hut.HutPos.Z)).ToList();
    }

    /// <summary>The fruit press of a Cook's Hut, or null.</summary>
    public BlockEntityFruitPress? FruitPressOf(Building hut) => InOrByHut<BlockEntityFruitPress>(hut).FirstOrDefault();

    /// <summary>True for a Food Shelves barrel rack (slot 0 a barrel, slot 1 its liquid).</summary>
    public static bool IsBarrelRack(BlockEntity be) => be is BlockEntityContainer c && be.GetType().Name == "BEBarrelRack" && c.Inventory.Count >= 2;

    /// <summary>The barrel racks of a Cook's Hut.</summary>
    public List<BlockEntityContainer> BarrelRacks(Building hut) => InOrByHut<BlockEntityContainer>(hut, IsBarrelRack);

    float RackLitres(BlockEntityContainer rack) => rack.Inventory[1].Itemstack is { } l ? l.StackSize / ItemsPerLitre(l) : 0;

    /// <summary>Litres of this liquid a rack takes now: it has a barrel, and is empty or holds the same juice put in less than CookRackTopUpHours ago.</summary>
    public float RackRoom(BlockEntityContainer rack, ItemStack liquid)
    {
        if (rack.Inventory[0].Empty) return 0;
        var held = rack.Inventory[1].Itemstack;
        if (held == null) return Config.BarrelRackLitres;
        if (held.Collectible.Code.ToString() != liquid.Collectible.Code.ToString()) return 0;
        double since = held.Attributes.GetDouble(JuiceSinceAttr, -1);
        if (since >= 0 && sapi.World.Calendar.TotalHours - since > Config.CookRackTopUpHours) return 0;
        return Math.Max(0, Config.BarrelRackLitres - RackLitres(rack));
    }

    /// <summary>The game's barrels by the hut the cook may brew in (none while config CookBrews is off).</summary>
    public List<BlockEntityBarrel> JuiceBarrels(Colony colony, Building hut) => CookBrews(colony) ? BrewBarrels(hut) : new List<BlockEntityBarrel>();

    /// <summary>Litres of this juice the hut's racks and barrels take now.</summary>
    public float JuiceRoom(Colony colony, Building hut, ItemStack liquid)
    {
        float room = BarrelRacks(hut).Sum(r => RackRoom(r, liquid));
        string code = liquid.Collectible.Code.ToString();
        foreach (var b in JuiceBarrels(colony, hut))
        {
            if (b.Inventory[1].Empty && b.Inventory[0].Empty) room += b.CapacityLitres;
            else if (b.Inventory[1].Itemstack?.Collectible.Code.ToString() == code) room += Math.Max(0, b.CapacityLitres - BarrelLitres(b));
        }
        return room;
    }

    /// <summary>True when the colony has food enough to spare fruit for pressing (config CookPressMinFoodDays).</summary>
    public bool MayPressFruit(Colony colony) => Config.CookPressMinFoodDays <= 0 || FoodDays(colony) >= Config.CookPressMinFoodDays;

    /// <summary>
    /// At the fruit press: the fruit the cook carries becomes juice (as much as the racks and barrels take) and pressed
    /// mash, both in its pack. Returns the litres pressed.
    /// </summary>
    public float PressFruit(Colony colony, CitizenRecord cook, Building hut, BlockPos press)
    {
        var items = PackItems(cook);
        float total = 0;
        // 0.214.2 (review W5): juice pressed for one fruit fills the empty racks and barrels the next fruit would count as room too.
        float brewPressed = 0;
        foreach (var fruit in items.ToList())
        {
            if (JuiceOf(fruit) is not { } kind) continue;
            string juiceCode = kind.Liquid.Collectible.Code.ToString();
            var carried = items.FirstOrDefault(s => s.Collectible is not BlockLiquidContainerBase && s.Collectible.Code.ToString() == juiceCode);
            // Racks and barrels (brew juice only), less what it already carries loose, plus buckets it carries (0.214.1).
            float bucketRoom = items.Sum(s => BucketRoom(s, kind.Liquid));
            float room = (kind.Brew ? Math.Max(0, JuiceRoom(colony, hut, kind.Liquid) - (carried == null ? 0 : carried.StackSize / ItemsPerLitre(carried)) - brewPressed) : 0) + bucketRoom;
            int count = Math.Min(fruit.StackSize, (int)((room + 0.001f) / kind.LitresPerItem));
            // Comb pressed only for its wax: no more than the colony is short of (25 at a time, as Aaron does it).
            if (!kind.Brew && kind.Return != null)
            {
                float waxPerItem = Math.Max(0.01f, kind.Return.StackSize * kind.LitresPerItem);
                count = Math.Min(count, Math.Min(Math.Max(1, Config.CookWaxPressBatch), (int)Math.Ceiling(BeeswaxWanted(colony) / waxPerItem)));
            }
            if (count <= 0) continue;
            float litres = count * kind.LitresPerItem;
            int portions = Math.Max(1, (int)Math.Round(litres * ItemsPerLitre(kind.Liquid)));
            fruit.StackSize -= count;
            if (kind.Brew) brewPressed += litres;
            // Into the buckets it carries first, the rest loose for the racks and barrels.
            portions -= PourIntoBuckets(items, kind.Liquid, portions);
            if (portions > 0 && carried != null) carried.StackSize += portions;
            else if (portions > 0)
            {
                var juice = kind.Liquid.Clone();
                juice.StackSize = portions;
                items.Add(juice);
            }
            // What the game's press leaves: beeswax for honeycomb (returnStack x litres), else the pressed mash.
            if (kind.Return != null)
            {
                int ret = (int)(kind.Return.StackSize * Math.Round(litres, 2, MidpointRounding.AwayFromZero));
                if (ret > 0)
                {
                    var wax = kind.Return.Clone();
                    wax.StackSize = ret;
                    items.Add(wax);
                    if (IsBeeswax(wax)) AddStat(hut, "beeswax", ret);
                    beeswaxWants.Remove(colony.ColonyId);
                    sapi.Logger.Notification("[createacolony] [wax] {0} pressed {1} honeycomb at {2}: {3} beeswax, {4:0.#} L honey", cook.Name, count, press, ret, litres);
                }
                total += litres;
                continue;
            }
            int dry = (int)Math.Round(litres * kind.DryRatio);
            if (kind.Mash != null && dry > 0)
            {
                var mash = kind.Mash.Clone();
                mash.StackSize = dry;
                mash.Attributes?.RemoveAttribute("juiceableLitresLeft");
                items.Add(mash);
            }
            total += litres;
        }
        if (total <= 0) return 0;
        SavePack(colony, cook, items);
        sapi.World.PlaySoundAt(new AssetLocation("sounds/player/wetclothsqueeze"), press.X + 0.5, press.Y + 0.5, press.Z + 0.5, null);
        AddStat(hut, "pressed", Math.Max(1, (int)Math.Round(total)));
        return total;
    }

    /// <summary>
    /// At a barrel rack: sets a barrel the cook carries into an empty rack and pours in the juice it carries.
    /// Returns true when it did anything.
    /// </summary>
    public bool TendRack(Colony colony, CitizenRecord cook, Building hut, BlockEntityContainer rack)
    {
        if (!IsBarrelRack(rack)) return false;
        bool did = false;
        var items = PackItems(cook);
        if (rack.Inventory[0].Empty && items.FirstOrDefault(IsEmptyBarrel) is { } barrel)
        {
            var one = barrel.Clone();
            one.StackSize = 1;
            rack.Inventory[0].Itemstack = one;
            rack.Inventory[0].MarkDirty();
            barrel.StackSize--;
            did = true;
        }
        var slot = rack.Inventory[1];
        foreach (var juice in items.Where(IsLooseBrewLiquid).ToList())
        {
            int take = Math.Min(juice.StackSize, (int)(RackRoom(rack, juice) * ItemsPerLitre(juice)));
            if (take <= 0) continue;
            if (slot.Empty)
            {
                var part = juice.Clone();
                part.StackSize = take;
                part.Attributes.SetDouble(JuiceSinceAttr, sapi.World.Calendar.TotalHours);
                slot.Itemstack = part;
            }
            else slot.Itemstack.StackSize += take;
            juice.StackSize -= take;
            slot.MarkDirty();
            did = true;
            sapi.World.PlaySoundAt(new AssetLocation("sounds/block/water"), rack.Pos.X + 0.5, rack.Pos.Y + 0.5, rack.Pos.Z + 0.5, null);
        }
        if (!did) return false;
        SavePack(colony, cook, items);
        rack.MarkDirty(true);
        return true;
    }

    readonly Dictionary<string, long> ciderCheckedMs = new();

    /// <summary>
    /// Once a minute: juice in the barrel racks of the Cook's Huts that has stood CookRipenHours turns into the drink
    /// the game's barrel recipe makes of it. Juice with no time on it (put in by a player) starts its time now.
    /// </summary>
    void TickCider(Colony colony)
    {
        if (!Config.CookPresses) return;
        long nowMs = sapi.World.ElapsedMilliseconds;
        if (ciderCheckedMs.TryGetValue(colony.ColonyId, out long last) && nowMs - last < 60_000) return;
        ciderCheckedMs[colony.ColonyId] = nowMs;
        double now = sapi.World.Calendar.TotalHours;
        foreach (var hut in colony.Buildings.Where(b => b.Type == BuildingTypes.Cook && b.Level >= 1 && !b.Removing))
        {
            foreach (var rack in BarrelRacks(hut))
            {
                var slot = rack.Inventory[1];
                if (slot.Itemstack is not { } juice || IsDrink(juice)) continue;
                var brew = BrewRecipes().FirstOrDefault(b => b.Solid == null && b.Liquid.SatisfiesAsIngredient(juice, false));
                if (brew?.Recipe.Output?.ResolvedItemstack is not { } output) continue;
                double since = juice.Attributes.GetDouble(JuiceSinceAttr, -1);
                if (since < 0)
                {
                    juice.Attributes.SetDouble(JuiceSinceAttr, now);
                    slot.MarkDirty();
                    continue;
                }
                if (now - since < Config.CookRipenHours) continue;
                float litres = juice.StackSize / ItemsPerLitre(juice);
                float ratio = brew.Recipe.Output.Litres > 0 && brew.Liquid.Litres > 0 ? brew.Recipe.Output.Litres / brew.Liquid.Litres : 1f;
                var drink = output.Clone();
                drink.StackSize = Math.Max(1, (int)Math.Round(litres * ratio * ItemsPerLitre(drink)));
                slot.Itemstack = drink;
                slot.MarkDirty();
                rack.MarkDirty(true);
                AddStat(hut, "brews");
                Mod.Logger.Notification("[createacolony] [cider] " + $"Cook's Hut {hut.BuildingId}: {litres:0.#} L of {juice.Collectible.Code.Path} in the barrel rack ripened into {drink.Collectible.Code.Path}.");
            }
        }
    }

    /// <summary>Settlers the cook pours a cup for: happiness under CookDrinkMoodBelow, awake, and no cup still felt.</summary>
    public List<CitizenRecord> SettlersWantingDrink(Colony colony)
    {
        if (!Config.CookPresses || Config.CookDrinkMoodBelow <= 0) return new List<CitizenRecord>();
        double now = sapi.World.Calendar.TotalDays;
        return colony.Citizens.Where(c => HasMood(c) && !c.IsDowned && HappinessOf(c) < Config.CookDrinkMoodBelow
            && !c.Thoughts.Any(t => t.Code == "cookdrink" && t.UntilTotalDays > now)).ToList();
    }

    ItemSlot? DrinkSlot(BlockEntity be) => be switch
    {
        BlockEntityBarrel { Sealed: false } barrel => barrel.Inventory[1],
        BlockEntityContainer rack when IsBarrelRack(rack) => rack.Inventory[1],
        _ => null,
    };

    /// <summary>A barrel rack or open barrel of the Cook's Hut holding at least one cup of a finished drink, or null.</summary>
    public BlockEntity? DrinkSource(Building hut, System.Func<BlockPos, bool> skip)
    {
        int cup = Math.Max(1, (int)Math.Round(Config.DrinkLitres * 100));
        // 0.214.2 (review W6, Aaron: yes): only the hut's own barrels, inside its design, never a player's barrel nearby.
        return BarrelRacks(hut).Cast<BlockEntity>().Concat(InOrByHut<BlockEntityBarrel>(hut).Where(b => InDesign(hut, b.Pos)))
            .FirstOrDefault(b => !skip(b.Pos) && DrinkSlot(b)?.Itemstack is { } l && IsDrink(l) && l.StackSize >= cup);
    }

    /// <summary>At the drink barrel: a cup (config DrinkLitres) for each settler who wants one. Returns how many were poured.</summary>
    public int PourDrinks(Colony colony, CitizenRecord cook, Building hut, BlockEntity source)
    {
        if (DrinkSlot(source) is not { Itemstack: { } drink } slot || !IsDrink(drink)) return 0;
        int cup = Math.Max(1, (int)Math.Round(Config.DrinkLitres * ItemsPerLitre(drink)));
        int poured = 0;
        var names = new List<string>();
        foreach (var settler in SettlersWantingDrink(colony))
        {
            if (drink.StackSize < cup) break;
            drink.StackSize -= cup;
            AddThought(settler, "cookdrink");
            names.Add(settler.Name);
            poured++;
        }
        if (poured == 0) return 0;
        if (drink.StackSize <= 0) slot.Itemstack = null;
        slot.MarkDirty();
        source.MarkDirty(true);
        AddStat(hut, "drinks", poured);
        MarkDirty(colony);
        Mod.Logger.Notification("[createacolony] [cider] " + $"Cook's Hut {hut.BuildingId}: {cook.Name} poured a cup of {drink.Collectible.Code.Path} for {string.Join(", ", names)} (low mood).");
        return poured;
    }
}
