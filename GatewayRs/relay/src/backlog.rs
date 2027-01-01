//! `BoundedPacketQueue` from DirectGateway.cs: a FIFO bounded in bytes (payload + 2 per packet)
//! and in the age of its oldest packet. Enqueue refuses when either bound would be exceeded;
//! a deliberate hold suspends age checks but never changes unreliable arrival times.

use std::collections::VecDeque;
use std::time::{Duration, Instant};

use crate::{LinkId, Packet};

pub const TRANSPORT_PACKETS: usize = 8192;
/// What a client sent and its node can't have yet.
pub const CLIENT_PACKETS: usize = 4096;
/// The same in a session, where all of it waits while the client changes its node: one confirmation for each object it has
/// just loaded, so a grid of 8,000 blocks takes over 4,096 at once. They have about 20 bytes each; the limit in bytes
/// stays the bound for memory.
pub const HELD_CLIENT_PACKETS: usize = 32_768;
/// What a client can't have yet, held for a switch or waiting for its transport. The nodes send it at most 2,800 packets
/// ahead, but a node that lets it go sends all that waits there for credit at once, up to 32 MiB (SE-3131). Only a client
/// that much behind is reconnected, and what it gets then comes under credit again.
pub const SERVER_PACKETS: usize = 65_536;
pub const STATE_AGE: Duration = Duration::from_millis(500);
/// A link counts it from a packet's first transmission: a long queue that moves is a slow load or a slow line, not a
/// stalled peer (SE-3103, SE-3309).
pub const RELIABLE_AGE: Duration = Duration::from_secs(10);
/// Per channel of a node link, which all clients of the node share. A large grid means tens of thousands of small
/// reliable messages, and on a far node they drain at 64 per round trip.
pub const NODE_LINK_PACKETS: usize = 65_536;

#[derive(Debug)]
pub struct Backlog {
    packets: VecDeque<(Instant, LinkId, Packet)>,
    oldest_reliable: Option<Instant>,
    held: bool,
    maximum_packets: usize,
    maximum_bytes: usize,
    maximum_age: Option<Duration>,
    bytes: usize,
    started: Option<Instant>,
}

impl Backlog {
    pub fn new(maximum_packets: usize, maximum_bytes: usize, maximum_age: Option<Duration>) -> Self {
        Self { held: false, oldest_reliable: None, packets: VecDeque::new(), maximum_packets, maximum_bytes, maximum_age, bytes: 0, started: None }
    }

    fn size(packet: &Packet) -> usize {
        packet.payload.len() + 2
    }

    pub fn set_held(&mut self, held: bool, now: Instant) {
        if self.held && !held {
            self.started = Some(now);
            if self.oldest_reliable.is_some() {
                self.oldest_reliable = Some(now);
            }
        }
        self.held = held;
    }

    fn too_old(&self, now: Instant) -> bool {
        if self.held {
            return false;
        }
        match (self.maximum_age, self.started) {
            (Some(age), Some(started)) => !self.packets.is_empty() && now.saturating_duration_since(started) > age,
            _ => false,
        }
    }

    /// Returns the packet back when it does not fit (the caller reports the overflow).
    pub fn try_enqueue(&mut self, link: LinkId, packet: Packet, now: Instant) -> Result<(), Packet> {
        let size = Self::size(&packet);
        if self.packets.len() >= self.maximum_packets || self.bytes + size > self.maximum_bytes || self.too_old(now) {
            return Err(packet);
        }
        if self.packets.is_empty() {
            self.started = Some(now);
        }
        self.bytes += size;
        if packet.timed_reliable() {
            self.oldest_reliable.get_or_insert(now);
        }
        self.packets.push_back((now, link, packet));
        Ok(())
    }

    pub fn stalled(&self, now: Instant) -> bool {
        !self.held && self.oldest_reliable.is_some_and(|at| now.saturating_duration_since(at) >= RELIABLE_AGE)
    }

    // The age of a queue counts for the client's only, which is drained in one pass.
    pub fn pop(&mut self) -> Option<(Instant, LinkId, Packet)> {
        let (at, link, packet) = self.packets.pop_front()?;
        if self.packets.is_empty() {
            self.oldest_reliable = None;
        }
        self.bytes -= Self::size(&packet);
        Some((at, link, packet))
    }

    pub fn clear(&mut self) {
        self.packets.clear();
        self.oldest_reliable = None;
        self.bytes = 0;
    }

    pub fn is_expired(&self, now: Instant) -> bool {
        self.too_old(now)
    }

    pub fn is_empty(&self) -> bool {
        self.packets.is_empty()
    }

    pub fn len(&self) -> usize {
        self.packets.len()
    }

    pub fn bytes(&self) -> usize {
        self.bytes
    }

    pub fn age(&self, now: Instant) -> Duration {
        match self.started {
            Some(started) if !self.packets.is_empty() => now.saturating_duration_since(started),
            _ => Duration::ZERO,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn packet(len: usize) -> Packet {
        Packet { channel: 2, delivery: crate::Delivery::ReliableOrdered, payload: vec![0; len] }
    }

    #[test]
    fn bounds_bytes_and_age_like_the_csharp_queue() {
        let start = Instant::now();
        let mut queue = Backlog::new(100, 10, Some(Duration::from_secs(1)));
        assert!(queue.try_enqueue(0, packet(3), start).is_ok()); // 5 bytes
        assert!(queue.try_enqueue(0, packet(3), start).is_ok()); // 10 bytes
        assert!(queue.try_enqueue(0, packet(0), start).is_err()); // 12 > 10
        assert_eq!(queue.bytes(), 10);
        assert!(!queue.is_expired(start + Duration::from_millis(900)));
        assert!(queue.is_expired(start + Duration::from_millis(1100)));
        queue.set_held(true, start + Duration::from_millis(1100));
        queue.set_held(false, start + Duration::from_millis(1100));
        assert!(!queue.is_expired(start + Duration::from_millis(1200)));
        assert_eq!(queue.pop().map(|(_, _, p)| p.payload.len()), Some(3));
        assert_eq!(queue.bytes(), 5);
        queue.clear();
        assert!(queue.is_empty() && queue.bytes() == 0);
        // An empty queue never ages out, and its first packet starts the clock.
        assert!(queue.try_enqueue(0, packet(1), start + Duration::from_secs(60)).is_ok());
    }

    #[test]
    fn unbounded_age() {
        let start = Instant::now();
        let mut queue = Backlog::new(100, 100, None);
        assert!(queue.try_enqueue(0, packet(1), start).is_ok());
        assert!(!queue.is_expired(start + Duration::from_secs(3600)));
    }
}
