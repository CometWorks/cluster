use std::collections::HashSet;
use std::time::{Duration, Instant};

use super::*;
use crate::frame::crc32;

/// Of a packet, on top of its size.
const COST: i32 = CREDIT_OVERHEAD as i32;

#[derive(Debug, Clone, PartialEq, Eq)]
enum Out {
    Node(LinkId, u8),
    Client(u8),
    Credit(LinkId, i32),
    Event(Event),
}

#[derive(Default)]
struct Mock {
    paused: bool,
    connected: HashSet<LinkId>,
    client_connected: bool,
    queue: usize,
    /// Reliable packets stay in the queue until the test takes them out.
    fills: bool,
    out: Vec<Out>,
}

impl Mock {
    fn new() -> Self {
        Self { connected: HashSet::from([1, 2]), client_connected: true, ..Self::default() }
    }

    fn take(&mut self) -> Vec<Out> {
        std::mem::take(&mut self.out)
    }

    /// Without the report at the end of a switch, which has its own test.
    fn take_relayed(&mut self) -> Vec<Out> {
        let mut out = self.take();
        out.retain(|x| !matches!(x, Out::Event(Event::SwitchPackets { .. } | Event::Waited { .. })));
        out
    }
}

/// The message id stands in for the packet in `Out`: every test frame carries a distinct first
/// payload byte after the header (see `game`), recorded as the tag.
fn tag(packet: &Packet) -> u8 {
    if packet.channel == 2 { packet.payload[10] } else { packet.payload[0] }
}

impl Io for Mock {
    fn paused(&self) -> bool {
        self.paused
    }
    fn link_connected(&self, link: LinkId) -> bool {
        self.connected.contains(&link)
    }
    fn send_to_node(&mut self, link: LinkId, _client_id: u64, packet: Packet) {
        self.out.push(Out::Node(link, tag(&packet)));
    }
    fn send_to_client(&mut self, _client_id: u64, packet: Packet) -> Option<usize> {
        if !self.client_connected {
            return None;
        }
        self.queue += (self.fills && !packet.unreliable()) as usize;
        self.out.push(Out::Client(tag(&packet)));
        Some(self.queue)
    }
    fn client_reliable_queue(&self, _client_id: u64) -> Option<usize> {
        self.client_connected.then_some(self.queue)
    }
    fn send_credit(&mut self, link: LinkId, _client_id: u64, bytes: i32) {
        self.out.push(Out::Credit(link, bytes));
    }
    fn event(&mut self, client_id: u64, session: u64, event: Event) {
        assert_eq!((client_id, session), (7, 70));
        self.out.push(Out::Event(event));
    }
}

/// A CRC-flagged single-part game frame, 12 bytes: message id at [8], tag at [10].
fn game(message_id: u8, tag: u8) -> Packet {
    let mut payload = vec![0xCE, 1, 0, 0, 0, 0, 0, 1, message_id, 0, tag, 0];
    let crc = crc32(&payload[6..]);
    payload[2..6].copy_from_slice(&crc.to_le_bytes());
    Packet { channel: 2, delivery: if message_id == 9 { Delivery::Unreliable } else { Delivery::ReliableOrdered }, payload }
}

/// A non-game packet (channel 0) of `len` bytes tagged by its first byte.
fn raw(tag: u8, len: usize) -> Packet {
    let mut payload = vec![0; len.max(1)];
    payload[0] = tag;
    Packet { channel: 0, delivery: Delivery::ReliableOrdered, payload }
}

fn routed(link: LinkId) -> SessionUpdate {
    SessionUpdate {
        link: Some(Some(link)),
        attached: Some(true),
        routable: Some(true),
        switching: Some(false),
        buffer_server: Some(false),
        suppress_join: Some(false),
        validation_link: Some(None),
        ..SessionUpdate::default()
    }
}

fn session(now: Instant) -> Session {
    Session::new(7, 70, Limits::default(), now)
}

