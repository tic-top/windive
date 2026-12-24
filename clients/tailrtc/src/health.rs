use std::collections::{HashMap, VecDeque};
use std::net::SocketAddr;
use std::time::{Duration, Instant};

pub const CHECK_RECEIVING_INTERVAL: Duration = Duration::from_millis(250);
const CONNECTION_WRITE_CONNECT_FAILURES: usize = 5;
const CONNECTION_WRITE_CONNECT_TIMEOUT: Duration = Duration::from_secs(5);
const CONNECTION_WRITE_TIMEOUT: Duration = Duration::from_secs(15);
const DEFAULT_RTT: Duration = Duration::from_secs(3);
const MINIMUM_RTT: Duration = Duration::from_millis(100);
const MAXIMUM_RTT: Duration = Duration::from_secs(60);
const RTT_RATIO: u32 = 3;
const REMEMBERED_REQUESTS: usize = 64;
const MAGIC_COOKIE: [u8; 4] = [0x21, 0x12, 0xa4, 0x42];
const BINDING_REQUEST: u16 = 0x0001;
const BINDING_SUCCESS: u16 = 0x0101;

type TransactionId = [u8; 12];

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum WriteState {
    Init,
    Writable,
    Unreliable,
    Timeout,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum IceState {
    Connected,
    Disconnected,
    Failed,
}

impl IceState {
    pub fn name(self) -> &'static str {
        match self {
            IceState::Connected => "connected",
            IceState::Disconnected => "disconnected",
            IceState::Failed => "failed",
        }
    }
}

pub struct Connection {
    write_state: WriteState,
    rtt: Duration,
    rtt_samples: u32,
    pings_since_last_response: Vec<Instant>,
    requests: VecDeque<(TransactionId, Instant)>,
}

impl Default for Connection {
    fn default() -> Self {
        Self {
            write_state: WriteState::Init,
            rtt: DEFAULT_RTT,
            rtt_samples: 0,
            pings_since_last_response: Vec::new(),
            requests: VecDeque::new(),
        }
    }
}

impl Connection {
    pub fn write_state(&self) -> WriteState {
        self.write_state
    }

    pub fn ping(&mut self, id: TransactionId, now: Instant) {
        self.pings_since_last_response.push(now);
        if self.requests.len() == REMEMBERED_REQUESTS {
            self.requests.pop_front();
        }
        self.requests.push_back((id, now));
    }

    pub fn response(&mut self, id: TransactionId, now: Instant) -> bool {
        let Some((_, sent)) = self
            .requests
            .iter()
            .position(|(known, _)| *known == id)
            .and_then(|index| self.requests.remove(index))
        else {
            return false;
        };
        let sample = now.saturating_duration_since(sent);
        self.pings_since_last_response.clear();
        self.write_state = WriteState::Writable;
        self.rtt = if self.rtt_samples > 0 {
            (self.rtt * RTT_RATIO + sample) / (RTT_RATIO + 1)
        } else {
            sample
        };
        self.rtt_samples += 1;
        true
    }

    pub fn update(&mut self, now: Instant) {
        let rtt = (self.rtt * 2).clamp(MINIMUM_RTT, MAXIMUM_RTT);
        if self.write_state == WriteState::Writable
            && self.too_many_failures(CONNECTION_WRITE_CONNECT_FAILURES, rtt, now)
            && self.too_long_without_response(CONNECTION_WRITE_CONNECT_TIMEOUT, now)
        {
            self.write_state = WriteState::Unreliable;
        }
        if matches!(self.write_state, WriteState::Unreliable | WriteState::Init)
            && self.too_long_without_response(CONNECTION_WRITE_TIMEOUT, now)
        {
            self.write_state = WriteState::Timeout;
        }
    }

    fn too_many_failures(
        &self,
        maximum_failures: usize,
        rtt_estimate: Duration,
        now: Instant,
    ) -> bool {
        self.pings_since_last_response
            .get(maximum_failures - 1)
            .is_some_and(|sent| now > *sent + rtt_estimate)
    }

    fn too_long_without_response(&self, maximum_time: Duration, now: Instant) -> bool {
        self.pings_since_last_response
            .first()
            .is_some_and(|first| now > *first + maximum_time)
    }
}

fn binding(datagram: &[u8]) -> Option<(u16, TransactionId)> {
    if datagram.len() < 20 || datagram[0] & 0xc0 != 0 || datagram[4..8] != MAGIC_COOKIE {
        return None;
    }
    Some((
        u16::from_be_bytes([datagram[0], datagram[1]]),
        datagram[8..20].try_into().ok()?,
    ))
}

pub struct IceHealth {
    connections: HashMap<SocketAddr, Connection>,
    selected: Option<SocketAddr>,
    has_been_writable: bool,
    next_update: Option<Instant>,
    state: IceState,
}

