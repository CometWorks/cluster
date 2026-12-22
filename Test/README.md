# Cluster scenario suite

`dotnet run -c Release --project Test/PartitionPhysics/PartitionPhysicsChecks.csproj`
checks predictive placement on overlapping native VRage worlds with stub activation handlers and
no terrain. An unscoped prediction rebuilds the residents' world and reactivates all 120 bodies.
With the shuttle's partition available to the prediction, both worlds keep their identity.
The same fixture freezes two children with entity ID zero under a registered parent.
It checks their individual velocities and update flags after thaw, cancellation cleanup,
and that closing entities stay inactive.

Steam skin ownership can be checked without a game process or Steam login:
`dotnet run -c Release --project Test/PlayerSkins/PlayerSkins.csproj` patches a stand-in game
with the production Harmony patch and runs the production ownership service against a scripted HTTP
handler. It checks forwarding, owned/unowned skins, handover bindings, stale replies and retry suppression.
`dotnet run -c Release --project ClusterRegistry -- --self-test steam-skins` checks authenticated node
HTTP through real relay IPC, including the external Steam frontend and reconnect-stale replies.
From `GatewayRs/`, `cargo test -p gateway-rs skins` checks signed-result status and owner validation,
item filtering, delayed definitions, timeout, disconnect and IPC-loss cleanup against a fake Steam API.
A live Steam check still requires a player with owned skins: place and repaint armor, hand over to
another node, then place and repaint again; inspect `/test-entitlements?steamId=...` with the test plugin.
In a real game process, `P1-SKINS` checks that the node forwards a client's inventory request to the
Gateway and keeps an owned skin on a painted block while it strips an unowned one.

To check offline rate broadcasts with the pinned Concealment cache, run
`python3 Build/prepare-concealment.py --source-only` and
`dotnet run --project Test/OfflineRateCache -c Release`. The test stalls a simulated
link during 63 contributions to a 6 MB cache, then checks retries, concurrent updates
and replica convergence. The cluster scenario `OFF-CACHE-DURABILITY` checks delivery
to a second replica and clear replay after World Authority replacement.

Global-state deltas and player profiles can be checked without game processes (SE-1870):
`dotnet run --project Test/GlobalStateDelta/GlobalStateDelta.csproj` checks the generic
`GlobalStateDelta` helper (only changed entries broadcast, removals, a replica that applies deltas
matches the authority), and `dotnet run --project Test/PlayerProfiles/PlayerProfiles.csproj` checks
the player profile codec on a live-sized record: one-player deltas, the camera cap and expiry, and
that a reader from before the delta format rejects a delta. In a real cluster, `P3-PLR-03` measures
the `player-profiles` broadcasts on the WA under a live-sized record and checks camera expiry.

The character registry's election (one body per identity; a corpse is never a duplicate, SE-2341) can be
checked without game processes: `dotnet run --project Test/CharacterElection/CharacterElection.csproj`.
In a real cluster, `P2-CHR-CORPSE-KEPT` and `P2-HND-SUICIDE-IN-FLIGHT-CORPSE` check that a corpse
outlives the respawn and that the items are in the backpack.

