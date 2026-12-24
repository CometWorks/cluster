# Planned maintenance

The Gateway writes a pause marker before asking any node to stop simulation. The game loop
acknowledges the request at a frame boundary. Only then can a swap close the old World
Authority or exit the Gateway. The marker survives either process exiting. A timeout alone
cannot clear it during recovery.

| Model | Implementation |
| --- | --- |
| `marker`, `phase` | `DirectGateway.PauseWorld`, `RenewPause`, `ReleaseWorld` in `ClusterRegistry/MaintenancePause.cs`. The file survives process loss. Each phase has a fresh acknowledgment ID. |
| `Pause(n)`, `held`, `ack` | `Shared/Cluster/MaintenancePause.BeforeFrame` and `Acknowledgment`, `ClusterRuntime.RegistrationHeartbeat`, `GatewayRegistry.ObservePause` and `AllPaused`. A node represents a participating slot. Only a ready frame acknowledges. |
| `content` | The slots `AllPaused` counts: the WA and every node that simulates something (`GatewayRegistry.WorkingNodes`): a unit it owns or is granted, a living body it holds (SE-2943; a body aboard a unit counts where the unit is, SE-3095). SE-2830: a regular node with none of them is not waited for. Until SE-2946 the code counted partition rows. |
| `Idle`, `Loading`, `Load(n)`, `loaded` | Regular slots that simulate nothing at the request, like a hot spare a rotation just restarted, and those of them still loading the world. `BeforeFrame` holds the first ready frame of a node that has the request. |
| `Claim(n)` | A node that `UncountedDuringPause` says the pause does not wait for gets no unit until it acknowledges: `GrantUnit` and `LoadUnit` refuse it (`RequireUnitTarget`, SE-2943, which also refuses a retiring node: `Retiring` in Models/NodeLifecycle, not modelled here), and placement stops during a pause (`DirectGateway.UnitControl`). Until SE-2946 the gate was in `GatewayRegistry.ClaimRecoveries`, which now answers nothing. |
| `Reassign(n)`, `SweepHolds`, `moved` | SE-2943: the lease sweep gives a lost owner's unit to another node (`UnitOwnership.ReconcileUnits`, `ReassignTarget`). `ReassignTarget` answers no node while the marker is set (`_maintenanceId`); the unit waits for the first sweep after the pause. A grant whose target is lost goes back to its owner, which moves nothing, and a probe's commit records where the unit already is; neither is modelled. `SweepHolds` FALSE is the code before. |
| `Settled`, `Write(n)`, `Land(n)`, `inflight`, `late` | SE-2943: a node's unit saves, regroups, far riders reports and unit loads run off the game thread (`GhostGrids.RegistryWrite`). `MaintenancePause.Acknowledgment` reports the pause only once none is on its way (`GhostGrids.RegistryWritesSettled`) and a heartbeat built while held, with the held unit and body reports, was answered (`Frozen`, `Answered`). The model folds that report into `inflight`. `Settled` FALSE is the code before SE-2943. |
| `Seed(n)` | Content a node takes before its first ready frame is not gated: the node got the pause ID with its registration, holds its first ready frame and is counted once it has the row. Until SE-2946 this was the startup claim `GatewayRegistry.ClaimPartition`. On units a node creates units and reports bodies from its frames, so nothing takes this path now; the model keeps it as an allowed step. |
| `Freeze` | `RunWorldAuthoritySwap` and `RunGatewaySwap` freeze global commands and call `RenewPause`, so every slot acknowledges again. |
| `Block(n)`, `blocked` | A plugin on a held game thread sends a global command. `GlobalStateChannel.WaitThroughFreeze` waits until the thaw. |
| `Stall(n)`, `drained` | `GatewayRegistry` stall detection drains a node whose game thread sends no new pulse. A blocked game thread still acknowledges from `MaintenancePause.WhileWaiting`, called from the wait. |
| `Cut`, `changed` | `RunWorldAuthoritySwap` closes the old WA or `RunGatewaySwap` hands off the Gateway. |
| `standby`, `Poll`, `StandbyDies`, `asked` | `WorldAuthoritySwap.StandbyAsked`: before `CloseNode`, `RunWorldAuthoritySwap` waits up to `StandbyAskTimeout` (3 s) for a `StandbyPoll` newer than the one before the freeze, else aborts. |
| `Crash`, `Boot`, `up` | `ResumeGatewaySwap` restores the marker, starts frozen and requires fresh reports. |
| `Promote`, `serving` | The replacement WA restores the replicated Final, replays its journal and reports Serving. |
| `Finish`, `Resume(n)` | An abort before the change, or `ReadyToResume` after recovery. The Gateway thaws commands, deletes the marker and clears the hold through heartbeats. |

`TypeOK` holds the variables' types. `Barrier` checks that every counted slot that runs frames has stopped
before replacement. Without the gate in `Claim` it fails in `Idle` and `IdleGateway`: a node the pause did not wait
for takes content after the cut and simulates it.
`NoStallDrain` requires that a game thread blocked on a frozen command can still acknowledge: without
`WhileWaiting` the model violated it, as the first mixed bench did when it drained both nodes. `NoBlindCut`
forbids closing the old WA for a standby that died before it polled after the freeze: without the poll check
the model violated it, as the fault drill `DRILL-PROMOTE-FAIL` did when it held the world with no authority
for 2.5 min. A standby that dies after its last poll and before the close is a window no check closes. Both
fixes came in the pull request that added this model, so neither has a constant or an unfixed configuration.
`SafeRelease` requires a live Gateway and serving WA. `Fresh` disallows an acknowledgment from a running
slot. `EventuallyResumes` assumes the Gateway eventually stays up, promotion succeeds and healthy
participants keep exchanging heartbeats. The model abstracts the WA slot as held while its process is
replaced. It omits network timing and storage errors, and models a stalled thread only as one that stops
acknowledging.
Flips into an idle slot are left out: the unit control loop places, drains and moves nothing while the marker is
set, and a held slot starts none. The Gateway's own body moves (`DirectGateway.BeginBodyMove`, `ReadyToResume`) are
left out too: none starts while the marker is set, and the barrier waits for those under way. A body alone that leaves
a retiring node, live or as the Registry's save of it, is one of them (`SendBodyAlone`, `MoveBodyAlone`; self-test
`retiring-offline-body`).
`NoMoveBehindBarrier` says no unit changes owner while the marker is set, so the swap hands over, and a backup
takes, the rows the held slots simulate. `ReassignDuringPause` (`SweepHolds` FALSE) expects TLC to violate it: the
sweep gave a lost owner's unit to a slot that had acknowledged, which the `Claim` gate alone allows.
`NoLateWrite` says no write of a slot reaches the Registry after the slot acknowledged. `LateWrite` (`Settled`
FALSE) expects TLC to violate it: a save sent in the last frame before the hold landed after the acknowledgment. The Registry self-test covers stale reports, stall detection and the idle-slot rule with a simulated
clock.
NodeLifecycle covers leases, WaLedger covers command replay and OnlineRoll covers revisions.

`SpareLoadsFirst` says the replacement happens only after every slot that was loading at the request has
finished. `SpareCut` expects TLC to violate it, so it fails if the pause waits for an idle slot's world load again.
With the barrier counting every slot, as before SE-2830, TLC finds no such violation.

Run `Models/check.sh Maintenance --all`. On Linux (2026-12-21) all nine runs ended as expected with three
participants: Gateway 380 distinct states, Authority 1230, Spare 2916, SpareGateway 858, Idle 2772,
IdleGateway 804, and SpareCut, LateWrite and ReassignDuringPause find their violations within a few hundred.
