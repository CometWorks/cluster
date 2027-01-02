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

`dotnet run --project Test/ReportNumbers/ReportNumbers.csproj` loads the built node plugin (Release) and checks that a
node's report leaves out a record it can't write and keeps the others.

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

A node's copy of the unit index (SE-3073): `dotnet run -c Release --project Test/UnitIndexDownload`
copies a 32 MB index from a local HTTP server into a file five times and checks the file, how much the copies
allocated and how much stays on the heap, then a cut-off and a stalled body. With `-- old` it copies the way
nodes did before, through a string and a JSON document, and the two memory checks fail. A few seconds, no game files.

The antenna graph of a large world (SE-3306): `dotnet run -c Release --project Test/AntennaGraphWire` checks that
snapshots and deltas past 4096 antennas are accepted, and that the World Authority leaves out what its receivers
would refuse, antennas of offline units first. A few seconds, no game files.

The directory of programmable blocks (SE-3307): `dotnet run -c Release --project Test/IgcEndpoints` checks that a bad
endpoint in a node's report is dropped alone, with the name of the failed check. A few seconds, no game files.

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

The oxygen of a copy made while a grid's rooms are rebuilt (SE-3460):
`dotnet run -c Release -p:RunPostBuildEvent=Never --project Test/OxygenRooms/OxygenRoomsChecks.csproj`
runs the game's own room code on 3,000 random layouts of rooms, in space and in thin air, and adds or removes walls.
It copies during the rebuild, loads the copy as the grid's new node does, and compares every cell with a copy made
after the rebuild. It prints PASS when no oxygen is lost or doubled and no copy waited on a grid without oxygen
aboard. The rooms from before, unchecked, are the known positive. Four more cases cover a grid that grows around its
old corner and a vent that goes on filling a room during the rebuild. A few seconds, no game process.

The text of a definition id asked for by many threads at once (SE-3155):
`dotnet run -c Release -p:RunPostBuildEvent=Never --project Test/DefinitionIdText/DefinitionIdTextChecks.csproj`
applies `MyDefinitionIdPatch` and has 8 threads read 20,000 new ids. With `-- game` it runs on the game's own cache
and has to fail: threads never come back. No game process.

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
`P2-VOX-RESPAWN` (SE-3339) needs the same setting. It digs a hole, kills the player and compares the hole's voxels on
both nodes and on the client after the respawn: nearby, 5 km away, with a handover, at an asteroid, and for a client
without the mod. VoxelViewProbe, a client plugin, reads the client's voxels.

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
answers delayed. `next-grant` (SE-3444) flips the unit again after a takeover that failed once the owner had stopped.
`shadow-leftover` (SE-3446) does so while the target still has an open question about the failed one.
Its SE-2880 cases unload the station (offline, nobody simulates it, then loaded on node-2 with the
offline interval credited), have the offer refused by a grant, and kill node-1 while it is parked. Its SE-2881 case
turns placement on with no player connected and checks that the Gateway unloads the idle station. Its SE-3029 cases
(`overlap-held`, `overlap-refused`, `touching-taken`) put a second station on node-2 inside the first one's blocks,
or 3 cm beside it, and check that the takeover is held or refused in the first place and goes through in the second,
with no block lost; the first two now also seat a body in the unit and check that it stays seated, and that held
announcements are not counted. `overlap-placed` (SE-3230) rests the unit inside a static station of node-2 with
placement on: the refused takeover is ordered once in two minutes, the idle unit unloads, and node-1 closes in seconds
when it is removed. It runs only by itself (`--cases overlap-placed`); `--red` shows the behavior before the fix.
`drain-idle` (SE-3231) runs by itself too: node-1 is removed while it simulates 12 idle ships with a refinery and an
assembler (`--idle-ships`). They go to node-2, node-1 closes within a minute, and they unload on node-2.
`inside-rest` puts the second station's armor into the unit's functional blocks (the
shapes decide at rest), `given-back` and `tick-fault` (SE-3379) turn `flip.auto` on and check that a grant given back, or one unit that fails in every tick, holds up no other unit, `save-fault` the same for a unit whose save fails, `shared-cells` flips a row of catwalks that shares cells with another and touches nowhere,
`inside-fly-out` flies the unit with its pilot into the ghost and stops it there with the soft wall off, as by default
(held, refused, then flown out and taken over), and with `ghost.softWallMps` at 15 `wall-stop` lets the unit drift at a
ghost at 3 m/s, and `wall-eject` flies it in at 16 m/s and stops it inside. The
two `wall-` cases are compiled only, not run yet. `push-ship`, `push-deep` and `push-arriving` (SE-3484) rest the unit inside
a static station of node-2, and it slides out before the unit, or in the last one the station, is taken over. `--red` runs the
cases with their fix switched off (`flip.resumeInPlace`, `flip.overlapShapes`, `flip.overlapGuard`, `ghost.softWallMps`,
`ghost.pushOutMps`), where they have to fail. Each case checks that the nodes' role histories never overlap in
`sim`, that one simulated copy is left, that the run count never falls below the newest surviving state, and that the station runs again.
With `--credentials` (SE-2891) the nodes run the way Quasar runs them, control on the host's LAN address with a join
and an admin token, and the rig also checks that no node refused a ghost call for a missing credential.
`python Test/unit_spare_loading_scenario.py` (SE-3066) kills a node with eight units while the hot spare's replacement is
still loading its world, and measures how long each unit is away. Red until SE-3066 is fixed: half of the units are
given to the loading node and wait for its world. No client; about 3 minutes.
`python Test/keep_running_scenario.py [--case fleet|retire] [--drones 112]` (P2-KEEP-RUNNING, SE-3262) has one client who
owns that many drones 300 km away. `fleet` checks that all stay loaded and their scripts run on, the two limits, that two slow
nodes give them up step by step, those with "online" in the name last, and none comes back before the nodes are
fast again, the owner's log-off and login, and a clean stop and start. It prints each node's sim speed, unit load and memory with
and without them. `retire` recycles a node with drones: each reaches another node by a grant.

