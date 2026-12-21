# Cluster Gateway

Direct Transport gateway for multiple Space Engineers clients and clustered dedicated-server nodes.

```bash
dotnet run --project ClusterRegistry -- --steam 0.0.0.0:27016 --backend 127.0.0.1:27016
```

The gateway terminates the client transport at the frontend and speaks Direct Transport to the nodes. Clients retain independent routes and bounded handover queues, while one multiplexed Direct Transport link per node carries attach, detach, and relayed packet envelopes. Reliable node-link traffic is spread over 16 LiteNetLib channels by client ID. The backend leg is Direct Transport regardless of which client frontend is enabled.

Client frontends, at least one of which must be enabled:

- `--steam [host:port]` terminates the Steam network transport. Default `0.0.0.0:27016`.
- `--direct` terminates Direct Transport on `--listen`. Default `0.0.0.0:27116`. Development only: it admits every client, so it requires `CLUSTER_ALLOW_TEST_ACCEPT_ALL=true` and refuses a publicly reachable bind next to the Steam frontend (Security.md §3.6).
  `CLUSTER_ALLOW_TEST_ACCEPT_ALL` is a product guardrail, not a test hook: it is the deliberate, audited opt-in §3.6 requires before any accept-all frontend starts, and the Gateway refuses to start without it. It stays in the Gateway (T-0171) - whoever runs `--direct`, suite or human, sets it.

The two default to different ports so they can run side by side; `--eos [host:port]` logs in but terminates no clients, so it is not a frontend on its own and needs a port of its own.

Other defaults:

- `--backend 127.0.0.1:27016` - Direct Transport link to the node
- `--control 127.0.0.1:28016` - admin control plane, off unless passed
- `--network-stabilizer true` - gateway-rs runs the Network Stabilizer's server side for the clients that ask for it ([NetworkStabilizer.md](../Docs/Gateway/NetworkStabilizer.md))

Every option is also settable in the environment as `CLUSTER_<OPTION>` - `--lease-ttl-seconds` as `CLUSTER_LEASE_TTL_SECONDS`, `--direct` as `CLUSTER_DIRECT=true`, and so on. The command line wins over the environment, which wins over the default above; an empty value counts as unset, and a flag takes `true`/`1`/`yes` or `false`/`0`/`no` - anything else is refused rather than read as off. A value is validated identically whichever layer it came from, so `--direct` still demands `CLUSTER_ALLOW_TEST_ACCEPT_ALL=true` and still refuses a publicly reachable bind. `--help` lists the variables. The secrets and the cluster identity (`CLUSTER_ADMIN_TOKEN`, `CLUSTER_JOIN_TOKEN*`, `CLUSTER_INTERNAL_NETWORKS`, and the `--registry` admission set) have no flag and stay environment-only.

On Linux the gateway prints a warning at startup for each system limit below what a busy host needs: open files per process (65536), and per user processes and threads (16384), inotify instances (1024) and inotify watches (524288). The warning names the `limits.conf`, systemd or `sysctl` line that raises the limit; the gateway starts either way. `LinuxLimits.cs` is a copy of Pulsar's `Shared/LinuxLimits.cs`, which Magnetar runs on the nodes, and the `linux-limits` self-test section covers it.

Run the small parser check with:

```bash
dotnet run --project ClusterRegistry -- --self-test
```

Each server node must run with `CLUSTER_CONTROL_PORT` set.

Optional durable registry/catalog:

```bash
dotnet run --project ClusterRegistry -- --control 127.0.0.1:28016 --registry ./gateway-state
curl -X POST 'http://127.0.0.1:28016/registry/nodes?node=node-1&endpoint=127.0.0.1:27016'
curl 'http://127.0.0.1:28016/registry/status'
curl 'http://127.0.0.1:28016/registry/nodes'
curl 'http://127.0.0.1:28016/registry/units'
curl -X POST 'http://127.0.0.1:28016/registry/checkpoint'
```

The mutation routes include `POST /registry/nodes`, `POST /registry/units/save`, `POST /registry/global-saves`, `POST /registry/voxel-bases`, and `POST /registry/voxel-journals`. `GET /registry/nodes`, `GET /registry/units`, `GET /registry/voxel-bases`, and `GET /registry/voxel-journals` expose read-only lifecycle and catalog status. The cluster runs on units only: every grid group is a unit that one node simulates (`Docs/GhostGrids.md`). `Docs/Gateway/GatewayAPI.md` lists the routes.

Snapshot manifests are JSON bodies posted to `POST /registry/snapshots`. `POST /registry/retention` marks the global saves outside keep-N and the recent snapshot pins; files remain catalogued until their locations acknowledge through `POST /registry/deletions/ack`. Registry state remains fsynced to the checksummed framed WAL and periodically compacted by `POST /registry/checkpoint`.

