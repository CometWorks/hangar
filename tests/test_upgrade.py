"""Existing deployments keep working across an update of Hangar, and back
(SE-2282). The data is written by the released Hangar version, a checkout of
it in HG_RELEASED_REPO, and then read by this working copy:

- a standalone server: the entries and cooldowns in Hangar.cfg and the grid
  blobs in the server's Hangar folder
- two cluster nodes on one shared directory: Players/<steam id>.xml and
  GridBlobs, first with one node on each version, then both on this one

Each time the new version reads the data in place: no file changes when it
loads or lists, the entries and the cooldown are the same, and grids load.
Then the released version starts on what the new one wrote and reads it too.

These tests restart the servers several times with one or the other plugin
and run last. Without HG_RELEASED_REPO they are skipped.
"""

from __future__ import annotations

import hashlib
import itertools
import os
import re
import shutil
from pathlib import Path

import pytest

import rig
import session
import world
from conftest import KEEP, distance, saved_id, wait_until
from session import CLIENT_A, CLIENT_A2, CLIENT_B, NODES, SERVER, Player

RELEASED = os.environ.get("HG_RELEASED_REPO")
pytestmark = pytest.mark.skipif(not RELEASED, reason="HG_RELEASED_REPO is not set")

SITE = (-20000.0, 0.0, 20000.0)
COOLDOWN = re.compile(r"Save cooldown active for (\d+) more minutes\.")
pasted = itertools.count()


def tree(*roots: Path) -> dict[str, str]:
    """Every file below the roots with a hash of its content. Lock files are
    left out: they are empty and taking a lock may create one."""
    files = {}
    for root in roots:
        paths = [root] if root.is_file() else sorted(root.rglob("*"))
        for path in paths:
            if path.is_file() and path.suffix != ".lock":
                files[str(path)] = hashlib.sha256(path.read_bytes()).hexdigest()
    return files


def start(servers: dict[rig.Server, str | Path], pairs) -> list[Player]:
    """Stops everything, starts each server with its Hangar checkout and joins
    the clients. Returns the players of the pairs."""
    session.stop_all()
    for server, repo in servers.items():
        server.use_plugin(Path(repo))
        server.start()
    session.join_all(pairs)
    identity = {CLIENT_A: world.PLAYER_A, CLIENT_A2: world.PLAYER_A}
    players = [Player(c, identity.get(c, world.PLAYER_B)) for c, _ in pairs]
    for player in players:
        if player.client is not CLIENT_B:
            go(player)
    return players


def go(player: Player) -> None:
    player.api.character_teleport(*SITE)
    wait_until(lambda: distance(player.position(), SITE) < 5, 20, "the teleport")


def grids(player: Player, name: str) -> int:
    reply = player.probe("grid", f'"{name}"')
    return int(reply.removeprefix("Probe grid: count=").split()[0])


def paste(player: Player, name: str, by: Player | None = None) -> None:
    """Pastes a ship owned by the player; by is who can ask the probe"""
    xml = world.blueprint(world.grid_xml(name, world.ship()))
    x, y, z = SITE
    player.paste(xml, (x, y, z - 30.0 - 15.0 * next(pasted)))
    wait_until(lambda: grids(by or player, name), 15, f"the paste of {name}")


def configure(player: Player, **options) -> None:
    reply = player.probe("config", *(f"{k}={v}" for k, v in options.items()))
    assert reply == "Probe config: done", reply


@pytest.fixture(autouse=True)
def stopped():
    yield
    if not KEEP:
        session.stop_all()


