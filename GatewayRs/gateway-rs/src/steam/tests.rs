//! The Steam frontend against a fake Steam and a stand-in ClusterRegistry on a real relay socket.

use std::collections::VecDeque;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use serde_json::Value;
use socket2::{Domain, SockAddr, Socket, Type};

use super::*;
use crate::ipc::{self, SteamPlayer};

#[derive(Default)]
struct State {
    callbacks: Vec<SteamCallback>,
    incoming: VecDeque<(u64, u8, Vec<u8>)>,
    sent: Vec<(u64, u8, bool, Vec<u8>)>,
    accepted: Vec<u64>,
    /// Users whose P2P session is accepted and not closed: Steam delivers only their packets.
    open: HashSet<u64>,
    closed: Vec<u64>,
    /// A player's new connection is being set up.
    arriving: bool,
    auth_begun: Vec<(u64, Vec<u8>)>,
    auth_ended: Vec<u64>,
    groups: Vec<(u64, u64)>,
    nameable: HashSet<u64>,
    named: Vec<(u64, String)>,
    bots: Vec<i32>,
    queued: usize,
    inventory_data: Vec<Vec<u8>>,
    inventory_status: Option<steamworks_sys::EResult>,
    inventory_owner: Option<u64>,
    inventory_items: Vec<steamworks_sys::SteamItemDetails_t>,
    inventory_definitions: HashMap<i32, (String, String)>,
    inventory_destroyed: Vec<i32>,
    inventory_refused: bool,
    /// SE-2104: the fake GameServer logged on with a login token.
    token: bool,
}

#[derive(Clone, Default)]
struct Fake(Arc<Mutex<State>>);

impl Fake {
    fn with<R>(&self, f: impl FnOnce(&mut State) -> R) -> R {
        f(&mut self.0.lock().unwrap())
    }
}

impl SteamApi for Fake {
    fn inventory_start(&mut self, data: &[u8]) -> Option<i32> {
        self.with(|s| { s.inventory_data.push(data.to_vec()); (!s.inventory_refused).then_some(42) })
    }
    fn inventory_status(&self, _handle: i32) -> steamworks_sys::EResult {
        self.with(|s| s.inventory_status.unwrap_or(steamworks_sys::EResult::k_EResultPending))
    }
    fn inventory_owner(&self, _handle: i32, user: u64) -> bool {
        self.with(|s| s.inventory_owner == Some(user))
    }
    fn inventory_items(&self, _handle: i32) -> Option<Vec<steamworks_sys::SteamItemDetails_t>> {
        Some(self.with(|s| s.inventory_items.clone()))
    }
    fn inventory_definition(&self, definition: i32) -> Option<(String, String)> {
        self.with(|s| s.inventory_definitions.get(&definition).cloned())
    }
    fn inventory_destroy(&mut self, handle: i32) {
        self.with(|s| s.inventory_destroyed.push(handle));
    }
    fn callbacks(&mut self, out: &mut Vec<SteamCallback>) {
        out.append(&mut self.0.lock().unwrap().callbacks);
    }
    fn read(&mut self, channel: u8, buffer: &mut Vec<u8>) -> Option<(u64, usize)> {
        let mut state = self.0.lock().unwrap();
        // Steam keeps what a user sent until the session is accepted (AcceptP2PSessionWithUser).
        let index = state.incoming.iter().position(|(user, c, _)| *c == channel && state.open.contains(user))?;
        let (user, _, data) = state.incoming.remove(index).unwrap();
        if buffer.len() < data.len() {
            buffer.resize(data.len(), 0);
        }
        buffer[..data.len()].copy_from_slice(&data);
        Some((user, data.len()))
    }
    fn send(&mut self, user: u64, channel: u8, reliable: bool, data: &[u8]) -> bool {
        self.with(|s| s.sent.push((user, channel, reliable, data.to_vec())));
        true
    }
    fn accept(&mut self, user: u64) {
        self.with(|s| {
            s.accepted.push(user);
            s.open.insert(user);
        });
    }
    fn close(&mut self, user: u64) {
        self.with(|s| {
            s.closed.push(user);
            s.open.remove(&user);
        });
    }
    fn send_queue(&self, _user: u64) -> (usize, usize) {
        (self.0.lock().unwrap().queued, 0)
    }
    fn p2p_arriving(&self, _user: u64) -> bool {
        self.with(|s| s.arriving)
    }
    fn begin_auth(&mut self, user: u64, ticket: &[u8]) -> i32 {
        self.with(|s| s.auth_begun.push((user, ticket.to_vec())));
        0
    }
    fn end_auth(&mut self, user: u64) {
        self.with(|s| s.auth_ended.push(user));
    }
    fn request_group_status(&mut self, user: u64, group: u64) {
        self.with(|s| s.groups.push((user, group)));
    }
    fn update_user_data(&mut self, user: u64, name: &str) -> bool {
        self.with(|s| {
            let ok = s.nameable.contains(&user);
            if ok {
                s.named.push((user, name.to_owned()));
            }
            ok
        })
    }
    fn apply_settings(&mut self, _publish: &SteamPublish, bots: i32) {
        self.with(|s| s.bots.push(bots));
    }
    fn identity(&self) -> Identity {
        Identity { server_id: 90_000_000_000_000_001, logged_on: true, secure: true, public_ip: None }
    }
    fn token_logon(&self) -> bool {
        self.with(|s| s.token)
    }
}

/// ClusterRegistry's end of the relay socket.
struct Registry {
    peer: Socket,
    _listener: Socket,
    /// Kept alive: the IPC thread ends its connection when nobody takes its messages.
    _inbound: crossbeam_channel::Receiver<crate::ipc::Inbound>,
    dir: std::path::PathBuf,
}

impl Drop for Registry {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.dir);
    }
}

impl Registry {
    fn recv(&self) -> Option<(u16, u32, Value)> {
        let mut buffer = vec![std::mem::MaybeUninit::<u8>::uninit(); 256 * 1024];
        let read = self.peer.recv(&mut buffer).ok()?;
        let frame: Vec<u8> = buffer[..read].iter().map(|b| unsafe { b.assume_init() }).collect();
        let (ty, correlation, body) = ipc::decode(&frame)?;
        Some((ty, correlation, serde_json::from_slice(body).unwrap_or(Value::Null)))
    }

    /// The next message of type `ty` (heartbeats and others skipped), or None within 2 s.
    fn expect(&self, ty: u16) -> Option<(u32, Value)> {
        let deadline = Instant::now() + Duration::from_secs(2);
        while Instant::now() < deadline {
            match self.recv() {
                Some((t, correlation, body)) if t == ty => return Some((correlation, body)),
                _ => {}
            }
        }
        None
    }

    /// Everything of type `ty` that arrives within `wait`.
    fn drain(&self, ty: u16, wait: Duration) -> Vec<Value> {
        let deadline = Instant::now() + wait;
        let mut found = Vec::new();
        while Instant::now() < deadline {
            if let Some((t, _, body)) = self.recv()
                && t == ty
            {
                found.push(body);
            }
        }
        found
    }
}

fn setup(name: &str) -> (Registry, SteamWorker<Fake>, Mailbox<WorkerCmd>, Fake, Arc<Shared>) {
    setup_with_hold(name, Duration::from_secs(5))
}

fn setup_with_hold(name: &str, join_hold: Duration) -> (Registry, SteamWorker<Fake>, Mailbox<WorkerCmd>, Fake, Arc<Shared>) {
    setup_with_fake(name, join_hold, Fake::default())
}

