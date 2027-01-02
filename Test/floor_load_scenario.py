"""DIS-296: does a player on foot fall through a base in 1 g that is still loading, on the node or on the client's screen?

    python Test/floor_load_scenario.py [--single] [--legs NAME,...] [--rounds 3] [--slabs 6000] [--rtt 250] [--loss 1]
        [--speed 0]

The base and the delayed line of inventory_view_scenario.py. InventoryProbe writes the body's height above the deck each
frame, on the client and on every node, and whether the base is there and solid. Each FLOOR line has both sides.

Legs: arrive (from 60 km away onto the deck, before the client has the base), respawn (dies out there, comes back at the
base's medical room), login (logs off and on standing on the deck), hop (the base changes its node and comes back),
arrive_hop (the same while the client still loads it), other (arrive, and the base is another node's than the body), early
(the same, while the body's node has no more than the shell of the base as a ghost), cold (login while the base is
unloaded).

--speed 20: the base is a ship that flies at 20 m/s. "off" counts the frames in which one side has the body beside the
deck, "farthest" how far. On a ship that happens on the client of any server: it gets the ship where it was seconds ago,
the body is outside its artificial gravity for a moment, the jetpack goes on, and the ship flies away from the player.
"""

from __future__ import annotations

import argparse
import json
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import bench as bench_module  # noqa: E402
import inventory_view_scenario as inventory  # noqa: E402
from bench import HOST, wait_until  # noqa: E402
from inventory_view_scenario import AT, CLIENT_ID  # noqa: E402

LEGS = ("arrive", "respawn", "login", "hop", "arrive_hop", "other", "early", "cold")
TOP = AT[1] + 1.25
FALLEN = (
    -2.0
)  # m below the deck: more than the correction of a wrong guess on the client


