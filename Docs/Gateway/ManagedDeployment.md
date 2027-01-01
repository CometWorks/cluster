# Managed deployments and executors

Quasar consumes the entire verified release archive. Required cluster plugins stay
packaged Local plugins; compatibility plugins remain implicit Magnetar core plugins.
Cluster 1.1.0 requires Magnetar 2.4.2.1 or newer with managed configuration and
plugin services, including unmanaged launches. Release builds, CLI node startup and
managed preparation check the actual PluginSdk contract version (the assembly version
for a Magnetar that declares no contract) and required types using
`ClusterRegistry --check-plugin-sdk PATH`. An incompatible SDK is refused before launch;
the displayed launcher version alone is insufficient. Magnetar PR #57 must merge and
a compatible release must be available before this cluster release ships. The Gateway now ships an apphost executable.

`cli/managed_deployment.py` performs nonlaunching production preparation. `convert`
runs the shipped MagnetarWorld `to-split` command into a new staging directory, verifies
the source is unchanged and promotes the result. Besides the world, `to-split` writes the world's units into
`units-seed/` (SE-2946). `prepare` consumes a hash-approved
specification, a verified installation and pinned world seed. It emits a per-host
execution bundle, config files, canonical plugin envelopes and initial data directories.
Preparation accepts Workshop mods only when the caller supplies one locally staged
`<id>.sbm` directory per listed mod and a SHA-256 inventory in `modFiles`. The
`--mods` input goes into every node seed; nodes and World Authority load these
bytes locally and never fetch Workshop content at start. The seeds share files by hard
link wherever no write can reach them (SE-2874): a read-only mod or plugin input file, like
Quasar's content store objects for the mods and the installation's plugins, is linked rather
than copied, a writable one is copied, and the node seeds' premade worlds link one read-only
copy of the world seed. Quasar.Host copies everything but the mods into each node's own
folders. The inventories of one preparation hash each file once. A `profileSettingsXml` patch
updates session settings and the mod list in a copy of the world seed. The bundle
records `profileContent` so Quasar.Host can apply the same selection to stopped,
preserved worlds. Cluster 1.1.11 advertises this with `managedProfileMigration: 1`.
The Host rewrites those checkpoints, so node admission compares what the checkpoint says, not its
bytes: the Gateway hashes the session settings and mod list of its `CLUSTER_WORLD` at start, and every
node hashes those of its own at registration (`Shared/Cluster/WorldSettingsHash.cs`, SE-796).
The Quasar Host command wraps preparation; it never invokes the test CLI's `fresh`
(with or without `--wipe`), test identity constants or accept-all frontend.

Preparation does not write Python bytecode into the verified package. Hosts should
also invoke the script with `python3 -B` when consuming older packages, including
1.1.0, whose initial helper import otherwise creates an unpinned `__pycache__` file.

The cluster runs on units only (SE-2946), and a new cluster starts with its registry made from the world's
`units-seed/`. On the Gateway host `prepare` runs `ClusterRegistry.dll --convert-units apply --fresh seed/registry
seed/world/units-seed`, which writes a registry in unit format 2, and the bundle seeds `gateway/registry` with it, as
it seeds the world: Quasar.Host copies it before the Gateway first starts. A runtime that already has a registry keeps
it, since Quasar.Host never seeds over existing data. A world converted by a release from before SE-2946 has no
`units-seed/`, and `prepare` refuses it: convert the world again with this release.

A registry in unit format 0 or 1 that still holds partition rows, partition saves or offline partitions refuses to
start. Stop the cluster cleanly on its old release and convert the stopped registry directory: `--convert-units
plan REGISTRY_DIR PLAN_JSON`, `MagnetarWorld to-units PLAN_JSON OUTPUT_DIR`, then `--convert-units apply
REGISTRY_DIR OUTPUT_DIR` (see "Converting a world" in `Docs/GhostGrids.md`). This release still reads worlds in unit
format 0 and 1 for that.

