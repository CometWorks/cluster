"""SE-2446: what a region node stores after the Registry declared it Dead never reaches the shared storage.

``P2-REGION-STORAGE-FENCE`` needs the rig as ``P2-REGION-AUTHORITY-FENCE`` does: ``CLUSTER_MR_REGIONS=1
CLUSTER_MR_REMOTE_SERVING=2 CLUSTER_MR_HOLD_SECONDS=30`` and the delay on. node-1 and the World Authority are on the
main host with cluster-storage, node-2 and node-3 on the region host.

node-2 writes a record through PluginSdk's SharedStore, as a plugin stores a home. The region link is cut for longer
than the window: the Registry declares node-2 Dead and its timeline is rolled back. node-2 keeps running and keeps
writing the record (every 0.2 s, by a loop on the region host, which the cut does not reach). During the cut its calls
answer Unavailable. When the link returns its storage connection is back before its heartbeat brings the 409, and it
goes on writing until it is fenced.

Before SE-2446 the service took those writes: compare-and-set stops lost updates, not a rolled-back timeline. With it:
- no write node-2 makes after it was declared Dead answers Ok, during the cut or after the return;
- a write sent to the service as node-2's dead epoch (``cluster-storage put --as``, from the main host, which
  needs no link and loses no race against the heartbeat) is refused as Fenced, and one as node-1's epoch lands;
- the record is the one from before the cut, for node-1 and on the main host's disk;
- node-2's store closes when the node is fenced, or at the first write the service refuses, whichever comes first.

Two steps before the cut measure what the check costs and what it does while the Gateway is away:
- ``cluster-storage bench`` on the main host as node-1's epoch (every write asks the Registry) and as no node (none does);
- the Gateway process is stopped (SIGSTOP) for 4 s, as when it is being replaced: node-1 and node-2 each write a
  record meanwhile, which must land on the strength of the verdict of their last ping.
"""

from __future__ import annotations

import http.client
import json
import os
import re
import shlex
import signal
import threading
import time
import urllib.parse

from cluster import wait_until
from scenarios_core import _lines
from scenarios_region_authority_fence import FENCE, REGION_NODE, _try

import netem
import remote as multiregion
from rigconfig import load

KEY = "bed/fence/home.txt"
BEFORE = "before-the-cut"
#: The longest the writer on the region host runs: the window, the wait for the Dead verdict and the fence.
WRITER_SECONDS = 420


def _storage_stats(cluster) -> dict:
    out = os.popen(
        f"CLUSTER_STORAGE_TOKEN={cluster.config.read_secret('join.token')} {cluster.storage_binary()} stats"
        f" --endpoint 127.0.0.1:{cluster.config.storage_endpoint.rpartition(':')[2]}"
    ).read()
    return _try(lambda: json.loads(out), {}) or {}


def _put_as(cluster, node: str, epoch, key: str, text: str) -> str:
    """One put through the service's command line client, as that node epoch. Its output, "ok" when it wrote."""
    out = os.popen(
        f"printf %s {shlex.quote(text)} | CLUSTER_STORAGE_TOKEN={cluster.config.read_secret('join.token')} "
        f"{cluster.storage_binary()} put {shlex.quote(key)} --as {node}:{epoch}"
        f" --endpoint 127.0.0.1:{cluster.config.storage_endpoint.rpartition(':')[2]} 2>&1 && echo ok"
    ).read()
    return out.strip()[-200:]


def _bench(cluster, prefix: str, identity: str | None) -> dict:
    """The record lines of ``cluster-storage bench``: {call: {"medianMs", "p99Ms", "perSecond"}}."""
    out = os.popen(
        f"CLUSTER_STORAGE_BENCH_ROUNDS=200 CLUSTER_STORAGE_TOKEN={cluster.config.read_secret('join.token')} "
        f"{cluster.storage_binary()} bench {shlex.quote(prefix)} {'--as ' + identity if identity else ''}"
        f" --endpoint 127.0.0.1:{cluster.config.storage_endpoint.rpartition(':')[2]} 2>&1"
    ).read()
    rows = {}
    for name, median, p99, rate in re.findall(
        r"^(.+?)\s+median\s+([\d.]+) ms\s+p99\s+([\d.]+) ms.*?(\d+)/s", out, re.M
    ):
        rows[name.strip()] = {
            "medianMs": float(median),
            "p99Ms": float(p99),
            "perSecond": int(rate),
        }
    return rows or {"error": out[-300:]}


