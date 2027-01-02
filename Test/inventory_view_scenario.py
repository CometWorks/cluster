"""SE-3481: a player's own inventory on their client against the server's, item by item.

    python Test/inventory_view_scenario.py [--single] [--legs NAME,...] [--rounds 5] [--rtt 250] [--jitter 20] [--loss 1]
        [--slabs 1500] [--seed 1]

One client on a base in space: two nodes and the World Authority, or with --single one server without the cluster as the
control. The client reaches the server through a UDP relay that adds the round trip, the jitter and the loss. The server's
half of InventoryProbe and the client's read the same inventory: item ids, types, amounts and the order of the stacks. After
each step both lists have to become equal within SETTLE seconds, and again after one more item, as a client that waits for an
older change shows the difference only then. Each DIFF line has both lists.

Legs: moves (between the body and a container, several within a second), respawn (at the base's medical room, then moves),
buy (in the Store), hop (the base to the other node and back within seconds, moves meanwhile), hop_buy (a purchase right after
each change), hop_seated (in the cockpit), respawn_hop (a change right after a respawn), stream (the player comes back to the
base from far away, and its container changes while the client gets the base), login (the same with the player in the base's
seat and logging in, for the body as well), late (the client gets an inventory later than its grid; only the cluster adds it
again), station (the player comes to the base and changes the node with it while the client still loads a station nearby with
many containers, which change all the time), station_stay (the same without the node change), station_late (all containers of
the station come later than the station: what that costs), load_hop (the base changes its node while a player who logged in
seated still loads it), quick (six changes in a row, seated, with changing items), storm (changes of the node that overlap,
while the player sits, stands and gets items), datapad (a long text, the largest item there is, and what the player gets
after it), cyrillic (the same with two bytes a character: fails on the game's own server too, so ask for it). With --single the hop legs run
without the change.

The station leg with node-2 in another region, 220 ms of round trip away:

    CLUSTER_MR_REGIONS=1 .venv/bin/python multiregion/rig.py --bed netns --delay on P2-INVENTORY-VIEW-REGION

CLUSTER_TEST_INVENTORY="--legs hop,hop_seated --rounds 8" runs other legs there.
"""

from __future__ import annotations

import argparse
import heapq
import json
import multiprocessing
import multiprocessing.pool
import os
import random
import select
import shutil
import socket
import subprocess
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import bench as bench_module  # noqa: E402
from bench import HOST, wait_until  # noqa: E402
from character_units_scenario import CONFIG, unit_owner  # noqa: E402
from multiregion import remote as multiregion  # noqa: E402
from rotation_aboard_scenario import node_at  # noqa: E402
from scenarios_core import CLIENT_ID  # noqa: E402
from scenarios_wa import _session as _session_of  # noqa: E402

PROBE = Path(__file__).parent / "InventoryProbe"
N1, N2 = "node-1", "node-2"
SETTLE = 12
GOODS = (
    "Component/SteelPlate",
    "Ingot/Iron",
    "Component/Construction",
    "Ore/Ice",
    "Component/Motor",
)
LEGS = (
    "moves",
    "respawn",
    "buy",
    "hop",
    "hop_buy",
    "hop_seated",
    "respawn_hop",
    "stream",
    "login",
    "load_hop",
    "quick",
    "storm",
    "datapad",
    "cyrillic",
    "late",
    "station",
    "station_stay",
    "station_late",
)
AT = (3000.0, 400.0, 3000.0)
STATION = (4500.0, 400.0, 3000.0)  # its unit stays when the base goes


