using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CreateAColony.Colonies;

/// <summary>
/// Smithing Plus support (0.213.14, Aaron 2026-12-05; the mod is GPLv3 and stays a separate mod, nothing of it is
/// bundled). With that mod a metal tool that breaks leaves a work item holding 80% of the head and, in attribute
/// "repairedToolStack", the tool it was (read from Smithing Plus 1.9.0-rc.1, ItemDamagedPatches). For a player the
/// work item goes on the anvil, gets metal added and is hammered back into the head.
///
/// For the colony: the broken piece a settler's tool leaves is picked up into its pack instead of lying where it
/// broke. The Blacksmith fetches broken pieces, and at the anvil, with a hammer, turns one back into the tool for a
/// few metal bits of its metal (config ToolRepairBits) or one ingot. The tool comes back at full durability with the
/// mod's own count of breaks, so the mod's durability penalty per repair applies as for a player.
/// Without Smithing Plus none of this does anything.
/// </summary>
public partial class ColonyManager
{
    const string RepairedToolAttr = "repairedToolStack";

    /// <summary>The tool a broken piece was, or null when this is not a broken tool piece.</summary>
    public ItemStack? BrokenToolOf(ItemStack? piece)
    {
        if (piece?.Attributes == null || !piece.Attributes.HasAttribute(RepairedToolAttr)) return null;
        var tool = piece.Attributes.GetItemstack(RepairedToolAttr);
        if (tool == null) return null;
        return tool.ResolveBlockOrItem(sapi.World) ? tool : null;
    }

    /// <summary>True for the piece a broken metal tool leaves with Smithing Plus.</summary>
    public bool IsBrokenToolPiece(ItemStack? s) => Config.RepairTools && BrokenToolOf(s) != null;

    /// <summary>The metal of a broken piece ("copper" from workitem-copper), or null.</summary>
    static string? PieceMetal(ItemStack piece)
    {
        string path = piece.Collectible.Code.Path;
        int dash = path.IndexOf('-');
        return dash < 0 ? null : path[(dash + 1)..];
    }

    static bool IsBitOf(ItemStack s, string metal) => s.Collectible.Code.Path == "metalbit-" + metal;
    static bool IsIngotOf(ItemStack s, string metal) => s.Collectible.Code.Path == "ingot-" + metal;

    /// <summary>
    /// Right after a settler's tool broke: the broken piece Smithing Plus dropped at its feet goes into its pack,
    /// so it is carried home and reaches the Blacksmith. Returns true when one was picked up.
    /// </summary>
    public bool PickUpBrokenPiece(Colony colony, CitizenRecord citizen, Entity worker)
    {
        if (!Config.RepairTools) return false;
        bool any = false;
        foreach (var e in sapi.World.GetEntitiesAround(worker.Pos.XYZ, 3, 3, x => x is EntityItem { Alive: true } item && BrokenToolOf(item.Itemstack) != null))
        {
            var item = (EntityItem)e;
            var stack = item.Itemstack.Clone();
            if (AddToPack(colony, citizen, stack, toolBar: false) <= 0) continue;
            item.Die(EnumDespawnReason.PickedUp);
            any = true;
            Mod.Logger.Notification("[createacolony] [repair] {0} picked up the broken {1}", citizen.Name, BrokenToolOf(stack)?.GetName() ?? "tool");
        }
        return any;
    }

    /// <summary>A chest anywhere in the colony (not the smith's own hut) holding a broken tool piece.</summary>
    public BlockEntityContainer? BrokenPieceChest(Colony colony, Building hut, System.Func<BlockPos, bool> skip)
    {
        var own = HutStorage(colony, hut).ToHashSet();
        return ColonyStores(colony).FirstOrDefault(c => !own.Contains(c) && !skip(c.Pos) && c.Inventory.Any(s => !s.Empty && IsBrokenToolPiece(s.Itemstack)));
    }

