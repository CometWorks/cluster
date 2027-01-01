//! End to end through the real binary: a scripted ClusterRegistry on the relay socket, a node and a
//! Direct client speaking LiteNetLib (the lnl crate). One client joins, is attached to the node,
//! and packets flow both ways with credit; then it disconnects.

use std::mem::MaybeUninit;
use std::net::{SocketAddr, UdpSocket as StdUdp};
use std::process::{Child, Command};
use std::time::{Duration, Instant};

use gateway_rs::ipc::{decode, encode, types};
use gateway_rs::nodelink::{self, Envelope};
use lnl::udp::UdpEndpoint;
use lnl::{DeliveryMethod, Event, PeerId};
use serde_json::{Value, json};
use socket2::{Domain, SockAddr, Socket, Type};

/// The gateway-rs process and its socket directory, both gone at the end of the test.
struct Kill(Child, std::path::PathBuf);
impl Drop for Kill {
    fn drop(&mut self) {
        let _ = self.0.kill();
        let _ = self.0.wait();
        let _ = std::fs::remove_dir_all(&self.1);
    }
}

fn lnl_config() -> lnl::Config {
    lnl::Config { channels_count: 16, disconnect_timeout_ms: 5000, ..lnl::Config::default() }
}

fn free_port() -> u16 {
    StdUdp::bind("127.0.0.1:0").unwrap().local_addr().unwrap().port()
}

struct Registry {
    peer: Socket,
}

impl Registry {
    fn send(&self, ty: u16, correlation: u32, body: &Value) {
        self.peer.send(&encode(ty, correlation, &serde_json::to_vec(body).unwrap())).unwrap();
    }

    /// The next message of type `ty` (others are skipped), with its correlation. The LiteNetLib
    /// endpoints are pumped meanwhile: their sends only leave on a poll.
    fn expect(&self, ty: u16, pump: &mut [&mut UdpEndpoint]) -> (u32, Vec<u8>) {
        let deadline = Instant::now() + Duration::from_secs(10);
        let mut buffer = vec![MaybeUninit::<u8>::uninit(); 300 * 1024];
        let mut reassembler = gateway_rs::ipc::Reassembler::default();
        while Instant::now() < deadline {
            for endpoint in pump.iter_mut() {
                endpoint.pump().unwrap();
            }
            let Ok(read) = self.peer.recv(&mut buffer) else { continue };
            assert!(read > 0, "gateway-rs closed the relay socket");
            let mut frame: Vec<u8> = buffer[..read].iter().map(|b| unsafe { b.assume_init() }).collect();
            if decode(&frame).unwrap().0 == types::FRAGMENT {
                let Some(complete) = reassembler.push(decode(&frame).unwrap().2) else { continue };
                frame = complete;
            }
            let (got, correlation, body) = decode(&frame).unwrap();
            if got == ty {
                return (correlation, body.to_vec());
            }
        }
        panic!("no IPC message of type {ty}");
    }

    fn expect_json(&self, ty: u16, pump: &mut [&mut UdpEndpoint]) -> (u32, Value) {
        let (correlation, body) = self.expect(ty, pump);
        (correlation, serde_json::from_slice(&body).unwrap())
    }
}

/// Waits for an event on `endpoint` while keeping `others` pumped (sends leave only on a poll).
fn wait_event(endpoint: &mut UdpEndpoint, others: &mut [&mut UdpEndpoint], what: &str, mut pick: impl FnMut(&Event) -> bool) -> Event {
    let deadline = Instant::now() + Duration::from_secs(10);
    while Instant::now() < deadline {
        for other in others.iter_mut() {
            other.pump().unwrap();
        }
        if let Some(event) = endpoint.wait_event(Duration::from_millis(5)).unwrap()
            && pick(&event)
        {
            return event;
        }
    }
    panic!("timed out waiting for {what}");
}

fn game_frame(message_id: u8, tail: &[u8]) -> Vec<u8> {
    let mut frame = vec![0xCE, 1, 0, 0, 0, 0, 0, 1, message_id, 0];
    frame.extend_from_slice(tail);
    let crc = relay::frame::crc32(&frame[6..]);
    frame[2..6].copy_from_slice(&crc.to_le_bytes());
    frame
}

/// gateway-rs connected to a scripted registry that has said hello and sent the Config.
fn spawn_gateway(test: &str, join_hold_seconds: u32) -> (Kill, Registry, u16) {
    spawn_gateway_with(test, join_hold_seconds, false)
}

