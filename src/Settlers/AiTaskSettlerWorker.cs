using System.Collections.Generic;
using System.Linq;
using CreateAColony.Colonies;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;
using ItemMatch = System.Func<Vintagestory.API.Common.ItemStack, bool>;

namespace CreateAColony.Settlers;

/// <summary>
/// The working day of a settler who gathers from the land around its hut (forester, farmer). It needs
/// a chest at its hut and its tool; without a tool it asks couriers for one and waits. Then it walks
/// from job to job, carrying what it gathers, and takes it to the hut chest when its inventory is full
/// or there is nothing left to do. It keeps its tool and a stock of seeds; couriers take the rest.
/// </summary>
public abstract class AiTaskSettlerWorker : SettlerTaskBase
{
    const long IdleRetryMs = 5_000;
    protected const long WaitRetryMs = 15_000;
    /// <summary>A spot that could not be reached is left alone for this long.</summary>
    const long UnreachableForgetMs = 300_000;
    /// <summary>A work spot it could not get to is left for about a game day (bugs 139, 145: Cecily kept picking places she couldn't reach).</summary>
    const long WorkUnreachableForgetMs = 2_400_000;
    /// <summary>If no path gets closer, a worker still works on things this close.</summary>
    const float StretchRange = 5f;

    protected enum Step { FetchTool, FetchSupplies, Deposit, Work }

    protected Step step;
    protected BlockPos target = new BlockPos(0);
    /// <summary>How close the worker must stand to work on the target.</summary>
    protected float workRange = 2.5f;
    protected long nextSearchMs;
    long nextToolTidyMs, nextBetterToolMs;
    ItemMatch? toolFetchMatch;
    protected int hutId;
    bool walking;
    float workTime;
    string? workAnim;
    ItemMatch supplyMatch = _ => false;
    int supplyWant;
    string? supplyName;
    readonly Dictionary<BlockPos, long> unreachable = new();
    /// <summary>A thing from the hut's Crafting recipes tab being made now (the Work step crafts it), or null for the job's own work.</summary>
    ColonyManager.SawKind? craftKind;
    ColonyManager.SawRecipe? craftRecipe;
    /// <summary>The Work step picks up a loose block by hand (0.215.0, bug 2), not the job's own work.</summary>
    bool pickingLoose;

    protected AiTaskSettlerWorker(EntityAgent entity, JsonObject taskConfig, JsonObject aiConfig) : base(entity, taskConfig, aiConfig) { }

    protected abstract string Job { get; }
    protected abstract string HutType { get; }
    protected abstract EnumTool Tool { get; }
    /// <summary>The seeds this job keeps a stock of in its inventory.</summary>
    protected abstract ItemMatch Stock { get; }
    protected abstract float WorkSeconds { get; }
    /// <summary>True while the work is strike-by-strike crafting (smithing, knapping, clay forming, mending at the anvil).</summary>
    protected virtual bool StrikeWork => false;

    /// <summary>Picks the next thing to work on (calling GoWork or FetchSupplies) and sets the hut status. False when there is nothing.</summary>
    protected abstract bool PlanWork(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage);

    /// <summary>Does the work at the target once the work time is up.</summary>
    protected abstract void DoWork(Colony colony, CitizenRecord citizen, Building hut);

    /// <summary>What the settler is working on, for the settler window.</summary>
    protected abstract string DescribeWork();

    /// <summary>
    /// Work that comes before taking things to the hut storage, such as a cook putting what it cooked on the
    /// kitchen shelves. Calls GoWork and returns true when there is some.
    /// </summary>
    protected virtual bool PlanFirst(Colony colony, CitizenRecord citizen, Building hut) => false;

    /// <summary>
    /// Work the job can do by hand while it waits for its tool (0.215.0, test 6, bug 3): calls GoWork and returns true
    /// when there is some. Nothing by default.
    /// </summary>
    protected virtual bool PlanWithoutTool(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage) => false;

    /// <summary>
    /// True when the job's own work comes before the Crafting recipes tab: a Tailor mends first unless its
    /// Priorities tab puts something to make ahead of mending.
    /// </summary>
    protected virtual bool WorkBeforeRecipes(Colony colony, Building hut) => false;

    /// <summary>For a hut whose workers each have their own kind of work (a Prospector's Hut): true when this task is that work.</summary>
    protected virtual bool ForRole(int role) => true;

    /// <summary>Other things the worker keeps in its inventory instead of taking them to the hut.</summary>
    protected virtual bool AlsoKeeps(ItemStack stack) => false;

    /// <summary>The tool to hold for the work at hand; the job's own tool unless the job picks per task (diggers: shovel or pickaxe).</summary>
    protected virtual bool WantsInHand(ItemStack? stack) => IsToolStack(stack);

    /// <summary>Where to walk for the current target; the ground beside it unless a job says otherwise.</summary>
    protected virtual Vec3d WalkGoal() => target.ToVec3d().Add(0.5, 0, 0.5);

    /// <summary>False for a job that works by hand and has no tool to fetch (the potter).</summary>
    /// <summary>True to stop a walk that is under way and plan again; asked every tick while walking.</summary>
    protected virtual bool CutWalkShort() => false;

    protected virtual bool NeedsTool => true;

    /// <summary>True when the current work is done with the tool in hand, false when it is done bare-handed.</summary>
    protected virtual bool WorkNeedsTool => true;

    /// <summary>True for the job's tool; most jobs go by tool type, the prospector by the prospecting pick itself.</summary>
    protected virtual bool IsToolStack(ItemStack? stack) => ColonyManager.ToolFits(stack, Tool, 0);

