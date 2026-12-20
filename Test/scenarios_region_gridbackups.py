"""SE-2282: the Grid Backups plugin on both hosts of the multi-region rig, storing through the storage service.

``P2-REGION-GRIDBACKUPS`` needs the rig's two hosts with regions and a hold window (``CLUSTER_MR_REGIONS=1
CLUSTER_MR_HOLD_SECONDS=60``) and Grid Backups as an extra plugin of the nodes and the World Authority::

    P=$(python scenarios_region_gridbackups.py build GRID_BACKUPS_REPO OUT)
    CLUSTER_EXTRA_PLUGINS=node:$P,wa:$P ... rig.py ... P2-REGION-GRIDBACKUPS

The main host runs the Gateway, the World Authority, node-1 and cluster-storage; the remote host runs the region relay
and node-2. Before the start the main host's shared directory gets a backup tree of live size (16,000 files in 400
grid folders), a tenth of it past the retention. One admin client joins through the region relay and plays on node-2.

1. Start: the World Authority's sweep deletes the backups past the retention, from the service's index.
2. A ship on node-1 and a ship on node-2 at the same time: each is backed up once, by its own node, and both backups
   are files on the main host. The remote host has no shared directory.
3. From the remote node: ``!gridbackup list`` and ``find`` over the tree of live size, and a restore that streams the
   backup down. Frame times on node-2 say what the game thread paid.
4. The link is cut: a new ship on node-2 is backed up into the node's upload queue on its own disk, and arrives on the
   main host after the link returns.
"""

from __future__ import annotations

import json
import os
import shutil
import subprocess
import sys
import time
from pathlib import Path

PLUGIN_ID = "9AC2F6A8-B8A7-4250-8814-BADE62C5CF3C"
CUT_SECONDS = 25
SPOT = 700_000.0
#: The backup tree before the start: owners x grids x backups, each a backup and its side file.
OWNERS, GRIDS, BACKUPS = 40, 10, 20
CONFIG = {
    "Enabled": "true",
    "BackupNobodyGrids": "true",
    "BackupNpcGrids": "true",
    "ScanIntervalSeconds": "5",
    # A steady ship is backed up once; the next backup of the same grid is ten minutes away
    "MinMinutesSinceLastSave": "10",
    "MaxMinutesSinceLastSave": "0",
    "BackupIfSteady": "true",
    "SteadySeconds": "5",
    "MaxBlockCountChange": "0",
    "MinBlocksForBackup": "5",
    "NumberOfBackupSaves": "5",
    "NumberOfDailyBackupSaves": "0",
    "DeleteBackupsOlderThanDays": "10",
    "ClusterSettleSeconds": "5",
    "PlayerNameOnFolders": "false",
    "UseSteamId": "false",
    "UploadQueueMegabytes": "64",
}


def build(repo: Path, out: Path, magnetar: str) -> Path:
    """Grid Backups as a local plugin folder (DLLs + manifest) for CLUSTER_EXTRA_PLUGINS."""
    subprocess.run(
        [
            "nice",
            "dotnet",
            "build",
            str(repo / "ServerPlugin/ServerPlugin.csproj"),
            "-c",
            "Release",
            "--nologo",
            "-v",
            "q",
            f"-p:Magnetar={magnetar}",
            "-p:MagnetarData=",
            "-o",
            str(out / ".build"),
        ],
        check=True,
    )
    folder = out / "GridBackups"
    folder.mkdir(parents=True, exist_ok=True)
    for dll in (out / ".build").glob("GridBackups*.dll"):
        shutil.copy2(dll, folder / dll.name)
    (folder / "GridBackups.xml").write_text(
        '<?xml version="1.0"?>\n<PluginData xmlns:xsd="http://www.w3.org/2001/XMLSchema" '
        'xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xsi:type="GitHubPlugin">'
        f"<Id>{PLUGIN_ID}</Id><FriendlyName>GridBackups</FriendlyName>"
        "<RepoId>CometWorks/grid-backups</RepoId><Commit>local</Commit><Runtimes>CoreCLR</Runtimes></PluginData>\n"
    )
    return folder