/// `stabilizer`: the Config's `networkStabilizer` switch (SE-2677).
fn spawn_gateway_with(test: &str, join_hold_seconds: u32, stabilizer: bool) -> (Kill, Registry, u16) {
    let dir = std::env::temp_dir().join(format!("gateway-rs-{test}-{}", std::process::id()));
    std::fs::create_dir_all(&dir).unwrap();
    let path = dir.join("gateway-relay.sock");
    let _ = std::fs::remove_file(&path);
    let listener = Socket::new(Domain::UNIX, Type::SEQPACKET, None).unwrap();
    listener.bind(&SockAddr::unix(&path).unwrap()).unwrap();
    listener.listen(1).unwrap();

    let binary = env!("CARGO_BIN_EXE_gateway-rs");
    let child = Kill(Command::new(binary).args(["--socket", path.to_str().unwrap(), "--workers", "2"]).spawn().unwrap(), dir.clone());
    let (peer, _) = listener.accept().unwrap();
    peer.set_read_timeout(Some(Duration::from_millis(5))).unwrap();
    let beat = peer.try_clone().unwrap();
    std::thread::spawn(move || {
        while beat.send(&encode(types::HEARTBEAT, 0, b"{\"seq\":0}")).is_ok() {
            std::thread::sleep(Duration::from_millis(500));
        }
    });
    let registry = Registry { peer };
    let (_, hello) = registry.expect_json(types::HELLO, &mut []);
    assert_eq!(hello["role"], "relay");
    registry.send(types::HELLO, 0, &json!({"version": gateway_rs::ipc::VERSION, "role": "registry", "build": "e2e"}));

    let port = free_port();
    registry.send(
        types::CONFIG,
        0,
        &json!({
            "direct": {"enabled": true, "bind": "127.0.0.1", "port": port, "dualStack": false},
            "steam": {"enabled": false},
            "timeouts": {"clientDisconnectMs": 5000, "nodeDisconnectMs": 5000},
            "joinHoldSeconds": join_hold_seconds, "joinToken": "tok", "acceptAll": true, "nodeLinkChannels": 16,
            "networkStabilizer": stabilizer
        }),
    );
    // T-0408: CONFIG starts the front workers, which bind the port one after the other (SO_REUSEPORT). A client
    // that connects before the last bind can have its first ConnectRequest queued on one worker's socket and its
    // retries hashed to another's, which takes a retry for a new join with a second session (a_held_join_is_dropped
    // read session 2 for 1 under load). The control loop runs CONFIG to the end before it reads the next message,
    // so one STATUS round trip waits for every bind.
    registry.send(types::STATUS, 1, &json!({}));
    let (_, status) = registry.expect_json(types::STATUS, &mut []);
    assert_eq!(status["workers"], 2, "the front workers did not start: {status}");
    (child, registry, port)
}

fn client_handshake(client_id: u64, name: &str) -> Vec<u8> {
    let mut handshake = Vec::new();
    nodelink::put_string(&mut handshake, nodelink::PROTOCOL_KEY);
    handshake.extend_from_slice(&client_id.to_le_bytes());
    nodelink::put_string(&mut handshake, name);
    handshake
}

#[test]
fn a_direct_client_joins_attaches_relays_and_leaves() {
    let (_child, registry, port) = spawn_gateway("e2e", 5);
    let mut node = UdpEndpoint::bind("127.0.0.1:0".parse().unwrap(), lnl_config()).unwrap();
    let node_addr = node.local_addr().unwrap().to_string();

    // Node link: the handshake carries the join token; the registry hears the link come up.
    registry.send(types::ENSURE_LINK, 0, &json!({"endpoint": node_addr}));
    let Event::ConnectionRequest { request, data, .. } = wait_event(&mut node, &mut [], "node-link request", |e| matches!(e, Event::ConnectionRequest { .. })) else {
        unreachable!()
    };
    assert_eq!(data, nodelink::node_link_handshake("tok", ""));
    let now = Instant::now();
    let gateway_peer = node.with(|endpoint, out| endpoint.accept(now, request, out)).unwrap();
    let (_, link) = registry.expect_json(types::LINK_STATE, &mut [&mut node]);
    assert_eq!((link["endpoint"].as_str(), link["connected"].as_bool()), (Some(node_addr.as_str()), Some(true)));

    // Join: the registry is asked and accepts.
    let mut client = UdpEndpoint::bind("127.0.0.1:0".parse().unwrap(), lnl_config()).unwrap();
    let handshake = client_handshake(1234, "pilot");
    let gateway: SocketAddr = format!("127.0.0.1:{port}").parse().unwrap();
    // LiteNetLib resends the request every 500 ms, which also covers workers still binding.
    let now = Instant::now();
    client.with(|endpoint, out| endpoint.connect(now, gateway, &handshake, out)).unwrap();
    let (correlation, join) = registry.expect_json(types::JOIN_REQUEST, &mut [&mut client, &mut node]);
    assert_eq!(join["clientId"], 1234);
    assert_eq!(join["name"], "pilot");
    let session = join["session"].as_u64().unwrap();
    registry.send(types::JOIN_ANSWER, correlation, &json!({"decision": "accept"}));
    let client_peer: PeerId = match wait_event(&mut client, &mut [&mut node], "client connected", |e| matches!(e, Event::Connected { .. })) {
        Event::Connected { peer, .. } => peer,
        _ => unreachable!(),
    };

    // Routed but not yet attached: the client's CLIENT_CONNECTED is reported and held.
    let update = |attached: bool| {
        json!({"clientId": 1234, "session": session, "link": node_addr, "attached": attached, "routable": true,
               "switching": false, "bufferServer": false, "suppressJoin": false, "validationLink": null})
    };
    registry.send(types::SESSION_UPDATE, 0, &update(false));
    registry.send(types::NODE_FRAME, 0, &json!({"endpoint": node_addr, "kind": "attach", "clientId": 1234, "body": "e30="}));
    let connect = game_frame(14, b"hello");
    let wire: Vec<u8> = [&[2u8][..], &connect].concat();
    client.with(|endpoint, _| endpoint.send(client_peer, &wire, 0, DeliveryMethod::ReliableOrdered)).unwrap();
    let (_, message) = registry.expect_json(types::CLIENT_MESSAGE, &mut [&mut client, &mut node]);
    assert_eq!(message["messageId"], 14);

    let attach = wait_event(&mut node, &mut [&mut client], "attach frame", |e| matches!(e, Event::Receive { .. }));
    let Event::Receive { channel, packet, .. } = attach else { unreachable!() };
    assert_eq!(channel, (1234 % 16) as u8);
    let frames: Vec<_> = nodelink::envelopes(packet.data()).map(Result::unwrap).collect();
    assert!(
        matches!(frames[0], Envelope::Relay { client_id: 1234, channel: nodelink::READY_LOG_CHANNEL, payload } if payload.len() == 12 && payload[8..] == [0; 4]),
        "{frames:?}"
    );
    assert_eq!(frames[1..], [Envelope::Attach { client_id: 1234, body: b"{}" }]);

    // The node acknowledges; the registry marks the link attached and the backlog drains.
    let ack = nodelink::encode(&Envelope::AttachAck { client_id: 1234 }).unwrap();
    node.with(|endpoint, _| endpoint.send(gateway_peer, &ack, 2, DeliveryMethod::ReliableOrdered)).unwrap();
    let (_, control) = registry.expect_json(types::NODE_CONTROL, &mut [&mut client, &mut node]);
    assert_eq!((control["kind"].as_str(), control["session"].as_u64()), (Some("attachAck"), Some(session)));
    registry.send(types::SESSION_UPDATE, 0, &update(true));
    let relayed = wait_event(&mut node, &mut [&mut client], "relayed CLIENT_CONNECTED", |e| matches!(e, Event::Receive { .. }));
    let Event::Receive { packet, .. } = relayed else { unreachable!() };
    assert_eq!(
        nodelink::decode(packet.data()).unwrap(),
        Envelope::Relay { client_id: 1234, channel: 2, payload: &connect }
    );

    // Node to client, and the node is paid its credit.
    let reply = game_frame(21, b"world");
    let frame = nodelink::encode(&Envelope::Relay { client_id: 1234, channel: 2, payload: &reply }).unwrap();
    node.with(|endpoint, _| endpoint.send(gateway_peer, &frame, 2, DeliveryMethod::ReliableOrdered)).unwrap();
    let received = wait_event(&mut client, &mut [&mut node], "relayed reply", |e| matches!(e, Event::Receive { .. }));
    let Event::Receive { packet, .. } = received else { unreachable!() };
    assert_eq!(packet.data(), [&[2u8][..], &reply].concat());
    let credit = wait_event(&mut node, &mut [&mut client], "credit", |e| matches!(e, Event::Receive { .. }));
    let Event::Receive { packet, .. } = credit else { unreachable!() };
    assert_eq!(nodelink::decode(packet.data()).unwrap(), Envelope::Credit { client_id: 1234, credit: reply.len() as i32 + relay::CREDIT_OVERHEAD as i32 });

    // Global frames tunnel to the registry with their delivery and source.
    let global = nodelink::encode(&Envelope::Global { payload: b"{\"g\":1}" }).unwrap();
    node.with(|endpoint, _| endpoint.send(gateway_peer, &global, 0, DeliveryMethod::ReliableUnordered)).unwrap();
    let (_, tunnel) = registry.expect(types::NODE_GLOBAL, &mut [&mut client, &mut node]);
    assert_eq!(tunnel[0], DeliveryMethod::ReliableUnordered as u8);
    assert!(tunnel.ends_with(b"{\"g\":1}"));
    // A full global-state snapshot on a live world is several MB (2026-09-24: 4136274 bytes); IPC
    // version 1 dropped every frame above 256 KiB, and wa-1 re-sent it until it ran out of memory.
    let snapshot: Vec<u8> = (0..4_136_274u32).map(|i| (i % 253) as u8).collect();
    let big = nodelink::encode(&Envelope::Global { payload: &snapshot }).unwrap();
    node.with(|endpoint, _| endpoint.send(gateway_peer, &big, 0, DeliveryMethod::ReliableOrdered)).unwrap();
    let (_, tunnel) = registry.expect(types::NODE_GLOBAL, &mut [&mut client, &mut node]);
    assert_eq!(tunnel[0], DeliveryMethod::ReliableOrdered as u8);
    assert!(tunnel.ends_with(&snapshot));

    registry.send(types::STATUS, 99, &json!({}));
    let (correlation, status) = registry.expect_json(types::STATUS, &mut [&mut client, &mut node]);
    assert_eq!(correlation, 99);
    assert_eq!(status["sessions"][0]["clientId"], 1234);
    assert_eq!(status["sessions"][0]["attached"], true);

    // Leaving is reported.
    client.with(|endpoint, out| endpoint.disconnect(client_peer, &[], out));
    client.service(Duration::from_millis(50)).unwrap();
    let (_, event) = registry.expect_json(types::CLIENT_EVENT, &mut [&mut client, &mut node]);
    assert_eq!((event["event"].as_str(), event["session"].as_u64()), (Some("disconnected"), Some(session)));
}