`python Test/unit_keep_scenario.py [--cases preparing,parked]` (P2-UNIT-KEEP, SE-2969) has a client leave a station
until placement asks for its unload, and come back: while the owner still prepares the park (the unload is withdrawn,
the station is never parked and the client sees it in every sample) and once the owner has parked it (the offer is
refused and the owner thaws it).
`python Test/regroup_answer_scenario.py [--cases ship,pilot,split,closed]` (P2-REGROUP-ANSWER, SE-3102) loses the answer
to a regroup the Registry took. A ship docks and leaves again before the node sends the regroup once more, empty and with
the player in its seat; it undocks; it undocks and is deleted. Each time the ship must have a row and a new save within
20 s, or stay deleted, and the other node must load the ships from their saves once their node is killed. With `--stop`
(P2-REGROUP-ANSWER-STOP) no answer gets through and the cluster stops cleanly: the stop must end in its time and lose no
grid.
The `P2-STAYHOME-*` rows (`Test/stay_home_scenario.py`, SE-3063) run on the two-region rig with the delay on. A player
of the far region respawns at a station that stays home, docks at it, has its node recycled, finds it saved on a far
node after a restart, and meets it with no home node serving and with `unit.stayHome` off.
In `P2-STAYHOME-QUICK` it changes its mind on the respawn screen: several stations and a drop pod in quick succession,
and Respawn while its session is under way. `CLUSTER_TEST_QUICK=name,...` runs some of the sequences.
`P2-STAYHOME-ROOMS` (SE-3104) does that while the node its session leaves is slow or dies (`/debug/respawn-fault` of the
test plugin), dies itself right after a change of node (once more right after that respawn, too), and selects a station
that moves, is refused or is gone. `CLUSTER_TEST_ROUNDS=N` repeats the sequences, `CLUSTER_TEST_QUICK` picks them by name.
With `CLUSTER_MR_CLIENT_REGION` the player joins through the far region's relay, 220 ms from the home region.
The legs `broken`, `broken_left` and `broken_lost` of `P2-KEEP-VIEW` (`CLUSTER_TEST_KEEP_LEGS`, SE-3143) have a ship break
apart on the target while its pilot's seat comes back; in the last two the pilot leaves the seat, or loses it, right
before the first node drops its copy. After each of them the player has to move and to sit down in another ship.
`CLUSTER_TEST_KEEP_SURVIVAL=1` runs them in a Survival world. In `broken_lost` the pilot dies there, with the cockpit.
In `broken_hop` the player leaves the seat and goes on to the other node at once.
In `broken_crew` another player sits in a seat that stays with the ship and
flies it on. In `remote` the ship stays whole, and its pilot flies another grid by remote control meanwhile. Run at most
two of them in one run.
In the `P2-STAYHOME-BASE*` rows (SE-3098) it selects a station and then a base in its own region with others there: the
base stays, unless its node retires. In `P2-STAYHOME-VISIT` (SE-3377) it selects a base of the other region where a
friend stands: the base stays with the friend, and the player comes to it.
`python Test/unit_respawn_scenario.py [--cases ...]` (P2-UNIT-RESPAWN, SE-2911) has a player with no client respawn at
the medical room of a unit: offline, simulated on the other node, switched off, and pinned to the other node. The
first two check that the player is alive on its own node within 10 s; the last two that the node gives the request up
and shows the respawn screen again. Its `idle` case (SE-2970) requests the respawn while the unit's idle unload is
pending: the summons withdraws the unload, the owner never parks the unit and the player is alive within 35 s.
`--cases retiring` (SE-2981) runs alone, with node control and a hot spare: it recycles the owner node first, and
placement grants the station to the hot spare. The summons gets it by a grant and the player is alive within 20 s.
`python Test/flight_handover_scenario.py [--flights ...] [--by flip|rotation|contact] [--proxies] [--off]` (P2-FLIGHT-HANDOVER,
SE-3050) has ships fly themselves, by a script or by AI blocks, and change nodes in mid-flight. Each flies against equal
ships that change no node, and has to keep their points, times and path. The `restart` flight has a script whose memory
can't be carried: its ship has to brake. In `timers` and `trigger` timer blocks count down and trigger themselves, and
have to go on. With `--off` (`flip.scriptMemory`, `flip.autopilotState` and `flip.brakeRestarted` false) the
script-flown ships fly off with their overrides on, as on every build before it. No client. Five flights run at a time,
about 3 minutes each time. The script memory codec has a check without a game (a second):
`dotnet run -c Release -p:RunPostBuildEvent=Never --project Test/ScriptMemory`.
`python Test/script_memory_scenario.py [--cases far,offline,handover,stop]` (P2-SCRIPT-MEMORY, SE-3232) has one client own
a parked ship with a script, a ship flown by a script and one on an AI patrol. The owner goes 6 km away, logs off, comes
back, the ships change nodes, and the cluster stops cleanly and starts again. Each time the script's fields, its
`Storage` and the flight have to go on where they were.
`python Test/flight_failures_scenario.py --case refused|rebuilt|crash|player|pilot [--off] [--set KEY=VALUE]` (SE-3050,
SE-3064) has the same ships meet a failure in flight. `refused`: the target node finds an overlap and doesn't start the
ship, so its node takes it back, goes on with the script's memory and docks the ship at a station; the node has to
survive that. `rebuilt` is the same without the ship that is taken back in place, `pilot` with a client flying the ship.
`crash`: the ship's node is killed, and the ship has to brake where the other node loads it. `player`: the node is
recycled with a player beside the ships. One case per run, 2 to 7 minutes each.
`python Test/group_move_scenario.py [--on-foot] [--drones 6]` (P2-GROUP-MOVE, SE-3293): two clients on one node, 20 km apart, each
with stations around it, and a load budget below the node's measured load. With `unit.groupMoves` false both stay;
with it on, one player and every unit near it end up on the other node, no client is reconnected and nothing comes
back.
With `--drones` the first player also has drones far away that keep running: every unit moves once at most, both nodes
end up within the budget and all drones stay loaded.
`python Test/group_crowd_scenario.py [--minutes 16]` (P2-GROUP-CROWD, SE-3293): seven clients in seven places, six of
them on one of four nodes, with scripts that burn more game time than a frame has. It shows with the production timings
that the groups leave the slow node one by one, that the switch works on a running cluster, and that nothing moves
afterwards. Two pilots steer all the time, four groups have a docked ship. Needs about 40 GB of memory and half an hour.
`python Test/start_split_scenario.py [--ships 30] [--blocks 3000] [--watch 240] [--clients 2]` (P2-START-SPLIT, SE-3439):
a cluster of three nodes with many loaded grids stops and starts, with `unit.startSplit` off and then on. It compares
the blocks per node and the time until every node runs at 0.95 or more, and checks that no unit is on two nodes, that
close and docked ships start together, and that a seated player and one on foot join where their ships are. In a third
start the node of the ship serves late, and the player on foot, who asks to join before, waits for it.
`python Test/unit_sent_away_scenario.py` (P2-UNIT-SENT-AWAY, SE-3364): a station leaves an overloaded node, and its player
comes nearer. The station stays away while the player is 300 m from it, comes when the player stands at it, where the
player's grinder has to work, and comes after the quiet time otherwise.

