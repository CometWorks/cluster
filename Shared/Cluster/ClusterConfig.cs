using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using VRage.Utils;

namespace ClusterPlugin;

/// <summary>
/// Runtime-switchable handover knobs (HandoverImprovements.md §2). Flat string map, every knob read
/// per use so a PUT on a live node takes effect on the next phase; the gateway fans its document out
/// on PUT and hands it to a node at registration, so a relaunched node starts with the current set.
/// Defaults are "today's behaviour"; the experiment programme flips them through the API.
/// </summary>
public static class ClusterConfig
{
    private static readonly Dictionary<string, string> Defaults = new Dictionary<string, string>
    {
        // SE-2192 (MultiRegion.md §10): the region link's round trip in ms that cross-host timeouts allow for (LinkRtt
        // takes the larger of it and the measured one). 0 = the measured round trip alone. The Gateway copies the
        // deployment's regionLink.rttMs here, and the value is cluster-wide: every node, main-host ones included, scales
        // its timeouts by it and takes the async handover tee at 50 ms or more. A per-node value is a follow-up.
        ["regionLink.rttMs"] = "0",
        // Harmony ids, comma separated, of plugins whose patches may run on several builders at once. Performance:
        // its patch on MyCubeGrid.AddCubeBlock only invalidates a conveyor cache behind a reader-writer lock.
        ["import.stagePlainTrusted"] = "Performance",
        // T-0397: fsync every global-save replica before registering the holder (today). false = kernel writeback; a
        // torn copy fails its checksum where it is read and the reader takes another holder.
        ["replica.globalFsync"] = "true",
        // T-0399: the replication worker, when it has no copy to make, re-reads one global-save copy this node holds (its
        // host's, on the host's scrubber in store mode) every N seconds and withdraws one that no longer verifies, so a copy
        // torn or rotted after its install stops counting as a holder. 0 = off. Read per check.
        ["replica.scrubSeconds"] = "6",
        // SE-1346, read by the WORLD AUTHORITY: seconds between its Periodic global saves (default 60). Tests set a few
        // seconds so global save retention can be watched without waiting minutes. Read per check, so a change applies at once.
        ["wa.globalSaveSeconds"] = "60",
        // SE-3353: how long a closing node waits for the other plugins' stop (ServerControl.Terminating) before it reports
        // Empty, counted from the close, so it runs beside the final saves. 0 = plugins are not told. Read at the close.
        ["drain.pluginStopSeconds"] = "10",
        // SE-1382, read by the WORLD AUTHORITY every 2 s: one heap dump (dotnet-dump readable) when its managed heap first passes
        // heapDumpMb, and exit 6 when it passes heapLimitMb, so Host restarts it before it takes the host's memory. Its heap is
        // 1.2-1.7 GB in a 100-trader soak; the one that grew to 67 GB froze the host. 0 = off.
        ["wa.heapDumpMb"] = "12288",
        ["wa.heapLimitMb"] = "16384",
        // SE-2726: a full collection of the last this many seconds, the runtime's own or one the watch forced, gives the
        // live heap the marks are checked against; only without one, or with one past a mark, is a collection forced
        // (at most every 30 s). 0 = force one every 30 s while the counted heap is past a mark, as before.
        ["wa.heapRecentSeconds"] = "300",
        // SE-2849, ghost grids (GhostGrids.cs). The source sends a movement record when the receiver's prediction is off by
        // feedErrorCm or feedErrorMilliradians, when the thrust (or gyro) acceleration changed by feedAccelDeltaCm per s^2
        // (a tenth of it in rad/s^2), never more often than feedMinMs and at least every feedMaxMs. A subscription lasts
        // leaseSeconds unless renewed (the receiver renews every 3 s). The receiver predicts at most maxExtrapolationMs past
        // the last record and then holds the ghost. Its clients get the pose predicted for each snapshot, while the entity on
        // the node moves every poseFrames frames (shellPoseFrames for a shell), its blocks that keep their own world matrix
        // every childrenEvery-th move (each move when it comes to rest). A ghost gets its full block list within
        // weaponRangeMeters of a player on this node, or with keepEntity within 1.2 times the game's sync distance if that
        // is more (10 % hysteresis), and the shell once no player was that near for shellAfterSeconds.
        // testDelayMs/testJitterMs (one way, a normal sample, 0 in production) hold each received batch back, in order;
        // sampleGrid records the true and the ghost's position of that source grid id every frame for the bench.
        ["ghost.feedErrorCm"] = "20",
        ["ghost.feedErrorMilliradians"] = "5",
        ["ghost.feedAccelDeltaCm"] = "50",
        ["ghost.feedMinMs"] = "50",
        ["ghost.feedMaxMs"] = "2000",
        ["ghost.leaseSeconds"] = "10",
        ["ghost.maxExtrapolationMs"] = "3000",
        ["ghost.poseFrames"] = "10",
        ["ghost.shellPoseFrames"] = "30",
        ["ghost.childrenEvery"] = "6",
        ["ghost.weaponRangeMeters"] = "2000",
        ["ghost.shellAfterSeconds"] = "60",
        // SE-3161: how long a frame may build ghosts, in ms. A grid takes 0.1 ms per block. 0 = each in one frame.
        ["ghost.buildMs"] = "10",
        // SE-2916: a unit's grid keeps its entity through ghost, shadow, sim and stop on a node (GhostGrids.Keep.cs), and
        // a ghost changes between shell and full only beyond the game's sync distance (SE-3033). False builds it again at
        // each switch and changes the detail at weaponRangeMeters.
        ["ghost.keepEntity"] = "true",
        // SE-3033: a grid built in place of one the clients had (a ghost rebuilt, a unit started from its shadow or its
        // save), and a ghost that starts to move, is sent at the game's high priority for this many frames, so the
        // clients' new copy moves after a few frames and not after one to four seconds. 0 = off.
        ["ghost.replaceBoostFrames"] = "180",
        // SE-3032: ghost characters (GhostCharacters.cs). enabled=false builds, feeds and accepts none. A character is
        // sampled every feedFrames frames for each node that shows it; a ghost with no sample for lostMs is closed, and
        // between samples it moves on by its velocity for at most maxExtrapolationMs.
        ["ghostCharacter.enabled"] = "true",
        // The Registry lists a node the bodies of other nodes within this range of its players and units; 0: none.
        ["ghostCharacter.rangeMeters"] = "3000",
        ["ghostCharacter.feedFrames"] = "4",
        ["ghostCharacter.lostMs"] = "2000",
        ["ghostCharacter.maxExtrapolationMs"] = "500",
        // The pilot in a ghost's seat (GhostCharacters.Seat.cs); false: a ghost's seats stay empty. A client that has
        // the ghost when someone sits down must get the pilot as an entity first: it stands at the seat until every
        // such client has it, at most pilotAttachMs.
        ["ghostCharacter.pilots"] = "true",
        ["ghostCharacter.pilotAttachMs"] = "1500",
        // SE-3032: damage to a ghost character goes to the node that simulates the body (GhostCharacters.Hits.cs).
        // hitRelay=false: a ghost takes no damage and none is sent or applied. The simulating node refuses a hit whose
        // victim was shown further than hitToleranceCm from where it was (0: no check), and more than maxHitsPerSecond
        // hits from one node or on one character (0: no cap).
        ["ghostCharacter.hitRelay"] = "true",
        ["ghostCharacter.hitToleranceCm"] = "100",
        ["ghostCharacter.maxHitsPerSecond"] = "1000",
        ["ghost.testDelayMs"] = "0",
        ["ghost.testJitterMs"] = "0",
        ["ghost.sampleGrid"] = "0",
        // SE-2916, tests: "x,y,z" puts a viewer there on every node, as a player would be for the detail switches.
        ["ghost.testViewerAt"] = "",
        // SE-2853: a hit on a ghost counts as the shooter saw it while the displayed pose was within this distance of the
        // truth at the hit point; the simulating node keeps this much pose history for the rewind.
        ["ghost.hitToleranceCm"] = "300",
        ["ghost.hitHistoryMs"] = "2000",
        // SE-2860: a missile (rocket, shell, railgun slug, torpedo) on course for a ghost is handed to the node that
        // simulates it (GhostGrids.Missiles.cs); false leaves every missile on the node that fired it, where it flies
        // through ghosts. The course counts when it passes a ghost's box within the margin plus the blast radius.
        ["missile.handover"] = "true",
        ["missile.courseMarginMeters"] = "10",
        // SE-2860: an explosion is copied to every node with a ghost within relayMeters of it (GhostGrids.Weapons.cs):
        // that node damages what it simulates and shows it to its clients. false leaves an explosion on its node.
        ["explosion.relay"] = "true",
        ["explosion.relayMeters"] = "3000",
        // SE-2860: a ghost's blocks shield what is behind them from a blast, as the grid would on its own node; false
        // leaves a blast's rays to Havok, where a ghost has no body.
        ["explosion.ghostShield"] = "true",
        // SE-2860: true makes an explosion take the grids in its sphere nearest first (GhostGrids.BlastOrder), so a
        // grid's damage does not depend on the order the node's pruning tree returns them in. Off by default: it
        // changes what every blast at more than one grid does compared with the stock game, where a grid that happens
        // to be taken before the one in front of it lowers that one's damage (Docs/GhostGrids.md, "The order of the
        // grids").
        ["explosion.nearestGridFirst"] = "false",
        // SE-2860: a node tells the nodes that ghost one of its grids which blocks took damage or are gone, and
        // their ghosts show it (GhostGrids.Damage.cs); false leaves a ghost as it was built.
        ["ghost.damageFeed"] = "true",
        // SE-2860: a ghost's blocks never explode, take no damage as entities and are not removed as destroyed on the
        // node that only shows them (GhostExplosionPatches.cs); false lets an armed ghost warhead inside any blast
        // on that node explode there as well.
        ["ghost.inertBlocks"] = "true",
        // SE-2851, unit shadows (GhostGrids.Shadow.cs): the owner of a granted unit sends the grant's target a state of
        // the unit every intervalMs (the headers and changed blocks of its grids). SE-2893: the owner of a unit looks at it
        // once per unit.saveSeconds or sooner on passenger changes (0 disables both) and writes its auto-save to the
        // Registry when it changed (blocks, integrity, a move of unit.saveMoveMeters, cargo mass, 5 % of stored energy)
        // or its last save is unit.saveMaxSeconds old, at most unit.savesPerSecond saves and unit.saveBytesPerSecond
        // bytes per second per node. Passenger changes save a unit at most every unit.passengerSaveSeconds.
        ["shadow.intervalMs"] = "1000",
        ["unit.saveSeconds"] = "120",
        ["unit.passengerSaveSeconds"] = "5",
        ["unit.saveMaxSeconds"] = "600",
        ["unit.saveMoveMeters"] = "10",
        ["unit.savesPerSecond"] = "4",
        ["unit.saveBytesPerSecond"] = "2097152",
        // SE-2961: the trash keeps a unit's grids and loose entities this long after they start on a node, while their
        // rotor, piston and hinge links form again.
        ["unit.arrivalGraceSeconds"] = "60",
        // SE-3016: a node builds the units it resumes (from a save or a copy it holds) for this many milliseconds per
        // frame, at least one unit, and the rest in the next frames (UnitBuildQueue). 0: no limit, all of them in
        // the frame they arrive in. The start of a flip's target at T is never held back.
        ["unit.buildBudgetMs"] = "100",
        // SE-2848: a large unit starts over several frames: each of its grids is made in slices of ghost.buildMs and enters the
        // world in a frame of its own, held like a ghost, then one frame starts them all (GhostGrids.HeldStart). At a flip it
        // is for the grids that can't be kept, and the unit stands still meanwhile. Needs flip.keepParts. False: a load adds
        // all grids in one frame, and a flip's target builds and adds them in the frame of the end marker.
        ["unit.startOverFrames"] = "true",
        // SE-2852, the flip of a unit (Docs/GhostGrids.md "The flip"): the owner announces a release this far ahead of
        // the wall time T it stops at (at least the ack's round trip plus jitter), tries this many announcements before
        // it gives the grant back, and a node holding a unit frozen (stopped without "started", a shadow without states
        // or an end marker) asks the Registry after flip.queryMs. flip.auto flips every granted unit once its shadow holds a state
        // (benches); placement asks for each flip otherwise.
        // 500 covers a cross-region link (SE-2854: 110 ms one way, 35 ms jitter); inside a region 300 is enough.
        ["flip.leadMs"] = "500",
        ["flip.attempts"] = "3",
        ["flip.queryMs"] = "5000",
        ["flip.auto"] = "false",
        // SE-3029: a flip's target makes no unit physical inside a grid it simulates (blocks interpenetrating by more than
        // flip.overlapToleranceCm, GhostGrids.StartOverlap): it holds the ack back while the unit will be inside one at
        // T, and refuses an end marker whose final state is inside one. false: every takeover starts where it lands.
        ["flip.overlapGuard"] = "true",
        ["flip.overlapToleranceCm"] = "25",
        // SE-3029: a pair at rest is decided by the shapes of the blocks that share cells, in the game's own placement
        // query (GhostGrids.ShapeOverlap), so a ship stopped inside a station is not taken over and a landed or docked
        // one is. false: at rest only a full armor cube inside a full armor cube counts.
        ["flip.overlapShapes"] = "true",
        // SE-3029: for this long after the target first answered an announcement with "overlap", such answers are not
        // counted among flip.attempts: the owner announces again at once, and the takeover comes with the first T at
        // which the unit is clear. 0: every such answer counts, and the grant goes back after flip.attempts.
        ["flip.overlapWaitSeconds"] = "30",
        // SE-3168: how long a flip waits for a target that is not ready, while the owner simulates on. The target builds the
        // missing grids of the unit's shadow over several frames for this long, then the rest at once; and announcements
        // it has not answered by T are not counted among flip.attempts. 0, or flip.keepView false: no wait.
        ["flip.readyWaitSeconds"] = "30",
        // SE-3168: a unit starts from its shadow grid by grid: its rotors attach, its pilots sit down and the mods' logic
        // starts anew on the grids that are there, and only a grid that can't be kept is built again (GhostGrids.InPlace).
        // false: a unit with several grids, a pilot or a mod's logic is built again as a whole.
        ["flip.keepParts"] = "true",
        // SE-3074: mod storage keys (GUIDs, a comma list) whose plugins read the value from the grid or block each time and
        // keep no copy of it. A change of one goes to a shadow in place; any other key's builds the grid again at the start.
        // Octahedron's cleanup rules of a grid and its wreck timer.
        ["flip.liveStorageKeys"] =
            "6b2e8f14-3c7a-4d95-b1e0-7f4a2c9d5e31,8c1f4e27-5b3a-4d60-9e7f-2a6b0c9d1e58",
        // SE-3029: a unit whose target refused to start it goes on in the entity the stop kept, with its pilot seated
        // (GhostGrids.ResumeInPlace; one grid, ghost.keepEntity on). false: it is built again from its final state.
        ["flip.resumeInPlace"] = "true",
        // SE-3050: a unit's programmable block scripts go on with their memory (ScriptMemory), and its autopilots with
        // their place in the route (AutopilotHandover). false: a script starts again from its storage and an autopilot
        // from its object builder, as a world load does.
        ["flip.scriptMemory"] = "true",
        ["flip.autopilotState"] = "true",
        // SE-3050: a unit in flight stops when a script of it that uses overrides starts again from its storage on a node
        // (ScriptMemory.Brake): thrust and gyro overrides go off and the dampeners on, before the script runs. false: it
        // flies on with what the script had set.
        ["flip.brakeRestarted"] = "true",
        // SE-3029: a ghost is solid for a unit simulated here that moves slower than this against it, m/s
        // (GhostGrids.Wall.cs): the unit is stopped before its blocks enter the ghost's cells, and one found inside is
        // put back where it last was free. The speed to turn it on with is the Registry's unit.contactWaitMps (15): faster
        // pairs are the contact rule's. 0: off, every unit passes through every ghost and the overlap guard alone keeps
        // a takeover from starting inside a grid. Off by default: the wall also stops or moves ships it should leave
        // alone (a parked ship that a ghost flies into, a ship docked to a station).
        ["ghost.softWallMps"] = "0",
        // SE-3484: a unit at rest inside a grid of another node is slid out of it at this speed (GhostGrids.PushOut.cs)
        // once its takeover was refused. 0: it stays there.
        ["ghost.pushOutMps"] = "1",
        // SE-3526: a ship that was faster than this, m/s, and went through a wall of a grid that stood all the way is put
        // back in front of it (GhostGrids.PutBack.cs). 0: it stays there.
        ["ghost.putBackMps"] = "10",
        // SE-2881: the Gateway places units (load near players, follow the nearest player's node, unload when nobody
        // is near; unit.wakeMeters, unit.idleSeconds); the owners flip what it grants. SE-2946: on by default, since
        // with the partitions gone nothing else places a unit; "false" stops the placement (tests, emergencies).
        ["unit.placement"] = "true",
        ["unit.wakeMeters"] = "3000",
        ["unit.idleSeconds"] = "120",
        // SE-2943: placement holds a unit with the living body of a joining or reconnecting player aboard (no idle unload,
        // no grant away, an offline one loads first) at most this long after the body's last report.
        ["unit.joinHoldSeconds"] = "300",
        // SE-2940: how long a join waits for a body alone whose node stopped reporting before it loads the body's save.
        ["character.lostNodeSeconds"] = "120",
        // SE-2982: a join waits at most this long for the unit's owner to build the unit its body is aboard.
        ["character.buildWaitSeconds"] = "900",
        // SE-2849: the same for a join with no save of the body, which would be refused after CLUSTER_JOIN_HOLD (120 s).
        // 0: it doesn't wait, and the player can get the respawn screen before the ship is there.
        ["character.joinBuildSeconds"] = "60",
        // SE-2940: an online body alone within this many meters of a unit another node simulates moves to that node,
        // when placement doesn't bring the unit to it within character.hopSeconds.
        ["character.hopMeters"] = "50",
        ["character.hopSeconds"] = "3",
        // SE-3189: a body that falls onto the floor of another node's ship is held there this long at most, until it is on
        // that node. 0: it falls through.
        ["character.ghostFloorSeconds"] = "10",
        // SE-3007: a client keeps its grids, and its own body, when it changes nodes or a node replaces a grid's entity;
        // changed blocks are sent as events (KeptView.cs). What the new node doesn't have after keepViewSeconds goes from
        // the client. The Gateway uses it only for a target that has the key on. false: all of it is destroyed and
        // streamed again. Works at once, without a restart. Switched on again, a node still streams what it registered
        // while the key was off.
        ["flip.keepView"] = "true",
        ["flip.keepViewSeconds"] = "10",
        // SE-3074: between two nodes of a region other than the Gateway's, the source sends the state of a player's view
        // straight to the target. false: it goes through the Gateway, twice across the link between the regions. The source
        // reads it at each change.
        ["flip.directView"] = "true",
        // SE-3072: the floating objects and bags near a unit go with it in a flip, and the clients that go along keep them.
        // false: they stay on the old node, and those clients lose them. The node the unit leaves reads it at each flip,
        // the new one when it answers the announcement: the old way unless both have it on.
        ["flip.carryLoose"] = "true",
        // SE-3032: true: a body on foot that changes nodes stays on its player's client. false: the client loses it at
        // the change and gets it streamed again by the new node. The node the body leaves reads it at each change. Turn
        // it on once every node runs a build with this key.
        ["character.keepBody"] = "false",
        // SE-3032: a body standing on a ship, or slow against it, that changes nodes with the ship arrives at its place on
        // the ship. false: at the place in the world the ship had when it stopped on the old node.
        ["character.keepPlaceOnGrid"] = "true",
        // SE-2849: a body that closes because its player lives in another one leaves its items in a bag, as a death does.
        // false: they are gone with it.
        ["character.closedBodyBag"] = "true",
        // SE-2940: a body sent with a unit's flip and not taken over within this is asked for again, and again after it.
        ["character.followRetrySeconds"] = "15",
        // SE-2913: placement's grants in flight to one node, and its loads on one node per pass, at most.
        ["unit.maxPendingMoves"] = "8",
        ["unit.endedSaveKeepHours"] = "24",
        // SE-2913: units beyond a player's near range (unit.nearMeters, or its speed times unit.nearSeconds) go to the
        // node on the player's host with the fewest units; the player's node keeps their ghosts.
        ["unit.spread"] = "true",
        ["unit.nearMeters"] = "500",
        ["unit.nearSeconds"] = "10",
        // SE-2913: a unit is spread away once it has stayed beyond its player's near range this long. SE-3335: a node also
        // has to be over its budget this long before a unit kept loaded for its owner moves.
        ["unit.spreadSeconds"] = "60",
        // SE-2913: a player at this speed or more, or aboard a unit that fast, wakes and pulls no unit (SE-2899).
        ["unit.fastMps"] = "500",
        // SE-3055: a player at this speed or more only passes: it takes no unit that is slower than this away from its
        // node, and its ship goes to the node of one it flies close to. 0: every player takes units.
        ["unit.passMps"] = "30",
        // SE-2917: a player's node sends units away only while its measured sim load is over unit.nodeLoadUs, to a
        // node that stays at 85% of it, and only when a unit's load over unit.moveHorizonSeconds pays for the move's
        // cost on the receiving node (unit.moveCostUs, times unit.moveCostOtherHost to another host; never to another
        // region).
        ["unit.nodeLoadUs"] = "600000",
        ["unit.moveCostUs"] = "150000",
        ["unit.moveHorizonSeconds"] = "120",
        ["unit.moveCostOtherHost"] = "4",
        // SE-3293: a node over its budget for unit.spreadSeconds also hands a whole group of players, far from every other
        // player, with the units around them to a node with room. A node that gave or took a group waits
        // unit.groupMoveQuietSeconds before the next one.
        ["unit.groupMoves"] = "true",
        ["unit.groupMoveQuietSeconds"] = "180",
        // SE-3439: a start divides the units that were loaded at the stop over the regular nodes of their region, by load
        // and size, once those nodes have registered. false: the first one that registers gets all of them.
        ["unit.startSplit"] = "true",
        // SE-3358: a unit that was loaded on a node or moved there stays at least this long before a rule moves it for
        // load: the receiving node may have to build it again. Other reasons still move it.
        ["unit.loadMoveQuietSeconds"] = "300",
        // SE-3262: a player's unit with power and a working programmable block, remote control or antenna loads, and stays
        // loaded, with nobody near while its owner is online: at most keepPerHost on the nodes of a host and
        // keepPerPlayer of a player, 0 in either for none. Those with keepWord in a grid's name come first; a player can
        // set another word. Next come those with a programmable block or remote control, last those with only an
        // antenna. A node takes one only up to keepStartShare of unit.nodeLoadUs. It counts as slow while its
        // simulation speed is under keepSlowSim. Slow for more than keepSlowShare of the last keepWindowSeconds, it
        // pauses keepStepUnits of them per keepStepSeconds; it takes new ones, as many per step, at keepSteadyShare or
        // less. A paused unit waits keepCooldownSeconds or longer. A host with less free memory than keepStartFreeMb
        // takes none, one with less than keepStopFreeMb pauses some.
        ["unit.keepPerHost"] = "9999",
        ["unit.keepPerPlayer"] = "9999",
        ["unit.keepWord"] = "Online",
        ["unit.keepStartShare"] = "0.85",
        ["unit.keepSlowSim"] = "0.95",
        ["unit.keepSlowShare"] = "0.5",
        ["unit.keepSteadyShare"] = "0.1",
        ["unit.keepWindowSeconds"] = "300",
        ["unit.keepStepSeconds"] = "10",
        ["unit.keepStepUnits"] = "2",
        ["unit.keepCooldownSeconds"] = "600",
        ["unit.keepStartFreeMb"] = "16384",
        ["unit.keepStopFreeMb"] = "8192",
        // SE-2898: a unit loads without waking resting physics, its own or its neighbors' (GhostGrids.KeepAsleep).
        ["unit.keepAsleep"] = "true",
        // SE-2939: every grid is a unit. Once a unit.lifecycleMs the node gives each new grid a unit, merges the units
        // whose grids docked, splits off a unit for grids that came apart, ends a unit whose last grid is gone, and its
        // units adopt the loose entities nearest to them (GhostGrids.Lifecycle.cs). false: units only as the converter
        // and /registry/units/create make them, each the physical group of its first grid.
        ["unit.lifecycle"] = "true",
        ["unit.lifecycleMs"] = "1000",
        // SE-2942 test seam: the node applies a regroup the Registry took this much later (0: at once).
        ["unit.regroupHoldMs"] = "0",
        // Review finding 8: a floating object rides the nearest unit only this far outside its sphere, meters; beyond it
        // the node holds it unsaved. Bags further out still ride it, as far riders.
        ["unit.looseMeters"] = "1000",
        // SE-2939 (Viktor): a grid resting on another one is in the same unit, lock or no lock: both at rest (under
        // unit.restSpeedCms) with their boxes within unit.restJoinMeters. Grids of one unit stay together within
        // unit.restLeaveMeters, so lifting off or rolling across a pad doesn't flap (GhostGrids.RestJoin).
        ["unit.restJoinMeters"] = "1",
        ["unit.restLeaveMeters"] = "5",
        ["unit.restSpeedCms"] = "50",
        // SE-2943: an offline unit loads with at most this many units it rests on or that rest on it, the nearest first
        // (placement, UnitRestPlacement.Neighbors).
        ["unit.restPullMax"] = "10",
        // SE-3034: a respawn request of a player who already controls its living body is ignored, and the unit that body
        // stands on is no remote use. false: vanilla assigns the body again, and the client can lose its controls.
        ["control.ignoreLateRespawn"] = "true",
        // SE-3034: a pulled grid goes to the client in its first update layer. false: sent without a layer, it can be
        // removed from the client and created again, and a remote control taken in between is lost.
        ["control.pullInLayer"] = "true",
        // SE-3034: a client's remote control take that the block can't grant yet (the antenna link of a grid pulled here
        // needs some frames) waits this long before the game refuses it. 0: refused at once.
        ["control.takeWaitSeconds"] = "3",
        // SE-2836: a client without creative rights (Creative mode, SpaceMaster or above) whose own state packets have claimed no entity the server agrees it controls for this
        // many seconds, while the server holds a live body for it, is stuck in the spectator camera and is put through a
        // reconnect. The bots of cleanup.botSteamIds are skipped: their packets never name a controlled entity. SE-2953: the
        // count starts only once the client has created the top-most parent of that body (a big base streams in for minutes). 0 = off.
        ["control.clientSilentSeconds"] = "10",
        // SE-1525: a store trade finishes against the node's banking replica and settles with the World Authority in the
        // background. false: every trade waits on the game thread for the WA to approve its debit, as before.
        ["store.asyncPayments"] = "true",
        // SE-2193: a regular node's banking, faction and identity changes are decided against its replicas and sent to the
        // World Authority in the background, in order, so its game thread never waits a round trip for the WA (a node on
        // a remote host pays 200 ms or more for each). false: the game thread waits for every such command, as before.
        ["wa.asyncCommands"] = "true",
        // SE-1909: a player's contract reservation at the World Authority that its origin has neither confirmed nor
        // released this long no longer blocks the offer or counts against the contract limit. A later confirmation
        // still installs the contract if nobody else took the offer in the meantime.
        ["contracts.reservationSeconds"] = "900",
        // SE-2499: how long the World Authority waits, once the node that asked for an admitted contract settlement is
        // gone, before it hands the settlement to another node to replay.
        ["contracts.orphanGraceSeconds"] = "30",
        // SE-1892: a station purchase of ore, ingots, components or ammo adds its items in one call, not one per unit.
        // false: vanilla's per-unit loop (a 78,063-ingot purchase was a 300-840 ms frame on the live cluster).
        ["store.batchPurchases"] = "true",
        ["hitch.thresholdMs"] = "100",
        ["hitch.logThresholdMs"] = "250",
        // SE-1228: a game thread stuck this long in one frame logs every thread's stack once, while it is still stuck, so a
        // long hitch names what it waits on. At most once per 30 min per process (the capture stops it for a moment);
        // Linux only. 0 = off. Read every 0.5 s.
        ["hitch.stackMs"] = "3000",
        // SE-3363: a node below this simulation speed logs where its game thread's time goes ("slow_main_thread", see
        // MainThreadTime), at most once per mainThread.logSeconds (at least 5). 0 = off, nothing is timed.
        ["mainThread.logBelowSimSpeed"] = "0.95",
        ["mainThread.logSeconds"] = "60",
        // HotSpareNodes.md dormant spares: a registry-enabled regular node with no clients throttles the whole main
        // loop to dormant.hz.
        ["dormant.enabled"] = "true",
        ["dormant.hz"] = "4",
        // T-0120: charge the whole main thread to the node's load, not just entity-update ticks
        // plus the physics share. Default ON because the old behaviour is the bug - the summed
        // load was ANTI-correlated with content and the balancer fed the fullest node. Left
        // switchable because it changes the balancer's only input on a live cluster: if the
        // measured spread turns out too narrow to rank nodes, or the balancer starts thrashing,
        // a PUT of "false" restores the previous metric in seconds without a redeploy.
        // T-0120. Which measurement supplies the main cost the old metric was missing.
        //   "thread" (default) = Sync.ServerThreadLoadSmooth, worker-pool time.
        //   "cpu"              = Game.CPUTimeSmooth * 60, MAIN-THREAD cost of a simulated second.
        //   "off"              = the old attributed-only metric (entity ticks + physics share).
        //
        // I PREFERRED "cpu" ON SEMANTICS AND THE DATA SAYS OTHERWISE, so the default follows the
        // data. Sim speed is bounded by the MAIN thread, and worker time is not main-thread time -
        // on the argument alone "cpu" is the right quantity. But "thread" is the one with a
        // measured pedigree: the CM verified it over 3701 samples this run, correlation +0.926
        // with entity count, medians 12.7 / 35.8 / 77.7 / 117.0 ms/s across the <100 / 100-500 /
        // 500-1000 / 1000+ entity bands. Converted to per-simulated-second and applied to the four
        // serving nodes at 23:23 it ranks them correctly over a 21x range - 1726 / 332 / 141 / 83
        // against entity counts 1558 / 327 / 54 / 47 - where the metric in use today reported
        // 75 / 143 / 158 / 137, i.e. backwards.
        //
        // Whereas "cpu" I cannot even evaluate yet: CPUTimeSmooth is not exposed by any build that
        // has run, so its value on a HEALTHY node is unknown to me. It is 1333 ms/s on the blob by
        // arithmetic from sim 0.75, but whether an idle node reads 60 or 900 decides whether the
        // metric has any dynamic range, and I am not defaulting the balancer to a number I have
        // never seen. One PUT switches to it once health.frameTimeMsEma has been observed.
        //
        // Scale does not have to be a wall-clock identity: the gateway's balance test is an EXCESS
        // RATIO against BalanceRiskTolerance, so it is invariant to the units, and the metric it
        // replaces was not an identity either (it was one node's physics step).
        ["balance.unattributedLoad"] = "thread",
        // T-0124. Per-entity update timing in MyEntitySimCostPatch. On by default: without it the
        // balancer's per-entity cost term is structurally zero, which is the defect T-0124 fixes.
        // Kept switchable because it costs two Stopwatch reads per entity-update on the game
        // thread, and the whole point of a cost metric is not to become one.
        ["balance.entityCostSampling"] = "true",
        // T-0126/T-0319: the Registry's co-location envelope around a unit is the sync distance plus this, metres. The
        // node only passes it on in its load report (NodeLoad.ReportJson, "margin"). SE-2946: the name stays from the
        // partitions, whose split rule also read it, so deployments that set it keep it.
        ["partition.margin"] = "1000",
        // SE-2913: step a Havok world with no awake island and no character only every physics.idleWorldStepFrames
        // frames. The game steps and waits for every world each frame; idle worlds cost a node ~2 ms a frame.
        ["physics.skipIdleWorlds"] = "true",
        ["physics.idleWorldStepFrames"] = "10",
        // T-0292 - FAST MEMBERS (Viktor 2026-09-29). A grid group or unseated character faster than
        // fast.enterMps counts as fast for unit placement (GhostGrids.Placement) until it slows below
        // fast.exitFraction x the threshold (FastMotionTracker).
        // Speed is displacement over time between ~1 s position samples, never physics velocity: a
        // warp drive teleports the grid ahead every tick. enterSamples/exitSamples are the dwell:
        // consecutive samples needed to enter/leave, so one teleport spike never enters.
        // The threshold is "auto" = the sync distance in use / 3 (1000 m/s at the default 3000 m; Viktor
        // 2026-09-29): a fast member crosses its sync distance in under 3 s. A number overrides it. The
        // hysteresis scales with it: exit below exitFraction x T, enter above (1 + enterMarginFraction) x T,
        // the margin being the measurement tolerance (a 1000 m/s speed cap never enters).
        ["fast.enterMps"] = "auto",
        ["fast.enterMarginFraction"] = "0.01",
        ["fast.exitFraction"] = "0.8",
        ["fast.enterSamples"] = "2",
        ["fast.exitSamples"] = "5",
        // T-0138 - PROXY ANTENNA SCAN THROTTLE, banded by distance from this node's own content.
        //
        // WHY. bin/game-thread-profile put UpdateBroadcastersInRange at 56.31% of node wall time on
        // w31, WITH 81% of the world's antennas already disabled. The amplification is the cluster's
        // own: every remote antenna becomes a local MyProxyAntenna and node-1 held 1494 of them, each
        // rescanning 6x/s - ~9,000 sphere queries a second for antennas the node does not own. A hot
        // spare owning ZERO entities still carried the full 1893-receiver graph.
        //
        // THE BANDS (Viktor 2026-09-13). Distance is proxy -> nearest SURFACE of this node's unit
        // spheres, in multiples of the world SyncDistance D (3000 m). Vanilla scans every 10 frames;
        // a multiplier of N means every N-th of those, so N=1 is stock behaviour.
        //     within  10 x D  ->   6x slower  ->  every  60 frames (~1 s)
        //     within 100 x D  ->  30x slower  ->  every 300 frames (~5 s)
        //     beyond 100 x D  ->  60x slower  ->  every 600 frames (~10 s)
        // Set all three multipliers to 1 to revert to stock with three PUTs and no redeploy.
        //
        // NEVER THROTTLED: antennas on grids this node OWNS keep vanilla timing exactly, and a proxy
        // always scans on first sight so it relays immediately instead of waiting out a band.
        // THE COST: a proxy's relay set can be one band interval stale, so a MOVING ship far from this
        // node updates its relay neighbours up to ten seconds late. Lower distantMultiplier rather
        // than widening the bands if that ever matters - the far band is where the population is.
        ["antenna.proxyScanNearMultiplier"] = "6",
        ["antenna.proxyScanFarMultiplier"] = "30",
        ["antenna.proxyScanDistantMultiplier"] = "60",
        ["antenna.proxyScanNearBandSyncDistances"] = "10",
        ["antenna.proxyScanFarBandSyncDistances"] = "100",
        // SE-2294: a remote antenna's proxy closes once it has been this long within SyncDistance of a partition this
        // node holds, where its grid should be co-located here but is not (co-location blocked), and comes back when it
        // leaves. Without it the HUD marks a grid the client cannot see. 0 = off.
        ["antenna.proxyColocationHideSeconds"] = "30",
        // T-0193 offline compensation: what an unloaded unit's grids produce and use while no node simulates them
        // (OfflineCompensation). SE-2946: the partitions' offline transition and its knobs are gone; units go offline
        // through their own lifecycle (unit.*).
        ["offline.enabled"] = "true",
        ["offline.compensate"] = "true",
        ["offline.velocityReadiness"] = "true",
        ["offline.settleFrames"] = "300",
        ["offline.observeSeconds"] = "180",
        ["offline.rotateProduction"] = "true",
        ["offline.solarSteps"] = "72",
        ["offline.cacheTolerance"] = "0.02",
        ["offline.unknownBlocks"] = "Freeze",
        ["offline.longObservation"] = "Skip",
        ["offline.compensateMaxHours"] = "72",
        // SE-1096: a group's model stops at this many events; the rest of its interval is forfeited like past compensateMaxHours.
        // About 13 s of worker-thread time for the heaviest recorded base; 2,000,000 events still fail the group.
        ["offline.compensateMaxEvents"] = "500000",
        ["offline.callUp"] = "true",
        ["offline.callUpSeconds"] = "120",
        ["offline.callUpPerMinute"] = "6",
        ["offline.callUpNoticeSeconds"] = "2",
        ["offline.quietMeters"] = "8000",
        ["offline.gridBackfillSeconds"] = "10", // SE-2945: per node, one offline unit without a grid list read from its save
        // WA only (SE-1867): a character registry change of only suit gauges (health, energy, oxygen) is published to the
        // nodes at most every gaugePublishSeconds; body, owner, despawn and toggle changes go out at once. 0 = every change.
        ["characters.gaugePublishSeconds"] = "10",
        // GATEWAY only, managed (Quasar) deployments (SE-1168): every lifetimeSeconds / n (n serving regular nodes) the
        // oldest serving node is recycled onto the hot spare, so each node serves about lifetimeSeconds; 0 = never.
        // A recycle still draining after drainTimeoutSeconds closes the node: its own drain hands out or offlines the rest.
        ["rotation.lifetimeSeconds"] = "7200",
        ["rotation.drainTimeoutSeconds"] = "600",
        // WA only (SE-1865): a respawn point change of only positions and oxygen levels (medbays on moving ships) is
        // published to the nodes at most every motionPublishSeconds; other changes go out at once. 0 = every change.
        ["respawns.motionPublishSeconds"] = "10",
        // Regular nodes (SE-2911): a pending respawn the World Authority keeps refusing ("Respawn point is unavailable",
        // "not working", ...) is given up after refusalGraceSeconds, one waiting for its unit to come to the node after
        // unitWaitSeconds; the player is shown the respawn screen again.
        ["respawns.refusalGraceSeconds"] = "20",
        ["respawns.unitWaitSeconds"] = "60",
        // WA only (SE-1870): a player's camera settings (per controlled entity) are dropped once no node has reported
        // their entity for cameraRetentionSeconds (0 = never by age), and a player keeps the maxCameras most recently
        // seen. Without this every respawn's character added one, up to 256 per player, all broadcast and saved.
        ["profiles.cameraRetentionSeconds"] = "604800",
        ["profiles.maxCameras"] = "32",
        // #1354 (UnvisitedNpcSweeper): an NPC grid (a top-level grid whose big owners are all NPC identities) that has
        // been online for unvisitedMinutes with no player or viewed camera within visitRadius ("auto" = the sync
        // distance) is removed; inside a gap band of the mod-mes spawn pattern after unvisitedMinutes / gapRemovalFactor.
        // The bots of cleanup.botSteamIds are no visitors (SE-2481), here and for the unowned rule below.
        // The sweep runs every sweepSeconds; 0 = no removals (the census and its unvisited counts keep running).
        // unvisitedMinutes 0 = no NPC grid is removed (#1379; it used to mean "at once").
        // A run number for EconomyStations: above the run the World Authority's world records, it drops every NPC
        // trade station not yet built and lets vanilla place them again around the planets loaded now (a world whose
        // planets came after its factions has deep-space stations only, ~1,000 km from anyone). 0 = never.
        ["economy.regenerateStations"] = "0",
        ["npc.sweepSeconds"] = "60",
        // SE-2941: per node, one offline unit whose NPC census rows are unknown (a converted unit no offline row knew,
        // or one an older build parked) read from its save; 0 = off.
        ["npc.censusBackfillSeconds"] = "5",
        ["npc.unvisitedMinutes"] = "30",
        ["npc.visitRadius"] = "auto",
        ["npc.gapRemovalFactor"] = "4",
        // #1379, the cleanup policy of the same sweep. Never removed: a grid with a big owner that is not an NPC identity
        // (players, pilots), an NPC big owner in a non-default faction or one with a human member, the lobby station,
        // factions listed in npc.sweepKeepFactions, and with keepTradeStations a faction trade station. Other NPC grids, MES
        // spawned or not (a piece split off an MES grid loses MES's storage key), goes by the npc.* rule above. A grid with
        // no big owner (container drops, debris, cut-off pieces) goes after unownedMinutes with no player or viewed camera
        // within unownedVisitRadius metres - a fly-by at the sync distance is not a visit - divided by gapRemovalFactor in a
        // gap band; 0 = never. A static one only with unownedStatic, and never one a player built a block of (armor-only
        // walls and pads have no owner) or one holding a block of unownedStaticKeepBlocks, a comma list of block subtype
        // ids (the world's trade lane computers are static and ownerless; SE-2480). No cleanup takes a grid a server plugin
        // says is in use (CleanupGroup.InUseSlot, SE-1711).
        // A grid of a live global encounter is never taken by this sweep or the wreck cleanup: vanilla's removal timer ends it.
        ["npc.sweepKeepFactions"] = "OCT",
        // SE-2487: a static NPC grid (MES installations and stations; MES never removes its IgnoreCleanupRules groups) also goes
        // after installationMinutes with no player or viewed camera within installationVisitRadius metres of any grid of its
        // installation (the static NPC grids within that distance of each other), players inside visitRadius or not; 0 = off.
        ["npc.installationMinutes"] = "240",
        ["npc.installationVisitRadius"] = "300",
        // At most sweepMaxRemovals top-level grids go per pass and node, the most overdue first; 0 = no limit.
        ["npc.sweepMaxRemovals"] = "50",
        // SE-2130, the Gateway's: the sweep above only sees grids that a node simulates. While offlineMax or more offline
        // units hold an MES encounter, encounters picked at random are removed, up to offlineCleanupBatch units every
        // offlineCleanupSeconds; 0 = off. Live global encounters stay and don't count. The grids the sweep keeps stay, and
        // so does a unit with anything of a player or a pilot in it. A blank MES record counts as an encounter, and MES
        // writes one onto any NPC grid: check the factions in GET /registry/npc-offline-cleanup?limit= before setting this.
        // offlineKeepFactions: a unit with a block one of these factions owns or built stays too. OAB has the ships players
        // abandoned, and a captured encounter among them still has its MES record. The sweep above doesn't use this list.
        ["npc.offlineMax"] = "0",
        ["npc.offlineKeepFactions"] = "OAB",
        ["npc.offlineCleanupSeconds"] = "10",
        ["npc.offlineCleanupBatch"] = "10",
        // Seconds for a loose wheel or mechanical head to reattach before normal cleanup rules resume.
        ["cleanup.looseHeadGraceSeconds"] = "300",
        ["cleanup.keepTradeStations"] = "true",
        ["cleanup.unownedMinutes"] = "5",
        ["cleanup.unownedVisitRadius"] = "200",
        ["cleanup.unownedStatic"] = "false",
        ["cleanup.unownedStaticKeepBlocks"] = "",
        // #1390 (WreckageCleaner), whatever the owner: a dynamic physical group of at most wreckMaxBlocks blocks, of which at
        // most wreckMaxOtherBlocks are not cheap (a cheap block has only components of wreckCheapComponents, a comma list of
        // component subtype ids), is wreckage. Never removed: a group with a grid that has a player among its big owners and
        // a working terminal block while it has power, a kept owner's grid (npc.sweepKeepFactions, trade stations), a seated
        // or controlled grid, a grid mid-handover or in its import grace. It goes after wreckSeconds with no player or viewed
        // camera within the sync distance; while the node's sim speed (30 s mean) is below wreckAggressiveSimSpeed (out again
        // at +0.02; 0 = never), after wreckSeconds with none within wreckTouchMeters. wreckSeconds 0 = no periodic removal.
        // Off by default: the regression scenarios' probe grids are cheap armor cubes, wreckage by this rule.
        // SE-1316 (BotShipCleaner): ships the bots of botSteamIds (comma list of Steam IDs, first-last for a range) left
        // behind. botShips: off (default), dryrun (log what would go) or on. A BOT SHIP is a top-level grid whose block
        // owners are all bots; it is IN USE while someone sits in it, controls it, or a human or one of its owner bots stands
        // within botShipUseRadius metres of it (other bots don't count, SE-1528), and the node stamps the time of that use
        // into the grid's builder, so the stamp moves with flips and offline units (a ship first seen without
        // one counts as used then). It goes when the newest finished registry backup (the Gateway's NPC census) was taken
        // botShipIdleMinutes or more after that use, so the backup holds it unused: right after each backup, at most
        // botShipsMaxPerRun per node, and right before its unit goes offline. Never a ship docked or attached to a grid that is not a bot ship, and never while a human player (any
        // player who is no bot, or a viewed camera) is within the sync distance of it.
        ["cleanup.botShips"] = "off",
        ["cleanup.botSteamIds"] = "",
        ["cleanup.botShipIdleMinutes"] = "180",
        ["cleanup.botShipUseRadius"] = "50",
        ["cleanup.botShipsMaxPerRun"] = "25",
        ["cleanup.wreckSeconds"] = "0",
        ["cleanup.wreckMaxBlocks"] = "50",
        ["cleanup.wreckMaxOtherBlocks"] = "2",
        ["cleanup.wreckCheapComponents"] =
            "SteelPlate,InteriorPlate,Construction,Girder,MetalGrid,SmallTube,LargeTube,BulletproofGlass",
        ["cleanup.wreckAggressiveSimSpeed"] = "0.95",
        ["cleanup.wreckTouchMeters"] = "50",
        // #1443 (DropContainerDirectorService), WORLD AUTHORITY: at most maxActive container drops ('Unknown Signal', personal
        // and strong alike) are active cluster-wide; 0 = no cap. Active = an unopened drop container still in the world: online
        // on any node or in an offline unit (the NPC census rows), until its vanilla removal deadline (an offline drop
        // keeps the one it had at the freeze and leaves the world at it when its unit loads), plus the drops the WA has
        // dispatched that the census does not show yet. A player whose drop falls due while the cluster is at the cap gets
        // none: the drop is skipped, not queued, and the player's next one is due an interval later. While the census is
        // unknown (none yet, or older than 60 s) every due drop is skipped. Read per sweep (5 s). SE-1146: default 5 (was 3), and
        // the WA deletes the oldest drop GPS markers over it (ContainerGpsSweep).
        ["drops.maxActive"] = "5",
        // Spawn the shared competitive kind even if the target is alone on its physical node.
        ["drops.strongOnly"] = "false",
        // SE-1146: seconds a NEW container drop stays in the world before vanilla removes it (and the World Authority's drop GPS
        // markers last this long plus up to a minute); 0 = vanilla's (the drop system definition's 15 min). Read by the node at
        // each spawn and by the WA's marker sweep (5 s). A bench sets a few seconds so drops come and go within a lane.
        ["drops.lifetimeSeconds"] = "0",
        // SE-2000 (GpsNameCapSweep), WORLD AUTHORITY: per player, at most maxPerName GPS entries of each name in cappedNames
        // (a comma list, case-insensitive; empty = none). Over it, the oldest go first; the WA's first sweep after a boot
        // also trims the backlog. The MES wreck encounters add a "Wreck Detector Ping" per broadcast and never remove it.
        // 0 = no cap. Read every second.
        ["gps.cappedNames"] = "Wreck Detector Ping",
        ["gps.maxPerName"] = "5",
        // SE-1595 (VoxelResetService), WORLD AUTHORITY: voxel reset of mined voxels. A planet's 64-voxel cube, or a whole asteroid,
        // that nobody has edited for ageSeconds goes back to its generated shape and ore, unless a grid or character
        // (online or in an offline unit) is within gridMeters of it or an online player within playerMeters.
        // The WA judges every scanSeconds and resets at most cubesPerUpdate cubes per update (4 updates/s). Voxels without a
        // generator (prefab .vx2) and voxel maps players placed never reset. Vanilla's voxel revert stays off in a cluster.
        // SE-1946: game-thread ms per frame a node spends applying the voxel journal entries it fetched from the World
        // Authority, at least one entry per frame. A catch-up of thousands of entries goes over many short frames
        // (a dormant node runs at the full frame rate meanwhile) instead of 64 entries, 300-500 ms, twice a second.
        // Read per frame.
        ["voxel.applyMs"] = "8",
        // SE-2326: the same before the node serves (its startup catch-up): nothing plays on it yet, so larger slices
        // finish the replay sooner. A 27k-entry replay took 77 s of apply in 8 ms slices.
        ["voxel.applyCatchUpMs"] = "50",
        // SE-2326: bytes per second on the wire (compressed) the voxel journal fetches of a REGION host may use in all,
        // 0 = no cap; main host nodes fetch over loopback and are never capped. The host's nodes that are behind split it
        // (the Registry counts them, RegionFetchShare), so one node starting alone uses all of it. 5 MiB/s is the
        // journal total the multi-region rehearsal's start ran at with no loss (five nodes at 1 MiB/s, 6-10 MB/s on the
        // tunnel in all); 12-27 MB/s lost 10-35%. A late-day live journal (3.4 GB, about 300 MB compressed) takes a lone
        // starter about a minute. Read per fetch.
        ["voxel.regionFetchBytesPerSecond"] = "5242880",
        // SE-2263: units start only where the rock cut near them is there (GhostGrids.HoldsCuts, BeginRecoveryFence).
        // This is how long a flip's source holds the end marker back at most, and always less than flip.queryMs, until
        // the target has the last cuts. After that the target refuses the unit and it goes back to the source; no unit
        // starts because time ran out. 0 = emergency switch: units start without the check, also those that already wait,
        // and the node logs a warning. That can put a unit in uncut rock, which can destroy it.
        ["voxel.fenceSeconds"] = "2",
        // SE-1893, WORLD AUTHORITY: the voxel journal compaction. Every day at compactAt (HH:mm, empty = no daily run) on
        // the wall clock of compactTimeZone (an IANA id such as Europe/Stockholm, or UTC) the WA saves each storage that
        // has journal entries as a base, one storage per frame, and deletes the entries every active node has applied.
        // 04:00 Stockholm time is when a short nightly network outage drops the players of Octahedron anyway.
        // compactEverySeconds > 0 runs it that often instead, for tests. A storage an active node holds back (it has not
        // reported applying the entries yet, for example while it catches up after a restart) is cut again every
        // compactRetrySeconds until its journal is down to the base or the next run starts. Read every second.
        ["voxel.compactAt"] = "04:30",
        // The size limits are per storage. Zero disables either limit independently.
        ["voxel.compactBytes"] = "67108864",
        ["voxel.compactEntries"] = "5000",
        ["voxel.compactTimeZone"] = "Europe/Stockholm",
        ["voxel.compactEverySeconds"] = "0",
        ["voxel.compactRetrySeconds"] = "600",
        // SE-2726, WORLD AUTHORITY: a daily run the WA missed (it was down at compactAt, as in the daily restart) starts
        // this many seconds after the WA starts again. The time of the last run is kept in the WA's voxel folder
        // (last-compaction). 0 = no catch-up, the missed run waits for the next day.
        ["voxel.compactCatchUpSeconds"] = "600",
        ["voxelReset.enabled"] = "false",
        ["voxelReset.ageSeconds"] = "172800",
        ["voxelReset.gridMeters"] = "300",
        ["voxelReset.playerMeters"] = "1000",
        ["voxelReset.scanSeconds"] = "60",
        ["voxelReset.cubesPerUpdate"] = "2",
        // SE-1706: seconds between the WA's "voxel_reset status" lines (due and blocked units, nearest blocker, resets, skip reason).
        ["voxelReset.statusSeconds"] = "300",
        // WORLD AUTHORITY: the role a player gets on first joining the cluster when the promotion map has no entry for
        // them: None (default, vanilla), Scripter, Moderator or SpaceMaster. An explicit role, None included, is never
        // overwritten, so a demoted player stays demoted. Bots get it too.
        ["players.defaultRole"] = "None",
        // T-0265: carry each client's inventory delta counters across a handover. "false" restores the
        // old fresh-counter adopt, only so a live A/B can earn the red on the same build.
        ["handover.inventoryCounters"] = "true",
        // SE-1554: carry what each client holds of every inventory whose changes had not all reached it across a
        // handover, with the deltas still unacknowledged. "false" restores the adopt that took the target's items
        // for the client's, for the red on the same build.
        ["handover.inventoryHeld"] = "true",
        // T-0396: before a client-view adopt re-delivers a replicable the client had not finished receiving, destroy
        // what the client holds below it (RedeliverPolicy). "false" restores the bare destroy-and-create, which leaves
        // a ready child (a seated character) registered on the client - only so a bench can earn the red on one build.
        ["handover.redeliverSubtree"] = "true",
        // T-0368: how long a target waits for a carried asteroid it has not generated (or not caught up) yet
        // before it destroys the client's copy and streams its own. "0" restores the immediate fallback.
        ["handover.voxelCarryWaitSeconds"] = "10",
        // SE-2534: clients running OctahedronMod keep their generated planets and get only the edited 16^3 regions
        // within voxelRegions.range metres (0 = the world's sync distance), at most voxelRegions.bytesPerSecond each,
        // instead of the whole saved storage on the reliable channel. "false" sends every client the vanilla payload.
        ["voxelRegions.enabled"] = "true",
        ["voxelRegions.range"] = "0",
        ["voxelRegions.bytesPerSecond"] = "131072",
        // SE-1317: POST /cluster/grid-delete refuses a grid for this long after its handover commit or recovery load,
        // while its links re-form (T-0254's 60 s). Not the trash's 300 s recovery grace: an offline wake is a recovery
        // load and the woken unit goes offline again before that ends. A bench sets a few seconds.
        ["gridDelete.linkSettleSeconds"] = "60",
    };
    private static readonly object m_lock = new object();
    private static Dictionary<string, string> m_values = new Dictionary<string, string>(Defaults);
    private static long m_revision;

