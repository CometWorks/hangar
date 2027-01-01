"""Hangar on two cluster nodes that share one storage (hangar#1): a player's
entries, slot limit and cooldown are the same on every node, and the state
lives in the shared storage, not in the nodes' configs.

The nodes are two Magnetar servers started with CLUSTER_NODE_ID and one
CLUSTER_SHARED_ROOT, which is what makes PluginSdk, and so Hangar, treat them
as cluster processes. There is no gateway or World Authority: each node has a
world of its own. Player A is on both at once, on clients 1 and 3. These tests
replace the standalone server and run last.
"""

from __future__ import annotations

import fcntl
import itertools
import os
import shutil
import threading
import time

import pytest

import rig
import screen as ui
import session
import world
from conftest import KEEP, distance, saved_id, wait_until
from screen import Screen, request
from session import CLIENT_A, CLIENT_A2, NODES, Player

SITE = (20000.0, 0.0, -20000.0)

if os.environ.get("HG_SKIP_CLUSTER") == "1":
    pytestmark = pytest.mark.skip("HG_SKIP_CLUSTER=1")


class Cluster:
    def __init__(self):
        self.a1 = Player(CLIENT_A, world.PLAYER_A)
        self.a2 = Player(CLIENT_A2, world.PLAYER_A)
        self.pasted = itertools.count()

    def configure(self, **options) -> None:
        values = {
            "SaveCooldownMinutes": 0,
            "MaxEntriesPerPlayer": 0,
            "LoadUndoSeconds": 0,
            **options,
        }
        for player in (self.a1, self.a2):
            reply = player.probe("config", *(f"{k}={v}" for k, v in values.items()))
            assert reply == "Probe config: done", reply

    def grid(self, player: Player, name: str) -> int:
        """How many grids of this name the player's node has"""
        reply = player.probe("grid", f'"{name}"')
        return int(reply.removeprefix("Probe grid: count=").split()[0])

    def paste(self, player: Player, name: str, static: bool = False) -> None:
        xml = world.blueprint(world.grid_xml(name, world.ship(), static=static))
        x, y, z = SITE
        player.paste(xml, (x, y, z - 30.0 - 15.0 * next(self.pasted)))
        wait_until(lambda: self.grid(player, name), 15, f"the paste of {name}")

    @property
    def state(self):
        return NODES[0].storage / "Players" / f"{CLIENT_A.steam_id}.xml"


@pytest.fixture(scope="module")
def cluster():
    session.stop_all()
    if rig.SHARED.exists():
        shutil.rmtree(rig.SHARED)
    try:
        for node in NODES:
            session.prepare(node)
            node.start()
        session.join_all([(CLIENT_A, NODES[0]), (CLIENT_A2, NODES[1])])
        yield Cluster()
    finally:
        if not KEEP:
            session.stop_all()


@pytest.fixture(autouse=True)
def empty(cluster):
    assert cluster.a1.probe("wipe") == "Probe wipe: done"
    cluster.configure()
    for player in (cluster.a1, cluster.a2):
        player.api.character_teleport(*SITE)
        wait_until(lambda: distance(player.position(), SITE) < 5, 20, "the teleport")


def test_entry_saved_on_one_node_loads_on_the_other(cluster):
    a1, a2 = cluster.a1, cluster.a2
    cluster.paste(a1, "Traveller")
    short_id = saved_id(a1.hangar("save Traveller"))
    assert cluster.grid(a1, "Traveller") == 0

    assert a2.entries() == ["Traveller"]
    assert a2.hangar("info").splitlines()[0].startswith(f"id: {short_id}")
    assert a2.hangar("load") == "Loaded Traveller from hangar."
    assert cluster.grid(a2, "Traveller") == 1
    assert a1.hangar("list") == "Your hangar is empty."
    assert list((NODES[0].storage / "GridBlobs").rglob("*.sbc")) == []


def test_read_blob_on_the_other_node(cluster):
    a1, a2 = cluster.a1, cluster.a2
    cluster.paste(a1, "Read blob")
    saved_id(a1.hangar("save Read blob"))

    [blob] = (NODES[0].storage / "GridBlobs").rglob("*.sbc")
    key = f"GridBlobs/{blob.parent.name}/{blob.name}"
    assert a2.probe(f"readblob {key}") == f"Probe readblob: {blob.stat().st_size}"


