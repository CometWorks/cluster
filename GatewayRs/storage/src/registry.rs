//! The membership question the service asks the Registry before a node's write (SE-2446): is this
//! node epoch still a member? A node the Registry declared Dead behind a cut link comes back with its
//! storage connection before it hears its own 409, and what it writes then belongs to a timeline the
//! cluster already rolled back.

use std::io::{self, BufRead, BufReader, Read, Write};
use std::net::{TcpStream, ToSocketAddrs};
use std::time::Duration;

/// The Registry holds its lock for longer than this only when something is wrong with it.
const TIMEOUT: Duration = Duration::from_secs(2);

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Verdict {
    Member,
    Dead,
    /// A Registry build from before the question (404). It cannot fence, so the write goes through.
    NoAnswer,
}

pub struct Registry {
    /// `host:port` of the Registry's control address.
    address: String,
    token: String,
}

/// A kept-alive connection to the Registry; each storage connection has its own.
#[derive(Default)]
pub struct Link {
    stream: Option<BufReader<TcpStream>>,
    /// The Registry's lease time as its last answer gave it (`X-Lease-Ttl-Seconds`).
    pub lease: Option<Duration>,
}

fn query_escape(text: &str) -> String {
    text.bytes().map(|b| if b.is_ascii_alphanumeric() || b"-._~".contains(&b) { (b as char).to_string() } else { format!("%{b:02X}") }).collect()
}

impl Registry {
    /// `http://host:port`, or `host:port`.
    pub fn parse(url: &str, token: String) -> Option<Registry> {
        let address = url.strip_prefix("http://").unwrap_or(url).trim_end_matches('/');
        (!address.is_empty() && !address.contains('/') && address.contains(':')).then(|| Registry { address: address.to_string(), token })
    }

    /// Asks over `link`, once more on a fresh connection when a kept one turns out closed.
    pub fn verdict(&self, link: &mut Link, node: &str, epoch: u64) -> io::Result<Verdict> {
        let kept = link.stream.is_some();
        let status = match self.ask(link, node, epoch) {
            // The Registry closed the kept connection. A timeout is its answer for now: asking again would
            // double the wait of the write behind this.
            Err(error) if kept && !matches!(error.kind(), io::ErrorKind::TimedOut | io::ErrorKind::WouldBlock) => self.ask(link, node, epoch),
            answer => answer,
        }?;
        match status {
            200 => Ok(Verdict::Member),
            409 => Ok(Verdict::Dead),
            404 => Ok(Verdict::NoAnswer),
            other => Err(io::Error::other(format!("the Registry answered {other}"))),
        }
    }

    fn ask(&self, link: &mut Link, node: &str, epoch: u64) -> io::Result<u16> {
        let result = self.exchange(link, node, epoch);
        if result.is_err() {
            link.stream = None;
        }
        result
    }

    fn exchange(&self, link: &mut Link, node: &str, epoch: u64) -> io::Result<u16> {
        if link.stream.is_none() {
            let address = self.address.to_socket_addrs()?.next().ok_or_else(|| io::Error::other("no address"))?;
            let stream = TcpStream::connect_timeout(&address, TIMEOUT)?;
            stream.set_nodelay(true)?;
            stream.set_read_timeout(Some(TIMEOUT))?;
            stream.set_write_timeout(Some(TIMEOUT))?;
            link.stream = Some(BufReader::new(stream));
        }
        let reader = link.stream.as_mut().unwrap();
        let authorization = if self.token.is_empty() { String::new() } else { format!("Authorization: Bearer {}\r\n", self.token) };
        let request = format!("GET /registry/nodes/member?node={}&epoch={epoch} HTTP/1.1\r\nHost: {}\r\n{authorization}\r\n", query_escape(node), self.address);
        reader.get_mut().write_all(request.as_bytes())?;
        let mut line = String::new();
        reader.read_line(&mut line)?;
        let status: u16 = line.split(' ').nth(1).and_then(|code| code.parse().ok()).ok_or_else(|| io::Error::other("no HTTP status line"))?;
        let mut length = None;
        let mut close = false;
        loop {
            line.clear();
            if reader.read_line(&mut line)? == 0 {
                return Err(io::ErrorKind::UnexpectedEof.into());
            }
            let header = line.trim_end().to_ascii_lowercase();
            if header.is_empty() {
                break;
            }
            if let Some(value) = header.strip_prefix("content-length:") {
                length = value.trim().parse::<u64>().ok();
            }
            if let Some(value) = header.strip_prefix("x-lease-ttl-seconds:") {
                link.lease = value.trim().parse::<f64>().ok().filter(|seconds| *seconds >= 0.0).map(Duration::from_secs_f64);
            }
            close |= header == "connection: close";
        }
        // The body says nothing the status did not. Without a length it cannot be skipped, so the connection goes.
        match length {
            Some(length) if !close => io::copy(&mut reader.take(length), &mut io::sink()).map(|_| ())?,
            _ => link.stream = None,
        }
        Ok(status)
    }
}
