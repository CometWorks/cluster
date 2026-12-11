//! SE-2677: the Network Stabilizer's server side on the client links. Each front worker (Direct
//! and Steam) owns one engine for its clients, keyed by client id. Packets of clients without a
//! stabilizer session pass as they are; the node links never see a stabilizer packet.

use std::sync::atomic::Ordering;
use std::time::Instant;

use relay::Delivery;
use serde_json::{Value, json};
use stabilizer::{Engine, Event, wire};

use crate::shared::Shared;

pub struct Stabilizer {
    pub engine: Engine,
    epoch: Instant,
    /// What the engine handed on during the last call: (client, channel, reliable stream, packet).
    pub delivered: Vec<(u64, u8, bool, Vec<u8>)>,
    service: &'static str,
}

impl Stabilizer {
    /// `datagram`: the largest datagram the transport sends unreliably.
    pub fn new(datagram: usize, service: &'static str) -> Self {
        let mut engine = Engine::new(true);
        engine.enabled = false;
        engine.max_payload = datagram - wire::OVERHEAD;
        Self { engine, epoch: Instant::now(), delivered: Vec::new(), service }
    }

    /// The engine's clock: milliseconds since the worker started.
    pub fn ms(&self, at: Instant) -> f64 {
        at.saturating_duration_since(self.epoch).as_secs_f64() * 1000.0
    }

    /// Follows the cluster's switch; it applies to new links only.
    pub fn sync(&mut self, shared: &Shared) {
        self.engine.enabled = shared.stabilizer.load(Ordering::Relaxed);
    }

    /// Whether a packet from the client is the stabilizer's to handle.
    pub fn claims(&self, client_id: u64, payload: &[u8]) -> bool {
        self.engine.claims(client_id, payload)
    }

    pub fn log_events(&mut self) {
        for event in std::mem::take(&mut self.engine.events) {
            match event {
                Event::Started { peer } => {
                    if let Some(session) = self.engine.session(peer) {
                        let s = session.settings();
                        eprintln!(
                            "{} client {peer}: Network Stabilizer link started (jitter {:?}, error correction {:?}, duplicates {:?}, reliable racing {:?})",
                            self.service, s.jitter, s.fec, s.duplicate, s.reliable
                        );
                    }
                }
                Event::ModeChanged { peer, modes } => eprintln!("{} client {peer}: Network Stabilizer link changed: {modes}", self.service),
                Event::Closed { peer, summary } => eprintln!("{} client {peer}: Network Stabilizer link closed. {summary}", self.service),
                Event::Confirmed { .. } => {}
            }
        }
    }

    /// The client's link for the relay status, null without one.
    pub fn status(&self, client_id: u64) -> Value {
        let Some(s) = self.engine.session(client_id) else { return Value::Null };
        let t = s.stats();
        json!({
            "fec": s.fec_on(),
            "duplicates": s.duplicate_on(),
            "jitterBufferMs": s.jitter_on().then(|| s.playout_delay()),
            "reliable": if s.racing_on() { "raced" } else if s.reliable_wrap() { "numbered" } else { "plain" },
            "fromClient": { "p99Ms": s.p99(), "loss": s.loss(), "delivered": t.delivered, "rebuilt": t.recovered, "lost": t.lost, "late": t.late, "duplicates": t.duplicates, "reordered": t.out_of_order },
            "toClient": { "loss": s.remote_loss(), "sent": t.data_sent, "parity": t.parity_sent, "copies": t.copies_sent },
            "reliableSent": t.reliable_sent,
            "reliableDelivered": t.reliable_delivered,
            "reliableRaced": t.reliable_raced,
            "resendsAsked": t.resends_asked,
            "resendsSent": t.resends_sent,
        })
    }
}

/// How the engine wraps a packet to the client: `Some(unreliable)` for the unreliable and the
/// reliable kinds, None for unreliable sequenced packets, which go as they are.
pub fn wrap_kind(delivery: Delivery) -> Option<bool> {
    match delivery {
        Delivery::Unreliable => Some(true),
        Delivery::Sequenced => None,
        _ => Some(false),
    }
}

/// The delivery of a packet the engine handed on, on a link that keeps the delivery method.
pub fn delivery_of(reliable: bool) -> Delivery {
    if reliable { Delivery::ReliableOrdered } else { Delivery::Unreliable }
}
