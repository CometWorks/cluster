//! cluster-storage: `serve` runs the storage service on the main host; the other verbs are a
//! client for operators and test rigs.

use std::io::{Read, Write};
use std::net::{SocketAddr, TcpListener};
use std::path::PathBuf;
use std::sync::Arc;
use std::time::{Duration, Instant};

use cluster_storage::client::Client;
use cluster_storage::registry::Registry;
use cluster_storage::server::{Network, Server};
use cluster_storage::store::{Limits, Op, Store};
use cluster_storage::wire::Condition;

fn usage() -> ! {
    eprintln!("usage: cluster-storage serve --root DIR --listen HOST:PORT [--listen HOST:PORT]... [--allow NETWORK]...");
    eprintln!("           [--registry URL] [--trash-hours H] [--rescan-seconds S] [--min-free-gib G] [--max-blob-mib M] [--quota-gib G]");
    eprintln!("       cluster-storage stats|ls PREFIX|get KEY|put KEY|rm KEY|upload KEY|download KEY|bench PREFIX  --endpoint HOST:PORT [--as NODE:EPOCH]");
    eprintln!("  --root     the shared directory (the cluster's plugin-shared folder)");
    eprintln!("  --listen   loopback and the cluster address of the main host; never a public interface");
    eprintln!("  --allow    networks whose peers may connect (the cluster's internalNetworks); loopback always may");
    eprintln!("  --registry the Registry's control address (http://HOST:PORT); a node it no longer has as a member cannot write");
    eprintln!("  The token comes from CLUSTER_STORAGE_TOKEN, CLUSTER_JOIN_TOKEN_CURRENT or CLUSTER_JOIN_TOKEN.");
    eprintln!("       cluster-storage compare PREFIX --as NODE:EPOCH --endpoint HOST:PORT   record writes with and without the Registry check, in turn");
    eprintln!("  --as       call as that node epoch: the service checks its writes against the Registry (for tests)");
    eprintln!("  put and upload read standard input; get and download write standard output.");
    std::process::exit(64);
}

fn fail(message: impl std::fmt::Display) -> ! {
    eprintln!("ERROR: {message}");
    std::process::exit(1);
}

fn token() -> String {
    ["CLUSTER_STORAGE_TOKEN", "CLUSTER_JOIN_TOKEN_CURRENT", "CLUSTER_JOIN_TOKEN"].iter().find_map(|name| std::env::var(name).ok().filter(|value| !value.is_empty())).unwrap_or_default()
}

fn serve(mut args: impl Iterator<Item = String>) {
    let mut root: Option<PathBuf> = None;
    let mut listen: Vec<SocketAddr> = Vec::new();
    let mut allow = Vec::new();
    let mut limits = Limits::default();
    let mut rescan = 600u64;
    let mut registry: Option<String> = None;
    while let Some(arg) = args.next() {
        let value = args.next().unwrap_or_else(|| usage());
        let number = || value.parse::<u64>().unwrap_or_else(|_| usage());
        match arg.as_str() {
            "--root" => root = Some(value.into()),
            "--listen" => listen.push(value.parse().unwrap_or_else(|_| usage())),
            "--allow" => allow.push(Network::parse(&value).unwrap_or_else(|| usage())),
            "--registry" => registry = Some(value),
            "--trash-hours" => limits.trash_seconds = number() * 3600,
            "--rescan-seconds" => rescan = number(),
            "--min-free-gib" => limits.min_free = number() << 30,
            "--max-blob-mib" => limits.max_blob = number() << 20,
            "--quota-gib" => limits.quota = number() << 30,
            _ => usage(),
        }
    }
    let (Some(root), false) = (root, listen.is_empty()) else { usage() };
    let token = token();
    if token.is_empty() && listen.iter().any(|address| !address.ip().is_loopback()) {
        fail("a server that listens beyond loopback needs a token (CLUSTER_STORAGE_TOKEN)");
    }
    let started = Instant::now();
    let store = Store::open(&root, limits).unwrap_or_else(|error| fail(format!("{}: {error}", root.display())));
    eprintln!("cluster-storage {}: {} entries under {} indexed in {} ms", env!("CARGO_PKG_VERSION"), store.entries(), root.display(), started.elapsed().as_millis());
    let mut server = Server::new(store, token.clone(), allow);
    if let Some(url) = registry {
        server.registry = Some(Registry::parse(&url, token).unwrap_or_else(|| fail(format!("--registry {url}: not http://HOST:PORT"))));
        eprintln!("node writes are checked against the Registry at {url}");
    }
    let server = Arc::new(server);
    let mut accepting = Vec::new();
    for address in listen {
        let listener = TcpListener::bind(address).unwrap_or_else(|error| fail(format!("{address}: {error}")));
        eprintln!("listening on {address}");
        let server = server.clone();
        accepting.push(std::thread::spawn(move || server.serve(listener)));
    }
    // Housekeeping: a rescan finds files written past the server, a purge empties old trash and uploads.
    let keeper = server.clone();
    std::thread::spawn(move || {
        loop {
            std::thread::sleep(Duration::from_secs(if rescan == 0 { 600 } else { rescan }));
            if rescan > 0
                && let Err(error) = keeper.store.rescan()
            {
                eprintln!("ERROR: rescan: {error}");
            }
            if let Err(error) = keeper.store.purge() {
                eprintln!("ERROR: purge: {error}");
            }
        }
    });
    for thread in accepting {
        let _ = thread.join();
    }
}

