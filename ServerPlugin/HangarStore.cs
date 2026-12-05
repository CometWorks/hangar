using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Serialization;

namespace ServerPlugin;

/// <summary>
/// A player's hangar record: their entries, their last save for the cooldown, and the entries a
/// load has claimed. Version is the store's and opaque, not part of the record: a replace succeeds
/// only over the version it read.
/// </summary>
// Operational state stays outside PluginSdk configuration: cluster nodes must keep the same canonical config.
public sealed class HangarPlayerState
{
    public List<HangarEntry> Entries { get; set; } = new List<HangarEntry>();
    public string LastSaveUtc { get; set; }
    public List<HangarClaim> Claims { get; set; } = new List<HangarClaim>();

    [XmlIgnore]
    public string Version { get; set; }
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
/// thread. A cluster uses SharedHangarStore, a plain server ConfigHangarStore.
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
        return Task.FromResult(
            new HangarPlayerState
            {
                Entries = Config.HangarEntries.Where(e => Owns(e, owner)).ToList(),
                LastSaveUtc = Config.Cooldowns.FirstOrDefault(c => c.SteamId == owner).LastSaveUtc,
                Claims = claims.TryGetValue(steamId, out var held)
                    ? held.ToList()
                    : new List<HangarClaim>(),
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

        var owner = steamId.ToString(CultureInfo.InvariantCulture);
        Config.HangarEntries.RemoveAll(e => Owns(e, owner));
        Config.HangarEntries.AddRange(state.Entries);
        Config.NotifyChanged(nameof(Config.HangarEntries));
        var cooldown = Config.Cooldowns.FirstOrDefault(c => c.SteamId == owner).LastSaveUtc;
        if (cooldown != state.LastSaveUtc)
        {
            Config.Cooldowns.RemoveAll(c => c.SteamId == owner);
            if (!string.IsNullOrWhiteSpace(state.LastSaveUtc))
                Config.Cooldowns.Add(
                    new HangarCooldown { SteamId = owner, LastSaveUtc = state.LastSaveUtc }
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
