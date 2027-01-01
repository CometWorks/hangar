using System.Linq;
using PluginSdk.Commands;
using VRage.Game.ModAPI;

namespace ServerPlugin;

/// <summary>
/// Players often type !hanger. The line goes back through the host's command dispatcher as
/// !hangar, from the same caller, so the ranks and the rules other plugins put on !hangar commands
/// decide as if the player had typed it right.
/// </summary>
[CommandRoot("hanger", "Hangar", "Another spelling of !hangar")]
public sealed class HangarMisspelling : CommandModule, ICommandResponder
{
    private static bool _forwarding;

    [Command("", "Runs the !hangar command of the same name, see !hangar help")]
    [Permission(MyPromoteLevel.None)]
    public void Forward(params string[] words)
    {
        // A server alias that turns !hangar into !hanger would go around in circles
        if (_forwarding)
        {
            Context.Respond("The server's command alias for !hangar leads back to !hanger.");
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
    private static string Quote(string word) =>
        "\"" + word.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
