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
  which has `main` at 4d84a7d merged. The multi-region code is not on `main`. The model was first
  written from d9593e9 of the same branch; "Changes since d9593e9" below lists what moved.
  `LateImportFence = FALSE` is `main` for the one part both have (the handover's failure path).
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
| The window's state | Not said | In the Registry's persisted state since SE-2367 (`RegistryState.LinkLoss`, `LinkLossDead`). Leases are not: nothing expires for one lease TTL after a Gateway start (`_expiryHoldUntil`), so a restart near the window's end delays the takeover by up to one TTL |
| A failed handover's frozen source | Thawed (§9) | Since SE-2362 released (closed) when the ownership row is no longer the source's at the handover's generation or the handover was committed (`SourceCleanup`) |

## Actors and state

| Model | Meaning | Document | Code |
| --- | --- | --- | --- |
| `link`, `cutAge` | The link between the hosts, and the ticks since it went down | §11 | the rig's netem cut |
| `reg.rState`, `reg.rEp`, `reg.lease` | r's node row, its epoch and the age of its lease | Partitioning §5 | `GatewayRegistry.Heartbeat`, `NodeRegistration.LeaseExpires` |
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

## Actions

| Action | Meaning | Document | Code |
| --- | --- | --- | --- |
| `Tick` | One tick on every timer; waits for every step that is due | | |
| `Cut`, `Heal` | The link goes down and comes back | §11 | |
| `Sweep` | A lapsed lease opens the window, continues the old one, or (window run out) makes r Dead and releases its partition | §11 | `GatewayRegistry.ExpireLeases`, `LeaseHeld`, `LinkLossHeld` |
| `Beat` | An accepted heartbeat: lease renewed, an open window closed, a copy the Registry does not have as r's closed | §11 | `GatewayRegistry.Heartbeat`, `LinkLossHeard`; the node's fenced-orphan purge |
| `Fence409` | The heartbeat of a Dead epoch is refused; r drops everything and exits | §11 | `Heartbeat` ("is dead"), `PartitionPersistence.FenceForRejection` |
| `ZombieCommand` | A Dead epoch's World Authority command is accepted after the return. Disabled by `AuthorityFence` | | the global frame check in `DirectGateway` (`source.State is not (Active or Closed)` refuses since SE-2366), `WaOutbox.Fence` |
| `Crash`, `Restart` | r's process dies; cluster-hostd starts it as a new epoch | | |
| `GwRestart` | The Gateway restarts: leases start fresh, the window is kept (`WindowDurable`) or forgotten | | `RegistryState.LinkLoss`, `_expiryHoldUntil` |
| `Save` | A save of the owner's copy reaches the main host | §11 | `MainCopyMissing`, `ReplicaQueue` |
| `Recover` | The takeover: m claims the released partition from the save copies | §11 | the recovery claim path |
| `PurgeM` | The fenced-orphan purge on m | | |
| `GwBegin` ... `GwReleased`, `GwGiveUp`, `GwFail` | The handover and its failure path | §9 | `DirectGateway.RunHandover`, `FencedHandover` |
| `OnImport` | The body reaches the target, possibly late; the grant is validated | §9 | `GatewayRegistry.ValidateGrant` |
| `Reconcile` | One reconciliation pass; waits while an unreachable side has a live or held lease. A source the Registry moved past is released, not thawed (`StaleSourceRelease`) | §9, §11 | `DirectGateway.DecideReconciliation`, `SourceCleanup` |
| `CapHeld` | The held-source cap declares the target Dead, unless the window holds it (`CapFromWindow`) | §9 | `DirectGateway.CapHeldSource`, `GatewayRegistry.LinkLossHolds`, `DeclareDead` |
| `LinkTimeout` | The relay IPC and the node links across the cut time out: relay hold, Gateway hold, crossing clients held. A loss within `Quiet` of a return continues the earlier hold (`OneHoldClock`) | §4.5, §11 | `control.rs` (`Inbound::Lost`, `hold_start`), `OnRegionRelayLost`, `LinkLossHold.Start`, `HoldForLinkLoss` |
| `RelayHoldEnd` | The relay's hold ends: its clients are force-reconnected | §4.5 | `control.rs` (`WorkerCmd::IpcLost`) |
| `GwHoldEnd` | The Gateway's hold of the relay's sessions ends | §4.5 | `DirectGateway.EndRegionHold` |
| `Reaper` | A session not connected for 45 s is removed; not one of a held relay (`ReaperSkipsHeld`) | | `DirectGateway.ReapDeadClientSession`, `DeadClientGrace` |
| `Reconnect` | The IPC is back: the relay's snapshot is reconciled, kept clients are attached again (`RegionReattach`) | §4.5 | `DirectGateway.OnSessionsSnapshot`, `OnRegionRelayReady`, `OnRegionLinkState` |
| `MainBack` | A main-relay client of r is attached again, or reconnected when r is Dead | §11 | `HoldForLinkLoss`, `OnLinkConnected` |
| `Rejoin` | A disconnected client joins again and is routed to the owner | | |

## Simplifications and assumptions

- One region node. "Another node of the host was heard in the last half TTL" and the one-TTL grace
  of the nodes that report later than the first are not modeled. A crash of the only region node
  therefore opens the window too, which the code does as well for a host with one node.
- A node's lease and its partition leases are one lease (`RegionPartitionGrace` is not modeled).
- m, the Gateway's host, the World Authority and the main relay do not fail, except for `GwRestart`,
  which resets the leases and the handover flow (and the window without `WindowDurable`). Sessions
  across a Gateway restart, the swap by quick reconnect (SE-2104) and the late-save hold after a
  restart belong to the cluster phases model (SE-2319).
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
| S4 | `NoZombieWrite` | Nothing a Dead epoch sends after the takeover is accepted |
| S5 | `NoCopyAfterThaw` | No importable copy on a target after its source thawed (SE-2235) |
| S6 | `KeptInsideHold` | A client held through a cut that ends inside every hold is not dropped at the return |
| S7 | `NoDeadInsideWindow` | Inside the window no node of the region host is declared Dead |
| S8 | `RollbackBound` | A takeover loses at most `SaveEvery + TTL + Hold` ticks |
| S9 | `CommitNeedsRegistry` | A target is live only at a generation the Registry committed |
| L1 | `WindowCloses` | Every window closes, by a return or by running out |
| L2 | `BalancingResumes` | The balancing pause ends |
| L3 | `SessionsSettle` | A held or disconnected client plays again |
| L4 | `ZombieFenced` | A Dead epoch that still runs is fenced |
| L5 | `Settles` | The partition ends up live on its owner, with every client there |
| L6 | `Unfreezes` | No source stays frozen |

Liveness assumes the link comes back (`Heal` is fair) and that cuts, crashes and Gateway restarts
stop.

### The rollback bound

Modeled: the save age at the cut, plus one lease TTL, plus the window. The window opens when the
lease lapses, not at the cut, so the TTL adds to the design's figure ("the save age at the cut plus
everything simulated on the region host during the window", §11). With the defaults that is about
60 s + 15 s + 180 s; with the rehearsal's 60 s lease, 60 s + 60 s + 180 s. For the players of the
region relay it is shorter: their relay disconnects them 10 s plus the hold after the cut.
A Gateway restart during the window adds up to one more lease and one more window (finding F4).

## Runs

Ticks: `TTL = 2`, `Detect = 1`, `Hold = 4`, `Quiet = 3`, `Reap = 2`, `SaveEvery = 2`. The order of
the real values is kept (10 s detection < 15 s lease < 30 s quiet < 45 s reaper < 180 s hold),
except that `Reap` and `Quiet` are below `Hold` by less than in production.
`Integration` is the integration branch as it is: `LateImportFence` on, the other switches off.
`Fixed` has every switch on. Run on sirius (Linux), 8 workers, 8 GB heap, 2026-12-05.

| Configuration | Bounds (cuts, transfers, crashes, Gateway restarts) | Expectation | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- |
| `Fixed.cfg` (ci) | 2, 1, 1, 0 | S1 to S9 hold | 49,794,618 / 8,256,975 | 25 s |
| `FixedLive.cfg` (ci) | 1, 1, 0, 0 | L1 to L6 hold | 171,693 / 32,994 | 4 s |
| `Integration.cfg` (ci) | 2, 1, 0, 0 | S1, S2, S5, S9 hold | 8,273,268 / 1,404,522 | 5 s |
| `MainLateImport.cfg` (ci) | 2, 1, 0, 0; `LateImportFence` off | violates S5 `NoCopyAfterThaw` | 562 / 294 | 1 s |
| `IntegrationFlapZombie.cfg` (ci) | 2, 0, 0, 0; `OneHoldClock` off | violates S3 `NoClientOnZombie` | 5,854 / 1,920 | 1 s |
| `IntegrationZombieCommand.cfg` (ci) | 2, 0, 0, 0; `AuthorityFence` off | violates S4 `NoZombieWrite` | 2,954 / 1,007 | 1 s |
| `IntegrationCapInWindow.cfg` (ci) | 2, 1, 0, 0; `CapFromWindow` off | violates S7 `NoDeadInsideWindow` | 21,199 / 6,718 | 1 s |
| `IntegrationRestartRollback.cfg` (ci) | 2, 0, 0, 1; `WindowDurable` off | violates S8 `RollbackBound` | 24,319 / 6,901 | 1 s |
| `IntegrationReaper.cfg` (ci) | 2, 0, 0, 0; `ReaperSkipsHeld` off | violates S6 `KeptInsideHold` | 858 / 346 | 1 s |
| `IntegrationStuckClient.cfg` (ci) | 1, 0, 0, 0; `RegionReattach` off | violates L3 `SessionsSettle` | 7,836 / 1,645 | 1 s |
| `FixedLarge.cfg` (manual) | 2, 1, 1, 1 | S1 to S9 hold | 111,764,060 / 17,373,616 | 61 s |
| `IntegrationLarge.cfg` (manual) | 2, 1, 1, 1 | S1, S2, S5, S9 hold | 358,254,722 / 59,890,226 | 177 s |
| `FixedLiveLarge.cfg` (manual) | 2, 1, 1, 0 | L1 to L6 hold | 49,794,618 / 8,256,975 | 1,327 s |

The CI set takes about 40 s on sirius.

## Findings

Each was checked against the code by reading it, not on a rig. The traces are attached to the
tickets.

- **F1, [SE-2364](https://tasks.cometworks.se/tasks/SE-2364): after a flapping link the Registry takes the region over while its relay
  still holds players on it.** `IntegrationFlapZombie.cfg`, 18 steps. A cut lapses the lease and
  opens the window; the link returns inside it; a second cut starts before the lease would lapse
  within the 30 s quiet. `LinkLossHeld` then continues the old window from its first `Opened`, so
  once the two cuts together reach `holdSeconds` the window has already run out when it reopens:
  the nodes are Dead at once and the main host recovers their partitions. The relay
  (`control.rs`), `OnRegionRelayLost` and the node-side hold each started a fresh `holdSeconds` at
  the second loss. Region players keep playing on the Dead nodes for up to the whole hold while
  the main host runs the recovered copies. Switch: `OneHoldClock` (the relay continues its earlier
  hold the way the Registry does). Needs a lease below the quiet period: the default 15 s, not the
  rehearsal's 60 s.
- **F2, [SE-2365](https://tasks.cometworks.se/tasks/SE-2365): the held-source cap declares a region node Dead inside the link-loss
  window.** `IntegrationCapInWindow.cfg`, 13 steps. A handover to a region node is cut after the
  target claimed its import; the source is held. `CapHeldSource` counts `holdSeconds` from then,
  the window counts `holdSeconds` from the lease's lapse, a lease later. `DeclareDead` is not
  subject to `LeaseHeld`, so the target node dies up to a lease TTL (minus the import timeout)
  before the window ends, with every partition it owns, although a return in that gap is logged
  as "nothing lost". Switch: `CapFromWindow` (the cap waits while the target's host is held).
- **F3, [SE-2366](https://tasks.cometworks.se/tasks/SE-2366): a region node declared Dead still gets World Authority commands accepted
  when the link returns.** `IntegrationZombieCommand.cfg`, 17 steps. The Gateway forwards a node's global
  frame when its origin matches the registered row at that endpoint and the Authority generation
  matches; neither it nor the Authority looks at the node's state or epoch. The node's `WaOutbox`
  applied each command locally during the cut and retries it until it is answered, so after a
  takeover the commands of a timeline that was rolled back reach the ledger before the 409 stops
  the node. Switch: `AuthorityFence`.
- **F4, [SE-2367](https://tasks.cometworks.se/tasks/SE-2367): a Gateway restart forgets the link-loss window.**
  `IntegrationRestartRollback.cfg`, 19 steps. `_linkLoss` is in memory. After a restart during a cut the
  leases start fresh, lapse again and open a new full window, so the takeover comes up to a lease
  and a window later than the bound says, and `DiedOfLinkLoss` forgets its epochs. Switch:
  `WindowDurable`.
- **Reproduced, SE-2235:** `MainLateImport.cfg`, 6 steps. The shortest trace needs a delayed body
  and no cut: the handover fails after the capture, the discard reaches a target that does not
  know the transfer, the source thaws, then the body arrives and is imported. A cut during a
  handover into the region gives the same end with the discard unanswered. `LateImportFence`
  (PR 263, on the integration branch) closes both.
- **Reproduced, SE-2330:** `IntegrationReaper.cfg` (the reaper removes the sessions of a held relay
  inside the hold, and the relay ends them at the return) and `IntegrationStuckClient.cfg` (a
  region-relay client of a main-host node is kept but never attached again). PR 288's fixes are
  the switches `ReaperSkipsHeld` and `RegionReattach`.
- **Not a finding:** with the link back exactly when the window runs out, the sweep and the first
  heartbeat race. Either the node is Dead and fences within a second, or the heartbeat renews the
  lapsed lease and nothing is lost. `LinkLossHeld` can set `Expired` and add the epoch to
  `_linkLossDead` from a read before the heartbeat wins; the log line then says the window ran out
  for a node that lives on.
- SE-2337, SE-2222 and SE-2310 are outside this model: a slow answer on a healthy link, the tee
  transfer, and the player lists of the relays.
