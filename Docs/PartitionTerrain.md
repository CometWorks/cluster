# Partition terrain experiment

[SE-2737](https://tasks.cometworks.se/tasks/SE-2737) asks whether a mining partition can keep its own terrain edits. A ship that leaves a mine must leave the tunnel behind. A node taking over the ship must see the tunnel before it runs physics.

Use disposable worlds only. The experiment depends on the test plugin and uses one simulation owner for the entire contact area. The ordinary cluster still uses the World Authority journal. Do not mix the two formats or point the experiment at a deployed world.

## Acceptance criteria

Require identical content, material and collision after a cold return. Both holders must persist the same group before the writer acknowledges it. A missing block, conflicting prefix or stale grant must stop recovery. Reject a write fence that allows a drill to pay out ore for a canceled cut.

Compare against the same source tree with the journal enabled. Investigate terrain pauses above 50 ms. A repeatable pause over 100 ms or a regression over 10% in p99 frame, freeze or wake time calls for revision. Keep 10 GiB of RAM free on each test host. Compare timings only for equivalent completed work and durability.

## What a player can see

On SE1 1.211.019, a node that loads edits only within 3 km of the player can stream an incomplete asteroid. For saved or edited asteroids, `MyVoxelReplicable.GetAABB` replaces each physical half-extent with `ViewDistance / √3 - SyncDistance`. The outer replication layer adds `SyncDistance` on each axis. With Octahedron's 15,000 m view and 3,000 m sync settings, the resulting cube reaches about 8,660 m from the rock's center along each axis. A player 8 km away on **both** X and Y is inside. At 8,720 m along X a 256 m rock's near face is inside, but its center is outside. Use the full replication cube for prefetch and include the closest point of large rocks for physical approach. A vanilla storage stream can include the entire edited rock.

Run `CLUSTER_EVICTION_CLIENT=1 python bench_voxel_eviction.py OUTPUT_DIR` under `Test` on an isolated bench. The [five positions](../Test/voxel_client_range.py) check delivery on both ends and compare the client's content and material with the writer's cut and its neighbors. An asteroid can exist on the client through procedural generation alone. The headless run cannot verify when the impostor disappears. That needs a rendered client to observe the first mesh and the transition on approach and return.

For planets, [VoxelRegionService](../Shared/Cluster/VoxelRegions/VoxelRegionService.cs) announces edits to participating clients by distance to each 16³ region's center. With the default settings here, changes at 3,000 m qualify. OctahedronMod retains applied edits through 3,500 m, then restores generated terrain. [P2-VOX-REGIONS](../Test/scenarios_voxel_regions.py) exercises this with a 200 m range, including departure, handover and reconnect. A client without the region handshake can receive the entire saved planet. A partial terrain store must be able to supply that snapshot before allowing vanilla joins.
