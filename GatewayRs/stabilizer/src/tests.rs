//! A client and a server engine over a simulated link, as the plugin's `Tests/StabilizerTests`:
//! game traffic with and without the stabilizer, compared per direction.

use std::cmp::Reverse;
use std::collections::{BinaryHeap, HashSet};

use crate::wire::{self, GAME_PACKET_MAGIC, MAGIC};
use crate::{Engine, Mode, Settings, Transport};

struct Rng(u64);

impl Rng {
    fn f64(&mut self) -> f64 {
        let mut x = self.0;
        x ^= x << 13;
        x ^= x >> 7;
        x ^= x << 17;
        self.0 = x;
        (x >> 11) as f64 / (1u64 << 53) as f64
    }
}

/// One direction of the link.
#[derive(Clone, Default)]
struct Link {
    base_ms: f64,
    /// Extra delay, exponential with this mean: reorders packets.
    jitter_ms: f64,
    loss: f64,
    duplicate: f64,
}

impl Link {
    fn delay(&self, r: &mut Rng) -> f64 {
        self.base_ms + if self.jitter_ms > 0.0 { -self.jitter_ms * (1.0 - r.f64()).ln() } else { 0.0 }
    }
}

const CLIENT: usize = 0;
const SERVER: usize = 1;
const CLIENT_ID: u64 = 1;
const SERVER_ID: u64 = 100;

#[derive(Default)]
struct Side {
    engine: Option<Engine>,
    out: Link,
    /// Unreliable game packets handed to the game: (counter, sent, received).
    received: Vec<(u32, f64, f64)>,
    sent_times: Vec<f64>,
    reliable_sent: u32,
    reliable_received: u32,
    reliable_out_of_order: u32,
    counter: u32,
    last_reliable: f64,
    wire_bytes: usize,
    /// Stabilizer packets that reached a side without an engine (dropped there as malformed).
    foreign: usize,
}

/// Collects what an engine call sends and delivers.
#[derive(Default)]
struct Calls {
    sends: Vec<(Vec<u8>, bool)>,
    deliveries: Vec<Vec<u8>>,
}

impl Transport for Calls {
    fn send(&mut self, _peer: u64, data: &[u8], reliable: bool, _channel: u8) {
        self.sends.push((data.to_vec(), reliable));
    }
    fn deliver(&mut self, _peer: u64, data: &[u8], _channel: u8, _reliable: bool) {
        self.deliveries.push(data.to_vec());
    }
}

struct Sim {
    now: f64,
    order: u64,
    rng: Rng,
    events: BinaryHeap<Reverse<(u64, u64, usize)>>,
    payloads: std::collections::HashMap<u64, Vec<u8>>,
    sides: [Side; 2],
}

impl Sim {
    fn peer_of(side: usize) -> u64 {
        if side == CLIENT { SERVER_ID } else { CLIENT_ID }
    }

    /// Puts a datagram on the wire from `side`. Reliable: never lost, kept in order, and each loss
    /// costs a resend after a timeout that doubles, as in real transports.
    fn transmit(&mut self, side: usize, data: Vec<u8>, reliable: bool) {
        let link = self.sides[side].out.clone();
        self.sides[side].wire_bytes += data.len();
        let to = 1 - side;
        if reliable {
            let mut t = self.now + link.delay(&mut self.rng);
            let mut timeout = 2.0 * link.base_ms + 50.0;
            while self.rng.f64() < link.loss {
                t += timeout;
                timeout *= 2.0;
            }
            let side = &mut self.sides[side];
            side.last_reliable = side.last_reliable.max(t);
            let at = side.last_reliable;
            self.at(at, to, data);
            return;
        }
        if self.rng.f64() < link.loss {
            return;
        }
        let at = self.now + link.delay(&mut self.rng);
        if self.rng.f64() < link.duplicate {
            let again = self.now + link.delay(&mut self.rng);
            self.at(again, to, data.clone());
        }
        self.at(at, to, data);
    }

    fn at(&mut self, time: f64, to: usize, data: Vec<u8>) {
        self.order += 1;
        self.payloads.insert(self.order, data);
        self.events.push(Reverse(((time * 1000.0) as u64, self.order, to)));
    }

    fn flush(&mut self, side: usize, calls: Calls) {
        for data in calls.deliveries {
            self.deliver(side, &data);
        }
        for (data, reliable) in calls.sends {
            self.transmit(side, data, reliable);
        }
    }

