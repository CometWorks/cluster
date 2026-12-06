//! The store: one plain file per key under the root (today's `plugin-shared` tree), an in-memory
//! index for listings, content-hash versions for compare-and-set, resumable uploads and a trash
//! folder for deletes. Every acknowledged write is synced to disk first.

use std::collections::{BTreeMap, HashMap};
use std::ffi::CString;
use std::fs::{self, File, OpenOptions};
use std::io::{self, Read, Seek, SeekFrom, Write};
use std::ops::Bound;
use std::os::fd::AsRawFd;
use std::os::unix::ffi::OsStrExt;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, RwLock};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use sha2::{Digest, Sha256};

use crate::wire::{CHUNK, Condition, MAX_LIST, MAX_RECORD, UploadId, Version, valid_key, valid_prefix};

const UPLOADS: &str = ".uploads";
const TRASH: &str = ".trash";
const LOCK: &str = ".storage.lock";
/// Prefix of the server's temporary files; never a valid key segment.
const TEMP: &str = ".~";
/// An upload nobody touched for this long is dropped.
const UPLOAD_IDLE: Duration = Duration::from_secs(3600);

#[derive(Debug, Clone)]
pub struct Limits {
    pub max_blob: u64,
    /// Writes are refused when the disk would have less free space than this.
    pub min_free: u64,
    /// Bytes per namespace (`plugins/<folder>`), 0 for no quota.
    pub quota: u64,
    /// How long a deleted entry stays in the trash; 0 deletes at once.
    pub trash_seconds: u64,
}

impl Default for Limits {
    fn default() -> Self {
        Limits { max_blob: 256 << 20, min_free: 5 << 30, quota: 0, trash_seconds: 24 * 3600 }
    }
}

#[derive(Debug)]
pub enum Fail {
    NotFound,
    /// The condition did not hold; the current version, `None` when the entry is absent.
    Conflict(Option<Version>),
    TooLarge(u64),
    NoSpace,
    Unauthorized,
    Invalid(&'static str),
    Internal(String),
    /// The caller's node epoch is dead at the Registry (SE-2446).
    Fenced,
    /// The Registry gave no verdict on the caller.
    Unavailable,
}

impl From<io::Error> for Fail {
    fn from(error: io::Error) -> Self {
        if error.raw_os_error() == Some(libc::ENOSPC) { Fail::NoSpace } else { Fail::Internal(error.to_string()) }
    }
}

#[derive(Debug, Clone, Copy)]
struct Meta {
    size: u64,
    modified: SystemTime,
    /// Known once the server wrote or hashed the file.
    version: Option<Version>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Entry {
    pub key: String,
    pub is_dir: bool,
    pub size: u64,
    pub modified_ms: i64,
}

pub enum Op<'a> {
    Put { key: &'a str, condition: Condition, data: &'a [u8] },
    Delete { key: &'a str, condition: Condition },
    Commit { id: UploadId, key: &'a str, condition: Condition, total: u64, sha256: [u8; 32] },
}

pub enum Got {
    NotModified,
    Value { version: Version, modified_ms: i64, data: Vec<u8> },
}

struct Upload {
    file: File,
    length: u64,
    hasher: Sha256,
    touched: Instant,
}

#[derive(Default)]
struct Index {
    entries: BTreeMap<String, Meta>,
    /// Entries and bytes per namespace.
    usage: HashMap<String, (u64, u64)>,
}

impl Index {
    fn set(&mut self, key: &str, meta: Meta) {
        self.remove(key);
        let usage = self.usage.entry(namespace(key).to_string()).or_default();
        usage.0 += 1;
        usage.1 += meta.size;
        self.entries.insert(key.to_string(), meta);
    }

    fn remove(&mut self, key: &str) {
        if let Some(old) = self.entries.remove(key)
            && let Some(usage) = self.usage.get_mut(namespace(key))
        {
            usage.0 -= 1;
            usage.1 -= old.size;
        }
    }
}

/// `plugins/<folder>` for plugin data, else the first segment.
fn namespace(key: &str) -> &str {
    let depth = if key.starts_with("plugins/") { 2 } else { 1 };
    match key.match_indices('/').nth(depth - 1) {
        Some((at, _)) => &key[..at],
        None => key,
    }
}

pub fn version_of(data: &[u8]) -> Version {
    Sha256::digest(data)[..16].try_into().unwrap()
}

fn millis(time: SystemTime) -> i64 {
    time.duration_since(UNIX_EPOCH).map_or(0, |d| d.as_millis() as i64)
}

fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|b| format!("{b:02x}")).collect()
}

fn sync_dir(dir: &Path) -> io::Result<()> {
    File::open(dir)?.sync_all()
}

pub struct Store {
    root: PathBuf,
    limits: Limits,
    index: RwLock<Index>,
    /// Serializes every change of a final path, so a condition check and its write are one step.
    write: Mutex<()>,
    uploads: Mutex<HashMap<UploadId, Arc<Mutex<Upload>>>>,
    temp: AtomicU64,
    _lock: File,
}

impl Store {
    /// Opens the root, takes its exclusive lock and indexes it with one walk.
    pub fn open(root: &Path, limits: Limits) -> io::Result<Store> {
        fs::create_dir_all(root.join(UPLOADS))?;
        let lock = OpenOptions::new().create(true).truncate(false).write(true).open(root.join(LOCK))?;
        // SAFETY: flock on a descriptor this function owns.
        if unsafe { libc::flock(lock.as_raw_fd(), libc::LOCK_EX | libc::LOCK_NB) } != 0 {
            return Err(io::Error::new(io::ErrorKind::AddrInUse, format!("{} is in use by another storage server", root.display())));
        }
        let store = Store {
            root: root.to_path_buf(),
            limits,
            index: RwLock::default(),
            write: Mutex::default(),
            uploads: Mutex::default(),
            temp: AtomicU64::new(0),
            _lock: lock,
        };
        store.rescan()?;
        Ok(store)
    }

