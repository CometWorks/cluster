"""SE-3007: a client keeps its grids when its node changes.

    python Test/keep_view_scenario.py [--keep true|false|default] [--legs seated,standing,...]   (Test/'s venv, host.env)

WA + node-1 + node-2 and two clients. A ship with a docked ship and a rotor's top, a station, a ship at rest and one that
drifts by are units of their own; the legs move them between the nodes with a placement pin. Client A travels, client B
stands on the ship at rest on node-2 and watches the ships as ghosts and as simulated grids in turn.

  seated     A sits in the ship, which goes to node-2 and back
  sender     A sits, and the nodes send what they queued only every 60 ms: do the last removals reach the client?
  standing   A stands on the ship's floor in 1 g
  station    A stands on the station
  aboard     A sits, B stands on the same ship
  slow       A sits, and the target isn't ready for it for 6.5 s, then 12 s: longer than the source's control check waits
  repeat     A sits, ten times there and back
  rotate     A sits in the ship and B stands on the ship at rest, both on one node, which is recycled (run it alone or
             last: the nodes of the other legs are gone afterwards)
  coast      A flies the ship forward, and the target isn't ready for 12 s: who steers, how far does the ship go
  giveup     as coast, and the target doesn't get ready at all: what the player gets when the Gateway gives up
  gateway    the Gateway is killed while the target isn't ready, and started again (coast, giveup, gateway: ask for them)
  crew       four clients aboard the ship, which changes its node and goes back 10, 3 and 0 s later (ask for it)
  docks      A's ship docks in its first frame on the new node, so its unit ends there (ask for it)
  broken     A's ship breaks apart on the new node while that isn't ready for A, and the piece with A comes back (ask for
             it)
  broken_left, broken_lost  the same, and before the Gateway's cleanup of the first change A leaves the seat that came
             back, or the cockpit is taken apart (ask for them)
  tools      A holds on a drill, a welder and a grinder of a ship that changes its node, and lets go during or after the
             change: nothing runs with nobody holding it (ask for it)
  pistons    A flies a ship with a piston of each type, extended and moving, whose landing gear holds a plate, five times
             there and back, on nodes without the Bugfixes plugin (ask for it alone)
  pistons_plate  the same with A in a seat of the plate (ask for it alone)
  scripts    A sits in the ship with eight running scripts that hold much memory and storage, three times there and
             back (ask for it)
  split_behind  a big station falls apart just after A has left its node: A shows all parts (SE-3117, ask for it)
  shrunk     a station loses one block while node-1 is building its ghost. Nobody changes the node, and the players there
             see the station all the time (SE-3201), each time the same block goes (SE-3203)
  loading    a station of node-2 falls apart while node-1 still sends A its old copy: A shows all parts, and the station too.
             And one that keeps falling apart: A doesn't start over without end (ask for it)
  leftovers  after `loading`: what A's client still has although its node hasn't given it, then after each of two changes of
             A's node (ask for it; it only counts)
  fresh      a grid of 6,000 blocks appears just before A changes its node: it stays on the screen (SE-3200, ask for it)
  pilot_first  a pilot is at A before its ship when A changes its node: nothing of it is left (SE-3341, ask for it)
  moving     A sits in the ship, which drifts at 2 m/s, five times there and back: the pause as both clients see it
             (ask for it)
  refused    node-1's end marker never arrives and it takes the ship back, A seated in it: at once, and after the client
             was on the other node (ask for it)
  refused_seats  the same with a passenger in a subgrid's seat and in a cryo chamber, and with players who leave the seat,
             log off or die while the ship is stopped (run it alone or last: B is gone and A dead afterwards)
  takebacks  the ship speeds up and turns while node-1 takes it back, with a pilot and a passenger in a subgrid's seat,
             CLUSTER_TEST_KEEP_ROUNDS times (ask for it)
  repairs    A sits and goes to the node that shows the station as an old copy. A block of the station is damaged there
             and one destroyed, both are repaired on the owner, and A comes back (SE-3106)
  texts      A leaves the station's node, B edits all texts there, A comes back and edits them too, without a new login.
             Then the same while A watches the station's copy, and with B's edit within a second of A's change (SE-3107)
  own_edit   A stands on the station and edits its texts while the station changes its node: how many edits are lost, and
             what A sees then (ask for it; it only counts)
  settings   blocks of node-1's station are switched and set: B, on node-2 all the time, sees it soon after, and nothing
             jumps back when A changes its node. Then 200 lights blink: what that costs (SE-3228, ask for it)
  usable     the station and the ship change their nodes: both players have every block's owner and the spots to use it at
             (DIS-202, ask for it)
  behind     node-1 builds its ghost of a station again, which got 400 and then 1,200 blocks meanwhile that nobody told
             node-1 of. The players there see them, and the station stays on the screen (SE-3202, ask for it)
  returns    B leaves node-2 and comes back a minute later: node-2 kept its ghost of the station meanwhile, but not that of
             a station that was deleted, nor that of the ship (SE-3252, ask for it)
  kept_cost  what node-2's ghost of a station with CLUSTER_TEST_KEEP_EXTRA blocks (10,000) costs in memory and frame time
             while it waits CLUSTER_TEST_KEEP_WAIT s (300) for the next player (SE-3252, ask for it; it only counts)
  many_texts  700 blocks get 2,048 new characters each while A is away: the station stays on the screen (ask for it)
  outdated   A sits in a ship of CLUSTER_TEST_KEEP_SHIP_EXTRA blocks, there and back with nothing changed, with a value
             that a plugin stored on the grid and with other fuel in its hydrogen engine (CLUSTER_TEST_KEEP_OUTDATED:
             same,storage,fuel): the steps of each change, what the target built again, and how long the
             Gateway doesn't know that the ship runs there (SE-3074, ask for it)
  built_late  A sits in a ship of CLUSTER_TEST_KEEP_SHIP_EXTRA blocks (500 or more), CLUSTER_TEST_KEEP_ROUNDS times there and
             back, and the target builds it again after each stop: A is adopted in its seat (SE-3416, ask for it)
  region     A's view goes from node-2 to node-3 while the Gateway is in another region: straight, through the Gateway when
             that fails or is off, and on to node-1 (SE-3074, ask for it; the two-region rig with
             CLUSTER_MR_REMOTE_SERVING=2)
  streamed   blocks are damaged while a big station is on its way to the clients, and while the clients stand still for a
             second, which is only counted. Nobody changes the node (SE-3106, ask for it)
  panels     a player and a script add to a text panel's text between the changes of its grid's node (SE-3107)
  beside     the station changes its node while its blocks are repaired and hit all the time. The players stay on their
             nodes, and 15 s later the blocks have the integrity their node knows (SE-3106)
  paint      a block of the ship is painted just before or after the ship's change of node, and the message is lost: A gets
             the paint all the same
  last_hits  the ship changes its node, CLUSTER_TEST_KEEP_ROUNDS times, while its blocks are repaired and hit. That ends
             with the change or shortly after, so nothing corrects a hit that counts twice for a player beside it (SE-3126)
  start_hits the station comes back to node-1, where A is, and an armor block of it is hit in the frame of the start,
             CLUSTER_TEST_KEEP_ROUNDS times (5): A sees the damage, and so does B, who has its ghost (SE-3250)
  growing    B stays on node-2 while blocks are built, welded, painted and replaced on node-1's station: B sees them, also
             those that came while node-2 built its copy (SE-3185)
  selftest   every section of the node's self-test on both nodes (ask for it)
  welding    the same with a station that is welded and built on for CLUSTER_TEST_KEEP_WELD_SECONDS: what it costs both
             nodes. CLUSTER_TEST_KEEP_EXTRA sets the size (ask for it)
  pace       A sits, twice there and back, while blocks, names and inventories change before, during and after the change

Each client runs KeepViewProbe, which writes every grid that leaves or enters the scene, every started and stopped sound
and every pause in the state updates. A leg passes when no grid of the scene left it on any client, no grid is another
object afterwards, the blocks and inventories are those of the grid's node, the sounds went on and the traveler steers.
Prints a LEG line with the numbers per leg and client, then PASS or FAIL. With the key off the legs are expected to fail:
that is what players see today.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import re
import shutil
import signal
import threading
import time
from collections import Counter
from collections.abc import Callable
from datetime import datetime, timezone
from pathlib import Path
from urllib.parse import quote

import bench as bench_module
import magnetar_config
from cluster import ClusterError, wait_until
from flip_scenario import check_logs
from given_objects import check_given, check_never_loaded
from scenarios_ai import _post_json
from scenarios_core import (
    CLIENT_ID,
    _character,
    _enter_nearest_cockpit,
    _level,
    _lines,
)
from scenarios_wa import _session as _session_of
from scenarios_region_window_crash import _kill_gateway
from scenarios_wa_ops import _poll, _try
from character_units_scenario import CONFIG, unit_owner
from flip_scenario import fault, flips
from rotation_aboard_scenario import node_at

N1, N2, N3 = "node-1", "node-2", "node-3"
# In a leg whose name starts so, grids may leave the client's scene as long as they come back.
RELOADS = "reloads: "
A, B, C, D = (CLIENT_ID + n for n in range(4))
PROBE = Path(__file__).parent / "KeepViewProbe/KeepViewProbe.xml"
LEGS = (
    "seated",
    "sender",
    "standing",
    "station",
    "aboard",
    "slow",
    "pace",
    "repairs",
    "beside",
    "paint",
    "last_hits",
    "start_hits",
    "texts",
    "panels",
    "growing",
    "repeat",
    "zone_block",
)
ON_REQUEST = (
    "pistons",
    "pistons_plate",
    "welding",
    "selftest",
    "tools",
    "coast",
    "giveup",
    "gateway",
    "rotate",
    "crew",
    "docks",
    "broken",
    "broken_left",
    "broken_lost",
    "broken_crew",
    "broken_early",
    "broken_hop",
    "remote",
    "passes",
    "wall",
    "scripts",
    "moving",
    "refused",
    "refused_seats",
    "takebacks",
    "split",
    "split_behind",
    "shrunk",
    "loading",
    "leftovers",
    "fresh",
    "pilot_first",
    "loose_body",
    "taken",
    "armor",
    "leaving",
    "offline",
    "lost_gateway",
    "dead_target",
    "toggle",
    "frames",
    "frames_crew",
    "own_edit",
    "settings",
    "usable",
    "behind",
    "returns",
    "kept_cost",
    "many_texts",
    "streamed",
    "outdated",
    "built_late",
    "region",
)
# A value that a plugin keeps on a grid and reads there each time (Octahedron's cleanup rules).
PLUGIN_KEY = "6b2e8f14-3c7a-4d95-b1e0-7f4a2c9d5e31"
# What a check leaves out, with its ticket.
EARLY_ANSWER = "SE-3226, the answer to an older packet of the same number counts for this change, which got lost"


def early_answer_fixed() -> bool:
    """0.4.47 has the fix for EARLY_ANSWER."""
    manifest = json.loads((bench_module.HOST.package / "manifest.json").read_text())
    return tuple(map(int, manifest["version"].split(".")[:3])) >= (0, 4, 47)


DEAD_PANELS = "SE-3244, a panel whose component has lost its block shows no new text"
# 0: nothing is known, for a build that has the fixes.
KNOWN = os.environ.get("CLUSTER_TEST_KEEP_KNOWN") != "0"

PANEL_SCRIPT = """
public void Main(string argument) {
  var panels = new List<IMyTextPanel>();
  GridTerminalSystem.GetBlocksOfType(panels, p => p.CubeGrid == Me.CubeGrid);
  panels[0].WriteText(panels[0].GetText() + argument);
}
"""
# Fills its memory with 2000 objects, 100 per run, and writes 30 kB of storage at each save.
SCRIPT = """
class Thing { public string Name; public Vector3D At; public double[] Past = new double[8]; }
List<Thing> things = new List<Thing>();
Dictionary<string, Thing> byName = new Dictionary<string, Thing>();
List<IMyTerminalBlock> blocks = new List<IMyTerminalBlock>();
int runs;
public Program() { Runtime.UpdateFrequency = UpdateFrequency.Update10; Me.CustomName = "pbw-" + Me.EntityId; }
public void Save() {
  var text = new StringBuilder();
  for (int i = 0; i < things.Count && i < 1000; i++) text.Append(things[i].Name).Append(';').Append(i * 7919).Append('\\n');
  Storage = text.ToString();
}
public void Main(string argument, UpdateType source) {
  runs++;
  if (runs % 10 == 1) GridTerminalSystem.GetBlocks(blocks);
  for (int i = 0; i < 100 && things.Count < 2000; i++) {
    var thing = new Thing { Name = "thing number " + things.Count, At = new Vector3D(things.Count, runs, i) };
    things.Add(thing); byName[thing.Name] = thing;
  }
  Me.CustomData = things.Count + " " + Storage.Length + " " + runs;
}
"""


LEFT = re.compile(
    r"(?P<at>\S+ \S+) .*keep_view_removals client=(?P<client>\d+) ids=(?P<ids>\[.*\])"
)
ADOPTED = re.compile(r"(?P<at>\S+ \S+) .*client-view adopt client=(?P<client>\d+)")


class Probe:
    """The events a client's KeepViewProbe wrote."""

    def __init__(self, path: Path):
        self.path = path

    def events(self) -> list[dict]:
        rows = []
        for line in self.path.read_text().splitlines() if self.path.exists() else []:
            try:
                rows.append(json.loads(line))
            except ValueError:  # the line being written
                pass
        return rows

    def grids(self) -> dict[int, dict]:
        """The grids in the scene now, by entity id."""
        now: dict[int, dict] = {}
        for row in self.events():
            if row["e"] == "grid+":
                now[row["id"]] = row
            elif row["e"] == "grid-":
                now.pop(row["id"], None)
        return now

    def state(self, grid: int) -> dict:
        return next(
            (
                r["blocks"]
                for r in reversed(self.events())
                if r["e"] == "state" and r["id"] == grid
            ),
            {},
        )

    def unseen(self, whole: int, parts: set[int]) -> dict[int, list[float] | None]:
        """How long, in seconds, a station that fell apart and each of its parts were off the screen: one number for each
        time. A part is on the screen as long as its blocks are still in the station. None: the client never lost a part's
        blocks and never showed the part, or it built the part itself."""
        rows = self.events()
        cells = {
            row["id"]: row["cellsSum"]
            for row in reversed(rows)
            if row["e"] == "grid+" and row["id"] in parts
        }
        off: dict[int, float] = {}
        times: dict[int, list[float]] = {}
        shown: set[int] = set()
        for row in rows:
            grid, at, kind = row.get("id"), row["t"], row["e"]
            if kind == "raze" and grid == whole:
                for part in parts - shown:
                    if cells.get(part) == row["cellsSum"]:
                        off.setdefault(part, at)
            elif kind == "grid-" and grid == whole:
                off[whole] = at
                for part in parts - shown:
                    off.setdefault(part, at)
            elif kind == "grid-" and grid in parts:
                off[grid] = at
            elif kind == "grid+" and (grid == whole or grid in parts):
                shown.add(grid)
                if grid in off:
                    times.setdefault(grid, []).append(
                        round((at - off.pop(grid)) / 1000, 2)
                    )
                elif grid == whole:
                    times[whole] = []
        for grid, at in off.items():  # never came back
            times.setdefault(grid, []).append(round((rows[-1]["t"] - at) / 1000, 2))
        return {grid: times.get(grid) for grid in {whole} | parts}

    def leg(self, begin: float, end: float, watched: dict[int, str]) -> dict:
        """What happened between two times (Unix ms) to the watched grids {id: name}."""
        there: dict[int, dict] = {}
        gone: dict[int, float] = {}
        result = {
            "gone": {},
            "recreated": {},
            "blocks": {},
            "sounds": {},
            # The longest gap in the server's updates over the whole leg, ordinary ones included: not the switch's pause,
            # which the leg "moving" measures.
            "syncGapMs": 0,
            "created": 0,
            "destroyed": 0,
            "bodies": 0,
            "bytesPeak": 0,
            "bytes": 0,
            # Per second, the median of the leg's last six seconds: what the client gets when nothing happens.
            "bytesQuiet": 0,
            # The other player's body on this client: how often it became another entity, how long it was away.
            "otherReplaced": 0,
            "otherGoneMs": 0,
        }
        away = None
        playing: dict[int, float | None] = {}
        quiet = []
        for row in self.events():
            at, kind, grid = row["t"], row["e"], row.get("id")
            inside = begin <= at <= end
            if kind == "sound":
                if inside and not row["playing"]:
                    playing[grid] = at
                elif row["playing"] and playing.get(grid):
                    name = "jukebox" if row["jukebox"] else "sound"
                    ms = result["sounds"].get(name, 0)
                    result["sounds"][name] = max(ms, round(at - playing.pop(grid)))
            elif kind == "grid-" and grid in watched:
                if inside:
                    gone[grid] = at
            elif kind == "grid+" and grid in watched:
                if grid in gone:
                    name = watched[grid]
                    result["gone"][name] = max(
                        result["gone"].get(name, 0), round(at - gone.pop(grid))
                    )
                if inside and grid in there and there[grid]["obj"] != row["obj"]:
                    result["recreated"][watched[grid]] = (
                        result["recreated"].get(watched[grid], 0) + 1
                    )
                there[grid] = row
            elif inside and kind == "block" and grid in watched:
                was = result["blocks"].get(watched[grid], [0, 0])
                result["blocks"][watched[grid]] = [
                    was[0] + row["added"],
                    was[1] + row["removed"],
                ]
            elif kind == "other-" and inside:
                away = at
            elif kind == "other+":
                if away is not None:
                    result["otherGoneMs"] = max(result["otherGoneMs"], round(at - away))
                    away = None
                if inside:
                    result["otherReplaced"] += 1
            elif inside and kind == "sync":
                result["syncGapMs"] = max(result["syncGapMs"], row["gap"])
            elif inside and kind == "replicables":
                result["created"] += row["created"]
                result["destroyed"] += row["destroyed"]
            elif inside and kind == "body":
                result["bodies"] += 1
            elif inside and kind == "bytes":
                result["bytesPeak"] = max(result["bytesPeak"], row["n"])
                result["bytes"] += row["n"]
                quiet.append(row["n"])
        if away is not None:
            result["otherGoneMs"] = -1
        if quiet:
            result["bytesQuiet"] = sorted(quiet[-6:])[len(quiet[-6:]) // 2]
        for grid in gone:
            result["gone"][watched[grid]] = -1  # never came back
        for grid, at in playing.items():
            if at:
                result["sounds"][f"silent-{grid}"] = -1
        return result


def pause(
    moves: list[dict], marks: dict, quiet: float, begin: float, end: float
) -> dict:
    """The gaps in a ship's updates on one client, in ms: `flip` around the move of its simulation, `follow` around the
    pilot's switch, `switch` the longer one, `other` the longest elsewhere in the leg, `quiet` the longest from quiet to
    begin, `still` how long the ship stood still on the screen during the change and `step` its jump afterwards.
    """
    at = [e["t"] for e in moves if e["e"] == "move" and quiet <= e["t"] <= end]
    gaps = list(zip(at, at[1:]))

    def longest(some) -> int | None:
        return max((b - a for a, b in some), default=None)

    def over(first: str, last: str) -> list:
        if first not in marks or last not in marks:
            return []
        return [g for g in gaps if g[0] <= marks[last] and g[1] >= marks[first]]

    flip, follow = over("stopped", "started"), over("left", "adopted")
    stills = [
        (e["gap"], e["step"])
        for e in moves
        if e["e"] == "still"
        and "stopped" in marks
        and marks["stopped"] <= e["t"] <= marks.get("adopted", end) + 1000
    ]
    return {
        "flip": longest(flip),
        "follow": longest(follow),
        "switch": longest(flip + follow),
        "other": longest(g for g in gaps if g[0] >= begin and g not in flip + follow),
        "quiet": longest(g for g in gaps if g[1] <= begin),
        "still": max(stills, default=(0, 0))[0],
        "step": max(stills, default=(0, 0))[1],
        "updates": len(at),
    }


# SE-3248, SE-3255: what the leg settings changes besides the blocks' own settings.
CONTENTS = (
    "items0@",
    "lcd@",
    "screen0@",
    "m_isRecharging@",
    "m_isPowerSwitchOn@grid",
    "m_dampenersEnabled@grid",
    "m_handBrakeSync@grid",
)


class Rig:
    def __init__(self, bench, keep: str):
        self.bench, self.keep = bench, keep
        self.legs: list[dict] = []
        # A's removals and new grids from before its probe file was emptied
        self.emptied: list[dict] = []
        self.killed: list[float] = []  # when the test killed the Gateway, Unix ms
        self.step = 0
        self.clients = [A, B]
        self.logged_off: set[int] = set()
        self.dead: set[int] = set()  # the probe answers only with a body
        self.begun = time.time()
        self.hurts = 0

    # -- helpers ------------------------------------------------------

    def node(self, name: str, path: str, method: str = "GET"):
        cluster = self.bench.cluster
        if any(n.node_id == name for n in cluster.config.nodes):
            return cluster.node(name, path, method)
        # Started by node control: only the registry knows it.
        return cluster._request(
            method,
            f"/cluster{path}",
            cluster.node_endpoint(name),
            token=cluster.config.admin_token(),
        )

    def owner(self, grid: int) -> str:
        return unit_owner(self.bench, grid)

    def session(self, client: int) -> str | None:
        return node_at(
            self.bench, (_session_of(self.bench, client) or {}).get("backend")
        )

    def body(self, client: int) -> dict:
        rows = (_try(self.bench.cluster.get, "/registry/character-units") or {}).get(
            "rows"
        ) or {}
        return rows.get(str(client)) or {}

    def pin(self, grid: int, node: str) -> None:
        """Moves the grid's unit; it stays pinned, so placement moves nothing on its own."""
        self.bench.cluster.post(f"/registry/units/pin?unit={grid}&node={node}")
        wait_until(lambda: self.owner(grid) == node, 60, f"{grid} moves to {node}")

    def spawn(self, name: str, at: tuple, **flags) -> dict:
        query = "".join(f"&{k}={str(v).lower()}" for k, v in flags.items())
        made = self.node(
            N1,
            f"/keep-view-spawn?x={at[0]}&y={at[1]}&z={at[2]}&name={name}{query}",
            "POST",
        )
        time.sleep(2)
        made |= self.node(N1, f"/keep-view-link?grid={made['grid']}", "POST")
        wait_until(lambda: self.owner(made["grid"]), 30, f"{name} is a unit")
        self.pin(made["grid"], N1)
        return made

    def stand(self, client: int, grid: int, x: float = 1, z: float = 2.5) -> None:
        """Puts the client's body on the grid's floor; the body's node has the grid."""
        api = self.bench.apis[client]
        if (_character(api) or {}).get("state") == "sitting":
            api.character_use()
            time.sleep(2)

        def put() -> bool:
            # The row follows the body with the node's next report, some 2 s after a switch.
            # Until then the old node still has the body for some frames: a position set there is lost with it.
            row = self.body(client)
            if row.get("Node") != self.session(client):
                return False
            path = f"/test-position?entity={row['Character']}&relativeTo={grid}&x={x}&y=1.4&z={z}"
            try:
                self.node(row["Node"], path, "POST")
            except Exception as error:  # noqa: BLE001
                if "Unknown entity" not in str(error):
                    raise
                return False
            return True

        came_from = self.session(client)
        wait_until(put, 10, f"the body of {client} is on the node of its row")
        time.sleep(3)
        if self.session(client) != came_from:
            # The grid was a ghost where the body was put, and the body may have slipped off before it got to the owner.
            wait_until(put, 10, f"the body of {client} is on the node of its row")
            time.sleep(1)
        # A body that left a tumbling piece is tilted, and without gravity it stays so: it looks past the seat.
        body = _character(api) or {}
        if body.get("up", (0, 1, 0))[1] < 0.97:
            if not body.get("jetpack"):
                api.set_input_state(keys=["X"], mode="enqueue")
                time.sleep(2)
            _level(api)
            wait_until(put, 10, f"the body of {client} is on the node of its row")
            time.sleep(1)
        for _ in range(3):
            if not (_character(api) or {}).get("jetpack"):
                break
            api.set_input_state(keys=["X"], mode="enqueue")
            time.sleep(2)
        if not _poll(lambda: self.body(client).get("Carrier") == grid, 30):
            seen = _try(_character, api) or {}
            seen = {key: seen.get(key) for key in ("state", "position", "jetpack")}
            if (
                seen["state"] == "sitting"
            ):  # the key press to leave the seat did nothing
                api.character_use()
                time.sleep(2)
                seen["after another press"] = (_try(_character, api) or {}).get("state")
            raise AssertionError(
                f"{client} doesn't stand on {grid} after 30 s: it is {json.dumps(seen)}, its row {json.dumps(self.body(client))[:400]},"
                f" the grid at {json.dumps(_try(self.node, self.owner(grid), f'/lifecycle-test-state?ids={grid}'))[:300]}"
            )

    def follow(self, client: int, node: str) -> None:
        wait_until(lambda: self.session(client) == node, 30, f"{client} is on {node}")

    def level(self) -> None:
        """Every check of the steering rolls the ship a bit, and the ship's gravity reaches the station. Past some 70
        degrees it pulls who stands there off."""
        ship = self.ship["grid"]
        turned = self.node(self.owner(ship), f"/keep-view-level?grid={ship}", "POST")
        print(f"LEVEL {json.dumps(turned)}", flush=True)

    def steers(self, client: int) -> bool:
        """The input reaches what the client controls: the ship it sits in rolls, or its body takes it."""
        api = self.bench.apis[client]
        if (_character(api) or {}).get("state") == "sitting":
            ship = self.ship["grid"]
            api.set_input_state(keys=["Q"], mode="override")
            try:
                return bool(
                    _poll(
                        lambda: self.node(
                            self.owner(ship), f"/keep-view-state?grid={ship}"
                        )["spin"]
                        > 0.01,
                        4,
                        interval=0.2,
                    )
                )
            finally:
                api.clear_input_state()
        rows = (
            _try(self.bench.cluster.node, self.session(client), "/characters") or {}
        ).get("characters") or []
        return any(
            r.get("controllingSteamId") == client
            and "gate=applied" in str(r.get("clientGate"))
            for r in rows
        )

    def change(self, grid: int, grow: bool = False) -> None:
        self.step += 1
        self.node(
            self.owner(grid),
            f"/keep-view-change?grid={grid}&step={self.step}&grow={str(grow).lower()}",
            "POST",
        )

    # -- the scene ----------------------------------------------------

    def build(self) -> None:
        bench = self.bench
        x, y, z = _character(bench.apis[A])["position"]
        y += 400
        self.ship = self.spawn(
            "ship",
            (x, y, z),
            gravity=True,
            docked=True,
            rotors=os.environ.get("CLUSTER_TEST_KEEP_ROTORS", "0"),
            extra=os.environ.get("CLUSTER_TEST_KEEP_SHIP_EXTRA", "0"),
        )
        self.ship["at"] = (x, y, z)
        # The slabs of a big ship reach where the others stand.
        if os.environ.get("CLUSTER_TEST_KEEP_SHIP_EXTRA", "0") != "0":
            y += 60
        self.station = self.spawn(
            "station",
            (x + 40, y - 30, z),
            static=True,
            extra=os.environ.get("CLUSTER_TEST_KEEP_EXTRA", "0"),
            stacks=os.environ.get("CLUSTER_TEST_KEEP_STACKS") == "1",
        )
        self.rest = self.spawn("rest", (x - 45, y - 20, z))
        self.drift = self.spawn("drift", (x, y + 60, z + 40))
        self.watched = {
            self.ship["grid"]: "ship",
            self.ship["docked"]: "docked",
            self.ship["top"]: "top",
            self.station["grid"]: "station",
            self.station["top"]: "station-top",
            self.rest["grid"]: "rest",
            self.rest["top"]: "rest-top",
            self.drift["grid"]: "drift",
            self.drift["top"]: "drift-top",
        }
        bench.record(
            "scene",
            {
                "ship": self.ship,
                "station": self.station,
                "rest": self.rest,
                "drift": self.drift,
            },
        )
        self.stand(B, self.rest["grid"], z=0.5)
        self.pin(self.rest["grid"], N2)
        self.follow(B, N2)
        self.stand(A, self.ship["grid"])
        for number, client in enumerate(self.clients[2:]):
            self.stand(client, self.ship["grid"], x=-1 - number, z=1)
        self.node(N1, f"/shadow-test-push?grids={self.drift['grid']}&mps=1", "POST")
        for made in (self.ship, self.station):
            self.node(N1, f"/keep-view-sound?grid={made['grid']}&play=true", "POST")
        self.loose_rows: list[list] = []
        self.stale: list[int] = []  # blocks whose object at A belongs to a closed copy
        self.pieces: set[int] = set()  # what broke off the stations of loading()
        self.loose: dict[int, dict] = {}  # what strays() found of components
        self.probes = {
            client: Probe(bench.clients[client].data / "keep-view-probe.jsonl")
            for client in self.clients
        }
        for client, probe in self.probes.items():
            wait_until(
                lambda: set(self.watched) <= set(probe.grids()),
                240,
                f"{client} sees the scene",
            )
        time.sleep(5)

    # -- a leg --------------------------------------------------------

    def selftest(self) -> None:
        """Every section of the node's self-test, one by one, on both nodes."""
        for name in (N1, N2):
            sections = self.node(name, "/self-test?section=keep-view")["sections"]
            failed = {}
            for section in sections:
                try:
                    result = self.node(name, f"/self-test?section={section}")
                    if result.get("ok") is not True:
                        failed[section] = json.dumps(result)[:400]
                except Exception as fault:  # noqa: BLE001 - the others still run
                    failed[section] = str(fault)[:400]
            self.bench.check(
                f"selftest: {name} passes all {len(sections)} sections",
                bool(sections) and not failed,
                json.dumps(failed)[:900],
            )

    def leg(self, name: str, grid: int, target: str, during=None, move=None) -> dict:
        travelers = (
            self.clients
            if move
            else [c for c in self.clients if self.body(c).get("Carrier") == grid]
        )
        connected = {
            c: (_session_of(self.bench, c) or {}).get("connectedAt")
            for c in self.clients
        }
        begin = time.time() * 1000
        time.sleep(1)
        if move:
            move()
        else:
            self.pin(grid, target)
        if during:
            during()
        if not move:
            for client in travelers:
                self.follow(client, target)
        time.sleep(12)  # longer than flip.keepViewSeconds: what is given up goes late
        end = time.time() * 1000
        time.sleep(0.5)
        leg = {"leg": name, "to": target, "travelers": len(travelers), "clients": {}}
        for client, probe in self.probes.items():
            row = probe.leg(begin, end, self.watched)
            row["reconnected"] = (_session_of(self.bench, client) or {}).get(
                "connectedAt"
            ) != connected[client]
            row["travels"] = client in travelers
            # The gyros of a ship of thousands of blocks don't turn it in that time.
            row["steers"] = (
                client not in travelers
                or name.startswith(("outdated", "built_late"))
                or bool(_poll(lambda: self.steers(client), 15))
            )
            row["differs"] = self.differs(client)
            there = probe.grids()
            row["missing"] = [n for g, n in self.watched.items() if g not in there]
            leg["clients"]["ABCD"[self.clients.index(client)]] = row
        follow = [
            line
            for line in (self.bench.run_root / "gateway.log")
            .read_text(errors="replace")
            .splitlines()
            if "character_follow client=" in line
        ]
        leg["follow"] = (
            [
                re.sub(r".*(character_follow )", r"\1", line)[:330]
                for line in follow[-len(travelers) :]
            ]
            if travelers
            else []
        )
        self.legs.append(leg)
        print("LEG " + json.dumps(leg), flush=True)
        return leg

    def differs(self, client: int) -> dict:
        """Per grid the blocks the client shows neither as the grid's node has them nor as its own node does: a ghost
        shows new names only once it is built again, with the key off as well. The paint of a ghost and the names and
        custom data in it don't count, as the client may have newer ones than its node and still not the owner's.
        """
        probe = self.probes[client]
        result: dict = {}
        for made, name in (
            (self.ship, "ship"),
            (self.station, "station"),
            (self.rest, "rest"),
            (self.drift, "drift"),
        ):
            grid = made["grid"]

            def compare() -> bool:
                here = self.node(self.owner(grid), f"/keep-view-state?grid={grid}")
                # A grid that is gone shows nothing, whatever its last state was.
                theirs = probe.state(grid) if grid in probe.grids() else {}
                ours = here.get("blocks") or {}
                near = (
                    self.node(
                        self.session(client), f"/keep-view-state?grid={grid}"
                    ).get("blocks")
                    or {}
                )
                ghost = self.owner(grid) != self.session(client)

                def shown(block: str | None) -> list[str] | None:
                    parts = block.split("|") if block else None
                    # The scripts of SCRIPT count their runs in the text, some 20 a second.
                    if parts and parts[-1].startswith("2000 "):
                        parts[-1] = parts[-1].rsplit(" ", 1)[0]
                    return parts[:2] + parts[3:5] if parts and ghost else parts

                result[name] = {
                    at: [ours.get(at), theirs.get(at)]
                    for at in set(ours) | set(theirs)
                    if shown(theirs.get(at))
                    not in (shown(ours.get(at)), shown(near.get(at)))
                }
                return not result[name]

            _poll(compare, 6 if len(probe.state(grid)) < 400 else 15, interval=0.5)
        return {k: dict(list(v.items())[:4]) for k, v in result.items() if v}

    # -- cases --------------------------------------------------------

    def sit(self) -> None:
        ship, node = self.ship["grid"], self.session(A)
        # The leg before may have taken A elsewhere (docks, texts): a body gets aboard only on its own node.
        if self.owner(ship) != node:
            self.pin(ship, node)
        self.level()
        self.stand(A, ship, x=0, z=0)
        _enter_nearest_cockpit(self.bench, self.bench.apis[A])

    def there_and_back(self, name: str, grid: int, times: int = 1) -> None:
        for _ in range(times):
            for _ in range(2):
                self.leg(name, grid, N2 if self.owner(grid) == N1 else N1)

    def seated(self) -> None:
        self.sit()
        self.there_and_back("seated", self.ship["grid"])

    def outdated(self) -> None:
        """SE-3074: A changes the node with a big ship (CLUSTER_TEST_KEEP_SHIP_EXTRA) there and back, `same` with nothing
        changed since the other node built its ghost, `storage` after a plugin stored another value on the grid, `fuel`
        with other fuel in its hydrogen engine. CLUSTER_TEST_KEEP_OUTDATED names some of them.
        Prints per change the Gateway's steps, how many blocks the target built again and how long its start took.
        """
        self.sit()
        ship, bench = self.ship["grid"], self.bench
        rounds = int(os.environ.get("CLUSTER_TEST_KEEP_ROUNDS") or 2)
        kinds = os.environ.get("CLUSTER_TEST_KEEP_OUTDATED") or "same,storage,fuel"
        storage, engine = (
            f"/keep-view-storage?grid={ship}",
            f"/keep-view-fuel?grid={ship}",
        )
        # A node saves values of a key that is claimed there, as each node does for its plugins.
        self.node(self.owner(ship), f"{storage}&key={PLUGIN_KEY}")
        self.node(N2, f"/keep-view-storage?grid={self.rest['grid']}&key={PLUGIN_KEY}")
        started = rf"unit {ship} simulated here from its shadow"
        stopped = rf"unit {ship} stopped at T for"
        waits: list[int] = []
        for number, how, target in [
            (number, how, target)
            for how in kinds.split(",")
            for number in range(rounds)
            for target in (N2, N1)
        ]:
            value, fuel = f"{number}{target}", 100_000 - 5_000 * number
            if how == "storage":
                path = f"{storage}&key={PLUGIN_KEY}&value={value}"
                self.node(self.owner(ship), path, "POST")
            if how == "fuel":
                fuel -= 2_000 * (target == N1)
                self.node(self.owner(ship), f"{engine}&fuel={fuel}", "POST")
            time.sleep(3)
            source = self.owner(ship)
            line = self.leg(f"outdated {how}", ship, target)["follow"][-1]
            steps = {k: int(v) for k, v in re.findall(r"(\w+)=(-?\d+)", line)}
            start = _lines(bench, target, started)[-1]
            blocks, ms = re.search(
                r"built again with (\d+) blocks.* \+ (\d+) ms", start
            ).groups()
            # The follow begins when the source stops the ship.
            stop = _lines(bench, source, stopped)[-1]
            stop_at, start_at = (
                datetime.strptime(x[:23], "%Y-%m-%d %H:%M:%S.%f") for x in (stop, start)
            )
            ran = start_at - stop_at
            waits.append(round(steps["startedMs"] - ran.total_seconds() * 1000))
            why = _lines(bench, target, f"unit {ship}: grid .* is built again")
            row = {
                "how": how,
                "to": target,
                "totalMs": steps["totalMs"],
                "startMs": steps["startedMs"],
                "reportMs": waits[-1],
                "afterStartMs": steps["totalMs"] - max(0, steps["startedMs"]),
                "releaseMs": steps["releasedMs"] - max(0, steps["startedMs"]),
                "adoptMs": steps["switchedMs"] - steps["detachedMs"],
                "viewBytes": steps.get("viewBytes", 0),
                "rebuilt": int(blocks),
                "why": (
                    why[-1].split("shadow: ")[-1].strip()[:70]
                    if int(blocks) and why
                    else ""
                ),
                "frameMs": int(ms),
            }
            print("OUTDATED " + json.dumps(row), flush=True)
            bench.check(
                f"outdated: the big ship starts on {target} on its shadow's grid ({how})",
                row["rebuilt"] < 1000,
                json.dumps(row),
            )
            if how == "storage":
                there = self.node(target, storage)["storage"]
                bench.check(
                    f"outdated: {target} has the value stored on the ship",
                    there.get(PLUGIN_KEY) == value,
                    json.dumps(there)[:300],
                )
            if how == "fuel":
                there = self.node(target, engine)["fuel"]
                bench.check(
                    f"outdated: the engine on {target} has its fuel, which creative mode refills",
                    len(there) == 1 and there[0] >= fuel - 1_500,
                    json.dumps(there),
                )
        # With a heartbeat a second the longest of ten waits is near 1,000 ms. What is left is the way to the Gateway and
        # a heartbeat under way. Below 0: the source's request to follow took longer than the start.
        bench.check(
            "outdated: the Gateway hears of a start at once",
            max(waits) < 500,
            f"ms after the ship ran on the target: {waits}",
        )

    def outdate(self, ship: int, target: str) -> None:
        """Until the ship has changed its node its shadow there is outdated again and again."""
        path = f"/first-build-outdate?grid={ship}&unit={ship}"
        end = time.time() + 60
        while time.time() < end and self.owner(ship) != target:
            _try(self.node, target, path, "POST")  # refused while there is no shadow
            time.sleep(0.01)

    def built_late(self) -> None:
        """SE-3416: the client's adoption waits for a ship that is built again after its stop, and follows its start at once,
        before the seat's first update has taken the pilot. CLUSTER_TEST_KEEP_LATE names where B is: `alone` on node-2,
        `standing` on the ship, `subgrid` in the seat there; with `held` the seats never count as taken. With `long` B stands
        on a ship that counts as started only after 12 s, longer than a call of the Gateway may take otherwise (SE-3431).
        """
        self.sit()
        ship, bench = self.ship["grid"], self.bench
        kinds = os.environ.get("CLUSTER_TEST_KEEP_LATE")
        config = {**CONFIG, "npc.sweepSeconds": "0"}
        for pair in filter(
            None, os.environ.get("CLUSTER_TEST_KEEP_CONFIG", "").split(",")
        ):
            config.update([pair.split("=")])
        # The stop doesn't wait for a build ahead of it.
        bench.cluster.handover_config(config | {"flip.readyWaitSeconds": "0"})
        for kind in (kinds or "alone,standing,long,subgrid,held").split(","):
            if (
                kind == "standing"
                or kind == "long"
                and "standing" not in (kinds or "standing")
            ):
                self.leg("built_late-fetch", ship, N2)
                self.stand(B, ship, x=-1, z=2.5)
                self.leg("built_late-return", ship, N1)
            if kind == "subgrid":
                self.both_seated()
            hold = {"held": 2000, "long": 12000}.get(kind, 0)
            for node in (N1, N2):
                self.node(node, f"/unit-fault?holdSeats={hold}", "POST")
            rounds = int(os.environ.get("CLUSTER_TEST_KEEP_ROUNDS") or 3)
            built = [
                self.late(f"built_late {kind}, to {target}", ship, target, kind)
                for target in (N2, N1) * (1 if hold else rounds)
            ]
            # The stop can come between a build ahead of it and the next mark: that move keeps its grids.
            bench.check(
                f"built_late {kind}: at least half of the moves built the ship again after the stop",
                2 * sum(blocks >= 500 for blocks in built) >= len(built),
                str(built),
            )
        for node in (N1, N2):
            self.node(node, "/unit-fault?holdSeats=0", "POST")
        bench.cluster.handover_config(config)

    def late(self, name: str, ship: int, target: str, kind: str) -> int:
        """How many blocks were built again."""
        bench = self.bench
        gave_up = "has not taken its pilot in"
        known = len(_lines(bench, target, gave_up))
        outdating = threading.Thread(target=self.outdate, args=(ship, target))
        outdating.start()
        leg = self.leg(name, ship, target)
        outdating.join()
        start = _lines(bench, target, rf"unit {ship} simulated here from its shadow")[
            -1
        ]
        blocks = int(re.search(r"built again with (\d+) blocks", start)[1])
        aboard = 2 if kind in ("standing", "long", "subgrid") else 1
        bench.check(
            f"{name}: the sessions follow the ship",
            leg["travelers"] >= aboard
            and all("outcome=switched" in line for line in leg["follow"])
            and not any(row["reconnected"] for row in leg["clients"].values()),
            str(leg["follow"])[:600],
        )
        lost = _lines(bench, target, rf"no longer in the ship {ship} ")
        bench.check(f"{name}: A is adopted in its seat", not lost, str(lost)[:400])
        warned = _lines(bench, target, gave_up)[known:]
        bench.check(
            f"{name}: the node waits for a seat only for a time",
            bool(warned) == (kind in ("held", "long")),
            str(warned)[:400],
        )
        return blocks

    def sender(self) -> None:
        """As seated, while the nodes send what they queued only every 60 ms: the removals a node queues last still reach
        the client before it leaves."""
        self.sit()
        for node in (N1, N2):
            self.node(node, "/keep-view-sender?ms=60", "POST")
        try:
            rounds = int(os.environ.get("CLUSTER_TEST_KEEP_SENDER", 2))
            self.there_and_back("sender", self.ship["grid"], rounds)
        finally:
            for node in (N1, N2):
                self.node(node, "/keep-view-sender?ms=0", "POST")

    def toggle(self) -> None:
        """The key switched off and on again while the cluster runs, as an operator would. Switched off, the grids come
        again at each change, and nothing may be lost. Switched on, what was registered meanwhile comes once more.
        """
        ship = self.ship["grid"]
        self.sit()
        self.there_and_back("toggle", ship)
        for key, name, times in (("false", "off", 2), ("true", "on again", 3)):
            config = self.bench.cluster.handover_config({"flip.keepView": key})
            self.bench.record(f"toggle-{key}", config)
            self.there_and_back(f"{RELOADS}{name}", ship, times)
        self.there_and_back("toggle on", ship)

    def standing(self) -> None:
        self.stand(A, self.ship["grid"])
        self.there_and_back("standing", self.ship["grid"])

    def on_station(self) -> None:
        self.stand(A, self.station["grid"])
        self.there_and_back("station", self.station["grid"])

    def aboard(self) -> None:
        # B comes over: the ship has to be on its node.
        if self.owner(self.ship["grid"]) != N2:
            self.sit()
            self.leg("aboard-fetch", self.ship["grid"], N2)
        self.stand(B, self.ship["grid"], x=-1, z=2.5)
        self.there_and_back("aboard", self.ship["grid"])
        self.stand(B, self.rest["grid"], z=0.5)
        self.leg("aboard-return", self.ship["grid"], N1)

    def slow(self) -> None:
        self.sit()
        ship = self.ship["grid"]
        for seconds in (6.5, 12):
            source, target = (N1, N2) if self.owner(ship) == N1 else (N2, N1)
            self.node(target, "/debug/hold-adopt?on=true", "POST")

            def release() -> None:
                time.sleep(seconds)
                self.node(target, "/debug/hold-adopt?on=false", "POST")

            self.leg("slow", ship, target, release)
            status = self.node(source, "/control-liveness")
            self.bench.check(
                f"slow: {source} leaves a client whose switch is running alone",
                not status["alarms"],
                json.dumps(status)[:300],
            )

    def held(self, name: str, seconds: float, midway=None) -> dict:
        """The ship flies forward under the player's key and changes its node, and the target isn't ready for the player
        for so long. Samples the ship on its node and on the player's screen until the player steers again.
        """
        bench, api, ship = self.bench, self.bench.apis[A], self.ship["grid"]
        self.sit()
        source = self.owner(ship)
        target = N2 if source == N1 else N1
        begun = (_session_of(bench, A) or {}).get("connectedAt")
        self.node(target, "/debug/hold-adopt?on=true", "POST")
        api.set_input_state(keys=["W"], mode="override")
        time.sleep(4)
        start, rows, arrived, steers = time.time(), [], None, False
        bench.cluster.post(f"/registry/units/pin?unit={ship}&node={target}")
        held = True
        try:
            while time.time() - start < seconds + 150:
                now = round(time.time() - start, 1)
                if midway and now > 4:
                    midway()
                    midway = None
                    now = round(time.time() - start, 1)
                if held and now >= seconds:
                    self.node(target, "/debug/hold-adopt?on=false", "POST")
                    held = False
                owner = _try(self.owner, ship)
                there = _try(self.node, owner, f"/keep-view-state?grid={ship}") or {}
                session = _try(_session_of, bench, A) or {}
                row = {
                    "t": now,
                    "owner": owner,
                    "speed": round(there.get("speed") or -1, 1),
                    "session": _try(self.session, A),
                    "again": session.get("connectedAt") not in (None, begun),
                    "seen": (_try(_character, api) or {}).get("position"),
                }
                rows.append(row)
                if row["session"] == target and not held:
                    # On its screen the player keeps the key down all the time.
                    if arrived is None:
                        arrived = now
                        api.clear_input_state()
                    if steers := _try(self.steers, A) is True:
                        break
                time.sleep(0.4)
        finally:
            _try(api.clear_input_state)
            if held:
                _try(self.node, target, "/debug/hold-adopt?on=false", "POST")
        sent = (_try(self.node, source, "/character-units") or {}).get("sent")
        result = {
            "leg": name,
            "steersAgain": round(time.time() - start, 1) if steers else None,
            "session": arrived,
            "reconnected": rows[-1]["again"],
            "sent": sent,
            "alarms": (_try(self.node, source, "/control-liveness") or {}).get(
                "alarms"
            ),
            "rows": rows[:: max(1, len(rows) // 40)],
        }
        bench.record(name, result)
        print("HELD " + json.dumps(result), flush=True)
        bench.check(
            f"{name}: the player steers again and the source holds no mark",
            steers and not sent,
            json.dumps(result)[:300],
        )
        return result

    def coast(self) -> None:
        result = self.held("coast", 12)
        self.bench.check("coast: no reconnect", not result["reconnected"])

    def giveup(self) -> None:
        self.held("giveup", 45)

    def gateway(self) -> None:
        def restart() -> None:
            self.killed.append(time.time() * 1000)
            _kill_gateway(self.bench)
            # It starts paused; the cluster's own start resumes it.
            self.bench.cluster.post("/resume")

        result = self.held("gateway", 20, restart)
        self.bench.check("gateway: the player joins again", result["reconnected"])

    def pace(self) -> None:
        self.sit()
        grids = [m["grid"] for m in (self.ship, self.station, self.rest, self.drift)]
        for _ in range(2):
            stop = threading.Event()

            def work() -> None:
                while not stop.wait(0.15):
                    for grid in grids:
                        _try(self.change, grid)

            thread = threading.Thread(target=work, daemon=True)
            thread.start()

            def during() -> None:
                time.sleep(4)
                stop.set()
                thread.join(20)

            ship = self.ship["grid"]
            self.leg("pace", ship, N2 if self.owner(ship) == N1 else N1, during)

    def repairs(self) -> None:
        ship, station = self.ship["grid"], self.station["grid"]
        # An armor block and a gyroscope each.
        hurt, gone = ("-3,-1,-3", "-1,-1,-3"), ("-2,-1,-3", "1,-1,-3")

        def wound(what: str) -> None:
            self.node(
                self.owner(station),
                f"/keep-view-wound?grid={station}&what={what}",
                "POST",
            )

        def blocks(node: str) -> dict:
            return (
                self.node(node, f"/keep-view-state?grid={station}").get("blocks") or {}
            )

        self.sit()
        for grid in (station, ship):
            if self.owner(grid) != N1:
                self.leg("repairs-fetch", grid, N1)
        # Node-2 has the station once, so its copy has both.
        wound("build")
        self.pin(station, N2)
        time.sleep(3)
        self.pin(station, N1)
        wait_until(
            lambda: {*hurt, *gone} <= set(blocks(N2)), 60, "node-2 shows the blocks"
        )
        # What makes the copy older than what A has.
        self.change(station)
        last: list = []

        def older() -> bool:
            last[:] = [blocks(N1) != blocks(N2), self.differs(A).get("station")]
            return last[0] and not last[1]

        self.bench.check(
            "repairs: A has the change and node-2 doesn't",
            bool(_poll(older, 30)),
            json.dumps(last),
        )
        self.leg("repairs-there", ship, N2)
        wound("hit")

        def seen() -> bool:
            state = self.probes[A].state(station)
            return not any(at in state for at in gone) and not any(
                "|1.00|" in state.get(at, "|1.00|") for at in hurt
            )

        self.bench.check(
            "repairs: A sees the damage on node-2",
            bool(_poll(seen, 20)),
            json.dumps(
                {at: self.probes[A].state(station).get(at) for at in hurt + gone}
            ),
        )
        wound("repair")
        time.sleep(3)
        self.leg("repairs-back", ship, N1)
        ours, theirs = blocks(N1), self.probes[A].state(station)
        self.bench.check(
            "repairs: A sees the blocks whole again",
            all(ours.get(at) and ours.get(at) == theirs.get(at) for at in hurt + gone)
            and all("|1.00|" in ours[at] for at in hurt + gone),
            json.dumps({at: [ours.get(at), theirs.get(at)] for at in hurt + gone}),
        )

    def shown(
        self, client: int, tag: str = "", grid: int = 0, what: str = "texts"
    ) -> dict:
        """The station's texts as the client has them; with a tag it then adds that to each, as its player would."""
        probe, asked = self.probes[client], time.time() * 1000 - 5
        ask = Path(f"{probe.path}.{what}")
        draft = Path(f"{ask}.new")
        draft.write_text(f"{grid or self.station['grid']} {tag}".strip())
        draft.rename(ask)

        def answer() -> dict | None:
            rows = [r for r in probe.events() if r["e"] == what and r["t"] >= asked]
            return rows[-1]["texts"] if rows else None

        return wait_until(answer, 15, f"{client} lists the texts") or answer()

    def stored(self) -> dict:
        grid = self.station["grid"]
        return self.node(self.owner(grid), f"/keep-view-texts?grid={grid}")

    def old_texts(self, client: int, seconds: float = 6) -> dict:
        """The texts the client has otherwise than the station's node, after some time."""
        result: dict = {}

        def same() -> bool:
            ours, theirs = self.stored(), self.shown(client)
            result.clear()
            result.update(
                {k: [ours[k], theirs.get(k)] for k in ours if ours[k] != theirs.get(k)}
            )
            return not result

        _poll(same, seconds, interval=0.5)
        return dict(result)

    def edit(self, client: int, tag: str) -> None:
        """The player adds to every text on its screen. Whatever another one added has to stay."""
        before = self.stored()
        if client == A:
            self.stand(A, self.station["grid"])
        self.shown(client, tag)
        time.sleep(3)
        after = self.stored()
        untaken = [
            k
            for k in after
            # The group has each block of the station in the end.
            if (
                after[k] == before[k] and len(before[k].split()) < 10
                if k == "group"
                else not after[k].endswith(tag)
            )
        ]
        self.bench.check(f"texts: the edit {tag} arrives", not untaken, str(untaken))
        lost = {
            k: [before[k], after[k]]
            for k in after
            if (
                not set(before[k].split()) <= set(after[k].split())
                if k == "group"
                else before[k] not in after[k]
            )
        }
        self.report(f"the edit {tag} overwrites nothing", lost, len(after))

    def report(self, label: str, bad: dict, count: int) -> None:
        print(f"TEXTS {label}: {len(bad)} of {count} bad", flush=True)
        self.bench.check(
            f"texts: {label}",
            not bad,
            f"{len(bad)} of {count}: {json.dumps(dict(list(bad.items())[:12]))}",
        )

    def texts(self) -> None:
        """Two players on two nodes edit the same texts. Who edits an old one overwrites the other's work (SE-3107)."""
        ship, station = self.ship["grid"], self.station["grid"]
        # B's body can only be put on a grid of its own node.
        self.pin(station, N2)
        self.level()
        self.stand(B, station, x=-1)
        for grid in (station, ship):
            self.pin(grid, N1)
        self.follow(B, N1)
        self.sit()
        for what in ("build", "write"):
            self.node(N1, f"/keep-view-texts?grid={station}&what={what}", "POST")
            time.sleep(5)  # the clients have the blocks before they get a text
        count = len(self.stored())
        self.report("A starts with the station's", self.old_texts(A, 20), count)

        self.leg("texts-there", ship, N2)
        self.node(N1, f"/keep-view-texts?grid={station}&what=late", "POST")
        time.sleep(5)
        self.edit(B, "|b1")
        self.leg("texts-back", ship, N1)
        count = len(self.stored())
        self.report("back on the station's node", self.old_texts(A), count)
        self.edit(A, "|a1")
        self.report("B has the edit |a1", self.old_texts(B), count)

        # The station comes to the node where A has watched its copy.
        self.sit()
        self.leg("texts-there", ship, N2)
        self.edit(B, "|b2")
        self.leg("texts-station", station, N2)
        self.report("the station came over", self.old_texts(A), count)
        self.edit(A, "|a2")
        self.pin(station, N1)
        self.follow(A, N1)
        self.follow(B, N1)
        self.pin(ship, N1)
        self.sit()

        # B's edit within the second of A's change, on the way there and back.
        rounds = int(os.environ.get("CLUSTER_TEST_KEEP_RACES", 6))
        old: dict = {}
        unsent: list = []
        for i in range(rounds):
            for node in (N2, N1):
                late = i / max(rounds - 1, 1)
                timer = threading.Timer(late, self.shown, (B, f"|r{i}{node[-1]}"))
                timer.start()
                self.pin(ship, node)
                self.follow(A, node)
                timer.join()
            time.sleep(1)
            if any(
                f"|r{i}{node[-1]}" not in text
                for node in (N1, N2)
                for key, text in self.stored().items()
                if key != "group"
            ):
                unsent.append(i)
            if bad := self.old_texts(A):
                old[f"{late:.1f} s"] = [len(bad), next(iter(bad.items()))]
        self.bench.check("texts: all of B's edits arrive", not unsent, str(unsent))
        self.report("B's edit during A's change", old, rounds)
        self.edit(A, "|a3")
        self.pin(station, N2)
        self.follow(B, N2)
        self.stand(B, self.rest["grid"], z=0.5)

    def panels(self) -> None:
        """A text panel on a grid that starts in place: between two node changes a player and a script add to its text, from
        what each of them reads. Its node has the text twice, on the screen and in the block.
        """
        grid = self.rest["grid"]
        self.pin(self.ship["grid"], N1)
        # B's body can only be put on a grid of its own node.
        self.pin(self.station["grid"], self.session(B))
        self.level()
        self.stand(B, self.station["grid"], x=-1)
        for each in (self.station["grid"], grid):
            self.pin(each, N1)
        self.follow(A, N1)
        self.follow(B, N1)
        block = self.node(N1, f"/keep-view-programmable?grid={grid}&count=1", "POST")[
            "blocks"
        ][0]
        status, answer = _post_json(
            self.bench, N1, f"/pb-test-program?block={block}", PANEL_SCRIPT
        )
        self.bench.check(
            "panels: the script compiles", status == 200, str(answer)[:300]
        )
        self.stand(A, grid, x=0, z=0)
        _enter_nearest_cockpit(self.bench, self.bench.apis[A])
        want, wrong = "", []

        def read() -> dict:
            result = {}
            for name, texts in (
                (
                    "node",
                    self.node(self.owner(grid), f"/keep-view-texts?grid={grid}"),
                ),
                ("pilot", self.shown(A, grid=grid)),
                ("bystander", self.shown(B, grid=grid)),
            ):
                for key in ("lcd", "drawn"):
                    result[f"{name} {key}"] = next(
                        (v for k, v in texts.items() if k.startswith(key + "@")), None
                    )
            return result

        def check(when: str) -> None:
            # Late enough that nothing corrects or spoils it any more.
            time.sleep(5)
            # A copy of another node's grid keeps the texts it was built with.
            near = self.session(B) == self.owner(grid)
            off = {
                k: v
                for k, v in read().items()
                if v != want and (near or not k.startswith("bystander"))
            }
            print(f"PANEL {when}: want {want} off {json.dumps(off)}", flush=True)
            if off:
                wrong.append([when, want, off])

        want = read()["node lcd"] or ""
        for i in range(int(os.environ.get("CLUSTER_TEST_KEEP_ROUNDS", 10))):
            # Who comes first finds what the node change left.
            for by in ("player", "script") if i % 2 else ("script", "player"):
                tag = f"|{by[0]}{i}"
                self.node(
                    self.owner(grid),
                    f"/keep-view-panel?grid={grid}&by={by}&tag={quote(tag)}",
                    "POST",
                )
                want += tag
                time.sleep(1)
            check(f"{i} written")
            node = N2 if self.owner(grid) == N1 else N1
            self.pin(grid, node)
            self.follow(A, node)
            check(f"{i} on {node}")
        self.bench.check(
            "panels: every edit is in the text, on the node and on both clients",
            not wrong,
            f"{len(wrong)} times wrong: {json.dumps(wrong[:4])}",
        )

    def many_texts(self) -> None:
        """More new texts than go out in one update: 700 blocks, 1.4 million characters."""
        ship, station = self.ship["grid"], self.station["grid"]
        self.sit()
        for grid in (station, ship):
            self.pin(grid, N1)
        for what in ("wing", "fill"):
            self.node(N1, f"/keep-view-texts?grid={station}&what={what}", "POST")
            time.sleep(10)
        count = len(self.stored())
        self.bench.check("many_texts: the wing is there", count > 1400, str(count))
        self.report("A starts with the wing's", self.old_texts(A, 60), count)
        self.leg("many-there", ship, N2)
        self.node(N1, f"/keep-view-texts?grid={station}&what=fill", "POST")
        time.sleep(3)
        self.pin(ship, N1)
        self.follow(A, N1)
        begin = time.time()
        self.report("700 texts after a change", self.old_texts(A, 60), count)
        print(f"TEXTS right {time.time() - begin:.1f} s after the change", flush=True)
        self.leg("many-there", ship, N2)
        self.node(N1, f"/keep-view-texts?grid={station}&what=fill", "POST")
        self.leg("many-back", ship, N1)

    def integrity_off(self, grid: int, node: str) -> dict:
        ours = self.node(node, f"/keep-view-state?grid={grid}")["blocks"]
        off = {}
        for client in self.clients:
            if self.session(client) != node:
                continue
            theirs = self.probes[client].state(grid)
            for at, block in ours.items():
                if block.split("|")[:2] != (theirs.get(at) or "|").split("|")[:2]:
                    off[f"{client % 10} {at}"] = [block, theirs.get(at)]
        return off

    def beside(self) -> None:
        station = self.station["grid"]
        rounds, wrong = int(os.environ.get("CLUSTER_TEST_KEEP_ROUNDS", 8)), []
        for _ in range(rounds):
            source = self.owner(station)
            node = N2 if source == N1 else N1
            for each in (source, node):
                self.node(each, f"/keep-view-hits?grid={station}&ms=3000", "POST")
            self.pin(station, node)
            time.sleep(15)
            off = {}
            for home in {self.session(client) for client in self.clients}:
                off |= self.integrity_off(station, home)
            wrong.append(off)
            print("BESIDE " + json.dumps(off), flush=True)
        self.bench.check(
            "beside: the blocks' integrity is what the client's node knows",
            not any(wrong),
            f"{sum(map(bool, wrong))} of {rounds} rounds: {json.dumps(wrong)[:600]}",
        )

    def paint(self) -> None:
        self.sit()
        ship = self.ship["grid"]

        def lost(hue: int) -> str:
            path = f"/keep-view-paint?grid={ship}&hue={hue}"
            return self.node(self.owner(ship), path, "POST")["at"]

        state = f"/keep-view-state?grid={ship}"
        owners = self.node(self.owner(ship), state)["owners"]

        def differs(at: str) -> list:
            pair = [
                (look.get(at) or "none").split("|")[:3]
                for look in (
                    self.node(self.owner(ship), state)["blocks"],
                    self.probes[A].state(ship),
                )
            ]
            return pair if pair[0] != pair[1] else []

        for number, when in enumerate(("before", "after", "before", "after")):
            if when == "before":
                # A unit stays 10 s before it moves again, and only a change of the last 5 s counts.
                time.sleep(11)
                at = lost(number + 1)
            node = N1 if self.owner(ship) == N2 else N2
            self.pin(ship, node)
            self.follow(A, node)
            if when == "after":
                at = lost(number + 1)
            _poll(lambda: not differs(at), 25, interval=1)
            self.bench.check(
                f"paint: A gets the paint of just {when} the change to {node}",
                not (off := differs(at)),
                f"{at}: {off}",
            )
        now = self.node(self.owner(ship), state)["owners"]
        self.bench.check(
            "paint: no block of the ship has another owner than before",
            owners and now == owners,
            f"{len(owners)} blocks",
        )

    def last_hits(self) -> None:
        ship = self.ship["grid"]
        rounds, wrong = int(os.environ.get("CLUSTER_TEST_KEEP_ROUNDS", 8)), []
        for number in range(rounds):
            stop = threading.Event()

            def work() -> None:
                while not stop.wait(0.1):
                    # A ship between two nodes takes no change.
                    _try(self.change, ship, grow=True)

            worker = threading.Thread(target=work, daemon=True)
            worker.start()
            time.sleep(2)
            self.pin(ship, N1 if self.owner(ship) == N2 else N2)
            time.sleep(number // 2 % 4 * 0.2)
            stop.set()
            worker.join(30)
            time.sleep(10)
            off = {}
            for home in {self.session(client) for client in self.clients}:
                off |= self.integrity_off(ship, home)
            wrong.append(off)
            print("LAST_HITS " + json.dumps(off), flush=True)
        self.bench.check(
            "last_hits: the blocks' integrity is what the client's node knows",
            not any(wrong),
            f"{sum(map(bool, wrong))} of {rounds} rounds: {json.dumps(wrong)[:600]}",
        )

    def start_hits(self) -> None:
        """SE-3250: the station comes to A's node, and one of its blocks is hit in the frame of the start. A's game takes
        the grid for indestructible until the setting of the ghost is synced, so it ignores the hit. B sees the station as
        a ghost of the node it left."""
        station, clients = self.station["grid"], {"A": A, "B": B}
        rounds = min(int(os.environ.get("CLUSTER_TEST_KEEP_ROUNDS", 5)), 6)
        self.sit()
        if self.session(A) != N1:
            self.leg("start_hits-fetch", self.ship["grid"], N1)
        if self.session(B) != N2:
            self.pin(self.rest["grid"], self.session(B))
            self.stand(B, self.rest["grid"], z=0.5)
            self.pin(self.rest["grid"], N2)
            self.follow(B, N2)
        wrong: dict = {name: {} for name in clients}
        for number in range(rounds):
            at = f"{number - 3},-1,3"
            self.pin(station, N2)
            time.sleep(11)  # a unit stays 10 s before it moves again

            def seen(client: int) -> str:
                return (
                    self.probes[client].state(station).get(at) or "none|none"
                ).split("|")[1]

            def node() -> str:
                state = self.node(N1, f"/keep-view-state?grid={station}")
                return ((state.get("blocks") or {}).get(at) or "none|none").split("|")[
                    1
                ]

            before = {name: seen(client) for name, client in clients.items()}
            self.node(
                N1, f"/keep-view-start-hit?grid={station}&step={number + 1}", "POST"
            )
            self.pin(station, N1)
            start = time.time()
            wait_until(lambda: node() not in ("1.00", "none"), 20, f"{at} is hit")
            row: dict = {"block": at, "before": before, "after s": {}}
            while time.time() < start + 15 and len(row["after s"]) < len(clients):
                for name, client in clients.items():
                    if name not in row["after s"] and seen(client) == node():
                        row["after s"][name] = round(time.time() - start, 1)
                time.sleep(0.1)
            row |= {"node": node()} | {n: seen(c) for n, c in clients.items()}
            print("START_HITS " + json.dumps(row), flush=True)
            for name in clients:
                if row[name] != row["node"]:
                    wrong[name][at] = [row["node"], row[name]]
        for name, seat in (("A", "on the new node"), ("B", "on the node it left")):
            self.bench.check(
                f"start_hits: {name}, {seat}, sees the hit from the station's first frame",
                not wrong[name],
                f"wrong in {len(wrong[name])} of {rounds}: {json.dumps(wrong[name])}",
            )

    def unlike(self, grid: int, client: int, seconds: float) -> dict:
        """The blocks the client shows otherwise than the grid's node, and those whose owner its own node has otherwise.
        Without the switches, inventories and texts, which the leg settings compares.
        """
        off: dict = {}

        def compare() -> bool:
            here = self.node(self.owner(grid), f"/keep-view-state?grid={grid}")
            copy = self.node(self.session(client), f"/keep-view-state?grid={grid}")
            theirs = self.probes[client].state(grid)
            off.clear()
            if "owners" not in here or "owners" not in copy:
                off["grid"] = ["not on the client's node yet"]
                return False
            for at in set(here["blocks"]) | set(theirs):
                pair = [here["blocks"].get(at), theirs.get(at)]
                if len({"|".join((b or "").split("|")[:3]) for b in pair}) > 1:
                    off[at] = pair + [copy["blocks"].get(at)]
            for at, owner in here["owners"].items():
                if (has := copy["owners"].get(at)) != owner:
                    off.setdefault(at, []).append([owner, has])
            return not off

        _poll(compare, seconds, interval=0.5)
        return off

    def growing(self) -> None:
        station = self.station["grid"]
        if self.owner(station) != N1:
            self.pin(station, N1)
        if self.session(B) != N2:  # the leg before left it on the station
            self.pin(self.rest["grid"], self.session(B))
            self.stand(B, self.rest["grid"], z=0.5)
            self.pin(self.rest["grid"], N2)
            self.follow(B, N2)
        check = self.bench.check
        off = self.unlike(station, B, 20)
        check(
            "growing: B is on node-2 and sees node-1's station as it is",
            self.session(B) == N2 and not off,
            json.dumps(off)[:400],
        )

        def grow(what: str, extra: str = "") -> int:
            return self.node(
                N1, f"/keep-view-grow?grid={station}&what={what}{extra}", "POST"
            ).get("there", 0)

        for what in ("frames", "weld", "paint", "swap", "raze"):
            there = grow(what)
            time.sleep(1)
            off = self.unlike(station, B, 5)
            check(
                f"growing: B sees the blocks after '{what}'",
                there == (12 if what == "raze" else 13) and not off,
                f"{there} blocks there, {len(off)} differ: {json.dumps(off)[:500]}",
            )
        # Taken off again while node-2 builds its copy anew, and put back: the snapshot has neither.
        # A client loads the copy at that time and can miss the event. CLUSTER_TEST_KEEP_GROW lists more waits in ms.
        more = os.environ.get("CLUSTER_TEST_KEEP_GROW", "")
        for what, wait in (
            ("frames", 0),
            ("weld", 150),
            ("swap", 400),
            *(("swap", int(wait)) for wait in more.split(",") if wait),
        ):
            self.node(N2, f"/ghost-watch?grid={station}", "DELETE")
            grow(what, f"&served={wait}")
            time.sleep(15)
            off = self.unlike(station, B, 10)
            check(
                f"growing: B sees '{what}' {wait} ms after the copy's snapshot",
                not off,
                f"{len(off)} differ: {json.dumps(off)[:500]}",
            )

    def welding(self) -> None:
        station = self.station["grid"]
        seconds = int(os.environ.get("CLUSTER_TEST_KEEP_WELD_SECONDS", 60))
        rows = {}
        # The last is a paste: 200 blocks as often as the game thread takes them in 5 s, 1,000 at least.
        for name, welds, builds, run in (
            ("idle", 0, 0, seconds),
            ("welds", 50, 0, seconds),
            ("both", 50, 5, seconds),
            ("paste", 1, 200, 5),
        ):
            for node in (N1, N2):
                self.node(node, "/ghost-missiles?reset=true")
            if welds:
                self.node(
                    N1,
                    f"/keep-view-weld-run?grid={station}&seconds={run}&welds={welds}&builds={builds}",
                    "POST",
                )
            time.sleep(run + 15)
            rows[name] = {
                node: {
                    k: v
                    for k, v in self.node(node, "/ghost-missiles")["counters"].items()
                    if k.startswith(("damage", "blocks", "feed"))
                }
                for node in (N1, N2)
            }
            print("WELD " + json.dumps({name: rows[name]}), flush=True)
        self.bench.check(
            "welding: blocks were built, and node-2 got them all",
            all(
                rows[name][N1]["blocksSent"] == rows[name][N2]["blocksBuilt"] >= 1000
                for name in ("both", "paste")
            ),
        )
        off = self.unlike(station, B, 60)
        self.bench.check(
            "welding: B sees the station as it is in the end",
            not off,
            f"{len(off)} differ: {json.dumps(off)[:500]}",
        )

    def streamed(self) -> None:
        """Each block is hit once while a big grid is on its way to the client, then while the client stands still for a
        second. Nobody changes the node."""
        self.sit()
        x, y, z = self.ship["at"]
        node = self.session(A)
        loading, stalled = [], []

        def hits(grid: int, first: int, count: int, gap: float) -> None:
            for step in range(first, first + count):
                self.node(
                    node,
                    f"/keep-view-change?grid={grid}&step={step}&grow=true",
                    "POST",
                )
                time.sleep(gap)

        rounds = 4
        for i in range(rounds):
            grid = self.node(
                node,
                f"/keep-view-spawn?x={x}&y={y + 150 + 60 * i}&z={z}&name=streamed{i}&static=true&extra=6000",
                "POST",
            )["grid"]
            hits(grid, 6, 6, 0.3)
            time.sleep(20)
            loading.append(self.integrity_off(grid, node))
            # From whole blocks again: the repair's own message carries the integrity.
            pids = [self.bench.clients[c].process.pid for c in self.clients]
            for pid in pids:
                os.killpg(os.getpgid(pid), signal.SIGSTOP)
            try:
                hits(grid, 12, 12, 0.08)
            finally:
                for pid in pids:
                    os.killpg(os.getpgid(pid), signal.SIGCONT)
            time.sleep(5)
            stalled.append(self.integrity_off(grid, node))
        # The game does that to any client that falls behind, and the cluster only mends it around a client's arrival.
        print(
            f"STREAMED hit while stalled: {sum(map(bool, stalled))} of {rounds} rounds wrong",
            flush=True,
        )
        self.bench.check(
            "streamed: hit while loading, the blocks' integrity is the node's",
            not any(loading),
            f"{sum(map(bool, loading))} of {rounds} rounds: {json.dumps(loading)}",
        )

    def own_edit(self) -> None:
        station = self.station["grid"]
        self.stand(A, station)
        for what in ("build", "write"):
            node = self.owner(station)
            self.node(node, f"/keep-view-texts?grid={station}&what={what}", "POST")
            time.sleep(5)
        rounds, rows = int(os.environ.get("CLUSTER_TEST_KEEP_RACES", 12)), []
        for i in range(rounds):
            late, tag = i * 0.1, f"|o{i}"
            before = self.shown(A)
            timer = threading.Timer(late, self.shown, (A, tag))
            timer.start()
            source = self.owner(station)
            node = N2 if source == N1 else N1
            # The stop itself takes some 40 ms here: longer, or no edit falls into it.
            fault(self.bench, source, end=2)
            self.pin(station, node)
            self.follow(A, node)
            timer.join()
            time.sleep(5)
            ours, theirs = self.stored(), self.shown(A)
            row = {
                "after": round(late, 1),
                "texts": len(ours),
                "lost": sum(ours[k] == before.get(k) for k in ours),
                "A still shows it": sum(
                    ours[k] == before.get(k) and theirs[k] != before[k] for k in ours
                ),
                "A shows another text": sum(ours[k] != theirs.get(k) for k in ours),
            }
            rows.append(row)
            print("OWN " + json.dumps(row), flush=True)
        self.bench.record("own-edit", rows)

    def repeat(self) -> None:
        self.sit()
        self.there_and_back("repeat", self.ship["grid"], 10)

    def crew(self) -> None:
        """Everybody aboard one ship, which changes its node and does so again some seconds later. Nothing is held back:
        the times are what a switch costs when several clients come together and when they come twice.
        """
        ship = self.ship["grid"]
        self.sit()
        self.leg("crew-fetch", ship, N2)
        self.stand(B, ship, x=-1, z=2.5)
        log = self.bench.run_root / "gateway.log"
        for seconds in (10, 10, 3, 3, 0, 0):
            known = len(log.read_text(errors="replace").splitlines())

            def twice() -> None:
                home = self.owner(ship)
                self.pin(ship, N1 if home == N2 else N2)
                time.sleep(seconds)
                self.pin(ship, home)
                for client in self.clients:
                    self.follow(client, home)

            self.leg(f"crew{seconds}", ship, "there and back", move=twice)
            for line in log.read_text(errors="replace").splitlines()[known:]:
                if "character_follow client=" in line or "orce reconnect" in line:
                    print(f"CREW{seconds} {line[:260]}", flush=True)

    def passes(self) -> None:
        """The ship leaves node-2 again before node-2 was ready for its players: their view goes on to the next node.
        Node-1 doesn't notice by itself that the ship is back, so the drop of the first switch always comes before that:
        it must not close the pilot who came back with the ship.
        """
        ship = self.ship["grid"]
        self.sit()
        if self.owner(ship) != N1:
            self.leg("passes-fetch", ship, N1)
        # On the ship's node first: on another one the ship is a shown copy without a floor.
        self.pin(self.rest["grid"], N1)
        self.follow(B, N1)
        self.stand(B, ship, x=-1, z=2.5)
        log = self.bench.run_root / "gateway.log"
        known = len(log.read_text(errors="replace").splitlines())
        node_log = self.bench.run_root / f"{N1}.log"
        node_known = len(node_log.read_text(errors="replace").splitlines())

        def through() -> None:
            self.node(N2, "/debug/hold-adopt?on=true", "POST")
            self.node(N1, "/debug/hold-sent-check?on=true", "POST")
            try:
                self.pin(ship, N2)
                time.sleep(3)
                self.pin(ship, N1)
                time.sleep(5)
                for client in self.clients:
                    self.follow(client, N1)
            finally:
                self.node(N2, "/debug/hold-adopt?on=false", "POST")
                self.node(N1, "/debug/hold-sent-check?on=false", "POST")

        self.leg("passes", ship, "through node-2", move=through)
        lines = [
            line
            for line in log.read_text(errors="replace").splitlines()[known:]
            if "character_follow client=" in line or "orce reconnect" in line
        ]
        for line in lines:
            print("PASSES " + line[:260], flush=True)
        self.bench.check(
            "passes: node-2 never had the clients",
            sum("outcome=moved-on" in line for line in lines) == len(self.clients),
        )
        kept = [
            line
            for line in node_log.read_text(errors="replace").splitlines()[node_known:]
            if "dropped: body" in line
            and "kept, the unit is simulated here again" in line
        ]
        for line in kept:
            print("PASSES " + line[:260], flush=True)
        self.bench.check(
            "passes: node-1 kept the pilot who came back with the ship", len(kept) == 1
        )

    def region(self) -> None:
        """SE-3074: node-2 and node-3 are in one region and the Gateway is in another one (the two-region rig with
        CLUSTER_MR_REMOTE_SERVING=2). A's view goes straight from node to node; through the Gateway when the target refuses
        it, loses it, or the key is off; and on to node-1 when the ship leaves node-3 before node-3 was ready for A.
        """
        self.sit()
        ship, bench = self.ship["grid"], self.bench
        self.leg("region-fetch", ship, N2)

        def steps(line: str) -> dict:
            return {k: int(v) for k, v in re.findall(r"(\w+)=(-?\d+)", line)}

        def change(how: str, target: str) -> None:
            line = self.leg(f"region {how}", ship, target)["follow"][-1]
            took = steps(line)
            row = {
                "how": how,
                "to": target,
                "direct": "viewDirect=true" in line,
                "viewBytes": took.get("viewBytes"),
                "totalMs": took["totalMs"],
                "releaseMs": took["releasedMs"] - max(0, took["startedMs"]),
                "adoptMs": took["switchedMs"] - took["detachedMs"],
            }
            print("REGION " + json.dumps(row), flush=True)
            bench.check(
                f"region: the view goes {'straight' if how in ('direct', 'lose') else 'through the Gateway'} ({how}, {target})",
                "outcome=switched" in line
                and row["direct"] == (how in ("direct", "lose")),
                line[:400],
            )

        rounds = int(os.environ.get("CLUSTER_TEST_KEEP_ROUNDS") or 2)
        for _ in range(rounds):
            for how in ("direct", "off"):
                key = "true" if how == "direct" else "false"
                bench.cluster.handover_config({"flip.directView": key})
                time.sleep(3)
                for target in (N3, N2):
                    change(how, target)
        bench.cluster.handover_config({"flip.directView": "true"})
        time.sleep(3)
        for how in ("refuse", "lose"):
            self.node(N3, f"/debug/fail-view-hold?how={how}", "POST")
            try:
                change(how, N3)
            finally:
                self.node(N3, "/debug/fail-view-hold", "POST")
            change("direct", N2)

        log = bench.run_root / "gateway.log"
        known = len(log.read_text(errors="replace").splitlines())

        def through() -> None:
            self.node(N3, "/debug/hold-adopt?on=true", "POST")
            try:
                self.pin(ship, N3)
                time.sleep(3)
                self.pin(ship, N1)
                time.sleep(5)
                self.follow(A, N1)
            finally:
                self.node(N3, "/debug/hold-adopt?on=false", "POST")

        self.leg("region-third", ship, "through node-3", move=through)
        lines = [
            line[:400]
            for line in log.read_text(errors="replace").splitlines()[known:]
            if "character_follow client=" in line or "orce reconnect" in line
        ]
        for line in lines:
            print("REGION " + line, flush=True)
        # B may have come aboard, too.
        mine = [line for line in lines if f"client={A} " in line]
        bench.check(
            "region: a view node-3 had goes on to node-1",
            len(mine) == 2
            and "outcome=moved-on" in mine[0]
            and "viewDirect=true" in mine[0]
            and "outcome=switched" in mine[1]
            and not any("orce reconnect" in line for line in lines),
            json.dumps(lines),
        )

    def frames(self) -> None:
        """What a change costs the other players of both nodes: the longest frame of each around it, against the seconds
        before. With a big station in view: CLUSTER_TEST_KEEP_EXTRA=50000. frames_crew: three clients leave together.
        CLUSTER_TEST_KEEP_STACKS=1: the station's containers have ten stacks each. With the size of what goes along for a
        client, how long that took, and how often a client had to load a grid again.
        """
        self.sit()
        self.bench.cluster.handover_config(
            {"hitch.thresholdMs": "5", "hitch.logThresholdMs": "5"}
        )
        time.sleep(5)
        ship, rows = self.ship["grid"], []
        logs = {name: self.bench.run_root / f"{name}.log" for name in (N1, N2)}

        def frames(name: str, start: int) -> list[float]:
            with logs[name].open(errors="replace") as log:
                log.seek(start)
                return [
                    float(ms) for ms in re.findall(r" hitch ms=([\d.]+)", log.read())
                ]

        def stacks(name: str) -> int:
            """How many stacks the node takes the client to have of the station's containers."""
            path = f"/changes-items?grid={self.station['grid']}&client={A}"
            return sum(len(items.split()) for items in self.node(name, path).values())

        def again(name: str) -> int:
            counters = self.node(name, "/keep-view").get("counters") or {}
            return counters.get("loadsAgain", 0)

        for _ in range(int(os.environ.get("CLUSTER_TEST_KEEP_CHANGES", "6"))):
            source = self.owner(ship)
            target = N2 if source == N1 else N1
            # Counted outside the measured time: it takes a long frame.
            had = stacks(source)
            time.sleep(2)
            starts = [{n: log.stat().st_size for n, log in logs.items()}]
            time.sleep(8)
            starts.append({n: log.stat().st_size for n, log in logs.items()})
            hashed = {n: (self.node(n, "/keep-view").get("hashed")) for n in logs}
            loads, begin = {n: again(n) for n in logs}, time.time() * 1000
            for name in logs:
                self.node(name, "/changes-timing")
            self.pin(ship, target)
            for client in self.clients:
                if client != B:
                    self.follow(client, target)
            time.sleep(8)
            row = {"from": source, "clients": len(self.clients) - 1}
            for role, name in (("old", source), ("new", target)):
                both = frames(name, starts[0][name])
                after = frames(name, starts[1][name])
                now = self.node(name, "/keep-view").get("hashed")
                row[role] = {
                    "before": max(both[: len(both) - len(after)], default=0),
                    "change": sorted(after, reverse=True)[:4],
                    "hashed": now
                    and {key: now[key] - hashed[name][key] for key in now},
                    "view": self.node(name, "/changes-timing"),
                    "loads again": again(name) - loads[name],
                }
            with logs[source].open(errors="replace") as log:
                log.seek(starts[1][source])
                lines = log.read()
                row["state bytes, encoded in ms"] = re.findall(
                    r"takes a state of (\d+) bytes along, encoded in (\d+) ms", lines
                )
                row["captured in ms"] = re.findall(
                    r"client-view detach client=.* ms=(\d+)", lines
                )
            shown = self.probes[A].leg(begin, time.time() * 1000, self.watched)
            row["built again at A"] = shown["recreated"]
            row["stacks"] = [had, stacks(target)]
            rows.append(row)
            print("FRAMES " + json.dumps(row), flush=True)
        self.bench.record("frames", rows)

    frames_crew = frames

    def moving(self) -> None:
        self.sit()
        self.changes("moving", int(os.environ.get("CLUSTER_TEST_KEEP_CHANGES", "10")))

    def pistons_plate(self) -> None:
        self.pistons(plate=True)

    def pistons(self, plate: bool = False) -> None:
        """The grid with the pistons is built again at each start, their tops stay. All of it holds together afterwards, A
        flies on and the gear keeps its plate. With it go a station with pistons, and a grid of nothing but one.
        plate: A sits in the plate, which stays at each start while the ship is built again.
        """
        x, y, z = self.ship["at"]
        ship = self.spawn("pistons", (x + 60, y + 30, z), pistons=True)
        grid = ship["grid"]
        station = self.spawn(
            "piston-station", (x + 60, y + 130, z), pistons=True, static=True
        )["grid"]
        rig = self.node(
            N1, f"/rich-test-spawn?kind=pistonrig&x={x + 60}&y={y + 230}&z={z}", "POST"
        )["grids"][0]["grid"]
        self.node(N1, f"/rich-test-act?grid={rig}&action=top", "POST")
        wait_until(lambda: self.owner(rig), 30, "the rig is a unit")
        old, self.ship = self.ship, {**self.ship, "grid": grid}
        self.pin(grid, self.session(A))
        self.stand(A, grid, x=0, z=0)
        _enter_nearest_cockpit(self.bench, self.bench.apis[A])
        time.sleep(5)
        lock = f"/rich-test-act?grid={grid}&action=gear-lock"
        self.node(self.owner(grid), lock, "POST")
        time.sleep(3)
        if plate:
            seat = f"/keep-view-seat?client={A}&block={ship['plateSeat']}"
            self.node(self.owner(grid), seat, "POST")
            time.sleep(3)
        for name in (N1, N2):
            folder = self.bench.run_root / "changes"
            self.node(name, f"/changes-watch?dir={folder}", "POST")
        whose = {"ship": grid, "station": station, "rig": rig}

        def states() -> dict:
            return {
                what: self.node(
                    self.owner(unit),
                    f"/keep-view-pistons?grid={unit}"
                    + (f"&seat={ship['plateSeat']}" if plate and unit == grid else ""),
                )
                for what, unit in whose.items()
            }

        def loose(now: dict) -> list:
            """What does not hold, or is not what it was."""
            found = [
                f"{what} {name}: {json.dumps(p)}"
                for what, state in now.items()
                for name, p in state["pistons"].items()
                if not (p["holds"] and p["sameGroup"] and 0 <= p["off"] < 0.05)
                or p["top"] != before[what]["pistons"][name]["top"]
            ]
            hull = now["ship"]
            if (
                hull["gear"] != "Locked"
                or hull["flies"] != int(A)
                or not hull["holds"] == before["ship"]["holds"] != 0
                or not hull["pilot"] == before["ship"]["pilot"] != 0
            ):
                found.append(f"ship: {json.dumps(hull)}")
            return found

        before = states()
        self.bench.check(
            "pistons: whole at first",
            not loose(before)
            and [len(s["pistons"]) for s in before.values()] == [2, 2, 1],
            json.dumps(before),
        )
        for number in range(1, 11):
            target = N2 if self.owner(grid) == N1 else N1
            last, first = states(), {}

            def others() -> None:
                self.pin(station, target)
                self.pin(rig, target)
                # Soon after the start: later the game's own retries may have put things right.
                time.sleep(1)
                first.update(states())

            self.leg("pistons", grid, target, during=others)
            now = states()
            print(f"  pistons {number}: {json.dumps([first, now])}", flush=True)
            self.bench.check(
                f"pistons {number}: a second after the start on {target} all holds",
                not loose(first),
                "; ".join(loose(first)),
            )
            still = [
                f"{what} {name}"
                for what, state in now.items()
                for name, p in state["pistons"].items()
                if p["position"] <= last[what]["pistons"][name]["position"]
                and p["position"] < 10
            ]
            self.bench.check(
                f"pistons {number}: and later, and all have moved on",
                not loose(now) and not still,
                "; ".join(loose(now) + still),
            )
            for what, unit in whose.items():
                result = [
                    r
                    for r in self.node(target, "/changes-results")
                    if r["unit"] == unit
                ][-1:]
                self.bench.check(
                    f"pistons {number}: the {what} is the one the owner stopped with",
                    bool(result)
                    and result[0]["differs"] == len(result[0]["differsFirst"])
                    # The pilot of a grid that stays sits down in the seat's next update.
                    and all(
                        re.search(
                            r"#\d+/ComponentContainer/Components(:|/ComponentData#MyHierarchy)",
                            line,
                        )
                        for line in result[0]["differsFirst"]
                    ),
                    json.dumps(result)[:1500],
                )
        check_logs(self.bench)
        self.ship = old

    def tools(self) -> None:
        """A holds on the ship's drill, welder or grinder while the ship changes its node, and lets go after it or in the
        middle of it. Nothing may run with nobody holding it, on either node, and the switch in the terminal works.
        """
        x, y, z = self.ship["at"]
        ship = self.spawn("tools", (x + 60, y + 30, z), tools=True)
        grid = ship["grid"]
        old, self.ship = self.ship, {**self.ship, "grid": grid}
        self.pin(grid, self.session(A))
        self.stand(A, grid, x=0, z=0)
        _enter_nearest_cockpit(self.bench, self.bench.apis[A])
        hold = self.probes[A].path.with_name(self.probes[A].path.name + ".hold")

        def held(what: str) -> None:
            new = hold.with_name(hold.name + ".new")
            new.write_text(what)
            new.rename(hold)

        def state(node: str) -> dict:
            return self.node(node, f"/keep-view-tools?grid={grid}")

        def still(node: str) -> bool:
            seen = state(node)
            return not seen["held"] and not any(
                tool["runs"] or tool["wants"] or tool["byHand"]
                for tool in seen["tools"].values()
            )

        def shown() -> list:
            rows = [e for e in self.probes[A].events() if e["e"] == "tools"]
            return rows[-1]["works"] if rows else []

        tools = {
            "MyShipDrill": "Drill LargeBlockDrill",
            "MyShipWelder": "ShipWelder LargeShipWelder",
            "MyShipGrinder": "ShipGrinder LargeShipGrinder",
        }
        for name, what in tools.items():
            for early in (False, True):
                label = (
                    f"tools: {name}, let go {'during' if early else 'after'} the change"
                )
                source = self.owner(grid)
                target = N2 if source == N1 else N1
                held(what)
                runs = _poll(lambda: state(source)["tools"][name]["runs"], 10)
                self.bench.check(
                    f"{label}: it runs at first", runs, json.dumps(state(source))
                )

                def let_go() -> None:
                    if early:
                        held("")

                self.leg("tools", grid, target, during=let_go)
                after, left = state(target), state(source)
                print(f"  {label}: {json.dumps([after, left, shown()])}", flush=True)
                if not early:
                    # Known limit (SE-3184): the new node doesn't go on, the button has to be pressed again.
                    held("")
                for node in (target, source):
                    self.bench.check(
                        f"{label}: it stops on {node}",
                        _poll(lambda: still(node), 5),
                        json.dumps(state(node)),
                    )
                self.bench.check(
                    f"{label}: A sees it stop",
                    _poll(lambda: not shown(), 5),
                    json.dumps(shown()),
                )
                # Back on the node where it was held: nothing of that is left.
                self.leg("tools", grid, source)
                self.bench.check(
                    f"{label}: it stays off on {source} later",
                    still(source),
                    json.dumps(state(source)),
                )
                for value in ("true", "false"):
                    path = f"/keep-view-tools?grid={grid}&enabled={value}"
                    seen = self.node(source, path, "POST")["tools"]
                    self.bench.check(
                        f"{label}: the terminal switches it to {value}",
                        all(t["enabled"] == (value == "true") for t in seen.values()),
                        json.dumps(seen),
                    )
                    time.sleep(1)
        self.ship = old

    def changes(self, name: str, count: int, after=None) -> None:
        """The pause of a change, as the clients see it on a ship that moves: the pilot, and the player nearby.

        At the change the ship's updates come from another node twice: when its simulation moves, and for the pilot again
        when the session follows. The nodes' logs tell when that was, the client's own gaps around it are the pause. The
        same client's longest gap before the change, over a stretch as long, tells what is ordinary.
        """
        ship, rows = self.ship["grid"], []
        grids = f"{ship},{self.ship['docked']},{self.ship['top']}"
        for number in range(count):
            source = self.owner(ship)
            self.node(source, f"/fast-test-dampeners?grid={ship}&enabled=false", "POST")
            self.node(
                source,
                f"/shadow-test-push?grids={grids}&mps={2 if number % 2 else -2}",
                "POST",
            )
            time.sleep(3)
            quiet = time.time() * 1000
            time.sleep(12)
            begin = time.time() * 1000
            leg = self.leg(name, ship, N2 if source == N1 else N1)
            end = begin + 12000
            marks = self.marks(ship, begin)
            row = {"to": leg["to"], "marks": marks}
            for client, probe in self.probes.items():
                moves = [e for e in probe.events() if e.get("id") == ship]
                row["AB"[client - A]] = pause(moves, marks, quiet, begin, end)
            rows.append(row)
            print(f"PAUSE {name} " + json.dumps(row), flush=True)
            if after:
                after()
        self.bench.record(f"pauses-{name}", rows)
        self.bench.check(
            f"{name}: every change was measured on both clients",
            all(r[c]["switch"] is not None for r in rows for c in "AB"),
        )

    def marks(self, ship: int, begin: float) -> dict:
        """Unix ms of the last change's steps, from the nodes' logs."""
        steps = {
            "stopped": f"unit {ship} sim -> stopped",
            "started": f"unit {ship} shadow -> sim",
            "left": f"client-view detach client={A}",
            "adopted": f"client-view adopt client={A}",
        }
        found = {}
        for node in (N1, N2):
            path = self.bench.run_root / f"{node}.log"
            for line in path.read_text(errors="replace").splitlines():
                for name, text in steps.items():
                    if text in line:
                        at = datetime.strptime(line[:23], "%Y-%m-%d %H:%M:%S.%f")
                        if at.timestamp() * 1000 > begin:
                            found.setdefault(name, round(at.timestamp() * 1000))
        return found

    def taken_back(self, during=None, watch=None) -> list:
        """node-2 never gets the end marker of the ship, so node-1 takes it back; later the ship goes after all. Calls
        `during` while the ship is stopped and `watch` in the 4 s after the return; returns what `watch` saw.
        """
        ship, rows = self.ship["grid"], []
        resumes = flips(self.bench, N1)["resumes"]
        fault(self.bench, N1, end=1000)
        try:
            self.bench.cluster.post(f"/registry/units/pin?unit={ship}&node={N2}")
            if during:
                wait_until(
                    lambda: self.bench.node_units(N1).get(ship, {}).get("role")
                    == "stopped",
                    60,
                    "the ship is stopped",
                )
                during()
            wait_until(
                lambda: flips(self.bench, N1)["resumes"] > resumes,
                90,
                "node-1 takes the ship back",
            )
            resumed = time.time()
            while time.time() < resumed + 4:
                rows.append([round(time.time() - resumed, 1), *(watch or list)()])
                time.sleep(0.3)
        finally:
            fault(self.bench, N1, end=0)
        wait_until(lambda: self.owner(ship) == N2, 90, "the ship goes later")
        return rows

    def refused(self) -> None:
        """The end marker never arrives: node-1 takes the ship back and its pilot stays; later the ship goes after all.
        At once, and after the client was on the other node.
        """
        ship = self.ship["grid"]
        seen = []
        for case in ("at once", "after a round trip"):
            if self.owner(ship) != N1:
                self.pin(ship, N1)
                self.follow(A, N1)
            self.sit()
            if case != "at once":
                for target in (N2, N1):
                    self.pin(ship, target)
                    self.follow(A, target)
                    time.sleep(5)
            before = set(self.probes[A].grids()) & set(self.watched)
            was, steers = self.state(A), False

            def watch() -> tuple:
                nonlocal steers
                there = set(self.probes[A].grids())
                gone = sorted(self.watched[g] for g in before - there)
                state = self.state(A)
                steers = steers or _try(self.steers, A) is True
                return state, gone

            begin = time.time() * 1000
            rows = self.taken_back(watch=watch)
            self.follow(A, N2)
            time.sleep(12)
            row = self.probes[A].leg(begin, time.time() * 1000, self.watched)
            result = {
                "case": case,
                "before": was,
                "after": rows,
                "steers": steers,
                "later": self.state(A),
                "gone": row["gone"],
                "recreated": row["recreated"],
            }
            seen.append(result)
            print("REFUSED " + json.dumps(result), flush=True)
            states = sorted({str(state) for _, state, _ in rows} | {result["later"]})
            self.bench.check(
                f"refused, {case}: the pilot stays seated and steers",
                was == "sitting" and states == ["sitting"] and steers,
                f"{was} -> {states}, steers: {steers}",
            )
            self.bench.check(
                f"refused, {case}: no grid leaves the scene",
                not row["gone"],
                json.dumps(row["gone"]),
            )
        self.bench.record("refused", seen)

    def state(self, client: int) -> str | None:
        return (_character(self.bench.apis[client]) or {}).get("state")

    def bodies(self, node: str) -> dict[int, list[dict]]:
        """The bodies on that node by identity."""
        found = {}
        for row in self.node(node, "/keep-view-bodies"):
            found.setdefault(row["identity"], []).append(row)
        return found

    def feels(self, client: int, when: str) -> None:
        """SE-3258: the client shows its own health as the body's node changes it. Each call sets another value, as a body
        that lost its parts keeps an old one."""
        self.hurts += 1
        health, seen = 92 - 4 * (self.hurts % 15), {}

        def same() -> bool:
            seen["client"] = (_character(self.bench.apis[client]) or {}).get("health")
            return abs((seen["client"] or 0) - health) < 2

        # By its id: a body in a seat isn't found by its client.
        body = self.body(client)
        path = (
            f"/body-test?client={client}&entity={body.get('Character')}&health={health}"
        )
        there = _try(self.node, body.get("Node"), path, "POST")
        seen["node"] = (there or {}).get("health")
        _poll(same, 10, interval=0.5)
        print(f"HEALTH {when} {client % 10} {json.dumps(seen)}", flush=True)
        self.bench.check(
            f"{when}: client {client % 10} shows the health its body has",
            seen["node"] is not None and same(),
            json.dumps(seen),
        )

    def seat(self, client: int, block: int) -> int:
        there = self.node(N1, f"/keep-view-seat?client={client}&block={block}", "POST")
        return there["body"]

    def both_seated(self) -> tuple[int, dict, dict]:
        """A in the ship's cockpit and B in the seat of its subgrid, on node-1: that cockpit, the other seats, and the
        identity of each client."""
        ship, cockpit = self.ship["grid"], None
        # B lives on node-2: it boards there, and both come to node-1 with the ship.
        self.sit()
        self.pin(ship, N2)
        self.follow(A, N2)
        self.stand(B, ship, x=-1, z=2.5)
        self.pin(ship, N1)
        for client in self.clients:
            self.follow(client, N1)
        time.sleep(3)
        seats = self.node(N1, f"/keep-view-seats?grid={ship}", "POST")
        time.sleep(3)
        who = {}
        for rows in self.bodies(N1).values():
            for row in rows:
                if row["seat"]:
                    cockpit = row["seat"]
        for client in self.clients:
            body = self.seat(client, cockpit if client == A else seats["passenger"])
            who[client] = next(
                k for k, v in self.bodies(N1).items() if any(r["id"] == body for r in v)
            )
        return cockpit, seats, who

    def zone_block(self) -> None:
        """SE-3261: a ship with a safe zone block changes its node and comes back, with A at the controls and B in the
        passenger seat. Both stay in their seats on their screens: the camera on the seat, the same body, and one key press
        leaves it. CLUSTER_TEST_KEEP_ZONES lists the rounds as BLOCK:VIEW:TIMES, BLOCK with or without and VIEW first or
        third person; those without come first. CLUSTER_TEST_KEEP_ROTORS gives the ship more subgrids, and with
        CLUSTER_TEST_KEEP_ZONE_SLOW every frame of the clients takes that many ms longer.
        """
        bench, ship = self.bench, self.ship["grid"]
        rounds = os.environ.get(
            "CLUSTER_TEST_KEEP_ZONES", "without:first:1,with:first:1,with:third:1"
        )
        cockpit, seats, _ = self.both_seated()
        places = {A: cockpit, B: seats["passenger"]}
        for client in self.clients:
            self.tell(
                client, "slow", os.environ.get("CLUSTER_TEST_KEEP_ZONE_SLOW", "0")
            )

        def shows(client: int) -> dict:
            events = self.probes[client].events()
            return next((e for e in reversed(events) if e["e"] == "control"), {})

        def seated(client: int) -> bool:
            return (
                self.state(client) == "sitting"
                and shows(client).get("camera") == "MyCockpit"
            )

        def sit_down(client: int, mode: str) -> None:
            """In its seat on node-1 with that view, also when the last change has left it elsewhere."""
            if not seated(client):
                self.seat(client, places[client])
            for _ in range(3):
                if not _poll(lambda: seated(client), 10):
                    self.seat(client, 0)
                    time.sleep(3)
                    self.seat(client, places[client])
                elif shows(client).get("mode") == mode:
                    return
                else:
                    bench.apis[client].set_input_state(keys=["V"], mode="enqueue")
                    time.sleep(2)
            print(f"ZONEBLOCK {client % 10} isn't ready: {shows(client)}", flush=True)

        rows, placed = [], False
        for each in rounds.split(","):
            block, view, times = each.split(":")
            mode = "Entity" if view == "first" else "ThirdPersonSpectator"
            if block == "with" and not placed:
                self.node(N1, f"/keep-view-zone-block?grid={ship}", "POST")
                placed = True
            for client in self.clients:
                sit_down(client, mode)
            time.sleep(5)
            for number in range(int(times)):
                for target in (N2, N1):
                    before = {client: shows(client) for client in self.clients}
                    begin = time.time() * 1000
                    self.pin(ship, target)
                    for client in self.clients:
                        self.follow(client, target)
                    time.sleep(15)  # longer than flip.keepViewSeconds
                    for client in self.clients:
                        events = [
                            e
                            for e in self.probes[client].events()
                            if e["t"] >= begin and e["e"] in ("control", "camera")
                        ]
                        was, now = before[client], shows(client)
                        row = {
                            "round": f"{block}:{view}",
                            "number": number,
                            "to": target,
                            "client": "AB"[self.clients.index(client)],
                            "cameras": [
                                [round(e["t"] - begin), e.get("now") or e["camera"]]
                                for e in events
                            ],
                            "camera": [was.get("camera"), now.get("camera")],
                            "mode": [was.get("mode"), now.get("mode")],
                            "body": [was.get("body"), now.get("body")],
                            "uses": [was.get("uses"), now.get("uses")],
                            "holds": now.get("holds"),
                            "state": self.state(client),
                        }
                        names = [name for _, name in row["cameras"]]
                        row["free"] = (
                            "lasting"
                            if now.get("camera") == "MySpectatorCameraController"
                            else (
                                "a moment"
                                if "MySpectatorCameraController" in names
                                else "never"
                            )
                        )
                        row["left"] = "MyCharacter" in names
                        row["new body"] = was.get("body") != now.get("body")
                        rows.append(row)
                        print("ZONEBLOCK " + json.dumps(row), flush=True)
                for client in self.clients:
                    sit_down(client, mode)
                time.sleep(3)
            for client in self.clients:
                bench.apis[client].character_use()
                left = _poll(lambda: self.state(client) != "sitting", 5)
                bench.check(
                    f"zone_block: {each}, one key press takes {'AB'[client == B]} out of the seat",
                    bool(left) and shows(client).get("camera") == "MyCharacter",
                    json.dumps([self.state(client), shows(client)])[:900],
                )
                time.sleep(2)
        bench.record("zone_block", rows)
        for name in dict.fromkeys(row["round"] for row in rows):
            mine = [r for r in rows if r["round"] == name]
            told = json.dumps(mine)[:2000]
            bench.check(
                f"zone_block: {name}, the camera of both stays on the seat",
                all(
                    r["camera"] == ["MyCockpit"] * 2
                    and r["free"] == "never"
                    and not r["left"]
                    and r["mode"][0] == r["mode"][1]
                    for r in mine
                ),
                told,
            )
            bench.check(
                f"zone_block: {name}, both sit in the same seat with the same body",
                all(
                    r["state"] == "sitting"
                    and r["body"][0]
                    and not r["new body"]
                    and r["uses"][0] == r["uses"][1]
                    for r in mine
                ),
                told,
            )
        # B's own place for the legs after this one.
        self.pin(self.rest["grid"], N1)
        self.stand(B, self.rest["grid"], z=0.5)
        self.pin(self.rest["grid"], N2)
        self.follow(B, N2)

    def grids(self, name: str) -> dict[int, dict]:
        """{grid: {name, blocks, ghost}} of everything a node has."""
        return {row["id"]: row for row in self.node(name, "/keep-view-blocks")}

    def split(self) -> None:
        """SE-3116: a big station on node-2 falls apart while node-1 shows it, and its parts move to node-1. Every part
        has all its blocks there. CLUSTER_TEST_KEEP_SPLITS lists the rounds as SPLIT:WAIT. SPLIT is how long node-1 has
        shown the station, or with an s in front how many ms ago node-2 has sent it: node-1 is still to build the ghost
        and to ask for its changes. WAIT is how long the parts stay on node-2. A k at the end kills node-2 instead of
        the move; with a w node-1 saves, dies, and node-2 goes on from the Registry's saves. With dMS the station splits
        once more that long after the first time, or with dr while node-1 fetches the ghost for the second time, and
        node-1's ghosts get right before the parts move. With a c the parts stay and client A flies to node-2 instead,
        with what node-1 has shown it (SE-3114).
        """
        bench, rows = self.bench, []
        x, y, z = self.ship["at"]
        rounds = os.environ.get(
            "CLUSTER_TEST_KEEP_SPLITS",
            "s0:0,s0:0,s0:5,s200:0,s500:0,s1000:0,s1500:0,s0:0d700,s0:0d1000,s0:0d1400,s0:0dr,s0:0dr,10:0,s0:0c,s0:2c,s0:4c,s0:0w",
        )
        for number, text in enumerate(rounds.split(",")):
            timing, _, again = text.partition("d")
            shown, wait = timing.rstrip("kwc").split(":")
            travels = timing.endswith("c")
            if travels:
                self.sit()
            kill = text.endswith("k")
            known = set(self.grids(N2)) | set(self.grids(N1))
            whole = self.node(
                N2,
                f"/keep-view-spawn?x={x}&y={y + 150 + 60 * number}&z={z}&name=split{number}&static=true"
                f"&extra={os.environ.get('CLUSTER_TEST_KEEP_EXTRA', '6000')}",
                "POST",
            )["grid"]

            def change(more: str = "") -> None:
                self.step += 1
                path = f"/keep-view-change?grid={whole}&step={self.step}{more}"
                self.node(N2, path, "POST")

            def refreshed() -> int:
                return self.node(N1, "/unit-flips")["idGhostsRefreshed"]

            before = refreshed()
            change()  # builds a block
            # The next one takes that block off: the game looks for parts that hang on nothing.
            if shown.startswith("s"):
                change(
                    f"&served={shown[1:]}"
                    + (f"&again={again}" if again.isdigit() else "")
                )
            else:
                wait_until(lambda: whole in self.grids(N1), 60, "node-1 shows it", 0.05)
                time.sleep(float(shown))
                change()
            if again == "r":
                # Not every time: the ghost can be right at once.
                _poll(lambda: refreshed() > before, 15, interval=0.02)
                self.node(N2, f"/keep-view-cut?grid={whole}", "POST")
            owned: dict[int, int] = {}

            def parts() -> bool:
                for grid, row in self.grids(N2).items():
                    # The game spawns NPC ships in between.
                    if (
                        grid not in known
                        and not row["ghost"]
                        and row["name"].startswith(
                            ("split", "Static Grid", "Large Grid")
                        )
                    ):
                        owned[grid] = row["blocks"]
                return len(owned) >= (6 if again else 5)

            wait_until(parts, 60, "it fell apart", 0.1)
            split_at = time.time()
            time.sleep(float(wait))
            parts()
            stale: dict[int, list[int]] = {}

            def right() -> bool:
                parts()
                shows = self.grids(N1)
                stale.clear()
                stale.update(
                    {
                        g: [n, shows.get(g, {}).get("blocks", 0)]
                        for g, n in owned.items()
                        if n != shows.get(g, {}).get("blocks", 0)
                    }
                )
                return not stale

            if again:
                _poll(right, 25, interval=0.5)
            seen = {g: r["blocks"] for g, r in self.grids(N1).items() if g in owned}

            def units() -> dict[int, str]:
                rows = _try(bench.cluster.get, "/registry/units") or []
                return {
                    r["Unit"]: (r.get("Owner") or {}).get("Node")
                    for r in rows
                    if isinstance(r, dict) and r.get("Unit") in owned
                }

            if kill:
                _poll(lambda: len(units()) >= 2, 20, interval=0.1)
                bench.cluster.kill(slot=N2)
            pinned: set[int] = set()

            def moved() -> bool:
                now = units()
                # The parts that got a unit of their own; all of them when the split came before the first unit pass.
                go = set(now) - {whole} or (
                    set(now) if time.time() - split_at > 5 + float(wait) else set()
                )
                for unit in go - pinned if not kill else ():
                    bench.cluster.post(f"/registry/units/pin?unit={unit}&node={N1}")
                    pinned.add(unit)
                return bool(go) and all(now[unit] == N1 for unit in go)

            if travels:
                shown_before = {
                    g: len(self.probes[A].state(g))
                    for g in self.probes[A].grids()
                    if g in owned
                }
                self.pin(self.ship["grid"], N2)
                self.follow(A, N2)
                arrived = True
            else:
                arrived = bool(_poll(moved, 240 if kill else 60, interval=0.1))
            took = round(time.time() - split_at, 1)
            time.sleep(5)
            there = self.grids(N2 if travels else N1)
            here = {
                g: there[g]["blocks"]
                for g in owned
                if g in there and not there[g]["ghost"]
            }
            row = {
                "round": text,
                "arrived": arrived,
                "seconds": took,
                "whole": whole,
                "owner": owned,
                "node-1 showed": seen,
                "ghosts wrong": dict(stale),
                "node-1 simulates": here,
                "node-1 shows": {
                    g: there[g]["blocks"]
                    for g in owned
                    if g in there and there[g]["ghost"]
                },
                "lost": {g: owned[g] - n for g, n in here.items() if n != owned[g]},
            }
            lacks: dict = {}

            def complete() -> bool:
                for client in [A] if travels else self.probes:
                    probe = self.probes[client]
                    shown_now = probe.grids()
                    lacks[client % 10] = {
                        g: there[g]["blocks"]
                        - (len(probe.state(g)) if g in shown_now else 0)
                        for g in here
                    }
                return not any(any(each.values()) for each in lacks.values())

            # The stations of all the rounds are around, and what a client doesn't have yet waits behind their blocks.
            start = time.time()
            _poll(complete, 120, interval=2)
            row["clients complete after"] = round(time.time() - start, 1)
            row["not once"] = self.not_once(owned, [N1] if kill else [N1, N2])
            row["clients lack"] = {
                c: {g: n for g, n in each.items() if n} for c, each in lacks.items()
            }
            if travels:
                row["A showed"] = shown_before
                self.pin(self.ship["grid"], N1)
                self.follow(A, N1)
            if text.endswith("w"):
                time.sleep(140)  # unit.saveSeconds is 120
                bench.cluster.kill(slot=N1)

                def back() -> dict[int, int]:
                    return {
                        g: r["blocks"]
                        for g, r in (_try(self.grids, N2) or {}).items()
                        if g in here and not r["ghost"]
                    }

                _poll(lambda: len(back()) == len(here), 240)
                row["after the crash of node-1"] = back()
                row["not once"] |= self.not_once(owned, [N2])
                row["lost"] |= {
                    g: owned[g] - back().get(g, 0)
                    for g in here
                    if back().get(g, 0) != owned[g]
                }
            rows.append(row)
            print("SPLIT " + json.dumps(row), flush=True)
        bench.record("split", rows)
        for row in rows:
            bench.check(
                f"split {row['round']}: every part has all its blocks",
                row["arrived"] and bool(row["node-1 simulates"]) and not row["lost"],
                json.dumps(row),
            )
            bench.check(
                f"split {row['round']}: every part is simulated exactly once",
                not row["not once"],
                json.dumps(row["not once"]),
            )
            bench.check(
                f"split {row['round']}: node-1's ghosts are the parts as they are",
                not row["ghosts wrong"],
                json.dumps(row["ghosts wrong"]),
            )
            bench.check(
                f"split {row['round']}: the clients show all blocks that their node has",
                not any(row["clients lack"].values()),
                json.dumps(row["clients lack"]),
            )

    def hamper(self, client: int, how: str) -> None:
        """The client stands still once ("freeze") or in every frame from now on ("slow"), for the milliseconds that
        CLUSTER_TEST_KEEP_FREEZE and CLUSTER_TEST_KEEP_SLOW give."""
        if ms := os.environ.get(f"CLUSTER_TEST_KEEP_{how.upper()}"):
            self.tell(client, how, ms)

    def tell(self, client: int, what: str, value: str) -> None:
        path = self.probes[client].path
        new = path.with_name(f"{path.name}.{what}.new")
        new.write_text(value)
        new.rename(path.with_name(f"{path.name}.{what}"))

    def build_on(self, grid: int) -> Callable[[], bool]:
        """CLUSTER_TEST_KEEP_BUILD=1: from now on the grid's node builds, welds, paints, replaces and takes off blocks,
        while the players' old copies of the grid are held back. The result ends that and says whether all was built.
        """
        node, stop, built = self.owner(grid), threading.Event(), []

        def work() -> None:
            while not (stop.is_set() and built):
                for what in ("frames", "weld", "paint", "swap", "raze"):
                    path = f"/keep-view-grow?grid={grid}&what={what}"
                    there = self.node(node, path, "POST")["there"]
                    # 13 or 14 with all of them, by the grid.
                    built.append(there >= (12 if what == "raze" else 13))
                    time.sleep(0.4)

        worker = threading.Thread(target=work, daemon=True)
        worker.start()

        def end() -> bool:
            stop.set()
            worker.join(30)
            return bool(built) and all(built)

        return end

    def alike(self, grid: int, seconds: float = 40) -> dict:
        """Where a player, or the ghost on a node, has another block, integrity or paint than the grid's node."""
        off: dict = {}

        def compare() -> bool:
            owner = self.owner(grid)
            looks = {
                name: self.node(name, f"/keep-view-state?grid={grid}").get("blocks", {})
                # A node without a player needs no ghost.
                for name in {owner, self.session(A), self.session(B)}
            }
            looks |= {
                "AB"[client == B]: self.probes[client].state(grid) for client in (A, B)
            }
            off.clear()
            for name, blocks in looks.items():
                for at in set(looks[owner]) | set(blocks):
                    pair = [
                        "|".join((look.get(at) or "none").split("|")[:3])
                        for look in (looks[owner], blocks)
                    ]
                    if pair[0] != pair[1]:
                        off.setdefault(name, {})[at] = pair
            return not off

        _poll(compare, seconds, interval=1)
        return off

    def split_behind(self) -> None:
        """SE-3117: A has a big station on its screen and leaves the station's node. So many seconds later
        (CLUSTER_TEST_KEEP_SPLIT_AFTER, one for each round) the station falls apart there. A shows the station and each
        part as its node has them, on the new node and back on the old one. A freeze of the client from the change on
        (CLUSTER_TEST_KEEP_FREEZE) has it take the loss of the blocks and the parts in one frame. With
        CLUSTER_TEST_KEEP_SPLIT_STAY=1 A turns back so many seconds after its arrival, while the parts are still on their
        way. The station and the parts are to stay on the screen, but for the moment in which a part replaces its blocks.
        CLUSTER_TEST_KEEP_BUILD=1: `build_on` from the split until A is there, and again on the way back. `whole` instead
        of the 1: the station doesn't fall apart.
        """
        builds = os.environ.get("CLUSTER_TEST_KEEP_BUILD")
        bench, rows, ship = self.bench, [], self.ship["grid"]
        stay = os.environ.get("CLUSTER_TEST_KEEP_SPLIT_STAY")
        self.sit()
        x, y, z = self.ship["at"]
        delays = os.environ.get("CLUSTER_TEST_KEEP_SPLIT_AFTER") or "0.5,0.2,0.8,0.5"
        extra = int(os.environ.get("CLUSTER_TEST_KEEP_SPLIT_EXTRA") or 6000)
        for number, after in enumerate(delays.split(",")):
            above = y + 90 + 60 * max(1, extra // 6000) * (number + 1)
            self.pin(ship, N2)
            self.follow(A, N2)
            known = set(self.grids(N2)) | set(self.grids(N1))
            whole = self.node(
                N2,
                f"/keep-view-spawn?x={x}&y={above}&z={z}&name=behind{number}&static=true"
                f"&extra={extra}",
                "POST",
            )["grid"]
            self.pin(whole, N2)
            for client in (A, B):
                wait_until(
                    lambda: whole in self.probes[client].grids(),
                    60,
                    f"{client % 10} shows the station",
                )
            time.sleep(3)
            self.hamper(A, "slow")
            # Builds a block. The next one takes it off: the game looks for parts that hang on nothing.
            self.change(whole)
            time.sleep(1)
            self.pin(ship, N1)
            wait_until(lambda: self.session(A) != N2, 30, "A has left node-2", 0.02)
            self.hamper(A, "freeze")
            time.sleep(float(after))
            owned: set[int] = {whole}

            def parts() -> bool:
                owned.update(
                    grid
                    for grid, row in self.grids(N2).items()
                    # The game spawns NPC ships in between.
                    if grid not in known
                    and not row["ghost"]
                    and row["name"].startswith(("Static Grid", "Large Grid"))
                )
                # The station and 5 parts; a cut through a bigger one leaves 2.
                return len(owned) >= (6 if extra <= 6000 else 3)

            if builds != "whole":
                self.change(whole)
                wait_until(parts, 30, "it fell apart", 0.1)
            built = self.build_on(whole) if builds else None
            self.follow(A, N1)
            row: dict = {"after": after, "whole": whole, "parts": len(owned) - 1}
            for node in (N1, N2):
                if node == N1 and stay:
                    time.sleep(float(stay))
                    continue
                if node == N2:
                    if builds and not built:
                        built = self.build_on(whole)
                    self.pin(ship, N2)
                    self.follow(A, N2)
                if built:
                    time.sleep(3)
                    row.setdefault("built", []).append(built())
                    built = None
                    time.sleep(8)  # What is only gone goes 5 s after the last part.
                    row.setdefault("unlike", {})[node] = self.alike(whole)
                off: dict = {}

                def right() -> bool:
                    there, probe = self.grids(node), self.probes[A]
                    shown = probe.grids()
                    off.clear()
                    for grid in owned:
                        has = there.get(grid, {}).get("blocks", "no grid")
                        sees = len(probe.state(grid)) if grid in shown else "no grid"
                        if has != sees or has == "no grid":
                            off[grid] = {"node": has, "client": sees}
                    return not off

                start = time.time()
                _poll(right, 40, interval=1)
                row[node] = {"seconds": round(time.time() - start, 1), "off": dict(off)}
            row["deaf"] = self.deaf(owned)
            row["unseen"] = self.probes[A].unseen(whole, owned - {whole})
            rows.append(row)
            print("BEHIND " + json.dumps(row), flush=True)
        bench.record("split-behind", rows)
        for number, row in enumerate(rows):
            for node in (N1, N2):
                if node not in row:
                    continue
                bench.check(
                    f"split_behind {number + 1}: on {node} A shows the station and its {row['parts']} parts",
                    not row[node]["off"],
                    json.dumps(row[node]),
                )
            if builds:
                bench.check(
                    f"split_behind {number + 1}: players and ghost have the blocks built meanwhile",
                    all(row["built"]) and not any(row["unlike"].values()),
                    json.dumps([row["built"], row["unlike"]])[:900],
                )
            bench.check(
                f"split_behind {number + 1}: back on node-2 A sees a block of each part switched",
                not row["deaf"],
                json.dumps(row["deaf"]),
            )
            unseen, whole = row["unseen"], row["whole"]
            late = {
                g: times[0]
                for g, times in unseen.items()
                if times and (g == whole or times[0] > 1)
            }
            bench.check(
                f"split_behind {number + 1}: the station stays on the screen, and each part takes its place within 1 s",
                not late,
                f"{late}, all: {json.dumps(unseen)}",
            )
            # A part whose network id is taken is sent again.
            again = {g: t[1:] for g, t in unseen.items() if g != whole and t and t[1:]}
            bench.check(
                f"KNOWN (SE-3199): split_behind {number + 1}: no part is sent again",
                not again,
                json.dumps(again),
            )

    def settings(self) -> None:
        """SE-3228: settings of the station's blocks change on node-1. B, on node-2 all the time, sees them soon after on
        its ghost, and A sees nothing jump back when it changes to node-2. A second station is 4.5 km away, past what the
        players see: node-2 has only its hull, and that takes the settings too. The server itself sets them, as a script
        would. At the end the station goes to node-2 itself: it has them there. Then 200 lights of it are switched each
        second for 30 s: what the feed costs, and how long the last switch takes.
        """
        grid, ship = self.station["grid"], self.ship["grid"]
        route = f"/keep-view-settings?grid={grid}"
        self.sit()
        for each in (ship, grid):
            if self.owner(each) != N1:
                self.pin(each, N1)
        self.follow(A, N1)
        self.node(N1, f"{route}&what=build", "POST")
        for where in (A, B):
            wait_until(
                lambda: any(
                    key.startswith("m_open@")
                    for key in self.shown(where, grid=grid, what="settings")
                ),
                60,
                f"{where % 10} sees the new blocks",
            )
        x, y, z = self.ship["at"]
        self.bench.cluster.handover_config({"unit.wakeMeters": "6000"})
        far = self.spawn("far", (x, y + 4500, z), static=True)["grid"]
        far_route = f"/keep-view-settings?grid={far}"
        self.node(N1, f"{far_route}&what=build", "POST")

        def far_ghost() -> dict:
            rows = self.node(N2, "/ghosts")["ghosts"]
            return next((row for row in rows if row["grid"] == far), {})

        wait_until(
            lambda: far_ghost()
            and any(key.startswith("m_open@") for key in self.node(N2, far_route)),
            60,
            "node-2 has the far station's new blocks",
        )

        def far_wrong(want: dict, seconds: float) -> dict:
            off: dict = {}

            def right() -> bool:
                has = self.node(N2, far_route)
                off.clear()
                off.update(
                    {k: [v, has.get(k)] for k, v in want.items() if has.get(k) != v}
                )
                return not off

            _poll(right, seconds, interval=0.5)
            return off

        def wrong(want: dict, seconds: float) -> dict:
            """What the ghost and the players have otherwise, after so long at most."""
            off: dict = {}

            def right() -> bool:
                has = {
                    "node-2": self.node(N2, route),
                    "A": self.shown(A, grid=grid, what="settings"),
                    "B": self.shown(B, grid=grid, what="settings"),
                }
                off.clear()
                for name, all_of in has.items():
                    for key, value in want.items():
                        if all_of.get(key) != value:
                            off.setdefault(name, {})[key] = [value, all_of.get(key)]
                return not off

            _poll(right, seconds, interval=0.5)
            return dict(off)

        rows = []
        for step in range(1, 5):
            want = self.node(N1, f"{route}&what={step}", "POST")
            start = time.time()
            off = wrong(want, 15)
            row = {"step": step, "seconds": round(time.time() - start, 1), "off": off}
            row["changed"] = len(want)
            row["data"] = any(key.startswith("data@") for key in want)
            far_want = self.node(N1, f"{far_route}&what={step}", "POST")
            row["far data"] = any(key.startswith("data@") for key in far_want)
            row["contents"] = sorted(
                kind
                for kind in CONTENTS
                if any(key.startswith(kind) for key in want)
                and any(key.startswith(kind) for key in far_want)
            )
            row["far"] = far_wrong(far_want, 15)
            row["far detail"] = far_ghost().get("detail")
            self.pin(ship, N2)
            self.follow(A, N2)
            time.sleep(5)
            row["there"] = wrong(want, 1)
            if step == 4:
                self.pin(grid, N2)
                row["station moved"] = wrong(want, 15)
                self.pin(grid, N1)
            self.pin(ship, N1)
            self.follow(A, N1)
            time.sleep(3)
            row["back"] = wrong(want, 1)
            print("SETTINGS " + json.dumps(row), flush=True)
            rows.append(row)
        self.bench.record("settings", rows)
        self.node(N1, f"/test-close-entity?entity={far}", "POST")
        self.bench.cluster.handover_config({"unit.wakeMeters": None})
        for row in rows:
            step = f"settings {row['step']}"
            self.bench.check(
                f"{step}: name, data, light, door and battery are among what changed",
                row["changed"] >= 8 and row["data"] and row["far data"],
                json.dumps(row),
            )
            self.bench.check(
                f"{step}: items, screens and the grid's switches are among them",
                row["contents"] == sorted(CONTENTS),
                str(row["contents"]),
            )
            self.bench.check(
                f"{step}: node-2 and both players have them", not row["off"], str(row)
            )
            self.bench.check(
                f"{step}: node-2 has them on the far station's hull",
                not row["far"] and row["far detail"] == "shell",
                str(row),
            )
            for when in ("there", "station moved", "back"):
                if when in row:
                    self.bench.check(
                        f"{step}, {when}: they stay as they are",
                        not row[when],
                        str(row),
                    )

        self.node(N1, f"{route}&what=lights", "POST")
        time.sleep(20)
        # The counters are of both nodes: the owner sends, the ghost's node shows.
        for node in (N1, N2):
            self.node(node, "/ghost-missiles?reset=true")
        self.node(N1, f"{route}&what=blink&ms=30000", "POST")
        time.sleep(33)
        lights = {
            key: value
            for key, value in self.node(N1, route).items()
            if key.startswith("m_enabled@")
        }
        start = time.time()
        off = wrong(lights, 15)
        cost = {
            node: {
                key: value
                for key, value in self.node(node, "/ghost-missiles")["counters"].items()
                if key.startswith(("settings", "feed"))
            }
            for node in (N1, N2)
        }
        cost |= {"lights": len(lights), "seconds": round(time.time() - start, 1)}
        print("SETTINGS-COST " + json.dumps(cost), flush=True)
        self.bench.record("settings-cost", cost)
        self.bench.check(
            "settings: all lights are right after the blinking",
            not off and len(lights) >= 200,
            f"{cost} {str(off)[:400]}",
        )
        self.bench.check(
            "settings: 200 blinking lights send less than 5 kB a second",
            0 < cost[N1].get("settingsBytes", 0) < 30 * 5000,
            str(cost),
        )

    def usable(self) -> None:
        """DIS-202: doors, containers and panels that can't be opened until they are ground down and welded again. The
        station and the ship change their nodes, together and alone: each time both players have every block's owner and
        the spots to use it at, as the grid's node has them."""
        grid, ship = self.station["grid"], self.ship["grid"]
        self.sit()
        self.node(
            self.owner(grid), f"/keep-view-settings?grid={grid}&what=build", "POST"
        )
        time.sleep(5)
        rows = []

        def compare(how: str) -> None:
            off: dict = {}
            count = 0

            def right() -> bool:
                nonlocal count
                off.clear()
                for each in (grid, ship):
                    path = f"/keep-view-settings?grid={each}"
                    want = {
                        k: v
                        for k, v in self.node(self.owner(each), path).items()
                        if k.startswith(("owner@", "spots@"))
                    }
                    count = max(count, sum(k.startswith("spots@") for k in want))
                    for name, client in (("A", A), ("B", B)):
                        has = self.shown(client, grid=each, what="settings")
                        for k, v in want.items():
                            if has.get(k) != v:
                                off[f"{name} {each} {k}"] = [v, has.get(k)]
                return not off

            _poll(right, 15, interval=1)
            rows.append({"how": how, "blocks": count, "off": dict(off)})
            print("USABLE " + json.dumps(rows[-1]), flush=True)

        compare("at first")
        for number in range(int(os.environ.get("CLUSTER_TEST_KEEP_ROUNDS", 3))):
            for how, moves in (
                ("station", (grid,)),
                ("ship", (ship,)),
                ("both", (grid, ship)),
            ):
                for each in moves:
                    self.pin(each, N1 if self.owner(each) == N2 else N2)
                self.follow(A, self.owner(ship))
                time.sleep(3)
                compare(f"{how} {number + 1}")
        self.bench.check(
            "usable: both players have the owner and the use spots of every block",
            not any(row["off"] for row in rows) and rows[0]["blocks"] >= 4,
            json.dumps([row for row in rows if row["off"]] or rows[0])[:900],
        )

    def behind(self) -> None:
        """SE-3202: ghost.damageFeed is off while the blocks are built, so only the next build of the ghost has them."""
        self.sit()
        self.pin(self.ship["grid"], N1)
        self.follow(A, N1)
        x, y, z = self.ship["at"]
        feed = self.bench.cluster.handover_config
        for blocks in (400, 1200):
            grid = self.node(
                N2,
                f"/keep-view-spawn?x={x}&y={y + 90 + blocks / 10}&z={z}&name=behind&static=true",
                "POST",
            )["grid"]
            self.pin(grid, N2)
            for client in (A, B):
                wait_until(
                    lambda: grid in self.probes[client].grids(), 60, "it is shown"
                )
            before = self.alike(grid)
            feed({"ghost.damageFeed": "false"})
            time.sleep(1)
            has = self.node(N2, f"/keep-view-slab?grid={grid}&blocks={blocks}", "POST")[
                "blocks"
            ]
            # What was noted for the ghosts in the last 60 s would come with the feed.
            time.sleep(65)
            self.node(N1, f"/keep-view-refresh?grid={grid}", "POST")
            time.sleep(8)
            feed({"ghost.damageFeed": "true"})
            off = self.alike(grid)
            gone = {
                "AB"[client == B]: self.probes[client].unseen(grid, set())[grid]
                for client in (A, B)
            }
            row = {
                "blocks": has,
                "before": len(before),
                "off": {name: len(cells) for name, cells in off.items()},
                "unseen": gone,
            }
            print("BEHIND " + json.dumps(row), flush=True)
            self.bench.record(f"behind-{blocks}", row)
            self.bench.check(
                f"behind {blocks}: node-1 and its players have all blocks",
                not before and has >= blocks and not off,
                json.dumps(row),
            )
            self.bench.check(
                f"behind {blocks}: it stays on the screen",
                not any(gone.values()),
                json.dumps(row),
            )

    def returns(self) -> None:
        """SE-3252: who is a ghost on node-2 while no player is there."""
        station, ship, rest = (
            made["grid"] for made in (self.station, self.ship, self.rest)
        )
        self.sit()
        for grid in (station, ship):
            if self.owner(grid) != N1:
                self.pin(grid, N1)
        self.pin(rest, N2)
        self.follow(B, N2)
        x, y, z = self.ship["at"]
        doomed = self.node(
            N1,
            f"/keep-view-spawn?x={x}&y={y + 90}&z={z}&name=doomed&static=true",
            "POST",
        )["grid"]

        def ghosts() -> set[int]:
            return {row["grid"] for row in self.node(N2, "/ghosts")["ghosts"]}

        wait_until(
            lambda: {station, ship, doomed} <= ghosts(), 60, "node-2 has the ghosts"
        )
        time.sleep(5)
        start = self.node(N2, "/ghosts")
        self.pin(rest, N1)
        self.follow(B, N1)
        left, last, waiting = time.time(), {}, {}
        while (away := time.time() - left) < 60:
            now = ghosts()
            for name, grid in (
                ("station", station),
                ("ship", ship),
                ("doomed", doomed),
            ):
                if grid in now:
                    last[name] = round(away)
            if away > 25 and not waiting:
                waiting = self.node(N2, "/ghosts").get("waiting") or {"ghosts": 0}
                self.node(N1, f"/test-close-entity?entity={doomed}", "POST")
            time.sleep(1)
        self.pin(rest, N2)
        self.follow(B, N2)
        time.sleep(10)
        end = self.node(N2, "/ghosts")
        off = self.alike(station)
        row = {
            "lastSeconds": last,
            "waiting": waiting,
            "built": end.get("nearbyBuilt", 0) - start.get("nearbyBuilt", 0),
            "snapshotBytes": end["snapshotBytesIn"] - start["snapshotBytesIn"],
            "off": off,
        }
        print("RETURNS " + json.dumps(row), flush=True)
        self.bench.record("returns", row)
        check = self.bench.check
        check(
            "returns: node-2 kept the station's ghost for the minute",
            last.get("station", 0) >= 57,
            json.dumps(row),
        )
        check(
            "returns: the ship's ghost is gone after the short lease",
            last.get("ship", 0) <= 20,
            json.dumps(row),
        )
        check(
            "returns: that of a deleted station goes soon",
            25 <= last.get("doomed", 0) <= 45,
            json.dumps(row),
        )
        check("returns: B sees the station as it is", not off, json.dumps(row)[:600])

    def kept_cost(self) -> None:
        """SE-3252: what a ghost costs node-2 while it waits for the next player, in memory and per frame. Two rounds, as
        the first one also fills the game's caches. Only counts; for ghost.staticLeaseBlocks.
        """
        extra = int(os.environ.get("CLUSTER_TEST_KEEP_EXTRA", "10000"))
        seconds = int(os.environ.get("CLUSTER_TEST_KEEP_WAIT", "300"))
        rest, feed = self.rest["grid"], self.bench.cluster.handover_config
        self.sit()
        made = {self.station["grid"], self.ship["grid"]}
        for grid in made:
            if self.owner(grid) != N1:
                self.pin(grid, N1)
        x, y, z = self.ship["at"]

        def away() -> None:
            self.pin(rest, N1)
            self.follow(B, N1)

        def waiting() -> dict:
            return self.node(N2, "/ghosts")["waiting"]

        def drop() -> None:
            feed({"ghost.staticLeaseSeconds": "10"})
            # A grid that node-2 owned before, like the rest, stays there as a ghost without a lease.
            wait_until(
                lambda: not {
                    g["grid"] for g in self.node(N2, "/ghosts")["ghosts"]
                }.intersection(made),
                90,
                "the ghosts of the station, the ship and the kept grid are gone",
            )
            feed({"ghost.staticLeaseSeconds": "3600"})

        def window(length: int) -> dict:
            self.node(N2, "/ghost-bench-sample?reset=true")
            for node in (N1, N2):
                self.node(node, "/ghosts?reset=true")
                self.node(node, "/ghost-missiles?reset=true")
            time.sleep(length)
            sample = self.node(N2, "/ghost-bench-sample")
            frames = max(1, sample["frames"])
            row = {"waiting": waiting(), "frames": frames}
            row["busyUs"] = round(sample["busyUs"] / frames, 1)
            for node in (N1, N2):
                ghosts = self.node(node, "/ghosts")
                row[node] = {
                    "receiverUs": round(ghosts["receiverUs"] / frames, 2),
                    "sourceUs": round(ghosts["sourceUs"] / frames, 2),
                    "bytesIn": ghosts["feedBytesIn"],
                    "bytesOut": ghosts["feedBytesOut"],
                    "feed": {
                        key: value
                        for key, value in self.node(node, "/ghost-missiles")[
                            "counters"
                        ].items()
                        if key.startswith(("settings", "feed"))
                    },
                }
            memory = self.node(N2, "/ghost-bench-sample?gc=true")
            for key in ("heapBytes", "privateBytes", "workingSetBytes"):
                row[key] = memory[key]
            return row

        away()
        try:
            for number in (1, 2):
                drop()
                row = {"round": number, "empty": window(60)}
                kept = self.node(
                    N1,
                    f"/keep-view-spawn?x={x}&y={y + 150}&z={z}&name=kept&static=true&extra={extra}",
                    "POST",
                )["grid"]
                made.add(kept)
                self.pin(kept, N1)
                self.pin(rest, N2)
                self.follow(B, N2)
                wait_until(
                    lambda: kept
                    in {g["grid"] for g in self.node(N2, "/ghosts")["ghosts"]},
                    90,
                    "node-2 has the ghost",
                )
                time.sleep(20)
                away()
                wait_until(
                    lambda: waiting()["blocks"] >= extra, 90, "the ghost waits alone"
                )
                row["kept"] = window(seconds)
                route = f"/keep-view-settings?grid={kept}"
                self.node(N1, f"{route}&what=lights", "POST")
                time.sleep(20)
                self.node(N1, f"{route}&what=blink&ms=60000", "POST")
                row["blinking"] = window(60)
                drop()
                row["dropped"] = window(60)
                blocks = max(1, row["kept"]["waiting"]["blocks"])
                row["bytesPerBlock"] = {
                    f"{when} {key}": round(
                        (row[when][key] - row["empty"][key]) / blocks
                    )
                    for when in ("kept", "dropped")
                    for key in ("heapBytes", "privateBytes")
                }
                self.node(N1, f"/test-close-entity?entity={kept}", "POST")
                print("KEPT-COST " + json.dumps(row), flush=True)
                self.bench.record(f"kept-cost-{number}", row)
                self.bench.check(
                    f"kept cost {number}: the ghost waited the whole time",
                    row["kept"]["waiting"]["blocks"] >= extra
                    and row["blinking"]["waiting"]["blocks"] >= extra
                    and not row["dropped"]["waiting"]["blocks"],
                    json.dumps(row)[:600],
                )
        finally:
            feed({"ghost.staticLeaseSeconds": "300"})

    def shrunk(self) -> None:
        """SE-3201: both players are on node-1 and see a station of node-2. node-1 fetches its ghost anew, and the station
        loses an armor block after node-2 has sent its snapshot, so the new ghost has one too many and is built once more.
        The players see the station all the time, and in the end without the block. Nothing falls apart and nobody changes
        the node. ghost.damageFeed is off for the loss, as a node that fetches a ghost for the first time isn't told of it.
        CLUSTER_TEST_KEEP_BUILD=1: `build_on` as soon as the ghost was built once more, and a block in the lost one's
        place: the same, another kind, a bigger one. The players still have the old block there. armor, gyro or tank
        instead of the 1 is that kind each time.
        """
        builds = os.environ.get("CLUSTER_TEST_KEEP_BUILD")
        self.sit()
        self.pin(self.ship["grid"], N1)
        self.follow(A, N1)
        x, y, z = self.ship["at"]
        # The same station and the same loss in every round (SE-3203).
        whole = self.node(
            N2,
            f"/keep-view-spawn?x={x}&y={y + 90}&z={z}&name=shrunk&static=true",
            "POST",
        )["grid"]
        self.pin(whole, N2)
        for client in (A, B):
            wait_until(
                lambda: whole in self.probes[client].grids(),
                60,
                f"{client % 10} shows the station",
            )
        armor = f"/keep-view-armor?grid={whole}&on="
        feed = self.bench.cluster.handover_config
        for number in range(int(os.environ.get("CLUSTER_TEST_KEEP_ROUNDS") or 4)):
            self.node(N2, armor + "false", "POST")
            self.node(N2, armor + "true", "POST")
            time.sleep(2)
            # A ghost doesn't show what was built since.
            self.node(N1, f"/keep-view-refresh?grid={whole}", "POST")
            time.sleep(8)
            before = self.node(N1, "/unit-flips")["idGhostsRefreshed"]
            feed({"ghost.damageFeed": "false"})
            time.sleep(1)
            self.node(N2, armor + "false&served=0", "POST")
            self.node(N1, f"/keep-view-refresh?grid={whole}", "POST")
            time.sleep(1)
            feed({"ghost.damageFeed": "true"})
            again = bool(
                _poll(
                    lambda: self.node(N1, "/unit-flips")["idGhostsRefreshed"] > before,
                    15,
                )
            )
            built, unlike = True, {}
            if builds:
                end = self.build_on(whole)
                kinds = ("armor", "gyro", "tank")
                kind = builds if builds in kinds else kinds[number % 3]
                self.node(N2, f"{armor}true&kind={kind}", "POST")
                time.sleep(3)
                built = end()
            time.sleep(8)  # What is only gone goes 5 s after the ghost.
            if builds:
                unlike = self.alike(whole)
            has = self.grids(N2)[whole]["blocks"]
            sees: dict[str, int] = {}

            def right() -> bool:
                for client in (A, B):
                    sees["AB"[client == B]] = len(self.probes[client].state(whole))
                return set(sees.values()) == {has}

            _poll(right, 20, interval=1)
            off = {
                "AB"[client == B]: self.probes[client].unseen(whole, set())[whole]
                for client in (A, B)
            }
            row = {"again": again, "node-2": has, "clients": sees, "unseen": off}
            if builds:
                row |= {"kind": kind, "built": built, "unlike": unlike}
            print("SHRUNK " + json.dumps(row), flush=True)
            for name, right in (
                ("node-1 built its ghost again", again),
                ("the players see the blocks it has", set(sees.values()) == {has}),
                ("it stays on the screen", not any(off.values())),
                (
                    "players and ghost have the blocks built meanwhile",
                    built and not unlike,
                ),
            ):
                self.bench.check(f"shrunk {number + 1}: {name}", right, json.dumps(row))

    def new_texts(self, label: str) -> None:
        """New text on up to three text panels of every grid of A's node: A has to show it. Another node's grid gets its
        texts later. First the panels whose component A has without the block: these can stay as they are, a known fault
        (DEAD_PANELS), and are only counted."""
        loose = [row[1] for row in self.loose_rows if row[1]]
        blocks, asked, node = "_".join(map(str, loose)), {}, self.session(A)
        there = {id: row["ghost"] for id, row in self.grids(node).items()}
        for grid in (g for g in self.probes[A].grids() if there.get(g) is False):
            found = _try(
                self.node,
                node,
                f"/keep-view-texts?grid={grid}&what=panels&blocks={blocks}&text={label}",
                "POST",
            )
            if found:
                asked[grid] = found
        written = {int(block) for found in asked.values() for block in found}
        bad: dict[str, str | None] = {}

        def forget() -> None:
            """Forgets what no longer exists: single blocks drift among the pieces and can break."""
            here = self.grids(node)
            for grid in asked.keys() - self.probes[A].grids() - here.keys():
                print(f"GONE {grid} from {node} as well", flush=True)
                del asked[grid]

        def right() -> bool:
            bad.clear()
            forget()
            for grid, found in asked.items():
                theirs = self.shown(A, grid=grid) or {}
                for block, at in found.items():
                    if (text := theirs.get(f"drawn@{at}")) != label:
                        bad[block] = text
            return not bad

        known, begun = set(map(str, loose)) if KNOWN else set(), time.time()
        # Up to a minute: right after a node change a big station's updates are still on their way. Not for the known ones.
        _poll(lambda: right() or not (set(bad) - known), 60, interval=1)
        seconds = time.time() - begun
        time.sleep(max(0, 20 - seconds) if bad else 0)
        right()
        row = {
            "after": label,
            "grids": len(asked),
            "panels": len(written),
            "without their component": len(written & set(loose)),
            "after seconds": round(seconds),
            "dead": len(dead := sorted(set(bad) & known)),
            "such as": dead[:3],
            "bad": {block: text for block, text in bad.items() if block not in known},
        }
        print("PANELS " + json.dumps(row), flush=True)
        for block in [*row["such as"], *row["bad"]][:1]:
            print(
                "DEAD " + json.dumps([r for r in self.loose_rows if str(r[1]) == block])
            )
            self.trace(block)
        self.bench.check(
            f"leftovers, {label}: A shows the new text of the panels",
            bool(written) and not row["bad"],
            json.dumps(row) + (f" known: {DEAD_PANELS}" if row["dead"] else ""),
        )
        # The switch is the block's own, the text its component's.
        # A change that A never got is made once more: does it get the next one?
        steps, twice = [False, True], False
        while steps:
            on = steps.pop(0)
            sent = time.strftime("%H:%M:%S", time.gmtime())
            for grid, found in asked.items():
                path = f"/keep-view-texts?grid={grid}&what=switch&blocks={'_'.join(found)}&text={on}"
                _try(self.node, node, path, "POST")
            wrong: list[str] = []

            def switched() -> bool:
                forget()
                theirs = {grid: self.probes[A].state(grid) for grid in asked}
                wrong[:] = [
                    block
                    for grid, found in asked.items()
                    for block, at in found.items()
                    if block not in known
                    and (theirs[grid].get(at) or "|" * 6).split("|")[3] != str(on)
                ]
                return not wrong

            begun = time.time()
            _poll(switched, 60, interval=1)
            # A drifting piece can hit something: a panel that its node doesn't have either is no panel of A's to switch.
            gone = []
            for grid, found in asked.items():
                if missed := {
                    block: at for block, at in found.items() if block in wrong
                }:
                    here = _try(self.node, node, f"/keep-view-state?grid={grid}")
                    left = here and here.get("blocks", {})
                    gone += [b for b, at in missed.items() if here and at not in left]
            wrong = [block for block in wrong if block not in gone]
            off = self.pieces & set(asked)
            row = {
                "panels": len(written - set(map(int, known))),
                "on pieces": sum(len(asked[grid]) for grid in off),
                "after seconds": round(time.time() - begun),
                "wrong": wrong,
                "gone on the node": gone,
            }
            print(f"SWITCH {label} {on} {json.dumps(row)}", flush=True)
            if wrong and not on and not twice:
                steps, twice = [True, False, True], True
            if wrong:
                # Did the change go out, and does A have the block's object?
                self.strays(A)
            early = {}
            for block in wrong:
                loose = [r for r in self.loose_rows if str(r[1]) == block]
                print(f"UNSEEN {block} sent {sent} UTC, loose {json.dumps(loose)}")
                early[block] = self.early_answer(self.trace(block), block, sent)
            lost = bool(early) and all(early.values()) and not early_answer_fixed()
            self.bench.check(
                f"leftovers, {label}: A sees the panels switched {'on' if on else 'off'}",
                not wrong or lost,
                json.dumps(row | {"answers": early} if early else row)
                + (f" known: {EARLY_ANSWER}" if lost else ""),
            )

    def early_answer(self, trace: list[str], block: str, since: str) -> str | None:
        """The last sending of the block's values to A since then (UTC), when it counts as arrived sooner than an answer can
        come back over A's connection; None when nothing says so."""
        there, jitter = (
            int(os.environ.get(f"CLUSTER_MR_{name}_MS") or 0)
            for name in ("DELAY", "JITTER")
        )
        rows = [
            (datetime.strptime(line.split()[1], "%H:%M:%S.%f"), line)
            for line in trace
            if f" client={A} " in line
            and f" entity={block} " in line
            and " values " in line
            and line.split()[1] >= since
        ]
        if len(rows) < 2 or " values sent " not in rows[-2][1]:
            return None
        ms = (rows[-1][0] - rows[-2][0]).total_seconds() * 1000
        came = " values arrived " in rows[-1][1] and " True" in rows[-1][1]
        early = came and ms < 2 * (there - jitter)
        return f"{ms:.0f} ms, {rows[-1][1]}" if early else None

    def trace(self, block: str | int) -> list[str]:
        """What the nodes sent of this panel or cockpit and its grids, and what the clients confirmed (UTC); returns the
        lines of A's node."""
        lines, near = [], self.session(A)
        for name in (N1, N2):
            for line in (
                _try(self.node, name, f"/replication-trace?block={block}") or []
            ):
                print(f"TRACE {name} {line}", flush=True)
                if name == near:
                    lines.append(f"{name} {line}")
        return lines

    def block_waits(self, label: str) -> None:
        """How long after a piece that broke off A had its blocks' objects, by the confirmations at A's nodes: until the
        block's create went out, from then until A confirmed it, and both together."""
        for name in (N1, N2):
            waits = _try(self.node, name, f"/replication-waits?client={A}") or {}
            pairs = [
                one
                for grid, found in waits.items()
                if int(grid) in self.pieces
                for one in found
            ]
            if pairs:
                row = {"after": label, "node": name, "blocks": len(pairs)}
                for what, ms in (
                    ("piece ready to create sent", sorted(a for a, _ in pairs)),
                    ("create sent to block ready", sorted(b for _, b in pairs)),
                    ("piece ready to block ready", sorted(a + b for a, b in pairs)),
                ):
                    row[what] = {
                        "median": ms[len(ms) // 2],
                        "max": ms[-1],
                        "min": ms[0],
                    }
                print("WAITS " + json.dumps(row), flush=True)

    def leftovers(self) -> None:
        """Do components without a block go when A changes its node, does a new copy get their ids (both only counted), and
        does A show what a text panel gets then?"""
        ship = self.ship["grid"]
        for step in (None, N2, N1):
            if step:
                # What is left of the stations above drifts into the ship, and no node takes it over inside them.
                x, y, z = self.ship["at"]
                path = f"/keep-view-level?grid={ship}&x={x}&y={y}&z={z + 400}"

                def back() -> None:
                    put = self.node(self.owner(ship), path, "POST")
                    print(f"LEVEL {json.dumps(put)}", flush=True)

                back()
                time.sleep(3)
                try:
                    self.leg("leftovers", ship, step)
                except ClusterError:
                    back()  # says where the ship was
                    raise
            time.sleep(10)
            left = self.strays(A) or {}
            text = "".join(
                p.read_text(errors="replace")
                for p in self.bench.clients[A].game_logs()
                if p.stat().st_mtime > self.begun
            )
            row = {
                "after": step or "loading",
                "left": len(left),
                "types": Counter(left.values()),
                **self.loose.get(A, {}),
                "ids refused": text.count("Replicated object already exists"),
                "components waited": sum(
                    (
                        (_try(self.node, name, "/keep-view") or {}).get("counters")
                        or {}
                    ).get(counter, 0)
                    for name in (N1, N2)
                    for counter in ("componentsWaited", "partsWaited")
                ),
            }
            print("LEFTOVERS " + json.dumps(row), flush=True)
            if not KNOWN:
                self.bench.check(
                    f"leftovers, {step or 'loading'}: every block and component at A belongs to what is there",
                    not self.loose_rows and not self.stale,
                    json.dumps(row),
                )
            self.block_waits(step or "loading")
            self.new_texts(step or "loading")

    def loading(self) -> None:
        """A is on node-1 and is still being sent that node's ghost of a big station when the station falls apart on
        node-2. The test holds the data back until A has the parts. The game refuses a grid whole when one entity id
        in it is taken, and the client says all the same that it has it. In the round after these all the data is out and
        A's client stands still, so it builds the old copy after the station fell apart. In the last round nothing is held
        back, and the station loses two more rows of its slabs again and again: A has to show it before that ends.
        CLUSTER_TEST_KEEP_SPLIT_EXTRA: how many blocks the slabs have.
        CLUSTER_TEST_KEEP_ROUNDS: how many rounds of the first kind, -1: only the last round.
        CLUSTER_TEST_KEEP_BREAKS: how often it breaks in the last one, up to 12, and after how many ms each time: "12:500".
        """
        bench = self.bench
        self.sit()
        self.pin(self.ship["grid"], N1)
        self.follow(A, N1)
        x, y, z = self.ship["at"]
        extra = os.environ.get("CLUSTER_TEST_KEEP_SPLIT_EXTRA") or "6000"
        probe = self.probes[A]

        def again() -> int:
            counters = self.node(N1, "/keep-view").get("counters") or {}
            return counters.get("loadsAgain", 0)

        def station(number: int) -> int:
            return self.node(
                N2,
                f"/keep-view-spawn?x={x}&y={y + 150 + 60 * number}&z={z}&name=loading{number}&static=true"
                f"&extra={extra}",
                "POST",
            )["grid"]

        def change() -> None:
            self.step += 1
            path = f"/keep-view-change?grid={whole}&step={self.step}"
            self.node(N2, path, "POST")

        def pieces(known: set[int]) -> dict[int, int]:
            # The game spawns NPC ships in between.
            return {
                grid: row["blocks"]
                for grid, row in self.grids(N2).items()
                if grid not in known
                and not row["ghost"]
                and row["name"].startswith(("loading", "Static Grid", "Large Grid"))
            }

        def shows(owned: dict[int, int]) -> dict[int, list[int]]:
            # Reads the events once: with 130 parts one look took 20 s otherwise, and missed what came in during it.
            sees: dict[int, int] = {}
            for event in probe.events():
                if event["e"] == "state":
                    sees[event["id"]] = len(event["blocks"])
                elif event["e"] == "grid-":
                    sees.pop(event["id"], None)
            return {
                g: [n, sees.get(g, 0)] for g, n in owned.items() if n != sees.get(g, 0)
            }

        rounds = int(os.environ.get("CLUSTER_TEST_KEEP_ROUNDS") or 3)
        for number in range(rounds + 1):
            still = number == rounds
            known, before = set(self.grids(N2)), again()
            whole = station(number)
            hold = f"/stream-test-hold?client={A}&entity={whole}"
            self.node(N1, hold + "&taken=true", "POST")
            try:
                change()
                waits = _poll(
                    lambda: self.node(N1, hold)["heldSends"] > 0, 60, interval=0.2
                )
                # Until node-1 is told of each change, it only compares the number of blocks and builds its ghost again.
                time.sleep(3)
                if still:
                    self.tell(A, "freeze", "8000")
                    time.sleep(0.5)
                    self.node(N1, "/stream-test-release", "POST")
                    time.sleep(2)
                change()
                wait_until(lambda: len(pieces(known)) >= 2, 60, "it fell apart", 0.1)
                time.sleep(1)  # the other parts of the same break
                # The slabs have terminals, whose entity ids the old copy has too; the small pieces don't.
                part = still or _poll(
                    lambda: set(pieces(known)) - {whole} <= set(probe.grids()), 60
                )
            finally:
                self.node(N1, "/stream-test-release", "POST")
            owned = pieces(known)
            self.pieces |= set(owned) - {whole}
            _poll(lambda: not shows(owned), 60, interval=1)
            row = {
                "station": whole,
                "held": bool(waits),
                "parts first": bool(part),
                "owned": owned,
                "wrong": shows(owned),
                "again": again() - before,
            }
            print("LOADING " + json.dumps(row), flush=True)
            for name, right in (
                (
                    (
                        "A had all the data when it fell apart"
                        if still
                        else "A got the parts before the station's old copy"
                    ),
                    waits and (row["again"] == 0 if still else part),
                ),
                ("A shows the station and its parts", not row["wrong"]),
            ):
                bench.check(
                    f"loading {number + 1}: {name}", bool(right), json.dumps(row)
                )

        times, ms = map(
            int, (os.environ.get("CLUSTER_TEST_KEEP_BREAKS") or "12:500").split(":")
        )
        known, before = set(self.grids(N2)), again()
        whole = station(rounds + 1)
        wait_until(lambda: whole in self.grids(N1), 60, "node-1 shows it", 0.05)
        start = time.time()
        self.node(N2, f"/keep-view-break?grid={whole}&times={times}&ms={ms}", "POST")
        time.sleep(times * ms / 1000)
        end = time.time()
        last: dict = {}

        def shown() -> bool:  # a torn panel can fall off later still
            last["owned"] = pieces(known)
            last["wrong"] = shows(last["owned"])
            return len(last["owned"]) > 1 and not last["wrong"]

        _poll(shown, 60, interval=1)
        self.pieces |= set(last["owned"]) - {whole}
        seen = [
            round(r["t"] / 1000 - start, 1)
            for r in probe.events()
            if r["e"] == "grid+" and r["id"] == whole
        ]
        row = {
            "station": whole,
            "breaks": [times, ms],
            "for": round(end - start, 1),
            "shown after": seen,
            "parts": len(last["owned"]) - 1,
            "wrong": last["wrong"],
            "again": again() - before,
        }
        print("LOADING " + json.dumps(row), flush=True)
        for name, right in (
            ("it fell apart", row["parts"] > 0),
            (
                "A shows it before it stops falling apart",
                seen and seen[0] < end - start,
            ),
            ("A shows the station and its parts", not row["wrong"]),
        ):
            bench.check(f"loading, breaking on: {name}", bool(right), json.dumps(row))

    def fresh(self) -> None:
        """SE-3200: A has a new grid of 6,000 blocks on its screen and changes its node, but the node it leaves hasn't heard
        yet that A has loaded it. It stays on A's screen, is right on the new node, and A sees a block of it switched there.
        The probe holds A's confirmations back, so each round makes the case, whatever the delay. CLUSTER_TEST_KEEP_FRESH
        lists the rounds: how many seconds after its node wrote A's view A confirms the grid (0: on the way between the
        nodes, 2: on the new node), and in front of them
          back  A goes back at once, and confirms so long after it has left node-2
          seat  A sits in the new grid and changes the node with it
          seatlate  as seat, but A confirms the cockpit 3 s after all the rest (SE-3260): A sits down then, and can get up
          seatmute  A sits in it and never confirms it: the grid goes from under A and comes again
          late  A confirms at once, but node-1 doesn't get to it: node-2 has to know it from the relay
          early  A sits in it before A has it, as after a respawn in a ship
          hold  A gets nothing of the grid before the change
          mute  A never confirms it: the node sends it again, once
          freeze  node-1 stands still for 16 s from the change on, and A confirms at its start
          relay  gateway-rs is killed while A changes its node (main relay only): A joins again, and nothing is left of the change
          free  nothing is held back: A starts to change its node so long after the grid appeared, while it is still loading it
        """
        bench, rows, ship = self.bench, [], self.ship["grid"]
        x, y, z = self.ship["at"]
        rounds = os.environ.get("CLUSTER_TEST_KEEP_FRESH") or (
            "0,0.3,2,late0,back0,back0.5,seat0,seat2,hold0,mute0,freeze0,relay0"
        )
        extra = int(os.environ.get("CLUSTER_TEST_KEEP_FRESH_EXTRA") or 6000)
        probe = self.probes[A]
        rounds = rounds.split(",")

        def gave_up() -> int:
            given_up = f"kept_view_not_confirmed client={A} "
            return sum(len(_lines(bench, node, given_up)) for node in (N1, N2))

        for number, text in enumerate(rounds):
            how, after = re.fullmatch(r"([a-z]*)([\d.]+)", text).groups()
            before = gave_up()
            if os.environ.get("CLUSTER_TEST_KEEP_LOSE") == "1":
                # The checks at the end have to find that. Each round: "relay" starts A anew.
                self.tell(A, "lose", "1")
            mute = how.endswith("mute")
            aboard = how.startswith(("seat", "early"))
            self.sit()
            if self.owner(ship) != N1:
                self.pin(ship, N1)
            self.follow(A, N1)
            self.hamper(A, "slow")
            time.sleep(5)
            opened = r"kept_view_ready client=%d open=[1-9]|unconfirmed=[1-9]" % A
            leaves = r"kept_view_leave client=%d " % A
            known = {node: len(_lines(bench, node, opened)) for node in (N1, N2)}
            if how == "late":
                self.node(N1, "/keep-view-ready?handled=false", "POST")
            elif how not in ("hold", "free"):
                self.tell(A, "mute", "1")
                time.sleep(0.5)
            made = self.node(
                N1,
                f"/keep-view-spawn?x={x}&y={y + 90 + 60 * number}&z={z}&name=fresh{number}"
                f"&static={str(not aboard).lower()}&extra={extra}",
                "POST",
            )
            grid, start = made["grid"], time.time()
            unit = ship
            if how == "hold":
                self.node(N1, f"/stream-test-hold?client={A}&entity={grid}", "POST")
            elif how == "free":
                time.sleep(float(after))
            elif how != "early":
                wait_until(lambda: grid in probe.grids(), 60, "A shows the grid", 0.1)
                time.sleep(2)  # its blocks
            if aboard:
                unit = grid
                wait_until(
                    lambda: _try(self.owner, grid) == N1, 30, "it is a unit", 0.05
                )
                self.seat(A, made["blocks"]["seat"])
                time.sleep(1)
            if how == "freeze":
                self.node(N1, "/test-game-thread-hitch?ms=16000", "POST")
                time.sleep(0.2)
                self.tell(A, "mute", "0")

            def pin(target: str) -> None:
                bench.cluster.post(f"/registry/units/pin?unit={unit}&node={target}")

            def leave(source: str) -> None:
                left = len(_lines(bench, source, leaves))
                if source == N1:
                    pin(N2)
                wait_until(
                    lambda: len(_lines(bench, source, leaves)) > left,
                    60,
                    f"{source} has written A's view",
                    0.02,
                )

            leave(N1)
            if how == "relay":
                self.relay_restart()
            if how == "back":
                pin(N1)
                # The Gateway decides about a unit every 10 s at most, and node-2 gives up on the confirmation after 10 s.
                # A pause of the client doesn't count for node-2, so A is back in time.
                wait_until(lambda: self.session(A) == N2, 30, "A is on node-2", 0.1)
                self.tell(A, "freeze", "4000")
                leave(N2)
            if how not in ("hold", "late", "freeze", "relay", "free") and not mute:
                time.sleep(float(after))
                self.tell(A, "mute", "0 3000" if how == "seatlate" else "0")
            if mute:
                self.tell(A, "mute", "2")
            if how == "hold":
                self.node(N1, "/stream-test-release", "POST")
            node = N1 if how == "back" else self.session(A) if how == "relay" else N2
            counts: dict = {}

            def right() -> bool:
                has = self.grids(node).get(grid, {}).get("blocks", "no grid")
                sees = len(probe.state(grid)) if grid in probe.grids() else "no grid"
                counts.update({"node": has, "client": sees})
                return has == sees != "no grid"

            if how != "relay":
                wait_until(lambda: self.session(A) == node, 90, f"A is on {node}", 0.1)
            self.hamper(A, "freeze")  # with all the states still under way
            if how == "late":
                self.node(N1, "/keep-view-ready?handled=true", "POST")
            if mute:
                time.sleep(15)  # it is on the screen until the node gives up
            _poll(right, 60, interval=1)
            time.sleep(12)
            seen = [
                (row["e"], row["t"])
                for row in probe.events()
                if row.get("id") == grid and row["e"] in ("grid+", "grid-")
            ]
            off = [
                round(back - gone)
                for (kind, gone), (_, back) in zip(seen, seen[1:])
                if kind == "grid-"
            ]
            row = {
                "round": text,
                "grid": grid,
                # A had it open at the change: without that the round shows nothing.
                "open": any(
                    len(_lines(bench, node, opened)) > count
                    for node, count in known.items()
                ),
                "right": right(),
                **counts,
                "shown": sum(kind == "grid+" for kind, _ in seen),
                "offMs": off,
                "gone": bool(seen) and seen[-1][0] == "grid-",
                "firstAfterMs": round(seen[0][1] - start * 1000) if seen else None,
            }
            if aboard:
                row["sits"] = self.state(A)
                self.feels(A, f"fresh {text}")
                if how == "seatlate":
                    said = [r["t"] for r in probe.events() if r["e"] == "seats"]
                    body = self.body(A)["Character"]
                    row["seatAfterMs"] = (
                        round(said[-1] - start * 1000) if said else None
                    )
                    bench.apis[A].character_use()
                    row["getsUp"] = _poll(
                        lambda: self.state(A) != "sitting"
                        and not next(
                            r["seat"]
                            for rows in self.bodies(node).values()
                            for r in rows
                            if r["id"] == body
                        ),
                        5,
                        interval=0.5,
                    )
            else:
                self.pin(grid, node)
                # Far away it comes after what else the node has to say about this and all other grids since the change.
                switched = time.time()
                row["deaf"] = self.deaf({grid}, node, 120)
                row["switchSeconds"] = round(time.time() - switched, 1)
            print("FRESH " + json.dumps(row), flush=True)
            if (
                how == "free"
            ):  # The next grid comes later the more of them the client has.
                self.node(N1, f"/test-close-entity?entity={grid}", "POST")
            # If the change back takes even longer, node-2 has given up on the confirmation that the test holds back, and
            # sends the grid again as in the round "mute".
            if how == "back" and row["offMs"] and gave_up() > before:
                if rounds.count(text) < 8:
                    rounds.append(text)
                # A client keeps up to 60,000 objects at a node change (KeptView.MaxReplicables), about 16 of these grids.
                self.node(N1, f"/test-close-entity?entity={grid}", "POST")
                continue
            rows.append(row)
        bench.record("fresh", rows)
        bench.check(
            "fresh: each round could be made",
            {row["round"] for row in rows} == set(rounds),
            str(rounds),
        )
        for row in rows:
            text = row["round"]
            bench.check(
                f"fresh {text}: A shows the grid as its node has it, and sees a block switched",
                row["right"] and not row.get("deaf"),
                json.dumps(row),
            )
            if not text.startswith(("hold", "freeze", "relay", "free")):
                bench.check(
                    f"fresh {text}: A had not confirmed the grid when it left",
                    row["open"],
                    json.dumps(row),
                )
            if text.startswith("back") and "switchSeconds" in row:
                # SE-3226: 1 to 7 s between Europe and Australia; it was 20 to 60 s once three grids were there.
                bench.check(
                    f"fresh {text}: the switched block changes within 15 s",
                    row["switchSeconds"] <= 15,
                    json.dumps(row),
                )
            again = 1 if "mute" in text else 0
            if text.startswith(
                "free"
            ):  # A may leave before it has all of it: then it comes again.
                continue
            bench.check(
                f"fresh {text}: the grid "
                + ("comes once more" if again else "stays on the screen"),
                row["shown"] == 1 + again and len(row["offMs"]) == again,
                json.dumps(row),
            )
            if "sits" in row:
                bench.check(
                    f"fresh {text}: A sits in it",
                    row["sits"] == "sitting",
                    json.dumps(row),
                )
            if "getsUp" in row:
                bench.check(
                    f"fresh {text}: A confirmed the cockpit late, and gets up with one press of the key",
                    (row["seatAfterMs"] or 0) > 0 and row["getsUp"],
                    json.dumps(row),
                )

    def pilot_first(self) -> None:
        """SE-3341: B sits in a ship on node-2. Node-1 has sent A the body of B, but nothing of the ship yet, as in the
        first second after a login; the test holds the ship back. Then A changes to node-2. Nothing of node-1's copy of B
        may stay at A, and A sees the ship and B in it."""
        ship, probe = self.ship["grid"], self.probes[A]
        self.sit()
        if self.owner(ship) != N1:
            self.pin(ship, N1)
        self.follow(A, N1)
        time.sleep(5)
        x, y, z = self.ship["at"]
        made = self.node(
            N2,
            f"/keep-view-spawn?x={x}&y={y + 90}&z={z}&name=pilotfirst&static=true&extra=2000",
            "POST",
        )
        grid, seat = made["grid"], made["blocks"]["seat"]
        hold = f"/stream-test-hold?client={A}&entity={grid}"
        self.node(N1, hold, "POST")
        state: dict = {}

        def again() -> int:
            """Objects of node-2 that A refused, because it still had node-1's under the same ids."""
            return sum(
                p.read_text(errors="replace").count("Replicated object already exists")
                for p in self.bench.clients[A].game_logs()
                if p.stat().st_mtime > self.begun
            )

        def body_first() -> bool:
            there = [
                r["id"]
                for rows in self.bodies(N1).values()
                for r in rows
                if r["seat"] == seat
            ]
            if there:
                state.update(self.node(N1, f"{hold}&character={there[0]}"))
            body, held = state.get("character") or {}, state.get("grid") or {}
            return bool(
                body.get("inView") and not body["pending"] and held.get("pending")
            )

        try:
            wait_until(lambda: grid in self.grids(N1), 60, "node-1 shows the ship", 0.1)
            self.node(N2, f"/keep-view-seat?client={B}&block={seat}", "POST")
            first = bool(_poll(body_first, 30, interval=0.2))
            shown = grid in probe.grids()
            refused = again()
            # No leg(): a ship that is new at A in the middle of one has no sounds from before to go on.
            self.pin(ship, N2)
            self.follow(A, N2)
            _poll(lambda: grid in probe.grids(), 60)
            time.sleep(12)  # longer than flip.keepViewSeconds
        finally:
            self.node(N1, "/stream-test-release", "POST")
        found: list = []

        def none() -> bool:
            found.append(self.strays(A))
            return found[-1] == {}

        clean = bool(_poll(none, 15))
        left = Counter((found[-1] or {}).values())
        state.pop("characterSubtree", None)
        row = {
            "ship": grid,
            "left": left,
            "refused": again() - refused,
            "before": state,
            "sees": grid in probe.grids(),
        }
        print("PILOTFIRST " + json.dumps(row), flush=True)
        for name, right in (
            ("A had the pilot and not the ship", first and not shown),
            (
                "nothing of the node A left is still at A",
                clean and not row["refused"],
            ),
            ("A sees the ship", row["sees"]),
        ):
            self.bench.check(f"pilot first: {name}", right, json.dumps(row)[:600])
        self.stand(B, self.rest["grid"], z=0.5)

    def loose_body(self) -> None:
        """A sits in a ship of node-2. B is on node-1, which has just built its copy of that ship with a stand-in for A in
        the seat. B's game gets the small body before the ship, and B changes to node-2 then: the ship is taken from B,
        and the body has to go as well. The test holds the ship's data back for B, so each round makes the case.
        CLUSTER_TEST_KEEP_ROUNDS: how many rounds."""
        bench, rows = self.bench, []
        ship, rest, probe = self.ship["grid"], self.rest["grid"], self.probes[B]
        x, y, z = self.ship["at"]
        leaves = f"kept_view_leave client={B} "
        for number in range(int(os.environ.get("CLUSTER_TEST_KEEP_ROUNDS", 3))):
            self.sit()
            if self.owner(ship) != N2:
                self.pin(ship, N2)
            self.follow(A, N2)
            if self.owner(rest) != N1:
                self.pin(rest, N1)
            self.follow(B, N1)
            time.sleep(5)
            had = set(self.strays(B) or {})
            made = self.node(
                N2,
                f"/keep-view-spawn?x={x}&y={y + 90 + 40 * number}&z={z}&name=loose{number}",
                "POST",
            )
            grid = made["grid"]
            self.node(N1, f"/stream-test-hold?client={B}&entity={grid}", "POST")
            wait_until(lambda: self.owner(grid) == N2, 30, "it is a unit", 0.05)
            # The stock game's HUD throws when its player sits in a grid that it is still building.
            wait_until(lambda: grid in self.probes[A].grids(), 30, "A has the ship")
            time.sleep(1)
            before = {entity for entity, _, _ in self.figures(B)}
            begun, seat = time.time() * 1000, made["blocks"]["seat"]
            body = self.node(N2, f"/keep-view-seat?client={A}&block={seat}", "POST")
            came = _poll(
                lambda: [
                    entity
                    for entity, _, sits in self.figures(B)
                    if entity not in before | {body["body"]} and not sits
                ],
                30,
                interval=0.05,
            )
            took = round(time.time() * 1000 - begun)
            time.sleep(1.5)  # B confirms it, and it sits down on node-1
            left = len(_lines(bench, N1, leaves))
            bench.cluster.post(f"/registry/units/pin?unit={rest}&node={N2}")
            wait_until(
                lambda: len(_lines(bench, N1, leaves)) > left,
                60,
                "node-1 has written B's view",
                0.02,
            )
            had_ship = grid in probe.grids()
            self.node(N1, "/stream-test-release", "POST")
            wait_until(lambda: self.session(B) == N2, 60, "B is on node-2", 0.1)
            wait_until(lambda: grid in probe.grids(), 60, "B shows the ship", 0.1)
            time.sleep(5)
            _poll(lambda: self.strays(B) == {}, 15)
            stray = {k: v for k, v in (self.strays(B) or {}).items() if k not in had}
            shown = [each for each in self.figures(B) if each[0] not in before]
            row = {
                "round": number,
                "standIn": came[0] if came else None,
                "standInMs": took if came else None,
                "hadShip": had_ship,
                "left": len(stray),
                "types": Counter(stray.values()),
                # What came to B's screen in this round and is still there: [entity, identity, whether it sits]
                "shown": shown,
            }
            print("LOOSEBODY " + json.dumps(row), flush=True)
            rows.append(row)
            bench.check(
                f"loose body {number}: B had the body and not the ship when it left",
                bool(came) and not had_ship,
                json.dumps(row),
            )
            bench.check(
                f"loose body {number}: no body stays on B's screen when its ship goes",
                not stray and [sits for _, _, sits in shown].count(False) == 0,
                json.dumps(row),
            )
        bench.record("loose_body", rows)

    def figures(self, client: int) -> list[list]:
        """The bodies on the client's screen besides its own: [entity, identity, whether it sits]."""
        probe, asked = self.probes[client], time.time() * 1000
        Path(f"{probe.path}.ids").write_text("0")
        rows = _poll(
            lambda: [
                row["rows"]
                for row in probe.events()
                if row["e"] == "figures" and row["t"] >= asked
            ],
            10,
            interval=0.05,
        )
        return rows[-1] if rows else []

    def relay_restart(self) -> None:
        """Kills gateway-rs (its loop starts it again) and has A join anew, with an empty probe file."""
        bench = self.bench
        old = [
            pid
            for pid in bench.cluster.gateway_rs_pids()
            if Path(f"/proc/{pid}/comm").read_text().strip() == "gateway-rs"
        ]
        bench.check("gateway-rs is found", len(old) == 1, str(old))
        for pid in old:
            os.kill(pid, signal.SIGKILL)
        self.killed.append(time.time() * 1000)
        bench.kill_client(A)
        wait_until(
            lambda: not _session_of(bench, A), 60, "A's session ends with the relay"
        )
        self.emptied += [
            row
            for row in self.probes[A].events()
            if row["e"] in ("replicables", "grid+")
        ]
        self.probes[A].path.unlink(missing_ok=True)
        bench.start_client(A, 24158 + self.clients.index(A), dev_plugins=(PROBE,))
        bench.wait_spawned(A)
        wait_until(lambda: self.session(A), 60, "A is back")

    def deaf(self, grids: set[int], node: str = N2, seconds: int = 20) -> list[int]:
        """The grids of the node on which A doesn't see a block switched: its copy of the block can hang on nothing."""
        waiting: dict[int, tuple[str, str]] = {}
        for grid in grids:
            for cell, was in self.probes[A].state(grid).items():
                if "Battery" in was:
                    on = was.split("|")[3] != "True"
                    x, y, z = cell.split(",")
                    path = f"/keep-view-switch?grid={grid}&x={x}&y={y}&z={z}&on={on}"
                    self.node(node, path, "POST")
                    waiting[grid] = cell, str(on)
                    break

        def seen() -> bool:
            for grid, (cell, on) in list(waiting.items()):
                if self.probes[A].state(grid)[cell].split("|")[3] == on:
                    del waiting[grid]
            return not waiting

        _poll(seen, seconds, interval=1)
        return sorted(waiting)

    def not_once(self, owned: dict[int, int], nodes: list[str]) -> dict:
        """The parts that not exactly one node simulates, or one with another number of blocks: a part can be gone
        altogether. One that is on its way gets the time to arrive."""
        wrong: dict = {}

        def once() -> bool:
            grids = {name: self.grids(name) for name in nodes}
            wrong.clear()
            for part, blocks in owned.items():
                found = {
                    name: rows[part]["blocks"]
                    for name, rows in grids.items()
                    if part in rows and not rows[part]["ghost"]
                }
                if list(found.values()) != [blocks]:
                    wrong[part] = {"blocks": blocks, "found": found}
            return not wrong

        _poll(once, 20, interval=0.5)
        return dict(wrong)

    def no_trash(self) -> None:
        """The game's trash collector takes the parts with few blocks after a while, which looks like a lost part."""
        route, nodes = "/admin-sync-trash", (N1, N2, "wa-1")
        now = self.node(N1, route)
        self.node(
            N1,
            f"{route}-upload?enable=false&blockCount={now['BlockCountThreshold']}"
            f"&voxelAge={now['VoxelAgeThreshold']}",
            "POST",
        )
        wait_until(
            lambda: not any(
                self.node(name, route)["TrashRemovalEnabled"] for name in nodes
            ),
            20,
            "the trash collector is off on all nodes",
        )

    def leaving(self) -> None:
        """SE-3116: a part splits off the ship in the frame the target starts it, so the ghost it left behind has more
        blocks than the ship while A still sits in it. The node fetches it again only once A is gone: A keeps the seat
        and the controls, and then the ghost gets right."""
        ship = self.ship["grid"]
        self.sit()
        self.shed(ship)
        for source, target in ((N1, N2), (N2, N1), (N1, N2), (N2, N1)):
            self.change(ship)  # builds the block that will hang on nothing
            time.sleep(1)
            blocks = self.grids(source)[ship]["blocks"]
            self.node(
                target, f"/keep-view-start-cut?grid={ship}&step={self.step}", "POST"
            )
            leg = self.leg("leaving", ship, target)
            body, counts = self.body(A), {}

            def right() -> bool:
                counts.update(
                    {
                        name: self.grids(name).get(ship, {}).get("blocks", 0)
                        for name in (source, target)
                    }
                )
                return counts[source] <= counts[target]

            _poll(right, 20, interval=0.5)
            row = {
                "to": target,
                "before": blocks,
                "after": counts,
                "carrier": body.get("Carrier"),
                "steers": leg["clients"]["A"]["steers"],
            }
            print("LEAVING " + json.dumps(row), flush=True)
            self.bench.check(
                f"leaving: the ship lost the part at its start on {target}",
                counts[target] == blocks - 2,
                json.dumps(row),
            )
            self.bench.check(
                f"leaving: A keeps the seat and steers on {target}",
                row["steers"] and row["carrier"] == ship,
                json.dumps(row),
            )
            self.bench.check(
                f"leaving: the ghost on {source} has no block too many in the end",
                counts[source] <= counts[target],
                json.dumps(row),
            )

    def shed(self, grid: int) -> None:
        """A few blocks of the ships hang on nothing, and the first cut takes them off. They go before the test counts."""
        for on in ("false", "true"):
            self.node(N1, f"/keep-view-armor?grid={grid}&on={on}", "POST")
            time.sleep(1)

        def same() -> bool:
            one, two = (
                self.grids(name).get(grid, {}).get("blocks") for name in (N1, N2)
            )
            return two is not None and two == one

        wait_until(same, 60, "node-2 shows the ship without them")

    def lost_ghost(self, name: str, during=None) -> dict:
        """The ship goes from node-1 to node-2, where a part splits off at once; `during` runs as soon as node-2 has it.
        What node-1 shows of it afterwards, until that is right or gone."""
        ship = self.ship["grid"]
        self.shed(ship)
        self.change(ship)
        time.sleep(1)
        blocks = self.grids(N1)[ship]["blocks"]
        self.node(N2, f"/keep-view-start-cut?grid={ship}&step={self.step}", "POST")
        (
            self.pin(ship, N2)
            if not during
            else self.bench.cluster.post(f"/registry/units/pin?unit={ship}&node={N2}")
        )
        wait_until(
            lambda: _try(lambda: self.grids(N1)[ship]["ghost"]), 60, "it left", 0.02
        )
        start = time.time()
        if during:
            during()
        row: dict = {"before": blocks}

        def right() -> bool:
            there = _try(self.grids, N1)
            row["ghost"] = (
                None if there is None else there.get(ship, {}).get("blocks", 0)
            )
            here = _try(self.grids, N2) or {}
            row["ship"] = here.get(ship, {}).get("blocks", 0)
            sent = _try(self.node, N1, "/character-units") or {}
            row["sent"] = [r.get("client") for r in sent.get("sent") or []]
            return there is not None and row["ghost"] <= row["ship"] == blocks - 2

        _poll(right, 120, interval=0.5)
        row["s"] = round(time.time() - start, 1)
        print(f"{name.upper()} " + json.dumps(row), flush=True)
        self.bench.record(name, row)
        return row

    def offline(self) -> None:
        """SE-3116: B logged off in the ship's cryo chamber. The ship goes to node-2 and node-1 has to fetch its ghost
        again: B's body is on node-2, in its chamber and with all it carries, and nowhere on node-1.
        """
        cockpit, seats, who = self.both_seated()
        self.seat(B, seats["cryo"])
        time.sleep(3)
        self.bench.kill_client(B)
        self.logged_off.add(B)
        time.sleep(15)
        before = self.bodies(N1).get(who[B], [])
        row = self.lost_ghost("offline")
        time.sleep(5)
        after = {name: self.bodies(name).get(who[B], []) for name in (N1, N2)}
        detail = json.dumps({"before": before, "after": after, "ghost": row})
        print("LOGGED_OFF " + detail, flush=True)
        self.bench.check(
            "logged off: the ghost has no block too many in the end",
            row["ghost"] <= row["ship"],
            json.dumps(row),
        )
        self.bench.check(
            "logged off: one body, in its chamber on node-2, with all it carried",
            len(before) == 1
            and bool(before[0]["items"])
            and after == {N1: [], N2: before},
            detail,
        )

    def lost_gateway(self) -> None:
        """SE-3116: the Gateway dies in the moment the ship has gone, before it has moved A. The ghost on node-1 is right
        or gone a minute later, whatever the new Gateway knows of A."""
        self.sit()

        def restart() -> None:
            self.killed.append(time.time() * 1000)
            _kill_gateway(self.bench)
            self.bench.cluster.post("/resume")

        row = self.lost_ghost("lost_gateway", restart)
        self.bench.check(
            "lost gateway: the ghost has no block too many a minute later",
            row["ghost"] is not None and row["ghost"] <= row["ship"] and row["s"] < 100,
            json.dumps(row),
        )
        self.bench.check(
            "lost gateway: A steers again",
            bool(_poll(lambda: self.steers(A), 120, interval=1)),
            json.dumps(self.body(A)),
        )

    def dead_target(self) -> None:
        """SE-3116: node-2 dies right after it started the ship, while A still sits in the ghost on node-1. The ship
        goes on there, with A in its seat."""
        cockpit, ship = None, self.ship["grid"]
        self.sit()
        identity, before = next(
            (k, row)
            for k, rows in self.bodies(N1).items()
            for row in rows
            if row["grid"] == ship
        )
        self.bench.cluster.post(f"/registry/units/pin?unit={ship}&node={N2}")
        wait_until(
            lambda: _try(lambda: self.grids(N1)[ship]["ghost"]), 60, "it left", 0.02
        )
        start = time.time()
        self.bench.cluster.kill(slot=N2)
        back = _poll(
            lambda: _try(lambda: not self.grids(N1)[ship]["ghost"]), 240, interval=0.5
        )
        took = round(time.time() - start, 1)
        steers = bool(_poll(lambda: _try(self.steers, A), 60, interval=1))
        after = self.bodies(N1).get(identity, [])
        detail = json.dumps(
            {
                "back": back,
                "s": took,
                "steers": steers,
                "before": before,
                "after": after,
            }
        )
        print("DEAD_TARGET " + detail, flush=True)
        self.bench.check(
            "dead target: the ship is back on node-1 with A in its seat",
            bool(back) and steers and after == [before],
            detail,
        )

    def armor(self) -> None:
        """SE-3116: node-1 takes an armor block off its station and builds it again within a second, while node-2 fetches
        its ghost anew. B, who sees the ghost all the time, and A, who comes with a copy that has one block more than the
        ghost, show all blocks: on node-2, and once the owner's state is there."""
        grid = self.station["grid"]
        self.sit()

        def lacks(name: str) -> dict:
            row: dict = {}

            def none() -> bool:
                blocks = self.node(name, f"/keep-view-state?grid={grid}")["blocks"]
                for client in (A, B):
                    if self.session(client) == name:
                        shown = self.probes[client].state(grid)
                        row["AB"[client == B]] = {
                            "lacks": sorted(set(blocks) - set(shown)),
                            "tooMany": sorted(set(shown) - set(blocks)),
                        }
                return bool(row) and not any(any(r.values()) for r in row.values())

            _poll(none, 15, interval=1)
            return row

        self.change(grid)
        time.sleep(3)
        self.pin(self.ship["grid"], N2)
        self.follow(A, N2)
        time.sleep(3)
        self.node(N1, f"/keep-view-armor?grid={grid}&on=false", "POST")
        time.sleep(0.4)
        self.node(N2, f"/keep-view-refresh?grid={grid}", "POST")
        time.sleep(0.3)
        self.node(N1, f"/keep-view-armor?grid={grid}&on=true", "POST")
        time.sleep(3)
        without = self.grids(N2)[grid]["blocks"]
        self.node(N2, f"/keep-view-refresh?grid={grid}", "POST")
        time.sleep(3)
        blocks = [
            self.grids(N1)[grid]["blocks"],
            without,
            self.grids(N2)[grid]["blocks"],
        ]
        rows = {"at the ghost": lacks(N2)}
        self.pin(self.ship["grid"], N1)
        self.follow(A, N1)
        time.sleep(3)
        rows["A back at the owner"] = lacks(N1)
        self.pin(grid, N2)
        time.sleep(3)
        rows["B, now at the owner"] = lacks(N2)
        self.pin(grid, N1)
        print("ARMOR " + json.dumps({"blocks": blocks, **rows}), flush=True)
        self.bench.record("armor", {"blocks": blocks, **rows})
        self.bench.check(
            "armor: node-2's ghost has all blocks after the second fetch",
            blocks[2] == blocks[0],
            json.dumps(blocks),
        )
        for client in "AB":
            self.bench.check(
                f"armor: {client} shows all blocks, the one built again included",
                not any(any(row.get(client, {}).values()) for row in rows.values()),
                json.dumps(rows),
            )

    def taken(self) -> None:
        """SE-3116: a grid simulated on node-1 has the entity id of a block of node-2's station. node-1 refuses the
        station, which stays whole on node-2. Then node-2 closes and there is no other node: the station starts on node-1
        without that block, and the whole state is kept as a file."""
        bench = self.bench
        x, y, z = self.ship["at"]
        spot = f"x={x}&y={y + 90}&z={z}"
        made = self.node(
            N2, f"/keep-view-spawn?{spot}&name=taken&static=true&extra=600", "POST"
        )
        unit, light = made["grid"], made["blocks"]["light"]
        blocks = self.grids(N2)[unit]["blocks"]
        wait_until(lambda: self.owner(unit) == N2, 60, "the station is a unit")
        bench.cluster.post(f"/registry/units/pin?unit={unit}&node={N2}")
        spot = f"x={x + 60}&y={y + 90}&z={z}"
        taker = self.node(N1, f"/keep-view-take?block={light}&{spot}", "POST")["grid"]
        wait_until(lambda: self.owner(taker) == N1, 60, "the taker is a unit")
        bench.cluster.post(f"/registry/units/pin?unit={taker}&node={N1}")
        begin, seen = time.time(), []

        def look() -> dict:
            row = {"s": round(time.time() - begin, 1), "owner": self.owner(unit)}
            for name in (N1, N2):
                grids = _try(self.grids, name) or {}
                row |= {
                    f"{name} {what}": grids[grid]["blocks"]
                    for what, grid in (("station", unit), ("taker", taker))
                    if grid in grids and not grids[grid]["ghost"]
                }
            if not seen or {**row, "s": 0} != {**seen[-1], "s": 0}:
                seen.append(row)
                print("TAKEN " + json.dumps(row), flush=True)
            return row

        bench.cluster.post(f"/registry/units/pin?unit={unit}&node={N1}")
        while time.time() - begin < 60:
            look()
            time.sleep(0.5)
        bench.check(
            "taken: node-1 refuses the station for a minute, it stays whole on node-2",
            all(row.get(f"{N2} station") == blocks for row in seen)
            and not any(f"{N1} station" in row for row in seen),
            json.dumps(seen),
        )
        bench.cluster.post(f"/registry/units/pin?unit={unit}&node=")
        begin = time.time()
        bench.record(
            "recycle", bench.cluster.nodes_stop("recycle", N2, reason="SE-3116")
        )

        def over() -> bool:
            _try(bench.cluster.actualize_step)
            return f"{N1} station" in look()

        started = _poll(over, 600, interval=1)
        last = seen[-1]
        bench.check(
            "taken: node-2 closes, and the station starts on node-1 but for the taken block",
            bool(started) and last[f"{N1} station"] == blocks - 1,
            json.dumps(seen),
        )
        lines = _lines(bench, N1, rf"WARNING: unit {unit} starts without them")
        path = Path(lines[-1].rsplit(" in ", 1)[1].strip()) if lines else None
        kept = path.read_text().count("<MyObjectBuilder_CubeBlock") if path else 0
        bench.check(
            "taken: the whole station is kept in a file",
            kept == blocks,
            json.dumps({"blocks": blocks, "kept": kept, "lines": lines[-1:]}),
        )
        bench.record("taken", seen)

    def takebacks(self) -> None:
        """node-1 takes the ship back again and again, with a pilot and a passenger, while it speeds up and turns."""
        ship = self.ship["grid"]
        cockpit, seats, who = self.both_seated()
        want = {A: cockpit, B: seats["passenger"]}
        lost, apart, rows = [], [], []
        rounds = int(os.environ.get("CLUSTER_TEST_KEEP_ROUNDS", "2"))
        for number in range(rounds):
            time.sleep(5)
            self.node(N1, f"/keep-view-fly?grid={ship}", "POST")
            time.sleep(3)

            def watch() -> tuple:
                there = self.bodies(N1)
                return (
                    [[r["seat"] for r in there.get(who[c], [])] for c in self.clients],
                    [self.state(c) for c in self.clients],
                )

            seen = self.taken_back(watch=watch)
            for client in self.clients:
                self.follow(client, N2)
            flew = self.node(N2, f"/keep-view-fly?grid={ship}&on=false", "POST")
            time.sleep(4)
            on = {"node-1": seen[-1][1], "node-2": self.bodies(N2)}
            on[N2] = [[r["seat"] for r in on[N2].get(who[c], [])] for c in self.clients]
            states = [self.state(c) for c in self.clients]
            row = {
                "number": number,
                "seats": on,
                # Seconds after the return at which each client last showed itself out of its seat.
                "away": [
                    max((r[0] for r in seen if r[2][i] != "sitting"), default=0)
                    for i in range(len(self.clients))
                ],
                "later": states,
                "flew": flew,
            }
            rows.append(row)
            print("TAKEBACK " + json.dumps(row), flush=True)
            if any(on[n] != [[want[c]] for c in self.clients] for n in (N1, N2)):
                lost.append(row)
            if max(row["away"]) > 2 or states != ["sitting"] * len(self.clients):
                apart.append(row)
            self.pin(ship, N1)
            for client in self.clients:
                self.follow(client, N1)
        self.bench.record("takebacks", rows)
        self.bench.check(
            f"{rounds} take-backs: both sit in their seats on both nodes, one body each",
            not lost,
            f"{len(lost)}: {json.dumps(lost[:1])}"[:700],
        )
        self.bench.check(
            f"{rounds} take-backs: both clients show it",
            not apart,
            f"{len(apart)}: {json.dumps(apart[:1])}"[:700],
        )
        self.bench.check(
            f"{rounds} take-backs: the ship sped up and turned",
            all(r["flew"]["speed"] > 5 and r["flew"]["spin"] > 0.02 for r in rows),
            json.dumps([r["flew"] for r in rows])[:300],
        )

    def refused_seats(self) -> None:
        """Who sits where after node-1 took the ship back: a pilot and passengers in a seat of a subgrid and in a cryo
        chamber, one who left the seat while the ship was stopped, one who logged off then and one who died then.
        """
        ship = self.ship["grid"]
        cockpit, seats, who = self.both_seated()

        def check(case: str, want: dict[int, int | str | None], during=None) -> None:
            """want: the seat of each client's living body, None for one that stands, "dead"."""

            def watch() -> tuple:
                return (self.bodies(N1),)

            rows = self.taken_back(during, watch)
            time.sleep(8)
            after = {"node-1": rows[-1][1], "node-2": self.bodies(N2)}
            print(f"SEATS {case} {json.dumps([rows[0], after])}", flush=True)
            for client, there in want.items():
                name = "the pilot" if client == A else "the other"
                alive = {
                    node: [r for r in found.get(who[client], []) if not r["dead"]]
                    for node, found in after.items()
                }
                seats = {
                    node: [r["seat"] for r in rows] for node, rows in alive.items()
                }
                if there == "dead":
                    ok, says = not any(alive.values()), "is dead"
                elif there is None:
                    # Out of its seat it may stay behind when the ship goes.
                    ok = seats[N1] == [0] and seats[N2] in ([], [0])
                    says = "stands, one body"
                else:
                    ok = seats == {N1: [there], N2: [there]}
                    says = "sits there on both nodes, one body"
                self.bench.check(f"{case}: {name} {says}", ok, json.dumps(seats))

        def back() -> None:
            self.pin(ship, N1)
            wait_until(lambda: self.owner(ship) == N1, 60, "the ship is back")
            time.sleep(8)

        check("seats: subgrid", {A: cockpit, B: seats["passenger"]})
        back()
        self.seat(B, seats["cryo"])
        time.sleep(3)
        check("seats: cryo", {A: cockpit, B: seats["cryo"]})
        back()

        def leaves() -> None:
            self.seat(A, 0)
            self.bench.kill_client(B)
            self.logged_off.add(B)

        check("seats: left and logged off", {A: None, B: seats["cryo"]}, leaves)
        back()
        self.seat(A, cockpit)
        time.sleep(3)
        check(
            "seats: died",
            {A: "dead"},
            lambda: self.node(N1, f"/respawn-test-kill?userId={A}", "POST"),
        )
        self.dead.add(A)

    def lost_removals(self) -> tuple[int, list]:
        """How often a client left a node, and when it didn't get each of the removals it was sent then, by network id.
        They can come late: the Gateway keeps them until the next node is ready."""
        events = {
            client: (self.emptied if client == A else []) + probe.events()
            for client, probe in self.probes.items()
        }
        gone = {
            client: [
                (row["t"], row["gone"])
                for row in rows
                if row["e"] == "replicables" and row["gone"]
            ]
            for client, rows in events.items()
        }
        # When a client had its first grid again after the Gateway was killed.
        anew = {
            (client, killed): next(
                (row["t"] for row in rows if row["e"] == "grid+" and row["t"] > killed),
                killed,
            )
            for client, rows in events.items()
            for killed in self.killed
        }
        left, adopted, lost, died = [], [], [], []
        for path in sorted(
            self.bench.run_root.glob("node-*-data*/SpaceEngineersDedicated_*.log")
        ):
            for line in path.read_text(errors="replace").splitlines():
                for found, rows in (
                    (LEFT.match(line), left),
                    (ADOPTED.match(line), adopted),
                ):
                    if not found or int(found["client"]) not in gone:
                        continue
                    at = datetime.strptime(found["at"], "%Y-%m-%d %H:%M:%S.%f")
                    row = {"node": path.parent.name, **found.groupdict()}
                    rows.append((at.timestamp() * 1000, int(found["client"]), row))
        for at, client, row in left:
            back = min(
                (t for t, who, _ in adopted if who == client and t > at), default=None
            )
            # They died with the Gateway, between two nodes or before the node noticed: the client joined again and loaded
            # everything anew. What it has left over in the end is checked by strays().
            if any(
                at < anew[client, killed] and killed < (back or killed + 1)
                for killed in self.killed
            ):
                died.append([client % 10, row["node"], row["at"]])
                continue
            sent = set(json.loads(row["ids"]))
            until = (back or at) + 15000
            for t, ids in gone[client]:
                if at - 50 < t < until:
                    sent.difference_update(ids)
            if sent:
                lost.append(
                    [client % 10, row["node"], row["at"], len(sent), sorted(sent)[:5]]
                )
        self.bench.record("removals-died", died)
        return len(left), lost

    def strays(self, client: int) -> dict[str, str] | None:
        """What the client has although its node doesn't count it as given to that client: {network id: type}."""
        probe, asked = self.probes[client], time.time() * 1000
        Path(f"{probe.path}.ids").write_text("0")
        rows = _poll(
            lambda: [
                row["objects"]
                for row in probe.events()
                if row["e"] == "ids" and row["t"] >= asked
            ],
            10,
        )
        given = _try(self.node, self.session(client), f"/keep-view-ids?client={client}")
        if not rows or given is None:
            return None
        parts = [
            r["rows"] for r in probe.events() if r["e"] == "parts" and r["t"] >= asked
        ]
        loose, given = (parts or [[]])[-1], set(given)
        self.loose_rows = loose
        stale = [
            r["blocks"] for r in probe.events() if r["e"] == "stale" and r["t"] >= asked
        ]
        self.stale = (stale or [[]])[-1]
        self.loose[client] = {
            "loose": len(loose),
            "objects of closed blocks": len(self.stale),
            "not given": sum(p[0] not in given for p in loose),
            "its block is closed": sum(p[3] for p in loose),
            "the block is there again": sum(p[4] for p in loose),
            "by grid": Counter(p[2] for p in loose).most_common(5),
            "grids it has": sorted({p[2] for p in loose} & set(probe.grids())),
        }
        return {k: v for k, v in rows[-1].items() if int(k) not in given}

    def scripts(self) -> None:
        """What stopping and starting the ship's scripts adds to the player's pause: once without them, then with them."""
        self.sit()
        ship = self.ship["grid"]
        self.changes("no-scripts", 6)
        owner = self.owner(ship)
        built = self.node(owner, f"/keep-view-programmable?grid={ship}&count=8", "POST")
        for block in built["blocks"]:
            status, answer = _post_json(
                self.bench, owner, f"/pb-test-program?block={block}", SCRIPT
            )
            if status != 200:
                raise RuntimeError(f"program {block}: {answer}")

        def ran() -> list[list[int]]:
            rows = self.node(self.owner(ship), "/pb-test-state")["pbs"]
            texts = [row["customData"] for row in rows if row["grid"] == ship]
            print(f"SCRIPTS {texts}", flush=True)
            return [[int(n) for n in text.split()] for text in texts if text]

        full = lambda: len(r := ran()) == 8 and all(
            x[0] == 2000 for x in r
        )  # noqa: E731
        wait_until(full, 60, "eight scripts have filled their memory")
        self.bench.check(
            "scripts: both clients have the eight blocks",
            not (missing := {c: self.differs(c).get("ship") for c in self.clients})[A]
            and not missing[B],
            json.dumps(missing)[:300],
        )

        def go_on() -> None:
            before = ran()
            time.sleep(2)
            self.bench.check(
                "scripts: all eight run on",
                len(before) == 8
                and all(b[2] > a[2] for a, b in zip(sorted(before), sorted(ran()))),
                json.dumps(before),
            )

        self.changes("scripts", 6, go_on)

    def wall(self) -> None:
        """A ship without dampeners flies at a station 300 m ahead when its node changes, and the target is not ready
        for its player at all."""
        ship = self.ship["grid"]

        def at() -> list[float]:
            return self.node(self.owner(ship), f"/seat-request-test-ship?grid={ship}")[
                "position"
            ]

        def blocks(grid: int) -> int:
            there = _try(self.node, self.owner(grid), f"/keep-view-state?grid={grid}")
            return len((there or {}).get("blocks") or {})

        self.sit()
        if self.owner(ship) != N1:
            self.leg("wall-fetch", ship, N1)
        api, begin = self.bench.apis[A], at()
        api.set_input_state(keys=["W"], mode="override")
        time.sleep(2)
        api.clear_input_state()
        time.sleep(5)
        here = at()
        way = [b - a for a, b in zip(begin, here)]
        length = sum(d * d for d in way) ** 0.5
        # 80 m go by while the ship speeds up. The station's slabs lie 10 to 17 m under its floor.
        x, y, z = (p + d / length * 380 for p, d in zip(here, way))
        station = self.spawn("wall", (x, y + 12.5, z), static=True, extra=6000)["grid"]
        self.bench.cluster.post(f"/registry/units/pin?unit={station}&node=")
        before = {"ship": blocks(ship), "station": blocks(station)}
        self.node(N1, f"/fast-test-dampeners?grid={ship}&enabled=false", "POST")
        self.held("wall", 45)
        after = {"ship": blocks(ship), "station": blocks(station)}
        self.bench.record("wall-blocks", {"before": before, "after": after})
        print(f"WALL before={before} after={after}", flush=True)

    def docks(self) -> None:
        """A sits in a ship that comes to node-2 and docks there in its first frame: its unit is over before the Gateway
        looks for it, and A is aboard the unit it docked to."""
        bench = self.bench
        x, y, z = self.ship["at"]
        pair = self.node(
            N1,
            f"/keep-view-spawn?x={x}&y={y - 150}&z={z}&name=docks&docked=true&lower=true",
            "POST",
        )
        ship, small = pair["grid"], pair["docked"]
        for grid in (ship, small):
            wait_until(lambda: self.owner(grid), 30, f"{grid} is a unit")
            self.pin(grid, N1)
        if self.owner(self.ship["grid"]) != N1:
            self.pin(self.ship["grid"], N1)
        self.follow(A, N1)
        self.pin(small, N2)
        self.stand(A, ship, x=0, z=0)
        _enter_nearest_cockpit(bench, bench.apis[A])
        begun = (_session_of(bench, A) or {}).get("connectedAt")
        self.node(N2, f"/keep-view-dock?grid={ship}&docked={small}", "POST")

        def ended() -> bool:
            rows = bench.cluster.get("/registry/units") or []
            return not any(r.get("Unit") == ship for r in rows)

        def follows() -> int:
            log = (bench.run_root / "gateway.log").read_text(errors="replace")
            return log.count(f"character_follow client={A} ")

        before = follows()
        # Docked ships become one unit with the next pass, up to 5 s later: the player has to be on the way until then.
        self.node(N2, "/debug/hold-adopt?on=true", "POST")
        begin = time.time()
        try:
            bench.cluster.post(f"/registry/units/pin?unit={ship}&node={N2}")
            over = _poll(ended, 15, interval=0.2)
            waited = follows() == before
        finally:
            self.node(N2, "/debug/hold-adopt?on=false", "POST")
        switched = _poll(lambda: self.session(A) == N2, 60, interval=0.1)
        seconds = round(time.time() - begin, 1)
        api = bench.apis[A]
        api.set_input_state(keys=["Q"], mode="override")
        rolls = _poll(
            lambda: self.node(N2, f"/keep-view-state?grid={ship}")["spin"] > 0.01, 60
        )
        steered = round(time.time() - begin, 1)
        api.clear_input_state()
        result = {
            "switched": seconds if switched else None,
            "steers": steered if rolls else None,
            "reconnected": (_session_of(bench, A) or {}).get("connectedAt") != begun,
            "ended": bool(over and waited),
        }
        # The legs after this one have A stand on another ship: nobody leaves a seat of a ship that spins.
        self.node(N2, f"/shadow-test-push?grids={ship},{small}&mps=0", "POST")
        bench.record("docks", result)
        print("DOCKS " + json.dumps(result), flush=True)
        bench.check(
            "docks: the ship's unit ended on node-2 while its pilot was on the way",
            result["ended"],
        )
        bench.check(
            "docks: the client follows, steers and isn't reconnected",
            switched and rolls and not result["reconnected"],
            json.dumps(result),
        )

    def remote(self) -> None:
        """A sits in its ship and flies another grid by remote control when the ship changes its node. SE-3143: what A
        controls isn't what it sits in, and it has left neither: it keeps its copy of the ship and its connection.
        """
        bench, api = self.bench, self.bench.apis[A]
        x, y, z = self.ship["at"]
        self.follow(A, N1)
        ship = self.spawn("crew", (x, y - 300, z))["grid"]
        self.stand(A, ship, x=0, z=0)
        _enter_nearest_cockpit(bench, api)
        identity = (_session_of(bench, A) or {}).get("identityId")
        # Near enough for A's client to have it
        path = f"/lifecycle-test-pair?x={x}&y={y - 450}&z={z}&lift=10&owner={identity}"
        near = self.node(N1, path, "POST")
        other = {"grid": near["ship"], "block": near["remote"]}
        wait_until(lambda: self.owner(other["grid"]), 30, "the other grid is a unit")
        self.pin(other["grid"], N1)
        # The grid somebody flies comes along to the player's node, unless it is pinned
        self.bench.cluster.post(f"/registry/units/pin?unit={other['grid']}&node=")
        self.node(N1, f"/rc-test-radio?client={A}&on=true", "POST")

        body = self.body(A)["Character"]
        seat = next(r for r in self.node(N1, "/keep-view-bodies") if r["id"] == body)[
            "seat"
        ]
        # As the terminal asks for a seated player: in the name of the seat. The client API asks for the body.
        self.node(N1, f"/rc-test-use?block={other['block']}&usedBy={seat}", "POST")
        answer: dict = {}

        def take() -> bool:
            nonlocal answer
            answer = _try(api.get_remote_control, other["block"]) or {}
            # controlledByMe asks whether the body took it, not the seat
            return answer.get("sessionControlsBlock") is True

        taken = _poll(take, 20, 1)
        time.sleep(12)  # the ship is at rest in A's view

        def now() -> dict:
            return {
                "body": self.body(A)["Character"],
                "since": (_session_of(bench, A) or {}).get("connectedAt"),
                "ship": self.probes[A].grids().get(ship, {}).get("obj"),
            }

        before = now()
        held = self.node(N1, f"/rc-test-status?block={other['block']}")
        bench.check(
            "remote: A sits in its ship and flies the other grid",
            taken and held.get("controlled") is True and before["ship"],
            json.dumps({"taken": answer, "status": held, "before": before})[:900],
        )
        self.pin(ship, N2)
        self.follow(A, N2)
        time.sleep(30)  # longer than a node waits for a client's view to fit
        after = now()
        # Only this ship: "broken_crew" before it logs the line for its own
        left = _lines(bench, N2, f"is no longer in the ship {ship} ")
        bench.record("remote", {"before": before, "after": after, "left": left})
        print("REMOTE " + json.dumps({"before": before, "after": after}), flush=True)
        bench.check(
            "remote: A stays connected and seated, with the same copy of its ship",
            after == before
            and not left
            and self.session(A) == N2
            and (_character(api) or {}).get("state") == "sitting",
            json.dumps({"before": before, "after": after, "left": left})[:400],
        )
        # Its client may still show the other grid's controls. The player leaves them with the use key.
        shown = take()
        if shown:
            api.key("F")
        freed = _poll(lambda: not take(), 20)
        bench.record("remote-left", {"shown": shown, "freed": bool(freed)})
        bench.check(
            "remote: A gets back to its own controls",
            freed and (_character(api) or {}).get("state") == "sitting",
            json.dumps({"shown": shown, "now": answer}),
        )
        self.pin(ship, N1)
        self.follow(A, N1)

    def broken_left(self) -> None:
        self.broken("unseat")

    def broken_lost(self) -> None:
        self.broken("lose-seat")

    def broken_crew(self) -> None:
        self.broken(crew=True)

    def broken_hop(self) -> None:
        self.broken("unseat", hop=True)

    def cut_at_start(self, ship: int) -> None:
        """The ship goes to node-2, and its cockpit breaks off as soon as node-2 simulates it (CLUSTER_TEST_KEEP_CUT=owner:
        as soon as the registry has it on node-2). That is before node-1 has written down what the client has, mostly, so
        that node's ghost may have put the pilot out of the seat by then."""
        started = f"unit {ship} shadow -> sim"
        before = len(_lines(self.bench, N2, started))
        self.bench.cluster.post(f"/registry/units/pin?unit={ship}&node={N2}")
        if os.environ.get("CLUSTER_TEST_KEEP_CUT") == "owner":
            wait_until(lambda: self.owner(ship) == N2, 60, "node-2 has the ship", 0.01)
        else:
            wait_until(
                lambda: len(_lines(self.bench, N2, started)) > before,
                60,
                "node-2 simulates the ship",
                0.02,
            )
        self.node(N2, f"/keep-view-cut-seat?grid={ship}", "POST")

    def back_to_node_1(self) -> None:
        if self.session(A) != N1:
            self.pin(self.ship["grid"], N2)
            self.sit()
            self.pin(self.ship["grid"], N1)
        self.follow(A, N1)

    def owner_seat(self, body: int) -> dict:
        """Where the body is by its own node: {"grid", "seat"}, 0 for on its feet."""
        rows = self.node(N2, "/keep-view-bodies")
        return next((r for r in rows if r["id"] == body), {"grid": 0, "seat": 0})

    def broken_early(self) -> None:
        """A plain change to node-2 with A in the cockpit, which breaks off before A's client has left node-1."""
        bench = self.bench
        x, y, z = self.ship["at"]
        rows = []

        def cells(state: dict) -> set:
            return set(state.get("blocks") or {})

        def wrong_grids(found: list, *shown: int) -> list:
            """The ship and the piece have the node's blocks on A's screen, and no grid is there that the node hasn't."""
            on_screen = self.probes[A].grids()
            state = {
                g: self.node(N2, f"/keep-view-state?grid={g}")
                for g in {*shown, *on_screen}
            }
            found[:] = [g for g in on_screen if not state[g]["found"]] + [
                g
                for g in shown
                if g not in on_screen or cells(state[g]) != set(self.probes[A].state(g))
            ]
            return found

        for _ in range(int(os.environ.get("CLUSTER_TEST_KEEP_ROUNDS", 3))):
            self.back_to_node_1()
            self.follow(A, N1)
            self.broken_ships = getattr(self, "broken_ships", 0) + 1
            ship = self.spawn("early", (x, y + 150 * self.broken_ships, z))["grid"]
            self.stand(A, ship, x=0, z=0)
            _enter_nearest_cockpit(bench, bench.apis[A])
            time.sleep(3)
            body = self.body(A)["Character"]
            begun = (_session_of(bench, A) or {}).get("connectedAt")
            refused = len(_lines(bench, N2, "binding does not match source"))
            self.cut_at_start(ship)

            def followed() -> str:
                log = (bench.run_root / "gateway.log").read_text(errors="replace")
                found = re.findall(
                    rf"character_follow client={A} unit={ship} (.*)", log
                )
                return found[-1] if found else ""

            line = _poll(followed, 60, 0.2) or ""
            if "outcome=switched" not in line:
                # The Gateway connects it again, and its body still is where it was.
                _poll(
                    lambda: (_session_of(bench, A) or {}).get("connectedAt")
                    not in (None, begun)
                    and (_try(lambda: _character(bench.apis[A])) or {}).get("entityId"),
                    90,
                    0.5,
                )
                time.sleep(5)
            piece = self.owner_seat(body)
            wrong: list = []
            _poll(lambda: not wrong_grids(wrong, ship, piece["grid"]), 15, 1)
            time.sleep(3)
            me = _try(lambda: _character(bench.apis[A])) or {}
            row = {
                "outcome": (re.findall(r"outcome=(\S+)", line) or [None])[0],
                "ms": int((re.findall(r"totalMs=(\d+)", line) or [-1])[0]),
                "refused": len(_lines(bench, N2, "binding does not match source"))
                - refused,
                "reconnected": (_session_of(bench, A) or {}).get("connectedAt")
                != begun,
                "body": me.get("entityId") == body,
                "state": me.get("state"),
                "in the piece": piece["grid"] not in (0, ship)
                and str(piece["seat"]) in json.dumps(me.get("controlledEntity")),
                "controls": me.get("controlledEntity"),
                "wrong": list(wrong),
            }
            rows.append(row)
            print("EARLY " + json.dumps(row), flush=True)
            # On its feet it goes on with its body alone.
            if me.get("state") == "sitting":
                bench.apis[A].character_use()
                time.sleep(3)
        self.back_to_node_1()
        bench.record("broken_early", rows)
        bench.check(
            "broken_early: A comes along without a reconnect",
            all(r["outcome"] == "switched" and not r["reconnected"] for r in rows),
            json.dumps(rows),
        )
        bench.check(
            # Until the piece is a unit, node-2 can't say what A controls. The Gateway gives up after 20 s.
            "broken_early: the change takes less than 12 s",
            all(r["ms"] < 12000 for r in rows),
            json.dumps(rows),
        )
        bench.check(
            "broken_early: A sits in the piece, and has the ship and the piece once, as node-2 has them",
            all(r["body"] and r["in the piece"] and not r["wrong"] for r in rows),
            json.dumps(rows),
        )

    def broken(self, then: str = "", crew: bool = False, hop: bool = False) -> None:
        """A sits in a ship that comes to node-2, which is not ready for A, and breaks apart there. The cockpit comes back
        to node-1 as a unit of its own. SE-3143: node-1 still marks A as gone with the ship: the drop of that switch must not close
        the body in the seat that came back, also when A doesn't sit in it any more (`then`). A's client gives up its copy of
        the ship then, and isn't connected again. `crew`: B sits in another seat, which stays with the ship. Its client
        keeps the ship. `hop`: A goes on to node-2 at once, before its client has the piece. That node sends its ghost.
        """
        leg = {"": "broken", "unseat": "broken_left"}.get(then, "broken_lost")
        leg = "broken_crew" if crew else "broken_hop" if hop else leg
        bench = self.bench
        x, y, z = self.ship["at"]
        self.follow(A, N1)
        # Each at a height of its own: the rest of the last one is still there.
        self.broken_ships = getattr(self, "broken_ships", 0) + 1
        at = (x, y + 150 * self.broken_ships, z)
        ship = self.spawn("crew" if crew else "broken", at)["grid"]
        if crew:
            self.pin(ship, N2)
            self.stand(B, ship, x=-3, z=3)
            _enter_nearest_cockpit(bench, bench.apis[B])
            self.pin(ship, N1)
            self.follow(B, N1)
            time.sleep(12)
            mate = {
                "body": self.body(B)["Character"],
                "since": (_session_of(bench, B) or {}).get("connectedAt"),
                "ship": self.probes[B].grids().get(ship, {}).get("obj"),
            }
        self.stand(A, ship, x=0, z=0)
        _enter_nearest_cockpit(bench, bench.apis[A])
        body = self.body(A)["Character"]
        self.node(N1, f"/keep-view-give?body={body}&plates=7", "POST")

        def pilot(node: str) -> dict:
            rows = _try(self.node, node, "/keep-view-bodies") or []
            return next(
                (r for r in rows if isinstance(r, dict) and r["id"] == body), {}
            )

        before = pilot(N1)
        begun = (_session_of(bench, A) or {}).get("connectedAt")
        gateway, node = (bench.run_root / f"{n}.log" for n in ("gateway", N1))
        known = {p: len(p.read_text(errors="replace")) for p in (gateway, node)}

        def fresh(log: Path, *words: str) -> list[str]:
            return [
                line
                for line in log.read_text(errors="replace")[known[log] :].splitlines()
                if all(word in line for word in words)
            ]

        self.node(N2, "/debug/hold-adopt?on=true", "POST")
        if then:  # it comes a moment after the seat
            self.node(N1, f"/debug/respawn-fault?leaves={then}", "POST")
        start = time.time()
        try:
            if os.environ.get("CLUSTER_TEST_KEEP_CUT"):
                self.cut_at_start(ship)
            else:
                self.pin(ship, N2)
                self.node(N2, f"/keep-view-cut-seat?grid={ship}", "POST")
            wait_until(
                lambda: pilot(N2).get("grid") not in (None, 0, ship),
                10,
                "the cockpit is a grid of its own",
                interval=0.2,
            )
            piece = pilot(N2)["grid"]
            self.node(N2, f"/shadow-test-push?grids={piece}&mps=15", "POST")
            wait_until(
                lambda: self.owner(piece), 15, "the cockpit is a unit", interval=0.2
            )
            if then:  # without its seat there is nothing left of it
                bench.cluster.post(f"/registry/units/pin?unit={piece}&node={N1}")
            else:
                self.pin(piece, N1)
            back = round(time.time() - start, 1)
            left = then and _poll(
                lambda: fresh(node, f"respawn-fault: {then} of grid {piece} "), 40
            )
            if hop:
                self.node(N2, "/debug/hold-adopt?on=false", "POST")
                wait_until(
                    lambda: self.session(A) == N1, 10, "A is back", interval=0.02
                )
                bench.cluster.post(
                    f"/registry/character-units/follow?client={A}&source={N1}&target={N2}&unit=0&grant=-1"
                )
            dropped = _poll(
                lambda: fresh(node, f"character of client {A} dropped: body")
                or fresh(node, f"character of client {A} stays: its seat is"),
                40,
            )
        finally:
            self.node(N2, "/debug/hold-adopt?on=false", "POST")
        # Longer than a node waits before it asks for a missing body, and than the Gateway waits for the switch
        until, since = time.time() + (45 if then else 15), time.time()
        controls: list = []
        while time.time() < until:
            me = _try(lambda: _character(bench.apis[A])) or {}
            now = [me.get("state"), bool(me.get("controlledEntity"))]
            if not controls or controls[-1][1:] != now:
                controls.append([round(time.time() - since, 1), *now])
            time.sleep(0.5)
        print("CONTROLS " + json.dumps(controls), flush=True)
        # On its feet it may have moved on to its ship's node since, with its player
        there = next((n for n in (N1, N2) if pilot(n)), N1) if then else N1
        after = pilot(there)
        for line in fresh(gateway, "character_follow client=") + (dropped or []):
            print("BROKEN " + line[:300], flush=True)
        result = {
            "back": back,
            "piece": piece,
            "before": before,
            "after": after,
            "session": self.session(A),
            "reconnected": (_session_of(bench, A) or {}).get("connectedAt") != begun,
            "forced": len(fresh(gateway, "orce reconnect")),
            "dropped": [line[-60:] for line in dropped or []],
        }
        bench.record(leg, result)
        if then:
            bench.check(
                f"{leg}: A was in the seat again, and left it before the drop",
                bool(left),
                str(left),
            )
        print("BROKEN " + json.dumps(result), flush=True)
        bench.check(
            f"{leg}: node-1 dropped its mark of the first switch after the cockpit was back",
            bool(dropped) and before.get("grid") == ship,
            json.dumps(result["dropped"]),
        )
        bench.check(
            f"{leg}: the pilot lives, with the same body and items"
            + ("" if then else ", in the seat that came back"),
            (then or after.get("grid") == piece)
            and after.get("id") == body
            and after.get("dead") is False
            and after.get("items") == before.get("items")
            and any("SteelPlate" in item for item in before.get("items") or []),
            json.dumps({"before": before, "after": after}),
        )
        bench.check(
            f"{leg}: the player stays connected, on {there}",
            result["session"] == there
            and not result["reconnected"]
            and not result["forced"],
            json.dumps(result)[:400],
        )
        seen = self.probes[A].grids()
        bench.check(
            f"{leg}: A's client has its body, and the piece in place of the ship it left",
            (_character(bench.apis[A]) or {}).get("entityId") == body
            and (then == "lose-seat" or piece in seen),
            json.dumps(
                {"character": _character(bench.apis[A]), "piece": piece in seen}
            )[:400],
        )
        self.free(leg, at)
        if crew:
            now = {
                "body": self.body(B)["Character"],
                "since": (_session_of(bench, B) or {}).get("connectedAt"),
                "ship": self.probes[B].grids().get(ship, {}).get("obj"),
            }
            bench.check(
                f"{leg}: B stays in its seat, connected, with the same copy of the ship",
                now == mate
                and mate["ship"]
                and self.session(B) == N2
                and (_character(bench.apis[B]) or {}).get("state") == "sitting",
                json.dumps({"before": mate, "after": now}),
            )
            # B is its pilot now
            api = bench.apis[B]
            api.set_input_state(keys=["Q"], mode="override")
            rolls = _poll(
                lambda: self.node(N2, f"/keep-view-state?grid={ship}")["spin"] > 0.01,
                20,
            )
            api.clear_input_state()
            bench.check(f"{leg}: B steers the ship that lost A's seat", bool(rolls))

    def free(self, leg: str, at: tuple) -> None:
        """A's client still controls what it has: its body flies, and sits down in another ship."""
        api = self.bench.apis[A]
        if (_character(api) or {}).get("state") == "sitting":
            api.character_use()
            time.sleep(2)
        if not (_character(api) or {}).get("jetpack"):
            api.set_input_state(keys=["X"], mode="enqueue")
            time.sleep(2)
        begin = (_character(api) or {}).get("position") or (0, 0, 0)
        api.set_input_state(keys=["Space"], mode="override")
        time.sleep(1.5)
        api.clear_input_state()
        me = _character(api) or {}
        moved = math.dist(begin, me.get("position") or begin)
        self.bench.check(
            f"{leg}: A can move",
            me.get("jetpack") and moved > 1,
            json.dumps([round(moved, 2), me.get("state"), me.get("jetpack")]),
        )
        error = ""
        try:
            other = self.spawn("other", (at[0] + 60, at[1], at[2]))["grid"]
            self.stand(A, other, x=0, z=0)
            _enter_nearest_cockpit(self.bench, api)
        except Exception as problem:  # noqa: BLE001 - the check tells
            error = str(problem)[:300]
        self.bench.check(f"{leg}: A sits down in another ship", not error, error)

    def rotate(self) -> None:
        """A drain hands over the ship and the ship at rest, each with a player, and the station and the drifter."""
        cluster = self.bench.cluster
        self.sit()
        self.stand(B, self.rest["grid"], z=0.5)
        for made in (self.ship, self.station, self.rest, self.drift):
            self.pin(made["grid"], N1)
        for client in (A, B):
            self.follow(client, N1)
        time.sleep(10)
        for made in (self.ship, self.station, self.rest, self.drift):
            cluster.post(f"/registry/units/pin?unit={made['grid']}&node=")

        def move() -> None:
            cluster.nodes_stop("recycle", N1, reason="SE-3007: two players near by")

            def moved() -> bool:
                _try(cluster.actualize_step)
                return all(
                    self.owner(m["grid"]) not in (N1, None)
                    for m in (self.ship, self.station, self.rest, self.drift)
                ) and all(self.session(c) not in (N1, None) for c in (A, B))

            self.bench.check(
                "rotate: the players and all grids left the node",
                bool(_poll(moved, 420, 1)),
            )

        self.leg("rotate", self.ship["grid"], "the drain's pick", move=move)

    def sound_works(self) -> None:
        """Stop and start after all the changes."""
        if not self.audio:
            return
        for play in (False, True):
            for made in (self.ship, self.station):
                self.node(
                    self.owner(made["grid"]),
                    f"/keep-view-sound?grid={made['grid']}&play={str(play).lower()}",
                    "POST",
                )
            time.sleep(6)
            last: dict = {}
            for row in self.probes[A].events():
                if row["e"] == "sound" and row["grid"] in (
                    self.ship["grid"],
                    self.station["grid"],
                ):
                    last[row["id"]] = row["playing"]
            self.bench.check(
                f"after the changes the sounds {'start' if play else 'stop'} again",
                len(last) == 4 and all(v is play for v in last.values()),
                json.dumps(last),
            )

    def verdict(self) -> None:
        bench = self.bench
        # A leg may end with a change of node: the last removals are still on their way.
        time.sleep(3)
        bench.record("legs", self.legs)
        bench.record("killed", self.killed)
        for client, probe in self.probes.items():
            shutil.copy(probe.path, bench.dir / f"probe-{client}.jsonl")
        rows = [
            (f"{leg['leg']}>{leg['to']} {who}", row)
            for leg in self.legs
            for who, row in leg["clients"].items()
        ]
        for label, bad in (
            ("no grid leaves the scene", lambda r: r["gone"] or r["missing"]),
            ("every grid stays the same object", lambda r: r["recreated"]),
            ("the traveler keeps its body", lambda r: r["travels"] and r["bodies"]),
            ("the blocks are the node's", lambda r: r["differs"]),
            ("the traveler steers", lambda r: not r["steers"]),
            ("nobody reconnects", lambda r: r["reconnected"]),
            (
                "the sounds go on",
                lambda r: any(v < 0 or v > 1000 for v in r["sounds"].values()),
            ),
        ):
            # A list: a leg that runs twice has one name.
            failed = [
                (name, row)
                for name, row in rows
                if bad(
                    {**row, "gone": {}, "recreated": {}, "bodies": {}, "sounds": {}}
                    if name.startswith(RELOADS)
                    else row
                )
            ]
            bench.check(
                label,
                not failed,
                f"{len(failed)} of {len(rows)}: {json.dumps(failed[:1])}"[:700],
            )
        for name in (N1, N2):
            counters = (_try(self.node, name, "/keep-view") or {}).get("counters")
            print(f"COUNTERS {name} {json.dumps(counters)}", flush=True)
        for client in self.clients:
            if client in self.logged_off:
                continue
            text = "".join(
                p.read_text(errors="replace")
                for p in bench.clients[client].game_logs()
                if p.stat().st_mtime
                > self.begun  # the folder has the logs of earlier runs
            )
            for bad in (
                "Replicated object already exists",
                "Invalid stream terminator",
                " ->  Exception: ",  # the last thing a crashed game logs
            ):
                bench.check(
                    f"client {client % 10}: no '{bad.strip()}'",
                    bad not in text,
                    str(text.count(bad)),
                )
        views, lost = self.lost_removals()
        bench.check(
            "the client gets every removal of a node it leaves",
            not lost,
            f"{len(lost)} of {views}: {json.dumps(lost)}"[:700],
        )
        for client in self.clients:
            if client in self.logged_off | self.dead:
                continue
            found: list = []

            def none() -> bool:
                found.append(self.strays(client))
                return found[-1] == {}

            clean = _poll(none, 15)
            self.feels(client, "at the end")
            left = found[-1] or {}
            print(
                f"LEFT {client % 10} {len(left)} {json.dumps(Counter(left.values()))}"
            )
            print(
                f"LOOSE {client % 10} {json.dumps(self.loose.get(client))}", flush=True
            )
            bench.check(
                f"client {client % 10} has nothing left that its node hasn't given it",
                bool(clean),
                f"{len(left)}: {json.dumps(left)}"[:500],
            )
        for name in sorted({self.session(A), self.session(B), N1, N2} - {None}):
            status: dict = {}

            def empty() -> bool:
                status.clear()
                status.update(_try(self.node, name, "/keep-view") or {})
                # What an old ghost lacks waits for the owner's state.
                return not any(
                    n and not status["shells"].get(c)
                    for c, n in (status.get("waiting") or {}).items()
                )

            # The last leg may have ended less than flip.keepViewSeconds ago.
            left = _poll(empty, 15)
            bench.record(f"keep-view-{name}", status)
            print(f"KEEP {name} {json.dumps(status)}", flush=True)
            if status.get("keeps"):
                bench.check(
                    f"{name} holds nothing back",
                    bool(left),
                    json.dumps(status)[:300],
                )
                # On the way back (STATE_PACKAGE) the older package may not have these yet; its list of sections tells.
                older = "STATE_PACKAGE" in os.environ
                known = (
                    _try(self.node, name, "/self-test?section=keep-view") or {}
                ).get("sections")
                if older and known and "network-id-clash" not in known:
                    print(f"SKIP {name}: no check of network ids in this package")
                else:
                    bench.check(
                        f"{name}: every grid, body and safe zone has its calculated network ids",
                        status.get("takenRoots") == 0,
                        f"takenRoots={status.get('takenRoots')}, see kept_view_taken in its log",
                    )
                for section in ("keep-view", "network-id-clash", "returned-pilot"):
                    if older and known and section not in known:
                        print(f"SKIP {name}: self-test {section} isn't in this package")
                        continue
                    result = _try(self.node, name, f"/self-test?section={section}")
                    bench.check(
                        f"{name}: self-test {section}",
                        (result or {}).get("ok") is True,
                        json.dumps(result)[:300],
                    )


def p2_keep_view(bench) -> None:
    """The suite's entry; CLUSTER_TEST_KEEP_VIEW=true|false and CLUSTER_TEST_KEEP_LEGS=a,b choose as the options do.

    The legs hops and hops_split and the wall leg's softer hit (CLUSTER_TEST_KEEP_SPARE) are in keep_view_hops_scenario.py.
    """
    if os.environ.get("CLUSTER_TEST_KEEP_LEGS", "").startswith(
        "hops"
    ) or os.environ.get("CLUSTER_TEST_KEEP_SPARE"):
        import keep_view_hops_scenario

        return keep_view_hops_scenario.p2_keep_view(bench)
    run(
        bench,
        os.environ.get("CLUSTER_TEST_KEEP_VIEW", "default"),
        os.environ.get("CLUSTER_TEST_KEEP_LEGS", ",".join(LEGS)).split(","),
    )


# The leg region needs a third node.
p2_keep_view.regular_nodes = (
    3 if "region" in os.environ.get("CLUSTER_TEST_KEEP_LEGS", "").split(",") else 2
)
TITLE = "SE-3007: a client keeps its grids when its node changes"
SCENARIOS_KEEP_VIEW = {"P2-KEEP-VIEW": (p2_keep_view, TITLE, "2")}


def run(bench, keep: str, legs: list[str]) -> None:
    rig = Rig(bench, keep)
    rig.audio = os.environ.get("CLUSTER_TEST_AUDIO") == "1"
    # The sweep would take the ships nobody owns away after a few minutes.
    config = {**CONFIG, "npc.sweepSeconds": "0"}
    if keep != "default":
        config["flip.keepView"] = keep
    # KEY=VALUE,...: with ghost.damageFeed=false a node's ghosts stay as they were at a split (SE-3116).
    for pair in filter(None, os.environ.get("CLUSTER_TEST_KEEP_CONFIG", "").split(",")):
        config.update([pair.split("=")])

    def configure() -> None:
        # Before the nodes register their first object: the ids are given then.
        while _try(bench.cluster.handover_config, config) is None:
            time.sleep(0.3)

    threading.Thread(target=configure, daemon=True).start()
    if {"pistons", "pistons_plate"} & set(
        legs
    ) and magnetar_config.BUGFIXES_ID in magnetar_config.HUB_PLUGINS:
        # It guards the game's piston code, which hides what the cluster asks of it. A node also runs without the plugin
        # when it can't be fetched.
        magnetar_config.HUB_PLUGINS.remove(magnetar_config.BUGFIXES_ID)
    # The live world is Survival: a node reconnects a client that controls nothing only there.
    if os.environ.get("CLUSTER_TEST_KEEP_SURVIVAL") == "1":
        bench.cluster.config.world_template = bench_module.survival_template(bench)
    if {"rotate", "taken"} & set(legs):
        bench.start_cluster()  # all of it, or node control stays off
    else:
        third = [N3] if "region" in legs else []
        bench.start_cluster(nodes=[N1, N2, *third, "wa-1"])
    bench.record("config", bench.cluster.handover_config(config))
    if {"crew", "frames_crew"} & set(legs):
        rig.clients += [C, D]
    for number, client in enumerate(rig.clients):
        bench.launch_client(client, 24158 + number, dev_plugins=(PROBE,))
    for client in rig.clients:
        bench.attach_api(client)
        bench.wait_spawned(client)
        bench.ensure_gameplay_focus(client)
        wait_until(lambda: rig.body(client).get("Character"), 60, "the body's row")
        # Both start on node-1, where the scene is built.
        if rig.session(client) != N1:
            # After a restart a player may still sit in its ship, and its node lets no seated body go alone.
            if (_character(bench.apis[client]) or {}).get("state") == "sitting":
                rig.pin(rig.body(client)["Carrier"], N1)
            else:
                bench.cluster.post(
                    f"/registry/character-units/follow?client={client}&source={N2}&target={N1}&unit=0&grant=-1"
                )
            rig.follow(client, N1)
    rig.no_trash()
    for name in (N1, N2):
        rig.node(name, "/replication-trace", "POST")
    rig.build()
    if legs == ["split"]:
        rig.split()  # its last rounds kill nodes
        return
    if legs in (["taken"], ["dead_target"]):
        getattr(rig, legs[0])()  # it closes or kills a node
        return
    for name in legs:
        print(f"--- {name}", flush=True)
        try:
            getattr(rig, "on_station" if name == "station" else name)()
        except Exception as error:  # noqa: BLE001 - the other legs still tell something
            bench.check(
                f"{name}: ran to the end",
                False,
                f"{type(error).__name__}: {error}"[:400],
            )
            seat = re.search(r"cockpit=.*?'entityId': (\d+)", str(error))
            if seat:
                rig.trace(seat[1])
        try:
            check_given(rig, name)
        except Exception as error:  # noqa: BLE001 - the other legs still tell something
            bench.check(f"{name}: what its clients lack", False, repr(error)[:300])
    if not KNOWN and hasattr(bench, "last_cockpit"):  # some legs seat nobody
        rig.trace(bench.last_cockpit)
    rig.sound_works()
    check_never_loaded(rig, (N1, N2))
    rig.verdict()


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument(
        "--keep", default="default", choices=("true", "false", "default")
    )
    parser.add_argument("--legs", default=",".join(LEGS))
    args = parser.parse_args()
    legs = [name for name in args.legs.split(",") if name]
    if unknown := [name for name in legs if name not in LEGS + ON_REQUEST]:
        parser.error(f"unknown legs {unknown}")
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-keep-view")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, args.keep, legs)

    scenario.regular_nodes = 2
    if "rotate" in legs:
        scenario.node_control, scenario.spare_nodes = True, 1
    if "taken" in legs:
        scenario.node_control = True
    outcome = bench_module.run_scenario(
        scenario,
        "P2-KEEP-VIEW",
        TITLE,
        "2",
        results,
    )
    for c in outcome.checks:
        print(
            ("PASS " if c.passed else "FAIL ")
            + c.label
            + (f"  [{c.detail[:500]}]" if c.detail and not c.passed else "")
        )
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
