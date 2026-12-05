using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CreateAColony.Colonies;

/// <summary>
/// Making beeswax (0.214.1; Aaron, 2026-12-05 07:46: "press if there is one", else the Beekeeper squeezes into a bucket).
///
/// The game gives beeswax two ways, both read from the honeycomb's own json: squeezed by hand into a bucket (1 comb =
/// 1 beeswax and 0.2 L honey, 2 seconds each, the "squeezehoneycomb" animation), or pressed in a fruit press (5 beeswax
/// for every litre pressed, so 25 comb = 25 beeswax and 5 L honey). While the colony is short of beeswax (open requests
/// for it, the Tanner's soaks among them, plus BeeswaxKeep for candles, less what the warehouse, Apiaries and kitchens
/// hold), the Cook presses honeycomb at the kitchen's fruit press, or, where no Cook's Hut has a press, the Beekeeper
/// squeezes it into a bucket it carries. The honey goes into the bucket (or the kitchen's racks and barrels).
/// </summary>
public partial class ColonyManager
{
    /// <summary>True for the game's honeycomb.</summary>
    public static bool IsHoneycomb(ItemStack s) => s.Collectible.Code.Domain == "game" && s.Collectible.Code.Path == "honeycomb";

    /// <summary>Litres of this liquid one bucket takes: empty, or holding the same liquid. 0 for anything else, or a stack of buckets.</summary>
    public static float BucketRoom(ItemStack? s, ItemStack liquid)
    {
        if (!IsBucket(s) || s!.StackSize != 1) return 0;
        var box = (BlockLiquidContainerBase)s.Collectible;
        var content = box.GetContent(s);
        if (content != null && !content.Collectible.Code.Equals(liquid.Collectible.Code)) return 0;
        return Math.Max(0, box.CapacityLitres - box.GetCurrentLitres(s));
    }

    /// <summary>Pours liquid into the buckets in the list, as far as they take it. Returns the portions poured.</summary>
    public int PourIntoBuckets(List<ItemStack> items, ItemStack liquid, int portions)
    {
        int poured = 0;
        foreach (var bucket in items.Where(s => BucketRoom(s, liquid) > 0.001f).ToList())
        {
            if (portions - poured <= 0) break;
            var pour = liquid.Clone();
            pour.StackSize = portions - poured;
            poured += ((BlockLiquidContainerBase)bucket.Collectible).TryPutLiquid(bucket, pour, pour.StackSize / ItemsPerLitre(pour));
        }
        return poured;
    }

    readonly Dictionary<string, (long At, int Want)> beeswaxWants = new();

    /// <summary>
    /// Beeswax the colony is short of: open requests for it plus BeeswaxKeep, less what the warehouse, the Apiaries and
    /// the kitchens hold. 0 when it has enough or BeeswaxMaking is off. Worked out at most every few seconds.
    /// </summary>
    public int BeeswaxWanted(Colony colony)
    {
        if (!Config.BeeswaxMaking) return 0;
        long now = sapi.World.ElapsedMilliseconds;
        if (beeswaxWants.TryGetValue(colony.ColonyId, out var known) && now - known.At < 5000) return known.Want;
        int asked = colony.Requests.Where(r => r.Remaining > 0 && Matcher(r.ItemCode) is { } match && BeeswaxSample() is { } wax && match(wax)).Sum(r => r.Remaining);
        var stores = WarehouseContainers(colony)
            .Concat(colony.Buildings.Where(b => b.Type is BuildingTypes.Apiary or BuildingTypes.Cook).SelectMany(b => HutStorage(colony, b)))
            .GroupBy(c => c.Pos).Select(g => g.First());
        int want = Math.Max(0, asked + Math.Max(0, Config.BeeswaxKeep) - CountItems(stores, IsBeeswax));
        beeswaxWants[colony.ColonyId] = (now, want);
        return want;
    }

    ItemStack? beeswaxSample;
    ItemStack? BeeswaxSample() => beeswaxSample ??= sapi.World.GetItem(new AssetLocation("game", "beeswax")) is { } item ? new ItemStack(item) : null;

    /// <summary>True when a Cook's Hut with a fruit press makes the wax, so the Beekeeper leaves it (Aaron: press if there is one).</summary>
    public bool WaxByPress(Colony colony) => Config.CookPresses && colony.Buildings.Any(b => b.Type == BuildingTypes.Cook && Staffable(b)
        && colony.Citizens.Any(c => c.Alive && c.WorkplacePos != null && c.WorkplacePos.Equals(b.HutPos)) && FruitPressOf(b) != null);