def test_standalone_data_of_the_released_version():
    session.stop_all()
    session.prepare(SERVER, mod=False)
    pairs = [(CLIENT_A, SERVER), (CLIENT_B, SERVER)]

    # The released version writes the data
    a, b = start({SERVER: RELEASED}, pairs)
    configure(a, SaveCooldownMinutes=60, MaxEntriesPerPlayer=0)
    paste(a, "Kept 1")
    paste(a, "Kept 2")
    saved_id(a.hangar("save Kept 1"))
    assert COOLDOWN.fullmatch(a.hangar("save Kept 2"))
    assert a.probe("teleport", b.steam_id, SITE[0] + 5, SITE[1], SITE[2]) == (
        "Probe teleport: done"
    )
    wait_until(lambda: distance(b.position(), SITE) < 10, 20, "B's teleport")
    paste(b, "Kept B", by=a)
    saved_id(b.hangar("save Kept B"))
    session.stop_all()
    data = (SERVER.plugin_cfg, SERVER.storage)
    written = tree(*data)
    assert len(written) == 3, written  # the config and two blobs

    # This version reads it in place
    a, b = start({SERVER: rig.REPO}, pairs)
    assert tree(*data) == written, "loading rewrote the data"
    assert a.entries() == ["Kept 1"]
    assert b.entries() == ["Kept B"]
    match = COOLDOWN.fullmatch(a.hangar("save Kept 2"))
    assert match and 30 < int(match.group(1)) <= 60
    assert tree(*data) == written, "reading rewrote the data"
    # This version adds the reminder of !hangar undo after the first load
    assert a.hangar("load 1").splitlines()[0] == "Loaded Kept 1 from hangar."
    assert grids(a, "Kept 1") == 1
    configure(a, SaveCooldownMinutes=0, MaxEntriesPerPlayer=0)
    saved_id(a.hangar("save Kept 2"))

    # The released version reads what this one wrote
    a, b = start({SERVER: RELEASED}, pairs)
    assert a.entries() == ["Kept 2"]
    assert b.entries() == ["Kept B"]
    assert a.hangar("load 1") == "Loaded Kept 2 from hangar."
    assert b.hangar("load 1") == "Loaded Kept B from hangar."
    assert grids(a, "Kept 2") == 1 and grids(a, "Kept B") == 1


def test_cluster_directory_of_the_released_version():
    session.stop_all()
    if rig.SHARED.exists():
        shutil.rmtree(rig.SHARED)
    for node in NODES:
        session.prepare(node, mod=False)
    old, new = NODES
    pairs = [(CLIENT_A, old), (CLIENT_A2, new)]

    # Both nodes on the released version write the data
    a1, a2 = start({old: RELEASED, new: RELEASED}, pairs)
    for player in (a1, a2):
        configure(player, SaveCooldownMinutes=0, MaxEntriesPerPlayer=0)
    paste(a1, "Old 1")
    paste(a1, "Old 2")
    saved_id(a1.hangar("save Old 1"))
    saved_id(a1.hangar("save Old 2"))
    assert a2.entries() == ["Old 1", "Old 2"]
    session.stop_all()
    storage = old.storage
    written = tree(storage)
    assert len(written) == 3, written  # the player's record and two blobs

    # One node on each version shares the directory
    a1, a2 = start({old: RELEASED, new: rig.REPO}, pairs)
    for player in (a1, a2):
        configure(player, SaveCooldownMinutes=0, MaxEntriesPerPlayer=0)
    assert tree(storage) == written, "loading rewrote the data"
    assert a2.entries() == ["Old 1", "Old 2"]
    assert tree(storage) == written, "reading rewrote the data"
    assert a2.hangar("load 1").splitlines()[0] == "Loaded Old 1 from hangar."
    assert grids(a2, "Old 1") == 1
    assert a1.entries() == ["Old 2"]
    paste(a2, "New 1")
    saved_id(a2.hangar("save New 1"))
    assert a1.entries() == ["Old 2", "New 1"]
    assert a1.hangar("load 2") == "Loaded New 1 from hangar."
    assert grids(a1, "New 1") == 1
    assert a2.entries() == ["Old 2"]

    # Both nodes on this version
    a1, a2 = start({old: rig.REPO, new: rig.REPO}, pairs)
    for player in (a1, a2):
        configure(player, SaveCooldownMinutes=0, MaxEntriesPerPlayer=0)
    assert a1.entries() == ["Old 2"]
    paste(a1, "New 2")
    saved_id(a1.hangar("save New 2"))
    assert a2.entries() == ["Old 2", "New 2"]

    # Back on the released version
    a1, a2 = start({old: RELEASED, new: RELEASED}, pairs)
    assert a1.entries() == ["Old 2", "New 2"]
    assert a2.hangar("load 1") == "Loaded Old 2 from hangar."
    assert a1.hangar("load 1") == "Loaded New 2 from hangar."
    assert grids(a2, "Old 2") == 1 and grids(a1, "New 2") == 1
    assert a1.hangar("list") == "Your hangar is empty."
