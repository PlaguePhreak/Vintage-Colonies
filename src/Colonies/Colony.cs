using System.Collections.Generic;
using ProtoBuf;
using Vintagestory.API.MathTools;

namespace CreateAColony.Colonies;

public enum ColonyRole
{
    Visitor = 0,
    Member = 1,
    Officer = 2,
    Owner = 3
}

[ProtoContract]
public class ColonyMember
{
    [ProtoMember(1)] public string PlayerUid = "";
    [ProtoMember(2)] public string LastKnownName = "";
    [ProtoMember(3)] public ColonyRole Role = ColonyRole.Member;
    /// <summary>A custom rank the owner made (ColonyRank.Id), on top of the Member role; 0 for none.</summary>
    [ProtoMember(3710)] public int RankId;
}

/// <summary>A rank the owner made on the Permissions tab: a Member who may also do the ticked things (ColonyManager.Ranks.cs).</summary>
[ProtoContract]
public class ColonyRank
{
    [ProtoMember(1)] public int Id;
    [ProtoMember(2)] public string Name = "";
    /// <summary>The ticked permissions (RankPerm flags).</summary>
    [ProtoMember(3)] public int Perms;
}

/// <summary>One line of the permission log: who did a guarded thing, what and when.</summary>
[ProtoContract]
public class PermissionLogEntry
{
    [ProtoMember(1)] public string Player = "";
    [ProtoMember(2)] public string What = "";
    [ProtoMember(3)] public double TotalHours;
}

/// <summary>
/// Authoritative server-side record for one settler. The entity is only a view of this:
/// if the entity is lost, the colony respawns it from here.
/// </summary>
[ProtoContract]
public class CitizenRecord
{
    [ProtoMember(1)] public int CitizenId;
    [ProtoMember(2)] public long EntityId;
    [ProtoMember(3)] public string Name = "";
    [ProtoMember(4)] public string Sex = "male";
    [ProtoMember(5)] public string? JobCode;
    [ProtoMember(6)] public BlockPos? HomeBedPos;
    [ProtoMember(7)] public BlockPos? WorkplacePos;
    // IsRequired: protobuf-net skips zero values, which would reload as the non-zero initializer.
    [ProtoMember(8, IsRequired = true)] public float Saturation = -1f; // -1 = not set yet, filled to max on first tick
    [ProtoMember(9)] public Vec3d? LastSeenPos;
    [ProtoMember(10, IsRequired = true)] public bool Alive = true;
    /// <summary>Set when Permadeath is off and the settler was knocked out instead of killed.</summary>
    [ProtoMember(11)] public double DownedUntilTotalDays;
    [ProtoMember(12)] public double LastSeenTotalDays;
    /// <summary>Old single carried stack; moved into Pack when first read.</summary>
    [ProtoMember(13)] public byte[]? CarriedStack;
    /// <summary>The settler's own inventory, serialized stacks, so items survive a save mid-trip.</summary>
    [ProtoMember(14)] public List<byte[]> Pack = new();
    /// <summary>Bags the settler wears; each adds its slots to the inventory.</summary>
    [ProtoMember(15)] public List<byte[]> Bags = new();
    /// <summary>A wanderer asking to join: it has no job until an officer welcomes it, and leaves if nobody does.</summary>
    [ProtoMember(16)] public bool Visitor;
    /// <summary>When a visitor nobody welcomed gives up and leaves.</summary>
    [ProtoMember(17)] public double VisitorUntilTotalDays;
    /// <summary>Food groups (EnumFoodCategory) of the settler's last few meals, oldest first.</summary>
    [ProtoMember(18)] public List<int> RecentFood = new();
    /// <summary>Armor the settler wears (helmet, body, legs), serialized stacks; it takes the blows first.</summary>
    [ProtoMember(19)] public List<byte[]> Armor = new();
    /// <summary>The family name, also the last word of Name; children take one of their parents'.</summary>
    [ProtoMember(20)] public string Surname = "";
    /// <summary>The settler this one shares a home with, 0 if single. Stays set after the partner dies.</summary>
    [ProtoMember(21)] public int PartnerId;
    /// <summary>A child's mother and father (citizen ids); empty for settlers who came from outside.</summary>
    [ProtoMember(22)] public List<int> ParentIds = new();
    /// <summary>When the settler joined the colony or was born; 0 in older saves, which counts as long ago.</summary>
    [ProtoMember(23)] public double JoinedTotalDays;
    /// <summary>A child grows up at this time; 0 for adults.</summary>
    [ProtoMember(24)] public double GrowsUpTotalDays;
    /// <summary>When this couple last had a child, so the next one waits a while.</summary>
    [ProtoMember(25)] public double LastChildTotalDays;
    /// <summary>When a settler died for good (permadeath); 0 if alive, or dead before 0.33.0 recorded it.</summary>
    [ProtoMember(26)] public double DiedTotalDays;
    /// <summary>What killed them: "entity:game:wolf-male", "player:Name" or "type:Hunger"; empty when not known.</summary>
    [ProtoMember(63)] public string DeathCause = "";
    /// <summary>Whether a priest has held a dead settler's funeral (ColonyManager.Church.cs). Being laid in a grave is Interred.</summary>
    [ProtoMember(27)] public bool Buried;
    /// <summary>Laid in a grave at a Graveyard by an undertaker (ColonyManager.Graveyard.cs), at GravePos.</summary>
    [ProtoMember(3300)] public bool Interred;
    [ProtoMember(3301)] public BlockPos? GravePos;
    /// <summary>The undertaker held the small funeral at the grave.</summary>
    [ProtoMember(3302)] public bool SmallFuneral;
    /// <summary>A dead settler's body still lies somewhere (or is being carried) for an undertaker to bury.</summary>
    [ProtoMember(3303)] public bool HasBody;
    /// <summary>XP in each skill, by skill code (config/skills.json); the level follows from it. See ColonyManager.Skills.cs.</summary>
    [ProtoMember(28)] public Dictionary<string, int> SkillXp = new();
    /// <summary>Whether starting skills were rolled, so settlers from saves before skills get theirs once.</summary>
    [ProtoMember(29)] public bool SkillsRolled;
    /// <summary>Traits they were born with or earned, each with its level (config/colonytraits.json; ColonyManager.Traits.cs). 30-34 are traits; the settler inventory thread uses 40+.</summary>
    [ProtoMember(30)] public List<TraitRecord> Traits = new();
    /// <summary>Whether traits were rolled, so settlers from saves before traits get theirs once.</summary>
    [ProtoMember(31)] public bool TraitsRolled;
    /// <summary>Kills as a guard, for the earned Veteran trait.</summary>
    [ProtoMember(32)] public int Kills;
    /// <summary>When the settler was knocked out lately (total days), for the earned Shaken trait.</summary>
    [ProtoMember(33)] public List<double> DownedDays = new();
    /// <summary>While Shaken: when it fades, if they are not knocked out again before then.</summary>
    [ProtoMember(34)] public double ShakenUntilTotalDays;
    // 30-39 are left for the traits and quest work.
    /// <summary>
    /// The tool bar, kept apart from the inventory: weapon, three tools, offhand (see ColonyManager.Gear.cs).
    /// Serialized stacks, an empty array where a slot is empty.
    /// </summary>
    [ProtoMember(40)] public List<byte[]> ToolBar = new();
    /// <summary>Clothes worn, by the game's dress slot (EnumCharacterDressType 0-11); an empty array where the slot is empty.</summary>
    [ProtoMember(41)] public List<byte[]> Clothes = new();
    /// <summary>Set once the settler got its starting (Commoner) clothes, so clothes a player takes off stay off.</summary>
    [ProtoMember(42)] public bool Dressed;
    /// <summary>The settler's look from the player character creator: skin part code to chosen variant.</summary>
    [ProtoMember(43)] public Dictionary<string, string> Skin = new();
    /// <summary>Food the settler carries to eat on the go, kept apart from the inventory so it is never unloaded with the harvest.</summary>
    [ProtoMember(44)] public List<byte[]> Lunch = new();
    /// <summary>Passions by skill code: 1 = Interested (one flame), 2 = Burning (two flames). 50-59 are skills and happiness.</summary>
    [ProtoMember(50)] public Dictionary<string, int> Passions = new();
    /// <summary>Whether passions were rolled, so settlers from saves before passions get theirs once.</summary>
    [ProtoMember(51)] public bool PassionsRolled;
    /// <summary>XP gained in each skill on SkillXpDay, for the daily soft cap.</summary>
    [ProtoMember(52)] public Dictionary<string, int> SkillXpToday = new();
    [ProtoMember(53)] public int SkillXpDay;
    /// <summary>Mood from 0 to 100; -1 until first set (starts at 50). See ColonyManager.Happiness.cs.</summary>
    [ProtoMember(54, IsRequired = true)] public float Happiness = -1f;
    /// <summary>Thoughts that last a while: a good meal, a death in the family, being knocked out.</summary>
    [ProtoMember(55)] public List<ThoughtRecord> Thoughts = new();
    /// <summary>While above the current time: too unhappy to work, sulking.</summary>
    [ProtoMember(56)] public double BreakdownUntilTotalDays;
    // 60-69 are job settings.
    /// <summary>What the settler does at a hut that has more than one kind of work: a Prospector's Hut's ProspectorRoles.</summary>
    [ProtoMember(60)] public int WorkRole;
    /// <summary>A prospector on Mine ore: its own trip to prospected ore, kept apart from its hut mate's.</summary>
    [ProtoMember(61)] public MineTrip Trip = new();
    /// <summary>
    /// How well fed the settler is in each food group (EnumFoodCategory: fruit, vegetable, protein, grain, dairy),
    /// 0 to SaturationMax, as the player's nutrition bars: eating fills a group, and it drains with hunger.
    /// </summary>
    [ProtoMember(62)] public List<float> Nutrition = new();
    /// <summary>A former trader who joined while the colony was full: sits at the Tavern doing nothing until there is room.</summary>
    [ProtoMember(240)] public bool WaitingForRoom;
    /// <summary>The trade of a trader who joined the colony ("foods", "survivalgoods" ...), empty for everyone else.</summary>
    [ProtoMember(241)] public string FormerTrade = "";
    /// <summary>The job a former trader takes once there is room and a hut for it.</summary>
    [ProtoMember(242)] public string PlannedJob = "";
    // 110-119: the bailiff (ColonyManager.Bailiff.cs).
    /// <summary>A worker the bailiff lent to another hut while its own could not work: its own job and hut, and when it goes back.</summary>
    [ProtoMember(110)] public string? HomeJob;
    [ProtoMember(111)] public BlockPos? HomeWorkplacePos;
    [ProtoMember(112)] public double LentUntilTotalDays;
    /// <summary>True when a player gave this job by hand (0.201.0): the Bailiff leaves it alone until the player changes it.</summary>
    [ProtoMember(115)] public bool JobSetByPlayer;
    /// <summary>When the Bailiff or the Mayor last gave this settler a job or lent them out (total days): not again within BailiffMoveAgainDays.</summary>
    [ProtoMember(116)] public double LastMovedTotalDays;
    /// <summary>A lent worker whose own hut was waiting for a delivery: they go back as soon as it has come.</summary>
    [ProtoMember(117)] public bool LentWaiting;
    /// <summary>The settler's coins: wages in, taxes out (ColonyManager.Economy.cs).</summary>
    [ProtoMember(113)] public int Purse;
    /// <summary>True when their last wage could not be paid in full; cleared on the next payday they are paid.</summary>
    [ProtoMember(114)] public bool Unpaid;

