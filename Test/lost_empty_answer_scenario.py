"""SE-3181: a closing node whose Empty answer got lost exits all the same (P2-LOST-EMPTY).

    python Test/lost_empty_answer_scenario.py   (Test/'s venv, host.env)

WA + node-1 + node-2, no client. node-1 reaches the Registry through a TCP proxy in this process. The Registry closes
node-1 by itself (``/registry/nodes/close``), so no kill of its process is planned. The proxy passes node-1's first
``nodes/empty`` on and swallows the answer: the Registry has the node as Empty and the node's request times out. The
node has to exit on a later heartbeat and its slot has to be refilled. Then node-2 is recycled as in an ordinary
rotation, and the cluster stops with no node process left.

Without the fix node-1 runs on. Then the rig also sends it SIGTERM and reports whether that ends it.
"""

from __future__ import annotations

import json
import os
import signal
import socket
import threading
import time
from datetime import datetime, timezone

import bench as bench_module
from rotation_aboard_scenario import nodes, state_of
from cluster import _field
from scenarios_wa_ops import _poll, _try

EXIT_S = 60  # the 10 s request timeout, the next heartbeat, the outbox flush (10 s) and the process exit


class LossyProxy:
    """Forwards TCP to the Registry; the answer to the first Empty report never comes back."""

    def __init__(self, upstream: tuple[str, int]):
        self.upstream, self.lost_at, self.reports = upstream, None, 0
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
            swallow = threading.Event()
            threading.Thread(
                target=self._pump, args=(client, server, swallow, True), daemon=True
            ).start()
            threading.Thread(
                target=self._pump, args=(server, client, swallow, False), daemon=True
            ).start()

    def _pump(self, source, target, swallow, requests):
        try:
            while data := source.recv(65536):
                if requests and b"POST /registry/nodes/empty?" in data:
                    self.reports += 1
                    if self.lost_at is None:
                        self.lost_at = time.time()
                        swallow.set()
                if requests or not swallow.is_set():
                    target.sendall(data)
        except OSError:
            pass
        if not (swallow.is_set() and not requests):
            for end in (source, target):
                end.close()


def alive(pid: int) -> bool:
    try:
        with open(f"/proc/{pid}/stat") as stat:
            return stat.read().rpartition(")")[2].split()[0] != "Z"
    except OSError:
        return False


def pid_of(bench, node: str) -> int:
    return int(
        next(_field(r, "pid") for r in nodes(bench) if _field(r, "node") == node)
    )


def serving(bench) -> list[str]:
    _try(bench.cluster.actualize_step)
    view = _try(bench.cluster.node_control) or {}
    return [
        n["node"]
        for n in view.get("nodes") or []
        if str(n.get("state")).lower() == "serving" and not n["node"].startswith("wa")
    ]


def refilled(bench, gone: str):
    return _poll(
        lambda: len(now := serving(bench)) == 2 and gone not in now and now, 420, 2
    )


def run(bench) -> None:
    config = bench.cluster.config
    host, _, port = config.gateway_bind.rpartition(":")
    proxy = LossyProxy((host, int(port)))
    config.node_env_by_id["node-1"] = {
        **config.node_env_by_id.get("node-1", {}),
        "CLUSTER_GATEWAY_REGISTRY": f"http://{proxy.address}",
    }
    bench.start_cluster()
    pids = {name: pid_of(bench, name) for name in ("node-1", "node-2")}
    epoch = next(
        _field(r, "epoch") for r in nodes(bench) if _field(r, "node") == "node-1"
    )
    bench.cluster.post(
        f"/registry/nodes/close?node=node-1&epoch={epoch}&forceAfterSeconds=60"
    )
    lost = _poll(lambda: proxy.lost_at, 180, 0.5)
    if not bench.check(
        "node-1 reported Empty and the answer was lost", bool(lost), str(pids)
    ):
        return
    state = _poll(
        lambda: str(state_of(bench, "node-1")) in ("Empty", "3") or None, 10, 0.5
    )
    bench.check(
        "the Registry has node-1 as Empty", bool(state), str(state_of(bench, "node-1"))
    )
    ended = _poll(lambda: (not alive(pids["node-1"])) and time.time(), EXIT_S, 0.5)
    bench.check(
        "node-1 exits by itself",
        bool(ended),
        (
            f"{ended - lost:.1f} s after the lost answer"
            if ended
            else f"still runs after {EXIT_S} s"
        ),
    )
    if ended:
        now = refilled(bench, "node-1")
        bench.check(
            "its slot is refilled", bool(now), json.dumps(now or serving(bench))
        )
    else:
        now = serving(bench)
        bench.check("its slot is refilled", len(now) == 2, json.dumps(now))
        asked = time.time()
        os.kill(pids["node-1"], signal.SIGTERM)
        ended = _poll(lambda: (not alive(pids["node-1"])) and time.time(), 90, 0.5)
        bench.record("sigterm", {"endedAfterS": ended and round(ended - asked, 1)})
        print(
            f"  SIGTERM ended it after {ended - asked:.1f} s"
            if ended
            else "  SIGTERM: still runs after 90 s"
        )
        if not ended:
            os.kill(pids["node-1"], signal.SIGKILL)
        refilled(bench, "node-1")

    asked = time.time()
    bench.cluster.nodes_stop(
        "recycle", "node-2", reason="SE-3181: an ordinary rotation"
    )
    now = refilled(bench, "node-2")
    gone = _poll(
        lambda: _try(bench.cluster.actualize_step) is not None
        and not alive(pids["node-2"]),
        120,
        1,
    )
    bench.check(
        "an ordinary rotation replaces node-2",
        bool(now and gone),
        f"{json.dumps(now)} after {time.time() - asked:.0f} s",
    )
    left = {
        str(_field(r, "node")): _field(r, "pid")
        for r in nodes(bench)
        if _field(r, "pid")
    }
    stopped = bench.cluster.stop(grace=240)
    running = {name: pid for name, pid in left.items() if alive(int(pid))}
    bench.check(
        "the cluster stops with no node process left",
        bool(stopped) and not running,
        json.dumps(running),
    )


run.node_control = True


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-lost-empty-answer")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run,
        "P2-LOST-EMPTY",
        "SE-3181: a closing node whose Empty answer got lost",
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
