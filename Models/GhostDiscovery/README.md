# Nearby grid discovery

A viewer can learn about a grid after the owner has loaded it, including when a player changes regions.
The visibility list has no authority to hand over a grid. Fetching a plain ghost leaves ownership unchanged
in [GhostFlip](../GhostFlip/README.md). This model checks what happens if a snapshot arrives late.

| Action | Implementation |
| --- | --- |
| World | A player comes or goes, the grid changes its owner, or a node falls silent, comes back or is declared dead. `DirectGateway.NearbyGrids` selects simulated grids for each player's node, and for the node a body alone is about to be sent to (SE-3398, `BodiesToCome`). `GhostGrids.Discover` receives the latest list. A silent owner's grids stay in it until the Registry holds the node for dead (SE-3007, `DirectGateway.DiscoverGrids`). |
| Start | `GhostGrids.FetchNearby` requests a snapshot only for a missing grid, and none from a silent node. |
| Flip | A shadow, a stopped grid or a local simulation takes priority. The ownership transitions are in GhostFlip. |
| Finish | The game thread checks the source again and checks for a local entity or shadow before installing the snapshot. |
| (not modeled) | SE-2997: `GatewayRegistry.GridsGone` names the grids of units that ended with no grid left, and (SE-2849) those the node asked about because their ghosts got no feed (`GhostGrids.AskSilent`) and that are in no unit or in one offline for a minute (SE-3169), and `GhostGrids.DropGone` drops a plain ghost of one. It removes a view and admits nothing: a shadow, a stopped grid or a local simulation of that id is left alone, as in Flip. A snapshot of an ended grid cannot arrive late, since its source no longer has the grid. |
| (not modeled) | SE-3336: the Registry also names the owner of a silent ghost's grid (`GatewayRegistry.SourcesOf`), and `GhostGrids.TakeSources` lets a plain ghost outside the list follow it. It changes where the view is fed from and admits nothing. A grid in the list keeps the source `Discover` gave it. |

When nobody is near, `World` may keep the view: `GhostGrids.LeaseOver` does so for a static grid for
`ghost.staticLeaseSeconds` (SE-3252). Its owner can change meanwhile. The next list that has the grid then names another
source, and `GhostGrids.Discover` drops the view. The times, the block limit and the check that the source still
answers for the grid are not modeled, they only drop it earlier.

The model tracks one outstanding fetch for one grid. A retired view can stay on screen during a short
gap between reports. `shown` represents admission of a new snapshot, independent of that display delay.
The model excludes rendering, transfer time and the order in which the viewer requests multiple grids.

Run `Models/check.sh GhostDiscovery --all`. On Linux the guarded case reached 444 distinct states.
Removing the role check violated LocalWins. Removing the source check violated CurrentSource.
Leaving a silent node's grids out of the list, as before SE-3007, violated SilentStays.