def relay(
    port: int,
    target: str,
    rtt: float,
    jitter: float,
    loss: float,
    seed: int,
    sent,
) -> None:
    """Passes datagrams on between whoever sends to the port and the target, each half a round trip later."""
    chance = random.Random(seed)
    host, _, number = target.rpartition(":")
    there = (host, int(number))
    front = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    front.bind(("127.0.0.1", port))
    back: dict[tuple, socket.socket] = {}
    owner: dict[socket.socket, tuple] = {}
    queue: list = []
    count = 0
    while True:
        wait = max(0.0, queue[0][0] - time.monotonic()) if queue else 0.5
        for ready in select.select([front, *owner], [], [], wait)[0]:
            try:
                data, sender = ready.recvfrom(65535)
            except OSError:
                continue
            if ready is front:
                if sender not in back:
                    back[sender] = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
                    back[sender].bind(("127.0.0.1", 0))
                    owner[back[sender]] = sender
                way = (back[sender], there)
            else:
                way = (front, owner[ready])
                sent.value += len(data)
            if chance.random() * 100 < loss:
                continue
            count += 1
            due = time.monotonic() + (rtt / 2 + chance.uniform(-jitter, jitter)) / 1000
            heapq.heappush(queue, (due, count, data, way))
        while queue and queue[0][0] <= time.monotonic():
            _, _, data, (out, to) = heapq.heappop(queue)
            try:
                out.sendto(data, to)
            except OSError:
                pass


class Probe:
    """One side's InventoryProbe."""

    number = 0

    def __init__(self, data: Path):
        self.path = data / "inventory-probe"

    def __call__(self, *command, timeout: float = 30) -> dict:
        Probe.number += 1
        number = str(Probe.number)
        new = self.path.with_suffix(".writing")
        new.write_text(" ".join(map(str, (number, *command))))
        new.replace(self.path.with_suffix(".ask"))
        end = time.monotonic() + timeout
        while time.monotonic() < end:
            try:
                got, _, text = (
                    self.path.with_suffix(".answer").read_text().partition(" ")
                )
            except FileNotFoundError:
                got = ""
            if got == number:
                answer = json.loads(text)
                if "error" in answer:
                    raise RuntimeError(f"{command}: {answer['error']}")
                return answer
            time.sleep(0.02)
        raise TimeoutError(f"no answer to {command} in {self.path.parent}")


def build() -> Path:
    """The server's half as a compiled plugin."""
    # The bed's other side has its own run root and sees everything else.
    root = HOST.test_root.parent if multiregion.enabled() else HOST.test_root
    out = root / "inventory-probe"
    folder = out / "InventoryProbe"
    subprocess.run(
        ["dotnet", "build", str(PROBE / "InventoryProbe.csproj"), "-c", "Release", "--nologo", "-v", "q",
         f"-p:ClusterPlugins={HOST.package / 'plugins'}", f"-p:Magnetar={HOST.magnetar}", "-o", str(out / "build")],
        check=True,
    )  # fmt: skip
    folder.mkdir(parents=True, exist_ok=True)
    shutil.copy2(out / "build/InventoryProbe.dll", folder)
    shutil.copy2(PROBE / "InventoryProbe.xml", folder)
    extra = os.environ.get("CLUSTER_EXTRA_PLUGINS", "")
    os.environ["CLUSTER_EXTRA_PLUGINS"] = ",".join(
        filter(None, (extra, f"node:{folder}"))
    )
    return folder


