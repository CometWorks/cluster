//! The unreliable stream of one channel (the plugin's `StreamSender.cs` and `StreamReceiver.cs`).

use std::collections::HashMap;

use crate::Transport;
use crate::fec;
use crate::session::{Core, MAX_QUEUED, STATE_MS};
use crate::wire::*;

const HOLD_MS: f64 = STATE_MS - 50.0;
const MAX_GROUP: usize = 48;

/// Numbers the unreliable game packets of one channel, collects them into FEC groups and sends
/// the parity when a group closes.
pub(crate) struct StreamSender {
    channel: u8,
    shards: Vec<Vec<u8>>,
    next_seq: u32,
    group_first: u32,
    group_start: f64,
    group_max_length: usize,
}

impl StreamSender {
    pub fn new(channel: u8) -> Self {
        Self { channel, shards: Vec::with_capacity(MAX_GROUP), next_seq: 0, group_first: 0, group_start: 0.0, group_max_length: 0 }
    }

    #[allow(clippy::too_many_arguments)]
    pub fn send(&mut self, core: &mut Core, tx: &mut dyn Transport, data: &[u8], now: f64, send_ms: u32, copies: i32, fec: bool) {
        let seq = self.next_seq;
        self.next_seq = seq.wrapping_add(1);
        let mut packet = Vec::with_capacity(DATA_HEADER + data.len());
        packet.extend_from_slice(&[MAGIC, DATA]);
        push_u32(&mut packet, seq);
        push_u32(&mut packet, send_ms);
        packet.push(copies as u8);
        packet.extend_from_slice(data);
        tx.send(core.peer, &packet, false, self.channel);
        core.stats.data_sent += 1;

        // Copies follow by about 10% of the delay variation each, all within the receiver's hold.
        let mut spacing = (0.1 * core.remote_p99).max(2.0);
        let hold = core.settings.max_hold_ms;
        if hold >= 0 {
            spacing = spacing.min((hold as f64 / (copies as f64 + 0.5)).max(2.0));
        }
        for c in 1..copies {
            let delay = spacing * (c as f64 - 0.5 + core.random());
            if core.scheduled.len() >= MAX_QUEUED || delay >= STATE_MS {
                break;
            }
            core.scheduled.push((now + delay, now, packet.clone(), self.channel));
        }

        if !fec {
            self.flush(core, tx);
            return;
        }
        if self.shards.is_empty() {
            self.group_first = seq;
            self.group_start = now;
            self.group_max_length = 0;
        }
        let mut shard = Vec::with_capacity(SHARD_HEADER + data.len());
        push_u32(&mut shard, send_ms);
        push_u16(&mut shard, data.len() as i64);
        shard.extend_from_slice(data);
        self.group_max_length = self.group_max_length.max(shard.len());
        self.shards.push(shard);
        if self.shards.len() == MAX_GROUP {
            self.flush(core, tx);
        }
    }

    pub fn tick(&mut self, core: &mut Core, tx: &mut dyn Transport, now: f64) {
        if !self.shards.is_empty() && now - self.group_start >= core.settings.fec_window_ms as f64 {
            self.flush(core, tx);
        }
    }

    /// Closes the open FEC group and sends its parity.
    pub fn flush(&mut self, core: &mut Core, tx: &mut dyn Transport) {
        let n = self.shards.len();
        if n == 0 {
            return;
        }
        let mut shards = std::mem::take(&mut self.shards);
        let m = core.parity_count(n);
        if m > 0 {
            let length = self.group_max_length;
            for shard in &mut shards {
                shard.resize(length, 0);
            }
            for j in 0..m {
                let mut packet = Vec::with_capacity(PARITY_HEADER + length);
                packet.extend_from_slice(&[MAGIC, PARITY]);
                push_u32(&mut packet, self.group_first);
                packet.extend_from_slice(&[n as u8, m as u8, j as u8]);
                fec::encode(&shards, length, j, &mut packet);
                tx.send(core.peer, &packet, false, self.channel);
                core.stats.parity_sent += 1;
            }
        }
        shards.clear();
        self.shards = shards;
    }
}

