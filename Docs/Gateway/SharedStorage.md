# Shared storage service

`cluster-storage` serves the plugins' shared data from the main host to the nodes on every host.
It replaces a filesystem shared between hosts: a region host 138 ms away would pay a round trip per
file call on a network mount (277 ms to open and read a small file, 586 ms for a write with sync and
rename), stall on a link loss, and need directory walks and lock files (SE-2279). The service gives
plugins conditional writes, listings from an index and streamed blobs, each as one round trip, and a
call that fails fast when the link is down.

Plugins use it through PluginSdk's `SharedStore` (Magnetar, `skills/se-dev-plugin-sdk/SharedStore.md`).
The cluster plugin's `StorageClient` (`Shared/Cluster/StorageClient.cs`) is the backend it registers.
The server is `GatewayRs/storage`, a crate of the Rust workspace beside gateway-rs. It is a process of
its own: gateway-rs is on the players' packet path, and blob I/O or a storage fault must not touch it.

## What runs where

| Host | Process | Data |
|---|---|---|
| Main host | `cluster-storage serve`, under the restart loop gateway-rs uses | the shared directory (`<root>/shared` for `cluster start`, `sharedStorageRoot` or `<runRoot>/plugin-shared` for a managed deployment) |
| Region host | nothing | nothing; its nodes' calls cross the link |

`cluster start` starts the service before the Gateway and replaces a running one, `kill` and the end
of `stop` end it, and `cluster logs cluster-storage` shows its log. Nodes get
`CLUSTER_STORAGE=tcp://<main host's cluster address>:27316+B`. Nodes on the main host also keep
`CLUSTER_SHARED_ROOT`, the directory the service serves, so a plugin that still reads files works
there. `CLUSTER_STORAGE_SERVICE=off` is the rollback switch: no service, one host keeps the plain
directory, several hosts have no shared storage.

A managed deployment gets the service when its specification has `storageListen`
([ManagedDeployment.md](ManagedDeployment.md)); the bundle of the Gateway host then has a `storage`
entry, started like the `relay` entry.

## Data

A key is a relative path under the root, such as `plugins/<plugin folder>/Players/<steam id>.xml`,
and the entry is the file of that path. The data of a cluster that used the plain directory is
served as it is.

- A record is at most 1 MiB, written in one request with a condition: any, absent, or a version.
- A blob is larger (256 MiB by default), uploaded in 256 KiB chunks under an upload id and committed
  with its size and SHA-256. A commit renames the finished file into place.
- The version of an entry is the first 16 bytes of the SHA-256 of its content. It needs no metadata
  store and survives a restore from backup.
- A conditional write is strict: it fails when the entry changed, even if the stored content equals
  the new content, so two nodes that claim something with equal records cannot both win. A client
  that retries after a lost answer gets a conflict whose version is the version of its own data.
- A batch checks every condition, applies nothing if one fails, and then applies its ops in order.
  A crash can leave the first ops applied, so callers order them to make that harmless.
- A delete moves the file to `.trash/<day>/<key>`; the service purges days older than
  `--trash-hours` (24). A backup taken while the service runs still finds a blob that an already
  copied record points to, and an operator can undo a removal for a day.
- The index (key, size, time, version when known) is in memory, built by one walk at the start and
  kept by the service's own writes. Listings never touch the disk. A rescan every
  `--rescan-seconds` (600) picks up files written straight into the directory; a read always checks
  the file itself, so a hand-edited record is served at once.

Every acknowledged write was synced to disk, file and directory. An unfinished upload stays in
`.uploads/` for an hour, and a client resumes it after a service restart. `.storage.lock` stops a
second service on the same root.

## Protocol

TCP, little endian. A frame is `[u32 length][u8 kind][u32 id][body]`; answers carry the request's
id, so a connection is multiplexed. Strings are `[u16 length][UTF-8]`, byte strings `[u32 length]`.
`GatewayRs/storage/src/wire.rs` is the reference.

| Kind | Request | Answer |
|---|---|---|
| 1 Hello | protocol (1), token, client name | server build, record limit, chunk size |
| 2 Ping | | |
| 3 Get | key, optional version | version, time, data; `NotModified` |
| 4 Stat | key | version, time, size |
| 5 Put | key, condition, data | version; `Conflict` with the current version |
| 6 Delete | key, condition | |
| 7 List | prefix, after, limit, shallow | more flag, entries (key, folder flag, size, time); 10,000 per page |
| 8 Read | key, offset, length | `Data` frames (0x81), then size and time |
| 9 UploadBegin | upload id, key, total size | bytes the service already has |
| 10 UploadChunk | upload id, offset, bytes | acknowledged; the sender does not wait |
| 11 UploadCommit | upload id, key, condition, size, SHA-256 | version |
| 12 Batch | ops of kind 5, 6, 11 | versions; on failure the op's index first |
| 13 Stats | | JSON: calls, bytes, entries and bytes per namespace, memory |
| 14 Identify | node id, registry epoch (u64) | |

