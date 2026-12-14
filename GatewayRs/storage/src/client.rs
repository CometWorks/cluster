//! A small blocking client for the command line tools and the tests. Nodes use the C# client in
//! the cluster plugin (`Shared/Cluster/StorageClient.cs`), which multiplexes calls on one connection.

use std::io::{self, BufReader, Write};
use std::net::{TcpStream, ToSocketAddrs};
use std::time::Duration;

use sha2::{Digest, Sha256};

use crate::store::{Entry, Op};
use crate::wire::{self, CHUNK, Condition, In, Out, PROTOCOL, Status, UploadId, Version, kind};

/// The server's answer when it is not `Ok`: the status and its body.
#[derive(Debug, PartialEq, Eq)]
pub struct Refused(pub Status, pub Vec<u8>);

impl Refused {
    /// For `Conflict`: the current version, `None` when the entry is absent.
    pub fn current(&self) -> Option<Version> {
        let mut input = In(&self.1);
        (input.u8().ok()? != 0).then(|| input.array().ok()).flatten()
    }
}

pub type Answer<T> = io::Result<Result<T, Refused>>;

pub struct Client {
    input: BufReader<TcpStream>,
    output: TcpStream,
    next: u32,
}

fn malformed<T>(_: T) -> io::Error {
    io::Error::new(io::ErrorKind::InvalidData, "malformed answer")
}

fn encode(out: Out, op: &Op) -> Out {
    match op {
        Op::Put { key, condition, data } => out.str(key).condition(*condition).bytes(data),
        Op::Delete { key, condition } => out.str(key).condition(*condition),
        Op::Commit { id, key, condition, total, sha256 } => out.raw(id).str(key).condition(*condition).u64(*total).raw(sha256),
    }
}

fn op_kind(op: &Op) -> u8 {
    match op {
        Op::Put { .. } => kind::PUT,
        Op::Delete { .. } => kind::DELETE,
        Op::Commit { .. } => kind::UPLOAD_COMMIT,
    }
}

impl Client {
    pub fn connect(address: impl ToSocketAddrs, token: &str, timeout: Duration) -> io::Result<Client> {
        let address = address.to_socket_addrs()?.next().ok_or_else(|| io::Error::new(io::ErrorKind::InvalidInput, "no address"))?;
        let stream = TcpStream::connect_timeout(&address, timeout)?;
        stream.set_nodelay(true)?;
        stream.set_read_timeout(Some(timeout))?;
        stream.set_write_timeout(Some(timeout))?;
        let mut client = Client { input: BufReader::with_capacity(64 << 10, stream.try_clone()?), output: stream, next: 0 };
        match client.call(kind::HELLO, &Out::default().u16(PROTOCOL).str(token).str("cluster-storage cli").0)? {
            Ok(_) => Ok(client),
            Err(refused) => Err(io::Error::new(io::ErrorKind::PermissionDenied, format!("hello refused: {:?}", refused.0))),
        }
    }

    pub fn set_timeout(&self, timeout: Duration) -> io::Result<()> {
        self.output.set_read_timeout(Some(timeout))?;
        self.output.set_write_timeout(Some(timeout))
    }

    fn send(&mut self, kind: u8, body: &[u8]) -> io::Result<u32> {
        self.next += 1;
        wire::write_frame(&mut self.output, kind, self.next, body)?;
        Ok(self.next)
    }

    /// Reads frames up to the reply to `id`. `data` gets the stream pieces of a `Read`; a failed
    /// reply to an earlier pipelined request (an upload chunk) is returned in place of `id`'s.
    fn receive(&mut self, id: u32, mut data: Option<&mut dyn Write>) -> Answer<Vec<u8>> {
        let mut body = Vec::new();
        let mut early = None;
        loop {
            let (kind, from) = wire::read_frame(&mut self.input, &mut body)?.ok_or(io::ErrorKind::UnexpectedEof)?;
            if kind == kind::DATA {
                if let Some(data) = data.as_mut() {
                    data.write_all(&body)?;
                }
                continue;
            }
            let status = body.first().and_then(|status| Status::from_u8(*status)).ok_or_else(|| malformed(()))?;
            if from != id {
                if status != Status::Ok && early.is_none() {
                    early = Some(Refused(status, body[1..].to_vec()));
                }
                continue;
            }
            return Ok(match (early, status) {
                (Some(early), _) => Err(early),
                (None, Status::Ok) => Ok(body[1..].to_vec()),
                (None, status) => Err(Refused(status, body[1..].to_vec())),
            });
        }
    }

