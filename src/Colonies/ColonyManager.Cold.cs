using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CreateAColony.Colonies;

/// <summary>
/// Cold hurts (0.210.4, Aaron's winter design). A settler that stays cold (ColonyManager.Clothing.cs IsCold) goes
/// through stages: cold at once (unhappy, shivers), freezing after ColdFreezingHours (works and walks slower, and
/// goes to warm up by a fire: AiTaskSettlerWarmUp), frostbite after ColdFrostbiteHours (loses health every hour, never
/// below ColdHealthFloor: nobody dies of cold, a badly hurt settler goes home to bed as any other). Warm, the count
/// falls ColdWarmRate times faster than it rose. Also here: the home's firewood (brought by the family, kept in a
/// chest or as a pile on the floor) and the family pantry.
/// </summary>
public partial class ColonyManager
{
    /// <summary>Game hours each settler has been cold without warming up; not saved (a restart starts everyone warm).</summary>
    readonly Dictionary<int, double> coldHours = new();
    /// <summary>Settlers standing by a burning fire right now: never cold.</summary>
    readonly HashSet<int> warmingUp = new();
    /// <summary>Settlers that found no fire: the game hour they may try again.</summary>
    readonly Dictionary<int, double> warmRetryAt = new();
    readonly Dictionary<int, int> coldStageTold = new();

    public double ColdHoursOf(CitizenRecord c) => coldHours.GetValueOrDefault(c.CitizenId);

    /// <summary>0 warm, 1 cold, 2 freezing, 3 frostbite.</summary>
    public int ColdStage(CitizenRecord c)
    {
        if (!Config.ColdHurts) return 0;
        double h = ColdHoursOf(c);
        return h >= Config.ColdFrostbiteHours ? 3 : h >= Config.ColdFreezingHours ? 2 : h > 0 ? 1 : 0;
    }

    /// <summary>Part of the mood tick: counts the cold hours and hurts the frostbitten.</summary>
    void TickCold(Colony colony, double hours)
    {
        if (!Config.ColdHurts) return;
        foreach (var c in colony.Citizens)
        {
            if (!c.Alive || c.Visitor || c.IsDowned) { coldHours.Remove(c.CitizenId); continue; }
            if (sapi.World.GetEntityById(c.EntityId) is not EntityAgent { Alive: true } settler) continue;
            double h = ColdHoursOf(c);
            if (IsCold(c)) h += hours;
            else h = Math.Max(0, h - hours * Math.Max(1f, Config.ColdWarmRate));
            if (h <= 0) coldHours.Remove(c.CitizenId);
            else coldHours[c.CitizenId] = Math.Min(h, Config.ColdFrostbiteHours * 2);
            int stage = ColdStage(c);
            if (coldStageTold.GetValueOrDefault(c.CitizenId) != stage)
            {
                coldStageTold[c.CitizenId] = stage;
                if (stage == 2) Diary(c, "freezing: cold for hours, working slower, looking for a fire");
                if (stage == 3) Diary(c, "frostbite: losing health from the cold");
                if (stage == 0) Diary(c, "warm again");
            }
            if (stage < 3 || HealthShare(settler) <= Config.ColdHealthFloor) continue;
            try
            {
                settler.ReceiveDamage(new DamageSource { Source = EnumDamageSource.Weather, Type = EnumDamageType.Frost }, (float)(Config.ColdDamagePerHour * hours));
            }
            catch (Exception) { }
        }
    }

    /// <summary>Multiply work speed by this: slower when freezing.</summary>
    float ColdWorkFactor(CitizenRecord c) => ColdStage(c) >= 2 ? Math.Clamp(Config.ColdWorkSpeed, 0.1f, 1f) : 1f;

    /// <summary>True when the settler should stop and go to a fire: freezing, and it did not just fail to find one.</summary>
    public bool NeedsWarmth(CitizenRecord c)
    {
        if (!Config.ColdHurts || !Config.ColdGoToFire || c.IsDowned || c.Visitor || c.JobCode == Jobs.Guard || ColdStage(c) < 2) return false;
        return !warmRetryAt.TryGetValue(c.CitizenId, out double at) || sapi.World.Calendar.TotalHours >= at;
    }

    public bool WarmEnough(CitizenRecord c) => ColdHoursOf(c) <= 0.05;

    /// <summary>Where to warm up: the home's fire pit (the family lights it), else the nearest burning fire on the colony's land, else home.</summary>
    public BlockPos WarmSpot(Colony colony, CitizenRecord c, Entity settler)
    {
        var home = HomeOf(colony, c);
        if (home != null && HomeHearth(colony, home) is { } hearth) return hearth.Pos.Copy();
        var here = settler.Pos;
        var fire = FindBlockEntities<BlockEntityFirepit>(colony).Where(p => p.IsBurning)
            .OrderBy(p => p.Pos.DistanceSqTo(here.X, here.Y, here.Z)).FirstOrDefault();
        if (fire != null && fire.Pos.DistanceSqTo(here.X, here.Y, here.Z) <= Config.ColdFireSearch * Config.ColdFireSearch) return fire.Pos.Copy();
        return (home?.HutPos ?? colony.TownHallPos).Copy();
    }

