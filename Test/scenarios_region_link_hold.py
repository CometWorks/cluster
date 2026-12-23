"""SE-2330: region relay players across link cuts longer than the Gateway's 45 s dead-session grace, inside the hold.

``P2-REGION-LINK-HOLD`` needs the two-region rig with the delay on and the live hold (``CLUSTER_MR_REGIONS=1
CLUSTER_MR_REMOTE_SERVING=2 CLUSTER_MR_HOLD_SECONDS=180``). Client 1 joins through the main relay, clients 2 and 3
through the region relay; client 2 plays on node-2 (region host), client 3 on node-1 (across the link). The cut is the
same netem loss on every rig port as in P2-REGION-LINK-LOSS: the region relay's link to the Gateway is down, its clients
stay connected to it.

For a 60 s and a 150 s cut, each followed by the link's return (client 3 plays across the link: its region relay's
node link to node-1 drops in the cut and comes back, the rehearsal's frozen cross-region players):
- during the cut, past 45 s, the Gateway still lists both region relay sessions (relay ``held``);
- no "Removed the session ... not connected" and no "unknown after reconnect" for them;
- the relay's reconcile keeps both sessions (none ended on the relay, none removed);
- afterwards clients 2 and 3 are in the game and move again, and the counts stay right: 1 client on the main relay,
  2 on the region relay, one session per player (SE-2310).

Then a 60 s cut 0.3 s into a move of client 3's carrier unit to node-2: within 90 s of the return each region client
moves again or is out of the game (a clean disconnect), never in the world with nothing arriving; one that was
disconnected rejoins. Client 1 on the main relay, in the same partition, moves again; no node is declared dead or replaced; the frozen
source thaws within 45 s of the return instead of the 180 s cap; every character is in exactly one partition.

Last, client 3 (back on node-1) dies and the link is cut 0.2 s later, so its respawn exchange is in flight when its node
link drops (the rehearsal's client that sat dead after the cut). Within 90 s of the return it has respawned and moves,
or it is out of the game and rejoins; dead in the world with no respawn coming fails.

Then the same loss without luck (SE-2849): the test plugin drops the stream of one grid to client 3, as a dead link does,
and the link is cut for 60 s. The grid is pending before the cut and still pending at the return; within 60 s of it the
node has sent it again and the client has it. ``SE2849_RESEND_SECONDS`` = 0 (``control.resumeResendSeconds``) turns this
red. Before it, a 6 s and a 60 s cut with a stream that is only held back: it arrives and nothing is sent twice.
``SE2849_ONLY_RESEND`` = 1 runs this part alone. ``SE2849_DEAD`` = ``relog,relog`` instead runs a death beside such a lost
grid: the grid's removal is lost as well, and the player has to respawn all the same.

Before SE-2330 the 60 s cut ended both region sessions at 45 s and the relay dropped them on its return.
Knob: ``SE2330_CUTS`` (default ``60,150``).
"""

from __future__ import annotations

import json
import os
import threading
import time

from cluster import wait_until
from scenarios_bodyless import _suicide
from scenarios_core import _character_rows, _move_unit, _lines, _put_client_on, _unit_of
from scenarios_region_link_loss import in_game

import netem
import remote as multiregion
from rigconfig import load

CUTS = [int(s) for s in os.environ.get("SE2330_CUTS", "60,150").split(",") if s]
GRACE_S = 45
# The time after the link returns within which a held client plays again or is disconnected: the Gateway's
# not-attached watchdog (30 s) plus a reconnect and slack.
SETTLE_S = 90
REGION_CLIENTS = (2, 3)
REMOVED = r"Removed the session of client (\d+): its client connection is gone"
UNKNOWN = r"unknown after reconnect|no longer serves it"
ENDED = r"Force reconnect client|Removed the session of client|Client \d+ disconnected"
FROZEN = r"stays frozen on"
THAW_S = 45
DECLARED_DEAD = r"Declaring node-\S+ epoch \d+ dead"
RESHOWN = r"resumed client \d+ has no live character|still has no character .* reconnecting"
# A relay takes a node link for lost when a reliable packet waited this long for its acknowledgment.
LINK_TIMEOUT_S = 10
# 6 MB compressed, in parts of 1 MB: about 15 s and more at the region link's round trip.
BIG_CHARACTERS = 8_000_000
RESUMED = r"Resumed client 3 through cluster node link"
RESENT = r"pending replicable\(s\) again"
RECONCILED = r"Region relay \S+ reconciled: (\d+) session\(s\) kept, (\d+) ended on the relay, (\d+) removed"


