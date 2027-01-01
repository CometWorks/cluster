# NodeLifecycle model

[Maintenance](../Maintenance/README.md) models the planned pause around WA and Gateway swaps.
It covers game-thread acknowledgments, the restart marker and the conditions for resuming play.

`NodeLifecycle.tla` models the life of a regular node as the Registry sees it and as the node process
sees it: registration and epochs, the two heartbeats, the node lease, the lease sweep, what a node
does when the Registry stops answering or refuses it, close and drain, and the respawn of its slot.
One unit row stands for everything a node owns. The unit has no lease of its own: it lives on its
owner node's lease, the sweep gives a lost owner's unit to another node (`ReconcileUnits`), and a
Closed node final-saves it before it reports Empty. Flips, the unit's saves and the cluster phases
belong to other models ([GhostFlip](../GhostFlip/README.md), [UnitSaves](../UnitSaves/README.md),
[ClusterPhases](../ClusterPhases/README.md)).

Since SE-2946 the cluster runs on units only, and so does the model. Until then it had a `Units`
switch, and its partition runs (`Units = FALSE`) checked the partition row, its lease, recovery
claims and the drain release; the last commit with them is `f8be0742`. The model showed that the
code did not stop a node whose lease lapsed (F1, fixed by SE-2340), found three smaller defects (F2
to F4; F3 and F4 apply to units as well), and reproduces SE-2298, a long pass in the Registry that
killed the nodes whose heartbeats waited behind it (F5). In unit mode it found two more (U-F1,
U-F2). See [Findings](#findings).

## Sources

- `clustering-plan/Plan/Orchestration.md` §3.2 (node FSM), §4 (join, heartbeats and leases, failure
  detection, zombie fencing), §6 (node lifecycle), §7 (replacement, hot spares), §9.1 to §9.3, §9.8
- `Docs/GhostGrids.md`: "Unit ownership", "Units only" with "Drains" and "Node loss and link loss"
- `ClusterRegistry/GatewayRegistry.cs`: `RegisterNode`, `Heartbeat`, `ExpireLeases`, `CloseNode`,
  `MarkEmpty`, `RequireNode`, `RequireRegularActiveNode`, `ApplyExecutorObservations`, `SpawnBackoff`
- `ClusterRegistry/UnitOwnership.cs`: `ReconcileUnits`, `ReassignTarget`, `UnitNodeLost`,
  `LiveUnitNode`
- `ClusterRegistry/UnitSaveDurability.cs`: `UnitsHoldingEmpty`
- `ClusterRegistry/DirectGateway.cs`: `StartLeaseExpiry`, the `/registry/nodes/heartbeat` route
- `ClusterRegistry/LiveProcessHold.cs`, `MultiHost.cs` (`LeaseHeld`, `LeaseGuarantee`)
- `ClusterRegistry/StallShield.cs` (`ShieldLeasesAfterStall`) and `PlanRetention`, the long pass of F5
- `Shared/Cluster/GhostGrids.Flip.cs` (`ReconcileUnit`, `Resume`, `TickFlips`, the HeldGuard),
  `GhostGrids.Final.cs` (`FinalPass` with `TakeFinals`, `FinalSavesWritten`), `UnitNodeState.cs`
- The node's registry loop: `RegistryLoop` (heartbeat, the drain's `nodes/empty` with `Shared/Cluster/EmptyReport.cs` and
  `Shared/Cluster/PluginStop.cs`, the 409 fence),
  `NoteRegistryReachable`, `NoteRegistryFailure`, `SimulationHeld` and `FenceForRejection`. They were
  members of `Shared/Cluster/PartitionPersistence.cs` at `f8be0742`.
- `Shared/Cluster/ClusterRuntime.cs`: `RegistrationHeartbeat`, `FailNode`, `ArmExitWatchdog`,
  `RegistryUnreachable`
- `Shared/Cluster/LeaseSelfFence.cs` (`HoldDue`, `FenceAfter`, `Frame`), `Shared/Patches/MySessionPatch.cs`
  (`BeforeUpdate`): the self-fence of SE-2340
- `Shared/Cluster/SaveRetryPolicy.cs`: `RegistryUnreachable`, `RegistryNoAnswer`, `RegistryHoldPolicy`
- `Shared/Cluster/ClusterHttp.cs`: `FromClosedListener`
- `Shared/Cluster/VoxelJournalService.cs` (`WaitForCatchUp`), `HttpListenerBodyRead.cs`
- `ClusterRegistry/GatewaySwap.cs` and `Docs/Gateway/GatewaySwap.md`

### The node FSM as built

Orchestration §3.2 has one FSM with twelve states, kept by the Registry and mirrored by the node. The
code keeps three partial views instead:

- the Registry's `NodeState`: Active, Closed, Empty, Dead;
- the slot's `SpawnState`, reported by the executor: Missing, Spawning, Ready, Failed, Gone;
- the node's own state string (`ClusterRuntime.SetNodeState`): Registering, Registered, Serving,
  Standby, Failed, and the flags `m_closed`, `m_fenced`, `m_exitRequested`.

