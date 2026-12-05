using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace CreateAColony.Colonies;

/// <summary>
/// Locust nests and clearing parties (0.210.1, Aaron, 4 Dec 2026). The cave explorer marks locust nests it
/// sees. On the Barracks' Military plan tab a player sends a party of guards (as many as they like; two per
/// nest is suggested). The party walks there, kills the monsters, breaks the nests and anything else worth
/// taking near them (loot vessels), and brings the loot home. Cleared: NestRewardGears into the Warehouse and
/// a happy thought for everyone. Failed (every guard of the party down, dead or run home, or NestPartyDays
/// gone by): an unhappy thought, and the same party goes again once NestRetryDays have passed and its guards
/// have healed.
/// </summary>
public partial class ColonyManager
{
    /// <summary>Anything of a locust nest: cages, stalagmites and the metal spikes around them (game files: locustnest-cage, -stalagmite-*, -metalspike-*).</summary>
    public static bool IsLocustNest(Block block) => block.Code?.Path.StartsWith("locustnest") == true;
    /// <summary>What counts as one nest: a cage or a main stalagmite, not the small ones or the spikes.</summary>
    public static bool IsNestCore(Block block) => block.Code?.Path is { } p && (p.StartsWith("locustnest-cage") || p.StartsWith("locustnest-stalagmite-main"));

    const int NestSiteSpacing = 32;
    const int NestReach = 24;

    /// <summary>The explorer saw this many locust nests around a spot: a new site, or more nests at one it knows.</summary>
    void NoteNests(Colony colony, Building hut, BlockPos pos, int count)
    {
        var site = colony.NestSites.Find(s => s.State != NestStates.Cleared && s.Pos.DistanceTo(pos) < NestSiteSpacing);
        if (site == null)
        {
            if (colony.NestSites.Any(s => s.State == NestStates.Cleared && s.Pos.DistanceTo(pos) < 8)) return;
            site = new NestSite { SiteId = ++colony.NextNestSiteId, Pos = pos.Copy(), FoundTotalDays = sapi.World.Calendar.TotalDays };
            colony.NestSites.Add(site);
            AddMarker(colony, null, "danger-locustnest", pos.ToVec3d().Add(0.5, 0.5, 0.5));
            TellMembers(colony, "createacolony:nest-found", pos.X - sapi.World.DefaultSpawnPosition.AsBlockPos.X, pos.Y, pos.Z - sapi.World.DefaultSpawnPosition.AsBlockPos.Z);
            AddStat(hut, "nests");
        }
        if (count > site.Nests) site.Nests = count;
        MarkDirty(colony);
    }

    /// <summary>Guards that can go: alive, on their feet and in no party.</summary>
    public List<CitizenRecord> FreePartyGuards(Colony colony) =>
        colony.Citizens.Where(c => c.Alive && !c.IsDowned && c.JobCode == Jobs.Guard && !colony.NestSites.Any(s => s.State == NestStates.Out && s.Party.Contains(c.CitizenId))).ToList();

    /// <summary>Sends a party of this many guards to a nest site: this Barracks' own guards first, then the healthiest.</summary>
    public string? SendNestParty(Colony colony, Building barracks, int siteId, int guards)
    {
        if (colony.NestSites.Find(s => s.SiteId == siteId) is not { } site || site.State == NestStates.Cleared) return "createacolony:nest-gone";
        if (site.State == NestStates.Out) return "createacolony:nest-already-out";
        var free = FreePartyGuards(colony)
            .OrderBy(c => c.WorkplacePos != null && c.WorkplacePos.Equals(barracks.HutPos) ? 0 : 1)
            .ThenByDescending(c => sapi.World.GetEntityById(c.EntityId) is { } e ? HealthShare(e) : 0f).ToList();
        if (free.Count == 0 || guards <= 0) return "createacolony:nest-no-guards";
        site.Party = free.Take(guards).Select(c => c.CitizenId).ToList();
        StartNestParty(colony, site);
        return null;
    }

    void StartNestParty(Colony colony, NestSite site)
    {
        site.State = NestStates.Out;
        site.SentTotalDays = sapi.World.Calendar.TotalDays;
        site.Tries++;
        nestTargets.Remove(site.SiteId);
        TellMembers(colony, "createacolony:nest-party-sent", site.Party.Count);
        sapi.Logger.Notification("[createacolony] [nests] party of {0} sent to the nests at {1} (try {2})", site.Party.Count, site.Pos, site.Tries);
        MarkDirty(colony);
    }

