using System;
using System.Collections.Generic;
using System.Linq;
using CreateAColony.Blocks;
using CreateAColony.Settlers;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace CreateAColony.Colonies;

public enum FoundColonyResult
{
    Ok,
    AlreadyOwnsColony,
    OverlapsClaim,
    NoPermission
}

/// <summary>
/// Server-only owner of every colony. All mutations go through here so state stays authoritative
/// in multiplayer and is saved in one place.
/// </summary>
public partial class ColonyManager : ModSystem
{
    const string IndexKey = "createacolony:index";
    const string ColonyKeyPrefix = "createacolony:colony:";
    const string ClaimDescriptionPrefix = "Colony: ";
    /// <summary>Colonies disbanded in this world, so settlers of theirs that were not loaded then leave when they are.</summary>
    const string DisbandedKey = "createacolony:disbanded";
    readonly HashSet<string> disbanded = new();

    public bool WasDisbanded(string colonyId) => disbanded.Contains(colonyId);

    ICoreServerAPI sapi = null!;
    readonly Dictionary<string, Colony> colonies = new();

    public ColonyConfig Config { get; private set; } = new();

    public IReadOnlyCollection<Colony> All => colonies.Values;

    public override bool ShouldLoad(EnumAppSide forSide) => forSide == EnumAppSide.Server;

    public override void StartServerSide(ICoreServerAPI api)
    {
        sapi = api;
        try
        {
            Config = api.LoadModConfig<ColonyConfig>(ColonyConfig.FileName) ?? new ColonyConfig();
        }
        catch (Exception e)
        {
            Mod.Logger.Error("Bad {0}, using defaults: {1}", ColonyConfig.FileName, e.Message);
        }
        UpgradeConfig(Config);
        api.StoreModConfig(Config, ColonyConfig.FileName);
        PathDebug = Config.PathDebug;

        api.Event.SaveGameLoaded += OnSaveGameLoaded;
        api.Event.SaveGameLoaded += () => _ = ButcheringMod; // remembers whether the Butchering mod is installed
        api.Event.GameWorldSave += OnGameWorldSave;
        api.Event.RegisterGameTickListener(OnColonyTick, ColonyTickMs, 1000);
        api.Event.RegisterGameTickListener(OnScanTick, ScanTickMs);
        api.Event.OnEntitySpawn += OnCreatureReady;
        api.Event.OnEntityLoaded += OnCreatureReady;
        api.Event.OnEntityDeath += OnMonsterDeath;
        api.Event.OnEntityDeath += OnQuestKill;
        api.Event.OnEntityDeath += OnShotKill;
        api.Event.DidBreakBlock += OnQuestBreak;
        api.Event.DidPlaceBlock += OnQuestPlace;
        api.Event.DidPlaceBlock += NoteHandTorch;
        api.Event.DidUseBlock += OnQuestUse;
        api.Event.RegisterGameTickListener(OnFarWorkTick, FarWorkTickMs);
        api.Event.RegisterGameTickListener(_ => SaveDirty(), DirtySaveMs, DirtySaveMs);
        StartRaids();
        StartTestSafety();
        StartDoors();
        StartFires();
        StartEnterMessages();
        StartCropWatch();
        // The list of things with their own marker icon, made once on the main thread before settlers look around.
        api.Event.ServerRunPhase(EnumServerRunPhase.RunGame, () => Map.MarkerSubjects.All(api));
    }

    const int ColonyTickMs = 10_000;

