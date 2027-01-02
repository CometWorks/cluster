# CharacterUnits model

`CharacterUnits.tla` models a player's character as a unit of its own
([SE-2940](https://tasks.cometworks.se/tasks/SE-2940)). The body lives on one node, the node of
the unit it sits in or stands on (its carrier) or, alone, the node it is on. Nodes report the bodies they hold, the
Registry keeps a row per client, and the Gateway routes the client's session by that row. A carrier's flip takes the
body to the flip's target, and the Gateway moves the session after it
([SE-2861](https://tasks.cometworks.se/tasks/SE-2861)).

One client and one carrier. The carrier's own protocol (grant, T, end marker, probe, recovery) is GhostFlip's
([GhostFlip](../GhostFlip/README.md)); here it is reduced to its outcomes: stopped at T, started on the target or
resumed on the source, withdrawn, unloaded and loaded, and reassigned after a node loss. A body alone has no unit
save to live in: the Registry keeps a save of it (`CharacterSaves`), and a join loads that save when the body's node
is lost.

The question the model answers: can a client ever get a fresh body from a node while its body is somewhere else (a
fork: `NoFork`)? And does the session, and the Registry's row, end up where the body is (`SessionFollowsBody`,
`RowFollowsBody`)?

## Actors and state

| Variable | Meaning |
| --- | --- |
| `alive` | node processes that are up |
| `carrier` | the carrier unit: owner (a node or `Offline`), grant target, stopped past T |
| `body` | where the body is: a node, `Transit` (in the carrier's final state, between T and the start), `Saved` (in an offline carrier's save), `Kept` (only in the Registry's save of the body alone, its node lost) or `Gone` (dead) |
| `mode` | `CharacterUnits.Bodies` and `AtStop` count only a `MyCockpit.Pilot` as seated. At stop the source releases remote controls before the grids become ghosts, both those on the leaving grids and one the leaving player uses on a grid that stays (`ReleaseRemote`, also at a hop). The operator stays on the unit carrying the body. The body can be seated or standing on the carrier (rides its flips), or alone (stays on its node; `Hop` moves it to the carrier's node when placement leaves the carrier elsewhere) |
| `moves` | counts the body's moves, death and respawn |
| `online`, `session`, `left` | the client is connected, the node its session is on, `moves` when its last session ended |
| `sent` | a node stopped the carrier with this body aboard and still holds the session |
| `row` | the Registry's row: node, the `moves` of the report it took, dead, alone |
| `saved` | the Registry holds a save of the body alone; a death report drops it |
| `hopping`, `hopFrom`, `hopped` | a hop under way: its target and source node, and the `moves` it left the body at |
| `heard` | the nodes whose whole heartbeat (every body they hold) the Registry took since the last node loss or unit owner change |
| `reports` | each node's latest body report on the wire |
| `forked` | a node gave the client a fresh body while its body was elsewhere |

## Actions and code

| Action | Code |
| --- | --- |
| `Grant`, `Withdraw`, `Unload`, `Load`, `Crash` | `ClusterRegistry/UnitOwnership.cs` (GhostFlip covers them). A seated body goes into the unit's save at `Unload` and leaves no body on the node: `GhostGrids.CloseWithPilots` closes the pilots before the grids at the park, the retire's final save and the close of a unit owned elsewhere (a server's cockpit that closes with its pilot ejects it into the world). `Crash`'s resume of the carrier with the body aboard needs every body aboard in the unit's save: `GhostGrids.KeepsLoose`/`AdoptLoose` save a standing body aboard, an online player's too, since SE-2947 (until then only logged-off ones, and a node kill lost an online player's standing body). The live body wins over a copy from such a save: a park leaves a controlled body live and out of the parked state ([UnitSaves](../UnitSaves/README.md#bodies-aboard)), an arriving body replaces an uncontrolled copy of itself (`CharacterUnits.Arrive`), and the Registry's duplicate guard closes a copy on another node. After a `Crash`, `GatewayRegistry.SweepLostCharacterRows` settles the rows nobody reports again (below) |
| `ParkReport` | `Shared/Cluster/CharacterUnits.cs` uses the live grids of both simulating and parking units in `CarrierOf`. The heartbeat can change the role before the game thread closes the grids. Reporting the pilot or a standing body as alone in that interval overwrites the route and creates a second save. `LostCarrierReport.cfg` reproduces the fork when the old node then dies and a join loads the lone save. |
| `Stop` (T, the body goes with the final state) | `Shared/Cluster/GhostGrids.Flip.cs` `StopUnitNow` → `Shared/Cluster/CharacterUnits.cs` `AtStop`. An online player's standing body stays live on the source until the release, held at its place at T, on the ship's ghost (`SentBody.Place`, SE-3032) or in the world (`SentBody.Pose`; `HoldSent`): left alone it fell through the ghost's floor in gravity (SE-2947). `ReleaseState.tla` checks what the release hands over. A body on foot that fails to be taken stays on the source as a body alone (SE-3372), as if it had left its carrier (`LeaveCarrier`) just before `Stop`, and hops after it. The pilots are looked up before the stop, and a failure there gives the grant back |
| `Start`, `Resume` | the flip's start and resume (GhostFlip). A seated body stays seated (`mode` unchanged): the source goes on in the same entity (`GhostGrids.ResumeInPlace`), or puts it into the rebuilt grid's seat (`SeatAgain`, SE-3085); `ClusterRegistry/DirectGateway.CharacterUnits.cs` `FollowBody` waits for one of them |
| `HopStart` | `ReportCharacters` marks a body alone within `character.hopMeters` of another node's unit (`NearUnit`, by the units' places), or at one (`AtUnit`, SE-3020: within `character.hopAtMeters` of its grid boxes and nearer to it than to every unit of its own node; then the wait is `character.hopAtSeconds`). A body held on a ghost's floor (`GhostFloors`, SE-3189) is reported with `FloorNode` and marked for that node's nearest unit at once. The model has no distances: `HopStart` is enabled whenever another node owns the unit, which covers all three; `GatewayRegistry.CharacterHopsDue` after `character.hopSeconds`, not before the target of the body's last move reported it ([repeated hops](#a-second-hop-from-an-old-row)); `FollowBody` with grant -1 posts `/cluster/character-hop`, a `SentBody` with unit 0 reported in transit |
| `HopDone` | `FollowBody` and `CarryBody`: `character-release?alone=true`, `character-arrive`, `character-bind`, `MoveSessionToBody`, `character-drop` |
| `HopFail` | `character-release` refuses a hop whose body sat down, died or rides a flip (`AtStop` replaces a hop's entry); `FollowBody` posts `character-hop?cancel=true` when the target never got the body |
| `Board`, `LeaveCarrier` | `CharacterUnits.CarrierOf`: the seat's grid, else the live unit grid under the body's feet, else the unit grid whose box (3 m grown) holds the body. `AtStop` leaves a body that stands on another live unit. The separate [carrier save model](../UnitSaves/README.md#carrier-saves) checks when `Update` requests a new snapshot. |
| `Die`, `Respawn` | vanilla; a dead player is reported `Dead` by the node that serves it |
| `Summon` | `RemotePullService` (a spawn point preview) and `RespawnRegistryService.CompleteUnitRespawn` summon a unit's room to the player's node (SE-2936; the preview switch that moved the session to the room's node is gone since SE-2946). A respawn's summons also takes the unit's neighbors of other nodes (`DirectGateway.SummonRespawnNeighbors`, SE-3020), which the model leaves out: it has one carrier |
| `Report`, `RegOnReport`, `LoseReport` | `CharacterUnits.Update` → heartbeat `Characters` → `ClusterRegistry/CharacterUnits.cs` `ReportCharacters`; a report of a body alone carries its save now and then (`Body`, every `unit.saveSeconds` and at once when it steps off a unit or its player logs off or on); the answer waits for the group commit of a save (`CommitUnitSave`), and the node resends a save until an answer acknowledges it (`CharacterUnits.Acknowledge`): the model's `saved` is the committed save, and a Registry crash is `UnitSaves`' to model |
| `Hear` | a node's heartbeat lists every body it holds; `NodeRegistration.Heard` is its time |
| `JoinFromSave` | `ResolveCharacterRoute` → `LoadSavedBody` once `character.lostNodeSeconds` passed; the Gateway posts the save to `/cluster/character-arrive` (`DirectGateway.CharacterUnits.cs` `LoadSavedBody`). The load also waits for the node of the unit the body was beside to serve (`UnitBesideNotReady`, SE-3439); the model leaves that out, as it only delays the step. `CharacterLoadNode` picks the node for this load and for `JoinLoads`: a hot spare only when no other node can take it |
| `Route`, `Join` | `GatewayRegistry.ResolveClientRoute` → `ResolveCharacterRoute`: the row's node at the row's epoch, the carrier's owner at its epoch (SE-2943: a node recycled under the same name is a new process without the body, a lost node to the join). A body aboard a unit whose owner doesn't serve has no join until the unit's next owner, as in the model: the code used to fall back to the default backend after `character.lostNodeSeconds`. A dead row has no epoch. Its node is left out while it is the hot spare and another node serves, and the join goes to the default backend (`SpareRespawn.tla`, [the hot spare](#a-dead-players-node-becomes-the-hot-spare)). `GatewayRegistry.ResetCharacterRow` (the admin reset) drops a row as a last resort, and the next join goes by no row |
| `Logoff` | `DirectGateway.RemoveSession` → `CharacterSessionEnded` |
| `Switch` | `FollowBody` → `MoveSessionToBody`; `ReconnectSessionsAwayFromCharacter` for a session left behind (`CharacterSessionNode`: not while a follow, a send or the carrier's flip is under way, nor on a Closed node; a node gone at the row's epoch reconnects the session to the join's lost node path). SE-3095: a body aboard belongs on its unit's node, whatever node the row names ([RetiringBody](#a-body-aboard-a-unit-that-left-a-retiring-node)). SE-2943: a closing node's switch of its sessions (`SwitchClientsOff`) moves none away from a living body there (`CloseSwitchOf`): a body aboard goes with its unit's drain, a body alone by `SendBodyAlone`, and the session follows as in `Switch`; the code's switch to a node without the body has no action in the model. SE-3007: `Switch` stays enabled while the session isn't where the body is. In the code a unit that moves on during a follow has its next follow remembered (`_nextFollows`, the newest one) and started when the one under way ends; before, that call was dropped and the source asked again after `character.followRetrySeconds`. The model switches in one step. In the code the session can end during the switch, and the client can be back with a new one: only the session whose view was taken switches, and a join waits for a running `adopt-ready` request of the old one (`AskAdoption`, `RouteOfJoin`, SE-3167; self-tests `follow-ends-with-session`, `late-removal`). `adopt-ready` can be asked several times for one switch; the target adopts once (`ViewTransfers.Once`, SE-3241; self-tests `keep-view`, `late-removal`). The model has no view: whether it goes through the Gateway or straight from the source to the target (`KeepsViewInRegion`, SE-3074) changes no step and no order |
| `Bodyless` | vanilla's respawn screen on a node without the player's body. [BodylessDrain](../BodylessDrain/README.md) covers retirement during that interval. |
| `SendAlone(t)` (SE-2943) | `DirectGateway.UnitControl.cs` `SendBodyAlone` (a drain, a region move) → node `/cluster/character-send` → `CharacterUnits.SendAlone`: the body is marked sent; an offline player's is serialized and closed at once. When the node answers it holds no living body of an offline player, `MoveBodyAlone` loads the Registry's save on the target instead, once no other node can hold the body (`TakeLostBody`, `GatewayRegistry.LostBodySave`); until then it gets no more sends for it (`OfflineSend.tla`). Not while the client is connected but not world-ready (`BodySendWaits`): the model's `online` is one flag, and in the code a loading client is online at the Gateway and offline on the node. On a drain an online player's send first waits for the receiver to have the grids around the body (SE-3398, `BodyWaitsForGrids`, at most `flip.readyWaitSeconds`). The model has no fairness on when a send starts, so it covers the wait. |
| `Arrive`, `KeepBody` | `MoveBodyAlone` → `CarryBody` (release with `alone=true`, arrive, bind, switch, drop); on a failure before the body arrived, `/cluster/character-keep`, also when the release failed and `CarryBody` answered "kept" (`character-keep?alone=true`, which leaves a body a flip took meanwhile alone); a release refused because the body sat down, died or rides a flip leaves it on the source. One move of a body alone at a time: `_characterFollows` holds a send or a hop per client, so `SendAlone` needs no hop under way |
| Waiting before `Arrive` | `DirectGateway.WaitForDetach` allows a busy relay to drain the source channel. `CLUSTER_DETACH_TIMEOUT_SECONDS` sets how long it waits at least. The switch still needs its detach acknowledgment. The model omits elapsed time and relay buffers. SE-3431: a target that still builds the body's ship holds `character-arrive` for up to 20 s (`GhostGrids.DeferUntilStarted`), and the Gateway waits for the answer for 30 s (`ArrivalTimeout`; self-test `late-arrival`). When it gives up, the follow fails and the source asks again, as with any lost answer. |
| Waiting before the adoption | `ClusterControlServer.AdoptWhenReady`: not while a unit is still being built here or a seat of one that just started has not taken its pilot (`GhostGrids.StartsUnderWay`, SE-3416). The model seats a unit's pilots in the step that starts it. |

The model has one body per client: `body` is one place. A second living copy of it (the cockpit close that ejected a
seated pilot at an unload, found on the 0.3.108 test cluster) is a defect the model can't express. The Registry
repairs one (`GatewayRegistry.DuplicateIgnored`): when two nodes alternate reports of a living body that is not in
transit, the row stays with the copy the client's session is on, else the one aboard the unit's owner, else one
aboard, else the first, and the other node closes its copy (`/cluster/character-close`, `CharacterUnits.CloseCopy`).
When that is another body than the row's, because the player respawned meanwhile, its items stay in a bag
(`AbandonedBody`); the model has no items.
The guard holds off while a send or a hop runs (`_characterMoves`); a flip can finish before the source reports transit.
`CarrierReports.tla` checks that case within one duplicate window. `Flip` changes the carrier's owner,
`Transit` clears the source's last report and `Report` runs the alternating-report check in
`GatewayRegistry.DuplicateIgnored`. With two fast flips, A → B → A, the cached report from B can make
the only pilot look like a second copy (`StaleCarrier.cfg`). `CurrentCarrier.cfg` checks the cached
report against current ownership, just as `ReportCharacters` checks incoming reports.

The model has no node epochs: a crashed node stays down, and the row of a body on it changes only with a report. In
the code a killed node's slot comes back under the same name at a new epoch, and the away check
(`CharacterSessionNode`) reconnects a session whose row names a gone epoch. A row nobody reports again (the body went
with the killed node, or its carrier unit's new owner holds it) used to keep the gone epoch for good, so every session
of the client was reconnected 30 s in, before its world loaded (SE-2947 on 0.3.108).
`GatewayRegistry.SweepLostCharacterRows`, run by every pass of the Gateway's loop, does what the model's `Crash` and
next report do to the row: a body aboard goes back to its unit (the row names the unit's owner once it serves the unit
and no flip of it runs), a body alone with a save is left to `JoinFromSave`, and a body alone without one says dead
past `character.lostNodeSeconds`. `POST /registry/character-units/reset?client=` drops one client's row and save as a
last resort.

The constants switch off a rule the code has, to show it is needed:

| Constant | Rule | Code |
| --- | --- | --- |
| `HoldMovingJoin` | a join waits while the body is in a flip's final state, or its carrier is stopped | `ResolveCharacterRoute`: `Transit` → busy |
| `MarkSent` | the source keeps the session of a body it sent away at T, until the Gateway moves it | `CharacterUnits.Sent`, reported as `Transit` |
| `HoldStaleJoin` | a join waits until the Registry has heard of the body since the client's last session ended | `CharacterUnitRow.LeftAt`, `CharacterLeftHold` |
| `WaitResumed` | a load from the save waits until no unit is in a flip, none is left on the lost node, and every serving node has sent a heartbeat since the unit owners last changed | `LoadSavedBody`: `Grant`, `Owner.Node`, `_characterLoadMarks`, `Heard` |
| `HoldSendJoin` | SE-2943: a join waits while the Gateway sends the body alone, and after the send until the target reported the body. FALSE: the join waits only once the source's heartbeat reported the body in transit (the code before the fix) | `CharacterMoveStarted` at the start of `MoveBodyAlone` and of a hop in `FollowBody`, `CharacterMoveEnded` at their end (the target once the body arrived, else none), `ResolveCharacterRoute`: busy while the move runs, then until a report from the target newer than the move, at most `CharacterLeftHold` |

`MaxSends` bounds the sends of a body alone (0 in the configurations from before SE-2943).

The model has no maintenance pause. SE-2943: while one holds, the Gateway starts no send, hop or load from a save,
and a follow's carry waits for the end of the pause (`BeginBodyMove`); the pause waits for the moves under way
(Models/Maintenance).

### What a release hands over

`ReleaseState.tla` covers a standing body between its carrier's T and `character-release`, with its player still in
control on the source. Items move between the body, a container that stays on the source and the carrier's container,
whose source copy is a ghost by then. A lethal hit can land before or after the release, and a death puts the body's
items into a backpack where it happens.

| Action | Code |
| --- | --- |
| `Stop` | `CharacterUnits.AtStop`: `SentBody.Pose` and `Velocity`, and `SentBody.Place` for a body that goes along with its ship (`GridPlace`, SE-3032). The model has one place and no motion: `Arrive` puts the body at that place on the grid as it is then |
| `Move` | vanilla's inventory transfers; `GhostInventoryTransferPatch` and `GhostInventoryDropPatch` refuse those that touch a ghost |
| `Hit` | `MyCharacterPatch.KillPrefix` → `CharacterUnits.DefersDeath`: a sent body doesn't die on the source ([SE-2966](https://tasks.cometworks.se/tasks/SE-2966)). `SentBody.Death` keeps the first lethal hit; one after the release is lost with the copy. The model has no body alone: one that isn't released yet dies on the source, and its release is refused |
| `Release` | `character-release`: `CharacterUnits.Serialize(body, sent)`, the live body at the pose of T. The hit goes along in `death`; `CarryBody` posts it to the target's `character-die` ahead of the body, and `ApplyDeaths` kills the body once its player controls it there. What the client still shows of the body (`CarriedBody`, SE-3032) is not modeled |
| `Resume` | `CharacterUnits.KeepOrForget`, `Keep` → `Stays`: the hit kills the body on the source |

| Configuration | Rule left out | Result |
| --- | --- | --- |
| `LiveRelease` | none | pass |
| `SnapshotRelease` | `LiveState`: the body as serialized at T goes | `ItemsConserved` violated |
| `GhostTransfer` | `GuardGhost` | `ItemsConserved` violated |
| `DeathOnSource` | `DeferDeath` | `ItemsConserved` violated |
| `ForgottenDeath` | `CarryDeath` | `DeadStaysDead` violated |

A seated pilot goes with its seat's builder as of T, and its items can't move: both ends of a transfer in the ghost
seat are refused. Damage it takes there is lost unless it kills; a lethal hit goes along like a standing body's. A
helmet or jetpack switched in the seat between T and the release goes back to its state at T.

### A second hop from an old row

`CharacterUnits.tla` starts a hop from where the body is. The Gateway starts it from the Registry's row, which names
the source of a finished hop until the target's next heartbeat. `HopReport.tla` has the row, the reports on their way
and a unit that flips ([SE-2974](https://tasks.cometworks.se/tasks/SE-2974)).

| Action | Code |
| --- | --- |
| `Due`, `Hop` | `GatewayRegistry.CharacterHopsDue`; `Awaited` is `AwaitsMoveReport`, which the join's wait uses too |
| `HoldOver` | the wait ends after `CharacterLeftHold` without a report of the target |
| `Refuse` | `character-hop` answers 409, and `FollowBody` ends as `refused` without touching the session |

| Configuration | Rule left out | Result |
| --- | --- | --- |
| `HopOnce` | none, the report comes in time | pass, no refused hop, with `Settles` |
| `RefusedHop` | none, the wait can run out | pass, with `Settles` |
| `RepeatedHop` | both | `NoReconnect` violated |
| `LateHopReport` | `KeepRefused`, the wait can run out | `NoReconnect` violated |

### An offline player's body on a retiring node

`OfflineSend.tla` covers the row of one body alone. The body is on the node as the row says, aboard a unit that left
(its new node has not reported it yet), or on no node.

| Action | Code |
| --- | --- |
| `SendLive`, `Refused` | `DrainBodiesAlone` → `SendBodyAlone` → `character-send`; the refusal's time is in `_bodyNotOn` |
| `HeardAll` | `GatewayRegistry.BodyUnheard`: no unit in a flip, and a heartbeat of every serving node sampled after the refusal |
| `LoadSave` | `TakeLostBody`, then `character-arrive` with the save |
| `Die`, `ReportSource` | `CharacterUnits.Update` reports an offline player's dead body with its entity id; `ReportCharacters` takes it for the body the row names only |
| `Remove`, `Ended` | `CharacterUnits.OnMarkedForClose`: a logged-off player's body closes outside `ClusterCloseScope`, so a plugin, an administrator or the game took it out of the world ([SE-3100](https://tasks.cometworks.se/tasks/SE-3100)). The node reports it dead by its entity id for 5 minutes (`Removed`), which ends the row and the save |

| Configuration | Rule left out | Result |
| --- | --- | --- |
| `OfflineSend` | none | pass, with `LostBodyMoves` |
| `SaveFirst` | the live body first | `NoRollback` violated |
| `SaveOfDead` | `ReportDeaths` | `DeadStaysDead` violated |
| `SaveOfRemoved` | `ReportRemovals` (the code before SE-3100) | `RemovedStaysGone` violated |
| `UnheardSave` | `WaitHeard` | `OneBody` violated |

The Gateway's send of either kind takes part in the maintenance pause like every body move (`SendBodyAlone`,
`BeginBodyMove`; self-test `retiring-offline-body`).

### A body aboard a unit that left a retiring node

`RetiringBody.tla` ([SE-3095](https://tasks.cometworks.se/tasks/SE-3095)) has a retiring node `A` with a logged-off
player's body aboard a unit. `A` unloads the unit, `B` loads it for a login or for placement, and the row names `A`
until `B` reports the player.

| Action | Code |
| --- | --- |
| `Unload`, `Load` | `UnitOwnership`, as in the main model. The body goes into the unit's save or stays on `A` |
| `Remove`, `ReportRemoved` | a plugin closes the body of a player who is away; its node reports it as in `OfflineSend`, or stops before that, so the rules hold without the report too |
| `SampleA` | `ReportCharacters` with `asOf` → `_bodiesAsOf`: 5 s of samples (`CharacterCarrierHold`) after the last report of the body |
| `Send` | `SendBodyAlone` |
| `Working`, `Close` | `GatewayRegistry.WorkingNodes` with `LeftWithCarrier`, `RetiringNodeHolds`, `ScaleInPass`. The drain's patience is left out: `Closes` says that the node closes without it |
| `Belongs`, `Reconnect` | `CharacterSessionNode`, `ReconnectSessionsAwayFromCharacter` |

| Configuration | Rule left out | Result |
| --- | --- | --- |
| `BodyLeftWithUnit` | none | pass, with `Closes` |
| `HeldByOldRow` | `CountWithUnit` (the code before SE-3095) | `Closes` violated |
| `ClosedOnBody` | `WaitSampled` | `ClosesEmpty` violated: the body stayed on the node |
| `SessionByOldRow` | `SessionByUnit` (the code before SE-3095) | `NoNeedlessReconnect` violated |

On 2026-12-24, Linux, TLC 2.19, 2 workers, 1 GB heap: 74, 66, 21 and 53 distinct states, 1 s each. With
`ReportRemoved` and `Remove` of 2027-01-01 (SE-3100): `BodyLeftWithUnit` 87, `OfflineSend` 79, `SaveOfRemoved` 56.

## Runs

`runs.txt` lists them. On 2026-12-20, Linux, `check.sh -j 3 CharacterUnits --all`:

| Configuration | Bounds | Result | Distinct states | Time |
| --- | --- | --- | --- | --- |
| `Validated` | 3 nodes, 1 flip, 1 hop, 1 of each fault, symmetry | pass | 18,537,727 | 158 s |
| `ValidatedLive` | 2 nodes, 2 flips, 1 hop, 1 of each fault, with the liveness properties | pass | 13,360,556 | 28 min |
| `ValidatedSafety` (manual) | 3 nodes, 2 flips | pass | 193,749,996 | 25 min |
| `JoinWhileMoving` | `HoldMovingJoin` off | `NoFork` violated | 4,665 | 1 s |
| `RespawnScreenAtFlip` | `MarkSent` off | `NoFork` violated | 211 | 1 s |
| `JoinOnStaleRow` | `HoldStaleJoin` off | `NoFork` violated | 20,407 | 2 s |
| `LoadBeforeResume` | `WaitResumed` off | `NoFork` violated | 3,573 | 1 s |

With 3 flips `ValidatedSafety` passed 256 million distinct states before it was stopped; the bounds came down to keep
the manual run under half an hour.

SE-2943 added the send of a body alone; the hop of SE-2940 and the send are one spec since the merge (the Send
configurations bound hops to 0). On 2026-12-20, msi (Linux), TLC 2.19, 4 workers, 4 GB heap,
`check.sh -j 4 CharacterUnits --all` after the merge: 11 of 11 as expected. The passing runs of the table above gave the
same distinct state counts (`Validated` 148,765,131 generated in 231 s, `ValidatedLive` 98,359,376 in 2,119 s,
`ValidatedSafety` 1,742,416,227 in 2,422 s); the violations: `RespawnScreenAtFlip` 275, 144; `JoinWhileMoving`
14,227, 5,153; `JoinOnStaleRow` 49,271, 17,545; `LoadBeforeResume` 9,085, 3,548.

| Configuration | Bounds | Result | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- |
| `SendValidated` | 3 nodes, 1 send, 1 flip, no unload or death, `HoldSendJoin` | pass | 3,035,857, 456,430 | 6 s |
| `SendValidatedLarge` (manual) | 3 nodes, 1 send, 1 of each fault, `HoldSendJoin` | pass | 402,218,153, 46,080,772 | 617 s |
| `SendJoinBeforeReport` | as `SendValidatedLarge`, `HoldSendJoin` off (the code before the fix) | `NoFork` violated | 9,228, 3,534 | 2 s |
| `SendValidatedLive` (manual) | 2 nodes, 1 send, 2 flips, no unload or death, liveness | pass | 3,399,789, 502,817 | 75 s |

## Findings

- A hop of a body alone (HopStart) first let a late heartbeat of the lost source overwrite the target's row, so the
  join loaded the save beside the hopped body. The Registry drops a heartbeat of an old epoch (`ReportCharacters`),
  which the model now has at `Crash`, and the source reports a hopping body in transit, which holds the joins.
- A player who sits down while its hop runs rides the unit's flip: `AtStop` replaces the hop's sent entry, and the
  hop's release refuses. Before that, `AtStop` skipped a body that had any sent entry and left it behind.

- A join routed while the body is in a flip's final state lands on the source, which has no body any more: a fork.
  The Registry holds such a join (`JoinWhileMoving`).
- A source that drops the session at T shows vanilla's respawn screen, and the player can respawn there while the
  body arrives on the target: the source keeps the session until the Gateway moves it (`RespawnScreenAtFlip`).
- A rejoin right after a log-off may read a row older than the body's last move (the leaving node's report is still
  on its way): the join waits for a report newer than the log-off (`JoinOnStaleRow`).
- A join to a body in an offline carrier must load the carrier with the body in it, not route to the node in the row.
  The first version routed there and forked; `JoinLoads` is the fix the code has (`LoadUnit` on join).
- A logged-off body must not leave its carrier: only a connected player moves its body (`Board`, `LeaveCarrier`
  need the session on the body's node). The first version let it, and a stale route forked.
- The Registry needs no move counter on the reports: with each node sending its latest report, a report out of order
  never forks, and the rows follow the body. The code still applies reports in the order the nodes made them.
- A dead report of a node without the body, while another node reports the living body, is a session that hasn't
  followed yet, not a death; the code ignores it for `CharacterDeadOverride` (5 s). The model has no such report: its
  dead report comes only from a dead body.
- A body alone on a lost node may have stepped onto a unit of that node after its last report, and the unit then
  resumed elsewhere with the body in its save: loading the Registry's save as well forks. The load waits until the
  lost node's units run elsewhere and every node has listed the bodies it holds since (`LoadBeforeResume`). The
  first version waited only for the units and forked when a flip moved the resumed body after a node's heartbeat:
  the wait starts over whenever a unit changes owner, and no unit may be in a flip.
- An unload of a carrier with a logged-off body aboard comes minutes after the body's last report (the unit's idle
  time), so the model's `Unload` needs a row that names the body aboard. Without that bound the model lost the report
  and loaded the save of a body that sat in the unloaded carrier.
- A body that died on the lost node before its death report reached the Registry comes back from the save when its
  player joins: one death lost with the node, not a second body. The model accepts it (`JoinFromSave`).
- **SE-2943: a join while the Gateway sends a body alone forks (`SendJoinBeforeReport`, 5 steps).** The player is
  logged off; the Gateway sends its body from n1 to n2 (`/cluster/character-send` serializes and closes an offline
  player's body at once); the player joins before n1's next heartbeat reports the body in transit, so the row still
  names n1 and the join goes there; n1 has no body for the player and shows the respawn screen while the body
  arrives on n2. The same happens after the send when it finished within one heartbeat: the row names n1 until n2
  reports the body. `ResolveCharacterRoute` holds a join only on the row's `Transit`, which comes from the source's
  heartbeat, and the Gateway's routing did not look at `_characterFollows`. The fix, `HoldSendJoin`, passes: the
  Registry holds the client's join while its body is being sent and, after the send, until the target reports it
  (`CharacterMoveStarted`, `CharacterMoveEnded`; self-test `character-send-join-hold`). An online player's session
  stays on the source until `CarryBody` moves it, so only a join (a reconnect or a logged-off player) hits this.

### A join before the unit is built

`CharacterUnits.tla` gives a unit to its next owner and builds it there in one step. `JoinUnbuilt.tla` (SE-2849) has the
two apart: a node that takes over hundreds of units owns them long before it has built them, and a player let in before
that got the respawn screen while the body was still to come with the ship.

| Action | Code |
| --- | --- |
| `Move`, `Unload`, `Load` | `UnitOwnership`: another owner at a new epoch, so `_unitSimSince` no longer holds |
| `Build` | `GhostGrids.Flip`, the queue `Builds`. No fairness: a unit beside an asteroid whose base is broken isn't built, and neither is one on a node without the World Authority's identity list (`AwaitIdentities`) |
| `ReportPlace` | the owner's `UnitReport.Place` → `_unitSimSince` |
| `Sample` | `ReportCharacters` with `asOf` → `_bodiesAsOf` |
| `GatewayRestart` | both are in memory only; a waiting join starts over |
| `Join`, `WaitOver` | `ResolveCharacterRoute`: busy while `BeingBuilt`, `character.joinBuildSeconds` at most |
| `Bodyless` | vanilla's respawn screen on a node without the player's body |

| Configuration | Rule left out | Result |
| --- | --- | --- |
| `JoinBuilt` | none | pass: the respawn screen only after the whole wait, and every join ends |
| `JoinUnbuilt` | `WaitBuilt` (the code before SE-2849) | `NoEarlyScreen` violated: the owner is lost, the player joins the next one, no body |
| `JoinWaitsForever` | `WaitEnds` | `JoinEnds` violated: the unit is never built |

The model has no save of the body alone (`BoardedSave.tla` has) and no clock: `CLUSTER_JOIN_HOLD` can end the join first.
On 2026-12-23, Linux, TLC 2.19, 2 workers, 1 GB heap: 492, 58 and 137 distinct states, 1 s each.

### A dead player's node becomes the hot spare

`SpareRespawn.tla` ([SE-2967](https://tasks.cometworks.se/tasks/SE-2967)) has one dead player, the offline unit of
the medical room it asks for, and rotations. The main model has no hot spare and no node that comes back, so it
can't show this case. A rotation promotes the spare, drains the retiring node into it and restarts that node's slot
as the new spare under the same name. The row of a dead player who is logged off keeps that name, and a dead row
has no epoch to tell the recycled slot by.

| Action | Code |
| --- | --- |
| `Rotate(n)` | `ClusterRegistry/ManagedRotation.cs`: the spare is promoted and `n`'s slot registers again as the spare. The receiver adopts a connected dead player ([BodylessDrain](../BodylessDrain/README.md)) and takes `n`'s units |
| `Join`, `Routes` | `ResolveCharacterRoute`, the dead row: the row's node. With `AvoidSpare` a hot spare is left out while another node serves: the join gets no route, and `DirectGateway.UnroutedBackend` picks a serving node |
| `Logoff` | `DirectGateway.RemoveSession` |
| `Summon` | `UnitRespawns.Summon` → `DirectGateway.SummonUnit`, every 5 s while the respawn is pending. A summons to a hot spare is refused. A respawn's summons also summons the unit's neighbors (`SummonRespawnNeighbors`, SE-3020); the model has one unit, so it leaves them out. For a unit that stays in the home region `DirectGateway.SummonHome` summons it to a home node and moves the dead player there (SE-3063), and a unit loaded in the player's own region stays on its node the same way (SE-3098): the target is another node than the asking one, and the move is [BodylessDrain](../BodylessDrain/README.md)'s |
| `Place` | `DirectGateway.PlaceUnits` with `PinOf` and `DecidePinned`. The unit pass runs over `ServedNodes`, which leaves the spare out, so a summons to it counts as none |
| `Respawn` | `RespawnRegistryService.CompleteUnitRespawn` |

`AvoidSpare` FALSE is the code before the fix. `Respawns` says that a dead player who stays connected gets the
medical room it asked for. The node's retry and the Gateway's unit pass are fair; a rotation is a timer minutes
apart and has no fairness. `SpareJoin.cfg` expects the violation, in two steps: a rotation recycles the row's node,
the player joins it, and nothing can happen until the next rotation. On the two-region test cluster (0.3.135) the
player waited 5 minutes on the respawn screen. `SpareAvoided.cfg` passes `Respawns` and `NotOnSpare` (a dead player
is never on the hot spare) with three rotations.

On 2026-12-22, msi (Linux), TLC 2.19, 4 workers, 4 GB heap:

| Configuration | Bounds | Result | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- |
| `SpareJoin` | 3 nodes, 2 rotations, `AvoidSpare` off | `Respawns` violated | 726, 318 | 1 s |
| `SpareAvoided` | 3 nodes, 3 rotations | pass | 1,464, 504 | 1 s |

The Registry's self-test `spare-respawn` covers what this model leaves out:

- A join that loads an offline carrier or a saved body (`CharacterLoadNode`) used to load it on the row's node, also
  when that was the hot spare. Placement sees no player on a spare, so nothing else loaded around the player.
- A summons to a spare replaced a serving node's summons of the same unit (`_unitSummons` holds one per unit), so a
  second player's respawn at that unit waited too.
- When the hot spare is the only node that serves, the join still goes to it.

### Failed adoption after a flip

`FollowCleanup.tla` starts with the source's `CharacterUnits.Sent` entry. `Resume` keeps the body when the
source resumes the ship. `Arrive` means the target started with the pilot or accepted the standing body.
`Adopt` covers both outcomes of `DirectGateway.CarryBody` binding and switching the client. Once the target
holds the body, the source must drop its entry even if adoption fails. Otherwise the source's `Heartbeat`
can keep overwriting the target's report with `Transit`, blocking admission (`LostDrop.cfg`).
`SettledFollow.cfg` checks that the route settles on the target while it keeps reporting the body.
`MissingPilot.cfg` removes the target pilot before adoption. Dropping the source alone leaves the
last transit report in the Registry forever. `SettledMissingPilot.cfg` also settles the route on the
confirmed owner after a failed adoption (`GatewayRegistry.SettleCarrierFollow`), so the join reaches
that node even if it has no pilot left to report.
A final transit sample can reach the Registry after cleanup (`LateReport`). Even when the row
already names the target, `SettleCarrierFollow` advances the report timestamp so the source's
older sample cannot replace it. `LateTransit.cfg` reproduces the stale route without that check.

`ReturnedPilot.tla` is the case in which the pilot's seat comes back to the source while the first follow still runs,
because the target was not ready for the client. The pilot is in the seat on the source again, under the same entity id,
and the source still has the entry of T. `Forget` is `KeepOrForget`, once a second. `Drop` is the Gateway's
`character-drop`, which names only the client. With `CheckRole` and `CheckSeat` it lets go of the entry alone once the
seat is simulated here (`ReturnedPilot.cfg`). Without either it closes the pilot who came back (`LateDrop.cfg`). With
`CheckRole` alone it knows only the unit of T: when the ship broke apart on the target (`Break`), the seat came back in a
unit with another number, and the drop closes its pilot (`BrokenUnit.cfg`). With both checks the drop still closes a
pilot who has left the seat by then, or lost it (`Leave`, `LeftSeat.cfg`, SE-3143). So with `AtReturn` the entry goes in
the frame in which the seat is simulated here again (`ForgetReturned`, every frame), and the checks of the drop are the
second guard. `LateHit` is a lethal hit on the source's old
copy after the release. The pilot who came back must not die of it (`IgnoreLate`, `Stays` in the code; `LateHit.cfg` is
the run without). The check is `CameBack`.

### A sent body nobody took

`SentSettles.tla` covers a flip that committed while the follow of its standing body failed: the Gateway gave up, or the
source's request never reached it. The source's copy stands still and takes no damage as long as it is marked as sent,
and a hit on it is deferred to the target.

| Constant | Rule | Code |
| --- | --- | --- |
| `Retry` | the source asks again after `character.followRetrySeconds` | `CharacterUnits.KeepOrForget`, `DirectGateway.RetryFollow`, `GatewayRegistry.PlaceOfSent` |
| `DeathTakes` | a death on the target takes a row that still names the source | the dead filters of `GatewayRegistry.ReportCharacters` |
| `FenceSent` | the target's report since the send beats the source's transit report | `CharacterUnitReport.SentAt` |
| `SilentRow` | a row in transit that no node reports lets go | `GatewayRegistry.SweepLostCharacterRows` |

`SentAskedAgain.cfg` has all four: the source lets go of its copy, a deferred death is kept, and the row settles.
Without `Retry` the copy stays frozen (`SentForgotten.cfg`). `DeadOnArrival.cfg` and `SilentTransit.cfg` leave the row
in transit for good, where a join waits. In `SentAlternates.cfg` the source and the target take turns in the row.

On 2026-12-22 (Linux), TLC 2.19, 4 workers: `SentAskedAgain` passes with 168 states generated, 51 distinct; the other
four are violated as expected, each within 1 s.

### A node lost right after a boarding

`BoardedSave.tla` (SE-2982): the Registry's row says aboard before the unit has a save with the body in it. When the node
dies in between, the unit goes on without the body.

| Constant | Rule | Code |
| --- | --- | --- |
| `SaveOnBoarding` | the first report aboard a unit brings the body's own save, committed with the row | `CharacterUnits.Update`, `GatewayRegistry.ReportCharacters` |
| `LoadMissing` | a join loads that save when the unit went on without the body | `ResolveCharacterRoute`, `LoadSavedBody` |
| `WaitReport` | only once the unit's owner has built it and every node sampled its bodies since | `GatewayRegistry.NotAboard`, `BodiesAsOf` |
| `DropOwn` | a unit save with the body in it replaces the body's own save, whichever reaches the Registry first | `GatewayRegistry.DropSavesIn`, `ReportCharacters` |

`BoardingSaved.cfg` has all four: the player joins, with one body and at least what it carried when it boarded. When the
unit comes back from a state without the body although its save had it (a flip's final state or shadow has no standing
bodies), the player respawns, as before SE-2982.
`BoardedLost.cfg` is the code before, where the player came up dead. With the last save of the body alone instead
(`BoardedOldSave.cfg`) it loses what it picked up since, and loading at once (`BoardedEarlyLoad.cfg`) can make a second
body. Keeping the own save for as long as the player is aboard (`BoardedStale.cfg`) brings back what the player stowed
aboard since. The model leaves out the ends of the wait (`character.buildWaitSeconds`,
`character.lostNodeSeconds`).
