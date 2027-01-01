//! gateway-rs relay core (T-0229, Docs/Gateway/RelayIpc.md): one client session's routing state and
//! the per-packet rules of the C# relay - `SendToBackend`, `SendToClient`, `ShouldRelayServerPacket`,
//! `ReplenishClientCredit`, `FlushClientBacklog`/`FlushServerBacklog` and the session maintenance
//! checks - without any I/O. The transport layer owns sockets and threads and implements [`Io`];
//! ClusterRegistry (C#) makes every session decision and drives this state with [`SessionUpdate`].
//!
//! While forwarding is blocked, discard single-part CLIENT_UPDATE frames and queue the rest.
//! Drain that backlog before forwarding new traffic when the route reopens.

pub mod backlog;
pub mod frame;

use std::time::{Duration, Instant};

use backlog::Backlog;
use frame::{FrameError, game_message_id, message};

/// The transport's handle for a node link (one per node endpoint).
pub type LinkId = u32;

/// LiteNetLib `DeliveryMethod`, with its wire values (`ClientSend` carries it as a byte).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(u8)]
pub enum Delivery {
    ReliableUnordered = 0,
    Sequenced = 1,
    ReliableOrdered = 2,
    ReliableSequenced = 3,
    Unreliable = 4,
}

impl Delivery {
    pub fn from_byte(value: u8) -> Option<Self> {
        Some(match value {
            0 => Self::ReliableUnordered,
            1 => Self::Sequenced,
            2 => Self::ReliableOrdered,
            3 => Self::ReliableSequenced,
            4 => Self::Unreliable,
            _ => return None,
        })
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Packet {
    pub channel: u8,
    pub delivery: Delivery,
    pub payload: Vec<u8>,
}

impl Packet {
    pub fn unreliable(&self) -> bool {
        matches!(self.delivery, Delivery::Unreliable | Delivery::Sequenced)
    }

    // A login can wait through a deliberate boot pause before admission.
    pub fn timed_reliable(&self) -> bool {
        !self.unreliable() && !self.is_login()
    }

    pub fn is_login(&self) -> bool {
        self.channel == frame::GAME_CHANNEL
            && matches!(self.payload.as_slice(), [0xCE, _, _, _, _, _, 0, 1, message::CLIENT_CONNECTED, _, ..])
    }

    /// Only a complete, single-part input can be dropped independently. Session validates the CRC.
    pub fn is_client_update(&self) -> bool {
        self.channel == frame::GAME_CHANNEL
            && matches!(self.payload.as_slice(), [0xCE, _, _, _, _, _, 0, 1, message::CLIENT_UPDATE, _, ..])
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Which {
    Client,
    Server,
}

impl Which {
    pub fn name(self) -> &'static str {
        match self {
            Which::Client => "client",
            Which::Server => "server",
        }
    }
}

/// What the session reports to ClusterRegistry (`ClientMessage` / `ClientEvent`).
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Event {
    /// CLIENT_CONNECTED (14) or CLIENT_READY (8); the packet is relayed by the rules regardless.
    ClientMessage { message_id: u8, packet: Packet },
    TargetReady { link: LinkId },
    BacklogOverflow(Which),
    BacklogExpired,
    AckBacklog,
    DuplicateServerData,
    Silent,
    /// The end of a backend switch, unless no node packet came during it (SE-3098). `late_sent` and `late_held`:
    /// reliable packets of the node being left that came after the switch began, passed on at once or held.
    /// `held`: all packets held at the end, for `held_ms`.
    SwitchPackets { late_sent: u32, late_held: u32, held: usize, held_ms: u64 },
    /// The last packet that waited behind the client's transport went there: how many did, the longest wait of one, and how
    /// long there were some. From there each has the transport's queue ahead of it, 4096 packets.
    Waited { packets: usize, longest_ms: u64, ms: u64 },
}

/// The data plane under one session: the transport implements it per worker.
pub trait Io {
    /// The global relay pause (`Paused`).
    fn paused(&self) -> bool;
    fn link_connected(&self, link: LinkId) -> bool;
    /// A Relay frame toward a node (the node-link envelope is the transport's).
    fn send_to_node(&mut self, link: LinkId, client_id: u64, packet: Packet);
    /// Sends to the client; `None` when the client is not connected (the packet is dropped),
    /// otherwise the client's reliable queue length AFTER the send.
    fn send_to_client(&mut self, client_id: u64, packet: Packet) -> Option<usize>;
    /// The client's reliable queue length, `None` when not connected.
    fn client_reliable_queue(&self, client_id: u64) -> Option<usize>;
    fn send_credit(&mut self, link: LinkId, client_id: u64, bytes: i32);
    fn event(&mut self, client_id: u64, session: u64, event: Event);
}

/// Flow-control and backlog limits (`Config.backlog`, `Config.credit`); defaults are the C# constants.
#[derive(Debug, Clone, Copy)]
pub struct Limits {
    pub client_backlog_bytes: usize,
    pub client_backlog_age: Duration,
    pub server_backlog_bytes: usize,
    pub withhold_above: usize,
    pub release_below: usize,
    pub ack_backlog_limit: Duration,
    /// A condition C# has not acted on yet is reported again after this long.
    pub report_interval: Duration,
}

impl Default for Limits {
    fn default() -> Self {
        Self {
            client_backlog_bytes: 4 * 1024 * 1024,
            client_backlog_age: Duration::from_secs(10),
            // The 32 MiB that a node lets go at once, and what the next one may send ahead.
            server_backlog_bytes: 48 * 1024 * 1024,
            withhold_above: 4096,
            release_below: 3072,
            ack_backlog_limit: Duration::from_secs(10),
            report_interval: Duration::from_secs(1),
        }
    }
}

/// Credit per relayed packet on top of its payload (`SendToClient`): the envelope, and 1500 so that the window of 4 MiB is
/// at most 2,800 packets. The client's channel takes 8,192 and credit is withheld from 4,096 on. Counted by size alone,
/// 48 new grids in small messages reached 8,192 and cost the client the connection (SE-3133). `MessageCredit` in C#.
pub const CREDIT_OVERHEAD: i64 = 10 + 1500;

/// `SessionUpdate`: present fields are applied in one step, then the flushes run.
/// `link`/`validation_link` are `Some(None)` for an explicit null.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct SessionUpdate {
    pub link: Option<Option<LinkId>>,
    pub attached: Option<bool>,
    pub routable: Option<bool>,
    pub switching: Option<bool>,
    /// T-0357: admitted, the Attach is being retried by ClusterRegistry (bounded there).
    pub attach_pending: Option<bool>,
    pub buffer_server: Option<bool>,
    pub suppress_join: Option<bool>,
    pub validation_link: Option<Option<LinkId>>,
    pub flush_client: bool,
    pub flush_server: bool,
    pub discard_server: bool,
    pub reset_type_table: bool,
}

/// Status of one session (`Status`).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SessionStatus {
    pub link: Option<LinkId>,
    pub attached: bool,
    pub routable: bool,
    pub switching: bool,
    pub attach_pending: bool,
    pub buffer_server: bool,
    pub suppress_join: bool,
    pub type_table_sent: bool,
    pub client_backlog_packets: usize,
    pub client_backlog_bytes: usize,
    pub server_backlog_packets: usize,
    pub server_backlog_bytes: usize,
    pub waiting_packets: usize,
    pub withheld_credit: i64,
    pub reliable_backlog_ms: Option<u64>,
    pub duplicate_server_data: u64,
    /// Since the attached node last sent this client anything (C#'s `LastNodeActivity`).
    pub node_idle_ms: u64,
}

#[derive(Debug)]
pub struct Session {
    pub client_id: u64,
    pub session: u64,
    link: Option<LinkId>,
    attached: bool,
    was_attached: bool,
    routable: bool,
    switching: bool,
    /// The link at the start of the current switch.
    left_link: Option<LinkId>,
    late_sent: u32,
    late_held: u32,
    attach_pending: bool,
    buffer_server: bool,
    suppress_join: bool,
    validation_link: Option<LinkId>,
    /// Re-armed by every update that carries a validation link; one `TargetReady` per arming.
    target_armed: bool,
    type_table_sent: bool,
    client_backlog: Backlog,
    server_backlog: Backlog,
    /// Behind the client's transport, which takes no more than [`Limits::withhold_above`] and so never overflows.
    waiting: Backlog,
    /// Of those that waited since `waiting` was last empty: their number and the longest wait.
    waited: (usize, Duration),
    withheld_credit: i64,
    reliable_backlog_started: Option<Instant>,
    /// Since when nothing has left the client's transport, and the queue there at the last look with what was added since.
    acked: Instant,
    expected_queue: usize,
    connect_packet: Option<Packet>,
    duplicate_server_data: u64,
    last_client_activity: Instant,
    last_node_activity: Instant,
    limits: Limits,
    failed: Option<Report>,
    reported: [Option<Instant>; 4],
}

#[derive(Clone, Copy, Debug)]
enum Report {
    ClientOverflow = 0,
    ServerOverflow = 1,
    Expired = 2,
    AckBacklog = 3,
}

impl Session {
    pub fn new(client_id: u64, session: u64, limits: Limits, now: Instant) -> Self {
        Self {
            client_id,
            session,
            link: None,
            attached: false,
            was_attached: false,
            routable: false,
            switching: false,
            left_link: None,
            late_sent: 0,
            late_held: 0,
            attach_pending: false,
            buffer_server: false,
            suppress_join: false,
            validation_link: None,
            target_armed: false,
            type_table_sent: false,
            client_backlog: Backlog::new(backlog::HELD_CLIENT_PACKETS, limits.client_backlog_bytes, Some(limits.client_backlog_age)),
            server_backlog: Backlog::new(backlog::SERVER_PACKETS, limits.server_backlog_bytes, None),
            waiting: Backlog::new(backlog::SERVER_PACKETS, limits.server_backlog_bytes, None),
            waited: (0, Duration::ZERO),
            withheld_credit: 0,
            reliable_backlog_started: None,
            acked: now,
            expected_queue: 0,
            connect_packet: None,
            duplicate_server_data: 0,
            last_client_activity: now,
            last_node_activity: now,
            limits,
            failed: None,
            reported: [None; 4],
        }
    }

