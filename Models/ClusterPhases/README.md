# ClusterPhases model

`ClusterPhases.tla` models the cluster as a whole: its phases (Bootstrapping, Serving, Draining,
Down), the warm and the recovery start, the graceful and the emergency stop with the clean-shutdown
marker, and what a restarted Gateway finds. The Registry state exists twice in the model: in the
Gateway's memory and as of the last flush, so a killed Gateway comes back with whatever the flush
loop had written. Nodes are reduced to their Registry row and the copies they hold, a handover to
Begin, Commit and Release.

The node lifecycle with leases and zombies is the NodeLifecycle model (SE-2316), the save catalog is
SE-2317, the inside of a handover is the [Handover](../Handover/README.md) model. Quasar's reconciler
and its clean-Down proof are SE-2324; [What SE-2324 builds on](#what-se-2324-builds-on) lists the
interface.

On `main` without a Gateway kill every property holds, for a managed and for a plain Gateway. With
one kill inside the 60 s flush interval the model finds three defects, listed under
[Findings](#findings); all properties hold again when ownership changes are commit points.

## Sources

- `clustering-plan/Plan/Orchestration.md` §3.1 (phases), §5.3 (warm and recovery start), §8.1 to §8.3
  (graceful stop, marker, emergency stop), §9.5 (Gateway restart), §9.7, §9.10
- `Docs/Gateway/StateDurability.md`, `Docs/Gateway/ManagedDeployment.md`
- `ClusterRegistry/GatewayRegistry.cs`: the constructor (marker consumed), `RegisterNode`,
  `Heartbeat`, `ClaimPartition`, `MarkEmpty`, `ExpireLeases`, `BeginShutdown`, `ShutdownReady`,
  `CompleteShutdown`, `CompleteStrandedShutdown`, `ShutdownDirtyState`, `ShutdownSave`,
  `IsWarmShutdown`, `AdmissionOpen`, `Persist`, `Flush`, `FlushAndHold`, `FlushState`
- `ClusterRegistry/ManagedDeployment.cs`: `InitializeManagedDeployment`, `FenceManagedIncarnations`,
  `AdvanceManagedReadiness`
- `ClusterRegistry/DirectGateway.cs`: `ShutdownCluster`, the SIGTERM handler, the heartbeat route
  (`PartitionsOwnedBy` in the reply), `ReconcileHandovers`, `DecideReconciliation`
- `Shared/Cluster/PartitionPersistence.cs`: `RegistryLoop` (the heartbeat reply drops partitions the
  Registry does not list; a 409 fences the node), `FenceForRejection`
- [SE-208](https://tasks.cometworks.se/tasks/SE-208) and
  [SE-209](https://tasks.cometworks.se/tasks/SE-209), the two clean-Down proof defects found in Quasar

Where the documents and the code differ, the model follows the code (`main` at `12466a7`):

| Document | Code |
| --- | --- |
| Orchestration §3.1: Degraded is a phase | `RegistryState.Phase` is never Degraded. `Lifecycle()` reports Degraded when the phase is Serving and `DegradedReasons()` is not empty. The model has no Degraded |
| §3.1: clients are rejected while Bootstrapping | A managed Gateway does (`AdmissionOpen`: Serving, plus a ready World Authority and regular node). A plain Gateway admits in every phase but Draining and Down, Bootstrapping included (`UnmanagedAdmitsBoot.cfg`) |
| §3.1: Bootstrapping ends when the World Authority and `minReadyNodes` are ready | Managed: when every slot's node is registered, Active and proven ready. Plain: at the first registration of any node |
| §3.1: "Down: Gateway may exit" | The Gateway stays up after Down until its host stops it, and still writes (`FlushState` checkpoints while Down) |
| §5.3: a recovery start bumps generations on first load and reconciles save manifests from every joining node's disk | A plain recovery start changes nothing but `Startup`. A managed one (`CLUSTER_START_RECOVERY`) fences every node, releases every row at generation + 1 and aborts open handovers. Saves the catalogue lost come back only through the late-save report (T-0347, SE-2317) |
| §8.1: nodes are saved in place, then terminated; no drain | A stop closes every node (`BeginShutdown`); each node registers a Final per partition, releases the row and reports Empty |
| §8.2: the marker is omitted or carries `dirty` | Always written, with the dirty list. `IsWarmShutdown` also compares the manifest with the catalogue again at the start |
| §8.3: emergency stop saves best effort for 30 s, then kills | `ShutdownCluster(emergency)` sets the force-drain deadline to now, waits for `ShutdownReady` up to the request's timeout and completes with `allowDirty` |
| §9.5: "a Gateway restart is a client-only event"; split-brain "impossible by construction" | Holds only for what was flushed. The Registry writes every 60 s (`PersistInterval`), so a killed Gateway returns up to a minute behind its nodes: findings F1 to F3 |
| §9.5: nodes re-register after a Gateway restart with their partitions and generations, and the Registry reconciles claims | No rejoin. A node keeps heartbeating with its epoch. The Registry trusts its own rows; the node closes what the reply does not list, and a node whose row has another epoch discards everything and exits |
| §9.5: handovers in flight time out on both nodes | No timer on the nodes (see the Handover model). `ReconcileHandovers` settles the records the restarted Registry still has |

## Actors and state

| Model | Meaning | Document | Code |
| --- | --- | --- | --- |
| `reg`, `disk` | Registry state in memory and as of the last flush; both have the fields below | StateDurability.md | `GatewayRegistry._state`, `RegistryStore` |
| `.phase` | Boot (Bootstrapping), Serving, Draining, Down | Orchestration §3.1 | `RegistryState.Phase` |
| `.startup` | Warm or Recovery, decided at the start | §5.3 | `RegistryState.Startup` |
| `.marker` | none, clean, or dirty (a marker whose dirty list is not empty) | §8.2 | `RegistryState.CleanShutdown`, `ShutdownMarker.Dirty` |
| `.sgen` | Start generation of the managed deployment the Registry runs | ManagedDeployment.md | `ManagedDeployment.StartGeneration` |
| `.node[n]` | Node row: None, Active, Closed, Empty, Dead, and its epoch | §3.2 | `NodeRegistration` |
| `.shut` | Nodes the stop waits for | §8.1 | `RegistryState.ShutdownNodes` |
| `.owner[p]` | Ownership row: node, epoch, generation | §3.3 | `PartitionOwnership` |
| `.save[p]` | Newest catalogued save: content version, Final or not | Persistence | `NewestCatalogued`, `SaveKind.Final` |
| `.hand[p]` | Open handover record: Begun or Committed, source and target with epochs, source generation | Partitioning §6.2 | `HandoverRecord` |
| `gwUp`, `flow`, `hb` | Gateway process; handovers it is driving; nodes heard since it started | §9.5 | process, `FencedClientlessHandover` locals, `_expiryHoldUntil`, `ManagedProofs` |
| `up`, `nep`, `hung` | Node process, the epoch it registered with, not answering | §4.1, §9.2 | node process, `m_nodeEpoch` |
| `live`, `ver`, `frozen` | Generation and content version of a node's copy of a partition; frozen by a capture | Partitioning §3.1 | `m_owned`, the entities, `Transfer.Captured` |
| `goal` | on, off (graceful stop wanted), kill (emergency stop wanted) | §8.1, §8.3 | Quasar's goal state, `cluster stop [--emergency]` |
| `hostGen`, `hostRecover` | Start generation and recovery flag the Host starts the Gateway with | ManagedDeployment.md | `CLUSTER_START_GENERATION`, `CLUSTER_START_RECOVERY` |
| `cnt` | Budgets used: Gateway kills, node crashes, hangs, stops, starts, handovers | | |
| `topVer`, `granted`, `crashLost`, `killLost`, `warmOK`, `cleanDown` | History for the properties | | |

The content version stands for the partition's progress: `Simulate` raises it, a save records it,
a recovery load starts from the catalogued one. A partition "lost progress" when the only copy
ahead of the catalogue was destroyed.

## Actions

| Action | Meaning | Code |
| --- | --- | --- |
| `NodeStart`, `NodeRegister` | The executor spawns a wanted node; it registers with the next epoch. A plain Gateway turns Serving here | `NodePlan`, `RegisterNode` |
| `ManagedServing` | Every slot's node is registered, Active and heard: Serving | `AdvanceManagedReadiness` |
| `Heartbeat` | Fenced (other epoch, or Dead): the node discards everything and exits. Else it closes the partitions the reply does not list | `Heartbeat`, `PartitionsOwnedBy`, `RegistryLoop` |
| `Claim` | A node claims an unowned row, or one whose owner is gone, at generation + 1 and loads the newest catalogued save | `ClaimPartition` |
| `Simulate`, `Save` | Progress; a periodic save of the owner | `RegisterSave` |
| `DrainFinal`, `MarkEmpty` | A Closed node registers a partition's Final and releases the row; with nothing left it reports Empty and exits | `RegisterSave`, `ReleasePartition`, `MarkEmpty` |
| `NodeCrash`, `NodeHang`, `ForceKill` | Failures; the executor kills a hung node or a draining one at its deadline | `PlanKillOfHungNode`, `ForceDrainAt` |
| `Expire`, `PartitionExpire` | A gone incarnation turns Dead and its rows are released; a row its live owner does not report is released | `ExpireLeases` |
| `HBegin`, `HCommit`, `HRelease`, `HAbort` | Handover: record and frozen source; row to the target and its copy live; source drops its copy; abort once the commit cannot happen | `Begin`, `Activate`, `Commit`, `FinalizeReconciliation`, `Abort` |
| `Reconcile` | A record no flow drives, after a restart: abort, complete or give up | `ReconcileHandover`, `DecideReconciliation` |
| `RequestStop`, `BeginShutdown`, `CompleteShutdown` | Stop wanted; Draining, every node Closed; marker and Down, written at once | `ShutdownCluster`, `BeginShutdown`, `CompleteShutdown`, `CompleteStrandedShutdown` |
| `Flush` | The flush loop writes the state. With the process exit that follows it is a SIGTERM | `FlushDue`, `Flush`, `FlushAndHold` |
| `GatewayKill` | SIGKILL, crash or power loss: memory is replaced by the flushed state | Orchestration §9.5 |
| `GatewayExit` | The host stops a Down Gateway | |
| `GatewayStart` | Start on the flushed state: a plain Gateway consumes the marker and decides Warm or Recovery; a managed one keeps everything on the same generation (respawn), consumes the marker for a new one, or fences the fleet for a recovery | the constructor, `InitializeManagedDeployment` |
| `HostStart`, `HostRecover` | The cluster is started again (managed: new generation); after a refused generation the Host stops every node and authorizes a recovery start | Quasar, `CLUSTER_START_RECOVERY` |

## Simplifications and assumptions

- No World Authority, no global save and no voxel journal: the marker's `global` and `voxel:` dirty
  entries and `StandingGlobalSave` are left out. The marker is none, clean or dirty.
- One newest save per partition. Lineage, replicas, retirement, offline partitions and the late-save
  hold (T-0347) are the save catalog model's.
- A node's lease lapses only once that incarnation has stopped or was fenced; a hung node is killed
  before it is declared Dead. Zombies are the NodeLifecycle model's.
- After a Gateway start nothing expires until every node that answers has heartbeated once (`hb`).
  The code holds expiry for one lease period (`_expiryHoldUntil`, 10 s) and nodes heartbeat every
  second. A recovery claim of an unowned row is not held by this, in the code or in the model.
- Claim and load are one step, and so are a drain Final and its release, and the Registry's Commit
  and the target's commit. The steps in between are the Handover model's.
- `Reconcile` of a Committed record releases the source. `main` thaws it when the target is lost
  ([SE-2327](https://tasks.cometworks.se/tasks/SE-2327)); the model assumes that fix.
- A restarted node of a managed deployment replaces its old incarnation at once
  (`ReplaceRestartedIncarnation`); in the model the old epoch's rows are simply claimable.
- A recovery start needs every node stopped. The Host does that in `HostRecover`; that it really
  has is Quasar's stopped-fleet proof (SE-2324).
- Not modeled: clients beyond admission, executors, hot spares, managed rolls, restore
  authorization, provenance stamp, persistence faults.

## Switches

| Constant | `main` | Other value |
| --- | --- | --- |
| `Managed` | both exist | `TRUE`: managed deployment (Quasar). `FALSE`: plain Gateway, as the rigs and `cluster` CLI start it |
| `FlushOwnership` | `FALSE` | `TRUE`: proposed fix of F1 to F3. A claim, a release, a handover Begin and Commit are written before they are answered |
| `DirtyCheck` | `TRUE` | `FALSE`: a marker with dirty entries counts as clean, the cluster-side form of SE-209 |
| `RespawnKeepsState` | `TRUE` | `FALSE`: a respawn on the same start generation consumes the marker, the cluster-side form of SE-208 |

The last two are fixed defects, so their `main` value is `TRUE`; the configurations with `FALSE`
show that the model catches them. Both tickets were Quasar defects (its catalog cleared the proof on
activation; its proof ignored the dirty list). The model has no Quasar, so each is reproduced where
the Registry makes the matching decision. The Quasar side is SE-2324.

## Properties

| | Property | Promise |
| --- | --- | --- |
| S1 | `OneSimulating` | At most one node simulates a partition |
| S2 | `GenerationUnique` | A generation of a partition is granted once |
| S3 | `MarkerOnlyWhenDown` | The marker exists only with phase Down |
| S4 | `CleanMeansStopped` | Behind a clean marker no copy is live or frozen and no handover is open |
| S4b | `CleanMeansNoHandover` | Behind a clean marker no handover record is open. Does not hold, see Findings |
| S5 | `CleanStopSavesAll` | A clean stop loses nothing: the catalogue holds every partition's newest content, except what a crash or a kill destroyed before |
| S6 | `WarmNeedsCleanMarker` | A warm start is taken only from a clean marker on a Down cluster |
| S7 | `ProofKept` | Managed: a clean Down stays on disk until a new start generation consumes it |
| S8 | `KillLosesNothing` | A Gateway kill makes no node discard content newer than the catalogue |
| S8b | `KillKeepsCatalogue` | A Gateway kill loses no save row whose content no node holds any more |
| S9 | `ReplayStable` | Starting twice on the same flushed state gives the same Registry state |
| S10 | `AdmitOnlyServing` | Clients are admitted only in phase Serving (Degraded is Serving with reasons) |
| L1 | `StopReachesDown` | A wanted stop reaches Down |
| L2 | `StartReachesServing` | A wanted cluster reaches Serving |
| L3 | `Unfreezes` | A frozen copy is thawed, released or closed |
| L4 | `Recovers` | A partition of a wanted cluster is simulated again |

Liveness is checked under `FairSpec`: registration, heartbeats, claims, drains, expiry, the forced
kill, the handover flow and reconciliation, the stop's steps and the Gateway's respawn keep running.
Crashes, hangs, Gateway kills, stop and start requests, new handovers, simulation and periodic saves
carry no fairness.

## Runs

2026-12-05, sirius (Linux), TLC 2.19 (tla2tools v1.7.4), 8 workers, 8 GB heap. Two nodes, one
partition, `MaxVersion` 1 in every run. Bounds are `MaxKills`, `MaxNodeCrashes`, `MaxHangs`,
`MaxStops`, `MaxStarts`, `MaxHandovers`. The 21 CI runs take about 60 s together; the rows not marked
CI are the manual runs.

| Configuration | Variant | Bounds | Checks | Result | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- | --- | --- |
| `Main.cfg` (CI) | managed | 0, 1, 0, 1, 1, 1 | 11 properties | pass | 4,146,350, 1,213,342 | 6 s |
| `MainKill.cfg` (CI) | managed | 1, 0, 0, 1, 1, 1 | 5 properties | pass | 4,086,212, 1,197,922 | 6 s |
| `MainKillTwoCopies.cfg` (CI) | managed | 1, 0, 0, 0, 0, 0 | OneSimulating | violated, as expected | 781, 379 | 0 s |
| `MainKillGeneration.cfg` (CI) | managed | 1, 0, 0, 0, 0, 0 | GenerationUnique | violated, as expected | 629, 318 | 1 s |
| `MainKillRollback.cfg` (CI) | managed | 1, 0, 0, 0, 0, 1 | KillLosesNothing | violated, as expected | 380, 237 | 0 s |
| `MainKillFrozen.cfg` (CI) | managed | 1, 0, 0, 0, 0, 1 | Unfreezes | violated, as expected | 33,839, 12,958 | 1 s |
| `MainLive.cfg` (CI) | managed | 0, 1, 0, 1, 0, 0 | 4 properties | pass | 544,317, 140,310 | 11 s |
| `Fixed.cfg` (CI) | managed, `FlushOwnership` | 1, 0, 0, 1, 1, 1 | 9 properties | pass | 298,836, 103,289 | 1 s |
| `FixedLive.cfg` (CI) | managed, `FlushOwnership` | 1, 0, 0, 1, 0, 1 | 4 properties | pass | 324,070, 89,161 | 7 s |
| `NoDirtyCheck.cfg` (CI) | managed, `DirtyCheck` off | 0, 0, 1, 1, 1, 0 | WarmNeedsCleanMarker | violated, as expected | 5,917, 2,604 | 1 s |
| `RespawnClears.cfg` (CI) | managed, `RespawnKeepsState` off | 0, 0, 0, 1, 1, 0 | ProofKept | violated, as expected | 622, 326 | 1 s |
| `Unmanaged.cfg` (CI) | plain | 0, 1, 0, 1, 1, 0 | 8 properties | pass | 1,271,385, 376,169 | 2 s |
| `UnmanagedAdmitsBoot.cfg` (CI) | plain | 0, 0, 0, 0, 0, 0 | AdmitOnlyServing | violated, as expected | violated in the initial state | 0 s |
| `UnmanagedReplay.cfg` (CI) | plain | 0, 0, 0, 1, 1, 0 | ReplayStable | violated, as expected | 141, 87 | 1 s |
| `UnmanagedRespawnBoot.cfg` (CI) | plain | 1, 0, 0, 0, 0, 0 | StartReachesServing | violated, as expected | 5,393, 2,141 | 1 s |
| `MainOpenHandover.cfg` (CI) | managed | 0, 1, 1, 1, 1, 1 | CleanMeansNoHandover | violated, as expected | 181,365, 69,122 | 1 s |
| `MainKillCleanRunning.cfg` (CI) | managed | 1, 0, 0, 1, 1, 1 | CleanMeansStopped | violated, as expected | 2,968, 1,472 | 1 s |
| `MainKillFinal.cfg` (CI) | managed | 1, 0, 0, 1, 1, 1 | KillKeepsCatalogue | violated, as expected | 2,291, 1,153 | 0 s |
| `FixedKill.cfg` (CI) | managed, `FlushOwnership` | 1, 0, 0, 0, 0, 1 | 11 properties | pass | 1,695, 681 | 1 s |
| `UnmanagedKill.cfg` (CI) | plain | 1, 0, 0, 1, 1, 1 | MarkerOnlyWhenDown, WarmNeedsCleanMarker | pass | 14,008,791, 3,952,329 | 15 s |
| `MainLiveRestart.cfg` (CI) | managed | 0, 0, 0, 1, 1, 0 | 4 properties | pass | 38,496, 13,278 | 2 s |
| `MainLarge.cfg` | managed | 0, 1, 1, 1, 1, 1 | 11 properties | pass | 84,130,862, 23,413,795 | 95 s |
| `FixedLarge.cfg` | managed, `FlushOwnership` | 1, 1, 1, 1, 1, 1 | 9 properties | pass | 148,004,495, 45,985,743 | 176 s |
| `UnmanagedLarge.cfg` | plain | 0, 1, 1, 1, 1, 1 | 8 properties | pass | 136,876,286, 37,382,977 | 143 s |
| `MainLiveLarge.cfg` | managed | 0, 1, 0, 1, 0, 1 | 4 properties | pass | 4,813,925, 1,121,940 | 88 s |

The runs that list a number of properties check these:

- `Main.cfg`, `MainLarge.cfg`, `FixedKill.cfg`: S1 to S10 with S8b, without S4b.
- `Fixed.cfg`, `FixedLarge.cfg`: the same without S8 and S8b (see Findings).
- `MainKill.cfg`: S3, S6, S7, S9, S10, the properties a kill leaves standing on `main`.
- `Unmanaged.cfg`, `UnmanagedLarge.cfg`: S1 to S6, S8, S8b. `UnmanagedKill.cfg`: S3 and S6.
- `MainLive.cfg`, `MainLiveLarge.cfg`, `MainLiveRestart.cfg`, `FixedLive.cfg`: L1 to L4.

Safety configurations use node symmetry; the liveness ones do not.

## Findings

### What a Gateway kill inside the flush window leads to

The Registry flushes every 60 s. `CompleteShutdown`, a managed start and a consumed marker are
commit points; a registration, a claim, a release, a lease expiry, a handover Begin and Commit and
a save row are not. A killed Gateway therefore restarts on a Registry up to a minute behind its
nodes. StateDurability.md accepts a rollback of about a minute per partition. The model gives these
outcomes for a partition, by what was in the lost window:

| Lost in the window | Outcome | Run |
| --- | --- | --- |
| Save rows only | None. The owner keeps its copy and its next save is accepted ("a writer can be ahead of the catalogue") | no run of its own |
| A recovery claim | Two copies. The row is unowned again, a second node claims it at the same generation and loads the same save while the first still simulates, until the first node's next heartbeat reply drops its copy. `OneSimulating` and `GenerationUnique` fail in 9 steps | `MainKillTwoCopies.cfg`, `MainKillGeneration.cfg` |
| The owner's registration | Rollback. The node is fenced at its first heartbeat, discards everything unsaved and exits; the partition is recovered from the newest save row that was flushed | `MainKillRollback.cfg` |
| A handover Commit, source already released | Rollback, no copy for a while. The target closes its live copy at its next heartbeat (the row names the source), reconciliation aborts the record, the row's lease lapses and a node recovers the partition from the catalogue | no run of its own; the steps are `Heartbeat`, `Reconcile`, `PartitionExpire`, `Claim` |
| A handover Commit, source still frozen | No loss. Reconciliation aborts: the target's copy is discarded and the source thaws | no run of its own; `Reconcile` |
| A handover Begin | Stuck. The source is frozen and the Registry has no record, so nothing reconciles it. `Unfreezes` fails | `MainKillFrozen.cfg` |
| A drained node's Final, release and Empty | Rollback. The node has exited; the Registry sees it Active, later Dead, and recovers the partition from an older save. The host's late-save report (T-0347, not modeled) can bring the Final back | `MainKillFinal.cfg` |
| A registration, then a stop before the node's next heartbeat | A clean marker while that node still simulates: the stop has no node to wait for. `CleanMeansStopped` fails | `MainKillCleanRunning.cfg` |

A rollback is the accepted trade. Two copies at one generation, a source frozen for good and a clean
marker over running or lost state are not covered by it.

- **F1, [SE-2352](https://tasks.cometworks.se/tasks/SE-2352).** A generation granted twice and two
  live copies after a lost recovery claim; a clean marker while a forgotten node runs; a lost drain
  Final. The code allows each step: `_expiryHoldUntil` delays lease expiry only, and the late-save
  hold covers only rows that had an owner at load, so nothing holds the second claim.
- **F2, [SE-2353](https://tasks.cometworks.se/tasks/SE-2353).** A handover Begin lost in the kill
  leaves the source frozen. `ReconcileHandovers` walks the Registry's records only and the nodes
  have no timer. Same end state as [SE-2328](https://tasks.cometworks.se/tasks/SE-2328).
- **F3, [SE-2354](https://tasks.cometworks.se/tasks/SE-2354)**, low. A plain Gateway is set to
  Bootstrapping at every start and leaves it only at a registration, so after a respawn it stays
  Bootstrapping while its nodes run (`UnmanagedRespawnBoot.cfg`, L2). It also consumes the marker at
  once, so a warm start that is restarted becomes a recovery start (`UnmanagedReplay.cfg`, S9). A
  managed Gateway keeps its state on the same start generation and has neither.

All three were checked against the code by reading, not on a rig. `FlushOwnership = TRUE` stands for
the proposed fix of F1 and F2: a claim, a release (also the one in lease expiry), a handover Begin
and Commit are written before they are answered. With it every safety and liveness property holds
with one Gateway kill (`Fixed.cfg`, `FixedKill.cfg`, `FixedLive.cfg`). What it does not cover: a save
row lost together with its node (a node crash or a forced kill and a Gateway kill in the same
minute) still rolls that partition back, which is why `Fixed.cfg` leaves out S8.

### Not defects

- `CompleteShutdown` does not look at handover records. A clean marker can be written while a Begun
  record of a dead source is still open (`MainOpenHandover.cfg`, S4b). No copy is live or frozen
  then (S4 holds), and reconciliation closes the record after the next start. The ticket's "no
  handover was in flight" holds for copies, not for records.
- The two historic defects are caught on their variants: `NoDirtyCheck.cfg` starts warm from a dirty
  marker (S6, SE-209), `RespawnClears.cfg` loses the clean Down at a respawn (S7, SE-208).
- A stop request is forgotten by a Gateway killed before the flush: the cluster is Serving again
  after the respawn, with the nodes that had not exited still Closed or Active as flushed. L1 holds
  because the requester asks again.


## What SE-2324 builds on

The cluster's side of the Quasar integration, as the model has it:

- The evidence of a clean Down is `disk.phase = "Down"` with `disk.marker = "clean"`: phase Down and
  a `CleanShutdown` snapshot with an empty dirty list (`GET /admin/v1/snapshots`). `ProofKept` says
  it survives Gateway respawns, kills and exits until a new start generation consumes it.
- `CanStart(disk)` is what the Registry accepts: a respawn on the recorded generation, a new
  generation on a clean Down, or a recovery. `Boot(disk)` is the state it starts with.
- `HostStart` and `HostRecover` stand for Quasar: a new start generation, and a recovery start that
  the Registry trusts to come with a stopped fleet. The model stops every node inside
  `HostRecover`; SE-2324 has to show that Quasar's proof does.
- `goal` stands for the goal state. A stop request lives in the Gateway's memory until the next
  flush, so the requester has to ask again after a Gateway restart (`BeginShutdown` is enabled
  whenever the goal is off and the phase is not Draining or Down).
- `GatewayExit` is the Host stopping a Down Gateway. The Registry keeps writing while Down.
