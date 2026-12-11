"""Where a load may put a grid (SE-2670): a base saved inside rock goes back into
it, a grid in the way refuses the load and keeps the entry, and !hangar undo
puts the grids of the latest load back into the hangar at the spot they were
saved. Static entries (bases) and dynamic ones (ships) have options of their
own; by default a base moved aside stays in the rock, a ship as before."""

from __future__ import annotations

import time

import pytest

import world
from conftest import distance, saved_id, wait_until
from test_where_saved import WHERE_SAVED, station_beside
from test_zones import info

# Bases come back exactly where they were saved
BASES_STAY = {"StaticLoadMovesAside": False}
# Rock around the base and the other grid, further out than moving clear of
# that grid's sphere takes the base
DEEP_ROCK_M = 200.0
UNDO = {"DefaultLoadMode": "OriginalPosition", "LoadUndoSeconds": 600}
UNDONE = "Undone: {} is back in your hangar, at the spot it was saved."
REMINDER = (
    "If {} came back wrong, !hangar undo puts it back into your hangar, at the spot"
    " it was saved, for the next 10 minutes."
)


def in_the_way(name: str) -> str:
    return (
        f"{name} stays in your hangar: another grid is in the way where it would come"
        " back. Move that grid and load it again."
    )


@pytest.fixture(autouse=True)
def asteroids(game):
    yield
    assert game.a.probe("unasteroid") == "Probe unasteroid: done"
    assert game.a.probe("unzone") == "Probe unzone: done"
    assert game.a.probe("hook", "off") == "Probe hook: off"


def buried_base(game, name: str, rock: float = 12.0) -> dict:
    """A base saved in rock with another grid whose sphere meets its own, as on
    the Moon on 2026-12-11: the sphere sends the load looking for a clear spot,
    and the rock makes that spot the surface"""
    game.paste(name, static=True)
    base = game.grid(name)
    station_beside(game, base["center"])
    saved_id(game.a.hangar("save", name))
    x, y, z = base["center"]
    reply = game.a.probe("asteroid", x, y, z, rock)
    assert reply == "Probe asteroid: inside=True", reply
    return base


def test_a_base_in_rock_moved_aside_stays_in_the_rock(game):
    """The default: it moves only clear of the other grid's sphere"""
    game.configure(**WHERE_SAVED)
    base = buried_base(game, "Kept in rock", DEEP_ROCK_M)

    reply = game.a.hangar("load")
    assert reply.startswith("Loaded Kept in rock from hangar, "), reply
    assert distance(game.grid("Kept in rock")["pos"], base["pos"]) < DEEP_ROCK_M - 50


def test_a_base_in_rock_is_moved_out_when_terrain_counts(game):
    """1.3.1's behavior, which sent a base on the Moon to the surface"""
    game.configure(**WHERE_SAVED)
    assert game.a.probe("set", "StaticLoadIgnoresTerrain=False") == "Probe set: done"
    base = buried_base(game, "Moved base", DEEP_ROCK_M)

    reply = game.a.hangar("load")
    assert reply.startswith("Loaded Moved base from hangar, "), reply
    assert distance(game.grid("Moved base")["pos"], base["pos"]) > DEEP_ROCK_M - 50


def test_a_base_in_rock_comes_back_in_place(game):
    game.configure(**WHERE_SAVED)
    # Apart, as one chat line can't hold all the options
    args = [f"{k}={v}" for k, v in BASES_STAY.items()]
    assert game.a.probe("set", *args) == "Probe set: done"
    base = buried_base(game, "Buried base")

    assert game.a.hangar("load") == "Loaded Buried base from hangar."
    back = game.grid("Buried base")
    assert back["static"]
    assert distance(back["pos"], base["pos"]) < 0.5


def test_a_grid_in_the_way_refuses_a_base_and_keeps_the_entry(game):
    a = game.a
    game.configure(DefaultLoadMode="OriginalPosition", **BASES_STAY)
    game.paste("Kept out", static=True)
    origin = game.grid("Kept out")["pos"]
    short_id = saved_id(a.hangar("save Kept out"))
    game.paste("Blocker", static=True)

    assert a.hangar("load") == in_the_way("Kept out")
    assert game.grid("Kept out")["count"] == 0
    assert a.entries() == ["Kept out"]
    assert a.entry_id().startswith(short_id)

    # Once the spot is clear it loads where it was saved
    assert a.probe("move", '"Blocker"', 0, 100, 0).startswith("Probe move: pos=")
    assert a.hangar("load") == "Loaded Kept out from hangar."
    assert distance(game.grid("Kept out")["pos"], origin) < 0.5


def test_a_ship_that_may_not_move_aside_is_refused(game):
    a = game.a
    game.configure(DefaultLoadMode="OriginalPosition", DynamicLoadMovesAside=False)
    game.paste("No detour")
    saved_id(a.hangar("save No detour"))
    game.paste("Ship squatter", static=True)

    assert a.hangar("load") == in_the_way("No detour")
    assert game.grid("No detour")["count"] == 0
    assert a.entries() == ["No detour"]


