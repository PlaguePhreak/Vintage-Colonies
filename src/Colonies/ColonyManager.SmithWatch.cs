using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Vintagestory.API.Common;
using Vintagestory.GameContent;

namespace CreateAColony.Colonies;

/// <summary>
/// 0.215.0 "crafting you can watch" (test 6 bug 8, Aaron 5 Dec): the Blacksmith works the piece on the anvil by the
/// game's real anvil rules, one strike a second. For each recipe the strikes are worked out once, away from the game
/// (SmithPlanner, on a spare anvil), and kept: the shape after every strike. At the anvil the piece then shows the shape
/// after each strike the smith has made, so what you see is exactly what those hammer blows do in the game.
///
/// What stays as before (said plainly to Aaron): the ingots stay in the smith's pack until the last strike makes the
/// piece, so the metal is never lost if the smith is called away. If a plan cannot finish the shape (the game's anvil
/// base and anvil top, whose moves lose metal), the last strike still makes the piece, and the log says so.
/// </summary>
public partial class ColonyManager
{
    public sealed class SmithPlan
    {
        /// <summary>The shape on the anvil before the first strike, then after every strike.</summary>
        public required List<byte[,,]> States;
        /// <summary>True when the last shape is the recipe's.</summary>
        public bool Finishes;
        public int Strikes => Math.Max(1, States.Count - 1);
    }

    readonly ConcurrentDictionary<string, Task<SmithPlan?>> smithPlans = new();

    const string AnvilStepAttr = "createacolonyStep";
    const string AnvilRealAttr = "createacolonyReal";

    /// <summary>The worked-out strikes for this piece, or null while they are still being worked out (or never can be).</summary>
    public SmithPlan? SmithPlanFor(SmithKind kind)
    {
        if (kind.FromBloom || kind.Recipe?.Voxels is not { } voxels) return null;
        var recipe = kind.Recipe;
        int ingots = Math.Max(1, kind.Ingots);
        int max = Math.Max(10, Config.SmithPlanMaxStrikes);
        string key = recipe.RecipeId + ":" + ingots;
        var task = smithPlans.GetOrAdd(key, _ => Task.Run(() => MakeSmithPlan(recipe, voxels, ingots, max, kind.Key)));
        return task.IsCompletedSuccessfully ? task.Result : null;
    }

    SmithPlan? MakeSmithPlan(SmithingRecipe recipe, bool[,,] voxels, int ingots, int max, string name)
    {
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var goal = SmithPlanner.Goal(voxels);
            var start = new byte[16, 6, 16];
            ItemIngot.CreateVoxelsFromIngot(sapi, ref start);
            var states = new List<byte[,,]> { (byte[,,])start.Clone() };
            var anvil = new BlockEntityAnvil { Voxels = start };
            int toAdd = ingots - 1;
            // A second ingot goes on at once, as a player lays two on for a bigger piece.
            if (toAdd > 0)
            {
                ItemIngot.AddVoxelsFromIngot(ref anvil.Voxels);
                states.Add((byte[,,])anvil.Voxels.Clone());
                toAdd--;
            }
            var plan = SmithPlanner.Plan(anvil.Voxels, goal, max, toAdd);
            foreach (var strike in plan)
            {
                SmithPlanner.Apply(anvil, strike);
                states.Add((byte[,,])anvil.Voxels.Clone());
            }
            bool finishes = SmithPlanner.Matches(anvil.Voxels, goal);
            Mod.Logger.Notification("[createacolony] [smith] strikes worked out for {0} ({1} ingots): {2} strikes{3} in {4} ms",
                name, ingots, states.Count - 1, finishes ? "" : ", shape not reached (" + SmithPlanner.Mismatch(anvil.Voxels, goal) + " voxels off), the last strike finishes it", watch.ElapsedMilliseconds);
            return new SmithPlan { States = states, Finishes = finishes };
        }
        catch (Exception e)
        {
            Mod.Logger.Warning("[createacolony] [smith] could not work out the strikes for {0}: {1}", name, e.Message);
            return null;
        }
    }

    /// <summary>Strikes the piece takes: the worked-out strikes, or the older quick count with Fast crafting on.</summary>
    public int SmithStrikes(Colony colony, SmithKind kind) =>
        !colony.FastCrafting && SmithPlanFor(kind) is { } plan ? plan.Strikes : kind.Strikes;

    /// <summary>
    /// A half-done piece this smith left on the anvil (called away, or the game was reloaded): the piece and how many
    /// strikes it already had, so the same smith goes on where it stopped. Null when there is none.
    /// </summary>
    public (SmithKind Kind, int Step)? HalfDoneOnAnvil(BlockEntityAnvil anvil, CitizenRecord smith)
    {
        var w = anvil.WorkItemStack;
        if (w == null || !AnvilShowsOurs(anvil) || w.Attributes.GetInt(AnvilShownBy, -1) != smith.CitizenId) return null;
        int step = w.Attributes.GetInt(AnvilStepAttr, 0);
        if (step <= 0) return null;
        string metal = w.Collectible.Variant["metal"] ?? w.Collectible.LastCodePart();
        var kind = SmithKinds().FirstOrDefault(k => k.Recipe?.RecipeId == anvil.SelectedRecipeId && k.Metal == metal);
        return kind == null ? null : (kind, step);
    }
}
