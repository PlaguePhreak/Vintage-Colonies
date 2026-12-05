using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CreateAColony.Colonies;

/// <summary>
/// The beekeeper sets Langstroth hives up itself (0.214.0, Aaron's answers after test 5), when its Apiary's hive type
/// is Langstroth: the Sawmill makes the base, supers, brood top, frames and Frame Rack from waxed sides (which the
/// Tanner soaks), the beekeeper makes frame liners from waxed linen. It sets the base on a Beehive marker (or a fitting
/// spot), puts a super on it, makes a brood box from an empty super and the brood top with the bees of a skep (never
/// the last colony) and puts it on top. More supers go in as the hive fills. Stacking uses From Golden Combs' own
/// methods by name; if that fails, the beekeeper sets the part down beside the hive for a player to stack by hand.
/// </summary>
public partial class ColonyManager
{
    static bool IsLangPart(ItemStack? s, string first) => s?.Collectible?.Code?.Domain == GoldenCombsModId && s.Collectible.FirstCodePart() == first;
    public static bool IsLangBase(ItemStack? s) => IsLangPart(s, "langstrothbase");
    public static bool IsLangSuper(ItemStack? s) => IsLangPart(s, "langstrothsuper");
    public static bool IsBroodTop(ItemStack? s) => IsLangPart(s, "langstrothbroodtop");
    public static bool IsFrameRack(ItemStack? s) => IsLangPart(s, "framerack");
    public static bool IsEmptyFrame(ItemStack? s) => IsBeeFrame(s) && s!.Collectible.Variant["harvestable"] == "empty";
    public static bool IsWaxedLinen(ItemStack? s) => s?.Collectible?.Code?.Domain == "game" && s.Collectible.Code.Path.StartsWith("linen-waxed");

    /// <summary>True when the Apiary's beekeeper sets up Langstroth hives itself: its hive type is Langstroth.</summary>
    public bool BuildsLangstroth(Building hut) => Config.ApiaryBuildsLangstroth && GoldenCombs && hut.HiveType == "langstroth" && ApiaryFillsLangstroth(hut);

    /// <summary>
    /// The wood the Apiary's Langstroth hives are made of: picked once, the planks the warehouse has most of (that From
    /// Golden Combs makes sides of), else the logs, else oak.
    /// </summary>
    public string HiveWood(Colony colony, Building hut)
    {
        bool Ok(string w) => !string.IsNullOrEmpty(w) && sapi.World.GetItem(new AssetLocation(GoldenCombsModId, "langstrothside-" + w)) != null;
        if (Ok(hut.HiveWood)) return hut.HiveWood;
        var stacks = WarehouseContainers(colony).SelectMany(c => c.Inventory).Where(s => !s.Empty).Select(s => s.Itemstack!).ToList();
        string? Most(string first, string group) => stacks.Where(s => s.Collectible.Code.Domain == "game" && s.Collectible.FirstCodePart() == first)
            .GroupBy(s => s.Collectible.Variant[group] ?? "").Where(g => Ok(g.Key)).OrderByDescending(g => g.Sum(s => s.StackSize)).FirstOrDefault()?.Key;
        string wood = Most("plank", "wood") ?? Most("log", "wood") ?? (Ok("oak") ? "oak" : "pine");
        hut.HiveWood = wood;
        MarkDirty(colony);
        return wood;
    }

    /// <summary>The code of a Langstroth part of this wood: base, super, broodtop, frame or rack.</summary>
    public static string LangCode(string part, string w) => GoldenCombsModId + ":" + part switch
    {
        "base" => $"langstrothbase-{w}-{w}-east",
        "super" => $"langstrothsuper-closed-{w}-{w}-east",
        "broodtop" => $"langstrothbroodtop-{w}-{w}",
        "frame" => $"beeframe-{w}-empty",
        _ => $"framerack-{w}-{w}-east"
    };

