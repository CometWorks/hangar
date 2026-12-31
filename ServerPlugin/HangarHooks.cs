using System;
using System.Collections.Generic;
using Sandbox.Game.Entities;
using VRageMath;

namespace ServerPlugin;

// For other server plugins, which find it by reflection: plugin types share the template's
// namespace, so they can't reference Hangar's directly.
public static class HangarHooks
{
    // Called when a stored grid is about to come back, once its spot is found, with the player's
    // identity id, the admin safe zone the grid was saved in, the one it comes back in (names,
    // empty for none) and its PCU. Returns null to go on, or why it may not, which the player
    // is told. A plugin charging for the load charges here.
    public static Func<long, string, string, int, string> BeforeLoad;

    // Stores grids for a player who may be elsewhere or offline, and removes them from the world,
    // with no cooldown, ownership or safe zone rule (its own zone may be on), and without starting
    // their cooldown. The entry records the admin safe zone at zoneAt. Full: the player has no free
    // slot, nothing changed.
    public static (bool Stored, bool Full, string Error) Store(
        ulong steamId,
        string ownerName,
        IReadOnlyList<MyCubeGrid> grids,
        Vector3D zoneAt
    )
    {
        var storage = Plugin.Instance?.Storage;
        if (storage == null)
            return (false, false, "Hangar is not loaded.");
        var stored = storage.TryStoreFor(
            steamId,
            ownerName,
            grids,
            zoneAt,
            out var full,
            out var error
        );
        return (stored, full, error);
    }

    // Store without blocking the game thread on Hangar's storage, which in a cluster can be a
    // network mount: done gets stored, full and the error on the game thread, once the grids are
    // stored and out of the world or nothing changed. The grids stay in the world until then.
    public static void StoreAsync(
        ulong steamId,
        string ownerName,
        IReadOnlyList<MyCubeGrid> grids,
        Vector3D zoneAt,
        Action<bool, bool, string> done
    )
    {
        var storage = Plugin.Instance?.Storage;
        if (storage == null)
            done(false, false, "Hangar is not loaded.");
        else
            storage.StoreFor(steamId, ownerName, grids, zoneAt, done);
    }

    // StoreAsync for grids the server moves out of the way, not the player: the entry may take a
    // slot past MaxEntriesPerPlayer, so it is never full. The player can't save again until they
    // are under the limit. An entry's block and PCU limits still apply.
    public static void StoreOverLimitAsync(
        ulong steamId,
        string ownerName,
        IReadOnlyList<MyCubeGrid> grids,
        Vector3D zoneAt,
        Action<bool, bool, string> done
    )
    {
        var storage = Plugin.Instance?.Storage;
        if (storage == null)
            done(false, false, "Hangar is not loaded.");
        else
            storage.StoreFor(steamId, ownerName, grids, zoneAt, done, overLimit: true);
    }
}
