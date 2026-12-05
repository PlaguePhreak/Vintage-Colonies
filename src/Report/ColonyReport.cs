using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using CreateAColony.Colonies;
using CreateAColony.Settlers;
using ProtoBuf;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace CreateAColony.Report;

/// <summary>Tells the client that a report was written, so it saves its own errors next to it.</summary>
[ProtoContract]
public class ReportFilePacket
{
    [ProtoMember(1)] public string BaseName = "";
    [ProtoMember(2)] public bool Auto;
}

/// <summary>
/// /colony report: writes the colony's state and the mod's recent errors to a text file the player can upload.
/// Read only: it never changes the world or the save. Also saves a report on its own after a serious mod error,
/// at most once every <see cref="AutoReportMinutes"/> minutes.
/// </summary>
public class ColonyReportSystem : ModSystem
{
    const string ChannelName = "createacolony-report";
    const int MaxErrors = 200;
    const double AutoReportMinutes = 10;

    record LogLine(DateTime Time, EnumLogType Type, string Text);

    readonly LinkedList<LogLine> errors = new();
    /// <summary>The mod's ordinary log lines (0.209.7): ladders, beds and the rest, newest last.</summary>
    readonly LinkedList<LogLine> notes = new();
    readonly object errorsLock = new();
    ICoreAPI? api;
    ICoreServerAPI? sapi;
    ICoreClientAPI? capi;
    IServerNetworkChannel? serverChannel;
    bool seriousPending;
    bool writing;
    DateTime lastAutoReport = DateTime.MinValue;
    DateTime lastClientAuto = DateTime.MinValue;
    DateTime lastTimedReport = DateTime.Now;

    public static string ReportFolder => Path.Combine(GamePaths.DataPath, "ModData", "createacolony", "reports");

    public override void Start(ICoreAPI api)
    {
        this.api = api;
        api.Network.RegisterChannel(ChannelName).RegisterMessageType<ReportFilePacket>();
        api.Logger.EntryAdded += OnLogEntry;
    }

    public override void StartServerSide(ICoreServerAPI api)
    {
        sapi = api;
        serverChannel = api.Network.GetChannel(ChannelName);
        // Never write a report from inside the log handler: check for a serious error every few seconds instead.
        api.Event.RegisterGameTickListener(_ => { CheckAutoReport(); CheckTimedReport(); }, 5000);
    }

    public override void StartClientSide(ICoreClientAPI api)
    {
        capi = api;
        api.Network.GetChannel(ChannelName).SetMessageHandler<ReportFilePacket>(p => WriteClientFile(p.BaseName, p.Auto));
        api.Event.RegisterGameTickListener(_ =>
        {
            if (!seriousPending || writing) return;
            seriousPending = false;
            if ((DateTime.Now - lastClientAuto).TotalMinutes < AutoReportMinutes) return;
            lastClientAuto = DateTime.Now;
            WriteClientFile("report-" + Stamp() + "-auto", true);
        }, 5000);
    }

    public override void Dispose()
    {
        if (api != null) api.Logger.EntryAdded -= OnLogEntry;
    }

    void OnLogEntry(EnumLogType logType, string message, params object[] args)
    {
        if (writing) return;
        bool ordinary = logType == EnumLogType.Notification || logType == EnumLogType.Event;
        if (!ordinary && logType != EnumLogType.Error && logType != EnumLogType.Fatal && logType != EnumLogType.Warning) return;
        string text;
        try { text = args == null || args.Length == 0 ? message : string.Format(message, args); }
        catch { text = message; }
        if (text == null || text.IndexOf("createacolony", StringComparison.OrdinalIgnoreCase) < 0) return;
        if (ordinary)
        {
            lock (errorsLock)
            {
                notes.AddLast(new LogLine(DateTime.Now, logType, text));
                while (notes.Count > MaxErrors) notes.RemoveFirst();
            }
            return;
        }
        lock (errorsLock)
        {
            errors.AddLast(new LogLine(DateTime.Now, logType, text));
            while (errors.Count > MaxErrors) errors.RemoveFirst();
        }
        // Serious: an error with a stack trace in the mod's own code, or a fatal one.
        if (logType == EnumLogType.Fatal || (logType == EnumLogType.Error && text.Contains("CreateAColony."))) seriousPending = true;
    }