| Orchestration §3.2 | As built | Code |
| --- | --- | --- |
| Requested → Spawning | A slot with `Desired = Wanted` is launched by the executor, which reports `Spawning` | `NodeSlotPlan`, `ApplyExecutorObservations`; `NodeControl.cs` plans the slots of an unmanaged cluster |
| Spawning → Joining → Syncing | One step for the Registry: `RegisterNode` creates the row as Active with a fresh lease. The admission checks (version, hashes, token) run before it | `RegisterNode`, `RequireAdmissible` |
| Syncing → Ready | No state. The row is Active from registration; the heartbeat's `Serving` flag keeps placement away until the node serves. The node reports Serving once its voxel replica has caught up with the World Authority: it waits while the replay makes progress, 120 s without progress or 1200 s in all at most, then serves anyway | `Heartbeat` (`current.Serving`), `ManagedNodeReady`, `VoxelJournalService.WaitForCatchUp` |
| Spawning or Joining → Failed, retried with backoff | The executor reports `Failed`; the slot counts it and waits `SpawnBackoff` (5 s doubling to 10 min). A node that is refused or gets no answer for `nodeReadyTimeout` exits by itself. Quasar.Host kills a node that is not Serving within the bundle's `readyTimeoutSeconds` (`ready_timeout`); a managed deploy sets it to the start budget plus the catch-up maximum it gives the node, 600 + 1200 s ([SE-2727](https://tasks.cometworks.se/tasks/SE-2727)) | `ApplyExecutorObservations`, `SpawnBackoff`, `ClusterRuntime.FailNode`, `Cli/managed_deployment.py` (`NODE_READY_TIMEOUT_SECONDS`) |
| Ready → Closed | `CloseNode` (rotation, scale-in, operator), a save failure reported in a heartbeat, a simulation stall of 45 s | `CloseNode`, `Heartbeat` |
| Closed → Empty | The node's final pass saves every unit it simulates, then it posts `nodes/empty`, after the other plugins' stop has ended or 10 s after the close at the latest (`PluginStop`, SE-3353); the Registry requires Closed and answers 503 (not yet) while the node owns a unit whose final save is not in | `FinalPass`, `FinalSavesWritten`, `RegistryLoop`, `MarkEmpty`, `UnitsHoldingEmpty` |
| Empty → Terminating → Gone | The node exits by itself (exit watchdog, 60 s), on the answer to its report or on the next heartbeat that says Empty. The slot's incumbent is marked `Kill` if its drain was planned, and the executor reports `Gone`. A node the Registry closed by itself (a save failure, a stall) has no kill planned | `EmptyReport`, `MarkEmpty`, `ArmExitWatchdog`, `ApplyExecutorObservations` |
| Ready or Closed → Suspect → Ready | No Suspect state. A node whose lease lapsed stays Active or Closed until the next sweep, but since SE-2343 every request reads it as Dead (`RequireNode`, 409), unless the sweep would keep the lease: a held lease, the start-up hold, a sweep late enough to shield the leases | `ExpireLeases`, `RequireNode`, `LeaseLapsed` |
| Suspect → Dead | The sweep (once per second) marks every Active or Closed node with a lapsed lease Dead and reassigns its units at the end of the same pass | `ExpireLeases`, `ReconcileUnits` |
| Dead → end, epoch retired | The row stays Dead until the node id registers again, which replaces the row at epoch + 1 | `RegisterNode` |

Where the documents and the code differ, the model follows the code:

