using System.Collections.Generic;
using System.Linq;
using CreateAColony.Colonies;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.GameContent;
using ItemMatch = System.Func<Vintagestory.API.Common.ItemStack, bool>;

namespace CreateAColony.Settlers;

/// <summary>
/// A craftsman works from a Primitive Craftsman's hut: it knaps flint and stones into tool heads at the hut
/// (see ColonyManager.Knapping.cs), then puts each head on a stick to make the finished stone tool. Stones
/// and sticks come from the hut storage, which couriers fill from the warehouse; what it makes goes to the
/// hut storage and on to the warehouse. A head is only knapped when the last one has been hafted.
/// </summary>
public class AiTaskSettlerCraftsman : AiTaskSettlerWorker
{
    enum Work { Knap, Haft }

    Work work;
    ColonyManager.KnapKind? kind;
    int strikes;
    /// <summary>The colony's Fast crafting switch, read at each plan (0.215.0).</summary>
    bool fast;
    /// <summary>Chips still to knock off the stone on the ground (0.215.0).</summary>
    int chipsLeft;

    public AiTaskSettlerCraftsman(EntityAgent entity, JsonObject taskConfig, JsonObject aiConfig) : base(entity, taskConfig, aiConfig) { }

    protected override string Job => Jobs.Craftsman;
    protected override string HutType => BuildingTypes.Craftsman;
    /// <summary>Tools first (bug 148: sticks asked for a spear went into wattle): knapping and hafting before the hut's recipes.</summary>
    /// <summary>
    /// 0.215.4 (test 6.1, Aaron): the most urgent thing comes first, knapped or crafted. Before, every knapping came
    /// before every recipe, so the Builder's packed dirt and reed chests waited behind arrowheads kept in stock.
    /// A stone already half knapped on the ground is finished first.
    /// </summary>
    protected override bool WorkBeforeRecipes(Colony colony, Building hut)
    {
        var m = manager!;
        if (!colony.FastCrafting && m.KnapSurfaceOf(hut) != null) return true;
        int knap = m.WantedKnapping(colony, hut, null).Select(k => m.MakeUrgency(colony, hut, k.Key)).DefaultIfEmpty(int.MaxValue).Min();
        if (knap == int.MaxValue) return false;
        int recipe = m.WantedRecipes(colony, hut, null).Select(k => m.MakeUrgency(colony, hut, k.Key)).DefaultIfEmpty(int.MaxValue).Min();
        return knap <= recipe;
    }
    protected override EnumTool Tool => EnumTool.Knife; // unused: knapping is done with a stone in hand
    protected override bool NeedsTool => false;
    protected override bool WorkNeedsTool => false;
    protected override ItemMatch Stock => _ => false;
    protected override float WorkSeconds => work == Work.Knap ? (fast ? manager!.Config.CraftsmanSecondsPerStrike : manager!.Config.StrikeSeconds) : manager!.Config.CraftsmanSecondsPerHaft;
    protected override bool StrikeWork => work == Work.Knap;

    /// <summary>It carries the stone, the head and the handle for what it is making.</summary>
    protected override bool AlsoKeeps(ItemStack stack) =>
        kind != null && (kind.IsStone(stack) || kind.IsHandle(stack) || (kind.Assembly != null && kind.IsPiece(stack)));

    protected override string WorkAnimation(ItemSlot? hand) => "interactstatic";

