"""SE-2282: the shared storage service across the region link, on the multi-region rig. No client.

``P2-REGION-STORAGE`` needs the rig's two hosts (``rig.py``, either bed) and, for the link cut, a hold window
(``CLUSTER_MR_HOLD_SECONDS`` of 60 or more). The main host runs the Gateway, the World Authority, node-1 and
cluster-storage on ``<root>/shared``; the remote host runs node-2 and has no shared directory. The test plugin's
``/plugin-store`` routes make the calls a plugin makes through PluginSdk's SharedStore and time them.

1. node-2, across the link: records, compare-and-set, a 0.5 MB and a 34 MB grid saved, loaded and removed; with
   the delay on, each call costs the round trips the design says. The data is on the main host's disk only.
2. node-1 and the World Authority read what node-2 wrote; node-1 and node-2 append to one record at the same
   time and no line is lost or doubled.
3. The calls started on node-2's game thread return their tasks at once.
4. The link is cut for 25 s: node-2's calls answer Unavailable, at once after the first, and its game thread is not
   held; node-1 is not affected. After the cut node-2's calls succeed again.
5. cluster-storage is killed: the restart loop brings it back and both nodes' calls succeed again.
"""

from __future__ import annotations

import json
import os
import shlex
import shutil
import signal
import threading
import time
import urllib.parse
from pathlib import Path

import netem
import remote as multiregion
from rigconfig import load

#: Round trips each step costs a far node by design (Docs/Gateway/SharedStorage.md); blob steps add transfer time.
ROUND_TRIPS = {
    "put record (create)": 1,
    "get record": 1,
    "get record, unchanged": 1,
    "compare-and-set record": 1,
    "compare-and-set, stale version": 1,
    "hangar save": 2,
    "hangar load": 3,
    "hangar remove": 2,
    "list": 1,
    "delete record": 1,
}
EXPECTED = {
    **{name: "Ok" for name in ROUND_TRIPS},
    "get record, unchanged": "NotModified",
    "compare-and-set, stale version": "Conflict",
}
CUT_SECONDS = 25


def _store(bench, node_id: str, timeout: float = 120, **query) -> dict:
    return (
        bench.cluster.node(
            node_id, "/plugin-store?" + urllib.parse.urlencode(query), timeout=timeout
        )
        or {}
    )


def _store_from_its_host(
    bench, config, endpoint: str, timeout: int = 120, **query
) -> dict:
    """node-2's route called on node-2's own host, over ssh: the cut takes the node control ports between the hosts
    too, so the main host cannot ask node-2 anything while it lasts."""
    url = f"http://{endpoint}/cluster/plugin-store?" + urllib.parse.urlencode(query)
    answer = multiregion.ssh(
        config,
        f"curl -s -m {timeout} -H 'Authorization: Bearer {bench.cluster.config.admin_token()}' "
        + shlex.quote(url),
        timeout=timeout + 15,
        check=False,
    )
    try:
        return json.loads(answer)
    except ValueError:
        return {"error": answer[:300]}


def _codes(result: dict) -> dict:
    return {step["name"]: step["code"] for step in result.get("steps", [])}


