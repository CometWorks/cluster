# Ghost grids

SE-2849, the prototype of SE-2837's unit ownership. A ghost is a copy of a grid that another node simulates. The node
that shows the ghost never simulates it: it builds the grid from the source's builder, keeps its physics out of Havok,
gives neither the grid nor its blocks any updates and never saves it. Each frame
it puts the ghost where the source's last movement record says the grid is now, and the game's replication shows the
ghost to that node's clients like any other grid.

Placement tells each player's node which remote grids are within `unit.wakeMeters`. The current owner reports
the grid IDs with the unit's position. The Gateway returns the nearest units first, including units on another
host or in another region. The viewer starts at most one snapshot every 50 ms and keeps at most four requests
in flight. A late reply cannot replace a local grid or a shadow. Once a grid leaves the view of every player on
this node for `ghost.leaseSeconds`, the node drops the plain ghost, up to 2,000 blocks of them a second (SE-3161: the 54
stations around a player who left went in one frame of 2.5 s). A unit that ends with its grids gone (deleted,
ground down, stored, destroyed) is not waited out: the Registry names those grids in every node's heartbeat answer
for 15 s (`GridsGone`), and a node drops its plain ghost of one at once (`GhostGrids.DropGone`, SE-2997). That also
reaches the node that owned the unit before a flip, whose grids became ghosts with no lease running and stayed for
good. A grid deleted from a unit that lives on, such as a docked ship, is in no such list. So a node asks about
every plain ghost that got no feed for 5 s, in view or not (`SilentGrids` in the heartbeat, each ghost every 3 s, at
most 200 per heartbeat), and the Registry adds those that no loaded unit has to `GridsGone` (SE-2849). So the ghosts
of a unit that is offline for a minute go too, also on a node it left earlier with no player near (SE-3169). A unit that
is offline for a moment, as after its node crashed, keeps them, so no player sees it vanish and come back. It names a grid only
when every heartbeat it answered in 2 s found the grid in no unit. Such a ghost is gone about 10 s after its grid.
After a Gateway restart it names none until every loaded unit has told its grids; the log names a unit that keeps it
waiting once a minute ("has not reported its grids"). A node or Gateway that hangs costs no ghost: its units keep
their rows, and without an answer the ghost stays. The question adds no request, only up to 200 ids to a heartbeat.
With more silent ghosts than that on a node, each is asked about less often: 5,000 take 25 heartbeats.

For the grids that do have a unit, the same answer names the node that owns it (`GridSources`, SE-3336). A node that gave
a unit away shows its grids as ghosts of the new owner. When the unit goes on to a third node and no player is near, only
this answer tells the first node: its ghost follows the new owner (`GhostGrids.TakeSources`). For that the ghost has to
fall silent, so a node feeds a grid it gave away for 5 s only (`GhostGrids.PassedOn`). That bridges the time until the
nodes with players near get the new owner in their list. Before, the second node passed the poses of its own ghost on for
good, and the first one asked it for the grid's shell every second, for up to 82 minutes in a live log. A snapshot for a rebuild that fails is asked
for again after 3 s, then after twice as long each time, up to 48 s. When a player is near and the full grid is wanted, it is
asked for every 3 s.

A node that stands still for some seconds (a long frame, a garbage collection) sends no report, but it still owns its
units. Until the Registry holds it for dead, its grids stay in the lists with `Silent` set, at the places it reported
last, and its players keep their own list (SE-3007, `DirectGateway.NodeSilences`). A viewer keeps the ghosts of a
silent node. One that moved goes on for `ghost.maxExtrapolationMs` (3 s) and then stands; when the node is back, the
ghost returns to where the ship is. The viewer fetches no new ghosts from that node. Without this, a standstill longer
than the lease made the other node drop all of the ghosts and build them again, and with it every client near.

The ghosts of a dead node go with the first list after the Registry has declared it dead, but not before their lease has
run since the node was last heard. A crashed node is dead when its node lease is over (`CLUSTER_LEASE_TTL_SECONDS`, 15 s
with the cluster's own launcher), a few seconds later than its ghosts went before SE-3007. A node whose host says that
its process still runs is held for up to 60 s, one that sends heartbeats without simulating for 90 s, and a region host
behind a lost link for its link-loss window (`network.regionLink.holdSeconds`, 180 s); its units stay with it for that
time, and so do their ghosts.

A viewer that got no list for more than 3 s takes that time off the leases.

An operator can also request a view with
`POST /cluster/ghost-watch`. See `Models/GhostDiscovery` for the late reply checks and `Models/GhostFlip` for
ownership, shadows and the flip.

## Unit ownership

A unit is a connected grid group, the thing one node simulates. The cluster runs on units only (see "Units only"). The Registry
keeps an owner row per unit (`ClusterRegistry/UnitOwnership.cs`, SE-2850): the owner and its unit epoch, the owner
before the last flip, and at most one pending grant to a target node. It talks to the nodes only in the heartbeat. A
node reports each unit it holds anything of (its role and epoch, the decisions it has handled, a query, a grant it
gives back, a probe answer), and the answer carries what the Registry owes it: who owns a unit at which epoch, the
pending grant to its owner, and the probe to the grant's target. Each is repeated until it is handled, so a lost
heartbeat loses nothing.

- A grant is a permission for one handover. The owner takes it once and gives it back after its announcements went
  unanswered; the target's report of simulating at the grant's epoch commits it.
- While a grant is pending and a node asks who owns the unit, the Registry probes the target, and its answer binds it:
  started commits the grant, not started is a promise never to start at it and the owner resumes at a new epoch. The
  question of a shadow whose grant is older than the pending one doesn't count (SE-3446).
- A lost owner's unit goes to the owner before the last flip, which still holds or has saved the final state, else to
  the live node with the fewest units. A grant target takes a lost owner's unit only if it holds a shadow.
- `Shared/Cluster/UnitNodeState.cs` is the node's side: it ignores a decision that is not newer than one it acted on,
  or that names it from before a grant it has taken.

Placement creates unit rows, grants them and asks for the flip (`/registry/units/create`, `/registry/units/grant`,
`/cluster/unit-flip`); the tests and operators call those by hand, and "Placement" below moves existing units. The Registry stays the only decider: unlike the region delegation of SE-2300, a flip needs no
round trip to it at the moment of the handover, because the grant is prepared during pre-sync and the target's start
commits it afterwards.

## Shadows

Once the Registry has granted a unit to another node, the grant's target keeps a full-state shadow of it (SE-2851,
`Shared/Cluster/GhostGrids.Shadow.cs`): a copy that applies the owner's states and is never simulated. It is what the
flip (SE-2852) starts from.

- **Start.** The owner learns of the grant in its heartbeat answer (`UnitService`, the node side of the unit rows) and
  starts a stream to the target. Each heartbeat brings the stream in line with the unit's state: it runs while the
  owner simulates the unit and holds the grant, and stops when a decision ends the grant.
- **States.** Every `shadow.intervalMs` the owner takes the builders of the unit's grids (the physical group of the
  unit's grid: mechanical links, connectors, landing gear) on the game thread, without running the scripts' `Save()`
  (vanilla runs it only when the world is saved). Off the game thread it serializes each grid's header (the builder
  without blocks) and each block, and sends `POST /cluster/ghost-shadow` with what changed since the state the target
  acknowledged last: changed headers, changed and removed blocks, grids that left the unit. The first state, and any
  state after a refused or lost one, is a snapshot of everything.
- **Apply.** The target upgrades its ghost of each grid in place to a shadow, and from then on a state is applied to
  it with the handover delta's appliers (`DeltaAppliers.Apply`): inventories, timers, mod storage and custom data,
  programmable block storage, program and argument, timer block countdowns, battery charge, tank fill, text panel
  screens, names and switches.
  A full ghost of a unit already has the source's entity ids and names and remembers the builder it shows (SE-2916),
  so the first state is applied to it as a delta on that builder. A block's first custom data or mod storage adds the
  storage component to the live block. An armor block whose bytes differ but whose fields don't counts as unchanged.
  The pose stays with the ghost feed.
- **No long frame.** (SE-3168, with `flip.keepView` and `ghost.buildMs` on.) Grids of the unit that have no full ghost
  here are built first, as plain ghosts and over several frames (`Shared/Cluster/GhostGrids.ShadowBuild.cs`). Until all
  of them stand the target answers 409 `building` and applies nothing, and the owner sends its state again after
  `shadow.intervalMs`. After `flip.readyWaitSeconds` these builds go first and get `unit.buildBudgetMs` of each frame
  instead of `ghost.buildMs`. After twice that time, or when none is under way, the rest is built at once, with a warning
  in the log (SE-3398: a ship of 10,000 blocks was started again from its first block and froze the node for 8 s). A change no
  applier covers (a block added or removed, damage, a changed armor block) no longer builds the grid again: its ghost
  stays as it is, and the end marker builds the grid once from the unit's state. Before that a ship of 70 grids held up
  its next node for up to 6.8 s, twice, since the announcements went unanswered and the flip was abandoned.
  With `unit.startOverFrames` a ghost that the end marker would build again is built anew here too, over several frames
  while the owner simulates on, and counts as missing until then (SE-2848, `RenewCause`): one that shows an outdated state,
  and one that this node simulated before and that has a piston, a locked landing gear or a safe zone block. Once per
  grid and grant, so a block that changes all the time doesn't hold the flip.
- **Guard.** A state is taken only as the model's `OnDelta` allows (`UnitNodeState.OnDelta`): for a grant newer than
  any it refused or saw decided, and newer than the state it holds. The target answers 409 to anything else, and the
  owner's next state is a snapshot.
- **Stamps.** Every state carries a stamp: the source's wall time in ticks, raised by at least one above every stamp
  the node has seen. It orders the states of a unit like a sequence number (the recovery rule of `StateDurability.md`)
  and still tells when a state was taken. Shadows and auto-saves keep their stamps, so a node can start from the newest
  of its own copy, its shadow and the auto-save.
- **End.** When the grant ends without a flip (the owner keeps the unit at a new epoch, and the Registry tells the
  target), the target's shadow goes back to a plain ghost: it keeps its entity and the source's ids, and remembers the
  shadow's last state for its next upgrade. It stays for at least 20 s, also with no player near: an abandoned flip is
  mostly tried again.

Placement can withdraw a pending grant (`POST /registry/units/withdraw`, the model's `RegWithdraw`): the Registry
probes the target as for a frozen unit, and the answer decides. "Not started" binds the target, the owner keeps the
unit at a new epoch and the target's shadow ends.

The owner of a unit also writes the unit's auto-save to the Registry (`POST /registry/units/save`, the scripts'
`Save()` runs as for a world save). The Registry keeps the newest per unit, written by the owner or the owner before
the last flip.

Periodic saves (SE-2893) are paced so that hundreds of owned units don't flood the Registry's lock:

- The owner checks each unit every `unit.saveSeconds`. Boarding, leaving or changing seats brings the affected
  ships to the front of the queue on the next character sample, normally within a second. These saves still
  respect the new owner's initial delay and the node's write budget, and a unit gets at most one per
  `unit.passengerSaveSeconds`: a body hopping seats or drifting along the edge of the unit's box would otherwise save
  the whole unit once a second. Changes can roll back until the save commits. The body itself can't get lost in that
  time: it boards with a save of its own (SE-2982, see "Characters"), which the first unit save with the body replaces.
  A failed passenger save retries after a second if the owner still holds the same epoch.
- An upload may take 30 s (SE-3088), so a big ship gets through from a host with a slow link to the Registry. It is
  given up 10 s after its start where something waits for it: a maintenance pause, a stop of the node, or the unit's
  handover to its next owner. A failed periodic save is tried again after 10 s. An upload that
  takes more than 2 s, and each retry, needs one of 4 slow slots beside the 4 normal ones; an upload that finds none
  free is given up at 10 s. So a unit whose saves don't get through takes a normal slot from the others only once. The Registry keeps the save with the
  newest stamp, whatever order they arrive in. Self-tests: `unit-save-limit` and, on a node, `unit-save-late`. Rig: `Test/slow_unit_save_scenario.py`.
- It saves the unit only when it changed since its last save at this epoch, or that save is `unit.saveMaxSeconds` old.
  A change is a grid that came or went, a changed block count or integrity (damage, building), a move of more than
  `unit.saveMoveMeters`, stored energy or gas off by more than 5 % of capacity, an item type whose amount moved by
  more than 5 % of itself or of the unit's cargo capacity, or a block setting: a synced field (on/off and terminal
  settings), the name, custom data, owner or show on HUD. Synced fields that carry running state (stored power,
  production progress, turret aim, connector and landing gear state and the like, `StateSyncs` in
  `GhostGrids.Shadow.cs`) don't count, and a timer's countdown isn't synced. Text and programs that are not synced
  fields (LCD text, programmable block code and storage) are saved by the age limit.
- A node writes at most `unit.savesPerSecond` saves and `unit.saveBytesPerSecond` bytes per second, four at a time.
  A unit over the budget waits for the next pass, and the unit that has waited longest goes first. When a node owns
  more units than its budget covers, all their saves get older together: watch the age of the oldest save below.
- The Registry commits a periodic save with its next flush. The final save after a flip and the park save, which the
  node acts on, are stored before the Registry answers.
- Every minute the node logs `unit_saves` with its owned units, saves, skipped and deferred ones, errors, and the age
  of the oldest and 95th percentile last save; `GET /cluster/ghosts` has the same numbers under `shadow`.

## The flip

A flip hands a unit from its owner to the grant's target in one tick (SE-2852, `Shared/Cluster/GhostGrids.Flip.cs`),
the way the GhostFlip model validated it (`Models/GhostFlip`, README "Findings").

1. Placement asks the owner to flip a granted unit (`POST /cluster/unit-flip?unit=`; `flip.auto` flips every granted unit
   once its shadow holds a state). The owner waits until the target has acknowledged a state. Players aboard go with
   the unit (see "Players aboard" below).