    protected override bool PlanWork(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage)
    {
        var m = manager!;
        fast = colony.FastCrafting;
        // A stone half knapped on the ground (0.215.0): the same craftsman finishes it first, while it has hands free.
        if (!fast && m.KnapSurfaceOf(hut) is { } surface && !IsUnreachable(surface.Pos) && m.KnapKindOnSurface(hut) is { } onGround)
        {
            kind = onGround;
            work = Work.Knap;
            SetStatus("craftsman-knapping");
            return GoWork(surface.Pos);
        }
        var wanted = m.WantedKnapping(colony, hut, citizen);
        if (kind != null && !wanted.Contains(kind))
        {
            kind = null;
            strikes = 0;
        }
        if (wanted.Count == 0)
        {
            SetStatus("craftsman-stocked");
            return false;
        }

        // The piece being knapped, while the stone for it is on hand.
        if (kind != null && strikes > 0 && m.PackCount(citizen, kind.IsStone) > 0) return Go(Work.Knap, hut, "craftsman-knapping");

        // Everything at once (0.208.1, Aaron): stone and handles for every tool it is to make are asked for now, not
        // one missing thing at a time.
        foreach (var want in wanted) AskForAll(colony, citizen, hut, storage, want);

        bool needsHandle = false;
        foreach (var want in wanted)
        {
            if (want.Assembly != null)
            {
                bool hasHead = m.PackCount(citizen, want.IsPiece) > 0;
                if (hasHead && m.HasHandles(citizen, want))
                {
                    kind = want;
                    return Go(Work.Haft, hut, "craftsman-hafting");
                }
                // The handle before the head, so heads do not pile up without sticks to finish them.
                if (FetchHandles(colony, citizen, hut, storage, want, out bool fetching))
                {
                    if (fetching)
                    {
                        kind = want;
                        return true;
                    }
                    needsHandle = true;
                    continue;
                }
                if (hasHead) continue;
                var headChest = storage.FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && want.IsPiece(s.Itemstack)));
                if (headChest != null && !m.PackFull(citizen))
                {
                    kind = want;
                    SetStatus("craftsman-fetching-head");
                    return FetchSupplies(headChest.Pos, want.IsPiece, 1);
                }
            }

