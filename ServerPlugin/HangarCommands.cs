using System;
using System.Collections.Generic;
using System.Linq;
using PluginSdk.Commands;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.World;
using VRage.Game.ModAPI;
using VRageMath;

namespace ServerPlugin;

public abstract class HangarCommandModule : CommandModule
{
    // The reply comes when Hangar's storage answered, which in a cluster runs off the game thread
    private Action<string> Replier()
    {
        var context = Context;
        return text =>
        {
            if (!string.IsNullOrEmpty(text))
                context.Respond(text);
        };
    }

    private Action<IEnumerable<string>> LinesReplier()
    {
        var reply = Replier();
        return lines =>
        {
            foreach (var line in lines)
                reply(line);
        };
    }

    protected IEnumerable<string> ListEntries()
    {
        if (!TryGetPlugin(out var plugin, out var error))
            return new[] { error };
        if (!TryGetPlayerCaller(out var steamId, out _, out _, out error))
            return new[] { error };

        var reply = LinesReplier();
        plugin.Storage.ListPlayerEntries(
            steamId,
            (entries, failure) =>
                reply(
                    failure != null ? new[] { failure }
                    : entries.Count == 0 ? new[] { "Your hangar is empty." }
                    : entries.Select((entry, index) => plugin.Storage.Describe(entry, index + 1))
                )
        );
        return Array.Empty<string>();
    }

    protected IEnumerable<string> EntryInfo(string selector)
    {
        if (!TryGetPlugin(out var plugin, out var error))
            return new[] { error };
        if (!TryGetPlayerCaller(out var steamId, out _, out _, out error))
            return new[] { error };

        var reply = LinesReplier();
        plugin.Storage.ListPlayerEntries(
            steamId,
            (entries, failure) =>
                reply(
                    failure != null ? new[] { failure }
                    : HangarStorage.TryResolvePlayerEntry(
                        entries,
                        selector,
                        out var entry,
                        out var why
                    )
                        ? plugin.Storage.DescribeDetails(entry)
                    : new[] { why }
                )
        );
        return Array.Empty<string>();
    }

    protected string SaveEntry(string gridNameOrEntityId)
    {
        if (!TryGetPlugin(out var plugin, out var error))
            return error;

        if (
            !TryGetCharacter(
                out var steamId,
                out var identityId,
                out var callerName,
                out var character,
                out error
            )
        )
            return error;

        plugin.Storage.SavePlayerGrid(
            steamId,
            identityId,
            callerName,
            character,
            gridNameOrEntityId,
            Replier()
        );
        return null;
    }

    // The SDK drops arguments beyond the parameters, so the selector is taken as params and
    // joined: an unquoted name of several words would otherwise be cut to its first word.
    protected string LoadEntry(string[] words)
    {
        var nearPlayer = false;
        if (words.Length > 1 && bool.TryParse(words[words.Length - 1], out nearPlayer))
            words = words.Take(words.Length - 1).ToArray();
        return LoadEntry(string.Join(" ", words), nearPlayer);
    }

    private string LoadEntry(string selector, bool nearPlayer)
    {
        if (!TryGetPlugin(out var plugin, out var error))
            return error;

        var config = plugin.PluginConfig;
        if (nearPlayer && !config.PlayersMayChooseLoadPlace)
            return "On this server players can't choose where a grid comes back.";

        // A load at its original position asks every node what is there: no grid may be in the way
        if (
            nearPlayer
            || config.DefaultLoadMode != HangarLoadMode.OriginalPosition
            || config.AdminSafeZonesOnly
        )
            return LoadEntry(plugin, selector, nearPlayer, null);

        if (!TryGetPlayerCaller(out var steamId, out _, out _, out error))
            return error;

        var reply = Replier();
        var caller = Context.Caller;
        plugin.Storage.ListPlayerEntries(
            steamId,
            (entries, failure) =>
            {
                if (failure != null)
                {
                    reply(failure);
                    return;
                }
                if (
                    !HangarStorage.TryResolvePlayerEntry(
                        entries,
                        selector,
                        out var entry,
                        out var why
                    )
                )
                {
                    reply(why);
                    return;
                }

                GridSpheres.Around(
                    HangarStorage.PluginId,
                    new Vector3D(entry.OriginalX, entry.OriginalY, entry.OriginalZ),
                    HangarStorage.FreeSpotReach * 2,
                    spheres =>
                    {
                        try
                        {
                            if (spheres == null && config.LoadClearOfGridSpheres)
                                reply(
                                    "Can't see what is at that spot right now. Try again in a moment."
                                );
                            else
                                plugin.Storage.LoadPlayerGrid(
                                    steamId,
                                    caller.IdentityId,
                                    null,
                                    selector,
                                    false,
                                    spheres,
                                    reply
                                );
                        }
                        catch (Exception exception)
                        {
                            plugin.Log.Error(exception, "Hangar load failed");
                            reply("Hangar load failed.");
                        }
                    }
                );
            }
        );
        return null;
    }

