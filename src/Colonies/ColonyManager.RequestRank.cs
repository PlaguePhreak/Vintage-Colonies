using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.GameContent;
using ItemMatch = System.Func<Vintagestory.API.Common.ItemStack, bool>;

namespace CreateAColony.Colonies;

/// <summary>
/// Which open request is served first (0.215.0, test 6 bugs 5, 6 and 11, Aaron 5 Dec). Before, every request was
/// served oldest first, and whatever arrived went to whoever got there first: the Builder's request for 71 sticks
/// took the 25 sticks the Craftsman needed for the Forester's axe. Now:
/// 1. food (a starving colony eats first),
/// 2. tools a worker is waiting on,
/// 3. what other worker huts asked for (the inputs of their work, such as sticks for an axe handle),
/// 4. builds (a Builder's or the Mayor's materials),
/// 5. the rest (Minimum stock, players' requests, quests).
/// A request lower down only takes what the requests above it for the same thing leave over.
/// </summary>
public partial class ColonyManager
{
    public const int RankFood = 0, RankTool = 1, RankHut = 2, RankBuild = 3, RankOther = 4;

    readonly Dictionary<string, bool> foodCodes = new();

    /// <summary>True when the request's code names food (something with nutrition).</summary>
    bool RequestIsFood(string code)
    {
        if (foodCodes.TryGetValue(code, out bool known)) return known;
        bool food = false;
        if (ParseToolCode(code) == null)
        {
            foreach (var part in code.Split('{')[0].Split('|'))
            {
                if (part.Contains('*'))
                {
                    var pattern = new AssetLocation(part);
                    food |= sapi.World.Collectibles.Any(c => c?.Code != null && c.NutritionProps != null && Vintagestory.API.Util.WildcardUtil.Match(pattern, c.Code));
                }
                else
                {
                    var loc = new AssetLocation(part);
                    var thing = (CollectibleObject?)sapi.World.GetItem(loc) ?? sapi.World.GetBlock(loc);
                    food |= thing?.NutritionProps != null;
                }
                if (food) break;
            }
        }
        foodCodes[code] = food;
        return food;
    }

    /// <summary>How soon a request is served: lower first (see the class summary).</summary>
    public int RequestRank(Colony colony, DeliveryRequest request)
    {
        long now = sapi.World.ElapsedMilliseconds;
        var key = (colony.ColonyId, request.RequestId);
        if (rankCache.TryGetValue(key, out var hit) && now - hit.Ms < 10_000) return hit.Rank;
        if (rankCache.Count > 2000) rankCache.Clear();
        int rank = WorkOutRank(colony, request);
        rankCache[key] = (now, rank);
        return rank;
    }

    /// <summary>Ranks worked out in the last few seconds (finding the hut of a request reads its storage).</summary>
    readonly Dictionary<(string Colony, int Request), (long Ms, int Rank)> rankCache = new();

    int WorkOutRank(Colony colony, DeliveryRequest request)
    {
        if (RequestIsFood(request.ItemCode)) return RankFood;
        if (ParseToolCode(request.ItemCode) != null) return RankTool;
        if (request.RequestedBy == MayorTag) return RankBuild;
        if (!request.RequestedBy.StartsWith("building:")) return RankOther;
        var hut = RequestHut(colony, request);
        if (hut == null) return RankOther;
        if (hut.Type == BuildingTypes.Builder) return RankBuild;
        // A hut's Minimum stock tab is stock, not work waiting.
        if (hut.MinStock.Any(m => m.Count > 0 && m.Code == request.ItemCode)) return RankOther;
        return RankHut;
    }

    /// <summary>The colony's requests in the order they are served: by rank, then oldest first.</summary>
    public List<DeliveryRequest> RequestsInOrder(Colony colony) =>
        colony.Requests.Select(r => (R: r, Rank: RequestRank(colony, r))).OrderBy(x => x.Rank).ThenBy(x => x.R.RequestId).Select(x => x.R).ToList();

    /// <summary>
    /// How many of this thing the open requests served before this one still wait for, so this request leaves them
    /// that many (bug 6). The sample is the thing that would be taken.
    /// </summary>
    public int ReservedBefore(Colony colony, DeliveryRequest request, ItemStack sample)
    {
        int rank = RequestRank(colony, request);
        int reserved = 0;
        foreach (var other in colony.Requests)
        {
            if (other == request || other.Remaining <= 0) continue;
            int otherRank = RequestRank(colony, other);
            if (otherRank > rank || otherRank == rank && other.RequestId > request.RequestId) continue;
            if (!Matcher(other.ItemCode)(sample)) continue;
            reserved += other.Remaining;
        }
        return reserved;
    }

    /// <summary>
    /// How many of the request's thing it may take from these containers, after leaving what better-placed requests
    /// wait for. The containers' own count when no request comes before it.
    /// </summary>
    public int TakeableFor(Colony colony, DeliveryRequest request, IEnumerable<BlockEntityContainer> from, ItemMatch match)
    {
        var list = from.ToList();
        var sample = list.SelectMany(c => c.Inventory).FirstOrDefault(s => !s.Empty && match(s.Itemstack))?.Itemstack;
        if (sample == null) return 0;
        int have = CountItems(list, match);
        return System.Math.Max(0, have - ReservedBefore(colony, request, sample));
    }