impl Default for IceHealth {
    fn default() -> Self {
        Self {
            connections: HashMap::new(),
            selected: None,
            has_been_writable: false,
            next_update: None,
            state: IceState::Connected,
        }
    }
}

impl IceHealth {
    pub fn sent(&mut self, destination: SocketAddr, datagram: &[u8], now: Instant) {
        match binding(datagram) {
            Some((BINDING_REQUEST, id)) => self
                .connections
                .entry(destination)
                .or_default()
                .ping(id, now),
            Some(_) => {}
            None => self.selected = Some(destination),
        }
    }

    pub fn received(&mut self, source: SocketAddr, datagram: &[u8], now: Instant) {
        if let (Some((BINDING_SUCCESS, id)), Some(connection)) =
            (binding(datagram), self.connections.get_mut(&source))
        {
            connection.response(id, now);
        }
    }

    pub fn selected(&self) -> Option<&Connection> {
        self.connections.get(&self.selected?)
    }

    pub fn update(&mut self, now: Instant) -> Option<IceState> {
        if self.next_update.is_some_and(|next| now < next) {
            return None;
        }
        self.next_update = Some(now + CHECK_RECEIVING_INTERVAL);
        for connection in self.connections.values_mut() {
            connection.update(now);
        }
        let state = match self.selected().map(Connection::write_state) {
            Some(WriteState::Writable) => {
                self.has_been_writable = true;
                IceState::Connected
            }
            Some(WriteState::Timeout) => IceState::Failed,
            Some(WriteState::Init | WriteState::Unreliable) if self.has_been_writable => {
                IceState::Disconnected
            }
            _ => self.state,
        };
        if state == self.state {
            return None;
        }
        self.state = state;
        Some(state)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const PEER: &str = "127.0.0.1:5000";

    fn request(id: u8) -> Vec<u8> {
        stun(BINDING_REQUEST, id)
    }

    fn success(id: u8) -> Vec<u8> {
        stun(BINDING_SUCCESS, id)
    }

    fn stun(kind: u16, id: u8) -> Vec<u8> {
        let mut datagram = kind.to_be_bytes().to_vec();
        datagram.extend([0, 0]);
        datagram.extend(MAGIC_COOKIE);
        datagram.extend([id; 12]);
        datagram
    }

    fn ms(value: u64) -> Duration {
        Duration::from_millis(value)
    }

    fn writable(start: Instant, rtt: u64) -> IceHealth {
        let peer = PEER.parse().unwrap();
        let mut health = IceHealth::default();
        health.sent(peer, &request(0), start);
        health.received(peer, &success(0), start + ms(rtt));
        health.sent(peer, &[0x16, 0xfe, 0xfd], start + ms(rtt));
        assert_eq!(health.update(start + ms(rtt)), None);
        assert_eq!(
            health.selected().unwrap().write_state(),
            WriteState::Writable
        );
        health
    }

    fn evaluate(health: &mut IceHealth, at: Instant) -> Option<IceState> {
        health.next_update = None;
        health.update(at)
    }

    #[test]
    fn disconnected_needs_five_unanswered_pings_and_five_seconds() {
        let start = Instant::now();
        let peer = PEER.parse().unwrap();
        let mut health = writable(start, 10);
        let first = start + ms(1000);
        for (index, offset) in [0, 3000, 6000, 9000].into_iter().enumerate() {
            health.sent(peer, &request(index as u8 + 1), first + ms(offset));
        }
        assert_eq!(evaluate(&mut health, first + ms(11_000)), None);
        health.sent(peer, &request(5), first + ms(12_000));
        assert_eq!(evaluate(&mut health, first + ms(12_100)), None);
        assert_eq!(
            evaluate(&mut health, first + ms(12_101)),
            Some(IceState::Disconnected)
        );
    }

    #[test]
    fn five_quick_pings_wait_for_five_seconds_without_response() {
        let start = Instant::now();
        let peer = PEER.parse().unwrap();
        let mut health = writable(start, 10);
        let first = start + ms(1000);
        for index in 0..5 {
            health.sent(
                peer,
                &request(index + 1),
                first + ms(u64::from(index) * 100),
            );
        }
        assert_eq!(evaluate(&mut health, first + ms(4000)), None);
        assert_eq!(evaluate(&mut health, first + ms(5000)), None);
        assert_eq!(
            evaluate(&mut health, first + ms(5001)),
            Some(IceState::Disconnected)
        );
    }

    #[test]
    fn rtt_estimate_extends_the_failure_window() {
        let start = Instant::now();
        let peer = PEER.parse().unwrap();
        let mut health = writable(start, 3000);
        let first = start + ms(4000);
        for index in 0..5 {
            health.sent(
                peer,
                &request(index + 1),
                first + ms(u64::from(index) * 100),
            );
        }
        assert_eq!(evaluate(&mut health, first + ms(5001)), None);
        assert_eq!(evaluate(&mut health, first + ms(6400)), None);
        assert_eq!(
            evaluate(&mut health, first + ms(6401)),
            Some(IceState::Disconnected)
        );
    }

    #[test]
    fn response_recovers_and_fifteen_seconds_fail() {
        let start = Instant::now();
        let peer = PEER.parse().unwrap();
        let mut health = writable(start, 10);
        let first = start + ms(1000);
        for index in 0..5 {
            health.sent(
                peer,
                &request(index + 1),
                first + ms(u64::from(index) * 500),
            );
        }
        assert_eq!(
            evaluate(&mut health, first + ms(6000)),
            Some(IceState::Disconnected)
        );
        health.received(peer, &success(3), first + ms(6100));
        assert_eq!(
            evaluate(&mut health, first + ms(6200)),
            Some(IceState::Connected)
        );
        let lost = first + ms(7000);
        for index in 0..5 {
            health.sent(
                peer,
                &request(index + 10),
                lost + ms(u64::from(index) * 500),
            );
        }
        assert_eq!(
            evaluate(&mut health, lost + ms(6000)),
            Some(IceState::Disconnected)
        );
        assert_eq!(evaluate(&mut health, lost + ms(15_000)), None);
        assert_eq!(
            evaluate(&mut health, lost + ms(15_001)),
            Some(IceState::Failed)
        );
    }

    #[test]
    fn unknown_or_foreign_responses_do_not_recover() {
        let start = Instant::now();
        let peer = PEER.parse().unwrap();
        let mut health = writable(start, 10);
        for index in 0..5 {
            health.sent(
                peer,
                &request(index + 1),
                start + ms(u64::from(index) * 100),
            );
        }
        assert_eq!(
            evaluate(&mut health, start + ms(5200)),
            Some(IceState::Disconnected)
        );
        health.received(peer, &success(99), start + ms(5300));
        health.received(
            "127.0.0.1:6000".parse().unwrap(),
            &success(5),
            start + ms(5300),
        );
        health.received(peer, &request(5), start + ms(5300));
        assert_eq!(evaluate(&mut health, start + ms(5400)), None);
    }

    #[test]
    fn rtt_starts_at_default_then_takes_the_first_sample_and_smooths() {
        let start = Instant::now();
        let mut connection = Connection::default();
        assert_eq!(connection.rtt, DEFAULT_RTT);
        connection.ping([1; 12], start);
        assert!(connection.response([1; 12], start + ms(400)));
        assert_eq!(connection.rtt, ms(400));
        connection.ping([2; 12], start + ms(1000));
        assert!(connection.response([2; 12], start + ms(1080)));
        assert_eq!(connection.rtt, ms(320));
        assert!(!connection.response([2; 12], start + ms(1100)));
    }

    #[test]
    fn checks_run_every_quarter_second() {
        let start = Instant::now();
        let peer = PEER.parse().unwrap();
        let mut health = writable(start, 10);
        for index in 0..5 {
            health.sent(
                peer,
                &request(index + 1),
                start + ms(u64::from(index) * 100),
            );
        }
        health.next_update = Some(start + ms(5100));
        assert_eq!(health.update(start + ms(5050)), None);
        assert_eq!(
            health.update(start + ms(5100)),
            Some(IceState::Disconnected)
        );
        assert_eq!(health.next_update, Some(start + ms(5350)));
    }

    #[test]
    fn never_writable_connections_time_out_without_disconnecting() {
        let start = Instant::now();
        let peer = PEER.parse().unwrap();
        let mut health = IceHealth::default();
        health.sent(peer, &[0x16, 0xfe, 0xfd], start);
        for index in 0..5 {
            health.sent(
                peer,
                &request(index + 1),
                start + ms(u64::from(index) * 100),
            );
        }
        assert_eq!(evaluate(&mut health, start + ms(6000)), None);
        assert_eq!(
            evaluate(&mut health, start + ms(15_001)),
            Some(IceState::Failed)
        );
    }

    #[test]
    fn idle_keepalives_with_responses_stay_connected() {
        let start = Instant::now();
        let peer = PEER.parse().unwrap();
        let mut health = writable(start, 1);
        for second in 0..120u64 {
            let at = start + Duration::from_secs(second);
            if second % 3 == 0 {
                let id = (second / 3) as u8 + 1;
                health.sent(peer, &request(id), at);
                health.received(peer, &success(id), at + ms(1));
            }
            for quarter in 0..4 {
                assert_eq!(evaluate(&mut health, at + ms(quarter * 250)), None);
            }
        }
    }
}
