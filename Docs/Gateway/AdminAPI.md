# Versioned admin API (`/admin/v1`)

Client diagnostics adds `GET/PUT /admin/v1/rotation` and
`GET /admin/v1/client-diagnostics?node=ID`. See [Client diagnostics](ClientDiagnostics.md)
for publication leases, incarnation fencing and the game mod-network contract.


For third-party integrations, use the `/admin/v1` endpoints listed under
[Operations](#operations). This is the stable operator contract for Quasar,
the thin admin CLI and other automation.
It lives on the same control listener as the legacy routes (`--control`, default
`127.0.0.1:28016`) under the `/admin/v1` prefix. Everything outside this prefix —
`/registry/*`, `/handover`, node `/cluster/*` routes — is an internal implementation
surface and carries **no compatibility guarantee**.

Source of truth: `ClusterRegistry.AdminContract/AdminContract.cs` (DTOs, enums,
envelopes, error codes), `ClusterRegistry/AdminApi.cs` (routing),
`ClusterRegistry/GatewayRegistry.cs` (mapping from registry state).

## Contract rules

- Every response carries `X-Cluster-Gateway-Protocol: 1` and a
  `{ protocolVersion, capturedAt, data }` envelope (camelCase JSON, string enums).
- Errors use `{ protocolVersion, capturedAt, error: { code, message, validation? } }`
  with stable machine-readable `code` values (`route_not_found`, `method_not_allowed`,
  `registry_unavailable`, `bearer_token_required`, ...). Clients never parse message text.
- A non-loopback control bind requires a bearer token; loopback is unauthenticated
  (development/bench) and carries full manage scope. See "Auth scopes" below.
- The contract DTOs are published as the implementation-free NuGet package
  `CometWorks.ClusterGateway.AdminContract`; a contract change bumps the package version
  before merge, and a breaking change bumps the protocol version.

## Operations

| Endpoint | Purpose |
| --- | --- |
| `GET /admin/v1/health` | API process liveness and Registry availability — never cluster health |
| `GET /admin/v1/capabilities` | protocol version, the operation list this build serves, feature flags, and the caller's own scope |
| `GET /admin/v1/status` | one Registry-consistent snapshot: lifecycle phase, startup kind, shutdown markers, nodes, executors, World Authority, catalog counts — plus `acceptingPlayers`, server-computed `health` (`Healthy`/`Warning`/`Unhealthy`), stable `reasonCodes[]` (`bootstrapping`, `draining`, `clusterDown`, `paused`, `nodeDead`, `saveFailure`, `globalSaveStale`, `executorSilence`, `globalSpawnFailure`, `spawnFailureAlert`, `capacityShortfall`, `networkIdSpaceLow`, `steamLogonFailed`), `observedAt`, and with `steamLogon=v1` the Steam GameServer's logon (`steamLogon`, see [Steam logon](#steam-logon)), so a control plane never decodes internals to judge severity |
| `GET /admin/v1/plan` | Registry-published NodePlan: slot goals, spawn observations, incumbent actions, failure/retry state |
| `GET /admin/v1/nodes` | fleet view: every registered node incarnation with slot key, host, epoch, role, state, endpoints, simulation frame, and lease freshness. `node` is the id the node registered with (`CLUSTER_NODE_ID`), equal to PluginSdk `Context.Node`, and `epoch` is its `Context.Incarnation`. `slotKey` is a deployment label, the node plan slot that observes the node: it may differ from the node id, and is null without a node plan |
| `GET /admin/v1/world-authority` | WA incarnation: node, epoch, authority generation, lease |
| `GET /admin/v1/partitions` | read-only partition map (owner node/epoch/generation, lease, recovering, quarantined, retired, `lobby` for the partition in lobby mode) for the UI; partition mutations stay internal |
| `GET /admin/v1/units[?node=&state=]` | `UnitSummary[]` by unit id: every unit owner row, online or offline, with owner node and unit epoch, pending flip, place, load, players aboard, newest save and pin; `lobby` for the unit in lobby mode; see [Units](#units) |
| `GET /admin/v1/units/{unit}` | `UnitDetails`: the summary plus the owner row's protocol state and the save's hash and size; 404 `unit_not_found` |
| `GET /admin/v1/units/at?x=&y=&z=` | `UnitAtPosition`: the unit whose sphere holds a world position, or the nearest one |
| `GET /admin/v1/partitions/at?x=&y=&z=` | `PartitionAtPosition`: the partition (online or offline) whose envelope (D + m for a partition in the report pass, D otherwise) holds a world position, or the nearest one, with its node and the distance to the envelope; see [Partition at a position](#partition-at-a-position) |
| `GET /admin/v1/snapshots` | snapshot manifests, newest first: kind, cluster time, partition/global/voxel coverage, dirty set |
| `GET /admin/v1/recovery-readiness` | newest reconstructible snapshot, partition/global/voxel coverage, rollback exposure, replica-host floor, missing artifacts, Registry store durability (registry.db checkpoint time, commits, WAL bytes) |
| `GET /admin/v1/events?cursor=N&limit=M` | ordered event/audit tail: phase changes, node lifecycle transitions, alarms, admin audit records. Resume with the returned `nextCursor`; a gap between the cursor and the first event means bounded retention truncated the tail |
| `GET /admin/v1/regions` | multi-region view ([SE-2195](https://tasks.cometworks.se/tasks/SE-2195), `features.regions == "v1"`): `homeRegion`; per region `name`, `playersOnline` (by ingress region), `crossRegionPlayers`, `regionMovesPerHour`, `reserve` (its slot reserve, 0 without one) and `relay` {`host`, `main`, `ipc` up/held/lost, `holdSecondsLeft`, `steamLoggedOn`, `steamServerId`, `clients`}; per region relay a `links[]` row {`hostA`, `hostB`, `rttP50Ms`, `rttP99Ms` (null, not measured yet), `state`, `holdSecondsLeft`}, where `links[].state` is `up`, `hold` or `lost` (unlike `relay.ipc` and `linkLoss[].state`, which use `held`); per region host the Registry's link-loss window as a `linkLoss[]` row {`host`, `state` up/held/lost, `holdSeconds`, `holdSecondsLeft`, `openedAt`, `resumedAt`}; `balancingPaused` (null, or why balancing is paused, such as `node rotation in flight (node-3 settling)`), `regionMoves`, `regionMovesWithPlayers`, `crossRegionPairs`, `regionNotices` {`sent`, `held`}. See GlobalLoadBalancing.md, "Region affinity" |
| `GET /admin/v1/operations?limit=M` | durable admin operations, newest first |
| `GET`/`PUT /admin/v1/handover-config` | HandoverImprovements.md §2: the durable runtime handover-config document `{revision, values}`. PUT (manage scope, `Idempotency-Key`) merges `{key: value}` (`null` removes the key), bumps the revision on change, fans the document out to every Active node's `/cluster/config` and reports per-node `applied`/`refused`/`unreachable` in the operation detail; nodes that missed the fan-out pull it on the next heartbeat, and a registering node receives it in its registration response. Keys are validated by the nodes |
| `GET /admin/v1/operations/{id}` | one durable operation: kind, state, actor, idempotency key, result or error |
| `GET /admin/v1/config` | effective configuration: immutable deployment identity (cluster/world IDs, config/binary/type-table/world-settings hashes, sync distance, lease TTL) plus the revisioned mutable policy (node slots) |
| `PUT /admin/v1/config` | compare-and-set policy update (`AdminConfigUpdate`): upserts node slots, bumps `policyRevision`; a stale `expectedRevision` fails with `revision_mismatch` |
| `POST /admin/v1/shutdown` | graceful (`graceSeconds`) or `emergency` drain to `Down` as a durable operation. The API process stays up in `Down` (model C); final OS teardown belongs to the packaged CLI / host executor. A node that dies in its drain is not waited for: the shutdown completes `Down` with `node:<id>` and its missing saves in the marker's dirty list. If the drain's deadline (grace + 30 s) fails the operation while a node is still Closed, the Gateway completes the shutdown the same way as soon as no node is Active or Closed (#1301) |
| `POST /admin/v1/gateway/restart` | client-only event (nodes keep simulating): completes the operation, checkpoints the registry, exits the process — the supervisor (systemd, CLI, SSH) starts it again |
| `POST /admin/v1/save-all` | triggers saves on all nodes (`sweep` optional) and registers an online snapshot; the result carries the snapshot id and an honest consistency label (`CutConsistent` only with no dirty entries, otherwise `CrashConsistent`) |
| `POST /admin/v1/nodes/{slot}/close` | graceful drain of the node a slot observes, with client handover and `forceAfterSeconds` deadline |
| `POST /admin/v1/nodes/{slot}/kill` | provenance-bound force removal: the body must name the exact `node`+`epoch` the slot observes; the still-wanted slot respawns only after the executor reports the incumbent gone |
| `POST /admin/v1/world-authority/move` | drains the current WA incarnation; the successor spawns via the NodePlan and takes a bumped authority generation |
| `POST /admin/v1/gateway/swap` | SE-2104: replaces this Gateway process by another build with a short global freeze; body `{revision?, compatibility?, maxFreezeSeconds?}`; 409 when the WA is not serving, a node's build would fail its commands while the Gateway is away, or the new build's contract does not match; the process exits with 0 once the operation is complete ([GatewaySwap.md](GatewaySwap.md)) |
| `GET /admin/v1/gateway/swap` | SE-2104: this process (`instance`), whether a swap runs or the commands are frozen, the deployment's and the Gateway's revision, and the last swap's phases with `freezeMs` |
| `POST /admin/v1/world-authority/swap` | SE-2096: hands the WA to the warm standby with a short global freeze; body `{standby?, maxFreezeSeconds?}`; 409 when no standby waits, the WA is not serving or a node's build would fail its commands in the freeze; the operation's result has the phase times and `freezeMs` ([WorldAuthoritySwap.md](WorldAuthoritySwap.md)) |
| `GET /admin/v1/clients` | stable player/session view: identity, admission state, admin flag, and the authoritative registry route (node/partition) when known |
| `GET /admin/v1/players/moderation` | authoritative promotion entries `{userId, level, revision}` and active admission kick deadlines `{userId, expiresAt}`, including offline players |
| `PUT /admin/v1/players/{userId}/promotion` | set `{level, expectedRevision}` through the current fenced World Authority; manage scope and `Idempotency-Key` required |
| `DELETE /admin/v1/admission/kicks/{userId}` | clear this player's Gateway admission kick deadline; manage scope and `Idempotency-Key` required; bans are unchanged |
| `POST /admin/v1/clients/{id}/kick` | punitive kick (arms the anti-flap cooldown) or, with `{"reconnect":true}`, a rescue reconnect that does not lock the player out |
| `POST /admin/v1/characters/{client}/reset` | `features.characterReset == "v1"`: the last resort for a player a stale character unit row locks out. Drops the client's row, the Registry's save of its body alone and any move, load or duplicate close of it under way, the same as the Registry route `POST /registry/character-units/reset?client=`; the Registry also clears rows on a gone node epoch by itself. The next join takes the path of a client without a row, and a node that still holds a living body reports it again. Manage scope and `Idempotency-Key`; the operation result has `client`, `dropped` (`true`/`false`) and, when dropped, the row's `node` and `nodeEpoch` |
| `GET /admin/v1/admission/bans` | the effective admin ban set |
| `POST /admin/v1/admission/bans` | ban `{userId}`; persisted as an override in `admission-bans.json` under the registry dir (atomic rewrite, `{"banned":[...],"unbanned":[...]}`, applied over the admission config's `banned` at start), and the connected session is disconnected |
| `DELETE /admin/v1/admission/bans/{userId}` | unban, persisted the same way; an unban of an id the admission config bans is kept in `unbanned`, so it survives a Gateway restart until an admin bans the id again. A file without `unbanned` (from an older Gateway) loads with no unbans; an older Gateway ignores `unbanned` |
| `POST /admin/v1/chat` | cluster-global chat send `{message, sender}` routed through the World Authority (the single accept point); `sender` must be a real identity |
| `GET /admin/v1/chat/history?cursor=N&limit=M` | accepted global chat captured at the WA, with `worldAuthorityEpoch` so a resuming reader knows when its cursor became stale (the ring restarts with the WA incarnation) |
| `GET /admin/v1/ship-storage/takes` | the ship storage takes the World Authority holds (#1316): ship `id`, `owner`, `name`, `position` (terminal plus the ship's offset, near where vanilla pastes it), `takenBy` node, `take` id, `taken` (UTC; restarts with a WA restore), `fetched` and `stranded` (blueprint fetched and held 10 min: the WA log says `ship storage take stranded id=...`), with `worldAuthorityEpoch` |
| `POST /admin/v1/ship-storage/takes/{id}/settle` | settle a stranded take `{take, action}` (#1316). Look for the grid first (named `name`, owned by `owner`, near `position`): `release` when it is not in the world, so the ship is listed again; `consume` when it is, so the ship is dropped. The WA refuses (`take_not_settled`) a take that is not the one held or not stranded yet; a Consume or Release its node sends later changes nothing |
| `POST /admin/v1/world-exports` | full-world export as a durable operation: shells out to `MagnetarWorld to-vanilla` with the Registry's unit auto-saves (`--units`, SE-2941), checksums the output, atomically promotes it under the export root, and publishes an artifact descriptor. Requires `--world`, `--export-root`, `--export-data-roots`, and `MAGNETAR_WORLD_TOOL` (503 `exports_unconfigured` otherwise). Consistency is honest: `Quiescent` only when the cluster is Down behind a clean-shutdown snapshot with nothing dirty, otherwise `CrashConsistent` with an `onlineExportNotSnapshotPinned` warning. The tool runs under a GC heap limit (`MAGNETAR_WORLD_HEAP_LIMIT_MB`, default 4096), so it fails the export rather than take the host's memory. When the tool skipped unreadable saves (exit 5) the artifact is published with an `unreadableSavesSkipped` warning |
| `POST /admin/v1/registry-backups` | consistent copy of the registry database for an online cluster backup, as a durable operation: pending registry mutations are written, then SQLite `VACUUM INTO` copies one read transaction from its own read-only connection while the registry keeps writing. The copy (`registry.db`) is published as a `ClusterRegistrySqlite` artifact under the export root, with the newest snapshot id. Requires only `--export-root` (503 `exports_unconfigured` otherwise); `ttlHours` defaults to 6. A backup that copies node data after this operation completes gets the state of a crash at the copy time: saves are write-once and catalogued only once complete, so every save the copy names is a whole file, and newer files are uncatalogued and ignored by recovery. Retention keeps every save the copy names on disk until the artifact is released (`DELETE /admin/v1/artifacts/{id}`) or expires, so the data copy finds them however many newer saves arrive meanwhile (#1275); the hold is in memory, a gateway restart ends it |
| `GET /admin/v1/artifacts` / `GET /admin/v1/artifacts/{id}` | artifact descriptors: format, snapshot, consistency, created/expires, size, per-file SHA-256 + manifest hash, and `retrieval` (`SharedPath` with a scope-validated absolute path in v1; the discriminator already carries `HttpDownload`/`StorageUri` for later) |
| `DELETE /admin/v1/artifacts/{id}` | explicit release (deletes the body, only ever inside the export root, and ends a registry backup's retention hold); TTL expiry cleans up as the fallback. `?backup=stored` says the backup that took this registry copy is stored and verified: only then does the NPC census `backupAt` move, which runs the nodes' bot ship cleanup (SE-1351) |
| `GET /admin/v1/node-control` | node control (T-0320, NodeControl.md): per-host serving/spare targets (runtime, hosts file, actual), every live node in its operator state, what is not counted; see "Node control" below |
| `GET /admin/v1/node-control/history?limit&cursor&host` | stopped nodes, newest first: who, when, why, age, host, forced, replacement |
| `PUT /admin/v1/node-control/hosts/{host}` | runtime serving/spare targets of one host (until the next start) |
| `POST /admin/v1/node-control/remove` | drain and stop the selected node; its host's target drops by one |
| `POST /admin/v1/node-control/recycle` | drain and stop the selected node; a spare (or a new node) replaces it, the count is unchanged |
| `POST /admin/v1/node-control/hosts-file` | the launcher's `start` applies the hosts file: every live node to the history, fresh ids for the whole plan |
| `GET /admin/v1/roll` | the managed roll (SE-2095, ManagedDeployment.md "Roll"): `current` and `candidate` revisions, `state` (`Rolling`, `Rolled`, `Aborted`), steps done, the step in flight, the abort reason, the last health gates, and per regular slot the revision it is assigned to and runs; 409 `roll_unavailable` without a managed deployment |
| `POST /admin/v1/roll` | start or resume a roll `{candidate}` onto a revision staged on every Host; 409 `roll_conflict` when the cluster is not Serving, has no hot spare or another candidate is recorded |
| `POST /admin/v1/roll/abort` | stop the round where it is `{reason}`; a recycle already draining finishes; nothing is rolled back |
| `GET /admin/v1/diag?depth=...` | the Orchestration §11.1 structured snapshot behind the versioned envelope and scope check; filters (`node`, `partition`, `player`, `entity`, `limit`, `cursor`) unchanged |
| `POST /admin/v1/triggers/{task}` | run a maintenance task through the same code path as the scheduler; stable vocabulary `balance`, `save`, `split-sweep`, `membership-eval`, `conceal-eval`, `compact`, `catalog-gc`, `rotation-check`; scoping via `node`/`partition`/`unthrottled` query params joins the idempotency fingerprint |

Every mutating route requires an `Idempotency-Key` header and answers with a durable
operation record: `202` while the effect is still running, `200` with the recorded
outcome once terminal. Retrying with the same key — including after a lost response or a
Gateway restart — replays the record instead of repeating the effect; reusing a key for a
different request is refused with `409 idempotency_key_reuse`.

## Player moderation

Contract package `0.11.0` adds the three routes above and feature `playerModeration: v1`
without changing HTTP wire v1. Check operation capabilities before enabling an action.
Roles are exactly `None`, `Scripter`, `Moderator`, `SpaceMaster` and `Admin`; `Owner` is
not assignable. User IDs must be nonzero. An absent user in a non-null promotion map
has role `None`, revision 0. A null `promotions` means the WA is unavailable or too old;
`promotionError` explains why, while Gateway cooldowns remain available.

The role request includes the revision observed for that player. A stale request completes
as a failed operation with `revision_mismatch`; refresh before a new decision. The Gateway
sends the operation GUID through its existing WA command lane, fenced by WA generation
and correlated by subsystem, sequence and operation GUID. Only Gateway-originated admin
commands are accepted. No node selected from the player's current placement owns the role.
Success acknowledges the WA's game-thread update and queued cluster replication; a
disconnected replica catches up through the existing snapshot resync.

The WA promotion map, revisions and explicit `None` demotions are captured with the command
ledger in an appended optional global-save section. Earlier saves still load and seed from
their checkpoint. Startup seeds cannot overwrite known roles. Nodes reapply the current
map when player loading restores stale checkpoint data during reconnect or movement.
Global saves and role changes wait for initial promotion seeding; an early role command
fails with `promotion_not_ready` without bypassing the checkpoint-loading grace period.
Refresh before submitting a new action. Journaled changes after a recoverable
save replay on its replacement WA, under the existing journal policy (including its
bounded fail-open behavior) and [state durability](StateDurability.md) rollback limits.
Use matching Gateway and node builds; older nodes do not implement the new WA commands.

A lost or invalid WA acknowledgement completes the Gateway operation with
`promotion_uncertain`, never success. Retry the **same key and identical request** to
reconcile that WA ledger GUID. The revision check prevents an undelivered old request
from overwriting a newer decision. Quasar retains this outcome as in progress and
reconciles the original request after reconnect or restart.

Punitive kicks impose five minutes in `AdmissionBook` (`kickTimeoutSeconds` in the admission
config, default 300; tests set a few seconds). Clearing a cooldown removes
only that user's deadline; it does not unban, change reserved slots or affect other users.
A replay of a completed clear does not remove a subsequent kick. These deadlines remain
in memory and disappear on Gateway restart, matching existing behavior. An interrupted
clear is failed as `clear_interrupted`; refresh before sending a new clear. Roles persist
through clean cluster restart, WA replacement, player reconnect and node movement.

CLI: `player-moderation`, `player-promotion USERID LEVEL EXPECTED_REVISION`, and
`clear-kick-cooldown USERID`. Mutations accept `--key` as usual.

## Offline partitions

Contract package0.9.0 adds `features.offlinePartitions == "v1"`; wire protocol stays1.
Absent capability means unsupported. DTOs are in `OfflineContract.cs`.

| Endpoint | Purpose |
| --- | --- |
| `GET /admin/v1/offline/partitions` | Typed catalog, exact Final IDs, live holder/proxy node IDs, offline clock, profile confidence/unknowns and pending load reason |
| `GET /admin/v1/offline/details?node=ID&partition=P` | Existing profiling groups and compensation results for the exact online owner or offline Final holder; per-block electricity, producer fuel, production, chips and zone state |
| `GET /admin/v1/offline/cache` | Current WA's typed throughput entries, including per-key epochs |
| `GET /admin/v1/offline/prediction?node=HOLDER&partition=P&hours=H` | Prediction only, finite0..168 hours, exact offline Final; query scope. Never profiles, claims, loads, applies or saves |
| `POST /admin/v1/triggers/profile?node=OWNER&partition=P` | Exact online owner, generation-checked at the node; normal profiling policy, manage scope and durable operation/idempotency key |
| `POST /admin/v1/offline/cache/clear` | `{key, expectedEpoch}`; current WA performs atomic epoch CAS within its existing journaled command. Manage scope, durable operation and stable WA ledger operation ID; retries replay the result |

`PartitionSummary` gains defaulted `offline`, `offlineGameFrame`, `profileGroups` and
`remoteUsers`. Reads return typed summaries, never arbitrary node diagnostics or tokens.
Targets are registry node IDs; caller URLs and file paths are never accepted. A query
rechecks ownership/exact Final after reading and refuses a changed target. A node request
has a bounded cancellation deadline. Error envelopes use `invalid_arguments`400,
`partition_not_found`404, `offline_target_mismatch`409, `partition_not_offline`409,
`node_unavailable`503, `offline_unsupported`501 and `node_request_failed`502.
For cache clear, an epoch conflict is a failed durable operation with `epoch_mismatch`;
the existing terminal-operation HTTP200 rule applies. Missing `expectedEpoch` is invalid.
Cache clears retain the existing global-command journal-before-answer path and its
inherited journal fail-open policy. No new durability mechanism is introduced.

CLI spellings: `offline-partitions`, `offline-details NODE PARTITION`, `offline-cache`,
`offline-prediction HOLDER PARTITION HOURS`, `offline-cache-clear KEY EXPECTED_EPOCH`
(last takes `--key`); profile uses `trigger profile --node OWNER --partition P`.
`--self-test offline-admin` checks HTTP auth/scopes, exact routing, read-only state,
finite hours, CAS/replay, legacy nodes and audit using a private fake node.

## Node control

Feature flag: `GET /admin/v1/capabilities` → `data.features.nodeControl == "v1"`. The operator model is
[NodeControl.md](NodeControl.md); DTOs are in `AdminContract.cs` (contract package 0.5.0, protocol version
stays 1; `NodeStatus`, `NodePlan` and `ClusterStatus` are unchanged).

```text
NodeControlView { revision, differsFromFile, hostsFile: {sha256?, appliedAt?}, hosts: HostView[],
                  nodes: OperatorNode[], notCounted: NotCountedNode[], active, managed }
HostView        { host, serving: TargetCount, spares: TargetCount, ramFloorMb?, diskFloorMb?, warnings[] }
TargetCount     { target, file? (null = host not in the file), actual (nodes Serving / Spare now) }
OperatorNode    { node, host, position, pid?, startedAt?, servingSince?, ageSeconds?,
                  state: Starting|Serving|Spare|Draining|Stopping|Failed, partitions, clients,
                  stop?: {kind: remove|recycle|decrease|failed, actor, why, deadline, forced, requestedBy?,
                          requestedAt?, forcedAt?, now, detail?}, replaces?, replacedBy? }
NotCountedNode  { node, role: WorldAuthority|Gateway, host?, pid?, startedAt?, ageSeconds? }

HostTargetsUpdate { serving?, spares?, reason?, requestedBy? }          // null keeps the current value
NodeStopRequest   { selector, now = false, timeoutSeconds?, reason?, requestedBy? }
HostsFileApply    { hosts: {"<host>": {serving, spares, ramFloorMb?, diskFloorMb?, region?}}, sha256?, resume }  // resume is ignored

NodeHistoryPage   { records: NodeHistoryEntry[], nextCursor? }
NodeHistoryEntry  { seq, node, host, pid?, startedAt, endedAt, ageSeconds, outcome, actor, requestedBy?, why,
                    forced, replacedBy?, partitionsAtStop }
```

- `selector`: `node-9`, `12345@polaris` (PID@host) or `polaris#2` (host#position: k-th live node on the host by
  process start, oldest = 1, Draining/Stopping/Failed included). Resolved on the server; the operation's
  `target` is always the resolved id.
- `timeoutSeconds` omitted = the registry default (`CLUSTER_DRAIN_TIMEOUT_SECONDS`, 300). `now: true` forces at
  once; on a node already draining it escalates to force.
- `stop.deadline` is the effective force time (it moves out while partitions recover); `stop.detail` explains a
  waiting stop (`"drained; waiting for the launcher to stop the process"`, `"forced; still owns 3 partition(s)..."`).
- `servingSince` is set for Serving and Draining nodes (registration, or spare activation).
- History `outcome`: `remove`, `recycle`, `decrease`, `failed`, `restart` (the start applied the hosts file;
  actor `start`), `closed` (the registry closed the node itself). `actor` is the admin actor (token name or
  `loopback`), `registry` for failures; `requestedBy` the caller's free text (the CLI sends `$USER@host`, the
  rotator `rotator`). At most 2000 records; page with `?cursor=<nextCursor>` (a `seq`), limit 1..2000, default 50.
- Mutations need an `Idempotency-Key` and finish at once (HTTP 200, `state: Succeeded`). Kinds:
  `node-control-set`, `node-control-remove`, `node-control-recycle`, `node-control-hosts-file`; `target` is
  the host, the resolved node id, or the sha256. `result` (string map): `revision`, `node` (remove/recycle),
  `replacement` (when one was chosen), and `actions` / `warnings` as JSON-encoded string arrays, e.g.
  `{"revision":"4","node":"node-2","replacement":"node-4","actions":"[\"draining node-2 @polaris (recycle)\",\"activated spare node-4 @polaris\",\"planned spare node-5 @polaris\"]","warnings":"[]"}`.
  Convergence is watched in `GET /admin/v1/node-control`.
- Refusals are answered before anything is recorded: 400 `invalid_arguments` (bad body, a count outside 0..16,
  a set with neither count, an empty selector, `host#0`, a hosts file with no serving node), 404
  `selector_not_found`, 409 `selector_ambiguous`, 404 `host_not_found` (a PUT for a host not in the hosts file),
  409 `last_serving_node` (0 serving targets cluster-wide), 409 `already_stopping` (a node already stopping or
  failed; `now: true` escalates instead), 409 `node_control_inactive` (remove/recycle before the hosts file or
  any target), 409 `managed_inventory_fixed` (any mutation on a managed deployment; list and history work
  there, read-only). A retry with a key that already names an operation replays it.
- Events: `node.planned`, `node.activated`, `node.spare`, `node.stop-requested`, `node.closing`, `node.forced`,
  `node.gone`, `node.failed`, `node-control.targets`, `node-control.hosts-file`.
- The node plan (`GET /admin/v1/plan`) carries the decisions to the launcher: one slot per planned node
  (`slotKey` = node id, `host`), goal `Wanted` → spawn, a stop sets goal `Draining` with
  `incumbentAction: Draining` (leave it running), then `Kill` once the node is empty (stop it, report `Gone`);
  a gone node's slot is dropped. Populating it in unmanaged mode turns on `executorSilence` and the spawn-failure
  alerts: a launcher must keep heartbeating.
- Legacy: `POST /registry/scale?nodes=N` maps to a set of the sole host's serving target (409 `multiple_hosts`
  with more than one host; `force`/`retire` ignored); `GET /registry/scale` keeps its fields and adds `warning`
  and `hosts`. Both are deprecated.

Out of this contract by design: down-state lifecycle (start, import/restore, registry
rebuild) stays on the packaged cluster CLI — the REST contract promises every operation
**while the Gateway API is reachable**. Promote/demote waits for the WA global-state path
(v1.1); partition mutations are internal; per-node plugin inventory/config/stats/logs are
deliberately carried by optional cluster-mode Quasar Agents, not this API.

## Auth scopes

Beyond loopback, two credential kinds open `/admin/v1`:

- `CLUSTER_ADMIN_TOKEN` — the legacy single token, mapped to the `manage` scope with
  audit actor `admin-token`.
- `CLUSTER_ADMIN_TOKENS` — path to a JSON file of named, scoped tokens:

  ```json
  {
    "tokens": [
      { "name": "quasar", "scope": "manage", "sha256": "<hex of SHA-256 of the token>",
        "previousSha256": "<optional rotation slot>" },
      { "name": "monitor", "scope": "query", "sha256": "<hex>" }
    ]
  }
  ```

  Only hashes are at rest. The file is re-read whenever its size or mtime changes, so
  editing it rotates or revokes on the next request without a Gateway restart; a
  malformed edit keeps the last good set. `query` tokens may call every GET; a mutation
  attempt is refused with the stable `403 authorization_denied` envelope and an
  `admin.denied` audit event. `manage` tokens may call everything. The token name is the
  audit actor on every mutation event.

Legacy routes outside `/admin/v1` keep accepting only `CLUSTER_ADMIN_TOKEN`.

A node's F3 kick and ban (SE-1197) use a third credential on exactly two routes,
`POST /admin/v1/clients/{id}/kick` and `POST /admin/v1/admission/bans`: the cluster join
token the node already presents to the registry, plus an `X-Cluster-Moderator` header with
the Steam id of the admin who pressed the button. The Gateway accepts it only when that
admin is on its own `administrators` list, is connected, and is attached to the node named
in `X-Cluster-Node`; otherwise it answers `403 moderator_refused` and records
`admin.denied`. The audit actor is `node:<node>/admin:<steamId>`. Every other route still
answers the join token with 401. A request that names a moderator is held to these rules
on a loopback Gateway too, where the admin contract is otherwise open. A node holding the
join token can therefore kick or ban only while a Gateway-listed admin is online, and the
action is recorded under that admin.

## Events

The Gateway appends an ordered event record for every phase change, node lifecycle
transition (`node.registered`, `node.closing`, `node.empty`, `node.dead`), alarm
(`alarm.handover-blocked`), and admin audit entry. Recent events are held in memory and,
when `--registry` is configured, persisted to `events.jsonl` under the registry directory
(size-bounded, rolled once). Appends update the in-memory ring and a bounded background
queue without doing disk I/O under orchestration locks. The writer batches up to 128
records, with a 100 ms collection window for small batches; recent-tail reads use only
the ring. Slow storage or queue overload can truncate the persisted audit history.
Graceful shutdown drains admitted records for up to five seconds and, when storage is
healthy, writes an `events.gap` high-water marker for dropped final records so sequence
numbers are not reused after restart. An unclean stop can lose unflushed events.
This is an observability tail, not a durable mutation acknowledgement. `GET
/admin/v1/events` serves the tail by cursor; `earliestRetained` tells a resuming reader
whether it missed truncated history.

## Thin admin CLI

`ClusterRegistry.Cli` is a thin HTTP client over exactly these routes — one CLI
spelling per HTTP operation, no hidden local work:

```bash
CLUSTER_GATEWAY_URL=http://127.0.0.1:29416 \
  dotnet run --project ClusterRegistry.Cli -- status
```

Reads: `health`, `capabilities`, `status`, `plan`, `recovery-readiness`, `nodes`,
`world-authority`, `partitions`, `partition-at X Y Z`,
`units [--node N] [--state Online|Flipping|Unloading|Offline]`, `unit ID`, `unit-at X Y Z`, `snapshots`, `config`, `clients`, `bans`,
`chat-history [--cursor N] [--limit M]`, `ship-storage-takes`, `events [--cursor N] [--limit M]`,
`operations [--limit M]`, `operation ID`,
`diag [--depth D] [--node N] [--partition P] [--player S] [--entity E] [--limit M] [--cursor C]`.
Mutations (each takes `--key IDEMPOTENCY_KEY`, generated when omitted):
`shutdown [--grace N] [--force-after N] [--emergency]`, `gateway-restart`,
`save-all [--sweep]`, `config-set FILE|-`, `node-close SLOT [--force-after N]`,
`node-kill SLOT NODE EPOCH`, `wa-move [--force-after N]`,
`trigger TASK [--node N] [--partition P] [--unthrottled]`,
`kick CLIENTID [--reconnect]`, `character-reset CLIENTID`, `ban USERID`, `unban USERID`,
`chat MESSAGE --sender STEAMID`, `ship-storage-settle SHIPID TAKEID release|consume`,
`world-export [--ttl-hours H]`, `registry-backup [--ttl-hours H]`, `artifact-release ID`,
`node-control-set HOST [--serving N] [--spares S] [--reason R] [--requested-by W]`,
`node-control-remove SELECTOR [--now] [--drain-timeout S] [--reason R] [--requested-by W]`,
`node-control-recycle SELECTOR [same options]`, `node-control-hosts-file FILE|-`,
`roll-start CANDIDATE`, `roll-abort REASON`
(reads also include `artifacts`, `artifact ID`, `node-control`, `roll` and
`node-control-history [--limit M] [--cursor N] [--host H]`).
Gateway JSON is printed
unchanged on stdout; diagnostics go to stderr. `--url` overrides the env var,
`--timeout SECONDS` sets the deadline, `CLUSTER_ADMIN_TOKEN` is sent as the bearer
when set. Exit codes are deterministic: `0` success, `2` usage, `3` authorization,
`4` timeout/unavailable, `5` Gateway rejection, `6` invalid or incompatible protocol.

## Tests

- `ClusterRegistry --self-test` sections: `admin-contract` (DTO mapping and wire shape),
  `admin-auth` (scoped token file, rotation, revocation), `admin-events` (event log
  cursor, persistence, roll), `admin-operations` (idempotent durable operations),
  `admin-fleet` (status severity and fleet reads), `admin-lifecycle` (config CAS,
  provenance-bound kill), `admin-admission` (durable bans), `admin-artifacts` (checksum
  manifest, artifact store, TTL, scope-guarded delete), `lifecycle-request` (node-link
  protocol), and the node-control sections `node-control-ids`, `-states`, `-policy`,
  `-remove-recycle`, `-force`, `-history`, `-hosts-file`, `-selectors` (with the
  node-control routes and the managed read-only case in `admin-contract` and `admin-operations`),
  `partition-at` (the cover rules; its route and scope are checked in `offline-admin`), and
  `steam-logon` (the logon state, gateway-rs's wire, the status severity, and the login token
  leaving the environment and every report).
- `cargo test -p gateway-rs`: `steam::tests::logon_state_reaches_cluster_registry` (the logon state
  and its `logon` SteamEvent) and `e2e::the_steam_login_token_leaves_the_environment_and_never_reaches_the_log`
  (the real binary: `/proc/<pid>/environ` and stderr, main and region relay).
- `ClusterRegistry.Cli --self-test` asserts the parser, the exit-code table, and the
  **static parity sweep**: the CLI command registry maps 1:1 onto
  `AdminProtocol.Operations` and every spelling parses to its operation's method+route,
  so a new route cannot land without a CLI spelling.
- `Test/scenarios_admin.py` (P3-ADM-01..03) is the **dynamic parity sweep** (P4-QSR-01/09 shape) against a
  real Gateway process: all reads with envelope/header, 401/403/200 across no-token /
  query-token / manage-token on a non-loopback bind, missing-key 400, idempotent replay
  and `idempotency_key_reuse` 409, config CAS, SIGKILL + warm restart replaying the same
  operation and resuming the event cursor without duplicates, and CLI-vs-HTTP data
  equality.

Managed Host execution uses the separate authenticated [executor contract](ManagedDeployment.md). An unmanaged
multi-host start (T-0321) uses the same contract: cluster-hostd on each host polls `POST /executor/v1/heartbeat`
with an Executor-scope token named after its host, minted per start into `CLUSTER_ADMIN_TOKENS`
(NodeControl.md "cluster-hostd").

## Quasar player access

Contract 0.12.0 adds `PUT /admin/v1/players/access`, advertised with
`playerAccess: v1`. It requires manage scope; query/executor credentials cannot
publish access decisions. The body is a complete version-1 `PlayerAccessPolicy`
for `cluster:<registered-cluster-id>`, with a monotonic settings revision, issue
and expiry times, whitelist flag and per-Steam decisions. Issue time may be at
most 30 seconds ahead; policy life is at most two minutes and at most 4096 unique
players are accepted. Promotions are limited to None through Admin.

This is an idempotent expiring snapshot replacement, rather than a durable admin
operation for every heartbeat. Equal refreshes are safe; older revisions/times
are refused. Quasar renews unchanged active policy every 30 seconds and sends
changes sooner. The CLI spelling is `player-access-set FILE` (`-` reads stdin).
The response is `PlayerAccessStatus` in the normal v1 envelope.

The Gateway persists the admission policy in Registry storage before publication
and checks it both on ticket validation and final admission. Stale enabled
whitelists refuse new joins. Priority bypasses only the player cap; bans,
cooldowns and whitelist remain authoritative. Gateways advertising
`playerAccessGrace: v1` accept an optional `kickDelaySeconds` from 1 to 300,
defaulting to 30. With `playerAccessLobby: v1`, a player waiting for authorization
enters the configured lobby whenever its station, zone and game node are ready.
Guests can walk, chat and interact inside the zone. Authorization releases them
during the same session. If the lobby is unavailable, a new player waits at the
Gateway until the lobby becomes available, access is granted, or the delay
expires. Confirmed revocations use the same lobby and delay. An infrastructure
outage alone does not revoke a playing member's grant.

The Gateway sends role grants to the World Authority through the fenced,
journaled `promotion-access` command. Baselines, entitlements and expiry persist
in the promotion snapshot, so a replacement authority expires grants without
Quasar online. Manual assignments at least as high as the grant update the
baseline. A new player's default role remains their baseline when it is assigned
during a Discord grant. Forgetting a player clears their saved overlay as part
of removing their promotion entry. Lower admin assignments fail with `promotion_managed_by_discord` until
the mapping is lowered or removed. Owner is never assignable.

A promotion publication failure returns 503 after admission has been persisted;
Quasar retries on its next check. Operator UI must distinguish this partial
application from complete readiness. Upgrade Gateway and role plugins together;
older packages do not implement this capability.

Release metadata declares `playerAuthentication: 1` in
`cli/deployment-capabilities.json`. Quasar refuses deployment inputs from a
package lacking that capability while this cluster has an enabled access policy.

## Lobby anchor

The [lobby anchor contract](Lobby.md) defines the versioned read and write used by Quasar's Partitions view.

| Endpoint | Purpose |
| --- | --- |
| `GET /admin/v1/lobby` | `LobbyStatus`: revision, nullable anchor (grid, live partition, name, position, `moveRevision`, `dedicated`), serving owner, state and, with `lobbySpawn=v1`, the nullable guest landing `spawn`; query scope |
| `PUT /admin/v1/lobby` | `LobbyUpdate`: an existing grid by ID or a blueprint, with an optional position; places the station alone in a dedicated lobby partition. Manage scope, `Idempotency-Key`, `expectedRevision` |
| `GET /admin/v1/lobby/site` | `LobbySite`: the site an automatic placement would choose now, or null with the reason; query scope |

`lobbyPartition=v1` advertises the dedicated partition, the optional position, the `lobby` flag of
`PartitionSummary` and `GET /lobby/site`. `lobbySpawn=v1` (contract 0.17.0) adds `LobbyStatus.spawn` and the
`spawn*` keys of the `PUT /lobby` result: the respawn block guests land at, how it was chosen and what to fix
([Lobby.md](Lobby.md#guest-landing)). Operation results and error codes are listed in
[Lobby.md](Lobby.md#operation-results-and-errors).

## Units

Contract 0.21.0 adds `features.units == "v1"` (query scope). A unit is a connected grid group that one node simulates
at a unit epoch; its id is the group's lowest grid entity id ([GhostGrids.md](../GhostGrids.md)). The partition
routes stay beside these until partitions are removed (SE-2946).

`GET /admin/v1/units` lists every owner row by unit id:

```
{ unit, state, owner?, epoch, grantTarget?, grantEpoch?, place?, loadUs?, speed?, fast, aboard, players[],
  save?, pin?, lobby }
```

- `state`: `Online` (a node simulates it), `Flipping` (a grant to `grantTarget` at `grantEpoch` is pending),
  `Unloading` (its owner was asked to park it) or `Offline` (parked; no node simulates it, `owner` is null).
- `place` is `{x, y, z, radius}`: where the owner last measured the unit, if within 10 s, else for an offline unit
  its parked sphere. `loadUs` is the owner's measured simulation cost in µs per second; `speed`, `fast` and `aboard`
  (a player sits in it) come from the same report and are absent without one.
- `players` are the Steam ids whose character rides the unit, from the character unit rows (SE-2940); empty on a
  Gateway without them.
- `save` is the newest auto-save the Registry holds: `{stamp, writtenAt, node, epoch, entities, parked}`. `entities`
  counts every saved entity, grids and the loose entities riding with the unit; `parked` marks the final save of a
  parked unit.
- `pin` is the node placement holds the unit on (a test pin, a respawn summons or the lobby), else null.

`node=` keeps the units a node owns or is granted, `state=` one state (400 `invalid_arguments` for another value).
`GET /admin/v1/units/{unit}` adds `previous` (the owner before the last flip), `nextEpoch`, `probing`,
`pendingDecisions`, `unload`, `respawnPoints`, `placeAgeSeconds`, `saveSha256`, `saveBytes` and `offlineProfiles`.
`GET /admin/v1/units/at?x=&y=&z=` answers `{covered, unit?, state?, node?, distance?, radius?}`: the unit whose sphere
holds the position (`covered`, the deepest one when spheres overlap), else the nearest one; `distance` is metres to the
sphere's surface, negative inside. Coordinates as for `partitions/at`.

`status.counts.units` is `{total, online, flipping, unloading, offline, pinned}`, and `/diag` carries the same object
as `registry.units`. `GET /node-control` gives each node's simulated `units`. A client in `GET /clients` carries
`character` and `carrierUnit` (0 alone) once the Gateway has its character unit row. CLI spellings: `units`,
`unit ID`, `unit-at X Y Z`.

## Partition at a position

Contract 0.19.0 adds `features.partitionAt == "v1"` and `GET /admin/v1/partitions/at?x=&y=&z=` (query scope; world
coordinates in metres, at most 1e12 in magnitude). It answers which partition's neighbourhood holds a position, so a
caller can act there (create a grid, inspect, clean up) on the node that already simulates it. A grid created anywhere
belongs to its creating node first; when it lands inside another node's envelope, the co-location pass moves it a few
seconds later.

```
{ covered, partition?, offline, node?, distance?, envelope?, ageSeconds, complete, reason?, partial?, unit? }
```

The space it searches is the voxel reset's occupancy (`VoxelResetOccupancy`): the Gateway's last complete partition
report pass, the offline partition rows, and, for a live partition the pass does not list (its node closed and
draining, a handover or recovery since the pass), the member spheres the Gateway last saw it with.

- A partition with a row in the pass **covers** the position when the position is within the co-location envelope
  D + m (sync distance plus margin, from its node's report) of one of its member spheres. That is the gap the
  co-location pass measures between two partitions, taking the position as a point. A grid created on another node is
  pulled in only within the cost model's engage fraction of that (`ColocationEngageFraction`, 0.875 × (D + m) in the
  deployed model); within the full envelope only when it is created on `node`.
- Any other partition (offline, or remembered) covers it within the sync distance D, the distance at which a static grid
  wakes an offline one.
- A partition without member spheres (a node that predates them) is judged by its bounding sphere. The bounding sphere is
  not used otherwise, since a spread-out partition's sphere holds kilometres of empty space.
- A fast partition (over `fast.enterMps`, 1000 m/s by default) is left out: it joins and wakes nothing until it slows
  down. The co-location pass also adds a closing-speed lookahead, so a moving partition may join a grid from further out.
- `node` is the node that reported the partition in the pass, not the registry owner now. For a remembered partition it
  is the registry owner when that node is in the pass, otherwise null; an offline partition has none. A partition the
  pass lists while its offline row still stands is mid-load and counts as reported.
- Among covering partitions one with a `node` wins, since it is already simulated there. Then the smallest `distance`
  wins, then the lower id. When nothing covers, `partition` is the nearest one with `covered: false`, or null.
- `complete` is false while a live partition has no known position at all (never in a pass and recovering, unowned, or
  owned by a node that did not report, or new since the pass); `reason` names them. Only a `complete` answer with
  `covered: false` says the position is empty.
- `partial` is set while the newest automatic pass is partial (`no partition report from <nodes>`): one node that does
  not answer keeps the last complete pass in use, so `ageSeconds` grows for as long as that lasts. While automatic
  handovers are suspended the pass runs only when a partition is offline; with none, `ageSeconds` grows too.

`distance` is metres from the position to the envelope's edge (negative inside) and `envelope` the D + m or D applied.
Errors: `invalid_arguments` 400 for a missing, non-finite or out-of-range coordinate, `partition_reports_unavailable`
503 before the first complete pass. CLI spelling: `partition-at X Y Z`.

Contract 0.21.0 adds the optional `unit` for units, which hold no partition: when the occupant found is a unit, `unit`
is its id, `partition` is null and `node` is its owner (null while it is offline). The field stays absent until the
lookup counts units as occupants ([SE-2941](https://tasks.cometworks.se/tasks/SE-2941)). `GET /admin/v1/units/at`
answers for units alone, by their reported spheres.

## Steam logon

Contract 0.20.0 adds `features.steamLogon == "v1"` and `ClusterStatus.steamLogon` in `GET /admin/v1/status` (query
scope): how the Gateway's Steam GameServer logged on and how far it got, so an operator sees a rejected or expired
login token (`CLUSTER_STEAM_LOGIN_TOKEN`, [EnvVars.md](EnvVars.md#steam-login-token)) without reading stderr.

```
"steamLogon": { "mode": "Token", "state": "Failed", "lastResult": 102, "lastResultName": "GSLTDenied",
                "retrying": false, "serverSteamId": null, "changedAt": "2026-12-19T20:14:03+00:00" }
```

- `mode`: `Token` (logged on with the login token, the SteamID stays across processes) or `Anonymous` (a new SteamID
  every process). The token itself is never part of any response, log line or report.
- `state`: `Connecting` (since the start, or again after a lost logon), `Connected`, or `Failed` (the last attempt
  failed).
- `lastResult`: the Steam `EResult` of the last failure or lost logon, kept after a later connect; null when there was
  none. `lastResultName` is its name without `k_EResult`. Typical ones: `GSLTDenied` (102) or `InvalidParam` (8) for
  a token Steam does not accept, `GSLTExpired` (106), `AccessDenied` (15), `Banned` (17), `NoConnection` (3) or
  `ServiceUnavailable` (20) while Steam is unreachable, `LogonSessionReplaced` (34) or `LoggedInElsewhere` (6) when
  another GameServer logged on with the same token ([GatewaySwap.md](GatewaySwap.md#one-logon-per-login-token)).
  One the Gateway does not name is `EResult<n>`.
- `retrying`: Steam keeps trying to log on by itself: true while connecting, Steam's own flag after a failure, false
  once connected. A `Failed` logon that does not retry stays failed until the process restarts.
- `serverSteamId`: the GameServer's SteamID while `Connected`, otherwise null.
- `changedAt`: when `state` last changed (a failure after a failure keeps it).

`steamLogon` is null when the Gateway has no Steam frontend (`--steam` unset), and with the external relay while the
main gateway-rs is not connected or has not reported its logon yet: within about 5 s of connecting, and never for a
gateway-rs older than this build. A `Failed` logon adds the reason code `steamLogonFailed` and makes `health` at least
`Warning`: Steam clients cannot join while it lasts. `Connecting` alone changes no severity.

Where the state comes from:

- **In-process frontend** (`SteamFrontend.cs`): its Steam callbacks. The admin listener starts only after the
  frontend obtained a SteamID (`DirectGateway.Run`), and a frontend without one after 30 s stops the process with
  `Steam GameServer did not obtain an identity: token logon, failed, last result GSLTDenied (102), retrying=False`. So
  this frontend reports `Connected`, and later a lost logon; a token Steam refuses at start shows only in that line
  (stderr and the diagnostic report), not in the API.
- **gateway-rs** (`--relay external`, the managed default): its logon callbacks with the raw EResult
  (`steam.rs`, `Logon`). It keeps serving without a SteamID, so the API shows every state. Every change reaches
  ClusterRegistry as a `logon` SteamEvent and the state is part of gateway-rs's Status `steam.logon`
  ([RelayIpc.md](RelayIpc.md)); a ClusterRegistry that starts beside a running gateway-rs reads it from Status.

`/transport/status` shows the same object, in the IPC's form, as `steam.logon`. Region relays report theirs in their
own Status; the admin status covers the main GameServer only.

