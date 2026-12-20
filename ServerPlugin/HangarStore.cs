using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Serialization;

namespace ServerPlugin;

/// <summary>
/// A player's hangar record: their entries, their last save and load for the cooldowns, and the entries a
/// load has claimed. Version is the store's and opaque, not part of the record: a replace succeeds
/// only over the version it read.
/// </summary>
// Operational state stays outside PluginSdk configuration: cluster nodes must keep the same canonical config.
public sealed class HangarPlayerState
{
    public List<HangarEntry> Entries { get; set; } = new List<HangarEntry>();
    public string LastSaveUtc { get; set; }

    /// <summary>The last successful load, for the load cooldown. A node on an older Hangar drops it.</summary>
    public string LastLoadUtc { get; set; }
    public List<HangarClaim> Claims { get; set; } = new List<HangarClaim>();

    /// <summary>The player's latest load, for <c>!hangar undo</c>; null when there is none to undo</summary>
    public HangarLastLoad LastLoad { get; set; }

    [XmlIgnore]
    public string Version { get; set; }
}

/// <summary>
/// A load that <c>!hangar undo</c> can take back: the grids it put into the world, and how far it
/// moved them from where they were saved, so the undo stores them back at that spot. A node on an
/// older Hangar drops it when it writes the record, which only ends the undo early.
/// </summary>
public sealed class HangarLastLoad
{
    public string Token { get; set; }
    public string GridName { get; set; }

    /// <summary>Whether the load had a static grid: only a base's load can be undone.</summary>
    public bool Base { get; set; }
    public string Utc { get; set; }
    public string Zone { get; set; }
    public List<long> GridIds { get; set; } = new List<long>();
    public double MovedX { get; set; }
    public double MovedY { get; set; }
    public double MovedZ { get; set; }
}

/// <summary>
/// An entry a load took out of the list before spawning it, so a second load anywhere can't spawn
/// it again. A claim older than <see cref="HangarClaim.Expiry"/> is from a load that died halfway
/// and no longer counts.
/// </summary>
public sealed class HangarClaim
{
    /// <summary>
    /// How long a claim hides its entry. A load claims the entry until the grid is spawned and the
    /// entry removed; a save claims its new entry until the grid has left the world. A claim whose
    /// holder died (a node stop, storage gone for good) shows the entry again after this, so a day:
    /// a dead load hides an entry for a day, where a short expiry risks a second copy after a
    /// takeover. `!hangar release` gives one back by hand.
    /// </summary>
    public static readonly TimeSpan Expiry = TimeSpan.FromHours(24);

    public string EntryId { get; set; }
    public string Token { get; set; }
    public string Utc { get; set; }

    public bool Live(DateTimeOffset now) =>
        DateTimeOffset.TryParse(
            Utc,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var at
        )
        && now - at < Expiry;
}

/// <summary>
/// Where Hangar keeps player records and grid blobs. Game-thread code never calls it directly: the
/// storage runs it on a worker unless <see cref="Local"/>, and hands the results back on the game
/// thread. The file backends are the first implementations; a storage service is another one.
/// Blobs are immutable once put and keyed by the entry's BlobPath ("GridBlobs/steamid/guid.sbc").
/// </summary>
public interface IHangarStore
{
    /// <summary>Touched only from the game thread (a plain server's config), so work runs in place</summary>
    bool Local { get; }

    /// <summary>Where the store is, for the status command</summary>
    string Location { get; }

    /// <summary>The player's record; a new one with Version 0 when there is none</summary>
    Task<HangarPlayerState> ReadPlayer(ulong steamId);

    /// <summary>
    /// Writes the record if the stored one still has state.Version, and then bumps state.Version.
    /// False, and nothing written, when someone else replaced it since.
    /// </summary>
    Task<bool> ReplacePlayer(ulong steamId, HangarPlayerState state);

    Task PutBlob(string key, byte[] content);

    /// <summary>The blob, or null when it is missing</summary>
    Task<byte[]> GetBlob(string key);

    Task DeleteBlob(string key);

    /// <summary>Entries and cooldowns over all players, for the status command</summary>
    Task<(int Entries, int Cooldowns)> Counts();
}

/// <summary>
/// The cluster's store: files in the plugin's shared directory, one record per player in
/// Players/steamid.xml, and the blobs. A replace holds an OS lock on Players/steamid.xml.lock for
/// its read, compare and write, so it is atomic across processes on one filesystem. Every call
/// blocks on the filesystem, which can be a network mount: call it from a worker.
/// </summary>
internal sealed class FileHangarStore : IHangarStore
{
    private static readonly XmlSerializer Serializer = new XmlSerializer(typeof(HangarPlayerState));
    private readonly ConcurrentDictionary<ulong, object> localLocks =
        new ConcurrentDictionary<ulong, object>();
    private readonly string root;
    private readonly string players;