    /// The game of `side` sends a packet: `[206][reliable][..][counter:4 at 8][..]`.
    fn game_send(&mut self, side: usize, size: usize, reliable: bool) {
        let s = &mut self.sides[side];
        let mut data = vec![0u8; size.max(20)];
        data[0] = GAME_PACKET_MAGIC;
        data[1] = reliable as u8;
        let counter = if reliable {
            s.reliable_sent += 1;
            s.reliable_sent - 1
        } else {
            s.sent_times.push(self.now);
            s.counter += 1;
            s.counter - 1
        };
        data[8..12].copy_from_slice(&counter.to_le_bytes());
        data[12..20].copy_from_slice(&self.now.to_le_bytes());
        let mut calls = Calls::default();
        let wrapped = match &mut s.engine {
            Some(engine) => engine.try_send(Self::peer_of(side), &data, !reliable, 2, self.now, &mut calls),
            None => false,
        };
        if !wrapped {
            calls.sends.push((data, reliable));
        }
        self.flush(side, calls);
    }

    fn receive(&mut self, side: usize, data: Vec<u8>) {
        let now = self.now;
        let peer = Self::peer_of(side);
        let mut calls = Calls::default();
        let s = &mut self.sides[side];
        if data[0] == MAGIC {
            match &mut s.engine {
                Some(engine) => engine.on_packet(peer, &data, 2, now, &mut calls),
                None => s.foreign += 1,
            }
        } else {
            if let Some(engine) = &mut s.engine {
                engine.on_game_packet(peer, now);
            }
            calls.deliveries.push(data);
        }
        self.flush(side, calls);
    }

    fn deliver(&mut self, side: usize, data: &[u8]) {
        let s = &mut self.sides[side];
        let counter = u32::from_le_bytes(data[8..12].try_into().unwrap());
        if data[1] != 0 {
            if counter != s.reliable_received {
                s.reliable_out_of_order += 1;
            }
            s.reliable_received += 1;
            return;
        }
        let sent = f64::from_le_bytes(data[12..20].try_into().unwrap());
        s.received.push((counter, sent, self.now));
    }

    fn tick(&mut self, side: usize) {
        let mut calls = Calls::default();
        if let Some(engine) = &mut self.sides[side].engine {
            engine.tick(self.now, &mut calls);
        }
        self.flush(side, calls);
    }
}

struct Quality {
    sent: usize,
    unique: usize,
    duplicates: usize,
    out_of_order: usize,
}

impl Quality {
    fn delivered(&self) -> f64 {
        self.unique as f64 / self.sent.max(1) as f64
    }
    fn in_order(&self) -> f64 {
        (self.unique - self.out_of_order) as f64 / self.sent.max(1) as f64
    }
}

impl std::fmt::Display for Quality {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "delivered {:6.2}%  dup {}  ooo {}", self.delivered() * 100.0, self.duplicates, self.out_of_order)
    }
}

/// What `receiver` got of what the other side sent between `from` and `to` ms.
fn measure(sim: &Sim, receiver: usize, from: f64, to: f64) -> Quality {
    let sent = sim.sides[1 - receiver].sent_times.iter().filter(|&&t| t >= from && t < to).count();
    let mut seen = HashSet::new();
    let mut q = Quality { sent, unique: 0, duplicates: 0, out_of_order: 0 };
    let mut last = None;
    for &(counter, sent, _) in &sim.sides[receiver].received {
        if sent < from || sent >= to {
            continue;
        }
        if !seen.insert(counter) {
            q.duplicates += 1;
            continue;
        }
        if last.is_some_and(|last| counter < last) {
            q.out_of_order += 1;
        }
        last = Some(last.map_or(counter, |l: u32| l.max(counter)));
    }
    q.unique = seen.len();
    q
}

struct Run {
    sim: Sim,
    down: Quality,
    up: Quality,
}

