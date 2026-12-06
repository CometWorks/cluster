//! Wire format (Docs/Gateway/SharedStorage.md): `[u32 length][u8 kind][u32 id][body]`, little endian,
//! `length` counting everything after itself. Strings are `[u16 length][UTF-8]`, byte strings
//! `[u32 length][bytes]`. The C# client (`Shared/Cluster/StorageClient.cs`) mirrors this file.

use std::io::{self, Read, Write};

pub const PROTOCOL: u16 = 1;
/// Largest record, and the largest sum of record bytes in one batch.
pub const MAX_RECORD: usize = 1 << 20;
/// Blob transfer unit, both directions.
pub const CHUNK: usize = 256 << 10;
/// Largest frame either side accepts.
pub const MAX_FRAME: usize = MAX_RECORD + (64 << 10);
pub const MAX_KEY: usize = 512;
/// Most entries one `List` answer carries.
pub const MAX_LIST: u32 = 10_000;

pub mod kind {
    pub const HELLO: u8 = 1;
    pub const PING: u8 = 2;
    pub const GET: u8 = 3;
    pub const STAT: u8 = 4;
    pub const PUT: u8 = 5;
    pub const DELETE: u8 = 6;
    pub const LIST: u8 = 7;
    pub const READ: u8 = 8;
    pub const UPLOAD_BEGIN: u8 = 9;
    pub const UPLOAD_CHUNK: u8 = 10;
    pub const UPLOAD_COMMIT: u8 = 11;
    pub const BATCH: u8 = 12;
    pub const STATS: u8 = 13;
    /// A node says who it is: its id and registry epoch (SE-2446). A build from before it answers `Invalid`.
    pub const IDENTIFY: u8 = 14;
    /// One past the largest request kind.
    pub const COUNT: usize = 15;
    pub const REPLY: u8 = 0x80;
    /// A piece of a `Read` answer; the `REPLY` with the same id ends the stream.
    pub const DATA: u8 = 0x81;
    pub const NAMES: [&str; COUNT] = [
        "", "hello", "ping", "get", "stat", "put", "delete", "list", "read", "uploadBegin", "uploadChunk", "uploadCommit", "batch", "stats", "identify",
    ];
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(u8)]
pub enum Status {
    Ok = 0,
    NotFound = 1,
    Conflict = 2,
    NotModified = 3,
    TooLarge = 4,
    NoSpace = 5,
    Invalid = 6,
    Unauthorized = 7,
    Internal = 8,
    /// The Registry no longer counts the caller's node epoch as a member: nothing it writes is accepted.
    Fenced = 9,
    /// The Registry did not say whether the caller is still a member; the write was not tried.
    Unavailable = 10,
}

impl Status {
    pub fn from_u8(value: u8) -> Option<Status> {
        use Status::*;
        [Ok, NotFound, Conflict, NotModified, TooLarge, NoSpace, Invalid, Unauthorized, Internal, Fenced, Unavailable].into_iter().find(|s| *s as u8 == value)
    }
}

/// The version of an entry: the first 16 bytes of the SHA-256 of its content.
pub type Version = [u8; 16];
pub type UploadId = [u8; 16];

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Condition {
    Any,
    Absent,
    Version(Version),
}

pub struct Frame {
    pub kind: u8,
    pub id: u32,
    pub body: Vec<u8>,
}

/// Reads one frame into `body` (reused between calls). `Ok(None)` is a clean end of stream.
pub fn read_frame(stream: &mut impl Read, body: &mut Vec<u8>) -> io::Result<Option<(u8, u32)>> {
    let mut head = [0u8; 9];
    match stream.read(&mut head[..1])? {
        0 => return Ok(None),
        _ => stream.read_exact(&mut head[1..])?,
    }
    let length = u32::from_le_bytes(head[..4].try_into().unwrap()) as usize;
    if !(5..=MAX_FRAME).contains(&length) {
        return Err(io::Error::new(io::ErrorKind::InvalidData, format!("frame of {length} bytes")));
    }
    body.resize(length - 5, 0);
    stream.read_exact(body)?;
    Ok(Some((head[4], u32::from_le_bytes(head[5..9].try_into().unwrap()))))
}

pub fn write_frame(stream: &mut impl Write, kind: u8, id: u32, body: &[u8]) -> io::Result<()> {
    let mut head = [0u8; 9];
    head[..4].copy_from_slice(&((body.len() + 5) as u32).to_le_bytes());
    head[4] = kind;
    head[5..].copy_from_slice(&id.to_le_bytes());
    // One write for small frames so that TCP_NODELAY does not split head and body into two segments.
    if body.len() <= 1400 {
        let mut whole = Vec::with_capacity(9 + body.len());
        whole.extend_from_slice(&head);
        whole.extend_from_slice(body);
        stream.write_all(&whole)
    } else {
        stream.write_all(&head)?;
        stream.write_all(body)
    }
}

/// Body writer.
#[derive(Default)]
pub struct Out(pub Vec<u8>);

