using System.Linq;
using Vintagestory.API.Common;

namespace CreateAColony.Colonies;

/// <summary>
/// Tongs (0.213.28, Aaron: "the blacksmith and smelter should also use tongs since the player does too"). A Blacksmith
/// and a Smelter each carry a pair, show it in the off hand, and wear one use off it each time hot ingots come out of
/// the forge or a crucible is poured. Without tongs they do no hot metal work (Aaron's pick); the Craftsman makes
/// wooden tongs (the game's recipe: 6 sticks and a rope, 35 uses) when one is asked for. Config SmithsNeedTongs.
/// </summary>
public partial class ColonyManager
{
    /// <summary>Wooden tongs (game:tongs) or metal ones (game:tongsmetal-*).</summary>
    public static bool IsTongs(ItemStack? s) => s?.Collectible?.Code?.Path is { } p && (p == "tongs" || p.StartsWith("tongsmetal-"));

    /// <summary>True when the settler carries tongs, or tongs are not needed (config).</summary>
    public bool HasTongs(CitizenRecord c) => !Config.SmithsNeedTongs || CarriedItems(c).Any(s => IsTongs(s));

    /// <summary>One use off the tongs the settler carries; a pair used up is gone.</summary>
    public void WearTongs(Colony colony, CitizenRecord c)
    {
        if (!Config.SmithsNeedTongs) return;
        bool UsedUp(ItemStack s)
        {
            int left = s.Collectible.GetRemainingDurability(s) - 1;
            if (left <= 0) return true;
            s.Attributes.SetInt("durability", left);
            return false;
        }
        var pack = PackItems(c);
        if (pack.FirstOrDefault(s => IsTongs(s)) is { } carried)
        {
            if (UsedUp(carried))
            {
                pack.Remove(carried);
                Diary(c, "the tongs wore out");
            }
            SavePack(colony, c, pack);
            return;
        }
        var bar = ToolBarItems(c);
        for (int i = 0; i < bar.Length; i++)
        {
            if (!IsTongs(bar[i])) continue;
            if (UsedUp(bar[i]!))
            {
                bar[i] = null;
                Diary(c, "the tongs wore out");
            }
            SaveToolBar(colony, c, bar);
            return;
        }
    }

    /// <summary>
    /// Metal tongs the Blacksmith smiths for itself (0.214.0, after test 5: Aaron had to hand Cecily copper tongs, the
    /// colony had no rope for wooden ones). Only for a Blacksmith with no tongs when the colony has none in store; the
    /// first pair is made bare-handed, as a player can. Best metal the anvil works with ingots on hand, else copper.
    /// </summary>
    public SmithKind? TongsToSmith(Colony colony, Building hut, CitizenRecord? smith, int anvilTier)
    {
        if (!Config.SmithsNeedTongs || !Config.BlacksmithSmithsTongs || hut.Type != BuildingTypes.Blacksmith) return null;
        if (smith != null && HasTongs(smith)) return null;
        var stores = ColonyStores(colony).ToList();
        if (CountItems(stores, s => IsTongs(s)) > 0) return null;
        var fits = SmithKindsFor(colony, hut.Type).Where(k => !k.FromBloom && k.Tier <= anvilTier && IsTongs(k.Sample)).ToList();
        // 0.214.2 (review W10): only when the metal is there. Before, it fell back to copper tongs with no copper at all,
        // so the smith neither asked the Craftsman for wooden tongs nor waited: it worked blooms bare-handed.
        return fits.Where(k => CountItems(stores, k.IsIngot) + (smith != null ? PackCount(smith, k.IsIngot) : 0) >= k.Ingots)
                   .OrderByDescending(k => k.Tier).FirstOrDefault();
    }
}
