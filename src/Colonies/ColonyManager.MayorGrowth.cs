using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace CreateAColony.Colonies;

/// <summary>
/// The Mayor grows the colony where Aaron had to step in during test 5 (patch after test 5, 0.214.0, his picks of
/// 5 December):
/// - it moves a worker from a job the colony can spare into an empty hut that holds something up (bug 6), at most
///   once a game day, never a settler whose job a player chose;
/// - it lays a new field by the farm when every field is full and food is short (step-in 2);
/// - a second Builder's Hut when several builds wait for more than a game day (step-in 3);
/// - a second Forester's Hut when firewood stays short for a game day (step-in 4);
/// - the Miner's Hut as soon as a prospector has found a deposit (step-in 5).
/// </summary>
public partial class ColonyManager
{
    // ---- Moving a worker into a hut that holds the colony up (bug 6) -------------------------------------

    /// <summary>
    /// Once a game day: an empty hut (no worker) whose work an open request has waited on for MayorShortHours gets a
    /// worker from a job the colony can spare. Jobless settlers are hired first by auto hiring; this is for when
    /// everybody already has a job. True when someone was moved.
    /// </summary>
    public bool MayorMovesWorker(Colony colony, CitizenRecord mayor)
    {
        if (!Config.MayorMovesWorkers || BailiffHires(colony)) return false;
        int day = (int)sapi.World.Calendar.TotalDays;
        if (colony.MayorLastMoveDay >= day) return false;
        double hours = sapi.World.Calendar.TotalHours;

        // Hut types the colony waits on: the maker of each request open long enough.
        var waitedOn = new Dictionary<string, string>();
        foreach (var r in colony.Requests.Where(r => r.Remaining > 0 && r.RequestedBy != MayorTag))
        {
            if (!colony.MayorShortSince.TryGetValue(r.RequestId, out double since) || hours - since < Config.MayorShortHours) continue;
            if (MakerTypeFor(colony, r.ItemCode) is { } maker && !waitedOn.ContainsKey(maker)) waitedOn[maker] = ThingName(r.ItemCode);
        }
        if (waitedOn.Count == 0) return false;

        var empty = colony.Buildings
            .Where(b => !b.Removing && !b.IsStation && b.TakesAutoHires && waitedOn.ContainsKey(b.Type) && JobOf(b.Type) is { } j
                && j != Jobs.Mayor && j != Jobs.Priest && j != Jobs.Bailiff
                && (b.Level >= 1 || StartsUnbuilt(b.Type)) && WorkersAt(colony, b).Count == 0 && FreePlaces(colony, b) > 0
                && MissingTool(colony, b.Type) == null)
            .OrderBy(b => b.BuildingId).FirstOrDefault();
        if (empty == null) return false;
        string job = JobOf(empty.Type)!;

        var donor = SpareWorker(colony, waitedOn.Keys.ToHashSet(), job);
        if (donor == null)
        {
            MayorNote(colony, $"The {BuildingName(empty)} has no worker and nobody can be spared.");
            return false;
        }
        string oldJob = donor.JobCode ?? "";
        TakeJob(donor, empty, job);
        colony.MayorLastMoveDay = day;
        LogEvent(colony, "event-mayor-moved", mayor.Name, donor.Name, "@job-" + oldJob, "@job-" + job, BuildingName(empty), waitedOn[empty.Type]);
        Mod.Logger.Notification("[mayor] {0}: {1} moved {2} from {3} to {4} at {5}, the colony waits for {6}",
            colony.Name, mayor.Name, donor.Name, oldJob, job, BuildingName(empty), waitedOn[empty.Type]);
        Diary(donor, "the mayor made me the " + job + ", the colony waits for " + waitedOn[empty.Type]);
        MarkDirty(colony);
        return true;
    }