    public static long Revision => Interlocked.Read(ref m_revision);
    public static IEnumerable<string> Keys => Defaults.Keys;

    internal static string DefaultOf(string key) => Defaults[key];

    public static string Get(string key)
    {
        Dictionary<string, string> values = Volatile.Read(ref m_values);
        return values.TryGetValue(key, out string value)
            ? value
            : throw new ArgumentException(
                "Unknown config key: " + key + "; known: " + string.Join(", ", Defaults.Keys)
            );
    }

    public static bool GetBool(string key) =>
        string.Equals(Get(key), "true", StringComparison.OrdinalIgnoreCase);

    public static int GetInt(string key) => int.Parse(Get(key), CultureInfo.InvariantCulture);

    public static long GetLong(string key) => long.Parse(Get(key), CultureInfo.InvariantCulture);

    /// <summary>
    /// Applies the gateway's document as the desired state: the given keys win, every knob the
    /// document does not mention returns to its default (that is what `config set key=` means, and
    /// the gateway always fans out the whole document). Rejects the whole update on an unknown key
    /// or an unparsable value so a typo never half-applies. Returns the new revision, 0-change
    /// updates do not bump it.
    /// </summary>
    public static long Apply(IReadOnlyDictionary<string, string> update)
    {
        lock (m_lock)
        {
            Dictionary<string, string> next = new Dictionary<string, string>(Defaults);
            foreach ((string key, string value) in update)
            {
                if (Retired.Contains(key))
                    continue;
                if (!Defaults.ContainsKey(key))
                    throw new ArgumentException(
                        "Unknown config key: "
                            + key
                            + "; known: "
                            + string.Join(", ", Defaults.Keys)
                    );
                next[key] = Normalize(key, value ?? Defaults[key]);
            }
            List<string> changed = m_values
                .Where(x => next[x.Key] != x.Value)
                .Select(x =>
                    x.Key + "=" + next[x.Key] + (next[x.Key] == Defaults[x.Key] ? " (default)" : "")
                )
                .OrderBy(x => x)
                .ToList();
            if (changed.Count == 0)
                return m_revision;
            Volatile.Write(ref m_values, next);
            long revision = Interlocked.Increment(ref m_revision);
            HitchRecorder.ThresholdMs = int.Parse(
                next["hitch.thresholdMs"],
                CultureInfo.InvariantCulture
            );
            HitchRecorder.LogThresholdMs = int.Parse(
                next["hitch.logThresholdMs"],
                CultureInfo.InvariantCulture
            );
            Log(
                "[ClusterPlugin] config revision="
                    + revision
                    + " changed "
                    + string.Join(" ", changed)
            );
            return revision;
        }
    }

