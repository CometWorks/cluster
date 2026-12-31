# Two-host delayed rig (multi-region)

`rig.py` runs scenarios of the suite with each scenario's cluster spread over two hosts (or three), with or
without a netem delay on the cluster traffic between them, and prints a pass/fail line per
scenario. It is the baseline tool of the multi-region work (SE-2189, SE-2190): it shows which
scenarios a WAN latency between hosts breaks.

| File | What it is |
| --- | --- |
| `rig.py` | one run: RAM check on both hosts, delay applied and measured (or measured clear), `run_suite.py` with `CLUSTER_MR=1`, delay measured and cleared, summary |
| `netem.py` | `apply`, `clear`, `status`, `verify` of the delay on every host |
| `remote.py` | the bench's multi-host mode: the scenario's hosts file, the remote hosts' preparation, the log mirror |
| `rigconfig.py` | the `CLUSTER_MR_*` settings (`host.env`, see `host.env.example`) |
| `netns-bed.sh`, `uplink.py` | `--bed netns`: both "hosts" on this machine in unprivileged namespaces |
| `wgtunnel.py` | WireGuard keys and peer setup over netlink for the netns bed's tunnel mode (`CLUSTER_MR_TUNNEL=wg`), without the `wg` tool |

## Topology

The main host (the one running the suite) has the Gateway, the Registry, the World Authority, the
spares and all regular nodes but `CLUSTER_MR_REMOTE_SERVING` (default 1), which run on the remote
host. It is a hosts file v2 multi-host start (`Docs/Gateway/NodeControl.md`): one cluster-hostd per
host, nodes started over ssh with the remote login's game install and Magnetar. The clients stay on
the main host.

The Registry plans hosts in name order and the first serving node recovers every seed partition,
so two things keep the scenarios' layout (the fixture on `node-1`, `node-2` empty): the remote
host's name (`CLUSTER_MR_REMOTE_HOST`, a label, not its hostname) must sort after the main host's,
and the remote host starts with no serving node and is raised to its share once the main host's
nodes serve. After that the bench lists both hosts' nodes (`multiregion-nodes.json` in the
evidence), so scenarios find `node-2`'s endpoints on the remote address.

Before each scenario's start, the bench (with `CLUSTER_MR=1`) writes the scenario's hosts file,
copies the package, the test plugin and a seeded Magnetar plugin cache to `CLUSTER_MR_REMOTE_DIR`,
writes the server env the hosts file names, and wipes the remote run root. During the scenario it
copies the remote nodes' stdout and game logs into the local run root every 3 seconds, so checks that
read `<node>.log` see remote nodes too, and at the end it takes the remote host's logs into the
evidence (`remote-<host>/`).

## Three hosts

Setting `CLUSTER_MR_REMOTE2_HOST` adds a second remote host, with `_ADDRESS`, `_SUDO`, `_SSH`,
`_DIR`, `_SERVING` (default 1), `_MAGNETAR` and `_DOTNET_ROOT` as for the first. Its name must sort
after the first remote host's. It is prepared, mirrored and collected like the first one, and gets
its share of serving nodes after the first remote host's nodes serve, so node-2 stays on the first
one. With `CLUSTER_MR_REGIONS=1` it is region `west` with a direct region relay of its own, next to
`home` and `far`; `remote.region_listen(region)` gives a relay's endpoint. The hosts file has one
`network.regionLink.rttMs`, the main host's round trip to the regions. P2-REGION-JOIN then runs
three nodes and joins a client through each relay. Without the variables the rig runs two hosts
exactly as before. The WireGuard tunnel (`CLUSTER_MR_TUNNEL`) supports two hosts only.
`CLUSTER_MR_CLIENT_REGION=far` (with `CLUSTER_MR_REGIONS=1`) makes that region's relay the default join of every
client a scenario starts, so a scenario written for one host, such as P2-HND-DIES-MOVING, runs its player through
the region relay while its partition moves between the hosts.
In tunnel mode the rig adds the underlay network to `internalNetworks`. That is a test-only need:
the region relay's client bind is a Direct Transport frontend on the LAN, and the Gateway refuses a
Direct bind outside `internalNetworks`. Production keeps `internalNetworks` on the tunnel subnet,
since its Steam binds may be public.

`CLUSTER_TEST_ROOT` is the hosts file's `runRoot` on both hosts, so it must be a path both logins
can create, such as `/var/tmp/<name>/runs`.

## Two beds

`--bed hosts` (the default) uses the two machines of `host.env`. It needs ssh from this host's login
to `CLUSTER_MR_REMOTE_SSH`, sudo for `tc` on both, and firewalls that let each host reach the other's
node ports.

`--bed netns` runs both sides on this machine and needs neither sudo nor firewall changes. The rig
re-executes itself inside an unprivileged user namespace (`unshare --user --map-root-user`; the
kernel must allow it) with a network and mount namespace of its own, the "main" side. A sibling
network and mount namespace is the "remote" side. A veth pair joins them (10.219.0.1 and
10.219.0.2), and the same filtered netem sits on it. The remote side sees its own directory at the
run root's path, so the two hosts' run roots stay apart as on real hosts, and an `ssh` shim first
on PATH turns `ssh mr-remote CMD` into `nsenter` into the remote namespaces. Both sides reach the
internet (GitHub, for Magnetar and Pulsar) through `uplink.py`: a CONNECT proxy in the host's
network on a Unix socket and a relay on 127.0.0.1:3128 in each namespace, with `NO_PROXY` for the
cluster's addresses. When the run ends, every process left in either namespace is killed and the
namespaces, the veth and its qdisc go with them. The bed shares the CPU and RAM of one machine,
and the remote side shares the bench's plugin cache.

