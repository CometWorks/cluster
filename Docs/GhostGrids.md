# Ghost grids

SE-2849, the prototype of SE-2837's unit ownership. A ghost is a copy of a grid that another node simulates. The node
that shows the ghost never simulates it: it builds the grid from the source's builder, keeps its physics out of Havok,
gives neither the grid nor its blocks any updates, never saves it and never counts it as a partition member. Each frame
it puts the ghost where the source's last movement record says the grid is now, and the game's replication shows the
ghost to that node's clients like any other grid.

This PR has no ownership change and no discovery: which grids a node ghosts is asked for by hand with
`POST /cluster/ghost-watch`. Ownership, pre-sync and the announced flip are SE-2850 to SE-2852; the GhostFlip model
(`Models/GhostFlip`) holds their requirements.

## Unit ownership

A unit is a connected grid group, the thing one node simulates once units take the place of partitions. The Registry
keeps an owner row per unit (`ClusterRegistry/UnitOwnership.cs`, SE-2850): the owner and its unit epoch, the owner
before the last flip, and at most one pending grant to a target node. It talks to the nodes only in the heartbeat. A
node reports each unit it holds anything of (its role and epoch, the decisions it has handled, a query, a grant it
gives back, a probe answer), and the answer carries what the Registry owes it: who owns a unit at which epoch, the
pending grant to its owner, and the probe to the grant's target. Each is repeated until it is handled, so a lost
heartbeat loses nothing.

- A grant is a permission for one handover. The owner takes it once and gives it back after its announcements went
  unanswered; the target's report of simulating at the grant's epoch commits it.
- While a grant is pending and a node asks who owns the unit, the Registry probes the target, and its answer binds it:
  started commits the grant, not started is a promise never to start at it and the owner resumes at a new epoch.
- A lost owner's unit goes to the owner before the last flip, which still holds or has saved the final state, else to
  the live node with the fewest units. A grant target takes a lost owner's unit only if it holds a shadow.
- `Shared/Cluster/UnitNodeState.cs` is the node's side: it ignores a decision that is not newer than one it acted on,
  or that names it from before a grant it has taken.

Nothing creates unit rows yet outside the self-tests; partitions still decide what a node simulates until the flip
(SE-2852) uses the rows. The Registry stays the only decider: unlike the region delegation of SE-2300, a flip needs no
round trip to it at the moment of the handover, because the grant is prepared during pre-sync and the target's start
commits it afterwards.

## How it works

Code: `Shared/Cluster/GhostGrids.cs` (service), `GhostPose.cs` (movement record and prediction), `GhostShell.cs`
(outer shell), `Shared/Patches/GhostGridPatches.cs`.

1. **Watch.** The viewer fetches `GET /cluster/ghost-snapshot?grid=&detail=` from the source: the grid's builder
   (with its subgrids), gzip'd. Shell detail keeps only the blocks that touch open space outside the grid.
2. **Install.** The viewer builds the grid with fresh entity ids, no names, nothing destructible or editable and no
   pilot, disables the physics of the grid and its children before `MyEntities.Add`, and marks it `Save = false`. The
   orchestrator patches keep the grid and its blocks out of every update list. The body still exists, so the client sees
   the same pivot (centre of mass) a real grid has.
3. **Subscribe.** Every 3 s the viewer posts the grids it ghosts to each source (`POST /cluster/ghost-subscribe`). A
   subscription lapses after `ghost.leaseSeconds`.
