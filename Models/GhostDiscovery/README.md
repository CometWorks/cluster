# Nearby grid discovery

A viewer can learn about a grid after the owner has loaded it, including when a player changes regions.
The visibility list has no authority to hand over a grid. Fetching a plain ghost leaves ownership unchanged
in [GhostFlip](../GhostFlip/README.md). This model checks what happens if a snapshot arrives late.

| Action | Implementation |
| --- | --- |
| Interest | `DirectGateway.NearbyGrids` selects simulated grids for each player's node. `GhostGrids.Discover` receives the latest list. |
| Start | `GhostGrids.FetchNearby` requests a snapshot only for a missing grid. |
| Flip | A shadow, a stopped grid or a local simulation takes priority. The ownership transitions are in GhostFlip. |
| Interest, another owner | SE-3007: `GhostViewPlanner.OnView` answers `Repoint` and `GhostGrids.Discover` keeps the ghost's entity, follows the new owner's feed and marks the ghost `Recheck` (`Keep`; `ghost.keepOnOwnerChange` off is `Keep = FALSE`, the drop and new discovery of before). |
| Start, recheck | `GhostGrids.FetchNearby` also requests the new owner's snapshot for a ghost marked `Recheck`. |
| Finish | The game thread checks the source again and checks for a local entity or shadow before installing the snapshot. For a recheck, `GhostGrids.Recheck` checks that the ghost is still the one that asked and still follows that source, then keeps the entity if it shows the snapshot's content (after the appliers) or builds it again from the snapshot. Either way the ghost then shows the new owner's content (`content`, `checked`). |
| (not modeled) | SE-2997: `GatewayRegistry.GridsGone` names the grids of units that ended with no grid left, and `GhostGrids.DropGone` drops a plain ghost of one. It removes a view and admits nothing: a shadow, a stopped grid or a local simulation of that id is left alone, as in Flip. A snapshot of an ended grid cannot arrive late, since its source no longer has the grid. |

The model tracks one outstanding fetch for one grid. A retired view can stay on screen during a short
gap between reports. `shown` represents admission of a new snapshot, independent of that display delay.
The model excludes rendering, transfer time and the order in which the viewer requests multiple grids.

`Compared` says that a ghost counted as compared shows the content of the node it follows, which is the node the
view names. `NoRecheck` keeps the old owner's content without the comparison and violates it.

Run `Models/check.sh GhostDiscovery --all`. Before SE-3007 the guarded case reached 38 distinct states on Linux.
Removing the role check violated LocalWins. Removing the source check violated CurrentSource.
TLC has not run on the SE-3007 version outside CI. A breadth-first walk of the same transitions in a script gave
50 distinct states for `Validated`, 38 for `ValidatedDrop`, and the violations `runs.txt` expects for the other three.
