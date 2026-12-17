# Network Stabilizer on the Gateway (SE-2677)

The [Network Stabilizer](https://github.com/viktor-ferenczi/se-network-stabilizer) plugin pair helps
players whose connection has enough bandwidth but loses, reorders or delays packets. The client plugin
runs in Pulsar. On a single server its counterpart is a Magnetar plugin. On a cluster the players
connect to the Gateway, so gateway-rs runs the server side of the protocol itself:

- A client with the client plugin sends a Hello after it hears from the server. gateway-rs answers it,
  and from then on both ends wrap the game's packets: dedup and reorder, Reed-Solomon parity or copies
  sized from the loss the other end reports, an optional jitter buffer, and racing of the reliable
  packets on the unreliable stream. The plugin's README describes the mechanisms and the client's
  settings.
- A client without the plugin sends no Hello and its link stays plain.
- The nodes never see a stabilizer packet and don't load the server plugin. The Gateway unwraps what a
  client sends before the relay and wraps what goes to it after the relay.

## Switch

`--network-stabilizer true|false` on ClusterRegistry, or `CLUSTER_NETWORK_STABILIZER`. It is on by
default. ClusterRegistry passes it to gateway-rs in the IPC `Config` (`networkStabilizer`), to the
main relay and to every region relay.

- A `Config` may switch it at any time. The switch decides whether a new Hello is answered. A link
  that is already running keeps going until its client leaves: the client wraps its packets for the
  whole connection, so dropping the link would lose the client's traffic.
- The in-process relay (`--relay internal`) has no stabilizer. It keeps every client link plain and
  says so at startup. `cluster start` and a Quasar-managed deployment run gateway-rs by default, with or
  without regions (SE-2684); `CLUSTER_RELAY=internal` or the specification's `gatewayRelay: "internal"`
  ([ManagedDeployment.md](ManagedDeployment.md)) selects the in-process relay.

The server's limits on the clients' settings are the plugin's defaults: every feature allowed, at
most 1000 ms jitter buffer, 200% parity and 4 copies.

## On the client links

Each front worker (the Direct workers and the Steam worker) holds one engine for its own clients, on
the thread that already owns them.

- Direct Transport sends unreliable packets over 500 bytes reliably, so on a Direct link only game
  packets that fit into 500 bytes with the header are wrapped, as the plugin does. On Steam the limit
  is the 1200 byte P2P datagram. Larger packets go as they are, and so do unreliable sequenced ones.
- Direct and Steam both preserve the wrapped packet's delivery mode on the node link. A reliable
  event recovered from a racing copy stays reliable ordered. Movement updates travel independently
  of reliable retransmissions. For plain Steam packets see [Relay IPC](RelayIpc.md#steam).
- Each peer and channel can hold up to 4,096 reliable packets or 16 MiB behind a gap. Originals
  and raced copies share the limit. A full queue or 60 seconds of waiting triggers a reconnect.
  The wait covers the transport's own resends, which can stall for many seconds on a lossy link.
  The receiver checks the deadline before releasing a gap, even if the worker missed a timer tick.
- Playout waits at most 450 ms. Unreliable state expires after 500 ms of local waiting. Each
  session can schedule up to 4,096 duplicate datagrams. A delayed wakeup skips expired copies.
- Once a link numbers its reliable packets, every reliable packet to the client goes through it in
  turn. That includes the Gateway's own control messages (`ClientSend`, the force-reconnect message).
- A link ends when its transport connection ends, when the client joins again (a new connection
  starts plain until the client offers a new link), when a Steam client is detached or closed, and
  after 60 s without a packet from the client.

A stabilized link keeps up to 16 MB of its recent reliable packets so the client can ask for lost
copies again. Two 2048-packet rings per channel hold the unreliable stream.

## Status and logs

`/transport/status` shows each client's link under `stabilizer` (null without one): whether parity or
copies are on, the jitter buffer, how reliable packets go (`plain`, `numbered`, `raced`), what came
from the client (P99 delay variation, loss, delivered, rebuilt, lost, late, duplicates, reordered),
what went to it (the loss it reports, sent, parity, copies) and the reliable counters.

gateway-rs logs a line when a link starts, when it changes mode and when it closes, with the link's
statistics:

```text
Steam client 7656119...: Network Stabilizer link started (jitter Off, error correction Auto, duplicates Auto, reliable racing Auto)
Steam client 7656119...: Network Stabilizer link changed: jitter buffer off, sending error correction (reported loss 2.6%), reliable raced
Steam client 7656119...: Network Stabilizer link closed. From the client: p99 31 ms, loss 9.3%, delivered 747, rebuilt 101, ...
```

## The port

`GatewayRs/stabilizer` is a Rust port of the plugin's `Shared/Stabilizer` (MIT, from commit
`2b9d2be`; `LICENSE-MIT` there). The wire format is the plugin's, byte for byte. The port leaves out
the plugin's diagnostics (probes, traces, send counters) and the client's network profiles. A change
to the plugin's protocol needs the same change here.

Tests:

- `cargo test -p stabilizer`: the Reed-Solomon code, the Hello's settings bytes, and a client and a
  server engine over a simulated link (loss, reordering, duplicates, jitter), with and without the
  stabilizer, a client without the plugin and a server without it.
- `cargo test -p gateway-rs --test e2e`: the real gateway-rs binary with a scripted ClusterRegistry
  and node, and a Direct client running the client side through an impairing UDP proxy (10% loss each
  way, 5% duplicates, 15 ms plus an exponential 8 ms delay). The stabilized client gets 96-98% of its
  packets through both ways, in order and once, against about 90% without the plugin. A client without
  the plugin stays plain, and a Gateway with the switch off leaves the Hello unanswered.
- The Steam worker tests check plain and wrapped delivery at the node mailbox. One holds back a
  reliable event for 9.5 simulated seconds and checks that all 600 inputs pass before the gap closes.
  A second gap is still waiting at 30 seconds and triggers an `ackBacklog` report at 60 seconds.
- `GatewayRs/stabilizer/interop/run.sh [plugin checkout]`: the plugin's own C# client engine against
  the Rust server engine over loopback UDP with the same impairment. It checks the handshake, the
  round trip (about 98% stabilized against 81% plain), the rebuilt packets on both ends and the
  reliable packets.
