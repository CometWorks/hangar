"""The Hangar mod's screen (SE-3451): a player lists, saves, loads, undoes and
removes grids in it, and gets the plugin's own refusals. The plugin trusts
nothing in a request: what a modified client could send is refused."""

from __future__ import annotations

import time

import pytest

import screen as ui
from conftest import saved_id
from screen import Screen, request

UNDO = {"DefaultLoadMode": "OriginalPosition", "LoadUndoSeconds": 600}


@pytest.fixture
def screen(game):
    a = Screen(game.a)
    yield a
    a.close()
    assert game.a.probe("deny", "off") == "Probe deny: off"


def store(game, *names: str, static: bool = False) -> None:
    for i, name in enumerate(names):
        game.paste(name, offset=(0.0, 0.0, -30.0 - 20.0 * i), static=static)
        saved_id(game.a.hangar("save", name))


def test_the_screen_lists_what_the_command_lists(game, screen):
    assert screen.open() == "list of 0, limit 0, near choice False"
    screen.close()
    store(game, "Listed 1", "Listed 2")
    first, second = game.a.entry_id(1), game.a.entry_id(2)
    count = len(screen.answers())
    assert screen.open() == "list of 2, limit 0, near choice False"
    # The details of the selected one, then of the one the player clicks
    screen.wait_answer(count, lambda t: t == f"details of {first}")
    screen.click(screen.row(2))
    screen.wait_answer(count, lambda t: t == f"details of {second}")


def test_slash_hangar_stays_out_of_chat(game, screen):
    before = game.b.mark()
    screen.open()
    assert not [t for _, t in game.b.chat_since(before) if "/hangar" in t]


def test_save_by_name(game, screen):
    game.paste("Named ship")
    screen.open()
    screen.type_name("Named ship")
    done, text = screen.act(lambda: screen.click(ui.SAVE_BUTTON))
    assert done and saved_id(text)
    assert game.grid("Named ship")["count"] == 0
    assert game.a.entries() == ["Named ship"]


def test_enter_saves_and_space_goes_into_the_name(game, screen):
    game.paste("Two words")
    screen.open()
    screen.type_name("Two")
    # The game gives Space and Enter to the focused close button, too
    screen.type(" words")
    assert screen.is_open()
    done, text = screen.act(lambda: screen.api.key("Enter"))
    assert done and saved_id(text)
    assert screen.is_open()
    assert game.a.entries() == ["Two words"]


def test_save_without_a_name_is_the_grid_looked_at(game, screen):
    screen.open()
    done, text = screen.act(lambda: screen.click(ui.SAVE_BUTTON))
    assert not done
    assert text == game.a.hangar("save")


def test_load_and_undo(game, screen):
    store(game, "Comes back", "Stays put", static=True)  # only a base can be undone
    game.configure(**UNDO)
    screen.open()
    # The list keeps its order, so the first row is the first one stored
    done, text = screen.act(lambda: screen.click(ui.LOAD_BUTTON))
    assert done and text.startswith("Loaded Comes back from hangar"), text
    assert game.grid("Comes back")["count"] == 1
    assert game.a.entries() == ["Stays put"]

    undo = (ui.UNDO_BUTTON[0] + 225, ui.UNDO_BUTTON[1])  # Load near me is there
    done, text = screen.act(lambda: screen.click(undo))
    assert done and text.startswith("Undone: Comes back is back"), text
    assert game.grid("Comes back")["count"] == 0
    assert sorted(game.a.entries()) == ["Comes back", "Stays put"]

    done, text = screen.act(lambda: screen.click(undo))
    assert not done and text == game.a.hangar("undo")


def test_load_near_me_only_where_the_server_allows_it(game, screen):
    store(game, "Nearby")
    game.configure(DefaultLoadMode="OriginalPosition")
    saved_at = game.site
    game.new_site()
    assert screen.open().endswith("near choice True")
    done, text = screen.act(lambda: screen.click(ui.NEAR_BUTTON))
    assert done, text
    x = game.grid("Nearby")["pos"][0]
    assert abs(x - game.site[0]) < abs(x - saved_at[0])
    screen.close()

    saved_id(game.a.hangar("save Nearby"))
    game.configure(
        DefaultLoadMode="OriginalPosition", PlayersMayChooseLoadPlace="False"
    )
    assert screen.open().endswith("near choice False")
    # A modified client asks for it anyway
    done, text = screen.send(request(ui.LOAD, game.a.entry_id(), near=True))
    assert not done
    assert text == "On this server players can't choose where a grid comes back."
    assert game.a.entries() == ["Nearby"]


