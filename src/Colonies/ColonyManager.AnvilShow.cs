using System;
using System.Reflection;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CreateAColony.Colonies;

/// <summary>
/// The Blacksmith's work shown on the anvil (0.213.27, Aaron: "so you see the work go on the anvil and be hammered,
/// just like how the potter shows the work on the floor"). While the smith hammers, a hot work item of the metal lies
/// on the anvil with the piece's recipe picked, and its shape goes from an ingot towards the piece strike by strike.
/// It is for show: the ingots stay in the smith's pack and the last strike makes the piece as before. A work item a
/// player put on the anvil is never touched. If a player takes the shown one, the smith's ingots are used up for it.
/// </summary>
public partial class ColonyManager
{
    static readonly FieldInfo? AnvilWorkItemField = typeof(BlockEntityAnvil).GetField("workItemStack", BindingFlags.NonPublic | BindingFlags.Instance);
    const string AnvilShowMark = "createacolonyShown";

    /// <summary>True when the work item on the anvil is one a smith of the colony laid there for show.</summary>
    public bool AnvilShowsOurs(BlockEntityAnvil anvil) => anvil.WorkItemStack?.Attributes.GetBool(AnvilShowMark) == true;

    /// <summary>Anvils whose shown piece the mod took off itself, so an empty anvil there is not "a player took it".</summary>
    readonly System.Collections.Generic.HashSet<BlockPos> anvilShowsCleared = new();

    /// <summary>True when the mod itself took the shown piece off this anvil (not a player).</summary>
    public bool AnvilShowCleared(BlockEntityAnvil anvil) => anvilShowsCleared.Contains(anvil.Pos);

    const string AnvilShownBy = "createacolonyShownBy";
    const string AnvilShownAt = "createacolonyShownAt";

    /// <summary>
    /// True when a smith may use this anvil (0.214.2, review W2 and W3): nothing on it, or a shown piece that is its own,
    /// or one nobody has struck for a quarter of a game hour (its smith was called away, or the game was reloaded).
    /// A stale shown piece is taken off at once, so a player cannot pick it up and keep the metal.
    /// </summary>
    public bool AnvilFreeFor(BlockEntityAnvil anvil, CitizenRecord? smith)
    {
        var w = anvil.WorkItemStack;
        if (w == null) return true;
        if (!AnvilShowsOurs(anvil)) return false;
        double at = w.Attributes.GetDouble(AnvilShownAt, -1);
        // Real strike-by-strike work (0.215.0) stays for its smith much longer: half-done work stays where it is.
        double keep = w.Attributes.GetBool(AnvilRealAttr) && w.Attributes.GetInt(AnvilStepAttr, 0) > 0 ? Math.Max(0.25, Config.AnvilWorkKeepHours) : 0.25;
        if (at < 0 || sapi.World.Calendar.TotalHours - at > keep)
        {
            ClearAnvilShow(anvil);
            return true;
        }
        return smith == null || w.Attributes.GetInt(AnvilShownBy, -1) == smith.CitizenId;
    }

    /// <summary>Lays the piece in the making on the anvil, as far along as the strikes so far. False when nothing is shown.</summary>
    public bool ShowOnAnvil(BlockEntityAnvil anvil, SmithKind kind, ItemStack? hot, int strikes, CitizenRecord smith, bool fast = true)
    {
        if (!Config.ShowSmithingOnAnvil || AnvilWorkItemField == null || kind.Recipe?.Voxels is not { } goal) return false;
        if (anvil.WorkItemStack != null && !AnvilShowsOurs(anvil)) return false;
        // Another smith's piece (review W3): its work stays as it is.
        if (anvil.WorkItemStack != null && !AnvilFreeFor(anvil, smith)) return false;
        try
        {
            if (anvil.WorkItemStack == null)
            {
                var item = sapi.World.GetItem(new AssetLocation("game:workitem-" + kind.Metal));
                if (item == null) return false;
                var stack = new ItemStack(item);
                stack.Attributes.SetBool(AnvilShowMark, true);
                float heat = hot != null ? hot.Collectible.GetTemperature(sapi.World, hot) : 900;
                stack.Collectible.SetTemperature(sapi.World, stack, heat, true);
                AnvilWorkItemField.SetValue(anvil, stack);
                anvilShowsCleared.Remove(anvil.Pos);
                anvil.rotation = 0;
            }
            anvil.WorkItemStack!.Attributes.SetInt(AnvilShownBy, smith.CitizenId);
            anvil.WorkItemStack.Attributes.SetDouble(AnvilShownAt, sapi.World.Calendar.TotalHours);
            anvil.SelectedRecipeId = kind.Recipe.RecipeId;
            if (hot != null) anvil.WorkItemStack.Collectible.SetTemperature(sapi.World, anvil.WorkItemStack, hot.Collectible.GetTemperature(sapi.World, hot), true);
            anvil.WorkItemStack.Attributes.SetInt(AnvilStepAttr, strikes);
            // 0.215.0 (bug 8): the shape after exactly these strikes by the game's anvil rules.
            if (!fast && SmithPlanFor(kind) is { } plan)
            {
                anvil.WorkItemStack.Attributes.SetBool(AnvilRealAttr, true);
                anvil.Voxels = (byte[,,])plan.States[Math.Clamp(strikes, 0, plan.States.Count - 1)].Clone();
                anvil.MarkDirty(true);
                return true;
            }
            anvil.WorkItemStack.Attributes.SetBool(AnvilRealAttr, false);
            var start = new byte[16, 6, 16];
            ItemIngot.CreateVoxelsFromIngot(sapi, ref start);
            // Never quite the finished shape: the piece is made by the last strike, not by the anvil.
            float done = Math.Clamp(strikes / (float)Math.Max(1, kind.Strikes), 0f, 0.92f);
            var now = new byte[16, 6, 16];
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 6; y++)
                    for (int z = 0; z < 16; z++)
                    {
                        bool from = start[x, y, z] == 1;
                        bool to = x < goal.GetLength(0) && y < goal.GetLength(1) && z < goal.GetLength(2) && goal[x, y, z];
                        bool on = from;
                        if (from != to)
                        {
                            // Each voxel changes at its own moment, the same one every time.
                            float when = ((x * 73 + y * 151 + z * 199) % 97) / 97f;
                            on = when < done ? to : from;
                        }
                        now[x, y, z] = (byte)(on ? 1 : 0);
                    }
            anvil.Voxels = now;
            anvil.MarkDirty(true);
            return true;
        }
        catch (Exception e)
        {
            Mod.Logger.Warning("[createacolony] [anvil] could not show the work on the anvil: " + e.Message);
            return false;
        }
    }

    /// <summary>Takes the shown work item off the anvil again. A player's own work is left alone.</summary>
    public void ClearAnvilShow(BlockEntityAnvil? anvil)
    {
        if (anvil == null || AnvilWorkItemField == null || !AnvilShowsOurs(anvil)) return;
        anvilShowsCleared.Add(anvil.Pos.Copy());
        AnvilWorkItemField.SetValue(anvil, null);
        anvil.Voxels = new byte[16, 6, 16];
        anvil.SelectedRecipeId = -1;
        anvil.rotation = 0;
        anvil.MarkDirty(true);
    }
}