    pub fn link(&self) -> Option<LinkId> {
        self.link
    }

    pub fn connect_packet(&self) -> Option<&Packet> {
        self.connect_packet.as_ref()
    }

    pub fn last_client_activity(&self) -> Instant {
        self.last_client_activity
    }

    fn event(&self, io: &mut impl Io, event: Event) {
        io.event(self.client_id, self.session, event);
    }

    /// Reports a standing condition at most once per `report_interval`: C# may legitimately ignore
    /// one (a pending join is exempt from the backlog age), and a lost report must not wedge a client.
    fn report(&mut self, io: &mut impl Io, kind: Report, event: Event, now: Instant) {
        let slot = &mut self.reported[kind as usize];
        if slot.is_some_and(|at| now.saturating_duration_since(at) < self.limits.report_interval) {
            return;
        }
        *slot = Some(now);
        self.event(io, event);
    }

    /// The `SendToBackend` condition: the client may reach its node now.
    fn forwardable(&self, io: &impl Io) -> Option<LinkId> {
        let link = self.link?;
        (!io.paused() && !self.switching && self.routable && self.attached && io.link_connected(link)).then_some(link)
    }

    /// A deliberate hold: the relay pause, a backend switch, or (T-0357) an admitted client whose
    /// Attach ClusterRegistry is still retrying. Each is bounded by its owner (the operator's
    /// resume, the switch's timeouts, the 90 s attach deadline), so the backlog's age is no
    /// evidence of a stuck client while it stands; the byte cap and the silence check still apply.
    fn held(&self, io: &impl Io) -> bool {
        io.paused() || self.switching || self.attach_pending
    }