            if (m.PackCount(citizen, want.IsStone) > 0)
            {
                kind = want;
                strikes = 0;
                // 0.215.0 (bug 8): the stone goes down on the ground and is knapped chip by chip, as a player does.
                if (!fast && m.FindKnapSpot(colony, hut) is { } spot && !IsUnreachable(spot))
                {
                    work = Work.Knap;
                    SetStatus("craftsman-knapping");
                    return GoWork(spot);
                }
                return Go(Work.Knap, hut, "craftsman-knapping");
            }
            int batch = System.Math.Clamp(m.CraftWant(colony, hut, want.Key) - m.KnapStock(colony, hut, want, citizen), 1, m.Config.CraftsmanBatch);
            var chest = storage.FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && want.IsStone(s.Itemstack)));
            if (chest != null && !m.PackFull(citizen))
            {
                kind = want;
                SetStatus("craftsman-fetching-stone");
                return FetchSupplies(chest.Pos, want.IsStone, batch);
            }
            if (m.CodeInWarehouse(colony, want.IsStone) is { } code)
            {
                m.EnsureCraftRequest(colony, hut, code, batch);
                SetStatus("craftsman-waiting-stone");
                return false;
            }
            // Bug 142: none in the colony at all, and he asked nobody. Ask for flint: the Gatherer picks it up when asked.
            if (entity.World.GetItem(new AssetLocation("game:flint")) is { } flint && want.IsStone(new ItemStack(flint)))
            {
                m.EnsureCraftRequest(colony, hut, "game:flint", batch);
                SetStatus("craftsman-waiting-stone");
                return false;
            }
        }
        SetStatus(needsHandle ? "craftsman-needs-handle" : "craftsman-needs-stone");
        return false;
    }

    /// <summary>
    /// Gets what the hafting takes that the craftsman lacks: from the hut storage, or by asking couriers.
    /// True when something is missing (fetching says whether it walks to get it).
    /// </summary>
    bool FetchHandles(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage, ColonyManager.KnapKind want, out bool fetching)
    {
        var m = manager!;
        fetching = false;
        bool missing = false;
        // 0.210.0: the extra parts of the better make (a feather for a flint arrow) are taken along when the hut has
        // them and asked for when the warehouse has them; never waited for.
        foreach (var (part, quantity) in want.BetterHandles)
        {
            ItemMatch fits = s => part.SatisfiesAsIngredient(s, false);
            if (want.Handles.Any(h => h.Part.Code?.Equals(part.Code) == true) || m.PackCount(citizen, fits) >= quantity) continue;
            var chest = storage.FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && fits(s.Itemstack)));
            if (chest != null && !m.PackFull(citizen))
            {
                SetStatus("craftsman-fetching-handle");
                fetching = FetchSupplies(chest.Pos, fits, quantity * m.Config.CraftsmanBatch);
                if (fetching) return true;
            }
            else if (m.CodeInWarehouse(colony, fits) is { } extra) m.EnsureCraftRequest(colony, hut, extra, quantity * m.Config.CraftsmanBatch);
        }
        foreach (var (part, quantity) in want.Handles)
        {
            ItemMatch fits = s => part.SatisfiesAsIngredient(s, false);
            int short_ = quantity - m.PackCount(citizen, fits);
            if (short_ <= 0) continue;
            missing = true;
            var chest = storage.FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && fits(s.Itemstack)));
            if (chest != null && !m.PackFull(citizen))
            {
                SetStatus("craftsman-fetching-handle");
                fetching = FetchSupplies(chest.Pos, fits, quantity * m.Config.CraftsmanBatch);
                return true;
            }
            string? code = m.CodeInWarehouse(colony, fits) ?? (part.Code is { } c && !c.Path.Contains('*') ? c.ToString() : null);
            if (code != null) m.EnsureCraftRequest(colony, hut, code, quantity * m.Config.CraftsmanBatch);
        }
        return missing;
    }

    /// <summary>Asks couriers (and so the Gatherer) for the stone and the handle parts of a tool that are not in the pack or the hut.</summary>
    void AskForAll(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage, ColonyManager.KnapKind want)
    {
        var m = manager!;
        int batch = System.Math.Clamp(m.CraftWant(colony, hut, want.Key) - m.KnapStock(colony, hut, want, citizen), 1, m.Config.CraftsmanBatch);
        bool hasHead = want.Assembly != null && (m.PackCount(citizen, want.IsPiece) > 0 || m.CountItems(storage, want.IsPiece) > 0);
        if (!hasHead && m.PackCount(citizen, want.IsStone) + m.CountItems(storage, want.IsStone) < batch)
        {
            string? stone = m.CodeInWarehouse(colony, want.IsStone)
                ?? (entity.World.GetItem(new AssetLocation("game:flint")) is { } flint && want.IsStone(new ItemStack(flint)) ? "game:flint" : null);
            if (stone != null) m.EnsureCraftRequest(colony, hut, stone, batch);
        }
        if (want.Assembly == null) return;
        foreach (var (part, quantity) in want.Handles)
        {
            ItemMatch fits = s => part.SatisfiesAsIngredient(s, false);
            int need = quantity * batch;
            if (m.PackCount(citizen, fits) + m.CountItems(storage, fits) >= need) continue;
            string? code = m.CodeInWarehouse(colony, fits) ?? (part.Code is { } c && !c.Path.Contains('*') ? c.ToString() : null);
            if (code != null) m.EnsureCraftRequest(colony, hut, code, need);
        }
    }

    bool Go(Work next, Building hut, string status)
    {
        work = next;
        SetStatus(status);
        return GoWork(hut.HutPos);
    }

    protected override void DoWork(Colony colony, CitizenRecord citizen, Building hut)
    {
        var m = manager!;
        if (kind == null) return;
        switch (work)
        {
            case Work.Knap:
                if (!fast && !target.Equals(hut.HutPos))
                {
                    chipsLeft = m.KnapStrike(colony, hut, citizen, kind, target);
                    if (chipsLeft < 0)
                    {
                        chipsLeft = 0;
                        MarkUnreachable(target);
                    }
                    break;
                }
                entity.World.PlaySoundAt(new AssetLocation("sounds/player/knap" + (entity.World.Rand.Next(2) + 1)), target.X + 0.5, target.Y + 0.5, target.Z + 0.5, null, true, 16);
                if (++strikes < m.Config.CraftsmanStrikes) break;
                strikes = 0;
                m.FinishKnapping(colony, hut, citizen, kind);
                break;
            case Work.Haft:
                entity.World.PlaySoundAt(new AssetLocation("sounds/player/build"), target.X + 0.5, target.Y + 0.5, target.Z + 0.5, null, true, 16);
                m.Haft(colony, hut, citizen, kind);
                break;
        }
    }

    protected override string DescribeWork() => kind == null ? Lang.Get("createacolony:activity-craftsman-idle")
        : work == Work.Haft ? Lang.Get("createacolony:activity-craftsman-haft", kind.Sample.GetName())
        : !fast && chipsLeft > 0 ? Lang.Get("createacolony:activity-craftsman-chips", kind.Piece.GetName(), chipsLeft)
        : Lang.Get("createacolony:activity-craftsman-knap", kind.Piece.GetName(), strikes, manager?.Config.CraftsmanStrikes ?? 0);
}
