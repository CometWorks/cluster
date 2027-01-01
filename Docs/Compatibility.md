# Compatibility contract

An online roll-out replaces the nodes and the World Authority one at a time (SE-2093), so two builds
run in one cluster for a while: an old node flips a unit to a new one, a new World Authority
answers old nodes, one build loads a save the other wrote. That is safe only when the two builds are
compatible both ways. This document says how a build declares what it is compatible with, how that is
enforced, and how to change a format without losing the online roll.

## Surfaces

A surface is anything one build writes and another reads: a wire message, a file format, a stored
record. Each has a small integer version. `Shared/Cluster/Compatibility.cs` lists them with the version
this build writes and the range it reads:

| Surface | What it covers |
|---|---|
| `registry-api` | the JSON calls of a node on the registry: join, heartbeat and the rest |
| `node-link` | the Gateway to node link: its connect key and the `NodeLinkMessage` kinds |
| `node-control` | the node control routes the Gateway and peer nodes call: unit flips, ghost feeds and shadows, adopt |
| `handover-capture` | the partition handover capture frame; nothing writes it since SE-2946, the surface stays in the contract |
| `handover-client` | the client state carried with a character (`ClientHandoverCodec`), and the formula of the network ids in it (`StableNetworkIds`): both nodes calculate them, so a change of the formula is a new version |
| `handover-plugins` | plugin states carried by a partition handover (`PluginHandoverService`); nothing carries them since SE-2946 |
| `partition-save` | the save container (`PartitionSaveFile`): unit saves, shadow states and the World Authority's global save use it |
| `partition-delta` | the delta body of a partition snapshot; nothing writes or reads it since SE-2946, the surface stays in the contract |
| `global-state` | the global state envelope and the payloads of the cluster's own subsystems and commands |
| `global-brotli` | Reader for Brotli-compressed global snapshots and broadcasts (writes 0, never refuses a peer) |
| `global-journal` | the global command journal entries the Gateway holds |
| `global-save` | the World Authority's global save (`GlobalSaveFile`) |
| `voxel-journal` | voxel journal entries and batches |
| `registry-store` | the registry's files, which the next Gateway build reads |
| `plugin-bus` | plugin bus requests and messages (`PluginProtocol.cs`) |
| `global-freeze` | no format but a behavior, `Writes` 0: a node that reads 1 holds its World Authority commands through a swap's freeze ([WorldAuthoritySwap.md](Gateway/WorldAuthoritySwap.md)); the Gateway refuses a swap while a node without it runs |
| `maintenance-pause` | Behavior with `Writes` 0. A reader of 1 can acknowledge a [simulation pause](Gateway/Maintenance.md) from the game thread. Planned swaps require it. |
| `gateway-swap` | a behavior, `Writes` 0: a node that reads 1 keeps its World Authority commands while the Gateway process is replaced, and sends the unanswered ones again to the new one ([GatewaySwap.md](Gateway/GatewaySwap.md)); the Gateway refuses a Gateway swap while a node without it runs |
| `relay-ipc` | `Writes` 0: the IPC between the Gateway and gateway-rs. An online roll keeps the relays on their old build until the next start, so a Gateway swap is refused onto a build that cannot read the version the running relays speak. Change it together with `RelayIpcServer.Version` |

The game's own serialization inside a save or a flip (object builders, the replication type
table) is not a surface here. It belongs to the game and Magnetar build, which must be identical on
every node and is checked at admission already (`BinaryVersion`, `ReplicationTypeTableHash`).

## The rule

Builds A and B may run together when, on every surface, the version A writes is inside the range B
reads, and the version B writes is inside the range A reads. A surface one side does not know is fine
only while the other side writes nothing on it (`Writes` 0).

`Compatibility.Mismatch` implements the rule and returns the first surface that breaks it.

The Gateway compresses large global snapshots and broadcasts for local and remote nodes
that advertise the `global-brotli` reader. Older builds receive plain JSON.

## Where it is enforced

