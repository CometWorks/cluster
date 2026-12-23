# RegionLinkLoss model

Multi-region link loss: what the main host and a region host do when the link between them is cut,
how long each of them holds what it has, what a return inside the hold keeps, and how the Registry
gives the region's unit to the main host when the hold runs out. One main host (Gateway, Registry,
World Authority, main relay, node `m`), one region host (region relay, node `r`), one unit, one
client on each relay, and the character row of the region client's body.

The model has a clock. Each timer of the hold is a small counter, so TLC finds the sequences in
which two timers that should agree do not. Unit flips, the lease rules and the unit saves are
reduced to what a cut touches; their own models check them in full.

Since SE-2946 the cluster runs on units only (`Docs/GhostGrids.md`, "Units only"), and so does the
model. Until then it had a partition mode as well, with the partition handover, the held-source
cap and partition recovery; f8be0742 is the last commit with that mode. "History" below lists what
it found.

## Sources

- `clustering-plan` `Plan/MultiRegion.md` §4.5 (the relay when the Registry is unreachable), §10
  (timeouts), §11 (link loss, with its "As built" list). Read on the branch
  `se-2191-multi-region-design`.
- `Docs/GhostGrids.md`: "Units only", "Node loss and link loss", "Characters".
- The code on `main` after SE-2946. The model was first written from the multi-region branch
  (`se-2189-multi-region-integration` at d9593e9, then cedcd24, 22ce5e3, 81392f3 and a1fd36d5),
  followed the code through PR 412 (0.3.69) and SE-2943's unit control plane, and lost its
  partition mode with SE-2946.
- Related models: `Models/NodeLifecycle` (leases, the 409 fence and the self-fence in full),
  `Models/GhostFlip` (unit ownership and flips; the Registry refuses a flip into or out of a node
  its window holds, so none is modeled here), `Models/UnitSaves` (a unit's saves on the Registry
  and their copies), `Models/CharacterUnits` (the character row).

Node members named without a class (`RegistryLoop`, `SimulationHeld`, `FenceForRejection`) belong
to the node's Registry client, the class `PartitionPersistence` at f8be0742.

### Where the document and the code differ

| | Document | Code (modeled) |
| --- | --- | --- |
| Detection | No heartbeat from any node of the host and no message from its relay for 10 s (§11) | Node leases only: the window opens when a region node's lease has lapsed and no other node of its host was heard in the last half TTL. The relay's IPC plays no part (`GatewayRegistry.LinkLossHeld`) |
| Start of the window | At the detection | At the lapsed lease's expiry time, one lease TTL after the last heartbeat. The relay starts its own hold 10 s after the cut (`control.rs`), so the two holds end a lease minus 10 s apart |
| A cut soon after a return | "a cut inside that quiet continues the same window" | The Registry's window continues from its first opening. The relay's hold, the Gateway's hold of the relay's sessions and the node-side client hold continue their earlier hold by the same rule (`LinkLossHold.Start`, `hold_start`), each from its own loss and return times, and end by the continued window's end (SE-2417) |
| What the window keeps | The region host simulates on; a takeover loses "everything simulated on the region host during the window" | r holds its simulation one lease after its last answered heartbeat (`LeaseSelfFence`; `MultiHost.LeaseGuarantee` leaves the window out of the lease it names), so during the window nobody simulates the unit. A return inside the window loses nothing; a window that runs out loses the save age and one lease |
| The takeover | The main host recovers the region's partitions from its save copies | `ReconcileUnits` gives a lost owner's unit to a live node, the region's own first, which resumes it from the Registry's unit save |
| Client front timeout | "client front timeout 120 s, longer than the window" | True for the rig's 30 s window, not for the 180 s default. Not modeled |
| Sessions of a held relay | `relayHeld` per session, removed when the hold ends (§4.5) | One `LostAtTicks` per relay; the dead-session reaper skips the sessions of a relay whose `LostAtTicks` is set (SE-2330) |
| The window's state | Not said | In the Registry's persisted state (`RegistryState.LinkLoss`, SE-2367), flushed at once when it opens, resumes or runs out (`PersistLinkLoss`, SE-2444). Leases are not persisted: nothing expires for one lease TTL after a Gateway start (`_expiryHoldUntil`) |