fn run(up: Link, down: Link, client: bool, server: bool, settings: Option<Settings>, seconds: f64) -> Run {
    let mut sides: [Side; 2] = Default::default();
    sides[CLIENT].out = up;
    sides[SERVER].out = down;
    if client {
        let mut engine = Engine::new(false);
        engine.server_peer = SERVER_ID;
        engine.settings = settings.unwrap_or_default();
        sides[CLIENT].engine = Some(engine);
    }
    if server {
        sides[SERVER].engine = Some(Engine::new(true));
    }
    let mut sim = Sim { now: 0.0, order: 0, rng: Rng(0x5EED_1234_ABCD_0001), events: BinaryHeap::new(), payloads: Default::default(), sides };
    let mut traffic = Rng(0x0BAD_CAFE_1234_5678);
    // The client sends its state at 60 Hz, the server three state packets per tick and a reliable
    // event twice a second.
    let (mut next_frame, mut next_event, mut next_tick) = (0.0, 0.0, 0.0);
    let end = seconds * 1000.0;
    loop {
        let event = sim.events.peek().map(|Reverse((t, _, _))| *t as f64 / 1000.0);
        let t = event.map_or(next_tick, |e: f64| e.min(next_tick));
        if t > end {
            break;
        }
        sim.now = t;
        if event.is_some_and(|e| e <= next_tick) {
            let Reverse((_, order, to)) = sim.events.pop().unwrap();
            let data = sim.payloads.remove(&order).unwrap();
            sim.receive(to, data);
            continue;
        }
        if sim.now >= next_frame {
            next_frame += 1000.0 / 60.0;
            sim.game_send(CLIENT, 100 + (traffic.f64() * 60.0) as usize, false);
            for _ in 0..3 {
                sim.game_send(SERVER, 300 + (traffic.f64() * 800.0) as usize, false);
            }
        }
        if sim.now >= next_event {
            next_event += 500.0;
            sim.game_send(SERVER, 200, true);
            sim.game_send(CLIENT, 60, true);
        }
        sim.tick(CLIENT);
        sim.tick(SERVER);
        next_tick += 2.0;
    }
    let (from, to) = (10_000.0, end - 3000.0);
    let down = measure(&sim, CLIENT, from, to);
    let up = measure(&sim, SERVER, from, to);
    Run { sim, down, up }
}

/// The mechanisms at full strength, as the plugin's scenario tests use them: the jitter buffer
/// on Auto and reordering waiting until the late limit.
fn mechanisms() -> Settings {
    Settings { jitter: Mode::Auto, max_hold_ms: -1, ..Settings::default() }
}

fn lossy(loss: f64) -> Link {
    Link { base_ms: 30.0, jitter_ms: 3.0, loss, duplicate: 0.0 }
}

fn report(name: &str, baseline: &Run, stabilized: &Run) {
    eprintln!("{name}\n  down without: {}\n  down with:    {}\n  up without:   {}\n  up with:      {}", baseline.down, stabilized.down, baseline.up, stabilized.up);
}

fn confirmed(run: &Run) -> bool {
    run.sim.sides[CLIENT].engine.as_ref().and_then(|e| e.session(SERVER_ID)).is_some_and(|s| s.confirmed)
}

fn server_session(run: &Run) -> &crate::Session {
    run.sim.sides[SERVER].engine.as_ref().unwrap().session(CLIENT_ID).expect("the server has a session")
}

/// Reliable packets reach the game once each and in order, all of them, both ways.
fn assert_reliable_intact(run: &Run) {
    for side in [CLIENT, SERVER] {
        let s = &run.sim.sides[side];
        assert_eq!(s.reliable_out_of_order, 0, "reliable packets out of order or repeated");
        let sent = run.sim.sides[1 - side].reliable_sent;
        assert!(s.reliable_received + 2 >= sent && s.reliable_received <= sent, "reliable packets: {} of {sent} arrived", s.reliable_received);
    }
}

#[test]
fn perfect_link_adds_nothing() {
    let link = Link { base_ms: 20.0, ..Link::default() };
    let s = run(link.clone(), link, true, true, Some(mechanisms()), 30.0);
    assert!(confirmed(&s));
    assert_eq!(s.down.delivered(), 1.0);
    assert_eq!(s.up.delivered(), 1.0);
    assert_eq!(server_session(&s).stats().parity_sent, 0);
    assert_reliable_intact(&s);
}

#[test]
fn loss_5_percent_is_rebuilt() {
    let baseline = run(lossy(0.05), lossy(0.05), false, false, None, 60.0);
    let s = run(lossy(0.05), lossy(0.05), true, true, Some(mechanisms()), 60.0);
    report("loss 5%", &baseline, &s);
    assert!(confirmed(&s));
    assert!(baseline.down.delivered() < 0.96);
    assert!(s.down.delivered() > 0.993 && s.up.delivered() > 0.993, "FEC should deliver over 99.3% both ways");
    assert!(server_session(&s).stats().recovered > 0 && server_session(&s).fec_on());
    assert_reliable_intact(&s);
}

