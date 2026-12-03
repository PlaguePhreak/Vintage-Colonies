using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace CreateAColony.Colonies;

/// <summary>
/// The job picker (0.207.0, Aaron's design doc "How settlers get their jobs"). The Mayor, the Bailiff and auto hiring
/// all fill huts the same way:
/// - who: a jobless grown settler whose traits don't rule the job out (a Pacifist is never a Guard or a Hunter),
///   scored by skill level x 10, passion x 15, +10 for a job they like (their job trait) and -10 for one they dislike
///   (config JobDislikes), the one longest in the colony on a tie;
/// - which huts: only those whose worker can work now (config HutTools: the colony has the tool, or a working
///   Primitive Craftsman can make it), in this order: start huts in start order, food huts when food is low, huts
///   nobody works at, the rest, guard posts last;
/// - who hires: the Bailiff when one is on duty and gives jobs, otherwise the Mayor and auto hiring. The Mayor still
///   picks the first Builder even with a Bailiff, so building never waits.
/// </summary>
public partial class ColonyManager
{
    // ---- Who ------------------------------------------------------------------------------------

    /// <summary>+1 for a job the settler likes (their job trait is for it), -1 for one they dislike, else 0.</summary>
    public int JobLike(CitizenRecord c, string job)
    {
        if (!Config.Traits) return 0;
        if (JobTraitFor(c, job).Length > 0) return 1;
        if (Config.JobDislikes != null && Config.JobDislikes.TryGetValue(job, out var codes) && c.Traits.Any(t => codes.Contains(t.Code))) return -1;
        return 0;
    }

    /// <summary>The best settler for a job out of these, or null when none can do it.</summary>
    public CitizenRecord? PickWorker(IEnumerable<CitizenRecord> free, string job) =>
        free.Where(c => IncapableOfJob(c, job) == null)
            .OrderByDescending(c => JobScore(c, job))
            .ThenBy(c => c.JoinedTotalDays)
            .ThenBy(c => c.CitizenId)
            .FirstOrDefault();

    /// <summary>Gives a settler a place at a hut.</summary>
    void TakeJob(CitizenRecord c, Building hut, string job)
    {
        c.JobCode = job;
        c.WorkplacePos = hut.HutPos.Copy();
        c.JobSetByPlayer = false;
        c.LastMovedTotalDays = sapi.World.Calendar.TotalDays;
    }

    /// <summary>True while the Bailiff hands out the jobs: then the Mayor and auto hiring leave it to them.</summary>
    public bool BailiffHires(Colony colony) => colony.BailiffGivesJobs && BailiffOnDuty(colony) != null;

    // ---- Tools ----------------------------------------------------------------------------------

    /// <summary>What a tool name in config HutTools matches.</summary>
    static System.Func<ItemStack, bool>? ToolMatch(string tool) => tool switch
    {
        "weapon" => s => IsWeapon(s),
        "fishingpole" => s => IsFishingPole(s),
        _ => Enum.TryParse<EnumTool>(tool, true, out var type) ? s => ToolFits(s, type, 0) : null
    };

    /// <summary>The courier request code for a tool name, so the Mayor can find who makes it. Null for a fishing pole.</summary>
    static string? ToolCodeOf(string tool) => tool switch
    {
        "weapon" => "tool:spear:0",
        "fishingpole" => null,
        _ => Enum.TryParse<EnumTool>(tool, true, out var type) ? ToolRequestCode(new ToolNeed(type, 0)) : null
    };

    /// <summary>A tool name in words ("a spear").</summary>
    public string ToolWord(string tool) => Lang.Get("createacolony:tool-word-" + tool);

    readonly Dictionary<(string Colony, string Tool), (long Ms, bool Ok)> toolKnown = new();

