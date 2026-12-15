//! The stabilized link with one peer (the plugin's `Session.cs`).

use std::collections::{BTreeMap, HashMap, VecDeque};

use crate::estimators::{DelayEstimator, Kalman, LossEstimator};
use crate::reliable::ReliableReceiver;
use crate::stream::{StreamReceiver, StreamSender};
use crate::wire::*;
use crate::{Transport, fec, wire_time};

const UPDATE_INTERVAL_MS: f64 = 250.0;
const HELLO_INTERVAL_MS: f64 = 1000.0;
const HELLO_ATTEMPTS: u32 = 10;
/// Duplicates cost two to four times the bandwidth: they start only after the loss stayed high
/// for this many updates (2 s).
const DUPLICATE_CONFIRM_UPDATES: u32 = 8;

pub(crate) const STATE_MS: f64 = 500.0;
pub(crate) const MAX_QUEUED: usize = 4096;

/// Recent reliable packets, for the peer to ask for again.
const KEPT_PACKETS: usize = 8192;
const KEPT_BYTES: usize = 16 << 20;
/// A packet too large to race goes again through the transport only once it is this overdue.
const TRANSPORT_RESEND_MS: f64 = 5000.0;
const MAX_RACED_BYTES: usize = 64 << 10;
const FRAGMENT_RESEND_MS: f64 = 250.0;

#[derive(Debug, Default, Clone)]
pub struct Stats {
    pub data_sent: i64,
    pub parity_sent: i64,
    pub copies_sent: i64,
    pub data_received: i64,
    pub duplicates: i64,
    pub out_of_order: i64,
    pub late: i64,
    pub lost: i64,
    pub recovered: i64,
    pub delivered: i64,
    pub corrections: i64,
    pub reliable_sent: i64,
    pub reliable_copies: i64,
    pub reliable_delivered: i64,
    pub reliable_raced: i64,
    pub reliable_duplicates: i64,
    pub resends_asked: i64,
    pub resends_sent: i64,
}

fn switch(mode: Mode, current: bool, turn_on: bool, turn_off: bool) -> bool {
    match mode {
        Mode::On => true,
        Mode::Off => false,
        Mode::Auto => {
            if current {
                !turn_off
            } else {
                turn_on
            }
        }
    }
}

/// What the streams of a session share.
pub(crate) struct Core {
    pub now: f64,
    pub peer: u64,
    pub settings: Settings,
    pub stats: Stats,
    pub delay: DelayEstimator,
    pub loss: LossEstimator,
    pub burst: Kalman,
    pub remote_loss: f64,
    pub remote_p99: f64,
    pub remote_residual: f64,
    pub remote_burst: f64,
    pub reorder_on: bool,
    pub jitter_on: bool,
    pub fec_on: bool,
    pub duplicate_on: bool,
    pub reliable_wrap: bool,
    pub racing_on: bool,
    pub playout_delay: f64,
    pub late_limit: f64,
    pub interval_index: i64,
    pub interval_expected: i64,
    pub interval_missing: i64,
    pub interval_burst: i64,
    pending_expected: i64,
    pending_missing: i64,
    pending_burst: i64,
    high_loss_updates: u32,
    clock_set: bool,
    first_send_ms: u32,
    first_receive: f64,
    pub scheduled: Vec<(f64, f64, Vec<u8>, u8)>,
    rng: u64,
}

impl Core {
    /// Uniform in [0, 1).
    pub fn random(&mut self) -> f64 {
        let mut x = self.rng;
        x ^= x << 13;
        x ^= x >> 7;
        x ^= x << 17;
        self.rng = x;
        (x >> 11) as f64 / (1u64 << 53) as f64
    }

    /// Maps the peer's send time onto our clock, offset by the first packet's delay.
    pub fn map_send_time(&mut self, send_ms: u32, now: f64) -> f64 {
        if !self.clock_set {
            self.clock_set = true;
            self.first_send_ms = send_ms;
            self.first_receive = now;
        }
        self.first_receive + send_ms.wrapping_sub(self.first_send_ms) as i32 as f64
    }

