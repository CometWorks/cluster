# Relay IPC: ClusterRegistry (C#) and gateway-rs (Rust)

Status: **specification, v4 (region relays over TCP), primitive model** (T-0229, 2026-09-24; v3 SE-2194,
2026-12-03; v4 SE-3200, the list of ready messages before an attach). Design context:
clustering-plan `Plan/RustGateway.md`. This file is the contract both sides implement; a change here
bumps `version` in `Hello`.

## Transport

- A Unix domain socket, `SOCK_SEQPACKET`, so each `send` is one message and boundaries are kept.
  - .NET has no named constant for this socket type; use `(SocketType)5`.
- The path is `CLUSTER_RELAY_SOCKET`, by default `<run root>/gateway-relay.sock`, mode 0600.
  - ClusterRegistry binds and listens.
  - gateway-rs connects and retries every 250 ms.
- One connection at a time. A second connection is refused while the first is alive.
- A frame above 64 KiB travels as `Fragment` messages (type 199, below) and is reassembled on the
  other side, up to 64 MiB per frame. A live world's full global-state snapshot is 0.5-4 MB.
  - A SEQPACKET message must fit the sender's socket buffer (`net.core.wmem_default`, 208 KiB on
    polaris), or `send` fails with EMSGSIZE; 64 KiB stays well inside any default.
  - Receive buffers are 256 KiB.
  - Version 1 had no fragments. It dropped every frame above 256 KiB, and frames between 208 and
    256 KiB failed with EMSGSIZE. The first two gateway-rs deploys (2026-09-24) lost wa-1's
    snapshots this way. The nodes re-requested them every second, and wa-1 queued a new
    multi-MB snapshot for each request until its guard stopped the cluster at 4.5 GB.

### TCP for a region relay (v3, SE-2194)

A region relay is gateway-rs on another host (clustering-plan `Plan/MultiRegion.md` §4). It reaches
ClusterRegistry over TCP on the trusted link instead of the Unix socket:

- ClusterRegistry listens on one TCP port per region relay (`ipcListen` in `--region-relays`, by
  default `<gateway address>:27216+B+k` for the k-th region relay). The address must lie inside
  `CLUSTER_INTERNAL_NETWORKS`. The main relay keeps the Unix socket.
- Each message is `[u32 length LE]` followed by the frame. A frame is written whole under the send
  lock, so `Fragment` is not used over TCP. The 64 MiB cap stays.
- Both ends set `TCP_NODELAY` and 8 MiB buffers. gateway-rs also sets keepalive (1 s) and
  `TCP_USER_TIMEOUT` to its dead time.
- The `Hello` of a region relay carries `gatewayId`, `region` and `token` (the cluster join token).
  ClusterRegistry closes the connection when the id is not the one this port expects or the token
  does not match.
- The dead time is `deadSeconds` of the relay (`--ipc-dead-seconds` on gateway-rs, default 10)
  instead of three missed heartbeats, so a 220 ms round trip with jitter never counts as a loss.
- A region relay never carries `NodeGlobal` or `NodePlugin`: those ride the main relay's node links.

## Framing

Every message is `[u16 type LE][u32 correlation LE][body]`.

- `correlation` is 0 for one-way messages. Otherwise it echoes the request that is being answered.
- Types 1-99 carry a UTF-8 JSON body (camelCase field names).
- Types 100 and above carry a binary body, laid out as given for each message.
- Unknown types are logged once and ignored, so either side can add messages without a lockstep
  upgrade.

### Fragment (199)

Body: `[u32 id LE][u32 total LE][u32 offset LE][chunk]`. The chunk is bytes `offset..offset+len` of one
complete frame (header included) of `total` bytes.

- Each sender numbers its fragmented frames with `id`, and sends one frame's fragments in order,
  starting at offset 0.
- Fragments of different frames may interleave: gateway-rs sends from several threads without a
  lock. ClusterRegistry sends one frame's fragments back to back under its send lock.
- The receiver keeps one partial frame per `id`. When the last byte arrives, it handles the frame
  as if it had arrived whole.
