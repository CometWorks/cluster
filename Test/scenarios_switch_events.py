"""SE-1881: the player events a mod gets across a login, two client node switches and a logout.

Two copies of Test/SwitchEventsFixture run on the WA and both regular nodes: P, placed everywhere, and K, placed with
``switch-events`` (a mod that wants the per-node events). Each logs the MyVisualScriptLogicProvider
PlayerConnected / PlayerDisconnected events it gets and the players it sees appear and vanish when it polls
GetPlayers. One headless client logs in, its partition moves home -> other -> home, and the client is killed (a real
logout). On a single server a mod sees one connect and one disconnect.

A phase per value of ``mods.suppressSwitchPlayerEvents`` (SWITCH_EVENTS_PHASES, default ``false,true``); ``vanilla``
leaves the config alone, for a package that does not have the key. P2-SWITCH-EVENTS prints the counts per phase,
copy and process and checks each phase against its expectation.
"""

from __future__ import annotations

import os
import re
import shutil
import time
from collections import Counter
from pathlib import Path

import bench as benchmod
from scenarios_client_relay import _online_at, _where
from scenarios_core import CLIENT_ID, _client_partition, _handover_url, _partitions
from scenarios_wa import _poll

FIXTURE = Path(__file__).resolve().parent / "SwitchEventsFixture"
PLAIN = 9991881001
KEEP = 9991881002
COPIES = (PLAIN, KEEP)
PROCESSES = ["wa-1", "node-1", "node-2"]
EVENT = re.compile(r"spe mod=(\d+) (vsl|poll)=(\w+) identity=")


def _template(bench) -> Path:
    source = Path(
        bench.cluster.config.world_template
        or benchmod.HOST.package / "examples/Cluster-Simple"
    )
    target = (
        bench.run_root.parent
        / f"{bench.run_root.name}-templates"
        / "Cluster-Simple-switch-events"
    )
    if target.exists():
        shutil.rmtree(target)
    shutil.copytree(source, target)
    items = "".join(
        f'<ModItem FriendlyName="{mod}"><Name>{mod}.sbm</Name><PublishedFileId>{mod}</PublishedFileId>'
        "<PublishedServiceName>Steam</PublishedServiceName></ModItem>"
        for mod in COPIES
    )
    for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = target / name
        new, n = re.subn(
            r"<Mods\s*/>", f"<Mods>{items}</Mods>", path.read_text(), count=1
        )
        if n != 1:
            raise AssertionError(f"{name}: no empty <Mods /> to replace")
        path.write_text(new)
    return target


def _stage(bench) -> None:
    client = bench.run_root / f"client-{CLIENT_ID}" / "home/.config/SpaceEngineers/Mods"
    for mods in [*(bench.run_root / f"{p}-data" / "Mods" for p in PROCESSES), client]:
        for mod in COPIES:
            target = mods / f"{mod}.sbm"
            shutil.rmtree(target, ignore_errors=True)
            shutil.copytree(FIXTURE, target)
            source = target / "Data/Scripts/SwitchEventsProbe/Probe.cs"
            # the game updates one session component per type name, so each copy needs its own
            source.write_text(
                source.read_text().replace(
                    "namespace SwitchEventsProbe", f"namespace SwitchEventsProbe{mod}"
                )
            )
        if mods == client:
            continue
        (mods / "cluster-mod-placement.txt").write_text(
            f"{PLAIN} everywhere\n{KEEP} everywhere switch-events\n"
        )


def _offsets(bench) -> dict[str, int]:
    return {p: (bench.run_root / f"{p}.log").stat().st_size for p in PROCESSES}


def _events(bench, since: dict[str, int]) -> Counter:
    """(copy, process, source, kind) -> count, from each process's stdout log after ``since``."""
    counts = Counter()
    for process in PROCESSES:
        with (bench.run_root / f"{process}.log").open("rb") as log:
            log.seek(since[process])
            for line in log.read().decode(errors="replace").splitlines():
                if m := EVENT.search(line):
                    counts[(int(m[1]), process, m[2], m[3])] += 1
    return counts