Player moderation can be checked without game processes or Steam:
`dotnet run --project Test/PlayerModeration/PlayerModeration.csproj` exercises the
production promotion owner, command ledger and global-save section codec using
inert game/scheduler/envelope adapters. It also checks that a large safe-zone
reply is compacted in the ledger, that retries keep the original operation order
after recovery and that the writer enforces the reader's UTF-8 byte limit.
The Registry's `--self-test player-moderation`
uses real loopback HTTP auth and UDP WA command routing, plus admission state and
durable operation recovery. A plain plugin build no longer deploys to a local Magnetar
(deployment is opt-in, see [Manual deployment](../Docs/ManualDeployment.md#deploying-a-build-into-a-local-magnetar-or-pulsar));
`-p:RunPostBuildEvent=Never` stays useful for verification because it also overrides a
`DeployPlugin` opt-in in `Directory.Build.props.user`. `python3 Test/check_build_deploy.py`
checks, against scratch plugin folders, that a plain build deploys nothing.

The projector remap of a staged handover import (SE-1231) is checked the same way:
`dotnet run -c Release -p:RunPostBuildEvent=Never --project Test/ProjectorRemap/ProjectorRemapChecks.csproj`
calls `EntityIdProjectorPatch.RemapPrefix` from 16 threads at once and prints PASS when every
remapped id ends up in `MyBlueprintIdTracker` for its projector, written on the game thread only.
It needs the dedicated server's assemblies, no game process, and takes about a second.

The entity-event registrations of the staged import's builder (SE-1313) have a check of their own:
`dotnet run -c Release -p:RunPostBuildEvent=Never --project Test/EntityEventRegistry/EntityEventRegistryChecks.csproj`
first registers listeners from 16 threads the unguarded way (it reports the race it hits), then
records them on 16 threads through `EntityEventRegistryPatch.Recording` while the game thread adds
and closes listeners of its own, replays them on the game thread, and prints PASS when nothing threw,
no worker wrote the registry and every listener is registered. About a second, no game process.

Entity GPS bindings (SE-2387) have one too:
`dotnet run -c Release -p:RunPostBuildEvent=Never --project Test/GpsBinding/GpsBindingChecks.csproj`
runs a node's GPS table re-add 200 times for 50 identities on a real `MyEntity`, with the production
`ToGps` and `From`. With `MyGpsPatch` on, the entity keeps one OnClose handler per stored GPS; with
it off (the known positive) it piles up 10,050 and its close takes hundreds of milliseconds. It also
checks that a GPS table doesn't count an entity GPS's coordinate drift as a change. About a second.
In a real cluster, `P2-GPS-BIND` sends 30 GPS tables to the node holding a drop and checks that its
container's OnClose handlers don't grow.

`dotnet run --project Test/VoxelRegions/VoxelRegions.csproj` checks the planet voxel region codec
(SE-2534) against the vector OctahedronMod's BuildTests also check: hash, packed length, round trip,
short runs refused, key and request layout. In a real cluster, `P2-VOX-REGIONS` runs the mod's scripts
as a client mod. Set `SE2534_MOD_DIR` to the `octahedron/octahedron-mod` folder in the worlds checkout.
The client must receive every edited 16 m region of a 64 m pit, including the empty interior
that the octree stores in parent nodes.

Ghost grids (SE-2849, `Docs/GhostGrids.md`): `dotnet run -c Release --project Test/GhostGrids/GhostGridsChecks.csproj`
checks the movement record's codec and prediction (thrust, the speed cap, braking, rotation about the centre of mass)
the shell filter, and the node side of unit ownership (`UnitNodeState`). `python Test/ghost_cost_scenario.py` (P2-GHOST-COST, a benchmark: run it alone) measures what a
ghost costs the node that shows it against the same grid simulated there, for a small ship, a large ship and a
station, at rest and moving, and the ghost's position error at 0, 25 and 110 ms one-way link delay; `--quick` checks
the rig with short windows, `--skip-error` runs the cost phases only. `python Test/ghost_profile.py [--class large]` (P2-GHOST-PROFILE) writes CPU traces of the viewing node with
no grids, with resting ghosts and with the real grids (`.nettrace`, speedscope and top-N reports in the results
folder), to find what an idle ghost's frame time is spent on. `python Test/shadow_scenario.py` (P2-GHOST-SHADOW, SE-2851) grants a
station with a running programmable block to node-2 and checks that node-2's shadow equals node-1's state after a
minute of patches, that the unit's auto-save reaches the Registry, and that a withdrawn grant turns the shadow back into
a ghost; it prints the stream's bytes per second and both sides' game-thread cost. `python Test/flip_scenario.py [--cases ...]` (P2-UNIT-FLIP,
SE-2852) flips such a station from node-1 to node-2 once per GhostFlip scenario: lost announcement and ack, an ack after
T, the link cut before T, after the stop and before "started", each node killed, and two flips with the Registry's
answers delayed. Its SE-2880 cases unload the station (offline, nobody simulates it, then loaded on node-2 with the
offline interval credited), have the offer refused by a grant, and kill node-1 while it is parked. Its SE-2881 case
turns placement on with no player connected and checks that the Gateway unloads the idle station. Each case checks that the nodes' role histories never overlap in
`sim`, that one simulated copy is left, that the run count never falls below the newest surviving state, and that the station runs again.
With `--credentials` (SE-2891) the nodes run the way Quasar runs them, control on the host's LAN address with a join
and an admin token, and the rig also checks that no node refused a ghost call for a missing credential.
`python Test/unit_keep_scenario.py [--cases preparing,parked]` (P2-UNIT-KEEP, SE-2969) has a client leave a station
until placement asks for its unload, and come back: while the owner still prepares the park (the unload is withdrawn,
the station is never parked and the client sees it in every sample) and once the owner has parked it (the offer is
refused and the owner thaws it).
`python Test/unit_respawn_scenario.py [--cases ...]` (P2-UNIT-RESPAWN, SE-2911) has a player with no client respawn at
the medical room of a unit: offline, simulated on the other node, switched off, and pinned to the other node. The
first two check that the player is alive on its own node within 10 s; the last two that the node gives the request up
and shows the respawn screen again. Its `idle` case (SE-2970) requests the respawn while the unit's idle unload is
pending: the summons withdraws the unload, the owner never parks the unit and the player is alive within 35 s.
`--cases retiring` (SE-2981) runs alone, with node control and a hot spare: it recycles the owner node first, so
the pending unload is a retiring node's. The summons gets the unit by a grant and the player is alive within 20 s.
`python Test/unit_services_scenario.py [--cases ...]` (P2-UNIT-SERVICES, SE-2941) checks that the cluster services
see units: an offline unit's PCU, antenna, safe zone and jump obstacle box stay at the World Authority, a ghost or
shadow adds nothing to its owner's PCU, contract offers live only on the simulating node and move with a flip, a ghost
can't be stored in ship storage, the wreckage cleaner removes a unit wreck on its owner node, and `/partition-of`
names the unit of a unit grid. It also checks the NPC census of a unit across a flip and an unload, the proxy scan
throttle's unit spheres, and a voxel reset that removes loose ore. `--partitions-off` converts the fixture world to
units first and runs every case on units alone.
`python Test/convert_units_scenario.py` (P2-UNIT-CONVERT, SE-2882) stops a cluster with two such stations, one with a
rotor, converts it (plan, a dry run, `to-units`, apply) and starts it again: both stations are offline units that no
node holds, a second conversion is refused, and a load builds both grids of the rotor station on node-2, which runs on
from the count it stopped with. `python Test/ghost_hits_scenario.py`
(P2-GHOST-HITS, SE-2853) shoots at a ghost: node-2 shows node-1's armor wall as a ghost and fires a fixed gatling gun and
a gatling turret at it, then fires again after node-1 moved the wall out of the line while node-2's pose feed was held
back. It checks that node-1 applies the hits, that the block damage is equal on both nodes, and that the shots beyond
`ghost.hitToleranceCm` are rejected. `python Test/near_field_bench.py [--parts area,flip,course,combat] [--quick]`
(P2-NEAR-FIELD, SE-2854) is a benchmark, run alone: one area of ships on one node against the same area split over two
nodes with mutual ghosts, flips of a drifting ship at three link delays, a ship closing on the other node's station at
several speeds and trigger distances, and a turret shooting at a moving ghost. It prints a table per part and the
proposed option defaults. `python Test/upgrade_rollback_scenario.py --main BUILD --ghosts BUILD` (P2-GHOST-UPGRADE, SE-2854)
takes a world made on a build without ghost grids through a warm restart on the ghosts build, makes a unit, flips it and
ghosts a ship there, then warm restarts on the first build again. Each BUILD folder holds that build's three cluster
DLLs and its test plugin, which the rig swaps into the package (give it a package copy of its own). It checks that
nothing is lost or doubled on the way up and that the rollback loads, serves and saved no ghost; it reports whether the
unit's ship survives the rollback. `--world` starts it from another world instead of the package's example, such as a
fresh Octahedron world from the worlds repo's `octahedron/build_world.py`, with `--workshop` (the world's Workshop mods, a `Tools/round-trip-sweep/fetch_backup.py --mods`
mirror), `--plugins` (plugin folders the nodes also run) and `--at` (where the ships go). The world's own entities may
come and go between the legs then (MES encounters), so only the rig's ships are checked strictly and the rest is
recorded. `python Test/registry_upgrade_check.py --db registry.db --main BUILD --ghosts BUILD` takes a Registry database, such as
a live backup's, through main, the ghosts build, main and the ghosts build again with the Gateway alone, and checks that
no table is lost or changed beyond what a start on main changes by itself. Run it inside `unshare -rn` so the Gateway
cannot reach the hosts the database names.

The partition report's per-grid cost and bridges (SE-2483) have three checks without a game process:
`dotnet run -c Release --project Test/PartitionBridges/PartitionBridgesChecks.csproj` runs the bridge search on
the SE-2456 Moon partition (`moon-153666.csv`, 224 members from a live report: the cut is the two parked drones
CCP LRD 5 and CCP LRD 11 at 4000 m) and on synthetic layouts, checks the per-member cost smoothing and rows, and
prints their timings. Given a file of partition reports (a `post-commit partitions` JSON, or an object of them by
node) it prints the bridge of every partition over 150 members or 300k sim-us/s instead.
`dotnet run -c Release -p:RunPostBuildEvent=Never --project Test/SimCostCharge/SimCostChargeChecks.csproj` runs
`MyEntitySimCostPatch`'s wrapper on real `MyEntity` objects: a block's and a subpart's update time goes to the
grid, and it prints what the parent walk costs per update. `--self-test partition-cost-bridge` of the registry
binds the report fields as the node writes them. In a real cluster, `python Test/partition_cost_scenario.py`
(P2-PARTITION-COST) spawns five stations, two of them with busy PBs, and checks the `cost` rows, the
`members` and `load` bridges and the two AppDomain slots. The kind-aware cut (SE-2484: removable grids first, a
player's only when it has to be) is in the same offline checks, on synthetic layouts and on the Moon partition with its
owners (`moon-153666-kinds.csv`). `python Test/bridge_cleanup_scenario.py` (P2-BRIDGE-CLEANUP) runs the removal on a
real node with seconds for the timers: with player moves enabled, a player's bridge grid is a move. With
`bridge.cleanup` off nothing goes, a person within 200 m holds it, then it goes, the BeforeBridgeRemove hook sees it
first and the partition splits. It runs with the balancer's saturated-node shed off (`SaturatedNodeLoad=0`). Given a
CometWorks/grid-backups checkout as its argument it loads Grid Backups, turns `bridge.needsBackup` on and
checks the grid IDs in each saved blueprint. Without the plugin it checks that `bridge.needsBackup` keeps the grid.
The scenario checks that player moves default to off, then enables `bridge.movePlayers`. It tests
sleeping priority, a newly linked subgrid during vanilla trash removal, and a group that starts
moving or rotating after the node lists it. It locks two grids together with connectors, then
another pair with landing gear. For each pair the removal hook must see both IDs exactly once
while both grids are still present. A separate check covers removal outside the world bounds.
Run `python Test/run_suite.py P2-BRIDGE-FRAGMENTS` with the Earth fixture to check grounded fragments in
a compact partition. The damaged fragment and decoy require both `bridge.movePlayers` and
`bridge.moveFragments`. A lone battery and an intact drone stay off the list. A damaged grid with
a loose rotor head qualifies only after the reattachment grace expires.

The suite deploys a cluster from an unpacked **release package** (the `ClusterForLinux-<version>`
that `Build/release.sh` produces), joins headless clients to it, and asserts against structured
state: the Gateway's `diag` snapshot, the Ownership Registry, node control routes, process logs and
the clients' Remote API. Each scenario id comes from `TestPlan.md` (clustering-plan repository).

Nothing here names a host, a user or a path outside the repository: everything host-specific is in
`host.env` (see `host.env.example`), and `doctor.py` checks it.

## Layout

| File | What it is |
| --- | --- |
| `run_suite.py` | runner: doctor first, guards, one directory of evidence per scenario, `Summary.md` |
| `prepare_bench.py`, `prepare_bench_quasar.py` | SE-2874: time `managed_deployment.py prepare` alone, and a whole Quasar.Host `deployment configure` |
| `doctor.py` | host contract check (installs, versions, caches, ports, RAM, GPU); `--json` |
| `hostenv.py`, `host.env.example` | the host contract; `host.env` is gitignored |
| `bench.py` | one scenario's cluster, clients, checks and evidence (imports the package's `cli/cluster.py`) |
| `clients.py` | headless Pulsar client launcher (own HOME per client, Remote API port per client) |
| `testplugin.py`, `ClusterTestPlugin/` | test utility plugin: test-only node control routes, built per package |
| `scenarios_core.py` | Phase 1 core: control run, manual, clientless and fly-through handovers, automatic co-location |
| `scenarios.py`, `scenarios_ext.py` | membership, characters (a client stuck controlling nothing is told and reconnected, SE-2836, P1-CHR-SILENT; with CLUSTER_TEST_CLIENT_SILENT_SECONDS=0 the red run; P1-CHR-SILENT-BOT: a bot of cleanup.botSteamIds is left alone, CLUSTER_TEST_SILENT_BOT_IDS= the red run; P1-CHR-SILENT-STREAMING: no reconnect while the client still loads its controlled root, SE-2953, red run on a build without the fix), balancing, recovery, security, Gateway self-tests; admin time of day (P3-SUN-01) and a dragged time-of-day slider, from the client and as bursts of values on the node (SE-1596, P3-SUN-DRAG) |
| `scenarios_admin.py` | admin API parity, scoped tokens, durable operations (a self-hosted Gateway, no nodes) |
| `scenarios_player.py` | player settings across a node rotation and a relog |
| `scenarios_recovery.py` | drain, rotation, node-kill recovery, bounded rollback, save round-trip fidelity, a hung node's stacks before its exit watchdog (SE-883, P2-HANG-01), a MyStringHash collision that throws instead of hanging the game thread with DotNetCompat's fix (SE-1606, P1-STRHASH-01) |
| `scenarios_saves.py` | save pipeline, replica fetch, retention, handover tee, paused-handover counters and client view |
| `scenarios_redeliver.py` | T-0396: a client-view adopt that re-delivers a grid still streaming to a viewer (the test plugin's `/stream-test-hold`) |
| `scenarios_property_sync.py` | #1376: a client-view adopt of a frozen grid whose emotion controller Syncs are still null (state sync before the thaw) |
| `scenarios_stale_view.py` | SE-1554: what a client holds of a grid after a handover. A container's item list when the source had a change queued or a delta unacknowledged at the export (the test plugin's `/stale-view-test-hold` and `-lose`), a block the client places before and after the handover (P3-HND-STALE; red with `handover.inventoryHeld` off or on a build without it); an ore detector's deposits on the seated client across two handovers (P3-HND-STALE-ORE, needs Remote's `oreDeposits` in `hud-signals`) |
| `scenarios_lag_cargo.py` | SE-2010: filled cargo containers on a client with 180 ms round trip (SE Dev Tools on the client) across six handovers, each just after a fresh fixture grid was filled while the source holds the client's acknowledgements of its blocks and inventories (the test plugin's `/lag-cargo-test-hold-acks`), so the target re-delivers them; the client must list each container as the node has it (P3-HND-LAG-CARGO, red on a build without the fix) |
| `scenarios_inventory_dupe.py` | SE-2052: an inventory on the client by item id. P3-INV-REPAIR: the node drops the client's character inventory from the view without a destroy (the test plugin's `/inv-dupe-test-forget`) and the child repair adds it back; once the node's message ids pass the client's old ones, the client must still list the inventory as the node has it (red on a build without the fix: a stack twice). Also plain handovers (P3-HND-INV-DUPE), seated in a ship still streaming at the handover (P3-HND-INV-DUPE-SEATED), the ship closed under the seated client (P3-INV-EJECT), random changes around handovers at 180 ms (P3-HND-INV-SOAK). The client's list comes from Remote's `GET /v1/character/inventory` |
| `scenarios_restart.py` | online snapshot, graceful shutdown, warm restart, poison quarantine, catalog rebuild |
| `scenarios_topology.py` | proximity merge, split/merge lineage, teleport arbitration, triage, concealment |
| `scenarios_wa.py`, `scenarios_wa_ops.py` | World Authority: identity, factions, economy, IGC, mod channel, encounters; remote control, a remote-controlling client kept with its body while the remote grid moves to another node (DIS-0205, P2-WA-RC-HOME), pod respawn, WA failover chaos; a handed-over drop container despawning at its carried vanilla deadline (#1391, P2-DROP-REMOVAL, and -RED with CLUSTER_DROP_REMOVAL_HANDOVER=0); at most `drops.maxActive` container drops active cluster-wide, a despawned one replaced, the knob live, an offline drop counted until its deadline, 0 = no cap (#1443, P2-DROP-CAP); a drop's GPS marker leaving the WA and every node with the drop, after a handover too, and at most `drops.maxActive` markers (SE-1146, P2-DROP-GPS); commands answered after the last global save replayed from the journal after a WA kill (#1318, P2-WA-09); a broadcast controller message names its block, not Good.bot, and reaches only its target after the WA's chat path (SE-943, P2-WA-BCAST); a player logging in again under a new name keeps it on every role after the WA's next identity snapshot, a Steam name's platform icon too (SE-1100, P2-WA-RENAME) |
| `scenarios_remote_node.py` | SE-2193: node-1 runs as if 220 ms away from the Gateway, Registry and WA (`CLUSTER_TEST_LINK_DELAY_MS` on the node, no tc), and its game thread runs balance changes, transfers, reputation, a faction setting, NPC identities and one-block grids (`/test-remote-workload`), once with `wa.asyncCommands=false` and once with the default. The default must show no game-thread cross-host wait, keep sim speed and settle every change at the WA exactly once (P2-REMOTE-WAIT) |
| `scenarios_remote_handover.py` | SE-2192, SE-2221: two nodes act as one remote host 220 ± 20 ms away (`CLUSTER_TEST_LINK_DELAY_MS`); a grid moves clientless between every kind of pair, each direction within its round-trip budget and its counted link crossings, then a soak with 500 ms spikes where no lease lapses and no node is fenced (P2-REMOTE-HANDOVER) |
| `scenarios_remote_client_handover.py` | SE-2199: a measurement of handovers with a client aboard per direction (main-main, main-remote, remote-remote, remote-main), with and without the delay and with loss; median and p95 totals and the client's longest state-sync gap. On the multi-region rig or on one host with the link-delay knob (P2-REMOTE-CLIENT-HANDOVER) |
| `scenarios_link_loss.py` | SE-2197: link loss to a region host, simulated by a SIGSTOP of its nodes: a cut shorter than the window holds everything, a flapping link continues one window, a cut during a handover leaves one owner, a cut past the window recovers the region's partitions on the main host and fences its nodes (P2-LINK-LOSS) |
| `scenarios_freeze_rehandover.py` | SE-2199: a handover's target freezes after `imported`; after the rollback and the thaw, the next handover to it must commit and give the client a living character (P2-FREEZE-REHANDOVER) |
| `scenarios_region_dead_rejoin.py` | SE-2199: a region host's only node freezes past the link-loss window with a player on it; the player's rejoin must get its character back on the main host and move in a normal join time (P2-REGION-DEAD-REJOIN), also with the freeze inside a handover (P2-REGION-DEAD-HANDOVER) |
| `scenarios_region_join.py` | SE-2199, multi-region rig: a client joins through every relay, all stay in the game for a minute and `/admin/v1/regions` counts one player per region with every link up (P2-REGION-JOIN) |
| `scenarios_region_link_loss.py` | SE-2199, SE-2197, multi-region rig: a netem cut of the region link with players on both relays: a short cut, flapping, a cut during a 3,000-block handover, and a cut past the window (P2-REGION-LINK-LOSS) |
| `scenarios_region_soak.py` | SE-2199, multi-region rig: as many clients as the main host's RAM allows, half of them crossing between the regions every 30 s, with store payments and grid spawns, for `SOAK_MINUTES`; nothing may drop, expire, fail or fence (P2-REGION-SOAK) |
| `scenarios_region_hung_release.py` | SE-2330/SE-2387, multi-region rig (`CLUSTER_MR_REGIONS=1 CLUSTER_MR_REMOTE_SERVING=1 CLUSTER_MR_HOLD_SECONDS=180`, delay on): a handover with a region player aboard whose source hangs in its release (a test-route stall from `prepared` that records what the source holds the moment it wakes), on the retry after a 60 s cut aborted the first attempt (`after`, `after@S` for an S s stall) and across the cut (`across`). No partition is reported by two nodes, the player plays again or rejoins, and a woken source holds every member frozen until its release, saves nothing after its tee save and gets no client (P2-REGION-HUNG-RELEASE; `SE2330_CASES`, `SE2330_STALL_S`). The duplicate check needs the SE-2407 audit fix in the package |
| `scenarios_three_region.py` | SE-2199, multi-region rig with three hosts: region-to-region handovers, one region cut while another plays, and the balancer's region affinity with three regions (P2-THREE-REGION) |
| `multiregion/` | SE-2190, SE-2199: the rig that runs these scenarios with each cluster spread over two or three hosts and a delay on the link between them; see `multiregion/README.md` |
| `scenarios_delete_fault.py` | #1295: a graceful stop ends clean although a drained grid's BeforeDelete throws (P2-SAV-FAULT, and -RED with the guard off); SE-1491: the same for a stale collision filter refresh the close leaves (P2-SAV-FILTER, -RED); SE-1964: the same for a fault in BeforeDelete's MyEntities.Remove on a grid with a gyro (P2-SAV-REMOVE, -RED) |
| `scenarios_grid_delete.py` | #1334: the leftover-ship sweep (`Tools/leftover-ship-sweep.py`, `POST /cluster/grid-delete`) removes unpiloted grids on their node, and a partition it empties is reaped, as is one a plain close empties (P2-GRID-DELETE, SE-2039), also after a slow frame (P2-GRID-DELETE-SLOW-FRAME, SE-897); grids of a woken offline partition are deletable, and three deletes in a row that empty a partition stay deleted (P2-GRID-DELETE-WAKE, SE-1317) |
| `scenarios_offline_behind.py` | SE-2412: a node whose recovery claims are held for a voxel replica that is behind still takes the directed offline load an approach aims at it (P2-OFFLINE-BEHIND-LOAD) |
| `scenarios_offline_lobby.py` | SE-2413: the node's offline sweep leaves the dedicated lobby partition alone (the heartbeat answer names it), while an ordinary idle partition still goes offline (P2-OFFLINE-LOBBY-IDLE) |
| `hangar_dupe_scenario.py` | SE-2039: a ship stored in the Hangar stays out of the world. A player stores one by id from elsewhere on the node (its partition empties), one while seated in it and one standing beside it; the client leaves, node-1 drains to node-2, the client rejoins and every offline row is woken; each ship must be in the Hangar once and nowhere in the world (P2-HANGAR-DUPE, standalone: `python Test/hangar_dupe_scenario.py HANGAR_REPO`; red on a build without the fix) |
| `scenarios_recovery_frames.py` | SE-1892: an offline wake of a 10,203-block station partition is staged (builds off the game thread, Adds in short frames) and its longest frame is measured against `recovery.mode=inline`; a partition re-woken soon after going offline is held online, so repeated wakes reload it once (P2-REC-STAGED) |
| `scenarios_voxel_catchup.py` | SE-1946: a fresh node replays a voxel journal of large range entries (40 passes over 27 cubes of a 128^3 asteroid) in frames under 100 ms, dormant and awake, and ends identical to the WA, which ends identical to node-1's last writes (SE-1950); the frames and the `voxel_journal catch_up` line are recorded (P2-VOX-CATCHUP). Before SE-1946 the replay was 64 entries per 250 ms, 160-630 ms frames |
| `scenarios_voxel_fence.py` | SE-2263: node-1 cuts a pit under the Earth planet's surface while the World Authority holds every journal append for 4 s, spawns a ship in it and hands it to node-2 at once. With `voxel.fenceSeconds=0` node-2 thaws the ship in uncut rock; with the fence node-2 holds the pit when the handover commits and the ship stays in it (P2-VOX-FENCE, no client; on a build without the fence both legs behave like the first) |
| `scenarios_partition_planet.py` | SE-2580: with `physics.partitionWorlds`, a 3 km/s ride from a crowd at a station 140 km from the Earth planet's center (inside its storage cube, after an edit on the far side) is isolated within 1 s of `fast_member enter`, and the crowd keeps its Havok world; the terrain gate still refuses a box at the surface and one around freshly filled voxels, also in the same frame as the fill (P2-PW-PLANET, WA + one node, no client; red on a build with the sticky `ContentChanged` gate: the station box is refused and the ride is isolated only once it leaves the cube) |
| `scenarios_voxel_regions.py` | SE-2534: a client running OctahedronMod's `VoxelRegions` (as a Pulsar client mod) gets the Earth planet without content and only the edited 16^3 regions within `voxelRegions.range` (200 m here). A vanilla client gets the full planet; the mod client fetches the regions of node-1's pit and of a later cut, fetches nothing again after a handover to node-2, restores the regions to the generated terrain 1.5 km up, and after a reconnect takes them all from its disk cache with 0 fetched |
| `scenarios_dock_handover.py` | SE-2432: on a planet pit floor, a ship docked by connector, grids held by a landing gear and a magnetic plate, an unlocked ship resting on the base slab and a gear locked to the rock. P2-HND-DOCKED hands the partition node-1 -> node-2 and back with a seated client; P2-OFF-DOCKED takes it offline and wakes it in a staged recovery of one group per frame. Every lock holds at every sample, relative poses stay put, nothing moves or spins, and the client shows the true connector link. On a build without `recovery.freeze` the wake drops the rock gear's lock and the resting ship falls |
| `scenarios_voxel_octant.py` | SE-1950: node-1 writes 32^3 cubes of uniform content into a WA-dispatched asteroid, all inside its storage; node-1 holds what it wrote and the WA holds what node-1 holds, voxel by voxel, with every journal entry recorded against both (P2-VOX-OCTANT). Before SE-1950 a 16^3 leaf left uniform at a value between 0 and 255 read back changed (114 as 121) and the WA's copy changed once more (124) |
| `scenarios_voxel_reset.py` | P2-VOX-RESET compares complete 64 m cubes with their original content and materials after a cut and a stone fill over ore. The headless client's `VoxelResetProbe` hashes both the planet cube and the asteroid before and after the reset. On a second asteroid the client and servers check each corner reset while a third cube stays edited. The servers check all seven cubes after a partition reload and handover. P2-VOX-RESET-MEMBERLESS checks the occupancy rule when a grid disappears. |
| `scenarios_voxel_compact.py` | SE-1893: the WA's scheduled voxel journal compaction (`voxel.compactEverySeconds`) waits for a fresh node that replays the journal, then cuts it, the node ends identical to the WA, and a later fresh node starts from the base with no replay (P2-VOX-COMPACT, with entries, bytes, save time and WA frames before and after); a voxel reset turns the entries it overwrote into stubs and a fresh node replays to the reset asteroid (P2-VOX-RESET-SUPERSEDE) |
| `scenarios_jump.py` | SE-1871: a jump drive's arrival stays off a grid at its target wherever that grid is: in the ship's own partition, another partition of its node, on the other node, or in an offline partition either node took offline (P2-JUMP-OBSTACLES, jumps started through the test plugin's `/jump-test`, no client) |
| `scenarios_admin_menu.py` | SE-1596: the Alt-F10 Entity List and PCU tab list another node's grids and offline grids, and a Remove or Stop on another node's grid runs there (P2-ADMIN-MENU, through the test plugin's `/admin-menu-*` routes, no client); the same lane records the list's time and size with thousands of grids on the other node (`ADMIN_MENU_COUNTS`). SE-1687: Cycle Objects "Biggest grids" walks the other node's grids and the offline ones, and the Trash tab's Stop entities stops a grid on the other node (P2-ADMIN-CYCLE, against vanilla's node-only walk and loop in the same run) |
| `scenarios_wa_config.py` | SE-2036: the World Authority pulls a handover-config revision whose push it refused for a key its build does not know, logs the change and runs the compaction that `voxel.compactEverySeconds` asks for without a restart (P2-WA-CONFIG, WA + one node, no client) |
| `scenarios_bot_ships.py` | SE-1316: the bot ship cleanup takes the ships bots left behind (owned only by identities of `cleanup.botSteamIds`, unused for `cleanup.botShipIdleMinutes` when a backup was taken) right after real registry backups through the admin API: a dry run logs them and removes nothing, then at most `cleanup.botShipsMaxPerRun` per backup go, each logged with owners, position and times; a player's ship, a seated one, one beside a viewed camera and one too fresh stay; a ship saved offline keeps its last use and goes right before its woken partition goes offline again; another bot standing beside a ship doesn't keep it in use, its owner bot does (SE-1528) (P2-BOT-SHIP-CLEANUP) |
| `scenarios_stop_after_warm_start.py` | SE-835, SE-863: a reaped partition's world seed stays out of a warm start (P2-STOP-REAPED-SEED), and a drain Final the registry refuses is captured again, so the stop still ends clean (P2-STOP-REFUSED-FINAL) |
| `pb_offline_scenario.py` | SE-2383: running programmable blocks (Update1, Update10, Update100, a Once loop, a disabled one) across two offline/online cycles of their partition, offline compensation on and off, each woken on the other node: each script is constructed once more, restores at least the last run seen before the partition went offline, runs again by itself and keeps its enabled state, argument and custom data; a clientless handover for the record (SE-856); the same station saved and reloaded on a stock server as the reference (P2-PB-OFFLINE, standalone: `python Test/pb_offline_scenario.py`) |
| `pb_quota_first_run_scenario.py` | SE-2391: the Performance plugin's per-player PB quota on the live limits (Enforce, soft 10 ms in 3 frames, hard 100 ms) with a local Performance build (`PBQ_PERFORMANCE`): a heavy probe (60 ms constructor, 80 ms first run, then under 1 ms) and 13 drone probes (15 ms first run, then under 1 ms) of one player, through a spawn, a steady window, a clientless handover and an offline wake of each group; no probe may be turned off by the quota or stopped by the run limit, while every first run was heavy (P2-PB-QUOTA-FIRST-RUN, standalone: `python Test/pb_quota_first_run_scenario.py`) |
| `colocation_blocked_scenario.py` | SE-2294: a co-location blocked on both sides beside a client (imports corrupted on both nodes): the INCIDENT is rate-limited, the ALARM names the client, the client-less side is retried every few seconds, the stuck ship's antenna proxy is hidden on the client's node, and the ship arrives right after the residual clears (P3-COLOC-BLOCKED, standalone: `python Test/colocation_blocked_scenario.py`; `--red` on a build without the fix measures the old backoff) |
| `oversize_patrol_scenario.py` | SE-2389: with `partition.oversizeMembers` at 3, a grid moved back and forth between 2.5 and 4.6 km off a 4-grid base is cut off once and never merged back; touching the base, it merges over the cap (P2-OVERSIZE-PATROL, WA + one node, no client, standalone: `python Test/oversize_patrol_scenario.py`, `OVERSIZE_PATROL_PARTITION_WORLDS=true` for `physics.partitionWorlds` on; red on a build without the fix: a split and a merge every round) |
| `grid_list_scenario.py` | SE-810: `!ess grids list` taken over from Essentials, and its alias `!grids list`, across nodes and offline partitions; run by hand with an Essentials checkout |
| `scenarios_npc.py` | #1354: the cluster-wide NPC census counts an offline partition's NPC grids and keeps their unvisited count across the offline/online cycle; the sweep removes unvisited NPC grids, gap-band ones sooner, never a non-NPC grid, and an emptied partition is reaped (P2-NPC-CENSUS); #1365: a node takes a mod's NPC factions and founders from the WA's global save at load instead of founding its own, also when it starts before the WA, and grids of unknown owners are reported (P2-NPC-FACTIONS); #1379: the cleanup policy keeps non-default factions, factions with human members, listed factions, player grids and static ownerless grids, and removes eligible NPC grids on the npc.* timer and ownerless dynamic grids (drops, debris) on the faster cleanup.* one, sooner in gap bands (P2-GRID-CLEANUP); #1390: small wreckage of cheap blocks goes after cleanup.wreckSeconds away from players, also near them while the node's sim speed is below 0.95, and right before its partition is offlined or drained; powered player grids with a functional block, big, costly, static and kept grids never (P2-WRECK-CLEANUP) |
| `scenarios_rename.py` | SE-1372: a player back under a new name, on another node and on the watcher's node, shows that name in the watcher's F3, chat and `/w` (P2-REJOIN-RENAME) |
| `scenarios_skins.py` | SE-1589: a client's skin inventory request reaches the Gateway, and the node keeps an owned skin on a painted block while it strips an unowned one (P1-SKINS) |
| `scenarios_spawn_preview.py` | SE1-0122: the respawn screen previews a spawn point on another node or in an offline partition |
| `scenarios_planet.py` | voxel broadcast and journal, dual-base drilling, planet differential, vanilla conversion (with a stock server) |
| `scenarios_blocks.py` | SE1-0163: every vanilla functional block type (generated from the game's CubeBlocks definitions) through a handover, an offline round trip and a node restart; ship storage with its retrieval orders, auto-deploy switches and combat cooldowns, a store and a retrieval answered only once the WA's global save is recoverable (#1270, P3-BLK-04-DURABLE), a store, order or delete whose answer was lost (#1317, P3-BLK-04-RETRY, a node self-test section), a grid frozen for a handover refused by the terminal (SE-2466, P3-BLK-04-FROZEN, a node self-test section), the stored ships in a `to-vanilla` export, safe zone and contract blocks across nodes, a safe zone's player-set settings through a faction snapshot and a re-creation with the drift log (SE-1997, P3-BLK-05), an admin safe zone from the world file on every node, a safe zone block from a converted world, admin safe zones changed in game; writes a per-TypeId table |
| `scenarios_contracts.py` | SE1-0247: accepted contracts on the World Authority's ledger, settled once across nodes, node restarts and a WA failover, mod API callbacks fired once; a settled contract not offered again after a partition rollback (#1272, P3-CON-ROLLBACK); an admitted settlement whose answers were lost is paid once (#1271, P3-CON-LOST); two clients accept on one node and deliver on another |
| `scenarios_contract_crash.py` | A regular node killed around a contract: right after the World Authority admitted its Finish, and right after the transition's reward leg was answered, the restarted node pays reward and collateral once (SE-2334, P3-CON-SETTLE-CRASH; the test plugin's `/test-drop-command-responses` with `kill=1`). A courier recovered from a player save taken before its acceptance gets its package back, a later recovery from a save that has it adds none, and the delivery pays once (SE-1923, P3-CON-COURIER-ROLLBACK) |
| `scenarios_admin_sync.py` | SE-1596: an Alt-F10 Trash Removal upload on node-1 reaches node-2 and the WA within seconds and survives a node restart and a WA replacement; a weather set on node-1 and an admin client's `/weather clear` on node-2 reach every role (P2-ADMIN-SYNC) |
| `scenarios_suite.py` | suite self-checks (the test plugin, the production route surface without it) |
| `coverage.py` | which `TestPlan.md` ids are native, retired, a plan gap, or need a host capability this host lacks |
| `soak_1149.py` | SE-1149, run by hand: a regular node's live heap and live grid count under handover churn, with a gcdump of both nodes every `SOAK_DUMP_EVERY` seconds. `SOAK_MODE` picks clientless ping-pong (default), client traversals or antenna proxies. `SOAK_TOOLCORE=on\|off` adds the ToolCore mod with `RespectPlayerMaxPCU` on (red: every grid a handover brought in stays alive) or off (green: the live grids stay at the spawned ones) |
| `mixed_bench.py` | SE-2094, the precondition of an online roll-out: `--old A --new B` compares the two packages' compatibility contracts (`Docs/Compatibility.md`), then runs both builds in one cluster: handovers and crash recovery between nodes on different builds, the World Authority on one build with nodes on the other. Prints `MIXED-BUILD PASS\|FAIL <result file>` |
| `to_vanilla_units.py` | SE-2941, standalone (no cluster): `MagnetarWorld to-vanilla --units` on a `to-bulk` world whose grid 0 is also a unit save, renamed and moved. Passes when the export without units has the partition copy, the one with units has only the unit's copy and reports both partition copies as stale, and a torn unit save falls back to the partition copy with exit 5 |
| `to_vanilla_memory.py` | SE-2277/SE-2278, standalone (no cluster): `MagnetarWorld to-vanilla` on a world grown by `to-bulk` to 2 million blocks in 100 partitions plus a stale copy of each, under a 384 MiB GC heap limit. Passes when every entity comes out with peak RSS under 768 MiB, a torn newest save falls back to the older copy with exit 5, and a partition too big for the heap fails the run (no exit 0 or 5, no world left behind) |
| `nas_smoke.py`, `probe_lab.py` | manual tools: connect+spawn against a deployed cluster; movement probe lab |

The shell harness these scenarios replace (`run-cluster.sh` and its lanes) was removed on
2026-09-17; each scenario module's docstring names the lanes it replaced. The Phase 3 Steam lane
(`steam_lane.py`) has no native port yet: its ids need a Steam client host and are deferred.

## Set up a host

1. Install the dedicated server (SteamCMD app 298740) and the game client (Steam) at the same
   build. Install Magnetar (`MagnetarForLinux-*.7z`) and Pulsar; the Pulsar `Interim/` profile
   must enable the `remote` and `direct-transport` client plugins. Load Remote from a dev folder on
   the `main` branch of `CometWorks/remote` and keep it current: some scenarios read fields that
   newer Remote versions add (P2-CHAT-NAMES needs the chat receipts' `Sender`, PR #54). A checkout
   left at an older commit fails those at setup.
2. Install the .NET 10 SDK, Python 3.11+ and `uv`. Clone this repository and run `uv sync` in
   `Test/`. Check out the se-remote skill (`CometWorks/remote`, `skills/se-remote`) next to the
   Remote plugin the Pulsar profile loads.
3. Build a package (`Build/release.sh`, output in `Build/dist/`) or unpack a downloaded one.
   `cp host.env.example host.env` and set what differs: usually `CLUSTER_PACKAGE`; on a GPU-less
   host `CLUSTER_TEST_RENDER=0`; on a shared host the port base and the network window.
4. Warm the caches once with network access: `cli/cluster --root <dir> prewarm` in the package
   (`PULSAR_GITHUB_TOKEN` for a private hub repository), and one client start.
5. Run `uv run python doctor.py` until it reports `OK`.

### Adding a host beside one that already works

Steps 1 and 4 above are written for the **first** host on a fresh network. Beside an existing bench
host, copying is not a shortcut - it is the correctness-preserving choice, because two bench hosts
that disagree about a build or a plugin pin produce failures that look like product bugs:

* **Dedicated server.** `doctor` requires the client and server game builds to match. If the new
  host's `Bin64/SpaceEngineers.exe` is byte-identical to the working host's, `rsync` that host's
  `SpaceEngineersDedicatedServer` (about 8 GB) instead of a SteamCMD download: it *guarantees* the
  match a download only probably gives, and keeps Steam credentials off the new machine.
* **Plugin caches.** `rsync` `~/.cache/Magnetar/Legacy/GitHub` and `~/.cache/Pulsar/Legacy/GitHub`
  rather than running `prewarm`. The hubs are pinned for a year precisely so a resolve cannot
  silently move a commit; two hosts that compile different `direct-transport` pins is the failure
  that made the whole suite red on 2026-09-19.
* **The repository.** `git clone` needs the deploy key and the ssh host alias the origin URL names,
  which exist only on the host that already works. `rsync` the working tree instead (exclude
  `.git/`, `Build/out/`, `Test/.venv/`) and note the source commit - but **not** with
  `--delete-excluded`, which deletes the excluded paths on the destination and will remove the
  release package you just put in `Build/out`.
* **`Plan/TestPlan.md`.** `doctor` checks for it; copy `clustering-plan` too, or set `TEST_PLAN`.

No game config is needed: `clients.py` writes one when the host has none. A host that has never run
the game interactively is a supported host.

## Run

```bash
cd Test
uv run python doctor.py
uv run python run_suite.py --list
uv run python run_suite.py P1-INF-01 P1-MANUAL          # a selection
uv run python run_suite.py --repeat 3 P1-HND-01         # the three-pass rule
uv run python run_suite.py                              # every native scenario
uv run python run_suite.py --package ~/Downloads/cluster-1.0.2 P1-CTL
```

Results land in `CLUSTER_TEST_RESULTS/<run id>/`: `host.json`, `versions.json`,
`resources.jsonl` (one line before each scenario), one directory per scenario run (`ID`, then
`ID.2`, `ID.3` on repeats) with its checks, logs and screenshots, and `Summary.md` with a
coverage table. The exit code is 0 only when every selected run passed.

Each scenario runs its own cluster under `CLUSTER_TEST_ROOT/<scenario>` at the port base, and the
runner kills only processes started under that root. The runner refuses to start a scenario that
could overlap `CLUSTER_TEST_NETWORK_WINDOW` (`--ignore-window` overrides) or when less than
`CLUSTER_TEST_MIN_FREE_GB` of memory is available.

## Test-only routes

Routes that only the suite needs live in `ClusterTestPlugin/`, not in the cluster plugins. The
suite builds the plugin against the package under test (`ClusterTestPlugin/build.sh`, cached per
package under `CLUSTER_TEST_ROOT/test-plugin/`) and installs it through the package CLI's
`CLUSTER_EXTRA_PLUGINS`. `ClusterTestPlugin/move_routes.py` moves a route arm verbatim out of
`ClusterControlServer.Handle` into `Source/MovedRoutes.cs`. SUITE-TPL-01 reads the plugin's route
list from `GET /cluster/test-plugin` and proves that a deployment without the plugin serves none
of them, and still serves every production route of `NodeAPI.md`.

Two test-named routes stay in the product on purpose: `POST /self-test` (the node self-test
sections) and `POST /igc-test-antenna`, which the regression cluster's antenna A/B tool calls on
live nodes (`AntennaGraphService.SetAntennaEnabled`).

Hooks that are not routes reach the product through a **seam**: a static field of
`Shared/Cluster/Seams/ClusterSeams.cs` that only this plugin sets, inert while it is null, in the
convention of the game seams next to it. There are four (T-0171, SE-2836): `CorruptImportedDocument`
(P3-HND-03 perturbs the import round-trip gate), `SuppressControlRebind` (P1-CHR-03 breaks one
client's controller rebinding), `ForceClientSilent` (P1-CHR-SILENT makes one client's state packets name
nothing it controls) and `OnServicesInstalled` (a latched session-init callback, which is where
`ModChannelTestHarness` registers the handler a mod would register). Their state lives in
`Source/TestSeams.cs`; the product side is a null check on a path that already exists. Add a seam
only when the behaviour cannot be a moved route, and never one that makes the product do test-only
work.

## Adding a scenario

A scenario is a function taking a `Bench`. It starts what it needs (`bench.start_cluster`,
`bench.start_client`), records evidence (`bench.record`, `bench.screenshot`), asserts with
`bench.check`, and states what it exercised (`bench.exercised`). Function attributes select the
deployment: `regular_nodes`, `world_template`, `split_step` (a MagnetarWorld fixture such as
`to-handover`) and `administrators`. Register it in a module's `SCENARIOS_*` table under its
`TestPlan.md` id; `run_suite.py` refuses to run while any plan id has neither a runner nor a
recorded reason.

## Offline wake draft checks

`Docs/OfflinePartitions.md` records SE-346/SE-347's exact acceptance matrix and limitations.
The detached check runs without a package or game:

```sh
dotnet run --project Tools/OfflineCompensationCheck -c Release -p:RunPostBuildEvent=Never
python3 Test/OfflineAdminRead/run.py /absolute/path/to/new/admin-read-output
```

Run these checks from the repository root.
The admin-read check compiles the exact facade with inert collaborators: an offline replica
needs no live partition, while live reads still require one. It does not launch the game.

Registry policy sections are `remote-use` and
`offline-partitions`. Native `P2-OFF-CALL-TERMINAL`, `P2-OFF-CALL-RC` and
`P2-OFF-CALL-IGC` require the normal doctor/isolated-package contract; their actual per-package results are recorded in `Docs/OfflinePartitions.md`. RC includes
a dynamic drone and raw client thrust. Additional native runners cover shared recovery crashes,
cache replacement, unknown/modded policy, admission, conflicts, laser and pose. Authored or partial
runners do not establish all of their plan obligations; remaining full differentials/decisions
are explicit in `coverage.py` and the acceptance map. Do not claim differential game, GUI, crash-injection or frame/traffic benchmarks from
model/container checks.

Player authentication checks: `ClusterRegistry --self-test player-access` covers
whitelist/priority admission, ban precedence, expiry, persistence and unsupported
roles. `--self-test player-moderation` includes real HTTP scope checks and fenced
promotion-access publication. `dotnet run --project Test/PlayerModeration/PlayerModeration.csproj`
checks the actual World Authority lease overlay, manual and default baselines,
forgetting a player, replica and replacement-authority expiry, and origin fencing
without a game process.
The Cluster CLI `--self-test` checks the new policy verb against contract parity.