fn median(mut samples: Vec<f64>) -> f64 {
    samples.sort_by(f64::total_cmp);
    samples[samples.len() / 2]
}

/// Times each call against the server, as a node at the far end of this connection would see it.
fn bench(client: &mut Client, prefix: &str) -> std::io::Result<()> {
    let refused = |refused| std::io::Error::other(format!("refused: {refused:?}"));
    let mut time = |name: &str, rounds: usize, call: &mut dyn FnMut(&mut Client, usize) -> std::io::Result<()>| -> std::io::Result<()> {
        let mut samples = Vec::new();
        for round in 0..rounds {
            let started = Instant::now();
            call(client, round)?;
            samples.push(started.elapsed().as_secs_f64() * 1000.0);
        }
        let worst = samples.iter().copied().fold(0.0, f64::max);
        let per_second = rounds as f64 * 1000.0 / samples.iter().sum::<f64>();
        samples.sort_by(f64::total_cmp);
        let p99 = samples[(samples.len() * 99 / 100).min(samples.len() - 1)];
        println!("{name:<28} median {:>8.2} ms   p99 {p99:>8.2} ms   worst {worst:>8.2} ms   {per_second:>7.0}/s   ({rounds} rounds)", median(samples));
        Ok(())
    };
    // CLUSTER_STORAGE_BENCH_ROUNDS: more rounds of the record calls, for a p99 worth the name.
    let many: usize = std::env::var("CLUSTER_STORAGE_BENCH_ROUNDS").ok().and_then(|rounds| rounds.parse().ok()).unwrap_or(9);
    let record = format!("{prefix}/bench/record.xml");
    let small = vec![b'x'; 1400];
    let mut version = [0u8; 16];
    time("ping", 9, &mut |client, _| client.ping()?.map_err(refused))?;
    time("put record 1.4 KB", many, &mut |client, round| {
        let mut data = small.clone();
        data[..8].copy_from_slice(&(round as u64).to_le_bytes());
        version = client.put(&record, Condition::Any, &data)?.map_err(refused)?;
        Ok(())
    })?;
    time("get record", 9, &mut |client, _| client.get(&record, None)?.map(|_| ()).map_err(refused))?;
    time("get record, not modified", 9, &mut |client, _| match client.get(&record, Some(version))? {
        Err(answer) if answer.0 == cluster_storage::wire::Status::NotModified => Ok(()),
        other => Err(std::io::Error::other(format!("expected not modified: {other:?}"))),
    })?;
    time("compare-and-set record", many, &mut |client, round| {
        let mut data = small.clone();
        data[8..16].copy_from_slice(&(round as u64 + 1).to_le_bytes());
        version = client.put(&record, Condition::Version(version), &data)?.map_err(refused)?;
        Ok(())
    })?;
    time("list 1 page", 5, &mut |client, _| client.list(&format!("{prefix}/"), "", 10_000, false)?.map(|_| ()).map_err(refused))?;
    for (label, size) in [("0.5 MB", 512usize << 10), ("4 MB", 4 << 20), ("34 MB", 34 << 20)] {
        let data: Vec<u8> = (0..size).map(|i| (i * 31 % 251) as u8).collect();
        let key = |round: usize| format!("{prefix}/bench/blob-{size}-{round}");
        let id = |round: usize| {
            let mut id = [0u8; 16];
            id[..8].copy_from_slice(&(std::process::id() as u64 * 1000 + round as u64).to_le_bytes());
            id[8..].copy_from_slice(&(size as u64).to_le_bytes());
            id
        };
        let rounds = if size > 8 << 20 { 3 } else { 5 };
        time(&format!("upload blob {label}"), rounds, &mut |client, round| client.upload(id(round), &key(round), Condition::Any, &data, false)?.map(|_| ()).map_err(refused))?;
        time(&format!("download blob {label}"), rounds, &mut |client, round| {
            let mut sink = Vec::with_capacity(size);
            client.read(&key(round), 0, 0, &mut sink)?.map_err(refused)?;
            if sink != data { Err(std::io::Error::other("download differs")) } else { Ok(()) }
        })?;
        let keys: Vec<String> = (0..rounds).map(key).collect();
        let ops: Vec<Op> = keys.iter().map(|key| Op::Delete { key, condition: Condition::Any }).collect();
        time(&format!("batch delete {rounds} blobs"), 1, &mut |client, _| client.batch(&ops)?.map(|_| ()).map_err(refused))?;
    }
    client.delete(&record, Condition::Any)?.map_err(refused)
}

