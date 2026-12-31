#!/usr/bin/env python3
"""Delay the cluster traffic between the rig's hosts with tc netem, and only that traffic.

On each host the egress interface towards the other host gets a ``prio`` root qdisc with one extra
band that holds ``netem delay <delay> <jitter>`` (and a ``pfifo`` under it, so jitter does not reorder
packets). flower filters send a packet into that band only when its destination is the other host's
address and one of its ports is in the cluster's node port ranges (backend UDP and control TCP of
every port slot, the Gateway control port included), or when it is an ICMP echo to the other host so
that ping can prove the delay. Everything else, ssh and rsync among it, keeps its normal path.

With a second remote host (CLUSTER_MR_REMOTE2_*) there are three pairs, each a "leg" per delayed
direction, and a device gets a band per peer. A pair whose one side has no sudo (``sudo`` "none")
gets its whole round trip on the other side's egress (see ``legs``).

Each host also runs a watchdog that deletes the qdisc once the lease file the rig refreshes is older
than ``LEASE_STALE_SECONDS``: a rig killed with SIGKILL leaves no delay behind for longer than that.

sudo is used for ``tc`` only (and reads ``tc``'s own state); every host-specific value comes from
host.env through ``rigconfig``.

Usage::

    uv run python multiregion/netem.py apply|clear|status|verify
"""

from __future__ import annotations

import json
import os
import re
import shlex
import socket
import statistics
import subprocess
import sys
import threading
from dataclasses import dataclass
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from rigconfig import RigConfig, Side, load  # noqa: E402