    /// <summary>
    /// How urgent a thing a crafter hut makes is (bug 5): RankFood to RankOther when another hut has asked for it
    /// (the best rank of those requests), RankOther + 1 when only the hut's own stock wants it.
    /// </summary>
    public int MakeUrgency(Colony colony, Building hut, string key) =>
        Orders(colony).Urgency.TryGetValue((hut.BuildingId, key), out int rank) ? rank : RankOther + 1;
}

public partial class ColonyManager
{
    /// <summary>
    /// 0.215.0 (test 6, bug 7, Aaron): the hut's own thing that fits, when the hut makes it itself on its Crafting
    /// recipes tab (a Forester's Hut makes firewood from logs); null when it does not. Such a hut never asks couriers for
    /// it: its worker makes it.
    /// </summary>
    public SawKind? OwnMakeFor(Colony colony, Building hut, ItemMatch fits) =>
        HasHutRecipes(hut.Type) ? HutRecipeKinds(colony, hut.Type).FirstOrDefault(k => fits(k.Sample) && k.Recipes.Any(r => r.Station == null)) : null;

    /// <summary>True when the hut makes or gathers the thing itself (its recipes, or what it gathers, such as a Forester's logs).</summary>
    public bool HutMakesItself(Colony colony, Building hut, ItemMatch fits, string? code = null) =>
        OwnMakeFor(colony, hut, fits) != null || code != null && Gathers(hut.Type, code);
}

public partial class ColonyManager
{
    /// <summary>True when a thing the hut makes is also a part of another of its own recipes (firewood for sticks).</summary>
    bool IsOwnRecipeInput(Colony colony, Building hut, SawKind made) =>
        HutRecipeKinds(colony, hut.Type).Any(k => k != made && k.Recipes.Any(r => r.Inputs.Any(i => i.Part.SatisfiesAsIngredient(made.Sample, false))));
}

public partial class ColonyManager
{
    /// <summary>
    /// 0.215.0 (test 6, bug 4, Aaron): the open request of another hut that a gatherer's pack can fill now, so it heads
    /// home with it instead of filling all ten slots first. Enough means what every open request for that thing still
    /// needs, added up (0.215.4). Null when its pack fills none.
    /// </summary>
    public DeliveryRequest? RequestPackCanFill(Colony colony, CitizenRecord gatherer, Building hut)
    {
        var items = PackItems(gatherer);
        if (items.Count == 0) return null;
        foreach (var request in RequestsInOrder(colony))
        {
            if (request.Remaining <= 0 || request.RequestedBy == RequestTag(hut)) continue;
            var match = Matcher(request.ItemCode);
            var sample = items.FirstOrDefault(s => match(s));
            if (sample == null) continue;
            int have = items.Where(s => match(s)).Sum(s => s.StackSize);
            // 0.215.4 (test 6.1, Aaron): enough for every open request this thing fills, added up, less what her hut
            // already holds of it. Before, each request counted alone, so two 1-item binding requests sent her home
            // with one cattail top. A full pack still sends her home as before.
            int asked = RequestsInOrder(colony).Where(r => r.Remaining > 0 && r.RequestedBy != RequestTag(hut) && Matcher(r.ItemCode)(sample)).Sum(r => r.Remaining);
            int need = System.Math.Max(1, asked - CountItems(HutStorage(colony, hut), s => match(s)));
            if (have >= need) return request;
        }
        return null;
    }
}

public partial class ColonyManager
{
    /// <summary>
    /// What a Builder fetching for itself (no Courier, bug 130) may take of one material from a chest that is not its
    /// own hut's (0.215.0, test 6, bug 6): at another hut only what that hut can spare, and anywhere only what the
    /// requests served before the build leave over. The test, and how many at most.
    /// </summary>
    public (ItemMatch Match, int Max) BuilderMayTake(Colony colony, Building order, BlockEntityContainer chest, string code)
    {
        ItemMatch match = Matcher(code);
        var owner = colony.Buildings.FirstOrDefault(b => !b.IsStation && HasOwnStorage(b.Type) && HutStorage(colony, b).Any(c => c.Pos.Equals(chest.Pos)));
        if (owner != null && owner.Type != BuildingTypes.Warehouse)
        {
            var spare = SpareForOthers(colony, owner);
            var plain = match;
            match = s => plain(s) && spare(s);
        }
        var request = colony.Requests.FirstOrDefault(r => r.RequestedBy == RequestTag(order) && r.ItemCode == code && r.Remaining > 0);
        if (request == null)
        {
            // No request (yet): leave everything other requests wait for.
            var sample = chest.Inventory.FirstOrDefault(s => !s.Empty && match(s.Itemstack))?.Itemstack;
            if (sample == null) return (match, 0);
            int reserved = colony.Requests.Where(r => r.Remaining > 0 && Matcher(r.ItemCode)(sample)).Sum(r => r.Remaining);
            return (match, System.Math.Max(0, CountItems(new[] { chest }, match) - reserved));
        }
        return (match, TakeableFor(colony, request, new[] { chest }, match));
    }
}