    /// <summary>
    /// Brings a config file from an older version up to the new defaults, but only for values the player left
    /// at the old default, so their own changes stay.
    /// </summary>
    static void UpgradeConfig(ColonyConfig config)
    {
        if (config.ConfigVersion < 1)
        {
            // 0.33.0: the Town Hall starts with a bigger square (100 -> 250).
            if (config.TownHallClaimSize == 100) config.TownHallClaimSize = new ColonyConfig().TownHallClaimSize;
        }
        if (config.ConfigVersion < 2)
        {
            // 0.51.0: builders place Food Shelves blocks from their item too.
            var placeAsItem = config.BlueprintPlaceAsItem ?? Array.Empty<string>();
            if (placeAsItem.SequenceEqual(new[] { "w4rd0sfurniture:*", "heraldrybanners:*" })) config.BlueprintPlaceAsItem = new ColonyConfig().BlueprintPlaceAsItem;
        }
        if (config.ConfigVersion < 3)
        {
            // RimWorld-style skills: levels to 20, a cap for each of the 5 hut levels, a wider effect clamp.
            var fresh = new ColonyConfig();
            if (config.SkillLevelMax == 10) config.SkillLevelMax = fresh.SkillLevelMax;
            if ((config.SkillCapByBuildingLevel ?? Array.Empty<int>()).SequenceEqual(new[] { 4, 6, 8, 10 })) config.SkillCapByBuildingLevel = fresh.SkillCapByBuildingLevel;
            if (config.SkillEffectMax == 2f) config.SkillEffectMax = fresh.SkillEffectMax;
        }
        if (config.ConfigVersion < 4)
        {
            // 0.73.0: the new mineshaft entrance goes down two levels by itself, so its stairs no longer repeat.
            if (config.MinerEntranceRepeatsPerHutLevel == 1) config.MinerEntranceRepeatsPerHutLevel = 0;
        }
        if (config.ConfigVersion < 5)
        {
            // 0.75.4: work areas go out to 1000 and 2000 blocks.
            if ((config.GatherRadiusChoices ?? Array.Empty<int>()).SequenceEqual(new[] { 16, 32, 64, 128, 200, 300, 500 })) config.GatherRadiusChoices = new ColonyConfig().GatherRadiusChoices;
        }
        if (config.ConfigVersion < 6)
        {
            // 0.76.0: mineshafts are limited by levels per hut level, not by sections.
            if (config.MinerSectionsPerHutLevel == 4) config.MinerSectionsPerHutLevel = 0;
        }
        if (config.ConfigVersion < 7)
        {
            // 0.164.0: traders keep their land claims until they join (taking them all away broke the game's balance).
            config.RemoveAllTraderClaims = false;
        }
        if (config.ConfigVersion < 8)
        {
            // 0.177.0: wages are paid in rusty gears, which are rarer than the old coins: half the old wages.
            if (config.Wages != null && config.Wages.Count == ColonyConfig.OldWages.Count && ColonyConfig.OldWages.All(w => config.Wages.TryGetValue(w.Key, out int v) && v == w.Value))
                config.Wages = ColonyConfig.NewWages();
            if (config.WageDefault == 5) config.WageDefault = 3;
        }
        if (config.ConfigVersion < 9)
        {
            // 0.181.0: the economy starts at Town Hall level 2 (Aaron).
            if (config.EconomyTownHallLevel == 3) config.EconomyTownHallLevel = 2;
        }
        if (config.ConfigVersion < 10)
        {
            // 0.187.0: the Restless (zombies) join the raids, on by default (Aaron).
            var factions = config.RaidFactions ?? Array.Empty<string>();
            if (!factions.Contains("restless")) config.RaidFactions = factions.Append("restless").ToArray();
        }
        if (config.ConfigVersion < 11)
        {
            // 0.201.0 (Aaron): a second builder from 5 settlers, each builder one build in work and one queued, and
            // the settlement starts with Gatherer's Hut, Builder's Hut, Primitive Craftsman and Warehouse.
            if (config.MayorSecondBuilderAt == 8) config.MayorSecondBuilderAt = 5;
            if (config.MayorOrdersPerBuilder == 1) config.MayorOrdersPerBuilder = 2;
            if ((config.MayorBuildOrder ?? Array.Empty<string>()).SequenceEqual(ColonyConfig.OldMayorBuildOrder)) config.MayorBuildOrder = ColonyConfig.NewMayorBuildOrder();
        }
        if (config.ConfigVersion < 12)
        {
            // 0.202.0 (Aaron): the Primitive Craftsman makes reed baskets, reed chests, crude doors and torches, the
            // Forester torches too, and helpers come from 32 blocks.
            var fresh = new ColonyConfig();
            config.HutRecipeOutputs ??= new();
            config.PotteryDefaultKeep ??= new();
            foreach (var (pattern, keep) in fresh.PotteryDefaultKeep) config.PotteryDefaultKeep.TryAdd(pattern, keep);
            // The Gatherer never made torches; the Requests tab said it did (note 94).
            if (config.HutRecipeOutputs.TryGetValue("gatherer", out var gathererMakes)) config.HutRecipeOutputs["gatherer"] = gathererMakes.Where(o => o != "torch").ToArray();
            if (!config.HutRecipeOutputs.ContainsKey("craftsman")) config.HutRecipeOutputs["craftsman"] = fresh.HutRecipeOutputs["craftsman"];
            if (config.HutRecipeOutputs.TryGetValue("forester", out var forester) && !forester.Contains("torch"))
                config.HutRecipeOutputs["forester"] = forester.Append("torch").ToArray();
            if (config.SupportAllyRadius == 16f) config.SupportAllyRadius = fresh.SupportAllyRadius;
        }
        if (config.ConfigVersion < 13)
        {
            // 0.205.0 (Aaron): huts make what builds need. The Potter makes mudbrick and daub, the Primitive Craftsman
            // wattle and stone age hut blocks, the Stonemason cobblestone from the Gatherer's stones.
            var fresh = new ColonyConfig();
            config.HutRecipeOutputs ??= new();
            foreach (var type in new[] { "potter", "craftsman" })
            {
                var have = config.HutRecipeOutputs.GetValueOrDefault(type) ?? Array.Empty<string>();
                config.HutRecipeOutputs[type] = have.Union(fresh.HutRecipeOutputs[type]).ToArray();
            }
            config.HutRecipeTools ??= new();
            config.HutRecipeTools.TryAdd("craftsman", fresh.HutRecipeTools["craftsman"]);
            config.HutRecipeDomains ??= new();
            config.HutRecipeDomains.TryAdd("craftsman", fresh.HutRecipeDomains["craftsman"]);
            config.HutRecipeInputParts ??= new();
            if (config.HutRecipeInputParts.TryGetValue("stonemason", out var parts))
                config.HutRecipeInputParts["stonemason"] = parts.Union(fresh.HutRecipeInputParts["stonemason"]).ToArray();
            config.MayorMakers ??= new();
            foreach (var (type, patterns) in fresh.MayorMakers)
            {
                var have = config.MayorMakers.GetValueOrDefault(type) ?? Array.Empty<string>();
                config.MayorMakers[type] = have.Union(patterns).ToArray();
            }
            config.MayorHutNeeds ??= new();
            if (config.MayorHutNeeds.TryGetValue("stonemason", out var mason) && mason.SequenceEqual(new[] { "quarry" }))
                config.MayorHutNeeds["stonemason"] = fresh.MayorHutNeeds["stonemason"];
        }
        if (config.ConfigVersion < 14)
        {
            // 0.206.0 (Aaron): the starting kit is off for now; the Gatherer is listed for what it picks up (bug 133);
            // the Primitive Craftsman makes packed dirt (bug 127).
            var fresh = new ColonyConfig();
            if (config.StarterTools.SequenceEqual(new[] { "axe", "shovel", "hoe", "knife" })) config.StarterTools = fresh.StarterTools;
            config.HutGathers ??= new();
            var gathers = config.HutGathers.GetValueOrDefault("gatherer") ?? Array.Empty<string>();
            config.HutGathers["gatherer"] = gathers.Union(fresh.HutGathers["gatherer"]).ToArray();
            config.MayorMakers ??= new();
            var crafts = config.MayorMakers.GetValueOrDefault("craftsman") ?? Array.Empty<string>();
            config.MayorMakers["craftsman"] = crafts.Union(fresh.MayorMakers["craftsman"]).ToArray();
            // Bug 125: one build at a time per builder.
            if (config.MayorOrdersPerBuilder == 2) config.MayorOrdersPerBuilder = fresh.MayorOrdersPerBuilder;
        }
        if (config.ConfigVersion < 15)
        {
            // 0.207.0 (Aaron): the Builder's Hut comes first in the start order, so building never waits for it.
            if ((config.MayorStartOrder ?? Array.Empty<string>()).SequenceEqual(new[] { "gatherer", "builder", "craftsman", "warehouse" }))
                config.MayorStartOrder = new ColonyConfig().MayorStartOrder;
        }
        if (config.ConfigVersion < 16)
        {
            var fresh = new ColonyConfig();
            // 0.208.0 (Aaron): roaming workers get a work area of 200 blocks; values still at their old default move up.
            if (config.HunterRadius == 48) config.HunterRadius = fresh.HunterRadius;
            if (config.GathererRadius == 48) config.GathererRadius = fresh.GathererRadius;
            if (config.ProspectorRadius == 64) config.ProspectorRadius = fresh.ProspectorRadius;
            if (config.MinerRadius == 64) config.MinerRadius = fresh.MinerRadius;
            if (config.FisherRadius == 24) config.FisherRadius = fresh.FisherRadius;
            if (config.ForesterMaxRadius == 64) config.ForesterMaxRadius = fresh.ForesterMaxRadius;
            if (config.FarTripMaxRadius == 160) config.FarTripMaxRadius = fresh.FarTripMaxRadius;
            // Trapping: the Primitive Craftsman makes basket traps.
            if (config.HutRecipeOutputs != null && config.HutRecipeOutputs.TryGetValue("craftsman", out var crafts) && !crafts.Contains("baskettrap"))
                config.HutRecipeOutputs["craftsman"] = crafts.Append("baskettrap").ToArray();
        }
        if (config.ConfigVersion < 17)
        {
            // 0.209.0 (Aaron): roots are only dug from big reed patches.
            if (config.GathererRootsLeave == 2) config.GathererRootsLeave = new ColonyConfig().GathererRootsLeave;
            // Bug 181: the Gatherer is listed for reed tops and roots too ("no hut makes it" on the roof binding request).
            config.HutGathers ??= new();
            var gathered = config.HutGathers.GetValueOrDefault("gatherer") ?? Array.Empty<string>();
            config.HutGathers["gatherer"] = gathered.Union(new ColonyConfig().HutGathers["gatherer"]).ToArray();
            // Builder first in the build order, Charcoal Burner from 4 settlers, Smelter from 6 (bug 169, Aaron).
            if ((config.MayorBuildOrder ?? Array.Empty<string>()).SequenceEqual(ColonyConfig.MayorBuildOrder208)) config.MayorBuildOrder = ColonyConfig.NewMayorBuildOrder();
        }
        if (config.ConfigVersion < 18)
        {
            // 0.209.1 (bug 186): the Craftsman makes stick ladders and, with an axe, crude doors.
            var fresh = new ColonyConfig();
            foreach (var (map, fromNew) in new[] { (config.HutRecipeOutputs, fresh.HutRecipeOutputs), (config.HutRecipeTools, fresh.HutRecipeTools) })
            {
                if (map == null) continue;
                map["craftsman"] = (map.GetValueOrDefault("craftsman") ?? Array.Empty<string>()).Union(fromNew["craftsman"]).ToArray();
            }
        }
        if (config.ConfigVersion < 19)
        {
            // 0.209.6 (Aaron): a hunter stays on one animal for 2 to 3 minutes; an old file kept 45 seconds.
            if (config.HunterChaseSeconds == 45f) config.HunterChaseSeconds = 150f;
            // An old file kept the farmer's watering at 30% moisture (the default has been 50% since 0.98.0).
            if (config.FarmerWaterBelow == 0.3f) config.FarmerWaterBelow = 0.5f;
        }
        if (config.ConfigVersion < 20)
        {
            // 0.209.7 (Aaron): a report of every colony every 15 minutes; an old file kept 30.
            if (config.TimedReportMinutes == 30) config.TimedReportMinutes = 15;
        }
        if (config.ConfigVersion < 21)
        {
            // 0.209.8 (Aaron): the hunter takes dead animals at once; an old file kept a 2 minute wait.
            if (config.HunterLeavesKillsSeconds == 120) config.HunterLeavesKillsSeconds = 0;
        }
        if (config.ConfigVersion < 22)
        {
            // 0.209.15 (Aaron): the Primitive Craftsman makes cobblestone from the Gatherer's stones too, so a start
            // hut built with cobblestone does not wait for a Stonemason. The Stonemason keeps the finer stone work.
            var fresh = new ColonyConfig();
            foreach (var (map, fromNew) in new[] { (config.HutRecipeOutputs, fresh.HutRecipeOutputs), (config.MayorMakers, fresh.MayorMakers) })
            {
                if (map == null) continue;
                map["craftsman"] = (map.GetValueOrDefault("craftsman") ?? Array.Empty<string>()).Union(fromNew["craftsman"]).ToArray();
            }
        }
        if (config.ConfigVersion < 23)
        {
            // 0.210.0 (Aaron, 4 Dec): the Primitive Craftsman keeps 32 crude arrows and makes the crude bow.
            var fresh = new ColonyConfig();
            config.CraftsmanDefaultKeep ??= new();
            config.CraftsmanDefaultKeep.TryAdd("game:arrow-crude", 32);
            config.HutRecipeOutputs ??= new();
            config.HutRecipeOutputs["craftsman"] = (config.HutRecipeOutputs.GetValueOrDefault("craftsman") ?? Array.Empty<string>()).Union(fresh.HutRecipeOutputs["craftsman"]).ToArray();
            config.HutRecipeTraits ??= new();
            config.HutRecipeTraits.TryAdd("craftsman", fresh.HutRecipeTraits["craftsman"]);
            // Crops never dip under half water (Aaron).
            if (config.FarmerWaterBelow == 0.5f) config.FarmerWaterBelow = 0.6f;
            // 0.210.1: the wooden pan, oiled hides, lanterns.
            foreach (string hutType in new[] { "craftsman", "gatherer", "tannery", "blacksmith" })
                config.HutRecipeOutputs[hutType] = (config.HutRecipeOutputs.GetValueOrDefault(hutType) ?? Array.Empty<string>()).Union(fresh.HutRecipeOutputs[hutType]).ToArray();
            // At most 4 ladders per settler (Aaron); the cave explorer carries its own load (CaveLaddersCarried).
            if (config.ScaffoldCarry == 16) config.ScaffoldCarry = 4;
            // V23MORE
        }
        if (config.ConfigVersion < 24)
        {
            // 0.210.4 (winter): grass clothes at the Craftsman, hide and fur clothes at the Tanner.
            var fresh = new ColonyConfig();
            config.HutRecipeOutputs ??= new();
            config.HutRecipeTools ??= new();
            foreach (string hutType in new[] { "craftsman", "tannery" })
                config.HutRecipeOutputs[hutType] = (config.HutRecipeOutputs.GetValueOrDefault(hutType) ?? Array.Empty<string>()).Union(fresh.HutRecipeOutputs[hutType]).ToArray();
            config.HutRecipeTools.TryAdd("tannery", fresh.HutRecipeTools["tannery"]);
            if (config.HomeFireKeep == 8) config.HomeFireKeep = 16;
            // V24MORE
        }
        if (config.ConfigVersion < 25)
        {
            // 0.211.0: the 0.210.1 change missed configs already at 23.
            if (config.ScaffoldCarry == 16) config.ScaffoldCarry = 4;
            // V25MORE
        }
        if (config.ConfigVersion < 26)
        {
            // 0.211.1: the Craftsman makes crude (stick) ladders only; board ladders need a saw.
            if (config.HutRecipeOutputs != null && config.HutRecipeOutputs.TryGetValue("craftsman", out var craftsmanMakes))
                config.HutRecipeOutputs["craftsman"] = craftsmanMakes.Select(o => o == "ladder" ? "ladder-stick*" : o).Distinct().ToArray();
            // V26MORE
        }
        if (config.ConfigVersion < 27)
        {
            // 0.212.0: the rest of the pathfinding plan; only new settings.
            // V27MORE
        }
        if (config.ConfigVersion < 28)
        {
            // 0.212.8: the colony makes its own prospecting pick: the Potter keeps the mold, the Smelter casts it after the pickaxe.
            config.PotteryDefaultKeep ??= new();
            config.PotteryDefaultKeep.TryAdd("*toolmold*-prospectingpick", 1);
            var casts = (config.SmelterCasts ?? System.Array.Empty<string>()).ToList();
            if (!casts.Contains("prospectingpick")) casts.Insert(casts.IndexOf("pickaxe") + 1, "prospectingpick");
            config.SmelterCasts = casts.ToArray();
            // V28MORE
        }
        if (config.ConfigVersion < 31)
        {
            // 0.213.28: the Craftsman makes wooden tongs for the Blacksmith and the Smelter.
            if (config.HutRecipeOutputs != null && config.HutRecipeOutputs.TryGetValue("craftsman", out var makesTongs) && !makesTongs.Contains("tongs"))
                config.HutRecipeOutputs["craftsman"] = makesTongs.Append("tongs").ToArray();
            if (config.MayorMakers != null && config.MayorMakers.TryGetValue("craftsman", out var mayorTongs) && !mayorTongs.Contains("game:tongs"))
                config.MayorMakers["craftsman"] = mayorTongs.Append("game:tongs").ToArray();
            // 0.213.33: the Potter makes From Golden Combs ceramic hive parts for the Apiary.
            if (config.MayorMakers != null && config.MayorMakers.TryGetValue("potter", out var potterMakes) && !potterMakes.Contains("fromgoldencombs:ceramicbroodpot-*"))
                config.MayorMakers["potter"] = potterMakes.Concat(new[] { "fromgoldencombs:ceramicbroodpot-*", "fromgoldencombs:hivetop-*" }).ToArray();
            // V30MORE
        }
        if (config.ConfigVersion < 32)
        {
            // 0.214.0 (patch after test 5): Prospector range 500; the Craftsman makes the forge.
            if (config.ProspectorRadius == 200) config.ProspectorRadius = 500;
            if (config.HutRecipeOutputs != null && config.HutRecipeOutputs.TryGetValue("craftsman", out var makesForge) && !makesForge.Contains("forge"))
                config.HutRecipeOutputs["craftsman"] = makesForge.Append("forge").ToArray();
            if (config.MayorMakers != null && config.MayorMakers.TryGetValue("craftsman", out var mayorForge) && !mayorForge.Contains("game:forge"))
                config.MayorMakers["craftsman"] = mayorForge.Append("game:forge").ToArray();
            if ((config.MayorBuildOrder ?? Array.Empty<string>()).SequenceEqual(ColonyConfig.MayorBuildOrder209)) config.MayorBuildOrder = ColonyConfig.NewMayorBuildOrder();
            // Fresh start (Aaron, 3 Dec): a hurt settler goes home to recover at half its health (was 0.4).
            if (Math.Abs(config.RecoverBelowHealth - 0.4f) < 0.001f) config.RecoverBelowHealth = 0.5f;
            // Langstroth hives (0.214.0): the Sawmill makes the parts, the Tanner soaks the sides.
            config.SawmillExtraOutputs = (config.SawmillExtraOutputs ?? Array.Empty<string>()).Union(ColonyConfig.LangstrothSawParts).ToArray();
            if (config.MayorMakers != null)
            {
                foreach (var (type, patterns) in new ColonyConfig().MayorMakers.Where(kv => kv.Key is "sawmill" or "tannery"))
                    config.MayorMakers[type] = (config.MayorMakers.GetValueOrDefault(type) ?? Array.Empty<string>()).Union(patterns).ToArray();
            }
            // V32MORE
        }
        if (config.ConfigVersion < 33)
        {
            // 0.214.2 (review W1): burned roof shingles were added to the Potter's list in 0.213.25 without an upgrade
            // step, so worlds from before then did not know the Potter makes them.
            if (config.MayorMakers != null && config.MayorMakers.TryGetValue("potter", out var potterShingles) && !potterShingles.Contains("game:shingle-burned-*"))
                config.MayorMakers["potter"] = potterShingles.Append("game:shingle-burned-*").ToArray();
            // V33MORE
        }
        config.ConfigVersion = ColonyConfig.CurrentConfigVersion;
    }

