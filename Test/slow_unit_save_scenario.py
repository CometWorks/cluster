"""SE-3088: a unit save on a slow link gets through (P2-SLOW-SAVE).

    python Test/slow_unit_save_scenario.py [--crowd]   (Test/'s venv, host.env)

WA + node-1 + node-2, no client. node-1 reaches the Registry through a TCP proxy in this process, which touches only
the periodic unit saves (``durable=0``). unit.saveSeconds is 60.

1. Slow: each upload takes 15 s. The unit's first save has to be stored.
2. Failed once: the proxy holds one upload until the node gives it up. The next try has to start within 15 s of that,
   well before the next save period, and be stored.
3. Waited for: the proxy holds every upload while node-1 is recycled. The node has to give the upload up early, and
   the unit's final save, newer than the held one, has to be stored: with no player near, the unit goes offline from it.

With ``--crowd`` instead: node-1 owns 20 units saved every 30 s (unit.saveMaxSeconds). First all saves pass, then for
4 minutes the proxy holds every save of 8 of them. Each of those takes a normal slot once; after that first round the
other 12 have to be saved as often as before, and every one of the 8 keeps getting its tries.
"""

from __future__ import annotations

import argparse
import json
import re
import select
import socket
import threading
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from scenarios_wa_ops import _poll, _try
from unit_durability_scenario import N1, node, rows
from units_pause_scenario import stamp

SLOW_S = 15
KG = 1000


def closed(sock) -> bool:
    readable, _, _ = select.select([sock], [], [], 0)
    try:
        return bool(readable) and not sock.recv(1, socket.MSG_PEEK)
    except OSError:
        return True


