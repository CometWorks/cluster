# Partition terrain experiment

[SE-2737](https://tasks.cometworks.se/tasks/SE-2737) asks whether a mining partition can keep its own terrain edits. A ship that leaves a mine must leave the tunnel behind. A node taking over the ship must see the tunnel before it runs physics.

Use disposable worlds only. The experiment depends on the test plugin and uses one simulation owner for the entire contact area. The ordinary cluster still uses the World Authority journal. Do not mix the two formats or point the experiment at a deployed world.

## Decision

Keep the World Authority journal enabled. Two holders on separate hosts can preserve a tunnel in a controlled area. The experiment cannot guarantee that every change enters the manifest or that an interrupted drill and its inventory agree.

* The hand-drill cut path and a one-block ship drill each removed rock from all eight cells at a corner. Holding each request before dispatch kept storage unchanged until release. The hand path wrote 7³ samples on a worker and notified listeners about 5³. Reading only the notified range excludes the outer shell.
* A deliberate veto at the storage write left the terrain hash unchanged. The hand callback still reported 40,984 units of material. The ship collected 20,743.401472 inventory units, exactly what it collected on the successful control. The shipping build does not use this veto.
* On an EarthLike storage, a custom operation with notifications disabled changed one sample. Neither the ordinary write hook nor the notification ran. The second node still held its original sample after a separate ordinary write reached it. Covering the drill paths alone leaves an unobserved class of edits.

The next prerequisite is an engine-level way to defer or reject **every** writer before dispatch and award ore only against a durable edit. An alternative for a restricted world is to guarantee exclusive simulation of the whole contact area and reconcile all changed samples before releasing it. The fixture serializes operations itself. It cannot enforce that rule across arbitrary game or mod code.

## Acceptance criteria

Require identical content, material and collision after a cold return. Both holders must persist the same group before the writer acknowledges it. Recovery must stop if both copies of a block are unreadable, histories disagree or the writer has a stale grant. Reject a write fence that allows a drill to pay out ore for a canceled cut.

Compare against the same source tree with the journal enabled. Investigate terrain pauses above 50 ms. A repeatable pause over 100 ms or a regression over 10% in p99 frame, freeze or wake time calls for revision. Keep 10 GiB of RAM free on each test host. Compare timings only for equivalent completed work and durability.

## What runs

[The fixture](../Test/bench_partition_terrain.py) gives a static grid's partition one box spanning eight 64³ cells. The [holder](../Test/partition_terrain.py) stores a mask and compressed content/material pairs against a verified pristine hash. A manifest records the world archive hash, storage name, local box, cells, owner, generation, revision, previous manifest and sample hashes. Each holder commits a whole group in one SQLite transaction with `synchronous=FULL`. A single coordinator checks both heads before publishing and waits for matching replies. A mismatched pair stops recovery until an exact retry. A damaged block can be read from the other holder. The test retains the entire history, including pins.

The driver pins a revision alongside a separate grid capture, detaches the terrain, calls the real Gateway for a clientless grid handover and assigns the terrain to the target. It detaches again, closes the grid and waits for the Registry to reap the original row. An ownerless manifest represents the offline terrain. After restarting the cluster, the driver reopens its database, verifies the regenerated rock and installs the edit on the reader before spawning a different grid. The second holder stays up. The check compares both channels across the entire box, including unchanged samples.

This is a test of the storage design. It does not extend the Registry, the grid save format, the Gateway commit, the pre-thaw physics gate or Quasar. Recovery starts after the node reaches Serving. There is no live spatial index, simultaneous writer arbitration, inventory checkpoint, backup garbage collection or automatic reset scheduler in the prototype. The separate [ownership models](../Models/TerrainOwnership/README.md) describe assumptions including split, merge and thaw. The trace checker covers the real grid protocol alone.

## Work left on the World Authority

The experiment skips journal construction before the engine reads the test world. That also removes the call to `VoxelResetService.Update`. The WA has no journal to append to, replay or serve. Each edit checks the WA's sample against the pristine source. The bench also checks that the journal directory never appeared. Neither check measures all network traffic.

The engine still loads planets. The cluster still calls `WeatherAuthorityService`, `AsteroidSpawnService` and other consumers that can depend on terrain. A global service reading this test map can see pristine rock in a mined location. A real switch needs an authoritative query for those services and a catalog for dynamic asteroids.

## Octahedron journal sample

The December 12, 2026 06:31 UTC backup copy contained 68,052 journal records totaling 8,441,506,980 bytes. [The offline audit](../Test/tools/terrain_fanout.py) verified every record checksum. It counted the inclusive integer boxes of 46,422 range records. The remaining 16,731 spherical cutouts and 4,899 stubs have no such box. A reference is one intersection of a recorded box and a cell, including overlap with earlier records.

| Width | Distinct cells | Ranges crossing cells | References |
| ---: | ---: | ---: | ---: |
| 32 | 89,518 | 40,262 | 504,375 |
| 64 | 12,325 | 26,696 | 162,022 |
| 128 | 6,071 | 20,544 | 93,710 |

At width 64, 57.5% of the recorded boxes cross cell boundaries. Even a single miner needs atomic updates across several cells. These counts describe the saved workload. They cannot establish a memory saving or predict the number of simultaneous claims.

## What a player can see

On SE1 1.211.019, a node that loads edits only within 3 km of the player can stream an incomplete asteroid. For saved or edited asteroids, `MyVoxelReplicable.GetAABB` replaces each physical half-extent with `ViewDistance / √3 - SyncDistance`. The outer replication layer adds `SyncDistance` on each axis. With Octahedron's 15,000 m view and 3,000 m sync settings, the resulting cube reaches about 8,660 m from the rock's center along each axis. A player 8 km away on **both** X and Y is inside. At 8,720 m along X a 256 m rock's near face is inside, but its center is outside. Use the full replication cube for prefetch and include the closest point of large rocks for physical approach. A vanilla storage stream can include the entire edited rock.

On the 256 m test rock, the first Havok hit moved from 203.370 m to 208.203 m after the cut. Unloading the reader, regenerating the rock and fetching the block from the remote holder restored the same hit as the ordinary journal. Both modes matched content and material through the one-sample shell. The client received those samples at 3,050 m, 8,600 m and (8,000 m, 8,000 m, 0). It had no network replica at 8,720 m or 9,500 m on X. This used a synthetic rock owner. The client connected to the writer, and the separate server probe checked the regenerated reader.

Run `CLUSTER_EVICTION_CLIENT=1 python bench_voxel_eviction.py OUTPUT_DIR` under `Test` on an isolated bench. The [five positions](../Test/voxel_client_range.py) check delivery on both ends and compare the client's content and material with the writer's cut and its neighbors. An asteroid can exist on the client through procedural generation alone. The headless run cannot verify when the impostor disappears. That needs a rendered client to observe the first mesh and the transition on approach and return.

For planets, [VoxelRegionService](../Shared/Cluster/VoxelRegions/VoxelRegionService.cs) announces edits to participating clients by distance to each 16³ region's center. With the default settings here, changes at 3,000 m qualify. OctahedronMod retains applied edits through 3,500 m, then restores generated terrain. [P2-VOX-REGIONS](../Test/scenarios_voxel_regions.py) exercises this with a 200 m range, including departure, handover and reconnect. A client without the region handshake can receive the entire saved planet. A partial terrain store must be able to supply that snapshot before allowing vanilla joins.

## Reproduce on Linux

Use the isolated headless bench described in [Test](../Test/README.md) with a fresh root per arm. Never boot a normal package against a test root. Only the experimental binaries know the format marker. Keep the 0.3.75 release package as the baseline. In a separate copy replace the two plugin DLLs built from this tree using the same Magnetar SDK and these additional build settings.

```bash
for plugin in ClusterNode WorldAuthority; do
    dotnet build "${plugin}Plugin/${plugin}Plugin.csproj" -c Release \
        -p:Magnetar="$MAGNETAR_HOME" -p:RunPostBuildEvent=Never -p:CopyLocalLockFileAssemblies=true \
        -p:DefineConstants=TRACE%3BMAGNETAR%3BLOCAL_BUILD%3BTERRAIN_EXPERIMENT
    cp "${plugin}Plugin/bin/Release/net10.0/$plugin.dll" "$EXPERIMENT/plugins/$plugin/"
done
Models/check.sh TerrainOwnership --all
Models/Traces/test.sh
cd Test
python -m unittest test_partition_terrain
python tools/terrain_fanout.py "$JOURNAL_COPY"
```

Set `CLUSTER_PACKAGE` to the baseline and leave `CLUSTER_TEST_TERRAIN_FORMAT` unset for the control. For the experiment use `CLUSTER_PACKAGE=$EXPERIMENT` and `CLUSTER_TEST_TERRAIN_FORMAT=partition-v1`. Connect a private Unix socket to the standard input and output of `python3 -u partition_terrain.py holder.db` on a second reserved host. Start a fresh peer with an empty database per case. The control needs no socket.

| Check | Control under `Test/` | Experiment |
| --- | --- | --- |
| Dispatch and veto | `python bench_voxel_hooks.py OUT` | Same command |
| Five disjoint 4³ edits | `python bench_partition_terrain.py PAIR/main` | `python bench_partition_terrain.py PAIR/candidate SOCKET` |
| Hand and ship cuts | Set `CLUSTER_TERRAIN_DRILLS=1` for the preceding command | Same switch |
| Asteroid | `python bench_voxel_eviction.py OUT` | Set `CLUSTER_EVICTION_RESTORE=pair` and `CLUSTER_TERRAIN_SOCKET=SOCKET` |
| Client | Add `CLUSTER_EVICTION_CLIENT=1` to the asteroid run | Same switch |

Run `python tools/terrain_compare.py PAIR...` on the completed pairs for a single workload. Check the rotated pre-restart Gateway and node logs with `Models/Traces/check-run.sh` after copying each arm to its own directory under the standard log names. Use the ticket attachment for the measured package hashes, raw samples and timing windows.
