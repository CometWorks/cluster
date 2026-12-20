"""SE-2039: a grid stored in the Hangar must not come back in the world.

    python Test/hangar_dupe_scenario.py HANGAR_REPO     (with Test/'s virtualenv python, its host.env done)

HANGAR_REPO is a CometWorks/hangar checkout, built here against MAGNETAR_HOME and loaded on the nodes as a
local plugin. WA + 2 regular nodes (node-2 starts late), one headless client, the package's example world. The
offline timers are seconds (``offline.minOnlineSeconds``, ``offline.graceSeconds``).

Reported on the live cluster, 2026-11-28: "All of my grids that I hangar reappear when you leave and the
partition is absorbed, and then remade after a brief time". ``!hangar save`` closes the grid the way any
plugin, the trash or a grinder does. A partition that loses its last member this way was never saved again:
its row stayed with the node, and its newest catalogued save still held the grid. When the node drained
(a rotation, a scale-in, an update) it released the row, the next node recovered it from that save, and the
grid was in the world and in the Hangar.

P2-HANGAR-DUPE, one ship per case, each at its own spot:
  remote    the ship is alone in its partition and the player stores it by name from elsewhere on the node
  seated    the player sits in the ship and stores it; the close puts the body out
  beside    the player stands by the ship, in its partition, and stores it; the partition keeps the body
  dies      as beside, then the player dies before the partition's next save (SE-2458): a dead body is not
            saved, so the partition loses its last member while its newest save still holds the ship
then
  leave     the client disconnects; each partition's row and saves are recorded while it settles
  absorbed  node-2 starts and node-1 is closed: it drains and releases what it holds
  remade    the client joins again and every offline row is woken; each ship is counted in the world
            (every node's partitions, every offline row) and in the Hangar: 0 and 1, never 1 and 1
"""

from __future__ import annotations

import json
import os
import re
import shutil
import subprocess
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

REPO = Path(sys.argv[1]).resolve()
TEST_DIR = Path(__file__).resolve().parent
sys.path[:0] = [str(TEST_DIR), str(TEST_DIR.parent / "Cli")]

import bench as bench_module  # noqa: E402  (loads host.env, sets MAGNETAR_HOME)
from cluster import ClusterError, wait_until  # noqa: E402
from scenarios_core import CLIENT_ID, _lines, _partitions  # noqa: E402
from scenarios_recovery import _epoch, _wait_exit  # noqa: E402

_TEST_ROOT = bench_module.HOST.test_root
ROOT = _TEST_ROOT.with_name(_TEST_ROOT.name + "-hangar-dupe")
PLUGINS = ROOT / "plugins"
PLUGIN_ID = "17C928CE-4645-4E1B-9365-C3C46BFE061D"
SOURCE, TARGET = "node-1", "node-2"
NODES = [SOURCE, TARGET]
FAR = 600_000.0
SPOT_GAP = 40_000.0
# dies leaves the player dead: it goes last
CASES = [
    c
    for c in os.environ.get("SE2039_CASES", "remote,seated,beside,dies").split(",")
    if c
]
# How long the partitions are watched after the player left
SETTLE = int(os.environ.get("SE2039_SETTLE", "30"))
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


def build() -> Path:
    """Hangar as a local plugin (DLLs + manifest) for CLUSTER_EXTRA_PLUGINS"""
    out = PLUGINS / ".build"
    subprocess.run(
        ["nice", "dotnet", "build", str(REPO / "ServerPlugin/ServerPlugin.csproj"), "-c", "Release",
         "--nologo", "-v", "q", f"-p:Magnetar={os.environ['MAGNETAR_HOME']}", "-o", str(out)],
        check=True,
    )  # fmt: skip
    folder = PLUGINS / "Hangar"
    folder.mkdir(parents=True, exist_ok=True)
    for dll in out.glob("*Hangar*.dll"):
        shutil.copy2(dll, folder / dll.name)
    (folder / "Hangar.xml").write_text(
        '<?xml version="1.0"?>\n<PluginData xmlns:xsd="http://www.w3.org/2001/XMLSchema" '
        'xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xsi:type="GitHubPlugin">'
        f"<Id>{PLUGIN_ID}</Id><FriendlyName>Hangar</FriendlyName>"
        "<RepoId>CometWorks/hangar</RepoId><Commit>local</Commit><Runtimes>CoreCLR</Runtimes></PluginData>\n",
        encoding="utf-8",
    )
    return folder


