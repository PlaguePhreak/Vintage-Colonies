using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.GameContent;
using ItemMatch = System.Func<Vintagestory.API.Common.ItemStack, bool>;

namespace CreateAColony.Colonies;

/// <summary>
/// Limits on what is collected (0.215.0, design "Limits on what gatherers collect", Aaron 10:18): each row of a hut's
/// Allowed to collect tab has a "keep up to" number. When the colony (the Warehouse, every hut's storage and every
/// settler's pack) already holds that many, the worker leaves that thing, unless a hut asks for more: open requests
/// always count on top. For fuel (peat), what the colony burned in the last 3 days counts on top too.
/// Starting limits at a Gatherer's Hut: clay 200, peat 100, flint 64, loose stones 64, dry grass and reed tops 100,
/// food none. Every other collecting hut starts with no limits, and a player can set them.
/// </summary>
public partial class ColonyManager
{
    /// <summary>The limit a row starts with, before a player sets one; 0 = none.</summary>
    public static int DefaultCollectLimit(string type, string key)
    {
        if (type != BuildingTypes.Gatherer) return 0;
        if (key.StartsWith("clay")) return 200;
        if (key.StartsWith("peat")) return 100;
        if (key == "looseflints" || key == "loosestones") return 64;
        if (key == "grass" || key.StartsWith("reed")) return 100;
        return 0;
    }

    /// <summary>The "keep up to" number of a row: the player's, else the default; 0 = no limit.</summary>
    public int CollectLimit(Building hut, string key) =>
        hut.CollectLimits.TryGetValue(key, out int n) ? n : DefaultCollectLimit(hut.Type, key);

    public void SetCollectLimit(Colony colony, Building hut, string key, int limit)
    {
        hut.CollectLimits[key] = System.Math.Clamp(limit, 0, 100_000);
        collectHave.Clear();
        MarkDirty(colony);
    }

    /// <summary>What a row's thing is once collected, to count it: clay, peat, flint, stones, dry grass, reed tops, ore, logs.</summary>
    ItemMatch CollectedThing(string type, string key)
    {
        if (key.StartsWith("clay-")) { string c = key; return s => s.Collectible.Code.Path == c; }
        if (key.StartsWith("peat")) return s => s.Collectible.Code.Path.StartsWith("peat");
        if (key == "looseflints") return s => s.Collectible.Code.Path == "flint";
        if (key == "loosestones") return s => s.Collectible.Code.Path.StartsWith("stone-");
        if (key == "loosestick") return s => s.Collectible.Code.Path == "stick";
        if (key == "grass") return s => s.Collectible.Code.Path == "drygrass";
        if (key.StartsWith("reed-")) { string r = key.Substring(5); return s => s.Collectible.Code.Path.Contains(r) && s.Collectible.Code.Path.Contains("tops"); }
        if (key.StartsWith("ore-")) { string o = key.Substring(4); return s => (s.Collectible.Code.Path.StartsWith("ore-") || s.Collectible.Code.Path.StartsWith("nugget-")) && s.Collectible.Code.Path.Contains(o); }
        if (key.StartsWith(LooseOrePrefix)) { string o = key.Substring(LooseOrePrefix.Length); return s => (s.Collectible.Code.Path.StartsWith("ore-") || s.Collectible.Code.Path.StartsWith("nugget-")) && s.Collectible.Code.Path.Contains(o); }
        if (key.StartsWith("wood-")) { string w = "-" + key.Substring(5); return s => s.Collectible.Code.Path.StartsWith("log-") && s.Collectible.Code.Path.Contains(w); }
        var sample = CollectKinds(type).FirstOrDefault(k => k.Key == key)?.Sample;
        if (sample == null) return _ => false;
        string code = sample.Collectible.Code.ToString();
        return s => s.Collectible.Code.ToString() == code;
    }

    readonly Dictionary<(int Hut, string Key), (long Ms, int Have)> collectHave = new();

    /// <summary>How many of a row's thing the colony holds: the Warehouse, every hut's storage and every settler's pack.</summary>
    public int CollectHave(Colony colony, Building hut, string key)
    {
        long now = sapi.World.ElapsedMilliseconds;
        if (collectHave.TryGetValue((hut.BuildingId, key), out var hit) && now - hit.Ms < 30_000) return hit.Have;
        if (collectHave.Count > 1000) collectHave.Clear();
        var what = CollectedThing(hut.Type, key);
        var chests = WarehouseContainers(colony).Cast<BlockEntityContainer>()
            .Concat(colony.Buildings.Where(b => HasOwnStorage(b.Type) && !b.IsStation).SelectMany(b => HutStorage(colony, b))).Distinct();
        int have = CountItems(chests, what) + colony.Citizens.Where(c => c.Alive).Sum(c => PackCount(c, what));
        collectHave[(hut.BuildingId, key)] = (now, have);
        return have;
    }

    /// <summary>
    /// True when the colony has as many of a row's thing as the row keeps, with open requests for it and (for fuel)
    /// the last 3 days' burning on top. False for a row with no limit.
    /// </summary>
    public bool OverCollectLimit(Colony colony, Building hut, string? key)
    {
        if (key == null) return false;
        int limit = CollectLimit(hut, key);
        if (limit <= 0) return false;
        var what = CollectedThing(hut.Type, key);
        int asked = colony.Requests.Where(r => r.Remaining > 0).Sum(r => RequestSampleFits(r, what) ? r.Remaining : 0);
        int burned = key.StartsWith("peat") ? FuelBurnedLately(colony, "peat") : 0;
        return CollectHave(colony, hut, key) >= limit + asked + burned;
    }

    /// <summary>True when what a request asks for passes the test (by the request's first named code).</summary>
    bool RequestSampleFits(DeliveryRequest r, ItemMatch what)
    {
        foreach (var part in r.ItemCode.Split('{')[0].Split('|'))
        {
            if (part.Contains('*') || part.StartsWith("tool:")) continue;
            var loc = new AssetLocation(part);
            var thing = (CollectibleObject?)sapi.World.GetItem(loc) ?? sapi.World.GetBlock(loc);
            if (thing is { Id: > 0 } && what(new ItemStack(thing))) return true;
        }
        return false;
    }

    /// <summary>Fuel burned in cooking fires, by colony and kind, with the day it burned (not saved).</summary>
    readonly Dictionary<(string Colony, string Kind), List<(double Day, int Count)>> fuelBurned = new();

    public void NoteFuelBurned(Colony colony, ItemStack fuel)
    {
        string kind = FuelKindOf(fuel);
        if (kind.Length == 0) return;
        double day = sapi.World.Calendar.TotalDays;
        if (!fuelBurned.TryGetValue((colony.ColonyId, kind), out var list)) fuelBurned[(colony.ColonyId, kind)] = list = new();
        list.Add((day, fuel.StackSize));
        list.RemoveAll(e => day - e.Day > 3);
    }

    /// <summary>How many of a fuel the colony burned in the last 3 game days (design answer 4).</summary>
    int FuelBurnedLately(Colony colony, string kind)
    {
        if (!fuelBurned.TryGetValue((colony.ColonyId, kind), out var list)) return 0;
        double day = sapi.World.Calendar.TotalDays;
        return list.Where(e => day - e.Day <= 3).Sum(e => e.Count);
    }
}
