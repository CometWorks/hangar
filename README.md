# Hangar

Space Engineers server plugin for Magnetar: players store their grids in a hangar and load them
again later. An optional mod adds a screen to the chat commands.

## Prerequisites

- [Python 3.12](https://python.org) (requires 3.12 or newer)
- [Magnetar](https://magnetar.se) — the Space Engineers server with plugin support
- [.NET Framework 4.8.1 Developer Pack](https://dotnet.microsoft.com/en-us/download/dotnet-framework/net481) and
  [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

## Projects

- `ServerPlugin` - Magnetar plugin entry point and server runtime code.
- `Shared` - common plugin helpers and interfaces.
- `Mod` - the Hangar mod with the screen. The game compiles its scripts, so it isn't in the
  solution and the build doesn't touch it.

## Build

Install the Space Engineers Dedicated Server build references and the .NET SDK required by the project, then build:

```sh
dotnet build Hangar.sln -c Debug
```

The plugin output is:

```text
ServerPlugin/bin/Debug/net10.0/Hangar.dll
```

The plugin version lives in `Version.Build.props`, which **is** committed and imported by
`Directory.Build.props`. Bump the version there at a single place.

`Directory.Build.props` auto-detects the Dedicated Server (`Dedicated64`) and the Magnetar
installation (`Magnetar`) on Windows and Linux. To override them, set them in
`Directory.Build.props.user`, which is not committed. `setup.py` writes that file with the
auto-detected Dedicated Server folder.

## Configuration

Magnetar stores configuration through the Plugin SDK config system.
An empty `StorageRoot` keeps the declared default in configuration and resolves to
`Space Engineers user data/Hangar` on a standalone server.

In a cluster, Hangar ignores `StorageRoot` and uses
`PluginStorage.GetSharedDirectory` automatically. Grid blobs and per-player entry
indexes/cooldowns live there; operational changes never rewrite the canonical
Plugin SDK configuration on individual nodes. Per-player file locks coordinate
slot limits, cooldowns and consumption across nodes. Broadcasts are not used as
the source of truth because starting nodes would miss earlier messages.

`AdminSafeZonesOnly` keeps saving and loading inside admin safe zones, the ones an admin
or the world made rather than a safe zone block, such as a world's trade stations. An
entry remembers the zone it was saved in. A grid loaded in that zone goes back where it
was saved; in another zone it loads near the player and is pulled inside the zone, and a
zone with no room for it refuses the load.

`SaveCooldownMinutes` and `LoadCooldownMinutes` are separate: a player waits the one after a
successful save before saving again, and the other after a successful load before loading again.
A failed command starts neither. The load cooldown is off by default; `!hangar undo` takes none.

`EnemyBlocksSaveKilometers` (default 0, off) keeps players from storing a grid out of a fight:
when an online enemy player is within that many kilometers of the grids' bounding sphere, the
save is refused. The enemy's character counts, or what it controls: a cockpit, a turret, a
remote-controlled ship. Enemies are as the game reckons them, so two players without a faction
are enemies. Only a player's own save is checked, not the `Store` hooks, and in a
cluster only the players on the node the grid is on.

A player can't store a grid while its own safe zone is on. `!hangar save` and `!hangar undo` are
refused while the zone of a safe zone block is switched on, on any of the grids that would go into
the hangar: subgrids too, and docked grids with `IncludeConnectedGrids`. The reply names the grid
and the block. The switch in the block's terminal counts, so a zone that is still starting up is on
too. Once the player switches it off, or the game does because the block ran out of zone chips or
power, the grid can be stored. A ship or a station that is merely inside a zone is stored as
usual. The `Store` hooks don't check this. The rule has no option.

`DefaultLoadMode` says where a loaded grid comes back, `NearPlayer` or `OriginalPosition`. By
default it is in front of the player, and players may ask for that with
`!hangar load <grid> true` in the other mode as well. Two options change that; at their
defaults Hangar behaves as it did before they came:

- `PlayersMayChooseLoadPlace` (default on). Off: `!hangar load <grid> true` is refused, the
  default mode decides for everyone and `!hangar help` doesn't mention the `true`.
- `LoadClearOfGridSpheres` (default off). On: a grid loaded at its original position, however
  far that is from the player, must also stay clear of other grids' bounding spheres. When its
  sphere would meet one, on any cluster node, it goes to the nearest spot clear of all of them
  and of the terrain, within 10 km, and the reply says how far it moved. So a ship stored from
  inside a station's shipyard comes back outside the station. Off, it is moved aside only when
  its box hits something. `AdminSafeZonesOnly` places grids its own way and doesn't use this.

Bases and ships have options of their own. An entry with a static grid is a base, any other
entry a ship:

- `StaticLoadIgnoresTerrain` (default on) and `DynamicLoadIgnoresTerrain` (default off). On:
  planets and asteroids don't count where the grid comes back, also when it is moved aside, so a
  base built into the ground goes back into the ground. Other grids still count. Off: a grid
  moved aside goes to a spot clear of the terrain too, which for a base built into the ground
  can be on the surface.
- `StaticLoadMovesAside` (default off) and `DynamicLoadMovesAside` (default on). Off: a grid
  loaded at its original position comes back exactly there, and is never moved to a free spot.
  When another grid is in the way the load is refused, the player is told why and the entry
  stays. So by default a base comes back exactly where it was saved, and a ship moves aside.

A safe zone is never in the way of a load and doesn't move a grid by itself. When something else
makes the grid move aside, the free spot may be in a zone the grid reaches into at its first
spot. It stays out of every other zone when the load keeps clear of bounding spheres or ignores
terrain. Any other load, such as a ship's near the player, uses the game's own search, which
then allows all zones. A grid that starts outside every zone isn't moved into one. Whether the
zone allows the player to build or land there isn't checked.

Whatever the options, a load never puts a grid inside another grid. Each block is checked
against the grids of the node that loads it, and against the bounding spheres of the grids on
the other cluster nodes; terrain, characters and floating objects don't count here. A grid in
the way refuses the load and the entry stays.

`!hangar undo` takes back the player's latest load within `LoadUndoSeconds` (default 600, zero
turns it off), when it was a base and `StaticLoadIgnoresTerrain` is on; a ship's load can't be
undone. It is there for a base that came back into a hole the terrain has since filled, or was
moved off its spot. The grids go back into the hangar as a new entry, moved back by what the load
moved them, so a later load puts them where they were saved. They go as they are now, so
nothing taken out of them since the load comes back twice. The undo takes no cooldown and may
take a slot past the limit; a fee the `BeforeLoad` hook charged is not given back. It works
while all grids of the load are still on the node the player is on and haven't split or merged.
The first base each player loads after a server start ends with a reminder of the command,
when undo is on.

`!h` is short for `!hangar`, and `!hanger`, a common misspelling, works too. Both run the `!hangar`
command of the same name and follow the rules of `!hangar`: the same ranks, and the same command
rules of other plugins such as Essentials. A rule on the short form itself counts too, so a server
that allows only listed commands has to allow both, for example `hangar` and `h`. `!hangar help`
has the list of commands.

Other server plugins can check or charge for a load through
`ServerPlugin.HangarHooks.BeforeLoad`, which they set by reflection. Hangar calls it once
the grid's spot is found, with the player's identity id, the zone the grid was saved in,
the zone it comes back in (with `LoadClearOfGridSpheres`, always the zone it was saved in) and
its PCU. A non-null result refuses the load, and the player
gets it as the reply.

They can also store grids for a player who didn't ask, with `HangarHooks.Store`. It takes the
player's Steam id and name, the grids and a point: the entry records the admin safe zone at
that point. The grids leave the world whatever `RemoveOriginalOnSave` says. The save cooldown,
majority ownership, `AdminSafeZonesOnly` and the check for a safe zone that is on don't apply,
and the cooldown doesn't start, but the slot limit and an entry's block and PCU limits do. The
result says whether it was stored, whether the player has no free slot, and any other reason.
`HangarHooks.StoreAsync` does the same without blocking the game thread, and
`HangarHooks.StoreOverLimitAsync` also takes a slot past the limit, for grids the server moves
out of the way: the player can't save again until they are back under it.

For automatic moves through `StoreOverLimitAsync`, pass the entire logical group. The
physical and mechanical groups must contain exactly the same grids. Hangar refuses a ship
docked to another grid by a connector or locked to it by landing gear. Every member must have
physics and stay at or below 0.1 m/s and 0.1 degrees per second at both checks. Hangar checks
when it accepts the request and again before closing the grids. If the group changes or
starts moving while the entry is written, Hangar withdraws the entry and leaves the grids in
the world. Player-initiated saves and shipyard storage keep their existing rules.

A plugin that reads the stored ships, as a wealth count does, lists a player's entries with
`Plugin.Instance.Storage.ListPlayerEntries` and reads an entry's grids with
`Storage.ReadBlob(entry.BlobPath)`, which gives the bytes of the `.sbc` file, or null when it is
gone. `ReadBlob` works wherever the storage is. The blobs are files under `StorageRoot` only on a
server or cluster without the storage service.

The cluster provides the storage. On one Host the launcher sets
`CLUSTER_SHARED_ROOT`, a directory all nodes see, which must support advisory
file locks and atomic rename; Quasar provides it automatically. A cluster on
several Host machines runs the cluster's storage service instead
(`CLUSTER_STORAGE`): the nodes of every Host reach the same data over the
network through the Plugin SDK's shared store, each call is one round trip to
the main Host, and a player's record is replaced with compare-and-set on the
version it was read at instead of under a lock file. Nothing blocks when a
Host's link is down: the command answers that the storage is not reachable and
leaves the grid where it is. The files are the same in both cases
(`Players/<steam id>.xml`, `GridBlobs/<steam id>/<guid>.sbc`), so a cluster can
change from one to the other without converting anything.

The storage service needs Magnetar 2.4.3.13 or later (Plugin SDK contract 1.2).
On an older Magnetar Hangar works as before on a plain server and on a one-Host
cluster, and refuses to load in a cluster that announces a storage service.
Update all nodes of a cluster together. A node on the previous Hangar version
reads and writes the same files and corrupts nothing, but it drops the claims
this version puts into a player's record while a save or a load is in flight.
A downgrade needs no step: the previous version reads the records as they are.

Hangar refuses to start in a cluster when legacy config entries or cooldowns
are present. This version does not migrate them. Keep the original standalone
config and grid blobs intact; start with an empty cluster Hangar or migrate the
data separately before enabling the plugin there.

## The Hangar mod

`Mod/` is a world mod with a screen for the grids a player has in the hangar. `/hangar` in chat
opens it. The plugin works the same without the mod, and the chat commands stay available with it.

![The Hangar screen](Docs/HangarScreen-list-1280x720.jpg)

- The table lists what `!hangar list` does, and the panel next to it has the details from
  `!hangar info` for the selected grid.
- Buttons load, remove and refresh, and undo the last load. The same actions are in the menu of a
  right click. Remove asks for confirmation.
- "Load near me" is there only when `PlayersMayChooseLoadPlace` is on and the grid would otherwise
  come back somewhere else, because of `DefaultLoadMode` or `AdminSafeZonesOnly`.
- Save takes the name typed into the field, or the grid the player looks at when it is empty.
- What the plugin answers is shown in the screen, a refusal in its own words.

Players need the mod, so it has to be in the world's mod list. It isn't on the Workshop yet.

The mod only shows the screen and sends requests. For each request the plugin runs the `!hangar`
command of the same name through the Plugin SDK's command dispatcher, so the limits, cooldowns,
fees and ranks are those of the commands. A command rule of another plugin, such as Essentials,
that denies `!hangar` or one of its commands denies it in the screen too. The plugin takes the
player from the network connection. The message has no player in it, and a grid is named by its full
id, which is looked up among that player's own entries. The plugin answers up to 30 requests of a
player in 10 seconds and ignores the rest. The screen only takes answers to its own requests.

The messages go over network channel 47219 and are defined in `HangarProtocol.cs`. The plugin and
the mod each have a copy of that file, because each is compiled from its own folder. Change both:
`tests/test_protocol.py` fails when they differ. A change that the other side would misread needs
a new `HangarProtocol.Version`; a mod and a plugin of different versions tell the player to use
the chat commands.

## Development and deployment

Load the working copy through a Magnetar development folder: start Magnetar with `-sources`
and add the repository with the Sources button. Magnetar then compiles the plugin from source.

Builds deploy nothing by default. To copy the build into `<MagnetarData>/Local`, set
`MagnetarData` (the Magnetar config folder) in `Directory.Build.props.user` or pass it to a
single build:

```sh
dotnet build Hangar.sln -p:MagnetarData=$HOME/.config/Magnetar/Magnetar
```

`Hangar.xml` is the Magnetar Hub metadata file for server-side publication.

## Tests

`tests/` holds an in-game test suite. It starts a Magnetar server with this working copy
of the plugin, joins it with two headless game clients and drives them through the
[Remote plugin](https://github.com/CometWorks/remote): player A is an administrator,
player B has no rights. The tests paste grids, run the chat commands and check the
results on the server, in the stored files and in the replies. It runs on Linux only.

What it covers:

- Saving a grid by name, by entity id or by looking at it, and loading it back: blocks,
  inventory, static grids, ownership with and without the transfer to the loader, near
  the player or at the original position, keeping the original on save, rotor heads and
  docked ships with and without connected grids, a pilot getting out, and a load moved
  aside when another grid took its spot (`test_save_load.py`)
- The base and ship load options and `!hangar undo`: a base saved in rock back in place, at
  the defaults moved out as before, a grid in the way refusing a base or a ship and keeping the
  entry, ships unchanged by the bases' options, an undo of a moved load back to the saved spot
  with its cargo, an undo storing the grids as they are now, its time running out, undo off,
  and the reminder on the first load (`test_load_place.py`)
- `PlayersMayChooseLoadPlace` and `LoadClearOfGridSpheres`: the saved spot however far the
  player is, the nearest spot clear of another grid's bounding sphere, a ship stored from a
  shipyard, safe zones, and the defaults behaving as before (`test_where_saved.py`, and a
  config from before the options in `test_restart.py`)
- Who may save what and how often: majority ownership, the slot, block and PCU limits,
  the save and load cooldowns, an enemy nearby, and the plugin switched off (`test_rules.py`)
- The `!hangar`, `!h` and `!hanger` commands: list, info, entry selectors, remove and delete,
  status, enable and disable, permissions, bad input, two players' hangars, the
  blocking of other hangar commands, and the patches on the vanilla grid storage
  (`test_commands.py`)
- Stored grids, cooldowns and config across a server restart, a storage that fails at the start,
  and a broken config file
  (`test_restart.py`)
- Safe zone blocks: a station refused while its zone is starting or on and stored once it is off,
  docked ships with and without the station, the undo, the `Store` hook, and loads at the edge of
  a zone and inside one (`test_safe_zone_block.py`)
- The mod's screen: list, details, save, load, undo and remove with clicks and keys, the menu,
  the confirmation, "Load near me", and refusals for a full hangar, a cooldown and a denied
  command. Forged requests for another player's grid, malformed ones and a flood, and answers the
  screen didn't ask for
  (`test_screen.py`)
- Two cluster nodes sharing one storage: entries, slot limit and cooldown across nodes, the
  mod's screen on both, and a node with legacy standalone entries (`test_cluster.py`)
- Admin safe zones only: saving and loading outside a zone, a grid back in its own zone
  or pulled into another one, a zone too small for it, and the `BeforeLoad` and `Store` hooks
  (`test_zones.py`)

The world is the game's Empty World with the two test players, written fresh for every
run; each test pastes its own grids at a spot of its own. `tests/probe` is a test-only
server plugin the server loads next to Hangar: it reports grids, owners and inventories
on the server, changes the plugin config and stored cooldowns at runtime, and seats,
moves and connects things the clients can't, so the tests need no restart for each
config. It also lets the server load the mod from this working copy.

The cluster tests run two Magnetar servers with `CLUSTER_NODE_ID` and one
`CLUSTER_SHARED_ROOT`, which is what puts Hangar into its cluster storage mode. There is
no gateway or World Authority, and player A is on both nodes at once from two clients.

### Running

You need the Space Engineers client and Dedicated Server from Steam, Magnetar and Pulsar
installed, [uv](https://docs.astral.sh/uv/), and working copies of Remote and
[DirectTransport](https://github.com/CometWorks/direct-transport). The rig takes the
ports, client ids and folders from a test slot of the `se` workspace
(`testing/parallel-test-work`), and waits for free memory before each process it starts.

```bash
uv run pytest
```

Where GitHub's API rate limits Magnetar, export `PULSAR_GITHUB_TOKEN` for it to download
its hub plugins with. `HG_SKIP_CLUSTER=1` leaves out the cluster tests.

A full run takes about 25 minutes, a third of it the server restarts and the cluster
nodes. `tests/rig.py` lists the environment variables that point the rig at other
installations and working copies. `tests/screenshots.py` takes pictures of the screen. To keep
the server and clients running between runs while you work on a test:

```bash
uv run python tests/session.py start
HG_ATTACH=1 HG_KEEP=1 uv run pytest tests/test_commands.py
uv run python tests/session.py stop
```

Functionality is inspired by and reimplements the original Torch plugin
QuantumHangar by Casimir255 (license: Apache-2.0):
https://github.com/Casimir255/QuantumHangar)
