"""The plugin and the mod each have the messages between them in a file of their
own, because neither can be built with the other's. Needs no game."""

from pathlib import Path

REPO = Path(__file__).resolve().parent.parent


def test_plugin_and_mod_have_the_same_protocol():
    plugin = REPO / "ServerPlugin" / "HangarProtocol.cs"
    mod = REPO / "Mod/Data/Scripts/HangarMod/HangarProtocol.cs"
    assert plugin.read_bytes() == mod.read_bytes()