const RING: u32 = 2048;

#[derive(Default)]
struct Slot {
    seq: u32,
    used: bool,
    present: bool,
    copies: i32,
    arrivals: i32,
    missing_counted: i32,
    counted_interval: i64,
    send_ms: u32,
    send_local: f64,
    arrival: f64,
    data: Vec<u8>,
}

struct Group {
    n: usize,
    m: usize,
    shard_length: usize,
    parity: Vec<Option<Vec<u8>>>,
}

/// Receives the stabilized packets of one channel: drops duplicates, rebuilds lost packets from
/// parity, and hands the packets on in sequence order, each at its playout time when the jitter
/// buffer is on. What is due goes into `out`.
pub(crate) struct StreamReceiver {
    slots: Vec<Slot>,
    groups: HashMap<u32, Group>,
    started: bool,
    next: u32,
    highest: u32,
    last_copies: i32,
    loss_run: i32,
    last_parity: f64,
}

fn idx(seq: u32) -> usize {
    (seq % RING) as usize
}

/// `(int)(a - b)`.
fn diff(a: u32, b: u32) -> i32 {
    a.wrapping_sub(b) as i32
}

impl StreamReceiver {
    pub fn new() -> Self {
        Self {
            slots: (0..RING).map(|_| Slot::default()).collect(),
            groups: HashMap::new(),
            started: false,
            next: 0,
            highest: 0,
            last_copies: 1,
            loss_run: 0,
            last_parity: f64::NEG_INFINITY,
        }
    }

    fn has(&self, seq: u32) -> bool {
        let slot = &self.slots[idx(seq)];
        slot.used && slot.seq == seq && slot.present
    }

    #[allow(clippy::too_many_arguments)]
    pub fn on_data(&mut self, core: &mut Core, seq: u32, send_ms: u32, copies: u8, payload: &[u8], now: f64, out: &mut Vec<Vec<u8>>) {
        core.stats.data_received += 1;
        if copies > 0 {
            self.last_copies = copies as i32;
        }
        if !self.started {
            self.started = true;
            self.next = seq;
            self.highest = seq;
        }
        let send_local = core.map_send_time(send_ms, now);
        let ahead = diff(seq, self.next);
        if ahead < 0 {
            let old = &mut self.slots[idx(seq)];
            if old.used && old.seq == seq {
                // The playout passed it as lost or rebuilt, but it did arrive: not lost on the wire
                if old.missing_counted > 0 {
                    old.missing_counted -= 1;
                    core.correct_missing(old.counted_interval);
                    core.stats.corrections += 1;
                }
                if old.present {
                    core.stats.duplicates += 1;
                    return;
                }
            }
            core.delay.add(now - send_local, now);
            if !core.reorder_on {
                store(old, seq, send_ms, send_local, now, payload);
                out.push(payload.to_vec());
                return;
            }
            core.stats.late += 1;
            return;
        }
        if ahead >= RING as i32 {
            self.resync(core, seq);
        }
        let slot = &mut self.slots[idx(seq)];
        if slot.used && slot.seq == seq && slot.present {
            slot.arrivals += 1;
            core.stats.duplicates += 1;
            return;
        }
        core.delay.add(now - send_local, now);
        store(slot, seq, send_ms, send_local, now, payload);
        slot.copies = copies as i32;
        slot.arrivals = 1;
        if diff(seq, self.highest) > 0 {
            self.highest = seq;
        } else if seq != self.highest {
            core.stats.out_of_order += 1;
        }
        self.try_recover_all(core, now, out);
        self.pump(core, now, out);
    }

