# OfflinePartitions model

`OfflinePartitions.tla` models the offline lifecycle of one partition: the owner freezes it and offers
it offline, the Registry keeps the offline row, demand (an approach, a join, a radio or laser
call-up) aims a directed load at a node, that node claims the row, settles the offline interval and
loads. It also models the accounting clock that the settlement reads: the World Authority's frame
counter, committed to the Registry and seen by the nodes through delayed query replies and heartbeat
answers.

Compensation itself (power, production, solar) is not modeled. The partition's content is the set of
World Authority updates ("ticks") it has been credited with, either by running through them or by a
settlement. That is enough to say "every offline tick is paid exactly once".

The model found two defects on `main` and reproduces
[SE-2211](https://tasks.cometworks.se/tasks/SE-2211); see [Findings](#findings). The first, F1, is
fixed ([SE-2338](https://tasks.cometworks.se/tasks/SE-2338)), and so is the second, F2
([SE-2339](https://tasks.cometworks.se/tasks/SE-2339)).

## Sources

- `Docs/OfflinePartitions.md` ("Lifecycle and ownership", "Radio / laser admission and presence"),
  `Docs/AccountingClock.md`
- `clustering-plan/Plan/Partitioning.md` §3.6, `Plan/OfflineCallUp.md` §3.1, §3.3, §3.6,
  `Plan/OfflineCompensation.md`
- `ClusterRegistry/OfflinePartitions.cs`: `TakeOffline`, `RequireOfferOwner`, `FlushOfflineCommit`, `RequestOfflineLoad`,
  `DirectedOfflineLoads`, `DropOfflineRow`, `SettleOfflineRows`, `HandleOfflineRoutes`;
  `ClusterRegistry/AdminLobby.cs`: `KeepLobbyAwake`, `LobbyPartition`
- `ClusterRegistry/GatewayRegistry.cs`: `ClaimRecoveries`, `Heartbeat`, `RegisterSave`,
  `ReleaseOwnership`, `ReleasePartition`, `ExpireLeases`, `RegisterNode`
- `Docs/Gateway/GlobalLoadBalancing.md`, “Offline home joins”, and
  `ClusterRegistry/JoinPlacement.cs` for the separate placement check below.
- `ClusterRegistry/AccountingClock.cs`: `GatewayRegistry.AccountingClock`
- `Shared/Cluster/PartitionPersistence.Offline.cs`: `BeginOffline`, `ProgressOffline`,
  `StartOfflinePost`, `FinishOffline`, `CloseOffline`, `AbortOffline`; `OfflineRefusal.cs`
- `Shared/Cluster/PartitionPersistence.cs`: `LoadRecovery`, `RegistryLoop`, `Update` (the lost
  ownership queue), `ReleaseFailedRecoveries`, `RecoveryLoading`, `VoxelBehindHoldsClaims`;
  `PartitionPersistence.StagedRecovery.cs`: `AdoptRecovered`, `CompleteRecovery`, `FailRecovery`;
  `ClusterControlServer.RecoveryStage.cs`: `ActivateRecoverySlice`, `ThawRecovery`;
  `SaveSequencePolicy.cs`
- `Shared/Cluster/Offline/AccountingClock.cs`: `ReadFresh`, `Receive`, `Read`, `Ready`, `Update`,
  `Proposal`; `OfflineCompensation.cs`: `CaptureFor`, `BeginWake`, `Apply`
- Concealment (the pinned accounting core): `AccountingApi.Capture`, `AccountingEngine.BeginWake`,
  for where the clock is read
- The SE-2211 and SE-2202 changes: [cluster PR 255](https://github.com/CometWorks/cluster/pull/255),
  still open on 2026-12-06

Where the documents and the code differ, the model follows the code (`main` at `4d84a7d`; written
against `12466a7`, see [Code changes followed](#code-changes-followed)):

| Document | Code |
| --- | --- |
| OfflinePartitions.md: "A crash before the new-generation save reloads the original Final and recomputes; a catalogued ordinary Final contains the compensated state and no profile to credit again" | True, and the model checks it (S3). But that paid Final is registered while the offline row can still exist, and nothing ties the row to it: see finding F2 |
| OfflineCallUp §3.6: two call-ups race in the Gateway, "the first request sets the target" | `RequestOfflineLoad` keeps the first target only while its request is fresh (60 s) and the node can still take loads. An approach or join request never displaces a fresh call-up reservation, but re-aims any other request |
| AccountingClock.md: "Wrong world/epoch, backwards work, future generation and missing history refuse settlement before any group mutates" | The refusal is an exception out of `AccountingClock.Receive`. In a freeze it leaves the partition online (`BeginOffline`'s catch). In a wake it fails the recovery: the claim is released with `failed=true` and backs off (`FailRecovery`). In the heartbeat it fails that beat. SE-2211 names only the freeze |
| OfflinePartitions.md: the wake frame "is the one taken at the start" of the wake | So the frames between that sample and the commit on the game thread are forfeited. The model has the same gap and does not count it as a skipped tick |
| Partitioning §3.6: the offline row is the Registry's record of the state | `row.Save` is written once, in `TakeOffline`. Since SE-2339 any other save the owner registers while the row stands ends it (`RegisterSave`) |
| OfflinePartitions.md lists the admission refusals (a player near, a route, remote use) | The Gateway also refuses the dedicated lobby partition (`Docs/Gateway/Lobby.md`). Since SE-2413 the heartbeat answer names it and the node's `OfflineBlocker` leaves it alone; before, the node froze it, registered a Final and thawed on the 409 every `offline.retrySeconds` (300 s) while nobody was near |

## Code changes followed

The model was written against `main` at `12466a7` and read again at `4d84a7d` (2026-12-06). What
changed in the code it covers:

| Change | In the model |
| --- | --- |
| SE-2311 ([PR 298](https://github.com/CometWorks/cluster/pull/298)): a claim still loading is reported at zero members, so the offline row ends only once the load completed; no periodic save and no handover capture meanwhile | `RegHeartbeat` already needed a loaded copy. Before the change a staged load's first slices ended the row; the model never had that. F2's window now follows every load, staged ones too |
| SE-2345 ([PR 293](https://github.com/CometWorks/cluster/pull/293)): a save id is never reused for other content | As `nextSave` always was |
| SE-2326 ([PR 302](https://github.com/CometWorks/cluster/pull/302)): no recovery claim from a node whose voxel replica is behind, for up to 120 s | `Claim` may happen at any later time. Finding F4 |
| Lobby partition ([PR 289](https://github.com/CometWorks/cluster/pull/289)): the Gateway refuses to take it offline and requests its load when it finds it offline | A refusal of `RegHandleOffer`, a `Demand`. Finding F5 |
| SE-2104 ([PR 324](https://github.com/CometWorks/cluster/pull/324)): Gateway swap | Lost answers; the Registry is checkpointed first |
| SE-2263, SE-2388, SE-2155, SE-2330, SE-2407 | Handover, balancing, the standby World Authority, node control requests and the audit: outside this model |
| SE-2338 (F1, 2026-12-09): the offer route checks the offering node's ownership first and refuses a node that is not the owner at the offer's generation with `OfflineOwnerLostException`; the node closes its frozen copy on that refusal | `RegHandleOffer` marks such a refusal `lost`, `OfferReturns` closes on it. The `RefusalCloses` switch and `MainRefusedRetry.cfg` are gone; `Main.cfg` checks S1 and S2 |
| SE-2339 (F2, 2026-12-09): a save the owner registers while an offline row stands drops the row ("saved by") | `NodeSave` ends the row (its Recovering mark stays until `RegHeartbeat`). The `SaveEndsOffline` switch, `MainSaveBeforeReport.cfg` and `MainSkippedTick.cfg` are gone; `Main.cfg` checks S4 and S5 |
| SE-2412 (F4, 2026-12-09): the voxel hold skips only generic claims; a held node asks with `DirectedOnly` | Nothing: `Claim` had no hold. Comment and finding F4 updated |
| SE-2413 (F5, 2026-12-09): the heartbeat answer names the lobby partition and the node does not offer it | Nothing: a refusal stays possible for any reason. Finding F5 updated |

Up to `4d84a7d`, `Offline.cs` on the node, `TakeOffline`, `RegisterSave` and the accounting clock did
not change, so F1, F2 and SE-2211 stood as they were. The rows dated 2026-12-09 are the fixes of the findings.

## Actors and state

| Model | Meaning | Document | Code |
| --- | --- | --- | --- |
| `reg.owner`, `reg.gen`, `reg.recovering` | The partition's ownership row. `"no node"` when unowned | Partitioning §3.6 | `PartitionOwnership` |
| `reg.row` | The offline row: the Final it went offline with and the node that offered it | Partitioning §3.6 | `OfflinePartition.Save`, `OfflineBy` |
| `reg.newest` | The newest catalogued save: generation, content, and the freeze frame of its unpaid profile, if it has one | OfflinePartitions.md "Lifecycle" | `SaveRegistration`, `NewestCatalogued`, `ResolveCover`; the profile section of an MPS v2 Final |
| `reg.clock` | The durable accounting clock: frame and authority generation | AccountingClock.md | `GatewayState.AccountingClock` |
| `req` | The directed load request: target node, call-up reservation, still fresh | OfflineCallUp §3.1, §3.6 | `OfflinePartition.LoadRequestedNode`, `LoadRequestedAt`, `LoadReason` |
| `regUp[n]`, `inc[n]` | The Registry takes the node's incarnation as active; the node epoch | Orchestration §4.1 | `NodeRegistration` |
| `alive[n]` | Node process | | node process |
| `copy[n]` | The node's copy: generation, content, and live, blocked (the game thread waits for the clock), or frozen | OfflinePartitions.md "Lifecycle" | `m_partitions`, `m_owned`, `ClusterRuntime.MarkFrozen` |
| `off[n]` | The offline transition: Asking, Fresh (PR 255 only), Saving, Posting, and its Final | | `m_offlining`, `OfflinePhase` |
| `offer[n]` | The offline offer on the wire and its answer on the way back; `lost` when a refusal says the node is not the owner | | `POST /registry/partitions/offline`, `OfflineAnswer`, `OfflineOwnerLostException` |
| `wake[n]` | The recovery claim: generation, the save it loads, the wake frame | OfflinePartitions.md "Lifecycle" | `RecoveryClaim`, `m_recoveries`, `RecoveryClaim.OfflineWake` |
| `ask[n]` | The fresh clock query and its reply | AccountingClock.md | `AccountingClock.ReadFresh`, the `offline-accounting-clock` global query |
| `hb[n]` | A heartbeat answer on its way back: clock sample and authority generation | AccountingClock.md | `ClusterRuntime.RegistrationHeartbeat` |
| `committed[n]`, `authGen[n]` | The node's accepted sample and the authority generation it knows | AccountingClock.md | `AccountingClock.committed`, `ClusterRuntime.AuthorityGeneration` |
| `wa` | The World Authority: frame, generation, and which tick each frame was | AccountingClock.md | `AccountingClock.frame`, `WorldAuthority.Generation` |
| `now` | Ticks so far. A tick is one completed World Authority update | | |
| `owed`, `doubleEver`, `lateRefusedEver` | History variables for S3, S4 and S8 | | |

## Actions

| Action | Meaning | Code |
| --- | --- | --- |
| `WaTick` | A World Authority update. Every running copy lives through it | `AccountingClock.CompletedNativeUpdate` |
| `WaCommit` | The World Authority's heartbeat commits its frame | `Proposal`, `GatewayRegistry.AccountingClock` |
| `WaAnswer` | The clock query: sample, commit, answer | the query handler in `AccountingClock.Install`, `Commit` |
| `WaRestart` | A new World Authority process seeds from the durable clock; a new generation | `AccountingClock.Update`, `RegisterNode` |
| `HbSend`, `HbArrive` | The Registry answers a heartbeat with its clock; the node receives it, however late | `DirectGateway` heartbeat route, `AccountingClock.Receive` |
| `BeginOffline` | The sweep picks the partition and asks for a fresh clock sample | `SweepOffline`, `BeginOffline`, `AccountingApi.Capture` |
| `AskReturns` | The reply arrives: freeze and queue the Final, or refuse; in a wake, take the wake frame or fail the recovery | `ReadFresh`, `Receive`, `BeginOffline`, `AccountingEngine.BeginWake`, `FailRecovery` |
| `FreezeNow` | PR 255 only: the freeze, some frames after the sample | `EnsureFresh`, `ReadFresh` |
| `AskTimeout` | The query or its reply is lost | the 10 s timeout of `GlobalStateChannel.SendCommand` |
| `SaveCatalogued` | The Final is registered, then the offer is posted. A refused registration aborts | `ProgressOffline`, `RegisterSave`, `StartOfflinePost` |
| `RegHandleOffer` | The Registry answers the offer: the same row again, a new row, or a refusal. A refusal to a node that is not the owner at the offer's generation says so (SE-2338) | `HandleOfflineRoutes` (its refusals, the lobby partition among them), `RequireOfferOwner`, `TakeOffline` |
| `OfferReturns` | Accepted, or refused with the owner lost: close the entities. Refused otherwise: thaw | `FinishOffline`, `CloseOffline` (`OfflineRefusal.Closes`), `AbortOffline` |
| `OfferLost` | No verdict: ask again with the members frozen | `ProgressOffline`, `OfflineAnswer.Unavailable` |
| `Demand` | Demand aims a directed load at a node | `RequestOfflineLoad`, `WakeOfflinePartitions`, `RemotePullService`, `KeepLobbyAwake` |
| `ReqExpires` | The request is not re-asserted for 60 s | `OfflineLoadRequestTtl` |
| `Claim` | The recovery claim: a directed one for an offline row, any node for an unowned partition without a row | `RegistryLoop` (not while `VoxelBehindHoldsClaims`), `ClaimRecoveries`, `DirectedOfflineLoads` |
| `WakeBegin` | Read the save; with a profile, wait for a ready clock and ask for the wake frame | `LoadRecovery`, `OfflineLoadReady`, `BeginWake` |
| `VoxelFence` | Hold the claim until the nearby voxel replicas have applied a fresh tail or the deadline expires. `ImportFenced` checks both regular recovery and directed wake. | `LoadRecovery`, `RecoveryClaim.VoxelWait`, `VoxelJournalService.BeginRecoveryFence`, `RecoveryFence.Ready` |
| `WakeCommit` | Settle the profile from its freeze frame to the wake frame and create the entities. For a staged load this is the last slice, which also thaws what the earlier slices Added frozen (SE-2432) | `LoadRecovery`, `OfflineCompensation.Apply`, `ActivateRecoverySlice` (`ThawRecovery`, `LandingGearRelock`), `AdoptRecovered`, `CompleteRecovery` |
| `NodeSave` | A save of the live copy is registered, without a profile, under an id of its own; it ends a claimed offline row (SE-2339) | `AdoptRecovered` (the Final right after a load), the periodic capture (none while `RecoveryLoading`), `RegisterSave`, `SaveSequencePolicy` |
| `RegHeartbeat` | The owner reports the loaded partition with members: the row ends. A claim still loading is reported at zero members | `RegistryLoop` (`Ownerships`), `Heartbeat`, `DropOfflineRow("loaded on ...")` |
| `RegSettle` | A row claimed 5 minutes ago and never reported is dropped | `SettleOfflineRows` |
| `NodePurge` | The heartbeat answer does not list the partition: close the copy, forget the claim | `RegistryLoop`, the `m_lostOwnership` queue in `Update` |
| `ReleaseFailed` | The node gives back a claim whose load failed | `ReleaseFailedRecoveries`, `ReleasePartition` |
| `NodeCrash`, `RegNodeLost`, `NodeRestart` | Process crash, the Registry releasing what the dead node owned, a new incarnation | `ExpireLeases`, `ReleaseOwnership`, `RegisterNode` |
| `GatewayCrash` | The Gateway restarts; the load request was not flushed | `Persist` in `RequestOfflineLoad` |

## Join placement

`JoinPlacement.tla` checks three concurrent requests after host and heavy-node filtering.
It models three eligible nodes. The registry replay checks member and node ID tie breakers
when charge and partition count are equal.

| State or action | Registry behavior | Code |
| --- | --- | --- |
| `Join`, `request`, `remaining` | Choose a destination or refresh the existing request | `RequestOfflineLoad`, `FreeOfflineTarget` |
| `NoteJoin`, `Poll`, `waiting` | Either of two clients can renew its entry for row 1, even during a claim. Rows 2 and 3 have anonymous demand. | `NoteJoin`, `PendingHomeRecovery`, `ResolveClientRoute` |
| `Tick` | Two ticks expire a request or client entry. Their last refresh times can differ. | `OfflineLoadRequestTtl`, `JoinCosts`, `SettleOfflineRows` |
| `Claim`, `Fail`, `owner` | A claim keeps the request. Failure clears the owner. Only a fresh request still counts. | `ClaimRecoveries`, `ReleasePartition` |
| `Heartbeat`, `online` | The first member heartbeat drops the offline row and its stored estimate | `Heartbeat`, `DropOfflineRow` |
| `Report`, `reported` | The first measured cost replaces the member estimate. Client a appears in the first row's report and may also be waiting. | `JoinReports`, `JoinCosts`, `JoinWork` |
| `Charge`, `Count` | Add the owner and pending loops separately | `FreeOfflineTarget` |

`ChargedOnce` compares those two sums to one destination and an independently tabulated
price per row. In units of 1,000 sim-us/s, row 1 starts at 30, falls to 3, 10 or 20 after
the heartbeat depending on waiting clients, then costs 12 or 20 after the report.
Row 2 starts cold at 19 and measures 42. Row 3 goes from 60 to 4 to 2.
The model stops at the first report and leaves retry backoff and quarantine to the registry.

CI checks both configurations for [SE-2774](https://tasks.cometworks.se/tasks/SE-2774).
`JoinPlacement.cfg` keeps the registry's owner guard. `JoinDoubleCharge.cfg` sets
`OmitOwnerGuard = TRUE` to simulate removing `owner.Node == null` from the pending loop in
`FreeOfflineTarget`. After `Join` then `Claim`, both loops charge row 1 to the same node,
totaling 60 instead of 30. CI requires this second run to violate `ChargedOnce`.

On Linux with one TLC worker on December 14, 2026, the guarded run explored 8,126 distinct
states. The negative control found the violation after 7 distinct states.

## Simplifications and assumptions

The lifecycle model makes these assumptions.

- One partition. Merges, splits and the geometry of the admission check are left out: the Registry
  may refuse any offer (`RegHandleOffer`'s third branch), which stands for a player near, remote
  use, a pinned migration or the lobby partition.
- A node whose lease lapsed has stopped (Models 2). The only stale copy in this model is the one a
  refused offer leaves behind.
- Registry writes are durable when made, except the load request. The recovery claim and the row
  drop are in fact written with the coalesced flush (60 s). What a killed Gateway does to them
  belongs to Models 5.
- The newest catalogued save is what a claim loads. Recovery covers of several saves and fallbacks
  to older ones (Models 3) are left out.
- The World Authority is always up; a restart is one step. A restart gives a new authority
  generation. A swap between two World Authority nodes is not modeled.
- A heartbeat answer is modeled only when it would tell the node something new, and one is in
  flight per node. It can still arrive after a newer query reply.
- The blocking clock read stops the whole node, so a copy does not run between the sample and the
  freeze (`"blocked"`). With `FreshWindow` it does.
- The stale-ownership purge acts on the Registry's current state, not on a delayed heartbeat answer.
- Drain offers (cluster stop, node rotation) and their fallback to the last heartbeat's clock
  (SE-1091) are left out. That fallback stamps a freeze frame up to one heartbeat old, which is the
  same over-credit as `FreshWindow` and is accepted in the code's comment.
- The compensation cap, skipped profiles (content mismatch) and admin sun steps are left out.
- The frames between the wake sample and the wake's commit are forfeited, as in the code.
- A load is one step. A staged load (SE-1892) adopts its entities over several frames, takes no
  periodic save and reports zero members until it completes (SE-2311), so nothing in this model
  sees it half done. The Gateway holding handovers of a partition whose row still stands (SE-2311)
  belongs to the handover model.
- A node whose voxel replica is behind asks for no generic recovery claim for up to 120 s
  (SE-2326). The model lets `Claim` happen at any later time, which covers it. Since SE-2412 such a
  node still asks for its directed offline loads (finding F4).
- The Final's registration is one step. A registration whose answer is lost, or that passes the
  120 s the transition waits for it, leaves the Final catalogued and the partition thawed: the same
  state as a refused offer. A save id is never used for other content (SE-2345), as `nextSave` here.
- A Gateway swap (SE-2104) checkpoints the Registry before the old process exits, so it loses no
  row, claim or load request. To this model it is lost answers (`OfferLost`, `AskTimeout`).
- A failed load gives the claim back and backs off; after `MaxFailedLoads` of them the partition is
  held back for good, which stands for the quarantine of SE-1161 and keeps the generation bounded.

## Switches

| Constant | `FALSE` | `TRUE` |
| --- | --- | --- |
| `LateReplyIgnored` | `main`: a sample below the committed frame throws | [PR 255](https://github.com/CometWorks/cluster/pull/255) (SE-2211): a late sample of this or an older generation is ignored |
| `FreshWindow` | `main`: the game thread waits for the sample, then freezes | PR 255 (SE-2202): the sample is fetched ahead and the copy keeps running until the freeze |

## Properties

| | Property | Promise |
| --- | --- | --- |
| S1 | `OneSimulating` | The partition runs on at most one node |
| S2 | `LiveIsOwned` | A node that runs the partition is its owner in the Registry: a refused or abandoned freeze leaves it live and owned |
| S3 | `NoDoubleCredit` | No tick is credited twice: a settled interval never overlaps time the copy lived through, and no interval is settled twice, also across crashes |
| S4 | `NoSkippedTick` | Once the partition is back and reported, its content holds every tick that passed while it was offline (those a World Authority restart lost aside) |
| S5 | `OfflineStateIsFinal` | The state of an offline partition is the Final of its row |
| S6 | `WakeNotBeforeFreeze` | A settled interval never runs backward |
| S7 | `ClockIsDurable` | A node's sample is durable, and durable frames exist on the World Authority |
| S8 | `NoLateRefusal` | A late clock reply refuses no freeze and fails no wake |
| S9 | `ClockGrows` | The durable clock never goes back |
| L1 | `FreezeEnds` | An offline transition ends: offline, or back online on its owner |
| L2 | `Unfreezes` | Frozen members do not stay frozen |
| L3 | `WakeEnds` | A claim ends: loaded, or given back |
| L4 | `ClaimSettles` | A claimed offline row ends: loaded and reported, settled as ordinary, or unowned again |

Liveness is checked under `FairSpec`: handlers, heartbeats and the nodes' own steps are fair;
failures, demand, the choice to go offline, saves and the passing of time are not.

## Runs

The lifecycle runs have 2 nodes, 1 offline transition, 1 load request and at most 1 failed load. On sdx3
(Linux, 2 workers, 6 GB heap), 2026-12-09, against `main` at `75757008` with the SE-2338 and
SE-2339 fixes:

| Configuration | Bounds and switches | Expectation | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- |
| `Main.cfg` | `main`; 2 ticks, 1 save, 1 node crash, 1 lost answer | S1 to S7 and S9 hold | 35,408,651, 8,518,623 | 154 s |
| `Fixed.cfg` | the fixes; same bounds | S1 to S9 hold | 30,310,188, 7,198,412 | 156 s |
| `FixedLive.cfg` | the fixes; 1 tick, no save, 1 node crash, 1 lost answer; no symmetry | L1 to L4 hold | 2,174,178, 583,308 | 460 s |
| `FixedWaRestart.cfg` | the fixes; 1 tick, 1 World Authority restart, no crash, nothing lost | S1 to S9 hold | 1,834,782, 433,864 | 14 s |
| `MainLateClockReply.cfg` | `main`; 1 tick | S8 violated (SE-2211) | 283, 160 | 2 s |
| `BranchFreshWindow.cfg` | `LateReplyIgnored`, `FreshWindow`; 2 ticks | S3 violated (F3) | 17,391, 7,310 | 2 s |
| `FixedGatewayRestart.cfg` (manual) | the fixes; `Fixed.cfg` plus 1 Gateway restart | S1 to S9 hold | 75,435,466, 16,286,520 | 426 s |

A run that ends at a violation stops at a different count each time. The CI set took about 2.5
minutes on sirius with 8 workers (2026-12-06). With the SE-2338 fix alone (sdx1, the same day) the
bounds of the removed `MainRefusedRetry.cfg` (1 lost answer) pass, S1 and S2 checked: 102,616
generated, 30,804 distinct. With the SE-2339 fix the bounds of the removed `MainSaveBeforeReport.cfg`
and `MainSkippedTick.cfg` (1 tick, 1 save, 1 node crash) pass, S5 and S4 checked: 722,444
generated, 202,545 distinct each. Not run: a second offline cycle (two transitions, three ticks) and a
World Authority restart together with crashes or lost answers. A first try at the second, at 2
ticks with one lost answer, passed 230 million distinct states without ending and was stopped.
Liveness on `main` was not run either.

## Findings

### F1. A refused retry of a committed offer thaws a second live copy ([SE-2338](https://tasks.cometworks.se/tasks/SE-2338))

`MainRefusedRetry.cfg`, 17 steps. Node A's offer is committed by the Registry, but A gets no verdict
and asks again with the members frozen. Before the retry arrives, demand loads the partition on node
B, B reports it and the row is dropped. The retry no longer finds its row, `TakeOffline` refuses it
because A is not the owner, and A takes the 409 as an ordinary refusal: `AbortOffline` thaws. A and
B both run the partition (S1, S2).

The code allows it. `ProgressOffline` keeps the members frozen on `Unavailable` for exactly this
reason ("thawing here could leave a committed offline row beside a live copy"), but treats every 409
alike. A's copy lives until its next heartbeat answer, which no longer lists the partition
(`RegistryLoop`, about a second), and it cannot register a save. A heartbeat that gets through
before the retry closes the frozen copy first, so it takes a node cut off from the Gateway for the
length of B's load. Checked by reading, not on a rig.

Fixed (SE-2338): the offer route asks `RequireOfferOwner` before any other refusal, and a node that
is not the owner at the offer's generation gets a 409 naming `OfflineOwnerLostException`, also from
`TakeOffline` when another row stands. `ProgressOffline` then closes the frozen members
(`CloseOffline`) instead of thawing them; every other refusal still thaws, since the node is still the
owner then. The decision is made when the Registry handles the offer, which is what the model's
`lost` flag records. S1 and S2 hold on `main` now; the configuration that showed the violation
(`MainRefusedRetry.cfg`, 17 steps) is gone, and its bounds pass with the fix.

### F2. The offline row outlives the paid Final of a wake ([SE-2339](https://tasks.cometworks.se/tasks/SE-2339))

`MainSaveBeforeReport.cfg`, 15 steps; `MainSkippedTick.cfg`, 21 steps. A wake settles the profile,
and `AdoptRecovered` queues a Final of the loaded state at once, without a profile. `RegisterSave`
catalogs it while the offline row still exists; the row ends only with the claimant's first
heartbeat that reports members. If the claimant dies in between, the partition is offline by its
row, its newest save is the paid Final (S5), and the next directed load, whenever demand comes,
finds no profile: the time since the crash is not compensated (S4). Nothing is credited twice.

The code allows it: nothing orders the save registration and the heartbeat, and `row.Save` is
written only in `TakeOffline`. The window is about a second after a load. Checked by reading.

Fixed (SE-2339): `RegisterSave` drops the row when its owner registers any other save of the
partition ("saved by"). Ownership is checked first, so that is the claimant at its claim's
generation, and the first such save is the paid Final `AdoptRecovered` queued. A claimant that dies
after it leaves an ordinary unowned partition that generic recovery loads at once. The row's
Recovering mark is not touched; the heartbeat still ends it. S4 and S5 hold on `main` now; the
configurations that showed the violations are gone, and their bounds pass with the fix.

### F3. With the sample fetched ahead, the freeze frame is older than the freeze (PR 255, not on `main`)

`BranchFreshWindow.cfg`. [PR 255](https://github.com/CometWorks/cluster/pull/255) (SE-2202) asks
for the sample on a worker and lets `ReadFresh` answer from one that arrived in the last 2 s. The
partition keeps running between the sample and the freeze, and the profile is stamped with the
sample's frame. The wake then settles from that frame: the frames the partition ran after the
sample are paid a second time (S3). On `main` the game thread waits for the sample, nothing on the
node runs meanwhile, and S3 holds.

The over-credit is at most the 2 s window plus the round trip per offline transition, the same kind
the drain's fallback to the last heartbeat's clock already accepts (SE-1091). It is listed here
because SE-2202 says a cached sample "would change the accounting semantics" and the pull request
does not mention the window. Reported as a comment on SE-2202; no ticket.

### F4. A directed load waits out the voxel hold of its target ([SE-2412](https://tasks.cometworks.se/tasks/SE-2412), code reading)

Not a TLC result: the model has no time. Since SE-2326 a node whose voxel replica is behind (more
than 64 journal entries, a storage not drained, an asteroid not loaded yet) skips its whole claim
request for up to `voxel.behindClaimHoldSeconds` (120 s), "so a caught-up node takes them". That
holds for a generic recovery. An offline row is handed only to the node its request names
(`DirectedOfflineLoads`), the Registry does not know the node is behind (`CanTakeOfflineLoad`
asks for `Serving`), and an approach names the player's own node. So the partition a player flies
toward, joins into or calls up can stay offline for up to two minutes while every other node is
free to load it. In the model this is `Claim` taking long; L3 and L4 do not bound it.

Fixed (SE-2412): the held node still posts its claim request, with `DirectedOnly`, and
`ClaimRecoveries` answers with its directed offline loads alone; generic recoveries still wait for
a node that has caught up. The model's `Claim` is unchanged: it never had the hold.

### F5. The idle lobby partition is frozen and saved every 5 minutes for nothing ([SE-2413](https://tasks.cometworks.se/tasks/SE-2413), code reading)

Not a TLC result either. The Gateway refuses the lobby partition's offline offer, but the offer is
the last step: by then the node has read a fresh clock on the game thread, frozen the members and
registered a Final with an unpaid profile. `OfflineBlocker` on the node has no lobby rule, so with
no player within `offline.quietMeters` it tries again every `offline.retrySeconds` (300 s). Each
round is `BeginOffline`, `SaveCatalogued`, a refused `RegHandleOffer` and a thaw in this model:
safe (S1 to S9 hold through refusals), but the station is frozen for the length of a save and its
newest save carries a profile until the next periodic one.

Fixed (SE-2413): every heartbeat answer carries `LobbyPartition` (`GatewayRegistry.LobbyPartition`),
the node keeps it (`ClusterRuntime.LobbyPartition`) and `OfflineBlocker` returns "lobby" for it, so
the sweep never begins a transition there. The Gateway's refusal stays for a node that has not heard
yet. In the model this only removes refusal rounds that were already safe; nothing changes.

### SE-2211 reproduced

`MainLateClockReply.cfg`, 8 steps: the query reply is sampled at frame 0, the World Authority
commits frame 1, a heartbeat answer brings frame 1 to the node, then the reply arrives and
`Receive` throws. The freeze is refused: nothing is frozen yet (the capture runs before the freeze
loop), no Final is queued, the Registry still records the node as owner, and the partition runs on
(S2 holds in this state). `LateReplyIgnored` (PR 255) makes S8 hold.

The model shows two more effects of the same exception on `main`, both covered by the same fix:

- In a wake (`AccountingEngine.BeginWake` reads the clock on the game thread) the exception fails
  the recovery: `FailRecovery`, the claim is released with `failed=true`, and the directed load
  backs off. S8 counts it.
- In the other order (reply first, older heartbeat answer second) the exception is thrown in
  `RegistrationHeartbeat`, which skips the rest of that beat (the node state and global freeze
  handling). The model drops the sample there and does not count it.

### What holds

On `main` as it is: no double credit (S3), also across node crashes at every stage of the freeze
and the wake and across a lost offer answer; no backward interval (S6); the node's clock is always
a durable one (S7, S9), also across a World Authority restart; since SE-2338 one simulating copy
(S1) that its node owns (S2), and since SE-2339 no skipped tick (S4) and an offline state that is
its row's Final (S5). With the remaining fixes switched on, all nine safety properties and
the four liveness properties hold.

An offline row is loaded on at most one node: the claim is atomic in the Registry, and two
call-ups or a call-up racing an approach end with one claimant. The only second live copy the model
found was F1's, fixed now.

## Handed to other models

- Models 5 (Gateway restart): the recovery claim and the row drop are written with the coalesced
  flush. A Gateway killed within that window comes back with the partition offline and unowned
  while a node runs it. This model takes them as durable.
- Models 2 (leases): a node whose lease lapsed during the offer retry is taken as stopped.
- Models 4 (World Authority): a World Authority swap. The successor seeds its frame from the clock
  its first heartbeat answer brought; a frame below the Registry's is refused with a 500 on its
  heartbeat until its own counter passes it. Whether the predecessor can still commit after that
  first answer is a question for the swap's model.

## Offline rate broadcasts

[SE-2802](https://tasks.cometworks.se/tasks/SE-2802) covers the cache snapshots that
share the World Authority's ordered link with other global state. The model
counts complete, live-sized broadcasts waiting in LiteNetLib. Up to 256 trailing
packets, traffic from other subsystems and targeted resyncs are outside the count.

| Model | Code in `Shared/Cluster` |
| --- | --- |
| `Change`, `revision`, `dirty` | `Offline/OfflineRateCache.Receive` merges contributions and `ClearOnAuthority` advances the epoch. Each sets the dirty flag shown as `cluster.rateBroadcastPending` on the authority's `/cluster/offline` endpoint. The revision represents cache contents, separate from the channel sequence. |
| `Start`, `building` | `OfflineRateCache.Update` schedules `Report`. On the authority, `Report` takes the publisher lock, checks `DirectTransportNodeLinkPatch.GlobalOrderedDepth` and consumes the dirty flag before capture. The model takes the earliest possible capture so changes during serialization must survive. |
| `Send`, `queue`, `Retry` | `GlobalStateChannel.Publish` enqueues one full record via `SendGlobal`. Failure before enqueue marks the cache dirty again. |
| `Drain`, `replica` | The ordered link drains and `OfflineRateCache.Restore` replaces the replica. The model collapses delivery into one step and assumes a stable authority generation. |

S1. `Bounded` permits one whole cache broadcast in the queue. `RateBurst.cfg`
reproduces the old behavior with two contributions before a drain.
S2. `PendingVisible` requires the dirty flag while the latest change has yet to
reach the publisher, the queue or the replica.
L1. `Converges` requires replicas to catch up once changes stop, assuming the
queue makes progress, ticks continue and sends eventually succeed.

### The relay queue after a resync

`RateFanout` checks a GPS snapshot followed by an offline-rate snapshot on
one local replica. A reconnect requests both through `GlobalStateChannel.LinkChanged`.
The two frames may overlap even when the authority paces its periodic rate
broadcasts. A complete drain between frames and no drain cover the extremes
for this pair. Other frames and arbitrary payload sizes are outside this model.
`RatePlain.cfg` violates `Fits`. `RatePacked.cfg`, `RateTrimmed.cfg` and
`RateBoth.cfg` pass.

| Model | Code |
| --- | --- |
| `OmitObserved`, `Rates` | Concealment's `AccountingEngine.Capture` stores sampled ports in the grid profile. Its `OfflineRateCache.Merge` ignores old port entries from saves and peers. |
| `PackLocal`, `Frames` | `DirectGateway.GlobalPayload` uses `GlobalWire.Pack` for readers advertising `global-brotli`. |
| `Send`, `Drain`, `Fits` | `GatewayRs/lnl/src/peer.rs` counts queued and unacknowledged packets plus all fragments of the new frame. Exceeding `TRANSPORT_PACKETS` resets the connection. |

The counts come from reconstructed envelopes for a December 15, 2026 replica
sample at MTU 1,024. Each fragment carries 1,014 bytes. The plain pair takes
4,682 + 7,888 packets. Either removing the redundant entries or compressing
the envelopes brings this sample under 8,192. With both, it takes 216 + 51.
The ratios depend on content. A legacy reader still gets the plain envelopes.