    public CitizenRecord? FindCitizen(string? colonyId, int citizenId)
    {
        if (colonyId == null) return null;
        return GetById(colonyId)?.Citizens.Find(c => c.CitizenId == citizenId);
    }

    // ---- Storms ---------------------------------------------------------------------------

    /// <summary>True while a temporal storm is active or due within StormWarningHours.</summary>
    public bool IsStormNear()
    {
        if (sapi.World.Config.GetString("temporalStorms", "sometimes") == "off") return false;
        var data = sapi.ModLoader.GetModSystem<SystemTemporalStability>()?.StormData;
        if (data == null) return false;
        if (data.nowStormActive) return true;
        double hoursUntil = (data.nextStormTotalDays - sapi.World.Calendar.TotalDays) * sapi.World.Calendar.HoursPerDay;
        return hoursUntil >= 0 && hoursUntil <= Config.StormWarningHours;
    }

    // ---- Beds --------------------------------------------------------------------

    /// <summary>
    /// Returns the citizen's bed, claiming a free bed inside the colony if they have none. Vanilla beds and
    /// W4RD0's Furniture beds both count; a furniture double bed takes two settlers. A settler with a
    /// partner looks for a bed near the partner's, a child near a parent's; others take a bed in a
    /// Residence before one elsewhere, nearest the Town Hall.
    /// </summary>
    public BlockPos? EnsureBed(Colony colony, CitizenRecord citizen)
    {
        var ba = sapi.World.BlockAccessor;
        if (citizen.HomeBedPos != null)
        {
            var own = ba.GetBlockEntity(citizen.HomeBedPos);
            if (own != null && BedPlaces(own) > 0) return MoveOutOfSharedBed(colony, citizen) ?? citizen.HomeBedPos;
            // The bed's land is not loaded (the settler is far out): the bed is still there, so keep it.
            if (own == null && ba.GetChunkAtBlockPos(citizen.HomeBedPos) == null) return citizen.HomeBedPos;
        }

        if (citizen.HomeBedPos != null)
        {
            Mod.Logger.Notification("[createacolony] [beds] {0}'s bed at {1} is gone, looking for another", citizen.Name, citizen.HomeBedPos);
            Diary(citizen, "bed at " + citizen.HomeBedPos + " is gone");
        }
        citizen.HomeBedPos = null;
        var taken = BedsTaken(colony);
        var family = (PartnerOf(colony, citizen) is { Alive: true } partner ? new[] { partner } : Array.Empty<CitizenRecord>())
            .Concat(citizen.IsChild ? ParentsOf(colony, citizen) : Enumerable.Empty<CitizenRecord>())
            .Select(c => c.HomeBedPos).FirstOrDefault(p => p != null);
        var anchor = family ?? colony.TownHallPos;
        var boxes = ResidenceBoxes(colony);
        BlockEntity? free = FindBlockEntities<BlockEntity>(colony)
            .Where(b => BedPlaces(b) > taken.GetValueOrDefault(b.Pos))
            // Beds in a Church are the poorhouse: for those with nowhere else.
            .OrderBy(b => IsChurchBed(colony, b.Pos))
            // A Residence first, then a Boarding House, then a bed outside any home.
            .ThenBy(b => family == null ? HomeRank(ResidenceAt(colony, b.Pos, boxes)) : 0)
            // Someone on their own takes an empty bed before half of a stranger's double bed.
            .ThenBy(b => family == null && taken.GetValueOrDefault(b.Pos) > 0)
            .ThenBy(b => b.Pos.DistanceSqTo(anchor.X, anchor.Y, anchor.Z))
            .FirstOrDefault();
        if (free == null) return null;

        Mod.Logger.Notification("[createacolony] [beds] {0} takes the bed at {1}", citizen.Name, free.Pos);
        Diary(citizen, "took the bed at " + free.Pos);
        citizen.HomeBedPos = free.Pos.Copy();
        SaveColony(colony);
        return citizen.HomeBedPos;
    }

