"""SE-2162: what a client gets from server mods on each cluster process, with and without the client relay.

Two copies of Test/ClientRelayFixture run on the WA, both regular nodes and one headless client: E (placed
everywhere) and W (placed wa-only, so its session component runs on the WA alone). Each server process acts on
command files: ``all-N`` broadcasts B and pushes D to the clients that said hello to it (logic every process runs),
``one-N`` broadcasts W and sends T to the client's Steam id (logic one process runs). Burst 1 runs with the client
on its home node; then its partition moves to the other node and burst 2 runs. ``one-N`` goes to the WA and to the
regular node the client is not on.

P2-CLIENT-RELAY-RED is the cluster as it is (no ``relay-client-messages``); P2-CLIENT-RELAY opts both copies in.
Each prints a table of (copy, burst, kind, sender) -> messages received and checks it against the expectation of
that run. On a standalone server every one of those messages reaches the client exactly once.
"""

from __future__ import annotations

import os
import re
import shutil
import time
from collections import Counter
from pathlib import Path

import bench as benchmod
from scenarios_core import CLIENT_ID, _client_partition, _handover_url, _partitions
from scenarios_wa import _poll

FIXTURE = Path(__file__).resolve().parent / "ClientRelayFixture"
EVERYWHERE = 9992162001
WA_ONLY = 9992162002
COPIES = (EVERYWHERE, WA_ONLY)
PROCESSES = ["wa-1", "node-1", "node-2"]
COUNT = 5
# Optional: one Workshop mod from the corpus, staged on every process and the client and opted in like the
# fixture, to count what the relay forwards for it (CLIENT_RELAY_MOD=<id>, CLIENT_RELAY_CORPUS=<corpus folder>).
REAL_MOD = os.environ.get("CLIENT_RELAY_MOD", "")
RELAYED = re.compile(
    r"kind=to-client channel=client:(\d+) target=(\S+) delivered=(\w+)"
)
RECEIPT = re.compile(
    r"crp mod=(\d+) node=\S* recv n=(\d+) kind=(\w) from=(\S+) burst=(\d+) k=(\d+)"
)