    /// <summary>What a repair takes of the piece's metal: bits when the smith or the stores have enough, else one ingot. Null when neither is there.</summary>
    public (System.Func<ItemStack, bool> Match, int Count, string Code)? RepairMetal(Colony colony, CitizenRecord smith, ItemStack piece)
    {
        if (PieceMetal(piece) is not { } metal) return null;
        int bits = Math.Max(1, Config.ToolRepairBits);
        var stores = ColonyStores(colony).ToList();
        if (PackCount(smith, s => IsBitOf(s, metal)) + CountItems(stores, s => IsBitOf(s, metal)) >= bits) return (s => IsBitOf(s, metal), bits, "game:metalbit-" + metal);
        if (PackCount(smith, s => IsIngotOf(s, metal)) + CountItems(stores, s => IsIngotOf(s, metal)) >= 1) return (s => IsIngotOf(s, metal), 1, "game:ingot-" + metal);
        return null;
    }

    /// <summary>
    /// The last strike of a repair: the broken piece and the metal are used up and the tool comes back, whole, into
    /// the hut's storage. False when the piece or the metal is not with the smith.
    /// </summary>
    public bool FinishRepair(Colony colony, Building hut, CitizenRecord smith)
    {
        var piece = PackItems(smith).FirstOrDefault(IsBrokenToolPiece);
        if (piece == null || BrokenToolOf(piece) is not { } tool || RepairMetal(colony, smith, piece) is not { } metal) return false;
        if (PackCount(smith, s => metal.Match(s)) < metal.Count) return false;
        // 0.214.2 (review W4): the broken piece first, then the metal, so a piece gone from the pack costs no metal.
        if (TakeFromPack(colony, smith, s => ReferenceEquals(s, piece) || IsBrokenToolPiece(s) && s.Collectible.Code.Equals(piece.Collectible.Code), 1) is not { } brokenPiece) return false;
        if (TakeFromPack(colony, smith, s => metal.Match(s), metal.Count) == null)
        {
            AddToPack(colony, smith, brokenPiece, toolBar: false);
            if (brokenPiece.StackSize > 0) StoreMade(colony, hut, smith, brokenPiece, hut.HutPos);
            return false;
        }
        var made = tool.Clone();
        made.StackSize = 1;
        // Whole again: the durability is the tool's full one, which Smithing Plus lowers by its count of breaks.
        made.Attributes.RemoveAttribute("durability");
        made.Attributes.RemoveAttribute(RepairedToolAttr);
        made.Attributes.SetString("repairSmith", smith.Name);
        string name = made.GetName();
        StoreMade(colony, hut, smith, made, hut.HutPos);
        // An ingot is 20 bits and a repair takes only a few (0.213.18, Aaron): the rest comes back as bits.
        if (metal.Code.StartsWith("game:ingot-") && sapi.World.GetItem(new AssetLocation("game:metalbit-" + metal.Code["game:ingot-".Length..])) is { } bit)
        {
            int back = 20 - Math.Max(1, Config.ToolRepairBits);
            if (back > 0) StoreMade(colony, hut, smith, new ItemStack(bit, back), hut.HutPos);
        }
        AddStat(hut, "repaired");
        LogEvent(colony, "event-tool-repaired", smith.Name, name);
        Mod.Logger.Notification("[createacolony] [repair] {0} repaired a {1} with {2}x {3}", smith.Name, name, metal.Count, metal.Code);
        return true;
    }

