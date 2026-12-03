# Lobby anchor administration

A cluster has one lobby anchor. Its durable identity is a station grid; its current partition and serving node can change. Open **Cluster → Partitions → Lobby** to use a station in place, move an existing station to a remote site, or upload a Space Engineers grid blueprint. The cluster owns the anchor and its save. Quasar can disconnect after submitting the operation.

## Wire contract

Gateway advertises `lobbyAnchor=v1` for lobby administration and `lobbyMove=v1` for relocation. Quasar exposes the same reads and writes under `/api/v1/clusters/{uniqueName}`. Gateway routes below are relative to `/admin/v1`.

| Method and path | Purpose |
| --- | --- |
| `GET /lobby` | Read the configured station, revision, latest known partition and ownership state. Revision zero denotes an unconfigured lobby. |
| `PUT /lobby` | Bind a static grid in place, move and bind it, or create and bind an uploaded station. |

The write uses manage scope, the existing operation envelope, an `Idempotency-Key` and the observed `expectedRevision`. Reads use query scope. A stale edit requires a refresh. The existing-station request identifies the grid and its observed partition. The create request supplies the XML of a Space Engineers `bp.sbc` file and a remote world position in metres. Show the position before submission. Use a single static station grid for the initial import. Validate the file size, XML, definitions and world placement before activation. An unsuccessful replacement keeps the previous binding. A successful replacement changes which station serves as the lobby and preserves the former station.

The server resolves the current owner. Browsing never creates or moves a station. After an uncertain move or creation, the Gateway looks for the same grid ID and waits for confirmation. UI/API clients display the operation outcome separately from the latest observed availability of the grid. Existing clusters and older Gateway versions retain their normal partition controls.

### Safe zone and player entry

The lobby station follows ordinary partition offlining and wake rules. `state: "offline"` means the station is saved and currently has no serving node. Reading the binding leaves it asleep. Configuring a lobby on a cluster with idle offlining disabled preserves that cluster policy.

The World Authority creates one native admin safe zone centred on the bound station. Its initial shape is a sphere with the native maximum radius of 500 m. Place the arrival and departure pads within this sphere. Parts of a larger blueprint can extend beyond the protected area. The zone is enabled, permits players and grids to enter by default, and protects the station from damage and building actions. Administrators can adjust the zone in the standard safe-zone controls. The zone and its travel records replicate to regular nodes and survive the station going offline. Moving the bound station centres its zone at the new location and preserves its settings and travel records. Binding a different station centres the same zone on that station.

MagnetarMod reports successful travel on the local server via message `0x4D47545000000001`. Load a MagnetarMod build with the player teleporter and completion event in the cluster world. A trip from a pad inside the zone to a pad outside marks the player as departed. A completed inbound trip restores entry. Walking, flying, reconnecting, starting a countdown, and travel between two pads on the same side preserve that state. A departed non-admin flying back on foot or aboard a ship encounters the native safe-zone push. A ship carrying a departed player is pushed as a unit. A departed rider in a seat attached to a station is released so the zone can push the character. Players with the cluster Admin role can fly in. First-spawn placement and respawn menu routing are separate gameplay features.

### Players waiting for whitelist authorization

A serving station with an enabled lobby zone and a clear landing admits guests automatically. They can walk, use blocks and chat inside the zone. A guest who crosses the boundary returns to the lobby, including a rider who leaves aboard a grid. Teleporter departures and normal respawn destinations are locked until the Gateway receives an access grant. Returning players rejoin through their character's owner so their existing body can move to the lobby.

Update the Gateway and game nodes together. When MagnetarMod pads are installed, the node checks that the mod supports the server-side departure veto. A missing station, incompatible node or unavailable character owner leaves the join waiting at the Gateway. The access policy's `kickDelaySeconds` sets the timeout. The Gateway rechecks lobby readiness and authorization during the wait.

### DTOs and limits

| Station source | Fields in the `PUT /lobby` request |
| --- | --- |
| Use station in place | `expectedRevision`, `partition`, optionally `gridId` when the partition has only one station |
| Move existing station | `expectedRevision`, `partition`, `gridId` and `position` |
| Upload grid blueprint | `expectedRevision`, `blueprintXml` (one UTF-8 `bp.sbc` up to 1 MiB) and `position` |

For example, `{"expectedRevision":1,"partition":42,"gridId":12345,"position":{"x":20000000,"y":0,"z":-100}}` moves grid 12345. Coordinates are finite world metres. The source partition must be online and stable. Detach connected grids, unlock landing gear, empty seats and clear characters from within 250 m of the station's bounds before moving it. The station keeps its grid ID, blocks and orientation.

The read response uses the admin envelope with `revision`, nullable `anchor` (gridId, partition, name, position and the optional moveRevision of its last relocation), nullable `owner` and `state`.

With `partition` alone, the node can bind the only static grid in that partition. Supply `gridId` to disambiguate. Query responses include `pendingOperation` during a change. The CLI forms are `lobby` and `lobby-set <JSON file>`.

For a move or upload, the Gateway checks known live and offline partition bounds. The selected pivot needs more than 101 km of clearance, allowing 1 km for the station and 100 km of separation. The node also checks world bounds, local collisions and installed block definitions. The Gateway dispatches placement once per operation. If confirmation expires after dispatch, inspect the grid ID in the operation error before trying again. A move may already have taken place. A replacement changes the binding only after the node reports a catalogued station save.