    pub fn call(&mut self, kind: u8, body: &[u8]) -> Answer<Vec<u8>> {
        let id = self.send(kind, body)?;
        self.receive(id, None)
    }

    /// Says which node epoch this connection belongs to; its writes are then checked against the Registry.
    pub fn identify(&mut self, node: &str, epoch: u64) -> Answer<()> {
        Ok(self.call(kind::IDENTIFY, &Out::default().str(node).u64(epoch).0)?.map(|_| ()))
    }

    pub fn ping(&mut self) -> Answer<()> {
        Ok(self.call(kind::PING, &[])?.map(|_| ()))
    }

    /// The record and its version; `Refused(NotModified)` when `unless` is its current version.
    pub fn get(&mut self, key: &str, unless: Option<Version>) -> Answer<(Version, Vec<u8>)> {
        let body = Out::default().str(key);
        let body = match unless {
            Some(version) => body.u8(1).raw(&version),
            None => body.u8(0),
        };
        match self.call(kind::GET, &body.0)? {
            Ok(reply) => {
                let mut input = In(&reply);
                let version = input.array().map_err(malformed)?;
                input.i64().map_err(malformed)?;
                Ok(Ok((version, input.bytes().map_err(malformed)?.to_vec())))
            }
            Err(refused) => Ok(Err(refused)),
        }
    }

    /// Version, modification time in ms, size.
    pub fn stat(&mut self, key: &str) -> Answer<(Version, i64, u64)> {
        match self.call(kind::STAT, &Out::default().str(key).0)? {
            Ok(reply) => {
                let mut input = In(&reply);
                Ok(Ok((input.array().map_err(malformed)?, input.i64().map_err(malformed)?, input.u64().map_err(malformed)?)))
            }
            Err(refused) => Ok(Err(refused)),
        }
    }

    fn version(reply: Vec<u8>) -> io::Result<Version> {
        In(&reply).array().map_err(malformed)
    }

    pub fn put(&mut self, key: &str, condition: Condition, data: &[u8]) -> Answer<Version> {
        match self.call(kind::PUT, &Out::default().str(key).condition(condition).bytes(data).0)? {
            Ok(reply) => Ok(Ok(Self::version(reply)?)),
            Err(refused) => Ok(Err(refused)),
        }
    }

    pub fn delete(&mut self, key: &str, condition: Condition) -> Answer<()> {
        Ok(self.call(kind::DELETE, &Out::default().str(key).condition(condition).0)?.map(|_| ()))
    }

    /// One page of a listing and whether more follow (continue with the last key as `after`).
    pub fn list(&mut self, prefix: &str, after: &str, limit: u32, shallow: bool) -> Answer<(Vec<Entry>, bool)> {
        match self.call(kind::LIST, &Out::default().str(prefix).str(after).u32(limit).u8(shallow as u8).0)? {
            Ok(reply) => {
                let mut input = In(&reply);
                let mut page = || -> Result<(Vec<Entry>, bool), wire::Malformed> {
                    let more = input.u8()? != 0;
                    let count = input.u32()?;
                    let mut entries = Vec::with_capacity(count as usize);
                    for _ in 0..count {
                        entries.push(Entry { key: input.str()?.to_string(), is_dir: input.u8()? != 0, size: input.u64()?, modified_ms: input.i64()? });
                    }
                    Ok((entries, more))
                };
                Ok(Ok(page().map_err(malformed)?))
            }
            Err(refused) => Ok(Err(refused)),
        }
    }