    /// <summary>
    /// Console as well as MyLog, for the same reason SetNodeState does it: the registration document
    /// is applied before MyLog exists, so the one line that says a rotated node picked the document
    /// up went nowhere — exactly the line HandoverImprovementsTesting.md §4 tells an operator to look
    /// for on a freshly started node.
    /// </summary>
    private static void Log(string line)
    {
        Console.WriteLine(line);
        MyLog.Default?.WriteLineAndConsole(line);
    }

    /// <summary>
    /// SE-2946: the partitions' knobs, gone with them, and the Gateway knobs nothing reads any more. An update that still
    /// sets one is applied without it rather than refused, so a deployment config written before SE-2946 keeps working.
    /// wire: Registries before SE-2946 fan out documents that may set these.
    /// </summary>
    private static readonly HashSet<string> Retired = new HashSet<string>
    {
        "bridge.cleanup",
        "bridge.moveFragments",
        "bridge.movePlayers",
        "bridge.needsBackup",
        "bridge.nodeSimSpeed",
        "bridge.playerRadius",
        "bridge.removeFactions",
        "bridge.removeMaxGroups",
        "bridge.removeSeconds",
        "bridge.triggerSeconds",
        "cleanup.wreckBeforeOffline",
        "delta.appliers",
        "diag.gridAddTraceImports",
        "diag.importAddClusterTrace",
        "diag.importAddTimers",
        "fast.tickDetector",
        "fast.tickSteps",
        "handover.fetch",
        "import.activateBudgetMs",
        "import.activateMsPerSecond",
        "import.activatePerFrame",
        "import.deferPhysics",
        "import.entitiesPerFrame",
        "import.keepAsleep",
        "import.mode",
        "import.prepareScope",
        "import.stagePlainWorkers",
        "import.stageWorkers",
        "import.thawEnsureGroups",
        "import.thawEnsureSpace",
        "import.warmup",
        // The Registry reads this one for the contact course of two units (SE-3026); the nodes skip it.
        "lookahead.maxSpeed",
        "offline.graceSeconds",
        "offline.leadSeconds",
        "offline.minOnlineSeconds",
        "offline.offerGrids",
        "offline.retrySeconds",
        "offline.rewakeHoldSeconds",
        "offline.rewakeWindowSeconds",
        "offline.wakeMeters",
        "offline.wakeOverloadRatio",
        "partition.bridgeLoadUs",
        "partition.bridgeSeconds",
        "partition.coreMerge",
        "partition.costTop",
        "partition.mergeHoldoffSeconds",
        "partition.oversizeMembers",
        "partition.splitDistance",
        "partition.splitHysteresisSeconds",
        "partition.transfer",
        "partition.transferBand",
        "partition.transferBandSeconds",
        "partitions.enabled",
        "physics.partitionOrdinaryWorlds",
        "physics.partitionWorlds",
        "presync.enabled",
        "presync.ttlSeconds",
        "recovery.activatePerFrame",
        "recovery.failedBackoffMaxSeconds",
        "recovery.failedBackoffSeconds",
        "recovery.freeze",
        "recovery.mode",
        "recovery.quarantineAfter",
        "recovery.releaseDestroyed",
        "recovery.releaseEmpty",
        "release.closePerFrame",
        "retention.archiveFileDays",
        "roll.maxHandoverAborts",
        "tee.async",
        "voxel.behindClaimHoldSeconds",
    };