    /// <summary>
    /// 0.215.0 (bug 8): the broken piece the smith mends lies on the anvil and gets its missing metal back voxel by
    /// voxel, one strike each, until it is the head's shape again (the shape of the game's smithing recipe for it).
    /// Returns the strikes the whole mend takes, or 0 when it cannot be shown (another piece is on the anvil, or the
    /// head has no smithing recipe); the mend then takes the older few strikes.
    /// </summary>
    public int ShowRepair(BlockEntityAnvil anvil, CitizenRecord smith, int step)
    {
        if (!Config.ShowSmithingOnAnvil || AnvilWorkItemField == null) return 0;
        var piece = PackItems(smith).FirstOrDefault(IsBrokenToolPiece);
        if (piece == null || BrokenToolOf(piece) is not { } tool) return 0;
        string toolCode = tool.Collectible.Code.ToString();
        var kind = SmithKinds().FirstOrDefault(k => k.Key == toolCode && k.Recipe?.Voxels != null)
            ?? SmithKinds().FirstOrDefault(k => k.Piece.Collectible.Code.ToString() == toolCode && k.Recipe?.Voxels != null);
        if (kind?.Recipe?.Voxels is not { } recipeVoxels) return 0;
        if (anvil.WorkItemStack != null && !AnvilFreeFor(anvil, smith)) return 0;
        try
        {
            var goal = SmithPlanner.Goal(recipeVoxels);
            byte[,,]? start = null;
            if (piece.Attributes.GetBytes("voxels") is { } bytes)
            {
                try { start = BlockEntityAnvil.deserializeVoxels(bytes); } catch { start = null; }
            }
            if (start == null || start.GetLength(0) != 16 || start.GetLength(1) != 6 || start.GetLength(2) != 16)
            {
                // No shape saved with the piece: the head with a fifth of its metal gone, the same voxels every time.
                start = new byte[16, 6, 16];
                for (int x = 0; x < 16; x++)
                    for (int y = 0; y < 6; y++)
                        for (int z = 0; z < 16; z++)
                            if (goal[x, y, z] && (x * 31 + y * 17 + z * 7) % 5 != 0) start[x, y, z] = 1;
            }
            // What has to change: missing metal from the bottom up, then spare metal from the top down.
            var fixes = new List<(int X, int Y, int Z, byte To)>();
            for (int y = 0; y < 6; y++)
                for (int x = 0; x < 16; x++)
                    for (int z = 0; z < 16; z++)
                        if (goal[x, y, z] && start[x, y, z] != 1) fixes.Add((x, y, z, 1));
            for (int y = 5; y >= 0; y--)
                for (int x = 0; x < 16; x++)
                    for (int z = 0; z < 16; z++)
                        if (!goal[x, y, z] && start[x, y, z] != 0) fixes.Add((x, y, z, 0));
            int total = Math.Clamp(fixes.Count, 1, 200);
            if (anvil.WorkItemStack == null)
            {
                var shown = piece.Clone();
                shown.StackSize = 1;
                shown.Attributes.SetBool(AnvilShowMark, true);
                AnvilWorkItemField.SetValue(anvil, shown);
                anvilShowsCleared.Remove(anvil.Pos);
                anvil.rotation = 0;
            }
            var w = anvil.WorkItemStack!;
            w.Attributes.SetInt(AnvilShownBy, smith.CitizenId);
            w.Attributes.SetDouble(AnvilShownAt, sapi.World.Calendar.TotalHours);
            w.Attributes.SetBool(AnvilRealAttr, false);
            anvil.SelectedRecipeId = kind.Recipe.RecipeId;
            var now = (byte[,,])start.Clone();
            // A long mend does several voxels a strike so it stays within 200 strikes.
            int done = Math.Min(fixes.Count, (int)Math.Ceiling(step * fixes.Count / (double)total));
            // Never quite whole on the anvil: the last strike makes the tool.
            if (done >= fixes.Count) done = Math.Max(0, fixes.Count - 1);
            for (int i = 0; i < done; i++) now[fixes[i].X, fixes[i].Y, fixes[i].Z] = fixes[i].To;
            anvil.Voxels = now;
            anvil.MarkDirty(true);
            return total;
        }
        catch (Exception e)
        {
            Mod.Logger.Warning("[createacolony] [repair] could not show the mend on the anvil: " + e.Message);
            return 0;
        }
    }
}