- A fragment that does not continue its frame, a `total` above 64 MiB, or more than 64 frames in
  reassembly drops the affected frames with a WARNING. Nothing is dropped silently.

## Division of labour

**Only the packet path moves to gateway-rs; all session decisions stay in C#.**

- gateway-rs is the data plane. It terminates Direct (LiteNetLib) and Steam, holds the node links,
  and per client holds the routing state and the backlogs. It applies the per-packet rules of
  today's `SendToBackend`, `SendToClient`, `ShouldRelayServerPacket` and credit.
- ClusterRegistry keeps its session objects and every decision about them: admission, the
  attach/detach state machine, handovers, respawn switches, reconnect rules. It drives the data
  plane with a few primitives, and reacts to the events the data plane reports.
- With `--relay internal`, those same primitives run in process. So the control logic is one
  implementation for both relays, and C# stays the reference.

## Session identity

- A client is identified by its `clientId` (u64): the Steam id, or the Direct Transport id.
- Every client message also carries `session`, a u64 that gateway-rs assigns when the client
  connects. A command whose `session` is not the live one is ignored. A reconnect is a new session.
- Node links are identified by `endpoint` (`host:port`), as the registry lists them.

## Per-client state held by gateway-rs

C# sets it with `SessionUpdate`. The per-packet rules read it:

