# Node control HTTP API (operational subset)

Every dedicated-server node exposes a control server at
`CLUSTER_CONTROL_BIND:CLUSTER_CONTROL_PORT` (default bind `127.0.0.1`). Binding
beyond loopback requires `CLUSTER_ADMIN_TOKEN`; requests then need
`Authorization: Bearer <token>`. All routes are rooted at `/cluster`.

### Request bodies

Version 2 of `node-control` keeps routing IDs, transfer fences and flags in the URL.
For a single value, send its UTF-8 bytes directly in the POST body. A reader
still accepts a version 1 query parameter when there is no body.

| Route | Request body |
|---|---|
| `adopt-ready`, `adopt` | The captured client view, including when restoring it to the source: Base64, or for `adopt-ready` the bytes themselves as `application/octet-stream` (SE-3241) |
| `chat-send`, `player-chat`, `shutdown-notice` | Message text |
| `profiles/cache/clear`, `grid-delete`, `global-state/publish` | Cache key, grid name or payload, respectively |
| `voxel-base-file`, `voxel-journal`, `voxel-journal-entries`, `voxel-range-hash` | Storage name |
| `zone-evacuate` | Send `name` and `exclude` as form fields. The node accepts `gridId`, `name`, `margin`, `dryRun` and `exclude` in the form or query, each at most once. |

For a zone preview, use `dryRun=1` or `dryRun=true`. Omitting the flag, setting it
to `0` or setting it to `false` requests a real evacuation. The node rejects duplicate
parameters and invalid flags with HTTP 400 before releasing or moving anything.

The node reads adoption uploads on workers so other control requests can
proceed while a client view is still arriving. The reader decodes UTF-8 as
bytes arrive and checks for stalled or incomplete uploads. It imposes no
body size limit on these routes. The client codec still checks its own lengths.

### Authentication (T-0321 multi-host)

A LAN bind listens on two prefixes, `http://127.0.0.1:<port>/cluster/` and `http://<address>:<port>/cluster/`. The
credential is decided per request from the prefix it arrived on (`ClusterNet.NodeControlAccess`):

- loopback prefix: open, as every request was on a loopback-bound node (local tools keep working);
- LAN prefix, peer routes (`global-save-file`, `voxel-base-file`, `GET partitions`, `igc-deliver`,
  `mod-deliver`, `mod-locate`, `*-execute`, `partition-of`, `voxel-journal*`, `ghost-feed`,
  `ghost-snapshot`, `ghost-subscribe`, `ghost-shadow`, `ghost-shadow-sent`, `voxel-applied`, `ghost-announce`, `ghost-hit`,
  `ghost-weapons`, `view-hold`): the join token or the admin token;
- LAN prefix, every other route: the admin token;

Nodes always dial a peer's advertised address, so two nodes of one host authenticate each other too. A refusal is
JSON `{"error", "code", "node", "epoch"}`: `credential_required` (no token, 401), `admin_scope_required` (the join
token on an admin route, 403) or `credential_rejected` (a token this node does not accept, 401). A node that gets
`credential_rejected` from a PEER reports it to `POST /registry/peer-rejections` and carries on; the same code (or
`stale_incarnation` / `node_id_retired`) from the REGISTRY makes it log the incident (token fingerprint only) and
exit through the epoch-fence path without saving.

Source of truth: `Shared/Cluster/ClusterControlServer.cs` (compiled into both node plugins)
plus `GET /cluster/self-test` and `POST /cluster/igc-test-antenna?grid=&enabled=` (sets
every antenna of a grid on or off server-side; used by operational A/B tooling).

Test-only routes live in `Test/ClusterTestPlugin`, a local plugin the scenario suite installs next
to the cluster plugins; a release deployment does not serve them. It registers them through
`ClusterControlServer.AddRouteExtension`, which runs after authorization and before the product
routes, under the same error handling.

## Node & cluster state