    void CheckAutoReport()
    {
        if (!seriousPending || writing || sapi == null) return;
        seriousPending = false;
        if ((DateTime.Now - lastAutoReport).TotalMinutes < AutoReportMinutes) return;
        lastAutoReport = DateTime.Now;
        try
        {
            var manager = sapi.ModLoader.GetModSystem<ColonyManager>();
            var colonies = AllColonies(manager);
            string path = WriteServerReport(null, Lang.Get("createacolony:report-auto-note"), colonies, "-auto", out string baseName);
            foreach (var player in sapi.World.AllOnlinePlayers.OfType<IServerPlayer>())
            {
                if (colonies.Any(c => c.Members.Any(m => m.PlayerUid == player.PlayerUID)))
                {
                    serverChannel?.SendPacket(new ReportFilePacket { BaseName = baseName, Auto = true }, player);
                    player.SendMessage(GlobalConstants.GeneralChatGroup, Lang.Get("createacolony:report-auto-saved", path), EnumChatType.Notification);
                }
            }
        }
        catch (Exception e)
        {
            writing = true;
            try { sapi.Logger.Warning("[Vintage Colonies report] Auto report failed: {0}", e.Message); } finally { writing = false; }
        }
    }

    /// <summary>
    /// Saves a report of every colony every Config.TimedReportMinutes (0.209.7; before, only colonies with the Town
    /// Hall's Auto report switch on), named "-timed", with no chat message, and keeps only the newest
    /// Config.TimedReportsKept. 0 minutes turns it off.
    /// </summary>
    void CheckTimedReport()
    {
        if (writing || sapi == null) return;
        var manager = sapi.ModLoader.GetModSystem<ColonyManager>();
        if (manager == null) return;
        if (manager.Config.TimedReportMinutes <= 0) return;
        double minutes = Math.Max(1, manager.Config.TimedReportMinutes);
        if ((DateTime.Now - lastTimedReport).TotalMinutes < minutes) return;
        var colonies = AllColonies(manager);
        if (colonies.Count == 0) { lastTimedReport = DateTime.Now; return; }
        lastTimedReport = DateTime.Now;
        try
        {
            WriteServerReport(null, Lang.Get("createacolony:report-timed-note"), colonies, "-timed", out _);
            TidyTimedReports(Math.Max(1, manager.Config.TimedReportsKept));
        }
        catch (Exception e)
        {
            writing = true;
            try { sapi.Logger.Warning("[Vintage Colonies report] Timed report failed: {0}", e.Message); } finally { writing = false; }
        }
    }