def seed(root: Path) -> tuple[int, int]:
    """A backup tree of live size under the backup root: (files, backups past the retention)."""
    old = time.time() - 30 * 86400
    files = expired = 0
    for owner in range(1, OWNERS + 1):
        for grid in range(1, GRIDS + 1):
            grid_id = 5_000_000 + owner * 1000 + grid
            folder = root / str(900_000 + owner) / f"Seeded {owner}-{grid}_{grid_id}"
            folder.mkdir(parents=True, exist_ok=True)
            for n in range(BACKUPS):
                name = f"2026_11_{1 + n % 28:02d}_10_00_{n:02d}_seed"
                (folder / f"{name}.sbc").write_text("<Definitions/>")
                (folder / f"{name}.json").write_text(
                    json.dumps(
                        {
                            "gridId": grid_id,
                            "name": f"Seeded {owner}-{grid}",
                            "ownerIdentityIds": [900_000 + owner],
                            "blocks": 8,
                        }
                    )
                )
                files += 2
                if n < BACKUPS // 10:
                    os.utime(folder / f"{name}.sbc", (old, old))
                    os.utime(folder / f"{name}.json", (old, old))
                    expired += 1
            marker = root / ".owners" / str(900_000 + owner)
            marker.mkdir(parents=True, exist_ok=True)
            (marker / str(grid_id)).write_text("")
            files += 1
    return files, expired


