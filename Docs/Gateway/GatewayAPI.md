# Gateway control & registry HTTP API

The Gateway binds its control plane at `--control` (default `127.0.0.1:28016`; the CLI uses
`127.0.0.1:29416`). All endpoints speak JSON. When the control plane is bound beyond
loopback, requests need `Authorization: Bearer $CLUSTER_ADMIN_TOKEN`.

Source of truth: `ClusterRegistry/DirectGateway.cs` (routing) and
`ClusterRegistry/GatewayRegistry.cs` (registry semantics).

These routes are the Gateway's internal operational surface. The stable, versioned
operator contract for Quasar and automation is `/admin/v1` — see `Docs/AdminAPI.md`.

## Operations

| Endpoint | Purpose |
| --- | --- |
| `GET /diag?depth=cluster|nodes|entities` | structured cluster snapshot (default depth `nodes`; `cluster` leaves out the node sections); filters `node` and `player`; `registry=summary` trims the registry section for pollers: `entityIdRanges` is replaced by `entityIdRangeSummary {issued, firstIndex, lastIndex, byNode, current}` (current = ranges of the registered node incarnations). The registry section carries `status`, the unit counts (`units`) and the World Authority. Every registry row is listed; a stopped node's row (Empty or Dead) is `stale` with `section: null` and is never queried, since its port slot may serve another node by now (T-0320) |
| `POST /switch?backend=EP` | move a client's session to the backend `EP` |
| `POST /close-node?node=N` | drain and close a node through the registry |
| `POST /pause` / `POST /resume` | pause/resume relaying |
| `POST /automatic/pause` / `POST /automatic/resume` | suspend/resume the automatic unit loop's initiations |
| `GET /transport/status` | frontends, connected clients, backlog counters |
| `POST /trigger/<task>?wait=1` | `catalog-gc` (plan the global save retention) and `rotation-check` run on the Gateway; `balance` is kept for older callers and releases nothing (the partition balancer is gone); any other task goes to every live node's `/cluster/trigger/<task>`, where `save` (queue a save of every unit the node simulates) and `compact` exist |
| `POST /admission/ban` `/admission/kick` `/admission/test-ticket-verdict` | admission book operations |
| `POST /debug/reject-node` | test hook: definitively reject a node's registration |
| `POST /registry/shutdown/graceful` / `POST /registry/shutdown/emergency` | registry-driven cluster shutdown |

## Registry plane (`/registry/...`)

State: `GET /registry/status` (lifecycle phase, nodes, node plan, executors).

- **Nodes**: `GET|POST /registry/nodes`, `POST /registry/nodes/heartbeat`,
  `GET /registry/nodes/member` (200 while a node epoch is Active or draining, 409 once it is not: the
  storage service's question before a node's write, SE-2446; the answer carries the lease time as
  `X-Lease-Ttl-Seconds`),
  `POST /registry/nodes/close`, `POST /registry/nodes/empty`, `POST /registry/nodes/spare`, `GET|POST /registry/node-plan`,
  `POST /registry/executors/heartbeat`. The heartbeat answer still has `Ownerships`, always empty, for nodes
  before SE-2946
- **Online node scaling** (T-0312, NodeScaling.md; DEPRECATED by node control, T-0320 NodeControl.md and the
  `/admin/v1/node-control` routes): `GET /registry/scale` (target = sum of the serving targets, phase
  `unset|scaling-out|scaling-in|settling|settled`, serving / starting / retiring / retired / spare nodes,
  blocked = recovery only, balance excess, capacity `warning`, per-host `hosts`), `POST /registry/scale?nodes=N`
  (sets the sole host's serving target; 409 `multiple_hosts` with more than one host; `force` and `retire` are
  ignored; operator route, admin token when one is set)
