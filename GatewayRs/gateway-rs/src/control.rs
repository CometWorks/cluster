//! The control thread: applies what ClusterRegistry sends. It starts the data plane on the first
//! `Config`, and routes every per-client command to the worker that owns the client and every
//! link command to the node-link thread. It holds no packet-path lock.

use std::net::{IpAddr, Ipv4Addr, Ipv6Addr, SocketAddr, SocketAddrV4};
use std::sync::Arc;
use std::sync::atomic::Ordering;
use std::time::Duration;

use crossbeam_channel::Receiver;
use serde_json::json;

use crate::ipc::{Config, Inbound, SessionUpdate, types};
use crate::node::{NodeCmd, NodeThread};
use crate::shared::Shared;
use crate::steam::{RealSteam, SteamWorker, start_query_thread};
use crate::worker::{Worker, WorkerCmd, WorkerConfig};

pub struct Options {
    pub workers: u16,
}

/// SE-2194: a lost IPC on a region relay is held for `Config.holdSeconds` before the clients go.
const HOLD_POLL: Duration = Duration::from_millis(250);
/// SE-2364: a loss this soon after a return from a hold continues that hold, as the Registry continues its link-loss
/// window (GatewayRegistry.LinkLossQuiet). A fresh hold would keep clients on nodes the window has declared Dead.
const LINK_LOSS_QUIET: Duration = Duration::from_secs(30);

/// SE-2364: where a hold that starts at `now` counts from: the earlier hold's start when the link came back from it
/// (`back`) less than `LINK_LOSS_QUIET` ago, otherwise `now`.
fn hold_start(now: std::time::Instant, back: Option<(std::time::Instant, std::time::Instant)>) -> std::time::Instant {
    match back {
        Some((since, at)) if now.duration_since(at) < LINK_LOSS_QUIET => since,
        _ => now,
    }
}

/// SE-2417: when a hold that counts from `since` ends. A loss before `window.0` continues the Registry's
/// link-loss window, which then ends the hold by `window.1` whatever the relay's own hold says: that hold may
/// have ended before the return (its players rejoined) or never started (the window opened for a host-side
/// restart). The bool says the window cut the hold short.
fn hold_end(
    now: std::time::Instant,
    since: std::time::Instant,
    hold: Duration,
    window: Option<(std::time::Instant, std::time::Instant)>,
) -> (std::time::Instant, bool) {
    let own = since + hold;
    match window {
        Some((before, end)) if now < before && end < own => (end, true),
        _ => (own, false),
    }
}

/// Seconds from the Registry, never negative or NaN.
fn seconds(value: f64) -> Duration {
    Duration::from_secs_f64(if value.is_finite() && value > 0.0 { value } else { 0.0 })
}

pub fn default_workers() -> u16 {
    let cores = std::thread::available_parallelism().map_or(1, |n| n.get());
    cores.saturating_sub(2).clamp(1, 8) as u16
}

