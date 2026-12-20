"""SE-2282: the Hangar plugin on a region node, storing through the storage service across the region link.

``P2-REGION-HANGAR`` needs the rig's two hosts with regions and a hold window (``CLUSTER_MR_REGIONS=1
CLUSTER_MR_HOLD_SECONDS=60``) and Hangar as an extra plugin of the nodes::

    CLUSTER_EXTRA_PLUGINS=node:$(python scenarios_region_hangar.py build HANGAR_REPO OUT) ... rig.py ... P2-REGION-HANGAR

The main host runs the Gateway, the World Authority, node-1 and cluster-storage; the remote host runs the region
relay and node-2. One client joins through the region relay and plays on node-2, so every ``!hangar`` command of
its player runs on the far side of the link.

1. ``!hangar save``: the ship leaves the world, its entry and its blob are on the main host's disk.
2. ``!hangar list`` and ``!hangar load``: the ship is back on node-2, the entry and the blob are gone.
3. Save again and ``!hangar remove``.
4. The link is cut: ``!hangar save`` answers that the storage failed, the ship stays in the world and nothing
   reaches the store. After the cut the same save succeeds.
"""

from __future__ import annotations

import json
import os
import re
import shutil
import subprocess
import sys
import time
from pathlib import Path

PLUGIN_ID = "17C928CE-4645-4E1B-9365-C3C46BFE061D"
HANGAR_CFG = (
    '<?xml version="1.0" encoding="utf-8"?><PluginConfig>'
    "<DefaultLoadMode>OriginalPosition</DefaultLoadMode>"
    "<PlayersMayChooseLoadPlace>false</PlayersMayChooseLoadPlace>"
    "<LoadClearOfGridSpheres>true</LoadClearOfGridSpheres>"
    "<AdminSafeZonesOnly>false</AdminSafeZonesOnly>"
    "<MaxEntriesPerPlayer>20</MaxEntriesPerPlayer>"
    # The probe is bare armor, which nobody owns
    "<RequireMajorityOwnership>false</RequireMajorityOwnership>"
    "<SaveCooldownMinutes>0</SaveCooldownMinutes></PluginConfig>"
)
CUT_SECONDS = 25
SPOT = 700_000.0


def build(repo: Path, out: Path, magnetar: str) -> Path:
    """Hangar as a local plugin folder (DLLs + manifest) for CLUSTER_EXTRA_PLUGINS."""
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
    folder = out / "Hangar"
    folder.mkdir(parents=True, exist_ok=True)
    for dll in (out / ".build").glob("*Hangar*.dll"):
        shutil.copy2(dll, folder / dll.name)
    (folder / "Hangar.xml").write_text(
        '<?xml version="1.0"?>\n<PluginData xmlns:xsd="http://www.w3.org/2001/XMLSchema" '
        'xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xsi:type="GitHubPlugin">'
        f"<Id>{PLUGIN_ID}</Id><FriendlyName>Hangar</FriendlyName>"
        "<RepoId>CometWorks/hangar</RepoId><Commit>local</Commit><Runtimes>CoreCLR</Runtimes></PluginData>\n"
    )
    return folder


