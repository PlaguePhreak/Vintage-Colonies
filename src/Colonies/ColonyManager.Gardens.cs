using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;
using Vintagestory.GameContent;
using ItemMatch = System.Func<Vintagestory.API.Common.ItemStack, bool>;

namespace CreateAColony.Colonies;

/// <summary>
/// Home gardens (0.211.0, Aaron). A Residence whose design has "Garden marker" blocks (waypoint-garden, one in the
/// ground for each block of its fenced garden) gets a garden. The family that lives there chooses what to do with it,
/// so homes differ: a kitchen garden (crops), berry bushes, hens, a wood yard or a herb bed for the Healer. Their
/// jobs steer the choice (a Farmer grows crops, a Gatherer berries, a Hunter or herder keeps hens, a Forester stacks
/// wood, a Healer grows herbs); other families take what the fewest homes have. A garden of GardenMixPlots markers
/// or more can have two uses, half each, but never hens with a kitchen garden: hens eat the crops.
///
/// The family tends it (AiTaskSettlerChores): settlers with a job from GardenStartHour until bedtime, jobless ones
/// and children whenever. The kitchen garden is the home's crop plot (ColonyManager.Zones.cs HomePlots), and hens are
/// the household's hens (ColonyManager.Herding.cs); the rest is the work found by GardenWork and done by DoGardenWork.
/// What the garden gives goes to the home's chest (the family pantry) up to GardenPantryKeep of a kind, the rest to
/// the Warehouse; herbs go to the Healer's Hut. Players change the garden on the Residence's Residents tab.
/// </summary>
public partial class ColonyManager
{
    readonly Dictionary<int, (long Until, List<BlockPos> Plots)> gardenCache = new();
    readonly Dictionary<string, long> nextGardenTick = new();
    static readonly List<BlockPos> NoPlots = new();

    /// <summary>The ground blocks of the home's garden: where its design (this level) has Garden markers. Empty for a home without.</summary>
    public List<BlockPos> GardenPlots(Building home)
    {
        if (!Config.HomeGardens || home.Type != BuildingTypes.Residence || home.Level < 1) return NoPlots;
        long now = sapi.World.ElapsedMilliseconds;
        if (gardenCache.TryGetValue(home.BuildingId, out var known) && known.Until > now) return known.Plots;
        var plots = Blueprints.Get(home, home.Level)?.GardenSpots is { Count: > 0 } spots
            ? spots.Select(at => home.HutPos.AddCopy(at.Dx + home.XOffset, at.Dy + home.YOffset, at.Dz + home.ZOffset)).OrderBy(p => p.X).ThenBy(p => p.Z).ToList()
            : NoPlots;
        gardenCache[home.BuildingId] = (now + 60_000, plots);
        return plots;
    }

    /// <summary>The part of the garden given to a use: all of it, or half when the garden has two uses.</summary>
    public List<BlockPos> GardenPlotsFor(Building home, string use)
    {
        if (home.GardenUse.Length == 0) return NoPlots;
        var plots = GardenPlots(home);
        if (plots.Count == 0) return NoPlots;
        if (home.GardenUse2.Length == 0) return use == home.GardenUse ? plots : NoPlots;
        int half = (plots.Count + 1) / 2;
        return use == home.GardenUse ? plots.Take(half).ToList() : use == home.GardenUse2 ? plots.Skip(half).ToList() : NoPlots;
    }

    /// <summary>True for a garden plot's ground and the two blocks above it, of any standing home.</summary>
    bool InGarden(Colony colony, BlockPos pos)
    {
        if (!Config.HomeGardens) return false;
        foreach (var home in colony.Buildings)
        {
            if (home.Type != BuildingTypes.Residence || home.Level < 1) continue;
            foreach (var g in GardenPlots(home)) if (g.X == pos.X && g.Z == pos.Z && pos.Y >= g.Y && pos.Y <= g.Y + 2) return true;
        }
        return false;
    }

    List<CitizenRecord> FamilyOf(Colony colony, Building home) =>
        colony.Citizens.Where(c => c.Alive && !c.Visitor && c.HomeBedPos != null && HomeOf(colony, c) == home).ToList();

    static string? GardenForJob(string? job) => job switch
    {
        Jobs.Farmer => GardenUses.Crops,
        Jobs.Gatherer => GardenUses.Berries,
        Jobs.Hunter => GardenUses.Hens,
        Jobs.Forester => GardenUses.Wood,
        Jobs.Healer => GardenUses.Herbs,
        _ => IsHerderJob(job) ? GardenUses.Hens : null
    };