    // 280-289: healing (ColonyManager.Healing.cs).
    /// <summary>The bandage or poultice the settler carries for when it gets hurt, kept apart from its inventory so it is never hauled off.</summary>
    [ProtoMember(280)] public byte[]? FirstAid;

    // 300-319: the church and religion (ColonyManager.Church.cs).
    /// <summary>How strongly the settler believes, 0 to 100; -1 until rolled.</summary>
    [ProtoMember(300, IsRequired = true)] public float Faith = -1f;
    /// <summary>The in-game day of the last church service they went to; -1 for never.</summary>
    [ProtoMember(301, IsRequired = true)] public int LastServiceDay = -1;
    /// <summary>After a service they learn faster until this time (total days).</summary>
    [ProtoMember(302)] public double LearnBoostUntilTotalDays;
    /// <summary>A guard that fights with a bow or sling (Colony militia tab), as long as it has one and something to shoot.</summary>
    [ProtoMember(3100)] public bool GuardRanged;
    /// <summary>Ill from a bite of the Restless (0.187.0) until this time (total days); 0 when well. ColonyManager.IsSick.</summary>
    [ProtoMember(3800)] public double SickUntilTotalDays;
    // 4400-4409: school (0.193.0, ColonyManager.School.cs). Children only; used when they grow up.
    /// <summary>Lessons had at the School.</summary>
    [ProtoMember(4400)] public int SchoolDays;
    /// <summary>The in-game day of the last lesson; -1 for never.</summary>
    [ProtoMember(4401, IsRequired = true)] public int LastLessonDay = -1;
    /// <summary>Lessons had in each skill.</summary>
    [ProtoMember(4402)] public Dictionary<string, int> LessonSkills = new();
    /// <summary>XP picked up by watching a parent work, by skill.</summary>
    [ProtoMember(4403)] public Dictionary<string, int> WatchedXp = new();
    /// <summary>The in-game day they last watched a parent work; -1 for never.</summary>
    [ProtoMember(4404, IsRequired = true)] public int LastWatchDay = -1;

    public bool IsDowned => DownedUntilTotalDays > 0;
    public bool IsChild => GrowsUpTotalDays > 0;
}

/// <summary>
/// "Bring N of this item to that container." Builders will create these in a later milestone; for now
/// officers create them with /colony request. A courier leases a request while carrying it so two
/// couriers never fetch the same thing; a lease that runs out (courier died, got stuck) frees it again.
/// </summary>
/// <summary>Colony.MayorMode: what the Mayor does about buildings.</summary>
public static class MayorModes
{
    public const int Off = 0;
    /// <summary>The Mayor shows the plan and waits for Approve, Other spot or Skip this one.</summary>
    public const int Ask = 1;
    /// <summary>The Mayor builds without asking (Town Hall upgrades still ask).</summary>
    public const int OnOwn = 2;
}

/// <summary>
/// Something the Mayor wants to do (ColonyManager.Mayor.cs): put a new hut down at Pos, turned by Rotation, or, with
/// BuildingId set, order the next level of that building. Reason is a lang key with ReasonArgs ("@" args are lang keys).
/// </summary>
[ProtoContract]
public class MayorPlan
{
    [ProtoMember(1)] public string Type = "";
    [ProtoMember(2)] public BlockPos Pos = new BlockPos(0);
    [ProtoMember(3)] public int Rotation;
    [ProtoMember(4)] public string Style = "";
    [ProtoMember(5)] public string Variant = "";
    /// <summary>The building to upgrade; 0 for a new building.</summary>
    [ProtoMember(6)] public int BuildingId;
    [ProtoMember(7)] public string Reason = "";
    [ProtoMember(8)] public List<string> ReasonArgs = new();
    /// <summary>A Courier's Station: a single block put in the Warehouse, with no building of its own.</summary>
    [ProtoMember(9)] public bool Station;
    /// <summary>The level the upgrade goes to.</summary>
    [ProtoMember(10)] public int Level;
    /// <summary>Approved (or the Mayor builds on their own): carried out as soon as there is a hut block.</summary>
    [ProtoMember(11)] public bool Approved;
    /// <summary>Huts work at level 0 (0.205.0): the hut block is put down and given a worker, without a build.</summary>
    [ProtoMember(12)] public bool Unbuilt;
}

[ProtoContract]
public class DeliveryRequest
{
    [ProtoMember(1)] public int RequestId;
    /// <summary>Item or block code, wildcards allowed, e.g. "game:plank-*".</summary>
    [ProtoMember(2)] public string ItemCode = "";
    [ProtoMember(3)] public int Quantity;
    [ProtoMember(4)] public int Delivered;
    [ProtoMember(5)] public BlockPos DestPos = new BlockPos(0);
    [ProtoMember(6)] public string RequestedBy = "";
    [ProtoMember(7)] public int LeasedByCitizenId;
    [ProtoMember(8)] public double LeaseUntilTotalHours;
    /// <summary>How many of Quantity are a spare on top of what the hut needs (ColonyManager.AddRequest, 0.142.0).</summary>
    [ProtoMember(20)] public int Extra;

    public int Remaining => Quantity - Delivered;
}

