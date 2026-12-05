using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace CreateAColony.Colonies;

/// <summary>
/// Panning (0.210.1, Aaron's road to the first copper). A Gatherer set to "Pan for copper" carries a wooden pan,
/// walks to sand or gravel beside water and pans it. What a pan gives comes from the game's own table on the
/// pan (copper nuggets, flint, stones, clay and rare finds), one thing at most per pan, PansPerBlock pans to a
/// block, and then the block is used up, as for a player.
/// </summary>
public partial class ColonyManager
{
    public static bool IsPan(ItemStack? s) => s?.Collectible?.Code?.Path.StartsWith("pan-") == true && s.Collectible.Code.Domain == "game";
    public const string PanCode = "game:pan-wooden";
    static bool IsPannable(Block block) => block.Code?.Path is { } p && (p.StartsWith("sand-") || p.StartsWith("gravel-") || p.StartsWith("sandwavy-"));

    record PanDrop(string Type, string Code, float Chance, JObject? Attributes);
    List<(Regex Match, List<PanDrop> Drops)>? panTable;

    List<(Regex Match, List<PanDrop> Drops)> PanTable()
    {
        if (panTable != null) return panTable;
        panTable = new();
        try
        {
            var pan = sapi.World.GetBlock(new AssetLocation(PanCode));
            if (pan?.Attributes?["panningDrops"].Token is JObject table)
            {
                foreach (var entry in table)
                {
                    string key = entry.Key.StartsWith("@") ? entry.Key.Substring(1) : Regex.Escape(entry.Key).Replace("\\*", ".*");
                    var drops = new List<PanDrop>();
                    foreach (var d in entry.Value as JArray ?? new JArray())
                    {
                        string? code = d["code"]?.ToString();
                        if (code == null) continue;
                        drops.Add(new PanDrop(d["type"]?.ToString() ?? "item", code, d["chance"]?["avg"]?.ToObject<float>() ?? 0f, d["attributes"] as JObject));
                    }
                    panTable.Add((new Regex("^" + key + "$"), drops));
                }
            }
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[createacolony] [panning] could not read the pan's drops: {0}", e.Message);
        }
        return panTable;
    }

    readonly Dictionary<int, (long Ms, List<BlockPos> Spots)> panSpots = new();
    readonly Dictionary<BlockPos, int> pansLeft = new();

    /// <summary>
    /// Sand or gravel at the top of the ground with water beside or on it, within the hut's work area and PanSearchRadius
    /// of the gatherer, not in or by a colony building: nearest first. Looked up again every 30 seconds.
    /// </summary>
    public BlockPos? NextPanSpot(Colony colony, Building hut, Vec3d from, System.Func<BlockPos, bool> skip)
    {
        long now = sapi.World.ElapsedMilliseconds;
        var ba = sapi.World.BlockAccessor;
        if (!panSpots.TryGetValue(hut.BuildingId, out var known) || now - known.Ms > 30_000 || known.Spots.Count == 0 && now - known.Ms > 10_000)
        {
            var found = new List<BlockPos>();
            int r = Math.Max(8, Config.PanSearchRadius), area = GatherRadius(hut);
            var pos = new BlockPos(0);
            var side = new BlockPos(0);
            int cx = (int)from.X, cz = (int)from.Z;
            for (int dx = -r; dx <= r; dx++)
            for (int dz = -r; dz <= r; dz++)
            {
                pos.Set(cx + dx, 0, cz + dz);
                if (pos.HorDistanceSqTo(hut.HutPos.X, hut.HutPos.Z) > (double)area * area || ba.GetChunkAtBlockPos(pos) == null) continue;
                pos.Y = ba.GetTerrainMapheightAt(pos);
                if (!IsPannable(ba.GetBlock(pos))) continue;
                // Shallow: water on it at most one deep, or water right beside it.
                bool wet = ba.GetBlock(pos.UpCopy(), BlockLayersAccess.Fluid).Id != 0 && ba.GetBlock(pos.UpCopy(2), BlockLayersAccess.Fluid).Id == 0;
                if (!wet && ba.GetBlock(pos.UpCopy(), BlockLayersAccess.Fluid).Id == 0)
                {
                    foreach (var face in BlockFacing.HORIZONTALS)
                    {
                        side.Set(pos).Add(face);
                        if (ba.GetBlock(side, BlockLayersAccess.Fluid).Id != 0 || ba.GetBlock(side.Up(), BlockLayersAccess.Fluid).Id != 0) { wet = true; break; }
                    }
                }
                if (wet) found.Add(pos.Copy());
            }
            known = (now, found);
            panSpots[hut.BuildingId] = known;
        }
        return known.Spots.Where(p => !skip(p) && IsPannable(ba.GetBlock(p)) && CanWorkAt(colony, p) && !NearBuilding(colony, p))
            .OrderBy(p => p.DistanceSqTo(from.X, from.Y, from.Z)).FirstOrDefault();
    }

    /// <summary>One pan of the block: at most one find, into the gatherer's pack. The block is used up after PansPerBlock pans.</summary>
    public bool PanOnce(Colony colony, Building hut, CitizenRecord worker, BlockPos pos)
    {
        var ba = sapi.World.BlockAccessor;
        var block = ba.GetBlock(pos);
        if (!IsPannable(block) || PackCount(worker, IsPan) == 0) return false;
        string path = block.Code.Path;
        string rock = block.Variant.TryGetValue("rock", out var rk) && !string.IsNullOrEmpty(rk) ? rk : "granite";
        var rand = sapi.World.Rand;
        foreach (var (match, drops) in PanTable())
        {
            if (!match.IsMatch(path)) continue;
            foreach (var d in drops)
            {
                if (rand.NextDouble() >= d.Chance) continue;
                var code = new AssetLocation(d.Code.Replace("{rocktype}", rock));
                ItemStack? stack = d.Type == "block" ? (sapi.World.GetBlock(code) is { Id: > 0 } b ? new ItemStack(b) : null)
                    : sapi.World.GetItem(code) is { } item ? new ItemStack(item) : null;
                if (stack == null) continue;
                if (d.Attributes != null)
                {
                    foreach (var a in d.Attributes) stack.Attributes.SetString(a.Key, a.Value?.ToString() ?? "");
                }
                StoreHarvest(colony, hut, worker, new[] { stack }, pos);
                AddStat(hut, "panfinds");
                break; // one find per pan, as for a player
            }
            break;
        }
        AddStat(hut, "pans");
        int left = pansLeft.TryGetValue(pos, out int n) ? n : Math.Max(1, Config.PansPerBlock);
        if (--left <= 0)
        {
            pansLeft.Remove(pos);
            ba.SetBlock(0, pos);
            ba.TriggerNeighbourBlockUpdate(pos);
        }
        else pansLeft[pos.Copy()] = left;
        MarkDirty(colony);
        return true;
    }
}