/// The same record write from two connections in turn, one as a node epoch (the service asks the Registry
/// first) and one as no node, so both see the same disk and the same minute. Then where the time went.
fn compare(endpoint: &str, prefix: &str, identity: &str, rounds: usize) -> std::io::Result<()> {
    let refused = |refused| std::io::Error::other(format!("refused: {refused:?}"));
    let connect = || Client::connect(endpoint, &token(), Duration::from_secs(120));
    let (mut node, mut plain) = (connect()?, connect()?);
    let (name, epoch) = identity.rsplit_once(':').and_then(|(name, epoch)| Some((name, epoch.parse::<u64>().ok()?))).unwrap_or_else(|| usage());
    node.identify(name, epoch)?.map_err(refused)?;
    let field = |stats: &str, path: &[&str]| -> f64 {
        let mut rest = stats;
        for key in path {
            rest = rest.split_once(&format!("\"{key}\":")).map_or("", |(_, after)| after);
        }
        rest.split(|c: char| !c.is_ascii_digit()).next().and_then(|digits| digits.parse().ok()).unwrap_or(0.0)
    };
    let before = plain.stats()?.map_err(refused)?;
    let mut samples = [Vec::new(), Vec::new()];
    let mut data = vec![b'x'; 1400];
    for round in 0..rounds * 2 {
        // The order within a pair alternates too.
        let checked = (round + round / 2) % 2 == 0;
        data[..8].copy_from_slice(&(round as u64).to_le_bytes());
        let (client, key) = if checked { (&mut node, format!("{prefix}/compare/checked.xml")) } else { (&mut plain, format!("{prefix}/compare/plain.xml")) };
        let started = Instant::now();
        client.put(&key, Condition::Any, &data)?.map_err(refused)?;
        samples[checked as usize].push(started.elapsed().as_secs_f64() * 1000.0);
    }
    let after = plain.stats()?.map_err(refused)?;
    for (label, mut times) in [("as no node", std::mem::take(&mut samples[0])), ("as the node (Registry asked)", std::mem::take(&mut samples[1]))] {
        times.sort_by(f64::total_cmp);
        let mean = times.iter().sum::<f64>() / times.len() as f64;
        println!("put record 1.4 KB {label:<30} median {:>7.2} ms   mean {mean:>7.2} ms   p99 {:>7.2} ms   ({} rounds)", times[times.len() / 2], times[(times.len() * 99 / 100).min(times.len() - 1)], times.len());
    }
    let delta = |path: &[&str]| field(&after, path) - field(&before, path);
    let asks = delta(&["registryAsks", "count"]).max(1.0);
    println!("the Registry was asked {asks:.0} times, {:.3} ms each on average (worst {:.2} ms, {} unanswered)", delta(&["registryAsks", "micros"]) / asks / 1000.0, field(&after, &["registryAsks", "worstMicros"]) / 1000.0, delta(&["registryAsks", "unanswered"]));
    println!("the service spent {:.2} ms per put on average, the question included", delta(&["calls", "put", "micros"]) / delta(&["calls", "put", "count"]).max(1.0) / 1000.0);
    node.delete(&format!("{prefix}/compare/checked.xml"), Condition::Any)?.map_err(refused)?;
    plain.delete(&format!("{prefix}/compare/plain.xml"), Condition::Any)?.map_err(refused)
}

