using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using ItemMatch = System.Func<Vintagestory.API.Common.ItemStack, bool>;

namespace CreateAColony.Colonies;

/// <summary>
/// Keep spare fuel (0.202.0, Aaron): every hut that burns fuel keeps one more full firing in its storage, and asks the
/// couriers again as soon as it drops below that, so a firing never starts with a wait. A switch on the hut's Requests
/// tab, on by default. The Potter's Hut does its own counting (pit kilns take three fuels, ColonyManager.Pottery.cs);
/// this file covers the Cook's Hut, the Bakery, the Smelter and the Blacksmith.
/// </summary>
public partial class ColonyManager
{
    /// <summary>Huts with the Keep spare fuel switch.</summary>
    public static bool BurnsFuel(string type) =>
        type is BuildingTypes.Potter or BuildingTypes.Cook or BuildingTypes.Bakery or BuildingTypes.Smelter or BuildingTypes.Blacksmith;

    readonly Dictionary<string, long> lastSpareFuel = new();

    // ---- Fuel per cook (0.213.26, Aaron): each hut that burns fuel can be told what to burn and how much at a time.

    /// <summary>The name of a fuel for the Fuel per cook setting, or "" for something that is none of them.</summary>
    public static string FuelKindOf(ItemStack s)
    {
        string p = s.Collectible.Code.Path;
        if (p == "firewood") return "firewood";
        if (p.StartsWith("peatbrick")) return "peat";
        if (p == "charcoal") return "charcoal";
        if (p == "coke") return "coke";
        if (p.Contains("anthracite") || p.Contains("bituminouscoal")) return "blackcoal";
        if (p.Contains("lignite")) return "browncoal";
        return "";
    }

    /// <summary>The fuels a hut of this type can be set to. The forge and a copper melt need the hot ones.</summary>
    public static string[] FuelKindsFor(string type) => type switch
    {
        BuildingTypes.Cook => new[] { "firewood", "peat", "charcoal" },
        BuildingTypes.Smelter or BuildingTypes.Blacksmith => new[] { "charcoal", "coke", "blackcoal", "browncoal" },
        _ => System.Array.Empty<string>()
    };

    /// <summary>The code to ask couriers for when the hut is set to one fuel; otherwise the code given.</summary>
    public string FuelRequestCode(Building? hut, string fallback) => hut?.FuelKind switch
    {
        "firewood" => "game:firewood",
        "peat" => "game:peatbrick",
        "charcoal" => "game:charcoal",
        "coke" => "game:coke",
        "blackcoal" => "game:ore-bituminouscoal|game:ore-anthracite",
        "browncoal" => "game:ore-lignite",
        _ => fallback
    };

    /// <summary>True when the hut may burn this: it is set to no fuel in particular, or to this one.</summary>
    public bool FuelChoiceOk(Building? hut, ItemStack s) => string.IsNullOrEmpty(hut?.FuelKind) || FuelKindOf(s) == hut!.FuelKind;

    /// <summary>Pieces of fuel per go: the hut's own number when one is set, else the mod's.</summary>
    public int FuelPer(Building? hut, int fallback) => hut is { FuelPerUse: > 0 } ? hut.FuelPerUse : fallback;

    /// <summary>The mod's own number for a hut type; 0 for huts without the setting (a pit kiln takes a fixed load).</summary>
    public int DefaultFuelPer(string type) => type switch
    {
        BuildingTypes.Cook => System.Math.Max(Config.CookFirewood, Config.CookMealFirewood),
        BuildingTypes.Bakery => Config.CookFirewood,
        BuildingTypes.Smelter => Config.SmelterFuel,
        BuildingTypes.Blacksmith => Config.BlacksmithFuel,
        _ => 0
    };

    /// <summary>
    /// What a cooking fire pit burns (a Cook, a Gatherer roasting roots, a home): any fuel the game's fire pit takes
    /// (0.215.0, test 6, bug 14, Aaron), or the fuel a Cook's Hut is set to. Charcoal and coke are left for the smiths.
    /// </summary>
    public System.Func<ItemStack, bool> CookFuel(Building? hut) =>
        hut == null || hut.Type != BuildingTypes.Cook || string.IsNullOrEmpty(hut.FuelKind) ? IsCookingFuel
        : s => FuelKindOf(s) == hut.FuelKind && s.Collectible.CombustibleProps is { BurnDuration: > 0 };

    /// <summary>A fuel for a cooking fire: firewood, peat, sticks, brown or black coal. Never charcoal or coke (the smiths').</summary>
    public static bool IsCookingFuel(ItemStack? s) => s != null && CookingFuelRank(s) < int.MaxValue;