| Field | Meaning (C# field today) | Packet rule |
|---|---|---|
| `link` | node endpoint the client is routed to (`session.Link`) | node-to-client relay frames are forwarded only from this link |
| `attached` | the node acknowledged this link (`AttachedLink == Link`) | client-to-node forwarding needs attached, routable, not switching, not paused, link connected |
| `routable` | `AttachedBindingRoutable(session)`, recomputed by C# when its inputs change | as above |
| `switching` | `SwitchingBackend` | forwarding stops and the client backlog's age bound is waived |
| `attachPending` | the session is admitted and ClusterRegistry is still retrying its Attach (`RetryPlayerAttach`, bounded there by a 90 s deadline) | the client backlog's age bound is waived, as under the pause and a switch; the waiver holds for as long as the hold stands, not only when a packet arrives in it (T-0357) |
| `bufferServer` | `BufferServerPackets` | node-to-client packets go to the server backlog; overflow reports `backlogOverflow` |
| `suppressJoin` | `SuppressJoinMessages` | after the type table, game messages 2/12/13/20 from the node are dropped |
| `validationLink` | `ValidationLink` | a message-7 packet from it reports `targetReady`, once per arming: every `SessionUpdate` that carries a non-null `validationLink` re-arms it (C# pushes the full state, so also its 1 Hz refresh) |

- gateway-rs keeps `typeTableSent`, the duplicate SERVER_DATA count, credit and the backlogs itself.
- While forwarding is blocked, gateway-rs discards single-part `CLIENT_UPDATE` frames (channel 2,
  message 9). Replaying old steering after a switch would move the ship long after the pilot let go.
  The relay drains the remaining packets in order before new packets go to the node when the
  route reopens. `flushClient` is therefore implied.
- The client backlog holds up to 32,768 packets, the server backlog 65,536, each within its configured byte limit.
  Between workers a session may have 32,768 game packets or 16 MiB on their way to the node, and 65,536 or 48 MiB on
  their way to the client. Only the newest unsent
  unreliable input for each link and receiver waits in that mailbox. A previous session's traffic
  cannot drain into its replacement.
- Unreliable packets expire after 500 ms in a queue. Discarding downlink state returns node credit.
  A reliable overflow or a 10-second transport stall requests a reconnect. Admission, pause,
  switch and attach holds keep reliable packets until release, subject to the capacity limits.
  The route timeout restarts on release. State keeps its original arrival time.
- Detach and link loss clear node credit. The registry grants a fresh window on AttachAck.
  Refunding an old session's packets after a rejoin would enlarge the new window.
- A source node sends `DetachAck` after the client's queued reliable packets on the same ordered channel.
  After 10 seconds, the Gateway checks the owning relay's `Status`. It waits another 10 seconds only if the
  same client and session are still switching on that source link and received a packet from it in the last
  five seconds. It allows up to three extensions. Each status query has a two-second timeout. The target
  still needs the source acknowledgment before it can attach.
- LiteNetLib allows 8,192 datagrams per client channel including fragments and the send window. A Direct
  client that overflows its reliable channel disconnects. Reliable overflow and timeout on a
  shared node channel reset that link for all its players. The client whose send hit the limit
  might have contributed only one packet. The relay reports capacity resets as `QueueOverflow`
  and logs the channel backlog, attempted frame size and whether the frame carries global state.
  A reliable packet that stays unacknowledged for 10 seconds after its first transmission reports
  `ReliableStall`, and 30 seconds of silence report `Timeout`. Time in the queue doesn't count, so a
  player on a slow line stays connected while the queue moves.
- Node links allow 65,536 datagrams per channel. A channel carries 64 packets per round trip whatever
  their size, about 420 messages a second at 140 ms, and a large grid means one small reliable message
  per replicated block and its confirmation from the client. The queue for such a grid can take most
  of a minute while it moves.
- Standing conditions (`backlogOverflow`, `backlogExpired`, `ackBacklog`) are re-reported at most once
  a second while they hold, because C# may legitimately ignore one: a join still waiting for its
  ticket verdict is exempt from the age bound (`Credential == null`).
- A held Direct join ends when its client stops resending the ConnectRequest for 5 s (it gave up;
  the plugin then makes a new attempt, which is a new join). LiteNetLib never expires a request, so
  the in-process relay could accept one minutes later and make a session for nobody. C# logs
  "Holding join" once per relay session, although gateway-rs re-asks every second.
- A Steam session is reported `silent` after 180 s without client traffic; C# no longer runs that
  watchdog for external sessions, since it does not see their traffic.
- Known difference: a CLIENT_CONNECTED whose ticket validation C# refuses is not relayed in process;
  gateway-rs has already relayed or backlogged it by the time C# decides. Before admission the
  session has no attached link, so the packet sits in the backlog and leaves with the session.
- Ordering: C# sends a session's `SessionUpdate`s in the order it read them (a per-session lock
  around snapshot and send), so the last one gateway-rs applies is the newest state. gateway-rs
  routes messages for a join C# has answered but its worker has not processed yet (the first
  `SessionUpdate`, the node's AttachAck) by the join's pending owner; the worker's FIFO puts them
  after the answer.
- Admission is serialised in C#: gateway-rs's `JoinRequest`s and `SteamEvent`s are decided one at
  a time, as the in-process relay's poll thread does, so the member limit holds under a burst.
- What a node sends for a client before the first attach of its session is dropped: a detach makes the node send all that
  still waited for the client's previous session (SE-3131), and AttachAck comes behind that on the same channel.
- It captures the client's CLIENT_CONNECTED packet for `replayConnect`.
- It sends node credit exactly as `SendToClient` and `ReplenishClientCredit` do: payload + 10 + 1500 per
  forwarded packet, withheld while the client's reliable queue is at 4096 or more, released below
  3072. The 1500 keep a full window of 4 MiB to 2,800 packets. Only the node that serves the client now gets credit:
  another one starts with a window of its own.
- The client's transport drops the connection when more than 8,192 reliable packets wait in it, and after the reconnect the
  same flood came again (SE-3133). So it gets no more than 4096: what comes on top waits in gateway-rs, in order
  (`waiting` in the status, limits as for the server backlog; the event `waited` tells how many and how long), and follows as the client confirms. Unreliable packets don't
  wait. `ackBacklog` is reported when nothing has left a congested transport for 10 s. A long queue that moves is a slow
  load, and the client stays.

## Messages

Direction is C#→Rust unless marked. "corr" means the message is a request that is answered on its
correlation.

### Link

| Type | Name | Body |
|---|---|---|
| 1 | `Hello` (both, first message) | `{version:4, role:"relay"/"registry", pid, build}`; a region relay adds `gatewayId, region, token` |
| 2 | `Heartbeat` (both, every 1 s) | `{seq, sessions?, load?}`. Three missed means the peer is down. gateway-rs answers each of ClusterRegistry's at once with a `Heartbeat` `{echo: seq}` ([SE-2273](https://tasks.cometworks.se/tasks/SE-2273)), from which ClusterRegistry takes the link's round trip. Either side may lack the echo, so it did not change the version |
| 3 | `Config` | `{direct:{enabled,bind,port,dualStack}, steam:{enabled,bind,port,version}, backlog:{clientBytes,clientAgeMs,serverBytes}, credit:{joinWindow,withholdAbove,releaseBelow}, timeouts:{clientDisconnectMs,nodeDisconnectMs}, joinHoldSeconds, joinToken, acceptAll, nodeLinkChannels, holdSeconds, nodeLinkMtu, networkStabilizer}`. `holdSeconds` (region relays only, else 0) is how long gateway-rs keeps forwarding after losing ClusterRegistry. `nodeLinkMtu` caps the relay's node-link datagrams at that many bytes, 0 for no cap: a region relay gets `linkMtu - 48` from its relays-file entry when its `linkMtu` is below 1072, the main relay the smallest such cap over the region relays. `networkStabilizer` (SE-2677) has gateway-rs answer the Network Stabilizer Hellos of new client links ([NetworkStabilizer.md](NetworkStabilizer.md)); an older ClusterRegistry leaves it out, which is off. The browser-row settings come in `SteamPublish` |
| 5 | `Paused` | `{paused}`. Global relay pause: `/pause`, and `PersistenceFailed` |
| 6 | `LinkLossWindow` | `{continueSeconds, holdLeftSeconds}`, region relays only, on connect and every second of the 30 s quiet after the Registry's link-loss window for the relay's host came back. A loss of ClusterRegistry within `continueSeconds` continues that window, so the hold ends at most `holdLeftSeconds` after this message (0: at once), however long `holdSeconds` is ([SE-2417](https://tasks.cometworks.se/tasks/SE-2417)). A relay that does not know the type logs it and holds as before |

### Joins and clients

| Type | Name | Body |
|---|---|---|
| 10 | `JoinRequest` (Rust→C#, corr) | `{clientId, session, service:"DirectTransport"/"Steam", name, remote, login?, waitedMs?}`. `login` and `waitedMs` come from Steam only: whether the login is among the packets that wait for the answer, and how long the join has waited. A login ends the player's session on another relay ([SE-3197](https://tasks.cometworks.se/tasks/SE-3197)). A Direct ConnectRequest, or a Steam P2P session: its session request, or the first packet from a user with no session (a rejoin inside the 30 s grace). See **Steam** |
| 11 | `JoinAnswer` (answer to 10) | `{decision:"accept"/"hold"/"reject", reason?}`. On accept, C# then sets `link` with a `SessionUpdate`. On hold, gateway-rs re-asks every second while the request is held |
| 12 | `ClientMessage` (Rust→C#) | `{clientId, session, messageId, packet:base64}` for the messages C# acts on: 14 CLIENT_CONNECTED and 8 CLIENT_READY. The packet is still relayed per the rules |
| 15 | `ClientEvent` (Rust→C#) | `{clientId, session, event, detail?}`. Events: `disconnected{reason}`, `backlogOverflow{which}`, `backlogExpired`, `targetReady{endpoint}`, `silent`, `ackBacklog`, `duplicateServerData`, `switchPackets{counts}`, `waited{counts}` |
| 16 | `Disconnect` | `{clientId, session, reason, blockMs?}`. A refusal's JOIN_RESULT goes first as a `ClientSend`, and C# sends the `Disconnect` 250 ms later. With `blockMs` it is a boot (SE-1824): the Steam frontend closes the P2P session at once and refuses the client's session requests and packets for that long; Direct Transport just disconnects. C# does not wait for `disconnected` forever: a session it has sent `Disconnect` for is removed by its next force-reconnect, or after 45 s (#1221) |
| 17 | `ForceReconnect` | `{clientId, session, reason}`. The channel-0 control message, then a disconnect after 25 ms |
| 18 | `SessionUpdate` (corr optional) | `{clientId, session, link?, attached?, routable?, switching?, attachPending?, bufferServer?, suppressJoin?, validationLink?, flushClient?, flushServer?, discardServer?, resetTypeTable?}`. Fields that are present are applied in one step on the owning worker. The flushes run after the fields are applied and forward only if the new state allows it, which keeps today's `FlushClientBacklog` and `FinishSwitching` semantics. Answered `{ok, clientBacklog, serverBacklog}` when a correlation is given |
| 19 | `ReplayConnect` (corr) | `{clientId, session}`. Sends the captured CLIENT_CONNECTED to `link` (`AttachBackend`) |
| 24 | `SessionsSnapshot` (Rust→C#) | `{sessions:[{clientId, session}]}`. Sent after every reconnect. ClusterRegistry ends a session it does not know on the relay, removes a session of that relay that the relay no longer has, and restates the routing of the rest |

### Steam

| Type | Name | Body |
|---|---|---|
| 20 | `SteamAuth` | `{op:"begin", clientId, ticket:base64}` (BeginAuthSession with the ticket from CLIENT_CONNECTED), `{op:"end", clientId}`, `{op:"group", clientId, groupId}` (RequestUserGroupStatus) |
| 21 | `SteamEvent` (Rust→C#) | `{kind:"ticket", clientId, response, owner, missingDlcs?}`: ValidateAuthTicketResponse, `response` the raw EAuthSessionResponse (C# maps it with `SteamFrontend.Verdict`); also a later revocation. On an OK verdict `missingDlcs` lists the DLC app ids the player has no licence for (SE-1158). `{kind:"ticketRejected", clientId, response}`: BeginAuthSession failed (EBeginAuthSessionResult), C# treats it as TicketInvalid. `{kind:"group", clientId, member}`: GSClientGroupStatus (member or officer). `{kind:"logon", clientId:0, logon}` (SE-2104): the GameServer's Steam logon changed; `logon` is the object of Status `steam.logon` below (`clientId` 0 so an older ClusterRegistry ignores it) |
| 22 | `SteamPublish` | `{serverName, mapName, maxPlayers, passwordProtected, tags, players:[{userId,name}]}`: the browser row. C# sends it on connect, every 5 s and after an admission; gateway-rs re-applies the last one every 5 s (BUpdateUserData per player, the players Steam will not name counted as bots) |
| 23 | `SteamSkins` | C#→Rust `{clientId, session, data:base64}`: verify a signed inventory blob for the current Steam relay session. Rust→C# with the same correlation: `{skins:[assetModifierId,...]}` for verified Armor/Block items, `{skins:null}` on refusal, invalid ownership, timeout or session loss. One pending check per client, at most 5 seconds; waits for item definitions, rejects expired blobs and destroys every result handle. IPC loss discards outstanding correlations. |

gateway-rs is then the whole Steam frontend of `SteamFrontend.cs`; C# keeps admission:

- One GameServer identity (`GameServer.Init` on the Steam port, VAC-secure, shared query port). It logs
  on with `CLUSTER_STEAM_LOGIN_TOKEN` when set (SE-2104), which main() takes out of the environment
  before any thread starts; a region relay ignores the token and logs on anonymously
  ([EnvVars.md](EnvVars.md#steam-login-token)). Master-server queries on that port are answered by the SDK from a query thread.
- P2P uses vanilla channels 0 and 2. Steam reads omit the send mode. For plain packets the relay
  forwards single-part `CLIENT_UPDATE` and valid single-part CRC-flagged vanilla packets as
  Unreliable. `MyNetworkWriter` sets that flag for unreliable sends, including unreliable RPCs.
  Other plain packets stay ReliableOrdered.
  [Network Stabilizer](NetworkStabilizer.md) supplies the mode for wrapped packets. While Steam
  admission is pending, the relay discards unreliable inputs and buffers up to 4,096 other packets
  or 1 MiB. The Steam worker samples the SDK send queue and counts gameplay sends between samples,
  with limits of 8,192 packets and 16 MiB. Steam does not expose individual packet ages.
- Steam sends the host-left notice once even when the gameplay send queue has failed. The
  stabilizer still numbers it on negotiated links.
- gateway-rs accepts a client's P2P session request at once and sends the `JoinRequest` with the client's first packet,
  which is its login. Steam can take 5 s or more to set up the connection, and the 5 s a session has to log in must not
  include that ([SE-1993](https://tasks.cometworks.se/tasks/SE-1993)). A connection that never sends is closed after the
  rejoin grace.
- The session enters TicketPending with no node: C# sends `SteamAuth begin` when CLIENT_CONNECTED
  arrives, then admits or rejects on `SteamEvent`, exactly as with the in-process frontend.
- `Disconnect` ends the auth session and the relay session (`disconnected` follows) but leaves the
  P2P session open for 30 s, so a player who comes straight back reaches us; the grace then closes it.
  A P2P connect failure ends it at once (`disconnected`, `steam-session-failed: <error>`).
- SE-3167: the game sends one CLIENT_CONNECTED per join. When the client sends another one with a new ticket on a session
  that already had its login, the player left without the cluster hearing of it. gateway-rs then ends the session as a
  `Disconnect` does (`disconnected`, `logged in again`) and asks for a new one with that login, over the same P2P session.
  Relayed to the node, the login got "Already joined", because the node still listed the player, until `silent` ended the
  old session. A copy with the same ticket is dropped. While C# decides on a join, only the last login counts. A client
  whose send queue has failed gets its P2P session closed instead. On Direct Transport, where a client connects anew for
  each join, a second login ends the connection. `ReplayConnect` sends a login to a node and is not affected.
- `silent` after 180 s without traffic, as before.
- The Steam frontend is one more worker, so every per-client message routes to it by the owner map;
  `Status` carries its `steam` section (`/transport/status` shows it). SE-2104: `steam.logon` is
  `{mode: "token"|"anonymous", state: "connecting"|"connected"|"failed", lastResult, lastResultName,
  retrying, serverSteamId, changedAtUnixMs}` (`steam.rs` `Logon::json`, read by `SteamLogon.cs`), the
  source of the admin status's `steamLogon` ([AdminAPI.md](AdminAPI.md#steam-logon)).
- T-0244: a forced reconnect's Disconnected control message must name `steam.serverId` (the
  GameServer SteamID), the only id a vanilla client treats as "the host left"; C# learns it from
  `Status` (a `{purpose:"steam-identity"}` request every 5 s until known). A Steam session that shows
  no CLIENT_CONNECTED within 5 s is a client still playing an ended session: C# force-reconnects it
  again until 15 s after the first forced reconnect, then boots it: the host-left message once more
  and a `Disconnect` with `blockMs` (`CLUSTER_STEAM_BOOT_BLOCK_SECONDS`, default 20 s). The client's
  Steam reports the connection failed, which vanilla handles like the host leaving: a clean unload
  and its reconnector. SE-1824: the `JOIN_RESULT{UserNotConnected}` used before made a vanilla client
  dispose its multiplayer session before unloading the world, which fails for a player in a cockpit.
- SE-1553: the in-process Steam frontend follows the same two rules (the GameServer id in a forced reconnect, a
  session without a login ended after 5 s); before, its clients ignored forced reconnects.
  `/transport/status` lists such clients under `reconnectStreaks` until they are admitted again.

### Node links

| Type | Name | Body |
|---|---|---|
| 40 | `EnsureLink` | `{endpoint}`. Connect if not connected or connecting (`ConnectBackend`). Idempotent. A link that is already up is reported again with `LinkState`, so a ClusterRegistry that reconnected learns the links a region relay kept |
| 41 | `DropLink` | `{endpoint}`. Close the link |
| 42 | `LinkState` (Rust→C#) | `{endpoint, connected, reason?}`. Mirrors `OnPeerConnected` and `OnPeerDisconnected`. On a disconnect, C# runs its existing per-client handling |
| 43 | `NodeControl` (Rust→C#) | `{endpoint, kind:"attachAck"/"detachAck"/"detach", clientId, session}`. Control frames from a node about a client; C# runs today's handler bodies |
| 44 | `NodeFrame` | `{endpoint, kind:"attach"/"detach"/"credit", clientId, body?:base64, credit?}`. A control frame toward a node |

Every relay keeps a link to every node, so a region relay's client can be routed to any node. The
node-link handshake (`SE-DirectTransport-v1`, `u64::MAX`, `SE-ClusterNodeLink-v4`, join token) gets
the relay id appended as one more LiteNetLib string. The main relay sends none. A node keeps one peer
per relay id, attaches a client to the peer its attach arrived on, sends that client's frames there
only, and ignores a detach from another peer. Global and Plugin frames use the main relay's peer.

Before each attach gateway-rs sends the node one relay frame (kind 1) for the client on channel 255 (SE-3200):
`[u64 list id][u32 number of the last message][u32 object id, ...]`, little endian. The ids are those of the client's latest
`REPLICATION_READY` messages, oldest first, whichever node they went to, at most 16,384 (64 KB). An id of 0 stands for an
object the client failed to load. The number counts all such messages of the session. The list id tells one relay process
and session from another. A node takes the frame before it knows the client and answers nothing. The in-process relay
doesn't send it.

### Tunnel

| Type | Name | Body |
|---|---|---|
| 100 | `NodeGlobal` (both) | `[u8 delivery][u16 endpointLen][endpoint utf8][JSON bytes]`. Global node-link frames (kind 7). `delivery` is the LiteNetLib `DeliveryMethod` to send with (Global Commands and Responses are ReliableUnordered, other Global frames ReliableOrdered); toward C# it is the method the frame arrived with |
| 101 | `NodePlugin` (both) | same layout, for Plugin frames (kind 8) |
| 102 | `ClientSend` | `[u64 clientId][u64 session][u8 channel][u8 delivery][bytes]`. A packet C# sends to a client |

### Queries

| Type | Name | Body |
|---|---|---|
| 30 | `Status` (corr) | `{}`, answered with sessions (id, session, service, name, remote, link, attached, switching, backlog sizes, rtt, mtu, duplicateServerData, reliableBacklog, connectedAt, last activity, stabilizer), nodes (endpoint, connected, rtt) and counters |

## Loss of the peer

- **gateway-rs loses ClusterRegistry:**
  - ClusterRegistry drops its session mirrors on the same loss (below), so a session kept alive
    here would be an orphan no one can switch or admit. gateway-rs therefore sends every client
    the reconnect control message and disconnects it, and refuses pending and new joins until
    ClusterRegistry is back; the clients rejoin through the normal path.
  - Node links stay up; they carry no session state of their own.
  - It reconnects every 250 ms and sends `Hello`; C# re-sends `Config`, `Paused` and an
    `EnsureLink` per node. A second `Config` does not move the listeners (a restart does).
- **ClusterRegistry loses gateway-rs:**
  - It marks the relay down in `/diag` and `/transport/status`, and begins no handover.
  - It drops its session mirrors, as if every client had disconnected.
  - A transfer in flight fails and rolls back.
  - It waits for the reconnect. gateway-rs sessions do not survive a gateway-rs restart; their
    clients reconnect.
- **A region relay loses ClusterRegistry** (v3): it holds instead of ending its sessions.
  - It keeps forwarding on the last routing state for `holdSeconds`. Joins are refused meanwhile.
  - If ClusterRegistry is back in time, the relay sends `SessionsSnapshot` and play goes on.
  - When the hold ends, it force-reconnects every client and takes its Steam entry off the server
    list (`set_advertise_server_active(false)`) until the next `SteamPublish`.
  - ClusterRegistry keeps that relay's sessions for the same hold (`held` in
    `/transport/status`), then removes them.
  - The main relay keeps the behavior above: it shares the host with ClusterRegistry.