    /// A packet counted as missing in the given interval arrived after all.
    pub fn correct_missing(&mut self, interval: i64) {
        if interval == self.interval_index {
            self.interval_missing -= 1;
        } else if interval == self.interval_index - 1 {
            self.pending_missing -= 1;
        }
    }

    pub fn parity_count(&self, n: usize) -> usize {
        if !self.fec_on {
            return 0;
        }
        let max_parity = fec::MAX_PARITY.min((n as f64 * self.settings.max_fec_overhead_percent as f64 / 100.0).ceil() as usize);
        if max_parity < 1 {
            return 0;
        }
        // Losses in bursts hit one group together, so the parity covers a typical burst
        let m = fec::parity_count(n, self.remote_loss, self.settings.target_loss_percent as f64 / 100.0, max_parity);
        m.max((self.remote_burst.ceil() as usize).min(max_parity)).max(1)
    }

    fn copy_count(&self) -> i32 {
        if self.duplicate_on {
            fec::copy_count(self.remote_loss, self.settings.target_loss_percent as f64 / 100.0, self.settings.max_copies)
        } else {
            1
        }
    }

    /// The feature switches, with some hysteresis in auto mode. True when a measured decision
    /// changed a mode.
    fn decide(&mut self, measured: bool) -> bool {
        let s = &self.settings;
        let p99 = self.delay.p99();
        let loss_percent = self.remote_loss * 100.0;
        let was = (self.jitter_on, self.fec_on, self.duplicate_on, self.racing_on);
        if measured {
            self.high_loss_updates = if loss_percent >= s.duplicate_loss_percent as f64 { self.high_loss_updates + 1 } else { 0 };
        }
        let sustained = !measured || self.high_loss_updates >= DUPLICATE_CONFIRM_UPDATES;
        let fec_min = s.fec_min_loss_percent as f64;
        self.reorder_on = s.reorder != Mode::Off;
        self.jitter_on = switch(s.jitter, self.jitter_on, p99 > s.jitter_threshold_ms as f64, p99 < s.jitter_threshold_ms as f64 * 0.5);
        let duplicate_loss = s.duplicate_loss_percent as f64;
        self.duplicate_on = switch(s.duplicate, self.duplicate_on, loss_percent >= duplicate_loss && sustained, loss_percent < duplicate_loss * 0.8);
        self.fec_on = !self.duplicate_on && switch(s.fec, self.fec_on, loss_percent > fec_min, loss_percent < fec_min * 0.5);
        self.racing_on = self.reliable_wrap && switch(s.reliable, self.racing_on, loss_percent > fec_min, loss_percent < fec_min * 0.5);
        let limited = p99.min(s.max_delay_ms as f64);
        self.playout_delay = limited;
        self.late_limit = limited * (1.0 + s.late_margin_percent as f64 / 100.0);
        measured && was != (self.jitter_on, self.fec_on, self.duplicate_on, self.racing_on)
    }
}

struct Kept {
    wrapped: Vec<u8>,
    sent: f64,
    raced: f64,
}

pub struct Session {
    pub peer: u64,
    pub nonce: u32,
    pub(crate) core: Core,
    senders: BTreeMap<u8, StreamSender>,
    receivers: BTreeMap<u8, StreamReceiver>,
    reliable_receivers: BTreeMap<u8, ReliableReceiver>,
    reliable_seq: HashMap<u8, u32>,
    kept: HashMap<(u8, u32), Kept>,
    kept_order: VecDeque<(u8, u32)>,
    kept_bytes: usize,
    /// We send stabilized packets to the peer.
    pub active: bool,
    /// The client got the server's HelloAck.
    pub confirmed: bool,
    pub last_heard: f64,
    next_update: f64,
    last_data: f64,
    hello_attempts: u32,
    next_hello: f64,
    /// Scratch for what the streams hand on.
    out: Vec<Vec<u8>>,
    reliable_out: Vec<Vec<u8>>,
}

