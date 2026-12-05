# Lobby anchor administration

A cluster has one lobby anchor. Its durable identity is a station grid; its current partition and serving node can change. Open **Cluster → Partitions → Lobby** to make an existing grid, ship or station, the lobby or to upload a Space Engineers grid blueprint. Either way the station ends alone in a dedicated partition in lobby mode, at a position the administrator gives or the cluster chooses. The cluster owns the anchor and its save. Quasar can disconnect after submitting the operation.

## Wire contract

Gateway advertises `lobbyAnchor=v1` for lobby administration, `lobbyMove=v1` for relocation and `lobbyPartition=v1` for dedicated lobby partitions with an optional position. Quasar exposes the same reads and writes under `/api/v1/clusters/{uniqueName}`. Gateway routes below are relative to `/admin/v1`.

| Method and path | Purpose |
| --- | --- |
| `GET /lobby` | Read the configured station, revision, latest known partition and ownership state. Revision zero denotes an unconfigured lobby. |
| `PUT /lobby` | Place an existing grid or an uploaded blueprint alone in a dedicated lobby partition and bind it. |
| `GET /lobby/site` | Preview the site an automatic placement would choose now (query scope). |

The write uses manage scope, the existing operation envelope, an `Idempotency-Key` and the observed `expectedRevision`. Reads use query scope. A stale edit requires a refresh. The existing-grid request names only the grid ID; the Gateway finds the node and partition that hold it. The create request supplies the XML of a Space Engineers `bp.sbc` file. Both take an optional remote world position in metres; without one the cluster chooses the site. Validate the file size, XML, definitions and world placement before activation. An unsuccessful replacement keeps the previous binding. A successful replacement changes which station serves as the lobby and preserves the former station.

The server resolves the current owner. Browsing never creates or moves a station. After an uncertain move or creation, the Gateway looks for the same grid ID and waits for confirmation. UI/API clients display the operation outcome separately from the latest observed availability of the grid. Existing clusters and older Gateway versions retain their normal partition controls.

### Lobby mode

The partition that holds a dedicated lobby station (`anchor.dedicated: true`) runs in lobby mode, and `GET /partitions` marks it `lobby: true`. The station is the partition's only member when the binding is confirmed.

- **Offline and wake.** The Gateway refuses to take the lobby partition offline when it is idle, so guests always find a serving station. A node rotation's refused offer is released unowned and recovered on another node. A cluster stop still takes it offline with everything else; the Gateway then requests its load as soon as a node can take it, and again whenever it finds the lobby partition offline.
- **Balancing.** Balance migration leaves the lobby partition on its node, so guests are not switched between nodes for load. A heavy node that is being evacuated, node rotation, scale-in and failure recovery still move it.
- **Visitors.** Ships and characters that come within the merge distance join the lobby partition as they would any other, since physics and replication need them in one partition, and split off again when they leave. Co-location across nodes is unchanged. The lobby safe zone, not the partition, keeps departed players out.
- **Split and merge.** A lone single-grid station has nothing to split. The registry follows the station through any split, merge or member transfer, and lobby mode follows the partition that holds it.

A station adopted in place before `lobbyPartition=v1` reads `dedicated: false`: its partition keeps ordinary rules and no `lobby` flag until the lobby is set again.

### Replacing the lobby

A successful replacement binds the new station and leaves the former one where it stands. Its partition loses lobby mode and becomes ordinary, so it can go offline when idle. The lobby safe zone moves to the new station. Delete or reuse the former station with the normal tools.

### Safe zone and player entry