    /// <summary>At its warm spot: warm while a fire burns within a few blocks. True when it is.</summary>
    public bool WarmBy(Colony colony, CitizenRecord c, Entity settler)
    {
        var p = settler.Pos.AsBlockPos;
        bool fire = FindBlockEntities<BlockEntityFirepit>(new Cuboidi(p.X - 5, p.Y - 3, p.Z - 5, p.X + 5, p.Y + 3, p.Z + 5)).Any(f => f.IsBurning);
        if (fire) warmingUp.Add(c.CitizenId);
        else warmingUp.Remove(c.CitizenId);
        coldCache.Remove(c.CitizenId);
        return fire;
    }

    public void StopWarming(CitizenRecord c, bool foundFire)
    {
        warmingUp.Remove(c.CitizenId);
        coldCache.Remove(c.CitizenId);
        if (!foundFire) warmRetryAt[c.CitizenId] = sapi.World.Calendar.TotalHours + Config.ColdRetryHours;
        else warmRetryAt.Remove(c.CitizenId);
    }

    /// <summary>True when one of the residents is cold and stands by the home's fire pit: the fire is lit for it, day or night.</summary>
    bool ColdAtHearth(List<CitizenRecord> residents, BlockEntityFirepit pit) => residents.Any(c => ColdHoursOf(c) > 0 && !c.IsDowned
        && sapi.World.GetEntityById(c.EntityId) is { Alive: true } e && pit.Pos.DistanceSqTo(e.Pos.X, e.Pos.Y, e.Pos.Z) <= 64);

    // ---- The home's firewood: a chest, or a pile on the floor ----------------------------------------------

    readonly Dictionary<Building, (long Ms, BlockPos? Pos)> woodPiles = new();

    static bool IsWoodPile(BlockEntity? be) => be is BlockEntityFirewoodPile;

    /// <summary>The home's firewood pile (a pile in the home, or one in its design), remembered for a minute.</summary>
    BlockEntityFirewoodPile? HomeWoodPile(Building home)
    {
        long now = sapi.World.ElapsedMilliseconds;
        if (woodPiles.TryGetValue(home, out var known) && now - known.Ms < HearthCacheMs)
            return known.Pos == null ? null : sapi.World.BlockAccessor.GetBlockEntity(known.Pos) as BlockEntityFirewoodPile;
        var (min, max) = ZoneOf(home);
        var pile = FindBlockEntities<BlockEntityFirewoodPile>(new Cuboidi(min.X, min.Y, min.Z, max.X, max.Y, max.Z)).FirstOrDefault();
        woodPiles[home] = (now, pile?.Pos.Copy());
        return pile;
    }

    static int PileCount(BlockEntityFirewoodPile? pile) => pile?.inventory?[0]?.StackSize ?? 0;

    /// <summary>Firewood the home holds: chests, pile and what lies on the fire.</summary>
    int HomeFirewood(Building home, List<BlockEntityContainer> chests, BlockEntityFirepit pit) =>
        CountItems(chests, IsFirewood) + PileCount(HomeWoodPile(home)) + (pit.fuelSlot.Empty ? 0 : pit.fuelSlot.StackSize);

    /// <summary>Firewood in every home pile of the colony, for the Winter tab.</summary>
    int PiledFirewood(Colony colony) => !Config.HomeFirewoodPiles ? 0
        : colony.Buildings.Where(b => IsHome(b.Type) && b.Level > 0).Sum(b => PileCount(HomeWoodPile(b)));

    /// <summary>
    /// A free floor block for a new pile: inside the home, 2 to 4 blocks from the fire pit, in a corner (two walls
    /// beside it) so it is in nobody's way, with air above.
    /// </summary>
    BlockPos? NewPileSpot(Building home, BlockEntityFirepit pit)
    {
        var ba = sapi.World.BlockAccessor;
        var (min, max) = ZoneOf(home);
        BlockPos? best = null;
        double bestDist = double.MaxValue;
        var p = new BlockPos(pit.Pos.dimension);
        for (int dx = -4; dx <= 4; dx++)
        {
            for (int dz = -4; dz <= 4; dz++)
            {
                if (Math.Abs(dx) < 2 && Math.Abs(dz) < 2) continue;
                p.Set(pit.Pos.X + dx, pit.Pos.Y, pit.Pos.Z + dz);
                if (p.X < min.X || p.X > max.X || p.Z < min.Z || p.Z > max.Z) continue;
                if (ba.GetBlock(p).Id != 0 || ba.GetBlock(p.UpCopy()).Id != 0) continue;
                if (!ba.GetBlock(p.DownCopy()).SideSolid[BlockFacing.UP.Index]) continue;
                int walls = 0;
                foreach (var face in BlockFacing.HORIZONTALS) if (ba.GetBlock(p.AddCopy(face)).SideSolid[face.Opposite.Index]) walls++;
                if (walls < 2) continue;
                double d = dx * dx + dz * dz;
                if (d >= bestDist) continue;
                bestDist = d;
                best = p.Copy();
            }
        }
        return best;
    }

