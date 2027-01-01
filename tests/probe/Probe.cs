using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using HarmonyLib;
using PluginSdk.Commands;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using SpaceEngineers.Game.Entities.Blocks;
using SpaceEngineers.Game.Entities.Blocks.SafeZone;
using SpaceEngineers.Game.EntityComponents.Blocks;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.Game.ObjectBuilders.Components;
using VRage.ModAPI;
using VRage.ObjectBuilders;
using VRage.Plugins;
using VRageMath;

namespace HangarProbe;

// Test hooks of the Hangar suite: grids, ownership and inventories on the server,
// the plugin config and stored cooldowns changed at runtime. Reaches Hangar by
// reflection, so it needs no build dependency on it.
public class Probe : IPlugin
{
    public void Init(object gameInstance) =>
        ServerCommands.Register(Assembly.GetExecutingAssembly(), typeof(ProbeCommands));

    private bool watching;

    // Not in Init, where Hangar may not be loaded yet
    public void Update()
    {
        if (watching)
            return;
        watching = true;
        ScreenAnswers.Watch();
    }

    public void Dispose() { }
}

// What Hangar answers to the mod's screen: written to the server's output, as the mod writes what
// the screen takes, and sent without a request for the tests of what the screen does then
public static class ScreenAnswers
{
    private const BindingFlags Any =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    /// <summary>Adds a row without a proper id to each list</summary>
    public static bool AddBadRow;

    private static Type Find(string name) =>
        AppDomain
            .CurrentDomain.GetAssemblies()
            .Where(a => a.GetType("ServerPlugin.HangarStorage") != null)
            .Select(a => a.GetType(name))
            .FirstOrDefault(t => t != null);

    private static object Field(object target, string name) =>
        target.GetType().GetField(name, Any).GetValue(target);

    private static void Set(object target, string name, object value) =>
        target.GetType().GetField(name, Any).SetValue(target, value);

    public static void Watch()
    {
        var send = Find("ServerPlugin.HangarScreen")?.GetMethod("Send", Any);
        if (send != null)
            new Harmony("HangarProbe.Answers").Patch(
                send,
                prefix: new HarmonyMethod(typeof(ScreenAnswers), nameof(AddRow)),
                postfix: new HarmonyMethod(typeof(ScreenAnswers), nameof(Write))
            );
    }

    public static void AddRow(object answer)
    {
        if (AddBadRow && (bool)Field(answer, "Listed"))
            ((IList)Field(answer, "Rows")).Add(Row("short", "Bad row"));
    }

    public static void Write(object answer, ulong ___steamId)
    {
        var rows = (IList)Field(answer, "Rows");
        var details = Field(answer, "Details");
        var what =
            (bool)Field(answer, "Listed") ? $"list of {rows.Count}"
            : details != null ? $"details of {Field(details, "Id")}"
            : Field(answer, "Text");
        var done = (bool)Field(answer, "Done") ? "done" : "refused";
        Console.WriteLine(
            $"Hangar probe: answer to {___steamId} {Field(answer, "Seq")} {done}: {what}"
        );
    }

    private static object Row(string id, string name)
    {
        var row = Activator.CreateInstance(Find("HangarMod.HangarRow"));
        Set(row, "Id", id);
        Set(row, "Name", name);
        return row;
    }

    public static void Send(ulong steamId, int seq, string kind, string id)
    {
        var protocol = Find("HangarMod.HangarProtocol");
        var type = Find("HangarMod.HangarAnswer");
        var answer = Activator.CreateInstance(type);
        Set(answer, "Tag", protocol.GetField("AnswerTag").GetValue(null));
        Set(
            answer,
            "Version",
            kind == "version" ? 99 : protocol.GetField("Version").GetValue(null)
        );
        Set(answer, "Seq", seq);
        Set(answer, "Done", true);
        switch (kind)
        {
            case "list":
                var rows = (IList)Activator.CreateInstance(type.GetField("Rows").FieldType);
                rows.Add(Row(id, "Not asked for"));
                Set(answer, "Listed", true);
                Set(answer, "Rows", rows);
                break;
            case "details":
                var details = Activator.CreateInstance(Find("HangarMod.HangarDetails"));
                Set(details, "Id", id);
                Set(details, "Owner", "Not asked for");
                Set(answer, "Details", details);
                break;
            default:
                Set(answer, "Text", "Not asked for");
                break;
        }
        var toBinary = typeof(IMyUtilities)
            .GetMethod(nameof(IMyUtilities.SerializeToBinary))
            .MakeGenericMethod(type);
        MyAPIGateway.Multiplayer.SendMessageTo(
            (ushort)protocol.GetField("Channel").GetValue(null),
            (byte[])toBinary.Invoke(MyAPIGateway.Utilities, new[] { answer }),
            steamId
        );
    }
}