    /// <summary>Asks couriers to bring the job's tool to the hut.</summary>
    /// <summary>The work status shown while the worker has no tool.</summary>
    protected virtual string NeedsToolStatus => "needs-tool-" + Tool.ToString().ToLowerInvariant();

    protected virtual void RequestTool(Colony colony, Building hut) => manager!.EnsureToolRequest(colony, hut, hut, new ColonyManager.ToolNeed(Tool, 0));

    /// <summary>True when the worker can work on the target from where it stands, without walking.</summary>
    protected virtual bool CloseEnough() => entity.Pos.XYZ.DistanceTo(target.ToVec3d().Add(0.5, 0.5, 0.5)) <= workRange + 0.5;

    /// <summary>
    /// An animal the work is aimed at (0.215.6, bug 28): while the blow or the draw goes on, the worker keeps
    /// facing it, walks after it, and gives the swing up once it is CancelBeyond blocks out of reach.
    /// </summary>
    protected virtual Vintagestory.API.Common.Entities.Entity? MovingTarget => null;
    /// <summary>Walks after the moving target while working (a swing); false stands to aim (a bow).</summary>
    protected virtual bool FollowWhileWorking => true;
    protected virtual float CancelBeyond => 2f;
    bool workFollowing;
    long followSetMs;

    /// <summary>
    /// Face the moving target and keep up with it mid-swing. False: it got away, the swing is given up.
    /// </summary>
    bool TrackMovingTarget()
    {
        if (MovingTarget is not { Alive: true } e) return true;
        double dx = e.Pos.X - entity.Pos.X, dz = e.Pos.Z - entity.Pos.Z;
        float yaw = (float)System.Math.Atan2(dx, dz);
        entity.Pos.Yaw = yaw;
        if (entity is EntityAgent agent) agent.BodyYaw = yaw;
        double dist = entity.Pos.DistanceTo(e.Pos.XYZ);
        if (dist > workRange + CancelBeyond) return false;
        if (FollowWhileWorking && dist > workRange - 0.3)
        {
            long now = entity.World.ElapsedMilliseconds;
            // The animal keeps moving: aim the walk at where it is now, once a second.
            if (!workFollowing || now - followSetMs > 1000)
            {
                WalkTo(e.Pos.XYZ, System.Math.Max(0.8f, workRange - 0.5f));
                followSetMs = now;
            }
            workFollowing = true;
            KeepWalking();
        }
        else if (workFollowing)
        {
            StopWalking();
            workFollowing = false;
        }
        return true;
    }

    void EndWorkFollowing()
    {
        if (!workFollowing) return;
        StopWalking();
        workFollowing = false;
    }

    /// <summary>What a player would play for the current work.</summary>
    protected virtual string WorkAnimation(ItemSlot? hand) =>
        hand?.Itemstack?.Collectible.GetHeldTpHitAnimation(hand, entity) ?? "breakhand";

    public override bool ShouldExecute()
    {
        if (manager == null || entity.World.ElapsedMilliseconds < nextSearchMs) return false;
        nextSearchMs = entity.World.ElapsedMilliseconds + IdleRetryMs;
        return Plan();
    }

