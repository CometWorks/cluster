//! Bound gameplay in the worker mailboxes without blocking control messages or other sessions.
use std::collections::HashMap;
use std::sync::Mutex;
use std::time::Instant;

use relay::backlog::{HELD_CLIENT_PACKETS, RELIABLE_AGE, SERVER_PACKETS, STATE_AGE};
use relay::{Event, LinkId, Packet, Which};

use crate::node::NodeCmd;
use crate::shared::Shared;
use crate::worker::report;

/// The most packets and bytes. A node that lets a client go sends all that waits there at once,
/// and a session what its client sent during a change of node.
fn limits(side: Which) -> (usize, usize) {
    match side {
        Which::Client => (HELD_CLIENT_PACKETS, 16 * 1024 * 1024),
        Which::Server => (SERVER_PACKETS, 48 * 1024 * 1024),
    }
}

#[derive(Default)]
struct Pending {
    count: usize,
    bytes: usize,
    failed: bool,
    inputs: HashMap<(LinkId, u8), (Instant, Packet)>,
}

#[derive(Default)]
pub struct Traffic(Mutex<HashMap<u64, Pending>>);

pub struct Queued {
    client: u64,
    session: u64,
    link: LinkId,
    item: Item,
}

enum Item {
    Input(u8),
    Packet(Instant, Packet),
}

impl Traffic {
    pub fn enqueue(&self, shared: &Shared, client: u64, link: LinkId, packet: Packet, side: Which) -> Option<Queued> {
        let session = shared.route_owner(client)?.session;
        let mut queues = self.0.lock().unwrap();
        let pending = queues.entry(session).or_default();
        if pending.failed {
            return None;
        }
        let now = Instant::now();
        let input = side == Which::Client && packet.unreliable() && packet.is_client_update();
        let size = packet.payload.len();
        let (max_packets, max_bytes) = limits(side);
        if input && let Some(slot) = pending.inputs.get_mut(&(link, packet.payload[9])) {
            let bytes = pending.bytes - slot.1.payload.len() + size;
            if bytes <= max_bytes {
                *slot = (now, packet);
                pending.bytes = bytes;
            }
            return None;
        }
        if pending.count >= max_packets || size > max_bytes - pending.bytes {
            let reliable = !packet.unreliable();
            pending.failed = reliable;
            if pending.count == 0 {
                queues.remove(&session);
            }
            drop(queues);
            if reliable {
                report(shared, client, session, Event::BacklogOverflow(side));
            } else if side == Which::Server {
                refund(shared, client, link, size);
            }
            return None;
        }
        pending.count += 1;
        pending.bytes += size;
        let item = if input {
            let receiver = packet.payload[9];
            pending.inputs.insert((link, receiver), (now, packet));
            Item::Input(receiver)
        } else {
            Item::Packet(now, packet)
        };
        Some(Queued { client, session, link, item })
    }

    pub fn take(&self, shared: &Shared, queued: Queued, side: Which, now: Instant) -> Option<(u64, LinkId, Packet)> {
        let Queued { client, session, link, item } = queued;
        let mut queues = self.0.lock().unwrap();
        let pending = queues.get_mut(&session)?;
        let (at, packet) = match item {
            Item::Input(receiver) => pending.inputs.remove(&(link, receiver))?,
            Item::Packet(at, packet) => (at, packet),
        };
        pending.count -= 1;
        pending.bytes -= packet.payload.len();
        let failed = pending.failed;
        let age = now.saturating_duration_since(at);
        let stalled = age >= RELIABLE_AGE && !packet.unreliable();
        pending.failed |= stalled;
        if pending.count == 0 {
            queues.remove(&session);
        }
        drop(queues);
        // Detach and link loss clear credit. AttachAck grants a fresh window, so a late
        // refund from a failed or superseded session would inflate its replacement's credit.
        if failed || shared.owner(client).is_none_or(|o| o.session != session) {
            return None;
        }
        if stalled {
            report(shared, client, session, Event::AckBacklog);
            return None;
        }
        if packet.unreliable() && (age >= STATE_AGE || (side == Which::Client && shared.paused())) {
            if side == Which::Server {
                refund(shared, client, link, packet.payload.len());
            }
            return None;
        }
        Some((client, link, packet))
    }
}

fn refund(shared: &Shared, client_id: u64, link: LinkId, size: usize) {
    shared.to_node(NodeCmd::Credit { link, client_id, credit: (size as i64 + relay::CREDIT_OVERHEAD) as i32 });
}
