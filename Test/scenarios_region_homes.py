"""SE-2282: Essentials homes on two hosts, kept in the storage service.

``P2-REGION-HOMES`` needs the rig's two hosts with regions (``CLUSTER_MR_REGIONS=1``) and Essentials as an extra
plugin of the nodes::

    CLUSTER_EXTRA_PLUGINS=node:$(python scenarios_region_homes.py build ESSENTIALS_REPO OUT) ... rig.py ... P2-REGION-HOMES

The main host runs the Gateway, the World Authority, node-1 and cluster-storage; the remote host runs the region
relay and node-2. One client joins through the region relay.

1. On node-1, the main host: ``!ess home add base``. The record is on the main host's disk.
2. The player is handed to node-2, the remote host: ``!ess home list`` shows the home and ``!ess home goto``
   teleports to it.
3. Still on node-2: a second home is added and the first deleted; the record on the main host follows.
"""

from __future__ import annotations

import json
import os
import shutil
import subprocess
import sys
import time
from pathlib import Path

PLUGIN_ID = "DF09925B-6D53-41F2-899C-CA6214B5DD6F"
ESSENTIALS_CFG = '<?xml version="1.0" encoding="utf-8"?><PluginConfig><HomesEnabled>true</HomesEnabled></PluginConfig>'


def build(repo: Path, out: Path, magnetar: str) -> Path:
    """Essentials as a local plugin folder (DLLs + manifest) for CLUSTER_EXTRA_PLUGINS."""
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
    folder = out / "Essentials"
    folder.mkdir(parents=True, exist_ok=True)
    for dll in (out / ".build").glob("*Essentials*.dll"):
        shutil.copy2(dll, folder / dll.name)
    (folder / "Essentials.xml").write_text(
        '<?xml version="1.0"?>\n<PluginData xmlns:xsd="http://www.w3.org/2001/XMLSchema" '
        'xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xsi:type="GitHubPlugin">'
        f"<Id>{PLUGIN_ID}</Id><FriendlyName>Essentials</FriendlyName>"
        "<RepoId>CometWorks/essentials</RepoId><Commit>local</Commit><Runtimes>CoreCLR</Runtimes></PluginData>\n"
    )
    return folder


