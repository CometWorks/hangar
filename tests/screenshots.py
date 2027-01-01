"""Pictures of the Hangar mod's screen on a rendering client, for a look at the
layout::

    HG_TASK=hangar-shots HG_RENDER=1280x720 uv run python tests/screenshots.py OUT_DIR
"""

from __future__ import annotations

import sys
import time
from pathlib import Path

import screen as ui
import session
from conftest import Game
from screen import Screen

NAMES = (
    "Blue Ship 4711",
    "Mining Barge with a very long name that doesn't fit its column",
    "Ürsula's Rover",
    "Moon Base",
)


def main(out: Path) -> None:
    session.stop_all()
    try:
        session.prepare()
        session.SERVER.start()
        session.join_all()
        game = Game()
        game.new_site()
        game.configure(
            MaxEntriesPerPlayer=5,
            DefaultLoadMode="OriginalPosition",
            LoadUndoSeconds=600,
        )
        for i, name in enumerate(NAMES):
            game.paste(
                name, offset=(0.0, 0.0, -30.0 - 20.0 * i), static=name == "Moon Base"
            )
            print(game.a.hangar("save", f'"{name}"'))
        size = session.CLIENT_A.resolution
        screen = Screen(game.a)

        def shot(name: str) -> None:
            time.sleep(1)
            screen.screenshot(out / f"{size}-{name}.png")

        screen.open()
        screen.click(screen.row(2))
        shot("1-list")
        screen.click(screen.row(1), button="right")
        shot("2-menu")
        screen.api.key("Escape")
        time.sleep(0.5)
        screen.click(ui.REMOVE_BUTTON_AFTER_NEAR)
        shot("3-remove")
        screen.click(ui.POPUP_CANCEL)
        screen.click(screen.row(4))
        time.sleep(1)
        print(screen.act(lambda: screen.click(ui.LOAD_BUTTON)))
        shot("4-loaded")
        game.configure(MaxEntriesPerPlayer=3, DefaultLoadMode="OriginalPosition")
        game.paste("One too many", offset=(0.0, 0.0, 40.0))
        screen.click(ui.REFRESH_BUTTON)
        time.sleep(1)
        screen.type_name("One too many")
        shot("5-name")
        print(screen.act(lambda: screen.click(ui.SAVE_BUTTON)))
        shot("6-full")
        screen.close()
        game.a.probe("wipe")
        screen.open()
        shot("7-empty")
    finally:
        session.stop_all()


if __name__ == "__main__":
    main(Path(sys.argv[1]))
