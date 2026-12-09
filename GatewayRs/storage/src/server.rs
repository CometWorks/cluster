//! The TCP server: one thread per connection, requests handled in order. A connection must say
//! `Hello` with the cluster's token before anything else.

use std::io::{self, BufReader, Read, Seek, SeekFrom};
use std::net::{IpAddr, Ipv4Addr, SocketAddr, TcpListener, TcpStream};
use std::sync::Arc;
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{Duration, Instant};

use crate::registry::{Link, Registry, Verdict};
use crate::store::{Fail, Got, Op, Store};
use crate::wire::{self, CHUNK, In, MAX_RECORD, Malformed, Out, PROTOCOL, Status, kind};

/// A client pings every 2 seconds; a connection silent for this long is gone.
const IDLE: Duration = Duration::from_secs(60);
const WRITE_TIMEOUT: Duration = Duration::from_secs(30);

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Network {
    base: u32,
    mask: u32,
}

impl Network {
    /// `10.8.0.0/24`, or a single address.
    pub fn parse(text: &str) -> Option<Network> {
        let (address, bits) = text.split_once('/').unwrap_or((text, "32"));
        let bits: u32 = bits.parse().ok().filter(|bits| *bits <= 32)?;
        let mask = if bits == 0 { 0 } else { u32::MAX << (32 - bits) };
        Some(Network { base: u32::from(address.parse::<Ipv4Addr>().ok()?) & mask, mask })
    }

    fn contains(&self, address: Ipv4Addr) -> bool {
        u32::from(address) & self.mask == self.base
    }
}

#[derive(Default)]
struct Call {
    count: AtomicU64,
    errors: AtomicU64,
    micros: AtomicU64,
    worst: AtomicU64,
}

pub struct Server {
    pub store: Store,
    /// Empty only on loopback-only servers (tests, a single host).
    pub token: String,
    /// Peers outside these networks are dropped; loopback always passes.
    pub allow: Vec<Network>,
    /// Where to ask whether a node that identified itself is still a member (SE-2446). Without it,
    /// and for callers that did not identify themselves (operator tools, older nodes), nothing is checked.
    pub registry: Option<Registry>,
    fenced: AtomicU64,
    graced: AtomicU64,
    /// The questions put to the Registry and what they took.
    asks: Call,
    calls: [Call; kind::COUNT],
    bytes_in: AtomicU64,
    bytes_out: AtomicU64,
    connections: AtomicU64,
    refused: AtomicU64,
    started: Instant,
}

/// What a connection said about its caller, and its line to the Registry.
#[derive(Default)]
struct Caller {
    /// Node id and registry epoch, from `Identify`.
    node: Option<(String, u64)>,
    /// The Registry called this epoch dead. An epoch never comes back, so it is not asked again.
    fenced: bool,
    /// When the Registry last called it a member: at a write, or at one of the client's pings.
    member_at: Option<Instant>,
    /// When the Registry last gave no verdict. It is not asked again within a second, so a ping and a
    /// write on one connection do not each wait out its timeout.
    unanswered: Option<Instant>,
    link: Link,
}

/// A client pings every 2 seconds, so a member's verdict is at most this old when the Registry goes away.
const PING: Duration = Duration::from_secs(2);
/// The Registry's lease time when it has not said it.
const LEASE: Duration = Duration::from_secs(10);

/// Compares without an early exit, so timing does not reveal how much of a guess matched.
fn same_token(given: &[u8], expected: &[u8]) -> bool {
    given.len() == expected.len() && given.iter().zip(expected).fold(0u8, |diff, (a, b)| diff | (a ^ b)) == 0
}

