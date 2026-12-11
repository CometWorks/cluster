//! Packet layout and link settings, byte for byte as the plugin's `Wire.cs` and `Settings.cs`.
//!
//! Every packet starts with `MAGIC`, which is never the first byte of a game packet (206), so a
//! server without the stabilizer drops a Hello as a malformed packet and nothing else happens.
//!
//! ```text
//! Hello    [Magic][1][version][nonce:4][settings]
//! HelloAck [Magic][2][version][nonce:4][flags]
//! Data     [Magic][3][seq:4][sendMs:4][copies][payload]
//! Parity   [Magic][4][firstSeq:4][n][m][j][shard]
//! Report   [Magic][5][loss:2][p99Ms:2][residual:2][burst]
//! Probe    [Magic][6][reliable][seq:4][sendMs:4]          diagnostics, ignored here
//! Reliable [Magic][7][seq:4][payload]                     a reliable game packet, through the transport
//! Copy     [Magic][8][seq:4][payload]                     its copy, carried in a Data packet
//! Resend   [Magic][9][seq:4][count:2]                     asks for the copies of a gap again
//! Fragment [Magic][10][seq:4][index][count][part]         a part of a larger copy, in a Data packet
//! ```
//!
//! A FEC shard is `[sendMs:4][length:2][payload][zero padding]` of a data packet. Integers are
//! little endian.

pub const MAGIC: u8 = 0xB7;
pub const GAME_PACKET_MAGIC: u8 = 206;
pub const VERSION: u8 = 1;

pub const HELLO: u8 = 1;
pub const HELLO_ACK: u8 = 2;
pub const DATA: u8 = 3;
pub const PARITY: u8 = 4;
pub const REPORT: u8 = 5;
pub const PROBE: u8 = 6;
pub const RELIABLE: u8 = 7;
pub const RELIABLE_COPY: u8 = 8;
pub const RESEND: u8 = 9;
pub const FRAGMENT: u8 = 10;

pub const RELIABLE_FLAG: u8 = 1;

pub const DATA_HEADER: usize = 11;
pub const PARITY_HEADER: usize = 9;
pub const SHARD_HEADER: usize = 6;
pub const REPORT_LENGTH: usize = 9;
pub const HELLO_LENGTH: usize = 7 + Settings::SERIALIZED_LENGTH;
pub const HELLO_ACK_LENGTH: usize = 7;
pub const RELIABLE_HEADER: usize = 6;
pub const RESEND_LENGTH: usize = 8;
pub const FRAGMENT_HEADER: usize = 8;

/// The largest overhead added to a game packet.
pub const OVERHEAD: usize = PARITY_HEADER + SHARD_HEADER + 1;

/// Our control packets share the game's channel 2.
pub const CONTROL_CHANNEL: u8 = 2;

pub(crate) fn u16_at(buffer: &[u8], at: usize) -> u16 {
    u16::from_le_bytes([buffer[at], buffer[at + 1]])
}

pub(crate) fn u32_at(buffer: &[u8], at: usize) -> u32 {
    u32::from_le_bytes([buffer[at], buffer[at + 1], buffer[at + 2], buffer[at + 3]])
}

/// `Writer.UShort`: clamped to 0..=65535.
pub(crate) fn push_u16(out: &mut Vec<u8>, value: i64) {
    out.extend_from_slice(&(value.clamp(0, 65535) as u16).to_le_bytes());
}

pub(crate) fn push_u32(out: &mut Vec<u8>, value: u32) {
    out.extend_from_slice(&value.to_le_bytes());
}

