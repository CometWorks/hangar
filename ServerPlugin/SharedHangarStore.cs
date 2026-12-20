#if PLUGIN_SDK_1_2
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Serialization;
using PluginSdk.Storage;

namespace ServerPlugin;

/// <summary>
/// The shared storage did not answer: a region link is down or the storage service restarts. Nothing
/// was changed that the caller knows of, and the command can be tried again later.
/// </summary>
public sealed class HangarStoreUnavailableException : IOException
{
    public HangarStoreUnavailableException(string what, StoreCode code)
        : base($"Hangar storage is not reachable ({what}: {code})") { }
}

/// <summary>
/// The cluster's store, on PluginSdk's SharedStore: one record per player in Players/steamid.xml,
/// replaced with compare-and-set on the version it was read at, and the blobs. In a cluster with a
/// storage service every call is one round trip to the main host from whatever host the node is on;
/// in a cluster on one host without the service the SDK reads and writes the same files itself.
/// No call blocks on a dead link: it throws <see cref="HangarStoreUnavailableException"/> instead.
///
/// A save costs two round trips. PutBlob only sends the blob's bytes; the blob gets its key in the
/// same step that adds its entry to the player's record, so a save that loses the race for the
/// record leaves no blob behind.
/// </summary>
internal sealed class SharedHangarStore : IHangarStore
{
    private static readonly XmlSerializer Serializer = new XmlSerializer(typeof(HangarPlayerState));

    /// <summary>How long a replace whose answer was lost keeps asking whether it was applied.</summary>
    internal static TimeSpan ResolveFor = TimeSpan.FromSeconds(10);

    private readonly SharedStore store;

    // Blobs sent but not yet given their key, by key
    private readonly ConcurrentDictionary<string, StoreUpload> staged =
        new ConcurrentDictionary<string, StoreUpload>();

    internal SharedHangarStore(SharedStore store) => this.store = store;

    public bool Local => false;

    // With the storage service the data is not on this host. Without it the store is the plugin's
    // shared directory, which the status command and the tests' probe name by its path.
    public string Location
    {
        get
        {
            var service = Environment.GetEnvironmentVariable(PluginStorage.StorageServiceVariable);
            if (!string.IsNullOrWhiteSpace(service))
                return "storage service " + service;
            try
            {
                return PluginStorage.GetSharedDirectory(HangarStorage.PluginId);
            }
            catch (InvalidOperationException)
            {
                return "no shared storage";
            }
        }
    }

    private static string PlayerKey(ulong steamId) =>
        "Players/" + steamId.ToString(CultureInfo.InvariantCulture) + ".xml";

    private static HangarPlayerState Parse(byte[] data)
    {
        var state = (HangarPlayerState)Serializer.Deserialize(new MemoryStream(data));
        state.Entries ??= new List<HangarEntry>();
        state.Claims ??= new List<HangarClaim>();
        return state;
    }

    public async Task<HangarPlayerState> ReadPlayer(ulong steamId)
    {
        var read = await store.GetAsync(PlayerKey(steamId)).ConfigureAwait(false);
        if (read.Code == StoreCode.NotFound)
            return new HangarPlayerState();
        if (!read.Ok)
            throw new HangarStoreUnavailableException("read of the player's record", read.Code);
        var state = Parse(read.Data);
        state.Version = read.Version;
        return state;
    }

    public async Task<bool> ReplacePlayer(ulong steamId, HangarPlayerState state)
    {
        var expected = state.Version;
        byte[] data;
        using (var buffer = new MemoryStream())
        {
            Serializer.Serialize(buffer, state);
            data = buffer.ToArray();
        }

        // The blobs of entries this record adds get their keys in the same step, before the record.
        var commits = state
            .Entries.Select(entry => entry.BlobPath)
            .Where(key => key != null && staged.ContainsKey(key))
            .ToList();
        var ops = new List<StoreOp>();
        foreach (var key in commits)
            if (staged.TryGetValue(key, out var upload))
                ops.Add(StoreOp.Commit(upload, StoreCondition.Absent));
        var recordOp = ops.Count;
        ops.Add(StoreOp.Put(PlayerKey(steamId), data, StoreCondition.IfVersion(expected)));

        var result = await store.BatchAsync(ops).ConfigureAwait(false);
        if (result.Code is StoreCode.Unavailable or StoreCode.Timeout)
            result = await Resolve(steamId, ops, expected, result).ConfigureAwait(false);
        if (result.Ok)
        {
            foreach (var key in commits)
                staged.TryRemove(key, out _);
            state.Version = result.Version;
            return true;
        }
        if (result.Code == StoreCode.Conflict && result.FailedOp == recordOp)
            return false;
        throw new HangarStoreUnavailableException("write of the player's record", result.Code);
    }