class Rig:
    def __init__(self, bench, args, probe: Path):
        self.bench, self.args = bench, args
        self.chance = random.Random(args.seed)
        self.rows: list[dict] = []
        self.message = (
            None  # how many changes the server sent of the last body's inventory
        )
        if args.single:
            from scenarios_planet import start_standalone

            local = [
                Path(os.environ["DIRECT_TRANSPORT_BINARIES"]),
                *(Path(folder) for folder in args.server_plugins.split(",") if folder),
                probe,
            ]
            self.single = start_standalone(
                bench,
                bench.cluster.config.world_template,
                hub_plugins=[],
                local_plugins=local,
                extra_env={"SE_DIRECT_TRANSPORT": "1"},
                args=("-noimplicitmod",),
            )
            self.servers = {"single": Probe(self.single.data)}
            port = game_port(self.single.data)
            target = f"127.0.0.1:{port}"
        else:
            bench.start_cluster(nodes=[N1, N2, "wa-1"])
            # Nothing takes the base or an idle ship away, and placement leaves the base where it is pinned.
            bench.record(
                "config",
                bench.cluster.handover_config({**CONFIG, "npc.sweepSeconds": "0"}),
            )
            self.servers = {n: Probe(bench.run_root / f"{n}-data") for n in (N1, N2)}
            if multiregion.enabled():  # node-2's run root in the netns bed
                far = HOST.test_root.parent / "netns-bed/remote-runs"
                self.servers[N2] = Probe(
                    far / bench.run_root.relative_to(HOST.test_root) / f"{N2}-data"
                )
            tested = bench.cluster.node(N1, "/self-test?section=inventory-held")
            bench.check(
                "node self-test section `inventory-held` passes",
                tested.get("ok"),
                str(tested)[:500],
            )
            target = bench.cluster.config.gateway_listen.replace("0.0.0.0", "127.0.0.1")
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as free:
            free.bind(("127.0.0.1", 0))
            front = free.getsockname()[1]
        self.sent = multiprocessing.Value("q", 0)  # bytes for the client
        self.relay = multiprocessing.Process(
            target=relay,
            args=(
                front,
                target,
                args.rtt,
                args.jitter,
                args.loss,
                args.seed,
                self.sent,
            ),
            daemon=True,
        )
        self.relay.start()
        self.front = f"127.0.0.1:{front}"
        client = self.launch()
        self.api = bench.attach_api(CLIENT_ID)
        bench.wait_spawned(CLIENT_ID)
        bench.ensure_gameplay_focus(CLIENT_ID)
        self.client = Probe(client.user_data)
        self.me = f"@{CLIENT_ID}"

    def launch(self):
        return self.bench.launch_client(
            CLIENT_ID,
            gateway=self.front,
            dev_plugins=(PROBE / "InventoryProbe.xml",),
        )

    # -- where things are ---------------------------------------------

    def home(self) -> str:
        if self.args.single:
            return "single"
        session = _session_of(self.bench, CLIENT_ID) or {}
        return node_at(self.bench, session.get("backend")) or ""

    @property
    def server(self) -> Probe:
        return self.servers[wait_until(self.home, 30, "the client has a node")]

    def owner(self) -> str:
        return unit_owner(self.bench, int(self.base["grid"])) or ""

    def pin(self, node: str) -> None:
        self.bench.cluster.post(
            f"/registry/units/pin?unit={self.base['grid']}&node={node}"
        )

    def hop(self) -> None:
        """The base to the other node and back; single: the same time passes."""
        away = self.chance.uniform(0.2, 6)
        if self.args.single:
            time.sleep(away)
            return
        here = self.home()
        for node in (N2 if here == N1 else N1, here):
            self.pin(node)
            wait_until(lambda: self.home() == node, 60, f"the client is on {node}")
            if node != here:
                time.sleep(away)

    # -- comparing ----------------------------------------------------

    def both(self, block: str | None) -> tuple[dict, dict]:
        """The body's inventory, or a block's of the base, at the server that has it and at the client."""
        if block:
            there = self.server if self.args.single else self.servers[self.owner()]
            return there("items", block, CLIENT_ID), self.client("items", block)
        return self.server("items", self.me, CLIENT_ID), self.client("items", "me")

    def equal(self, what: str, block: str | None = None) -> bool:
        begin, last = time.monotonic(), {}

        def same() -> bool:
            try:
                there, here = self.both(block)
            except (RuntimeError, TimeoutError) as error:
                last["error"] = str(error)
                return False
            last.pop("error", None)
            last.update(server=there, client=here)
            self.message = there.get("message")
            return there["items"] == here["items"] and there["owner"] == here["owner"]

        while not (ok := same()) and time.monotonic() - begin < SETTLE:
            time.sleep(0.1)
        took = round(time.monotonic() - begin, 1)
        self.rows.append(
            {"what": what, "ok": ok, "seconds": took, "message": self.message}
        )
        if not ok:
            print(f"DIFF {what} {json.dumps(last)}", flush=True)
        return ok

    def compare(self, what: str, block: str | None = None) -> None:
        """Equal now, and equal after one more change."""
        if block:  # a client gets a block's changes only while it looks at them
            self.client("screen", block)
        ok = self.equal(what, block)
        # A client that waits for a lost change shows nothing new.
        there = (
            self.servers[self.owner()]
            if block and not self.args.single
            else self.server
        )
        there("add", block or self.me, "Component/Computer", 1)
        after = self.equal(what + " +1", block)
        self.bench.check(
            f"{what}: the client shows the inventory as the server has it", ok and after
        )
        if not (ok and after):
            # Does it last?
            time.sleep(20)
            self.equal(what + " 20 s later", block)

    # -- what a player does -------------------------------------------

    def stock(self) -> None:
        for goods in GOODS:
            self.server("add", self.me, goods, self.chance.randint(3, 40))
            self.server("add", self.base["cargo"], goods, self.chance.randint(10, 60))

    def move(self) -> None:
        """One drag between the body and the container, whatever the client shows there."""
        cargo = self.base["cargo"]
        way = self.chance.choice((("me", cargo), (cargo, "me"), ("me", "me")))
        slot = self.chance.randint(0, 4)
        amount = self.chance.choice((1, 2, 5, 1000))
        to = [self.chance.randint(0, 3)] if self.chance.random() < 0.4 else []
        try:
            self.client("move", *way, slot, amount, *to)
        except (
            RuntimeError
        ) as error:  # the base is being built again, the body isn't there
            print(f"  move: {error}", flush=True)

    def moves(self, count: int = 12, gap: float = 0.15) -> None:
        for _ in range(count):
            self.move()
            time.sleep(self.chance.uniform(0, 2 * gap))

    def buy(self, what: str) -> None:
        amount = self.chance.randint(1, 20)
        for goods in GOODS:
            self.server("remove", self.me, goods, 1000)
        self.server("money", CLIENT_ID, 400 * amount)
        # The offer is for more than fits into the Store.
        self.server("add", self.base["store"], "Component/Girder", amount)
        self.client("buy", self.base["store"], self.offer, amount)
        answer = {}

        def answered() -> bool:
            answer.update(self.client("bought"))
            return bool(answer["result"])

        try:
            wait_until(answered, 15, "the Store's answer")
        except Exception:  # noqa: BLE001 - reported below
            pass
        self.bench.check(
            f"{what}: the Store sells {amount}",
            answer.get("result") == "Success",
            json.dumps(answer),
        )

    def place(self) -> None:
        x, y, z = AT
        self.server("place", CLIENT_ID, x, y + 2.0, z + 2.5)

    def respawn(self) -> None:
        self.server("kill", CLIENT_ID)
        time.sleep(2)
        self.bench.wait_spawned(CLIENT_ID)

    # -- legs ---------------------------------------------------------

    def leg_moves(self, n: int) -> None:
        self.moves()
        self.compare(f"moves {n}")

    def leg_respawn(self, n: int) -> None:
        self.respawn()
        self.compare(f"respawn {n}")
        self.board()
        self.stock()
        self.moves()
        self.compare(f"respawn {n}, moves")

    def leg_buy(self, n: int) -> None:
        self.buy(f"buy {n}")
        self.compare(f"buy {n}")

    def leg_hop(self, n: int) -> None:
        mover = multiprocessing.pool.ThreadPool(1)
        moving = mover.apply_async(self.moves, (40, 0.1))
        self.hop()
        moving.get(120)
        mover.close()
        self.compare(f"hop {n}")

    def leg_hop_buy(self, n: int) -> None:
        self.hop()
        self.buy(f"hop_buy {n}")
        self.compare(f"hop_buy {n}")

    def leg_hop_seated(self, n: int) -> None:
        self.server("sit", CLIENT_ID, self.base["seat"])
        time.sleep(2)
        self.leg_hop_moves_seated(n)
        self.server("stand", CLIENT_ID)
        time.sleep(1)
        self.compare(f"hop_seated {n}, out of the seat")

    def leg_hop_moves_seated(self, n: int) -> None:
        mover = multiprocessing.pool.ThreadPool(1)
        moving = mover.apply_async(self.moves, (40, 0.1))
        self.hop()
        moving.get(120)
        mover.close()
        self.compare(f"hop_seated {n}")

    def leg_respawn_hop(self, n: int) -> None:
        self.respawn()
        self.board(settle=0)
        self.hop()
        self.compare(f"respawn_hop {n}")
        self.stock()
        self.moves()
        self.compare(f"respawn_hop {n}, moves")

    def leg_stream(self, n: int) -> None:
        cargo = self.base["cargo"]
        x, y, z = AT
        self.client("screen")
        self.server("place", CLIENT_ID, x + 30000, y, z)
        wait_until(lambda: not self.sees_base(), 90, "the client lost the base")
        home = self.servers["single" if self.args.single else self.owner()]
        self.server("place", CLIENT_ID, x, y + 2.0, z + 2.5)
        self.churn_until(lambda: self.sees_base(), [(home, cargo)])
        self.board()
        self.compare(f"stream {n}, container", cargo)
        self.compare(f"stream {n}, body")

    def leg_login(self, n: int) -> None:
        self.server("sit", CLIENT_ID, self.base["seat"])
        time.sleep(3)
        self.bench.kill_client(CLIENT_ID)
        home = self.servers["single" if self.args.single else self.owner()]
        wait_until(lambda: not self.there(home), 120, "the player has left")
        time.sleep(3)
        self.launch()
        cargo = self.base["cargo"]
        wait_until(lambda: self.there(home), 240, "the server has the body")
        self.churn_until(self.sees_base, [(home, cargo), (home, self.me)], 240)
        self.bench.attach_api(CLIENT_ID)
        time.sleep(3)
        self.compare(f"login {n}, body")
        self.compare(f"login {n}, container", cargo)
        self.server("stand", CLIENT_ID)
        time.sleep(2)

    def leg_load_hop(self, n: int) -> None:
        """The player logs in seated, and the base changes its node while the client still loads it."""
        self.server("sit", CLIENT_ID, self.base["seat"])
        time.sleep(3)
        self.bench.kill_client(CLIENT_ID)
        home = self.servers["single" if self.args.single else self.owner()]
        wait_until(lambda: not self.there(home), 120, "the player has left")
        time.sleep(3)
        self.launch()
        wait_until(lambda: self.there(home), 240, "the server has the body")
        time.sleep(self.chance.uniform(0, 3))
        print(f"LOAD {n}: base on the client: {self.sees_base()}", flush=True)
        self.hop()
        self.bench.attach_api(CLIENT_ID)
        wait_until(self.sees_base, 120, "the client has the base")
        time.sleep(3)
        self.compare(f"load_hop {n}")
        self.server("stand", CLIENT_ID)
        time.sleep(2)
        self.moves()
        self.compare(f"load_hop {n}, out of the seat")

    def leg_quick(self, n: int) -> None:
        """Six changes of the node in a row, seated, while the player gets and gives items."""
        self.server("sit", CLIENT_ID, self.base["seat"])
        time.sleep(1)
        for _ in range(3):
            home = self.server
            home("churn", self.me, 50)
            self.hop()
            home("churn", self.me, 0)
        self.compare(f"quick {n}")
        self.server("stand", CLIENT_ID)
        time.sleep(2)
        self.moves()
        self.compare(f"quick {n}, out of the seat")

    def leg_storm(self, n: int) -> None:
        """Changes of the node that don't wait for each other, while the player sits, stands, gets and gives items."""
        nodes, done = [N1, N2], []

        def act(name: str, *command) -> None:
            try:
                self.server(name, *command)
                done.append(name)
            except (RuntimeError, TimeoutError, AssertionError) as error:
                done.append(f"{name}: {str(error)[:60]}")

        end = time.monotonic() + 40
        while time.monotonic() < end:
            step = self.chance.random()
            if step < 0.35 and not self.args.single:
                self.pin(self.chance.choice(nodes))
                done.append("pin")
            elif step < 0.5:
                act("sit", CLIENT_ID, self.base["seat"])
            elif step < 0.65:
                act("stand", CLIENT_ID)
            else:
                act("churn", self.me, self.chance.randint(1, 12))
            time.sleep(self.chance.uniform(0, 1.5))
        if not self.args.single:
            self.pin(N1)
            wait_until(lambda: self.home() == N1, 90, "the client is back")
        time.sleep(3)
        print(f"STORM {n} {json.dumps(done)[:900]}", flush=True)
        self.compare(f"storm {n}")

    def leg_datapad(self, n: int) -> None:
        """A datapad with a long text, and what the player gets after it. It is the largest item there is."""
        size = (100, 800, 900, 1000)[(n - 1) % 4]
        self.server("datapad", self.me, size)
        for item in GOODS:
            self.server("add", self.me, item, 1)
            time.sleep(0.5)
        self.compare(f"datapad {n}, {size} characters")

    def leg_cyrillic(self, n: int) -> None:
        """The same with two bytes a character: more than the game's own packets have room for."""
        self.server("datapad", self.me, 1000, "cyrillic")
        for item in GOODS:
            self.server("add", self.me, item, 1)
            time.sleep(0.5)
        self.compare(f"cyrillic {n}")

    def leg_late(self, n: int) -> None:
        """A part that the child repair adds seconds after the grid, with a change in between."""
        home = self.servers["single" if self.args.single else self.owner()]
        for what, owner in ("container", self.base["cargo"]), ("body", self.me):
            self.client("screen")
            home("late", owner, CLIENT_ID)
            home("add", owner, "Component/SteelPlate", 7)
            home("add", owner, "Component/Motor", 3)
            time.sleep(12)
            self.compare(f"late {n}, {what}", owner if what == "container" else None)

    def leg_station_stay(self, n: int) -> None:
        self.leg_station(n, hop=False)

    def leg_station(self, n: int, hop: bool = True) -> None:
        """The client loses the parts that it hasn't confirmed at the node change, and keeps the blocks."""
        if not hasattr(self, "station"):
            self.station = self.server(
                "base", *STATION, CLIENT_ID, self.args.station_slabs
            )
            self.bench.record("station", self.station)
            self.owned = lambda: unit_owner(self.bench, int(self.station["grid"]))
            if not self.args.single:
                wait_until(self.owned, 60, "the station is a unit")
                self.bench.cluster.post(
                    f"/registry/units/pin?unit={self.station['grid']}&node={self.owned()}"
                )
        grid = self.station["grid"]
        home = self.servers["single" if self.args.single else self.owned()]
        x, y, z = AT
        self.client("screen")
        self.server("place", CLIENT_ID, x + 60000, y, z)
        wait_until(lambda: not self.has(grid), 90, "the client lost the station")
        home("churn", grid, 100000)
        try:
            self.place()
            wait_until(lambda: self.has(grid), 120, "the client has the station")
            if not self.args.single:
                wait_until(lambda: self.home() == self.owner(), 60, "the body is there")
            sent = self.sent.value
            if hop:
                self.hop()
            time.sleep(12)  # the repair is done
        finally:
            home("churn", grid, 0)
        sent = self.sent.value - sent
        self.client("screen", self.station["cargo"])
        sides = (lambda: home("all", grid), lambda: self.client("all", grid))
        last = {}

        def wrong() -> list[str]:
            there, here = (side()["items"] for side in sides)
            last.update(there=there, here=here)
            return [block for block in there if here.get(block) != there[block]]

        end = time.monotonic() + SETTLE
        while (bad := wrong()) and time.monotonic() < end:
            time.sleep(0.5)
        print(
            f"STATION {n}: {len(bad)} of {len(last['there'])} containers different, {sent / 1000:.0f} kB for the client",
            flush=True,
        )
        for block in bad[:2]:
            both = {
                "server": home("items", block, CLIENT_ID),
                "client": self.client("items", block),
            }
            print(f"DIFF {json.dumps(both)}", flush=True)
        self.rows.append({"what": f"station {n}", "ok": not bad, "seconds": 0})
        self.bench.check(
            f"station {n}: the client shows its {len(last['there'])} containers as the server has them",
            not bad,
            f"{len(bad)} different",
        )

    def leg_station_late(self, n: int) -> None:
        """What it costs when all containers of the station come later than the station: the bytes until the client has them,
        and the same change without that."""
        if not hasattr(self, "station"):
            self.leg_station(0, hop=False)
        grid = self.station["grid"]
        home = self.servers["single" if self.args.single else self.owned()]
        for late in (False, True):
            time.sleep(3)
            idle = self.sent.value
            time.sleep(5)
            idle = (self.sent.value - idle) / 5
            sent, begin = self.sent.value, time.monotonic()
            if late:
                home("late", grid, CLIENT_ID)
            home("churn", grid, 3)
            time.sleep(12)  # the changes are made and the repair is done
            self.client("screen", self.station["cargo"])
            bad = -1
            while bad and time.monotonic() - begin < 12 + SETTLE:
                there, here = (
                    side("all", grid)["items"] for side in (home, self.client)
                )
                bad = sum(here.get(block) != there[block] for block in there)
            took = time.monotonic() - begin
            sent = self.sent.value - sent - idle * took
            self.client("screen")
            what = f"station_late {n}, {'late' if late else 'in time'}"
            print(
                f"COST {what}: {bad} of {len(there)} different after {took:.1f} s, {sent / 1000:.1f} kB, idle {idle / 1000:.1f} kB/s",
                flush=True,
            )
            self.rows.append(
                {"what": what, "ok": not bad, "seconds": round(took - 12, 1)}
            )
            self.bench.check(
                f"{what}: the client shows all containers", not bad, f"{bad} different"
            )

    def has(self, grid: str) -> bool:
        try:
            return bool(self.client("all", grid, timeout=5)["items"])
        except (RuntimeError, TimeoutError):
            return False

    def there(self, home: Probe) -> bool:
        try:
            home("items", self.me)
            return True
        except RuntimeError:
            return False

    def churn_until(self, done, what: list[tuple[Probe, str]], timeout=120) -> None:
        """Ten changes a second of these inventories until the client has the base, and a second longer."""
        before = {probe: probe("churn", owner, 0)["made"] for probe, owner in what}
        for probe, owner in what:
            probe("churn", owner, 10 * timeout)
        begin = time.monotonic()
        try:
            wait_until(done, timeout, "the client has the base")
            took = time.monotonic() - begin
            time.sleep(1)
        finally:
            for probe, owner in what:
                made = probe("churn", owner, 0)["made"]
        print(f"CHURN {took:.1f} s, {made - before[what[0][0]]} changes", flush=True)

    # -- the scene ----------------------------------------------------

    def board(self, settle: float = 3) -> None:
        """The body onto the base, and on the base's node."""
        self.place()
        if not self.args.single:
            wait_until(
                lambda: self.home() == self.owner(),
                60,
                "the body is on the base's node",
            )
        time.sleep(settle)

    def run(self) -> None:
        self.place_first()
        self.server(
            "money", CLIENT_ID, 100000
        )  # a million unlocks an achievement, which needs Steam
        self.offer = self.server("offer", self.base["store"], "Component/Girder", 2000)[
            "id"
        ]
        self.board()
        wait_until(self.sees_base, 120, "the client has the base")
        self.client("screen", self.base["cargo"])
        self.stock()
        self.compare("start")
        for leg in self.args.legs.split(","):
            for n in range(1, self.args.rounds + 1):
                try:
                    getattr(self, "leg_" + leg)(n)
                except Exception as error:  # noqa: BLE001 - the next round still counts
                    self.bench.check(f"{leg} {n} runs", False, f"{error}"[:500])
                    self.respawn()
                    self.board()
        self.report()

    def sees_base(self) -> bool:
        try:
            self.client("items", self.base["store"], timeout=5)
            return True
        except (RuntimeError, TimeoutError):
            return False

    def place_first(self) -> None:
        self.base = self.server("base", *AT, CLIENT_ID, self.args.slabs)
        self.bench.record("base", self.base)
        if not self.args.single:
            wait_until(self.owner, 60, "the base is a unit")
            self.pin(self.owner())

    def report(self) -> None:
        bad = [row for row in self.rows if not row["ok"]]
        slow = sorted((row["seconds"] for row in self.rows if row["ok"]), reverse=True)
        summary = {
            "compared": len(self.rows),
            "different": len(bad),
            "slowest": slow[:5],
            "bad": [row["what"] for row in bad],
        }
        self.bench.record("compared", self.rows)
        for row in self.rows:
            print("ROW " + json.dumps(row), flush=True)
        print("INVENTORY " + json.dumps(summary), flush=True)

    def close(self) -> None:
        self.relay.terminate()
        if self.args.single:
            self.single.stop()


