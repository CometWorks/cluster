# Grids in use stay loaded

A shipyard's queue moves on only while both the shipyard and its station are simulated. With nobody near, placement
unloaded the station and the queue stood still ([SE-3366](https://tasks.cometworks.se/tasks/SE-3366)). Now the World
Authority tells the Gateway which grids are in use, and those stay loaded or load. The model has one station with its
shipyard, two orders, two visits of a player and three failures.

| State or action | Code |
| --- | --- |
| `queue`, `ordered` | the entries of a shipyard's queue and the finished ships in its build space: `BuildBook` of the Octahedron plugin (CometWorks/worlds), in the World Authority's save |
| `given`, `GiveUp` | a queue that didn't change for `StuckHours` no longer counts: `ShipyardStaysLoaded.InUse` of the plugin |
| `held` | `DirectGateway._held` in `ClusterRegistry/UnitHold.cs`, in memory only |
| `Tell` | `KeepLoaded.Update` in `Shared/Cluster/KeepLoaded.cs` and `DirectGateway.HoldGrids` |
| `Lapse` | `DirectGateway.HoldLife` in `PlanHeld` |
| `Load`, `Unload` | `PlanHeld` and `DecideKept`, and placement's rule for idle units |
| `Work` | the station's node starts the next order, puts a finished ship into the Hangar and ends a turn |
| `NodeLost`, `GatewayRestart`, `WaLost` | a node dies or the cluster stops with the unit offline, the Gateway restarts, the World Authority goes down, for good or not |

| Property | Promise |
| --- | --- |
| `HeldStays` (S1) | a unit the Gateway holds isn't unloaded, unless something fails |
| `QueueEnds` (L1) | the queue is worked off after the last player has left, unless its entry can never finish or the World Authority is gone |
| `EndsOffline` (L2) | in the end nothing stays loaded, whatever happened |

| Run | Leaves out | Fails |
| --- | --- | --- |
| `Before.cfg` | the hold: the behavior before SE-3366 | `QueueEnds`: the station unloads and the order waits |
| `KeepsOnly.cfg` | loading an offline unit | `QueueEnds`: a node is lost, and the units stay offline |
| `NoLapse.cfg` | the end of the hold when the World Authority falls silent | `EndsOffline` |
| `NoBackstop.cfg` | the end of the hold for a queue that stands still | `EndsOffline`: an entry that never finishes |

Not modeled: the times, the node a unit loads on, moves between nodes (they don't unload it, see
[GhostFlip](../GhostFlip/README.md)), and the order of the queue.

Run `Models/check.sh KeepLoaded`. The guarded run has 3,354 distinct states.
