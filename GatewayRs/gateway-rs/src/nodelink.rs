//! The gateway <-> node link wire format (DirectTransportCodec.cs): the LiteNetLib connect data
//! of a node link, the client handshake, and the `[kind u8][clientId u64 LE][body]` envelope,
//! alone or several in one message. Validation matches the C# decoder exactly; an envelope it rejects closes the node link.

pub const PROTOCOL_KEY: &str = "SE-DirectTransport-v1";
/// v3: either side may send several envelopes in one message, see [`envelopes`].
pub const NODE_LINK_KEY: &str = "SE-ClusterNodeLink-v4";
pub const NODE_LINK_ID: u64 = u64::MAX;
pub const ATTACH_LIMIT: usize = 4096;
pub const PLUGIN_LIMIT: usize = 128 * 1024;
/// The first byte of a message with several envelopes, where a single one has its [`Kind`].
pub const PACKED: u8 = 9;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(u8)]
pub enum Kind {
    Relay = 1,
    Attach = 2,
    Detach = 3,
    AttachAck = 4,
    DetachAck = 5,
    Credit = 6,
    Global = 7,
    Plugin = 8,
}

impl Kind {
    fn from_byte(value: u8) -> Option<Self> {
        Some(match value {
            1 => Kind::Relay,
            2 => Kind::Attach,
            3 => Kind::Detach,
            4 => Kind::AttachAck,
            5 => Kind::DetachAck,
            6 => Kind::Credit,
            7 => Kind::Global,
            8 => Kind::Plugin,
            _ => return None,
        })
    }
}

