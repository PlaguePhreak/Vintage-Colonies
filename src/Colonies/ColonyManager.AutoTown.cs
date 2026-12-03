using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace CreateAColony.Colonies;

/// <summary>
/// Auto hiring and auto housing (0.185.0), the Town Hall's Settings switches, on in a new colony since 0.206.0 (bug 123).
/// Auto hiring: each morning, every jobless grown settler takes an open place through the job picker
/// (ColonyManager.JobPicker.cs, 0.207.0), the same way the Mayor and the Bailiff hand out jobs. It does not run while
/// the Bailiff hands out jobs. Huts with Take auto hires off, the Church and the Bailiff's post are left
/// to the player. Auto housing: every few hours, settlers with no home (no bed in a Residence or Boarding House) move
/// into the nearest home with free beds for their whole household, Residences first. Nobody who has a home is moved.
/// </summary>
public partial class ColonyManager
{
    readonly Dictionary<string, double> lastAutoHousing = new();

    void TickAutoTown(Colony colony, double now)
    {
        // While a Mayor is on duty, hiring and housing run whatever the switches say (ColonyManager.Mayor.cs).
        bool mayor = MayorOnDuty(colony) != null;
        // Only one hirer runs (0.207.0): with the Bailiff handing out jobs, auto hiring leaves it to them.
        if ((colony.AutoHiring || mayor) && !BailiffHires(colony))
        {
            int day = (int)now;
            double hour = (now - day) * 24;
            if (day > colony.LastAutoHireDay && hour >= Config.AutoHireHour)
            {
                colony.LastAutoHireDay = day;
                AutoHire(colony);
                MarkDirty(colony);
            }
        }
        if (colony.AutoHousing || mayor)
        {
            double hours = now * sapi.World.Calendar.HoursPerDay;
            if (!lastAutoHousing.TryGetValue(colony.ColonyId, out double last) || hours - last >= Config.AutoHousingEveryHours)
            {
                lastAutoHousing[colony.ColonyId] = hours;
                AutoHouse(colony);
            }
        }
    }

    /// <summary>Where a hut type is in the colony's start order (config MayorStartOrder, then the Courier); 99 for the rest.</summary>
    int StartRank(string type)
    {
        int i = System.Array.IndexOf(Config.MayorStartOrder ?? System.Array.Empty<string>(), type);
        if (i >= 0) return i;
        return type == BuildingTypes.CourierStation ? 50 : 99;
    }

    /// <summary>Gives every jobless settler an open place it fits, through the job picker (0.207.0). Returns how many got a job.</summary>
    public int AutoHire(Colony colony)
    {
        int given = FillHuts(colony, (pick, hut, job) => LogEvent(colony, "event-autohire", pick.Name, "@job-" + job, BuildingName(hut)));
        if (given > 0) TellMembers(colony, "createacolony:autohire-told", given);
        return given;
    }

    /// <summary>Moves settlers with no home into homes with room for their household. Returns how many moved.</summary>
    public int AutoHouse(Colony colony)
    {
        var boxes = ResidenceBoxes(colony);
        var homes = boxes.Where(h => h.B.Level >= 1 && !h.B.Removing && h.B.TakesAutoResidents).ToList();
        if (homes.Count == 0) return 0;
        var beds = BedList(colony);
        var homeless = colony.Citizens
            .Where(c => c.Alive && !c.Visitor && !c.IsChild && !c.WaitingForRoom && (c.HomeBedPos == null || ResidenceAt(colony, c.HomeBedPos, boxes) == null))
            .OrderByDescending(c => MovingHousehold(colony, c).Count)
            .ThenBy(c => c.CitizenId)
            .ToList();
        var done = new HashSet<int>();
        int moved = 0;
        var th = colony.TownHallPos;
        foreach (var settler in homeless)
        {
            if (done.Contains(settler.CitizenId)) continue;
            var people = MovingHousehold(colony, settler);
            foreach (var p in people) done.Add(p.CitizenId);
            // Only people with no home move: a household where someone has a home stays as it is.
            if (people.Any(p => p.HomeBedPos != null && ResidenceAt(colony, p.HomeBedPos, boxes) != null)) continue;
            var from = settler.HomeBedPos ?? th;
            foreach (var (home, min, max) in homes
                .OrderBy(h => h.B.Type == BuildingTypes.BoardingHouse)
                .ThenBy(h => h.B.HutPos.DistanceSqTo(from.X, from.Y, from.Z)))
            {
                var mine = beds.Where(kv => kv.Key.X >= min.X && kv.Key.X <= max.X && kv.Key.Y >= min.Y && kv.Key.Y <= max.Y && kv.Key.Z >= min.Z && kv.Key.Z <= max.Z)
                    .ToDictionary(kv => kv.Key, kv => kv.Value);
                if (mine.Count == 0 || !Rehouse(colony, people, mine)) continue;
                moved += people.Count;
                LogEvent(colony, "event-autohouse", HouseholdName(people), BuildingName(home));
                foreach (var p in people) AddThought(p, "newhome", Config.NewHomeMood);
                break;
            }
        }
        if (moved > 0) SaveColony(colony);
        return moved;
    }
}