    internal FileHangarStore(string root)
    {
        this.root = root;
        players = Path.Combine(root, "Players");
        Directory.CreateDirectory(players);
    }

    public bool Local => false;
    public string Location => root;

    private string PathFor(ulong steamId) =>
        Path.Combine(players, steamId.ToString(CultureInfo.InvariantCulture) + ".xml");

    public Task<HangarPlayerState> ReadPlayer(ulong steamId) =>
        Task.FromResult(Read(PathFor(steamId)));

    // The record with its version, the SHA-256 of the file
    private static HangarPlayerState Read(string path)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (FileNotFoundException)
        {
            return new HangarPlayerState();
        }
        var state = (HangarPlayerState)Serializer.Deserialize(new MemoryStream(bytes));
        state.Entries ??= new List<HangarEntry>();
        state.Claims ??= new List<HangarClaim>();
        state.Version = Convert.ToHexString(SHA256.HashData(bytes));
        return state;
    }

    public Task<bool> ReplacePlayer(ulong steamId, HangarPlayerState state)
    {
        var path = PathFor(steamId);
        var sync = localLocks.GetOrAdd(steamId, _ => new object());
        lock (sync)
            using (var lockFile = Lock(path + ".lock"))
            {
                try
                {
                    if (Read(path).Version != state.Version)
                        return Task.FromResult(false);
                    state.Version = Write(path, state);
                    return Task.FromResult(true);
                }
                finally
                {
                    lockFile.Unlock(0, 1);
                }
            }
    }

    // The OS lock on the first byte of the lock file. Waits up to 5 s for another process's.
    private static FileStream Lock(string path)
    {
        var file = new FileStream(
            path,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.ReadWrite
        );
        var wait = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                file.Lock(0, 1);
                return file;
            }
            catch (IOException) when (wait.Elapsed < TimeSpan.FromSeconds(5))
            {
                Thread.Sleep(25);
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }
    }

    // Writes the record and returns its new version
    private static string Write(string path, HangarPlayerState state)
    {
        var bytes = new MemoryStream();
        Serializer.Serialize(bytes, state);
        var content = bytes.ToArray();
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (
                var output = new FileStream(
                    temporary,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None
                )
            )
            {
                output.Write(content, 0, content.Length);
                output.Flush(true);
            }
            if (File.Exists(path))
                File.Replace(temporary, path, null);
            else
                File.Move(temporary, path);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
        return Convert.ToHexString(SHA256.HashData(content));
    }

    public Task PutBlob(string key, byte[] content)
    {
        var path = BlobPath(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (
                var output = new FileStream(
                    temporary,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None
                )
            )
            {
                output.Write(content, 0, content.Length);
                output.Flush(true);
            }
            File.Move(temporary, path);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
        return Task.CompletedTask;
    }

    public Task<byte[]> GetBlob(string key)
    {
        try
        {
            return Task.FromResult(File.ReadAllBytes(BlobPath(key)));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return Task.FromResult<byte[]>(null);
        }
    }

    public Task DeleteBlob(string key)
    {
        try
        {
            File.Delete(BlobPath(key));
        }
        catch (DirectoryNotFoundException) { }
        return Task.CompletedTask;
    }

    // A blob key as Hangar writes them, checked so a record can't point outside the blobs
    private string BlobPath(string key)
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
        return Path.Combine(root, parts[0], parts[1], parts[2]);
    }

    // ponytail: walks every player record; an index file if status gets slow over the network
    public Task<(int Entries, int Cooldowns)> Counts()
    {
        int entries = 0,
            cooldowns = 0;
        foreach (var path in Directory.EnumerateFiles(players, "*.xml"))
        {
            var state = Read(path);
            entries += state.Entries.Count;
            if (
                !string.IsNullOrWhiteSpace(state.LastSaveUtc)
                || !string.IsNullOrWhiteSpace(state.LastLoadUtc)
            )
                cooldowns++;
        }
        return Task.FromResult((entries, cooldowns));
    }
}

/// <summary>
/// A plain server's store: the records live in the plugin config (HangarEntries and Cooldowns),
/// the blobs in the storage root. Only the game thread touches it, so it answers at once.
/// </summary>
internal sealed class ConfigHangarStore : IHangarStore
{
    private readonly Plugin plugin;