    #[allow(clippy::too_many_arguments)]
    pub fn on_parity(&mut self, core: &mut Core, first: u32, n: usize, m: usize, j: usize, shard: &[u8], now: f64, out: &mut Vec<Vec<u8>>) {
        self.last_parity = now;
        if !self.started || !(1..=fec::MAX_DATA).contains(&n) || !(1..=fec::MAX_PARITY).contains(&m) || j >= m {
            return;
        }
        // Every packet of the group was handed over or given up on already
        if diff(first.wrapping_add(n as u32), self.next) <= 0 {
            return;
        }
        let group = self.groups.entry(first).or_insert_with(|| Group { n, m, shard_length: shard.len(), parity: vec![None; m] });
        if group.n != n || group.m != m || group.shard_length != shard.len() || group.parity[j].is_some() {
            return;
        }
        group.parity[j] = Some(shard.to_vec());
        self.try_recover(core, first, now, out);
        self.pump(core, now, out);
    }

    pub fn tick(&mut self, core: &mut Core, now: f64, out: &mut Vec<Vec<u8>>) {
        self.pump(core, now, out);
    }

    fn resync(&mut self, core: &mut Core, seq: u32) {
        // Too far ahead: everything still missing in between is lost
        let target = seq.wrapping_sub(RING / 2);
        core.stats.lost += diff(target, self.next) as i64;
        self.next = target;
        self.groups.clear();
    }

    fn try_recover_all(&mut self, core: &mut Core, now: f64, out: &mut Vec<Vec<u8>>) {
        if self.groups.is_empty() {
            return;
        }
        let next = self.next;
        self.groups.retain(|&first, group| diff(first.wrapping_add(group.n as u32), next) > 0);
        let keys: Vec<u32> = self.groups.keys().copied().collect();
        for first in keys {
            if self.groups.contains_key(&first) {
                self.try_recover(core, first, now, out);
            }
        }
    }

    fn try_recover(&mut self, core: &mut Core, first: u32, now: f64, out: &mut Vec<Vec<u8>>) {
        let Some(group) = self.groups.get(&first) else { return };
        let n = group.n;
        let missing = (0..n).filter(|&i| !self.has(first.wrapping_add(i as u32))).count();
        if missing == 0 {
            self.groups.remove(&first);
            return;
        }
        if group.parity.iter().filter(|p| p.is_some()).count() < missing {
            return;
        }
        let length = group.shard_length;
        let mut data: Vec<Option<Vec<u8>>> = vec![None; n];
        for (i, shard) in data.iter_mut().enumerate() {
            let seq = first.wrapping_add(i as u32);
            if !self.has(seq) {
                continue;
            }
            let slot = &self.slots[idx(seq)];
            if slot.data.len() + SHARD_HEADER > length {
                // Inconsistent with the parity, give up on this group
                self.groups.remove(&first);
                return;
            }
            let mut bytes = Vec::with_capacity(length);
            push_u32(&mut bytes, slot.send_ms);
            push_u16(&mut bytes, slot.data.len() as i64);
            bytes.extend_from_slice(&slot.data);
            bytes.resize(length, 0);
            *shard = Some(bytes);
        }
        let was_missing: Vec<bool> = data.iter().map(Option::is_none).collect();
        let group = self.groups.remove(&first).unwrap();
        if !fec::reconstruct(&mut data, &group.parity, length) {
            return;
        }
        for i in (0..n).filter(|&i| was_missing[i]) {
            let seq = first.wrapping_add(i as u32);
            let passed = diff(seq, self.next) < 0;
            if passed && core.reorder_on {
                continue; // given up on already
            }
            let shard = data[i].as_ref().unwrap();
            let send_ms = u32_at(shard, 0);
            let len = u16_at(shard, 4) as usize;
            if len > length - SHARD_HEADER {
                continue;
            }
            let payload = &shard[SHARD_HEADER..SHARD_HEADER + len];
            if passed {
                // Without reordering the playout went on without it; still worth delivering, like a late one
                if self.has(seq) {
                    continue;
                }
                store(&mut self.slots[idx(seq)], seq, send_ms, core.map_send_time(send_ms, now), now, payload);
                core.stats.recovered += 1;
                out.push(payload.to_vec());
                continue;
            }
            store(&mut self.slots[idx(seq)], seq, send_ms, core.map_send_time(send_ms, now), now, payload);
            core.stats.recovered += 1;
            if diff(seq, self.highest) > 0 {
                self.highest = seq;
            }
        }
    }