/// <summary>
/// A hut block and the building grown around it from blueprints. Level 0 means only the hut block
/// stands; a work order (TargetLevel above Level) asks a builder to build the next blueprint level.
/// </summary>
[ProtoContract]
public class Building
{
    /// <summary>The order a crafting hut makes things in (keys of what it keeps), set on its Priorities tab. Empty: most wanted first.</summary>
    [ProtoMember(240)] public List<string> Priorities = new();
    /// <summary>An Apiary: the beekeeper never harvests the last skep with bees (Work area tab).</summary>
    [ProtoMember(2700, IsRequired = true)] public bool KeepLastColony = true;
    /// <summary>An Apiary: empty skeps its beekeeper set out by wild hives, to catch their swarms and bring them home.</summary>
    [ProtoMember(2701)] public List<BlockPos> WildSkeps = new();
    /// <summary>A Hunter's Hut: the basket traps its hunter set out (0.208.0, ColonyManager.Trapping.cs).</summary>
    [ProtoMember(5100)] public List<BlockPos> Traps = new();
    /// <summary>A Graveyard: graves its undertaker has dug and not yet filled, with the blocks that came out of them.</summary>
    [ProtoMember(3300)] public List<OpenGrave> OpenGraves = new();
    /// <summary>A Charcoal Burner's Hut: its charcoal pits, burning or waiting for wood (ColonyManager.Charcoal.cs).</summary>
    [ProtoMember(3700)] public List<CharcoalPit> CharcoalPits = new();
    /// <summary>Auto hiring (ColonyManager.AutoTown.cs): false when this hut's places are filled by hand only.</summary>
    [ProtoMember(3701, IsRequired = true)] public bool TakesAutoHires = true;
    /// <summary>
    /// Keep spare fuel (0.202.0): a hut that burns fuel (Potter, Cook, Bakery, Smelter, Blacksmith) keeps one more full
    /// firing in its storage and asks again when it drops below that. On by default. The hut's Requests tab.
    /// </summary>
    [ProtoMember(4910, IsRequired = true)] public bool KeepSpareFuel = true;
    /// <summary>Fuel per cook (0.213.26): how many pieces of fuel this hut's worker puts on the fire in one go. 0 = the mod's own number.</summary>
    [ProtoMember(4912)] public int FuelPerUse;
    /// <summary>Fuel per cook (0.213.26): the one fuel this hut burns (firewood, peat, charcoal, coke, blackcoal, browncoal). Empty = the worker chooses.</summary>
    [ProtoMember(4913)] public string FuelKind = "";
    /// <summary>Hive type (0.213.32, Aaron): the hive an Apiary puts its bees in: "" any (by hut level, as before), "skep", "ceramic" or "langstroth" (From Golden Combs).</summary>
    [ProtoMember(4915)] public string HiveType = "";
    /// <summary>Forges and anvils the smith set down beside the hut block before the hut had its own (0.214.0): taken back once it does.</summary>
    [ProtoMember(4917)] public List<BlockPos> SetDownStations = new();
    /// <summary>What a Gatherer's Hut has found to gather (0.214.0, test 5 bug 11): kept over a restart, checked again before use.</summary>
    [ProtoMember(4918)] public List<BlockPos> GatherFound = new();
    /// <summary>Barrels the tanner soaks with beeswax (0.214.0, Langstroth parts): planks into hive sides, linen into waxed linen.</summary>
    [ProtoMember(4919)] public List<WaxSoak> WaxSoaks = new();
    /// <summary>The wood an Apiary's Langstroth hives are made of (0.214.0): picked once from the planks the colony has.</summary>
    [ProtoMember(4920)] public string HiveWood = "";
    /// <summary>Auto housing: false when this home's beds are given out by hand only.</summary>
    [ProtoMember(3702, IsRequired = true)] public bool TakesAutoResidents = true;
    /// <summary>A Composter's Hut: its compost heap, how much rot and dry grass is on it (ColonyManager.Composting.cs).</summary>
    [ProtoMember(3703)] public int CompostRot;
    [ProtoMember(3704)] public int CompostGrass;
    /// <summary>The in-game day the compost heap is ready to turn soil into compost.</summary>
    [ProtoMember(3705)] public double CompostReadyDay;
    /// <summary>A Residence with Garden markers (0.211.0, ColonyManager.Gardens.cs): what the family grows or keeps there (GardenUses), and a second use on a big plot.</summary>
    [ProtoMember(5200)] public string GardenUse = "";
    [ProtoMember(5201)] public string GardenUse2 = "";
    /// <summary>True once the family has set something up in the garden (the happy thought).</summary>
    [ProtoMember(5202)] public bool GardenReady;
    /// <summary>The in-game day the garden's herbs were last picked.</summary>
    [ProtoMember(5203)] public double GardenHerbDay;
    /// <summary>True when a player chose the garden: the family does not choose again.</summary>
    [ProtoMember(5204)] public bool GardenSetByPlayer;
    [ProtoMember(1)] public int BuildingId;
    /// <summary>Building type, also the blueprint folder name: "builder", "townhall", "warehouse".</summary>
    [ProtoMember(2)] public string Type = "";
    [ProtoMember(3)] public BlockPos HutPos = new BlockPos(0);
    [ProtoMember(4)] public int Level;
    /// <summary>Blueprint rotation in degrees (0, 90, 180, 270), from the direction the player faced when placing the hut.</summary>
    [ProtoMember(5)] public int Rotation;
    /// <summary>0 = no work order.</summary>
    [ProtoMember(6)] public int TargetLevel;
    /// <summary>Index of the next build step to check, so a builder does not rescan finished work.</summary>
    [ProtoMember(7)] public int Cursor;
    [ProtoMember(8)] public int BuilderCitizenId;
    /// <summary>How far, in blocks, the worker of a Forester's or Farmer's Hut goes out; 0 uses the config default.</summary>
    [ProtoMember(9)] public int WorkRadius;
    /// <summary>
    /// A Forester's Hut: how far its forester goes for trees now (0.215.0, test 6 step-in 2). Grows by itself, step by step
    /// up to ForesterMaxRadius, while no trees are in reach, also past a Work area set by hand. 0 = not grown.
    /// </summary>
    [ProtoMember(5300)] public int ForesterReach;
    /// <summary>A Forester's Hut, Replanting tab (0.215.0): tree kinds (wood names) NOT ticked under "Replant with". Empty = all ticked.</summary>
    [ProtoMember(5301)] public List<string> ReplantOff = new();
    /// <summary>A Forester's Hut, Replanting tab: tree kinds NOT ticked under "Plant more of". Empty = all ticked (Aaron 09:43).</summary>
    [ProtoMember(5302)] public List<string> PlantMoreOff = new();
    /// <summary>A Forester's Hut, Replanting tab: show every tree type the game has, not only seeds the colony has.</summary>
    [ProtoMember(5303)] public bool ReplantShowAll;
    /// <summary>
    /// Allowed to collect tab, "keep up to" (0.215.0, Aaron 10:18): the numbers a player set, by row key (0 = no limit).
    /// A key not here uses the default (ColonyManager.DefaultCollectLimit).
    /// </summary>
    [ProtoMember(5304)] public Dictionary<string, int> CollectLimits = new();
    /// <summary>0.215.0 (bug 8): where the Craftsman's knapping stone lies on the ground while a piece is knapped, or null.</summary>
    [ProtoMember(5305)] public BlockPos? KnapPos;
    /// <summary>A guard goes along with this hut's worker.</summary>
    [ProtoMember(10)] public bool Escort;
    /// <summary>A Farmer's Hut's farmer leaves berry bushes and fruit trees alone.</summary>
    [ProtoMember(11)] public bool NoBerries;
    /// <summary>Blocks the blueprint is raised (or lowered, below zero) from the hut, set with the Builder's Wand.</summary>
    [ProtoMember(12)] public int YOffset;
    /// <summary>Blocks the blueprint is shifted east (or west, below zero) from the hut.</summary>
    [ProtoMember(13)] public int XOffset;
    /// <summary>Blocks the blueprint is shifted south (or north, below zero) from the hut.</summary>
    [ProtoMember(14)] public int ZOffset;
    /// <summary>A Potter's Hut: how many of each kind of pottery to keep in stock, by kind (see ColonyManager.PotteryKind).</summary>
    [ProtoMember(15)] public Dictionary<string, int> PotteryKeep = new();
    /// <summary>An officer has set PotteryKeep; until then the config defaults apply.</summary>
    [ProtoMember(16)] public bool PotteryChosen;
    /// <summary>A Potter's Hut with its own list was given the prospecting pick mold once (0.212.8, ColonyManager.Prospecting.cs).</summary>
    [ProtoMember(7300)] public bool PickMoldOffered;
    /// <summary>The pit a potter dug for its pit kiln.</summary>
    [ProtoMember(17)] public BlockPos? KilnPos;
    /// <summary>More pit kilns the potter dug beside the first (see ColonyManager.KilnsAllowed).</summary>
    [ProtoMember(175)] public List<BlockPos> MoreKilns = new();
    /// <summary>Where a potter shapes clay.</summary>
    [ProtoMember(18)] public BlockPos? FormPos;
    /// <summary>A Tavern: the settlers who can be hired there today.</summary>
    [ProtoMember(19)] public List<RecruitOffer> Recruits = new();
    /// <summary>The in-game day the Tavern's recruits arrived; a new day brings new ones.</summary>
    [ProtoMember(20, IsRequired = true)] public int RecruitDay = -1;
    /// <summary>A Cook's Hut: how many of each cooked food to keep in stock, by the cooked food's code.</summary>
    [ProtoMember(21)] public Dictionary<string, int> KitchenKeep = new();
    /// <summary>An officer has set KitchenKeep; until then the config default applies to every food.</summary>
    [ProtoMember(22)] public bool KitchenChosen;
    /// <summary>The blueprint style the building is built in (see BlueprintStyles); empty in older saves means Testing.</summary>
    [ProtoMember(23)] public string Style = "";
    /// <summary>A name the players gave the building; empty uses the type's name.</summary>
    [ProtoMember(24)] public string CustomName = "";
    /// <summary>How soon couriers come to take things away from this hut, 1 to 10 (10 first); 0 means never.</summary>
    [ProtoMember(25, IsRequired = true)] public int PickupPriority = 5;
    /// <summary>An officer pressed Request pickup now: the next courier free takes everything in the hut's storage.</summary>
    [ProtoMember(26)] public bool PickupNow;
    /// <summary>A Guard Tower: what its guards do (see GuardTasks).</summary>
    [ProtoMember(27)] public int GuardTask;
    /// <summary>A Guard Tower: where its guards stand on the Guard task; null means at the tower.</summary>
    [ProtoMember(28)] public BlockPos? GuardSpot;
    /// <summary>A Guard Tower: guards on the Patrol task walk PatrolPoints instead of from hut to hut.</summary>
    [ProtoMember(29)] public bool PatrolManual;
    [ProtoMember(30)] public List<BlockPos> PatrolPoints = new();
    /// <summary>A Guard Tower: the player its guards follow on the Follow task.</summary>
    [ProtoMember(31)] public string FollowPlayerUid = "";
    [ProtoMember(32)] public bool FollowTight;
    /// <summary>A Guard Tower: badly hurt guards walk back to the tower until they have healed.</summary>
    [ProtoMember(33, IsRequired = true)] public bool Retreat = true;
    /// <summary>A Guard Tower: creatures (entity code paths) its guards leave alone; all others are fought.</summary>
    [ProtoMember(34)] public List<string> HostilesOff = new();
    /// <summary>Items couriers keep at least this many of in the hut's storage.</summary>
    [ProtoMember(35)] public List<MinStockEntry> MinStock = new();
    /// <summary>Counts per in-game day for the Statistics tab, for the last 100 days.</summary>
    [ProtoMember(36)] public List<StatEntry> Stats = new();
    /// <summary>All-time totals for the Statistics tab.</summary>
    [ProtoMember(37)] public Dictionary<string, int> StatTotals = new();
    /// <summary>A Miner's Hut: the ore its miner digs for (a deposit code such as "nativecopper"); empty means the best the prospectors found.</summary>
    [ProtoMember(38)] public string MineOre = "";
    // 39-43 held the Miner's Hut's trip to prospected ore before 0.62.0; it is in Trip now (see AfterLoad).
    [ProtoMember(39)] BlockPos? oldMineSite;
    [ProtoMember(40)] string oldMineSiteOre = "";
    [ProtoMember(41)] BlockPos? oldMineEntrance;
    [ProtoMember(42)] BlockPos? oldMineEnd;
    [ProtoMember(43)] BlockPos? oldMineTarget;
    /// <summary>A Quarry: the middle of its pit beside the hut, in the air just above the ground; the top layer of the pit is the ground under it.</summary>
    [ProtoMember(44)] public BlockPos? QuarryCenter;
    /// <summary>A Miner's Hut: the miner goes off to dig ore the colony's prospectors found before working its own shaft.</summary>
    [ProtoMember(45, IsRequired = true)] public bool MineProspected = true;
    /// <summary>A Miner's Hut: the middle of its shaft beside the hut, at the height a settler stands on the ground there.</summary>
    [ProtoMember(46)] public BlockPos? ShaftPos;
    /// <summary>Which of its type's variants the building is (a small or a medium house; see BlueprintLibrary.Variants); "" is the first.</summary>
    [ProtoMember(47)] public string Variant = "";
    /// <summary>A Miner's Hut: its miner's trip to ore the colony's prospectors found. (Prospectors on Mine ore keep their own, on CitizenRecord.)</summary>
    [ProtoMember(48)] public MineTrip Trip = new();
    /// <summary>A Miner's Hut: the sections its mineshaft has grown so far, in the order they were dug, after its entrance.</summary>
    [ProtoMember(49)] public List<MineSection> Sections = new();
    /// <summary>A Miner's Hut: where its mineshaft's entrance comes up beside the hut, at the height a settler stands on the ground there.</summary>
    [ProtoMember(50)] public BlockPos? MineshaftPos;
    /// <summary>A Miner's Hut: the level of the mineshaft (1 is the top stair loop) new sections go on first; 0 lets the miner pick.</summary>
    [ProtoMember(51)] public int MineLevel;
    /// <summary>A Miner's Hut: a level the miner puts back as it was before anything else; 0 when none was asked for.</summary>
    [ProtoMember(52)] public int RepairLevel;
    /// <summary>A Miner's Hut: how many levels deep the mineshaft goes at most; 0 goes as deep as the hut's level allows.</summary>
    [ProtoMember(53)] public int MaxMineLevels;
    /// <summary>A Miner's Hut: what the miner fills holes in the mineshaft floor with (see MineFillBlocks); "none" leaves them.</summary>
    [ProtoMember(54, IsRequired = true)] public string FillBlock = MineFillBlocks.Soil;
    /// <summary>A Miner's Hut: the guards (citizen ids) that patrol its mine, from Guard Towers set to Patrol mine.</summary>
    [ProtoMember(55)] public List<int> MineGuards = new();
    /// <summary>A Miner's Hut: the Mineshaft Entrance whose mine it works (its BuildingId); 0 works its own mine.</summary>
    [ProtoMember(56)] public int MineEntranceId;
    /// <summary>An officer pressed Remove hut: a builder takes the building down, then the hut block goes back to RemovedBy.</summary>
    [ProtoMember(57)] public bool Removing;
    /// <summary>The player who pressed Remove hut, who gets the hut block back.</summary>
    [ProtoMember(58)] public string RemovedBy = "";
    /// <summary>The turn and asset pack the mine's pieces use: the hut's when the mine was started, kept when the mine moves to another hut. -1 / empty use the building's own.</summary>
    [ProtoMember(59, IsRequired = true)] public int MineRotation = -1;
    [ProtoMember(62)] public string MineStyle = "";
    // 60 and 61 held the trip's entrances and the mines to fill in before 0.62.0.
    [ProtoMember(60)] List<BlockPos> oldSiteEntrances = new();
    [ProtoMember(61)] List<BlockPos> oldMineSeals = new();
    // 70-79 for the crafter huts (Smelter, Blacksmith, Sawmill, Primitive Craftsman and the ones to come).
    /// <summary>A crafter hut: how many of each thing to keep in stock, by key (see ColonyManager.Crafting.cs).</summary>
    [ProtoMember(70)] public Dictionary<string, int> CraftKeep = new();
    /// <summary>An officer has set CraftKeep; until then the config defaults apply.</summary>
    [ProtoMember(71)] public bool CraftChosen;
    // 110-119 for the Explorer's and Gatherer's huts.
    /// <summary>An Explorer's or Gatherer's Hut: the marker groups (ColonyManager.MarkerGroups) its worker does not put on the map.</summary>
    [ProtoMember(110)] public List<string> MarkersOff = new();
    /// <summary>An Explorer's Hut: the squares of land its explorer has looked over (ColonyManager.ExploreCell keys).</summary>
    [ProtoMember(111)] public List<long> Explored = new();
    /// <summary>When the explorer last started over, in total days, so it goes round again now and then.</summary>
    [ProtoMember(112)] public double ExploreStartedTotalDays;
    /// <summary>A Gatherer's Hut: whether its gatherer picks things, only looks around and marks the map, or both (GatherModes).</summary>
    [ProtoMember(113, IsRequired = true)] public string GatherMode = GatherModes.Both;
    /// <summary>An Explorer's Hut: whether its explorer walks the land or goes into caves (ExploreModes).</summary>
    [ProtoMember(115, IsRequired = true)] public string ExploreMode = ExploreModes.Land;
    /// <summary>An Explorer's Hut: cave mouths its explorer saw and has not been through yet.</summary>
    [ProtoMember(116)] public List<BlockPos> CaveSpots = new();
    /// <summary>An Explorer's Hut: cave mouths whose cave it has been all through.</summary>
    [ProtoMember(117)] public List<BlockPos> CavesDone = new();
    /// <summary>An Explorer's Hut: the parts of caves its explorer has seen (ColonyManager.CaveCell keys).</summary>
    [ProtoMember(118)] public List<long> CaveSeen = new();
    /// <summary>A Gatherer's Hut: the kinds of thing its gatherer goes for first (ColonyManager.GatherCategories); empty is the usual order.</summary>
    [ProtoMember(114)] public List<string> GatherOrder = new();
    /// <summary>A gathering hut: what its worker is set not to collect (ColonyManager.CollectKinds keys). Empty is everything.</summary>
    [ProtoMember(160)] public List<string> CollectOff = new();
    /// <summary>The things that start off (fruit trees, ColonyManager.OffByDefault) which an officer turned on.</summary>
    [ProtoMember(161)] public List<string> CollectOn = new();
    /// <summary>A hut's Crafting recipes tab: how many of each thing its worker keeps crafted, by item code (ColonyManager.HutRecipes.cs). Empty is nothing.</summary>
    [ProtoMember(170)] public Dictionary<string, int> RecipeKeep = new();
    /// <summary>
    /// A work station (ColonyManager.Stations.cs): the building whose zone it stands in, by BuildingId. 0 for an
    /// ordinary hut. A station has no blueprint or zone of its own; its worker uses the host's storage.
    /// </summary>
    [ProtoMember(300)] public int HostId;
    public bool IsStation => HostId != 0;