    /// <summary>
    /// A settler sharing a double bed with someone who is not family moves to an empty bed in the same home, once
    /// one is free (a bed whose owner died, a new bed). Returns the new bed, or null to stay put.
    /// </summary>
    BlockPos? MoveOutOfSharedBed(Colony colony, CitizenRecord citizen)
    {
        var bed = citizen.HomeBedPos!;
        bool shared = colony.Citizens.Any(c => c.Alive && c.CitizenId != citizen.CitizenId && bed.Equals(c.HomeBedPos) && !IsFamily(colony, citizen, c));
        if (!shared) return null;
        var taken = BedsTaken(colony);
        var boxes = ResidenceBoxes(colony);
        var home = ResidenceAt(colony, bed, boxes);
        var empty = FindBlockEntities<BlockEntity>(colony)
            .Where(b => BedPlaces(b) > 0 && taken.GetValueOrDefault(b.Pos) == 0 && ResidenceAt(colony, b.Pos, boxes) == home)
            .OrderBy(b => b.Pos.DistanceSqTo(bed.X, bed.Y, bed.Z))
            .FirstOrDefault();
        if (empty == null) return null;
        citizen.HomeBedPos = empty.Pos.Copy();
        SaveColony(colony);
        return citizen.HomeBedPos;
    }

