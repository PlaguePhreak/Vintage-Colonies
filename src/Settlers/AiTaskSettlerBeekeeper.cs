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
/// A beekeeper works from the Apiary (ColonyManager.Beekeeping.cs). In order: it puts down bees it carries (into an
/// empty ceramic hive, or as a skep in the Work area), scrapes full honey pots, puts honey pots on ceramic hives that
/// have none, harvests full skeps (never the last colony while Keep the last colony is on), moves a spare skep colony
/// into an empty ceramic hive, sets empty skeps out by its colonies for their swarms, and walks out to wild hives the
/// gatherer marked to catch theirs. With From Golden Combs Langstroth hives (from Apiary level 4) it also takes out
/// full and worn frames, works them at the Frame Rack, puts lined frames back and fills empty brood boxes with bees.
/// </summary>
public class AiTaskSettlerBeekeeper : AiTaskSettlerWorker
{
    enum Work { None, Harvest, Scrape, PutTop, Fill, Lift, Place, SetSwarm, SetWild, LiftWild, TakeFrames, Rack, PutFrames, Brood, SetPot, SetBase, AddSuper, AddBrood, SetRack, Liners, Squeeze }

    Work work;

    public AiTaskSettlerBeekeeper(EntityAgent entity, JsonObject taskConfig, JsonObject aiConfig) : base(entity, taskConfig, aiConfig) { }

    protected override string Job => Jobs.Beekeeper;
    protected override string HutType => BuildingTypes.Apiary;
    protected override EnumTool Tool => EnumTool.Knife;
    protected override ItemMatch Stock => _ => false;
    // Squeezing honeycomb takes as long as it does for the player (the game's squeezeTime, 2 s).
    protected override float WorkSeconds => work == Work.Squeeze ? manager!.SqueezeSeconds(Citizen is { } me ? manager.PackItems(me).FirstOrDefault(ColonyManager.IsHoneycomb) : null)
        : manager!.Config.BeekeeperSecondsPerTask;
    protected override bool WorkNeedsTool => work == Work.Scrape || work == Work.Rack && rackScrapes || work == Work.Liners;

    bool rackScrapes;

    /// <summary>Keeps the skeps and honey pots it sets out, and bees it carries home.</summary>
    protected override bool AlsoKeeps(ItemStack stack) => ColonyManager.IsHivePart(stack) || ColonyManager.IsWaxedLinen(stack)
        // Honeycomb to squeeze for wax and a bucket with room for its honey (0.214.1); a full bucket goes into the hut storage.
        || squeezing && (ColonyManager.IsHoneycomb(stack) || manager!.HoneyLiquid() is { } honey && ColonyManager.BucketRoom(stack, honey) >= 0.2f);

    bool squeezing;
    string? waxNote;