def _after(line: str, epoch: float) -> bool:
    """Whether a Gateway log line (local HH:MM:SS) is later than ``epoch``, today."""
    try:
        clock = time.strptime(line[:8], "%H:%M:%S")
    except ValueError:
        return False
    now = time.localtime(epoch)
    stamp = time.mktime((now.tm_year, now.tm_mon, now.tm_mday, clock.tm_hour, clock.tm_min, clock.tm_sec, 0, 0, -1))
    return stamp > epoch


def _quietly(function):
    try:
        return function()
    except Exception:  # noqa: BLE001 - a timeout is a failed check below, not a crash
        return None


def _try_suicide(api) -> bool:
    try:
        _suicide(api)
        return True
    except RuntimeError:
        return False


def _resend_part(bench, config) -> None:
    """Client 3 comes to a new station whose stream is held or lost, and the link is cut."""
    seconds = os.environ.get("SE2849_RESEND_SECONDS")
    if seconds is not None:
        bench.cluster.handover_config({"control.resumeResendSeconds": seconds})
    row = _put_client_on(bench, 3, "node-1", timeout=300)
    cases = (
        # The link does not drop: nothing resumes.
        ("6 s cut with a grid still streaming", 6, False),
        # Pending at the resume, then its stream takes longer than the resend interval.
        ("60 s cut with a big grid still streaming", 60, False),
        ("60 s cut with a grid half sent", 60, True),
    )
    for index, (label, cut_s, lose) in enumerate(cases):
        x, z = 2_500_000.0 + 100_000.0 * index, 2_000_000.0
        spawn = f"/trash-test-spawn?x={x}&y=0&z={z}&static=true&owner={row.get('Identity') or 0}"
        grid = int(bench.cluster.node("node-1", spawn, "POST")["grid"])
        # Pinned, or placement unloads a station with no player near.
        _move_unit(bench, wait_until(lambda: _unit_of(bench, "node-1", grid), 60, "the station's unit"), "node-1")
        view = f"/stream-test-hold?client=3&entity={grid}"

        def state() -> dict:
            return bench.cluster.node("node-1", view)

        def pending():
            entry = state().get("grid") or {}
            return entry.get("pending") if entry.get("inView") else None

        resumed0, resent0 = (len(_lines(bench, "node-1", pattern)) for pattern in (RESUMED, RESENT))
        big = "big grid" in label
        if big:
            bench.cluster.node("node-1", f"/igc-test-add-pb?grid={grid}", "POST")
        bench.cluster.node("node-1", f"{view}&lose={int(lose)}&fill={BIG_CHARACTERS if big else 0}", "POST")
        bench.cluster.node("node-1", f"/teleport?client=3&x={x + 5}&y=0&z={z}", "POST")
        caught = _quietly(lambda: wait_until(lambda: state().get("heldSends") or None, 60, "the grid's stream"))
        time.sleep(5)
        before = pending()
        netem.cut(config, True)
        time.sleep(cut_s)
        netem.cut(config, False)
        at_return = pending()
        if cut_s > LINK_TIMEOUT_S:
            _quietly(lambda: wait_until(lambda: len(_lines(bench, "node-1", RESUMED)) > resumed0 or None, 60, "resume"))
            time.sleep(4)
        if not lose:
            bench.cluster.node("node-1", "/stream-test-release", "POST")
        released = time.time()
        arrived = _quietly(lambda: wait_until(lambda: pending() is False or None, 60, "the grid at client 3"))
        took = round(time.time() - released, 1)
        # Longer than the resend interval, so a needless second send would show.
        time.sleep(15)
        resumed, resent = (_lines(bench, "node-1", pattern) for pattern in (RESUMED, RESENT))
        resumed, resent = resumed[resumed0:], resent[resent0:]
        detail = json.dumps(
            {
                "caught": caught,
                "pending": [before, at_return, pending()],
                "arrivedAfterS": took,
                "resumed": resumed,
                "resent": resent,
            }
        )
        bench.check(f"{label}: the grid is pending before the cut and at the return", before and at_return, detail)
        bench.check(
            f"{label}: the client's link {'dropped' if cut_s > LINK_TIMEOUT_S else 'held'}",
            bool(resumed) == (cut_s > LINK_TIMEOUT_S),
            detail,
        )
        bench.check(f"{label}: client 3 has the grid within 60 s", bool(arrived), detail)
        if big:
            bench.check(f"{label}: its stream took longer than the resend interval", took > 15, detail)
        if not lose:
            bench.check(f"{label}: nothing was sent again", not resent, detail)