    /// <summary>Puts firewood on the home's pile, starting one if there is none; what did not fit stays in the stack.</summary>
    void AddToWoodPile(Building home, BlockEntityFirepit pit, ItemStack wood)
    {
        if (!Config.HomeFirewoodPiles) return;
        var ba = sapi.World.BlockAccessor;
        var pile = HomeWoodPile(home);
        if (pile == null)
        {
            var block = sapi.World.GetBlock(new AssetLocation("firewoodpile"));
            if (block == null || NewPileSpot(home, pit) is not { } spot) return;
            ba.SetBlock(block.Id, spot);
            pile = ba.GetBlockEntity(spot) as BlockEntityFirewoodPile;
            woodPiles[home] = (sapi.World.ElapsedMilliseconds, pile?.Pos.Copy());
            if (pile == null) { ba.SetBlock(0, spot); return; }
        }
        var slot = pile.inventory[0];
        int room = Math.Max(0, pile.MaxStackSize - slot.StackSize);
        int n = Math.Min(room, wood.StackSize);
        if (n > 0)
        {
            if (slot.Itemstack == null)
            {
                slot.Itemstack = wood.Clone();
                slot.Itemstack.StackSize = n;
            }
            else slot.Itemstack.StackSize += n;
            wood.StackSize -= n;
            slot.MarkDirty();
            pile.MarkDirty(true);
        }
        else if (slot.Itemstack == null) ba.SetBlock(0, pile.Pos);
    }

    /// <summary>Takes firewood off the home's pile; the pile goes when it is empty.</summary>
    ItemStack? TakeFromWoodPile(Building home, int count)
    {
        var pile = HomeWoodPile(home);
        if (pile == null || PileCount(pile) <= 0) return null;
        var slot = pile.inventory[0];
        var taken = slot.TakeOut(Math.Min(count, slot.StackSize));
        slot.MarkDirty();
        if (slot.Empty)
        {
            sapi.World.BlockAccessor.SetBlock(0, pile.Pos);
            woodPiles.Remove(home);
        }
        else pile.MarkDirty(true);
        return taken;
    }

    /// <summary>
    /// The family brings firewood home from the Warehouse when someone is in (a load at a time, not shown as a walk):
    /// always for a home that keeps a pile, and for a home with a chest when the colony has no courier to ask.
    /// </summary>
    void FamilyBringsFirewood(Colony colony, Building home, List<BlockEntityContainer> chests, BlockEntityFirepit pit, List<CitizenRecord> residents, int keep)
    {
        if (!Config.HomeFamilyFetchesFirewood) return;
        bool courier = colony.Citizens.Any(c => c.Alive && !c.IsDowned && c.JobCode == Jobs.Courier);
        if (chests.Count > 0 && courier) return;
        if (chests.Count == 0 && !Config.HomeFirewoodPiles) return;
        int have = HomeFirewood(home, chests, pit);
        if (have >= keep || !residents.Any(c => AtHome(home, c))) return;
        int want = Math.Min(keep - have, Math.Max(1, Config.HomeFireLoad) * 2);
        foreach (var store in WarehouseContainers(colony))
        {
            var slot = store.Inventory.FirstOrDefault(s => !s.Empty && IsFirewood(s.Itemstack));
            if (slot == null) continue;
            var wood = slot.TakeOut(Math.Min(want, slot.StackSize));
            slot.MarkDirty();
            store.MarkDirty(true);
            if (chests.Count > 0) PutItems(chests[0], wood);
            else AddToWoodPile(home, pit, wood);
            if (wood.StackSize > 0) PutItems(store, wood); // no room at home: back it goes
            return;
        }
    }

    // ---- The family pantry -----------------------------------------------------------------------------

    const long PantryTickMs = 60_000;
    readonly Dictionary<string, long> nextPantryTick = new();
    /// <summary>Pantry chest to the home it belongs to, refreshed with the pantry tick.</summary>
    readonly Dictionary<BlockPos, Building> pantries = new();

    /// <summary>True when the chest is another family's pantry: its food is theirs alone.</summary>
    public bool OthersPantry(Colony colony, CitizenRecord c, BlockPos chest) =>
        Config.FamilyPantry && pantries.TryGetValue(chest, out var home) && HomeOf(colony, c) != home;