    public bool HasWorkOrder => TargetLevel > Level || ((Upkeep || Repairing) && Level > 0 && TargetLevel == Level);
    /// <summary>The work order is upkeep of the finished building: digging out ground that got in and filling gaps under it (ColonyManager.Foundations.cs).</summary>
    [ProtoMember(270)] public bool Upkeep;
    /// <summary>The work order is a repair players asked for: the building is put back as its blueprint has it (ColonyManager.Repair.cs).</summary>
    [ProtoMember(271)] public bool Repairing;
    /// <summary>
    /// Fill in later (0.205.0): the last build left out blocks the colony couldn't get yet (boards before a saw, things
    /// no hut makes). The Mayor sends a builder back to put them in once it can (ColonyManager.FillLater.cs).
    /// </summary>
    [ProtoMember(5050)] public bool LaterBlocks;

    /// <summary>A Miner's Hut working a Mineshaft Entrance's mine: that entrance. Not saved; see Colony.LinkMines.</summary>
    public Building? Entrance;
    /// <summary>A Mineshaft Entrance: the Miner's Huts that work its mine. Not saved; see Colony.LinkMines.</summary>
    public List<Building> LinkedHuts = new();
    /// <summary>Where this building's mine is kept: its Mineshaft Entrance's, or its own.</summary>
    public Building Mine => Entrance ?? this;
    public int MineTurn => MineRotation >= 0 ? MineRotation : Rotation;
    public string MinePack => MineStyle.Length > 0 ? MineStyle : Style;
    /// <summary>True when this building holds a mine made of pieces.</summary>
    public bool HasMine => MineshaftPos != null;

    /// <summary>Moves a Miner's Hut's trip from where saves before 0.62.0 kept it into Trip.</summary>
    [ProtoAfterDeserialization]
    void AfterLoad()
    {
        Trip ??= new MineTrip();
        if (oldMineSite != null || oldMineSeals.Count > 0 || oldSiteEntrances.Count > 0)
        {
            Trip.Site = oldMineSite;
            Trip.SiteOre = oldMineSiteOre;
            Trip.Entrance = oldMineEntrance;
            Trip.End = oldMineEnd;
            Trip.Target = oldMineTarget;
            Trip.Entrances.AddRange(oldSiteEntrances);
            Trip.Seals.AddRange(oldMineSeals);
        }
        oldMineSite = oldMineEntrance = oldMineEnd = oldMineTarget = null;
        oldMineSiteOre = "";
        oldSiteEntrances.Clear();
        oldMineSeals.Clear();
    }
}

/// <summary>
/// A miner's trip to ore the colony's prospectors found: the reading it works and the ore it digs there,
/// the staircase down to it, and the finished mines it still has to fill back in. A Miner's Hut keeps one
/// for its miner, and every prospector on Mine ore keeps its own.
/// </summary>
/// <summary>
/// One charcoal pit of a Charcoal Burner's Hut: the ground block at its top (Pos), whether it burns, and the blocks
/// dug out of it, top first, so they go back once the charcoal is taken out.
/// </summary>
/// <summary>A barrel the tanner filled for a beeswax soak (0.214.0): what comes out, how many and when.</summary>
[ProtoContract]
public class WaxSoak
{
    [ProtoMember(1)] public BlockPos Pos = new BlockPos(0);
    /// <summary>The code of what goes in with the beeswax (game:plank-oak), so a barrel emptied by hand is noticed.</summary>
    [ProtoMember(2)] public string Input = "";
    [ProtoMember(3)] public string Output = "";
    [ProtoMember(4)] public int Count;
    /// <summary>In-game hours when it is done.</summary>
    [ProtoMember(5)] public double ReadyHours;
    /// <summary>How many went in (0.214.2), so taking some out by hand gives less out. 0 in older saves: Count is used.</summary>
    [ProtoMember(6)] public int InputCount;
}

[ProtoContract]
public class CharcoalPit
{
    [ProtoMember(1)] public BlockPos Pos = new BlockPos(0);
    /// <summary>0 waiting for wood, 1 burning, 2 digging, 3 stacking firewood, 4 covering (0.214.0).</summary>
    [ProtoMember(2)] public int Stage;
    [ProtoMember(3)] public List<string> Dug = new();
    /// <summary>The block put over the pit to seal it (the top block that was dug out).</summary>
    [ProtoMember(4)] public string Cover = "";
    /// <summary>In-game hours when it was lit.</summary>
    [ProtoMember(5)] public double LitHours;
    /// <summary>
    /// 0.214.0 (pits sized to need): the box of firewood piles, Width x Width across and Depth deep, with Pos at the
    /// middle of its top layer. 0 for a pit from before (one block wide, Dug.Count deep).
    /// </summary>
    [ProtoMember(6)] public int Width;
    [ProtoMember(7)] public int Depth;
    /// <summary>How many blocks of the current step (digging, stacking, covering) are done.</summary>
    [ProtoMember(8)] public int Done;
    /// <summary>Where the game's charcoal pit block went (Pos, or lower down when the pit was made smaller).</summary>
    [ProtoMember(9)] public BlockPos? LitPos;
    /// <summary>In-game hours since it has waited for firewood while stacking, or 0.</summary>
    [ProtoMember(10)] public double WaitingSince;
    /// <summary>How many cells hold firewood (for the window and the log).</summary>
    [ProtoMember(11)] public int Piles;
}