def _try(call, default=None):
    try:
        return call()
    except (
        Exception
    ):  # noqa: BLE001 -- a process that is not up or a client that is gone is an answer
        return default


def run(bench) -> None:
    cluster = bench.cluster
    cluster.kill()
    cluster.prepare(wipe=True)
    for process in ("wa-1", *NODES):
        data = bench.run_root / f"{process}-data"
        data.mkdir(parents=True, exist_ok=True)
        (data / "Hangar.cfg").write_text(HANGAR_CFG, encoding="utf-8")
    # The shared storage outlasts prepare(): no Hangar entries of an earlier run
    shutil.rmtree(cluster.config.root / "shared", ignore_errors=True)
    # One regular node until the drain: nothing balances a partition away meanwhile
    cluster.start(["wa-1", SOURCE])
    cluster.wait_ready(nodes=["wa-1", SOURCE])
    # Nothing goes offline while the ships are set up
    bench.record("config-setup", cluster.handover_config({"offline.enabled": "false"}))

    def join():
        api = bench.start_client(CLIENT_ID)
        bench.wait_spawned(CLIENT_ID)
        return api

    def members() -> dict[int, tuple[str, int, str]]:
        """entity id -> (node, partition, name) of every member a node reports"""
        return {int(m["id"]): (node, int(row["id"]), m.get("name") or "")
                for node in NODES for row in _try(lambda: _partitions(bench, node), [])
                for m in row.get("members") or []}  # fmt: skip

    def rows() -> dict[int, dict]:
        return {
            int(row["Partition"]): row for row in cluster.get("/registry/partitions")
        }

    def saves(partition: int) -> list[dict]:
        found = cluster.get(f"/registry/saves?partition={partition}") or []
        return sorted(
            found,
            key=lambda row: (row["SaveId"]["Generation"], row["SaveId"]["Sequence"]),
        )

    def offline() -> dict[int, list[int]]:
        return {int(row["Partition"]): [int(x) for x in row.get("Members") or []]
                for row in cluster.get("/registry/partitions/offline").get("Partitions", [])}  # fmt: skip

    def hud(api) -> set:
        return {
            (m.get("sender"), m.get("text"), m.get("timestamp"))
            for m in api.get_chat_messages().get("hud") or []
        }

    def hangar(api, args: str) -> str:
        before = hud(api)
        api.send_chat(f"!hangar {args}")
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            found = [
                t for _, t, _ in hud(api) - before if t and not t.startswith("!hangar")
            ]
            if found:
                return "\n".join(found)
            time.sleep(0.5)
        raise ClusterError(f"No reply to !hangar {args}")

    def stored(name: str) -> int:
        """Entries of the player's Hangar that hold the grid"""
        count = 0
        for path in (cluster.config.root / "shared" / "plugins").glob(
            f"{PLUGIN_ID}*/Players/{CLIENT_ID}.xml"
        ):
            count += len(
                re.findall(
                    rf"<GridName>{re.escape(name)}</GridName>",
                    path.read_text(errors="replace"),
                )
            )
        return count

    def in_world(grid: int, name: str) -> dict:
        """Where the grid is: online by id or by name, and in which offline rows"""
        online = {str(k): v for k, v in members().items() if k == grid or v[2] == name}
        asleep = sorted(p for p, ids in offline().items() if grid in ids)
        return {"online": online, "offline": asleep}

    def state(partition: int) -> dict:
        row = _try(lambda: rows().get(partition))
        kept = _try(lambda: saves(partition), [])
        newest = kept[-1] if kept else None
        return {
            "members": sorted(k for k, v in members().items() if v[1] == partition),
            "row": row
            and {
                k: row.get(k)
                for k in ("Node", "Generation", "Offline", "Retired")
                if k in row
            },
            "saves": len(kept),
            "newest": newest
            and {
                **newest["SaveId"],
                "Kind": newest.get("Kind"),
                "Entities": newest.get("Entities"),
            },
            "offline": _try(lambda: offline().get(partition)),
        }

    def watch(label: str, partitions: list[int], seconds: float) -> None:
        """Each partition's state whenever it changes, for a while"""
        seen: dict[int, list[dict]] = {p: [] for p in partitions}
        end = time.monotonic() + seconds
        while True:
            for partition in partitions:
                now = state(partition)
                if not seen[partition] or seen[partition][-1]["state"] != now:
                    seen[partition].append({"at": round(time.time(), 1), "state": now})
                    print(f"  {label} {partition}: {json.dumps(now)}", flush=True)
            if time.monotonic() > end:
                break
            time.sleep(1)
        bench.record(f"{label}-watch", {str(k): v for k, v in seen.items()})

    api = join()
    character = wait_until(
        lambda: bench._server_character(CLIENT_ID),
        60,
        "the client's character on the node",
    )
    ships: dict[str, dict] = {}
    for index, case in enumerate(CASES):
        spot = (FAR + index * SPOT_GAP, 0.0, 0.0)
        if case != "remote":
            api.character_teleport(*spot)
        if case == "seated":
            # A ship with seats, and the player in one of them when the store closes it
            probe = cluster.node(
                SOURCE, f"/rich-test-spawn?kind=lounge&x={spot[0] + 30}&y=0&z=0", "POST"
            )["grids"][0]
            cluster.node(
                SOURCE,
                f"/rich-test-act?grid={probe['grid']}&action=seat&target={character}",
                "POST",
            )
        else:
            probe = cluster.node(
                SOURCE,
                f"/trash-test-spawn?x={spot[0] + 30}&y=0&z=0&static=false&blocks=27",
                "POST",
            )
        grid, name = int(probe["grid"]), probe["name"]

        def home():
            """The ship's partition once it holds what the case needs: the ship, and the body or nothing else"""
            now = members()
            partition = now.get(grid, (None, None))[1]
            others = {k for k, v in now.items() if v[1] == partition} - {grid}
            fits = {"remote": not others, "beside": others == {character}, "dies": others == {character},
                    "seated": others <= {character}}[case]  # fmt: skip
            return (partition, sorted(others)) if partition and fits else None

        try:
            partition, others = wait_until(home, 120, "the ship's partition")
        except ClusterError:
            partition, others = None, []
        if not bench.check(
            f"{case} setup: the ship is in a partition {'of its own' if case == 'remote' else 'with the player'}",
            partition,
            json.dumps({str(k): v for k, v in members().items()})[:600],
        ):
            raise ClusterError("the ship's partition is not as the case needs it")
        want = [grid, *others]

        def captured():
            _try(
                lambda: cluster.node(
                    SOURCE, f"/save-capture?partition={partition}", "POST"
                )
            )
            kept = saves(partition)
            return kept and (kept[-1].get("Entities") or 0) >= len(want)

        try:
            wait_until(captured, 90, "a save of the ship")
            saved = True
        except ClusterError:
            saved = False
        if not bench.check(f"{case} setup: the partition has a catalogued save holding the ship", saved,
                           json.dumps(state(partition))):  # fmt: skip
            raise ClusterError("no save of the ship")

        # -- store ---------------------------------------------------------------------------------
        reply = hangar(
            api, f"save {grid}"
        )  # by id: the SDK keeps only the first word of a name
        if case == "dies":
            # At once, before the partition's next save: its newest save must still hold the ship when the body
            # leaves the census, or the case shows nothing
            newest = (saves(partition) or [{}])[-1]
            killed = cluster.node(
                SOURCE, f"/respawn-test-kill?userId={CLIENT_ID}", "POST"
            )
            bench.check("dies store: the player died while the newest save still held the ship",
                        killed.get("killed") and (newest.get("Entities") or 0) >= len(want),
                        json.dumps({"killed": killed, "newest": newest})[:400])  # fmt: skip
        try:
            wait_until(lambda: grid not in members(), 30, "the ship out of the world")
            gone = True
        except ClusterError:
            gone = False
        bench.check(
            f"{case} store: the Hangar took the ship out of the world",
            "Saved" in reply and gone,
            reply,
        )
        bench.check(
            f"{case} store: the player's Hangar holds it once",
            stored(name) == 1,
            str(stored(name)),
        )
        ships[case] = {
            "grid": grid,
            "name": name,
            "partition": partition,
            "with": others,
            "reply": reply,
        }
    bench.record("ships", ships)
    partitions = [ship["partition"] for ship in ships.values()]
    watch("stored", partitions, 10)

    # -- leave -------------------------------------------------------------------------------------
    bench.kill_client(CLIENT_ID)
    bench.record("config-offline", cluster.handover_config(
        {"offline.enabled": "true", "offline.minOnlineSeconds": "0", "offline.graceSeconds": "0"}))  # fmt: skip
    watch("left", partitions, SETTLE)

    # -- absorbed ----------------------------------------------------------------------------------
    cluster.start_node(TARGET)
    cluster.wait_ready(nodes=[TARGET])
    bench.record("close", cluster.post(
        f"/registry/nodes/close?node={SOURCE}&epoch={_epoch(bench, SOURCE)}&forceAfterSeconds=0"))  # fmt: skip
    _wait_exit(bench, SOURCE)
    watch("absorbed", partitions, SETTLE)

    # -- remade ------------------------------------------------------------------------------------
    api = join()
    for asleep in offline():
        bench.record(f"wake-{asleep}", _try(lambda: cluster.post(
            f"/registry/partitions/offline/load?partition={asleep}&node={TARGET}&reason=se2039"), "refused"))  # fmt: skip

    def anything_back():
        found = {
            case: in_world(ship["grid"], ship["name"]) for case, ship in ships.items()
        }
        return (
            found if any(w["online"] or w["offline"] for w in found.values()) else None
        )

    try:
        wait_until(anything_back, SETTLE, "a stored ship back in the world")
    except ClusterError:
        pass
    watch("remade", partitions, 5)
    dupes = 0
    for case, ship in ships.items():
        world = in_world(ship["grid"], ship["name"])
        count = len(world["online"]) + len(world["offline"])
        dupes += count
        logs = [
            line
            for node in NODES
            for line in _lines(bench, node, rf"\b{ship['partition']}\b")
        ]
        bench.record(
            f"{case} result",
            {"world": world, "hangar": stored(ship["name"]), "log": logs[-80:]},
        )
        print(f"  {case}: world={count} hangar={stored(ship['name'])}", flush=True)
        bench.check(f"{case} remade: the stored ship is in the Hangar only (world {count}, Hangar {stored(ship['name'])})",
                    count == 0 and stored(ship["name"]) == 1, json.dumps(world)[:400])  # fmt: skip
    bench.exercised(cases=CASES, dupes=dupes)


run.regular_nodes = 2


def main() -> int:
    ROOT.mkdir(parents=True, exist_ok=True)
    os.environ["CLUSTER_EXTRA_PLUGINS"] = f"node:{build()}"
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-hangar-dupe")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run,
        "P2-HANGAR-DUPE",
        "SE-2039: a grid stored in the Hangar does not come back in the world",
        "3",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    for item in outcome.checks:
        print(
            ("PASSED: " if item.passed else "FAILED: ")
            + item.label
            + (f" - {item.detail}" if item.detail and not item.passed else "")
        )
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