`python Test/flyover_scenario.py` (P2-FLYOVER, SE-3055) needs one client. The player's ship is pushed past a base of another
node at 80 m/s: no station, parked ship or working ship of the base may change its node. Without the rule (`unit.passMps`
0) units of the base go along, and with it the base still comes to a player who slows down beside it. About six minutes.
`python Test/near_pass_scenario.py` (P2-NEAR-PASS, SE-3055), one client: the same with a big ship, whose path comes within
150 m of a small parked ship and 260 m of a station. The ship goes to their node and they stay. About five minutes.

`python Test/unit_contact_scenario.py [--cases base,headon,flyby,swarm,rest,dock]` (P2-UNIT-CONTACT, SE-3026): a ship is
the test station spawned as a dynamic grid and pushed at a set velocity. The first four cases have no client. A ship of node-2 flies at a station
of node-1 at 90 m/s, and two ships of two nodes fly at each other at 50 m/s each: the Gateway grants one unit on a
contact course and one node simulates both while the gap between their spheres is still open. A ship that passes the
station 600 m to the side, beyond a pilot's reach at that speed, stays on its node. `swarm` (SE-3476) flies four ships back and forth between one
ship of each node: with `unit.contactSwarm=false` they change nodes at each end, with the default all six come onto one
node and stay. `rest` and `dock` have two
clients: one seated in its ship, the other on foot beside a station of the other node, 12 m from the ship. With
`unit.contactAtRest=false` the two units stay on two nodes; with the default one of them is granted as parked before
anything moves, and the ship pushed at the station at 3 m/s is stopped by it. `--cases rider` runs alone: the ship is
moved between the two nodes with its pilot aboard while client 2 is 400 m from it. With `unit.keepMoved=false`
placement gives it back to client 2's node in at least one of up to 10 rounds, with the default in none of 10.
`python Test/large_move_scenario.py` (P2-LARGE-MOVE, SE-3377): a base of 12,000 blocks with 12 projectors, each holding a
large blueprint, moves to the other node and back over a link with 105 ms round trip. No attempt may fail, the base stands
still for at most 5 s, and it arrives whole. `P2-LARGE-MOVE-REGION` does the same between two regions on the multi-region
rig, where `CLUSTER_MR_RATE_MBIT` limits the bandwidth.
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
`python Test/first_login_scenario.py` (P2-FIRST-LOGIN, SE-2849) checks what a player has after a login on a node that has
not had them since its start: three GPS markers and a faction reputation on the client, and the controls of the ship the
player logged off in. It joins again with the ship loaded, with the ship offline, with the ship on the other node, after
a restart of the cluster, and with a message of the day over the game. `CLUSTER_TEST_LOGIN` picks the steps
(`rejoin,unloaded,other,restart,message`).
`python Test/login_unloading_scenario.py` (P2-LOGIN-UNLOADING, SE-2849) logs a player in while the ship they sit in
unloads. The player gets the respawn screen. Joining again changes nothing while the ship is offline (a NOTE line, no
check). With the ship loaded before the join the player is back in the seat with every item. After a click on Respawn
the old body goes once the ship loads, and one bag at the ship holds what it carried. `CLUSTER_TEST_LOGIN=bag` runs the
last part alone.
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
back. It checks that node-1 applies the hits, that the block damage is equal on both nodes, that the turret, with Target
Neutrals off, holds its fire while the wall belongs to its own owner (SE-3437), and that the shots beyond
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
proposed option defaults.
`python Test/ghost_seat_request_scenario.py` (P2-GHOST-SEAT-REQUEST, SE-3032) has one client press use at the seats of
a ship that another node simulates. With the hop off, each seat is refused and the player stays free to move. With the
hop on, the player ends up in the seat on the ship's node and flies the ship. A player beside their own parked ship
gets the seat once the ship and the station are on one node. The times until then are printed. While an administrator
pins the station to its node, each press is refused and the player is told that the seat is on another server.
`python Test/gear_relock_scenario.py` (P2-GEAR-RELOCK, SE-2432) needs no client. Ships locked to the ground and to a
generated asteroid go offline and are loaded on the other node, twice, then flip with their grids built again, then come
back from a clean restart. After each start they are locked to the same body and have not moved, and a ship whose gear
was unlocked is still unlocked.
`python Test/room_copy_scenario.py` (P2-ROOM-COPY, SE-3460) needs no client. Blocks are added to a ship all the time
while it goes to the other node and back, so that it is copied during the rebuilds of its rooms. A sealed room keeps
its oxygen over each change, and a room whose last wall block was placed just before the first one is airtight and
empty on the new node.
`python Test/retiring_body_scenario.py --body aboard` (P2-RETIRING-BODY, SE-3095) logs a client off on the deck of its
ship and recycles the ship's node. The node has to close once the ship and the body are gone from it, not after the
drain's patience of 5 minutes. With `--removed --login 30` the body is removed while the player is away, and the login
has to end on the respawn screen without a forced reconnect.
`python Test/body_alone_scenario.py` (P2-BODY-ALONE, SE-3398) floats a client between stations and a ship of 10,000 blocks
with broadcast controllers and antennas, and recycles their node, so that the body goes alone to a hot spare that has none
of them. No grid may stand still for over 3 s on the client's screen, and none is built in one frame. With `--late` the
spare builds slowly and waits only 2 s for a shadow: the builds under way have to be hurried, not started again.
`python Test/ghost_characters_scenario.py` (P2-GHOST-CHARACTERS, SE-3032) runs on the
Earth fixture with two rendering clients: node-2 shows the second client a ghost of the first client's character,
which node-1 simulates. It checks that the stock client lists the ghost where the character is and follows it while it
runs, sprints, crouches and flies at 10, 50, 200 and 500 m, that a fixed gun, a turret and a ramming ship reach the
ghost's damage call while the body takes none of it, that the ghost keeps its height on a block node-2 only shows, and
`python Test/ghost_pilot_scenario.py` (P2-GHOST-PILOT, SE-3032) seats the first client in a ship of node-1 and reads
from the second client who sits there, first with both on node-1 as the control, then from node-2: each kind of seat, an
attempt to take the occupied seat, leaving it, a rebuild of the ghost, `ghostCharacter.pilots=false`, node-2 taking the
ship over with its pilot and giving it back, the pilot moving to node-2 and back, a logout in the seat, an NPC pilot,
a death in the seat and a gun fired at the pilot. `--off` runs it with the key off from the start,
`--crowd` measures 30 seated NPCs on the viewer.
`CONVERT_SOURCE_BUILD=OLD python Test/old_build_return_scenario.py [--stop clean|kill]` (P2-OLD-BUILD-RETURN, SE-3067)
answers whether a release can be rolled back without a backup: the old build makes a world, the build under test plays on
in it, and the old build starts on what that saved. It compares every grid field by field, and the accounts, contracts,
texts and both players' bodies. `OLD` is an unpacked package with its test plugin in `test-plugin/`.
`python Test/stored_saves_scenario.py [--rounds 8]` (P2-STORED-SAVES, SE-3427) covers saves whose bodies only
`registry.db` has: a ship loaded from its offline save, one restored from the save kept at its end, an online backup and
a start from it, and a Gateway killed again and again while saves are written. Every ship is compared field by field.
`python Test/ghost_character_blasts_scenario.py [--kinds dose,near]`
(P2-GHOST-CHARACTER-BLASTS, SE-3032) uses the same world and clients and sets off explosions at that character from
node-2 and, as the control, from node-1: a blast of a set size, a rocket 3 m beside it, a rocket at it and a warhead
at 10 m. It checks that node-1 has one explosion each time and that the health lost is what the game takes for it. It
also checks the friendly fire rules, that `explosion.relay` off costs no health, who gets a kill, and that a shell
flies on through a ghost.

