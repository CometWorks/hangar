using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Havok;
using PluginSdk.Clustering;
using PluginSdk.Storage;
using Sandbox;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using SpaceEngineers.Game.Entities.Blocks.SafeZone;
using SpaceEngineers.Game.ModAPI;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ObjectBuilders;
using VRageMath;

namespace ServerPlugin;

/// <summary>A command's reply to its player; done: Hangar did what was asked, the text is no refusal</summary>
public delegate void HangarReply(string text, bool done = false);

public sealed class HangarStorage
{
    internal const string BlobDirectoryName = "GridBlobs";
    public const string PluginId = "17C928CE-4645-4E1B-9365-C3C46BFE061D";

    /// <summary>How far in meters a load moves a grid to a free spot, at most</summary>
    public const double FreeSpotReach = 10000;

    /// <summary>Number of leading id characters the list and the save reply show</summary>
    public const int ShownIdLength = 8;

    private readonly Plugin plugin;
    private readonly IHangarStore store;

    // How often a store write is tried again when another process replaced the record meanwhile
    private const int Attempts = 5;

    // Players with a command in progress, game thread only: a second one waits for the first to end
    private readonly Dictionary<ulong, DateTime> busy = new Dictionary<ulong, DateTime>();

    // A command that never ended (an exception in a callback, a handover that never settled) frees
    // its player after this, so no exit path can lock a player out
    private static readonly TimeSpan BusyLimit = TimeSpan.FromMinutes(2);

    // The players told about !hangar undo after a load since this process started
    private readonly HashSet<ulong> reminded = new HashSet<ulong>();