/// Read-only view of a session, for logs and status.
impl Session {
    pub fn stats(&self) -> &Stats {
        &self.core.stats
    }
    pub fn settings(&self) -> &Settings {
        &self.core.settings
    }
    pub fn reliable_wrap(&self) -> bool {
        self.core.reliable_wrap
    }
    pub fn racing_on(&self) -> bool {
        self.core.racing_on
    }
    pub fn fec_on(&self) -> bool {
        self.core.fec_on
    }
    pub fn duplicate_on(&self) -> bool {
        self.core.duplicate_on
    }
    pub fn jitter_on(&self) -> bool {
        self.core.jitter_on
    }
    pub fn playout_delay(&self) -> f64 {
        self.core.playout_delay
    }
    /// P99 of the delay variation of what we receive, ms.
    pub fn p99(&self) -> f64 {
        self.core.delay.p99()
    }
    /// The loss we measure on what we receive.
    pub fn loss(&self) -> f64 {
        self.core.loss.loss()
    }
    /// The loss the peer reports on what we send.
    pub fn remote_loss(&self) -> f64 {
        self.core.remote_loss
    }
    /// Transport jumps seen in the reliable numbering (the transport never loses a packet, so
    /// anything here is a defect).
    pub fn reliable_jumps(&self) -> u64 {
        self.reliable_receivers.values().map(|r| r.jumps).sum()
    }
    pub fn needs_reconnect(&self) -> bool {
        self.reliable_receivers.values().any(|r| r.needs_reconnect)
    }
    pub fn modes(&self) -> String {
        let c = &self.core;
        format!(
            "jitter buffer {}, sending {} (reported loss {:.1}%), reliable {}",
            if c.jitter_on { format!("{:.0} ms", c.playout_delay) } else { "off".into() },
            if c.duplicate_on {
                "duplicates"
            } else if c.fec_on {
                "error correction"
            } else {
                "plain"
            },
            c.remote_loss * 100.0,
            if c.racing_on {
                "raced"
            } else if c.reliable_wrap {
                "numbered"
            } else {
                "plain"
            },
        )
    }
}

impl Session {
    pub(crate) fn new(peer: u64, nonce: u32, settings: Settings, now: f64) -> Self {
        let mut core = Core {
            now,
            peer,
            settings,
            stats: Stats::default(),
            delay: DelayEstimator::default(),
            loss: LossEstimator::default(),
            burst: Kalman::default(),
            remote_loss: 0.0,
            remote_p99: 0.0,
            remote_residual: 0.0,
            remote_burst: 0.0,
            reorder_on: false,
            jitter_on: false,
            fec_on: false,
            duplicate_on: false,
            reliable_wrap: false,
            racing_on: false,
            playout_delay: 0.0,
            late_limit: 0.0,
            interval_index: 0,
            interval_expected: 0,
            interval_missing: 0,
            interval_burst: 0,
            pending_expected: 0,
            pending_missing: 0,
            pending_burst: 0,
            high_loss_updates: 0,
            clock_set: false,
            first_send_ms: 0,
            first_receive: 0.0,
            scheduled: Vec::new(),
            rng: (peer ^ nonce as u64) | 1,
        };
        // A new link counts as perfect until measured otherwise
        core.loss.seed(0.0);
        core.decide(false);
        Self {
            peer,
            nonce,
            core,
            senders: BTreeMap::new(),
            receivers: BTreeMap::new(),
            reliable_receivers: BTreeMap::new(),
            reliable_seq: HashMap::new(),
            kept: HashMap::new(),
            kept_order: VecDeque::new(),
            kept_bytes: 0,
            active: false,
            confirmed: false,
            last_heard: now,
            next_update: now + UPDATE_INTERVAL_MS,
            last_data: f64::NEG_INFINITY,
            hello_attempts: 0,
            next_hello: now,
            out: Vec::new(),
            reliable_out: Vec::new(),
        }
    }

    /// The handshake decided whether reliable packets are numbered (and raced).
    pub(crate) fn set_reliable_wrap(&mut self, on: bool) {
        self.core.reliable_wrap = on;
        self.core.decide(false);
    }