    /// <summary>
    /// The answer to a replace was lost, so it may or may not have been applied. Asks the store, for a
    /// short while, what the record is now: this write's content (it was applied), still the version
    /// it was based on (it was not: send it again), or something else (someone else won). The version
    /// of a record is the hash of its bytes, and every write of Hangar differs from the last (a new
    /// entry id, a claim token, a time), so "this write's content" cannot be another node's write.
    /// </summary>
    private async Task<StoreResult> Resolve(
        ulong steamId,
        List<StoreOp> ops,
        string expected,
        StoreResult lost
    )
    {
        var until = DateTime.UtcNow + ResolveFor;
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(500).ConfigureAwait(false);
            var again = await store.BatchAsync(ops).ConfigureAwait(false);
            if (again.Code is StoreCode.Unavailable or StoreCode.Timeout)
                continue;
            if (again.Code != StoreCode.Conflict || again.FailedOp != ops.Count - 1)
                return again;
            // The record is not at the version this write was based on: this write, or another's?
            var now = await store.GetAsync(PlayerKey(steamId)).ConfigureAwait(false);
            if (now.Code is StoreCode.Unavailable or StoreCode.Timeout)
                continue;
            return now.Ok && now.Data.SequenceEqual(ops[ops.Count - 1].Data)
                ? new StoreResult(StoreCode.Ok, now.Version)
                : again;
        }
        return lost;
    }

    public async Task PutBlob(string key, byte[] content)
    {
        CheckBlobKey(key);
        var upload = await store.StageAsync(key, new MemoryStream(content)).ConfigureAwait(false);
        if (!upload.Ok)
            throw new HangarStoreUnavailableException("upload of the grid", upload.Code);
        staged[key] = upload;
    }

    public async Task<byte[]> GetBlob(string key)
    {
        CheckBlobKey(key);
        var buffer = new MemoryStream();
        var read = await store.DownloadAsync(key, buffer).ConfigureAwait(false);
        if (read.Code == StoreCode.NotFound)
            return null;
        if (!read.Ok)
            throw new HangarStoreUnavailableException("download of the grid", read.Code);
        return buffer.ToArray();
    }

    public async Task DeleteBlob(string key)
    {
        CheckBlobKey(key);
        // Never given its key: the storage drops the bytes by itself.
        if (staged.TryRemove(key, out _))
            return;
        // The record no longer lists the blob, which is what matters. A blob left behind by an
        // unreachable storage only takes space.
        await store.DeleteAsync(key, StoreCondition.Any).ConfigureAwait(false);
    }

    // A blob key as Hangar writes them, checked so a record can't point outside the blobs
    private static void CheckBlobKey(string key)
    {
        var parts = key?.Split('/');
        if (
            parts?.Length != 3
            || parts[0] != HangarStorage.BlobDirectoryName
            || !ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out _)
            || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(parts[2]), "N", out _)
            || Path.GetExtension(parts[2]) != ".sbc"
        )
            throw new InvalidDataException("Stored Hangar blob path is invalid.");
    }

    // ponytail: reads every player record, 16 at a time; an index record if status gets slow
    public async Task<(int Entries, int Cooldowns)> Counts()
    {
        var listing = await store.ListAsync("Players/").ConfigureAwait(false);
        if (!listing.Ok)
            throw new HangarStoreUnavailableException("listing of the players", listing.Code);
        int entries = 0,
            cooldowns = 0;
        using var slots = new SemaphoreSlim(16);
        await Task.WhenAll(
                listing
                    .Entries.Where(entry => entry.Key.EndsWith(".xml", StringComparison.Ordinal))
                    .Select(async entry =>
                    {
                        await slots.WaitAsync().ConfigureAwait(false);
                        try
                        {
                            var read = await store.GetAsync(entry.Key).ConfigureAwait(false);
                            if (read.Code == StoreCode.NotFound)
                                return;
                            if (!read.Ok)
                                throw new HangarStoreUnavailableException(
                                    "read of a player's record",
                                    read.Code
                                );
                            var state = Parse(read.Data);
                            Interlocked.Add(ref entries, state.Entries.Count);
                            if (
                                !string.IsNullOrWhiteSpace(state.LastSaveUtc)
                                || !string.IsNullOrWhiteSpace(state.LastLoadUtc)
                            )
                                Interlocked.Increment(ref cooldowns);
                        }
                        finally
                        {
                            slots.Release();
                        }
                    })
            )
            .ConfigureAwait(false);
        return (entries, cooldowns);
    }
}
#endif