    /// While the peer sends parity, a packet may be rebuilt only after its group closes, so the
    /// playout waits for the FEC window too, and keeps doing so for a while after the parity stops.
    fn fec_extra(&self, core: &Core, now: f64) -> f64 {
        if now - self.last_parity < 10_000.0 { core.settings.fec_window_ms as f64 } else { 0.0 }
    }

    /// Hands over every packet that is due, in sequence order.
    fn pump(&mut self, core: &mut Core, now: f64, out: &mut Vec<Vec<u8>>) {
        if !self.started {
            return;
        }
        let reorder = core.reorder_on;
        let jitter = core.jitter_on;
        let basis = core.delay.base;
        let extra = self.fec_extra(core, now);
        let delay = core.playout_delay + extra;
        let deadline = core.late_limit + extra;
        while diff(self.highest, self.next) >= 0 {
            let next = self.next;
            if self.has(next) {
                let slot = &self.slots[idx(next)];
                if now - slot.arrival >= STATE_MS || (jitter && slot.arrival > slot.send_local + basis + deadline) {
                    // Later than the P99 plus the margin: lost for the game, but not on the wire
                    core.stats.late += 1;
                    let arrivals = slot.arrivals;
                    self.account(core, idx(next), arrivals);
                    self.next = next.wrapping_add(1);
                    continue;
                }
                if jitter && now - slot.arrival < HOLD_MS && now < slot.send_local + basis + delay {
                    break;
                }
                let arrivals = slot.arrivals;
                self.account(core, idx(next), arrivals);
                core.stats.delivered += 1;
                out.push(self.slots[idx(next)].data.clone());
                self.next = next.wrapping_add(1);
                continue;
            }
            // A gap: wait for the missing packet until the deadline of the next one
            let following = self.find_present_after(next);
            if reorder {
                let Some(following) = following else { break };
                let f = &self.slots[following];
                let mut until = (f.send_local + basis + deadline).min(f.arrival + HOLD_MS);
                let hold = core.settings.max_hold_ms;
                if hold >= 0 {
                    until = until.min(f.arrival + hold as f64);
                }
                if now < until {
                    break;
                }
            }
            core.stats.lost += 1;
            let send_local = following.map_or(now, |f| self.slots[f].send_local);
            let slot = &mut self.slots[idx(next)];
            slot.seq = next;
            slot.used = true;
            slot.present = false;
            slot.send_local = send_local;
            self.account(core, idx(next), 0);
            self.next = next.wrapping_add(1);
        }
    }

    /// Counts the copies sent and lost of a packet the playout passed.
    fn account(&mut self, core: &mut Core, at: usize, arrivals: i32) {
        let slot = &mut self.slots[at];
        let copies = if slot.copies > 0 { slot.copies } else { self.last_copies };
        let missing = copies - arrivals.min(copies);
        slot.missing_counted = missing;
        slot.counted_interval = core.interval_index;
        core.interval_expected += copies as i64;
        core.interval_missing += missing as i64;
        if arrivals == 0 {
            self.loss_run += 1;
            core.interval_burst = core.interval_burst.max(self.loss_run as i64);
        } else {
            self.loss_run = 0;
        }
    }

    fn find_present_after(&self, seq: u32) -> Option<usize> {
        let mut s = seq.wrapping_add(1);
        while diff(self.highest, s) >= 0 {
            if self.has(s) {
                return Some(idx(s));
            }
            s = s.wrapping_add(1);
        }
        None
    }
}

fn store(slot: &mut Slot, seq: u32, send_ms: u32, send_local: f64, now: f64, payload: &[u8]) {
    slot.seq = seq;
    slot.used = true;
    slot.present = true;
    slot.send_ms = send_ms;
    slot.send_local = send_local;
    slot.arrival = now;
    slot.copies = 0;
    slot.arrivals = 0;
    slot.missing_counted = 0;
    slot.data.clear();
    slot.data.extend_from_slice(payload);
}