def test_storage_wait_leaves_the_game_thread_free(cluster):
    """A save that waits on the shared storage doesn't hold up the game thread
    (SE-2279). Another process holds the player's lock file for a while, as a
    node on the far end of a slow network mount would: the node keeps answering
    other commands meanwhile, and the save goes through once the lock is free."""
    a1 = cluster.a1
    cluster.paste(a1, "Held")
    lock_path = NODES[0].storage / "Players" / f"{CLIENT_A.steam_id}.xml.lock"
    lock_path.parent.mkdir(parents=True, exist_ok=True)
    held_s = 3.0
    with open(lock_path, "a+b") as lock:
        fcntl.lockf(lock, fcntl.LOCK_EX, 1, 0)
        released = threading.Timer(held_s, fcntl.lockf, (lock, fcntl.LOCK_UN, 1, 0))
        released.start()
        try:
            before = a1.mark()
            a1.api.send_chat("!hangar save Held")
            start = time.monotonic()
            assert cluster.grid(a1, "Held") == 1
            answered_s = time.monotonic() - start
            reply = wait_until(
                lambda: [
                    t for s, t in a1.chat_since(before) if s in ("hangar", "Hangar")
                ],
                20,
                "the save reply",
            )
        finally:
            released.join()
    print(
        f"game thread answered in {answered_s:.2f} s while the lock was held {held_s} s"
    )
    # A probe reply takes QUIET_S plus a round trip; a stalled game thread takes the held time
    assert answered_s < held_s - 0.5, answered_s
    saved_id(reply[0])
    assert cluster.grid(a1, "Held") == 0
    assert a1.entries() == ["Held"]


class Held:
    """Another process holds the player's lock file for held_s, as a node on the
    far end of a slow network mount would"""

    def __init__(self, held_s: float):
        path = NODES[0].storage / "Players" / f"{CLIENT_A.steam_id}.xml.lock"
        path.parent.mkdir(parents=True, exist_ok=True)
        self.file = open(path, "a+b")
        fcntl.lockf(self.file, fcntl.LOCK_EX, 1, 0)
        self.timer = threading.Timer(
            held_s, fcntl.lockf, (self.file, fcntl.LOCK_UN, 1, 0)
        )

    def __enter__(self):
        self.timer.start()
        return self

    def __exit__(self, *_):
        self.timer.join()
        self.file.close()


def store_async(player: Player, name: str) -> str:
    """HangarHooks.StoreAsync, as Octahedron's shipyard calls it (SE-2286)"""
    reply = player.probe("storeasync", f'"{name}"', CLIENT_A.steam_id, *SITE)
    return reply.removeprefix("Probe storeasync: ")


def store_result(player: Player) -> str:
    return wait_until(
        lambda: (r := player.probe("storelast").removeprefix("Probe storelast: "))
        != "running"
        and r,
        30,
        "the store's result",
    )


def test_automatic_store_cancels_when_a_head_attaches(cluster):
    """Adding a rotor head while the entry is written must keep both grids in the world."""
    a = cluster.a1
    name = "Reattached"
    xml = world.blueprint(world.grid_xml(name, world.rotor_base()))
    x, y, z = SITE
    a.paste(xml, (x, y, z - 30.0 - 15.0 * next(cluster.pasted)))
    wait_until(lambda: cluster.grid(a, name), 15, "the rotor base")
    with Held(3.0):
        reply = a.probe("storeover", name, CLIENT_A.steam_id, *SITE)
        assert reply == "Probe storeover: running", reply
        assert a.probe("attach", name) != "Probe attach: top=0"
    result = store_result(a)
    assert result.startswith("stored=False") and "moved" in result, result
    assert "group=2 " in a.probe("grid", name)
    wait_until(lambda: a.entries() == [], 15, "the entry taken back")
    assert list((NODES[0].storage / "GridBlobs").rglob("*.sbc")) == []


def test_store_hook_leaves_the_game_thread_free(cluster):
    """The store hook answers at once and stores on a worker: the ship stays in
    the world, and can't be stored a second time, until the entry is written;
    then it leaves the world (SE-2286)"""
    a1 = cluster.a1
    cluster.paste(a1, "Yard")
    # Long enough for the probe calls sent in it, each of which takes QUIET_S plus
    # a round trip to answer, and shorter than the 5 s the store waits for the lock
    held_s = 4.5
    with Held(held_s):
        start = time.monotonic()
        assert store_async(a1, "Yard") == "running"
        answered_s = time.monotonic() - start
        again = a1.probe("storeasync", '"Yard"', CLIENT_A.steam_id, *SITE)
        assert "already being stored" in again, again
        assert cluster.grid(a1, "Yard") == 1
    print(
        f"store hook answered in {answered_s:.2f} s while the lock was held {held_s} s"
    )
    assert answered_s < held_s - 0.5, answered_s
    # The refused second request left its own result first
    wait_until(
        lambda: a1.probe("storelast")
        == "Probe storelast: stored=True|full=False|error=",
        30,
        "the store's result",
    )
    assert cluster.grid(a1, "Yard") == 0
    assert a1.entries() == ["Yard"]
    # The save's own claim on the entry was given back once the grid had left
    assert "<HangarClaim>" not in cluster.state.read_text(encoding="utf-8")