def expected(phase: str, home: str, other: str) -> Counter:
    """Today (and with the shim off) every switch is a disconnect on the source and a connect on the target; with it
    on, only the copy placed with switch-events still gets them. Polling sees the node-local list either way.
    """
    want = Counter()
    for mod in COPIES:
        per_node = phase != "true" or mod == KEEP
        want[(mod, home, "vsl", "connected")] = 2 if per_node else 1
        want[(mod, home, "vsl", "disconnected")] = 2 if per_node else 1
        if per_node:
            want[(mod, other, "vsl", "connected")] = 1
            want[(mod, other, "vsl", "disconnected")] = 1
        want[(mod, home, "poll", "added")] = 2
        want[(mod, home, "poll", "removed")] = 2
        want[(mod, other, "poll", "added")] = 1
        want[(mod, other, "poll", "removed")] = 1
    return want


def _phase(bench, phase: str) -> None:
    if phase != "vanilla":
        bench.cluster.handover_config({"mods.suppressSwitchPlayerEvents": phase})
    since = _offsets(bench)
    bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    home = _poll(lambda: _where(bench), 90)
    bench.check(
        f"[{phase}] the client has a partition on a regular node",
        home is not None,
        str(home),
    )
    other = "node-2" if home == "node-1" else "node-1"
    bench.check(
        f"[{phase}] every process lists the client on {home}",
        bool(_poll(lambda: _online_at(bench, home) or None, 30)),
    )
    for source, target in ((home, other), (other, home)):
        partition = _client_partition(_partitions(bench, source))
        bench.cluster.post(
            _handover_url(bench, partition, source=source, target=target), timeout=300
        )
        moved = _poll(
            lambda: (_where(bench) == target and _online_at(bench, target)) or None, 90
        )
        bench.check(
            f"[{phase}] the client moved {source} -> {target}",
            bool(moved),
            str(_where(bench)),
        )
        time.sleep(1)  # one GetPlayers poll (30 frames) on each side
    bench.kill_client(CLIENT_ID)

    # A killed Direct Transport client leaves when the Gateway times it out; the home node then removes the player.
    def gone() -> bool:
        return _events(bench, since)[(PLAIN, home, "poll", "removed")] >= 2

    left = time.monotonic()
    bench.check(
        f"[{phase}] the logout reached {home}", bool(_poll(lambda: gone() or None, 180))
    )
    listed = {}
    for process in PROCESSES:
        cleared = _poll(
            lambda: CLIENT_ID
            not in [
                p["steamId"]
                for p in bench.cluster.node(process, "/cluster/online-players")[
                    "cluster"
                ]
            ]
            or None,
            60,
        )
        listed[process] = round(time.monotonic() - left, 1) if cleared else None
    print(
        f"SWITCH-EVENTS phase={phase} seconds until the online list dropped the client: {listed}"
    )
    time.sleep(1)
    counts = _events(bench, since)
    rows = "\n".join(
        f"  copy={m} {p:7} {s}={k:12} {n}" for (m, p, s, k), n in sorted(counts.items())
    )
    print(f"SWITCH-EVENTS phase={phase} home={home} other={other}\n{rows}")
    totals = {
        f"{'keep' if m == KEEP else 'plain'} {k}": sum(
            n
            for (mm, _, s, kk), n in counts.items()
            if mm == m and s == "vsl" and kk == k
        )
        for m in COPIES
        for k in ("connected", "disconnected")
    }
    print(f"SWITCH-EVENTS phase={phase} vsl totals: {totals}")
    bench.record(
        f"events-{phase}",
        {
            "home": home,
            "other": other,
            "rows": [list(k) + [n] for k, n in sorted(counts.items())],
        },
    )
    want = expected(phase, home, other)
    wrong = {
        str(k): (counts[k], n) for k in set(want) | set(counts) if counts[k] != want[k]
    }
    bench.check(
        f"[{phase}] the events match the expectation", not wrong, str(wrong)[:600]
    )


def p2_switch_events(bench) -> None:
    """SE-1881: PlayerConnected / PlayerDisconnected across a login, two node switches and a logout."""
    bench.cluster.config.world_template = _template(bench)
    bench.cluster.kill()
    bench.cluster.prepare(wipe=True)
    _stage(bench)
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    bench.cluster.post("/automatic/pause")
    for phase in os.environ.get("SWITCH_EVENTS_PHASES", "false,true").split(","):
        _phase(bench, phase)
    bench.exercised(mods=list(COPIES))


SCENARIOS_SWITCH_EVENTS = {
    "P2-SWITCH-EVENTS": (
        p2_switch_events,
        "SE-1881: a node switch raises no player connect/disconnect to mods",
        "4",
    ),
}
