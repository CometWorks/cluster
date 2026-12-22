"""SE-2580: a lane departure from a station near an edited planet gets its own Havok world at once.

With ``physics.partitionWorlds`` a fast partition (a Trade Lanes ride, a warp jump) moves into a Havok world of its own,
so the game stops reordering the station's world around it. The terrain gate refused any box near a planet whose
``ContentChanged`` was set, and the game sets that flag on the first edit and never clears it. On live the Moon and
Earth are always edited, so a departure from Moon Station or Delta Station, inside the planet's storage cube but far
above its surface, stayed in the station's world until it left the cube (~10 s on the Moon, 19 s from Delta).

P2-PW-PLANET, WA + one node, the Earth planet world, no client. node-1 cuts a small pit on the far side of the planet,
then:

* gate: a box at a Delta-like station point (140 km from Earth's center, outside its gravity, inside its storage cube)
  may have a world of its own; a box at the surface may not; a box around voxels filled at the station's height may
  not, neither in the same frame as the fill nor once it is written.
* ride: a 27-block flyer among a crowd of dynamic grids at the station point is driven radially out at 3 km/s for 20 s.
  It must log ``partition_physics isolated`` within 1 s of ``fast_member enter``, the crowd must keep its Havok world
  the whole time, and no planet refusal or ``Optimizing physics step`` line may appear.

On a build with the sticky gate the station box is refused and the flyer is isolated only after it leaves the cube
(about 15 s into the ride), the red.
"""

from __future__ import annotations

import json
import math
import time
from datetime import timedelta

from scenarios_core import _lines
from scenarios_fast import _poll, _spawn, _stamped, _where
from scenarios_offline import _put_config
from scenarios_planet import _earthlike, _node, _query, _require, _write, planet_template

NODE = "node-1"
# Delta Station is 144 km from Earth's center, its radius 60 km and its storage cube 262 km wide.
DISTANCE = 140_000.0
DIRECTION = (1.0, 0.0, 1.0)
HALF = 1000.0
SPEED = 3000.0
FLIGHT_S = 20.0
ISOLATE_S = 1.0
# The crowd: a 3 x 2 x 2 lattice of dynamic grids 150 m apart around the station point.
CROWD = [(dx, dy, dz) for dx in (-150, 0, 150) for dy in (-150, 150) for dz in (-150, 150)]


def _gate(bench, point, half: float = HALF) -> bool:
    x, y, z = point
    return _node(bench, NODE, f"/partition-planet-test-clear?x={x}&y={y}&z={z}&half={half}")["clear"]


def _site(bench, storage: str, distance: float, direction) -> dict:
    dx, dy, dz = direction
    return _node(
        bench, NODE, f"/partition-planet-test-site?storage={storage}&distance={distance}&dx={dx}&dy={dy}&dz={dz}"
    )


def _worlds(bench, grids: list[int]) -> dict[int, int]:
    answer = _node(bench, NODE, "/partition-planet-test-worlds?entities=" + ",".join(map(str, grids)))
    return {int(grid): token for grid, token in answer.items()}