    /// Hands on what the unreliable stream of `channel` released: raced copies go to the reliable
    /// stream, game packets to the transport.
    fn route(&mut self, channel: u8, tx: &mut dyn Transport) {
        let mut out = std::mem::take(&mut self.out);
        for data in out.drain(..) {
            if data.len() >= RELIABLE_HEADER && data[0] == MAGIC && data[1] == RELIABLE_COPY {
                let receiver = self.reliable_receivers.entry(channel).or_insert_with(|| ReliableReceiver::new(channel));
                receiver.on_copy(&mut self.core, u32_at(&data, 2), &data[RELIABLE_HEADER..], &mut self.reliable_out);
            } else if data.len() > FRAGMENT_HEADER && data[0] == MAGIC && data[1] == FRAGMENT {
                let receiver = self.reliable_receivers.entry(channel).or_insert_with(|| ReliableReceiver::new(channel));
                receiver.on_fragment(&mut self.core, u32_at(&data, 2), data[6] as usize, data[7] as usize, &data[FRAGMENT_HEADER..], &mut self.reliable_out);
            } else {
                tx.deliver(self.peer, &data, channel, false);
            }
            self.route_reliable(channel, tx);
        }
        self.out = out;
    }

    /// A reliable packet's turn came. Ours (only diagnostic probes travel that way) are dropped.
    fn route_reliable(&mut self, channel: u8, tx: &mut dyn Transport) {
        for data in self.reliable_out.drain(..) {
            if data.first() != Some(&MAGIC) {
                tx.deliver(self.peer, &data, channel, true);
            }
        }
    }

    /// Numbers and wraps a reliable packet, sends it through the transport and, while racing, a
    /// copy of it on the unreliable stream.
    pub(crate) fn send_reliable(&mut self, data: &[u8], channel: u8, now: f64, tx: &mut dyn Transport, max_payload: usize) {
        let seq = self.reliable_seq.entry(channel).or_insert(0);
        let current = *seq;
        *seq = current.wrapping_add(1);
        let mut wrapped = Vec::with_capacity(RELIABLE_HEADER + data.len());
        wrapped.extend_from_slice(&[MAGIC, RELIABLE]);
        push_u32(&mut wrapped, current);
        wrapped.extend_from_slice(data);
        tx.send(self.peer, &wrapped, true, channel);
        self.core.stats.reliable_sent += 1;

        let mut kept = Kept { wrapped, sent: now, raced: f64::NEG_INFINITY };
        if self.core.racing_on && race(&mut self.senders, &mut self.core, tx, &mut kept, channel, current, now, max_payload) {
            self.core.stats.reliable_copies += 1;
        }
        self.keep(channel, current, kept);
    }

    fn keep(&mut self, channel: u8, seq: u32, packet: Kept) {
        self.kept_bytes += packet.wrapped.len();
        if let Some(old) = self.kept.insert((channel, seq), packet) {
            self.kept_bytes -= old.wrapped.len();
        }
        self.kept_order.push_back((channel, seq));
        while self.kept_order.len() > KEPT_PACKETS || self.kept_bytes > KEPT_BYTES {
            let Some(key) = self.kept_order.pop_front() else { break };
            if let Some(old) = self.kept.remove(&key) {
                self.kept_bytes -= old.wrapped.len();
            }
        }
    }

    fn on_resend(&mut self, seq: u32, count: u32, channel: u8, now: f64, tx: &mut dyn Transport, max_payload: usize) {
        for i in 0..count {
            let key = seq.wrapping_add(i);
            let Some(packet) = self.kept.get_mut(&(channel, key)) else { continue };
            let mut resent = false;
            if packet.wrapped.len() <= max_payload || now - packet.raced >= FRAGMENT_RESEND_MS {
                resent = race(&mut self.senders, &mut self.core, tx, packet, channel, key, now, max_payload);
            }
            // The transport never loses a packet by itself, this is the last resort
            if packet.wrapped.len() > max_payload && now - packet.sent >= TRANSPORT_RESEND_MS {
                packet.sent = now;
                tx.send(self.peer, &packet.wrapped, true, channel);
                resent = true;
            }
            if resent {
                self.core.stats.resends_sent += 1;
            }
        }
    }

    pub(crate) fn send_data(&mut self, data: &[u8], channel: u8, now: f64, tx: &mut dyn Transport) {
        send_data(&mut self.senders, &mut self.core, tx, data, channel, now);
    }