The same drain with players: `rotation_aboard_scenario.py --idle-ships 12` recycles the node under a player standing on
a ship, and `SE2943_IDLE_SHIPS=12` adds idle ships to the `rotate` case of `P2-UNITS-ONLY-REGION` on the two-region rig.
With `--player seated` (SE-3416) the player sits in a base of 3,000 blocks that the next node has to build again.

The SE-3064 cases of `flip_scenario.py` (suite row `P2-TAKE-BACK-BODIES`) check the blocks that have physics bodies of their own, such as
connectors and doors: a large and a small ship refused with `overlap` and taken back three times, one with a ship
docked, and a connector whose body is gone when its queued update runs.

`python Test/pit_scenario.py [--arm push|stay|force] [--cases ...]` (SE-3484, suite row `P2-PIT`) puts ships of node-1
into a grinder pit of node-2 on the Earth fixture and checks that they slide out, arrive on node-2 and lose no block:
small and large ones, several at once, a large pit, one on thrusters, one that its autopilot holds in place, one with a
rotor, a docked pair, and one with a player in it (that case starts a client). Others have to stay: somebody stands
beside the ship or comes near while it slides, node-2 never takes it, or its landing gear is locked to the ground.
Three cases check that a ship keeps to the safe zone it is in, and that one partly in a zone still gets out.
`--arm stay` shows the behavior before the change, and `--arm force` what a takeover inside the pit does.

