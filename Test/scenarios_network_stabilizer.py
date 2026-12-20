"""SE-2684: the Gateway's relay is gateway-rs on a single host, and it stabilizes the link of a client with the
Network Stabilizer plugin while a client without it stays plain (SE-2677).

One regular node + WA on one host, no regions, the default ``CLUSTER_RELAY=external`` (the relay a managed
deployment now gets without regions too). Client 1 loads the client plugin from a checkout of
viktor-ferenczi/se-network-stabilizer (``CLUSTER_TEST_NETWORK_STABILIZER``, the folder of
``NetworkStabilizerClient.xml``) as a Pulsar dev folder; client 2 has no plugin. No netem: this checks the
negotiation through a real cluster, the plugin's own rigs and ``cargo test -p gateway-rs --test e2e`` cover the
impairment.

* ``P1-NETWORK-STABILIZER`` - gateway-rs runs, both clients spawn and stay a minute, gateway-rs logs one
  ``Network Stabilizer link started``, the plugin logs ``link stabilized``, and ``/transport/status`` shows a
  stabilizer for client 1 and none for client 2.
"""

from __future__ import annotations

import json
import os
import time
from pathlib import Path

STAY_SECONDS = 60
STABILIZED, PLAIN = 1, 2


def _plugin() -> Path | None:
    folder = os.environ.get("CLUSTER_TEST_NETWORK_STABILIZER")
    manifest = (
        Path(folder).expanduser() / "NetworkStabilizerClient.xml" if folder else None
    )
    return manifest if manifest and manifest.is_file() else None


def _links(bench) -> dict[int, object]:
    """clientId -> its stabilizer status (None when plain), from every client entry of /transport/status."""
    found: dict[int, object] = {}

    def walk(value) -> None:
        if isinstance(value, dict):
            if "stabilizer" in value and isinstance(value.get("clientId"), int):
                found[value["clientId"]] = value["stabilizer"]
            for item in value.values():
                walk(item)
        elif isinstance(value, list):
            for item in value:
                walk(item)

    walk(bench.cluster.get("/transport/status"))
    return found


def _client_text(bench, client_id: int) -> str:
    client = bench.clients[client_id]
    return "".join(
        path.read_text(errors="replace") for path in client.data.rglob("*.log")
    )


def p1_network_stabilizer(bench) -> None:
    """SE-2684, see the module docstring."""
    manifest = _plugin()
    if not bench.check(
        "CLUSTER_TEST_NETWORK_STABILIZER names a se-network-stabilizer checkout",
        manifest is not None,
        os.environ.get("CLUSTER_TEST_NETWORK_STABILIZER", "unset"),
    ):
        return
    bench.start_cluster()
    bench.check(
        "gateway-rs runs beside the Gateway",
        bool(bench.cluster.gateway_rs_pids()),
        str(bench.cluster.gateway_rs_pids()),
    )
    bench.start_client(STABILIZED, remote_port=24158, dev_plugins=(manifest,))
    bench.start_client(PLAIN, remote_port=24159)
    for client_id in (STABILIZED, PLAIN):
        bench.check(f"client {client_id} spawned", bool(bench.wait_spawned(client_id)))
    gateway_log = bench.cluster.config.root / "gateway-rs.log"
    deadline, links = time.time() + 120, {}
    while time.time() < deadline:
        links = _links(bench)
        if STABILIZED in links and PLAIN in links and links[STABILIZED] is not None:
            break
        time.sleep(2)
    bench.record("links", links)
    bench.check(
        "/transport/status: client 1's link has a stabilizer",
        links.get(STABILIZED) is not None,
        json.dumps(links)[:400],
    )
    bench.check(
        "/transport/status: client 2's link is plain",
        PLAIN in links and links[PLAIN] is None,
        json.dumps(links)[:400],
    )
    started = [
        line
        for line in gateway_log.read_text(errors="replace").splitlines()
        if "Network Stabilizer link started" in line
    ]
    bench.record("gateway-rs-stabilizer-lines", started)
    bench.check(
        "gateway-rs logged one stabilized link",
        len(started) == 1,
        "\n".join(started)[:400],
    )
    bench.check(
        "the plugin logged a stabilized link",
        "link stabilized" in _client_text(bench, STABILIZED),
    )
    bench.check(
        "client 2 never offered a stabilized link",
        "Offering a stabilized link" not in _client_text(bench, PLAIN),
    )
    time.sleep(STAY_SECONDS)
    for client_id in (STABILIZED, PLAIN):
        bench.check(
            f"client {client_id} is still in the game after {STAY_SECONDS} s",
            bench.living_character(client_id) is not None,
        )
    bench.exercised(links=_links(bench), gatewayRsLines=started)


SCENARIOS_NETWORK_STABILIZER = {
    "P1-NETWORK-STABILIZER": (
        p1_network_stabilizer,
        "SE-2684: single-host gateway-rs stabilizes a plugin client, a plain one stays plain",
        "1",
    ),
}
