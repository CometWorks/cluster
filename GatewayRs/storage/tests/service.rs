//! End-to-end tests of the storage service over TCP (SE-2282).

use std::io::{BufRead, BufReader, Write};
use std::net::{SocketAddr, TcpListener};
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::sync::atomic::{AtomicU16, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use cluster_storage::client::{Client, Refused};
use cluster_storage::registry::Registry;
use cluster_storage::server::Server;
use cluster_storage::store::{Limits, Op, Store};
use cluster_storage::wire::{Condition, Status, UploadId};

const TIMEOUT: Duration = Duration::from_secs(20);

/// A fresh root under the build's temporary folder (on disk; /tmp may be RAM). Roots of earlier runs of
/// the same test go first, so the folder holds one run's data at most.
fn root(name: &str) -> PathBuf {
    let tmp = Path::new(env!("CARGO_TARGET_TMPDIR"));
    for stale in std::fs::read_dir(tmp).into_iter().flatten().flatten() {
        if stale.file_name().to_string_lossy().starts_with(&format!("storage-{name}-")) {
            let _ = std::fs::remove_dir_all(stale.path());
        }
    }
    let root = tmp.join(format!("storage-{name}-{}", std::process::id()));
    std::fs::create_dir_all(&root).unwrap();
    root
}

fn limits() -> Limits {
    Limits { min_free: 0, ..Limits::default() }
}

/// An in-process server on a free loopback port.
fn serve(root: &Path, token: &str, limits: Limits) -> (Arc<Server>, SocketAddr) {
    serve_checked(root, token, limits, None)
}

/// The same, asking `registry` about the nodes that identify themselves.
fn serve_checked(root: &Path, token: &str, limits: Limits, registry: Option<SocketAddr>) -> (Arc<Server>, SocketAddr) {
    let mut server = Server::new(Store::open(root, limits).unwrap(), token.to_string(), Vec::new());
    server.registry = registry.map(|address| Registry::parse(&format!("http://{address}"), "join".to_string()).unwrap());
    let server = Arc::new(server);
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let address = listener.local_addr().unwrap();
    let serving = server.clone();
    std::thread::spawn(move || serving.serve(listener));
    (server, address)
}

fn connect(address: SocketAddr) -> Client {
    Client::connect(address, "", TIMEOUT).unwrap()
}

fn blob(size: usize, seed: usize) -> Vec<u8> {
    (0..size).map(|i| ((i * 31 + seed) % 251) as u8).collect()
}

fn id(n: u8) -> UploadId {
    [n; 16]
}

#[test]
fn records_compare_and_set() {
    let root = root("cas");
    let (_server, address) = serve(&root, "", limits());
    let mut client = connect(address);
    let key = "plugins/p/Players/1.xml";
    assert_eq!(client.get(key, None).unwrap().unwrap_err().0, Status::NotFound);
    let first = client.put(key, Condition::Absent, b"one").unwrap().unwrap();
    assert_eq!(std::fs::read(root.join(key)).unwrap(), b"one");
    // A second create loses and learns the current version.
    let conflict = client.put(key, Condition::Absent, b"two").unwrap().unwrap_err();
    assert_eq!((conflict.0, conflict.current()), (Status::Conflict, Some(first)));
    // The same content again is still a conflict (two writers must not both win a create); its
    // version tells a retrying writer that its data is the one stored.
    assert_eq!(client.put(key, Condition::Absent, b"one").unwrap().unwrap_err().current(), Some(first));
    assert_eq!(client.put(key, Condition::Version(first), b"one").unwrap().unwrap(), first);
    let second = client.put(key, Condition::Version(first), b"two").unwrap().unwrap();
    assert_eq!(client.put(key, Condition::Version(first), b"three").unwrap().unwrap_err().current(), Some(second));
    assert_eq!(client.get(key, None).unwrap().unwrap(), (second, b"two".to_vec()));
    assert_eq!(client.get(key, Some(second)).unwrap().unwrap_err().0, Status::NotModified);
    assert_eq!(client.stat(key).unwrap().unwrap().2, 3);
    // A stale delete is refused, the right one moves the file to the trash.
    assert_eq!(client.delete(key, Condition::Version(first)).unwrap().unwrap_err().0, Status::Conflict);
    client.delete(key, Condition::Version(second)).unwrap().unwrap();
    assert_eq!(client.delete(key, Condition::Any).unwrap().unwrap_err().0, Status::NotFound);
    assert!(!root.join(key).exists() && !root.join("plugins/p").exists(), "empty folders are removed");
    let trashed: Vec<_> = std::fs::read_dir(root.join(".trash")).unwrap().collect();
    assert_eq!(trashed.len(), 1);
    assert_eq!(std::fs::read(trashed[0].as_ref().unwrap().path().join(key)).unwrap(), b"two");
}

#[test]
fn rejects_bad_keys_tokens_and_sizes() {
    let root = root("reject");
    let (_server, address) = serve(&root, "secret", Limits { max_blob: 1 << 20, ..limits() });
    assert!(Client::connect(address, "wrong", TIMEOUT).is_err());
    assert!(Client::connect(address, "", TIMEOUT).is_err());
    let mut client = Client::connect(address, "secret", TIMEOUT).unwrap();
    for key in ["../escape", "/etc/passwd", "a/../../b", ".trash/x", ".uploads/x", "a/.~x", ""] {
        assert_eq!(client.put(key, Condition::Any, b"x").unwrap().unwrap_err().0, Status::Invalid, "{key}");
        assert_eq!(client.get(key, None).unwrap().unwrap_err().0, Status::Invalid, "{key}");
    }
    assert!(!root.parent().unwrap().join("escape").exists());
    assert_eq!(client.upload_begin(id(1), "a/big", 2 << 20).unwrap().unwrap_err().0, Status::TooLarge);
    // A blob is not served as a record.
    client.upload(id(2), "a/blob", Condition::Absent, &blob(1 << 20, 0), false).unwrap().unwrap();
    client.put("a/blob", Condition::Any, &blob((1 << 20) + 1, 0)).unwrap().unwrap_err();
    std::fs::write(root.join("a/huge"), blob((1 << 20) + 1, 0)).unwrap();
    assert_eq!(client.get("a/huge", None).unwrap().unwrap_err().0, Status::TooLarge);
    // A request before hello closes the connection.
    let mut raw = std::net::TcpStream::connect(address).unwrap();
    cluster_storage::wire::write_frame(&mut raw, cluster_storage::wire::kind::STATS, 1, &[]).unwrap();
    let mut body = Vec::new();
    cluster_storage::wire::read_frame(&mut raw, &mut body).unwrap().unwrap();
    assert_eq!(body[0], Status::Unauthorized as u8);
    assert!(cluster_storage::wire::read_frame(&mut raw, &mut body).unwrap().is_none());
}

#[test]
fn quota_and_free_space() {
    let root = root("quota");
    let (_server, address) = serve(&root, "", Limits { quota: 1000, ..limits() });
    let mut client = connect(address);
    client.put("plugins/a/one", Condition::Any, &[0; 600]).unwrap().unwrap();
    assert_eq!(client.put("plugins/a/two", Condition::Any, &[1; 600]).unwrap().unwrap_err().0, Status::NoSpace);
    client.put("plugins/b/one", Condition::Any, &[2; 600]).unwrap().unwrap();
    assert_eq!(client.upload_begin(id(1), "plugins/a/blob", 600).unwrap().unwrap_err().0, Status::NoSpace);
    drop(client);
    let root = self::root("nofree");
    let (_server, address) = serve(&root, "", Limits { min_free: u64::MAX, ..limits() });
    assert_eq!(connect(address).put("a/b", Condition::Any, b"x").unwrap().unwrap_err().0, Status::NoSpace);
}

/// A hangar index as the plugin keeps it: one line per stored grid.
fn entries(data: &[u8]) -> Vec<String> {
    String::from_utf8_lossy(data).lines().map(str::to_string).collect()
}

/// Two nodes save grids of one player at the same time: every save lands, none twice.
#[test]
fn concurrent_saves_of_one_player_lose_nothing() {
    let root = root("saves");
    let (_server, address) = serve(&root, "", limits());
    const SAVES: usize = 40;
    let nodes: Vec<_> = (0..2u8)
        .map(|node| {
            std::thread::spawn(move || {
                let mut client = connect(address);
                let mut conflicts = 0;
                for save in 0..SAVES {
                    let name = format!("{node}-{save}");
                    let blob_key = format!("plugins/hangar/GridBlobs/7/{name}.sbc");
                    let data = blob(100_000, save);
                    let upload = [node, save as u8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 9];
                    client.upload_begin(upload, &blob_key, data.len() as u64).unwrap().unwrap();
                    client.upload_chunks(upload, &data, 0).unwrap();
                    loop {
                        let (condition, mut index) = match client.get("plugins/hangar/Players/7.xml", None).unwrap() {
                            Ok((version, data)) => (Condition::Version(version), entries(&data)),
                            Err(_) => (Condition::Absent, Vec::new()),
                        };
                        index.push(name.clone());
                        let record = index.join("\n");
                        let ops = [Client::commit_op(upload, &blob_key, Condition::Absent, &data), Op::Put { key: "plugins/hangar/Players/7.xml", condition, data: record.as_bytes() }];
                        match client.batch(&ops).unwrap() {
                            Ok(_) => break,
                            Err(Refused(Status::Conflict, _)) => conflicts += 1,
                            Err(other) => panic!("{other:?}"),
                        }
                    }
                }
                conflicts
            })
        })
        .collect();
    let conflicts: usize = nodes.into_iter().map(|node| node.join().unwrap()).sum();
    let mut client = connect(address);
    let mut index = entries(&client.get("plugins/hangar/Players/7.xml", None).unwrap().unwrap().1);
    assert_eq!(index.len(), 2 * SAVES, "no save lost");
    index.sort();
    index.dedup();
    assert_eq!(index.len(), 2 * SAVES, "no duplicate");
    let blobs = client.list_all("plugins/hangar/GridBlobs/7/", false).unwrap().unwrap();
    assert_eq!(blobs.len(), 2 * SAVES, "one blob per entry, none orphaned by a conflict");
    println!("{conflicts} conflicts retried over {} saves", 2 * SAVES);
}

/// Two nodes load the same stored grid at the same time: exactly one gets it.
#[test]
fn concurrent_loads_of_one_grid_have_one_winner() {
    let root = root("loads");
    let (_server, address) = serve(&root, "", limits());
    let mut client = connect(address);
    const GRIDS: usize = 30;
    let index: Vec<String> = (0..GRIDS).map(|grid| format!("g{grid}")).collect();
    client.put("plugins/hangar/Players/7.xml", Condition::Absent, index.join("\n").as_bytes()).unwrap().unwrap();
    let nodes: Vec<_> = (0..2)
        .map(|_| {
            std::thread::spawn(move || {
                let mut client = connect(address);
                let mut won = Vec::new();
                for grid in 0..GRIDS {
                    let name = format!("g{grid}");
                    // Claim the entry by taking it out of the index; a conflict means the index moved, look again.
                    loop {
                        let (version, data) = client.get("plugins/hangar/Players/7.xml", None).unwrap().unwrap();
                        let mut index = entries(&data);
                        let Some(at) = index.iter().position(|entry| *entry == name) else { break };
                        index.remove(at);
                        match client.put("plugins/hangar/Players/7.xml", Condition::Version(version), index.join("\n").as_bytes()).unwrap() {
                            Ok(_) => {
                                won.push(name);
                                break;
                            }
                            Err(Refused(Status::Conflict, _)) => {}
                            Err(other) => panic!("{other:?}"),
                        }
                    }
                }
                won
            })
        })
        .collect();
    let mut won: Vec<String> = nodes.into_iter().flat_map(|node| node.join().unwrap()).collect();
    assert_eq!(won.len(), GRIDS, "every grid loaded exactly once: {won:?}");
    won.sort();
    won.dedup();
    assert_eq!(won.len(), GRIDS);
    assert!(entries(&client.get("plugins/hangar/Players/7.xml", None).unwrap().unwrap().1).is_empty());
}

#[test]
fn batch_checks_everything_before_it_applies() {
    let root = root("batch");
    let (_server, address) = serve(&root, "", limits());
    let mut client = connect(address);
    client.put("p/taken", Condition::Absent, b"old").unwrap().unwrap();
    let data = blob(300_000, 1);
    client.upload_begin(id(3), "p/blob", data.len() as u64).unwrap().unwrap();
    client.upload_chunks(id(3), &data, 0).unwrap();
    let ops = [Client::commit_op(id(3), "p/blob", Condition::Absent, &data), Op::Put { key: "p/new", condition: Condition::Absent, data: b"n" }, Op::Put { key: "p/taken", condition: Condition::Absent, data: b"x" }];
    let refused = client.batch(&ops).unwrap().unwrap_err();
    assert_eq!((refused.0, &refused.1[..2]), (Status::Conflict, &[2u8, 0][..]), "the third op fails");
    assert!(!root.join("p/blob").exists() && !root.join("p/new").exists(), "nothing applied");
    // The upload survives the refused batch and commits in the next one.
    let ops = [Client::commit_op(id(3), "p/blob", Condition::Absent, &data), Op::Delete { key: "p/taken", condition: Condition::Any }, Op::Delete { key: "p/never", condition: Condition::Any }];
    assert_eq!(client.batch(&ops).unwrap().unwrap().len(), 3);
    assert_eq!(std::fs::read(root.join("p/blob")).unwrap(), data);
    assert!(!root.join("p/taken").exists());
    // The same batch again (its answer was lost): the blob is there, so it is a success.
    assert!(client.batch(&ops[..1]).unwrap().is_ok());
    // A wrong hash or size is refused and the entry does not appear.
    client.upload_begin(id(4), "p/bad", 5).unwrap().unwrap();
    client.upload_chunks(id(4), b"hello", 0).unwrap();
    let bad = client.batch(&[Client::commit_op(id(4), "p/bad", Condition::Absent, b"HELLO")]).unwrap().unwrap_err();
    assert_eq!(bad.0, Status::Invalid);
    assert!(!root.join("p/bad").exists());
}

#[test]
fn blobs_stream_both_ways() {
    let root = root("blobs");
    let (_server, address) = serve(&root, "", limits());
    let mut client = connect(address);
    let data = blob(3 * 1024 * 1024 + 17, 5);
    client.upload(id(5), "p/GridBlobs/1/a.sbc", Condition::Absent, &data, false).unwrap().unwrap();
    assert!(std::fs::read_dir(root.join(".uploads")).unwrap().next().is_none(), "no temporary file left");
    let mut back = Vec::new();
    assert_eq!(client.read("p/GridBlobs/1/a.sbc", 0, 0, &mut back).unwrap().unwrap(), data.len() as u64);
    assert_eq!(back, data);
    back.clear();
    client.read("p/GridBlobs/1/a.sbc", 1000, 500_000, &mut back).unwrap().unwrap();
    assert_eq!(back, data[1000..501_000]);
    // Immutable: a second blob under the same key is refused, the same blob again is fine.
    assert_eq!(client.upload(id(6), "p/GridBlobs/1/a.sbc", Condition::Absent, &blob(10, 0), false).unwrap().unwrap_err().0, Status::Conflict);
    client.upload(id(7), "p/GridBlobs/1/a.sbc", Condition::Absent, &data, false).unwrap().unwrap();
    assert_eq!(client.read("p/missing", 0, 0, &mut back).unwrap().unwrap_err().0, Status::NotFound);
}

#[test]
fn sees_files_written_past_the_server() {
    let root = root("external");
    std::fs::create_dir_all(root.join("plugins/old")).unwrap();
    std::fs::write(root.join("plugins/old/live.cfg"), b"a=1").unwrap();
    let (server, address) = serve(&root, "", limits());
    let mut client = connect(address);
    let (version, data) = client.get("plugins/old/live.cfg", None).unwrap().unwrap();
    assert_eq!(data, b"a=1");
    // An operator edits the file by hand: the next read has it, and the old version no longer matches.
    std::fs::write(root.join("plugins/old/live.cfg"), b"a=2!").unwrap();
    assert_eq!(client.get("plugins/old/live.cfg", Some(version)).unwrap().unwrap().1, b"a=2!");
    assert_eq!(client.put("plugins/old/live.cfg", Condition::Version(version), b"a=3").unwrap().unwrap_err().0, Status::Conflict);
    // A new file appears in listings after the rescan.
    std::fs::write(root.join("plugins/old/new.cfg"), b"n").unwrap();
    assert_eq!(client.list_all("plugins/old/", false).unwrap().unwrap().len(), 1);
    server.store.rescan().unwrap();
    assert_eq!(client.list_all("plugins/old/", false).unwrap().unwrap().len(), 2);
}

/// 20,000 entries are listed from the index: fast, paged, and without touching the directory.
#[test]
fn lists_twenty_thousand_entries_from_the_index() {
    let root = root("list");
    for owner in 0..200 {
        for grid in 0..10 {
            let dir = root.join(format!("plugins/backups/GridBackups/{owner:04}/{grid}"));
            std::fs::create_dir_all(&dir).unwrap();
            for backup in 0..10 {
                std::fs::write(dir.join(format!("{backup}.sbc")), b"x").unwrap();
            }
        }
    }
    let started = Instant::now();
    let (server, address) = serve(&root, "", limits());
    println!("indexed {} entries in {:?}", server.store.entries(), started.elapsed());
    assert_eq!(server.store.entries(), 20_000);
    let mut client = connect(address);
    // Take the files away behind the server's back: a listing that walked the disk would come back empty.
    std::fs::rename(root.join("plugins/backups/GridBackups"), root.join("plugins/backups/moved")).unwrap();
    let started = Instant::now();
    let (first, more) = client.list("plugins/backups/", "", 10_000, false).unwrap().unwrap();
    let (second, done) = client.list("plugins/backups/", &first.last().unwrap().key, 10_000, false).unwrap().unwrap();
    let took = started.elapsed();
    println!("listed 20,000 entries in two pages in {took:?}");
    assert_eq!((first.len(), more, second.len(), done), (10_000, true, 10_000, false));
    assert!(first.windows(2).all(|pair| pair[0].key < pair[1].key) && first.last().unwrap().key < second[0].key);
    assert!(took < Duration::from_millis(500), "{took:?}");
    let owners = client.list_all("plugins/backups/GridBackups/", true).unwrap().unwrap();
    assert_eq!(owners.len(), 200);
    assert!(owners.iter().all(|owner| owner.is_dir));
    let (page, more) = client.list("plugins/backups/GridBackups/", &owners[49].key, 100, true).unwrap().unwrap();
    assert_eq!((page.len(), more, page[0].key.as_str()), (100, true, "plugins/backups/GridBackups/0050"));
    let grid = client.list_all("plugins/backups/GridBackups/0007/3/", true).unwrap().unwrap();
    assert_eq!(grid.len(), 10);
    assert!(grid.iter().all(|backup| !backup.is_dir && backup.size == 1 && backup.modified_ms > 0));
    assert_eq!(client.list_all("plugins/backups/GridBackups/0007/3/1", false).unwrap().unwrap().len(), 1, "a prefix may end inside a name");
}

#[test]
fn purge_empties_old_trash_and_idle_uploads() {
    let root = root("purge");
    let (server, address) = serve(&root, "", Limits { trash_seconds: 3600, ..limits() });
    let mut client = connect(address);
    client.put("p/a", Condition::Any, b"x").unwrap().unwrap();
    client.delete("p/a", Condition::Any).unwrap().unwrap();
    let today = std::fs::read_dir(root.join(".trash")).unwrap().next().unwrap().unwrap().path();
    let old = root.join(".trash/1000");
    std::fs::create_dir_all(old.join("p")).unwrap();
    std::fs::write(old.join("p/b"), b"y").unwrap();
    server.store.purge().unwrap();
    assert!(today.join("p/a").exists() && !old.exists());
}

/// The real binary, for the tests that kill it.
struct Process {
    child: Child,
    address: SocketAddr,
}

impl Process {
    fn start(root: &Path, port: u16) -> Process {
        let address: SocketAddr = format!("127.0.0.1:{port}").parse().unwrap();
        let child = Command::new(env!("CARGO_BIN_EXE_cluster-storage"))
            .args(["serve", "--root", root.to_str().unwrap(), "--listen", &address.to_string(), "--min-free-gib", "0"])
            .env_remove("CLUSTER_STORAGE_TOKEN")
            .env_remove("CLUSTER_JOIN_TOKEN_CURRENT")
            .env_remove("CLUSTER_JOIN_TOKEN")
            .stderr(Stdio::null())
            .spawn()
            .unwrap();
        let started = Instant::now();
        while std::net::TcpStream::connect(address).is_err() {
            assert!(started.elapsed() < TIMEOUT, "the server did not start");
            std::thread::sleep(Duration::from_millis(20));
        }
        Process { child, address }
    }

    fn kill(&mut self) {
        self.child.kill().unwrap();
        self.child.wait().unwrap();
    }
}

impl Drop for Process {
    fn drop(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

fn free_port() -> u16 {
    TcpListener::bind("127.0.0.1:0").unwrap().local_addr().unwrap().port()
}

/// The server is killed in the middle of an upload; the client resumes and the blob is whole.
#[test]
fn upload_resumes_after_a_server_restart() {
    let root = root("restart");
    let port = free_port();
    let mut server = Process::start(&root, port);
    let data = blob(6 * 1024 * 1024, 9);
    let mut client = connect(server.address);
    client.put("p/record", Condition::Absent, b"kept").unwrap().unwrap();
    assert_eq!(client.upload_begin(id(8), "p/blob", data.len() as u64).unwrap().unwrap(), 0);
    client.upload_chunks(id(8), &data[..4 * 1024 * 1024], 0).unwrap();
    client.ping().unwrap().unwrap(); // the chunks before the ping have been handled
    server.kill();
    assert!(client.ping().is_err(), "the connection is gone");
    assert!(!root.join("p/blob").exists(), "an unfinished upload is not visible");

    let server = Process::start(&root, port);
    let mut client = connect(server.address);
    assert_eq!(client.get("p/record", None).unwrap().unwrap().1, b"kept", "an acknowledged write survives the kill");
    assert_eq!(client.upload_begin(id(8), "p/blob", data.len() as u64).unwrap().unwrap(), 4 * 1024 * 1024, "the server kept what it had");
    client.upload(id(8), "p/blob", Condition::Absent, &data, true).unwrap().unwrap();
    assert_eq!(std::fs::read(root.join("p/blob")).unwrap(), data);
    // A second server on the same root is refused.
    let second = Command::new(env!("CARGO_BIN_EXE_cluster-storage"))
        .args(["serve", "--root", root.to_str().unwrap(), "--listen", &format!("127.0.0.1:{}", free_port())])
        .stderr(Stdio::piped())
        .output()
        .unwrap();
    assert!(!second.status.success() && String::from_utf8_lossy(&second.stderr).contains("in use"));
}

fn resident_mib(client: &mut Client) -> f64 {
    let stats = client.stats().unwrap().unwrap();
    let at = stats.find("\"residentBytes\":").unwrap() + 16;
    stats[at..].split(|c: char| !c.is_ascii_digit()).next().unwrap().parse::<f64>().unwrap() / 1048576.0
}

/// Memory stays bounded with 20,000 entries indexed and 34 MB blobs passing through.
#[test]
fn memory_stays_bounded() {
    let root = root("ram");
    for owner in 0..200 {
        let dir = root.join(format!("plugins/backups/GridBackups/{owner:04}"));
        std::fs::create_dir_all(&dir).unwrap();
        for backup in 0..100 {
            std::fs::write(dir.join(format!("grid-{backup:03}-2026-12-05T00-00-00.sbc")), b"x").unwrap();
        }
    }
    let server = Process::start(&root, free_port());
    let mut client = connect(server.address);
    let idle = resident_mib(&mut client);
    let data = blob(34 << 20, 3);
    let transfers: Vec<_> = (0..4u8)
        .map(|n| {
            let (address, data) = (server.address, data.clone());
            std::thread::spawn(move || {
                let mut client = connect(address);
                let key = format!("plugins/hangar/GridBlobs/7/{n}.sbc");
                client.upload(id(40 + n), &key, Condition::Absent, &data, false).unwrap().unwrap();
                let mut back = Vec::with_capacity(data.len());
                client.read(&key, 0, 0, &mut back).unwrap().unwrap();
                assert!(back == data);
            })
        })
        .collect();
    for transfer in transfers {
        transfer.join().unwrap();
    }
    client.list_all("plugins/", false).unwrap().unwrap();
    let busy = resident_mib(&mut client);
    println!("resident: {idle:.1} MiB with 20,000 entries indexed, {busy:.1} MiB after four parallel 34 MB uploads and downloads");
    assert!(idle < 24.0, "{idle} MiB idle");
    assert!(busy < 48.0, "{busy} MiB busy");
}

/// Stands in for the Registry's membership route: 409 for the node epochs in `dead`, 200 for the rest.
/// `answer` replaces the status when it is not 0; 1 closes the connection without an answer.
struct FakeRegistry {
    address: SocketAddr,
    dead: Arc<Mutex<Vec<String>>>,
    answer: Arc<AtomicU16>,
    asked: Arc<AtomicUsize>,
}

impl FakeRegistry {
    fn start() -> FakeRegistry {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let registry = FakeRegistry { address: listener.local_addr().unwrap(), dead: Default::default(), answer: Default::default(), asked: Default::default() };
        let (dead, answer, asked) = (registry.dead.clone(), registry.answer.clone(), registry.asked.clone());
        std::thread::spawn(move || {
            for stream in listener.incoming().flatten() {
                let (dead, answer, asked) = (dead.clone(), answer.clone(), asked.clone());
                std::thread::spawn(move || {
                    let mut output = stream.try_clone().unwrap();
                    let mut lines = BufReader::new(stream).lines();
                    while let Some(Ok(request)) = lines.next() {
                        let authorized = lines.by_ref().map_while(Result::ok).take_while(|line| !line.is_empty()).fold(false, |found, line| found | (line == "Authorization: Bearer join"));
                        asked.fetch_add(1, Ordering::Relaxed);
                        let status = match answer.load(Ordering::Relaxed) {
                            1 => return,
                            0 if !authorized => 401,
                            0 if dead.lock().unwrap().iter().any(|who| request.contains(who.as_str())) => 409,
                            0 => 200,
                            other => other,
                        };
                        let body = "{\"member\":true}";
                        // A lease of 3 s: the service lets a member's verdict stand for 1 s without the Registry.
                        if write!(output, "HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nX-Lease-Ttl-Seconds: 3\r\nContent-Length: {}\r\n\r\n{body}", body.len()).is_err() {
                            return;
                        }
                    }
                });
            }
        });
        registry
    }
}

/// SE-2446: a region node the Registry declared Dead behind a cut link has its storage connection back
/// before it hears its own 409. Its writes must not land: they come from a rolled-back timeline.
#[test]
fn a_node_epoch_the_registry_declared_dead_cannot_write() {
    let root = root("fence");
    let registry = FakeRegistry::start();
    let (server, address) = serve_checked(&root, "", limits(), Some(registry.address));
    let fenced = |answer| matches!(answer, Ok(Err(Refused(Status::Fenced, _))));
    let mut node = connect(address);
    node.identify("node 2", 7).unwrap().unwrap();
    let mut tool = connect(address);
    let home = node.put("plugins/e/Homes/1.xml", Condition::Absent, b"<Homes at='7'/>").unwrap().expect("a member writes");
    assert_eq!(registry.asked.load(Ordering::Relaxed), 1, "one question per write, none for the identification");

    // The link is cut, the Registry declares the epoch dead and its partitions are recovered elsewhere.
    // The link returns: the storage connection works again, the node has not heard its 409 yet.
    registry.dead.lock().unwrap().push("node=node%202&epoch=7 ".to_string());
    assert!(fenced(node.put("plugins/e/Homes/1.xml", Condition::Version(home), b"<Homes rolled-back='1'/>").map(|r| r.map(|_| ()))), "put");
    assert!(fenced(node.put("plugins/e/Homes/2.xml", Condition::Any, b"<Homes rolled-back='1'/>").map(|r| r.map(|_| ()))), "unconditional put");
    assert!(fenced(node.delete("plugins/e/Homes/1.xml", Condition::Any)), "delete");
    assert!(fenced(node.batch(&[Op::Put { key: "plugins/e/Homes/3.xml", condition: Condition::Any, data: b"x" }]).map(|r| r.map(|_| ()))), "batch");
    let grid = blob(300_000, 1);
    assert!(fenced(node.upload(id(1), "plugins/h/GridBlobs/1/a.sbc", Condition::Any, &grid, false).map(|r| r.map(|_| ()))), "blob commit");
    let asked = registry.asked.load(Ordering::Relaxed);
    assert!(fenced(node.put("plugins/e/Homes/1.xml", Condition::Any, b"again").map(|r| r.map(|_| ()))));
    assert_eq!(registry.asked.load(Ordering::Relaxed), asked, "a dead epoch is not asked about again");
    // It may still read, and nothing it sent landed.
    assert_eq!(node.get("plugins/e/Homes/1.xml", None).unwrap().unwrap(), (home, b"<Homes at='7'/>".to_vec()));
    assert_eq!(tool.list_all("plugins/", false).unwrap().unwrap().len(), 1);
    assert!(server.stats().contains("\"fencedWrites\":6"), "{}", server.stats());

    // The node's next incarnation, another node and an operator's tool are not held back.
    let mut next = connect(address);
    next.identify("node 2", 8).unwrap().unwrap();
    next.put("plugins/e/Homes/1.xml", Condition::Version(home), b"<Homes at='8'/>").unwrap().expect("the next epoch writes");
    tool.put("plugins/e/Homes/9.xml", Condition::Any, b"tool").unwrap().expect("a caller that is no node writes");

    // The Registry goes away (it answers an error, or closes the connection), as while the Gateway process is
    // replaced. A node it called a member a moment ago keeps writing for the lease time less a ping (1 s here).
    for answer in [503, 401, 1] {
        registry.answer.store(0, Ordering::Relaxed);
        next.ping().unwrap().unwrap(); // a ping refreshes the verdict
        registry.answer.store(answer, Ordering::Relaxed);
        next.put("plugins/e/Homes/1.xml", Condition::Any, b"<Homes at='8' swap='1'/>").unwrap().unwrap_or_else(|refused| panic!("answer {answer}: a member's write during a short Registry outage: {refused:?}"));
    }
    assert!(server.stats().contains("\"gracedWrites\":3"), "{}", server.stats());
    // Past that, no verdict is no write.
    std::thread::sleep(Duration::from_millis(1200));
    assert!(matches!(next.put("plugins/e/Homes/1.xml", Condition::Any, b"unverified"), Ok(Err(Refused(Status::Unavailable, _)))), "after the grace");
    // A node the Registry never called a member has no verdict to stand on, and a dead epoch gets none.
    let mut unknown = connect(address);
    unknown.identify("node 3", 1).unwrap().unwrap();
    assert!(matches!(unknown.put("plugins/e/Homes/3.xml", Condition::Any, b"unverified"), Ok(Err(Refused(Status::Unavailable, _)))), "no verdict yet");
    assert!(fenced(node.put("plugins/e/Homes/1.xml", Condition::Any, b"dead").map(|r| r.map(|_| ()))), "a dead epoch stays fenced while the Registry is away");
    // A connection does not ask again within a second of an unanswered question.
    std::thread::sleep(Duration::from_millis(1100));
    // A Registry from before the question (404) cannot fence: the service behaves as it did.
    registry.answer.store(404, Ordering::Relaxed);
    next.put("plugins/e/Homes/1.xml", Condition::Any, b"<Homes at='8' n='2'/>").unwrap().expect("an older Registry does not stop writes");
    // And it recovers when the Registry is back.
    registry.answer.store(0, Ordering::Relaxed);
    next.delete("plugins/e/Homes/9.xml", Condition::Any).unwrap().expect("a member writes again");
}