`python Test/arrival_scenario.py [--arm back|stay] [--cases ...]` (SE-3526, suite row `P2-ARRIVAL`) flies ships with
magnetic plates at 60 and 100 m/s into the glass of hollow, closed stations and then pulls them away: one that hardly
moves is stuck. Station and ship are on one node, one of them changes nodes during the approach, or the Gateway brings
the two together. Ships that land in front of the glass, and those locked to it, must not be moved. Nor must a ship that
floats in a carrier while both brake, and one that jumps to the other side of a station. `--arm stay` shows the behavior
before the change. With `ARRIVAL_PERFORMANCE_CFG` the nodes use that configuration of the Performance plugin.

The SE-3069 cases (suite row `P2-START-BODIES`) start a ship in place on node-2 and check that its blocks' bodies are
whole there and stay with the ship in flight. The large and the small ship then collect real ore, and the small one
merges with another ship. A ship that was merged before the flip stays merged until its merge blocks are switched off,
and a collector and a merge block that were switched off stay off.

`python Test/ghost_end_scenario.py [--cases ...]` (P2-GHOST-END, SE-2849) needs no client. A unit is deleted, closed or
merged after node-2 refused it or gave its grant back, one grid of a living unit is deleted (after a flip, and as a
docked ship), or a unit is unloaded, also on a node it left before (SE-3169): the ghost on the other node goes within
25 s, that of an unloaded unit after a minute and within 90 s. All 20 ghosts stay while node-1 or the Gateway hangs for
30 s and through a Gateway kill and a planned Gateway swap. The case `moved-on` (SE-3336) starts a third node: a unit goes
from node-1 to node-2 and on to node-3, and node-1's ghost must follow it there without a refused snapshot.
`moved-on-many`, `moved-on-near` and `moved-on-unloaded` (SE-3359) do it with a unit of 80 grids: with no player near, with
a viewer who comes to node-1's shells as the unit moves on, and with the unit unloaded right after. They count the refused
snapshots and their log lines on each node. `moved-on-client` and `moved-on-arrival` do the same with a stock client and
placement on; they run only when named.

