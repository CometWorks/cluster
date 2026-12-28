"""SE-3302: toolbar slots of client plugins stay with the player across the cluster.

P3-PLR-04 runs a client with the Toolbar Manager and Camera Group plugins. On foot it puts a welder, an emote,
two of Toolbar Manager's groups and a group the client doesn't have on the character toolbar, then sits in a ship
and puts a camera group with the View action on the cockpit's toolbar. Then:

    a handover of the client with that ship to node-2, and one more character group set there (on foot)
      -> a relog with an empty client data folder, so the toolbar comes from node-2's copy
      -> a stop and start of the whole cluster, and a login

After each step the client and the World Authority's record must hold the same item in every slot, not merely
the same number of items.

The nodes and the World Authority need Bugfixes 1.31.0 or later, which keeps such slots. Set CLUSTER_BUGFIXES to a
Bugfixes working copy (the toolbar probe comes from its tests/keep-toolbar-items), CLUSTER_TOOLBAR_MANAGER to one of
se-toolbar-manager 1.11.0 or later and CLUSTER_CAMERA_GROUP to one of se-camera-group.
"""

from __future__ import annotations

import json
import os
import time
from pathlib import Path

from cluster import ClusterError, wait_until
from scenarios_core import (
    CLIENT_ID,
    _character,
    _client_node,
    _enter_nearest_cockpit,
    _put_client_on,
)

PLAIN = {0: "PhysicalGunObject/WelderItem", 1: "AnimationDefinition/Wave"}
GROUPS = {
    2: "ToolbarManager:tools",
    3: "ToolbarManager:26abf3fa3019468ead9ef7b1b2636f52",
    12: "ToolbarManager:0123456789abcdef0123456789abcdef",
}
LATE_GROUP = (4, "ToolbarManager:89abcdef0123456789abcdef01234567")
CAMERA = "group Cameras View"


def _checkout(variable: str, manifest: str) -> Path:
    path = Path(os.environ.get(variable, "")).expanduser() / manifest
    if not path.is_file():
        raise ClusterError(f"P3-PLR-04 needs {variable}, a working copy with {manifest}")
    return path


class _Probe:
    """The toolbar probe of one client process: Bugfixes' tests/keep-toolbar-items/probe/Source/Plugin.cs"""

    def __init__(self, bench, key):
        self.folder = Path(bench.clients[key].user_data) / "toolbar-probe"

    def lines(self) -> list[list[str]]:
        try:
            return [line.split("\t") for line in (self.folder / "state").read_text().splitlines()]
        except FileNotFoundError:
            return []

    def done(self) -> int:
        lines = self.lines()
        return int(lines[0][1]) if lines else -1

    def slots(self) -> dict[int, str]:
        return {int(line[1]): line[2] for line in self.lines() if line[0] == "client"}

    def cockpits(self) -> list[str]:
        return [line[2] for line in self.lines() if line[0].startswith("cockpit:")]

    def run(self, *commands: str) -> None:
        wait_until(lambda: self.done() >= 0, 60, "the toolbar probe")
        target = self.done() + len(commands)
        new = self.folder / "command.new"
        new.write_text("".join(f"{command}\n" for command in commands))
        new.rename(self.folder / "command")
        wait_until(lambda: self.done() >= target, 60, f"probe commands {commands}")


def _settle(read, passed, timeout: float = 60):
    """read's value once it passes, or its last one after the timeout"""
    deadline = time.monotonic() + timeout
    while not passed(value := read()) and time.monotonic() < deadline:
        time.sleep(1)
    return value


def _stored_slots(bench) -> dict[int, str]:
    """The item the World Authority holds in each used slot, in the probe's own form (toolbarSlots)."""
    profiles = bench.cluster.node("wa-1", "/player-profiles").get("profiles") or []
    record = next((p for p in profiles if p["player"] == f"{CLIENT_ID}:0"), None)
    return {slot["index"]: slot["item"] for slot in (record or {}).get("toolbarSlots", [])}


def _leave_cockpit(bench, api) -> None:
    """Stands the character up so a character-slot change reaches the server (the game sends such a change only
    while the character is the controlled entity, not while seated)."""
    if (_character(api) or {}).get("state") != "sitting":
        return
    api.character_use()
    wait_until(lambda: (_character(api) or {}).get("state") != "sitting", 15, "the character to stand up")