| Document | Code |
| --- | --- |
| §3.2: a Suspect node gets no new partitions and no handovers | There is no Suspect state. Before SE-2343 `RequireRegularActiveNode` checked the state, not the lease, so a node whose lease lapsed but was not swept yet could still be given work (finding F3). Now `RequireNode` refuses it like a Dead node. `ReassignTarget` runs inside the sweep after the lapsed nodes are Dead, so every Active node it can pick has a live lease |
| §4.3: one heartbeat per second renews the node lease and, piggybacked, the lease of every partition | Two heartbeats on two threads post to the same route. The registration heartbeat (`Liveness = true`) renews the node lease only. The ownership heartbeat renews it too, and its answer names the units the node owns. A unit has no lease of its own |
| §4.4: no heartbeat for `suspectAfter` (3 s) is Suspect, for `leaseTTL` (10 s) is Dead | Only the lease TTL exists: 10 s in `GatewayRegistry`, 15 s as the launcher's default (`CLUSTER_LEASE_TTL_SECONDS`). A transport disconnect changes nothing by itself |
| §4.4: a simulation stall of 15 s closes the node, of 60 s kills it | 45 s and 90 s (`SimulationStallDrain`, `SimulationStallKill`). 10 and 15 min while the node reports loads in flight or has not made a step since it serves (`Loading`, [SE-3181](https://tasks.cometworks.se/tasks/SE-3181)) |
| §4.4 and §9.1: Dead after the lease TTL | Not while a hold applies: a network window holds the lease of a remote node (`LeaseHold`), a region link loss holds its nodes' leases (`LinkLossHeld`, and `ReconcileUnits` leaves their units alone), and the live-process hold keeps a silent node whose host still reports its process for up to 60 s (`LiveProcessHeld`) |
| §4.5 step 3: the fenced node discards and exits when its heartbeat is answered `Fenced` | The same for any 409 on the ownership heartbeat loop, which also posts `nodes/empty`. A refused `nodes/empty` fences a Closed node; a 503 does not |
| §6.6: no exit within `terminateTimeout` (30 s), then SIGTERM, then SIGKILL | The node's exit watchdog ends the process 60 s after the exit was requested. The executor kills an incarnation whose slot says `Kill` |
| §9.5 and §10: `gatewayLossPolicy` keep-running | Until the lease runs out. A node that gets no answer holds (`RegistryUnreachable`: the game thread makes no registry request) and simulates on until its last answered heartbeat is the lease less 1 s old; then it holds its simulation until the next answer (SE-2340, finding F1). In a Gateway outage longer than that every regular node pauses; its clients are disconnected by the outage anyway |
| §4.1: the epoch is a counter per slot | Per node id. An unmanaged cluster (`NodeControl.cs`) gives every launch a new node id, so its epochs stay at 1; a managed deployment reuses the slot's id and counts epochs. The model reuses the id |

## Actors and state

| Model | Meaning | Document | Code |
| --- | --- | --- | --- |
| `rnode[n]` | The Registry's row of node `n`: epoch, state (None before the first registration, Active, Closed, Empty, Dead), age of the node lease in ticks | §3.2, §4.1 | `NodeRegistration` (`Epoch`, `State`, `LeaseExpires`) |
| `urow` | The unit row: owner node, the owner's node epoch, unit epoch (`uepoch`) | GhostGrids "Unit ownership" | `UnitRow` (`Owner`: node and epoch; `Epoch`) |
| `Retiring` | Nodes still Active but draining. `UnitsRetiring.cfg` sets this to `{n2}`, other runs leave it empty | | `Scale.Retiring`, checked by `ReassignTarget` and `RequireUnitTarget` |
| `uprev` | The row's `Previous`: the owner before the last flip and its epoch. Fixed for a behavior | "Node loss and link loss" | `UnitRow.Previous` |
| `gwUp` | The Gateway process, which hosts the Registry, is up | §9.5 | process |
| `stall` | 0 while the Registry answers. Above 0 while a long pass holds the Registry's lock, counting the ticks it has held it (1 + ticks) | | `GatewayRegistry._lock` |
| `backoff[n]` | The slot waits out a spawn backoff | §9.8 | `NodeSlotPlan.RetryAt` |
| `proc[n]` | The node process as it sees itself: Down, Starting (not registered), Up, Closed (told so by a heartbeat answer), Exiting (fenced, exit requested), Leaving (reported Empty, exit requested, not fenced) | §3.2 | process, `m_closed`, `m_fenced`, `m_exitRequested` |
| `epoch[n]` | The epoch the process registered at | §4.1 | `ClusterRuntime.RegistryNodeEpoch` |
| `live[n]` | Unit epoch of the grids the node simulates, 0 if none | | `UnitNodeState` (`Role` sim), the unit's live grids |
| `resuming[n]` | Unit epoch of a resume in progress, 0 if none: the copy is being read, or its build waits in the node's build queue (SE-3016) | | `GhostGrids.Resume`, `Resuming`, `Builds` (`UnitBuildQueue`) |
| `held[n]` | Unit epoch at which the node last held the unit's grids, 0 if none | | the HeldGuard in `GhostGrids.Flip` |
| `hold[n]` | The registry hold: the game thread makes no registry request | §9.5 | `ClusterRuntime.RegistryUnreachable`, `NoteRegistryReachable` |
| `quiet[n]` | Ticks since the node's ownership heartbeat was last answered | §4.3 | `m_heartbeatAnsweredMilliseconds` |
| `mode[n]` | ok; frozen (the whole process stopped and resumes later); stuck (the ownership heartbeat loop hangs in a slow call, the rest runs); stalled (the game thread hangs in one call, the heartbeat threads run) | §9.2 | process; `RegistryLoop`; game thread |
| `recheck[n]` | The game thread ran on after a stall and no heartbeat sent since has been answered | | `LeaseSelfFence.Frame` (a frame gap of 30 s or more) |
| `link[n]` | The node's link to the Gateway | §4.4 | network |

A tick is one heartbeat period (1 s). The Registry's lease ages and the node's `quiet` advance with
the same tick: clock drift is not modeled. A node simulates the unit when its process is up, neither
frozen nor stalled, `live[n] > 0`, and it is not self-fenced: `quiet[n]` is below `TTL - 1`, there is
no `recheck[n]`, and it is not exiting (SE-2340). The code measures `quiet` from the send of the last
answered ownership heartbeat against the lease that answer named (`GatewayRegistry.LeaseGuarantee`:
the TTL, or the rest of a network window that holds the node's lease), and holds at the lease less
1 s, never below half of it (`LeaseSelfFence.FenceAfter`).

## Actions

| Action | Meaning | Document | Code |
| --- | --- | --- | --- |
| `Tick` | A heartbeat period passes. Enabled only when every node that can heartbeat has done so (`Punctual`) and every unreachable node has set its hold after `HoldAfter` periods | §4.3 | the 1 s loops |
| `Spawn`, `SpawnFail`, `BackoffElapsed` | The executor starts the slot's process; the process fails before it registers; the backoff ends | §6.2, §9.8 | `ApplyExecutorObservations`, `SpawnBackoff` |
| `Register` | A new incarnation replaces the row at epoch + 1, Active, with a fresh lease. The unit row of the old epoch now names a lost owner, and the next sweep reassigns it | §4.2 | `RegisterNode` |
| `PBeat` | The ownership heartbeat and its answer: renews the node lease, releases the hold, tells the node that it is Closed, and names the unit's owner at the unit epoch. The owner starts the resume of a unit it does not hold, unless `held` is that epoch; another node closes its grids and drops its resume. A Closed node told Empty leaves (`EmptyHeard`). 409 for a stale epoch, a lapsed lease or a Dead node fences the process | §4.3, §4.5 | `RegistryLoop`, `Heartbeat`, `GhostGrids.Flip` `ReconcileUnit`, `Resume`, `TickFlips` (while `IsServing`, which a Closed node still is) |
| `LBeat` | The registration heartbeat: renews the node lease only. The same 409 | §4.3 | `RegistrationHeartbeat`, `Heartbeat` with `liveness` |
| `BeatTimeout` | A request got no answer: the node holds | §9.5 | `NoteRegistryReachable`, `NoteRegistryFailure` |
| `ClosingAnswer` | With `ClosingFences`: the listener of a Gateway that exits answers a request with a 404 of its own and the node takes it for a refusal | | `ClusterHttp.FromClosedListener` ends this |
| `Sweep` | Every node with a lapsed lease is Dead; at the end of the same pass a lost owner's unit (Dead, Empty, gone or at another epoch) goes to a candidate at the next unit epoch | §4.4, §4.5 | `ExpireLeases`, `ReconcileUnits`, `ReassignTarget`, `UnitNodeLost` |
| `StallKill` | The Registry declares a node Dead that still heartbeats, and reassigns its unit in the same pass. Only while it has seen no frame move: the game thread is stalled, or ran on with no heartbeat answered since (`recheck`), or the ownership heartbeat that carries the frame is silent | §4.4, §9.2 | `ExpireLeases` (`SimulationStallKill`), `ReconcileUnits` |
| `CloseNode` | Active to Closed | §6.5 | `CloseNode`, `Heartbeat` |
| `UnitResumed` | The resume completes and the node simulates the unit. Also in `Leaving`: the resume of a node that already reported Empty runs on | | `GhostGrids.Flip.Resume` (`BuildResumed`, run by `TickBuilds`) |
| `FinalSaveUnit` | A Closed node final-saves the unit whose grids are live and stops them | §6.5 | `GhostGrids.Final` `FinalPass` with `TakeFinals` (waits for a unit in `Resuming`; a close that throws still keeps the save, and a pass that throws runs again), `FinalSavesWritten` (a new pass for a unit that became live after the last one) |
| `MarkEmpty` | A Closed node with no live unit reports Empty. Without `EmptyWaitsResume` a pending resume does not stop it and the Registry does not ask about units. With it the node waits for its resumes, and the Registry answers "not yet" (503, no fence) while the node owns the unit at the row's epoch and `held` is not that epoch. Accepted: `Leaving`; refused (409): `Exiting` | §6.5 | `RegistryLoop` (the drain), `GatewayRegistry.MarkEmpty`, `UnitsHoldingEmpty` (owned at the row's epoch with a newer save by another node or epoch, or a grant into the node) |
| `MarkEmptyLost` | With `LoseAnswers`: the Registry takes the report and its answer is lost. The row is Empty, the process goes on as Closed with its hold set | | `EmptyReport`, `RegistryLoop` (a timed out request) |
| `Exit`, `Kill` | A fenced or Empty process exits by itself; the executor kills the process of a Dead or Empty incarnation, an Empty one not with `ClosedUnplanned` | §4.5, §6.6 | `ArmExitWatchdog`, `PlanKillOfHungNode`, `NodeIncumbentAction.Kill` |
| `Crash`, `Freeze`, `BeatStick`, `GameStall`, `RunOn` | The process dies; stops and later runs on; its ownership heartbeat loop hangs; its game thread hangs. `RunOn` after a game-thread stall sets `recheck` | §9.1, §9.2 | `LeaseSelfFence.Frame` |
| `LinkCut`, `LinkRestore` | The node's link to the Gateway | §4.4 | |
| `GatewayCrash`, `GatewayStart` | The Gateway stops (a crash, a restart, or a Gateway swap onto another build, which exits on purpose); it comes back with its rows and expires nothing for one TTL | §9.5 | `_expiryHoldUntil`, `GatewaySwap.cs` |
| `RegistryStall` | A long pass takes the Registry's lock, right after a sweep: no request is answered and no sweep runs, while the leases keep aging. Bounded by `MaxStalls` | | `PlanRetention` (F5), any long hold of `_lock` |
| `RegistryStallEnd` | The pass lets go of the lock. A pass that held it for half a TTL or more is followed by a sweep that first renews every leased node for one TTL | | `ExpireLeases`, `ShieldLeasesAfterStall` |

The heartbeat exchanges are single steps: the Registry's part and the node's part of one request
happen together. A late or duplicated heartbeat adds nothing here, because the Registry compares
the epoch of each one and a renewal that arrives late only makes a lease longer.

`SelfFenced` is the node's `SimulationHeld`: it holds on `m_fenced` and the lease fence, not on
`m_exitRequested`, so a node that reported Empty holds only once its lease self-fence does
(`EmptyHolds` is the proposal to hold it at once).

## Simplifications and assumptions

- One unit and no flip. The unit may have come by a flip from any node: `uprev` is chosen in `Init`
  and stays. Flips are GhostFlip's.
- Registry writes are durable (ClusterPhases and UnitSaves own a Gateway or Registry that comes back
  without its last writes).
- No lease holds. `LeaseHold` (network window), `LinkLossHeld` and the live-process hold only make a
  lease longer for a known cause; they do not change the order of events.
- A stall kill needs a node whose frames the Registry has not seen move (see `StallKill`), up to
  `MaxStallKills` times, but no particular stall length: 90 s of it, or 15 min in a node's start
  (SE-3181), is any number of ticks here.
- The node closes the grids of a unit the heartbeat answer does not give it in the heartbeat step.
  In the code the game thread does it on its next update.
- The resume is one step from start to grids. Its save is always there; a missing or late save
  is UnitSaves'.
- The spawn halt for a failure every slot shares (`GlobalSpawnHalted`) is left out; it ends when the
  failure window (10 min) passes.
- A stall starts right after a sweep, when no lease has lapsed, and the shield renews every leased
  row. The code renews the leases that were live at the previous sweep, up to 1 s (one tick) before
  the stall began; a lease that lapses in that second is renewed too, and the model does not split
  the tick. The code sees a stall as a sweep that comes half a TTL or more after the one before, on
  the monotonic clock and on the Registry's clock both.
- The World Authority's node row and its own lease are not modeled, and so neither are its warm
  standby (parked before it registers, with an identity receipt at epoch 0) and its heap watch.
- A new process holds nothing.
- Which candidate `ReassignTarget` picks (previous owner, region, a host with a save copy, fewest
  units) is a free choice here; only who is a candidate at all is modeled.
- The Registry's invariant audit reports and changes nothing. It is not modeled.

## Switches

| Switch | TRUE | FALSE |
| --- | --- | --- |
| `ReassignActive` | the sweep hands the unit only to an Active node with a live lease (`ReassignTarget` since the U-F2 fix) | the previous owner first when it is not lost, Closed included (`ReassignTarget` before the fix) |
| `EmptyHolds` | proposed: a node that reported Empty holds its simulation until it exits | the node runs on until it exits or its lease self-fence holds it (as built) |
| `EmptyWaitsResume` | the U-F1 fix as built: the final pass waits for a resume in progress, and the Registry refuses Empty (503, no fence) while the node owns the unit at the row's epoch without having held it there | Empty while a resume runs (before the fix) |

Four more switches are definitions in the module that a configuration can override:

| Switch | Default | Set to the other value |
| --- | --- | --- |
| `LoseAnswers` | FALSE | the answer to an Empty report can get lost (`MarkEmptyLost`) |
| `ClosedUnplanned` | FALSE | the Registry closed the node by itself, so no kill of the Empty process is planned |
| `EmptyHeard` | TRUE, the U-F3 fix as built: a Closed node that a heartbeat tells Empty exits | it acts on Closed only and stays (before the fix) |
| `ClosingFences` | FALSE, the SE-3452 fix as built: the 404 of a closing listener is no answer | it ends the node (before the fix) |

The fixes of F1, F3, F4 and F5 have no switch: they are what the model does (`SelfFenced` and
`recheck`; `Accepted`; `HoldAfter`; `RegistryStallEnd`).

## Properties

| | Property | Promise |
| --- | --- | --- |
| S1 | (removed) | `OwnerNotDead`, "the partition row never names a Dead or Empty incarnation", was the partition form. A unit row may name a lost owner until the sweep reassigns it; U1 is its unit form |
| S2 | `GrantToActive` | The row passes only to a current, Active incarnation, never to a Closed, Empty or Dead node or an old epoch |
| S3 | `GrantToLive` | As S2, and the node's lease has not lapsed (not Suspect) |
| S4 | `DeadIsFinal` | Dead and Empty are final for the epoch; epochs and the unit epoch only grow |
| S5 | `HoldBeforeRelease` | A healthy node that lost the Registry has set its hold before the Registry gives its unit away |
| S6 | `RegistryKnowsLive` | A node simulates the unit only as the Registry's owner, at the unit epoch of its grids or of its own resume in progress: a node whose unit was given away has stopped |
| S7 | `OneSimulating` | At most one node simulates the unit |
| S8 | (removed) | `NoClaimOverCopy`, the proposed fix of F2 |
| S9 | `ReachableNotDead` | A node that keeps its link, never freezes or sticks and is not stall-killed is never declared Dead, whatever the Registry is busy with |
| S10 | `OnlyRefusedFenced` | Only the Registry's own refusal ends a node, never a Gateway that is going away |
| U4 | `GrantToServing` | No sweep assigns a unit to a retiring node |
| U1 | `UnitHandedOver` | After every sweep and every death, the row names no lost owner while there is a candidate |
| L1 | `SuspectResolves` | A node whose lease lapsed heartbeats again or is declared Dead |
| L2 | `ClosedLeaves` | A Closed node becomes Empty or Dead |
| L3 | `DeadProcessEnds` | The process of a Dead or Empty incarnation goes away |
| L4 | `SlotRetried` | A slot whose process is down gets a registered process again |
| L5 | `StaleCopyEnds` | Grids the Registry no longer has as the node's are closed, or the node owns them again |
| U2 | `UnitFindsOwner` | An owner that is lost is replaced |
| U3 | `UnitSimulated` | Some node simulates the unit again and again |

"A node declared Dead never has a write accepted under its old epoch" is S4 together with the guards
the model copies from the code: `RequireNode` refuses every request of another epoch or with a
lapsed lease, and `Heartbeat`, `MarkEmpty` and `CloseNode` refuse a Dead node by name. The unit's
saves and their fence are UnitSaves'.

S5 is about a node that lost the Registry, so it is checked without freezes, stuck loops and stall
kills: a process that was frozen cannot have set anything, and the Registry refuses what it then
tries. It holds when `HoldAfter < TTL`. In the code the hold sets when a registry request times out,
and at the latest once half the lease the last answer named has passed since that heartbeat was sent
(`LeaseSelfFence.HoldDue`, SE-2344), so `HoldAfter` is `TTL \div 2` (finding F4).

S9 is checked without link cuts, freezes, stuck loops and stall kills, the failures that are
allowed to cost a node its lease.

Liveness is checked under `FairSpec`: time passes, the loops of the nodes, the Registry and the
executor run, and an outage ends (a cut link comes back, a frozen or stuck process resumes, the
Gateway is started again). Crashes, cuts, freezes, kills and closes carry no fairness and are
bounded by their constants.

## Code changes followed

| Change | What it does | In the model |
| --- | --- | --- |
| SE-2946 | The partition code is gone; the cluster runs on units only | The `Units` switch, the partition lease, `Claim`, `SaveRefused`, `DrainRelease`, S1 and the partition configurations are gone; `rpart` is `urow`, its generation the unit epoch (`MaxGen` is `MaxUnitEpoch`), `claim` is `resuming`, `Load` is `UnitResumed`, and the action `Resume` of a frozen or stalled process is `RunOn`. `HandoverLease.tla` and its two runs are gone with the partition handover |
| SE-3016 | A node builds the units it resumes over several frames (`unit.buildBudgetMs`); a unit waiting for its build stays in `Resuming` | No transition changes: `resuming[n]` already lasts any number of steps before `UnitResumed` |
| SE-3335 | The grids of a large unit are made over the frames before they enter the world (`GhostGrids.BuildAhead`); the unit stays in `Resuming` | No transition changes, for the same reason: the grids are in no unit and no report until `UnitResumed` |
| SE-2848 | The grids of a large unit also enter the world over several frames, as ghosts that never ran (`GhostGrids.HoldAll`), and one frame starts them all; the target of a flip builds a unit's grids the same way after the end marker, with the unit in `Resuming` | No transition changes: ghosts are in no report, so the unit is neither live nor reported until `UnitResumed`, and `FinalPass` waits for it as for a load |
| [SE-3353](https://tasks.cometworks.se/tasks/SE-3353) | A closing node waits for the other plugins' stop before it reports Empty, at most `drain.pluginStopSeconds` from the close (`PluginStop`). A fenced node doesn't wait | No transition changes: `MarkEmpty` could already come any number of steps after the last final save, and the node keeps heartbeating (`PBeat`, `LBeat`) meanwhile. Its weak fairness, on which L2 rests, now also stands for the time limit: without one, a plugin that hangs would keep the node Closed for good |
| [SE-3181](https://tasks.cometworks.se/tasks/SE-3181) | A closing node that a heartbeat tells Empty exits as after the answer to its report | `MarkEmptyLost`, `EmptyHeard`, `ClosedUnplanned` (U-F3) |
| SE-2943 | Unit mode: the unit row lives on its owner node's lease, `ReconcileUnits` in the sweep, the final pass and the Empty report of a drain | U-F1 and U-F2, the three switches |
| [SE-2727](https://tasks.cometworks.se/tasks/SE-2727) | A managed bundle's ready deadline is the start budget plus the node's catch-up maximum | No transition changes: the deadline makes `Failed` happen only after the node's own bounded wait, and Serving is not a model state |
| [SE-3452](https://tasks.cometworks.se/tasks/SE-3452) | The 404 of a Gateway that is closing its listener counts as no answer (`ClusterHttp`, for every request a node sends). Before, it ended the node like a refusal | `ClosingAnswer` before the fix (`ClosingFences`), `BeatTimeout` since; S10 |
| PR 324, SE-2104 | Gateway swap: the Gateway exits on purpose and another build takes over the registry within seconds | `GatewayCrash` then `GatewayStart`. The new process holds lease expiry for one TTL like any restarted Gateway |
| PR 303, SE-2330 | A control request whose body stops arriving is closed after 15 s (`HttpListenerBodyRead`), without changing the node lease. Before, the node answered no control request while it still heartbeat, and was declared dead after 180 s | One cause less of a node that is Dead while it heartbeats, which is what `StallKill` stands for |
| PR 325, SE-2155; PR 316, [SE-2392](https://tasks.cometworks.se/tasks/SE-2392) | Warm standby World Authority managed by Quasar; the heap watch acts on the live heap | Not modeled (World Authority) |
| SE-2298 | A sweep that comes half a TTL or more late renews the leases that were live at the previous sweep for one TTL before it expires anything | `RegistryStall` and `RegistryStallEnd` (F5) |
| SE-2344 | The registry hold sets at half the named lease without an answer, as well as on a timeout | `HoldAfter == TTL \div 2` (F4) |
| SE-2343 | `RequireNode` refuses a node whose lease lapsed and was not swept yet, by the sweep's own rules (holds, start-up hold, a late sweep shields) | `Accepted`; `ActiveAt`, `Refused`, `MarkEmpty` and `CloseNode` use it (F3) |
| SE-2340 | The self-fence: a regular node skips its session update once its last answered ownership heartbeat is the lease less 1 s old, after a frame gap of 30 s until a heartbeat sent after it is answered, and from a 409 until it exits. The heartbeat answer names the lease (`LeaseMilliseconds`) | `SelfFenced`, `recheck`, `GameStall`; `StallKill` needs a node whose frames the Registry has not seen move (F1) |

## Runs

TLC 2.19 (tla2tools v1.7.4). All runs have two nodes. Constants are `TTL`, `HoldAfter`
(`TTL \div 2`), then the budgets: crashes, faults (freeze, stuck loop or game-thread stall), stall
kills, link cuts, Gateway crashes, spawn failures, closes, Registry stalls; then `MaxUnitEpoch`. The
safety runs use node symmetry and `UnitEpochBound`. The rows not marked CI are the manual runs.

2026-12-21, msi (Linux, 20 cores), after SE-2946: `check.sh -j 3 NodeLifecycle` with 4 workers and
6 GB heap per run, 10 of 10 as expected, the CI set in about 2 min. The configurations that existed
before give the state counts of their `Units = TRUE` runs on 2026-12-20: the partition lease never
aged in unit mode, so removing it removed no state. The manual rows: `UnitsStallLive` with 4 workers
and 6 GB, `UnitsFixedLarge` with 14 workers and 16 GB.

| Configuration | Constants | Switches | Checks | Result | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- | --- | --- |
| `UnitsEmptyRace.cfg` (CI) | 3, 1; 1, 0, 0, 0, 0, 0, 1, 0; 4 | `ReassignActive` | S7 | violated (U-F1) | 16,623, 4,056 | 1 s |
| `UnitsClosedPrevious.cfg` (CI) | 3, 1; 1, 0, 0, 0, 0, 0, 1, 0; 4 | `EmptyWaitsResume` | S2 | violated (U-F2) | 2,135, 672 | 1 s |
| `UnitsRetiring.cfg` (CI) | 3, 1; 1, 0, 0, 0, 0, 0, 1, 0; 4 | `ReassignActive`, `EmptyWaitsResume`, `Retiring = {n2}` | S2, U1, U4 | pass | 33,046, 7,254 | 1 s |
| `UnitsEmptyHolds.cfg` (CI) | 3, 1; 1, 0, 0, 0, 0, 0, 1, 0; 4 | `ReassignActive`, `EmptyHolds` | S7 | pass | 29,722, 6,192 | 1 s |
| `UnitsMain.cfg` (CI) | 3, 1; 1, 1, 0, 1, 0, 0, 0, 1; 4 | `ReassignActive`, `EmptyWaitsResume` | S2, S3, S4, S6, S7, U1 | pass | 3,766,600, 790,844 | 13 s |
| `UnitsFixed.cfg` (CI) | 3, 1; 1, 1, 0, 1, 0, 0, 1, 0; 4 | `ReassignActive`, `EmptyWaitsResume` | S2, S3, S4, S6, S7, U1 | pass | 7,740,312, 1,438,876 | 26 s |
| `UnitsHold.cfg` (CI) | 2, 1; 1, 0, 0, 1, 1, 0, 1, 0; 4 | `ReassignActive`, `EmptyWaitsResume` | S5 | pass | 1,765,146, 372,544 | 6 s |
| `UnitsStallKill.cfg` (CI) | 3, 1; 0, 1, 1, 0, 0, 0, 1, 0; 4 | `ReassignActive`, `EmptyWaitsResume` | S2, S3, S4, S6, S7, U1 | pass | 167,330, 32,806 | 2 s |
| `UnitsStall.cfg` (CI) | 2, 1; 1, 0, 0, 0, 1, 0, 1, 2; 4 | `ReassignActive`, `EmptyWaitsResume` | S2, S3, S4, S9, U1 | pass | 1,019,356, 235,024 | 4 s |
| `UnitsStallTtl4.cfg` (CI) | 4, 2; 0, 0, 0, 0, 1, 0, 1, 2; 4 | `ReassignActive`, `EmptyWaitsResume` | S2, S3, S4, S6, S7, S9, U1 | pass | 512,098, 124,922 | 4 s |
| `UnitsFixedLive.cfg` (CI) | 3, 1; 1, 0, 0, 1, 0, 0, 1, 0; 4 | `ReassignActive`, `EmptyWaitsResume` | L1 to L5, U2, U3 | pass | 876,640, 178,684 | 99 s |
| `UnitsStallLive.cfg` | 2, 1; 1, 0, 0, 0, 0, 0, 1, 1; 4 | `ReassignActive`, `EmptyWaitsResume` | L1 to L5, U2, U3 | pass | 317,496, 76,512 | 59 s |
| `UnitsFixedLarge.cfg` | 3, 1; 1, 1, 1, 1, 1, 1, 1, 1; 5 | `ReassignActive`, `EmptyHolds` | S2, S3, S4, S6, S7, U1 | pass | 1,509,371,146, 277,655,266 | 1,541 s |

2026-12-25, a test host (Linux, 32 cores), SE-3181, 4 workers and 4 GB heap per run. The earlier configurations give the same
results as before.

| Configuration | Constants | Switches | Checks | Result | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- | --- | --- |
| `UnitsLostEmptyBefore.cfg` (CI) | as `UnitsFixedLive` | `LoseAnswers`, `ClosedUnplanned`, not `EmptyHeard` | L3 | violated (U-F3) | 168,519, 45,249 | 5 s |
| `UnitsLostEmpty.cfg` (CI) | as `UnitsFixedLive` | `LoseAnswers`, `ClosedUnplanned` | L1 to L5, U2, U3 | pass | 944,324, 199,324 | 81 s |
| `UnitsLostEmptySafe.cfg` (CI) | as `UnitsFixed` | `LoseAnswers`, `ClosedUnplanned` | S2, S3, S4, S6, S7, U1 | pass | 8,578,884, 1,632,924 | 19 s |

2027-01-01, a test host (Linux), SE-3452, 4 workers and 4 GB heap per run.

| Configuration | Constants | Switches | Checks | Result | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- | --- | --- |
| `UnitsGatewaySwapBefore.cfg` (CI) | 3, 1; 1, 0, 0, 1, 1, 0, 1, 0; 4 | `ReassignActive`, `EmptyWaitsResume`, `ClosingFences` | S10 | violated (SE-3452) | 82, 65 | 1 s |
| `UnitsGatewaySwap.cfg` (CI) | 3, 1; 1, 0, 0, 1, 1, 0, 1, 0; 4 | `ReassignActive`, `EmptyWaitsResume` | S2, S3, S4, S6, S7, S10, U1 | pass | 2,369,710, 512,892 | 6 s |

The state counts of the runs that end in a violation vary a little between runs, and so do the
length and the steps of their traces.

`TTL = 2` is the smallest lease that tells "lapsed" from "one heartbeat late". The runs that check
S6 and S7 use `TTL = 3` or more, so that a healthy node, whose heartbeat is at most one tick old, is
not at the self-fence already. `UnitsStallTtl4` has `TTL = 4`, where a stall of one tick stays under
the shield's threshold. Each budget raised from 0 to 1 multiplies the states by 3 to 10.

`UnitsMain` has no close, so the race of U-F1 can't happen there; `UnitsFixed` and the stall runs
have one.

Runs before SE-2946 (2026-12-05 to 2026-12-20, on sirius, sdx1 and msi) also checked the partition
row: S1 to S9 and L1 to L5 in eleven partition configurations and the combined Handover check in
two. Their tables are in this README at `f8be0742`.

## Findings

### F1. A node whose lease was given away keeps simulating (S6, S7)

Ticket: [SE-2340](https://tasks.cometworks.se/tasks/SE-2340), fixed by the self-fence

Before the fix: the owner's link to the Gateway is cut, the node sets its hold, the lease lapses,
the Registry declares it Dead and gives what it owned to another node, which loads it from its save.
The first node still simulates. The hold stopped registry requests and nothing else; no code on the
node compared the time since the last answered heartbeat with the lease. The stale copy ends when
the node reaches the Registry again (409, discard, exit) or the executor kills it, and neither is
bounded while the cut lasts. The runs then used the partition row; the unit row moves on the same
lapse, so the defect and the fix are the same for units.

The fix (SE-2340): the heartbeat answer names the lease, and a regular node skips its session
update once the lease less 1 s has passed since it sent its last answered heartbeat, until the next
answer. With it S6 and S7 hold (`UnitsMain`, `UnitsFixed`). The stall kill declares Dead a node that
still heartbeats, so the lease alone does not cover it. The stall kill needs a game thread that
reported no frame for 90 s, so the node also holds after a frame gap of 30 s until a heartbeat sent
after the gap is answered: a stall-killed node gets 409 for it. `UnitsStallKill` passes with a
game-thread stall and a stall kill. In a Gateway outage longer than the lease every regular node
pauses until the Gateway answers again; its clients go through the Gateway and are disconnected by
the outage anyway.

Self-test `lease-self-fence` and rig scenario `P1-SELF-FENCE` (a registry cut by
`CLUSTER_TEST_REGISTRY_CUT_FILE`).

### F2. A node is granted a claim of a partition it still simulates

Ticket: [SE-2342](https://tasks.cometworks.se/tasks/SE-2342), fixed. A partition-only race between
the partition lease and the node lease; its runs used the partition row until SE-2946 (last commit
with them `f8be0742`). A unit has no lease of its own.

### F3. A node whose lease lapsed is still given work (S3)

Ticket: [SE-2343](https://tasks.cometworks.se/tasks/SE-2343), fixed

Before the fix a node frozen for longer than the TTL resumed and was granted the released partition
before a heartbeat of it arrived or the sweep ran: `RequireRegularActiveNode` checked the state, not
the lease, and the code has no Suspect state. Its heartbeat also renewed a lapsed lease that other
readers had already taken as gone.

The fix (SE-2343): `RequireNode` refuses a node whose lease lapsed, as it refuses a Dead one, and
the sweep's own rules decide what lapsed: a lease held by a network window or the live-process hold,
any lease in the start-up hold of a restarted Gateway, and every lease when the next sweep will
shield them (it comes half a TTL late by both clocks, SE-2298) are not lapsed. The simulation stall
kill stays the sweep's. In the model this is `Accepted`. `ReassignTarget` runs inside the sweep
after the lapsed nodes are Dead, so it picks only nodes with a live lease, and S3 holds in every
configuration that checks S2. Self-test
`lease-lapse-final`.

### F4. The hold can come after the lease with a short TTL (S5)

Ticket: [SE-2344](https://tasks.cometworks.se/tasks/SE-2344), fixed

Before the fix the hold of a node on a silently dropping link set only when a request timed out, up
to 11 s after the last answered heartbeat (1 s period, 10 s HTTP timeout). That preceded the
Registry's verdict with the launcher's 15 s lease and not with `GatewayRegistry`'s own default of
10 s, and with `HoldAfter = TTL` the model gave the row away before the node had set its hold.

The fix (SE-2344): the node sets the hold once half the lease its last answer named has passed since
that heartbeat was sent, whatever the HTTP timeouts are. `HoldAfter` is `TTL \div 2`, and S5 holds in
`UnitsHold`. Self-test `lease-self-fence` measures both against the real Registry with a 10 s lease:
the hold by the timeout alone comes 1 s after the lapse, the hold at half the lease 5 s before it.

### F5. A long pass in the Registry kills the nodes it kept waiting (S9)

Ticket: [SE-2298](https://tasks.cometworks.se/tasks/SE-2298), fixed on `main` by PR 339

Before the fix the model, without the shield, violated S9 in 8 steps: a node heartbeats, a pass
takes the Registry's lock, a tick passes and the node's lease lapses while its heartbeat waits. The
pass lets go, the sweep gets the lock before the heartbeat and declares the node Dead, and the
heartbeat is answered 409. Found in a rehearsal of the live backup's restore: on the first load
`PlanRetention` brought about 99,000 archived saves back into memory and held the lock for 16 s,
past the World Authority's 10 s lease, and the WA exited on the 409. `Monitor` is not fair, so which
waiter gets the lock first is luck.

With the shield S9 holds, with the other properties, in `UnitsStall` (two stalls, a node crash, a
Gateway crash and a close) and in `UnitsStallTtl4` (`TTL = 4`, where a stall of one tick stays under
the threshold and is not shielded). `UnitsStallLive` checks the liveness properties with a stall.

The self-test `lease-stall-shield` replays it in the code: a pass holds the lock for 3 s against a
2 s lease while the sweep loop waits. Without the shield the next heartbeat gets "Node 'wa-1' epoch
1 is dead"; with it both nodes stay Active, and the WA, once it stops heartbeating, is Dead one TTL
later.

### The combined check

`HandoverLease.tla`, the partition handover model with a node that can be cut off, showed F1 and F3
from the handover's side. Its runs used the partition row until SE-2946 (last commit with them
`f8be0742`).

### U-F1. A node that reported Empty still simulates a unit the Registry has given away (S7)

SE-2943, fixed. 12 steps in `UnitsEmptyRace`: n1 owns the unit, crashes and registers again; the
sweep gives the unit to n1's new epoch; n1 is closed; its next heartbeat names the unit and the
resume starts; the final pass skips the unit (no live grids yet) and n1 reports Empty, which the
Registry accepts; the resume completes and n1 simulates; the sweep sees an Empty owner and gives the
unit to n2, which resumes it. Both simulate until n1 exits or its lease self-fence holds it (up to
`TTL - 1`). A flip into a node that is closed meanwhile ends the same way: `OnUnitReport` commits the
grant on the target's report whatever its state, and `NodeScaling.ScaleInPass` counts owned units
only, not grants into the node.

Fixes, any one of which passes here: hold the simulation once Empty is posted (`EmptyHolds`, in
`SimulationHeld`); have `FinalSavesWritten` wait for units that are still resuming or became live
after the pass; or have `MarkEmpty` refuse while the node owns or is granted a unit. Fixed with the
last two (`EmptyWaitsResume`): `FinalPass` waits for a unit in `Resuming` and `FinalSavesWritten`
runs a new pass for a unit that became live after the last one; `MarkEmpty` answers 503 while
`UnitsHoldingEmpty` finds a unit the node owns at the row's epoch without its save there (when the
save holds grids) or a grant into the node. A unit the node never builds holds it until the drain is
forced. Self-test `unit-empty-holds`.

### U-F2. The sweep can give a unit to a Closed previous owner (S2)

SE-2943, fixed. `ReassignTarget` took `Previous` when `!UnitNodeLost(Previous)`, which is true for
a Closed node. That node is draining: it resumes the unit and final-saves it again, or (U-F1) has
already reported Empty. With `ReassignActive` (Active nodes only, as `LiveUnitNode` checks) the run
passes. Fixed: `ReassignTarget` takes `Previous` only when `LiveUnitNode` names it at the same epoch
and it is not retiring (self-test `unit-control-closed-previous`).

MarkEmpty followed by the next sweep is no two-copy window by itself: the final pass stopped every
live unit before the Empty report, so between the report and the sweep nobody simulates the unit
(at most one sweep of downtime). The only two-copy window the model finds is U-F1.

### U-F3. A node whose Empty answer got lost never exits (L3)

[SE-3181](https://tasks.cometworks.se/tasks/SE-3181), fixed. `UnitsLostEmptyBefore`: a node is closed, saves its unit
and reports Empty; the Registry takes the report and the request times out at the node. Its next heartbeats are answered
Empty, but the node acted on Closed only, so it ran on and renewed its lease. A planned drain healed that by itself, as
`MarkEmpty` turns the slot's `Draining` into `Kill`. A node the Registry had closed by itself kept its slot for good.

The fix: a node that has sent its report takes an Empty heartbeat answer as the lost one and exits
(`EmptyReport`). Self-test `lost-empty-answer`, rig
`Test/lost_empty_answer_scenario.py`.

If the Gateway stops for good before that heartbeat, nobody tells the node, and it runs on until it is killed.

### Found while reading, outside the model

[SE-2411](https://tasks.cometworks.se/tasks/SE-2411), fixed: the content of a startup partition
whose claim was refused stayed in the node's world through the voxel catch-up wait. Partition-only;
the code is gone with SE-2946.

### Handed to other models

- Whether a node that is Dead at the Registry but can still reach the World Authority or other
  nodes has everything it sends there refused (WaLedger, VoxelJournal).
- `GatewayStart` renews every lease for one TTL. A Registry that comes back without its last writes
  can meet nodes that hold grids at unit epochs it does not know (ClusterPhases).
