using System.Linq;
using PluginSdk.Commands;
using VRage.Game.ModAPI;

namespace ServerPlugin;

/// <summary>
/// The other ways to type !hangar. The line goes back through the host's command dispatcher as
/// !hangar, from the same caller, so the ranks and the rules other plugins put on !hangar commands
/// decide as if the player had typed it in full.
/// </summary>
public abstract class HangarForwardModule : CommandModule, ICommandResponder
{
    private static bool _forwarding;

    protected void Forward(params string[] words)
    {
        // A server alias that turns !hangar into one of these would go around in circles
        if (_forwarding)
        {
            Context.Respond(
                $"The server's command alias for !hangar leads back to !{Context.Prefix}."
            );
            return;
        }

        _forwarding = true;
        try
        {
            ServerCommands.Execute(
                string.Join(" ", words.Select(Quote).Prepend("!hangar")),
                Context.Caller,
                this
            );
        }
        finally
        {
            _forwarding = false;
        }
    }

    public void Send(in CommandReply reply, in CommandCaller caller) => Context.Respond(reply);

    // The dispatcher has taken the quotes off already
    internal static string Quote(string word) =>
        "\"" + word.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}

/// <summary>Players often type !hanger.</summary>
[CommandRoot("hanger", "Hangar", "Another spelling of !hangar")]
public sealed class HangarMisspelling : HangarForwardModule
{
    [Command("", "Runs the !hangar command of the same name, see !hangar help")]
    [Permission(MyPromoteLevel.None)]
    public void Default(params string[] words) => Forward(words);
}

// The player commands are listed one by one for !h help. The default takes all the others.
[CommandRoot("h", "Hangar", "Short alias for Hangar")]
public sealed class HangarShortCommands : HangarForwardModule
{
    [Command("", "Lists stored grids")]
    [Permission(MyPromoteLevel.None)]
    public void Default(params string[] words) => Forward(words);

    [Command("list", "Lists stored grids")]
    [Permission(MyPromoteLevel.None)]
    public void List(params string[] words) => Forward(["list", .. words]);

    [Command("info", "Shows one stored grid")]
    [Permission(MyPromoteLevel.None)]
    public void Info(params string[] selector) => Forward(["info", .. selector]);

    [Command("save", "Saves the looked-at grid or a named grid")]
    [Permission(MyPromoteLevel.None)]
    public void Save(params string[] gridNameOrEntityId) =>
        Forward(["save", .. gridNameOrEntityId]);

    [Command("load", "Loads one stored grid")]
    [Permission(MyPromoteLevel.None)]
    public void Load(params string[] selector) => Forward(["load", .. selector]);

    [Command("undo", "Puts the base of your latest load back into the hangar, where it was saved")]
    [Permission(MyPromoteLevel.None)]
    public void Undo(params string[] words) => Forward(["undo", .. words]);

    [Command("remove", "Deletes one stored grid")]
    [Permission(MyPromoteLevel.None)]
    public void Remove(params string[] selector) => Forward(["remove", .. selector]);

    [Command("delete", "Deletes one stored grid")]
    [Permission(MyPromoteLevel.None)]
    public void Delete(params string[] selector) => Forward(["delete", .. selector]);
}

// As HangarLoadPlaceCommands, for the help of the short form
[CommandRoot("h", "Hangar", "Short alias for Hangar")]
public sealed class HangarShortLoadPlaceCommands : HangarForwardModule
{
    [Command("load", "Loads one stored grid. Add true to force near-player placement")]
    [Permission(MyPromoteLevel.None)]
    public void Load(params string[] selector) => Forward(["load", .. selector]);
}