    fn path(&self, key: &str) -> PathBuf {
        self.root.join(key)
    }

    /// Walks the root and replaces the index, keeping the versions of unchanged files. Picks up
    /// files that plugins without the API, or an operator, wrote into the directory.
    pub fn rescan(&self) -> io::Result<usize> {
        let _write = self.write.lock().unwrap();
        let mut found = Vec::new();
        let mut pending = vec![(self.root.clone(), String::new())];
        while let Some((dir, prefix)) = pending.pop() {
            for entry in fs::read_dir(&dir)? {
                let entry = entry?;
                let Ok(name) = entry.file_name().into_string() else { continue };
                if prefix.is_empty() && name.starts_with('.') {
                    continue;
                }
                let key = format!("{prefix}{name}");
                let kind = entry.file_type()?;
                if kind.is_dir() {
                    pending.push((entry.path(), format!("{key}/")));
                } else if kind.is_file() {
                    // The file can vanish between the listing and the stat.
                    let Ok(meta) = entry.metadata() else { continue };
                    let modified = meta.modified()?;
                    if name.starts_with(TEMP) {
                        // Left by a crash in the middle of a write.
                        if modified.elapsed().is_ok_and(|age| age > UPLOAD_IDLE) {
                            let _ = fs::remove_file(entry.path());
                        }
                    } else if valid_key(&key) {
                        found.push((key, meta.len(), modified));
                    }
                }
            }
        }
        let mut index = self.index.write().unwrap();
        let mut fresh = Index::default();
        for (key, size, modified) in found {
            let version = index.entries.get(&key).filter(|old| old.size == size && old.modified == modified).and_then(|old| old.version);
            fresh.set(&key, Meta { size, modified, version });
        }
        *index = fresh;
        Ok(index.entries.len())
    }

