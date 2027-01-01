# State durability: flush on an interval, recover by sequence and hash

**Decision (Viktor, 2026-08-19). Applies to every service in the cluster that
writes state to disk: the Gateway registry, the unit saves, the node-side voxel,
world-authority and payment journals, and anything added later.**

## The governing metric: maximum rollback time ~1 minute

Viktor, 2026-08-19: **maximum rollback time is the metric that defines everything
else.** Every other number here is derived from it, not chosen independently.

"Rollback" is how far back in world time a crash can throw the cluster. The target
is about a minute, which means: on an unclean stop, a unit may be shifted in
time and lose up to a minute of progress, and that is acceptable. Different
units may land on different points inside that window - they are not
required to be mutually consistent to the frame, only individually consistent and
individually within the bound.

Two consequences worth stating because they are easy to get backwards:

* **A flush interval longer than the target is a bug, not a tuning choice.** If a
  service flushes every five minutes it has a five-minute rollback, whatever the
  target says.
* **A clean stop must lose NOTHING.** The bound applies to crashes. A normal
  cluster save-and-stop that rolled anything back would be a defect.

### What a clean stop must therefore do

The naive reading - disconnect the players, wait a minute for the timers to come
round, then kill - satisfies the letter of it and is the wrong implementation.
Better, and what `cluster stop` already does: **request the saves, then stop what
has been saved.**

1. Disconnect players, so nothing new is being produced.
2. Ask every node to write the final save of every unit it simulates, and the World
   Authority its **Final** global save, now rather than waiting for the periodic timer.
3. Wait for those saves to be committed and acknowledged - the completion signal,
   not a clock.
4. Then let the processes exit.

Waiting on the acknowledgement rather than on a timer is what makes the stop
lossless instead of merely probably-lossless, and it is faster in the normal case
because it does not sit through a timer that has nothing left to write.

When w18 was stopped on 2026-08-19 this path timed out and the CLI escalated to
terminate. That was not a flaw in the procedure: the gateway was saturated at
99 MB/s of fsynced writes with its global lock held, so the admin API could not
answer in time. The procedure is right; it was the thing this document exists to
fix that broke it.

## The rule

1. **State is flushed to disk at most once a minute**, not on every mutation.
   Services may stagger their flush phase so they do not all fsync at the same
   instant.
2. **Losing up to a minute of state on an unclean stop is acceptable.** Design
   for it; do not spend I/O to avoid it.
3. **Recovery must be decidable from sequence numbers and content hashes, never
   from timestamps.** Wall-clock has finite precision, is not monotonic across
   a restart, and two records written inside the same tick are
   indistinguishable by it. A monotonically increasing sequence number plus a
   checksum over the payload says exactly what a file contains and how it
   orders against its peers; a timestamp only suggests it.
4. **An interval flush is not a weaker guarantee, it is a different one.** What
   is promised is: whatever is on disk is internally consistent, self-verifying,
   and identifiable by sequence. What is *not* promised is that it is the newest
   state the process had in memory.

## Why

Three costs, all of which were being paid continuously and none of which bought
anything:

- **SSD wear.** The Gateway registry was measured at **99 MB/s of fsynced
  writes** on 2026-08-19 (w18, 3h20m in) - about **8.5 TB/day**. A 600 TBW
  drive is consumed in roughly ten weeks of that. The machine is a test rig
  today; the same code on a production host would destroy its storage.
- **I/O bandwidth**, which the nodes need for their own saves and the world.
- **CPU and latency.** The registry serialises its *entire* state per mutation
  and does it **inside the global registry lock**, so the fsync is not merely
  expensive, it blocks every request that takes the lock behind it. Measured: a
  trivial lock-taking read at 61 ms median / 226 ms p90 against 0.2 ms for an
  unlocked route on the same listener. See
  `../../../cluster-regression/findings/the-registry-rewrites-itself-six-times-a-second.md`.

The cost also *grows*: per-mutation cost is proportional to state size, and
state size grows over a run, so the write rate climbed 64 -> 99 MB/s as the
registry went 10.3 -> 14.2 MB. Flushing on an interval removes the growth term
from the write path entirely - the cost of a flush still scales with state, but
the *number* of flushes stops scaling with activity.

