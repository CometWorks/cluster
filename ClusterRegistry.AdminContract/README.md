# Cluster Gateway admin contract

Implementation-free DTOs for the versioned Cluster Gateway admin API. Gateway,
Quasar, `Quasar.Host`, and the packaged CLI consume this package instead of
referencing Registry implementation types.

The URL prefix and current wire version are exposed by `AdminProtocol`.

Package `0.23.0` adds the optional `RollStatus.StandbyRevision` on HTTP wire v1.

Package `0.11.0` adds `PlayerModerationContract.cs`: cluster promotion state with
per-player revisions, compare-and-set role updates, and Gateway admission kick
cooldown observation/clearing. Operations advertise `playerModeration: v1` and
retain HTTP wire v1. See `Docs/Gateway/AdminAPI.md` for ownership and persistence.

Package `0.10.0` adds leased, revisioned, incarnation-bound rotation publications and
client diagnostic DTOs. HTTP wire v1 is retained; the game mod-network codec uses
protocol 4. See `Docs/Gateway/ClientDiagnostics.md`.

Package `0.2.0` adds the recovery-readiness DTOs. This is an additive extension
of wire protocol v1: existing health, status, and plan consumers remain valid.

Package `0.9.0` added capability-gated offline partition, compensation cost,
prediction and cache DTOs (`offlinePartitions=v1`); SE-2946 removed them again (see below).

Contract 0.12.0 adds `PlayerAccessPolicy`, `PlayerAccessGrant` and
`PlayerAccessStatus` for `PUT /admin/v1/players/access`. Wire v1 is unchanged;
consumers must check the operation capability before enabling the feature.
Policies carry short-lived Discord decisions, never OAuth or bot credentials.

Package `0.13.0` adds `LobbyContract.cs` and capability `lobbyAnchor=v1` for reading the lobby and adopting or creating its station. Gateways advertising the additional `lobbyMove=v1` capability also accept a grid ID, partition and position together to relocate that station.

Package `0.14.0` adds `RollContract.cs`, the optional `Revision` of a managed `NodePlan` and capability `roll=v1`:
`GET /admin/v1/roll`, `POST /admin/v1/roll` and `POST /admin/v1/roll/abort` start, follow and stop an online roll onto
a candidate revision (SE-2095). See `Docs/Gateway/ManagedDeployment.md` "Roll".

Package `0.15.0` adds the optional whitelist kick delay in seconds. Gateways advertise `playerAccessGrace=v1` for the delay and `playerAccessLobby=v1` for restricted lobby admission.

Package `0.16.0` adds capability `lobbyPartition=v1`: `LobbyUpdate` selects an existing grid by `GridId` alone (a ship is
converted to a station) or a blueprint, `Position` becomes optional for both, and the station ends alone in a dedicated
lobby partition. `LobbyAnchor.Dedicated`, `PartitionSummary.Lobby` and `LobbySite` (`GET /admin/v1/lobby/site`) are
new. Adopting a station in place is rejected; the `lobbyMove=v1` form is still accepted and its partition ignored.
See `Docs/Gateway/Lobby.md`.

Package `0.17.0` adds capability `lobbySpawn=v1`: `LobbySpawn` and `LobbySpawnBlock`, the optional
`LobbyStatus.Spawn`, and `spawn*` keys in the `PUT /admin/v1/lobby` operation result (`LobbySpawn.WriteTo` and
`LobbySpawn.FromOperationResult`). Guests land at a working respawn block on the lobby station; an administrator marks
the primary one with `[lobby-spawn]` in its Custom Data. See `Docs/Gateway/Lobby.md` "Guest landing".

Package `0.18.0` adds `RollState.RolledBack` and `RollState.Confirmed`, `RollStatus.Back` and `RollStatus.From`, and
capability `rollBack=v1`: `POST /admin/v1/roll/rollback` rolls a recorded round back, `POST /admin/v1/roll/confirm`
makes the rolled candidate the deployment's revision (SE-2097).

Package `0.19.0` adds capability `partitionAt=v1`: `PartitionAtPosition` for `GET /admin/v1/partitions/at?x=&y=&z=`,
the occupant whose neighborhood holds a world position, or the nearest one, with its node, the distance, and whether
the occupancy it searched is complete. Since SE-2946 the occupant is always a unit. See `Docs/Gateway/AdminAPI.md`
"Partition at a position".

Package `0.20.0` adds capability `steamLogon=v1`: `SteamLogonStatus`, `SteamLogonMode` and `SteamLogonState`, and the
optional `ClusterStatus.SteamLogon`, the Gateway's Steam GameServer logon (token or anonymous, connecting, connected or
failed with the last EResult, whether Steam retries, the server SteamID and when the state changed). The login token is
never part of it. `GET /admin/v1/status` adds the reason code `steamLogonFailed`. See `Docs/Gateway/AdminAPI.md`
"Steam logon".

Package `0.21.0` adds capability `units=v1`: `UnitSummary`, `UnitDetails`, `UnitAtPosition`, `UnitCounts`,
`UnitState`, `UnitPlaceView` and `UnitSaveStamp` for `GET /admin/v1/units`, `/units/{unit}` and `/units/at`, the
optional `ClusterCounts.Units`, `OperatorNode.Units`, `PartitionAtPosition.Unit`, and `ClientSummary.Character`/`CarrierUnit`. Capability
`lobbyUnit=v1` adds `LobbyAnchor.Unit`, the unit that holds a dedicated lobby station. See `Docs/Gateway/AdminAPI.md`
"Units" and `Docs/Gateway/Lobby.md`. Capability `characterReset=v1` adds `POST /admin/v1/characters/{client}/reset`.


Package `0.22.0` (SE-2946) deletes the partition code: the cluster runs on units only. The offline partition DTOs
(`OfflinePartitionCatalog`, `OfflinePartitionSummary`, `OfflinePartitionDetails`, `OfflinePrediction`, the cache and
compensation result types) and the capability `offlinePartitions=v1` are gone with their routes; `OfflineContract.cs`
keeps `OfflineGroupSummary` and `OfflineObservation` for `PartitionSummary.ProfileGroups`. The types and fields that
older consumers such as Quasar still read keep their shape and answer empty values:

- `GET /admin/v1/partitions` answers an empty `PartitionSummary[]`;
- `ClusterCounts.Partitions`, `Saves`, `Handovers` and `IncompleteHandovers`, `NodeStatus.QuarantinedPartitions`,
  `SnapshotSummary.Partitions`, `OperatorNode.Partitions` and `NodeHistoryEntry.PartitionsAtStop` are always 0;
- `RecoveryReadiness.MaxPartitionSaveAgeSeconds` is null and `RecoveryReadiness.PartitionSaves` is empty;
- `ClientSummary.Partition` and `PartitionAtPosition.Partition` are 0 or null.

Removing public types breaks the build of a consumer that still names them, so the package version moves from
`0.21.0` to `0.22.0`. The HTTP wire stays at protocol version 1: the removed routes and fields were behind the
`offlinePartitions=v1` capability, which a Gateway no longer advertises, and a consumer that checks capabilities
before it calls a route (the rule since package `0.9.0`) sees no change on the wire.