/// SE-3167: a node sends what still waits when a client's session ends (SE-3131). A new session of the client on the same
/// node must not pass that on: its own packets come after its first attach.
#[test]
fn what_a_node_sends_before_the_first_attach_belongs_to_an_older_session() {
    let now = Instant::now();
    let mut io = Mock::new();
    let mut session = session(now);
    session.apply(&SessionUpdate { attached: Some(false), ..routed(1) }, now, &mut io);
    session.on_node_packet(1, game(6, 1), now, &mut io).unwrap();
    session.on_node_packet(1, game(7, 2), now, &mut io).unwrap();
    assert_eq!(io.out, vec![], "dropped, and no credit: the attach grants a new window");
    session.apply(&routed(1), now, &mut io);
    session.on_node_packet(1, game(6, 3), now, &mut io).unwrap();
    assert!(matches!(io.out[..], [Out::Client(3), ..]), "{:?}", io.out);
    // A session that was attached once passes on what comes while its next attach is still open (a handover).
    io.out.clear();
    session.apply(&SessionUpdate { attached: Some(false), ..routed(2) }, now, &mut io);
    session.on_node_packet(2, game(7, 4), now, &mut io).unwrap();
    assert!(matches!(io.out[..], [Out::Client(4), ..]), "{:?}", io.out);
}

#[test]
fn only_single_part_game_updates_are_disposable() {
    let update = game(9, 1);
    assert!(update.is_client_update());
    assert!(!Packet { channel: 0, ..update.clone() }.is_client_update());
    let mut multipart = update;
    multipart.payload[7] = 2;
    assert!(!multipart.is_client_update());
    multipart.payload[6] = 1;
    assert!(!multipart.is_client_update());
}

#[test]
fn a_switch_never_replays_old_controls() {
    let now = Instant::now();
    let mut io = Mock::new();
    let mut s = session(now);
    s.apply(&routed(1), now, &mut io);
    s.apply(&SessionUpdate { switching: Some(true), ..Default::default() }, now, &mut io);
    s.on_client_packet(game(17, 1), now, &mut io).unwrap();
    for frame in 0..600 {
        s.on_client_packet(game(9, 2), now + Duration::from_millis(frame * 16), &mut io).unwrap();
    }
    let resume = now + Duration::from_millis(9900);
    s.on_client_packet(game(3, 3), resume, &mut io).unwrap();
    assert_eq!(s.status(resume).client_backlog_packets, 2);
    s.apply(&routed(2), resume, &mut io);
    s.on_client_packet(game(9, 4), resume, &mut io).unwrap();
    assert_eq!(io.take(), vec![Out::Node(2, 1), Out::Node(2, 3), Out::Node(2, 4)]);
}

#[test]
fn client_packets_forward_only_when_every_condition_holds() {
    let now = Instant::now();
    let mut io = Mock::new();
    let mut s = session(now);
    s.on_client_packet(raw(1, 4), now, &mut io).unwrap();
    assert_eq!(io.take(), vec![], "no link: backlogged");
    s.apply(&routed(1), now, &mut io);
    assert_eq!(io.take(), vec![Out::Node(1, 1)], "routing drains the backlog");

    for (name, update) in [
        ("switching", SessionUpdate { switching: Some(true), ..Default::default() }),
        ("not attached", SessionUpdate { attached: Some(false), ..Default::default() }),
        ("not routable", SessionUpdate { routable: Some(false), ..Default::default() }),
        ("no link", SessionUpdate { link: Some(None), ..Default::default() }),
        ("link down", SessionUpdate { link: Some(Some(3)), ..Default::default() }),
    ] {
        let mut s = session(now);
        s.apply(&routed(1), now, &mut io);
        s.apply(&update, now, &mut io);
        s.on_client_packet(raw(2, 4), now, &mut io).unwrap();
        assert_eq!(io.take(), vec![], "{name}: must hold");
        assert_eq!(s.status(now).client_backlog_packets, 1, "{name}");
    }

    io.paused = true;
    s.on_client_packet(raw(3, 4), now, &mut io).unwrap();
    assert_eq!(io.take(), vec![], "paused: held");
    io.paused = false;
    s.on_client_packet(raw(4, 4), now, &mut io).unwrap();
    assert_eq!(io.take(), vec![Out::Node(1, 3), Out::Node(1, 4)], "backlog first, order kept");
}

