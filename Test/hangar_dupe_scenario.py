"""SE-2039: a grid stored in the Hangar must not come back in the world.

    python Test/hangar_dupe_scenario.py HANGAR_REPO     (with Test/'s virtualenv python, its host.env done)

HANGAR_REPO is a CometWorks/hangar checkout, built here against MAGNETAR_HOME and loaded on the nodes as a
local plugin. WA + 2 regular nodes (node-2 starts late), one headless client, the package's example world. The
idle timer is five seconds once the client leaves.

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
from scenarios_core import (
    CLIENT_ID,
    _lines,
    _partitions,
    _character_rows,
    _owners,
    _offline_grids,
)  # noqa: E402
from scenarios_saves import capture_units, unit_stamp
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
CASES = [c for c in os.environ.get("SE2039_CASES", "remote,seated,beside,dies").split(",") if c]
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
    except Exception:  # noqa: BLE001 -- a process that is not up or a client that is gone is an answer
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
    cluster.wait_ready(nodes=["wa-1", SOURCE], serving=True)
    # Nothing goes offline while the ships are set up
    bench.record("config-setup", cluster.handover_config({"unit.idleSeconds": "3600"}))

    def join():
        api = bench.start_client(CLIENT_ID)
        bench.wait_spawned(CLIENT_ID)
        return api

    def members() -> dict[int, tuple[str, int, str]]:
        """entity id -> (node, partition, name) of every member a node reports"""
        return {int(m["id"]): (node, int(row["id"]), m.get("name") or "")
                for node in NODES for row in _try(lambda: _partitions(bench, node), [])
                for m in row.get("members") or []}  # fmt: skip

    def offline():
        return _offline_grids(bench)

    def hud(api) -> set:
        return {(m.get("sender"), m.get("text"), m.get("timestamp")) for m in api.get_chat_messages().get("hud") or []}

    def hangar(api, args: str) -> str:
        before = hud(api)
        api.send_chat(f"!hangar {args}")
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            found = [t for _, t, _ in hud(api) - before if t and not t.startswith("!hangar")]
            if found:
                return "\n".join(found)
            time.sleep(0.5)
        raise ClusterError(f"No reply to !hangar {args}")

    def stored(name: str) -> int:
        """Entries of the player's Hangar that hold the grid"""
        count = 0
        for path in (cluster.config.root / "shared" / "plugins").glob(f"{PLUGIN_ID}*/Players/{CLIENT_ID}.xml"):
            count += len(re.findall(rf"<GridName>{re.escape(name)}</GridName>", path.read_text(errors="replace")))
        return count

    def in_world(grid: int, name: str) -> dict:
        """Where the grid is: online by id or by name, and in which offline rows"""
        online = {str(k): v for k, v in members().items() if k == grid or v[2] == name}
        asleep = sorted(p for p, ids in offline().items() if grid in ids)
        return {"online": online, "offline": asleep}

    def state(partition: int) -> dict:
        return {
            "members": sorted(k for k, v in members().items() if v[1] == partition),
            "row": next((r for r in _owners(bench) if r["Unit"] == partition), None),
            "stamp": unit_stamp(bench, partition),
            "offline": offline().get(partition),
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
    character = wait_until(lambda: bench._server_character(CLIENT_ID), 60, "the client's character on the node")
    ships: dict[str, dict] = {}
    for index, case in enumerate(CASES):
        spot = (FAR + index * SPOT_GAP, 0.0, 0.0)
        if case == "seated":
            api.character_teleport(*spot)
        if case == "seated":
            # A ship with seats, and the player in one of them when the store closes it
            probe = cluster.node(SOURCE, f"/rich-test-spawn?kind=lounge&x={spot[0] + 30}&y=0&z=0", "POST")["grids"][0]
            cluster.node(SOURCE, f"/rich-test-act?grid={probe['grid']}&action=seat&target={character}", "POST")
        else:
            probe = cluster.node(SOURCE, f"/trash-test-spawn?x={spot[0] + 30}&y=0&z=0&static=false&blocks=27", "POST")
        grid, name = int(probe["grid"]), probe["name"]

        if case in ("beside", "dies"):
            cluster.node(
                SOURCE,
                f"/test-position?entity={character}&relativeTo={grid}&x=-3",
                "POST",
            )
        def home():
            unit = members().get(grid, (None, None))[1]
            body = _character_rows(bench).get(CLIENT_ID, {})
            if (
                unit
                and body.get("Character") == character
                and (body.get("Carrier") == unit) == (case != "remote")
            ):
                return unit
        partition = wait_until(
            home, 90, "the ship with its rider, or alone for remote storage"
        )
        capture_units(bench, SOURCE, [partition])
        stamp = unit_stamp(bench, partition)
        bench.check(
            f"{case}: the unit has a fresh save holding the ship", stamp > 0, str(stamp)
        )

        # -- store ---------------------------------------------------------------------------------
        reply = hangar(api, f"save {grid}")  # by id: the SDK keeps only the first word of a name
        if case == "dies":
            killed = cluster.node(SOURCE, f"/respawn-test-kill?userId={CLIENT_ID}", "POST")
            newest = unit_stamp(bench, partition)
            bench.check(
                "dies store: the player died before any new save of the stored ship",
                killed.get("killed") and newest in (0, stamp),
                str({"killed": killed, "before": stamp, "after": newest}),
            )
        try:
            wait_until(lambda: grid not in members(), 30, "the ship out of the world")
            gone = True
        except ClusterError:
            gone = False
        bench.check(f"{case} store: the Hangar took the ship out of the world", "Saved" in reply and gone, reply)
        bench.check(f"{case} store: the player's Hangar holds it once", stored(name) == 1, str(stored(name)))
        ships[case] = {
            "grid": grid,
            "name": name,
            "partition": partition,
            "rider": case != "remote",
            "reply": reply,
        }
    bench.record("ships", ships)
    partitions = [ship["partition"] for ship in ships.values()]
    watch("stored", partitions, 10)

    # -- leave -------------------------------------------------------------------------------------
    bench.kill_client(CLIENT_ID)
    bench.record("config-offline", cluster.handover_config(
        {"unit.idleSeconds":"5"}))  # fmt: skip
    watch("left", partitions, SETTLE)

    # -- absorbed ----------------------------------------------------------------------------------
    cluster.start_node(TARGET)
    cluster.wait_ready(nodes=[TARGET], serving=True)
    bench.record("close", cluster.post(
        f"/registry/nodes/close?node={SOURCE}&epoch={_epoch(bench, SOURCE)}&forceAfterSeconds=0"))  # fmt: skip
    _wait_exit(bench, SOURCE)
    watch("absorbed", partitions, SETTLE)

    # -- remade ------------------------------------------------------------------------------------
    api = join()
    for asleep in offline():
        bench.record(f"wake-{asleep}", _try(lambda: cluster.post(
            f"/registry/units/load?unit={asleep}&node={TARGET}"), "refused"))  # fmt: skip

    def anything_back():
        found = {case: in_world(ship["grid"], ship["name"]) for case, ship in ships.items()}
        return found if any(w["online"] or w["offline"] for w in found.values()) else None

    try:
        wait_until(anything_back, SETTLE, "a stored ship back in the world")
    except ClusterError:
        pass
    watch("remade", partitions, 5)
    dupes = 0
    for case, ship in ships.items():
        world = in_world(ship["grid"], ship["name"])
        bench.check(
            f"{case}: the ship has no live unit or resumable save",
            not any(r["Unit"] == ship["partition"] for r in _owners(bench))
            and unit_stamp(bench, ship["partition"]) == 0,
        )
        count = len(world["online"]) + len(world["offline"])
        dupes += count
        logs = [line for node in NODES for line in _lines(bench, node, rf"\b{ship['partition']}\b")]
        bench.record(f"{case} result", {"world": world, "hangar": stored(ship["name"]), "log": logs[-80:]})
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
        run, "P2-HANGAR-DUPE", "SE-2039: a grid stored in the Hangar does not come back in the world", "3", results
    )
    print(json.dumps({"passed": outcome.passed, "error": outcome.error, "results": str(results)}))
    print(f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed")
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