    /// <summary>A chest with honeycomb for wax: the hut's own storage first, then the Apiaries, then the warehouse.</summary>
    public BlockEntityContainer? HoneycombChest(Colony colony, Building hut, System.Func<BlockPos, bool> skip) =>
        HutStorage(colony, hut)
            .Concat(colony.Buildings.Where(b => b.Type == BuildingTypes.Apiary && b != hut).SelectMany(b => HutStorage(colony, b)))
            .Concat(WarehouseContainers(colony))
            .FirstOrDefault(c => !skip(c.Pos) && c.Inventory.Any(s => !s.Empty && IsHoneycomb(s.Itemstack)));

    /// <summary>A chest with a bucket that takes some of this liquid (empty, or part full of it): the hut's own storage first, then the warehouse.</summary>
    public BlockEntityContainer? BucketChest(Colony colony, Building hut, ItemStack liquid, System.Func<BlockPos, bool> skip) =>
        HutStorage(colony, hut).Concat(WarehouseContainers(colony))
            .FirstOrDefault(c => !skip(c.Pos) && c.Inventory.Any(s => !s.Empty && BucketRoom(s.Itemstack, liquid) >= 0.2f));

    ItemStack? honeyLiquid;
    /// <summary>The game's honey, as a liquid portion.</summary>
    public ItemStack? HoneyLiquid() => honeyLiquid ??= sapi.World.GetItem(new AssetLocation("game", "honeyportion")) is { } item ? new ItemStack(item) : null;

    /// <summary>What pressing honeycomb gives (honey, and beeswax left in the press), or null when the game has no such press rule.</summary>
    public JuiceKind? HoneycombKind() => sapi.World.GetItem(new AssetLocation("game", "honeycomb")) is { } comb ? JuiceOf(new ItemStack(comb)) : null;

    /// <summary>The game's squeezing rules for honeycomb (litres, liquid, what is left in hand, seconds), or null.</summary>
    public CollectibleBehaviorSqueezable? SqueezeOf(ItemStack comb) =>
        comb.Collectible.CollectibleBehaviors?.OfType<CollectibleBehaviorSqueezable>().FirstOrDefault();

    /// <summary>Seconds one squeeze takes, as for the player.</summary>
    public float SqueezeSeconds(ItemStack? comb) => comb != null && SqueezeOf(comb) is { } sq && sq.SqueezeTime > 0 ? sq.SqueezeTime : 2f;

    /// <summary>
    /// Squeezes one honeycomb the settler carries into a bucket it carries, as a player does: the honey goes into the
    /// bucket, the comb becomes beeswax in its pack. False when it has no comb, no bucket with room, or the game has no
    /// squeezing for it.
    /// </summary>
    public bool SqueezeHoneycomb(Colony colony, CitizenRecord citizen, Building hut, BlockPos at)
    {
        var items = PackItems(citizen);
        var comb = items.FirstOrDefault(IsHoneycomb);
        if (comb == null || SqueezeOf(comb) is not { SqueezedLiquid: { } liquidItem } sq) return false;
        var liquid = new ItemStack(liquidItem);
        float litres = sq.SqueezedLitres > 0 ? sq.SqueezedLitres : 0.2f;
        var bucket = items.FirstOrDefault(s => BucketRoom(s, liquid) >= litres - 0.001f);
        if (bucket == null) return false;
        liquid.StackSize = Math.Max(1, (int)Math.Round(litres * ItemsPerLitre(liquid)));
        if (((BlockLiquidContainerBase)bucket.Collectible).TryPutLiquid(bucket, liquid, litres) <= 0) return false;
        comb.StackSize--;
        if (comb.StackSize <= 0) items.Remove(comb);
        int wax = 0;
        foreach (var ret in sq.ReturnStacks ?? Array.Empty<JsonItemStack>())
        {
            if (ret?.ResolvedItemstack == null && ret?.Resolve(sapi.World, "createacolony squeeze", comb.Collectible.Code, false) != true) continue;
            var got = ret.ResolvedItemstack!.Clone();
            if (IsBeeswax(got)) wax += got.StackSize;
            items.Add(got);
        }
        SavePack(colony, citizen, items);
        sapi.World.PlaySoundAt(sq.SqueezingSound ?? new AssetLocation("game:sounds/player/squeezehoneycomb"), at.X + 0.5, at.Y + 0.5, at.Z + 0.5, null);
        AddStat(hut, "beeswax", Math.Max(1, wax));
        beeswaxWants.Remove(colony.ColonyId);
        sapi.Logger.Notification("[createacolony] [wax] {0} squeezed a honeycomb at {1}: {2} beeswax, {3:0.#} L honey into a bucket", citizen.Name, hut.HutPos, wax, litres);
        return true;
    }
}