def p2_pw_planet(bench) -> None:
    planet_template(bench)
    bench.start_cluster(nodes=["wa-1", NODE])
    bench.cluster.post("/automatic/pause")
    _put_config(bench, NODE, {"offline.enabled": "false"})
    bench.record("config", bench.cluster.handover_config({"physics.partitionWorlds": "true"}))
    _require(
        bench,
        "setup: the node runs with physics.partitionWorlds=true",
        _poll(
            lambda: str(
                (_node(bench, NODE, "/cluster/config").get("values") or {}).get("physics.partitionWorlds")
            ).lower()
            == "true"
            or None,
            30,
        ),
    )
    storage, _, _ = _earthlike(bench)

    # An edit far from the station, as players' drilling and the voxel regions make on live.
    pit = _node(bench, NODE, f"/voxel-fence-test-site?storage={storage}&depth=10&size=8&dx=-1&dy=0&dz=0")
    bench.record("pit", _write(bench, NODE, _query(storage, *pit["min"], 8), 0, 0))
    site = _site(bench, storage, DISTANCE, DIRECTION)
    bench.record("site", site)
    center, station = site["center"], site["point"]
    _require(
        bench,
        "setup: the edited planet is marked changed, the station point is 40+ km above its maximum radius and "
        "10+ km inside its storage cube",
        site["contentChanged"]
        and DISTANCE - site["maximumRadius"] > 40_000
        and all(abs(p - c) < site["storageHalf"] - 10_000 for p, c in zip(station, center)),
        json.dumps(site),
    )

    # GATE
    gate = {"station": _gate(bench, station)}
    surface = _site(bench, storage, site["maximumRadius"] - 200, DIRECTION)["point"]
    gate["surface"] = _gate(bench, surface)
    fill_point = _site(bench, storage, DISTANCE, (1.0, 0.0, -1.0))["point"]
    x, y, z = fill_point
    fill = _node(bench, NODE, f"/partition-planet-test-fill-check?storage={storage}&x={x}&y={y}&z={z}&half=50", "POST")
    bench.record("fill", fill)
    gate["fillSameFrame"] = fill["clear"]
    time.sleep(3)
    gate["fillWritten"] = _gate(bench, fill_point, 50)
    gate["nearFill"] = _gate(bench, [x + 2000, y, z], 50)
    bench.record("gate", gate)
    bench.check("gate: the station box inside the edited planet's storage cube may have its own world", gate["station"])
    bench.check("gate: a box at the planet's surface may not", not gate["surface"])
    bench.check(
        "gate: a box around voxels filled at the station's height may not, in the same frame as the fill",
        not gate["fillSameFrame"],
        json.dumps(fill),
    )
    bench.check("gate: ... nor once the fill is written", not gate["fillWritten"])
    bench.check("gate: a box 2 km from the fill may", gate["nearFill"])

    # RIDE
    crowd = [_spawn(bench, NODE, station[0] + a, station[1] + b, station[2] + c, static=False) for a, b, c in CROWD]
    flyer = _spawn(bench, NODE, station[0], station[1], station[2] + 40, static=False)
    bench.record("fixture", {"flyer": flyer, "crowd": crowd})
    together = _poll(
        lambda: (lambda p: p if p and all(_where(bench, g)[1] == p for g in crowd) else None)(_where(bench, flyer)[1]),
        60,
    )
    worlds0 = _worlds(bench, crowd + [flyer])
    station_world = worlds0[flyer]
    _require(
        bench,
        "setup: the flyer and the crowd are one partition in one Havok world",
        together and station_world and set(worlds0.values()) == {station_world},
        json.dumps({"partition": together, "worlds": worlds0}),
    )
    time.sleep(12)  # past the 10 s merge maturity

    optimizing0 = len(_lines(bench, NODE, r"Optimizing physics step"))
    refused0 = len(_lines(bench, NODE, r"partition_physics refused"))
    scale = SPEED / math.hypot(*DIRECTION)
    vx, vy, vz = (axis * scale for axis in DIRECTION)
    _node(
        bench, NODE, f"/fast-test-drive?entity={flyer}&vx={vx}&vy={vy}&vz={vz}&seconds={FLIGHT_S}&mode=teleport", "POST"
    )
    samples = []
    start = time.monotonic()
    while time.monotonic() - start < FLIGHT_S:
        worlds = _worlds(bench, crowd + [flyer])
        samples.append(
            {
                "t": round(time.monotonic() - start, 1),
                "crowd": sorted(set(worlds[g] for g in crowd)),
                "flyer": worlds[flyer],
            }
        )
        time.sleep(0.5)
    bench.record("samples", samples)
    time.sleep(2)

    enter = [t for t, _ in _stamped(bench, NODE, rf"fast_member enter entity={flyer} ")]
    isolated = [t for t, _ in _stamped(bench, NODE, r"partition_physics isolated ")]
    entered = enter[0] if enter else None
    first = next((t for t in isolated if entered and t >= entered - timedelta(seconds=0.1)), None)
    delay = (first - entered).total_seconds() if entered and first else None
    refused = _lines(bench, NODE, r"partition_physics refused")[refused0:]
    optimizing = _lines(bench, NODE, r"Optimizing physics step")[optimizing0:]
    crowd_worlds = {token for sample in samples for token in sample["crowd"]}
    flyer_apart = [s for s in samples if s["t"] >= 2 and s["flyer"] not in (0, station_world)]
    later = [s for s in samples if s["t"] >= 2]
    bench.record(
        "ride",
        {"enter": str(entered), "isolated": str(first), "delayS": delay, "refused": refused, "optimizing": optimizing},
    )
    print(
        f"  [INFO] ride: isolated {delay} s after fast_member enter; refused={len(refused)} optimizing={len(optimizing)}"
    )
    bench.check("ride: the flyer entered the fast state", entered is not None)
    bench.check(
        f"ride: the flyer was isolated within {ISOLATE_S:.0f} s of fast_member enter",
        delay is not None and delay <= ISOLATE_S,
        str(delay),
    )
    bench.check(
        "ride: from 2 s on the flyer flew in a Havok world of its own",
        later and len(flyer_apart) == len(later),
        json.dumps(later[:8]),
    )
    bench.check(
        "ride: the crowd kept its Havok world the whole ride",
        crowd_worlds == {station_world},
        json.dumps(sorted(crowd_worlds)),
    )
    bench.check(
        "ride: no planet refusal was logged",
        not any("reason=planet" in line for line in refused),
        "\n".join(refused[:5]),
    )
    bench.check("ride: no `Optimizing physics step` line", not optimizing, "\n".join(optimizing[:5]))
    bench.exercised(
        isolatedAfterS=delay,
        refused=len(refused),
        crowdWorlds=len(crowd_worlds),
        flyerApartSamples=len(flyer_apart),
        samples=len(samples),
        gate=gate,
    )