    protected override bool PlanWork(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage)
    {
        var m = manager!;
        work = Work.None;
        workRange = 2.5f;
        m.TidyWildSkeps(colony, hut);
        var scan = m.ScanApiary(hut);
        var hives = scan.Hives.Where(h => !IsUnreachable(h.Pos)).ToList();
        bool ceramic = m.ApiaryWorksCeramic(hut);
        int limit = m.ApiaryHiveLimit(hut);
        int count = scan.Hives.Count + hut.WildSkeps.Count;
        int radius = m.GatherRadius(hut);
        bool needsSkep = false;
        bool langstroth = m.ApiaryWorksLangstroth(hut);
        // Hive type (0.213.32): bees only go into the type picked on the Apiary window.
        bool fillCeramic = m.ApiaryFillsCeramic(hut);
        // Empty brood boxes that bees can go into: in Langstroth hives, or set down on their own.
        var broods = !m.ApiaryFillsLangstroth(hut) ? new List<ColonyManager.ApiaryHive>()
            : hives.Where(h => h.Langstroth && h.EmptyBrood).Concat(scan.Broods.Where(b => !IsUnreachable(b.Pos))).ToList();

        // Bees it carries go down first: into an empty ceramic hive, or as a skep in the Work area.
        if (m.PackCount(citizen, ColonyManager.IsColonySkepStack) > 0)
        {
            if (fillCeramic && hives.FirstOrDefault(h => !h.Skep && !h.Langstroth && !h.Colony) is { } pot)
            {
                work = Work.Fill;
                SetStatus("beekeeper-moving");
                return GoWork(pot.Pos);
            }
            if (broods.FirstOrDefault() is { } brood)
            {
                work = Work.Brood;
                SetStatus("beekeeper-brood");
                return GoWork(brood.Pos);
            }
            // A Langstroth hive it is setting up (0.214.0): a brood box made from a super and a brood top gets these bees.
            if (m.BuildsLangstroth(hut) && m.PackCount(citizen, ColonyManager.IsLangSuper) > 0 && m.PackCount(citizen, ColonyManager.IsBroodTop) > 0
                && hives.FirstOrDefault(h => h.Langstroth && h.NoBrood && !h.BaseOnly && !h.LoneBrood) is { } open)
            {
                work = Work.AddBrood;
                SetStatus("beekeeper-lang-brood");
                return GoWork(open.Pos);
            }
            // The hive spots of the design first (0.213.31, Beehive markers), then anywhere fitting near the hut.
            if ((m.DesignHiveSpot(colony, hut) ?? m.SkepSpot(colony, hut.HutPos, 2, System.Math.Max(3, radius - 1), 4, 4)) is { } spot && !IsUnreachable(spot))
            {
                work = Work.Place;
                SetStatus("beekeeper-placing");
                return GoWork(spot);
            }
            SetStatus("beekeeper-no-spot");
        }

        // Full honey pots on ceramic hives: scraped with the knife, the bees stay.
        if (ceramic && hives.FirstOrDefault(h => !h.Skep && !h.Langstroth && h.Full) is { } fullPot)
        {
            work = Work.Scrape;
            SetStatus("beekeeper-scraping");
            return GoWork(fullPot.Pos);
        }

        // A ceramic hive without its honey pot.
        if (ceramic && hives.FirstOrDefault(h => !h.Skep && !h.Langstroth && h.NoTop) is { } bare)
        {
            if (m.PackCount(citizen, ColonyManager.IsHoneyPot) > 0)
            {
                work = Work.PutTop;
                SetStatus("beekeeper-honeypot");
                return GoWork(bare.Pos);
            }
            if (!m.PackFull(citizen) && storage.FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && ColonyManager.IsHoneyPot(s.Itemstack))) is { } potChest)
            {
                SetStatus("beekeeper-fetching");
                return FetchSupplies(potChest.Pos, ColonyManager.IsHoneyPot, 1);
            }
            // None on hand (0.213.33): the Potter is asked for one.
            if (hut.HiveType == "ceramic") m.EnsureCraftRequest(colony, hut, ColonyManager.GoldenCombsModId + ":hivetop-*-fired", 1);
        }

        // Hive type "Ceramic hives" (0.213.33, Aaron): the beekeeper sets the hives up itself. One at a time: a fired
        // brood pot from the Potter goes on a free Beehive marker (else a fitting spot near the hut); its honey pot follows above.
        if (fillCeramic && hut.HiveType == "ceramic" && count < limit && !hives.Any(h => !h.Skep && !h.Langstroth && (!h.Colony || h.NoTop)))
        {
            if (m.PackCount(citizen, ColonyManager.IsBroodPot) > 0)
            {
                if ((m.DesignHiveSpot(colony, hut) ?? m.SkepSpot(colony, hut.HutPos, 2, System.Math.Max(3, radius - 1), 4, 4)) is { } potSpot && !IsUnreachable(potSpot))
                {
                    work = Work.SetPot;
                    SetStatus("beekeeper-setpot");
                    return GoWork(potSpot);
                }
            }
            else if (!m.PackFull(citizen) && storage.FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && ColonyManager.IsBroodPot(s.Itemstack))) is { } broodChest)
            {
                SetStatus("beekeeper-fetching");
                return FetchSupplies(broodChest.Pos, ColonyManager.IsBroodPot, 1);
            }
            else m.EnsureCraftRequest(colony, hut, ColonyManager.GoldenCombsModId + ":ceramicbroodpot-*-notop", 1);
        }

        // Langstroth hives it sets up itself (0.214.0): base, supers, brood box and the Frame Rack.
        string? frameNote = null;
        if (m.BuildsLangstroth(hut) && PlanLangstroth(colony, citizen, hut, storage, scan, hives, count, limit, ref frameNote, out bool langWalk)) return langWalk;

        // Langstroth hives: frames out, to the Frame Rack, and back in.
        if (langstroth && PlanFrames(colony, citizen, hut, storage, scan, hives, ref frameNote, out bool frameWalk)) return frameWalk;

        // Full skeps: harvested, unless that would take the last colony.
        bool keptLast = false;
        if (hives.FirstOrDefault(h => h.Skep && h.Colony && h.Full) is { } fullSkep)
        {
            if (m.MayHarvestSkep(hut, scan))
            {
                work = Work.Harvest;
                SetStatus("beekeeper-harvesting");
                return GoWork(fullSkep.Pos);
            }
            keptLast = true;
        }

        // An empty ceramic hive gets a colony: one from the hut storage, or a spare skep in the Work area (one skep always stays, for swarms).
        if ((fillCeramic && hives.Any(h => !h.Skep && !h.Langstroth && !h.Colony) || broods.Count > 0) && !m.PackFull(citizen))
        {
            if (storage.FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && ColonyManager.IsColonySkepStack(s.Itemstack))) is { } beeChest)
            {
                SetStatus("beekeeper-moving");
                return FetchSupplies(beeChest.Pos, ColonyManager.IsColonySkepStack, 1);
            }
            var skeps = hives.Where(h => h.Skep && h.Colony && !h.Full).ToList();
            if (skeps.Count >= 2)
            {
                work = Work.Lift;
                SetStatus("beekeeper-moving");
                return GoWork(skeps[skeps.Count - 1].Pos);
            }
        }

        // Swarms: an empty skep near each colony skep, so its bees have somewhere to go.
        if (m.ApiaryCatchesSwarms(hut) && count < limit)
        {
            foreach (var hive in hives.Where(h => h.Skep && h.Colony))
            {
                if (m.EmptySkepNear(hive.Pos)) continue;
                if (m.PackCount(citizen, ColonyManager.IsEmptySkepStack) == 0)
                {
                    if (FetchEmptySkep(colony, hut, citizen, storage, out bool walks)) return walks;
                    needsSkep = true;
                    break;
                }
                if ((m.DesignHiveSpot(colony, hut, hive.Pos, 7) ?? m.SkepSpot(colony, hive.Pos, 2, 5, 3, 2)) is { } spot && !IsUnreachable(spot))
                {
                    work = Work.SetSwarm;
                    SetStatus("beekeeper-swarm");
                    return GoWork(spot);
                }
            }
        }

        // Wild hives the gatherer marked: an empty skep by each, brought home once bees moved in.
        if (m.ApiaryBringsWild(hut))
        {
            foreach (var wild in m.MarkedWildHives(colony, hut))
            {
                if (IsUnreachable(wild)) continue;
                if (m.WildSkepBy(hut, wild) is { } set)
                {
                    if (!IsUnreachable(set) && !m.PackFull(citizen) && ColonyManager.IsColonySkepBlock(entity.World.BlockAccessor.GetBlock(set)))
                    {
                        work = Work.LiftWild;
                        SetStatus("beekeeper-wild-bring");
                        return GoWork(set);
                    }
                    continue;
                }
                if (count >= limit) continue;
                if (m.PackCount(citizen, ColonyManager.IsEmptySkepStack) == 0)
                {
                    if (FetchEmptySkep(colony, hut, citizen, storage, out bool walks)) return walks;
                    needsSkep = true;
                    break;
                }
                var spot = m.SkepSpot(colony, wild, 2, 5, 7, 3);
                if (spot == null || IsUnreachable(spot))
                {
                    // Too high up a tree, or nowhere to stand a skep: leave it for a while.
                    MarkUnreachable(wild);
                    continue;
                }
                work = Work.SetWild;
                SetStatus("beekeeper-wild-set");
                return GoWork(spot);
            }
        }

        // Beeswax (0.214.1, Aaron): with no fruit press in the colony, the beekeeper squeezes honeycomb into a bucket.
        if (PlanSqueeze(colony, citizen, hut, storage, out bool squeezeWalk)) return squeezeWalk;

        SetStatus(scan.Hives.Count == 0 && hut.WildSkeps.Count == 0 ? "beekeeper-no-hives"
            : keptLast ? "beekeeper-keeping-last"
            : needsSkep ? "beekeeper-needs-skep"
            : frameNote ?? waxNote ?? "beekeeper-waiting");
        return false;
    }

    /// <summary>
    /// Squeezing honeycomb for beeswax while the colony is short of it and no Cook's Hut has a fruit press: one comb at a
    /// time into a bucket it carries, by the Apiary, as a player does. Fetches comb and a bucket first, else asks for a
    /// bucket. True when there is something to do (walks is then the plan).
    /// </summary>
    bool PlanSqueeze(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage, out bool walks)
    {
        var m = manager!;
        walks = false;
        squeezing = false;
        waxNote = null;
        int wanted = m.BeeswaxWanted(colony);
        if (wanted <= 0 || m.WaxByPress(colony) || m.HoneyLiquid() is not { } honey) return false;
        var pack = m.PackItems(citizen);
        bool hasComb = pack.Any(ColonyManager.IsHoneycomb);
        if (!hasComb && m.HoneycombChest(colony, hut, IsUnreachable) == null) return false;
        squeezing = true;
        if (!pack.Any(s => ColonyManager.BucketRoom(s, honey) >= 0.2f))
        {
            if (!m.PackFull(citizen) && m.BucketChest(colony, hut, honey, IsUnreachable) is { } bucketChest)
            {
                SetStatus("beekeeper-wax-bucket");
                walks = FetchSupplies(bucketChest.Pos, s => ColonyManager.BucketRoom(s, honey) >= 0.2f, 1);
                return true;
            }
            m.EnsureCraftRequest(colony, hut, "game:woodbucket", 1);
            waxNote = "beekeeper-wax-needs-bucket";
            squeezing = false;
            return false;
        }
        if (hasComb)
        {
            work = Work.Squeeze;
            workRange = 2.5f;
            SetStatus("beekeeper-squeezing");
            walks = GoWork(hut.HutPos);
            return true;
        }
        if (!m.PackFull(citizen) && m.HoneycombChest(colony, hut, IsUnreachable) is { } chest)
        {
            SetStatus("beekeeper-wax-fetching");
            walks = FetchSupplies(chest.Pos, ColonyManager.IsHoneycomb, System.Math.Max(1, System.Math.Min(8, wanted)));
            return true;
        }
        squeezing = false;
        return false;
    }

    /// <summary>
    /// The Langstroth frame work, in order: frames it carries to the Frame Rack, lined frames back into free spots,
    /// waxed twine, frame liners or lined frames from the hut when the hives need them (or asks couriers), then
    /// full, worn or empty frames out of a hive. True when there is work (walks is then the plan).
    /// </summary>
    bool PlanFrames(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage, ColonyManager.ApiaryScan scan,
        List<ColonyManager.ApiaryHive> hives, ref string? note, out bool walks)
    {
        var m = manager!;
        walks = false;
        var langs = hives.Where(h => h.Langstroth && !h.LoneBrood).ToList();
        if (langs.Count == 0) return false;
        bool rack = scan.Rack != null && !IsUnreachable(scan.Rack);

        if (m.CarriesRackWork(citizen))
        {
            if (rack)
            {
                work = Work.Rack;
                rackScrapes = m.PackCount(citizen, s => ColonyManager.IsBeeFrame(s) && s.Collectible.Variant["harvestable"] == "harvestable") > 0;
                SetStatus("beekeeper-rack");
                walks = GoWork(scan.Rack!);
                return true;
            }
            note = "beekeeper-no-rack";
        }

        int lined = m.PackCount(citizen, ColonyManager.IsLinedFrame);
        if (lined > 0 && langs.FirstOrDefault(h => h.Room > 0) is { } open)
        {
            work = Work.PutFrames;
            SetStatus("beekeeper-frames-in");
            walks = GoWork(open.Pos);
            return true;
        }

        bool twine = m.PackCount(citizen, ColonyManager.IsFrameTwine) > 0, liner = m.PackCount(citizen, ColonyManager.IsFrameLiner) > 0;
        if (!m.PackFull(citizen))
        {
            int want = m.Config.BeekeeperFrameRequest;
            if (!twine && langs.Any(h => h.WornFrames > 0) && Supply(colony, hut, storage, ColonyManager.IsFrameTwine, want, out walks)) return true;
            if (!liner && langs.Any(h => h.EmptyFrames > 0) && Supply(colony, hut, storage, ColonyManager.IsFrameLiner, want, out walks)) return true;
            int room = langs.Sum(h => h.Room);
            if (room > 0 && Supply(colony, hut, storage, ColonyManager.IsLinedFrame, System.Math.Min(room, ColonyManager.FramesPerSuperCount), out walks)) return true;
            // Frames for the supers it set up (0.214.0): empty frames from the Sawmill, lined at the Frame Rack with liners it
            // cuts from waxed linen (the Tanner waxes it).
            if (room > 0 && m.BuildsLangstroth(hut) && m.PackCount(citizen, ColonyManager.IsLinedFrame) == 0)
            {
                if (m.PackCount(citizen, ColonyManager.IsEmptyFrame) == 0)
                {
                    if (Supply(colony, hut, storage, ColonyManager.IsEmptyFrame, System.Math.Min(room, ColonyManager.FramesPerSuperCount), out walks)) return true;
                    m.EnsureCraftRequest(colony, hut, ColonyManager.LangCode("frame", m.HiveWood(colony, hut)), System.Math.Min(room, ColonyManager.FramesPerSuperCount));
                    note = "beekeeper-lang-frames";
                }
                else if (!liner)
                {
                    if (m.PackCount(citizen, ColonyManager.IsWaxedLinen) > 0)
                    {
                        work = Work.Liners;
                        workRange = 2.5f;
                        SetStatus("beekeeper-liners");
                        walks = GoWork(hut.HutPos);
                        return true;
                    }
                    if (Supply(colony, hut, storage, ColonyManager.IsFrameLiner, m.Config.BeekeeperFrameRequest, out walks)) return true;
                    if (Supply(colony, hut, storage, ColonyManager.IsWaxedLinen, 2, out walks)) return true;
                    m.EnsureCraftRequest(colony, hut, "game:linen-waxed-down", 2);
                    note = "beekeeper-lang-liners";
                }
            }
        }

        if (!m.PackFull(citizen) && langs.FirstOrDefault(h => h.FullFrames > 0 || twine && h.WornFrames > 0 || liner && h.EmptyFrames > 0) is { } hive)
        {
            if (rack)
            {
                work = Work.TakeFrames;
                SetStatus("beekeeper-frames-out");
                walks = GoWork(hive.Pos);
                return true;
            }
            note = "beekeeper-no-rack";
        }
        return false;
    }

    /// <summary>
    /// Setting up Langstroth hives (0.214.0), in order: a super on a bare base, a brood box with bees on a hive that has
    /// none, a new base while it has fewer hives than config ApiaryLangstrothHives, a Frame Rack, and another super on a
    /// hive whose frames are half full. Parts come from the hut storage, or are asked of the Sawmill. True when there is
    /// work (walks is then the plan).
    /// </summary>
    bool PlanLangstroth(Colony colony, CitizenRecord citizen, Building hut, List<BlockEntityContainer> storage, ColonyManager.ApiaryScan scan,
        List<ColonyManager.ApiaryHive> hives, int count, int limit, ref string? note, out bool walks)
    {
        var m = manager!;
        walks = false;
        var langs = hives.Where(h => h.Langstroth && !h.LoneBrood).ToList();
        string wood = m.HiveWood(colony, hut);
        int Have(ItemMatch match) => m.PackCount(citizen, match);
        bool Fetch(ItemMatch match, int want, out bool w)
        {
            w = false;
            if (m.PackFull(citizen) || storage.FirstOrDefault(c => !IsUnreachable(c.Pos) && c.Inventory.Any(s => !s.Empty && match(s.Itemstack))) is not { } chest) return false;
            SetStatus("beekeeper-fetching");
            w = FetchSupplies(chest.Pos, match, want);
            return true;
        }

        // A bare base: a super on it.
        if (langs.FirstOrDefault(h => h.BaseOnly) is { } bare)
        {
            if (Have(ColonyManager.IsLangSuper) > 0)
            {
                work = Work.AddSuper;
                SetStatus("beekeeper-lang-super");
                walks = GoWork(bare.Pos);
                return true;
            }
            if (Fetch(ColonyManager.IsLangSuper, 2, out walks)) return true;
            m.EnsureCraftRequest(colony, hut, ColonyManager.LangCode("super", wood), 2);
            note = "beekeeper-lang-parts";
        }
        // A hive with no brood box: one made from an empty super and a brood top, with the bees of a skep.
        else if (langs.FirstOrDefault(h => h.NoBrood && !h.BaseOnly) is { } open)
        {
            bool super = Have(ColonyManager.IsLangSuper) > 0, top = Have(ColonyManager.IsBroodTop) > 0, bees = Have(ColonyManager.IsColonySkepStack) > 0;
            if (super && top && bees)
            {
                work = Work.AddBrood;
                SetStatus("beekeeper-lang-brood");
                walks = GoWork(open.Pos);
                return true;
            }
            if (!super && Fetch(ColonyManager.IsLangSuper, 1, out walks)) return true;
            if (!top && Fetch(ColonyManager.IsBroodTop, 1, out walks)) return true;
            if (!super) m.EnsureCraftRequest(colony, hut, ColonyManager.LangCode("super", wood), 1);
            if (!top) m.EnsureCraftRequest(colony, hut, ColonyManager.LangCode("broodtop", wood), 1);
            if (super && top && !bees)
            {
                if (Fetch(ColonyManager.IsColonySkepStack, 1, out walks)) return true;
                // A spare skep colony from the Work area (one always stays).
                var skeps = hives.Where(h => h.Skep && h.Colony && !h.Full).ToList();
                if (skeps.Count >= 2 && !m.PackFull(citizen))
                {
                    work = Work.Lift;
                    SetStatus("beekeeper-moving");
                    walks = GoWork(skeps[skeps.Count - 1].Pos);
                    return true;
                }
                note = "beekeeper-lang-bees";
            }
            else note = "beekeeper-lang-parts";
        }
        // A new hive.
        else if (langs.Count < m.Config.ApiaryLangstrothHives && count < limit)
        {
            if (Have(ColonyManager.IsLangBase) > 0)
            {
                int radius = m.GatherRadius(hut);
                if ((m.DesignHiveSpot(colony, hut) ?? m.SkepSpot(colony, hut.HutPos, 2, System.Math.Max(3, radius - 1), 4, 4)) is { } spot && !IsUnreachable(spot))
                {
                    work = Work.SetBase;
                    SetStatus("beekeeper-lang-base");
                    walks = GoWork(spot);
                    return true;
                }
                note = "beekeeper-no-spot";
            }
            else if (Fetch(ColonyManager.IsLangBase, 1, out walks)) return true;
            else
            {
                // Everything for one hive at once, so the Sawmill and the Tanner can start on all of it.
                m.EnsureCraftRequest(colony, hut, ColonyManager.LangCode("base", wood), 1);
                m.EnsureCraftRequest(colony, hut, ColonyManager.LangCode("super", wood), 2);
                m.EnsureCraftRequest(colony, hut, ColonyManager.LangCode("broodtop", wood), 1);
                m.EnsureCraftRequest(colony, hut, ColonyManager.LangCode("frame", wood), ColonyManager.FramesPerSuperCount);
                note = "beekeeper-lang-parts";
            }
        }

        // The Frame Rack, once there is a hive.
        if (scan.Rack == null && langs.Count > 0)
        {
            if (Have(ColonyManager.IsFrameRack) > 0)
            {
                if (m.SkepSpot(colony, hut.HutPos, 1, 4, 3, 3) is { } rackSpot && !IsUnreachable(rackSpot))
                {
                    work = Work.SetRack;
                    SetStatus("beekeeper-lang-rack");
                    walks = GoWork(rackSpot);
                    return true;
                }
            }
            else if (Fetch(ColonyManager.IsFrameRack, 1, out walks)) return true;
            else m.EnsureCraftRequest(colony, hut, ColonyManager.LangCode("rack", wood), 1);
        }

        // More supers as the hive fills: all spots have frames and half of them are full.
        if (langs.FirstOrDefault(h => !h.BaseOnly && !h.NoBrood && h.Room == 0 && h.Supers > 0 && h.Supers < m.Config.ApiaryLangstrothMaxSupers
            && h.FullFrames * 2 >= h.Supers * ColonyManager.FramesPerSuperCount) is { } filling)
        {
            if (Have(ColonyManager.IsLangSuper) > 0)
            {
                work = Work.AddSuper;
                SetStatus("beekeeper-lang-super");
                walks = GoWork(filling.Pos);
                return true;
            }
            if (Fetch(ColonyManager.IsLangSuper, 1, out walks)) return true;
            m.EnsureCraftRequest(colony, hut, ColonyManager.LangCode("super", wood), 1);
        }
        return false;
    }

    /// <summary>Fetches something from the hut storage, or asks couriers for it when the warehouse has some. True when there is one to fetch.</summary>
    bool Supply(Colony colony, Building hut, List<BlockEntityContainer> storage, ItemMatch match, int want, out bool walks)
    {
        var m = manager!;
        walks = false;
        if (storage.FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && match(s.Itemstack))) is { } chest)
        {
            SetStatus("beekeeper-fetching-frames");
            walks = FetchSupplies(chest.Pos, match, want);
            return true;
        }
        if (m.CodeInWarehouse(colony, match) is { } code) m.EnsureCraftRequest(colony, hut, code, want);
        return false;
    }

    /// <summary>Gets an empty skep from the hut storage, or asks couriers for some. True when there is one to fetch (walks is then the plan).</summary>
    bool FetchEmptySkep(Colony colony, Building hut, CitizenRecord citizen, List<BlockEntityContainer> storage, out bool walks)
    {
        var m = manager!;
        walks = false;
        if (!m.PackFull(citizen) && storage.FirstOrDefault(c => c.Inventory.Any(s => !s.Empty && ColonyManager.IsEmptySkepStack(s.Itemstack))) is { } chest)
        {
            SetStatus("beekeeper-fetching");
            walks = FetchSupplies(chest.Pos, ColonyManager.IsEmptySkepStack, 2);
            return true;
        }
        if (m.CodeInWarehouse(colony, ColonyManager.IsEmptySkepStack) is { } code) m.EnsureCraftRequest(colony, hut, code, m.Config.BeekeeperSkepRequest);
        return false;
    }

    protected override string WorkAnimation(ItemSlot? hand) => work == Work.Squeeze && SettlerAnimations.PlayerAnimations.Contains("squeezehoneycomb") ? "squeezehoneycomb"
        : work == Work.Scrape || work == Work.Rack && rackScrapes ? "knifecut"
        : SettlerAnimations.PlayerAnimations.Contains("placeblock") ? "placeblock" : "interactstatic";

    protected override void DoWork(Colony colony, CitizenRecord citizen, Building hut)
    {
        var m = manager!;
        switch (work)
        {
            case Work.Harvest:
                m.HarvestSkep(colony, hut, citizen, target);
                break;
            case Work.Scrape:
                if (Hand is { } hand && m.ScrapeHoneyPot(colony, hut, citizen, target, entity, hand)) SyncHand();
                break;
            case Work.PutTop:
                m.PutHoneyPot(colony, hut, citizen, target);
                break;
            case Work.Fill:
                m.FillBroodPot(colony, hut, citizen, target);
                break;
            case Work.Lift:
                m.LiftSkep(colony, citizen, hut, target);
                break;
            case Work.Place:
                if (!m.SetSkep(colony, citizen, target, true)) MarkUnreachable(target);
                m.ForgetApiaryScan(hut);
                break;
            case Work.SetPot:
                if (!m.SetBroodPot(colony, citizen, target)) MarkUnreachable(target);
                m.ForgetApiaryScan(hut);
                break;
            case Work.SetSwarm:
                if (m.SetSkep(colony, citizen, target, false)) m.AddStat(hut, "swarms");
                else MarkUnreachable(target);
                m.ForgetApiaryScan(hut);
                break;
            case Work.SetWild:
                if (m.SetSkep(colony, citizen, target, false))
                {
                    hut.WildSkeps.Add(target.Copy());
                    m.MarkDirty(colony);
                }
                else MarkUnreachable(target);
                break;
            case Work.TakeFrames:
                if (m.TakeFrames(colony, hut, citizen, target) == 0) MarkUnreachable(target);
                break;
            case Work.Rack:
                if (!m.WorkFrames(colony, hut, citizen, target, entity, Hand)) MarkUnreachable(target);
                else SyncHand();
                break;
            case Work.PutFrames:
                if (m.PutFrames(colony, hut, citizen, target) == 0) MarkUnreachable(target);
                break;
            case Work.Brood:
                if (!m.FillBroodBox(colony, hut, citizen, target)) MarkUnreachable(target);
                break;
            case Work.SetBase:
                if (!m.SetLangstrothBase(colony, hut, citizen, target)) MarkUnreachable(target);
                break;
            case Work.AddSuper:
                m.AddLangstrothSuper(colony, hut, citizen, target);
                break;
            case Work.AddBrood:
                m.AddLangstrothBrood(colony, hut, citizen, target);
                break;
            case Work.SetRack:
                if (!m.SetFrameRack(colony, hut, citizen, target)) MarkUnreachable(target);
                break;
            case Work.Squeeze:
                if (!m.SqueezeHoneycomb(colony, citizen, hut, target)) MarkUnreachable(target);
                break;
            case Work.Liners:
                if (m.MakeFrameLiners(colony, hut, citizen, entity, Hand)) SyncHand();
                break;
            case Work.LiftWild:
                if (m.LiftSkep(colony, citizen, hut, target))
                {
                    hut.WildSkeps.RemoveAll(p => p.Equals(target));
                    m.AddStat(hut, "wild");
                    m.MarkDirty(colony);
                }
                break;
        }
        work = Work.None;
    }

    protected override string DescribeWork() => Lang.Get("createacolony:activity-beekeeper-" + (work == Work.None ? "idle" : work.ToString().ToLowerInvariant()));
}