pub fn run(shared: Arc<Shared>, inbound: Receiver<Inbound>, options: Options) {
    let mut started: Option<Config> = None;
    // SE-2194: while the IPC is lost and held, when the hold ends; and whether Steam was taken off the list.
    let mut hold_until: Option<std::time::Instant> = None;
    // SE-2364: the start of the hold the IPC last came back from, and when it came back.
    let mut hold_since: Option<std::time::Instant> = None;
    let mut back: Option<(std::time::Instant, std::time::Instant)> = None;
    // SE-2417: until when a loss continues the Registry's link-loss window, and when that window ends the hold.
    let mut window: Option<(std::time::Instant, std::time::Instant)> = None;
    let mut unlisted = false;
    loop {
        let message = match inbound.recv_timeout(HOLD_POLL) {
            Ok(message) => message,
            Err(crossbeam_channel::RecvTimeoutError::Timeout) => {
                if hold_until.is_some_and(|until| std::time::Instant::now() >= until) {
                    hold_until = None;
                    eprintln!("WARNING: relay IPC: the hold ended without ClusterGateway; every client is force-reconnected");
                    shared.to_all_workers(|| WorkerCmd::IpcLost);
                    if let Some(steam) = shared.steam.get() {
                        steam.send(WorkerCmd::SteamAdvertise(false));
                        unlisted = true;
                    }
                }
                continue;
            }
            Err(crossbeam_channel::RecvTimeoutError::Disconnected) => return,
        };
        match message {
            Inbound::Ready { build } => {
                eprintln!("relay IPC: ClusterGateway connected (build {build})");
                if hold_until.take().is_some() {
                    back = hold_since.map(|since| (since, std::time::Instant::now()));
                    eprintln!("relay IPC: back within the hold; {} client(s) kept", shared.sessions().len());
                }
                let sessions: Vec<_> = shared.sessions().into_iter().map(|(client_id, session)| json!({ "clientId": client_id, "session": session })).collect();
                shared.ipc.send_json(types::SESSIONS_SNAPSHOT, 0, &json!({ "sessions": sessions }));
            }
            Inbound::Lost { .. } => {
                let hold = started.as_ref().map_or(0.0, |config| config.hold_seconds);
                if hold > 0.0 {
                    let now = std::time::Instant::now();
                    let since = hold_start(now, back.take());
                    let (until, follows) = hold_end(now, since, Duration::from_secs_f64(hold), window.take());
                    if follows {
                        let left = until.saturating_duration_since(now).as_secs_f64();
                        eprintln!(
                            "relay IPC: holding {} client(s) for the {left:.0} s left of the link-loss window the cut continues (SE-2417)",
                            shared.sessions().len()
                        );
                    } else if since == now {
                        eprintln!("relay IPC: holding {} client(s) for {hold:.0} s on the last routing state", shared.sessions().len());
                    } else {
                        let left = until.saturating_duration_since(now).as_secs_f64();
                        eprintln!(
                            "relay IPC: holding {} client(s) for the {left:.0} s left of the hold (the link flapped: the hold continues, SE-2364)",
                            shared.sessions().len()
                        );
                    }
                    hold_since = Some(since);
                    hold_until = Some(until);
                } else {
                    shared.to_all_workers(|| WorkerCmd::IpcLost);
                }
            }
            Inbound::Config(config) => {
                // SE-2677: any Config may switch the stabilizer; it applies to the client links that start after it.
                let stabilizer = config.network_stabilizer;
                if shared.stabilizer.swap(stabilizer, Ordering::AcqRel) != stabilizer || started.is_none() {
                    eprintln!("Network Stabilizer {} for new client links", if stabilizer { "on" } else { "off" });
                }
                match &started {
                    None => match start(&shared, &config, &options) {
                        Ok(()) => started = Some(*config),
                        Err(error) => {
                            eprintln!("ERROR: gateway-rs could not start its data plane: {error}");
                            std::process::exit(2);
                        }
                    },
                    Some(running) => {
                        if running.direct != config.direct || running.steam != config.steam {
                            eprintln!("WARNING: Config changes the listeners; gateway-rs keeps its sockets until it is restarted");
                        }
                        shared.to_node(NodeCmd::Config { join_token: config.join_token.clone(), channels: config.node_link_channels });
                        let mut running = running.clone();
                        running.hold_seconds = config.hold_seconds;
                        started = Some(running);
                    }
                }
            }
            Inbound::LinkLossWindow { continue_seconds, hold_left_seconds } => {
                let now = std::time::Instant::now();
                window = Some((now + seconds(continue_seconds), now + seconds(hold_left_seconds)));
            }
            Inbound::Paused(paused) => {
                let was = shared.paused.swap(paused, Ordering::AcqRel);
                if was && !paused {
                    shared.to_all_workers(|| WorkerCmd::Flush);
                }
            }
            Inbound::JoinAnswer { correlation, answer } => {
                if let Some(worker) = shared.worker((correlation & 0xFF) as u16) {
                    worker.send(WorkerCmd::JoinAnswer { correlation, answer });
                }
            }
            Inbound::Disconnect(client) => {
                let command = match client.block_ms {
                    Some(ms) => WorkerCmd::Boot { client_id: client.client_id, session: client.session, block: Duration::from_millis(ms) },
                    None => WorkerCmd::Disconnect { client_id: client.client_id, session: client.session, reason: client.reason.unwrap_or_default() },
                };
                route(&shared, client.client_id, command);
            }
            Inbound::ForceReconnect(client) => {
                let reason = client.reason.unwrap_or_default();
                route(&shared, client.client_id, WorkerCmd::ForceReconnect { client_id: client.client_id, session: client.session, reason });
            }
            Inbound::SessionUpdate { correlation, update } => {
                let (client_id, session) = (update.client_id, update.session);
                let command = WorkerCmd::Update { client_id, session, correlation, update: convert(&shared, &update) };
                if !route(&shared, client_id, command) && correlation != 0 {
                    shared.ipc.send_json(types::SESSION_UPDATE, correlation, &json!({ "ok": false }));
                }
            }
            Inbound::ReplayConnect { client, .. } => {
                route(&shared, client.client_id, WorkerCmd::ReplayConnect { client_id: client.client_id, session: client.session });
            }
            Inbound::ClientSend { client_id, session, channel, delivery, payload } => {
                route(&shared, client_id, WorkerCmd::ClientSend { client_id, session, channel, delivery, payload });
            }
            Inbound::EnsureLink(endpoint) => shared.to_node(NodeCmd::Ensure(endpoint)),
            Inbound::DropLink(endpoint) => shared.to_node(NodeCmd::Drop(endpoint)),
            Inbound::NodeFrame(frame) => {
                let body = match frame.body_bytes() {
                    Ok(body) => body,
                    Err(error) => {
                        eprintln!("WARNING: NodeFrame for client {} has a bad body: {error}", frame.client_id);
                        continue;
                    }
                };
                let command = match frame.kind.as_str() {
                    "attach" => NodeCmd::Attach { endpoint: frame.endpoint, client_id: frame.client_id, body },
                    "detach" => NodeCmd::Detach { endpoint: frame.endpoint, client_id: frame.client_id },
                    "credit" => match (shared.links.id(&frame.endpoint), frame.credit) {
                        (Some(link), Some(credit)) if credit > 0 => NodeCmd::Credit { link, client_id: frame.client_id, credit },
                        _ => continue,
                    },
                    other => {
                        eprintln!("WARNING: unknown NodeFrame kind {other}");
                        continue;
                    }
                };
                shared.to_node(command);
            }
            Inbound::Tunnel { plugin, delivery, endpoint, payload } => {
                shared.to_node(NodeCmd::Tunnel { endpoint, plugin, delivery, payload });
            }
            Inbound::SteamAuth(auth) => match shared.steam.get() {
                Some(steam) => steam.send(WorkerCmd::SteamAuth(auth)),
                None => eprintln!("WARNING: SteamAuth for {} without a Steam frontend", auth.client_id),
            },
            Inbound::SteamSkins { correlation, request } => match shared.steam.get() {
                Some(steam) => steam.send(WorkerCmd::SteamSkins { correlation, request }),
                None => { shared.ipc.send_json(types::STEAM_SKINS, correlation, &json!({ "skins": null })); },
            },
            Inbound::SteamPublish(publish) => {
                if let Some(steam) = shared.steam.get() {
                    if unlisted {
                        steam.send(WorkerCmd::SteamAdvertise(true));
                        unlisted = false;
                    }
                    steam.send(WorkerCmd::SteamPublish(publish));
                }
            }
            Inbound::Status { correlation } => {
                let status = status(&shared);
                shared.ipc.send_json(types::STATUS, correlation, &status);
            }
        }
    }
}