4. **Feed.** Each frame the source measures every subscribed grid: centre of mass, rotation, linear and angular
   velocity, the linear acceleration that its thrust and gravity give (thrust over the physical group's mass), and the
   angular acceleration (measured, smoothed). It sends a 116-byte record when the viewer's prediction from the last
   record would be more than `ghost.feedErrorCm` or `ghost.feedErrorMilliradians` off, when the acceleration changed
   by more than `ghost.feedAccelDeltaCm` per s², when the grid came to rest or started to move, or after
   `ghost.feedMaxMs`. Records for one viewer go out in one `POST /cluster/ghost-feed` a frame.
5. **Predict.** The viewer extrapolates the last record: constant acceleration up to the world's speed cap, then
   coasting, and the rotation turned by ω t + ½ α t². Every replication snapshot of a moving ghost carries the pose and
   velocities predicted for the moment it is written, so clients see the prediction itself and extrapolate between
   snapshots as they do for a real grid. The ghost entity on the node only has to be near that pose for what happens on
   the node, so it is moved every `ghost.poseFrames` frames (`ghost.shellPoseFrames` for a shell): moving a grid
   cascades through all its blocks and is most of a moving ghost's cost. A record older than
   `ghost.maxExtrapolationMs` is held where it ends. A ghost at rest is placed once and left alone.
6. **Detail.** With `detail=auto` (the default) the viewer builds the shell, and the full grid once an online player on
   this node comes within `ghost.weaponRangeMeters` (10 % hysteresis going back). The switch rebuilds the ghost from a
   new snapshot without a gap.

The ghost routes travel the peer channel `N12` (`ClusterNet.ChannelOf`), on the same node control endpoints
cross-node IGC uses.

## Configuration

Runtime knobs of `PUT /admin/v1/handover-config`, defaults in `ClusterConfig.cs`:

| Key | Default | Meaning |
| --- | --- | --- |
| `ghost.feedErrorCm` | 20 | a record goes out once the viewer's prediction is this far off |
| `ghost.feedErrorMilliradians` | 5 | the same for the rotation |
| `ghost.feedAccelDeltaCm` | 50 | a record goes out when the acceleration changes by this much (cm/s²) |
| `ghost.feedMinMs` | 50 | at most one record per grid this often, except for the rest/moving switch |
| `ghost.feedMaxMs` | 2000 | at least one record per grid this often |
| `ghost.leaseSeconds` | 10 | a subscription without a renewal lapses after this |
| `ghost.maxExtrapolationMs` | 3000 | the viewer stops extrapolating a record this old |
| `ghost.poseFrames` | 3 | a full ghost entity is moved every N frames (its clients get every snapshot's predicted pose) |
| `ghost.shellPoseFrames` | 15 | the same for a shell ghost |
| `ghost.childrenEvery` | 6 | a moving ghost's blocks that keep their own world matrix are moved every Nth pose move (each move when it comes to rest) |
| `ghost.weaponRangeMeters` | 2000 | `auto` detail builds the full grid within this range of a player |
| `ghost.testDelayMs`, `ghost.testJitterMs` | 0 | tests: hold each received feed batch back this long, normally distributed |
| `ghost.sampleGrid` | 0 | tests: record the true (source) and ghost (viewer) position of this source grid every frame |

## Routes

| Route | Side | |
| --- | --- | --- |
| `POST /cluster/ghost-watch?source=node&grid=id[&detail=auto\|full\|shell]` | viewer, operator | ghost a grid of another node: `{grid, ghost, detail, blocks, snapshotBytes}` |
| `DELETE /cluster/ghost-watch[?grid=id]` | viewer, operator | drop one ghost, or all of them |
| `GET /cluster/ghosts[?reset=true][&samples=true]` | both | the ghosts, the subscribers, and counters since the last reset: `receiverUs`, `sourceUs` (game-thread time of each side), feed bytes, posts and records in and out, snapshot bytes, placements, rebuilds; `samples` adds `ghostSamples`/`truthSamples` of `ghost.sampleGrid` |
| `GET /cluster/ghost-snapshot?grid=&detail=` | source, peer | the grid's gzip'd builder |
| `POST /cluster/ghost-subscribe?node=` | source, peer | body: comma-separated grid ids this node ghosts |
| `POST /cluster/ghost-feed?source=` | viewer, peer | a batch of movement records |

## Cost bench

`Test/ghost_cost_scenario.py` (P2-GHOST-COST) measures what a ghost costs the node that shows it against the same grid
simulated there for real, for a small ship, a large ship and a station, at rest and moving, and the ghost's position
error at EU and cross-region link delays. The results are in note
[SE-2856](https://tasks.cometworks.se/tasks/SE-2856).

`Test/ghost_profile.py` (P2-GHOST-PROFILE) answers where that time goes: it takes CPU traces (dotnet-trace) of the
node with no grids, with resting ghosts and with the same grids simulated there. The first traces found that most of
an idle ghost's frame time went to once-a-second scans of every grid that took the ghosts for local grids: the
character registry's seat walk, the trash component and the IGC endpoint and antenna graph captures. Ghosts are
skipped there now. What remains is mostly replication, which the clients need, and the T-0266 Havok body audit, which
walks every Havok handle once a second, real or ghost.

## Limits of the prototype

- Nothing decides which grids to ghost; the bench and operators ask for each one.
- Between moves the ghost entity on its node lags the predicted pose by up to `ghost.poseFrames` frames of motion
  (5 m at 100 m/s with the defaults), which matters for whatever touches it on the node, not for the clients.
- A ghost doesn't react to anything on its node: weapons pass through it (SE-2853), and it can't be docked to,
  boarded or ground.
- Block changes on the source after the snapshot don't reach the ghost until a detail switch rebuilds it.
- Characters, floating objects and voxels are never ghosted.