/// A held join is re-asked every second while its client keeps resending the request, and dropped
/// once the client gives up: accepting it minutes later made a session for nobody (P3-PLR-02,
/// 2026-09-24: "Accepted client" then "disconnected: PeerNotFound" 2.5 min after the client left).
/// SE-2409: a ClusterGateway that connects after a node link came up (the new process of a Gateway swap; gateway-rs and
/// its links stay) sends EnsureLink for every node after its Hello and must hear that the link is up. The link's state
/// used to go out only when it changed, so the new process saw every node unlinked and thawed its swap without them.
#[test]
fn ensure_link_on_a_connected_link_reports_it_again() {
    let (_child, registry, _) = spawn_gateway("ensure-again", 5);
    let mut node = UdpEndpoint::bind("127.0.0.1:0".parse().unwrap(), lnl_config()).unwrap();
    let node_addr = node.local_addr().unwrap().to_string();
    registry.send(types::ENSURE_LINK, 0, &json!({"endpoint": node_addr}));
    let Event::ConnectionRequest { request, .. } = wait_event(&mut node, &mut [], "node-link request", |e| matches!(e, Event::ConnectionRequest { .. })) else {
        unreachable!()
    };
    let now = Instant::now();
    node.with(|endpoint, out| endpoint.accept(now, request, out)).unwrap();
    let (_, link) = registry.expect_json(types::LINK_STATE, &mut [&mut node]);
    assert_eq!(link["connected"].as_bool(), Some(true));

    registry.send(types::ENSURE_LINK, 0, &json!({"endpoint": node_addr}));
    let (_, again) = registry.expect_json(types::LINK_STATE, &mut [&mut node]);
    assert_eq!((again["endpoint"].as_str(), again["connected"].as_bool()), (Some(node_addr.as_str()), Some(true)));
}