/// Sends a per-client command to the owning worker; false when no worker owns the client.
fn route(shared: &Shared, client_id: u64, command: WorkerCmd) -> bool {
    match shared.route_owner(client_id).and_then(|owner| shared.worker(owner.worker)) {
        Some(worker) => {
            worker.send(command);
            true
        }
        None => false,
    }
}

fn convert(shared: &Shared, update: &SessionUpdate) -> relay::SessionUpdate {
    let link = |value: &Option<Option<String>>| value.as_ref().map(|inner| inner.as_deref().and_then(|e| shared.links.id(e)));
    relay::SessionUpdate {
        link: link(&update.link),
        attached: update.attached,
        routable: update.routable,
        switching: update.switching,
        attach_pending: update.attach_pending,
        buffer_server: update.buffer_server,
        suppress_join: update.suppress_join,
        validation_link: link(&update.validation_link),
        flush_client: update.flush_client,
        flush_server: update.flush_server,
        discard_server: update.discard_server,
        reset_type_table: update.reset_type_table,
    }
}

fn status(shared: &Shared) -> serde_json::Value {
    let timeout = Duration::from_secs(2);
    let mut sessions = Vec::new();
    for worker in shared.workers.get().into_iter().flatten() {
        let (tx, rx) = crossbeam_channel::bounded(1);
        worker.send(WorkerCmd::Status(tx));
        if let Ok(mut part) = rx.recv_timeout(timeout) {
            sessions.append(&mut part);
        }
    }
    let mut nodes = json!({});
    if let Some(node) = shared.node.get() {
        let (tx, rx) = crossbeam_channel::bounded(1);
        node.send(NodeCmd::Status(tx));
        nodes = rx.recv_timeout(timeout).unwrap_or_default();
    }
    let steam = shared.steam.get().and_then(|steam| {
        let (tx, rx) = crossbeam_channel::bounded(1);
        steam.send(WorkerCmd::SteamStatus(tx));
        rx.recv_timeout(timeout).ok()
    });
    json!({
        "sessions": sessions,
        "nodes": nodes,
        "steam": steam,
        "paused": shared.paused(),
        "workers": shared.workers.get().map_or(0, |w| w.len()),
        "ipcSent": shared.ipc.sent.load(Ordering::Relaxed),
        "ipcDropped": shared.ipc.dropped.load(Ordering::Relaxed),
    })
}