    /// <summary>
    /// True when the colony can give a worker this tool: one is in any chest, hut or settler's hands, or a working
    /// Primitive Craftsman can make it. Worked out again every 30 seconds.
    /// </summary>
    public bool ToolAtHand(Colony colony, string tool)
    {
        long ms = sapi.World.ElapsedMilliseconds;
        if (toolKnown.TryGetValue((colony.ColonyId, tool), out var known) && ms - known.Ms < 30_000) return known.Ok;
        var match = ToolMatch(tool);
        bool ok = match == null
            || CountItems(ColonyStores(colony).ToList(), s => match(s)) > 0
            || colony.Citizens.Any(c => c.Alive && !c.Visitor && PackCount(c, s => match(s)) > 0)
            || ToolCodeOf(tool) is { } code && HutWorking(colony, BuildingTypes.Craftsman) && MakerTypeFor(colony, code) == BuildingTypes.Craftsman;
        toolKnown[(colony.ColonyId, tool)] = (ms, ok);
        return ok;
    }

    /// <summary>The first tool a hut type's worker needs that the colony can't give them, or null when they can work.</summary>
    public string? MissingTool(Colony colony, string type)
    {
        if (Config.HutTools == null || !Config.HutTools.TryGetValue(type, out var tools)) return null;
        // Trapping (0.208.0): a hunter with traps works without a weapon or knife.
        if (type == BuildingTypes.Hunter && TrapAtHand(colony)) return null;
        foreach (var tool in tools)
        {
            if (!ToolAtHand(colony, tool)) return tool;
        }
        return null;
    }

    /// <summary>The hut type that makes a tool, or null.</summary>
    string? ToolMaker(Colony colony, string tool) => ToolCodeOf(tool) is { } code ? MakerTypeFor(colony, code) : null;

    // ---- Which huts -----------------------------------------------------------------------------

    static bool IsFoodHutType(string type) => type is BuildingTypes.Gatherer or BuildingTypes.Farmer or BuildingTypes.Hunter
        or BuildingTypes.Fisher or BuildingTypes.ChickenCoop or BuildingTypes.Cook or BuildingTypes.Bakery;

    /// <summary>Huts with open places, in the order to fill them. Huts whose worker has no tool and can't get one are left out.</summary>
    List<Building> HutsToFill(Colony colony)
    {
        bool hungry = FoodDays(colony) < Config.MayorFoodDaysLow;
        return colony.Buildings
            .Where(b => AutoStaffable(b) && b.TakesAutoHires && !b.IsStation && JobOf(b.Type) is { } job
                && job != Jobs.Priest && job != Jobs.Bailiff && job != Jobs.Mayor)
            .Where(b => MissingTool(colony, b.Type) == null)
            .OrderBy(b => IsGuardPost(b.Type))
            .ThenBy(b => StartRank(b.Type))
            .ThenBy(b => !(hungry && IsFoodHutType(b.Type)))
            .ThenBy(b => WorkersAt(colony, b).Count > 0)
            .ThenBy(b => b.Level < 1)
            .ThenBy(b => b.BuildingId)
            .ToList();
    }

    /// <summary>
    /// Fills open places with jobless settlers through the job picker; hired is told about each one. A settler given a
    /// job on the Citizens tab who has not picked a hut yet keeps a place of that job free for them. Returns how many
    /// got a job.
    /// </summary>
    int FillHuts(Colony colony, System.Action<CitizenRecord, Building, string> hired)
    {
        var free = Jobless(colony).ToList();
        if (free.Count == 0) return 0;
        var waiting = colony.Citizens.Where(c => c.Alive && !c.Visitor && c.JobCode != null && c.WorkplacePos == null)
            .GroupBy(c => c.JobCode!).ToDictionary(g => g.Key, g => g.Count());
        int given = 0;
        foreach (var hut in HutsToFill(colony))
        {
            string job = JobOf(hut.Type)!;
            int places = FreePlaces(colony, hut);
            int keep = Math.Min(places, waiting.GetValueOrDefault(job));
            if (keep > 0) waiting[job] -= keep;
            places -= keep;
            while (places > 0 && free.Count > 0)
            {
                var pick = PickWorker(free, job);
                if (pick == null) break;
                free.Remove(pick);
                places--;
                TakeJob(pick, hut, job);
                given++;
                hired(pick, hut, job);
            }
            if (free.Count == 0) break;
        }
        if (given > 0) MarkDirty(colony);
        return given;
    }
}
