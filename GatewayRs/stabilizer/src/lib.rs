//! The Network Stabilizer protocol (SE-2677), ported from the plugin's `Shared/Stabilizer`
//! (viktor-ferenczi/se-network-stabilizer, MIT). It stabilizes the unreliable game traffic with
//! the peers that run the client plugin: dedup and reorder, an optional jitter buffer,
//! Reed-Solomon parity or copies sized from the loss the other end reports, and racing of the
//! reliable packets on the unreliable stream. The wire format is the plugin's, byte for byte.
//!
//! gateway-rs runs the server side for its client links. The client side is here for the tests.
//!
//! The client sends a Hello after it hears from the server; a server running the stabilizer
//! answers with a HelloAck, then both ends wrap their packets. A server without it drops the
//! Hello as a malformed packet, so the client never wraps and the game works as without it.
//! Sans-IO: the caller hands in packets and the time, and gets the sends and deliveries through
//! [`Transport`]. Not thread safe; one engine per worker.

mod estimators;
pub mod fec;
mod reliable;
mod session;
mod stream;
pub mod wire;

#[cfg(test)]
mod tests;

use std::collections::HashMap;

pub use session::{Session, Stats};
pub use wire::{Limits, Mode, Settings};

pub trait Transport {
    /// Sends to the peer through the real transport.
    fn send(&mut self, peer: u64, data: &[u8], reliable: bool, channel: u8);
    /// Hands a game packet on (to the game, the relay); `reliable` when it came through the
    /// reliable stream.
    fn deliver(&mut self, peer: u64, data: &[u8], channel: u8, reliable: bool);
}

/// The send time on the wire, in milliseconds of the sender's clock.
pub fn wire_time(now: f64) -> u32 {
    now as i64 as u32
}

#[derive(Debug, Clone)]
pub enum Event {
    Started { peer: u64 },
    Confirmed { peer: u64 },
    ModeChanged { peer: u64, modes: String },
    /// The session with its final statistics.
    Closed { peer: u64, summary: String },
}

pub struct Engine {
    sessions: HashMap<u64, Session>,
    pub is_server: bool,
    /// Server: answers new Hellos. Turning it off leaves running sessions alone: their client
    /// wraps its packets until it disconnects, so dropping the session would lose its traffic.
    /// Client: offers new sessions.
    pub enabled: bool,
    /// Client: the settings sent to the server.
    pub settings: Settings,
    /// Server: the limits applied to the clients' settings.
    pub limits: Limits,
    /// The largest game packet that can be wrapped; larger ones go out as they are.
    pub max_payload: usize,
    /// Server sessions without any packet for this long are dropped.
    pub idle_timeout_ms: f64,
    /// Client: the server the game is connected to, 0 if none.
    pub server_peer: u64,
    rng: u64,
    pub events: Vec<Event>,
}

impl Engine {
    pub fn new(is_server: bool) -> Self {
        Self {
            sessions: HashMap::new(),
            is_server,
            enabled: true,
            settings: Settings::default(),
            limits: Limits::default(),
            max_payload: 1200 - wire::OVERHEAD,
            idle_timeout_ms: 60_000.0,
            server_peer: 0,
            rng: 0x9E37_79B9_7F4A_7C15,
            events: Vec::new(),
        }
    }

    pub fn session(&self, peer: u64) -> Option<&Session> {
        self.sessions.get(&peer)
    }

    pub fn is_empty(&self) -> bool {
        self.sessions.is_empty()
    }

    /// Whether a packet from `peer` starting with `wire::MAGIC` is ours to handle: while the
    /// stabilizer is on, or the peer has a session.
    pub fn claims(&self, peer: u64, data: &[u8]) -> bool {
        data.len() >= 2 && data[0] == wire::MAGIC && (self.enabled || self.sessions.contains_key(&peer))
    }

    /// Wraps a game packet if the peer has an active session. False: send it as it is.
    pub fn try_send(&mut self, peer: u64, data: &[u8], unreliable: bool, channel: u8, now: f64, tx: &mut dyn Transport) -> bool {
        if data.is_empty() {
            return false;
        }
        let max_payload = self.max_payload;
        let Some(session) = self.sessions.get_mut(&peer).filter(|s| s.active) else { return false };
        // Once numbered, every reliable packet is, or the copies of later ones could overtake it
        if !unreliable {
            if !session.reliable_wrap() {
                return false;
            }
            session.send_reliable(data, channel, now, tx, max_payload);
            return true;
        }
        if data.len() > max_payload || data[0] != wire::GAME_PACKET_MAGIC {
            return false;
        }
        session.send_data(data, channel, now, tx);
        true
    }

    /// A game packet arrived from the peer as it is.
    pub fn on_game_packet(&mut self, peer: u64, now: f64) {
        if let Some(session) = self.sessions.get_mut(&peer) {
            session.last_heard = now;
            return;
        }
        if self.is_server || !self.enabled || peer == 0 || peer != self.server_peer {
            return;
        }
        // The client is connected: offer the server a session
        let nonce = (self.next_random() as u32) | 1;
        let mut settings = self.settings.clone();
        settings.clamp(None);
        self.sessions.insert(peer, Session::new(peer, nonce, settings, now));
        self.events.push(Event::Started { peer });
    }

