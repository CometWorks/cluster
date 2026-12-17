//! Reliable game packets of one channel while the link races them (the plugin's
//! `ReliableReceiver.cs`). The sender numbers each one and sends it through the transport; packets
//! up to 64 KB also go as a copy on the unreliable stream, larger ones in fragments. Each packet is
//! handed on once, in order, from whichever copy arrives first. A gap that outlives the parity
//! window gets its copies asked for again.

use std::collections::HashMap;

use crate::Transport;
use crate::session::{Core, MAX_QUEUED};
use crate::wire::*;

const MAX_BYTES: usize = 16 * 1024 * 1024;
/// A gap waits on the transport's own resends, which can stall for many seconds on a lossy link
/// that is still alive. The packet and byte caps usually end a long wait first.
const TIMEOUT_MS: f64 = 60_000.0;
const RESEND_INTERVAL_MS: f64 = 60.0;
const MAX_RESEND: u32 = 64;
const MAX_ASSEMBLIES: usize = 64;

pub(crate) struct ReliableReceiver {
    channel: u8,
    oldest: f64,
    gap_since: f64,
    next_resend: f64,
    assemblies: HashMap<u32, Vec<Option<Vec<u8>>>>,
    held: HashMap<u32, (Vec<u8>, bool, f64)>,
    held_bytes: usize,
    pub needs_reconnect: bool,
    /// The numbering starts at the first packet the transport brings: copies can overtake
    /// reliable packets sent before the link started racing, the transport's copies can't.
    synced: bool,
    next: u32,
    last_transport: u32,
    pub jumps: u64,
}

impl ReliableReceiver {
    pub fn new(channel: u8) -> Self {
        Self {
            channel,
            oldest: f64::NAN,
            gap_since: f64::NAN,
            next_resend: 0.0,
            assemblies: HashMap::new(),
            held: HashMap::new(),
            held_bytes: 0,
            needs_reconnect: false,
            synced: false,
            next: 0,
            last_transport: 0,
            jumps: 0,
        }
    }

    pub fn tick(&mut self, core: &mut Core, tx: &mut dyn Transport, now: f64) {
        self.needs_reconnect |= now - self.oldest >= TIMEOUT_MS;
        if !self.synced || self.held.is_empty() {
            self.gap_since = f64::NAN;
            return;
        }
        // A later packet is here, the one in turn isn't: once its copy had the time to be rebuilt
        // from parity, ask for it again
        if self.gap_since.is_nan() {
            self.gap_since = now;
            self.next_resend = now + core.settings.fec_window_ms as f64 + 10.0;
        }
        if self.needs_reconnect || now < self.next_resend {
            return;
        }
        self.next_resend = now + RESEND_INTERVAL_MS;
        let mut count = 1;
        while count < MAX_RESEND && !self.held.contains_key(&self.next.wrapping_add(count)) {
            count += 1;
        }
        let mut message = Vec::with_capacity(RESEND_LENGTH);
        message.extend_from_slice(&[MAGIC, RESEND]);
        push_u32(&mut message, self.next);
        push_u16(&mut message, count as i64);
        tx.send(core.peer, &message, false, self.channel);
        core.stats.resends_asked += 1;
    }

    pub fn on_transport(&mut self, core: &mut Core, seq: u32, payload: &[u8], out: &mut Vec<Vec<u8>>) {
        if !self.synced {
            self.synced = true;
            self.next = seq;
            // Pre-sync copies can precede the transport's starting sequence, including across wrap.
            self.held.retain(|&key, _| (key.wrapping_sub(seq) as i32) >= 0);
            self.assemblies.retain(|&key, _| (key.wrapping_sub(seq) as i32) >= 0);
            self.held_bytes = self.held.values().map(|p| p.0.len()).sum();
            self.refresh_oldest();
        } else if (seq.wrapping_sub(self.last_transport) as i32) > 1 {
            // The transport delivers in order: a jump in its numbering is a packet it lost
            self.jumps += 1;
        }
        if (seq.wrapping_sub(self.last_transport) as i32) > 0 {
            self.last_transport = seq;
        }
        self.accept(core, seq, payload.to_vec(), false, out);
    }

    pub fn on_copy(&mut self, core: &mut Core, seq: u32, payload: &[u8], out: &mut Vec<Vec<u8>>) {
        self.accept(core, seq, payload.to_vec(), true, out);
    }

    /// A part of a larger packet's copy; parts of earlier rounds count too.
    pub fn on_fragment(&mut self, core: &mut Core, seq: u32, index: usize, count: usize, part: &[u8], out: &mut Vec<Vec<u8>>) {
        if index >= count || (self.synced && (seq.wrapping_sub(self.next) as i32) < 0) || self.held.contains_key(&seq) {
            return;
        }
        if self.assemblies.get(&seq).is_none_or(|parts| parts.len() != count) {
            if self.assemblies.len() >= MAX_ASSEMBLIES
                && let Some(&lowest) = self.assemblies.keys().min()
            {
                self.assemblies.remove(&lowest);
            }
            self.assemblies.insert(seq, vec![None; count]);
        }
        let parts = self.assemblies.get_mut(&seq).unwrap();
        if parts[index].is_some() {
            return;
        }
        parts[index] = Some(part.to_vec());
        if parts.iter().any(Option::is_none) {
            return;
        }
        let data: Vec<u8> = self.assemblies.remove(&seq).unwrap().into_iter().flatten().flatten().collect();
        self.accept(core, seq, data, true, out);
    }

    fn accept(&mut self, core: &mut Core, seq: u32, data: Vec<u8>, raced: bool, out: &mut Vec<Vec<u8>>) {
        self.needs_reconnect |= core.now - self.oldest >= TIMEOUT_MS;
        if self.needs_reconnect {
            return;
        }
        if (self.synced && (seq.wrapping_sub(self.next) as i32) < 0) || self.held.contains_key(&seq) {
            core.stats.reliable_duplicates += 1;
        } else {
            if self.held.len() >= MAX_QUEUED || data.len() > MAX_BYTES - self.held_bytes {
                self.needs_reconnect = true;
                return;
            }
            self.held_bytes += data.len();
            self.held.insert(seq, (data, raced, core.now));
            if self.oldest.is_nan() {
                self.oldest = core.now;
            }
        }
        if !self.synced {
            return;
        }
        let start = self.next;
        while let Some((data, raced, _)) = self.held.remove(&self.next) {
            self.held_bytes -= data.len();
            self.assemblies.remove(&self.next);
            self.next = self.next.wrapping_add(1);
            core.stats.reliable_delivered += 1;
            if raced {
                core.stats.reliable_raced += 1;
            }
            out.push(data);
        }
        if self.next != start {
            self.refresh_oldest();
        }
    }

    fn refresh_oldest(&mut self) {
        self.oldest = self.held.values().map(|p| p.2).reduce(f64::min).unwrap_or(f64::NAN);
    }
}