    /// <summary>Once a minute: a lived-in home with a garden and no use for it yet gets one from its family.</summary>
    void TickGardens(Colony colony)
    {
        if (!Config.HomeGardens) return;
        long now = sapi.World.ElapsedMilliseconds;
        if (nextGardenTick.TryGetValue(colony.ColonyId, out long next) && now < next) return;
        nextGardenTick[colony.ColonyId] = now + 60_000;
        foreach (var home in colony.Buildings.Where(b => b.Type == BuildingTypes.Residence && b.Level > 0 && b.GardenUse.Length == 0))
        {
            if (GardenPlots(home).Count > 0) ChooseGarden(colony, home);
        }
    }

    /// <summary>The family picks what its garden is for: by its jobs, else what the fewest homes have, with a second use on a big plot.</summary>
    void ChooseGarden(Colony colony, Building home)
    {
        var family = FamilyOf(colony, home);
        if (family.Count == 0) return;
        var rand = sapi.World.Rand;
        var wishes = family.Select(c => GardenForJob(c.JobCode)).OfType<string>().Distinct().ToList();
        var others = colony.Buildings.Where(b => b != home && b.Type == BuildingTypes.Residence).SelectMany(b => new[] { b.GardenUse, b.GardenUse2 }).Where(u => u.Length > 0).ToList();
        string Fewest(IEnumerable<string> from) => from.OrderBy(u => others.Count(o => o == u)).ThenBy(_ => rand.Next()).First();

        string first = wishes.Count > 0 ? wishes[0] : Fewest(GardenUses.All.Where(u => u != GardenUses.Herbs));
        string second = "";
        if (GardenPlots(home).Count >= Math.Max(2, Config.GardenMixPlots))
        {
            var fits = GardenUses.All.Where(u => u != first && !GardenUses.Clash(first, u)).ToList();
            var wished = wishes.Skip(1).Where(fits.Contains).ToList();
            if (wished.Count > 0) second = wished[0];
            else if (rand.NextDouble() < 0.7) second = Fewest(fits.Where(u => u != GardenUses.Herbs || colony.Buildings.Any(b => b.Type == BuildingTypes.Healer)));
        }
        home.GardenUse = first;
        home.GardenUse2 = second;
        plotCache.Remove(home.BuildingId);
        MarkDirty(colony);
        Mod.Logger.Notification("[createacolony] [gardens] home {0} ({1}): the family chose {2}{3} for its garden of {4} plots", home.BuildingId,
            family[0].Name, first, second.Length > 0 ? " + " + second : "", GardenPlots(home).Count);
    }

    /// <summary>A player sets the garden's main use (second false) or its second use ("none" for no second use).</summary>
    public string? SetGardenUse(Colony colony, Building home, string use, bool second)
    {
        if (GardenPlots(home).Count == 0) return "createacolony:bad-building";
        if (second)
        {
            if (use == "none") use = "";
            else if (!GardenUses.All.Contains(use) || use == home.GardenUse) return "createacolony:bad-building";
            if (use.Length > 0 && GardenUses.Clash(home.GardenUse, use)) return "createacolony:garden-clash";
            if (use.Length > 0 && GardenPlots(home).Count < 2) return "createacolony:garden-too-small";
            home.GardenUse2 = use;
        }
        else
        {
            if (!GardenUses.All.Contains(use)) return "createacolony:bad-building";
            if (home.GardenUse2 == use) home.GardenUse2 = "";
            if (GardenUses.Clash(use, home.GardenUse2)) return "createacolony:garden-clash";
            home.GardenUse = use;
        }
        home.GardenSetByPlayer = true;
        plotCache.Remove(home.BuildingId);
        MarkDirty(colony);
        return null;
    }

    // ---- What things are ------------------------------------------------------------------------------

    bool IsGardenHerb(Block? block) => block?.Code != null && Config.GathererHerbs.Any(p => WildcardUtil.Match(p, block.Code.Path));
    bool IsGardenHerbItem(ItemStack s) => IsGardenHerb(s.Block);
    static bool GardenFree(Block above) => above.Id == 0 || above.Replaceable >= 6000;

    Block? henBoxBlock, troughBlock;
    bool gardenBlocksLooked;