    private string LoadEntry(
        Plugin plugin,
        string selector,
        bool nearPlayer,
        IReadOnlyList<BoundingSphereD> spheres
    )
    {
        if (!TryGetPlayerCaller(out var steamId, out var identityId, out _, out var error))
            return error;

        MyCharacter character = null;
        var config = plugin.PluginConfig;
        if (
            nearPlayer
            || config.DefaultLoadMode == HangarLoadMode.NearPlayer
            || config.AdminSafeZonesOnly
        )
        {
            if (!TryGetCharacter(out _, out _, out _, out character, out error))
                return error;
        }

        plugin.Storage.LoadPlayerGrid(
            steamId,
            identityId,
            character,
            selector,
            nearPlayer,
            spheres,
            Replier()
        );
        return null;
    }

    protected string UndoLoad()
    {
        if (!TryGetPlugin(out var plugin, out var error))
            return error;
        if (!TryGetPlayerCaller(out var steamId, out _, out var callerName, out error))
            return error;

        plugin.Storage.UndoLoad(steamId, callerName, Replier());
        return null;
    }

    protected string RemoveEntry(string selector, string[] more)
    {
        selector = string.Join(" ", new[] { selector }.Concat(more));
        if (!TryGetPlugin(out var plugin, out var error))
            return error;
        if (!TryGetPlayerCaller(out var steamId, out _, out _, out error))
            return error;

        plugin.Storage.RemovePlayerEntry(steamId, selector, Replier());
        return null;
    }

    protected IEnumerable<string> StatusLines()
    {
        if (!TryGetPlugin(out var plugin, out var error))
            return new[] { error };

        var config = plugin.PluginConfig;
        var console = Context.Caller.IsConsole;
        var lines = new List<string>();
        var reply = console ? lines.AddRange : LinesReplier();
        plugin.Storage.Counts(
            (counts, failure) =>
            {
                if (failure != null)
                    plugin.Log.Error(failure, "Hangar storage failed");
                var shown = failure == null ? null : "unavailable";
                reply(
                    new[]
                    {
                        $"enabled: {config.Enabled}",
                        $"storage_root: {plugin.Storage.StorageRoot}",
                        $"entries: {shown ?? counts.Entries.ToString()}",
                        $"cooldowns: {shown ?? counts.Cooldowns.ToString()}",
                        $"include_connected_grids: {config.IncludeConnectedGrids}",
                        $"remove_original_on_save: {config.RemoveOriginalOnSave}",
                        $"default_load_mode: {config.DefaultLoadMode}",
                        $"players_may_choose_load_place: {config.PlayersMayChooseLoadPlace}",
                        $"load_clear_of_grid_spheres: {config.LoadClearOfGridSpheres}",
                        $"static_load_ignores_terrain: {config.StaticLoadIgnoresTerrain}",
                        $"static_load_moves_aside: {config.StaticLoadMovesAside}",
                        $"dynamic_load_ignores_terrain: {config.DynamicLoadIgnoresTerrain}",
                        $"dynamic_load_moves_aside: {config.DynamicLoadMovesAside}",
                        $"load_undo_seconds: {config.LoadUndoSeconds}",
                        $"admin_safe_zones_only: {config.AdminSafeZonesOnly}",
                        $"block_vanilla_grid_storage: {config.BlockVanillaGridStorage}",
                        $"block_vanilla_hangar_commands: {config.BlockVanillaHangarCommands}",
                        $"blocked_hangar_roots: {string.Join(", ", config.BlockedHangarCommandRoots)}",
                        $"pending_store_retries: {plugin.Storage.PendingRetries}",
                    }
                );
            },
            console
        );
        return console ? lines : Array.Empty<string>();
    }