## Actors and state

| Model | Meaning | Document | Code |
| --- | --- | --- | --- |
| `link`, `cutAge` | The link between the hosts, and the ticks since it went down | §11 | the rig's netem cut |
| `reg.rState`, `reg.rEp`, `reg.lease` | r's node row, its epoch and the age of its lease | | `GatewayRegistry.Heartbeat`, `NodeRegistration.LeaseExpires` |
| `reg.stall`, `reg.heard` | The age of r's last frame report as the Registry sees it, and of its last accepted heartbeat (SE-2503); only with `StallKill > 0` | | `NodeRegistration.SimulationProgress`, `Heard` |
| `reg.sib`, `reg.late` | The ticks since the Registry last heard another node of r's host, and how many more ticks of the cut one of its heartbeats may still get through (SE-2508); only with `Skew > 0` | | the other `NodeRegistration` rows of the host in `LinkLossHeld`; a row's host is `GatewayRegistry.HostOfRow` |
| `reg.fgv`, `reg.upFor` | Ticks since r's silence was last forgiven (the once-per-`StallKill` limit), and since the link came back (the frame heartbeat may wait `FrameLag` of them) (SE-2509) | | `LiveProcessHold.cs` `_frozenSilenceForgiven`; `RegistryLoop` in a request timeout |
| `reg.win` | The link-loss window of the region host: open or resumed, its age since it opened, the ticks since the return | §11 | `RegionLinkLoss.cs` `LinkLossWindow` (`Opened`, `Resumed`, `Expired`) |
| `reg.owner` | The unit's row: owner node, node epoch and unit epoch (`gen`) | GhostGrids "Unit ownership" | `UnitOwnership.cs` `UnitRow.Owner`, `Epoch` |
| `up`, `ep` | r's process and its epoch | | |
| `live` | The unit epoch at which a node simulates the unit, 0 if it does not | | `UnitNodeState.Role` (`sim`) and `Epoch` |
| `rquiet`, `RFenced` | Ticks since r's last answered persistence heartbeat; at `TTL` r holds its simulation | | `LeaseSelfFence` (`Answered`, `Held`), `SimulationHeld`, `MultiHost.LeaseGuarantee` |
| `unsaved`, `lost` | Ticks the owner simulated since its save reached the Registry; the most a takeover threw away | §11 | `UnitSaveDurability.cs` (the save is committed before the post is answered), the save posts in `GhostGrids.Flip.cs` and `GhostGrids.Shadow.cs` |
| `chr`, `bodyR` | The character row of the region client's body (node and epoch), and r's copy of the body | GhostGrids "Characters" | `ClusterRegistry/CharacterUnits.cs` (`CharacterUnitRow`), `Shared/Cluster/CharacterUnits.cs` |
| `cl` | A client's session: playing, held or gone, its node and its relay | §4.5, §11 | `ClientSession`, gateway-rs sessions |
| `gwHas` | The Gateway knows the session | §4.5 | `DirectGateway._clients` |
| `rhold` | The region relay's IPC hold, and the ticks since it came back from one (`back`) | §4.5 | gateway-rs `control.rs` (`hold_until`, `hold_since`, `back`) |
| `gwLost` | The Gateway's view of the lost relay, with the same `back` | §4.5 | `RelayContext.LostAtTicks`, `BackAtTicks`, `HeldSinceTicks`, `DownSinceTicks`, `SweepRegionRelays` |
| `outbox` | What r's Dead epoch has not sent yet: a World Authority command, a voxel edit, a plugin storage record | | `WaOutbox`, the `VoxelJournalService` outbox, `StorageClient` |
| `snap` | The region relay's sessions snapshot: pending, whether it ends a hold that had not run out, the clients that joined on the new connection meanwhile | §4.5 | `OnSessionsSnapshot`, `RelayContext.Connection` |
| `st` | The storage service: the Registry gives no verdict (`down`), and the age of the last "member" verdict for r's connection | | cluster-storage `server.rs` (`ask`, `Caller.member_at`) |
| `budget`, `hist` | Failures used; history flags the properties read | | |

## Actions