    /// The entry as it is on disk now, hashing the file when the index does not know its version.
    fn current(&self, key: &str) -> io::Result<Option<(Meta, Version)>> {
        let path = self.path(key);
        let meta = match fs::metadata(&path) {
            Ok(meta) if meta.is_file() => meta,
            Ok(_) => return Ok(None),
            Err(error) if error.kind() == io::ErrorKind::NotFound || error.kind() == io::ErrorKind::NotADirectory => {
                self.index.write().unwrap().remove(key);
                return Ok(None);
            }
            Err(error) => return Err(error),
        };
        let (size, modified) = (meta.len(), meta.modified()?);
        if let Some(known) = self.index.read().unwrap().entries.get(key)
            && known.size == size
            && known.modified == modified
            && let Some(version) = known.version
        {
            return Ok(Some((*known, version)));
        }
        let mut hasher = Sha256::new();
        let mut file = File::open(&path)?;
        let mut buffer = vec![0u8; CHUNK];
        loop {
            let n = file.read(&mut buffer)?;
            if n == 0 {
                break;
            }
            hasher.update(&buffer[..n]);
        }
        let version: Version = hasher.finalize()[..16].try_into().unwrap();
        let meta = Meta { size, modified, version: Some(version) };
        self.index.write().unwrap().set(key, meta);
        Ok(Some((meta, version)))
    }

    pub fn get(&self, key: &str, unless: Option<Version>) -> Result<Got, Fail> {
        if !valid_key(key) {
            return Err(Fail::Invalid("key"));
        }
        let mut file = match File::open(self.path(key)) {
            Ok(file) => file,
            Err(error) if matches!(error.kind(), io::ErrorKind::NotFound | io::ErrorKind::NotADirectory) => return Err(Fail::NotFound),
            Err(error) => return Err(error.into()),
        };
        let meta = file.metadata()?;
        if !meta.is_file() {
            return Err(Fail::NotFound);
        }
        if meta.len() > MAX_RECORD as u64 {
            return Err(Fail::TooLarge(meta.len()));
        }
        let mut data = Vec::with_capacity(meta.len() as usize);
        file.read_to_end(&mut data)?;
        let version = version_of(&data);
        if unless == Some(version) {
            return Ok(Got::NotModified);
        }
        Ok(Got::Value { version, modified_ms: millis(meta.modified()?), data })
    }

    pub fn stat(&self, key: &str) -> Result<(Version, i64, u64), Fail> {
        if !valid_key(key) {
            return Err(Fail::Invalid("key"));
        }
        let (meta, version) = self.current(key)?.ok_or(Fail::NotFound)?;
        Ok((version, millis(meta.modified), meta.size))
    }

    /// Opens a blob for streaming: the file, its size and modification time.
    pub fn open_read(&self, key: &str) -> Result<(File, u64, i64), Fail> {
        if !valid_key(key) {
            return Err(Fail::Invalid("key"));
        }
        let file = match File::open(self.path(key)) {
            Ok(file) => file,
            Err(error) if matches!(error.kind(), io::ErrorKind::NotFound | io::ErrorKind::NotADirectory) => return Err(Fail::NotFound),
            Err(error) => return Err(error.into()),
        };
        let meta = file.metadata()?;
        if !meta.is_file() {
            return Err(Fail::NotFound);
        }
        Ok((file, meta.len(), millis(meta.modified()?)))
    }

    /// Entries under `prefix` after `after`, in key order, from the index. `shallow` returns each
    /// next path segment once, folders included, the way a directory listing would.
    pub fn list(&self, prefix: &str, after: &str, limit: u32, shallow: bool) -> Result<(Vec<Entry>, bool), Fail> {
        if !valid_prefix(prefix) || after.len() > crate::wire::MAX_KEY {
            return Err(Fail::Invalid("prefix"));
        }
        let limit = limit.clamp(1, MAX_LIST) as usize;
        let index = self.index.read().unwrap();
        let mut entries = Vec::new();
        let mut bytes = 0usize;
        let mut from = if after > prefix { Bound::Excluded(after.to_string()) } else { Bound::Included(prefix.to_string()) };
        loop {
            let mut skip_to = None;
            for (key, meta) in index.entries.range::<String, _>((from.clone(), Bound::Unbounded)) {
                if !key.starts_with(prefix) {
                    return Ok((entries, false));
                }
                // An answer must fit a frame.
                if entries.len() == limit || bytes > MAX_RECORD - 2048 {
                    return Ok((entries, true));
                }
                // Continuing after a folder: its content is not listed.
                if shallow && !after.is_empty() && key.strip_prefix(after).is_some_and(|rest| rest.starts_with('/')) {
                    skip_to = Some(format!("{after}0"));
                    break;
                }
                let folder = if shallow { key[prefix.len()..].find('/').map(|at| &key[..prefix.len() + at]) } else { None };
                bytes += 32 + folder.unwrap_or(key).len();
                match folder {
                    Some(folder) => {
                        entries.push(Entry { key: folder.to_string(), is_dir: true, size: 0, modified_ms: 0 });
                        // '0' follows '/', so this is the first key past everything in the folder.
                        skip_to = Some(format!("{folder}0"));
                        break;
                    }
                    None => entries.push(Entry { key: key.clone(), is_dir: false, size: meta.size, modified_ms: millis(meta.modified) }),
                }
            }
            match skip_to {
                Some(next) => from = Bound::Included(next),
                None => return Ok((entries, false)),
            }
        }
    }