fn fail_reply(fail: Fail) -> (Status, Vec<u8>) {
    match fail {
        Fail::NotFound => (Status::NotFound, Vec::new()),
        Fail::Conflict(current) => (Status::Conflict, Out::default().u8(current.is_some() as u8).raw(&current.unwrap_or_default()).0),
        Fail::TooLarge(limit) => (Status::TooLarge, Out::default().u64(limit).0),
        Fail::NoSpace => (Status::NoSpace, Vec::new()),
        Fail::Unauthorized => (Status::Unauthorized, Vec::new()),
        Fail::Invalid(what) => (Status::Invalid, Out::default().str(what).0),
        Fail::Fenced => (Status::Fenced, Vec::new()),
        Fail::Unavailable => (Status::Unavailable, Vec::new()),
        Fail::Internal(error) => {
            eprintln!("ERROR: {error}");
            (Status::Internal, Out::default().str(&error.chars().take(200).collect::<String>()).0)
        }
    }
}

impl From<Malformed> for Fail {
    fn from(_: Malformed) -> Self {
        Fail::Invalid("malformed request")
    }
}

fn read_op<'a>(op: u8, input: &mut In<'a>) -> Result<Op<'a>, Fail> {
    Ok(match op {
        kind::PUT => Op::Put { key: input.str()?, condition: input.condition()?, data: input.bytes()? },
        kind::DELETE => Op::Delete { key: input.str()?, condition: input.condition()? },
        kind::UPLOAD_COMMIT => Op::Commit { id: input.array()?, key: input.str()?, condition: input.condition()?, total: input.u64()?, sha256: input.array()? },
        _ => return Err(Fail::Invalid("batch op")),
    })
}

impl Server {
    pub fn new(store: Store, token: String, allow: Vec<Network>) -> Server {
        Server {
            store,
            token,
            allow,
            registry: None,
            fenced: AtomicU64::new(0),
            graced: AtomicU64::new(0),
            asks: Call::default(),
            calls: Default::default(),
            bytes_in: AtomicU64::new(0),
            bytes_out: AtomicU64::new(0),
            connections: AtomicU64::new(0),
            refused: AtomicU64::new(0),
            started: Instant::now(),
        }
    }

    fn allowed(&self, peer: SocketAddr) -> bool {
        match peer.ip().to_canonical() {
            address if address.is_loopback() => true,
            IpAddr::V4(address) => self.allow.iter().any(|network| network.contains(address)),
            IpAddr::V6(_) => false,
        }
    }

    /// Accepts connections until the listener fails. One thread each.
    pub fn serve(self: &Arc<Self>, listener: TcpListener) {
        for stream in listener.incoming() {
            let Ok(stream) = stream else { continue };
            let Ok(peer) = stream.peer_addr() else { continue };
            if !self.allowed(peer) {
                self.refused.fetch_add(1, Ordering::Relaxed);
                eprintln!("refused {peer}: outside the allowed networks");
                continue;
            }
            let server = self.clone();
            let spawned = std::thread::Builder::new().name("connection".into()).stack_size(256 << 10).spawn(move || {
                server.connections.fetch_add(1, Ordering::Relaxed);
                if let Err(error) = server.connection(stream)
                    && !matches!(error.kind(), io::ErrorKind::UnexpectedEof | io::ErrorKind::ConnectionReset | io::ErrorKind::BrokenPipe)
                {
                    eprintln!("connection {peer}: {error}");
                }
                server.connections.fetch_sub(1, Ordering::Relaxed);
            });
            if let Err(error) = spawned {
                eprintln!("ERROR: no thread for {peer}: {error}");
            }
        }
    }

