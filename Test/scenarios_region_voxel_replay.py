"""SE-2445: a region node killed during a cut past the window, then started again on its data root, does not replay
the Dead epoch's terrain edits into the world.

``P2-REGION-VOXEL-REPLAY`` needs the rig of ``P2-REGION-AUTHORITY-FENCE`` (``CLUSTER_MR_REGIONS=1
CLUSTER_MR_REMOTE_SERVING=2 CLUSTER_MR_HOLD_SECONDS=30``, delay on). node-1 and the World Authority are on the main
host, node-2 on the region host.

1. The region link is cut. node-2 writes one voxel cube of an asteroid every 2 s; its voxel outbox holds the entries,
   since it cannot reach the World Authority.
2. node-2's process is SIGKILLed with the entries queued, before any fence. The window runs out and the Registry
   declares that epoch Dead.
3. The link returns and the same command line starts node-2 again on the same data root, as a host that rebooted
   would. It registers a new epoch and sends the entries left from the previous session.
4. The new epoch writes the cube again.

Before SE-2445 the World Authority appended the Dead epoch's entries: its journal of the asteroid grows after the
restart. With it the World Authority refuses them (``voxel-epoch-fenced``), node-2 drops them, the journal stays where
it was, and the new epoch's own edits are appended (the fence does not refuse the node as a whole).
"""

from __future__ import annotations

import base64
import json
import os
import shlex
import time

from cluster import wait_until
from scenarios_core import _lines

import netem
import remote as multiregion
from rigconfig import load
from scenarios_region_authority_fence import CUBE, CUBE_SIZE, VOXEL_REFUSED, _try

REGION_NODE = "node-2"
ASTEROID = 2_100_000
VOXEL_DROPPED_ENTRY = r"voxel_outbox dropped operation="

# Runs on the region host: "kill PATTERN SPEC" saves the node's command line, environment, working directory and stdout
# to SPEC and SIGKILLs it; "launch SPEC" starts that again in a new session (so it outlives the ssh call).
_HELPER = r"""
import json, os, re, signal, subprocess, sys
mode, spec = sys.argv[1], sys.argv[-1]
if mode == "kill":
    for pid in filter(str.isdigit, os.listdir("/proc")):
        try:
            argv = open(f"/proc/{pid}/cmdline", "rb").read().split(b"\0")
            comm = open(f"/proc/{pid}/comm").read().strip()
        except OSError:
            continue
        if comm in ("bash", "sh", "nsenter", "ssh", "sudo") or comm.startswith("python") or int(pid) == os.getpid():
            continue
        if not re.search(sys.argv[2], b" ".join(argv).decode(errors="replace")):
            continue
        env = open(f"/proc/{pid}/environ", "rb").read().split(b"\0")
        out = os.readlink(f"/proc/{pid}/fd/1")
        json.dump({"argv": [a.decode() for a in argv if a], "cwd": os.readlink(f"/proc/{pid}/cwd"),
                   "env": dict(e.decode(errors="replace").split("=", 1) for e in env if b"=" in e),
                   "out": out if out.startswith("/") else None}, open(spec, "w"))
        os.kill(int(pid), signal.SIGKILL)
        print(pid)
        break
else:
    saved = json.load(open(spec))
    out = open(saved["out"] or spec + ".log", "ab")
    print(subprocess.Popen(saved["argv"], env=saved["env"], cwd=saved["cwd"], stdin=subprocess.DEVNULL, stdout=out,
                           stderr=subprocess.STDOUT, start_new_session=True, close_fds=True).pid)
"""


def _helper(config, *args: str) -> str:
    code = base64.b64encode(_HELPER.encode()).decode()
    script = f'python3 -c "$(echo {code} | base64 -d)" ' + " ".join(shlex.quote(arg) for arg in args)
    return multiregion.ssh(config, script, timeout=60).strip()


def _row(bench, node: str) -> dict:
    rows = _try(lambda: bench.cluster.get("/registry/nodes"), []) or []
    rows = rows.get("data", rows) if isinstance(rows, dict) else rows
    return next((row for row in rows if row.get("Node") == node), {})