    // ---------------------------------------------------------------- client -> node

    /// A packet from the client. `Err` is an invalid game frame: the C# relay drops it (and keeps
    /// the client), so the caller only counts it.
    pub fn on_client_packet(&mut self, packet: Packet, now: Instant, io: &mut impl Io) -> Result<(), FrameError> {
        self.last_client_activity = now;
        if let Some(id) = game_message_id(packet.channel, &packet.payload)? {
            if id == message::CLIENT_CONNECTED {
                self.connect_packet = Some(packet.clone());
            }
            if matches!(id, message::CLIENT_CONNECTED | message::CLIENT_READY | message::REPLICATION_REQUEST) {
                self.event(io, Event::ClientMessage { message_id: id, packet: packet.clone() });
            }
        }
        self.send_to_backend(packet, now, io);
        Ok(())
    }

    fn send_to_backend(&mut self, packet: Packet, now: Instant, io: &mut impl Io) {
        if let Some(reason) = self.failed {
            self.fail(reason, now, io);
            return;
        }
        self.client_backlog.set_held(self.held(io), now);
        if let Some(link) = self.forwardable(io) {
            self.drain_client_backlog(link, now, io);
            if self.failed.is_some() {
                return;
            }
            io.send_to_node(link, self.client_id, packet);
            return;
        }
        // A switch or a region hold can last seconds. Only the next live input is useful.
        if packet.unreliable() && packet.is_client_update() {
            return;
        }
        if let Err(packet) = self.client_backlog.try_enqueue(0, packet, now) && !packet.unreliable() {
            self.fail(Report::ClientOverflow, now, io);
        }
    }

