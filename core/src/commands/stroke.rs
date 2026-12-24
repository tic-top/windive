use std::time::Duration;

use crate::application::control::valid_quiet;

pub const PRESS: Duration = Duration::from_millis(32);
pub const TEXT_EVENT_MS: f64 = 0.25;
pub const KEY_LIMIT: u32 = 8;

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Kind {
    Press,
    Text,
}

impl Kind {
    pub fn from_raw(raw: u32) -> Option<Self> {
        match raw {
            1 => Some(Self::Press),
            2 => Some(Self::Text),
            _ => None,
        }
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Step {
    pub wait_ns: u64,
    pub key: u32,
    pub down: bool,
}

fn text_wait(ms: f64) -> Duration {
    let ms = if valid_quiet(ms) { ms } else { TEXT_EVENT_MS };
    Duration::from_nanos((ms * 1_000_000.0).ceil() as u64)
}

pub fn step(kind: Kind, keys: u32, index: u32, text_ms: f64) -> Option<Step> {
    if !(1..=KEY_LIMIT).contains(&keys) || index >= keys * 2 {
        return None;
    }
    let down = index < keys;
    let wait = match kind {
        Kind::Press if index + 1 == keys => PRESS,
        Kind::Press => Duration::ZERO,
        Kind::Text => text_wait(text_ms),
    };
    Some(Step { wait_ns: wait.as_nanos() as u64, key: if down { index } else { keys * 2 - 1 - index }, down })
}