def p2_region_homes(bench) -> None:
    """SE-2282, see the module docstring."""
    import remote as multiregion
    from cluster import ClusterError, wait_until
    from rigconfig import load
    from scenarios_core import _handover_url

    ready = (
        multiregion.enabled()
        and multiregion.regions()
        and "Essentials" in os.environ.get("CLUSTER_EXTRA_PLUGINS", "")
    )
    bench.check(
        "runs on the two-region rig with Essentials among CLUSTER_EXTRA_PLUGINS",
        bool(ready),
        json.dumps({"extra": os.environ.get("CLUSTER_EXTRA_PLUGINS", "")})[:300],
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
            (data / "Essentials.cfg").write_text(ESSENTIALS_CFG, encoding="utf-8")
        remote_data = bench.run_root / "node-2-data"
        multiregion.ssh(
            config,
            f"mkdir -p {remote_data} && cat > {remote_data}/Essentials.cfg <<'CFG'\n{ESSENTIALS_CFG}\nCFG",
        )
        return start(nodes)

    cluster.start = start_with_config
    # The shared directory outlasts prepare(): no homes of an earlier run.
    cluster.kill()
    shutil.rmtree(shared, ignore_errors=True)
    bench.start_cluster()
    bench.quiesce(timeout=120)
    api = bench.start_client(1, gateway=multiregion.region_listen(), render=False)
    bench.check(
        "the client spawned (joined through the region relay)",
        bool(bench.wait_spawned(1)),
    )

    def character_place():
        entity = bench._server_character(1)
        rows = bench.entity_owner(bench.diag("entities"), entity) if entity else []
        return rows[0] if len(rows) == 1 else None

    def move_to(node: str) -> bool:
        where = wait_until(character_place, 120, "the character's owner")
        if where[0] != node:
            cluster.post(
                _handover_url(bench, where[1], source=where[0], target=node, client=1),
                timeout=300,
            )
            wait_until(
                lambda: (character_place() or ("",))[0] == node or None,
                300,
                f"the character on {node}",
            )
        bench.quiesce(timeout=120)
        return (character_place() or ("",))[0] == node

    def hud() -> set:
        return {
            (m.get("sender"), m.get("text"), m.get("timestamp"))
            for m in api.get_chat_messages().get("hud") or []
        }

    def ess(args: str, timeout: float = 60) -> tuple[str, float]:
        """The plugin's reply to a command and how long it took to arrive at the client."""
        before, sent = hud(), time.monotonic()
        api.send_chat(f"!ess {args}")
        while time.monotonic() - sent < timeout:
            found = [t for _, t, _ in hud() - before if t and not t.startswith("!ess")]
            if found:
                return "\n".join(found), round(time.monotonic() - sent, 2)
            time.sleep(0.1)
        raise ClusterError(f"no reply to !ess {args}")

    def record() -> str:
        return "\n".join(
            path.read_text(errors="replace")
            for path in shared.glob(f"plugins/{PLUGIN_ID}*/homes/*.xml")
        )

    def recorded(*names: str) -> bool:
        """Whether the record on the main host has exactly these homes, once the write arrived"""

        def exact():
            text = record()
            return all(f'Name="{name}"' in text for name in names) and not any(
                f'Name="{other}"' in text for other in {"base", "far"} - set(names)
            )

        try:
            wait_until(lambda: exact() or None, 30, "the record")
            return True
        except ClusterError:
            return False

    cluster.post("/automatic/pause")
    timings = {}
    # 1. A home set on the main host.
    bench.check(
        "the player plays on node-1, on the main host",
        move_to("node-1"),
        str(character_place()),
    )
    reply, timings["add"] = ess("home add base")
    bench.check(
        f"add on node-1: the home is added ({timings['add']} s to the reply)",
        reply == "Home successfully added.",
        reply,
    )
    bench.check(
        "add: the record is on the main host's disk", recorded("base"), record()[:400]
    )
    # 2. Listed and used from the remote host.
    bench.check(
        "the player plays on node-2, on the remote host",
        move_to("node-2"),
        str(character_place()),
    )
    remote_shared = multiregion.ssh(
        config, f"test -e {shared} && echo present || echo absent", check=False
    ).strip()
    bench.check(
        "the remote host has no shared directory",
        remote_shared == "absent",
        remote_shared,
    )
    reply, timings["list"] = ess("home list")
    bench.check(
        f"list on node-2: the home of node-1 is listed ({timings['list']} s)",
        reply == "List of homes: base",
        reply,
    )
    reply, timings["goto"] = ess("home goto base")
    bench.check(
        f"goto on node-2: the player is teleported to it ({timings['goto']} s)",
        reply == "Teleported to 'base'.",
        reply,
    )
    # 3. Changed from the remote host.
    reply, timings["add 2"] = ess("home add far")
    bench.check(
        "add on node-2: a second home is added",
        reply == "Home successfully added." and recorded("base", "far"),
        reply + " " + record()[:300],
    )
    reply, timings["del"] = ess("home del base")
    bench.check(
        "del on node-2: the first home is removed from the record",
        reply == "Home successfully removed." and recorded("far"),
        reply + " " + record()[:300],
    )
    reply, _ = ess("home list")
    bench.check(
        "list on node-2: only the second home is left",
        reply == "List of homes: far",
        reply,
    )
    bench.record("homes-reply-seconds", timings)
    bench.exercised(timings=timings)


p2_region_homes.regular_nodes = 2

SCENARIOS_REGION_HOMES = {
    "P2-REGION-HOMES": (
        p2_region_homes,
        "SE-2282: Essentials homes on two hosts through the storage service",
        "3",
    ),
}

if __name__ == "__main__":
    if len(sys.argv) != 4 or sys.argv[1] != "build":
        sys.exit(
            "usage: scenarios_region_homes.py build ESSENTIALS_REPO OUT   (MAGNETAR_HOME names the Magnetar to build against)"
        )
    print(
        build(
            Path(sys.argv[2]).resolve(),
            Path(sys.argv[3]).resolve(),
            os.environ["MAGNETAR_HOME"],
        )
    )