    fn connection(&self, stream: TcpStream) -> io::Result<()> {
        stream.set_nodelay(true)?;
        stream.set_read_timeout(Some(IDLE))?;
        stream.set_write_timeout(Some(WRITE_TIMEOUT))?;
        let mut output = stream.try_clone()?;
        let mut input = BufReader::with_capacity(64 << 10, stream);
        let mut body = Vec::new();
        let mut greeted = false;
        let mut caller = Caller::default();
        while let Some((kind, id)) = wire::read_frame(&mut input, &mut body)? {
            self.bytes_in.fetch_add(body.len() as u64 + 9, Ordering::Relaxed);
            let started = Instant::now();
            let result = if kind == kind::HELLO {
                self.hello(&body).map(Some)
            } else if !greeted {
                Err(Fail::Unauthorized)
            } else {
                self.request(kind, id, &body, &mut output, &mut caller)
            };
            greeted |= kind == kind::HELLO && result.is_ok();
            let internal = matches!(result, Err(Fail::Internal(_)));
            match result {
                Ok(Some(reply)) => self.reply(&mut output, id, Status::Ok, &reply)?,
                // The request wrote its own answer.
                Ok(None) => {}
                Err(fail) => {
                    let (status, reply) = fail_reply(fail);
                    self.reply(&mut output, id, status, &reply)?;
                }
            }
            if let Some(call) = self.calls.get(kind as usize) {
                let micros = started.elapsed().as_micros() as u64;
                call.count.fetch_add(1, Ordering::Relaxed);
                call.micros.fetch_add(micros, Ordering::Relaxed);
                call.worst.fetch_max(micros, Ordering::Relaxed);
                // Not found, conflict and not modified are expected answers, not errors.
                call.errors.fetch_add(internal as u64, Ordering::Relaxed);
            }
            if !greeted {
                return Ok(());
            }
        }
        Ok(())
    }

    fn reply(&self, output: &mut TcpStream, id: u32, status: Status, body: &[u8]) -> io::Result<()> {
        let mut whole = Vec::with_capacity(1 + body.len());
        whole.push(status as u8);
        whole.extend_from_slice(body);
        self.bytes_out.fetch_add(whole.len() as u64 + 9, Ordering::Relaxed);
        wire::write_frame(output, kind::REPLY, id, &whole)
    }

    fn hello(&self, body: &[u8]) -> Result<Vec<u8>, Fail> {
        let mut input = In(body);
        let (protocol, token, client) = (input.u16()?, input.str()?, input.str()?);
        if protocol != PROTOCOL {
            return Err(Fail::Invalid("protocol version"));
        }
        if !same_token(token.as_bytes(), self.token.as_bytes()) {
            eprintln!("refused {client:?}: wrong token");
            self.refused.fetch_add(1, Ordering::Relaxed);
            return Err(Fail::Unauthorized);
        }
        Ok(Out::default().str(concat!("cluster-storage ", env!("CARGO_PKG_VERSION"))).u32(MAX_RECORD as u32).u32(CHUNK as u32).0)
    }

    /// Asks the Registry about the caller and notes the answer. `None`: no verdict.
    fn ask(&self, caller: &mut Caller) -> Option<Verdict> {
        let (Some(registry), Some((node, epoch))) = (&self.registry, &caller.node) else { return Some(Verdict::NoAnswer) };
        if caller.unanswered.is_some_and(|at| at.elapsed() < Duration::from_secs(1)) {
            return None;
        }
        let started = Instant::now();
        let answer = registry.verdict(&mut caller.link, node, *epoch);
        let micros = started.elapsed().as_micros() as u64;
        self.asks.count.fetch_add(1, Ordering::Relaxed);
        self.asks.micros.fetch_add(micros, Ordering::Relaxed);
        self.asks.worst.fetch_max(micros, Ordering::Relaxed);
        self.asks.errors.fetch_add(answer.is_err() as u64, Ordering::Relaxed);
        match answer {
            Ok(verdict) => {
                caller.unanswered = None;
                match verdict {
                    Verdict::Member => caller.member_at = Some(Instant::now()),
                    Verdict::Dead if !caller.fenced => {
                        eprintln!("fenced {node} epoch {epoch}: the Registry no longer has it as a member; its writes are refused");
                        caller.fenced = true;
                    }
                    _ => {}
                }
                Some(verdict)
            }
            Err(error) => {
                if caller.unanswered.replace(Instant::now()).is_none() {
                    eprintln!("no verdict on {node} epoch {epoch} from the Registry ({error})");
                }
                None
            }
        }
    }