A dedicated lobby partition stays online (see [Lobby mode](#lobby-mode)). `state: "offline"` means the station is saved and currently has no serving node, for example during a cluster stop or before the Gateway reloads it. A station adopted in place before `lobbyPartition=v1` still follows ordinary offlining and wake rules until the lobby is set again. Reading the binding never wakes it.

The World Authority creates one native admin safe zone centred on the bound station. Its initial shape is a sphere with the native maximum radius of 500 m. Place the arrival and departure pads within this sphere. Parts of a larger blueprint can extend beyond the protected area. The zone is enabled, permits players and grids to enter by default, and protects the station from damage and building actions. Administrators can adjust the zone in the standard safe-zone controls. The zone and its travel records replicate to regular nodes and survive the station going offline. Moving the bound station centres its zone at the new location and preserves its settings and travel records. Binding a different station centres the same zone on that station.

MagnetarMod reports successful travel on the local server via message `0x4D47545000000001`. Load a MagnetarMod build with the player teleporter and completion event in the cluster world. A trip from a pad inside the zone to a pad outside marks the player as departed. A completed inbound trip restores entry. Walking, flying, reconnecting, starting a countdown, and travel between two pads on the same side preserve that state. A departed non-admin flying back on foot or aboard a ship encounters the native safe-zone push. A ship carrying a departed player is pushed as a unit. A departed rider in a seat attached to a station is released so the zone can push the character. Players with the cluster Admin role can fly in. First-spawn placement and respawn menu routing are separate gameplay features.

### Players waiting for whitelist authorization

A serving station with an enabled lobby zone and a clear landing admits guests automatically. They can walk, use blocks and chat inside the zone. A guest who crosses the boundary returns to the lobby, including a rider who leaves aboard a grid. Teleporter departures and normal respawn destinations are locked until the Gateway receives an access grant. Returning players rejoin through their character's owner so their existing body can move to the lobby.

Update the Gateway and game nodes together. When MagnetarMod pads are installed, the node checks that the mod supports the server-side departure veto. A missing station, incompatible node or unavailable character owner leaves the join waiting at the Gateway. The access policy's `kickDelaySeconds` sets the timeout. The Gateway rechecks lobby readiness and authorization during the wait.

### DTOs and limits

| Station source | Fields in the `PUT /lobby` request |
| --- | --- |
| Existing grid, ship or station | `expectedRevision`, `gridId`, optionally `position` |
| Upload grid blueprint | `expectedRevision`, `blueprintXml` (one UTF-8 `bp.sbc` up to 1 MiB), optionally `position` |

For example, `{"expectedRevision":1,"gridId":12345}` makes grid 12345 the lobby at a site the cluster chooses, and `{"expectedRevision":1,"gridId":12345,"position":{"x":20000000,"y":0,"z":-100}}` places it at that position. Coordinates are finite world metres. The station keeps its grid ID, blocks and orientation.

Older forms: `{expectedRevision, partition, gridId, position}` (`lobbyMove=v1`) is still accepted, and the Gateway ignores `partition`. Adopting a station in place (`partition` without `position`) is refused with `invalid_lobby`.

The read response uses the admin envelope with `revision`, nullable `anchor` (gridId, partition, name, position, the optional moveRevision of its last relocation and `dedicated`), nullable `owner` and `state`. Query responses include `pendingOperation` during a change. The CLI forms are `lobby`, `lobby-site` and `lobby-set <JSON file>`.

### Finding the grid

The request carries only the grid ID. The Gateway asks every serving regular node whether it owns that grid and accepts the node the registry also records as the owner of that partition generation.

- Online: the owning partition must be stable. While it is being handed over, claimed or taken offline, the Gateway retries every 2 seconds for up to 5 minutes, then fails with `owner_unavailable`.
- Offline: a grid among the members of an offline partition fails with `grid_offline`. Bring that partition online (for example by visiting it) and try again.
- Unknown: when every live partition has a serving owner and none holds the grid, the operation fails with `grid_not_found`. While a partition is recovering or a node does not answer, the Gateway keeps looking until the timeout.

### Ship to station conversion

The owning node converts a ship on the game thread immediately before the teleport, after every check passes, so a refused move leaves the ship unchanged. It zeroes the linear and angular velocity, then raises vanilla `MyCubeGrid.ConvertToStatic`, which converts only a grid at rest. The broadcast event converts the grid on the server and every client. It also sets `IsUnsupportedStation`, which keeps the grid static without voxel support until a player converts it back. The operation result reports `converted: "true"`.

The move checks are the same for ships and stations. The grid must be alone in its physical group, so undock connectors, unlock landing gear, and detach rotor, piston and hinge subgrids first. No player may be seated on it, no living character may be within 250 m of its bounds, and every block must fit within 1 km of the grid origin.

### Placement site

For an explicit position, the Gateway checks known live and offline partition bounds: the pivot needs more than 101 km of clearance, allowing 1 km for the station and 100 km of separation. The node checks world bounds, local collisions with the station's exact bounds and installed block definitions.

Without a position the cluster chooses the site deterministically:

1. The Gateway collects the spheres of every live partition (from each serving node) and every offline partition. If a partition is unaccounted for, it refuses with `lobby_site_unavailable`.
2. It walks a fixed list of candidates: the world origin, then the 6 axis, 12 edge and 8 corner directions at 150 km, 300 km, 600 km and so on, doubling to 307,200 km. Candidates are rounded to whole metres. It keeps those with more than 101 km of clearance from every partition, nearest first, up to 32.
3. The list is persisted with the operation before dispatch. The node takes the first candidate whose 1 km cube is inside the world boundary and holds no world entity, such as an asteroid, a planet or a grid outside every partition.

The same partition geometry gives the same list. The candidate cube does not depend on the grid, so `GET /lobby/site`, which probes the same list on a serving node, previews the site a write would choose while the world is unchanged. Retries of the same idempotency key replay the same operation, and a lost reply is matched against the persisted list, so a retry never places the station twice.

The Gateway dispatches placement once per operation. The node reports the station ready only after the membership pass has split it into its own partition and that partition has a catalogued save. If confirmation expires after dispatch, inspect the grid ID in the operation error before trying again. A move may already have taken place.

### Operation results and errors

A successful operation's `result` carries `gridId`, `partition` (the lobby partition), `revision`, `x`, `y` and `z` (the final position, invariant round-trip strings) and `converted`.

| Code | Meaning |
| --- | --- |
| `invalid_lobby` (HTTP 400) | The request is malformed, including in-place adoption |
| `revision_mismatch`, `lobby_busy`, `cluster_stopping`, `node_unavailable` | As before |
| `grid_not_found` | No serving node or offline partition holds the grid |
| `grid_offline` | The grid is in an offline partition, which the message names |
| `owner_unavailable` | The grid's owner was not reachable and stable before the timeout |
| `node_outdated` | A game node predates `lobbyPartition=v1`. Update the game nodes with the Gateway |
| `lobby_site_unavailable` | The explicit position lacks clearance, or no automatic candidate clears every partition |
| `lobby_move_refused`, `lobby_creation_refused` | The node refused. The message gives the reason |
| `placement_unconfirmed` | Dispatched but not confirmed. Inspect the grid first |