def p2_bridge_fragments(bench) -> None:
    """A compact patch of ground has no bridge. Only the two fragments belong in Hangar."""
    from urllib.parse import quote

    from scenarios_jump import BLOCK, _blueprint

    planet_template(bench)
    bench.start_cluster(nodes=["wa-1", NODE])
    bench.cluster.handover_config(
        {
            "offline.enabled": "false",
            "npc.sweepSeconds": "0",
            "partition.oversizeMembers": "0",
            "partition.bridgeLoadUs": "0",
            "bridge.nodeSimSpeed": "0",
            "partition.bridgeSeconds": "1",
            "bridge.triggerSeconds": "2",
            "bridge.removeSeconds": "1",
            "bridge.cleanup": "true",
        }
    )
    storage, _, _ = _earthlike(bench)
    player = _node(
        bench,
        NODE,
        "/bot-ship-test-identity?name=fragment-owner&steamId=76561199500024840",
        "POST",
    )
    battery = BLOCK.format(
        kind="BatteryBlock",
        subtype="SmallBlockSmallBatteryBlock",
        z=0,
        extra="<CurrentStoredPower>0.04</CurrentStoredPower>",
    )
    decoy = BLOCK.format(kind="Decoy", subtype="SmallDecoy", z=1, extra="")
    remote = BLOCK.format(
        kind="RemoteControl", subtype="SmallBlockRemoteControl", z=2, extra=""
    )

    def drop(name, blocks, dx):
        x, y, z = _node(
            bench,
            NODE,
            f"/voxel-fence-test-site?storage={storage}&depth=1&size=8&dx={dx}",
        )["surface"]
        path = bench.run_root / f"{name}.sbc"
        path.write_text(
            _blueprint(name, blocks).replace(
                "<GridSizeEnum>Large", "<GridSizeEnum>Small"
            )
        )
        return _node(
            bench,
            NODE,
            f"/blueprint-test-spawn?path={quote(str(path))}&x={x}&y={y+2}&z={z}&owner={player['identityId']}",
            "POST",
        )["grids"][0]

    intact = drop("intact", battery + decoy + remote, -0.001)
    utility = drop("utility", battery, 0.001)
    fragment = drop("fragment", battery + decoy, 0)
    dent = BLOCK.format(
        kind="CubeBlock",
        subtype="SmallBlockArmorBlock",
        z=1,
        extra="<IntegrityPercent>0.6</IntegrityPercent>",
    )
    damaged = drop("damaged", battery + dent, 0.002)
    head = BLOCK.format(kind="MotorRotor", subtype="SmallRotor", z=1, extra="")
    loose = drop("loose", battery + head + dent.replace('z="1"', 'z="2"'), -0.002)
    ids = {intact, utility, fragment, damaged, loose}

    def compact():
        return next(
            (
                p
                for p in _node(bench, NODE, "/cluster/partitions")["partitions"]
                if ids <= {g["id"] for g in p["members"]}
            ),
            None,
        )

    def offers():
        status = _node(bench, NODE, f"/test-grid-cost?entities={fragment}")
        return [i for i in status["moves"] if i in ids]

    _require(bench, "all five small grids share a partition", _poll(compact, 30))
    bench.check("no offers before overload", not offers())
    bench.cluster.handover_config({"partition.oversizeMembers": "2"})
    overloaded = _poll(
        lambda: ((compact() or {}).get("bridge") or {}).get("overloadedS", 0) >= 4, 18
    )
    bench.check(
        "no player fragments by default even under load",
        bool(overloaded) and not offers(),
    )
    bench.cluster.handover_config({"bridge.movePlayers": "true"})
    # No off-cut pickups with ordinary player moves alone. Wait for a new report.
    age = (compact()["bridge"])["overloadedS"]
    refreshed = _poll(lambda: (compact()["bridge"])["overloadedS"] >= age + 2, 10)
    bench.check(
        "a deliberate decoy and a scratched grid need a separate opt-in",
        bool(refreshed) and not offers(),
    )
    bench.cluster.handover_config({"bridge.moveFragments": "true"})
    _poll(lambda: {fragment, damaged} <= set(offers()), 25)
    selected = offers()
    report = (compact() or {}).get("bridge") or {}
    bench.check(
        "the compact partition has no cut",
        report.get("members") == [],
        json.dumps(report),
    )
    bench.check(
        "only the detached decoy and damaged fragment go on the Hangar list",
        set(selected) == {fragment, damaged},
        json.dumps(selected),
    )
    bench.cluster.handover_config({"cleanup.looseHeadGraceSeconds": "2"})
    bench.check(
        "a detached head becomes eligible after its grace",
        bool(_poll(lambda: loose in offers(), 12)),
    )
    bench.cluster.handover_config({"bridge.moveFragments": "false"})
    bench.check("disabling off-cut pickups withdraws all fragment offers", not offers())
    bench.cluster.handover_config({"bridge.moveFragments": "true"})
    bench.check("the grids remain in the world for Hangar", bool(compact()))
    bench.cluster.handover_config({"bridge.cleanup": "false"})
    bench.check("cleanup off withdraws the offer", not offers())
    bench.exercised(
        intact=intact,
        utility=utility,
        fragment=fragment,
        damaged=damaged,
        selected=selected,
    )


