using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;

namespace CreateAColony.Colonies;

/// <summary>
/// Simple clothes for everyone (0.210.4, Aaron's winter design): the Primitive Craftsman makes the game's grass
/// clothes and the Tanner (the colony's leatherworker) raw hide and fur clothes, by themselves, for settlers who
/// wear nothing in that place or something less warm. One kind per place and hut: the one that takes the fewest
/// hides. The Tailor makes these too when its tab asks, and everything finer. Settlers put them on from the Warehouse.
/// </summary>
public partial class ColonyManager
{
    /// <summary>Hut type to (clothes place to the key of the kind made for it).</summary>
    readonly Dictionary<string, Dictionary<int, string>> simpleClothesPick = new();

    public bool MakesSimpleClothes(Building hut) => Config.SimpleClothesForAll && hut.Type is BuildingTypes.Craftsman or BuildingTypes.Tannery
        && Config.SimpleClothesForAll;

    /// <summary>True for a piece of clothing that keeps a body covered: not jewellery, not armor.</summary>
    bool IsPlainClothes(ItemStack stack) => WearableOf(stack) != null && !IsJewellery(stack) && !IsArmor(stack) && ClothesSlotOf(stack) >= 0;

    /// <summary>How many of this kind the hut should have made so nobody goes without (see the class summary); 0 for anything else.</summary>
    int SimpleClothesWant(Colony colony, Building hut, string key)
    {
        if (!MakesSimpleClothes(hut)) return 0;
        var kinds = HutRecipeKinds(colony, hut.Type);
        if (!simpleClothesPick.TryGetValue(hut.Type, out var pick))
        {
            pick = kinds.Where(k => IsPlainClothes(k.Sample) && k.Recipes.Count > 0)
                .GroupBy(k => ClothesSlotOf(k.Sample))
                .ToDictionary(g => g.Key, g => g.OrderBy(k => k.Recipes.Min(r => r.InputCount)).ThenByDescending(k => WarmthOf(k.Sample)).First().Key);
            simpleClothesPick[hut.Type] = pick;
        }
        var kind = kinds.FirstOrDefault(k => k.Key == key);
        if (kind == null || !IsPlainClothes(kind.Sample)) return 0;
        int slot = ClothesSlotOf(kind.Sample);
        if (!pick.TryGetValue(slot, out var picked) || picked != key) return 0;
        float warmth = WarmthOf(kind.Sample);
        int need = 0;
        foreach (var c in colony.Citizens)
        {
            if (!c.Alive || c.Visitor) continue;
            var worn = WornClothes(c);
            var have = slot < worn.Length ? worn[slot] : null;
            if (have == null || !IsJewellery(have) && WarmthOf(have) + 0.5f < warmth) need++;
        }
        if (need == 0) return 0;
        // Other clothes for that place already waiting in storage, as warm or warmer, cover part of it.
        bool Covers(ItemStack s) => s.Collectible.Code.ToString() != key && IsPlainClothes(s) && ClothesSlotOf(s) == slot && WarmthOf(s) >= warmth && !IsRagged(s);
        // 0.215.0 (bug 17): clothes waiting in a maker's hut (3 straw hats in the Craftsman's) count too.
        int waiting = CountItems(CommonStores(colony).Concat(MakerStores(colony, Covers)).Distinct(), Covers);
        return Math.Clamp(need - waiting, 0, Math.Max(0, Config.SimpleClothesMax));
    }
}
