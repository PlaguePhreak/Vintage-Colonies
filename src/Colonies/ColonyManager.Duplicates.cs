using System.Linq;
using CreateAColony.Settlers;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace CreateAColony.Colonies;

/// <summary>
/// "duplicate entityid" at world load (test 5, bug 5). The game warns when a piece of land it loads holds an entity
/// that is already loaded, and keeps the first. For a settler a second copy can also come with a NEW entity id: an
/// old save of the land it once stood in. That copy is not the one the colony knows (CitizenRecord.EntityId), so it
/// walks about as a ghost of the settler. Here, when a settler loads, a copy that is not the colony's goes, with a
/// log line saying where it was.
/// </summary>
public partial class ColonyManager
{
    public void CheckDuplicateSettler(EntitySettler loaded)
    {
        if (!loaded.Alive || loaded.ColonyId is not { } colonyId || GetById(colonyId) is not { } colony) return;
        var citizen = colony.Citizens.Find(c => c.CitizenId == loaded.CitizenId);
        if (citizen == null) return;
        if (citizen.EntityId == loaded.EntityId) return;
        // The colony's own copy is loaded and alive elsewhere: this one is stray.
        if (sapi.World.GetEntityById(citizen.EntityId) is EntitySettler { Alive: true } real && real != loaded)
        {
            Mod.Logger.Warning("[createacolony] [duplicate] second copy of {0} (entity {1}) loaded at {2}; the colony's copy (entity {3}) is at {4}. The second copy is removed.",
                citizen.Name, loaded.EntityId, loaded.Pos.AsBlockPos.ToLocalPosition(sapi), real.EntityId, real.Pos.AsBlockPos.ToLocalPosition(sapi));
            loaded.Die(EnumDespawnReason.Removed);
            return;
        }
        // The colony's copy is not loaded: just note it, the respawn check decides which one stays.
        Mod.Logger.Notification("[createacolony] [duplicate] {0} loaded as entity {1}, but the colony knows entity {2} (not loaded)", citizen.Name, loaded.EntityId, citizen.EntityId);
    }
}