    /// <summary>Partners, or a parent and child: the people who share a bed.</summary>
    bool IsFamily(Colony colony, CitizenRecord a, CitizenRecord b) =>
        (a.PartnerId != 0 && a.PartnerId == b.CitizenId) || (b.PartnerId != 0 && b.PartnerId == a.CitizenId)
        || ParentsOf(colony, a).Contains(b) || ParentsOf(colony, b).Contains(a);

    /// <summary>How many living settlers sleep in each bed.</summary>
    Dictionary<BlockPos, int> BedsTaken(Colony colony) => colony.Citizens
        .Where(c => c.Alive && c.HomeBedPos != null)
        .GroupBy(c => c.HomeBedPos!)
        .ToDictionary(g => g.Key, g => g.Count());

    /// <summary>All loaded block entities of a type on the colony's land: the Town Hall's square and every hut's.</summary>
    IEnumerable<T> FindBlockEntities<T>(Colony colony) where T : BlockEntity
    {
        var claim = FindClaim(colony);
        if (claim == null) yield break;
        // Squares overlap, so each chunk is looked at once and each block entity checked against the whole claim.
        int size = GlobalConstants.ChunkSize;
        var chunks = new HashSet<(int, int, int)>();
        foreach (var area in claim.Areas)
        {
            for (int cx = area.X1 / size; cx <= area.X2 / size; cx++)
            for (int cy = Math.Max(0, area.Y1) / size; cy <= area.Y2 / size; cy++)
            for (int cz = area.Z1 / size; cz <= area.Z2 / size; cz++)
            {
                chunks.Add((cx, cy, cz));
            }
        }
        foreach (var (cx, cy, cz) in chunks)
        {
            var chunk = sapi.World.BlockAccessor.GetChunk(cx, cy, cz);
            if (chunk?.BlockEntities == null) continue;
            foreach (var be in chunk.BlockEntities.Values)
            {
                if (be is T match && claim.PositionInside(be.Pos)) yield return match;
            }
        }
    }

