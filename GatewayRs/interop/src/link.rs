//! `lnl-interop link`: the Gateway's end of a node link while a large grid loads on a far node (SE-3103).
//! The node's end is `link` in interop/dotnet/Program.cs. Every client gets one small reliable message per block and
//! then the grid; the Gateway credits what it relays, and the client confirms every block once the grid is there.

use std::collections::VecDeque;
use std::net::SocketAddr;
use std::time::{Duration, Instant};

use lnl::udp::UdpEndpoint;
use lnl::{Config, DeliveryMethod, Event, SendLimits};
use relay::backlog::{NODE_LINK_PACKETS, RELIABLE_AGE, STATE_AGE, TRANSPORT_PACKETS};

pub const CREATE: u8 = 1;
pub const GRID: u8 = 2;
pub const CREDIT: u8 = 10;
pub const READY: u8 = 11;
/// What a client's own, short link lets through.
const READY_PER_SECOND: f64 = 3000.0;

pub struct LinkOptions {
    pub endpoint: SocketAddr,
    /// The send limits: "client" (10 s, 8,192 packets, as before SE-3103) or "node".
    pub limits: SendLimits,
    pub deadline: Duration,
    pub expect_drop: bool,
}

pub fn limits(kind: &str) -> SendLimits {
    match kind {
        "client" => SendLimits { packets: TRANSPORT_PACKETS, unreliable_age: STATE_AGE, reliable_age: RELIABLE_AGE, reliable_age_from_transmit: false, disconnect_on_overflow: true },
        "node" => SendLimits { packets: NODE_LINK_PACKETS, unreliable_age: STATE_AGE, reliable_age: RELIABLE_AGE, reliable_age_from_transmit: true, disconnect_on_overflow: true },
        _ => panic!("limits: client or node"),
    }
}

#[derive(Default)]
struct Client {
    /// When each reliable message went into the channel, and whether it is a credit; the front is the oldest unacknowledged.
    sent: VecDeque<(Instant, bool)>,
    creates: u32,
    grid_at: Option<Duration>,
    ready_left: f64,
}

fn peak_rss_mb() -> u64 {
    let status = std::fs::read_to_string("/proc/self/status").unwrap_or_default();
    let line = status.lines().find(|l| l.starts_with("VmHWM:")).unwrap_or("0 0");
    line.split_whitespace().nth(1).and_then(|n| n.parse::<u64>().ok()).unwrap_or(0) / 1024
}

pub fn run(o: LinkOptions) -> i32 {
    let config = Config {
        channels_count: 16,
        disconnect_timeout_ms: 30_000,
        reconnect_delay_ms: 500,
        max_connect_attempts: 20,
        send_limits: Some(o.limits),
        ..Config::default()
    };
    let start = Instant::now();
    let mut udp = UdpEndpoint::bind(SocketAddr::new(o.endpoint.ip(), 0), config).expect("bind");
    let peer = udp.with(|ep, out| ep.connect(start, o.endpoint, b"link", out)).expect("connect");
    let mut clients: Vec<Client> = (0..16).map(|_| Client::default()).collect();
    let (mut worst_age, mut worst_queue, mut credits) = (Duration::ZERO, 0usize, 0u64);
    let (mut report, mut last_frame, mut last_pass) = (Duration::ZERO, start, start);
    let mut finished = None;
    let end = loop {
        let now = Instant::now();
        let at = now - start;
        if at >= o.deadline {
            break "deadline".to_owned();
        }
        udp.service(Duration::from_millis(1)).expect("service");
        let mut out: Vec<(u8, u8, i32)> = Vec::new();
        let mut ended = None;
        while let Some(event) = udp.next_event() {
            match event {
                Event::Disconnected { reason, .. } => ended = Some(format!("{reason:?}")),
                Event::Receive { channel, packet, method, .. } => {
                    last_frame = now;
                    let data = packet.data();
                    let id = data[1];
                    let client = &mut clients[id as usize];
                    debug_assert!(method == DeliveryMethod::Unreliable || channel == id);
                    match data[0] {
                        CREATE => client.creates += 1,
                        GRID => {
                            client.grid_at = Some(at);
                            client.ready_left = client.creates as f64;
                        }
                        0 => finished = Some(at),
                        _ => {}
                    }
                    let cost = data.len() as i32;
                    if data[0] != 0 {
                        out.push((CREDIT, id, cost));
                    }
                    udp.recycle(packet);
                }
                _ => {}
            }
        }
        if let Some(reason) = ended {
            break format!("DROPPED {reason}, {:.1} s after the last packet from the node", (now - last_frame).as_secs_f64());
        }
        let passed = (now - last_pass).as_secs_f64();
        last_pass = now;
        for (id, client) in clients.iter_mut().enumerate() {
            let before = client.ready_left.ceil();
            client.ready_left = (client.ready_left - passed * READY_PER_SECOND).max(0.0);
            out.extend((0..(before - client.ready_left.ceil()) as u32).map(|_| (READY, id as u8, 0)));
        }
        for (kind, id, value) in out {
            // The size of a real credit envelope; a confirmation is a little longer.
            let mut frame = vec![0u8; if kind == CREDIT { 13 } else { 30 }];
            frame[..2].copy_from_slice(&[kind, id]);
            frame[2..6].copy_from_slice(&value.to_le_bytes());
            credits += (kind == CREDIT) as u64;
            clients[id as usize].sent.push_back((now, kind == CREDIT));
            let _ = udp.with(|ep, _| ep.send(peer, &frame, id, DeliveryMethod::ReliableOrdered));
        }
        let (mut queue, mut of_credits, mut age) = (0, 0, Duration::ZERO);
        for (id, client) in clients.iter_mut().enumerate() {
            let waiting = udp.with(|ep, _| ep.channel_backlog(peer, id as u8, DeliveryMethod::ReliableOrdered));
            while client.sent.len() > waiting {
                client.sent.pop_front();
            }
            queue = queue.max(waiting);
            age = age.max(client.sent.front().map_or(Duration::ZERO, |(sent, _)| now - *sent));
            if at >= report {
                of_credits += client.sent.iter().filter(|(_, credit)| *credit).count();
            }
        }
        worst_queue = worst_queue.max(queue);
        worst_age = worst_age.max(age);
        if at >= report {
            report += Duration::from_secs(2);
            println!(
                "gateway {:5.1}s queue={queue} credits={of_credits} oldest={:.1}s creates={} grids={}",
                at.as_secs_f64(),
                age.as_secs_f64(),
                clients.iter().map(|c| c.creates).sum::<u32>(),
                clients.iter().filter(|c| c.grid_at.is_some()).count()
            );
        }
        if finished.is_some() {
            break "complete".to_owned();
        }
    };
    let grid = clients.iter().filter_map(|c| c.grid_at).max().map_or(-1.0, |at| at.as_secs_f64());
    println!(
        "RESULT gateway end='{end}' at={:.1}s lastGrid={grid:.1}s worstQueue={worst_queue} worstAge={:.1}s credits={credits} peakRssMb={}",
        start.elapsed().as_secs_f64(),
        worst_age.as_secs_f64(),
        peak_rss_mb()
    );
    let dropped = end.starts_with("DROPPED");
    let ok = if o.expect_drop { dropped } else { finished.is_some() };
    println!("{} rs link: {end}", if ok { "PASS" } else { "FAIL" });
    !ok as i32
}
