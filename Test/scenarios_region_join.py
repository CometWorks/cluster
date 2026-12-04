"""SE-2199: players join a two-region cluster through both relays, on the multi-region rig.

``P2-REGION-JOIN`` needs the rig with ``CLUSTER_MR_REGIONS=1``: the main host (region ``home``) runs the Gateway,
the Registry, the World Authority and node-1, the remote host (region ``far``) a region relay and node-2, and netem
puts the delay on the region link and the node links between them. Client 1 joins through the main relay, client 2
through the region relay. Both must spawn and stay in the game for a minute, and ``/admin/v1/regions`` must count
one player in each region with the region relay's link up.
"""

from __future__ import annotations

import json
import time

import remote as multiregion

STAY_SECONDS = 60


def _regions(bench) -> dict:
    return (bench.cluster.get("/admin/v1/regions") or {}).get("data") or {}


def _region(data: dict, name: str) -> dict:
    return next((r for r in data.get("regions", []) if r.get("name") == name), {})


def p2_region_join(bench) -> None:
    """SE-2199, see the module docstring."""
    if not multiregion.regions():
        bench.check("the scenario runs on the multi-region rig with CLUSTER_MR_REGIONS=1", False)
        return
    bench.start_cluster()
    bench.record("regions-start", _regions(bench))
    joins = {1: None, 2: multiregion.region_listen()}
    for client_id, gateway in joins.items():
        bench.start_client(client_id, remote_port=24157 + client_id, gateway=gateway)
    for client_id in joins:
        character = bench.wait_spawned(client_id)
        bench.check(f"client {client_id} spawned (joined through the {'region' if joins[client_id] else 'main'} relay)",
                    bool(character), json.dumps(character)[:200])

    def counted():
        data = _regions(bench)
        home, far = _region(data, multiregion.MAIN_REGION), _region(data, multiregion.REMOTE_REGION)
        return data if home.get("playersOnline") == 1 and far.get("playersOnline") == 1 else None

    deadline, data = time.time() + 120, None
    while data is None and time.time() < deadline:
        data = counted()
        if data is None:
            time.sleep(2)
    bench.record("regions-joined", data)
    far = _region(data or _regions(bench), multiregion.REMOTE_REGION)
    bench.check("/admin/v1/regions counts one player in each region", data is not None, json.dumps(_regions(bench))[:400])
    bench.check("the region relay's link to the Registry is up", (far.get("relay") or {}).get("ipc") == "up",
                json.dumps(far)[:300])
    time.sleep(STAY_SECONDS)
    for client_id in joins:
        bench.check(f"client {client_id} is still in the game after {STAY_SECONDS} s",
                    bench.living_character(client_id) is not None)
    bench.record("regions-end", _regions(bench))
    bench.exercised(regions=_regions(bench))


SCENARIOS_REGION_JOIN = {
    "P2-REGION-JOIN": (p2_region_join, "SE-2199: clients join a two-region cluster through the main and the region relay", "2"),
}
