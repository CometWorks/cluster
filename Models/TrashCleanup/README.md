# Trash removal during grid arrival

[SE-2961](https://tasks.cometworks.se/tasks/SE-2961) records a rotor base removed between its recovery slice and thaw. This model checks one in-bounds grid that would qualify for vanilla trash on its own. It allows a countdown to start before a transfer and finish at any later step.

| State or action | Code |
| --- | --- |
| `phase`, `Init`, `Advance` | A live grid enters recovery or handover, thaws and settles. A loose assembly can instead reach the end of detach grace and face removal. See [Node API](../../Docs/Gateway/NodeAPI.md) and `Shared/Cluster/CleanupGroup.cs`. |
| `marked`, `closed` | `MyCubeGrid.MarkedAsTrash` and `MarkedForClose`. The latter ends the run for this grid. |
| `loose`, `reconnect` | `CleanupGroup.Settling` starts the additional window at the first removal of a multi-block head. A retry leaves its deadline alone. |
| `frozen` | `ClusterControlServer.Freeze` registers the grid in `ClusterRuntime` during staged recovery or handover. `RestoreFrozen` releases it. |
| `grace` | `MySessionComponentTrashPatch.ProtectArrivals` covers the interval after the load. The model omits the overlap when an import already has grace while frozen. |
| `linked`, `debris` | After grace, `CleanupGroup.Single` sees a restored link or a standalone grid. Debris here has exhausted any loose-head timers. |
| `Sweep`, `Remove` | The prefixes on `UpdateTrash` and `RemoveGrid` call `CleanupGroup.CanTrash`. Refusing removal cancels the mark. Vanilla proximity normally prevents a fresh mark during grace. |

`Before.cfg` reproduces the unguarded close. `BeforeDisconnect.cfg` shows removal of the loose head on the first attempt. `Fixed.cfg` checks that the grid survives both protected phases and that debris can still be removed. The model abstracts physics and elapsed time. The Linux rig scenario `P2-TRASH-ARRIVAL` exercises the game methods and the loose-head timers.