Statuses: 0 Ok, 1 NotFound, 2 Conflict, 3 NotModified, 4 TooLarge, 5 NoSpace, 6 Invalid,
7 Unauthorized, 8 Internal, 9 Fenced, 10 Unavailable.

## Client behavior

`StorageClient` keeps two connections, one for records and listings and one for blobs. It pings
every 2 seconds and drops a connection that was silent for 6. From then on every call answers
`Unavailable` at once, until a reconnect (tried every second) succeeds. A record call has a 5 second
deadline. No call blocks its caller.

| Operation of a plugin | Calls | Link round trips | Measured at 138 ms |
|---|---|---|---|
| Record get, put, compare-and-set, list, delete | one call | 1 | 133 to 155 ms |
| Hangar save | get record; upload and batch (commit blob, put record) in one flight | 2 + transfer | 0.99 s with a 0.5 MB grid, 2.5 s with 34 MB |
| Hangar load | get record; put record with the claim; read blob | 3 + transfer | 1.27 s with 0.5 MB, 2.5 s with 34 MB |
| Hangar remove | get record; batch (put record, delete blob) | 2 | 0.30 s |
| Live configuration poll | get if not version | 1 | 133 ms |
| Grid backup write | upload and batch (commit, put sidecar) | 1 + transfer | |

The measurements are from a node on the remote side of the two-host test bed (`P2-REGION-STORAGE`,
netem 69 ± 5 ms each way, no bandwidth limit). The transfer part is TCP slow start: a connection
that was idle starts at ten segments and doubles its window every round trip, so half a megabyte
costs about six round trips and 34 MB about twelve. Setting `net.ipv4.tcp_slow_start_after_idle=0`
on both hosts would keep the window between transfers; it is a host setting and not required.

## Security

