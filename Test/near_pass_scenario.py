"""P2-NEAR-PASS (SE-3055): a fast player with a big ship passes close to a base with a small ship parked beside it.

    python Test/near_pass_scenario.py   (Test/'s venv, host.env)

The path runs along x at 80 m/s. A ship of four blocks is parked 150 m aside and a station stands 260 m aside, both on
the other node. Nothing of the base may change its node. LIMITS=30,30,0 passes once per speed limit (`unit.passMps`); at
0, the rule before, the base has to move, or the pass shows nothing."""

import json, math, os, sys, time
from datetime import datetime, timezone
import bench as bench_module
from cluster import wait_until
from flyover_scenario import CONFIG, Flight
from group_crowd_scenario import post
from scenarios_core import CLIENT_ID, _enter_nearest_cockpit, _lines
from unit_contact_scenario import N1, N2, Craft, node, rows, unit_owner, simulates

LIMITS = os.environ.get("LIMITS", "30,0").split(",")


def scenario(bench):
    # The parked ship has four blocks: the world's trash removal would delete it.
    changed = 0
    for path in bench.cluster.config.world_template.glob("Sandbox*.sbc"):
        text = path.read_text()
        new = text.replace("<TrashRemovalEnabled>true<", "<TrashRemovalEnabled>false<")
        changed += new != text
        path.write_text(new)
    print("trash removal off in", changed, "files", flush=True)
    bench.cluster.kill()
    bench.cluster.prepare(wipe=True)
    bench.start_cluster()
    bench.cluster.handover_config(CONFIG)
    api = bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    bench.ensure_gameplay_focus(CLIENT_ID)
    time.sleep(12)
    # A ship of 7 x 5 x 11 large blocks, far bigger than the parked one (group_crowd_scenario.py seats its players so).
    me = rows(bench)[str(CLIENT_ID)]
    px, py, pz = bench.living_character(CLIENT_ID)["position"]
    at = [px, py + 400, pz]
    made = post(
        bench,
        me["Node"],
        "/flight-test-spawn",
        {
            "kind": "script",
            "at": at,
            "route": [],
            "program": "public void Main() {}",
            "cockpit": True,
        },
    )
    wait_until(
        lambda: unit_owner(bench, made["grid"]) == me["Node"],
        90,
        "the player's ship is a unit",
    )
    node(
        bench,
        me["Node"],
        f"/test-position?entity={me['Character']}&relativeTo={me['Character']}&x=0&y=415&z=0",
        "POST",
    )
    time.sleep(3)
    node(
        bench,
        me["Node"],
        f"/ghost-character-test-sit?block={made['seat']}&client={CLIENT_ID}",
        "POST",
    )
    ship = wait_until(
        lambda: (rows(bench).get(str(CLIENT_ID)) or {}).get("Carrier") == made["grid"]
        and made["grid"],
        60,
        "the player is aboard",
    )
    flight = Flight(bench, ship)

    def hold(seconds: float) -> None:
        """The ship stays in place. A ship left alone may drift for kilometers, and the base is then out of range."""
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            flight.push(0)
            time.sleep(0.25)

    for number, limit in enumerate(LIMITS):
        label = f"near pass {number + 1} limit {limit}"
        here = unit_owner(bench, ship)
        there = N2 if here == N1 else N1
        x, y, z = flight.motion()["position"]
        base = (x + 3000, y, z)
        station = Craft(bench, there, (base[0], y + 260, z), True)
        parked = node(
            bench,
            there,
            f"/gear-test-spawn?x={base[0]}&y={y + 150}&z={z}&name=parked",
            "POST",
        )["grid"]
        bench.cluster.post(f"/registry/units/create?unit={parked}&node={there}")
        wait_until(
            lambda: simulates(bench, there, parked), 30, "the parked ship is a unit"
        )
        names = {station.grid: "station", parked: "parked ship", ship: "player's ship"}
        for g in (station.grid, parked):
            bench.cluster.post(f"/registry/units/pin?unit={g}&node={there}")
        bench.cluster.handover_config({"unit.passMps": limit})
        hold(8)
        for g in (station.grid, parked):
            bench.cluster.post(f"/registry/units/pin?unit={g}&node=")
        pattern = "Unit placement: unit .*granted"
        since = len(_lines(bench, "gateway", pattern))
        track = []
        aside = []

        def each():
            at = flight.motion()["position"]
            if abs(at[0] - base[0]) < 200:
                aside.append(round(math.hypot(at[1] - y, at[2] - z)))
            now = {n: unit_owner(bench, g) for g, n in names.items()}
            if not track or track[-1][1] != now:
                track.append((round(flight.motion()["position"][0] - base[0]), now))

        flight.fly(80, lambda at: at > base[0] + 3000, each)
        flight.push(0)
        hold(60)
        each()
        said = []
        for line in _lines(bench, "gateway", pattern)[since:]:
            for g, n in names.items():
                line = line.replace(str(g), n)
            if any(n in line for n in names.values()):
                said.append(line.split("Unit placement:")[1].strip()[:260])
        end = {n: unit_owner(bench, g) for g, n in names.items()}
        moved = sorted(
            {
                n
                for _, t in track
                for n in ("station", "parked ship")
                if t[n] not in (None, there)
            }
        )
        print(
            "RESULT",
            label,
            json.dumps(
                {
                    "here": here,
                    "there": there,
                    "moved": moved,
                    "end": end,
                    "track": track,
                    "aside": aside,
                    "log": said,
                }
            ),
            flush=True,
        )
        bench.check(
            f"{label}: the ship flew by the base on its path",
            bool(aside) and max(aside) < 50,
            f"meters off the path beside the base: {aside}",
        )
        bench.check(
            f"{label}: the parked ship was there all the time",
            all(t["parked ship"] for _, t in track) and bool(end["parked ship"]),
        )
        if float(limit) > 0:
            bench.check(
                f"{label}: the base keeps its node",
                not moved,
                f"moved {moved}, end {end}",
            )
        else:
            bench.check(
                f"{label}: without the rule the base moves",
                bool(moved),
                f"moved {moved}",
            )
        node(
            bench,
            unit_owner(bench, ship),
            f"/test-position?entity={ship}&relativeTo={ship}&x=0&y=9000&z=0",
            "POST",
        )
        hold(8)


if __name__ == "__main__":
    results = bench_module.HOST.results / datetime.now(timezone.utc).strftime(
        "%Y%m%d-%H%M%SZ-near-pass"
    )
    results.mkdir(parents=True, exist_ok=True)
    scenario.regular_nodes = 2
    o = bench_module.run_scenario(
        scenario,
        "P2-NEAR-PASS",
        "SE-3055: a fast player passes close to a base",
        "2",
        results,
    )
    for c in o.checks:
        print(
            ("ok     " if c.passed else "FAILED ") + c.label + f"  [{c.detail[:500]}]"
        )
    print("PASS" if o.passed else f"FAIL {o.error or ''}")
    sys.exit(0 if o.passed else 1)