    public bool OwnPantry(Colony colony, CitizenRecord c, BlockPos chest) =>
        Config.FamilyPantry && pantries.TryGetValue(chest, out var home) && HomeOf(colony, c) == home;

    /// <summary>
    /// Part of the colony tick (once a minute): each lived-in home's first chest is its pantry. While someone is home
    /// and the colony's stores hold more than PantryColonyReserveDays of food for everyone, the family brings food home
    /// (a day's worth at a time, not shown as a walk) until the pantry holds PantryDays of it (PantryDaysBeforeWinter
    /// while the colony gets ready for winter, and in winter).
    /// </summary>
    void TickPantries(Colony colony)
    {
        if (!Config.FamilyPantry) return;
        long now = sapi.World.ElapsedMilliseconds;
        if (nextPantryTick.TryGetValue(colony.ColonyId, out long next) && now < next) return;
        nextPantryTick[colony.ColonyId] = now + PantryTickMs;

        var homes = LivedInHomes(colony).ToList();
        foreach (var key in pantries.Where(p => colony.Buildings.Contains(p.Value)).Select(p => p.Key).ToList()) pantries.Remove(key);
        var people = colony.Citizens.Where(c => c.Alive && !c.Visitor).ToList();
        var eater = people.Select(c => sapi.World.GetEntityById(c.EntityId)).OfType<EntityAgent>().FirstOrDefault(e => e.Alive);
        var withChest = new List<(Building Home, BlockEntityContainer Chest)>();
        foreach (var home in homes)
        {
            if (HomeChests(home).FirstOrDefault() is not { } chest) continue;
            pantries[chest.Pos.Copy()] = home;
            // The family washes out what rotted in its own pantry (0.211.0), when someone is in.
            if (people.Any(c => HomeOf(colony, c) == home && AtHome(home, c)) && WashInChest(chest) is > 0 and var n) Mod.Logger.Notification("[createacolony] [pantry] {0} rotten bowls, crocks or pots washed out at home {1}", n, home.BuildingId);
            withChest.Add((home, chest));
        }
        if (eater == null || withChest.Count == 0) return;

        float mealSize = Math.Max(1f, Config.HungerPerDay / 2f);
        double Meals(BlockEntityContainer container)
        {
            double satiety = 0;
            foreach (var slot in container.Inventory)
            {
                if (slot.Empty || EvaluateFood(container, slot, eater) is not { } food) continue;
                int portions = slot.Itemstack.Block is IBlockMealContainer meal ? Math.Max(1, (int)meal.GetQuantityServings(sapi.World, slot.Itemstack)) : slot.Itemstack.StackSize;
                satiety += food.Satiety * portions;
            }
            return satiety / mealSize;
        }
        var stores = WarehouseContainers(colony).ToList();
        double inStores = stores.Sum(Meals);
        double reserve = people.Count * 2.0 * Math.Max(0, Config.PantryColonyReserveDays);
        var season = Readiness(colony);
        bool winter = season.State == WinterState.Now || WinterPrepping(colony);
        double days = winter ? Config.PantryDaysBeforeWinter : Config.PantryDays;

        foreach (var (home, chest) in withChest)
        {
            if (inStores <= reserve) break;
            var residents = people.Where(c => HomeOf(colony, c) == home).ToList();
            if (residents.Count == 0 || !residents.Any(c => AtHome(home, c))) continue;
            double want = residents.Count * 2.0 * days - Meals(chest);
            if (want < 1) continue;
            double load = Math.Min(want, residents.Count * 2.0); // a day's food a trip
            load = Math.Min(load, inStores - reserve);
            foreach (var store in stores)
            {
                if (load < 0.5) break;
                foreach (var slot in store.Inventory)
                {
                    if (load < 0.5) break;
                    if (slot.Empty || slot.Itemstack.Block is IBlockMealContainer || IsRawIngredient(slot.Itemstack)
                        || EvaluateFood(store, slot, eater) is not { } food || food.Satiety <= 0) continue; // raw food stays for the cooks
                    double each = food.Satiety / mealSize;
                    int n = (int)Math.Min(slot.StackSize, Math.Ceiling(load / Math.Max(0.01, each)));
                    if (n <= 0) continue;
                    var moved = slot.TakeOut(n);
                    slot.MarkDirty();
                    int before = moved.StackSize;
                    PutItems(chest, moved);
                    int put = before - moved.StackSize;
                    if (moved.StackSize > 0) PutItems(store, moved);
                    load -= put * each;
                    inStores -= put * each;
                    if (put == 0) { load = 0; break; } // the pantry is full
                }
                store.MarkDirty(true);
            }
            chest.MarkDirty(true);
        }
    }
}