2. The owner announces "I release at wall time T", `flip.leadMs` ahead, and simulates on. It announces only when the
   target has a recent state and no state is on its way, and sends no further state until the flip is over (see "Large
   units over a slow link" below). The target's shadow acks
   that T (`POST /cluster/ghost-announce`), unless the unit will be inside a grid it simulates then (see "No start
   inside another grid" below).
3. At T the owner stops only with the ack for that T. It takes the final state (the scripts' `Save()` runs), turns its
   grids into ghosts of the target (see "Keeping the entity" below), sends the final state with the end marker on the shadow stream, and writes it as the unit's auto-save. The
   final state is a delta on the last state the target acknowledged, or a snapshot while a state is still on its way
   (or when the target answers that it holds another one). Without
   the ack it keeps the unit and announces again; after `flip.attempts` announcements it gives the grant back.
4. The target starts on the end marker: it applies the final state to its shadow, and the shadow's entities become
   the simulated grids. The end marker has a checksum over the unit's whole state (SE-3168). A target whose state has
   another one doesn't start; it answers 409 `base`, and the owner sends the whole final state at once
   (`stateMismatches` in `GET /cluster/unit-flips`). It tells the owner in its answer, and the Registry by reporting the role `sim` at the grant's
   epoch, which commits the grant. The heartbeat with that report goes out as soon as the unit has started, not at the
   next full second, since the players aboard move only then (SE-3074, `ClusterRuntime.WakeHeartbeat`).
5. The owner drops its final state once the target started and the state is saved (decision 2). The ghosts it made at
   T follow the new owner's feed from then on.

**Rock cut near the unit.** A ship that digs until T leaves its last cuts in the owner's dirty voxel ranges and outbox,
and the target has them some hundred milliseconds later, or as late as the World Authority lags. Started before that,
the ship is inside rock the owner had cut away. In the test that was the last 2 m of a shaft with a healthy World
Authority, and with a slow one the ship was pushed 5 m up, back to the old floor. So the cuts go first, and the target
starts no unit before it has applied them (`GhostGrids.HoldsCuts`). "Near" is within 50 m of the unit. Cuts of other
nodes that the owner applied count too (`VoxelCuts`).

1. Before the announcement the owner publishes the dirty ranges near the unit, settled or not. Once the World Authority
   has answered them, the announcement names the position they reach in the voxel journal. A target that hasn't applied
   the journal up to there answers 409 `voxels` instead of the ack, and the unit simulates on. The position stays the
   same until the ack, so a ship that keeps digging gets through. These answers count among `flip.attempts` the way
   `overlap` does (see "No start inside another grid").
2. At T the owner publishes the cuts made since, and once more 50 ms later for a drill's late cut. It asks the target
   every 30 ms (`POST /cluster/voxel-applied`) and sends the end marker when the target has them. A unit with no cut
   since the ack doesn't wait. (A drill that starts in the last frames before T, after a pause, can still land its first
   cut after the stop; the target then gets it some 100 ms after the start.) If the World Authority owes an answer for over 1 s at T, the owner doesn't stop at all
   and announces again.
3. The end marker names the position too, and the target checks it again before it starts the unit. After
   `voxel.fenceSeconds`, and always 1.5 s before `flip.queryMs`, the owner sends the end marker all the same. A target
   that still lacks the cuts refuses with 409 `voxels`, and the unit goes back to the owner at once and in place, as
   after an `overlap` at the end marker. The owner logs `voxel_flip_fence ... met=False`.

The game generates procedural asteroids only around entities that it saves, and a ghost isn't one. So a target with
nobody else near may have no asteroid around the shadow, and the asteroid would appear around the ship just after the
start, whole, until its journal is replayed. When the target is asked for a storage it has no voxel map of, it has the
game's generator make the asteroids within 50 m of the shadow (`VoxelJournalService.MakeAsteroids`), with the name,
seed and entity id they have everywhere. It answers `voxels` until the journal is replayed into them. An asteroid that
the owner got from a saved base counts as one cut that spans it all.

A storage that still has no voxel map then is not waited for: a planet's boulder, a pasted voxel map, an asteroid that
was deleted on the target. Their edits are journaled too, but the target has no rock there. A boulder that the planet
makes later appears whole for the moment until its journal is replayed.

An asteroid whose saved base can't be installed (missing, broken, out of reach, or of another size than the asteroid
generated there) holds a flip: the unit stays on its owner, where the rock is right. A resume near it waits too, for as
long as it takes. The node tries the base again 10 s after a failure and, from the sixth failure on, once a minute, and
the units start as soon as it is installed. The log names the storage and the waiting units at the first failure and
then every 5 minutes: `ERROR: voxel_base_unusable storage=... units=...`. To end the wait, bring the base file back
(`path` in `GET /registry/voxel-bases`, with the same checksum). `voxel.fenceSeconds` 0 starts the units without it, in
uncut rock, which can destroy them. Meanwhile the unit keeps its row and its save, backups contain it, and nothing else
waits: neither the node's start nor units elsewhere. A player whose body is aboard gets the respawn screen when they
join. If they wait there until the unit has loaded, Respawn puts them back into that body. If they respawn earlier, two
bodies of the player exist once the unit is there. The World Authority keeps the one the player controls and has the
other removed (`CharacterElection`). What that one carried stays next to its place in a bag with the "body location"
GPS, as after a death (`AbandonedBody`, `character.closedBodyBag`).

An older target that acks without a look at the cuts is not used while there are cuts near the unit.

While the World Authority is silent, a unit with unanswered cuts near it stays on its node. A retiring node waits for
such units until its drain's patience runs out, and a closing one saves them in its final pass. A closing node also
waits up to 10 s for a unit it has stopped and the target has not started yet.

**Frozen units.** A stopped owner that hasn't heard "started" within `flip.queryMs`, and a shadow with no state or end
marker for that long (after an acked T, or since the last state that came for its grant), ask the Registry who owns the
unit. A state answered with "building" counts too (SE-3407): the owner is still there, however long the target needs to
build a grid again. While the grant is pending the Registry probes the target, and the answer binds it. "Started"
commits the grant. "Not started" is a promise never to start at that grant, after which the owner resumes at a new epoch
and a late end marker is dropped. A question counts only for the grant it is about: a shadow that asked about an older
grant doesn't end the pending one (SE-3446). A node that can't reach the Registry keeps the unit frozen.

**A failure in the tick.** Each unit's flip, stop, resume, shadow stream and save, and each step of the ghost
grid tick, catches its own exceptions (SE-3379, `GhostGrids.Guard.cs`), so one unit that fails can't hold up the
others. The unit pass that groups all units together is one step. The part is tried again on the next frame, a save
after 10 s. The log has `tick failed at <part> <unit or grid>` once a minute
for each part. With `flip.auto` or `unit.placement` the owner asks for the flip only with a stream of the unit's current
grant: a grant that was given back leaves its stream running until the Registry has heard of it.

**Large units over a slow link** (SE-3377). A base of 14,000 blocks with 12 projectors failed its move from one region to
the other again and again, and stood still for 11 to 13 s each time. The target took seconds to compare one state,
because of the projectors' blueprints, and it did so on the only thread that answers the other nodes. At T another state
was on its way, so the end marker waited behind it. After `flip.queryMs` the owner asked the Registry, the probe bound
the target, and the end marker came too late. Then placement ordered the same move again.

- The target takes the states of a unit in order, away from the thread that answers requests
  (`Shared/Cluster/GhostGrids.ShadowTurns.cs`), so a large unit no longer delays anyone else's request.
- It looks at a projector's blueprint only when nothing else tells whether the block has changed, and then compares the two as
  bytes first (`GhostGrids.Blueprints.cs`).
- While a state is arriving or being worked on, the target doesn't answer the Registry's probe and doesn't ask on its own,
  for at most 10 s. The Registry repeats the probe.
- Any refusal of the end marker, apart from `base`, makes the owner ask at once instead of after `flip.queryMs`.
- After a failed flip the unit isn't granted to that node again for 15 s, then 30 s, 60 s and so on up to
  `unit.refusedSeconds`. A summons waits too; a retiring owner and an administrator's pin don't. The count is forgotten
  10 minutes after the last wait. The Gateway logs `grant N failed, node-X did not start it (2 in a row)`.

Scenario: `Test/large_move_scenario.py` (P2-LARGE-MOVE-REGION between two regions). Self-tests:
`ShadowTurnsSelfTest` and `BlueprintSelfTest` on the node, `TestUnitRestPairRefused` in the Registry.

**A grant that is over.** The answer to a query names the owner at the row's epoch. A grant given back leaves that
epoch as it was, so a target that had seen it ignored the answer and kept its shadow, also after the unit was deleted.
A shadow is a ghost that nothing closes, so players saw the grid until the node restarted. The Registry now answers
every reported shadow whose grant is no longer pending, or whose unit has ended, with `over` and that grant's epoch
(SE-2849). The shadow becomes a plain ghost, which follows the rules of the introduction. An `over` for an older grant
does not touch the shadow of a newer one.

**No start inside another grid.** A unit that becomes physical while its blocks are inside a grid the node already
simulates is torn apart with it. Seen with a ship flying at another node's ship at 30 m/s: the takeover ended with the
two fully inside each other, six pieces split off within 0.1 s, and the pilot lost the session (SE-3029). The target
of a flip checks for that twice (`GhostGrids.StartOverlap`, the test in `Shared/Cluster/UnitOverlap.cs`).

- At the announcement it predicts where the unit's grids will be at T from their movement records, and one and two
  frames later. While they would be inside a grid simulated here, it answers 409 `overlap` instead of the ack. The
  owner simulates on and announces again 100 ms after the answer, so the takeover comes with the first T at which
  the unit is clear: in the first client test the give-back and the next grant took 2 to 4 s, and a ship creeping
  through a station at 3 m/s was taken over 93 m behind it. For `flip.overlapWaitSeconds` after the first such
  answer these announcements are not counted among `flip.attempts`; after that they are, and the grant goes back.
  Placement orders the same takeover again once the unit has moved 0.5 m, or after `unit.refusedSeconds` (SE-3230). A
  ship standing inside another node's grid was granted there every 34 s for 21 minutes before that. Meanwhile the
  unit passes through the other grid as a ghost, which is the lesser fault. The session of a player aboard stays
  with the owner all the time and moves with the unit in the flip that goes through. The owner never stops here, so
  a pilot stays in its seat.
- A target that has given no answer at all by T has a game thread that stands still, for a build or a save. The owner
  simulates on, waits for that answer and announces again. For `flip.readyWaitSeconds` from the first such T these
  announcements are not counted either (SE-3168); a request that fails is. When the answers take longer than two thirds
  of `flip.leadMs`, T is announced further ahead, up to 2 s.
- At the end marker it checks the final state's pose, since the prediction can miss a ship that turned or braked.
  A unit that is inside a grid is not started. The target answers 409 `overlap`, the owner asks the Registry at
  once, and the frozen unit goes back to it as under "Frozen units": the probe binds the target, the owner resumes
  at a new epoch, and the players sent at T stay with it. The unit stands still for two or three heartbeats,
  which both nodes send every 150 ms for 3 s after the refusal (`ClusterRuntime.HastenHeartbeats`).
  The owner resumes such a unit in the entity it had (`GhostGrids.ResumeInPlace`): the stop kept the grid as a
  ghost with its pilot seated, the target said that it built nothing from the final state, so the entity is that
  state. Its bodies go back into Havok, its blocks update again and its scripts go on. A rebuild would close the
  grid under the pilot: the game then puts the body beside the seat, and the copy in the builder has to go as a
  duplicate, which is how the first client test lost the seat. A unit of several grids, one with a locked landing
  gear, a connected connector or a safe zone block, and one whose stop closed its grids (`ghost.keepEntity` off) is
  still built again. Whoever sits in it at that moment, pilot or passenger, is put into the same seat of the new grid
  (`SeatAgain`, SE-3085), and beside it when the seat is gone or taken. A client that has to get the grid anew loses
  the standing body first and gets it back in its seat: with the body still there, the game client can crash. A body
  that left its seat or died since T isn't put back, nor is one from a unit whose grids closed at the stop: that
  already put it out.
  `flip.resumeInPlace` = false builds every unit again.
  The order of the bodies matters at the stop and at the resume (`DisableBodies`, `EnableBodies`): the blocks' bodies
  leave the Havok world before the grid's and return after it. The other way around a connector or a door loses its
  rigid body for good, and a connector then throws in the next frame and ends the game loop (SE-3064).
  A collector or a merge block that gets power while its grid is a ghost switches its body on without a world to put it
  into. `EnableBodies` puts it into the world and makes the collector's constraint to the grid (SE-3069).

The owner can't be asked to wait at the end of a flip: it has stopped at T, and nobody simulates the unit until the
target starts.

What counts as inside: a block's cell of one grid reaching into an occupied cell of the other by more than
`flip.overlapToleranceCm` on every axis. Only grids whose world boxes meet are compared, and of their blocks only those
within the other grid's cell range, so a ship in the hollow of a station ring is clear. Touching is clear: a landing
gear on a pad, connectors facing each other, a hull lying on a hull, a ship parked in a hangar with a few centimeters
to spare. A moving unit is held for any block's cell.

Cells are cubes and most blocks are not, so a rover on a ramp or a ship beside a thin wall shares a cell with a block
it doesn't touch, and holding those would stop rest join and the players' meeting rule from bringing them onto one
node. For a pair at rest relative to each other (under `unit.restSpeedCms`: docked, landed, parked, riding the same
carrier, or stopped inside) the cells therefore only name the blocks to look at, and their shapes decide
(`GhostGrids.ShapeOverlap`). Each block of the arriving grid that shares a cell is tested the way the game tests a
block before it places it: its model's collision shapes, or the hull of its armor shape, or its box, in a
penetration query against the Havok world, where the other grid's body is. Havok answers yes or no, also for shapes
that only touch, so a block in contact is tried again moved by `flip.overlapToleranceCm` in 26 directions, and one
free place means that it is no deeper than that. A landing gear on a pad and a connector at a connector pass; a block
half a meter inside another does not. The first version counted only a full armor cube inside a full armor cube at
rest, and a ship that had stopped inside a station with its connector in the station's connector was taken over and
broke (34 blocks to 29). `flip.overlapShapes` = false brings that rule back. The cost is one query per block that
shares a cell and up to 26 more for each one in contact, at the announcement and at the end marker of a pair at rest.

Each hold and each refusal logs one line with both units, the grids, the depth by cells, the number of cells, the
relative speed and at rest what the shapes said; the holds of one flip repeat several times a second and are logged
every 2 s with the number of lines left out. A unit that is let through next to a grid logs what was measured too
(at most two lines a second): the cells it shares and that no shape is deeper than the tolerance, or that it is
clear of the grids it meets. `GET /cluster/unit-flips` counts them (`overlapHolds`, `overlapRefusals`,
`overlapShapeTests`, and on the owner `heldAnnouncements`, `resumesInPlace`, `refusedResumesRebuilt`).
`flip.overlapGuard` = false turns both checks off.

A ship that stops inside a station of another node stays with its owner: every takeover is held or refused while it
is inside, the pilot keeps the seat and can fly out, and once the ship is clear the next announcement is acked.

**The way out (SE-3484).** Two units at rest inside each other on two nodes would stay so for good: drones sat in a
player's grinder pit for hours, and every takeover was refused. So one of them slides out
(`Shared/Cluster/GhostGrids.PushOut.cs`):

- The target of the refused takeover picks the unit that gives way, as it alone knows all grids of both: never one with
  a static grid, else the one with fewer blocks. If that is the arriving unit, the 409 answer carries `givesWay`, and
  the owner slides it; otherwise the target slides its own. With a static grid on both sides nothing moves. A node of
  an older version ignores the field, and the units stay as they are.
- After a second at rest, a worker thread looks for the shortest straight way that ends clear of every grid
  (`PushSearch`, in 26 directions, up to 30 m). The unit passes only through the ghosts it is in already. It enters no
  other grid, real or ghost, and never goes down in natural gravity.
- A grid that is wholly in a safe zone stays wholly in it. One that is outside doesn't go in, and one that is partly in
  goes no deeper. A unit that can't get out under these rules stays where it is.
- The unit slides at `ghost.pushOutMps` and stops there for 10 s. The takeover waits for that stop, so the unit
  doesn't drift on after it. One that was not taken over by then is lowered back in natural gravity, so that it
  doesn't fall.
- It waits while somebody who isn't in a seat is near it, and goes back when somebody, a grid or a safe zone comes into
  its way. It stays where it is while a player steers it or while it is docked to something that isn't in its unit.
  Two ships near each other go one after the other.
- Terrain isn't looked at. A unit that something holds, such as a landing gear locked to the ground or the terrain it
  is in, tries three ways and then rests for 5 minutes.

`pushOut` in `GET /cluster/unit-flips` has the units at it, how many got out and how often there was no way, and the
longest frame.

**Back to the front of the wall (SE-3526).** The way out needs a refused takeover. A ship can also end up in a grid that
the same node simulates, and there is none then. Two ways in are known:

- It flew at a station of another node and passed through the station's walls as a ghost. By the time one node got both,
  it was inside, touched nothing, and the takeover went through. In a closed station it stayed there.
- It hit the station without Havok's continuous collision detection, which the game switches off for grids in contact
  when physics is overloaded. Thin blocks, such as magnetic plates, went through the glass. Havok then holds the plate
  from behind and the hull from the front, and full thrust doesn't free the ship. In a safe zone no block breaks that
  would.

Such a ship goes back to the front of the wall (`Shared/Cluster/GhostGrids.PutBack.cs`, `WayBack.cs`):

- A ship faster than `ghost.putBackMps`, or the ghost of one, is watched for 30 s, or until it is at rest. Its place is
  noted ten times a second.
- When its ghost gets real, and every second after that, rays follow the way of each of its cells from place to place.
  A cell that ends up behind a grid went through a wall. One that dipped into the wall and came out again, or went
  around its edge, did not. A cell counts only where the ship has a body: the corners of a wheel's cells are empty.
  Doors don't count as walls, as they may have been open.
- Only a grid that stood all the way is a wall. The places are noted in the world, so a carrier that brakes would seem
  to have moved its walls through the ship in its hold.
- A ship that is farther from its last place than it can fly in the time has jumped, or was moved in one step. Its
  places are forgotten.
- The ship goes back along its own way, in one step, to the nearest place in front of that wall where it is clear of
  every grid. It is at rest there. It can't get to a place it has not been at or could not have stopped at.
- It stays where it is while it is locked or docked to something outside the ship, while somebody stands where it would
  go, and when that would take it out of a safe zone that holds it or deeper into one. A ship that flew all the way
  through is left alone.
- Of a ship with more than 2,000 cells only every second cell is looked at, every third above 4,000, and so on. A single
  plate of such a ship can be missed.

`putBack` in `GET /cluster/unit-flips` has the ships watched, those put back, those that fit nowhere on their way or had
a safe zone in the way, and the time it took. `Test/arrival_scenario.py` is the test.

**No start with blocks missing (SE-3116).** The game doesn't build a block whose entity id is taken and tells nobody.
A ghost older than a split still has the blocks of the parts, so the parts started on its node without their cargo
containers, lights and batteries, and the next save kept it that way. Now (`Shared/Cluster/GhostGrids.BlockIds.cs`):

- Before a unit, a shadow or a ghost with the ids of its source is built, every ghost here that holds one of its
  blocks' ids goes, in the same step. Discovery brings back a ghost that is still in view, as its grid is by then, and
  the players who see it keep their copy until then (SE-3201). A
  plain ghost doesn't push out the shadow of a unit on its way here, nor the entity that a stopped unit may go on in:
  it is the older one, does without these blocks and is fetched again (see "How it works", step 3).
- A grid simulated here keeps its blocks. While it has some of an arriving unit, the target answers the announcement
  and the end marker with 409 `ids`, like an overlap, and the unit stays with its owner.
- A unit this node already owns waits for such a grid, one try per retry of the resume. After 10 tries it starts
  without those blocks: they are in the world with the other grid, and the unit would never start otherwise. Before
  that the node writes the unit with all its blocks as a blueprint into the folder `incomplete` of its unit copies,
  where nothing deletes it, and logs a `WARNING` with the path, the other grid and the counts. If it can't write the
  file, the unit isn't started.
- A retiring node isn't held up for good: the drain waits 5 minutes for units that find no node, then the node closes
  and saves them, and the next owner starts them as above.
- The ghost that a stop leaves behind has its player for another second or so: the body sits in it, or stands on it,
  and the player steers from this node until the Gateway has moved the client. Meanwhile nothing replaces that entity:
  it isn't fetched again and doesn't change its detail, and a shadow or a unit with ids of it waits, up to 15 s. The
  player would lose the seat and couldn't steer on the new node. A Gateway that restarts may never say that the client
  has moved, so after a minute only a connected player who still sits in it counts.
- A block the server can't build at all (an unknown type) is missing on every node and holds nothing up. The node logs
  the grid with both block counts.

`GET /cluster/unit-flips` counts the held announcements and refused end markers (`idHolds`, `idRefusals`), the shadow
states that waited for a player (`leaveHolds`), the ghosts that made way (`idGhostsDropped`) and those built again as
they had too many blocks (`idGhostsRefreshed`, see "How it works", step 3).

**Soft wall, off by default.** `ghost.softWallMps` above 0 makes ghosts solid for slow units: the node that simulates
a moving unit keeps it out of the ghosts it shows (`Shared/Cluster/GhostGrids.Wall.cs`), so the unit does not end up
inside. It is off (`0`) because it also acts on ships it should leave alone: a parked ship that a ghost flies into gets
the ghost's velocity, and putting a ship back moves everything docked to it, a station too. With 15, the speed it was
written for:

- A grid moving slower than `ghost.softWallMps` against a ghost is stopped in the frame before its blocks
  would enter the ghost's cells: it gets the ghost's velocity and no spin. The test is the cell test with 5 cm of
  tolerance on the pose two frames ahead. The unit stands at the ghost's surface until the Registry brings the two
  onto one node (rest join, the contact rule at rest), where the guard finds it clear and Havok lets it touch.
- A grid found inside a ghost and slower than that, because it entered fast and braked or came back from a refused
  takeover, is put back where it last was clear of the ghost, with the ghost's velocity. That pose is on its own
  track, so nothing else was there a moment ago. The owner does this and not the target, because the owner simulates
  the unit and can move it without a change to the flip: the target still starts exactly the final state it was
  sent, and never has to start a unit that overlaps. A grid this node never saw clear of the ghost (parked there
  before the two were split) is left where it is.
- A faster grid passes through as before. That pair is the contact rule's (`unit.contactWaitMps`, the same speed),
  and the guard holds its takeover while it is inside.

Cells are coarser than blocks, so the wall stands at the cell faces: up to a cell before a sloped surface, and at an
open hangar door's block. The stop there lasts until the two are on one node. Cost per frame: a tenth of the ghosts
ask the game's entity tree for the grids near them (one box query each); a pair found costs a few reads while its
boxes are apart, and one cell test (two for a slow grid) while they meet. A cell test visits the smaller grid's
blocks or the bigger grid's cells around the smaller one, whichever is fewer. `softWall` in
`GET /cluster/unit-flips` has the pairs watched, the stops, the put-backs, the tests and the time; all of them stay
0 while the wall is off.

Not covered: a unit loaded or resumed from a save inside another grid, two units that arrive inside each other in the
same frame (neither is simulated yet when the first one starts; the second one's end marker is refused), and voxels.
The rig cases are `Test/flip_scenario.py
--cases overlap-held,overlap-refused,overlap-refused-bodies,start-bodies,touching-taken`.

**Resume.** A node the Registry names owner starts from the newest of its stopped copy, its shadow and the Registry's
auto-save, by their stamps (decision 3), once it serves: a restarted node's startup clean-up would drop grids built
before that. A unit whose grids were deleted after this node held them is not brought back. A node that loses a unit
closes the grids it simulates.

A node given many units at once (a cluster start, the units of a dead node) builds them over several frames (SE-3016,
`Shared/Cluster/UnitBuildQueue.cs`). Each resume reads its copy off the game thread and then queues its build. A frame
builds queued units until `unit.buildBudgetMs` has passed, at least one, and leaves the rest to the next frames. All
grids of a unit enter the world in one frame, so one that takes longer than the budget builds alone in its frame. When a
unit of 2,000 blocks or more loads from its save, its grids are made over the frames before that one, like ghosts, for
`ghost.buildMs` per frame, or `unit.buildBudgetMs` when other units wait (SE-3335, `BuildAhead`). Those wait until it is
done. With `unit.startOverFrames` they enter the world over several frames as well, see "Starting over several frames".
Without it a grid with a pilot is still made in the last frame. With `ghost.buildMs` 0 all are. Of the waiting
units the next is one with a static grid before one without, then the one with the most blocks, then the one that
arrived first: the Gateway's rule for supports, "static and bigger first" (`UnitRestPlacement.Neighbors`, SE-2943), so
a pad is built before the ship resting on it. The order the Gateway decided the loads in does not reach the queue,
because every save is read on its own thread. The cost: a joining player's small ship is built late in a large batch,
at most the time the queue takes to drain (about a minute for 170,000 blocks). Known limit: a ship whose save arrives
while its pad's save is still being read can be built first; it is asleep when it loads alone (`unit.keepAsleep`). A queued unit stays "resuming": the node reports no grids and no place for it, so
the Registry and the join gate treat it as not built yet (`character.buildWaitSeconds`). The queue does not extend the
Gateway's stall limits (45 and 90 s without a new frame): frames go on while units wait, so a node that stops making
frames with builds queued is hung and is replaced as fast as any other. The start of a flip's target at T (unless it has
many blocks to build) and the thaw of a refused
park are built at once and are no part of the queue.

**Players aboard.** At T the owner takes the players aboard along (SE-2861, SE-2940, `Shared/Cluster/CharacterUnits.cs`
`AtStop`): a seated pilot rides in its seat's builder, and a body aboard on foot (inside the box of one of the unit's
grids grown by 3 m, unless it stands on another unit that stays here) is serialized and closed with the grids. For each
body it posts a follow to the Gateway (`POST /registry/character-units/follow`) and keeps the client's session, reporting the body as in transit. Once the
Registry names the target as the unit's owner, the Gateway takes the client's view from the source
(`/cluster/character-release`), creates a standing body on the target (`/cluster/character-arrive`), switches the
session and has the target adopt the client, and lets the source drop what it kept (`/cluster/character-drop`). An
online player's standing body stays live on the source until the release. The source holds it at the place it had at T
(nothing stands on a ghost's floor), and hands over the live body: what its player did with its inventory, helmet and
gas meanwhile counts. The ship flies on during that wait, so the place is one on the ship (`GridPlace`, SE-3032,
`character.keepPlaceOnGrid`): the grid the body stands on, which can be a subgrid, the place in that grid's axes and the
speed against it. The source holds the body there on the ghost. The target puts it there on the grid as it is when the
body arrives, with the grid's speed at that point added. A body in the air (jetpack, a jump, a ladder) goes along the
same way within 3 m of a grid when it is slower than 5 m/s against it. A faster one, one that
stands on the ground or on a station next to the ship, and any body whose grid the node
doesn't have, gets a place in the world: the one it had at T, or the last one on the ghost. The place goes behind the body's builder in an XML
comment, which an older target ignores. The unit is stopped by then, so nothing that goes wrong with one body may keep
it there (SE-3372): a body whose place can't be read goes with the one in the world, and a body on foot that can't be
taken at all stays on the source as a body alone, which hops after the unit about a second later. The pilots are looked
up before the stop: when that fails, the grant is given back and the unit simulates on. The log says which. Transfers from and to a ghost's inventories are
refused (`GhostGridPatches.cs`), since the ghost only shows what the target holds. A lethal hit between T and the
release doesn't kill the body on the source, seated or standing: the hit goes along (`/cluster/character-die`) and the
body dies on the target once its player controls it there, or on the source if the unit resumes. After the release the
source's copy takes no more hits. A body alone (a hop or a send) dies where it is until its release, which is then
refused. A logged-off player's body moves the same way, taken at T and without the switch. If the source resumes the
unit instead, the follow ends and the source keeps the body. A follow that fails, or that the Gateway never got, is
asked for again every `character.followRetrySeconds` while the source still marks the body as sent
(`DirectGateway.RetryFollow`): the body goes to the unit's owner with its death, a copy of a body another node reported
since T is dropped, and a standing body of an offline unit stays where it is. The CharacterUnits model checks these rules
(`Models/CharacterUnits`).

Without `flip.keepView` (see "Keeping the client's view") the release empties the client's view on the source, and the
target streams everything again. With `character.keepBody` = true (default false, SE-3032, `CarriedBody`) a body on foot stays on the client. The client knows
an object by its network id, so the target's new body takes over the ids of the source's body, its inventory and its
other parts, in the frame it is created. The ids go behind the body's builder in an XML comment. If the parts differ,
the target keeps its own ids, tells the client to destroy the old body and streams the new one. These bodies are always
streamed again: a seated, dead or climbing one, one whose player uses a remote control or turret, and one in natural
gravity without its jetpack. The client gets its grids back up to a few seconds after the release, and a kept body sank
5 m through the missing floor of a planet station on its player's screen. The node logs `character body ... keeps its
network ids` or the reason why not. Rig: case `keepbody` of `Test/character_units_scenario.py`.

**Scripts and autopilots go on where they were** (SE-3050). The object builders hold neither the memory of a
programmable block's script nor all of an autopilot's course. A script made again from its storage has lost its mode,
its route and its timers, but the thrust and gyro overrides it set are still on: a miner flown by its script turned
back and hit the ground seconds after a server change. Both now travel with the final state, in its plugin states,
to a target that starts the unit in place and to one that builds it again. They also go into the save of a unit that
unloads, as every unit does whose node retires or that is idle with no player near: loaded again, the ship flies on. A
node that doesn't know the entries ignores them, and the script starts from its storage as before. The closing save of a
node that stops with units still loaded holds them too (SE-3232), so scripts go on after a clean stop of the whole
cluster. After a node crash a script starts from its storage: the periodic saves hold no script memory.

- Script memory (`Shared/Cluster/ScriptMemory.cs`, `ScriptMemoryCodec.cs`; key `cluster.script:<block id>`). At the
  stop, after `Save()`, the owner writes the script's fields and all they reach: numbers, texts, collections, the
  script's own classes, delegates and running iterators. Blocks, inventories, surfaces, listeners and the like go as
  ids, and a block that is gone on the target becomes null and leaves the lists. The target compiles the same program
  text and fills a new instance instead of running its constructor, so the script's next run follows the last one.
  Its update frequency and run times go on too.
- A script starts from its storage, and the node logs why, when its memory holds a type the codec doesn't carry, has
  more than 200,000 objects or 8 MB, took more than 100 ms to write, or was written by another program text. A unit's
  scripts share 1 MB of packed memory. A recompile by a player starts from the storage, as it always did.
- A script that starts from its storage on a node doesn't know that it was flying. Its ship brakes: the thrust and gyro
  overrides of all the unit's grids go off and the dampeners on. That happens before the script's constructor runs, so
  a script that finds its way back from its storage has the last word. It also covers a node crash. Left alone are a unit with a static
  grid in it (docked), a script whose text names no `Override` (a display script on a ship that another script flies),
  one that is switched off, and a recompile by a player. The node logs `script of block ... starts again, its ship brakes`.
- Autopilots of AI Flight and Remote Control blocks (`Shared/Cluster/AutopilotHandover.cs`; key `cluster.autopilot`):
  the waypoint flown to while a detour is on, which vanilla saves as none; the direction of a patrol; the start of the
  leg; and a waypoint's action that is still due.
- Timer blocks go on with the time they had left (`DeltaAppliers.ResumeTimer`). The builders always held the countdown,
  but a grid with a running timer was built again at every shadow state. A trigger due in the next frame, which a timer
  that triggers itself always has, isn't a difference to the shadow stream, so the start in place takes it from the
  final state. Timers stand still while no node runs the unit.
- `flip.scriptMemory` = false and `flip.autopilotState` = false turn the two off and `flip.brakeRestarted` = false the
  brake, without a restart.
- Tests: `Test/ScriptMemory` (the codec, no game), `Test/flight_handover_scenario.py` (ships that fly themselves, against
  equal ships that change no node), `Test/script_memory_scenario.py` (memory and storage across a handover, an idle
  unload with the owner far away or offline, and a clean stop of the cluster).

**Messages and requests while stopped.** Between T and the target's start no node runs the unit's scripts, and the
owner's stopped copy only looks like the grid (SE-2963, SE-2964).

- Programmable block messages. The owner holds what arrives for the unit's programmable blocks from T on
  (`IgcDeliveryService.UnitStopped`): the messages their scripts had not read, what blocks on its own node send
  them (`MyMessageListenerPatch`), and the cross-node deliveries. Until the target has started the unit the owner
  still answers for the blocks in the endpoint directory and the antenna graph, so senders keep reaching it. Once it
  knows of the start it sends the held messages to the target in order, then its word that this was all, and for
  30 s it sends on what still arrives. The target keeps the messages sent to the blocks since its start behind that
  word (3 s at most), so a script reads the held ones first. When the flip is given back, the owner delivers them
  to its own blocks once their scripts are made again. A block holds at most 256 messages; past that a
  cross-node delivery is refused and shows in the sender's journal, and a local one is discarded as a full listener
  discards it. So is a local message with no tag or with data that can't cross to another node. Discarded messages
  are counted (`heldDiscarded`), and the first of each stop is logged and journaled. The holds are in memory.
  `GET /cluster/igc-status` counts them (`holds`, `held`). The FlipMail model
  checks the order (`Models/GhostFlip`, README "FlipMail"). For about a second after the start, until the endpoint
  directory names the new owner, a send to the blocks can be refused. The sending script sees that, as it does for
  an address that is out of reach.
- Client requests. A request a client sends to an entity of the stopped unit is dropped
  (`MyReplicationServerPatch`): a terminal change, a block placement, a use. It would change a copy that the final
  state no longer reads. A remote control take is answered with "access denied" (`MyRemoteControlPatch`), so the
  client's view stays right. The window ends when the owner drops the final state or resumes the unit.
  The take of a turret, searchlight or turret controller gets the same answer (`MyTurretControllerPatch`).
  `GET /cluster/unit-flips` counts the refusals (`stoppedRequests`). The log has one line per unit and second, with
  the number of refusals since the last one and the latest request. The guard reads a counter when no unit is
  stopped and looks the grid up in a map when one is, since it runs on every client request of the server.

  Not covered:
  - Other requests the game sends as static events, with no target entity: a grid's share mode or ownership change
    (`MyCubeGrid.OnChangeShareRequest`, `OnChangeOwnersRequestConfirmation`), a paste, an inventory transfer. The
    guard sees no entity for them. The player body work refuses transfers into a ghost.
  - A broadcast from another node that still reaches the old owner after it released the unit. A unicast is sent on
    for 30 s; a broadcast is delivered to the listeners the node has, and the unit's are gone. The endpoint directory
    names the new owner's listeners about a second after the start.
  - A stopped unit dropped before its owner heard "started" (the answer to the end marker was lost for
    `flip.queryMs`, and the Registry's decision came first). The held messages go to the node the endpoint directory
    names, without the word that this was all. By then the target's 3 s wait is over, so messages sent to the blocks
    since the start are read before the held ones. The Registry's decision names the new owner, but the node keeps
    only its own role, and the wait would be over anyway.

### Keeping the entity

A client sees every grid entity its node replaces as a removal and a new grid, which it downloads again. Before SE-2916
a round trip of a unit replaced the grid's entity three times on a node: the ghost became a shadow, the shadow became
the simulated grid, and the simulated grid closed at T for a new ghost. A burst of flips near a player replaced about
120 grids in 13 s. With `ghost.keepEntity` on (the default) a unit's grid keeps one entity on each node
(`Shared/Cluster/GhostGrids.Keep.cs`):

- **Sim to ghost.** At T the owner's grids become ghosts of the target in place: their bodies leave the Havok world,
  the grids and blocks leave the update lists, the scripts stop (their memory went with the final state), and
  nothing is destructible or editable any more. Each ghost moves on from the pose and velocities it had at T until the
  new owner's feed takes over.
- **Safe zone blocks** (SE-3261). The zone of a block is an entity of its own, and only the node that simulates the block
  has it. So the stop closes the zone and keeps the grid (`BlockSafeZones.Leaves`). Up to 0.4.47 it closed the whole
  grid, also that of a ship, which can't have a zone. That put everybody aboard out of their seats on the old node, and
  the new node then took the body away from the client, whose camera stayed behind in the free view.
- **Ghost to shadow.** The first state is applied to the ghost as a delta (see "Apply" above).
- **Shadow to sim.** The shadow's entity goes back into the Havok world at the final state's pose and velocities and
  into the update lists. Its scripts are compiled again and get their memory back, as in a build, and resting
  grids are kept asleep as for a build (`unit.keepAsleep`).
- **Detail.** A ghost of a unit keeps the source's ids when a detail switch builds it again. The switch between the
  shell and the full grid happens only beyond the range the game replicates to a client (SE-3033, see "How it works"),
  so no client has the grid when its entity is replaced.

The grid is still built again where its entity can't be kept:

- a change no applier covers, at the upgrade to a shadow or in a later state, and a ghost whose blocks a hit changed:
  once, at the end marker (SE-3168);
- a ghost that is a shell, before it becomes a shadow;
- at a start: a grid with a piston, a locked landing gear, a connected connector or a safe zone block, and one with a
  mod's logic that can't start anew (see "Grid by grid" below). `GET /cluster/ghosts` counts these under
  `kept.rebuiltStarts`, by cause;
- the switch between a shell and the full grid, which happens where no client of the node has the grid;
- a resume from the auto-save or from a stopped copy (frozen units, a reassigned unit).

**Grid by grid** (SE-3168, `flip.keepParts`, `Shared/Cluster/GhostGrids.InPlace.cs`). A start used to keep the entities
only of a unit that was one grid without a pilot and without a mod's logic. Trade Lanes puts its logic on every grid, so on
the live world nearly every ship was built again at the end marker, one of 23,700 blocks in a frame of 2 to 4 s. Now the
target decides for each grid, and one that can't be kept is built again alone:

- **Subgrids.** Rotors, hinges and wheels attach once all grids of the unit are in the world. A piston, whose grid is built
  again, does it in its first update, when the game has loaded its moving parts. A block that throws there is logged and
  left to the game's next try.
- **Connectors.** When a docked grid is built again, its shadow's connectors let go of the kept grids first (`Undock`,
  SE-3343). On a node that had the unit before, both halves are still docked, but their constraint left the world with
  the bodies and the game can't detach it. The kept connectors then take the unit's state as new ones do and connect in
  their next update (`DockAgain`). A step of `Undock` that throws is logged, the others are still done, and the start
  goes on. The game doesn't clear the links of `MyFixedGrids` when a grid closes, so `GroupLinks` does it when the grid
  leaves the scene, where the game empties the other groups. Left there, the closed grid's link shares its id with the new grid's, and the sweep of closed grids
  (`GroupPoolScrubber`) broke half of the new one: a NullReferenceException at a later start (SE-3407).
- **Docked grids that are both kept.** The link between two docked connectors is a Havok constraint that only the grid
  of the connector that made it knows. The bodies come back one grid at a time, and a constraint can't go in before both
  of its grids are there. When the grid that knows the link came first, nobody added it later: the two stayed docked by
  their state, one unit with nothing that held it together (SE-3458). Once all bodies are back, `HoldKept` makes each
  link anew for the place the grids have then. Saves made before this fix can have docked grids far apart, and the game
  docks such a pair again at the distance it finds. `FarDocks` undocks connectors that are more than 50 m apart whenever
  the game is about to connect a loaded pair, so that they become two units. The 50 m are for grids that come into the
  world some frames apart while they fly. The unit pass checks all locks too (`CheckLocks`): connectors and gears that
  lost their link get it again, connectors only within 5 m, since a new link holds the two at the distance they have.
  Otherwise they let go, and so does a lock whose other grid is over 50 m away. Only grids that are simulated on the
  node are looked at: no ghost, and no unit that is stopped, parked or starting. A pass over 1,200 grids with 450 locks
  took about 0.5 ms, once a second. Until then no new link is made for such a pair (`MyShipConnectorPatch`): a grid that
  is converted to a station or otherwise gets a new body would weld the two at their distance. A lost link also stays on
  the list of its grid and came back when that grid's body entered a physics world again, as in a jump. It was made for
  two grids that touch, so it threw them at over 1,000 m/s in a test at 300 m.
- **Pilots.** The bodies come from the unit's state and sit down in the seats that are there.
- **Mods' logic.** The logic of a block or grid ends and starts anew from the unit's state, as a build does it, since its
  memory is that of a copy that did nothing. All of the unit's logic ends before any starts: a mod can keep a table of
  its grids that the end clears. The handlers it left on the entity are taken off. A grid is built again when its logic
  has synchronized fields (`MySync`, which exist only from a block's creation) or is mixed with logic of the game, and
  when the logic throws where it ends or starts.
- **Mods' tables.** A session component that keeps grids or blocks by entity goes on with the entity it knows. What it
  read from the mod storage of the shadow has to be the unit's: when a stored value other than custom data changes, the
  shadow is outdated, and the grid is built again. A plugin that reads its value from the entity each time has no such
  table. The keys of those are in `flip.liveStorageKeys`, and the shadow takes their values in place (SE-3074).
  ToolCore keeps the state of each tool block (active, mode, targets) in memory, and it changes whenever a tool is
  switched. The shadow takes that value in place too, and at the start each tool reads it again (`RereadTools`, SE-3335).
  The last use of a bot ship (`cleanup.botShips`) follows in place as well: the cluster plugin keeps it by grid and takes
  the new one from the state (SE-3358).

**What a base changes all the time** (SE-3358). A live base moved twice, and most of its grids that were built again
have causes that follow in place now (`DeltaAppliers`): the radius of an antenna or a beacon, a searchlight that turns, a tank that
stockpiles, a sensor that detects something, and a block with a maintenance panel. The sensor's toolbar isn't used when
the value arrives, since the node that simulated the grid has done that. A change to one component of a block, such as
its custom data, no longer needs an applier for the others.

A grid that is built again is logged with every cause, the outdated shadow's and the grid's own. One gap is left: an
applier that doesn't take a value for the block's class shows up only when no other cause has outdated the shadow.

The log line of the start counts the grids kept and built again, the logic started anew and the time it took.

**Starting over several frames** (SE-2848, `unit.startOverFrames`, `Shared/Cluster/GhostGrids.HeldStart.cs`). A base of
31,000 blocks in 77 grids stopped its node for 9 s when it loaded and for 7 s at each move: its grids entered the world in
one frame, and at a move those that can't be kept were made in it too. Now each grid is made in slices of `ghost.buildMs`
and enters the world in a frame of its own, held: it is a ghost of the unit, so it has no bodies in the physics world and
isn't updated, and neither is a mod's logic on it (`HeldLogicPatches`). When all are there, one frame starts the whole
unit in place as above, so no grid runs while one that it is docked or attached to is missing. A held grid has the unit's
final state and never ran, so nothing on it starts anew.

- A load holds all grids of a unit of 2,000 blocks or more.
- At a move the shadow phase has built anew what would not be kept (`RenewCause`). That includes a ghost
  that got damage, repairs or new blocks, because nobody knows what it shows. What changed after that, or is not
  ready after `flip.readyWaitSeconds`, is built after the end marker: over several frames from 500 blocks on, else at
  once. The unit stands still meanwhile, 0.5 s for 13,000 blocks on the test host, and counts as resuming, as a unit
  does that loads: no place and no bodies are reported. The node lets the bodies and clients that follow the unit wait
  until it runs and its seats have their pilots, which they take in their first update after the start
  (`StartsUnderWay`, SE-3416). After 10 s they no longer wait for a seat, and a log line names it. A standing player's
  body waits for 20 s at most, and the Gateway for 30 s for the answer (`ArrivalTimeout`, SE-3431), where its other calls
  to a node end after 10 s. From then on it waits only while the node is active and heard from within the lease. A ghost
  of one of the unit's grids that is still being built when the start begins is not built to its end (`AbandonGhosts`):
  the start used to wait for it, which takes seconds for a large base. The log line `stood still for` has the time, and
  the lines `is built again from its shadow` have the causes. The start counts these grids as built again.
- A client that watches a ghost keeps its copy when the ghost is built anew. A tank's level and an assembler's queue
  reach it only as changes, so it is told both when such a grid starts (`KeptView.TellUnsynced`).
- A grid that can't be held is built in the frame of the start. If the unit is taken from the node meanwhile, its held
  grids go. An exception once the unit runs is logged and closes nothing. A node that dies meanwhile has started
  nothing: the unit goes on from its save, as after any crash.
- The owner's report of a hit on a held grid is refused, as the unit isn't simulated yet, so nothing damages the base until
  it runs. A save in between has the state it started from.
- When a unit comes back to the node it left, someone may still sit in its old ghost. That ghost stays until the frame of
  the start, and the body then sits down in the new seat (`SeatAgain`).
- An empty node ticks 4 times a second, which would stretch a large build over minutes. A build keeps the node awake.
- A connector docks in the first update after the start, and with each the game works out the power of the whole base. It
  is worked out once per power grid instead, at the end of the second frame (`PowerOnce`).

`Test/base_build_scenario.py` measures such a base, and with `--breaks` kills the node and cuts the link in the middle.

`GET /cluster/ghosts` counts what was kept under `kept`: stops, upgrades and starts in place.
The flip rig's `keep-entity` case counts the grid adds and removes on both nodes over four flips (`/entity-churn` of the
test plugin).

### Keeping the client's view

Keeping the entity helps a client that stays on its node. A player who changes nodes with a flip, a hop or a region move
used to lose every grid: the source ended its view and the target streamed it all again, so ships and stations vanished
for a moment and a playing Jukebox went silent. With `flip.keepView` on, the client keeps its copies and the target takes
them over (SE-3007, `KeptView`, `StableNetworkIds`, `GridBlocks`). The same happens on a node that has to build a grid's
entity again while clients see it. No client plugin is needed.

**One id for all copies.** A client knows an object by its network id alone. Grids, blocks, inventories, bodies,
asteroids, safe zones, floating objects and bags get an id calculated from their type, their entity id and the part of
the entity, so a ghost, a shadow and the simulated grid have the same id on every node and nothing is exchanged for it.
The ids start at 2^28, above the blocks the Registry gives out. An id that is taken already is replaced by one of the
Registry's, and that object is streamed again. The new ids take five bytes on the wire.
Grids, bodies and safe zones, with their state groups, have the ids from 3 * 2^30 up to themselves (SE-3199). The client
loses all of such an object when its id is taken, at every change of the node, and a node has hundreds of thousands of
ids for blocks. Only another grid, body or safe zone can take one: about 0.002 clashing pairs for 500 grids on a node
and 0.07 for 3,000. The node logs a clash with both objects (`kept_view_taken`) and counts it (`takenRoots` in
`GET /cluster/keep-view`; `takenIds` counts every taken id). Builds that calculate different ids must not run in one
cluster ([Compatibility.md](Compatibility.md)).
A grid that is built again while a client still loads it has the id of the copy before it, so the client's message that
it has the first copy can reach the node when the second is on its way. The node ignores such a message until the second
copy's stream is out (`readyIgnored` in `GET /cluster/keep-view`, log `kept_view_ready_ignored`).

**The switch.**

1. The Gateway asks the target whether it keeps views (`GET /cluster/keep-view`) and tells the source in its release.
   A target that doesn't answer within a second, because it stands still, does what it said before: the Gateway asks each
   node when it has registered, spares too, until it answers. Without any answer the source clears the client's view, and
   the Gateway logs a warning.
2. The source lists every grid, living body, safe zone, floating object and bag the client has whole, with a hash per
   block, and removes them from the client's view without a destroy. The rest, antenna markers for example, gets one.
   The source answers only once these are sent, with `flip.keepView` off too: the Gateway detaches the client right
   after, and what the client missed would stay on its screen. They reach the Gateway ahead of the source's detach
   answer, and the Gateway attaches the target only after that. "New object" messages still queued on the node are
   dropped at the detach (`NodeLinkQueue`) for the parts of what the client has just been told to remove, with the
   events for them. One for a whole grid stays: the client needs it when it splits that piece off a grid it keeps, or
   the blocks in the piece stay dead for it (SE-3129). What waits on the node for the Gateway's credit, more than 4 MiB
   ahead of the client, goes out at the detach as well (SE-3131). While the client stays, the node refuses only states
   once 4 MiB wait; a client for which 32 MiB wait has to reconnect.
3. The target takes over what it has, as simulated grid or ghost. A block that was changed, built or removed in between
   goes to the client as the game's own event, up to 500 a grid, not counting blocks that are only gone. So do the texts
   below, whatever their number. The state groups are sent whole.
4. What the target doesn't have yet waits `flip.keepViewSeconds`, then the client is told to destroy it. A grid in a list of
   nearby grids that the Registry has sent since then waits for as long again, up to 2 minutes without the time in which
   its node is silent, as the target fetches a few grids at a time (SE-3141, `waitedForFetch`). The time in which the
   target itself stands still doesn't count.

**Texts** (`BlockTexts`, SE-3107). The game sends a whole text when a player edits it, so a player who edits an old one
overwrites the newer. After a change of node the client therefore gets every such text that differs: the grid's name,
and of a block the name, custom data, LCD text and title, the text of each screen, the program, the HUD text of a beacon
or antenna, the spawn name and the button names. A block group counts as a text of its grid. All texts of a block share
one hash, and if it differs all of them are sent, 100,000 characters an update for all clients together. A script that
writes to many LCDs so doesn't make the grid stream again. The node logs `kept_view_texts client= corrected= waiting=`
15 s after each arrival, or when the client leaves before: the blocks and grids whose texts were sent. Most are LCDs
that scripts write to. Four cases need more:

- An event of a block reaches only a client that has the block's own replicable, which may come later than the grid. Its
  texts wait for that (`textsLate` in `GET /cluster/keep-view`). A client that leaves earlier takes the hash along, or
  0, which matches nothing.
- A ghost's texts can be older than the client's and are not sent. They are compared once the owner's state is there.
- A client that watches a ghost while it is updated in place gets its new texts too (`DeltaAppliers`).
- An edit that reaches the old node while the unit is stopped for the change is refused. The player's screen shows it as
  saved, so the node sends that player the texts that count, and the edit has to be made again.

**Settings without a synced property** (SE-3369). The game also tells the clients of some settings by an event only, so
a client that keeps its copy shows the old ones. They are compared and sent with the texts: a tank's stockpile setting,
an assembler's disassembly and repeat modes, a sorter's filter, a projector's offset, rotation and scale, the images of
an LCD, a warhead's countdown, and the blocks chosen in an event controller or a custom turret controller. A tank's
level and an assembler's queue change all the time and go to every client that takes over its copy
(`DeltaAppliers.TellUnsynced`).

Not covered: toolbars, waypoints of remote control and AI blocks, a projector's blueprint, an LCD's script drawings, a
laser antenna's target, a timer's running countdown, a parachute that opens, a jukebox's list of songs, the queue of an
assembler's other mode, store offers, and a group or button name that was removed.

**Integrity** (`LateIntegrity`, SE-3106). The game sends a hit as the damage and a repair as the integrity after it. A
client that still loads the grid loses the hit. A client that gets a hit and a later repair in one frame, which happens
when messages were held back during the change, takes the damage off after the repair, so the hit counts twice. A client
also ignores a hit right after a ghost became the real grid: a ghost is indestructible, and the synced setting that ends
this arrives after the hit (SE-3250). The block then shows another integrity than its node has, and no comparison finds
it. So the node sends that one client the block's integrity again when it changed between 5 s before and 5 s after the
client got the grid, or the node started or stopped simulating it: once it has been left alone for 3 s, and every 10 s
while it isn't. At most 50 blocks go to a client every 10 updates. The source changes the hash of such blocks in the
handover state, up to 300 a grid, so the target takes them for changed and sends its own. Loading a grid without a
change of node is covered as well. `integrityAgain` in `GET /cluster/keep-view` counts the blocks. The block's paint and
owner go along, and a new coat of paint counts as a change too. Otherwise a client that got a new block from the node it
leaves kept it unpainted: it ignores the painted one of its new node, because it has a block there. Not covered: a
client that falls behind at any other time, and the bending of armor.

A client frees the entity ids of a removed grid's blocks at the end of the frame, and refuses the same blocks in another
grid before that, for good (SE-3114). After a split its copy of the whole station would so keep blocks out of the parts.
If a grid lost up to 500 blocks, they go at once, and the client gets the grids that bring blocks with ids only 2.5 s
later: by then the Gateway has passed on what it held back during the change, and the two can't meet in one frame.

If it lost more, the client's copy stays on the screen until the parts are there (SE-3117). A part keeps the places and the entity ids of its blocks, so the target finds them in the list of the
blocks that came with the client. Right before the part's data goes out, it takes the part's blocks off the client's
station, 5,000 with each message (`kept_view_patch` in the log, `movedBlocks` in `GET /cluster/keep-view`). Without
that the client refuses the whole part but reports it as loaded, and the player never sees it, not even after the next
change of node. The station itself stays on the screen. Blocks that are gone and in no part follow 5 s after the last part. A client that still has such a block refuses a new one in its place, so what was built meanwhile is sent once more then. The
client changes the node again before that? Then the list that goes along still has the blocks it shows.

A target that only has a ghost of the station can't tell whose copy is the older one, and compares later. A part proves
that the ghost is the newer one, so 5 s after the last part the client gets the other differences too.

The part needs no pause after the removal, even if the client handles both in one frame. They come in this order, on one
ordered channel. The client builds a streamed grid on a thread of its own with a list of ids of its own, and compares
them with the ids in use only when it adds the grid (`MyEntityCreationThread.ConsumeResult`), after it has freed those of
everything it removed. Only blocks that are built into a grid the client already has are refused at once. A client can't
tell the node about a part it refused: it reports the part and its blocks as loaded either way, so nothing could be sent
again on demand.

The game sends what hangs under a grid, such as its terminal blocks, while it is still preparing the grid's data. For a
part these wait until the data is out. The client looks up such a block by its entity id, so before the removal it would
take the old station's block for it, and no later change of the part's own block would show.

While the target has nothing of the station yet, the part waits (`waitedForOldGrid`): the client still shows it in the
unsplit station. After three times `flip.keepViewSeconds`, or at once if the player sits in the part, the target has the
client drop the station and sends the part (`kept_view_drop ... reason=its piece waited too long`). Not covered: a
station whose list had no room in the handover state.

A grid that stays loses the parts the client hasn't confirmed yet, one message each, and right after a large area has
appeared these can be thousands. The Gateway holds 65,536 messages for a client during a change and reconnects it above
that. So the grids with the fewest such parts stay first, until 1,000 removals are used up over all grids. The others go
with one message each and are streamed again (`releaseUnconfirmed` in `GET /cluster/keep-view`, SE-3111).

A grid that was sent whole, but isn't confirmed or has too many unconfirmed parts for that, stays on the client's screen
all the same (SE-3139, `releasedUnconfirmed`). The target takes it and its parts over as the client confirms them
(SE-3200): the ids are the same on both nodes, and the client's message about a grid it was still loading at the change
goes to the target. A message about a part confirms its grid as well. Until then the grid stands on the screen as it is.
The one the player sits in waits in the same way.

Messages the client sent around the change may have missed the node it left. gateway-rs numbers these messages for each
client, over all nodes, and gives the target the latest 16,384 just before the attach
([RelayIpc.md](Gateway/RelayIpc.md), "Node links"). The state says which number the source had handled last, so the target
applies only later ones. An object the source took away before the client had confirmed it is in doubt if it comes again:
the next message about it may be about the first copy. That ends once the client confirms something it was sent after the
removal. The ids in doubt go along in the state, and such a grid is destroyed and sent again as described below. The node
logs what it got in `kept_view_ready`: `open` objects that weren't confirmed, `confirmed` by the list, `messages` after the
source's number, `listBytes`, `known=False` when the list isn't the one the source counted, and `missed` messages the list
no longer had.

The client doesn't say that it failed to load something. Once it has confirmed nothing for 10 s, not counting the time in
which it sends nothing at all, the target gives up (`kept_view_not_confirmed`, `neverLoaded` in the counters). It then has
the client destroy the grid and sends it again, one grid at a time, the nearest first: the next one goes when the data of
the last is out, or after 10 s. The same happens when gateway-rs didn't run (`--relay internal`) and a message was lost in
the change.

Each change writes one line on each node. `kept_view_leave` on the one being left: `grids` the client had there, `kept`,
`unconfirmed` (see above), `waiting` (kept from the change before, this node doesn't have them yet) and `lost`, with
`reasons`: `notSentYet` wasn't on the screen, `sent` was and goes. `others` are the other objects that get a destroy, by type.
`kept_view_done` on the next node, once each grid that came along has its copy there or is gone: `atOnce`, `late`, `lost`
with `reasons` (`unconfirmed`, `expired`, `grid_gone` and so on), `longestWaitMs` until a grid was taken over, during which
the client's copy gets no updates, and `longestOffMs` from a destroy until the grid was sent again.

The state the source hands over has 10 bytes for each block and about 50 for each object, and is compressed. Its limit
is 4 MB before that: when it gets fuller, the largest grids go without their blocks (one changed block then means a new
stream of that grid), and with more than 60,000 objects or 3 MB of them the rest is streamed again. The blocks are hashed
on the game thread, about 2 ms per 10,000, once for all clients that leave in the same update; the state is written and
read off it. The texts add 10 bytes for each terminal block, in a zstd frame of their own behind the state. A node from
before SE-3107 passes over it, and one that gets none doesn't compare them. If they don't fit, the frame is empty and a
grid with any changed text is streamed again. The node logs the times and the size
(`client-view detach ... ms=`, `takes a state of ... bytes`), and `GET /cluster/keep-view` has the time spent hashing.

Between regions the state's way adds to the player's pause: with a station of 100,000 blocks (19,642 objects, 527 KB
packed) in view and a round trip of 138 ms the pilot waited 1.5 to 2.1 s instead of 0.3 to 0.4 s.

A ghost shows the grid as it was when the ghost was built, plus damage, new owners and new, welded or painted blocks.
If the client comes from the grid's owner it knows better, so it gets only the changes of the last 30 s from the ghost
and is compared again once the owner's state is there. What the ghost shows it meanwhile is noted in the list of its
blocks (`GridBlocks.Show`): otherwise a block that was taken off and built again would count as one it has, and stay
missing on its screen. A client that has seen the ghost all along gets everything a newer ghost has.

Seated pilots go to the client as standing bodies, and the seat's event puts them in: the game itself expects a pilot to
come with the stream of its grid. The event waits up to 15 s until the client has confirmed the seat as well: the game
drops an event of a block that it hasn't given to the client, and the player would stand there for good. A player's own standing body stays if its floor stays. Another player's body often
becomes another entity (a body on one node, a puppet on the other); the client keeps the old one for up to 3 s until it
has the new one.

A client's packets name the entity it sees the world from. If the target doesn't accept it as the player's, for example
the cockpit of a grid that was built a moment ago, the game has no position for the client and destroys everything on it
that has a range. The client counts as being where its body is then (`KeepPosition`, SE-3092), logged once per arrival as
`kept_view_position`.

A node tells all clients about the end of an object, also those that don't have it from this node. With equal ids this
would remove a kept copy, so a client that is on its way or holds the object is left out.

A dead player's session keeps nothing. The respawn screen asks for the grid of a selected room only if the client
doesn't have it, and a kept one that the target doesn't have goes after `flip.keepViewSeconds`: the Respawn button would
stay disabled (SE-3098).

The screen asks once per selection at most, and says which grid was selected in an event of its own. So the node
remembers the room each dead player selected last, from either of them (SE-3104). Once a second it answers the request
again until the client has the room, and again when the client loses it. A pressed Respawn counts as a selection too:
the event comes half a second after the click. With every move of the session the selection goes along. One made while
the old node lets the client go follows (`character-late-room`), and so does a respawn pressed in that time. The Gateway
notes the last request it relayed as well and uses it when the old node dies before that answer. It doesn't note the
event: when the client still has the grid it selects, and the old node dies in that moment, the button stays off until
the player selects another room, or the client connects again (43 s in a test).

The client asks for the respawn screen at the death, and again when its player arrives on a node. After a change of node
both can come within a second or two, and the second screen's own selection took the room of the first away. The second
request for the same death within 3 s is dropped (`MySpaceRespawnComponentRepeatPatch`).

The repetition ends when the player selects another room, logs off, has been alive for 10 s or has had the room for 60 s,
and 5 minutes after the selection at the latest. A room that is gone or that the player may not use isn't asked for
again, and a grid that isn't on the node is called up for `offline.callUpSeconds` only. A client that waits longer than
5 s is logged, and once more when it has the room:

```
[ClusterPlugin] respawn-room client=… grid=… room=… still waits after 5.0 s
[ClusterPlugin] respawn-room client=… grid=… room=… has it after 7.0 s
```

**A pilot who comes back early** (SE-3143). A ship leaves with its pilot and the target isn't ready for the client. If the
seat is simulated on the first node again meanwhile, in the same unit or, after the ship broke apart, in another one, the
pilot is that node's own again. Its entry as a body that left goes in that frame (`stays: its seat is simulated here
again`). The Gateway's `character-drop` for the first departure can come seconds later. It names only the client, and by
then the pilot may have left the seat or lost the cockpit. A body that is lost shows in the Gateway's log: `no node
reported it for 10 s; the body went with it`.

That client's view was taken when the ship left, and names the old ship as what the client controls. The node takes the
grid of the pilot's seat instead, or the body when it is on its feet (`is no longer in the ship`). It does so only for a
body that sat in the ship the view names. The node the client comes from says so in the state (`Seated`), because its own
copy can't: when the cockpit breaks off right after the ship's start on the next node, the first node's ghost loses it
before the view is taken, and the body stands in that view or is missing. A passenger whose seat stayed with the ship
keeps the view. The client's copy of the old ship goes first, as the client refuses the same blocks
in another grid until it has removed them. The piece is sent once the client has confirmed something sent after the
removal, and after 2.5 s at the latest.

A player who left the seat during the change is on its feet, but the client missed the message that nobody controls the
seat any more. It would take control of the empty seat as soon as it gets the piece, and the body couldn't move. So the
node repeats that message for the empty seats of every grid it sends a client that came from another node
(`releasedSeats` in `GET /cluster/keep-view`), also after the next change: a node can still have a ghost of the piece.

**Fallbacks** are for one grid each: more than 500 new or changed blocks, another number of state groups, a taken id, a copy
the client had only in part, nothing on the target in time. They stream the grid again as before. `GET
/cluster/keep-view` counts them, and the node logs `kept_view_drop ... reason=`. Not covered: the deformation of blocks.

A unit can move on while a client aboard is still switching. The Gateway remembers the follow its source then asks for
(only the newest) and starts it as soon as the one under way ends, for the node that has the unit by then. A target the
body has left again is not waited for, and the view the client brought goes on to the next node. Until then the source of
each step marks the body as sent, so no control check reconnects the client.

The control check (`ControlReassertService`) leaves a client alone until the Gateway has confirmed its switch or given it
up, for at most 90 s. A target that isn't ready for the client is asked again for up to 20 s; it was 5 s, and
then the client was reconnected. The Gateway's `character_follow` line says when each step was done, in ms from the start
of the follow: `startedMs` (the target runs the unit), `releasedMs` (the source let the client go), `boundMs` (the target
has the body), `switchedMs`; and `view=kept`, or `view=cleared why=` when the target doesn't take over what the client
keeps. A target that stands still counts as it answered before in its epoch. One that has never answered is asked for up
to 20 s, while the source or the start of the unit goes on; silence is no "no" (SE-3168). The target logs `adopt-ready ... readyMs= adoptedMs=` for the last step.

What goes along, the state of the player's view (`viewBytes=` in the `character_follow` line), crosses the link between
two regions once: in the answer to `character-release` or in the body of `adopt-ready` (SE-3241). Between two nodes of one
region that isn't the Gateway's it doesn't cross the link at all (SE-3074, `flip.directView`): the Gateway names the target in
`character-release`, the source sends the view there (`/cluster/view-hold`) and answers once the target has it
(`viewDirect=true` in the `character_follow` line). If that fails within a second, the source answers with the view. The
source keeps a copy for 60 s (`/cluster/character-view`) for the two cases in which the Gateway needs the view after all: the
target has lost it, or the unit went on to a third node. A target that isn't
ready for the client holds the view (`ViewTransfers`), and adopts the client once per change, also when its answer is lost
and the Gateway asks again. The view can be hundreds of kilobytes among large grids, so it goes as bytes in the form CHV3
(`ClientHandoverCodec`) if the target says `smallViews` in its answer to `/cluster/keep-view`, else in Base64 as before.
CHV3 leaves out the network ids that follow from the object's key (`StableNetworkIds.IdOf`), and a hash over all ids tells
the target whether it calculated the same ones. Both nodes log it (`ids= calculated= idHash=`). Such a view may take 30 s. A
node that is gone is still noticed after 10 s: the source has to go on sending, and the target has to answer
`character-bind` while the view is under way, or send its heartbeats.

**Safe zones** (SE-3072). The copy of a block's zone on the other nodes has an entity id of its own, but clients always
get the zone under the owner's id (`BlockZoneReplicas.ZoneId`). A zone has no synced properties, so the source sends a
hash of its settings along and the target sends the current settings to the client if they differ. A zone that is gone
from the target is removed from the client after 5 s. A zone that overlaps another one is still streamed again, because
the game ignores a settings change on such a zone. A client's request to change a zone is refused on a node that has
only the copy.

**Floating objects and bags** (SE-3072), a destroyed container's loot bag among them, exist on one node, so with
`flip.carryLoose` on they go along with the unit. `GhostGrids.TakeLoose` takes them when the unit stops: those inside
the unit's boxes, and those within `unit.looseMeters` whose nearest unit on this node it is, unless a player who stays
is nearer than every player who goes. They close on the source, travel in the end marker with their speed, and the
target builds them with the unit. The stop's save has them too, so they come back wherever the unit resumes. The target
says in its answer to the announcement that it builds them; without that they stay on the source, as they did before. A
client drops one that isn't on its new node after 3 s: it was picked up or merged, or it stayed with another unit. The
world's `MaxFloatingObjects` counts on each node by itself, so a node that gets more than that deletes the excess, as the
game does. An object that appears on the source between the stop and the client's switch stays there. No node shows the floating
objects and bags of another one, so a player who stays on the source loses sight of those that went along.

Other kinds are streamed as before. Meteors and missiles last seconds. Far broadcasters and waypoints have nothing to
see. A forageable plant belongs to the planet's surface, and the client puts it back there by itself when a node removes
it from its view. A dead body is left out on purpose, since it turns into a bag soon.

Rig: `Test/keep_objects_scenario.py` for zones, floating objects and bags, and `Test/keep_view_scenario.py` for the
rest, with a probe plugin on the clients that records every grid entering or leaving the scene. Self-test: `keep-view`.

## Hits on ghosts

A ghost has no body in the Havok world, so weapons would fly through it. SE-2853 (`Shared/Cluster/GhostGrids.Hits.cs`,
`Shared/Patches/GhostHitPatches.cs`) makes them hit it, and the node that simulates the grid applies the damage.

1. The projectile ray test of the shooter's node also walks the cells of every ghost whose box the segment crosses
   (`MyCubeGrid.RayCastBlocks`). The nearest ghost block wins when it is nearer than what the physics ray found.
2. The hit is not applied to the ghost. A projectile hit interceptor takes its damage, after the vanilla safe zone
   check: a shot the zone stopped has no damage and sends nothing. The shot's line, the hit point, the pose the node
   displayed and the wall time of that pose (the ghost entity moves every `ghost.poseFrames` frames, so it shows the
   grid as it was at its last move), the damage, the ammunition and the attacker's identity go to the simulating node
   (`POST /cluster/ghost-hit`). Decals and particles stay on the shooter's node.
3. The simulating node rewinds the grid to the wall time from its pose history (`ghost.hitHistoryMs` of the poses it
   measures for its ghosts' viewers, interpolated, and between the newest of them and the grid now). If the displayed pose was within `ghost.hitToleranceCm` of the true
   past pose at the hit point, the shot counts as the shooter saw it; otherwise the true past pose decides. The line is
   then cast on the grid as it is now; a miss is rejected. A hit is applied as a bullet hit on the block, with the
   grid's damage modifiers and the attacker's reputation loss. The target's node does no safe zone check of its own
   (SE-2837 accepts the window of one link delay).
4. The answer, sent a frame later, lists every block within two cells of the hit whose integrity changed or that is
   gone: a destroyed block deforms and damages its neighbors after the simulation step. The shooter's node copies the
   integrities to its ghost and razes the gone blocks (a destroyed block would deform the ghost's neighbors a second
   time), and the game replicates that to its clients.

Turrets target ghosts: the grid's target scan and the turrets' target checks read a ghost's disabled body as enabled
(`GhostTurretTargetPatch`), and they lead it by the velocity its pose feed gives (`GhostTurretLeadPatch`). The
visibility ray passes through the ghost, so it sees nothing in the way. The scan sorts grids into enemies, neutrals and
friends by their owners. A grid works out its owners in its own update, which a ghost doesn't get, so the receiver's tick
does it for ghosts. A new owner of a block reaches the ghost with the damage (SE-3437). P2-GHOST-HITS tests turrets on a
ghost at rest only.

**What is not covered yet.** Bullet ammunition with an explosion on impact explodes on the shooter's node; the blast
reaches the ghost's node through the explosion relay below, the bullet's own hit through the relay above. The bullet's
armor deformation of the hit block and the hit impulse are not carried over. A ghost still not handed over at contact
range doesn't get a kinematic body yet, so grids pass through each other
([SE-2859](https://tasks.cometworks.se/tasks/SE-2859)).

### Missiles

Rockets, artillery and assault cannon shells, railgun slugs, torpedoes and flares are all the game's `MyMissile`. A
missile hits by Havok contact, not by a ray, and a ghost has no body, so on the shooter's node it would fly through.
A relay like the bullets' would have to repeat what the missile does on impact: the walk through the cells with its
health pool, the ricochet, the blast at the tip of the penetration. So the missile itself crosses to the node that
simulates what it flies at, and the game's own code does the rest there (SE-2860,
`Shared/Cluster/GhostGrids.Missiles.cs`, `Shared/Patches/GhostMissilePatches.cs`). The ships stay on their nodes, and
nothing changes on the shooter's side of the shot: ammunition, reload and recoil are the launcher's.

1. **Course.** A node tests each missile it simulates when the missile enters the scene and every 10 frames after. A
   missile whose seeker target is a ghost goes to that ghost's node. Any other missile goes when its course enters a
   ghost's box within its remaining range and lifetime, and a physics ray from the missile to that point hits nothing
   with a body. The box is the ghost's bounding box grown by `missile.courseMarginMeters` and the blast radius, and
   the course is taken in the ghost's moving frame, so a shot that leads a moving ghost counts. A missile that starts
   inside the box (fired from next to the grid) goes only when the cell walk says it hits a block.
2. **Handover.** The node captures the missile (ammunition and weapon, position, nose, velocity, owner, launcher,
   seeker target, health pool, integrity, where it started and how long it has flown, the identity its damage counts
   for, and the pose it shows the ghost at), closes its own copy without telling its clients, and sends it to the
   ghost's node in that frame's batch (see "The batch" below).
3. **Arrival.** The receiving node checks the message (see below) and places the missile relative to the real grid as
   it was relative to the pose the sender showed, by the rule of the bullets: as the sender saw it while that pose was
   within `ghost.hitToleranceCm` of the true pose then, else by the true past pose. From there the missile is an
   ordinary one of that node: it hits, penetrates, ricochets, explodes and homes by vanilla code, with that node's
   safe zones, and that node's turrets can shoot it down.
4. **The target's clients.** The game never sends clients a missile entity. A client builds its copy from the
   launcher block's shoot event, flies it itself and drops it at the launcher's remove event. A unit's ghost has the
   source's entity ids, so the receiving node raises the shoot event on its ghost of the launcher, and its clients see
   the missile come in. A shell ghost has only the hull's outer blocks: when the launcher is not among them, any other
   missile weapon of that ghost raises the event, since the clients take the missile's place and course from the
   event and not from the block. A node has a ghost of every unit within `unit.wakeMeters` (3000 m) of one of its
   players, and no missile flies further than 2000 m, so the player who is shot at has the shooter's ghost.
5. **The shooter's clients** keep the copy they built at launch. The sending node drops it when the missile's course
   reaches a block of the ghost, so they don't watch it fly through the hull; the explosion comes from the target's
   node a link delay later (see "Explosions"). When the missile ends on the node that simulates it, by a hit, its range,
   its lifetime or a turret, that node tells every node whose clients fly a copy, and each drops it with the game's
   remove event. A missile that missed is dropped the same way at the end of its range; were the notice lost, the
   client drops its copy at the end of the range by itself. The turns of a seeker and a ricochet go to those nodes
   too, each time the nose has turned by a degree, placed relative to the grid the missile homes on.
6. **Refusal.** A missile the other node refused, or whose batch certainly never reached it (nobody listens there, or
   it turned the request away unread), is put back on the sending node two frames later from the captured state, and
   flies on there as it did before SE-2860. It is tested again after half a second, so a missile turned away by the
   rate cap crosses then if it still has a course. A missile whose batch has no answer is not put back, because the
   other node may have it: see "The batch".
7. **More than two nodes.** The same rule runs on every node, so a missile that misses and heads for a third node's
   ghost crosses again, at most 6 times. It goes back to the node it came from only when it would hit a block of a
   ghost there. In empty space it stays where it is until its range or lifetime ends it.

**Speed and delay.** The game caps a missile's speed in the world at the ammunition's (`GetMissileInitialSpeed`,
`GetMissileSpeedNextFrame`): a ship's own speed turns the missile's velocity, it doesn't add to it. The closing speed
is at most the ammunition's plus the target's, 2360 m/s for a large railgun slug at a ship at the world's top speed of
360 m/s. No lead distance is involved: the decision is taken from the course at launch, over the missile's whole
range, so a slug fired at a ghost 200 m away leaves in the frame it is launched in. It arrives a link delay later,
when it would already have hit; the placement rule shifts the whole encounter by that delay, relative to the target
as it moves, and does not make the shot miss. A course that only starts to cross a ghost later (the ghost turned or
sped up) is caught by the test every 10 frames: the last test before the hit is at most a sixth of a second ahead,
where a ship's acceleration moves it by less than the margin.

**Limits against a faulty peer.** The receiving node refuses a missile when the switch is off, the message is
malformed, the ammunition is unknown or not a missile's, an entity with its id exists, the grid it is said to fly at is
not simulated there, the position is out of the ammunition's range of its start or of that grid, the speed is above
the ammunition's, it crossed 6 times, or the sending node has sent more than 1000 in that second. A fleet fight stays
below that cap: no missile weapon fires more than 2.3 a second (the large flare launcher; a large rocket launcher 1.7,
a rocket turret 1.5, an assault cannon turret its two shells and then six seconds of reload), so 400 weapons of one
node firing in the same second send fewer. A missile over the cap is refused
like any other: it is put back and flies on on the sender, and crosses half a second later.

`missile.handover` switches all of it off: with `false` no missile leaves its node and arriving ones are refused.

**Attribution.** Penetration damage names the launcher as the attacker; on the receiving node that is the ghost's
launcher block, whose owner gives the identity for the reputation loss. The blast names the owner's character, which
is not on the receiving node, so the missile carries the identity its damage counts for (its owner, as the game takes
it) and the blast's damage pass uses it (`GhostExplosionAttackerPatch`).

### Explosions

An explosion happens on one node: a warhead, an explosive block, a missile's blast. That node damages what it
simulates; ghosts are indestructible. At the game's own sync point (`MyExplosions.AddExplosion`, where a server sends
the explosion to its clients) the node also sends it to every node that has a ghost here, a grid or a character on
foot, within `explosion.relayMeters` of the center, and to the nodes whose clients fly a copy of the missile that exploded
(`Shared/Cluster/GhostGrids.Weapons.cs`, `Shared/Patches/GhostExplosionPatches.cs`). Each of those adds it as an
explosion of its own: it damages and pushes the grids, characters and floating objects it simulates and sends it to
its clients. A grid, a character and a floating object are each simulated on one node, so nothing is damaged twice.
A real warhead that the copy sets off (a missile's blast does that to an armed one; a warhead's blast removes it)
explodes on its own node and is relayed from there.

The copy is placed relative to a grid: the receiver's own grid inside the blast when there is one, as its ghost was
shown on the sending node (the rule of the bullets and missiles), else the grid that was hit, as the receiver shows
it. So a blast at the hull of a moving ship stays at the hull on every node.

Voxels are cut on the first node only and reach the others by the voxel journal: the copy's server side leaves voxels
alone, and its clients get the same flags as the first node's clients. The copy names the attacker by identity, as
missiles do. `explosion.relay` switches the relay off.

**Shielding.** A blast's damage to a block is what is left after the blocks between it and the center took
theirs. Inside the block's own grid the game walks the cells; between grids it asks Havok, where a ghost has no body.
So a node's own hull shields its own blocks on every node, and the gap is only across nodes: X's blocks behind Y's
ghost, and Y's blocks behind X's ghost. `GhostBlastShieldPatch` closes it: when a ghost's block is the first thing on
the ray, the walk goes on through the ghost's blocks as through the grid it pictures, with the integrities the damage
feed keeps current (see "Damage on a ghost"). `explosion.ghostShield=false` switches that off; then a block behind
another node's hull takes the open blast. In numbers: a large light armor block takes 2,500 off the ray, so a few
layers stop a large warhead (15,000 damage, radius 22.4 m) on one node, and without the shield every block of the
other node behind them and inside the sphere is removed, since a warhead removes each block its rays reach with damage
left. A missile's blast only damages: up to 500 for a rocket (radius 4 m), 3,000 for a torpedo (10 m) and 8,000 for a
heavy torpedo (15 m), less with distance. The case needs ships of two nodes within one blast radius of each other.
Characters are not part of it: the game shields no character from a blast, on one node either.

**A character on foot** (`Shared/Cluster/GhostGrids.BodyBlasts.cs`). A ghost character takes no blast damage. Its node
gets the explosion and applies it to the body once, by the body's own distance from the center. The ghosts on the
exploding node decide who gets it, not the Registry's list of bodies: that list builds the ghosts, reaches
`ghostCharacter.rangeMeters` around the node's players and units, is a second old and is not sent to the nodes. With
`ghostCharacter.enabled=false` a lone character is not reached.

The game takes the player a kill counts for from the explosion's owner entity, the shooter's character, which is not
on the receiving node. So the explosion also says whether its owner was such a character (`Player`), and the shooter's
identity stands in for the rest of the game's rules (`GhostBodyBlastDamagePatch`):

| Rule of the game | On the body's node |
|---|---|
| World friendly fire off, weapon that respects it (hand launcher): no damage to the shooter and allies on foot | the same, by the shooter's identity |
| World friendly fire off: a shooter's own blast does not hurt them | the same |
| The victim's faction has friendly fire off: no damage from a member | the same |
| A kill by a player costs reputation and raises `PlayerKilledByPlayer` | the same |
| A warhead's kill counts for nobody | the same: its owner is a block |

A missile that hits a ghost character is not handed over: it explodes at the ghost, on the shooter's node, and its
blast goes to the body by this relay. On one node the missile's body also strikes the character's: the contact does
damage of its own and throws the body. This relay carries neither. At full damage a direct rocket kills either way.
A missile with a health pool also spends it on the character it hits. When the pool covers the health, as with every stock shell and slug, the missile kills, loses that much of
its pool and flies on without exploding. A ghost never dies on this node, so `GhostBodyMissileHitPatch` lets such a
missile go on when its pool covers the health the ghost shows; the contact damage goes by the hit relay. That health
is as old as the ghost, since the feed carries none, which only matters for ammunition of mods with a pool below 100.
No stock missile may home on a character (`CanSeekCharacters`); one of a mod homes on the ghost and explodes there.
`explosion.relay` switches the blasts off, `GET /cluster/ghost-missiles` counts them under `bodyBlasts`.
`Test/ghost_character_blasts_scenario.py` (P2-GHOST-CHARACTER-BLASTS) compares blasts across nodes with the same
blasts on one node.

**The warhead at the center.** A warhead explodes while it is still in its grid. A ray from another grid ends in the
warhead's block, and from there the game lets the damage fall off from the center of that cell. With nothing at the
center the damage falls off only from the point where the ray left the damaged grid, which is far more: a wall 15 m
from a large warhead lost 39 blocks with the warhead's block there and 72 of 75 without it. A node that receives the
explosion has no body at the center, and its ghost of the warhead's grid may be a shell or missing. So the sender
tells with the explosion what a ray starts with at the center (`Core`: the damage and the distance of that cell's
center, when a warhead of the exploding grid is in the center cell), and on the receiver a ray with nothing on it
starts with that. It is exact for a single warhead and close for warheads next to each other, which explode as one
around their middle. Other exploding blocks (a gas tank, ammunition in a destroyed block) are out of their grid when
their explosion does its damage, so nothing is told for them. `explosion.ghostShield=false` switches this off too.

**The order of the grids.** The same blast can do different damage to a grid in the stock game, on one node as
well. The game computes a block's damage along a chain: it walks from the block towards the center, stacks every
block on the way that has no value yet, stops at the first one that has, and gives the stacked blocks their damage
from the inside out. A block keeps the value of the first chain that reached it, so the result depends on the order
in which the blocks are taken. The game takes the grids in the order its pruning tree returns them
(`MyEntities.GetEntitiesInSphere`) and each grid's blocks in the order of the grid's block dictionary. A chain that
starts far out steps through a grid cell by cell, sideways as well, and passes more armor than a block's own short
walk; every block on it takes 2,500 off. A grid behind a wall that is taken before the wall starts such chains
through it from behind, and the wall loses fewer blocks than when its own blocks are taken first.

Measured with a large warhead 8 m in front of a wall of four layers (wall blocks lost, reference on one node /
across two), next to a replay of the game's algorithm on that setup over 200 orders of each grid's blocks:

| Setup | Replay | Rig |
|-------|--------|-----|
| 15 m, nothing behind the wall | 39.5 on average (34 to 45) | 39 / 39 |
| 7.5 m, nothing behind the wall | 71 (54 to 81) | 74 / 74 |
| 8 m, nothing behind the wall | 74 (55 to 82) | 73 / 73 |
| 8 m, a plate 3 m behind the wall, wall taken first | 74 (57 to 82) | 73 across |
| 8 m, the same plate, plate taken first | 60 (44 to 76) | 44 on one node (by layer 25, 13, 5, 1 against 25, 24, 17, 6) |

So a row of 44 against 73 is the game's own order luck and not a fault of the relay: both numbers are answers the
stock game gives for that blast, and which one a server gives depends on how its tree grew. A ghost takes part as
the real grid would (it is in the explosion's grid pass and in the same tree, the static or the dynamic one, as the
grid it pictures); for the same order a ghost plate and a real one give the same number in the replay. What can
differ between two nodes is the order. The tree returns moving grids before static ones, and of two neighbors in a
tree it tends to return the one that was put in last, so a ghost that a node built after its own grids tends to be
taken before them.

`explosion.nearestGridFirst=true` takes that luck out: `ExplosionGridOrderPatch` then sorts the grids the explosion
found before the game uses them, the nearest box first, of two boxes around the center the one whose middle is
nearer, then by entity id. Every node computes a grid before what stands behind it, whether it simulates that grid
or shows it as a ghost, and a grid behind a wall no longer changes the wall: in the replay the wall then loses the
same blocks with and without the plate. The order inside a grid stays the game's. It is off by default, because it
changes what every blast at more than one grid does compared with the stock game: the nearest grid takes more than
it does on average today.

**A ghost's blocks are inert.** The game damages every warhead in an explosion's sphere as an entity of its own,
whatever its grid. An armed one answers with its own explosion up to half a second later. On a destructible grid the
blast removes that warhead in the same frame, so it never goes off; a ghost is indestructible, so its warhead stayed
and exploded on the node that only shows it, a second blast there (a large warhead 5 m from another node's ship
removed 180 blocks against 112 on one node, from this and from the missing center above). That explosion had the ghost's warhead as its hit entity, for which the game removes
the block and marks its neighbors through the grid's physics 40 ms later without checking the grid: a ghost dropped
in between (its unit had ended) stopped the node with a NullReferenceException in
`MyExplosion.ApplyVolumetricExplosion`. This was so before the relay as well, for any explosion on a node next to
another node's armed warhead: a rocket's blast set off the ghost. Four patches in
`Shared/Patches/GhostExplosionPatches.cs` close it, for every explosion on the node and not only relayed ones:

| Patch | What a ghost's block no longer does |
|-------|-------------------------------------|
| `MyWarhead.Explode` | explode: by a detonation, by a countdown that ran out (a ghost built or kept while its source counts down counts down too) or by a hit |
| `MyWarhead`'s `IMyDestroyableObject.DoDamage` | take damage as an entity: no countdown starts, no damage event is raised, its clients hear nothing |
| `MyCubeGrid.RemoveDestroyedBlock` | get removed as destroyed, which runs the block's `OnDestroy` first: there a tank with gas, a block with ammunition in its inventory and an armed warhead start an explosion. A ghost's blocks leave by the damage feed, which skips that step |
| `MyExplosion.ApplyVolumetricExplosion` | be the hit entity of an explosion. This one also drops the hit entity when the warhead's grid is closed or has no physics, on any grid, so the unchecked access can't be reached |

The real blocks explode on their own node, and those explosions come by the relay. An explosion never changes a
ghost's blocks: its damage pass skips indestructible grids, and the shielding walk only reads them.
`ghost.inertBlocks=false` switches the first three off and the ghost part of the fourth.

Not covered: a shell ghost has only the hull's outer blocks, so it shields with the hull and not with what is inside
the ship; a character or a floating object alone near another node's explosion, with no grid of its node within
`explosion.relayMeters`, is not reached; an explosion in a batch that could not be delivered is lost for that node
(the log has a line).

### Damage on a ghost

A ghost is built from a snapshot and would show the ship as it was then. The node that simulates a grid notes every
block of it that takes damage or leaves the grid while another node ghosts it: by the damage system's after-damage
event and the grid's block-removed event, which covers destroyed blocks, blocks ground off and blocks that moved to
the other grid of a split (`Shared/Cluster/GhostGrids.Damage.cs`). Every 6 frames it reads those cells as they are
then and sends them to the nodes that ghost the grid, in the weapon batch: build integrity and integrity of the
blocks that are left, and the cells that are gone. The receiver sets the integrities on its ghost and removes the
gone blocks, a destroyed one with the game's destruction message, so its clients see the debris and hear it as on one
node. A ghost is never tested for a split, as nothing of it is updated: the cells of a part that broke off come as
removed, and the part comes as a ghost of its own.

A batch that could not be delivered puts its cells back, and they are sent again as they are then. At most 5,000
cells go per grid and flush; the rest follows 0.1 s later. `ghost.damageFeed=false` switches it off.

The counters of the two sides count different things. `damageCellsSent` on the simulating node counts a cell once
per flush, whatever the number of nodes that get the message, and again for every later flush in which the block was
hit. On a node that shows the ghost, `damageCellsReceived` counts the cells of the messages for its ghost,
`damageCellsApplied` the ones that changed it and `damageCellsSame` the ones it already showed that way. The rest
of the received cells have no block in the ghost: a ghost of less than full detail has no blocks inside the hull.
With one node showing the grid and no lost batch, sent equals received.

The feed waits for explosions: a node that just added a relayed explosion shows the damage it is told of only after
that explosion did its own damage (six frames at the game's 40 ms delay). The feed's message can arrive within the
same frames, and the blast's rays have to find the ghost's blocks as the sender's rays found the real ones. A message
waits for the explosions that came before it, about a second at most; the ones that follow don't hold it back. Batches
that arrive in different frames in the wrong order are not covered.

**New and changed blocks** (`Shared/Cluster/GhostGrids.NewBlocks.cs`, SE-3185) take the same way. The owner also notes
the cells where a block is added, welded, ground down, painted or given to another owner. For these the message has the
paint and the owner as well, and for a new block its builder, as a snapshot has it. The receiver builds the block into
its ghost, without a body in the physics world, and its clients get the game's own events. A player who stays on one
node so sees what is built on another node's station a moment later. Before, that took until the ghost was built again,
which could be hours.

- At most 20 new blocks per grid and flush, about 200 a second: building one takes the receiver's game thread 0.6 to
  0.8 ms. A paste of 5,000 blocks shows up over 25 s. Welding costs little: on a station of 5,000 blocks, 430 changed
  blocks a second took 0.7 ms per second on the owner's node and 1.7 ms on the receiver's.
- A block in the way of a new one is older and goes first. A ghost that holds the new block's id is dropped, as for a
  whole ghost. If something simulated here holds it, the block is left out and the ghost is compared with its owner's
  block count and built again.
- A change between a ghost's snapshot and its first feed isn't lost: the owner notes the changes of a grid from its
  snapshot on, and from its start on a node, for 60 s. A node that built a ghost says so with its next subscription
  (`anew=`), and the owner sends the changes of the last 60 s again. A block the ghost has already stays as it is.
- A client that still loads the ghost loses a new block's event. So the client gets the blocks that were built into the
  ghost around that moment once more, as it gets their integrity (see "Integrity"). It ignores one it has.
- A station can fall apart while a client is still being sent the ghost as it was before. If the client gets one of the
  parts first, the game refuses the whole station for the one entity id both have, and the client reports it as loaded:
  the player never sees it. So a message says when blocks went to another grid (`moved`), and a client that is still
  being sent the ghost with them starts over (`loadsAgain` in `GET /cluster/keep-view`), as the game does it after a
  split on the owner's node. A client that has all the data already is left alone: it builds the station before the
  part. So a station that keeps falling apart isn't sent without end.
- A client that comes from the owner with its own copy lacks the blocks that were built between its leaving and the
  ghost's snapshot. The ghost has them already, so 5 s later the client gets what the ghost has where it has nothing. A
  weld or a paint job on a block doesn't count as the client having it.
- A shadow gets its new blocks from its unit's state. If it goes back to a plain ghost, it is compared with the owner's
  block count.

`blocksSent` counts the builders sent, `blocksBuilt` the blocks built into ghosts here and `blocksRefused` those left
out. `feedMs` and `feedMaxMs` are the game thread time of the owner's side, in all and in the longest frame,
`feedShowMs` and `feedShowMaxMs` that of the receiver's, the latter per message.

Not carried: the bending of armor, switches (lights, doors), inventories and texts. A ghost gets those when it is built
again.

**What a hit looks like on the shooter's side.** On one node a client draws three things: its own copy of the missile
with its trail, until the server tells it the missile ended; the hit effect and sound, which are the explosion the
server sends at the missile's end (a railgun slug has one too, with no damage and a radius of 1 m or none); and the
blocks that go, with the destruction effect. Clients' missiles have no body and hit nothing themselves. With the
target on another node the shooter's client gets the same three: the copy flies to the hull and is dropped there,
the explosion comes from the target's node placed on the ghost, and the blocks go through the damage feed. What
differs is the timing: the effect comes one link delay after the copy ends, and the blocks up to 0.1 s after that.
A slug that pierces differs in one more way: the shooter's copy ends at the first block, where on one node it flies on
with the real slug, to the last block it pierced or, with health left, out of the back of the ship to the end of its
range. The target's clients see that, since their copy ends when the real slug does. Bent armor is not shown.

### The batch

What weapons send between nodes travels in one request per node and frame, `POST /cluster/ghost-weapons`: the
missiles handed over, the ends and turns of missiles, the explosions, and the damage for the ghosts. A fleet fight makes hundreds of these a
second, and a request each would tie up a thread each for the link delay. The answer lists the refused missiles.

On the receiver a batch waits for the next frame, and no thread waits with it: the control listener serves the node's
other requests meanwhile. The game thread takes all waiting batches in one frame, those of one node in the order that
node numbered them. A node with 256 batches waiting is turned away with 503. Bullet hits (`ghost-hit`) take the same
way, up to 2048 waiting. A sender has at most 64 batches on their way to a node; while that one stands still, what
comes after collects and leaves as one batch.

A batch is applied once. It has a sequence number, and the receiver keeps its answers for two minutes: a repeated
batch gets the first answer. What becomes of a missile:

| The sender gets | The receiver | The missile |
| --- | --- | --- |
| an answer, at once or after a stall | applied the batch | flies on the receiver |
| an answer that refuses it | will never build it | is put back on the sender |
| no connection, a 503 or a 4xx, twice, and nothing else before | never had the batch | is put back on the sender |
| a timeout (10 s), a broken connection or another 5xx | may have it, or may still take it | the sender posts the batch again until an answer or 20 s |
| none of these within 20 s | may have it | is not put back: it hits once if the receiver took it or still does, else it is lost |

So a missile never hits twice. It is lost only when a node stood still or was cut off for 20 s and did not take the
batch afterwards; the sender logs that and counts it as `unanswered`. The clocks of the two nodes play no part.

A part of a batch that holds a NaN or an infinity can't be written as JSON. It is left out and logged, and the rest of
the batch goes.

Not covered yet: a rocket from a hand launcher has no launcher on the other node, so the target's clients don't see
it come in (they see its explosion); a missile whose course passes no ghost stays invisible to the other nodes'
clients; a player's lock on a ghost for a guided torpedo is not
tested with a client (the launch with a lock is: the "lock" phase of the test).
`Test/ghost_missiles_scenario.py` (P2-GHOST-MISSILES) fires each weapon once at a ghost and once on one node and
compares the damage, detonates a warhead next to a ghost, checks the shielding by a ghost and that the ghost shows
the damage, and fires a torpedo with a lock.

**WeaponCore.** WeaponCore runs its own projectiles and hit tests (its own ray casts against Havok and its own grid
cell walk) and applies damage itself, so none of the vanilla hooks above see its shots. It would need: its target
acquisition to accept ghosts (it filters grids without an enabled body as well), its hit test to include ghost cells,
and its damage application to send hits on ghosts to the simulating node and apply the answer, for both its direct
damage and its area effects. WeaponCore's API offers damage handler callbacks but no hook into its hit test, so this
means patching WeaponCore or a WeaponCore change.

## How it works

Code: `Shared/Cluster/GhostGrids.cs` (service), `GhostPose.cs` (movement record and prediction), `GhostShell.cs`
(outer shell), `Shared/Patches/GhostGridPatches.cs`.

1. **Watch.** The viewer fetches `GET /cluster/ghost-snapshot?grid=&detail=` from the source: the grid's builder
   (with its subgrids), gzip'd. Shell detail keeps only the blocks that touch open space outside the grid.
2. **Install.** The viewer builds the grid with fresh entity ids and no names (a unit's grid keeps the source's,
   SE-2916), nothing destructible or editable and no pilot (neither in the cockpit's `Pilot` nor as a child of its
   hierarchy component, which would build the body with the real body's id: SE-2955), disables the physics of the grid
   and its children before
   `MyEntities.Add`, and marks it `Save = false`. The orchestrator patches keep the grid and its blocks out of every
   update list. The body still exists, so the client sees
   the same pivot (centre of mass) a real grid has.
3. **Subscribe.** Every 3 s the viewer posts the grids it ghosts to each source (`POST /cluster/ghost-subscribe`). A
   subscription lapses after `ghost.leaseSeconds`. The answer has the block counts of the grids whose removed blocks
   are fed by then. The owner also sends again what changed since the snapshot (see "Damage on a ghost"). A full ghost
   that still has more blocks than its grid is fetched again, until it has no more. The
   pause in between grows from 1 s to a minute, or a grid under fire would be fetched without end. When a fetch changes
   nothing, the ghost stays as it is (SE-3116). A ghost with fewer blocks is left alone, unless one of its blocks
   couldn't be built. The players who see the ghost keep it on the screen meanwhile. What is only gone goes from their
   copy 5 s later, or with the part that has it now (SE-3201).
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
   this node comes within the full range (10 % hysteresis in both directions). It goes back to the shell only when no
   player was that near for `ghost.shellAfterSeconds`, and stays full if the shell has more than 70 % of its blocks
   (SE-3161). The switch rebuilds the ghost from a new
   snapshot, and a client that has the grid sees it removed and a new grid that stands still until its second movement
   snapshot (0.5 to 2.4 s in the head-on runs of SE-3033). The full range is therefore the larger of
   `ghost.weaponRangeMeters` and 1.2 times the game's sync distance (3,600 m at the default 3,000 m), measured as the
   game replicates: along the axis where the player is farthest from the grid's box. Discovery reaches
   `unit.wakeMeters` (3,000 m), so every discovered ghost is full from its first build; shells are left for ghosts an
   operator or a bench watches from farther away. With `ghost.keepEntity` off the weapon range alone decides, as before
   SE-3033.

   What the shell saved for the ghosts between weapon range and the wake range (7 of 10 ghosts in view at an even
   density) is spent again: per ghost about 0.7 MB (346 blocks) to 3.3 MB (1,208 blocks) of heap, 2 to 4 µs of frame
   time for a large ship, and three pose moves for one while it moves (note
   [SE-2856](https://tasks.cometworks.se/tasks/SE-2856)). A node with 100 large ghosts in view pays about 230 MB and
   0.15 to 0.26 ms a frame for it.
7. **Priority.** A client shows a grid's movement only from the second snapshot it has of it, and the game sends a
   grid beyond 1,280 m one snapshot every 1 to 128 frames (every 1 to 64 from 320 m), or every 1 to 8 frames while its
   body accelerates at more than 5 m/s². A ghost's body never accelerates, so the fed acceleration counts instead
   (`GhostPriorityPatch`): a ghost that speeds up or brakes is sent as often as the real grid would be. The fed
   acceleration is thrust plus gravity, so it counts from the second record on only if the speed follows it: a rover
   on a planet carries the full gravity all the time. A grid built
   in place of one the clients had (a rebuilt ghost, a unit started from its shadow or its save) and a ghost that
   starts to move get the same priority for `ghost.replaceBoostFrames` frames. Without it the clients' new copy stood
   for one to four seconds beyond 1,280 m. With it the copy stands for its download and a few frames. A rebuilt ghost
   is also built at the pose its feed predicts for that moment, not where the snapshot was taken.

The ghost routes travel the peer channel `N12` (`ClusterNet.ChannelOf`), on the same node control endpoints
cross-node IGC uses.

## Offline units

A unit nobody is near goes offline (SE-2880): no node simulates it, and its state is the auto-save in the Registry.
Placement unloads it (`POST /registry/units/unload?unit=`) and loads it again on demand
(`POST /registry/units/load?unit=&node=`).

1. The unload is repeated to the owner in its heartbeat answers. The owner parks the unit unless it is in a flip: it
   captures the unit's final state and its offline profiles (the Concealment compensation's, scope = the unit id), and
   closes the grids. A body a player controls stays live on the node, alone from then on, and is not in the parked
   state: a copy in there would be older than the live body and could replace it after the unit loads elsewhere. Its
   first save as a body alone goes out with the next heartbeat; a node killed before that, a second or two after the
   park, loses the body.
   A unit with no grid on the owner is not parked (SE-3005): the park is held back while it has none, and an owner
   that took the unload and then finds none simulates on with nothing saved. Its grids were closed by the game, and
   the unit pass ends it, or its resume has not built them yet, and it parks for the next unload. A park of nothing
   saved an empty state over the unit's last save, and the unit stayed offline for good with its ledger still
   charging the owner's block limit. The Registry ends an offline unit whose save holds no entity when it starts, after it has
   read the clean shutdown marker (the marker names every unit, and the warm-start check takes a named unit that
   ended since as matching).
2. It writes that state as the unit's auto-save, with the profiles and the unit's bounding sphere, and then offers
   the unit in its heartbeat report: the unload's number and the saved stamp.
3. The Registry takes the unit offline only from its owner at the row's epoch, with no grant pending and an auto-save
   at least as new as the offer. The row gets a new epoch and no owner, and keeps the sphere for placement's wake
   pass. Any other offer is refused, and the owner thaws the parked state and simulates on; an unload not acted on
   yet is dropped by a grant.
4. The parked owner drops its copy once it hears that no node owns the unit. A lost parked owner's unit is reassigned
   like any other (it never went offline), and resumes from the parked save.
5. A load names a node at a new epoch. The node resumes the unit from the auto-save and credits the offline interval
   with the saved profiles (the offline compensation model, `Shared/Cluster/Offline`). The credit compares a hash of
   the mod files, which a node starts to calculate once it serves. A unit that loads before the hash is ready waits for it,
   60 s at most (SE-3156). The node's log says how many of the unit's groups were credited, and names each skipped one
   with the reason.

A later save of the unit carries no profiles, so the credit applies only to the interval since the park.

The world export (`POST /admin/v1/world-exports`) writes every unit's auto-save from the Registry to a folder beside
its staging folder and passes it to `MagnetarWorld to-vanilla --units` (SE-2941). The unit grids go into the world
first, so they win over a stale copy left in an old save file. That includes units that are online: the export takes
the Registry's newest auto-save, not the owner's live state.

## Units in the cluster services

The cluster services see units (SE-2941):

- Ledgers of offline units. Every 5 s the owner captures, per unit it simulates, the block-limit usage per builder,
  the safe zones that are on, the antenna proxies and the grid spheres (`OfflineUnitService`), and reports them to the
  Registry (`POST /registry/unit-ledgers?node=`) when they change: at once for a new shape, at most once a minute for
  a move. The Registry keeps the ledger of a unit with its row and drops it with the row. The World Authority polls
  `GET /registry/unit-ledgers`, which lists the offline units only, and adds them to
  the PCU and block limits, the safe zone ledger, the antenna graph (origin `unit:ID`) and the jump obstacles. The
  grid's name in such an antenna ends with "(paused)", which players see in their list of remote grids (SE-3262). A laser
  call-up or a remote pull that reaches an offline unit loads it on the caller's node
  (`POST /registry/units/load`).
- Copies and the PCU. A ghost or shadow is added with the vanilla calls, so the node counted its blocks for their
  builders a second time. A node now takes the usage of its copies (ghosts, and unit grids it doesn't simulate) off its
  report and off the remote usage of its verdicts.
- Contract offers. A ghost or shadow of a unit's contract block doesn't adopt the offers in its builder; only the
  simulating node runs them. When a flip keeps the entity, the new owner adopts the offers from the newest state the
  shadow got, and the old owner writes its offers back into the block and lets them go.
- Ship storage refuses to store a ghost or shadow, and its sweep of stored ships leaves copies to the unit's owner.
- Voxel reset and `partitionAt` (the route keeps its name). Units are occupants: an online unit at its owner's newest
  reported place, an offline one at its parked sphere, each at the unit's own size, and a 10 m sphere at each bag the
  unit carries outside it. An online unit's owner reports those bags (`/registry/units/riders`), an offline unit's
  come from its save (`/registry/units/offline/grids`). A logged-off body that stands alone is a 10 m sphere too. So
  `voxelReset.gridMeters` is the distance the reset keeps from a grid (SE-3227). While a unit moves, or its bags
  aren't known (a node of an older build owns it or parked it), its sphere grows by `unit.looseMeters` instead, which
  is how far out the bags that build doesn't report can be; the nodes read the bags of such offline units from their
  saves. A unit with no known place makes the occupancy incomplete, so the reset waits. `partitionAt` answers a
  position within the sync distance of a unit with the unit and its owner node; its `partition` is always null. A node
  removes the loose ore and items near a reset: they ride a unit it simulates or are held there.
- NPC census (SE-2941). The owner's unit ledger also carries the unit's NPC census rows (every top-level grid but the
  players', with its unvisited seconds and drop deadline) and its encounters' removal deadlines.
  `/registry/npc-census` counts them: online while the unit is loaded, offline as they were at the unload. So the
  mod-mes slots answer a count, the bot ship cleanup gets its backup time, and a node that gets a unit by a flip or a
  load seeds its unvisited count and drop deadline from the census. Unvisited seconds and positions go with the motion
  reports, once a minute. The conversion gives each unit the rows and encounters its grids had in the format 1
  world's offline partition rows, so the census counts the same before the first unit loads. A unit with no known
  rows (its grids were in no offline row, or an older build parked it) is listed at
  `/registry/unit-ledgers/npc/missing`, and every node reads one such unit from its save every
  `npc.censusBackfillSeconds` (5): the big owners counted from the blocks, unvisited seconds 0, encounter deadlines
  unknown. The owner's report always wins over that read.
- Encounters of Modular Encounters Systems (SE-2130, `MesUnits.cs`, `ClusterRegistry/NpcEncounters.cs`). A census row
  names the MES spawn its grid came from, read from the record MES keeps in the grid's storage. MES gives the prefabs of
  one spawn consecutive numbers at the same time, so the Registry counts them as one encounter. MES writes an empty
  record over it when the grid loads on a node that didn't spawn it, so the Registry keeps the first one. A plugin asks
  through two slots of the node: `CometWorks.Cluster.NpcEncounters.v1` counts the encounters in a box, online and
  offline, and `CometWorks.Cluster.NpcEncounters.Reserve.v1` takes a place in it for one more, so two nodes can't both
  use the last one.
- Cleanup of offline encounters (SE-2130, `ClusterRegistry/OfflineNpcCleanup.cs`). The nodes' NPC sweep sees loaded
  grids only, so encounters pile up offline. While `npc.offlineMax` (0 = off) or more encounter units are offline, the
  Registry removes encounters picked at random until fewer are left: at most `npc.offlineCleanupBatch` (10) units every
  `npc.offlineCleanupSeconds` (10). The pick and the end of the row are one step under the Registry's lock, so a unit
  that is called up at that moment is either gone or loaded. After a restart the next pass counts again.
  Handovers wait for that lock: with 8,000 units a pass takes about 1 ms below the limit and 8 ms above it. Above the
  limit with nothing left to remove, the next pass comes after a minute.

  Units of live global encounters stay and don't count toward the limit. The dry run shows them as `globalEncounters`.
  Every other encounter unit that has to stay does count.

  A unit whose MES record is emptied counts and goes like the others, as an encounter of its own. MES writes a blank
  record onto every grid of an NPC or of nobody that it didn't spawn on this server: over its own one after a
  handover, and onto NPC grids that a plugin or another mod made. **A blank record therefore doesn't prove that MES
  spawned the grid.** Before the first removal, read `emptiedSplit` in the dry run (`emptied` is the count): it splits
  these units by faction, like `other` below. Put every faction whose grids must stay into `npc.offlineKeepFactions`,
  then set a limit. What came with such a unit is unknown: an escort can go while its ship stays, unless one rests on
  the other. An emptied record takes no place in a cube of the spawn limit.

  Blocks of a player whose identity the world has deleted (`RemoveOldIdentitiesH`) count as a player's while the player
  still owns them. A deleted builder alone doesn't keep a unit, since prefabs carry the ids of their authors.

  A unit stays when a player or an NPC pilot owns or built a block in it, when a kept or custom faction or a trade
  station does, when a faction of `npc.offlineKeepFactions` (`OAB`, the abandoned player ships) owns or built a block in
  it, when a grid in it has no owner, when a contract points at it, when a body or a bag is in it, when it is the lobby,
  pinned or summoned, when its node hasn't dropped its copy yet, and when no node has read its save for these facts
  (`offline.gridBackfillSeconds`). The nodes read the factions with the save, so a change of the list applies to units
  saved after it. An encounter with a unit that stays or is online stays whole, and
  so does a unit that rests on one that stays. A removed unit's save is kept for `unit.endedSaveKeepHours`, and
  `POST /registry/units/restore?unit=` brings it back.

  The World Authority tells the Registry which grids contracts point at (`ContractTargets.cs`): the game's active
  contracts, and a plugin's own through the slot `CometWorks.Cluster.KeptGrids.v1` there, an `Action<string, long[]>` of
  a source name and its whole list. Nothing is removed before the first report. NPC units without any record of MES are
  never removed. The dry run counts them as `otherNpc` and splits them under `other`: how many would pass all these rules,
  by the faction that owns most blocks and by how long they have been offline.
- Proxy antenna scan throttle and co-location hide (SE-2941). A node publishes the places of the units it simulates,
  once a second, so the throttle (T-0138) bands the proxies by their distance to them and the co-location hide
  (SE-2294) sees them. `/antenna-graph` shows the spheres the scan sees (`scan`).
- Plugin views (SE-2891, SE-2995). `LocateEntity` of the PluginSdk answers per entity on the node:

  | Entity | Residence | Partition |
  |---|---|---|
  | a grid of a unit, or anything seated in or attached to it | Local while the node simulates the unit, Frozen while it holds the unit stopped or parked, Unowned for a ghost or shadow | the unit |
  | a character outside a seat (standing, floating or dead; online, logged off or an NPC) | Local; Frozen once it went with a unit at T or the Gateway released it, until the node drops it, and while the unit it stands on is stopped | the unit that carries it while simulated or stopped here, else 0 |
  | a floating object, inventory bag, meteor or missile | Local; Frozen while the unit that adopted it is stopped or parked | the unit that adopted it, else 0 |
  | a body or loose entity whose adopting unit is a ghost or shadow here now (the unit was decided to another node, which built its own copy from the save) | Unowned, until the next unit pass drops the adoption | the unit |
  | a ghost character (SE-3032), the picture of a player on foot whom another node simulates | Unowned | 0 |
  | a voxel, a safe zone, a grid no unit has yet, anything else | Unowned | 0 |
  | not on the node | Absent | 0 |

  The frozen mark (SE-2996). Plugins that store, remove, move or put to sleep a grid first read the
  `CometWorks.Cluster.IsFrozen` slot of the AppDomain, a `Func<long, bool>` by grid id (Hangar, the Performance
  plugin's forced sleep and terrain wake, Octahedron's bridge moves). It answers true for every grid the node does
  not act on (`UnitService.Frozen`, `UnitNodeState.Acts`): a ghost or shadow of a unit another node simulates, a
  unit stopped or parked here, and a unit granted to another node, from the grant until the flip ends or the grant
  is given back. It answers false for a grid of a unit simulated here with no grant, a new grid no unit has yet and
  an id that is no grid on the node. So a Hangar store of a ship the player only sees a copy of is refused ("moving
  between servers"), where it used to close the copy and leave the unit online on its owner: a duplicate. The
  answer costs two lock-free map reads and, for a unit's grid, one map read under the unit lock. Ghosts and shadows
  have their physics disabled, so nothing else changes for forced sleep and terrain wake on the showing node.
  `LocateEntity` differs in one case: a granted unit is still Local until it stops at T.

  A client's delete of such a grid (`MyCubeGrid.OnGridClosedRequest`) is dropped on the node
  (`MyReplicationServerPatch`, `deletesRefused` in `GET /cluster/unit-flips`), for the same reason: it closed the
  copy and the grid came back. The client gets a notification that the grid was not removed (a cut would otherwise leave the
  grid and a copy in the clipboard). The delete is not sent on to the owner; the player repeats it once the unit is on
  the player's node. The flip scenario's `clean` case reads the mark and `LocateEntity` on both nodes before the
  grant, under it and after the flip.

  A client's request to sit down in a ghost is refused (`MyCockpitSeatRequestPatch`, `seatsRefused` in
  `GET /cluster/unit-flips`, SE-3032): cockpits, passenger seats, beds and cryo chambers. The player would sit in a
  picture of the ship and control nothing, and a seated body is not sent to another node. The player is told to try
  again in a moment. On foot the body hops to the ship's node by itself (`character.hopAtMeters`), where the seat
  works. A body within 3 m of a grid of its own node doesn't hop: a player beside their own ship, parked at another
  node's station, can use the station's seats once the two are on one node ("Units at rest"), 3 s later in the test.
  Two cases take longer: a station an administrator pinned to its node never gets the ship, so the seat stays
  refused, and a ship held for a respawn or a remote use comes only when the hold ends (up to 90 s after a respawn).
  A unit that is granted but still simulated here takes players as before: they go with it.
  `Test/ghost_seat_request_scenario.py` (P2-GHOST-SEAT-REQUEST) presses use in all these cases.

  **Money and items at a ghost** (`GhostMoneyPatches`, SE-2849). Money is the cluster's and is charged wherever a request
  runs, but what it pays for ends with the copy. A contract posted 0.2 s after its unit had left cost the poster the
  reward, and nobody got the offer. These are refused before anything moves, at a ghost, a shadow and a stopped or
  parked unit (`UnitHolders.IsCopy`):

  | Request | At a ghost before |
  |---|---|
  | contract post by a mod or plugin (`AddContract`), the four kinds a player posts | the reward was lost |
  | contract finish | nothing in the test: the ghost's conveyors found no way for the goods. Refused all the same, the goods would end with the ghost |
  | deleting an offer, accepting one | in the second before the ghost drops its offers: a refund for a contract the owner still offers; an acceptance |
  | store offer, store order | the listing fee was lost |
  | taking a listing back | it stayed at the owner |
  | selling to a player's store, buying there | the goods went into the ghost, or came out of it while the owner kept them |
  | buying, selling or cash with a cargo container that is a ghost | the goods or the cash were lost or doubled |
  | switching a safe zone | a zone on this node only |
  | taking items from a ghost's inventory, putting some in, picking up into it, eating from it | the items were doubled or lost (refused since SE-2940, the last two since SE-2849) |
  | welding by hand or ship, building a projection | the components were lost |
  | changing the owner or the sharing of blocks, accepting an offered block | a change on this node only |
  | placing blocks, grinding | nothing: the game skips a grid that isn't `Editable`, as no ghost is |

  The answer is the game's for a missing block or the nearest one it has, and the player reads "That grid is on another
  server right now, so nothing was done. Try again in a moment.", at most every 3 s. Tools and projections are refused
  silently, a mod's `AddContract` returns no success. Every refusal but a tool's or a projection's is logged as
  `refused at a ghost: REQUEST`. The stores and contracts of an NPC station work at its ghost: they belong to the
  station, not to the block. How long a player can stand at a ghost is the same as for the seats above.

  At the new owner a contract block takes over the last owner's offers in the step that starts the unit
  (`ContractOffers.AdoptStarted`). It did so up to a second later: a contract posted before was then removed as stale,
  and the reward was lost.

  An offered block is handed over only while it's still the sender's (`StaleOwnerOfferPatch`), at the owner as well:
  the game doesn't look again when the offer is accepted.

  Known limit: the client grays a safe zone's switch out until the zone's id changes, and a refusal changes nothing. The
  switch stays gray at that client until the zone changes or the client gets the station anew.

  Not refused: abandoning a contract (the World Authority settles it from anywhere), a mod's `InsertOffer` and
  `InsertOrder` (no fee, the listing ends with the ghost) and a mod's or plugin's own calls on a ghost's inventory
  (it should ask `CometWorks.Cluster.IsFrozen` first). `Test/ghost_money_scenario.py` (P2-GHOST-MONEY) runs the
  requests at the owner and at a ghost; P3-CON-LEDGER posts at the node its block has just left.

  A character outside a seat and a loose entity exist on one node only. A ghost or shadow is built from grids with
  empty seats (`GhostGrids.EmptySeats`), no node builds a body or a floating object for a unit it doesn't start, and
  a player on another node is only a name in the player list (`RemotePlayerMirrorService`), with no entity. So the
  node that has such an entity holds it, with or without a session: a logged-off body is Local on the node that
  simulates its carrier, or where it stood alone. The one time two nodes have the same body is a move between them,
  from the release to the drop: the source answers Frozen, the target Local. A plugin changes, removes or pays out
  only what is Local. Jump obstacles stay grids only (`LooseResidence.BlocksJump`): a body or a floating object held
  on another node does not block a jump. Not covered: after a reassignment from a node taken for lost that is still
  alive, that node keeps the unit's floating objects, bags and bodies without a client; from its next unit pass on
  they are Local there as well as on the new owner. The rule is `LooseResidence.Of` (checked in `Test/GhostGrids`); `SUITE-SDK-03` reads it on a
  bench cluster. The partition is the unit's id, which `ResolveOwnerAsync` resolves to the owner and
  `NodeContext.OwnedPartitions` lists; it comes from the last unit pass, so a new floating object has 0 for up to a
  `unit.lifecycleMs`.
- Cleaners. The wreckage cleaner, the bot ship cleaner, the unvisited NPC sweeper and the drop container removal act on
  a group only when one holder owns it here. A unit this node simulates, outside a flip, is such a holder
  (`UnitHolders`), so wrecks, idle bot ships, unvisited NPC grids and expired drops that are units get removed by their
  owner node.
- Remote pull and remote use. A pull of a unit grid summons the unit to the puller's node
  (`POST /registry/units/summon`). While a client uses a unit from afar (a remote control, a pinned terminal or
  camera, its body elsewhere), the node summons the unit to itself again, so placement doesn't unload or move it. The
  unit the body sits in or stands on is no remote use (SE-3034): the respawn screen's preview pins the station the
  player spawns at, and that station counted as one. A summons for a unit the node owns or is being granted changes
  nothing. Once the pulled grid is simulated here, the node sends it to the client pinned in its first update layer
  (`MyReplicationServerSeams.ReplayRequest`). Sent without a layer (SE-3034), a grid far from the client was removed by
  the next state sync and created again, and a remote control taken on the first copy had no controller on the second:
  the player held the block and could not steer it. `control.pullInLayer` = false turns that off. Rig: `P2-WA-04`.
  The client sends its take once, when the grid arrives, and that can be some frames before the grid's antenna link to
  the player is up. The game refuses such a take without a word to the player, who had to click again. The node now
  keeps it for `control.takeWaitSeconds` and makes the game's full check again every frame (`RemoteTakes`); the log line
  is `remote control take ... granted|refused|dropped afterMs=...`. Rig: `P2-WA-04`, red with
  `CLUSTER_TEST_TAKE_WAIT=0`.
  No unit is summoned to a retiring node or one that isn't Active (SE-2943): the Registry refuses such a summons (`until` is null), and a summons made
  before its node began retiring counts as none. A rotation once stalled for the drain's whole patience because a
  remote use renewed the summons of a station to the retiring node every 30 s; placement kept the station there
  instead of granting it to the drain's receiver with the player standing on it, and the node closed with the body.
  A retiring node is no load or grant target either: placement sends a unit it would load or grant there (a player of
  that node is near) to the node's drain receiver, and a join loads the parked unit its body is aboard, or its saved
  body, on that receiver or another node that stays. Self-test `retiring-summon`.
  A hot spare is no summons target either (SE-2967): the unit pass leaves spares out, so a summons to one counted as
  none, the unit never came, and it replaced a serving node's summons of the same unit. A join loads a parked unit or
  a saved body on a spare only when no other node can take it. Self-test `spare-respawn`.

### Save durability

A unit's auto-save is committed to `registry.db` before the owner's post is answered, every host keeps copies of every unit's save
(the newest 10, loaded from when they hold the current save), and a clean stop writes a final save of each unit before its node reports Empty. See
`Docs/Gateway/StateDurability.md`, "Unit saves".

## Respawning in a unit

The medical rooms and survival kits of units are listed through the Registry (SE-2911):

- The node that simulates a unit reports the unit's respawn points to the Registry
  (`POST /registry/units/respawns?node=`) when they change, and a change of only positions and oxygen levels at most
  once a minute. The Registry keeps them on the unit row, from the owner only, and an offline unit keeps the points
  its owner last reported. The converter seeds them: the points the old offline partition captured, else one per
  medical room or survival kit in the save, counted as working.
- The World Authority reads every unit's points (`GET /registry/units/respawns`) every 5 s and lists them, origin
  `unit:ID`.
- A node leaves a room on a ghost, a shadow or a unit stopped there out of its own list; the World Authority's list has
  it.
- A respawn the World Authority places in `unit:ID` respawns at once when the player's node simulates the unit.
  Otherwise the node summons it (`POST /registry/units/summon?unit=&node=`): placement holds the unit on that node
  like a pin for `unit.summonSeconds`, loading it there if it is offline or granting it there if another node has it.
  The request stays pending and is retried every second until the unit is simulated here.
- A respawn's summons takes the unit's neighbors along (SE-3020): the loaded units of other nodes whose place is
  within `unit.respawnNeighborMeters` (50 m, 0 turns it off) of the summoned unit's, sphere to sphere, are summoned to
  the same node until the same time. A body alone beside the unit hops after it only when no unit of its own node is
  within `character.hopMeters`; a neighbor left behind kept such a body on the old node, a few meters from the
  respawned player, and neither saw the other. Only direct neighbors of the summoned unit come, the nearest
  16 at most, and the Gateway's log names them and counts the rest. A neighbor with players aboard comes too: a
  player standing on it is as invisible to the respawned one as a body alone, and the players aboard ride the unit as
  in any other move (see "Players aboard"); while a client aboard still loads the world, placement holds that grant
  (SE-3010). A neighbor stays where it is when it is fast (a ship in flight), when a grant, an unload or a probe of
  it is under way, when it is pinned, or when it is summoned to another node. A remote use or pull summons its one
  unit only. After `unit.summonSeconds` the neighbor stays on its new node: its players are there, and placement
  keeps a unit with the nearest player's node.
- A respawn request of a player who already controls its living body, or the seat it sits in, is ignored (SE-3034,
  `respawn request ignored client=... character=...` in the node's log; `control.ignoreLateRespawn` = false turns it
  off). The screen stays open while the unit is summoned, loaded and streamed, so a second click on Respawn can arrive after the body exists. Vanilla then assigns
  the same body again: the client drops it from its own control map, doesn't take it back because its controller holds
  it already, and reports from then on that it controls nothing. The node drops its inputs, and on a live world
  `control.clientSilentSeconds` reconnects the player. Rig: `P2-RESPAWN-LATE`.
- A pending respawn ends with the respawn screen shown again and a chat line, so the player can pick another point,
  when the unit hasn't come for `respawns.unitWaitSeconds`, or when the World Authority has refused it ("Respawn point
  is unavailable", "is not working", "has no oxygen", "access denied") for `respawns.refusalGraceSeconds`. A manual
  pin wins over a summons.
- A unit that stays in the home region isn't summoned to a node of another one: the player goes to it instead. So does
  a dead player whose session is outside its own region and who selects any unit loaded there (see "Units that stay
  home").

## Characters

A player's character is a unit of its own (SE-2940): the client goes where its body is.

- Every regular node reports the bodies it holds once a second in its heartbeat (`Characters`): online players,
  logged-off bodies, pilots of its grids, and bodies it sent away at T. A report names the unit the body sits in or
  stands on (its carrier), its place and speed. An online player without a body is reported dead.
- The Registry keeps a row per client (`CharacterUnits` in its state, durable). It takes a report only from an Active
  node at its epoch, newer than the row, and a report of a body aboard a unit only from the unit's owner (any other
  node holds a stale copy). A dead report of a node without the body doesn't override a living body another node
  reported in the last 5 s: that is a session that hasn't followed its body yet. An offline player's death names the
  body. It takes a row in transit at once, since the body can die on the target before its first living report there.
- A transit report says when the body was sent. Once another node reported the body since then, it no longer moves the
  row. A row in transit that no node reports for `character.lostNodeSeconds` goes to the unit's owner; for a body alone,
  the join loads its save, or the player respawns.
- A join goes to the carrier's owner for a body aboard a unit, else to the row's node, else (dead) to the node the
  player died on. A dead player's join leaves that node out when it is the hot spare now and another node serves
  (SE-2967): each rotation restarts the retired slot as the spare under the same name, no unit comes to a spare, and
  the respawn waited there until the next rotation. It waits while the body moves with its carrier, until a report newer than the client's last log-off
  has come in (10 s at most), and while the body's node is lost (`character.lostNodeSeconds`, 120 s). A body aboard
  a unit whose owner doesn't serve waits for the unit's next owner however long that takes: the Registry reassigns a
  lost owner's units or takes them offline. A body aboard an offline unit loads the unit for the join, on the node it
  was on if that node serves. A node's route is at the epoch of the row (or of the carrier's owner): a node recycled
  under the same name is a new process without the body.
- A join aboard a unit also waits until the unit's owner has built it and sampled its bodies, `character.joinBuildSeconds`
  (60 s) at most (SE-2849). A node that takes over hundreds of units owns them long before it has built them, and the
  player got the respawn screen there before the body came with the ship. After a flip or a Gateway restart that takes
  a second or two. A client that is still connected doesn't wait.
- A body aboard a unit lives in the unit's save. A body alone has a save of its own in the Registry (`CharacterSaves`): its node sends the character's builder with its
  report every `unit.saveSeconds` (120 s), online or not, and at once when the body steps off a unit or its player
  logs off or on; a death drops it. A node loss costs a body alone at most that interval of what it did, inventory
  included, the same as a unit's grids. The save is the character's builder XML in base64, a few KB for an empty
  inventory and tens of KB for a full one, written to `registry.db` (`CharacterSaves`) once per interval for each
  body alone. The Registry answers a heartbeat with a save, or with a death that drops one, only after the unit saves'
  group commit has written it (SE-2942, `CLUSTER_UNIT_SAVE_COMMIT_MS`); the node sends the save with every heartbeat
  until an answer comes, so a Registry crash loses no save it acknowledged. When the body's node is lost, a join loads that save on a serving node (`/cluster/character-arrive`) and
  goes there: one in the player's region (where it connects, else its home region) when there is one, the fewest
  units first. An offline unit a joining player is aboard loads the same way when its last node is gone. The load waits until no unit is in a flip, none is left on the lost node, and every serving node has
  sampled its bodies since the unit owners last changed (`character.lostNodeSeconds` at most): the body may have been aboard one of those units after all.
  Without a save the join goes to the default backend and the player gets a fresh body.
- The first report of a body aboard a unit brings its save as well (SE-2982), since the unit's next save, the first
  with the body in it, comes later. The Registry drops the body's save with that one (`bodies=` in the unit save names
  the characters in it) and takes no older one afterwards: from then on it would bring back what the player stowed
  aboard. If the unit then comes back from a state without the body, the player respawns. When the node is lost before
  that save, the unit goes on without the body. A join waits until the unit's owner has built it and every serving node
  has sampled its bodies since. If none has this one, its own save is loaded on the unit's owner. The player stands next
  to the seat it was in, with what it carried when it boarded. A node's sample carries the Registry's time from the last heartbeat answer
  (`CharactersAsOf`), since heartbeats go on with an old sample while the game thread is busy. The join
  waits up to `character.buildWaitSeconds` for an owner that may still be building the unit, and up to
  `character.lostNodeSeconds` for one that is gone or reports that it found no copy of the unit (`NoCopy`), or for the
  samples once the unit is built. Then it goes to the unit's owner without the save. A player who is online on
  that node before the unit is built has no body there yet: the node's report of that is not taken for a death.
- A body alone on a retiring node goes to the drain's receiver as it is on the node (`/cluster/character-send`), also
  when its player is offline: the Registry's save can be `unit.saveSeconds` old. The save goes only when the node
  answers that it holds no living body of the player, no unit is in a flip and every serving node has sent a heartbeat
  after that answer (`GatewayRegistry.LostBodySave`). A node reports the body of an offline player that died there, so
  the row says dead and no save brings it back. Both ways wait while a maintenance pause holds.
  An online player's body first waits until the receiver has the grids around it (SE-3398, `BodiesToCome`), at most
  `flip.readyWaitSeconds`. A hot spare has none, and the grids the client kept stood still for 25 s until it had built
  them. The Registry lists them for the receiver as if the body were there already, and each heartbeat of a node says
  which grids of its last list it lacks (`Lacked`). A node of an older build doesn't say, so nothing waits for it.
  The body keeps its receiver while that node serves and stays, also when another one comes to have fewer units
  (SE-3445). The hot spare that a rotation put in the node's place goes first whenever it serves, since the units go
  there.
- A clean stop closes the nodes as soon as the last player left, before that player's logoff save is sent. The
  Registry takes the reports of a Closed node's living bodies while their rows name the node, and the node goes Empty
  only after the Registry answered a report sampled after the final unit saves, with a new save of every body alone
  (`CharacterUnits.FinalReported`, 15 s at most). A body aboard, also one its player controls, is in the unit's final
  save.
- A unit that parks, a retiring node's final save and the close of a unit owned elsewhere close the bodies seated in
  its grids before the grids (`GhostGrids.CloseWithPilots`). A server's cockpit that closes with its pilot ejects the
  pilot into the world: on the 0.3.108 test cluster a logged-off pilot's unit unloaded, its save kept the body seated,
  the node kept an ejected copy alone, and the two copies took turns in the Registry's row once the unit loaded again.
  Checked for the same kind of side effect: every seat is a `MyCockpit` (cryo chambers, beds and passenger seats too)
  and goes through `CloseWithPilots`; a body on a ladder or standing aboard is a loose body the unit adopted and closes
  with it; a connector's and a landing gear's close detaches them, and a rotor's, piston's or wheel's removal detaches
  its top part, but the unit's builders were taken before the close and its linked grids are in the same unit, so
  nothing outside the unit changes; a grid's close spills no inventory (only a destroyed block does).
- When two nodes still report a living copy of one body each, the Registry keeps the row on the copy the client's
  session is on, else the one aboard the unit's owner, else one aboard a unit, else the first one, and the Gateway
  tells the other node to close its copy without saving it (`/cluster/character-close`), with one `WARNING: two living
  copies` line naming both. That also repairs a world that holds such a copy already. A move is no copy: its source
  reports the body in transit, and the guard holds off while a send or a hop runs.
- A session that moves with its body (a flip's follow, a hop, a send) raises no "left" toast on the source and no
  "joined" toast on the target: the source marks the client leaving at the release, the target arriving at the bind,
  and `TraversalAnnouncementPatch` drops those announcements for 15 s (T-0179, SE-2946 gap 10).
- One rule says what is aboard a unit (`CharacterUnits.CarrierOf`): seated in one of its seats, else standing on one of
  its grids, else inside one of its grids' boxes grown by 3 m. So a player on a carrier's deck beside a shuttle belongs
  to the carrier, and stays when the shuttle alone changes nodes (SE-3032). A floor that isn't static and lies inside
  another unit's box, such as a crate or the shuttle itself, doesn't count: who stands on it goes by the boxes, so with
  whichever of the two leaves. The flip takes those bodies along, the row names the unit as their carrier, and a unit
  that parks or unloads keeps only those in its save. A logged-off body 20 m from a base is a body alone: it stays in
  its node's world with its own save when the base unloads.
- A body alone stays on the node it is on: nothing moves it between nodes by itself. Placement brings the units a
  player nears to that player's node instead (see Placement). When the unit stays where it is (pinned, or another
  player is nearer), an online body alone within `character.hopMeters` (50 m) of it for `character.hopSeconds` (3 s)
  hops to the unit's node: the Registry measures the body's reported place against the units' places (the bounding
  spheres their owners report for placement), the Gateway asks the source to keep the session as sent
  (`/cluster/character-hop`), then moves the body and the session exactly as for a flip (release,
  arrive, bind, switch, drop). Before it asks the source, it wakes the target (`/cluster/character-wake`, SE-3032): an
  empty node ticks at `dormant.hz` until the session is there, and the player waited up to a second for the body. The
  send of an online body alone does the same; a flip's target runs at the full rate already. A unit simulated on the body's own node within the same distance keeps the body there,
  so it doesn't hop back and forth between two near units. A respawn's summons takes the neighbors of its unit along
  for this reason (see "Respawning in a unit"). One case overrides that (SE-3020): a body alone within
  `character.hopAtMeters` (10 m) of a grid box of another node's unit, and at least 1 m nearer to it than to every
  unit of its own node, hops to that unit's node after `character.hopAtSeconds` (0: at the body's next report).
  Nothing stands on a ghost's floor, so a player who walked from a structure of its node onto one of another node
  fell through it. Between two structures the body hops one way only, to the nearer one, so it doesn't go back and
  forth. When both are within reach and neither is 1 m nearer (overlapping boxes, say), the body belongs to the node
  of the keeper of the two, by the resting pairs' order: the static one, else the bigger one, else the lower id. That
  holds from either node, so the body stays after the hop. A body within 3 m of a grid box of its own node is aboard
  that unit and this rule does not see it. A player who steps straight onto a ghost's floor in gravity is caught there
  ([SE-3189](https://tasks.cometworks.se/tasks/SE-3189), `Shared/Cluster/GhostFloors.cs`). Every frame the node looks
  for a ghost's block under the feet of each online player who is falling: on foot, jetpack off, nothing solid below.
  It holds the body on that block, in the ship's axes, so the body rides along when the ship moves. It reports the
  body at once as alone and on the floor of that node (`FloorNode`), also within 3 m of a grid of its own node, and
  the Registry has it hop without waiting for the next pass and whichever unit is nearer. The place on the ship goes
  along (`GridPlace`), as at a flip, and the body arrives at rest on the ship, however fast the ship passed. The
  player can't walk until the hop is done, about the time of a session switch.
  The hold ends when the jetpack goes on, and after `character.ghostFloorSeconds` (10) when no hop came: then the body
  falls. Walls of a ghost stop nobody. Once aboard, the body rides the unit's flips. A hop gives way when its body
  sits down (the flip takes it), dies, or the target is lost: the source keeps the body. The next hop waits for the
  target's first report of the body, and a hop the source refuses leaves the session alone
  ([SE-2974](https://tasks.cometworks.se/tasks/SE-2974)).
- A connected session that stays on another node than its body for `SessionAwayGrace` is reconnected, which routes
  it to the body. A client without a row goes to the default backend.
- The spawn, encounter and drop directors resolve a player's node through `GET /registry/client-routes`, so they
  follow the row too.
- A respawn screen's preview of a medical room in a unit summons the unit to the player's node (SE-2936).

### Ghost characters

A character outside a seat is simulated by one node. Another node can show it to its own clients as a ghost character
([SE-3032](https://tasks.cometworks.se/tasks/SE-3032), `Shared/Cluster/GhostCharacters.cs`): a real character entity
that no player controls. Clients run the stock game, so the ghost reaches them through the game's own replication,
like any other character.

- The Registry decides who shows whom (`ClusterRegistry/GhostCharacterDiscovery.cs`). From the places the nodes
  report it lists, for every node, the living bodies of other nodes within `ghostCharacter.rangeMeters` of one
  of that node's players or units, and sends the list with the heartbeat answer (`NearbyCharacters`). A unit counts
  as well as a player, so a base with nobody home has the ghost of an attacker on foot to aim at. The body of a
  player who left the game is listed too, as one node shows it, but nothing is shown on its account. A character no
  longer listed stays watched for `ghost.leaseSeconds`, and a dead one for as long as its body lies there. `POST /cluster/ghost-character-watch` adds a watch by hand,
  for tests.
- The viewer subscribes to the node of each watched character for `ghost.leaseSeconds` and renews that every 3 s,
  each node on its own: one that hangs or is gone costs the ghosts of the others nothing. The source samples each subscribed character every `ghostCharacter.feedFrames` frames and sends the samples of a
  frame in one batch: position, rotation, velocity, the state a client animates a character from (movement state and
  flags, jetpack, head angles, speed), the weapon or tool in hand, whether the body is dead, its player's identity,
  and for a seated character the seat's grid and block.
- The feed can grow while nodes of two versions run side by side. A batch starts with the sender's version, and every
  record has a kind and a length: a reader skips the kinds it does not know and the fields after the ones it knows,
  and takes defaults for the fields an older sender lacks. Each node also names its version when it subscribes, so a
  sender can ask what the other one understands (`FeedVersionOf`; `feedVersions` in the status). The rules for adding
  a field or a kind are at the record in `GhostCharacters.Api.cs`; the node self-test `ghost-character-feed` reads a
  newer and an older batch.
- A pilot is announced by its node, whatever the Registry lists. The Registry knows players only, by the place of
  their body, so it misses an NPC and a pilot far from the part of the hull that is near the viewer. Four times a
  second a node sends every node it feeds a grid to a record of each character in a seat of that grid
  (`AnnouncePilots`), and the viewer takes such a record as a listing.
- At the first sample the viewer fetches the character's builder and builds the ghost from it, with an entity id of
  its own, an empty inventory and `Save` off. It keeps the owner's identity. The ghost never enters the update lists,
  so it does not walk, fall, use oxygen or die on the viewer. Every frame the viewer puts it where the last sample
  says the character is now (position plus velocity times the sample's age, for at most
  `ghostCharacter.maxExtrapolationMs`).
- The viewer's clients get the ghost's pose from the game's physics state group, and with it the state the source
  sent in place of the idle ghost's own, so they animate it as they animate any remote player. A change of the
  weapon in hand is raised to them as the game raises it for a player, and a death as the clients' part of a death.
- The ghost keeps its body in the physics world, so bullets, turrets and contacts find it. Every damage to a
  character ends in `MyCharacter.DoDamage`; for a ghost the call is never applied on the viewer. See "Damage to a
  ghost character" below.
- A ghost without a sample for `ghostCharacter.lostMs` is closed, and so is one whose character is gone or sat down.
  The next sample of a watched character builds it again. A seated character has no ghost of its own: the viewer
  keeps its seat (`TrySeat`, the `Seated` and `LeftSeat` events) for the part that shows a pilot in a ghost grid.
- A player never sees a ghost of itself: a node shows none of an identity one of its own clients plays (the session
  is ahead of the body, or behind it, during a hop or a reconnect).
- When the body itself comes to the viewer (a hop to a unit of that node, a flip of its carrier), the ghost closes
  before the body is built, and no ghost is built of a character whose body is on the node. On the node the body
  left, the Registry lists it from its new node, and that node gets a ghost in turn.
- A viewer takes a sample only from the node it watches the character on.
- A ghost is moved on from its last sample by the time since that was measured. This compares the clocks of the two
  hosts, so they must be synchronized: at 100 m/s a ghost is off by 1 m for each 10 ms between them. A hit names the
  moment the ghost shows.
- The snapshots a crowd needs when it comes into view are answered off the node's control listener, four at a time.
- A new ghost's movement is sent to the clients at the game's high priority for `ghost.replaceBoostFrames` frames, as
  for a rebuilt ghost grid: a client shows movement from its second snapshot on.
- Other parts of the plugin use `Shared/Cluster/GhostCharacters.Api.cs` only: the lookups of a showing node (is this
  entity a ghost, of which node, character and identity), those of the simulating node (who shows my character, where
  it was at a time in the last 2 s) and the events (built, closed with a reason, died, seated, left the seat).
- A ghost is no body: the character reports to the Registry, the bodies aboard a unit at a flip, the loose entities
  of a unit and the zone evacuation leave it out.

#### Damage to a ghost character

The viewer takes every `DoDamage` call off the ghost (`Shared/Cluster/GhostCharacters.Hits.cs`,
`GhostCharacterHitPatch`) and relays it to the node that simulates the body when its cause is on the viewer:

| Damage type | Relayed |
|---|---|
| `Bullet`, `Bolt`, `Rocket` (a missile's contact) | yes, with the next frame's batch |
| `Grind`, `Weld`, `Drill`, `Thruster`, `Wolf`, `Spider` | yes, summed over `ghostCharacter.feedFrames` frames |
| `Environment` (a contact) | only when the other body is simulated by the viewer and moves at 3 m/s or more: a ship that rams the player. Voxels and resting hulls are left out, because the body's own node sees the same voxels and the player's own speed |
| `Explosion` | no. The explosion relay brings the blast to the body's node, which damages its own characters; a relayed blast damage would count twice |
| everything else (suffocation, pressure, temperature, a fall, suicide, types of mods) | no: the body's own node applies those |

A call with no damage is not relayed either. That is what the game passes for a friendly rifle shot and for a tool
on an ally while the world's friendly fire is off; it decides that on the viewer, from the shooter's identity and the
ghost's, which is the victim's.

The calls of one cause on one victim (victim, attacker, type, ammunition) become one record with their sum and count.
A grinder calls every few frames, so a record of it covers a few frames.

A ram is counted differently. On one node the ship throws the body off, and the contact is over after two simulation
frames. A ghost stays where its body is, so the ship hits it in every frame it takes to pass. So only the calls of the
first two simulation frames of an unbroken contact of a ship with a player are relayed. The contact is over after a
second without a call.

Records travel in the weapons batch
(`POST /cluster/ghost-weapons`, see "The batch"), never as a request of their own. A record carries the victim's id
on its node, the type, the damage as `DoDamage` got it, the attacker (the character for a hand weapon or tool, else
the block, grid or bot), the attacker's grid, the identity of the player the game would take for the attacker on one
node, the ammunition, the nearest point of the attacker's box, where the viewer showed the victim, and the moment
that picture was of, in wall time of the victim's node.
The head shot is in the damage figure; `DoDamage` gets no hit point, so none is sent.

The simulating node checks each record, in this order, and counts every refusal by its reason:

1. `ghostCharacter.hitRelay` is on, the record is whole and its type is one of the relayed ones.
2. At most `ghostCharacter.maxHitsPerSecond` hits a second from one node and on one character (`rate`).
3. The victim is a living body on foot that this node simulates (`not simulated here`, `dead`, `seated`).
4. The attacker is on the sending node as far as this node knows: its player by the cluster's player list, its
   character or grid by the ghost this node shows of it. An attacker this node knows on another node, or simulates
   itself, is refused (`attacker not on the sender`); one it knows nothing of is applied and counted as
   `unverifiedAttacker`.
5. The damage is at most what the weapon does per hit, times the count: for a bullet the ammunition's larger figure
   of body and head shot times the largest damage multiplier of any weapon, for a tool 20. Contacts, flames, missile
   contacts and bites have no fixed figure and are only checked for being a positive number.
6. The attacker is within reach of where the victim was: a projectile's range plus what both ends can move while
   it flies, 50 m for a flame, 25 m for the rest.
7. The viewer showed the victim within `ghostCharacter.hitToleranceCm` of where it was at that time, by the pose
   history of the feed (`TryPoseAt`). A time newer than the last record is compared with the body as it is now, with
   the tolerance widened by what the body moved since.

An accepted record is applied by the game's own `DoDamage`, with the attacker's ghost on this node as the attacker
when there is one. Health, the damage handlers of mods, safe zones, an invulnerable admin, death and the loot bag
are the game's, on the victim's node. Two things the game does by the attacker's player, who is not on this node, are
done by the identity in the record: the victim's faction with friendly fire off takes no damage from a member, and a
kill by a known player costs the killer the reputation of a kill and raises `PlayerKilledByPlayer` (the hunt
contract's kill) in place of the game's "killed by nobody".

The answer to the batch lists the refused records and the kills. For a kill the viewer shows the kill marker on the
attacker's HUD, which the game shows by the health of the hit character and a ghost's health never changes. A record
refused as `not simulated here` is sent once more when the ghost is fed by another node by then (the body hopped).
The victim's death reaches the viewer's clients with the feed's dead flag. The "hurt" flinch is raised on the ghost
once per record. Blood and sparks at a bullet's impact are made by each client's own copy of the projectile, so they
don't depend on the server's `DoDamage`.

`ghostCharacter.hitRelay=false`: the ghost still takes no damage, and nothing is sent or applied.
`GET /cluster/ghost-character-hits` has the counters of both sides.

Not covered: a ship that rams a player hurts but does not push; the push of a
bullet; a player who flies into a resting hull of another node is not hurt; the loot bag stays on the victim's
node; damage types of mods. A blast's call on a pilot shown in a ghost's seat is dropped like that on any ghost
character, so the pilot takes the blast once, on their own node. `Test/ghost_character_hits_scenario.py` (P2-GHOST-CHARACTER-HITS)
compares each weapon across nodes with the same hit on one node.

`ghostCharacter.enabled=false` switches all of it off: no node builds, feeds or accepts a ghost character, and a
watch is refused. `ghostCharacter.rangeMeters=0` stops the Registry's lists only: no character on
foot appears by itself then.
`Test/ghost_characters_scenario.py` (P2-GHOST-CHARACTERS) shows a ghost to a second stock client at 10, 50, 200 and
500 m, takes the character out of range and back, into a seat and out, to the viewer's node and back, shoots and
rams the ghost, and stops its feed.

#### The pilot in a ghost's seat

A ghost grid is built with empty seats (SE-2955). When the simulating node reports a character seated, a
player's or an NPC, the viewer puts a puppet into that seat of its ghost (`Shared/Cluster/GhostCharacters.Seat.cs`): a character with an
entity id of its own, built from the character's builder like a ghost on foot, attached by the game's own
`MyCockpit.AttachPilot`. A stock client then shows it seated by its own code. This covers cockpits, passenger seats,
beds and cryo chambers.

- The puppet has no controller, so it takes no control of the ship, and a ghost's cockpit never updates, so it draws
  no power and uses no oxygen. The seat reads occupied, so nobody else can take it on the viewer.
- A client gets a seated character only inside the builder of the grid, or by its id if it already has the entity.
  So when no client has the ghost yet, the puppet sits in the frame it is built. Otherwise it first stands at the seat
  until every client that has the grid has the puppet too, at most `ghostCharacter.pilotAttachMs`. The step for each
  seat is decided in `GhostSeatPlan.cs`, which `Test/GhostGrids` checks without the game.
- The puppet closes when the character leaves the seat, when the ghost's grid closes (a rebuild, a start built again
  from the shadow, the ghost leaving view), when the seat's block is removed from the ghost or no longer works, and while the
  character's own entity is on this node. A cockpit that closed with its pilot would eject it into the world.
- `GhostCharacters.ClearSeats(grids)` closes the puppets of a unit's ghost grids at once. A start in place calls it
  before the ghosts become the simulated grids, so the real pilots can take their seats in the same frame.
- A puppet is a ghost character: `IsGhost` and `TryGhostOf` know it, and damage to it is not applied on the viewer.
  A seated character has no body in the physics world on any node, so a bullet never reaches it. A blast does, with
  what is left of the damage to the seat's block.
- Not shown: a change of helmet, suit color or skin while seated, and the variant of the sitting animation.
- What goes wrong with one seat stays with it: the seat is empty and tried again 30 s later (`errors`).

`ghostCharacter.pilots=false` leaves the seats empty. `Test/ghost_pilot_scenario.py` (P2-GHOST-PILOT) looks at a
seated pilot from another node's client, next to the same steps on one node.

## Placement

The Gateway places units once a second, in its unit control loop (SE-2881, `ClusterRegistry/UnitPlacement.cs`,
`DirectGateway.UnitControl.cs`). `unit.placement` is on by default; `false` stops it, for a test that places units by
hand. Players are the online characters the nodes report (SE-2940, see "Characters");
each unit's owner reports where the unit is, once a second in its heartbeat.

- Of the players within `unit.wakeMeters`, a unit belongs to the one with the shortest time to contact: the gap over
  the player's speed (at least 10 m/s). Reports carry no headings, so it is the time if
  the player heads straight for the unit. A ship racing in at 300 m/s from 2 km (7 s) beats a player parked 500 m
  away (50 s).
- An offline unit loads on that player's node.
- A simulated unit is granted to that player's node unless a player of the owner's node may reach it within 20 s (or
  10%) of that. The owner flips it as soon as the shadow holds a state, the way `flip.auto` does. A grant not flipped
  within 60 s is withdrawn.
- A simulated unit with no player within 1.5 x `unit.wakeMeters` for `unit.idleSeconds` is unloaded, unless its owner
  can use it from afar (SE-3262, "Units kept loaded with nobody near").
- That unload is withdrawn when a player comes within `unit.wakeMeters` again while it is pending (SE-2969). The
  owner profiles a unit for `offline.observeSeconds` before it parks it, three minutes by default, and until then
  the unit is still simulated in front of the player. The Registry stops repeating the unload, so the owner stops
  profiling and the unit runs on. An owner that has parked the unit already offers it; the Registry refuses the
  offer and the owner thaws the unit from its parked state. Only the unload placement asked for an idle unit is
  withdrawn: a retiring node's unit and an administrator's unload (`POST /registry/units/unload`) still leave,
  except with a connected player aboard (SE-3019, below).
  Between `unit.wakeMeters` and 1.5 times that, a pending unload goes on, so a player at the edge causes no flapping.
  Placement remembers which unloads it asked for in memory; after a Gateway restart a pending unload completes.
  Self-test `unit-keep`, rig `Test/unit_keep_scenario.py`.
- A pin, a summons and the hold for a returning player withdraw that unload as well (SE-2970), so a player who
  respawns at an idle station does not wait for the park and a load. This holds for a summons to the owner's own
  node too. A unit pinned or summoned to another node is kept first and granted there on a later pass.
  Rig: `Test/unit_respawn_scenario.py --cases idle`.
- The unload of a retiring node's unit is not withdrawn for a player who is only near it: the unit has to leave
  that node. A player within `unit.wakeMeters`, or a pin or a summons to another node, still gets the unit by a
  grant, which drops the pending unload (SE-2981), so a respawn at such a unit does not wait for the park, the offer
  and a load. For a player of the retiring node itself, and for a unit nobody wants (SE-3231), the grant goes to the
  drain's receiver. Without one that takes the unit, the unload goes on.
  Rig: `Test/unit_respawn_scenario.py --cases retiring`.
- A dead player's session leaves a retiring node in the first scale-in pass, for the node's receiver (SE-2947). A
  respawn summons its station to the player's node and a retiring node gets none, so a player who stayed until the
  node was empty could not respawn for the whole drain. A respawn the player already chose, but whose station isn't
  there yet, moves with the session and goes on at the receiver: the client's screen takes no second
  choice. The node answers only once the removals of the client's old view are sent: the Gateway detaches the client
  right after, and a grid the client kept could not be used when the receiver loaded it later. Self-test
  `retiring-bodyless`, rig P2-RETIRE-BODYLESS.
- A logged-off body aboard goes with its unit, but its row names the node that unloaded the unit until another node
  loads the unit and reports the body. Such a row holds a retiring node only until the node's own samples, for 5 s
  after its last report of the body, show that it kept none (SE-3095); before, the node stayed open for the 5 minutes
  of the drain's patience. The check for sessions away from their body goes by the unit as well, as the join does: a
  player whose body was removed while they were away was reconnected whenever their client loaded the world for longer
  than the check's grace. Self-tests `retiring-body-aboard` and `removed-body-aboard`, rig
  `Test/retiring_body_scenario.py`.
- A unit with the living body of a connected player aboard is in use, whatever the players' places say (SE-3019).
  Connected means a session at the Gateway, loading or world-ready; the body's row names the unit as its carrier. A
  node reports a player's place only once the client controls the body, seconds after it is world-ready, so a pilot
  who rejoined aboard was near nothing for placement until then. Such a unit is not unloaded and does not count as
  idle, and its pending idle unload is withdrawn. On a retiring node it is granted to the drain's receiver, pending
  unload or not. While its client still loads (next rule) or the drain has no receiver, it stays, and a pending
  unload is withdrawn instead, so the owner does not park it under the client. An administrator's unload on a node
  that stays is left alone. Seen twice on a two-region test cluster: a ship was ordered to unload in the second its
  pilot was world-ready on a retiring node, and the node closed with the session before the park ended; and an
  unload ordered just before the pilot rejoined ran to its end 2.5 minutes after the join.
  Self-test `unload-session-aboard`, rig `Test/rotation_aboard_scenario.py --player rejoin-loading`,
  `--player rejoin-early` and `--player rejoin-granted` (SE-3436).
- A unit with a player seated in it is granted like any other, and the player goes with it. One with only a
  logged-off player's body aboard unloads, the body with it.
- A unit a player comes back to is held (SE-2943, `unit.joinHoldSeconds`): its row names the player's living body
  aboard, the player has no fresh place, and its client has a session (joining) or ended one within the hold
  (reconnecting, away). Such a unit is not unloaded for idleness and not granted away; an offline one loads on the
  node a join would load it on, ahead of every other load (still one of the node's paced loads). A drain moves it as
  usual and a pin wins. The hold ends `unit.joinHoldSeconds` after the body's last report. Two players stood on a
  station when their node was killed (SE-2947); placement unloaded the station while their clients reconnected, and
  they joined dead. Self-test `units-held-aboard`.
- A node builds a unit's grids only once it has applied an identity list of the World Authority in this session
  (SE-2849, `GhostGrids.AwaitIdentities`, beside the wait for the voxel fence). After a full restart a node serves and
  takes its units over before the list is there. A body aboard whose owner has no identity yet is not linked to it, and
  its player got the respawn screen. The wait has no time limit; it ends early only when the unit leaves the node. A
  later loss of the World Authority does not bring it back. A unit that waited logs `waited N ms for the identities`.
  A join during the wait is held like any join whose unit is being built. Rig `P2-RESTART-IDENTITIES`.
- A unit with a connected client aboard who is still loading the world stays on its node (SE-3010): no grant (a
  nearer player, spread, a pin, a summons, a rest pair) and no unload. The Gateway sees the end of loading as the
  client's CLIENT_READY. The source can't hand a loading client over, so a flip ended its session and the client
  landed in the main menu. A grant given before the client connected is withdrawn in the next placement pass
  (SE-3436): the target may need many seconds to get its shadow ready, and a player who reconnected meanwhile lost
  the session at the flip. The owner simulates on, and the unit is granted again after the loading. The wait ends
  once the session is `CLUSTER_CLIENT_LOADING_SILENCE_SECONDS` (600) old. A
  retiring node's unit waits too, for the 5 minutes the drain waits for its units (the node stays up while a client
  loads on it, SE-1448). After that the unit leaves and a client still loading aboard is reconnected.
- A unit whose place carries a `blockedBy` (SE-2945: a plugin's offline blocker, like a running shipyard job) stays
  loaded, since the job stops while nothing simulates the unit: no unload for idleness, and no spread or region move,
  which would only interrupt it. The blocker does not tie the unit to a node. A nearby player pulls it to their node
  like any other unit, and a drain (its owner retires) or a shutdown moves or parks it, with no time limit. The job
  goes on after a flip: the final state holds the blocks' custom data and projections, where Octahedron's shipyard
  keeps the running build (its queue and slots are at the World Authority), and a plugin that keeps state in memory
  hands it over with the grid handover hooks (SE-2949). Placement logs the reason once per unit until it clears.
  Self-test `units-blocked-place`, rig `Test/flip_scenario.py --cases job-state,job-state-rotor`.
- A fast player counts for none of these until it slows down (SE-2899): one moving at `unit.fastMps` (500 m/s) or
  more, on foot or riding (a seated or standing player moves with its ship). A ship in a trade lane so wakes no unit
  along its way and pulls none to its node.
- A player who only passes takes no base along (SE-3055): one moving at `unit.passMps` (30 m/s) or more gets no unit
  that is slower than that from another node, whether anyone else is near the unit or not. The player sees and can hit
  its ghosts meanwhile. This covers stations, parked ships and ships at work near a base, whoever owns them. The player
  still loads offline units and keeps loaded ones from unloading, and gets the unit once it slows down near it. A unit
  that is as fast, like a drone beside the player's ship, goes with the player as before. A ship about to dock or hit
  something comes to that unit's node by the contact course, and so does one that flies close to it, whatever its
  heading and however small that unit is. Nothing brings a player on foot or a ship held by a pin or a summons there, so a unit still comes to those
  from as far as they fly in `unit.contactSeconds`. A retiring node's units leave it whoever is near. Without the
  contact course (`unit.contactSeconds` 0) this rule is off. On
  a live cluster, placement moved static bases 2,525 times in 7 hours, and 543 of these moves took a base back to a
  node it had left less than a minute before. Self-test `unit-placement`, rig `Test/flyover_scenario.py`.

Placement sends units away from an overloaded player's node (SE-2913, SE-2917, `unit.spread`). Only a unit the
player may reach soon has to be on the player's node: one within the player's near range, `unit.nearMeters` or the
player's speed times `unit.nearSeconds`, whichever is larger. The rest may go elsewhere, and the player's node keeps
their ghosts, so the player still sees them and can shoot them. But a move costs: a shadow stream, a flip and a load on
the receiving node. On the test cluster a shadow state took 25 to 46 ms of the receiving node's game thread and a
start 9 to 24 ms (0.3.97, `/cluster/unit-flips` and `/cluster/ghosts`), about 150 ms per move. So a unit moves away
only when all of these hold:

- the player's node is over its load budget, `unit.nodeLoadUs` (600 000 us/s): its units' measured sim load
  (`unitsLoadUs` in the node's load report). On the test cluster the player's node held sim speed 1.0 up to about 600 000 us/s, and below
  0.9 a fifth of the time above it;
- the unit has stayed beyond the near range for `unit.spreadSeconds`;
- a node takes it and stays at 85% of the budget or under;
- the unit's own load (each node reports it with the unit's place, its grids' per-member cost) over
  `unit.moveHorizonSeconds` pays for the move: `unit.moveCostUs` within a host, times `unit.moveCostOtherHost` to
  another host of the region (its ghosts answer over the network). A unit never moves to another region this way.

The cheapest route wins, then the least loaded node. Each move counts against both nodes' loads from its grant on, so
the spread stops once the player's node is back under its budget. A node measures a unit from 5 s after it started
there. A node that has nothing else to measure reports the load 0 until then, and for the first 10 s its new units count with the load they last
had, so it doesn't get the next large unit, too (SE-3363). A unit off the player's node stays where it is until the
player comes within the near range, then flips to the player's node, whatever the load: what a player may touch has to
be simulated there.

A unit that was moved for load waits a little longer before it goes back to the node that gave it away (SE-3364). The near
range of a player at 100 m/s is 1,000 m, and most who came that near only flew past: on Octahedron 14 of 32 such units came
straight back, 11 of them for a nearer player, and half of the 14 within 1.6 minutes. The unit stays on its new node while all of these hold:

- it came there within `unit.loadMoveQuietSeconds`;
- the node that gave it away would be over its budget with it, or was below `unit.keepSlowSim` too often when it was last
  measured (see "Units kept loaded with nobody near");
- every player on that node is out of reach: at least `unit.contactMeters` away, and on foot also at least
  `unit.contactSeconds` (at a speed of 10 m/s or more, so 70 m for a player who stands still). With `unit.contactSeconds` at 0 no unit waits.

Until then the player has the unit's ghost, which they see and can shoot. Tools, seats and inventories don't work on a
ghost, so a unit in reach comes to the player as before. A ship that flies at the unit is on a contact course, which goes
by its real heading and comes first. A player aboard, players who meet, a pin, a summons (a terminal or a camera used from
afar, a respawn), a unit it rests on and a retiring node still move the unit too. The Gateway logs a unit that stays once per move:
`stays on two, its player on one is 300 m and 30 s away: one gave it away for load and would be over its load budget with
it`. It forgets this when it restarts, and such units may then go back at once. Self-test `unit-load-moves`, rig
`Test/unit_sent_away_scenario.py`, model [SentAway](../Models/KeepRunning/README.md).

A unit that was loaded on a node or moved there stays for `unit.loadMoveQuietSeconds` before anything moves it for load
(SE-3358). The receiving node may have to build it again: a base of 31,468 blocks went from node to node twice within
38 s, and each node froze for 7 to 9 s. Three rules move units for load, and each keeps to this time: the spread, the
group moves below and the plan for units kept loaded for their owner. All else moves such a unit as before: a player
nearby (except back to the node that gave it away, see above), a contact course, a unit it rests on, a retiring node, a pin, a summons, the region tier and a host that runs
out of memory. The Gateway's log names a unit that waits, once per arrival. A restarted Gateway takes the units it finds
loaded for settled.

An overloaded node whose largest unit has to wait gives away others that qualify, if there are any. Each of them then
waits on its new node as well, so none is moved for load more than once in that time. If nothing else qualifies, the
node stays over its budget until the time is over. If it can't keep up, it pauses units that are kept loaded with nobody
near.

The spread never moves a player, nor what is near one. A start, a drain or the players' own logins can put players at
places far from each other on one node, and that node then stays over its budget while others have room. Placement
divides such a node by groups (SE-3293, `unit.groupMoves`). Two of its players belong to one group when a chain of
players connects them with steps of three times `unit.wakeMeters` at most. A unit belongs to the group of its nearest
player when that player is within half that distance, so no unit is in reach of two groups. Placement moves a whole
group to another node when:

- the node has been over `unit.nodeLoadUs` for `unit.spreadSeconds` and has at least two groups;
- no player of another node is within three times `unit.wakeMeters` of the group. A move would keep apart, or tear
  apart, players who are near each other;
- nothing holds the group on its node: a pin, a summons, or a client of the group still loading the world;
- no unit within a player's near range is on its way to another node or moved there within `unit.loadMoveQuietSeconds`.
  It would follow the player to the target. One that was loaded there in that time goes along: after a start all of them
  were, and their players would share a slow node. Farther away both are left out of the group, and their load isn't
  counted;
- the target stays at 85% of the budget or under with the group on it, and the group's load over
  `unit.moveHorizonSeconds` pays for the moves of its units. It is a node of the same region, and the route's cost
  counts as in the spread.

Of the groups that qualify, the one that leaves the lower maximum of the two nodes' loads moves. Its units are
summoned to the target for 120 s, so they are granted at the pace of all grants, with those that have players aboard
first. A player on foot is sent as a body alone. Until a unit has moved, its load counts on the target. Afterwards the
nearest player's rule keeps the group together. Placement starts one group move per pass, and a node that gave or took
a group takes no part in another for `unit.groupMoveQuietSeconds`. A single group over the budget stays as it is: its
players share what they are near to. When every node of the region is over its budget, or only another region has room,
no group moves. Switched off while a group is on its way, that group still arrives and no other starts. Self-test `unit-group-moves`, rigs `Test/group_move_scenario.py` and
`Test/group_crowd_scenario.py`.

Placement is paced (SE-2913). Each node has at most `unit.maxPendingMoves` grants in flight and takes as many loads
per pass, the units nearest to a player first. Granting all 214 units around a player in one pass once starved both
nodes with shadow streams and flips; the old node missed its lease and the world froze for the player. No unit goes to
a retiring node. A retiring node's unit goes to the node of a player within `unit.wakeMeters`, and to the node's drain
receiver otherwise (see "Drains"), also when its unload is already pending. A player of the retiring node near it or
aboard (SE-3019) goes along. The node closes once its units are gone, or after 5 minutes; units left on it then count as lost and the
Registry reassigns them. It also waits for the bodies on it, the body moves off it, and the sessions on it of clients
whose bodies live (`RetiringNodeHolds`, self-test `retiring-session-holds`).

Units that rest on each other end up on one node (SE-2943, `ClusterRegistry/UnitRestPlacement.cs`). A node joins
grids at rest within `unit.restJoinMeters` into one unit (see "Every grid a unit"), but only grids it simulates, so a
ship landed on a pad that another node simulates stays a unit of its own. Each owner reports its unit's world box and
each grid's box, whether every grid is at rest (`unit.restSpeedCms`, nearly no spin) and whether it holds a static
grid. Two units on different nodes, both at rest, are a pair when a grid box of one is within `unit.restJoinMeters` of
a grid box of the other, the node's own test. The unit's box, the union, only filters first: on a converted copy of
the live world, union boxes pulled up to 49 units into one load, ships parked inside a big base's box but nowhere near
its grids. A unit reported without grid boxes pairs with none. Placement grants one unit of a pair to the other's node
before any other rule. The keeper is the static one when only one of them holds a static grid, else the one whose
grid boxes hold more volume, else the lower unit id. A pair waits while a grant, unload or probe of either unit is in
flight, while the keeper's node retires, and while either node is cut off in a link-loss window, and the grant is paced
like any other. Until the pair is together, and until the node's unit pass has merged a pair on one node into one
unit, no other rule moves either unit; the merged unit then moves as one, so the ship goes with its pad or not at all.
A pair whose takeover the keeper's node refused (`GatewayRegistry.RefusedGrants`, SE-3230) binds neither unit: the
drain of a retiring node and an idle unload go ahead, and only a drain or a pin may order that takeover again before
the unit moves or `unit.refusedSeconds` are over.

Units whose players would not see each other come together the same way (SE-3020, `UnitRestPlacement.MeetPairs`).
Players aboard units of two nodes have no body on each other's node, however the units came to be split: a rotation,
a region move, two players arriving one by one. Two loaded units on different nodes of one region, neither fast, each
with a living online body aboard, are a pair when their spheres are within `unit.playersMeetMeters` (50 m, 0 turns it
off). The spheres are the ones the hop rule and the respawn's summons measure with; the grid boxes are for resting.
The keeper is chosen as for a resting pair, so a ship comes to the station's node. The units are not merged.
How it orders with the other rules:

- Resting pairs are placed first, and each unit moves at most once per pass.
- A pinned or summoned unit stays where its pin wants it and the other one comes to it. Two pinned units are left
  to their pins.
- The pair waits while the keeper's node retires (the drain moves the keeper first) and while a client aboard the
  mover still loads the world; a spare serves no unit pass, so nothing goes there.
- Only inside a region. The region tier moves a carrier with its players to another region, and this rule does not
  bring it back.
- Spread and the nearest-player rule leave both units alone in the pass that grants the mover, and afterwards they
  agree with it: each unit has a player of its own node aboard, so neither rule moves it.
- A unit with such a partner on its own node already stays. A ship between two manned stations of two nodes stays
  with the one it is with, and the players on the other station do not see its pilot.
- No unit joins a node that is over its load budget (`unit.nodeLoadUs`, with spread on). That bounds a busy base:
  every manned unit within reach of a manned keeper would otherwise end up on the keeper's node.

Units only join; nothing here parts them. A player who walks in and out of the range moves a unit once. Two piloted
ships in flight stay as they are while either is fast.

Units on a contact course come onto one node before they touch (SE-3026, `ClusterRegistry/UnitContactCourse.cs`).
Two units of different nodes are ghosts to each other: they pass through each other and can't dock, grind or weld,
and a player standing on one is not shown on the other. Two loaded units on different nodes, neither
fast, are a pair when at least one of them moves (its owner reports `unit.restSpeedCms` or more) and either

- the gap between their spheres is at most `unit.contactMeters` (50 m), whatever their headings, or
- they close in, the gap is at most their closing speed times `unit.contactSeconds` (7 s, 0 turns the rule off), and
  on straight courses their spheres come within `unit.contactMeters` plus the steering margin at the closest point
  of approach, or
- one is a ship with a player aboard at `unit.passMps` (30 m/s) or more, the other is slower than that, and the gap is
  at most 295 m (`unit.contactMeters` plus the steering margin at 7 s) and no more than the ship flies in 7 s, whatever
  its heading (SE-3055): such a ship takes no base to its node, so it goes to the base's.

The closing speed is the pair's own: the relative velocity along the line between the two centers, with no speed
assumed for the world. The owners report a speed and no heading, so placement takes a unit's heading from its last
two reported places and scales it with the reported speed, which changes no report. A wrong place (a jump drive, a
respawn) then turns the heading for a pass and never raises the speed. A unit seen for the first time, one that just
loaded or changed its node, has no heading yet and counts as flying straight at the other unit at its reported
speed, the most it can close in at; a pass later it has one.

The owner measures the speed from positions too, so one teleport reads as hundreds or thousands of m/s for a
sample. A unit that reports `unit.fastMps` (500 m/s) or more is left out for that pass, like a unit the node counts
as fast (about 1,000 m/s for two samples, SE-2899). No ship of a 360 m/s world gets there. The closing speed also
counts up to twice the world's top speed where the deployment sets `lookahead.maxSpeed` (360 for a world with
Relative Top Speed at 360 m/s), so no report pairs units farther apart than two ships at top speed.

The steering margin is for a pilot who turns toward the other unit inside the horizon. It is what a sideways
acceleration of `unit.contactSteerMps2` (10 m/s2) covers until the closest approach: 5 m times the square of the
seconds left, so 245 m at 7 s, 45 m at 3 s and 5 m at 1 s. A ship that can reach the other unit by steering that
hard is a pair as early as one flying straight at it. A harder turn shows in the heading one or two reports later,
and the pair then has less than the horizon. A ship flying past stays where it is when it misses by more than the
margin, 295 m seven seconds out; 0 counts straight courses only. Two parked units are never a pair here, with or
without players aboard: the rest rule, the players' meeting and the nearest-player rule place those.

| Closing speed | The pair forms at a gap of |
|---|---|
| under 7.1 m/s | 50 m |
| 10 m/s | 70 m |
| 20 m/s (two ships at 10 m/s head-on) | 140 m |
| 100 m/s | 700 m |
| 200 m/s | 1,400 m |
| 360 m/s (a ship at a top speed of 360 m/s flying at a station) | 2,520 m |
| 600 m/s | 4,200 m |
| 720 m/s (two ships at that top speed, head-on) | 5,040 m |

The mover is granted to the keeper's node and the units are not merged. The keeper is chosen as for a resting pair.
A moving unit reports no grid boxes, so its union box counts as its volume.
A player's ship at `unit.passMps` or more is the mover when the other unit is slower, whatever their sizes (SE-3055), or
a big ship that flies by would take the small ships parked at a base along. This doesn't count for a ship that a pin or a
summons holds on its node.

The horizon covers the time from the units crossing that gap to the mover running on the keeper's node. The owner
measures the place of every unit it simulates once a second, its heartbeat carries the places once a second and
placement runs once a second, so the grant comes up to 3 s after the crossing, 1.5 s on average. Placement has both
places however far apart the units are: `unit.wakeMeters` only decides whether a unit is loaded, and an offline
unit ahead of a ship loads on the pilot's node, with the ship. From the grant to the unit running on the new node
took 0.8 to 2.3 s in the test flights of SE-3026 and SE-3029, at closing speeds of 30 to 100 m/s, and placement allows
`unit.contactTakeoverSeconds` (2.5 s) for it. The worst case is 5.5 s, which the 4 s of the near-field benchmark
did not cover. The budget is time, so the margin of the 7 s is the same at every speed: 1.5 s in the worst case,
4 s on average. Two ships head-on at 360 m/s each are 5,040 m apart at the horizon, close 3,960 m in the worst
5.5 s and are on one node 1,080 m before their spheres touch.

A takeover that ends while the two units are inside each other tears both apart (SE-3029: a ship at 30 m/s was
ordered 69 m from a parked one of another node, the takeover ended 2.3 s later, and both ships were destroyed).
Passing through each other as ghosts harms neither. So a fast pair is ordered only when it touches after the
takeover can be over, and placement shows that from the best shape it has. Each owner reports a unit's sphere, the
box around all its grids and, while every grid is at rest, each grid's box. The boxes lie along the world's axes.
What is inside a box nobody tells placement: a hangar, a pad and an empty corner of a station's box look the same.

- The time to contact is the time until a box of one unit touches a box of the other on their present courses
  (each grid's box at rest, the union while it moves). Without boxes it is the spheres' gap over the closing speed.
- A pair waits when that time is shorter than `unit.contactTakeoverSeconds` plus the age of the older of the two
  places (the time since its report plus the 1 s between two measurements of the owner, so 3.5 to 4.5 s as a rule)
  and it closes in at `unit.contactWaitMps` (15 m/s) or faster. In the test flights a pair closing at 20 m/s ended
  in an ordinary collision and one at 30 m/s was torn apart.
- A slower pair is ordered at once, however near. A ship that is first seen inside a station's sphere after a
  respawn, a relog, a drain or a rotation and creeps toward a pad or a connector gets onto the station's node
  before it sets down, and the rest join, the players' meeting, a summons and the unit a player is aboard work as
  they did. When that takeover comes after the ship has reached the other unit's blocks, the node holds it
  (SE-3029) and the ship goes through as a ghost: nothing stops a ship at a ghost. A client flight from rest, 12 m
  from a connector at 3 m/s, ended that way twice, which is why units at rest come together before anything moves
  (see "Units at rest" below).
- A pair whose boxes overlap already is ordered too, at any speed: placement cannot tell a ship in a hangar from one
  inside a wall. The node holds or refuses a takeover while blocks touch (SE-3029).
- While a pair waits, no rule grants either unit to the other one's node: the nearest-player rule, the players'
  meeting and the rest join wait as well. A drain and a pin still move a unit. The units pass through each other as
  ghosts and come onto one node once they part or slow down.
- A pair gets there because it was seen late, a decision on the mover was made in the last 2 s, the keeper's node
  had `unit.maxPendingMoves` grants in flight, a move of either unit was under way, or a heartbeat was late. The
  first pass that sees a pair sees it up to 2 s inside the horizon, which is why the horizon is 7 s and no less.
- The Gateway logs the pair once: `unit 9992 not granted to one: on a contact course with unit 9991 (gap 16 m,
  closing 30 m/s), contact in 1.3 s is sooner than a takeover within 3.5 s; they stay on two nodes until they have
  passed or stopped`. A grant's line has the same numbers: `(gap 440 m, closing 90 m/s, horizon 7 s, contact in
  4.9 s, takeover within 3.5 s)`, with `slow enough to bump` for a slow pair that touches sooner and `may touch
  already` for boxes that overlap. A pair whose grant is in flight comes inside the takeover's time on every
  flight and is not logged: it is on its way, and nothing withdraws that grant.

The wait misses what the boxes and the present closing speed do not show, and the node's own check of a takeover
(SE-3029) is the net for it:

- a takeover that takes longer than `unit.contactTakeoverSeconds`; none has been timed at a closing speed above
  100 m/s,
- a ship that still accelerates at its target. From rest at a steady acceleration a pair formed after 1 s has 2.9 s
  left, after 3 s 4.1 s and after 7 s 5.1 s,
- a pilot who turns in harder than the steering margin allows for, or at a box his present course misses,
- blocks that are inside each other while the units' boxes overlap.

How it orders with the other rules:

- It comes after the resting pairs and the players' meeting in the same pass, the soonest contact first, and each
  unit moves at most once per pass.
- A node over its load budget (`unit.nodeLoadUs`) still takes the mover, and the grant's log line says so. Two
  ships passing through each other are worse than a slow node.
- Grants are paced as for every rule (`unit.maxPendingMoves` in flight per node). The 10 s between two decisions on
  a unit are 2 s for this rule: 10 s is longer than the horizon.
- A pinned or summoned unit never moves for a contact course. A station does not come to a pinned ship, but it comes to
  a summoned one that docks (see "A held ship docks"). A free
  unit still comes to a summoned unit and to the lobby unit. A unit an administrator pinned
  (`POST /registry/units/pin`) takes no partner at all, so a test can keep a target on another node than the ship
  flying at it. A ship summoned for a respawn stays where it is until its summons ends (`unit.summonSeconds`).
- The pair waits while a grant, unload or probe of either unit is under way, while the keeper's node retires, while
  either node is cut off in a link-loss window and while a client aboard the mover still loads the world.
- A pair of two regions comes together too, with a horizon, a takeover time and a keeper of its own (see below).
- A unit this rule moved stays with that partner while their course lasts. A ship between two stations of two nodes
  moves once, to the station on another node it reaches first, and the other station stays a ghost to it.
- No other rule grants a unit of such a pair away until `unit.contactQuietSeconds` (40 s) after their course ended.
  The nearest-player rule and spread wait; a drain, a pin and a new contact course still move the unit, and an idle
  unit still unloads. A fly-by inside the steering margin therefore moves a unit once. The Gateway keeps these pairs
  in memory, so after its restart the other rules are free at once.
- Nothing parts the units again, as with the players' meeting. After the quiet time the nearest-player rule takes
  an unmanned unit to the node of the player nearest to it, and spread may send away one that no player can reach
  soon. A manned ship stays on the node it came to: its pilot is simulated with it and is its nearest player. A
  node that a fleet flew to therefore keeps the fleet's manned ships after they leave, over its load budget too,
  until a drain, a rotation or the region tier moves them.

**Swarms.** Three or more units that fly and that contact courses link are a swarm, and it comes onto one node (SE-3476,
`ClusterRegistry/UnitSwarms.cs`). In a swarm of equal drones a unit has another partner every few seconds. When each pair
picked its keeper by itself, the drones kept changing nodes: on a live cluster one moved 14 times in 24 minutes, mostly
between two regions.

- A link lasts for `unit.contactQuietSeconds` after the course ended. A unit that stops for less than that stays in its
  swarm.
- Only a unit on a contact course with another of its swarm moves, and the move goes to the swarm's node.
- The swarm goes to the region where most players of it are, then to a node that stays in its load budget with the whole
  swarm (a node that would have to take units in only counts up to 85 % of the budget), then to the node that has most
  of it. When no node has room, the last rule decides.
- A swarm that flies at a station or at another unit that can't move comes to that one's node. It also comes to
  a parked ship that would be the keeper, unless the swarm has more players aboard. Of several parked ships on different
  nodes, the one with most players aboard decides, then the biggest, and the others come to the swarm.
- A player's ship at `unit.passMps` or more that flies past slower units takes none of them along (SE-3055). While it is
  in their swarm, only the slower units decide on the node, without its players and escorts, and a parked ship keeps its
  node. A ship that is held on its node (a pin, a summons) is no such ship.
- The other rules leave a swarm alone that this rule moved. When its node is over the load budget and another node of the
  region has room for all of it, spread may move a unit, and the rest follows.
- Two units alone go by the rule above, and so does a unit of a swarm on a course with one that keeps its node. A swarm
  between two stations of two nodes therefore still changes nodes.
- `unit.contactSwarm` = false turns this off. The grant's log line ends with `a swarm of 24 units comes together on
  node-2`.

Self-tests `contact-swarm` and `contact-swarm-passing`, model [ContactSwarm](../Models/ContactSwarm/README.md), rig
`Test/unit_contact_scenario.py --cases swarm`.

**Units at rest.** A ship that is parked next to a unit of another node needs no contact course to get into it.
From 12 m away a small ship is at a connector 2 to 4 s after its pilot touches the controls, and the order needs the
ship's first report, a heartbeat, a pass and the takeover: up to 5.3 s. So units at rest come together before
anything moves (`UnitContactCourse.Parked`):

- A crewed ship is a unit without a static grid that a player of its node is aboard (seated or standing on it), or
  beside: on foot within `unit.contactMeters` of its grid boxes. It may fly off at any moment. A station goes
  nowhere, so a player standing on a station makes nothing crewed. Players are the online bodies the nodes report,
  bots included: a trader bot docks like a pilot.
- A crewed ship at rest and every loaded unit at rest within `unit.contactMeters` of it belong on one node. The gap
  counts between the nearest grid boxes of the two, as for the rest join, and between the spheres only where an
  owner reports no boxes: the sphere around a long station holds far more than the station (SE-2944).
- In a region such links chain. All units linked to each other are a group, and each of them comes to the node of
  the group's keeper, the first by the rest rule's rank (static, then volume, then the lower id). A ship parked
  between two stations of two nodes brings the smaller station to the bigger one's node and can dock at either. The
  rank orders units one by one, so a group has one keeper whoever joins it and no unit goes back and forth. A player
  on foot at a unit that moved follows it by the bodies' hop rule (`character.hopMeters`).
- A pair at rest never waits for a takeover's time, and is ordered again 10 s after the last decision on its mover,
  not 2 s: a takeover the node refuses (see below) would be ordered every 2 s otherwise.
- The grant's log line: `unit 9902 granted to one at 2: parked 12 m from unit 9901 on one: a ship in their contact
  range has a player aboard or beside it`.
- A summoned ship at rest waits for the end of its hold (`unit.summonSeconds`, 90 s after the last summons) before it
  comes to a unit of another node; when it moves at the unit, the unit comes to it (see "A held ship docks"). The hold
  keeps a respawn's room, or a unit used from afar, on the node that needs it, and
  that can be for another player than the one aboard. Few players meet it: a respawn takes the units within
  `unit.respawnNeighborMeters` along, a station too, so the pair is on one node from the start. Left are a station that
  is pinned, a ship flown to another node's station within the hold, and a ship used from afar, whose hold is renewed
  every 30 s. Until the hold ends the two are ghosts to each other: they pass through each other and can't dock,
  grind or weld.
- `unit.contactAtRest` = false turns this part off alone; the contact course goes on. `unit.contactSeconds` = 0
  turns it off with the whole rule.

**A held ship docks.** A player who steers a ship by remote control has it on their own node: the pull summons it there,
and the node renews the hold every 30 s until the control ends. The same happens to a ship whose terminal or camera
somebody else has open while its pilot docks. Such a ship can't come to a station of another node, and the player on
the station keeps that one where it is, so the two stayed ghosts to each other. Now the station, or whatever unit it is,
comes to the held ship (`unit.contactHeld`; false turns it off):

- The held ship has to approach it: spheres within `unit.contactMeters`, closing in, slower than
  `unit.contactWaitMps`. A ship that flies past fast, leaves or rests brings nothing over. A held ship at rest within
  `unit.restJoinMeters` does, by the rest join.
- The other unit stays when it is pinned or summoned itself, when another held unit on its own node is on a contact
  course with it, when the two nodes are in two regions, and when its load would take the held ship's node over
  `unit.nodeLoadUs`. The ship then passes through a ghost until its hold ends.
- It stays with the held ship while the two are within `unit.contactMeters` of each other, moving or not, and for
  `unit.contactQuietSeconds` after that.
- It comes to a held ship at most once in `unit.contactHeldSeconds` (120 s), whoever holds the ship. A drone that hovers
  at a base moves it once. Without the limit two drones from two nodes, taking turns, could move it every few seconds.
- Players aboard and beside the unit go with it, as in any other move. The ship can't go to the station's node instead:
  the control ends when the ship leaves the node of the player who steers it, and the next take pulls it back.

Self-test `contact-course-held`. Rig: `Test/unit_contact_scenario.py --cases remote`.

What it does to load. Units come to the keeper's node that would come there anyway at their first movement inside
the contact range (the contact course ignores the load budget), only sooner: a busy station gets its crewed
visitors when they appear (a login, a respawn, a wake) and not when they lift off. A parked ship nobody is at pulls
nothing and is pulled only by a crewed neighbor within 50 m of its boxes. There is no cap on a group. Grants are
paced by `unit.maxPendingMoves`, and an overloaded keeper node takes the movers with the same log note as for a
contact course. A crewed ship that never moves is the one case that adds load: it would have stayed on its own node.
The players' meeting keeps manned units off a node over its budget; that bound has held only for ships that never
move in the contact range since the contact course came, and it no longer holds for a crewed ship parked there.

What it does not cover. A ship nobody is aboard or beside that starts by itself (an autopilot, a programmable
block, a remote control from far away) is seen at its first movement, as before: the nodes do not report which
units can do that. So is a pilot who boards from more than `unit.contactMeters` away and lifts off within the 2 to
4 s the join takes.

When the takeover still comes late, the node decides (SE-3029), and placement only asks again:

- The target holds the takeover while the unit would start inside one of its grids, and the owner gives the grant
  back after `flip.attempts` announcements. Placement orders the pair again at the first pass that sees it without
  a grant. Between the give-back and the next announcement lie a heartbeat, a pass, the grant's delivery and the
  shadow's first state: 2 to 4 s in which the units may part unseen. The test flight was taken over 93 m behind the
  station for that reason. A standing order belongs to the flip: the owner would have to keep announcing while the
  target answers "overlap".
- A ship that stops inside a ghost is at rest, and its boxes overlap the other unit's, so the rest join orders it
  every 10 s. At rest the shapes of the blocks decide. Blocks that only share cells or touch are taken over where
  they are. A ship that is deeper in is refused and slides out (see "The way out" in "The flip"); one that can't get
  out stays on two nodes, ordered again after `unit.refusedSeconds`, until its pilot backs out.

Two units on nodes of two regions are a pair by the same conditions (0.3.86 simulated two ships at one place on one
node whatever their players' regions). Three things differ:

- The takeover crosses the region link. Placement allows `unit.contactRegionTakeoverSeconds` (3.5 s) for it and
  looks `unit.contactRegionSeconds` (10 s) ahead, so such a pair forms at a gap of 100 m at 10 m/s, 1,000 m at
  100 m/s, 3,600 m at 360 m/s and 7,200 m at 720 m/s. Over a link of 220 ms round trip three takeovers of a
  21-block ship took 1.7 to 2.1 s from the grant: 1.1 to 1.5 s until the target held the shadow and 0.6 to 0.7 s
  from there to the simulated unit. The 3.5 s are the worst takeover measured in a region (2.3 s) plus four trips
  over such a link (the grant, the stream's start, the announcement and its ack, the end marker), rounded up. With
  the block count grow the first state, which is a snapshot of every block that crosses the link and is applied on
  the game thread in one piece, and the start, which puts every block back into the physics world and compiles the
  unit's scripts again; the announcement's lead and the round trips do not. No large ship and no loaded node has
  been timed across a link.
- The takeover wait counts with the 3.5 s, plus the age of the places (1.2 to 2.2 s). A pair first seen less than
  about 5.5 s from contact that closes in at `unit.contactWaitMps` or faster passes through as ghosts; a pair of one
  region has about 4.5 s. That leaves about 4.5 s of the 10 s in which a pair can be ordered, four or five passes.
  The first default of 5 s left 3 s. A takeover that outlasts the 3.5 s is held by the node (SE-3029), so the price
  of a default that is too short is a pass through, the same as for one that is too long.
- The mover's players play across the region link from then on, like every player whose body is in another region:
  one more round trip of the link on everything they do, and the cross-region notice in chat. So the players choose
  the keeper. A station stays. Else the unit with more connected players aboard keeps (bots count for nothing),
  else the keeper of a resting pair. Like the rest rule this ranks units one by one, so three resting units near each
  other end on the node of the same one. Three that fly are a swarm (see above). The grant's log line
  ends with `a region move, home<-eu`.
- The region tier takes the mover home (see "Region tier"). The contact move counts as a region move there, so the
  mover stays for the tier's 600 s at least, and for as long as it is within `unit.contactMeters` of a unit that a
  player of the other region is at. A unit without a player aboard has no home: it follows its nearest player, as
  every unit does.

Units at rest of two regions come together pair by pair, without groups: the crewed ship and a unit within
`unit.contactMeters` of it, with the keeper of a pair of two regions, and only where a player who stays is at that
keeper (aboard it or within `unit.contactMeters` of it, and no bot). That is the region tier's own test for leaving
a carrier where it is. From any other unit the tier would take the ship home after its 600 s and the pair would
bring it back, for as long as the ship is parked there. A unit with no player of its own node near follows its
nearest player across regions, unless it stays home. One that a player of its node keeps from 50 to 500 m away stays a ghost to
the parked ship until the ship moves, and is then a pair on a contact course.

`unit.contactRegionSeconds` = 0 turns this part off alone: units of two regions stay ghosts to each other, at rest
too, and the region tier waits for no unit beside a carrier. The players' meeting still joins units of one region
only.

An offline unit keeps its boxes and rest flags from its parked save (`Box`, `GridBoxes`, `AtRest`, `Static` on the
unit row; the grid boxes travel after the save's profiles, so a unit of many grids fits). When placement loads an
offline unit, it loads the offline units it rests on directly onto the same node first, and the offline units resting
directly on it after it, in the same pass, past the node's load cap if need be. A ship then never loads a pass ahead
of its pad. Only direct neighbors come along, by grid boxes, and at most `unit.restPullMax` of them, the nearest; a
load that leaves some behind logs a line naming the unit and how many. A station's sphere overlaps dozens of units,
and loading all of them with it was the sim speed problem of SE-2913 (173 units around one Moon station). A row without
grid boxes, from before this, pulls in nothing.

A unit loads without waking resting physics (SE-2898, `unit.keepAsleep`). Havok adds every body awake, and an awake
body wakes every sleeping body it touches, so each load near a field of resting grids woke the whole field. Now the
node puts the unit's grids that were saved at rest to sleep right after the add, and once more two frames later if they
are still at rest. It does the same for neighbors within 100 m that slept before the add and are awake but at rest two
frames after it. A body that moves by then was woken by something real and stays awake. So does every resting body in touch with a
moving one (SE-3029, `Shared/Cluster/RestIslands.cs`): Havok puts to sleep all that is connected to a body, and a ship that was
taken over at speed 0.2 m from a resting station stood still. Bodies count as in touch when their boxes are within
0.5 m, from one to the next. Each load logs
`unit_keep_asleep` ten frames later (`leftAwake2`: resting bodies left awake for that), with the knob off too. `GET /cluster/ghosts` counts the neighbors still awake then
as `unitNeighborsWoken`. Rig: `Test/keep_asleep_scenario.py`.

A Havok island can hold two bodies that have nothing to do with each other (the game's `MinDesiredIslandSize` is 2), and
`HkWorld.DeactivateSimulationIslandRigidBodies` stops the first of them, whichever body it was called for. So a takeover of a
parked ship stopped a ship flying 500 m away. `ClusterControlServer.SleepIsland` calls Havok's sleep of a single body,
which splits the island first. A body that moved and fell asleep all the same gets its speed back in the same frame.
Rig: `Test/far_sleep_scenario.py`.

A test can pin a unit to a node (SE-2913): `POST /registry/units/pin?unit=&node=`, or `?x=&y=&z=&node=` for the unit
nearest to a point (a GPS of the target). Placement then loads or grants the unit to that node and never moves or
unloads it, so a player can shoot at a ghost of a grid another node simulates. An empty `node=` unpins it. Pins live in
the Gateway's memory only and are gone after its restart. Rig: `Test/flip_scenario.py --cases placement-pin`.

Each decision is a placement action of the GhostFlip model (RegLoad, RegGrant, RegWithdraw, RegUnload, RegKeep), which the
model lets placement take at any time; the Registry's guards keep the unit safe whatever placement decides. The rule
itself is `DirectGateway.DecideUnit`, checked by the Registry self-test section `unit-placement`.

## Converting a world

A world converts once, on a stopped cluster: SE-2882 wrote unit format 1 (grid groups without a pilot), SE-2944 unit
format 2, which leaves no partition. This build runs only format 2, and still reads a world in format 0 or 1 to
convert it. A registry in format 0 or 1 that still holds partition rows, partition saves or offline partitions refuses
to start, with a message that names the three steps below; one that holds none of them (a new, empty registry) starts
as format 2. Back up the run root first; the conversion changes `registry.db` in place.

```
dotnet registry/ClusterRegistry.dll --convert-units plan RUN_ROOT/gateway-registry plan.json
dotnet tools/MagnetarWorld/MagnetarWorld.dll to-units plan.json out --dry-run   # counts only
dotnet tools/MagnetarWorld/MagnetarWorld.dll to-units plan.json out
dotnet registry/ClusterRegistry.dll --convert-units apply RUN_ROOT/gateway-registry out
```

- `plan` needs a clean shutdown. It lists the current save of every partition of the old world (the shutdown's
  manifest and the offline partitions' Finals). When the registry already has units (format 1, or units made at
  runtime) it also writes their auto-saves to `plan.json.units.jsonl`, next to the plan.
- `to-units` reads each save (checking its checksum against the catalogue) and splits it into physical groups
  (mechanical, connector and landing gear links). Every group with a grid becomes a unit, seated pilots included: a
  pilot, also in a cryo chamber or a bed, stays in its cockpit's builder. The unit id is the group's lowest grid id.
  The other entities of a save follow the runtime unit pass (SE-2939):
  - a living character follows SE-2940's carrier rule: it is aboard a unit when it sits in one of the unit's seats
    (it stays in the cockpit's builder) or stands inside one of its grids' boxes grown by 3 m. Any other body is
    alone and is no unit's member (SE-2940): when a client's character home or row names it, its builder is kept for
    that client's row; otherwise no client can claim it and it is dropped, counted;
  - the physical groups (docks) are joined where two grids are both at rest (static, or under `unit.restSpeedCms`
    and 0.05 rad/s by their saved velocities) and their world boxes are within `unit.restJoinMeters` of each other,
    as SE-2939's `UnitRegroupPlanner.RestLinked` does at runtime: a ship landed on a pad without a lock is in the
    pad's unit, so neither loads without the other. A unit's id is its lowest grid's id; a format 1 unit takes in the
    groups resting on it, and two format 1 units are left for the runtime pass to merge;
  - floating objects and bags ride the unit with the nearest sphere center when they are within its sphere plus
    `unit.looseMeters` (SE-2939's `UnitRegroupPlanner.Ride`). Further out a bag still rides it, and the converter writes
    its position to the unit's far riders (`UnitRiders`), while a floating object is dropped, counted: at runtime its
    node would hold it unsaved. The game saves no dead body (death clears the character's Save flag);
  - meteors and missiles are dropped;
  - a block safe zone's entity rides the unit of its block;
  - any other type is a problem, so nothing is dropped silently.

  A unit's body is gzip of the entity stream, its grids first, then what rides with it, and its `Grids` count is every
  entity of the body. A format 1 unit that gains loose entities is written again whole. An offline Final's profiles
  are split per unit by each profile's members, so the unit's first load credits the offline interval. `units.jsonl`
  holds the units (id, sphere, body, profiles, respawn points, far riders, and for SE-2943 the world box of its grids,
  each grid's box, whether all were saved at rest and whether one is static), `boxes.jsonl` the same boxes and flags
  for each format 1 unit it left as it was, `characters.jsonl` every living body (entity,
  identity, and its unit when seated or aboard, or a lone body's builder and save time), and
  `result.json` the counts. A dry run writes only `result.json`. The source saves are only read.
- `apply` adds the units as offline rows with their auto-saves and profiles, with the respawn points the offline
  partitions captured and the boxes and rest flags placement pairs resting units by (`Box`, `GridBoxes`, `AtRest`,
  `Static`; a format 1 unit gets them too), and writes each grid unit's ledger (block-limit usage, safe zones, antennas, grid spheres) from
  what the offline rows knew of its grids. It also writes the grid list of each unit it adds or extends (SE-2945, see
  "Units only") when the offline rows or the format 1 unit's list know every grid of it, so the parked ships are listed
  at once; a unit with a grid of a partition that was online at the stop gets none, and the nodes' backfill reads it
  from its save. The character unit rows are written anew, for every client with a
  character home or a row a running build reported (that one names the newer body): a client whose body was found
  gets a row whose carrier is the unit the body sits in or stands on, and a body alone gets carrier 0 and its builder
  in `CharacterSaves`. Since SE-2940 no partition holds a body, so the plan also hands to-units the bodies alone the
  Registry already saved; they take the same rule, and one standing on a unit goes into it. A body only a format 1
  unit's save holds keeps its row. A client whose body is in no save gets no row, so its client joins as before (the node restores a
  parked body, or the player respawns). Then it removes every partition: the rows go, every catalogued partition save
  moves to the archive with a stamp (the files stay on disk; nothing deletes them), and the offline rows, the client
  routes and the shutdown manifests' entries are cleared, so the next start is warm with no partition to load. The
  character homes go too: each names the partition its body was in. A unit's respawn points name the unit, not the
  partition they were captured in. It turns `unit.placement` on and stamps the registry unit format 2. The world
  folder's `catalog-seed.json` stays; no node reads it. A registry in a newer format than the build knows is refused
  at start, and a format 2 one isn't converted again: on it, the
  plan answers "already converted: nothing to do" with a plan of no saves, to-units passes that on and apply of its
  output changes nothing, so a deploy hook can run the three steps on every update. Apply of any other output to it is
  refused. A plan that fails prints its reason and writes it into the plan file's `problems`.
- `cleanup` deletes the partition save files the conversion archived. Nothing else does: archive retention went with
  the partitions (SE-2946), so without it the whole pre-conversion world stays on every host for good.
  `--convert-units cleanup REGISTRY_DIR LIST_JSON [--min-hours H] [--delete]` lists every `P-…/g…-s….mps` file the
  archived save rows still name. An eligible list also identifies the local deployment in `cleanupRoot`.
  The deploy hook checks that root against the active deployment and removes each region's archived saves
  before calling the Registry with `--delete`. An interrupted cleanup can retry. The Registry removes the
  remaining local files and empty partition folders and records the cleanup in `UnitConversion`.
  Only the node save directories beside `gateway/registry` (Quasar) or `gateway-registry` (CLI) qualify.
  Restored archive paths to other deployments are ignored. A symbolic link from the deployment's run root down blocks
  the cleanup; the folders above it may be links. The hook treats the cleanup as best effort: it checks every host
  before the first delete, and a failure prints a warning, leaves the files for the next update and lets this one go on.
  The Registry answers "not yet" (exit 0, an empty list) until the converted cluster has run and
  stopped cleanly since apply and `H` hours have passed (24 by default). That is the rollback window: the run that
  converts never deletes a file, so a rollback in that run, or from the Quasar backup taken before the conversion,
  still has the world. A deploy hook calls it at the start of every later update.

The live Octahedron backup of 2026-12-20 03:12Z (2728 partition saves) converted with 0 problems into 4220 units
holding all 5491 grids: 4781 physical groups, of which 561 rest links joined grids into 194 units. 73 bodies were
seated, 4 aboard and 4 alone. 239 floating objects and bags rode their nearest unit, 40 of the bags as far riders; 769
floating objects more than 1 km out were dropped. 2915 offline profiles and 4220 ledgers were placed. 81 of the 437
character homes had a body and became character unit rows; the other 356 had none in any save (the Octahedron plugin
removes parked bodies, or the home's partition was retired). By grid boxes, a load would pull in at most 1 resting
neighbor (2 units have one). All 4220 unit rows got their grid boxes (3984 at rest, 940 static). Plan, to-units and
apply took 17, 51 and 29 seconds; to-units peaked at 3.7 GB and `registry.db` grew from 1.3 to 1.9 GB.

### A fresh world

A new world starts on units too (SE-2946). `MagnetarWorld to-split VANILLA SPLIT` writes the split world and, in
`SPLIT/units-seed/`, its units in the layout `to-units` writes: it runs `to-units --split SPLIT SPLIT/units-seed`,
which takes the plan from the split's own seed (`catalog-seed.json` and its saves) instead of a Registry plan, and
keeps every body alone that has an identity, since no client has a home yet. Then

```
dotnet registry/ClusterRegistry.dll --convert-units apply --fresh REGISTRY_DIR SPLIT/units-seed
```

creates the registry of the new cluster through the same steps as `apply`, in unit format 2 with `unit.placement` on.
It refuses a registry that holds anything and writes no wall-clock time, so the same seed gives the same
`registry.db`. The cluster CLI's `fresh` (`Cli/cluster.py` `seed_registry`, see ClusterCLI.md) and the managed
deployment's world conversion (`Cli/managed_deployment.py` `fresh_registry`, see ManagedDeployment.md) run it before
the Gateway first starts. A split made by a build from before SE-2946 has no `units-seed/`, and both refuse it.

Rig: `Test/units_fresh_world_scenario.py` (P2-UNIT-FRESH) starts the example world fresh, has a client paste a grid,
checks that it becomes a unit, then stops the cluster cleanly and starts it again: the start is warm and the grid is
back on one node, in its unit.

## Every grid a unit

With `unit.lifecycle` on (SE-2939) a node gives every grid that appears on it a unit, whatever made the grid: built,
pasted, a projection welded, split off, an NPC or encounter spawn, a drop container, a respawn pod, a ship taken from
storage, a lobby station made from a blueprint (SE-2945, [Lobby](Gateway/Lobby.md)). `Models/GhostFlip/UnitLifecycle.tla`
checks the rules below (README, "UnitLifecycle").

1. A grid added to the scene that is no ghost and no unit's grid is marked new. Grids a node builds from a unit's copy (resume, flip start, thaw) are not new.
2. Once every `unit.lifecycleMs` the node's unit pass looks at the grids of the units it holds (owned at the row's
   epoch, simulated, no flip or park on the way), the new grids, and everything docked to them. Each connected group
   (`MyCubeGridGroups.Static.Physical`) belongs to the unit whose root grid is in it. When there are several, the
   lowest id wins and the others end: a merge, by connector, merge block, landing gear, rotor or piston. A group with
   no root gets a new unit named after its lowest grid: a new grid or a split. A held unit with no grid left ends.

   A grid resting on another one belongs to the same group, lock or no lock, so a ship landed on a pad is saved,
   loaded and flipped with the pad, and the pad is there before the ship gets physics. Two grids are linked when
   both are at rest (under `unit.restSpeedCms`) and their boxes are within `unit.restJoinMeters`. Grids already in
   one unit stay linked within `unit.restLeaveMeters`, so a ship lifting off or a rover rolling across the pad
   doesn't flap, and a unit loaded from its save stays whole. A grid passing by without stopping never joins. A
   grid kept outside the units nearby (the lobby station) is left out.
3. The pass sends all of it to the Registry as one request (`POST /registry/units/regroup`), with the auto-save of
   every unit it creates or changes, taken on the game thread. The Registry applies the whole request or none of it.
   It refuses a part whose row is not the node's at that epoch, is offline, or has a grant or probe pending. A
   repeated request with the same saves is answered as before. A part whose unit already has a newer save (a final
   save of the old grouping at a clean stop) refuses the whole request, and the node plans again from what it holds.
   Every committed regroup records its lineage: for each unit it created, changed or ended, the regroup's stamp
   and the units whose grids the unit's save now holds, with their stamps (`GET /registry/units/lineage`). An import
   of host save copies follows it through merges and splits. Entries are kept 30 days. The unit's newest entry is
   also on its save (`UnitSave.Lineage`), and every later save carries it on, so the host copies hold it: an
   import from a restored backup reads the regroups the backup missed from the copies themselves.
4. A pending grant on a unit the pass would change is given back first. A unit that is docked to grids it doesn't
   count, or whose root grid is gone, doesn't flip until a pass has regrouped it.
5. An ended row leaves a tombstone (`UnitsEnded`) with the next epoch, so a later row for the same id never reuses
   an epoch. A save of an ended unit is answered 410 and dropped.
6. The end guard (SE-2943): the Registry refuses an end that is no merge (no part names the unit in its `from`)
   while the unit's newest save was written by another node or at an older epoch. The node got the unit by a flip
   or a load and never saved it, so it never held a confirmed state of it. The whole request is refused, and the
   unit goes offline from that save, at its last reported place; the node hears that nobody owns it and plans
   again without it. In the rig a flip target's stale reconcile role closed a ship it had just started, and its
   pass reported the ship ended while the source's final save was the only copy.

   A real end in that window (after the flip or load, before the new owner's first auto-save, about 5 s) has to go
   through, or the ship comes back from the save: a ship stored into the Hangar right after it loaded existed twice
   (SE-2994). So the node tells the two apart. It records every close of a unit's grid that the cluster did not
   make itself: the cluster's own closes (park, flip, reconcile, a ghost replaced) run inside `ClusterCloseScope`,
   any other close is the game's or a plugin's (a grinder, a delete, trash removal, a merge block, a Hangar store,
   a ship destroyed). When the game closed every grid the node counted in an ended unit, the pass sends that end
   with `closed: true` and the guard takes it. An end without it is refused as before, also when only some of the
   unit's grids were closed by the game. A grid added with the same id (a restore) clears its record.

   The other failure is a ship lost for good, so three things keep `closed` narrow. A unit that lost a counted grid
   with no close by the game (the cluster closed it, or its builder made no grid at a load) is marked on the node
   (`LostUnseen`) and never sends `closed` at that epoch, also after the heartbeat's reconcile rewrote its labels
   without that grid; a save of the unit that the Registry took clears the mark. A ghost or shadow closing is not
   recorded, and a ghost dropped by its lease closes inside `ClusterCloseScope`. A load clears the records of the
   ids it builds.

   The game also closes a grid it throws out of the physics world (`HavokWorld_EntityLeftWorld`), which a bad pose
   right after a load can cause, and the node cannot tell that from a delete. So when a `closed` end passes the
   guard, the Registry keeps the unit's last save aside for `unit.endedSaveKeepHours` (24) and logs the unit, the
   node, the grid ids and the save's stamp. `POST /registry/units/restore?unit=` puts the unit back as an offline
   row from that save, and placement loads it near the next player. That is for an operator who knows the ship
   was lost: a ship its owner deleted or stored into the Hangar would exist twice.

Rules the model found:

- A node ends only units it held at this epoch. A unit just reassigned to it after a node loss has no grids on it
  yet, and ending it would lose the saved grids.
- A node never resumes a unit it already holds at this epoch. Otherwise a unit whose root grid was closed came back
  from its auto-save before the pass ended it.
- A node that doesn't own a unit closes the unit's root grid only while it counts that grid in the unit or in none
  (SE-2965). After a merge the ended unit's root grid is still simulated, as a grid of the unit that took it. A
  reconcile queued for the ended unit before the merge ran after it, found no state, which reads as a ghost, and
  closed the docked ship.
- Splitting a unit and saving the new unit later loses a grid, or duplicates it, if the node crashes in between.
  That's why the saves travel with the regroup.

Loose entities ride units (`UnitRegroupPlanner.Ride`). Each pass, the nearest unit the node simulates adopts:

- every floating object, inventory bag and loot bag of a destroyed container within `unit.looseMeters` of the unit's
  sphere;
- beyond that, inventory bags (a dead player's items) at any distance.

The bags outside the unit's sphere are its far riders, also those within `unit.looseMeters` (SE-3227). Their positions go
to the Registry (`POST /registry/units/riders`, read with `GET /registry/units/riders`), so the voxel reset can keep clear
of them while the unit is online or offline.

An adopted entity is saved with the unit's grids, parked with it and built back on resume and thaw. In a flip it goes
along (`flip.carryLoose`, see "Keeping the client's view"). A floating object beyond `unit.looseMeters`, and anything on
a node that simulates no unit, is held by that node and not saved: a restart or a node loss drops it, as the game's own
floating object cleanup would. Meteors and missiles are gone in seconds and are never saved.

A logged-off player's body rides only the unit it stands on: inside one of the unit's grid boxes grown by 3 m, the
same rule as SE-2940's `CharacterUnits.CarrierOf`. A flip takes exactly those bodies along, and the Registry names that
unit as their carrier. Any other body is a body alone with its own save
([SE-2940](https://tasks.cometworks.se/tasks/SE-2940)). A seated pilot is in its cockpit's builder already.

A unit built from a copy (its auto-save, or the stopped or parked state) gets these clean-ups: a pilot whose body is
already on the node leaves the seat (a logged-off pilot has no live body and stays seated); a seat's stray character
goes; and a grid that is now counted in another unit on the node is left out.

Placement reads the load of a node's units: the node's load report (`GET /cluster/partitions`, the name kept for
older Registries) carries `unitsLoadUs`, and each unit grid gets its per-grid cost (`MemberCostUs`). A unit that just
started here has the load 0, which means unknown, for 5 seconds: a ghost keeps the counter from when its unit was
simulated on the node before, and the start itself has one-off updates. Self-test: `load-after-start`.

Every resume waits until the node has applied the voxel edits near the copy it builds from: the auto-save, or the
shadow when the source is gone. The asteroids around it are made first, as at a flip, except for a static grid with no
body or loose item in its save: the game makes none around that. There is no time limit, because a unit built too early
sits inside rock that is gone elsewhere. The wait blocks no other unit, and the node logs `ERROR: voxel_recovery_fence
unit=...` with the storages it lacks, every 10 s in the first minute and then every 5 minutes. Setting `voxel.fenceSeconds` to 0 also
releases units that already wait, into uncut rock, which can destroy them. So while the World Authority is silent, a unit near any voxel map does not resume from its auto-save
or its shadow: the units of a node that dies meanwhile stay away until it answers. A node that closes while a unit
still waits saves the copy the unit was to be built from as its final state and doesn't wait for it.
A unit that ran on this node until its copy was taken (stopped for a flip, or parked) has the edits it
ran with here and goes on at once, unless an asteroid around it has appeared since and is being replayed.

## Units only

The cluster runs on units only (SE-2946). A grid is a unit's, a character is a character unit, and the Registry keeps
no partition: no partition ownership, saves, handovers, splits and merges, offline partitions or partition balancer.
The Gateway's unit control loop runs every second (`DirectGateway.UnitControl.cs`): it reads the nodes' load reports,
drains retiring nodes, places units, then runs the region tier. A new world starts on units (see "A fresh world"),
and an old one is converted once (see "Converting a world"). The partition runtime knobs are retired: an update that
still sets one is applied without it (`ClusterConfig.Retired`).

During a rolling update the Gateway swaps first, so a new Registry answers older nodes' partition routes with empty
answers (GatewayAPI.md, "Kept for nodes before SE-2946"). The lobby station is a unit too (SE-2945): a created one
gets its unit from the unit pass, and a grid outside the units that a lobby request finds is handed to the unit pass
as a new grid.

### Units kept loaded with nobody near

A player's drones and bases run on, and answer script messages and remote control, while nobody is near them (SE-3262).
On every placement pass the Registry plans which units load or stay loaded for that (`UnitKeeper`):

- A unit qualifies when one of its grids has power, one has a working programmable block, remote control, antenna or laser
  antenna, and a player who is connected is among the big owners. NPCs and the bots of `cleanup.botSteamIds` don't
  count. Docked ships and subgrids are one unit. A loaded unit's node reports the owners and the grids' names with
  the unit's place (`Keep`); for an offline one they are in its grid rows, from the park report or read from its save.
- They start gradually, `unit.keepStepUnits` per node and `unit.keepStepSeconds`, in their own region first, on the
  least loaded node. A node takes one while it stays within `unit.keepStartShare` of `unit.nodeLoadUs` with it, was below `unit.keepSlowSim`
  for at most `unit.keepSteadyShare` of the last `unit.keepWindowSeconds`, and its host has `unit.keepStartFreeMb` of free
  memory. After a Gateway restart nothing starts before the nodes were watched for half of that window.
- A node over `unit.nodeLoadUs` for `unit.spreadSeconds` moves them to nodes with room. Without any they stay, as long as
  the node keeps up.
- A unit stays on a node for at least `unit.loadMoveQuietSeconds` before it moves on, and for `unit.spreadSeconds` before
  a slow node pauses it, unless the host runs out of memory. A node over its budget that keeps up gives away higher ones
  past a unit that still has to stay. Building a large unit's grids
  counts as load on its new node: 2 to 5 times the budget, which the report's 10 s average shows for up to half a minute.
  Without the two waits a base of 9,463 blocks went through five nodes in 77 s (SE-3335).
- A node below `unit.keepSlowSim` for more than `unit.keepSlowShare` of the window moves or pauses `unit.keepStepUnits` of
  them. It then measures anew for a fifth of the window before the next ones. A host with less than
  `unit.keepStopFreeMb` of free memory does the same without that wait.
- A paused unit follows the normal rule and unloads. It stays paused for `unit.keepCooldownSeconds`, twice as long after
  each further pause, up to eight times. So a node that can't carry a unit gets it back less and less often. Each pause is
  a line in the Gateway's log: `Keep loaded: unit ... of ... is paused for 600 s or more: node-2 was below ...`.
- At most `unit.keepPerPlayer` units of a player and `unit.keepPerHost` on the nodes of a host; 0 in either turns
  it off. What is over a lowered limit unloads.
- Units with a word in a grid's name (`unit.keepWord`, or the player's own, `POST /registry/units/kept`) start first and
  pause last. Next come those with a working programmable block or remote control, last those with only an antenna. When no
  node has room for one, a unit of a later group makes way. That is a pause like any other, with its cooldown, and it counts
  as a step of the node. A unit that started within `unit.keepCooldownSeconds` doesn't have to make way, so renaming grids
  can't make units go on and off.
- A unit that stays home (`unit.stayHome`) runs in the home region only.
- The plan leaves a unit alone while a player is near or aboard, and while a pin, a summons, a grant or a change to the unit
  holds it. A retiring node's units go to the drain's receiver like its others (see "Drains"). A group move (SE-3293)
  takes the units around its players along; the plan counts them on the new node in the same pass.

`GET /registry/units/kept?owner=` tells a player's screen the state of each grid. Model:
[KeepRunning](../Models/KeepRunning/README.md). Self-test `unit-keeper`, rig `Test/keep_running_scenario.py`.

### Drains

Rotation and scale-in drain a node to its drain receiver: the rotation's hot spare, or the node that replaces it, or
else the served node of the same region with the fewest units. A unit with a player of the retiring node aboard or
near is granted there, and the player flips with it. A unit nobody is near goes to the receiver as well
(SE-3231) and unloads there once it is idle. The retiring node used to unload it, which profiles the unit first for up to
`offline.observeSeconds` plus a minute, and the drain waited for that. These units come last, after those nearer to a
player, and share the receiver's `unit.maxPendingMoves`. The retiring node still unloads such a unit when it has no
receiver, or when the receiver refused the unit, did not take it within 60 s or is cut off. The grant drops an unload
ordered before (SE-3019); an owner that has already parked the unit gets its offer refused, thaws it and then takes the grant. A body alone (a character row with no carrier) has no unit to
ride, so the Gateway sends it: the node releases the body (`character-send`), the receiver builds it, the session
moves, and the source drops its copy. At most 4 sends run at once, and a client is retried after 10 s at the earliest.
A send that fails before the body arrives keeps the body on the source (`character-keep`); a source that hears nothing
for 120 s keeps it too, or drops it when it was already released. Nothing is pinned.

### Region tier

A player's units and body move to the player's region (`DirectGateway.UnitRegions.cs`, `RegionAffinity.cs`). A group
is a carrier unit with the characters aboard it, or one body alone. A region's want is the group's players who come in
through the region's relay plus 0.5 x the PCU share of the carrier's builders whose home region it is. A player's home
region is where the player played the most minutes, with a 14-day half-life, kept in `player-regions.json` beside the
registry. A group moves when its preferred region beats its current one by 0.5 (hysteresis), has done so for 120 s
without a break, and none of its players or its carrier changed region in the last 600 s (`CostModel.Deployed()`). It
goes to the serving, non-retiring node of that region with the fewest units: a carrier by a grant, a body alone by a
send. The pass moves at most one group per region pair, and never one on a retiring or held node, in a flip,
unloading or offline. Bots don't count. It pauses during a link loss, a missing node report, a rotation, a scale-in
drain and the network window, and while automatic moves are suspended. Otherwise unit spread stays inside a region.

A group waits while one of its players is still loading the world (SE-3010, see "Placement"). Its 120 s keep running,
so it moves on the first pass after the last of them is world-ready, or once the loading bound has passed.

A carrier waits while a unit that stays behind is within `unit.contactMeters` of it on its node, sphere to sphere
(SE-3026, `RegionMoveWaitsFor`). Placement's contact course brings a ship onto the node of a unit of another region
that it is about to touch, and counts that as a region move. Without the wait the tier would take the ship from the
station it docks at 600 s later, and the contact course would bring it back.

- A unit stays behind when a player who stays is at it: aboard it or within the same range of it. A player stays
  unless the tier prefers the same region for the carrier that player is aboard, or for that player's body alone.
- A unit nobody stays at keeps no carrier. It follows its nearest player by placement's own rule, so a pilot parked
  at an empty base still takes the base along to the pilot's region.
- A carrier that prefers the same region counts through to what it is near in turn. Of such carriers the one the
  contact course would keep (see "Placement") goes first, and the others follow it to its new node. Ships that came
  together go home together or not at all.

A carrier that is pinned or summoned to a node waits for the end of that hold (SE-3026): placement would take it back 3
s after the move. A respawn holds the unit of its room for `unit.summonSeconds`. An admin pin holds it until somebody
removes the pin, so a pinned ship stays out of its pilot's region for that long. Logged once: `Region move: unit 9803
stays on one, not to eu: it is pinned or summoned to one`.

Players on foot count too (SE-3026). A ship docked at a station is one unit with it, so a visitor aboard could take the
station to the visitor's region while its owner stood beside it. The owner hopped after it, the tier sent the owner's
body home alone, and it hopped back, again at every dwell. Beside a unit means on its node and within
`character.hopMeters` of its sphere, which is where the hop rule brings a body back from.

- A player on foot beside a carrier counts for the carrier's region like one aboard. The group goes where more of its
  weight is, and stays within the hysteresis of 0.5.
- A body alone beside a unit of its node goes nowhere by itself. Logged once: `Region move: client 852's body alone
  stays on one, not to eu: it is beside unit 9851`. It goes home with the unit it steps on or boards, or once it is away
  from every unit.

`unit.regionOnFoot` = false turns both rules off. Self-test: `region-on-foot`.

A player aboard goes with the unit (SE-3026, `GatewayRegistry.CharacterPlaces`). After a flip the unit runs
on its new node for a second or more while its rider's session is still on the way. The rider counts for placement on the new node from
the flip on, at the unit's place, and holds the unit there (`HeldCarriers`) if the session takes longer than 10 s.
Before, the ship had no player in those seconds, and placement gave it to any player of another node within
`unit.wakeMeters`. A pilot near another region's station saw a takeover at every dwell for as long as they stayed
there; inside a region a ship that was moved could be moved once more. `unit.keepMoved` = false turns
both rules off. Self-test: `rider-in-transit`; rigs: `unit_contact_scenario.py --cases rider` and the `home` case of
`P2-UNIT-CONTACT-REGION`.

The Gateway logs a waiting carrier once per unit it waits for: `Region move: unit 9803 stays on one, not to eu:
unit 9801, in contact range of it or of a unit that goes with it, stays with a player there or goes first`. The
wait is off with `unit.contactRegionSeconds` or `unit.contactSeconds` at 0.

`GET /admin/v1/regions` reads the unit loop: `crossRegionPlayers` and `crossRegionPairs` count the
connected players whose body (or carrier) is on a node of another region than their relay's, from the character rows,
and `balancingPaused` is this tier's pause. Self-test: `regions-units`.

### Grids in use

The cleanups remove a grid with no owner after some minutes with nobody near, and small groups of cheap blocks sooner,
whoever owns them. A server plugin can say that such a grid is still needed (SE-1711): Octahedron does it for a ship
that is being built or waits in a shipyard for the player who paid for it, as a ship of armor blocks alone has no block
that could have an owner. The plugin sets `CometWorks.Cluster.GridInUse.v1` in the AppDomain to a `Func<long, bool>`:
true for the entity id of a grid that stays. The node asks on the game thread, for grids that are due only. What is
attached to the grid stays with it. The slot holds one function: a second plugin has to call the one it finds there.
Only removals outside the world's bounds don't ask.

### Units that stay home

A station that belongs to one region can be declared to stay there (SE-3063, `ClusterRegistry/UnitStayHome.cs`). On a
cluster of two regions a player of the far one took a station across the link by respawning there or standing at it,
the next region move brought it back, and each move reloaded the view of every player at the station.

A server plugin declares the grids. It sets `CometWorks.Cluster.StayHome.v1` in the AppDomain to a
`Func<long, bool>`: true for the entity id of a grid that stays. The node asks for the grids it simulates, on the game
thread, and reports a unit as staying when one of its grids does, so a ship docked at a station stays with it. The
slot holds one function: a second plugin has to call the one it finds there. The report travels with the unit's place.
The unit row keeps it (`StayHome`), for an offline unit and over a restart of the Gateway; without a plugin that answers
the row keeps what it had. A unit that never ran since the plugin declares it isn't known as one that stays: it may load
on a far node once, and goes home from there.

Home is the Gateway's own region. Every rule that would put such a unit on a node of another region takes a home node
instead: the unit's own, else the one with the fewest units.

- Placement: a far player near the unit loads it at home and keeps it loaded there. A summons (a respawn, a use from
  afar) that asks for it on a far node holds it at home.
- A dead player of another node who selects a medical room in the unit on the respawn screen goes to it. The session
  moves to the unit's node with the preview and the respawn it waits for, the way a dead player leaves a closing node.
  The game enables the Respawn button only once the client has the room, so the preview has to work. Between two home
  nodes it is the same: the unit doesn't leave the players who are there (SE-3083).
- That player may change its mind and select a base in its own region, whose units aren't declared. The base would come
  to the far node with everyone aboard and its neighbors, and the region tier would take them back after
  `RegionConfirmSeconds`. So a unit loaded in the player's own region stays there too, and the session goes back to it
  (SE-3098). If its node retires, is a hot spare or is held in a link loss, the unit comes to the player. The same goes
  for a unit that is offline or in another region with nobody aboard, and for a respawn inside one region.
- A dead player who selects a base in another region while someone else is aboard goes to the base (SE-3377). Brought to
  the player, it took the one aboard along and stood still for the change. Aboard counts who is alive and connected,
  seated or on foot on the unit. Without anyone aboard the base comes to the player, as before.
- A terminal, camera or remote control request from a far node for a grid of the unit is refused: "This station runs on
  another server. Come closer to use it."
- The region tier leaves the unit, a carrier within `unit.contactMeters` of it and a body on foot beside it where they
  are. Away from the unit the ship or the body goes home as always.
- On a contact course of two regions the unit is the keeper, so the ship comes to it. A ship that a summons holds on a
  far node comes once the summons has ended.
- Offline units that load together with it, the ones resting on it or under it, load at home too.
- A drain or a server swap sends it to another home node. Inside the region it moves like every unit.
- A unit that is abroad when it is declared, or when a home node comes back, is granted home once: `unit 9851 granted to
  one at 7: it stays in the home region`.

An administrator's pin wins, and so does the lobby's. While no home node serves that will stay, the declaration doesn't
count and the unit runs where its players are. The price is a round trip of the region link on everything a far player
does at the unit, and one region move of a ship on its way in and one on its way out. A far player who steers a ship by
remote control has it on a far node, so that ship can't dock there and the two are ghosts to each other.

`unit.stayHome` = false turns the rule off at run time. Self-test: `stay-home`; rigs: the `P2-STAYHOME-*` rows
(`Test/stay_home_scenario.py`).

### Grids in use stay loaded

A plugin on the World Authority can name grids that are in use, and they stay loaded with nobody near them and nobody on
the server (SE-3366, `ClusterRegistry/UnitHold.cs`). On Octahedron those are a shipyard with something in its queue or a
finished ship in its build space, and its station. Before, the station unloaded, and since its node runs the queue, the
queue stood still until a player came by.

The plugin calls the slot `CometWorks.Cluster.KeepLoaded.v1` there, an `Action<string, long[][]>` of its own name and
every group of grids it wants loaded, in place of its last list. The World Authority tells the Gateway
(`POST /registry/units/hold`) when the list changes and every 30 s.

- A unit with such a grid isn't unloaded for idleness, and an offline one loads. The limits and pauses for players' ships
  (`unit.keepPerPlayer`, a slow node) don't apply.
- The units of a group come onto one node while nobody is near them: to one that is blocked (a build is running there),
  else to one with a player near, else to the first. All offline, they load on the home node with the fewest units.
  The plugin can't do this itself. With nobody near, neither node has a ghost of the other's grid.
- Everything else moves it as usual. A retiring node's unit goes to the drain's receiver, a dead node's unit is taken
  over, an administrator's pin wins, and a unit that stays home (`unit.stayHome`) goes back there.
- Once a grid is off the list its unit follows the normal rule. The time without a player has gone on meanwhile, so it
  unloads at once when that is over `unit.idleSeconds`.

The hold can't outlast its reason. The plugin has to call the slot every few seconds: when it is silent for about a
minute, the World Authority drops its list and says so in its log. The Gateway keeps the list in memory and forgets it 10 minutes after the last word
from the World Authority. A restarted Gateway has it again with the next word. A grid that no longer exists holds
nothing. Whether a queue that stands still counts is the plugin's decision.

The log says `Keep loaded: in use are the grids ...` when the list changes, and `Unit placement: unit 9802 loaded on two:
in use`. `unit.keepLoaded` = false turns the rule off at run time. Self-tests: `unit-hold` (Gateway), `keep-loaded` (node); model:
[`Models/KeepLoaded`](../Models/KeepLoaded/README.md); rig: `octahedron/plugin/tests/shipyard_loaded_cluster.py` in
CometWorks/worlds.

### Reports, roll gate and scale-in warning

Each pass of the unit loop keeps the nodes' reports when every node answered, with a sim speed dip counted only once
it lasted (10 s). The managed roll's sim speed gate reads them (it read the balancer's pass, which never runs on
units, so a roll stopped after its first step). It leaves out a node no client is connected to that holds no unit:
such a node is dormant and ticks at `dormant.hz`. A scale-in's capacity warning sums the nodes' `unitsLoadUs`. Self-tests: `roll-gate-units`, `capacity-warning-units`.

### Maintenance pause

A planned WA or Gateway swap pauses the world (`Gateway/Maintenance.md`). The pause waits for every node that owns or
is granted a unit or holds a living body, and for the WA; a node with none of them is not waited for, and it gets no
unit (no grant or load) until it acknowledges. A lost owner's unit goes to no node while the pause holds: the unit rows
stay as the held nodes simulate them, so the swap hands over, and a backup takes, rows that match the world. The first
lease sweep after the pause gives it on. A grant whose target is lost still goes back to its owner. While a node is
held:

- Its game thread runs no frame, so nothing simulates, no unit save, regroup, park or flip step starts, and no body
  is sampled for a save.
- It acknowledges only when no unit save, regroup, far riders report or unit load of its own is on its way to the
  Registry and a heartbeat with its held unit and body reports was answered. From then on none of its writes reaches
  the Registry until the pause ends.
- Its heartbeat still applies the Registry's unit messages, so a flip that was under way can still settle in the
  Registry: a target that started just before the hold commits the grant, a probe is answered. The grids move only
  after the pause.
- The Gateway places, drains and moves no unit, and starts no body send, hop or load from a save: the node's control
  calls run on a held game thread too. A flip follow's carry waits for the end of the pause, and the pause waits for
  the body moves under way. The follow's 30 s wait for its target leaves the pause out.

Self-test: `maintenance-pause-units`. Rig: `Test/units_pause_scenario.py`.

### Node loss and link loss

A lost owner's unit goes back to its previous owner, the owner before its last flip, whatever its region, as long as
that node is Active at the same epoch and not retiring. It may still hold the flip's final state, while the auto-save
can be older than the flip; a flip across regions whose target is lost before the final save is written would
otherwise restart the unit from that older save (GhostFlip `AnyNodeOnLoss`). A Closed previous owner is draining and
is passed over (NodeLifecycle U-F2). Otherwise the Registry picks an Active regular node, in this order: same region as
the lost owner, neither spare nor retiring, its host holds a copy of the unit's current save (`UnitCopies`), same host
as the lost owner, fewest units, name. A region whose last node is gone hands its units to another region.

At a start the nodes register one after the other, and the units that were loaded at the stop would all go to the first
one, which may be a hot spare or a node of another region (SE-3008). Such a unit, one whose owner did not register with
this Registry process, goes only to a regular node of its region for `unit.startWaitSeconds` after the first
registration. After that the order above decides, so it can start on its region's spare or in another region. During
the same time a join loads nothing on a hot spare and a dead player is not routed to one: the join is held. A unit that
starts on a spare after the deadline stays there until a rotation promotes the spare; nothing moves it off earlier.

With `unit.startSplit` the units of a region are divided over its regular nodes (SE-3439). The first node to register
used to get all of them, and ran slow for minutes while the others had nothing to do. Now they wait until every regular
node of the region that the node plan or node control wants has registered, or until `unit.startWaitSeconds` is over.
This costs little, because a node registers long before it serves and loads grids. Then `StartSplit.Plan` gives
each node an even share of the load and of the bytes of the saves. The load is what the node carries from then on, and
the bytes stand for the work of loading the units. Each unit's last measured load and place are stored with its save.
Units within `unit.nearMeters` of each other start on one node, and so does any chain of them. Docked grids are one
unit anyway. A group goes back to the node it was on while that node has room. A body alone is loaded on the node of
the unit it stood beside (`CharacterSave.Near`); a body aboard a unit goes with the unit. The nodes begin to serve at
different times, so the join of a body alone waits until the unit has its owner and that node serves, for
`character.joinBuildSeconds` at most, then it is loaded on any node that serves. The saves of a dock or undock take the
place and load over from the unit's last report. Saves written before this change have no place and no load: on the first start after the update the units of each old node stay together and are
weighed by size. A restart of the Gateway alone divides nothing, because the region's nodes keep their units. The log
says what each node got: `Unit start: 21 units loaded at the stop go to node-1 (8 units, ...`.

While a region's link is down its nodes keep their leases for the hold window (`LinkLossHeld`), and `ReconcileUnits`
leaves their units alone. The Registry refuses grants into or out of a held node and loads onto one, and placement
leaves its units be. Once the window runs out the node is Dead, and its units are reassigned from their saves as above.
A hot spare replaces a dead node that held units or bodies, before its units are reassigned, so they may land on the
spare (the promotion was keyed on the dead node's partitions, so on units it never ran). Node control or a managed
deployment then starts a new spare. Self-test: `spare-promotion-units`.
Self-tests: `unit-control-switch`, `unit-control-reassign`, `unit-control-closed-previous`, `unit-control-link-hold`,
`unit-control-drain`, `unit-control-region`, `unit-save-link-loss`.

## Configuration

Runtime knobs of `PUT /admin/v1/handover-config` (the cluster's config store keeps its old name), defaults in
`ClusterConfig.cs`. The partition knobs are retired: an update that still sets one is accepted and the key ignored.

| Key | Default | Meaning |
| --- | --- | --- |
| `control.ignoreLateRespawn` | true | a respawn request of a player who already controls its living body is ignored, and the unit that body stands on is no remote use (SE-3034); false: vanilla assigns the body again |
| `control.pullInLayer` | true | a pulled grid goes to the client in its first update layer (SE-3034); false: without a layer, as before |
| `control.takeWaitSeconds` | 3 | a client's remote control take that the block can't grant yet waits this long for it (SE-3034); 0: refused at once, as the game does |
| `ghost.feedErrorCm` | 20 | a record goes out once the viewer's prediction is this far off |
| `ghost.feedErrorMilliradians` | 5 | the same for the rotation |
| `ghost.feedAccelDeltaCm` | 50 | a record goes out when the acceleration changes by this much (cm/s²) |
| `ghost.feedMinMs` | 50 | at most one record per grid this often, except for the rest/moving switch |
| `ghost.feedMaxMs` | 2000 | at least one record per grid this often |
| `ghost.leaseSeconds` | 10 | a subscription without a renewal lapses after this |
| `ghost.maxExtrapolationMs` | 3000 | the viewer stops extrapolating a record this old |
| `ghost.poseFrames` | 10 | a full ghost entity is moved every N frames (its clients get every snapshot's predicted pose) |
| `ghost.shellPoseFrames` | 30 | the same for a shell ghost |
| `ghost.childrenEvery` | 6 | a moving ghost's blocks that keep their own world matrix are moved every Nth pose move (each move when it comes to rest) |
| `ghost.weaponRangeMeters` | 2000 | `auto` detail builds the full grid within this range of a player, or within 1.2 times the game's sync distance if that is more and `ghost.keepEntity` is on |
| `ghost.shellAfterSeconds` | 60 | with `auto` detail a full ghost becomes a shell this long after the last player left that range |
| `ghost.buildMs` | 10 | a frame builds ghosts for at most this long, block by block, the nearest first; a grid takes about 0.1 ms per block. Adding the finished grid to the world still takes one frame (20 ms for 1,400 blocks, 100 ms for 6,000). 0 = each grid is built in one frame |
| `ghost.keepEntity` | true | a unit's grid keeps its entity through ghost, shadow, sim and stop, and a ghost changes its detail only beyond the game's sync distance (see "Keeping the entity"); `false`: every switch builds the grid again and the detail changes at the weapon range |
| `ghost.replaceBoostFrames` | 180 | a grid built in place of one the clients had, and a ghost that starts to move, is sent at the game's high priority this long (see "How it works", step 7); 0 = off |
| `ghostCharacter.enabled` | true | ghost characters (see "Ghost characters"); `false`: none is built, fed or accepted |
| `ghostCharacter.rangeMeters` | 3000 | the Registry lists a node the bodies of other nodes within this distance of its players and units; `0`: none, so no character on foot appears by itself |
| `ghostCharacter.feedFrames` | 4 | the source samples a character for the nodes that show it every N frames |
| `ghostCharacter.lostMs` | 2000 | a ghost character without a sample for this long is closed |
| `ghostCharacter.maxExtrapolationMs` | 500 | between samples a ghost character moves on by its velocity for at most this long |
| `ghostCharacter.pilots` | true | a ghost shows the pilots in its seats (see "The pilot in a ghost's seat"); `false`: a ghost's seats stay empty |
| `ghostCharacter.pilotAttachMs` | 1500 | a pilot who sits down in a ghost that clients already have stands at the seat until they all have the character, at most this long |
| `ghostCharacter.hitRelay` | true | damage to a ghost character goes to the node that simulates the body; `false`: the ghost takes no damage and none is sent or applied |
| `ghostCharacter.hitToleranceCm` | 100 | a relayed hit is refused when its victim was shown further than this from where it was; 0: no check |
| `ghostCharacter.maxHitsPerSecond` | 1000 | relayed hits a second accepted from one node, and on one character; 0: no cap |
| `ghost.testDelayMs`, `ghost.testJitterMs` | 0 | tests: hold each received feed batch back this long, normally distributed |
| `ghost.testViewerAt` | (empty) | tests: `x,y,z` counts as a player at that point on every node, for the detail switches |
| `ghost.sampleGrid` | 0 | tests: record the true (source) and ghost (viewer) position of this source grid every frame |
| `shadow.intervalMs` | 1000 | the owner of a granted unit sends the target a state this often |
| `unit.saveSeconds` | 120 | the owner looks at each unit this often and saves it when it changed (see above); 0 = no periodic saves |
| `unit.passengerSaveSeconds` | 5 | boarding, leaving and changing seats save a unit at most this often |
| `unit.saveMaxSeconds` | 600 | an unchanged unit is saved anyway once its last save is this old |
| `unit.saveMoveMeters` | 10 | a move of more than this counts as a change |
| `unit.savesPerSecond` | 4 | periodic saves per second per node |
| `unit.saveBytesPerSecond` | 2097152 | periodic save bytes per second per node |
| `unit.arrivalGraceSeconds` | 60 | the trash and the cleaners keep a unit's grids and loose entities this long after a flip, load or resume starts them on a node, while their mechanical links form again (SE-2961) |
| `unit.buildBudgetMs` | 100 | a node builds the units it resumes for this many milliseconds per frame, at least one unit, and the rest in the next frames; 0 = no limit, all in the frame they arrive in (SE-3016) |
| `unit.startOverFrames` | true | a large unit starts over several frames: its grids enter the world one per frame, held, then one frame starts them all, and a shadow's grids that couldn't be kept are built anew before the owner stops (SE-2848, see "Starting over several frames"). Needs `flip.keepParts` and `ghost.buildMs` above 0. `false`: all grids of a load enter in one frame, and a move builds in the frame of the end marker |
| `flip.leadMs` | 500 | the owner announces T this far ahead; at least the ack's round trip with jitter (see "Near-field bench") |
| `flip.attempts` | 3 | announcements before the owner gives the grant back |
| `flip.queryMs` | 5000 | a frozen unit's nodes ask the Registry after this long |
| `voxel.fenceSeconds` | 2 | after a stop at T the owner holds the end marker back this long at most, and always 1.5 s less than `flip.queryMs`, until the target has the last rock cut near the unit; then the target refuses the unit and it goes back. `0` = emergency switch: units start without the check, at a flip and from a save, also those that already wait, and the node logs a warning. This can put a unit in uncut rock, which can destroy it |
| `flip.scriptMemory` | true | programmable block scripts go on with their memory; false: they start again from their storage |
| `flip.autopilotState` | true | autopilots keep their place in the route; false: they go on from what their object builder holds |
| `flip.brakeRestarted` | true | a ship brakes (overrides off, dampeners on) when a script on it that uses overrides starts again from its storage on a node; false: it flies on with what the script had set |
| `flip.auto` | false | flip every granted unit once its shadow holds a state (benches) |
| `flip.overlapGuard` | true | a flip's target holds the ack back while the unit will be inside a grid it simulates at T, and does not start a final state that is inside one (SE-3029, see "The flip"); `false` = every takeover starts where it lands |
| `flip.overlapToleranceCm` | 25 | blocks that reach into each other by no more than this are not an overlap |
| `flip.overlapShapes` | true | a pair at rest is decided by the shapes of the blocks that share cells, in the game's placement query (SE-3029); `false` = at rest only a full armor cube inside a full armor cube counts |
| `flip.overlapWaitSeconds` | 30 | for this long after the target's first `overlap` answer such answers are not counted among `flip.attempts`, and the owner announces again at once; `0` = each one counts |
| `flip.readyWaitSeconds` | 30 | how long a flip waits for a target that is not ready, while the owner simulates on: for the missing grids of its shadow, built over several frames, and for answers to its announcements, which don't count among `flip.attempts` that long; a shadow that is still being built then gets up to that long again, with more of each frame (SE-3398); also how long an online player's body alone waits on a retiring node for the grids around it; 0 = no wait, and with `flip.keepView` off only that body waits |
| `flip.keepView` | true | a client keeps its grids when its node changes (see "Keeping the client's view"); false: the target streams them again. Works at once, without a restart; switched on again, a node still streams what it registered while the key was off |
| `flip.keepViewSeconds` | 10 | what the target doesn't have after this long is removed from the client, unless the Registry still lists it nearby (SE-3141) |
| `flip.directView` | true | between two nodes of a region other than the Gateway's, the source sends the state of a player's view straight to the target (SE-3074); false: it goes through the Gateway. Works live, read by the source at each change |
| `flip.carryLoose` | true | the floating objects and bags near a unit go with it in a flip (see "Keeping the client's view"); false: they stay on the old node and the players who leave lose them. Works live, and only between two nodes that both have it on |
| `flip.keepParts` | true | a unit starts from its shadow grid by grid (SE-3168, see "Keeping the entity"); `false`, or `flip.keepView` off: a unit of several grids, with a pilot or with a mod's logic is built again as a whole, and so is a grid on which a thruster's override, a gyro, a light, a rotor's speed, a battery's mode, a hydrogen engine's fuel or a sound block changed. Set through `PUT /admin/v1/handover-config`, works at once, without a restart. Only the value on the node that starts the unit counts, for each start, so nodes that have different values for a moment do no harm. Not while a node of 0.4.44 or older runs: a node refuses the whole document when it doesn't know a key |
| `flip.liveStorageKeys` | Octahedron's cleanup rules and wreck timer | mod storage keys (GUIDs, a comma list) whose plugins read the value from the grid or block each time (SE-3074, see "Grid by grid"): a change of one is applied to the shadow in place. Any other key's change builds the grid again at the start. Only with `flip.keepParts`. Add a key only when its mod keeps no copy of the value, and not while a node that doesn't know this setting runs: it refuses the whole document |
| `flip.resumeInPlace` | true | a unit whose target refused to start it goes on in the entity the stop kept, with its pilot seated (one grid, `ghost.keepEntity` on); `false` = it is built again from its final state |
| `ghost.softWallMps` | 0 | above 0 (15 is the speed it was written for), a ghost is solid for a unit simulated here that moves slower than this against it: stopped at its surface, put back when found inside (SE-3029, see "The flip"); `0` = off, units pass through ghosts and the overlap guard alone holds a takeover |
| `ghost.pushOutMps` | 1 | m/s at which a unit at rest inside a grid of another node slides out of it once its takeover was refused for that (SE-3484, see "The way out" in "The flip"); `0` = it stays there |
| `ghost.putBackMps` | 10 | a ship that was faster than this, in m/s, and went through a wall of a grid that stood all the way is put back in front of it (SE-3526, see "Back to the front of the wall" in "The flip"); `0` = it stays there |
| `unit.placement` | true | the Gateway places units (see "Placement"); the owners flip what it grants; `false` for tests that place units by hand |
| `unit.wakeMeters` | 3000 | placement loads an offline unit, and moves a simulated one, for a player this near |
| `unit.idleSeconds` | 120 | placement unloads a unit with no player within 1.5 x `unit.wakeMeters` for this long |
| `unit.startWaitSeconds` | 60 | after the first node registered at a start, a unit that was loaded at the stop waits this long for a regular node of its region before it falls back to a hot spare or another region, and a join loads nothing on a hot spare (SE-3008) |
| `unit.startSplit` | true | a start divides the units that were loaded at the stop over the regular nodes of their region, by load and size, once those nodes have registered (SE-3439); false: the first one that registers gets all of them |
| `unit.joinHoldSeconds` | 300 | placement holds a unit with the living body of a joining or reconnecting player aboard at most this long after the body's last report |
| `character.buildWaitSeconds` | 900 | a join waits at most this long for the owner of the unit its body is aboard to build that unit, and the owner's reports of the player without a body are no death until then |
| `character.joinBuildSeconds` | 60 | the same wait for a join whose body has no save of its own (SE-2849), counted from its first ask at the unit's owner; `0` = it doesn't wait and the player can get the respawn screen before the ship is there. The time until the unit has an owner comes on top, and `CLUSTER_JOIN_HOLD` (120 s) refuses the join after both. A body alone waits as long for the node of the unit it stood beside to serve (SE-3439) |
| `character.keepBody` | false | true: a body on foot that changes nodes stays on its player's client while it flies or is off a planet (SE-3032); false: the client loses it and gets it streamed again. Works without a restart; turn it on once every node runs a build with this key |
| `character.keepPlaceOnGrid` | true | a body aboard a unit that changes nodes arrives at its place on the ship, which flew on meanwhile (SE-3032); false: at the place in the world it had at T. The node the body leaves reads it at each change |
| `character.closedBodyBag` | true | a body that is removed because its player lives in another one leaves its items in a bag with the "body location" GPS (SE-2849); false: they are gone with it. Works without a restart |
| `character.followRetrySeconds` | 15 | a node asks the Gateway again for a body it sent with a flip and still holds after this long (see "Players aboard") |
| `unit.maxPendingMoves` | 8 | placement's grants in flight to one node, and loads on one node per pass, at most |
| `unit.endedSaveKeepHours` | 24 | the Registry keeps the last save of a unit that ended as closed by the game before its owner saved it, for `POST /registry/units/restore?unit=`; 0 keeps none |
| `unit.spread` | true | send units beyond a player's near range away from an overloaded player's node (SE-2917) |
| `unit.nearMeters` | 500 | the smallest near range of a player |
| `unit.nearSeconds` | 10 | the near range grows to the player's speed times this |
| `unit.spreadSeconds` | 60 | how long a unit stays beyond its player's near range before it is spread away; how long a node is over `unit.nodeLoadUs` before a group or a unit kept loaded with nobody near moves; how long such a unit is on a slow node before it is paused |
| `unit.loadMoveQuietSeconds` | 300 | a unit that was loaded on a node or moved there isn't moved for load again for this long (SE-3358; Registry). One moved for load doesn't go back in that time for a player who is only nearer (SE-3364) |
| `unit.fastMps` | 500 | a player at this speed or more, or aboard a unit that fast, wakes and pulls no unit |
| `unit.passMps` | 30 | a player at this speed (m/s) or more takes no slower unit away from its node, except on foot or in a held ship within `unit.contactSeconds`; its ship goes to the node of a unit it flies close to. 0: every player takes units (Registry) |
| `unit.nodeLoadUs` | 600000 | a player's node sends units away only while its measured sim load is over this, us/s |
| `unit.moveCostUs` | 150000 | a move's cost on the receiving node, us |
| `unit.moveHorizonSeconds` | 120 | a unit moves only when its load over this many seconds pays for the move |
| `unit.moveCostOtherHost` | 4 | the move cost's factor to another host of the region |
| `unit.groupMoves` | true | hand a whole group of players, far from all others, with the units around it from an overloaded node to one with room (SE-3293); off as well with `unit.spread` false |
| `unit.groupMoveQuietSeconds` | 180 | a node that gave or took a group waits this long before the next group move |
| `character.hopAtMeters` | 10 | a body alone this near a grid box of another node's unit, and 1 m nearer to it than to every unit of its own node, hops there whatever else is near; 0: off (Registry) |
| `character.ghostFloorSeconds` | 10 | a player who falls onto the floor of another node's ship is held there at most this long until the body is on that node (SE-3189); 0: falls through. Works without a restart |
| `character.hopAtSeconds` | 0 | that hop's wait; 0: at the body's next report (Registry) |
| `unit.summonSeconds` | 90 | a unit summoned for a respawn stays on the player's node this long, like a pin (Registry) |
| `unit.respawnNeighborMeters` | 50 | a respawn's summons takes the loaded units this near the summoned unit along, at most 16; 0: none (Registry) |
| `respawns.unitWaitSeconds` | 60 | a respawn waiting for its unit to come to the node is given up after this |
| `respawns.refusalGraceSeconds` | 20 | a respawn the World Authority keeps refusing is given up after this |
| `unit.lifecycle` | true | every grid is a unit (see "Every grid a unit") |
| `unit.lifecycleMs` | 1000 | the unit pass runs this often |
| `unit.regroupHoldMs` | 0 | test seam (SE-2942): the node applies a regroup the Registry took this much later, so a rig can stop the cluster in between |
| `unit.restJoinMeters` | 1 | grids at rest whose boxes are this close are one unit, lock or no lock |
| `unit.restLeaveMeters` | 5 | grids of one unit stay one unit until their boxes are this far apart |
| `unit.restSpeedCms` | 50 | a grid moving slower than this (cm/s, and nearly no spin) counts as at rest |
| `unit.playersMeetMeters` | 50 | two units of different nodes of one region, each with a living player aboard and neither fast, come onto one node when their spheres are this near; 0: off (see "Placement") |
| `unit.contactSeconds` | 7 | the contact course's horizon: two units of different nodes of one region come onto one node when they close in and the gap between their spheres is at most their closing speed times this; 0: the rule is off (Registry, see "Placement") |
| `unit.contactRegionSeconds` | 10 | the contact course's horizon for two units on nodes of two regions, in place of `unit.contactSeconds`: longer, since the takeover crosses the region link; 0: such pairs are left alone and the region tier waits for no unit beside a carrier, while pairs of one region go on (Registry, see "Placement") |
| `unit.contactRegionTakeoverSeconds` | 3.5 | what a takeover across regions may take, in place of `unit.contactTakeoverSeconds` for such a pair (Registry) |
| `unit.contactAtRest` | true | units at rest within `unit.contactMeters` of a ship that a player is aboard or beside come onto one node before anything moves; false: only a unit that moves is brought over (Registry) |
| `unit.regionOnFoot` | true | players on foot beside a unit count for its region, and a body alone beside a unit isn't sent to another region (SE-3026); false: only players aboard count (Registry) |
| `unit.stayHome` | true | a unit that a plugin declares to stay in the home region is never moved to another one, and players and ships of other regions come to it; a dead player goes back to a unit in its own region, and to one in another region while someone else is aboard (see "Units that stay home", SE-3063, SE-3098, SE-3377); false: a unit follows its players (Registry) |
| `unit.keepLoaded` | true | the grids that a plugin on the World Authority says are in use stay loaded, and load, with nobody near (see "Grids in use stay loaded", SE-3366); false: they unload like any other (Registry) |
| `unit.keepMoved` | true | a player aboard a unit that has moved counts on its new node before that node reports the player, and the region tier leaves a pinned or summoned unit alone (SE-3026); false: a nearby player of another node can win the unit in those seconds (Registry) |
| `unit.contactMeters` | 50 | the contact range: such a pair forms at this gap whatever its closing speed, and a closest approach beyond it plus the steering margin is no contact course (Registry) |
| `unit.contactTakeoverSeconds` | 2.5 | what a takeover may take: a pair on a contact course whose boxes touch sooner than this plus the age of its places, and that closes in at `unit.contactWaitMps` or faster, is not brought onto one node, by any rule, until the units have passed or slowed down (Registry, SE-3029) |
| `unit.contactWaitMps` | 15 | the closing speed from which a takeover that ends inside the other unit breaks ships: a slower pair is brought onto one node at once (Registry, SE-3029) |
| `unit.contactSteerMps2` | 10 | the steering margin of a contact course: a ship that could reach the other unit with this sideways acceleration (m/s2) before its closest approach is on one; 0: straight courses only (Registry) |
| `lookahead.maxSpeed` | unset | the world's top speed in m/s (360 with Relative Top Speed at 360 m/s): the closing speed of a contact course counts up to twice this; unset: no bound but the nodes' fast limit (Registry; the nodes skip the key) |
| `unit.contactHeld` | true | a unit comes to a ship that a summons holds on its node (remote control, a terminal or camera used from afar, a respawn) when that ship approaches it to dock; false: such a ship passes through a unit of another node until the hold ends (Registry, SE-3026) |
| `unit.contactHeldSeconds` | 120 | a unit comes to a held ship at most once in this time (Registry, SE-3026) |
| `unit.contactQuietSeconds` | 40 | no other rule grants a unit of such a pair away until this long after their course ended, and the two stay linked in a swarm for as long (Registry) |
| `unit.contactSwarm` | true | three or more flying units linked by contact courses come onto one node; false: each pair picks its keeper by itself (Registry, SE-3476) |
| `unit.refusedSeconds` | 300 | the longest wait after a move that failed with the unit standing still (SE-3377, see "Large units over a slow link"), and a takeover its target refused for 20 s or longer, for a grid in the way as a rule, is not ordered again for this long unless the unit moves; 0: at once (Registry, SE-3230) |
| `unit.restPullMax` | 10 | an offline unit loads with at most this many offline units resting on it or under it, the nearest (see "Placement") |
| `unit.looseMeters` | 1000 | a floating object rides the nearest unit only this far outside its sphere; bags further out ride it as far riders |
| `unit.keepPerHost` | 9999 | at most this many units stay loaded with nobody near on the nodes of one host; 0: off (Registry, SE-3262; see "Units kept loaded with nobody near") |
| `unit.keepPerPlayer` | 9999 | and this many of one player; 0: off (Registry) |
| `unit.keepWord` | Online | units with this in a grid's name come first; a player can set another word (Registry) |
| `unit.keepSlowSim` | 0.95 | a node below this simulation speed counts as slow (Registry) |
| `unit.keepSlowShare` | 0.5 | slow for more than this share of the window, a node gives such units up (Registry) |
| `unit.keepSteadyShare` | 0.1 | and takes new ones at this share or less (Registry) |
| `unit.keepWindowSeconds` | 300 | the window (Registry) |
| `unit.keepStepSeconds` | 10 | a node starts, takes or gives up at most `unit.keepStepUnits` in this time (Registry) |
| `unit.keepStepUnits` | 2 | see above (Registry) |
| `unit.keepCooldownSeconds` | 600 | a paused unit waits this long, twice as long after each further pause, up to eight times (Registry) |
| `unit.keepStartShare` | 0.85 | a node takes new ones up to this share of `unit.nodeLoadUs` (Registry) |
| `unit.keepStartFreeMb` | 16384 | none starts on a host with less free memory (Registry) |
| `unit.keepStopFreeMb` | 8192 | and one with less than this gives some up (Registry) |
| `unit.keepAsleep` | true | a loading unit's grids at rest, and its resting neighbors, are put back to sleep |
| `ghost.hitToleranceCm` | 300 | a hit on a ghost counts as the shooter saw it while the displayed pose was this close to the truth at the hit point |
| `ghost.hitHistoryMs` | 2000 | the simulating node keeps its ghosted grids' poses this long for the rewind |
| `missile.handover` | true | a missile on course for a ghost crosses to the node that simulates it (see "Missiles"); `false`: every missile stays on the node that fired it and flies through ghosts |
| `missile.courseMarginMeters` | 10 | a course counts when it passes a ghost's box grown by this much and the ammunition's blast radius |
| `explosion.relay` | true | an explosion is copied to the nodes that simulate something near it (see "Explosions"); `false`: an explosion damages and shows only on its own node |
| `explosion.relayMeters` | 3000 | a node gets the copy when one of its grids, shown here as a ghost, is within this distance of the explosion |
| `explosion.ghostShield` | true | a ghost's blocks shield what is behind them from a blast (see "Explosions"); `false`: a blast passes through ghosts |
| `explosion.nearestGridFirst` | false | `true`: an explosion takes the grids in its sphere nearest first, on every node alike, which changes the stock game's results for a blast at more than one grid (see "Explosions", the order of the grids); `false`: the order of the node's pruning tree, as in the stock game, with which a grid taken before the one in front of it lowers that one's damage |
| `ghost.damageFeed` | true | a node tells the nodes that ghost its grids which blocks took damage, are gone, new, welded, painted or have another owner (see "Damage on a ghost"); `false`: a ghost stays as it was built |
| `ghost.inertBlocks` | true | a ghost's blocks never explode, take no damage as entities and are not removed as destroyed on the node that only shows them (see "Explosions"); `false`: an armed ghost warhead inside any blast on that node explodes there as well |

## Routes

| Route | Side | |
| --- | --- | --- |
| `POST /cluster/ghost-watch?source=node&grid=id[&detail=auto\|full\|shell][&keepIds=true]` | viewer, operator | ghost a grid of another node: `{grid, ghost, detail, blocks, snapshotBytes}`. `keepIds=true` gives the ghost the source's entity ids, as a unit's discovered ghost has them (the missile tests need the launcher block by its id) |
| `DELETE /cluster/ghost-watch[?grid=id]` | viewer, operator | drop one ghost, or all of them |
| `GET /cluster/ghosts[?reset=true][&samples=true]` | both | the ghosts, the subscribers, the shadow streams and shadows (`shadow`: `captureUs` and `encodeUs` of the owner, `bytesOut`/`bytesIn`, `applyUs`, `patched`, `rebuilt` with `rebuildCauses`, `unitSaves`), and counters since the last reset: `receiverUs`, `sourceUs` (game-thread time of each side), feed bytes, posts and records in and out, snapshot bytes, placements, rebuilds, `stale` (SE-3033: moving ghosts held because their feed stopped for `ghost.maxExtrapolationMs`), and `kept` (SE-2916: `stops`, `upgrades` and `starts` that kept the entity, `rebuiltStarts` by cause); `fullRangeMeters` and `syncMeters` are the detail range in force and the game's sync distance, and each ghost has `highPriority` (its movement goes out at the game's high priority now); `samples` adds `ghostSamples`/`truthSamples` of `ghost.sampleGrid` |
| `GET /cluster/ghost-snapshot?grid=&detail=` | source, peer | the grid's gzip'd builder |
| `POST /cluster/ghost-subscribe?node=[&anew=ids]` | source, peer | body: comma-separated grid ids this node ghosts. `anew`: those whose ghost it built since it last asked |
| `GET /cluster/keep-view` | target, operator | whether this node keeps views, the calculated and taken ids, what waits per client, and the counters (`claimedSplit`: grids kept for a client while they were falling apart, whose other changes are left for later) |
| `POST /cluster/ghost-feed?source=` | viewer, peer | a batch of movement records |
| `POST /cluster/ghost-shadow?source=&unit=` | target, peer | a state of a unit (gzip'd binary: unit, grant, stamp, base stamp, per grid the header and changed blocks): `{applied, stamp, patched, rebuilt}`, 409 when refused |
| `POST /cluster/voxel-applied` | target, peer | body `{storage: sequence}`: `true` once this node has applied the voxel journal up to there |
| `GET /cluster/ghost-shadow-sent?unit=` | owner, peer | the builders of the state the target acknowledged last, stamp in `X-Shadow-Stamp` |
| `GET /cluster/ghost-shadow-check?unit=` | target, operator | the handover gate between the shadow and that state: `{equal, residuals, stamp, blocks, patched, rebuilt}` |
| `POST /cluster/ghost-character-watch?source=node&character=id` | viewer, operator | show a character of another node as a ghost: `{character, source}`; refused while `ghostCharacter.enabled` is off |
| `DELETE /cluster/ghost-character-watch[?character=id]` | viewer, operator | drop one ghost character, or all of them |
| `GET /cluster/ghost-characters[?reset=true]` | both, operator | the ghost characters (`fed` and actual `position`, state, weapon, `dead`, `ageMs` of the last sample), the watches (`manual`: by the watch route, else by the Registry's list), the subscribers, the `seats` of watched characters, why the last ghosts closed (`recentClosed`), and counters: `samplesIn`, `samplesOut`, `feedErrors`, `built`, `closed`, `damage` with the last calls in `recentDamage`, and the work per frame of both roles since the last reset (`usPerFrame`, `usWorstFrame`); `pilots`: the occupied seats of ghosts (`seated`, `standing`, `seatShown`, `bodyHere`, the puppet's `entity`) with the counters `built`, `closed`, `stood`, `attachTimeouts`, `attachFailures`, `fetchErrors`, `errors` |
| `GET /cluster/ghost-character-hits[?reset=true]` | both, operator | the damage relay of ghost characters: calls on ghosts, hits sent, summed, refused by the peer; hits received, applied, refused by reason, kills; the last 50 records |
| `GET /cluster/ghost-character-snapshot?character=` | source, peer | the character's builder (XML), on foot or seated |
| `POST /cluster/ghost-character-subscribe?node=&feed=` | source, peer | body: comma-separated character ids that node shows; empty ends the subscription; `feed` is the feed version it reads |
| `POST /cluster/ghost-character-feed?source=` | viewer, peer | a batch of character samples (binary: the version, then each record with its kind and length) |
| `GET /cluster/units` | both, operator | the node's unit states (role, epoch, grant taken, query) with their role changes and wall times |
| `POST /cluster/unit-flip?unit=` | owner, operator | flip the unit to its grant's target |
| `GET /cluster/unit-flips[?reset=true]` | both, operator | flips in progress, stopped units held, counters: announcements, stops, abandons, starts, resumes, the resumed units waiting for their build (`buildsWaiting`, SE-3016), the announcements held and end markers refused for a unit inside a grid (`overlapHolds`, `overlapRefusals`, SE-3029) with the shape tests run for them (`overlapShapeTests`), the owner's announcements answered `overlap` and not counted (`heldAnnouncements`), the announcements held and end markers refused as a grid there has blocks of the unit (`idHolds`, `idRefusals`, SE-3116), the ghosts dropped for that and refreshed (`idGhostsDropped`, `idGhostsRefreshed`), the shadow states that waited for a player to leave (`leaveHolds`), the refused units resumed in place or built again (`resumesInPlace`, `refusedResumesRebuilt`), the wall of ghosts (`softWall`), the units that slide out of a ghost (`pushOut`, SE-3484), the ships put back in front of a wall (`putBack`, SE-3526), and the client requests refused on stopped units (`stoppedRequests`) and the deletes dropped on grids the node doesn't act on (`deletesRefused`); `offline`: parked units and the parks, thaws, offline drops and credited resumes; `lifecycle`: the unit pass's new grids, adopted loose entities and its counters; the game-thread time of the stops and starts (`stopUs`, `stopMaxUs`, `startUs`, `startMaxUs`) |
| `POST /cluster/ghost-announce?source=&unit=&grant=&attempt=&t=` | target, peer | the announcement of T: 200 acks it, 409 without a shadow of that grant, or with `overlap` while the unit would be inside a grid simulated there at T (SE-3029), then with `givesWay` when this unit is the one to slide out (SE-3484) |
| `POST /cluster/ghost-hit` | source, peer | a hit on the ghost of a grid simulated here (JSON: grid, line, hit point, displayed pose, wall time, damage, ammunition, attacker): `{accepted, reason, errorMeters, block, integrity, destroyed, changes}` |
| `GET /cluster/ghost-hits[?reset=true]` | both, operator | hit counters (`rayTests`, `rayBoxes` (segments that crossed a ghost's box), `sent`, `accepted`, `rejected`, `failed` on the shooter's side, `applied`, `beyondTolerance` on the simulating side), the spread (`n`, `p50`, `p95`, `max`) of the hits' round trip on the shooter's side (`rttMs`) and of the displayed pose's error on the simulating side (`errorMeters`), and the last 50 hits |
| `POST /cluster/ghost-weapons` | peer | one frame's batch from another node (JSON: source, sequence number, `Missiles` handed over, `Explosions` to apply, `Courses` of missiles that turned, `Ends` of missiles this node's clients fly, `Damage` of grids for this node's ghosts): `{Refused: [{Id, Reason}], Explosions}` |
| `GET /cluster/ghost-missiles[?reset=true]` | both, operator | `enabled`, `explosions`, `damage` (the three switches), the missiles in the scene here (`flying`) and the crossed ones among them (`crossed`), `counters` (`sent`, `accepted`, `refused`, `failed`, `putBack`, `endsApplied`, `turnsApplied` on the sending side, `arrived`, `turnedAway`, `endsSent` on the receiving side, `explosionsSent`, `explosionsLost`, `explosionsApplied`, `explosionsRefused`, `damageCellsSent`, `damageCellsReceived`, `damageCellsApplied`, `damageCellsSame`, `damageRefused`, `blocksSent`, `blocksBuilt`, `blocksRefused`, `feedMs`, `feedMaxMs`, `feedShowMs`, `feedShowMaxMs`) and the last 50 handovers with the placement (`as seen` or `true pose`, `errorMeters`, `shiftMeters`, `shown`) and ends of crossed missiles (`ended`, `flownMeters` from where it was fired, `exploded`, `healthPool`); the node logs the counters every 10 s while missiles cross |
| `GET /registry/units`, `POST /registry/units/create?unit=&node=`, `/grant?unit=&target=`, `/withdraw?unit=`, `/unload?unit=`, `/load?unit=&node=`, `/restore?unit=` (SE-2994: an ended unit back from the save kept at its end) | Registry | the unit rows, for placement and tests |
| `POST /registry/units/pin?unit=&node=` or `?x=&y=&z=&node=`, `GET /registry/units/pins` | Registry | pin a unit (or the one nearest to the point) to a node for tests; empty `node=` unpins: `{unit, node}` |
| `GET /registry/units/kept?owner=`, `POST /registry/units/kept` | Registry | SE-3262: the grids of a player's units that can stay loaded with nobody near: `{on, perPlayer, word, grids: [{grid, unit, node, state, named}]}`, `state` one of `running`, `starting` and `waiting` (for room, its cooldown or behind a limit); the player's word (`{Identity, Word}`, null for the server's) |
| `GET /registry/character-units` | Registry | the character rows, placement's players, the follows in progress and their counters (`done`, `resumed`, `failed`) and the last ones (`character_follow` in the log) |
| `POST /registry/character-units/follow?client=&source=&target=&unit=&grant=` | Registry, peer | a body went with a unit at T: the Gateway moves its session once the target started |
| `GET /cluster/character-units`, `POST /cluster/character-wake?client=`, `/character-release?client=&online=[&to=&change=]`, `/character-view?client=&change=`, `/view-hold?client=&change=`, `/character-die?client=&character=&cause=&attacker=`, `/character-arrive`, `/character-drop?client=` | node, peer | the bodies sent away at T and the follow's steps on the source and the target |
| `GET /registry/units/offline/grids[?owner=]`, `POST /registry/units/offline/grids`, `GET /registry/units/offline/grids/missing?after=&limit=` | Registry | SE-2945: the offline units' grids for the Entity List, the PCU tab, cycling and `!grids list` (`{unknown, grids: [{unit, offlineAt, grid}]}`, see GatewayAPI.md); a node's rows of one save (`{unit, stamp, grids}`); the offline units without rows, for the nodes' backfill |
| `POST /registry/units/hold` | Registry | the World Authority's list of grids in use, in place of its last one: `{groups: [[gridId, ...], ...]}` (see "Grids in use stay loaded") |
| `POST /registry/units/summon?unit=&node=` | Registry | a respawn at the unit's medical room, or a remote use or pull (its reason in the body, for the log): placement brings the unit to the node (see "Respawning in a unit"): `{unit, node, until}`, `until` null when the node retires or isn't Active |
| `POST /registry/unit-ledgers?node=`, `GET /registry/unit-ledgers` | Registry | the owner's ledger of a unit (`{Unit, Usage, SafeZones, Antennas, Spheres}`), and the offline units' ledgers for the World Authority |
| `POST /registry/units/respawns?node=`, `GET /registry/units/respawns` | Registry | the owner's respawn points of its units (`[{unit, points}]`, points the ClusterRespawnPoint[] JSON), and every unit's points for the World Authority |
| `POST /registry/units/save?unit=&node=&epoch=&stamp=&wall=&grids=[&unitEpoch=&profiles=&x=&y=&z=&r=&box=&rest=&static=]`, `GET /registry/units/save?unit=` | Registry | a unit's auto-save, the body gzip'd builders, its stamp in `X-Unit-Stamp`; a parked unit's offline profiles follow the body (`profiles=` their length, `X-Unit-Profiles` on the GET) with its sphere, its box (`box=minX,minY,minZ,maxX,maxY,maxZ`) and rest flags (`rest=1`, `static=1`), its grid boxes after the profiles (JSON `[[minX, ..., maxZ], ...]`, `boxes=` their length); a final save names the unit's epoch in `unitEpoch=`, 409 until the flip to it is committed (SE-3243); 410 once the unit ended |
| `GET /registry/unit-copies/next?node=&epoch=`, `GET /registry/unit-copies/save?unit=&stamp=`, `POST /registry/unit-copies/holders?unit=&stamp=&node=&epoch=&location=`, `GET /registry/unit-copies/stamp?unit=`, `GET /registry/unit-copies/index`, `POST /registry/unit-copies/holders?index=&bytes=&node=&epoch=` | Registry | SE-2942: the copy a node should make for its host (a replica directive with `Unit`, or with `Index` for the unit index, or `null`), the save it copies (409 once the stamp moved on), its report that it holds the copy (`{kept}`), the stamp of a unit's save (`{stamp}`), so a node loads from its own copy when that is current, and the unit index a host keeps for a rebuild of the Registry (Docs/Gateway/StateDurability.md, "Losing the Registry") |
| `POST /registry/units/regroup?node=&epoch=` | Registry | the unit pass (JSON: `units` with each unit's epoch (0 = new), stamp, wall time, grids and base64 save, `ends`, `why`; each unit's `from`): `{created, kept, ended}`, 409 when refused |
| `POST /registry/units/riders?unit=&node=&epoch=`, `GET /registry/units/riders` | Registry | the owner's far riders of a unit (JSON `[[x, y, z], ...]`, empty clears them); every unit's: `{unit: [[x, y, z], ...]}` |
| `GET /registry/units/lineage[?since=seq]` | Registry | what each regroup did to each unit: `[{seq, unit, stamp, wallTicks, from: [{unit, stamp}], ended}]` |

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

## Near-field bench

`Test/near_field_bench.py` (P2-NEAR-FIELD) runs one area on two nodes end to end, at no delay, EU (25 ms one way, 14
ms jitter) and cross-region (110 ms, 35 ms) link delays. It has four parts (`--parts`), each printing a table:

- area: 16 drifting ships on one node against 8 on each node, each half ghosted on the other node;
- flip: a ship at 50 m/s flipped back and forth: the sim time it skips, the jump a client sees, the announcements and
  the game-thread time of the stop and the start;
- course: a ship closing on the other node's station at 25 to 100 m/s, granted at 250 to 1000 m: how long the
  handover took, how far from the station it ended and whether it ended inside contact range (50 m);
- combat: a turret on one node shooting the other node's ship through its ghost, the ship steady or jinking: hits
  accepted, the hit's round trip and the error of the pose the shooter saw.

The results and the proposed defaults are in note [SE-2864](https://tasks.cometworks.se/tasks/SE-2864). In short:
two nodes split the grids' frame cost (236 µs on one node, at most 161 µs per node on two), ghosts add 4 to 5 µs a
frame and 2 to 3 KB/s per 8 ships; a flip skips 12 ms of sim time with no delay, 34 ms in a region and 118 ms across
regions; no closing course ended inside contact range; a hit is judged on the pose the shooter saw within 0.5 m
inside a region. The defaults:

| Value | Default | From |
|---|---|---|
| `unit.buildBudgetMs` | 100 | a node builds the units it resumes for this many milliseconds per frame, at least one unit, and the rest in the next frames; 0 = no limit, all in the frame they arrive in (SE-3016) |
| `unit.startOverFrames` | true | a large unit starts over several frames: its grids enter the world one per frame, held, then one frame starts them all, and a shadow's grids that couldn't be kept are built anew before the owner stops (SE-2848, see "Starting over several frames"). Needs `flip.keepParts` and `ghost.buildMs` above 0. `false`: all grids of a load enter in one frame, and a move builds in the frame of the end marker |
| `flip.leadMs` | 500 | twice (one-way delay + 3 jitter) + 2 frames, cross-region, rounded up |
| `flip.attempts` | 3 | every flip took one announcement |
| `ghost.hitToleranceCm` | 300 | 1.5 times the p95 pose error of a jinking target in a region (0.5 m), at least 3 m |
| collision horizon | 4 s | twice the p95 handover time (1.6 s), rounded up |
| pre-sync trigger distance | 900 m | contact range + two ships at full speed (2 x 104.4 m/s) over the horizon |
| quiet time | 40 s | ten horizons |

The last three are placement's contact course rule (SE-3026, see "Placement"). The horizon is `unit.contactSeconds`,
with a default of 7 s: the grant comes up to 3 s after the units cross the trigger distance, which the benchmark's
handover time does not count, and a pair nearer than a takeover's time is not ordered at all. The trigger distance
is the pair's closing speed times the horizon, at least `unit.contactMeters` (50 m), so 1,462 m for two ships at
104.4 m/s head-on. The quiet time is
`unit.contactQuietSeconds`.

## Limits of the prototype

- Nothing decides which grids to ghost; the bench and operators ask for each one.
- Between moves the ghost entity on its node lags the predicted pose by up to `ghost.poseFrames` frames of motion
  (5 m at 100 m/s with the defaults), which matters for whatever touches it on the node, not for the clients.
- A grid that can't be kept at a start (see "Keeping the entity") is built again, so the clients of that node see it
  removed and a new one. `ghost.replaceBoostFrames` shortens the pause to the download of the grid.
- A ghost whose feed stops is held where its last record ends after `ghost.maxExtrapolationMs`, and its clients see
  it stand still until the next record. The node counts it (`stale`) and logs it at most every ten seconds.
- The prediction and the hit rewind compare the wall clocks of the two nodes. A clock offset between two hosts shows
  as the ghost's speed times the offset (10 m for 100 ms at 100 m/s), ahead or behind. Nothing measures or corrects
  it yet, so the hosts of a cluster need synchronized clocks.
- A ghost can't be docked to, boarded or ground, and grids pass through it. Projectiles hit it and missiles cross to
  its node, and a blast next to it damages the real grid there (see "Hits on ghosts"). Placement puts two units on a
  contact course on one node first (see "Placement"), a pair of two regions included.
- Damage, new owners and removed, new, welded and painted blocks on the source reach a ghost within a few frames (see
  "Damage on a ghost"). Other block changes after the snapshot (bent armor, switches, doors, inventories, texts) don't
  reach a plain ghost until a detail switch rebuilds it; only a shadow follows them.
- A shadow's state is applied on the game thread in one piece: 1.8 ms for the 22-block test station (P2-GHOST-SHADOW).
  Large units will need the apply spread over frames.
- A logged-off body alone is not in the world of a node that restarts: it comes back from its save when its player
  joins.
- With `flip.carryLoose` off, floating objects and bags stay on the node in a flip; the target's unit pass adopts what
  is near it there.
- Characters, floating objects and voxels are never ghosted.
- Offline units keep their whole state in the Registry's store as base64; the converter's dry run
  ([SE-2883](https://tasks.cometworks.se/tasks/SE-2883)) measures what that costs for a live world.