    /// <summary>All loaded block entities of a type inside an area.</summary>
    IEnumerable<T> FindBlockEntities<T>(Cuboidi area) where T : BlockEntity
    {
        int size = GlobalConstants.ChunkSize;
        for (int cx = area.X1 / size; cx <= area.X2 / size; cx++)
        for (int cy = Math.Max(0, area.Y1) / size; cy <= area.Y2 / size; cy++)
        for (int cz = area.Z1 / size; cz <= area.Z2 / size; cz++)
        {
            var chunk = sapi.World.BlockAccessor.GetChunk(cx, cy, cz);
            if (chunk?.BlockEntities == null) continue;
            foreach (var be in chunk.BlockEntities.Values)
            {
                if (be is T match && area.ContainsOrTouches(be.Pos)) yield return match;
            }
        }
    }

    // ---- Respawning -----------------------------------------------------------------------

    /// <summary>
    /// Every few seconds: bring knocked-out settlers back once they have recovered, and respawn
    /// settlers whose entity has been missing for a while (chunk lost, killed while unloaded).
    /// Only runs while the Town Hall area is loaded, so unloaded settlers are not duplicated.
    /// </summary>
    void OnColonyTick(float dt)
    {
        double now = sapi.World.Calendar.TotalDays;
        LiftAllTraderClaims();
        RestoreTraderClaims();
        foreach (var colony in colonies.Values)
        {
            if (sapi.World.BlockAccessor.GetChunkAtBlockPos(colony.TownHallPos) == null) continue;
            EnsureCoreBuildings(colony);
            RefreshClaim(colony);
            TickWanderers(colony, now);
            TickBailiff(colony, now);
            TickAutoTown(colony, now);
            TickNests(colony, now);
            TickRot(colony);
            TickCider(colony);
            TickMayor(colony, now);
            TickMoney(colony);
            TickTraders(colony);
            TickWaitingForRoom(colony);
            TickFamilies(colony, now);
            EnsureSkills(colony);
            EnsureTraits(colony);
            EnsurePassions(colony);
            TickTraits(colony, now);
            TickSkills(colony, now);
            TickHappiness(colony);
            TickChurch(colony);
            TickGraveyard(colony);
            TickWinter(colony);
            TickHomeFires(colony);
            TickPantries(colony);
            TickGardens(colony);
            TickSchool(colony);
            TickRequests(colony, now);
            EnsureMinStock(colony);
            TidyToolRequests(colony);
            TidyHutRequests(colony);
            DropStaleStatuses(colony);
            TrackBuildWaits(colony);
            TickSpareFuel(colony);
            TickSettlerKit(colony);
            TickUpkeep(colony);
            TickLostSettlers(colony, now);

            foreach (var citizen in colony.Citizens.ToList())
            {
                if (!citizen.Alive) continue;

                if (citizen.IsDowned)
                {
                    if (now >= citizen.DownedUntilTotalDays)
                    {
                        citizen.DownedUntilTotalDays = 0;
                        citizen.Saturation = Config.SaturationMax * 0.5f;
                        LogEvent(colony, "event-recovered", citizen.Name);
                        SpawnEntityFor(colony, citizen);
                    }
                    continue;
                }

                var entity = sapi.World.GetEntityById(citizen.EntityId);
                if (entity != null && entity.Alive)
                {
                    citizen.LastSeenTotalDays = now;
                    citizen.LastSeenPos = entity.Pos.XYZ.Clone(); // where FarWork looks for it if its land unloads
                    continue;
                }

                if (citizen.LastSeenTotalDays > 0 && (now - citizen.LastSeenTotalDays > Config.RespawnMissingAfterDays || GoneFromLoadedLand(citizen)))
                {
                    // A lost visitor has simply moved on.
                    if (citizen.Visitor)
                    {
                        ForgetCitizen(colony, citizen);
                        continue;
                    }
                    Mod.Logger.Notification("Settler {0} of {1} was missing, respawning at the Town Hall", citizen.Name, colony.Name);
                    SpawnEntityFor(colony, citizen);
                }
            }
        }
    }

    readonly Dictionary<long, long> missingSinceMs = new();

    /// <summary>
    /// 0.210.0: true when a settler's body has been absent for RespawnLoadedAfterSeconds while the land all around
    /// where it was last seen is loaded, so it cannot simply be out of sight (a world opened without the mod loses
    /// the bodies; Aaron, 4 Dec). Such a settler respawns at once instead of after half a game day.
    /// </summary>
    bool GoneFromLoadedLand(CitizenRecord citizen)
    {
        if (Config.RespawnLoadedAfterSeconds <= 0 || citizen.LastSeenPos == null) return false;
        var ba = sapi.World.BlockAccessor;
        var at = citizen.LastSeenPos.AsBlockPos;
        for (int dx = -64; dx <= 64; dx += 32)
        for (int dz = -64; dz <= 64; dz += 32)
        {
            if (ba.GetChunkAtBlockPos(at.AddCopy(dx, 0, dz)) == null)
            {
                missingSinceMs.Remove(citizen.EntityId);
                return false;
            }
        }
        long nowMs = sapi.World.ElapsedMilliseconds;
        if (!missingSinceMs.TryGetValue(citizen.EntityId, out long since)) missingSinceMs[citizen.EntityId] = since = nowMs;
        if (nowMs - since < Config.RespawnLoadedAfterSeconds * 1000L) return false;
        missingSinceMs.Remove(citizen.EntityId);
        return true;
    }

    public Colony? GetById(string colonyId) => colonies.GetValueOrDefault(colonyId);

    public Colony? GetAt(BlockPos pos)
    {
        foreach (var claim in sapi.World.Claims.Get(pos) ?? Array.Empty<LandClaim>())
        {
            if (claim.Description?.StartsWith(ClaimDescriptionPrefix) == true)
            {
                var colony = colonies.Values.FirstOrDefault(c => ClaimDescription(c) == claim.Description);
                if (colony != null) return colony;
            }
        }
        return null;
    }