/// C#'s `Math.Round`: halves go to the even neighbor.
pub(crate) fn round(value: f64) -> i64 {
    value.round_ties_even() as i64
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Mode {
    Auto = 0,
    On = 1,
    Off = 2,
}

impl Mode {
    fn read(byte: u8) -> Self {
        match byte {
            1 => Self::On,
            2 => Self::Off,
            _ => Self::Auto,
        }
    }
}

/// The settings of one link. The client sends its own in the Hello, so both ends use the same;
/// the server clamps them to its limits.
#[derive(Debug, Clone, PartialEq)]
pub struct Settings {
    pub reorder: Mode,
    pub jitter: Mode,
    pub fec: Mode,
    pub duplicate: Mode,
    pub reliable: Mode,
    pub jitter_threshold_ms: i32,
    pub max_delay_ms: i32,
    pub late_margin_percent: i32,
    /// -1: until the late limit (1.0.0 clients).
    pub max_hold_ms: i32,
    pub fec_min_loss_percent: f32,
    pub target_loss_percent: f32,
    pub fec_window_ms: i32,
    pub max_fec_overhead_percent: i32,
    pub duplicate_loss_percent: f32,
    pub max_copies: i32,
    pub kalman_ratio: f32,
}

impl Default for Settings {
    fn default() -> Self {
        Self {
            reorder: Mode::Auto,
            jitter: Mode::Off,
            fec: Mode::Auto,
            duplicate: Mode::Auto,
            reliable: Mode::Auto,
            jitter_threshold_ms: 10,
            max_delay_ms: 400,
            late_margin_percent: 10,
            max_hold_ms: 20,
            fec_min_loss_percent: 0.5,
            target_loss_percent: 0.5,
            fec_window_ms: 30,
            max_fec_overhead_percent: 100,
            duplicate_loss_percent: 50.0,
            max_copies: 3,
            kalman_ratio: 7.07,
        }
    }
}

/// What the server lets its clients ask for (the plugin's `ServerLimits`, with its defaults).
#[derive(Debug, Clone, PartialEq)]
pub struct Limits {
    pub allow_jitter: bool,
    pub allow_fec: bool,
    pub allow_duplicate: bool,
    pub allow_reliable: bool,
    pub max_delay_ms: i32,
    pub max_fec_overhead_percent: i32,
    pub max_copies: i32,
}

impl Default for Limits {
    fn default() -> Self {
        Self {
            allow_jitter: true,
            allow_fec: true,
            allow_duplicate: true,
            allow_reliable: true,
            max_delay_ms: 1000,
            max_fec_overhead_percent: 200,
            max_copies: 4,
        }
    }
}

impl Settings {
    pub const SERIALIZED_LENGTH: usize = 24;

    pub fn write(&self, out: &mut Vec<u8>) {
        out.extend_from_slice(&[self.reorder as u8, self.jitter as u8, self.fec as u8, self.duplicate as u8]);
        push_u16(out, self.jitter_threshold_ms as i64);
        push_u16(out, self.max_delay_ms as i64);
        out.push(self.late_margin_percent as u8);
        push_u16(out, round(self.fec_min_loss_percent as f64 * 100.0));
        push_u16(out, round(self.target_loss_percent as f64 * 100.0));
        push_u16(out, self.fec_window_ms as i64);
        push_u16(out, self.max_fec_overhead_percent as i64);
        push_u16(out, round(self.duplicate_loss_percent as f64 * 100.0));
        out.push(self.max_copies as u8);
        push_u16(out, round(self.kalman_ratio as f64 * 10.0));
        // 0 from 1.0.0 clients, which know nothing of racing reliable packets
        out.push(self.reliable as u8 + 1);
        // 0 from 1.0.0 clients: no limit
        out.push(if self.max_hold_ms < 0 { 0 } else { (self.max_hold_ms / 2 + 1).min(255) as u8 });
    }

    /// Reads `SERIALIZED_LENGTH` bytes; the caller checks the length.
    pub fn read(b: &[u8]) -> Self {
        Self {
            reorder: Mode::read(b[0]),
            jitter: Mode::read(b[1]),
            fec: Mode::read(b[2]),
            duplicate: Mode::read(b[3]),
            jitter_threshold_ms: u16_at(b, 4) as i32,
            max_delay_ms: u16_at(b, 6) as i32,
            late_margin_percent: b[8] as i32,
            fec_min_loss_percent: u16_at(b, 9) as f32 / 100.0,
            target_loss_percent: u16_at(b, 11) as f32 / 100.0,
            fec_window_ms: u16_at(b, 13) as i32,
            max_fec_overhead_percent: u16_at(b, 15) as i32,
            duplicate_loss_percent: u16_at(b, 17) as f32 / 100.0,
            max_copies: b[19] as i32,
            kalman_ratio: u16_at(b, 20) as f32 / 10.0,
            reliable: if b[22] == 0 { Mode::Off } else { Mode::read(b[22] - 1) },
            max_hold_ms: if b[23] == 0 { -1 } else { (b[23] as i32 - 1) * 2 },
        }
    }

    /// Keeps every value in a sane range, then applies the server's limits.
    pub fn clamp(&mut self, limits: Option<&Limits>) {
        fn clampf(v: f32, min: f32, max: f32) -> f32 {
            if v.is_nan() { min } else { v.clamp(min, max) }
        }
        self.jitter_threshold_ms = self.jitter_threshold_ms.clamp(0, 1000);
        self.max_delay_ms = self.max_delay_ms.clamp(0, limits.map_or(2000, |l| l.max_delay_ms));
        self.late_margin_percent = self.late_margin_percent.clamp(0, 100);
        self.max_hold_ms = if self.max_hold_ms < 0 { -1 } else { self.max_hold_ms.clamp(0, 500) };
        self.fec_min_loss_percent = clampf(self.fec_min_loss_percent, 0.0, 50.0);
        self.target_loss_percent = clampf(self.target_loss_percent, 0.01, 10.0);
        self.fec_window_ms = self.fec_window_ms.clamp(5, 200);
        self.max_fec_overhead_percent = self.max_fec_overhead_percent.clamp(0, limits.map_or(400, |l| l.max_fec_overhead_percent));
        self.duplicate_loss_percent = clampf(self.duplicate_loss_percent, 1.0, 100.0);
        self.max_copies = self.max_copies.clamp(1, limits.map_or(8, |l| l.max_copies));
        self.kalman_ratio = clampf(self.kalman_ratio, 0.1, 5000.0);
        if let Some(limits) = limits {
            if !limits.allow_jitter {
                self.jitter = Mode::Off;
            }
            if !limits.allow_fec {
                self.fec = Mode::Off;
            }
            if !limits.allow_duplicate {
                self.duplicate = Mode::Off;
            }
            if !limits.allow_reliable {
                self.reliable = Mode::Off;
            }
        }
    }
}