#[test]
fn backlog_drains_when_a_link_reconnects_or_the_pause_lifts() {
    let now = Instant::now();
    let mut io = Mock::new();
    let mut s = session(now);
    s.apply(&routed(1), now, &mut io);
    io.connected.remove(&1);
    s.on_client_packet(raw(1, 4), now, &mut io).unwrap();
    s.poll_flush(now, &mut io);
    assert_eq!(io.take(), vec![]);
    io.connected.insert(1);
    s.poll_flush(now, &mut io);
    assert_eq!(io.take(), vec![Out::Node(1, 1)]);
}

#[test]
fn client_backlog_overflow_and_expiry_are_reported_and_rate_limited() {
    let now = Instant::now();
    let mut io = Mock::new();
    let limits = Limits { client_backlog_bytes: 20, ..Limits::default() };
    let mut s = Session::new(7, 70, limits, now);
    s.on_client_packet(raw(1, 10), now, &mut io).unwrap(); // 12 bytes
    s.on_client_packet(raw(2, 10), now, &mut io).unwrap(); // 24 > 20
    s.on_client_packet(raw(3, 10), now, &mut io).unwrap();
    assert_eq!(io.take(), vec![Out::Event(Event::BacklogOverflow(Which::Client))]);
    s.on_client_packet(raw(4, 10), now + Duration::from_millis(1001), &mut io).unwrap();
    assert_eq!(io.take(), vec![Out::Event(Event::BacklogOverflow(Which::Client))]);

    // Unroutable: the age bound runs; 10 s later the backlog is expired.
    let mut s = session(now);
    s.on_client_packet(raw(1, 4), now, &mut io).unwrap();
    s.maintain(now + Duration::from_secs(9), None, &mut io);
    assert_eq!(io.take(), vec![]);
    s.maintain(now + Duration::from_millis(10_100), None, &mut io);
    s.maintain(now + Duration::from_millis(10_200), None, &mut io);
    assert_eq!(io.take(), vec![Out::Event(Event::BacklogExpired)], "once per report interval");
    s.maintain(now + Duration::from_millis(11_200), None, &mut io);
    assert_eq!(io.take(), vec![Out::Event(Event::BacklogExpired)], "re-reported while it stands");
}

#[test]
fn planned_holds_preserve_reliable_traffic_and_expire_only_state() {
    let now = Instant::now();
    for hold in ["pause", "switch", "attach"] {
        let mut io = Mock::new();
        let mut s = session(now);
        s.apply(&routed(1), now, &mut io);
        io.paused = hold == "pause";
        s.apply(&SessionUpdate {
            switching: Some(hold == "switch"),
            attach_pending: Some(hold == "attach"),
            attached: Some(hold != "attach"),
            buffer_server: Some(true),
            ..routed(1)
        }, now, &mut io);
        for packet in [raw(1, 4), Packet { delivery: Delivery::Unreliable, ..raw(2, 4) }, raw(3, 4)] {
            s.on_client_packet(packet.clone(), now, &mut io).unwrap();
            s.on_node_packet(1, packet, now, &mut io).unwrap();
        }
        s.maintain(now + Duration::from_secs(30), None, &mut io);
        assert!(io.take().is_empty(), "{hold}");
        io.paused = false;
        s.apply(&SessionUpdate { attach_pending: Some(false), ..routed(1) }, now + Duration::from_secs(60), &mut io);
        assert_eq!(io.take_relayed(), vec![
            Out::Client(1), Out::Credit(1, 4 + COST), Out::Credit(1, 4 + COST),
            Out::Client(3), Out::Credit(1, 4 + COST), Out::Node(1, 1), Out::Node(1, 3)
        ], "{hold}");
    }
}

#[test]
fn a_link_outage_still_expires_reliable_traffic_before_flush() {
    let now = Instant::now();
    let mut io = Mock::new();
    let mut s = session(now);
    s.apply(&routed(1), now, &mut io);
    io.connected.remove(&1);
    s.on_client_packet(raw(1, 4), now, &mut io).unwrap();
    io.connected.insert(1);
    s.poll_flush(now + Duration::from_secs(10), &mut io);
    assert_eq!(io.take(), vec![Out::Event(Event::AckBacklog)]);
}

