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
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ObjectBuilders;
using VRageMath;

namespace ServerPlugin;

public sealed class HangarStorage
{
    private const string BlobDirectoryName = "GridBlobs";
    public const string PluginId = "17C928CE-4645-4E1B-9365-C3C46BFE061D";

    /// <summary>How far in meters a load moves a grid to a free spot, at most</summary>
    public const double FreeSpotReach = 10000;

    /// <summary>Number of leading id characters the list and the save reply show</summary>
    public const int ShownIdLength = 8;

    private readonly Plugin plugin;
    private readonly ClusterHangarIndex clusterIndex;

    // Players with a command in progress, game thread only: a second one waits for the first to end
    private readonly HashSet<ulong> busy = new HashSet<ulong>();

    public HangarStorage(Plugin plugin)
    {
        this.plugin = plugin ?? throw new ArgumentNullException(nameof(plugin));
        if (PluginCluster.IsClusterProcess)
        {
            if (Config.HangarEntries?.Count > 0 || Config.Cooldowns?.Count > 0)
                throw new InvalidDataException(
                    "Legacy Hangar entries and cooldowns must be migrated with their grid blobs before clustered use."
                );
            clusterIndex = new ClusterHangarIndex(PluginStorage.GetSharedDirectory(PluginId));
        }
    }

    private PluginConfig Config => plugin.PluginConfig;

    public string StorageRoot =>
        clusterIndex?.Root
        ?? (
            string.IsNullOrWhiteSpace(Config.StorageRoot)
                ? Plugin.DefaultStorageRoot
                : Config.StorageRoot
        );

    public void EnsureStorage()
    {
        Directory.CreateDirectory(StorageRoot);
        Directory.CreateDirectory(Path.Combine(StorageRoot, BlobDirectoryName));
    }

    /// <summary>
    /// Runs work that touches the store, then hands its result, or what it threw, to then on the game
    /// thread. In a cluster the store is the shared directory, which can be a network mount: a file
    /// call there takes round trips, and on a link loss it blocks until the mount times out, so the
    /// work runs on a worker. On a plain server the store is the plugin config, which only the game
    /// thread touches, so the work runs in place.
    /// </summary>
    private void Io<T>(Func<T> work, Action<T, Exception> then)
    {
        if (clusterIndex is null)
        {
            T result;
            try
            {
                result = work();
            }
            catch (Exception exception)
            {
                then(default, exception);
                return;
            }
            then(result, null);
            return;
        }

        Task.Run(work)
            .ContinueWith(task =>
                MyAPIGateway.Utilities.InvokeOnGameThread(() =>
                {
                    if (task.Status == TaskStatus.RanToCompletion)
                        then(task.Result, null);
                    else
                        then(default, task.Exception?.GetBaseException());
                })
            );
    }

    // Starts a player's command, or says why not. End(steamId) ends it.
    private bool Begin(ulong steamId, out string error)
    {
        error = busy.Add(steamId) ? null : "Hangar is still busy with your last command.";
        return error == null;
    }

    private void End(ulong steamId) => busy.Remove(steamId);

    // Ends the player's command with a reply, and logs what the store threw
    private void Finish(ulong steamId, Action<string> reply, string text, Exception failure)
    {
        End(steamId);
        if (failure != null)
        {
            plugin.Log.Error(failure, "Hangar storage failed");
            text = "Hangar storage failed, try again in a moment.";
        }
        reply(text);
    }

    private List<HangarEntry> StoredEntries(ulong steamId) =>
        PlayerEntries(clusterIndex?.Read(steamId).Entries ?? Config.HangarEntries, steamId);

    private static List<HangarEntry> PlayerEntries(IEnumerable<HangarEntry> entries, ulong steamId)
    {
        var owner = steamId.ToString(CultureInfo.InvariantCulture);
        return entries
            .Where(entry =>
                entry.Scope == HangarEntryScope.Player
                && string.Equals(entry.OwnerId, owner, StringComparison.OrdinalIgnoreCase)
            )
            .OrderBy(entry => ParseDate(entry.SavedUtc))
            .ToList();
    }