- **At admission.** A node or World Authority sends its contract in the join request
  (`Compatibility`). The Gateway refuses the join with 409 `Node admission rejected: compatibility:
  <surface>: ...` when the rule does not hold against its own build, and when the request carries no
  contract at all. A 409 is terminal for the node. A candidate that the Gateway's build cannot
  run next to never gets a unit.
- **When a Gateway starts.** The registry keeps the contract each node joined with. A Gateway that starts
  over nodes with a live lease (an update of the Gateway by quick reconnect, SE-2104) checks them with the
  same rule and refuses to start when one does not match: `This Gateway build cannot take over the running
  nodes: ...`. Registrations left by a full stop have no live lease and are not checked. A Gateway swap checks the
  new build's contract against this Gateway and every live node before it starts, so a refusal changes nothing.
- **In the release package.** `ClusterRegistry --compatibility` prints the contract as JSON, and
  `Build/release.sh` writes it into `cli/deployment-capabilities.json` as `compatibility`. The deploy
  tooling compares the packages of the running and the candidate release with the same rule before it
  offers an online roll.
- **On the bench.** `Test/mixed_bench.py --old A --new B` first compares the two contracts, then runs
  both builds in one cluster. The contract says what the developers believe; the bench checks it. Only
  a pass of the whole bench allows an online roll.

## HTTP control version 2

The registry and node control APIs read versions 1 and 2 and write version 2.
Version 1 readers cannot recover client state from a request body. Upgrading
directly from a version 1 build requires a full stop. See the [node](Gateway/NodeAPI.md)
and [registry](Gateway/GatewayAPI.md) request formats.

## Changing a surface

Bump the surface's version in the pull request that changes what is written or how it is read. The
`node-admission` self test ties the contract to the constants it describes where there is one
(the plugin bus protocol).

A surface that nothing writes or reads any more stays in the list with its versions. Dropping it would make every
older build that still declares it a mismatch ("does not know the surface"), so it goes only once no such build can be
in the cluster, the same as raising `ReadsFrom`.

A change that old builds can read anyway (a new optional JSON field that old readers ignore, a new
trailing section an old reader skips) needs no bump. Check that the old reader really ignores it: an
unknown `NodeLinkMessage` kind disconnects the link, an unknown global state kind forces a resync, and
`Enum.Parse` on a new enum name throws.

A change that old builds cannot read takes two releases:

1. **The reader.** The new build reads both versions and still writes the old one: `ReadsTo` goes up,
   `Writes` stays. This release is compatible with the previous one in both directions and rolls
   online.
2. **The writer.** The next release starts to write the new version: `Writes` goes up. It is
   compatible with release 1, which already reads it, and rolls online from there. It can no longer run
   next to builds from before release 1.

Raising `ReadsFrom` (dropping support for an old version) follows the same thinking in reverse: only
once no build that still writes it can be in the cluster.

A new surface starts with `Writes` 0 in the release that adds the reader, and gets its first version in
the release that starts to write.

Doing both steps in one release is allowed. The contract then reports a mismatch with the previous
release, and that release is deployed with a full stop.

## Other plugins and mods

The same rule covers any server plugin or mod that takes part in a roll (Octahedron, Hangar, a world
mod). Each one that wants to roll online keeps a `compatibility.json` in its repository in the JSON
shape `ClusterRegistry --compatibility` prints:

```json
{"component": "octahedron", "version": "1.2.15",
 "surfaces": {"builds-book": {"writes": 6, "reads": [3, 6]}}}
```

Its surfaces are its own stored state, its config files, and the messages its nodes, its World
Authority part and its clients exchange. The deploy tooling compares the file at the running commit
with the file at the candidate commit. A component without the file declares nothing and is deployed
with a full stop. The Gateway does not see these contracts: plugins are compiled on the host, so the
check is the tooling's and the bench's (`--old-extra` / `--new-extra`).

## What the contract does not cover

- Client connections. A Gateway update by swap disconnects every client once; they reconnect
  ([GatewaySwap.md](Gateway/GatewaySwap.md)).
- Game, Magnetar and loader updates, and anything else admission already requires to be identical.
- Behavior. Two builds can read each other's data and still disagree about what to do with it. That is
  what the mixed-build bench and the soak after each roll step are for.
