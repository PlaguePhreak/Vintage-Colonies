using System;
using System.Collections.Generic;
using System.Linq;

namespace CreateAColony.Colonies;

/// <summary>
/// The settlers' diary and counts (0.209.7, Aaron: more detail in the report). The diary keeps the last few
/// things each settler changed to doing, and why; the counts add up small events (shots, climbs, blows) since
/// the game started. Both live in memory only and are written into /colony report.
/// </summary>
public partial class ColonyManager
{
    public class DiaryLine
    {
        public double Hours;
        public string Text = "";
        public int Times = 1;
    }

    const int DiaryKept = 30;
    readonly Dictionary<int, List<DiaryLine>> diaries = new();
    readonly Dictionary<int, SortedDictionary<string, int>> tallies = new();

    /// <summary>Writes a line into a settler's diary; a repeat of the last line only counts up.</summary>
    public void Diary(CitizenRecord citizen, string text)
    {
        if (!diaries.TryGetValue(citizen.CitizenId, out var lines)) diaries[citizen.CitizenId] = lines = new List<DiaryLine>();
        double hours = sapi.World.Calendar.TotalHours;
        if (lines.Count > 0 && lines[^1].Text == text)
        {
            lines[^1].Times++;
            lines[^1].Hours = hours;
            return;
        }
        lines.Add(new DiaryLine { Hours = hours, Text = text });
        if (lines.Count > DiaryKept) lines.RemoveAt(0);
    }

    public IReadOnlyList<DiaryLine> DiaryOf(int citizenId) => diaries.TryGetValue(citizenId, out var lines) ? lines : Array.Empty<DiaryLine>();

    /// <summary>Adds to one of a settler's counts.</summary>
    public void Tally(CitizenRecord citizen, string key, int n = 1)
    {
        if (!tallies.TryGetValue(citizen.CitizenId, out var counts)) tallies[citizen.CitizenId] = counts = new SortedDictionary<string, int>();
        counts[key] = counts.GetValueOrDefault(key) + n;
    }

    /// <summary>A settler's counts as one line, or null when it has none.</summary>
    public string? TallyLine(int citizenId) =>
        tallies.TryGetValue(citizenId, out var counts) && counts.Count > 0 ? string.Join(", ", counts.Select(c => c.Key + " " + c.Value)) : null;
}