[CommandRoot("hgprobe", "HangarProbe", "Hangar test hooks")]
public sealed class ProbeCommands : CommandModule
{
    private const BindingFlags Any =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    // The operational state in the config, which `config` leaves alone
    private static readonly string[] State = { "HangarEntries", "Cooldowns", "StorageRoot" };

    private static object Plugin =>
        AppDomain
            .CurrentDomain.GetAssemblies()
            .Select(a =>
                a.GetType("ServerPlugin.HangarStorage") != null
                    ? a.GetType("ServerPlugin.Plugin")
                    : null
            )
            .First(t => t != null)
            .GetProperty("Instance")
            .GetValue(null);

    private static object Get(object target, string name) =>
        target.GetType().GetProperty(name, Any)?.GetValue(target)
        ?? target.GetType().GetField(name, Any)?.GetValue(target);

    private static object Config => Get(Plugin, "PluginConfig");

    private static object Storage => Get(Plugin, "Storage");

    private static bool Clustered => Get(Storage, "store").GetType().Name != "ConfigHangarStore";

    private static string StorageRoot => (string)Get(Storage, "StorageRoot");

    private static void SaveConfig() =>
        Plugin.GetType().GetMethod("SaveConfig").Invoke(Plugin, null);

    private static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    private static string V(Vector3D v) => $"{F(v.X)},{F(v.Y)},{F(v.Z)}";

    private static List<MyCubeGrid> Named(string name) =>
        MyEntities
            .GetEntities()
            .OfType<MyCubeGrid>()
            .Where(g => g.DisplayName == name && !g.MarkedForClose)
            .OrderByDescending(g => g.BlocksCount)
            .ToList();

    private static List<MyCubeGrid> Group(MyCubeGrid grid) =>
        MyCubeGridGroups.Static.Physical.GetGroup(grid)?.Nodes.Select(n => n.NodeData).ToList()
        ?? new List<MyCubeGrid> { grid };

    [Command(
        "config",
        "Puts the Hangar options back to their defaults, then sets Name=value pairs."
    )]
    [Permission(MyPromoteLevel.Admin)]
    public string SetConfig(params string[] options)
    {
        object config = Config;
        Type type = config.GetType();
        object defaults = Activator.CreateInstance(type);
        var values = options
            .Select(o => o.Split(new[] { '=' }, 2))
            .ToDictionary(p => p[0], p => p[1]);
        foreach (string unknown in values.Keys.Where(k => type.GetProperty(k) == null))
            return $"Probe config: no option {unknown}";

        foreach (
            PropertyInfo property in type.GetProperties(
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
            )
        )
        {
            if (!property.CanWrite || State.Contains(property.Name))
                continue;
            object value = values.TryGetValue(property.Name, out string text)
                ? Parse(property.PropertyType, text)
                : property.GetValue(defaults);
            property.SetValue(config, value);
        }

        return "Probe config: done";
    }

