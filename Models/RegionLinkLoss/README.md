# RegionLinkLoss model

Multi-region link loss: what the main host and a region host do when the link between them is cut,
how long each of them holds what it has, what a return inside the hold restores, and how the main
host takes the region's partition over from its save copies when the hold runs out. One main host
(Gateway, Registry, World Authority, main relay, node `m`), one region host (region relay, node
`r`), one partition and one client on each relay.

The model has a clock. Each timer of the hold is a small counter, so TLC finds the sequences in
which two timers that should agree do not. The handover, the lease rules and the save catalog are
reduced to what a cut touches; their own models check them in full.

## Sources

- `clustering-plan` `Plan/MultiRegion.md` §4.5 (the relay when the Registry is unreachable), §9
  (the held handover source), §10 (timeouts), §11 (link loss, with its "As built" list). Read on
  the branch `se-2191-multi-region-design`.
- The code of `se-2189-multi-region-integration` at cedcd24 (the 0.3.59 candidate, 2026-12-06),
  which has `main` at 4d84a7d merged, checked again for SE-2441 against the 0.3.59 release tree
  22ce5e3, then against the 0.3.60 release tree 81392f3 with the fixes it found merged, and last
  against the 0.3.61 release tree a1fd36d5, which has those fixes (PR 335, PR 336, PR 279 at
  c1d8b080), SE-2468 (PR 342), SE-2478 (PR 347) and SE-2298 (PR 339). a1fd36d5 is the base of
  the model PR. The multi-region code is not on `main`. The model was first written from d9593e9 of
  the same branch; "Changes since d9593e9", "Changes for SE-2441" and "Changes for SE-2417" below
  list what moved. Since SE-2417 (PR 395) the model is the code of PR 412 (`se-2199-multi-region`,
  0.3.69) with that fix on top.
- Models this one is reduced from, each on its own branch until merged:
  - `Models/Handover` (SE-2315): the handover steps, `GwFail`, the reconciliation table.
  - `Models/NodeLifecycle/HandoverLease.tla` (SE-2316, branch `se-2316-models-2`): a node that is
    cut off runs on (`Cut`, `Heal`, `Beat`, `Fence409`), a heartbeat renews a lapsed lease, the
    capped age counters and the `Tick` action that waits for what is due.
  - `Models/SaveCatalog` (SE-2317, branch `se-2317-models-3`): only its result is used. A Dead
    epoch's save registration is refused, and a recovery reads the newest save the main host holds.

### Where the document and the code differ

| | Document | Code (modeled) |
| --- | --- | --- |
| Detection | No heartbeat from any node of the host and no message from its relay for 10 s (§11) | Node leases only: the window opens when a region node's lease has lapsed and no other node of its host was heard in the last half TTL. The relay's IPC plays no part (`GatewayRegistry.LinkLossHeld`) |
| Start of the window | At the detection | At the lapsed lease's expiry time, one lease TTL after the last heartbeat. The relay starts its own hold 10 s after the cut (`control.rs`), so the two holds end a lease minus 10 s apart |
| A cut soon after a return | "a cut inside that quiet continues the same window" | The Registry's window continues from its first opening. Since SE-2364 the relay's hold, the Gateway's hold of the relay's sessions and the node-side client hold continue their earlier hold by the same rule (`LinkLossHold.Start`, `hold_start`), each from its own loss and return times, not the Registry's |
| The held handover source | "waits out the window like the target does" (§11) | The cap still counts `holdSeconds` from the moment the source was held, but since SE-2365 it does not fire while the window holds the target's lease (`LinkLossHolds`) |
| Client front timeout | "client front timeout 120 s, longer than the window" | True for the rig's 30 s window, not for the 180 s default. Not modeled |
| Sessions of a held relay | `relayHeld` per session, removed when the hold ends (§4.5) | One `LostAtTicks` per relay; since SE-2330 the dead-session reaper skips the sessions of a relay whose `LostAtTicks` is set |
| The window's state | Not said | In the Registry's persisted state since SE-2367 (`RegistryState.LinkLoss`, `LinkLossDead`), written by the coalesced flush up to `PersistInterval` (60 s) later; a clean stop or swap checkpoints it. Leases are not persisted: nothing expires for one lease TTL after a Gateway start (`_expiryHoldUntil`), so a restart near the window's end delays the takeover by up to one TTL |
| A failed handover's frozen source | Thawed (§9) | Since SE-2362 released (closed) when the ownership row is no longer the source's at the handover's generation or the handover was committed (`SourceCleanup`) |

## Actors and state

| Model | Meaning | Document | Code |
| --- | --- | --- | --- |
| `link`, `cutAge` | The link between the hosts, and the ticks since it went down | §11 | the rig's netem cut |
| `reg.rState`, `reg.rEp`, `reg.lease` | r's node row, its epoch and the age of its lease | Partitioning §5 | `GatewayRegistry.Heartbeat`, `NodeRegistration.LeaseExpires` |
| `reg.stall`, `reg.heard` | The age of r's last frame report as the Registry sees it, and of its last accepted heartbeat (SE-2503); only with `StallKill > 0` | | `NodeRegistration.SimulationProgress`, `Heard` |
| `reg.sib`, `reg.late` | The ticks since the Registry last heard another node of r's host, and how many more ticks of the cut one of its heartbeats may still get through (SE-2508); only with `Skew > 0` | | the other `NodeRegistration` rows of the host in `LinkLossHeld`; a row's host is `GatewayRegistry.HostOfRow`, its slot's host under Quasar (SE-2934) |
| `reg.fgv`, `reg.upFor` | Ticks since r's silence was last forgiven (the once-per-`StallKill` limit), and since the link came back (the frame heartbeat may wait `FrameLag` of them) (SE-2509) | | `_frozenSilenceForgiven`; the persistence heartbeat loop in a request timeout |
| `reg.win` | The link-loss window of the region host: open or resumed, its age since it opened, the ticks since the return | §11 | `GatewayRegistry.LinkLossWindow` (`Opened`, `Resumed`, `Expired`) |
| `reg.owner` | The partition's ownership row | Partitioning §5 | `PartitionOwnership` |
| `reg.rec` | The handover record with the SE-2235 `claimed` and `fenced` marks | §9 | `HandoverRecord.TargetClaimed`, `TargetFenced` |
| `up`, `ep` | r's process and its epoch | | |
| `live`, `frozen`, `staged` | A node's copy: live at a generation, frozen as a source, imported or discarded as a target | Partitioning §6.2 | the nodes' transfer tables |
| `gw`, `body` | The Gateway's handover flow, and the import body in flight | §9 | `DirectGateway.RunHandover` |
| `held` | Source-held, with its age | §9 | `DirectGateway._heldSources`, `CapHeldSource` |
| `unsaved`, `lost` | Ticks simulated since a save reached the main host; the most a takeover threw away | §11 | `MainCopyMissing`, the replica queue |
| `cl` | A client's session: playing, held or gone, its node and its relay | §4.5, §11 | `ClientSession`, gateway-rs sessions |
| `gwHas` | The Gateway knows the session | §4.5 | `DirectGateway._clients` |
| `rhold` | The region relay's IPC hold, and the ticks since it came back from one (`back`) | §4.5 | gateway-rs `control.rs` (`hold_until`, `hold_since`, `back`) |
| `gwLost` | The Gateway's view of the lost relay, with the same `back` | §4.5 | `RelayContext.LostAtTicks`, `BackAtTicks`, `HeldSinceTicks`, `SweepRegionRelays` |
| `winDisk`, `flushAge` | The window as the Registry's state file has it, and how long the file has been behind | | `GatewayRegistry.Persist`, `FlushDue`, `FlushState` |
| `outbox` | What r wrote as a Dead epoch and has not sent yet: a World Authority command, a voxel edit, a plugin storage record | | `WaOutbox`, `VoxelOutbox`, `StorageClient` |