    private static readonly Dictionary<string, string[]> Enumerations = new Dictionary<
        string,
        string[]
    >
    {
        // T-0120. Without this entry Normalize() has no branch that accepts a word: the key is not a
        // list, not an enumeration, its default is not true/false, so every PUT falls through to the
        // integer branch and throws "expects a non-negative integer, got off". The knob would have
        // been settable only by editing the source - i.e. the documented rollback would have failed
        // at the moment it was needed.
        ["balance.unattributedLoad"] = new[] { "thread", "cpu", "off" },
        ["offline.unknownBlocks"] = new[] { "Freeze", "Mean", "Block" },
        ["offline.longObservation"] = new[] { "Skip", "InPlace" },
        ["cleanup.botShips"] = new[] { "off", "dryrun", "on" },
        ["players.defaultRole"] = new[] { "None", "Scripter", "Moderator", "SpaceMaster" },
    };

    // Knobs that also accept the word "auto" (derived at use).
    private static readonly HashSet<string> Auto = new HashSet<string>
    {
        "fast.enterMps",
        "npc.visitRadius",
    };

    // T-0387: knobs read with double.Parse at use. Without this set they fell through to the integer
    // branch, so their own defaults (0.01, 0.8, 1.5) were refused and a read-back-and-PUT of a node's
    // config returned 400: the knobs could only ever hold their defaults.
    private static readonly HashSet<string> Decimals = new HashSet<string>
    {
        "offline.cacheTolerance",
        "fast.enterMps",
        "fast.enterMarginFraction",
        "fast.exitFraction",
        "npc.visitRadius",
        "npc.gapRemovalFactor",
        "npc.installationVisitRadius",
        "cleanup.unownedVisitRadius",
        "cleanup.wreckAggressiveSimSpeed",
        "cleanup.wreckTouchMeters",
        "unit.keepStartShare",
        "mainThread.logBelowSimSpeed",
        "unit.keepSlowSim",
        "unit.keepSlowShare",
        "unit.keepSteadyShare",
    };

