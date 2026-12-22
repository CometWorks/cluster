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
| `capture` | Comma-separated client IDs. A clientless capture still uses GET. |
| `import` with `clients=body` | The first line of the compressed prepare holds the client IDs, followed by LF and the network state. The sector follows the prepare as before. |
| `adopt-ready`, `adopt` | The captured client view, including when restoring it to the source |
| `commit` | Comma-separated dropped client IDs, if any |
| `chat-send`, `player-chat`, `shutdown-notice` | Message text |
| `profiles/cache/clear`, `grid-delete`, `global-state/publish` | Cache key, grid name or payload, respectively |
| `save-file` | Proxied location. The same value goes to grant validation and file selection. Use GET for a local read by ID. |
| `voxel-base-file`, `voxel-journal`, `voxel-journal-entries`, `voxel-range-hash` | Storage name |
| `zone-evacuate` | Send `name` and `exclude` as form fields. The node accepts `gridId`, `name`, `margin`, `dryRun` and `exclude` in the form or query, each at most once. |

For a zone preview, use `dryRun=1` or `dryRun=true`. Omitting the flag, setting it
to `0` or setting it to `false` requests a real evacuation. The node rejects duplicate
parameters and invalid flags with HTTP 400 before releasing or moving anything.

The node reads adoption uploads on workers so other control requests can
proceed while a client view is still arriving. The reader decodes UTF-8 as
bytes arrive and checks for stalled or incomplete uploads. It imposes no
body size limit on these routes. The capture format and client codec still
check their own lengths.

### Authentication (T-0321 multi-host)

A LAN bind listens on two prefixes, `http://127.0.0.1:<port>/cluster/` and `http://<address>:<port>/cluster/`. The
credential is decided per request from the prefix it arrived on (`ClusterNet.NodeControlAccess`):

- loopback prefix: open, as every request was on a loopback-bound node (local tools keep working);
- LAN prefix, peer routes (`global-save-file`, `voxel-base-file`, `snapshot`, `GET partitions`, `igc-deliver`,
  `mod-deliver`, `mod-locate`, `*-execute`, `partition-of`, `voxel-journal*`, `ghost-feed`,
  `ghost-snapshot`, `ghost-subscribe`, `ghost-shadow`, `ghost-shadow-sent`, `ghost-announce`, `ghost-hit`): the join token or the admin token;
