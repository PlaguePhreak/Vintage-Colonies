using System;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace CreateAColony.Colonies;

/// <summary>
/// 0.215.0 (test 6, bug 10, Aaron): a new colony starts with bread for a few days (config StartingFoodDays, 3) for
/// every starting settler, put in the Town Hall's own storage. Every test before started with no food, and the colony
/// went hungry before the Gatherer or a Hunter could catch up. The Town Hall's Starting food switch is on for new
/// colonies; turning it on in an older colony gives the food then. It is given only once per colony.
/// </summary>
public partial class ColonyManager
{
    /// <summary>Bread the game makes from each grain; one is picked at random among those the game has.</summary>
    static readonly string[] StartingBreads =
    {
        "game:bread-spelt-perfect", "game:bread-rye-perfect", "game:bread-flax-perfect", "game:bread-rice-perfect",
        "game:bread-amaranth-perfect", "game:bread-sunflower-perfect", "game:bread-cassava-perfect"
    };

    /// <summary>Puts the starting food in the Town Hall once, if its switch is on. Returns how many loaves went in.</summary>
    public int GiveStartingFood(Colony colony)
    {
        if (!colony.StartingFood || colony.StartingFoodGiven || Config.StartingFoodDays <= 0) return 0;
        var townHall = colony.Buildings.Find(b => b.Type == BuildingTypes.TownHall);
        if (townHall == null) return 0;
        var breads = StartingBreads.Select(code => sapi.World.GetItem(new AssetLocation(code))).Where(i => i != null && !i.IsMissing).ToList();
        if (breads.Count == 0)
        {
            Mod.Logger.Warning("Starting food: no bread item found in the game");
            return 0;
        }
        var bread = breads[sapi.World.Rand.Next(breads.Count)]!;
        var sample = new ItemStack(bread);
        float satiety = bread.GetNutritionProperties(sapi.World, sample, null)?.Satiety ?? bread.NutritionProps?.Satiety ?? 0;
        if (satiety <= 0) satiety = 240;
        int settlers = Math.Max(1, colony.Citizens.Count(c => c.Alive && !c.Visitor));
        int loaves = (int)Math.Ceiling(Config.StartingFoodDays * Config.HungerPerDay * settlers / satiety);
        int left = loaves;
        foreach (var store in HutStorage(colony, townHall))
        {
            while (left > 0)
            {
                var stack = new ItemStack(bread, Math.Min(left, Math.Max(1, bread.MaxStackSize)));
                int moved = PutItems(store, stack);
                if (moved <= 0) break;
                left -= moved;
            }
            if (left <= 0) break;
        }
        // No room at all (a full Town Hall): the rest goes to the Warehouse, else on the floor by the Town Hall.
        if (left > 0)
        {
            var rest = new ItemStack(bread, left);
            left -= PutInWarehouse(colony, rest);
            if (left > 0) sapi.World.SpawnItemEntity(new ItemStack(bread, left), townHall.HutPos.ToVec3d().Add(0.5, 1.2, 0.5));
        }
        colony.StartingFoodGiven = true;
        LogEvent(colony, "event-starting-food", loaves.ToString(), sample.GetName(), Config.StartingFoodDays.ToString("0.#"));
        Mod.Logger.Notification("Starting food for {0}: {1} x {2} ({3} days for {4} settlers)", colony.Name, loaves, bread.Code, Config.StartingFoodDays, settlers);
        MarkDirty(colony);
        return loaves;
    }
}