def test_failed_store_keeps_the_ship(cluster):
    """A store that can't get the record (the lock wait runs out) leaves the
    ship in the world and the Hangar as it was"""
    a1 = cluster.a1
    cluster.paste(a1, "Stuck")
    with Held(8.0):
        assert store_async(a1, "Stuck") == "running"
        result = store_result(a1)
    assert result.startswith("stored=False|full=False|error="), result
    assert cluster.grid(a1, "Stuck") == 1
    assert a1.entries() == []


def test_ship_changed_during_store_stays(cluster):
    """A ship that changes while its store runs stays in the world, and its
    entry goes again, so the player keeps one copy, the one they changed"""
    a1 = cluster.a1
    cluster.paste(a1, "Busy")
    with Held(3.0):
        assert store_async(a1, "Busy") == "running"
        assert a1.probe("grind", '"Busy"') == "Probe grind: done"
    result = store_result(a1)
    assert result.startswith("stored=False") and "changed" in result, result
    assert cluster.grid(a1, "Busy") == 1
    wait_until(lambda: a1.entries() == [], 15, "the entry taken back")
    assert list((NODES[0].storage / "GridBlobs").rglob("*.sbc")) == []


@pytest.mark.parametrize("outcome", ["stayed", "left"])
def test_store_waits_for_a_handover(cluster, outcome):
    """A grid a cluster handover is moving while its store runs (SE-2286):
    the store waits for the move's end. Kept here (stayed), the grid leaves the
    world into the Hangar. Moved (left), its entry goes again, so the grid lives
    on in one place only. Here the hook is called directly; a real move would
    also take the grid off this node."""
    a1 = cluster.a1
    cluster.paste(a1, "Mover")
    with Held(2.0):
        assert store_async(a1, "Mover") == "running"
        assert a1.probe("handover", "leaving", '"Mover"') == "Probe handover: leaving"
    # The store has written its entry by now, but the handover holds the outcome
    time.sleep(3)
    assert a1.probe("storelast") == "Probe storelast: running"
    assert cluster.grid(a1, "Mover") == 1
    assert a1.entries() == []
    assert a1.probe("handover", outcome, '"Mover"') == f"Probe handover: {outcome}"
    result = store_result(a1)
    if outcome == "stayed":
        assert result == "stored=True|full=False|error=", result
        assert cluster.grid(a1, "Mover") == 0
        assert a1.entries() == ["Mover"]
    else:
        assert result.startswith("stored=False") and "moved" in result, result
        assert cluster.grid(a1, "Mover") == 1
        wait_until(lambda: a1.entries() == [], 15, "the entry taken back")
        assert list((NODES[0].storage / "GridBlobs").rglob("*.sbc")) == []


@pytest.fixture
def frozen(cluster):
    """The cluster's frozen mark, cleared after the test"""
    yield lambda name: cluster.a1.probe("freeze", "on", f'"{name}"')
    assert cluster.a1.probe("freeze", "off") == "Probe freeze: off"


def test_frozen_grid_is_not_stored(cluster, frozen):
    """A grid frozen for a handover (SE-2466): the tee already carries it to the
    target node, so a save that took it out of the world here would leave it in
    the Hangar and in the world. The save and the store hook are refused, the
    grid stays, and once the mark is gone the save goes through"""
    a1 = cluster.a1
    cluster.paste(a1, "Frozen")
    assert frozen("Frozen") == "Probe freeze: on"
    refused = a1.hangar("save Frozen")
    assert (
        refused == "That grid is moving between servers, try again in a moment."
    ), refused
    assert store_async(a1, "Frozen").startswith("stored=False"), "store hook accepted"
    assert cluster.grid(a1, "Frozen") == 1
    assert a1.entries() == []
    assert a1.probe("freeze", "off") == "Probe freeze: off"
    assert saved_id(a1.hangar("save Frozen"))
    assert cluster.grid(a1, "Frozen") == 0
    assert a1.entries() == ["Frozen"]