    void FindGardenBlocks()
    {
        if (gardenBlocksLooked) return;
        gardenBlocksLooked = true;
        foreach (var block in sapi.World.Blocks)
        {
            if (block?.Code == null || block.Code.Domain != "game") continue;
            if (henBoxBlock == null && block.EntityClass == "HenBox" && block.Code.Path.Contains("empty")) henBoxBlock = block;
            if (troughBlock == null && block.EntityClass == "Trough" && block.Code.Path.Contains("small")) troughBlock = block;
        }
        henBoxBlock ??= sapi.World.Blocks.FirstOrDefault(b => b?.Code != null && b.EntityClass == "HenBox");
    }

    /// <summary>A grown hen a Chicken Coop can spare: one with more than GardenHensLeaveInCoop grown birds.</summary>
    Entity? SpareHen(Colony colony)
    {
        foreach (var coop in colony.Buildings.Where(b => b.Type == BuildingTypes.ChickenCoop && b.Level > 0))
        {
            var grown = Herd(coop).Where(e => e.Alive && !IsYoungAnimal(e)).ToList();
            if (grown.Count <= Math.Max(0, Config.GardenHensLeaveInCoop)) continue;
            if (grown.FirstOrDefault(e => !IsMaleAnimal(e)) is { } hen) return hen;
        }
        return null;
    }

    /// <summary>Makes the plot's ground soil if it is not: open or loose ground becomes medium soil. False for rock and the like.</summary>
    bool GardenSoil(BlockPos plot)
    {
        var ba = sapi.World.BlockAccessor;
        var ground = ba.GetBlock(plot);
        string path = ground.Code?.Path ?? "";
        if (path.StartsWith("soil-") || path.StartsWith("farmland-")) return true;
        if (!(GardenFree(ground) || ground.BlockMaterial is EnumBlockMaterial.Gravel or EnumBlockMaterial.Sand)) return false;
        var soil = sapi.World.GetBlock(new AssetLocation("game:soil-medium-none"));
        if (soil == null) return false;
        ba.SetBlock(soil.Id, plot);
        return true;
    }

    // ---- The work -------------------------------------------------------------------------------------

    /// <summary>
    /// The next thing to do in the home's garden besides its crops and hens' feed: (plot, what). what is pick,
    /// plant-bush, pick-herb, plant-herb, stack, henbox, trough or hens. Null when the garden needs nothing.
    /// </summary>
    public (BlockPos Plot, string What)? GardenWork(Colony colony, Building home, System.Func<BlockPos, bool> skip)
    {
        if (home.GardenUse.Length == 0 || GardenPlots(home).Count == 0) return null;
        var ba = sapi.World.BlockAccessor;
        List<BlockEntityContainer>? stores = null;
        bool InStores(ItemMatch match) => (stores ??= HomeChests(home).Concat(WarehouseContainers(colony)).ToList()).Any(c => c.Inventory.Any(s => !s.Empty && match(s.Itemstack)));
        foreach (string use in new[] { home.GardenUse, home.GardenUse2 })
        {
            if (use.Length == 0 || use == GardenUses.Crops) continue;
            var plots = GardenPlotsFor(home, use).Where(p => !skip(p)).ToList();
            if (plots.Count == 0) continue;
            switch (use)
            {
                case GardenUses.Berries:
                {
                    bool cuttings = false, looked = false;
                    foreach (var p in plots)
                    {
                        var up = p.UpCopy();
                        var be = ba.GetBlockEntity(up);
                        if (be?.GetBehavior<BEBehaviorFruitingBush>() != null)
                        {
                            if (IsRipeFruit(be)) return (p, "pick");
                            continue;
                        }
                        if (!GardenFree(ba.GetBlock(up)) || be != null) continue;
                        if (!looked) { looked = true; cuttings = InStores(IsCutting); }
                        if (cuttings) return (p, "plant-bush");
                    }
                    break;
                }
                case GardenUses.Herbs:
                {
                    bool herbs = false, looked = false;
                    bool due = sapi.World.Calendar.TotalDays - home.GardenHerbDay >= Config.GardenHerbDays;
                    foreach (var p in plots)
                    {
                        var above = ba.GetBlock(p.UpCopy());
                        if (IsGardenHerb(above))
                        {
                            if (due) return (p, "pick-herb");
                            continue;
                        }
                        if (!GardenFree(above)) continue;
                        if (!looked) { looked = true; herbs = InStores(IsGardenHerbItem); }
                        if (herbs) return (p, "plant-herb");
                    }
                    break;
                }
                case GardenUses.Wood:
                {
                    if (CountItems(WarehouseContainers(colony), IsFirewood) <= Math.Max(0, Config.GardenWoodWarehouseKeep)) break;
                    foreach (var p in plots)
                    {
                        var up = p.UpCopy();
                        if (ba.GetBlockEntity(up) is BlockEntityFirewoodPile pile)
                        {
                            if (PileCount(pile) < pile.MaxStackSize) return (p, "stack");
                        }
                        else if (GardenFree(ba.GetBlock(up)) && ba.GetBlock(p).SideSolid[BlockFacing.UP.Index]) return (p, "stack");
                    }
                    break;
                }
                case GardenUses.Hens:
                {
                    FindGardenBlocks();
                    var free = plots.Where(p => GardenFree(ba.GetBlock(p.UpCopy())) && ba.GetBlockEntity(p.UpCopy()) == null).ToList();
                    int nests = HomeNests(home).Count;
                    if (nests == 0 && henBoxBlock != null && free.Count > 0) return (free[0], "henbox");
                    if (HomeTroughs(home).Count == 0 && troughBlock != null && free.Count > 1) return (free[^1], "trough");
                    if (nests > 0 && free.Count > 0 && HomeHens(home).Count < Math.Max(1, Config.GardenHens) && SpareHen(colony) != null) return (free[free.Count / 2], "hens");
                    break;
                }
            }
        }
        return null;
    }