    /// <summary>
    /// The settler the colony can best spare for another job: a second worker of the same job first, then an
    /// Explorer, a Guard when there are others, a Hunter or Gatherer while food is plentiful. Never a Builder, a Mayor,
    /// a settler whose job a player set, or one whose own hut is waited on.
    /// </summary>
    CitizenRecord? SpareWorker(Colony colony, HashSet<string> waitedOn, string toJob)
    {
        var grown = colony.Citizens.Where(c => c.Alive && !c.Visitor && !c.IsChild && c.JobCode != null && !c.JobSetByPlayer
            && c.JobCode != toJob && c.JobCode is not (Jobs.Builder or Jobs.Mayor or Jobs.Priest or Jobs.Bailiff)).ToList();
        bool plenty = FoodDays(colony) >= Config.MayorFoodDaysLow * 2;
        int Score(CitizenRecord c)
        {
            var hut = c.WorkplacePos == null ? null : GetBuilding(colony, c.WorkplacePos);
            if (hut != null && waitedOn.Contains(hut.Type)) return -1;
            int sameJob = colony.Citizens.Count(o => o.Alive && !o.Visitor && o.JobCode == c.JobCode);
            if (sameJob > 1 && c.JobCode != Jobs.Farmer && c.JobCode != Jobs.Cook) return 5;
            if (c.JobCode == Jobs.Explorer) return 4;
            if (c.JobCode == Jobs.Guard && sameJob > 1) return 3;
            if (plenty && c.JobCode == Jobs.Hunter) return 2;
            if (plenty && c.JobCode == Jobs.Gatherer && sameJob > 1) return 1;
            return -1;
        }
        return grown.Select(c => (C: c, S: Score(c))).Where(x => x.S >= 0).OrderByDescending(x => x.S).ThenBy(x => x.C.CitizenId).Select(x => x.C).FirstOrDefault();
    }

    // ---- A new field (step-in 2) --------------------------------------------------------------------------

    /// <summary>
    /// Once a game day: when food is under MayorFieldFoodDays, a Farmer's Hut has a farmer, and every field is in use
    /// (no bare ground left to sow), the Mayor sets a Field marker down next to the farm, on open soil. True when it did.
    /// </summary>
    public bool MayorAddsField(Colony colony, CitizenRecord mayor)
    {
        if (!Config.MayorAddsFields) return false;
        int day = (int)sapi.World.Calendar.TotalDays;
        if (colony.MayorLastFieldDay >= day) return false;
        if (FoodDays(colony) >= Config.MayorFieldFoodDays) return false;
        var farm = colony.Buildings.FirstOrDefault(b => b.Type == BuildingTypes.Farmer && !b.Removing && WorkersAt(colony, b).Count > 0);
        if (farm == null) return false;
        int farmers = colony.Citizens.Count(c => c.Alive && c.JobCode == Jobs.Farmer);
        if (colony.Fields.Count >= Math.Max(1, farmers) * Math.Max(1, Config.FieldsPerFarmer)) return false;
        var ba = sapi.World.BlockAccessor;
        // Every field in use: no ground left that is not farmland with a crop on it.
        foreach (var field in colony.Fields)
        {
            if (ba.GetChunkAtBlockPos(field.Pos) == null) return false;
            foreach (var ground in FieldGround(field))
            {
                if (ba.GetBlockEntity(ground) is not BlockEntityFarmland) return false;
                if (ba.GetBlock(ground.UpCopy()) is not BlockCrop) return false;
            }
        }
        var marker = sapi.World.GetBlock(new AssetLocation("createacolony:fieldmarker"));
        if (marker == null || marker.Id == 0) return false;
        var spot = NewFieldSpot(colony, farm);
        colony.MayorLastFieldDay = day;
        if (spot == null)
        {
            MayorNote(colony, "Food: every field is full, but there is no open ground for another one near the farm.");
            return false;
        }
        ba.SetBlock(marker.Id, spot);
        ba.MarkBlockDirty(spot);
        AddField(colony, spot);
        LogEvent(colony, "event-mayor-field", mayor.Name, BuildingName(farm));
        Mod.Logger.Notification("[mayor] {0}: {1} laid a new field at {2} by the {3}", colony.Name, mayor.Name, spot, BuildingName(farm));
        MarkDirty(colony);
        return true;
    }