#[test]
fn loss_20_percent_is_rebuilt() {
    let s = run(lossy(0.2), lossy(0.2), true, true, Some(mechanisms()), 60.0);
    assert!(confirmed(&s));
    assert!(s.down.delivered() > 0.99 && s.up.delivered() > 0.97, "down {} up {}", s.down, s.up);
    assert!(server_session(&s).racing_on(), "reliable packets are raced at 20% loss");
    assert_reliable_intact(&s);
}

#[test]
fn reordered_and_duplicated_packets_come_out_in_order_once() {
    let link = Link { base_ms: 10.0, jitter_ms: 15.0, loss: 0.0, duplicate: 0.1 };
    let baseline = run(link.clone(), link.clone(), false, false, None, 60.0);
    let s = run(link.clone(), link, true, true, Some(mechanisms()), 60.0);
    report("reorder + dup", &baseline, &s);
    assert!(baseline.down.out_of_order > 0 && baseline.down.duplicates > 0);
    assert_eq!((s.down.out_of_order, s.down.duplicates, s.up.out_of_order, s.up.duplicates), (0, 0, 0, 0));
    assert_reliable_intact(&s);
}

/// The ticket's case: loss, reordering and jitter together, with the default settings.
#[test]
fn lossy_reordering_jittery_link_with_defaults() {
    let link = Link { base_ms: 40.0, jitter_ms: 10.0, loss: 0.1, duplicate: 0.05 };
    let baseline = run(link.clone(), link.clone(), false, false, None, 60.0);
    let s = run(link.clone(), link, true, true, None, 60.0);
    report("loss 10%, jitter 10 ms, dup 5%", &baseline, &s);
    assert!(confirmed(&s));
    for (b, q) in [(&baseline.down, &s.down), (&baseline.up, &s.up)] {
        assert_eq!((q.out_of_order, q.duplicates), (0, 0));
        assert!(q.delivered() > b.in_order() + 0.03, "in order {:.3} without, {:.3} with", b.in_order(), q.delivered());
    }
    assert!(server_session(&s).stats().recovered > 0);
    assert_reliable_intact(&s);
}

#[test]
fn client_without_the_plugin_stays_plain() {
    let s = run(lossy(0.05), lossy(0.05), false, true, None, 20.0);
    let server = s.sim.sides[SERVER].engine.as_ref().unwrap();
    assert!(server.is_empty(), "no session without a Hello");
    assert_eq!(s.sim.sides[CLIENT].foreign, 0, "the server sent nothing of ours");
    assert!(s.up.delivered() > 0.9 && s.down.delivered() > 0.9);
    assert_reliable_intact(&s);
}

#[test]
fn server_without_the_stabilizer_never_confirms() {
    let s = run(lossy(0.0), lossy(0.0), true, false, None, 20.0);
    assert!(!confirmed(&s));
    let hellos = s.sim.sides[SERVER].foreign;
    assert!((1..=10).contains(&hellos), "the client gives up after 10 Hellos, sent {hellos}");
    assert_eq!(s.up.delivered(), 1.0);
}

#[test]
fn disabled_server_answers_no_hello() {
    let mut sides_engine = Engine::new(true);
    sides_engine.enabled = false;
    let mut hello = vec![MAGIC, wire::HELLO, wire::VERSION, 1, 0, 0, 0];
    Settings::default().write(&mut hello);
    let mut calls = Calls::default();
    sides_engine.on_packet(7, &hello, 2, 0.0, &mut calls);
    assert!(calls.sends.is_empty() && sides_engine.is_empty());
    sides_engine.enabled = true;
    sides_engine.on_packet(7, &hello, 2, 0.0, &mut calls);
    assert_eq!(calls.sends.len(), 1, "a HelloAck");
    assert_eq!(&calls.sends[0].0[..7], &[MAGIC, wire::HELLO_ACK, wire::VERSION, 1, 0, 0, 0]);
    assert_eq!(calls.sends[0].0[7], wire::RELIABLE_FLAG);
    // Switching off leaves the running session alone.
    sides_engine.enabled = false;
    sides_engine.tick(10.0, &mut calls);
    assert!(sides_engine.session(7).is_some());
}