    /// A stabilizer packet of a session type (not Hello or HelloAck).
    pub(crate) fn on_packet(&mut self, buffer: &[u8], channel: u8, now: f64, tx: &mut dyn Transport, max_payload: usize) {
        self.core.now = now;
        self.last_heard = now;
        let length = buffer.len();
        match buffer[1] {
            DATA if length >= DATA_HEADER => {
                self.last_data = now;
                let receiver = self.receivers.entry(channel).or_insert_with(StreamReceiver::new);
                receiver.on_data(&mut self.core, u32_at(buffer, 2), u32_at(buffer, 6), buffer[10], &buffer[DATA_HEADER..], now, &mut self.out);
                self.route(channel, tx);
            }
            PARITY if length > PARITY_HEADER + SHARD_HEADER => {
                self.last_data = now;
                let receiver = self.receivers.entry(channel).or_insert_with(StreamReceiver::new);
                let (n, m, j) = (buffer[6] as usize, buffer[7] as usize, buffer[8] as usize);
                receiver.on_parity(&mut self.core, u32_at(buffer, 2), n, m, j, &buffer[PARITY_HEADER..], now, &mut self.out);
                self.route(channel, tx);
            }
            REPORT if length >= REPORT_LENGTH => {
                self.core.remote_loss = u16_at(buffer, 2) as f64 / 65535.0;
                self.core.remote_p99 = u16_at(buffer, 4) as f64;
                self.core.remote_residual = u16_at(buffer, 6) as f64 / 65535.0;
                self.core.remote_burst = buffer[8] as f64;
            }
            RELIABLE if length >= RELIABLE_HEADER => {
                let receiver = self.reliable_receivers.entry(channel).or_insert_with(|| ReliableReceiver::new(channel));
                receiver.on_transport(&mut self.core, u32_at(buffer, 2), &buffer[RELIABLE_HEADER..], &mut self.reliable_out);
                self.route_reliable(channel, tx);
            }
            RESEND if length >= RESEND_LENGTH => {
                let count = (u16_at(buffer, 6) as u32).min(64);
                self.on_resend(u32_at(buffer, 2), count, channel, now, tx, max_payload);
            }
            // Probes are diagnostics of the plugins; nothing to do here
            _ => {}
        }
    }

    /// True when a measured decision changed a mode.
    pub(crate) fn tick(&mut self, now: f64, is_server: bool, tx: &mut dyn Transport) -> bool {
        self.core.now = now;
        if !self.confirmed && self.hello_attempts < HELLO_ATTEMPTS && now >= self.next_hello && !is_server {
            self.hello_attempts += 1;
            self.next_hello = now + HELLO_INTERVAL_MS;
            let mut hello = Vec::with_capacity(HELLO_LENGTH);
            hello.extend_from_slice(&[MAGIC, HELLO, VERSION]);
            push_u32(&mut hello, self.nonce);
            self.core.settings.write(&mut hello);
            tx.send(self.peer, &hello, true, CONTROL_CHANNEL);
        }

        let mut i = self.core.scheduled.len();
        while i > 0 {
            i -= 1;
            if now < self.core.scheduled[i].0 {
                continue;
            }
            let (_, created, data, channel) = self.core.scheduled.remove(i);
            if now - created >= STATE_MS {
                continue;
            }
            tx.send(self.peer, &data, false, channel);
            self.core.stats.copies_sent += 1;
        }

        for sender in self.senders.values_mut() {
            sender.tick(&mut self.core, tx, now);
        }
        for receiver in self.reliable_receivers.values_mut() {
            receiver.tick(&mut self.core, tx, now);
        }
        let channels: Vec<u8> = self.receivers.keys().copied().collect();
        for channel in channels {
            self.receivers.get_mut(&channel).unwrap().tick(&mut self.core, now, &mut self.out);
            self.route(channel, tx);
        }

        if now < self.next_update {
            return false;
        }
        self.next_update = now + UPDATE_INTERVAL_MS;
        self.update(now, tx)
    }