#[test]
fn a_held_join_is_dropped_when_its_client_gives_up() {
    let (_child, registry, port) = spawn_gateway("e2e-hold", 300);
    let gateway: SocketAddr = format!("127.0.0.1:{port}").parse().unwrap();
    // Gives up after 1 + 6 attempts 500 ms apart, ~3.5 s.
    let config = lnl::Config { max_connect_attempts: 6, ..lnl_config() };
    let mut client = UdpEndpoint::bind("127.0.0.1:0".parse().unwrap(), config).unwrap();
    let now = Instant::now();
    let on_client = client.with(|endpoint, out| endpoint.connect(now, gateway, &client_handshake(77, "held"), out)).unwrap();

    let (correlation, join) = registry.expect_json(types::JOIN_REQUEST, &mut [&mut client]);
    let session = join["session"].as_u64().unwrap();
    registry.send(types::JOIN_ANSWER, correlation, &json!({"decision": "hold", "reason": "busy"}));
    // Re-asked (same session) while the client is still trying.
    let (again, join) = registry.expect_json(types::JOIN_REQUEST, &mut [&mut client]);
    assert_eq!(join["session"].as_u64(), Some(session));
    registry.send(types::JOIN_ANSWER, again, &json!({"decision": "hold", "reason": "busy"}));

    wait_event(&mut client, &mut [], "the client giving up", |e| matches!(e, Event::Disconnected { peer, .. } if *peer == on_client));
    let gave_up = Instant::now();
    // Keep answering "hold"; the re-asks must stop within ABANDONED_REQUEST (5 s) plus a re-ask.
    let mut last_ask = gave_up;
    let mut buffer = vec![MaybeUninit::<u8>::uninit(); 64 * 1024];
    while gave_up.elapsed() < Duration::from_secs(9) {
        let Ok(read) = registry.peer.recv(&mut buffer) else { continue };
        let frame: Vec<u8> = buffer[..read].iter().map(|b| unsafe { b.assume_init() }).collect();
        let (ty, correlation, _) = decode(&frame).unwrap();
        if ty == types::JOIN_REQUEST {
            last_ask = Instant::now();
            registry.send(types::JOIN_ANSWER, correlation, &json!({"decision": "hold", "reason": "busy"}));
        }
    }
    let quiet_after = last_ask.duration_since(gave_up);
    assert!(quiet_after < Duration::from_millis(6500), "still re-asked {quiet_after:?} after the client gave up");
    assert!(last_ask > gave_up, "no re-ask after the client gave up at all: the red arm needs one");
}

fn accept() -> Value {
    json!({"decision": "accept"})
}

fn hold() -> Value {
    json!({"decision": "hold", "reason": "busy"})
}

/// T-0314: a held join is re-asked every second whether or not C# answered the last ask. C# runs
/// joins one at a time (_relayAdmissionLock), so when it is backlogged it ACCEPTS an older ask
/// (creating the session) and then refuses the newer one as a second join of the same identity.
/// gateway-rs used to drop the accept (its correlation had been replaced) and reject the client on
/// the refusal: C# kept a session nobody backed and refused that player until a gateway restart.
#[test]
fn a_late_accept_of_a_superseded_ask_admits_the_client() {
    let (_child, registry, port) = spawn_gateway("e2e-late-accept", 300);
    let gateway: SocketAddr = format!("127.0.0.1:{port}").parse().unwrap();
    let mut client = UdpEndpoint::bind("127.0.0.1:0".parse().unwrap(), lnl_config()).unwrap();
    let now = Instant::now();
    client.with(|endpoint, out| endpoint.connect(now, gateway, &client_handshake(88, "late"), out)).unwrap();

    let (first, join) = registry.expect_json(types::JOIN_REQUEST, &mut [&mut client]);
    let session = join["session"].as_u64().unwrap();
    registry.send(types::JOIN_ANSWER, first, &hold());
    // The re-ask C# is slow to answer, and the one that supersedes it a second later.
    let (late, _) = registry.expect_json(types::JOIN_REQUEST, &mut [&mut client]);
    let (newer, join) = registry.expect_json(types::JOIN_REQUEST, &mut [&mut client]);
    assert_eq!(join["session"].as_u64(), Some(session), "a re-ask keeps the relay session");
    assert_ne!(late, newer, "the red arm needs the correlation replaced");
    registry.send(types::JOIN_ANSWER, late, &accept());
    registry.send(types::JOIN_ANSWER, newer, &json!({"decision": "reject"}));

    wait_event(&mut client, &mut [], "client connected on the late accept", |e| matches!(e, Event::Connected { .. }));
    registry.send(types::STATUS, 7, &json!({}));
    let (_, status) = registry.expect_json(types::STATUS, &mut [&mut client]);
    assert_eq!(status["sessions"][0]["session"].as_u64(), Some(session), "gateway-rs holds the session C# made");
}

/// T-0314: an accept that arrives after gateway-rs already refused the join (hold limit, abandoned,
/// 15 s unanswered) made a C# session for a client gateway-rs had rejected. It is released with
/// `disconnected`, as an accept for a request the client gave up is.
#[test]
fn a_late_accept_after_the_join_was_refused_releases_the_registry_session() {
    let (_child, registry, port) = spawn_gateway("e2e-refused-accept", 2);
    let gateway: SocketAddr = format!("127.0.0.1:{port}").parse().unwrap();
    let mut client = UdpEndpoint::bind("127.0.0.1:0".parse().unwrap(), lnl_config()).unwrap();
    let now = Instant::now();
    client.with(|endpoint, out| endpoint.connect(now, gateway, &client_handshake(89, "refused"), out)).unwrap();

    let (first, join) = registry.expect_json(types::JOIN_REQUEST, &mut [&mut client]);
    let session = join["session"].as_u64().unwrap();
    registry.send(types::JOIN_ANSWER, first, &hold());
    // The re-ask goes unanswered until the 2 s hold limit refuses the join.
    let (late, _) = registry.expect_json(types::JOIN_REQUEST, &mut [&mut client]);
    wait_event(&mut client, &mut [], "the join refused", |e| matches!(e, Event::Disconnected { .. }));
    registry.send(types::JOIN_ANSWER, late, &accept());

    let (_, event) = registry.expect_json(types::CLIENT_EVENT, &mut []);
    assert_eq!((event["event"].as_str(), event["clientId"].as_u64(), event["session"].as_u64()), (Some("disconnected"), Some(89), Some(session)));
}