    /// A write of a node that said who it is goes through only while the Registry counts that epoch as a
    /// member. Without a verdict (the Gateway process is being replaced, or does not answer in time) the
    /// last one stands for a while: the lease time less one ping. The Registry declares no node dead
    /// sooner than a lease time after it last heard from it, and a node cut off from the main host gets
    /// no verdict either, so by the time such a node is dead and back its verdict is older than that.
    /// With no verdict that recent the write is refused as unavailable and the caller tries again.
    fn admit(&self, caller: &mut Caller) -> Result<(), Fail> {
        if self.registry.is_none() || caller.node.is_none() {
            return Ok(());
        }
        if !caller.fenced {
            match self.ask(caller) {
                Some(Verdict::Member | Verdict::NoAnswer) => return Ok(()),
                Some(Verdict::Dead) => {}
                None => {
                    let grace = caller.link.lease.unwrap_or(LEASE).saturating_sub(PING);
                    if caller.member_at.is_some_and(|at| at.elapsed() <= grace) {
                        self.graced.fetch_add(1, Ordering::Relaxed);
                        return Ok(());
                    }
                    return Err(Fail::Unavailable);
                }
            }
        }
        self.fenced.fetch_add(1, Ordering::Relaxed);
        Err(Fail::Fenced)
    }

    fn request(&self, kind: u8, id: u32, body: &[u8], output: &mut TcpStream, caller: &mut Caller) -> Result<Option<Vec<u8>>, Fail> {
        let mut input = In(body);
        let store = &self.store;
        let out = Out::default();
        let reply = match kind {
            kind::PING => {
                // Keeps the verdict of a node that writes seldom fresh, for the time the Registry is away.
                if !caller.fenced && caller.node.is_some() && self.registry.is_some() {
                    self.ask(caller);
                }
                out
            }
            kind::IDENTIFY => {
                *caller = Caller { node: Some((input.str()?.to_string(), input.u64()?)), ..Caller::default() };
                out
            }
            kind::GET => {
                let key = input.str()?;
                let unless = if input.u8()? != 0 { Some(input.array()?) } else { None };
                match store.get(key, unless)? {
                    Got::NotModified => {
                        self.reply(output, id, Status::NotModified, &[]).map_err(Fail::from)?;
                        return Ok(None);
                    }
                    Got::Value { version, modified_ms, data } => out.raw(&version).i64(modified_ms).bytes(&data),
                }
            }
            kind::STAT => {
                let (version, modified_ms, size) = store.stat(input.str()?)?;
                out.raw(&version).i64(modified_ms).u64(size)
            }
            kind::PUT | kind::DELETE | kind::UPLOAD_COMMIT => {
                self.admit(caller)?;
                let op = read_op(kind, &mut input)?;
                let versions = store.execute(&[op], false).map_err(|(_, fail)| fail)?;
                out.raw(&versions[0])
            }
            kind::BATCH => {
                self.admit(caller)?;
                let count = input.u16()? as usize;
                let mut ops = Vec::with_capacity(count.min(1024));
                for _ in 0..count {
                    let op = input.u8()?;
                    ops.push(read_op(op, &mut input)?);
                }
                match store.execute(&ops, true) {
                    Ok(versions) => versions.iter().fold(out, |out, version| out.raw(version)),
                    // The failing op's index goes in front of the usual failure body.
                    Err((at, fail)) => {
                        let (status, body) = fail_reply(fail);
                        self.reply(output, id, status, &Out::default().u16(at as u16).raw(&body).0).map_err(Fail::from)?;
                        return Ok(None);
                    }
                }
            }
            kind::LIST => {
                let (prefix, after, limit, shallow) = (input.str()?, input.str()?, input.u32()?, input.u8()? != 0);
                let (entries, more) = store.list(prefix, after, limit, shallow)?;
                entries.iter().fold(out.u8(more as u8).u32(entries.len() as u32), |out, entry| out.str(&entry.key).u8(entry.is_dir as u8).u64(entry.size).i64(entry.modified_ms))
            }
            kind::READ => {
                let (key, offset, length) = (input.str()?, input.u64()?, input.u64()?);
                let (mut file, size, modified_ms) = store.open_read(key)?;
                let mut left = if length == 0 { u64::MAX } else { length };
                file.seek(SeekFrom::Start(offset)).map_err(Fail::from)?;
                let mut buffer = vec![0u8; CHUNK];
                while left > 0 {
                    let n = file.read(&mut buffer[..(left.min(CHUNK as u64)) as usize]).map_err(Fail::from)?;
                    if n == 0 {
                        break;
                    }
                    left -= n as u64;
                    self.bytes_out.fetch_add(n as u64 + 9, Ordering::Relaxed);
                    wire::write_frame(output, kind::DATA, id, &buffer[..n]).map_err(Fail::from)?;
                }
                out.u64(size).i64(modified_ms)
            }
            kind::UPLOAD_BEGIN => out.u64(store.upload_begin(input.array()?, input.str()?, input.u64()?)?),
            // Every chunk is acknowledged: the sender does not wait for it, but counts the answers to
            // bound what it has in flight and to see that the link is alive.
            kind::UPLOAD_CHUNK => {
                store.upload_chunk(input.array()?, input.u64()?, input.rest())?;
                out
            }
            kind::STATS => out.raw(self.stats().as_bytes()),
            _ => return Err(Fail::Invalid("request kind")),
        };
        Ok(Some(reply.0))
    }