`CLUSTER_MR_BED_HOSTS=3` adds a "remote2" namespace (10.219.0.3, `ssh mr-remote2`). The three are
then joined by a bridge in the main namespace, so each has one interface towards both others, as
hosts on a LAN have. `CLUSTER_MR_BED_REMOTE2_SUDO=none` makes remote2 a host without sudo. A
three-region run in the bed, from `Test/` on any host whose `host.env` has the suite's settings and
`CLUSTER_MR_MAIN_HOST` (the bed sets every other `CLUSTER_MR_*` address and login):

```
CLUSTER_MR_BED_HOSTS=3 CLUSTER_MR_REGIONS=1 .venv/bin/python multiregion/rig.py --bed netns --delay on P2-REGION-JOIN
```

## Two builds in two regions

The scenarios of `mixed_bench.py` run here too, with node-1 at home and node-2 in the far region. `CLUSTER_PACKAGE` is
the build that runs now and `CLUSTER_MR_NEW_PACKAGE` the candidate; without the second one both sides run the first.
From `Test/`:

```sh
CLUSTER_MR_REGIONS=1 CLUSTER_MR_CLIENT_REGION=far .venv/bin/python multiregion/rig.py --bed netns --delay on \
    MIX-WA-STANDBY MIX-UNIT-ABOARD MIX-UNIT-FLIGHT
```

The client joins through the far relay. Omit `CLUSTER_MR_CLIENT_REGION` to join at home. `suite.log` has the freezes,
the time each move took and every failed command. A selection of scenarios writes `complete: false` and cannot qualify
a release for an online update: that takes the whole bench. The rig uses Direct Transport and cluster-hostd, so the
Quasar part and Steam need `scripts/deploy-octahedron/online_drill.py` in the workspace repository.

## The delay

On each host the interface towards the other gets a `prio` root qdisc with a fourth band that holds
`netem delay <CLUSTER_MR_DELAY_MS>ms <CLUSTER_MR_JITTER_MS>ms` with a `pfifo` under it, so the jitter
does not reorder packets. `CLUSTER_MR_RATE_MBIT` adds a bandwidth limit in each direction (netem `rate`); without it the
link is as fast as the machine. With three hosts every pair is delayed: the main host and each remote host
by `CLUSTER_MR_DELAY_MS`, the two remote hosts by `CLUSTER_MR_REMOTE_PAIR_DELAY_MS` ±
`CLUSTER_MR_REMOTE_PAIR_JITTER_MS` (75 ± 10 ms each way). An interface gets one band per peer. A
host with `_SUDO=none` gets no qdisc: the other side of each of its pairs carries the whole round
trip (twice the delay and jitter), and it measures through its `_SSH` login. flower filters put a packet into that band only when it goes to the other
host's address and its source or destination port is in the node port ranges (backend UDP
`28416+base` and control TCP `29416+base`, `CLUSTER_MR_PORT_SLOTS` slots each, the Gateway control
port included), or when it is an ICMP echo, so ping shows the delay. ssh, rsync and all other traffic
between the two machines is not delayed.

`verify` measures every pair in both directions: ping, a TCP connect to an unused cluster port (a closed port
answers with a RST on the same path, so no listener is needed) and a TCP connect to ssh, which must
stay at LAN latency. A run refuses to start when the numbers do not match what it asked for. This
also catches a firewall that drops the node ports: the cluster port connect then takes 5 s.

The rig clears the delay in a `finally` and on SIGINT, SIGTERM and SIGHUP. If it dies harder, a
watchdog on each host with a qdisc (a detached shell started with the delay) deletes the qdisc once the lease
file `/var/tmp/cluster-netem-<address>.lease`, which the rig touches every minute, is 10 minutes
old. `clear` only ever deletes the rig's own qdisc (handle `5190:`), and `apply` refuses to replace
a root qdisc that is not a kernel default.

sudo is used for `tc` only (`CLUSTER_MR_MAIN_SUDO`, `CLUSTER_MR_REMOTE_SUDO`, `CLUSTER_MR_REMOTE2_SUDO`).

## Reading a run

`CLUSTER_TEST_RESULTS/mr-<on|off>-<UTC time>/` holds the suite's evidence, `netem-before.json` and
`netem-after.json`, `multiregion-summary.json` and `Summary-multiregion.md`. A failed scenario gets
a cause from its first failed check or error: `rig: staged start` and `rig: node id reuse` are
scenarios the two-host mode cannot run (a multi-host start needs node control, so no start of
named nodes and no node id reuse), the rest (`timeout`, `lease`, `handover`, `hitch`,
`connection`, `other`) are worth reading in the scenario's evidence. Compare a `--delay on` run
with a `--delay off` run of the same package: a scenario that fails only with the delay is a
latency finding.
