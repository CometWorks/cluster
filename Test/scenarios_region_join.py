"""SE-2199: players join a multi-region cluster through every relay, on the multi-region rig.

``P2-REGION-JOIN`` needs the rig with ``CLUSTER_MR_REGIONS=1``: the main host (region ``home``) runs the Gateway,
the Registry, the World Authority and node-1, the remote host (region ``far``) a region relay and node-2, and netem
puts the delay on the region link and the node links between them. With a second remote host (region ``west``) it
runs a third region relay and node-3. Client 1 joins through the main relay, each further client through one region
relay. All must spawn and stay in the game for a minute, and ``/admin/v1/regions`` must count one player in each
region with every region relay's link up. Their reported round trips must match the rig's delay (SE-2273).
"""

from __future__ import annotations

import json
import os
import time

import remote as multiregion
import rigconfig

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
    regions = multiregion.region_names()
    joins = {index + 1: multiregion.region_listen(region) for index, region in enumerate(regions)}
    for client_id, gateway in joins.items():
        bench.start_client(client_id, remote_port=24157 + client_id, gateway=gateway)
    for client_id in joins:
        character = bench.wait_spawned(client_id)
        bench.check(f"client {client_id} spawned (joined through the {regions[client_id - 1]} relay)",
                    bool(character), json.dumps(character)[:200])

    def counted():
        data = _regions(bench)
        return data if all(_region(data, region).get("playersOnline") == 1 for region in regions) else None

    deadline, data = time.time() + 120, None
    while data is None and time.time() < deadline:
        data = counted()
        if data is None:
            time.sleep(2)
    bench.record("regions-joined", data)
    bench.check("/admin/v1/regions counts one player in each region", data is not None, json.dumps(_regions(bench))[:400])
    for region in regions[1:]:
        entry = _region(data or _regions(bench), region)
        bench.check(f"the {region} region relay's link to the Registry is up",
                    (entry.get("relay") or {}).get("ipc") == "up", json.dumps(entry)[:300])
    time.sleep(STAY_SECONDS)
    for client_id in joins:
        bench.check(f"client {client_id} is still in the game after {STAY_SECONDS} s",
                    bench.living_character(client_id) is not None)
    end = _regions(bench)
    bench.record("regions-end", end)
    # The Gateway's heartbeats through the relay IPC of each region, each way under netem.
    delay = 2 * rigconfig.load().delay_ms if os.environ.get("CLUSTER_MR_DELAYED") == "1" else 0
    for link in end.get("links", []):
        p50 = link.get("rttP50Ms")
        bench.check(f"the link to {link['hostB']} reports the rig's round trip of {delay} ms as p50",
                    p50 is not None and delay * 0.9 <= p50 <= delay * 1.1 + 10, json.dumps(link))
    bench.exercised(regions=_regions(bench))


# One regular node per host: with a second remote host, node-3 serves region west.
p2_region_join.regular_nodes = multiregion.host_count()

SCENARIOS_REGION_JOIN = {
    "P2-REGION-JOIN": (p2_region_join, "SE-2199: clients join a multi-region cluster through every relay", "2"),
}