    /// <summary>
    /// For a Sawmill making a Langstroth part: the waxed sides it takes, of the part's wood, so the sawyer can ask for
    /// them even when there are none anywhere yet. Null for other things.
    /// </summary>
    public (string Code, int Count)? LangstrothSidesWanted(SawKind kind, int batches)
    {
        var c = kind.Sample.Collectible;
        if (c.Code.Domain != GoldenCombsModId || c.Variant["primary"] is not { } wood || kind.Recipes.FirstOrDefault() is not { } r) return null;
        int n = r.Inputs.Where(i => i.Part.Code?.Domain == GoldenCombsModId && FirstPart(i.Part.Code) == "langstrothside").Sum(i => i.Quantity);
        string code = GoldenCombsModId + ":langstrothside-" + wood;
        if (n <= 0 || sapi.World.GetItem(new AssetLocation(code)) == null) return null;
        return (code, n * Math.Max(1, batches));
    }

    /// <summary>Sets a Langstroth base the beekeeper carries down at the spot. False if the spot is taken or it carries none.</summary>
    public bool SetLangstrothBase(Colony colony, Building hut, CitizenRecord citizen, BlockPos pos)
    {
        var ba = sapi.World.BlockAccessor;
        var here = ba.GetBlock(pos);
        if (here.Id != 0 && here.Replaceable < 6000) return false;
        var stack = TakeFromPack(colony, citizen, IsLangBase, 1);
        if (stack?.Block == null) return false;
        // It faces away from the Apiary, so the entrance is not at the hut.
        string side = BlockFacing.HorizontalFromAngle((float)Math.Atan2(pos.X - hut.HutPos.X, pos.Z - hut.HutPos.Z)).Code;
        var block = sapi.World.GetBlock(stack.Block.CodeWithVariant("side", side)) ?? stack.Block;
        try
        {
            ba.SetBlock(block.BlockId, pos);
            ba.MarkBlockDirty(pos);
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[createacolony] Could not set a Langstroth base at {0}: {1}", pos, e.Message);
            AddToPack(colony, citizen, stack);
            return false;
        }
        Diary(citizen, "set a Langstroth hive base down");
        sapi.Logger.Notification("[createacolony] [bees] {0} set a Langstroth base down at {1}", citizen.Name, pos);
        sapi.World.PlaySoundAt(new AssetLocation("sounds/block/planks"), pos.X + 0.5, pos.Y + 0.5, pos.Z + 0.5, null);
        ForgetApiaryScan(hut);
        return true;
    }

    /// <summary>Sets a Frame Rack the beekeeper carries down at the spot.</summary>
    public bool SetFrameRack(Colony colony, Building hut, CitizenRecord citizen, BlockPos pos)
    {
        var ba = sapi.World.BlockAccessor;
        var here = ba.GetBlock(pos);
        if (here.Id != 0 && here.Replaceable < 6000) return false;
        var stack = TakeFromPack(colony, citizen, IsFrameRack, 1);
        if (stack?.Block == null) return false;
        try
        {
            ba.SetBlock(stack.Block.BlockId, pos);
            ba.MarkBlockDirty(pos);
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[createacolony] Could not set a Frame Rack at {0}: {1}", pos, e.Message);
            AddToPack(colony, citizen, stack);
            return false;
        }
        Diary(citizen, "set a Frame Rack down");
        ForgetApiaryScan(hut);
        return true;
    }

    /// <summary>Cuts frame liners from a waxed linen the beekeeper carries with the knife in its hand, as at the crafting grid (5 a linen).</summary>
    public bool MakeFrameLiners(Colony colony, Building hut, CitizenRecord citizen, EntityAgent keeper, ItemSlot? knife)
    {
        if (knife == null || !IsKnife(knife.Itemstack)) return false;
        if (sapi.World.GetItem(new AssetLocation(GoldenCombsModId, "frameliner")) is not { } liner) return false;
        if (TakeFromPack(colony, citizen, IsWaxedLinen, 1) == null) return false;
        var made = new ItemStack(liner, 5);
        AddToPack(colony, citizen, made, false);
        if (made.StackSize > 0) StoreHarvest(colony, hut, citizen, new[] { made }, hut.HutPos);
        WearTool(keeper, knife);
        AddStat(hut, "liners", 5);
        Diary(citizen, "cut 5 frame liners from waxed linen");
        return true;
    }