def test_grid_frozen_during_store_stays(cluster, frozen):
    """A freeze that comes while the store runs, with no handover hook call, as
    a drain freezes: the store lands on a frozen grid, which stays in the world,
    and its entry goes again (SE-2466)"""
    a1 = cluster.a1
    cluster.paste(a1, "Drained")
    with Held(2.0):
        assert store_async(a1, "Drained") == "running"
        assert frozen("Drained") == "Probe freeze: on"
    result = store_result(a1)
    assert result.startswith("stored=False") and "moved" in result, result
    assert cluster.grid(a1, "Drained") == 1
    wait_until(lambda: a1.entries() == [], 15, "the entry taken back")
    assert list((NODES[0].storage / "GridBlobs").rglob("*.sbc")) == []


# What a player hears when the record stays locked: the lock wait runs out, or
# the store gives up with an error
STORAGE_FAILED = (
    "Hangar is busy, try again in a moment.",
    "Hangar storage failed, try again in a moment.",
)


def cooldown_started(cluster) -> bool:
    """Whether the player's record holds a last save, the start of the cooldown"""
    path = cluster.state
    return path.exists() and "<LastSaveUtc>" in path.read_text(encoding="utf-8")


def send(player: Player, text: str) -> set:
    """Sends a chat command without waiting for its reply; reply() collects it"""
    before = player.mark()
    player.api.send_chat(text)
    return before


def reply(player: Player, before: set, timeout: float = 30) -> str:
    """The first Hangar reply since before that isn't the refusal of a second command"""
    return wait_until(
        lambda: next(
            (
                t
                for s, t in player.chat_since(before)
                if s in ("hangar", "Hangar") and "still busy" not in t
            ),
            None,
        ),
        timeout,
        "the save's reply",
    )


def test_failed_saves_do_not_start_the_cooldown(cluster):
    """Only a save that stored the ship and took it out of the world starts the
    cooldown: storage unavailable, a missing grid, a ship changed or moved off
    the node during the save all leave it untouched, and the player can try
    again at once"""
    a1 = cluster.a1
    cluster.configure(SaveCooldownMinutes=60)
    cluster.paste(a1, "Retry")

    # Storage unavailable: the record stays locked past the lock wait
    with Held(8.0):
        failed = a1.hangar("save Retry")
    assert failed in STORAGE_FAILED, failed
    assert cluster.grid(a1, "Retry") == 1
    assert not cooldown_started(cluster)

    # Grid not found
    assert "not found" in a1.hangar("save Nowhere").lower()
    assert not cooldown_started(cluster)

    # Changed while the store ran: the ship stays, its entry goes again
    with Held(3.0):
        before = send(a1, "!hangar save Retry")
        time.sleep(0.5)
        assert a1.probe("grind", '"Retry"') == "Probe grind: done"
    changed = reply(a1, before)
    assert not changed.startswith("Saved"), changed
    wait_until(lambda: a1.entries() == [], 15, "the entry taken back")
    assert not cooldown_started(cluster)

    # Moved off the node by a handover during the store
    with Held(2.0):
        before = send(a1, "!hangar save Retry")
        time.sleep(0.5)
        assert a1.probe("handover", "leaving", '"Retry"') == "Probe handover: leaving"
    time.sleep(3)
    assert a1.probe("handover", "left", '"Retry"') == "Probe handover: left"
    moved = reply(a1, before)
    assert not moved.startswith("Saved"), moved
    wait_until(lambda: a1.entries() == [], 15, "the entry taken back")
    assert not cooldown_started(cluster)

    # The retry right after the failures is accepted, and its success starts
    # the cooldown
    assert saved_id(a1.hangar("save Retry"))
    assert cluster.grid(a1, "Retry") == 0
    assert cooldown_started(cluster)
    # A name the next test does not paste: this grid stays in the world
    cluster.paste(a1, "Later")
    assert a1.hangar("save Later") == "Save cooldown active for 60 more minutes."