impl Out {
    pub fn u8(mut self, v: u8) -> Self {
        self.0.push(v);
        self
    }
    pub fn u16(mut self, v: u16) -> Self {
        self.0.extend_from_slice(&v.to_le_bytes());
        self
    }
    pub fn u32(mut self, v: u32) -> Self {
        self.0.extend_from_slice(&v.to_le_bytes());
        self
    }
    pub fn u64(mut self, v: u64) -> Self {
        self.0.extend_from_slice(&v.to_le_bytes());
        self
    }
    pub fn i64(mut self, v: i64) -> Self {
        self.0.extend_from_slice(&v.to_le_bytes());
        self
    }
    pub fn raw(mut self, v: &[u8]) -> Self {
        self.0.extend_from_slice(v);
        self
    }
    pub fn str(self, v: &str) -> Self {
        self.u16(v.len() as u16).raw(v.as_bytes())
    }
    pub fn bytes(self, v: &[u8]) -> Self {
        self.u32(v.len() as u32).raw(v)
    }
    pub fn condition(self, v: Condition) -> Self {
        match v {
            Condition::Any => self.u8(0),
            Condition::Absent => self.u8(1),
            Condition::Version(version) => self.u8(2).raw(&version),
        }
    }
}

/// Body reader. Every getter fails with `Malformed` at the end of the body.
pub struct In<'a>(pub &'a [u8]);

#[derive(Debug)]
pub struct Malformed;

impl<'a> In<'a> {
    pub fn take(&mut self, n: usize) -> Result<&'a [u8], Malformed> {
        if self.0.len() < n {
            return Err(Malformed);
        }
        let (head, rest) = self.0.split_at(n);
        self.0 = rest;
        Ok(head)
    }
    pub fn array<const N: usize>(&mut self) -> Result<[u8; N], Malformed> {
        Ok(self.take(N)?.try_into().unwrap())
    }
    pub fn u8(&mut self) -> Result<u8, Malformed> {
        Ok(self.take(1)?[0])
    }
    pub fn u16(&mut self) -> Result<u16, Malformed> {
        Ok(u16::from_le_bytes(self.array()?))
    }
    pub fn u32(&mut self) -> Result<u32, Malformed> {
        Ok(u32::from_le_bytes(self.array()?))
    }
    pub fn u64(&mut self) -> Result<u64, Malformed> {
        Ok(u64::from_le_bytes(self.array()?))
    }
    pub fn i64(&mut self) -> Result<i64, Malformed> {
        Ok(i64::from_le_bytes(self.array()?))
    }
    pub fn str(&mut self) -> Result<&'a str, Malformed> {
        let length = self.u16()? as usize;
        std::str::from_utf8(self.take(length)?).map_err(|_| Malformed)
    }
    pub fn bytes(&mut self) -> Result<&'a [u8], Malformed> {
        let length = self.u32()? as usize;
        self.take(length)
    }
    pub fn rest(&mut self) -> &'a [u8] {
        std::mem::take(&mut self.0)
    }
    pub fn condition(&mut self) -> Result<Condition, Malformed> {
        match self.u8()? {
            0 => Ok(Condition::Any),
            1 => Ok(Condition::Absent),
            2 => Ok(Condition::Version(self.array()?)),
            _ => Err(Malformed),
        }
    }
}

/// A key is a relative path of `/`-separated segments. It may not leave the root, name a hidden
/// top-level folder (`.trash`, `.uploads`), or use the server's temporary file prefix `.~`.
pub fn valid_key(key: &str) -> bool {
    !key.is_empty()
        && key.len() <= MAX_KEY
        && !key.starts_with('.')
        && key.split('/').all(|segment| !segment.is_empty() && segment != "." && segment != ".." && !segment.starts_with(".~"))
        && !key.chars().any(|c| c.is_control() || c == '\\')
}

/// A list prefix: empty, or a key optionally followed by `/` or cut inside its last segment.
pub fn valid_prefix(prefix: &str) -> bool {
    prefix.is_empty() || valid_key(prefix.strip_suffix('/').unwrap_or(prefix))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn keys() {
        for good in ["a", "plugins/Hangar-0123/Players/7656.xml", "plugins/x/.owners/1/2", "a b/ü"] {
            assert!(valid_key(good), "{good}");
        }
        for bad in ["", "/a", "a/", "a//b", "../a", "a/../b", "a/./b", ".trash/x", "a/.~tmp", "a\\b", "a\nb"] {
            assert!(!valid_key(bad), "{bad}");
        }
        assert!(!valid_key(&"k".repeat(MAX_KEY + 1)));
        assert!(valid_prefix("") && valid_prefix("plugins/x/") && valid_prefix("plugins/x/Pl") && !valid_prefix("../"));
    }

    #[test]
    fn frames_round_trip() {
        let mut wire = Vec::new();
        let body = Out::default().str("key").condition(Condition::Version([7; 16])).bytes(b"data").0;
        write_frame(&mut wire, kind::PUT, 42, &body).unwrap();
        let mut read = Vec::new();
        let (kind, id) = read_frame(&mut wire.as_slice(), &mut read).unwrap().unwrap();
        assert_eq!((kind, id), (kind::PUT, 42));
        let mut input = In(&read);
        assert_eq!(input.str().unwrap(), "key");
        assert_eq!(input.condition().unwrap(), Condition::Version([7; 16]));
        assert_eq!(input.bytes().unwrap(), b"data");
        assert!(input.u8().is_err());
        assert!(read_frame(&mut [0xffu8; 9].as_slice(), &mut read).is_err());
    }
}
