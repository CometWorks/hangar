"""Safe zone blocks (SE-3376): a grid whose own safe zone is on stays out of the hangar until
the zone is switched off, while a zone the grid is merely inside of changes nothing. On loading,
a zone the place is in is not in the way: only something physical moves the grid, and then the
free spot may be in that zone too."""

from __future__ import annotations

import pytest

import world
from conftest import distance, saved_id, wait_until
from test_save_load import dock_ship
from test_where_saved import WHERE_SAVED, assert_nearest_clear, station_beside
from test_zones import STORED, store, zone


@pytest.fixture(autouse=True)
def zones(game):
    yield
    assert game.a.probe("unzone") == "Probe unzone: done"


def zone_block(game, name: str, what: str = "state") -> dict[str, bool]:
    reply = game.a.probe("zoneblock", f'"{name}"', what)
    assert reply.startswith("Probe zoneblock: switch="), reply
    pairs = reply.removeprefix("Probe zoneblock: ").split()
    return {k: v == "True" for k, v in (p.split("=") for p in pairs)}


def station(game, name: str) -> None:
    game.paste(name, world.zone_station(), static=True)
    wait_until(lambda: zone_block(game, name)["working"], 15, "the station's power")


def refusal(name: str) -> str:
    return (
        f"{name} can't go into the hangar while its safe zone is on. "
        'Turn it off at the block "Safe Zone", then try again.'
    )


def assert_refused(game, name: str) -> None:
    assert game.a.hangar("save", name) == refusal(name)
    assert game.grid(name)["count"] == 1
    assert game.a.hangar("list") == "Your hangar is empty."


def switch_off(game, name: str) -> None:
    zone_block(game, name, "off")
    wait_until(lambda: not zone_block(game, name)["switch"], 10, "the zone off")


def test_station_with_its_zone_on_is_refused_until_it_is_off(game):
    name = "Zone station"
    station(game, name)
    zone_block(game, name, "on")
    # Starting up: the switch is on, the zone does not protect yet
    state = zone_block(game, name)
    assert state["switch"] and not state["zone"], state
    assert_refused(game, name)

    zone_block(game, name, "now")
    assert zone_block(game, name)["zone"]
    assert_refused(game, name)

    switch_off(game, name)
    saved_id(game.a.hangar("save", name))
    assert game.grid(name)["count"] == 0


def test_station_whose_zone_lost_its_power_is_saved(game):
    """The game takes the zone away then, as it does when the zone chips run out"""
    name = "Zone powerless"
    station(game, name)
    zone_block(game, name, "on")
    zone_block(game, name, "now")
    zone_block(game, name, "powerless")
    wait_until(lambda: not zone_block(game, name)["switch"], 15, "the zone gone")
    saved_id(game.a.hangar("save", name))


def test_docked_ship_is_refused_only_when_the_station_goes_along(game):
    a = game.a
    game.paste("Zone dock", world.dock() + world.zone_parts(), static=True)
    dock_ship(game, "Zone dock", "Zone guest")
    wait_until(lambda: zone_block(game, "Zone dock")["working"], 15, "the power")
    zone_block(game, "Zone dock", "on")
    zone_block(game, "Zone dock", "now")

    game.configure(IncludeConnectedGrids=True, RequireMajorityOwnership=False)
    assert a.hangar("save Zone guest") == refusal("Zone dock")
    assert game.grid("Zone guest")["count"] == 1

    # Alone, the ship is just a ship in a safe zone
    game.configure(IncludeConnectedGrids=False, RequireMajorityOwnership=False)
    saved_id(a.hangar("save Zone guest"))
    assert game.grid("Zone guest")["count"] == 0
    assert game.grid("Zone dock")["count"] == 1


def test_ship_and_zoneless_station_inside_a_zone_are_saved(game):
    game.paste("Ship in zone")
    game.paste(
        "Base in zone", world.zone_station(), static=True, offset=(0.0, 0.0, -60.0)
    )
    zone(game, "Around", game.site, 200.0)
    saved_id(game.a.hangar("save Ship in zone"))
    # It has a safe zone block, whose zone is off
    saved_id(game.a.hangar("save Base in zone"))