- **Leases and ids**: `POST /registry/network-id-blocks`, `GET|POST /registry/entity-id-ranges` (see EntityIdRanges.md), `POST /registry/leases/expire`
- **Kept for nodes before SE-2946** (wire stubs, SE-2946): `GET /registry/partitions/offline` answers
  `{Revision: 0, Unchanged: true}`, `GET /registry/partitions/offline/grids` answers `{unknown: 0, grids: []}`,
  `POST /registry/saves/late` answers `[]` and `GET /registry/character-reaps` answers `[]`. Older nodes poll them;
  there are no partitions, offline partitions or character homes behind them. Every other partition, save,
  handover, claim, grant and character home route is gone.
- **Offline unit grids** (SE-2945): `GET /registry/units/offline/grids[?owner=<identityId>]` answers
  `{unknown, grids: [{unit, offlineAt, grid: {id, n, l, s, b, x, y, z, o, m, g, mg, f, p, t, u, sz}}]}`: the grids of
  the offline units, or those with that big owner, by unit and grid id (name, large, static, blocks, position, big
  owners, mass, physical and mechanical group, a functional terminal block, a working power source, a registered
  station, the block-limit usage per builder and the safe zone blocks whose zone was on), without loading anything.
  The lists of parked ships read from here. The rows hold for one save of the unit: the owner posts them for the save
  it parks the unit with (`POST /registry/units/offline/grids`, `{unit, stamp, grids, bags}`, `{set}`; refused
  unless `stamp` is the unit's newest save and it has no rows yet), and a newer save makes them stale. `bags` are the
  `[x,y,z]` of the save's inventory bags, for the voxel reset (SE-3227); a node before it sends none, and a later post
  adds them. `unknown` counts the offline units without rows; the nodes read rows and bags that are missing from the
  save, one unit per node every
  `offline.gridBackfillSeconds`, with `GET .../grids/missing?after=&limit=` (`[{unit, stamp}]`). Rows read from a save
  have no m, g, mg, f, p or t: unknown, not false.
- **Voxel reset occupancy** (SE-1595, SE-2941): `GET /registry/voxel-reset-occupancy` answers
  `{complete, reason, ageSeconds, spheres, remembered, memberless}`. `spheres` are the `[x,y,z,r]` spheres of every
  unit, online where its owner last reported it and offline at its parked sphere, plus a 10 m sphere around each bag a
  unit carries outside its sphere and each logged-off body that stands alone. A unit whose bags aren't known keeps
  `unit.looseMeters` around it (SE-3227). `complete` is false, with the first few unit ids in `reason`, while a unit has no known
  position (made, and its owner has not reported yet). `ageSeconds`, `remembered` and `memberless` are always 0, kept
  for World Authorities before SE-2946. The World Authority's `VoxelResetService` polls it every
  `voxelReset.scanSeconds`, resets nothing while it is incomplete or its last answer is older than three scans and
  10 s, and logs a `voxel_reset status` line every `voxelReset.statusSeconds`.
- **Units** (SE-2850, SE-2851): `GET /registry/units` answers the unit owner rows; `POST /registry/units/create?unit=&node=`,
  `/grant?unit=&target=`, `/withdraw?unit=`, `/unload?unit=` and `/load?unit=&node=` are placement's and the tests'.
  `POST /registry/units/save?unit=&node=&epoch=&stamp=&wall=&grids=` stores a unit's auto-save, `GET /registry/units/save?unit=`
  answers its body with the stamp in `X-Unit-Stamp`. Also `/units/summon`, `/units/hold` (SE-3366), `/units/respawns`, `/units/regroup`,
  `/units/riders`, `/units/lineage` and `/units/pins`/`pin`, `/units/kept` (SE-3262), `/registry/unit-copies/*`, `/registry/unit-ledgers` and
  `/registry/character-units` (`/follow`). See `Docs/GhostGrids.md` and StateDurability.md.
- **Voxel resets** (SE-1706): `GET /registry/voxel-resets` answers `{storage: unixSeconds}`, the newest reset of any
  cube of each voxel storage (an asteroid resets whole, a planet by 64 m cubes). The World Authority posts the same
  shape from its ledger (`POST`, merged by the newest value) after its resets and every `voxelReset.statusSeconds`, so
  a restarted Gateway is refilled within that time. The NPC miners read it to go back to an asteroid that grew back.
  The World Authority and nodes remove content and material edits so the generator supplies the terrain and ore.
  When the World Authority loads a version 1 `voxel/reset/ledger.json`, it queues previously reset cubes for one
  more pass under the same age and proximity rules. Version 2 keeps any unfinished work in `edits` across restarts.
- **NPC census** (#1354): `GET /registry/npc-census` answers `{ageSeconds, online, offline, grids, backupAt, encounters}`.
  It merged the NPC grids of the partition reports and offline partitions; those are gone (SE-2946), so it now
  answers 0, 0, no grids and `encounters` null until the unit reports feed it. Every node polls it every 5 s and
  publishes `Count(x, y, z, radius)` in-process for the mod-mes plugin (`Shared/Cluster/NpcCensusService.cs`).
  A row has `{id, x, y, z, u}` (`u` = seconds online with no player within `npc.visitRadius`), `k`, the node's cleanup
  kind (#1379), `o: true` for an offline row, and for a static NPC grid `c` (SE-2487).
  SE-1316: `backupAt`, the unix second the newest registry backup finished (its artifact released by
  `DELETE /admin/v1/artifacts/{id}?backup=stored`, as Quasar does once it has stored and verified the backup), absent
  until the first one since the Gateway started. A release without `backup=stored`, from a failed or interrupted
  backup, ends the retention hold but leaves `backupAt` alone (SE-1351). The nodes' bot ship cleanup (`cleanup.botShips`) runs once for each new value.
- **NPC encounters** (SE-2130): an NPC row of the census also has `s`, the number of its MES encounter in that answer:
  the grids of one spawn share it, and a grid no build has read counts alone. `POST /registry/npc-encounters/reserve`
  with `{"Box": [minX, minY, minZ, maxX, maxY, maxZ], "Limit": n}` asks for a place for one more encounter in the box
  and answers `{granted, count}`. A granted place counts for 60 s, for every node, and only in memory.
  `GET /registry/npc-offline-cleanup?limit=` is the dry run of the offline cleanup (`npc.offlineMax` without a limit):
  the encounter units offline, how many could go, the reasons the others stay, and the units, grids, save size,
  antennas and ledger size a removal down to the limit would free. `globalEncounters` counts the offline units of live
  global encounters, which stay and are in none of the other numbers. `unknown` units and those kept as `not read yet` wait
  for a node to read their save. `emptied` counts those of the units whose MES record names no spawn, and `emptiedSplit`
  splits them. `other` splits the NPC units without a record of MES by faction and offline time. It
  changes nothing. `POST /registry/npc-offline-cleanup/keep` with `{"Source": name, "Grids": [ids]}` replaces the grids
  that source wants kept, which is how the World Authority passes on the contracts' targets.
- **Handover config**: `GET /registry/handover-config` — the node-pull side of
  `/admin/v1/handover-config`; every node, the World Authority too (SE-2036), fetches it when a
  heartbeat response's `HandoverConfigRevision` moves, and skips the keys its build does not know.
  The pull is what applies a document whose push the node refused for such a key
- **Saves**: `GET|POST /registry/global-saves`(+`/newest`, `/holders`
  (`?withdraw=1`, T-0399: a holder takes back a copy its scrub found unreadable), `/recovery`), `GET|POST /registry/global-journal`
  (#1318: the World Authority appends each banking, faction, identity, player-binding and time-of-day command before it
  answers it, fenced like a global save; a replacement reads `?after=<restored ledger order>` and replays them; memory
  only, 16384 entries. SE-2414: both answers name this process (`instance`); an append with `?instance=` of another
  process is refused with 412, and the World Authority then appends its entries since its last registered save again;
  `?droppedThrough=` reports what it no longer held, and a replacement replays nothing after such a hole), `POST /registry/snapshots`(+`/online`),
  `POST /registry/retention`, `GET /registry/deletions`, `POST /registry/deletions/ack`,
  `POST /registry/checkpoint`, `POST /registry/rebuild` (a registry with no node gets its global saves and voxel
  catalog back from the headers `MagnetarWorld catalog-scan` found on the node roots; partition save headers are
  ignored and units are not rebuilt, see `--import-unit-copies` in `ClusterRegistry/README.md`), `GET /registry/replicas`
- **Clients & world state**: `GET /registry/client-routes`, `GET /registry/pod-placement`, `POST /registry/respawns/switch`,
  `GET /registry/lobby-landing`, `GET|POST /registry/voxel-bases`,
  `GET|POST /registry/voxel-journals`, `GET|POST /registry/voxel-replicas`,
  `GET /registry/world-authority`, `POST /registry/world-authority/data?node=&epoch=&root=` (the World Authority has
  taken over the other slot's voxel journal and mod Storage, SE-3067)
- **Steam ownership** (SE-1158): `POST /registry/steam/skins` takes `{userId, data}`, the inventory blob a client sends its
  node (base64), and answers `{skins}`, the armor and block skins Steam says are in it. Only for a player the Steam
  frontend admitted; 503 without a Steam frontend, 422 when Steam refuses the blob.

### Registry request bodies

Version 2 of `registry-api` sends save and voxel metadata as
`application/x-www-form-urlencoded` in the POST body. This covers `location` and
`storage` on registrations, holder changes, deletion acknowledgments and journal
watermarks. Scalar routing fields stay in the URL.
Version 1 calls without bodies still read the corresponding query fields.

### Reporting voxel progress

A regular node sends one `POST /registry/voxel-replicas?node=NODE&epoch=EPOCH` per pass
with changes. The JSON body maps each storage name to its last applied sequence.
The response gives the number of rows in `Count`. An empty batch, a negative sequence,
a stale epoch or a row moving backward within the epoch rejects the entire report.

A node leaves a storage out while replaying it or waiting for the write that supersedes
a skipped range. The World Authority uses each active replica's reported sequence as a
limit on how far it can truncate the journal. Older nodes can still send one row with
`storage` and `applied` in the query string and an empty body.

## Self test

`ClusterRegistry --self-test [section]` runs the built-in self-test (sections include
`endpoints`, `admission`, `node-plan`, `registry-rebuild`, `convert-fresh`, ...). Exit code 0 on
pass; a scenario can cite exactly the section it owns.

## Frontends

- `--direct HOST:PORT` — Direct Transport frontend (UDP). Refused on a publicly reachable
  bind next to the Steam frontend unless the network is listed in
  `CLUSTER_INTERNAL_NETWORKS`.
- `--steam HOST:PORT` — Steam transport (default deployment: `0.0.0.0:27016`), publishes
  the server row using `--admission` config (server name, member limit, admins, tags).
  It is also the only process with the player's Steam auth session, so it answers what a vanilla DS asks its
  own game server (SE-1158): which DLCs the player has a license for, checked at the ticket verdict, and which
  skins their inventory blob holds (`/registry/steam/skins`). Both go to the nodes in the attach binding
  (`PlayerReady.MissingDlcs`, `PlayerReady.Skins`); the DLCs also travel in the online list. A node's Direct
  Transport game server would say yes to every DLC and no to every skin. With the external relay, gateway-rs checks
  the DLCs and sends them with the `ticket` SteamEvent (`missingDlcs`), and verifies signed skin inventories through
  the correlated `SteamSkins` IPC request. Only a current Steam session and a valid blob for that player can grant
  skins. A pending check waits for Steam and its item definitions for up to 5 seconds; refusal or timeout grants nothing.
- `--eos` — EOS P2P frontend.

See `Docs/EnvVars.md` for every `--flag` ⇔ `CLUSTER_*` equivalence.