    /// <summary>
    /// Puts a super the beekeeper carries on a hive: on a bare base it starts the stack (as when a player puts a super on
    /// the base); on a hive with its brood box it lifts the brood box off, puts the super in and the brood box back on top.
    /// When that fails the super is set down beside the hive for a player.
    /// </summary>
    public bool AddLangstrothSuper(Colony colony, Building hut, CitizenRecord citizen, BlockPos pos)
    {
        var ba = sapi.World.BlockAccessor;
        var super = TakeFromPack(colony, citizen, IsLangSuper, 1);
        if (super == null) return false;
        var here = ba.GetBlock(pos);
        // 0.214.2 (review W7): what to put back if From Golden Combs fails part way: the base, and a brood box lifted off.
        bool baseSwapped = false;
        ItemStack? brood = null;
        ItemSlot? broodFrom = null;
        try
        {
            if (here.FirstCodePart() == "langstrothbase")
            {
                var baseStack = here.OnPickBlock(sapi.World, pos);
                string side = here.Variant["side"] ?? "east";
                var stackBlock = sapi.World.GetBlock(new AssetLocation(GoldenCombsModId, "langstrothstack-two-" + side));
                if (stackBlock == null) throw new InvalidOperationException("no langstrothstack-two-" + side);
                ba.SetBlock(stackBlock.BlockId, pos);
                baseSwapped = true;
                var be = ba.GetBlockEntity(pos) as BlockEntityContainer;
                if (be == null || FgcMethod(be, "InitializePut") is not { } init) throw new InvalidOperationException("no InitializePut");
                var slot = new DummySlot(super);
                init.Invoke(be, new object[] { baseStack, slot });
                if (be.Inventory[0].Empty || be.Inventory[1].Empty) throw new InvalidOperationException("the stack did not take the super");
                baseSwapped = false;
            }
            else
            {
                var stacks = LangstrothStacks(pos);
                if (stacks.Count == 0 || FgcMethod(stacks[0], "ReceiveSuper") is not { } receive) throw new InvalidOperationException("no hive or no ReceiveSuper");
                // The brood box comes off the top first.
                var top = stacks[stacks.Count - 1];
                var last = top.Inventory.LastOrDefault(s => !s.Empty);
                if (last?.Itemstack?.Block?.FirstCodePart() == "langstrothbrood")
                {
                    brood = last.TakeOutWhole();
                    broodFrom = last;
                    top.MarkDirty(true);
                }
                var superSlot = new DummySlot(super);
                receive.Invoke(stacks[0], new object[] { superSlot });
                if (brood != null)
                {
                    var broodSlot = new DummySlot(brood);
                    receive.Invoke(stacks[0], new object[] { broodSlot });
                    if (!broodSlot.Empty)
                    {
                        // Put back where it was, so the bees are not lost.
                        last!.Itemstack = broodSlot.Itemstack;
                        last.MarkDirty();
                    }
                    brood = null;
                }
                if (!superSlot.Empty) throw new InvalidOperationException("the stack did not take the super");
            }
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[createacolony] [bees] Could not put a super on the Langstroth hive at {0}: {1}", pos, e.InnerException?.Message ?? e.Message);
            // The base goes back as it was, and a brood box lifted off goes back on, so neither the base nor the bees are lost.
            if (baseSwapped) ba.SetBlock(here.BlockId, pos);
            if (brood != null && broodFrom != null && broodFrom.Empty)
            {
                broodFrom.Itemstack = brood;
                broodFrom.MarkDirty();
            }
            else if (brood != null) LangPartByHand(colony, hut, citizen, brood, pos);
            LangPartByHand(colony, hut, citizen, super, pos);
            return false;
        }
        FinishLangstroth(pos);
        Diary(citizen, "put a super on a Langstroth hive");
        sapi.Logger.Notification("[createacolony] [bees] {0} put a super on the Langstroth hive at {1}", citizen.Name, pos);
        AddStat(hut, "supers");
        ForgetApiaryScan(hut);
        return true;
    }

