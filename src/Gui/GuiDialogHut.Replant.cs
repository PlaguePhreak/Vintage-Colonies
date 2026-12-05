using System;
using System.Collections.Generic;
using System.Linq;
using CreateAColony.Network;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace CreateAColony.Gui;

/// <summary>
/// The Forester's Hut's Replanting tab (0.215.0, Aaron 09:41-09:43): one row per tree type with two switches,
/// "Replant with" (what goes back on a stump) and "Plant more of" (what it plants near other trees), and a switch to
/// list every tree type the game has instead of only the seeds the colony has.
/// </summary>
public partial class GuiDialogHut
{
    const int ReplantTab = 5301;
    readonly List<bool> replantSwitchStates = new();

    void ComposeReplant(GuiComposer composer)
    {
        int id = BuildingId;
        double y = composer.Text(Lang.Get("createacolony:replant-hint"), GuiKit.Muted(), 0, 30, Width, 8);
        replantSwitchStates.Clear();
        if (Officer)
        {
            composer.AddSwitch(value => SendText(ColonyAction.SetReplant, id, "showall|" + (value ? "1" : "0")), ElementBounds.Fixed(0, y, 30, 30), "replantall")
                .AddStaticText(Lang.Get("createacolony:replant-showall"), GuiKit.Body(), ElementBounds.Fixed(40, y + 5, Width - 40, 25));
            y += 38;
        }
        composer.AddStaticText(Lang.Get("createacolony:replant-col-replant"), GuiKit.Detail(), ElementBounds.Fixed(Width - 230, y, 110, 22))
            .AddStaticText(Lang.Get("createacolony:replant-col-more"), GuiKit.Detail(), ElementBounds.Fixed(Width - 110, y, 110, 22));
        y += 26;
        var rows = new List<(string Wood, ItemStack Stack)>();
        for (int k = 0; k < snapshot.ReplantWoods.Count && k < snapshot.ReplantStacks.Count; k++)
        {
            var stack = new ItemStack(snapshot.ReplantStacks[k]);
            if (!stack.ResolveBlockOrItem(capi.World)) continue;
            rows.Add((snapshot.ReplantWoods[k], stack));
        }
        if (rows.Count == 0)
        {
            composer.Text(Lang.Get("createacolony:replant-none"), GuiKit.Body(), 0, y, Width);
            return;
        }
        int pages = (rows.Count + ListRowsPerPage - 1) / ListRowsPerPage;
        page = Math.Clamp(page, 0, pages - 1);
        int shown = Math.Min(ListRowsPerPage, rows.Count - page * ListRowsPerPage);
        composer.AddInset(ElementBounds.Fixed(0, y, Width, shown * ListRowHeight + 8), 3, 0.8f);
        y += 4;
        int i = 0;
        foreach (var row in rows.Skip(page * ListRowsPerPage).Take(ListRowsPerPage))
        {
            string wood = row.Wood;
            bool replant = !snapshot.ReplantOff.Contains(wood), more = !snapshot.PlantMoreOff.Contains(wood);
            composer.AddRichtext(new RichTextComponentBase[]
            {
                new ItemstackTextComponent(capi, row.Stack, 30, 6),
                new RichTextComponent(capi, TreeName(wood, row.Stack), GuiKit.Body()) { VerticalAlign = EnumVerticalAlign.Middle }
            }, ElementBounds.Fixed(10, y + 1, Width - 250, ListRowHeight - 2));
            if (Officer)
            {
                composer.AddSwitch(v => SendText(ColonyAction.SetReplant, id, "replant|" + wood + "|" + (v ? "1" : "0")), ElementBounds.Fixed(Width - 190, y + 3, 30, 30), "replant-" + i++);
                replantSwitchStates.Add(replant);
                composer.AddSwitch(v => SendText(ColonyAction.SetReplant, id, "more|" + wood + "|" + (v ? "1" : "0")), ElementBounds.Fixed(Width - 70, y + 3, 30, 30), "replant-" + i++);
                replantSwitchStates.Add(more);
            }
            else
            {
                composer.AddStaticText(Lang.Get(replant ? "createacolony:collect-yes" : "createacolony:collect-no"), GuiKit.Detail(), ElementBounds.Fixed(Width - 230, y + 9, 110, 22))
                    .AddStaticText(Lang.Get(more ? "createacolony:collect-yes" : "createacolony:collect-no"), GuiKit.Detail(), ElementBounds.Fixed(Width - 110, y + 9, 110, 22));
            }
            y += ListRowHeight;
        }
        AddPager(composer, pages, y + 14);
    }
}
