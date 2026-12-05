using System;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;

namespace CreateAColony.Settlers;

/// <summary>
/// Every jump the mod gives a settler (0.212.1, bug 184): a stuck settler moved a few blocks, set down beyond a door,
/// carried to bed or to the end of a ladder. The game only notes which piece of land an entity is in once a second,
/// and a jump across the edge of one could leave the settler listed in the old piece as well. The log then said
/// "duplicate entityid", and the player saw the settler glide and vanish while working, as if it were still far away.
/// Here the move from the old land to the new is noted the moment the settler lands. (0.209.1 did this for the long
/// jump home only; the short ones are far more common.)
/// </summary>
public static class SettlerJump
{
    public static void To(Entity entity, double x, double y, double z)
    {
        var from = entity.Pos.AsBlockPos;
        // Every jump writes one line saying which part of the mod asked for it (0.213.3: a farmer kept jumping to
        // one corner of her field and nothing in the log said why).
        try
        {
            var trace = new System.Diagnostics.StackTrace(1, false);
            var who = new System.Collections.Generic.List<string>();
            for (int i = 0; i < trace.FrameCount && who.Count < 4; i++)
            {
                var m = trace.GetFrame(i)?.GetMethod();
                if (m != null) who.Add((m.DeclaringType?.Name ?? "?") + "." + m.Name);
            }
            entity.World.Logger.Notification("[createacolony] [jump] {0} ({1}) from {2} to {3:0.0}, {4:0.0}, {5:0.0}, asked by {6}",
                entity.GetName(), entity.EntityId, from, x, y, z, string.Join(" < ", who));
        }
        catch { }
        entity.TeleportToDouble(x, y, z, () =>
        {
            try
            {
                const int size = GlobalConstants.ChunkSize;
                var to = entity.Pos.AsBlockPos;
                if (from.X / size == to.X / size && from.Y / size == to.Y / size && from.Z / size == to.Z / size) return;
                var ba = entity.World.BlockAccessor;
                var newChunk = ba.GetChunkAtBlockPos(to);
                if (newChunk == null) return; // the game moves it once that land is loaded
                var oldChunk = ba.GetChunkAtBlockPos(from);
                oldChunk?.RemoveEntity(entity.EntityId);
                oldChunk?.MarkModified();
                newChunk.RemoveEntity(entity.EntityId); // never twice in one list
                newChunk.AddEntity(entity);
                newChunk.MarkModified();
                entity.InChunkIndex3d = ((long)(to.Y / size) * 2097152L + to.Z / size) * 2097152L + to.X / size;
            }
            catch (Exception e)
            {
                entity.World.Logger.Warning("[createacolony] Jump: could not note the new land for {0}: {1}", entity.GetName(), e.Message);
            }
        });
    }
}