/// T-0357 (2026-10-01 23:44:48): a joining client sends its login once and then waits. Admitted
/// while the gateway was still paused for the boot, its backlog was reported expired 10 s after
/// the login, because only a packet ARRIVING in the hold refreshed the age.
#[test]
fn a_quiet_client_is_not_aged_while_a_hold_stands() {
    let now = Instant::now();
    let at = |ms: u64| now + Duration::from_millis(ms);
    for hold in ["paused", "switching", "attachPending"] {
        let mut io = Mock::new();
        let mut s = session(now);
        match hold {
            "paused" => io.paused = true,
            "switching" => s.apply(&SessionUpdate { switching: Some(true), ..Default::default() }, now, &mut io),
            _ => s.apply(&SessionUpdate { attach_pending: Some(true), ..Default::default() }, now, &mut io),
        }
        s.on_client_packet(game(14, 1), now, &mut io).unwrap(); // the login, then nothing
        io.take();
        for tick in 1..=600 {
            s.maintain(at(tick * 100), None, &mut io);
        }
        assert_eq!(io.take(), vec![], "{hold}: 60 s in the hold, no expiry");
        // The hold ends without the client becoming routable: the age bound runs again, from then.
        io.paused = false;
        s.apply(&SessionUpdate { switching: Some(false), attach_pending: Some(false), ..Default::default() }, at(60_000), &mut io);
        s.maintain(at(69_000), None, &mut io);
        assert_eq!(io.take(), vec![], "{hold}: 9 s after the hold");
        s.maintain(at(70_200), None, &mut io);
        assert_eq!(io.take(), vec![Out::Event(Event::BacklogExpired)], "{hold}: a session that never attaches still expires");
    }
}

/// The hold never hides a dead client: silence is still reported.
#[test]
fn a_hold_does_not_hide_silence() {
    let now = Instant::now();
    let mut io = Mock::new();
    let mut s = session(now);
    s.apply(&SessionUpdate { attach_pending: Some(true), ..Default::default() }, now, &mut io);
    s.on_client_packet(game(14, 1), now, &mut io).unwrap();
    io.take();
    s.maintain(now + Duration::from_secs(181), Some(Duration::from_secs(180)), &mut io);
    assert_eq!(io.take(), vec![Out::Event(Event::Silent)]);
}

#[test]
fn client_messages_are_reported_captured_and_still_relayed() {
    let now = Instant::now();
    let mut io = Mock::new();
    let mut s = session(now);
    s.apply(&routed(1), now, &mut io);
    s.on_client_packet(game(14, 5), now, &mut io).unwrap();
    s.on_client_packet(game(8, 6), now, &mut io).unwrap();
    s.on_client_packet(game(9, 7), now, &mut io).unwrap();
    s.on_client_packet(game(19, 8), now, &mut io).unwrap();
    assert_eq!(
        io.take(),
        vec![
            Out::Event(Event::ClientMessage { message_id: 14, packet: game(14, 5) }),
            Out::Node(1, 5),
            Out::Event(Event::ClientMessage { message_id: 8, packet: game(8, 6) }),
            Out::Node(1, 6),
            Out::Node(1, 7),
            Out::Event(Event::ClientMessage { message_id: 19, packet: game(19, 8) }),
            Out::Node(1, 8),
        ]
    );
    s.apply(&SessionUpdate { link: Some(Some(2)), ..Default::default() }, now, &mut io);
    assert!(s.replay_connect(&mut io));
    assert_eq!(io.take(), vec![Out::Node(2, 5)], "the captured CLIENT_CONNECTED goes to the new link");

    let mut bad = game(14, 9);
    bad.payload[11] ^= 0xFF;
    assert_eq!(s.on_client_packet(bad, now, &mut io), Err(FrameError::Crc));
    assert_eq!(io.take(), vec![], "an invalid client frame is dropped");
}

