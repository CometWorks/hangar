using System;
using System.Collections.Generic;
using System.Linq;
using HangarMod;
using PluginSdk.Commands;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage.Game.ModAPI;

namespace ServerPlugin;

/// <summary>
/// The server side of the Hangar mod's screen. A request runs the !hangar command of the same name
/// through the host's command dispatcher, as the player the network says it came from. So ranks,
/// other plugins' command rules, limits, cooldowns and fees decide as in chat, and the player gets
/// at their own entries only. Nothing in the message says who the player is.
/// </summary>
public sealed class HangarScreen : ICommandResponder
{
    // Enough for an id or any grid name
    private const int MaxRequestBytes = 2048;
    private const int MaxNameLength = 256;

    // More requests than a player can click: a modified client could flood the storage
    private const int MaxRequests = 30;
    private static readonly TimeSpan RequestPeriod = TimeSpan.FromSeconds(10);
    private static readonly Dictionary<ulong, int> requests = new Dictionary<ulong, int>();
    private static DateTime periodEndUtc;

    private static IMyMultiplayer listeningOn;

    /// <summary>
    /// The request whose command runs now, null for a command typed in chat. Hangar's commands read it
    /// before they return, to answer with data instead of chat lines.
    /// </summary>
    public static HangarScreen Current { get; private set; }

    private readonly ulong steamId;
    private readonly int seq;

    private HangarScreen(ulong steamId, int seq)
    {
        this.steamId = steamId;
        this.seq = seq;
    }

    /// <summary>Plugin update: the mod API comes with the first session</summary>
    public static void Listen()
    {
        if (listeningOn != null || MyAPIGateway.Multiplayer == null)
            return;
        listeningOn = MyAPIGateway.Multiplayer;
        listeningOn.RegisterSecureMessageHandler(HangarProtocol.Channel, Receive);
    }

    public static void Dispose()
    {
        listeningOn?.UnregisterSecureMessageHandler(HangarProtocol.Channel, Receive);
        listeningOn = null;
        requests.Clear();
    }

    private static void Receive(ushort channel, byte[] message, ulong sender, bool fromServer)
    {
        if (sender == 0 || fromServer || message == null || message.Length > MaxRequestBytes)
            return;
        // Before reading it, so a flood costs as little as possible
        if (!UnderLimit(sender, out var first))
        {
            if (first)
                Plugin.Instance?.Log.Warning(
                    $"Hangar: too many screen requests from {sender}, ignoring some"
                );
            return;
        }

        HangarRequest request;
        try
        {
            request = MyAPIGateway.Utilities.SerializeFromBinary<HangarRequest>(message);
        }
        catch (Exception)
        {
            // Another mod's message on the same channel
            return;
        }
        if (request?.Tag != HangarProtocol.RequestTag)
            return;

        var screen = new HangarScreen(sender, request.Seq);
        try
        {
            screen.Run(request);
        }
        catch (Exception exception)
        {
            Plugin.Instance?.Log.Error(exception, "Hangar: a screen request failed");
            screen.Answer("Hangar could not do that.", false);
        }
    }

    private static bool UnderLimit(ulong sender, out bool first)
    {
        var now = DateTime.UtcNow;
        if (now > periodEndUtc)
        {
            requests.Clear();
            periodEndUtc = now + RequestPeriod;
        }
        requests.TryGetValue(sender, out var count);
        requests[sender] = ++count;
        first = count == MaxRequests + 1;
        return count <= MaxRequests;
    }

    private void Run(HangarRequest request)
    {
        if (request.Version != HangarProtocol.Version)
        {
            Answer(
                "The Hangar mod and this server's Hangar plugin are of different versions. Use !hangar in chat.",
                false
            );
            return;
        }

        var line = CommandLine(request);
        if (line == null)
        {
            Answer("Hangar doesn't know that request.", false);
            return;
        }

        var identityId = MySession.Static.Players.TryGetIdentityId(steamId);
        var caller = new CommandCaller(
            steamId,
            identityId,
            MySession.Static.Players.TryGetIdentity(identityId)?.DisplayName ?? steamId.ToString(),
            MySession.Static.GetUserPromoteLevel(steamId)
        );

        Current = this;
        try
        {
            if (!ServerCommands.Execute(line, caller, this))
                Answer("Hangar is not loaded.", false);
        }
        finally
        {
            Current = null;
        }
    }

    // The chat command that does what the request asks for, null for a malformed one
    private static string CommandLine(HangarRequest request)
    {
        var text = request.Text ?? "";
        switch (request.Verb)
        {
            case HangarVerb.List:
                return "!hangar list";
            case HangarVerb.Undo:
                return "!hangar undo";
            case HangarVerb.Save:
                return text.Length > MaxNameLength ? null
                    : string.IsNullOrWhiteSpace(text) ? "!hangar save"
                    : "!hangar save " + HangarForwardModule.Quote(text);
        }

        // An empty selector would take the only entry, and a number the one at that place now
        if (text.Length != 32 || !text.All(Uri.IsHexDigit))
            return null;
        return request.Verb switch
        {
            HangarVerb.Info => "!hangar info " + text,
            HangarVerb.Load => "!hangar load " + text + (request.NearPlayer ? " true" : ""),
            HangarVerb.Remove => "!hangar remove " + text,
            _ => null,
        };
    }

    // --- the answers ---

    /// <summary>A reply of the dispatcher, such as a refusal by rank or by another plugin's rule</summary>
    void ICommandResponder.Send(in CommandReply reply, in CommandCaller caller)
    {
        // A command that answers later returns an empty reply first
        if (reply.HasContent)
            Answer(reply.Text, false);
    }

    public void Answer(string text, bool done) =>
        Send(new HangarAnswer { Done = done, Text = text });

    public void AnswerList(IReadOnlyList<HangarEntry> entries, PluginConfig config) =>
        Send(
            new HangarAnswer
            {
                Done = true,
                Listed = true,
                Limit = config.MaxEntriesPerPlayer,
                // Where the default is near the player already, the choice changes nothing
                NearChoice =
                    config.PlayersMayChooseLoadPlace
                    && (
                        config.DefaultLoadMode == HangarLoadMode.OriginalPosition
                        || config.AdminSafeZonesOnly
                    ),
                Rows = entries
                    .Select(entry => new HangarRow
                    {
                        Id = entry.Id,
                        Name = entry.GridName,
                        Grids = entry.GridCount,
                        Blocks = entry.Blocks,
                        Pcu = entry.Pcu,
                        Saved = HangarStorage.FormatDate(entry.SavedUtc),
                        Zone = entry.Zone,
                    })
                    .ToList(),
            }
        );

    public void AnswerInfo(HangarEntry entry) =>
        Send(
            new HangarAnswer
            {
                Done = true,
                Details = new HangarDetails
                {
                    Id = entry.Id,
                    Owner = entry.OwnerName,
                    Kind = entry.GridKind.ToString(),
                    Static = entry.StaticGridCount,
                    Large = entry.LargeGridCount,
                    Small = entry.SmallGridCount,
                    X = entry.OriginalX,
                    Y = entry.OriginalY,
                    Z = entry.OriginalZ,
                },
            }
        );

    private void Send(HangarAnswer answer)
    {
        answer.Tag = HangarProtocol.AnswerTag;
        answer.Version = HangarProtocol.Version;
        answer.Seq = seq;
        MyAPIGateway.Multiplayer.SendMessageTo(
            HangarProtocol.Channel,
            MyAPIGateway.Utilities.SerializeToBinary(answer),
            steamId
        );
    }
}