    bool Plan()
    {
        var colony = Colony;
        var citizen = Citizen;
        if (colony == null || citizen == null || citizen.JobCode != Job || !ForRole(citizen.WorkRole)) return false;
        if (manager!.IsBrokenDown(citizen)) return false; // too unhappy to work
        craftRecipe = null;
        pickingLoose = false;

        var hut = manager!.EnsureWorkplace(colony, citizen, HutType);
        if (hut == null) return false;
        hutId = hut.BuildingId;

        var storage = manager.HutStorage(colony, hut).Cast<BlockEntityContainer>().ToList();
        if (storage.Count == 0)
        {
            // Right after the world loads the hut's chests are not loaded yet (note 79): not a fault.
            bool loading = entity.World.ElapsedMilliseconds < 120_000 || entity.World.BlockAccessor.GetChunkAtBlockPos(hut.HutPos) == null;
            SetStatus(loading ? "getting-ready" : "no-hut-chest");
            return Wait();
        }

        // Makers carry only what their job uses (0.209.0, bug 182): tools left on the tool bar go into the pack, and
        // from there to the hut storage with the next deposit.
        if (Jobs.MakesTools(Job) && entity.World.ElapsedMilliseconds >= nextToolTidyMs)
        {
            nextToolTidyMs = entity.World.ElapsedMilliseconds + 60_000;
            var recipeTools = manager.HutRecipeKinds(colony, hut.Type).SelectMany(k => k.Recipes).SelectMany(r => new[] { r.Tool, r.Tool2 }).Where(t => t != null).ToList();
            manager.ClearUnusedTools(colony, citizen, s => IsMyTool(s) || AlsoKeeps(s) || IsRecipeTool(s) || recipeTools.Any(t => t!.SatisfiesAsIngredient(s, false)));
        }

        if (PlanFirst(colony, citizen, hut)) return true;

        // Hands full: take the harvest home first.
        if (CanDeposit && manager.PackFull(citizen) && HasSurplus(citizen)) return Go(Step.Deposit, storage[0].Pos);
        // Passing the hut: drop off what it does not need (a harvest, things picked up) on the way.
        int near = manager.Config.DepositNearHut;
        if (near > 0 && CanDeposit && HasSurplus(citizen) && storage[0].Pos.DistanceSqTo(entity.Pos.X, entity.Pos.Y, entity.Pos.Z) < near * near)
        {
            return Go(Step.Deposit, storage[0].Pos);
        }

        if (NeedsTool && !HasTool(citizen))
        {
            var toolChest = storage.FirstOrDefault(c => c.Inventory.Any(s => IsToolStack(s.Itemstack)))
                // Not in the hut: one in the Town Hall's storage or the warehouse is fetched by the worker (0.201.0).
                ?? manager.SpareToolChest(colony, s => IsToolStack(s), hut);
            toolFetchMatch = null;
            if (toolChest != null) return Go(Step.FetchTool, toolChest.Pos);
            if (CanDeposit && HasSurplus(citizen)) return Go(Step.Deposit, storage[0].Pos);
            // The colony's starting kit, handed out once per tool.
            if (manager.GiveStarterTool(colony, citizen, Tool, 0)) return Wait();
            RequestTool(colony, hut);
            // 0.215.0 (test 6, bug 3): work a job can do by hand meanwhile (a Forester breaks leaves for sticks and seeds).
            if (PlanWithoutTool(colony, citizen, hut, storage)) return true;
            SetStatus(NeedsToolStatus);
            return Wait();
        }

        // A stone tool and a metal one waiting in a chest (0.213.0, the Smelter replaces flint tools): go and take it.
        if (NeedsTool && manager.Config.SmelterReplacesFlint && entity.World.ElapsedMilliseconds >= nextBetterToolMs && !manager.PackFull(citizen))
        {
            nextBetterToolMs = entity.World.ElapsedMilliseconds + 60_000;
            var mine = new[] { Hand?.Itemstack }.Concat(manager.CarriedItems(citizen)).Where(s => IsToolStack(s)).ToList();
            if (mine.Count > 0 && !mine.Any(ColonyManager.IsMetalTool))
            {
                bool Better(ItemStack s) => IsToolStack(s) && ColonyManager.IsMetalTool(s);
                var better = manager.MetalToolChest(colony, Better);
                if (better != null)
                {
                    toolFetchMatch = Better;
                    return Go(Step.FetchTool, better.Pos);
                }
            }
        }

        // Fresh start (0.214.0, Aaron: "when they return home, they try to do work closer to home before going out
        // far"): first a pass where far targets count as out of reach, then the full range.
        if (manager.FreshNearHome(citizen))
        {
            bool found;
            manager.NearHomePass(citizen);
            try { found = PlanJob(colony, citizen, hut, storage); }
            finally { manager.NearHomePass(null); }
            if (found) return true;
            manager.EndFreshNearHome(citizen);
        }
        if (PlanJob(colony, citizen, hut, storage)) return true;

        // 0.215.0 (test 6, bug 2, Aaron): waiting for loose sticks, flint or stones the hut asked for that lie nearby,
        // the worker picks them up itself, as a player would.
        if (manager.LooseSpotFor(colony, hut, citizen, entity, IsUnreachable) is { } loose)
        {
            pickingLoose = true;
            workRange = 2.5f;
            SetStatus("picking-up-loose");
            return GoWork(loose);
        }

        // Nothing left to do: bring the harvest home and wait for things to grow.
        if (CanDeposit && HasSurplus(citizen)) return Go(Step.Deposit, storage[0].Pos);
        return Wait();
    }

    bool PlanJob(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage)
    {
        if (WorkBeforeRecipes(colony, hut))
        {
            if (PlanWork(colony, citizen, hut, storage)) return true;
            if (PlanRecipe(colony, citizen, hut, storage)) return true;
        }
        else
        {
            if (PlanRecipe(colony, citizen, hut, storage)) return true;
            if (PlanWork(colony, citizen, hut, storage)) return true;
        }
        return false;
    }