#[test]
fn node_packets_only_from_the_current_link_and_credit_is_paid() {
    let now = Instant::now();
    let mut io = Mock::new();
    let mut s = session(now);
    s.apply(&routed(1), now, &mut io);
    s.on_node_packet(2, raw(1, 20), now, &mut io).unwrap();
    assert_eq!(io.take(), vec![], "stale link");
    s.on_node_packet(1, raw(2, 20), now, &mut io).unwrap();
    assert_eq!(io.take(), vec![Out::Client(2), Out::Credit(1, 20 + COST)]);

    let mut bad = game(9, 3);
    bad.payload[0] = 0;
    assert_eq!(s.on_node_packet(1, bad, now, &mut io), Err(FrameError::Header), "caller closes the link");

    io.client_connected = false;
    s.on_node_packet(1, raw(4, 20), now, &mut io).unwrap();
    assert_eq!(io.take(), vec![], "client gone: dropped, no credit");
}

#[test]
fn credit_is_withheld_while_the_client_is_congested_and_released_below_the_mark() {
    let now = Instant::now();
    let mut io = Mock::new();
    let mut s = session(now);
    s.apply(&routed(1), now, &mut io);
    io.queue = 4096;
    s.on_node_packet(1, raw(1, 90), now, &mut io).unwrap();
    io.queue = 4000; // below the withhold mark, but the episode has started: still withheld
    s.on_node_packet(1, raw(2, 40), now, &mut io).unwrap();
    assert_eq!(io.take(), vec![], "the transport has enough");
    s.maintain(now + Duration::from_millis(100), None, &mut io);
    let waited = Out::Event(Event::Waited { packets: 2, longest_ms: 100, ms: 100 });
    assert_eq!(io.take(), vec![Out::Client(1), Out::Client(2), waited], "not below 3072 yet");
    assert_eq!(s.status(now).withheld_credit, 130 + 2 * COST as i64);
    io.queue = 3071;
    s.maintain(now + Duration::from_millis(200), None, &mut io);
    assert_eq!(io.take(), vec![Out::Credit(1, 130 + 2 * COST)]);
    s.on_node_packet(1, raw(3, 0), now, &mut io).unwrap();
    assert_eq!(io.take(), vec![Out::Client(3), Out::Credit(1, 1 + COST)]);

    io.queue = 5000;
    s.on_node_packet(1, raw(4, 0), now, &mut io).unwrap();
    io.take();
    let mut at = now;
    for queue in (4100..5000).rev() {
        io.queue = queue;
        at += Duration::from_millis(100);
        s.maintain(at, None, &mut io);
    }
    assert_eq!(io.take(), vec![], "congested for 90 s, but it moves");
    s.maintain(at + Duration::from_secs(10), None, &mut io);
    assert_eq!(io.take(), vec![Out::Event(Event::AckBacklog)], "nothing left the queue for 10 s");
}

/// SE-3133: many small packets, more than the client's transport takes, reached it at once and cost the client the
/// connection. After the reconnect the same came again.
#[test]
fn a_flood_waits_in_order_and_never_overflows_the_transport() {
    let start = Instant::now();
    let mut io = Mock { fills: true, ..Mock::new() };
    let mut s = session(start);
    s.apply(&routed(1), start, &mut io);
    let (mut now, mut sent, mut most) = (start, 0usize, 0);
    let mut got = Vec::new();
    let mut credit = [0i64; 3];
    let mut flood = |s: &mut Session, io: &mut Mock, link, count, now| {
        for _ in 0..count {
            s.on_node_packet(link, raw(sent as u8, 1), now, io).unwrap();
            sent += 1;
        }
    };
    // The node lets go of the client: all that waited there comes at once, and then the next node's window.
    flood(&mut s, &mut io, 1, 20_000, now);
    s.on_node_packet(1, game(9, 99), now, &mut io).unwrap();
    assert_eq!(io.out.pop(), Some(Out::Client(99)), "states don't wait");
    s.apply(&SessionUpdate { switching: Some(true), buffer_server: Some(true), link: Some(Some(2)), ..Default::default() }, now, &mut io);
    flood(&mut s, &mut io, 2, 10_000, now);
    s.apply(&routed(2), now, &mut io);
    // 64 packets per round trip of 250 ms: two minutes.
    while got.len() < 30_000 || io.queue > 0 {
        most = most.max(io.queue);
        for out in io.take_relayed() {
            match out {
                Out::Client(tag) => got.push(tag),
                Out::Credit(link, bytes) => credit[link as usize] += bytes as i64,
                other => panic!("{other:?} after {} packets", got.len()),
            }
        }
        now += Duration::from_millis(100);
        io.queue -= io.queue.min(25);
        s.maintain(now, None, &mut io);
    }
    for out in io.take_relayed() {
        if let Out::Credit(link, bytes) = out {
            credit[link as usize] += bytes as i64;
        }
    }
    assert!(most <= 4096, "{most} packets in the transport");
    assert!(got.iter().enumerate().all(|(i, tag)| *tag == i as u8), "in order");
    assert_eq!(credit[2], 10_000 * (1 + COST as i64), "the node that serves the client now gets all of its credit back");
    assert!(credit[1] < 5000 * (1 + COST as i64), "the one before gets none for what waited: {}", credit[1]);
}

