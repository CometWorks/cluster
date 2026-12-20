//! gateway-rs: the Rust data plane of the cluster gateway (T-0229, Docs/Gateway/RelayIpc.md).
//! ClusterRegistry (`--relay external`) listens on the relay socket; this process connects to it,
//! receives `Config`, and serves Direct and Steam clients and node links from then on.

use std::path::PathBuf;
use std::sync::Arc;
use std::time::Duration;

use gateway_rs::control::{self, Options};
use gateway_rs::ipc;
use gateway_rs::shared::Shared;

fn usage() -> ! {
    eprintln!("usage: gateway-rs [--socket PATH | --ipc tcp://HOST:PORT] [--gateway-id ID] [--region R] [--ipc-dead-seconds S] [--workers N]");
    eprintln!("  --socket      the relay socket ClusterGateway listens on (CLUSTER_RELAY_SOCKET)");
    eprintln!("  --ipc         a socket path or tcp://host:port; a region relay away from the Registry (CLUSTER_RELAY_IPC)");
    eprintln!("  --gateway-id  this relay's hosts-file host; empty for the main relay (CLUSTER_RELAY_ID)");
    eprintln!("  --region      this relay's region (CLUSTER_RELAY_REGION)");
    eprintln!("  --ipc-dead-seconds  silence after which a TCP IPC counts as lost (default 10)");
    eprintln!("  --workers     front worker threads (default: cores - 2, 1..8)");
    eprintln!("  The join token for a TCP IPC comes from CLUSTER_RELAY_TOKEN or CLUSTER_JOIN_TOKEN_CURRENT.");
    std::process::exit(64);
}

fn main() {
    // The Steam SDK reads the app id from the process environment at GameServer.Init. Set here,
    // before any thread exists (set_var is only sound single-threaded).
    let app_id = gateway_rs::steam::APP_ID.to_string();
    // SAFETY: no other thread has been started yet.
    let login_token = unsafe {
        std::env::set_var("SteamAppId", &app_id);
        std::env::set_var("SteamGameId", &app_id);
        // SE-2104: out of the environment before anything could copy or print it.
        gateway_rs::steam::take_login_token()
    };
    let env = |name: &str| std::env::var(name).ok().filter(|value| !value.is_empty());
    let mut endpoint = env("CLUSTER_RELAY_IPC").map(|text| ipc::IpcEndpoint::parse(&text)).or_else(|| env("CLUSTER_RELAY_SOCKET").map(|path| ipc::IpcEndpoint::Unix(PathBuf::from(path))));
    let mut identity = ipc::Identity {
        gateway_id: env("CLUSTER_RELAY_ID").unwrap_or_default(),
        region: env("CLUSTER_RELAY_REGION").unwrap_or_default(),
        token: env("CLUSTER_RELAY_TOKEN").or_else(|| env("CLUSTER_JOIN_TOKEN_CURRENT")).unwrap_or_default(),
    };
    let mut dead_seconds = 10.0f64;
    let mut workers = control::default_workers();
    let mut args = std::env::args().skip(1);
    while let Some(arg) = args.next() {
        let mut value = || args.next().unwrap_or_else(|| usage());
        match arg.as_str() {
            "--socket" => endpoint = Some(ipc::IpcEndpoint::Unix(value().into())),
            "--ipc" => endpoint = Some(ipc::IpcEndpoint::parse(&value())),
            "--gateway-id" => identity.gateway_id = value(),
            "--region" => identity.region = value(),
            "--ipc-dead-seconds" => dead_seconds = value().parse().ok().filter(|&s: &f64| s >= 1.0).unwrap_or_else(|| usage()),
            "--workers" => workers = value().parse().ok().filter(|&n| n > 0 && n < 256).unwrap_or_else(|| usage()),
            "--version" => {
                println!("gateway-rs {}", env!("CARGO_PKG_VERSION"));
                return;
            }
            _ => usage(),
        }
    }
    let Some(endpoint) = endpoint else { usage() };
    if endpoint.is_tcp() && identity.gateway_id.is_empty() {
        eprintln!("ERROR: a relay on a TCP IPC is a region relay and needs --gateway-id");
        std::process::exit(64);
    }
    // SE-2104: a login token allows one logon at a time, and the main relay holds it. A region relay
    // logging on with the same token would log the main GameServer off Steam, so it logs on anonymously.
    let region_relay = endpoint.is_tcp() || !identity.gateway_id.is_empty();
    if region_relay && login_token.is_some() {
        eprintln!("WARNING: {} is ignored on a region relay, which logs on to Steam anonymously", gateway_rs::steam::LOGIN_TOKEN_VARIABLE);
    }
    gateway_rs::steam::set_login_token(login_token.filter(|_| !region_relay));
    let build = format!("gateway-rs {}", env!("CARGO_PKG_VERSION"));
    eprintln!("{build}: connecting to ClusterGateway at {endpoint}");
    gateway_rs::trim::start();
    let (tx, rx) = crossbeam_channel::unbounded();
    let dead_after = if endpoint.is_tcp() { Duration::from_secs_f64(dead_seconds) } else { ipc::LinkOptions::local(PathBuf::new()).dead_after };
    let relay_id = identity.gateway_id.clone();
    let sender = ipc::start(ipc::LinkOptions { endpoint, identity, dead_after }, build, tx);
    let shared = Arc::new(Shared::new(sender).named(relay_id));
    control::run(shared, rx, Options { workers });
}
