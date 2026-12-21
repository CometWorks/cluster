# Node drain and online scaling (T-0312)

How a node leaves a running cluster, and how a new node takes load, without a stop, without content loss and
without disconnecting players. **Which** node starts or stops, and when, is node control's decision (T-0320):
per-host serving/spare targets, `remove`, `recycle`, oldest-first decreases, the drain timeout and `--now` are
described in [NodeControl.md](NodeControl.md). This page is the mechanism underneath.

## Roles

- **Registry**: decides (NodeControl.cs) and drains (NodeScaling.cs `ScaleInPass`). Its state is persisted, so a
  registry restart keeps the targets, the stop requests and the drains in progress.
- **Launcher**: one per host, runs the registry's node plan (`Cluster.actualize_step` in `Cli/cluster.py`): starts
  planned nodes, stops the ones the registry marks Kill, reports every process through the executor heartbeat.

## A new node

A new node (a refill spare, a replacement, a serving node a spare could not cover) is launched with the same
plugin folders and version set as the others: the hub snapshot of a warm node is propagated into its Magnetar
config before it starts, and its dedicated cfg comes from `CLUSTER_NODE_DEDICATED_TEMPLATE` when set. It
registers empty. A spare stays empty; a serving node receives units from placement on the next unit control pass
(see "Placement" in `Docs/GhostGrids.md`). A spare activated in place of a recycled node receives that node's units
through the drain below.

## The drain

When node control stops a node (remove, recycle, decrease) the node joins the registry's retiring set, and the unit
control loop (`ScaleInPass` and the drain in `DirectGateway.UnitControl.cs`) drains it:

1. placement grants no unit to a retiring node;
2. placement grants its units to the drain receiver: for a recycle the spare activated in its place, otherwise the
   same-region served node with the fewest units. The players aboard flip with their unit, and the Gateway sends the
   bodies standing alone there (see "Units only" in `Docs/GhostGrids.md`);
3. a retiring node closes once nothing the maintenance pause waits for is left on it (a unit it owns or is granted,
   a living body aboard or alone), no client is loading on it, no body move off it is under way, and no client whose
   body lives has its session on it (SE-2943): a body that went with its carrier's flip has a follow on its way, which
   the node may report to the Gateway only after the flip committed. A session without a living body does not hold
   the node; a world-ready client still on it switches to the receiver first (SE-1448). After 5 minutes the node
   closes all the same (SE-2913);
4. the closed node writes the final save of every unit it simulates and reports Empty (SE-2942);
5. the registry turns the node's plan slot to `Kill`; the launcher stops the process (it usually exits by itself
   first) and reports it `Gone`; the node leaves the live list and goes to the node history.

Entity and network ID ranges are per node epoch and never reused, so a stopped node leaves nothing to reclaim.
Its registry row stays (Empty), and so does its data dir until `cluster nodes prune`.

## The forced drain

A stop not finished by its deadline (default 300 s, `CLUSTER_DRAIN_TIMEOUT_SECONDS`; `--now` = at once) is
forced: the registry closes the node with a force-drain deadline of now, and the node's own close drain writes the
final save of every unit it simulates and reports Empty. A forced node is never killed while it has not drained: it
stays Stopping, with the reason in its stop's detail, until its drain or its lease ends. A unit it never builds (an
unreadable save) no longer holds it once the drain is forced.

## Capacity

A decrease is obeyed. When the measured unit work (sim-µs per second of game thread, `unitsLoadUs` of the nodes'
reports in the unit loop's last complete report pass) spread over the serving nodes that remain exceeds
`CLUSTER_SCALE_IN_MAX_THREAD_SHARE` (0.7) of a game thread per node, the answer carries a warning with the projected
load; nothing is refused.

## Legacy surface (deprecated)

`POST /registry/scale?nodes=N` / `GET /registry/scale` (GatewayAPI.md) and `cli/cluster scale` (ClusterCLI.md)
remain for one release as a shim: `nodes=N` sets the sole host's serving target (409 `multiple_hosts` with more
than one host), `force` and `retire` are ignored. `GET` keeps its fields (`target`, `revision`, `phase`,
`serving`, `starting`, `retiring`, `retired`, `spares`, `blocked`, always null now) and adds `warning`
(capacity) and `hosts[{host, serving, spares, servingActual, sparesActual}]`.

## Rotation

The regression harness rotator recycles, per host, the oldest serving node past its lifetime
(`requestedBy: rotator`): the spare takes over and a new spare refills. It never changes the counts, and it waits
while any node is Starting, Draining or Stopping.

A managed (Quasar) deployment is rotated by the Gateway itself, on `rotation.lifetimeSeconds` (default 2 h): see
"Rotation" in ManagedDeployment.md.