def test_command_during_a_running_one_is_refused(cluster):
    """A second command while the first still runs is refused, whatever the
    first's outcome, and doesn't slip past the cooldown; the first's end frees
    the player again"""
    a1 = cluster.a1
    cluster.configure(SaveCooldownMinutes=60)
    cluster.paste(a1, "First")
    cluster.paste(a1, "Second")

    # The first fails: the refused second sets nothing, and a retry is accepted
    with Held(8.0):
        before = send(a1, "!hangar save First")
        time.sleep(1)
        busy = a1.hangar("save Second")
        assert "still busy" in busy, busy
        assert "still busy" in a1.hangar("load"), "a load is refused too"
    assert reply(a1, before) in STORAGE_FAILED
    assert not cooldown_started(cluster)
    assert sorted(n for n in ("First", "Second") if cluster.grid(a1, n)) == [
        "First",
        "Second",
    ]

    # The first succeeds: the second, sent while it ran, is still refused,
    # and once the first has ended the cooldown it started holds
    with Held(3.0):
        before = send(a1, "!hangar save First")
        time.sleep(1)
        assert "still busy" in a1.hangar("save Second")
    assert saved_id(reply(a1, before))
    assert cooldown_started(cluster)
    assert cluster.grid(a1, "Second") == 1
    assert a1.hangar("save Second") == "Save cooldown active for 60 more minutes."


def claim(state, entry_id: str, minutes_ago: float) -> None:
    """Makes a load's claim on an entry the record's only claim, as a node
    that is spawning it would write it"""
    from datetime import datetime, timedelta, timezone
    import xml.etree.ElementTree as ET

    tree = ET.parse(state)
    root = tree.getroot()
    for old in root.findall("Claims"):
        root.remove(old)
    claims = ET.SubElement(root, "Claims")
    item = ET.SubElement(claims, "HangarClaim")
    ET.SubElement(item, "EntryId").text = entry_id
    ET.SubElement(item, "Token").text = "test"
    at = datetime.now(timezone.utc) - timedelta(minutes=minutes_ago)
    ET.SubElement(item, "Utc").text = at.isoformat()
    tree.write(state)


def test_claimed_entry_loads_nowhere_else(cluster):
    """An entry another node's load has claimed is out of the list and can't
    be loaded or removed here, so a grid can't come back twice (SE-2279). A
    claim older than 24 hours is from a load that died and no longer counts;
    an admin gives one back sooner with !hangar release."""
    a1, a2 = cluster.a1, cluster.a2
    cluster.paste(a1, "Claimed")
    saved_id(a1.hangar("save Claimed"))
    entry_id = a1.entry_id()

    claim(cluster.state, entry_id, minutes_ago=1)
    assert a2.hangar("list") == "Your hangar is empty."
    assert a2.hangar("load Claimed") == "Your hangar is empty."
    assert a2.hangar("remove Claimed") == "Your hangar is empty."
    assert cluster.grid(a2, "Claimed") == 0

    claim(cluster.state, entry_id, minutes_ago=23 * 60)
    assert a2.hangar("list") == "Your hangar is empty."
    assert (
        a2.hangar(f"release {CLIENT_A.steam_id} {entry_id[:8]}")
        == f"Released 1 claim(s) on {entry_id} of {CLIENT_A.steam_id}."
    )
    assert a2.entries() == ["Claimed"]
    assert (
        a2.hangar(f"release {CLIENT_A.steam_id} {entry_id}")
        == f"Entry {entry_id} of {CLIENT_A.steam_id} has no claim."
    )

    claim(cluster.state, entry_id, minutes_ago=24 * 60 + 1)
    assert a2.entries() == ["Claimed"]
    assert a2.hangar("load Claimed") == "Loaded Claimed from hangar."
    assert cluster.grid(a2, "Claimed") == 1
    assert a1.hangar("list") == "Your hangar is empty."


def test_state_is_in_the_shared_storage(cluster):
    a1 = cluster.a1
    cluster.paste(a1, "Shared state")
    short_id = saved_id(a1.hangar("save Shared state"))

    assert short_id in cluster.state.read_text(encoding="utf-8")
    [blob] = (NODES[0].storage / "GridBlobs" / str(CLIENT_A.steam_id)).glob("*.sbc")
    assert blob.stem.startswith(short_id)
    for node in NODES:
        config = (
            node.plugin_cfg.read_text(encoding="utf-8")
            if node.plugin_cfg.exists()
            else ""
        )
        assert short_id not in config
    status = dict(line.split(": ", 1) for line in a1.hangar("status").splitlines())
    assert status["storage_root"] == str(NODES[0].storage)
    assert (status["entries"], status["cooldowns"]) == ("1", "1")


