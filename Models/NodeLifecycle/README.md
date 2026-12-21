# NodeLifecycle model

[Maintenance](../Maintenance/README.md) models the planned pause around WA and Gateway swaps.
It covers game-thread acknowledgments, the restart marker and the conditions for resuming play.

`NodeLifecycle.tla` models the life of a regular node as the Registry sees it and as the node process
sees it: registration and epochs, the two heartbeats, the node lease and the partition lease, the
lease sweep, what a node does when the Registry stops answering or refuses it, close and drain, and
the respawn of its slot. One partition stands for everything a node owns. Handovers, the save
catalog and the cluster phases belong to other models.

`HandoverLease.tla` is the Handover model of Models 1 with a node that can be cut off from the
Gateway and run on. It checks the one-live-copy invariant across both models
([The combined check](#the-combined-check)).

The model showed that the code did not stop a node whose lease lapsed, which the Handover model
assumes (F1, fixed by SE-2340), and it found two smaller defects. It also reproduces SE-2298, a long pass in the Registry
that killed the nodes whose heartbeats waited behind it (F5). See [Findings](#findings).

## Sources

- `clustering-plan/Plan/Orchestration.md` §3.2 (node FSM), §4 (join, heartbeats and leases, failure
  detection, zombie fencing), §6 (node lifecycle), §7 (replacement, hot spares), §9.1 to §9.3, §9.8
- `ClusterRegistry/GatewayRegistry.cs`: `RegisterNode`, `Heartbeat`, `ExpireLeases`, `ClaimPartition`,
  `ClaimRecoveries`, `CloseNode`, `MarkEmpty`, `ReleasePartition`, `RegisterSave`, `RequireNode`,
  `RequireRegularActiveNode`, `ApplyExecutorObservations`, `SpawnBackoff`
- `ClusterRegistry/DirectGateway.cs`: `StartLeaseExpiry`, the `/registry/nodes/heartbeat` route
- `ClusterRegistry/LiveProcessHold.cs`, `MultiHost.cs` (`LeaseHeld`)
- `ClusterRegistry/StallShield.cs` (`ShieldLeasesAfterStall`) and `PlanRetention`, the long pass of F5
- `Shared/Cluster/PartitionPersistence.cs`: `RegistryLoop`, `NoteRegistryReachable`,
  `FenceForRejection`, `ReplicationLoop`, `LoadRecovery`, the lost-ownership discard in `Update`,
  `RegisterNodeAndClaims`, `VoxelBehindHoldsClaims`, `RecoveryLoading`
- `Shared/Cluster/VoxelJournalService.cs` (`WaitForCatchUp`, `Behind`), `SaveSequencePolicy.cs`,
  `HttpListenerBodyRead.cs`
- `ClusterRegistry/GatewaySwap.cs` and `Docs/Gateway/GatewaySwap.md`
- `Shared/Cluster/ClusterRuntime.cs`: `RegistrationHeartbeat`, `ArmExitWatchdog`, `FailNode`
- `Shared/Cluster/LeaseSelfFence.cs`, `PartitionPersistence.SimulationHeld`, `Shared/Patches/MySessionPatch.cs`
  (`BeforeUpdate`) and `GatewayRegistry.LeaseGuarantee`: the self-fence of SE-2340
- `Shared/Cluster/SaveRetryPolicy.cs`: `RegistryUnreachable`, `RegistryNoAnswer`, `RegistryHoldPolicy`

### The node FSM as built

Orchestration §3.2 has one FSM with twelve states, kept by the Registry and mirrored by the node. The
code (`main` at `4d84a7d`) keeps three partial views instead:

- the Registry's `NodeState`: Active, Closed, Empty, Dead;
- the slot's `SpawnState`, reported by the executor: Missing, Spawning, Ready, Failed, Gone;
- the node's own state string (`ClusterRuntime.SetNodeState`): Registering, Registered, Serving,
  Standby, Failed, and the flags `m_closed`, `m_fenced`, `m_exitRequested`.

| Orchestration §3.2 | As built | Code |
| --- | --- | --- |
| Requested → Spawning | A slot with `Desired = Wanted` is launched by the executor, which reports `Spawning` | `NodeSlotPlan`, `ApplyExecutorObservations`; `NodeControl.cs` plans the slots of an unmanaged cluster |
| Spawning → Joining → Syncing | One step for the Registry: `RegisterNode` creates the row as Active with a fresh lease. The admission checks (version, hashes, token) run before it | `RegisterNode`, `RequireAdmissible` |
| Syncing → Ready | No state. The row is Active from registration; the heartbeat's `Serving` flag keeps placement away until the node serves. The node reports Serving once its voxel replica has caught up with the World Authority: it waits while the replay makes progress, 120 s without progress or 1200 s in all at most, then serves anyway | `Heartbeat` (`current.Serving`), `ManagedNodeReady`, `RegisterNodeAndClaims`, `VoxelJournalService.WaitForCatchUp` |
| Spawning or Joining → Failed, retried with backoff | The executor reports `Failed`; the slot counts it and waits `SpawnBackoff` (5 s doubling to 10 min). A node that is refused or gets no answer for `nodeReadyTimeout` exits by itself. Quasar.Host kills a node that is not Serving within the bundle's `readyTimeoutSeconds` (`ready_timeout`); a managed deploy sets it to the start budget plus the catch-up maximum it gives the node, 600 + 1200 s ([SE-2727](https://tasks.cometworks.se/tasks/SE-2727)) | `ApplyExecutorObservations`, `SpawnBackoff`, `ClusterRuntime.FailNode`, `Cli/managed_deployment.py` (`NODE_READY_TIMEOUT_SECONDS`) |
| Ready → Closed | `CloseNode` (rotation, operator), a save failure reported in a heartbeat, a simulation stall of 45 s | `CloseNode`, `Heartbeat` |
| Closed → Empty | The node posts `nodes/empty` once it holds nothing; the Registry requires Closed and no row | `MarkEmpty`, `RegistryLoop` |
| Empty → Terminating → Gone | The node exits by itself (exit watchdog, 60 s); the slot's incumbent is marked `Kill` and the executor reports `Gone` | `MarkEmpty`, `ArmExitWatchdog`, `ApplyExecutorObservations` |
| Ready or Closed → Suspect → Ready | No Suspect state. A node whose lease lapsed stays Active or Closed until the next sweep, but since SE-2343 every request reads it as Dead (`RequireNode`, 409), unless the sweep would keep the lease: a held lease, the start-up hold, a sweep late enough to shield the leases | `ExpireLeases`, `RequireNode`, `LeaseLapsed` |
| Suspect → Dead | The sweep (once per second) marks every Active or Closed node with a lapsed lease Dead and releases its rows in the same pass | `ExpireLeases` |
| Dead → end, epoch retired | The row stays Dead until the node id registers again, which replaces the row at epoch + 1 | `RegisterNode` |

Where the documents and the code differ, the model follows the code:

| Document | Code |
| --- | --- |
| §3.2: a Suspect node gets no new partitions and no handovers | There is no Suspect state. Before SE-2343 `RequireRegularActiveNode` checked the state, not the lease, so a node whose lease lapsed but was not swept yet was still given a recovery claim (finding F3) and accepted as a handover target. Now `RequireNode` refuses it like a Dead node |
| §4.3: one heartbeat per second renews the node lease and, piggybacked, the lease of every partition | Two heartbeats on two threads post to the same route. The registration heartbeat (`Liveness = true`) renews the node lease only. The persistence heartbeat renews the node lease and the lease of every partition it reports at the row's generation |
| §4.4: no heartbeat for `suspectAfter` (3 s) is Suspect, for `leaseTTL` (10 s) is Dead | Only the lease TTL exists: 10 s in `GatewayRegistry`, 15 s as the launcher's default (`CLUSTER_LEASE_TTL_SECONDS`). A transport disconnect changes nothing by itself |
| §4.4: a simulation stall of 15 s closes the node, of 60 s kills it | 45 s and 90 s (`SimulationStallDrain`, `SimulationStallKill`), longer while the node loads recoveries |
| §4.4 and §9.1: Dead after the lease TTL | Not while a hold applies: a network window holds the lease of a remote node (`LeaseHold`), and the live-process hold keeps a silent node whose host still reports its process for up to 60 s (`LiveProcessHeld`) |
| §4.5 step 3: the fenced node discards and exits when its heartbeat is answered `Fenced` | The same for any 409 on the persistence heartbeat loop, which also posts the drain releases and `nodes/empty`. A refused `nodes/empty` fences a Closed node |
| §4.5 step 3: the heartbeat answer tells a node what it lost | The answer lists the partitions the Registry has for the node. The node compares its copies by partition id only, not by generation (finding F2) |
| §6.6: no exit within `terminateTimeout` (30 s), then SIGTERM, then SIGKILL | The node's exit watchdog ends the process 60 s after the exit was requested. The executor kills an incarnation whose slot says `Kill` |
| §9.5 and §10: `gatewayLossPolicy` keep-running | Until the lease runs out. A node that gets no answer holds its topology (no split, merge or new partition id) and simulates on until its last answered heartbeat is the lease less 1 s old; then it holds its simulation until the next answer (SE-2340, finding F1). In a Gateway outage longer than that every regular node pauses; its clients are disconnected by the outage anyway |
| §4.1: the epoch is a counter per slot | Per node id. An unmanaged cluster (`NodeControl.cs`) gives every launch a new node id, so its epochs stay at 1; a managed deployment reuses the slot's id and counts epochs. The model reuses the id |

## Actors and state

| Model | Meaning | Document | Code |
| --- | --- | --- | --- |
| `rnode[n]` | The Registry's row of node `n`: epoch, state (None before the first registration, Active, Closed, Empty, Dead), age of the node lease in ticks | §3.2, §4.1 | `NodeRegistration` (`Epoch`, `State`, `LeaseExpires`) |
| `rpart` | The partition's ownership row: node, node epoch, generation, age of the partition lease. `"no node"` when released | §3.3 | `PartitionOwnership` |
| `gwUp` | The Gateway process, which hosts the Registry, is up | §9.5 | process |
| `stall` | 0 while the Registry answers. Above 0 while a long pass holds the Registry's lock, counting the ticks it has held it (1 + ticks) | | `GatewayRegistry._lock` |
| `backoff[n]` | The slot waits out a spawn backoff | §9.8 | `NodeSlotPlan.RetryAt` |
| `proc[n]` | The node process as it sees itself: Down, Starting (not registered), Up, Closed (told so by a heartbeat answer), Exiting (fenced or Empty, exit requested) | §3.2 | process, `m_closed`, `m_fenced`, `m_exitRequested` |
| `epoch[n]` | The epoch the process registered at | §4.1 | `ClusterRuntime.RegistryNodeEpoch` |
| `live[n]` | Generation of the live copy the node holds, 0 if none | Partitioning §3.1 | `m_owned` |
| `claim[n]` | Generation of a granted recovery claim that is not loaded yet | §9.1 | `m_claimedPending`, `m_recoveries` |
| `hold[n]` | The registry hold: no split, merge or new partition id | §9.5 | `PartitionManager.RegistryHold`, `ClusterRuntime.RegistryUnreachable` |
| `quiet[n]` | Ticks since the node's persistence heartbeat was last answered | §4.3 | `m_heartbeatAnsweredMilliseconds` |
| `mode[n]` | ok; frozen (the whole process stopped and resumes later); stuck (the persistence heartbeat loop hangs in a slow call, the rest runs); stalled (the game thread hangs in one call, the heartbeat threads run) | §9.2 | process; `RegistryLoop`; game thread |
| `recheck[n]` | The game thread ran on after a stall and no heartbeat sent since has been answered | | `LeaseSelfFence.Frame` (a frame gap of 30 s or more) |
| `link[n]` | The node's link to the Gateway | §4.4 | network |

A tick is one heartbeat period (1 s). The Registry's lease ages and the node's `quiet` advance with
the same tick: clock drift is not modeled. A node simulates the partition when its process is up,
neither frozen nor stalled, `live[n] > 0`, and it is not self-fenced: `quiet[n]` is below `TTL - 1`,
there is no `recheck[n]`, and it is not exiting (SE-2340). The code measures `quiet` from the send of
the last answered ownership heartbeat against the lease that answer named (`LeaseGuarantee`: the
TTL, or the rest of a network window that holds the node's lease), and holds at the lease less 1 s,
never below half of it (`LeaseSelfFence.FenceAfter`).

## Actions

| Action | Meaning | Document | Code |
| --- | --- | --- | --- |
| `Tick` | A heartbeat period passes. Enabled only when every node that can heartbeat has done so (`Punctual`) and every unreachable node has set its hold after `HoldAfter` periods | §4.3 | the 1 s loops |
| `Spawn`, `SpawnFail`, `BackoffElapsed` | The executor starts the slot's process; the process fails before it registers; the backoff ends | §6.2, §9.8 | `ApplyExecutorObservations`, `SpawnBackoff` |
| `Register` | A new incarnation replaces the row at epoch + 1, Active, with a fresh lease. Rows of the old epoch stay until their lease lapses or they are claimed | §4.2 | `RegisterNode` |
| `PBeat` | The persistence heartbeat and its answer: renews the node lease and the reported partition's lease, releases the hold, tells the node that it is Closed, drops a copy or a claim the Registry does not have for the node. 409 for a stale epoch or a Dead node fences the process | §4.3, §4.5 | `RegistryLoop`, `Heartbeat` |
| `LBeat` | The registration heartbeat: renews the node lease only. The same 409 | §4.3 | `RegistrationHeartbeat`, `Heartbeat` with `liveness` |
| `BeatTimeout` | A request got no answer: the node holds its topology | §9.5 | `NoteRegistryReachable`, `NoteRegistryFailure` |
| `Sweep` | Every node with a lapsed lease is Dead; the row is released at generation + 1 when its owner is one of them or its own lease lapsed | §4.4, §4.5 | `ExpireLeases` |
| `StallKill` | The Registry declares a node Dead that still heartbeats, and releases its row. Only while it has seen no frame move: the game thread is stalled, or ran on with no heartbeat answered since (`recheck`), or the ownership heartbeat that carries the frame is silent | §4.4, §9.2 | `ExpireLeases` (`SimulationStallKill`) |
| `CloseNode` | Active to Closed | §6.5 | `CloseNode`, `Heartbeat` |
| `Claim` | An Active node is given the row at generation + 1 unless a live owner holds it. A node asks for recovery claims only below its capacity and, for up to 120 s, only while its voxel replica is not behind | §9.1 | `ClaimRecoveries`, `ClaimPartition`, `ReplicationLoop`, `BelowRecoveryCapacity`, `VoxelBehindHoldsClaims` |
| `Load` | The game thread loads the claimed partition. Until the load completes the node saves nothing of the partition, refuses its capture and reports the claim without members | §9.1 | `LoadRecovery`, `RecoveryLoading` |
| `SaveRefused` | A save registration is refused for ownership, and the node closes the stale copy. A refusal because the SaveId is catalogued with other content does not count: the node continues at a free sequence number | §4.5 | `RegisterSave`, `SaveSequencePolicy.IsContentConflict`, the fenced-orphan purge |
| `DrainRelease`, `MarkEmpty` | A Closed node releases its partition unowned, then reports Empty. A refused `MarkEmpty` fences it | §6.5 | `ReleasePartition`, `MarkEmpty`, `RegistryLoop` |
| `Exit`, `Kill` | A fenced or Empty process exits by itself; the executor kills the process of a Dead or Empty incarnation | §4.5, §6.6 | `ArmExitWatchdog`, `PlanKillOfHungNode`, `NodeIncumbentAction.Kill` |
| `Crash`, `Freeze`, `BeatStick`, `GameStall`, `Resume` | The process dies; stops and later runs on; its persistence heartbeat loop hangs; its game thread hangs. `Resume` after a game-thread stall sets `recheck` | §9.1, §9.2 | `LeaseSelfFence.Frame` |
| `LinkCut`, `LinkRestore` | The node's link to the Gateway | §4.4 | |
| `GatewayCrash`, `GatewayStart` | The Gateway stops (a crash, a restart, or a Gateway swap onto another build, which exits on purpose); it comes back with its rows and expires nothing for one TTL | §9.5 | `_expiryHoldUntil`, `GatewaySwap.cs` |
| `RegistryStall` | A long pass takes the Registry's lock, right after a sweep: no request is answered and no sweep runs, while the leases keep aging. Bounded by `MaxStalls` | | `PlanRetention` (F5), any long hold of `_lock` |
| `RegistryStallEnd` | The pass lets go of the lock. A pass that held it for half a TTL or more is followed by a sweep that first renews every leased node and the partition for one TTL | | `ExpireLeases`, `ShieldLeasesAfterStall` |

The heartbeat exchanges are single steps: the Registry's part and the node's part of one request
happen together. A late or duplicated heartbeat adds nothing here, because the Registry compares
the epoch and the generation of each one and a renewal that arrives late only makes a lease longer.

## Simplifications and assumptions

- One partition, and no handover. The combined check covers a node death during a handover.
- Registry writes are durable (Models 5 owns a Gateway that comes back without its last minute).
- No lease holds. `LeaseHold` (network window) and the live-process hold only make a lease longer
  for a known cause; they do not change the order of events.
- A stall kill needs a node whose frames the Registry has not seen move (see `StallKill`), up to
  `MaxStallKills` times, but no particular stall length: 90 s of it is any number of ticks here.
- A refused save registration closes the stale copy in one step; the code needs three refusals.
- The discard of a copy the heartbeat answer does not list happens in the heartbeat step. In the
  code the game thread does it on its next update.
- The spawn halt for a failure every slot shares (`GlobalSpawnHalted`) is left out; it ends when the
  failure window (10 min) passes.
- A managed deployment releases the rows of a restarted incarnation at registration
  (`ReplaceRestartedIncarnation`). The model keeps them until they lapse or are claimed, as an
  unmanaged Registry does. Both let another node claim them at once.
- A stall starts right after a sweep, when no lease has lapsed, and the shield renews every leased
  row. The code renews the leases that were live at the previous sweep, up to 1 s (one tick) before
  the stall began; a lease that lapses in that second is renewed too, and the model does not split
  the tick. The code sees a stall as a sweep that comes half a TTL or more after the one before, on
  the monotonic clock and on the Registry's clock both.
- The World Authority's node row and its own lease are not modeled, and so neither are its warm
  standby (parked before it registers, with an identity receipt at epoch 0) and its heap watch.
- A new process holds nothing. In the code a restarted node loads its assigned saves before it
  registers and then claims those partitions (the startup claim). A claim that is refused leaves
  the loaded content as a startup-fenced copy until a registry probe or refused saves have it
  purged. The model has the claim and no such copy ([SE-2411](https://tasks.cometworks.se/tasks/SE-2411)
  is about it).
- A node that holds its recovery claims back has no variable. `Claim` carries no fairness, so a
  node that does not claim for a while (at capacity, voxel replica behind) is already a behavior,
  and no property depends on who claims first.
- The Registry's invariant audit (duplicate, abandoned) reports and changes nothing. It is not
  modeled.

## Switches

None. The fixes of F2 (SE-2342, formerly the switch `StaleCopyFence`) and F3 (SE-2343, formerly
`LapseIsFinal`) are what the model does: `PBeat` and `Claim` for F2; `Accepted` in NodeLifecycle,
`LeaseLapse` and `Beat` in `HandoverLease.tla` for F3.

## Properties

| | Property | Promise |
| --- | --- | --- |
| S1 | `OwnerNotDead` | The row never names an incarnation that is Dead or Empty: every way to Dead releases the row in the same step |
| S2 | `GrantToActive` | The row passes only to a current, Active incarnation, never to a Closed, Empty or Dead node or an old epoch |
| S3 | `GrantToLive` | As S2, and the node's lease has not lapsed (not Suspect) |
| S4 | `DeadIsFinal` | Dead and Empty are final for the epoch; epochs and the generation only grow |
| S5 | `HoldBeforeRelease` | A healthy node that lost the Registry has set its hold before the Registry gives its lease away |
| S6 | `RegistryKnowsLive` | A node simulates the partition only as the Registry's owner, at the generation of its copy or of its own pending claim that will adopt the copy: a node whose lease was given away has stopped |
| S7 | `OneSimulating` | At most one node simulates the partition |
| S8 | (removed) | `NoClaimOverCopy`, "a node is never granted a claim of a partition it still holds a copy of", was the proposed fix of F2. The fix as built keeps the copy until the load adopts it, so S6 allows that case and S7 covers the harm |
| S9 | `ReachableNotDead` | A node that keeps its link, never freezes or sticks and is not stall-killed is never declared Dead, whatever the Registry is busy with |
| L1 | `SuspectResolves` | A node whose lease lapsed heartbeats again or is declared Dead |
| L2 | `ClosedLeaves` | A Closed node becomes Empty or Dead |
| L3 | `DeadProcessEnds` | The process of a Dead or Empty incarnation goes away |
| L4 | `SlotRetried` | A slot whose process is down gets a registered process again |
| L5 | `StaleCopyEnds` | A copy the Registry no longer has as the node's is closed, or the node owns it again |

"A node declared Dead never has a write accepted under its old epoch" is S1 and S4 together with
the guards the model copies from the code: `RequireNode` refuses every request of another epoch,
and `Heartbeat`, `RegisterSave`, `ReleasePartition` and `CloseNode` refuse a Dead node by name.
`ClaimPartition`, `ClaimRecoveries` and `AllocatePartitionIds` require Active.

S5 is about a node that lost the Registry, so it is checked without freezes, stuck loops and stall
kills: a process that was frozen cannot have set anything, and the Registry refuses what it then
tries. It holds when `HoldAfter < TTL`. In the code the hold sets when a registry request times out,
and at the latest once half the lease the last answer named has passed since that heartbeat was sent
(`LeaseSelfFence.HoldDue`, SE-2344), so `HoldAfter` is `TTL \div 2`. Before SE-2344 only the timeout
set it, up to 1 s (period) + 10 s (the HTTP timeout of the heartbeat's client) after the last answer
on a link that drops packets: after the lapse of a lease of 11 s or less (finding F4).

S9 is checked without link cuts, freezes, stuck loops and stall kills, the failures that are
allowed to cost a node its lease.

Liveness is checked under `FairSpec`: time passes, the loops of the nodes, the Registry and the
executor run, and an outage ends (a cut link comes back, a frozen or stuck process resumes, the
Gateway is started again). Crashes, cuts, freezes, kills and closes carry no fairness and are
bounded by their constants.

## The combined check

`HandoverLease.tla` is `../Handover/Handover.tla` (at `55b4ed5`, which is still its newest
version) with these changes, and nothing else:

- `cut[n]` and the actions `Cut` and `Heal`, bounded by `MaxCuts`. A cut node gets no request,
  answers no probe, cannot register, claim or be purged, and runs on.
- `LeaseLapse` applies to a stopped node or a cut one. Handover had "a node whose lease lapsed has
  stopped" here.
- `Beat`: the heartbeat of a reachable node is answered, and a copy the Registry no longer has as
  the node's is closed. A node whose lease lapsed is Dead already, so `Fence409` answers it.
- `Fence409`: a reachable node whose incarnation is Dead or replaced at the Registry discards what
  it holds and exits.
- `stopped[n]`: a cut-off node has stopped simulating when its lease lapses, and runs on after
  `Beat` (SE-2340). This is S6 of NodeLifecycle taken as given.
- A lapsed lease is a Dead node at once (lapse and sweep are one step), so no reader sees a Suspect
  node and no heartbeat renews a lapsed lease. This was the switch `LapseIsFinal` and is the fix of
  F3 (SE-2343).

`diff ../Handover/Handover.tla HandoverLease.tla` shows them. The configurations have the three
fixes of the Handover model switched on, so what they find comes from the lease. When
`Handover.tla` changes, `HandoverLease.tla` has to be made again from it. The handover changes on
`main` since `12466a7` (the import waits for the voxel fence, a capture is refused while a recovery
load runs, the duplicate audit's releasing grace) belong to that model.

SE-2441 (2026-12-06) brought one change of `Handover.tla` over: reconciliation's Recover releases a
frozen source when the record is committed or the row is no longer the source's at the handover's
generation (`SourceCleanup`, PR 308). It had released only for a committed record, so a cut source
whose row moved on was thawed here and released in `Handover.tla` and the code. The four
`Handover*.cfg` runs end as before. The duplicate audit's properties (S7 to S9 there) stay in
`Handover.tla`.

## Code changes followed

The model was written against `main` at `12466a7` and brought to `4d84a7d` on 2026-12-06. None of
the changes in between adds or removes a transition of the model; the maps above name the new code.

| Change | What it does | In the model |
| --- | --- | --- |
| PR 302, SE-2326 | A node reports Serving only when its voxel replica has caught up (the wait follows the replay's progress, 1200 s at most), and a node whose replica is behind asks for no recovery claim for up to 120 s. The boot sweep keeps what the assigned saves loaded | A restriction of `Claim`, which has no fairness. Serving is not a model state. The kept boot content is the startup-fenced copy of [SE-2411](https://tasks.cometworks.se/tasks/SE-2411) |
| [SE-2727](https://tasks.cometworks.se/tasks/SE-2727) | A managed bundle's ready deadline is the start budget plus the node's catch-up maximum (it was 600 s against 1200 s), and the sync pass fetches up to four storages in parallel and sends one batch of changed watermarks | No transition changes: the deadline makes `Failed` happen only after the node's own bounded wait, and Serving is not a model state |
| PR 298, SE-2311 | A partition whose recovery load is still adopting slices is not saved or captured, and its claim is reported without members | `Load` is one step, so the model never had the half-loaded state |
| PR 293, SE-2345 | A written save keeps its sequence number. A 409 for a SaveId catalogued with other content is no ownership fence | `SaveRefused` stands for the ownership refusal only, as before |
| PR 324, SE-2104 | Gateway swap: the Gateway exits on purpose and another build takes over the registry within seconds | `GatewayCrash` then `GatewayStart`. The new process holds lease expiry for one TTL like any restarted Gateway |
| PR 303, SE-2330 | A control request whose body stops arriving is closed after 15 s. Before, the node answered no control request while it still heartbeat, and the PR says it was declared dead after 180 s (that path was not read) | One cause less of a node that is Dead while it heartbeats, which is what `StallKill` stands for |
| PR 325, SE-2155; PR 316, [SE-2392](https://tasks.cometworks.se/tasks/SE-2392) | Warm standby World Authority managed by Quasar; the heap watch acts on the live heap | Not modeled (World Authority) |
| PR 313, SE-2388; PR 327, SE-2407; PR 284, SE-2263 | Saturated node shed (reverted by SE-2504); duplicate audit's releasing grace; handover waits for the voxel cuts | Balancing, the audit and the handover are outside this model |
| SE-2298 | A sweep that comes half a TTL or more late renews the leases that were live at the previous sweep for one TTL before it expires anything | `RegistryStall` and `RegistryStallEnd` (F5) |
| SE-2344 | The registry hold sets at half the named lease without an answer, as well as on a timeout | `HoldAfter == TTL \div 2`; `HoldLate.cfg` is gone |
| SE-2342 | `RegistryLoop` reports every pending claim, also one of a partition the node still holds an older copy of | `PBeat` reports and judges the claim, `Claim` keeps the copy, S6 allows the node's own pending claim; `StaleCopyFence`, S8, `MainSelfClaim.cfg` and `SelfFenceSelfClaim.cfg` are gone |
| SE-2343 | `RequireNode` refuses a node whose lease lapsed and was not swept yet, by the sweep's own rules (holds, start-up hold, a late sweep shields) | `Accepted`; `ActiveAt`, `Refused`, `SaveAccepted`, `DrainRelease`, `MarkEmpty` and `CloseNode` use it, and S3 `GrantToLive` is checked in every configuration that checks S2. `LapseIsFinal`, `MainSuspectGrant.cfg` and `HandoverSelfFence.cfg` are gone |
| SE-2340 | The self-fence: a regular node skips its session update once its last answered ownership heartbeat is the lease less 1 s old, after a frame gap of 30 s until a heartbeat sent after it is answered, and from a 409 until it exits. The heartbeat answer names the lease (`LeaseMilliseconds`) | `SelfFenced`, `recheck`, `GameStall`; `StallKill` needs a node whose frames the Registry has not seen move. The `SelfFence` switch and `MainZombie.cfg`, `MainTwoCopies.cfg`, `HandoverMain.cfg` are gone; `FixedStallKill.cfg` is `StallKill.cfg` and passes |

The four findings below were read again at `4d84a7d`: the code they rest on is unchanged.

## Runs

2026-12-05, sirius (Linux), TLC 2.19 (tla2tools v1.7.4), 8 workers, 8 GB heap. All runs have two
nodes. Constants are `TTL`, `HoldAfter` (`TTL \div 2` since SE-2344), then the budgets: crashes, faults (freeze or stuck loop),
stall kills, link cuts, Gateway crashes, spawn failures, closes, Registry stalls. The safety runs use node symmetry
and `GenBound`. The rows not marked CI are the manual runs.

Run again on 2026-12-06 after the update to `main` at `4d84a7d` (same host and settings): 18 of 18
as expected, the runs that pass with the same state counts as in the tables, the CI set in about
40 s, `MainLarge` in 217 s and `FixedLarge` in 98 s.

Run again on 2026-12-07 for SE-2298 (sirius, Linux, 4 workers, 4 GB heap, the host busy with other
work): every configuration without stalls gives the same state counts as before. `Fixed.cfg` and
`FixedLarge.cfg` now have a stall; the new rows are `Stall`, `StallTtl4` and `StallLive`. Times in
the new rows are from that busy host. The shield is on `main` since PR 339, so it has no switch, and
`MainStall.cfg`, the run that showed F5 before the fix, is gone.

Run again on 2026-12-09 for SE-2340 (sdx1, Linux, TLC 2.19, 2 workers, 4 GB heap, the host shared with
other sessions): 15 of 15 CI runs as expected. The self-fence is on in every configuration, so the
`main` rows below are `main` with SE-2340; the rows whose counts changed carry the new ones and times
from sdx1. Run again for SE-2344 and SE-2343 (same host): 12 of 12 CI runs as expected, and
again for SE-2342: 10 of 10. The table has the SE-2342 counts. `check.sh NodeLifecycle --all` at the top of the
stack (SE-2411, same model): 13 of 13 as expected; the manual rows are from that run. Before SE-2343, `MainSuspectGrant.cfg` violated S3 (1,867 generated, 475
distinct states) and `HandoverSelfFence.cfg` violated the Handover model's S4 (81,050, 28,043). Before SE-2342, `MainSelfClaim.cfg` violated S8
(765, 221) and `SelfFenceSelfClaim.cfg` S7 (136,163, 28,386).

| Configuration | Constants | Switches | Checks | Result | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- | --- | --- |
| `Main.cfg` (CI) | 2, 1; 1, 1, 1, 1, 0, 0, 0, 0 | `main` | S1 to S4 | pass | 2,844,952, 465,306 | 11 s |
| `Fixed.cfg` (CI) | 3, 2; 1, 1, 0, 1, 0, 0, 0, 1 | none | S1 to S4, S6, S7 | pass | 7,920,892, 1,565,281 | 30 s |
| `Hold.cfg` (CI) | 2, 1; 1, 0, 0, 1, 1, 0, 1, 0 | none | S5 | pass | 2,286,561, 475,111 | 8 s |
| `StallKill.cfg` (CI) | 3, 2; 0, 1, 1, 0, 0, 0, 0, 0 | none | S1, S6, S7 | pass | 15,080, 2,832 | 1 s |
| `MainLive.cfg` (CI) | 2, 1; 1, 0, 0, 0, 0, 0, 1, 0 | `main` | L1 to L5 | pass | 46,993, 9,697 | 8 s |
| `FixedLive.cfg` (CI) | 3, 2; 1, 0, 0, 1, 0, 0, 0, 0 | none | L1 to L5 | pass | 115,060, 23,322 | 18 s |
| `Stall.cfg` (CI) | 2, 1; 1, 0, 0, 0, 1, 0, 1, 2 | `main` | S1 to S4, S9 | pass | 937,392, 216,737 | 5 s |
| `StallTtl4.cfg` (CI) | 4, 1; 0, 0, 0, 0, 1, 0, 1, 2 | `main` | S1 to S4, S9 | pass | 426,959, 102,453 | 3 s |
| `StallLive.cfg` | 2, 1; 1, 0, 0, 0, 0, 0, 1, 1 | `main` | L1 to L5 | pass | 321,224, 75,961 | 46 s |
| `MainLarge.cfg` | 2, 1; 1, 1, 1, 1, 1, 1, 1, 0 | none | S1 to S4 | pass | 257,307,701, 44,573,921 | 843 s |
| `FixedLarge.cfg` | 3, 2; 1, 1, 0, 1, 1, 1, 1, 1 | none | S1 to S4, S6, S7 | pass | 738,637,094, 141,682,922 | 3,378 s |

The combined model (`HandoverLease.tla`): two nodes, one transfer, one node crash, one Gateway
crash, one spurious failure, one cut, the three Handover fixes on.

| Configuration | Lease switches | Checks (Handover's numbering) | Result | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- | --- |
| `HandoverFixed.cfg` (CI) | none | S1 to S4, S6 | pass | 12,574,142, 2,539,716 | 65 s |
| `HandoverStagedCopy.cfg` (CI) | none | S5 | violated | 253,315, 82,126 | 3 s |

The CI set is 10 runs (2026-12-09, SE-2342) and took about 40 s here before SE-2298 (about 3 min on the busy host after it). The state counts of the runs that end in a
violation vary a little between runs, and so do the length and the steps of their traces.

`TTL = 2` is the smallest lease that tells "lapsed" from "one heartbeat late". The runs that check
S6 and S7 use `TTL = 3`, so that a healthy node, whose heartbeat is at most one tick old, is not at
the self-fence already. Each budget raised from 0 to 1 multiplies the states by 3 to 10: `MainLarge`
has every budget at 1 and is 67 times `Main`.

The liveness runs have no stuck loop and no freeze, and `MainLive.cfg` no link cut: on `main` a
partition lease that lapses alone starts the claim race of F2, in which the generation has no
bound.

## Findings

### F1. A node whose lease was given away keeps simulating (S6, S7)

Ticket: [SE-2340](https://tasks.cometworks.se/tasks/SE-2340), fixed by the self-fence

`MainZombie.cfg` (7 steps) and `MainTwoCopies.cfg` (8 steps), before the fix: the owner's link to the Gateway is
cut, the node sets its hold, the lease lapses, the Registry releases the row, another node claims
it and loads the save. The first node still simulates. The hold stops splits, merges and new
partition ids and nothing else; no code on the node compares the time since the last answered
heartbeat with the lease. The stale copy ends when the node reaches the Registry again (409,
discard, exit) or the executor kills it, and neither is bounded while the cut lasts.

Orchestration §4.5 describes this and accepts it: the stale copy's saves and topology changes are
refused, and it has no clients. It is filed because the Handover model assumes the opposite, and
because a node cut from the Gateway can still reach nodes and a World Authority on its own side.

The fix (SE-2340): the heartbeat answer names the lease, and a regular node skips its session
update once the lease less 1 s has passed since it sent its last answered heartbeat, until the next
answer. With it S6 and S7 hold (`Fixed.cfg`, which also has the fix of F2). The stall kill
releases the row of a node that still heartbeats, so the lease alone does not cover it
(`FixedStallKill.cfg` before the fix, 5 steps). The stall kill needs a game thread that reported no
frame for 90 s, so the node also holds after a frame gap of 30 s until a heartbeat sent after the
gap is answered: a stall-killed node gets 409 for it. `StallKill.cfg` passes with a game-thread
stall and a stall kill. Without the recheck (`Resume` leaving `recheck` unset) it violates S6 again (2026-12-09, sdx1).
In a Gateway outage longer than the lease every regular node now pauses until the Gateway answers
again; its clients go through the Gateway and are disconnected by the outage anyway.

Self-test `lease-self-fence` replays `MainTwoCopies` against the real Registry with the node's
`LeaseSelfFence`; rig scenario `P1-SELF-FENCE` replays it with real processes (a registry cut by
`CLUSTER_TEST_REGISTRY_CUT_FILE`).

### F2. A node is granted a claim of a partition it still simulates (S8, S7)

Ticket: [SE-2342](https://tasks.cometworks.se/tasks/SE-2342), fixed

`MainSelfClaim.cfg` (8 steps), before the fix: the partition's lease lapses while the node's lease stays live,
because two different heartbeats renew them. The sweep releases the row, and the node's replication
loop is handed the same partition at a new generation while the node still simulates its old copy.
The heartbeat does not sort it out: it reports the old generation, leaves the pending claim out
(the partition id is among the owned ones), and the answer's lost-ownership test compares partition
ids only, so the stale copy stays and the new row is not renewed.

If the load runs in time, `LoadRecovery` adopts the old copy's entities into the new generation
(create-if-absent). If it is late, the unrenewed claim lapses, another node claims and loads, and
two nodes simulate until the first one's next heartbeat: `SelfFenceSelfClaim.cfg` (22 steps), which
has the self-fence of F1 on to show that it does not cover this. On `main` the first node can load its
dropped claim after all and claim again, so the generation climbs for as long as the race repeats.
That is why `MainLive.cfg` has no link cut.

The fix (SE-2342): `RegistryLoop` reports every pending claim, also one of a partition the node
still holds an older copy of, so the claim is renewed and judged like any other. The copy stays
while the row is the node's (the answer still compares copies by partition id), and the load adopts
its entities into the new generation. The proposed switch closed the copy when the claim was
granted instead, which would have rolled the partition back to its last save; S8 said the same and
is gone with it. S6 now allows the node's own pending claim as the row's generation, and S6 and S7
hold in `Fixed.cfg`, `StallKill.cfg` and the large runs. `MainSelfClaim.cfg` and
`SelfFenceSelfClaim.cfg` are gone. Self-test `claim-over-copy` replays the trace against the real
Registry: with the report as built the reclaimed row stays the node's for two TTLs; with main's
report the claim lapses and the other node is given the partition after 10 s, while the first still
holds its copy.

Code: `GatewayRegistry.ClaimRecoveries`, `PartitionPersistence.ReplicationLoop` and `RegistryLoop`
(`pendingClaims`, `accepted`), `LoadRecovery`.

### F3. A node whose lease lapsed is still given partitions (S3)

Ticket: [SE-2343](https://tasks.cometworks.se/tasks/SE-2343), fixed

`MainSuspectGrant.cfg` (11 steps), before the fix: a node frozen for longer than the TTL resumes and
claims the released partition before a heartbeat of it arrives or the sweep runs.
`RequireRegularActiveNode` checked the state, not the lease, and the code has no Suspect state. If
the sweep came first the node was Dead and the claim was released again. S3 failed in every
variant, S2 held. The combined check showed a second consequence (below).

The fix (SE-2343): `RequireNode` refuses a node whose lease lapsed, as it refuses a Dead one, and
the sweep's own rules decide what lapsed: a lease held by a network window or the live-process hold,
any lease in the start-up hold of a restarted Gateway, and every lease when the next sweep will
shield them (it comes half a TTL late by both clocks, SE-2298) are not lapsed. The simulation stall
kill stays the sweep's. In the model this is `Accepted`; S3 now holds in `Main`, `Fixed`, `Stall`,
`StallTtl4` and the large runs, and `MainSuspectGrant.cfg` is gone. Self-test `lease-lapse-final`:
a lapsed, unswept node's heartbeat, claim and recovery claim are refused while a live node's are
answered, and a node silent through a Gateway restart or a late sweep is answered.

### F4. The hold can come after the lease with a short TTL (S5)

Ticket: [SE-2344](https://tasks.cometworks.se/tasks/SE-2344), fixed

`HoldLate.cfg` (6 steps), before the fix: with `HoldAfter = TTL` the Registry releases the row before
the node has set its hold. In the code the hold of a node on a silently dropping link set up to 11 s
after the last answered heartbeat (1 s period, 10 s HTTP timeout), so it preceded the release with
the launcher's 15 s lease and not with `GatewayRegistry`'s own default of 10 s.

The fix (SE-2344): the node sets the hold once half the lease its last answer named has passed since
that heartbeat was sent, whatever the HTTP timeouts are. `HoldAfter` is now `TTL \div 2`, a
definition rather than a constant, and `HoldLate.cfg` is gone. Self-test `lease-self-fence` replays
`HoldLate` against the real Registry with a 10 s lease: the hold by the timeout alone comes 1 s after
the release, the hold at half the lease 5 s before it.

### F5. A long pass in the Registry kills the nodes it kept waiting (S9)

Ticket: [SE-2298](https://tasks.cometworks.se/tasks/SE-2298), fixed on `main` by PR 339

Before the fix the model, without the shield, violated S9 in 8 steps: a node heartbeats, a pass takes the Registry's lock, a tick passes and
the node's lease lapses while its heartbeat waits. The pass lets go, the sweep gets the lock before
the heartbeat and declares the node Dead, and the heartbeat is answered 409. Found in a rehearsal of
the live backup's restore: on the first load `PlanRetention` brought about 99,000 archived
partitions back into memory and held the lock for 16 s, past the World Authority's 10 s lease, and
the WA exited on the 409. `Monitor` is not fair, so which waiter gets the lock first is luck.

With the shield S9 holds, with the other properties, in `Stall.cfg` (two stalls, a node crash,
a Gateway crash and a close), in `StallTtl4.cfg` (`TTL = 4`, where a stall of one tick stays under
the threshold and is not shielded) and in `Fixed.cfg`. `StallLive.cfg` checks L1 to L5 with a stall.

The self-test `lease-stall-shield` replays it in the code: a pass holds the lock for 3 s against a
2 s lease while the sweep loop waits. Without the shield the next heartbeat gets "Node 'wa-1' epoch
1 is dead"; with it both nodes stay Active, and the WA, once it stops heartbeating, is Dead one TTL
later.

### The combined check: a node cut off during a handover

`HandoverMain.cfg` (5 steps), before SE-2340: the owner is cut off, its lease lapses and is swept,
another node recovers the partition, and both simulate. This is F1 seen from the Handover model.

`HandoverSelfFence.cfg` (12 steps), the self-fence before SE-2343: reconciliation finds the source of an
unsettled handover unreachable with a lapsed lease and decides to recover. Before it releases the
row, the source's heartbeat arrives ahead of the sweep and renews the lease, and the source runs
on. `AbandonReconciliation` then releases the row of a node that simulates, which loses the row
until its next heartbeat. The window is the time between a lapse and the next sweep (up to 1 s),
and it is the second consequence of F3: `Heartbeat` renews a lapsed lease that other readers
already took as gone. Fixed with F3 by [SE-2343](https://tasks.cometworks.se/tasks/SE-2343), and
`HandoverSelfFence.cfg` is gone.

`HandoverFixed.cfg`, the self-fence and a lapse that is final: S1 to S4 and S6 of the Handover model
hold with one node crash, one Gateway crash, one spurious failure and one cut.

`HandoverStagedCopy.cfg` (13 steps), the same model: Handover's S5 (`NoCopyAfterThaw`) does not
hold. A target that is cut off after its import keeps the imported copy. Reconciliation takes the
target as gone, thaws the source and aborts. The copy stays on a node that is Dead at the Registry
until that node is fenced or killed, and it cannot be promoted (S3 holds, `Commit` needs an Active
target). It is one more thing a node of F1 holds on to, and not filed separately.

Before SE-2343 the model also promoted that copy (S3 failed): the target had to stay lapsed and
unswept while the source ran on, stopped and lapsed in turn, which takes a TTL. The sweep runs once
per second, and a held lease counts as live for reconciliation, so the code did not allow it as far
as it was read; now the model does not either.

### Found while reading, outside the model

[SE-2411](https://tasks.cometworks.se/tasks/SE-2411), fixed: since PR 302 the content of a
startup partition whose claim was refused stayed in the node's world through the voxel catch-up
wait (up to 1200 s), because the probe that confirms it stale waited for the same flag as Serving.
The probe now starts once the startup claims are done (`m_startupClaimed`), as it did before PR 302.
Rig scenario `P3-FENCED-PROBE-EARLY` holds Serving back for 400 s (`CLUSTER_TEST_SERVING_DELAY_MS`)
and checks that the probe finds a seed id collision before Serving; its red,
`CLUSTER_FENCED_PROBE_AFTER_SERVING=1`, is main's order. The same PR fixes
[SE-1520](https://tasks.cometworks.se/tasks/SE-1520).

### Handed to other models

- Models 4 and 7: whether a node that is Dead at the Registry but can still reach the World
  Authority or other nodes has everything it sends there refused.
- Models 5: `GatewayStart` renews every lease for one TTL. A Registry that comes back without its
  last writes can meet nodes that hold copies at generations it does not know.

The [handover routing model](../Handover/README.md#client-state-on-the-control-connection)
records which uploads run on workers. The `control-payload` self-test checks
listener responsiveness during a paused upload. The progress watchdog in
`HttpListenerBodyRead` covers binary and text uploads. A timeout ends that
request without changing the node lease.

## Unit mode (SE-2943)

With `Units = TRUE` the one thing a node owns is a unit row (`UnitRow`) instead of a partition. There
is no claim, no partition lease, no generation race and no release: the Registry's sweep moves the row
of a lost owner to another node (`ReconcileUnits` at the end of `ExpireLeases`), and the new owner
resumes the unit from its save when its next heartbeat names it. `rpart` stands for the unit row
(`gen` is the unit epoch, `age` does not count), `uprev` for its `Previous`, and `held[n]` for the unit
epoch whose grids the node last held, so a node never resumes a unit epoch it already let go of (the
HeldGuard in `GhostGrids.Flip`).

### Switches

| Switch | TRUE | FALSE |
| --- | --- | --- |
| `Units` | unit rows, the actions below | partition rows (every configuration above) |
| `ReassignActive` | the sweep hands the unit only to an Active node with a live lease (`ReassignTarget` since the U-F2 fix) | the previous owner first when it is not lost, Closed included (`ReassignTarget` before the fix) |
| `EmptyHolds` | proposed fix: a node that reported Empty holds its simulation until it exits | the node runs on until it exits or its lease self-fence (as built) |
| `EmptyWaitsResume` | the U-F1 fix as built: the final pass waits for a resume in progress, and the Registry refuses Empty (503, no fence) while the node owns the unit at the row's epoch without having held it there | Empty while a resume runs (before the fix) |

### Actions and code

| Action | Meaning | Code |
| --- | --- | --- |
| `Retiring` | nodes draining but still Active during a sweep. `UnitsRetiring` fixes this set at `{n2}`, other runs leave it empty | `Scale.Retiring`, checked by `ReassignTarget` and by `RequireUnitTarget` under the Registry lock for grants and offline loads |
| `Sweep`, `StallKill` | a lost owner's row goes to a candidate in the same step (`ReconcileUnits`) | `UnitOwnership.ReconcileUnits`, `ReassignTarget`, `UnitNodeLost` (Dead, Empty, gone or another epoch) |
| `PBeat` | the answer names the units the node owns; one it owns and does not hold starts its resume (`claim`) unless `held` is that epoch | `GhostGrids.Flip` `ReconcileUnit`, `Resume`, `TickFlips` (while `IsServing`, which a Closed node still is) |
| `Load` | the resume completes; the node simulates the unit. Also in `Leaving`: the resume of a node that already reported Empty runs on | `GhostGrids.Flip.Resume` |
| `FinalSaveUnit` | a Closed node final-saves the units whose grids are live and stops them | `GhostGrids.Final` `FinalPass` (waits for a unit in `Resuming`), `FinalSavesWritten` (a new pass for a unit that became live after the last one) |
| `MarkEmpty` | a Closed node with no live unit reports Empty. Without `EmptyWaitsResume` a pending resume does not stop it and the Registry checks partitions only. With it the node waits for its resumes (`claim` = 0), and the Registry answers "not yet" while the node owns the unit at the row's epoch and `held` is not that epoch. Accepted: proc `Leaving`; refused: `Exiting` | `PartitionPersistence` drain (a 503 is "not yet", no fence), `GatewayRegistry.MarkEmpty`, `UnitsHoldingEmpty` (owned at the row's epoch with a newer save by another node or epoch, or a grant into the node) |
| self-fence | `Leaving` holds the simulation only with `EmptyHolds`; otherwise only the lease self-fence and the exit stop it | `PartitionPersistence.SimulationHeld` (holds on `m_fenced` and the lease fence, not on `m_exitRequested`) |

### Properties

| | Property | Promise |
| --- | --- | --- |
| S6, S7 | `RegistryKnowsLive`, `OneSimulating` | as above, for the unit |
| S2, S3 | `GrantToActive`, `GrantToLive` | the sweep hands the unit only to a current Active node whose lease has not lapsed |
| U4 | `GrantToServing` | an existing owner can drain its units, but a sweep cannot assign it another unit, even if it is the last Active node in its region |
| U1 | `UnitHandedOver` | after every sweep and every death, the row names no lost owner while there is a candidate |
| U2 | `UnitFindsOwner` | an owner that is lost is replaced (liveness) |
| U3 | `UnitSimulated` | some node simulates the unit again and again (liveness) |

### Runs

2026-12-20, msi (Linux, 20 cores), TLC 2.19 (tla2tools v1.7.4), 4 to 6 workers, 8 to 10 GB heap. Two nodes, constants as in
the table above (`TTL`, `HoldAfter`; the eight budgets), then `MaxGen`.

| Configuration | Constants | Switches | Checks | Result | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- | --- | --- |
| `UnitsEmptyRace.cfg` (CI) | 3, 1; 1, 0, 0, 0, 0, 0, 1, 0; 4 | `ReassignActive` | S7 | violated (U-F1) | 17,242, 4,171 | 1 s |
| `UnitsClosedPrevious.cfg` (CI) | 3, 1; 1, 0, 0, 0, 0, 0, 1, 0; 4 | `EmptyWaitsResume` | S2 | violated (U-F2) | 1,986, 628 | 1 s |
| `UnitsRetiring.cfg` (CI, Linux 2026-12-21) | 3, 1; 1, 0, 0, 0, 0, 0, 1, 0; 4 | `ReassignActive`, `EmptyWaitsResume`, `Retiring = {n2}` | S2, U1, U4 | pass | 33,046, 7,254 | 2 s |
| `UnitsEmptyHolds.cfg` (CI) | 3, 1; 1, 0, 0, 0, 0, 0, 1, 0; 4 | `ReassignActive`, `EmptyHolds` | S7 | pass | 29,722, 6,192 | 1 s |
| `UnitsMain.cfg` (CI) | 3, 1; 1, 1, 0, 1, 0, 0, 0, 1; 4 | `ReassignActive`, `EmptyWaitsResume` | S2, S3, S4, S6, S7, U1 | pass | 3,766,600, 790,844 | 16 s |
| `UnitsFixed.cfg` (CI) | 3, 1; 1, 1, 0, 1, 0, 0, 1, 0; 4 | `ReassignActive`, `EmptyWaitsResume` | S2, S3, S4, S6, S7, U1 | pass | 7,740,312, 1,438,876 | 33 s |
| `UnitsStallKill.cfg` (CI) | 3, 1; 0, 1, 1, 0, 0, 0, 1, 0; 4 | `ReassignActive`, `EmptyWaitsResume` | S6, S7, U1 | pass | 167,330, 32,806 | 2 s |
| `UnitsStall.cfg` (CI) | 2, 1; 1, 0, 0, 0, 1, 0, 1, 2; 4 | `ReassignActive`, `EmptyWaitsResume` | S2, S3, S4, S9, U1 | pass | 1,019,356, 235,024 | 5 s |
| `UnitsFixedLive.cfg` (CI) | 3, 1; 1, 0, 0, 1, 0, 0, 1, 0; 4 | `ReassignActive`, `EmptyWaitsResume` | L1 to L5, U2, U3 | pass | 876,640, 178,684 | 150 s |
| `UnitsFixedLarge.cfg` | 3, 1; 1, 1, 1, 1, 1, 1, 1, 1; 5 | `ReassignActive`, `EmptyHolds` | as `UnitsFixed` | pass | 1,509,371,146, 277,655,266 | 4,694 s |

All rows but `UnitsFixedLarge` (the proposed `EmptyHolds`, an earlier run) are from msi on 2026-12-20 after the
U-F1 fix, 4 workers, 4 GB heap.

`UnitsMain` has no close, so the race of U-F1 can't happen there; `UnitsFixed` and the stall runs have one.

`check.sh -j 2 NodeLifecycle --all` on the same host: 21 of 21 as expected. The partition runs (`Units = FALSE`)
give the state counts of the tables above, `MainLarge` and `FixedLarge` included: the unit variables stay constant
there.

### Findings

**U-F1. A node that reported Empty still simulates a unit the Registry has given away (S7).** 12 steps
in `UnitsEmptyRace`: n1 owns the unit, crashes and registers again; the sweep gives the unit to n1's
new epoch; n1 is closed; its next heartbeat names the unit and the resume starts; the final pass
skips the unit (no live grids yet) and n1 reports Empty, which the Registry accepts; the resume
completes and n1 simulates; the sweep sees an Empty owner and gives the unit to n2, which resumes it.
Both simulate until n1 exits or its lease self-fence holds it (up to `TTL - 1`). A flip into a node
that is closed meanwhile ends the same way: `OnUnitReport` commits the grant on the target's report
whatever its state, and `NodeScaling.ScaleInPass` counts owned units only, not grants into the node.
Fixes, any one of which passes here: hold the simulation once Empty is posted (`EmptyHolds`, in
`SimulationHeld`); have `FinalSavesWritten` wait for units that are still resuming or became live
after the pass; or have `MarkEmpty` refuse while the node owns or is granted a unit. Fixed with the
last two (`EmptyWaitsResume`): `FinalPass` waits for a unit in `Resuming` and `FinalSavesWritten` runs
a new pass for a unit that became live after the last one; `MarkEmpty` answers 503 while
`UnitsHoldingEmpty` finds a unit the node owns at the row's epoch without its save there (when the
save holds grids) or a grant into the node. A unit the node never builds holds it until the drain is
forced. Self-test `unit-empty-holds`.

**U-F2. The sweep can give a unit to a Closed previous owner (S2).** `ReassignTarget` takes
`Previous` when `!UnitNodeLost(Previous)`, which is true for a Closed node. That node is draining: it
resumes the unit and final-saves it again, or (U-F1) has already reported Empty. With
`ReassignActive` (Active nodes only, as `LiveUnitNode` checks) the run passes. Fixed: `ReassignTarget` takes
`Previous` only when `LiveUnitNode` names it at the same epoch and it is not retiring (self-test
`unit-control-closed-previous`).

MarkEmpty followed by the next sweep is no two-copy window by itself: the final pass stopped every
live unit before the Empty report, so between the report and the sweep nobody simulates the unit
(at most one sweep of downtime). The only two-copy window the model finds is U-F1.