    public HangarStorage(Plugin plugin)
    {
        this.plugin = plugin ?? throw new ArgumentNullException(nameof(plugin));
        if (PluginCluster.IsClusterProcess)
        {
            if (Config.HangarEntries?.Count > 0 || Config.Cooldowns?.Count > 0)
                throw new InvalidDataException(
                    "Legacy Hangar entries and cooldowns must be migrated with their grid blobs before clustered use."
                );
            // The storage service of a cluster on several hosts is reached through the Plugin SDK's
            // shared store (contract 1.2). A cluster without the service keeps the shared directory
            // and its lock files, as before, so nodes on the previous Hangar version can share it.
            var service = !string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("CLUSTER_STORAGE")
            );
#if PLUGIN_SDK_1_2
            store = service
                ? new SharedHangarStore(PluginStorage.GetSharedStore(PluginId))
                : new FileHangarStore(PluginStorage.GetSharedDirectory(PluginId));
#else
            if (service)
                throw new InvalidOperationException(
                    "This cluster has a storage service, which Hangar reaches through Plugin SDK contract 1.2: update Magnetar to 2.4.3.13 or later."
                );
            store = new FileHangarStore(PluginStorage.GetSharedDirectory(PluginId));
#endif
        }
        else
        {
            store = new ConfigHangarStore(plugin);
            Directory.CreateDirectory(Path.Combine(store.Location, BlobDirectoryName));
        }
    }

    private PluginConfig Config => plugin.PluginConfig;

    public string StorageRoot => store.Location;

    /// <summary>
    /// Runs work that uses the store, then hands its result, or what it threw, to then on the game
    /// thread. A cluster's store is the shared directory, which can be a network mount: a file call
    /// there takes round trips, and on a link loss it blocks until the mount times out, so the work
    /// runs on a worker. A plain server's store is the plugin config, which only the game thread
    /// touches, so the work runs in place and answers at once.
    /// </summary>
    private void Run<T>(Func<Task<T>> work, Action<T, Exception> then, bool inPlace = false)
    {
        Task<T> task;
        if (store.Local)
        {
            try
            {
                task = work();
            }
            catch (Exception exception)
            {
                task = Task.FromException<T>(exception);
            }
        }
        else
            task = Task.Run(work);

        // A console caller takes replies only while its command runs, so it waits
        if (inPlace)
            ((IAsyncResult)task).AsyncWaitHandle.WaitOne();

        if (task.IsCompleted)
            Deliver(task, then);
        else
            task.ContinueWith(done =>
                MyAPIGateway.Utilities.InvokeOnGameThread(() => Deliver(done, then))
            );
    }

    // Store work that must land: a forget after a spawn, a save's confirm or take back. Game thread.
    private readonly List<(string What, Func<Task<bool>> Work, int Tries, Action Tried)> retries =
        new();
    private bool retrying;
    private DateTime nextRetryUtc;

    /// <summary>
    /// Runs the work now, and again every <see cref="RetrySeconds"/> until it succeeds. tried is called
    /// once, on the game thread, after the first attempt, whatever came of it.
    /// </summary>
    private void Retry(string what, Func<Task<bool>> work, Action tried = null)
    {
        retries.Insert(0, (what, work, 0, tried));
        nextRetryUtc = DateTime.MinValue;
        PumpRetries();
    }

    private const int RetrySeconds = 10;

    /// <summary>Plugin update, game thread: one retry at a time, on a worker.</summary>
    public void PumpRetries()
    {
        if (retrying || retries.Count == 0 || DateTime.UtcNow < nextRetryUtc)
            return;
        var (what, work, tries, tried) = retries[0];
        retries.RemoveAt(0);
        retrying = true;
        Run(
            work,
            (_, failure) =>
            {
                retrying = false;
                if (failure == null)
                {
                    if (tries > 0)
                        plugin.Log.Info($"Hangar: {what} landed after {tries} retries");
                }
                else
                {
                    plugin.Log.Warning(
                        $"Hangar: {what} failed, retrying in {RetrySeconds} s ({retries.Count + 1} pending): {failure.Message}"
                    );
                    retries.Add((what, work, tries + 1, null));
                    nextRetryUtc = DateTime.UtcNow.AddSeconds(RetrySeconds);
                }
                tried?.Invoke();
                PumpRetries();
            }
        );
    }

    /// <summary>Store work still waiting to land, for the status command</summary>
    public int PendingRetries => retries.Count + (retrying ? 1 : 0);

    /// <summary>
    /// Admin: gives back every claim on the player's entry, so it shows and loads again. For a claim
    /// whose load or save died, before its expiry. Only when the grid is not in the world.
    /// </summary>
    public void ReleaseClaims(
        ulong steamId,
        string entryIdPrefix,
        HangarReply reply,
        bool inPlace = false
    ) =>
        Run(
            async () =>
            {
                for (var attempt = 0; attempt < Attempts; attempt++)
                {
                    var state = await store.ReadPlayer(steamId);
                    var ids = state
                        .Entries.Where(entry =>
                            entry.Id.StartsWith(entryIdPrefix, StringComparison.OrdinalIgnoreCase)
                        )
                        .Select(entry => entry.Id)
                        .ToList();
                    if (ids.Count != 1)
                        return ids.Count == 0
                            ? $"No entry {entryIdPrefix} of {steamId}."
                            : $"{ids.Count} entries start with {entryIdPrefix}, give more of the id.";
                    var released = state.Claims.RemoveAll(claim => claim.EntryId == ids[0]);
                    if (released == 0)
                        return $"Entry {ids[0]} of {steamId} has no claim.";
                    if (await store.ReplacePlayer(steamId, state))
                    {
                        plugin.Log.Warning(
                            $"Hangar: claim on {ids[0]} of {steamId} released by an admin"
                        );
                        return $"Released {released} claim(s) on {ids[0]} of {steamId}.";
                    }
                }
                return "Hangar is busy, try again in a moment.";
            },
            (text, failure) =>
                reply(failure == null ? text : "Hangar storage failed: " + failure.Message),
            inPlace
        );

    private void Deliver<T>(Task<T> task, Action<T, Exception> then)
    {
        try
        {
            if (task.Status == TaskStatus.RanToCompletion)
                then(task.Result, null);
            else
                then(default, task.Exception?.GetBaseException() ?? new TaskCanceledException());
        }
        catch (Exception exception)
        {
            plugin.Log.Error(exception, "Hangar: a storage callback failed");
        }
    }

    // Starts a player's command, or says why not. End(steamId) ends it.
    private bool Begin(ulong steamId, out string error)
    {
        var now = DateTime.UtcNow;
        if (busy.TryGetValue(steamId, out var since))
        {
            if (now - since < BusyLimit)
            {
                error =
                    "Hangar is still busy with your last command, try again when it has answered.";
                return false;
            }
            plugin.Log.Warning(
                $"Hangar: the command of {steamId} from {since:O} never ended, freeing it"
            );
        }
        busy[steamId] = now;
        error = null;
        return true;
    }

    private void End(ulong steamId) => busy.Remove(steamId);

    // Ends the player's command with a reply, and logs what the store threw
    private void Finish(
        ulong steamId,
        HangarReply reply,
        string text,
        Exception failure,
        bool done = false
    )
    {
        End(steamId);
        if (failure != null)
        {
            plugin.Log.Error(failure, "Hangar storage failed");
            text = "Hangar storage failed, try again in a moment.";
            done = false;
        }
        reply(text, done);
    }

    // The entries the player sees, oldest first: their own, less those a load has claimed
    private static List<HangarEntry> Visible(HangarPlayerState state, ulong steamId)
    {
        var owner = steamId.ToString(CultureInfo.InvariantCulture);
        var now = DateTimeOffset.UtcNow;
        var claimed = new HashSet<string>(
            state.Claims.Where(claim => claim.Live(now)).Select(claim => claim.EntryId)
        );
        return state
            .Entries.Where(entry =>
                entry.Scope == HangarEntryScope.Player
                && string.Equals(entry.OwnerId, owner, StringComparison.OrdinalIgnoreCase)
                && !claimed.Contains(entry.Id)
            )
            .OrderBy(entry => ParseDate(entry.SavedUtc))
            .ToList();
    }

    // Drops the claims of loads that died halfway, before a record is written back
    private static void Prune(HangarPlayerState state)
    {
        var now = DateTimeOffset.UtcNow;
        state.Claims.RemoveAll(claim => !claim.Live(now));
    }

    /// <summary>The player's entries, oldest first, then an error or null, on the game thread</summary>
    public void ListPlayerEntries(ulong steamId, Action<IReadOnlyList<HangarEntry>, string> done)
    {
        Run(
            async () => Visible(await store.ReadPlayer(steamId), steamId),
            (entries, failure) =>
            {
                if (failure != null)
                    plugin.Log.Error(failure, "Hangar storage failed");
                done(
                    entries ?? new List<HangarEntry>(),
                    failure == null ? null : "Hangar storage failed, try again in a moment."
                );
            }
        );
    }

    /// <summary>
    /// An entry's grids as the bytes of its .sbc file, by the entry's BlobPath; null when the blob
    /// is gone. For other plugins, which reach it by reflection: the blobs are files under
    /// <see cref="StorageRoot"/> only without a storage service. Any thread; the task ends on a
    /// worker and faults when the storage can't be reached.
    /// </summary>
    public Task<byte[]> ReadBlob(string blobPath) => Task.Run(() => store.GetBlob(blobPath));

    /// <summary>The number of stored entries and of cooldowns, for the status command</summary>
    public void Counts(
        Action<(int Entries, int Cooldowns), Exception> done,
        bool inPlace = false
    ) => Run(() => store.Counts(), done, inPlace);

    // A save taken on the game thread: the grids' object builders and their entry, for the store
    private sealed class Snapshot
    {
        public ulong SteamId;
        public List<MyCubeGrid> Grids;
        public MyObjectBuilder_Definitions Definitions;
        public HangarEntry Entry;

        // The save's claim on its own entry, given back once the grids have left the world
        public string Token = Guid.NewGuid().ToString("N");

        // A player's own save: its cooldown starts when the whole save has succeeded (Confirm)
        public bool PlayerRules;
    }

    /// <summary>
    /// Saves the grid the player looks at or names, and replies on the game thread. The grids are
    /// taken on the game thread; the store is read and written on a worker in a cluster.
    /// </summary>
    public void SavePlayerGrid(
        ulong steamId,
        long identityId,
        string ownerName,
        MyCharacter character,
        string gridNameOrEntityId,
        HangarReply reply
    )
    {
        if (!Config.Enabled)
        {
            reply("Hangar is disabled.");
            return;
        }

        if (character == null)
        {
            reply("Stand near a grid or look at the grid you want to save.");
            return;
        }

        if (!Begin(steamId, out var error))
        {
            reply(error);
            return;
        }

        // A first look, so that a full hangar or a cooldown takes no pilot out
        Run(
            () => store.ReadPlayer(steamId),
            (state, failure) =>
            {
                if (failure != null)
                {
                    Finish(steamId, reply, null, failure);
                    return;
                }

                var snapshot = TakePlayerSnapshot(
                    steamId,
                    identityId,
                    ownerName,
                    character,
                    gridNameOrEntityId,
                    state,
                    out error
                );
                var removes = Config.RemoveOriginalOnSave;
                if (snapshot == null || removes && !StoresInFlight.Take(snapshot.Grids, out error))
                {
                    Finish(steamId, reply, error, null);
                    return;
                }

                Run(
                    () => Store(snapshot, playerRules: true),
                    (stored, storeFailure) =>
                    {
                        var entry = snapshot.Entry;
                        var saved =
                            $"Saved {entry.GridName} to hangar as {entry.Id.Substring(0, ShownIdLength)}.";
                        if (storeFailure != null || stored.Error != null || !removes)
                        {
                            if (removes)
                                StoresInFlight.Release(snapshot.Grids);
                            if (storeFailure != null)
                                Settle(snapshot, kept: true);
                            if (stored?.Error == null && storeFailure == null)
                                Settle(
                                    snapshot,
                                    kept: false,
                                    () => Finish(steamId, reply, saved, null, done: true)
                                );
                            else
                                Finish(steamId, reply, stored?.Error ?? saved, storeFailure);
                            return;
                        }
                        Land(
                            snapshot,
                            landed => Finish(steamId, reply, landed ? saved : Moved, null, landed)
                        );
                    }
                );
            }
        );
    }

    private Snapshot TakePlayerSnapshot(
        ulong steamId,
        long identityId,
        string ownerName,
        MyCharacter character,
        string gridNameOrEntityId,
        HangarPlayerState state,
        out string error
    )
    {
        if (Full(state, steamId, out error) || !CheckSaveCooldown(state, out error))
            return null;

        if (character.MarkedForClose || character.Closed)
        {
            error = "Player character not found.";
            return null;
        }

        if (
            !GridFinder.TryFind(
                gridNameOrEntityId,
                character,
                Config.IncludeConnectedGrids,
                out var grids
            )
        )
        {
            error = string.IsNullOrWhiteSpace(gridNameOrEntityId)
                ? "No grid found in your line of sight."
                : $"Grid not found: {gridNameOrEntityId}";
            return null;
        }

        var mainGrid = GridFinder.BiggestGrid(grids);
        if (Config.RequireMajorityOwnership && !HasMajorityOwnership(mainGrid, identityId))
        {
            error = "You must own the majority of functional blocks on the main grid.";
            return null;
        }

        if (SafeZoneOn(grids, out error))
            return null;

        var bounds = BoundingBoxD.CreateInvalid();
        foreach (var grid in grids)
            bounds.Include(grid.PositionComp.WorldAABB);
        if (EnemyNear(identityId, BoundingSphereD.CreateFromBoundingBox(bounds)))
        {
            error =
                $"An enemy is within {Config.EnemyBlocksSaveKilometers:0.##} km of {mainGrid.DisplayName}: it can't go into the hangar now.";
            return null;
        }

        var zone = AdminZoneAt(bounds.Center);
        if (Config.AdminSafeZonesOnly && zone == null)
        {
            error = "You can only save grids inside a station's safe zone.";
            return null;
        }

        var snapshot = TakeSnapshot(steamId, ownerName, grids, zone, out error);
        if (snapshot != null)
            snapshot.PlayerRules = true;
        return snapshot;
    }

    // Whether a safe zone block on the grids has its zone switched on: no player takes a protected
    // station out of the world. The switch counts, as the terminal shows it, so a zone that is still
    // starting or waits for power does too; the game switches it off itself when the block runs out
    // of zone chips or power. A zone the grids are merely inside of doesn't count.
    private static bool SafeZoneOn(IEnumerable<MyCubeGrid> grids, out string error)
    {
        var block = grids
            .SelectMany(grid => grid.GetFatBlocks<MySafeZoneBlock>())
            .FirstOrDefault(zone => ((IMySafeZoneBlock)zone).IsSafeZoneEnabled());
        error =
            block == null
                ? null
                : $"{block.CubeGrid.DisplayName} can't go into the hangar while its safe zone is on. Turn it off at the block \"{block.CustomName}\", then try again.";
        return block != null;
    }

    // Whether an online enemy player is within EnemyBlocksSaveKilometers of the grids' sphere.
    // ponytail: this node's players only; a cluster broadcast like GridSpheres' if fights across a
    // partition border turn out to matter.
    private bool EnemyNear(long identityId, BoundingSphereD sphere)
    {
        if (Config.EnemyBlocksSaveKilometers <= 0)
            return false;

        var reach = sphere.Radius + Config.EnemyBlocksSaveKilometers * 1000;
        foreach (var player in MySession.Static.Players.GetOnlinePlayers())
        {
            if (player.IsBot || player.Identity == null)
                continue;

            // The character, or what it controls: a cockpit, a turret, a remote-controlled drone
            var entity = player.Controller?.ControlledEntity?.Entity;
            if (
                entity == null
                || entity.Closed
                || entity.MarkedForClose
                || entity is MyCharacter { IsDead: true }
            )
                continue;

            if (
                MyIDModule.GetRelationPlayerPlayer(identityId, player.Identity.IdentityId)
                != MyRelationsBetweenPlayers.Enemies
            )
                continue;

            var distance = Vector3D.Distance(entity.PositionComp.GetPosition(), sphere.Center);
            if (distance <= reach)
                return true;
        }

        return false;
    }

    // Whether the player's slots are all taken; claimed entries still take one
    private bool Full(HangarPlayerState state, ulong steamId, out string error)
    {
        var owner = steamId.ToString(CultureInfo.InvariantCulture);
        var count = state.Entries.Count(entry =>
            entry.Scope == HangarEntryScope.Player
            && string.Equals(entry.OwnerId, owner, StringComparison.OrdinalIgnoreCase)
        );
        error =
            Config.MaxEntriesPerPlayer > 0 && count >= Config.MaxEntriesPerPlayer
                ? $"Hangar is full. Limit: {Config.MaxEntriesPerPlayer}."
                : null;
        return error != null;
    }

    // The grids' object builders and their entry, or null and why not when they break a limit
    private Snapshot TakeSnapshot(
        ulong steamId,
        string ownerName,
        IReadOnlyList<MyCubeGrid> grids,
        MySafeZone zone,
        out string error
    )
    {
        error = null;
        var blocks = grids.Sum(grid => grid.BlocksCount);
        var pcu = grids.Sum(grid => grid.BlocksPCU);
        if (Config.MaxBlocksPerEntry > 0 && blocks > Config.MaxBlocksPerEntry)
        {
            error = $"Grid is too large: {blocks} blocks, limit {Config.MaxBlocksPerEntry}.";
            return null;
        }

        if (Config.MaxPcuPerEntry > 0 && pcu > Config.MaxPcuPerEntry)
        {
            error = $"Grid is too expensive: {pcu} PCU, limit {Config.MaxPcuPerEntry}.";
            return null;
        }

        var mainGrid = GridFinder.BiggestGrid(grids);
        var id = Guid.NewGuid().ToString("N");
        var position = mainGrid.PositionComp.GetPosition();
        return new Snapshot
        {
            SteamId = steamId,
            Grids = grids.ToList(),
            Definitions = GridSerializer.Snapshot(mainGrid.DisplayName, grids),
            Entry = new HangarEntry
            {
                Id = id,
                Scope = HangarEntryScope.Player,
                OwnerId = steamId.ToString(CultureInfo.InvariantCulture),
                OwnerName = ownerName ?? "",
                GridName = mainGrid.DisplayName ?? id,
                BlobPath = string.Join(
                    "/",
                    BlobDirectoryName,
                    steamId.ToString(CultureInfo.InvariantCulture),
                    id + ".sbc"
                ),
                SavedUtc = DateTimeOffset.UtcNow.ToString("O"),
                GridKind = GetKind(grids),
                Pcu = pcu,
                Blocks = blocks,
                GridCount = grids.Count,
                StaticGridCount = grids.Count(grid => grid.IsStatic),
                LargeGridCount = grids.Count(grid =>
                    grid.GridSizeEnum == MyCubeSize.Large && !grid.IsStatic
                ),
                SmallGridCount = grids.Count(grid => grid.GridSizeEnum == MyCubeSize.Small),
                OriginalX = position.X,
                OriginalY = position.Y,
                OriginalZ = position.Z,
                Zone = ZoneName(zone),
                Description = "",
            },
        };
    }

    private sealed class Stored
    {
        public string Error;
        public bool Full;
    }

    /// <summary>
    /// The store side of a save: the blob, then the entry added to the player's record over the
    /// version it read, with the slot check and, for a player's own save, the cooldown. The blob
    /// goes again when the entry can't be added. The entry is claimed by the save, so no load sees
    /// it while the grids are still in the world: <see cref="Confirm"/> gives the claim back once
    /// they left, <see cref="Unstore"/> takes the entry out when they stay.
    /// </summary>
    private async Task<Stored> Store(
        Snapshot snapshot,
        bool playerRules,
        bool overLimit = false,
        string undoing = null
    )
    {
        var steamId = snapshot.SteamId;
        var entry = snapshot.Entry;
        var blob = GridSerializer.Write(snapshot.Definitions);
        if (blob == null)
            return new Stored { Error = "Failed to write grid data." };
        await store.PutBlob(entry.BlobPath, blob);
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var state = await store.ReadPlayer(steamId);
            Prune(state);
            // An undo takes its load's place in the record once, wherever it runs
            if (undoing != null)
            {
                if (state.LastLoad?.Token != undoing)
                {
                    await store.DeleteBlob(entry.BlobPath);
                    return new Stored { Error = "That load was undone already." };
                }
                state.LastLoad = null;
            }
            string error = null;
            var full = !overLimit && Full(state, steamId, out error);
            if (full || playerRules && !CheckSaveCooldown(state, out error))
            {
                await store.DeleteBlob(entry.BlobPath);
                return new Stored { Error = error, Full = full };
            }

            state.Entries.Add(entry);
            state.Claims.Add(
                new HangarClaim
                {
                    EntryId = entry.Id,
                    Token = snapshot.Token,
                    Utc = DateTimeOffset.UtcNow.ToString("O"),
                }
            );
            if (await store.ReplacePlayer(steamId, state))
                return new Stored();
        }
        await store.DeleteBlob(entry.BlobPath);
        return new Stored { Error = "Hangar is busy, try again in a moment." };
    }

    private static void Close(IEnumerable<MyCubeGrid> grids)
    {
        foreach (var grid in grids)
        {
            if (!grid.MarkedForClose && !grid.Closed)
                grid.Close();
        }
    }

    /// <summary>
    /// For another plugin, see <see cref="HangarHooks.Store"/>: the rules that are the player's own to
    /// keep don't apply, as they didn't ask for this. It takes a slot and fits an entry's limits, and
    /// the grids always leave the world. Full: there is no free slot. Blocks the game thread on the
    /// store; <see cref="StoreFor"/> doesn't.
    /// </summary>
    public bool TryStoreFor(
        ulong steamId,
        string ownerName,
        IReadOnlyList<MyCubeGrid> grids,
        Vector3D zoneAt,
        out bool full,
        out string error
    )
    {
        full = false;
        if (!Config.Enabled)
        {
            error = "Hangar is disabled.";
            return false;
        }

        var snapshot = TakeSnapshot(steamId, ownerName, grids, AdminZoneAt(zoneAt), out error);
        if (snapshot == null || !StoresInFlight.Take(grids, out error))
            return false;
        StoresInFlight.Release(grids);

        Stored stored;
        try
        {
            stored = Store(snapshot, playerRules: false).GetAwaiter().GetResult();
        }
        catch
        {
            Settle(snapshot, kept: true);
            throw;
        }
        full = stored.Full;
        error = stored.Error;
        if (error != null)
            return false;

        Close(grids);
        try
        {
            Confirm(snapshot).GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            plugin.Log.Warning(
                $"Hangar: confirm of entry {snapshot.Entry.Id} failed: {exception.Message}"
            );
            Settle(snapshot, kept: false);
        }
        return true;
    }

    /// <summary>
    /// <see cref="TryStoreFor"/> with the store on a worker in a cluster: done gets stored, full and
    /// the error on the game thread, and the grids leave the world just before that. With overLimit
    /// the entry may take a slot past MaxEntriesPerPlayer.
    /// </summary>
    public void StoreFor(
        ulong steamId,
        string ownerName,
        IReadOnlyList<MyCubeGrid> grids,
        Vector3D zoneAt,
        Action<bool, bool, string> done,
        bool overLimit = false
    )
    {
        if (!Config.Enabled)
        {
            done(false, false, "Hangar is disabled.");
            return;
        }

        var snapshot = TakeSnapshot(steamId, ownerName, grids, AdminZoneAt(zoneAt), out var error);
        if (snapshot == null || !StoresInFlight.Take(grids, out error, automatic: overLimit))
        {
            done(false, false, error);
            return;
        }

        Run(
            () => Store(snapshot, playerRules: false, overLimit),
            (stored, failure) =>
            {
                if (failure != null || stored.Error != null)
                {
                    StoresInFlight.Release(snapshot.Grids);
                    if (failure != null)
                    {
                        plugin.Log.Error(failure, "Hangar storage failed");
                        Settle(snapshot, kept: true);
                    }
                    done(false, stored?.Full ?? false, failure?.Message ?? stored.Error);
                    return;
                }
                Land(snapshot, landed => done(landed, false, landed ? null : Moved));
            }
        );
    }

    private const string Moved =
        "The grid moved or changed while it was being stored, so it stays.";

    // Closes the stored grids, or, when they moved or changed meanwhile, takes their entry back out
    private void Land(Snapshot snapshot, Action<bool> landed)
    {
        StoresInFlight.Land(
            snapshot.Grids,
            closed =>
            {
                if (!closed)
                    plugin.Log.Info(
                        $"Hangar: '{snapshot.Entry.GridName}' of {snapshot.SteamId} moved or changed during its store, taking the entry back"
                    );
                Settle(snapshot, kept: !closed, () => landed(closed));
            }
        );
    }

    /// <summary>
    /// Ends a save's claim on its entry: the grids left the world, so the entry shows
    /// (<see cref="Confirm"/>), or they stayed, so it goes (<see cref="Unstore"/>). A store that threw
    /// may have written the entry or not; it goes too, if it is there. Retried until it lands
    /// (<see cref="Retry"/>): meanwhile the claim hides the entry, and only a node stop before it lands
    /// leaves the claim to expire.
    /// </summary>
    private void Settle(Snapshot snapshot, bool kept, Action tried = null) =>
        Retry(
            $"{(kept ? "take back" : "confirm")} entry {snapshot.Entry.Id} of {snapshot.SteamId}",
            kept ? () => Unstore(snapshot) : () => Confirm(snapshot),
            tried
        );

    // Gives a save's claim back: its entry shows
    private async Task<bool> Confirm(Snapshot snapshot)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var state = await store.ReadPlayer(snapshot.SteamId);
            Prune(state);
            if (state.Claims.RemoveAll(claim => claim.Token == snapshot.Token) == 0)
                return true;
            // The save succeeded: stored, and the grids out of the world (or kept by the config).
            // Only now does the player's cooldown start; no failure before this point starts it.
            if (snapshot.PlayerRules)
                state.LastSaveUtc = DateTimeOffset.UtcNow.ToString("O");
            if (await store.ReplacePlayer(snapshot.SteamId, state))
                return true;
        }
        throw new IOException("the record kept changing");
    }

    // Removes a stored entry and its blob again
    private async Task<bool> Unstore(Snapshot snapshot)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var state = await store.ReadPlayer(snapshot.SteamId);
            Prune(state);
            state.Claims.RemoveAll(claim => claim.Token == snapshot.Token);
            if (state.Entries.RemoveAll(entry => entry.Id == snapshot.Entry.Id) == 0)
                break;
            if (await store.ReplacePlayer(snapshot.SteamId, state))
                break;
            if (attempt == Attempts - 1)
                throw new IOException("the record kept changing");
        }
        await store.DeleteBlob(snapshot.Entry.BlobPath);
        return true;
    }

    // What the first part of a load got: the claimed entry and its grids, or why not
    private sealed class Fetched
    {
        public HangarEntry Entry;
        public string Token;
        public List<MyObjectBuilder_CubeGrid> Grids;
        public string Error;
    }

    /// <summary>
    /// Loads a stored grid and replies on the game thread. On a worker in a cluster, the entry is
    /// claimed in the player's record, so no other load anywhere can take it, and its blob read; the
    /// grids are placed and spawned on the game thread; then the entry and its blob are removed on a
    /// worker again. A load that stops before the spawn gives the claim back.
    /// </summary>
    public void LoadPlayerGrid(
        ulong steamId,
        long identityId,
        MyCharacter character,
        string selector,
        bool nearPlayer,
        IReadOnlyList<BoundingSphereD> spheres,
        HangarReply reply
    )
    {
        if (!Config.Enabled)
        {
            reply("Hangar is disabled.");
            return;
        }

        if (Config.AdminSafeZonesOnly)
        {
            var at = character == null ? null : AdminZoneAt(character.PositionComp.GetPosition());
            if (at == null)
            {
                reply("You can only load grids inside a station's safe zone.");
                return;
            }
        }

        if (!Begin(steamId, out var error))
        {
            reply(error);
            return;
        }

        Run(
            () => Claim(steamId, selector),
            (fetched, failure) =>
            {
                if (failure != null || fetched.Error != null)
                {
                    Finish(steamId, reply, fetched?.Error, failure);
                    return;
                }

                var entry = fetched.Entry;
                var savedAt = WorldMatrix(fetched.Grids[0]).Translation;
                if (
                    !Place(
                        identityId,
                        character,
                        entry,
                        fetched.Grids,
                        nearPlayer,
                        spheres,
                        out var moved,
                        out error
                    )
                )
                {
                    Run(
                        () => Release(steamId, fetched.Token),
                        (_, releaseFailure) =>
                        {
                            if (releaseFailure != null)
                                plugin.Log.Error(
                                    releaseFailure,
                                    $"Hangar could not give back the claim on {entry.Id} of {steamId}"
                                );
                            Finish(steamId, reply, error, null);
                        }
                    );
                    return;
                }

                var shift = WorldMatrix(fetched.Grids[0]).Translation - savedAt;
                MyEntities.RemapObjectBuilderCollection(fetched.Grids);
                foreach (var grid in fetched.Grids)
                {
                    grid.PersistentFlags |= MyPersistentEntityFlags2.InScene;
                    MyEntities.CreateFromObjectBuilderAndAdd(grid, true);
                }

                var text =
                    moved > 0
                        ? $"Loaded {entry.GridName} from hangar, {moved:0} m from where it was saved as that spot is taken."
                        : $"Loaded {entry.GridName} from hangar.";
                var undo =
                    Config.LoadUndoSeconds > 0
                        ? new HangarLastLoad
                        {
                            Token = fetched.Token,
                            GridName = entry.GridName,
                            Base = fetched.Grids.Any(grid => grid.IsStatic),
                            Utc = DateTimeOffset.UtcNow.ToString("O"),
                            Zone = entry.Zone ?? "",
                            GridIds = fetched.Grids.Select(grid => grid.EntityId).ToList(),
                            MovedX = shift.X,
                            MovedY = shift.Y,
                            MovedZ = shift.Z,
                        }
                        : null;
                // The grid is out and the claim keeps the entry from loading again: the forget is
                // retried until it lands
                Retry(
                    $"forget loaded entry {entry.Id} of {steamId}",
                    () => Forget(steamId, entry, fetched.Token, undo)
                );
                Finish(steamId, reply, text, null, done: true);
                if (undo != null && UndoAllowed(undo) && reminded.Add(steamId))
                    reply(
                        $"If {entry.GridName} came back wrong, !hangar undo puts it back into your hangar, at the spot it was saved, for the next {Span(Config.LoadUndoSeconds)}.",
                        done: true
                    );
            }
        );
    }

    // Claims the entry the selector picks and reads its grids
    private async Task<Fetched> Claim(ulong steamId, string selector)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var state = await store.ReadPlayer(steamId);
            Prune(state);
            if (!CheckLoadCooldown(state, out var cooldown))
                return new Fetched { Error = cooldown };
            if (
                !TryResolvePlayerEntry(
                    Visible(state, steamId),
                    selector,
                    out var entry,
                    out var error
                )
            )
                return new Fetched { Error = error };

            var token = Guid.NewGuid().ToString("N");
            state.Claims.Add(
                new HangarClaim
                {
                    EntryId = entry.Id,
                    Token = token,
                    Utc = DateTimeOffset.UtcNow.ToString("O"),
                }
            );
            if (!await store.ReplacePlayer(steamId, state))
                continue;

            var blob = await store.GetBlob(entry.BlobPath);
            if (blob == null || !GridSerializer.Load(blob, out var grids))
            {
                await Release(steamId, token);
                return new Fetched { Error = "Stored grid data is missing or unreadable." };
            }
            return new Fetched
            {
                Entry = entry,
                Token = token,
                Grids = grids,
            };
        }
        return new Fetched { Error = "Hangar is busy, try again in a moment." };
    }

    // Gives a claim back: the load stopped before the spawn
    private async Task<bool> Release(ulong steamId, string token)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var state = await store.ReadPlayer(steamId);
            Prune(state);
            if (state.Claims.RemoveAll(claim => claim.Token == token) == 0)
                return false;
            if (await store.ReplacePlayer(steamId, state))
                return true;
        }
        throw new IOException("The player's record kept changing");
    }

    // Removes a loaded entry with its claim, then its blob, and keeps the load for its undo
    private async Task<bool> Forget(
        ulong steamId,
        HangarEntry entry,
        string token,
        HangarLastLoad undo
    )
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var state = await store.ReadPlayer(steamId);
            Prune(state);
            state.Claims.RemoveAll(claim => claim.Token == token);
            state.LastLoad = undo;
            // The grid is out: only now does the load cooldown start
            state.LastLoadUtc = DateTimeOffset.UtcNow.ToString("O");
            var id = entry.Id;
            if (state.Entries.RemoveAll(e => e.Id == id) == 0)
                plugin.Log.Warning($"Hangar entry {id} of {steamId} was gone already");
            if (await store.ReplacePlayer(steamId, state))
            {
                await store.DeleteBlob(entry.BlobPath);
                return true;
            }
        }
        throw new IOException("The player's record kept changing");
    }

    // Where the grids come back: moves them, then asks the BeforeLoad hook. Game thread.
    private bool Place(
        long identityId,
        MyCharacter character,
        HangarEntry entry,
        List<MyObjectBuilder_CubeGrid> grids,
        bool nearPlayer,
        IReadOnlyList<BoundingSphereD> spheres,
        out double moved,
        out string error
    )
    {
        moved = 0;
        error = null;
        // The spheres of the other grids around its saved spot, from every cluster node, for a load
        // at its original position. LoadClearOfGridSpheres also keeps it out of them.
        var clearOfSpheres = spheres != null && Config.LoadClearOfGridSpheres;
        if (character != null && (character.MarkedForClose || character.Closed))
            character = null;

        MySafeZone zone = null;
        if (Config.AdminSafeZonesOnly)
        {
            zone = character == null ? null : AdminZoneAt(character.PositionComp.GetPosition());
            if (zone == null)
            {
                error = "You can only load grids inside a station's safe zone.";
                return false;
            }
        }

        if (Config.TransferOwnershipOnLoad)
            GridSerializer.TransferOwnership(grids, identityId);

        // In a zone the grid goes back where it was when it was saved there, else near the player
        var near =
            zone != null
                ? nearPlayer || entry.Zone != ZoneName(zone)
                : nearPlayer || Config.DefaultLoadMode == HangarLoadMode.NearPlayer;
        if (near)
        {
            if (character == null)
            {
                error = "A player character is required for near-player load.";
                return false;
            }

            MoveNearCharacter(grids, character);
        }

        if (zone != null)
            MoveInside(zone, grids);

        var isBase = grids.Any(grid => grid.IsStatic);
        var ignoreTerrain = isBase
            ? Config.StaticLoadIgnoresTerrain
            : Config.DynamicLoadIgnoresTerrain;
        // Only a load at its original position may stay where it was saved, whatever is there
        var movesAside =
            near
            || zone != null
            || (isBase ? Config.StaticLoadMovesAside : Config.DynamicLoadMovesAside);
        if (
            movesAside
            && !(
                clearOfSpheres || ignoreTerrain
                    ? TryMoveClearOfGrids(
                        grids,
                        clearOfSpheres ? spheres : Array.Empty<BoundingSphereD>(),
                        ignoreTerrain,
                        out moved
                    )
                    : TryMoveToFreeSpace(grids, zone != null)
            )
        )
        {
            error = $"No free space to load {entry.GridName}. Clear the spot or load it elsewhere.";
            return false;
        }

        // A grid never comes back inside another one, wherever it was put
        if (InTheWay(grids, spheres))
        {
            error =
                $"{entry.GridName} stays in your hangar: another grid is in the way where it would come back. Move that grid and load it again.";
            return false;
        }

        var bounds = Bounds(grids);
        if (zone != null && zone.Containment(ref bounds) != ContainmentType.Contains)
        {
            error =
                $"No free space for {entry.GridName} inside {ZoneName(zone)}. Clear some room or load it elsewhere.";
            return false;
        }

        // Moved off its spot by a sphere it hasn't changed zones: only the near-player load does
        var backIn = clearOfSpheres
            ? entry.Zone ?? ""
            : ZoneName(zone ?? AdminZoneAt(bounds.Center));
        return AllowLoad(identityId, entry, backIn, out error);
    }

    // Whether !hangar undo would take this load back, as far as the options and its kind go
    private bool UndoAllowed(HangarLastLoad load) =>
        Config.LoadUndoSeconds > 0 && Config.StaticLoadIgnoresTerrain && load.Base;

    /// <summary>
    /// <c>!hangar undo</c>: puts the grids of the player's latest load back into the hangar, at the
    /// spot they were saved, within LoadUndoSeconds of the load, and replies on the game thread. They
    /// go as they are now, moved back by what the load moved them, so nothing taken out of them since
    /// comes back twice. Like a save it takes no cooldown and may take a slot past the limit.
    /// </summary>
    public void UndoLoad(ulong steamId, string ownerName, HangarReply reply)
    {
        if (!Config.Enabled)
        {
            reply("Hangar is disabled.");
            return;
        }

        // Undo is for a base that went into the ground or was moved off its spot by mistake
        if (Config.LoadUndoSeconds <= 0 || !Config.StaticLoadIgnoresTerrain)
        {
            reply("Undo is off on this server.");
            return;
        }

        if (!Begin(steamId, out var error))
        {
            reply(error);
            return;
        }

        Run(
            () => store.ReadPlayer(steamId),
            (state, failure) =>
            {
                if (failure != null)
                {
                    Finish(steamId, reply, null, failure);
                    return;
                }

                var last = state.LastLoad;
                if (last == null)
                {
                    Finish(steamId, reply, "There is no load to undo.", null);
                    return;
                }

                if (!last.Base)
                {
                    Finish(
                        steamId,
                        reply,
                        $"Only the load of a base can be undone, and {last.GridName} is a ship.",
                        null
                    );
                    return;
                }

                if (
                    DateTimeOffset.UtcNow - ParseDate(last.Utc)
                    > TimeSpan.FromSeconds(Config.LoadUndoSeconds)
                )
                {
                    Finish(
                        steamId,
                        reply,
                        $"Too late to undo the load of {last.GridName}: undo works for {Span(Config.LoadUndoSeconds)} after a load.",
                        null
                    );
                    return;
                }

                var grids = last
                    .GridIds.Select(id =>
                        MyEntities.TryGetEntityById(id, out var entity)
                            ? entity as MyCubeGrid
                            : null
                    )
                    .ToList();
                if (grids.Count == 0 || grids.Any(grid => grid == null || grid.MarkedForClose))
                {
                    Finish(
                        steamId,
                        reply,
                        $"{last.GridName} is not all here as it was loaded, so its load can't be undone.",
                        null
                    );
                    return;
                }

                var snapshot = SafeZoneOn(grids, out error)
                    ? null
                    : TakeSnapshot(steamId, ownerName, grids, null, out error);
                if (snapshot == null || !StoresInFlight.Take(snapshot.Grids, out error))
                {
                    Finish(steamId, reply, error, null);
                    return;
                }

                var back = -new Vector3D(last.MovedX, last.MovedY, last.MovedZ);
                Shift(snapshot.Definitions.ShipBlueprints[0].CubeGrids, back);
                snapshot.Entry.OriginalX += back.X;
                snapshot.Entry.OriginalY += back.Y;
                snapshot.Entry.OriginalZ += back.Z;
                snapshot.Entry.Zone = last.Zone ?? "";

                Run(
                    () => Store(snapshot, playerRules: false, overLimit: true, last.Token),
                    (stored, storeFailure) =>
                    {
                        if (storeFailure != null || stored.Error != null)
                        {
                            StoresInFlight.Release(snapshot.Grids);
                            if (storeFailure != null)
                                Settle(snapshot, kept: true);
                            Finish(steamId, reply, stored?.Error, storeFailure);
                            return;
                        }
                        Land(
                            snapshot,
                            landed =>
                                Finish(
                                    steamId,
                                    reply,
                                    landed
                                        ? $"Undone: {last.GridName} is back in your hangar, at the spot it was saved."
                                        : Moved,
                                    null,
                                    landed
                                )
                        );
                    }
                );
            }
        );
    }

    /// <summary>Deletes a stored entry and its blob, and replies on the game thread</summary>
    public void RemovePlayerEntry(ulong steamId, string selector, HangarReply reply)
    {
        if (!Begin(steamId, out var error))
        {
            reply(error);
            return;
        }

        Run(
            async () =>
            {
                for (var attempt = 0; attempt < Attempts; attempt++)
                {
                    var state = await store.ReadPlayer(steamId);
                    Prune(state);
                    if (
                        !TryResolvePlayerEntry(
                            Visible(state, steamId),
                            selector,
                            out var entry,
                            out var why
                        )
                    )
                        return (why, false);
                    var id = entry.Id;
                    state.Entries.RemoveAll(e => e.Id == id);
                    if (!await store.ReplacePlayer(steamId, state))
                        continue;
                    await store.DeleteBlob(entry.BlobPath);
                    return ($"Removed {entry.GridName} from hangar.", true);
                }
                return ("Hangar is busy, try again in a moment.", false);
            },
            (result, failure) => Finish(steamId, reply, result.Item1, failure, result.Item2)
        );
    }

    public string Describe(HangarEntry entry, int index)
    {
        return $"{index}. {entry.GridName} [{entry.Id.Substring(0, Math.Min(ShownIdLength, entry.Id.Length))}] "
            + $"{entry.GridCount} grids, {entry.Blocks} blocks, {entry.Pcu} PCU, saved {FormatDate(entry.SavedUtc)}"
            + (string.IsNullOrEmpty(entry.Zone) ? "" : $" in {entry.Zone}");
    }

    public IEnumerable<string> DescribeDetails(HangarEntry entry)
    {
        yield return $"id: {entry.Id}";
        yield return $"name: {entry.GridName}";
        yield return $"owner: {entry.OwnerName} ({entry.OwnerId})";
        yield return $"saved_utc: {entry.SavedUtc}";
        yield return $"kind: {entry.GridKind}";
        yield return $"grids: {entry.GridCount} total, {entry.StaticGridCount} static, {entry.LargeGridCount} large, {entry.SmallGridCount} small";
        yield return $"blocks: {entry.Blocks}";
        yield return $"pcu: {entry.Pcu}";
        yield return $"blob: {entry.BlobPath}";
        yield return $"original_position: {entry.OriginalX:0.##}, {entry.OriginalY:0.##}, {entry.OriginalZ:0.##}";
        yield return $"zone: {entry.Zone}";
    }

    public static bool TryResolvePlayerEntry(
        IReadOnlyList<HangarEntry> entries,
        string selector,
        out HangarEntry entry,
        out string error
    )
    {
        entry = default;
        error = null;

        if (entries.Count == 0)
        {
            error = "Your hangar is empty.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(selector))
        {
            if (entries.Count == 1)
            {
                entry = entries[0];
                return true;
            }

            error = "Select an entry by number, name, or id.";
            return false;
        }

        var isNumber = int.TryParse(
            selector,
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var number
        );
        if (isNumber && number >= 1 && number <= entries.Count)
        {
            entry = entries[number - 1];
            return true;
        }

        // Any other number is an all-digit id as the list shows it, or a grid named exactly that.
        // Looser matching would let a mistyped list number pick, or remove, an unrelated entry.
        var matches = entries
            .Where(e =>
                isNumber
                    ? (
                        selector.Length >= ShownIdLength
                        && e.Id.StartsWith(selector, StringComparison.OrdinalIgnoreCase)
                    ) || string.Equals(e.GridName, selector, StringComparison.OrdinalIgnoreCase)
                    : e.Id.StartsWith(selector, StringComparison.OrdinalIgnoreCase)
                        || e.GridName.IndexOf(selector, StringComparison.OrdinalIgnoreCase) >= 0
            )
            .ToList();
        if (matches.Count == 1)
        {
            entry = matches[0];
            return true;
        }

        error =
            matches.Count > 1 ? $"Multiple hangar entries match '{selector}'. Use number or id."
            : isNumber ? $"No hangar entry #{number}."
            : $"No hangar entry matches '{selector}'.";
        return false;
    }

    private bool CheckSaveCooldown(HangarPlayerState state, out string error) =>
        CheckCooldown(state.LastSaveUtc, Config.SaveCooldownMinutes, "Save", out error);

    private bool CheckLoadCooldown(HangarPlayerState state, out string error) =>
        CheckCooldown(state.LastLoadUtc, Config.LoadCooldownMinutes, "Load", out error);

    private static bool CheckCooldown(string lastUtc, int minutes, string what, out string error)
    {
        error = null;
        if (minutes <= 0)
            return true;

        if (
            string.IsNullOrWhiteSpace(lastUtc)
            || !DateTimeOffset.TryParse(
                lastUtc,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var last
            )
        )
            return true;

        var availableAt = last.AddMinutes(minutes);
        if (availableAt <= DateTimeOffset.UtcNow)
            return true;

        var remaining = availableAt - DateTimeOffset.UtcNow;
        error = $"{what} cooldown active for {Math.Ceiling(remaining.TotalMinutes)} more minutes.";
        return false;
    }

    private void MoveNearCharacter(
        IReadOnlyList<VRage.Game.MyObjectBuilder_CubeGrid> grids,
        MyCharacter character
    )
    {
        if (grids.Count == 0)
            return;

        var head = character.GetHeadMatrix(true);
        var target = head.Translation + head.Forward * Config.LoadOffsetMeters;
        var firstMatrix = grids[0].PositionAndOrientation?.GetMatrix() ?? MatrixD.Identity;

        foreach (var grid in grids)
        {
            var current = grid.PositionAndOrientation?.GetMatrix() ?? firstMatrix;
            var offset = current.Translation - firstMatrix.Translation;
            current.Translation = target + offset;
            grid.PositionAndOrientation = new MyPositionAndOrientation(current);
        }
    }

    // Leaves the grids where they are when nothing is in the way, otherwise moves them all to a
    // free spot nearby that the game's spawn search finds. False when it finds none. That search
    // skips safe zones, unless the grids are in one already or inZone allows them.
    private static bool TryMoveToFreeSpace(
        IReadOnlyList<MyObjectBuilder_CubeGrid> grids,
        bool inZone
    )
    {
        if (!grids.Any(IsObstructed))
            return true;

        var sphere = BoundingSphereD.CreateFromBoundingBox(Bounds(grids));
        var free = MyEntities.FindFreePlaceCustom(
            sphere.Center,
            (float)sphere.Radius,
            maxTestCount: 50,
            testsPerDistance: 10,
            allowSafezones: inZone || ZonesAt(sphere).Count > 0
        );
        if (free == null)
            return false;

        Shift(grids, free.Value - sphere.Center);
        return true;
    }

    // Leaves the grids where they are when their bounding sphere meets no other grid's and their
    // boxes hit nothing, as in IsObstructed, otherwise moves them all to the nearest spot clear of
    // the spheres and of whatever else is there, terrain too unless ignoreTerrain. A safe zone they
    // reach into where they are is not in the way; they stay out of any other. False when there is
    // no such spot within FreeSpotReach.
    private static bool TryMoveClearOfGrids(
        IReadOnlyList<MyObjectBuilder_CubeGrid> grids,
        IReadOnlyList<BoundingSphereD> others,
        bool ignoreTerrain,
        out double moved
    )
    {
        moved = 0;
        var ship = grids
            .Select(grid =>
            {
                var box = grid.CalculateBoundingBox();
                return new BoundingSphereD(
                    Vector3D.Transform((Vector3D)box.Center, WorldMatrix(grid)),
                    box.HalfExtents.Length()
                );
            })
            .Aggregate((merged, sphere) => BoundingSphereD.CreateMerged(merged, sphere));
        if (!others.Any(other => other.Intersects(ship)) && !grids.Any(IsObstructed))
            return true;

        var center = ship.Center;
        var zones = ZonesAt(ship);
        // Further out each round, for the terrain and the rest the spheres don't know about
        for (var start = 0.0; start < FreeSpotReach; start = Math.Max(2 * ship.Radius, start * 2))
        {
            foreach (var spot in GridSpheres.ClearSpots(ship, others, start))
            {
                moved = Vector3D.Distance(spot, center);
                if (moved > FreeSpotReach)
                    break;
                if (!IsFree(spot, ship.Radius, zones, ignoreTerrain))
                    continue;

                Shift(grids, spot - center);
                return true;
            }
        }

        moved = 0;
        return false;
    }

    private static bool IsFree(
        Vector3D center,
        double radius,
        ICollection<MySafeZone> zones,
        bool ignoreTerrain
    )
    {
        var sphere = new BoundingSphereD(center, radius);
        if (
            !MySession.IsInsideWorld(center)
            || !ignoreTerrain
                && MySession.Static.VoxelMaps.GetOverlappingWithSphere(ref sphere) != null
        )
            return false;

        var rotation = Quaternion.Identity;
        HkShape shape = new HkSphereShape((float)radius);
        try
        {
            return !MyEntities.IsShapePenetrating(
                shape,
                ref center,
                ref rotation,
                entity =>
                    ignoreTerrain && entity is MyVoxelBase
                    || entity is MySafeZone zone && zones.Contains(zone)
            );
        }
        finally
        {
            shape.RemoveReference();
        }
    }

    // The safe zones that are on and that the sphere reaches into
    private static List<MySafeZone> ZonesAt(BoundingSphereD sphere) =>
        MySessionComponentSafeZones
            .SafeZones.Where(zone =>
                zone.Enabled
                && !zone.MarkedForClose
                && !zone.Contains(sphere, ContainmentType.Disjoint)
            )
            .ToList();

    // Pulls the grids toward the center of a sphere zone until their bounds fit in it, if they can
    private static void MoveInside(MySafeZone zone, IReadOnlyList<MyObjectBuilder_CubeGrid> grids)
    {
        if (zone.Shape != MySafeZoneShape.Sphere)
            return;

        var sphere = BoundingSphereD.CreateFromBoundingBox(Bounds(grids));
        var offset = sphere.Center - zone.PositionComp.GetPosition();
        var room = zone.Radius - sphere.Radius;
        // A grid's width of slack, so that a shift to free space stays inside
        if (room > 2 * sphere.Radius)
            room -= 2 * sphere.Radius;
        var distance = offset.Length();
        if (room > 0 && distance > room)
            Shift(grids, offset * (room / distance - 1));
    }

    private static void Shift(IReadOnlyList<MyObjectBuilder_CubeGrid> grids, Vector3D delta)
    {
        foreach (var grid in grids)
        {
            var matrix = WorldMatrix(grid);
            matrix.Translation += delta;
            grid.PositionAndOrientation = new MyPositionAndOrientation(matrix);
        }
    }

    private static BoundingBoxD Bounds(IReadOnlyList<MyObjectBuilder_CubeGrid> grids)
    {
        var bounds = BoundingBoxD.CreateInvalid();
        foreach (var grid in grids)
            bounds.Include(
                ((BoundingBoxD)grid.CalculateBoundingBox()).TransformFast(WorldMatrix(grid))
            );
        return bounds;
    }

    // An admin safe zone is one an admin or the world made, not a safe zone block
    private static MySafeZone AdminZoneAt(Vector3D point) =>
        MySessionComponentSafeZones.SafeZones.FirstOrDefault(zone =>
            zone.Enabled
            && !zone.MarkedForClose
            && zone.SafeZoneBlockId == 0
            && zone.Contains(point)
        );

    private static string ZoneName(MySafeZone zone) =>
        zone == null ? ""
        : string.IsNullOrWhiteSpace(zone.DisplayName)
            ? zone.EntityId.ToString(CultureInfo.InvariantCulture)
        : zone.DisplayName;

    private bool AllowLoad(long identityId, HangarEntry entry, string zone, out string error)
    {
        error = null;
        var hook = HangarHooks.BeforeLoad;
        if (hook == null)
            return true;

        try
        {
            error = hook(identityId, entry.Zone ?? "", zone, entry.Pcu);
        }
        catch (Exception exception)
        {
            plugin.Log.Error(exception, "Hangar's BeforeLoad hook failed");
            error = "Hangar can't load grids right now.";
        }

        return error == null;
    }

    // ponytail: the grid's bounding box against the physics of everything else, so an L-shaped grid
    // can be refused a spot it would fit in; test per block if that bites. Terrain doesn't count:
    // a grid saved on the ground goes back into it. The box is shrunk a little so a grid that was
    // resting on another one, like a ship on a landing pad, still fits.
    private static bool IsObstructed(MyObjectBuilder_CubeGrid grid)
    {
        var matrix = WorldMatrix(grid);
        var box = grid.CalculateBoundingBox();
        var center = Vector3D.Transform((Vector3D)box.Center, matrix);
        var rotation = Quaternion.CreateFromRotationMatrix(in matrix);
        HkShape shape = new HkBoxShape(Vector3.Max(box.HalfExtents - 0.25f, new Vector3(0.05f)));
        try
        {
            return MyEntities.IsShapePenetrating(
                shape,
                ref center,
                ref rotation,
                entity => entity is MyVoxelBase || entity is MyFloatingObject,
                allowSafezones: true
            );
        }
        finally
        {
            shape.RemoveReference();
        }
    }

    // Whether a block of the grids would be inside another grid: this node's grids by their physics,
    // block by block, and the other nodes' grids by their bounding spheres, the only shape of them
    // this node knows. Terrain, characters and floating objects don't count, and a block may touch
    // its neighbor. ponytail: one physics query per block, which only a load asks for.
    private static bool InTheWay(
        IReadOnlyList<MyObjectBuilder_CubeGrid> grids,
        IReadOnlyList<BoundingSphereD> spheres
    )
    {
        // This node answers for its own grids too: their spheres are checked by physics instead
        var here = MyEntities
            .GetEntities()
            .OfType<MyCubeGrid>()
            .Select(grid => grid.PositionComp.WorldVolume)
            .ToList();
        var remote = (spheres ?? Array.Empty<BoundingSphereD>())
            .Where(sphere =>
                !here.Any(local =>
                    Vector3D.DistanceSquared(local.Center, sphere.Center) < 1e-4
                    && Math.Abs(local.Radius - sphere.Radius) < 1e-2
                )
            )
            .ToList();

        var shapes = new Dictionary<Vector3, HkShape>();
        try
        {
            foreach (var grid in grids)
            {
                var size = MyDefinitionManager.Static.GetCubeSize(grid.GridSizeEnum);
                // A block may rest on another grid's, as landing gear on a pad
                var margin = 0.1f * size;
                var matrix = WorldMatrix(grid);
                var inverse = MatrixD.Invert(matrix);
                var rotation = Quaternion.CreateFromRotationMatrix(in matrix);
                var whole = (BoundingBoxD)grid.CalculateBoundingBox();
                var near = remote
                    .Select(sphere => new BoundingSphereD(
                        Vector3D.Transform(sphere.Center, inverse),
                        sphere.Radius
                    ))
                    .Where(sphere => whole.Intersects(sphere))
                    .ToList();
                // Block by block only where the whole grid's box meets something
                var touches = Penetrates(
                    shapes,
                    (Vector3)whole.HalfExtents - margin,
                    Vector3D.Transform(whole.Center, matrix),
                    rotation
                );
                if (!touches && near.Count == 0)
                    continue;

                foreach (var block in grid.CubeBlocks)
                {
                    Cells(block, out var min, out var max);
                    var local = (Vector3D)(min + max) * (size / 2.0);
                    var half = (Vector3)(max - min + Vector3I.One) * (size / 2f);
                    var box = new BoundingBoxD(local - half + margin, local + half - margin);
                    if (near.Any(sphere => box.Intersects(sphere)))
                        return true;
                    if (
                        touches
                        && Penetrates(
                            shapes,
                            half - margin,
                            Vector3D.Transform(local, matrix),
                            rotation
                        )
                    )
                        return true;
                }
            }
            return false;
        }
        finally
        {
            foreach (var shape in shapes.Values)
                shape.RemoveReference();
        }
    }

    // Whether a box of these half extents there meets another grid's physics
    private static bool Penetrates(
        Dictionary<Vector3, HkShape> shapes,
        Vector3 half,
        Vector3D center,
        Quaternion rotation
    )
    {
        half = Vector3.Max(half, new Vector3(0.01f));
        if (!shapes.TryGetValue(half, out var shape))
            shapes[half] = shape = new HkBoxShape(half);
        return MyEntities.IsShapePenetrating(
            shape,
            ref center,
            ref rotation,
            entity => !(entity is MyCubeGrid),
            allowSafezones: true
        );
    }

    // The cells a block takes in its grid
    private static void Cells(MyObjectBuilder_CubeBlock block, out Vector3I min, out Vector3I max)
    {
        min = block.Min;
        var cells = Vector3I.One;
        if (MyDefinitionManager.Static.TryGetCubeBlockDefinition(block.GetId(), out var definition))
        {
            ((MyBlockOrientation)block.BlockOrientation).GetMatrix(out var orientation);
            cells = Vector3I.Abs(
                Vector3I.Round(Vector3.TransformNormal((Vector3)definition.Size, orientation))
            );
        }
        max = min + cells - Vector3I.One;
    }

    private static string Span(int seconds) =>
        seconds % 60 == 0
            ? seconds == 60
                ? "minute"
                : $"{seconds / 60} minutes"
            : $"{seconds} seconds";

    private static MatrixD WorldMatrix(MyObjectBuilder_CubeGrid grid) =>
        grid.PositionAndOrientation?.GetMatrix() ?? MatrixD.Identity;

    private static bool HasMajorityOwnership(MyCubeGrid grid, long identityId)
    {
        if (grid == null)
            return false;

        var totalOwnedBlocks = 0;
        var playerOwnedBlocks = 0;
        foreach (var block in grid.GetFatBlocks())
        {
            if (block?.IDModule == null)
                continue;

            totalOwnedBlocks++;
            if (block.OwnerId == identityId)
                playerOwnedBlocks++;
        }

        if (totalOwnedBlocks == 0)
            return grid.BigOwners.Contains(identityId);

        return playerOwnedBlocks > totalOwnedBlocks / 2;
    }

    private static HangarGridKind GetKind(IReadOnlyCollection<MyCubeGrid> grids)
    {
        var staticCount = grids.Count(grid => grid.IsStatic);
        var largeCount = grids.Count(grid =>
            grid.GridSizeEnum == MyCubeSize.Large && !grid.IsStatic
        );
        var smallCount = grids.Count(grid => grid.GridSizeEnum == MyCubeSize.Small);
        if (staticCount == grids.Count)
            return HangarGridKind.Static;
        if (largeCount == grids.Count)
            return HangarGridKind.Large;
        if (smallCount == grids.Count)
            return HangarGridKind.Small;
        return HangarGridKind.Mixed;
    }

    private static DateTimeOffset ParseDate(string value)
    {
        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var result
        )
            ? result
            : DateTimeOffset.MinValue;
    }

    internal static string FormatDate(string value)
    {
        var parsed = ParseDate(value);
        return parsed == DateTimeOffset.MinValue ? "unknown" : parsed.ToString("u");
    }
}
