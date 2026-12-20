"""SE-2199: a two-region soak with as many clients as the main host's RAM allows, on the multi-region rig.

``P2-REGION-SOAK`` needs the rig with ``CLUSTER_MR_REGIONS=1`` (``CLUSTER_MR_REMOTE_SERVING=2`` for two region
nodes). Every client runs on the main host as a bare-bones no-render client, about 3.7 GB each. They are started
until ``SOAK_CLIENTS`` (20) are in, or until one more would leave less than ``CLUSTER_MR_MAIN_FLOOR_GB`` (16) GB
available. Clients join through the relays in turn, the main one first (with two regions: odd clients through the main
relay, even ones through the region relay). Half of them are movers. The first ``SOAK_OPERATOR_MOVERS`` (2) are moved
by the operator: every cycle (30 s) ``POST /handover`` hands the mover's partition to the next regular node. The others
move as players do: every cycle they teleport alternately next to a non-mover's character (joining that crew) and back
to their own spot, so the handovers come from the Gateway's balancer and region affinity (automatic balancing stays
on). Each cycle also commits store payments between four test accounts and spawns a 60-block grid on a regular node.
Each mover's character gets 100 iron ore at the start, so its inventory crosses every handover it makes.

The soak lasts ``SOAK_MINUTES`` (60). Checks at the end: no client dropped, no lease expired, no handover failed, no
node fenced, the four accounts still hold their total, every mover still carries its ore, and every spawned grid
has exactly one owner. Recorded: sim speed per node (min, median), game-thread waits (``hitch ... wa_wait``
lines), handover median and p95 per direction, per client ingress (home or a region relay), per crew size (clients
aboard) and per trigger (operator or automatic), the ``/admin/v1/regions`` counters (region moves, cross-region player
minutes, notices sent during the soak), the chat notice rate, and RAM per node on both hosts.
"""

from __future__ import annotations

import json
import os
import random
import re
import statistics
import subprocess
import time

import remote as multiregion
from cluster import wait_until
from rigconfig import load
from scenarios_core import CLIENT_ID, _handover_url, _lines
from scenarios_region_link_loss import FENCE, in_game
from scenarios_admin_economy import _identity
from scenarios_wa import _post, _wa_balance

CYCLE_SECONDS = 30
CLIENT_GB = 3.7
ACCOUNTS = (91001, 91002, 91003, 91004)
ACCOUNT_BALANCE = 1_000_000
OPERATOR_MOVERS = int(os.environ.get("SOAK_OPERATOR_MOVERS", "2"))


def _available_gb() -> float:
    with open("/proc/meminfo") as meminfo:
        for line in meminfo:
            if line.startswith("MemAvailable:"):
                return int(line.split()[1]) / 1048576
    return 0.0


def _percentile(values: list[float], q: float) -> float | None:
    if not values:
        return None
    ordered = sorted(values)
    return ordered[min(len(ordered) - 1, int(round(q * (len(ordered) - 1))))]


def _rss(bench, config) -> dict[str, float]:
    """RSS in GB of each cluster node process on both hosts, by node name, from ps."""
    pattern = re.compile(r"/((?:node|wa)-\d+)-magnetar")
    out = {}
    script = "ps -eo rss,args | grep MagnetarInterim | grep -v grep"
    local = subprocess.run(
        ["bash", "-c", script], capture_output=True, text=True
    ).stdout
    texts = [(local, str(bench.run_root))]
    try:
        texts.append(
            (
                multiregion.ssh(config, script, timeout=30, check=False),
                f"/{bench.run_root.name}/",
            )
        )
    except Exception:  # noqa: BLE001 - a missed remote sample is not a failure
        pass
    for text, root in texts:
        for line in text.splitlines():
            match = pattern.search(line)
            if match and root in line:
                out[match.group(1)] = round(int(line.split()[0]) / 1048576, 2)
    return out