    /// <summary>Does one piece of garden work at a plot (see GardenWork). False when it could not be done.</summary>
    public bool DoGardenWork(Colony colony, Building home, CitizenRecord worker, BlockPos plot, string what)
    {
        var ba = sapi.World.BlockAccessor;
        var up = plot.UpCopy();
        var stores = HomeChests(home).Concat(WarehouseContainers(colony)).ToList();
        bool done = false;
        switch (what)
        {
            case "pick":
            {
                var be = ba.GetBlockEntity(up);
                if (!IsRipeFruit(be) || be!.GetBehavior<BEBehaviorFruitingBush>() is not { } bush) return false;
                var drops = (bush.GetRipeDrops(null) ?? Array.Empty<ItemStack>()).ToList();
                bush.BState.Growthstate = EnumFruitingBushGrowthState.Mature;
                bush.BState.TransitionHoursLeft = bush.GetHoursForNextStage();
                be.MarkDirty(true);
                sapi.World.PlaySoundAt(new AssetLocation("sounds/block/plant"), up, 0);
                GardenProduce(colony, home, drops, up, false);
                done = true;
                break;
            }
            case "plant-bush":
            case "plant-herb":
            {
                if (!GardenFree(ba.GetBlock(up)) || !GardenSoil(plot)) return false;
                if (TakeItems(stores, what == "plant-bush" ? IsCutting : IsGardenHerbItem, 1) is not { Block: { } plant } stack) return false;
                ba.SetBlock(plant.Id, up, stack);
                ba.MarkBlockDirty(up);
                sapi.World.PlaySoundAt(new AssetLocation("sounds/block/plant"), up, 0);
                if (what == "plant-herb" && home.GardenHerbDay <= 0) home.GardenHerbDay = sapi.World.Calendar.TotalDays;
                done = true;
                break;
            }
            case "pick-herb":
            {
                // One herb from each plant of the bed; the plants stay and grow back.
                var plants = GardenPlotsFor(home, GardenUses.Herbs).Select(p => ba.GetBlock(p.UpCopy())).Where(IsGardenHerb).ToList();
                if (plants.Count == 0) return false;
                home.GardenHerbDay = sapi.World.Calendar.TotalDays;
                GardenProduce(colony, home, plants.GroupBy(b => b.Id).Select(g => new ItemStack(g.First(), g.Count())).ToList(), up, true);
                sapi.World.PlaySoundAt(new AssetLocation("sounds/block/plant"), up, 0);
                done = true;
                break;
            }
            case "stack":
            {
                var pile = ba.GetBlockEntity(up) as BlockEntityFirewoodPile;
                if (pile == null && !GardenFree(ba.GetBlock(up))) return false;
                if (TakeItems(WarehouseContainers(colony), IsFirewood, Math.Max(1, Config.GardenWoodLoad)) is not { } wood) return false;
                if (pile == null)
                {
                    var block = sapi.World.GetBlock(new AssetLocation("firewoodpile"));
                    if (block != null)
                    {
                        ba.SetBlock(block.Id, up);
                        pile = ba.GetBlockEntity(up) as BlockEntityFirewoodPile;
                        if (pile == null) ba.SetBlock(0, up);
                    }
                }
                if (pile != null)
                {
                    var slot = pile.inventory[0];
                    int n = Math.Min(Math.Max(0, pile.MaxStackSize - slot.StackSize), wood.StackSize);
                    if (n > 0)
                    {
                        if (slot.Itemstack == null) { slot.Itemstack = wood.Clone(); slot.Itemstack.StackSize = n; }
                        else slot.Itemstack.StackSize += n;
                        wood.StackSize -= n;
                        slot.MarkDirty();
                        pile.MarkDirty(true);
                        done = true;
                    }
                    else if (slot.Itemstack == null) ba.SetBlock(0, up);
                    woodPiles.Remove(home);
                }
                // What did not fit goes back.
                foreach (var store in WarehouseContainers(colony)) { if (wood.StackSize <= 0) break; PutItems(store, wood); }
                if (wood.StackSize > 0) sapi.World.SpawnItemEntity(wood, up.ToVec3d().Add(0.5, 0.5, 0.5));
                break;
            }
            case "henbox":
            case "trough":
            {
                FindGardenBlocks();
                var block = what == "henbox" ? henBoxBlock : troughBlock;
                if (block == null || !GardenFree(ba.GetBlock(up))) return false;
                ba.SetBlock(block.Id, up);
                ba.MarkBlockDirty(up);
                done = true;
                break;
            }
            case "hens":
            {
                if (SpareHen(colony) is not { } hen) return false;
                hen.TeleportToDouble(up.X + 0.5, up.Y + 0.1, up.Z + 0.5);
                done = true;
                break;
            }
        }
        if (!done) return false;
        if (!home.GardenReady) home.GardenReady = true;
        Diary(worker, "garden: " + what + " at " + plot);
        Tally(worker, "garden");
        MarkDirty(colony);
        return true;
    }