    // Claims and versions need no persistence here: one process, one thread
    private readonly Dictionary<ulong, List<HangarClaim>> claims =
        new Dictionary<ulong, List<HangarClaim>>();
    private readonly Dictionary<ulong, int> versions = new Dictionary<ulong, int>();

    // An undo is good for minutes: a restart may end it
    private readonly Dictionary<ulong, HangarLastLoad> lastLoads =
        new Dictionary<ulong, HangarLastLoad>();

    internal ConfigHangarStore(Plugin plugin) => this.plugin = plugin;

    private string Version(ulong steamId) =>
        versions.TryGetValue(steamId, out var count)
            ? count.ToString(CultureInfo.InvariantCulture)
            : null;

    private PluginConfig Config => plugin.PluginConfig;

    public bool Local => true;

    public string Location =>
        string.IsNullOrWhiteSpace(Config.StorageRoot)
            ? Plugin.DefaultStorageRoot
            : Config.StorageRoot;

    private static bool Owns(HangarEntry entry, string owner) =>
        entry.Scope == HangarEntryScope.Player
        && string.Equals(entry.OwnerId, owner, StringComparison.OrdinalIgnoreCase);

    public Task<HangarPlayerState> ReadPlayer(ulong steamId)
    {
        var owner = steamId.ToString(CultureInfo.InvariantCulture);
        var cooldown = Config.Cooldowns.FirstOrDefault(c => c.SteamId == owner);
        return Task.FromResult(
            new HangarPlayerState
            {
                Entries = Config.HangarEntries.Where(e => Owns(e, owner)).ToList(),
                LastSaveUtc = cooldown.LastSaveUtc,
                LastLoadUtc = cooldown.LastLoadUtc,
                Claims = claims.TryGetValue(steamId, out var held)
                    ? held.ToList()
                    : new List<HangarClaim>(),
                LastLoad = lastLoads.TryGetValue(steamId, out var last) ? last : null,
                Version = Version(steamId),
            }
        );
    }

    public Task<bool> ReplacePlayer(ulong steamId, HangarPlayerState state)
    {
        if (Version(steamId) != state.Version)
            return Task.FromResult(false);
        versions[steamId] = versions.TryGetValue(steamId, out var count) ? count + 1 : 1;
        state.Version = Version(steamId);
        claims[steamId] = state.Claims.ToList();
        lastLoads[steamId] = state.LastLoad;

        var owner = steamId.ToString(CultureInfo.InvariantCulture);
        Config.HangarEntries.RemoveAll(e => Owns(e, owner));
        Config.HangarEntries.AddRange(state.Entries);
        Config.NotifyChanged(nameof(Config.HangarEntries));
        var cooldown = Config.Cooldowns.FirstOrDefault(c => c.SteamId == owner);
        if (
            cooldown.LastSaveUtc != state.LastSaveUtc
            || cooldown.LastLoadUtc != state.LastLoadUtc
        )
        {
            Config.Cooldowns.RemoveAll(c => c.SteamId == owner);
            if (
                !string.IsNullOrWhiteSpace(state.LastSaveUtc)
                || !string.IsNullOrWhiteSpace(state.LastLoadUtc)
            )
                Config.Cooldowns.Add(
                    new HangarCooldown
                    {
                        SteamId = owner,
                        LastSaveUtc = state.LastSaveUtc,
                        LastLoadUtc = state.LastLoadUtc,
                    }
                );
            Config.NotifyChanged(nameof(Config.Cooldowns));
        }
        plugin.SaveConfig();
        return Task.FromResult(true);
    }

    public Task PutBlob(string key, byte[] content)
    {
        var path = BlobPath(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return Task.CompletedTask;
    }

    public Task<byte[]> GetBlob(string key)
    {
        var path = BlobPath(key);
        return Task.FromResult(File.Exists(path) ? File.ReadAllBytes(path) : null);
    }

    public Task DeleteBlob(string key)
    {
        try
        {
            var path = BlobPath(key);
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Keeping the index correct is more important than failing a player command over stale blobs.
        }
        return Task.CompletedTask;
    }

    // Older configs may hold absolute blob paths
    private string BlobPath(string key) =>
        Path.IsPathRooted(key)
            ? key
            : Path.Combine(
                new[] { Location }
                    .Concat(key.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries))
                    .ToArray()
            );

    public Task<(int Entries, int Cooldowns)> Counts() =>
        Task.FromResult((Config.HangarEntries.Count, Config.Cooldowns.Count));
}
