# Two-host delayed rig (multi-region)

`rig.py` runs scenarios of the suite with each scenario's cluster spread over two hosts, with or
without a netem delay on the cluster traffic between them, and prints a pass/fail line per
scenario. It is the baseline tool of the multi-region work (SE-2189, SE-2190): it shows which
scenarios a WAN latency between hosts breaks.

| File | What it is |
| --- | --- |
| `rig.py` | one run: RAM check on both hosts, delay applied and measured (or measured clear), `run_suite.py` with `CLUSTER_MR=1`, delay measured and cleared, summary |
| `netem.py` | `apply`, `clear`, `status`, `verify` of the delay on both hosts |
| `remote.py` | the bench's two-host mode: the scenario's hosts file, the remote host's preparation, the log mirror |
| `rigconfig.py` | the `CLUSTER_MR_*` settings (`host.env`, see `host.env.example`) |

## Topology

The main host (the one running the suite) has the Gateway, the Registry, the World Authority, the
spares and all regular nodes but `CLUSTER_MR_REMOTE_SERVING` (default 1), which run on the remote
host. It is a hosts file v2 multi-host start (`Docs/Gateway/NodeControl.md`): one cluster-hostd per
host, nodes started over ssh with the remote login's game install and Magnetar. The clients stay on
the main host.

Before each scenario's start, the bench (with `CLUSTER_MR=1`) writes the scenario's hosts file,
copies the package, the test plugin and a seeded Magnetar plugin cache to `CLUSTER_MR_REMOTE_DIR`,
writes the server env the hosts file names, and wipes the remote run root. During the scenario it
copies the remote nodes' stdout and game logs into the local run root every 3 seconds, so checks that
read `<node>.log` see remote nodes too, and at the end it takes the remote host's logs into the
evidence (`remote-<host>/`).

`CLUSTER_TEST_ROOT` is the hosts file's `runRoot` on both hosts, so it must be a path both logins
can create, such as `/var/tmp/<name>/runs`.

## The delay

On each host the interface towards the other gets a `prio` root qdisc with a fourth band that holds
`netem delay <CLUSTER_MR_DELAY_MS>ms <CLUSTER_MR_JITTER_MS>ms` with a `pfifo` under it, so the jitter
does not reorder packets. flower filters put a packet into that band only when it goes to the other
host's address and its source or destination port is in the node port ranges (backend UDP
`28416+base` and control TCP `29416+base`, `CLUSTER_MR_PORT_SLOTS` slots each, the Gateway control
port included), or when it is an ICMP echo, so ping shows the delay. ssh, rsync and all other traffic
between the two machines is not delayed.

`verify` measures in both directions: ping, a TCP connect to an unused cluster port (a closed port
answers with a RST on the same path, so no listener is needed) and a TCP connect to ssh, which must
stay at LAN latency. A run refuses to start when the numbers do not match what it asked for. This
also catches a firewall that drops the node ports: the cluster port connect then takes 5 s.

The rig clears the delay in a `finally` and on SIGINT, SIGTERM and SIGHUP. If it dies harder, a
watchdog on each host (a detached shell started with the delay) deletes the qdisc once the lease
file `/var/tmp/cluster-netem-<address>.lease`, which the rig touches every minute, is 10 minutes
old. `clear` only ever deletes the rig's own qdisc (handle `5190:`), and `apply` refuses to replace
a root qdisc that is not a kernel default.

sudo on both hosts is used for `tc` only (`CLUSTER_MR_MAIN_SUDO`, `CLUSTER_MR_REMOTE_SUDO`).

## Reading a run

`CLUSTER_TEST_RESULTS/mr-<on|off>-<UTC time>/` holds the suite's evidence, `netem-before.json` and
`netem-after.json`, `multiregion-summary.json` and `Summary-multiregion.md`. A failed scenario gets
a cause from its first failed check or error: `rig: staged start` and `rig: node id reuse` are
scenarios the two-host mode cannot run (a multi-host start needs node control, so no start of
named nodes and no node id reuse), the rest (`timeout`, `lease`, `handover`, `hitch`,
`connection`, `other`) are worth reading in the scenario's evidence. Compare a `--delay on` run
with a `--delay off` run of the same package: a scenario that fails only with the delay is a
latency finding.