class SlowProxy:
    """Forwards TCP to the Registry; ``mode`` says what happens to a periodic unit save: pass, slow, once, hold."""

    def __init__(self, upstream: tuple[str, int]):
        self.upstream, self.mode, self.uploads = upstream, "pass", []
        self.held, self.seen = (
            set(),
            [],
        )  # units whose saves are held; (time, unit) of every periodic save
        self.holding = (
            set()
        )  # connections with a held save: they stay open when the Registry closes its end
        self.saving, self.doubled = (
            set(),
            [],
        )  # units with an upload here; those that got a second one meanwhile
        self.listener = socket.create_server(("127.0.0.1", 0))
        self.address = "127.0.0.1:%d" % self.listener.getsockname()[1]
        threading.Thread(target=self._accept, daemon=True).start()

    def _accept(self):
        while True:
            client, _ = self.listener.accept()
            try:
                server = socket.create_connection(self.upstream, 10)
            except OSError:
                client.close()
                continue
            server.settimeout(None)
            for source, target, requests in (
                (client, server, True),
                (server, client, False),
            ):
                threading.Thread(
                    target=self._pump, args=(source, target, requests), daemon=True
                ).start()

    def _pump(self, source, target, requests):
        try:
            while data := source.recv(65536):
                if requests and b"POST /registry/units/save?" in data:
                    if not self._save(source, target, data):
                        break
                else:
                    target.sendall(data)
        except OSError:
            pass
        if not requests and target in self.holding:
            return
        for end in (source, target):
            try:
                end.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass

    def _save(self, source, target, data: bytes) -> bool:
        unit = int(re.search(rb"[?&]unit=(-?\d+)", data)[1])
        if unit in self.saving:
            self.doubled.append(unit)
        self.saving.add(unit)
        try:
            return self._forward(source, target, data, unit)
        finally:
            self.saving.discard(unit)

    def _forward(self, source, target, data: bytes, unit: int) -> bool:
        while b"\r\n\r\n" not in data:
            data += source.recv(65536)
        head, _, body = data.partition(b"\r\n\r\n")
        length = int(re.search(rb"content-length: *(\d+)", head, re.I)[1])
        while len(body) < length:
            if not (more := source.recv(65536)):
                return False
            body += more
        periodic = b"durable=0" in head
        if periodic:
            self.seen.append((time.time(), unit))
        mode = (
            "hold"
            if periodic and unit in self.held
            else self.mode if periodic else "pass"
        )
        upload = {
            "mode": mode,
            "bytes": length,
            "stamp": int(re.search(rb"[?&]stamp=(\d+)", head)[1]),
            "began": time.time(),
            "gaveUp": None,
        }
        if mode != "pass":
            self.uploads.append(upload)
        if mode == "once":
            self.mode = "pass"
        if mode in ("once", "hold"):
            self.holding.add(source)
            while not closed(source):
                select.select([source], [], [], 1)
            upload["gaveUp"] = time.time()
            return False
        target.sendall(head + b"\r\n\r\n")
        steps = SLOW_S * 5 if mode == "slow" else 1
        size = max(1, -(-len(body) // steps))
        for at in range(0, len(body), size):
            if mode == "slow":
                time.sleep(0.2)
                if closed(source):
                    upload["gaveUp"] = time.time()
                    return False
            target.sendall(body[at : at + size])
        return True


def took(upload: dict) -> str:
    return (
        f"{upload['gaveUp'] - upload['began']:.1f} s"
        if upload["gaveUp"]
        else "not given up"
    )


def start(bench, settings: dict) -> SlowProxy:
    config = bench.cluster.config
    host, _, port = config.gateway_bind.rpartition(":")
    proxy = SlowProxy((host, int(port)))
    config.node_env_by_id[N1] = {
        **config.node_env_by_id.get(N1, {}),
        "CLUSTER_GATEWAY_REGISTRY": f"http://{proxy.address}",
    }
    bench.start_cluster()
    bench.cluster.handover_config(
        {"offline.enabled": "false", "unit.placement": "false", **settings}
    )
    return proxy


def stations(bench, count: int) -> list[int]:
    grids = [
        node(
            bench,
            N1,
            f"/shadow-test-spawn?x={i * 150}&y=0&z=60000&owner=0&pb=0",
            "POST",
        )["grid"]
        for i in range(count)
    ]
    for grid in grids:
        if grid not in rows(bench):
            _try(
                lambda: bench.cluster.post(
                    f"/registry/units/create?unit={grid}&node={N1}"
                )
            )
    wait_until(
        lambda: all(
            ((rows(bench).get(g) or {}).get("Owner") or {}).get("Node") == N1
            for g in grids
        )
        or None,
        60,
        "every station is a unit of node-1",
    )
    return grids


def selftest(bench) -> None:
    result = _try(node, bench, N1, "/self-test?section=unit-save-late")
    ok = isinstance(result, dict) and result.get("ok") is True
    bench.check("the node's unit-save-late self-test", ok, json.dumps(result)[:200])


def longest_gap(seen, units, since: float, until: float) -> float:
    """The longest time one of the units went without a save, in seconds."""
    longest = 0.0
    for unit in units:
        times = [since, *(t for t, u in seen if u == unit and since < t < until), until]
        longest = max(longest, *(b - a for a, b in zip(times, times[1:])))
    return round(longest, 1)


def crowd(bench) -> None:
    proxy = start(bench, {"unit.saveSeconds": "30", "unit.saveMaxSeconds": "30"})
    grids = stations(bench, 20)
    wait_until(
        lambda: {u for _, u in proxy.seen} >= set(grids) or None,
        120,
        "every unit has a save",
    )
    began = time.time()
    time.sleep(90)
    held, others = grids[:8], grids[8:]
    before = longest_gap(proxy.seen, others, began, time.time())
    began = time.time()
    proxy.held = set(held)
    time.sleep(60)
    first = longest_gap(proxy.seen, others, began, time.time())
    settled = time.time()
    time.sleep(180)
    during = longest_gap(proxy.seen, others, settled, time.time())
    retried = longest_gap(proxy.seen, held, settled, time.time())
    saves = sum(1 for t, u in proxy.seen if t > began and u in others)
    limits = sorted(
        {round(u["gaveUp"] - u["began"]) for u in proxy.uploads if u["gaveUp"]}
    )
    bench.check(
        "8 units with stuck saves don't hold up the saves of 12 others",
        first <= before + 15 and during <= before + 3,
        f"longest time without a save {before} s before, {first} s in the first minute, {during} s after; {saves} saves of the others in 240 s; "
        f"{len(proxy.uploads)} stuck uploads, given up after {limits} s",
    )
    bench.check(
        "every stuck unit keeps getting its tries",
        retried <= 90,
        f"longest time without one {retried} s",
    )
    proxy.held = set()
    freed = time.time()
    done = _poll(lambda: {u for t, u in proxy.seen if t > freed} >= set(held), 60, 0.5)
    bench.check(
        "the stuck units are saved once the link works",
        bool(done),
        f"after {time.time() - freed:.0f} s",
    )
    bench.check(
        "no unit had two saves on their way",
        not proxy.doubled,
        json.dumps(proxy.doubled[:5]),
    )
    selftest(bench)


def run(bench) -> None:
    proxy = start(bench, {"unit.saveSeconds": "60", "unit.saveMaxSeconds": "600"})
    proxy.mode = "slow"
    (grid,) = stations(bench, 1)
    first = _poll(lambda: stamp(bench, grid), 100, 1)
    bench.check(
        f"a save whose upload takes {SLOW_S} s is stored",
        bool(first),
        f"{len(proxy.uploads)} uploads, given up: {[took(u) for u in proxy.uploads if u['gaveUp']]}",
    )

    proxy.mode = "pass"
    first = _poll(
        lambda: stamp(bench, grid), 90, 1
    )  # the next period, where the slow save never got through
    if not bench.check("the unit has a save", bool(first)):
        return
    proxy.mode = "once"
    proxy.uploads.clear()
    node(bench, N1, f"/shadow-test-cargo?grids={grid}&kg={KG}", "POST")
    held = _poll(
        lambda: next((u for u in proxy.uploads if u["gaveUp"]), None), 150, 0.2
    )
    if not bench.check("the node gave up a held upload", bool(held)):
        return
    newer = _poll(lambda: (stamp(bench, grid) or 0) > first and time.time(), 90, 0.5)
    bench.check(
        "the next try follows within 15 s and is stored",
        bool(newer) and newer - held["gaveUp"] <= 15,
        (
            f"given up after {took(held)}, stored {newer - held['gaveUp']:.1f} s later"
            if newer
            else "not stored in 90 s"
        ),
    )

    proxy.mode = "hold"
    proxy.uploads.clear()
    node(bench, N1, f"/shadow-test-cargo?grids={grid}&kg={KG}", "POST")
    if not bench.check(
        "a further save is held", bool(_poll(lambda: proxy.uploads, 100, 0.2))
    ):
        return
    # Without placement a draining node keeps its units.
    bench.cluster.handover_config({"unit.placement": "true"})
    bench.cluster.nodes_stop(
        "recycle", N1, reason="SE-3088: a stop with a save on its way"
    )
    held = _poll(lambda: proxy.uploads[0]["gaveUp"] and proxy.uploads[0], 60, 0.2)
    bench.check(
        "a node that hands its units over gives the upload up early",
        bool(held) and held["gaveUp"] - held["began"] <= 25,
        took(proxy.uploads[0]),
    )

    def left():
        _try(bench.cluster.actualize_step)
        row = rows(bench).get(grid) or {}
        return (
            row
            if row.get("Offline")
            or (row.get("Owner") or {}).get("Node") not in (None, N1)
            else None
        )

    row = _poll(left, 180, 1)
    final = stamp(bench, grid) or 0
    bench.check(
        "the unit left the node with a save newer than the held one",
        bool(row) and final > max(u["stamp"] for u in proxy.uploads),
        json.dumps(
            {
                "offline": (row or {}).get("Offline"),
                "newerByS": (final - proxy.uploads[-1]["stamp"]) / 1e7,
            }
        ),
    )
    bench.check(
        "no unit had two saves on their way",
        not proxy.doubled,
        json.dumps(proxy.doubled[:5]),
    )


run.node_control = crowd.node_control = True


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--crowd", action="store_true")
    scenario = crowd if parser.parse_args().crowd else run
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-slow-unit-save")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        scenario,
        "P2-SLOW-SAVE",
        "SE-3088: a unit save on a slow link gets through",
        "2",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