class Floor(inventory.Rig):
    speed = 0.0

    def place(self) -> None:
        home = self.servers["single" if self.args.single else self.home()]
        home("aboard", CLIENT_ID, self.base["grid"], 0, 2.0, 2.5)
        self.client("walk", "me")
        home("walk", CLIENT_ID)

    def watch(self) -> None:
        for name, probe in (*self.servers.items(), ("client", self.client)):
            who = "me" if name == "client" else self.me
            probe("watch", who, self.base["grid"], TOP)

    def result(self, what: str) -> None:
        row = {name: probe("watched") for name, probe in self.servers.items()}
        row["client"] = self.client("watched")
        paths = {name: side.pop("path", []) for name, side in row.items()}
        bad = {}
        for name, side in row.items():
            side["fell"] = side.get("lowest", 0) < FALLEN
            if side["fell"] or "stopped" in what:
                bad[name] = paths[name]
        print(f"FLOOR {what} {json.dumps(row)}", flush=True)
        for name, path in bad.items():
            print(f"PATH {what} {name} {json.dumps(path)[:3000]}", flush=True)
        self.bench.check(
            f"{what}: no fall through the deck",
            not bad,
            json.dumps({n: row[n].get("lowest") for n in row}),
        )
        if bad:
            self.board()

    def away(self) -> None:
        x, y, z = AT
        self.server("place", CLIENT_ID, x + 60000, y, z)
        wait_until(lambda: not self.sees_base(), 90, "the client lost the base")
        time.sleep(3)

    def leg_arrive(self, n: int, hop: bool = False) -> None:
        self.away()
        self.watch()
        self.place()
        if hop:
            time.sleep(self.chance.uniform(0.2, 3))
            self.hop()
        wait_until(self.sees_base, 120, "the client has the base")
        time.sleep(8)
        self.result(f"{'arrive_hop' if hop else 'arrive'} {n}")

    def leg_arrive_hop(self, n: int) -> None:
        self.leg_arrive(n, hop=True)

    def leg_other(self, n: int) -> None:
        self.away()
        self.pin(other := inventory.N2 if self.home() == inventory.N1 else inventory.N1)
        wait_until(lambda: self.owner() == other, 90, f"the base is on {other}")
        time.sleep(5)
        self.watch()
        self.place()
        wait_until(self.sees_base, 120, "the client has the base")
        time.sleep(10)
        print(f"OTHER {n} body on {self.home()}, base on {self.owner()}", flush=True)
        self.result(f"other {n}")

    def leg_early(self, n: int) -> None:
        self.away()
        self.pin(other := inventory.N2 if self.home() == inventory.N1 else inventory.N1)
        wait_until(lambda: self.owner() == other, 90, f"the base is on {other}")
        here = self.home()
        wait_until(
            lambda: self.ghost(here) != "full",
            180,
            f"{here} has no full ghost of the base",
        )
        before = self.ghost(here) or "none"
        self.watch()
        began = time.monotonic()
        # The probe's "aboard" needs the grid here.
        x, _, z = AT
        self.servers[here]("place", CLIENT_ID, x, TOP + 0.75, z + 2.5)
        self.client("walk", "me")
        self.servers[here]("walk", CLIENT_ID)
        wait_until(
            lambda: self.home() == other or self.ghost(here) == "full",
            60,
            "a full ghost",
        )
        print(
            f"EARLY {n} ghost {before}, full or hop after {time.monotonic() - began:.2f} s",
            flush=True,
        )
        wait_until(self.sees_base, 120, "the client has the base")
        time.sleep(10)
        print(f"EARLY {n} body on {self.home()}, base on {self.owner()}", flush=True)
        self.result(f"early {n}")

    def ghost(self, node: str) -> str:
        """How much of the base's ghost the node has: full, shell, ..., or nothing."""
        ghosts = self.bench.cluster.node(node, "/cluster/ghosts")["ghosts"]
        mine = [g for g in ghosts if g["grid"] == int(self.base["grid"]) and g["ghost"]]
        return mine[0]["detail"] if mine else ""

    def leg_cold(self, n: int) -> None:
        self.leg_login(n, unload=True)

    def leg_respawn(self, n: int) -> None:
        self.away()
        self.server("kill", CLIENT_ID)
        time.sleep(2)
        self.watch()
        self.bench.wait_spawned(CLIENT_ID)
        wait_until(self.sees_base, 120, "the client has the base")
        time.sleep(8)
        self.result(f"respawn {n}")

    def leg_hop(self, n: int) -> None:
        self.watch()
        self.hop()
        time.sleep(8)
        self.result(f"hop {n}")

    def leg_login(self, n: int, unload: bool = False) -> None:
        self.board()
        self.watch()
        time.sleep(2)
        now = self.client("watched")
        self.bench.check(
            f"login {n} starts on the deck, on foot",
            abs(now["last"]) < 0.3 and not now["jetpack"],
            json.dumps({k: now[k] for k in ("last", "jetpack")}),
        )
        self.bench.kill_client(CLIENT_ID)
        home = self.servers["single" if self.args.single else self.owner()]
        wait_until(lambda: not self.there(home), 120, "the player has left")
        time.sleep(3)
        if unload:
            self.pin("")
            self.bench.cluster.post(f"/registry/units/unload?unit={self.base['grid']}")
            wait_until(
                lambda: all(not self.holds(p) for p in self.servers.values()),
                120,
                "the base is unloaded",
            )
            time.sleep(5)
            print(f"COLD {n}: owner {self.owner() or 'none'}", flush=True)
        for probe in self.servers.values():
            probe("watch", self.me, self.base["grid"], TOP)
        self.launch()
        wait_until(
            lambda: any(self.there(p) for p in self.servers.values()),
            240,
            "a server has the body",
        )
        # The client's session may have run for a moment by now.
        wait_until(self.client_watches, 120, "the client's probe answers")
        wait_until(self.sees_base, 240, "the client has the base")
        self.bench.attach_api(CLIENT_ID)
        time.sleep(8)
        self.result(f"{'cold' if unload else 'login'} {n}")
        if unload:
            self.pin(self.owner())

    def holds(self, probe) -> bool:
        try:
            probe("items", self.base["store"])
            return True
        except RuntimeError:
            return False

    def client_watches(self) -> bool:
        try:
            return bool(
                self.client("watch", "me", self.base["grid"], TOP, timeout=2)["done"]
            )
        except (RuntimeError, TimeoutError, KeyError):
            return False

    def run(self) -> None:
        self.place_first()
        if self.speed:
            self.servers["single" if self.args.single else self.owner()](
                "ship", self.base["grid"], self.speed
            )
        self.board()
        wait_until(self.sees_base, 120, "the client has the base")
        time.sleep(5)
        for leg in self.args.legs.split(","):
            for n in range(1, self.args.rounds + 1):
                try:
                    getattr(self, "leg_" + leg)(n)
                except Exception as error:  # noqa: BLE001 - the next round still counts
                    self.bench.check(f"{leg} {n} runs", False, f"{error}"[:500])
                    print(
                        f"STATE body on {self.home()}, base on {self.owner()}",
                        flush=True,
                    )
                    self.result(f"{leg} {n}, stopped")
                    self.respawn()
                    self.board()


def main() -> int:
    inventory.LEGS = LEGS
    own = argparse.ArgumentParser(add_help=False)
    own.add_argument("--speed", type=float, default=0)
    mine, rest = own.parse_known_args()
    Floor.speed = mine.speed
    args = inventory.arguments(["--slabs", "6000", "--rounds", "3", *rest])
    probe = inventory.build()

    def run(bench) -> None:
        bench.cluster.config.world_template = bench_module.survival_template(bench)
        rig = None
        try:
            rig = Floor(bench, args, probe)
            rig.run()
        finally:
            if rig:
                rig.close()

    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-floor-load")
    results = HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run, "P2-FLOOR-LOAD", "A floor that is still loading", "2", results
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
