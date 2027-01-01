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
  scripts    A sits in the ship with eight running scripts that hold much memory and storage, three times there and
             back (ask for it)
  moving     A sits in the ship, which drifts at 2 m/s, five times there and back: the pause as both clients see it
             (ask for it)
  refused    node-1's end marker never arrives and it takes the ship back, A seated in it: at once, and after the client
             was on the other node (ask for it)
  refused_seats  the same with a passenger in a subgrid's seat and in a cryo chamber, and with players who leave the seat,
             log off or die while the ship is stopped (run it alone or last: B is gone and A dead afterwards)
  takebacks  the ship speeds up and turns while node-1 takes it back, with a pilot and a passenger in a subgrid's seat,
             CLUSTER_TEST_KEEP_ROUNDS times (ask for it)
  hops       A sits in the ship, which changes its node four times within seconds, CLUSTER_TEST_KEEP_ROUNDS times, while
             blocks change on every grid and a big new station appears in view. At the end every grid is compared block
             by block with its node's, and the client has every object its node counts as given. Ask for it, on the
             multi-region bed: only a node link with a round trip still has new objects queued when the client leaves.
  split      as hops, but blocks are removed all the time, so parts split off the grids while the ship changes its node.
             30 s after the last change every grid is compared with its node's (ask for it)
  pace       A sits, once there and back, while blocks and inventories change before, during and after the change

Each client runs KeepViewProbe, which writes every grid that leaves or enters the scene, every started and stopped sound
and every pause in the state updates. A leg passes when no grid of the scene left it on any client, no grid is another
object afterwards, the blocks and inventories are those of the grid's node, the sounds went on and the traveler steers.
Prints a LEG line with the numbers per leg and client, then PASS or FAIL. With the key off the legs are expected to fail:
that is what players see today.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import threading
import time
from datetime import datetime, timezone
from pathlib import Path

import bench as bench_module
from cluster import wait_until
from given_objects import check_given, check_never_loaded
from scenarios_ai import _post_json
from scenarios_core import CLIENT_ID, _character, _enter_nearest_cockpit, _lines
from scenarios_wa import _session as _session_of
from scenarios_region_window_crash import _kill_gateway
from scenarios_wa_ops import _poll, _try
from character_units_scenario import CONFIG, unit_owner
from flip_scenario import fault, flips
from lost_grids import lost_grids
from rotation_aboard_scenario import node_at

N1, N2 = "node-1", "node-2"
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
    "repeat",
)
ON_REQUEST = (
    "coast",
    "giveup",
    "gateway",
    "rotate",
    "crew",
    "docks",
    "broken",
    "passes",
    "wall",
    "scripts",
    "moving",
    "refused",
    "refused_seats",
    "takebacks",
    "split",
    "taken",
    "armor",
    "leaving",
    "offline",
    "lost_gateway",
    "dead_target",
    "toggle",
    "frames",
    "frames_crew",
    "hops",
    "hops_split",
)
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
    r"(?P<at>\S+ \S+) .*client_view_prune client=(?P<client>\d+) .*destroyedRoots=(?P<sent>\d+)"
)
ADOPTED = re.compile(r"(?P<at>\S+ \S+) .*client-view adopt client=(?P<client>\d+)")


def _text(path: Path) -> str:
    return path.read_text(errors="replace") if path.exists() else ""


class Probe:
    """The events a client's KeepViewProbe wrote."""

    def __init__(self, path: Path, since: float):
        self.path = path
        self.since = since * 1000  # the folder keeps the file of the row before

    def events(self) -> list[dict]:
        rows = []
        for line in self.path.read_text().splitlines() if self.path.exists() else []:
            try:
                row = json.loads(line)
            except ValueError:  # the line being written
                continue
            if row["t"] >= self.since:
                rows.append(row)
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

    def arrivals(
        self, blocks: dict[int, int], split_at: float, changed_at: float
    ) -> list[list]:
        """When each of these grids came into the scene for good, or its last state got all its blocks: seconds after the
        client's change of node (negative: before it) and after the split, blocks, entity id. The states are written every
        4 s only."""
        came: dict[int, float] = {}
        full: dict[int, float] = {}
        for row in self.events():
            grid = row.get("id")
            if grid not in blocks or row["t"] < split_at * 1000 - 5000:
                continue
            if row["e"] == "grid+":
                came[grid] = row["t"] / 1000
            elif row["e"] == "grid-":
                came.pop(grid, None)
                full.pop(grid, None)
            elif row["e"] == "state":
                if len(row["blocks"]) < blocks[grid]:
                    full.pop(grid, None)
                else:
                    full.setdefault(grid, row["t"] / 1000)

        def after(at: float | None) -> list:
            return (
                [None, None]
                if at is None
                else [round(at - changed_at, 1), round(at - split_at, 1)]
            )

        return sorted(
            (
                [*after(came.get(grid)), n, *after(full.get(grid))[:1], grid]
                for grid, n in blocks.items()
            ),
            key=lambda row: (row[0] is None, row[0] or 0),
        )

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
        heard = (
            set()
        )  # a block's first line says how it came, silent when it was just built: no sound stopped
        for row in self.events():
            at, kind, grid = row["t"], row["e"], row.get("id")
            inside = begin <= at <= end
            if kind == "sound":
                if inside and not row["playing"] and grid in heard:
                    playing[grid] = at
                elif row["playing"] and playing.get(grid):
                    name = "jukebox" if row["jukebox"] else "sound"
                    ms = result["sounds"].get(name, 0)
                    result["sounds"][name] = max(ms, round(at - playing.pop(grid)))
                heard.add(grid)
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


