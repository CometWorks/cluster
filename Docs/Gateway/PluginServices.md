# Plugin data services

The cluster runtime supplies Magnetar's `PluginSdk.Clustering.PluginCluster` provider.
Consumer API, limits and examples are maintained in Magnetar's
[SharedState.md](https://github.com/CometWorks/magnetar/blob/v2.4.2.1/skills/se-dev-plugin-sdk/SharedState.md).
The provider starts after Registry registration, dispatches on the game update thread,
and unregisters during runtime disposal. Managed readiness proves that the cluster
runtime and ordinary plugins share the same SDK provider instance.

Records use the existing Registry lock and store (registry.db, see StateDurability.md), independently of Quasar/Agent.
`POST /registry/plugins/v1` requires node credentials and an admitted physical
node/incarnation. Current record reads and CAS writes are authoritative. Successful
write replay is checked before requiring *new* ownership authority. Lifecycle replay
is checked before closed-node rejection, so a lost stop/restart acknowledgement can
be recovered. Lifecycle outcome, desired-slot change and closure share one store transaction.

Requests travel in a dedicated node-link `Plugin` frame (kind 8); the WA `Global`
channel remains separate. Gateway authenticates the source endpoint/incarnation,
resolves the destination fence and correlates replies. Runtime validates again over
Registry HTTP before enqueueing, then checks incarnation, cached ownership and a
monotonic deadline at game-thread dispatch on the next frame. The deadline is bounded
by the remaining node/owner lease and 250 ms from validation request start, which limits
how long a handler can act on a Registry answer its node's heartbeat has not caught up
with. A deadline missed in the queue, by a long frame, validates again (3 times at most)
and then answers `Fenced`. A message does not grant
exclusive ownership over external side effects: use fenced CAS for authoritative data.

Explicit managed restore changes the plugin store UUID, clears write/lifecycle replay
history and fences old ownership incarnations. Full-downtime binary rollback preserves
current plugin records. `plugins=plugin-records-v1` participates in the storage-format
compatibility gate alongside Registry and world data.

`ClusterRegistry/PluginProtocol.cs` is a verbatim copy of Magnetar's
`PluginSdk/Clustering/PluginProtocol.cs` for the coordinated release, allowing the game-independent Gateway to use
its DTO/store without loading the game-linked SDK. `PluginProtocol.sha256` pins those
bytes. Run `python3 Build/verify-plugin-protocol.py /path/to/magnetar` when refreshing;
release builds check the retained hash. Update both repositories together.

The built release records the compiled SDK's contract version (`pluginSdkContract`) and
its exact hash (`pluginSdkSha256`) in `cli/deployment-capabilities.json`. Quasar accepts a
frozen PluginSdk whose contract has the same major and an equal or higher minor, and
refuses a different binary when either side declares no contract.
This capability requires the coordinated Magnetar 2.4.2.1 release. Public v2.4.2.0 and
cluster v1.0.3 do not supply these services.

Runtime context reports the observed WA generation and the units this node simulates, and notifies plugins when
those observations change. The PluginSdk still names them partitions: a unit counts as an owned partition under its
unit id at its unit epoch (SE-2945), so `PartitionAcquired`/`PartitionLost` and `Partition` targets keep working for
plugins built before PluginSdk contract 1.5. PluginStats publishes ownership changes and current
ownership counts/generation without making those observations a substitute for Registry fences.

When the Registry closes a node (a rotation, a drain, a stop, a World Authority swap), the cluster plugin calls the
handlers of `PluginSdk.ServerControl.Terminating` once, with the kind `Shutdown`, right before the node takes its
final saves (SE-3353). Each handler runs on a thread of its own and may block to finish what it has to send: while a
regular node waits, the Gateway and the storage service are still there. The node reports itself Empty once the
handlers have returned or `drain.pluginStopSeconds` (10) have passed since the close, and then exits. The World
Authority's final save, its Empty report and a swap don't wait for them, only its exit does. In a stop of the whole
cluster the Gateway and the storage service can therefore end while a handler on the World Authority still runs. Don't
change the world in a handler: the final saves run beside it, so the change may be lost. A node ends with a plain
process exit, so `MySession.OnUnloading` and a plugin's `Dispose` are not called. A fenced node, a node whose Gateway
is gone and a crash end without `Terminating`.

Authenticated, correlated requests rejected by a changed ownership fence receive `Fenced`;
full dispatch queues return `Capacity`, and a disconnected destination returns `Unavailable`.
A full node link send queue is not a failure: requests and replies wait for room, up to the
request's timeout (SE-1853). Malformed or spoofed frames are discarded. A lost connection/reply
can still produce `Timeout`; callers must not assume an unsuccessful response proves that no side effect occurred.

The World Authority reports Serving only after its global checkpoint/ledger restore has
succeeded and the game session is ready. Fresh worlds validate the supplied checkpoint
instead. Registration alone never grants Serving or managed readiness.

A plugin's `RegisterOfflineBlocker` (`PluginOfflineService`, PluginSdk contract 1.1) and `RegisterGridHandover`
(`PluginHandoverService`, `IPluginGridHandover`) still accept registrations, but nothing asks them since the partitions
are gone (SE-2946): the offline blocker kept a partition online, and the grid handover carried a per-grid state through a
partition handover. Mapping them onto unit unloads and flips is SE-2945.

A plugin's global command (`ExecuteGlobalAsync`) is answered at once, so a World Authority crash can roll it back after
the answer. To act only on what a replacement WA would still know, run the reserved command after it, from a node or the WA:

```csharp
var reply = await client.ExecuteGlobalAsync("cluster.global-save", null, operationId, timeout);
```

`Success` means a recoverable global save (registered, held by a node besides the WA, as for the
[durable commands](StateDurability.md)) holds all the WA did before the command arrived, in any plugin. It needs no
registration and asks for that save; other commands don't wait for it. `Timeout` and the like say nothing: retry with the
same operation id, which keeps its place, because a new id waits for a newer save. A fenced WA and a WA whose saves fail
never answer. `Unsupported` is a cluster from before this command. A cluster with no global saves answers at once.

CLI-launched unmanaged clusters have no executor node plan. Plugin stop/restart requests
therefore return `Unavailable`; operators use the cluster CLI to stop/restart that fleet.

Current records and tombstones are limited to 512 keys per plugin (4096 globally).
Each namespace has a 1 MiB current-plus-replay payload budget; retained replay is
bounded to 32 outcomes/256 KiB per plugin and 128 outcomes/1 MiB globally. The global
current-plus-replay bound remains 8 MiB. Tombstones retain revisions to prevent stale
CAS/ABA; exhausting one namespace blocks its new keys, not another plugin's budget.
Legacy stores retain existing keys even when over a new limit; deletes/shrinks remain
possible, and globally full legacy stores require explicit data migration for new keys.
Gateway write-rate and journal guarantees are in [StateDurability.md](StateDurability.md).

The release-tag SDK documentation link becomes available after Magnetar is released.
For PR review use Magnetar #57 and the exact source pin in
`Build/pr-magnetar-sdk-revision.txt`; review commit pins are not installation instructions.