def _template(bench) -> Path:
    source = Path(
        bench.cluster.config.world_template
        or benchmod.HOST.package / "examples/Cluster-Simple"
    )
    target = (
        bench.run_root.parent
        / f"{bench.run_root.name}-templates"
        / "Cluster-Simple-client-relay"
    )
    if target.exists():
        shutil.rmtree(target)
    shutil.copytree(source, target)
    items = "".join(
        f'<ModItem FriendlyName="{mod}"><Name>{mod}.sbm</Name><PublishedFileId>{mod}</PublishedFileId>'
        "<PublishedServiceName>Steam</PublishedServiceName></ModItem>"
        for mod in (*COPIES, *([REAL_MOD] if REAL_MOD else []))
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


def _stage(bench, relay: bool) -> None:
    flag = " relay-client-messages" if relay else ""
    placement = f"{EVERYWHERE} everywhere{flag}\n{WA_ONLY} wa-only{flag}\n"
    if REAL_MOD and relay:
        placement += f"{REAL_MOD}{flag}\n"
    servers = [bench.run_root / f"{p}-data" / "Mods" for p in PROCESSES]
    client = bench.run_root / f"client-{CLIENT_ID}" / "home/.config/SpaceEngineers/Mods"
    for mods in [*servers, client]:
        for mod in COPIES:
            target = mods / f"{mod}.sbm"
            # a fresh copy: an earlier run's command files would fire at once
            shutil.rmtree(target, ignore_errors=True)
            shutil.copytree(FIXTURE, target)
            source = target / "Data/Scripts/ClientRelayProbe/Probe.cs"
            # the game updates one session component per type name, so each copy needs its own
            source.write_text(
                source.read_text().replace(
                    "namespace ClientRelayProbe", f"namespace ClientRelayProbe{mod}"
                )
            )
        if REAL_MOD:
            from mod_staging import stage

            shutil.rmtree(mods / f"{REAL_MOD}.sbm", ignore_errors=True)
            stage(Path(os.environ["CLIENT_RELAY_CORPUS"]) / "244850" / REAL_MOD, mods)
        if mods in servers:
            (mods / "cluster-mod-placement.txt").write_text(placement)


def _command(bench, process: str, name: str, value: str = "") -> None:
    for mod in COPIES:
        path = bench.run_root / f"{process}-data/Mods/{mod}.sbm/{name}.txt"
        temp = path.with_suffix(".new")
        temp.write_text(value)
        temp.replace(path)


def _receipts(bench, since: float) -> Counter:
    """(copy, burst, kind, sender) -> messages; a receipt is in both the stdout and the game log, so it is keyed by
    its per-process counter."""
    seen = {}
    # the client folder outlives a run: only this run's logs
    for log in [
        log
        for log in bench.clients[CLIENT_ID].game_logs()
        if log.stat().st_mtime >= since
    ]:
        for line in log.read_text(errors="replace").splitlines():
            if m := RECEIPT.search(line):
                seen[(m[1], m[2])] = (int(m[1]), int(m[5]), m[3], m[4], int(m[6]))
    counts = Counter()
    keys = Counter()
    for mod, burst, kind, sender, k in seen.values():
        counts[(mod, burst, kind, sender)] += 1
        keys[(mod, burst, kind, sender, k)] += 1
    duplicates = sum(n - 1 for n in keys.values() if n > 1)
    return counts, duplicates


def _online_at(bench, node: str) -> bool:
    """Every process's cluster-wide online list puts the client on ``node``: the view the relay routes by."""
    for process in PROCESSES:
        players = bench.cluster.node(process, "/cluster/online-players")["cluster"]
        if [p["node"] for p in players if p["steamId"] == CLIENT_ID] != [node]:
            return False
    return True


def _where(bench) -> str | None:
    for node in ("node-1", "node-2"):
        if _client_partition(_partitions(bench, node)) is not None:
            return node
    return None


def expected(relay: bool, home: str, other: str) -> Counter:
    """The messages each run must deliver. Without the relay the client gets only what its node sends; with it, a
    directed message reaches the client wherever it is, and the wa-only copy's broadcasts come from the WA.
    """
    want = Counter()
    for burst, attached, away in ((1, home, other), (2, other, home)):
        e = EVERYWHERE
        want[(e, burst, "B", attached)] = COUNT
        want[(e, burst, "T", away)] = COUNT if relay else 0
        want[(e, burst, "T", "wa-1")] = COUNT if relay else 0
        # D: pushes to the clients that said hello, which is the home node only (the client says hello once)
        want[(e, burst, "D", home)] = COUNT if (relay or attached == home) else 0
        want[(WA_ONLY, burst, "B", "wa-1")] = COUNT if relay else 0
        want[(WA_ONLY, burst, "W", "wa-1")] = COUNT if relay else 0
        want[(WA_ONLY, burst, "T", "wa-1")] = COUNT if relay else 0
    return +want


def _run(bench, relay: bool) -> None:
    started = time.time()
    bench.cluster.config.world_template = _template(bench)
    bench.cluster.kill()
    bench.cluster.prepare(wipe=True)
    _stage(bench, relay)
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    bench.cluster.post("/automatic/pause")
    bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    home = _poll(lambda: _where(bench), 90)
    bench.check(
        "the client has a partition on a regular node", home is not None, str(home)
    )
    other = "node-2" if home == "node-1" else "node-1"
    hello = rf"crp mod={EVERYWHERE} node={home} hello-recv sender={CLIENT_ID}"
    bench.cluster.wait_node_log(home, hello, 120)
    for burst, attached, away in ((1, home, other), (2, other, home)):
        if burst == 2:
            partition = _client_partition(_partitions(bench, home))
            bench.cluster.post(
                _handover_url(bench, partition, source=home, target=other), timeout=300
            )
            moved = _poll(lambda: _where(bench) == other or None, 90)
            bench.check(
                f"the client's partition moved to {other}",
                bool(moved),
                str(_where(bench)),
            )
        online = _poll(lambda: _online_at(bench, attached) or None, 30)
        bench.check(f"every process lists the client on {attached}", bool(online))
        for process in PROCESSES:
            _command(bench, process, f"all-{burst}")
        for process in ("wa-1", away):
            _command(bench, process, f"one-{burst}", str(CLIENT_ID))
        # the attached node's broadcast is the barrier; relayed messages get a short drain after it
        _poll(
            lambda: _receipts(bench, started)[0][(EVERYWHERE, burst, "B", attached)]
            >= COUNT
            or None,
            60,
        )
        deadline = time.monotonic() + 8
        want = expected(relay, home, other)
        while time.monotonic() < deadline:
            counts, _ = _receipts(bench, started)
            if all(counts[key] >= n for key, n in want.items() if key[1] == burst):
                break
            time.sleep(0.5)
    time.sleep(2)  # late or duplicate deliveries
    counts, duplicates = _receipts(bench, started)
    rows = sorted(counts.items())
    table = "\n".join(
        f"copy={m} burst={b} kind={k} from={s:7} received={n}"
        for (m, b, k, s), n in rows
    )
    print(
        f"CLIENT-RELAY relay={relay} home={home} other={other}\n{table}\nduplicates={duplicates}"
    )
    bench.record(
        "receipts",
        {
            "relay": relay,
            "home": home,
            "other": other,
            "rows": [list(k) + [n] for k, n in rows],
            "duplicates": duplicates,
        },
    )
    if REAL_MOD:
        relayed, notes = Counter(), Counter()
        for process in PROCESSES:
            text = (bench.run_root / f"{process}.log").read_text(errors="replace")
            for m in RELAYED.finditer(text):
                if m[1] == REAL_MOD:
                    relayed[(process, m[2], m[3])] += 1
            notes.update(
                f"{process} {line.split('client_local ', 1)[1]}"
                for line in text.splitlines()
                if f"client_local mod={REAL_MOD} " in line
            )
        print(
            f"REAL-MOD {REAL_MOD} forwarded (from, to, delivered) -> n: {dict(relayed)}"
        )
        for note in sorted(notes):
            print(f"REAL-MOD {REAL_MOD} stayed local: {note}")
        bench.record(
            "real-mod",
            {
                "mod": REAL_MOD,
                "forwarded": [list(k) + [n] for k, n in relayed.items()],
                "local": sorted(notes),
            },
        )
    want = expected(relay, home, other)
    missing = {f"{k}": (counts[k], n) for k, n in want.items() if counts[k] != n}
    extra = {f"{k}": n for k, n in counts.items() if k not in want}
    bench.check("no message reached the client twice", duplicates == 0, str(duplicates))
    bench.check(
        "every expected message arrived exactly", not missing, str(missing)[:500]
    )
    bench.check(
        "nothing arrived that the run does not expect", not extra, str(extra)[:500]
    )
    bench.exercised(relay=relay, home=home, other=other, mods=list(COPIES))


def p2_client_relay_red(bench) -> None:
    """SE-2162 baseline: server mod messages reach only the clients attached to the sending process."""
    _run(bench, relay=False)


def p2_client_relay(bench) -> None:
    """SE-2162: with relay-client-messages a directed message reaches its client on any node, a wa-only mod's
    broadcast reaches every client, and nothing is delivered twice."""
    _run(bench, relay=True)


SCENARIOS_CLIENT_RELAY = {
    "P2-CLIENT-RELAY-RED": (
        p2_client_relay_red,
        "SE-2162: server mod messages to clients today (B5, B8)",
        "4",
    ),
    "P2-CLIENT-RELAY": (
        p2_client_relay,
        "SE-2162: relay-client-messages delivers them like a single server",
        "4",
    ),
}