/// The Hello settings block, byte for byte as the plugin's `StabilizerSettings.Write` lays out
/// its defaults.
#[test]
fn settings_wire_format() {
    let mut bytes = Vec::new();
    Settings::default().write(&mut bytes);
    assert_eq!(bytes, [0, 2, 0, 0, 10, 0, 144, 1, 10, 50, 0, 50, 0, 30, 0, 100, 0, 136, 19, 3, 71, 0, 1, 11]);
    // The Kalman ratio travels in tenths.
    assert_eq!(Settings::read(&bytes), Settings { kalman_ratio: 7.1, ..Settings::default() });
    let mut limited = Settings { max_copies: 9, max_delay_ms: 5000, ..Settings::default() };
    limited.clamp(Some(&crate::Limits { allow_reliable: false, ..crate::Limits::default() }));
    assert_eq!((limited.max_copies, limited.max_delay_ms, limited.reliable), (4, 1000, Mode::Off));
}

#[test]
fn reliable_originals_cannot_bypass_reorder_limits() {
    for (count, size) in [(4096, 8), (16, 1024 * 1024)] {
        let mut session = crate::session::Session::new(1, 1, Settings::default(), 0.0);
        let mut tx = Calls::default();
        let mut frame = vec![0; wire::RELIABLE_HEADER + size];
        frame[..2].copy_from_slice(&[MAGIC, wire::RELIABLE]);
        session.on_packet(&frame, 2, 0.0, &mut tx, 1100);
        for seq in 2u32..=count + 2 {
            frame[2..6].copy_from_slice(&seq.to_le_bytes());
            session.on_packet(&frame, 2, 1.0, &mut tx, 1100);
            assert_eq!(session.needs_reconnect(), seq == count + 2);
        }
        frame[2..6].copy_from_slice(&1u32.to_le_bytes());
        session.on_packet(&frame, 2, 2.0, &mut tx, 1100);
        assert_eq!(tx.deliveries.len(), 1);
    }
}

#[test]
fn a_late_original_cannot_release_an_expired_gap_between_ticks() {
    let mut session = crate::session::Session::new(1, 1, Settings::default(), 0.0);
    let mut tx = Calls::default();
    for (seq, at) in [(0, 0.0), (2, 1.0), (1, 60001.0)] {
        session.on_packet(&[MAGIC, wire::RELIABLE, seq, 0, 0, 0, 1], 2, at, &mut tx, 1100);
    }
    assert!(session.needs_reconnect());
    assert_eq!(tx.deliveries.len(), 1);
}

#[test]
fn scheduled_copies_are_bounded_and_do_not_replay_after_a_pause() {
    let mut session = crate::session::Session::new(1, 1, Settings::default(), 0.0);
    let mut tx = Calls::default();
    let mut sender = crate::stream::StreamSender::new(2);
    for _ in 0..5000 {
        sender.send(&mut session.core, &mut tx, &[1], 0.0, 0, 2, false);
    }
    assert_eq!(session.core.scheduled.len(), 4096);
    session.tick(500.0, true, &mut tx);
    assert!(session.core.scheduled.is_empty());
    assert_eq!(session.stats().copies_sent, 0);
}

#[test]
fn first_transport_packet_discards_obsolete_raced_copies_across_wrap() {
    use crate::reliable::ReliableReceiver;
    let mut session = crate::session::Session::new(1, 1, Settings::default(), 0.0);
    let mut tx = Calls::default();
    let mut out = Vec::new();
    for (old, first) in [(7u32, 8u32), (u32::MAX, 0)] {
        let mut receiver = ReliableReceiver::new(2);
        session.core.now = 0.0;
        receiver.on_copy(&mut session.core, old, &[0], &mut out);
        session.core.now = 58000.0;
        receiver.on_copy(&mut session.core, first + 2, &[3], &mut out);
        receiver.on_transport(&mut session.core, first, &[1], &mut out);
        receiver.tick(&mut session.core, &mut tx, 60001.0);
        assert!(!receiver.needs_reconnect);
        session.core.now = 60002.0;
        receiver.on_transport(&mut session.core, first + 1, &[2], &mut out);
        assert_eq!(out, vec![vec![1], vec![2], vec![3]]);
        receiver.tick(&mut session.core, &mut tx, 80000.0);
        assert!(!receiver.needs_reconnect);
        out.clear();
    }
}