`python Test/ghost_leftover_scenario.py` (P2-GHOST-LEFTOVER, SE-3169) has one client and three nodes. A station leaves the
player's node and goes offline. When the player later comes to its old place, the copy it left behind must be gone: it can't
be seen, ground or shot, also when the station has gone on to a third node. One that is still offline is loaded
for the player, who can then use it. When the node of a station in view is killed, the station must not vanish until
another node has loaded it.

`python Test/changes_scenario.py [--flips 54]` (P2-CHANGES, SE-3168) needs no client. Two ships whose blocks change all the
time fly back and forth. At each start the target compares every block's bytes, and the ship it then simulates field by
field, with the state the owner stopped with. One difference is allowed: the game puts a rotor's top that is more than 1 cm
off its rotor back into place when it attaches it, after a load as well as after a flip. So the top alone may be as far off
as the state has it off its rotor, or 2 cm, and turn up to 0.5 rad/s slower or faster. These flips are counted as "top
aligned". `--yaw 179` turns the ships before each flip, which makes the state as wrong as it gets: the game sends an
orientation as three parts of a quaternion, and the fourth that follows from them is off by up to 0.2 degrees there.

Both rounds of changes also fail when a node refuses an end marker or a start throws: the source repeats the marker, so the
flip ends well and nothing else shows it.

