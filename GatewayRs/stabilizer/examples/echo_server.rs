//! The Rust server side for the interop check against the plugin's C# client (`interop/run.sh`):
//! a UDP "transport" whose datagrams are `[reliable][channel][payload]`, a server engine, and every
//! game packet the client sends echoed back the way it came (wrapped when the link is stabilized).
//!
//!   echo_server <bind addr> <seconds> [off]
//!
//! `off`: the stabilizer is switched off, as on a gateway without it. Prints the link's summary.

use std::net::{SocketAddr, UdpSocket};
use std::time::{Duration, Instant};

use stabilizer::{Engine, Transport};

const CLIENT: u64 = 1;

struct Udp<'a> {
    socket: &'a UdpSocket,
    client: Option<SocketAddr>,
    echo: &'a mut Vec<(Vec<u8>, bool, u8)>,
}

impl Transport for Udp<'_> {
    fn send(&mut self, _peer: u64, data: &[u8], reliable: bool, channel: u8) {
        if let Some(client) = self.client {
            let _ = self.socket.send_to(&[&[reliable as u8, channel][..], data].concat(), client);
        }
    }

    fn deliver(&mut self, _peer: u64, data: &[u8], channel: u8, reliable: bool) {
        self.echo.push((data.to_vec(), reliable, channel));
    }
}

fn main() {
    let args: Vec<String> = std::env::args().collect();
    let socket = UdpSocket::bind(&args[1]).unwrap();
    socket.set_read_timeout(Some(Duration::from_millis(1))).unwrap();
    let seconds: f64 = args[2].parse().unwrap();
    let mut engine = Engine::new(true);
    engine.enabled = args.get(3).map(String::as_str) != Some("off");
    let epoch = Instant::now();
    let mut client = None;
    let mut echo = Vec::new();
    let mut buffer = vec![0u8; 65536];
    let mut summary = String::from("no link");
    while epoch.elapsed().as_secs_f64() < seconds {
        let now = epoch.elapsed().as_secs_f64() * 1000.0;
        if let Ok((length, from)) = socket.recv_from(&mut buffer) {
            client = Some(from);
            let (reliable, channel, payload) = (buffer[0] != 0, buffer[1], &buffer[2..length]);
            let mut tx = Udp { socket: &socket, client, echo: &mut echo };
            if engine.claims(CLIENT, payload) {
                engine.on_packet(CLIENT, payload, channel, now, &mut tx);
            } else {
                engine.on_game_packet(CLIENT, now);
                tx.deliver(CLIENT, payload, channel, reliable);
            }
        }
        let mut tx = Udp { socket: &socket, client, echo: &mut echo };
        engine.tick(now, &mut tx);
        for (data, reliable, channel) in std::mem::take(&mut echo) {
            let mut tx = Udp { socket: &socket, client, echo: &mut Vec::new() };
            if !engine.try_send(CLIENT, &data, !reliable, channel, now, &mut tx) {
                tx.send(CLIENT, &data, reliable, channel);
            }
        }
        if let Some(session) = engine.session(CLIENT) {
            summary = stabilizer::summary(session);
        }
    }
    println!("server: {summary}");
}