| Action | Meaning | Document | Code |
| --- | --- | --- | --- |
| `Tick` | One tick on every timer; waits for every step that is due | | |
| `Cut`, `Heal` | The link goes down and comes back | §11 | |
| `Sweep` | A lapsed lease opens the window or continues the old one; a window that ran out makes r Dead, and r's unit goes to m (`Dead`) | §11 | `GatewayRegistry.ExpireLeases`, `LeaseHeld`, `RegionLinkLoss.cs` `LinkLossHeld`; `UnitOwnership.ReconcileUnits`, `ReassignTarget` |
| `Beat` | The liveness heartbeat: lease renewed, an open window resumed (not while the Gateway has the relay lost, SE-2510), the silence forgiven, with `FrameOnLiveness` the frame; its unit report drops a copy the Registry has as another node's. Without a stall clock it stands for both heartbeats and feeds the self-fence | §11 | `GatewayRegistry.Heartbeat`, `LinkLossHeard`, `ForgiveFrozenSilence`; `ClusterRuntime.RegistrationHeartbeat`; `UnitNodeState.OnDecision` |
| `FrameBeat` | The persistence heartbeat: it carries the frame, which moved (the last answer let r run on), renews the lease, resumes the window, and its answer restarts r's self-fence clock | | `RegistryLoop` (`SimulationFrame`, `LeaseSelfFence.Answered`), `GatewayRegistry.Heartbeat` |
| `Straggler` | Another node of r's host gets a heartbeat through after the cut started, up to `Skew` ticks into it (SE-2508) | | the rig's LINK-HOLD on 0.3.64 |
| `Leak` | One heartbeat of r, the liveness or the frame one, gets through the cut and is answered, up to `MaxLeaks` (SE-2509) | | the rig's LINK-STALL on 0.3.65 |
| `StallSweep` | The stall branch of the sweep: a live lease whose last frame report is `StallKill` old, not held by an open window, makes r Dead. With `StallFromHeard` it needs a heartbeat in the last half TTL | | `GatewayRegistry.ExpireLeases` (`SimulationStallKill`) |
| `Fence409` | The heartbeat of a Dead epoch is refused; r drops everything and exits | §11 | `GatewayRegistry.Heartbeat` ("is dead"); the 409 branch of `RegistryLoop` and `FenceForRejection` (`WaOutbox.Fence`, `ClusterRuntime.FenceSharedStore`, `VoxelJournalService.FenceOutbox`) |
| `ZombieWork(k)` | A write of r's Dead epoch waits to be sent: `k` is `wa`, `voxel` or `storage` | | `WaOutbox.Enqueue`, the `VoxelJournalService` outbox, `StorageClient` |
| `ZombieWrite(k)` | The write reaches the main host and is accepted unless a fence refuses it (`Refused`) | | `DirectGateway.RouteGlobalMessage` (node state check, SE-2366), `VoxelJournalService.Accept` with `VoxelEpochFence` (the entry's epoch against `NodeRegistration.DeadEpoch`), cluster-storage `server.rs` with `GatewayRegistry.IsMember` |
| `StoragePing` | The storage service asks the Registry about r's identified connection (every 2 s, inside a tick); a cut connection gets no verdict | | `server.rs` `ask`, `Caller.member_at` |
| `StorageNoVerdict`, `StorageBack` | The Registry gives the storage service no verdict (`GwRestart` does the same), and answers again | | `server.rs` `ask` returning `None` |
| `Crash`, `Restart` | r's process dies (what it held in memory is lost, the voxel outbox files are not); cluster-hostd starts it as a new epoch on the same data root, and nothing holds before its first answered heartbeat | | `LeaseSelfFence.Held` (no lease named yet) |
| `GwStall` | The Registry's lock was held so long that the sweep runs late: a lease still live gets a fresh TTL; counted with the restarts | | `StallShield.cs` `ShieldLeasesAfterStall` (SE-2298) |
| `GwRestart` | The Gateway restarts: leases start fresh, the window is kept, every session ends, the relay counts as lost across a cut | | `RegistryState.LinkLoss`, `_expiryHoldUntil`, `OnSessionsSnapshot`, `RegionRelayDownSince` |
| `Save` | The owner's save reaches the Registry | §11 | `UnitSaveDurability.cs`, `/registry/units/save` |
| `Reassign` | The sweep finds r's unit row on an old epoch (r restarted) or a Dead one and gives it to r's Active epoch, else to m | GhostGrids "Node loss and link loss" | `UnitOwnership.ReconcileUnits`, `ReassignTarget`, `UnitNodeLost` |
| `Recover` | m resumes the unit the sweep gave it from the Registry's save | §11 | `UnitNodeState.OnDecision` (start), `GhostGrids.Flip.cs` `Resume` |
| `RecoverR` | r's new epoch resumes the unit the sweep gave it, from the Registry's save or its host's copy of the same stamp | | as `Recover` |
| `LoadSavedBody(t)` | Once r is lost, a join loads the body alone from its save on m or on r's new epoch | GhostGrids "Characters" | `CharacterUnits.ResolveCharacterRoute`, `LoadSavedBody` (`character.lostNodeSeconds`), `DirectGateway.CharacterUnits.cs` |
| `LinkTimeout` | The relay IPC and the node links across the cut time out: relay hold, Gateway hold, crossing clients held. A loss within `Quiet` of a return continues the earlier hold (SE-2364) and ends by a continued window's end (SE-2417, `WindowHoldAge`) | §4.5, §11 | `control.rs` (`Inbound::Lost`, `hold_start`, `hold_end`), `OnRegionRelayLost`, `LinkLossHold.Start`, `LinkLossContinuation`, `HoldForLinkLoss` |
| `RelayHoldEnd` | The relay's hold ends: its clients are force-reconnected | §4.5 | `control.rs` (`WorkerCmd::IpcLost`) |
| `GwHoldEnd` | The Gateway's hold of the relay's sessions ends | §4.5 | `DirectGateway.EndRegionHold` |
| `Reconnect` | The IPC is back (Ready): the relay's holds end and it sends its sessions snapshot, made now | §4.5 | `DirectGateway.OnRegionRelayReady`, `OnRegionLinkState`; gateway-rs control thread on Ready |
| `Snapshot` | The snapshot is reconciled: a session the Gateway does not know is ended, one the relay does not list is removed, kept clients are attached again. With `SnapshotByConnection` a join on the new connection is left alone (SE-2478) | §4.5 | `OnSessionsSnapshot`, `ClientSession.RelayConnection` |
| `MainBack` | A main-relay client of r is attached again, or reconnected when r is Dead | §11 | `HoldForLinkLoss`, `OnLinkConnected` |
| `Rejoin` | A disconnected client joins again and is routed to the unit's owner | | |

## Simplifications and assumptions

- One region node. The second node of SE-2508 is a clock (`reg.sib`), not a process. A crash of the
  only region node therefore opens the window too, which the code does as well for a host with one
  node.
- m, the Gateway's host, the World Authority and the main relay do not fail, except for
  `GwRestart`. The World Authority and its warm standby run on the main host; the swap's freeze
  belongs to `Models/ClusterPhases`. Of a Gateway crash's rollback only the window matters here,
  and it is flushed at once.
- The unit does not flip: the Registry refuses a grant into or out of a node whose window holds it
  (`RefuseLinkHeld`), and flips are `Models/GhostFlip`'s. The unit never goes offline either.
- The relay and the Gateway notice a loss and a return in the same step, and the Registry's first
  heartbeat comes in the tick of the return (see "Not modeled: the edges of the quiet period").
- The link is up or down for everything at once: IPC, node links, control calls and saves.
- `Cut` starts between ticks, when nothing is due, so every timer of one cut starts from the same
  instant.
- A save reaches the Registry within `SaveEvery` whenever the link is up and the owner simulates
  (`Save` is punctual).
- r's self-fence holds at `TTL` ticks, the code at the lease less 1 s; the Registry's lease lapses
  at `TTL` too. The game-thread stall rule of `LeaseSelfFence` (hold after a 30 s frame gap until
  a later heartbeat is answered) is not modeled: r's game thread never stalls here.
- A held r's frame counter stops (`SimulationHeld` skips the session update). Every answered
  persistence heartbeat lets r run on, so the next frame report shows movement: `FrameBeat` keeps
  "the frame moved".
- `ZombieWork` stands for what r wrote behind the cut before its self-fence as well as what a Dead
  epoch writes after the return: the fences check the epoch when a write arrives, not when it was
  made.
- The node-side client hold (`DirectTransportNodeLinkPatch`), its extra two minutes and the 30 s
  backstop for a kept session that is not attached again (`WatchKeptSession`) are not modeled.

## Properties

| | Property | Promise |
| --- | --- | --- |
| S1 | `UnitOneSimulating` | m and r never simulate the unit at the same time, a Dead epoch's copy included |
| S2 | `NoClientOnZombie` | Behind a cut, no client plays on a region node the Registry has declared Dead |
| S3 | `NoZombieWrite` | Nothing a Dead epoch sends is accepted: no World Authority command, voxel edit or storage record |
| S3a | `ZombieWriteInGrace` | SE-2446's bound: the only accepted write of a Dead epoch is a storage write admitted on the connection's last "member" verdict while the Registry gave none, within `StorageGrace` of that verdict |
| S4 | `KeptInsideHold` | A client held through a cut that ends inside every hold is not dropped at the return |
| S5 | `UnitRollbackBound` | A takeover loses at most `SaveEvery + TTL`, plus one `TTL` per heartbeat that leaked through the cut and was answered |
| S6 | `NoStaleCopy` | A node that is not a Dead epoch simulates only the unit epoch the Registry has as its own |
| S7 | `JoinSurvivesSnapshot` | A client that joined through a region relay as it reconnected keeps its session (SE-2478) |
| S8 | `NoStallFromCut` | r is not declared Dead as stalled: its silence behind a cut is the link's (SE-2503) |
| S9 | `NoDeadBeforeWindow` | r, up and cut off, is not declared Dead because another node of its host was heard shortly before: the window decides (SE-2508) |
| S10 | `NoDeathFromCut` | S8 and S9 together, whatever gets through the cut in what order: only a window that runs out may end r (SE-2509) |
| S11 | `UnitReturnKeeps` | While r's first epoch is Active (a return inside the window), nothing is lost and the unit stays at its first unit epoch |
| S12 | `OneLiveBody` | The body is never live on r and loaded from its save on m at the same time |
| S13 | `BodyWaitsInWindow` | The body is loaded on m only after r is Dead or restarted, never inside the window |
| L1 | `WindowCloses` | Every window closes, by a return or by running out |
| L2 | `BalancingResumes` | The region tier's link-loss pause ends (`LinkLossPause`, read by `DirectGateway.UnitControl.cs`) |
| L3 | `SessionsSettle` | A held or disconnected client plays again |
| L4 | `ZombieFenced` | A Dead epoch that still runs is fenced |
| L5 | `Settles` | The unit ends up simulated on its owner, with every client there |

Liveness assumes the link comes back (`Heal` is fair) and that cuts, crashes and Gateway restarts
stop. r's resume (`RecoverR`) is one step between two heartbeats here, beside them in the code; it
has strong fairness so that the heartbeats can go on meanwhile.

The takeover is reached: invariants that say "m never simulates a moved unit", "nothing is ever
lost", "the body never moves to m" and "r's new epoch never gets the unit" each fail within 13
steps of `FixedRestart` with a crash added (SE-2943).

## Runs

Ticks: `TTL = 2`, `Detect = 1`, `Hold = 4`, `Quiet = 3`, `SaveEvery = 2`. The order of the real
values is kept (10 s detection < 15 s lease < 30 s quiet < 180 s hold), except that `Quiet` is
below `Hold` by less than in production.

Two families of configurations:

- `Fixed*`: the code, every switch on, and `StorageGrace = 1` (the code's 8 s: lease time less one
  ping, under one 15 s tick) where a Gateway restart is in the bounds. Without one the Registry
  always answers and `StorageGrace = 0` leaves out the ping states. Everything but S3 holds, which
  the storage grace replaces with S3a.
- `Integration*`: the code before a fix, to show that the model still catches the defect. Each
  turns off the switch of its defect and the switches of the fixes that came later, and checks
  `TypeOK` and the property that defect breaks. `IntegrationStorageGrace.cfg` has the storage fence
  and its grace on and one Gateway restart: it shows that the grace write is reachable.

Run on msi (Linux, 20 cores), TLC 1.7.4, 2026-12-21, `check.sh -j 4` with 4 workers and 8 GB heap
per run.

| Configuration | TTL, Hold; cuts, crashes, Gateway restarts, leaks | Other | Expectation | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- | --- |
| `IntegrationSnapshotJoin.cfg` (ci) | 2, 4; 1, 0, 0, 0 | `SnapshotByConnection` off | violates S7 `JoinSurvivesSnapshot` (SE-2478) | 1,879 / 752 | 1 s |
| `IntegrationZombieVoxel.cfg` (ci) | 2, 4; 1, 1, 0, 0 | `VoxelFence` off | violates S3a `ZombieWriteInGrace` (F7) | 91,087 / 34,958 | 2 s |
| `IntegrationZombieStorage.cfg` (ci) | 2, 4; 1, 0, 0, 0 | `StorageFence` off | violates S3 `NoZombieWrite` (F8) | 2,363 / 928 | 1 s |
| `IntegrationStorageGrace.cfg` (ci) | 2, 4; 2, 1, 1, 0 | `StorageGrace = 1` | violates S3 `NoZombieWrite`: the grace write is reachable | 4,511,859 / 1,383,668 | 13 s |
| `IntegrationReturnStall.cfg` (ci) | 2, 5; 1, 0, 0, 0 | `StallKill = 3`, `StallFromHeard` off | violates S8 `NoStallFromCut` (SE-2503, the return) | 1,037 / 415 | 1 s |
| `IntegrationStallShield.cfg` (ci) | 3, 6; 1, 0, 1, 0 | `StallKill = 4`, `StallFromHeard` off | violates S8 `NoStallFromCut` (SE-2503, the StallShield) | 8,081 / 2,654 | 1 s |
| `IntegrationSiblingLapse.cfg` (ci) | 4, 6; 1, 0, 0, 0 | `Skew = 4`, `SiblingWait` off | violates S9 `NoDeadBeforeWindow` (SE-2508) | 761 / 398 | 1 s |
| `IntegrationLeak.cfg` (ci) | 3, 6; 1, 0, 0, 1 | `StallKill = 4`, `FrameLag = 1`, `FrameOnLiveness` off | violates S10 `NoDeathFromCut` (SE-2509) | 14,166 / 5,538 | 1 s |
| `Fixed.cfg` (ci) | 2, 4; 2, 1, 0, 0 | | S1, S2, S3a to S7, S11 to S13 hold | 16,125,120 / 2,414,874 | 35 s |
| `FixedRestart.cfg` (ci) | 2, 4; 2, 0, 1, 0 | `StorageGrace = 1` | S1, S2, S3a to S7, S11 to S13 hold | 57,165,810 / 6,210,060 | 108 s |
| `FixedReturnStall.cfg` (ci) | 3, 6; 1, 0, 1, 0 | `StallKill = 4` | S1, S2, S3a to S8, S11 to S13 hold | 3,264,052 / 444,948 | 10 s |
| `FixedSiblingLapse.cfg` (ci) | 4, 6; 1, 1, 0, 0 | `Skew = 4` | S1, S2, S3a to S9, S11 to S13 hold | 2,504,642 / 469,688 | 7 s |
| `FixedLeak.cfg` (ci) | 2, 4; 1, 0, 0, 2 | | S1, S2, S3a to S7, S11 to S13 hold | 274,643 / 43,624 | 2 s |
| `FixedLive.cfg` (ci) | 2, 4; 1, 0, 0, 0 | `FairSpec` | L1 to L5 hold | 44,660 / 7,003 | 5 s |
| `FixedLiveCrash.cfg` (ci) | 2, 4; 1, 1, 0, 0 | `FairSpec` | L1 to L5 hold | 2,046,910 / 349,096 | 165 s |
| `FixedLiveLarge.cfg` (ci) | 2, 4; 2, 0, 0, 0 | `FairSpec` | L1 to L5 hold | 724,808 / 102,308 | 44 s |
| `FixedLeakLarge.cfg` (manual) | 3, 6; 1, 1, 1, 2 | `StallKill = 4`, `Skew = 3`, `FrameLag = 1` | S1, S2, S3a to S7, S10 to S13 hold | 663,289,075 / 99,775,558 | 1,096 s |
| `FixedLarge.cfg` (manual) | 2, 4; 2, 1, 1, 0 | `StorageGrace = 1` | S1, S2, S3a to S7, S11 to S13 hold | 840,256,081 / 96,984,737 | 1,162 s |

The CI set took 397 s of TLC time in that run and 322 s in a second one. A run that stops at a
violation finds a different number of states each time with several workers. The `Fixed*` runs
find as many distinct states as the `Units*` runs did before SE-2946 (2026-12-20, same host):
those had the partition handover off already.

## Changes for SE-2946

| Change | In the model |
| --- | --- |
| The partition code is gone: the partition row and its release at Dead, the handover (`DirectGateway.RunHandover`, `FencedHandover`, `ReconcileHandover`, `HandoverRecord`, `ValidateGrant`), the held-source cap (`CapHeldSource`), recovery claims (`ClaimPartition`), the fenced-orphan purge | The constants `Units` and `MaxTransfers`, the variables `frozen`, `staged`, `gw`, `body`, `held` and `reg.rec`, the actions `GwBegin` to `GwReleased`, `GwGiveUp`, `GwFail`, `OnImport`, `Reconcile`, `CapHeld` and `PurgeM`, and the partition branches of `Dead`, `Restart`, `Recover` and `RecoverR` are removed. The properties `OneLiveCopy` and `RollbackBound` (replaced by `UnitOneSimulating` and `UnitRollbackBound`), `OwnerNotDead`, `NoCopyAfterThaw`, `CommitNeedsRegistry`, `NoDeadInsideWindow` (only the held-source cap broke it) and `Unfreezes` go with them |
| The configurations | The `Units*` runs became the `Fixed*` runs (`UnitsLeakLarge` is `FixedLeakLarge`, with `StorageGrace = 0` as the partition `FixedLeak.cfg` had); the partition `Fixed*` runs are gone. `FixedLiveCrash` and `FixedLiveLarge` are small in unit mode and run in CI. Every `Integration*` run is a unit run now |
| SE-2444 (F6) does not reach unit mode | A Gateway crash that forgets a window only delays the takeover, while r is fenced: nothing more is lost. `IntegrationGwCrash.cfg` with `UnitRollbackBound` no longer fails (msi, 2026-12-21, on the model before the removal: 283,328,483 / 29,569,435 states, no error, 390 s), so it and the switch `WindowCommitPoint` are removed, with `winDisk`, `flushAge`, `Flush` and `PersistEvery`: every change of the window is written at once (`PersistLinkLoss`) |
| SE-2510 (F9) does not reach unit mode | A leaked heartbeat that restarts the window delays the takeover too, but r is fenced a lease after the leak whatever the window does, so the rollback grows by one TTL per leak with or without the fix (`UnitRollbackBound`). `IntegrationLeakWindow.cfg` no longer fails `LeakFreeRollback` (msi, 2026-12-21, before the removal: 433,281,753 / 66,480,872 states, no error, 671 s; `FixedLeak.cfg` with `RelayReturn` off: 261,378 / 43,093, no error). It and `LeakFreeRollback` are removed with the switch `RelayReturn`; the model has the fix (`Heard`, `GwRestart`) |
| The self-fence is fed by the persistence heartbeat only (`RegistryLoop` calls `LeaseSelfFence.Answered`) | With a stall clock, `Beat` (the liveness heartbeat) no longer restarts `rquiet`; `FrameBeat` does |

## History

Each finding was checked against the code by reading it. Those about the partition handover and
partition ownership were checked in partition mode until SE-2946; f8be0742 has their
configurations.

- F1, [SE-2364](https://tasks.cometworks.se/tasks/SE-2364): after a flapping link the Registry
  continued its window while the relay held its players afresh. Fixed by PR 306; `LinkTimeout`
  continues each hold from its own start.
- F2, [SE-2365](https://tasks.cometworks.se/tasks/SE-2365): the held-source cap declared a region
  node Dead inside the window. Partition handover; fixed by PR 306.
- F3, [SE-2366](https://tasks.cometworks.se/tasks/SE-2366): World Authority commands of a Dead
  region node were accepted after the return. Fixed by PR 307; `Refused("wa")`.
- F4, [SE-2367](https://tasks.cometworks.se/tasks/SE-2367): a Gateway restart forgot the window.
  Fixed by PR 309; `GwRestart` keeps it.
- F5, [SE-2417](https://tasks.cometworks.se/tasks/SE-2417): a flap could leave players on Dead
  region nodes when the window was older than the relay's hold. Fixed by PR 395; `WindowHoldAge`.
- F6, [SE-2444](https://tasks.cometworks.se/tasks/SE-2444): a Gateway crash soon after a window
  opened forgot it, and the takeover came a window late. Fixed by PR 335. Not reachable in unit
  mode (see "Changes for SE-2946").
- F7, [SE-2445](https://tasks.cometworks.se/tasks/SE-2445): a Dead node's voxel edits reached the
  World Authority. Fixed by PR 336; `IntegrationZombieVoxel.cfg`, switch `VoxelFence`. Left open
  in the code: the World Authority reads the node rows through a 1 s cache and keeps its last copy
  while the Registry is unreadable.
- F8, [SE-2446](https://tasks.cometworks.se/tasks/SE-2446): the storage service accepted a Dead
  node's writes. Fixed on PR 279; `IntegrationZombieStorage.cfg`, switch `StorageFence`. The grace
  while the Registry gives no verdict is S3a; `IntegrationStorageGrace.cfg` reaches it. Not covered
  by the fix or the model: a write admitted just before `DeclareDead`, a connection that never
  identifies, and an older Registry without the route.
- [SE-2478](https://tasks.cometworks.se/tasks/SE-2478): a join through a region relay as it
  reconnected was removed by the sessions snapshot. Fixed by PR 347;
  `IntegrationSnapshotJoin.cfg`, switch `SnapshotByConnection`.
- [SE-2503](https://tasks.cometworks.se/tasks/SE-2503): a region node that ran through a cut over
  90 s was declared Dead as stalled, after the return (`IntegrationReturnStall.cfg`) or under the
  StallShield (`IntegrationStallShield.cfg`). Fixed by PR
  [cluster#371](https://github.com/CometWorks/cluster/pull/371), switch `StallFromHeard`.
- [SE-2508](https://tasks.cometworks.se/tasks/SE-2508): the first region node to lapse in a cut was
  declared Dead before the window opened, because another node of its host was still heard. Fixed
  by PR [cluster#372](https://github.com/CometWorks/cluster/pull/372);
  `IntegrationSiblingLapse.cfg`, switch `SiblingWait`.
- [SE-2509](https://tasks.cometworks.se/tasks/SE-2509): a heartbeat that leaked through a cut made
  the return a stall. Fixed by PR [cluster#373](https://github.com/CometWorks/cluster/pull/373);
  `IntegrationLeak.cfg`, switch `FrameOnLiveness`. The model starts r running, so the world load
  before that ([SE-2511](https://tasks.cometworks.se/tasks/SE-2511)) is outside it.
- F9, [SE-2510](https://tasks.cometworks.se/tasks/SE-2510): a leaked heartbeat resumed the window,
  so each leak could add a lease and a window of play the main host lost. Fixed by PR 411. Not
  reachable in unit mode (see "Changes for SE-2946").
- Reproduced in partition mode, both handover defects: SE-2235 (a late import after the source
  thawed) and SE-2362 (a thaw at a generation the Registry had moved past).
- Reproduced: SE-2330 (the reaper ended a held relay's sessions, and a kept client was never
  attached again). Fixed by PR 288; the reaper is not modeled any more, the attachment is in
  `Reconnect`.
- Not modeled: the edges of the quiet period. Each side decides "within 30 s of the return" from
  its own events: the relay from its IPC loss and return, the Registry from the lease lapse and the
  first heartbeat after the return. With a 15 s lease the relay's interval is about 5 s shorter,
  so it continues whenever the Registry does. The ticks are too coarse for that; noted on SE-2364.
- Not a finding: with the link back exactly when the window runs out, the sweep and the first
  heartbeat race. Either r is Dead and fences within a second, or the heartbeat renews the lapsed
  lease and nothing is lost.