- LAN prefix, every other route: the admin token;
- grant routes (`save-file`, `prepare-import`, `import`): the one-time registry grant, as before.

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
| `GET /cluster/status` | node role, phase, partitions, sim speed |
| `GET /cluster/node-state` | lifecycle (`Registering`, `Serving`, `Draining`, `Failed`, ...) with detail; `catalogueLag` lists owned partitions whose newest local save is more than three save intervals ahead of the newest catalogued one (SE-2345, a `cluster status` problem) |
| `GET /cluster/authority-state` | WA session clock, generation, global-state sequence |
| `GET /cluster/global-state` / `POST /cluster/global-state/publish` | ordered global-state fan-out |
| `POST /cluster/chat-send?sender=` / `GET /cluster/chat-history?cursor=&limit=` | cluster chat entry and the WA-captured accepted-chat tail, used by the Gateway `/admin/v1/chat*` routes |
| `POST /cluster/player-chat?steamId=` | one server chat line to one player on this node, not in the chat history; the Gateway's cross-region notice (SE-2196). Answers `{"delivered"}`, false when the player has no identity here |
| `GET /cluster/ship-storage/takes` / `POST /cluster/ship-storage/settle?id=&take=&action=release\|consume` | World Authority only: the held ship storage takes and the admin settle of a stranded one (409 with the reason when refused), used by the Gateway `/admin/v1/ship-storage/*` routes (#1316) |
| `GET /cluster/diag` | node-local diag section (the Gateway aggregates these) |
| `GET /cluster/self-test` | node-side self-test sections (membership, save containers, ...) |
| `GET /cluster/online-players`, `GET /cluster/characters`, `GET /cluster/character-registry` | who is where |
| `GET /cluster/player-state`, `GET /cluster/client-state`, `GET /cluster/control-liveness` | per-client control map; `control-liveness` also lists the watchdog's alarms and, per client, `clientSilent`: `silent gate=...` or why the SE-2836 check does not apply (`off`, `bot`, `spectator-enabled`, `creative-rights`, `dead`, `held-streaming` (SE-2953: the client has not yet created the top-most parent of what it controls, as while a big base streams in), `reassert-pending`, `no-client-state`, `no-recent-packets`, `applied`) |
| `POST /cluster/reassert-control` | re-issue control for a stuck client |
| `GET`/`PUT /cluster/config` | runtime handover knobs (`tee.async`, `import.entitiesPerFrame`, `import.mode` = `legacy`|`staged`, `import.stageWorkers` (staged: how many entities a node builds at once off the game thread, all imports together; 0 = on the game thread in the activate frame; default 1 since SE-1313, as overlapping builds corrupt statics that game, mod and plugin code writes during Init), `import.stagePlainWorkers` (SE-2331, staged: how many builds of plain grids may run at once beside those; a grid is plain when only base-game code runs in its Init: no mod game logic on it or its block types, base-game block definitions, no plugin patch on its blocks' classes or on the grid's Init path; the `handover_import` line then carries `stagePlain` and `stageSerialWhy`; default 1 = off), `import.activatePerFrame` (staged: entities per activate frame, 0 = one frame; default 20; see `Docs/ImportActivateSlices.md`), `import.activateBudgetMs` (sliced activate only: a slice also stops before the group that would take its estimated MyEntities.Add ms past this budget, estimate = the previous slice's Add ms per cost unit (a block, an entity counting as 75 blocks), an import's first slice the node's running average; never larger than the count cap, at least one whole group; default 50 since SE-1908, 0 = the count cap alone; see `Docs/ImportActivateSlices.md`), `import.activateMsPerSecond` (T-0392, sliced activate only: the node spends at most N ms of measured activation game-thread time per rolling second across all its imports, a frame that does not fit waits, slices sized to the remaining allowance, oldest import first, forced once the node's pacing waits in the last 10 s exceed 2 s; default 0 = no frame waits; see `Docs/ImportActivateSlices.md`), `import.warmup`, `replica.globalFsync` (T-0397: fsync each global-save replica; `false` = kernel writeback), `replica.scrubSeconds` (T-0399: when the replication worker is idle, re-read one held global-save copy every N seconds; a copy that fails size/checksum is renamed `<name>.corrupt` and withdrawn via `POST /registry/global-saves/holders?withdraw=1`; in host-store mode only the host's lowest-id Active node scrubs; default 6, 0 = off), `wa.globalSaveSeconds` (SE-1346, read by the WORLD AUTHORITY: seconds between its Periodic global saves; default 60, at least 1), `wa.heapDumpMb` and `wa.heapLimitMb` (SE-1382, read by the WORLD AUTHORITY every 2 s: one heap dump when its managed heap first passes heapDumpMb, written next to the crash dumps (`DOTNET_DbgMiniDumpName`) or in the node's data root, Linux only, skipped when the disk has less room than the working set and 1 GB; exit 6 when the heap passes heapLimitMb, after a dump if none was written yet; defaults 12288 and 16384 (24576 before SE-1615), 0 = off), `wa.heapRecentSeconds` (SE-2726, WORLD AUTHORITY: a full collection of the last N s, the runtime's own or one the heap watch forced, gives the live heap those marks are checked against, so no collection is forced while it is under both; default 300, 0 = force one every 30 s while the counted heap is past a mark, as before), `presync.enabled` (read by the Gateway), `presync.ttlSeconds`, `ghost.*` (SE-2849 ghost grids, see `Docs/GhostGrids.md`), `shadow.intervalMs` and `unit.saveSeconds` (SE-2851 unit shadows and auto-saves), `flip.*` (SE-2852 unit flips), `ghost.hitToleranceCm` and `ghost.hitHistoryMs` (SE-2853 hits on ghosts; see the same doc), `delta.appliers`, `release.closePerFrame`, `control.clientSilentSeconds` (SE-2836: a player not promoted to SpaceMaster or above, in a world not in Creative mode, whose client has reported no entity the server agrees it controls for this many seconds, while the server holds a live body for it and the client has created that body's top-most parent (SE-2953), gets a HUD notice at half the window and a reconnect at the window, through the control-liveness rescue; skipped when the world enables spectator and for the bots of `cleanup.botSteamIds`; default 10, 0 = off), `hitch.thresholdMs`, `partition.transferBand` (T-0339 C2: a split-off piece may transfer into a partition whose nearest member is D <= gap < min(split distance, D + piece speed x `partition.transferBandSeconds`); default `true` since the r116 A/B, `false` = design C), `partition.transferBandSeconds` (default 60), `partition.mergeHoldoffSeconds` (T-0339 merge hold-off: for this many seconds after a split its pieces are not merged back with each other unless their nearest members are under D/2; merges with any other partition, atomic links and touching grids are unaffected; read every membership pass; default 0 = off; counters `heldMerges`/`heldMergePairs` in `GET /cluster/partitions`, log line `topology merge_holdoff`), `partition.oversizeMembers` (#1300: a partition with more members than this splits at a shorter distance than the split distance, 1000 m less at a time down to D + `partition.margin` (the co-location envelope, 4000 m at the defaults; #1305), until every piece holds at most this many members; the first cut that fits wins, and a compact group stays whole; the split's `topology` line says `oversize split`; SE-2389: a merge or transfer that would make a partition over this many members is refused unless the grids are attached or touching, and counts in `refusedMerges`; read every membership pass; default 150, 0 = off), `partition.costTop` (SE-2483: how many of a partition's costliest members its report lists under `cost`; default 10, 0 = none), `partition.bridgeLoadUs` (SE-2483: a partition over this many sim-us/s, or over `partition.oversizeMembers` members, gets a `bridge` in its report; default 300000, 0 = only the member trigger), `partition.bridgeSeconds` (SE-2483: a bridge is computed again once it is this old; default 30), `partition.splitHysteresisSeconds` (T-0339 split hysteresis: a split that would give a piece a NEW id while the piece is closing on a standing partition - nearest gap >= D, falling faster than 1 m/s since the previous pass, reaching D at that rate before the hold runs out - keeps that piece in its partition and transfers it there once it is within reach; the split is made as before once no new piece is closing or N s after the first held pass; other new pieces split off as before; needs `partition.transfer`; read every membership pass; default 0 = off; counters `hysteresis*` in `GET /cluster/partitions`, log line `topology split_hysteresis`), `retention.archiveFileDays` (T-0400, read by the GATEWAY only: files of the saves of partitions archived more than this many days ago are deleted from the per-host stores and, T-0412, by their live holder node from its own data dir, rows kept; default 7, 0 = off; see `Docs/Gateway/StateDurability.md`), `rotation.lifetimeSeconds` and `rotation.drainTimeoutSeconds` (SE-1168, read by the GATEWAY only, managed deployments: one recycle of the oldest serving node onto the hot spare per lifetime / n serving nodes, and the drain timeout after which it is closed; defaults 7200 and 600, lifetime 0 = off; see "Rotation" in `Docs/Gateway/ManagedDeployment.md`), `lookahead.maxSpeed` (read by the GATEWAY only: the highest member speed in m/s that the co-location and offline-wake velocity lookahead counts, a pair's closing speed capped at twice it; default 100, the vanilla top speed; set it to the world's top speed when a mod raises it), `diag.importAddTimers` (T-0401: time the parts of each staged import activation's MyEntities.Add and append `add*` fields to the activation's `handover_phase` line, and on the source the release's close sequence as `rel*` fields on the `release`/`release_close` line; log-only; default `true`; see `Docs/ImportActivateSlices.md`), `diag.gridAddTraceImports` (T-0401: `false` (default) = GridAddTrace skips the staged import activation's adds; `true` = trace them as before), `import.deferPhysics` (T-0401 fix: `true` = a handover import Adds a grid without a seated pilot with its physics and its hierarchy children's bodies (a connector's detector, block subparts) already disabled, so the Add creates/reorders no Havok cluster that the freeze would throw away; the commit's thaw enables it as recorded; with `diag.importAddTimers` the thaw logs `handover_thaw` with `deferred`/`deferredChildren`/`notDeferred`/`notDeferredBy` and the `add*` timers, `deferPhysics` = the transfer's own mode and `knobAtThaw` = the knob when it thawed; default `true` since 2026-10-08, `false` = as before), `import.keepAsleep` (SE-1272: `true` = the source names the dynamic grids Havok has asleep at capture (plugin-state key `cluster.asleep`), and the commit's thaw puts them back to sleep, again two frames later for the ones the first physics step woke that are still at rest, so a resting pile does not wake on every handover; `handover_thaw` logs `keptAsleep`, and `keep_asleep_check` ten frames later logs `asleepArrivals`/`awakeNow`/`awake2`/`slept2`/`awake10` with the knob on or off; default `true`, `false` = as before), `diag.importAddClusterTrace` (T-0401 follow-up: one `import_add_cluster_op` log line per Havok cluster create/reorder inside a timed import Add or thaw, naming the added entity and the body whose activation caused it; log-only; default `false`), `voxelReset.enabled` (SE-1595, WA: mined voxels are reset; default false), `voxelReset.ageSeconds` (172800: a planet's 64-voxel cube, or a whole asteroid, resets once nobody has edited it for this long), `voxelReset.gridMeters` (300: no reset while a partition member, online or offline, is this close; SE-2728: loose ore, stone, components and items, meteors and missiles don't count, and the node holding floating objects this close removes them when the reset reaches it), `voxelReset.playerMeters` (1000: nor an online player), `voxelReset.scanSeconds` (60), `voxelReset.cubesPerUpdate` (2), `voxelReset.statusSeconds` (SE-1706: 300 s between the WA's `voxel_reset status` lines), `voxel.fenceSeconds` (SE-2263: a handover's source names, per voxel storage its grids are in, the journal sequence it has applied or had acknowledged and its last entry still on the way to the World Authority (plugin-state key `cluster.voxelFence`), after publishing their dirty ranges; the target waits up to N s after the import, before it answers and the Gateway commits, until its replica holds all of that, then logs `voxel_fence ... waited_ms=... met=...`; the wait holds the target's control thread and must stay under the Gateway's import deadline (10 s plus the body's allowance); default 5, 0 = no wait; counters `fence` in `GET /voxel-journal-status`), `voxel.compactAt` (SE-1893, WA: the daily voxel journal compaction, HH:mm on the wall clock of `voxel.compactTimeZone`, default `04:30`; empty = no daily run), `voxel.compactTimeZone` (an IANA id or `UTC`, default `Europe/Stockholm`, so 03:30 UTC in winter and 02:30 UTC in summer), `voxel.compactBytes` and `voxel.compactEntries` (per storage, defaults 67108864 bytes on disk and 5000 entries, 0 disables each limit), `voxel.compactEverySeconds` (tests: run every N s instead; default 0), `voxel.compactRetrySeconds` (cut a storage an active node held back again every N s until it reaches its base or the next run; default 600; `voxel.compactCatchUpSeconds` (SE-2726: a daily run the World Authority missed because it was down at `voxel.compactAt`, as in a daily restart, starts N s after it is up again; the last run's time is kept in `cluster/voxel/last-compaction` under its data root; default 600, 0 = the missed run waits for the next day); each run logs `voxel_compact done=true` with entries and bytes before and after, save and wall time and the blocking nodes, and `GET /voxel-journal-status` on the WA shows `retainedEntries`, `retainedBytes`, `retainedDiskBytes`, `retainedStubs`, `lastCompactionAgeSeconds` and `compaction`), `drops.maxActive` (#1443, read by the WORLD AUTHORITY: at most this many container drops active cluster-wide, online or in an offline partition, until opened or past their vanilla removal deadline; a drop that falls due at the cap is skipped, not queued; default 5, 0 = no cap; SE-1146: the World Authority also deletes the oldest drop GPS markers over the cap, and any marker held longer than vanilla keeps a drop; see `ClusterConfig.cs`, `GET /drop-container-status` and `GET /drop-container-gps`), `gps.cappedNames` and `gps.maxPerName` (SE-2000, read by the WORLD AUTHORITY every second: per player, at most maxPerName GPS entries of each name in cappedNames, a comma list matched in any letter case; the oldest go first, and the first sweep after a boot trims the backlog; defaults `Wreck Detector Ping` (the MES wreck encounters' broadcast marker) and 5, 0 = no cap, `voxelRegions.enabled` (SE-2534: a client whose OctahedronMod said Hello gets planets without content and keeps the one it generated; the node announces the hashes of the edited 16^3 regions near it and sends the ones it asks for, see `Shared/Cluster/VoxelRegions/VoxelRegionService.cs`; default `true`, `false` = every client gets the vanilla planet payload), `voxelRegions.range` (metres around the player whose edited regions are announced; default 0 = the world's sync distance), `voxelRegions.bytesPerSecond` (region data per client; default 131072)); PUT merges a flat `{key: value}` object, rejects unknown keys, returns `{revision, values}`. Normally driven by the Gateway's `/admin/v1/handover-config` (fan-out + registration + heartbeat pull), never the game thread. A fan-out the node refused for a key its build does not know (the registry keeps a newer release's keys after a rollback) is applied by the heartbeat pull within a second, without that key; the World Authority pulls too since SE-2036 |
| `GET /cluster/handover-stats` | last 256 handover phases with game-thread hold ms and sub-steps, plus per-phase p50/p95/max |
| `GET /cluster/hitches` | game-thread frames over `hitch.thresholdMs` with the handover phase/transfer active at the time (`none` = not a handover) |

## Partition lifecycle & handover

| Endpoint | Purpose |
| --- | --- |
| `GET /cluster/partitions`, `GET /cluster/partition-of?entity=ID` | membership; the partitions report also carries `refusedMerges` (last pass), `heldMerges` (sibling pairs the last pass held off under `partition.mergeHoldoffSeconds`) `heldMergePairs` (sibling pairs held off at least once since the node started) and `deferredSplits` (T-0339: layouts whose members the last pass found in two or more split groups but did not split or transfer - locked, pinned or no fresh id; each logged as `topology split_deferred partition=<id> reason=<hold-closed|hold-registry|unowned|frozen|registry-pending|held-id|pending|no-ids> groups=<n> sinceS=<s>` once per layout and reason, again every 60 s while it lasts; a split held by the hysteresis is NOT a deferral and is never listed), `hysteresisHeld` (layouts the last pass held under `partition.splitHysteresisSeconds`), and since the node started `hysteresisHeldTotal` (holds started), `hysteresisTransferred` (holds that ended with the piece transferred, no new id), `hysteresisExpired` (ended at N s, split made) and `hysteresisReleased` (ended because no new piece was closing any more, or the partition was no longer due); each hold logs `topology split_hysteresis partition=<id> piece=<members> target=<id or -> gapM=<m> closingMps=<m/s> outcome=<held|transferred|expired|not-closing|cleared> heldS=<s>` when it starts and when it ends; per partition also `cost` and `bridge`, see [Per-grid cost and bridges](#per-grid-cost-and-bridges) |
| `POST /cluster/capture`, `/commit`, `/discard`, `/release`, `/remove`, `/thaw` | fenced handover transaction steps; `capture?presync=ID` answers with the delta against baseline ID (kind-3 sector, see `Plan/HandoverDelta.md`), `&full=true` the full capture |
| `GET /cluster/snapshot?partition=P` | the partition's builders without a freeze (kind-1 MPS1 file); keeps the per-entity bytes as a baseline for `presync.ttlSeconds`; `X-Presync-Id` header names it |
| `POST /cluster/presync?partition=P&source=host:port` | target pulls the source's snapshot and stages dormant entities for the delta import; `{presyncId, entities, staged, kept, totalWallMs}`; one stage per partition, replaced by a newer one, dropped after `presync.ttlSeconds` |
| `POST /cluster/adopt`, `POST /cluster/adopt-ready` | adoption on the target or restoration on the source |
| `GET /cluster/export`, `POST /cluster/import`, `POST /cluster/prepare-import` | partition state transfer |
| `GET /cluster/tee-status?transferId=` | `tee.async`: whether the capture's durable tee is catalogued yet (`known=false` when the tee was awaited inside capture); the Gateway waits on it before activating |

### Ghost grids

SE-2849, see `Docs/GhostGrids.md`.

| Route | |
| --- | --- |
| `POST /cluster/ghost-watch?source=node&grid=id[&detail=auto\|full\|shell]`, `DELETE /cluster/ghost-watch[?grid=id]` | ghost a grid another node simulates, or drop one or all ghosts |
| `GET /cluster/ghosts[?reset=true][&samples=true]` | the ghosts, the subscribers, and the cost and feed counters of both sides |
| `GET /cluster/ghost-snapshot`, `POST /cluster/ghost-subscribe`, `POST /cluster/ghost-feed` | peer routes (channel N12): the grid's builder, the viewer's subscription, the movement records |
| `POST /cluster/ghost-shadow`, `GET /cluster/ghost-shadow-sent?unit=` | peer routes (N12, SE-2851): a state of a granted unit for the target's shadow, and the state the target acknowledged last |
| `GET /cluster/ghost-shadow-check?unit=` | the handover gate between this node's shadow of a unit and the owner's state: `{equal, residuals, stamp, blocks}` |
| `GET /cluster/units` | the node's unit states: role, epoch, decisions seen, grant taken, and the role changes with their wall times |
| `POST /cluster/unit-flip?unit=`, `GET /cluster/unit-flips` | flip a granted unit to its target (SE-2852); the flips in progress, stopped units held and the flip counters |
| `POST /cluster/ghost-announce` | peer route (N12, SE-2852): the owner's announcement of T, acked by the target's shadow |
| `POST /cluster/ghost-hit`, `GET /cluster/ghost-hits` | a hit on the ghost of a grid simulated here, a peer route (N12, SE-2853); the hit counters |

### Per-grid cost and bridges

SE-2483. Each partition row of `GET /cluster/partitions` (and of the `post-commit partitions` log line) carries:

- `cost`: the partition's costliest members, costliest first, at most `partition.costTop` (10), each `{"id": entity, "us": n}`. `us` is the member's measured simulation cost on this node in microseconds per wall-clock second, smoothed over about 10 s like `simLoadUs`: the time of its own update calls, its blocks', subparts' and game logic components' such as a programmable block's script (charged to the grid since SE-2483), and its share of the physics step if its body is active. Members under 1 us/s are left out. The rows add up to less than `simLoadUs`, which also spreads the node's unattributed background over the members by count.
- `bridge`: `null`, unless the partition has more than `partition.oversizeMembers` members (`"reason": "members"`), more than `partition.bridgeLoadUs` sim-us/s (`"reason": "load"`), or has more than two members while the node's sim speed (a ~30 s mean) is under `bridge.nodeSimSpeed` (`"reason": "node"`, SE-2484). The node looks for up to eight groups whose removal or transfer to Hangar would separate the partition's busiest areas.
  - `cutDistance`: the gap, in metres, at which the split pass would cut it: the oversize floor D + `partition.margin` (4000 m at the defaults) for `members`, the split distance (12000 m) for `load`.
  - `members`: the sorted IDs of the grids selected to separate the two cores at `cutDistance`, including those bound for Hangar. Attached grids count as one group, and all their IDs are listed. Empty when no set of at most 8 does it, or when the partition is not connected at that distance and splits by itself.
  - `move` (SE-2484): the members of `members` that belong to a player, sorted. Empty by default. With `bridge.movePlayers` enabled they may go to Hangar.
  - `cores`: the heaviest member of each of the two cores the cut separates. The first is the partition's heaviest, and its side is `keep`.
  - `keep` and `shed`: `{"members": n, "us": n}` of the heaviest side after the removal and of everything else outside the cut.
  - `ageS`: seconds since it was computed. It is computed again once `partition.bridgeSeconds` (30) old, off the game thread.
  - `overloadedS` (SE-2484): seconds since the partition became overloaded (for `node`, since the node became slow).

  Within each priority level the search finds a minimum vertex cut between the heaviest member and each of the 8 heaviest members out of its reach at `cutDistance`. Across core pairs, the cut with the largest lighter side per selected group wins, by member count for `members` and by cost for `load` and `node`. Equal scores favor fewer powered groups, then fewer individual grids. A partition logs `partition_bridge partition=<id> reason=<r> cutM=<m> members=<n> bridge=<ids or -> keep=<n> shed=<n> computeMs=<ms> move=<ids or ->` when its bridge set changes.

  Since SE-2484 the cut knows what may happen to each member (`BridgeCleanup.KindOf`). A grid of an NPC, a grid with no owner, and a grid of a `bridge.removeFactions` faction may be removed. That list holds OAB, the abandoned ships' faction, which the NPC sweep keeps because it is not a default faction. Player grids stay in place by default. Set `bridge.movePlayers=true` to let the cluster offer them to Hangar. Octahedron's `BridgeMovesEnabled` must also allow moves. Grids already surrendered to the abandoned faction follow `bridge.removeFactions` either way.

  Cleanup takes the entire physical group only when it contains every member's complete logical and mechanical groups. A connector or landing gear can join several such groups. If any member is protected or a link reaches outside the removal set, the entire group stays. Automatic Hangar moves are stricter. All three groups must match exactly, so a docked ship stays in place.

  Inside the world bounds, vanilla trash skips linked grids, frozen grids and grids in arrival grace. It rechecks before removal and cancels any pending countdown if the grid is protected. Loose wheels and rotor, piston and hinge heads get `cleanup.looseHeadGraceSeconds` (300 by default, 0 to disable the grace) to reattach. The timer starts on detach. Each node keeps it in memory, so a loose head gets a fresh grace period when first seen after a restart or handover. For a loose head carrying other blocks, the first vanilla removal attempt starts one more interval of the same length so a player can reconnect. Retries do not extend it. Outside world limits vanilla can remove a complete physical group immediately, with the same checks against taking part of a logical or mechanical group.

  With moves enabled, every member must be dynamic and have physics. A speed above 0.1 m/s or a rotation above 0.1 degrees per second on any member protects the whole group. So does a functional remote control or AI Flight block, even with its power off. A base and its rotor heads, pistons and hinges stay fixed, so the search can choose a ship elsewhere in the chain. Nothing else is ever cut: a kept grid (a trade station, a kept faction's, an ownerless static one a player built or with a block of `cleanup.unownedStaticKeepBlocks`), a seated or controlled grid, a grid with a player or viewed camera within `bridge.playerRadius` (200 m, bots don't count), a grid mid-handover or in its import grace, a lobby grid, a global encounter's grid, a character. Attached grids take the strictest kind among them.

  The search first tries to split the partition by removing up to eight eligible groups. If that fails and moves are enabled, it allows Hangar moves for unpowered player ships. A ship qualifies when its distributor has no electricity entry or reports `NoPower`. A missing distributor or a pending power update makes the state unknown. Only the last pass allows powered ships or ships with unknown power. A player ship without power still goes to its owner's Hangar. The search can choose up to eight unpowered groups over one powered ship. Octahedron moves one eligible group at a time, so sparing that ship can take several passes. For each pair of cores, the search minimizes the number of groups within the first successful pass. Ties favor fewer powered moves, then fewer unpowered moves.

  A pile of fragments inside a dense group can add load even when no split is possible. To offer player fragments outside a cut, enable both `bridge.movePlayers` and `bridge.moveFragments` (both default off). A deliberately placed decoy or a lightly damaged utility grid can meet this rule. The node only checks small grids in owned partitions that qualify for cleanup on `load` or `members`. A slow node alone cannot trigger that scan. The node counts grids in each Havok world across the qualifying partitions and offers fragments from the most populated world first. Within a world it offers smaller fragments first, then lower grid IDs.

  A fragment must belong to a player, be dynamic and asleep, have no physical, mechanical or logical attachment to another grid, and have at most `cleanup.wreckMaxBlocks` blocks (50 by default). Its bounding sphere must reach within 2 m of the planet heightmap. A functional ship controller or AI Flight block protects it. The node looks for actual block damage or a decoy with a single battery, which can retain charge after it separates intact. All the usual player and handover protections apply. A fragment outside the cut can only go to Hangar. It never counts toward a proposed split.

  Under load the node acts on the cut (`Shared/Cluster/BridgeCleanup.cs`, `bridge.cleanup`, default on). Once a partition it owns has been overloaded for `bridge.triggerSeconds` (300), every `bridge.removeSeconds` (60) it removes complete groups of eligible grids, at most `bridge.removeMaxGroups` (5) a pass, the longest unvisited first. Each group is checked again first. Grid Backups gets a copy through its `BackupGridsManuallyWithBuilders` entry point; without one nothing goes (`bridge.needsBackup`). Then the `CometWorks.Cluster.BeforeBridgeRemove.v1` delegate gets the group's grid ids, and the grids close. Each removal logs `bridge cleanup removed grid <id> '<name>' (<n> grid(s), <n> blocks) at <x,y,z> of partition <id> (<reason>, overloaded <s>s): kind <kind>, unvisited <s>s, backup <yes|no>, hook <yes|no>`. A group that stays logs `bridge cleanup kept bridge grid(s): <reason> <count>, ...` when the reasons change. `Test/bridge_cleanup_scenario.py` (P2-BRIDGE-CLEANUP) checks it on a real node with seconds for the timers. `Test/PartitionBridges` checks the cut offline on the SE-2456 Moon partition, where it finds the two parked drones that held two bases together at 4000 m.

The registry parses both as `PartitionInfo.Cost` and `PartitionInfo.Bridge` (`ClusterRegistry/PartitionReport.cs`). Plugins on the node read them in-process through AppDomain data slots, without referencing the cluster assembly:

| Slot | Delegate | Answer |
| --- | --- | --- |
| `CometWorks.Cluster.GridCost.v1` | `Func<long, double>` | an entity's `us` as above, -1 when it is not a partition member on this node or not sampled yet |
| `CometWorks.Cluster.Bridges.v1` | `Func<long[]>` | the `bridge.members` of every partition on this node that has a bridge |
| `CometWorks.Cluster.BridgeMoves.v1` | `Func<long[]>` | Empty unless both `bridge.cleanup` and `bridge.movePlayers` are on. Game-thread reads recheck group membership, motion and eligibility. Other threads receive an empty list. Fully sleeping groups come before awake groups. Among sleeping groups, grounded fragments come first when `bridge.moveFragments` is enabled. Cut groups follow in power order (unpowered first), then by ID. The node refreshes the queue every `bridge.removeSeconds`. |

The cost and bridge slots answer from the last report on any thread.

Another plugin can set one slot for the cluster to call:

| Slot | Delegate | Called |
| --- | --- | --- |
| `CometWorks.Cluster.BeforeBridgeRemove.v1` | `Action<long[]>` | SE-2484: on the game thread with the ids of every grid of a group, right before the cluster closes them as bridge grids, after the Grid Backups copy. The grids are still there. The Octahedron plugin pays the player who abandoned an OAB grid from it. An exception is logged and the removal goes on. |

## Saves

| Endpoint | Purpose |
| --- | --- |
| `POST /cluster/save-capture` | capture a partition save (adaptive pipeline) |
| `GET /cluster/save-file`, `POST /cluster/save-file`, `GET /cluster/save-status` | Fetch a local save by ID with GET or send a proxied location in the POST body. Two workers stream files from `offset` (T-0340). |
| `POST /cluster/global-save-capture`, `GET /cluster/global-save-file` | WA global saves |
| `GET|POST /cluster/quarantine`, `POST /cluster/quarantine-repair` | poison-save handling |

## World state

| Endpoint | Purpose |
| --- | --- |
| `GET /cluster/respawn-points`, `/respawn-cooldown`, `POST /cluster/respawn-execute` | respawn registry. `points` is the offline partitions' points overlaid by the nodes' live reports, live winning per respawn entity; `live` and `offline` count each list. Since SE-1869 they travel as two global-state subsystems: `respawns` (live, a change of only positions and oxygen at most every `respawns.motionPublishSeconds`) and `respawns-offline` (published only when it changes) |
| `POST /cluster/lobby-anchor` | `locate` a grid this node owns, `probe` the Gateway's candidate sites, `inspect` a station, `move` a grid on its owning partition generation (converting a ship to a station), or `create` a reserved grid ID on a serving regular node epoch. A move or creation takes an explicit position or the first candidate site inside the world and free of entities. With `dedicated`, reports pending until the station is the only member of its owned partition and that partition has a catalogued save. A ready reply carries `spawn`, the [guest landing](Lobby.md#guest-landing) at that moment. See [lobby administration](Lobby.md). |
| `POST /cluster/teleport` | server-side teleport |
| `POST /cluster/grid-delete?entityId=` | #1334: remove an unpiloted grid on its owning node, as the trash collector does; the UTF-8 body must equal the grid's display name. Refused (`deleted=false` with a `reason`) when the grid is not here, closing, not top-level, frozen for a handover, inside the first `gridDelete.linkSettleSeconds` (60) of its import grace (SE-1317: not the whole 300 s of a recovery load or offline wake), has a seated pilot, is controlled by an online player or is mechanically attached to other grids. A delete that leaves no live member in its partition (also after earlier deletes of the others) queues the partition's empty Final and the registry reaps the row (`emptyRelease: queued`). Fleet sweep: `Tools/leftover-ship-sweep.py` |
| `GET /cluster/bot-ships` | SE-1316: the bot ship cleanup on this node (`cleanup.botShips`, off by default): its mode, the newest finished registry backup it knows (`backupAt`, from the NPC census), the idle time, its counters, and every bot ship here (a top-level grid whose block owners all have a Steam ID of `cleanup.botSteamIds`) with its owners, position, last use (unix seconds, carried in the grid's builder through handovers and offline saves) and whether that backup holds it abandoned. Use it to check a `dryrun` before switching to `on` |
| `GET|POST /cluster/time-of-day`, `GET /cluster/weather` | environment |
| `GET /cluster/antenna-graph`, `GET /cluster/position-registry` | topology info |
| `GET /cluster/ship-antennas` | what the ship-antenna rule is doing: rule, thresholds, reconcile passes, writes, failures, grids tracked and how many are on; `skippedInHandover` counts guard AND frozen skips, `skippedByGuard` the guard's share |
| `GET /cluster/import-guard` | T-0392 sliced-activation guard diagnostics: `openNow` (open guards), `openIds`, `guardedImports` / `guardedIds` (sliced imports and ids guarded since start), `opened` / `released`, and `skips` per caller (`ShipAntenna`, `CharacterSeed`, `CharacterSettle`, `FencePurge`, `RecoveryStaleCopy`, `Timer`, `SmartUpdater`): how often the guard, not the frozen mark, made it skip. Counters since start; not marshalled to the game thread |
| `GET /cluster/voxel-storages`, `POST /cluster/voxel-journal`, `POST /cluster/voxel-journal/append`, `GET /cluster/voxel-journal-tails`, `POST /cluster/voxel-journal-entries`, `GET /cluster/voxel-journal-status`, `POST /cluster/voxel-base-file`, `POST /cluster/voxel-compact`, `POST /cluster/voxel-range-hash` | Voxel journal and bases. Routes that read a storage name from the POST body also accept legacy GET requests with `storage` in the query. |
| `POST /cluster/voxel-journal?after=&max=` | SE-1946: with `max`, up to that many entries after `after` in one body (magic `VJB1`, then each entry as an int32 length and its bytes, at most 8 MiB); without it, the next entry alone. 204 when there is none. A World Authority from before SE-1946 ignores `max` and answers with one entry, which the node reads as such. |
| `POST /cluster/voxel-journal/append?node=&epoch=` | SE-2445: a node names the Registry epoch that wrote the entry. The World Authority answers 409 `voxel-epoch-fenced: ...` when the Registry has that epoch as Dead (its row is Dead, or the epoch is at or below the row's `DeadEpoch`, the last epoch of the node that died or was replaced while live), and the node drops the entry. Without the query (an entry a 0.3.5x node wrote, or a 0.3.5x node) the entry is accepted as before; a World Authority from before SE-2445 ignores the query. The node's outbox keeps the epochs in `cluster/voxel/outbox/epochs`, a line `first-id epoch` per epoch change, and drops its entries when the Registry fences the node. |
| `GET /cluster/validation-failures` | handover validation aborts |
| `GET /cluster/block-integrity` | per-block integrity probe |
| `POST /cluster/igc-test-antenna?grid=&enabled=`, `POST /cluster/mod-deliver`, `GET /cluster/mod-status` | scripting/modding channels |
| `GET /cluster/mod-locate?entity=ID` | #1280: this node's view of an entity for the mod channel's owner routing, `{entity, residence}` with residence `Local`, `Frozen`, `Unowned` or `Absent`; Docs/ModChannel.md |
| `GET /cluster/mod-compat` | T-0242: this process's per-mod class, placement and load record, and its mod file-write counters (`storageWrites`); Docs/ModCompat.md |

## Offline partitions

`GET /cluster/offline` — T-0193: this node's offline sweep (`owner`: enabled, thresholds, how many it
took offline / was refused / failed, the in-flight transition, and the count of owned partitions per
reason they cannot go offline right now) and, on the World Authority, the cluster table it republishes
(`cluster`: retained antennas and respawn points, load requests). Knobs are the `offline.*` keys of the
handover-config document (ClusterConfig.cs).

SE-346/SE-347 add `owner.compensation` (profiling, modeled results, confidence/skips and
the rate cache) and `callUps` counters. Partition reports carry `remoteUsers`; these pins
block offlining, balancing and conflicting clientless pulls. Spatial co-location can still
end a remote session. The implementation is a review draft with native acceptance pending;
see [OfflinePartitions.md](../OfflinePartitions.md) for defaults, limitations and evidence.

| Endpoint | Purpose |
| --- | --- |
| `GET /cluster/profiles?partition=N` | Captured online profiles, or the exact offline Final's profiles on a holder host; no recovery claim or wake |
| `POST /cluster/trigger/profile?partition=N` | Advance the normal profiling pass with its readiness and policy gates |
| `POST /cluster/trigger/compensate-dry-run?partition=N&hours=H` | Model the exact offline Final on this holder without applying or saving it |
| `POST /cluster/compensate-dry-run?hours=H` | Model an uploaded MPS Final (512 MiB maximum), without loading entities |
| `POST /cluster/profiles/cache/clear` | Send the cache key in the UTF-8 body. For an epoch check, pass both `expectedEpoch` and `operation` in the query. |

Dry-run hours must be finite and within 0..168 authority hours (225,000 game frames/hour).
These routes use the existing admin-route authorization described above.

## Concealment

`GET|POST /cluster/concealment` — inspect/steer entity concealment (grace and pre-wake are
configured with `CLUSTER_CONCEAL_GRACE_SECONDS` / `CLUSTER_CONCEAL_PREWAKE_METERS`).
