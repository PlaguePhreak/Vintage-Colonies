using System;
using System.Collections.Generic;
using Vintagestory.API.MathTools;

namespace CreateAColony.Colonies;

/// <summary>
/// 0.215.0 (test 6, Aaron): settlers wake with the sun. They get up when the sun is over the horizon at the Town Hall
/// (Aaron saw it at 4:27 on 3 May in test 6) and go to bed at a fixed 8 pm (SunBedHour). The sunrise moves through the
/// year and with how far north or south the colony is. Config FixedSleepHours brings back the old fixed hours.
/// </summary>
public partial class ColonyManager
{
    /// <summary>Bedtime before traits: SunBedHour with the sun, else SleepStartHour.</summary>
    public float BedHour => Config.FixedSleepHours ? Config.SleepStartHour : Config.SunBedHour;

    /// <summary>Getting-up hour before traits: today's sunrise at the Town Hall, or SleepEndHour with fixed hours.</summary>
    public float WakeHour(Colony colony)
    {
        if (Config.FixedSleepHours) return Config.SleepEndHour;
        int day = (int)Math.Floor(sapi.World.Calendar.TotalDays);
        if (sunrises.TryGetValue(colony.ColonyId, out var known) && known.Day == day) return known.Hour;
        float hour = Sunrise(colony.TownHallPos, day) ?? Config.SleepEndHour;
        hour = GameMath.Clamp(hour, Config.SunEarliestWake, Math.Max(Config.SunEarliestWake, Config.SunLatestWake));
        sunrises[colony.ColonyId] = (day, hour);
        return hour;
    }

    readonly Dictionary<string, (int Day, float Hour)> sunrises = new();

    /// <summary>
    /// The first hour of the day when the sun is over the horizon at a spot, found by stepping through the morning a
    /// few game minutes at a time and then narrowing down. Null when the game gives no sun position (or it never rises).
    /// </summary>
    float? Sunrise(BlockPos at, int day)
    {
        var calendar = sapi.World.Calendar;
        float hoursPerDay = Math.Max(1f, calendar.HoursPerDay);
        var pos = new Vec3d(at.X + 0.5, at.Y + 0.5, at.Z + 0.5);
        bool Up(float hour)
        {
            var sun = calendar.GetSunPosition(pos, day + hour / hoursPerDay);
            return sun != null && !float.IsNaN(sun.Y) && sun.Y > 0;
        }
        try
        {
            // Some time before noon the sun is up; if it is up at midnight too (far north in summer), wake at the earliest.
            if (Up(0)) return 0;
            float step = 0.25f;
            for (float h = step; h <= 12; h += step)
            {
                if (!Up(h)) continue;
                float lo = h - step, hi = h;
                for (int i = 0; i < 6; i++)
                {
                    float mid = (lo + hi) / 2;
                    if (Up(mid)) hi = mid; else lo = mid;
                }
                return hi;
            }
        }
        catch (Exception e)
        {
            Mod.Logger.Warning("Sunrise: the game gave no sun position ({0}); using SleepEndHour", e.Message);
        }
        return null;
    }
}