def p2_region_storage(bench) -> None:
    """SE-2282, see the module docstring."""
    if not multiregion.enabled():
        bench.check("the scenario runs on the multi-region rig (rig.py)", False)
        return
    config = load()
    delayed = os.environ.get("CLUSTER_MR_DELAYED") == "1"
    rtt = 2 * config.delay_ms if delayed else 0
    cluster = bench.cluster
    shared = cluster.config.root / "shared"
    # The shared directory outlasts prepare(): no records of an earlier run.
    cluster.kill()
    shutil.rmtree(shared, ignore_errors=True)
    bench.start_cluster()
    bench.check(
        "cluster-storage runs on the main host and serves <root>/shared",
        bool(cluster.storage_pids()) and (shared / ".uploads").is_dir(),
        str(cluster.storage_pids()),
    )
    remote_shared = multiregion.ssh(
        config, f"test -e {shared} && echo present || echo absent", check=False
    ).strip()
    bench.check(
        "the remote host has no shared directory",
        remote_shared == "absent",
        remote_shared,
    )

    # 1. node-2 across the link.
    table = {}
    for label, size in (("0.5 MB", 512 * 1024), ("34 MB", 34 * 1024 * 1024)):
        far = _store(
            bench, "node-2", op="exercise", tag=f"far-{size}", size=size, timeout=300
        )
        bench.record(f"node-2-exercise-{size}", far)
        bench.check(
            f"node-2 (remote host): every call of the exercise with a {label} grid answers as designed",
            _codes(far) == EXPECTED and far.get("equal") is True,
            json.dumps(far)[:600],
        )
        for step in far.get("steps", []):
            table[
                (
                    f"{step['name']} ({label})"
                    if step["name"].startswith("hangar")
                    else step["name"]
                )
            ] = step["ms"]
    bench.record("latency-node-2-ms", table)
    if delayed:
        for name, trips in ROUND_TRIPS.items():
            ms = table.get(name, table.get(f"{name} (0.5 MB)"))
            # A blob on a connection that was idle starts at TCP's initial window (10 segments) and doubles it
            # every round trip: half a megabyte needs about six more round trips (slow start).
            ramp = 7 if name in ("hangar save", "hangar load") else 0
            low, high = trips * (rtt - 25), (trips + ramp + 0.6) * rtt + 60
            bench.check(
                f"node-2: {name} takes {trips} round trip(s) of {rtt} ms ({ms} ms)",
                ms is not None and low <= ms <= high,
                f"{low}..{high}",
            )
    near = _store(bench, "node-1", op="exercise", tag="near", size=512 * 1024)
    bench.record("node-1-exercise", near)
    slowest = max((step["ms"] for step in near.get("steps", [])), default=1e9)
    bench.check(
        f"node-1 (main host): the same calls are local ({slowest} ms the slowest)",
        _codes(near) == EXPECTED and slowest < 150,
        json.dumps(near)[:400],
    )

    # 2. One store for every process, and compare-and-set between hosts.
    wrote = _store(
        bench,
        "node-2",
        op="put",
        key="bed/shared/marker.txt",
        text="from node-2",
        version="absent",
    )
    on_disk = sorted(shared.glob("plugins/*/bed/shared/marker.txt"))
    bench.check(
        "a record node-2 wrote is a file under the main host's shared directory",
        wrote.get("code") == "Ok"
        and len(on_disk) == 1
        and on_disk[0].read_text() == "from node-2",
        str(on_disk),
    )
    for node_id in ("node-1", "wa-1"):
        seen = _store(bench, node_id, op="get", key="bed/shared/marker.txt")
        bench.check(
            f"{node_id} reads node-2's record with the same version",
            seen.get("text") == "from node-2"
            and seen.get("version") == wrote.get("version"),
            json.dumps(seen)[:300],
        )
    appended = {}

    def append(node_id: str) -> None:
        appended[node_id] = _store(
            bench,
            node_id,
            op="append",
            key="bed/shared/race.txt",
            tag=node_id,
            count=15,
            timeout=300,
        )

    threads = [
        threading.Thread(target=append, args=(node_id,))
        for node_id in ("node-1", "node-2")
    ]
    for thread in threads:
        thread.start()
    for thread in threads:
        thread.join()
    lines = (
        _store(bench, "wa-1", op="get", key="bed/shared/race.txt").get("text") or ""
    ).split()
    bench.record("append-race", appended)
    bench.check(
        "node-1 and node-2 appending to one record at once: 30 lines, none lost or doubled",
        len(lines) == 30
        and len(set(lines)) == 30
        and all(a.get("failed") == 0 for a in appended.values()),
        json.dumps(appended)[:300],
    )

    # 3. From the game thread.
    game = _store(
        bench,
        "node-2",
        op="exercise",
        tag="game",
        size=512 * 1024,
        thread="game",
        timeout=300,
    )
    held = max((step["heldMs"] for step in game.get("steps", [])), default=1e9)
    bench.record("node-2-game-thread", game)
    bench.check(
        f"calls started on node-2's game thread return at once (held at most {held} ms)",
        _codes(game) == EXPECTED and held < 5,
        json.dumps(game)[:400],
    )

    # 4. The link is cut.
    hold = int(os.environ.get("CLUSTER_MR_HOLD_SECONDS", "0"))
    if hold < 2 * CUT_SECONDS:
        bench.check(
            f"the link cut needs CLUSTER_MR_HOLD_SECONDS of {2 * CUT_SECONDS} or more",
            False,
            str(hold),
        )
    else:
        far = cluster.node_endpoint("node-2")
        netem.cut(config, True)
        cut_at = time.time()
        try:
            first = _store_from_its_host(
                bench,
                config,
                far,
                op="exercise",
                tag="cut-1",
                size=512 * 1024,
                thread="game",
            )
            first_after = round(time.time() - cut_at, 1)
            codes = set(_codes(first).values())
            bench.record("node-2-cut-first", first)
            bench.check(
                f"node-2's calls during the cut answer Unavailable or Timeout, the first exercise within {first_after} s",
                bool(codes)
                and codes <= {"Unavailable", "Timeout"}
                and first_after < 20,
                json.dumps(first)[:400],
            )
            again = _store_from_its_host(
                bench,
                config,
                far,
                op="exercise",
                tag="cut-2",
                size=512 * 1024,
                thread="game",
                timeout=60,
            )
            total = round(sum(step["ms"] for step in again.get("steps", [])), 1)
            held = max((step["heldMs"] for step in again.get("steps", [])), default=1e9)
            bench.record("node-2-cut-again", again)
            # Each step also waits for the game thread to take the call, a frame or two.
            bench.check(
                f"once the link is known down every call answers Unavailable at once ({total} ms for ten steps"
                " started on the game thread)",
                set(_codes(again).values()) == {"Unavailable"} and total < 1000,
                json.dumps(again)[:400],
            )
            bench.check(
                f"node-2's game thread is not held during the cut ({held} ms at most)",
                held < 5,
            )
            local = _store(
                bench, "node-1", op="exercise", tag="cut-near", size=512 * 1024
            )
            bench.check(
                "node-1 on the main host is not affected by the cut",
                _codes(local) == EXPECTED,
                json.dumps(local)[:300],
            )
            time.sleep(max(0.0, CUT_SECONDS - (time.time() - cut_at)))
        finally:
            netem.cut(config, False)
        healed_at, back = time.time(), {}
        while time.time() - healed_at < 60:
            back = _store(
                bench,
                "node-2",
                op="exercise",
                tag=f"back-{int(time.time())}",
                size=512 * 1024,
            )
            if _codes(back) == EXPECTED:
                break
            time.sleep(1)
        bench.check(
            f"node-2's calls succeed again {round(time.time() - healed_at, 1)} s after the link returns",
            _codes(back) == EXPECTED,
            json.dumps(back)[:300],
        )
        bench.check(
            "no blob of the cut exercises reached the store",
            not list(shared.glob("plugins/*/bed/cut-1/GridBlobs/*/*")),
            str(list(shared.glob("plugins/*/bed/cut-*/**/*")))[:300],
        )

    # 5. The service dies.
    binaries = [
        pid
        for pid in cluster.storage_pids()
        if Path(f"/proc/{pid}/cmdline")
        .read_bytes()
        .split(b"\0")[0]
        .endswith(b"/cluster-storage")
    ]
    for pid in binaries:
        os.kill(pid, signal.SIGKILL)
    died_at, recovered = time.time(), {}
    while time.time() - died_at < 60:
        recovered = {
            node_id: _codes(
                _store(
                    bench,
                    node_id,
                    op="exercise",
                    tag=f"restart-{node_id}-{int(time.time())}",
                    size=512 * 1024,
                )
            )
            for node_id in ("node-1", "node-2")
        }
        if all(codes == EXPECTED for codes in recovered.values()):
            break
        time.sleep(1)
    bench.check(
        f"after cluster-storage was killed both nodes' calls succeed again within {round(time.time() - died_at, 1)} s",
        len(binaries) == 1 and all(codes == EXPECTED for codes in recovered.values()),
        json.dumps(recovered)[:300],
    )
    stats = json.loads(
        os.popen(
            f"CLUSTER_STORAGE_TOKEN={cluster.config.read_secret('join.token')} {cluster.storage_binary()} stats"
            f" --endpoint {cluster.config.storage_endpoint}"
        ).read()
        or "{}"
    )
    bench.record("storage-stats", stats)
    bench.check(
        f"cluster-storage's resident memory stays small ({round(stats.get('residentBytes', 0) / 1048576, 1)} MiB)",
        0 < stats.get("residentBytes", 0) < 64 << 20,
    )
    bench.exercised(latency=table, rtt=rtt)


p2_region_storage.regular_nodes = 2

SCENARIOS_REGION_STORAGE = {
    "P2-REGION-STORAGE": (
        p2_region_storage,
        "SE-2282: plugins' shared store through the storage service, from a remote node",
        "2",
    ),
}