def p2_region_storage_fence(bench) -> None:
    """SE-2446, see the module docstring."""
    hold = int(os.environ.get("CLUSTER_MR_HOLD_SECONDS", "0"))
    ready = (
        multiregion.regions()
        and multiregion.remote_share(3) == 2
        and hold > 0
        and os.environ.get("CLUSTER_MR_DELAYED") == "1"
    )
    bench.check(
        "runs on the two-region rig with two region nodes, a hold window and the delay on",
        ready,
        json.dumps({"regions": multiregion.regions(), "hold": hold}),
    )
    if not ready:
        return
    config = load()
    host = config.remote.name
    cluster = bench.cluster
    bench.start_cluster()
    bench.quiesce(timeout=120)
    cluster.post("/automatic/pause")

    def store(node: str, **query) -> dict:
        return (
            _try(
                lambda: cluster.node(
                    node, "/plugin-store?" + urllib.parse.urlencode(query), timeout=30
                ),
                {},
            )
            or {}
        )

    def link():
        answer = cluster.get("/admin/v1/regions")
        rows = answer.get("data", answer).get("linkLoss") or []
        return next((row for row in rows if row.get("host") == host), {})

    self_test = (
        _try(
            lambda: cluster.node(
                "node-1", "/self-test?section=storage-fence", timeout=60
            )
        )
        or {}
    )
    bench.check(
        "node self-test storage-fence (the shared store identifies itself, and closes at a refused write or a fence)",
        self_test.get("ok") is True and self_test.get("ran") == ["storage-fence"],
        json.dumps(self_test)[:300],
    )
    wrote = store(REGION_NODE, op="put", key=KEY, text=BEFORE)
    bench.check(
        "node-2, a member, writes the record",
        wrote.get("code") == "Ok",
        json.dumps(wrote)[:300],
    )
    stats0 = _storage_stats(cluster)
    epochs = {row["Node"]: row["Epoch"] for row in cluster.get("/registry/nodes")}
    plugin_folder = (
        sorted((cluster.config.root / "shared").glob(f"plugins/*/{KEY}"))[0]
        .parents[2]
        .name
    )
    direct_key = f"plugins/{plugin_folder}/{KEY}"

    # What the check costs, on the main host, where the service, the Registry and the disk are.
    # Without, with, without: the second run without shows how much two runs differ by themselves.
    unchecked = _bench(cluster, f"plugins/{plugin_folder}/bed/bench-unchecked", None)
    checked = _bench(
        cluster,
        f"plugins/{plugin_folder}/bed/bench-checked",
        f"node-1:{epochs['node-1']}",
    )
    again = _bench(cluster, f"plugins/{plugin_folder}/bed/bench-unchecked", None)
    bench.record(
        "check-cost",
        {"asNode1": checked, "asNoNode": unchecked, "asNoNodeAgain": again},
    )
    cost = {
        name: (
            checked.get(name) or {},
            unchecked.get(name) or {},
            again.get(name) or {},
        )
        for name in (
            "put record 1.4 KB",
            "compare-and-set record",
            "upload blob 0.5 MB",
            "upload blob 34 MB",
        )
    }
    bench.check(
        "[INFO] writes with the Registry check / without / without again, median ms (p99 ms, per second): "
        + "; ".join(
            f"{name} "
            + " / ".join(
                f"{r.get('medianMs')} ({r.get('p99Ms')}, {r.get('perSecond')}/s)"
                for r in rows
            )
            for name, rows in cost.items()
        ),
        "error" not in checked and "error" not in unchecked,
        json.dumps({"asNode1": checked, "asNoNode": unchecked})[:600],
    )

    # The same write as node-1 and as no node in turn, so both see the same disk at the same time: separate bench
    # runs differ by several ms by themselves.
    compared = os.popen(
        f"CLUSTER_STORAGE_BENCH_ROUNDS=200 CLUSTER_STORAGE_TOKEN={cluster.config.read_secret('join.token')} "
        f"{cluster.storage_binary()} compare plugins/{plugin_folder}/bed --as node-1:{epochs['node-1']}"
        f" --endpoint 127.0.0.1:{cluster.config.storage_endpoint.rpartition(':')[2]} 2>&1"
    ).read()
    bench.record("check-cost-in-turn", {"output": compared.splitlines()})
    bench.check(
        "[INFO] record writes in turn: "
        + " | ".join(" ".join(line.split()) for line in compared.splitlines()),
        compared.count("median") == 2,
        compared[-300:],
    )

    # The question itself, as the service asks it: one kept-alive connection to the Registry.
    asked = []
    connection = http.client.HTTPConnection(cluster.config.gateway_bind, timeout=5)
    for _ in range(300):
        began = time.perf_counter()
        connection.request(
            "GET",
            f"/registry/nodes/member?node=node-1&epoch={epochs['node-1']}",
            headers={
                "Authorization": "Bearer " + cluster.config.read_secret("join.token")
            },
        )
        answer = connection.getresponse()
        answer.read()
        asked.append((time.perf_counter() - began) * 1000)
    connection.close()
    asked.sort()
    bench.check(
        f"[INFO] the Registry answers the membership question in {asked[150]:.2f} ms (median), "
        f"{asked[297]:.2f} ms (p99), HTTP {answer.status}",
        answer.status == 200,
    )

    # The Gateway process away for about 5 s (well inside the lease time, so no node is declared dead for it).
    # The nodes are asked on their own hosts: the launcher's own node calls go through the Gateway.
    graced0 = _storage_stats(cluster).get("gracedWrites", 0)
    gateway = cluster._pgrep(f"ClusterRegistry.*{re.escape(str(cluster.config.root))}")
    token = cluster.config.admin_token()
    calls = {}
    for node in ("node-1", REGION_NODE):
        query = urllib.parse.urlencode(
            {"op": "put", "key": f"bed/fence/swap-{node}.txt", "text": "during"}
        )
        calls[node] = (
            f"curl -s -m 8 -H {shlex.quote('Authorization: Bearer ' + token)} "
            + shlex.quote(
                f"http://{cluster.node_endpoint(node)}/cluster/plugin-store?{query}"
            )
        )
    during = {}

    def write_during(node: str) -> None:
        began = time.time()
        if node == REGION_NODE:
            out = _try(
                lambda: multiregion.ssh(config, calls[node], timeout=20, check=False),
                "",
            )
        else:
            out = os.popen(calls[node]).read()
        during[node] = {
            **(_try(lambda: json.loads(out), {}) or {"raw": (out or "")[:200]}),
            "s": round(time.time() - began, 2),
        }

    writers = [
        threading.Thread(target=write_during, args=(node,), daemon=True)
        for node in calls
    ]
    for pid in gateway:
        os.kill(pid, signal.SIGSTOP)
    stopped = time.time()
    try:
        time.sleep(0.5)
        for thread in writers:
            thread.start()
        for thread in writers:
            thread.join(max(0.1, stopped + 7 - time.time()))
    finally:
        for pid in gateway:
            os.kill(pid, signal.SIGCONT)
    away = round(time.time() - stopped, 1)
    for thread in writers:
        thread.join(15)
    graced = _storage_stats(cluster).get("gracedWrites", 0) - graced0
    bench.check(
        f"with the Gateway stopped for {away} s, node-1 and node-2 still write ({during.get('node-1', {}).get('s')} s and "
        f"{during.get(REGION_NODE, {}).get('s')} s; {graced} write(s) on the last verdict)",
        len(gateway) >= 1
        and all(row.get("code") == "Ok" for row in during.values())
        and graced >= 2,
        json.dumps({"gatewayPids": gateway, "during": during, "graced": graced}),
    )
    time.sleep(5)
    bench.quiesce(timeout=120)

    # A loop on the region host: it reaches node-2's control endpoint locally, through the cut and without the
    # delay of an ssh round trip per write. Each line: the time and node-2's answer.
    control = cluster.node_endpoint(REGION_NODE)
    token = cluster.config.admin_token()
    stop_file = f"/tmp/storage-fence-stop-{os.getpid()}"
    url = f"http://{control}/cluster/plugin-store?" + urllib.parse.urlencode(
        {"op": "put", "key": KEY}
    )
    loop = (
        f"rm -f {stop_file}; n=0; end=$(( $(date +%s) + {WRITER_SECONDS} )); "
        f'while [ $(date +%s) -lt $end ] && [ ! -e {stop_file} ]; do n=$((n+1)); printf "%s " $(date +%s.%N); '
        f"curl -s -m 5 -H {shlex.quote('Authorization: Bearer ' + token)} "
        f'{shlex.quote(url)}"&text=rolled-back-$n"; echo; sleep 0.2; done'
    )
    output: list[str] = []
    writer = threading.Thread(
        target=lambda: output.append(
            _try(
                lambda: multiregion.ssh(
                    config, loop, timeout=WRITER_SECONDS + 60, check=False
                ),
                "",
            )
            or ""
        ),
        daemon=True,
    )
    started = time.time()
    timings: dict = {}
    netem.cut(config, True)
    writer.start()
    dead_at = None
    try:
        wait_until(
            lambda: link().get("state") == "lost" or None,
            30 + hold + 60,
            "the window to run out",
        )
        wait_until(
            lambda: _lines(
                bench,
                "gateway",
                rf"Declaring {REGION_NODE} epoch \d+ dead|lease expired .*node={REGION_NODE} "
                rf"|Node control: {REGION_NODE} @\S+ failed|region host {host} stayed silent",
            )
            or None,
            120,
            "node-2 to be declared dead",
        )
        dead_at = time.time()
        timings["deadAfterS"] = round(dead_at - started, 1)
        # The service's own check, without the race between node-2's reconnect and its heartbeat.
        as_dead = _put_as(
            cluster, REGION_NODE, epochs[REGION_NODE], direct_key, "rolled-back-direct"
        )
        as_member = _put_as(
            cluster, "node-1", epochs["node-1"], direct_key + ".node-1", "from-node-1"
        )
        time.sleep(5)
    finally:
        netem.cut(config, False)
        returned_at = time.time()
        timings["cutS"] = round(returned_at - started, 1)
    fenced = _try(
        lambda: wait_until(
            lambda: _lines(bench, REGION_NODE, FENCE) or None, 120, "node-2 to fence"
        ),
        None,
    )
    timings["fencedAfterReturnS"] = round(time.time() - returned_at, 1)
    time.sleep(3)  # a write in flight at the fence has its answer by now
    multiregion.ssh(config, f"touch {stop_file}", check=False)
    writer.join(60)
    multiregion.ssh(config, f"rm -f {stop_file}", check=False)

    # The bed's hosts share one clock, so the loop's times compare with ours.
    codes = {"cut": {}, "dead": {}, "gap": {}}
    accepted = []
    for line in "".join(output).splitlines():
        stamp, _, answer = line.partition(" ")
        at = _try(lambda: float(stamp))
        code = (_try(lambda: json.loads(answer), {}) or {}).get("code") or "no answer"
        if at is None:
            continue
        phase = (
            "gap"
            if at >= returned_at
            else "dead" if dead_at and at >= dead_at else "cut"
        )
        codes[phase][code] = codes[phase].get(code, 0) + 1
        if code == "Ok" and phase != "cut":
            accepted.append(line[:200])
    seen = store("node-1", op="get", key=KEY)
    on_disk = sorted((cluster.config.root / "shared").glob(f"plugins/*/{KEY}"))
    disk_text = on_disk[0].read_text() if len(on_disk) == 1 else None
    stats = _storage_stats(cluster)
    refused = stats.get("fencedWrites", 0) - stats0.get("fencedWrites", 0)
    closed = _lines(bench, REGION_NODE, r"shared store closed, this node is fenced")
    answered_in_gap = sum(
        count for code, count in codes["gap"].items() if code != "no answer"
    )
    result = {
        "codes": codes,
        "accepted": accepted[:5],
        "record": seen.get("text"),
        "onDisk": disk_text,
        "fencedWrites": refused,
        "asDeadEpoch": as_dead,
        "asMember": as_member,
        "timings": timings,
        "closed": closed[-1:],
        "fenced": (fenced or [])[-1:],
    }
    bench.record("storage-fence", result)
    bench.check(
        f"[INFO] node-2's writes: {codes['cut']} cut off, {codes['dead']} once declared Dead, {codes['gap']} after "
        f"the return; the service refused {refused}; fenced {timings['fencedAfterReturnS']} s after the return",
        True,
        json.dumps(result),
    )
    bench.check(
        "node-2 answered writes after the link returned (else this run proves nothing)",
        answered_in_gap > 0,
        json.dumps(result),
    )
    bench.check("node-2 fenced after the return", bool(fenced), json.dumps(result))
    bench.check(
        "no write node-2 made after it was declared Dead was accepted",
        not accepted,
        json.dumps(result),
    )
    bench.check(
        "the service refuses a write sent as node-2's dead epoch (Fenced) and takes one sent as node-1's",
        "Fenced" in as_dead and as_member == "ok" and refused >= 1,
        json.dumps(result),
    )
    bench.check(
        "the record is the one from before the cut, for node-1 and on the main host's disk",
        seen.get("text") == BEFORE and disk_text == BEFORE,
        json.dumps(result),
    )
    bench.check(
        "node-2's shared store closed at the fence", bool(closed), json.dumps(result)
    )
    bench.exercised(**timings, writesAfterReturn=answered_in_gap, fencedWrites=refused)


p2_region_storage_fence.regular_nodes = 3

SCENARIOS_REGION_STORAGE_FENCE = {
    "P2-REGION-STORAGE-FENCE": (
        p2_region_storage_fence,
        "SE-2446: a region node's storage writes after it was declared Dead never land",
        "2",
    ),
}