def test_remove_asks_first(game, screen):
    store(game, "Scrap", "Keeper")
    screen.open()
    time.sleep(1)
    count = len(screen.answers())
    screen.click(ui.REMOVE_BUTTON)
    screen.click(ui.POPUP_CANCEL)
    screen.click(ui.REMOVE_BUTTON)
    screen.api.key("Escape")
    time.sleep(0.5)
    assert screen.is_open()
    assert len(screen.answers()) == count
    assert game.a.entries() == ["Scrap", "Keeper"]

    screen.click(ui.REMOVE_BUTTON)
    done, text = screen.act(lambda: screen.click(ui.POPUP_REMOVE))
    assert (done, text) == (True, "Removed Scrap from hangar.")
    assert game.a.entries() == ["Keeper"]


def test_right_click_menu(game, screen):
    store(game, "Menu 1", "Menu 2")
    screen.open()
    done, text = screen.act(lambda: screen.menu(2, 1))
    assert done and text.startswith("Loaded Menu 2 from hangar"), text
    screen.menu(1, 2)
    done, text = screen.act(lambda: screen.click(ui.POPUP_REMOVE))
    assert (done, text) == (True, "Removed Menu 1 from hangar.")


def test_refusals_come_in_the_plugins_words(game, screen):
    game.paste("First")
    game.paste("Second", offset=(0.0, 0.0, -60.0))
    game.configure(MaxEntriesPerPlayer=1)
    screen.open()
    screen.type_name("First")
    assert screen.act(lambda: screen.click(ui.SAVE_BUTTON))[0]
    screen.type_name("Second")
    full = screen.act(lambda: screen.click(ui.SAVE_BUTTON))
    assert full == (False, "Hangar is full. Limit: 1.")

    game.configure(SaveCooldownMinutes=60)
    game.a.probe("cooldown", game.a.steam_id, 0)
    screen.type_name("Second")
    cooling = screen.act(lambda: screen.click(ui.SAVE_BUTTON))
    assert cooling == (False, "Save cooldown active for 60 more minutes.")

    game.configure(LoadCooldownMinutes=30)
    game.a.probe("loadcooldown", game.a.steam_id, 20)
    cooling = screen.act(lambda: screen.click(ui.LOAD_BUTTON))
    assert cooling == (False, "Load cooldown active for 10 more minutes.")
    assert game.grid("Second")["count"] == 1


@pytest.mark.parametrize("command", ["load", "remove", "save", "undo", "info", "list"])
def test_a_denied_command_is_denied_in_the_screen(game, command):
    """Another plugin's command rules, such as Essentials', sit on the dispatcher"""
    store(game, "Ruled")
    entry = game.a.entry_id()
    screen = Screen(game.a)
    verb = getattr(ui, command.upper())
    assert game.a.probe(f"deny hangar {command}") == f"Probe deny: hangar {command}"
    try:
        answer = screen.send(request(verb, "" if command == "list" else entry))
        assert answer == (False, f"!hangar {command} is denied here.")
        game.a.probe("deny hangar")
        answer = screen.send(request(verb, "" if command == "list" else entry))
        assert answer == (False, "!hangar is denied here.")
    finally:
        assert game.a.probe("deny off") == "Probe deny: off"
    assert game.a.entries() == ["Ruled"]


def test_a_disabled_hangar_says_so(game):
    store(game, "Switched off")
    entry = game.a.entry_id()
    game.configure(Enabled="False")
    screen = Screen(game.a)
    assert screen.send(request(ui.LOAD, entry)) == (False, "Hangar is disabled.")