def _dead_part(bench, config, region_gateway, tries: str) -> None:
    """Client 3 dies next to a grid whose stream was lost, 5 s before a 60 s cut. The grid's removal is lost with the
    link as well. With the resend on, the client must respawn; with it off this only observes the respawn screen.
    ``tries``: what ends each try, a comma list of ``relog`` and ``delete`` (the grid)."""
    seconds = os.environ.get("SE2849_RESEND_SECONDS", "0")
    bench.cluster.handover_config({"control.resumeResendSeconds": seconds})
    # Shows that the probe works, before it says that a player can't move.
    bench.assert_move_probe(3, "client 3 before the tries")
    for turn, way_out in enumerate(tries.split(","), 1):
        label = f"try {turn} ({way_out})"
        row = _put_client_on(bench, 3, "node-1", timeout=300)
        x, z = 2_500_000.0 + 100_000.0 * turn, 2_000_000.0
        spawn = f"/trash-test-spawn?x={x}&y=0&z={z}&static=true&owner={row.get('Identity') or 0}"
        grid = int(bench.cluster.node("node-1", spawn, "POST")["grid"])
        _move_unit(bench, wait_until(lambda: _unit_of(bench, "node-1", grid), 60, "the station's unit"), "node-1")
        view = f"/stream-test-hold?client=3&entity={grid}"
        bench.cluster.node("node-1", f"{view}&lose=1", "POST")
        bench.cluster.node("node-1", f"/teleport?client=3&x={x + 5}&y=0&z={z}", "POST")
        wait_until(lambda: bench.cluster.node("node-1", view).get("heldSends") or None, 60, "the grid's stream")
        time.sleep(5)

        def seen() -> dict:
            body = _quietly(lambda: bench._server_character(3))
            screens = [s.get("type") for s in _quietly(lambda: bench.apis[3].list_screens()) or []]
            return {
                "grid": (_quietly(lambda: bench.cluster.node("node-1", view)) or {}).get("grid"),
                "pending": _quietly(lambda: bench.cluster.node("node-1", "/stream-test-pending?client=3")),
                "nodeBody": body,
                "nodeRow": _quietly(lambda: _character_rows(bench).get(3)),
                "screen": "MyGuiScreenMedicals" in screens,
                "respawn": {
                    k: v
                    for k, v in (_quietly(lambda: bench.apis[3].get_respawn_state()) or {}).items()
                    if k != "identityIds"
                },
                "clientBody": _quietly(lambda: bench.living_character(3)),
            }

        before = seen()
        wait_until(lambda: _try_suicide(bench.apis[3]), 90, "client 3's suicide confirmation")
        died = time.time()
        # The node drops the client's whole view 30 s after the death, and notices the cut after 30 s at the latest. The
        # 5 s make the first come first, so the grid's removal is always lost.
        time.sleep(5)
        netem.cut(config, True)
        during = []
        while time.time() < died + 65:
            answer = _quietly(lambda: bench.cluster.node("node-1", "/stream-test-pending?client=3")) or {}
            now = {
                "s": round(time.time() - died, 1),
                "grid": grid in [p["entity"] for p in answer.get("pending") or []],
            }
            now |= {k: answer.get(k) for k in ("position", "inView", "pending")}
            if not during or any(during[-1][k] != now[k] for k in now if k != "s"):
                during.append(now)
            time.sleep(1)
        netem.cut(config, False)
        returned = time.time()
        print("  [INFO]", label, json.dumps({"grid": grid, "duringTheCut": during})[:4000], flush=True)
        spawned = None
        while spawned is None and time.time() < returned + SETTLE_S:
            if _quietly(lambda: bench.wait_spawned(3, timeout=10)):
                spawned = round(time.time() - returned, 1)
        stuck = seen()
        print("  [INFO]", label, json.dumps({"before": before, "respawnedAfterS": spawned, "after": stuck}), flush=True)
        bench.check(f"{label}: the grid was pending before the death", bool((before["grid"] or {}).get("pending")))
        if seconds != "0":
            bench.check(f"{label}: the client respawned by itself", spawned is not None)
        started = time.time()
        if way_out == "delete":
            bench.cluster.node("node-1", f"/test-close-entity?entity={grid}", "POST")
            closed = _quietly(
                lambda: wait_until(
                    lambda: "MyGuiScreenMedicals" not in [s.get("type") for s in bench.apis[3].list_screens()] or None,
                    30,
                    "the respawn screen to close",
                )
            )
        else:
            bench.kill_client(3)
            bench.start_client(3, remote_port=24157 + 3, gateway=region_gateway)
            closed = _quietly(lambda: bench.wait_spawned(3))
        took = round(time.time() - started, 1)
        after = seen()
        print("  [INFO]", label, json.dumps({"out": bool(closed), "tookS": took, "after": after}), flush=True)
        _quietly(lambda: bench.assert_move_probe(3, f"client 3 after {label}"))
        # A respawn does not stop the node's 60 s check of a resumed client: keep the next death clear of it.
        time.sleep(max(0, returned + 75 - time.time()))