| Endpoint | Purpose |
| --- | --- |
| `GET /cluster/node-state` | lifecycle (`Registering`, `Serving`, `Draining`, `Failed`, ...) with detail, pid, frame, and whether the simulation is held for maintenance |
| `GET /cluster/authority-state` | WA session clock, generation, global-state sequence |
| `GET /cluster/global-state` / `POST /cluster/global-state/publish` | ordered global-state fan-out |
| `POST /cluster/chat-send?sender=` / `GET /cluster/chat-history?cursor=&limit=` | cluster chat entry and the WA-captured accepted-chat tail, used by the Gateway `/admin/v1/chat*` routes |
| `POST /cluster/player-chat?steamId=` | one server chat line to one player on this node, not in the chat history; the Gateway's cross-region notice (SE-2196). Answers `{"delivered"}`, false when the player has no identity here |
| `GET /cluster/ship-storage/takes` / `POST /cluster/ship-storage/settle?id=&take=&action=release\|consume` | World Authority only: the held ship storage takes and the admin settle of a stranded one (409 with the reason when refused), used by the Gateway `/admin/v1/ship-storage/*` routes (#1316) |
| `GET /cluster/self-test` | node-side self-test sections |
| `GET /cluster/online-players`, `GET /cluster/characters`, `GET /cluster/character-registry` | who is where |
| `GET /cluster/player-state`, `GET /cluster/control-liveness` | per-client control map; `control-liveness` also lists the watchdog's alarms and, per client, `clientSilent`: `silent gate=...` or why the SE-2836 check does not apply (`off`, `bot`, `spectator-enabled`, `creative-rights`, `dead`, `held-streaming` (SE-2953: the client has not yet created the top-most parent of what it controls, as while a big base streams in), `reassert-pending`, `no-client-state`, `no-recent-packets`, `applied`) |
| `POST /cluster/reassert-control` | re-issue control for a stuck client |
| `GET`/`PUT /cluster/config` | runtime knobs (`replica.globalFsync` (T-0397: fsync each global-save replica; `false` = kernel writeback), `replica.scrubSeconds` (T-0399: when the replication worker is idle, re-read one held global-save copy every N seconds; a copy that fails size/checksum is renamed `<name>.corrupt` and withdrawn via `POST /registry/global-saves/holders?withdraw=1`; in host-store mode only the host's lowest-id Active node scrubs; default 6, 0 = off), `wa.globalSaveSeconds` (SE-1346, read by the WORLD AUTHORITY: seconds between its Periodic global saves; default 60, at least 1), `drain.pluginStopSeconds` (SE-3353: how long a closing node waits for the stop handlers of the other plugins before it reports Empty, counted from the close; default 10, 0 = the plugins are not told), `wa.heapDumpMb` and `wa.heapLimitMb` (SE-1382, read by the WORLD AUTHORITY every 2 s: one heap dump when its managed heap first passes heapDumpMb, written next to the crash dumps (`DOTNET_DbgMiniDumpName`) or in the node's data root, Linux only, skipped when the disk has less room than the working set and 1 GB; exit 6 when the heap passes heapLimitMb, after a dump if none was written yet; defaults 12288 and 16384 (24576 before SE-1615), 0 = off), `wa.heapRecentSeconds` (SE-2726, WORLD AUTHORITY: a full collection of the last N s, the runtime's own or one the heap watch forced, gives the live heap those marks are checked against, so no collection is forced while it is under both; default 300, 0 = force one every 30 s while the counted heap is past a mark, as before), `ghost.*` (SE-2849 ghost grids, see `Docs/GhostGrids.md`), `shadow.intervalMs` and `unit.saveSeconds` (SE-2851 unit shadows and auto-saves), `flip.*` (SE-2852 unit flips), `ghost.hitToleranceCm` and `ghost.hitHistoryMs` (SE-2853 hits on ghosts; see the same doc), `missile.handover`, `missile.courseMarginMeters`, `explosion.relay`, `explosion.relayMeters`, `explosion.ghostShield` and `ghost.damageFeed` (SE-2860 missiles crossing nodes, explosions and the damage a ghost shows; the same doc), `control.clientSilentSeconds` (SE-2836: a player not promoted to SpaceMaster or above, in a world not in Creative mode, whose client has reported no entity the server agrees it controls for this many seconds, while the server holds a live body for it and the client has created that body's top-most parent (SE-2953), gets a HUD notice at half the window and a reconnect at the window, through the control-liveness rescue; skipped when the world enables spectator and for the bots of `cleanup.botSteamIds`; default 10, 0 = off), `hitch.thresholdMs`, `mainThread.logBelowSimSpeed` and `mainThread.logSeconds` (SE-3363, see "Slow game thread" below; defaults 0.95 and 60), `rotation.lifetimeSeconds` and `rotation.drainTimeoutSeconds` (SE-1168, read by the GATEWAY only, managed deployments: one recycle of the oldest serving node onto the hot spare per lifetime / n serving nodes, and the drain timeout after which it is closed; defaults 7200 and 600, lifetime 0 = off; see "Rotation" in `Docs/Gateway/ManagedDeployment.md`), `voxelReset.enabled` (SE-1595, WA: mined voxels are reset; default false), `voxelReset.ageSeconds` (172800: a planet's 64-voxel cube, or a whole asteroid, resets once nobody has edited it for this long), `voxelReset.gridMeters` (300: no reset while a unit's grid, online or offline, is this close; SE-2728: loose ore, stone, components and items, meteors and missiles don't count, and the node holding floating objects this close removes them when the reset reaches it), `voxelReset.playerMeters` (1000: nor an online player), `voxelReset.scanSeconds` (60), `voxelReset.cubesPerUpdate` (2), `voxelReset.statusSeconds` (SE-1706: 300 s between the WA's `voxel_reset status` lines), `voxel.fenceSeconds` (after a stop at T a flip's owner holds the end marker back at most N s until the target has the last rock cut near the unit, then the target refuses the unit; no unit starts, at a flip or a resume, before the node has the voxel edits near it; default 2, 0 = emergency switch, units start without the check; see `Docs/GhostGrids.md`), `voxel.compactAt` (SE-1893, WA: the daily voxel journal compaction, HH:mm on the wall clock of `voxel.compactTimeZone`, default `04:30`; empty = no daily run), `voxel.compactTimeZone` (an IANA id or `UTC`, default `Europe/Stockholm`, so 03:30 UTC in winter and 02:30 UTC in summer), `voxel.compactBytes` and `voxel.compactEntries` (per storage, defaults 67108864 bytes on disk and 5000 entries, 0 disables each limit), `voxel.compactEverySeconds` (tests: run every N s instead; default 0), `voxel.compactRetrySeconds` (cut a storage an active node held back again every N s until it reaches its base or the next run; default 600; `voxel.compactCatchUpSeconds` (SE-2726: a daily run the World Authority missed because it was down at `voxel.compactAt`, as in a daily restart, starts N s after it is up again; the last run's time is kept in `cluster/voxel/last-compaction` under its data root; default 600, 0 = the missed run waits for the next day); each run logs `voxel_compact done=true` with entries and bytes before and after, save and wall time and the blocking nodes, and `GET /voxel-journal-status` on the WA shows `retainedEntries`, `retainedBytes`, `retainedDiskBytes`, `retainedStubs`, `lastCompactionAgeSeconds` and `compaction`), `drops.maxActive` (#1443, read by the WORLD AUTHORITY: at most this many container drops active cluster-wide, online or in an offline unit, until opened or past their vanilla removal deadline; a drop that falls due at the cap is skipped, not queued; default 5, 0 = no cap; SE-1146: the World Authority also deletes the oldest drop GPS markers over the cap, and any marker held longer than vanilla keeps a drop; see `ClusterConfig.cs`, `GET /drop-container-status` and `GET /drop-container-gps`), `gps.cappedNames` and `gps.maxPerName` (SE-2000, read by the WORLD AUTHORITY every second: per player, at most maxPerName GPS entries of each name in cappedNames, a comma list matched in any letter case; the oldest go first, and the first sweep after a boot trims the backlog; defaults `Wreck Detector Ping` (the MES wreck encounters' broadcast marker) and 5, 0 = no cap, `voxelRegions.enabled` (SE-2534: a client whose OctahedronMod said Hello gets planets without content and keeps the one it generated; the node announces the hashes of the edited 16^3 regions near it and sends the ones it asks for, see `Shared/Cluster/VoxelRegions/VoxelRegionService.cs`; default `true`, `false` = every client gets the vanilla planet payload), `voxelRegions.range` (metres around the player whose edited regions are announced; default 0 = the world's sync distance), `voxelRegions.bytesPerSecond` (region data per client; default 131072)); PUT merges a flat `{key: value}` object, rejects unknown keys, returns `{revision, values}`. `unit.placement` (see `Docs/GhostGrids.md`) is on by default. The partitions' knobs are retired (`ClusterConfig.Retired`, SE-2946): a PUT or fan-out that still sets one is applied without it, so a deployment config written before SE-2946 keeps working. Normally driven by the Gateway's `/admin/v1/handover-config` (fan-out + registration + heartbeat pull), never the game thread. A fan-out the node refused for a key its build does not know (the registry keeps a newer release's keys after a rollback) is applied by the heartbeat pull within a second, without that key; the World Authority pulls too since SE-2036 |
| `GET /cluster/hitches` | game-thread frames over `hitch.thresholdMs`. Each record still has the handover phase fields (phase, transfer id, partition, phase ms) for Registries before SE-2946; they are always `none`, null, 0 and 0 |

## Node load and units

| Endpoint | Purpose |
| --- | --- |
| `GET /cluster/partitions` | the node's load report, which the Gateway's unit loop reads every pass: `simulationRatio` (1 while the node is dormant), `threadLoad`, `unitsLoadUs`, `freeMemoryMb` (of the host, SE-3262), `syncDistance`, `margin` (`partition.margin`, the co-location envelope around the units), `encounters` (the World Authority's encounter deadlines), and `partitions`, always an empty array for Registries before SE-2946. The route keeps its name |
| `GET /cluster/partition-of?entity=ID` | `{entity, partition, unit}`: the unit the entity is in (0: none). `partition` is always 0, kept for Registries before SE-2946 |
| `POST /cluster/adopt`, `POST /cluster/adopt-ready` | adoption of a client view on the target or its restoration on the source (the character follow of a flip). The node adopts whichever session of the client it has, so the Gateway asks only while the captured session is open, and holds the client's next join while a request runs (SE-3167). With `change=<id>`, one id per change of the node (SE-3241): when the client isn't ready yet (503), the node holds the view for a minute, and the same request with `&held=true` and no body asks again; 410 when the node has no view of that change. A change that was adopted already is answered with 200 and not adopted again, so the Gateway can ask again after a lost answer |
| `POST /cluster/character-release?...&keep=true&small=true` | with `small=true` the answer is `application/octet-stream`: the JSON without `state`, a line end, and the view in the form CHV3. The Gateway asks for it when the target says `smallViews` in `GET /cluster/keep-view` (SE-3241) |

### Ghost grids

SE-2849, see `Docs/GhostGrids.md`.

| Route | |
| --- | --- |
| `POST /cluster/ghost-watch?source=node&grid=id[&detail=auto\|full\|shell][&keepIds=true]`, `DELETE /cluster/ghost-watch[?grid=id]` | ghost a grid another node simulates, or drop one or all ghosts |
| `GET /cluster/ghosts[?reset=true][&samples=true]` | the ghosts, the subscribers, and the cost and feed counters of both sides |
| `GET /cluster/ghost-snapshot`, `POST /cluster/ghost-subscribe`, `POST /cluster/ghost-feed` | peer routes (channel N12): the grid's builder, the viewer's subscription, the movement records |
| `POST /cluster/voxel-applied` | peer route: body `{storage: sequence}`, answers `true` once this node has applied the voxel journal up to there; a flip's source asks before it sends the end marker |
| `POST /cluster/ghost-shadow`, `GET /cluster/ghost-shadow-sent?unit=` | peer routes (N12, SE-2851): a state of a granted unit for the target's shadow, and the state the target acknowledged last |
| `GET /cluster/ghost-shadow-check?unit=` | the handover gate between this node's shadow of a unit and the owner's state: `{equal, residuals, stamp, blocks}` |
| `GET /cluster/units` | the node's unit states: role, epoch, decisions seen, grant taken, and the role changes with their wall times |
| `POST /cluster/unit-flip?unit=`, `GET /cluster/unit-flips` | flip a granted unit to its target (SE-2852); the flips in progress, stopped units held and the flip counters |
| `POST /cluster/ghost-announce` | peer route (N12, SE-2852): the owner's announcement of T, acked by the target's shadow |
| `POST /cluster/ghost-hit`, `GET /cluster/ghost-hits` | a hit on the ghost of a grid simulated here, a peer route (N12, SE-2853); the hit counters |
| `POST /cluster/ghost-weapons`, `GET /cluster/ghost-missiles` | one frame's batch from another node: missiles on course for a grid simulated here, explosions, the ends and turns of missiles this node's clients fly, and the damage its ghosts show, a peer route (N12, SE-2860); the counters. See "Missiles" and "Explosions" in `Docs/GhostGrids.md` |

### Per-grid cost

SE-2483. Each unit grid's measured simulation cost on this node, in microseconds per wall-clock second, smoothed over about 10 s like the unit's load: the time of its own update calls, its blocks', subparts' and game logic components' such as a programmable block's script (charged to the grid), and its share of the physics step if its body is active. Placement reads it, and plugins on the node read it in-process through an AppDomain data slot, without referencing the cluster assembly:

| Slot | Delegate | Answer |
| --- | --- | --- |
| `CometWorks.Cluster.GridCost.v1` | `Func<long, double>` | an entity's cost as above, -1 when it is not a unit's grid on this node or not sampled yet |

The slot answers from the last sample on any thread.

### Slow game thread

SE-3363. The figures above hold what the grids' own updates cost, not everything the game thread does. A node below `mainThread.logBelowSimSpeed` (default 0.95, 0 = off) logs where that thread's time went, for a window of 10 s and at most once every `mainThread.logSeconds` (default 60, at least 5). The first slow window only starts the sampling, so a slowdown needs about 20 s to show. A dormant spare logs nothing.

`[ClusterPlugin] slow_main_thread sim=0.71 seconds=10 ms_per_s: idle=0 other=21 network_in=8 ... cluster=35 of_it: gc=12/3 cpu=880 queued=60 grids=ID:ms,... types=MyThrust:ms,... session=MySessionComponent:ms,...`

- `ms_per_s`: milliseconds per second of wall time. A part doesn't include the parts it calls, so they add up to 1000.

| Part | Time in |
| --- | --- |
| `idle` | the wait for the next frame |
| `network_in`, `replication` | messages from clients; state and streaming to clients |
| `callbacks` | results of parallel jobs and calls queued for the game thread |
| `entities`, `entities_parallel` | the serial entity updates; the parallel ones, with the wait for the workers |
| `scripts` | programmable blocks on the game thread |
| `physics_step`, `physics` | the Havok step with the wait for its threads; the rest of the physics update |
| `components` | session components, those of mods included |
| `cluster` | this plugin's own update |
| `other` | the rest of the frame, other plugins' updates included |

- `of_it`: overlaps the parts. `gc` is the time stopped for garbage collection and the number of collections, `cpu` the time the thread ran, `queued` its wait for a free core (both Linux only).
- `grids`, `types`, `session`: the five most expensive grids (entity ids), entity types and session components, in ms/s on the game thread. They come from every 7th frame, so read them as estimates.

### Loose heads

Inside the world bounds, vanilla trash skips linked grids and grids in arrival grace: a unit's grids and loose entities for `unit.arrivalGraceSeconds` (60 s) after a flip, load or resume starts them on the node, while their mechanical links form again (SE-2961). It rechecks before removal and cancels any pending countdown if the grid is protected. Loose wheels and rotor, piston and hinge heads get `cleanup.looseHeadGraceSeconds` (300 by default, 0 to disable the grace) to reattach. The timer starts on detach. Each node keeps it in memory, so a loose head gets a fresh grace period when first seen after a restart or a unit's flip. For a loose head carrying other blocks, the first vanilla removal attempt starts one more interval of the same length so a player can reconnect. Retries do not extend it. Outside world limits vanilla can remove a complete physical group immediately, with the same checks against taking part of a logical or mechanical group.

## Saves

| Endpoint | Purpose |
| --- | --- |
| `POST /cluster/global-save-capture`, `GET /cluster/global-save-file` | WA global saves |

A unit's auto-saves go to the Registry (`POST /registry/units/save`), see `Docs/GhostGrids.md`.

## World state

| Endpoint | Purpose |
| --- | --- |
| `GET /cluster/respawn-points`, `/respawn-cooldown`, `POST /cluster/respawn-execute` | respawn registry; `respawn-execute` spawns the pod of a client the Gateway switched here (WA-6), and refuses a medbay respawn, which summons its unit instead. `points` is the offline units' points (`UnitRespawns`) overlaid by the nodes' live reports, live winning per respawn entity; `live` and `offline` count each list. Since SE-1869 they travel as two global-state subsystems: `respawns` (live, a change of only positions and oxygen at most every `respawns.motionPublishSeconds`) and `respawns-offline` (published only when it changes) |
| `POST /cluster/lobby-anchor` | `locate` a grid this node owns, `probe` the Gateway's candidate sites, `inspect` a station, `move` a grid at the unit epoch the Gateway located it at (converting a ship to a station), or `create` a reserved grid ID on a serving regular node epoch. A move or creation takes an explicit position or the first candidate site inside the world and free of entities. With `dedicated`, reports pending until the station is the only grid of its unit; the Gateway then waits for a save of the unit newer than the move. A ready reply carries `spawn`, the [guest landing](Lobby.md#guest-landing) at that moment. See [lobby administration](Lobby.md). A station outside the units stays pending until the unit pass gives it a unit of its own, and a move of one is refused. |
| `POST /cluster/teleport` | server-side teleport |
| `POST /cluster/grid-delete?entityId=` | #1334: remove an unpiloted grid on its owning node, as the trash collector does; the UTF-8 body must equal the grid's display name. Refused (`deleted=false` with a `reason`) when the grid is not here, closing, not top-level, inside the first `gridDelete.linkSettleSeconds` (60) of its arrival grace (SE-1317: not the whole 300 s of a unit load), has a seated pilot, is controlled by an online player or is mechanically attached to other grids. Fleet sweep: `Tools/leftover-ship-sweep.py` |
| `GET /cluster/bot-ships` | SE-1316: the bot ship cleanup on this node (`cleanup.botShips`, off by default): its mode, the newest finished registry backup it knows (`backupAt`, from the NPC census), the idle time, its counters, and every bot ship here (a top-level grid whose block owners all have a Steam ID of `cleanup.botSteamIds`) with its owners, position, last use (unix seconds, carried in the grid's builder through flips and unit saves) and whether that backup holds it abandoned. Use it to check a `dryrun` before switching to `on` |
| `GET|POST /cluster/time-of-day`, `GET /cluster/weather` | environment |
| `GET /cluster/antenna-graph`, `GET /cluster/position-registry` | topology info |
| `GET /cluster/ship-antennas` | what the ship-antenna rule is doing: rule, thresholds, reconcile passes, writes, failures, grids tracked and how many are on |
| `GET /cluster/voxel-storages`, `POST /cluster/voxel-journal`, `POST /cluster/voxel-journal/append`, `GET /cluster/voxel-journal-tails`, `POST /cluster/voxel-journal-entries`, `GET /cluster/voxel-journal-status`, `POST /cluster/voxel-base-file`, `POST /cluster/voxel-compact`, `POST /cluster/voxel-range-hash` | Voxel journal and bases. Routes that read a storage name from the POST body also accept legacy GET requests with `storage` in the query. |
| `POST /cluster/voxel-journal?after=&max=` | SE-1946: with `max`, up to that many entries after `after` in one body (magic `VJB1`, then each entry as an int32 length and its bytes, at most 8 MiB); without it, the next entry alone. 204 when there is none. A World Authority from before SE-1946 ignores `max` and answers with one entry, which the node reads as such. |
| `POST /cluster/voxel-journal/append?node=&epoch=` | SE-2445: a node names the Registry epoch that wrote the entry. The World Authority answers 409 `voxel-epoch-fenced: ...` when the Registry has that epoch as Dead (its row is Dead, or the epoch is at or below the row's `DeadEpoch`, the last epoch of the node that died or was replaced while live), and the node drops the entry. Without the query (an entry a 0.3.5x node wrote, or a 0.3.5x node) the entry is accepted as before; a World Authority from before SE-2445 ignores the query. The node's outbox keeps the epochs in `cluster/voxel/outbox/epochs`, a line `first-id epoch` per epoch change, and drops its entries when the Registry fences the node. |
| `GET /cluster/validation-failures` | the game's failed event validations (`MyMultiplayerServerBase.GetFailedValidations`) |
| `GET /cluster/block-integrity` | per-block integrity probe |
| `POST /cluster/igc-test-antenna?grid=&enabled=`, `POST /cluster/mod-deliver`, `GET /cluster/mod-status` | scripting/modding channels |
| `GET /cluster/mod-locate?entity=ID` | #1280: this node's view of an entity for the mod channel's owner routing, `{entity, residence}` with residence `Local`, `Frozen`, `Unowned` or `Absent`; Docs/ModChannel.md |
| `GET /cluster/mod-compat` | T-0242: this process's per-mod class, placement and load record, and its mod file-write counters (`storageWrites`); Docs/ModCompat.md |

## Offline profiles

An offline unit's save carries the offline profiles its node captured when it unloaded the unit, and the wake
models them (`Shared/Cluster/Offline`, see "Offline units" in `Docs/GhostGrids.md`).

| Endpoint | Purpose |
| --- | --- |
| `GET /cluster/offline/admin` | `{capability, cache}`: the offline capability (`v1`) and the state of the offline rate cache |
| `POST /cluster/profiles/cache/clear` | Send the cache key in the UTF-8 body. For an epoch check, pass both `expectedEpoch` and `operation` in the query. |
| `POST /cluster/trigger/save` | save every unit the node simulates on its next auto-save passes, changed or not, within the `unit.savesPerSecond` and `unit.saveBytesPerSecond` budget. Answers `{task, queued, pending}`: the unit ids queued, and how many units the node took too recently to save yet (their first save follows within 5 s). Queues nothing while `unit.saveSeconds` is 0 |
| `POST /cluster/trigger/compact` | run the World Authority's voxel journal compaction now |

These routes use the existing admin-route authorization described above.
