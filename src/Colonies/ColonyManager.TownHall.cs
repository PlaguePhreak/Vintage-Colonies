using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.GameContent;

namespace CreateAColony.Colonies;

/// <summary>
/// What the Town Hall window needs beyond the colony's own fields: the event log on the Information
/// tab, Recall on the Citizens tab, and the colony-wide counts on the Statistics tab.
/// </summary>
public partial class ColonyManager
{
    /// <summary>How many lines the event log keeps; older ones drop off the top.</summary>
    public const int MaxEvents = 100;

    /// <summary>Adds a line to the colony's event log. Arguments starting with "@" are lang keys (without "createacolony:").</summary>
    public void LogEvent(Colony colony, string key, params string[] args)
    {
        colony.Events.Add(new ColonyEvent { TotalDays = sapi.World.Calendar.TotalDays, Key = key, Args = args.ToList() });
        if (colony.Events.Count > MaxEvents) colony.Events.RemoveRange(0, colony.Events.Count - MaxEvents);
        MarkDirty(colony);
    }

    /// <summary>
    /// A creature's plain name, also once it is dead: the game's own GetName says "Dead deep shiver" by then (bug 151).
    /// </summary>
    public static string CreatureName(Entity creature)
    {
        string key = creature.Code.Domain + ":item-creature-" + creature.Code.Path;
        return Lang.HasTranslation(key) ? Lang.Get(key) : creature.GetName();
    }

    /// <summary>Brings a stuck settler to the Town Hall at once, as MineColonies' Recall does. Returns a lang key on failure.</summary>
    public string? RecallCitizen(Colony colony, CitizenRecord citizen)
    {
        if (!citizen.Alive || citizen.IsDowned) return "createacolony:bad-citizen";
        if (sapi.World.GetEntityById(citizen.EntityId) is not EntityAgent { Alive: true } entity) return "createacolony:recall-not-loaded";
        var spot = FreeSpotNear(entity, colony.TownHallPos.UpCopy(), 3) ?? Beside(colony.TownHallPos);
        // The walk it was on is dropped first (0.207.0): a recalled settler kept its old far-away goal and set
        // straight off back to it (Aaron, test 4). The rescue of lost settlers already does this.
        entity.GetBehavior<EntityBehaviorTaskAI>()?.TaskManager?.StopTasks();
        var from = entity.Pos.AsBlockPos;
        FarJump(entity, spot);
        // A fresh start: nothing is off limits or given up any more (0.200.0).
        ForgetWalkTrouble(citizen.CitizenId);
        MarkFreshStart(citizen, "recalled to the Town Hall");
        // Log and diary line (0.214.0, test 5 report lines): who was called back, from where.
        Mod.Logger.Notification("[createacolony] [recall] {0} called back to the Town Hall from {1}", citizen.Name, from.ToLocalPosition(sapi));
        Diary(citizen, "called back to the Town Hall from " + from.ToLocalPosition(sapi));
        return null;
    }

    /// <summary>The Statistics counts of every building added together, by key, for the same five periods as a hut's.</summary>
    public List<(string Key, int[] Counts)> ColonyStatSummary(Colony colony)
    {
        var totals = new Dictionary<string, int[]>();
        foreach (var b in colony.Buildings)
        {
            foreach (var (key, counts) in StatSummary(b))
            {
                if (!totals.TryGetValue(key, out var sum)) totals[key] = sum = new int[counts.Length];
                for (int i = 0; i < counts.Length; i++) sum[i] += counts[i];
            }
        }
        return totals.OrderBy(t => t.Key).Select(t => (t.Key, t.Value)).ToList();
    }

    /// <summary>
    /// For each job: how many settlers have it, and how many places the colony's huts offer (-1 for the
    /// unemployed, couriers, and guards while there is no Guard Tower or Barracks, since none of them need a hut).
    /// </summary>
    public List<(string Job, int Workers, int Places)> JobCounts(Colony colony)
    {
        var settlers = colony.Citizens.Where(c => c.Alive && !c.Visitor).ToList();
        var rows = new List<(string, int, int)>();
        foreach (string job in Jobs.All)
        {
            int workers = settlers.Count(c => (c.JobCode ?? "") == job);
            var huts = colony.Buildings.Where(b => JobOf(b.Type) == job).ToList();
            int places = job is Jobs.Bailiff or Jobs.Mayor ? 1
                : job.Length == 0 || job == Jobs.Courier || job == Jobs.Guard && huts.Count == 0 ? -1 : huts.Sum(WorkerSlots);
            rows.Add((job, workers, places));
        }
        return rows;
    }
}