def test_slot_limit_counts_both_nodes(cluster):
    a1, a2 = cluster.a1, cluster.a2
    cluster.configure(MaxEntriesPerPlayer=2)
    cluster.paste(a1, "Node 1 first")
    cluster.paste(a1, "Node 1 second")
    cluster.paste(a2, "Node 2 first")
    saved_id(a1.hangar("save Node 1 first"))
    saved_id(a2.hangar("save Node 2 first"))
    assert a1.hangar("save Node 1 second") == "Hangar is full. Limit: 2."
    assert a1.entries() == a2.entries() == ["Node 1 first", "Node 2 first"]


def test_cooldown_counts_both_nodes(cluster):
    a1, a2 = cluster.a1, cluster.a2
    cluster.configure(SaveCooldownMinutes=60)
    cluster.paste(a1, "Cool node 1")
    cluster.paste(a2, "Cool node 2")
    saved_id(a1.hangar("save Cool node 1"))
    assert a2.hangar("save Cool node 2") == "Save cooldown active for 60 more minutes."
    assert a2.probe("cooldown", CLIENT_A.steam_id, 61) == "Probe cooldown: done"
    assert saved_id(a2.hangar("save Cool node 2"))


def test_remove_on_the_other_node(cluster):
    a1, a2 = cluster.a1, cluster.a2
    cluster.paste(a1, "Removed elsewhere")
    saved_id(a1.hangar("save Removed elsewhere"))
    entry_id = a2.entry_id()
    assert a2.hangar("remove", entry_id) == "Removed Removed elsewhere from hangar."
    assert a1.hangar("list") == "Your hangar is empty."
    assert a1.hangar("load", entry_id) == "Your hangar is empty."


def test_screen_on_both_nodes(cluster):
    """The mod's screen: a grid saved on one node is in the other's list, and
    loads, is taken back and removed there (SE-3451)"""
    a1, a2 = cluster.a1, cluster.a2
    cluster.configure(LoadUndoSeconds=600, DefaultLoadMode="OriginalPosition")
    cluster.paste(a1, "Screened", static=True)  # only a base can be undone
    one, two = Screen(a1), Screen(a2)
    undo = (ui.UNDO_BUTTON[0] + 225, ui.UNDO_BUTTON[1])  # Load near me is there
    try:
        one.open()
        one.type_name("Screened")
        done, text = one.act(lambda: one.click(ui.SAVE_BUTTON))
        assert done and saved_id(text)
        assert cluster.grid(a1, "Screened") == 0

        assert two.open().startswith("list of 1,")
        done, text = two.act(lambda: two.click(ui.LOAD_BUTTON))
        assert done and text.startswith("Loaded Screened from hangar"), text
        assert cluster.grid(a2, "Screened") == 1
        done, text = two.act(lambda: two.click(undo))
        assert done and text.startswith("Undone: Screened is back"), text
        assert cluster.grid(a2, "Screened") == 0

        # The first node's screen still shows the list of before the load
        entry = a1.entry_id()
        two.click(ui.REMOVE_BUTTON_AFTER_NEAR)
        done, text = two.act(lambda: two.click(ui.POPUP_REMOVE))
        assert (done, text) == (True, "Removed Screened from hangar.")
        gone = one.send(request(ui.LOAD, entry), NODES[0])
        assert gone == (False, "Your hangar is empty.")
    finally:
        one.close()
        two.close()


# A standalone Hangar.cfg with one stored entry and a cooldown
LEGACY_CONFIG = """<?xml version="1.0" encoding="utf-8"?>
<PluginConfig>
  <HangarEntries>
    <HangarEntry>
      <Id>0123456789abcdef0123456789abcdef</Id>
      <Scope>Player</Scope>
      <OwnerId>{steam_id}</OwnerId>
      <OwnerName>Alpha</OwnerName>
      <GridName>Legacy</GridName>
      <BlobPath>GridBlobs/{steam_id}/0123456789abcdef0123456789abcdef.sbc</BlobPath>
    </HangarEntry>
  </HangarEntries>
</PluginConfig>
"""


def test_legacy_entries_keep_hangar_off_a_node(cluster):
    """A node whose own config still has standalone entries refuses to start
    Hangar, rather than hiding them"""
    node = NODES[1]
    CLIENT_A2.stop()
    node.stop()
    node.plugin_cfg.write_text(LEGACY_CONFIG.format(steam_id=CLIENT_A.steam_id))
    node.start()
    session.join_all([(CLIENT_A2, node)])

    assert Player(CLIENT_A2, world.PLAYER_A).hangar("list") == "Hangar is not loaded."
    # Logged as critical; the exception doesn't escape the plugin's Init
    assert "must be migrated" in node.game_log()
    # The other node is unaffected
    assert cluster.a1.hangar("list") == "Your hangar is empty."
