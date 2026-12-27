# Drones a player keeps running

Placement unloads a unit nobody is near. A player can pick drones that stay loaded anyway
([SE-3262](https://tasks.cometworks.se/tasks/SE-3262)). This model checks the rule that decides which of them run and
where, for one player with four picks and two nodes: one drone always runs, up to three run while there is room.

| State or action | Code |
| --- | --- |
| `at` | the node a picked drone is loaded on, or `off`: `KeepUnit.Node` in `ClusterRegistry/UnitKeeper.cs` |
| `other`, `limit`, `online` | the load of everything else on a node, `unit.keepNode`, and whether the owner is connected |
| `World` | players and other units load a node, an administrator changes a limit, the owner comes or goes |
| `LoadLow` | `UnitKeeper.Plan`, the offline drones up to `unit.keepLow`: `LowTarget` |
| `Start` | the offline drones above it: `RoomFor` |
| `Squeeze` | a node out of room, or over a player's limit: a move to a node with room, else a pause |
| `Unload` | placement's rule for idle units, once nothing keeps the drone |

`Fixed.cfg` checks that a player never has more than the maximum, that the first drone is never paused while its owner is
online and loads whenever a node takes drones, that everything unloads after the log-off, that a full node ends up
with none but the drones that always run, and that the plan comes to rest once the world is quiet.

| Run | Leaves out | Fails |
| --- | --- | --- |
| `NoMargin.cfg` | the margin between the load at which a drone starts (85%) and the one at which a node pauses it | `Settles`: a drone starts and is paused in turn |
| `PauseAny.cfg` | the exception of the first drones from pausing | `LowStays` |
| `LimitFirst.cfg` | the precedence of the first drones over a node's limit | `LowRuns` |

Not modeled: the 60 s and 30 s timers, the simulation speed (it acts like the load), several players, players near a drone,
and the unload and grant themselves, which are in [GhostFlip](../GhostFlip/README.md). The self-test `unit-keeper` covers the
timers, several players and drones a player is near.

Run `Models/check.sh KeepRunning`. The guarded run has 2,471 distinct states.
