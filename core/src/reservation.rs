use std::time::Duration;

use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};

const VERSION: u32 = 1;
pub(crate) const ENABLED: bool = false;
pub(crate) const CHANNEL_SECONDS: u64 = 5;
const MARGIN: Duration = Duration::from_secs(5);
const RENEWAL_PAUSE: Duration = Duration::from_secs(1);
const REFUSALS: [u16; 2] = [401, 500];

const STUN_HEADER: usize = 20;
const STUN_BINDING_ERROR: [u8; 2] = [0x01, 0x11];
const STUN_COOKIE: [u8; 4] = [0x21, 0x12, 0xA4, 0x42];
const STUN_ERROR_CODE: u16 = 0x0009;

pub fn refusal(packet: &[u8]) -> Option<u16> {
    let header = packet.get(..STUN_HEADER)?;
    if header[..2] != STUN_BINDING_ERROR || header[4..8] != STUN_COOKIE {
        return None;
    }
    let length = usize::from(u16::from_be_bytes([header[2], header[3]]));
    let mut attributes = packet.get(STUN_HEADER..STUN_HEADER + length)?;
    while let [kind_high, kind_low, size_high, size_low, rest @ ..] = attributes {
        let size = usize::from(u16::from_be_bytes([*size_high, *size_low]));
        let value = rest.get(..size)?;
        if u16::from_be_bytes([*kind_high, *kind_low]) == STUN_ERROR_CODE {
            let [_, _, class, number, ..] = value else { return None };
            let code = u16::from(class & 7) * 100 + u16::from(*number);
            return REFUSALS.contains(&code).then_some(code);
        }
        attributes = rest.get(size.next_multiple_of(4)..)?;
    }
    None
}

fn digits(text: &[u8]) -> Option<i64> {
    text.iter().try_fold(0, |value, byte| byte.is_ascii_digit().then(|| value * 10 + i64::from(byte - b'0')))
}

fn days_since_epoch(year: i64, month: i64, day: i64) -> i64 {
    let shifted = if month <= 2 { year - 1 } else { year };
    let day_of_year = (153 * ((month + 9) % 12) + 2) / 5 + day - 1;
    365 * shifted + shifted / 4 - shifted / 100 + shifted / 400 + day_of_year - 719_468
}

fn month_length(year: i64, month: i64) -> i64 {
    let leap = year % 4 == 0 && (year % 100 != 0 || year % 400 == 0);
    match month {
        2 => 28 + i64::from(leap),
        4 | 6 | 9 | 11 => 30,
        _ => 31,
    }
}