def p2_region_voxel_replay(bench) -> None:
    """SE-2445, see the module docstring."""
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
    bench.start_cluster()
    bench.quiesce(timeout=120)
    bench.cluster.post("/automatic/pause")

    def link():
        answer = bench.cluster.get("/admin/v1/regions")
        rows = answer.get("data", answer).get("linkLoss") or []
        return next((row for row in rows if row.get("host") == host), {})

    storage = bench.cluster.node(
        "wa-1", f"/voxel-test-spawn-asteroid?x={ASTEROID}&y={ASTEROID}&z={ASTEROID}&radius=60&seed=29", "POST"
    )["name"]
    cube = f"storage={storage}&x={CUBE[0]}&y={CUBE[1]}&z={CUBE[2]}&size={CUBE_SIZE}"

    def cube_hash(node: str):
        return _try(lambda: bench.cluster.node(node, f"/voxel-range-hash?{cube}", timeout=10).get("hash"))

    def journal_tail():
        answer = _try(lambda: bench.cluster.node("wa-1", "/voxel-journal-tails", timeout=10))
        return None if answer is None else (answer.get("tails") or {}).get(storage, 0)

    control = bench.cluster.node_endpoint(REGION_NODE)
    token = bench.cluster.config.admin_token()
    writes = {"n": 0}

    def write() -> bool:
        # From the region host over ssh: it reaches node-2's control endpoint locally, and ssh stays up through the cut.
        writes["n"] += 1
        content = 30 + (writes["n"] * 37) % 200
        command = (
            f"curl -s -m 5 -X POST --data '' -H {shlex.quote('Authorization: Bearer ' + token)} "
            f"'http://{control}/cluster/voxel-test-write?{cube}&content={content}&material=1'"
        )
        return '"hash"' in (_try(lambda: multiregion.ssh(config, command, timeout=20, check=False), "") or "")

    wait_until(lambda: cube_hash(REGION_NODE) and cube_hash("node-1"), 180, "the asteroid on node-2 and node-1")
    terrain = cube_hash("node-1")
    tail = journal_tail()
    old_epoch = _row(bench, REGION_NODE).get("Epoch")
    voxel_refused0 = len(_lines(bench, "wa-1", VOXEL_REFUSED))
    result: dict = {"oldEpoch": old_epoch, "terrainBefore": terrain, "journalTailBefore": tail}
    spec = f"{bench.cluster.config.root}/{REGION_NODE}-launch.json"
    pattern = f"MagnetarInterim.*{bench.cluster.config.root}/{REGION_NODE}-data"
    started = time.time()
    netem.cut(config, True)
    try:
        result["writtenDuringCut"] = sum(write() for _ in range(6) if not time.sleep(2))
        result["killedPid"] = _helper(config, "kill", pattern, spec)
        result["killedAfterS"] = round(time.time() - started, 1)
        wait_until(lambda: link().get("state") == "lost" or None, 30 + hold + 60, "the window to run out")
        wait_until(lambda: _row(bench, REGION_NODE).get("State") in (2, "Dead") or None, 120, "node-2 to be Dead")
        result["deadAfterS"] = round(time.time() - started, 1)
    finally:
        netem.cut(config, False)
        result["cutS"] = round(time.time() - started, 1)
    time.sleep(10)
    result["relaunchedPid"] = _try(lambda: _helper(config, "launch", spec))
    row = (
        _try(
            lambda: wait_until(
                lambda: (
                    lambda r: (
                        r if (r.get("Epoch") or 0) > (old_epoch or 0) and r.get("State") in (0, "Active") else None
                    )
                )(_row(bench, REGION_NODE)),
                600,
                "node-2 to register a new epoch",
            ),
            {},
        )
        or {}
    )
    result["newEpoch"] = row.get("Epoch")
    # The entries left from the previous session drain first after the restart.
    _try(
        lambda: wait_until(
            lambda: _lines(bench, "wa-1", VOXEL_REFUSED)[voxel_refused0:]
            or (journal_tail() or 0) > (tail or 0)
            or None,
            180,
            "the previous session's entries to reach the WA",
        )
    )
    time.sleep(15)
    result["journalTailAfterRestart"] = journal_tail()
    result["terrainAfterRestart"] = cube_hash("node-1")
    voxel_refused = _lines(bench, "wa-1", VOXEL_REFUSED)[voxel_refused0:]
    voxel_dropped = _lines(bench, REGION_NODE, VOXEL_DROPPED_ENTRY)
    result.update(
        voxelRefused=len(voxel_refused), voxelRefusedSample=voxel_refused[:2], voxelDropped=len(voxel_dropped)
    )
    # The new epoch's own edits.
    _try(lambda: wait_until(lambda: cube_hash(REGION_NODE), 300, "the asteroid on the restarted node-2"))
    result["writtenByNewEpoch"] = sum(write() for _ in range(3) if not time.sleep(2))
    result["journalTailAfterNewEdits"] = _try(
        lambda: wait_until(
            lambda: (lambda t: t if t is not None and t > (result["journalTailAfterRestart"] or 0) else None)(
                journal_tail()
            ),
            60,
            "the new epoch's edits on the WA",
        )
    )
    bench.record("voxel-replay", result)
    evidence = json.dumps(result)
    bench.check(
        "node-2 wrote the cube during the cut and was killed with the entries queued (else this run proves nothing)",
        result["writtenDuringCut"] > 0 and bool(result["killedPid"]),
        evidence,
    )
    bench.check("node-2 started again on its data root under a new epoch", bool(result["newEpoch"]), evidence)
    bench.check(
        "SE-2445: the WA's journal of the asteroid gained no entry of the Dead epoch after the restart",
        tail is not None and result["journalTailAfterRestart"] == tail,
        evidence,
    )
    bench.check(
        "SE-2445: node-1's cube after the restart equals the one before the cut",
        terrain is not None and result["terrainAfterRestart"] == terrain,
        evidence,
    )
    bench.check(
        "SE-2445: the WA refused the Dead epoch's entries and node-2 dropped them",
        bool(voxel_refused) and bool(voxel_dropped),
        evidence,
    )
    bench.check(
        "the new epoch's own edits reach the WA's journal",
        result["writtenByNewEpoch"] > 0 and result["journalTailAfterNewEdits"] is not None,
        evidence,
    )
    bench.exercised(
        writtenDuringCut=result["writtenDuringCut"],
        voxelRefused=len(voxel_refused),
        oldEpoch=old_epoch,
        newEpoch=result["newEpoch"],
    )


p2_region_voxel_replay.regular_nodes = 3

SCENARIOS_REGION_VOXEL_REPLAY = {
    "P2-REGION-VOXEL-REPLAY": (
        p2_region_voxel_replay,
        "SE-2445: a region node killed during a cut and started again on its data root does not replay the Dead "
        "epoch's voxel edits",
        "2",
    ),
}