    /// <summary>Deletes the oldest "-timed" reports above <paramref name="keep"/>. Never touches other reports.</summary>
    static void TidyTimedReports(int keep)
    {
        var timed = new DirectoryInfo(ReportFolder).GetFiles("report-*-timed.txt")
            .OrderByDescending(f => f.Name, StringComparer.Ordinal).Skip(keep);
        foreach (var f in timed)
        {
            try { f.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Handles /colony report [all] [note...].</summary>
    public TextCommandResult OnReportCommand(TextCommandCallingArgs args)
    {
        if (sapi == null) return TextCommandResult.Error("Server only");
        var player = (IServerPlayer)args.Caller.Player;
        var manager = sapi.ModLoader.GetModSystem<ColonyManager>();
        string note = args.Parsers[0].IsMissing ? "" : ((string)args[0] ?? "").Trim();
        bool all = note.Equals("all", StringComparison.OrdinalIgnoreCase) || note.StartsWith("all ", StringComparison.OrdinalIgnoreCase);
        if (all) note = note.Length > 3 ? note.Substring(4).Trim() : "";

        List<Colony> colonies;
        if (all)
        {
            colonies = AllColonies(manager).Where(c => c.Members.Any(m => m.PlayerUid == player.PlayerUID) || player.HasPrivilege(Privilege.controlserver)).ToList();
        }
        else
        {
            var here = manager.GetAt(player.Entity.Pos.AsBlockPos) ?? manager.HomeColony(player.PlayerUID);
            colonies = here == null ? new List<Colony>() : new List<Colony> { here };
        }

        try
        {
            string path = WriteServerReport(player, note, colonies, "", out string baseName);
            serverChannel?.SendPacket(new ReportFilePacket { BaseName = baseName }, player);
            return TextCommandResult.Success(Lang.Get("createacolony:report-saved", path));
        }
        catch (Exception e)
        {
            return TextCommandResult.Error(Lang.Get("createacolony:report-failed", e.Message));
        }
    }

    static List<Colony> AllColonies(ColonyManager manager)
    {
        var field = typeof(ColonyManager).GetField("colonies", BindingFlags.NonPublic | BindingFlags.Instance);
        return field?.GetValue(manager) is Dictionary<string, Colony> dict ? dict.Values.ToList() : new List<Colony>();
    }

    static string Stamp() => DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");

    string WriteServerReport(IServerPlayer? player, string note, List<Colony> colonies, string suffix, out string baseName)
    {
        var api = sapi!;
        var manager = api.ModLoader.GetModSystem<ColonyManager>();
        var sb = new StringBuilder();
        writing = true;
        try
        {
            Section(sb, "Report", () =>
            {
                sb.AppendLine("Note: " + (string.IsNullOrEmpty(note) ? "-" : note));
                sb.AppendLine("Written: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                sb.AppendLine("Vintage Colonies: " + Mod.Info.Version);
                sb.AppendLine("Game: " + GameVersion.OverallVersion);
                sb.AppendLine("By: " + (player?.PlayerName ?? "(automatic)") + (player != null ? " at " + player.Entity.Pos.AsBlockPos.ToLocalPosition(api) : ""));
                sb.AppendLine("In-game date: " + api.World.Calendar.PrettyDate() + " (day " + api.World.Calendar.TotalDays.ToString("0.00") + ", season " + api.World.Calendar.GetSeason(player?.Entity.Pos.AsBlockPos ?? new BlockPos(0)) + ")");
                sb.AppendLine("Mods: " + string.Join(", ", api.ModLoader.Mods.Select(m => m.Info.ModID + " " + m.Info.Version)));
            });

            if (colonies.Count == 0) sb.AppendLine("\nNo colony here. Stand inside your colony, or use /colony report all.");
            Section(sb, "Settings that differ from the defaults", () =>
            {
                var lines = ChangedSettings(manager.Config);
                if (lines.Count == 0) sb.AppendLine("None.");
                foreach (var line in lines) sb.AppendLine("- " + line);
            });

            foreach (var colony in colonies) WriteColony(sb, api, manager, colony);

            Section(sb, "Recent mod errors and warnings (this session, newest last)", () =>
            {
                List<LogLine> copy;
                lock (errorsLock) copy = errors.ToList();
                if (copy.Count == 0) sb.AppendLine("None.");
                foreach (var e in copy) sb.AppendLine($"[{e.Time:HH:mm:ss}] {e.Type}: {e.Text}");
            });

            Section(sb, "Recent mod notes (this session, newest last)", () =>
            {
                List<LogLine> copy;
                lock (errorsLock) copy = notes.ToList();
                if (copy.Count == 0) sb.AppendLine("None.");
                foreach (var e in copy) sb.AppendLine($"[{e.Time:HH:mm:ss}] {e.Text}");
            });
        }
        finally { writing = false; }

        Directory.CreateDirectory(ReportFolder);
        baseName = "report-" + Stamp() + suffix;
        string path = Path.Combine(ReportFolder, baseName + ".txt");
        File.WriteAllText(path, sb.ToString());
        // The newest report under one fixed name too (0.209.7), so it is found without looking for the date.
        try { File.WriteAllText(Path.Combine(ReportFolder, "report-latest.txt"), sb.ToString()); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
        return path;
    }

    /// <summary>Every simple setting whose value is not the mod's default, as "Name = value (default x)".</summary>
    static List<string> ChangedSettings(ColonyConfig config)
    {
        var lines = new List<string>();
        var fresh = new ColonyConfig();
        static string? Show(object? v) => v switch
        {
            null => "none",
            string s => s,
            bool or int or long or float or double or Enum => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture),
            string[] a => "[" + string.Join(", ", a) + "]",
            _ => null
        };
        foreach (var f in typeof(ColonyConfig).GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            string? now, def;
            try { now = Show(f.GetValue(config)); def = Show(f.GetValue(fresh)); } catch { continue; }
            if (now == null || def == null || now == def || f.Name == "ConfigVersion") continue;
            if (now.Length > 200) now = now.Substring(0, 200) + "...";
            if (def.Length > 200) def = def.Substring(0, 200) + "...";
            lines.Add($"{f.Name} = {now} (default {def})");
        }
        return lines;
    }

    static void Section(StringBuilder sb, string title, Action body)
    {
        sb.AppendLine();
        sb.AppendLine("=== " + title + " ===");
        try { body(); }
        catch (Exception e) { sb.AppendLine("(This part could not be read: " + e.GetType().Name + ": " + e.Message + ")"); }
    }

    static void WriteColony(StringBuilder sb, ICoreServerAPI api, ColonyManager manager, Colony colony)
    {
        Section(sb, "Colony " + colony.Name, () => DumpFields(sb, colony, ""));

        // Everything that is not getting on, with the reason, in one place (0.200.0). /colony stuck prints the same list.
        Section(sb, "Trouble right now", () =>
        {
            var trouble = manager.TroubleLines(colony);
            if (trouble.Count == 0) sb.AppendLine("Nothing found.");
            foreach (var line in trouble) sb.AppendLine("- " + line);
        });

        // 0.211.1 (pathfinding plan): how many walks work, and what stands in the way of the ones that do not.
        Section(sb, "Walks", () =>
        {
            foreach (var line in manager.WalkSummary(colony)) sb.AppendLine(line);
        });

        Section(sb, "Raids", () =>
        {
            foreach (var line in manager.RaidReportLines(colony)) sb.AppendLine(line);
        });

        Section(sb, "Mayor and Bailiff", () =>
        {
            foreach (var line in manager.OfficeLines(colony)) sb.AppendLine(line);
        });

        Section(sb, "Builds without markers", () =>
        {
            var missing = manager.MarkerlessBuilds(colony);
            if (missing.Count == 0) sb.AppendLine("Every build of this colony's style has a Front of build and a Ground floor marker.");
            else sb.AppendLine("These builds stand at the hut block's height and face as before. Add the markers and export again to fix height and front.");
            foreach (var line in missing) sb.AppendLine("- " + line);
        });

        Section(sb, "Huts (" + colony.Buildings.Count + ")", () =>
        {
            foreach (var b in colony.Buildings)
            {
                sb.AppendLine($"- {b.Type} level {b.Level} at {b.HutPos.ToLocalPosition(api)} (id {b.BuildingId})");
                if (b.HasWorkOrder || b.Removing) sb.AppendLine("    Build: " + manager.BuildStatusText(colony, b));
                if (manager.StuckText(b) is { } stuckText) sb.AppendLine("    Build stuck " + stuckText);
                if (manager.ShaftBlockedAt.TryGetValue(b.BuildingId, out var shaft)) sb.AppendLine($"    Shaft blocked at {shaft.Pos.ToLocalPosition(api)} by {shaft.Block}");
                try
                {
                    var workers = colony.Citizens.Where(c => c.Alive && c.WorkplacePos != null && c.WorkplacePos.Equals(b.HutPos)).Select(c => c.Name).ToList();
                    if (workers.Count > 0) sb.AppendLine("    Workers: " + string.Join(", ", workers));
                    // What is in the hut's storage, chest by chest (0.200.0): a full hut block stopped a courier for days.
                    if (ColonyManager.HasOwnStorage(b.Type) && !b.IsStation)
                    {
                        foreach (var chest in manager.HutStorage(colony, b))
                        {
                            int used = chest.Inventory.Count(s => !s.Empty);
                            string kind = chest.Pos.Equals(b.HutPos) ? "hut block" : chest.Block.Code.Path;
                            sb.AppendLine($"    Storage, {kind} at {chest.Pos.ToLocalPosition(api)}, {used} of {chest.Inventory.Count} slots{(used >= chest.Inventory.Count ? " FULL" : "")}: "
                                + ColonyManager.StackList(chest.Inventory.Where(s => !s.Empty).Select(s => s.Itemstack)));
                        }
                    }
                    // Kitchen shelves and what stands on them (0.213.9).
                    foreach (var shelf in manager.KitchenShelves(colony, b))
                    {
                        int used = shelf.Inventory.Count(s => !s.Empty);
                        sb.AppendLine($"    Kitchen shelf, {shelf.Block.Code.Path} at {shelf.Pos.ToLocalPosition(api)}, {used} of {shelf.Inventory.Count} slots: "
                            + ColonyManager.StackList(shelf.Inventory.Where(s => !s.Empty).Select(s => s.Itemstack)));
                    }
                    // Fruit press and barrel racks of a Cook's Hut (0.213.11).
                    if (b.Type == BuildingTypes.Cook)
                    {
                        if (manager.FruitPressOf(b) is { } press) sb.AppendLine($"    Fruit press at {press.Pos.ToLocalPosition(api)}");
                        foreach (var rack in manager.BarrelRacks(b))
                        {
                            var liquid = rack.Inventory[1].Itemstack;
                            double since = liquid?.Attributes.GetDouble("caJuiceSince", -1) ?? -1;
                            sb.AppendLine($"    Barrel rack at {rack.Pos.ToLocalPosition(api)}: " + (rack.Inventory[0].Empty ? "no barrel in it"
                                : liquid == null ? "barrel, empty"
                                : $"{liquid.StackSize / 100f:0.#} L of {liquid.Collectible.Code.Path}" + (since >= 0 && !manager.IsDrink(liquid) ? $", ripening for {api.World.Calendar.TotalHours - since:0} of {manager.Config.CookRipenHours:0} hours" : "")));
                        }
                    }
                    // Forges and anvils of a smith's hut, the one in use first (0.213.30).
                    if (b.Type is BuildingTypes.Blacksmith or BuildingTypes.Armourer or BuildingTypes.Weaponsmith)
                    {
                        bool first = true;
                        foreach (var forge in manager.SmithForges(b))
                        {
                            var w = forge.WorkItemStack;
                            sb.AppendLine($"    Forge at {forge.Pos.ToLocalPosition(api)}" + (first ? " (in use)" : "") + (manager.InDesign(b, forge.Pos) ? ", in the design" : ", NOT in the design")
                                + ": " + (w == null ? "empty" : $"{w.StackSize}x {w.GetName()} at {w.Collectible.GetTemperature(api.World, w):0} degrees")
                                + $", fuel {forge.FuelLevel:0.#}" + (forge.FuelSlot.Empty ? "" : " " + forge.FuelSlot.Itemstack.GetName()) + (forge.IsBurning ? ", burning" : ", not burning"));
                            first = false;
                        }
                        var used = manager.SmithAnvil(b);
                        foreach (var anvil in manager.AllNear<Vintagestory.GameContent.BlockEntityAnvil>(b.HutPos, manager.Config.BlacksmithRadius))
                        {
                            var w = anvil.WorkItemStack;
                            sb.AppendLine($"    Anvil ({anvil.Block.Code.Path}) at {anvil.Pos.ToLocalPosition(api)}" + (anvil == used ? " (in use)" : "") + (manager.InDesign(b, anvil.Pos) ? ", in the design" : ", NOT in the design")
                                + ": " + (w == null ? "nothing on it" : w.GetName() + (manager.AnvilShowsOurs(anvil) ? " (the smith's piece, for show)" : " (a player's work)")));
                        }
                    }
                    if (b.Type == BuildingTypes.Smelter)
                    {
                        foreach (var rack in manager.MoldRacks(b))
                        {
                            sb.AppendLine($"    Mold rack at {rack.Pos.ToLocalPosition(api)}, {rack.Inventory.Count(s => !s.Empty)} of {rack.Inventory.Count} places: "
                                + ColonyManager.StackList(rack.Inventory.Where(s => !s.Empty).Select(s => s.Itemstack)));
                        }
                    }
                    if (b.Type == BuildingTypes.Smelter) foreach (var line in manager.SmelterMoldLines(b, api)) sb.AppendLine("    " + line);
                    // Every fire pit in or by the hut, with what is in it (0.214.0).
                    foreach (var pit in manager.InOrByHut<Vintagestory.GameContent.BlockEntityFirepit>(b))
                    {
                        var input = pit.inputSlot?.Itemstack;
                        var output = pit.outputSlot?.Itemstack;
                        var fuel = pit.fuelSlot?.Itemstack;
                        sb.AppendLine($"    Fire pit ({pit.Block.Code.Path}) at {pit.Pos.ToLocalPosition(api)}: " + (pit.IsBurning ? $"burning, {pit.furnaceTemperature:0} degrees" : "not burning")
                            + ", fuel " + (fuel == null ? "none" : fuel.StackSize + "x " + fuel.GetName())
                            + ", in it " + (input == null ? "nothing" : input.StackSize + "x " + input.GetName())
                            + (output == null ? "" : ", done " + output.StackSize + "x " + output.GetName()));
                    }
                    // Forges and anvils of any other hut (0.214.0): the smiths' are listed above.
                    if (b.Type is not (BuildingTypes.Blacksmith or BuildingTypes.Armourer or BuildingTypes.Weaponsmith))
                    {
                        foreach (var forge in manager.InOrByHut<Vintagestory.GameContent.BlockEntityForge>(b))
                            sb.AppendLine($"    Forge at {forge.Pos.ToLocalPosition(api)}: " + (forge.WorkItemStack == null ? "empty" : forge.WorkItemStack.GetName()) + (forge.IsBurning ? ", burning" : ", not burning"));
                        foreach (var anvil in manager.InOrByHut<Vintagestory.GameContent.BlockEntityAnvil>(b))
                            sb.AppendLine($"    Anvil ({anvil.Block.Code.Path}) at {anvil.Pos.ToLocalPosition(api)}: " + (anvil.WorkItemStack == null ? "nothing on it" : anvil.WorkItemStack.GetName()));
                    }
                    // Rotten food in the hut's storage (0.214.0, test 5 bug 7).
                    if (ColonyManager.HasOwnStorage(b.Type) && !b.IsStation)
                    {
                        int rot = 0, meals = 0;
                        foreach (var chest in manager.HutStorage(colony, b))
                        {
                            foreach (var slot in chest.Inventory)
                            {
                                if (slot.Empty) continue;
                                if (slot.Itemstack.Collectible.Code.Path == "rot") rot += slot.StackSize;
                                else if (manager.IsRottenMeal(slot.Itemstack)) meals += slot.StackSize;
                            }
                        }
                        if (rot + meals > 0) sb.AppendLine($"    Rotten food here: {rot} rot, {meals} pots or crocks of rotten food");
                    }
                    // Beeswax making (0.214.1): who makes it and how short the colony is.
                    if (b.Type == BuildingTypes.Apiary && manager.Config.BeeswaxMaking)
                        sb.AppendLine($"    Beeswax short: {manager.BeeswaxWanted(colony)}; made by " + (manager.WaxByPress(colony) ? "the Cook at the fruit press" : "the Beekeeper squeezing into a bucket")
                            + $"; beeswax made here so far: {b.StatTotals.GetValueOrDefault("beeswax")}");
                    // Beeswax soaks at the Tannery (0.214.0).
                    foreach (var soak in b.WaxSoaks)
                        sb.AppendLine($"    Beeswax soak at {soak.Pos.ToLocalPosition(api)}: {soak.Count}x {soak.Output}, done in {System.Math.Max(0, soak.ReadyHours - api.World.Calendar.TotalHours):0} h");
                    if (b.Type == BuildingTypes.Potter)
                    {
                        foreach (var kiln in manager.KilnsOf(b))
                        {
                            sb.AppendLine($"    Pit kiln at {kiln.ToLocalPosition(api)}: {api.World.BlockAccessor.GetBlock(kiln).Code}, above it {api.World.BlockAccessor.GetBlock(kiln.UpCopy()).Code}, cover (2 above) {api.World.BlockAccessor.GetBlock(kiln.UpCopy(2)).Code}");
                        }
                    }
                }
                catch (Exception e) { sb.AppendLine("    (storage could not be read: " + e.Message + ")"); }
                DumpFields(sb, b, "    ");
            }
        });

        foreach (var kitchen in colony.Buildings.Where(b => b.Type == BuildingTypes.Cook))
        {
            Section(sb, "Kitchen of the Cook's Hut at " + kitchen.HutPos.ToLocalPosition(api), () =>
            {
                var cook = colony.Citizens.FirstOrDefault(c => c.Alive && c.WorkplacePos != null && c.WorkplacePos.Equals(kitchen.HutPos));
                foreach (var line in manager.KitchenLines(colony, kitchen, cook)) sb.AppendLine("- " + line);
            });
        }

        Section(sb, "Settlers (" + colony.Citizens.Count + ")", () =>
        {
            foreach (var c in colony.Citizens)
            {
                sb.AppendLine($"- {c.Name} (id {c.CitizenId}), job {c.JobCode ?? "none"}");
                try
                {
                    if (manager.WorkerStatus.TryGetValue(c.CitizenId, out var status)) sb.AppendLine("    Status: " + status);
                    if (api.World.GetEntityById(c.EntityId) is EntitySettler entity)
                    {
                        var health = entity.GetBehavior<EntityBehaviorHealth>();
                        sb.AppendLine($"    Loaded at {entity.Pos.AsBlockPos.ToLocalPosition(api)}, health {health?.Health:0.#}/{health?.MaxHealth:0.#}, state {entity.State}");
                        var hand = entity.RightHandItemSlot?.Itemstack;
                        if (hand != null) sb.AppendLine("    Holding: " + hand.StackSize + "x " + hand.Collectible.Code
                            + (hand.Collectible.GetMaxDurability(hand) > 1 ? $" (durability {hand.Collectible.GetRemainingDurability(hand)} of {hand.Collectible.GetMaxDurability(hand)})" : ""));
                        var task = entity.GetBehavior<EntityBehaviorTaskAI>()?.TaskManager.ActiveTasksBySlot.OfType<SettlerTaskBase>().FirstOrDefault();
                        sb.AppendLine("    Doing: " + (task == null ? "nothing (no task running)" : task.GetType().Name.Replace("AiTaskSettler", "") + ": " + task.Describe(colony, c)));
                        if (task is null or AiTaskSettlerIdle && manager.IdleReason(colony, c, entity) is { } idleWhy) sb.AppendLine("    Why idle: " + idleWhy);
                        if (manager.NoteOf(c) is { } note) sb.AppendLine("    Note: " + note);
                        if (entity.Swimming) sb.AppendLine("    In the water");
                        var will = entity.GetBehavior<EntityBehaviorColonyCitizen>()?.Willpower;
                        if (will != null && will.Value > 0) sb.AppendLine($"    STUCK: {will.Reason}{(will.Trapped ? ", trapped" : "")}, Willpower {(int)(will.Fraction * 100)}%");
                    }
                    else sb.AppendLine("    Not loaded");
                    // The pack by name, the last walks and why each ended, and what the settler keeps away from (0.200.0).
                    sb.AppendLine("    Pack: " + ColonyManager.StackList(manager.PackItems(c)) + $" ({manager.PackItems(c).Count} of {manager.PackSlots(c)} slots)");
                    var bar = manager.ToolBarItems(c).OfType<ItemStack>().ToList();
                    sb.AppendLine("    Tool bar: " + (bar.Count == 0 ? "empty" : ColonyManager.StackList(bar)));
                    foreach (var note in manager.WalkNotes(c.CitizenId))
                    {
                        sb.AppendLine($"    Walk, day {note.Hours / api.World.Calendar.HoursPerDay:0.00}: {note.Task}, {note.Result}"
                            + $", from {note.At.ToLocalPosition(api)}" + (note.Goal != null ? $" to {note.Goal.ToLocalPosition(api)}" : "") + (note.Times > 1 ? $", {note.Times} times" : ""));
                    }
                    if (c.JobCode == Jobs.Hunter && c.WorkplacePos != null && manager.GetBuilding(colony, c.WorkplacePos) is { } hunterHut && api.World.GetEntityById(c.EntityId) is { } hunterEntity)
                    {
                        foreach (var line in manager.CarcassLines(colony, hunterHut, hunterEntity)) sb.AppendLine("    Dead animal: " + line);
                    }
                    if (manager.TallyLine(c.CitizenId) is { } counts) sb.AppendLine("    Counts (since the game started): " + counts);
                    foreach (var d in manager.DiaryOf(c.CitizenId))
                        sb.AppendLine($"    Diary, day {d.Hours / api.World.Calendar.HoursPerDay:0.00}: {d.Text}" + (d.Times > 1 ? $" ({d.Times} times)" : ""));
                    // "Cannot reach home" in plain words (0.214.0): the last failed walk to bed, where from and what was in the way.
                    var homeFail = manager.WalkNotes(c.CitizenId).LastOrDefault(n => n.Task == "Sleep");
                    if (homeFail != null && homeFail.Result != "arrived" && !homeFail.Result.StartsWith("swims") && !homeFail.Result.StartsWith("walks"))
                        sb.AppendLine($"    Cannot reach home: on day {homeFail.Hours / api.World.Calendar.HoursPerDay:0.00} it could not walk from {homeFail.At.ToLocalPosition(api)}"
                            + (homeFail.Goal != null ? $" to its bed at {homeFail.Goal.ToLocalPosition(api)}" : "") + $". Why: {homeFail.Result}");
                    foreach (var (goal, until) in manager.GivenUpGoals(c.CitizenId)) sb.AppendLine($"    Gave up on {goal.ToLocalPosition(api)} until day {until:0.0}");
                    if (manager.OffLimitsZone(c.CitizenId) is { } zone) sb.AppendLine($"    Off limits: around {zone.At.ToLocalPosition(api)} until day {zone.UntilDays:0.0}");
                }
                catch (Exception e) { sb.AppendLine("    (live data failed: " + e.Message + ")"); }
                DumpFields(sb, c, "    ");
            }
        });

        Section(sb, "Courier requests (" + colony.Requests.Count + ")", () =>
        {
            double hours = api.World.Calendar.TotalHours;
            var warehouse = manager.WarehouseContainers(colony).Cast<BlockEntityContainer>().ToList();
            foreach (var r in colony.Requests)
            {
                // One readable line first (0.200.0): what, for whom, who carries it, and why not.
                string line = $"- {r.RequestId}: {r.Quantity}x {r.ItemCode}, {r.Delivered} brought, for {manager.RequestLabel(colony, r)}";
                try
                {
                    var carrier = r.LeasedByCitizenId == 0 ? null : colony.Citizens.Find(c => c.CitizenId == r.LeasedByCitizenId);
                    line += carrier == null ? ", nobody carries it"
                        : $", taken by {carrier.Name} ({(r.LeaseUntilTotalHours > hours ? $"{r.LeaseUntilTotalHours - hours:0.#} h left" : $"hold ran out {hours - r.LeaseUntilTotalHours:0.#} h ago")})";
                    line += $", warehouse has {manager.CountItems(warehouse, ColonyManager.Matcher(r.ItemCode))}";
                    if (manager.RequestHeld(r) is { } held) line += held == "full" ? ", RESTING: that hut's storage is full" : ", RESTING: no way in for the courier";
                }
                catch (Exception e) { line += " (" + e.Message + ")"; }
                sb.AppendLine(line);
                DumpFields(sb, r, "    ");
            }
        });

        // The Town Hall's event list, newest last (0.200.0; before, the report only said how many there were).
        Section(sb, "Events (last 60)", () =>
        {
            foreach (var e in colony.Events.Skip(Math.Max(0, colony.Events.Count - 60)))
            {
                string text;
                try
                {
                    var args = e.Args.Select(a => a.StartsWith("@") ? Lang.Get("createacolony:" + a.Substring(1)) : a).Cast<object>().ToArray();
                    text = Lang.Get("createacolony:" + e.Key, args);
                }
                catch { text = e.Key + " " + string.Join(", ", e.Args); }
                sb.AppendLine($"- day {e.TotalDays:0.00}: {text}");
            }
        });
    }

    /// <summary>Writes every simple field of an object (numbers, text, switches, positions; lists as counts).</summary>
    static void DumpFields(StringBuilder sb, object obj, string indent)
    {
        var parts = new List<string>();
        foreach (var f in obj.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            object? v;
            try { v = f.GetValue(obj); } catch { continue; }
            string? s = v switch
            {
                null => null,
                string str => str.Length == 0 ? null : (str.Length > 120 ? str.Substring(0, 120) + "..." : str),
                bool bo => bo ? "yes" : null,
                byte[] => null,
                double d => d == 0 ? null : d.ToString("0.###"),
                float fl => fl == 0 ? null : fl.ToString("0.###"),
                int i => i == 0 ? null : i.ToString(),
                long l => l == 0 ? null : l.ToString(),
                Enum e => e.ToString(),
                BlockPos p => p.ToString(),
                Vec3d p => $"{p.X:0.#},{p.Y:0.#},{p.Z:0.#}",
                ICollection col => col.Count == 0 ? null : "[" + col.Count + "]",
                _ when v.GetType().IsPrimitive => v.ToString(),
                _ => null
            };
            if (s != null) parts.Add(f.Name + "=" + s);
        }
        // Several fields per line keeps the file short enough to read.
        for (int i = 0; i < parts.Count; i += 6) sb.AppendLine(indent + string.Join("; ", parts.Skip(i).Take(6)));
    }

    void WriteClientFile(string baseName, bool auto)
    {
        if (capi == null) return;
        writing = true;
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("Vintage Colonies client report" + (auto ? " (automatic, after a serious error)" : ""));
            sb.AppendLine("Written: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("Vintage Colonies: " + Mod.Info.Version + ", game " + GameVersion.OverallVersion);
            sb.AppendLine("Screen " + capi.Render.FrameWidth + "x" + capi.Render.FrameHeight);
            sb.AppendLine("Mods: " + string.Join(", ", capi.ModLoader.Mods.Select(m => m.Info.ModID + " " + m.Info.Version)));
            sb.AppendLine();
            sb.AppendLine("=== Recent mod errors and warnings on your side (windows, map, quest book) ===");
            List<LogLine> copy;
            lock (errorsLock) copy = errors.ToList();
            if (copy.Count == 0) sb.AppendLine("None.");
            foreach (var e in copy) sb.AppendLine($"[{e.Time:HH:mm:ss}] {e.Type}: {e.Text}");
            Directory.CreateDirectory(ReportFolder);
            string path = Path.Combine(ReportFolder, baseName + "-client.txt");
            File.WriteAllText(path, sb.ToString());
            if (!auto) capi.ShowChatMessage(Lang.Get("createacolony:report-client-saved", path));
        }
        catch (Exception e) { capi.ShowChatMessage(Lang.Get("createacolony:report-failed", e.Message)); }
        finally { writing = false; }
    }
}