#[test]
fn join_suppression_and_duplicate_server_data() {
    let now = Instant::now();
    let mut io = Mock::new();
    let mut s = session(now);
    s.apply(&routed(1), now, &mut io);
    s.apply(&SessionUpdate { suppress_join: Some(true), ..Default::default() }, now, &mut io);
    s.on_node_packet(1, game(12, 1), now, &mut io).unwrap();
    assert_eq!(io.take(), vec![Out::Client(1), Out::Credit(1, 12 + COST)], "no type table yet: the join sequence passes");
    s.on_node_packet(1, game(6, 2), now, &mut io).unwrap();
    s.on_node_packet(1, game(6, 3), now, &mut io).unwrap();
    for id in [2, 12, 13, 20] {
        s.on_node_packet(1, game(id, 4), now, &mut io).unwrap();
    }
    s.on_node_packet(1, game(21, 5), now, &mut io).unwrap();
    assert_eq!(
        io.take(),
        vec![Out::Client(2), Out::Credit(1, 12 + COST), Out::Event(Event::DuplicateServerData), Out::Client(5), Out::Credit(1, 12 + COST)]
    );
    assert_eq!(s.status(now).duplicate_server_data, 1);
    s.apply(&SessionUpdate { reset_type_table: true, ..Default::default() }, now, &mut io);
    s.on_node_packet(1, game(6, 6), now, &mut io).unwrap();
    assert_eq!(io.take(), vec![Out::Client(6), Out::Credit(1, 12 + COST)]);
}

#[test]
fn server_packets_buffer_during_a_switch_then_flush_or_discard() {
    let now = Instant::now();
    let mut io = Mock::new();
    let mut s = session(now);
    s.apply(&routed(1), now, &mut io);
    let switch = SessionUpdate {
        link: Some(Some(2)),
        attached: Some(false),
        switching: Some(true),
        buffer_server: Some(true),
        suppress_join: Some(true),
        validation_link: Some(Some(2)),
        ..Default::default()
    };
    s.apply(&switch, now, &mut io);
    s.on_node_packet(1, raw(1, 4), now, &mut io).unwrap();
    s.on_node_packet(2, game(7, 2), now, &mut io).unwrap();
    s.on_node_packet(2, game(7, 3), now, &mut io).unwrap();
    assert_eq!(io.take(), vec![Out::Event(Event::TargetReady { link: 2 })], "one report per arming; nothing to the client");
    s.apply(&switch, now, &mut io);
    s.on_node_packet(2, game(7, 4), now, &mut io).unwrap();
    assert_eq!(io.take(), vec![Out::Event(Event::TargetReady { link: 2 })], "re-armed by the next update");

    s.apply(
        &SessionUpdate {
            attached: Some(true),
            switching: Some(false),
            buffer_server: Some(false),
            flush_server: true,
            ..Default::default()
        },
        now,
        &mut io,
    );
    assert_eq!(
        io.take_relayed(),
        vec![Out::Client(2), Out::Credit(2, 12 + COST), Out::Client(3), Out::Credit(2, 12 + COST), Out::Client(4), Out::Credit(2, 12 + COST)]
    );

    s.apply(&SessionUpdate { buffer_server: Some(true), ..Default::default() }, now, &mut io);
    s.on_node_packet(2, raw(5, 4), now, &mut io).unwrap();
    s.apply(&SessionUpdate { buffer_server: Some(false), discard_server: true, flush_server: true, ..Default::default() }, now, &mut io);
    assert_eq!(io.take(), vec![], "discarded before the flush");

    let limits = Limits { server_backlog_bytes: 10, ..Limits::default() };
    let mut s = Session::new(7, 70, limits, now);
    s.apply(&routed(1), now, &mut io);
    s.apply(&SessionUpdate { buffer_server: Some(true), ..Default::default() }, now, &mut io);
    s.on_node_packet(1, raw(1, 20), now, &mut io).unwrap();
    assert_eq!(io.take(), vec![Out::Event(Event::BacklogOverflow(Which::Server))]);
}