    /// A stabilizer packet (starting with `wire::MAGIC`) arrived from the peer.
    pub fn on_packet(&mut self, peer: u64, buffer: &[u8], channel: u8, now: f64, tx: &mut dyn Transport) {
        use wire::*;
        if buffer.len() < 2 {
            return;
        }
        match buffer[1] {
            HELLO => {
                if self.is_server && self.enabled && buffer.len() >= HELLO_LENGTH && buffer[2] == VERSION {
                    self.on_hello(peer, buffer, now, tx);
                }
            }
            HELLO_ACK => {
                let Some(session) = self.sessions.get_mut(&peer) else { return };
                if self.is_server || buffer.len() < HELLO_ACK_LENGTH || buffer[2] != VERSION {
                    return;
                }
                if u32_at(buffer, 3) != session.nonce || session.confirmed {
                    return;
                }
                session.active = true;
                session.confirmed = true;
                session.last_heard = now;
                session.set_reliable_wrap(buffer.len() > HELLO_ACK_LENGTH && buffer[HELLO_ACK_LENGTH] & RELIABLE_FLAG != 0);
                self.events.push(Event::Confirmed { peer });
            }
            _ => {
                let max_payload = self.max_payload;
                if let Some(session) = self.sessions.get_mut(&peer) {
                    session.on_packet(buffer, channel, now, tx, max_payload);
                }
            }
        }
    }

    fn on_hello(&mut self, peer: u64, buffer: &[u8], now: f64, tx: &mut dyn Transport) {
        let nonce = wire::u32_at(buffer, 3);
        if let Some(session) = self.sessions.get_mut(&peer)
            && session.nonce == nonce
        {
            // A repeated Hello of the same session: the HelloAck was lost or late
            session.last_heard = now;
            session.send_hello_ack(tx);
            return;
        }
        let mut settings = Settings::read(&buffer[7..7 + Settings::SERIALIZED_LENGTH]);
        settings.clamp(Some(&self.limits));
        self.close(peer);
        let reliable = settings.reliable != Mode::Off;
        let mut session = Session::new(peer, nonce, settings, now);
        session.active = true;
        session.confirmed = true;
        session.set_reliable_wrap(reliable);
        session.send_hello_ack(tx);
        self.sessions.insert(peer, session);
        self.events.push(Event::Started { peer });
    }

    pub fn close(&mut self, peer: u64) {
        if let Some(session) = self.sessions.remove(&peer) {
            self.events.push(Event::Closed { peer, summary: summary(&session) });
        }
    }

    /// Takes out a link that has carried at most one packet of the peer: a peer that logs in again has just offered it. For
    /// [`Self::put_back`].
    pub fn take_new(&mut self, peer: u64) -> Option<Session> {
        let stats = self.sessions.get(&peer)?.stats();
        let new = stats.data_received == 0 && stats.reliable_delivered <= 1;
        new.then(|| self.sessions.remove(&peer)).flatten()
    }

    pub fn put_back(&mut self, link: Session) {
        self.sessions.insert(link.peer, link);
    }

    pub fn tick(&mut self, now: f64, tx: &mut dyn Transport) {
        let mut closing = Vec::new();
        for session in self.sessions.values_mut() {
            let stale = if self.is_server { now - session.last_heard > self.idle_timeout_ms } else { session.peer != self.server_peer };
            if stale {
                closing.push(session.peer);
            } else if session.tick(now, self.is_server, tx) {
                self.events.push(Event::ModeChanged { peer: session.peer, modes: session.modes() });
            }
        }
        for peer in closing {
            self.close(peer);
        }
    }

    fn next_random(&mut self) -> u64 {
        let mut x = self.rng;
        x ^= x << 13;
        x ^= x >> 7;
        x ^= x << 17;
        self.rng = x;
        x
    }
}

/// One line on a session for the logs, as the plugin's server logs a closed link.
pub fn summary(s: &Session) -> String {
    let t = s.stats();
    let reliable = if s.reliable_wrap() {
        format!(
            "Reliable: sent {}, raced {}, resent {}; received {}, first from the race {}, resends asked {}, transport jumps {}",
            t.reliable_sent,
            t.reliable_copies,
            t.resends_sent,
            t.reliable_delivered,
            t.reliable_raced,
            t.resends_asked,
            s.reliable_jumps()
        )
    } else {
        "Reliable: not raced".into()
    };
    format!(
        "From the client: p99 {:.0} ms, loss {:.1}%, delivered {}, rebuilt {}, lost {}, late {}, duplicates {}, reordered {}. \
         To the client: loss {:.1}%, sent {}, parity {}, copies {}. {reliable}",
        s.p99(),
        s.loss() * 100.0,
        t.delivered,
        t.recovered,
        t.lost,
        t.late,
        t.duplicates,
        t.out_of_order,
        s.remote_loss() * 100.0,
        t.data_sent,
        t.parity_sent,
        t.copies_sent,
    )
}
