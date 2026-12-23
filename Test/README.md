# Cluster scenario suite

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
and replica convergence.

Global-state deltas and player profiles can be checked without game processes (SE-1870):
`dotnet run --project Test/GlobalStateDelta/GlobalStateDelta.csproj` checks the generic
`GlobalStateDelta` helper (only changed entries broadcast, removals, a replica that applies deltas
matches the authority), and `dotnet run --project Test/PlayerProfiles/PlayerProfiles.csproj` checks
the player profile codec on a live-sized record: one-player deltas, the camera cap and expiry, and
that a reader from before the delta format rejects a delta. In a real cluster, `P3-PLR-03` measures
the `player-profiles` broadcasts on the WA under a live-sized record and checks camera expiry.

The character registry's election (one body per identity; a corpse is never a duplicate, SE-2341) can be
checked without game processes: `dotnet run --project Test/CharacterElection/CharacterElection.csproj`.
In a real cluster, `P2-CHR-CORPSE-KEPT` checks that a corpse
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

The empty placement hull fix (SE-2906) has a small one:
`dotnet run -c Release -p:RunPostBuildEvent=Never --project Test/EmptyPlacementHull/EmptyPlacementHullChecks.csproj`
applies `EmptyPlacementHullPatch` to the game's `MyCubeBlockCollector` and checks that only the static
`AddConvexShape` (placement checks) is patched, not the instance overload that builds grid bodies,
and the fix's log gate. It runs no Havok: the replacement of an empty hull is tested in a node, by the
`shadow-storm` case of `flip_scenario.py` and by `P2-PLACEMENT-HULL`. That scenario swaps an armor block's
hull for an empty one in placement checks on an axis-aligned and a tilted station (test routes
`/placement-hull-spawn`, `/placement-hull-test`, `/placement-hull-answers`): the fix catches each one,
the check answers as it does without the empty hull, and the node logs `SE-2906: placement hull`.
Run it once more with `CLUSTER_EMPTY_HULL_FIX=0` in the bench's environment for the crash the fix
prevents: the first check on the tilted station kills the node at `Havok.dll+0x50a7c4`, the address of
the live cores, and the scenario passes when the node's crash report shows it.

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
turns placement on with no player connected and checks that the Gateway unloads the idle station. Its SE-3029 cases
(`overlap-held`, `overlap-refused`, `touching-taken`) put a second station on node-2 inside the first one's blocks,
or 3 cm beside it, and check that the takeover is held or refused in the first place and goes through in the second,
with no block lost; the first two now also seat a body in the unit and check that it stays seated, and that held
announcements are not counted. `inside-rest` puts the second station's armor into the unit's functional blocks (the
shapes decide at rest), `shared-cells` flips a row of catwalks that shares cells with another and touches nowhere,
`inside-fly-out` flies the unit with its pilot into the ghost and stops it there with the soft wall off, as by default
(held, refused, then flown out and taken over), and with `ghost.softWallMps` at 15 `wall-stop` lets the unit drift at a
ghost at 3 m/s, and `wall-eject` flies it in at 16 m/s and stops it inside. The
new cases and the changed checks of the first two are compiled only, not run yet. `--red` runs the cases with
their fix switched off (`flip.resumeInPlace`, `flip.overlapShapes`, `flip.overlapGuard`, `ghost.softWallMps`), where they have to fail. Each case checks that the nodes' role histories never overlap in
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
`python Test/unit_contact_scenario.py [--cases base,headon,flyby,rest,dock]` (P2-UNIT-CONTACT, SE-3026): a ship is
the test station spawned as a dynamic grid and pushed at a set velocity. The first three cases have no client. A ship of node-2 flies at a station
of node-1 at 90 m/s, and two ships of two nodes fly at each other at 50 m/s each: the Gateway grants one unit on a
contact course and one node simulates both while the gap between their spheres is still open. A ship that passes the
station 600 m to the side, beyond a pilot's reach at that speed, stays on its node. `rest` and `dock` have two
clients: one seated in its ship, the other on foot beside a station of the other node, 12 m from the ship. With
`unit.contactAtRest=false` the two units stay on two nodes; with the default one of them is granted as parked before
anything moves, and the ship pushed at the station at 3 m/s is stopped by it. `--cases rider` runs alone: the ship is
moved between the two nodes with its pilot aboard while client 2 is 400 m from it. With `unit.keepMoved=false`
placement gives it back to client 2's node in at least one of up to 10 rounds, with the default in none of 10.
`P2-UNIT-CONTACT-REGION` (`unit_contact_region_scenario.py`, SE-3026) runs the same flights between two regions on the
multi-region rig: `CLUSTER_MR_REGIONS=1 .venv/bin/python multiregion/rig.py --bed netns --delay on
P2-UNIT-CONTACT-REGION`. With `unit.contactRegionSeconds=0` the ship of the far node keeps its node; with the default
it is granted to the home node's station as a region move, and the scenario prints the seconds from the grant to the
takeover across the link (up to 1 s long: the Gateway's log has whole seconds). Its last case has two clients: a pilot who comes in through the far relay flies at a
station of the home region, stays seated through the takeover, stays on that node while parked beside the station, and
is taken home by the region tier once the ship is 400 m away, and stays there. The same two arms follow: with
`unit.keepMoved=false` the ship goes back to node-1 in at least one of up to 10 moves home, with the default in none
of 5. `SE3026_CASES` picks the cases.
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
from the count it stopped with. The build under test can't make a partition world (SE-2946), so the rig makes it with
an earlier build, `CONVERT_SOURCE_BUILD` (see `host.env.example`), and fails at once without one.
`python Test/unit_rollback_scenario.py` (P2-UNIT-ROLLBACK, SE-2946) goes back from the build under test to that earlier
build the one supported way: it copies the stopped run root before the conversion, plays on units, puts the copy back
and starts the earlier build on it. The stations of the backup are back, what was built later is gone. A converted
Registry can't go back in place. `--no-restore` leaves the copy out, to show that the checks fail then.
`python Test/units_fresh_world_scenario.py` (P2-UNIT-FRESH, SE-2946) starts the example world fresh, which the split
seeds in unit format 2, has a client paste a grid and checks that it becomes a unit, then stops the cluster cleanly and
starts it again: the start is Warm and the grid is back on one node, in its unit. `python Test/ghost_hits_scenario.py`
(P2-GHOST-HITS, SE-2853) shoots at a ghost: node-2 shows node-1's armor wall as a ghost and fires a fixed gatling gun and
a gatling turret at it, then fires again after node-1 moved the wall out of the line while node-2's pose feed was held
back. It checks that node-1 applies the hits, that the block damage is equal on both nodes, and that the shots beyond
`ghost.hitToleranceCm` are rejected. `python Test/ghost_missiles_scenario.py [--kinds rocket,railgun,warhead]`
(P2-GHOST-MISSILES, SE-2860) fires a rocket launcher, artillery, an assault cannon, a railgun and a torpedo launcher
once each at a ghost wall and once at the same wall with the gun on the wall's node, and checks that the missile
crossed, that both walls lost the same blocks and the same integrity within 2 %, and that the shooter's node got the
explosion for its clients and that its ghost of the wall shows the damage. It detonates an armed warhead 15 m and
5 m from the ghost wall with the same comparison, one explosion per node and no game loop exception, one at 8 m, and
two at 8 m with a plate behind the wall, which the ghost wall has to shield as the wall does on one node. For the
wall in front of the plate the first of the two accepts both results the game has (the bare wall's, or fewer blocks
when the node's pruning tree returns the plate first), and the second runs with `explosion.nearestGridFirst` on,
where both walls have to lose the blocks of the walls without a plate. It sets off a warhead next to
a ghost's armed warhead, which has to stay silent and unchanged, and then the real one, which explodes once on its
node and by the relay. It fires a torpedo with a lock from the side, and checks that `missile.handover` and
`explosion.relay` off leave the wall untouched and `ghost.damageFeed` off leaves the ghost as built. `python Test/near_field_bench.py [--parts area,flip,course,combat] [--quick]`
(P2-NEAR-FIELD, SE-2854) is a benchmark, run alone: one area of ships on one node against the same area split over two
nodes with mutual ghosts, flips of a drifting ship at three link delays, a ship closing on the other node's station at
several speeds and trigger distances, and a turret shooting at a moving ghost. It prints a table per part and the
proposed option defaults. `python Test/ghost_characters_scenario.py` (P2-GHOST-CHARACTERS, SE-3032) runs on the
Earth fixture with two rendering clients: node-2 shows the second client a ghost of the first client's character,
which node-1 simulates. It checks that the stock client lists the ghost where the character is and follows it while it
runs, sprints, crouches and flies at 10, 50, 200 and 500 m, that a fixed gun, a turret and a ramming ship reach the
ghost's damage call while the body takes none of it, that the ghost keeps its height on a block node-2 only shows, and
that it closes when its feed stops and when its character dies. No test call starts the ghost: the Registry lists the
character for node-2 (range 800 m in the scenario). The scenario also takes the character 1,500 m away and back, into
a seat of node-1 and out, and onto the viewer's station, where its body hops to node-2 and the
ghost makes way, then back. While both bodies are on node-2 it repeats the 200 and 500 m lanes as the control for the
position gaps. An NPC in a seat 1,500 m out checks that a pilot is known without the Registry. It needs
`PLANET_WORLD_ARCHIVE` and about 30 GB of RAM.
`python Test/ghost_pilot_scenario.py` (P2-GHOST-PILOT, SE-3032) seats the first client in a ship of node-1 and reads
from the second client who sits there, first with both on node-1 as the control, then from node-2: each kind of seat, an
attempt to take the occupied seat, leaving it, a rebuild of the ghost, `ghostCharacter.pilots=false`, node-2 taking the
ship over with its pilot and giving it back, the pilot moving to node-2 and back, a logout in the seat, an NPC pilot,
a death in the seat and a gun fired at the pilot. `--off` runs it with the key off from the start,
`--crowd` measures 30 seated NPCs on the viewer.

The original ghost-grid upgrade and rollback rigs require a build that still serves partitions.
[Their last integration revision](https://github.com/CometWorks/cluster/tree/fc4946f1/Test) keeps
`upgrade_rollback_scenario.py` and `registry_upgrade_check.py` with the helpers they use.
For conversion to units, run `python Test/convert_units_scenario.py`. For recovery of the Registry
from saved units and character data, run `python Test/unit_rebuild_scenario.py`.

`dotnet run -c Release -p:RunPostBuildEvent=Never --project Test/SimCostCharge/SimCostChargeChecks.csproj` runs
`MyEntitySimCostPatch`'s wrapper on real `MyEntity` objects: a block's and a subpart's update time goes to the
grid, and it prints what the parent walk costs per update.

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
| `scenarios_core.py` | Phase 1 core: the client control run on node-1, and helpers the other modules share |
| `scenarios.py`, `scenarios_ext.py` | membership, characters (a client stuck controlling nothing is told and reconnected, SE-2836, P1-CHR-SILENT; with CLUSTER_TEST_CLIENT_SILENT_SECONDS=0 the red run; P1-CHR-SILENT-BOT: a bot of cleanup.botSteamIds is left alone, CLUSTER_TEST_SILENT_BOT_IDS= the red run; P1-CHR-SILENT-STREAMING: no reconnect while the client still loads its controlled root, SE-2953, red run on a build without the fix), balancing, recovery, security, Gateway self-tests; admin time of day (P3-SUN-01) and a dragged time-of-day slider, from the client and as bursts of values on the node (SE-1596, P3-SUN-DRAG) |
| `scenarios_admin.py` | admin API parity, scoped tokens, durable operations (a self-hosted Gateway, no nodes) |
| `scenarios_player.py` | player settings across a node rotation and a relog |
| `scenarios_recovery.py` | drain, rotation, node-kill recovery, bounded rollback, save round-trip fidelity, a hung node's stacks before its exit watchdog (SE-883, P2-HANG-01), a MyStringHash collision that throws instead of hanging the game thread with DotNetCompat's fix (SE-1606, P1-STRHASH-01) |
| `scenarios_saves.py` | shared helpers of the save rigs |
| `scenarios_restart.py` | shared helpers: graceful shutdown, process exits, restarts on fresh data roots |
| `scenarios_wa.py`, `scenarios_wa_ops.py` | World Authority: identity, factions, economy, IGC, mod channel, encounters; remote control, a remote-controlling client kept with its body while the remote grid moves to another node (DIS-0205, P2-WA-RC-HOME), pod respawn, WA failover chaos; at most `drops.maxActive` container drops active cluster-wide, a despawned one replaced, the knob live, an offline drop counted until its deadline, 0 = no cap (#1443, P2-DROP-CAP); a drop's GPS marker leaving the WA and every node with the drop, after a handover too, and at most `drops.maxActive` markers (SE-1146, P2-DROP-GPS); commands answered after the last global save replayed from the journal after a WA kill (#1318, P2-WA-09); a broadcast controller message names its block, not Good.bot, and reaches only its target after the WA's chat path (SE-943, P2-WA-BCAST); a player logging in again under a new name keeps it on every role after the WA's next identity snapshot, a Steam name's platform icon too (SE-1100, P2-WA-RENAME) |
| `scenarios_remote_node.py` | SE-2193: node-1 runs as if 220 ms away from the Gateway, Registry and WA (`CLUSTER_TEST_LINK_DELAY_MS` on the node, no tc), and its game thread runs balance changes, transfers, reputation, a faction setting, NPC identities and one-block grids (`/test-remote-workload`), once with `wa.asyncCommands=false` and once with the default. The default must show no game-thread cross-host wait, keep sim speed and settle every change at the WA exactly once (P2-REMOTE-WAIT) |
| `scenarios_link_loss.py` | SE-2197: link loss to a region host, simulated by a SIGSTOP of its nodes: a cut shorter than the window holds everything, a flapping link continues one window, a cut during a handover leaves one owner, a cut past the window recovers the region's partitions on the main host and fences its nodes (P2-LINK-LOSS) |
| `scenarios_region_dead_rejoin.py` | SE-2199: a region host's only node freezes past the link-loss window with a player on it; the player's rejoin must get its character back on the main host and move in a normal join time (P2-REGION-DEAD-REJOIN) |
| `scenarios_region_join.py` | SE-2199, multi-region rig: a client joins through every relay, all stay in the game for a minute and `/admin/v1/regions` counts one player per region with every link up (P2-REGION-JOIN) |
| `scenarios_region_link_loss.py` | SE-2199, SE-2197, multi-region rig: a netem cut of the region link with players on both relays: a short cut, flapping, a cut during a 3,000-block handover, and a cut past the window (P2-REGION-LINK-LOSS) |
| `scenarios_region_soak.py` | SE-2199, multi-region rig: as many clients as the main host's RAM allows, half of them crossing between the regions every 30 s, with store payments and grid spawns, for `SOAK_MINUTES`; nothing may drop, expire, fail or fence (P2-REGION-SOAK) |
| `scenarios_three_region.py` | SE-2199, multi-region rig with three hosts: region-to-region handovers, one region cut while another plays, and the balancer's region affinity with three regions (P2-THREE-REGION) |
| `multiregion/` | SE-2190, SE-2199: the rig that runs these scenarios with each cluster spread over two or three hosts and a delay on the link between them; see `multiregion/README.md` |
| `scenarios_delete_fault.py` | #1295: a graceful stop ends clean although a drained grid's BeforeDelete throws (P2-SAV-FAULT, and -RED with the guard off); SE-1491: the same for a stale collision filter refresh the close leaves (P2-SAV-FILTER, -RED); SE-1964: the same for a fault in BeforeDelete's MyEntities.Remove on a grid with a gyro (P2-SAV-REMOVE, -RED) |
| `scenarios_grid_delete.py` | #1334: the leftover-ship sweep (`Tools/leftover-ship-sweep.py`, `POST /cluster/grid-delete`) removes unpiloted grids on their node, and a partition it empties is reaped, as is one a plain close empties (P2-GRID-DELETE, SE-2039) |
| `hangar_dupe_scenario.py` | SE-2039: a ship stored in the Hangar stays out of the world. A player stores one by id from elsewhere on the node (its unit ends), one while seated in it, one standing beside it and one just before dying; the client leaves, node-1 drains to node-2, the client rejoins and every offline row is woken; each ship must be in the Hangar once and nowhere in the world (P2-HANGAR-DUPE, standalone: `python Test/hangar_dupe_scenario.py HANGAR_REPO`; red on a build without the fix) |
| `scenarios_voxel_catchup.py` | SE-1946: a fresh node replays a voxel journal of large range entries (40 passes over 27 cubes of a 128^3 asteroid) in frames under 100 ms, dormant and awake, and ends identical to the WA, which ends identical to node-1's last writes (SE-1950); the frames and the `voxel_journal catch_up` line are recorded (P2-VOX-CATCHUP). Before SE-1946 the replay was 64 entries per 250 ms, 160-630 ms frames |
| `scenarios_voxel_fence.py` | On node loss, the new owner waits for the last pending voxel edit before loading a unit (P2-VOX-RECOVERY) |
| `scenarios_voxel_regions.py` | SE-2534: a client running OctahedronMod's `VoxelRegions` (as a Pulsar client mod) gets the Earth planet without content and only the edited 16^3 regions within `voxelRegions.range` (200 m here). A vanilla client gets the full planet; the mod client fetches the regions of node-1's pit and of a later cut, fetches nothing again after a handover to node-2, restores the regions to the generated terrain 1.5 km up, and after a reconnect takes them all from its disk cache with 0 fetched |
| `scenarios_placement_hull.py` | SE-2906 / SE-3027: placement checks of an armor block with its hull swapped for an empty one, on an axis-aligned and a tilted station, beside the grid, in a built block's cell and in a safe zone sphere: caught, built again or boxed, same answer, reference counts, log line; with `CLUSTER_EMPTY_HULL_FIX=0` the node's crash at `Havok.dll+0x50a7c4` on the tilted station (P2-PLACEMENT-HULL) |
| `scenarios_voxel_octant.py` | SE-1950: node-1 writes 32^3 cubes of uniform content into a WA-dispatched asteroid, all inside its storage; node-1 holds what it wrote and the WA holds what node-1 holds, voxel by voxel, with every journal entry recorded against both (P2-VOX-OCTANT). Before SE-1950 a 16^3 leaf left uniform at a value between 0 and 255 read back changed (114 as 121) and the WA's copy changed once more (124) |
| `scenarios_voxel_reset.py` | P2-VOX-RESET compares complete 64 m cubes with their original content and materials after a cut and a stone fill over ore. The headless client's `VoxelResetProbe` hashes both the planet cube and the asteroid before and after the reset. On a second asteroid the client and servers check each corner reset while a third cube stays edited. The servers check all seven cubes after a partition reload and handover. |
| `scenarios_voxel_compact.py` | SE-1893: the WA's scheduled voxel journal compaction (`voxel.compactEverySeconds`) waits for a fresh node that replays the journal, then cuts it, the node ends identical to the WA, and a later fresh node starts from the base with no replay (P2-VOX-COMPACT, with entries, bytes, save time and WA frames before and after); a voxel reset turns the entries it overwrote into stubs and a fresh node replays to the reset asteroid (P2-VOX-RESET-SUPERSEDE) |
| `scenarios_jump.py` | SE-1871: a jump drive's arrival avoids a grid at its target, on its own node, the other node or in a unit parked by either (P2-JUMP-OBSTACLES, jumps started through the test plugin's `/jump-test`, no client) |
| `scenarios_admin_menu.py` | SE-1596: the Alt-F10 Entity List and PCU tab list another node's grids and offline grids, and a Remove or Stop on another node's grid runs there (P2-ADMIN-MENU, through the test plugin's `/admin-menu-*` routes, no client); the same lane records the list's time and size with thousands of grids on the other node (`ADMIN_MENU_COUNTS`). SE-1687: Cycle Objects "Biggest grids" walks the other node's grids and the offline ones, and the Trash tab's Stop entities stops a grid on the other node (P2-ADMIN-CYCLE, against vanilla's node-only walk and loop in the same run) |
| `scenarios_wa_config.py` | SE-2036: the World Authority pulls a handover-config revision whose push it refused for a key its build does not know, logs the change and runs the compaction that `voxel.compactEverySeconds` asks for without a restart (P2-WA-CONFIG, WA + one node, no client) |
| `scenarios_bot_ships.py` | SE-1316: the bot ship cleanup takes the ships bots left behind (owned only by identities of `cleanup.botSteamIds`, unused for `cleanup.botShipIdleMinutes` when a backup was taken) right after real registry backups through the admin API: a dry run logs them and removes nothing, then at most `cleanup.botShipsMaxPerRun` per backup go, each logged with owners, position and times; a player's ship, a seated one, one beside a viewed camera and one too fresh stay; a ship saved offline keeps its last use and goes at the first backup after its unit wakes; another bot standing beside a ship doesn't keep it in use, its owner bot does (SE-1528) (P2-BOT-SHIP-CLEANUP) |
| `pb_quota_first_run_scenario.py` | SE-2391: the Performance plugin's per-player PB quota on the live limits (Enforce, soft 10 ms in 3 frames, hard 100 ms) with a local Performance build (`PBQ_PERFORMANCE`): a heavy probe (60 ms constructor, 80 ms first run, then under 1 ms) and 13 drone probes (15 ms first run, then under 1 ms) of one player, through a spawn, a steady window, a clientless handover and an offline wake of each group; no probe may be turned off by the quota or stopped by the run limit, while every first run was heavy (P2-PB-QUOTA-FIRST-RUN, standalone: `python Test/pb_quota_first_run_scenario.py`) |
| `grid_list_scenario.py` | SE-810: `!ess grids list` taken over from Essentials, and its alias `!grids list`, across nodes and offline partitions; run by hand with an Essentials checkout |
| `scenarios_npc.py` | #1354: the cluster-wide NPC census counts an offline partition's NPC grids and keeps their unvisited count across the offline/online cycle; the sweep removes unvisited NPC grids, gap-band ones sooner, never a non-NPC grid, and an emptied partition is reaped (P2-NPC-CENSUS); #1365: a node takes a mod's NPC factions and founders from the WA's global save at load instead of founding its own, also when it starts before the WA, and grids of unknown owners are reported (P2-NPC-FACTIONS); #1379: the cleanup policy keeps non-default factions, factions with human members, listed factions, player grids and static ownerless grids, and removes eligible NPC grids on the npc.* timer and ownerless dynamic grids (drops, debris) on the faster cleanup.* one, sooner in gap bands (P2-GRID-CLEANUP); #1390: small wreckage of cheap blocks goes after cleanup.wreckSeconds away from players, also near them while the node's sim speed is below 0.95, and stays gone across a warm restart; powered player grids with a functional block, big, costly, static and kept grids never (P2-WRECK-CLEANUP) |
| `scenarios_trash.py` | SE-2961 (`P2-TRASH-ARRIVAL`): a grid in arrival grace refuses the trash's sweep and queued removal; a loose rotor head carrying blocks survives its first removal attempt and goes once the reconnect window ends. The units case is `flip_scenario.py --cases trash-arrival,trash-debris` |
| `scenarios_rename.py` | SE-1372: a player back under a new name, on another node and on the watcher's node, shows that name in the watcher's F3, chat and `/w` (P2-REJOIN-RENAME) |
| `scenarios_skins.py` | SE-1589: a client's skin inventory request reaches the Gateway, and the node keeps an owned skin on a painted block while it strips an unowned one (P1-SKINS) |
| `scenarios_planet.py` | voxel broadcast and journal, dual-base drilling, planet differential, vanilla conversion (with a stock server) |
| `scenarios_blocks.py` | SE1-0163: every vanilla functional block type (generated from the game's CubeBlocks definitions) through a save and a node restart; ship storage with its retrieval orders, auto-deploy switches and combat cooldowns, a store and a retrieval answered only once the WA's global save is recoverable (#1270, P3-BLK-04-DURABLE), a store, order or delete whose answer was lost (#1317, P3-BLK-04-RETRY, a node self-test section), the stored ships in a `to-vanilla` export, safe zone and contract blocks across nodes, a safe zone's player-set settings through a faction snapshot and a re-creation with the drift log (SE-1997, P3-BLK-05), an admin safe zone from the world file on every node, a safe zone block from a converted world, admin safe zones changed in game; writes a per-TypeId table |
| `scenarios_contracts.py` | SE1-0247: accepted contracts on the World Authority's ledger, settled once across nodes, node restarts and a WA failover, mod API callbacks fired once; a settled contract not offered again after a partition rollback (#1272, P3-CON-ROLLBACK); an admitted settlement whose answers were lost is paid once (#1271, P3-CON-LOST); two clients accept on one node and deliver on another |
| `scenarios_contract_crash.py` | A regular node killed around a contract: right after the World Authority admitted its Finish, and right after the transition's reward leg was answered, the restarted node pays reward and collateral once (SE-2334, P3-CON-SETTLE-CRASH; the test plugin's `/test-drop-command-responses` with `kill=1`). A courier recovered from a player save taken before its acceptance gets its package back, a later recovery from a save that has it adds none, and the delivery pays once (SE-1923, P3-CON-COURIER-ROLLBACK) |
| `scenarios_admin_sync.py` | SE-1596: an Alt-F10 Trash Removal upload on node-1 reaches node-2 and the WA within seconds and survives a node restart and a WA replacement; a weather set on node-1 and an admin client's `/weather clear` on node-2 reach every role (P2-ADMIN-SYNC) |
| `scenarios_suite.py` | suite self-checks (the test plugin, the production route surface without it) |
| `coverage.py` | which `TestPlan.md` ids are native, retired, a plan gap, or need a host capability this host lacks |
| `mixed_bench.py` | SE-2094, the precondition of an online roll-out: `--old A --new B` compares the two packages' compatibility contracts (`Docs/Compatibility.md`), then runs both builds in one cluster: the World Authority on one build with nodes on the other, a warm standby swap and a Gateway swap. Prints `MIXED-BUILD PASS\|FAIL <result file>` |
| `to_vanilla_units.py` | SE-2941, standalone (no cluster): `MagnetarWorld to-vanilla --units` on a `to-bulk` world whose grid 0 is also a unit save, renamed and moved. Passes when the export without units has the partition copy, the one with units has only the unit's copy and reports both partition copies as stale, and a torn unit save falls back to the partition copy with exit 5. SE-2993: a data root with no save files is skipped with a note beside one that has saves; alone, or as a path that is no folder, it fails the run with the root named |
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
uv run python run_suite.py P1-INF-01 P1-CTL             # a selection
uv run python run_suite.py --repeat 3 P1-CTL            # the three-pass rule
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
`to-proximity`) and `administrators`. Register it in a module's `SCENARIOS_*` table under its
`TestPlan.md` id; `run_suite.py` refuses to run while any plan id has neither a runner nor a
recorded reason.

## Offline wake draft checks

`Docs/OfflinePartitions.md` records SE-346/SE-347's acceptance matrix and limitations (historical: it describes the
offline partitions removed in SE-2946; offline units use the same compensation model).
The detached check runs without a package or game:

```sh
dotnet run --project Tools/OfflineCompensationCheck -c Release -p:RunPostBuildEvent=Never
```

Run it from the repository root.

Player authentication checks: `ClusterRegistry --self-test player-access` covers
whitelist/priority admission, ban precedence, expiry, persistence and unsupported
roles. `--self-test player-moderation` includes real HTTP scope checks and fenced
promotion-access publication. `dotnet run --project Test/PlayerModeration/PlayerModeration.csproj`
checks the actual World Authority lease overlay, manual and default baselines,
forgetting a player, replica and replacement-authority expiry, and origin fencing
without a game process.
The Cluster CLI `--self-test` checks the new policy verb against contract parity.