/// T-0296 r3: ClusterRegistry ends a switch with TWO updates (`FlushServerBacklog`, then the
/// `BufferServerPackets = false` setter): the first flushes while `bufferServer` is still true, the
/// second clears the flag without a flush. A node packet between the two was buffered and then
/// stranded: lost to the client, and replayed stale at the next switch's flush.
#[test]
fn a_node_packet_between_the_flush_and_the_unbuffer_is_not_stranded() {
    let now = Instant::now();
    let mut io = Mock::new();
    let mut s = session(now);
    s.apply(&routed(1), now, &mut io);
    s.apply(&SessionUpdate { buffer_server: Some(true), ..Default::default() }, now, &mut io);
    s.on_node_packet(1, raw(1, 4), now, &mut io).unwrap();
    s.apply(&SessionUpdate { buffer_server: Some(true), flush_server: true, ..Default::default() }, now, &mut io);
    assert_eq!(io.take(), vec![Out::Client(1), Out::Credit(1, 4 + COST)]);
    s.on_node_packet(1, raw(2, 4), now, &mut io).unwrap();
    assert_eq!(io.take(), vec![], "still buffering");
    s.apply(&SessionUpdate { buffer_server: Some(false), ..Default::default() }, now, &mut io);
    s.on_node_packet(1, raw(3, 4), now, &mut io).unwrap();
    assert_eq!(
        io.take(),
        vec![Out::Client(2), Out::Credit(1, 4 + COST), Out::Client(3), Out::Credit(1, 4 + COST)],
        "the packet between the two updates reaches the client, in order"
    );
    assert_eq!(s.status(now).server_backlog_packets, 0);

    // A discard still wins: what was held for a switch that did not commit is dropped, not released.
    s.apply(&SessionUpdate { buffer_server: Some(true), ..Default::default() }, now, &mut io);
    s.on_node_packet(1, raw(4, 4), now, &mut io).unwrap();
    s.apply(&SessionUpdate { buffer_server: Some(true), discard_server: true, ..Default::default() }, now, &mut io);
    s.apply(&SessionUpdate { buffer_server: Some(false), ..Default::default() }, now, &mut io);
    assert_eq!(io.take(), vec![]);
}

/// A pending join (C# ignores `backlogExpired` until the ticket is validated) still goes silent:
/// the expired backlog must not hide the silence check (StartSessionMaintenance falls through).
#[test]
fn an_expired_backlog_does_not_hide_silence() {
    let now = Instant::now();
    let mut io = Mock::new();
    let mut s = session(now);
    s.on_client_packet(game(14, 1), now, &mut io).unwrap();
    io.take();
    let limit = Some(Duration::from_secs(180));
    s.maintain(now + Duration::from_secs(181), limit, &mut io);
    let events = io.take();
    assert!(events.contains(&Out::Event(Event::BacklogExpired)), "{events:?}");
    assert!(events.contains(&Out::Event(Event::Silent)), "{events:?}");
}

#[test]
fn silence_is_reported_only_where_asked() {
    let now = Instant::now();
    let mut io = Mock::new();
    let mut s = session(now);
    s.maintain(now + Duration::from_secs(600), None, &mut io);
    assert_eq!(io.take(), vec![]);
    let limit = Some(Duration::from_secs(180));
    s.maintain(now + Duration::from_secs(179), limit, &mut io);
    assert_eq!(io.take(), vec![]);
    s.maintain(now + Duration::from_secs(180), limit, &mut io);
    s.maintain(now + Duration::from_secs(181), limit, &mut io);
    assert_eq!(io.take(), vec![Out::Event(Event::Silent)]);
}