    private static object Parse(Type type, string text)
    {
        if (type.IsEnum)
            return Enum.Parse(type, text);
        if (type == typeof(List<string>))
            return text.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).ToList();
        return Convert.ChangeType(text, type, CultureInfo.InvariantCulture);
    }

    [Command("wipe", "Deletes every stored entry, cooldown and grid blob.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Wipe()
    {
        if (Clustered)
        {
            // The folder appears with the first record
            string players = Path.Combine(StorageRoot, "Players");
            if (Directory.Exists(players))
                foreach (string file in Directory.GetFiles(players))
                    File.Delete(file);
        }
        else
        {
            object config = Config;
            foreach (string name in new[] { "HangarEntries", "Cooldowns" })
            {
                PropertyInfo property = config.GetType().GetProperty(name);
                property.SetValue(config, Activator.CreateInstance(property.PropertyType));
            }
            SaveConfig();
        }

        string blobs = Path.Combine(StorageRoot, "GridBlobs");
        if (Directory.Exists(blobs))
            Directory.Delete(blobs, true);
        Directory.CreateDirectory(blobs);
        return "Probe wipe: done";
    }

    [Command("cooldown", "Moves a player's last save into the past by this many minutes.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Cooldown(ulong steamId, double minutesAgo) =>
        MoveCooldown(steamId, minutesAgo, "LastSaveUtc");

    [Command("loadcooldown", "Moves a player's last load into the past by this many minutes.")]
    [Permission(MyPromoteLevel.Admin)]
    public string LoadCooldown(ulong steamId, double minutesAgo) =>
        MoveCooldown(steamId, minutesAgo, "LastLoadUtc");

    private string MoveCooldown(ulong steamId, double minutesAgo, string field)
    {
        string stamp = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo).ToString("O");
        string id = steamId.ToString(CultureInfo.InvariantCulture);
        if (Clustered)
        {
            string path = Path.Combine(StorageRoot, "Players", id + ".xml");
            if (!File.Exists(path))
                return "Probe cooldown: no state";
            XDocument document = XDocument.Load(path);
            document.Root.Element(field).Value = stamp;
            document.Save(path);
            return "Probe cooldown: done";
        }

        var cooldowns = (IList)Get(Config, "Cooldowns");
        for (int i = 0; i < cooldowns.Count; i++)
        {
            if ((string)Get(cooldowns[i], "SteamId") != id)
                continue;
            object cooldown = cooldowns[i];
            cooldown.GetType().GetProperty(field).SetValue(cooldown, stamp);
            cooldowns[i] = cooldown;
            SaveConfig();
            return "Probe cooldown: done";
        }

        return "Probe cooldown: no state";
    }

    [Command("grid", "The grids of this name on the server; details of the biggest.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Grid(string name)
    {
        List<MyCubeGrid> grids = Named(name);
        if (grids.Count == 0)
            return "Probe grid: count=0";

        MyCubeGrid grid = grids[0];
        List<MyCubeGrid> group = Group(grid);
        IEnumerable<MyCubeBlock> fat = group.SelectMany(g => g.GetFatBlocks());
        string owners = string.Join(
            ",",
            fat.Where(b => b.IDModule != null)
                .GroupBy(b => b.OwnerId)
                .OrderBy(g => g.Key)
                .Select(g => $"{g.Key}:{g.Count()}")
        );
        int pilots = fat.OfType<MyShipController>().Count(c => c.Pilot != null);
        return $"Probe grid: count={grids.Count} id={grid.EntityId} blocks={grid.BlocksCount} "
            + $"static={grid.IsStatic} pos={V(grid.PositionComp.GetPosition())} "
            + $"center={V(grid.PositionComp.WorldVolume.Center)} radius={F(grid.PositionComp.WorldVolume.Radius)} "
            + $"group={group.Count} groupblocks={group.Sum(g => g.BlocksCount)} owners={owners} pilots={pilots}";
    }

    [Command(
        "clearspots",
        "Random spheres far out in the world through Hangar's free spot search: how many cases, and how many came out inside a sphere."
    )]
    [Permission(MyPromoteLevel.Admin)]
    public string ClearSpots(int cases)
    {
        MethodInfo search = Plugin
            .GetType()
            .Assembly.GetType("ServerPlugin.GridSpheres", true)
            .GetMethod("ClearSpots", Any);
        var random = new Random(930);
        double Next(double range) => (random.NextDouble() * 2 - 1) * range;
        int bad = 0;
        for (int i = 0; i < cases; i++)
        {
            var center = new Vector3D(Next(5e6), Next(5e6), Next(5e6));
            var ship = new BoundingSphereD(center, 1 + random.NextDouble() * 50);
            var others = Enumerable
                .Range(0, 1 + random.Next(30))
                .Select(_ => new BoundingSphereD(
                    center + new Vector3D(Next(300), Next(300), Next(300)),
                    1 + random.NextDouble() * 300
                ))
                .ToList();
            var spots =
                (IEnumerable<Vector3D>)
                    search.Invoke(
                        null,
                        new object[] { ship, (IReadOnlyList<BoundingSphereD>)others, 0.0 }
                    );
            foreach (Vector3D spot in spots)
                if (others.Any(o => o.Intersects(new BoundingSphereD(spot, ship.Radius))))
                    bad++;
        }

        return $"Probe clearspots: cases={cases} bad={bad}";
    }

    [Command("items", "The items in every inventory of a grid and the grids connected to it.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Items(string name)
    {
        List<MyCubeGrid> grids = Named(name);
        if (grids.Count == 0)
            return "Probe items: no grid";

        IEnumerable<string> items = Group(grids[0])
            .SelectMany(g => g.GetFatBlocks())
            .SelectMany(b => Enumerable.Range(0, b.InventoryCount).Select(b.GetInventory))
            .SelectMany(i => i.GetItems())
            .GroupBy(i => i.Content.SubtypeName)
            .OrderBy(g => g.Key)
            .Select(g => $"{g.Key}={F((double)g.Sum(i => (double)i.Amount))}");
        return "Probe items: " + string.Join(" ", items);
    }

    [Command("fill", "Puts components into the first cargo container of a grid.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Fill(string name, string subtype, int amount)
    {
        MyCargoContainer cargo = Named(name)
            .FirstOrDefault()
            ?.GetFatBlocks()
            .OfType<MyCargoContainer>()
            .FirstOrDefault();
        if (cargo == null)
            return "Probe fill: no cargo container";

        var id = new MyDefinitionId(typeof(MyObjectBuilder_Component), subtype);
        var item = (MyObjectBuilder_PhysicalObject)MyObjectBuilderSerializer.CreateNewObject(id);
        cargo.GetInventory().AddItems(amount, item);
        return $"Probe fill: {amount} {subtype}";
    }

    [Command("own", "Gives the first terminal blocks of a grid to an identity.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Own(string name, long identityId, int count)
    {
        MyCubeGrid grid = Named(name).FirstOrDefault();
        if (grid == null)
            return "Probe own: no grid";

        List<MyCubeBlock> blocks = grid.GetFatBlocks()
            .Where(b => b.IDModule != null)
            .OrderBy(b => b.Position.X)
            .ThenBy(b => b.Position.Y)
            .ThenBy(b => b.Position.Z)
            .Take(count)
            .ToList();
        foreach (MyCubeBlock block in blocks)
            block.ChangeOwner(identityId, MyOwnershipShareModeEnum.None);
        return $"Probe own: {blocks.Count}";
    }

    [Command("attach", "Builds the rotor head of the first rotor base of a grid.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Attach(string name)
    {
        MyMechanicalConnectionBlockBase stator = Named(name)
            .FirstOrDefault()
            ?.GetFatBlocks()
            .OfType<MyMechanicalConnectionBlockBase>()
            .FirstOrDefault();
        if (stator == null)
            return "Probe attach: none";

        if (stator.TopGrid == null)
            typeof(MyMechanicalConnectionBlockBase)
                .GetMethod("RecreateTop", Any)
                .Invoke(
                    stator,
                    new object[]
                    {
                        stator.OwnerId,
                        MyMechanicalConnectionBlockBase.MyTopBlockSize.Normal,
                        true,
                    }
                );
        return $"Probe attach: top={stator.TopGrid?.EntityId ?? 0}";
    }

    [Command("connect", "Locks the first connector of a grid to the one in front of it.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Connect(string name)
    {
        var connector = Named(name)
            .FirstOrDefault()
            ?.GetFatBlocks()
            .OfType<Sandbox.ModAPI.Ingame.IMyShipConnector>()
            .FirstOrDefault();
        if (connector == null)
            return "Probe connect: none";

        connector.Connect();
        return $"Probe connect: status={connector.Status}";
    }

    [Command("move", "Moves a grid by this many meters, without its physics in the way.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Move(string name, double dx, double dy, double dz)
    {
        MyCubeGrid grid = Named(name).FirstOrDefault();
        if (grid == null)
            return "Probe move: no grid";

        MatrixD matrix = grid.WorldMatrix;
        matrix.Translation += new Vector3D(dx, dy, dz);
        grid.Teleport(matrix);
        return $"Probe move: pos={V(grid.PositionComp.GetPosition())}";
    }

    [Command("seat", "Seats a player in the first cockpit of a grid, the way the mod API does.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Seat(string name, long identityId)
    {
        var cockpit = Named(name)
            .FirstOrDefault()
            ?.GetFatBlocks()
            .OfType<MyCockpit>()
            .FirstOrDefault();
        var character = MySession.Static.Players.TryGetIdentity(identityId)?.Character;
        if (cockpit == null || character == null)
            return "Probe seat: no cockpit or character";

        ((Sandbox.ModAPI.IMyCockpit)cockpit).AttachPilot(character);
        return "Probe seat: requested";
    }

    [Command(
        "teleport",
        "Teleports a player the way the admin teleport does, for players without the right."
    )]
    [Permission(MyPromoteLevel.Admin)]
    public string Teleport(ulong steamId, double x, double y, double z)
    {
        typeof(MyMultiplayer)
            .GetMethod("OnTeleport", Any)
            .Invoke(null, new object[] { steamId, new Vector3D(x, y, z) });
        return "Probe teleport: done";
    }

    private static readonly List<MyEntity> Zones = new List<MyEntity>();
    private static string lastLoad = "none";

    [Command("zone", "Makes an admin safe zone of this name, a sphere that allows everything.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Zone(string name, double x, double y, double z, float radius)
    {
        var zone = new MyObjectBuilder_SafeZone
        {
            PositionAndOrientation = new MyPositionAndOrientation(
                MatrixD.CreateTranslation(new Vector3D(x, y, z))
            ),
            PersistentFlags = MyPersistentEntityFlags2.InScene,
            Shape = MySafeZoneShape.Sphere,
            Radius = radius,
            Enabled = true,
            AllowedActions = MySafeZoneAction.All,
            // The default, a whitelist, would keep everyone out
            AccessTypePlayers = MySafeZoneAccess.Blacklist,
            AccessTypeFactions = MySafeZoneAccess.Blacklist,
            AccessTypeGrids = MySafeZoneAccess.Blacklist,
            AccessTypeFloatingObjects = MySafeZoneAccess.Blacklist,
            Name = name,
            DisplayName = name,
        };
        Zones.Add(MyEntities.CreateFromObjectBuilderAndAdd(zone, false));
        return "Probe zone: done";
    }

    [Command("unzone", "Removes the safe zones the probe made.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Unzone()
    {
        foreach (MyEntity zone in Zones)
            MySessionComponentSafeZones.RemoveSafeZone((MySafeZone)zone);
        Zones.Clear();
        return "Probe unzone: done";
    }

    [Command(
        "zoneblock",
        "Switches the zone of a grid's safe zone block as its terminal does: on (it starts up), off, "
            + "now (skips the start-up time), powerless or powered (the grid's batteries), or state."
    )]
    [Permission(MyPromoteLevel.Admin)]
    public string ZoneBlock(string name, string what = "state")
    {
        var grid = Named(name).FirstOrDefault();
        var block = grid?.GetFatBlocks<MySafeZoneBlock>().FirstOrDefault();
        if (block == null)
            return "Probe zoneblock: none";

        var api = (SpaceEngineers.Game.ModAPI.IMySafeZoneBlock)block;
        var manager = block.Components.Get<MySafeZoneComponent>();
        var kind = typeof(MySafeZoneComponent);
        switch (what)
        {
            // Not EnableSafeZone: that one wants the player who asked as the event's sender
            case "on":
                kind.GetField("m_timeLeft", Any).SetValue(manager, TimeSpan.FromHours(1));
                kind.GetMethod("SafeZoneCreate_Server", Any)
                    .Invoke(manager, new object[] { false });
                break;
            case "off":
                kind.GetMethod("SafeZoneRemove_Server", Any).Invoke(manager, null);
                break;
            case "now":
                kind.GetMethod("UpdateSafeZoneEnabled", Any)
                    .Invoke(manager, new object[] { ZoneOf(manager), true });
                break;
            case "powerless":
            case "powered":
                foreach (var battery in grid.GetFatBlocks<MyBatteryBlock>())
                    battery.Enabled = what == "powered";
                break;
        }
        var zone = ZoneOf(manager);
        return $"Probe zoneblock: switch={api.IsSafeZoneEnabled()} zone={zone?.Enabled ?? false} working={block.IsWorking}";
    }

    private static MySafeZone ZoneOf(MySafeZoneComponent manager) =>
        MyEntities.TryGetEntityById(manager.SafeZoneEntityId, out var entity)
            ? entity as MySafeZone
            : null;

    private static readonly List<IMyVoxelMap> Asteroids = new List<IMyVoxelMap>();

    [Command(
        "asteroid",
        "Makes a round stone asteroid of this radius around a point; inside=whether a grid of this name is in rock."
    )]
    [Permission(MyPromoteLevel.Admin)]
    public string Asteroid(double x, double y, double z, float radius, string name = "")
    {
        var center = new Vector3D(x, y, z);
        var voxels = MyAPIGateway.Session.VoxelMaps;
        int size = 64;
        while (size < 2 * radius + 16)
            size *= 2;
        IMyVoxelMap map = voxels.CreateVoxelMap(
            "HangarProbeAsteroid" + Asteroids.Count,
            voxels.CreateStorage(new Vector3I(size)),
            center - size / 2.0,
            0
        );
        // At once, where the mod API's FillInShape only sends a request
        Sandbox.Engine.Voxels.MyVoxelGenerator.FillInShape(
            (Sandbox.Game.Entities.MyVoxelBase)map,
            new Sandbox.Engine.Voxels.MyShapeSphere { Center = center, Radius = radius },
            0
        );
        Asteroids.Add(map);
        MyCubeGrid grid = Named(name).FirstOrDefault();
        BoundingSphereD volume = grid?.PositionComp.WorldVolume ?? new BoundingSphereD(center, 1);
        bool inside =
            Sandbox.Game.World.MySession.Static.VoxelMaps.GetOverlappingWithSphere(ref volume)
            != null;
        return $"Probe asteroid: inside={inside}";
    }

    [Command("set", "Sets Name=value pairs of the Hangar options, leaving the others as they are.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Set(params string[] options)
    {
        object config = Config;
        foreach (string option in options)
        {
            string[] pair = option.Split(new[] { '=' }, 2);
            PropertyInfo property = config.GetType().GetProperty(pair[0]);
            if (property == null)
                return $"Probe set: no option {pair[0]}";
            property.SetValue(config, Parse(property.PropertyType, pair[1]));
        }
        SaveConfig();
        return "Probe set: done";
    }

    [Command("unasteroid", "Removes the asteroids the probe made.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Unasteroid()
    {
        foreach (IMyVoxelMap map in Asteroids)
            map.Close();
        Asteroids.Clear();
        return "Probe unasteroid: done";
    }

    [Command(
        "forgetreminders",
        "Makes Hangar remind every player of !hangar undo on their next load again."
    )]
    [Permission(MyPromoteLevel.Admin)]
    public string ForgetReminders()
    {
        ((HashSet<ulong>)Get(Storage, "reminded")).Clear();
        return "Probe forgetreminders: done";
    }

    [Command("answer", "Sends the mod's screen an answer: list, details, text or version.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Answer(ulong steamId, int seq, string kind, string id)
    {
        ScreenAnswers.Send(steamId, seq, kind, id);
        return "Probe answer: sent";
    }

    [Command(
        "badrow",
        "Adds a row without a proper id to the lists for the mod's screen: on or off."
    )]
    [Permission(MyPromoteLevel.Admin)]
    public string BadRow(string mode)
    {
        ScreenAnswers.AddBadRow = mode == "on";
        return "Probe badrow: " + mode;
    }

    private static string denied;

    // A prefix on the host's command dispatcher, as Essentials has one for its command rules
    public static bool DenyPrefix(
        string message,
        in CommandCaller caller,
        ICommandResponder responder,
        ref bool __result
    )
    {
        if (
            string.IsNullOrEmpty(denied)
            || !(message + " ").StartsWith("!" + denied + " ", StringComparison.OrdinalIgnoreCase)
        )
            return true;
        responder.Send(CommandReply.Error($"!{denied} is denied here."), caller);
        __result = true;
        return false;
    }

    [Command("deny", "Denies a command to everyone, or none again: a command path or off.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Deny(params string[] path)
    {
        if (denied == null)
            new Harmony("HangarProbe.Deny").Patch(
                AccessTools.Method(typeof(CommandDispatcher), nameof(CommandDispatcher.Handle)),
                prefix: new HarmonyMethod(typeof(ProbeCommands), nameof(DenyPrefix))
            );
        var command = string.Join(" ", path);
        denied = command == "off" ? "" : command;
        return "Probe deny: " + command;
    }

    // refuse: the hook refuses every load; allow: it lets them through; off: no hook. Both
    // record the last call, which `hook last` shows.
    [Command("hook", "Sets Hangar's BeforeLoad hook: refuse, allow, off or last.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Hook(string mode)
    {
        if (mode == "last")
            return "Probe hook: " + lastLoad;

        Func<long, string, string, int, string> hook = (identity, saved, here, pcu) =>
        {
            lastLoad = $"saved={saved}|here={here}|pcu={pcu}";
            return mode == "refuse" ? "Probe refuses: " + lastLoad : null;
        };
        lastLoad = "none";
        Plugin
            .GetType()
            .Assembly.GetType("ServerPlugin.HangarHooks")
            .GetField("BeforeLoad")
            .SetValue(null, mode == "off" ? null : hook);
        return "Probe hook: " + mode;
    }

    // The grid and what is mechanically attached to it, for the player, as another plugin does
    [Command(
        "store",
        "Calls HangarHooks.Store on a grid, for a player, with this point for the zone."
    )]
    [Permission(MyPromoteLevel.Admin)]
    public string Store(string name, ulong steamId, double x, double y, double z)
    {
        var grid = Named(name).First();
        var grids = MyCubeGridGroups
            .Static.Mechanical.GetGroup(grid)
            .Nodes.Select(n => n.NodeData)
            .ToList();
        var (stored, full, error) = ((bool, bool, string))
            Plugin
                .GetType()
                .Assembly.GetType("ServerPlugin.HangarHooks")
                .GetMethod("Store")
                .Invoke(null, new object[] { steamId, "Stored", grids, new Vector3D(x, y, z) });
        return $"Probe store: stored={stored}|full={full}|error={error}";
    }

    private static string lastStore = "none";

    // As Octahedron's shipyard does: the store runs on, the result comes later (SE-2286)
    [Command(
        "storeasync",
        "Calls HangarHooks.StoreAsync on a grid, for a player, with this point for the zone; storeasync last gives the result."
    )]
    [Permission(MyPromoteLevel.Admin)]
    public string StoreAsync(string name, ulong steamId, double x, double y, double z)
    {
        var grid = Named(name).First();
        var grids = MyCubeGridGroups
            .Static.Mechanical.GetGroup(grid)
            .Nodes.Select(n => n.NodeData)
            .ToList();
        lastStore = "running";
        Action<bool, bool, string> done = (stored, full, error) =>
            lastStore = $"stored={stored}|full={full}|error={error}";
        Plugin
            .GetType()
            .Assembly.GetType("ServerPlugin.HangarHooks")
            .GetMethod("StoreAsync")
            .Invoke(null, new object[] { steamId, "Stored", grids, new Vector3D(x, y, z), done });
        return "Probe storeasync: " + lastStore;
    }

    // As Octahedron's Hangar wealth does: an entry's blob by its BlobPath, wherever the store is (SE-2399)
    [Command("readblob", "Calls HangarStorage.ReadBlob: the blob's size in bytes, or missing.")]
    [Permission(MyPromoteLevel.Admin)]
    public string ReadBlob(string blobPath)
    {
        var read = (System.Threading.Tasks.Task<byte[]>)
            Storage.GetType().GetMethod("ReadBlob").Invoke(Storage, new object[] { blobPath });
        if (!read.Wait(TimeSpan.FromSeconds(20)))
            return "Probe readblob: no answer";
        return "Probe readblob: " + (read.Result?.Length.ToString() ?? "missing");
    }

    // As Octahedron's bridge moves do: past the slot limit (SE-2486); storelast gives the result
    [Command(
        "storeover",
        "Calls HangarHooks.StoreOverLimitAsync on a grid, for a player, with this point for the zone."
    )]
    [Permission(MyPromoteLevel.Admin)]
    public string StoreOver(
        string name,
        ulong steamId,
        double x,
        double y,
        double z,
        string test = ""
    )
    {
        var grid = Named(name).First();
        var grids = MyCubeGridGroups
            .Static.Mechanical.GetGroup(grid)
            .Nodes.Select(n => n.NodeData)
            .ToList();
        if (test.Length != 0)
        {
            var child = grids.Single(g => g != grid);
            switch (test)
            {
                case "partial":
                    grids.Remove(child);
                    break;
                case "turn":
                    child.Physics.AngularVelocity = new Vector3(0, 0.01f, 0);
                    break;
                case "move":
                    child.Physics.LinearVelocity = new Vector3(0.2f, 0, 0);
                    break;
                default:
                    throw new ArgumentException(test);
            }
        }
        lastStore = "running";
        Action<bool, bool, string> done = (stored, full, error) =>
            lastStore = $"stored={stored}|full={full}|error={error}";
        Plugin
            .GetType()
            .Assembly.GetType("ServerPlugin.HangarHooks")
            .GetMethod("StoreOverLimitAsync")
            .Invoke(null, new object[] { steamId, "Stored", grids, new Vector3D(x, y, z), done });
        return "Probe storeover: " + lastStore;
    }

    [Command("storelast", "The result of the last storeasync or storeover, or running.")]
    [Permission(MyPromoteLevel.Admin)]
    public string StoreLast() => "Probe storelast: " + lastStore;

    // SE-2286: what a cluster handover tells Hangar about a grid, called directly: these nodes have
    // no Gateway, so no real handover reaches them
    [Command(
        "handover",
        "Calls Hangar's grid handover hook for the biggest grid of this name: leaving, left or stayed."
    )]
    [Permission(MyPromoteLevel.Admin)]
    public string Handover(string step, string name)
    {
        var grid = Named(name).First();
        var type = Plugin.GetType().Assembly.GetType("ServerPlugin.StoresInFlight+Handover", true);
        var hook = Activator.CreateInstance(type, true);
        var method = step switch
        {
            "leaving" => "Leaving",
            "left" => "Left",
            "stayed" => "Stayed",
            _ => throw new ArgumentException("leaving, left or stayed"),
        };
        type.GetMethod(method).Invoke(hook, new object[] { grid.EntityId });
        return "Probe handover: " + step;
    }

    private static readonly HashSet<long> frozen = new HashSet<long>();

    // SE-2466: the cluster's frozen mark of a handover or a drain, set the way ClusterRuntime publishes
    // it: these nodes have no cluster plugin
    [Command(
        "freeze",
        "Marks the grids of this name frozen for a handover, or clears every mark: on or off."
    )]
    [Permission(MyPromoteLevel.Admin)]
    public string Freeze(string step, string name = "")
    {
        if (step == "on")
            frozen.UnionWith(Named(name).Select(g => g.EntityId));
        else
            frozen.Clear();
        AppDomain.CurrentDomain.SetData(
            "CometWorks.Cluster.IsFrozen",
            frozen.Count == 0 ? null : (Func<long, bool>)frozen.Contains
        );
        return "Probe freeze: " + step;
    }

    [Command("grind", "Removes one block of the biggest grid of this name.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Grind(string name)
    {
        var grid = Named(name).First();
        grid.RazeBlock(grid.GetBlocks().Last().Position);
        return "Probe grind: done";
    }

    private static IEnumerable<MyLandingGear> GearsOf(string name) =>
        Named(name).First().GetFatBlocks().OfType<MyLandingGear>().OrderBy(g => g.Position.X);

    [Command(
        "gears",
        "AutoLock and lock mode of the landing gears of the biggest grid of this name."
    )]
    [Permission(MyPromoteLevel.Admin)]
    public string Gears(string name) =>
        "Probe gears: "
        + string.Join(" ", GearsOf(name).Select(g => $"autolock={g.AutoLock} mode={g.LockMode}"));

    [Command("autolock", "Sets AutoLock on the landing gears of the biggest grid of this name.")]
    [Permission(MyPromoteLevel.Admin)]
    public string AutoLock(string name, bool on)
    {
        foreach (var gear in GearsOf(name))
            ((SpaceEngineers.Game.ModAPI.Ingame.IMyLandingGear)gear).AutoLock = on;
        return "Probe autolock: done";
    }

    [Command("lockgears", "Locks the landing gears of the biggest grid of this name.")]
    [Permission(MyPromoteLevel.Admin)]
    public string LockGears(string name)
    {
        foreach (var gear in GearsOf(name))
            ((SpaceEngineers.Game.ModAPI.Ingame.IMyLandingGear)gear).Lock();
        return "Probe lockgears: done";
    }

    [Command("patched", "The game methods Hangar's Harmony patches are on.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Patched() =>
        "Probe patched: "
        + string.Join(
            " ",
            Harmony
                .GetAllPatchedMethods()
                .Where(m => Harmony.GetPatchInfo(m).Owners.Contains("Hangar"))
                .Select(m => m.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
        );
}