## Actions

| Action | Meaning | Document | Code |
| --- | --- | --- | --- |
| `Tick` | One tick on every timer; waits for every step that is due | | |
| `Cut`, `Heal` | The link goes down and comes back | §11 | |
| `Sweep` | A lapsed lease opens the window, continues the old one, or (window run out) makes r Dead and releases its partition | §11 | `GatewayRegistry.ExpireLeases`, `LeaseHeld`, `LinkLossHeld` |
| `Beat` | An accepted heartbeat: lease renewed, an open window closed (with `RelayReturn` not while the Gateway has the relay lost), a copy the Registry does not have as r's closed. It is the liveness heartbeat, with no frame; with `StallFromHeard` it forgives the silence before it | §11 | `GatewayRegistry.Heartbeat`, `LinkLossHeard`, `ForgiveFrozenSilence`; `ClusterRuntime.RegistrationHeartbeat` (the frame once the session is Ready, SE-2511); the node's fenced-orphan purge |
| `Straggler` | Another node of r's host gets a heartbeat through after the cut started, up to `Skew` ticks into it (SE-2508) | | the rig's LINK-HOLD on 0.3.64: node-3 heard 11.5 s after node-2 |
| `Leak` | One heartbeat of r, the liveness or the frame one, gets through during the cut, up to `MaxLeaks` (SE-2509). It renews the lease, resumes an open window and, with the rate limit, uses up r's forgiveness | | the rig's LINK-STALL on 0.3.65: node-3 heard 11 s into the cut |
| `FrameBeat` | The persistence heartbeat: it carries the simulation frame, which moved, so the stall clock starts again; it renews the lease and closes the window too | | `PartitionPersistence` heartbeat (`SimulationFrame`), `Heartbeat` |
| `StallSweep` | The stall branch of the lease sweep: a live lease whose last frame report is `StallKill` old, not held by an open window, makes r Dead. With `StallFromHeard` it needs a heartbeat in the last half TTL | Partitioning §5 | `GatewayRegistry.ExpireLeases` (`SimulationStallKill`), `LinkLossHeld` (nothing to hold for a live lease) |
| `Fence409` | The heartbeat of a Dead epoch is refused; r drops everything and exits | §11 | `Heartbeat` ("is dead"), `PartitionPersistence.FenceForRejection` |
| `ZombieWork(k)` | A Dead epoch that still runs writes: `k` is `wa`, `voxel` or `storage` | | `WaOutbox.Enqueue`, `VoxelJournalService` outbox, `StorageClient` |
| `ZombieWrite(k)` | The write reaches the main host and is accepted unless a fence refuses it (`Refused`: the World Authority path checks the sending process (SE-2366), `VoxelFence` the entry's epoch, `StorageFence` the caller) | | the global frame check in `DirectGateway` (since SE-2366), `VoxelJournalService.Accept`, cluster-storage `server.rs` |
| `StoragePing` | The storage service asks the Registry about r's identified connection (every 2 s, inside a tick) and notes a "member" verdict's age; a cut connection gets none | | cluster-storage `server.rs` `ask`, `Caller.member_at` |
| `StorageNoVerdict`, `StorageBack` | The Registry gives the storage service no verdict (it does not answer in time; `GwRestart` does the same), and answers again | | `server.rs` `ask` returning `None` |
| `Crash`, `Restart` | r's process dies (what it held in memory is lost, the voxel outbox files are not); cluster-hostd starts it as a new epoch on the same data root | | |
| `GwStall` | The Registry's lock was held so long that the lease sweep runs late: a lease still live gets a fresh TTL, as after a restart; counted with the restarts | | `GatewayRegistry.ShieldLeasesAfterStall` (SE-2298) |
| `GwRestart(clean)` | The Gateway restarts: leases start fresh; the window is kept (SE-2367), from memory after a clean stop or swap, from the state file after a crash; every session ends; the held-source cap counts again | | `RegistryState.LinkLoss`, `Checkpoint`, `_expiryHoldUntil`, `OnSessionsSnapshot`, `_heldSources` |
| `Flush` | The coalesced flush writes the window to the state file, at the latest `PersistEvery` after it changed | | `GatewayRegistry.FlushDue`, `FlushState` |
| `Save` | A save of the owner's copy reaches the main host | §11 | `MainCopyMissing`, `ReplicaQueue` |
| `Recover` | The takeover: m claims the released partition from the save copies | §11 | the recovery claim path |
| `RecoverR` | A restarted r claims its released partition again from the saves on its own host | | `GatewayRegistry.ClaimPartition` (any active node may claim a row whose owner is not live) |
| `PurgeM` | The fenced-orphan purge on m | | |
| `GwBegin` ... `GwReleased`, `GwGiveUp`, `GwFail` | The handover and its failure path | §9 | `DirectGateway.RunHandover`, `FencedHandover` |
| `OnImport` | The body reaches the target, possibly late; the grant is validated | §9 | `GatewayRegistry.ValidateGrant` |
| `Reconcile` | One reconciliation pass; waits while an unreachable side has a live or held lease. A source the Registry moved past is released, not thawed (SE-2362) | §9, §11 | `DirectGateway.DecideReconciliation`, `SourceCleanup` |
| `CapHeld` | The held-source cap declares the target Dead, unless the window holds it (SE-2365) | §9 | `DirectGateway.CapHeldSource`, `GatewayRegistry.LinkLossHolds`, `DeclareDead` |
| `LinkTimeout` | The relay IPC and the node links across the cut time out: relay hold, Gateway hold, crossing clients held. A loss within `Quiet` of a return continues the earlier hold (SE-2364); one that continues the Registry's window ends by its end (SE-2417, `WindowHoldAge`) | §4.5, §11 | `control.rs` (`Inbound::Lost`, `hold_start`), `OnRegionRelayLost`, `LinkLossHold.Start`, `HoldForLinkLoss` |
| `RelayHoldEnd` | The relay's hold ends: its clients are force-reconnected | §4.5 | `control.rs` (`WorkerCmd::IpcLost`) |
| `GwHoldEnd` | The Gateway's hold of the relay's sessions ends | §4.5 | `DirectGateway.EndRegionHold` |
| `Reconnect` | The IPC is back (Ready): the relay's holds end and it sends its sessions snapshot, made now | §4.5 | `DirectGateway.OnRegionRelayReady`, `OnRegionLinkState`; gateway-rs control thread on Ready |
| `Snapshot` | The snapshot is reconciled: a session the Gateway does not know is ended, one the relay does not list is removed, kept clients are attached again (SE-2330). A region `Rejoin` can land between `Reconnect` and `Snapshot`; with `SnapshotByConnection` the snapshot leaves it alone (SE-2478) | §4.5 | `OnSessionsSnapshot`, `OnRelayMessage` (JoinRequest and SessionsSnapshot carry the connection), `RelayContext.Connection`, `ClientSession.RelayConnection` |
| `MainBack` | A main-relay client of r is attached again, or reconnected when r is Dead | §11 | `HoldForLinkLoss`, `OnLinkConnected` |
| `Rejoin` | A disconnected client joins again and is routed to the owner | | |

## Simplifications and assumptions

- One region node. "Another node of the host was heard in the last half TTL" and the one-TTL grace
  of the nodes that report later than the first are not modeled. A crash of the only region node
  therefore opens the window too, which the code does as well for a host with one node.
- A node's lease and its partition leases are one lease (`RegionPartitionGrace` is not modeled).
- m, the Gateway's host, the World Authority and the main relay do not fail, except for `GwRestart`,
  which resets the leases, the handover flow and every session, but not the window (SE-2367). The World Authority and its warm standby (SE-2155) run on the main host. The
  swap's global-frame freeze (bounded by `maxFreeze`) and the late-save hold after a restart
  belong to the cluster phases model (SE-2319).
- Of the Registry's state only the window is written late (`winDisk`). The rest of a crash's
  rollback (node rows, ownership) is the cluster phases model's.
- The relay and the Gateway notice a loss and a return in the same step, and the Registry's first
  heartbeat comes in the tick of the return. In the code these are separate events seconds apart
  (see "Not modeled: the edges of the quiet period").
- The link is up or down for everything at once: IPC, node links, control calls and save copies.
  Delay is a step that happens later; the import body is the one message kept in flight.
- `Cut` starts between ticks, when nothing is due, so every timer of one cut starts from the same
  instant. `Reconcile` is punctual: the pass runs every few seconds.
- A save reaches the main host within `SaveEvery` whenever the link is up (`Save` is punctual). The
  rollback bound depends on it: a link that is up only for moments lets heartbeats through and
  closes the window, but may not carry a save across.
- The commit switches every session of the partition, held ones included. The node-side client
  hold (`DirectTransportNodeLinkPatch`), the hold's extra two minutes and the 30 s backstop that
  reconnects a kept session which is not attached again (`WatchKeptSession`) are not modeled.
- A released source drops its clients; in the code they follow the partition or reconnect.
- Capture requests are not late here (SE-2328 is in the Handover model), and recovery is one step.
- `OneLiveCopy` allows a second simulating copy on a Dead epoch. That is SE-2340, which the node
  lifecycle model reports: nothing stops a region node behind a cut, by design (§11, §15).

## Properties

| | Property | Promise |
| --- | --- | --- |
| S1 | `OneLiveCopy` | Two copies simulate only while one of them is a Dead epoch whose heartbeat has not been answered yet |
| S2 | `OwnerNotDead` | The owner row never names a Dead epoch: the takeover claims only what a Dead node released |
| S3 | `NoClientOnZombie` | Behind a cut, no client plays on a region node the Registry has declared Dead |
| S4 | `NoZombieWrite` | Nothing a Dead epoch sends after the takeover is accepted: no World Authority command, voxel edit or storage record |
| S4a | `ZombieWriteInGrace` | SE-2446's bound: the only accepted write of a Dead epoch is a storage write admitted on the connection's last "member" verdict while the Registry gave none, within `StorageGrace` of that verdict |
| S5 | `NoCopyAfterThaw` | No importable copy on a target after its source thawed (SE-2235) |
| S6 | `KeptInsideHold` | A client held through a cut that ends inside every hold is not dropped at the return |
| S7 | `NoDeadInsideWindow` | Inside the window no node of the region host is declared Dead |
| S8 | `RollbackBound` | A takeover loses at most `SaveEvery + TTL + Hold` ticks, plus one `TTL` per Gateway restart |
| S9 | `CommitNeedsRegistry` | A target is live only at a generation the Registry committed |
| S10 | `NoStaleCopy` | A node that is not a Dead epoch simulates only the copy the Registry has as its own (SE-2362) |
| S11 | `JoinSurvivesSnapshot` | A client that joined through a region relay as it reconnected keeps its session (SE-2478) |
| S12 | `NoStallFromCut` | A node is not declared Dead as stalled: r simulates whenever it runs, so its silence behind a cut is the link's (SE-2503) |
| S13 | `NoDeadBeforeWindow` | r, up and cut off, is not declared Dead because another node of its host was heard shortly before: the window decides (SE-2508) |
| S14 | `NoDeathFromCut` | The family in one: r, up all the time, is never declared Dead because of its host's link, whatever gets through in what order: not as stalled (S12), not for another node heard (S13), not inside its window (S7). Only a window that runs out may end it (SE-2509) |
| S15 | `LeakFreeRollback` | `RollbackBound` without a term per leak: however many heartbeats get through, a takeover loses at most one `TTL` more than `SaveEvery + TTL + Hold`, plus one `TTL` per Gateway restart and the sibling wait (SE-2510) |
| L1 | `WindowCloses` | Every window closes, by a return or by running out |
| L2 | `BalancingResumes` | The balancing pause ends |
| L3 | `SessionsSettle` | A held or disconnected client plays again |
| L4 | `ZombieFenced` | A Dead epoch that still runs is fenced |
| L5 | `Settles` | The partition ends up live on its owner, with every client there |
| L6 | `Unfreezes` | No source stays frozen |

Liveness assumes the link comes back (`Heal` is fair) and that cuts, crashes and Gateway restarts
stop.

### The rollback bound

Modeled: the save age at the cut, plus one lease TTL, plus the window, plus one lease TTL for each
Gateway restart during the cut. The window opens when the lease lapses, not at the cut, so the TTL
adds to the design's figure ("the save age at the cut plus everything simulated on the region host
during the window", §11). With the defaults that is about 60 s + 15 s + 180 s; with the
rehearsal's 60 s lease, 60 s + 60 s + 180 s. For the players of the region relay it is shorter:
their relay disconnects them 10 s plus the hold after the cut.
Since SE-2367 a Gateway restart keeps the window, but nothing expires for one lease TTL after a
start (`_expiryHoldUntil`), so a restart just before the window's end delays the takeover by up
to one TTL (`FixedRestart.cfg` reaches it). Before SE-2367 it was one more lease and one more
window.

## Runs

Ticks: `TTL = 2`, `Detect = 1`, `Hold = 4`, `Quiet = 3`, `SaveEvery = 2`,
`PersistEvery = 3`. The order of the real values is kept (10 s detection < 15 s lease < 30 s
quiet < 60 s flush < 180 s hold), except that `Quiet` and `PersistEvery`
are below `Hold` by less than in production.

Two families of configurations:

- `Fixed*`: the code, every switch on, and `StorageGrace = 1` (the code's 8 s: lease time less one
  ping, under one 15 s tick) where a Gateway restart is in the bounds. Without one the Registry
  always answers, the grace is never used, and `StorageGrace = 0` leaves out the ping states.
  Everything but S4 holds, which the storage grace replaces with S4a.
- `Integration*`: the code before a fix, to show that the model still catches each defect. Each
  has one switch off and expects that defect's violation. `IntegrationStorageGrace.cfg` has one
  Gateway restart and S4 alone: it shows that the grace window is reachable.

PR 395 (SE-2417) removed the switches of the fixes that are in the code and the configurations
that ran with them off: `LateImportFence` (`MainLateImport.cfg`), `ReaperSkipsHeld` and
`RegionReattach` (`IntegrationReaper.cfg`, `IntegrationStuckClient.cfg`, with the `Reaper` action
and `Reap`), `OneHoldClock` (`IntegrationFlapZombie.cfg`), `CapFromWindow`
(`IntegrationCapInWindow.cfg`), `AuthorityFence` (`IntegrationZombieCommand.cfg`), `WindowDurable`
(`IntegrationRestartRollback.cfg`), `StaleSourceRelease` (`IntegrationStaleThaw.cfg`,
`IntegrationStaleThawCopies.cfg`) and `HoldFollowsWindow` (the `Stack*` family, the code without
F5's fix: `StackEndedHoldFlap.cfg` and `StackCrashWindowFlap.cfg` expected its violation, and with
the fix `Stack.cfg`, `StackLive.cfg` and `StackLarge.cfg` differed from `Fixed*` only in the
SE-2503/2508/2509 switches, which the `Integration*` runs of those tickets cover). The other
configurations that had `HoldFollowsWindow` off (`IntegrationSnapshotJoin`, `IntegrationGwCrash`,
`IntegrationZombieVoxel`, `IntegrationZombieStorage`, `IntegrationStorageGrace`) now run with the fix
and still find their defect.

Run on sirius (Linux), 2 workers and 4 GB heap each, three at a time, 2026-12-07, on the model PR's tree (a1fd36d5 merged). The manual runs: see the SE-2441 ticket until they finish.

| Configuration | Bounds (cuts, transfers, crashes, Gateway restarts) | Expectation | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- |
| `IntegrationSnapshotJoin.cfg` (ci) | 1, 0, 0, 0 | violates S11 `JoinSurvivesSnapshot` (SE-2478) | 1,484 / 548 | 2 s |
| `IntegrationGwCrash.cfg` (ci) | 2, 0, 0, 1 | violates S8 `RollbackBound` (F6) | 1,393,414 / 313,201 | 8 s |
| `IntegrationZombieVoxel.cfg` (ci) | 1, 0, 1, 0 | violates S4a `ZombieWriteInGrace` (F7) | 89,569 / 26,725 | 3 s |
| `IntegrationZombieStorage.cfg` (ci) | 1, 0, 0, 0 | violates S4 `NoZombieWrite` (F8) | 2,374 / 819 | 1 s |
| `IntegrationStorageGrace.cfg` (ci) | 2, 1, 1, 1 | violates S4 `NoZombieWrite`: the grace write is reachable | 22,941,647 / 5,848,876 | 97 s |
| `Fixed.cfg` (ci) | 2, 1, 1, 0 | S1 to S3, S4a to S11 hold | 230,861,947 / 36,252,177 | 385 s (sdx1, 5 workers) |
| `FixedRestart.cfg` (ci) | 2, 0, 0, 1 | S1 to S3, S4a to S11 hold | 21,440,664 / 2,497,697 | 71 s |
| `FixedLive.cfg` (ci) | 1, 1, 0, 0 | L1 to L6 hold | 495,365 / 76,729 | 61 s |
| `IntegrationReturnStall.cfg` (ci) | 1, 0, 0, 0; `TTL = 2`, `StallKill = 3`, `Hold = 5`, `StallFromHeard` off | violates S12 `NoStallFromCut` (SE-2503, the return) | 933 / 351 | 1 s |
| `IntegrationStallShield.cfg` (ci) | 1, 0, 0, 1; `TTL = 3`, `StallKill = 4`, `Hold = 6`, `StallFromHeard` off | violates S12 `NoStallFromCut` (SE-2503, the StallShield) | 4,921 / 1,619 | 1 s |
| `FixedReturnStall.cfg` (ci) | 1, 0, 0, 1; `TTL = 3`, `StallKill = 4`, `Hold = 6` | S1 to S3, S4a to S12 hold | 582,251 / 78,061 | 2 s |
| `IntegrationSiblingLapse.cfg` (ci) | 1, 0, 0, 0; `TTL = 4`, `Hold = 6`, `Skew = 4`, `SiblingWait` off | violates S13 `NoDeadBeforeWindow` (SE-2508) | 576 / 316 | 1 s |
| `FixedSiblingLapse.cfg` (ci) | 1, 0, 1, 0; `TTL = 4`, `Hold = 6`, `Skew = 4` | S1 to S3, S4a to S13 hold | 766,677 / 149,340 | 3 s |
| `IntegrationLeak.cfg` (ci) | 1, 0, 0, 0; `TTL = 3`, `StallKill = 4`, `Hold = 6`, `FrameLag = 1`, `MaxLeaks = 1`, `FrameOnLiveness` off | violates S14 `NoDeathFromCut` (SE-2509) | 13,208 / 4,421 | 1 s |
| `IntegrationLeakWindow.cfg` (ci) | as `FixedLeak.cfg`, `RelayReturn` off | violates S15 `LeakFreeRollback` (F9) | 57,633,241 / 8,238,186 | 93 s (sdx1, 5 workers) |
| `FixedLeak.cfg` (ci) | 1, 0, 1, 1; as above with `MaxLeaks = 2`, `Skew = 3`, `RelayReturn` | S1 to S3, S4a to S15 hold | 105,146,450 / 14,019,588 | 174 s (sdx1, 5 workers) |
| `FixedLarge.cfg` (manual) | 2, 1, 1, 1 | S1 to S3, S4a to S11 hold | see SE-2441 |  |
| `FixedLiveCrash.cfg` (manual) | 1, 1, 1, 0 | L1 to L6 hold | see SE-2441 |  |
| `FixedLiveLarge.cfg` (manual) | 2, 1, 0, 0 | L1 to L6 hold | 11,179,558 / 1,724,676 | 566 s (sdx0, 8 workers) |

Every other configuration has `StallKill = 0`: no stall clock, as before, `Skew = 0`: no second
node of r's host, and `MaxLeaks = 0`, `FrameLag = 0`. `RelayReturn` is on in the `Fixed*` configurations
and off in the others; without a leak it changes only a return whose heartbeat comes before the
relay's reconnect, which then resumes the window a little later. `SiblingWait` and `FrameOnLiveness` follow
`StallFromHeard` in them; they change nothing without `Skew` or a stall clock. The three stall
configurations were run on sirius, 4 workers, on 2026-12-07; the whole set again on sdx3 (see
SE-2503).

The CI set took 2006 s of TLC time on sirius in that setting; `Stack.cfg` and `Fixed.cfg` are most of it.

The CI set after PR 395 removed the fixed switches, on b47ec80d (PR 412 at 33122dc5 merged), sdx2,
2 workers, 3 GB heap, 2026-12-09: every run passes, 1,164 s of TLC time. The `Fixed*` runs give the
counts above or, where they differ, `FixedRestart.cfg` 23,144,230 / 2,712,866, `FixedReturnStall.cfg`
623,620 / 85,732. The runs that had `HoldFollowsWindow` off still find their defect with it on:
`IntegrationSnapshotJoin.cfg` 1,554 / 576, `IntegrationGwCrash.cfg` 1,712,235 / 372,095,
`IntegrationZombieVoxel.cfg` 108,736 / 31,898, `IntegrationZombieStorage.cfg` 2,429 / 849,
`IntegrationStorageGrace.cfg` 26,219,515 / 6,598,943.

## Changes since d9593e9

What moved in the modeled code between d9593e9 and cedcd24, and what the model does with it.

| Change | In the model |
| --- | --- |
| SE-2330, PR 288: the reaper skips a held relay's sessions; a kept client is attached again; a session the Gateway ended during the hold is not kept; `WatchKeptSession` | `ReaperSkipsHeld`, `RegionReattach` (now the code). The backstop is not modeled |
| SE-2364, PR 306: `LinkLossHold.Start`, `hold_start`, `BackAtTicks`/`HeldSinceTicks`, node-side `HoldSince`/`HoldReturns` | `OneHoldClock` rewritten: `rhold.back` and `gwLost.back` count from the side's own return, and a loss within `Quiet` continues the hold from its own start. The first version copied the Registry's window age, which the code does not do |
| SE-2365, PR 306: `LinkLossHolds` in `CapHeldSource` | `CapFromWindow`, unchanged |
| SE-2366, PR 307: node state check on global frames, `WaOutbox.Fence` | `AuthorityFence`, unchanged |
| SE-2367, PR 309: `RegistryState.LinkLoss`, `LinkLossDead`, `DiedOfLinkLossForLateSaveHold` | `WindowDurable` rewritten: the window survives `GwRestart`, the leases start fresh. `RollbackBound` gained one TTL per restart |
| SE-2362, PR 308: `SourceCleanup`, release instead of thaw | New switch `StaleSourceRelease` in `GwFail` and `Reconcile`, new invariant S10 |
| Not a code change, the first version left it out: a restarted region node claims its own partitions again | New action `RecoverR`. With it the model reaches a window that a node restart opened, not a cut (F5, second route), and SE-2362's two live copies |
| Not a code change: the balancer plans from node reports | `GwBegin` waits for a heartbeat that is due (`~BeatDue`), so no handover starts on a restarted Gateway before the region node was heard |
| `main` 4d84a7d merged: SE-2326 (PR 302, no Serving or recovery claim until the voxel replica caught up), SE-2330 (PR 303, a stalled request body is closed), SE-2104 (PR 324, Gateway swap by quick reconnect), SE-2155 (PR 325, warm standby World Authority), SE-2407 (PR 327, duplicate audit), SE-2345, SE-2388, lobby spawn | No change. They delay a step this model takes at once (a restarted region node serving, a recovery claim), or belong to other models: the Gateway swap and the standby to ClusterPhases, the audit to Handover. PR 327's rule (a source still releasing a committed handover is no duplicate) agrees with `OneLiveCopy`, which counts simulating copies only |
| SE-2310: the World Authority keeps a region node's online players for the hold; SE-2268 region keep; `ResumedClientRespawn` | Outside the model |

## Changes for SE-2441

Checked against 22ce5e3. Nothing in the link-loss code moved since cedcd24: the release added the
storage service (PR 279), parallel plain grid builds in the staged import (PR 296) and the
hung-release rig (PR 328).

| Change | In the model |
| --- | --- |
| The window reaches the state file by the coalesced flush (60 s), not at once | `winDisk`, `Flush`, `GwRestart(clean)`; proposed switch `WindowCommitPoint` (F6) |
| A Gateway restart ends every session (`OnSessionsSnapshot` after a restart: "unknown after reconnect") and re-arms the held-source cap at its first pass | `GwRestart` drops the sessions and keeps `held.on` with a fresh age. Before, the model let held sessions survive a restart and a held source never be capped after one |
| Writes of a Dead epoch besides World Authority commands: the voxel outbox and the storage service (PR 279) | `ZombieWork`, `ZombieWrite` replace `ZombieCommand`; switches `VoxelFence` (F7) and `StorageFence` (F8), proposed first, now the code |
| 0.3.61 (a1fd36d5): SE-2298, PR 339: a late lease sweep after a long lock hold renews the live leases first (`StallShield`) | New action `GwStall`, on the restart budget; `RollbackBound` already allows one TTL per restart. NodeLifecycle models it too (PR 339) |
| 0.3.61: SE-2478, PR 347: the sessions snapshot reconciles only sessions of earlier relay connections | `Reconnect` split into Ready and `Snapshot`, switch `SnapshotByConnection` (on in `Stack*`), S11 |
| 0.3.61: SE-2443 (one reconciliation pass at a time) and SE-2468, PR 342 (no handover cleanup or reconciliation after a persistence failure) | No change: the model's `Reconcile` is one atomic step already, and it has no persistence failure |
| The fixes: PR 335 (window flushed at once), PR 336 (voxel entries carry their epoch), PR 279's 8e30954d and 3a1bd73a (storage writes checked against the Registry, with a grace while it gives no verdict) | `WindowCommitPoint`, `VoxelFence`, `StorageFence` on in `Stack*`; new constant `StorageGrace`, variable `st`, actions `StoragePing`, `StorageNoVerdict`, `StorageBack`, invariant S4a. The `Stack*` configurations that showed F6 to F8 became `Integration*` |
| SE-2503 (0.3.63 live world): the lease sweep's stall branch (`SimulationStallKill`, 90 s) and the two node heartbeats, the liveness one without a frame | New constant `StallKill`, `reg.stall` and `reg.heard`, actions `FrameBeat` and `StallSweep`, switch `StallFromHeard` (off in `Stack*` and `Integration*`, the 0.3.63 code), S12 |
| SE-2508 (LINK-HOLD on 0.3.64): the first node of a region host to lapse is declared Dead while another node of the host was heard in the last half TTL | New constant `Skew`, `reg.sib` and `reg.late`, action `Straggler`, switch `SiblingWait` (PR 372), S13 |
| SE-2509 (LINK-STALL on 0.3.65): a heartbeat of r gets through the cut and uses up the once-per-90-s forgiveness; on the return the frame heartbeat comes late | New constants `MaxLeaks` and `FrameLag`, `reg.fgv` and `reg.upFor`, action `Leak`, switch `FrameOnLiveness` (PR 373), S14. `RollbackBound` gets one TTL and window per leak (F9) |
| SE-2510 (F9): a heartbeat does not resume the window while the Gateway has the host's region relay disconnected (`LinkLossHeard`, `RegionRelayDownSince`, `RelayContext.DownSinceTicks`) | Switch `RelayReturn`, operator `Heard` (reads `gwLost.on`), S15 |
| SE-2400: a region move confirmed early because `Preferred.Since` is not refreshed during a pause (the balance loop skips `RegionPass`) | Not modeled: balancing policy. A move the model's `GwBegin` can start any time it is not paused already covers an early move |
| PR 287 / SE-2326: no serving and no recovery claim while the voxel replica is behind | Not modeled: both gates fail open after their timeouts by design |
| The warm standby World Authority and the Gateway swap's freeze | Assumption above: the Authority runs on the main host; the swap's freeze is bounded |

## Changes for SE-2417

| Change | In the model |
| --- | --- |
| SE-2417, PR 395: `GatewayRegistry.LinkLossContinuation`, `PushLinkLossContinuation`, relay IPC type 6 (`LinkLossWindow`), `hold_end` in `control.rs`, the window clause in `OnRegionRelayLost` | `HoldFollowsWindow` was the proposed fix (F5) and is now the code: no switch. A loss within `Quiet` of the window's return counts the relay's and the Gateway's hold from the window (`WindowHoldAge`) |
| The fixes of SE-2235, SE-2330, SE-2362 and SE-2364 to SE-2367, all in PR 412 | Their switches are gone with the configurations that had them off (see Runs) |

## Findings

Each was checked against the code by reading it, not on a rig. The traces are attached to the
tickets. F1 to F5 and the reproduced defects are fixed in the modeled code. Since PR 395 the
model has those fixes without a switch; the configurations named below that ran with a fix off
are gone (see Runs).

- **F5, [SE-2417](https://tasks.cometworks.se/tasks/SE-2417): a flap can still leave players on Dead region nodes when the
  Registry's window is older than the relay's hold.** Open in the code at cedcd24, fixed by PR 395. SE-2364's fix
  makes each hold continue its own earlier hold, and only one the link came back inside. The
  Registry's continued window can be older than that, by two routes:
  - `StackEndedHoldFlap.cfg`, 21 steps. The relay's hold ends a lease TTL minus 10 s before the
    window. A return in that gap finds the relay's hold over (its players were reconnected and
    rejoin onto the region nodes) and the window still open ("nothing lost"). The ended hold is
    forgotten.
  - `StackCrashWindowFlap.cfg`, 15 steps, one cut and one crash. The window opens because every node of the
    region host was silent for a lease (here: its one node crashed) while the link was up, so the
    relay has no hold at all. The node restarts, claims its partition again and players rejoin.

  A cut inside the quiet then continues the window from its first opening. It runs out early or
  at once, and the region's nodes are Dead while the relay, the Gateway and the nodes hold their
  players for a fresh `holdSeconds`. Fixed by PR 395: while the link is up the Gateway tells the
  region relay until when a cut would continue the window and when it ends (relay IPC type 6,
  `LinkLossWindow`), and a loss in that time ends the relay's and the Gateway's hold 5 s before
  the window's end. The model's proposed switch `HoldFollowsWindow` is the code now
  (`WindowHoldAge`).
- **F6, [SE-2444](https://tasks.cometworks.se/tasks/SE-2444): a Gateway crash soon after a window
  opened forgets it.** `IntegrationGwCrash.cfg`, 21 steps. SE-2367 persists the window, but
  `LinkLossHeld` only calls `Persist()`, and the coalesced flush writes it up to 60 s later. A
  crash in that time reloads no window; the fresh leases lapse and open a new full window, so the
  takeover comes up to a window later than `RollbackBound` allows. A clean stop or a swap
  checkpoints first and is not affected. Switch `WindowCommitPoint` (flush when a window opens,
  resumes or expires). Fixed by PR 335 on `se-2367-durable-link-loss-window` (c5619c8, merged
  into this tree): `PersistLinkLoss` flushes at once on those three and on a `LinkLossDead` add.
- **F7, [SE-2445](https://tasks.cometworks.se/tasks/SE-2445): a Dead node's voxel edits reach the
  World Authority.** `IntegrationZombieVoxel.cfg`, 17 steps. The voxel outbox drains between the link's
  return and the 409; `VoxelJournalService.Accept` checks the Authority generation only, and
  `FenceForRejection` fences `WaOutbox` but not the voxel outbox. The outbox is on disk, so a
  Dead epoch that crashed sends its entries from the next, Active epoch as well: the fix has to
  check the entry's epoch, not the sender's. Switch `VoxelFence`. Fixed by
  PR 336 on `se-2366-authority-fence` (1940c0a, merged into this tree): each entry carries its
  writing epoch, the World Authority refuses an epoch the Registry has as Dead, across a restart
  too (`NodeRegistration.DeadEpoch`), and `FenceForRejection` drops the voxel outbox. Two
  differences from the switch: the fix also refuses the Dead epoch's entries written before it was
  declared Dead (they belong to the rolled-back timeline as well; the model only has entries
  written as a Dead epoch), and it accepts entries without an epoch, written by 0.3.5x, so a node
  updated during a cut can still replay those. Left open: the World Authority reads the node
  rows through a 1 s cache and keeps its last copy while the Registry is unreadable, so an epoch
  declared Dead within that second, or during a Registry outage, is not refused yet. The fence is
  complete only once the World Authority and the Gateway run the new build.
- **F8, [SE-2446](https://tasks.cometworks.se/tasks/SE-2446): the storage service accepts a Dead
  node's writes.** `IntegrationZombieStorage.cfg`, 17 steps. It checks the join token only; the window
  is from the return to the 409 plus plugin retries. Switch `StorageFence`. Fixed on PR 279's
  branch (8e30954d, then 3a1bd73a; merged into this tree): a node
  identifies with its node id and epoch (`StorageClient.IdentifyAs`), cluster-storage asks the
  Registry per write (`GatewayRegistry.IsMember`, `GET /registry/nodes/member`: that epoch and not
  Dead, so a Closed node still writes) and answers Fenced or, without a verdict, Unavailable;
  `StorageClient.Fence` closes the store on the first Fenced answer, in `FenceForRejection` and on
  the heartbeat's 409. Since 3a1bd73a the service also asks at each ping of an identified
  connection (2 s). When the Registry gives no verdict, it admits a write if that connection's last
  verdict was "member" and is younger than the lease time less one ping (8 s at the default 10 s
  lease), and answers Unavailable otherwise. A Dead verdict stays fenced for the connection. The
  model's `Refused("storage")` and `StorageGraceOpen` match that. Stated bound, checked as S4a: a
  node declared Dead while its storage connection is alive can still write for up to the grace,
  but only if the Registry stops answering within one ping of the declaration.
  `IntegrationStorageGrace.cfg` reaches it. A node behind a cut gets no verdict, so its last one
  is older than the grace by the time it is Dead. Not covered by the fix, and not by the model: a write admitted just before `DeclareDead` (as before a cut), a connection that
  never identifies (operator tools, older nodes) and an older Registry without the route.
- **[SE-2478](https://tasks.cometworks.se/tasks/SE-2478): a join through a region relay as it
  reconnects is removed by the sessions snapshot.** `IntegrationSnapshotJoin.cfg`, 14 steps: the region
  client's hold ends, the IPC comes back, the client joins again through the region relay, and
  the snapshot, made at Ready without it, removes it as unlisted. gateway-rs sends the snapshot
  from its control thread on Ready, while the data plane forwards the join, which reaches the
  Registry first. The first version of this model reconciled the snapshot in the same step as the
  return and could not see it. Fixed by PR 347 (6efe871e, in a1fd36d5): each Hello
  starts a new relay connection, each join records the connection it came on, and a snapshot
  reconciles only sessions of earlier connections, so held sessions the relay lost are still
  removed (SE-2330). Switch `SnapshotByConnection`.
- **F1, [SE-2364](https://tasks.cometworks.se/tasks/SE-2364): after a flapping link the Registry takes the region over while its relay
  still holds players on it.** `IntegrationFlapZombie.cfg`, 18 steps. A cut lapses the lease and
  opens the window; the link returns inside it; a second cut starts before the lease would lapse
  within the 30 s quiet. `LinkLossHeld` then continues the old window from its first `Opened`, so
  once the two cuts together reach `holdSeconds` the window has already run out when it reopens:
  the nodes are Dead at once and the main host recovers their partitions. The relay
  (`control.rs`), `OnRegionRelayLost` and the node-side hold each started a fresh `holdSeconds` at
  the second loss. Region players keep playing on the Dead nodes for up to the whole hold while
  the main host runs the recovered copies. Fixed by PR 306, switch `OneHoldClock` (the relay
  continues its earlier hold the way the Registry does). Needs a lease below the quiet period: the default 15 s, not the
  rehearsal's 60 s.
- **F2, [SE-2365](https://tasks.cometworks.se/tasks/SE-2365): the held-source cap declares a region node Dead inside the link-loss
  window.** `IntegrationCapInWindow.cfg`, 13 steps. A handover to a region node is cut after the
  target claimed its import; the source is held. `CapHeldSource` counts `holdSeconds` from then,
  the window counts `holdSeconds` from the lease's lapse, a lease later. `DeclareDead` is not
  subject to `LeaseHeld`, so the target node dies up to a lease TTL (minus the import timeout)
  before the window ends, with every partition it owns, although a return in that gap is logged
  as "nothing lost". Fixed by PR 306, switch `CapFromWindow` (the cap waits while the target's
  host is held).
- **F3, [SE-2366](https://tasks.cometworks.se/tasks/SE-2366): a region node declared Dead still gets World Authority commands accepted
  when the link returns.** `IntegrationZombieCommand.cfg`, 15 steps. The Gateway forwards a node's global
  frame when its origin matches the registered row at that endpoint and the Authority generation
  matches; neither it nor the Authority looks at the node's state or epoch. The node's `WaOutbox`
  applied each command locally during the cut and retries it until it is answered, so after a
  takeover the commands of a timeline that was rolled back reach the ledger before the 409 stops
  the node. Fixed by PR 307, switch `AuthorityFence`.
- **F4, [SE-2367](https://tasks.cometworks.se/tasks/SE-2367): a Gateway restart forgets the link-loss window.**
  `IntegrationRestartRollback.cfg`, 21 steps. `_linkLoss` is in memory. After a restart during a cut the
  leases start fresh, lapse again and open a new full window, so the takeover comes up to a lease
  and a window later than the bound says, and `DiedOfLinkLoss` forgets its epochs. Fixed by
  PR 309, switch `WindowDurable`; one lease TTL per restart remains (see the rollback bound).
- **[SE-2503](https://tasks.cometworks.se/tasks/SE-2503): a region node that simulated through a cut over 90 s is declared Dead
  as stalled.** Found on the 0.3.63 live world (node-37), then modeled. Two routes to the sweep's
  stall branch, which declares a node Dead whose lease is live and whose last frame report is
  `SimulationStallKill` old. `LinkLossHeld` holds nothing for a live lease:
  - `IntegrationReturnStall.cfg`, 10 steps. The cut outlasts the stall kill inside the window. On
    the return the liveness heartbeat comes first and renews the lease. `ForgiveFrozenSilence` ran
    only for the frame heartbeat and only on a lapsed lease, so the silence stays on the stall
    clock, and the sweep runs before the frame heartbeat.
  - `IntegrationStallShield.cfg`, 9 steps, no return. The StallShield (SE-2298) renews the live
    lease during the cut, the stall clock reaches the kill before the lease lapses, and the window
    never opens.

  PR [cluster#371](https://github.com/CometWorks/cluster/pull/371), switch `StallFromHeard`: the Registry keeps
  when it last heard each epoch; any heartbeat after half a TTL of silence forgives it, and the stall
  branch skips a node not heard for half a TTL.
- **[SE-2508](https://tasks.cometworks.se/tasks/SE-2508): the first region node to lapse in a cut is declared Dead
  before the window opens.** Found on LINK-HOLD with 0.3.64, then modeled. `IntegrationSiblingLapse.cfg`:
  another node of the host gets a heartbeat through after the cut started, r's lease lapses while
  that node was heard in the last half TTL, and `LinkLossHeld` reads it as r's own failure. PR
  [cluster#372](https://github.com/CometWorks/cluster/pull/372), switch `SiblingWait`: such a lapse
  waits one TTL for the window. A straggler up to 1.5 TTL after r's last heartbeat is covered; a
  node of the host heard later than that means r failed on its own.
- **[SE-2509](https://tasks.cometworks.se/tasks/SE-2509): a heartbeat that leaks through a cut makes the return a
  stall.** Found on LINK-STALL with 0.3.65, then modeled in general: r's heartbeats leak through
  the cut in any order (`Leak`), the frame heartbeat may come late after a return (`FrameLag`), and
  one invariant, S14, covers the stall, sibling and window deaths together. `IntegrationLeak.cfg`:
  a leaked liveness heartbeat uses up the forgiveness, the return's liveness heartbeat has no frame
  and is not forgiven, and the stall branch ends r before its frame heartbeat. PR
  [cluster#373](https://github.com/CometWorks/cluster/pull/373), switch `FrameOnLiveness`: the
  liveness heartbeat carries the frame, so any heartbeat of a running node shows it simulating. The
  forgiveness keeps its rate limit; it now matters only for a process that froze whole.
  The model starts r already running, so the world load before that is outside it. On 0.3.66 the
  liveness heartbeat also sent the frame during the load, where it stays at 0, and a load over
  `StallKill` got every node of the live world declared Dead
  ([SE-2511](https://tasks.cometworks.se/tasks/SE-2511)). The frame now goes out only once the
  session is Ready, as the persistence heartbeat's did before PR 373. P2-SLOW-LOAD tests it; the model
  needs no change.
- **F9, [SE-2510](https://tasks.cometworks.se/tasks/SE-2510): a leaked heartbeat restarts the window.** It
  resumes the window as a return; the cut is seen again a lease TTL later, past `LinkLossQuiet` on the
  live config (30 s against 60 s), so a fresh window opens. Each leak can add a TTL and a window of
  unsaved play before a window runs out. `RollbackBound` allows for it. Fixed by switch
  `RelayReturn`: while the Gateway has the host's region relay disconnected, a heartbeat does not
  resume the window. It still renews the lease, so r is not Dead for it, but the window keeps its
  first opening and runs out on time; at most the last leak keeps r one TTL longer. A real return
  reconnects the relay, and the next heartbeat resumes the window as before. A Gateway that
  restarted during the cut counts the relay as disconnected until it connects (otherwise S15 fails
  in `FixedLeak.cfg`: a leak after the restart resumed the window). A host without a relay keeps
  the old rule. Rules tried first and rejected by the model: counting the quiet from
  the cut instead of the lapse (S3 fails in `Fixed.cfg`: a cut just inside the quiet of a real
  return continues the window, while the relay, which counts from its own detection, holds
  afresh); treating a heartbeat as a leak when it is the only one since the resume (S15 fails in
  `FixedLeak.cfg` with two leaks within a TTL); continuing the window while the relay has not
  reconnected since it opened (S3 fails after a crash with the link up, where the relay was never
  lost). `IntegrationLeakWindow.cfg` shows F9 against S15.
- **Reproduced, SE-2235:** `MainLateImport.cfg`, 5 steps. The shortest trace needs a delayed body
  and no cut: the handover fails after the capture, the discard reaches a target that does not
  know the transfer, the source thaws, then the body arrives and is imported. A cut during a
  handover into the region gives the same end with the discard unanswered. `LateImportFence`
  (PR 263, on the integration branch) closes both.
- **Reproduced, SE-2330:** `IntegrationReaper.cfg` (the reaper removes the sessions of a held relay
  inside the hold, and the relay ends them at the return) and `IntegrationStuckClient.cfg` (a
  region-relay client of a main-host node is kept but never attached again). PR 288's fixes are
  the switches `ReaperSkipsHeld` and `RegionReattach`.
- **Reproduced, [SE-2362](https://tasks.cometworks.se/tasks/SE-2362):** `IntegrationStaleThaw.cfg`, 9 steps. A handover is committed
  in the Registry, the target crashes and restarts before its own commit, and the reconciliation
  thaws the main-host source at the old generation. `IntegrationStaleThawCopies.cfg` goes on to
  the two live copies the ticket describes: the restarted target claims the partition while the
  thawed source still simulates it. PR 308 releases the source instead, switch
  `StaleSourceRelease`.
- **Not modeled: the edges of the quiet period.** Each side decides "within 30 s of the return"
  from its own events: the relay from its IPC loss (cut + 10 s) and IPC return, the Registry from
  the lease lapse (last heartbeat + TTL) and the first heartbeat after the return. With a 15 s
  lease the relay's interval is about 5 s shorter, so it continues whenever the Registry does,
  unless heartbeat phases add up to more. The ticks here are too coarse for that; noted on
  SE-2364.
- **Not a finding:** with the link back exactly when the window runs out, the sweep and the first
  heartbeat race. Either the node is Dead and fences within a second, or the heartbeat renews the
  lapsed lease and nothing is lost. `LinkLossHeld` can set `Expired` and add the epoch to
  `_linkLossDead` from a read before the heartbeat wins; the log line then says the window ran out
  for a node that lives on.
- SE-2337, SE-2222 and SE-2310 are outside this model: a slow answer on a healthy link, the tee
  transfer, and the player lists of the relays.

## Unit mode (SE-2943)

With `Units = TRUE` r owns a unit row instead of the partition, and the client's character row is on
r too. The timers, the window, the relays and the handover machinery are unchanged; what changes is
what the Registry does with r's row and how r holds.

| Model | Meaning | Code |
| --- | --- | --- |
| `rquiet`, `RFenced` | ticks since r's ownership heartbeat was last answered; r holds its simulation at `TTL`. The answer's lease leaves the region window out, so r holds after one TTL behind any cut and runs on when the link is back | `LeaseSelfFence`, `MultiHost.LeaseGuarantee` |
| `Dead(r)` | a Dead r keeps the row; nothing is released | `UnitOwnership.UnitNodeLost` (Dead, Empty, gone, another epoch) |
| `Reassign` | the sweep moves a lost owner's unit to r's new epoch if it runs Active, else to m, from the Registry's save | `UnitOwnership.ReconcileUnits`, `ReassignTarget` (the region's own nodes first, else the rest of the cluster) |
| `Restart` | a restarted r is a new epoch; its old row stays until the next sweep moves it | `UnitNodeLost` (epoch) |
| `RecoverR` | r's new epoch resumes the unit from the Registry's save; what r simulated since that save is lost | `GhostGrids.Flip.Resume` |
| `chr`, `bodyR`, `LoadSavedBody` | the character row and r's copy of the body. Once r is lost, a join loads the body alone from the Registry's save on m (or on r's new epoch) | `CharacterUnits.ResolveCharacterRoute`, `LoadSavedBody` |

Properties added (the partition ones that still apply are checked as well; `OwnerNotDead` is left
out, since between r's restart and the next sweep the row names r's old epoch by design):

| | Property | Promise |
| --- | --- | --- |
| U1 | `UnitOneSimulating` | m and r never simulate the unit at the same time |
| U2 | `UnitRollbackBound` | a takeover loses at most `SaveEvery + TTL`, plus one `TTL` per heartbeat that leaks through the cut. Smaller than S8: r holds after one TTL, so what the window keeps is not simulated and not lost |
| U3 | `UnitReturnKeeps` | while r's first epoch is Active (a return inside the window), nothing is lost and the unit was never moved |
| U4 | `OneLiveBody` | the body is never live on r and loaded from the save on m at the same time |
| U5 | `BodyWaitsInWindow` | the body is loaded on m only after r is Dead or restarted, never inside the window |

The takeover itself is reached: invariants that say "m never simulates a moved unit", "nothing is
ever lost", "the body never moves to m" and "r's new epoch never gets the unit" each fail within 13
steps of `UnitsRestart` with a crash added.

### Runs

2026-12-20, msi (Linux, 20 cores), TLC 2.19, 4 to 8 workers, 8 to 10 GB heap. Every fix on, `RelayReturn`,
`MaxTransfers = 0`, ticks as above.

| Configuration | TTL, Hold; cuts, crashes, restarts, leaks | Other | Checks | Result | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- | --- | --- |
| `UnitsFixed.cfg` (CI) | 2, 4; 2, 1, 0, 0 | | safety, U1 to U5 | pass | 16,125,120, 2,414,874 | 29 s |
| `UnitsRestart.cfg` (CI) | 2, 4; 2, 0, 1, 0 | `StorageGrace = 1` | safety, U1 to U5 | pass | 57,384,463, 6,210,060 | 48 s |
| `UnitsLeak.cfg` (CI) | 2, 4; 1, 0, 0, 2 | | safety, U1 to U5 | pass | 274,643, 43,624 | 2 s |
| `UnitsLive.cfg` (CI) | 2, 4; 1, 0, 0, 0 | `FairSpec` | L1 to L6 | pass | 44,660, 7,003 | 5 s |
| `UnitsLarge.cfg` | 2, 4; 2, 1, 1, 0 | `StorageGrace = 1` | safety, U1 to U5 | not finished: stopped at 55,280,594 distinct, no violation | | 25 min |
| `UnitsLeakLarge.cfg` | 3, 6; 1, 1, 1, 2 | stall kills 4, skew 3, frame lag 1 | as above, S14 | not finished: stopped at 61,052,393 distinct, no violation | | 25 min |
| `UnitsLiveCrash.cfg` | 2, 4; 1, 1, 0, 0 | `FairSpec` | L1 to L6 | pass | 2,046,910, 349,096 | 354 s |

No violation in unit mode. `UnitsLiveCrash` first failed `Settles`: r restarts, the sweep gives it the
unit, and r never resumes it because heartbeats and ticks keep interrupting the model's `RecoverR`
step. That is the model's atomicity, not the code's, so `RecoverR` has strong fairness in unit mode.
The partition runs give the same state counts as the model before the change. `check.sh RegionLinkLoss --all` ran
through `IntegrationLeakWindow` (16 runs as expected, `Fixed.cfg` with the counts in the table above) and was
stopped in `FixedLarge` after 54 min (165,575,276 distinct, no violation); `FixedLiveCrash` and `FixedLiveLarge`
did not run. What a region player sees during a cut in unit mode: the relay holds the
session, r stops simulating one TTL after its last answered heartbeat and resumes on the return with
nothing lost; a window that runs out costs at most the save age plus one TTL.