// ------------------------------------------------------------------ SE-2677: Network Stabilizer

/// The client's id for the server it joined; any nonzero value.
const SERVER: u64 = 1;
/// Uplink and downlink game messages, unreliable and reliable; none the relay acts on.
const DOWN: u8 = 21;
const UP: u8 = 22;
const DOWN_RELIABLE: u8 = 23;
const UP_RELIABLE: u8 = 24;

/// Loss, duplicates and an exponential extra delay (which reorders), on both ways of a UDP hop.
#[derive(Clone, Copy)]
struct Impair {
    loss: f64,
    duplicate: f64,
    base_ms: f64,
    jitter_ms: f64,
}

/// An impairing proxy between one client and the gateway's Direct port.
struct Proxy {
    addr: SocketAddr,
    stop: std::sync::Arc<std::sync::atomic::AtomicBool>,
    thread: Option<std::thread::JoinHandle<()>>,
}

impl Drop for Proxy {
    fn drop(&mut self) {
        self.stop.store(true, std::sync::atomic::Ordering::Relaxed);
        if let Some(thread) = self.thread.take() {
            let _ = thread.join();
        }
    }
}

fn start_proxy(target: SocketAddr, impair: Impair, seed: u64) -> Proxy {
    use std::cmp::Reverse;
    use std::collections::BinaryHeap;
    let front = StdUdp::bind("127.0.0.1:0").unwrap();
    let back = StdUdp::bind("127.0.0.1:0").unwrap();
    front.set_nonblocking(true).unwrap();
    back.set_nonblocking(true).unwrap();
    let addr = front.local_addr().unwrap();
    let stop = std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false));
    let stopped = stop.clone();
    let thread = std::thread::spawn(move || {
        let mut rng = seed | 1;
        let mut uniform = move || {
            rng ^= rng << 13;
            rng ^= rng >> 7;
            rng ^= rng << 17;
            (rng >> 11) as f64 / (1u64 << 53) as f64
        };
        let mut client: Option<SocketAddr> = None;
        // (due, order, toward the gateway, datagram)
        type Due = Reverse<(Instant, u64, bool, Vec<u8>)>;
        let mut queue: BinaryHeap<Due> = BinaryHeap::new();
        let mut order = 0u64;
        let mut buffer = vec![0u8; 64 * 1024];
        while !stopped.load(std::sync::atomic::Ordering::Relaxed) {
            let mut busy = false;
            for to_gateway in [true, false] {
                let socket = if to_gateway { &front } else { &back };
                while let Ok((length, from)) = socket.recv_from(&mut buffer) {
                    busy = true;
                    if to_gateway {
                        client = Some(from);
                    }
                    if uniform() < impair.loss {
                        continue;
                    }
                    let copies = if uniform() < impair.duplicate { 2 } else { 1 };
                    for _ in 0..copies {
                        let delay = impair.base_ms - impair.jitter_ms * (1.0 - uniform()).ln();
                        order += 1;
                        queue.push(Reverse((Instant::now() + Duration::from_secs_f64(delay / 1000.0), order, to_gateway, buffer[..length].to_vec())));
                    }
                }
            }
            let now = Instant::now();
            while queue.peek().is_some_and(|Reverse((at, ..))| *at <= now) {
                let Reverse((_, _, to_gateway, data)) = queue.pop().unwrap();
                busy = true;
                let _ = match (to_gateway, client) {
                    (true, _) => back.send_to(&data, target),
                    (false, Some(client)) => front.send_to(&data, client),
                    (false, None) => continue,
                };
            }
            if !busy {
                std::thread::sleep(Duration::from_micros(200));
            }
        }
    });
    Proxy { addr, stop, thread: Some(thread) }
}

/// The stabilizer's sends from the test client, and what it hands to the "game".
struct ClientTx<'a> {
    endpoint: &'a mut lnl::Endpoint,
    peer: PeerId,
    game: &'a mut Vec<Vec<u8>>,
}

impl stabilizer::Transport for ClientTx<'_> {
    fn send(&mut self, _peer: u64, data: &[u8], reliable: bool, channel: u8) {
        let method = if reliable { DeliveryMethod::ReliableOrdered } else { DeliveryMethod::Unreliable };
        let _ = self.endpoint.send(self.peer, &[&[channel][..], data].concat(), 0, method);
    }

    fn deliver(&mut self, _peer: u64, data: &[u8], _channel: u8, _reliable: bool) {
        self.game.push(data.to_vec());
    }
}

/// A Direct Transport client like the game's, with the client plugin's side of the protocol when
/// `engine` is set, as `StabilizingPeer2Peer` sits under the game.
struct GameClient {
    udp: UdpEndpoint,
    peer: PeerId,
    engine: Option<stabilizer::Engine>,
    epoch: Instant,
    /// Game packets the game got, in order.
    game: Vec<Vec<u8>>,
    /// Stabilizer packets that reached a client without the plugin.
    foreign: usize,
}

impl GameClient {
    fn ms(&self) -> f64 {
        self.epoch.elapsed().as_secs_f64() * 1000.0
    }