    /// Every entry under `prefix`, page by page.
    pub fn list_all(&mut self, prefix: &str, shallow: bool) -> Answer<Vec<Entry>> {
        let mut all: Vec<Entry> = Vec::new();
        loop {
            let after = all.last().map(|entry| entry.key.clone()).unwrap_or_default();
            match self.list(prefix, &after, wire::MAX_LIST, shallow)? {
                Ok((mut page, more)) => {
                    all.append(&mut page);
                    if !more {
                        return Ok(Ok(all));
                    }
                }
                Err(refused) => return Ok(Err(refused)),
            }
        }
    }

    /// Streams a blob (from `offset`, `length` bytes or to the end when 0) into `to`; returns its full size.
    pub fn read(&mut self, key: &str, offset: u64, length: u64, to: &mut dyn Write) -> Answer<u64> {
        let id = self.send(kind::READ, &Out::default().str(key).u64(offset).u64(length).0)?;
        match self.receive(id, Some(to))? {
            Ok(reply) => Ok(Ok(In(&reply).u64().map_err(malformed)?)),
            Err(refused) => Ok(Err(refused)),
        }
    }

    /// Asks how much of an upload the server has (0 for a new one).
    pub fn upload_begin(&mut self, id: UploadId, key: &str, total: u64) -> Answer<u64> {
        match self.call(kind::UPLOAD_BEGIN, &Out::default().raw(&id).str(key).u64(total).0)? {
            Ok(reply) => Ok(Ok(In(&reply).u64().map_err(malformed)?)),
            Err(refused) => Ok(Err(refused)),
        }
    }

    /// Sends `data[from..]` as chunks without waiting for answers.
    pub fn upload_chunks(&mut self, id: UploadId, data: &[u8], from: u64) -> io::Result<()> {
        let mut offset = from as usize;
        while offset < data.len() {
            let end = (offset + CHUNK).min(data.len());
            self.send(kind::UPLOAD_CHUNK, &Out::default().raw(&id).u64(offset as u64).raw(&data[offset..end]).0)?;
            offset = end;
        }
        Ok(())
    }

    pub fn commit_op<'a>(id: UploadId, key: &'a str, condition: Condition, data: &[u8]) -> Op<'a> {
        Op::Commit { id, key, condition, total: data.len() as u64, sha256: Sha256::digest(data).into() }
    }

    /// Uploads a blob in one flight: begin, chunks and commit go out back to back. With `resume`
    /// it first asks the server how much it has and sends only the rest.
    pub fn upload(&mut self, id: UploadId, key: &str, condition: Condition, data: &[u8], resume: bool) -> Answer<Version> {
        let have = if resume {
            match self.upload_begin(id, key, data.len() as u64)? {
                Ok(have) => have.min(data.len() as u64),
                Err(refused) => return Ok(Err(refused)),
            }
        } else {
            self.send(kind::UPLOAD_BEGIN, &Out::default().raw(&id).str(key).u64(data.len() as u64).0)?;
            0
        };
        self.upload_chunks(id, data, have)?;
        let commit = self.send(kind::UPLOAD_COMMIT, &encode(Out::default(), &Self::commit_op(id, key, condition, data)).0)?;
        match self.receive(commit, None)? {
            Ok(reply) => Ok(Ok(Self::version(reply)?)),
            Err(refused) => Ok(Err(refused)),
        }
    }

    /// Runs the ops as one step. On refusal the body starts with the failing op's index (u16).
    pub fn batch(&mut self, ops: &[Op]) -> Answer<Vec<Version>> {
        let body = ops.iter().fold(Out::default().u16(ops.len() as u16), |out, op| encode(out.u8(op_kind(op)), op));
        match self.call(kind::BATCH, &body.0)? {
            Ok(reply) => Ok(Ok(reply.as_chunks::<16>().0.to_vec())),
            Err(refused) => Ok(Err(refused)),
        }
    }

    pub fn stats(&mut self) -> Answer<String> {
        Ok(self.call(kind::STATS, &[])?.map(|reply| String::from_utf8_lossy(&reply).into_owned()))
    }
}