    // Admin: a claim whose load or save died hides its entry for a day; this gives it back now
    protected string ReleaseClaim(string steamIdText, string entryId)
    {
        if (!TryGetPlugin(out var plugin, out var error))
            return error;
        if (!ulong.TryParse(steamIdText, out var steamId) || string.IsNullOrWhiteSpace(entryId))
            return "Usage: !hangar release <player Steam id> <entry id or its start>";

        string text = null;
        var console = Context.Caller.IsConsole;
        plugin.Storage.ReleaseClaims(
            steamId,
            entryId.Trim(),
            console ? (Action<string>)(t => text = t) : Replier(),
            console
        );
        return text;
    }

    protected string EnablePlugin()
    {
        if (!TryGetPlugin(out var plugin, out var error))
            return error;

        plugin.SetEnabled(true);
        return "Hangar enabled.";
    }

    protected string DisablePlugin()
    {
        if (!TryGetPlugin(out var plugin, out var error))
            return error;

        plugin.SetEnabled(false);
        return "Hangar disabled.";
    }

    private bool TryGetPlugin(out Plugin plugin, out string error)
    {
        plugin = Plugin.Instance;
        error = null;
        if (plugin == null || plugin.Storage == null)
        {
            error = "Hangar is not loaded.";
            return false;
        }

        return true;
    }

    private bool TryGetPlayerCaller(
        out ulong steamId,
        out long identityId,
        out string callerName,
        out string error
    )
    {
        steamId = 0;
        identityId = 0;
        callerName = "";
        error = null;
        var caller = Context.Caller;
        if (caller.IsConsole || caller.SteamId == 0)
        {
            error = "This command can only be used by a player.";
            return false;
        }

        steamId = caller.SteamId;
        identityId = caller.IdentityId;
        callerName = caller.Name;
        return true;
    }

    private bool TryGetCharacter(
        out ulong steamId,
        out long identityId,
        out string callerName,
        out MyCharacter character,
        out string error
    )
    {
        character = null;
        if (!TryGetPlayerCaller(out steamId, out identityId, out callerName, out error))
            return false;

        var caller = Context.Caller;
        if (
            MySession.Static?.Players == null
            || !MySession.Static.Players.TryGetPlayerBySteamId(caller.SteamId, out var player)
            || player?.Character == null
        )
        {
            error = "Player character not found.";
            return false;
        }

        character = player.Character as MyCharacter;
        if (character == null)
        {
            error = "Player character is not ready.";
            return false;
        }

        return true;
    }
}

[CommandRoot("hangar", "Hangar", "Save and load player grids from Quasar-managed storage")]
public sealed class HangarCommands : HangarCommandModule
{
    [Command("", "Lists stored grids")]
    [Permission(MyPromoteLevel.None)]
    public IEnumerable<string> ListDefault() => ListEntries();

    [Command("list", "Lists stored grids")]
    [Permission(MyPromoteLevel.None)]
    public IEnumerable<string> List() => ListEntries();

    [Command("info", "Shows one stored grid")]
    [Permission(MyPromoteLevel.None)]
    public IEnumerable<string> Info(params string[] selector) =>
        EntryInfo(string.Join(" ", selector));

    [Command("save", "Saves the looked-at grid or a named grid")]
    [Permission(MyPromoteLevel.None)]
    public string Save(params string[] gridNameOrEntityId) =>
        SaveEntry(string.Join(" ", gridNameOrEntityId ?? Array.Empty<string>()));