    fn drain_client_backlog(&mut self, link: LinkId, now: Instant, io: &mut impl Io) {
        if self.client_backlog.stalled(now) {
            self.reliable_stalled(now, io);
            return;
        }
        while let Some((at, _, held)) = self.client_backlog.pop() {
            if held.unreliable() && now.saturating_duration_since(at) >= backlog::STATE_AGE {
                continue;
            }
            io.send_to_node(link, self.client_id, held);
        }
    }

    /// Drains the client backlog if forwarding is allowed now. The transport calls it after
    /// anything outside the session changes the condition: the pause, a link (re)connecting.
    pub fn poll_flush(&mut self, now: Instant, io: &mut impl Io) {
        self.client_backlog.set_held(self.held(io), now);
        if self.failed.is_none() && !self.client_backlog.is_empty()
            && let Some(link) = self.forwardable(io)
        {
            self.drain_client_backlog(link, now, io);
        }
    }

    /// `ReplayConnect` (`AttachBackend`): the captured CLIENT_CONNECTED to the current link.
    pub fn replay_connect(&self, io: &mut impl Io) -> bool {
        match (&self.connect_packet, self.link) {
            (Some(packet), Some(link)) => {
                io.send_to_node(link, self.client_id, packet.clone());
                true
            }
            _ => false,
        }
    }

    // ---------------------------------------------------------------- node -> client

    /// A Relay frame for this client from node link `from`. `Err` is an invalid game frame: the C#
    /// relay disconnects the node link for it, so the caller closes `from`.
    pub fn on_node_packet(&mut self, from: LinkId, packet: Packet, now: Instant, io: &mut impl Io) -> Result<(), FrameError> {
        // SE-3167: before the first attach the node still sends what waited for an older session of the client (SE-3131).
        if self.failed.is_some() || self.link != Some(from) || !self.was_attached {
            return Ok(());
        }
        self.last_node_activity = now;
        let message_id = game_message_id(packet.channel, &packet.payload)?;
        if let Some(id) = message_id {
            if self.suppress_join && self.type_table_sent && message::JOIN_SEQUENCE.contains(&id) {
                return Ok(());
            }
            if id == message::SERVER_DATA {
                if self.type_table_sent {
                    self.duplicate_server_data += 1;
                    self.event(io, Event::DuplicateServerData);
                    return Ok(());
                }
                self.type_table_sent = true;
            }
            if id == message::TARGET_READY && self.target_armed && self.validation_link == Some(from) {
                self.target_armed = false;
                self.event(io, Event::TargetReady { link: from });
            }
        }
        if self.switching && self.left_link == Some(from) && !packet.unreliable() {
            if self.buffer_server {
                self.late_held += 1;
            } else {
                self.late_sent += 1;
            }
        }
        if self.buffer_server {
            if let Err(packet) = self.server_backlog.try_enqueue(from, packet, now) {
                if packet.unreliable() {
                    send_credit(io, from, self.client_id, packet.payload.len() as i64 + CREDIT_OVERHEAD);
                } else {
                    self.fail(Report::ServerOverflow, now, io);
                }
            }
        } else {
            self.send_to_client(from, packet, now, io);
        }
        Ok(())
    }

    /// `SendToClient`: relay and pay the node credit. A reliable packet that the client's transport shouldn't take now waits
    /// here instead: a transport that overflows costs the client the connection, and the same flood comes again after the
    /// reconnect (SE-3133).
    fn send_to_client(&mut self, from: LinkId, packet: Packet, now: Instant, io: &mut impl Io) {
        if self.failed.is_some() {
            return;
        }
        if packet.unreliable() || self.waiting.is_empty() && self.has_room(io) {
            self.pass(from, packet, now, io);
            return;
        }
        self.reliable_backlog_started.get_or_insert(now);
        if self.waiting.try_enqueue(from, packet, now).is_err() {
            self.fail(Report::ServerOverflow, now, io);
        }
    }

