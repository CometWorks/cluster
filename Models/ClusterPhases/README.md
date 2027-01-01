# ClusterPhases model

`ClusterPhases.tla` models the cluster as a whole: its phases (Bootstrapping, Serving, Draining,
Down), the warm and the recovery start, the graceful and the emergency stop with the clean-shutdown
marker, and what a restarted Gateway finds, after a kill and after a Gateway swap (SE-2104). The
Registry state exists twice in the model: in the Gateway's memory and as of the last flush, so a
killed Gateway comes back with whatever the flush loop had written. Nodes are reduced to their
Registry row and the units they simulate. A unit is reduced to its Registry row (owner, unit epoch,
pending grant) and its newest save; a flip is reduced to its grant and its commit.

Other models cover the parts this one reduces: [NodeLifecycle](../NodeLifecycle/README.md) the node
lifecycle with leases and zombies, [GhostFlip](../GhostFlip/README.md) the inside of a flip, offline
units and (in `UnitLifecycle.tla`) merges and splits, [UnitSaves](../UnitSaves/README.md) the group
commit and the final saves of one unit, [CharacterUnits](../CharacterUnits/README.md) the
characters, and [Maintenance](../Maintenance/README.md) the planned pause around WA and Gateway
swaps. Quasar's reconciler and its clean-Down proof are SE-2324; [What SE-2324 builds
on](#what-se-2324-builds-on) lists the interface.

The model ran on partitions (claims, handovers, the partition catalogue) until SE-2946 deleted the
partition code; `git show f8be0742:Models/ClusterPhases/README.md` is the last form with them.

On `main` every safety property holds for a managed and for a plain Gateway, also with a Gateway
kill inside the 60 s flush interval: a registration, every change of a unit row and every unit save
are commit points. A Gateway swap is not such a kill: it flushes before it exits, and every property
holds across it. One property does not hold, and it loses nothing: a clean marker can be written
while a grant to a lost node is still pending (S4b). A plain Gateway restarted after a start forgot
which unit saves the last stop's manifest named (S9b, F4) until SE-2943.

## Sources

- `clustering-plan/Plan/Orchestration.md` §3.1 (phases), §5.3 (warm and recovery start), §8.1 to
  §8.3 (graceful stop, marker, emergency stop), §9.5 (Gateway restart), §9.7, §9.10
- `Docs/GhostGrids.md`: "Unit ownership", "Save durability", "Converting a world", "Units only",
  "Drains", "Node loss and link loss"
- `Docs/Gateway/StateDurability.md` ("Unit saves"), `Docs/Gateway/ManagedDeployment.md`,
  `Docs/Gateway/GatewaySwap.md`
- `ClusterRegistry/GatewayRegistry.cs`: the constructor (marker consumed), `RegisterNode`,
  `Heartbeat`, `MarkEmpty`, `ExpireLeases`, `BeginShutdown`, `ShutdownReady`, `CompleteShutdown`,
  `CompleteStrandedShutdown`, `ShutdownDirtyState`, `IsWarmShutdown`, `AdmissionOpen`, `Persist`,
  `PersistOwnership`, `Flush`, `FlushAndHold`, `FlushState`
- `ClusterRegistry/UnitOwnership.cs`: `GrantUnit`, `UnitHeartbeat` and `OnUnitReport` (RegOnStarted,
  RegOnAbandon), `Commit`, `SetUnitOwner`, `ReconcileUnits`, `ReassignTarget`, `LoadUnit`,
  `SaveUnit`, `UnitNodeLost`, `LiveUnitNode`
- `ClusterRegistry/UnitSaveDurability.cs`: `CommitUnitSave`, `UnitsHoldingEmpty`, `UnitStopsClean`,
  `StandingUnits`, `UnitShutdownDirty`, `UnitManifest`, `UnitsMatchManifest`
- `ClusterRegistry/UnitConverter.cs`: `ParkOwnedUnits`, and `RetireAllPartitions`, which makes the
  markers name every unit's save
- `ClusterRegistry/ManagedDeployment.cs`: `InitializeManagedDeployment`, `FenceManagedIncarnations`,
  `AdvanceManagedReadiness`, `ManagedSlotsServe`, `ManagedStartServes` and `MissingRegionHosts`
  (SE-2663), `AuthorizeGatewayRevision`, `RestoreGatewayRevision`
- `ClusterRegistry/GatewaySwap.cs`: `GatewaySwapRefusal`, `RunGatewaySwap`, `ResumeGatewaySwap`
- `ClusterRegistry/DirectGateway.cs`: `ShutdownCluster`, the SIGTERM handler, the heartbeat route
  (`UnitHeartbeat` in the answer)
- `Shared/Cluster/GhostGrids.Final.cs`: `FinalSavesWritten`, `FinalPass` (its body is `TakeFinals`; a pass that throws runs again), with `FinalUnitStep`
  (`Shared/Cluster/FinalUnitStep.cs`, SE-2943)
- `Shared/Cluster/ClusterRuntime.cs`: `RegistrationHeartbeat` (the unit reports), `FailNode`. The
  node's `RegistryLoop` (it reports Empty once `FinalSavesWritten`) and `FenceForRejection` were in
  `Shared/Cluster/PartitionPersistence.cs` at `f8be0742`
- [SE-208](https://tasks.cometworks.se/tasks/SE-208) and
  [SE-209](https://tasks.cometworks.se/tasks/SE-209), the two clean-Down proof defects found in
  Quasar

Where the documents and the code differ, the model follows the code (the SE-2946 branch):

| Document | Code |
| --- | --- |
| Orchestration §3.1: Degraded is a phase | `RegistryState.Phase` is never Degraded. `Lifecycle()` reports Degraded when the phase is Serving and `DegradedReasons()` is not empty. The model has no Degraded |
| §3.1: clients are rejected while Bootstrapping | A managed Gateway does (`AdmissionOpen`: Serving, plus a ready World Authority and regular node). A plain Gateway admits in every phase but Draining and Down, Bootstrapping included (`UnmanagedAdmitsBoot.cfg`) |
| §3.1: Bootstrapping ends when the World Authority and `minReadyNodes` are ready | Managed: when every regular slot's node and one World Authority slot's node are registered, Active and proven ready (a second World Authority slot is the parked standby, SE-2155). Plain: at the first registration of any node, and after a restart at the first heartbeat of an Active node (SE-2354) |
| §3.1: "Down: Gateway may exit" | The Gateway stays up after Down until its host stops it, and still writes (`FlushState` checkpoints while Down) |
| §5.3: a recovery start bumps generations on first load and reconciles save manifests from every joining node's disk | A plain recovery start changes nothing but `Startup`. A managed one (`CLUSTER_START_RECOVERY`) fences every node and leaves the unit rows: their owners are lost now, and `ReconcileUnits` gives each unit to a live node, which loads its save |
| §8.1: nodes are saved in place, then terminated; no drain | A stop closes every node (`BeginShutdown`). Each takes the final state of every unit it simulates, closes its grids, saves it (`FinalPass`) and reports Empty. The unit rows stay the node's |
| §8.2: the marker is omitted or carries `dirty` | Always written, with the dirty list and the unit manifest. `IsWarmShutdown` also checks at the start that every unit's save is still the one the manifest names (`UnitsMatchManifest`); a named unit that ended since is skipped (SE-3005) |
| §8.3: emergency stop saves best effort for 30 s, then kills | `ShutdownCluster(emergency)` sets the force-drain deadline to now, waits for `ShutdownReady` up to the request's timeout and completes with `allowDirty` |
| §9.5: "a Gateway restart is a client-only event"; split-brain "impossible by construction" | Holds for the unit rows and saves, which are commit points (`PersistOwnership`, `CommitUnitSave`). Everything else is written every 60 s (`PersistInterval`), so a killed Gateway returns up to a minute behind its nodes in stops, lease expiry and Empty reports |
| §9.5: nodes re-register after a Gateway restart with their partitions and generations, and the Registry reconciles claims | No rejoin. A node keeps heartbeating with its epoch, and the Registry trusts its own rows. A node whose row has another epoch, or is Dead, discards everything and exits |
| GatewaySwap.md: the nodes ride out a Gateway restart, "the registry is on disk" | True for a swap and a SIGTERM, which flush before the exit; a kill returns the last flush (above). A plain Gateway is Bootstrapping again after any restart, a swap included, until the first heartbeat of an Active node |
| GatewaySwap.md: "If something fails before step 4 the Gateway thaws and keeps running" | Step 4 authorizes the revision first. A failure after that (the marker's write, the checkpoint) thaws too. Since SE-2418 (PR 348) it also restores the authorization that was there before; earlier the candidate stayed authorized (`MainSwapFailKeeps.cfg`) |
| GhostGrids.md "Converting a world": a converted world's units | `ParkOwnedUnits` parks every unit: it is offline with its save, and placement loads it on a node (`LoadUnit`). The model's initial row has no owner (`NoNode`) and stands for such a unit |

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
| `.unit[u]` | Owner row: node and its epoch (`NoNode`: a parked unit), unit epoch, next epoch to give out | GhostGrids.md "Unit ownership" | `UnitRow.Owner`, `.Epoch`, `.Next`, `.Offline` |
| `.grant[u]` | Pending grant: target node, its epoch, the unit epoch granted; or none | "The flip" | `UnitRow.Grant` |
| `.save[u]` | Newest save: content version, the row's epoch when it was written, and the two reasons it can stand for the stop: `.drain`, written while the stop drains, and `.named`, named by the manifest of the marker the last start consumed. `Stands` is either reason at the row's epoch | StateDurability.md "Unit saves" | `UnitSave.Stamp`, `.Epoch`; `.drain` is `.Received` after `ShutdownStarted`, `.named` a `LastShutdown.Units` entry with the save's stamp; `Stands` is `UnitStopsClean` |
| `gwUp`, `hb` | Gateway process; nodes heard since it started | §9.5 | process, `_expiryHoldUntil`, `ManagedProofs` |
| `up`, `nep`, `hung` | Node process, the epoch it registered with, not answering | §4.1, §9.2 | node process, `RegistryNodeEpoch` |
| `live`, `ver` | Unit epoch and content version of a node's simulated copy of a unit | GhostGrids.md | `UnitService.Owned()`, the grids |
| `goal` | on, off (graceful stop wanted), kill (emergency stop wanted) | §8.1, §8.3 | Quasar's goal state, `cluster stop [--emergency]` |
| `hostGen`, `hostRecover` | Start generation and recovery flag the Host starts the Gateway with | ManagedDeployment.md | `CLUSTER_START_GENERATION`, `CLUSTER_START_RECOVERY` |
| `sw` | Gateway swap: the bundle the supervisor starts the Gateway from (own or cand), the swap marker, the global commands held frozen | GatewaySwap.md | Quasar.Host, `gateway-swap.json`, `_globalFrozen` |
| `cnt` | Budgets used: Gateway kills, node crashes, hangs, stops, starts, grants, swaps | | |
| `topVer`, `granted`, `crashLost`, `killLost`, `rowLost`, `warmOK`, `cleanDown` | History for the properties | | |

The content version stands for the unit's progress: `Simulate` raises it, a save records it, a
node that is given the unit loads the saved one. A unit "lost progress" when the only copy ahead of
its save was destroyed.

## Actions

| Action | Meaning | Code |
| --- | --- | --- |
| `NodeStart`, `NodeRegister` | The executor spawns a wanted node; it registers with the next epoch, a commit point (#318). A plain Gateway turns Serving here | `NodePlan`, `RegisterNode` |
| `ManagedServing` | Every regular slot's node (and the World Authority, not modeled) is registered, Active and heard: Serving. With `RegionGrace` (SE-2663) the nodes in `Region` may be missing, as once their start grace has passed; one node outside `Region` must serve. The grace is time, which the model does not have, so it may have passed at any step | `AdvanceManagedReadiness`, `ManagedStartServes` (the grace is `RegionLinkHosts`, the region's link-loss hold, counted from the Registry's load) |
| `Heartbeat` | Fenced (other epoch, or Dead): the node discards everything and exits. A plain Gateway that is Bootstrapping turns Serving at the heartbeat of an Active node | `Heartbeat`, `RegistrationHeartbeat`, `FenceForRejection` |
| `Reassign` | A unit whose owner is lost goes to an Active node at the next epoch, and the node loads its save. A commit point. Also the first load of a parked unit | `ReconcileUnits`, `ReassignTarget`, `LoadUnit` |
| `Grant`, `FlipCommit`, `Abandon` | Placement grants the next epoch to an Active node; the target reports that it simulates at that epoch and the row moves to it, while the owner drops its copy; or the owner gives the grant back. Each a commit point | `GrantUnit`, `OnUnitReport` (RegOnStarted, RegOnAbandon), `Commit` |
| `Expire`, `ReconcileUnits` | A gone incarnation turns Dead. In the same sweep, and in every later one, a grant whose target is lost returns the unit to its live owner at a new epoch, and a grant whose owner is lost ends. Not a commit point unless a grant changes | `ExpireLeases`, `ReconcileUnits`, `SetUnitOwner` |
| `Simulate`, `Save` | Progress; the owner's auto-save, committed before the answer. A save written while the stop drains stands for the stop | `SaveUnit`, `CommitUnitSave`, `UnitStopsClean` |
| `DrainFinal`, `MarkEmpty` | A Closed owner takes a unit's final state, closes its grids and saves it, keeping the row; with nothing left, no flip into it and every unit it owns saved at the row's epoch, it reports Empty and exits | `FinalPass`, `FinalSavesWritten`, `MarkEmpty`, `UnitsHoldingEmpty` |
| `NodeCrash`, `NodeHang`, `ForceKill` | Failures; the executor kills a hung node or a draining one at its deadline | `PlanKillOfHungNode`, `ForceDrainAt` |
| `RequestStop`, `BeginShutdown`, `CompleteShutdown` | Stop wanted; Draining, every node Closed; marker (dirty when a unit's save does not stand for the stop or a node the stop waited for is not Empty) and Down, written at once | `ShutdownCluster`, `BeginShutdown`, `CompleteShutdown`, `CompleteStrandedShutdown`, `UnitShutdownDirty` |
| `Flush` | The flush loop writes the state. With the process exit that follows it is a SIGTERM. A commit point (`Commit` in the model) writes it inside its action | `FlushDue`, `Flush`, `FlushAndHold` |
| `GatewayKill` | SIGKILL, crash or power loss: memory is replaced by the flushed state | Orchestration §9.5 |
| `GatewayExit` | The host stops a Down Gateway | |
| `GatewaySwapFails` | A swap that fails after authorizing the candidate: the Gateway thaws and keeps running its own bundle; with `SwapFailRestores` the previous authorization is back on disk | `AuthorizedExit`, `RestoreGatewayRevision` (PR 348) |
| `GatewaySwap` | A Gateway swap from the freeze to the exit: a candidate revision is authorized, the marker written, the Registry checkpointed, and the process exits. Allowed while Bootstrapping or Serving, with or without a managed deployment | `RunGatewaySwap`, `AuthorizeGatewayRevision` |
| `SwapThaw`, `SwapFallback` | The next Gateway thaws the commands and deletes the marker; the supervisor goes back to the deployment's own build when the candidate does not take over | `ResumeGatewaySwap`, Quasar.Host |
| `GatewayStart` | Start on the flushed state: a plain Gateway consumes the marker and decides Warm or Recovery, or repeats a warm start that no node registered after (`PlainReplay`); a managed one keeps everything on the same generation (respawn), consumes the marker for a new one, or fences the fleet for a recovery. The consumed marker's manifest names the saves that stood for its stop (`.named`), and no save stands for the drain any more (`ShutdownStarted` cleared). With no marker a managed Gateway names none; a plain one keeps the manifest of the start before (SE-2943) A respawn from a candidate's bundle needs `.grev`; one from the deployment's own bundle clears it. With a swap marker it starts frozen | the constructor, `InitializeManagedDeployment`, `FenceManagedIncarnations`, `ResumeGatewaySwap` |
| `HostStart`, `HostRecover` | The cluster is started again (managed: new generation); after a refused generation the Host stops every node and authorizes a recovery start | Quasar, `CLUSTER_START_RECOVERY` |

## Simplifications and assumptions

- No World Authority, no global save and no voxel journal: the marker's `global` and `voxel:` dirty
  entries and `StandingGlobalSave` are left out. The marker is none, clean or dirty.
- One newest save per unit, written by its owner. The copies on every host, the import of copies
  after the loss of the Registry host and the group commit's timing are left out (UnitSaves); so is
  the final save of the owner before the last flip, which `SaveUnit` also accepts.
- A flip is its grant and its commit. The announcement for wall time T, the shadow, the end marker,
  the probe of the target and a target's refusal are GhostFlip's. When the owner is lost with a
  grant pending, the code probes the target, which may take the unit from its shadow; the model ends
  the grant, and the unit is reassigned from its save.
- Offline units: the parked units of a converted world are rows owned by `NoNode`, and `Reassign`
  is also their first load (`LoadUnit`, by placement, which no expiry hold delays). Unloading a unit
  and parking it again are GhostFlip's. A parked unit's save always stands for a stop.
- Merges, splits and the end of units are UnitLifecycle's (`Models/GhostFlip/UnitLifecycle.tla`);
  the set of units is fixed here. Characters are CharacterUnits'.
- `Reassign` may pick any Active node. `ReassignTarget` picks the owner before the last flip first,
  then by region, spares, serving or loading, save copies, host and unit count; it never picks a node that is not
  Active, which is all the model relies on. Which node a unit starts on after a restart, with a hot
  spare and two regions, is `StartWait.tla`'s (see "The start wait"). A reassignment or a load onto a node whose process is
  gone before its lease lapses is left out: the unit would be reassigned again once that node is
  Dead. The reassignment and the node's load of the save are one step.
- `Expire` runs `ReconcileUnits` for the grants in the same step, as `ExpireLeases` does. The
  reassignments of the same sweep are separate steps, which allows every interleaving the code has
  and more.
- A node's lease lapses only once that incarnation has stopped or was fenced; a hung node is killed
  before it is declared Dead. Zombies are the NodeLifecycle model's.
- After a Gateway start nothing expires and nothing is reassigned until every node that answers
  has heartbeated once (`hb`). The code holds the whole sweep (`ExpireLeases` and its
  `ReconcileUnits`) for one lease period (`_expiryHoldUntil`, 10 s), and nodes heartbeat every
  second.
- A Closed node that cannot write a final save within `FinalSavesPatienceMs` reports Empty without
  it in the code; the model has no time and force-kills it at the drain deadline instead. Both end
  in a dirty marker that names the unit.
- A restarted node of a managed deployment replaces its old incarnation at once
  (`ReplaceRestartedIncarnation`); in the model the old epoch is simply lost.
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
- The units are a fixed set: none ends. In the code one can end while the cluster is down, by the
  start's own cleanup of offline units whose save holds no entity (`EndEmptyOfflineUnits`, SE-3005).
  That cleanup runs after `GatewayStart` has read the marker, and only when no marker stands (a
  restart of a Down cluster in its generation leaves the units to the start that consumes the marker), so
  what `ManifestStands` says of `disk.marker = "clean"` is unchanged. `UnitsMatchManifest` also takes a
  named unit that has ended since as matching: a registry in which a build ran the cleanup ahead of the
  check starts warm. A model with a unit that ends at the start is owed.
- Not modeled: clients beyond admission, executors, hot spares, drains other than the stop's,
  managed rolls (see [OnlineRoll](../OnlineRoll/README.md)), restore authorization
  (`managed-restore.json`, which also clears `LastShutdown`), link-loss windows
  (`RefuseLinkHeld`, see [RegionLinkLoss](../RegionLinkLoss/README.md)), provenance stamp,
  persistence faults.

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
| S1 | `OneSimulating` | At most one node simulates a unit |
| S2 | `EpochUnique` | An epoch of a unit is given to one owner (node and node epoch) |
| S3 | `MarkerOnlyWhenDown` | The marker exists only with phase Down |
| S4 | `CleanMeansStopped` | Behind a clean marker no unit is simulated |
| S4b | `CleanMeansNoGrant` | Behind a clean marker no grant is pending. Does not hold, see Findings |
| S5 | `CleanStopSavesAll` | A clean stop loses nothing: every unit's save holds its newest content, except what a crash or a kill destroyed before |
| S5b | `ManifestStands` | Behind a clean marker every unit's save still stands for the stop, so the manifest matches (`UnitsMatchManifest`) and `IsWarm` needs no unit part |
| S6 | `WarmNeedsCleanMarker` | A warm start is taken only from a clean marker on a Down cluster |
| S7 | `ProofKept` | Managed: a clean Down stays on disk until a new start generation consumes it |
| S8 | `KillLosesNothing` | A Gateway kill makes no node discard content newer than the unit's save |
| S8b | `KillKeepsSaves` | A Gateway kill loses no unit save whose content no node holds any more |
| S9 | `ReplayStable` | Starting twice on the same flushed state gives the same Registry state, apart from the saves that stand (S9b) |
| S9b | `ReplayKeepsStanding` | The same for the saves the last stop's manifest keeps standing. Did not hold for a plain Gateway before SE-2943, see F4 |
| S10 | `AdmitOnlyServing` | Clients are admitted only in phase Serving (Degraded is Serving with reasons) |
| S11 | `SwapAuthorized` | Managed: the Gateway runs a candidate's bundle only with that revision authorized on disk; on its own bundle the authorization is gone |
| S12 | `SwapMarkerHeld` | While the swap marker exists, the Gateway is away or holds the global commands frozen |
| S13 | `NoLoss` | No unit lost progress or a save. Checked only with swaps as the one disturbance |
| L1 | `StopReachesDown` | A wanted stop reaches Down |
| L2 | `StartReachesServing` | A wanted cluster reaches Serving |
| L3 | `GrantEnds` | A pending grant of a wanted cluster ends: the flip commits or the grant is reconciled |
| L4 | `Recovers` | A unit of a wanted cluster is simulated again |
| L5 | `SwapThaws` | A Gateway swap ends: the next process thaws and deletes the marker |

Liveness is checked under `FairSpec`: registration, heartbeats, expiry and `ReconcileUnits`,
reassignment, the flip's commit, final saves and Empty, the forced kill, the stop's steps and the
Gateway's respawn keep running. Crashes, hangs, Gateway kills, stop and start requests, grants and
their abandonment, simulation and periodic saves carry no fairness. L4 makes the first load of a
parked unit fair, which placement does only near a player.

## Runs

2026-12-21, msi (20 threads, 62 GB, Linux), TLC 2.19 (tla2tools v1.7.4), `check.sh -j 4 --all` with
5 workers and an 8 GB heap per run, so four runs shared the machine. Two nodes, one unit,
`MaxVersion` 1 in every run. Bounds are `MaxKills`, `MaxNodeCrashes`, `MaxHangs`, `MaxStops`,
`MaxStarts`, `MaxGrants`, `MaxSwaps`, the same as the partition model's (with `MaxHandovers` for
`MaxGrants`). The 23 CI runs take about 150 s together there, of which `MainSwapLive.cfg` takes
about a minute; the rows not marked CI are the manual runs. The state counts of a run that ends at a
violation vary from run to run.

| Configuration | Variant | Bounds | Checks | Result | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- | --- | --- |
| `Main.cfg` (CI) | managed | 0, 1, 0, 1, 1, 1, 0 | 12 properties | pass | 703,356, 240,705 | 5 s |
| `MainKill.cfg` (CI) | managed | 1, 0, 0, 1, 1, 1, 0 | 12 properties | pass | 237,035, 77,211 | 2 s |
| `MainKillNoLoss.cfg` (CI) | managed | 1, 0, 0, 0, 0, 1, 0 | 12 properties | pass | 1,188, 433 | 1 s |
| `MainKillLive.cfg` (CI) | managed | 1, 0, 0, 1, 0, 1, 0 | 4 properties | pass | 305,690, 88,260 | 15 s |
| `MainLive.cfg` (CI) | managed | 0, 1, 0, 1, 0, 0, 0 | 4 properties | pass | 173,291, 57,528 | 10 s |
| `NoDirtyCheck.cfg` (CI) | managed, `DirtyCheck` off | 0, 0, 1, 1, 1, 0, 0 | WarmNeedsCleanMarker | violated, as expected | 3,774, 1,686 | 2 s |
| `RespawnClears.cfg` (CI) | managed, `RespawnKeepsState` off | 0, 0, 0, 1, 1, 0, 0 | ProofKept | violated, as expected | 256, 140 | 1 s |
| `Unmanaged.cfg` (CI) | plain | 0, 1, 0, 1, 1, 0, 0 | 10 properties | pass | 490,491, 152,755 | 4 s |
| `UnmanagedAdmitsBoot.cfg` (CI) | plain | 0, 0, 0, 0, 0, 0, 0 | AdmitOnlyServing | violated, as expected | violated in the initial state | 1 s |
| `UnmanagedReplayStanding.cfg` (CI) | plain | 0, 1, 0, 1, 1, 0, 0 | ReplayKeepsStanding | pass expected since SE-2943, not run yet; violated before (1,450, 691 states) | | |
| `UnmanagedLive.cfg` (CI) | plain | 1, 0, 0, 0, 0, 0, 1 | 3 properties | pass | 4,982, 1,436 | 2 s |
| `MainOpenGrant.cfg` (CI) | managed | 0, 1, 1, 1, 1, 1, 0 | CleanMeansNoGrant | violated, as expected | 218,422, 77,882 | 2 s |
| `UnmanagedKill.cfg` (CI) | plain | 1, 0, 0, 1, 1, 1, 0 | 10 properties | pass | 1,352,400, 371,296 | 8 s |
| `MainLiveRestart.cfg` (CI) | managed | 0, 0, 0, 1, 1, 0, 0 | 4 properties | pass | 20,548, 7,804 | 3 s |
| `MainRegion.cfg` (CI) | managed, `Region = {n2}` | 0, 1, 0, 1, 1, 1, 0 | 12 properties | pass | 1,555,195, 522,302 | 10 s |
| `MainRegionDown.cfg` (CI) | managed, `Region = {n2}`, `RegionDown` | 0, 1, 0, 1, 0, 0, 0 | 4 properties | pass | 8,823, 3,127 | 2 s |
| `MainRegionNoGrace.cfg` (CI) | managed, `Region = {n2}`, `RegionDown`, `RegionGrace` off | 0, 1, 0, 1, 0, 0, 0 | StartReachesServing | violated, as expected | 5,985, 2,415 | 2 s |
| `MainLarge.cfg` | managed | 0, 1, 1, 1, 1, 1, 0 | 12 properties | pass | 8,206,488, 2,659,865 | 49 s |
| `MainKillLarge.cfg` | managed | 1, 1, 1, 1, 1, 1, 0 | 12 properties | pass | 46,533,446, 14,108,314 | 172 s |
| `UnmanagedLarge.cfg` | plain | 0, 1, 1, 1, 1, 1, 0 | 10 properties | pass | 21,411,084, 6,382,465 | 106 s |
| `MainLiveLarge.cfg` | managed | 0, 1, 0, 1, 0, 1, 0 | 4 properties | pass | 849,273, 268,578 | 50 s |
| `MainSwap.cfg` (CI) | managed | 0, 0, 0, 1, 1, 1, 1 | 14 properties | pass | 622,967, 167,650 | 5 s |
| `MainSwapKill.cfg` (CI) | managed | 1, 0, 0, 1, 1, 0, 1 | 14 properties | pass | 548,854, 151,185 | 5 s |
| `MainSwapLive.cfg` (CI) | managed | 0, 0, 0, 1, 0, 1, 1 | 5 properties | pass | 803,592, 197,777 | 55 s |
| `UnmanagedSwap.cfg` (CI) | plain | 0, 0, 0, 1, 1, 1, 1 | 11 properties | pass | 1,174,284, 294,354 | 9 s |
| `MainSwapNoLoss.cfg` (CI) | managed | 0, 0, 0, 0, 0, 1, 2 | 15 properties | pass | 10,687, 2,654 | 2 s |
| `MainSwapFailKeeps.cfg` (CI) | managed, `SwapFailRestores` off | 0, 0, 0, 1, 1, 1, 1 | SwapAuthorized | violated, as expected | 41, 30 | 1 s |

The runs that list a number of properties check these:

- `Main.cfg`, `MainLarge.cfg`, `MainKillNoLoss.cfg`, `MainKill.cfg`, `MainKillLarge.cfg`: S1 to S10
  with S5b and S8b, without S4b and S9b.
- `Unmanaged.cfg`, `UnmanagedLarge.cfg`, `UnmanagedKill.cfg`: S1 to S6 with S5b, S8, S8b, S9.
- `MainLive.cfg`, `MainLiveLarge.cfg`, `MainLiveRestart.cfg`, `MainKillLive.cfg`: L1 to L4.
- `MainRegion.cfg`: the safety properties of `Main.cfg` with a region node that may be missing at
  the start and register later (SE-2663). `MainRegionDown.cfg`: L1 to L4 with a region host that
  never starts its nodes; `MainRegionNoGrace.cfg` shows the code before SE-2663 never reaching
  Serving then.
- `MainSwap.cfg`, `MainSwapKill.cfg`: those of `Main.cfg` with S11 and S12. `MainSwapNoLoss.cfg`:
  the same with S13. `UnmanagedSwap.cfg`: those of `Unmanaged.cfg` with S12.
- `MainSwapLive.cfg`: L1 to L5. `UnmanagedLive.cfg`: L2, L4 and L5, with a kill and a swap.

Safety configurations use node symmetry; the liveness ones do not.

### The start wait

`StartWait.tla` ([SE-3008](https://tasks.cometworks.se/tasks/SE-3008)) is a module of its own: the units that were
loaded at the stop, the player who was aboard each, the regular node slots of two regions, one of them a hot spare,
and a start in which the nodes register in any order. The main model has no spare and lets `Reassign` pick any
Active node, so it can't show where a unit starts. [SE-3439](https://tasks.cometworks.se/tasks/SE-3439) gave it three
units, none near another, and the action that divides them.

| Model | Code |
| --- | --- |
| `Register(n)`, `Starters` | `GatewayRegistry.Register` (`NoteRegisteredHere`); a slot outside `Starters` stays down for the whole start |
| `Expire`, `expired` | `UnitOwnership.StartWaitHolds`: `unit.startWaitSeconds` after the first registration with this Registry process |
| `Reassign(n)`, `Ordered`, `Preferred` | `UnitOwnership.ReconcileUnits`, `ReassignTarget`: the unit's region first, there a regular node before a spare, then the other regions; with `Wait` only a regular node of the unit's region until the deadline. Whether the node serves already (SE-3066), save copies, host and unit count only choose among equals and are left out |
| `Divide`, `Missing`, `Divided(f)`, `Planned` | `GatewayRegistry.StartTargets`, `PlannedRegulars` and `StartSplit.Plan` with `unit.startSplit` (`Split`): nothing until all planned regular nodes of the region have registered or the deadline has passed, then all units in one sweep. The model only asks that no node stays empty while another gets two units; the weights, the contact groups and the way back to the old node are the self-test's |
| `Join` | `ResolveCharacterRoute`: a body aboard a unit joins the unit's owner, and is held while the unit has none. The holds of a join that loads something (`CharacterLoadNode`, a dead row on a spare) are the self-test's |

`Wait` FALSE is the code before SE-3008, `Split` FALSE the code before SE-3439. `StartsInRegion` says a unit starts on a
regular node of its region unless the deadline has passed; `NotOnSpare` says the same of the player and a hot spare; `WithUnit`
says a player joins where its unit is, which has one owner from its first assignment on; `Spread` says no planned node of
the region stays empty while another has two units, unless the deadline has passed; `Starts` says every player joins in
the end, whichever nodes come.

| Configuration | Nodes that start | Result | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- |
| `StartFirstRegistered.cfg` (CI) | all, `Wait` and `Split` off | `StartsInRegion` violated | 40, 34 | 1 s |
| `StartAllOnOne.cfg` (CI) | all, `Split` off | `Spread` violated | 12, 12 | 1 s |
| `StartWaits.cfg` (CI) | all | pass | 2559, 863 | 1 s |
| `StartNodeMissing.cfg` (CI) | all but one regular node of the region | pass | 276, 111 | 1 s |
| `StartRegionDown.cfg` (CI) | the region's spare and the other region's node | pass | 77, 39 | 1 s |
| `StartOtherRegionOnly.cfg` (CI) | the other region's node | pass | 16, 11 | 1 s |

2027-01-01, TLC 2.19, 4 workers. The counts of the runs that end at a violation vary.

The Registry's self-tests `start-wait` and `start-split` run the same orders against the code, with the joins and the
division the model leaves out.

## Findings

### What a Gateway kill inside the flush window leads to

The Registry flushes every 60 s. A node registration (#318), every change of a unit row (a grant,
a flip's commit or abandonment, a reassignment, a reconciled grant: `PersistOwnership`), every unit
save (`CommitUnitSave`, SE-2942), `CompleteShutdown`, a managed start and a consumed marker are
commit points; a lease expiry that changes no grant, an Empty report, the start of a stop and a
stop request are not. A commit writes everything pending, so it also covers the writes before it.
A killed Gateway therefore restarts on a Registry up to a minute behind its nodes, but never behind
an answer a node acted on, and since unit saves are commit points, never behind a save either:
S8 and S8b hold with a kill (`MainKill.cfg`, `MainKillLarge.cfg`, `MainSwapKill.cfg`,
`UnmanagedKill.cfg`). By what was in the lost window:

| Lost in the window | Outcome |
| --- | --- |
| A lease expiry | None. The restarted Registry expires the node again; the reassignment that follows writes it |
| An Empty report | The node has exited; the restarted Registry sees it Closed until its lease lapses, then Dead. Its units' final saves stand, but a stop waiting for it ends dirty (a node of the stop is not Empty), so the next start is a recovery start |
| A stop request or the start of a stop | None. The cluster is Serving again and the requester asks again (L1). A final save or a node registration after the start of the stop commits it |

With partitions the model found three defects in this window, all fixed:
[SE-2352](https://tasks.cometworks.se/tasks/SE-2352) (F1: a claim, a release and a handover Begin
were not commit points) and [SE-2353](https://tasks.cometworks.se/tasks/SE-2353) (F2: a lost Begin
left a frozen source) were checked with partitions until SE-2946, last commit `f8be0742`.
[SE-2354](https://tasks.cometworks.se/tasks/SE-2354) (F3) still applies: a plain Gateway was set to
Bootstrapping at every start and left it only at a registration, so after a respawn or a swap it
stayed Bootstrapping while its nodes ran (L2 failed); it now turns Serving at the first heartbeat of
an Active node. It also consumed the marker at once, so a warm start that was restarted became a
recovery start (S9 failed); a plain Gateway still Bootstrapping with a warm start on disk now
repeats that start, as no node has registered since. `UnmanagedLive.cfg` checks that a plain Gateway
reaches Serving after a kill and a swap, and the plain safety runs check S9. The Registry self-tests
`plain-gateway-restart` and `global-save-stands-without-authority` cover F3.

### F4: a plain Gateway restart forgot the standing manifest (fixed in SE-2943)

`UnmanagedReplayStanding.cfg`, S9b, low. Fixed by SE-2943: a plain start that consumes no marker
keeps `LastShutdown`, as a managed respawn does. The model has the fix since SE-2946, which split a
save's standing into `.drain` and `.named`; the configuration is expected to pass now. What follows
is the defect as found. A stop's unit saves stand for the next stop when its owner
wrote them while the stop drained, or when the manifest of the marker the last start consumed names
them unchanged (`UnitStopsClean`, with `LastShutdown.Units`). A plain Gateway sets `LastShutdown` to
the marker it consumes and writes that at once. At its next start, after a kill, a SIGTERM or a
swap, it sets `LastShutdown` to `CleanShutdown` again, which is null now; only a repeated warm start
(`PlainReplay`) keeps it. The model checks the restart right after the start (S9b). Trace (8 steps):
a node registers and is given the unit, an emergency stop begins, the node writes the unit's final
save, and the stop completes before the node reports Empty, so the marker is dirty while the unit's
save stands and is named in its manifest. A start from that disk keeps the save standing; a start
from what that start wrote does not. Nothing is lost: the next stop needs a final save of the unit
again, and if its owner is lost by then the stop is dirty and the next start a recovery start, where
it could have been warm. A managed Gateway does not have this: a respawn on the same generation
keeps `LastShutdown`.

### A Gateway swap

A swap (SE-2104) checkpoints the Registry before the process exits and `Dispose` flushes what came
in after that, so the next Gateway starts on the state the old one had. On a managed deployment
every safety property holds across a swap, also with a stop, a restart and a grant around it
(`MainSwap.cfg`), and with nothing else failing no unit loses anything, even when a swap falls
between a grant and its commit (`MainSwapNoLoss.cfg`, two swaps). A stop still reaches Down, the
cluster still reaches Serving, a grant ends and the swap ends (`MainSwapLive.cfg`). The candidate's
authorization is on disk whenever the candidate runs, also after a kill (`MainSwapKill.cfg`).

A plain Gateway sets Bootstrapping at every start, a swap included, and turns Serving again at the
first heartbeat of an Active node (F3, `UnmanagedLive.cfg`). Its safety properties hold
(`UnmanagedSwap.cfg`).

### Not defects

- `CompleteShutdown` does not look at grants, and a grant whose target is lost ends only at the
  next sweep's `ReconcileUnits`. A clean marker can be written in between (`MainOpenGrant.cfg`, S4b,
  16 steps): a node is granted the unit after its process crashed and before its lease lapsed, it
  registers again under a new epoch, the stop closes both nodes, the owner saves the unit's final
  state and both report Empty before a sweep reconciles the grant. A Gateway restart's expiry hold
  widens that window to a lease period. No copy is live then (S4 holds), the unit's final save
  stands, and the first sweep after the next start ends the grant, as its owner is Empty.
- The two historic defects are caught on their variants: `NoDirtyCheck.cfg` starts warm from a dirty
  marker (S6, SE-209), `RespawnClears.cfg` loses the clean Down at a respawn (S7, SE-208).
- A stop request is forgotten by a Gateway killed before the flush: the cluster is Serving again
  after the respawn, with the nodes that had not exited still Closed or Active as flushed. L1 holds
  because the requester asks again.

## What SE-2324 builds on

The cluster's side of the Quasar integration, as the model has it:

- The evidence of a clean Down is `disk.phase = "Down"` with `disk.marker = "clean"`: phase Down and
  a `CleanShutdown` snapshot with an empty dirty list (`GET /admin/v1/snapshots`). `ProofKept` says
  it survives Gateway respawns, kills and exits until a new start generation consumes it, and
  `ManifestStands` that every unit's save is still the one its manifest names.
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
