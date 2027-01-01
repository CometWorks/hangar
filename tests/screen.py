"""The Hangar mod's screen on a test client, used as a player does: /hangar in
chat, clicks and keys. What the screen was answered is read from the client's
log, where the mod writes each answer it takes. Also sends the mod's requests
without the screen, as a modified client could. The screen ignores those
answers, so they are read from the server's output, where the probe writes
every answer."""

from __future__ import annotations

import re
import time

from session import SERVER, Player

CHANNEL = 47219
LIST, INFO, SAVE, LOAD, UNDO, REMOVE = range(6)

# Where things are, in the 1440x1080 layout of HangarWindow.cs
ROWS_TOP = 220
ROW = 40
LOAD_BUTTON = (155, 782)
NEAR_BUTTON = (350, 782)
REMOVE_BUTTON = (325, 782)
REMOVE_BUTTON_AFTER_NEAR = (550, 782)
UNDO_BUTTON = (530, 782)
REFRESH_BUTTON = (1285, 782)
NAME_FIELD = (500, 852)
SAVE_BUTTON = (880, 852)
POPUP_REMOVE = (490, 608)
POPUP_CANCEL = (950, 608)
MENU_ITEM = 44

ANSWER = re.compile(r"Hangar mod: answer (\d+) (done|refused): (.*)")
SENT = re.compile(r"Hangar probe: answer to (\d+) (\d+) (done|refused): (.*)")
# The request number of the messages sent without the screen
RAW_SEQ = 1


def _varint(value: int) -> bytes:
    out = bytearray()
    while value > 0x7F:
        out.append(value & 0x7F | 0x80)
        value >>= 7
    return bytes([*out, value])


def request(
    verb: int,
    text: str = "",
    near: bool = False,
    seq: int = RAW_SEQ,
    tag: str = "HangarRequest",
    version: int = 1,
) -> bytes:
    """A HangarRequest as protobuf writes it"""

    def string(field: int, value: str) -> bytes:
        data = value.encode()
        return bytes([field << 3 | 2]) + _varint(len(data)) + data

    return (
        string(1, tag)
        + b"\x10"
        + _varint(version)
        + b"\x18"
        + _varint(seq)
        + (b"\x20" + _varint(verb) if verb else b"")
        + (string(5, text) if text else b"")
        + (b"\x30\x01" if near else b"")
    )


class Screen:
    def __init__(self, player: Player):
        self.player = player
        self.api = player.api
        self.log = player.client.log

    # --- answers -------------------------------------------------------------

    def answers(self) -> list[tuple[int, bool, str]]:
        """(seq, done, text) of every answer this client's screen took"""
        text = self.log.read_text(encoding="utf-8", errors="replace")
        return [(int(s), d == "done", t.strip()) for s, d, t in ANSWER.findall(text)]

    def raw_answers(self, server=SERVER) -> list[tuple[bool, str]]:
        """(done, text) of every answer of the server to this player's raw messages"""
        text = server.log.read_text(encoding="utf-8", errors="replace")
        return [
            (d == "done", t.strip())
            for player, seq, d, t in SENT.findall(text)
            if (int(player), int(seq)) == (self.player.steam_id, RAW_SEQ)
        ]

    def wait_answer(self, count: int, match=lambda text: True, timeout: float = 30.0):
        """The first answer after the first count ones whose text matches"""
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            for _, done, text in self.answers()[count:]:
                if match(text):
                    return done, text
            time.sleep(0.2)
        raise TimeoutError(f"No such answer, got {self.answers()[count:]}")

    def act(self, action) -> tuple[bool, str]:
        """Does something that makes the plugin act: whether it was done, and its
        words. Waits for the list that follows, so the screen is ready again."""
        count = len(self.answers())
        action()
        answer = self.wait_answer(
            count, lambda t: not t.startswith(("list of", "details of"))
        )
        if answer[0]:
            self.wait_answer(count, lambda t: t.startswith("list of"))
        time.sleep(0.3)
        return answer

    def send(self, data: bytes, server=SERVER) -> tuple[bool, str]:
        """Sends a raw message on the mod's channel, and returns the answer"""
        count = len(self.raw_answers(server))
        self.api.send_mod_message(CHANNEL, data)
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            if answers := self.raw_answers(server)[count:]:
                return answers[0]
            time.sleep(0.2)
        raise TimeoutError("No answer")

    # --- the screen ----------------------------------------------------------

    def is_open(self) -> bool:
        return any("ModHost" in s.get("type", "") for s in self.api.list_screens())

    def open(self) -> str:
        """Opens the screen and returns what the list answer says"""
        count = len(self.answers())
        self.api.send_chat("/hangar")
        deadline = time.monotonic() + 15
        while not self.is_open():
            if time.monotonic() > deadline:
                raise TimeoutError("The screen didn't open")
            time.sleep(0.2)
        text = self.wait_answer(count)[1]
        time.sleep(0.7)  # the screen fades in
        return text

    def close(self) -> None:
        for _ in range(3):  # a field, menu or question on top goes first
            if not self.is_open():
                return
            self.api.key("Escape")
            time.sleep(0.8)
        assert not self.is_open()

    def pixel(self, at: tuple[float, float]) -> tuple[int, int]:
        """The layout is in the game's GUI area, 4:3 in the middle of the window"""
        size = self.player.client.resolution or "640x480"
        width, height = map(int, size.split("x"))
        area = height * 4 / 3
        return (
            round((width - area) / 2 + at[0] / 1440 * area),
            round(at[1] / 1080 * height),
        )

    def click(self, at: tuple[float, float], button: str = "left") -> None:
        self.api.click(*self.pixel(at), button=button)
        time.sleep(0.6)

    def row(self, number: int) -> tuple[float, float]:
        """The middle of a row, the first is 1"""
        return 300, ROWS_TOP + (number - 0.5) * ROW

    def type(self, text: str) -> None:
        """Types into the field that has the cursor. Remote gives each character
        two frames, which a busy host draws slowly."""
        self.api.type_text(text)
        time.sleep(0.5 + 0.15 * len(text))

    def type_name(self, name: str) -> None:
        self.click(NAME_FIELD)
        self.type(name)

    def menu(self, number: int, item: int) -> None:
        """Right-clicks a row and clicks an item of the menu, the first is 1"""
        x, y = self.row(number)
        self.click((x, y), button="right")
        self.click((x + 60, y + (item - 0.5) * MENU_ITEM))

    def screenshot(self, path) -> None:
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(self.api.screenshot_bytes())