    /// Also without a transport: there `pass` drops the packet.
    fn has_room(&self, io: &impl Io) -> bool {
        io.client_reliable_queue(self.client_id).is_none_or(|queue| queue < self.limits.withhold_above)
    }

    /// Credit is withheld while the client's reliable queue is congested, and only the node that serves the client now gets
    /// any: another one starts with a window of its own.
    fn pass(&mut self, from: LinkId, packet: Packet, now: Instant, io: &mut impl Io) {
        let cost = packet.payload.len() as i64 + CREDIT_OVERHEAD;
        let before = io.client_reliable_queue(self.client_id).unwrap_or(0);
        let Some(queue) = io.send_to_client(self.client_id, packet) else { return };
        self.expected_queue += queue.saturating_sub(before);
        if queue >= self.limits.withhold_above {
            self.reliable_backlog_started.get_or_insert(now);
        }
        if self.link != Some(from) {
            return;
        }
        self.withheld_credit += cost;
        if self.reliable_backlog_started.is_none() {
            let credit = std::mem::take(&mut self.withheld_credit);
            send_credit(io, from, self.client_id, credit);
        }
    }

    fn drain_waiting(&mut self, now: Instant, io: &mut impl Io) {
        let since = self.waiting.age(now);
        while self.has_room(io) {
            let Some((at, from, packet)) = self.waiting.pop() else { break };
            self.waited = (self.waited.0 + 1, self.waited.1.max(now.saturating_duration_since(at)));
            self.pass(from, packet, now, io);
        }
        if self.waited.0 != 0 && self.waiting.is_empty() {
            let (packets, longest) = std::mem::take(&mut self.waited);
            self.event(io, Event::Waited { packets, longest_ms: longest.as_millis() as u64, ms: since.as_millis() as u64 });
        }
    }

    // ---------------------------------------------------------------- control

    /// Applies a `SessionUpdate` from ClusterRegistry, then its flushes.
    pub fn apply(&mut self, update: &SessionUpdate, now: Instant, io: &mut impl Io) {
        if update.switching == Some(true) && !self.switching {
            self.left_link = self.link;
            (self.late_sent, self.late_held) = (0, 0);
        } else if update.switching == Some(false) && self.switching {
            let held = self.server_backlog.len();
            if held > 0 || self.late_sent > 0 || self.late_held > 0 {
                let held_ms = self.server_backlog.age(now).as_millis() as u64;
                self.event(
                    io,
                    Event::SwitchPackets { late_sent: self.late_sent, late_held: self.late_held, held, held_ms },
                );
            }
        }
        if let Some(link) = update.link {
            if link != self.link {
                self.withheld_credit = 0;
            }
            self.link = link;
        }
        if let Some(value) = update.attached {
            self.attached = value;
            self.was_attached |= value;
        }
        if let Some(value) = update.routable {
            self.routable = value;
        }
        if let Some(value) = update.switching {
            self.switching = value;
        }
        if let Some(value) = update.attach_pending {
            self.attach_pending = value;
        }
        if let Some(value) = update.buffer_server {
            self.buffer_server = value;
        }
        if let Some(value) = update.suppress_join {
            self.suppress_join = value;
        }
        if let Some(link) = update.validation_link {
            self.validation_link = link;
            self.target_armed = link.is_some();
        }
        if update.reset_type_table {
            self.type_table_sent = false;
        }
        if update.discard_server {
            self.server_backlog.clear();
        }
        // T-0296 r3: not buffering means nothing stays held. ClusterRegistry flushes while
        // `bufferServer` is still set and clears the flag in a second update, so a node packet
        // between the two was enqueued and then stranded by an update that carried no flush.
        if update.flush_server || !self.buffer_server {
            while let Some((at, from, packet)) = self.server_backlog.pop() {
                if packet.unreliable() && now.saturating_duration_since(at) >= backlog::STATE_AGE {
                    if self.link == Some(from) {
                        send_credit(io, from, self.client_id, packet.payload.len() as i64 + CREDIT_OVERHEAD);
                    }
                } else {
                    self.send_to_client(from, packet, now, io);
                }
            }
        }
        // flush_client is implied: the backlog drains whenever forwarding is allowed.
        self.poll_flush(now, io);
    }

    pub fn reliable_stalled(&mut self, now: Instant, io: &mut impl Io) {
        self.fail(Report::AckBacklog, now, io);
    }