class Rig:
    def __init__(self, bench, keep: str):
        self.bench, self.keep = bench, keep
        self.legs: list[dict] = []
        self.killed: list[float] = []  # when the test killed the Gateway, Unix ms
        self.step = 0
        self.clients = [A, B]
        self.logged_off: set[int] = set()
        self.added: list[tuple[dict, str]] = (
            []
        )  # stations that a leg built, compared like the others
        self.dead: set[int] = set()  # the probe answers only with a body
        self.begun = time.time()

    # -- helpers ------------------------------------------------------

    def node(self, name: str, path: str, method: str = "GET"):
        cluster = self.bench.cluster
        if any(n.node_id == name for n in cluster.config.nodes):
            return cluster.node(name, path, method)
        # Started by node control: only the registry knows it.
        return cluster._request(method, f"/cluster{path}", cluster.node_endpoint(name))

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
            row = self.body(client)
            path = f"/test-position?entity={row['Character']}&relativeTo={grid}&x={x}&y=1.4&z={z}"
            try:
                self.node(row["Node"], path, "POST")
            except Exception as error:  # noqa: BLE001
                if "Unknown entity" not in str(error):
                    raise
                return False
            return True

        wait_until(put, 10, f"the body of {client} is on the node of its row")
        time.sleep(3)
        for _ in range(3):
            if not (_character(api) or {}).get("jetpack"):
                break
            api.set_input_state(keys=["X"], mode="enqueue")
            time.sleep(2)
        wait_until(
            lambda: self.body(client).get("Carrier") == grid,
            30,
            f"{client} stands on {grid}",
        )

    def follow(self, client: int, node: str) -> None:
        wait_until(lambda: self.session(client) == node, 30, f"{client} is on {node}")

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
        # CLUSTER_TEST_KEEP_SPARE=1: a second gyroscope with a battery at the rear, so a crash leaves the ship steerable.
        spare = os.environ.get("CLUSTER_TEST_KEEP_SPARE") == "1"
        if spare:
            print("SHIP: with a second gyroscope and a battery at the rear", flush=True)
        self.ship = self.spawn(
            "ship", (x, y, z), gravity=True, docked=True, spare=spare
        )
        self.ship["at"] = (x, y, z)
        self.station = self.spawn(
            "station",
            (x + 40, y - 30, z),
            static=True,
            extra=os.environ.get("CLUSTER_TEST_KEEP_EXTRA", "0"),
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
        self.probes = {
            client: Probe(
                bench.clients[client].data / "keep-view-probe.jsonl", self.begun
            )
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
            row["steers"] = client not in travelers or bool(
                _poll(lambda: self.steers(client), 15)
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
        shows new blocks and paint only once it is built again, with the key off as well. The paint of a ghost doesn't
        count, as the client may have a newer one than its node and still not the owner's.
        """
        probe = self.probes[client]
        result: dict = {}
        for made, name in (
            (self.ship, "ship"),
            (self.station, "station"),
            (self.rest, "rest"),
            (self.drift, "drift"),
            *self.added,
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
                    return parts[:2] + parts[3:] if parts and ghost else parts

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
        ship = self.ship["grid"]
        self.stand(A, ship, x=0, z=0)
        _enter_nearest_cockpit(self.bench, self.bench.apis[A])

    def there_and_back(self, name: str, grid: int, times: int = 1) -> None:
        for _ in range(times):
            for _ in range(2):
                self.leg(name, grid, N2 if self.owner(grid) == N1 else N1)

    def seated(self) -> None:
        self.sit()
        self.there_and_back("seated", self.ship["grid"])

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

    def held(
        self, name: str, seconds: float, midway=None, check=None, mps: float = 0
    ) -> dict:
        """The ship flies forward under the player's key and changes its node, and the target isn't ready for the player
        for so long. Samples the ship on its node and on the player's screen until the player steers again.
        mps: the player lets go of the key at that speed, and the ship coasts on.
        check: what tells that, True or False, or a text when nobody could steer this ship any more.
        """
        check = check or (lambda: self.steers(A))
        bench, api, ship = self.bench, self.bench.apis[A], self.ship["grid"]
        self.sit()
        source = self.owner(ship)
        target = N2 if source == N1 else N1
        begun = (_session_of(bench, A) or {}).get("connectedAt")
        self.node(target, "/debug/hold-adopt?on=true", "POST")
        api.set_input_state(keys=["W"], mode="override")
        if mps:
            _poll(
                lambda: self.node(source, f"/keep-view-state?grid={ship}")["speed"]
                >= mps,
                4,
                interval=0.05,
            )
            api.clear_input_state()
        else:
            time.sleep(4)
        start, rows, arrived, steers = time.time(), [], None, False
        bench.cluster.post(f"/registry/units/pin?unit={ship}&node={target}")
        held, wrecked = True, None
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
                    answer = _try(check)
                    steers = answer is True
                    wrecked = answer if isinstance(answer, str) else None
                    if steers or wrecked:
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
        if wrecked:
            # Its own outcome: the row must not pass, and it says nothing about the software.
            bench.check(f"{name}: the source holds no mark", not sent, json.dumps(sent))
            bench.check(
                f"{name}: UNDECIDED, {wrecked}", False, json.dumps(result)[:300]
            )
        else:
            bench.check(
                f"{name}: the player steers again and the source holds no mark",
                steers and not sent,
                json.dumps(result)[:300],
            )
        return result

    def obeys(self, ship: int) -> dict:
        """Whether the ship rolls the way the player's roll keys say: around its long axis with Q to the left, with E to
        the right, each clearly apart from its spin right before, without a key. A tumbling wreck spins on its own.
        """
        api, result = self.bench.apis[A], {}

        def spins(key: str | None, seconds: float) -> list[float]:
            rows, begin = [], time.time()
            if key:
                api.set_input_state(keys=[key], mode="override")
            try:
                # Without a key until the gyroscopes have stopped what the last key did, or the time is up.
                while time.time() - begin < seconds and (
                    key or len(rows) < 6 or max(rows[-4:]) - min(rows[-4:]) > 0.02
                ):
                    there = self.node(
                        self.owner(ship), f"/keep-view-control?grid={ship}"
                    )
                    rows.append(round(there["spin"][2], 4))
                    time.sleep(0.2)
            finally:
                if key:
                    api.clear_input_state()
            return rows

        # Backward is +Z: a roll to the left turns counterclockwise as seen from behind.
        for key, sign in (("Q", 1), ("E", -1)):
            free, held = spins(None, 8), spins(key, 2)
            apart = max(0.2, 3 * (max(free[-4:]) - min(free[-4:])))
            result[key] = {
                "free": free,
                "held": held,
                "apart": round(apart, 4),
                "ok": sign * (held[-1] - free[-1]) > apart,
            }
        result["ok"] = result["Q"]["ok"] and result["E"]["ok"]
        print(f"OBEYS {ship} {json.dumps(result)}", flush=True)
        return result

    def wreck_steers(self) -> bool | str:
        """steers for a ship that hit something: a text if its cockpit, its gyroscopes or their power are gone."""
        ship = self.ship["grid"]

        def lacks() -> list[str]:
            parts = self.node(self.owner(ship), f"/keep-view-control?grid={ship}")[
                "parts"
            ]
            has = {
                "cockpit": any(
                    p["type"] == "LargeBlockCockpit" and p["functional"] for p in parts
                ),
                "gyro or power": any(
                    p["type"] == "LargeBlockGyro" and p["working"] for p in parts
                ),
            }
            return [name for name, there in has.items() if not there]

        # Power may take a moment to find its new way.
        for _ in range(5):
            if not (gone := lacks()):
                return self.obeys(ship)["ok"]
            time.sleep(1)
        print(f"WRECK lacks {gone}, the body obeys: {_try(self.steers, A)}", flush=True)
        return f"not steerable, {' and '.join(gone)} gone"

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

    def frames(self) -> None:
        """What a change costs the other players of both nodes: the longest frame of each around it, against the seconds
        before. With a big station in view: CLUSTER_TEST_KEEP_EXTRA=50000. frames_crew: three clients leave together.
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

        for _ in range(int(os.environ.get("CLUSTER_TEST_KEEP_CHANGES", "6"))):
            source = self.owner(ship)
            target = N2 if source == N1 else N1
            starts = [{n: log.stat().st_size for n, log in logs.items()}]
            time.sleep(8)
            starts.append({n: log.stat().st_size for n, log in logs.items()})
            hashed = {n: (self.node(n, "/keep-view").get("hashed")) for n in logs}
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
                }
            rows.append(row)
            print("FRAMES " + json.dumps(row), flush=True)
        self.bench.record("frames", rows)

    frames_crew = frames

    def moving(self) -> None:
        # The case before may have left the ship in flight, and the way to the seat is looked up only once.
        ship = self.ship["grid"]
        grids = f"{ship},{self.ship['docked']},{self.ship['top']}"
        self.node(self.owner(ship), f"/shadow-test-push?grids={grids}&mps=0", "POST")
        self.sit()
        self.changes("moving", int(os.environ.get("CLUSTER_TEST_KEEP_CHANGES", "10")))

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

    def lost_view(self, client: int, begin: float) -> dict:
        """The grids that left the client's scene since `begin` (Unix ms), by name: ms, -1 when they stayed away."""
        end = time.time() * 1000
        return self.probes[client].leg(begin, end, self.watched)["gone"]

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

    def grids(self, name: str) -> dict[int, dict]:
        """{grid: {blocks, ghost}} of everything a node has."""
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
        # The first one is the scene.
        begun: list[dict] = [{"at": 0, "grids": {*self.grids(N1), *self.grids(N2)}}]
        kills: list[dict] = []

        def kill_node(slot: str) -> None:
            has = {g for g, r in self.grids(slot).items() if not r["ghost"]}
            kills.append({"at": time.time(), "grids": has})
            bench.cluster.kill(slot=slot)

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

            def one_body(to: str) -> None:
                """After client A's change of node every player has one body, on one node."""
                there: dict[int, list[str]] = {}

                def once() -> bool:
                    there.clear()
                    for name in (N1, N2):
                        for who, rows in self.bodies(name).items():
                            alive = [name for row in rows if not row["dead"]]
                            if who and alive:
                                there.setdefault(who, []).extend(alive)
                    return len(there) >= len(self.clients) and all(
                        len(on) == 1 for on in there.values()
                    )

                bench.check(
                    f"split {text}: one body per player after the change to {to}",
                    bool(_poll(once, 30, interval=0.5)),
                    json.dumps(there),
                )

            known = set(self.grids(N2)) | set(self.grids(N1))
            begun.append({"at": time.time(), "grids": set()})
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
                    if grid not in known and not row["ghost"]:
                        owned[grid] = row["blocks"]
                return len(owned) >= (6 if again else 5)

            wait_until(parts, 60, "it fell apart", 0.1)
            split_at = changed_at = time.time()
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
                        # At most one new block, which a ghost doesn't show.
                        if n - shows.get(g, {}).get("blocks", 0) not in (0, 1)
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
                kill_node(N2)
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
                changed_at = time.time()
                one_body(N2)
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
            begun[-1]["grids"] = {whole, *owned}
            row = {
                "round": text,
                "at": begun[-1]["at"],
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

            held: list[list[float]] = []

            def complete() -> bool:
                if travels:
                    status = _try(self.node, N2, "/keep-view") or {}
                    held.append(
                        [
                            round(time.time() - changed_at, 1),
                            (status.get("waiting") or {}).get(str(A), 0),
                        ]
                    )
                for client, probe in self.probes.items():
                    shown_now = probe.grids()
                    lacks[client % 10] = {
                        g: there[g]["blocks"]
                        - (len(probe.state(g)) if g in shown_now else 0)
                        # A ghost shows a new block only once it is built again.
                        for g in here
                    }
                return not any(any(each.values()) for each in lacks.values())

            # The stations of all the rounds are around, and what a client doesn't have yet waits behind their blocks.
            start = time.time()
            _poll(complete, 120, interval=2)
            row["clients complete after"] = round(time.time() - start, 1)
            at_limit = {
                c: {g: n for g, n in each.items() if n} for c, each in lacks.items()
            }
            if any(n >= 14 for each in at_limit.values() for n in each.values()):
                # Whether it comes late or never: the check below fails either way.
                print(
                    f"SPLIT MISSING {text} at the limit: {json.dumps(at_limit)}",
                    flush=True,
                )
                late = bool(_poll(complete, 120, interval=2))
                row["complete late"] = round(time.time() - start, 1) if late else None
                print(f"SPLIT LATE {text}: {row['complete late']}", flush=True)
            row["changed after"] = round(changed_at - split_at, 1)
            row["parts"] = {
                client % 10: probe.arrivals(here, split_at, changed_at)
                for client, probe in self.probes.items()
            }
            row["held for A"] = held
            row["doubled"] = {c % 10: self.doubled(c) for c in self.clients}
            row["not once"] = self.not_once(owned, [N1] if kill else [N1, N2])
            row["clients lack"] = at_limit
            if travels:
                row["A showed"] = shown_before
                self.pin(self.ship["grid"], N1)
                self.follow(A, N1)
                one_body(N1)
            if text.endswith("w"):
                time.sleep(140)  # unit.saveSeconds is 120
                kill_node(N1)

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
            for client, probe in self.probes.items():
                found = lost_grids(probe.events(), begun, kills)
                found["list"] = found["list"][:12]
                if found["gaps"]:
                    print(
                        f"SPLIT GONE {text} {client % 10} {json.dumps(found)}",
                        flush=True,
                    )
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
        ends = {c % 10: self.doubled(c) for c in self.clients}
        print(f"SPLIT doubled {json.dumps(ends)}", flush=True)
        self.check_shown("split", begun, kills)
        bench.check(
            "split: no client got a component of an entity twice",
            not any(each["component"] for each in ends.values()),
            json.dumps(ends),
        )
        bench.check(
            "split: no client got a grid, block, character or inventory twice",
            not any(each["whole"] for each in ends.values()),
            json.dumps(ends),
        )

    def check_shown(self, leg: str, rounds: list[dict], kills: list[dict]) -> None:
        """No client stops showing a grid of an older round. A node that stands still for some seconds lets its neighbor
        drop the ghosts, and the clients there lose the grids."""
        gone = {
            c % 10: lost_grids(probe.events(), rounds, kills)
            for c, probe in self.probes.items()
        }
        self.bench.record(f"{leg}-gone", {"kills": [k["at"] for k in kills], **gone})
        for client, found in gone.items():
            self.bench.check(
                f"{leg}: client {client} shows the grids of older rounds all the time",
                not found["gaps"],
                json.dumps(found),
            )

    def doubled(self, client: int) -> dict[str, int]:
        """What the client's game log says it has got while it had it: whole objects, and components of entities. A state
        group has a line of its own and counts with the object before it."""
        found, kind = {"whole": 0, "component": 0}, "whole"
        for path in self.bench.clients[client].game_logs():
            if path.stat().st_mtime <= self.begun:
                continue
            for what in re.findall(
                r"Replicated object already exists adding : (\S+)", _text(path)
            ):
                if "StateGroup" not in what:
                    kind = "component" if "EntityComponent" in what else "whole"
                found[kind] += 1
        return found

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
            # The armor block is new, and a ghost doesn't show it.
            return two is not None and two <= one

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

        self.change(grid)  # a block that node-2's ghost doesn't show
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

            begin = time.time() * 1000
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
                "gone": [self.lost_view(c, begin) for c in self.clients],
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
        blinks = [[r["number"], r["gone"]] for r in rows if any(r["gone"])]
        self.bench.check(
            f"{rounds} take-backs: no grid leaves a client's scene",
            not blinks,
            f"{len(blinks)}: {json.dumps(blinks[:1])}"[:700],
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

            begin = time.time() * 1000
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
                if there not in (None, "dead") and client not in self.logged_off:
                    gone = self.lost_view(client, begin)
                    self.bench.check(
                        f"{case}: no grid leaves {name}'s scene",
                        not gone,
                        json.dumps(gone),
                    )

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
        """How often a client left a node, and when it didn't get all that the node still removed. They can come late:
        the Gateway keeps them until the next node is ready."""
        gone = {
            client: [
                (row["t"], row["destroyed"])
                for row in probe.events()
                if row["e"] == "replicables"
            ]
            for client, probe in self.probes.items()
        }
        left, adopted, lost = [], [], []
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
            # They died with the Gateway, between two nodes: the client joined again and loaded everything anew. What it
            # has left over in the end is checked by strays().
            if any(at < killed < (back or killed + 1) for killed in self.killed):
                continue
            back = back or at
            rows = [each for each in gone[client] if at - 50 < each[0] < back + 5000]
            # The removals come together; the old copy of the body goes a little later.
            got = sum(count for t, count in rows if t < rows[0][0] + 100)
            if got < int(row["sent"]):
                lost.append([row["node"], row["at"], row["sent"], got])
        return len(left), lost

    def strays(self, client: int) -> dict[str, str] | None:
        """What the client has although its node doesn't count it as given to that client: {network id: type}."""
        has = self.objects(client)
        given = _try(self.node, self.session(client), f"/keep-view-ids?client={client}")
        if has is None or given is None:
            return None
        return {k: v for k, v in has.items() if int(k) not in given}

    def objects(self, client: int) -> dict[str, str] | None:
        """What the client has of its node's objects: {network id: type}."""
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
        return rows[-1] if rows else None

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

        def state(grid: int) -> dict:
            there = _try(self.node, self.owner(grid), f"/keep-view-state?grid={grid}")
            return (there or {}).get("blocks") or {}

        def blocks(grid: int) -> int:
            return len(state(grid))

        # The check itself first, on a whole ship at rest, out of the way and with gravity to stand in.
        x, y, z = self.ship["at"]
        control = self.spawn("whole", (x - 170, y, z), gravity=True)["grid"]
        self.stand(A, control, x=0, z=0)
        _enter_nearest_cockpit(self.bench, self.bench.apis[A])
        whole_ship = self.obeys(control)
        self.bench.check(
            "wall: a whole ship obeys the roll keys",
            whole_ship["ok"],
            json.dumps(whole_ship)[:300],
        )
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
        # CLUSTER_TEST_KEEP_WALL_MPS: a softer hit that leaves the ship its cockpit, some 10 s after the change (the slabs reach 50 m towards it).
        mps = float(os.environ.get("CLUSTER_TEST_KEEP_WALL_MPS", 0))
        far = 10 * mps + 70 if mps else 380
        x, y, z = (p + d / length * far for p, d in zip(here, way))
        station = self.spawn("wall", (x, y + 12.5, z), static=True, extra=6000)["grid"]
        self.bench.cluster.post(f"/registry/units/pin?unit={station}&node=")
        before = {"ship": blocks(ship), "station": blocks(station)}
        whole = state(ship)
        self.node(N1, f"/fast-test-dampeners?grid={ship}&enabled=false", "POST")
        self.held("wall", 45, check=self.wreck_steers, mps=mps)
        after = {"ship": blocks(ship), "station": blocks(station)}
        self.bench.record("wall-blocks", {"before": before, "after": after})
        print(f"WALL before={before} after={after}", flush=True)
        self.control(ship, whole, state(ship))

    def control(self, ship: int, whole: dict, left: dict) -> None:
        """Prints what a player needs to turn the wreck, and who controls it on the node and on the client."""
        api, node = self.bench.apis[A], self.owner(ship)
        gone = {
            at: row.split("|")[0]
            for at, row in whole.items()
            if at not in left
            and row.startswith(
                ("LargeBlockGyro", "LargeBlockBat", "LargeBlockSmallGen", "LargeBlockC")
            )
        }
        clients = (_try(self.bench.cluster.node, node, "/clients") or {}).get("clients")
        view = _try(api.get_view) or {}
        result = {
            "gone": gone,
            "ship": _try(self.node, node, f"/keep-view-control?grid={ship}"),
            "node": [r for r in clients or [] if r.get("clientId") == A],
            "body": self.body(A),
            "client": {
                "character": _try(_character, api),
                **{
                    key: view.get(key)
                    for key in (
                        "controlledEntityId",
                        "controlledEntityName",
                        "localCharacterId",
                        "cameraController",
                    )
                },
            },
        }
        self.bench.record("wall-control", result)
        print(f"CONTROL {json.dumps(result)}", flush=True)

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

    def broken(self) -> None:
        """A sits in a ship that comes to node-2, which is not ready for A, and breaks apart there. The cockpit comes back
        to node-1 as a unit of its own. SE-3143: node-1 still marks A as gone with the ship: the drop of that switch must not close
        the body in the seat that came back.
        """
        bench = self.bench
        x, y, z = self.ship["at"]
        self.follow(A, N1)
        ship = self.spawn("broken", (x, y + 150, z))["grid"]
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
        start = time.time()
        try:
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
            self.pin(piece, N1)
            back = round(time.time() - start, 1)
            dropped = _poll(
                lambda: fresh(node, f"character of client {A} dropped: body"), 40
            )
        finally:
            self.node(N2, "/debug/hold-adopt?on=false", "POST")
        # The second switch takes A's view back to node-1. When that fails, A is reconnected 20 s later.
        ended = _poll(
            lambda: fresh(gateway, f"character_follow client={A} unit={piece}"), 40
        )
        time.sleep(3)
        seated = _poll(
            lambda: (
                self.session(A) == N1
                and (_character(bench.apis[A]) or {}).get("state") == "sitting"
            ),
            90,
        )
        time.sleep(5)
        after = pilot(N1)
        api = bench.apis[A]
        api.set_input_state(keys=["Q"], mode="override")
        try:
            steers = _poll(
                lambda: (
                    _try(self.node, N1, f"/keep-view-state?grid={piece}").get("spin", 0)
                    > 0.01
                ),
                15,
                interval=0.2,
            )
        finally:
            api.clear_input_state()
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
            "ended": [line[-200:] for line in ended or []],
            "seated": bool(seated),
            "steers": bool(steers),
        }
        for word in ("orce reconnect", "world-ready", "disconnected"):
            for line in fresh(gateway, word, str(A)):
                print("BROKEN " + line[:200], flush=True)
        bench.record("broken", result)
        print("BROKEN " + json.dumps(result), flush=True)
        bench.check(
            "broken: node-1 dropped its mark of the first switch after the cockpit was back",
            bool(dropped) and before.get("grid") == ship,
            json.dumps(result["dropped"]),
        )
        bench.check(
            "broken: the pilot lives in the seat that came back, with the same body and items",
            after.get("grid") == piece
            and after.get("dead") is False
            and after.get("items") == before.get("items")
            and any("SteelPlate 7" in item for item in before.get("items") or []),
            json.dumps({"before": before, "after": after}),
        )
        bench.check(
            "broken: the player stays connected, on node-1, and steers the part with the cockpit",
            bool(ended)
            and bool(seated)
            and bool(steers)
            and result["session"] == N1
            and not result["reconnected"]
            and not result["forced"],
            json.dumps(result)[:400],
        )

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

    def hops_split(self) -> None:
        self.hops(split=True)

    def hops(self, split: bool = False) -> None:
        """New objects are still queued for A when it leaves, and it is back before all of them can have arrived."""
        self.sit()
        ship = self.ship["grid"]
        if self.owner(ship) != N2:
            self.leg("hops-fetch", ship, N2)
        x, y, z = self.ship["at"]

        def left_lines() -> list[str]:
            """What node-2 logged each time A left it, in its game log."""
            if self.bench.log_mirror:
                self.bench.log_mirror.sync()
            return [
                line
                for path in sorted(
                    self.bench.run_root.glob(
                        f"{N2}-data*/SpaceEngineersDedicated_*.log"
                    )
                )
                for line in _text(path).splitlines()
                if f"Gateway detached client {A} " in line
            ]

        # A client never has the bodies' MyCharacterClosestDetectorComponent, which its node counts as given: what every
        # client lacks before the first hop is no loss.
        never = {c: set((self.lacks(c) or {}).get("objects", ())) for c in self.clients}
        never = set.intersection(*never.values())
        print(f"HOPS never on a client: {sorted(never)}", flush=True)
        # The first one is the scene.
        begun: list[dict] = [{"at": 0, "grids": {*self.grids(N1), *self.grids(N2)}}]
        for number in range(int(os.environ.get("CLUSTER_TEST_KEEP_ROUNDS", "4"))):
            name, known = f"new{number}", len(left_lines())
            made: dict = {}
            older = set().union(*(each["grids"] for each in begun))
            begun[-1]["grids"] |= {*self.grids(N1), *self.grids(N2)} - older
            begun.append({"at": time.time(), "grids": set()})
            grids = [
                m["grid"] for m in (self.ship, self.station, self.rest, self.drift)
            ]
            stop, failed, built = threading.Event(), [], []

            def work() -> None:
                turn = 0
                while not stop.wait(0.15):
                    for grid in list(grids):
                        # A grid between two nodes takes no change: the next round of the loop meets it again.
                        if _try(self.change, grid, grow=not split):
                            failed.append(grid)
                    # A new network object on one of the first four grids: ten each per round at most, a floor has 48 places.
                    turn += 1
                    if not split and turn % 3 == 0 and len(built) < 40:
                        grid = grids[turn // 3 % 4]
                        path = f"/keep-view-programmable?grid={grid}&count=1"
                        answer = _try(lambda: self.node(self.owner(grid), path, "POST"))
                        if "blocks" in answer:
                            built.append(answer["blocks"][0])

            def there_and_back() -> None:
                worker = threading.Thread(target=work, daemon=True)
                worker.start()
                # On the node that A is about to leave.
                made.update(
                    self.node(
                        N2,
                        f"/keep-view-spawn?x={x}&y={y + 150 + 60 * number}&z={z}&name={name}&static=true&extra=6000",
                        "POST",
                    )
                )
                grids.append(made["grid"])
                for seconds in (0.5 + number % 4, 0, 1, 3):
                    time.sleep(seconds)
                    self.pin(ship, N1 if self.owner(ship) == N2 else N2)
                self.follow(A, N2)
                self.pin(made["grid"], N2)
                stop.set()
                worker.join(30)
                if split:
                    return  # the grids fall apart: they are compared below, all of them
                self.added.append((made, name))
                # One change to every grid with the views at rest: an object the client lacks shows an old state.
                for grid in grids:
                    self.change(grid, grow=True)

            self.leg("hops", ship, "four times", move=there_and_back)
            left = left_lines()[known:]
            for line in left:
                print(f"HOPS {line[:260]}", flush=True)
            print(
                f"HOPS changes={self.step} refused={len(failed)} newBlocks={len(built)}",
                flush=True,
            )
            waiting = [
                int(n)
                for line in left
                for n in re.findall(r"(?:droppedNewObjects|queuedPackets)=(\d+)", line)
            ]
            self.bench.check(
                f"hops: messages for A were still queued when it left node-2 (round {number + 1})",
                bool(waiting) and max(waiting) > 0,
                f"{len(left)} times left, queued {waiting}",
            )
            if split:
                time.sleep(18)  # the leg has waited 12 s already
                self.compare_all(number + 1)
                continue
            for client in self.clients:
                self.settle(client)
                lacks: dict = {}

                def complete() -> bool:
                    lacks.clear()
                    lacks.update(self.lacks(client) or {"no answer": 1})
                    if "objects" in lacks:
                        lacks["objects"] = sorted(set(lacks["objects"]) - never)
                    return lacks == {"objects": []}

                _poll(complete, 30)
                self.bench.check(
                    f"hops: client {client % 10} has every object its node has given it (round {number + 1})",
                    lacks == {"objects": []},
                    json.dumps(lacks)[:500],
                )

        self.check_shown("hops", begun, [])

    def compare_all(self, number: int) -> None:
        """Every grid that one of the clients shows, against the client's own node and the grid's owner."""
        there = {client: probe.grids() for client, probe in self.probes.items()}
        for client, probe in self.probes.items():
            home, wrong = self.session(client), []
            for grid in sorted(set().union(*there.values())):

                def differs() -> dict | None:
                    ours = (
                        _try(self.node, home, f"/keep-view-state?grid={grid}") or {}
                    ).get("blocks") or {}
                    grids = probe.grids()
                    shown = probe.state(grid) if grid in grids else {}
                    if not ours and grid not in grids or set(ours) == set(shown):
                        return None
                    owner = _try(self.owner, grid)
                    return {
                        "grid": grid,
                        "client": len(shown) if grid in grids else "no grid",
                        "node": len(ours),
                        "ownNode": home,
                        "owner": owner if isinstance(owner, str) else None,
                        "lacks": sorted(set(ours) - set(shown))[:3],
                        # Blocks with an entity id of their own: another grid on the client may still hold it.
                        "lacksEntities": sum(
                            "Armor" not in ours[at] for at in set(ours) - set(shown)
                        ),
                        "tooMany": sorted(set(shown) - set(ours))[:3],
                    }

                # A big grid's state is written every 4 s only.
                if not _poll(lambda: differs() is None, 6):
                    wrong.append(differs())
            print(
                f"SPLIT round={number} client={client % 10} grids={len(there[client])} wrong={json.dumps(wrong)}",
                flush=True,
            )
            errors = sum(
                len(re.findall("^.*DuplicateIdException", _text(path), re.M))
                for path in self.bench.clients[client].game_logs()
                if path.stat().st_mtime > self.begun
            )
            print(
                f"SPLIT round={number} client={client % 10} duplicateIds={errors}",
                flush=True,
            )
            self.bench.check(
                f"split: client {client % 10} got no entity id twice (round {number})",
                errors == 0,
                f"{errors} DuplicateIdException since the start",
            )
            hollow = [
                each
                for each in wrong
                if each and each["client"] != "no grid" and each["lacksEntities"]
            ]
            self.bench.check(
                f"split: no grid of client {client % 10} lacks blocks with an entity id (round {number})",
                not hollow,
                json.dumps(hollow)[:600],
            )
            self.bench.check(
                f"split: client {client % 10} shows every grid as its node has it (round {number})",
                not [each for each in wrong if each],
                json.dumps(wrong)[:600],
            )

    def settle(self, client: int) -> None:
        """Gives the client's node 20 s to match what it still holds for the client. What is left then is printed with its
        type, and once more 30 s later."""

        def held() -> int | None:
            status = _try(self.node, self.session(client), "/keep-view") or {}
            return (status.get("waiting") or {}).get(str(client), 0)

        begin = time.time()
        if _poll(lambda: held() == 0, 20):
            print(f"SETTLE {client % 10} after {time.time() - begin:.0f} s", flush=True)
            return
        for wait in (0, 30):
            time.sleep(wait)
            print(
                f"SETTLE {client % 10} not: {held()} held after {time.time() - begin:.0f} s, on the client "
                f"without being given: {json.dumps(self.strays(client))[:1500]}",
                flush=True,
            )

    def lacks(self, client: int) -> dict | None:
        """What the client's node counts as given to it although the client doesn't have it: {objects: [network ids]}."""
        given = _try(self.node, self.session(client), f"/keep-view-ids?client={client}")
        has = self.objects(client)
        if given is None or has is None:
            return None
        return {"objects": sorted(set(given) - {int(k) for k in has})}

    def verdict(self) -> None:
        bench = self.bench
        bench.record("legs", self.legs)
        for client, probe in self.probes.items():
            shutil.copy(probe.path, bench.dir / f"probe-{client}.jsonl")
        rows = [
            (f"{leg['leg']}>{leg['to']} {who}", row)
            for leg in self.legs
            for who, row in leg["clients"].items()
        ]
        # Red until SE-3127 is done, under a name of its own: the ghost that B watches is fetched again.
        watchers = [
            (name, row)
            for name, row in rows
            if name.startswith("leaving") and not row["travels"]
        ]
        if watchers:
            # A list: a leg that runs twice has one name.
            reloads = [
                [name, row["gone"]] for name, row in watchers if row["recreated"]
            ]
            bench.check(
                "KNOWN (SE-3127): a watcher sees no reload after the split",
                not reloads,
                f"{len(reloads)} of {len(watchers)}, ms gone: {json.dumps(reloads)}",
            )
            rows = [
                (
                    name,
                    (
                        {**row, "gone": {}, "recreated": {}}
                        if (name, row) in watchers and row["recreated"]
                        else row
                    ),
                )
                for name, row in rows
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
        if (
            lost
        ):  # a client may have left a node just now: read again once the 5 s that it has are over
            time.sleep(6)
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
            bench.check(
                f"client {client % 10} has nothing left that its node hasn't given it",
                bool(clean),
                json.dumps(found[-1])[:500],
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
                for section in ("keep-view", "keep-view-ready", "returned-pilot"):
                    result = _try(self.node, name, f"/self-test?section={section}")
                    bench.check(
                        f"{name}: self-test {section}",
                        (result or {}).get("ok") is True,
                        json.dumps(result)[:300],
                    )


def _without_spawns(bench) -> Path:
    """The world of the run without cargo ships and global encounters. The split leg takes every new grid of a node as a
    part of its station, and what the game had spawned kilometers away became one."""
    source = Path(
        bench.cluster.config.world_template
        or bench_module.HOST.package / "examples/Cluster-Simple"
    )
    target = (
        bench.run_root.parent
        / f"{bench.run_root.name}-templates"
        / f"{source.name}-no-spawns"
    )
    if target.exists():
        shutil.rmtree(target)
    shutil.copytree(source, target)
    for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = target / name
        text = path.read_text()
        for setting, value in (
            ("CargoShipsEnabled", "false"),
            ("GlobalEncounterCap", "0"),
        ):
            text, count = re.subn(
                f"<{setting}>[^<]*</{setting}>", f"<{setting}>{value}</{setting}>", text
            )
            assert count == 1, f"{name}: {setting}"
        path.write_text(text)
    return target


def p2_keep_view(bench) -> None:
    """The suite's entry; CLUSTER_TEST_KEEP_VIEW=true|false and CLUSTER_TEST_KEEP_LEGS=a,b choose as the options do."""
    bench.cluster.config.world_template = _without_spawns(bench)
    run(
        bench,
        os.environ.get("CLUSTER_TEST_KEEP_VIEW", "default"),
        os.environ.get("CLUSTER_TEST_KEEP_LEGS", ",".join(LEGS)).split(","),
    )


p2_keep_view.regular_nodes = 2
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
    if {"rotate", "taken"} & set(legs):
        bench.start_cluster()  # all of it, or node control stays off
    else:
        bench.start_cluster(nodes=[N1, N2, "wa-1"])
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
            row = rig.body(client)
            bench.cluster.post(
                f"/registry/character-units/follow?client={client}&source={N2}&target={N1}&unit=0&grant=-1"
            )
            rig.follow(client, N1)
    rig.no_trash()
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
        try:
            check_given(rig, name)
        except Exception as error:  # noqa: BLE001 - the other legs still tell something
            bench.check(f"{name}: what its clients lack", False, repr(error)[:300])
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