fn client_verb(verb: &str, mut args: impl Iterator<Item = String>) -> std::io::Result<()> {
    let mut endpoint = std::env::var("CLUSTER_STORAGE").ok();
    let mut subject = None;
    let mut identity: Option<String> = None;
    while let Some(arg) = args.next() {
        match arg.as_str() {
            "--endpoint" => endpoint = args.next(),
            "--as" => identity = args.next(),
            _ if subject.is_none() && !arg.starts_with("--") => subject = Some(arg),
            _ => usage(),
        }
    }
    let Some(endpoint) = endpoint else { usage() };
    if verb == "compare" {
        let rounds = std::env::var("CLUSTER_STORAGE_BENCH_ROUNDS").ok().and_then(|rounds| rounds.parse().ok()).unwrap_or(100);
        return compare(endpoint.trim_start_matches("tcp://"), &subject.unwrap_or_else(|| usage()), &identity.unwrap_or_else(|| usage()), rounds);
    }
    let mut client = Client::connect(endpoint.trim_start_matches("tcp://"), &token(), Duration::from_secs(120))?;
    let refused = |refused| std::io::Error::other(format!("refused: {refused:?}"));
    if let Some(identity) = identity {
        let (node, epoch) = identity.rsplit_once(':').and_then(|(node, epoch)| Some((node, epoch.parse::<u64>().ok()?))).unwrap_or_else(|| usage());
        client.identify(node, epoch)?.map_err(refused)?;
    }
    let need = || subject.clone().unwrap_or_else(|| usage());
    let mut input = Vec::new();
    match verb {
        "stats" => println!("{}", client.stats()?.map_err(refused)?),
        "ls" => {
            let prefix = subject.unwrap_or_default();
            for entry in client.list_all(&prefix, true)?.map_err(refused)? {
                println!("{:>12}  {}{}", entry.size, entry.key, if entry.is_dir { "/" } else { "" });
            }
        }
        "get" => std::io::stdout().write_all(&client.get(&need(), None)?.map_err(refused)?.1)?,
        "put" => {
            std::io::stdin().read_to_end(&mut input)?;
            client.put(&need(), Condition::Any, &input)?.map_err(refused)?;
        }
        "rm" => client.delete(&need(), Condition::Any)?.map_err(refused)?,
        "upload" => {
            std::io::stdin().read_to_end(&mut input)?;
            let mut id = [0u8; 16];
            std::fs::File::open("/dev/urandom")?.read_exact(&mut id)?;
            client.upload(id, &need(), Condition::Any, &input, false)?.map_err(refused)?;
        }
        "download" => {
            client.read(&need(), 0, 0, &mut std::io::stdout().lock())?.map_err(refused)?;
        }
        "bench" => bench(&mut client, &need())?,
        _ => usage(),
    }
    Ok(())
}

fn main() {
    let mut args = std::env::args().skip(1);
    match args.next().as_deref() {
        Some("serve") => serve(args),
        Some("--version") => println!("cluster-storage {}", env!("CARGO_PKG_VERSION")),
        Some(verb) => client_verb(verb, args).unwrap_or_else(|error| fail(error)),
        None => usage(),
    }
}