`python Test/keep_view_scenario.py --legs pistons` (SE-3168) flies a player's ship with a piston of each type and a
landing gear that holds a plate, a station with pistons and a bare piston, ten times there and back. The nodes run
without the Bugfixes plugin, whose guard in the game's piston code hides a start that attaches a top too early. `--legs
pistons_plate` seats the player in the plate, which stays while the ship is built again.

`CLUSTER_TEST_KEEP_LEGS=built_late CLUSTER_TEST_KEEP_SHIP_EXTRA=3000` with P2-KEEP-VIEW (SE-3416) moves a seated player's
ship that the target builds again after each stop, and checks that the player's session follows it. The second player
stands on the ship, then sits on its subgrid, and at last a seat never takes its pilot. `CLUSTER_TEST_KEEP_LATE` picks some
of these: alone, standing, long, subgrid, held. With `long` the ship counts as started only after 12 s (SE-3431).

`python Test/keep_view_scenario.py --legs fresh` (SE-3200) builds a grid of 6,000 blocks and changes the player's node while
the client's confirmation of it is still missing: the probe in the client holds it back. The grid has to stay on the
screen and be right on the new node. Other rounds go back at once, change with the player in the new grid's seat, have the
old node ignore the confirmation, withhold the grid from the client, have the client never confirm it, freeze the old node
for 16 s and kill gateway-rs during the change. `CLUSTER_TEST_KEEP_LOSE=1` has the client lose the removals, which the
checks at the end must find. The round `early0` seats the player before its client has the grid, which crashes the client
(SE-3204), so it only runs when asked for.

`python Test/changes_view_scenario.py [--rounds 3]` (P2-CHANGES-VIEW, SE-3168) puts three clients with KeepViewProbe near
such ships: a passenger, one player on the node the ships fly to and one on the node they leave. After every start, and
after one change of each kind, each client's copies are compared with the nodes'. Kinds of fields that a client shows
differently before any flip are left out, and the run prints them. An inventory's items reach a client as the difference to
what the node takes for the client's items, so those two are compared. `--late` moves the docked floor 3 s after its
passenger at the first change. `--stacks N` only changes the stacks of a container that the player closed, N rounds long.
`--ghosts N` changes the items of containers while the next node has an older ghost of them (SE-3245). Two players go to that
node, and both have to show the items as they are, before that and once the containers follow. In between they show the
ghost's items, which are as old as the ghost: that counts as known (SE-3248), and any other list is red. `--moves N` adds items to a
container while two players and then its ship change the node. `--logins N` adds them while the player logs in. Each full run
also makes an amount and a number of stacks wrong on purpose, and the comparison has to report both.

`CLUSTER_TEST_KEEP_LEGS=frames CLUSTER_TEST_KEEP_EXTRA=10000 CLUSTER_TEST_KEEP_STACKS=1` with P2-KEEP-VIEW measures what a
change of the node costs beside a station with 1,000 full containers: the size of the client's state, how long the capture and
the adoption take, and the longest frames of both nodes.

`python Test/keep_view_scenario.py --legs loading,leftovers` lets a large station fall apart while a client is still being sent it, and
then writes a new text to all its panels. A panel whose component lost its block doesn't show the text (SE-3244): that is
counted as known, and every other panel has to show it. A dead panel's lines from `/replication-trace` are printed.
`CLUSTER_TEST_KEEP_KNOWN=0` is for a build with a fix: every panel has to show its text then, and no object at the client may
belong to a block that is gone. The panels are also switched off and on, and `WAITS` lines tell how long after a piece its
blocks were there.

`python Test/dock_time_scenario.py [--flips 8]` (P2-DOCK-TIME, SE-3168) needs no client. Ships of 1,000, 3,000 and 8,000
blocks, docked and free, fly there and back. It prints how long each start takes and checks that the connectors hold, pass
items on, undock and dock again.

`python Test/apply_twins_scenario.py` (P2-APPLY-TWINS, SE-3168) needs no client. One node takes a block of every class and
changes every value the appliers can set in place, once in place and once by building the block again. It fails on every field
that differs then, except those HARMLESS in the file explains. Run it after a change to `DeltaAppliers.cs`.

`python Test/sync_defaults_scenario.py` (P2-SYNC-DEFAULTS, SE-3168) needs no client. It builds every block class from a save
with other values than the defaults, and lists the synced values the game leaves at their default: a client that kept its
copy would take such a default for a change. HARMLESS in the file says why the others don't matter.

`python Test/ghost_money_scenario.py` (P2-GHOST-MONEY, SE-2849) runs the requests that move money or items (contracts,
store, cash, safe zone, building, hand tools) once at a station of the player's node, where each must work, and once at
the ghost of another node's station, where nothing may change. `--expect-old` prints what an older build loses.

`OLD_PACKAGE=folder python Test/unit_back_scenario.py` stops the new package cleanly and starts an older one on its state:
an offline station with a safe zone and two bags must load with all of them. `back_scenario.py` does the same with a client
in a ship. `OLD_PACKAGE=folder python Test/mix_refused_scenario.py` checks that a node of another release is refused, both
ways round.

`python Test/antenna_cap_scenario.py` (SE-3306) has one client at the end. With 5000 antennas on offline
stations no node may refuse the antenna graph, both have all of it, and chat lines arrive within 2 s. It also restarts a
node with that graph; until the node has it, chat may take 5 s.

`python Test/start_stall_scenario.py` (P2-START-STALL, SE-3181) needs no client. A step of 80 s in a node's start is no
stall; once the node has started, the Registry closes it for a step of 70 s.

`python Test/offline_encounters_scenario.py` (P2-OFFLINE-ENCOUNTERS, SE-2130) needs no client and no MES: the test plugin
spawns NPC grids with the record MES writes. Two nodes ask for places in the same cube of space at once, and the cleanup
of offline encounters goes down to its limit while a unit is called up and the Gateway is killed. A few minutes. Run it
with `--control-address` and a LAN address of the machine as well: on loopback the Gateway asks for no token (SE-3344).
`python Test/offline_cache_files_scenario.py` (P2-OFFLINE-CACHE-FILES, SE-3157) needs no client. A parked station must get its
offline production on a node whose mod folder has the game's own `B5` copies in it, and none where a mod file changed. A
profile with a content hash of the older format is credited once. The station is each time the first unit that the started
node loads (SE-3156). About five minutes.

`python Test/unit_antennas_scenario.py [--units 300]` (SE-2849) needs no client. A node with hundreds of units that have
antennas must keep its frames under `--limit` ms.

`python Test/docked_return_scenario.py` (P2-DOCKED-RETURN, SE-3458) needs no client. A ship docked to a base, one locked
to it by a gear and one by a magnetic plate go to the other node and back, twice, with each grid as the unit's root in
turn. After every start all are locked and their links are in the physics world, and at the end they move with the base.
A link that leaves the physics world comes back, and a ship 500 m from what it is locked to lets go. A pair that a save
has docked 5 km apart undocks and becomes two units. `chain` adds a third ship docked on top of the docked one and has
the node keep all grids, build only the third ship again, or only the base. `undocked` undocks the ship on node-2 right
before the unit goes home, and it has to stay undocked. `stale` has pairs whose lock is there but whose link is not, and
nothing may be thrown when they are loaded, when the base's body enters a physics world anew and when the base becomes a
station. `jump` has the base jump with its docked ship, also with the link lost or the two far apart. `fast` flies the
unit at 100 m/s through four node changes and a load from a save, and it has to stay docked. `P2-DOCKED-RETURN-REGION`
runs `chain` across a region border on the multi-region rig: `CLUSTER_MR_REGIONS=1 .venv/bin/python multiregion/rig.py
--bed netns --delay on P2-DOCKED-RETURN-REGION`.

`python Test/docked_names_scenario.py` (P2-DOCKED-NAMES, SE-3292) has one client. Three drones are docked to a platform
on each node when the player logs in. Once undocked, each has to have a row of its own in the remote access list.

`python Test/plugin_stop_scenario.py [--rounds N]` (P2-PLUGIN-STOP, SE-3353) needs no client. The test plugin listens to
`ServerControl.Terminating` with a handler that is quick, needs 3 s or hangs. A recycled node and every process of a
stopping cluster call it before the final save, wait for it, and leave a hanging one behind at the limit. Its record
`times` compares the stop times of two builds.

`python Test/self_test_scenario.py` runs every section of the plugin's self-test on node-1 and the World Authority of a
running cluster, and the Gateway's. `python Test/package_self_tests.py` runs the self-tests of the package's own programs.

Before a release is deployed, `python Test/live_plugins_scenario.py DEPENDENCIES` starts the package with the Magnetar and
the server plugins that Quasar puts beside it on that deployment. It fails when that Magnetar isn't the version which
runs there now, and when a plugin refuses to load on a regular node or on the World Authority.
`Test/live_dependencies.sh SSH_TARGET QUASAR_DIR DEPENDENCIES` fetches those files first and only reads on the
deployment. The package itself holds neither Magnetar nor the plugins, so comparing packages can't show such a change.

Helpers of the client rows: `keep_view_hops_scenario.py` runs the legs `hops` and `hops_split` of P2-KEEP-VIEW and the
softer hit of the leg `wall`, and `lost_grids.py` lists the grids a client stopped showing, and for how long. In the test plugin,
`ReplicationTraceRoutes.cs` (`/replication-trace`) records what a node sends a client for a block and its grids.

`python Test/ghost_character_peers_scenario.py` (P2-GHOST-CHARACTER-PEERS, SE-3032) needs no client and a third node.
It checks that a plugin's `LocateEntity` answers Local for a body and Unowned for its ghost, that node-1's control
listener answers while 60 bodies come into view at once, and that node-1's ghosts stay on node-2 while node-3 hangs
(SIGSTOP) for 30 s.