    public Colony? GetOwnedBy(string playerUid) => colonies.Values.FirstOrDefault(c => c.OwnerUid == playerUid);

    public FoundColonyResult TryFoundColony(IServerPlayer founder, BlockPos townHallPos, string name, out Colony? colony, int? rotation = null)
    {
        colony = null;
        if (GetOwnedBy(founder.PlayerUID) != null) return FoundColonyResult.AlreadyOwnsColony;
        if (!sapi.World.Claims.TryAccess(founder, townHallPos, EnumBlockAccessFlags.BuildOrBreak)) return FoundColonyResult.NoPermission;

        var area = FitClaim(townHallPos, ClaimSize(BuildingTypes.TownHall), null);
        if (area == null) return FoundColonyResult.OverlapsClaim;

        colony = new Colony
        {
            ColonyId = Guid.NewGuid().ToString("N"),
            Name = name,
            TownHallPos = townHallPos.Copy(),
            ClaimRadius = area.SizeX / 2,
            FoundedTotalDays = sapi.World.Calendar.TotalDays,
            // Bug 123: a new colony hires and houses its settlers by itself; old saves keep their switches.
            AutoHiring = true,
            AutoHousing = true,
            StartingFood = Config.StartingFoodDays > 0
        };
        colony.Members.Add(new ColonyMember { PlayerUid = founder.PlayerUID, LastKnownName = founder.PlayerName, Role = ColonyRole.Owner });
        colony.Events.Add(new ColonyEvent { TotalDays = colony.FoundedTotalDays, Key = "event-founded", Args = { founder.PlayerName } });

        var claim = LandClaim.CreateClaim(founder, protectionLevel: 1);
        claim.Description = ClaimDescription(colony);
        claim.AddArea(area);
        sapi.World.Claims.Add(claim);

        // Bug 127: no hut could make packed dirt, which Aaron's builds need. The Primitive Craftsman knows it from the start (his idea: 6 soil, 6 packed dirt).
        colony.CustomRecipes.Add(new CustomRecipe
        {
            Id = colony.NextCustomRecipeId++,
            HutType = BuildingTypes.Craftsman,
            Inputs = { new CustomRecipePart { Code = "game:soil-medium-none", IsBlock = true, Quantity = 6 } },
            Output = new CustomRecipePart { Code = "game:packeddirt", IsBlock = true, Quantity = 6 },
            AnyType = true,
            TaughtBy = "Vintage Colonies"
        });
        colonies[colony.ColonyId] = colony;
        AddBuilding(colony, BuildingTypes.TownHall, townHallPos, rotation ?? RotationFor(founder));
        SaveColony(colony);
        return FoundColonyResult.Ok;
    }

    public void Disband(Colony colony)
    {
        // The settlers go with the colony; any that are not loaded now leave when they are (EntityBehaviorColonyCitizen).
        foreach (var citizen in colony.Citizens)
        {
            if (sapi.World.GetEntityById(citizen.EntityId) is { Alive: true } entity) entity.Die(EnumDespawnReason.Removed);
        }
        storageSpots.Clear();
        disbanded.Add(colony.ColonyId);
        sapi.WorldManager.SaveGame.StoreData(DisbandedKey, disbanded.ToList());
        var claim = FindClaim(colony);
        if (claim != null) sapi.World.Claims.Remove(claim);

        colonies.Remove(colony.ColonyId);
        sapi.WorldManager.SaveGame.StoreData(ColonyKeyPrefix + colony.ColonyId, null);
        SaveIndex();
    }

    /// <summary>
    /// Adds or changes a member's role, and mirrors build access into the vanilla claim
    /// so vanilla protection and the /land commands agree with the colony.
    /// </summary>
    public void SetMemberRole(Colony colony, string playerUid, string playerName, ColonyRole role)
    {
        colony.Members.RemoveAll(m => m.PlayerUid == playerUid);
        if (role > ColonyRole.Visitor)
        {
            colony.Members.Add(new ColonyMember { PlayerUid = playerUid, LastKnownName = playerName, Role = role });
        }

        var claim = FindClaim(colony);
        if (claim != null && claim.OwnedByPlayerUid != playerUid)
        {
            // Claims are replaced rather than edited so the server re-syncs them to clients.
            sapi.World.Claims.Remove(claim);
            if (role > ColonyRole.Visitor)
            {
                claim.PermittedPlayerUids[playerUid] = EnumBlockAccessFlags.BuildOrBreak | EnumBlockAccessFlags.Use;
                claim.PermittedPlayerLastKnownPlayerName[playerUid] = playerName;
            }
            else
            {
                claim.PermittedPlayerUids.Remove(playerUid);
                claim.PermittedPlayerLastKnownPlayerName.Remove(playerUid);
            }
            sapi.World.Claims.Add(claim);
        }

        SaveColony(colony);
    }

    /// <summary>Spawns the colony's first settlers next to the Town Hall.</summary>
    public void SpawnStartingSettlers(Colony colony)
    {
        int min = Math.Max(0, Config.StartingSettlersMin);
        int max = Math.Max(min, Config.StartingSettlersMax);
        int count = sapi.World.Rand.Next(min, max + 1);
        for (int i = 0; i < count; i++) SpawnSettler(colony, null);
    }

    /// <summary>
    /// Creates a citizen record and its entity, beside the Town Hall or at the given spot. A visitor is
    /// a wanderer asking to join. Returns null if the entity type is missing.
    /// </summary>
    public CitizenRecord? SpawnSettler(Colony colony, string? name, string? sex = null, Vec3d? at = null, bool visitor = false, bool child = false)
    {
        sex ??= RandomSex();
        if (sapi.World.GetEntityType(SettlerCode(sex, child)) == null)
        {
            Mod.Logger.Error("Entity type {0} not found", SettlerCode(sex, child));
            return null;
        }
        name ??= RandomName(colony, sex);
        double now = sapi.World.Calendar.TotalDays;

        var record = new CitizenRecord
        {
            CitizenId = colony.NextCitizenId++,
            Name = name,
            Surname = SurnameOf(name),
            Sex = sex,
            Saturation = Config.SaturationMax,
            Visitor = visitor,
            VisitorUntilTotalDays = visitor ? now + Config.WandererWaitDays : 0,
            JoinedTotalDays = now,
            GrowsUpTotalDays = child ? now + Math.Max(0.01, Config.FamilyChildGrowDays) : 0,
            SkillsRolled = true
        };
        // Grown-ups from outside bring what they learned before; children start from nothing (see GrowUp).
        if (!child) record.SkillXp = RollStartingSkills();
        // Traits too; children get theirs from their parents in HaveChild.
        record.TraitsRolled = true;
        if (!child)
        {
            record.Traits = RollTraits();
            ApplyTraitSkillStart(record.SkillXp, record.Traits);
            record.Passions = RollPassions(record.SkillXp, record.Traits);
            record.PassionsRolled = true;
        }
        colony.Citizens.Add(record);
        SpawnEntityFor(colony, record, at);
        return record;
    }