fn setup_with_fake(name: &str, join_hold: Duration, fake: Fake) -> (Registry, SteamWorker<Fake>, Mailbox<WorkerCmd>, Fake, Arc<Shared>) {
    let dir = std::env::temp_dir().join(format!("steam-test-{name}-{}", std::process::id()));
    std::fs::create_dir_all(&dir).unwrap();
    let path = dir.join("gateway-relay.sock");
    let _ = std::fs::remove_file(&path);
    let listener = Socket::new(Domain::UNIX, Type::SEQPACKET, None).unwrap();
    listener.bind(&SockAddr::unix(&path).unwrap()).unwrap();
    listener.listen(1).unwrap();
    let (tx, inbound) = crossbeam_channel::unbounded();
    let sender = ipc::start(ipc::LinkOptions::local(path), "test".into(), tx);
    let (peer, _) = listener.accept().unwrap();
    peer.set_read_timeout(Some(Duration::from_millis(100))).unwrap();
    let registry = Registry { peer, _listener: listener, _inbound: inbound, dir };
    registry.expect(types::HELLO).unwrap();
    registry.peer.send(&ipc::encode(types::HELLO, 0, format!(r#"{{"version":{},"role":"registry","build":"t"}}"#, ipc::VERSION).as_bytes())).unwrap();
    let deadline = Instant::now() + Duration::from_secs(2);
    while !sender.connected() && Instant::now() < deadline {
        std::thread::sleep(Duration::from_millis(5));
    }
    let shared = Arc::new(Shared::new(sender));
    let (worker, mailbox) =
        SteamWorker::new(3, fake.clone(), shared.clone(), relay::Limits::default(), join_hold, "0.0.0.0:27016".into()).unwrap();
    let _ = shared.workers.set(vec![mailbox.clone(), mailbox.clone(), mailbox.clone(), mailbox.clone()]);
    (registry, worker, mailbox, fake, shared)
}

/// A channel-2 game frame without CRC: message id, then `tail`.
fn game(message_id: u8, tail: &[u8]) -> Vec<u8> {
    let mut frame = vec![0xCE, 0, 0, 0, 0, 0, 0, 1, message_id, 0];
    frame.extend_from_slice(tail);
    frame
}

const USER: u64 = 76_561_198_000_000_001;

/// Session request, join, accept: returns the relay session number.
fn join(registry: &Registry, worker: &mut SteamWorker<Fake>, mailbox: &Mailbox<WorkerCmd>, fake: &Fake, now: Instant) -> u64 {
    fake.with(|s| s.callbacks.push(SteamCallback::SessionRequest(USER)));
    worker.step(now);
    let (correlation, request) = registry.expect(types::JOIN_REQUEST).expect("JoinRequest");
    assert_eq!(request["service"], "Steam");
    assert_eq!(request["clientId"], USER);
    assert_eq!(request["remote"], format!("steam:{USER}"));
    assert_eq!(correlation & 0xFF, 3, "the correlation names the Steam worker");
    // CLIENT_CONNECTED arrives before C# has answered: it waits, in order.
    let accepted = fake.with(|s| s.accepted.len());
    fake.with(|s| s.incoming.push_back((USER, 2, game(14, b"ticket"))));
    worker.step(now);
    assert_eq!(fake.with(|s| s.accepted.len()), accepted, "P2P is accepted only on C#'s answer");
    mailbox.send(WorkerCmd::JoinAnswer { correlation, answer: JoinAnswer { decision: "accept".into(), reason: None } });
    worker.step(now);
    assert_eq!(fake.with(|s| s.accepted.len()), accepted + 1);
    worker.step(now);
    let (_, message) = registry.expect(types::CLIENT_MESSAGE).expect("the queued CLIENT_CONNECTED reaches C#");
    assert_eq!(message["messageId"], 14);
    request["session"].as_u64().unwrap()
}

#[test]
fn join_auth_and_verdicts() {
    let (registry, mut worker, mailbox, fake, shared) = setup("join");
    let now = Instant::now();
    let session = join(&registry, &mut worker, &mailbox, &fake, now);
    assert_eq!(shared.owner(USER), Some(Owner { worker: 3, session }));

    mailbox.send(WorkerCmd::SteamAuth(SteamAuth { op: "begin".into(), client_id: USER, ticket: Some(BASE64.encode(b"tkt")), group_id: 0 }));
    worker.step(now);
    assert_eq!(fake.with(|s| s.auth_begun.clone()), vec![(USER, b"tkt".to_vec())]);
    fake.with(|s| s.callbacks.push(SteamCallback::Ticket { user: USER, response: 0, owner: 42 }));
    worker.step(now);
    let (_, verdict) = registry.expect(types::STEAM_EVENT).unwrap();
    assert_eq!((verdict["kind"].as_str(), verdict["response"].as_i64(), verdict["owner"].as_u64()), (Some("ticket"), Some(0), Some(42)));

    // A ticket that does not decode is refused without asking Steam.
    mailbox.send(WorkerCmd::SteamAuth(SteamAuth { op: "begin".into(), client_id: USER, ticket: Some("!!".into()), group_id: 0 }));
    worker.step(now);
    let (_, rejected) = registry.expect(types::STEAM_EVENT).unwrap();
    assert_eq!(rejected["kind"], "ticketRejected");
    assert_eq!(fake.with(|s| s.auth_begun.len()), 1);

    mailbox.send(WorkerCmd::SteamAuth(SteamAuth { op: "group".into(), client_id: USER, ticket: None, group_id: 99 }));
    worker.step(now);
    assert_eq!(fake.with(|s| s.groups.clone()), vec![(USER, 99)]);
    fake.with(|s| s.callbacks.push(SteamCallback::Group { user: USER, member: true }));
    worker.step(now);
    let (_, group) = registry.expect(types::STEAM_EVENT).unwrap();
    assert_eq!((group["kind"].as_str(), group["member"].as_bool()), (Some("group"), Some(true)));

    // Sequenced state also stays off the reliable channel.
    mailbox.send(WorkerCmd::ClientSend { client_id: USER, session, channel: 2, delivery: 4, payload: vec![1] });
    mailbox.send(WorkerCmd::ClientSend { client_id: USER, session, channel: 0, delivery: 2, payload: vec![2] });
    mailbox.send(WorkerCmd::ClientSend { client_id: USER, session, channel: 2, delivery: 1, payload: vec![4] });
    mailbox.send(WorkerCmd::ClientSend { client_id: USER, session: session + 1, channel: 0, delivery: 2, payload: vec![3] });
    worker.step(now);
    let sent = fake.with(|s| s.sent.clone());
    assert_eq!(sent, vec![(USER, 2, false, vec![1]), (USER, 0, true, vec![2]), (USER, 2, false, vec![4])], "a stale session's send is dropped");
}

#[test]
fn close_keeps_the_rejoin_grace_then_ends_the_session() {
    let (registry, mut worker, mailbox, fake, shared) = setup("grace");
    let t0 = Instant::now();
    let session = join(&registry, &mut worker, &mailbox, &fake, t0);
    mailbox.send(WorkerCmd::Disconnect { client_id: USER, session, reason: "gateway".into() });
    worker.step(t0);
    let (_, event) = registry.expect(types::CLIENT_EVENT).unwrap();
    assert_eq!((event["event"].as_str(), event["detail"].as_str()), (Some("disconnected"), Some("steam-session-closed")));
    assert_eq!(shared.owner(USER), None);
    assert_eq!(fake.with(|s| s.auth_ended.clone()), vec![USER], "the auth session ends at once");
    assert!(fake.with(|s| s.closed.is_empty()), "P2P stays open for the rejoin");

    // The player comes straight back: traffic in the open session is a new join.
    let t1 = t0 + Duration::from_secs(10);
    fake.with(|s| s.incoming.push_back((USER, 2, game(14, b"again"))));
    worker.step(t1);
    let (correlation, request) = registry.expect(types::JOIN_REQUEST).expect("rejoin asks C#");
    assert_ne!(request["session"].as_u64(), Some(session));
    mailbox.send(WorkerCmd::JoinAnswer { correlation, answer: JoinAnswer { decision: "accept".into(), reason: None } });
    worker.step(t1);
    registry.expect(types::CLIENT_MESSAGE).expect("the rejoin's CLIENT_CONNECTED");
    let session = request["session"].as_u64().unwrap();

    // This time nobody comes back: 30 s after the detach, Steam closes the session.
    mailbox.send(WorkerCmd::Disconnect { client_id: USER, session, reason: "gateway".into() });
    let t2 = t1 + Duration::from_secs(1);
    worker.step(t2);
    worker.step(t2 + Duration::from_secs(29));
    assert!(fake.with(|s| s.closed.is_empty()));
    worker.step(t2 + Duration::from_secs(31));
    assert_eq!(fake.with(|s| s.closed.clone()), vec![USER]);
}

/// SE-3394: the failure Steam reports for the old session falls into the setup of the restarted game's connection.
#[test]
fn a_late_failure_of_the_old_session_leaves_the_rejoin_alone() {
    let (registry, mut worker, mailbox, fake, _shared) = setup("late-failure");
    let t0 = Instant::now();
    let session = join(&registry, &mut worker, &mailbox, &fake, t0);
    mailbox.send(WorkerCmd::Disconnect { client_id: USER, session, reason: "gateway".into() });
    worker.step(t0);
    registry.expect(types::CLIENT_EVENT).unwrap();
    let t1 = t0 + Duration::from_secs(15);
    fake.with(|s| s.callbacks.push(SteamCallback::ConnectFail { user: USER, error: 4 }));
    worker.step(t1);
    assert!(fake.with(|s| s.closed.is_empty()), "the connection that is being set up stays");
    fake.with(|s| s.incoming.push_back((USER, 2, game(14, b"again"))));
    worker.step(t1 + Duration::from_secs(2));
    registry.expect(types::JOIN_REQUEST).expect("the rejoin's login arrives");
}

/// SE-3394: the end of the rejoin grace waits for a connection that is being set up, but not forever.
#[test]
fn the_rejoin_grace_waits_for_a_player_who_is_connecting() {
    let (registry, mut worker, mailbox, fake, _shared) = setup("arriving");
    let t0 = Instant::now();
    join(&registry, &mut worker, &mailbox, &fake, t0);
    fake.with(|s| s.callbacks.push(SteamCallback::ConnectFail { user: USER, error: 4 }));
    worker.step(t0);
    fake.with(|s| s.arriving = true);
    worker.step(t0 + Duration::from_secs(31));
    worker.step(t0 + Duration::from_secs(59));
    assert!(fake.with(|s| s.closed.is_empty()));
    worker.step(t0 + Duration::from_secs(61));
    assert_eq!(fake.with(|s| s.closed.clone()), vec![USER]);
}

/// Every JOIN_REQUEST, CLIENT_EVENT and CLIENT_MESSAGE within `wait`, as (type, body), in order.
fn session_messages(registry: &Registry, wait: Duration) -> Vec<(u16, u32, Value)> {
    let deadline = Instant::now() + wait;
    let mut found = Vec::new();
    while Instant::now() < deadline {
        found.extend(registry.recv().filter(|(ty, ..)| [types::JOIN_REQUEST, types::CLIENT_EVENT, types::CLIENT_MESSAGE].contains(ty)));
    }
    found
}

/// SE-3167: a player whose leave got lost joins again on the open Steam session. The old relay session ends and the login
/// opens a new one, once per login. A copy of the login that is being answered changes nothing.
#[test]
fn a_second_login_on_an_open_session_starts_a_new_one() {
    let (registry, mut worker, mailbox, fake, shared) = setup("second-login");
    let mut now = Instant::now();
    let mut session = join(&registry, &mut worker, &mailbox, &fake, now);
    let mut last = b"ticket".to_vec();
    for gap in [100, 1000, 5000] {
        now += Duration::from_millis(gap);
        fake.with(|s| s.incoming.push_back((USER, 2, game(14, &last))));
        worker.step(now);
        assert_eq!(session_messages(&registry, Duration::from_millis(150)), vec![], "a copy after {gap} ms");
        assert_eq!(shared.owner(USER).unwrap().session, session);

        // What the old session's node sent waits for the worker while the client logs in again.
        let late = shared.downlink.enqueue(&shared, USER, 1, Packet { channel: 2, delivery: Delivery::ReliableOrdered, payload: game(7, b"old") }, relay::Which::Server);
        now += Duration::from_millis(gap);
        last = format!("ticket after {gap}").into_bytes();
        fake.with(|s| s.incoming.push_back((USER, 2, game(14, &last))));
        worker.step(now);
        let messages = session_messages(&registry, Duration::from_millis(150));
        let [(types::CLIENT_EVENT, _, ended), (types::JOIN_REQUEST, correlation, request)] = &messages[..] else { panic!("{messages:?}") };
        assert_eq!((ended["event"].as_str(), ended["session"].as_u64()), (Some("disconnected"), Some(session)));
        assert_ne!(request["session"].as_u64(), Some(session));
        session = request["session"].as_u64().unwrap();
        mailbox.send(WorkerCmd::JoinAnswer { correlation: *correlation, answer: JoinAnswer { decision: "accept".into(), reason: None } });
        worker.step(now);
        fake.with(|s| s.sent.clear());
        mailbox.send(WorkerCmd::FromNode(late.unwrap()));
        worker.step(now);
        assert_eq!(fake.with(|s| s.sent.clone()), vec![], "nothing of the old session reaches the new one");
        let messages = session_messages(&registry, Duration::from_millis(150));
        let [(types::CLIENT_MESSAGE, _, login)] = &messages[..] else { panic!("{messages:?}") };
        assert_eq!((login["session"].as_u64(), login["packet"].as_str()), (Some(session), Some(BASE64.encode(game(14, &last)).as_str())));
        assert!(fake.with(|s| s.closed.is_empty()), "the P2P session stays open");
    }
    // It was never detached: no rejoin grace runs out.
    worker.step(now + Duration::from_secs(31));
    assert!(fake.with(|s| s.closed.is_empty()));
}

/// SE-3167: logins that arrive before C# has answered: the last one counts, without another ask.
#[test]
fn only_the_last_login_before_the_answer_reaches_the_node() {
    let (registry, mut worker, mailbox, fake, _shared) = setup_with_hold("logins-while-asked", Duration::from_secs(30));
    let t0 = Instant::now();
    let session = join(&registry, &mut worker, &mailbox, &fake, t0);
    mailbox.send(WorkerCmd::Disconnect { client_id: USER, session, reason: "gateway".into() });
    worker.step(t0);
    registry.expect(types::CLIENT_EVENT).unwrap();
    for at in [0, 100, 1100, 6100] {
        fake.with(|s| s.incoming.push_back((USER, 2, game(14, format!("at {at}").as_bytes()))));
        fake.with(|s| s.incoming.push_back((USER, 2, game(8, format!("at {at}").as_bytes()))));
        worker.step(t0 + Duration::from_millis(at));
    }
    let (correlation, _) = registry.expect(types::JOIN_REQUEST).unwrap();
    mailbox.send(WorkerCmd::JoinAnswer { correlation, answer: JoinAnswer { decision: "accept".into(), reason: None } });
    worker.step(t0 + Duration::from_millis(6200));
    let messages = session_messages(&registry, Duration::from_millis(150));
    let packets: Vec<_> = messages.iter().map(|(ty, _, body)| (*ty, body["packet"].as_str().unwrap_or("").to_owned())).collect();
    let expected = [14, 8].map(|id| (types::CLIENT_MESSAGE, BASE64.encode(game(id, b"at 6100"))));
    assert_eq!(packets, expected);
}

/// SE-3167: a client whose reliable traffic is stuck gets a closed session at its second login, which its game answers with
/// a new join.
#[test]
fn a_second_login_on_a_stuck_session_closes_it() {
    let (registry, mut worker, mailbox, fake, _shared) = setup("second-login-stuck");
    let now = Instant::now();
    join(&registry, &mut worker, &mailbox, &fake, now);
    worker.clients.get_mut(&USER).unwrap().queued.failed = true;
    worker.client_packet(USER, 2, game(14, b"again"), now);
    assert_eq!(fake.with(|s| s.closed.clone()), vec![USER]);
    let messages = session_messages(&registry, Duration::from_millis(150));
    assert_eq!(messages.iter().map(|(ty, ..)| *ty).collect::<Vec<_>>(), vec![types::CLIENT_EVENT], "{messages:?}");
}

/// SE-3167: the client offers its new stabilizer link as soon as it hears the server, so before its login, or before C#
/// answers that. From the HelloAck on it wraps what it sends, so the link has to outlive the old session.
#[test]
fn a_second_login_keeps_the_link_the_client_just_offered() {
    use stabilizer::wire::MAGIC;
    for offered in ["before the login", "before the login, which comes wrapped", "before the answer"] {
        let (registry, mut worker, mailbox, fake, shared) = setup("second-login-link");
        shared.stabilizer.store(true, std::sync::atomic::Ordering::Relaxed);
        let now = Instant::now();
        join(&registry, &mut worker, &mailbox, &fake, now);
        let mut unused = Vec::new();
        let mut offer = |worker: &mut SteamWorker<Fake>, earlier: usize| {
            let mut plugin = stabilizer::Engine::new(false);
            plugin.server_peer = 1;
            // Each link has a nonce of its own.
            for _ in 0..earlier {
                plugin.on_game_packet(1, 0.0);
                plugin.close(1);
            }
            plugin.on_game_packet(1, 0.0);
            plugin.tick(0.0, &mut PluginTx { fake: &fake, game: &mut unused });
            worker.step(now);
            let (_, channel, _, ack) = fake.with(|s| s.sent.pop()).expect("HelloAck");
            plugin.on_packet(1, &ack, channel, 1.0, &mut PluginTx { fake: &fake, game: &mut unused });
            plugin
        };
        // The link the client left behind, used.
        let mut old = offer(&mut worker, 0);
        assert!(old.try_send(1, &game(9, b"steer"), true, 2, 2.0, &mut PluginTx { fake: &fake, game: &mut Vec::new() }));
        worker.step(now);
        assert!(worker.stabilizer.engine.session(USER).unwrap().stats().data_received > 0);

        let mut plugin = (offered != "before the answer").then(|| offer(&mut worker, 1));
        if offered.ends_with("wrapped") {
            assert!(plugin.as_mut().unwrap().try_send(1, &game(14, b"again"), false, 2, 2.0, &mut PluginTx { fake: &fake, game: &mut Vec::new() }));
        } else {
            fake.with(|s| s.incoming.push_back((USER, 2, game(14, b"again"))));
        }
        worker.step(now);
        let (correlation, _) = registry.expect(types::JOIN_REQUEST).expect("the second login asks C#");
        if offered == "before the answer" {
            assert!(worker.stabilizer.engine.session(USER).is_none(), "the link of the old session went with it");
        }
        let mut plugin = plugin.unwrap_or_else(|| offer(&mut worker, 1));
        mailbox.send(WorkerCmd::JoinAnswer { correlation, answer: JoinAnswer { decision: "accept".into(), reason: None } });
        worker.step(now);
        assert_eq!(registry.expect(types::CLIENT_MESSAGE).unwrap().1["messageId"], 14);
        assert!(plugin.try_send(1, &game(8, b"ready"), false, 2, 3.0, &mut PluginTx { fake: &fake, game: &mut Vec::new() }));
        assert_eq!(fake.with(|s| s.incoming.back().map(|(_, _, data)| data[0])), Some(MAGIC));
        worker.step(now);
        assert_eq!(registry.expect(types::CLIENT_MESSAGE).expect(offered).1["messageId"], 8, "{offered}");
    }
}

#[test]
fn boot_closes_the_session_and_refuses_the_client_for_the_block() {
    let (registry, mut worker, mailbox, fake, shared) = setup("boot");
    let t0 = Instant::now();
    let session = join(&registry, &mut worker, &mailbox, &fake, t0);
    mailbox.send(WorkerCmd::Boot { client_id: USER, session, block: Duration::from_secs(10) });
    worker.step(t0);
    let (_, event) = registry.expect(types::CLIENT_EVENT).unwrap();
    assert_eq!((event["event"].as_str(), event["detail"].as_str()), (Some("disconnected"), Some("steam-booted")));
    assert_eq!(shared.owner(USER), None);
    assert_eq!(fake.with(|s| s.closed.clone()), vec![USER], "P2P closes at once, no rejoin grace");

    // The client still plays the ended session: its requests and packets are refused, so its Steam
    // reports the connection failed (vanilla's host-left path).
    let t1 = t0 + Duration::from_secs(5);
    fake.with(|s| s.callbacks.push(SteamCallback::SessionRequest(USER)));
    fake.with(|s| s.open.insert(USER));
    fake.with(|s| s.incoming.push_back((USER, 2, game(14, b"stale"))));
    worker.step(t1);
    assert!(registry.expect(types::JOIN_REQUEST).is_none(), "no join while booted");
    assert_eq!(fake.with(|s| s.closed.clone()), vec![USER, USER], "the request is refused");
    assert!(fake.with(|s| s.accepted.len()) == 1);

    // After the block the reconnector's join is a normal one.
    let t2 = t0 + Duration::from_secs(11);
    fake.with(|s| s.open.remove(&USER));
    fake.with(|s| s.callbacks.push(SteamCallback::SessionRequest(USER)));
    worker.step(t2);
    registry.expect(types::JOIN_REQUEST).expect("a join after the block asks C#");
}

#[test]
fn refused_failed_silent_and_ipc_loss() {
    let (registry, mut worker, mailbox, fake, _shared) = setup("ends");
    let now = Instant::now();
    // C# refuses: P2P is closed and nothing was accepted.
    fake.with(|s| s.callbacks.push(SteamCallback::SessionRequest(USER)));
    worker.step(now);
    let (correlation, _) = registry.expect(types::JOIN_REQUEST).unwrap();
    mailbox.send(WorkerCmd::JoinAnswer { correlation, answer: JoinAnswer { decision: "reject".into(), reason: Some("closed".into()) } });
    worker.step(now);
    assert!(fake.with(|s| s.accepted.is_empty()));
    assert_eq!(fake.with(|s| s.closed.clone()), vec![USER]);

    // Steam reports the P2P session failed: C# hears `disconnected`.
    let session = join(&registry, &mut worker, &mailbox, &fake, now);
    fake.with(|s| s.callbacks.push(SteamCallback::ConnectFail { user: USER, error: 4 }));
    worker.step(now);
    let (_, event) = registry.expect(types::CLIENT_EVENT).unwrap();
    assert_eq!(event["session"].as_u64(), Some(session));
    assert_eq!(event["detail"], "steam-session-failed: k_EP2PSessionErrorTimeout");

    // 180 s without traffic: `silent` (C# then force-reconnects).
    let t1 = now + Duration::from_secs(1);
    let session = join(&registry, &mut worker, &mailbox, &fake, t1);
    // (backlogExpired is reported meanwhile: CLIENT_CONNECTED waits in the backlog with no link.)
    let silent = |events: Vec<Value>| events.into_iter().filter(|e| e["event"] == "silent").count();
    worker.step(t1 + Duration::from_secs(179));
    assert_eq!(silent(registry.drain(types::CLIENT_EVENT, Duration::from_millis(200))), 0);
    worker.step(t1 + Duration::from_secs(181));
    assert_eq!(silent(registry.drain(types::CLIENT_EVENT, Duration::from_millis(200))), 1);

    // ClusterRegistry lost: the reconnect control message, then the session ends.
    fake.with(|s| s.sent.clear());
    mailbox.send(WorkerCmd::IpcLost);
    let t2 = t1 + Duration::from_secs(182);
    worker.step(t2);
    let control = fake.with(|s| s.sent.clone());
    assert_eq!(control.len(), 1);
    assert_eq!((control[0].1, control[0].2, &control[0].3[..2]), (0, true, &[1u8, 0][..]));
    worker.step(t2 + Duration::from_millis(200));
    let gone: Vec<Value> = registry.drain(types::CLIENT_EVENT, Duration::from_millis(200)).into_iter().filter(|e| e["event"] == "disconnected").collect();
    assert_eq!(gone.len(), 1);
    assert_eq!(gone[0]["session"].as_u64(), Some(session));
}

#[test]
fn publish_names_players_and_counts_the_rest_as_bots() {
    let (_registry, mut worker, mailbox, fake, _shared) = setup("publish");
    fake.with(|s| s.nameable.insert(1));
    let publish = SteamPublish {
        server_name: "Cluster".into(),
        map_name: "Earth".into(),
        max_players: 16,
        password_protected: false,
        tags: "t".into(),
        mod_count: 2,
        mods_total_size: 1714928497,
        rules: vec![],
        players: vec![SteamPlayer { user_id: 1, name: "steam".into() }, SteamPlayer { user_id: 2, name: "direct".into() }],
    };
    mailbox.send(WorkerCmd::SteamPublish(Box::new(publish)));
    let now = Instant::now();
    worker.step(now);
    assert_eq!(fake.with(|s| s.named.clone()), vec![(1, "steam".into())]);
    assert_eq!(fake.with(|s| s.bots.clone()), vec![1]);
    // Re-pushed every 5 s, not every pass.
    worker.step(now + Duration::from_secs(1));
    assert_eq!(fake.with(|s| s.bots.len()), 1);
    worker.step(now + Duration::from_secs(6));
    assert_eq!(fake.with(|s| s.bots.len()), 2);
    assert_eq!(fake.with(|s| s.named.len()), 2);
}

/// T-0314: C# accepts a held join's older re-ask late and refuses the newer one as a second join;
/// the accept must not be dropped (C# would keep a session nobody backs and refuse the player).
#[test]
fn a_late_accept_of_a_superseded_ask_admits_the_client() {
    let (registry, mut worker, mailbox, fake, shared) = setup("late-accept");
    let t0 = Instant::now();
    fake.with(|s| s.callbacks.push(SteamCallback::SessionRequest(USER)));
    worker.step(t0);
    let (first, request) = registry.expect(types::JOIN_REQUEST).unwrap();
    let session = request["session"].as_u64().unwrap();
    mailbox.send(WorkerCmd::JoinAnswer { correlation: first, answer: JoinAnswer { decision: "hold".into(), reason: None } });
    worker.step(t0);
    worker.step(t0 + Duration::from_secs(1));
    let (late, _) = registry.expect(types::JOIN_REQUEST).expect("re-ask");
    worker.step(t0 + Duration::from_secs(2));
    let (newer, request) = registry.expect(types::JOIN_REQUEST).expect("re-ask of the unanswered re-ask");
    assert_eq!(request["session"].as_u64(), Some(session));
    assert_ne!(late, newer);
    mailbox.send(WorkerCmd::JoinAnswer { correlation: late, answer: JoinAnswer { decision: "accept".into(), reason: None } });
    mailbox.send(WorkerCmd::JoinAnswer { correlation: newer, answer: JoinAnswer { decision: "reject".into(), reason: None } });
    worker.step(t0 + Duration::from_secs(2));
    assert_eq!(fake.with(|s| s.accepted.clone()), vec![USER]);
    assert!(fake.with(|s| s.closed.is_empty()), "the stale refusal closed the admitted session");
    assert_eq!(shared.owner(USER), Some(Owner { worker: 3, session }));
}

/// T-0314: an accept after the hold limit refused the join releases the C# session it made.
#[test]
fn a_late_accept_after_the_join_was_refused_releases_the_registry_session() {
    let (registry, mut worker, mailbox, fake, _shared) = setup("refused-accept");
    let t0 = Instant::now();
    fake.with(|s| s.callbacks.push(SteamCallback::SessionRequest(USER)));
    worker.step(t0);
    let (first, request) = registry.expect(types::JOIN_REQUEST).unwrap();
    let session = request["session"].as_u64().unwrap();
    mailbox.send(WorkerCmd::JoinAnswer { correlation: first, answer: JoinAnswer { decision: "hold".into(), reason: None } });
    worker.step(t0);
    worker.step(t0 + Duration::from_secs(1));
    let (late, _) = registry.expect(types::JOIN_REQUEST).expect("re-ask");
    worker.step(t0 + Duration::from_secs(6));
    assert_eq!(fake.with(|s| s.closed.clone()), vec![USER], "the 5 s hold limit refused the join");
    mailbox.send(WorkerCmd::JoinAnswer { correlation: late, answer: JoinAnswer { decision: "accept".into(), reason: None } });
    worker.step(t0 + Duration::from_secs(6));
    let released: Vec<Value> = registry.drain(types::CLIENT_EVENT, Duration::from_millis(300)).into_iter().filter(|e| e["event"] == "disconnected").collect();
    assert_eq!(released.len(), 1, "the late accept's C# session is released");
    assert_eq!(released[0]["session"].as_u64(), Some(session));
    assert!(fake.with(|s| s.open.is_empty()), "no P2P session is left open");
}

/// T-0365: a held join's login must reach C# with the accept. Steam hands over nothing a client
/// sent before the P2P session is accepted, and the client's attempt fails by itself after about
/// 20 s without an accept (vanilla sends CLIENT_CONNECTED once per attempt), so the session is
/// accepted at the first hold and the login waits here. Live 2026-10-01 22:18:47: held 41 s, the
/// session C# then made never presented a login and was force-reconnected 5 s later.
#[test]
fn a_held_join_keeps_the_login_for_the_accept() {
    let (registry, mut worker, mailbox, fake, shared) = setup_with_hold("held-login", Duration::from_secs(120));
    let t0 = Instant::now();
    let hold = || JoinAnswer { decision: "hold".into(), reason: Some("character unit is recovering".into()) };
    fake.with(|s| {
        s.callbacks.push(SteamCallback::SessionRequest(USER));
        s.incoming.push_back((USER, 2, game(14, b"ticket")));
        s.incoming.push_back((USER, 2, game(9, b"old input")));
        s.incoming.push_back((USER, 0, vec![1, 2, 3]));
    });
    worker.step(t0);
    let (mut correlation, request) = registry.expect(types::JOIN_REQUEST).unwrap();
    let session = request["session"].as_u64().unwrap();
    assert_eq!((request["login"].as_bool(), request["waitedMs"].as_u64()), (Some(false), Some(0)));
    // Held for 25 s, re-asked every second.
    for second in 0..25u64 {
        let now = t0 + Duration::from_secs(second);
        mailbox.send(WorkerCmd::JoinAnswer { correlation, answer: hold() });
        worker.step(now);
        if second == 20 {
            // The client's P2P attempt times out: what Steam still held for an unaccepted session is gone.
            fake.with(|s| {
                let open = s.open.clone();
                s.incoming.retain(|(user, ..)| open.contains(user));
            });
        }
        worker.step(now + Duration::from_secs(1));
        let (again, request) = registry.expect(types::JOIN_REQUEST).expect("re-ask");
        assert_eq!(worker.pending[&again].packets.len(), 2, "ticket and channel-0 control wait for admission");
        assert_eq!(request["session"].as_u64(), Some(session));
        // SE-3197: C# ends the player's session on another relay only for a login.
        assert_eq!((request["login"].as_bool(), request["waitedMs"].as_u64()), (Some(true), Some(1000 * (second + 1))));
        correlation = again;
    }
    assert!(registry.drain(types::CLIENT_MESSAGE, Duration::from_millis(200)).is_empty(), "nothing reaches C# before it accepts");
    let accepted = t0 + Duration::from_secs(26);
    mailbox.send(WorkerCmd::JoinAnswer { correlation, answer: JoinAnswer { decision: "accept".into(), reason: None } });
    worker.step(accepted);
    worker.step(accepted);
    let (_, message) = registry.expect(types::CLIENT_MESSAGE).expect("the held join's CLIENT_CONNECTED reaches C# with the accept");
    assert_eq!((message["messageId"].as_u64(), message["session"].as_u64()), (Some(14), Some(session)));
    assert_eq!(fake.with(|s| s.accepted.clone()), vec![USER], "accepted once, at the first hold");
    assert!(fake.with(|s| s.closed.is_empty()));
    assert_eq!(shared.owner(USER), Some(Owner { worker: 3, session }));
}

/// T-0365: a hold that runs out closes the P2P session it accepted, and what the client sent is dropped.
#[test]
fn a_held_join_that_runs_out_closes_the_accepted_session() {
    let (registry, mut worker, mailbox, fake, shared) = setup("held-out");
    let t0 = Instant::now();
    fake.with(|s| {
        s.callbacks.push(SteamCallback::SessionRequest(USER));
        s.incoming.push_back((USER, 2, game(14, b"ticket")));
    });
    worker.step(t0);
    let (correlation, _) = registry.expect(types::JOIN_REQUEST).unwrap();
    mailbox.send(WorkerCmd::JoinAnswer { correlation, answer: JoinAnswer { decision: "hold".into(), reason: None } });
    worker.step(t0);
    assert_eq!(fake.with(|s| s.accepted.clone()), vec![USER]);
    worker.step(t0 + Duration::from_secs(6));
    assert_eq!(fake.with(|s| s.closed.clone()), vec![USER], "the 5 s hold limit refused the join");
    assert!(registry.drain(types::CLIENT_MESSAGE, Duration::from_millis(200)).is_empty());
    assert_eq!(shared.owner(USER), None);
}


fn inventory_item(definition: i32, quantity: u16, flags: u16) -> steamworks_sys::SteamItemDetails_t {
    steamworks_sys::SteamItemDetails_t { m_itemId: definition as u64, m_iDefinition: definition, m_unQuantity: quantity, m_unFlags: flags }
}

fn request(session: u64, correlation: u32) -> WorkerCmd {
    WorkerCmd::SteamSkins { correlation, request: ipc::SteamSkins { client_id: USER, session, data: BASE64.encode(b"signed inventory") } }
}

#[test]
fn skins_wait_for_steam_and_definitions_then_answer_owned_armor_and_blocks() {
    let (registry, mut worker, mailbox, fake, _) = setup("skins-success");
    let now = Instant::now();
    let session = join(&registry, &mut worker, &mailbox, &fake, now);
    mailbox.send(request(session, 91));
    worker.step(now);
    assert_eq!(fake.with(|s| s.inventory_data.clone()), vec![b"signed inventory".to_vec()]);
    assert_eq!(worker.skin_checks.len(), 1);
    fake.with(|s| {
        s.inventory_status = Some(steamworks_sys::EResult::k_EResultOK);
        s.inventory_owner = Some(USER);
        s.inventory_items = vec![inventory_item(1, 1, 0), inventory_item(2, 1, 0), inventory_item(3, 1, 0),
            inventory_item(1, 1, 0), inventory_item(4, 0, 0), inventory_item(5, 1, 256), inventory_item(6, 1, 512)];
    });
    worker.step(now + Duration::from_millis(1));
    assert_eq!(worker.skin_checks.len(), 1, "definitions must arrive before an empty answer can be trusted");
    fake.with(|s| {
        s.inventory_definitions.insert(1, ("Armor".into(), "Battered_Armor".into()));
        s.inventory_definitions.insert(2, ("Block".into(), "Test_Block".into()));
        s.inventory_definitions.insert(3, ("Helmet".into(), "Not_Armor".into()));
    });
    worker.step(now + Duration::from_millis(2));
    let (correlation, answer) = registry.expect(types::STEAM_SKINS).unwrap();
    assert_eq!(correlation, 91);
    assert_eq!(answer["skins"], json!(["Battered_Armor", "Test_Block"]));
    assert!(worker.skin_checks.is_empty());
    assert_eq!(fake.with(|s| s.inventory_destroyed.clone()), vec![42]);
}

#[test]
fn skins_refuse_invalid_expired_and_other_players_results() {
    for (name, status, owner, refused) in [
        ("invalid", steamworks_sys::EResult::k_EResultFail, USER, false),
        ("expired", steamworks_sys::EResult::k_EResultExpired, USER, false),
        ("other-owner", steamworks_sys::EResult::k_EResultOK, USER + 1, false),
        ("deserialize-refused", steamworks_sys::EResult::k_EResultOK, USER, true),
    ] {
        let (registry, mut worker, mailbox, fake, _) = setup(name);
        let now = Instant::now();
        let session = join(&registry, &mut worker, &mailbox, &fake, now);
        fake.with(|s| { s.inventory_status = Some(status); s.inventory_owner = Some(owner); s.inventory_refused = refused; });
        mailbox.send(request(session, 92));
        worker.step(now);
        let (correlation, answer) = registry.expect(types::STEAM_SKINS).unwrap();
        assert_eq!(correlation, 92);
        assert!(answer["skins"].is_null(), "{name}");
        assert_eq!(fake.with(|s| s.inventory_destroyed.len()), usize::from(!refused));
    }
}

#[test]
fn skins_bound_work_and_release_results_on_timeout_disconnect_and_ipc_loss() {
    for mode in ["timeout", "disconnect", "ipc-loss"] {
        let (registry, mut worker, mailbox, fake, _) = setup(&format!("skins-{mode}"));
        let now = Instant::now();
        let session = join(&registry, &mut worker, &mailbox, &fake, now);
        mailbox.send(request(session + 1, 93));
        worker.step(now);
        assert!(registry.expect(types::STEAM_SKINS).unwrap().1["skins"].is_null());
        assert!(fake.with(|s| s.inventory_data.is_empty()), "a stale session must not reach Steam");
        mailbox.send(request(session, 94));
        mailbox.send(request(session, 95));
        worker.step(now);
        assert_eq!(registry.expect(types::STEAM_SKINS).unwrap().0, 95, "one active check per client");
        assert_eq!(fake.with(|s| s.inventory_data.len()), 1);
        match mode {
            "timeout" => worker.step(now + Duration::from_secs(5)),
            "disconnect" => worker.drop_client(USER, "test".into()),
            _ => { mailbox.send(WorkerCmd::IpcLost); worker.step(now); },
        }
        assert!(worker.skin_checks.is_empty());
        assert_eq!(fake.with(|s| s.inventory_destroyed.clone()), vec![42]);
        if mode != "ipc-loss" {
            let (correlation, answer) = registry.expect(types::STEAM_SKINS).unwrap();
            assert_eq!(correlation, 94);
            assert!(answer["skins"].is_null());
        } else {
            assert!(registry.drain(types::STEAM_SKINS, Duration::from_millis(110)).is_empty());
        }
    }
}

#[test]
fn skins_empty_verified_inventory_is_success() {
    let (registry, mut worker, mailbox, fake, _) = setup("skins-empty");
    let now = Instant::now();
    let session = join(&registry, &mut worker, &mailbox, &fake, now);
    fake.with(|s| { s.inventory_status = Some(steamworks_sys::EResult::k_EResultOK); s.inventory_owner = Some(USER); });
    mailbox.send(request(session, 96));
    worker.step(now);
    assert_eq!(registry.expect(types::STEAM_SKINS).unwrap().1["skins"], json!([]));
}

#[test]
fn skins_reject_malformed_empty_and_oversized_requests_before_steam() {
    let (registry, mut worker, mailbox, fake, _) = setup("skins-bad-data");
    let now = Instant::now();
    let session = join(&registry, &mut worker, &mailbox, &fake, now);
    for data in [String::new(), "invalid base64!".into(), BASE64.encode(vec![0; 192 * 1024 + 1])] {
        mailbox.send(WorkerCmd::SteamSkins { correlation: 97, request: ipc::SteamSkins { client_id: USER, session, data } });
        worker.step(now);
        assert!(registry.expect(types::STEAM_SKINS).unwrap().1["skins"].is_null());
    }
    assert!(fake.with(|s| s.inventory_data.is_empty()));
    let parsed = ipc::parse(types::STEAM_SKINS, 98,
        format!(r#"{{"clientId":{USER},"session":{session},"data":"AQID"}}"#).as_bytes()).unwrap();
    assert!(matches!(parsed, ipc::Inbound::SteamSkins { correlation: 98, request } if request.client_id == USER && request.session == session && request.data == "AQID"));
}

/// SE-2677: the client plugin's side of the protocol, sending into the fake Steam.
struct PluginTx<'a> {
    fake: &'a Fake,
    game: &'a mut Vec<(u8, bool, Vec<u8>)>,
}

impl stabilizer::Transport for PluginTx<'_> {
    fn send(&mut self, _peer: u64, data: &[u8], _reliable: bool, channel: u8) {
        self.fake.with(|s| s.incoming.push_back((USER, channel, data.to_vec())));
    }
    fn deliver(&mut self, _peer: u64, data: &[u8], channel: u8, reliable: bool) {
        self.game.push((channel, reliable, data.to_vec()));
    }
}

/// SE-2677: a Steam client with the Network Stabilizer plugin. Its Hello is answered, its wrapped
/// game packets reach the relay as they are, and what goes to it is wrapped; before the Hello it
/// is sent nothing of ours, and a new join starts without the old link.
#[test]
fn network_stabilizer_on_the_steam_link() {
    use stabilizer::wire::MAGIC;
    let (registry, mut worker, mailbox, fake, shared) = setup("stabilizer");
    shared.stabilizer.store(true, std::sync::atomic::Ordering::Relaxed);
    let now = Instant::now();
    let session = join(&registry, &mut worker, &mailbox, &fake, now);

    let poll = Poll::new().unwrap();
    let (node, inbox) = Mailbox::new(Waker::new(poll.registry(), WAKE).unwrap());
    assert!(shared.node.set(node).is_ok());
    let link = shared.links.id("test-node").unwrap();
    shared.links.set_connected(link, true);
    let update = relay::SessionUpdate { link: Some(Some(link)), attached: Some(true), routable: Some(true), ..Default::default() };
    worker.with_client(USER, |relay, io| relay.apply(&update, now, io));
    let expect_node = |payload, delivery| {
        let NodeCmd::Relay(queued) = inbox.rx.try_recv().expect("packet to node") else { panic!("expected relay") };
        let (client_id, _, packet) = shared.uplink.take(&shared, queued, relay::Which::Client, Instant::now()).unwrap();
        assert_eq!(client_id, USER);
        assert_eq!(packet, Packet { channel: 2, delivery, payload });
    };
    expect_node(game(14, b"ticket"), Delivery::ReliableOrdered);
    for flag in [0, 1] {
        let mut data = game(3, b"rpc");
        data[1] = flag;
        let crc = relay::frame::crc32(&data[6..]);
        data[2..6].copy_from_slice(&crc.to_le_bytes());
        fake.with(|s| s.incoming.push_back((USER, 2, data.clone())));
        worker.step(now);
        expect_node(data, if flag == 1 { Delivery::Unreliable } else { Delivery::ReliableOrdered });
    }
    for frame in 0..1800u32 {
        fake.with(|s| s.incoming.push_back((USER, 2, game(9, &frame.to_le_bytes()))));
    }
    worker.step(now);
    expect_node(game(9, &1799u32.to_le_bytes()), Delivery::Unreliable);
    assert!(inbox.rx.is_empty(), "only the latest unsent input survives");
    for (id, delivery) in [(9, Delivery::Unreliable), (17, Delivery::ReliableOrdered)] {
        fake.with(|s| s.incoming.push_back((USER, 2, game(id, b"plain"))));
        worker.step(now);
        expect_node(game(id, b"plain"), delivery);
    }

    // Plain until the client asks: a client without the plugin never sees our packets.
    mailbox.send(WorkerCmd::ClientSend { client_id: USER, session, channel: 2, delivery: 4, payload: game(21, b"plain") });
    worker.step(now);
    assert_eq!(fake.with(|s| s.sent.pop()), Some((USER, 2, false, game(21, b"plain"))));

    // The client plugin heard the server and offers a link.
    let mut plugin = stabilizer::Engine::new(false);
    plugin.server_peer = 1;
    let mut game_got = Vec::new();
    plugin.on_game_packet(1, 0.0);
    plugin.tick(0.0, &mut PluginTx { fake: &fake, game: &mut game_got });
    worker.step(now);
    let answer: Vec<_> = fake.with(|s| std::mem::take(&mut s.sent));
    assert_eq!(answer.len(), 1, "one HelloAck: {answer:?}");
    let (_, channel, reliable, ack) = &answer[0];
    assert_eq!((*channel, *reliable, ack[0], ack[1]), (2, true, MAGIC, stabilizer::wire::HELLO_ACK));
    plugin.on_packet(1, ack, 2, 1.0, &mut PluginTx { fake: &fake, game: &mut game_got });
    assert!(plugin.session(1).is_some_and(|s| s.confirmed && s.reliable_wrap()));

    // Uplink: a wrapped CLIENT_READY reaches C# as the game packet.
    assert!(plugin.try_send(1, &game(8, b"ready"), false, 2, 2.0, &mut PluginTx { fake: &fake, game: &mut game_got }));
    assert_eq!(fake.with(|s| s.incoming.back().map(|(_, _, data)| data[0])), Some(MAGIC), "sent wrapped");
    worker.step(now);
    let (_, message) = registry.expect(types::CLIENT_MESSAGE).expect("the unwrapped CLIENT_READY reaches C#");
    assert_eq!(message["messageId"], 8);
    expect_node(game(8, b"ready"), Delivery::ReliableOrdered);
    for (id, unreliable, delivery) in [(9, true, Delivery::Unreliable), (17, false, Delivery::ReliableOrdered), (22, true, Delivery::Unreliable)] {
        let data = game(id, b"wrapped");
        assert!(plugin.try_send(1, &data, unreliable, 2, 2.0, &mut PluginTx { fake: &fake, game: &mut game_got }));
        worker.step(now);
        expect_node(data, delivery);
    }

    // Downlink: unreliable and reliable packets go wrapped, and the plugin hands them to the game.
    mailbox.send(WorkerCmd::ClientSend { client_id: USER, session, channel: 2, delivery: 4, payload: game(21, b"state") });
    mailbox.send(WorkerCmd::ClientSend { client_id: USER, session, channel: 2, delivery: 2, payload: game(22, b"event") });
    worker.step(now);
    let sent: Vec<_> = fake.with(|s| std::mem::take(&mut s.sent));
    assert!(sent.iter().all(|(_, _, _, data)| data[0] == MAGIC), "every send to a stabilized client is wrapped: {sent:?}");
    for (_, channel, _, data) in &sent {
        plugin.on_packet(1, data, *channel, 3.0, &mut PluginTx { fake: &fake, game: &mut game_got });
    }
    assert_eq!(game_got, vec![(2, false, game(21, b"state")), (2, true, game(22, b"event"))]);
    let status = worker.status_of(USER, worker.clients.get(&USER).unwrap(), now);
    assert_eq!(status["stabilizer"]["reliableSent"], 1, "{status}");

    // Keep a gap in the numbered reliable stream while the pilot continues to steer.
    let mut tx = PluginTx { fake: &fake, game: &mut game_got };
    assert!(plugin.try_send(1, &game(3, b"first"), false, 2, 3.0, &mut tx));
    let delayed = fake.with(|s| s.incoming.pop_front().unwrap());
    assert!(plugin.try_send(1, &game(3, b"second"), false, 2, 4.0, &mut tx));
    for frame in 1u32..=600 {
        let ms = frame * 15;
        let data = game(9, &frame.to_le_bytes());
        assert!(plugin.try_send(1, &data, true, 2, ms as f64, &mut tx));
        worker.step(now + Duration::from_millis(ms.into()));
        expect_node(data, Delivery::Unreliable);
    }
    fake.with(|s| s.incoming.push_back(delayed));
    let now = now + Duration::from_millis(9500);
    worker.step(now);
    expect_node(game(3, b"first"), Delivery::ReliableOrdered);
    expect_node(game(3, b"second"), Delivery::ReliableOrdered);
    assert!(inbox.rx.is_empty());

    assert!(plugin.try_send(1, &game(3, b"lost"), false, 2, 9600.0, &mut tx));
    fake.with(|s| s.incoming.clear());
    assert!(plugin.try_send(1, &game(3, b"waiting"), false, 2, 9601.0, &mut tx));
    worker.step(now + Duration::from_millis(101));
    // The pilot keeps steering, so the link stays alive until the gap times out.
    let alive = game(9, b"alive");
    assert!(plugin.try_send(1, &alive, true, 2, 40000.0, &mut tx));
    worker.step(now + Duration::from_millis(30101));
    expect_node(alive, Delivery::Unreliable);
    let events = registry.drain(types::CLIENT_EVENT, Duration::from_millis(200));
    assert!(!events.iter().any(|e| e["event"] == "ackBacklog"), "a 30 s gap still waits: {events:?}");
    let now = now + Duration::from_millis(60102);
    worker.step(now);
    let events = registry.drain(types::CLIENT_EVENT, Duration::from_millis(200));
    assert!(events.iter().any(|e| e["event"] == "ackBacklog"), "{events:?}");
    assert!(inbox.rx.is_empty());

    worker.clients.get_mut(&USER).unwrap().queued.failed = true;
    fake.with(|s| s.sent.clear());
    worker.force_reconnect(USER, now);
    let wrapped = fake.with(|s| s.sent.iter().find(|(_, ch, rel, _)| *ch == 0 && *rel).unwrap().3.clone());
    assert_eq!(&wrapped[..2], &[MAGIC, stabilizer::wire::RELIABLE]);
    assert_eq!(&wrapped[stabilizer::wire::RELIABLE_HEADER..][..2], &[1, 0]);

    // The client leaves; its link goes with it, so a rejoin is plain until it offers a new one.
    mailbox.send(WorkerCmd::Disconnect { client_id: USER, session, reason: "gateway".into() });
    worker.step(now);
    assert!(worker.stabilizer.engine.session(USER).is_none());
}

#[test]
fn steam_send_queue_has_hard_limits_and_a_failed_peer_has_no_rejoin_grace() {
    let mut queue = SendQueue::default();
    queue.refresh((1, SendQueue::MAX_BYTES - 1));
    assert!(queue.reserve(1, true));
    assert!(!queue.reserve(1, false));
    assert!(!queue.failed);
    assert!(!queue.reserve(1, true));
    assert!(queue.failed);

    let (registry, mut worker, mailbox, fake, _) = setup("steam-overflow");
    let now = Instant::now();
    let session = join(&registry, &mut worker, &mailbox, &fake, now);
    fake.with(|s| s.queued = relay::backlog::TRANSPORT_PACKETS);
    worker.step(now + Duration::from_secs(1));
    mailbox.send(WorkerCmd::ClientSend { client_id: USER, session, channel: 2, delivery: 2, payload: vec![1] });
    worker.step(now + Duration::from_secs(2));
    assert_eq!(registry.expect(types::CLIENT_EVENT).unwrap().1["event"], "ackBacklog");
    fake.with(|s| s.sent.clear());
    worker.force_reconnect(USER, now + Duration::from_secs(2));
    worker.force_reconnect(USER, now + Duration::from_secs(2));
    let sent = fake.with(|s| s.sent.clone());
    assert_eq!(sent.len(), 1);
    assert_eq!((sent[0].0, sent[0].1, sent[0].2), (USER, 0, true));
    assert_eq!(&sent[0].3[..2], &[1, 0]);
    mailbox.send(WorkerCmd::Disconnect { client_id: USER, session, reason: "queue".into() });
    worker.step(now + Duration::from_secs(3));
    assert!(fake.with(|s| s.closed.contains(&USER)));
}

#[test]
fn mailbox_rejects_stale_or_superseded_work_and_caps_reliable_traffic() {
    use relay::Which::Client;
    let (registry, _worker, _mailbox, _fake, shared) = setup("mailbox");
    let owner = |session| shared.owners.write().unwrap().insert(USER, Owner { worker: 3, session });
    owner(1);
    let queue = &shared.uplink;
    let enqueue = |delivery| queue.enqueue(&shared, USER, 1, Packet { delivery, channel: 2, payload: game(3, &[1]) }, Client);
    let stale = enqueue(Delivery::Unreliable).unwrap();
    let reliable = enqueue(Delivery::ReliableOrdered).unwrap();
    let now = Instant::now() + Duration::from_millis(500);
    assert!(queue.take(&shared, stale, Client, now).is_none());
    assert!(queue.take(&shared, reliable, Client, now).is_some());
    let old = enqueue(Delivery::ReliableOrdered).unwrap();
    owner(2);
    assert!(queue.take(&shared, old, Client, Instant::now()).is_none());
    let late = enqueue(Delivery::ReliableOrdered).unwrap();
    assert!(queue.take(&shared, late, Client, Instant::now() + Duration::from_secs(10)).is_none());
    assert_eq!(registry.expect(types::CLIENT_EVENT).unwrap().1["event"], "ackBacklog");

    owner(3);
    let queued: Vec<_> = (0..relay::backlog::HELD_CLIENT_PACKETS).map(|_| enqueue(Delivery::ReliableOrdered).unwrap()).collect();
    assert!(enqueue(Delivery::ReliableOrdered).is_none());
    assert_eq!(registry.expect(types::CLIENT_EVENT).unwrap().1["event"], "backlogOverflow");
    for pending in queued {
        assert!(queue.take(&shared, pending, Client, Instant::now()).is_none());
    }
}

#[test]
fn downlink_credit_belongs_to_the_attachment_that_sent_the_packet() {
    use relay::Which::Server;
    let (_registry, _worker, _mailbox, _fake, shared) = setup("credit-on-rejoin");
    let poll = Poll::new().unwrap();
    let (node, inbox) = Mailbox::new(Waker::new(poll.registry(), WAKE).unwrap());
    assert!(shared.node.set(node).is_ok());
    let owner = |session| shared.owners.write().unwrap().insert(USER, Owner { worker: 3, session });
    owner(1);
    let enqueue = || shared.downlink.enqueue(&shared, USER, 1, Packet { delivery: Delivery::Unreliable, channel: 2, payload: vec![1; 32] }, Server).unwrap();
    let expire = |queued| shared.downlink.take(&shared, queued, Server, Instant::now() + Duration::from_millis(501));
    assert!(expire(enqueue()).is_none());
    assert!(matches!(inbox.rx.try_recv(), Ok(NodeCmd::Credit { link: 1, client_id: USER, credit }) if credit as i64 == 32 + relay::CREDIT_OVERHEAD));
    let old = enqueue();
    owner(2);
    assert!(expire(old).is_none());
    assert!(inbox.rx.is_empty(), "the new attachment receives its own window on AttachAck");
}

/// SE-2104 (steamLogon=v1): the logon state in the status and, on every change, a `logon` SteamEvent to C#.
#[test]
fn logon_state_reaches_cluster_registry() {
    let fake = Fake::default();
    fake.with(|s| s.token = true);
    let (registry, mut worker, _mailbox, fake, _shared) = setup_with_fake("logon", Duration::from_secs(5), fake);
    let now = Instant::now();
    let logon = worker.status()["logon"].clone();
    assert_eq!(logon["mode"], "token");
    assert_eq!(logon["state"], "connecting");
    assert_eq!(logon["retrying"], true);
    assert!(logon["lastResult"].is_null() && logon["serverSteamId"].is_null(), "{logon}");
    assert!(logon["changedAtUnixMs"].as_u64().unwrap() > 0);

    let event = |fake: &Fake, worker: &mut SteamWorker<Fake>, callback: SteamCallback| {
        fake.with(|s| s.callbacks.push(callback));
        worker.step(now);
        let (_, event) = registry.expect(types::STEAM_EVENT).expect("a logon SteamEvent");
        assert_eq!(event["kind"], "logon");
        assert_eq!(event["clientId"], 0, "older ClusterRegistry builds read clientId first");
        assert_eq!(event["logon"], worker.status()["logon"]);
        event["logon"].clone()
    };
    let failed = event(&fake, &mut worker, SteamCallback::LogonFailed { result: 102, retrying: false });
    assert_eq!((failed["state"].as_str(), failed["lastResult"].as_i64(), failed["lastResultName"].as_str()), (Some("failed"), Some(102), Some("GSLTDenied")));
    assert_eq!(failed["retrying"], false);
    assert!(failed["serverSteamId"].is_null());

    let connected = event(&fake, &mut worker, SteamCallback::LogonConnected);
    assert_eq!(connected["state"], "connected");
    assert_eq!(connected["serverSteamId"], 90_000_000_000_000_001u64, "the SteamID is known with the connect");
    assert_eq!(connected["lastResult"], 102, "the last failure stays after a connect");
    assert_eq!(connected["retrying"], false);

    let lost = event(&fake, &mut worker, SteamCallback::LogonLost { result: 34 });
    assert_eq!((lost["state"].as_str(), lost["lastResultName"].as_str()), (Some("connecting"), Some("LogonSessionReplaced")));
    assert_eq!(lost["retrying"], true);
    assert!(lost["serverSteamId"].is_null());

    // Steam retrying again and again keeps the time the state changed.
    let retry = event(&fake, &mut worker, SteamCallback::LogonFailed { result: 3, retrying: true });
    let again = event(&fake, &mut worker, SteamCallback::LogonFailed { result: 16, retrying: true });
    assert_eq!(again["changedAtUnixMs"], retry["changedAtUnixMs"]);
    assert_eq!(again["lastResultName"], "Timeout");
    assert_eq!(eresult_name(9999), "EResult9999");

    assert_eq!(Logon::new(false).json(0)["mode"], "anonymous");
}