The service listens on loopback and on the main host's cluster address, never on a public
interface, and drops peers outside `--allow` (the cluster's internal networks). The first frame of
a connection must carry the cluster's join token, compared in constant time; the token comes from
the environment (`CLUSTER_STORAGE_TOKEN`), not from the command line. Keys cannot leave the root:
no absolute paths, no `..`, no hidden top-level folders.

## Limits and operation

| Option | Default | Meaning |
|---|---|---|
| `--max-blob-mib` | 256 | largest blob |
| `--min-free-gib` | 5 | writes are refused (`NoSpace`) below this free disk space |
| `--quota-gib` | 0 (none) | bytes per namespace (`plugins/<folder>`) |
| `--trash-hours` | 24 | how long a deleted entry can be restored; 0 deletes at once |
| `--rescan-seconds` | 600 | how often files written past the service are indexed; 0 never |

`CLUSTER_STORAGE_ARGS` passes these through `cluster start`. `cluster-storage stats --endpoint
HOST:PORT` prints the counters; `ls`, `get`, `put`, `rm`, `upload`, `download` and `bench` work on a
running service, with the token in `CLUSTER_STORAGE_TOKEN`. `--as NODE:EPOCH` makes the call as that
node epoch, which the service then checks against the Registry (for tests and for `bench`, whose
record rounds `CLUSTER_STORAGE_BENCH_ROUNDS` sets). `compare PREFIX --as NODE:EPOCH` writes a record
as that node and as no node in turn and prints both latencies and what the Registry's answers took
(`registryAsks` in `stats`).

Memory: about 150 bytes plus the key per indexed entry, one frame (at most 1 MiB) per connection,
blobs pass through in 256 KiB chunks. Measured with a release build: 6.4 MiB resident with 20,000
entries indexed (the walk took 32 ms, a listing of all of them 3.5 ms), 9.0 MiB after four parallel
34 MB uploads and downloads (`GatewayRs/storage/tests/service.rs`, which fails above 24 and 48 MiB).

Backups: the root is plain files, so a Host snapshot captures it as before. `.uploads` holds only
unfinished uploads and can be left out.

## During a region link loss

Region nodes' calls answer `Unavailable` within 6 seconds, then at once, for as long as the link is
down. A plugin refuses the player's command and changes nothing: a Hangar save leaves the grid in
the world. Main-host nodes are not affected. After a takeover the main host owns the region's
grids and reaches the storage locally. When the link returns the client reconnects within seconds.
If the Registry declared the node Dead meanwhile, the service refuses what it writes from then on
(next section).

## A node the Registry declared dead

Compare-and-set stops lost updates. It does not stop a write from a timeline the cluster rolled
back. A region node behind a cut link is declared Dead and its partitions are recovered from their
saves elsewhere. When the link returns, the node's storage connection is back about three seconds
before its heartbeat brings it the 409 that ends it, and a home, a hangar entry or a grid backup it
stores in that time describes a world that no longer exists (SE-2446).

So a node says who it is, and the service asks the Registry before it takes a write:

- After its hello, and again when it registers, `StorageClient` sends `Identify` with the node id and
  the epoch the Registry gave it, on both connections and after every reconnect.
- `cluster-storage serve --registry http://HOST:PORT` (set by `cluster start` and by a managed
  deployment's `storage` entry) asks `GET /registry/nodes/member?node=&epoch=` before every Put,
  Delete, UploadCommit and Batch of an identified connection, with its token as the bearer token. It is
  one request on a kept-alive connection within the main host, 2 seconds at most.
- 200: the write goes on. 409 (the epoch is Dead, or the node has a newer epoch): the write answers
  `Fenced`, the connection is not asked about again, and `fencedWrites` in `stats` counts it. Reads
  and listings are never checked.
- Anything else, or no answer within 2 seconds, is no verdict. Then the node's last verdict stands
  for a while (next paragraph), and without one the write answers `Unavailable` and nothing is
  written. A connection does not ask again within a second of an unanswered question.
- `StorageClient` closes for good at the first `Fenced` answer, and when the node is fenced by the
  Registry itself (`FenceForRejection`, the heartbeat's 409): from then on every call, reads too,
  answers at once without touching the wire.

A plugin sees `StoreCode.Unavailable` in both cases, the code it already gets while the link is
down, with the detail `this node is fenced: the cluster no longer accepts what it stores`. The
PluginSdk contract is unchanged. A fenced node ends itself at its next update, and its exit watchdog
ends it after 60 seconds if that does not happen, so nothing retries for longer than that.

A connection that never identifies itself is not checked: the operator's `cluster-storage` verbs, the
test rigs, and nodes of a build from before this. A service from before this answers `Invalid` to
`Identify` and a Registry from before it answers 404 to the question; both then behave as before, so
old and new builds of nodes, service and Gateway run together during an online roll, without the fence
until all three have it. A World Authority identifies itself like a node.

### While the Gateway is away

The Registry is the Gateway process, which a Gateway update replaces ([GatewaySwap.md](GatewaySwap.md))
and which can crash. Plugins' writes must not stop for that. The service also asks the question at
every ping of an identified connection (every 2 seconds), so it knows each connected node as a member
as of 2 seconds ago at most. When the Registry gives no verdict, a write goes through if the node's last
verdict was "member" and is younger than the lease time less one ping: 8 seconds with the default lease
of 10 (the Registry sends its lease time with each answer, `X-Lease-Ttl-Seconds`). `gracedWrites` in
`stats` counts them. Past that, writes answer `Unavailable` until the Registry is back; reads go on.

Why this lets no dead node write: the Registry declares a node dead for silence no sooner than a lease
time after it last heard from it, and a node cut off from the main host reaches neither the Registry
nor the service, so its last verdict is older than the lease time when it is declared dead, and older
still when its link returns. What remains is a node the Registry declares dead while its storage
connection is alive (a hung node, a handover target the Gateway gave up on) when the Gateway process
goes away within 2 seconds of that, before the next ping: its writes pass for up to 8 seconds.

## Tests

- `cargo test -p cluster-storage` (in `GatewayRs`): compare-and-set, two nodes saving and loading
  one player's hangar at once, batches, kill in the middle of an upload and resume, 20,000 entries
  listed from the index, quota and free space, token and key checks, memory bound, and a node epoch
  the Registry declared dead (a stand-in Registry): its writes refused, its next epoch and an
  operator's tool not, a member's writes while the Registry is away and after the grace, and an
  older Registry.
- `Test/StorageClient` (`dotnet run -c Release`): the C# client against the real service through a
  proxy that delays (138 ms round trip by default) and cuts the link; prints the latency of each
  plugin operation. Its last section runs a second service with `--registry` against a stand-in
  Registry: a dead epoch's write closes the client, and the identity survives a service restart.
- Node self-test `storage-fence` (`/self-test?section=storage-fence`): `StorageClient` against a
  stand-in service; nothing reaches the wire after a refused write or a fence. Registry self-test
  `authority-fence` covers the membership answer.
- `Cli/test_storage.py`: start, restart after a kill, replacement and end under `cluster.py`.
- `P2-REGION-STORAGE` on the multi-region rig (`Test/scenarios_region_storage.py`, no client): real nodes
  on two hosts with the delay on, through the test plugin's `/plugin-store` routes. It measures every
  call from the remote node, appends to one record from both hosts at once, starts calls on the game
  thread, cuts the link and kills the service. Run it with regions and a hold window:
  `CLUSTER_MR_REGIONS=1 CLUSTER_MR_HOLD_SECONDS=60 CLUSTER_MR_DELAY_MS=69 rig.py --bed netns --delay on P2-REGION-STORAGE`.
- `P2-REGION-STORAGE-FENCE` (`Test/scenarios_region_storage_fence.py`, SE-2446, run as
  `P2-REGION-AUTHORITY-FENCE`): a region node declared Dead keeps writing a record through the cut and
  after the return, and a write is sent to the service as its dead epoch. Before the cut it runs
  `bench` with and without the check and stops the Gateway process for 4 s while both hosts' nodes write.
- `P2-REGION-HANGAR` (`Test/scenarios_region_hangar.py`): the Hangar plugin on the remote node with a
  client that joined through the region relay: save, list, load, remove, and a save during a link cut.