## Player moderation

Player promotion state, including revisions and explicit None demotions, is part
of the WA global-save bundle and command journal. A clean stop saves it with the
ledger; replacement WAs replay changes after that save under the journal's existing
policy. Admission kick deadlines remain Gateway memory only and reset on Gateway
restart. See [player moderation](AdminAPI.md#player-moderation).

## SIGTERM commits and exits

A SIGTERM stops the Gateway process, not the cluster. The Registry commits what it holds and the process exits
with 143, without disconnecting or draining anything, so the nodes stay up for the respawn. The restarted
Registry recovers as after a crash, but no row it acknowledged is gone. The commit keeps the registry lock until
the exit, so nothing is acknowledged after it, and waits at most 5 s for that lock and the disk: past that the
process exits without the commit and the stop costs what a SIGKILL does (SE-842).

## A stop after a start where no World Authority ran

A global save normally counts for a clean stop only if it is a Final written after the stop began. A Gateway whose
World Authority never registered has no such save: an update whose nodes all died at startup, then abandoned. That
stop keeps the Final of the clean stop the Gateway started from, because nothing global can have changed since (SE-892).

All of this has to hold, otherwise `global` stays in the dirty list:

- This process consumed that clean marker in a warm start. A Recovery start doesn't qualify, and neither does a
  respawned Gateway on the same start generation, because its flush interval can have lost the row of an authority that
  ran. A plain Gateway restarted before any node registered repeats the warm start (SE-2354) but doesn't qualify either.
- The World Authority generation still is that save's. An authority gets a new generation when it registers and another
  when it dies, so one that ran without saving is caught here.
- That save still has a location, isn't pending delete, and is the newest global save in the catalogue.

Units and voxels are judged as before. Regular nodes running without an authority can't lose global state, since it
lives only on the authority.

## A writer can be ahead of the catalogue

The World Authority keeps its global save sequence in memory, so after an unclean Gateway stop the
restarted Registry can have rows only up to sequence 1 of a generation while the writer is at 5. The Registry
takes that writer's next save anyway: the authority's node, epoch and generation have already fenced stale
writers, and the skipped slots are rows it lost, with their files orphaned on disk. Only a sequence at or
behind the newest catalogued one is refused. The exact-next-slot check this replaces refused every later save
of that writer, Final included, so such a stop never finished (SE-819).

A refusal still in place is not silent. The World Authority retries the save it holds once a second and captures
no other, so its log carries the Registry's answer on each attempt (`Global save registration was fenced: ...`). The
Registry reports the age of the newest global save as `lifecycle.GlobalSaveAgeSeconds` in `/registry/status`, also
printed by `cluster-status`, and after 5 minutes without a new one on a Serving cluster adds the degraded reason
`globalSaveStale`, severe in the admin status (`health` is `Unhealthy`), until the next save registers (SE-843).

## What this does not relax

The diagnostic `events.jsonl` audit tail is separate from world state and commit
acknowledgements. It uses a bounded background queue and buffered batch flushes without
fsync; producers never wait for that I/O. Overload or an unclean stop can lose audit
records. Healthy graceful shutdown drains admitted events for up to five seconds and
persists a sequence high-water marker when the queue dropped final records. This
observability policy does not change any world-state or plugin-CAS durability guarantee.

- **Write ordering stays.** A snapshot is still written to a temporary file,
  fsynced, and atomically renamed *before* any log it supersedes is truncated.
  A crash must never leave a truncated log with no snapshot to pair it with.
- **Self-verification stays.** Every record keeps its magic, length and CRC.
  A torn tail is detected and discarded, not replayed.
- **Explicit flush points stay, and are immediate:** clean shutdown, an
  operator checkpoint request, and any transition a service defines as a
  commit point. The interval is a ceiling on *background* flushing, not a gag
  on deliberate ones.
- **Nothing here licenses losing data a caller was told was durable.** If an
  API answers "committed", either it flushed or it must not claim it.

## Implementation status (2026-08-19)

| service | interval | compression | staggering | sequence + hash |
| --- | --- | --- | --- | --- |
| Gateway registry | 60 s coalesced flush (`CLUSTER_PERSIST_INTERVAL_SECONDS`), immediate at boot/checkpoint/dispose and at commit points | none yet (row JSON; see "Registry store" below) | single writer | `StateSequence` on the state; SQLite WAL frames carry their own checksums (CGR1/CGR2/CGR3 files are read once, to migrate) |
| Unit saves | `unit.saveSeconds` (120 s), group commit in the Registry (see "Unit saves" below) | gzip'd builders in a `registry.db` row | per unit | unit epoch + stamp; the host copies carry a SHA-256 |
| World Authority | 60 s captures | `PartitionSaveFile` format | single writer | gen/seq + xxh3 in `manifest.jsonl` |

Cross-service phase synchronisation was considered and deliberately NOT added: each
writer now emits ~1 MB once a minute, so even a direct collision is trivial, and the
node loop already spreads its own saves. Machinery without a measured problem.

Guarding the rule: `cluster-regression/bin/disk-write-guard` (monitor section 7d)
watches per-process `write_bytes` and stops the cluster on a sustained runaway - the
only monitor check permitted to end a run.

## Implementing it

A service adopting this rule needs four things:

- a `StateSequence` on the persisted state, incremented on every mutation and
  written with it, so a recovered file identifies itself;
- a dirty flag and a due-time, set by mutations, cleared by the flusher;
- a flusher that runs on the service's existing periodic loop - a dedicated
  thread is not required and adds a lock to reason about;
- an immediate-flush path for the explicit commit points above.

Recovery then reads the newest self-consistent snapshot, checks its CRC, and
takes its `StateSequence` as the authoritative "this is what survived". Peers
reconcile against that number, not against file mtimes.

## World Authority commands: answered only once a replacement would know them

The minute of rollback is uniform within one role. A World Authority command is not: the asking node acts on the
answer at once (closes a stored ship's grids, hands out a purchase, pays a reward), and a replacement WA restores
the newest recoverable global save. An answer sent before a replacement could know the command leaves the two
disagreeing for good. So the WA answers a command only when it is recoverable without itself:

* **Durable** (ship storage, contracts, admin safe zones; #1270): the answer waits for a global save that holds the
  command and that a regular node has replicated, 0.6-8 s. These commands are rare and none blocks a game thread.
* **Plugin commands** (`ExecuteGlobalAsync`): not held. They are answered at once and may not outlive a WA crash. A
  plugin that must know runs the reserved command `cluster.global-save` afterwards: see [PluginServices.md](PluginServices.md).
* **Journaled** (banking, factions, identities, player bindings, time of day; #1318): frequent, and banking and
  identity commands block the asking node's game thread, so the WA appends the command to the registry's
  `/registry/global-journal` and answers once the append is acknowledged, one round trip. A replacement replays the
  entries after its restored save's ledger order before it serves anything. The journal lives in the Gateway's
  memory: it outlives a WA, not the Gateway. An append the registry does not acknowledge within 1.5 s is answered
  anyway (counted as `failedOpen` in the WA's `/cluster/global-state` journal status), because the node gives up after
  5 s and an effect the node never heard of is the worse outcome; a fenced WA's append is refused and never answered.
  `CLUSTER_GLOBAL_JOURNAL=0` on the WA turns it off. A faction founded after the last save is not replayed (#1335):
  vanilla allocates the faction id at random.

### Admin safe-zone retries

The command ledger holds up to 4,096 results keyed by subsystem and operation ID.
A retry with the same payload reuses its order. A different payload under that ID
is refused. Edits to the same zone have separate IDs, so forgetting the first ID
could let a late retry of a Set recreate a zone after its Remove.

The global save has a 16 MiB ledger limit. Older builds kept a copy of the
entire zone set in every successful reply and could exceed that limit with
just a few dozen edits. The WA now keeps the success, order and fingerprint
for each edit. It also compacts those replies when loading an older save.
The zone set has its own global save section. The first reply carries the set
from the edit, and a retry gets the current versioned set without reapplying
the edit. Both wait for the same durability check. Failed commands and other
subsystems keep their original results.

## NPC factions a regular node loads: the World Authority's (#1365)

Vanilla founds every `IsDefault` faction of the definitions (mods such as MES and its packs) that the world lacks, at
each load, with a random faction id and a new founder identity. Regular nodes always load the split world, so each
would found its own set, which the WA's faction and identity snapshots replace later, after mods such as MES have
cached the founders. Instead a regular node, before vanilla founds anything, reads the WA's newest catalogued global
save (`/registry/global-saves/recovery`, then a verified local copy or a holder's `/cluster/global-save-file`) and
takes its factions and NPC identities. On a fresh cluster the load waits up to 180 s for the WA's first global save
(log `factions waiting_for_authority_save=true`); a default faction still missing then is founded locally and
reported (`WARNING: factions created_locally=true`). A node also warns when a faction snapshot replaces one of its
factions under another id (`factions snapshot replaced_local=true`), and once a minute about grids whose big owner is
an identity it does not know (`WARNING: grids_unknown_owner`).

## Executor acknowledgements and persistence faults

Fenced executor reports flush immediately only when they changed durable slot, Kill
acknowledgement or backoff state. Lease renewal and unchanged observations do not flush
other pending world mutations. The normal persistence interval still batches those.

After a persistence failure, the Gateway deliberately stays alive but fails closed:
control requests return 503 and client relay pauses.
Supervision must check control health, not only PID liveness. Correct the storage fault
before restarting with the recorded generation. A new generation after dirty shutdown
requires the explicit stopped-fleet procedure in [ManagedDeployment.md](ManagedDeployment.md).

## Registry store: SQLite, row-level changes (T-0227, format v3)

Measured on w32 (2026-09-23): the registry state had grown to 374 MB of JSON (37 MB compressed).
A full-state flush - serialise, deflate, fsync - took 2.8-3.8 s INSIDE the global registry lock,
once every ~64 s and again at every commit point. Every node's synchronous gateway
call waited behind it: 52 of 52 node game-thread hitches >= 2 s fell within 5 s of a gateway
write, against 6 of 52 for the same stalls shifted by 30 s.

The registry now persists to `registry.db`, a SQLite database in WAL mode with `synchronous=FULL`:

- **In memory little changed.** `RegistryState` keeps its dictionaries and lists, tuned for lookup
  and change. The big collections (GlobalSaves, Units, UnitSaves, UnitLedgers, CharacterSaves,
  NodeHistory, and the old partition tables the unit converter reads) are `Tracked*` subclasses.
  They record every key added, replaced or removed. A row changed in place (for example a unit
  row's owner, or `save.Locations.Add` on a global save) is reported by the registry calling
  `Touch`.
- **The long texts of saves nobody simulates stay on disk** (SE-3427, `UnitSaveTexts.cs`). Once the body and
  the profiles of an offline unit's save, or of an ended unit's kept save, are committed, they leave memory.
  The rest of the row stays. They are read back from the same row, on a read-only connection and outside
  the registry lock, when a node loads the unit, a host copies the save or a world export runs. An export reads all
  of them from one snapshot. A start leaves every save's texts on disk. A loaded unit's save is in
  memory again from its next save on. The stored rows are the same as before, so an older build opens
  the same database.
- **On disk, a flush is one transaction of the rows that changed.** That is typically a few hundred
  rows. Each small property of the state (everything else) is one row in the `state` table,
  written only when its serialised bytes differ from the last write. Measured on a copy of the
  w32 registry (830k rows): **1.8 ms without the audit, about 12 ms with it**, against 2.8-3.8 s
  before. Statements are prepared once per table and reused with parameters.
- **SQLite's write-ahead log is the append-only log.** A commit appends frames and fsyncs them.
  Checkpoints fold the log into the file. The registry checkpoints (and truncates the log) at every
  start - the replayed state becomes the file - and at operator checkpoints. While the cluster is
  Down it checkpoints after every write (SE-1967). A Down Gateway stays up until its host kills
  it, and it still writes, so this keeps `registry.db` complete without its WAL whenever the kill
  comes, which is what a stopped backup and `ring_reset.py` read. A torn final commit is
  dropped whole by SQLite. A corrupt database refuses to open (`InvalidDataException`), never
  starts empty.
- **Commit points are unchanged.** A plugin CAS, a clean shutdown and an operator checkpoint are
  durable before they answer. A plugin write now also carries any
  coalesced mutation pending at that moment, which is strictly more durable than the old CGR3
  delta.
- **Node registrations are commit points too.** A node registration is durable before its epoch is
  answered, so an epoch is never handed out twice.
- **So is every unit ownership change a node acts on** (SE-2352, `UnitOwnership.cs`): a unit
  created, granted, flipped, unloaded or loaded, and the reassignments of the lease pass. Lost in a
  kill, such a change would let a second node simulate a unit the first still simulates. A flush
  writes everything pending, so a lease expiry before the change goes down with it; lease expiry
  itself is no commit point.
- **Completeness of change tracking.**
  - The self-test reloads the store after EVERY write in every section and compares it,
    property by property, with the live state. It was shown to fail by removing one `Touch`.
  - In production, every write also audits a rotating slice of every table: stored bytes against
    the live serialisation (`CLUSTER_STORE_AUDIT_BUDGET`, default 50 rows per table).
    A table's slice ends early after 512 KB (SE-3423): 50 unit saves are several MB, and reading and
    serializing them after every commit filled the heap with garbage.
  - A row changed without being recorded is logged (`WARNING: registry store audit: ...`) and
    repaired by the next write.
  - Texts that are only on disk (SE-3427) can't be compared or repaired: the audit covers the rest of
    their row. A row it can't read back is logged and the registry goes on. The same holds for a write: such a row keeps
    what the store has, and every other row is committed. A load of that unit and a restore of it are refused.
  - A row with broken JSON stops the next start: `registry.db: row UnitSaves[<unit>] is damaged`. With the cluster
    stopped, copy the registry directory aside, then `sqlite3 registry.db "DELETE FROM UnitSaves WHERE k = '<unit>'"` (or
    `UnitSavesKept`, whose unit has ended and is then gone for good). Before the start, `--import-unit-copies` with the
    hosts' copy folders (below) gives the unit its newest copied save. Without that the Registry starts too, and the unit
    is offline with no save to load.
  - `/registry/status` reports `storeAudited` and `storeAuditRepairs`.
- **Migration** happens once, at the first start of this build over a legacy registry: the old
  snapshot and WAL are replayed as before, written to `registry.db` in one transaction, and the file
  is compacted. The old files are renamed `*.migrated-<utc>`, kept and never read again. The w32
  copy took 13.6 s (legacy load plus 5.3 s of migration), gave a 420 MB database, and every
  persisted property compared equal after a reload. Later starts load in about 4 s.
- **Downgrade.** An older gateway binary finds no `registry.json` and would start an EMPTY
  registry. The release therefore declares `registry=cluster-registry-v3`. Rolling back means
  restoring the stopped pre-upgrade backup (or renaming the `*.migrated-*` files back and accepting
  the loss of everything since the migration), never pointing an old binary at a migrated run root.
- The database schema is documented in the clustering plan (`Plan/RegistryStore.md`).

### Archived partition saves

The unit converter (`--convert-units apply`, "Converting a world" in `Docs/GhostGrids.md`) moves every partition save
row into the `ArchivedSaves` table of `registry.db` and stamps it in `ArchiveRetention`; the save files stay where they
were. Nothing reads these tables after the conversion, and nothing deletes the archived files (SE-2946).

### Global save retention (SE-1346, 2026-11-11)

The World Authority writes a Periodic global save every minute, and until SE-1346 nothing deleted
one: GLOBAL grew by about 1,440 files a day on the World Authority and on every replica holder
(1,744 files, 613 MB on the octahedron-test World Authority node after a few days). The retention
pass (once a minute, `GlobalRetention.cs`) now releases global saves too:

- **Kept:** the newest `CLUSTER_RETENTION_GLOBAL_KEEP` (default 10; `0` turns retention off), every
  snapshot's `GlobalRef`, the last clean shutdown's, the one a warm start came from, the current
  shutdown Final, and every global save an outstanding registry backup catalogues (its retention hold,
  #1275).
- **The floor:** nothing at or above the newest global save that has its full copy target of usable
  holders is deleted (two nodes, one while only one node can hold anything; the hosts' copy target
  with the host store). Without such a save the pass releases no global save at all.
- **How:** the rest is marked `PendingDelete` and handed out by `GET /registry/deletions`, with
  `Global: true` and partition 0 in its `SaveId`. The node deletes the file and acks with partition 0
  (`POST /registry/deletions/ack`), which the registry routes to the global row; the last ack removes
  the row. The World Authority runs no persistence loop, so it applies the deletes
  for its own copies after each of its global saves. A global row whose last copy was on a gone holder
  is removed by the release pass.

`manifest.jsonl` in a node's data dir (a line per save file written or deleted) had no bound and
nothing reads it. Past 4 MB it now moves to `manifest.jsonl.1`, replacing the previous one.

## Unit saves (SE-2942)

A unit's state ([SE-2837](https://tasks.cometworks.se/tasks/SE-2837)) is its auto-save: gzip'd
builders of its grids, posted by the owner to `/registry/units/save` and kept as a row of
`registry.db`. Those rows are the primary copy; units have no save files with a catalogue, holders
and retention. They live on the main host, so a region's link loss takes nothing of them away, and
every registry backup and snapshot holds every unit. At live size this is small: the converted
Octahedron world had 4,763 units with 158 MB of gzip'd bodies (211 MB as stored, the largest 1.06
MB) beside a `registry.db` of about 1.5 GB.

What makes the rows durable:

- **Group commit.** A periodic save (`durable=0`) is answered only once the row is on disk. The
  saves that arrive within `CLUSTER_UNIT_SAVE_COMMIT_MS` (500 ms by default) share one commit, so
  a node's 4 saves a second cost about two commits. A save the owner was told is kept survives a
  Registry crash.
- **A copy on every host.** Every host that runs regular nodes keeps a copy of every unit's current
  save, so a unit loads quickly on any host and the saves outlive the Registry host. A node asks
  `GET /registry/unit-copies/next` for the save its host lacks, reads it (`GET
  /registry/unit-copies/save`), checks its SHA-256, writes it to `unit-copies/U-<unit>-<stamp>.json`
  and reports it (`POST /registry/unit-copies/holders`). With the host save store the folder is
  `<runRoot>/unit-copies/<host>`, shared by the host's nodes; without it, the node's
  `<dataRoot>/cluster/unit-copies`. Each folder keeps the newest 10 copies per unit, so the cluster
  holds up to 10 saves of a unit beside the Registry's newest one. These are not backups: Grid
  Backups and the cluster backups stay what they are. A node that resumes a unit first asks
  `GET /registry/unit-copies/stamp` and loads from its own copy when that is the current save.
  The copies use spare capacity only. Each host has its own budget,
  `CLUSTER_UNIT_COPY_BYTES_PER_SECOND` (1 MiB/s by default, which copies the whole converted world
  in under four minutes), a node in a unit flip is handed none, and a node whose simulation ratio
  is under 0.9 asks for none. A copy counts while its node's row is there and not Dead. Readiness
  reports a unit without a save as a missing artifact and a save that some host lacks as the risk
  `unitCopiesBehind`.
- **The unit index on every host.** Beside the copies each host keeps what the Registry holds of the
  units and the characters outside the save bodies: every unit row (owner, epochs, offline, where an
  offline unit is), its ledger, far riders and respawn points, the ended units, every character row
  and the save of each body alone, the entity id range counter, and the World Authority's accounting
  clock with its sun history (an offline unit's credit runs on it). A node of the host fetches it
  (`GET /registry/unit-copies/index`) into `I-<revision>.json`, at most once every
  `CLUSTER_UNIT_INDEX_SECONDS` (60) and only after the state changed, within the same byte budget.
  It goes over the link gzipped (SE-3081), about a quarter of its size, and the budget counts those
  bytes. The file is plain JSON.
  The folder keeps the newest 10. With the copies, it lets the Registry be rebuilt without a backup
  (see "Losing the Registry" below).
- **Final saves at a clean stop.** A Closed node writes a durable save of every unit it simulates,
  with the loose entities the unit adopted, and closes their grids and those entities before it
  reports Empty. It waits while a regroup is on its way, so a merge or split the Registry took is
  in the units' final state, and starts no unit pass once the final saves began. A unit still
  resuming, or one that became live after the pass (a reassignment, a flip that completed since),
  gets its own pass once its grids are there. A unit it was parking when it closed holds its Empty
  report until the parked state is saved (Models/UnitSaves `ParkEmpty.tla`). The Registry answers Empty with 503 ("not yet") while
  the node owns a unit at the row's epoch that it has not saved there, or a flip into it is
  pending (`UnitsHoldingEmpty`, NodeLifecycle U-F1); the drain asks again. A grant out of the node whose target is
  lost gives the unit back at a new epoch; the node sends the state it took again at that epoch, as no node simulated
  the unit since (SE-2943, `FinalUnitStep`, Models/UnitSaves `GrantLost.cfg`). `ShutdownDirtyState` lists a unit as `unit:N`
  until its owner has saved it at its current epoch after the stop began. The clean-shutdown
  marker and the CleanShutdown snapshot carry the units' epochs and stamps; a start whose unit
  rows do not match the marker is a Recovery start, not a Warm one. The marker a start consumed
  stays the last shutdown until the next one is consumed, also across a restart after a kill: a unit
  whose save and epoch are still the ones it names needs no new final save at the next stop.
- **Snapshots.** Online snapshots list the saved stamp of every unit, so a restore point says
  which unit state it holds.
- **Node and link loss.** A lost node's units, or a region's units once its link-loss window runs
  out, go to live nodes at a new epoch, which resume from the Registry's row. Because the row was
  committed before its answer, the takeover loses at most what was simulated since that save.

**Losing the Registry host.** `POST /registry/rebuild` refills a registry that has no node with
the global saves and the voxel catalog from the save headers `MagnetarWorld catalog-scan` reads off
the surviving node roots (`RegistryRebuild.cs`). It rebuilds no unit: partition save headers in the
request are ignored, and the units come back from the hosts' copies with `--import-unit-copies`
(above) or from a registry backup.

The unit save interval (`unit.saveSeconds`, 120 s) is above the one-minute rollback target, so a
crash of a node may still roll a unit back by up to two minutes. That is a setting, not a gap in
the store.

`Models/UnitSaves` checks the commit, the takeover and the clean stop.

## Losing the Registry (SE-2942)

When `registry.db` is lost, the cluster comes back from what the hosts hold. One procedure covers it,
with or without a registry backup:

1. Stop the cluster. Collect the unit copy folders of the surviving hosts (`<runRoot>/unit-copies/<host>`
   with the host save store, else each node's `<dataRoot>/cluster/unit-copies`) where the Gateway runs.
2. Restore the newest registry backup into the registry directory, or leave the directory empty when
   there is none.
3. `ClusterRegistry --import-unit-copies REGISTRY_DIR COPY_DIR...`. When the newest unit index is
   newer than the registry (always for an empty one), its rows replace the registry's units, ended
   units, ledgers, far riders, respawn points, character rows and bodies alone, and its accounting
   clock replaces an older one of the same clock epoch. Then every unit takes
   the newest copy of its save that is newer than the registry's, after its SHA-256 is checked. The
   merges and splits since the index or backup are followed through the lineage SE-2939 puts on every
   unit save (`UnitSave.Lineage`, carried on by later saves): a unit merged into another ends, since
   its grids are in the survivor's copy, and a unit split off gets a row owned like its source's. A
   split-off unit whose source has no copy newer than the split is left out and reported, since the
   source's save still holds its grids. A unit made since gets a row owned by the node that saved it,
   and a copy of a unit that ended stays out. A row owned by a node keeps that owner; its process is
   gone at the start, so live nodes take the unit over and resume it from the imported save, as after
   a node loss. The exit code is 1 when anything was left out or unreadable, or a row has no save.
4. Without a backup: start the Gateway alone, scan the node data roots with
   `MagnetarWorld catalog-scan OUTPUT_JSON NODE=DATA_ROOT...` and post the result to
   `POST /registry/rebuild`. It catalogs the global saves and the voxel bases and journal tails, and
   refuses a registry that already has nodes, global saves or voxel catalogs. With a backup these are
   in it already.
5. Start the nodes. The start is a Recovery start.

What it brings back is what the hosts had copied: each unit at its newest copied save, and the index
of up to a minute before the loss. The final saves of a clean stop are written after the nodes stop
taking copies, so after a clean stop the units come back at their last copied save, not their final
one. An offline unit comes back offline at its parked save with its profiles, so its next load credits
the offline interval from that save, once; a unit loaded after its last copy comes back at the parked
save too, and the load credits again from it, since the credited state was lost with the registry. The
accounting clock comes back at the index's frame, up to a minute behind, so a unit parked within that
minute has a frozen frame ahead of the restored clock: its credit is short by up to that minute, never
doubled. A registry backup taken at the stop holds those. A unit whose last grid was deleted after its
row's index entry comes back from its last copy. Everything else the Registry keeps (admin policy,
plugin records, player access, lobby, node history) comes only from a backup.

P2-UNIT-REBUILD (`Test/unit_rebuild_scenario.py`) deletes the registry directory of a stopped
cluster, runs these steps and compares every unit, ledger and character row with the Registry before
the stop, then loads a station that was offline at the stop and checks that it is credited once. The
self-test section `unit-index-rebuild` covers the import into an empty registry with its accounting
clock, and `unit-offline-credit-once` an offline unit through a lost loader, a flip and the rebuild.

## Durable plugin writes and Registry format v2 (superseded by the store above)

Successful plugin CAS is an explicit durable commit. The first write after Gateway
startup commits a full baseline; subsequent writes append a CRC-protected `CGR3`
record containing one mutation and its replay result, sharing the payload once on
disk. Replay eviction keys are recorded with that mutation. Each record is fsynced
before success is returned. Background world changes retain interval batching;
checkpoint rollover occasionally serializes the complete Registry.

Ordering and fsync still run under the Registry lock. This bounds serialization work
per plugin write but does not eliminate storage latency. New CAS attempts are limited
to 10 per plugin and 20 cluster-wide in each one-second window; excess requests return
`Capacity`. Retrying a retained successful operation does not consume this budget.
Snapshot/old-WAL recovery uses `StateSequence` so a crash between snapshot publication
and WAL truncation cannot overwrite newer state. A torn tail is discarded; a complete
record with an invalid CRC fails recovery.

The release declares `registry=cluster-registry-v2`. Its reader accepts existing
CGR1/CGR2 state, but old binaries cannot read CGR3. Quasar intentionally refuses
in-place activation/restore between different declared format maps. Do not change
capability metadata to bypass that fence. Preserve a verified stopped backup before
migration; reverting to v1 requires restoring that pre-upgrade backup with compatible
binaries into a separate stopped deployment, accepting loss of later changes. No
in-place v2-to-v1 downgrade or managed v1-to-v2 migrator is supplied by this release.

## Player access leases

`player-access.json` beside Registry state retains the enabled whitelist and its
last expiring decisions across Gateway restart. An expired whitelist remains
closed to new joins. Policy writes flush and atomically rename before use.
Runtime role grants carry their own expiry; neither an expired policy nor a
priority entitlement bypasses a native ban or cooldown.

World Authority promotion snapshots also retain Discord lease baselines, levels
and expiry. The fenced journaled `promotion-access` owner applies the overlay on
the game thread. Expiry restores the baseline and replicates through the normal
promotion channel; a saved temporary Admin role therefore cannot become the
baseline merely because authority changed. Disable and acknowledge access, save
and stop before downgrading to packages without this metadata or converting a
server. Source policies must be configured separately at the destination.

The separate `player-access-required` marker retains the required cluster ID and
minimum policy revision if the decision file is missing or restored from an older
backup. Missing decisions therefore close admission instead of silently opening
a prior whitelist. Only a fresh explicit disable removes that marker. Replica
nodes also project expired promotion leases back to their saved baselines while
an authority is unavailable; only the authority publishes durable map changes.

A matching Quasar Host also persists player access intent in its Gateway launch
specification. It supplies `QUASAR_PLAYER_WHITELIST` and
`QUASAR_PLAYER_ACCESS_REVISION` before Gateway construction, closing a configured
whitelist even with fresh or restored older Registry state. The revision rejects
older published decisions. Launch intent alone never removes a persisted Registry
restriction; a fresh explicit policy must acknowledge the change. Invalid launch
intent refuses startup. No external lookup runs before admission.