    fn send(&mut self, frame: &[u8], reliable: bool) {
        let ms = self.ms();
        let Self { udp, peer, engine, game, .. } = self;
        udp.with(|endpoint, _| {
            let mut tx = ClientTx { endpoint, peer: *peer, game };
            if !engine.as_mut().is_some_and(|engine| engine.try_send(SERVER, frame, !reliable, 2, ms, &mut tx)) {
                let method = if reliable { DeliveryMethod::ReliableOrdered } else { DeliveryMethod::Unreliable };
                endpoint.send(*peer, &[&[2u8][..], frame].concat(), 0, method).unwrap();
            }
        });
    }

    fn pump(&mut self) {
        self.udp.pump().unwrap();
        while let Some(event) = self.udp.next_event() {
            let Event::Receive { packet, .. } = event else { continue };
            let data = packet.data().to_vec();
            self.udp.recycle(packet);
            let ms = self.ms();
            let Self { udp, peer, engine, game, foreign, .. } = self;
            let Some((&channel, payload)) = data.split_first() else { continue };
            match engine {
                Some(engine) if payload.first() == Some(&stabilizer::wire::MAGIC) => {
                    udp.with(|endpoint, _| engine.on_packet(SERVER, payload, channel, ms, &mut ClientTx { endpoint, peer: *peer, game }));
                }
                _ if payload.first() == Some(&stabilizer::wire::MAGIC) => *foreign += 1,
                _ => {
                    if let Some(engine) = engine {
                        engine.on_game_packet(SERVER, ms);
                    }
                    game.push(payload.to_vec());
                }
            }
        }
        let ms = self.ms();
        let Self { udp, peer, engine, game, .. } = self;
        if let Some(engine) = engine {
            udp.with(|endpoint, _| engine.tick(ms, &mut ClientTx { endpoint, peer: *peer, game }));
        }
    }

    fn confirmed(&self) -> bool {
        self.engine.as_ref().and_then(|e| e.session(SERVER)).is_some_and(|s| s.confirmed)
    }
}

/// `game_frame(id, [counter:4])`: (message id, counter) of such a frame.
fn counted(frame: &[u8]) -> Option<(u8, u32)> {
    (frame.len() >= 14).then(|| (frame[8], u32::from_le_bytes(frame[10..14].try_into().unwrap())))
}

/// What arrived of the unreliable messages `id` numbered 0..sent, counting from `from`.
struct Arrival {
    delivered: f64,
    duplicates: usize,
    out_of_order: usize,
}

fn arrival(got: &[(u8, u32)], id: u8, from: u32, sent: u32) -> Arrival {
    let mut seen = std::collections::HashSet::new();
    let (mut duplicates, mut out_of_order, mut last) = (0, 0, None);
    for &(_, counter) in got.iter().filter(|(i, c)| *i == id && *c >= from && *c < sent) {
        if !seen.insert(counter) {
            duplicates += 1;
            continue;
        }
        if last.is_some_and(|last| counter < last) {
            out_of_order += 1;
        }
        last = Some(last.map_or(counter, |l: u32| l.max(counter)));
    }
    Arrival { delivered: seen.len() as f64 / (sent - from) as f64, duplicates, out_of_order }
}

/// Reliable messages `id`: each once and in order, all of the `sent`.
fn reliable_intact(got: &[(u8, u32)], id: u8, sent: u32) -> bool {
    let counters: Vec<u32> = got.iter().filter(|(i, _)| *i == id).map(|&(_, c)| c).collect();
    if counters.iter().copied().eq(0..sent) {
        return true;
    }
    eprintln!("reliable message {id}, expected 0..{sent}, received {counters:?}");
    false
}

struct LinkRun {
    up: Arrival,
    down: Arrival,
    reliable_intact: bool,
    confirmed: bool,
    foreign: usize,
    status: Value,
}