#: Our root qdisc's handle and the first delayed band's netem (more peers on one device: 5190:5 with 5192:, ...).
HANDLE = "5190:"
NETEM_HANDLE = "5191:"
#: The watchdog clears the delay when the rig has not refreshed its lease for this long.
LEASE_STALE_SECONDS = 600
#: A lease touched this recently by another process means a rig run holds the delay (it touches it every 60 s).
LEASE_HELD_SECONDS = 180
#: Written into the lease, so a manual apply or clear can tell a running rig's delay from its own.
OWNER = f"{socket.gethostname()}:{os.getpid()}"
SSH_BASE = ["ssh", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10"]
#: Root qdiscs a host may have before we replace it (the kernel defaults); anything else is someone's.
DEFAULT_ROOTS = ("fq_codel", "mq", "pfifo_fast", "noqueue", "fq")


#: WAN impairments on top of the delay (CLUSTER_MR_IMPAIR, SE-2199). "loss1": 1 % random loss. "burst3": about 3 % loss
#: in bursts (Gilbert-Elliott: 1 % chance to enter the bad state, 30 % to leave it, every packet lost while in it).
#: "spikes": the rig's Impairer adds 500 ms for 2 s every 30 s and stalls the link (100 % loss) for 2 s every minute.
#: MTU profiles ("mtu1380", "mtu1280") set the netns bed's veth MTU (netns-bed.sh) and leave netem alone.
LOSS = {"loss1": "loss 1%", "burst3": "loss gemodel 1% 30% 100% 0%"}


def profile() -> str:
    return os.environ.get("CLUSTER_MR_IMPAIR", "")


#: CLUSTER_MR_TUNNEL=wg (netns-bed.sh): the hosts talk over a WireGuard tunnel, so the cluster's addresses are the
#: tunnel's and netem sits under it, on the link that carries WireGuard's UDP port.
WG_PORT = int(os.environ.get("CLUSTER_MR_WG_PORT", "51820"))


def tunnel() -> bool:
    return os.environ.get("CLUSTER_MR_TUNNEL") == "wg"


def underlay(config: RigConfig, side: Side) -> str:
    """The address a side's traffic to it travels on: the tunnel's underlay in tunnel mode, else its own."""
    if not tunnel():
        return side.address
    return os.environ["CLUSTER_MR_UNDERLAY_MAIN" if side is config.main else "CLUSTER_MR_UNDERLAY_REMOTE"]


@dataclass
class Leg:
    """One delayed direction: netem on ``side``'s egress to ``peer``. ``factor`` 2 puts the pair's whole round trip
    on this one side because ``peer`` has no sudo (its egress stays undelayed)."""

    side: Side
    peer: Side
    delay_ms: int
    jitter_ms: int
    factor: int = 1


def has_tc(side: Side) -> bool:
    return side.sudo != "none"


def pairs(config: RigConfig) -> list[tuple[Side, Side, int, int]]:
    """Every pair of hosts with its one way delay and jitter: main-remote, and with a second remote host
    main-remote2 at the same delay and remote-remote2 at the pair delay."""
    out = [(config.main, config.remote, config.delay_ms, config.jitter_ms)]
    if config.remote2:
        out.append((config.main, config.remote2, config.delay_ms, config.jitter_ms))
        out.append((config.remote, config.remote2, config.pair_delay_ms, config.pair_jitter_ms))
    return out


def legs(config: RigConfig) -> list[Leg]:
    """Half the round trip on each side's egress when both have sudo, else all of it on the side that has."""
    out = []
    for a, b, delay, jitter in pairs(config):
        if not has_tc(a) and not has_tc(b):
            raise SystemExit(f"netem: neither {a.name} nor {b.name} has sudo for tc")
        if has_tc(a) and has_tc(b):
            out += [Leg(a, b, delay, jitter), Leg(b, a, delay, jitter)]
        else:
            side, peer = (a, b) if has_tc(a) else (b, a)
            out.append(Leg(side, peer, delay, jitter, factor=2))
    return out


def groups(config: RigConfig) -> list[tuple[Side, str, list[Leg]]]:
    """The legs by host and egress device: one root qdisc each, with a netem band per leg."""
    out: dict[tuple[str, str], tuple[Side, str, list[Leg]]] = {}
    for leg in legs(config):
        dev = interface(leg.side, underlay(config, leg.peer))
        out.setdefault((leg.side.name, dev), (leg.side, dev, []))[2].append(leg)
    return list(out.values())


def band(index: int) -> str:
    """The prio band of a device's index-th leg (the first one is the two-host rig's 5190:4)."""
    return f"{HANDLE}{4 + index}"


def netem_handle(index: int) -> str:
    return f"{int(NETEM_HANDLE[:-1]) + index}:"


def netem_args(leg: Leg, extra_ms: int = 0, lost: bool = False) -> str:
    """The leg's netem settings: the delay, the profile's loss, and a spike or a cut on top."""
    loss = " loss 100%" if lost else (" " + LOSS[profile()] if profile() in LOSS else "")
    return f"delay {leg.factor * (leg.delay_ms + extra_ms)}ms {leg.factor * leg.jitter_ms}ms limit 100000{loss}{rate()}"


def rate() -> str:
    """CLUSTER_MR_RATE_MBIT: the link's bandwidth in each direction, unlimited without it."""
    mbit = os.environ.get("CLUSTER_MR_RATE_MBIT")
    return f" rate {int(mbit)}mbit" if mbit else ""


def namespaced(side: Side) -> bool:
    """A side of the single-host netns bed: root in its own user namespace, no sudo, nothing outlives it."""
    return side.sudo == "ns" or side.sudo.startswith("nsenter:")


def run(side: Side, script: str, check: bool = True, timeout: float = 60) -> str:
    """A shell script as the host's sudo login (locally when it is ``local``; in the netns bed, in
    this namespace or through nsenter; as its plain login when it has none). ``sudo -n tc`` drops
    its sudo in the bed."""
    if namespaced(side):
        script = script.replace("sudo -n tc ", "tc ").replace("sudo -n ip ", "ip ")
    if side.sudo == "none":
        if "sudo -n tc " in script:
            raise RuntimeError(f"{side.name}: has no sudo for tc (sudo none)")
        argv = [*SSH_BASE, side.login, script]
    elif side.sudo in ("local", "ns"):
        argv = ["bash", "-c", script]
    elif side.sudo.startswith("nsenter:"):
        argv = ["nsenter", "-t", side.sudo.split(":", 1)[1], "-n", "-m", "--", "bash", "-c", script]
    else:
        argv = [*SSH_BASE, side.sudo, script]
    done = subprocess.run(argv, capture_output=True, text=True, timeout=timeout)
    if check and done.returncode:
        raise RuntimeError(f"{side.name}: {script[:120]} -> exit {done.returncode}: {done.stderr.strip()[-400:]}")
    return done.stdout


def interface(side: Side, peer: str) -> str:
    out = run(side, f"ip -o route get {shlex.quote(peer)}")
    match = re.search(r"\bdev (\S+)", out)
    if not match:
        raise RuntimeError(f"{side.name}: no route to {peer}: {out.strip()}")
    return match.group(1)


def root_qdisc(side: Side, dev: str) -> str:
    out = run(side, f"sudo -n tc qdisc show dev {shlex.quote(dev)} root")
    return out.strip().splitlines()[0] if out.strip() else ""


def ours(line: str) -> bool:
    return line.startswith("qdisc prio ") and f" {HANDLE} " in f" {line.split()[2]} "


def port_ranges(config: RigConfig) -> list[tuple[int, int]]:
    """Backend UDP and control TCP of every node port slot (slot 0 is the Gateway control port), and the
    region relays' link to the Registry (27216+base+k, hosts file v2 "gateways"), and the storage service on
    the main host (27316+base, SE-2282)."""
    base, slots = config.port_base, config.port_slots
    return [(28416 + base, 28416 + base + slots), (29416 + base, 29416 + base + slots), (27216 + base, 27216 + base + slots),
            (27316 + base, 27317 + base)]  # tc flower takes a range only when its ends differ


def apply_script(config: RigConfig, dev: str, group: list[Leg]) -> str:
    q = shlex.quote
    lines = [
        f"sudo -n tc qdisc replace dev {q(dev)} root handle {HANDLE} prio bands {3 + len(group)}"
        " priomap 1 2 2 2 1 2 0 0 1 1 1 1 1 1 1 1",
    ]
    for index, leg in enumerate(group):
        lines += [
            f"sudo -n tc qdisc add dev {q(dev)} parent {band(index)} handle {netem_handle(index)}"
            f" netem {netem_args(leg)}",
            f"sudo -n tc qdisc add dev {q(dev)} parent {netem_handle(index)}1 pfifo limit 100000",
        ]
        filters = ["ip_proto icmp type 8", "ip_proto icmp type 0"]
        if tunnel():  # everything between the hosts is WireGuard's UDP; ICMP to the underlay proves the delay too
            filters += [f"ip_proto udp dst_port {WG_PORT}", f"ip_proto udp src_port {WG_PORT}"]
        else:
            for low, high in port_ranges(config):
                for proto in ("tcp", "udp"):
                    filters.append(f"ip_proto {proto} dst_port {low}-{high}")
                    filters.append(f"ip_proto {proto} src_port {low}-{high}")
        for spec in filters:
            lines.append(
                f"sudo -n tc filter add dev {q(dev)} parent {HANDLE} protocol ip prio 1 flower"
                f" dst_ip {underlay(config, leg.peer)} {spec} classid {band(index)}"
            )
    return " && ".join(lines)

def watchdog_script(side: Side, dev: str, lease: str) -> str:
    """Detached: clear our qdisc once this run's lease is stale; exit when the qdisc is gone, or when the lease is gone
    or names another owner (a clear, or a newer run with its own watchdog). Without that last exit, a watchdog of the
    previous run, whose lease the clear removed, would delete the next run's qdisc (SE-2199: the first run after a
    switch between tunnel and plain mode, where the lease path changes with the address)."""
    q = shlex.quote
    loop = (
        f"while sleep 30; do"
        f" sudo -n tc qdisc show dev {q(dev)} root | grep -q 'prio {HANDLE}' || exit 0;"
        f" [ \"$(cat {q(lease)} 2>/dev/null)\" = {q(OWNER)} ] || exit 0;"
        f" age=$(( $(date +%s) - $(stat -c %Y {q(lease)}) ));"
        f" if [ $age -gt {LEASE_STALE_SECONDS} ]; then sudo -n tc qdisc del dev {q(dev)} root; exit 0; fi;"
        f" done"
    )
    return f"nohup setsid bash -c {q(loop)} >/dev/null 2>&1 < /dev/null &"


def lease_path(side: Side) -> str:
    return f"/var/tmp/cluster-netem-{side.address}.lease"


def touch_lease(config: RigConfig) -> None:
    for side in config.sides():
        if not namespaced(side) and has_tc(side):
            run(side, f"echo {shlex.quote(OWNER)} > {shlex.quote(lease_path(side))}", check=False)


def holders(config: RigConfig) -> list[str]:
    """Other processes whose fresh lease says they hold the delay now (a rig run in progress)."""
    found = []
    for side in config.sides():
        if namespaced(side) or not has_tc(side):
            continue
        lease = shlex.quote(lease_path(side))
        out = run(side, f"[ -f {lease} ] && echo $(( $(date +%s) - $(stat -c %Y {lease}) )) $(cat {lease})",
                  check=False).split()
        if len(out) >= 2 and out[0].lstrip("-").isdigit() and int(out[0]) < LEASE_HELD_SECONDS and out[1] != OWNER:
            found.append(f"{side.name}: {out[1]} ({out[0]} s ago)")
    return found


def guard(config: RigConfig) -> None:
    """Refuse to change the delay while another rig run holds it: a manual apply or clear would leave that run
    undelayed without it noticing (SE-2199, 2026-12-04)."""
    held = holders(config)
    if held:
        raise SystemExit("netem: a rig run holds the delay, refusing to change it: " + "; ".join(held))


def lost(config: RigConfig) -> list[str]:
    """The devices whose delay qdisc is gone although the run applied it."""
    return [f"{side.name} {dev}" for side, dev, _ in groups(config) if not ours(root_qdisc(side, dev))]


def apply(config: RigConfig) -> None:
    guard(config)
    for side, dev, group in groups(config):
        current = root_qdisc(side, dev)
        if current and not ours(current) and current.split()[1] not in DEFAULT_ROOTS:
            raise RuntimeError(f"{side.name} {dev}: root qdisc is not a default one, refusing to replace it: {current}")
        if ours(current):
            run(side, f"sudo -n tc qdisc del dev {shlex.quote(dev)} root")
        run(side, f"echo {shlex.quote(OWNER)} > {shlex.quote(lease_path(side))}")
        try:
            run(side, apply_script(config, dev, group))
        except Exception:
            run(side, f"sudo -n tc qdisc del dev {shlex.quote(dev)} root", check=False)
            raise
        if not namespaced(side):  # a namespace dies with the rig, its qdisc with it
            run(side, watchdog_script(side, dev, lease_path(side)))
        for leg in group:
            print(
                f"[netem] {side.name} {dev}: delay {leg.factor * leg.delay_ms}±{leg.factor * leg.jitter_ms} ms"
                + (f" (the whole round trip, {leg.peer.name} has no sudo)" if leg.factor > 1 else "")
                + (f" profile {profile()}" if profile() else "")
                + f" to {leg.peer.address}, ports "
                + ", ".join(f"{low}-{high}" for low, high in port_ranges(config))
                + " and ICMP echo"
            )


def cut_marker() -> Path:
    """Present while a scenario holds the link cut, so the spike profile does not undo the cut."""
    return Path(os.environ.get("CLUSTER_TEST_ROOT", "/var/tmp")) / "netem-cut"


def located(config: RigConfig) -> list[tuple[Leg, str, int]]:
    """Every leg with its device and its index on that device."""
    return [(leg, dev, index) for _side, dev, group in groups(config) for index, leg in enumerate(group)]


def change_script(leg: Leg, dev: str, index: int, extra_ms: int = 0, lost: bool = False) -> str:
    return (
        f"sudo -n tc qdisc change dev {shlex.quote(dev)} parent {band(index)} handle {netem_handle(index)}"
        f" netem {netem_args(leg, extra_ms, lost)}"
    )


def cut(config: RigConfig, lost: bool, host: Side | None = None) -> None:
    """Cut the delayed traffic between ``host`` (the remote host by default) and every other host (netem loss 100 %
    on each leg that touches it) or restore it. Only what the delay covers is cut: the cluster's node, control and
    region link ports and ICMP echo, never ssh or the clients' own links to their relays. Needs the delay applied."""
    host = host or config.remote
    # CLUSTER_MR_CUT=peer-down in tunnel mode: the host's WireGuard interface goes down instead (a dead tunnel peer)
    # and comes back up with its keys and addresses, so the handshake and the keepalive have to recover it.
    if tunnel() and os.environ.get("CLUSTER_MR_CUT") == "peer-down":
        run(host, f"sudo -n ip link set dev {shlex.quote(os.environ.get('CLUSTER_MR_WG_IF', 'wg0'))} "
                  + ("down" if lost else "up"))
        if lost:
            cut_marker().touch()
        else:
            cut_marker().unlink(missing_ok=True)
        return
    for leg, dev, index in located(config):
        if host.name in (leg.side.name, leg.peer.name):
            run(leg.side, change_script(leg, dev, index, lost=lost))
    if lost:
        cut_marker().touch()
    else:
        cut_marker().unlink(missing_ok=True)


def impair(config: RigConfig, extra_ms: int = 0, lost: bool = False) -> None:
    """Change every leg at once (a spike, a stall, or back to the profile)."""
    threads = [
        threading.Thread(target=run, args=(leg.side, change_script(leg, dev, index, extra_ms, lost)))
        for leg, dev, index in located(config)
    ]
    for thread in threads:
        thread.start()
    for thread in threads:
        thread.join()


def devices(config: RigConfig, side: Side) -> list[str]:
    """The side's egress devices towards every other host (one on a LAN host, one per veth in the bed)."""
    found = []
    for peer in config.sides():
        if peer is not side:
            dev = interface(side, underlay(config, peer))
            if dev not in found:
                found.append(dev)
    return found


def clear(config: RigConfig) -> bool:
    """Delete our qdisc on every host with sudo (never another root qdisc). True when all are clear."""
    guard(config)
    clean = True
    for side in config.sides():
        if not has_tc(side):
            continue
        try:
            for dev in devices(config, side):
                if ours(root_qdisc(side, dev)):
                    run(side, f"sudo -n tc qdisc del dev {shlex.quote(dev)} root")
                still = ours(root_qdisc(side, dev))
                print(f"[netem] {side.name} {dev}: " + ("STILL DELAYED" if still else "clear"))
                clean &= not still
            run(side, f"rm -f {shlex.quote(lease_path(side))}", check=False)
        except Exception as error:  # keep clearing the other hosts
            print(f"[netem] {side.name}: clearing failed: {error}")
            clean = False
    return clean


def status(config: RigConfig) -> dict:
    out = {}
    for side in config.sides():
        if not has_tc(side):
            continue
        devs = devices(config, side)
        for dev in devs:
            root = root_qdisc(side, dev)
            key = side.name if len(devs) == 1 else f"{side.name} {dev}"
            out[key] = {"dev": dev, "root": root, "delayed": ours(root)}
    return out


def ping(side: Side, peer: str, count: int = 20) -> list[float]:
    out = run(
        side,
        f"ping -n -q -c {count} -i 0.2 {shlex.quote(peer)} >/dev/null; "
        f"ping -n -c {count} -i 0.2 {shlex.quote(peer)}",
        timeout=120,
    )
    return [float(value) for value in re.findall(r"time=([\d.]+) ms", out)]


def tcp_rtt(side: Side, peer: str, port: int, count: int = 5) -> list[float]:
    """Connect times in ms from ``side`` to ``peer:port``. A closed port answers with a RST, which
    takes the same path back, so no listener is needed."""
    code = (
        "import socket,sys,time\n"
        "out=[]\n"
        "for _ in range(int(sys.argv[3])):\n"
        " s=socket.socket(); s.settimeout(5); t=time.monotonic()\n"
        " try: s.connect((sys.argv[1],int(sys.argv[2])))\n"
        " except OSError: pass\n"
        " out.append((time.monotonic()-t)*1000); s.close(); time.sleep(0.2)\n"
        "print(' '.join(f'{v:.2f}' for v in out))"
    )
    out = run(side, f"python3 -c {shlex.quote(code)} {shlex.quote(peer)} {port} {count}", timeout=60)
    return [float(value) for value in out.split()]


def summarize(values: list[float]) -> dict:
    if not values:
        return {"n": 0}
    return {
        "n": len(values),
        "min": round(min(values), 1),
        "avg": round(statistics.mean(values), 1),
        "max": round(max(values), 1),
        "med": round(statistics.median(values), 1),
        "mdev": round(statistics.pstdev(values), 1),
    }


def verify(config: RigConfig, delayed: bool, real: bool = False) -> tuple[bool, dict]:
    """Measure what the filter delays and what it must not, for every pair of hosts: ICMP and a cluster port both
    ways, and ssh (port 22), which must stay at LAN latency. With ``delayed`` False everything must be LAN latency.
    A host without sudo measures through its own login."""
    cluster_port = port_ranges(config)[1][0] + config.port_slots - 1  # a control slot nobody uses
    result, ok = {}, True
    for index, (a, b, delay, jitter) in enumerate(pairs(config)):
        rtt = 2 * delay
        low, high = rtt - 2 * jitter - 5, rtt + 2 * jitter + 25
        expected = [low, high] if delayed else [0, 20]
        for side, peer in ((a, b), (b, a)):
            measured = {
                "ping": summarize(ping(side, peer.address)),
                "tcp-cluster-port": summarize(tcp_rtt(side, peer.address, cluster_port)),
                # ssh goes to the underlay in tunnel mode: through the tunnel it is delayed like everything else.
                "tcp-ssh": summarize(tcp_rtt(side, underlay(config, peer), 22)),
            }
            for kind in ("ping", "tcp-cluster-port"):
                stats = measured[kind]
                good = (stats["n"] > 0) if real else (
                    # The median: under a loss profile one lost SYN costs a 1 s retransmit and skews the mean.
                    (stats["n"] > 0 and low <= stats["med"] <= high and stats["min"] >= low)
                    if delayed
                    else (stats["n"] > 0 and stats["avg"] < 20)
                )
                measured[kind]["pass"] = good
                ok &= good
            # A real link (--delay real) has no shaping to check: it only has to answer.
            ssh_good = measured["tcp-ssh"]["n"] > 0 and (real or measured["tcp-ssh"]["avg"] < 20)
            measured["tcp-ssh"]["pass"] = ssh_good
            ok &= ssh_good
            if index:  # the first pair's range is "expected", as with two hosts
                measured["rttRange"] = expected
            result[f"{side.name}->{peer.name}"] = measured
    low, high = 2 * config.delay_ms - 2 * config.jitter_ms - 5, 2 * config.delay_ms + 2 * config.jitter_ms + 25
    result["expected"] = {"delayed": delayed, "real": real, "rttRange": None if real else [low, high] if delayed else [0, 20]}
    return ok, result


def main(argv: list[str]) -> int:
    if not argv or argv[0] not in ("apply", "clear", "status", "verify"):
        print(__doc__)
        return 2
    config = load()
    if argv[0] == "apply":
        apply(config)
        ok, data = verify(config, delayed=True)
        print(json.dumps(data, indent=1))
        print(f"NETEM VERIFY {'PASS' if ok else 'FAIL'}")
        return 0 if ok else 1
    if argv[0] == "clear":
        return 0 if clear(config) else 1
    if argv[0] == "status":
        print(json.dumps(status(config), indent=1))
        return 0
    delayed = any(entry["delayed"] for entry in status(config).values())
    ok, data = verify(config, delayed)
    print(json.dumps(data, indent=1))
    print(f"NETEM VERIFY ({'delayed' if delayed else 'clear'}) {'PASS' if ok else 'FAIL'}")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