    /// <summary>
    /// Where a new field's marker goes: next to an existing field (or the farm), one field width away, on soil that is
    /// mostly open ground of the colony and clear of buildings. Null when nothing fits.
    /// </summary>
    BlockPos? NewFieldSpot(Colony colony, Building farm)
    {
        var ba = sapi.World.BlockAccessor;
        int r = Math.Max(1, Config.FieldRadius);
        int step = r * 2 + 1;
        var origins = colony.Fields.Select(f => f.Pos).DefaultIfEmpty(farm.HutPos).ToList();
        var tried = new HashSet<(int, int)>();
        foreach (var from in origins)
        foreach (var (dx, dz) in new[] { (step, 0), (-step, 0), (0, step), (0, -step), (step, step), (-step, step), (step, -step), (-step, -step) })
        {
            int x = from.X + dx, z = from.Z + dz;
            if (!tried.Add((x, z))) continue;
            if (colony.Fields.Any(f => Math.Abs(f.Pos.X - x) < step && Math.Abs(f.Pos.Z - z) < step)) continue;
            int y = ba.GetTerrainMapheightAt(new BlockPos(x, 0, z));
            var ground = new BlockPos(x, y, z);
            var spot = ground.UpCopy();
            if (Math.Abs(spot.Y - farm.HutPos.Y) > 4 || !CanWorkAt(colony, spot) || NearBuilding(colony, spot)) continue;
            if (ba.GetBlock(spot).Replaceable < 6000 || ba.GetBlock(spot.UpCopy()).Replaceable < 6000) continue;
            if (ba.GetBlock(spot, BlockLayersAccess.Fluid).Id != 0) continue;
            // Mostly soil around it, level with the marker.
            int soil = 0, all = 0;
            for (int ox = -r; ox <= r; ox++)
            for (int oz = -r; oz <= r; oz++)
            {
                if (ox == 0 && oz == 0) continue;
                all++;
                var g = new BlockPos(x + ox, y, z + oz);
                var b = ba.GetBlock(g);
                if (b.Code?.Path is { } p && (p.StartsWith("soil-") || p.StartsWith("farmland-")) && ba.GetBlock(g.UpCopy()).Replaceable >= 5000) soil++;
            }
            if (soil * 4 >= all * 3) return spot;
        }
        return null;
    }

    // ---- More huts of a kind, and the Miner (step-ins 3 to 5) ---------------------------------------------

    /// <summary>
    /// Build steps for step-ins 3 to 5: a second Builder's Hut when MayorBuildsWaitingForBuilder builds have waited a
    /// game day, a second Forester's Hut when firewood has been short for a game day, and the Miner's Hut once a
    /// deposit has been found. Null when none is due.
    /// </summary>
    MayorPlan? GrowthStep(Colony colony, CitizenRecord mayor, bool room, ref string? why)
    {
        double hours = sapi.World.Calendar.TotalHours;
        var builds = OpenBuilds(colony);
        if (Config.MayorBuildsWaitingForBuilder > 0 && builds.Count >= Config.MayorBuildsWaitingForBuilder
            && CountOf(colony, BuildingTypes.Builder) < 2 && !Skipped(colony, BuildingTypes.Builder)
            && colony.Requests.Any(r => r.Remaining > 0 && RequestHoldsUpBuild(colony, r)
                && colony.MayorShortSince.TryGetValue(r.RequestId, out double since) && hours - since >= 24)
            && NewBuilding(colony, BuildingTypes.Builder, "mayor-why-builds-waiting", new[] { builds.Count.ToString() }) is { } builder)
            return builder;

        if (Config.MayorSecondForester && CountOf(colony, BuildingTypes.Forester) is > 0 and < 2 && !Skipped(colony, BuildingTypes.Forester))
        {
            var firewood = sapi.World.GetItem(new AssetLocation("game:firewood"));
            var sample = firewood == null ? null : new ItemStack(firewood);
            bool short_ = sample != null && colony.Requests.Any(r => r.Remaining > 0 && r.RequestedBy != MayorTag && Matcher(r.ItemCode)(sample)
                && colony.MayorShortSince.TryGetValue(r.RequestId, out double since) && hours - since >= 24);
            if (short_ && room && NewBuilding(colony, BuildingTypes.Forester, "mayor-why-firewood", Array.Empty<string>()) is { } forester)
                return forester;
        }

        if (Config.MayorMinerOnDeposit && CountOf(colony, BuildingTypes.Miner) == 0 && !Skipped(colony, BuildingTypes.Miner)
            && colony.OreSites.Any(s => s.Ores.Any(o => o.Ppt > 0 || o.Factor > 0))
            && ForNeed(colony, mayor, BuildingTypes.Miner, "mayor-why-deposit", Array.Empty<string>(), room, ref why) is { } miner)
            return miner;
        return null;
    }
}