def p2_region_link_hold(bench) -> None:
    """SE-2330, see the module docstring."""
    hold = int(os.environ.get("CLUSTER_MR_HOLD_SECONDS", "0"))
    ready = (
        multiregion.regions()
        and multiregion.remote_share(3) == 2
        and hold >= max(CUTS) + 20
        and os.environ.get("CLUSTER_MR_DELAYED") == "1"
    )
    bench.check(
        f"runs on the two-region rig with two region nodes, a hold of at least {max(CUTS) + 20} s and the delay on",
        ready,
        json.dumps({"regions": multiregion.regions(), "hold": hold}),
    )
    if not ready:
        return
    config = load()
    bench.start_cluster()
    bench.quiesce(timeout=120)
    region_gateway = multiregion.region_listen()
    for client_id in (1, *REGION_CLIENTS):
        bench.start_client(
            client_id, remote_port=24157 + client_id, gateway=region_gateway if client_id in REGION_CLIENTS else None
        )
    for client_id in (1, *REGION_CLIENTS):
        bench.check(f"client {client_id} spawned", bool(bench.wait_spawned(client_id)))

    def place(entity):
        rows = bench.entity_owner(bench.diag("entities"), entity)
        return rows[0] if len(rows) == 1 else None

    def character_place(client_id):
        entity = bench._server_character(client_id)
        return place(entity) if entity else None

    # Client 2 plays on the region host, client 3 across the link on node-1.
    bench.cluster.post("/automatic/pause")
    # A character on foot is a body alone and rides no unit. _put_client_on gives a body that has to move a
    # carrier unit of its own (a one-block station far out).
    for client_id, node in ((2, "node-2"), (3, "node-1")):
        _put_client_on(bench, client_id, node, timeout=300)
    bench.quiesce(timeout=120)
    bench.record("characters", {c: character_place(c) for c in (1, *REGION_CLIENTS)})

    def relays() -> dict:
        answer = bench.cluster.get("/admin/v1/regions")
        rows = answer.get("data", answer).get("regions") or []
        main = next((r["relay"] for r in rows if r.get("relay") and r["relay"].get("main")), {})
        region = next((r["relay"] for r in rows if r.get("relay") and not r["relay"].get("main")), {})
        return {
            "main": main.get("clients"),
            "region": region.get("clients"),
            "regionIpc": region.get("ipc"),
            "online": {r["name"]: r.get("playersOnline") for r in rows},
        }

    def counts_right(view: dict) -> bool:
        return view["main"] == 1 and view["region"] == len(REGION_CLIENTS) and sum(view["online"].values()) == 3

    if os.environ.get("SE2849_DEAD"):
        _dead_part(bench, config, region_gateway, os.environ["SE2849_DEAD"])
        bench.exercised(holdSeconds=hold, dead=True)
        return
    if os.environ.get("SE2849_ONLY_RESEND") == "1":
        _resend_part(bench, config)
        bench.exercised(holdSeconds=hold, resend=True)
        return

    start = relays()
    bench.check(
        "before the cuts: 1 client on the main relay, 2 on the region relay", counts_right(start), json.dumps(start)
    )
    for client_id in (1, *REGION_CLIENTS):
        bench.assert_move_probe(client_id, f"client {client_id} before the cuts")

    results: dict = {}
    for cut_s in CUTS:
        label = f"{cut_s} s cut"
        removed0 = len(_lines(bench, "gateway", REMOVED))
        unknown0 = len(_lines(bench, "gateway", UNKNOWN))
        reconciled0 = len(_lines(bench, "gateway", RECONCILED))
        netem.cut(config, True)
        restore = threading.Timer(cut_s, netem.cut, args=(config, False))
        started = time.time()
        restore.start()
        try:
            time.sleep(GRACE_S + 5)
            during = relays()
        finally:
            restore.join()
            netem.cut(config, False)
        returned = time.time()
        _quietly(
            lambda: wait_until(
                lambda: len(_lines(bench, "gateway", RECONCILED)) > reconciled0 or None, 120, f"{label}: the reconcile"
            )
        )
        reconcile = _lines(bench, "gateway", RECONCILED)[reconciled0:]
        playing = {
            c: bool(_quietly(lambda c=c: wait_until(lambda: in_game(bench, c) or None, 120, f"client {c} in the game")))
            for c in REGION_CLIENTS
        }
        after = relays()
        removed = _lines(bench, "gateway", REMOVED)[removed0:]
        unknown = _lines(bench, "gateway", UNKNOWN)[unknown0:]
        results[label] = {
            "during": during,
            "after": after,
            "reconcile": reconcile,
            "removed": removed[:5],
            "unknown": unknown[:5],
            "backInS": round(time.time() - returned, 1),
            "cutS": round(returned - started, 1),
        }
        detail = json.dumps(results[label])
        bench.check(
            f"{label}: {GRACE_S + 5} s in, the Gateway still holds both region relay sessions",
            during["region"] == len(REGION_CLIENTS),
            detail,
        )
        bench.check(f"{label}: no region session was removed as not connected", not removed, detail)
        bench.check(f"{label}: the relay ended no session as unknown on its return", not unknown, detail)
        bench.check(
            f"{label}: the reconcile kept both sessions, ended none, removed none",
            any(
                f"reconciled: {len(REGION_CLIENTS)} session(s) kept, 0 ended on the relay, 0 removed" in line
                for line in reconcile
            ),
            detail,
        )
        bench.check(f"{label}: clients 2 and 3 are in the game after the return", all(playing.values()), detail)
        for client_id in REGION_CLIENTS:
            bench.assert_move_probe(client_id, f"client {client_id} after the {label}")
        bench.check(
            f"{label}: afterwards 1 client on the main relay, 2 on the region relay, one session each",
            counts_right(after),
            detail,
        )
        time.sleep(20)
    # 3. A 60 s cut 0.3 s into a move of client 3's carrier unit from node-1 to the region host (the rehearsal's
    # client mid-handover). Within the stated time after the return every region client is either playing (it moves)
    # or cleanly disconnected (out of the game); none sits in the world with nothing arriving.
    label = "60 s cut during a handover"
    removed0 = len(_lines(bench, "gateway", REMOVED))
    dead0 = len(_lines(bench, "gateway", DECLARED_DEAD))
    nodes_before = sorted(r.get("Node") for r in _quietly(lambda: bench.cluster.get("/registry/nodes")) or [])
    # Client 3 goes to node-2 and back first, so it has a carrier unit on node-1 whichever body the legs before
    # left it with.
    _quietly(lambda: wait_until(lambda: in_game(bench, 3) or None, 120, "client 3 in the game"))
    _quietly(lambda: bench.wait_spawned(3))
    for node in ("node-2", "node-1"):
        _put_client_on(bench, 3, node, timeout=300)
    where = character_place(3)
    carrier = (_character_rows(bench).get(3) or {}).get("Carrier") or 0
    bench.check(f"{label}: client 3 rides a carrier unit on node-1", bool(carrier) and (where or ("",))[0] == "node-1",
                json.dumps({"where": where, "carrier": carrier}))
    answers: dict = {"carrier": carrier}

    def hand():
        try:
            answers["ok"] = _move_unit(bench, carrier, "node-2", timeout=300)
        except Exception as error:  # noqa: BLE001 - the cut may fail it; recorded
            answers["error"] = str(error)[:300]

    worker = threading.Thread(target=hand)
    worker.start()
    time.sleep(0.3)
    netem.cut(config, True)
    time.sleep(60)
    netem.cut(config, False)
    returned = time.time()
    worker.join(320)
    outcome: dict = {}
    deadline = returned + SETTLE_S
    while time.time() < deadline and len(outcome) < len(REGION_CLIENTS):
        for c in REGION_CLIENTS:
            if c in outcome:
                continue
            if not in_game(bench, c):
                outcome[c] = {"state": "disconnected", "afterS": round(time.time() - returned, 1)}
                continue
            report = bench.move_probe(c)
            if report["ran"] and report["legs"] and all(leg["moved"] for leg in report["legs"].values()):
                outcome[c] = {"state": "playing", "afterS": round(time.time() - returned, 1)}
        time.sleep(5)
    for c in REGION_CLIENTS:
        outcome.setdefault(c, {"state": "silent", "afterS": None})
    # Client 1 (main relay) shares the partition: it must play again too, and the target must not be declared dead
    # for a probe that cannot get through (before the fix its control thread hung on the cut import's body).
    main_moved = None
    while time.time() < returned + SETTLE_S and main_moved is None:
        report = _quietly(lambda: bench.move_probe(1)) or {}
        if report.get("ran") and report.get("legs") and all(leg["moved"] for leg in report["legs"].values()):
            main_moved = round(time.time() - returned, 1)
        else:
            time.sleep(5)
    declared = _lines(bench, "gateway", DECLARED_DEAD)[dead0:]
    # The frozen source thaws once the target answers again, not after the 180 s cap; nothing is lost or doubled:
    # each client's character is in exactly one partition (character_place is None for none or several).
    frozen = [line for line in _lines(bench, "gateway", FROZEN) if _after(line, returned + THAW_S)]
    # Disconnected clients rejoin below; their bodies are checked by the rejoin.
    playing = [1, *(c for c, o in outcome.items() if o["state"] == "playing")]
    places = {
        c: _quietly(lambda c=c: wait_until(lambda: character_place(c), 60, f"client {c}'s character")) for c in playing
    }
    nodes_after = sorted(r.get("Node") for r in _quietly(lambda: bench.cluster.get("/registry/nodes")) or [])
    results[label] = {
        "handover": answers,
        "from": where,
        "outcome": outcome,
        "removed": _lines(bench, "gateway", REMOVED)[removed0:][:5],
        "forced": _lines(bench, "gateway", r"Force reconnect client|not attached .* after region relay")[-5:],
        "client1MovedAfterS": main_moved,
        "declaredDead": declared[:3],
        "frozenAfterThaw": frozen[:3],
        "places": places,
        "nodes": [nodes_before, nodes_after],
    }
    detail = json.dumps(results[label])
    bench.check(
        f"{label}: within {SETTLE_S} s of the return every region client plays again or is cleanly disconnected "
        f"({ {c: o['state'] for c, o in outcome.items()} })",
        all(o["state"] in ("playing", "disconnected") for o in outcome.values()),
        detail,
    )
    bench.check(f"{label}: client 1 (main relay) moves again within {SETTLE_S} s", main_moved is not None, detail)
    bench.check(f"{label}: no node was declared dead", not declared, detail)
    bench.check(f"{label}: the node set is unchanged", nodes_before == nodes_after, detail)
    bench.check(f"{label}: the frozen source thawed within {THAW_S} s of the return", not frozen, detail)
    bench.check(f"{label}: every playing client's character is in exactly one partition", all(places.values()), detail)
    for c, o in outcome.items():
        if o["state"] == "disconnected":
            bench.kill_client(c)
            bench.start_client(c, remote_port=24157 + c, gateway=region_gateway)
            bench.check(
                f"{label}: client {c}, disconnected, rejoins through the region relay", bool(bench.wait_spawned(c))
            )

    # 4. Client 3 across the link dies just before a 60 s cut: the respawn exchange is in flight when its node link
    # drops. The node shows the respawn screen again on the resume, or reconnects the client when that doesn't help.
    label = "60 s cut just after a death"
    _quietly(lambda: wait_until(lambda: in_game(bench, 3) or None, 120, "client 3 in the game"))
    _quietly(lambda: bench.wait_spawned(3))
    _put_client_on(bench, 3, "node-1", timeout=300)
    reshown0 = len(_lines(bench, "node-1", RESHOWN))
    ended0 = len(_lines(bench, "gateway", ENDED))
    # A client that joined a second ago ignores the suicide key for a while; _suicide gives up after 12 s.
    wait_until(lambda: _try_suicide(bench.apis[3]), 90, "client 3's suicide confirmation")
    time.sleep(0.2)
    netem.cut(config, True)
    time.sleep(60)
    netem.cut(config, False)
    returned = time.time()
    state, after_s = "dead", None
    while time.time() < returned + SETTLE_S:
        # Dead and still connected reads like disconnected to in_game (no living character): ask the Gateway.
        if _quietly(lambda: bench.wait_spawned(3, timeout=10)) and bench.living_character(3) is not None:
            state = "respawned"
        elif len(_lines(bench, "gateway", ENDED)) > ended0:
            state = "disconnected"
        if state != "dead":
            after_s = round(time.time() - returned, 1)
            break
        time.sleep(5)
    results[label] = {
        "state": state,
        "afterS": after_s,
        "node": _lines(bench, "node-1", RESHOWN)[reshown0:][:5],
        "gateway": _lines(bench, "gateway", ENDED)[ended0:][:5],
    }
    detail = json.dumps(results[label])
    bench.check(
        f"{label}: within {SETTLE_S} s of the return client 3 has respawned or is cleanly disconnected ({state})",
        state in ("respawned", "disconnected"),
        detail,
    )
    if state == "respawned":
        bench.assert_move_probe(3, f"client 3 after the {label}")
    elif state == "disconnected":
        bench.kill_client(3)
        bench.start_client(3, remote_port=24157 + 3, gateway=region_gateway)
        bench.check(f"{label}: client 3 rejoins through the region relay", bool(bench.wait_spawned(3)))

    # 5. A grid half sent at a cut arrives after the return, and nothing is sent twice when nothing was lost.
    _quietly(lambda: wait_until(lambda: in_game(bench, 3) or None, 120, "client 3 in the game"))
    _resend_part(bench, config)

    bench.record("link-hold", results)
    bench.exercised(holdSeconds=hold, cuts=CUTS)


p2_region_link_hold.regular_nodes = 3

SCENARIOS_REGION_LINK_HOLD = {
    "P2-REGION-LINK-HOLD": (
        p2_region_link_hold,
        "SE-2330: region relay players through 60 s and 150 s cuts inside the hold, one with a handover in flight, one just after a death",
        "2",
    ),
}