fn front_config(config: &Config) -> lnl::Config {
    lnl::Config {
        send_limits: Some(lnl::SendLimits {
            packets: relay::backlog::TRANSPORT_PACKETS,
            unreliable_age: relay::backlog::STATE_AGE,
            reliable_age: relay::backlog::RELIABLE_AGE,
            reliable_age_from_transmit: false,
            disconnect_on_overflow: true,
        }),
        channels_count: config.node_link_channels.max(1),
        disconnect_timeout_ms: if config.timeouts.client_disconnect_ms > 0 { config.timeouts.client_disconnect_ms as u32 } else { 120_000 },
        reconnect_delay_ms: 500,
        max_connect_attempts: 20,
        ..lnl::Config::default()
    }
}

fn node_config(config: &Config) -> lnl::Config {
    let front = front_config(config);
    lnl::Config {
        // A long queue on a far node's link is a slow load, not a stalled peer (SE-3103).
        send_limits: front.send_limits.map(|limits| lnl::SendLimits {
            packets: relay::backlog::NODE_LINK_PACKETS,
            reliable_age_from_transmit: true,
            ..limits
        }),
        disconnect_timeout_ms: if config.timeouts.node_disconnect_ms > 0 { config.timeouts.node_disconnect_ms as u32 } else { 30_000 },
        mtu_override: config.node_link_mtu,
        pack_waiting: Some(crate::nodelink::PACKED),
        ..front
    }
}