    /// <summary>
    /// Makes a brood box from an empty super and a brood top the beekeeper carries, with the bees of a skep it carries
    /// (the skep goes with them, as when a player does it), and puts it on top of the hive.
    /// </summary>
    public bool AddLangstrothBrood(Colony colony, Building hut, CitizenRecord citizen, BlockPos pos)
    {
        var stacks = LangstrothStacks(pos);
        if (stacks.Count == 0 || FgcMethod(stacks[0], "ReceiveSuper") is not { } receive) return false;
        if (PackCount(citizen, IsLangSuper) == 0 || PackCount(citizen, IsBroodTop) == 0 || PackCount(citizen, IsColonySkepStack) == 0) return false;
        var super = TakeFromPack(colony, citizen, IsLangSuper, 1)!;
        var top = TakeFromPack(colony, citizen, IsBroodTop, 1);
        var skep = TakeFromPack(colony, citizen, IsColonySkepStack, 1);
        void GiveBack()
        {
            AddToPack(colony, citizen, super);
            if (top != null) AddToPack(colony, citizen, top);
            if (skep != null) AddToPack(colony, citizen, skep);
        }
        if (top == null || skep == null || super.Block == null)
        {
            GiveBack();
            return false;
        }
        string p = super.Block.Variant["primary"] ?? "aged", a = super.Block.Variant["accent"] ?? "aged";
        var broodBlock = sapi.World.GetBlock(new AssetLocation(GoldenCombsModId, $"langstrothbrood-populated-{p}-{a}-east"));
        if (broodBlock == null)
        {
            GiveBack();
            return false;
        }
        var slot = new DummySlot(new ItemStack(broodBlock));
        try
        {
            receive.Invoke(stacks[0], new object[] { slot });
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[createacolony] [bees] Could not put a brood box on the Langstroth hive at {0}: {1}", pos, e.InnerException?.Message ?? e.Message);
        }
        if (!slot.Empty)
        {
            // Stacking failed (Aaron: the beekeeper places the parts): the super and brood top are set down for a player,
            // the bees stay in their skep.
            AddToPack(colony, citizen, skep);
            LangPartByHand(colony, hut, citizen, super, pos);
            LangPartByHand(colony, hut, citizen, top, pos);
            return false;
        }
        FinishLangstroth(pos);
        Diary(citizen, "made a brood box with the bees of a skep and put it on a Langstroth hive");
        sapi.Logger.Notification("[createacolony] [bees] {0} put a brood box with bees on the Langstroth hive at {1}", citizen.Name, pos);
        AddStat(hut, "brood");
        ForgetApiaryScan(hut);
        return true;
    }

    /// <summary>After a change: the stack blocks get their right size, the frames are counted and the hive starts working once it is whole.</summary>
    void FinishLangstroth(BlockPos pos)
    {
        var stacks = LangstrothStacks(pos);
        if (stacks.Count == 0) return;
        foreach (var be in stacks)
        {
            try
            {
                FgcMethod(be, "UpdateStackSize")?.Invoke(be, null);
            }
            catch (Exception)
            {
                // Only the look of the stack.
            }
        }
        stacks = LangstrothStacks(pos);
        if (stacks.Count == 0) return;
        var bottom = stacks[0];
        try
        {
            bool was = FgcMethod(bottom, "isHiveActive")?.Invoke(bottom, null) is true;
            FgcMethod(bottom, "UpdateOnNeighborBreak")?.Invoke(bottom, null);
            bool now = FgcMethod(bottom, "isHiveActive")?.Invoke(bottom, null) is true;
            if (now && !was)
            {
                // Saved and read back, as after a restart, so the hive also hears about pollination near it.
                var tree = new TreeAttribute();
                bottom.ToTreeAttributes(tree);
                bottom.FromTreeAttributes(tree, sapi.World);
            }
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[createacolony] [bees] Could not start the Langstroth hive at {0}: {1}", pos, e.InnerException?.Message ?? e.Message);
        }
        RefreshLangstroth(stacks);
    }

    /// <summary>A part the beekeeper could not stack: set down beside the hive for a player to stack by hand, or kept at the hut.</summary>
    void LangPartByHand(Colony colony, Building hut, CitizenRecord citizen, ItemStack part, BlockPos hive)
    {
        var ba = sapi.World.BlockAccessor;
        if (part.Block != null && SkepSpot(colony, hive, 1, 3, 2, 2) is { } spot)
        {
            try
            {
                ba.SetBlock(part.Block.BlockId, spot);
                ba.MarkBlockDirty(spot);
                LogEvent(colony, "event-langstroth-by-hand", citizen.Name, part.GetName());
                Diary(citizen, $"could not stack {part.GetName()}, set it down by the hive for a player");
                return;
            }
            catch (Exception)
            {
                // Kept at the hut below.
            }
        }
        StoreHarvest(colony, hut, citizen, new[] { part }, hive);
        LogEvent(colony, "event-langstroth-by-hand", citizen.Name, part.GetName());
    }
}