    /// <summary>Spawns (or respawns) the entity for an existing citizen record, next to the Town Hall unless a spot is given.</summary>
    public void SpawnEntityFor(Colony colony, CitizenRecord record, Vec3d? at = null)
    {
        var type = sapi.World.GetEntityType(SettlerCode(record.Sex, record.IsChild));
        if (type == null) return;

        var entity = (EntitySettler)sapi.World.ClassRegistry.CreateEntity(type);
        entity.ColonyId = colony.ColonyId;
        entity.CitizenId = record.CitizenId;

        entity.Pos.SetPos(at ?? Beside(colony.TownHallPos));
        PresetSkin(record, entity);
        sapi.World.SpawnEntity(entity);
        entity.GetBehavior<EntityBehaviorNameTag>()?.SetName(record.Name);

        record.EntityId = entity.EntityId;
        PrepareSettler(colony, record, entity);
        record.LastSeenTotalDays = sapi.World.Calendar.TotalDays;
        SaveColony(colony);
    }

    /// <summary>A random spot two blocks from a building's block, so settlers do not spawn inside each other.</summary>
    public Vec3d Beside(BlockPos pos)
    {
        double angle = sapi.World.Rand.NextDouble() * GameMath.TWOPI;
        return pos.ToVec3d().Add(0.5 + Math.Cos(angle) * 2, 1, 0.5 + Math.Sin(angle) * 2);
    }

    /// <summary>The entity type of a settler: the small one for children.</summary>
    static AssetLocation SettlerCode(string sex, bool child = false) => new AssetLocation(CreateAColonyModSystem.ModId, (child ? "settlerchild-" : "settler-") + sex);

    static string ClaimDescription(Colony colony) => ClaimDescriptionPrefix + colony.ColonyId;

    LandClaim? FindClaim(Colony colony)
    {
        string description = ClaimDescription(colony);
        return sapi.World.Claims.All.FirstOrDefault(c => c.Description == description);
    }

    void OnSaveGameLoaded()
    {
        colonies.Clear();
        disbanded.Clear();
        disbanded.UnionWith(sapi.WorldManager.SaveGame.GetData<List<string>>(DisbandedKey) ?? new List<string>());
        var ids = sapi.WorldManager.SaveGame.GetData<List<string>>(IndexKey) ?? new List<string>();
        foreach (string id in ids)
        {
            try
            {
                byte[] data = sapi.WorldManager.SaveGame.GetData(ColonyKeyPrefix + id);
                if (data == null) continue;
                var colony = SerializerUtil.Deserialize<Colony>(data);
                MoveOffOldStyles(colony);
                colonies[colony.ColonyId] = colony;
            }
            catch (Exception e)
            {
                // One corrupt colony must not take the others down with it.
                Mod.Logger.Error("Failed to load colony {0}: {1}", id, e);
            }
        }
        Mod.Logger.Notification("Loaded {0} colonies", colonies.Count);
    }

    /// <summary>
    /// Buildings may be in a pack that was removed: the Testing style (before 0.46.0), or 12th Century
    /// Inspired and KCD2 Inspired (0.46.0 and 0.47.0). Town Halls and Builder's Huts from Testing have been
    /// built from Dev's Builds since 0.26.1, so they stay with it; everything else moves to the default
    /// pack, which has every building. Medieval Oak (Alt) became the "alt" type in Medieval Oak (0.66.0).
    /// </summary>
    static void MoveOffOldStyles(Colony colony)
    {
        foreach (var building in colony.Buildings)
        {
            if (building.Style == BlueprintStyles.OldMedievalOakAlt)
            {
                building.Style = BlueprintStyles.MedievalOak;
                if (string.IsNullOrEmpty(building.Variant)) building.Variant = BlueprintStyles.AltVariant;
                continue;
            }
            if (BlueprintStyles.Exists(building.Style)) continue;
            bool fromTesting = building.Style is null or "" or BlueprintStyles.OldTesting;
            bool devs = fromTesting && building.Type is BuildingTypes.TownHall or BuildingTypes.Builder;
            building.Style = devs ? BlueprintStyles.DevsBuilds : BlueprintStyles.Default;
        }
    }

    void OnGameWorldSave()
    {
        dirtyColonies.Clear();
        foreach (var colony in colonies.Values) SaveColony(colony, saveIndex: false);
        SaveIndex();
    }

    /// <summary>Colonies changed since they were last written to the save.</summary>
    readonly HashSet<string> dirtyColonies = new();
    const int DirtySaveMs = 30_000;

    /// <summary>
    /// Notes that the colony changed. Writing a whole colony on every change made busy colonies stutter, so
    /// changed colonies are written together every half minute, and all of them whenever the world saves.
    /// </summary>
    public void MarkDirty(Colony colony) => dirtyColonies.Add(colony.ColonyId);

    void SaveDirty()
    {
        if (dirtyColonies.Count == 0) return;
        foreach (var id in dirtyColonies.ToList())
        {
            if (colonies.TryGetValue(id, out var colony)) SaveColony(colony, saveIndex: false);
        }
        dirtyColonies.Clear();
    }

    void SaveColony(Colony colony, bool saveIndex = true)
    {
        sapi.WorldManager.SaveGame.StoreData(ColonyKeyPrefix + colony.ColonyId, SerializerUtil.Serialize(colony));
        if (saveIndex) SaveIndex();
    }

    void SaveIndex()
    {
        sapi.WorldManager.SaveGame.StoreData(IndexKey, colonies.Keys.ToList());
    }
}
