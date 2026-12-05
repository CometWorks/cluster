# Relaying server mod messages between cluster processes (SE-1911)

`IMyUtilities.SendModMessage` calls the handlers registered with `RegisterMessageHandler` in the same process.
A cluster runs every mod in every process: the World Authority (WA) and each regular node. So a message a mod
sends on node-1 reaches its handlers on node-1 only, and the instances on node-2 and the WA never see it
(breakage class B5, broadcast scope). The relay is an opt-in prototype that also delivers such a message to the
handlers on the other processes. It is off by default and needs no change to the mod.

## Opting a mod in

Add the flag `relay-messages` to the mod's line in the admin placement file, `cluster-mod-placement.txt` in the
mods folder (Docs/ModCompat.md, "Overrides"). It can stand next to a verdict or alone:

```
1521905890 relay-messages
531659576 B everywhere relay-messages
```

Only the admin file takes the flag. The load record shows it as `relay=on` and `"relayMessages": true`.
Standalone servers ignore it.

## What is relayed

- **Covered:** `IMyUtilities.SendModMessage(id, payload)` sent by code of an opted-in mod, for an id that one of
  the opted-in mods has a handler for. On every other active process the message goes to the handlers of
  opted-in mods for that id, and to no other handler.
- **Not covered:** a message another mod sends to an opted-in mod's id (cross-mod API calls stay local, so an API
  call is not repeated on every node). The mod channel's own ids. `IMyMultiplayer.SendMessageToServer` called
  on the server. Server-to-client messages have their own flag, below.
- **Payloads:** `null`, `bool`, `char`, the integer types, `float`, `double`, `string`, `byte[]`, `Vector3D` and
  `object[]` of these, nested at most 8 deep, at most 16 384 characters once encoded. Anything else (a delegate,
  a dictionary, an entity, a mod's own class) cannot be copied to another process: the relay skips the message
  and logs `[ClusterPlugin] WARN mod_relay skip mod=<id> id=<message id> reason=unsupported: <type>` once per
  mod, id and reason. Local delivery is untouched. The sender never sees an exception from the relay.

## Semantics

- **Loop prevention.** A relayed message is handed to the handlers directly, not sent again. Anything those
  handlers send while they run stays on the receiving process, so a reply sent from a handler is not
  forwarded a second time.
- **Ordering.** Each opted-in mod has one ordered stream per target process (mod channel `relay:<mod id>`).
  Messages arrive in the order the mod sent them, across all its ids. The relay is queued before the local
  handlers run, so a message a handler sends in reply comes after the one it answers on every node.
- **Exactly once while the processes live, at most once across a restart.** This is the mod channel's delivery
  (Docs/ModChannel.md, "Delivery"): per-operation deduplication and per-sender order on the receiver.
- **Timing.** Remote handlers run on a later game update than the local ones, about one tick apart on one host.
  A mod that expects the message to be handled before `SendModMessage` returns gets that only locally.
- **Quota.** A relay channel counts against the mod channel quota like any other channel
  (`modChannel.quotaMessages` per `modChannel.quotaWindowMs`, 30 per 10 s by default) once per message, not
  once per target. Over the quota the message stays local and the relay logs `reason=failed: channel quota
  exceeded` once.
- **Node restart.** Nothing is stored. A message in flight to a process that dies is lost; the sender logs the
  failed delivery as a `mod_channel operation=... kind=relay ... delivered=False` line instead of faulting the
  mod. A restarted process starts its mods afresh and gets only what is sent after it rejoins the roster
  (refreshed every 5 s). A mod that needs state from before the restart has to rebuild it itself.

## Server-to-client messages (SE-2162)

A server process reaches only the clients attached to it: the Gateway passes a node's traffic only to the
clients whose view that node serves. Measured on a cluster with one client moved between two nodes
(`P2-CLIENT-RELAY-RED`):

| Sent by | Today |
|---|---|
| `SendMessageToOthers` from every process (session logic all of them run) | each client gets exactly one copy, from its own node; no duplicates |
| `SendMessageTo` from the client's own node | delivered |
| `SendMessageTo` from another regular node or the WA | dropped, no error |
| `SendMessageTo` from the node a client left (per-player state the mod keeps there, B8) | dropped after the switch |
| anything from a `wa-only` mod, which runs its session logic on the WA alone | dropped: the WA has no clients |

So the breakage is missing delivery, not duplicates. The flag `relay-client-messages` (admin file, alone or next
to the verdict and the other flag) turns on two things for one mod:

- **Directed forwarding.** `IMyMultiplayer.SendMessageTo(id, message, steamId, reliable)` from the mod's code, for
  a client whose view is served by another regular node (the cluster-wide online list says which), goes to that
  node and is sent there. A client counts as attached only while its view is ready: right after a switch the
  source still has the connection, but not the view.
- **WA broadcasts of `wa-only` mods.** `SendMessageToOthers` on the WA goes to every regular node and is broadcast
  to its clients. Only for a mod placed `wa-only`: a mod placed everywhere broadcasts from every regular node
  already, so relaying the WA's copy would deliver it twice. This is the sender gating that keeps the relay
  from creating the duplicates that do not happen today.

What stays as it is:

- A broadcast from a regular node reaches that node's clients only. A broadcast that a single node makes, for
  example from the game logic of a grid it owns, still misses the clients on other nodes.
- Client-sent `SendMessageToOthers` (relayed by the client's node to its own clients) and `SendMessageToServer`
  (it reaches the client's node, SE-1882).
- Two processes that both send to the same client (a mod placed everywhere whose WA copy and node copy both
  address the player) deliver twice once both are forwarded. The relay cannot tell this from two real messages.

Semantics, as for the mod message relay: one ordered stream per mod (`client:<mod id>`) and target node, one
quota token per send, exactly once between live processes, at most once across a restart or a switch. A message
that arrives after the client moved on again is dropped with `WARN mod_relay client_gone`, not chased. Messages
over about 12 KiB (16 384 characters of base64) are not forwarded (`reason=client-too-large`). A forwarded
message reaches the client later than a local one would, by the mod channel's hop. Forwarded sends are not
relayed again on the receiving node. Each send that stays local for a reason logs it once per mod and id as
`mod_relay client_local ... reason=`.

## Test

`Test/scenarios_client_relay.py` runs two copies of `Test/ClientRelayFixture`, one placed everywhere and one
`wa-only`, on a cluster with one headless client: `P2-CLIENT-RELAY-RED` without the flag (the table above) and
`P2-CLIENT-RELAY` with it, where every message arrives exactly once whichever process sent it, as on a single
server.

`Test/mod_message_relay_differential.py CORPUS RESULTS` runs `Test/ModMessageRelayFixture` twice in one
world, as Workshop ids 9991911001 (opted in) and 9991911002 (not), on a standalone server and then on a cluster.
node-1 sends six messages from each copy, one with a delegate payload. The plain copy shows the breakage, the
relayed copy must arrive on node-2 and the WA exactly once, in order and with the standalone payloads, the
delegate message skipped with one warning. The `CORPUS` argument is unused, since the test stages no Workshop
mods.