fn unix_seconds(text: &str) -> Option<i64> {
    let [y0, y1, y2, y3, b'-', m0, m1, b'-', d0, d1, b'T', h0, h1, b':', n0, n1, b':', s0, s1, zone @ ..] =
        text.as_bytes()
    else {
        return None;
    };
    let (year, month, day) = (digits(&[*y0, *y1, *y2, *y3])?, digits(&[*m0, *m1])?, digits(&[*d0, *d1])?);
    let (hour, minute, second) = (digits(&[*h0, *h1])?, digits(&[*n0, *n1])?, digits(&[*s0, *s1])?);
    if !(1..=12).contains(&month)
        || !(1..=month_length(year, month)).contains(&day)
        || hour > 23
        || minute > 59
        || second > 59
    {
        return None;
    }
    let offset = match zone {
        [b'Z'] => 0,
        [sign @ (b'+' | b'-'), h0, h1, m0, m1] | [sign @ (b'+' | b'-'), h0, h1, b':', m0, m1] => {
            let seconds = digits(&[*h0, *h1])? * 3600 + digits(&[*m0, *m1])? * 60;
            if *sign == b'-' { -seconds } else { seconds }
        }
        _ => return None,
    };
    Some(days_since_epoch(year, month, day) * 86_400 + hour * 3600 + minute * 60 + second - offset)
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Request {
    version: u32,
    now: u64,
    event: Event,
}

#[derive(Deserialize)]
#[serde(tag = "type", rename_all = "camelCase", rename_all_fields = "camelCase", deny_unknown_fields)]
enum Event {
    Refresh { composer_visible: bool, busy: bool },
    Answered { generation: u64, offer: Offer, expires: Option<String>, wall_ms: u64 },
    Failed { generation: u64 },
    Start { offer: Offer },
    Opened { generation: u64 },
    Unopened { generation: u64 },
    Cancel {},
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Offer {
    endpoint: String,
    authorization: Option<String>,
    account: Option<String>,
    body: Value,
}

impl Offer {
    fn digest(mut self) -> [u8; 32] {
        if let Some(body) = self.body.as_object_mut() {
            body.remove("transport");
        }
        let content = json!([self.endpoint, self.authorization, self.account, self.body]);
        Sha256::digest(content.to_string()).into()
    }
}

#[derive(Debug, PartialEq, Serialize)]
#[serde(tag = "type", rename_all = "camelCase")]
enum Action {
    Prepare { generation: u64 },
    Wait { generation: u64 },
    ConnectReserved { generation: u64 },
    ConnectOrdinary,
}

struct Held {
    generation: u64,
    digest: [u8; 32],
    deadline: u64,
    renewal: Option<u64>,
}

#[derive(Default)]
pub(crate) struct Reservation {
    enabled: bool,
    generation: u64,
    now: u64,
    preparing: Option<u64>,
    held: Option<Held>,
    connecting: Option<u64>,
    released: Vec<u64>,
}

fn millis(duration: Duration) -> u64 {
    duration.as_millis() as u64
}

impl Reservation {
    pub(crate) fn new(enabled: bool) -> Self {
        Self { enabled, ..Self::default() }
    }

    fn release(&mut self, generation: Option<u64>) {
        self.released.extend(generation);
    }

    fn drop_held(&mut self) {
        let held = self.held.take().map(|held| held.generation);
        self.release(held);
    }

    fn cancel(&mut self) {
        let preparing = self.preparing.take();
        self.release(preparing);
        self.drop_held();
        let connecting = self.connecting.take();
        self.release(connecting);
    }

    fn due(&self) -> bool {
        self.preparing.is_none()
            && self.held.as_ref().is_none_or(|held| held.renewal.is_some_and(|renewal| self.now >= renewal))
    }

    fn wake(&self) -> Option<u64> {
        let held = self.held.as_ref()?;
        let renewal = held.renewal.filter(|renewal| self.preparing.is_none() && *renewal > self.now);
        renewal.or(Some(held.deadline))
    }

    fn give_up(&mut self, generation: u64) {
        self.release(Some(generation));
        if let Some(held) = &mut self.held {
            held.renewal = None;
        }
    }

    fn hold(&mut self, generation: u64, offer: Offer, expires: Option<&str>, wall_ms: u64) {
        let lease = expires
            .and_then(unix_seconds)
            .and_then(|expires| u64::try_from(expires).ok()?.checked_mul(1000)?.checked_sub(wall_ms))
            .and_then(|lease| lease.checked_sub(millis(MARGIN)))
            .filter(|lease| *lease > 0)
            .and_then(|lease| self.now.checked_add(lease));
        let Some(deadline) = lease else {
            self.give_up(generation);
            return;
        };
        self.drop_held();
        self.held = Some(Held {
            generation,
            digest: offer.digest(),
            deadline,
            renewal: Some(deadline.saturating_sub(millis(MARGIN)).max(self.now + millis(RENEWAL_PAUSE))),
        });
    }

    fn step(&mut self, event: Event) -> Option<Action> {
        match event {
            Event::Refresh { composer_visible, busy } => {
                let expired = self.held.as_ref().filter(|held| self.now >= held.deadline);
                let abandoned = expired.is_some_and(|held| held.renewal.is_none());
                if expired.is_some() {
                    self.drop_held();
                }
                if abandoned {
                    return None;
                }
                if !self.enabled || busy || !composer_visible || self.connecting.is_some() || !self.due() {
                    return None;
                }
                self.generation += 1;
                self.preparing = Some(self.generation);
                Some(Action::Prepare { generation: self.generation })
            }
            Event::Answered { generation, offer, expires, wall_ms } => {
                if self.preparing == Some(generation) {
                    self.preparing = None;
                    self.hold(generation, offer, expires.as_deref(), wall_ms);
                }
                None
            }
            Event::Failed { generation } => {
                if self.preparing == Some(generation) {
                    self.preparing = None;
                    self.give_up(generation);
                }
                None
            }
            Event::Start { offer } => {
                if let (Some(generation), None) = (self.preparing, &self.held) {
                    return Some(Action::Wait { generation });
                }
                let digest = offer.digest();
                let usable = self.held.take_if(|held| self.now < held.deadline && held.digest == digest);
                self.cancel();
                let Some(held) = usable else { return Some(Action::ConnectOrdinary) };
                self.connecting = Some(held.generation);
                Some(Action::ConnectReserved { generation: held.generation })
            }
            Event::Opened { generation } => {
                self.connecting.take_if(|connecting| *connecting == generation);
                None
            }
            Event::Unopened { generation } => {
                let failed = self.connecting.take_if(|connecting| *connecting == generation)?;
                self.release(Some(failed));
                Some(Action::ConnectOrdinary)
            }
            Event::Cancel {} => {
                self.cancel();
                None
            }
        }
    }
}

pub(crate) fn call(reservation: Option<&mut Reservation>, request: &Value) -> Value {
    let Some(reservation) = reservation else {
        return json!({"error": "badRequest"});
    };
    let Ok(request) = Request::deserialize(request) else {
        return json!({"error": "badRequest"});
    };
    if request.version != VERSION {
        return json!({"error": "unsupportedVersion"});
    }
    reservation.now = reservation.now.max(request.now);
    let action = reservation.step(request.event);
    json!({
        "version": VERSION,
        "action": action,
        "release": std::mem::take(&mut reservation.released),
        "refreshAt": reservation.wake(),
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn expiry_times_follow_the_calendar() {
        for (text, seconds) in [
            ("1970-01-01T00:00:00Z", Some(0)),
            ("2026-12-23T08:00:00Z", Some(1_798_012_800)),
            ("2026-12-23T17:00:00+0900", Some(1_798_012_800)),
            ("2026-12-23T17:00:00+09:00", Some(1_798_012_800)),
            ("2028-02-29T00:00:00Z", Some(1_835_395_200)),
            ("2027-02-29T00:00:00Z", None),
            ("2026-13-01T00:00:00Z", None),
            ("2026-12-23T24:00:00Z", None),
            ("2026-12-23 08:00:00Z", None),
            ("2026-12-23T08:00:00.500Z", None),
            ("2026-12-23T08:00:00", None),
            ("Wed, 23 Dec 2026 08:00:00 GMT", None),
        ] {
            assert_eq!(unix_seconds(text), seconds, "{text}");
        }
    }

    fn stun(kind: [u8; 2], attributes: &[u8]) -> Vec<u8> {
        let mut packet = kind.to_vec();
        packet.extend((attributes.len() as u16).to_be_bytes());
        packet.extend(STUN_COOKIE);
        packet.extend([7; 12]);
        packet.extend(attributes);
        packet
    }

    #[test]
    fn only_binding_errors_401_and_500_refuse_a_reservation() {
        let code = |class, number| [0, 9, 0, 5, 0, 0, class, number, b'x', 0, 0, 0];
        assert_eq!(refusal(&stun([1, 0x11], &code(4, 1))), Some(401));
        assert_eq!(refusal(&stun([1, 0x11], &code(5, 0))), Some(500));
        assert_eq!(refusal(&stun([1, 0x11], &code(4, 87))), None);
        assert_eq!(refusal(&stun([1, 1], &code(4, 1))), None);
        let mut software = vec![0x80, 0x22, 0, 3, b'a', b'b', b'c', 0];
        software.extend(code(4, 1));
        let packet = stun([1, 0x11], &software);
        assert_eq!(refusal(&packet), Some(401));
        for length in 0..packet.len() {
            assert_eq!(refusal(&packet[..length]), None, "{length}");
        }
    }
}