    fn free_space(&self) -> io::Result<u64> {
        let path = CString::new(self.root.as_os_str().as_bytes())?;
        // SAFETY: statvfs fills the zeroed struct for a valid path.
        let mut stat: libc::statvfs = unsafe { std::mem::zeroed() };
        if unsafe { libc::statvfs(path.as_ptr(), &mut stat) } != 0 {
            return Err(io::Error::last_os_error());
        }
        Ok(stat.f_bavail as u64 * stat.f_frsize as u64)
    }

    fn room_for(&self, key: &str, bytes: u64) -> Result<(), Fail> {
        if self.free_space()?.saturating_sub(bytes) < self.limits.min_free {
            return Err(Fail::NoSpace);
        }
        if self.limits.quota > 0 {
            let used = self.index.read().unwrap().usage.get(namespace(key)).map_or(0, |usage| usage.1);
            if used + bytes > self.limits.quota {
                return Err(Fail::NoSpace);
            }
        }
        Ok(())
    }

    fn upload_path(&self, id: &UploadId) -> PathBuf {
        self.root.join(UPLOADS).join(hex(id))
    }

    /// Starts or resumes an upload and returns how many bytes the server already has. After a
    /// server restart the temporary file is still there and is hashed again from the start.
    pub fn upload_begin(&self, id: UploadId, key: &str, total: u64) -> Result<u64, Fail> {
        if !valid_key(key) {
            return Err(Fail::Invalid("key"));
        }
        if total > self.limits.max_blob {
            return Err(Fail::TooLarge(self.limits.max_blob));
        }
        if let Some(upload) = self.uploads.lock().unwrap().get(&id) {
            return Ok(upload.lock().unwrap().length);
        }
        self.room_for(key, total)?;
        let mut file = OpenOptions::new().create(true).truncate(false).read(true).write(true).open(self.upload_path(&id))?;
        let mut hasher = Sha256::new();
        let mut buffer = vec![0u8; CHUNK];
        let mut length = 0u64;
        loop {
            let n = file.read(&mut buffer)?;
            if n == 0 {
                break;
            }
            hasher.update(&buffer[..n]);
            length += n as u64;
        }
        let upload = Upload { file, length, hasher, touched: Instant::now() };
        Ok(self.uploads.lock().unwrap().entry(id).or_insert_with(|| Arc::new(Mutex::new(upload))).lock().unwrap().length)
    }

    /// Appends a chunk. A chunk the server already has is skipped, so a resend is harmless.
    pub fn upload_chunk(&self, id: UploadId, offset: u64, data: &[u8]) -> Result<(), Fail> {
        let upload = self.uploads.lock().unwrap().get(&id).cloned().ok_or(Fail::Invalid("unknown upload"))?;
        let mut upload = upload.lock().unwrap();
        upload.touched = Instant::now();
        if offset + data.len() as u64 <= upload.length {
            return Ok(());
        }
        if offset != upload.length {
            return Err(Fail::Invalid("upload offset"));
        }
        if upload.length + data.len() as u64 > self.limits.max_blob {
            return Err(Fail::TooLarge(self.limits.max_blob));
        }
        let at = upload.length;
        upload.file.seek(SeekFrom::Start(at))?;
        upload.file.write_all(data)?;
        upload.hasher.update(data);
        upload.length += data.len() as u64;
        Ok(())
    }