    /// <summary>Cheapest first (bug 14): firewood and peat, then sticks, then brown coal, then black coal; int.MaxValue for no cooking fuel.</summary>
    public static int CookingFuelRank(ItemStack s)
    {
        if (s.Collectible.CombustibleProps is not { BurnDuration: > 0, BurnTemperature: > 0 }) return int.MaxValue;
        string path = s.Collectible.Code.Path;
        return FuelKindOf(s) switch
        {
            "firewood" or "peat" => 0,
            "browncoal" => 2,
            "blackcoal" => 3,
            _ => path == "stick" ? 1 : int.MaxValue
        };
    }

    /// <summary>Takes up to max pieces of the cheapest fuel the pack holds that passes the test (bug 14).</summary>
    public ItemStack? TakeCheapestFuel(Colony colony, CitizenRecord citizen, ItemMatch burns, int max)
    {
        var best = PackItems(citizen).Where(s => burns(s)).OrderBy(CookingFuelRank).FirstOrDefault();
        if (best == null) return null;
        string code = best.Collectible.Code.ToString();
        var taken = TakeFromPack(colony, citizen, s => s.Collectible.Code.ToString() == code, max);
        if (taken != null) NoteFuelBurned(colony, taken);
        return taken;
    }

    /// <summary>The hut a worker works at, or null.</summary>
    public Building? WorkHutOf(Colony colony, CitizenRecord worker) => worker.WorkplacePos != null ? GetBuilding(colony, worker.WorkplacePos) : null;

    /// <summary>Part of the colony tick, once a minute: tops up the spare fuel of every hut that has a worker.</summary>
    void TickSpareFuel(Colony colony)
    {
        long ms = sapi.World.ElapsedMilliseconds;
        if (lastSpareFuel.TryGetValue(colony.ColonyId, out long last) && ms - last < 60_000) return;
        lastSpareFuel[colony.ColonyId] = ms;
        foreach (var hut in colony.Buildings.Where(b => b.KeepSpareFuel && b.Level >= 1 && !b.Removing && !b.IsStation).ToList())
        {
            if (SpareFuelOf(colony, hut) is not { } spec) continue;
            var workers = WorkersAt(colony, hut);
            if (workers.Count == 0) continue;
            var storage = HutStorage(colony, hut).ToList();
            if (storage.Count == 0) continue;
            int have = CountItems(storage, spec.Fuel) + workers.Sum(w => PackCount(w, spec.Fuel));
            // One firing in use and one spare.
            if (have >= spec.PerFiring * 2) continue;
            string tag = RequestTag(hut);
            // Already asked for some fuel, by the worker or by an earlier top-up.
            bool asked = colony.Requests.Any(r => r.RequestedBy == tag && r.Remaining > 0 && ParseToolCode(r.ItemCode) == null && FitsRequest(r.ItemCode, spec.Fuel));
            if (asked) continue;
            AddRequest(colony, spec.Code, spec.PerFiring * 4 - have, storage[0].Pos, tag);
        }
    }

    /// <summary>True when a request's code names something that is this fuel.</summary>
    bool FitsRequest(string code, ItemMatch fuel)
    {
        foreach (var part in code.Split('{')[0].Split('|'))
        {
            if (part.Contains('*')) continue;
            var loc = new AssetLocation(part);
            var thing = (CollectibleObject?)sapi.World.GetItem(loc) ?? sapi.World.GetBlock(loc);
            if (thing is { Id: > 0 } && fuel(new ItemStack(thing))) return true;
        }
        return false;
    }

    /// <summary>What a hut burns, the code to ask for, and how much one firing takes. Null for huts this file does not cover.</summary>
    (ItemMatch Fuel, string Code, int PerFiring)? SpareFuelOf(Colony colony, Building hut)
    {
        switch (hut.Type)
        {
            case BuildingTypes.Cook:
            case BuildingTypes.Bakery:
            {
                var cookFuel = CookFuel(hut);
                return (s => cookFuel(s), FuelRequestCode(hut.Type == BuildingTypes.Cook ? hut : null, "game:firewood"), Math.Max(1, FuelPer(hut, Config.CookFirewood)));
            }
            case BuildingTypes.Smelter:
            {
                ItemMatch hot = s => IsSmeltFuel(s, Config.SmelterKeepFuelTemperature) && FuelChoiceOk(hut, s);
                return (hot, FuelRequestCode(hut, CodeInWarehouse(colony, hot) ?? Config.SmelterFuelCode), Math.Max(1, FuelPer(hut, Config.SmelterFuel)));
            }
            case BuildingTypes.Blacksmith:
            {
                ItemMatch forgeFuel = s => IsForgeFuel(s) && FuelChoiceOk(hut, s);
                string code = FuelRequestCode(hut, BestStack(WarehouseContainers(colony), s => forgeFuel(s), ForgeFuelRank)?.Collectible.Code.ToString() ?? Config.SmelterFuelCode);
                return (forgeFuel, code, Math.Max(1, FuelPer(hut, Config.BlacksmithFuel)));
            }
        }
        return null;
    }
}