    /// Counters as JSON, for `cluster-storage stats`, `cluster status` and Quasar.
    pub fn stats(&self) -> String {
        let load = |value: &AtomicU64| value.load(Ordering::Relaxed);
        let calls: Vec<String> = (1..kind::COUNT)
            .filter(|kind| load(&self.calls[*kind].count) > 0)
            .map(|kind| {
                let call = &self.calls[kind];
                format!("\"{}\":{{\"count\":{},\"errors\":{},\"micros\":{},\"worstMicros\":{}}}", kind::NAMES[kind], load(&call.count), load(&call.errors), load(&call.micros), load(&call.worst))
            })
            .collect();
        format!(
            "{{\"build\":\"cluster-storage {}\",\"uptimeSeconds\":{},\"entries\":{},\"openUploads\":{},\"connections\":{},\"refused\":{},\"fencedWrites\":{},\"gracedWrites\":{},\"registryAsks\":{{\"count\":{},\"unanswered\":{},\"micros\":{},\"worstMicros\":{}}},\"bytesIn\":{},\"bytesOut\":{},\"residentBytes\":{},\"namespaces\":{{{}}},\"calls\":{{{}}}}}",
            env!("CARGO_PKG_VERSION"),
            self.started.elapsed().as_secs(),
            self.store.entries(),
            self.store.open_uploads(),
            load(&self.connections),
            load(&self.refused),
            load(&self.fenced),
            load(&self.graced),
            load(&self.asks.count),
            load(&self.asks.errors),
            load(&self.asks.micros),
            load(&self.asks.worst),
            load(&self.bytes_in),
            load(&self.bytes_out),
            resident_bytes(),
            self.store.usage_json(),
            calls.join(",")
        )
    }
}

/// Resident set size of this process, 0 where /proc is missing.
pub fn resident_bytes() -> u64 {
    let pages: u64 = std::fs::read_to_string("/proc/self/statm").ok().and_then(|text| text.split(' ').nth(1)?.parse().ok()).unwrap_or(0);
    pages * 4096
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn networks() {
        let network = Network::parse("10.8.0.0/24").unwrap();
        assert!(network.contains("10.8.0.2".parse().unwrap()) && !network.contains("10.8.1.2".parse().unwrap()));
        assert!(Network::parse("192.168.1.80").unwrap().contains("192.168.1.80".parse().unwrap()));
        assert!(Network::parse("0.0.0.0/0").unwrap().contains("8.8.8.8".parse().unwrap()));
        assert!(Network::parse("10.8.0.0/33").is_none() && Network::parse("nonsense").is_none());
        assert!(same_token(b"abc", b"abc") && !same_token(b"abc", b"abd") && !same_token(b"abc", b"abcd"));
    }
}