#[test]
fn oversized_credit_is_paid_in_int_slices() {
    let mut io = Mock::new();
    send_credit(&mut io, 1, 7, i32::MAX as i64 + 5);
    assert_eq!(io.take(), vec![Out::Credit(1, i32::MAX), Out::Credit(1, 5)]);
}

#[test]
fn both_directions_discard_old_state_and_refund_node_credit() {
    let now = Instant::now();
    let mut io = Mock::new();
    let mut s = session(now);
    let state = |tag| Packet { delivery: Delivery::Unreliable, ..raw(tag, 20) };
    s.apply(&SessionUpdate { switching: Some(true), buffer_server: Some(true), ..routed(1) }, now, &mut io);
    for (tag, ms) in [(1, 0), (2, 1)] {
        let at = now + Duration::from_millis(ms);
        s.on_client_packet(state(tag), at, &mut io).unwrap();
        s.on_node_packet(1, state(tag), at, &mut io).unwrap();
    }
    s.apply(&routed(1), now + Duration::from_millis(500), &mut io);
    assert_eq!(io.take_relayed(), vec![Out::Credit(1, 20 + COST), Out::Client(2), Out::Credit(1, 20 + COST), Out::Node(1, 2)]);
}

#[test]
fn reliable_backlogs_have_packet_limits_even_for_tiny_messages() {
    let now = Instant::now();
    let mut io = Mock::new();
    let mut s = session(now);
    for _ in 0..=backlog::HELD_CLIENT_PACKETS {
        s.on_client_packet(raw(1, 1), now, &mut io).unwrap();
    }
    assert_eq!(s.status(now).client_backlog_packets, backlog::HELD_CLIENT_PACKETS);
    assert_eq!(io.take(), vec![Out::Event(Event::BacklogOverflow(Which::Client))]);
    let mut s = session(now);
    s.apply(&routed(1), now, &mut io);
    io.queue = 4096;
    for _ in 0..=backlog::SERVER_PACKETS {
        s.on_node_packet(1, raw(1, 1), now, &mut io).unwrap();
    }
    assert_eq!(s.status(now).waiting_packets, backlog::SERVER_PACKETS);
    assert_eq!(io.take(), vec![Out::Event(Event::BacklogOverflow(Which::Server))]);
}

/// SE-3098: the end of a switch tells what of the node being left came late, and what was held.
#[test]
fn switch_end_reports_late_and_held_packets() {
    let now = Instant::now();
    let mut io = Mock::new();
    let mut s = session(now);
    s.apply(&routed(1), now, &mut io);
    s.on_node_packet(1, raw(1, 4), now, &mut io).unwrap();
    let switching = |value| SessionUpdate { switching: Some(value), ..Default::default() };
    let hold = |value| SessionUpdate { buffer_server: Some(value), ..Default::default() };
    s.apply(&switching(true), now, &mut io);
    s.on_node_packet(1, raw(2, 4), now, &mut io).unwrap();
    s.on_node_packet(1, game(9, 3), now, &mut io).unwrap();
    s.apply(&hold(true), now, &mut io);
    s.on_node_packet(1, raw(4, 4), now, &mut io).unwrap();
    s.apply(&SessionUpdate { link: Some(Some(2)), ..Default::default() }, now, &mut io);
    s.on_node_packet(2, raw(5, 4), now, &mut io).unwrap();
    io.take();
    s.apply(&switching(false), now + Duration::from_millis(40), &mut io);
    let ended = io.take();
    assert_eq!(ended, vec![Out::Event(Event::SwitchPackets { late_sent: 1, late_held: 1, held: 2, held_ms: 40 })]);
    s.apply(&hold(false), now, &mut io);
    io.take();
    s.apply(&switching(true), now, &mut io);
    s.apply(&switching(false), now, &mut io);
    assert_eq!(io.take(), vec![], "no packet during the switch, no report");
}