/// A client joins through `impair`, is attached to a scripted node, and both sides send 60 game
/// packets a second and a reliable one every 250 ms for `seconds`.
fn run_link(test: &str, gateway_stabilizer: bool, client_plugin: bool, impair: Impair, seconds: f64) -> LinkRun {
    let (_child, registry, port) = spawn_gateway_with(test, 5, gateway_stabilizer);
    let mut node = UdpEndpoint::bind("127.0.0.1:0".parse().unwrap(), lnl_config()).unwrap();
    let node_addr = node.local_addr().unwrap().to_string();
    registry.send(types::ENSURE_LINK, 0, &json!({"endpoint": node_addr}));
    let Event::ConnectionRequest { request, .. } = wait_event(&mut node, &mut [], "node-link request", |e| matches!(e, Event::ConnectionRequest { .. })) else {
        unreachable!()
    };
    let now = Instant::now();
    let gateway_peer = node.with(|endpoint, out| endpoint.accept(now, request, out)).unwrap();
    registry.expect_json(types::LINK_STATE, &mut [&mut node]);

    let proxy = start_proxy(format!("127.0.0.1:{port}").parse().unwrap(), impair, 0x5EED_2677);
    let mut udp = UdpEndpoint::bind("127.0.0.1:0".parse().unwrap(), lnl_config()).unwrap();
    let now = Instant::now();
    udp.with(|endpoint, out| endpoint.connect(now, proxy.addr, &client_handshake(1234, "pilot"), out)).unwrap();
    let (correlation, join) = registry.expect_json(types::JOIN_REQUEST, &mut [&mut udp, &mut node]);
    let session = join["session"].as_u64().unwrap();
    registry.send(types::JOIN_ANSWER, correlation, &json!({"decision": "accept"}));
    let Event::Connected { peer, .. } = wait_event(&mut udp, &mut [&mut node], "client connected", |e| matches!(e, Event::Connected { .. })) else { unreachable!() };
    let update = json!({"clientId": 1234, "session": session, "link": node_addr, "attached": true, "routable": true,
                        "switching": false, "bufferServer": false, "suppressJoin": false, "validationLink": null});
    registry.send(types::NODE_FRAME, 0, &json!({"endpoint": node_addr, "kind": "attach", "clientId": 1234, "body": "e30="}));
    wait_event(&mut node, &mut [&mut udp], "attach frame", |e| matches!(e, Event::Receive { .. }));
    let ack = nodelink::encode(&Envelope::AttachAck { client_id: 1234 }).unwrap();
    node.with(|endpoint, _| endpoint.send(gateway_peer, &ack, 2, DeliveryMethod::ReliableOrdered)).unwrap();
    registry.expect_json(types::NODE_CONTROL, &mut [&mut udp, &mut node]);
    // Answered once the worker routes the client to the node: the node's packets before that are dropped.
    registry.send(types::SESSION_UPDATE, 9, &update);
    let (_, applied) = registry.expect_json(types::SESSION_UPDATE, &mut [&mut udp, &mut node]);
    assert_eq!(applied["ok"], true);

    let mut engine = None;
    if client_plugin {
        let mut client_engine = stabilizer::Engine::new(false);
        client_engine.server_peer = SERVER;
        client_engine.max_payload = 500 - stabilizer::wire::OVERHEAD;
        engine = Some(client_engine);
    }
    let mut client = GameClient { udp, peer, engine, epoch: Instant::now(), game: Vec::new(), foreign: 0 };
    let mut at_node: Vec<(u8, u32)> = Vec::new();
    let node_send = |node: &mut UdpEndpoint, id: u8, counter: u32, method: DeliveryMethod| {
        let frame = game_frame(id, &counter.to_le_bytes());
        let envelope = nodelink::encode(&Envelope::Relay { client_id: 1234, channel: 2, payload: &frame }).unwrap();
        node.with(|endpoint, _| endpoint.send(gateway_peer, &envelope, 2, method)).unwrap();
    };

    let start = Instant::now();
    let frames = (seconds * 60.0) as u32;
    let events = (seconds * 4.0) as u32;
    let (mut frame, mut event) = (0u32, 0u32);
    // A lost ping can push LiteNetLib's resend delay past the usual one-second drain.
    // Keep pumping only while the last reliable event is missing, with a bounded deadline.
    let mut extra_drain = false;
    while start.elapsed().as_secs_f64() < seconds + 4.0 {
        let elapsed = start.elapsed().as_secs_f64();
        if elapsed >= seconds + 1.0 {
            let up = at_node.contains(&(UP_RELIABLE, events - 1));
            let down = client.game.iter().any(|frame| counted(frame) == Some((DOWN_RELIABLE, events - 1)));
            if up && down {
                if extra_drain {
                    eprintln!("last reliable event arrived after {:.3} s of drain", elapsed - seconds);
                }
                break;
            }
            if !extra_drain {
                eprintln!("still waiting for reliable event {} after 1 s (up={up}, down={down})", events - 1);
                extra_drain = true;
            }
        }
        while frame < frames && elapsed >= frame as f64 / 60.0 {
            client.send(&game_frame(UP, &frame.to_le_bytes()), false);
            node_send(&mut node, DOWN, frame, DeliveryMethod::Unreliable);
            frame += 1;
        }
        while event < events && elapsed >= event as f64 / 4.0 {
            client.send(&game_frame(UP_RELIABLE, &event.to_le_bytes()), true);
            node_send(&mut node, DOWN_RELIABLE, event, DeliveryMethod::ReliableOrdered);
            event += 1;
        }
        client.pump();
        node.pump().unwrap();
        while let Some(event) = node.next_event() {
            if let Event::Receive { packet, .. } = event {
                for envelope in nodelink::envelopes(packet.data()) {
                    if let Ok(Envelope::Relay { payload, .. }) = envelope {
                        at_node.extend(counted(payload));
                    }
                }
                node.recycle(packet);
            }
        }
        std::thread::sleep(Duration::from_millis(1));
    }
    registry.send(types::STATUS, 5, &json!({}));
    let (_, status) = registry.expect_json(types::STATUS, &mut [&mut client.udp, &mut node]);
    let at_client: Vec<(u8, u32)> = client.game.iter().filter_map(|frame| counted(frame)).collect();
    // The first half is the measuring: the loss estimate starts from a perfect link and takes a few
    // seconds to settle.
    let from = frames / 2;
    LinkRun {
        up: arrival(&at_node, UP, from, frames),
        down: arrival(&at_client, DOWN, from, frames),
        reliable_intact: reliable_intact(&at_node, UP_RELIABLE, events) && reliable_intact(&at_client, DOWN_RELIABLE, events),
        confirmed: client.confirmed(),
        foreign: client.foreign,
        status: status["sessions"][0].clone(),
    }
}

const LOSSY: Impair = Impair { loss: 0.1, duplicate: 0.05, base_ms: 15.0, jitter_ms: 8.0 };

/// SE-2677: a client with the plugin over a lossy, reordering, jittery link gets nearly all of its
/// packets through, in order and once, both ways; the node sees plain game packets.
#[test]
fn a_stabilized_client_over_a_lossy_link() {
    let run = run_link("stab-lossy", true, true, LOSSY, 10.0);
    eprintln!(
        "stabilized: up {:.3} ooo {} dup {}, down {:.3} ooo {} dup {}; status {}",
        run.up.delivered, run.up.out_of_order, run.up.duplicates, run.down.delivered, run.down.out_of_order, run.down.duplicates, run.status["stabilizer"]
    );
    assert!(run.confirmed, "the gateway answered the Hello");
    let stabilizer = &run.status["stabilizer"];
    assert!(stabilizer.is_object(), "the status shows the link: {}", run.status);
    assert!(stabilizer["fromClient"]["rebuilt"].as_i64() > Some(0), "parity rebuilt lost uplink packets: {stabilizer}");
    assert!(stabilizer["toClient"]["parity"].as_i64() > Some(0), "the gateway sends parity on a lossy downlink: {stabilizer}");
    for (way, arrival) in [("up", &run.up), ("down", &run.down)] {
        // With the default 20 ms hold a packet rebuilt after its group closes is sometimes too late
        // for the game (the plugin's README); half the loss is what the defaults reliably remove here.
        assert!(arrival.delivered >= 0.95, "{way}: {:.3} delivered at 10% loss", arrival.delivered);
        assert_eq!((arrival.out_of_order, arrival.duplicates), (0, 0), "{way}: reordered or duplicated");
    }
    assert!(run.reliable_intact, "reliable packets once each and in order, both ways");
}