def test_store_hook_takes_a_station_with_its_zone_on(game):
    """A plugin's own transfer is not a player's save"""
    name = "Zone station hook"
    station(game, name)
    zone_block(game, name, "on")
    zone_block(game, name, "now")
    assert store(game, name, game.site) == STORED
    assert game.grid(name)["count"] == 0


def test_undo_is_refused_while_the_zone_is_on(game):
    a = game.a
    name = "Zone undo"
    station(game, name)
    saved_id(a.hangar("save", name))
    game.configure(DefaultLoadMode="OriginalPosition", LoadUndoSeconds=600)
    assert a.hangar("load").startswith(f"Loaded {name} from hangar.")
    wait_until(lambda: zone_block(game, name)["working"], 15, "the station's power")
    zone_block(game, name, "on")
    zone_block(game, name, "now")
    assert a.hangar("undo") == refusal(name)
    assert game.grid(name)["count"] == 1

    switch_off(game, name)
    assert a.hangar("undo").startswith(f"Undone: {name} is back in your hangar")
    assert game.grid(name)["count"] == 0


@pytest.mark.parametrize("mode", ["OriginalPosition", "NearPlayer"])
def test_a_zone_alone_does_not_move_a_load(game, mode):
    """On the edge of a zone: its center is outside, part of it inside"""
    a = game.a
    name = f"Zone edge {mode}"
    game.configure(DefaultLoadMode=mode, LoadOffsetMeters=40)
    game.paste(name)
    before = game.grid(name)
    saved_id(a.hangar("save", name))
    x, y, z = before["center"]
    a.api.character_look_at(x, y, z, tolerance=1)
    if mode == "NearPlayer":
        # Where this view puts it without a zone
        assert a.hangar("load") == f"Loaded {name} from hangar."
        before = game.grid(name)
        saved_id(a.hangar("save", name))
        x, y, z = before["center"]
    zone(game, "Edge", (x, y - 52.0, z), 50.0)
    assert a.hangar("load") == f"Loaded {name} from hangar."
    assert distance(game.grid(name)["pos"], before["pos"]) < 0.5


def test_edge_of_a_zone_moves_no_further_than_the_obstacle_makes_it(game):
    """The ship reaches into a zone, its center outside. A station takes its spot, and the
    nearest clear spot is in the zone: it goes there, as it does without the zone."""
    a = game.a
    game.configure(**WHERE_SAVED)
    moves = []
    for with_zone in (False, True):
        name = f"Edge ship {with_zone}"
        game.paste(name)
        ship = game.grid(name)
        saved_id(a.hangar("save", name))
        other = station_beside(game, ship["center"])
        x, y, z = ship["center"]
        if with_zone:
            zone(game, "Below", (x, y - 302.0, z), 300.0)
        assert a.hangar("load").startswith(f"Loaded {name} from hangar, ")
        back = game.grid(name)
        assert_nearest_clear(back, other)
        moves.append([b - s for b, s in zip(back["center"], ship["center"])])
        if not with_zone:
            game.new_site()
            assert a.probe("wipe") == "Probe wipe: done"
    print("moved", moves)
    assert distance(*moves) < 1.0, moves


def test_near_player_load_in_a_zone_moves_aside_within_it(game):
    """Something takes the spot in front of the player, deep in a zone: the free spot is
    beside it, though that is in the zone"""
    a = game.a
    game.configure(DefaultLoadMode="NearPlayer", LoadOffsetMeters=40)
    game.paste("Zone near")
    saved_id(a.hangar("save Zone near"))
    game.paste("Taken", offset=(0.0, 0.0, -40.0))
    taken = game.grid("Taken")
    zone(game, "Deep", taken["center"], 500.0)
    a.api.character_look_at(*taken["pos"], tolerance=1)
    assert a.hangar("load") == "Loaded Zone near from hangar."
    back = game.grid("Zone near")
    moved = distance(back["center"], taken["center"])
    assert back["radius"] < moved < 200.0, moved