/// <summary>A grave an undertaker dug at a grave plot: the plot's spot and the blocks taken out below it, top first.</summary>
[ProtoContract]
public class OpenGrave
{
    [ProtoMember(1)] public BlockPos Pos = new BlockPos(0);
    [ProtoMember(2)] public List<string> Dug = new();
}

[ProtoContract]
public class MineTrip
{
    /// <summary>The prospecting reading (OreSite position) being worked, and the ore dug there.</summary>
    [ProtoMember(1)] public BlockPos? Site;
    [ProtoMember(2)] public string SiteOre = "";
    /// <summary>Where the staircase starts at the surface (the spot to stand on).</summary>
    [ProtoMember(3)] public BlockPos? Entrance;
    /// <summary>The far end of the tunnel dug so far (the spot to stand on); new tunnels start from here.</summary>
    [ProtoMember(4)] public BlockPos? End;
    /// <summary>The ore block being tunnelled towards.</summary>
    [ProtoMember(5)] public BlockPos? Target;
    /// <summary>The surface entrances of the staircases dug at the site.</summary>
    [ProtoMember(6)] public List<BlockPos> Entrances = new();
    /// <summary>Entrances of finished mines still to be filled back in.</summary>
    [ProtoMember(7)] public List<BlockPos> Seals = new();
}

/// <summary>One section of a Miner's Hut's mineshaft: which piece (cross, tee, straight), turned how far, and where its bottom middle is.</summary>
[ProtoContract]
public class MineSection
{
    [ProtoMember(1)] public string Name = "";
    [ProtoMember(2)] public int Rotation;
    [ProtoMember(3)] public BlockPos Origin = new BlockPos(0);
}

/// <summary>What each of a Prospector's Hut's prospectors does (CitizenRecord.WorkRole).</summary>
public static class ProspectorRoles
{
    /// <summary>Walks the land taking readings with the prospecting pick.</summary>
    public const int Find = 0;
    /// <summary>Goes to the best readings with a pickaxe and digs the ore out, as a Miner's Hut's miner does.</summary>
    public const int Mine = 1;
}

/// <summary>What each of a Church's clergy is (CitizenRecord.WorkRole, job Priest).</summary>
public static class ChurchRoles
{
    public const int Priest = 0;
    /// <summary>One per colony, at a Church of level ChurchBishopLevel or more: stronger services.</summary>
    public const int Bishop = 1;
}

/// <summary>What a Guard Tower's guards do.</summary>
public static class GuardTasks
{
    /// <summary>Stand at the guard spot (or the tower) and fight what comes near.</summary>
    public const int Guard = 0;
    /// <summary>Walk from patrol point to patrol point, or from hut to hut, fighting on the way.</summary>
    public const int Patrol = 1;
    /// <summary>Follow a player as a bodyguard, even outside the colony.</summary>
    public const int Follow = 2;
    /// <summary>Go with the miner of the Miner's Hut that took them on its Guards tab (Guard Towers only, as in MineColonies).</summary>
    public const int PatrolMine = 3;
}

/// <summary>What a miner fills holes in its mineshaft floor with (Building.FillBlock), and the block placed for each.</summary>
/// <summary>What a Gatherer's Hut's gatherer does: picks and looks around, only looks around (marking the map), or only picks.</summary>
public static class ExploreModes
{
    public const string Land = "land";
    public const string Caves = "caves";
    public static readonly string[] All = { Land, Caves };
}

/// <summary>What a family does with its home's garden (0.211.0).</summary>
public static class GardenUses
{
    public const string Crops = "crops";
    public const string Berries = "berries";
    public const string Hens = "hens";
    public const string Wood = "wood";
    public const string Herbs = "herbs";
    public static readonly string[] All = { Crops, Berries, Hens, Wood, Herbs };
    /// <summary>Hens eat crops, so the two never share a garden (Aaron).</summary>
    public static bool Clash(string a, string b) => (a == Crops && b == Hens) || (a == Hens && b == Crops);
}

public static class GatherModes
{
    public const string Both = "both";
    public const string Look = "look";
    public const string Gather = "gather";
    /// <summary>Pans sand and gravel beside water with a wooden pan (ColonyManager.Panning.cs).</summary>
    public const string Pan = "pan";
    public static readonly string[] All = { Both, Look, Gather, Pan };
}

public static class MineFillBlocks
{
    public const string None = "none";
    public const string Soil = "soil";
    public const string Cobblestone = "cobblestone";
    public const string Gravel = "gravel";
    public static readonly string[] All = { Soil, Cobblestone, Gravel, None };

    /// <summary>The block code placed; null for None. Any rock will do when "any wood or stone" is on.</summary>
    public static string? BlockCode(string fill) => fill switch
    {
        Soil => "game:soil-medium-none",
        Cobblestone => "game:cobblestone-granite",
        Gravel => "game:gravel-granite",
        _ => null
    };
}

/// <summary>"Keep at least Count of this item here."</summary>
[ProtoContract]
public class MinStockEntry
{
    /// <summary>One of the item, serialized, so the window can show it and couriers can match it.</summary>
    [ProtoMember(1)] public byte[] Stack = System.Array.Empty<byte>();
    [ProtoMember(2)] public string Code = "";
    [ProtoMember(3)] public int Count;
}

/// <summary>How many times something happened at a building on one in-game day.</summary>
[ProtoContract]
public class StatEntry
{
    [ProtoMember(1)] public string Key = "";
    [ProtoMember(2)] public int Day;
    [ProtoMember(3)] public int Count;
}

/// <summary>What the bailiff does when a wanderer asks to join.</summary>
public static class BailiffWanderers
{
    /// <summary>Leaves it to the players, as without a bailiff.</summary>
    public const int Ask = 0;
    public const int Welcome = 1;
    /// <summary>Welcomes them while a bed is free, else turns them away.</summary>
    public const int IfBed = 2;
    public const int TurnAway = 3;
    public const int Last = TurnAway;
}

/// <summary>One day of the bailiff's ledger: rent collected and what they did.</summary>
[ProtoContract]
public class LedgerDay
{
    [ProtoMember(1)] public int Day;
    /// <summary>Taxes collected that day, in coins (rusty gears of rent before 0.136.0).</summary>
    [ProtoMember(2)] public int Rent;
    [ProtoMember(3)] public int Welcomed;
    [ProtoMember(4)] public int TurnedAway;
    [ProtoMember(5)] public int JobsGiven;
    /// <summary>How many settlers paid taxes (before 0.136.0, rent) that day.</summary>
    [ProtoMember(6)] public int Payers;
    /// <summary>Workers lent to another hut that day because they could not work at their own.</summary>
    [ProtoMember(7)] public int Lent;
    /// <summary>Coins paid out in wages that day, and how many settlers went without their full wage.</summary>
    [ProtoMember(8)] public int Wages;
    [ProtoMember(9)] public int Unpaid;
}

/// <summary>One day of the church's ledger: tithes in, and what the church spent on charity (in coins).</summary>
[ProtoContract]
public class ChurchDay
{
    [ProtoMember(1)] public int Day;
    [ProtoMember(2)] public int Tithes;
    /// <summary>Coins spent on food for the hungry, and how many meals that bought.</summary>
    [ProtoMember(3)] public int FoodCoins;
    [ProtoMember(4)] public int Meals;
    /// <summary>Coins spent on bandages for the Healer's Station, and how many.</summary>
    [ProtoMember(5)] public int BandageCoins;
    [ProtoMember(6)] public int Bandages;
    /// <summary>Coins spent caring for orphans and on the poorhouse beds.</summary>
    [ProtoMember(7)] public int CareCoins;
    /// <summary>Settlers at that day's service, and funerals held.</summary>
    [ProtoMember(8)] public int Attended;
    [ProtoMember(9)] public int Funerals;
    /// <summary>Chronicle books written.</summary>
    [ProtoMember(10)] public int Books;
}

/// <summary>One line of the Town Hall's event log: a lang key and its arguments, filled in by the reader's own language.</summary>
[ProtoContract]
public class ColonyEvent
{
    [ProtoMember(1)] public double TotalDays;
    [ProtoMember(2)] public string Key = "";
    /// <summary>An argument starting with "@" is itself a lang key, such as "@building-farmer".</summary>
    [ProtoMember(3)] public List<string> Args = new();
}

/// <summary>A trader's old house for a builder to take down: everything in the box but natural ground and plants.</summary>
[ProtoContract]
public class TeardownOrder
{
    [ProtoMember(1)] public int Id;
    /// <summary>The trader's name, for "Take down Hilda's old house".</summary>
    [ProtoMember(2)] public string Owner = "";
    [ProtoMember(3)] public int X1;
    [ProtoMember(4)] public int Y1;
    [ProtoMember(5)] public int Z1;
    [ProtoMember(6)] public int X2;
    [ProtoMember(7)] public int Y2;
    [ProtoMember(8)] public int Z2;
    [ProtoMember(9)] public int BuilderCitizenId;
    /// <summary>Blocks there were to take down when the order was made, for the progress bar.</summary>
    [ProtoMember(10)] public int Total;
    [ProtoMember(11)] public int Done;

    public Cuboidi Area => new(X1, Y1, Z1, X2, Y2, Z2);
    public BlockPos Center => new((X1 + X2) / 2, Y1, (Z1 + Z2) / 2);
}

/// <summary>Someone at the Tavern who joins the colony for a price in rusty gears.</summary>
[ProtoContract]
public class RecruitOffer
{
    [ProtoMember(1)] public string Name = "";
    [ProtoMember(2)] public string Sex = "male";
    [ProtoMember(3)] public int Cost;
    /// <summary>The skills they would bring, rolled when the offer is made and shown before hiring.</summary>
    [ProtoMember(4)] public Dictionary<string, int> SkillXp = new();
    /// <summary>Their traits, rolled with the offer; the price follows the trait score.</summary>
    [ProtoMember(5)] public List<TraitRecord> Traits = new();
    /// <summary>Their passions (skill code to 1 or 2 flames), shown before hiring.</summary>
    [ProtoMember(6)] public Dictionary<string, int> Passions = new();
}

