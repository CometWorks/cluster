# Lobby anchor administration

A cluster has one lobby anchor. Its durable identity is a station grid; the unit or partition that holds it and its serving node can change. Open **Cluster → Partitions → Lobby** to make an existing grid, ship or station, the lobby or to upload a Space Engineers grid blueprint. Either way the station ends alone in a dedicated unit (in a world of units) or a dedicated partition, in lobby mode, at a position the administrator gives or the cluster chooses. The cluster owns the anchor and its save. Quasar can disconnect after submitting the operation. Once partitions are gone (SE-2946), Quasar shows the lobby under **Cluster → Units → Lobby**.

## Wire contract

Gateway advertises `lobbyAnchor=v1` for lobby administration, `lobbyMove=v1` for relocation, `lobbyPartition=v1` for dedicated lobby partitions with an optional position, `lobbySpawn=v1` for the [guest landing](#guest-landing) report and `lobbyUnit=v1` for a station that is a grid of a unit. With `lobbyUnit=v1` the anchor carries `unit`, the unit that holds the station (`partition` is then 0), and the units list marks that unit `lobby: true`. The routes and request bodies are the same for both kinds of station. Quasar exposes the same reads and writes under `/api/v1/clusters/{uniqueName}`. Gateway routes below are relative to `/admin/v1`.

| Method and path | Purpose |
| --- | --- |
| `GET /lobby` | Read the configured station, revision, latest known unit or partition and ownership state. Revision zero denotes an unconfigured lobby. |
| `PUT /lobby` | Place an existing grid or an uploaded blueprint alone in a dedicated lobby unit or partition and bind it. |
| `GET /lobby/site` | Preview the site an automatic placement would choose now (query scope). |

The write uses manage scope, the existing operation envelope, an `Idempotency-Key` and the observed `expectedRevision`. Reads use query scope. A stale edit requires a refresh. The existing-grid request names only the grid ID; the Gateway finds the node and the unit or partition that hold it. The create request supplies the XML of a Space Engineers `bp.sbc` file. Both take an optional remote world position in meters; without one the cluster chooses the site. Validate the file size, XML, definitions and world placement before activation. An unsuccessful replacement keeps the previous binding. A successful replacement changes which station serves as the lobby and preserves the former station.

The server resolves the current owner. Browsing never creates or moves a station. After an uncertain move or creation, the Gateway looks for the same grid ID and waits for confirmation. UI/API clients display the operation outcome separately from the latest observed availability of the grid. Existing clusters and older Gateway versions retain their normal partition controls.

### Lobby mode

The unit or partition that holds a dedicated lobby station (`anchor.dedicated: true`) runs in lobby mode. `GET /units` marks the lobby unit `lobby: true`, `GET /partitions` the lobby partition. The station is the only grid of its unit, or the partition's only member, when the binding is confirmed.

For a lobby unit (`lobbyUnit=v1`):

- **Online.** Unit placement pins the lobby unit to the node that simulates it, so it never unloads it and never moves it for players or for load. When that node stops serving, retires or becomes a spare, the pin moves to the first other serving node by name and placement hands the unit over there. A manual test pin (`/registry/units/pin`) still wins. The Gateway's lobby worker also loads the lobby unit on its pin node whenever it finds it offline, with or without `unit.placement`, except while the cluster stops.
- **Follows the station.** A ship that docks to the station merges their units, and undocking splits them again. Every 10 seconds the Gateway asks the node simulating the lobby unit where the station is, and lobby mode moves to the unit that holds it. The binding and its revision stay. The Gateway also finds the station's unit after a world was converted into units.
- **Guests** join the node that simulates the lobby unit. While the unit is being handed over to another node, the lobby is not ready and joins wait.

For a lobby partition:

- **Offline and wake.** The lobby partition stays online when it is idle, so guests always find a serving station. Every heartbeat answer names it, and the node that owns it does not try to take it offline; the Gateway refuses its offer anyway, for a node that does not know it yet. A node rotation's refused offer is released unowned and recovered on another node. A cluster stop still takes it offline with everything else; the Gateway then requests its load as soon as a node can take it, and again whenever it finds the lobby partition offline.
- **Balancing.** Balance migration leaves the lobby partition on its node, so guests are not switched between nodes for load. A heavy node that is being evacuated, node rotation, scale-in and failure recovery still move it.
- **Visitors.** Ships and characters that come within the merge distance join the lobby partition as they would any other, since physics and replication need them in one partition, and split off again when they leave. Co-location across nodes is unchanged. The lobby safe zone, not the partition, keeps departed players out.
- **Split and merge.** A lone single-grid station has nothing to split. The registry follows the station through any split, merge or member transfer, and lobby mode follows the partition that holds it.

A station adopted in place before `lobbyPartition=v1` reads `dedicated: false`: its partition keeps ordinary rules and no `lobby` flag until the lobby is set again.

Unit placement does not ask before unloading a unit, and the Registry does not yet refuse an unload of the lobby unit. An administrator's direct `/registry/units/unload` of it takes the lobby offline until the lobby worker loads it again, a few seconds later.

### Replacing the lobby

A successful replacement binds the new station and leaves the former one where it stands. Its unit or partition loses lobby mode and becomes ordinary, so it can go offline when idle. The lobby safe zone moves to the new station. Delete or reuse the former station with the normal tools.

### Safe zone and player entry

A dedicated lobby unit or partition stays online (see [Lobby mode](#lobby-mode)). `state: "offline"` means the station is saved and currently has no serving node, for example during a cluster stop or before the Gateway reloads it. A station adopted in place before `lobbyPartition=v1` still follows ordinary offlining and wake rules until the lobby is set again. Reading the binding never wakes it.

The World Authority creates one native admin safe zone centered on the bound station. Its initial shape is a sphere with the native maximum radius of 500 m. Place the arrival and departure pads within this sphere. Parts of a larger blueprint can extend beyond the protected area. The zone is enabled, permits players and grids to enter by default, and protects the station from damage and building actions. Administrators can adjust the zone in the standard safe-zone controls. The zone and its travel records replicate to regular nodes and survive the station going offline. Moving the bound station centers its zone at the new location and preserves its settings and travel records. Binding a different station centers the same zone on that station. The zone follows the station, so it is the same for a unit or a partition station.

MagnetarMod reports successful travel on the local server via message `0x4D47545000000001`. Load a MagnetarMod build with the player teleporter and completion event in the cluster world. A trip from a pad inside the zone to a pad outside marks the player as departed. A completed inbound trip restores entry. Walking, flying, reconnecting, starting a countdown, and travel between two pads on the same side preserve that state. A departed non-admin flying back on foot or aboard a ship encounters the native safe-zone push. A ship carrying a departed player is pushed as a unit. A departed rider in a seat attached to a station is released so the zone can push the character. Players with the cluster Admin role can fly in. Where players spawn is described in [Respawn rules](#respawn-rules).

An unlinked Magnetar Player Teleporter on the bound station defaults to **leave and respawn**. Give approved players access to the powered pad and keep it out of both in-game links and `TeleporterRoutes.xml` routes. Boarding starts a ten-second countdown that warns of character death. Stepping off before the countdown ends cancels. Once the World Authority confirms the departure, the server kills the original character and opens the native respawn picker. Death handles inventory and the body as usual. A configured pad still follows its route, including when its destination is unavailable. The fallback requires both the updated cluster plugins and the updated MagnetarMod.

Deploy the updated cluster plugins and MagnetarMod across the cluster before making links in game. As a cluster admin, look at the source pad within 12 m and type `!teleporter list`. The list shows available pads on other grids loaded on the same node, ordered by distance. Close it and, still looking at the source, type `!teleporter link <number>` using a number from that page. The World Authority saves both directions together. Look at either pad and type `!teleporter unlink` to remove both directions. Existing XML routes remain available for manual configuration. An edit during boarding cancels the trip if it changes the player's destination or switches the pad to or from respawn.

### Going to the lobby

Administrators type `!lobby` to go to the guest landing at the lobby station's working respawn block. The command works on any regular node. A node serving the station places the character there at once. Any other node reads the landing from the Gateway (`GET /registry/lobby-landing`, the owner's latest report). It then moves the character there with a teleport intent, so the character transfers to the station's owner. A seated administrator leaves the seat first. The command answers that the lobby is not ready while there is no bound station on a serving node with a working respawn block. It requires the Admin promote level, which the lobby safe zone also exempts from its push. It records no trip.

### Players waiting for whitelist authorization

A serving station with an enabled lobby zone and a [landing](#guest-landing) admits guests automatically. They can walk, use blocks and chat inside the zone. A guest who crosses the boundary returns to the lobby, including a rider who leaves aboard a grid. Teleporter departures and normal respawn destinations are locked until the Gateway receives an access grant. When a guest has a body, the Gateway asks the node that holds it to check that the body lives, including a pilot in a cockpit. A confirmed body rejoins on its node and can then move to the lobby. If the node confirms the body is gone, the guest joins the station owner. A changed body, owner or report requires a fresh check.

Where the body is depends on the world:

- **Character unit row** (SE-2940, every world of units). The row names the body: the Gateway asks the node that holds a body alone, or the node that simulates the unit the body is aboard. That node checks the body only while it simulates that unit at the row's unit epoch with no handover. A dead player has no body to check and joins the lobby at once. While the body moves with its unit, is moved alone or is loaded from its save, the join waits. A body that no serving node holds and that has no save is gone, and the guest joins the lobby.
- **Character home** (a partition world without a row). The Gateway asks the current owner of the home's partition. While the partition is loading or moving, the join waits. With partitions off (`partitions.enabled` false) a character home or partition placement left from before names nothing and is ignored.

Update the Gateway and game nodes together. When MagnetarMod pads are installed, the node checks that the mod supports the server-side departure veto. A missing station, incompatible node or unavailable character owner leaves the join waiting at the Gateway. The access policy's `kickDelaySeconds` sets the timeout. The Gateway rechecks lobby readiness and authorization during the wait.

### Guest landing

Guests (players waiting for whitelist approval) land at a **working respawn block on the lobby station**: a medical room, cryo chamber, survival kit or any block with a respawn component. There is no other landing. Without a working respawn block the lobby is not ready, and guests wait as for any other lobby that is not ready (see [Players waiting for whitelist authorization](#players-waiting-for-whitelist-authorization)).

To choose the block:

| Working respawn blocks | Marked `[lobby-spawn]` | Block used | `selection` |
| --- | --- | --- | --- |
| None | — | None: no landing, guests wait | `none` |
| One | Any | That block | `only` |
| Several | Exactly one | The marked block | `marker` |
| Several | None | The lowest entity ID, with a warning | `default` |
| Several | Several | The lowest entity ID among the marked ones, with a warning | `default` |

**Marking the primary spawn point.** Put a line `[lobby-spawn]` in the block's Custom Data. Case and surrounding whitespace do not matter, and the line can sit among other text. Only working blocks count: a marked block that is unpowered, damaged or turned off is ignored, with a warning. Ownership, share settings and factions do not matter. The block can belong to anyone, and the guest neither joins its owner's faction nor takes it over.

**Where exactly.** The guest spawns at the block's vanilla spawn point (`GetSpawnPosition()`), facing the block's spawn orientation. The landing is moved to the nearest clear spot within the lobby safe zone. A cryo chamber is a landing point only: guests are not seated in it.

**Live updates.** The node that simulates the lobby unit, or owns the lobby partition, watches the station's respawn blocks: Custom Data, custom names, working state (power, damage, on/off) and blocks being built or removed. It re-evaluates the choice only when one of these changes. It reports the result to the Gateway with every liveness heartbeat (about once per second), and `GET /lobby` shows it as `spawn`. The node drops its watch when the lobby moves, is replaced, or its unit or partition is handed over or closed. The next owner then starts its own.

**Warnings.** Setting the lobby never fails because of its landing. The operation result and the status carry a warning instead:

| Situation | `warning` |
| --- | --- |
| No working respawn block | `The lobby station has no working respawn block (medical room, cryo chamber or survival kit). Guests wait until one is working.` |
| Several, none marked | `The lobby station has N working respawn blocks and none is marked. Mark the primary spawn point with [lobby-spawn] in its Custom Data; otherwise <block> is used.` |
| Several marked | `N working respawn blocks are marked [lobby-spawn]. Keep the marker on one; until then <block> is used.` |
| A marked block is not working | `Marked spawn point <block> is not working (<fault>).`, followed by ` <block> is used instead.` when another block is used |

`<block>` reads `"Custom name" (BlockType, entityId)`, for example `"Medical Room 2" (MedicalRoom/LargeMedicalRoom, 1234)`. `<fault>` is `damaged`, `off` or `unpowered`. Several warnings are joined with a space.

### Respawn rules

| Player | First join, reconnect | Death (any cause, including `/suicide`) |
| --- | --- | --- |
| Guest (not approved) | A living saved body is reclaimed. Otherwise the guest spawns at the landing at once, with no respawn screen. | Spawns at the landing at once. There is no respawn screen and no vanilla automatic respawn, whatever the world's `StartInRespawnScreen` and `EnableAutorespawn` settings. |
| Approved (whitelisted) | Vanilla: the living body is reclaimed, otherwise the respawn screen or automatic respawn, as the world settings say | Vanilla: respawn screen or automatic respawn, as the world settings say |

The bound lobby grid's respawn blocks are reserved for guest landings. They are excluded from the normal picker and automatic respawn as soon as the player is approved. The server refuses stale picker selections for the lobby. Using the unlinked lobby pad always opens the picker, even with automatic respawn enabled.

How the guest path works on the node:

- A guest's native respawn request is held until the player and the client replication endpoint are ready. The node first tries vanilla's living-body reclaim. If the guest needs a new body, it uses the lobby landing, gives the client the surrounding entities and closes any open respawn screen. A request received during loading is answered when loading finishes. Detaching or approving the guest clears the pending request.
- A request from a medical screen can trigger the same lobby spawn. The guest cannot choose another destination. The normal respawn screen and vanilla automatic respawn stay suppressed for guests.
- With no landing, a dead guest stays dead with the death camera and no respawn screen until a respawn block works again. The lobby status warning says why.
- **Approval mid-session.** The Gateway's grant re-attaches the session without the guest binding. The node then drops the player from the guest path at once: they are not teleported or force-spawned afterwards, and their next death follows vanilla. A player approved while dead never received a respawn screen, so the node tells their client that its respawn failed (vanilla `OnRespawnRequestFailure`). The client asks again, and vanilla answers as the world settings say. Between the grant and the node receiving the new binding (one Gateway-to-node round trip) the guest path can still act once.
- **What a death leaves.** Vanilla leaves the dead body and, if the character carried anything, a backpack with its inventory (for a guest, normally the starting tools). Both stay inside the lobby safe zone and despawn on vanilla's timers (`BackpackDespawnTimer`, character removal). Vanilla records the identity's last death position and, for a death in a cryo chamber, a dead-in-cryo entry the client clears. No cluster respawn point is created; the cluster's respawn registry holds respawn blocks and ships, not bodies. Nothing needs cleaning up.

#### Manual test plan (not covered by self-tests)

Run each case with the world settings `StartInRespawnScreen` and `EnableAutorespawn` both off, then each on.

1. **Guest first join.** With a lobby holding one medical room, a non-whitelisted player joins. They appear at the medical room's spawn point without a respawn screen.
2. **Guest death.** The guest dies from damage, then runs `/suicide`. Each time they reappear at the landing within about a second, with no respawn screen and no other respawn choice.
3. **Guest death without landing.** Turn the medical room off and kill the guest. They stay dead, with no screen, and `GET /lobby` warns. Turn the medical room on and they spawn at it.
4. **Marker.** Add a second medical room. The status shows `default` with the lowest entity ID and the warning. Mark the other room `[lobby-spawn]`: the status switches to `marker` within a heartbeat, and the next guest death lands there. Unpower it: the status falls back and warns that the marked block is not working.
5. **Ownership.** Give the respawn block to another player's faction with share set to none. Guests still land there and their faction stays unchanged.
6. **Approval of a live guest.** Approve the guest while alive. They are not moved again, can leave the zone, and their next death shows the vanilla respawn screen, or respawns automatically with `EnableAutorespawn`.
7. **Approval of a dead guest.** Approve a guest while dead in a lobby without landing. The vanilla respawn screen appears, or the automatic respawn runs, at once.
8. **Approved player.** A whitelisted player reconnects into their living body. After dying they get the vanilla respawn screen, or an automatic respawn with `EnableAutorespawn`.
9. **Unlinked lobby pad.** Board as an approved player. Step off before zero and verify the character lives. Reboard and stay until departure is confirmed. Verify the picker opens with or without automatic respawn, excludes the lobby station, and still offers ordinary destinations. Repeat as a guest and verify the pad refuses travel.
10. **Linked pad.** Link the lobby pad to a second pad. Verify normal travel and then disable the destination. Verify the pad refuses the trip without killing the traveler.
11. **In-game setup.** With pads on different grids, list and link them as a cluster admin. Verify travel in both directions, including after a cluster restart. Try selecting a number while looking at a different source. Unlink from the destination and verify both directions are removed. During a linked lobby countdown, unlink the pad and verify the character lives. As a regular player, verify the commands refuse access.

### DTOs and limits

| Station source | Fields in the `PUT /lobby` request |
| --- | --- |
| Existing grid, ship or station | `expectedRevision`, `gridId`, optionally `position` |
| Upload grid blueprint | `expectedRevision`, `blueprintXml` (one UTF-8 `bp.sbc` up to 1 MiB), optionally `position` |

For example, `{"expectedRevision":1,"gridId":12345}` makes grid 12345 the lobby at a site the cluster chooses, and `{"expectedRevision":1,"gridId":12345,"position":{"x":20000000,"y":0,"z":-100}}` places it at that position. Coordinates are finite world meters. The station keeps its grid ID, blocks and orientation.

Older forms: `{expectedRevision, partition, gridId, position}` (`lobbyMove=v1`) is still accepted, and the Gateway ignores `partition`. Adopting a station in place (`partition` without `position`) is refused with `invalid_lobby`.

The read response uses the admin envelope with `revision`, nullable `anchor` (gridId, partition, name, position, the optional moveRevision of its last relocation, `dedicated` and, with `lobbyUnit=v1`, `unit`), nullable `owner`, `state` and nullable `spawn`. For a unit station, `owner` is the node that simulates the unit and `state` is `assigned`, `offline` (the unit is offline) or `unavailable` (its owner is lost or out of lease). Query responses include `pendingOperation` during a change. The CLI forms are `lobby`, `lobby-site` and `lobby-set <JSON file>`.

### Finding the grid

The request carries only the grid ID. The Gateway asks every serving regular node whether it owns that grid. For a grid of a unit, the node that simulates the unit answers with the unit and its unit epoch, and the Gateway accepts it when the unit's row names that node at that epoch with no handover or unload pending. For a partition member, it accepts the node the registry also records as the owner of that partition generation.

- Online: the owning unit or partition must be stable. While it is being handed over, claimed or taken offline, or while the grid waits for its unit (just created or split off), the Gateway retries every 2 seconds for up to 5 minutes, then fails with `owner_unavailable`.
- Offline: a grid among the members of an offline partition, or a grid of an offline unit, fails with `grid_offline`, which names the partition or unit. Bring it online (for example by visiting it) and try again. The Registry keeps no grid list of a unit, so it knows the unit named after the grid (a unit takes the lowest ID of its grids), the lobby station's own unit and any unit with a respawn block on the grid. For any other grid of an offline unit the message of `grid_not_found` says to load that unit first.
- Unknown: when every live partition and every online unit has a serving owner and none holds the grid, the operation fails with `grid_not_found`. While a partition is recovering, a unit is being handed over or a node does not answer, the Gateway keeps looking until the timeout.

### Ship to station conversion

The owning node converts a ship on the game thread immediately before the teleport, after every check passes, so a refused move leaves the ship unchanged. It zeroes the linear and angular velocity, then raises vanilla `MyCubeGrid.ConvertToStatic`, which converts only a grid at rest. The broadcast event converts the grid on the server and every client. It also sets `IsUnsupportedStation`, which keeps the grid static without voxel support until a player converts it back. The operation result reports `converted: "true"`.

The move checks are the same for ships and stations. The grid must be alone in its physical group, so undock connectors, unlock landing gear, and detach rotor, piston and hinge subgrids first. No player may be seated on it, no living character may be within 250 m of its bounds, and every block must fit within 1 km of the grid origin.

### Placement site

For an explicit position, the Gateway checks known live and offline partition bounds: the pivot needs more than 101 km of clearance, allowing 1 km for the station and 100 km of separation. The node checks world bounds, local collisions with the station's exact bounds and installed block definitions.

Without a position the cluster chooses the site deterministically:

1. The Gateway collects the spheres of every live partition (from each serving node), every offline partition and every unit: the place its owner measured within the last 10 seconds, or the parked sphere of an offline unit. If a partition or an online unit is unaccounted for, it refuses with `lobby_site_unavailable`.
2. It walks a fixed list of candidates: the world origin, then the 6 axis, 12 edge and 8 corner directions at 150 km, 300 km, 600 km and so on, doubling to 307,200 km. Candidates are rounded to whole metres. It keeps those with more than 101 km of clearance from every partition, nearest first, up to 32.
3. The list is persisted with the operation before dispatch. The node takes the first candidate whose 1 km cube is inside the world boundary and holds no world entity, such as an asteroid, a planet or a grid outside every partition.

The same partition and unit geometry gives the same list. The candidate cube does not depend on the grid, so `GET /lobby/site`, which probes the same list on a serving node, previews the site a write would choose while the world is unchanged. Retries of the same idempotency key replay the same operation, and a lost reply is matched against the persisted list, so a retry never places the station twice.

The Gateway dispatches placement once per operation. For a partition station, the node reports the station ready only after the membership pass has split it into its own partition and that partition has a cataloged save.

A station the node creates from a blueprint is added to the world as every new grid is, and the node's unit pass (SE-2939) makes it a unit of its own within `unit.lifecycleMs`. Until then the node answers that the station waits for its unit. With partitions off, a grid outside every unit that a lobby request finds, for example a station an older node build created, is handed to the unit pass the same way. Nothing of the lobby lives outside the units then.

For a unit station, the node reports it ready once it simulates the unit with no handover in progress and the station is the only grid of its unit. Its reply carries the stamp it took when it placed the station. The Gateway accepts the reply once the unit's newest save in the Registry is newer than that stamp, so a restart brings the station back at its new site. Nothing forces that save: the node's next periodic unit save writes it, within `unit.saveSeconds` (120 s by default) of the move. With `unit.saveSeconds` set to 0 a unit station is never confirmed. In a world converted into units (unit format 1), a station a node placed into a partition is made a unit of its own, owned by that node (`/registry/units/create`). Only a node without the unit pass (`unit.lifecycle` off, or a build before SE-2945) reports one in a partition.

If confirmation expires after dispatch, inspect the grid ID in the operation error before trying again. A move may already have taken place.

### Operation results and errors

A successful operation's `result` carries `gridId`, `partition` (the lobby partition, 0 for a unit station), `unit` (the lobby unit with `lobbyUnit=v1`, 0 for a partition station), `revision`, `x`, `y` and `z` (the final position, invariant round-trip strings) and `converted`. With `lobbySpawn=v1` nodes it also carries the [guest landing](#guest-landing) at the time of placement: `spawnSelection`, `spawnCandidates`, `spawnMarked`, and when present `spawnBlockId`, `spawnBlockName`, `spawnBlockType` and `spawnWarning`. `LobbySpawn.FromOperationResult` reads them back.

| Code | Meaning |
| --- | --- |
| `invalid_lobby` (HTTP 400) | The request is malformed, including in-place adoption |
| `revision_mismatch`, `lobby_busy`, `cluster_stopping`, `node_unavailable` | As before |
| `grid_not_found` | No serving node or offline partition holds the grid |
| `grid_offline` | The grid is in an offline partition or unit, which the message names |
| `owner_unavailable` | The grid's owner was not reachable and stable before the timeout |
| `node_outdated` | A game node predates `lobbyPartition=v1`. Update the game nodes with the Gateway |
| `lobby_site_unavailable` | The explicit position lacks clearance, or no automatic candidate clears every partition |
| `lobby_move_refused`, `lobby_creation_refused` | The node refused. The message gives the reason |
| `placement_unconfirmed` | Dispatched but not confirmed. Inspect the grid first |