def p3_plr_04(bench) -> None:
    plugins = (
        _checkout("CLUSTER_BUGFIXES", "tests/keep-toolbar-items/probe/ToolbarProbe.xml"),
        _checkout("CLUSTER_TOOLBAR_MANAGER", "ToolbarManager.xml"),
        _checkout("CLUSTER_CAMERA_GROUP", "CameraGroup.xml"),
    )
    expected = {i: f"MyObjectBuilder_{item}" for i, item in PLAIN.items()}
    expected |= {i: f"group {name}" for i, name in GROUPS.items()}
    record: dict = {}

    def join(label: str | None = None) -> _Probe:
        bench.start_client(CLIENT_ID, label=label, render=False, dev_plugins=plugins)
        bench.wait_spawned(CLIENT_ID)
        return _Probe(bench, label or CLIENT_ID)

    def compare(step: str, probe: _Probe, camera: bool = True) -> None:
        marked = expected.keys()
        slots = _settle(
            lambda: {i: item for i, item in probe.slots().items() if i in marked},
            lambda value: value == expected,
        )
        record[step] = {"node": _client_node(bench), "client": probe.slots(), "cockpits": probe.cockpits()}
        bench.check(f"{step}: the client has every slot", slots == expected, json.dumps(slots))
        # The World Authority must hold the same item in each marked slot, not merely as many items, so the
        # check compares the stored item in every slot against what the client set.
        stored = _settle(
            lambda: {i: item for i, item in _stored_slots(bench).items() if i in marked},
            lambda value: value == expected,
        )
        record[step]["stored"] = _stored_slots(bench)
        bench.check(f"{step}: the World Authority holds every slot the client set", stored == expected,
                    json.dumps({"stored": stored, "expected": expected}))
        if camera:
            cockpits = _settle(probe.cockpits, lambda value: CAMERA in value)
            bench.check(f"{step}: the cockpit has the camera group", CAMERA in cockpits, json.dumps(cockpits))

    try:
        bench.start_cluster(nodes=["node-1", "node-2", "wa-1"])
        probe = join()
        # Character slots go in while the player is on foot: the game sends a character-slot change to the server
        # only while the character is the controlled entity, not while seated in a cockpit.
        probe.run(
            *(f"def {i} {item}" for i, item in PLAIN.items()),
            *(f"group {i} {name}" for i, name in GROUPS.items()),
        )
        _enter_nearest_cockpit(bench, bench.apis[CLIENT_ID])
        probe.run("cockpit 0 Cameras View")
        compare("set", probe)

        source = _client_node(bench)
        target = "node-2" if source == "node-1" else "node-1"
        _put_client_on(bench, CLIENT_ID, target)
        compare("handover", probe)
        index, name = LATE_GROUP
        # The late group is a character slot too, so stand up to set it, confirm it reached the server, then sit
        # back so the relog and restart respawn the player in the ship that carries the camera group.
        _leave_cockpit(bench, bench.apis[CLIENT_ID])
        probe.run(f"group {index} {name}")
        expected[index] = f"group {name}"
        compare("set after the handover", probe)
        _enter_nearest_cockpit(bench, bench.apis[CLIENT_ID])

        bench.kill_client(CLIENT_ID)
        time.sleep(10)
        probe = join("relog")
        compare("relog", probe)

        bench.kill_client("relog")
        time.sleep(10)
        stopped = bench.cluster.stop(grace=240)
        bench.check("the cluster stopped cleanly", stopped)
        bench.cluster.start()
        bench.cluster.wait_ready(serving=True)
        probe = join("restart")
        compare("restart", probe)
        bench.exercised(route=f"{source} -> {target} (handover) -> relog -> cluster restart")
    finally:
        bench.record("toolbar-items", record)


SCENARIOS_TOOLBAR_ITEMS = {
    "P3-PLR-04": (
        p3_plr_04,
        "SE-3302: toolbar slots of client plugins survive a handover, a relog and a cluster restart",
        "P3",
    ),
}
