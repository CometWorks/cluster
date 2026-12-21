# Planned simulation pause

Only planned World Authority and Gateway swaps request a pause. A node restart,
a forced rotation and an ordinary Gateway restart do not start a countdown or pause the fleet.

The Octahedron deploy script sends chat warnings 5, 3 and 1 minutes before each swap
and again when it starts. Every warning gives the expected duration and impact.
Players stay connected for a WA swap. A Gateway swap can return them to the menu
while the game reconnects. Both estimates say about a minute: a WA swap onto a
parked standby waits for its world load (67.7 s on Octahedron, 2026-12-16), and a
Gateway swap pauses for about 8 s but players take about 50 s to reconnect. Allow
two minutes for either. New builds need a rehearsal.
Direct API callers must arrange their own warnings. Test deployments send only the
start notice unless the operator sets `--warn-minutes`.

## Protocol

1. Check that the active nodes, WA and proposed replacement support
   `maintenance-pause`. Install the first compatible fleet with a stopped update.
   Wait for any node rotation or partition handover to finish before requesting a swap.
2. Persist `maintenance-pause.id` beside the Registry. Registration and heartbeat
   responses carry a pause ID. Each game thread skips native session updates at the next
   frame boundary. The control loop continues serving heartbeats, global commands,
   save capture and replication. The node control route `/cluster/node-state`
   reports `maintenanceId`, `simulationHeld` and `frame`.
3. Wait for every participating node to report the current ID: the WA, and every node that owns a partition, owns
   or is granted a unit or holds a living body (SE-2943; see [GhostGrids.md](../GhostGrids.md), "Maintenance pause"). A node reports it
   only once its unit writes are in the Registry, and the Gateway waits for its body moves under way. Only a new pulse
   from the game thread resets stall detection. A held game thread that waits out the
   command freeze on a global command pulses from that wait. The usual lease and fencing checks
   still apply. Freeze global commands and require fresh acknowledgments before
   replacing either process.
4. Follow the [WA](WorldAuthoritySwap.md) or [Gateway](GatewaySwap.md) save and
   handoff protocol. A new Gateway reads the marker before accepting connections.
   New phases use fresh IDs, so a delayed heartbeat cannot release the hold.
5. Verify the serving WA, live links and current pause acknowledgments. Thaw
   queued commands, remove the marker and clear the pause via heartbeat. Each
   node still needs a valid lease to simulate. Clients can finish reconnecting later.

## Failure behavior

The default and maximum preparation budget is 120 seconds. Before the old process
hands off, a failed swap can resume the existing healthy fleet. Once the WA has
closed, failover must establish a serving authority first. If the replacement
Gateway never starts, Quasar restores the old spec. A live replacement that has
not recovered its links keeps waiting. The timeout reports a problem and never
authorizes play under an unresolved authority. Investigate missing node heartbeats,
the WA's serving status and the Gateway links if the pause runs long.

The pause protects planned replacements. A simultaneous node crash still has the
[usual recovery limits](StateDurability.md). The pause stops native simulation.
Third-party plugins that use their own wall-clock timers can continue to run.