    /// <summary>
    /// The hut's Crafting recipes tab (ColonyManager.HutRecipes.cs): when the colony is short of something
    /// set there, the worker crafts it at the hut if it carries what it takes, or fetches that from the hut
    /// storage. If it is only in the warehouse, couriers are asked for it and the job's own work goes on.
    /// </summary>
    bool PlanRecipe(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage)
    {
        var m = manager!;
        craftKind = null;
        if (!m.HasHutRecipes(hut.Type)) return false;
        var wanted = m.WantedRecipes(colony, hut, citizen);
        if (wanted.Count == 0) return false;

        foreach (var want in wanted)
        {
            var ready = want.Recipes.FirstOrDefault(r => r.Station == null && m.HasRecipeInputs(citizen, r, Hand?.Itemstack));
            if (ready == null) continue;
            craftKind = want;
            craftRecipe = ready;
            workRange = 2.5f;
            SetStatus("recipes-crafting");
            return GoWork(hut.HutPos);
        }

        foreach (var want in wanted)
        {
            int batches = System.Math.Clamp((m.RecipeWant(colony, hut, want.Key) - m.RecipeStock(colony, hut, want, citizen)) / System.Math.Max(1, want.Sample.StackSize) + 1,
                1, m.Config.HutRecipeBatch);
            foreach (var r in want.Recipes)
            {
                if (r.Station != null) continue; // the cook makes these at the station (AiTaskSettlerCook.PlanStation)
                // A recipe a player taught the hut: the worker gets the tool it takes from the hut storage, or asks couriers for one.
                if (r.CustomId != 0 && FetchTaughtTool(colony, citizen, hut, storage, want, r)) return true;
                // The tool must be carried already; the worker never fetches one just for a game recipe.
                if (!m.CarriesTool(citizen, r.Tool, Hand?.Itemstack) || !m.CarriesTool(citizen, r.Tool2, Hand?.Itemstack)) continue;
                // Bug 180 (0.209.0): only fetch when pack and hut storage together hold every input for at least one
                // batch. With 4 soil for a 6-soil recipe the Craftsman fetched 4, could not craft, put them back and
                // fetched them again, 11089 times. Less than a batch counts as missing and is asked for below.
                int can = batches;
                foreach (var (part, quantity) in r.Inputs)
                {
                    ItemMatch fits = s => part.SatisfiesAsIngredient(s, false);
                    can = System.Math.Min(can, (m.PackCount(citizen, fits) + m.CountItems(storage, fits)) / System.Math.Max(1, quantity));
                }
                if (can < 1) continue;
                foreach (var (part, quantity) in r.Inputs)
                {
                    ItemMatch fits = s => part.SatisfiesAsIngredient(s, false);
                    int missing = quantity * can - m.PackCount(citizen, fits);
                    if (missing <= 0) continue;
                    var chest = storage.FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && fits(s.Itemstack)));
                    if (chest == null || m.PackFull(citizen)) continue;
                    craftKind = want;
                    SetStatus("recipes-fetching");
                    return FetchSupplies(chest.Pos, fits, missing);
                }
            }
            // 0.215.0 (test 6, bug 7, Aaron): an input the hut makes itself is made here, never asked for. The Forester's Hut
            // asked couriers for firewood for its sticks while it splits firewood from logs itself.
            foreach (var r in want.Recipes)
            {
                if (r.Station != null) continue;
                foreach (var (part, quantity) in r.Inputs)
                {
                    ItemMatch fits = s => part.SatisfiesAsIngredient(s, false);
                    if (m.PackCount(citizen, fits) + m.CountItems(storage, fits) >= quantity) continue;
                    if (m.OwnMakeFor(colony, hut, fits) is not { } inner || inner == want) continue;
                    var innerReady = inner.Recipes.FirstOrDefault(ir => ir.Station == null && m.HasRecipeInputs(citizen, ir, Hand?.Itemstack));
                    if (innerReady != null)
                    {
                        craftKind = inner;
                        craftRecipe = innerReady;
                        workRange = 2.5f;
                        SetStatus("recipes-crafting");
                        return GoWork(hut.HutPos);
                    }
                    // Its inputs in the hut storage: fetch them, then make it.
                    foreach (var ir in inner.Recipes)
                    {
                        if (ir.Station != null || !m.CarriesTool(citizen, ir.Tool, Hand?.Itemstack) || !m.CarriesTool(citizen, ir.Tool2, Hand?.Itemstack)) continue;
                        // 0.215.1 hotfix (test 6.1, Aaron 11:15): as bug 180, only fetch when pack and hut storage together
                        // hold every input for at least one craft. Wilda fetched 4 dry grass for a recipe that takes more,
                        // could not craft, put them back and fetched them again 1377 times.
                        int innerCan = m.Config.HutRecipeBatch;
                        foreach (var (ipart, iq) in ir.Inputs)
                        {
                            ItemMatch ifits = s => ipart.SatisfiesAsIngredient(s, false);
                            innerCan = System.Math.Min(innerCan, (m.PackCount(citizen, ifits) + m.CountItems(storage, ifits)) / System.Math.Max(1, iq));
                        }
                        if (innerCan < 1) continue;
                        foreach (var (ipart, iq) in ir.Inputs)
                        {
                            ItemMatch ifits = s => ipart.SatisfiesAsIngredient(s, false);
                            int imissing = iq * innerCan - m.PackCount(citizen, ifits);
                            if (imissing <= 0) continue;
                            var chest = storage.FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && ifits(s.Itemstack)));
                            if (chest == null || m.PackFull(citizen)) continue;
                            craftKind = inner;
                            SetStatus("recipes-fetching");
                            return FetchSupplies(chest.Pos, ifits, imissing);
                        }
                    }
                }
            }
            bool asked = false;
            foreach (var r in want.Recipes)
            {
                if (r.Station != null) continue;
                var codes = r.Inputs.Select(i => (Code: m.CodeInWarehouse(colony, s => i.Part.SatisfiesAsIngredient(s, false)), i.Quantity,
                    Own: m.HutMakesItself(colony, hut, s => i.Part.SatisfiesAsIngredient(s, false)), i.Part)).ToList();
                if (codes.Any(c => c.Code == null && !c.Own)) continue;
                foreach (var (code, quantity, own, part) in codes)
                    if (!own && code != null && !m.HutAlreadyAsks(colony, hut, part)) m.EnsureCraftRequest(colony, hut, code, quantity * batches);
                asked = true;
                break;
            }
            // Everything at once (0.208.1, Aaron): when no recipe has all its inputs in the warehouse, the first recipe's
            // inputs are asked for anyway, each one that can be named, so the Gatherer and other huts start on them.
            if (!asked && want.Recipes.FirstOrDefault(r => r.Station == null) is { } first)
            {
                foreach (var (part, quantity) in first.Inputs)
                {
                    ItemMatch fits = s => part.SatisfiesAsIngredient(s, false);
                    int need = quantity * batches;
                    if (m.PackCount(citizen, fits) + m.CountItems(storage, fits) >= need) continue;
                    // 0.215.2 (test 6.1, bug 23): a part of any type (the packed dirt recipe takes any soil, game:soil-*) is
                    // asked for by its wildcard; before, it was never asked for, so no soil came and no packed dirt was made.
                    string? code = m.CodeInWarehouse(colony, fits) ?? part.Code?.ToString();
                    if (code != null && !m.HutMakesItself(colony, hut, fits, code) && !m.HutAlreadyAsks(colony, hut, part)) m.EnsureCraftRequest(colony, hut, code, need);
                }
            }
        }
        return false;
    }

    /// <summary>
    /// The tools a taught recipe takes that the worker does not carry: it walks to the hut storage for one there,
    /// or asks couriers to bring one from the warehouse. True when it walks to get one.
    /// </summary>
    protected bool FetchTaughtTool(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage, ColonyManager.SawKind want, ColonyManager.SawRecipe recipe)
    {
        var m = manager!;
        foreach (var tool in new[] { recipe.Tool, recipe.Tool2 })
        {
            if (tool == null || m.CarriesTool(citizen, tool, Hand?.Itemstack)) continue;
            ItemMatch fits = s => tool.SatisfiesAsIngredient(s, false);
            var chest = storage.FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && fits(s.Itemstack)));
            if (chest != null && !m.PackFull(citizen))
            {
                craftKind = want;
                SetStatus("fetching-tools");
                return FetchSupplies(chest.Pos, fits, 1);
            }
            if (m.CodeInWarehouse(colony, fits) is { } code) m.EnsureCraftRequest(colony, hut, code, 1);
            // None anywhere: ask for one by kind, so the hut that makes it gets the order (0.213.10).
            else if (m.ToolAskCode(tool) is { } ask) m.EnsureCraftRequest(colony, hut, ask, 1);
        }
        return false;
    }

    /// <summary>
    /// Picks up one of each kind of tool its recipes may take (config HutRecipeTools, by the first part of the
    /// code) that is in the hut storage and that it does not carry yet: a Tailor's needle and awl. True when it
    /// walks to get one.
    /// </summary>
    protected bool FetchRecipeTools(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage)
    {
        var m = manager!;
        if (m.PackFull(citizen) || m.Config.HutRecipeTools.GetValueOrDefault(hut.Type) is not { } kinds) return false;
        foreach (var kind in kinds)
        {
            ItemMatch fits = s => ColonyManager.FirstPart(s.Collectible.Code) == kind;
            if ((Hand?.Itemstack is { } held && fits(held)) || m.PackCount(citizen, fits) > 0) continue;
            var chest = storage.FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && fits(s.Itemstack)));
            if (chest == null) continue;
            SetStatus("fetching-tools");
            return FetchSupplies(chest.Pos, fits, 1);
        }
        return false;
    }

    /// <summary>True for a tool its recipes may take, which it keeps in its inventory.</summary>
    protected bool IsRecipeTool(ItemStack stack) =>
        manager!.Config.HutRecipeTools.GetValueOrDefault(HutType) is { } kinds && kinds.Contains(ColonyManager.FirstPart(stack.Collectible.Code));

    const long DepositRetryMs = 120_000;
    long depositBlockedUntilMs;
    bool CanDeposit => entity.World.ElapsedMilliseconds >= depositBlockedUntilMs;

    bool Wait()
    {
        nextSearchMs = entity.World.ElapsedMilliseconds + WaitRetryMs;
        return false;
    }

    protected void SetStatus(string status)
    {
        if (hutId != 0) manager!.WorkStatus[hutId] = status;
        if (Citizen is { } citizen) manager!.SetWorkerStatus(citizen, status);
    }

    bool Go(Step next, BlockPos pos)
    {
        step = next;
        target = pos.Copy();
        return true;
    }

    protected bool GoWork(BlockPos pos) => Go(Step.Work, pos);

    /// <summary>Walks to this chest of the hut to put away what the worker does not keep (into the hut storage, coolest first for food).</summary>
    protected bool GoDeposit(BlockPos chest) => CanDeposit && Go(Step.Deposit, chest);

    /// <summary>Walks to the chest to take up to want items the work needs.</summary>
    protected bool FetchSupplies(BlockPos chest, ItemMatch match, int want)
    {
        supplyMatch = match;
        supplyWant = want;
        supplyName = SupplyName(chest, match);
        return Go(Step.FetchSupplies, chest);
    }

    /// <summary>What the worker is fetching, for its "Doing right now" line: the first matching item in the chest.</summary>
    string? SupplyName(BlockPos chest, ItemMatch match)
    {
        if (entity.World.BlockAccessor.GetBlockEntity(chest) is not IBlockEntityContainer container) return null;
        foreach (var slot in container.Inventory)
        {
            if (!slot.Empty && match(slot.Itemstack)) return slot.Itemstack.GetName();
        }
        return null;
    }

    /// <summary>True when a spot could not be reached a little while ago, so the worker tries something else first.</summary>
    protected bool IsUnreachable(BlockPos pos)
    {
        // What the settler has learnt about walking, whatever task it was in (0.211.1, pathfinding plan fix 5): a
        // place that is off limits, given up, or where a walk failed a moment ago is not picked again.
        if (manager != null && Citizen is { } me && manager.WalkBlocked(Colony, me, pos)) return true;
        if (!unreachable.TryGetValue(pos, out long until)) return false;
        if (entity.World.ElapsedMilliseconds < until) return true;
        unreachable.Remove(pos);
        return false;
    }

    /// <summary>Leaves a spot alone for a while, as if it could not be reached.</summary>
    protected void MarkUnreachable(BlockPos pos) => unreachable[pos.Copy()] = entity.World.ElapsedMilliseconds + UnreachableForgetMs;

    // A prospecting pick counts as a pickaxe to the game, but only jobs that use one (IsToolStack) keep it as their tool.
    bool IsMyTool(ItemStack s) => NeedsTool && (IsToolStack(s) || s.Collectible.Tool == Tool && !ColonyManager.IsProspectingPick(s));

    bool HasTool(CitizenRecord citizen) =>
        IsToolStack(Hand?.Itemstack) || manager!.PackCount(citizen, s => IsToolStack(s)) > 0;

    /// <summary>
    /// The one weapon a worker carries to fight back with stays in its pack (0.205.0, notes 95 and 102: it was put away
    /// with the harvest, carried off by the courier and handed out again, over and over).
    /// </summary>
    bool IsSpareWeapon(ItemStack s) => ColonyManager.IsWeapon(s) && s.Collectible.Tool != EnumTool.Knife && Citizen is { } me
        && manager!.PackCount(me, w => ColonyManager.IsWeapon(w) && w.Collectible.Tool != EnumTool.Knife) <= 1;

    /// <summary>What the job keeps, and what the thing it is crafting for the Crafting recipes tab takes.</summary>
    bool Keeps(ItemStack s) => AlsoKeeps(s) || IsSpareWeapon(s) || craftKind?.IsInput(s) == true
        || craftKind?.Recipes.Any(r => r.CustomId != 0 && (r.Tool?.SatisfiesAsIngredient(s, false) == true || r.Tool2?.SatisfiesAsIngredient(s, false) == true)) == true;

    /// <summary>True when the settler carries anything it does not keep: a harvest, or seeds beyond its stock.</summary>
    bool HasSurplus(CitizenRecord citizen)
    {
        var items = manager!.PackItems(citizen);
        return LaddersOver(citizen) > 0 || items.Any(s => !IsMyTool(s) && !Stock(s) && !Keeps(s) && !ColonyManager.IsLadderStack(s))
            || items.Where(s => Stock(s) && !Keeps(s)).Sum(s => s.StackSize) > CarryReserve(citizen);
    }

    /// <summary>
    /// Ladders carried over ScaffoldCarry (0.214.0, after test 5: Tamsin kept the cave explorer's 64 ladders after she
    /// became the Charcoal Burner). The Explorer keeps its own load.
    /// </summary>
    int LaddersOver(CitizenRecord citizen) => Job == Jobs.Explorer || entity.World.ElapsedMilliseconds < laddersNoRoomUntilMs ? 0
        : System.Math.Max(0, manager!.PackCount(citizen, ColonyManager.IsLadderStack) - System.Math.Max(0, manager.Config.ScaffoldCarry));

    /// <summary>0.214.2 (review W9): the hut storage had no room for the spare ladders; it tries again after this.</summary>
    long laddersNoRoomUntilMs;

    public override void StartExecute()
    {
        base.StartExecute();
        BeginStep();
    }

    bool triedBeside;

    void BeginStep()
    {
        workTime = 0;
        triedBeside = false;
        workFollowing = false;
        if (step != Step.Work && Colony is { } colony && Citizen is { } citizen) PutAwayHand(colony, citizen);
        bool crafting = step == Step.Work && craftRecipe != null;
        if (crafting)
        {
            // At the hut block, whatever the job's own work spot would be.
            var spot = target.ToVec3d().Add(0.5, 0, 0.5);
            walking = entity.Pos.XYZ.DistanceTo(target.ToVec3d().Add(0.5, 0.5, 0.5)) > workRange + 0.5;
            if (walking) WalkTo(spot, workRange, () => spot);
            return;
        }
        walking = !(step == Step.Work && CloseEnough());
        if (!walking) return;
        if (step == Step.Work) WalkTo(WalkGoal(), workRange, WalkGoal);
        // Beside the chest, not on top of it (bug 153: a walk to the block itself ended on the hut block's roof).
        else WalkTo(manager!.FreeSpotNear(entity, target, 2, minRadius: 1) ?? target.ToVec3d().Add(0.5, 0, 0.5), 1.5f);
    }

    public override bool ContinueExecute(float dt)
    {
        if (walking)
        {
            if (PathFailed)
            {
                if (step != Step.Work || entity.Pos.XYZ.DistanceTo(target.ToVec3d().Add(0.5, 0.5, 0.5)) > StretchRange)
                {
                    // Once: stand on a spot beside the target, a little higher or lower, and work from there
                    // (0.212.0, fix 3), as a player reaches down from a bank.
                    if (step == Step.Work && !triedBeside && WalkRefusal == null && manager!.Config.WorkFromNearbyBlocks > 0
                        && entity.Pos.XYZ.DistanceTo(target.ToVec3d()) <= 32
                        && manager.FreeSpotNear(entity, target, manager.Config.WorkFromNearbyBlocks, minRadius: 1) is { } beside
                        && beside.DistanceTo(WalkGoal()) > 0.9)
                    {
                        triedBeside = true;
                        WalkTo(beside, 1.2f);
                        if (WalkRefusal == null) return true;
                    }
                    unreachable[target.Copy()] = entity.World.ElapsedMilliseconds + (step == Step.Work && !WalkStartedOffGround ? WorkUnreachableForgetMs : UnreachableForgetMs); // 0.212.6: a walk that failed from an upper floor says nothing about the work spot
                    SetStatus("unreachable");
                    nextSearchMs = entity.World.ElapsedMilliseconds + IdleRetryMs;
                    return false;
                }
            }
            else if (!Arrived)
            {
                // Something better turned up on the way (0.209.6: a hunter on a far trip sees an animal): plan again.
                if (CutWalkShort())
                {
                    StopWalking();
                    walking = false;
                    return false;
                }
                KeepWalking();
                return true;
            }
            StopWalking();
            walking = false;
        }

        var colony = Colony;
        var citizen = Citizen;
        var hut = colony?.Buildings.Find(b => b.BuildingId == hutId);
        if (colony == null || citizen == null || hut == null) return false;

        switch (step)
        {
            case Step.FetchTool:
                var fetch = toolFetchMatch ?? (s => IsToolStack(s));
                toolFetchMatch = null;
                if (!Take(colony, citizen, fetch, 1)) return Wait();
                manager!.TopUpLadders(colony, citizen, manager.HutStorage(colony, hut).Cast<BlockEntityContainer>());
                manager.TakeSpareWeapon(colony, citizen, manager.HutStorage(colony, hut).Cast<BlockEntityContainer>());
                break;
            case Step.FetchSupplies:
                if (!Take(colony, citizen, supplyMatch, supplyWant)) return Wait();
                break;
            case Step.Deposit:
                if (!Deposit(colony, citizen, hut))
                {
                    // Bug 141: no walking back to a full chest again and again; work on and try later.
                    depositBlockedUntilMs = entity.World.ElapsedMilliseconds + DepositRetryMs;
                    SetStatus("hut-chest-full");
                    return Wait();
                }
                // Ladders for cliffs on the way (ColonyManager.Scaffold.cs).
                manager!.TopUpLadders(colony, citizen, manager.HutStorage(colony, hut).Cast<BlockEntityContainer>());
                manager.TakeSpareWeapon(colony, citizen, manager.HutStorage(colony, hut).Cast<BlockEntityContainer>());
                break;
            case Step.Work:
                if (workAnim == null)
                {
                    if (craftRecipe != null) PrepareCraftHand(colony, citizen, craftRecipe);
                    else if (!pickingLoose) PrepareHand(colony, citizen);
                    workAnim = PlayShapeAnimation(pickingLoose ? "breakhand" : craftRecipe != null && Hand?.Itemstack == null ? "interactstatic" : WorkAnimation(Hand), "build");
                }
                if (!TrackMovingTarget())
                {
                    // Bug 28: it ran out of reach mid-swing; chase it again instead of finishing a blow at nothing.
                    StopWorkAnimation();
                    EndWorkFollowing();
                    if (!Plan()) return false;
                    BeginStep();
                    return true;
                }
                workTime += dt;
                // A skilled worker gets the same work done in less time (ColonyManager.Skills.cs).
                float seconds = craftRecipe != null ? manager!.Config.HutRecipeSecondsPerCraft : pickingLoose ? 1f : WorkSeconds;
                float factor = manager!.WorkTimeFactor(colony, citizen);
                // Strike-by-strike crafting (0.215.0, bug 8): skill and traits speed it up by a quarter at most.
                if (craftRecipe == null && !pickingLoose && StrikeWork && !colony.FastCrafting)
                    factor = System.Math.Max(factor, 1f / (1f + System.Math.Max(0f, manager.Config.StrikeMaxSpeedup)));
                if (workTime < seconds * factor) return true;
                EndWorkFollowing();
                if (pickingLoose)
                {
                    pickingLoose = false;
                    if (!manager.PickLoose(colony, hut, citizen, target)) MarkUnreachable(target);
                }
                else if (craftRecipe != null)
                {
                    if (craftRecipe.Tool != null && Hand is { } hand && craftRecipe.Tool.SatisfiesAsIngredient(hand.Itemstack, false)) manager.WearTool(entity, hand);
                    manager.CraftHutRecipe(colony, hut, citizen, craftRecipe);
                }
                else DoWork(colony, citizen, hut);
                manager.GainWorkXp(colony, citizen, Jobs.WorkJob(citizen));
                StopWorkAnimation();
                break;
        }

        // Straight on to the next job; only walk if it is out of reach.
        if (!Plan()) return false;
        BeginStep();
        return true;
    }

    /// <summary>Takes up to want matching items from the chest at the target into the inventory. False if nothing moved.</summary>
    /// <summary>
    /// How much of its stock (seeds, clay, raw food, ore) the worker carries; more than this goes back into the hut.
    /// A job raises it when the piece it is about to make takes more (0.209.3, bug 198).
    /// </summary>
    protected virtual int StockReserve => manager!.SeedReserve(Job);

    /// <summary>
    /// How much stock the worker took from a chest on purpose and still carries (0.209.13). The put-away rule sent
    /// anything over StockReserve back to the hut, so a worker that fetched more for the piece it was about to make
    /// (24 turnips for a stew, clay for a big pot) put it back and fetched it again, for ever. What it fetched itself
    /// now stays with it until it is used, or for StockFetchedKeepMs if it never is.
    /// </summary>
    int stockFetched;
    long stockFetchedMs;
    const long StockFetchedKeepMs = 300_000;

    /// <summary>The stock the worker may carry now: its reserve, or what it fetched on purpose if that is more.</summary>
    int CarryReserve(CitizenRecord citizen)
    {
        if (stockFetched > 0)
        {
            int have = manager!.PackCount(citizen, s => Stock(s) && !Keeps(s));
            if (have < stockFetched)
            {
                // Some was used: the rest is still for the same piece of work.
                stockFetched = have;
                stockFetchedMs = entity.World.ElapsedMilliseconds;
            }
            if (entity.World.ElapsedMilliseconds - stockFetchedMs > StockFetchedKeepMs) stockFetched = 0;
        }
        return System.Math.Max(StockReserve, stockFetched);
    }

    bool Take(Colony colony, CitizenRecord citizen, ItemMatch match, int want)
    {
        if (entity.World.BlockAccessor.GetBlockEntity(target) is not BlockEntityContainer chest) return false;
        int moved = 0;
        while (moved < want)
        {
            var part = manager!.TakeItems(new[] { chest }, match, want - moved);
            if (part == null) break;
            int n = manager.AddToPack(colony, citizen, part);
            moved += n;
            if (part.StackSize > 0)
            {
                manager.PutItems(chest, part); // inventory full: the rest stays in the chest
                break;
            }
        }
        if (moved > 0 && manager!.PackCount(citizen, s => Stock(s) && !Keeps(s)) is var carried && carried > StockReserve
            && manager.PackItems(citizen).Any(s => Stock(s) && match(s)))
        {
            stockFetched = carried;
            stockFetchedMs = entity.World.ElapsedMilliseconds;
        }
        return moved > 0;
    }

    /// <summary>Puts everything but the tool, the seed stock and what the job keeps into the hut storage. False if they are too full to take it all.</summary>
    bool Deposit(Colony colony, CitizenRecord citizen, Building hut)
    {
        var storage = manager!.HutStorage(colony, hut).Cast<BlockEntityContainer>().ToList();
        manager.UnloadPack(colony, citizen, storage, s => !IsMyTool(s) && !Stock(s) && !Keeps(s) && !ColonyManager.IsLadderStack(s));
        if (LaddersOver(citizen) is > 0 and var over && manager.TakeFromPack(colony, citizen, ColonyManager.IsLadderStack, over) is { } ladders)
        {
            foreach (var chest in storage)
            {
                if (ladders.StackSize <= 0) break;
                manager.PutItems(chest, ladders);
            }
            if (ladders.StackSize > 0)
            {
                manager.AddToPack(colony, citizen, ladders);
                // No room: not a reason to walk back here every time it has nothing to do. It tries again in 5 minutes.
                laddersNoRoomUntilMs = entity.World.ElapsedMilliseconds + 5 * 60_000;
            }
            else manager.Diary(citizen, "put away the ladders it no longer needs");
        }

        // Stock the job keeps for the piece it is making (a meal's ingredients) is not surplus (0.209.13).
        ItemMatch spare = s => Stock(s) && !Keeps(s);
        int extra = manager.PackCount(citizen, spare) - CarryReserve(citizen);
        if (extra > 0 && manager.TakeFromPack(colony, citizen, spare, extra) is { } seeds)
        {
            foreach (var chest in storage)
            {
                if (seeds.StackSize <= 0) break;
                manager.PutItems(chest, seeds);
            }
            if (seeds.StackSize > 0) manager.AddToPack(colony, citizen, seeds);
        }
        return !HasSurplus(citizen);
    }

    /// <summary>Holds the tool for work done with it and puts it away for work done by hand.</summary>
    void PrepareHand(Colony colony, CitizenRecord citizen)
    {
        var hand = Hand;
        if (hand == null) return;
        if (!WorkNeedsTool || !NeedsTool)
        {
            PutAwayHand(colony, citizen);
            return;
        }
        // The better tool goes in the hand: a copper axe in the pack beats the flint one held (0.213.0).
        // Rank, not the bare tier: hoes and shovels have no tier in the game, so metal counts 10 more (0.213.13).
        static int Rank(ItemStack s) => s.Collectible.ToolTier + (ColonyManager.IsMetalTool(s) ? 10 : 0);
        int held = WantsInHand(hand.Itemstack) ? Rank(hand.Itemstack!) : -1;
        // The tool bar counts too (0.213.7: since 0.213.0 a tool on the tool bar was never taken in the hand again).
        int packed = manager!.CarriedItems(citizen).Where(s => WantsInHand(s)).Select(Rank).DefaultIfEmpty(-1).Max();
        if (held >= 0 && packed <= held) return;
        var tool = manager!.TakeFromPack(colony, citizen, s => WantsInHand(s) && Rank(s) == packed, 1);
        if (tool == null) return;
        PutAwayHand(colony, citizen);
        hand.Itemstack = tool;
        SyncHand();
    }

    /// <summary>Holds the recipe's tool when it takes one, and nothing otherwise.</summary>
    void PrepareCraftHand(Colony colony, CitizenRecord citizen, ColonyManager.SawRecipe recipe)
    {
        var hand = Hand;
        if (hand == null) return;
        if (recipe.Tool == null)
        {
            PutAwayHand(colony, citizen);
            return;
        }
        if (recipe.Tool.SatisfiesAsIngredient(hand.Itemstack, false)) return;
        var tool = manager!.TakeFromPack(colony, citizen, s => recipe.Tool.SatisfiesAsIngredient(s, false), 1);
        if (tool == null) return;
        PutAwayHand(colony, citizen);
        hand.Itemstack = tool;
        SyncHand();
    }

    /// <summary>True when the tool is in hand for work that needs it.</summary>
    protected bool HoldsTool => IsToolStack(Hand?.Itemstack);

    void StopWorkAnimation()
    {
        if (workAnim != null) StopAnimation(workAnim);
        workAnim = null;
    }

    public override void FinishExecute(bool cancelled)
    {
        StopWorkAnimation();
        var colony = Colony;
        var citizen = Citizen;
        if (colony != null && citizen != null) PutAwayHand(colony, citizen);
        base.FinishExecute(cancelled);
    }

    public override string Describe(Colony colony, CitizenRecord citizen)
    {
        return step switch
        {
            Step.FetchTool => Lang.Get("createacolony:activity-worker-tool", Lang.Get("createacolony:tool-" + Tool.ToString().ToLowerInvariant())),
            Step.FetchSupplies => supplyName != null ? Lang.Get("createacolony:activity-worker-supplies", supplyName) : Lang.Get("createacolony:activity-worker-supplies-any"),
            Step.Deposit => Lang.Get("createacolony:activity-worker-deposit"),
            _ when craftRecipe != null && craftKind != null => Lang.Get("createacolony:activity-worker-craft", craftKind.Sample.GetName()),
            _ => DescribeWork()
        };
    }
}
