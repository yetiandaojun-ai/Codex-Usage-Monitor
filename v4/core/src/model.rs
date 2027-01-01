use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};

// Real account keys are always 32 lowercase hex digits. This marker belongs
// only in copies.meter: it must never become a reported or inferred account.
pub const CONFLICT_ACCOUNT: &str = "!conflict";

pub fn key(value: &str) -> String {
    let b = Sha256::digest(value.as_bytes());
    let mut s = String::with_capacity(32);
    for byte in &b[..16] {
        use std::fmt::Write;
        write!(s, "{byte:02x}").unwrap();
    }
    s
}
#[derive(Clone, Debug, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct Context {
    pub creator: String,
    pub session: String,
    pub model: String,
    pub tier: String,
    pub account: String,
}
#[derive(Clone, Debug, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct Usage {
    pub id: String,
    pub ts: i64,
    pub creator: String,
    pub session: String,
    pub model: String,
    pub tier: String,
    pub input: i64,
    pub cache: i64,
    pub write: i64,
    pub output: i64,
    pub reasoning: i64,
    pub account: String,
    /// Missing fields do not vote against explicit zero or nonzero details.
    /// Old copies predate this mask and are replayed from their sources.
    #[serde(default)]
    pub missing_details: u8,
}
impl Usage {
    pub(crate) const CACHE_MISSING: u8 = 1;
    pub(crate) const WRITE_MISSING: u8 = 2;
    pub(crate) const REASONING_MISSING: u8 = 4;
}
#[derive(Clone, Debug, Default, Serialize, Deserialize, PartialEq)]
pub struct Limit {
    pub ts: i64,
    pub plan: String,
    pub minutes: i64,
    pub reset: i64,
    pub used: f64,
    pub account: String,
}
#[derive(Debug, PartialEq)]
pub enum Event {
    Boundary,
    Skip,
    Usage(Usage),
    Meter(Vec<Limit>),
    MissingId,
    Invalid,
    InvalidMeter,
}