    pub fn needs_reconnect(&self) -> bool {
        self.failed.is_some()
    }

    fn fail(&mut self, reason: Report, now: Instant, io: &mut impl Io) {
        let reason = *self.failed.get_or_insert(reason);
        let event = match reason {
            Report::ClientOverflow => Event::BacklogOverflow(Which::Client),
            Report::ServerOverflow => Event::BacklogOverflow(Which::Server),
            Report::AckBacklog => Event::AckBacklog,
            Report::Expired => Event::BacklogExpired,
        };
        self.report(io, reason, event, now);
    }

    /// Every ~100 ms (`StartSessionMaintenance`): credit release, then the liveness checks.
    /// `silence_limit` is for transports with no disconnect detection of their own (Steam P2P).
    pub fn maintain(&mut self, now: Instant, silence_limit: Option<Duration>, io: &mut impl Io) {
        if let Some(reason) = self.failed {
            self.fail(reason, now, io);
            return;
        }
        let queue = io.client_reliable_queue(self.client_id).unwrap_or(0);
        if queue < self.expected_queue || queue == 0 {
            self.acked = now;
        }
        self.expected_queue = queue;
        self.drain_waiting(now, io);
        self.replenish_credit(io);
        // C# acts on an expired backlog only once the client is admitted (`Credential != null`),
        // and a pending join falls through to the checks below; so the report does not end the pass.
        // T-0357: the hold is exempt for as long as it STANDS, not only when a packet arrives in
        // it. A joining client sends its login and then waits, so nothing refreshed the age and a
        // join admitted under the boot pause was reported expired 10 s after its login
        // (2026-10-01 23:44:48), two seconds before the resume that would have attached it.
        self.client_backlog.set_held(self.held(io), now);
        if self.client_backlog.is_expired(now) {
            self.report(io, Report::Expired, Event::BacklogExpired, now);
        }
        // A long queue on a far client is a slow load. Only one that doesn't move at all is stuck.
        if self
            .reliable_backlog_started
            .is_some_and(|started| now.saturating_duration_since(started.max(self.acked)) >= self.limits.ack_backlog_limit)
        {
            self.reliable_stalled(now, io);
        } else if silence_limit.is_some_and(|limit| now.saturating_duration_since(self.last_client_activity) >= limit) {
            // Silence ends the session in C#; report it once.
            self.last_client_activity = now;
            self.event(io, Event::Silent);
        }
    }

    /// `ReplenishClientCredit`.
    fn replenish_credit(&mut self, io: &mut impl Io) {
        if self.reliable_backlog_started.is_none() {
            return;
        }
        match io.client_reliable_queue(self.client_id) {
            Some(queue) if queue < self.limits.release_below && self.waiting.is_empty() => {}
            _ => return,
        }
        self.reliable_backlog_started = None;
        let credit = std::mem::take(&mut self.withheld_credit);
        if credit != 0
            && let Some(link) = self.link
        {
            send_credit(io, link, self.client_id, credit);
        }
    }

    pub fn status(&self, now: Instant) -> SessionStatus {
        SessionStatus {
            link: self.link,
            attached: self.attached,
            routable: self.routable,
            switching: self.switching,
            attach_pending: self.attach_pending,
            buffer_server: self.buffer_server,
            suppress_join: self.suppress_join,
            type_table_sent: self.type_table_sent,
            client_backlog_packets: self.client_backlog.len(),
            client_backlog_bytes: self.client_backlog.bytes(),
            server_backlog_packets: self.server_backlog.len(),
            server_backlog_bytes: self.server_backlog.bytes(),
            waiting_packets: self.waiting.len(),
            withheld_credit: self.withheld_credit,
            reliable_backlog_ms: self.reliable_backlog_started.map(|at| now.saturating_duration_since(at).as_millis() as u64),
            duplicate_server_data: self.duplicate_server_data,
            node_idle_ms: now.saturating_duration_since(self.last_node_activity).as_millis() as u64,
        }
    }
}

/// C# keeps credit in an `int`; a larger sum (never seen) is paid in `i32::MAX` slices.
fn send_credit(io: &mut impl Io, link: LinkId, client_id: u64, mut credit: i64) {
    while credit > 0 {
        let slice = credit.min(i32::MAX as i64);
        io.send_credit(link, client_id, slice as i32);
        credit -= slice;
    }
}

#[cfg(test)]
mod tests;
