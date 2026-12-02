"""SE-1911: compare SendModMessage delivery on standalone and on a cluster, with and without the relay.

Two copies of one fixture mod listen on their own message id. node-1 sends the same sequence from
both; only the second is opted in (``relay-messages`` in the placement file). The plain copy shows
the broadcast-scope breakage (B5): node-2 and the WA see nothing. The relayed copy must arrive on
both exactly once, in order, with the standalone payloads, minus the delegate payload, which the
sender skips with one warning. The echo each handler sends in reply to the first message must not
be relayed again from a node that received it by relay."""

import re
import shutil
from pathlib import Path

# mod_staging first: its bench import puts Cli/ on sys.path for cluster
from mod_staging import command, main, run_staged

RELAYED = "9991911001"
PLAIN = "9991911002"
FIXTURE = "ModMessageRelayFixture"
LOCAL = [1, 100, 2, 3, 4, 5, 6]
# a relayed node echoes the first message locally, then gets node-1's echo by relay
REMOTE = [1, 100, 100, 3, 4, 5, 6]
RECEIPT = re.compile(r"relay_probe mod=(\d+) recv n=(\d+) seq=(-?\d+) payload=(\S*)")


def configure(world, staged):
    plain = staged / f"{PLAIN}.sbm"
    shutil.copytree(Path(__file__).parent / FIXTURE, plain)
    # the game updates one session component per type name: the copy needs a name of its own
    source = plain / "Data/Scripts/RelayProbe/Probe.cs"
    source.write_text(
        source.read_text().replace("namespace RelayProbe", "namespace RelayProbePlain")
    )
    item = (
        f'<ModItem FriendlyName="{PLAIN}"><Name>{PLAIN}.sbm</Name><PublishedFileId>{PLAIN}</PublishedFileId>'
        "<PublishedServiceName>Steam</PublishedServiceName></ModItem>"
    )
    for filename in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = world / filename
        path.write_text(path.read_text().replace("</Mods>", item + "</Mods>", 1))
    (staged / "cluster-mod-placement.txt").write_text(
        f"# SE-1911 differential: only {RELAYED} is relayed\n{RELAYED} relay-messages\n"
    )


def log_lines(bench, node):
    """Every distinct line of ``node``'s stdout and game logs: a console line is in both."""
    root = bench.cluster.config.root
    files = [
        root / f"{node}.log",
        *(root / f"{node}-data").glob("SpaceEngineersDedicated_*.log"),
    ]
    return {
        line
        for path in files
        if path.is_file()
        for line in path.read_text(errors="replace").splitlines()
    }


def receipts(lines, mod):
    """(n, seq, payload) of every receipt of ``mod``, in the order of its per-process counter.

    The same receipt is in both logs with different prefixes: the counter ``n`` identifies it.
    """
    rows = {
        int(m[2]): (int(m[2]), int(m[3]), m[4])
        for m in map(RECEIPT.search, lines)
        if m and m[1] == mod
    }
    return sorted(rows.values())


def measure(bench, roles, issuer, reference):
    cluster = bench.cluster
    command(bench, issuer, PLAIN, "send")
    cluster.wait_node_log(issuer, rf"relay_probe mod={PLAIN} sent=", 60)
    command(bench, issuer, RELAYED, "send")
    cluster.wait_node_log(issuer, rf"relay_probe mod={RELAYED} sent=", 60)
    # the relayed mod's last message is the barrier: the plain one was sent before it
    for node in roles:
        cluster.wait_node_log(node, rf"relay_probe mod={RELAYED} recv n=\d+ seq=6 ", 60)
    seen = {
        node: {mod: receipts(log_lines(bench, node), mod) for mod in (PLAIN, RELAYED)}
        for node in roles
    }
    report = {
        "seqs": {
            node: {mod: [r[1] for r in rows] for mod, rows in mods.items()}
            for node, mods in seen.items()
        },
        "result": "INCONCLUSIVE",
    }
    for node, mods in report["seqs"].items():
        print(f"{node:7} plain={mods[PLAIN]} relayed={mods[RELAYED]}")
    issued = seen[issuer]
    if any(
        rows != LOCAL for rows in ([r[1] for r in issued[m]] for m in (PLAIN, RELAYED))
    ):
        return report
    payloads = {seq: payload for _, seq, payload in issued[RELAYED]}
    report["payloads"] = payloads
    if reference is None:
        report["result"] = "PASS"
        return report
    warned = [
        line
        for line in log_lines(bench, issuer)
        if f"WARN mod_relay skip mod={RELAYED}" in line and "reason=unsupported" in line
    ]
    report["warnings"] = sorted(warned)
    others = [node for node in roles if node != issuer]
    report["b5"] = {node: seen[node][PLAIN] == [] for node in others}
    exact = {
        node: [r[1] for r in seen[node][RELAYED]] == REMOTE
        and all(payload == payloads[seq] for _, seq, payload in seen[node][RELAYED])
        for node in others
    }
    report["relayed"] = exact
    same_as_standalone = payloads == reference["payloads"]
    print(
        f"plain stays on {issuer}: {report['b5']}; relayed exactly once, in order, same payload: {exact}"
    )
    print(
        f"payloads equal standalone: {same_as_standalone}; unsupported-payload warnings: {len(warned)}"
    )
    ok = (
        all(report["b5"].values())
        and all(exact.values())
        and same_as_standalone
        and len(warned) == 1
    )
    report["result"] = "PASS" if ok else "DIFF"
    return report


def run(corpus, results):
    return run_staged(
        corpus,
        results,
        scenario="MOD-MESSAGE-RELAY",
        title="SendModMessage relay across cluster processes",
        mods=[],
        probe=RELAYED,
        fixture=FIXTURE,
        measure=measure,
        configure=configure,
    )


if __name__ == "__main__":
    main(run, __doc__)