def test_bases_options_leave_ships_alone(game):
    """A ship still moves aside with the bases' options on"""
    a = game.a
    game.configure(DefaultLoadMode="OriginalPosition", **BASES_STAY)
    game.paste("Free ship")
    origin = game.grid("Free ship")["pos"]
    saved_id(a.hangar("save Free ship"))
    game.paste("Ship blocker", static=True)

    assert a.hangar("load") == "Loaded Free ship from hangar."
    assert distance(game.grid("Free ship")["pos"], origin) > 10


def test_undo_puts_a_moved_load_back_where_it_was_saved(game):
    a = game.a
    game.configure(**UNDO)
    game.paste("Undo me", static=True)
    a.probe("fill", '"Undo me"', "SteelPlate", 40)
    origin = game.grid("Undo me")["pos"]
    saved_id(a.hangar("save Undo me"))
    game.paste("Undo squatter", static=True)

    reply = a.hangar("load").splitlines()[0]
    assert reply.startswith("Loaded Undo me from hangar, "), reply
    assert distance(game.grid("Undo me")["pos"], origin) > 10

    assert a.hangar("undo") == UNDONE.format("Undo me")
    assert game.grid("Undo me")["count"] == 0
    assert a.entries() == ["Undo me"]
    stored = tuple(float(v) for v in info(game)["original_position"].split(", "))
    assert distance(stored, origin) < 0.5
    assert a.hangar("undo") == "There is no load to undo."

    assert a.probe("move", '"Undo squatter"', 0, 100, 0).startswith("Probe move: pos=")
    assert a.hangar("load") == "Loaded Undo me from hangar."
    assert distance(game.grid("Undo me")["pos"], origin) < 0.5
    assert game.items("Undo me") == {"SteelPlate": 40}


def test_undo_stores_the_grids_as_they_are_now(game):
    """What was taken out of them after the load doesn't come back twice"""
    a = game.a
    game.configure(**UNDO)
    game.paste("Changed", static=True)
    saved_id(a.hangar("save Changed"))
    a.hangar("load")
    assert a.probe("grind", '"Changed"') == "Probe grind: done"

    assert a.hangar("undo") == UNDONE.format("Changed")
    assert info(game)["blocks"] == str(world.SHIP_BLOCKS - 1)


def test_undo_ends_after_its_time(game):
    a = game.a
    game.configure(**{**UNDO, "LoadUndoSeconds": 2})
    game.paste("Late", static=True)
    saved_id(a.hangar("save Late"))
    a.hangar("load")
    time.sleep(3)

    reply = a.hangar("undo")
    assert (
        reply
        == "Too late to undo the load of Late: undo works for 2 seconds after a load."
    )
    assert game.grid("Late")["count"] == 1
    assert a.entries() == []


def test_undo_is_off_at_zero(game):
    a = game.a
    game.configure(DefaultLoadMode="OriginalPosition")
    game.paste("No undo")
    saved_id(a.hangar("save No undo"))
    assert a.hangar("load") == "Loaded No undo from hangar."
    assert a.hangar("undo") == "Undo is off on this server."
    assert game.grid("No undo")["count"] == 1


def test_the_first_load_reminds_of_undo(game):
    a = game.a
    game.configure(**UNDO)
    assert a.probe("forgetreminders") == "Probe forgetreminders: done"
    game.paste("Reminded", static=True)
    saved_id(a.hangar("save Reminded"))

    assert a.hangar("load").splitlines() == [
        "Loaded Reminded from hangar.",
        REMINDER.format("Reminded"),
    ]
    saved_id(a.hangar("save Reminded"))
    assert a.hangar("load") == "Loaded Reminded from hangar."
    wait_until(lambda: game.grid("Reminded")["count"] == 1, 5, "the second load")


def test_undo_is_only_for_bases_that_ignore_the_terrain(game):
    """Neither offers undo in the reply nor takes the load back"""
    a = game.a
    game.configure(**UNDO)
    assert a.probe("forgetreminders") == "Probe forgetreminders: done"
    game.paste("Ship load")
    saved_id(a.hangar("save Ship load"))
    assert a.hangar("load") == "Loaded Ship load from hangar."
    assert (
        a.hangar("undo")
        == "Only the load of a base can be undone, and Ship load is a ship."
    )
    assert game.grid("Ship load")["count"] == 1

    assert a.probe("set", "StaticLoadIgnoresTerrain=False") == "Probe set: done"
    game.paste("Base load", static=True, offset=(0.0, 0.0, -90.0))
    saved_id(a.hangar("save Base load"))
    assert a.hangar("load") == "Loaded Base load from hangar."
    assert a.hangar("undo") == "Undo is off on this server."
    assert game.grid("Base load")["count"] == 1
