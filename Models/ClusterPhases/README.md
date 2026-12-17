# ClusterPhases model

[Maintenance](../Maintenance/README.md) models the planned pause around WA and Gateway swaps.
It covers game-thread acknowledgments, the restart marker and the conditions for resuming play.

`ClusterPhases.tla` models the cluster as a whole: its phases (Bootstrapping, Serving, Draining,
Down), the warm and the recovery start, the graceful and the emergency stop with the clean-shutdown
marker, and what a restarted Gateway finds, after a kill and after a Gateway swap (SE-2104). The
Registry state exists twice in the model: in the Gateway's memory and as of the last flush, so a
killed Gateway comes back with whatever the flush loop had written. Nodes are reduced to their Registry row and the copies they hold, a handover to
Begin, Commit and Release.

The node lifecycle with leases and zombies is the NodeLifecycle model (SE-2316), the save catalog is
SE-2317, the inside of a handover is the [Handover](../Handover/README.md) model. Quasar's reconciler
and its clean-Down proof are SE-2324; [What SE-2324 builds on](#what-se-2324-builds-on) lists the
interface.

On `main` every safety property holds for a managed and for a plain Gateway, also with a Gateway
kill inside the 60 s flush interval: a registration, a claim, a release and a handover Begin and
Commit are commit points. A Gateway swap is not such a kill: it flushes before it exits, and every
property holds across it on a managed deployment. A plain Gateway serves again at the first
heartbeat after a restart and repeats a warm start that no node registered after (F3).

## Sources

- `clustering-plan/Plan/Orchestration.md` §3.1 (phases), §5.3 (warm and recovery start), §8.1 to §8.3
  (graceful stop, marker, emergency stop), §9.5 (Gateway restart), §9.7, §9.10
- `Docs/Gateway/StateDurability.md`, `Docs/Gateway/ManagedDeployment.md`, `Docs/Gateway/GatewaySwap.md`
- `ClusterRegistry/GatewayRegistry.cs`: the constructor (marker consumed), `RegisterNode`,
  `Heartbeat`, `ClaimPartition`, `ClaimRecoveries`, `ReleasePartition`, `PersistOwnership`,
  `MarkEmpty`, `ExpireLeases`, `Begin`, `Commit`, `BeginShutdown`, `ShutdownReady`,
  `CompleteShutdown`, `CompleteStrandedShutdown`, `ShutdownDirtyState`, `ShutdownSave`,
  `IsWarmShutdown`, `AdmissionOpen`, `Persist`, `Flush`, `FlushAndHold`, `FlushState`
- `ClusterRegistry/ManagedDeployment.cs`: `InitializeManagedDeployment`, `FenceManagedIncarnations`,
  `AdvanceManagedReadiness`, `ManagedSlotsServe`, `ManagedStartServes` and `MissingRegionHosts` (SE-2663),
  `AuthorizeGatewayRevision`
- `ClusterRegistry/GatewaySwap.cs`: `GatewaySwapRefusal`, `RunGatewaySwap`, `ResumeGatewaySwap`
- `ClusterRegistry/DirectGateway.cs`: `ShutdownCluster`, the SIGTERM handler, the heartbeat route
  (`PartitionsOwnedBy` in the reply), `ReconcileHandovers`, `DecideReconciliation`
- `Shared/Cluster/PartitionPersistence.cs`: `RegistryLoop` (the heartbeat reply drops partitions the
  Registry does not list; a 409 fences the node), `FenceForRejection`
- [SE-208](https://tasks.cometworks.se/tasks/SE-208) and
  [SE-209](https://tasks.cometworks.se/tasks/SE-209), the two clean-Down proof defects found in Quasar

Where the documents and the code differ, the model follows the code (`main` at `75757008` with
SE-2352 and SE-2354):

| Document | Code |
| --- | --- |
| Orchestration §3.1: Degraded is a phase | `RegistryState.Phase` is never Degraded. `Lifecycle()` reports Degraded when the phase is Serving and `DegradedReasons()` is not empty. The model has no Degraded |
| §3.1: clients are rejected while Bootstrapping | A managed Gateway does (`AdmissionOpen`: Serving, plus a ready World Authority and regular node). A plain Gateway admits in every phase but Draining and Down, Bootstrapping included (`UnmanagedAdmitsBoot.cfg`) |
| §3.1: Bootstrapping ends when the World Authority and `minReadyNodes` are ready | Managed: when every regular slot's node and one World Authority slot's node are registered, Active and proven ready (a second World Authority slot is the parked standby, SE-2155). Plain: at the first registration of any node, and after a restart at the first heartbeat of an Active node (SE-2354) |
| §3.1: "Down: Gateway may exit" | The Gateway stays up after Down until its host stops it, and still writes (`FlushState` checkpoints while Down) |
| §5.3: a recovery start bumps generations on first load and reconciles save manifests from every joining node's disk | A plain recovery start changes nothing but `Startup`. A managed one (`CLUSTER_START_RECOVERY`) fences every node, releases every row at generation + 1 and aborts open handovers. Saves the catalogue lost come back only through the late-save report (T-0347, SE-2317) |
| §8.1: nodes are saved in place, then terminated; no drain | A stop closes every node (`BeginShutdown`); each node registers a Final per partition, releases the row and reports Empty |
| §8.2: the marker is omitted or carries `dirty` | Always written, with the dirty list. `IsWarmShutdown` also compares the manifest with the catalogue again at the start |
| §8.3: emergency stop saves best effort for 30 s, then kills | `ShutdownCluster(emergency)` sets the force-drain deadline to now, waits for `ShutdownReady` up to the request's timeout and completes with `allowDirty` |
| §9.5: "a Gateway restart is a client-only event"; split-brain "impossible by construction" | Holds for the ownership changes, which are commit points (F1, F2). Everything else is written every 60 s (`PersistInterval`), so a killed Gateway returns up to a minute behind its nodes in saves, stops and lease expiry |
| §9.5: nodes re-register after a Gateway restart with their partitions and generations, and the Registry reconciles claims | No rejoin. A node keeps heartbeating with its epoch. The Registry trusts its own rows; the node closes what the reply does not list, and a node whose row has another epoch discards everything and exits |
| GatewaySwap.md: the nodes ride out a Gateway restart, "the registry is on disk" | True for a swap and a SIGTERM, which flush before the exit; a kill returns the last flush (above). A plain Gateway is Bootstrapping again after any restart, a swap included, until the first heartbeat of an Active node |
| GatewaySwap.md: "If something fails before step 4 the Gateway thaws and keeps running" | Step 4 authorizes the revision first. A failure after that (the marker's write, the checkpoint) thaws too. Since SE-2418 (PR 348) it also restores the authorization that was there before; earlier the candidate stayed authorized (`MainSwapFailKeeps.cfg`) |
| §9.5: handovers in flight time out on both nodes | No timer on the nodes (see the Handover model). `ReconcileHandovers` settles the records the restarted Registry still has |

## Actors and state

| Model | Meaning | Document | Code |
| --- | --- | --- | --- |
| `reg`, `disk` | Registry state in memory and as of the last flush; both have the fields below | StateDurability.md | `GatewayRegistry._state`, `RegistryStore` |
| `.phase` | Boot (Bootstrapping), Serving, Draining, Down | Orchestration §3.1 | `RegistryState.Phase` |
| `.startup` | Warm or Recovery, decided at the start | §5.3 | `RegistryState.Startup` |
| `.marker` | none, clean, or dirty (a marker whose dirty list is not empty) | §8.2 | `RegistryState.CleanShutdown`, `ShutdownMarker.Dirty` |
| `.sgen` | Start generation of the managed deployment the Registry runs | ManagedDeployment.md | `ManagedDeployment.StartGeneration` |
| `.grev` | none, or cand: a Gateway swap authorized the candidate's bundle for this generation | GatewaySwap.md | `RegistryState.GatewayRevision` |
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
| `sw` | Gateway swap: the bundle the supervisor starts the Gateway from (own or cand), the swap marker, the global commands held frozen | GatewaySwap.md | Quasar.Host, `gateway-swap.json`, `_globalFrozen` |
| `cnt` | Budgets used: Gateway kills, node crashes, hangs, stops, starts, handovers, swaps | | |
| `topVer`, `granted`, `crashLost`, `killLost`, `warmOK`, `cleanDown` | History for the properties | | |

The content version stands for the partition's progress: `Simulate` raises it, a save records it,
a recovery load starts from the catalogued one. A partition "lost progress" when the only copy
ahead of the catalogue was destroyed.

## Actions

| Action | Meaning | Code |
| --- | --- | --- |
| `NodeStart`, `NodeRegister` | The executor spawns a wanted node; it registers with the next epoch, a commit point (#318). A plain Gateway turns Serving here | `NodePlan`, `RegisterNode` |
| `ManagedServing` | Every regular slot's node (and the World Authority, not modeled) is registered, Active and heard: Serving. With `RegionGrace` (SE-2663) the nodes in `Region` may be missing, as once their start grace has passed; one node outside `Region` must serve. The grace is time, which the model does not have, so it may have passed at any step | `AdvanceManagedReadiness`, `ManagedStartServes` (the grace is `RegionLinkHosts`, the region's link-loss hold, counted from the Registry's load) |
| `Heartbeat` | Fenced (other epoch, or Dead): the node discards everything and exits. Else it closes the partitions the reply does not list. A plain Gateway that is Bootstrapping turns Serving at the heartbeat of an Active node | `Heartbeat`, `PartitionsOwnedBy`, `RegistryLoop` |
| `Claim` | A node claims an unowned row, or one whose owner is gone, at generation + 1 and loads the newest catalogued save. A commit point | `ClaimPartition`, `ClaimRecoveries` |
| `Simulate`, `Save` | Progress; a periodic save of the owner | `RegisterSave` |
| `DrainFinal`, `MarkEmpty` | A Closed node registers a partition's Final and releases the row, a commit point that writes the Final with it; with nothing left it reports Empty and exits | `RegisterSave`, `ReleasePartition`, `MarkEmpty` |
| `NodeCrash`, `NodeHang`, `ForceKill` | Failures; the executor kills a hung node or a draining one at its deadline | `PlanKillOfHungNode`, `ForceDrainAt` |
| `Expire`, `PartitionExpire` | A gone incarnation turns Dead and its rows are released; a row its live owner does not report is released. Not a commit point: the claim that hands the row out writes it | `ExpireLeases` |
| `HBegin`, `HCommit`, `HRelease`, `HAbort` | Handover: record and frozen source; row to the target and its copy live; source drops its copy; abort once the commit cannot happen. Begin and Commit are commit points | `Begin`, `Activate`, `Commit`, `FinalizeReconciliation`, `Abort` |
| `Reconcile` | A record no flow drives, after a restart: abort, complete or give up | `ReconcileHandover`, `DecideReconciliation` |
| `RequestStop`, `BeginShutdown`, `CompleteShutdown` | Stop wanted; Draining, every node Closed; marker and Down, written at once | `ShutdownCluster`, `BeginShutdown`, `CompleteShutdown`, `CompleteStrandedShutdown` |
| `Flush` | The flush loop writes the state. With the process exit that follows it is a SIGTERM. A commit point (`Commit` in the model) writes it inside its action | `FlushDue`, `Flush`, `FlushAndHold` |
| `GatewayKill` | SIGKILL, crash or power loss: memory is replaced by the flushed state | Orchestration §9.5 |
| `GatewayExit` | The host stops a Down Gateway | |
| `GatewaySwapFails` | A swap that fails after authorizing the candidate: the Gateway thaws and keeps running its own bundle; with `SwapFailRestores` the previous authorization is back on disk | `AuthorizedExit`, `RestoreGatewayRevision` (PR 348) |
| `GatewaySwap` | A Gateway swap from the freeze to the exit: a candidate revision is authorized, the marker written, the Registry checkpointed, and the process exits. Allowed while Bootstrapping or Serving, with or without a managed deployment | `RunGatewaySwap`, `AuthorizeGatewayRevision` |
| `SwapThaw`, `SwapFallback` | The next Gateway thaws the commands and deletes the marker; the supervisor goes back to the deployment's own build when the candidate does not take over | `ResumeGatewaySwap`, Quasar.Host |
| `GatewayStart` | Start on the flushed state: a plain Gateway consumes the marker and decides Warm or Recovery, or repeats a warm start that no node registered after (`PlainReplay`); a managed one keeps everything on the same generation (respawn), consumes the marker for a new one, or fences the fleet for a recovery. A respawn from a candidate's bundle needs `.grev`; one from the deployment's own bundle clears it. With a swap marker it starts frozen | the constructor, `InitializeManagedDeployment`, `ResumeGatewaySwap` |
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
- A Gateway swap is one step. The global command freeze, the settle wait, the World Authority's
  global save and the commands the nodes send again are not modeled (`sw.frozen` only says that the
  new process holds them); nor are the compatibility refusals. The code refuses a swap unless the
  World Authority serves; the model allows one in every Bootstrapping or Serving state, which is
  more than the code does.
- The standby World Authority (SE-2155) never registers and holds nothing, so it is left out.
  `StandbyStops` is the answer that ends it. Since SE-2422 (PR 329) a standby that gets no answer
  from any Gateway for its give-up time stops by itself too; it still holds nothing.
- SE-2409 (PR 330): after a swap the Gateway announces the links again, the thaw does not wait on
  a link that dropped, and the nodes resend what was unanswered. `SwapThaw` already happens either
  when every link is back or when the freeze limit runs out, so the model does not change.
- A node's own gates before it serves or claims (the voxel catch-up of SE-2326) and a save
  registration refused for its sequence number (SE-2345) are inside `NodeRegister`, `Claim` and
  `Save`.
- Not modeled: clients beyond admission, executors, hot spares, managed rolls (see [OnlineRoll](../OnlineRoll/README.md)), restore
  authorization, provenance stamp, persistence faults.

## Switches

| Constant | `main` | Other value |
| --- | --- | --- |
| `Managed` | both exist | `TRUE`: managed deployment (Quasar). `FALSE`: plain Gateway, as the rigs and `cluster` CLI start it |
| `SwapFailRestores` | `TRUE` | `FALSE`: the code before SE-2418 (PR 348), where a failed swap left the candidate authorized |
| `Region` | `{}` | The nodes of a region host (SE-2197). `{}` stands for a cluster on one host |
| `RegionDown` | `FALSE` | `TRUE`: the region host never starts its nodes (down, unreachable, or its Host state broken): `NodeStart` is disabled for them |
| `RegionGrace` | `TRUE` | `FALSE`: the code before SE-2663, where a managed start served only once every slot on every host served |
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
| S11 | `SwapAuthorized` | Managed: the Gateway runs a candidate's bundle only with that revision authorized on disk; on its own bundle the authorization is gone |
| S12 | `SwapMarkerHeld` | While the swap marker exists, the Gateway is away or holds the global commands frozen |
| S13 | `NoLoss` | No partition lost progress or a save row. Checked only with swaps as the one disturbance |
| L5 | `SwapThaws` | A Gateway swap ends: the next process thaws and deletes the marker |

Liveness is checked under `FairSpec`: registration, heartbeats, claims, drains, expiry, the forced
kill, the handover flow and reconciliation, the stop's steps and the Gateway's respawn keep running.
Crashes, hangs, Gateway kills, stop and start requests, new handovers, simulation and periodic saves
carry no fairness.

## Runs

2026-12-09, sdx1 and sdx3 (Linux VMs shared with other TLC runs, so the times are long), TLC 2.19
(tla2tools v1.7.4), 2 workers, 4 GB heap. Two nodes, one partition, `MaxVersion` 1 in every run.
Bounds are `MaxKills`, `MaxNodeCrashes`, `MaxHangs`, `MaxStops`, `MaxStarts`, `MaxHandovers`,
`MaxSwaps`. The 19 CI runs take about 340 s together there, of which `MainSwapLive.cfg` takes about
three minutes; the rows not marked CI are the manual runs. `MainKillLarge.cfg` and `MainLiveLarge.cfg`
are from the run before SE-2354, which changed only the plain Gateway. The manual runs have no
swaps, so `GatewaySwapFails` does not change them. The state counts of a run that ends at a
violation vary from run to run.

| Configuration | Variant | Bounds | Checks | Result | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- | --- | --- |
| `Main.cfg` (CI) | managed | 0, 1, 0, 1, 1, 1, 0 | 11 properties | pass | 959,360, 326,769 | 8 s |
| `MainKill.cfg` (CI) | managed | 1, 0, 0, 1, 1, 1, 0 | 9 properties | pass | 342,525, 111,125 | 3 s |
| `MainKillNoLoss.cfg` (CI) | managed | 1, 0, 0, 0, 0, 1, 0 | 11 properties | pass | 1,535, 627 | 1 s |
| `MainKillLive.cfg` (CI) | managed | 1, 0, 0, 1, 0, 1, 0 | 4 properties | pass | 478,864, 128,238 | 54 s |
| `MainLive.cfg` (CI) | managed | 0, 1, 0, 1, 0, 0, 0 | 4 properties | pass | 144,631, 48,890 | 18 s |
| `NoDirtyCheck.cfg` (CI) | managed, `DirtyCheck` off | 0, 0, 1, 1, 1, 0, 0 | WarmNeedsCleanMarker | violated, as expected | 1,670, 792 | 2 s |
| `RespawnClears.cfg` (CI) | managed, `RespawnKeepsState` off | 0, 0, 0, 1, 1, 0, 0 | ProofKept | violated, as expected | 172, 100 | 2 s |
| `Unmanaged.cfg` (CI) | plain | 0, 1, 0, 1, 1, 0, 0 | 9 properties | pass | 450,313, 145,910 | 7 s |
| `UnmanagedAdmitsBoot.cfg` (CI) | plain | 0, 0, 0, 0, 0, 0, 0 | AdmitOnlyServing | violated, as expected | violated in the initial state | 2 s |
| `UnmanagedLive.cfg` (CI) | plain | 1, 0, 0, 0, 0, 0, 1 | 3 properties | pass | 3,029, 967 | 2 s |
| `MainOpenHandover.cfg` (CI) | managed | 0, 1, 1, 1, 1, 1, 0 | CleanMeansNoHandover | violated, as expected | 53,211, 21,375 | 4 s |
| `UnmanagedKill.cfg` (CI) | plain | 1, 0, 0, 1, 1, 1, 0 | 7 properties | pass | 1,710,854, 468,392 | 16 s |
| `MainLiveRestart.cfg` (CI) | managed | 0, 0, 0, 1, 1, 0, 0 | 4 properties | pass | 14,050, 5,772 | 6 s |
| `MainRegion.cfg` (CI) | managed, `Region = {n2}` | 0, 1, 0, 1, 1, 1, 0 | 11 properties | pass | 2,106,337, 693,930 | 9 s (sdx4) |
| `MainRegionDown.cfg` (CI) | managed, `Region = {n2}`, `RegionDown` | 0, 1, 0, 1, 0, 0, 0 | 4 properties | pass | 7,633, 2,768 | 2 s (sdx4) |
| `MainRegionNoGrace.cfg` (CI) | managed, `Region = {n2}`, `RegionDown`, `RegionGrace` off | 0, 1, 0, 1, 0, 0, 0 | StartReachesServing | violated, as expected | 5,162, 2,114 | 1 s (sdx4) |
| `MainLarge.cfg` | managed | 0, 1, 1, 1, 1, 1, 0 | 11 properties | pass | 15,055,455, 4,846,030 | 86 s |
| `MainKillLarge.cfg` | managed | 1, 1, 1, 1, 1, 1, 0 | 9 properties | pass | 150,292,944, 45,701,665 | 1108 s |
| `UnmanagedLarge.cfg` | plain | 0, 1, 1, 1, 1, 1, 0 | 9 properties | pass | 43,223,081, 12,345,674 | 244 s |
| `MainLiveLarge.cfg` | managed | 0, 1, 0, 1, 0, 1, 0 | 4 properties | pass | 1,272,055, 369,248 | 108 s |
| `MainSwap.cfg` (CI) | managed | 0, 0, 0, 1, 1, 1, 1 | 13 properties | pass | 797,364, 205,916 | 10 s |
| `MainSwapKill.cfg` (CI) | managed | 1, 0, 0, 1, 1, 0, 1 | 11 properties | pass | 451,056, 130,820 | 8 s |
| `MainSwapLive.cfg` (CI) | managed | 0, 0, 0, 1, 0, 1, 1 | 5 properties | pass | 1,107,869, 248,837 | 178 s |
| `UnmanagedSwap.cfg` (CI) | plain | 0, 0, 0, 1, 1, 1, 1 | 10 properties | pass | 1,326,643, 325,207 | 15 s |
| `MainSwapNoLoss.cfg` (CI) | managed | 0, 0, 0, 0, 0, 1, 2 | 14 properties | pass | 15,658, 4,082 | 2 s |
| `MainSwapFailKeeps.cfg` (CI) | managed, `SwapFailRestores` off | 0, 0, 0, 1, 1, 1, 1 | SwapAuthorized | violated, as expected | 17, 14 | 1 s |

The runs that list a number of properties check these:

- `Main.cfg`, `MainLarge.cfg`, `MainKillNoLoss.cfg`: S1 to S10 with S8b, without S4b.
- `MainKill.cfg`, `MainKillLarge.cfg`: the same without S8 and S8b (see Findings).
- `Unmanaged.cfg`, `UnmanagedLarge.cfg`: S1 to S6, S8, S8b, S9. `UnmanagedKill.cfg`: S1 to S6, S9.
- `MainLive.cfg`, `MainLiveLarge.cfg`, `MainLiveRestart.cfg`, `MainKillLive.cfg`: L1 to L4.
- `MainRegion.cfg`: the safety properties with a region node that may be missing at the start and register later
  (SE-2663). `MainRegionDown.cfg`: L1 to L4 with a region host that never starts its nodes; `MainRegionNoGrace.cfg`
  shows the code before SE-2663 never reaching Serving then.
- `MainSwap.cfg`: S1 to S12 with S8b, without S4b. `MainSwapNoLoss.cfg`: the same with S13.
- `MainSwapKill.cfg`: S1 to S7, S9 to S12. `UnmanagedSwap.cfg`: S1 to S6, S8, S8b, S9, S12.
- `MainSwapLive.cfg`: L1 to L5. `UnmanagedLive.cfg`: L2, L4 and L5, with a kill and a swap.

Safety configurations use node symmetry; the liveness ones do not.

## Findings

### What a Gateway kill inside the flush window leads to

The Registry flushes every 60 s. A node registration and a handover Commit (#318), a claim, a
release and a handover Begin (SE-2352, SE-2353), `CompleteShutdown`, a managed start and a consumed
marker are commit points; a lease expiry, a save row, a stop request and the steps of a handover
after its Commit are not. A commit writes everything pending, so it also covers the writes before
it. A killed Gateway therefore restarts on a Registry up to a minute behind its nodes, but never
behind an answer a node acted on. StateDurability.md accepts a rollback of about a minute per
partition. The model gives these outcomes for a partition, by what was in the lost window:

| Lost in the window | Outcome |
| --- | --- |
| Save rows only | None. The owner keeps its copy and its next save is accepted ("a writer can be ahead of the catalogue") |
| Save rows, and the node that made them crashed or was forced down | Rollback to the newest flushed save, the accepted trade. This is why `MainKill.cfg` leaves out S8 and S8b; `MainKillNoLoss.cfg` checks them with a kill and nothing else failing |
| A lease expiry | None. The restarted Registry expires the row again; the claim that hands it out writes the release with it |
| A stop request | None. The cluster is Serving again and the requester asks again (L1) |

On `main` before SE-2352 a claim, a release and a Begin were not commit points either, and before
#318 a registration and a Commit were not. The model found three defects there, all fixed now:

- **F1, [SE-2352](https://tasks.cometworks.se/tasks/SE-2352)**, fixed. A recovery claim lost in
  the kill let a second node claim the same row at the same generation and load the same save
  while the first still simulated it (S1 and S2 failed in 9 steps). A drained node's Final and its
  release lost together brought back an owned row whose content the node had dropped (S8b). A
  registration lost in the window fenced its node at the next heartbeat (S8), and a stop requested
  before that heartbeat had no node to wait for and wrote a clean marker while the node still
  simulated (S4); #318 made the registration a commit point. The claims, the release and the Begin
  now flush before they answer (`PersistOwnership`). `_expiryHoldUntil` and the late-save hold were
  no cover: the first delays lease expiry only, the second holds only rows that had an owner at load.
- **F2, [SE-2353](https://tasks.cometworks.se/tasks/SE-2353)**, fixed. A handover Begin lost in
  the kill left the source frozen: `ReconcileHandovers` walks the Registry's records only and the
  nodes have no timer, so nothing thawed it (L3 failed in 15 steps). Begin now flushes before the
  Gateway asks the source to capture, so the record survives and reconciliation aborts it and thaws
  the source. The source-side cover of [SE-2328](https://tasks.cometworks.se/tasks/SE-2328) is
  independent of this.
- **F3, [SE-2354](https://tasks.cometworks.se/tasks/SE-2354)**, low, fixed. A plain Gateway was set
  to Bootstrapping at every start and left it only at a registration, so after a respawn or a swap
  it stayed Bootstrapping while its nodes ran (L2 failed). It now turns Serving at the first
  heartbeat of an Active node. It also consumed the marker at once, so a warm start that was
  restarted became a recovery start (S9 failed). A plain Gateway still Bootstrapping with a warm
  start on disk now repeats that start: a registration would have ended Bootstrapping and is a
  commit point, so no node has run since. Like a managed respawn it does not vouch for the global
  save (`_startedFromGlobal`). A managed Gateway keeps its state on the same start generation and
  had neither defect.

The runs that reproduced F1 to F3 (`MainKillTwoCopies`, `MainKillGeneration`, `MainKillRollback`,
`MainKillFrozen`, `MainKillCleanRunning`, `MainKillFinal`, `UnmanagedRespawnBoot`, `UnmanagedReplay`,
`UnmanagedSwapBoot`) and the `FlushOwnership` switch are gone; `UnmanagedLive.cfg` checks that a
plain Gateway reaches Serving after a kill and a swap, and the plain safety runs check S9;
`MainKill.cfg`, `MainKillNoLoss.cfg`, `MainKillLive.cfg` and `MainKillLarge.cfg` check the
properties with one kill on `main`. The Registry self-test `ownership-flush` reopens a copy of the
Registry taken after each of these calls, as a kill leaves it; `plain-gateway-restart` and
`global-save-stands-without-authority` cover F3.

### A Gateway swap

A swap (SE-2104) checkpoints the Registry before the process exits and `Dispose` flushes what came
in after that, so the next Gateway starts on the state the old one had. On a managed deployment
every safety property holds across a swap, also with a stop, a restart and a handover around it
(`MainSwap.cfg`), and with nothing else failing no partition loses anything, even when the swap
cuts a handover in two (`MainSwapNoLoss.cfg`, two swaps): reconciliation settles the record the
dead flow left. A stop still reaches Down, the cluster still reaches Serving and the swap ends
(`MainSwapLive.cfg`). The candidate's authorization is on disk whenever the candidate runs, also
after a kill (`MainSwapKill.cfg`, which checks every safety property but S8 and S8b).

A plain Gateway sets Bootstrapping at every start, a swap included, and turns Serving again at the
first heartbeat of an Active node (F3, `UnmanagedLive.cfg`). Its safety properties hold
(`UnmanagedSwap.cfg`).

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
- After `GatewaySwap` the Gateway has exited with 0 and the supervisor starts the bundle the swap
  named (`sw.bundle`) on the same start generation. `CanStart` accepts a candidate's bundle only
  with `GatewayRevision` set to it; `SwapFallback` is the supervisor starting the own build again
  when the candidate does not come up, which clears the authorization. A kill of the swapped
  Gateway can be answered with either bundle. `HostStart` (a new generation) always uses the
  deployment's own bundle.
- `StandbyStops`: while the phase is Draining or Down the Gateway tells a parked standby World
  Authority to end, and it exits with 0. A stop a killed Gateway forgot leaves the phase Serving
  while the standby may already have exited.