/// <summary>A thought that lasts a while and adds to a settler's mood (ColonyManager.Happiness.cs).</summary>
[ProtoContract]
public class ThoughtRecord
{
    /// <summary>The thought's code: "meal", "knockedout", "death", "passion" and so on.</summary>
    [ProtoMember(1)] public string Code = "";
    /// <summary>Mood points it adds (negative to take away).</summary>
    [ProtoMember(2)] public int Mood;
    [ProtoMember(3)] public double UntilTotalDays;
}

/// <summary>One trait of a settler: which, and how far it has grown (0 to TraitLevelMax).</summary>
[ProtoContract]
public class TraitRecord
{
    [ProtoMember(1)] public string Code = "";
    [ProtoMember(2)] public int Level;
    /// <summary>Trait XP towards the next level; level L to L+1 costs (L+1) x TraitXpPerLevel.</summary>
    [ProtoMember(3)] public int Xp;
}

/// <summary>
/// A field marked out by a Field marker (a scarecrow): the square of ground around it that farmers
/// till, sow and harvest.
/// </summary>
[ProtoContract]
public class FieldRecord
{
    [ProtoMember(1)] public BlockPos Pos = new BlockPos(0);
    /// <summary>Seed code to sow here, e.g. "game:seeds-carrot"; empty means any seed the farmer has.</summary>
    [ProtoMember(2)] public string Seed = "";
    /// <summary>The farmer looking after this field, 0 if none yet.</summary>
    [ProtoMember(3)] public int FarmerCitizenId;
}

/// <summary>
/// One reading a prospector took with the game's prospecting pick (density mode): the spot, and how much
/// of each ore lies in the ground around it, exactly as the pick would tell a player.
/// </summary>
[ProtoContract]
public class OreSite
{
    /// <summary>The ground surface where the reading was taken.</summary>
    [ProtoMember(1)] public BlockPos Pos = new BlockPos(0);
    [ProtoMember(2)] public double TotalDays;
    [ProtoMember(3)] public List<OreFind> Ores = new();
    /// <summary>Ores a miner has dug out here, or found none of close enough to reach.</summary>
    [ProtoMember(4)] public List<string> MinedOut = new();
    /// <summary>The ore whose bits a gatherer found here ("nativecopper"), so miners dig for it whatever the reading says.</summary>
    [ProtoMember(5)] public string HintOre = "";
    /// <summary>A gatherer's find that a miner went to before any prospector read it: it holds no reading.</summary>
    public bool Unread => Ores.Count == 0 && HintOre.Length > 0;
}

public static class NestStates
{
    public const int Found = 0;
    /// <summary>A party is out to clear it.</summary>
    public const int Out = 1;
    public const int Cleared = 2;
    /// <summary>The party failed; it goes again after RetryTotalDays, once healed.</summary>
    public const int Failed = 3;
}

/// <summary>A place with locust nests the cave explorer found (ColonyManager.Nests.cs).</summary>
[ProtoContract]
public class NestSite
{
    [ProtoMember(1)] public int SiteId;
    [ProtoMember(2)] public BlockPos Pos = new BlockPos(0);
    /// <summary>The most nests seen there at once.</summary>
    [ProtoMember(3)] public int Nests;
    [ProtoMember(4)] public int State;
    /// <summary>CitizenIds of the guards sent.</summary>
    [ProtoMember(5)] public List<int> Party = new();
    [ProtoMember(6)] public double FoundTotalDays;
    [ProtoMember(7)] public double SentTotalDays;
    [ProtoMember(8)] public double RetryTotalDays;
    [ProtoMember(9)] public double ClearedTotalDays;
    [ProtoMember(10)] public int Tries;
    [ProtoMember(11)] public int Broken;
}

/// <summary>A spot where ore bits lay on the ground ("nativecopper"), so a deposit is likely right below.</summary>
[ProtoContract]
public class OreHint
{
    [ProtoMember(1)] public BlockPos Pos = new BlockPos(0);
    [ProtoMember(2)] public string Ore = "";
    [ProtoMember(3)] public double TotalDays;
}

/// <summary>One ore in a reading: the deposit code, the pick's density factor (0 to 1) and parts per thousand.</summary>
[ProtoContract]
public class OreFind
{
    [ProtoMember(1)] public string Code = "";
    [ProtoMember(2)] public double Factor;
    [ProtoMember(3)] public double Ppt;
}

/// <summary>
/// What is saved about one quest for a player or a colony: whether it was accepted and when it was
/// claimed. Everything else (locked, counting, complete) is worked out from the world each time.
/// </summary>
[ProtoContract]
public class OpenRequest
{
    /// <summary>The quest of the Requests chapter that is open.</summary>
    [ProtoMember(1)] public string Code = "";
    [ProtoMember(2)] public double PostedTotalDays;
    /// <summary>The settler who asked.</summary>
    [ProtoMember(3)] public int CitizenId;
    /// <summary>Where each counted task stood when the request was posted ("#index"), or when a player first saw it for kills ("uid#index").</summary>
    [ProtoMember(4)] public Dictionary<string, int> Baseline = new();
}

/// <summary>Where a quest stands: accepted, claimed, and how often.</summary>
[ProtoContract]
public class QuestRecord
{
    [ProtoMember(1)] public bool Accepted;
    [ProtoMember(2)] public double AcceptedTotalDays;
    [ProtoMember(3)] public bool Claimed;
    [ProtoMember(4)] public double ClaimedTotalDays;
    /// <summary>The player was told the quest is ready to claim, so they are not told again.</summary>
    [ProtoMember(5)] public bool Notified;
    /// <summary>The player marked the quest's unchecked tasks as done.</summary>
    [ProtoMember(6)] public bool Checked;
    /// <summary>How many times the quest was claimed (more than once only for a quest that repeats).</summary>
    [ProtoMember(7)] public int Times;
    /// <summary>Every task was done once (0.209.0), so the quest stays ready to claim even if the items are gone again.</summary>
    [ProtoMember(8)] public bool Done;
}

/// <summary>One player's own quests (the base game groups and the Story prologue), saved on the world under the player's uid.</summary>
[ProtoContract]
public class PlayerQuests
{
    [ProtoMember(1)] public Dictionary<string, QuestRecord> Quests = new();
    /// <summary>Quest codes the player chose to track in the quest book.</summary>
    [ProtoMember(2)] public List<string> Tracked = new();
    /// <summary>Running counts for kill tasks, keyed by the task's tag list.</summary>
    [ProtoMember(3)] public Dictionary<string, int> Counters = new();
}

/// <summary>
/// A map marker the colony's settlers put down: what was found (Kind, see ColonyManager.MarkerKinds) and where.
/// Every member sees it on the "Colony markers" layer of their world map.
/// </summary>
[ProtoContract]
public class ColonyMarker
{
    [ProtoMember(1)] public int MarkerId;
    [ProtoMember(2)] public string Kind = "";
    [ProtoMember(3)] public double X;
    [ProtoMember(4)] public double Y;
    [ProtoMember(5)] public double Z;
    [ProtoMember(6)] public string Title = "";
    /// <summary>The hut whose worker put it down; 0 for markers of the colony itself (a settler's grave).</summary>
    [ProtoMember(7)] public int BuildingId;
    [ProtoMember(9)] public double TotalDays;
    /// <summary>For a grave: the settler who fell there, so only their latest spot is kept.</summary>
    [ProtoMember(10)] public int CitizenId;
    /// <summary>The waypoint icon of what it marks (Map.MarkerSubjects), or "" for its kind's icon.</summary>
    [ProtoMember(11)] public string Icon = "";
}

/// <summary>Where a player took a colony marker off the map, and what it marked.</summary>
[ProtoContract]
public class RemovedMarker
{
    [ProtoMember(1)] public string Kind = "";
    [ProtoMember(2)] public string Icon = "";
    [ProtoMember(3)] public double X;
    [ProtoMember(4)] public double Z;
}

/// <summary>
/// A recipe a player taught a kind of hut on its Crafting recipes tab (ColonyManager.CustomRecipes.cs): what goes in,
/// what comes out. Every hut of that kind in the colony knows it.
/// </summary>
[ProtoContract]
public class CustomRecipe
{
    [ProtoMember(1)] public int Id;
    [ProtoMember(2)] public string HutType = "";
    [ProtoMember(3)] public List<CustomRecipePart> Inputs = new();
    [ProtoMember(4)] public CustomRecipePart Output = new();
    /// <summary>Any type of the inputs will do (any wood for oak planks), not just the one taught.</summary>
    [ProtoMember(5)] public bool AnyType;
    [ProtoMember(6)] public string TaughtBy = "";
}

[ProtoContract]
public class CustomRecipePart
{
    /// <summary>The item or block code, such as game:stick.</summary>
    [ProtoMember(1)] public string Code = "";
    [ProtoMember(2)] public bool IsBlock;
    [ProtoMember(3, IsRequired = true)] public int Quantity = 1;
    /// <summary>A tool (it has durability): it wears down instead of being used up.</summary>
    [ProtoMember(4)] public bool Tool;
}

/// <summary>One research node started at an Archive (ColonyManager.Research.cs).</summary>
[ProtoContract]
public class ResearchProgress
{
    [ProtoMember(1)] public string Code = "";
    /// <summary>The Archive it runs at.</summary>
    [ProtoMember(2)] public int ArchiveId;
    [ProtoMember(3)] public double Points;
    /// <summary>True once its items were taken from the Archive's storage.</summary>
    [ProtoMember(4)] public bool Paid;
    /// <summary>False while paused: it keeps its points and items but takes no slot.</summary>
    [ProtoMember(5, IsRequired = true)] public bool Running = true;
}