/// SE-2677: a client without the plugin through a stabilizing gateway: plain traffic both ways,
/// with the link's loss, and never a stabilizer packet.
#[test]
fn a_client_without_the_plugin_stays_plain() {
    let run = run_link("stab-plain", true, false, LOSSY, 6.0);
    eprintln!("plain: up {:.3} ooo {} dup {}, down {:.3} ooo {} dup {}", run.up.delivered, run.up.out_of_order, run.up.duplicates, run.down.delivered, run.down.out_of_order, run.down.duplicates);
    assert_eq!(run.foreign, 0, "the gateway sent the client a stabilizer packet");
    assert!(run.status["stabilizer"].is_null(), "no link without a Hello: {}", run.status);
    for (way, arrival) in [("up", &run.up), ("down", &run.down)] {
        assert!((0.8..0.97).contains(&arrival.delivered), "{way}: {:.3} delivered: the plain path has the link's loss", arrival.delivered);
    }
    assert!(run.down.duplicates + run.down.out_of_order > 0, "the plain downlink shows the link's duplicates and reordering");
    assert!(run.reliable_intact);
}

/// SE-2677: with the switch off the gateway leaves the Hello unanswered, so the client never wraps
/// and its traffic is plain.
#[test]
fn a_gateway_with_the_switch_off_stays_plain() {
    let clean = Impair { loss: 0.0, duplicate: 0.0, base_ms: 5.0, jitter_ms: 0.0 };
    let run = run_link("stab-off", false, true, clean, 3.0);
    assert!(!run.confirmed, "a gateway with the switch off answered a Hello");
    assert!(run.status["stabilizer"].is_null());
    assert_eq!((run.up.delivered, run.down.delivered), (1.0, 1.0));
    assert!(run.reliable_intact);
}

/// SE-2104: the Steam login token is taken out of the environment at start (no child process and no
/// /proc/<pid>/environ reader sees it) and never printed; a region relay ignores it and says so.
#[test]
fn the_steam_login_token_leaves_the_environment_and_never_reaches_the_log() {
    const TOKEN: &str = "E2E0123456789ABCDEF0123456789AB";
    let environ_of = |pid: u32| std::fs::read(format!("/proc/{pid}/environ")).unwrap();
    let has = |haystack: &[u8], needle: &str| haystack.windows(needle.len()).any(|w| w == needle.as_bytes());

    // The main relay, on its socket.
    let dir = std::env::temp_dir().join(format!("gateway-rs-token-{}", std::process::id()));
    std::fs::create_dir_all(&dir).unwrap();
    let path = dir.join("gateway-relay.sock");
    let _ = std::fs::remove_file(&path);
    let listener = Socket::new(Domain::UNIX, Type::SEQPACKET, None).unwrap();
    listener.bind(&SockAddr::unix(&path).unwrap()).unwrap();
    listener.listen(1).unwrap();
    let log = dir.join("stderr.log");
    let child = Command::new(env!("CARGO_BIN_EXE_gateway-rs"))
        .args(["--socket", path.to_str().unwrap()])
        .env("CLUSTER_STEAM_LOGIN_TOKEN", TOKEN)
        .env("GATEWAY_RS_E2E_MARKER", "1")
        .stderr(std::fs::File::create(&log).unwrap())
        .spawn()
        .unwrap();
    // Kill's directory is a scratch one: the logs are read after both processes are gone.
    let main = Kill(child, dir.join("main"));
    // Connecting comes after main() took the token.
    let (_peer, _) = listener.accept().unwrap();
    let environ = environ_of(main.0.id());
    assert!(has(&environ, "GATEWAY_RS_E2E_MARKER=1"), "the environment is readable");
    assert!(!has(&environ, TOKEN), "the token is still in /proc/<pid>/environ");

    // A region relay, on TCP.
    let tcp = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
    let region_log = dir.join("region.log");
    let child = Command::new(env!("CARGO_BIN_EXE_gateway-rs"))
        .args(["--ipc", &format!("tcp://{}", tcp.local_addr().unwrap()), "--gateway-id", "us1", "--region", "us"])
        .env("CLUSTER_STEAM_LOGIN_TOKEN", TOKEN)
        .stderr(std::fs::File::create(&region_log).unwrap())
        .spawn()
        .unwrap();
    let region = Kill(child, dir.join("region"));
    let (_stream, _) = tcp.accept().unwrap();
    assert!(!has(&environ_of(region.0.id()), TOKEN), "the region relay's environment still holds the token");
    let deadline = Instant::now() + Duration::from_secs(5);
    while !std::fs::read_to_string(&region_log).unwrap().contains("is ignored on a region relay") {
        assert!(Instant::now() < deadline, "the region relay did not say it ignores the token");
        std::thread::sleep(Duration::from_millis(20));
    }
    drop(region);
    drop(main);
    let main_log = std::fs::read_to_string(&log).unwrap();
    let region_log = std::fs::read_to_string(&region_log).unwrap();
    let _ = std::fs::remove_dir_all(&dir);
    assert!(!main_log.contains(TOKEN) && !region_log.contains(TOKEN), "the token was logged");
    assert!(main_log.contains("connecting to ClusterGateway"), "{main_log}");
}