    /// <summary>What the garden gave: herbs to the Healer's Hut, the rest to the home's chest up to GardenPantryKeep of a kind, then the Warehouse.</summary>
    void GardenProduce(Colony colony, Building home, List<ItemStack> drops, BlockPos at, bool herbs)
    {
        var chests = HomeChests(home);
        var healers = colony.Buildings.Where(b => b.Type == BuildingTypes.Healer && b.Level > 0).SelectMany(b => HutStorage(colony, b)).ToList();
        foreach (var drop in drops)
        {
            if (drop == null || drop.StackSize <= 0) continue;
            if (herbs)
            {
                foreach (var chest in healers) { if (drop.StackSize <= 0) break; PutItems(chest, drop); }
            }
            else if (chests.Count > 0 && CountItems(chests, s => s.Collectible.Code == drop.Collectible.Code) < Math.Max(0, Config.GardenPantryKeep))
            {
                PutItems(chests[0], drop);
            }
            foreach (var store in WarehouseContainers(colony)) { if (drop.StackSize <= 0) break; PutItems(store, drop); }
            foreach (var chest in chests) { if (drop.StackSize <= 0) break; PutItems(chest, drop); }
            if (drop.StackSize > 0) sapi.World.SpawnItemEntity(drop, at.ToVec3d().Add(0.5, 0.5, 0.5));
        }
    }

    /// <summary>
    /// True when a settler with a job should look to its home garden now: from GardenStartHour until bedtime, with a
    /// home that has a garden. Children help at any time of day.
    /// </summary>
    public bool GardenTime(Colony colony, CitizenRecord citizen)
    {
        if (!Config.HomeGardens || !citizen.Alive || citizen.Visitor || citizen.IsDowned || citizen.HomeBedPos == null) return false;
        if (citizen.JobCode == Jobs.Guard) return false;
        if (!citizen.IsChild)
        {
            float hour = sapi.World.Calendar.HourOfDay;
            if (hour < Config.GardenStartHour || hour >= Config.SleepStartHour) return false;
        }
        return HomeOf(colony, citizen) is { GardenUse.Length: > 0 } home && GardenPlots(home).Count > 0;
    }

    /// <summary>The Residents tab's garden line, already in words, e.g. "herbs: 3 of 4 planted".</summary>
    public int GardenPlotCount(Building home) => GardenPlots(home).Count;
}
