# GhostFlip model

`GhostFlip.tla` models who simulates one unit, a connected grid group, once units take the place of
partitions ([SE-2837](https://tasks.cometworks.se/tasks/SE-2837)). It covers the Registry's owner
row with its unit epoch, the handover grant, pre-sync into the target's full-state shadow, the
flip announced for wall time T with its ack and end marker, the recovery of a group that a link
drop left frozen, and node loss with the reload of the group's auto-save. Three nodes, one group.

The model was written to check the plan in the ticket before any code existed. The ghost copies
themselves (`role` = `ghost`) came first, with [SE-2849](https://tasks.cometworks.se/tasks/SE-2849)
(`Shared/Cluster/GhostGrids.cs`, `Docs/GhostGrids.md`); they show a grid another node simulates and
change no owner. The Registry's actions and the node's guards on its messages came with
[SE-2850](https://tasks.cometworks.se/tasks/SE-2850); see [Code](#code). Pre-sync came with
[SE-2851](https://tasks.cometworks.se/tasks/SE-2851); the flip and recovery on the nodes with
[SE-2852](https://tasks.cometworks.se/tasks/SE-2852). The model found that the plan's recovery rule allows two owners and that a node loss right after
a flip can roll the group back past it. The design decisions that close these gaps are under
[Findings](#findings). Ghost visuals, hit relay, safe zones, voxels, characters and placement are
out of scope, and so is what the final state carries (blocks, script memory, plugin states); they do not change
who owns a unit. Programmable block messages sent to a unit during
a flip have a module of their own, [FlipMail](#flipmail).

## Sources

- [SE-2837](https://tasks.cometworks.se/tasks/SE-2837), the sections "Design decisions",
  "Tensions between the decisions", "The flip" and "Still open" as of 2026-12-18, and the decisions
  logged on the ticket on 2026-12-18 after this model's first runs.
- The partition handover the unit flip replaced: the Handover model, retired in SE-2946 (`Models/Handover` at
  `f8be0742`).
- Node leases and fencing: `Models/NodeLifecycle`, `Models/RegionLinkLoss`.

Where the ticket leaves a step open, the model takes the reading named in the table below; the
variant constants keep the other readings checkable. The code follows the decided readings
(`Arbiter = "probe"`, `ResumeNewest`, `SaveAtStop`, `PreferPrevious`).

| Ticket | Model |
| --- | --- |
| "Both nodes ask the Registry, which names the owner by epoch" | `Arbiter`: `"grantee"` (the grant is the new row) and `"row"` (the source's row, at a new epoch) are the two plain readings; both fail. `"probe"` is the decided rule |
| "The Registry assigns the group to another node, which loads its last group auto-save" | `ResumeNewest = FALSE` is the plan's rule. The decided rule is `TRUE`: the newest of own copy, shadow and auto-save |
| "The save copy ... prepared during pre-sync" | `SaveAtStop = TRUE`: the handover save is the source's final state at T |
| Wall time T, "at least one link delay ahead", "the ack arrived before T" | No clock. No step depends on the time except the source's choice at T, which `AtT` makes from the ack it holds. Safety therefore does not depend on clock sync |
| "The final state with an end marker on the delta stream" | One `end` message that carries the final version. The ordered stream is abstracted: the marker stands for "every delta before it has arrived" |

## Actors and state

| Model | Meaning | Ticket |
| --- | --- | --- |
| `reg.owner`, `reg.ep` | The Registry's owner row of the unit and its unit epoch | "Directory" |
| `reg.grant` | A pending grant: target and the epoch it will own at | "Handover durability", "Prepared flip and link loss" |
| `reg.next` | The next unit epoch; epochs are never reused | |
| `reg.lost` | Nodes the Registry declared lost (lease lapsed) | "Node loss" |
| `reg.rec` | A recovery of the pending grant is in progress (probe out) | Decision 1 |
| `reg.prev` | The owner before the last flip | Decision 2 |
| `alive` | Node process is up | |
| `role` | `ghost` (no full state), `shadow` (full state that only follows deltas), `sim`, `stopped` (a source past T that still holds the final state) | "The flip" |
| `ver` | Version of the full state a node holds; stands for the wall-time stamp of the state | "Time base for the rewind" |
| `uep` | Unit epoch the node's role belongs to | |
| `seen` | Newest epoch the node acted on; older decisions and grants are ignored | |
| `refused` | Newest grant epoch the node promised never to start at | Decision 1 |
| `flip` | The source's flip: target, grant epoch, attempt (stands for T), phase | "The flip" |
| `msgs` | Messages on the wire. A handler may take one late, more than once, or never | |
| `save` | Version of the group's newest auto-save (shared storage) | "Grid group auto-saves" |
| `hi` | History: the newest version that still exists somewhere it can be resumed from | |
| `reg.owner` = `Offline`, `reg.unl`, `reg.pend` | An offline unit (no node simulates it, its state is the auto-save), the unloads placement asked for and the one still pending | SE-2880 |
| `role` = `parked`, `flip` = [`att` unload, `phase` "parked"] | An owner that parked the unit for an unload, with the grids closed, until the Registry decides | SE-2880 |

## Actions

| Action | Meaning | Ticket |
| --- | --- | --- |
| `Tick`, `AutoSave` | The owner simulates (and streams deltas when it holds a grant), and saves | |
| `RegGrant` | Placement grants the next epoch to a target; the grant is only a permission | "Prepared flip and link loss" |
| `RegWithdraw` | Placement withdraws a pending grant: the Registry probes the target as in a recovery (`Withdraw` switch) | (SE-2851) |
| `RegResendGrant` | The Registry repeats the grant until the source takes it or gives it back | Decision 4 |
| `OnGrant` | The source takes the grant once and sends the snapshot | "Pre-sync" |
| `OnDelta` | The target's shadow applies the snapshot and the deltas | "The flip", step 1 |
| `Announce`, `OnAnnounce`, `OnAck` | "I release at wall time T", the target's ack, which counts only for that T | steps 2, 3 |
| `AtT` | At T the source stops if it holds the ack and sends the final state with the end marker; otherwise it keeps the group | steps 3, 4 |
| `Abandon`, `RegOnAbandon` | Out of attempts, the source keeps the group and gives the grant back | Decision 4 |
| `OnEnd` | The target starts on the end marker and tells the source and the Registry | step 5 |
| `HoldAnnounce` | The target answers an announcement with "held" in place of the ack, because the unit would be inside a grid it simulates at T (`Overlap` switch) | SE-3029 |
| `OnHeld` | The source hears "held" for the T it waits for: that announcement is not one of the `MaxAttempts`, for at most `MaxHolds` of them (the time the source waits for the grid in the way to leave). A "held" that comes after T, or after the wait is used up, counts like an announcement without an answer | SE-3029 |
| `Unanswered` | T is here and the target has not answered at all: its game thread stands still. The source simulates on, and the announcement is not one of the `MaxAttempts`, for at most `MaxHolds` of them together with the "held" ones | SE-3168 |
| `RefuseEnd` | The target takes the final state of an end marker and does not start, because the unit is inside a grid it simulates. It promises nothing; the stopped source's query and the probe decide (`Overlap` switch) | SE-3029 |
| `StopSave` | The stopped source writes its final state as the group's auto-save | Decision 2 |
| `OnStarted` | The source drops its copy once the target started and the final state is saved | Decision 2 |
| `Report`, `RegOnStarted` | The target repeats its start (heartbeat unit report); the Registry commits the grant | Decision 4 |
| `Query`, `RegOnQuery` | A stopped source or a shadow without an end marker asks the Registry. A shadow's question about an older grant than the pending one doesn't count (SE-3446) | "If the link drops after the source stopped" |
| `RegReprobe`, `OnProbe`, `RegOnAnswer` | The Registry asks the target; its answer binds it and says whether it holds a shadow | Decision 1 |
| `OnDecision`, `RegResend` | A node acts on a newer owner decision; the Registry repeats a lost one to the owner | |
| `RegGrantOver`, `OnGrantOver` | The Registry tells a node that reports a shadow that its grant is over (given back, or decided for another node); the shadow of that grant ends (`TellOver` switch) | SE-2849 |
| `Lose` | A link drop loses a message | "Lost announcement, lost ack, link drop at each step" |
| `Crash`, `RegLost`, `RegReassign` | A node is lost; the Registry declares it once its lease lapsed and gives its group to another node | "Node loss", decision 2 |
| `RegUnload`, `OnUnload` | Placement unloads the unit; the owner parks it unless it is in a flip or has started its final pass (see UnitSaves, LatePark) | SE-2880 |
| `RegKeep` | Placement keeps the unit loaded because a player is back near it: the Registry withdraws the pending unload. An unload already on the wire may still park the owner; `RegOnOffer` refuses its offer | SE-2969 |
| `ParkSave`, `Offer` | The parked owner saves its final state, then offers the unit with the saved version | SE-2880 |
| `Unpark` | The owner that took the unload has no grid of the unit to park (the game closed them, or its resume has not built them): it simulates on with nothing saved or offered, and the unload is not acted on again. Only before `ParkSave`. The model has no grids, so the step is free to happen at any park whose final state is unsaved; the unit's end is UnitLifecycle's | SE-3005 |
| `RegOnOffer`, `OnRefuse` | The Registry takes the unit offline from its owner with no grant pending and a save at least as new, else refuses; a refused owner simulates on | SE-2880 |
| `RegLoad` | Demand loads an offline unit on a node at a new epoch; it resumes from the save | SE-2880 |

## Code

The Registry's side is `ClusterRegistry/UnitOwnership.cs` (`GatewayRegistry`, one owner row per unit in
`RegistryState.Units`, written through), with a self-test section per action in
`ClusterRegistry/UnitOwnershipSelfTest.cs` (`dotnet run --project ClusterRegistry -- --self-test unit-...`). The
node's side is `Shared/Cluster/UnitNodeState.cs`, checked by `Test/GhostGrids/GhostGridsChecks.csproj`. Messages travel
in the node heartbeat (`HeartbeatRequest.Units`, `HeartbeatResponse.Units` in `ClusterRegistry/DirectGateway.cs`).

| Model | Code |
| --- | --- |
| `reg.owner`, `reg.ep`, `reg.prev`, `reg.next` | `UnitRow.Owner`, `Epoch`, `Previous`, `Next`. A node is a `UnitNode` (name and node epoch) |
| `reg.grant` | `UnitRow.Grant` (`UnitGrant`: target and epoch) |
| `reg.rec` | `UnitRow.Probing` |
| `reg.lost` | `UnitNodeLost`: the node's registration is Dead, retired (Empty, which the launcher stops), gone, or under a newer node epoch |
| `Dec` messages in `msgs` | `UnitRow.Tell` (`UnitTell`), repeated in the node's heartbeat answers until its report says `Handled` |
| `grant`, `probe` messages | `UnitMessage` `grant` to the owner and `probe` to the target, in every heartbeat answer while pending |
| `started`, `query`, `abandon`, `answer` messages | `UnitReport.Role` = `sim` at the grant's epoch, `Query`, `Abandoned`, `Answer` |
| Init (`First` owns at epoch 1) | `GatewayRegistry.CreateUnit` |
| `RegGrant` | `GatewayRegistry.GrantUnit`. SE-2943: during a maintenance pause `GrantUnit` and `LoadUnit` pass over a node that has not acknowledged it (Models/Maintenance `Claim`), and at any time a retiring node (`RequireUnitTarget`; Models/NodeLifecycle `Retiring`), and `ReassignTarget` gives a lost owner's unit to no node (Models/Maintenance `Reassign`); the model has no pause and no retiring node. SE-3377: after a flip the target did not start, placement withholds the next grant to that node for a while (`GatewayRegistry.FailedFlips`); the model lets a grant come at any time |
| `RegResendGrant`, `RegReprobe`, `RegResend` | `UnitMessagesFor`, called by `UnitHeartbeat` |
| `RegOnAbandon`, `RegOnStarted`, `RegOnAnswer`, `RegOnQuery` | `OnUnitReport` |
| `Commit`, `SetOwner` | `Commit`, `SetUnitOwner` |
| `RegGrantOver` | `UnitHeartbeat`: `over` with the reported grant's epoch, in every answer while the node reports that shadow. Also when the unit has no row any more, which the model doesn't have |
| `OnGrantOver` | `UnitNodeState.OnGrantOver`; `GhostGrids.DowngradeUnit` then makes the shadow a plain ghost |
| `RegLost`, `RegReassign` | `ReconcileUnits`, from the lease sweep (`ExpireLeases`); `ReassignTarget` picks the owner before the last flip, else the live node with the fewest units |
| `seen`, `refused`, `uep`, `role`, `flip` | `UnitNodeState.Seen`, `Refused`, `Epoch`, `Role`, `FlipGrant` and `FlipTarget` |
| `OnDecision`, `OnGrant`, `OnProbe`, `Abandon` | `UnitNodeState.OnDecision`, `OnGrant`, `OnProbe`, `Abandon`; `Apply` takes a heartbeat answer. `OnProbe` answers "started" as `sim` or `parked` at the grant's epoch (finding 7). SE-3377: `Apply` leaves a probe out while a delta or the end marker of the unit is being worked on (`GhostGrids.WorksOn`, at most 10 s); the Registry repeats it (`RegReprobe`), so to the model it is a probe that was lost |
| The guards of `OnDelta` and `OnEnd` | `UnitNodeState.MayShadow`, `MayStart` |
| `Report` | `UnitNodeState.Report`: a simulating node reports its role on every heartbeat |
| `RegWithdraw` | `GatewayRegistry.WithdrawUnit` (`POST /registry/units/withdraw`): placement withdraws a pending grant by probing its target: when it does not flip in time, and when a client aboard starts to load the world (SE-3436, `DirectGateway.PlaceUnits`) |
| `Tick` with a grant (the deltas) | `GhostGrids.TickShadows` and `SendShadow` (SE-2851): the owner streams the unit's states to the grant's target, started and stopped by `UnitService.Reconcile` |
| `OnDelta` | `GhostGrids.ApplyShadow`, guarded by `UnitNodeState.OnDelta` (through `UnitService.OnShadowState`). SE-3116: 409 `players`, nothing applied, while a ghost here that the unit would replace still has a player who leaves (`WaitsForPlayers`), at most 15 s: a delta that is late |
| `AutoSave`, `save` | `GhostGrids.TickUnitSaves` writes `POST /registry/units/save`; `GatewayRegistry.SaveUnit` keeps the newest stamp, from the owner or the owner before the last flip. SE-2893: the owner skips or defers periodic saves (unchanged unit, budget); `AutoSave` has no fairness, so the model already allows any save to be left out |
| `ver` | The state's stamp: wall-time ticks, raised above every stamp the node has seen (`GhostGrids.NextStamp`, `SeenStamp`) |
| `Announce` | `GhostGrids.TickFlips` and `SendAnnounce` (SE-2852, `Shared/Cluster/GhostGrids.Flip.cs`): T is `flip.leadMs` ahead in wall time. SE-3377: only once `StreamSettled` finds the target's state recent and no delta on its way; the model may announce at any time, so a later announcement is one of its traces |
| `OnAnnounce` | `GhostGrids.OnAnnounce` (`POST /cluster/ghost-announce`), guarded by `UnitNodeState.MayAck` |
| `HoldAnnounce` | `GhostGrids.OnAnnounce` answers 409 `overlap` when `OverlapAtT` finds the unit inside a grid simulated there at T (`StartOverlap`, `Shared/Cluster/UnitOverlap.cs`, at rest `ShapeOverlap` in `GhostGrids.Overlap.cs`; `flip.overlapGuard`), and 409 `voxels` while this node has not applied the rock cut near the unit up to the position the announcement names (`HoldsCuts`; `voxel.fenceSeconds`). SE-3116: 409 `ids` while a grid simulated there holds entity ids of the unit's blocks (`HeldHere`, `GhostGrids.BlockIds.cs`). The `Overlap` switch stands for all three reasons |
| `OnHeld`, `flip.holds`, `MaxHolds` | `SendAnnounce` keeps the attempt answered 409 `overlap`, `voxels` or `ids` (`FlipState.Held`). While the World Authority owes the source an answer for cuts near the unit, `TickFlips` holds the attempt itself, without a message; the model sees an announcement and its "held". `TickFlips` then calls `HeldAnnouncement`, which announces again after 100 ms without waiting for T and counts the answer in `FlipState.Holds` for `flip.overlapWaitSeconds` from the first one. `Announce` and `Abandon` compare `Attempt - Holds` with `flip.attempts` |
| `Unanswered` | `NotAnswered` in `GhostGrids.Flip.cs`, at T of an announcement without an answer: `FlipState.Silent` counts those that are not among `flip.attempts`, for `flip.readyWaitSeconds` from the first one. A request that failed counts as an attempt, like a lost message in the model. The answer "building" (the shadow still lacks grids) is held like "held"; that the grids come over several frames is below the model. `LeadFor` only moves T, which has no length here |
| `OnAck` | The announcement's answer, kept only for its own attempt (`FlipState.Acked`) |
| `AtT` | `TickFlip` at T: `StopUnit` with the ack (`UnitNodeState.Stop`), else the next attempt. A unit that a grid joined since the announcement takes the second way too (`NeedsRegroup`); `UnitLifecycle.tla` has that check as `StopGuard` |
| Plugin callbacks at `AtT`, `OnEnd`, `OnStarted` and recovery | `StopUnitNow` captures `PluginHandoverService.Leaving` once after Stop. `SendEnd` and the stopped save carry the same hints. `StartFromShadow` delivers `Arrived` after promotion or rebuild. `DropStopped` calls `Left`, while `Resume` calls `Stayed` for the returning source. The callbacks have no separate ownership transitions. `IgcDeliveryService.UnitStopped`, `UnitReleased` and `UnitArriving` are called at the same points; [FlipMail](#flipmail) models them. |
| `Abandon` | `TickFlips` after `flip.attempts` announcements: `UnitNodeState.Abandon` |
| `end` message | `SendEnd`: the final state on the shadow stream with the end marker, repeated until the target answers. With rock cut near the unit since the ack, `AwaitsCuts` sends it when the target has that rock, always before `flip.queryMs`: the message is on its way for longer, no state of its own |
| `OnEnd` | `GhostGrids.ApplyShadow` with the end marker: `UnitNodeState.OnEnd`, then `StartFromShadow`. The target keeps the resting pose during physics activation (`KeepAsleep`). `Test/unit_rest_pair_scenario.py` checks the effect of gravity outside the model. SE-2848: with many blocks to build again (`unit.startOverFrames`, `StartOverFrames`) the grids are built over the next frames with the unit in `Resuming`. The model's step is the end marker, and the target owns the unit from there on: a crash in between is a crash after `OnEnd`, and the unit goes on from its save |
| `RefuseEnd` | `GhostGrids.ApplyShadow` with the end marker, before `UnitNodeState.OnEnd`: `OverlapAtEnd` finds the final state inside a grid simulated there, and the answer is 409 `overlap`; or `HoldsCuts` finds cuts near the unit that are not applied here, and the answer is 409 `voxels`; or `HeldHere` finds blocks of the unit in a grid simulated there, and the answer is 409 `ids` (SE-3116). The source then queries at once (`StoppedUnit.Refused` in `TickFlips`; since SE-3377 after any 409 but `base`) instead of after `flip.queryMs`; the model's `Query` has no timer, so that is the same step. A repeated end marker has the stamp the shadow holds and is refused (`UnitNodeState.OnDelta`), where the model may start on it |
| `StopSave`, `MayDrop` | `StopUnit` writes the final state as the auto-save; `GhostGrids.StoppedSaved` is the `mayDrop` of `OnDecision` |
| `OnStarted` | The end marker's answer (`started`), then `UnitNodeState.OnStarted` in `TickFlips` |
| `Query` | `UnitService.SetQuery`: a stopped owner without "started", a shadow to which no state or end marker came, after `flip.queryMs`. A state answered with "building" counts as one that came (SE-3407). In any other role it does nothing, as the model's guard says (SE-3444). The code keeps the question set until it is answered; the model's is one message about one grant, so `UnitNodeState.OnDelta` drops it when a newer grant's state comes (SE-3446). The model has no clock, so it allows the query at any time |
| `Resume` | `GhostGrids.ReconcileUnit` and `Resume`: the newest of the stopped copy, the shadow and the Registry's auto-save, by stamp; once the node serves (`TickFlips` retries a unit it owns but holds no grids of). SE-3016: the build waits in the node's queue (`Builds`, `TickBuilds`, `unit.buildBudgetMs` per frame) with the unit still in `Resuming`; the model's step is the build, and the wait is the time the step is enabled and not taken, as the read of the save was before. SE-3116: `WaitsForIds` leaves a unit to the next retry, up to 10 times, while a grid simulated here has blocks of it |
| Floating objects and bags near the unit (SE-3072) | Part of the unit's state in the model: `StopUnitNow` closes them at T with `TakeLoose`, and the end marker, the stopped copy and the stop's save carry them. `StartFromShadow` and `BuildResumed` build them (`BuildLoose`), so they are where the unit runs. The choice of the unit when several leave at once is `UnitRegroupPlanner.GoesAlong` on the game thread, one unit after the other |
| Safe zone of a simulated block | At T the stop closes the zone and the grid stays as a ghost (`BlockSafeZones.Leaves`). `BlockSafeZones.AddedToScene` and `Restore` exclude ghosts. `InPlaceCause` requires a rebuild so the owner alone restores the zone from the final builder. Nearby nodes enforce the reported settings with unsaved `BlockZoneReplicas`. These copies have no ownership role or upkeep, and one that overlaps the restored zone does not keep it off. The model covers ownership, not report latency or zone settings. |
| `role` = `sim` | The unit's grids are simulated entities on the node (`GhostGrids.Materialize`, or SE-2916 `StartInPlace` from the shadow's entities); every other role closes them or, at T, turns them into ghosts that are not simulated (`ToGhosts`) |
| `reg.owner` = `Offline`, `reg.unl` | `UnitRow.Offline` (`Owner` is `GatewayRegistry.OfflineOwner`), `Unload` (pending, 0 without) and `Unloads` |
| `RegUnload`, `RegLoad` | `GatewayRegistry.UnloadUnit`, `LoadUnit` (`POST /registry/units/unload`, `/load`) |
| `RegKeep` | `GatewayRegistry.KeepUnit`, taken by placement's `UnitMove.Keep`: a player within `unit.wakeMeters` of a unit whose idle unload is pending (`DirectGateway.DecideUnit`), a pin or a summons of it (`DecidePinned`), its hold for a returning player (`PlaceUnit`, SE-2970), or a connected player's body aboard (`DecideSessionAboard`, SE-3019: an idle unload, or a retiring node's unload while the client loads or the drain has no receiver). Self-tests `unit-keep`, `unload-session-aboard`. On the node, `GhostGrids.StopPreparing` ends the profiling for an unload the Registry no longer repeats |
| `unload`, `refuse` messages | `UnitMessage` `unload` (repeated while pending) and `refuse`, with the unload's `Number` |
| `offer` message | `UnitReport.Offer` (`UnitOffer`: the unload and the saved stamp), on every heartbeat while parked and saved |
| `RegOnOffer` | `GatewayRegistry.OnOffer`, from `OnUnitReport` |
| `OnUnload`, `OnRefuse`, `ParkSave` | `UnitNodeState.Park`, `OnRefuse`, `OnParkSaved`; `GhostGrids.ParkUnit`, `ThawUnit`, `SaveParked` (`Shared/Cluster/GhostGrids.Offline.cs`) |
| `Unpark` | `UnitNodeState.Unpark`, from `GhostGrids.ParkUnit` when the unit has no live grid; `TickPreparing` holds the park back before that while it has none. An owner with a docked grid outside the unit also unparks, with `again: true`: every variable is then as before `OnUnload`, so here it is an unload message that arrives later. `UnitLifecycle.tla` has that check as `ParkGuard` |
| Plugin state at park and regroup | `ParkUnit` captures the same hints as a flip. `DropParked` confirms departure and `ThawUnit` cancels it. Regroup saves and periodic saves carry built-in timers without notifying external handlers. |
| `MayDrop` while parked | `GhostGrids.ParkedSaved` |

Where the code differs from the model:

- A decision is repeated only until the node reports it handled, acted on or ignored as outdated. The model keeps
  every message on the wire for good, so a handled decision could still arrive again; a node ignores it then (it is
  not newer than `seen`, or it names the node from before its grant), so dropping it removes only steps that change
  nothing.
- The Registry learns of a lost node from its lease sweep, once a second, instead of once per node: `ReconcileUnits`
  applies `RegLost` to every row whose grant target or owner is lost, and `RegReassign` in the same pass. Both are
  idempotent: a cleared grant or a set probe is not changed again.
- A node's role changes the grids it holds: `sim` simulates them, `stopped` holds the final state with the grids closed,
  `shadow` and `ghost` hold copies that are never simulated. Since SE-2946 every grid is in a unit; before, a unit's
  grids left the partitions (`UnitService.IsUnitGrid`), so no partition save or recovery held a second copy.
- `OnGrantOver` ends the shadow of one unit. In the code a merge can have moved a grid of it into the shadow of
  another unit by then; `GhostGrids.Downgrade` leaves that grid alone. The model has one group and no grids.
- A node resumes a unit it owns only while it serves: the node's startup clean-up drops grids built before that, and
  `TickFlips` resumes the unit afterwards. A unit whose grids this node held live at its epoch and that are gone since
  (a player deleted them) is not brought back from a copy; the model has no deletion.
- The owner announces only while no player sits in the unit (the relay doesn't move a player's input yet). The model's
  `Announce` may happen at any time, so a delayed one is one of its traces.
- `RegWithdraw` is not in the plan: placement may take back a grant it no longer wants, for example when the target
  is gone from the area. It probes the target like a recovery, so the target's answer decides as in `RegOnAnswer`;
  the model has it in the validated configurations (`Withdraw = TRUE`). It has no fairness: placement may never
  withdraw.
- An offline unit's save also holds its offline profiles, and a load credits the interval offline (Concealment's
  compensation). `GhostGrids.ParkUnit` waits for `AccountingClock.EnsureFresh` before capture. The wait stutters
  between `OnUnload` and `ParkSave`; the callback checks the same unload still owns the park. A failed read skips
  the profiles but still saves the grids. The model has no simulated time while offline: `ver` does not move.
- Nearby grid discovery only installs a plain ghost. It changes no role or grant. [GhostDiscovery](../GhostDiscovery/README.md) checks the guards on late snapshots.
- Placement (SE-2881, `ClusterRegistry/UnitPlacement.cs`) only takes the model's placement actions: `RegLoad`,
  `RegGrant`, `RegWithdraw`, `RegUnload` and `RegKeep`, which the model lets happen at any time, so its rule needs
  no model of its own. The players' meeting rule (SE-3020, `UnitRestPlacement.MeetPairs`) is one more reason for
  a `RegGrant`, and so are the group moves (SE-3293, `ClusterRegistry/UnitGroupMoves.cs`) and the contact course
  rule (SE-3026, `UnitContactCourse`), whose choice of one node for a swarm is in [ContactSwarm](../ContactSwarm/README.md). The contact course rule also keeps the other
  rules from granting a unit for a quiet time, and every rule from granting a unit to the node of one it touches
  before the takeover would be over (SE-3029); both only withhold a `RegGrant`. A unit that stays in the home region
  (SE-3063, `ClusterRegistry/UnitStayHome.cs`) gets its `RegLoad` or `RegGrant` for a home node in place of another. It reads the reports the nodes send
  already and changes neither a report nor the flip.
- `RegUnload` is placement's and has no fairness, like `RegWithdraw`. A grant drops a pending unload, so the owner
  never meets both; the model lets both exist and has the owner refuse to park in a flip. Placement grants a
  unit with a pending unload in one case (SE-2981): a retiring node's unit, to a node that a player, a pin or a
  summons wants it on, else to the drain's receiver (SE-3019, and SE-3231 for a unit nobody is near). That is `RegGrant` with `reg.pend # 0`; the model has no retiring node and lets it happen
  at any time.
- `RegKeep` has no fairness either. The model lets it withdraw any pending unload. Placement withdraws only the
  unload it asked for an idle unit, and only for a player within `unit.wakeMeters`, a pin or a summons, or the
  hold for a returning player whose body is aboard (SE-2970): the unload of a retiring node's unit and an
  administrator's unload stay pending. SE-3019 adds one more: with a connected player's body aboard, an idle
  unload is withdrawn, and so is a retiring node's unload while that client loads or the drain has no receiver. The model has no pins, summonses or holds; they are reasons for placement's
  actions, which the model lets happen at any time. The node has no message for it. The Registry repeats
  `unload` in every heartbeat answer while it is pending, so an owner that still profiles the unit
  (`offline.observeSeconds`, between `OnUnload`'s request and its park) stops when the answer no longer names
  it. The model's owner parks in the step that takes the message, so that case is the trace in which the
  `unload` message is never taken; an owner that parked before the withdrawal is the trace with the refused offer.
- A restarted node process registers under a new node epoch and counts as lost for the rows that name its old one,
  as the model's lost node that never comes back. It gets a unit again only by a new decision.

## Simplifications and assumptions

- A node whose lease lapsed has stopped simulating before the Registry declares it lost. That is
  the lease rule `Models/NodeLifecycle` and `Models/RegionLinkLoss` check; here only a crashed node
  is declared lost. A node cut off from the Registry but alive keeps whatever it holds frozen, which
  in this model is a query that is not answered yet.
- A lost node does not come back. A restarted process has no memory of the unit, so it would join as
  a fresh ghost.
- The Registry's writes are durable when made, and the Registry does not crash. Its restart and the
  coalesced flush are in `Models/ClusterPhases`.
- The heartbeat is abstracted into `Report` (the target's unit report) and `RegResend` (the
  Registry's answer when the owner does not report the unit).
- Clients, the relay's input switch and the skipped link delay of sim time are left out; they do
  not change who simulates.
- A grant is revoked by the source (`Abandon`), by a recovery, or by placement (`RegWithdraw`), which
  goes through the same probe as a recovery.
- The model has no grids and no positions. With `Overlap` on, the target is free to hold any
  announcement and to refuse any end marker, each once per message, which covers every way the
  check in the code can come out (SE-3029).
- The model has no clock for the source's wait: `MaxHolds` is the number of "held" answers and
  of announcements without any answer (`Unanswered`) that fit into `flip.overlapWaitSeconds` and
  `flip.readyWaitSeconds`. The code announces again as soon as it has the answer, the model at
  `AtT`; without real time the two are the same step.
- A refused group resumes on the source as any frozen one (`OnDecision`). That the code reuses
  the entity it kept (`GhostGrids.ResumeInPlace`) and that the source keeps slow groups out of
  ghosts (`GhostGrids.Wall.cs`) is below the model: neither changes who simulates or from which
  version.

## Properties

| | Property | Promise |
| --- | --- | --- |
| S1 | `OneSimulating` | At most one node simulates the group |
| S2 | `SimAuthorized` | A node simulates only as the Registry's owner or as the target of the pending grant at its epoch: a group the Registry gave to another node is fenced |
| S3 | `RefusalHolds` | No node simulates at a grant epoch it promised the Registry to give up |
| S4 | `NoLostUpdate` | The group never starts from a state older than one that still exists: the newest simulated state, or after the loss of every node holding it, the newest auto-save |
| L1 | `KeepsSimulating` | Once failures stop, the group is simulated again: no lost group, no group frozen for good |
| L2 | `StopResolves` | A stopped source does not hold the final state for good |
| L3 | `GrantSettles` | Every grant is used or given back |
| L5 | `ShadowEnds` | A shadow does not outlive its grant for good |
| S5 | `OfflineNone` | No node simulates an offline unit |
| L4 | `ParkResolves` | A parked owner does not stay parked for good: the unit goes offline or is simulated again |
| S6 | `OfflineAsked` | The unit goes offline only while an unload is pending: an unload that placement withdrew, or dropped for a grant, never takes it offline |

## Runs

Three nodes in every run unless named. Constants in the order ticks, grants, attempts, losses, crashes; the
switches are `probe`, `ResumeNewest`, `SaveAtStop`, `PreferPrevious` and `Withdraw` on unless named
(`Withdraw` is off in the five plan configurations that are expected to fail; `Overlap` is off and
`MaxHolds` is 0 unless named). On sirius
(Linux, 2026-12-19), `check.sh GhostFlip --all` with 8 workers and a 16 GB heap. The manual `OfflineUnits` rows
ran on other Linux hosts the same day, `ValidatedOfflineFull` with 14 workers; they are from before `RegKeep` and
finding 7 (SE-2969) and were not run again. The CI `OfflineUnits` rows, the two `Keep` rows included, ran with
`RegKeep` on ai1 (Linux, 2026-12-22) with CI's 4 workers and 6 GB heap, three runs at a time.

SE-2849 (`TellOver`, off only in `ShadowKept` and the five plan configurations that are expected to fail): on 2026-12-23 every configuration ran again with
18 workers and a 30 GB heap (Linux), except the manual ones other than `ValidatedTwoLosses`. Their rows still show the
runs without it.

SE-3168 (`Unanswered`): the two `Holds` rows are of 2026-12-25, with 16 workers and a 20 GB heap (Linux). With `MaxHolds` 0
the action never fires: `ValidatedOverlap` and `ValidatedLive` ran again and have the counts of before.

| Configuration | Constants | Expectation | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- |
| `Validated` | 2, 1, 2, 1, 1 | S1 to S4 hold | 132,036,545, 28,787,712 | 219 s |
| `ValidatedLive` | 0, 1, 1, 1, 1 | L1 to L3 hold | 2,927,949, 748,544 | 153 s |
| `PlanGrantee` | 2, 1, 2, 2, 1; `Arbiter = "grantee"`, the other switches off | S1 violated | 9,768, 3,669 | 1 s |
| `PlanRow` | same; `Arbiter = "row"` | S1 violated | 842,324, 210,135 | 2 s |
| `ResumeOwnCopy` | 2, 1, 2, 2, 1; `ResumeNewest = FALSE` | S4 violated | 3,214,487, 700,320 | 4 s |
| `DropAtStart` | 2, 1, 2, 2, 1; `SaveAtStop = FALSE` | S4 violated | 2,037,906, 456,114 | 3 s |
| `AnyNodeOnLoss` | 2, 1, 2, 2, 1; `PreferPrevious = FALSE` | S4 violated | 4,230,442, 918,870 | 5 s |
| `ValidatedTwoLosses` (manual) | 2, 1, 2, 2, 1 | S1 to S4 hold | 868,735,441, 148,954,696 | 2153 s (10 workers, 18 GB) |
| `ValidatedTwoGrantsNoLoss` (manual) | 1, 2, 1, 0, 1 | S1 to S4 hold | 551,365,347, 146,367,016 | 1140 s |
| `ValidatedLiveTwoAttempts` (manual) | 1, 1, 2, 1, 1 | L1 to L3 hold | 28,796,649, 6,982,408 | 911 s |
| `ValidatedOffline` | 1, 1, 1, 1, 0; `OfflineUnits`, 1 unload | S1 to S6 hold | 100,007,475, 19,059,244 | 171 s |
| `ValidatedOfflineCrash` | 1, 1, 1, 0, 1; `OfflineUnits`, 1 unload | S1 to S6 hold | 97,558,913, 26,337,056 | 219 s |
| `ValidatedOfflineLive` | 0, 1, 1, 0, 0; `OfflineUnits`, 1 unload | L1 to L4 hold | 1,711,199, 469,132 | 100 s |
| `ValidatedOfflineKeep` | 1, 0, 1, 1, 1; `OfflineUnits`, 2 unloads | S1 to S6 hold | 18,779,531, 4,169,400 | 30 s |
| `ValidatedOfflineKeepLive` | 0, 0, 1, 0, 0; `OfflineUnits`, 2 unloads | L1 to L4 hold | 39,855, 12,140 | 3 s |
| `ValidatedOverlap` | 2, 1, 2, 1, 1; `Overlap` | S1 to S4 hold | 293,749,109, 64,697,480 | 511 s |
| `ValidatedOverlapLive` | 0, 1, 1, 1, 1; `Overlap` | L1 to L3 hold | 4,619,161, 1,189,160 | 265 s |
| `ValidatedOverlapHolds` | 1, 1, 1, 1, 1; `Overlap`, 2 holds | S1 to S4 hold | 274,268,693, 61,895,084 | 534 s |
| `ValidatedOverlapHoldsLive` | 0, 1, 1, 1, 1; `Overlap`, 1 hold | L1 to L3 hold | 19,244,293, 4,818,328 | 908 s |
| `ShadowKept` | 0, 2, 1, 0, 0; two nodes, `Overlap`, `TellOver = FALSE` | L5 violated | 168,163, 55,209 | 4 s |
| `ShadowOver` | same; `TellOver` | L1 to L3 and L5 hold | 7,714,793, 2,138,140 | 467 s |
| `ValidatedOfflineFull` (manual) | 1, 1, 1, 1, 1; `OfflineUnits`, 1 unload | S1 to S5 hold | 819,690,075, 172,635,472 | 1249 s |
| `ValidatedOfflineLiveCrash` (manual) | 0, 1, 1, 0, 1; `OfflineUnits`, 1 unload | L1 to L4 hold | 12,103,091, 3,612,056 | 1029 s (8 workers) |
| `ValidatedOfflineTwoUnloads` (manual) | 2, 1, 1, 1, 1; `OfflineUnits`, 2 unloads | not finished: over 326M distinct states after 42 min on 8 workers | | |

Two grants with a lost message do not finish in an hour and have no configuration. Stopped by
their time limit without a violation: 2, 2, 2, 1, 1 after 444 million distinct states (depth 26,
57 minutes, 8 workers) and 1, 2, 1, 1, 1 after 194 million (depth 29, 50 minutes, 4 workers).

A grant with two unloads and `RegKeep` has no configuration of its own either; `ValidatedOfflineTwoUnloads` is the
manual one that covers it. Stopped after 27 minutes without a violation (ai1, 4 workers, S1 to S6): 1, 1, 1, 1, 0
with 2 unloads after 101 million distinct states (depth 28) and 1, 1, 1, 0, 0 with 2 unloads after 80 million
(depth 35).

`PlanGrantee` and `PlanRow` check only S1, the others only S4, so each shows the property its
switch carries.

`Overlap` (SE-3029) is off in every configuration but the four named after it, so the other rows'
state counts are from before the switch existed and should not change: no "held" is sent there, and
`OnHeld` never fires. The same holds for the first two `Overlap` rows, where `MaxHolds` is 0.

## Findings

All found on 2026-12-18, before the code; the decisions are logged on
[SE-2837](https://tasks.cometworks.se/tasks/SE-2837). The Registry's half of each is a self-test section of
[SE-2850](https://tasks.cometworks.se/tasks/SE-2850) (findings 1 and 6: `unit-query-probes`, `unit-answer-*`; 2:
`unit-reassign`; 4: the repeated grant, probe, decision and start in `unit-grant`, `unit-query-probes`,
`unit-decision-handled`, `unit-started`) and the node's guards are in `GhostGridsChecks` (finding 5). The rig cases
are `Test/flip_scenario.py` (P2-UNIT-FLIP, [SE-2852](https://tasks.cometworks.se/tasks/SE-2852)): finding 1 is
`cut-after-stop` (the probe's "not started" binds the target, the owner resumes) and `cut-before-started`; findings 2
and 3 are `kill-target` and `kill-after-t` (resume from the newest copy); finding 4 is `late-ack` and `cut-before-t` (the
grant is given back) and `kill-presync`; finding 5 is `two-flips` with the Registry's answers delayed. `next-grant`
checks the guard of `Query` (SE-3444), and `shadow-leftover` and the self-test `unit-query-outdated` the one of
`RegOnQuery` (SE-3446).

1. **Two owners after a recovery (S1), either reading of the plan.**
   - The Registry names the grant's target (`PlanGrantee`): the ack is late, so the source keeps the
     group at T. The target times out without an end marker and asks. The Registry names it and it
     starts from its shadow while the source simulates on.
   - The Registry names its row's owner (`PlanRow`): the end marker reaches the target, which
     starts. The source asks before "started" arrives, and the Registry gives the group back to it.

   Decision 1: the Registry asks the grant's target and its answer binds it. "Started" commits the
   grant. "Not started" is a promise never to start at that grant, so a late end marker is dropped,
   and the source resumes at a new epoch. A target that cannot be reached keeps the group frozen
   until it answers or its lease lapses.
2. **Rollback past a flip (S4).** The target starts and crashes before its first auto-save. The
   source drops its final state when it hears of the start (`DropAtStart`), or still holds it while
   the Registry gives the group to a third node (`AnyNodeOnLoss`). Either way the group restarts
   from an auto-save from before the flip. Decision 2: after T the source writes its final state as
   the group's auto-save, asynchronously, and drops its copy only once that is written. A lost
   owner's group goes to the owner before the last flip if that node is not lost. Each half alone
   still fails.
3. **Resume from the wrong copy (S4, `ResumeOwnCopy`).** The source gets the group back after the
   target started, auto-saved and was lost, and resumes from its older final state. Decision 3: a
   node the Registry names starts from the newest of its own copy, its shadow and the auto-save.
4. **Groups that never settle (L1, L3).** Without decision 4: a lost grant leaves it pending
   forever; a lost probe leaves the group frozen; a lost "started" keeps the grant pending
   although the target simulates; a source lost while its grant was pending, then given back, is
   never replaced.
5. **A stale decision restarts a stopped source (S1, found with two grants).** The target of a
   first grant is lost and the Registry tells the source it keeps the group. Before that message
   arrives the source takes a second grant and stops at T. The old message then restarts it, and
   the end marker makes the second target an owner too. Rule: a node ignores a decision that names
   it at an epoch not newer than the grant it has taken (`OnDecision`).
6. **A grant target without a shadow passes over the previous owner (S4, found with two grants).**
   The new owner is lost right after a flip while its next grant is pending. The target of that
   grant has no shadow yet and would load an auto-save from before the first flip, while the owner
   before that flip still holds the final state. Rule: the target tells the Registry in its probe
   answer whether it holds a shadow. Without one the grant ends and the lost-owner rule of
   decision 2 applies (`RegOnAnswer`, `RegReassign`).

7. **A parked owner promises never to start at the epoch it owns (S3, found with `RegKeep`, SE-2969).** A flip
   commits and a probe from an earlier `RegWithdraw` of that grant is still on the wire. The new owner parks for
   an unload, the late probe arrives, and a parked node answered "not started", which is a promise never to start
   at that epoch. Placement withdraws the unload, the offer is refused, and the owner thaws at the epoch it
   promised to give up. Before `RegKeep`, a refused offer after a flip needed a second grant, which no
   `OfflineUnits` configuration has. Rule: an owner that started at the grant and has parked since still answers
   "started" (`OnProbe`). The code meets this only when a heartbeat answer arrives after a later one; the rule is in
   `UnitNodeState.OnProbe`, checked by `GhostGridsChecks`.

8. **A shadow outlives a grant that was given back (L5, `ShadowKept`, SE-2849).** `Abandon` leaves the row at its
   epoch, and the target of a second grant has seen that epoch: it ignores the answer to its query and stays a shadow
   until a later grant or decision. In the game the unit was deleted meanwhile and its ghost stayed for good. Rule:
   the Registry answers a reported shadow of a grant that is no longer pending with that grant's epoch
   (`RegGrantOver`). A new owner epoch at the give-back would end it too, but the owner would then resume a unit whose
   grids a player had just deleted.

Findings 5 and 6 refine decisions 1 to 3 and were not asked separately.

**SE-2943, the region preference (not modeled separately).** `RegReassign` picks among the previous
owner and every other node already, so the model needs no change: a pick that passes over a live
previous owner is `AnyNodeOnLoss`. That run violates S4 with `SaveAtStop` on. A flip across regions
whose target is lost before the source's final-state save is written restarts the unit in the
target's region from an auto-save from before the flip, while the source in the other region still
holds the final state. Decision 2 holds only when the previous owner comes first whatever its
region; the region order is safe for the other candidates. The first region rule took the previous
owner only within the lost owner's region, which is that run. `UnitOwnership.ReassignTarget` now
takes the previous owner first whatever its region, and only while it is Active at the same epoch
and not retiring ([NodeLifecycle U-F2](../NodeLifecycle/README.md#unit-mode-se-2943)), then the
region's nodes, then the rest of the cluster. Self-test `unit-control-reassign`.

## UnitLifecycle

`UnitLifecycle.tla` checks how the set of units follows the grids once every grid is a unit
([SE-2939](https://tasks.cometworks.se/tasks/SE-2939)). `GhostFlip.tla` checks who simulates one unit; this module
checks which unit each grid belongs to. A node creates a unit for a new grid, merges the units whose grids dock
(connector, merge block, landing gear, rotor or piston: in the model, a link between two components), splits off
a unit when a group comes apart, and ends the row of a unit whose last grid is gone. Flip, node loss with the
reassignment of the node's units, and resume from the auto-save are single steps, because the regroup has to stay
safe against them.

A unit's id is its root grid's id. A node keeps a label per grid it simulates: the unit the grid belongs to, 0 for a
new grid. A connected component belongs to the unit whose root is in it, the lowest one when there are several (a
merge), else to a new unit named after its lowest grid.

### Code

| Model | Code |
| --- | --- |
| `world`, `Build`, `Link`, `Unlink`, `Close` | The game: `MyCubeGridGroups.Static.Physical`, grids added and closed. `GhostGrids.OnEntityAdd` marks a new grid (`UnitService.MarkNew`) |
| `label`, `view`, `held` | `UnitService.UnitGridIds` and `GridsByUnit`, `UnitNodeState`'s epoch, `GhostGrids.Held` |
| `rest`, `close`, `Land`, `Lift`, `Depart`, `Edge`, `Group` | `GhostGrids.RestJoin` and `UnitRegroupPlanner.RestLinked`: grids at rest within `unit.restJoinMeters`, grids of one unit within `unit.restLeaveMeters` |
| `Regroup` | `GhostGrids.Regroup` (node, plan from `UnitRegroupPlanner.Make`) and `UnitOwnership.RegroupUnits` (Registry, `POST /registry/units/regroup`) |
| `AnswerLost`, `out`, `Answered`, the `ResendRegroup` switch | SE-3102: the Registry took the regroup and the answer is lost (a timeout). `GhostGrids.PostRegroup` sends the same request until it is answered. `RegroupUnits` finds a part with the stamp it holds, or an ended unit in `UnitsEnded`, and answers it as done; `ApplyRegroup` then follows the old plan. The model has only the repeat after an applied request, no refusal of it: a grant between the two is covered by the self-test `unit-regroup-merge` |
| `OutUnits` | `GhostGrids.Regrouping`: no auto-save, park, flip or `Resume` of these units while the answer is out |
| `HearOwner` | The heartbeat names the node the owner of a unit whose regroup it has no answer for: `UnitNodeState` turns `Sim` |
| `Holding(n)`, the `HoldToEnd` switch | The holding set in `GhostGrids.Regroup`: owned units with `Held` at the row's epoch |
| `AutoSave` | `GhostGrids.WriteUnitSave`; a save of an ended unit is refused with 410 (`UnitEndedException`) |
| `Resume` and the `HeldGuard` switch | `GhostGrids.ReconcileUnit` returns when `Held[unit]` is the row's epoch |
| `next` (the epoch after an end) | `RegistryState.UnitsEnded`, used by `NewUnitRow` |
| `wrote` | `UnitSave.Node` and `UnitSave.Epoch` of the unit's newest save |
| `EndBlocked`, `EndRefused`, the `EndGuard` switch | The end guard in `UnitOwnership.RegroupUnits`: an end with no `from` naming the unit, while the newest save is another node's or an older epoch's, refuses the request (409) and takes the unit offline from that save (`OfflineFromSave`); a later load resumes it |
| `lost`, the `CloseWitness` switch, `NoEndRefused` | SE-2994: `GhostGrids.GameClosed`, filled by `OnGridMarkedForClose` for every close of a unit's grid outside `ClusterCloseScope` and cleared by `WatchCloses` when a grid of that id is added. `UnitRegroupPlanner.ClosedByGame` marks an ended unit whose counted grids the game all closed, `SendRegroup` sends it as `Closed` and the end guard in `RegroupUnits` takes it. The model keeps the complement: `lost[n]` holds the units that lost a grid on `n` without a close by the game (`Drop`, a reconcile's close). The code has both: the per-grid record `GameClosed` and the per-unit mark `GhostGrids.LostUnseen`, set by `NoteLost` when `ReconcileUnit` drops a counted grid from the labels unseen and by `ForgetCloses` when a load builds fewer grids than its save holds, cleared by a save the Registry took, outdated by a new epoch. The model has no per-grid record, so it cannot express a stale one (a close recorded for a grid id that the node later counts again without adding the grid, as when a load fails to build it): `ForgetCloses` and the ghost test in `OnGridMarkedForClose` cover that in code only. The save kept at such an end (`KeepEndedSave`, `RestoreEndedUnit`) is an operator's tool and not modeled |
| `Drop` | A defect, bounded by `MaxDrops`: the node loses a unit's grids without a close before its first save of it (dd0ecf0c's stale reconcile role, `UnitNodeState.ReconcileLater`) |
| `queued`, `QueueReconcile` | `UnitService.Reconcile`, after every heartbeat answer: `UnitNodeState.ReconcileLater` posted to the game thread for each unit the node has a state of |
| `RunReconcile` and the `ReconcileGuard` switch | `GhostGrids.ReconcileUnit` for a node that doesn't own the unit: `UnitService.StateOf` answers ghost for a unit the node forgot (`UnitService.Forget`, from `GhostGrids.ApplyRegroup`), and `UnitNodeState.ClosesGrids(role, unit, countedIn)` closes the live root grid only while `UnitService.UnitOf` counts it in that unit or in none |
| `Flip`'s guard, the `StopGuard` switch | `GhostGrids.NeedsRegroup`, asked in `TickFlip` before the announcement and at T. It looks at docked grids (`MyCubeGridGroups.Static.Physical`) and at a regroup on its way. The model's guard also holds back a unit with an unlocked ship resting on it; in the code such a ship can stay behind as a unit of its own until a pass joins the two |
| `Unload`, `Load` | The unload and the load of a unit, one step each, bounded by `MaxUnloads`; `GhostFlip.tla` has the messages |
| `Unload`'s guard, the `ParkGuard` switch | `GhostGrids.NeedsRegroup` with `takenIn`, asked in `ParkUnit` right before it takes the final state: docked grids that the unit pass takes in. A ship that only rests on the unit is no reason to wait |
| `Grant`, `Flip`, `GiveBack`, `Crash`, `Restart`, `RegReassign` | `GhostFlip.tla` has them in full |

### Properties

| Id | Property | Meaning |
| --- | --- | --- |
| U1 | `OneSim` | No grid is simulated by two live nodes |
| U2 | `OneHome` | No grid is in the auto-saves of two units, so a resume of either can't duplicate it |
| U3 | `NoLostGrid` | A grid that was saved once stays in the auto-save of a unit with a row until it is closed |
| U4 | `NoResurrect` | A closed grid comes back only with a crash (or a refused end) that rolls its unit back, never because its owner resumed a unit it held |
| U5 | `LabelOwned` | A node counts a grid only in a unit it owns at the row's epoch, except while the answer to its regroup is out |
| U6 | `RestTogether` | A unit pass puts grids that rest on each other into one unit, lock or no lock |
| U7 | `NoFlap` | A unit pass never splits grids of one unit that are still within the leave gap |
| U8 | `WholeFlip` | A flip never separates docked grids: each component of the source stays whole there or arrives whole |
| U9 | `WholeUnload` | An unload never separates docked grids: the whole component goes offline |

### Runs

Constants in the order nodes, grids, ops (build, link, unlink, land, lift, depart), closes, crashes, flips, drops;
`RestGroups`, `Hysteresis`, `EndGuard` and `ReconcileGuard` on and no reconcile queued (`MaxReconciles = 0`) unless
named. On msi (Linux, 20 cores) on 2026-12-20 with 4 workers and a 4 GB heap (`UnitsValidated` 3 workers), after the
end guard was added (SE-2943). The reconcile runs (SE-2965) are from sdx0 (Linux, 8 vCPUs) on 2026-12-22 with 4
workers and a 6 GB heap (`UnitsReconcileCrash` 8 workers and 8 GB); with `MaxReconciles = 0` the queue stays empty,
so the other runs explore the states they did before. The passing runs and the two `UnitsClose` runs are from ai2
(Linux, 32 cores) on 2026-12-22 with 4 workers and a 4 GB heap, after the close witness was added (SE-2994,
`CloseWitness` on unless named). They have fewer states than before: an end the guard used to refuse, with the
load that follows it, is now taken. With `CloseWitness = FALSE` `UnitsReconcile` has the 863,020 and 206,729
states it had before the change. The passing runs with counts and `UnitsLeftBehind` were run on 2027-01-02 (Linux, 16 cores, 6
workers, 8 GB heap) with `StopGuard`, which is on unless named. `UnitsValidated` and `UnitsCloseEnds` have the same
states without that switch in the module: the counts listed here before were out of date.
The `UnitsUnload` runs are from the same day, with 8 workers. `MaxUnloads` is 0 and `ParkGuard` on unless named, so the
other runs explore the states they did before.

| Configuration | Constants | Expectation | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- |
| `UnitsValidated` | 2, 3, 2, 1, 1, 1, 1 | U1 to U8 hold | 12,600,424, 3,800,861 | 188 s |
| `UnitsSaveLater` | 2, 3, 2, 1, 1, 1, 0; `AtomicRegroup = FALSE` | U3 violated | 5,573, 2,458 | 1 s |
| `UnitsSaveLaterHome` | same; `AtomicRegroup = FALSE` | U2 violated | 55,261, 18,910 | 2 s |
| `UnitsResumeClosed` | same; `HeldGuard = FALSE` | U4 violated | 831, 424 | 1 s |
| `UnitsEndUnheld` | same; `HoldToEnd = FALSE`, `EndGuard = FALSE` (the guard alone also refuses that end) | U3 violated | 2,968, 1,363 | 1 s |
| `UnitsEndUnsaved` | as `UnitsValidated`; `EndGuard = FALSE` | U3 violated | 7,246, 2,954 | 2 s |
| `UnitsCloseEnds` | 2, 3, 2, 1, 1, 1, 0 | U1 to U8 and `NoEndRefused` hold | 2,462,206, 735,102 | 40 s |
| `UnitsCloseRefused` | same; `CloseWitness = FALSE` | `NoEndRefused` violated | 2,877, 1,310 | 1 s |
| `UnitsReconcile` | 2, 3, 2, 1, 0, 1, 0; `MaxReconciles = 1` | U1 to U8 hold | 530,532, 121,046 | 13 s |
| `UnitsStaleReconcile` | same; `ReconcileGuard = FALSE` | U3 violated | 36,367, 10,622 | 1 s |
| `UnitsAnswerLost` | 2, 3, 2, 1, 0, 1, 0; `MaxLostAnswers = 1` | U1 to U8 hold | 639,699, 129,833 | 8 s |
| `UnitsAnswerReplanned` | same; `ResendRegroup = FALSE` | U3 violated | 5,552, 2,410 | 1 s |
| `UnitsRestIgnored` | 2, 3, 2, 1, 1, 1, 0; `RestGroups = FALSE` | U6 violated | 280, 159 | 1 s |
| `UnitsNoHysteresis` | same; `Hysteresis = FALSE` | U7 violated | 2,858, 1,296 | 1 s |
| `UnitsLeftBehind` | same; `StopGuard = FALSE` | U8 violated | 4,546, 1,964 | 1 s |
| `UnitsUnload` | 2, 3, 2, 1, 0, 1, 0; `MaxUnloads = 1` | U1 to U9 hold | 830,123, 233,576 | 11 s |
| `UnitsUnloadCrash` | 2, 3, 2, 1, 1, 0, 0; `MaxUnloads = 1` | U1 to U9 hold | 1,488,347, 481,215 | 21 s |
| `UnitsUnloadLeftBehind` | same; `ParkGuard = FALSE` | U9 violated | 1,679, 825 | 1 s |
| `UnitsReconcileCrash` (manual) | 2, 3, 2, 1, 1, 1, 0; `MaxReconciles = 1` | U1 to U8 hold | 15,183,365, 3,567,757 | 211 s |
| `UnitsAnswerLostCrash` (manual) | 2, 3, 2, 1, 1, 1, 0; `MaxLostAnswers = 1` | U1 to U8 hold | 10,476,287, 2,528,659 | 131 s |
| `UnitsValidatedThreeNodes` (manual) | 3, 3, 2, 1, 2, 2, 0 | U1 to U8 hold | not recorded | |
| `UnitsValidatedFour` (manual) | 2, 4, 3, 2, 1, 1, 0 | U1 to U8 hold | not recorded | |

### Findings

1. **A regroup saved part by part loses or duplicates grids (U2, U3).** When a node splits a unit and saves the
   new unit's auto-save after the Registry made its row, a crash in between leaves a grid in no save, or in the
   old unit's save and the new one's. Rule: the Registry applies a regroup as one request that carries the save
   of every unit it creates or changes, and ends rows in the same step.
2. **A node ends a unit that was just given to it (U3, found on the first run of `UnitsValidated`).** The
   Registry reassigns a lost node's unit; the new owner has not resumed it yet, so none of its grids are local,
   and the unit pass took it for a unit whose grids are all gone and ended its row with the saved grids. Rule: a
   node ends only units it holds at the row's epoch (`HoldToEnd`).
3. **A unit whose root grid closed is resumed again (U4).** The owner closes the root grid and its unit pass has
   not run yet; the reconcile saw a unit it owns with no live root and resumed it from the auto-save, bringing the
   closed grid back. Rule: a node never resumes a unit it already holds at this epoch (`HeldGuard`).
4. **A ship resting on a pad without a lock (Viktor's rule, U6 and U7).** With docks alone, a landed ship and its
   pad are two units that load separately, so the ship can get physics before the pad is there and fall through
   it. Grids at rest within the join gap form one group; `UnitsRestIgnored` shows a pass splitting them without
   that rule. Grouping by contact alone splits the unit as soon as the contact ends for a moment, and a unit loaded
   from its save would split on its first pass (`UnitsNoHysteresis`). Rule: grids of one unit stay together within
   the leave gap. The rule keeps no memory on the node; it reads the labels, so it holds across restarts and flips.
5. **A node ends a unit it never saved (U3, `UnitsEndUnsaved`, SE-2943).** A flip target's reconcile, queued while
   it was the shadow, ran after the end marker had started the unit and closed its grids (dd0ecf0c). Its next pass
   saw a held unit with no grids and ended the row, and with it the source's final save, the only copy of the
   ship. The model's `Drop` stands for any such loss. Rule: the Registry refuses an end that is no merge while the
   unit's newest save is another node's or an older epoch's, and takes the unit offline from that save
   (`EndGuard`). With the guard alone a grid really closed in that window (after the flip or load, before the new
   owner's first save) comes back with the unit, as after a crash, so `NoResurrect` allows it.
6. **A real end is refused (`UnitsCloseRefused`, SE-2994).** The Registry could not tell the loss from a close by
   the game, so a ship deleted, ground down or stored into the Hangar within about 5 s of its load or flip came
   back from the old save: with the Hangar it then existed twice. Rule: the node records the closes the game
   makes (every close outside `ClusterCloseScope`) and marks an end whose grids the game all closed; the guard
   takes that end (`CloseWitness`). A unit that lost a grid any other way is still refused (`UnitsValidated` with
   one `Drop`, `UnitsEndUnsaved` with the guard off).
7. **A late reconcile closes a docked ship (U3, `UnitsStaleReconcile`, SE-2965).** Every heartbeat answer queues a
   reconcile per unit, and the game thread reads the node's role when it runs it. A ship docks to a station and the
   unit pass merges the two: the ship's unit ends and the node forgets it. A reconcile queued for the ship's unit
   before that runs next. No state reads as a ghost, the grid with the unit's id is still simulated here, so the
   node closed it as "owned elsewhere", and the station unit's next save no longer held the ship. Seen once in
   `Test/unit_final_scenario.py`. A node that owned the ship's unit before a flip keeps a ghost state of it, so the
   same close waits for the ship when it comes back inside the station's unit. Rule: a node that doesn't own a unit
   closes the unit's root grid only while it counts that grid in the unit or in none (`ReconcileGuard`).

8. **A ship leaves while the answer to its docking is lost (U3, `UnitsAnswerReplanned`, SE-3102).** The Registry took
   the regroup: the ship's unit ended and the station's save holds the ship. The node got no answer, kept both units
   and planned again 5 s later. The ship had undocked, so the plan was empty: the node went on simulating a unit with
   no row, and the station's next save was without the ship. Rule: the node sends the same request until it is
   answered, and starts no other regroup and no save, flip or resume of its units until then (`ResendRegroup`).
   `P2-REGROUP-ANSWER` shows both. The opposite case, a unit made and the answer lost, breaks U2 in the model without
   the rule, as the model's `HearOwner` only names the owner. In the code the heartbeat's reconcile also counts the live
   grids in the unit, so the node recovers there by itself (the rig's `split` case passes without the fix).
9. **A grid that joins right before the stop stays behind (U8, `UnitsLeftBehind`).** The owner looked for docked grids
   outside the unit only before it announced T. One that docked later, such as the head of a rotor just built, stayed
   on the source as a unit of its own. Rule: the owner looks again at T and simulates on when it finds one
   (`StopGuard`); the unit pass takes the grid in and the next grant moves both. The case `joined-late` of
   `Test/flip_scenario.py` shows it.
10. **The same for an unload (U9, `UnitsUnloadLeftBehind`).** The owner parked the grids it counted, and a grid docked
    since the last unit pass stayed loaded. Rule: the owner looks for one right before it takes the final state and
    simulates on when it finds one (`ParkGuard`); the unit pass takes the grid in, and the repeated unload parks both.
    The case `unload-joined` of `Test/flip_scenario.py` shows it.

## FlipMail

`FlipMail.tla` checks what happens to programmable block messages (IGC) sent to a unit while it flips
([SE-2963](https://tasks.cometworks.se/tasks/SE-2963)). `GhostFlip.tla` decides who simulates the unit; this
module takes one flip from node A to node B, or its give-back to A, as given and follows the messages. One
addressed block, and one sending block that sends `N` messages in order from A, from B or from a third node.

Between the stop at T and the start on B no node runs the block's script. A holds what arrives for the block in
that window. When B has started the unit, A sends what it held to B and then its word that this was all. B keeps
the messages sent to the block since its start behind that word, so the script reads A's first. After a give-back
A delivers what it held to the block itself, once the script is made again.

A link between two nodes is a sequence, because a node's outbox posts one request per target at a time and the
receiver takes each operation id once, in the order of its stream. The model has no link loss and no node loss. A
post that fails loses its deliveries and the sender's journal says so, with or without a flip. A held message is in
memory only and is lost with the node, as a message in a listener's queue is.

### Code

| Model | Code |
| --- | --- |
| `phase`, `Stop`, `StartB`, `GiveBack` | `GhostGrids.StopUnitNow`, `StartFromShadow` and `Resume` from the stopped copy; `GhostFlip.tla` has them in full |
| `holdA` | `IgcDeliveryService.Hold.Queue` on the node that stopped the unit. Filled by `UnitStopped` (messages the script had not read), `HoldEnqueue` (the game's own dispatch to a listener of the stopped copy, from `MyMessageListenerPatch`), `HoldLocal` and `Route` |
| `LiveOnA`, `ready`, `Instantiate` | `IgcDeliveryService.Ready`: the block is simulated here and `MyProgrammableBlock.m_needsInstantiation` is clear |
| `released`, `Release` | `GhostGrids.TickFlips` calls `IgcDeliveryService.UnitReleased` once the end marker's answer says the target started the unit. It sends on what waits (`PumpHolds`) and then the word, a delivery tagged `ReleasedTag` on the same outbox |
| `PumpA` | `PumpHolds` on the old owner: for 30 s (`ForwardWindowMilliseconds`) a delivery that still arrives follows the unit |
| `GiveBack`, `PumpBack` | `Resume` calls `UnitReleased` with no target; `PumpHolds` delivers here when the block is `Ready` |
| `awaitB`, `freshB`, `queueB` | `Hold.Awaiting`, `Hold.Fresh` and `Hold.Queue` on the new owner, set up by `UnitArriving` from `StartFromShadow` |
| `Waits`, `RecvB`, `RecvAB`, `PumpB` | `IgcDeliveryService.Waits`, `Route` and `PumpHolds` on the new owner; `Route` clears `Awaiting` on the word |
| `Gate = FALSE` | The new owner without `Awaiting`: it delivers a new message as soon as the script is made |
| `dir`, `SwitchDir` | The sender node's endpoint directory (`IgcEndpointRegistryService`). The stopped owner keeps reporting the block until the target has started the unit (`GhostGrids.OwnedElsewhere`) |
| `toA`, `toB`, `ab` | `IgcDeliveryService.Outbox` per target node, `SendQueued` and `Deliver` |

A word that never arrives (an old owner on a build without it) is not modeled: `Awaiting` is a deadline
(`AwaitReleaseMilliseconds`), after which the new owner delivers what waits.

### Properties

| Id | Property | Meaning |
| --- | --- | --- |
| M1 | `Once` | The script receives no message twice |
| M2 | `InOrder` | The script receives a sender's messages in the order they were sent |
| M3 | `NoLoss` | Once nothing is on its way or waits on a node, the script has received every message |
| M4 | `Delivered` | Every message reaches the script, whether the target starts the unit or the flip is given back |

### Runs

`N` = 4 and the sender on any of the three nodes in every run. On a Linux test host on 2026-12-22 with 4 workers
and a 4 GB heap.

| Configuration | Constants | Expectation | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- |
| `MailValidated` | `Gate`, no `LateArrival` | M1 to M4 hold | 4,683, 1,944 | 1 s |
| `MailNoGate` | `Gate = FALSE` | M2 violated | 1,660, 877 | 1 s |
| `MailLateArrival` | `Gate`, `LateArrival` | M2 violated | 5,420, 2,366 | 1 s |

### Findings

1. **A new message overtakes the held ones (M2, `MailNoGate`).** Holding on the old owner alone is not enough. A
   block on the target node sends message 2 right after the target started the unit, and the target delivers it
   while message 1 is still on its way from the old owner. Rule: the new owner keeps new messages for the unit's
   blocks behind the old owner's word that it has sent all it held (`Gate`).
2. **A message on its way to the old owner when it lets go (M2, `MailLateArrival`,
   [SE-2972](https://tasks.cometworks.se/tasks/SE-2972)).** The message reaches the old owner after its word has
   left. It is still sent on, but the new owner may have delivered a later message of the same sender by then.
   Nothing is lost or doubled. Open; `LateArrival = FALSE` in `MailValidated` assumes this does not happen.

## OfflineCleanup

`OfflineCleanup.tla` extends `GhostFlip.tla` with the removal of an offline encounter unit (SE-2130): the Registry ends
the row of a unit that is offline, while the answer to its last owner's offer may still be on the wire or lost, and
while a player may call the unit up.

| Model | Code |
| --- | --- |
| `Remove` with `AtOnce` | `GatewayRegistry.CleanOfflineNpc` (`ClusterRegistry/OfflineNpcCleanup.cs`): the pick and `EndUnit` under one lock |
| `LetGoFirst` | The "just unloaded" reason of `StayReason`: `UnitRow.Tell` still has a decision for a node that isn't lost |
| `CleanNext` once the row ended | `OnUnitReport` and `LoadUnit` find no row and change nothing |

The model has one unit. That an encounter goes whole, and which units stay, is checked by the Registry's
`--self-test offline-npc-cleanup`.

| Property | Meaning |
| --- | --- |
| C1 `GoneIsGone` | No node simulates a removed unit or holds a parked copy of it |

S1 to S5 are checked too. Constants as in the table of `GhostFlip` (ticks, grants, attempts, losses, crashes):

| Run | Constants | Result | States generated, distinct | Time |
| --- | --- | --- | --- | --- |
| `CleanupValidated` | 1, 1, 1, 1, 0; 2 nodes, 1 unload | S1 to S5 and C1 hold | 34,561,123, 7,425,460 | 71 s |
| `CleanupLater` | same; `AtOnce = FALSE` | C1 violated: the unit is loaded between the pick and the end | 89,018, 26,097 | 1 s |
| `CleanupHeldCopy` | same; `LetGoFirst = FALSE` | C1 violated: the parked owner waits for an answer that never comes | 2,976, 1,177 | 1 s |
| `CleanupValidatedThreeNodes` (manual) | 1, 1, 1, 1, 0; 3 nodes, 1 unload | S1 to S5 and C1 hold | 100,579,279, 19,199,420 | 190 s |
| `CleanupValidatedTwoUnloads` (manual) | 0, 1, 1, 1, 0; 2 nodes, 2 unloads | S1 to S5 and C1 hold | 222,368,693, 46,311,540 | 358 s |