def game_port(data: Path) -> str:
    import xml.etree.ElementTree as ET

    return ET.parse(data / "SpaceEngineers-Dedicated.cfg").findtext("ServerPort")


def arguments(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser()
    parser.add_argument("--single", action="store_true")
    parser.add_argument(
        "--legs", default=",".join(leg for leg in LEGS if leg != "cyrillic")
    )
    parser.add_argument("--rounds", type=int, default=5)
    parser.add_argument("--rtt", type=float, default=250)
    parser.add_argument("--jitter", type=float, default=20)
    parser.add_argument("--loss", type=float, default=1, help="percent, each way")
    parser.add_argument("--slabs", type=int, default=1500)
    parser.add_argument("--station-slabs", type=int, default=1500)
    parser.add_argument("--seed", type=int, default=1)
    parser.add_argument(
        "--server-plugins",
        default=os.environ.get("INVENTORY_SERVER_PLUGINS", ""),
        help="more compiled plugins for --single, comma separated",
    )
    args = parser.parse_args(argv)
    if unknown := set(args.legs.split(",")) - set(LEGS):
        parser.error(f"unknown legs {sorted(unknown)}")
    return args


def scenario(args, probe: Path):
    def run(bench) -> None:
        bench.cluster.config.world_template = bench_module.survival_template(bench)
        rig = None
        try:
            rig = Rig(bench, args, probe)
            rig.run()
        finally:
            if rig:
                rig.close()

    return run


def region(bench) -> None:
    ready = multiregion.regions() and os.environ.get("CLUSTER_MR_DELAYED") == "1"
    bench.check("runs on the two-region rig with the delay on", ready)
    if not ready:
        return
    words = os.environ.get("CLUSTER_TEST_INVENTORY", "--legs station,late --rounds 4")
    args = arguments(words.split())
    scenario(args, build())(bench)


SCENARIOS_INVENTORY_VIEW = {
    "P2-INVENTORY-VIEW-REGION": (
        region,
        "SE-3481: containers on the client after its station went to another region and back",
        "2",
    ),
}


def main() -> int:
    args = arguments()
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-inventory-view")
    results = HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    outcome = bench_module.run_scenario(
        scenario(args, build()),
        "P2-INVENTORY-VIEW",
        "The player's own inventory on the client",
        "2",
        results,
    )
    for c in outcome.checks:
        if not c.passed:
            print(f"FAIL {c.label}  [{c.detail[:400]}]")
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    print(json.dumps({"passed": outcome.passed, "error": outcome.error}))
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