def p2_region_hangar(bench) -> None:
    """SE-2282, see the module docstring."""
    import netem
    import remote as multiregion
    from cluster import ClusterError, wait_until
    from rigconfig import load
    from scenarios_core import _handover_url, _partitions

    hold = int(os.environ.get("CLUSTER_MR_HOLD_SECONDS", "0"))
    ready = (
        multiregion.enabled()
        and multiregion.regions()
        and hold >= 2 * CUT_SECONDS
        and "Hangar" in os.environ.get("CLUSTER_EXTRA_PLUGINS", "")
    )
    bench.check(
        "runs on the two-region rig with a hold window and Hangar among CLUSTER_EXTRA_PLUGINS",
        ready,
        json.dumps(
            {"hold": hold, "extra": os.environ.get("CLUSTER_EXTRA_PLUGINS", "")}
        )[:300],
    )
    if not ready:
        return
    config = load()
    cluster = bench.cluster
    shared = cluster.config.root / "shared"
    start = cluster.start

    def start_with_config(nodes=None):
        # After prepare() wiped the run roots and before any node reads its plugin configuration.
        for process in ("wa-1", "node-1"):
            data = bench.run_root / f"{process}-data"
            data.mkdir(parents=True, exist_ok=True)
            (data / "Hangar.cfg").write_text(HANGAR_CFG, encoding="utf-8")
        remote_data = bench.run_root / "node-2-data"
        multiregion.ssh(
            config,
            f"mkdir -p {remote_data} && cat > {remote_data}/Hangar.cfg <<'CFG'\n{HANGAR_CFG}\nCFG",
        )
        return start(nodes)

    cluster.start = start_with_config
    # The shared directory outlasts prepare(): no Hangar entries of an earlier run.
    cluster.kill()
    shutil.rmtree(shared, ignore_errors=True)
    bench.start_cluster()
    bench.quiesce(timeout=120)
    api = bench.start_client(1, gateway=multiregion.region_listen(), render=False)
    bench.check(
        "the client spawned (joined through the region relay)",
        bool(bench.wait_spawned(1)),
    )

    def place(entity):
        rows = bench.entity_owner(bench.diag("entities"), entity)
        return rows[0] if len(rows) == 1 else None

    def character_place():
        entity = bench._server_character(1)
        return place(entity) if entity else None

    cluster.post("/automatic/pause")
    where = wait_until(character_place, 120, "the character's owner")
    if where[0] != "node-2":
        cluster.post(
            _handover_url(bench, where[1], source=where[0], target="node-2", client=1),
            timeout=300,
        )
        wait_until(
            lambda: (character_place() or ("",))[0] == "node-2" or None,
            300,
            "the character on node-2",
        )
    bench.quiesce(timeout=120)
    bench.check(
        "the player plays on node-2, on the remote host",
        (character_place() or ("",))[0] == "node-2",
        str(character_place()),
    )

    def hud() -> set:
        return {
            (m.get("sender"), m.get("text"), m.get("timestamp"))
            for m in api.get_chat_messages().get("hud") or []
        }

    def hangar(args: str, timeout: float = 60) -> tuple[str, float]:
        """The plugin's reply to a command and how long it took to arrive at the client."""
        before, sent = hud(), time.monotonic()
        api.send_chat(f"!hangar {args}")
        while time.monotonic() - sent < timeout:
            found = [
                t for _, t, _ in hud() - before if t and not t.startswith("!hangar")
            ]
            if found:
                return "\n".join(found), round(time.monotonic() - sent, 2)
            time.sleep(0.1)
        raise ClusterError(f"no reply to !hangar {args}")

    def records() -> list[str]:
        return [
            path.read_text(errors="replace")
            for path in shared.glob(f"plugins/{PLUGIN_ID}*/Players/*.xml")
        ]

    def blobs() -> list[Path]:
        return sorted(shared.glob(f"plugins/{PLUGIN_ID}*/GridBlobs/*/*.sbc"))

    def stored(name: str) -> int:
        return sum(
            len(re.findall(rf"<GridName>{re.escape(name)}</GridName>", text))
            for text in records()
        )

    def spawn(offset: float) -> tuple[int, str]:
        probe = cluster.node(
            "node-2",
            f"/trash-test-spawn?x={SPOT + offset}&y=0&z=0&static=false&blocks=27",
            "POST",
        )
        grid = int(probe["grid"])
        wait_until(
            lambda: (place(grid) or ("",))[0] == "node-2" or None,
            120,
            "the ship on node-2",
        )
        return grid, probe["name"]

    def gone(grid: int) -> bool:
        try:
            wait_until(
                lambda: not bench.entity_owner(bench.diag("entities"), grid) or None,
                30,
                "the ship out of the world",
            )
            return True
        except ClusterError:
            return False

    timings = {}
    # 1. Save.
    grid, name = spawn(0)
    reply, timings["save"] = hangar(f"save {grid}")
    bench.check(
        f"save: Hangar on node-2 stored the ship and took it out of the world ({timings['save']} s to the reply)",
        "Saved" in reply and gone(grid),
        reply,
    )
    bench.check(
        "save: the entry and the blob are on the main host's disk",
        stored(name) == 1 and len(blobs()) == 1,
        json.dumps({"entries": stored(name), "blobs": [str(b) for b in blobs()]})[:400],
    )
    remote_shared = multiregion.ssh(
        config, f"test -e {shared} && echo present || echo absent", check=False
    ).strip()
    bench.check(
        "save: the remote host has no shared directory",
        remote_shared == "absent",
        remote_shared,
    )
    # 2. List and load.
    reply, timings["list"] = hangar("list")
    bench.check(
        f"list: the entry is listed ({timings['list']} s)", name in reply, reply
    )
    reply, timings["load"] = hangar(
        "load 1"
    )  # by number: a name with a space is cut at the space
    try:
        back = wait_until(
            lambda: [
                m
                for row in _partitions(bench, "node-2")
                for m in row.get("members") or []
                if m.get("name") == name
            ]
            or None,
            60,
            "the ship back",
        )
    except ClusterError:
        back = []
    bench.check(
        f"load: the ship is back in the world ({timings['load']} s to the reply)",
        "Loaded" in reply and bool(back),
        reply,
    )
    try:
        wait_until(
            lambda: (stored(name) == 0 and not blobs()) or None,
            30,
            "the entry and the blob gone",
        )
    except ClusterError:
        pass
    bench.check(
        "load: the entry and the blob are gone from the store",
        stored(name) == 0 and not blobs(),
        json.dumps({"entries": stored(name), "blobs": len(blobs())}),
    )
    # 3. Save another ship and remove it.
    grid, name = spawn(2000)
    reply, timings["save 2"] = hangar(f"save {grid}")
    bench.check(
        "a second save succeeds",
        "Saved" in reply and gone(grid) and stored(name) == 1,
        reply,
    )
    reply, timings["remove"] = hangar("remove 1")
    try:
        wait_until(
            lambda: (stored(name) == 0 and not blobs()) or None,
            30,
            "the entry and the blob gone",
        )
    except ClusterError:
        pass
    bench.check(
        f"remove: the entry and the blob are gone ({timings['remove']} s)",
        stored(name) == 0 and not blobs(),
        reply,
    )
    bench.record("hangar-reply-seconds", timings)
    # 4. The link is cut.
    grid, name = spawn(4000)
    netem.cut(config, True)
    cut_at = time.time()
    try:
        time.sleep(8)  # the storage client notices the silence within 6 s
        reply, failed_after = hangar(f"save {grid}", timeout=40)
        bench.check(
            f"cut: the save answers that the storage failed ({failed_after} s)",
            "storage failed" in reply,
            reply,
        )
        bench.check(
            "cut: nothing reached the store",
            stored(name) == 0 and not blobs(),
            json.dumps({"entries": stored(name), "blobs": len(blobs())}),
        )
        time.sleep(max(0.0, CUT_SECONDS - (time.time() - cut_at)))
    finally:
        netem.cut(config, False)
    # The main host cannot ask node-2 during the cut (its control port is cut too), so the world is checked after it.
    try:
        kept = wait_until(
            lambda: (place(grid) or ("",))[0] == "node-2" or None,
            60,
            "the ship on node-2 after the cut",
        )
    except ClusterError:
        kept = False
    bench.check(
        "cut: the ship stayed in the world on node-2", bool(kept), str(place(grid))
    )
    healed, reply = time.time(), ""
    while time.time() - healed < 90 and "Saved" not in reply:
        time.sleep(3)
        reply, _ = hangar(f"save {grid}", timeout=40)
    bench.check(
        f"after the cut the same save succeeds ({round(time.time() - healed, 1)} s after the link returned)",
        "Saved" in reply and gone(grid) and stored(name) == 1 and len(blobs()) == 1,
        reply,
    )
    bench.exercised(timings=timings)


p2_region_hangar.regular_nodes = 2

SCENARIOS_REGION_HANGAR = {
    "P2-REGION-HANGAR": (
        p2_region_hangar,
        "SE-2282: Hangar on a region node stores through the storage service",
        "3",
    ),
}

if __name__ == "__main__":
    if len(sys.argv) != 4 or sys.argv[1] != "build":
        sys.exit(
            "usage: scenarios_region_hangar.py build HANGAR_REPO OUT   (MAGNETAR_HOME names the Magnetar to build against)"
        )
    print(
        build(
            Path(sys.argv[2]).resolve(),
            Path(sys.argv[3]).resolve(),
            os.environ["MAGNETAR_HOME"],
        )
    )