def p2_region_gridbackups(bench) -> None:
    """SE-2282, see the module docstring."""
    import netem
    import remote as multiregion
    from cluster import ClusterError, wait_until
    from rigconfig import load
    from scenarios_core import CLIENT_ID, _handover_url, _partitions

    hold = int(os.environ.get("CLUSTER_MR_HOLD_SECONDS", "0"))
    extra = os.environ.get("CLUSTER_EXTRA_PLUGINS", "")
    ready = (
        multiregion.enabled()
        and multiregion.regions()
        and hold >= 2 * CUT_SECONDS
        and "node:" in extra
        and "wa:" in extra
        and extra.count("GridBackups") >= 2
    )
    bench.check(
        "runs on the two-region rig with a hold window and Grid Backups on the nodes and the World Authority",
        ready,
        json.dumps({"hold": hold, "extra": extra})[:300],
    )
    if not ready:
        return
    config = load()
    cluster = bench.cluster
    shared = cluster.config.root / "shared"
    quasar = bench.run_root / "quasar-data"
    cluster.config.node_env["QUASAR_DATA_DIR"] = str(quasar)
    cfg = (
        '<?xml version="1.0" encoding="utf-8"?><GridBackupsConfig>'
        + "".join(f"<{key}>{value}</{key}>" for key, value in CONFIG.items())
        + "</GridBackupsConfig>"
    )
    seeded = {}
    start = cluster.start

    def start_with_config(nodes=None):
        # After prepare() wiped the run roots and before any process reads its plugin configuration.
        (quasar / "GridBackups").mkdir(parents=True, exist_ok=True)
        (quasar / "GridBackups" / "GridBackups.cfg").write_text(cfg, encoding="utf-8")
        multiregion.ssh(
            config,
            f"mkdir -p {quasar}/GridBackups && cat > {quasar}/GridBackups/GridBackups.cfg <<'CFG'\n{cfg}\nCFG",
        )
        return start(nodes)

    cluster.start = start_with_config
    cluster.kill()
    shutil.rmtree(shared, ignore_errors=True)
    # The plugin's folder in the shared directory, as the SDK names it: <id>-<16 hex digits of the id's SHA-256>.
    import hashlib

    folder = f"{PLUGIN_ID}-{hashlib.sha256(PLUGIN_ID.encode()).hexdigest()[:16]}"
    backups = shared / "plugins" / folder / "GridBackups"
    seeded["files"], seeded["expired"] = seed(backups)
    bench.record("seeded", seeded)
    bench.start_cluster()
    bench.quiesce(timeout=120)

    def tree() -> list[Path]:
        return [p for p in backups.rglob("*.sbc") if ".trash" not in p.parts]

    def backups_of(grid: int) -> list[Path]:
        """The probes of both nodes have the same name; their folders differ in the grid id."""
        return sorted(
            p for p in backups.rglob("*.sbc") if p.parent.name.endswith(f"_{grid}")
        )

    # 1. The World Authority's sweep, from the index.
    want = OWNERS * GRIDS * BACKUPS - seeded["expired"]
    try:
        wait_until(lambda: len(tree()) <= want or None, 180, "the sweep")
    except ClusterError:
        pass
    bench.check(
        f"sweep: the World Authority deleted the {seeded['expired']} backups past the retention of {OWNERS * GRIDS * BACKUPS}",
        len(tree()) == want,
        f"{len(tree())} left, {want} expected",
    )
    bench.check(
        "sweep: their side files went with them",
        len([p for p in backups.rglob("*.json") if p.parent.name.startswith("Seeded")])
        == want,
    )

    api = bench.start_client(
        CLIENT_ID, gateway=multiregion.region_listen(), render=False
    )
    bench.check(
        "the admin client spawned (joined through the region relay)",
        bool(bench.wait_spawned(CLIENT_ID)),
    )

    def place(entity):
        rows = bench.entity_owner(bench.diag("entities"), entity)
        return rows[0] if len(rows) == 1 else None

    def character_place():
        entity = bench._server_character(CLIENT_ID)
        return place(entity) if entity else None

    cluster.post("/automatic/pause")
    where = wait_until(character_place, 120, "the character's owner")
    if where[0] != "node-2":
        cluster.post(
            _handover_url(
                bench, where[1], source=where[0], target="node-2", client=CLIENT_ID
            ),
            timeout=300,
        )
        wait_until(
            lambda: (character_place() or ("",))[0] == "node-2" or None,
            300,
            "the character on node-2",
        )
    bench.quiesce(timeout=120)
    bench.check(
        "the admin plays on node-2, on the remote host",
        (character_place() or ("",))[0] == "node-2",
    )

    def hud() -> set:
        return {
            (m.get("sender"), m.get("text"), m.get("timestamp"))
            for m in api.get_chat_messages().get("hud") or []
        }

    def command(args: str, timeout: float = 60) -> tuple[str, float]:
        """The plugin's reply to a command and how long it took to arrive at the client."""
        before, sent = hud(), time.monotonic()
        api.send_chat(f"!gridbackup {args}")
        while time.monotonic() - sent < timeout:
            found = [
                t for _, t, _ in hud() - before if t and not t.startswith("!gridbackup")
            ]
            if found:
                time.sleep(1.0)  # the rest of a reply of several lines
                return "\n".join(
                    t
                    for _, t, _ in hud() - before
                    if t and not t.startswith("!gridbackup")
                ), round(time.monotonic() - sent - 1.0, 2)
            time.sleep(0.1)
        raise ClusterError(f"no reply to !gridbackup {args}")

    def frames(reset: bool = False) -> dict:
        return cluster.node("node-2", "/test-frames" + ("?reset=true" if reset else ""))

    def spawn(node: str, offset: float) -> tuple[int, str]:
        probe = cluster.node(
            node,
            f"/trash-test-spawn?x={SPOT + offset}&y=0&z=0&static=false&blocks=27",
            "POST",
        )
        grid = int(probe["grid"])
        wait_until(
            lambda: (place(grid) or ("",))[0] == node or None,
            120,
            f"the ship on {node}",
        )
        return grid, probe["name"]

    # 2. Both hosts back up at once.
    frames(reset=True)
    near, far = spawn("node-1", -200_000), spawn("node-2", 0)
    try:
        wait_until(
            lambda: (backups_of(near[0]) and backups_of(far[0])) or None,
            120,
            "both backups",
        )
    except ClusterError:
        pass
    time.sleep(15)  # two more scans: a ship that did not change is not backed up again
    for label, (grid, name), node in (
        ("main host", near, "node-1"),
        ("remote host", far, "node-2"),
    ):
        found = backups_of(grid)
        sidecar = json.loads(found[0].with_suffix(".json").read_text()) if found else {}
        bench.check(
            f"both at once: the ship on the {label} has one backup on the main host's disk, taken by {node}",
            len(found) == 1
            and sidecar.get("node") == node
            and sidecar.get("gridId") == grid,
            json.dumps({"files": [str(p.name) for p in found], "sidecar": sidecar})[
                :400
            ],
        )
    took = frames()
    bench.record("frames-backup", took)
    bench.check(
        f"both at once: node-2's longest frame while it backed up was {took.get('maxMs')} ms",
        took.get("maxMs", 1e9) < 250,
    )
    remote_shared = multiregion.ssh(
        config, f"test -e {shared} && echo present || echo absent", check=False
    ).strip()
    bench.check(
        "the remote host has no shared directory",
        remote_shared == "absent",
        remote_shared,
    )
    queue = bench.run_root / "node-2-data" / "GridBackupsUploadQueue"
    left = multiregion.ssh(
        config, f"ls {queue} 2>/dev/null | wc -l", check=False
    ).strip()
    bench.check("node-2's upload queue is empty again", left == "0", left)

    # 3. Listing, finding and restoring from the remote node.
    timings = {}
    frames(reset=True)
    reply, timings["list nobody's grids"] = command("list nobody")
    took_s = timings["list nobody's grids"]
    bench.check(
        f"list: node-2 lists both ships ({took_s} s)",
        f"_{near[0]}" in reply and f"_{far[0]}" in reply,
        reply[:300],
    )
    reply, timings["find among 400 grid folders"] = command(f"find {far[0]}")
    bench.check(
        f"find: node-2 finds its ship among {OWNERS * GRIDS + 2} grid folders ({timings['find among 400 grid folders']} s)",
        f"_{far[0]}" in reply,
        reply[:300],
    )
    reply, timings["list one grid's backups"] = command(f"list nobody {far[0]}")
    bench.check("list: the ship's backup is listed", ".sbc" in reply, reply[:300])
    cluster.node("node-2", f"/trash-test-close?x={SPOT}&y=0&z=0")
    try:
        wait_until(
            lambda: not bench.entity_owner(bench.diag("entities"), far[0]) or None,
            30,
            "the ship gone",
        )
    except ClusterError:
        pass
    reply, timings["restore"] = command(f"restore nobody {far[0]} 1 true true")
    try:
        back = wait_until(
            lambda: [
                m
                for row in _partitions(bench, "node-2")
                for m in row.get("members") or []
                if m.get("name") == far[1]
            ]
            or None,
            60,
            "the ship back",
        )
    except ClusterError:
        back = []
    bench.check(
        f"restore: the ship is back on node-2 from the backup on the main host ({timings['restore']} s)",
        "Restored" in reply and bool(back),
        reply[:300],
    )
    took = frames()
    bench.record("frames-commands", took)
    bench.record("command-reply-seconds", timings)
    bench.check(
        f"commands: node-2's longest frame during list, find and restore was {took.get('maxMs')} ms",
        took.get("maxMs", 1e9) < 250,
    )

    # 4. The link is cut.
    netem.cut(config, True)
    cut_at = time.time()
    try:
        time.sleep(8)  # the storage client notices the silence within 6 s
        # Beside node-2's ship, in the partition it already owns: a partition of its own could not be claimed
        # while the Registry is out of reach, and Grid Backups only backs up grids of owned partitions
        grid = int(
            json.loads(
                multiregion.ssh(
                    config,
                    f"curl -s -m 60 -X POST -H 'Authorization: Bearer {cluster.config.admin_token()}' "
                    f"-d '' 'http://{cluster.node_endpoint('node-2')}/cluster/trash-test-spawn?x={SPOT + 500}&y=0&z=0&static=false&blocks=27'",
                )
            )["grid"]
        )
        queued, deadline = "0", time.time() + 40
        while queued == "0" and time.time() < deadline:
            time.sleep(2)
            queued = multiregion.ssh(
                config, f"ls {queue} 2>/dev/null | wc -l", check=False
            ).strip()
        size = multiregion.ssh(
            config, f"du -sk {queue} 2>/dev/null | cut -f1", check=False
        ).strip()
        bench.check(
            f"cut: the new ship's backup waits in node-2's upload queue on its own disk ({queued} write(s), {size} KiB)",
            queued not in ("", "0"),
            queued,
        )
        bench.check(
            "cut: nothing of it is on the main host yet",
            not [p for p in backups.rglob("*.sbc") if f"_{grid}" in p.parent.name],
        )
        time.sleep(max(0.0, CUT_SECONDS - (time.time() - cut_at)))
    finally:
        netem.cut(config, False)
    healed = time.time()
    try:
        arrived = wait_until(
            lambda: [p for p in backups.rglob("*.sbc") if f"_{grid}" in p.parent.name]
            or None,
            120,
            "the queued backup",
        )
    except ClusterError:
        arrived = []
    bench.check(
        f"after the cut the queued backup arrives on the main host ({round(time.time() - healed, 1)} s after the link returned)",
        len(arrived) == 1,
        str(arrived)[:300],
    )
    # The backup's loss or restore records follow it out of the queue
    left, deadline = "", time.time() + 60
    while left != "0" and time.time() < deadline:
        time.sleep(2)
        left = multiregion.ssh(
            config, f"ls {queue} 2>/dev/null | wc -l", check=False
        ).strip()
    bench.check("after the cut node-2's upload queue is empty", left == "0", left)
    bench.exercised(timings=timings, seeded=seeded)


p2_region_gridbackups.regular_nodes = 2
p2_region_gridbackups.administrators = [1234567890]  # scenarios_core.CLIENT_ID

SCENARIOS_REGION_GRIDBACKUPS = {
    "P2-REGION-GRIDBACKUPS": (
        p2_region_gridbackups,
        "SE-2282: Grid Backups on both hosts through the storage service",
        "3",
    ),
}

if __name__ == "__main__":
    if len(sys.argv) != 4 or sys.argv[1] != "build":
        sys.exit(
            "usage: scenarios_region_gridbackups.py build GRID_BACKUPS_REPO OUT   (MAGNETAR_HOME names the Magnetar to build against)"
        )
    print(
        build(
            Path(sys.argv[2]).resolve(),
            Path(sys.argv[3]).resolve(),
            os.environ["MAGNETAR_HOME"],
        )
    )