fn start(shared: &Arc<Shared>, config: &Config, options: &Options) -> std::io::Result<()> {
    let (node, node_mailbox) = NodeThread::new(shared.clone(), node_config(config), config.join_token.clone(), config.node_link_channels)?;
    let _ = shared.node.set(node_mailbox);
    std::thread::Builder::new().name("node-links".into()).spawn(move || node.run())?;

    let mut mailboxes = Vec::new();
    let mut workers = Vec::new();
    let join_hold = Duration::from_secs_f64(config.join_hold_seconds.max(0.0));
    let mut v4_listen = None;
    if config.direct.enabled {
        let address: IpAddr = config.direct.bind.parse().unwrap_or(IpAddr::V4(Ipv4Addr::UNSPECIFIED));
        let v4 = SocketAddr::new(address, config.direct.port);
        // As DirectGateway.Run: the v6 socket follows the v4 bind, so a loopback --listen never opens
        // the accept-all frontend on every v6 interface (Security.md §3.6).
        let v6 = config.direct.dual_stack.then(|| {
            let v6 = if address.is_loopback() { Ipv6Addr::LOCALHOST } else { Ipv6Addr::UNSPECIFIED };
            SocketAddr::new(IpAddr::V6(v6), config.direct.port)
        });
        for index in 0..options.workers.max(1) {
            let worker_config = WorkerConfig {
                index,
                v4: Some(v4),
                v6,
                lnl: front_config(config),
                limits: config.limits(),
                join_hold,
                accept_all: config.accept_all,
            };
            let (worker, mailbox) = Worker::new(worker_config, shared.clone())?;
            mailboxes.push(mailbox);
            workers.push(worker);
        }
        v4_listen = Some((v4, v6));
    }
    // The Steam frontend is one more worker: its clients' commands route by the owner map as usual.
    let mut steam = None;
    if config.steam.enabled {
        let index = mailboxes.len() as u16;
        let bind: Ipv4Addr = config.steam.bind.as_deref().and_then(|b| b.parse().ok()).unwrap_or(Ipv4Addr::UNSPECIFIED);
        let endpoint = SocketAddrV4::new(bind, config.steam.port);
        let (api, query_server) = RealSteam::start(&config.steam).map_err(std::io::Error::other)?;
        let (worker, mailbox) = SteamWorker::new(index, api, shared.clone(), config.limits(), join_hold, endpoint.to_string())?;
        start_query_thread(query_server, endpoint, worker.queries.clone())?;
        let _ = shared.steam.set(mailbox.clone());
        mailboxes.push(mailbox);
        steam = Some(worker);
    }
    let _ = shared.workers.set(mailboxes);
    for (index, worker) in workers.into_iter().enumerate() {
        std::thread::Builder::new().name(format!("front-{index}")).spawn(move || worker.run())?;
    }
    if let Some(worker) = steam {
        std::thread::Builder::new().name("steam".into()).spawn(move || worker.run())?;
        eprintln!("gateway-rs: Steam frontend on {}:{}", config.steam.bind.as_deref().unwrap_or("0.0.0.0"), config.steam.port);
    }
    match v4_listen {
        Some((v4, v6)) => eprintln!(
            "gateway-rs: Direct frontend on {v4}{} with {} workers",
            v6.map(|v| format!(" and {v}")).unwrap_or_default(),
            options.workers.max(1)
        ),
        None => eprintln!("gateway-rs: Direct frontend disabled"),
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    /// SE-3103: a node link outlives a queue that takes longer than a client's; the clients keep their limits.
    #[test]
    fn node_links_have_their_own_send_limits() {
        let config = Config::default();
        let (node, front) = (node_config(&config).send_limits.unwrap(), front_config(&config).send_limits.unwrap());
        assert!(node.reliable_age_from_transmit && !front.reliable_age_from_transmit);
        assert_eq!((node.packets, front.packets), (relay::backlog::NODE_LINK_PACKETS, relay::backlog::TRANSPORT_PACKETS));
    }

    /// SE-2220: the Registry's `nodeLinkMtu` caps the node links' MTU; absent, the links keep LiteNetLib's default.
    #[test]
    fn node_link_mtu_reaches_the_node_links() {
        let capped: Config = serde_json::from_str(r#"{"nodeLinkMtu": 528, "nodeLinkChannels": 16}"#).unwrap();
        assert_eq!(node_config(&capped).mtu_override, 528);
        assert!(node_config(&capped).send_limits.unwrap().disconnect_on_overflow);
        assert_eq!(front_config(&capped).mtu_override, 0, "clients do not cross the region link");
        let plain: Config = serde_json::from_str(r#"{"nodeLinkChannels": 16}"#).unwrap();
        assert_eq!(node_config(&plain).mtu_override, 0);
    }

    /// SE-2364: a loss within the quiet after a return continues the earlier hold; later, a fresh hold starts.
    #[test]
    fn a_flapping_link_continues_the_hold() {
        let first = std::time::Instant::now();
        let back = first + Duration::from_secs(170);
        assert_eq!(hold_start(back + Duration::from_secs(15), Some((first, back))), first);
        let late = back + LINK_LOSS_QUIET + Duration::from_secs(1);
        assert_eq!(hold_start(late, Some((first, back))), late);
        assert_eq!(hold_start(back, None), back);
    }

    /// SE-2417: a loss inside the quiet of the Registry's window ends the hold by that window's end, even when
    /// the relay's own hold is fresh; after the quiet, or when the own hold ends first, the own hold counts.
    #[test]
    fn a_continued_window_ends_the_hold() {
        let now = std::time::Instant::now();
        let hold = Duration::from_secs(180);
        let window = Some((now + Duration::from_secs(20), now + Duration::from_secs(3)));
        assert_eq!(hold_end(now, now, hold, window), (now + Duration::from_secs(3), true));
        let ended = Some((now + Duration::from_secs(20), now));
        assert_eq!(hold_end(now, now, hold, ended), (now, true), "a window that already ran out ends the hold at once");
        let past_quiet = Some((now, now + Duration::from_secs(3)));
        assert_eq!(hold_end(now, now, hold, past_quiet), (now + hold, false));
        let earlier = now - Duration::from_secs(179);
        assert_eq!(hold_end(now, earlier, hold, window), (earlier + hold, false), "the own hold ends first");
        assert_eq!(hold_end(now, now, hold, None), (now + hold, false));
        assert_eq!(seconds(-4.0), Duration::ZERO);
        assert_eq!(seconds(f64::NAN), Duration::ZERO);
    }
}