    /// <summary>The player's entries, oldest first, then an error or null, on the game thread</summary>
    public void ListPlayerEntries(ulong steamId, Action<IReadOnlyList<HangarEntry>, string> done)
    {
        Io(
            () => StoredEntries(steamId),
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

    /// <summary>The number of stored entries and of cooldowns, for the status command</summary>
    public void Counts(Action<(int Entries, int Cooldowns), Exception> done) =>
        Io(
            () => clusterIndex?.Counts() ?? (Config.HangarEntries.Count, Config.Cooldowns.Count),
            done
        );

    // A save taken on the game thread: the grids' object builders and their entry, for the store
    private sealed class Snapshot
    {
        public ulong SteamId;
        public List<MyCubeGrid> Grids;
        public MyObjectBuilder_Definitions Definitions;
        public HangarEntry Entry;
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
        Action<string> reply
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

        // A first look without the lock, so that a full hangar or a cooldown takes no pilot out
        Io(
            () => clusterIndex?.Read(steamId),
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
                if (snapshot == null)
                {
                    Finish(steamId, reply, error, null);
                    return;
                }

                Io(
                    () => Store(snapshot, playerRules: true, out _),
                    (storeError, storeFailure) =>
                    {
                        if (
                            storeFailure == null
                            && storeError == null
                            && Config.RemoveOriginalOnSave
                        )
                            Close(snapshot.Grids);
                        var entry = snapshot.Entry;
                        Finish(
                            steamId,
                            reply,
                            storeError
                                ?? $"Saved {entry.GridName} to hangar as {entry.Id.Substring(0, ShownIdLength)}.",
                            storeFailure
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
        var entries = PlayerEntries(state?.Entries ?? Config.HangarEntries, steamId);
        if (Config.MaxEntriesPerPlayer > 0 && entries.Count >= Config.MaxEntriesPerPlayer)
        {
            error = $"Hangar is full. Limit: {Config.MaxEntriesPerPlayer}.";
            return null;
        }

        if (!CheckCooldown(steamId, state, out error))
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

        var bounds = BoundingBoxD.CreateInvalid();
        foreach (var grid in grids)
            bounds.Include(grid.PositionComp.WorldAABB);
        var zone = AdminZoneAt(bounds.Center);
        if (Config.AdminSafeZonesOnly && zone == null)
        {
            error = "You can only save grids inside a station's safe zone.";
            return null;
        }

        return TakeSnapshot(steamId, ownerName, grids, zone, out error);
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

    /// <summary>
    /// The store side of a save, under the player's lease: the slot check, for a player's own save
    /// the cooldown, then the blob and the entry. Null when it worked, else why not; full when the
    /// hangar has no free slot. On a worker in a cluster.
    /// </summary>
    private string Store(Snapshot snapshot, bool playerRules, out bool full)
    {
        full = false;
        var steamId = snapshot.SteamId;
        using var lease = clusterIndex?.Acquire(steamId);
        var entries = PlayerEntries(lease?.State.Entries ?? Config.HangarEntries, steamId);
        if (Config.MaxEntriesPerPlayer > 0 && entries.Count >= Config.MaxEntriesPerPlayer)
        {
            full = true;
            return $"Hangar is full. Limit: {Config.MaxEntriesPerPlayer}.";
        }

        if (playerRules && !CheckCooldown(steamId, lease?.State, out var error))
            return error;

        EnsureStorage();
        var entry = snapshot.Entry;
        var absolutePath = Path.Combine(StorageRoot, entry.BlobPath);
        var temporary = lease is null
            ? absolutePath
            : absolutePath + ".tmp-" + Guid.NewGuid().ToString("N");
        bool saved;
        try
        {
            saved = GridSerializer.Write(temporary, snapshot.Definitions);
            if (saved && lease is not null)
            {
                using (
                    var file = new FileStream(
                        temporary,
                        FileMode.Open,
                        FileAccess.ReadWrite,
                        FileShare.ReadWrite
                    )
                )
                    file.Flush(true);
                File.Move(temporary, absolutePath);
            }
        }
        finally
        {
            if (lease is not null)
                TryDelete(temporary);
        }
        if (!saved)
            return "Failed to write grid data.";

        if (lease is null)
        {
            Config.HangarEntries.Add(entry);
            Config.NotifyChanged(nameof(Config.HangarEntries));
            if (playerRules)
                SetCooldown(steamId);
            plugin.SaveConfig();
        }
        else
        {
            lease.State.Entries.Add(entry);
            if (playerRules)
                lease.State.LastSaveUtc = entry.SavedUtc;
            lease.Save();
        }

        return null;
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
    /// store; <see cref="StoreFor(ulong, string, IReadOnlyList{MyCubeGrid}, Vector3D, Action{bool, bool, string})"/> doesn't.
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
        if (snapshot == null)
            return false;

        error = Store(snapshot, playerRules: false, out full);
        if (error != null)
            return false;

        Close(grids);
        return true;
    }

    /// <summary>
    /// <see cref="TryStoreFor"/> with the store on a worker in a cluster: done gets stored, full and
    /// the error on the game thread, and the grids leave the world just before that.
    /// </summary>
    public void StoreFor(
        ulong steamId,
        string ownerName,
        IReadOnlyList<MyCubeGrid> grids,
        Vector3D zoneAt,
        Action<bool, bool, string> done
    )
    {
        if (!Config.Enabled)
        {
            done(false, false, "Hangar is disabled.");
            return;
        }

        var snapshot = TakeSnapshot(steamId, ownerName, grids, AdminZoneAt(zoneAt), out var error);
        if (snapshot == null)
        {
            done(false, false, error);
            return;
        }

        var full = false;
        Io(
            () => Store(snapshot, playerRules: false, out full),
            (storeError, failure) =>
            {
                if (failure != null)
                {
                    plugin.Log.Error(failure, "Hangar storage failed");
                    storeError = failure.Message;
                }
                else if (storeError == null)
                    Close(snapshot.Grids);
                done(storeError == null, full, storeError);
            }
        );
    }

    // What the first part of a load read: the entry and its grids, or why not
    private sealed class Fetched
    {
        public HangarEntry Entry;
        public List<MyObjectBuilder_CubeGrid> Grids;
        public string Error;
    }

    /// <summary>
    /// Loads a stored grid and replies on the game thread. The entry and its blob are read on a worker
    /// in a cluster, the grids are placed and spawned on the game thread, then the entry and the blob
    /// are removed on a worker again. A load that fails anywhere before the spawn changes nothing.
    /// </summary>
    public void LoadPlayerGrid(
        ulong steamId,
        long identityId,
        MyCharacter character,
        string selector,
        bool nearPlayer,
        IReadOnlyList<BoundingSphereD> spheres,
        Action<string> reply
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

        Io(
            () => Fetch(steamId, selector),
            (fetched, failure) =>
            {
                if (failure != null || fetched.Error != null)
                {
                    Finish(steamId, reply, fetched?.Error, failure);
                    return;
                }

                var entry = fetched.Entry;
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
                    Finish(steamId, reply, error, null);
                    return;
                }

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
                Io(
                    () => Forget(steamId, entry),
                    (_, forgetFailure) =>
                    {
                        // The grid is out already: tell the player so, and the log why it's still listed
                        if (forgetFailure != null)
                            plugin.Log.Error(
                                forgetFailure,
                                $"Hangar loaded {entry.Id} for {steamId} but could not remove its entry"
                            );
                        Finish(steamId, reply, text, null);
                    }
                );
            }
        );
    }

    // The entry the selector picks and its grids, read under the lease so a save in progress is whole
    private Fetched Fetch(ulong steamId, string selector)
    {
        using var lease = clusterIndex?.Acquire(steamId);
        var entries = PlayerEntries(lease?.State.Entries ?? Config.HangarEntries, steamId);
        if (!TryResolvePlayerEntry(entries, selector, out var entry, out var error))
            return new Fetched { Error = error };
        if (!GridSerializer.Load(GetAbsoluteBlobPath(entry), out var grids))
            return new Fetched { Error = "Stored grid data is missing or unreadable." };
        return new Fetched { Entry = entry, Grids = grids };
    }

    // Removes a loaded or deleted entry and its blob. False when it was gone already.
    private bool Forget(ulong steamId, HangarEntry entry)
    {
        bool found;
        using (var lease = clusterIndex?.Acquire(steamId))
        {
            var id = entry.Id;
            if (lease is not null)
            {
                found = lease.State.Entries.RemoveAll(e => e.Id == id) > 0;
                if (found)
                    lease.Save();
            }
            else
            {
                found = Config.HangarEntries.RemoveAll(e => e.Id == id) > 0;
                Config.NotifyChanged(nameof(Config.HangarEntries));
                plugin.SaveConfig();
            }
        }
        TryDelete(GetAbsoluteBlobPath(entry));
        if (!found)
            plugin.Log.Warning($"Hangar entry {entry.Id} of {steamId} was gone already");
        return found;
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
        // The spheres of the other grids around its saved spot: LoadClearOfGridSpheres applies
        var clearOfSpheres = spheres != null;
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

        if (
            clearOfSpheres
                ? !TryMoveClearOfGrids(grids, spheres, out moved)
                : !TryMoveToFreeSpace(grids, zone != null)
        )
        {
            error = $"No free space to load {entry.GridName}. Clear the spot or load it elsewhere.";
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

    /// <summary>Deletes a stored entry and its blob, and replies on the game thread</summary>
    public void RemovePlayerEntry(ulong steamId, string selector, Action<string> reply)
    {
        if (!Begin(steamId, out var error))
        {
            reply(error);
            return;
        }

        Io(
            () =>
            {
                using var lease = clusterIndex?.Acquire(steamId);
                var entries = PlayerEntries(lease?.State.Entries ?? Config.HangarEntries, steamId);
                if (!TryResolvePlayerEntry(entries, selector, out var entry, out var why))
                    return why;
                var id = entry.Id;
                if (lease is not null)
                {
                    lease.State.Entries.RemoveAll(e => e.Id == id);
                    lease.Save();
                }
                else
                {
                    Config.HangarEntries.RemoveAll(e => e.Id == id);
                    Config.NotifyChanged(nameof(Config.HangarEntries));
                    plugin.SaveConfig();
                }
                TryDelete(GetAbsoluteBlobPath(entry));
                return $"Removed {entry.GridName} from hangar.";
            },
            (text, failure) => Finish(steamId, reply, text, failure)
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

    private bool CheckCooldown(ulong steamId, HangarPlayerState state, out string error)
    {
        error = null;
        if (Config.SaveCooldownMinutes <= 0)
            return true;

        var timestamp = state is null
            ? Config
                .Cooldowns.FirstOrDefault(c =>
                    c.SteamId == steamId.ToString(CultureInfo.InvariantCulture)
                )
                .LastSaveUtc
            : state.LastSaveUtc;
        if (
            string.IsNullOrWhiteSpace(timestamp)
            || !DateTimeOffset.TryParse(
                timestamp,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var lastSave
            )
        )
            return true;

        var availableAt = lastSave.AddMinutes(Config.SaveCooldownMinutes);
        if (availableAt <= DateTimeOffset.UtcNow)
            return true;

        var remaining = availableAt - DateTimeOffset.UtcNow;
        error = $"Save cooldown active for {Math.Ceiling(remaining.TotalMinutes)} more minutes.";
        return false;
    }

    private void SetCooldown(ulong steamId)
    {
        var id = steamId.ToString(CultureInfo.InvariantCulture);
        Config.Cooldowns.RemoveAll(c => c.SteamId == id);
        Config.Cooldowns.Add(
            new HangarCooldown { SteamId = id, LastSaveUtc = DateTimeOffset.UtcNow.ToString("O") }
        );
        Config.NotifyChanged(nameof(Config.Cooldowns));
    }

    private string GetAbsoluteBlobPath(HangarEntry entry)
    {
        if (clusterIndex is not null)
        {
            var parts = entry.BlobPath?.Split('/');
            if (
                parts?.Length != 3
                || parts[0] != BlobDirectoryName
                || !ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out _)
                || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(parts[2]), "N", out _)
                || Path.GetExtension(parts[2]) != ".sbc"
            )
                throw new InvalidDataException("Stored Hangar blob path is invalid.");
            return Path.Combine(StorageRoot, parts[0], parts[1], parts[2]);
        }
        return Path.IsPathRooted(entry.BlobPath)
            ? entry.BlobPath
            : Path.Combine(
                new[] { StorageRoot }
                    .Concat(
                        entry.BlobPath.Split(
                            new[] { '/', '\\' },
                            StringSplitOptions.RemoveEmptyEntries
                        )
                    )
                    .ToArray()
            );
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
    // skips safe zones unless inZone allows them.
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
            allowSafezones: inZone
        );
        if (free == null)
            return false;

        Shift(grids, free.Value - sphere.Center);
        return true;
    }

    // Leaves the grids where they are when their bounding sphere meets no other grid's and their
    // boxes hit nothing, as in IsObstructed, otherwise moves them all to the nearest spot clear of
    // the spheres and of whatever else is there, terrain too. Safe zones only count when the grids
    // weren't in one. False when there is no such spot within FreeSpotReach.
    private static bool TryMoveClearOfGrids(
        IReadOnlyList<MyObjectBuilder_CubeGrid> grids,
        IReadOnlyList<BoundingSphereD> others,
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
        var inZone = MySessionComponentSafeZones.SafeZones.Any(zone =>
            zone.Enabled && !zone.MarkedForClose && zone.Contains(center)
        );
        // Further out each round, for the terrain and the rest the spheres don't know about
        for (var start = 0.0; start < FreeSpotReach; start = Math.Max(2 * ship.Radius, start * 2))
        {
            foreach (var spot in GridSpheres.ClearSpots(ship, others, start))
            {
                moved = Vector3D.Distance(spot, center);
                if (moved > FreeSpotReach)
                    break;
                if (!IsFree(spot, ship.Radius, inZone))
                    continue;

                Shift(grids, spot - center);
                return true;
            }
        }

        moved = 0;
        return false;
    }

    private static bool IsFree(Vector3D center, double radius, bool allowSafezones)
    {
        var sphere = new BoundingSphereD(center, radius);
        if (
            !MySession.IsInsideWorld(center)
            || MySession.Static.VoxelMaps.GetOverlappingWithSphere(ref sphere) != null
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
                allowSafezones: allowSafezones
            );
        }
        finally
        {
            shape.RemoveReference();
        }
    }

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

    private static string FormatDate(string value)
    {
        var parsed = ParseDate(value);
        return parsed == DateTimeOffset.MinValue ? "unknown" : parsed.ToString("u");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Keeping the index correct is more important than failing a player command over stale blobs.
        }
    }
}