The specification names `schemaVersion: 1`, `clusterId`, `worldId`, `serverName`,
`binaryVersion` (the node's game BuildVersion), `memberLimit`, `administrators`, `hosts`,
`gatewayHost`, `gatewayControl`, `steamListen`, `internalNetworks`, `worldFiles`, `nodes`,
and host environment-variable names `joinTokenEnvironmentVariable`,
`adminTokenEnvironmentVariable`, `adminTokensFileEnvironmentVariable`.
The optional `worldName` is the world name players see: each node's cfg `WorldName` (which becomes the loaded
session's name) and the Gateway's Steam map name in `admission.json`. Without it they get `worldId`, which
stays the cluster's identity either way. The node's save folder is `Saves/<worldId>` whatever the name
(`CLUSTER_SAVE_FOLDER`), because that is where Quasar seeds the mods' world storage. The optional `messageOfTheDay` and `messageOfTheDayUrl` go into each node's
cfg as `MessageOfTheDay` and `MessageOfTheDayUrl`; the node a player spawns on shows it.
`steamListen` is the production client frontend. The optional `directListen` additionally starts
the Direct Transport frontend (`--direct --listen`), which admits every client and therefore sets
`CLUSTER_ALLOW_TEST_ACCEPT_ALL=true`; use it for test clusters only. The Gateway refuses to bind it
to a publicly reachable interface: use loopback or an address inside `internalNetworks`. A
specification may omit `steamListen` when it names `directListen` (a test cluster on a host
without `steamclient.so`, like the bench); it must name at least one of them.
The Gateway runs its main relay as gateway-rs beside it (SE-2684): its arguments get `--relay external
--relay-socket ../gateway-relay.sock`, and the Gateway host's bundle a `relay` entry (`Package/gateway-rs/gateway-rs
--socket ../gateway-relay.sock`) that holds the client ports in its `reservedPorts`. The Host starts and supervises
it like the Gateway. Only gateway-rs runs the [Network Stabilizer](NetworkStabilizer.md). The optional
`gatewayRelay: "internal"`, or `CLUSTER_RELAY=internal` in the preparing Host's environment when the specification
leaves it out, keeps the relay in the Gateway's process instead: no `relay` entry, and the client ports are the
Gateway's. A region layout needs `external`, since the region relays connect to gateway-rs.
Each host supplies `id`, absolute `runRoot`, and `executorTokenEnvironmentVariable`.
Each node supplies `slotKey`, `nodeId`, `host`, `role` (`regular` or `WA`), `catalogSlot`,
`backend`, and `control`. Use routable private addresses for different hosts. A regular node may also set
`"spare": true` to start as a hot spare (below); at least one regular node must not be a spare. `catalogSlot` only
numbers the nodes: it is the node's epoch (`CLUSTER_NODE_EPOCH`) and orders the regular nodes of a host
(`CLUSTER_NODE_LOCAL_INDEX`). The slots must be unique.
The optional `nodeGarbageCollector` picks the .NET garbage collector of every node process (#1246):
`server` (the default) sets `DOTNET_gcServer=1`, `DOTNET_GCDynamicAdaptationMode=1` (DATAS: the heap count
follows the load, not one heap per core) and `DOTNET_GCNoAffinitize=1` (the nodes on a host do not pin their GC
threads to the same cores); `workstation` sets `DOTNET_gcServer=0`, the runtime default. Workstation GC runs a
blocking gen2 collection on one thread, which froze 4-9 GB nodes for 10-51 s under host CPU contention. The
Gateway process is not affected.
The optional `nodeFastTierUp` (default `true`) sets `DOTNET_TC_CallCountingDelayMs=0` for every node process
([SE-3374](https://tasks.cometworks.se/tasks/SE-3374)): the .NET runtime optimizes a method as soon as it has been
called often enough. `false` sets the runtime's own 100 ms (`64`, read as hexadecimal): it then waits until no new
method has run for that long, so a fresh node builds its first large base in unoptimized code.
The optional `logRetention` sets how many dedicated server logs each node keeps, the World Authority included
(SE-1830). Magnetar deletes the node's old `SpaceEngineersDedicated_*.log` files at every start: those older than
`maxAgeDays`, then the oldest until the rest fit in `maxSizeMB`. Both are whole numbers, 0 or more; 0 turns that
limit off, and a missing one keeps Magnetar's default (14 days, 1024 MB). Preparation writes them into every node's
arguments as `-logMaxAgeDays` and `-logMaxSizeMB`. They need Magnetar 2.4.3.11 or newer in the dependency snapshot:
with an older one the nodes get no flags, and a specification that sets `logRetention` is refused.

### Hung nodes

A node that stops making progress is declared Dead: its lease lapsed past the live-process hold
(`CLUSTER_LIVE_PROCESS_GRACE_SECONDS`), or it went 60 s without a simulation frame (15 min while it reports voxel
journal edits still to apply). A node with a running heartbeat thread learns this from the fence and exits by itself. A process frozen as a
whole can't, so if its host last named that incarnation as running, the registry plans a fenced Kill of it: Host stops
exactly that process, with no grace, and reports `Gone`. The event is `node.kill-requested` with `reason=dead`.

The kill counts as a spawn failure (`lastFailure` is `node_dead:<node>`), so the slot respawns after the usual backoff
(5 s, doubling to 600 s) and a slot that hangs on every start shows up in `spawnFailureAlert`. A process that has not
published its ready receipt has no epoch the host can name, so Host's ready timeout covers that one instead.
`prepare` sets that timeout (`readyTimeoutSeconds`) to a 600 s start budget plus the 1200 s voxel catch-up wait it
gives every node (`CLUSTER_VOXEL_CATCHUP_MAX_SECONDS`), 1800 s, Host's maximum: a node reports ready only once it
serves, and it serves only after that wait ([SE-2727](https://tasks.cometworks.se/tasks/SE-2727)).

Regular nodes on one host share the deployment's `voxel-base-cache` directory through
`CLUSTER_VOXEL_BASE_CACHE`. A new node verifies the size and SHA-256 checksum against
the Registry before using a cached file. A missing or corrupt file triggers a fresh
download. It is safe to remove this cache while the deployment is stopped. Keep the
World Authority's own bases and journal intact.

A hung game thread on a node that simulates no unit never gets that far. At 15 s without a frame the registry closes
the node, its heartbeat thread drains to Empty, and with no game thread to act on that the exit watchdog ends the
process about 60 s later (exit 3). Before it does, the watchdog logs each thread's stack, the game thread first, to the
node's log if the game thread made no update for 15 s, so the line `exit watchdog: no game thread update for` is the
start of the evidence. Host's `hang-evidence.txt` only covers the registry's kill. The stacks come from the runtime's
createdump and take under a second; the capture has a limit of 10 s.

### World Authority memory

The World Authority checks its managed heap every 2 s (SE-1382). When the heap first passes `wa.heapDumpMb` (12 GB) it
writes one heap dump, `heap-<pid>-<MB>MB.dmp`, next to the crash dumps or in its data root, and logs
`heap watch: ... heap dump <path> written in <s> s`. The process stands still while the dump is written. Read it with
`dotnet-dump analyze` (`dumpheap -stat`, `gcroot`). Past `wa.heapLimitMb` (16 GB, 24 GB before SE-1615) it writes the dump if it has none yet and exits with code 6 and Host
restarts it, before it can take the host's memory and every node on the host with it. Its heap is 1.2-1.7 GB in a
100-trader soak. After the dump and before the exit it logs `heap watch: facts: ...`: the collector's heap, generation and
large-object sizes, collection counts, the working set and the node link's send queue depths; before the exit also
`live=`, the heap left after a full collection (SE-1561).

The marks apply to the live heap after a full collection ([SE-2392](https://tasks.cometworks.se/tasks/SE-2392)), never to the heap the runtime counts, which still
holds garbage. A full collection the runtime ran in the last 5 minutes (`wa.heapRecentSeconds`), or one the watch
forced, gives that figure.
Only when none is that recent, the recent one is past a mark, or the count is past `wa.heapLimitMb` does the watch
force a blocking, compacting collection, at most once per 30 s ([SE-2726](https://tasks.cometworks.se/tasks/SE-2726)). Before [SE-2726](https://tasks.cometworks.se/tasks/SE-2726) it forced one every 30 s whenever the count was past `wa.heapDumpMb`,
which on the live WA (9.8 GB live, 12-13.5 GB counted) paused it for 0.5-1.3 s every 30 s.

### Hot spares

The approved `nodes` list is the whole inventory, so node ids cannot be allocated at runtime. Hot spares are
therefore regular slots of that list: `prepare` copies `spare` into `managed.json`, and every new generation
starts with exactly those slots designated spares, before any node registers. A spare registers, proves its
configuration, holds nothing and runs dormant (4 Hz) until it is needed.

- **A node dies holding units or bodies:** the registry promotes a live spare, on the dead node's host first, else on
  any host. The dead node's units are reassigned after the promotion, so the spare, which holds none, is a candidate
  for them (SE-2943).
- **A fast restart counts as a death:** Host relaunches a crashed slot at once, and its new process can register
  before the old incarnation's lease ran out. That registration ends the old incarnation at once.
- A spare that dies comes back as a spare. Spares take a node's place in a rotation and a roll (below).
- Replaying a generation (a Gateway restart) keeps the moved designation. A new generation (start after a clean
  Down, recovery, restore) starts from the approved designation again.
- A new generation with fewer slots (a lower spare count): the rows of the dropped slots are gone holders (NodeControl.md
  "Stopped nodes"). A live node of the same host serves their saves (it may read any `.mps` under the host's
  `runtime/nodes`), and the release pass after each retention pass removes a row once nothing in memory names it, so
  `/admin/v1/nodes` stops listing it. Rows of slots still in the inventory stay (#1210).

### Standby World Authority (SE-2155)

The inventory may hold a second World Authority slot, the warm standby of
[WorldAuthoritySwap.md](WorldAuthoritySwap.md). `prepare` then starts both World Authority slots with
`CLUSTER_WA_STANDBY=1`: both park before they register. Each slot keeps its own voxel journal and global saves, so
when no World Authority serves, the slot that registered the newest World Authority generation is promoted and the
other one waits for it (SE-2661). If that slot doesn't ask within 120 s, the other one is promoted and the Registry
emits `wa.standby.newest-missing`. The promoted slot then takes over the newest slot's journal and mod Storage from disk
([WorldAuthoritySwap.md](WorldAuthoritySwap.md) "The other slot's data"). After a crash this brings the World Authority's own slot back. A swap moves the
World Authority to the slot that holds the standby, so neither slot is the World Authority for good. A parked slot
serves no files: a node on its host copies the parked slot's global saves from disk, and a node on another host
copies them from other holders only (SE-2660). The cluster serves once every regular slot and one World
Authority slot serve; the standby never registers until it is promoted. A third World Authority slot is refused.

While parked, the standby's receipt (below) has epoch 0 and `standby: true`, and Host keeps the process past its
ready deadline; once the standby registers, the deadline counts from then. A roll's start assigns the candidate to
every World Authority slot that does not hold the World Authority, so Host restarts the parked standby on the
candidate. After a swap the old World Authority exits with 0 and its slot comes back as the next standby on the
revision it is assigned, the deployment's: the way back. When the cluster stops, the Gateway answers the standby's
next poll with `Stop`, and it exits with 0.

Release capability `managedStandbyWorldAuthority: 1` declares this. Quasar checks it before it adds the slot.

### Rotation (SE-1168)

The Gateway recycles the regular nodes of a managed deployment itself: a node process grows the longer it runs, and no
other component rotates a Quasar cluster (the regression harness's rotator works through node control, which a
managed deployment refuses). Every `rotation.lifetimeSeconds` / n, where n is the number of serving regular nodes,
the oldest serving node is recycled if it has served that long, so in steady state each node serves about one
lifetime. Both knobs are handover-config keys, live-tunable with `PUT /admin/v1/handover-config`:

| Key | Default | Meaning |
|---|---|---|
| `rotation.lifetimeSeconds` | 7200 | how long a node serves; 0 = never recycle |
| `rotation.drainTimeoutSeconds` | 600 | a recycle still draining after this closes the node |

One recycle runs at a time:

1. A live, proven spare of the node's region is activated (on the node's host first), and the node starts retiring.
   Placement grants its units to the spare, and the players aboard flip with them, as for a node-control recycle
   (NodeScaling.md).
2. Once the node simulates no unit it is closed and reports Empty, which turns its slot's incumbent action from
   Draining into Kill. Past the drain timeout it is closed anyway, and its own close drain writes the final save of
   every unit it still simulates.
3. Empty (or Dead) designates the slot a spare. Host kills that incarnation and reports Gone; the slot is still
   wanted, so Host restarts it, and the new incarnation registers as the spare holding nothing.

It waits while the cluster is not Serving, any node is retiring or closed, any slot has an
incumbent action, or no live, proven spare exists, and logs the reason once (`Rotation: ... waiting: ...`). The
counts never change. A Gateway restart keeps a recycle in flight (it is in the registry state), and the first
recycle after a start comes lifetime / n after it. A deployment without a spare is never rotated.

Release capability `managedHotSpares: 1` declares this. An older package ignores `spare`, so its spares would
serve; Quasar checks the capability before it writes a spare into a specification.

### Roll (SE-2095)

A multi-region deployment needs a hot spare on each host with regular slots.
Each drain stays on its host, including during rollback. A lost link blocks
swaps and confirmation. A round stops before its next step if a link drops.
Check regional connectivity and wait for the recovery quiet period before retrying.

`GET /admin/v1/roll` reports `standbyRevision` only while a parked World
Authority polls with its revision. An assigned slot alone does not establish
readiness. During a WA swap the replica scheduler offers global saves before
partition copies, retaining the existing reservation and byte limits.

A roll moves the regular nodes onto a candidate revision one at a time while the cluster keeps serving. Quasar
prepares the candidate as a whole new bundle that differs from the deployment in one component (the cluster's node
plugins, one other plugin, a plugin's configuration, or one world mod), stages it on every Host next to the active
bundle, and then starts the roll here. The Gateway and the World Authority keep running on the deployment's revision;
the world seed, the world's mod list and the Dedicated Server still need the full-stop update. The World Authority
moves by a swap ([WorldAuthoritySwap.md](WorldAuthoritySwap.md)) and the Gateway by a Gateway swap
([GatewaySwap.md](GatewaySwap.md)).

A mod rolls (SE-2154) only when the world keeps its mod list and the new mod build changes nothing but scripts and
client assets, since nodes on both revisions must agree on definitions, models and world data. Host refreshes a slot's
`data/Mods` from the bundle the slot spawns from, so a node on the candidate loads the new build and a node started on
the deployment's revision again (a rollback) loads the old one. Clients and the World Authority see the mod list in
the world's settings, which a roll leaves alone.

A Gateway swap starts the next Gateway from the candidate's bundle, whose `managed.json` names the candidate revision
under the same start generation. The swap records that revision as `GatewayRevision` in the registry first; a Gateway
started with it keeps the deployment's revision for the nodes and their admission. Any other revision under the same
generation is still refused. A Gateway started from the deployment's own bundle clears `GatewayRevision`, and so does a
new generation.

`POST /admin/v1/roll {candidate}` records the candidate in the registry state (`ManagedRoll`), so a Gateway restart
continues the round. From then on admission accepts both revisions: a node whose `CLUSTER_CONFIG_HASH` and canonical
configuration revision name the candidate registers and proves its configuration like one on the deployment's
revision, and a third revision is still closed with `deployment_revision_mismatch`. Each slot of the node plan carries
the revision it is assigned to (`revision` in the executor's `NodePlan`; absent means the deployment's own). Host
starts the slot from the bundle of that revision and fails it with `unstaged_revision` when that bundle is not staged
there.

The round runs in the node-control pass, in place of lifetime rotation, one step at a time:

1. **Spares first.** A hot spare that is not on the candidate is assigned to it and closed. It holds nothing, so it
   reports Empty at once, Host kills it and restarts the slot from the candidate bundle.
2. **Then the oldest serving node.** The oldest serving regular node that is not on the candidate is recycled into a
   live spare that proved the candidate, the same way as a lifetime recycle. Its slot
   is assigned to the candidate, so the freed slot restarts on it and becomes the next spare.
3. A step has **settled** once the slot's new incarnation is Active, holds a live lease and proved the candidate. Then,
   after `roll.settleSeconds`, the health gates are checked. The round ends Rolled when every regular slot is assigned
   to and runs the candidate.

| Gate | Passes when, since the step started |
|---|---|
| `drain` | the recycle drained without hitting the drain timeout (`handovers` before SE-2946) |
| `sim-speed` | every serving regular node that simulates a unit reported a simulation ratio of at least `roll.minSimSpeed` in the unit control loop's newest complete report pass |
| `errors` | no slot failed to start or crashed |

A failed gate, or a step that has not settled after `roll.stepTimeoutSeconds`, stops the round where it is: the state
becomes Aborted with the reason, nothing is rolled back, and the nodes that moved keep running the candidate next to
the others. `POST /admin/v1/roll/abort {reason}` stops it the same way; a recycle already draining finishes first.
`POST /admin/v1/roll` with the same candidate resumes an aborted round. Another candidate is refused while one is
recorded, and a new deployment (`prepare` and start) clears it. `GET /admin/v1/roll` shows the state, the step in
flight, the last gates and the revision each regular slot is assigned to and runs.

**Rollback (SE-2097).** `POST /admin/v1/roll/rollback {reason}` runs the recorded round in reverse: the same steps and
gates, toward the deployment's revision (spares first, then the oldest serving node on the candidate drains into a
spare on the deployment's revision). The parked standby World Authority goes back to the deployment's revision at once.
It is refused while the World Authority runs the candidate: swap it back onto the standby first, which the forward swap
left on the old bundle. Right after that swap back it is refused as well until the old World Authority waits as the
standby again: while that process exits, its Host reports the slot failed, which would fail the first step's `errors`
gate. A step in flight settles first; a step that stopped the round unsettled is dropped. The round
ends RolledBack: no slot names a revision any more and the candidate is admitted no more, so Quasar may drop it from
the Hosts. Calling it again resumes a stopped rollback or answers the state; `roll` refuses a new candidate until it
has ended.

**Confirm (SE-2097).** `POST /admin/v1/roll/confirm` makes a Rolled candidate the deployment's revision. It needs the
World Authority on the candidate (swapped onto the standby). Every slot is then assigned the candidate by name, so a
Host that has not promoted it to its active bundle yet still spawns from it, and the parked standby on the old bundle
restarts on it. The old revision is admitted no more, except in the executor polls of a Host that still runs the old
bundle as its active one, until Quasar promotes the candidate there. The Gateway keeps running from its own bundle,
which a roll never replaces; when it restarts from it, the deployment file there names the old revision and the
confirmed one is kept. The record stays Confirmed (`from` names the old revision) until the next roll replaces it.
A Gateway swapped onto the candidate as well ([GatewaySwap.md](GatewaySwap.md)) runs the deployment's own revision
after the confirm, so `GatewayRevision` is cleared. When the change is the Gateway's alone (SE-2104's `gateway`
component), no round runs: once the Gateway runs the candidate, confirm takes its `GatewayRevision` as the deployment's
revision without one. The nodes keep running the old revision, which stays admitted (`gatewayOnly` in the record)
until the next roll, and each slot spawns from the candidate from then on.
Capability `rollBack=v1` declares both routes.

| Key | Default | Meaning |
|---|---|---|
| `roll.settleSeconds` | 30 | wait after a step settled before the gates are checked |
| `roll.stepTimeoutSeconds` | 900 | a step not settled after this stops the round |
| `roll.minSimSpeed` | 0.8 | lowest simulation ratio a serving node may report |

They are handover-config keys like the rotation ones. `roll.maxHandoverAborts` went with the partition handover
(SE-2946); a node accepts and ignores it. A roll needs a Serving cluster with a hot spare, and the World
Authority is not rolled (SE-2096).

Node control (T-0320, NodeControl.md) is **read-only** on a managed deployment. `GET /admin/v1/node-control` and
its history work (records built from the slots; a host's serving target is its regular slots that are not
designated spares now, its spares target the ones that are); `PUT .../hosts/{host}`, `remove`, `recycle` and
`hosts-file` answer 409 `managed_inventory_fixed`. The admin node list (`/admin/v1/nodes`) carries `spare` per node.
`pluginConfigurations` maps plugin IDs to `configType` and a complete SDK `configuration`
envelope. Plugins with several configuration types use `configurations: [{configType,
configuration}, ...]`, producing canonical schema 2; single-type flat entries retain
schema 1. Mixed forms and duplicate configuration types are rejected.
Managed nodes translate Performance's `Auto` setting to `Manual` with four Havok workers.
The game thread also processes physics jobs. Set an explicit `Manual` count or select `Game`
to override this default. Secrets are resolved only at launch and never embedded in generated files.

The generated `managed.json` binds the fleet and revision. Gateway reads it through
`CLUSTER_MANAGED_DEPLOYMENT`; Host supplies `CLUSTER_START_GENERATION`. First start seeds
NodePlan atomically. Replaying a generation preserves goals, backoff, pending kills and
shutdown progress. Another ordinary generation requires an empty Registry or proven clean Down.
For an unchanged managed revision/inventory, explicit `CLUSTER_START_RECOVERY=true`
with a new generation also permits recovery after dirty Down or a full fleet power loss.
The operator/Host must first prove every node stopped, fence and stop the Gateway,
then recheck every Host for in-flight launches. Recovery preserves saves and plugin
records/store identity, fences old node/ownership incarnations and clears obsolete admin
operations/executor observations. It never fabricates a clean
shutdown or wipes the Registry. Replaying that generation preserves a subsequent drain.
`CLUSTER_START_RECOVERY=update` is the same recovery start, but the new generation may also bring a
new revision and a changed slot inventory (#1296): a cluster whose every stop ends dirty, for example
a node that crashes in its drain, can then still take the build that fixes the crash. It needs a
previous managed deployment and the same stopped-fleet proof; plain `true` still refuses a changed
inventory, and an older Gateway refuses the value as an invalid flag. Release capability
`managedRecoveryUpdate: 1` declares it.
An ordinary Gateway process restart reuses its generation and never implies recovery.
Initial Serving waits for current-incarnation readiness from the required fleet.

`POST /executor/v1/heartbeat` accepts `ExecutorPollRequest` and returns an admin envelope
containing `ExecutorPollResult`. Authenticate with an Executor-scoped token whose name
is exactly the Host ID. Query/manage tokens do not grant executor authority. Tokens
configured on loopback are enforced too. Leases last 60 seconds, are boot-local and
fence competing sessions; sequence and request fingerprint protect lost-response replay.
Acquisition carries no observations. Reports are restricted to that host's plan;
positive incarnations must match Registry, and Gone must acknowledge the exact Kill.
A report without an epoch cannot change what a slot observes of a live incarnation; one
that repeats the slot's Spawning observation is accepted, since a node can register
between the Host reading its receipt and sending the report.
Registry flushes before acknowledging durable slot, kill or backoff changes. Unchanged
heartbeats only refresh volatile executor state and do not flush unrelated coalesced
world mutations. Managed mode refuses both legacy mutation routes
`POST /registry/executors/heartbeat` and `POST /registry/node-plan` with 409, even with
an admin token; only the fenced executor path may report observations.
Persistence failure closes admission, pauses relay and refuses control operations with
503 until restart/recovery. The Gateway remains alive: process liveness is not health.
A supervisor must detect the failed control health, correct the storage fault and restart
the Gateway with its recorded generation; explicit stopped-fleet recovery is required
if a fresh generation is needed after an unclean shutdown.

The runtime atomically publishes `CLUSTER_PROCESS_IDENTITY_PATH` after registration and
readiness. Its receipt binds cluster, slot, launch attempt, PID, node, Registry epoch,
deployment revision, readiness and failure. Right before a plugin-decided exit (finished
drain, empty World Authority, fence) the runtime writes the receipt once more with the exit
code, so the Host can report a clean exit (code 0) as `Gone` instead of `Failed`. A parked standby World
Authority publishes a receipt before it registers, with epoch 0 and `standby: true` (SE-2155). `CLUSTER_NODE_EPOCH` remains a catalog slot,
never a Registry incarnation. Canonical SDK configuration is checked before readiness
and periodically on the game thread. Drift removes eligibility and asks Registry to
drain; Host executes the resulting fenced stop rather than inventing a restart policy.

Preparation and activation are separate. Mutable worlds/data are initialized once from
verified seeds, kept outside immutable artifacts/configs, and retained across retries
and binary changes. Per-host world copies use the existing runtime save transfer; a
shared filesystem is not required. Automatic cross-host distribution and complete
operator workflows are still integration work. These contracts are not evidence of
live multi-host acceptance.

Fixture checks: `python3 -m unittest discover -s Cli -p 'test_*.py'`, Gateway
`--self-test executor-contract`, and `--self-test managed-deployment`. No game processes
are needed for these checks.

### Runtime readiness, private data and restore

Managed runtime heartbeats carry `DeploymentRevision`, `ConfigurationVerified` and
`ConfigurationFailure`. Executor observations do not grant admission. Readiness proofs
are volatile: a Gateway restart waits for surviving runtimes to prove their configuration
again, without needing Host or Agent connectivity and without resetting drains or goals.
Missing initial proof prevents serving; drift closes and drains the exact incarnation.
The unit control loop does not wait for final Serving, avoiding a bootstrap cycle.

The generated execution bundle declares the complete `requiredHosts` inventory and each
node's `configurationSeed`. Host copies pinned Magnetar configuration into the stopped
slot's writable `config` directory, preserving plugin-owned additional files. It replaces
or removes files previously supplied by the package. Plugin private data consequently
remains in the runtime tree across deployments and binary rollback.

An explicit Host restore writes `gateway/registry/managed-restore.json`, containing a new
`restoreId` and the prepared deployment `revision`. This is an offline restore authorization,
not a normal startup flag. Host must verify all restored file hashes and require fresh
runtime credentials before publishing it. The Registry consumes each restore ID once,
fences restored node/ownership incarnations, clears pre-restore operation/executor state,
and boots recovery against retained saves. Replaying the same marker cannot undo a later
shutdown. A different revision without clean Down still requires explicit restore authority.

## Shared data, backup and update compatibility

Release capability `pluginServices: 1` declares the provider documented in
[PluginServices.md](PluginServices.md). Release packaging records the PluginSdk the
plugins were compiled against: `pluginSdkContract`, its contract version, when it declares
one, and `pluginSdkSha256`, the hash of the file. Dependency preparation accepts a
Magnetar whose PluginSdk contract has the same major and an equal or higher minor. When
either side declares no contract, the frozen PluginSdk must match those bytes.

Packaging also records `spaceEngineersVersion`, the game version (x.yyy.zzz, from
`SpaceEngineersGame.SE_VERSION`) of the DedicatedServer64 the plugins were compiled
against. The plugins patch game code, so the release runs only on that game version.
Quasar refuses guided setup on a Dedicated Server of another version.

Release capability `steamLoginToken: 1` (SE-2104) declares the optional specification key
`steamLoginTokenEnvironmentVariable`: the name of the Host environment variable that holds the cluster's Steam game
server login token, a reference like the other credentials (needs `steamListen`). Only the process that runs the main
Steam GameServer gets it, as `CLUSTER_STEAM_LOGIN_TOKEN` in its `secretEnvironment`: the Gateway host's `relay`
(gateway-rs) with the external relay, the `gateway` with `gatewayRelay: internal`. A region relay and the nodes never
get it ([EnvVars.md](EnvVars.md#steam-login-token)). Quasar.Host removes `QSR_MANAGED_*` variables from every child
process, so a token kept under such a name reaches no other process. The Gateway reports the logon in
`GET /admin/v1/status` (`steamLogon`, [AdminAPI.md](AdminAPI.md#steam-logon)).

Release capability `storageService: 1` declares the shared storage service
([SharedStorage.md](SharedStorage.md), SE-2282). A specification with `storageListen`
(`<address>:<port>` of the Gateway host inside `internalNetworks`) gets it: the Gateway host's
bundle has a `storage` entry (executable, arguments, `secretEnvironment` with
`CLUSTER_STORAGE_TOKEN`, `reservedPorts`) that the Host starts and restarts like the `relay`
entry, serving `sharedStorageRoot` or `<runRoot>/plugin-shared`. Its arguments name the Gateway's
control address (`--registry http://<gatewayControl>`), which it asks before a node's write
(SE-2446). Every node gets `CLUSTER_STORAGE`, and only the Gateway host's nodes get
`CLUSTER_SHARED_ROOT`. Without `storageListen` nothing changes.

Bundles declare `storageFormats` for world, Registry and plugin records. Host activation
and restore require equal nonempty format maps. Format changes require an explicit
migration before activation; rollback never silently rolls data back.

Every managed Gateway gets the fixed `runtime/gateway/exports` directory as its export root,
which registry backups (`POST /admin/v1/registry-backups`) need on any number of Hosts.
Gateway world exports also use the shipped MagnetarWorld tool. A single-Host generator derives node data roots.
Multi-Host deployments must supply `exportDataRoots` that are actually readable by the
Gateway Host (for example shared storage). Native stopped snapshots instead capture
all Hosts independently and do not need shared filesystems.

Quasar's durable update checkpoints are Stopping, Activating, Starting and Complete.
Online preview validates a candidate without stopping processes. Activation still
requires clean shutdown and stopped Hosts. Completion requires exact deployment
revision, runtime readiness and matching Host attachment hashes. Interrupted phases
replay; previous installations remain available for compatible binary/config rollback.

### Admission and existing sessions

Loss of managed readiness closes admission to new clients. Existing sessions continue
relaying while their current World Authority generation and attachment binding remain
valid. An authority generation change still fences those bindings until re-admission;
an explicit Gateway pause or persistence failure still pauses relay for all sessions.

### Host launch contract

The preparation bundle is an execution template, not a directly launchable process
specification. For each attempt, Host injects `CLUSTER_DEPLOYMENT_REVISION` from the
verified prepared revision, `CLUSTER_NODE_ID`, `CLUSTER_NODE_ROLE`,
`CLUSTER_GATEWAY_REGISTRY`, `CLUSTER_SLOT_ID` and `CLUSTER_LAUNCH_ATTEMPT` from the
selected slot and attempt. Quasar implements this in `Quasar.Host/NodeActualizer.cs`.
These values must not be supplied independently by plugin configuration or copied from
another attempt. Missing/wrong revisions fail managed readiness.

Preparation sets `CLUSTER_NODE_LOCAL_INDEX` in each regular slot's launch environment.
Each host numbers its own regular slots from zero in ascending catalog slot order,
including spares and excluding World Authorities. The index stays fixed across
restarts of that slot within the deployment. Performance uses it for CPU placement.
A new deployment can renumber slots when the host layout changes.

A restarted Host with a new executor session may wait up to the previous 60-second
lease expiry. This fences the prior executor during a network split; restart does not
implicitly revoke its authority.

### Configuration failure and existing Registry migration

Equivalent numeric config values (for example `1` and `1.0`) compare equally. SDK-loaded
private/static configuration instances and multiple configuration types participate in
readiness. Actual divergent values still close the incarnation. Its slot remains
`Draining`, with the failure reason retained, instead of spawning identical replacements
indefinitely. Correct canonical configuration and deploy it through the stopped-fleet
workflow before explicitly resuming affected slots.

A nonempty unmanaged Registry cannot be adopted in place. For migration, cleanly stop
and back up the old fleet, export/reassemble a standalone world from verified copies
with the shipped world tools, then convert/import that world into a new managed
deployment with an empty Registry and fresh credentials. Retain the old Registry and
plugin stores for rollback and explicit plugin-specific migration; world conversion
does not translate their private/shared data. Quasar's direct reverse-conversion wizard
requires a managed source; use the release tools for an unmanaged source.

Restore requires freshly prepared credential environment references, whose names are
part of the hashed specification. Create new environment-variable names and fresh
secret values, prepare that specification on every Host, then restore. Preserve old
references through validation so Host can compare old and new values. This naturally
produces a new revision; arbitrary world/config changes are unnecessary. Retry using
the same restore operation and prepared revision.
