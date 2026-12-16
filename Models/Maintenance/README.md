# Planned maintenance

The Gateway writes a pause marker before asking any node to stop simulation. The game loop
acknowledges the request at a frame boundary. Only then can a swap close the old World
Authority or exit the Gateway. The marker survives either process exiting. A timeout alone
cannot clear it during recovery.

| Model | Implementation |
| --- | --- |
| `marker`, `phase` | `DirectGateway.PauseWorld`, `RenewPause`, `ReleaseWorld` in `ClusterRegistry/MaintenancePause.cs`. The file survives process loss. Each phase has a fresh acknowledgment ID. |
| `Pause(n)`, `held`, `ack` | `Shared/Cluster/MaintenancePause.BeforeFrame`, `ClusterRuntime.RegistrationHeartbeat`, `GatewayRegistry.ObservePause` and `AllPaused`. A node represents a participating slot. |
| `Freeze` | `RunWorldAuthoritySwap` and `RunGatewaySwap` freeze global commands and call `RenewPause`, so every slot acknowledges again. |
| `Block(n)`, `blocked` | A plugin on a held game thread sends a global command. `GlobalStateChannel.WaitThroughFreeze` waits until the thaw. |
| `Stall(n)`, `drained` | `GatewayRegistry` stall detection drains a node whose game thread sends no new pulse. `WaitAcks` is `MaintenancePause.WhileWaiting`, called from the wait. |
| `Cut`, `changed` | `RunWorldAuthoritySwap` closes the old WA or `RunGatewaySwap` hands off the Gateway. |
| `Crash`, `Boot`, `up` | `ResumeGatewaySwap` restores the marker, starts frozen and requires fresh reports. |
| `Promote`, `serving` | The replacement WA restores the replicated Final, replays its journal and reports Serving. |
| `Finish`, `Resume(n)` | An abort before the change, or `ReadyToResume` after recovery. The Gateway thaws commands, deletes the marker and clears the hold through heartbeats. |

`Barrier` checks that every slot has stopped before replacement. `NoStallDrain` requires that a
game thread blocked on a frozen command can still acknowledge. The `*Blocked.cfg` runs set
`WaitAcks` to FALSE and must violate it. The first mixed bench drained both nodes this way. `SafeRelease` requires
a live Gateway and serving WA. `Fresh` disallows an acknowledgment from a running slot.
`EventuallyResumes` assumes the Gateway eventually stays up, promotion succeeds and
healthy participants keep exchanging heartbeats. The model abstracts the WA slot as held
while its process is replaced. It omits network timing, stalled threads and storage errors.
The Registry self-test covers stale reports and stall detection with a simulated clock.
NodeLifecycle covers leases, WaLedger covers command replay and OnlineRoll covers revisions.

Run `Models/check.sh Maintenance --all`. On Linux both configurations passed with three
participants, 267 distinct states for Gateway and 339 for Authority, and both `*Blocked.cfg`
runs violated `NoStallDrain`.