    // #1379: comma lists of faction tags (letters, digits, '-' and '_'); order is kept, blanks dropped, empty allowed.
    // #1390: and of component subtype ids, which have the same shape. SE-2480: and of block subtype ids.
    private static readonly HashSet<string> FactionTags = new HashSet<string>
    {
        "npc.sweepKeepFactions",
        "npc.offlineKeepFactions",
        "cleanup.wreckCheapComponents",
        "cleanup.unownedStaticKeepBlocks",
    };

    // SE-2331: comma lists of Harmony ids (free text, they often hold dots); trimmed, blanks dropped, empty allowed.
    // Without this set import.stagePlainTrusted fell through to the integer branch, its own default was refused and
    // the node self-test and every read-back-and-PUT of a node's config failed.
    private static readonly HashSet<string> HarmonyIds = new HashSet<string>
    {
        "import.stagePlainTrusted",
    };

    internal static string Normalize(string key, string value)
    {
        string fallback = Defaults[key];
        if (
            Auto.Contains(key)
            && string.Equals(value?.Trim(), "auto", StringComparison.OrdinalIgnoreCase)
        )
            return "auto";
        if (Decimals.Contains(key))
            return
                double.TryParse(
                    value,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double d
                )
                && d >= 0
                && !double.IsInfinity(d)
                ? d.ToString("R", CultureInfo.InvariantCulture)
                : throw new ArgumentException(
                    "Config key "
                        + key
                        + " expects a non-negative decimal"
                        + (Auto.Contains(key) ? " or auto" : "")
                        + ", got "
                        + value
                );
        if (key == "cleanup.botSteamIds")
            return SteamIdRanges.Normalize(value)
                ?? throw new ArgumentException(
                    "Config key "
                        + key
                        + " expects a comma list of Steam IDs or first-last ranges, got "
                        + value
                );
        if (FactionTags.Contains(key))
        {
            List<string> tags = new List<string>();
            foreach (string raw in (value ?? string.Empty).Split(','))
            {
                string tag = raw.Trim();
                if (tag.Length == 0)
                    continue;
                if (
                    tag.Length > 32
                    || !tag.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_')
                )
                    throw new ArgumentException(
                        "Config key " + key + " expects a comma list of faction tags, got " + raw
                    );
                tags.Add(tag);
            }
            return string.Join(",", tags);
        }
        if (HarmonyIds.Contains(key))
            return string.Join(
                ",",
                (value ?? string.Empty)
                    .Split(',')
                    .Select(id => id.Trim())
                    .Where(id => id.Length > 0)
            );
        if (Enumerations.TryGetValue(key, out string[] allowed))
            return allowed.FirstOrDefault(x =>
                    string.Equals(x, value, StringComparison.OrdinalIgnoreCase)
                )
                ?? throw new ArgumentException(
                    "Config key "
                        + key
                        + " expects one of "
                        + string.Join("/", allowed)
                        + ", got "
                        + value
                );
        if (key == "flip.liveStorageKeys")
            return string.Join(
                ",",
                (value ?? string.Empty)
                    .Split(
                        ',',
                        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
                    )
                    .Select(raw =>
                        Guid.TryParse(raw, out Guid id)
                            ? id.ToString()
                            : throw new ArgumentException(
                                "Config key " + key + " expects a comma list of GUIDs, got " + raw
                            )
                    )
            );
        // SE-2000: GPS names, a comma list; a name holds no comma and is at most as long as the game allows (32).
        if (key == "gps.cappedNames")
        {
            List<string> names = new List<string>();
            foreach (string raw in (value ?? string.Empty).Split(','))
            {
                string name = raw.Trim();
                if (name.Length == 0)
                    continue;
                if (name.Length > 32)
                    throw new ArgumentException(
                        "Config key "
                            + key
                            + " expects GPS names of at most 32 characters, got "
                            + raw
                    );
                names.Add(name);
            }
            return string.Join(",", names);
        }
        // SE-3262: a part of a grid's name; empty for none.
        if (key == "unit.keepWord")
        {
            string word = (value ?? string.Empty).Trim();
            return word.Length <= 64
                ? word
                : throw new ArgumentException(
                    "Config key " + key + " expects at most 64 characters, got " + value
                );
        }
        // SE-1893: the voxel compaction's time of day (empty = no daily run) and time zone.
        if (key == "voxel.compactAt")
            try
            {
                return VoxelCompactionPolicy.ParseTimeOfDay(value) is TimeSpan time
                    ? time.ToString(@"hh\:mm", CultureInfo.InvariantCulture)
                    : string.Empty;
            }
            catch (FormatException exception)
            {
                throw new ArgumentException(
                    "Config key " + key + " expects HH:mm or nothing, got " + value,
                    exception
                );
            }
        if (key == "voxel.compactTimeZone")
        {
            string zone = (value ?? string.Empty).Trim();
            try
            {
                VoxelCompactionPolicy.Zone(zone);
            }
            catch (Exception exception)
            {
                throw new ArgumentException(
                    "Config key " + key + " expects a time zone id, got " + value,
                    exception
                );
            }
            return zone.Length == 0 ? "UTC" : zone;
        }
        if (fallback == "true" || fallback == "false")
            return bool.TryParse(value, out bool b)
                ? (b ? "true" : "false")
                : throw new ArgumentException(
                    "Config key " + key + " expects true/false, got " + value
                );
        // SE-2916, tests: a point "x,y,z", or empty for none.
        if (key == "ghost.testViewerAt")
        {
            string point = (value ?? string.Empty).Trim();
            string[] parts = point.Split(',');
            return
                point.Length == 0
                || parts.Length == 3
                    && parts.All(part =>
                        double.TryParse(
                            part,
                            NumberStyles.Float,
                            CultureInfo.InvariantCulture,
                            out _
                        )
                    )
                ? point
                : throw new ArgumentException(
                    "Config key " + key + " expects a point x,y,z, got " + value
                );
        }
        // SE-2849: an entity id does not fit an int.
        if (key == "ghost.sampleGrid")
            return
                long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l)
                && l >= 0
                ? l.ToString(CultureInfo.InvariantCulture)
                : throw new ArgumentException(
                    "Config key " + key + " expects an entity id, got " + value
                );
        return
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i)
            && i >= 0
            ? i.ToString(CultureInfo.InvariantCulture)
            : throw new ArgumentException(
                "Config key " + key + " expects a non-negative integer, got " + value
            );
    }

    /// <summary>
    /// The "values" object of a {revision, values} document, in either casing. The gateway serialises
    /// its document as a record, so the wire names are PascalCase ("Values"); this node emits
    /// lower-case; the PUT fan-out sends a bare {key: value} map with no wrapper at all. Matching
    /// only one casing silently dropped every registration document and every heartbeat pull, so a
    /// rotated node ran on the defaults while the gateway reported it converged (w22, 2026-08-21).
    /// </summary>
    private static bool TryGetValues(JsonElement document, out JsonElement values)
    {
        if (document.ValueKind == JsonValueKind.Object)
            foreach (JsonProperty property in document.EnumerateObject())
                if (string.Equals(property.Name, "values", StringComparison.OrdinalIgnoreCase))
                {
                    values = property.Value;
                    return values.ValueKind == JsonValueKind.Object;
                }
        values = default;
        return false;
    }

    /// <summary>
    /// Splits a gateway document into the keys this build knows and the ones it does not. A key only
    /// a newer gateway knows is skipped and named, never fatal. Returns false with a reason when the
    /// document cannot be read at all, so a caller never latches a revision it did not apply.
    /// </summary>
    public static bool TryParseDocument(
        JsonElement document,
        out Dictionary<string, string> update,
        out List<string> unknown,
        out string error
    )
    {
        update = new Dictionary<string, string>();
        unknown = new List<string>();
        error = null;
        if (document.ValueKind != JsonValueKind.Object)
        {
            error = "document is not an object: " + document.GetRawText();
            return false;
        }
        JsonElement values = document;
        bool wrapped = document
            .EnumerateObject()
            .Any(x =>
                string.Equals(x.Name, "values", StringComparison.OrdinalIgnoreCase)
                || string.Equals(x.Name, "revision", StringComparison.OrdinalIgnoreCase)
            );
        if (wrapped && !TryGetValues(document, out values))
        {
            error = "document has no 'values' object: " + document.GetRawText();
            return false;
        }
        foreach (JsonProperty property in values.EnumerateObject())
        {
            if (Retired.Contains(property.Name))
                continue;
            if (!Defaults.ContainsKey(property.Name))
            {
                unknown.Add(property.Name);
                continue;
            }
            update[property.Name] =
                property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString()
                    : property.Value.GetRawText();
        }
        return true;
    }

    public static string Json()
    {
        Dictionary<string, string> values = Volatile.Read(ref m_values);
        return JsonSerializer.Serialize(
            new
            {
                revision = Revision,
                values = values.OrderBy(x => x.Key).ToDictionary(x => x.Key, x => x.Value),
            }
        );
    }

    /// <summary>Accepts either a flat {key: value} object or the {revision, values} shape this node emits.</summary>
    public static Dictionary<string, string> Parse(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Config body must be a JSON object");
        if (TryGetValues(root, out JsonElement values))
            root = values;
        Dictionary<string, string> update = new Dictionary<string, string>();
        foreach (JsonProperty property in root.EnumerateObject())
            update[property.Name] =
                property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString()
                    : property.Value.GetRawText();
        return update;
    }
}
