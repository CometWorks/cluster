"""SE-2130: the limit of encounters per cube of space and the cleanup of offline encounter units.

    python Test/offline_encounters_scenario.py [--encounters 30] [--limit 20] [--control-address ADDRESS]
    (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client and no MES: the test plugin spawns NPC grids with the record MES writes. Timers are
seconds (npc.offlineCleanupSeconds 1, npc.offlineCleanupBatch 2, unit.idleSeconds 5, offline.gridBackfillSeconds 1).

1. Limit of 2 per cube. Both nodes ask for places in an empty cube at once: two are granted. A cube with one encounter
   of two grids has one place, and its neighbor two. A cube whose two encounters are offline has none.
2. Cleanup. The encounters go offline next to one unit of each kind that must stay. The dry run names the reasons and
   changes nothing. The limit is set: units go at random down to one below it. Meanwhile one encounter is loaded on
   node-2, and the Gateway is killed and started again. The kept kinds and the loaded unit are still there, and a
   removed unit comes back from its kept save.

--control-address: this machine's LAN address, for the Gateway's control server. On loopback, the default, the Gateway
lets requests in without a token, on a LAN address it refuses them (SE-3344).

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import base64
import json
import os
import re
import sys
import time
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone

import bench as bench_module
from cluster import ClusterHttpError, wait_until
from ghost_end_scenario import restart_gateway

N1, N2 = "node-1", "node-2"
CUBE = 10_000


def run(bench, encounters: int, limit: int) -> None:
    get, post = bench.cluster.get, bench.cluster.post
    bench.start_cluster(nodes=[N1, N2, "wa-1"])
    for section in ("npc-census", "registry-token"):
        selftest = bench.cluster.node(N1, f"/self-test?section={section}", timeout=120)
        bench.check(f"node self-test {section}", selftest.get("ok") is True, json.dumps(selftest)[:300])
    bench.cluster.handover_config(
        {
            "npc.sweepSeconds": "0",
            "npc.offlineMax": "0",
            "npc.offlineCleanupSeconds": "1",
            "npc.offlineCleanupBatch": "2",
            # FCTM, a faction the cleanup takes otherwise, stands in for the Octahedron's OAB, whose mod isn't here.
            "npc.offlineKeepFactions": "OAB,FCTM",
            "offline.enabled": "true",
            "offline.observeSeconds": "5",
            "offline.gridBackfillSeconds": "1",
            "unit.placement": "false",
            "unit.idleSeconds": "5",
            "unit.saveSeconds": "2",
        }
    )
    owner = {
        tag: bench.cluster.node(N1, f"/faction-test-status?tag={tag}")["founderId"] for tag in ("SPRT", "GCMU", "FCTM")
    }
    player = bench.cluster.node(N1, "/identity-test-create?name=se2130-player", "POST")["identityId"]
    made = bench.cluster.node(N1, f"/faction-test-create?founderId={player}&tag=CCP&name=se2130-players", "POST")
    bench.check("a player founded a faction", made["accepted"] is True, made)
    owner["CCP"] = player
    names: dict[int, str] = {}

    def spawn(name: str, x: float, spawned: str = "", query: str = "", by: str = "SPRT") -> int:
        made = bench.cluster.node(
            N1,
            f"/trash-test-spawn?x={x}&y=5000&z=5000&blocks=8&npc=true&owner={owner[by]}"
            + (f"&mesSpawn={spawned}" if spawned else "")
            + query,
            "POST",
        )
        names[int(made["grid"])] = name
        return int(made["grid"])

    def ask(name: str, cube: int, places: int | None = 2) -> dict:
        return bench.cluster.node(
            name,
            f"/npc-encounter-test?min={cube * CUBE},0,0&max={(cube + 1) * CUBE},{CUBE},{CUBE}"
            + (f"&limit={places}" if places is not None else ""),
            "POST",
        )

    def ask_both(cube: int, each: int = 5) -> int:
        """Places granted when both nodes ask at once."""
        with ThreadPoolExecutor(2 * each) as pool:
            answers = list(pool.map(lambda n: ask(n, cube), [N1, N2] * each))
        bench.record(f"places-cube-{cube}", answers)
        return sum(a["granted"] == 1 for a in answers)

    def rows() -> dict[int, dict]:
        return {r["Unit"]: r for r in get("/registry/units") if r["Unit"] in names}

    def plan(at: int = limit) -> dict:
        return get(f"/registry/npc-offline-cleanup?limit={at}")

    # ---- 1. the limit
    pair = [
        spawn("pair", 2 * CUBE + 500, "20261229010101001-5:Pair"),
        spawn("pair", 2 * CUBE + 1500, "20261229010101001-6:Pair"),
    ]
    border = spawn("border", 3 * CUBE + 50, "20261229010201001-7:Border")
    full = [
        spawn("full", 5 * CUBE + 500, "20261229010301001-8:Full"),
        spawn("full", 5 * CUBE + 9000, "20261229010401001-9:Full"),
    ]
    wait_until(
        lambda: {*pair, border, *full} <= {int(g["id"]) for g in get("/registry/npc-census")["grids"]}
        and all(ask(n, 5, None)["count"] == 2 for n in (N1, N2)),
        90,
        "the encounters in both nodes' census",
    )
    bench.check(
        "an empty cube: of 10 requests from two nodes at once, 2 are granted",
        (n := ask_both(0)) == 2,
        n,
    )
    bench.check(
        "a cube with one encounter of two grids has one place",
        (n := ask_both(2)) == 1,
        n,
    )
    bench.check(
        "the next cube, whose only encounter is 50 m behind the border, has its own",
        (n := ask_both(3)) == 1,
        n,
    )
    bench.check(
        "a full cube has none while its encounters are online",
        (n := ask_both(5)) == 0,
        n,
    )

    # ---- 2. the cleanup
    kept = {
        "player": spawn("player", 100_000, "20261229020101001-10:Kept", f"&builtBy={player}"),
        "faction": spawn("faction", 102_000, "20261229020201001-11:Kept", by="GCMU"),
        "global": spawn("global", 104_000, "20261229020301001-12:Kept", "&encounter=-1"),
        "abandoned": spawn("abandoned", 110_000, "20261229020501001-14:Kept", by="FCTM"),
        "player faction": spawn("player faction", 112_000, "20261229020601001-15:Kept", by="CCP"),
        "no record": spawn("no record", 106_000),
        "emptied, abandoned": spawn("emptied, abandoned", 114_000, ":", by="FCTM"),
        "emptied, player": spawn("emptied, player", 116_000, ":", f"&builtBy={player}"),
        "contract": spawn("contract", 108_000, "20261229020401001-13:Kept"),
    }
    bench.cluster.node("wa-1", f"/kept-grids-test?source=test&grids={kept['contract']}", "POST")
    plain = [
        spawn(
            "plain",
            200_000 + 2_000 * i,
            f"20261229{i % 12 + 1:02d}{i:02d}01001-{100 + 5 * i}:Plain",
        )
        for i in range(encounters)
    ]
    # MES's blank record, which names no spawn: an encounter each.
    emptied = [spawn("emptied", 400_000 + 2_000 * i, ":") for i in range(6)]
    wait_until(lambda: len(rows()) == len(names), 90, "every probe is a unit")
    bench.cluster.handover_config({"unit.placement": "true"})
    wait_until(
        lambda: all(r["Offline"] for r in rows().values()),
        240,
        "every probe is offline",
    )
    bench.check(
        "the full cube has no place while its encounters are offline",
        (n := ask_both(5)) == 0 and all(ask(x, 5, None)["count"] == 2 for x in (N1, N2)),
        n,
    )
    dry = wait_until(
        lambda: (
            lambda p: (
                p
                if p["kept"].get("not read yet", 0) == 0
                and p["unknown"] == 0
                and "just unloaded" not in p["kept"]
                and p["contractGrids"] == 1
                else None
            )
        )(plan()),
        120,
        "the facts of every save",
    )
    bench.record("dry-run", dry)
    print("ROW dry-run " + json.dumps(dry), flush=True)
    # the pair, border and full ones, and the kept encounters: four with a spawn, two emptied
    total = len(plain) + len(emptied) + 5 + 6
    bench.check(
        "the dry run counts the encounter units and names why six stay",
        dry["units"] == total
        and dry["encounters"] == total - 1
        and dry["globalEncounters"] == 1
        and dry["otherNpc"] == 1
        and dry["kept"]
        == {
            "player or pilot blocks": 2,
            "kept faction or station": 3,
            "contract target": 1,
        }
        and dry["emptied"] == len(emptied) + 2
        and dry["emptiedSplit"]["byFaction"]
        == {"FCTM": {"units": 1, "removable": 0}, "SPRT": {"units": 7, "removable": 6}}
        and dry["other"]["removable"] == 1
        and dry["other"]["byFaction"] == {"SPRT": {"units": 1, "removable": 1}}
        and dry["other"]["byOffline"] == {"0-1 days": {"units": 1, "removable": 1}}
        and dry["removal"]["units"] >= total - limit + 1
        and len(rows()) == len(names),
        json.dumps(dry),
    )

    def removed() -> set[int]:
        return set(names) - set(rows())

    began = time.time()
    bench.cluster.handover_config({"npc.offlineMax": str(limit)})
    wait_until(removed, 60, "the first removal")
    # A call-up in the middle: the unit is either loaded and stays, or gone and refused.
    called, refused = None, 0
    for unit in sorted(set(plain) - removed(), reverse=True):
        try:
            post(f"/registry/units/load?unit={unit}&node={N2}")
            called = unit
            break
        except ClusterHttpError:
            refused += 1
    before_kill = len(removed())
    restart_gateway(bench, [])
    after_restart = len(removed())
    left = wait_until(
        lambda: (lambda p: p if p["units"] < limit else None)(plan()),
        180,
        "fewer units than the limit",
    )
    took = time.time() - began
    time.sleep(10)
    end = plan()
    gone = removed()
    bench.record(
        "removed",
        {"gone": sorted(gone), "called": called, "refused": refused, "end": end},
    )
    print(
        "ROW end "
        + json.dumps(
            {
                "removed": len(gone),
                "seconds": round(took),
                "beforeKill": before_kill,
                "afterRestart": after_restart,
                **end,
            }
        ),
        flush=True,
    )
    bench.check(
        "the Gateway was killed in the middle",
        0 < before_kill < total - limit + 1,
        before_kill,
    )
    bench.check(
        "it stops right below the limit",
        limit - 2 <= end["units"] <= limit - 1 and left["units"] == end["units"],
        json.dumps(end),
    )
    bench.check(
        "every kept kind is still there",
        not gone & set(kept.values()),
        [names[g] for g in gone],
    )
    bench.check(
        "the unit called up in the middle is still there",
        called is not None and called not in gone,
        {"called": called, "refused": refused},
    )
    bench.check(
        "the pair went whole or stayed whole",
        len(gone & set(pair)) in (0, 2),
        sorted(gone & set(pair)),
    )
    bench.check(
        "emptied ones go like the others",
        0 < end["emptied"] < dry["emptied"] and end["emptied"] == dry["emptied"] - len(gone & set(emptied)),
        end["emptied"],
    )
    order = [plain.index(g) for g in gone if g in plain]
    bench.check(
        "the picks are random, not the first or the last ones",
        sorted(order)
        not in (
            list(range(len(order))),
            list(range(len(plain) - len(order), len(plain))),
        ),
        sorted(order),
    )
    census = {int(g["id"]) for g in get("/registry/npc-census")["grids"]}
    bench.check(
        "the census no longer counts the removed ones",
        not census & gone,
        len(census & gone),
    )
    back = sorted(gone & set(emptied))[0]
    bench.cluster.handover_config({"npc.offlineMax": "0"})
    time.sleep(3)
    post(f"/registry/units/restore?unit={back}")
    bench.check(
        "a removed unit comes back from its kept save",
        rows().get(back, {}).get("Offline") is True,
        back,
    )
    # The removal dropped its census row, so a node now reads the emptied record from the save, as for a unit parked by an
    # older build.
    again = wait_until(
        lambda: (lambda p: p if p["emptied"] == end["emptied"] + 1 else None)(plan()),
        60,
        "the restored unit's emptied record, read from its save",
    )
    bench.check(
        "the restored unit counts as an emptied one again", again["units"] == end["units"] + 1, json.dumps(again)
    )
    loaded = post(f"/registry/units/load?unit={back}&node={N1}")
    wait_until(
        lambda: any(u["unit"] == back and u["role"] == "sim" for u in bench.cluster.node(N1, "/units")),
        60,
        f"the restored unit runs on {N1}: {loaded}",
    )
    errors = [
        line[:300]
        for path in bench.run_root.glob("*.log")
        for line in path.read_text(errors="replace").splitlines()
        if re.search(
            r"Offline NPC cleanup.*(Exception|failed)|npc.?encounter.*Exception|not told to the Registry"
            r"|control credential refused.*path=/registry/",
            line,
        )
    ]
    bench.check("no error in the logs", not errors, errors[:3])


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--encounters", type=int, default=30)
    parser.add_argument("--limit", type=int, default=20)
    parser.add_argument("--control-address")
    args = parser.parse_args()
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-offline-encounters")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    if args.control_address:
        # The Gateway takes a LAN address only with its network listed and an admin token for this script
        os.environ["CLUSTER_INTERNAL_NETWORKS"] = f"{args.control_address}/32"
        os.environ["CLUSTER_ADMIN_TOKEN"] = base64.b64encode(os.urandom(32)).decode()

    def scenario(bench):
        if args.control_address:
            config = bench.cluster.config
            config.gateway_control = f"{args.control_address}:{config.gateway_control.rpartition(':')[2]}"
        run(bench, args.encounters, args.limit)

    scenario.regular_nodes = 2
    outcome = bench_module.run_scenario(
        scenario,
        "P2-OFFLINE-ENCOUNTERS",
        "SE-2130: the encounter limit per cube and the cleanup of offline encounter units",
        "2",
        results,
    )
    for item in outcome.checks:
        print(("ok     " if item.passed else "FAILED ") + item.label + (f" - {item.detail}" if item.detail else ""))
    print("PASS" if outcome.passed else f"FAIL {outcome.error or ''}")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