    fn update(&mut self, now: f64, tx: &mut dyn Transport) -> bool {
        let core = &mut self.core;
        core.delay.update(core.settings.kalman_ratio as f64, now);
        let expected = core.pending_expected;
        let missing = core.pending_missing.min(expected).max(0);
        core.loss.add(expected, missing);
        // Single losses are what the binomial model expects, only longer bursts count
        if missing > 0 {
            core.burst.update(core.pending_burst as f64, 1.0, 10.0);
        }
        core.pending_expected = core.interval_expected;
        core.pending_missing = core.interval_missing;
        core.pending_burst = core.interval_burst;
        core.interval_expected = 0;
        core.interval_missing = 0;
        core.interval_burst = 0;
        core.interval_index += 1;

        let was_fec = core.fec_on;
        let changed = core.decide(true);
        if was_fec && !self.core.fec_on {
            for sender in self.senders.values_mut() {
                sender.flush(&mut self.core, tx);
            }
        }
        // Report what we receive while the peer sends us stabilized packets
        if now - self.last_data < 5000.0 {
            self.send_report(tx);
        }
        changed
    }

    fn send_report(&mut self, tx: &mut dyn Transport) {
        let c = &self.core;
        let s = &c.stats;
        let passed = s.delivered + s.lost + s.late;
        let mut report = Vec::with_capacity(REPORT_LENGTH);
        report.extend_from_slice(&[MAGIC, REPORT]);
        push_u16(&mut report, round(c.loss.loss() * 65535.0));
        push_u16(&mut report, c.delay.p99().ceil() as i64);
        push_u16(&mut report, if passed > 0 { round((s.lost + s.late) as f64 / passed as f64 * 65535.0) } else { 0 });
        let burst = if c.burst.has_value { (c.burst.value - 0.25).ceil() } else { 0.0 };
        report.push(if burst < 2.0 { 0 } else { burst.min(255.0) as u8 });
        tx.send(self.peer, &report, false, CONTROL_CHANNEL);
    }

    pub(crate) fn send_hello_ack(&self, tx: &mut dyn Transport) {
        let mut ack = Vec::with_capacity(HELLO_ACK_LENGTH + 1);
        ack.extend_from_slice(&[MAGIC, HELLO_ACK, VERSION]);
        push_u32(&mut ack, self.nonce);
        ack.push(if self.core.reliable_wrap { RELIABLE_FLAG } else { 0 });
        tx.send(self.peer, &ack, true, CONTROL_CHANNEL);
    }
}

fn send_data(senders: &mut BTreeMap<u8, StreamSender>, core: &mut Core, tx: &mut dyn Transport, data: &[u8], channel: u8, now: f64) {
    let copies = core.copy_count();
    let fec = core.fec_on;
    let sender = senders.entry(channel).or_insert_with(|| StreamSender::new(channel));
    sender.send(core, tx, data, now, wire_time(now), copies, fec);
}

/// Sends the copy of a kept packet, in fragments when it doesn't fit into one.
#[allow(clippy::too_many_arguments)]
fn race(senders: &mut BTreeMap<u8, StreamSender>, core: &mut Core, tx: &mut dyn Transport, packet: &mut Kept, channel: u8, seq: u32, now: f64, max_payload: usize) -> bool {
    if packet.wrapped.len() <= max_payload {
        let mut copy = packet.wrapped.clone();
        copy[1] = RELIABLE_COPY;
        send_data(senders, core, tx, &copy, channel, now);
        return true;
    }
    let part = max_payload.saturating_sub(FRAGMENT_HEADER).max(1);
    let payload = packet.wrapped.len() - RELIABLE_HEADER;
    let count = payload.div_ceil(part);
    if payload > MAX_RACED_BYTES || count > 255 {
        return false;
    }
    packet.raced = now;
    for (i, chunk) in packet.wrapped[RELIABLE_HEADER..].chunks(part).enumerate() {
        let mut fragment = Vec::with_capacity(FRAGMENT_HEADER + chunk.len());
        fragment.extend_from_slice(&[MAGIC, FRAGMENT]);
        push_u32(&mut fragment, seq);
        fragment.extend_from_slice(&[i as u8, count as u8]);
        fragment.extend_from_slice(chunk);
        send_data(senders, core, tx, &fragment, channel, now);
    }
    true
}