    /// Runs the ops as one step: all conditions are checked against the current state, then the
    /// ops apply in order. On failure nothing was applied and the index of the failing op comes
    /// back. `Delete` of a missing entry is `NotFound` alone and a no-op inside a batch.
    pub fn execute(&self, ops: &[Op], batch: bool) -> Result<Vec<Version>, (usize, Fail)> {
        // Sync upload data before taking the write lock: it can take a while for a large blob.
        for (at, op) in ops.iter().enumerate() {
            if let Op::Commit { id, total, sha256, .. } = op
                && let Some(upload) = self.uploads.lock().unwrap().get(id).cloned()
            {
                let upload = upload.lock().unwrap();
                if upload.length != *total || upload.hasher.clone().finalize()[..] != sha256[..] {
                    return Err((at, Fail::Invalid("upload size or hash")));
                }
                upload.file.sync_all().map_err(|error| (at, error.into()))?;
            }
        }
        enum Ready<'a> {
            Done(Version),
            Write(&'a str, &'a [u8], Version),
            Remove(&'a str),
            Rename(&'a str, UploadId, Version, u64),
            DropUpload(UploadId, Version),
        }
        let _write = self.write.lock().unwrap();
        let mut ready = Vec::with_capacity(ops.len());
        for (at, op) in ops.iter().enumerate() {
            let check = || -> Result<Ready, Fail> {
                let (key, condition) = match op {
                    Op::Put { key, condition, .. } | Op::Delete { key, condition } | Op::Commit { key, condition, .. } => (*key, *condition),
                };
                if !valid_key(key) {
                    return Err(Fail::Invalid("key"));
                }
                let current = self.current(key)?.map(|(_, version)| version);
                let holds = match condition {
                    Condition::Any => true,
                    Condition::Absent => current.is_none(),
                    Condition::Version(version) => current == Some(version),
                };
                match op {
                    Op::Put { data, .. } => {
                        if data.len() > MAX_RECORD {
                            return Err(Fail::TooLarge(MAX_RECORD as u64));
                        }
                        let version = version_of(data);
                        // The condition is checked strictly even when the content is already there:
                        // two writers that claim an entry with equal content must not both win. A
                        // client that retries after a lost answer compares the conflict's version
                        // with its own data instead.
                        if !holds {
                            return Err(Fail::Conflict(current));
                        }
                        if current == Some(version) {
                            return Ok(Ready::Done(version));
                        }
                        self.room_for(key, data.len() as u64)?;
                        Ok(Ready::Write(key, data, version))
                    }
                    Op::Delete { .. } => match current {
                        None if batch || condition == Condition::Absent => Ok(Ready::Done([0; 16])),
                        None => Err(Fail::NotFound),
                        Some(_) if !holds => Err(Fail::Conflict(current)),
                        Some(_) => Ok(Ready::Remove(key)),
                    },
                    Op::Commit { id, total, sha256, .. } => {
                        let version: Version = sha256[..16].try_into().unwrap();
                        let known = self.uploads.lock().unwrap().contains_key(id);
                        if current == Some(version) {
                            return Ok(if known { Ready::DropUpload(*id, version) } else { Ready::Done(version) });
                        }
                        if !known {
                            return Err(Fail::Invalid("unknown upload"));
                        }
                        if !holds {
                            return Err(Fail::Conflict(current));
                        }
                        Ok(Ready::Rename(key, *id, version, *total))
                    }
                }
            };
            ready.push(check().map_err(|fail| (at, fail))?);
        }
        let mut versions = Vec::with_capacity(ready.len());
        for (at, step) in ready.into_iter().enumerate() {
            let apply = || -> io::Result<Version> {
                match step {
                    Ready::Done(version) => Ok(version),
                    Ready::Write(key, data, version) => {
                        let path = self.path(key);
                        let dir = path.parent().unwrap();
                        fs::create_dir_all(dir)?;
                        let temp = dir.join(format!("{TEMP}{}-{}", std::process::id(), self.temp.fetch_add(1, Ordering::Relaxed)));
                        let mut file = File::create(&temp)?;
                        file.write_all(data).and_then(|()| file.sync_all()).and_then(|()| fs::rename(&temp, &path)).inspect_err(|_| {
                            let _ = fs::remove_file(&temp);
                        })?;
                        sync_dir(dir)?;
                        self.index.write().unwrap().set(key, Meta { size: data.len() as u64, modified: file.metadata()?.modified()?, version: Some(version) });
                        Ok(version)
                    }
                    Ready::Rename(key, id, version, size) => {
                        let path = self.path(key);
                        let dir = path.parent().unwrap();
                        fs::create_dir_all(dir)?;
                        fs::rename(self.upload_path(&id), &path)?;
                        sync_dir(dir)?;
                        self.uploads.lock().unwrap().remove(&id);
                        self.index.write().unwrap().set(key, Meta { size, modified: fs::metadata(&path)?.modified()?, version: Some(version) });
                        Ok(version)
                    }
                    Ready::DropUpload(id, version) => {
                        self.uploads.lock().unwrap().remove(&id);
                        let _ = fs::remove_file(self.upload_path(&id));
                        Ok(version)
                    }
                    Ready::Remove(key) => {
                        let path = self.path(key);
                        if self.limits.trash_seconds > 0 {
                            let day = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |d| d.as_secs() / 86400);
                            let trash = self.root.join(TRASH).join(day.to_string()).join(key);
                            fs::create_dir_all(trash.parent().unwrap())?;
                            fs::rename(&path, &trash)?;
                        } else {
                            fs::remove_file(&path)?;
                        }
                        self.index.write().unwrap().remove(key);
                        // Leave no empty folders behind; remove_dir fails on the first one in use.
                        let mut dir = path.parent();
                        while let Some(empty) = dir.filter(|dir| *dir != self.root && fs::remove_dir(dir).is_ok()) {
                            dir = empty.parent();
                        }
                        sync_dir(dir.unwrap_or(&self.root))?;
                        Ok([0; 16])
                    }
                }
            };
            versions.push(apply().map_err(|error| (at, error.into()))?);
        }
        Ok(versions)
    }

