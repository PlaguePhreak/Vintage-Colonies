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
}