def p2_region_soak(bench) -> None:
    """SE-2199, see the module docstring."""
    if not multiregion.regions():
        bench.check(
            "the scenario runs on the multi-region rig with CLUSTER_MR_REGIONS=1", False
        )
        return
    config = load()
    minutes = float(os.environ.get("SOAK_MINUTES", "60"))
    wanted = int(os.environ.get("SOAK_CLIENTS", "20"))
    floor_gb = float(os.environ.get("CLUSTER_MR_MAIN_FLOOR_GB", "16"))
    rng = random.Random(2199)

    bench.start_cluster()
    bench.quiesce(timeout=180)
    nodes = {node.node_id: node for node in bench.cluster.config.nodes}
    regular = sorted(name for name in nodes if name.startswith("node-"))
    # Each node's side: "main" or "remote" with one remote host, its region name (home, far, west) with two.
    sides = {
        host.side.address: (
            multiregion.REMOTE_REGIONS[i] if len(config.remotes) > 1 else "remote"
        )
        for i, host in enumerate(config.remotes)
    }
    node_side = {
        name: next(
            (
                label
                for address, label in sides.items()
                if address in str(nodes[name].control)
            ),
            multiregion.MAIN_REGION if len(config.remotes) > 1 else "main",
        )
        for name in regular
    }
    remote_nodes = {
        name
        for name, label in node_side.items()
        if label not in ("main", multiregion.MAIN_REGION)
    }
    bench.record(
        "layout",
        {"regular": regular, "remote": sorted(remote_nodes), "sides": node_side},
    )

    # Clients, while RAM allows. Client ids: CLIENT_ID for the first (the Counters fixture's client), then 2, 3, ...
    relays = [
        multiregion.region_listen(region) for region in multiregion.region_names()
    ]
    ingress_of = {
        relay: region for relay, region in zip(relays, multiregion.region_names())
    }
    clients: dict[int, str | None] = {}
    apis, spots = (
        {},
        {},
    )  # client -> its remote API, its own spot (where it was teleported after spawning)
    ram_log = []
    for index in range(wanted):
        available = _available_gb()
        ram_log.append({"before": index + 1, "availableGb": round(available, 1)})
        if available - CLIENT_GB < floor_gb:
            break
        client_id = CLIENT_ID if index == 0 else index + 1
        gateway = relays[
            index % len(relays)
        ]  # round robin over every relay, the main one first
        try:
            api = bench.start_client(
                client_id, remote_port=24158 + index, render=False, gateway=gateway
            )
            spawned_at = bench.wait_spawned(client_id)
            # Each client in its own partition (split distance 12 km), so a mover's handover moves only that client.
            x, y, z = (spawned_at or {}).get("position") or (0.0, 0.0, 0.0)
            spots[client_id] = (float(x) + 40_000 * (index + 1), float(y), float(z))
            api.character_teleport(*spots[client_id])
            apis[client_id] = api
        except (
            Exception
        ) as error:  # noqa: BLE001 - a client that does not start ends the ramp, recorded
            ram_log.append({"client": client_id, "error": str(error)[:300]})
            bench.kill_client(client_id)
            break
        clients[client_id] = gateway
    bench.record(
        "clients",
        {
            "started": len(clients),
            "wanted": wanted,
            "ram": ram_log,
            "throughRegionRelay": sum(1 for g in clients.values() if g),
        },
    )
    print(
        f"soak: {len(clients)} clients ({sum(1 for g in clients.values() if g)} through the region relay)"
    )
    bench.check(
        f"at least 4 clients started within the RAM floor ({floor_gb:.0f} GB free)",
        len(clients) >= 4,
        json.dumps(ram_log),
    )
    if len(clients) < 4:
        return
    movers = [
        c for i, c in enumerate(clients) if i % 2 == 1 or i == 2
    ]  # both relays among the movers
    operator_movers = movers[:OPERATOR_MOVERS]
    anchors = [
        c for c in clients if c not in movers
    ]  # the crews the playing movers join
    away: dict[int, bool] = {}

    # Accounts and the Counters fixture.
    for owner in ACCOUNTS:
        _post(
            bench,
            regular[0],
            f"/banking-test-create?ownerId={owner}&balance={ACCOUNT_BALANCE}",
        )
    accounts_ok = wait_until(
        lambda: all(_wa_balance(bench, o) == ACCOUNT_BALANCE for o in ACCOUNTS) or None,
        120,
        "the soak accounts at the WA",
    )
    bench.check("the soak accounts exist", bool(accounts_ok))

    def character_place(client_id):
        try:
            places = bench.entity_owner(
                bench.diag("entities"), bench._server_character(client_id)
            )
        except Exception:  # noqa: BLE001
            return None
        return places[0] if len(places) == 1 else None

    def iron(client_id):
        """(node, the iron ore on the client's character there) or None while it is not placed."""
        where = character_place(client_id)
        if where is None:
            return None
        entity = bench._server_character(client_id)
        state = bench.cluster.node(
            where[0], f"/inv-dupe-test-state?entity={entity}&client={client_id}"
        )
        return where[0], sum(
            i["amount"] for i in state.get("items") or [] if i.get("subtype") == "Iron"
        )

    # Ask the node that holds the client now: a long setup (16 clients over 220 ms) gives the balancer time to move
    # the client's partition into another region (SE-2199, t54-soak-smoke).
    home = wait_until(
        lambda: character_place(CLIENT_ID), 120, "the owner client's character"
    )[0]
    owner_identity = _identity(bench, home, CLIENT_ID)
    ore = {}
    for client_id in movers:
        node, before = wait_until(
            lambda: iron(client_id), 120, f"client {client_id}'s character"
        )
        _post(
            bench,
            node,
            f"/inv-dupe-test-add?entity={bench._server_character(client_id)}&client={client_id}"
            "&type=Ore&subtype=Iron&amount=100",
        )
        ore[client_id] = before + 100
    bench.record("ore-start", ore)

    history = (
        lambda: bench.cluster.get("/registry/handovers/history") or []
    )  # noqa: E731
    seen_transfers = {row["TransferId"] for row in history()}
    expired_before = len(_lines(bench, "gateway", r"lease expired partition="))
    fenced_before = {name: len(_lines(bench, name, FENCE)) for name in regular}
    waits_before = {
        name: len(_lines(bench, name, r"hitch ms=.*wa_wait=")) for name in regular
    }
    regions_start = (bench.cluster.get("/admin/v1/regions") or {}).get("data") or {}

    samples = {
        "sim": {name: [] for name in regular},
        "regions": [],
        "ram": [],
        "drops": [],
        "moveErrors": [],
        "payments": {"approved": 0, "refused": 0, "errors": 0},
        "grids": [],
        "gridsUnplaced": [],
    }
    present = {c: True for c in clients}
    partition_client: dict = (
        {}
    )  # partition -> the mover whose handover moved it, for the per-ingress buckets
    operator_transfers: set = set()  # transfers the operator's POST /handover started
    started = time.time()
    end = started + minutes * 60
    cycle = 0
    while time.time() < end:
        cycle_start = time.time()
        cycle += 1
        # Movers: hand each mover's partition to the next regular node.
        for slot, client_id in enumerate(movers):
            where = character_place(client_id)
            if where is None:
                continue
            partition_client[where[1]] = client_id
            if client_id not in operator_movers:
                # Play: next to a non-mover's character (its crew, maybe on another node or region), then home again.
                try:
                    if away.get(client_id) or not anchors:
                        apis[client_id].character_teleport(*spots[client_id])
                        away[client_id] = False
                    else:
                        x, y, z = spots[anchors[(cycle + slot) % len(anchors)]]
                        apis[client_id].character_teleport(x + 150 + 40 * slot, y, z)
                        away[client_id] = True
                except (
                    Exception
                ) as error:  # noqa: BLE001 - counted with the move errors
                    samples["moveErrors"].append(
                        {
                            "t": round(time.time() - started),
                            "client": client_id,
                            "error": "teleport: " + str(error)[:200],
                        }
                    )
                continue
            target = (
                regular[(regular.index(where[0]) + 1) % len(regular)]
                if where[0] in regular
                else regular[0]
            )
            known = {row["TransferId"] for row in history()}
            try:
                bench.cluster.post(
                    _handover_url(
                        bench,
                        where[1],
                        source=where[0],
                        target=target,
                        client=client_id,
                    ),
                    timeout=180,
                )
            except (
                Exception
            ) as error:  # noqa: BLE001 - counted; a busy partition is the next cycle's
                samples["moveErrors"].append(
                    {
                        "t": round(time.time() - started),
                        "client": client_id,
                        "error": str(error)[:200],
                    }
                )
            operator_transfers.update(
                row["TransferId"]
                for row in history()
                if row["TransferId"] not in known and row.get("Partition") == where[1]
            )
        # Money between the four accounts, from random regular nodes.
        for _ in range(4):
            payer, payee = rng.sample(ACCOUNTS, 2)
            try:
                answer = _post(
                    bench,
                    rng.choice(regular),
                    f"/banking-test-store-payment?payerId={payer}&payeeId={payee}"
                    f"&amount={rng.randint(1, 500)}&commit=true",
                    timeout=60,
                )
                samples["payments"][
                    "approved" if answer.get("approved") else "refused"
                ] += 1
            except Exception:  # noqa: BLE001
                samples["payments"]["errors"] += 1
        # Block placement: a small grid on a regular node.
        node = rng.choice(regular)
        try:
            # 60 blocks, owned by client 1: vanilla trash removal (BlockCountThreshold 20, 500 m from players) and the
            # cluster wreck cleanup take small or unowned grids.
            spawned = bench.cluster.node(
                node,
                f"/trash-test-spawn?x={300000 + cycle * 3000}&y=0&z=0"
                f"&builtBy={owner_identity}&owner={owner_identity}"
                "&static=true&blocks=60",
                "POST",
            )
            samples["grids"].append(spawned["grid"])
            if not wait_until(
                lambda: bench.entity_owner(bench.diag("entities"), spawned["grid"])
                or None,
                30,
                "the new grid's owner",
            ):
                samples["gridsUnplaced"].append(spawned["grid"])
        except Exception as error:  # noqa: BLE001
            samples["gridsUnplaced"].append(str(error)[:120])
        # Clients still in the game.
        for client_id in clients:
            now = in_game(bench, client_id)
            if present[client_id] and not now:
                samples["drops"].append(
                    {"t": round(time.time() - started), "client": client_id}
                )
            present[client_id] = now
        # Health, regions and RAM.
        try:
            for row in bench.diag("nodes").get("nodes", []):
                speed = ((row.get("section") or {}).get("health") or {}).get("simSpeed")
                if row.get("nodeId") in samples["sim"] and speed is not None:
                    samples["sim"][row["nodeId"]].append(speed)
        except Exception:  # noqa: BLE001
            pass
        if cycle % 2 == 0:
            data = (bench.cluster.get("/admin/v1/regions") or {}).get("data") or {}
            samples["regions"].append(
                {
                    "t": round(time.time() - started),
                    **{
                        key: data.get(key)
                        for key in (
                            "regionMoves",
                            "regionMovesWithPlayers",
                            "regionNotices",
                            "crossRegionPairs",
                            "balancingPaused",
                        )
                    },
                    "regions": [
                        {
                            k: r.get(k)
                            for k in (
                                "name",
                                "playersOnline",
                                "crossRegionPlayers",
                                "regionMovesPerHour",
                            )
                        }
                        for r in data.get("regions", [])
                    ],
                }
            )
            samples["ram"].append(
                {
                    "t": round(time.time() - started),
                    "availableGb": round(_available_gb(), 1),
                    "nodes": _rss(bench, config),
                }
            )
        if cycle % 20 == 0:
            bench.record("soak-progress", samples)
        time.sleep(max(0.0, CYCLE_SECONDS - (time.time() - cycle_start)))

    elapsed_h = (time.time() - started) / 3600
    time.sleep(6)  # the remote host's node logs reach this host through a 3 s mirror
    bench.quiesce(timeout=180)
    bench.record("soak-samples", samples)

    # Handovers during the soak, per direction.
    rows = [row for row in history() if row["TransferId"] not in seen_transfers]

    def side(name):
        return node_side.get(name, "main")

    directions: dict[str, list[float]] = {}
    by_ingress: dict[str, list[float]] = (
        {}
    )  # "<client's relay region>:<source side>-<target side>"
    by_crew: dict[str, list[float]] = (
        {}
    )  # "crew<clients aboard>:<source side>-<target side>"
    by_trigger: dict[str, list[float]] = (
        {}
    )  # "operator|automatic:<source side>-<target side>"
    failed, refused = [], []
    for row in rows:
        states = {s["State"]: s["AtMs"] for s in row.get("States") or []}
        if "released" not in states or "begun" not in states:
            # Refused before the capture (e.g. reason=registry-apply-pending): nothing moved, the next cycle retries.
            (refused if "captured" not in states else failed).append(
                {"transfer": row["TransferId"], "states": list(states)}
            )
            continue
        label = f"{side(row.get('SourceNode'))}-{side(row.get('TargetNode'))}"
        directions.setdefault(label, []).append(states["released"] - states["begun"])
        client = partition_client.get(row.get("Partition"))
        ingress = (
            ingress_of.get(clients.get(client), "home")
            if client is not None
            else "none"
        )
        by_ingress.setdefault(f"{ingress}:{label}", []).append(
            states["released"] - states["begun"]
        )
        by_crew.setdefault(f"crew{row.get('Clients', 0)}:{label}", []).append(
            states["released"] - states["begun"]
        )
        trigger = "operator" if row["TransferId"] in operator_transfers else "automatic"
        by_trigger.setdefault(f"{trigger}:{label}", []).append(
            states["released"] - states["begun"]
        )
    handovers = {
        label: {
            "n": len(v),
            "median": round(statistics.median(v), 1),
            "p95": round(_percentile(v, 0.95), 1),
        }
        for label, v in directions.items()
    }

    def stats(buckets):
        return {
            label: {
                "n": len(v),
                "median": round(statistics.median(v), 1),
                "p95": round(_percentile(v, 0.95), 1),
            }
            for label, v in sorted(buckets.items())
        }

    per_ingress, per_crew, per_trigger = (
        stats(by_ingress),
        stats(by_crew),
        stats(by_trigger),
    )
    bench.record(
        "handovers",
        {
            "perDirection": handovers,
            "perIngress": per_ingress,
            "perCrew": per_crew,
            "perTrigger": per_trigger,
            "failed": failed,
            "refused": refused,
            "total": len(rows),
        },
    )
    print("soak handovers per client ingress:", json.dumps(per_ingress))
    print("soak handovers per crew size:", json.dumps(per_crew))
    print("soak handovers per trigger:", json.dumps(per_trigger))

    expired = _lines(bench, "gateway", r"lease expired partition=")[expired_before:]
    fenced = {
        name: _lines(bench, name, FENCE)[fenced_before[name] :] for name in regular
    }
    waits = {
        name: len(_lines(bench, name, r"hitch ms=.*wa_wait=")) - waits_before[name]
        for name in regular
    }
    sim = {
        name: {
            "min": min(v) if v else None,
            "median": statistics.median(v) if v else None,
        }
        for name, v in samples["sim"].items()
    }
    regions_end = (bench.cluster.get("/admin/v1/regions") or {}).get("data") or {}
    notices = lambda d: ((d.get("regionNotices") or {}).get("sent") or 0)  # noqa: E731
    moves = lambda d: d.get("regionMoves") or 0  # noqa: E731
    # Cross-region player minutes: the regions' crossRegionPlayers, sampled every other cycle, over the sample spacing.
    cross_minutes, last_t = 0.0, 0
    for sample in samples["regions"]:
        players = sum(
            r.get("crossRegionPlayers") or 0 for r in sample.get("regions") or []
        )
        cross_minutes += players * (sample["t"] - last_t) / 60
        last_t = sample["t"]
    paused = [s["t"] for s in samples["regions"] if s.get("balancingPaused")]
    summary = {
        "minutes": round(elapsed_h * 60, 1),
        "clients": len(clients),
        "movers": len(movers),
        "throughRegionRelay": sum(1 for g in clients.values() if g),
        "handovers": handovers,
        "handoversPerIngress": per_ingress,
        "handoversPerCrew": per_crew,
        "handoversPerTrigger": per_trigger,
        "operatorMovers": len(operator_movers),
        "regionMoves": moves(regions_end) - moves(regions_start),
        "noticesSent": notices(regions_end) - notices(regions_start),
        "crossRegionPlayerMinutes": round(cross_minutes, 1),
        "balancingPausedSamples": f"{len(paused)}/{len(samples['regions'])}",
        "handoversFailed": len(failed),
        "handoversRefusedBeforeCapture": len(refused),
        "moveErrors": len(samples["moveErrors"]),
        "leaseExpiries": len(expired),
        "fenced": {k: len(v) for k, v in fenced.items()},
        "drops": samples["drops"],
        "simSpeed": sim,
        "gameThreadWaits": waits,
        "regionMovesPerHour": round(
            (moves(regions_end) - moves(regions_start)) / elapsed_h, 1
        ),
        "noticesPerHour": round(
            (notices(regions_end) - notices(regions_start)) / elapsed_h, 1
        ),
        "crossRegionPlayersEnd": {
            r.get("name"): r.get("crossRegionPlayers")
            for r in regions_end.get("regions", [])
        },
        "payments": samples["payments"],
        "grids": len(samples["grids"]),
        "gridsUnplacedAfterSpawn": samples["gridsUnplaced"],
        "ramLast": samples["ram"][-1] if samples["ram"] else None,
        "ramPeakAvailableMinGb": min(
            (s["availableGb"] for s in samples["ram"]), default=None
        ),
    }
    bench.record("soak-summary", summary)
    print("soak summary:", json.dumps(summary))

    bench.check(
        "no client dropped during the soak",
        not samples["drops"],
        json.dumps(samples["drops"][:5]),
    )
    bench.check(
        "every client is still in the game at the end",
        all(in_game(bench, c) for c in clients),
    )
    bench.check("no partition lease expired", not expired, json.dumps(expired[:3]))
    bench.check(
        "no node was fenced",
        not any(fenced.values()),
        json.dumps({k: v[:2] for k, v in fenced.items() if v}),
    )
    bench.check(
        "no handover failed after its capture", not failed, json.dumps(failed[:5])
    )
    bench.check(
        "handovers crossed between the regions",
        any(a != b for a, b in (k.split("-") for k in handovers)),
        json.dumps(handovers),
    )
    bench.check(
        "no game-thread waits on the WA", not any(waits.values()), json.dumps(waits)
    )
    # SE-2199: handover times under load, so a regression shows. The limits are what this release is designed to
    # deliver, per client ingress. A home client's main-main move pays no region link round trip, so it stays near
    # its no-delay value (188-193 ms). A client that joined through a region relay pays about five link round trips
    # inside its region (about 1.3 s at 220 ms) and about 1.6 s on main-host nodes, where its relay switch crosses
    # the link four times. Making those faster is follow-up work: SE-2265, SE-2266 and SE-2267
    # (https://tasks.cometworks.se/tasks/SE-2265). Clientless and home cross-region moves keep the same bound.
    median_ms = float(os.environ.get("SOAK_HANDOVER_MEDIAN_MS", "1700"))
    p95_ms = float(os.environ.get("SOAK_HANDOVER_P95_MS", "3000"))
    local_ms = float(os.environ.get("SOAK_LOCAL_HANDOVER_MEDIAN_MS", "400"))
    checked = {k: v for k, v in per_ingress.items() if k != "home:main-main"}
    slow = {
        k: v for k, v in checked.items() if v["median"] > median_ms or v["p95"] > p95_ms
    }
    bench.check(
        f"handovers per ingress and direction: median <= {median_ms:.0f} ms and p95 <= {p95_ms:.0f} ms",
        not slow,
        json.dumps(slow or checked),
    )
    local = per_ingress.get("home:main-main")
    bench.check(
        f"a home client's main-main handover median <= {local_ms:.0f} ms",
        local is not None and local["median"] <= local_ms,
        json.dumps(local),
    )
    total = wait_until(
        lambda: (lambda b: b if None not in b else None)(
            [_wa_balance(bench, o) for o in ACCOUNTS]
        ),
        120,
        "the soak accounts' balances",
    )
    bench.check(
        "the soak accounts still hold their total",
        sum(total) == ACCOUNT_BALANCE * len(ACCOUNTS),
        json.dumps(total),
    )
    bench.check(
        "payments went through during the soak",
        samples["payments"]["approved"] > 0,
        json.dumps(samples["payments"]),
    )
    ore_end = {c: (iron(c) or (None, None)) for c in movers}
    bench.record("ore-end", ore_end)
    bench.check(
        "every mover still carries its iron ore",
        all(ore_end[c][1] == ore[c] for c in movers),
        json.dumps({"start": ore, "end": ore_end}),
    )
    snapshot = bench.diag("entities")
    bench.record("final-entities", snapshot)
    owners = {
        grid: len(bench.entity_owner(snapshot, grid)) for grid in samples["grids"]
    }
    bench.check(
        "every spawned grid has exactly one owner",
        all(n == 1 for n in owners.values()),
        json.dumps({g: n for g, n in owners.items() if n != 1}),
    )
    bench.exercised(
        clients=len(clients), minutes=summary["minutes"], handovers=len(rows)
    )


# Two regular nodes per host (with CLUSTER_MR_REMOTE_SERVING=2), so the movers cross main-main, main-remote,
# remote-remote and remote-main in turn.
p2_region_soak.regular_nodes = 4

SCENARIOS_REGION_SOAK = {
    "P2-REGION-SOAK": (
        p2_region_soak,
        "SE-2199: two-region soak with many clients, movers, money and blocks",
        "2",
    ),
}