    /// <summary>Calls a party home; the site stays on the plan.</summary>
    public string? RecallNestParty(Colony colony, int siteId)
    {
        if (colony.NestSites.Find(s => s.SiteId == siteId) is not { } site) return "createacolony:nest-gone";
        site.State = NestStates.Found;
        site.Party.Clear();
        MarkDirty(colony);
        return null;
    }

    /// <summary>The nest site this guard is out to clear, or null.</summary>
    public NestSite? PartySiteFor(Colony colony, CitizenRecord guard) =>
        colony.NestSites.Count == 0 ? null : colony.NestSites.Find(s => s.State == NestStates.Out && s.Party.Contains(guard.CitizenId));

    readonly Dictionary<int, (long AtMs, List<BlockPos> Blocks)> nestTargets = new();

    /// <summary>What is left to break at a site: locust nests and loot vessels within reach of it. Looked up every few seconds.</summary>
    List<BlockPos>? NestTargets(NestSite site)
    {
        long now = sapi.World.ElapsedMilliseconds;
        if (nestTargets.TryGetValue(site.SiteId, out var known) && now - known.AtMs < 5000) return known.Blocks;
        var ba = sapi.World.BlockAccessor;
        if (ba.GetChunkAtBlockPos(site.Pos) == null) return null;
        var found = new List<BlockPos>();
        var pos = new BlockPos(site.Pos.dimension);
        for (int dx = -NestReach; dx <= NestReach; dx++)
        for (int dz = -NestReach; dz <= NestReach; dz++)
        for (int dy = -10; dy <= 10; dy++)
        {
            pos.Set(site.Pos.X + dx, site.Pos.Y + dy, site.Pos.Z + dz);
            if (pos.Y < 1) continue;
            var block = ba.GetBlock(pos);
            if (block.Id != 0 && (IsLocustNest(block) || IsLootVessel(block))) found.Add(pos.Copy());
        }
        nestTargets[site.SiteId] = (now, found);
        return found;
    }

    /// <summary>
    /// One step of a party guard with no monster to fight: where to walk next, or null when it is busy or done.
    /// Far from the site it walks there. At the site it breaks the nearest nest or loot vessel in reach (the
    /// loot goes into its pack) or walks to the next one. With none left and no monster about, the site is cleared.
    /// </summary>
    public Vec3d? PartyStep(Colony colony, CitizenRecord guard, Entity entity, NestSite site)
    {
        var here = entity.Pos.AsBlockPos;
        if (here.DistanceTo(site.Pos) > NestReach + 8) return site.Pos.ToVec3d().Add(0.5, 0, 0.5);
        var targets = NestTargets(site);
        if (targets == null) return site.Pos.ToVec3d().Add(0.5, 0, 0.5);
        var ba = sapi.World.BlockAccessor;
        targets.RemoveAll(p => ba.GetBlock(p) is var b && !(IsLocustNest(b) || IsLootVessel(b)));
        var next = targets.Where(p => !partySkips.Contains((guard.CitizenId, p))).OrderBy(p => p.DistanceTo(here)).FirstOrDefault();
        if (next == null)
        {
            if (targets.Count == 0 && FindThreat(site.Pos.ToVec3d(), 16) == null && here.DistanceTo(site.Pos) <= NestReach) NestCleared(colony, site);
            else if (targets.Count > 0) partySkips.RemoveWhere(k => k.Item1 == guard.CitizenId); // try the ones it gave up on again
            return here.DistanceTo(site.Pos) > 4 ? site.Pos.ToVec3d().Add(0.5, 0, 0.5) : null;
        }
        if (next.DistanceTo(here) > 3.5f) return next.ToVec3d().Add(0.5, 0, 0.5);
        var block = ba.GetBlock(next);
        ItemStack[] drops;
        try
        {
            drops = block.GetDrops(sapi.World, next, null) ?? Array.Empty<ItemStack>();
        }
        catch (Exception)
        {
            drops = Array.Empty<ItemStack>();
        }
        bool nest = IsNestCore(block);
        BreakQuietly(next);
        foreach (var drop in drops)
        {
            if (drop == null || drop.StackSize <= 0) continue;
            AddToPack(colony, guard, drop, toolBar: false);
            if (drop.StackSize > 0) PutInWarehouse(colony, drop);
            if (drop.StackSize > 0) sapi.World.SpawnItemEntity(drop, next.ToVec3d().Add(0.5, 0.5, 0.5));
        }
        if (nest) site.Broken++;
        targets.Remove(next);
        Diary(guard, nest ? $"broke a locust nest at {next}" : $"broke a loot vessel at {next}");
        MarkDirty(colony);
        return null;
    }