/// <summary>A field trip: an explorer goes to a landmark marker, studies it and brings home Field notes (0.180.0).</summary>
[ProtoContract]
public class FieldTrip
{
    [ProtoMember(1)] public int TripId;
    /// <summary>The marker's kind: landmark-ruins, landmark-translocator, landmark-mountain or story-any.</summary>
    [ProtoMember(2)] public string Kind = "";
    [ProtoMember(3)] public double X;
    [ProtoMember(4)] public double Y;
    [ProtoMember(5)] public double Z;
    [ProtoMember(6)] public string Title = "";
    [ProtoMember(7)] public int Points;
    [ProtoMember(8)] public int Tokens;
    /// <summary>The explorer on the trip, 0 while nobody has taken it.</summary>
    [ProtoMember(9)] public int CitizenId;
    /// <summary>Pieces of study done at the spot.</summary>
    [ProtoMember(10)] public int Works;
}

[ProtoContract]
public class Colony
{
    public const int CurrentSchemaVersion = 1;

    [ProtoMember(1, IsRequired = true)] public int SchemaVersion = CurrentSchemaVersion;
    [ProtoMember(2)] public string ColonyId = "";
    [ProtoMember(3)] public string Name = "";
    [ProtoMember(4)] public BlockPos TownHallPos = new BlockPos(0);
    [ProtoMember(5, IsRequired = true)] public int Level = 1;
    [ProtoMember(6)] public int ClaimRadius;
    [ProtoMember(7)] public List<ColonyMember> Members = new();
    [ProtoMember(8)] public List<CitizenRecord> Citizens = new();
    [ProtoMember(9, IsRequired = true)] public int NextCitizenId = 1;
    [ProtoMember(10)] public double FoundedTotalDays;
    // 11 to 13 held the old supply camp's daily deliveries (up to 0.31). The camp no longer belongs to a
    // colony; the numbers stay taken so old saves still load.