Voxel entries currently catalogue WA-local native bases and the latest per-map journal watermark. Online and clean-shutdown snapshots record exact voxel cuts and become dirty when a current cut is unavailable. Voxel files are not yet replicated holders, portable recovery inputs, or retention candidates; base files and full journals are retained indefinitely until those mechanisms are implemented.

## Unit format and conversion

This build runs units only (SE-2946). The registry records a unit format: 1, grids converted into offline units
(SE-2882); 2, everything is a unit and no partition is left (SE-2944). An empty registry starts in format 2. A
registry in an older format that still holds partition rows, partition saves or offline partitions refuses to
start, with a message naming the conversion. Stop the old cluster cleanly, back up the run root and convert it
with the tools of this release, which still read format 0 and format 1 worlds:

```bash
dotnet registry/ClusterRegistry.dll --convert-units plan RUN_ROOT/gateway-registry plan.json
dotnet tools/MagnetarWorld/MagnetarWorld.dll to-units plan.json out
dotnet registry/ClusterRegistry.dll --convert-units apply RUN_ROOT/gateway-registry out
```

`plan` and `apply` refuse a registry without a clean shutdown and one already in format 2. `apply` changes
`registry.db` in place and leaves the save files as they are. "Converting a world" in `Docs/GhostGrids.md` has the
details.

A new world starts on units too. `MagnetarWorld to-split VANILLA SPLIT` also writes the split world's units to
`SPLIT/units-seed/` (the same as `MagnetarWorld to-units --split SPLIT OUTPUT_DIR`), and
`--convert-units apply --fresh REGISTRY_DIR SEED_DIR` makes the new cluster's registry from that folder, in
format 2, through the same steps as `apply`. It refuses a registry that holds anything, and writes no wall-clock
time, so the same seed gives the same `registry.db`. The cluster CLI and the managed deployment run it before the
Gateway's first start.

`--import-unit-copies REGISTRY_DIR COPY_DIR...` puts the unit save copies that are newer than a restored registry
back into it, after the loss of the Registry host (SE-2942, `Docs/Gateway/StateDurability.md`). `POST
/registry/rebuild` (P2-REC-04) brings back only the global saves and the voxel catalog of a lost registry; it
rebuilds no units.

## Versioned admin contract

`ClusterRegistry.AdminContract` packages the implementation-free v1 DTOs
used by Gateway, Quasar, `Quasar.Host`, and the CLI. Initial read-only routes:

- `GET /admin/v1/health` — process and Registry availability.
- `GET /admin/v1/status` — one Registry-consistent lifecycle, node, executor,
  World Authority, and catalog-count snapshot.
- `GET /admin/v1/plan` — Registry-published node goals and executor observations.
- `GET /admin/v1/recovery-readiness` — newest reconstructible snapshot,
  current global, voxel and unit save coverage, rollback exposure, replica-host floor,
  missing artifacts, and Registry snapshot/WAL durability. The partition save coverage
  is always empty, kept for Quasar (SE-2946).

Responses use camel-case JSON, string enums, `protocolVersion`/`capturedAt`
envelopes, and the `X-Cluster-Gateway-Protocol` header. Error envelopes have
stable `code` and `message` fields. A non-loopback control endpoint requires the
existing admin bearer token; query-only and executor-scoped credentials remain
later Phase 4 contract work.

Recovery readiness is `NotReconstructible` when any current artifact class is
missing, `AtRisk` when reconstruction is possible but no complete snapshot or
cross-host second copy exists, and `Ready` only when a complete cut and at least
two distinct-host copies of each required save class are present. The Gateway
uses catalogued, checksummed locations for this calculation; it does not require
the holder process to be live, so the report remains meaningful after a total
process crash. Voxel storage currently has one durable holder and therefore keeps
the result `AtRisk` until voxel artifact replication is implemented.

The thin CLI uses those same routes and emits Gateway JSON unchanged on stdout:

```bash
CLUSTER_GATEWAY_URL=http://127.0.0.1:28016 \
  dotnet run --project ClusterRegistry.Cli -- status
```

Use `recovery-readiness` as the command to retrieve the same recovery report.

Set `CLUSTER_ADMIN_TOKEN` for authenticated control endpoints. `--timeout`
sets the request deadline in seconds. Exit codes are deterministic: `0` success,
`2` usage, `3` authorization, `4` timeout/unavailable, `5` Gateway rejection,
and `6` invalid or incompatible protocol output. Diagnostics go to stderr.