    /// <summary>Targets a party guard could not walk to, so it tries another first.</summary>
    readonly HashSet<(int, BlockPos)> partySkips = new();
    public void PartyCannotReach(CitizenRecord guard, Vec3d spot) => partySkips.Add((guard.CitizenId, spot.AsBlockPos));

    void NestCleared(Colony colony, NestSite site)
    {
        site.State = NestStates.Cleared;
        site.ClearedTotalDays = sapi.World.Calendar.TotalDays;
        int gears = Math.Max(0, Config.NestRewardGears);
        if (gears > 0 && sapi.World.GetItem(new AssetLocation(ColonyMoney.GearCode)) is { } gear)
        {
            var stack = new ItemStack(gear, gears);
            PutInWarehouse(colony, stack);
            if (stack.StackSize > 0 && site.Party.Select(id => colony.Citizens.Find(c => c.CitizenId == id)).FirstOrDefault(c => c is { Alive: true }) is { } carrier) AddToPack(colony, carrier, stack, toolBar: false);
        }
        foreach (var c in colony.Citizens)
        {
            if (c.Alive && HasMood(c)) AddThought(c, "nestcleared");
        }
        colony.Markers.RemoveAll(m => m.Kind == "danger-locustnest" && Math.Abs(m.X - site.Pos.X) < NestSiteSpacing && Math.Abs(m.Z - site.Pos.Z) < NestSiteSpacing);
        ShareMarkers(colony);
        TellMembers(colony, "createacolony:nest-cleared", site.Broken, gears);
        sapi.Logger.Notification("[createacolony] [nests] the nests at {0} are cleared ({1} broken)", site.Pos, site.Broken);
        site.Party.Clear();
        MarkDirty(colony);
    }

    /// <summary>Each colony tick: a party that is beaten or out too long has failed; a failed one goes again when healed and the wait is over.</summary>
    void TickNests(Colony colony, double now)
    {
        if (colony.NestSites.Count == 0) return;
        foreach (var site in colony.NestSites)
        {
            if (site.State == NestStates.Out)
            {
                var members = site.Party.Select(id => colony.Citizens.Find(c => c.CitizenId == id)).Where(c => c is { Alive: true }).ToList();
                bool beaten = members.All(c => c!.IsDowned || c.JobCode != Jobs.Guard || GuardsRetreating.Contains(c.EntityId));
                if (!beaten && now - site.SentTotalDays < Math.Max(0.1, Config.NestPartyDays)) continue;
                site.State = NestStates.Failed;
                site.RetryTotalDays = now + Math.Max(0, Config.NestRetryDays);
                site.Party = members.Where(c => c!.JobCode == Jobs.Guard).Select(c => c!.CitizenId).ToList();
                foreach (var c in colony.Citizens)
                {
                    if (c.Alive && HasMood(c)) AddThought(c, "nestfailed");
                }
                TellMembers(colony, "createacolony:nest-failed");
                sapi.Logger.Notification("[createacolony] [nests] the party at {0} failed ({1})", site.Pos, beaten ? "every guard down or run home" : "out too long");
                MarkDirty(colony);
            }
            else if (site.State == NestStates.Failed && now >= site.RetryTotalDays)
            {
                var members = site.Party.Select(id => colony.Citizens.Find(c => c.CitizenId == id)).Where(c => c is { Alive: true, JobCode: Jobs.Guard }).ToList();
                if (members.Count == 0)
                {
                    site.State = NestStates.Found;
                    site.Party.Clear();
                    MarkDirty(colony);
                    continue;
                }
                bool healed = members.All(c => !c!.IsDowned && (sapi.World.GetEntityById(c.EntityId) is not { } e || HealthShare(e) >= Config.NestRetryHealth));
                if (!healed) continue;
                site.Party = members.Select(c => c!.CitizenId).ToList();
                StartNestParty(colony, site);
            }
        }
    }
}