def p2_trash_arrival(bench) -> None:
    from urllib.parse import quote

    from scenarios_jump import BLOCK, _blueprint

    bench.start_cluster(nodes=["wa-1", NODE])
    bench.cluster.handover_config({"cleanup.looseHeadGraceSeconds": "2"})

    def remove(grid, phase):
        return _node(
            bench,
            NODE,
            f"/trash-test-removal?entityId={grid}&phase={phase}",
            "POST",
        )

    def spawn(name, blocks, x):
        path = bench.run_root / f"{name}.sbc"
        path.write_text(_blueprint(name, blocks))
        return _node(
            bench,
            NODE,
            f"/blueprint-test-spawn?path={quote(str(path))}&x={x}&y=0&z=0&owner=0",
            "POST",
        )["grids"][0]

    base = BLOCK.format(
        kind="MotorAdvancedStator", subtype="LargeAdvancedStator", z=0, extra=""
    )
    for i, phase in enumerate(("frozen", "arrival")):
        grid = spawn(phase, base, 620000 + 100 * i)
        state = remove(grid, phase)
        bench.check(
            f"{phase} base refuses a sweep and cancels queued removal",
            not any(state.values()),
            json.dumps(state),
        )

    head = BLOCK.format(kind="MotorRotor", subtype="LargeRotor", z=0, extra="")
    armor = BLOCK.format(
        kind="CubeBlock", subtype="LargeBlockArmorBlock", z=1, extra=""
    )
    loose = spawn("loose", head + armor, 620200)
    bench.check("new loose head is settling", not remove(loose, "observe")["eligible"])
    time.sleep(2.5)
    bench.check(
        "detach grace expired before removal", remove(loose, "observe")["eligible"]
    )
    first = remove(loose, "disconnect")
    bench.check(
        "a loose assembly survives its first removal attempt",
        not first["closed"] and not first["marked"],
        json.dumps(first),
    )
    if not first["closed"]:
        retry = remove(loose, "retry")
        bench.check(
            "a retry during the reconnect window is refused",
            not any(retry.values()),
            json.dumps(retry),
        )
        time.sleep(2.5)
        expired = remove(loose, "expired")
        bench.check("abandoned debris expires", expired["closed"], json.dumps(expired))
    bench.exercised(loose=loose)


SCENARIOS_PARTITION_PLANET = {
    "P2-TRASH-ARRIVAL": (
        p2_trash_arrival,
        "SE-2961: protect frozen and arriving subgrids from vanilla trash",
        "2",
    ),
    "P2-BRIDGE-FRAGMENTS": (
        p2_bridge_fragments,
        "Offer grounded fragments to Hangar without cutting a parked drone out of a compact partition",
        "2",
    ),
    "P2-PW-PLANET": (
        p2_pw_planet,
        "SE-2580: a fast ship leaving a station inside an edited planet's storage cube gets its own Havok world at "
        "once; edits near the box still refuse it",
        "2",
    ),
}
