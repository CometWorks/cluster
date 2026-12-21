# Trash removal during grid arrival

[SE-2961](https://tasks.cometworks.se/tasks/SE-2961) records a rotor base removed between its recovery slice and thaw. With units a grid that starts on a node reads as a lone grid until every partner it links to is there. A unit's own grids start in one frame, and in the rig their rotor link held before the first trash pass after a flip and a load, so the model's `start` is the case of a partner that arrives later. This model checks one in-bounds grid that would qualify for vanilla trash on its own. It allows a countdown to start before a transfer and finish at any later step.

| State or action | Code |
| --- | --- |
| `phase`, `Init`, `Advance` | A live grid enters recovery or handover, thaws and settles. A unit's grid can instead start on the node and settle, and a loose assembly can reach the end of detach grace and face removal. See [Node API](../../Docs/Gateway/NodeAPI.md) and `Shared/Cluster/CleanupGroup.cs`. |
| `marked`, `closed` | `MyCubeGrid.MarkedAsTrash` and `MarkedForClose`. The latter ends the run for this grid. |
| `loose`, `reconnect` | `CleanupGroup.Settling` starts the additional window at the first removal of a multi-block head. A retry leaves its deadline alone. |
| `frozen` | `ClusterControlServer.Freeze` registers the grid in `ClusterRuntime` during staged recovery or handover. `RestoreFrozen` releases it. |
| `grace` | `MySessionComponentTrashPatch.ProtectArrivals` covers the interval after the load. The model omits the overlap when an import already has grace while frozen. |
| `start`, `UnitGrace` | `GhostGrids.MaterializeNow` (a flip rebuilt from the shadow, a resume from a save or a parked state, a refused unload), `StartInPlace` (a flip in place) and `BuildLoose` add a unit's entities. `UnitGrace` is their `ProtectStart` call: `ProtectArrivals` for `unit.arrivalGraceSeconds`. A new entity has no trash mark. |
| `linked`, `debris` | After grace, `CleanupGroup.Single` sees a restored link or a standalone grid. Debris here has exhausted any loose-head timers. |
| `Sweep`, `Remove` | The prefixes on `UpdateTrash` and `RemoveGrid` call `CleanupGroup.CanTrash`. Refusing removal cancels the mark. Vanilla proximity normally prevents a fresh mark during grace. |

`Before.cfg` reproduces the unguarded close. `BeforeDisconnect.cfg` shows removal of the loose head on the first attempt. `BeforeUnits.cfg` keeps the `CleanupGroup` checks but leaves out `ProtectStart`, so a unit's grid that just started is removed before its links form. `Fixed.cfg` checks that the grid survives every protected phase and that debris can still be removed. The model abstracts physics and elapsed time. The Linux rig scenario `P2-TRASH-ARRIVAL` exercises the game methods and the loose-head timers, and `flip_scenario.py --cases trash-arrival,trash-debris` the start of a unit's grids after a flip and a load.