def test_forged_requests_for_another_players_grid(game):
    """B knows the id of A's entry and sends it, with the mod's own messages"""
    store(game, "Not for B")
    entry = game.a.entry_id()
    b = Screen(game.b)
    for verb in (ui.INFO, ui.LOAD, ui.REMOVE):
        assert b.send(request(verb, entry)) == (False, "Your hangar is empty.")
    game.bring_b()
    game.paste("B's own", player=game.b, offset=(0.0, 0.0, 30.0))
    saved_id(game.b.hangar("save B's own"))
    for verb in (ui.INFO, ui.LOAD, ui.REMOVE):
        refused = b.send(request(verb, entry))
        assert refused == (False, f"No hangar entry matches '{entry}'.")
    assert b.send(request(ui.LIST)) == (True, "list of 1")
    assert game.a.entries() == ["Not for B"]
    assert game.b.entries() == ["B's own"]
    assert game.grid("Not for B")["count"] == 0


@pytest.mark.parametrize(
    "verb,text",
    [
        (ui.LOAD, ""),
        (ui.LOAD, "1"),
        (ui.REMOVE, ""),
        (ui.REMOVE, "Only one"),
        (ui.LOAD, "0" * 31 + " "),
        (ui.SAVE, "x" * 300),
        (17, "0" * 32),
    ],
)
def test_malformed_requests_do_nothing(game, verb, text):
    store(game, "Only one")
    answer = Screen(game.a).send(request(verb, text))
    assert answer == (False, "Hangar doesn't know that request.")
    assert game.a.entries() == ["Only one"]


def test_a_name_can_not_carry_another_command(game):
    store(game, "Safe")
    screen = Screen(game.a)
    name = 'x" \\" "remove 1'
    done, text = screen.send(request(ui.SAVE, name))
    assert (done, text) == (False, f"Grid not found: {name}")
    assert game.a.entries() == ["Safe"]


def test_another_version_of_the_mod_is_told(game):
    done, text = Screen(game.a).send(request(ui.LIST, version=99))
    assert not done and "different versions" in text


def test_the_screen_only_takes_answers_to_its_own_requests(game, screen):
    store(game, "Shown 1", "Shown 2")
    first, second = game.a.entry_id(1), game.a.entry_id(2)
    count = len(screen.answers())
    screen.open()
    screen.wait_answer(count, lambda t: t == f"details of {first}")
    taken = screen.answers()
    last = taken[-1][0]
    for seq in (0, ui.RAW_SEQ, last - 1, last, last + 1):
        for kind in ("list", "details", "text", "version"):
            reply = game.a.probe("answer", game.a.steam_id, seq, kind, second)
            assert reply == "Probe answer: sent"
    time.sleep(1)
    assert screen.answers() == taken

    # Row 2 is still there, and its details are still to be asked for
    screen.click(screen.row(2))
    screen.wait_answer(len(taken), lambda t: t == f"details of {second}")
    done, text = screen.act(lambda: screen.click(ui.LOAD_BUTTON))
    assert done and text.startswith("Loaded Shown 2 from hangar"), text
    assert game.a.entries() == ["Shown 1"]


def test_a_row_without_a_proper_id_is_left_out(game, screen):
    store(game, "Proper")
    assert game.a.probe("badrow on") == "Probe badrow: on"
    try:
        assert screen.open().startswith("list of 1,")
    finally:
        assert game.a.probe("badrow off") == "Probe badrow: off"


def test_other_messages_on_the_channel_are_ignored(game):
    screen = Screen(game.b)
    count = len(screen.raw_answers())
    for data in (b"", b"\xff" * 64, b"\x0a\xff", request(ui.LIST, tag="Other mod")):
        screen.api.send_mod_message(ui.CHANNEL, data)
    screen.api.send_mod_message(ui.CHANNEL, request(ui.LIST, "x" * 4000))
    time.sleep(2)
    assert len(screen.raw_answers()) == count
    assert screen.send(request(ui.LIST))[1].startswith("list of 0")


def test_a_flood_is_cut_off(game):
    screen = Screen(game.b)
    time.sleep(10)
    count = len(screen.raw_answers())
    for _ in range(50):
        screen.api.send_mod_message(ui.CHANNEL, request(ui.LIST))
    time.sleep(1)
    assert len(screen.raw_answers()) - count == 30
    time.sleep(10)
    assert screen.send(request(ui.LIST))[1].startswith("list of 0")