/// A decoded envelope; `body` borrows the datagram.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Envelope<'a> {
    Relay { client_id: u64, channel: u8, payload: &'a [u8] },
    Attach { client_id: u64, body: &'a [u8] },
    Detach { client_id: u64 },
    AttachAck { client_id: u64 },
    DetachAck { client_id: u64 },
    Credit { client_id: u64, credit: i32 },
    Global { payload: &'a [u8] },
    Plugin { payload: &'a [u8] },
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Invalid(pub &'static str);

pub fn decode(datagram: &[u8]) -> Result<Envelope<'_>, Invalid> {
    if datagram.len() < 9 {
        return Err(Invalid("Node-link packet is truncated"));
    }
    let client_id = u64::from_le_bytes(datagram[1..9].try_into().unwrap());
    let rest = &datagram[9..];
    let kind = Kind::from_byte(datagram[0]).ok_or(Invalid("Unknown or truncated node-link packet"))?;
    Ok(match kind {
        Kind::Attach if rest.len() > ATTACH_LIMIT => return Err(Invalid("Node-link attach payload is too large")),
        Kind::Attach => Envelope::Attach { client_id, body: rest },
        Kind::Detach | Kind::AttachAck | Kind::DetachAck if !rest.is_empty() => {
            return Err(Invalid("Node-link control packet has trailing data"));
        }
        Kind::Detach => Envelope::Detach { client_id },
        Kind::AttachAck => Envelope::AttachAck { client_id },
        Kind::DetachAck => Envelope::DetachAck { client_id },
        Kind::Credit => {
            let bytes: [u8; 4] = rest.try_into().map_err(|_| Invalid("Invalid node-link credit packet"))?;
            let credit = i32::from_le_bytes(bytes);
            if credit <= 0 {
                return Err(Invalid("Node-link credit must be positive"));
            }
            Envelope::Credit { client_id, credit }
        }
        Kind::Global | Kind::Plugin => {
            // No cap on Global: a full global-state sync legitimately exceeds 4 KB (the 2026-08-10
            // disconnect loop came from one).
            if client_id != 0 || rest.is_empty() || kind == Kind::Plugin && rest.len() > PLUGIN_LIMIT {
                return Err(Invalid("Invalid node-link global packet"));
            }
            if kind == Kind::Plugin { Envelope::Plugin { payload: rest } } else { Envelope::Global { payload: rest } }
        }
        Kind::Relay => {
            let (&channel, payload) = rest.split_first().ok_or(Invalid("Unknown or truncated node-link packet"))?;
            Envelope::Relay { client_id, channel, payload }
        }
    })
}

/// The envelopes of a message: one, or `[PACKED]([length u16 LE][envelope])+` when several waited for a link that carries
/// 64 packets per round trip (SE-3133; [`lnl::Config::pack_waiting`] and NodeLinkPacking.cs write it).
pub fn envelopes(message: &[u8]) -> impl Iterator<Item = Result<Envelope<'_>, Invalid>> {
    let packed = message.first() == Some(&PACKED);
    let mut rest = Some(if packed { &message[1..] } else { message });
    std::iter::from_fn(move || {
        let left = rest.take()?;
        if !packed {
            return Some(decode(left));
        }
        let next = left.split_first_chunk().and_then(|(length, left)| left.split_at_checked(u16::from_le_bytes(*length) as usize));
        let Some((envelope, left)) = next else {
            return Some(Err(Invalid("Packed node-link message is truncated")));
        };
        rest = (!left.is_empty()).then_some(left);
        Some(decode(envelope))
    })
}

/// Encodes into `out` (cleared first) so the hot path can reuse one buffer.
pub fn encode_into(out: &mut Vec<u8>, envelope: &Envelope<'_>) -> Result<(), Invalid> {
    out.clear();
    let (kind, client_id) = match *envelope {
        Envelope::Relay { client_id, .. } => (Kind::Relay, client_id),
        Envelope::Attach { client_id, body } => {
            if body.len() > ATTACH_LIMIT {
                return Err(Invalid("Node-link attach payload is too large"));
            }
            (Kind::Attach, client_id)
        }
        Envelope::Detach { client_id } => (Kind::Detach, client_id),
        Envelope::AttachAck { client_id } => (Kind::AttachAck, client_id),
        Envelope::DetachAck { client_id } => (Kind::DetachAck, client_id),
        Envelope::Credit { client_id, .. } => (Kind::Credit, client_id),
        Envelope::Global { .. } => (Kind::Global, 0),
        Envelope::Plugin { .. } => (Kind::Plugin, 0),
    };
    out.push(kind as u8);
    out.extend_from_slice(&client_id.to_le_bytes());
    match *envelope {
        Envelope::Relay { channel, payload, .. } => {
            out.push(channel);
            out.extend_from_slice(payload);
        }
        Envelope::Attach { body: payload, .. } | Envelope::Global { payload } | Envelope::Plugin { payload } => {
            out.extend_from_slice(payload)
        }
        Envelope::Credit { credit, .. } => out.extend_from_slice(&credit.to_le_bytes()),
        _ => {}
    }
    Ok(())
}

pub fn encode(envelope: &Envelope<'_>) -> Result<Vec<u8>, Invalid> {
    let mut out = Vec::new();
    encode_into(&mut out, envelope)?;
    Ok(out)
}

/// LiteNetLib 1.3.1 `NetDataWriter.Put(string)`: u16 (UTF-8 length + 1), then the bytes; 0 = empty.
pub fn put_string(out: &mut Vec<u8>, value: &str) {
    if value.is_empty() {
        out.extend_from_slice(&0u16.to_le_bytes());
        return;
    }
    out.extend_from_slice(&((value.len() + 1) as u16).to_le_bytes());
    out.extend_from_slice(value.as_bytes());
}

/// LiteNetLib 1.3.1 `NetDataReader.GetString()`.
pub fn get_string<'a>(input: &mut &'a [u8]) -> Option<&'a str> {
    let size = u16::from_le_bytes([*input.first()?, *input.get(1)?]) as usize;
    *input = &input[2..];
    if size == 0 {
        return Some("");
    }
    let length = size - 1;
    let text = std::str::from_utf8(input.get(..length)?).ok()?;
    *input = &input[length..];
    Some(text)
}

/// The connect data a gateway sends when opening a node link (`EncodeNodeLinkHandshake`).
/// The connect data of a node link. A region relay (SE-2194) appends its gateway id, so the node
/// can tell it from the main relay; the main relay sends none, as before.
pub fn node_link_handshake(join_token: &str, relay_id: &str) -> Vec<u8> {
    let mut out = Vec::with_capacity(64 + join_token.len() + relay_id.len());
    put_string(&mut out, PROTOCOL_KEY);
    out.extend_from_slice(&NODE_LINK_ID.to_le_bytes());
    put_string(&mut out, NODE_LINK_KEY);
    put_string(&mut out, join_token);
    if !relay_id.is_empty() {
        put_string(&mut out, relay_id);
    }
    out
}

/// A Direct client's connect data (`TryDecodeHandshake`): the client id and an optional name.
/// `None` when it is not a client handshake (a node link's id is refused too).
pub fn client_handshake(mut data: &[u8]) -> Option<(u64, Option<String>)> {
    if get_string(&mut data)? != PROTOCOL_KEY || data.len() < 8 {
        return None;
    }
    let client_id = u64::from_le_bytes(data[..8].try_into().unwrap());
    data = &data[8..];
    if client_id == NODE_LINK_ID {
        return None;
    }
    let name = if data.is_empty() { None } else { get_string(&mut data).and_then(sanitize_name) };
    Some((client_id, name))
}

/// `SanitizeName`: trimmed, control characters removed, at most 32 UTF-16 units, never empty.
fn sanitize_name(asserted: &str) -> Option<String> {
    let mut clean = String::new();
    let mut units = 0;
    for character in asserted.trim().chars().filter(|c| !c.is_control()) {
        units += character.len_utf16();
        if units > 32 {
            break;
        }
        clean.push(character);
    }
    (!clean.is_empty()).then_some(clean)
}

/// The LiteNetLib channel of a client's frames on a node link (`clientId % NodeLinkChannels`).
pub fn channel_of(client_id: u64, channels: u8) -> u8 {
    (client_id % channels.max(1) as u64) as u8
}

/// On this channel, none of the game's, a [`ReadyLog`] goes to a node just before the client's Attach.
pub const READY_LOG_CHANNEL: u8 = 255;

/// The object of a client's `REPLICATION_READY`: `[game frame header, 10 bytes][id, 7 bits per byte][loaded, 1 bit]`. 0 when
/// it failed to load it.
pub fn ready_id(channel: u8, payload: &[u8]) -> Option<u32> {
    use relay::frame::{GAME_CHANNEL, message, parse_game_frame};
    if channel != GAME_CHANNEL
        || payload.get(8) != Some(&message::REPLICATION_READY)
        || !parse_game_frame(payload).is_ok_and(|game| game.part_count == 1)
    {
        return None;
    }
    let id = &payload[10..];
    let length = id.iter().take(5).position(|byte| byte & 0x80 == 0)? + 1;
    let value = id[..length].iter().rev().fold(0u32, |value, byte| value << 7 | (byte & 0x7F) as u32);
    Some(if id.get(length)? & 1 != 0 { value } else { 0 })
}

/// SE-3200: what a client says it has loaded, whichever node it is on. The node that it leaves writes its view of the client
/// before the client is detached; the messages from between, and those the detach overtakes, are news to the next node.
/// They are numbered: the view says which one it knows.
pub struct ReadyLog {
    id: u64,
    last: u32,
    latest: std::collections::VecDeque<(std::time::Instant, u32)>,
    detached: bool,
}

impl ReadyLog {
    const LIMIT: usize = 16_384;
    /// How long before the detach the old node may have written its view.
    const AGE: std::time::Duration = std::time::Duration::from_secs(10);

    pub fn new(id: u64) -> Self {
        Self { id, last: 0, latest: Default::default(), detached: false }
    }

    pub fn add(&mut self, object: u32, now: std::time::Instant) {
        self.last += 1;
        if self.latest.len() == Self::LIMIT {
            self.latest.pop_front();
        }
        self.latest.push_back((now, object));
    }

    /// `overtaken`: how many of the last ones never left for the node. What did leave just before them had waited as long.
    pub fn detach(&mut self, overtaken: usize, now: std::time::Instant) {
        let first = self.latest.len().saturating_sub(overtaken);
        let left = self.latest.get(first).map_or(now, |(at, _)| *at);
        while self.latest.front().is_some_and(|(at, _)| left.saturating_duration_since(*at) > Self::AGE) {
            self.latest.pop_front();
        }
        self.detached = true;
    }

    /// For the node that the client is attached to next: `[id u64][number of the last u32][object u32]*`.
    pub fn attach(&mut self, now: std::time::Instant) -> Vec<u8> {
        if !std::mem::take(&mut self.detached) {
            self.detach(0, now);
            self.detached = false;
        }
        let mut out = [&self.id.to_le_bytes()[..], &self.last.to_le_bytes()].concat();
        out.extend(self.latest.iter().flat_map(|(_, object)| object.to_le_bytes()));
        out
    }
}

/// Whether a frame that waits for a node link has no use any more once `client_id` leaves the node (SE-3103). Behind a
/// large grid there are tens of thousands of these, and the Detach would wait for all of them. They are about
/// the view this node keeps of the client, which ends with the detach at the latest; the next node has its own:
/// - `REPLICATION_READY`: the client has built an object of this node's view, or failed to. The next node gets it from the
///   [`ReadyLog`].
/// - `CLIENT_ACKS`: the client got this node's state packets.
/// - `Credit`: how much this node may send to the client. A detach clears it and an attach grants a new window.
///
/// Everything else stays, above all `RPC`: the player's own actions. So does what comes in several parts.
pub fn useless_after_detach(frame: &[u8], client_id: u64) -> bool {
    use relay::frame::{GAME_CHANNEL, message, parse_game_frame};
    match decode(frame) {
        Ok(Envelope::Credit { client_id: id, .. }) => id == client_id,
        Ok(Envelope::Relay { client_id: id, channel: GAME_CHANNEL, payload }) if id == client_id => {
            parse_game_frame(payload).is_ok_and(|game| game.part_count == 1 && matches!(game.message_id, message::REPLICATION_READY | message::CLIENT_ACKS))
        }
        _ => false,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn game(client_id: u64, message: u8, parts: u8) -> Vec<u8> {
        encode(&Envelope::Relay { client_id, channel: 2, payload: &[0xCE, 0, 0, 0, 0, 0, 0, parts, message, 0, 1, 2] }).unwrap()
    }

    #[test]
    fn the_object_of_a_confirmation() {
        let ready = |rest: &[u8]| ready_id(2, &[&[0xCE, 0, 0, 0, 0, 0, 0, 1, 10, 0], rest].concat());
        assert_eq!(ready(&[5, 1]), Some(5));
        assert_eq!(ready(&[5, 0]), Some(0), "failed to load");
        assert_eq!(ready(&[0xFF, 0xFF, 0xFF, 0xFF, 0x0F, 1]), Some(u32::MAX));
        assert_eq!(ready(&[0x80; 6]), None);
        assert_eq!(ready(&[5]), None);
        assert_eq!(ready_id(2, &[0xCE, 0, 0, 0, 0, 0, 0, 1, 17, 0, 5, 1]), None, "acknowledged states");
    }

    #[test]
    fn a_node_gets_what_the_one_before_may_have_missed() {
        let start = std::time::Instant::now();
        let at = |seconds| start + std::time::Duration::from_secs(seconds);
        let read = |frame: Vec<u8>| -> (u32, Vec<u32>) {
            let numbers: Vec<u32> = frame[8..].chunks(4).map(|c| u32::from_le_bytes(c.try_into().unwrap())).collect();
            (numbers[0], numbers[1..].to_vec())
        };
        let mut log = ReadyLog::new(7);
        assert_eq!(read(log.attach(at(0))), (0, vec![]));
        for (object, seconds) in [(11, 1), (12, 50), (13, 55), (14, 58)] {
            log.add(object, at(seconds));
        }
        log.detach(0, at(61));
        assert_eq!(read(log.attach(at(90))), (4, vec![13, 14]), "by the time of the detach");
        assert_eq!(read(log.attach(at(66))), (4, vec![14]), "the node was lost without a detach");
        for (object, seconds) in [(15, 70), (16, 79), (17, 80), (18, 200)] {
            log.add(object, at(seconds));
        }
        let mut all = ReadyLog::new(8);
        (0..15_000 + ReadyLog::LIMIT as u32).for_each(|object| all.add(object, start));
        assert!(all.latest.capacity() * size_of_val(&all.latest[0]) <= 384 * 1024, "in memory");
        let (last, objects) = read(all.attach(start));
        assert_eq!((last, objects.len(), objects[0]), (31_384, 16_384, 15_000), "64 KB at most on the way");
        log.detach(2, at(300));
        assert_eq!(read(log.attach(at(300))), (8, vec![15, 16, 17, 18]), "they waited for a slow link");
    }

    #[test]
    fn a_detach_drops_confirmations_of_that_client_only() {
        for message in 2..=21 {
            assert_eq!(useless_after_detach(&game(42, message, 1), 42), matches!(message, 10 | 17), "message {message}");
            assert!(!useless_after_detach(&game(43, message, 1), 42), "another client on the same channel");
            assert!(!useless_after_detach(&game(42, message, 2), 42), "a message in parts");
        }
        let kept = [
            Envelope::Attach { client_id: 42, body: b"x" },
            Envelope::Detach { client_id: 42 },
            Envelope::Global { payload: b"x" },
            Envelope::Plugin { payload: b"x" },
            Envelope::Credit { client_id: 43, credit: 5 },
            // Another channel than the game's: a plugin's bytes may look like a confirmation.
            Envelope::Relay { client_id: 42, channel: 3, payload: &[0xCE, 0, 0, 0, 0, 0, 0, 1, 10, 0, 1] },
        ];
        for envelope in kept {
            assert!(!useless_after_detach(&encode(&envelope).unwrap(), 42), "{envelope:?}");
        }
        assert!(useless_after_detach(&encode(&Envelope::Credit { client_id: 42, credit: 5 }).unwrap(), 42));
    }

    #[test]
    fn round_trips_every_kind() {
        let cases = [
            Envelope::Relay { client_id: 42, channel: 2, payload: &[0xCE, 1, 2] },
            Envelope::Attach { client_id: 42, body: b"{\"a\":1}" },
            Envelope::Detach { client_id: 42 },
            Envelope::AttachAck { client_id: 42 },
            Envelope::DetachAck { client_id: 42 },
            Envelope::Credit { client_id: 42, credit: 4 * 1024 * 1024 },
            Envelope::Global { payload: b"{}" },
            Envelope::Plugin { payload: b"x" },
        ];
        for case in cases {
            assert_eq!(decode(&encode(&case).unwrap()).unwrap(), case);
        }
        // The exact C# layout for a Credit: kind, id LE, i32 LE.
        assert_eq!(encode(&Envelope::Credit { client_id: 1, credit: 30 }).unwrap(), [6, 1, 0, 0, 0, 0, 0, 0, 0, 30, 0, 0, 0]);
    }

    #[test]
    fn rejects_what_the_csharp_decoder_rejects() {
        let id = 5u64.to_le_bytes();
        let frame = |kind: u8, body: &[u8], client: &[u8; 8]| [&[kind][..], client, body].concat();
        assert!(decode(&[1, 0, 0]).is_err());
        assert!(decode(&frame(9, &[], &id)).is_err());
        assert!(decode(&frame(1, &[], &id)).is_err(), "relay without a channel");
        assert!(decode(&frame(3, &[0], &id)).is_err(), "control with trailing data");
        assert!(decode(&frame(6, &0i32.to_le_bytes(), &id)).is_err(), "non-positive credit");
        assert!(decode(&frame(6, &[1, 0, 0], &id)).is_err());
        assert!(decode(&frame(2, &vec![0; 4097], &id)).is_err());
        assert!(decode(&frame(2, &vec![0; 4096], &id)).is_ok());
        assert!(decode(&frame(7, b"{}", &id)).is_err(), "global with a client id");
        assert!(decode(&frame(7, &[], &[0; 8])).is_err(), "empty global");
        assert!(decode(&frame(7, &vec![0; 200_000], &[0; 8])).is_ok(), "global is not capped");
        assert!(decode(&frame(8, &vec![0; PLUGIN_LIMIT + 1], &[0; 8])).is_err());
        assert!(encode(&Envelope::Attach { client_id: 1, body: &[0; 4097] }).is_err());
    }

    #[test]
    fn several_envelopes_in_one_message() {
        let frames = [encode(&Envelope::Detach { client_id: 42 }).unwrap(), encode(&Envelope::Credit { client_id: 42, credit: 5 }).unwrap(), game(43, 17, 1)];
        let mut packed = vec![PACKED];
        for frame in &frames {
            packed.extend_from_slice(&(frame.len() as u16).to_le_bytes());
            packed.extend_from_slice(frame);
        }
        assert!(envelopes(&packed).eq(frames.iter().map(|frame| decode(frame))));
        for frame in &frames {
            assert!(envelopes(frame).eq([decode(frame)]), "alone it stays as it is");
        }
        assert!(envelopes(&packed[..packed.len() - 1]).last().unwrap().is_err());
        assert!(envelopes(&[PACKED]).last().unwrap().is_err(), "none");
        assert!(envelopes(&[PACKED, 1]).last().unwrap().is_err());
        let nested = [&[PACKED, packed.len() as u8, 0][..], &packed].concat();
        assert!(envelopes(&nested).all(|envelope| envelope.is_err()), "no pack in a pack");
        assert!(envelopes(&[]).all(|envelope| envelope.is_err()));
    }

    #[test]
    fn handshakes() {
        let data = node_link_handshake("tok", "");
        let mut expected = vec![22, 0];
        expected.extend_from_slice(PROTOCOL_KEY.as_bytes());
        expected.extend_from_slice(&[0xFF; 8]);
        expected.extend_from_slice(&[22, 0]);
        expected.extend_from_slice(NODE_LINK_KEY.as_bytes());
        expected.extend_from_slice(&[4, 0]);
        expected.extend_from_slice(b"tok");
        assert_eq!(data, expected);
        assert_eq!(client_handshake(&data), None, "a node link is not a client");
        let mut named = expected.clone();
        named.extend_from_slice(&[4, 0]);
        named.extend_from_slice(b"us1");
        assert_eq!(node_link_handshake("tok", "us1"), named, "a region relay appends its gateway id");

        let mut client = Vec::new();
        put_string(&mut client, PROTOCOL_KEY);
        client.extend_from_slice(&77u64.to_le_bytes());
        assert_eq!(client_handshake(&client), Some((77, None)));
        put_string(&mut client, "  pilot\u{7}-7 ");
        assert_eq!(client_handshake(&client), Some((77, Some("pilot-7".into()))));
        let mut long = Vec::new();
        put_string(&mut long, PROTOCOL_KEY);
        long.extend_from_slice(&77u64.to_le_bytes());
        put_string(&mut long, &"x".repeat(40));
        assert_eq!(client_handshake(&long).unwrap().1.unwrap().len(), 32);
        assert_eq!(client_handshake(b"\x03\x00ab"), None);
    }

    #[test]
    fn channels() {
        assert_eq!(channel_of(33, 16), 1);
        assert_eq!(channel_of(32, 16), 0);
    }
}