    /// Housekeeping: drops uploads nobody touched for an hour and trash older than its retention.
    pub fn purge(&self) -> io::Result<()> {
        let stale: Vec<UploadId> = {
            let uploads = self.uploads.lock().unwrap();
            uploads.iter().filter(|(_, upload)| upload.lock().unwrap().touched.elapsed() > UPLOAD_IDLE).map(|(id, _)| *id).collect()
        };
        for id in stale {
            self.uploads.lock().unwrap().remove(&id);
        }
        for entry in fs::read_dir(self.root.join(UPLOADS))? {
            let entry = entry?;
            let orphan = entry.metadata()?.modified()?.elapsed().is_ok_and(|age| age > UPLOAD_IDLE);
            let open = self.uploads.lock().unwrap().keys().any(|id| entry.file_name().to_str() == Some(&hex(id)));
            if orphan && !open {
                let _ = fs::remove_file(entry.path());
            }
        }
        let now = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |d| d.as_secs());
        if let Ok(days) = fs::read_dir(self.root.join(TRASH)) {
            for entry in days.flatten() {
                let day: Option<u64> = entry.file_name().to_str().and_then(|name| name.parse().ok());
                // A day's folder goes once its last second is older than the retention.
                if day.is_some_and(|day| (day + 1) * 86400 + self.limits.trash_seconds < now) {
                    fs::remove_dir_all(entry.path())?;
                }
            }
        }
        Ok(())
    }

    pub fn entries(&self) -> usize {
        self.index.read().unwrap().entries.len()
    }

    pub fn open_uploads(&self) -> usize {
        self.uploads.lock().unwrap().len()
    }

    /// `"namespace":{"entries":n,"bytes":n}` pairs, sorted.
    pub fn usage_json(&self) -> String {
        let index = self.index.read().unwrap();
        let mut usage: Vec<_> = index.usage.iter().filter(|(_, usage)| usage.0 > 0).collect();
        usage.sort();
        let parts: Vec<String> = usage.iter().map(|(name, (entries, bytes))| format!("{:?}:{{\"entries\":{entries},\"bytes\":{bytes}}}", name)).collect();
        parts.join(",")
    }
}