    /// <summary>Position of the colony's warehouse marker; chests around it form the warehouse.</summary>
    [ProtoMember(14)] public BlockPos? WarehousePos;
    /// <summary>Drop-off markers: couriers empty the chests touching them into the warehouse.</summary>
    [ProtoMember(15)] public List<BlockPos> DropOffs = new();
    [ProtoMember(16)] public List<DeliveryRequest> Requests = new();
    [ProtoMember(17, IsRequired = true)] public int NextRequestId = 1;
    [ProtoMember(18)] public List<Building> Buildings = new();
    [ProtoMember(19, IsRequired = true)] public int NextBuildingId = 1;
    /// <summary>Builders may use any wood or stone type in place of the one a blueprint asks for.</summary>
    [ProtoMember(20, IsRequired = true)] public bool AnyWoodOrStone = true;
    /// <summary>Fields marked out with Field markers, for farmers.</summary>
    [ProtoMember(21)] public List<FieldRecord> Fields = new();
    /// <summary>The owner's Permadeath switch; null until changed, so the server config decides.</summary>
    [ProtoMember(22)] public bool? Permadeath;
    /// <summary>When the next wanderer may come asking to join; 0 until first worked out.</summary>
    [ProtoMember(23)] public double NextWandererTotalDays;
    /// <summary>The Town Hall's event log, oldest first, the newest ColonyManager.MaxEvents kept.</summary>
    [ProtoMember(24)] public List<ColonyEvent> Events = new();
    /// <summary>The colony banner set on the Town Hall's Banners tab (one banner, serialized), or null.</summary>
    [ProtoMember(25)] public byte[]? BannerStack;
    /// <summary>Puts the colony banner on each building as soon as a builder finishes it.</summary>
    [ProtoMember(26)] public bool BannerOnNew;
    /// <summary>The last in-game day couples and births were looked at.</summary>
    [ProtoMember(27, IsRequired = true)] public int LastFamilyDay = -1;
    /// <summary>Readings the colony's prospectors took with the game's prospecting pick, oldest first.</summary>
    [ProtoMember(28)] public List<OreSite> OreSites = new();
    /// <summary>The last in-game day traits earned their daily XP; -1 until the first tick.</summary>
    [ProtoMember(35, IsRequired = true)] public int LastTraitDay = -1; // 29 to 34 are left to the quests branch
    /// <summary>The last in-game day skills decayed. 50-59 are skills and happiness.</summary>
    [ProtoMember(50, IsRequired = true)] public int LastSkillDay = -1;
    /// <summary>When moods last moved (total hours); 0 until the first happiness tick.</summary>
    [ProtoMember(51)] public double LastMoodTotalHours;
    /// <summary>The colony's quests (the Story and The Colony groups), by quest code: accepted and claimed ones only.</summary>
    [ProtoMember(29)] public Dictionary<string, QuestRecord> Quests = new();
    /// <summary>Map markers the colony's settlers put down (ColonyManager.Markers.cs).</summary>
    [ProtoMember(70)] public List<ColonyMarker> Markers = new();
    [ProtoMember(71, IsRequired = true)] public int NextMarkerId = 1;
    /// <summary>Spots a player took a marker off the map at, so settlers do not mark them again.</summary>
    [ProtoMember(72)] public List<RemovedMarker> RemovedMarkers = new();
    /// <summary>Colony militia: settlers with a weapon fight a creature that hurts them. Null until changed, so the server config decides.</summary>
    [ProtoMember(80)] public bool? SelfDefence;
    /// <summary>Colony militia: settlers with a weapon come to help a nearby settler who is attacked. Null until changed, so the server config decides.</summary>
    [ProtoMember(81)] public bool? SupportAllies;
    /// <summary>Colony militia (0.214.0): armed settlers gather at the Town Hall and fight raiders. Null until changed, so the server config decides.</summary>
    [ProtoMember(82)] public bool? MilitiaFightsRaids;
    /// <summary>Torches players put up on the colony's land outside any building (0.214.0, test 5 bug 12), looked after like the rest.</summary>
    [ProtoMember(83)] public List<BlockPos> HandTorches = new();
    /// <summary>Raids (Town Hall Settings tab): 0 on, 1 off, 2 only when an officer presses Start raid.</summary>
    [ProtoMember(3200)] public int RaidMode;
    /// <summary>Raid size: 0 smaller, 1 normal, 2 bigger.</summary>
    [ProtoMember(3201, IsRequired = true)] public int RaidSize = 1;
    /// <summary>The in-game day the next raid is due (0 until the colony first qualifies), and of the last raid.</summary>
    [ProtoMember(3202)] public double NextRaidDay;
    [ProtoMember(3203)] public double LastRaidDay;
    /// <summary>Raids fought off, and raids in all; later raids grow a little.</summary>
    [ProtoMember(3204)] public int RaidsWon;
    [ProtoMember(3205)] public int RaidsTotal;
    /// <summary>Monster races (0.187.0) switched off on the Town Hall Settings tab, by faction code; all are on by default (Aaron).</summary>
    [ProtoMember(3206)] public List<string> RaidRacesOff = new();
    /// <summary>Mines whose Miner's Hut or Mineshaft Entrance was removed. Their blocks stay; the next Miner's Hut or entrance near one takes it on.</summary>
    [ProtoMember(90)] public List<Building> DerelictMines = new();
    /// <summary>Where the gatherer picked up ore bits: likely a deposit below, for the prospectors to check.</summary>
    [ProtoMember(91)] public List<OreHint> OreHints = new();
    /// <summary>Locust nests the cave explorer found, and the parties sent to clear them (ColonyManager.Nests.cs).</summary>
    [ProtoMember(6200)] public List<NestSite> NestSites = new();
    [ProtoMember(6201)] public int NextNestSiteId;
    /// <summary>The Bailiff tab (ColonyManager.Bailiff.cs): what the bailiff does with wanderers (BailiffWanderers), whether
    /// they give jobless settlers work, and whether they collect rent. 110-119 are the bailiff's.</summary>
    [ProtoMember(110, IsRequired = true)] public int WandererRule = BailiffWanderers.IfBed;
    [ProtoMember(111, IsRequired = true)] public bool BailiffGivesJobs = true;
    [ProtoMember(112, IsRequired = true)] public bool BailiffCollectsRent = true;
    /// <summary>The bailiff's ledger, one line per in-game day, oldest first; the newest ColonyManager.LedgerDays kept.</summary>
    [ProtoMember(113)] public List<LedgerDay> Ledger = new();
    /// <summary>The last in-game day rent was collected; -1 until the first.</summary>
    [ProtoMember(114, IsRequired = true)] public int LastRentDay = -1;
    /// <summary>Rusty gears from the old daily rent that found no room; no longer added to (taxes are coins now).</summary>
    [ProtoMember(115)] public int RentOwed;
    /// <summary>The bailiff lends workers who can't work at their own hut to another one for a while.</summary>
    [ProtoMember(116, IsRequired = true)] public bool BailiffLendsWorkers = true;
    /// <summary>The economy (ColonyManager.Economy.cs): whether the bailiff pays wages, the tax on settlers' purses, and the last month paid.
    /// BailiffCollectsRent is the "Collect taxes" switch.</summary>
    [ProtoMember(117, IsRequired = true)] public bool BailiffPaysWages = true;
    [ProtoMember(118, IsRequired = true)] public int TaxPercent = 10;
    [ProtoMember(119, IsRequired = true)] public int LastPayMonth = -1;
    /// <summary>The colony's own coin, picked on the Bailiff tab (a Coinage coin a player designed), as stack bytes; null for the Royal Mint's copper coins.</summary>
    [ProtoMember(120)] public byte[]? Currency;
    // 3500-3519: spending (ColonyManager.Market.cs).
    /// <summary>Gears still to be given to the treasury when the economy starts (config StartingGears); -1 until it starts.</summary>
    // Town Hall features (0.185.0, ColonyManager.AutoTown.cs and ColonyManager.Ranks.cs)
    /// <summary>Jobless settlers take open places in huts by themselves each morning.</summary>
    [ProtoMember(3711)] public bool AutoHiring;
    /// <summary>Settlers with no home move into homes with free beds by themselves.</summary>
    [ProtoMember(3712)] public bool AutoHousing;
    // 5310-5319: starting food (0.215.0, ColonyManager.StartingFood.cs).
    /// <summary>The Town Hall switch for starting food: on for new colonies, off for colonies founded before 0.215.0.</summary>
    [ProtoMember(5310)] public bool StartingFood;
    /// <summary>The starting food has been put in the Town Hall (once per colony).</summary>
    [ProtoMember(5311)] public bool StartingFoodGiven;
    /// <summary>0.215.0 (bug 8): the Town Hall's Fast crafting switch. Off: settlers smith, knap, shape clay and mend
    /// tools strike by strike on the real anvil, knapping stone and clay, as a player does. On: the older quick way.</summary>
    [ProtoMember(5312)] public bool FastCrafting;
    // 4500-4509: test settings (0.196.0, ColonyManager.TestSafety.cs).
    /// <summary>Settlers take no damage, so none can die.</summary>
    [ProtoMember(4500)] public bool SettlersUnhurt;
    /// <summary>No hostile creatures spawn anywhere, and no raids come.</summary>
    [ProtoMember(4501)] public bool NoEnemies;
    /// <summary>Saves a colony report every Config.TimedReportMinutes (0.204.0, ColonyReport.cs), for Odin or a bug report.</summary>
    [ProtoMember(4502)] public bool AutoReport;
    // 4800-4819: the Mayor (0.199.0, ColonyManager.Mayor.cs).
    /// <summary>What the Mayor does about buildings: MayorModes.Off, Ask (asks first) or OnOwn.</summary>
    [ProtoMember(4800, IsRequired = true)] public int MayorMode = MayorModes.Ask;
    /// <summary>The Mayor's build order, hut types first to last; empty means config MayorBuildOrder.</summary>
    [ProtoMember(4801)] public List<string> MayorOrder = new();
    /// <summary>Hut types unticked on the Mayor tab: the Mayor never builds them from the build order.</summary>
    [ProtoMember(4802)] public List<string> MayorSkip = new();
    /// <summary>Test switch: the Mayor puts huts down without a hut block from storage.</summary>
    [ProtoMember(4803)] public bool MayorFreeHuts;
    /// <summary>What the Mayor wants to do next and is waiting for a yes on (Ask first), or null.</summary>
    [ProtoMember(4804)] public MayorPlan? MayorPlan;
    /// <summary>When (total hours) the Mayor last looked at the colony.</summary>
    [ProtoMember(4805)] public double MayorLastLookHours;
    /// <summary>Since when (total hours) each delivery request has been short, by request id.</summary>
    [ProtoMember(4806)] public Dictionary<int, double> MayorShortSince = new();
    /// <summary>Spots turned down with Other spot or Skip, as "type|x|z", so the Mayor does not ask about them again.</summary>
    [ProtoMember(4807)] public List<string> MayorRefused = new();
    /// <summary>
    /// A Mayor who also works a job (0.209.0, Aaron): in a colony of MayorWorksUpToSettlers or fewer the Mayor keeps
    /// planning but is free to be hired into a hut. The citizen id, or 0.
    /// </summary>
    [ProtoMember(4812)] public int WorkingMayorId;
    /// <summary>The game day the Mayor last moved a worker into a hut that held the colony up (0.214.0).</summary>
    [ProtoMember(4813)] public int MayorLastMoveDay;
    /// <summary>The game day the Mayor last laid (or looked to lay) a new field (0.214.0).</summary>
    [ProtoMember(4814)] public int MayorLastFieldDay;
    /// <summary>Hut types skipped with Skip this one, until the next day (type|day).</summary>
    [ProtoMember(4808)] public List<string> MayorSkipToday = new();
    /// <summary>Why the Mayor did nothing at the last look (a lang key and its args), shown on the Mayor tab.</summary>
    /// <summary>The tools of the colony's starting kit already handed out ("axe", "shovel", "hoe", "knife"), ColonyManager.Tools.cs (0.201.0).</summary>
    [ProtoMember(4900)] public List<string> StarterToolsGiven = new();
    /// <summary>Game days the Bailiff leaves a worker who waits for a delivery at their hut (0 = config BailiffWaitDays). Bailiff tab.</summary>
    [ProtoMember(4811)] public int BailiffWaitDays;
    [ProtoMember(4809)] public string MayorIdle = "";
    [ProtoMember(4810)] public List<string> MayorIdleArgs = new();
    [ProtoMember(3713, IsRequired = true)] public int LastAutoHireDay = -1;
    [ProtoMember(3714)] public List<ColonyRank> Ranks = new();
    [ProtoMember(3715, IsRequired = true)] public int NextRankId = 1;
    [ProtoMember(3716)] public List<PermissionLogEntry> PermissionLog = new();
    /// <summary>A short note on screen when a player walks into or out of the colony's land.</summary>
    [ProtoMember(3717, IsRequired = true)] public bool EnterMessages = true;
    /// <summary>The owner's own welcome and goodbye text; empty for the usual "You enter ..." / "You leave ...".</summary>
    [ProtoMember(3718)] public string EnterText = "";
    [ProtoMember(3719)] public string LeaveText = "";
    /// <summary>Members get a chat line when a player who is not a member walks in.</summary>
    [ProtoMember(3720)] public bool TellOutsiders;
    /// <summary>The settler requests open in the quest book now (ColonyManager.Requests.cs).</summary>
    [ProtoMember(3760)] public List<OpenRequest> QuestRequests = new();
    [ProtoMember(3761)] public double LastRequestTotalDays;
    /// <summary>Winter (0.190.0): settlers get ready in autumn by themselves (Town Hall Settings); the frost day the last warning was for, and which (1 = 30 days, 2 = 10 days).</summary>
    [ProtoMember(4200, IsRequired = true)] public bool WinterPrep = true;
    [ProtoMember(4201)] public int WinterWarnedFor;
    [ProtoMember(4202)] public int WinterWarnStage;
    [ProtoMember(3500, IsRequired = true)] public int StartingGearsLeft = -1;
    /// <summary>The Market's prices by kind ("meal", "clothing"), set on its For sale tab; kinds not here use config MarketPrices.</summary>
    [ProtoMember(3501)] public Dictionary<string, int> MarketPrices = new();
    /// <summary>Kinds the Market does not sell, turned off on its For sale tab.</summary>
    [ProtoMember(3502)] public List<string> MarketOff = new();
    // 300-319: the church (ColonyManager.Church.cs).
    /// <summary>The share of every wage settlers give the church, in percent (0, 5 or 10).</summary>
    [ProtoMember(300, IsRequired = true)] public int TithePercent = 10;
    /// <summary>The church's ledger, one line per in-game day, oldest first; the newest ColonyManager.ChurchLedgerDays kept.</summary>
    [ProtoMember(301)] public List<ChurchDay> ChurchLedger = new();
    /// <summary>The last service day whose service was settled (mood, faith, learning); -1 until the first.</summary>
    [ProtoMember(302, IsRequired = true)] public int LastServiceDay = -1;
    /// <summary>When the priest last wrote the colony's events into a chronicle (total days); events after it go in the next book.</summary>
    [ProtoMember(303)] public double LastChronicleTotalDays;
    /// <summary>When the church last paid for the poorhouse and the orphans (in-game day); -1 until the first.</summary>
    [ProtoMember(304, IsRequired = true)] public int LastAlmsDay = -1;
    // 320-329: recipes players taught the huts (ColonyManager.CustomRecipes.cs).
    [ProtoMember(320)] public List<CustomRecipe> CustomRecipes = new();
    [ProtoMember(321, IsRequired = true)] public int NextCustomRecipeId = 1;
    // 400-409: research (ColonyManager.Research.cs).
    /// <summary>The research nodes the colony has finished, by code (config/research.json).</summary>
    [ProtoMember(400)] public List<string> ResearchDone = new();
    /// <summary>Research started at an Archive: running, or paused with its progress kept.</summary>
    [ProtoMember(401)] public List<ResearchProgress> Research = new();
    /// <summary>Knowledge Tokens: a second research currency for high-tier nodes.</summary>
    [ProtoMember(402)] public int KnowledgeTokens;
    /// <summary>Research Points from hand-ins waiting for the next research that runs (0.180.0).</summary>
    [ProtoMember(403)] public double StoredResearchPoints;
    /// <summary>The in-game day of the last hand-in, and the points hand-ins gave that day (capped by HandInPointsPerDay).</summary>
    [ProtoMember(404)] public int HandInDay;
    [ProtoMember(405)] public int HandInPointsToday;
    /// <summary>Field trips the Archive offers explorers (ColonyManager.FieldTrips.cs).</summary>
    [ProtoMember(406)] public List<FieldTrip> FieldTrips = new();
    /// <summary>Spots already studied on a field trip, as "x,z" rounded to the marker, so each counts once.</summary>
    [ProtoMember(407)] public List<string> FieldTripsDone = new();
    [ProtoMember(408, IsRequired = true)] public int NextFieldTripId = 1;
    /// <summary>Houses of traders who joined the colony, for a builder to take down (ColonyManager.Traders.cs).</summary>
    [ProtoMember(240)] public List<TeardownOrder> Teardowns = new();
    [ProtoMember(241, IsRequired = true)] public int NextTeardownId = 1;
    /// <summary>The order builders take work orders and trader houses in ("b:12", "t:3"), set on the Priorities tab; new ones come after.</summary>
    [ProtoMember(242)] public List<string> OrderQueue = new();

    [ProtoAfterDeserialization]
    void AfterLoad() => LinkMines();

    /// <summary>Joins each Miner's Hut to its Mineshaft Entrance (Building.Entrance and LinkedHuts); links to entrances that are gone are dropped.</summary>
    public void LinkMines()
    {
        foreach (var b in Buildings)
        {
            b.Entrance = null;
            b.LinkedHuts.Clear();
        }
        foreach (var hut in Buildings)
        {
            if (hut.MineEntranceId == 0) continue;
            var entrance = Buildings.Find(b => b.BuildingId == hut.MineEntranceId && b.Type == BuildingTypes.MineshaftEntrance);
            if (entrance == null || hut.Type != BuildingTypes.Miner)
            {
                hut.MineEntranceId = 0;
                continue;
            }
            hut.Entrance = entrance;
            entrance.LinkedHuts.Add(hut);
        }
    }

    public string OwnerUid => Members.Find(m => m.Role == ColonyRole.Owner)?.PlayerUid ?? "";

    public ColonyRole RoleOf(string playerUid)
    {
        return Members.Find(m => m.PlayerUid == playerUid)?.Role ?? ColonyRole.Visitor;
    }

    public bool CanManage(string playerUid) => RoleOf(playerUid) >= ColonyRole.Officer;
}