    [Command("load", "Loads one stored grid")]
    [Permission(MyPromoteLevel.None)]
    public string Load(params string[] selector) => LoadEntry(selector);

    [Command("undo", "Puts the base of your latest load back into the hangar, where it was saved")]
    [Permission(MyPromoteLevel.None)]
    public string Undo() => UndoLoad();

    [Command("remove", "Deletes one stored grid")]
    [Permission(MyPromoteLevel.None)]
    public string Remove(string selector, params string[] more) => RemoveEntry(selector, more);

    [Command("delete", "Deletes one stored grid")]
    [Permission(MyPromoteLevel.None)]
    public string Delete(string selector, params string[] more) => RemoveEntry(selector, more);

    [Command("status", "Shows Hangar runtime state")]
    [Permission(MyPromoteLevel.Admin)]
    public IEnumerable<string> Status() => StatusLines();

    [Command(
        "release",
        "Gives back the claim on a player's entry, so it loads again. Only when its grid is not in the world"
    )]
    [Permission(MyPromoteLevel.Admin)]
    public string Release(string steamId, string entryId) => ReleaseClaim(steamId, entryId);

    [Command("enable", "Enables Hangar")]
    [Permission(MyPromoteLevel.Admin)]
    public string Enable() => EnablePlugin();

    [Command("disable", "Disables Hangar")]
    [Permission(MyPromoteLevel.Admin)]
    public string Disable() => DisablePlugin();
}

[CommandRoot("h", "Hangar", "Short alias for Hangar")]
public sealed class HangarShortCommands : HangarCommandModule
{
    [Command("", "Lists stored grids")]
    [Permission(MyPromoteLevel.None)]
    public IEnumerable<string> ListDefault() => ListEntries();

    [Command("list", "Lists stored grids")]
    [Permission(MyPromoteLevel.None)]
    public IEnumerable<string> List() => ListEntries();

    [Command("info", "Shows one stored grid")]
    [Permission(MyPromoteLevel.None)]
    public IEnumerable<string> Info(params string[] selector) =>
        EntryInfo(string.Join(" ", selector));

    [Command("save", "Saves the looked-at grid or a named grid")]
    [Permission(MyPromoteLevel.None)]
    public string Save(params string[] gridNameOrEntityId) =>
        SaveEntry(string.Join(" ", gridNameOrEntityId ?? Array.Empty<string>()));

    [Command("load", "Loads one stored grid")]
    [Permission(MyPromoteLevel.None)]
    public string Load(params string[] selector) => LoadEntry(selector);

    [Command("undo", "Puts the base of your latest load back into the hangar, where it was saved")]
    [Permission(MyPromoteLevel.None)]
    public string Undo() => UndoLoad();

    [Command("remove", "Deletes one stored grid")]
    [Permission(MyPromoteLevel.None)]
    public string Remove(string selector, params string[] more) => RemoveEntry(selector, more);

    [Command("delete", "Deletes one stored grid")]
    [Permission(MyPromoteLevel.None)]
    public string Delete(string selector, params string[] more) => RemoveEntry(selector, more);
}

// Registered over the load commands above while PlayersMayChooseLoadPlace is on, so the help
// offers the near-player load only where it works. See Plugin.RegisterCommands.
[CommandRoot("hangar", "Hangar", "Save and load player grids from Quasar-managed storage")]
public sealed class HangarLoadPlaceCommands : HangarCommandModule
{
    [Command("load", "Loads one stored grid. Add true to force near-player placement")]
    [Permission(MyPromoteLevel.None)]
    public string Load(params string[] selector) => LoadEntry(selector);
}

[CommandRoot("h", "Hangar", "Short alias for Hangar")]
public sealed class HangarShortLoadPlaceCommands : HangarCommandModule
{
    [Command("load", "Loads one stored grid. Add true to force near-player placement")]
    [Permission(MyPromoteLevel.None)]
    public string Load(params string[] selector) => LoadEntry(selector);
}
