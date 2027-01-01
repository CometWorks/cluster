# Trash removal while a unit's grids start

[SE-2961](https://tasks.cometworks.se/tasks/SE-2961) records a rotor base removed between its partition recovery slice and thaw, before its rotor link formed again. With units a grid that starts on a node reads as a lone grid until every partner it links to is there. A unit's own grids start in one frame, and in the rig their rotor link held before the first trash pass after a flip and a load, so the model's `start` is the case of a partner that arrives later. This model checks one in-bounds grid that would qualify for vanilla trash on its own. A new entity has no trash mark, so a countdown can only start on the node that holds it.

| State or action | Code |
| --- | --- |
| `phase`, `Init`, `Advance` | A unit's grid starts on the node and settles. A loose assembly can instead reach the end of detach grace and face removal. See [Node API](../../Docs/Gateway/NodeAPI.md) and `Shared/Cluster/CleanupGroup.cs`. |
| `start`, `UnitGrace` | `GhostGrids.MaterializeNow` (a flip rebuilt from the shadow, a resume from a save or a parked state, a refused unload), `StartInPlace` (a flip in place) and `BuildLoose` add a unit's entities. `UnitGrace` is their `ProtectStart` call: `MySessionComponentTrashPatch.ProtectArrivals` for `unit.arrivalGraceSeconds`. |
| `marked`, `closed` | `MyCubeGrid.MarkedAsTrash` and `MarkedForClose`. The latter ends the run for this grid. |
| `loose`, `reconnect` | `CleanupGroup.Settling` starts the additional window at the first removal of a multi-block head. A retry leaves its deadline alone. |
| `Guard` | `CleanupGroup.CanTrash` refuses a grid in arrival grace and a loose head in its reconnect window. It also refuses a grid a server plugin says is in use (SE-1711), which the model leaves out: such a grid is never removed. |
| `linked`, `debris` | After the grace, `CleanupGroup.Single` sees a formed link or a standalone grid. Debris here has exhausted any loose-head timers. |
| `Sweep`, `Remove` | The prefixes on `UpdateTrash` and `RemoveGrid` call `CleanupGroup.CanTrash`. Refusing removal cancels the mark. Vanilla proximity (`IsCloseToPlayerOrCameraPrefix`) prevents a fresh mark during the grace. |

`Before.cfg` reproduces the unguarded close. `BeforeDisconnect.cfg` shows removal of the loose head on the first attempt. `BeforeUnits.cfg` keeps the `CleanupGroup` checks but leaves out `ProtectStart`, so a unit's grid that just started is removed before its links form. `Fixed.cfg` checks that the grid survives the start and the reconnect window and that debris can still be removed. The model abstracts physics and elapsed time. The Linux rig scenario `P2-TRASH-ARRIVAL` exercises the game methods and the loose-head timers, and `flip_scenario.py --cases trash-arrival,trash-debris` the start of a unit's grids after a flip and a load.

Before units (SE-2946) the model also covered a partition's frozen import and its grace after the thaw; the last commit with that part is the SE-2961 merge into `units-only-integration`.
