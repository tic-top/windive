use serde::{Deserialize, Serialize};

const WINDOW_NS: u64 = 5_000_000_000;
const SLOW_SAMPLES: usize = 3;
const HEALTHY_SAMPLES: u32 = 5;
const RTT_MILLISECONDS: f64 = 250.0;
const LOSS_FRACTION: f64 = 0.05;
const JITTER_MILLISECONDS: f64 = 50.0;
const SEND_DELAY_MILLISECONDS: f64 = 50.0;

#[derive(Clone, Copy, Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Tracks<T> {
    pub audio: Option<T>,
    pub video: Option<T>,
}

impl<T> Default for Tracks<T> {
    fn default() -> Self {
        Self { audio: None, video: None }
    }
}

impl<T> Tracks<T> {
    fn since<'a>(&'a self, earlier: &'a Self) -> impl Iterator<Item = (Option<&'a T>, &'a T)> {
        [(&earlier.audio, &self.audio), (&earlier.video, &self.video)]
            .into_iter()
            .filter_map(|(before, now)| Some((before.as_ref(), now.as_ref()?)))
    }
}

#[derive(Clone, Copy, Debug, Default, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Inbound {
    pub received: u64,
    pub lost: Option<i64>,
    pub jitter: Option<f64>,
}

#[derive(Clone, Copy, Debug, Default, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct ReceiverReport {
    pub timestamp: f64,
    pub fraction_lost: Option<f64>,
    pub jitter: Option<f64>,
}

#[derive(Clone, Copy, Debug, Default, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Outbound {
    pub packets: u64,
    pub retransmitted_packets: Option<u64>,
    pub bytes: u64,
    pub target_bitrate: Option<f64>,
    pub total_send_delay: Option<f64>,
}

#[derive(Clone, Copy, Debug, Default, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Counters {
    pub timestamp: f64,
    pub rtt_milliseconds: Option<f64>,
    pub available_outgoing_bits_per_second: Option<f64>,
    #[serde(default)]
    pub inbound: Tracks<Inbound>,
    #[serde(default)]
    pub receiver_reports: Tracks<ReceiverReport>,
    #[serde(default)]
    pub outbound: Tracks<Outbound>,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Statistics {
    pub rtt_milliseconds: Option<f64>,
    pub available_outgoing_bits_per_second: Option<f64>,
    pub packet_loss_fraction: Option<f64>,
    pub retransmission_fraction: Option<f64>,
    pub jitter_milliseconds: Option<f64>,
    pub media_demand_bits_per_second: Option<f64>,
    pub packet_send_delay_milliseconds: Option<f64>,
}

fn raise(value: &mut Option<f64>, candidate: f64) {
    let current = value.unwrap_or(0.0);
    *value = Some(if current <= candidate { candidate } else { current });
}

impl Statistics {
    fn between(previous: Option<&Counters>, current: &Counters) -> Self {
        let mut result = Self {
            rtt_milliseconds: current.rtt_milliseconds,
            available_outgoing_bits_per_second: current.available_outgoing_bits_per_second,
            ..Self::default()
        };
        if let Some(previous) = previous {
            let elapsed = current.timestamp - previous.timestamp;
            if elapsed > 0.0 && elapsed.is_finite() {
                result.receive(previous, current);
                result.report(previous, current);
                result.send(previous, current, elapsed);
            }
        }
        result
    }

    fn receive(&mut self, previous: &Counters, current: &Counters) {
        for (before, now) in current.inbound.since(&previous.inbound) {
            let Some(before) = before else { continue };
            let Some(received) = now.received.checked_sub(before.received) else { continue };
            if let (Some(lost), Some(earlier)) = (now.lost, before.lost) {
                let lost = (lost as f64 - earlier as f64).max(0.0);
                let total = lost + received as f64;
                if total > 0.0 {
                    raise(&mut self.packet_loss_fraction, lost / total);
                }
            }
            if let Some(jitter) = now.jitter.filter(|_| received > 0) {
                raise(&mut self.jitter_milliseconds, jitter * 1000.0);
            }
        }
    }

    fn report(&mut self, previous: &Counters, current: &Counters) {
        for (before, now) in current.receiver_reports.since(&previous.receiver_reports) {
            if before.is_some_and(|before| before.timestamp == now.timestamp) {
                continue;
            }
            if let Some(lost) = now.fraction_lost {
                raise(&mut self.packet_loss_fraction, lost);
            }
            if let Some(jitter) = now.jitter {
                raise(&mut self.jitter_milliseconds, jitter * 1000.0);
            }
        }
    }

    fn send(&mut self, previous: &Counters, current: &Counters, elapsed: f64) {
        let (mut delayed_packets, mut delay) = (0.0, 0.0);
        for (before, now) in current.outbound.since(&previous.outbound) {
            let Some(before) = before else { continue };
            if now.packets <= before.packets || now.bytes < before.bytes {
                continue;
            }
            let packets = now.packets - before.packets;
            if let (Some(sent), Some(earlier)) = (now.retransmitted_packets, before.retransmitted_packets)
                && let Some(again) = sent.checked_sub(earlier)
                && again <= packets
            {
                raise(&mut self.retransmission_fraction, again as f64 / packets as f64);
            }
            let rate = (now.bytes - before.bytes) as f64 * 8.0 / elapsed;
            let demand = rate.max(now.target_bitrate.unwrap_or(0.0));
            self.media_demand_bits_per_second = Some(demand + self.media_demand_bits_per_second.unwrap_or(0.0));
            if let (Some(total), Some(earlier)) = (now.total_send_delay, before.total_send_delay)
                && earlier <= total
            {
                delayed_packets += packets as f64;
                delay += total - earlier;
            }
        }
        if delayed_packets > 0.0 {
            self.packet_send_delay_milliseconds = Some(delay * 1000.0 / delayed_packets);
        }
    }
}

pub fn unhealthy(sample: &Statistics, previous_send_delay: Option<f64>) -> Option<bool> {
    let measured = [
        (sample.rtt_milliseconds, RTT_MILLISECONDS),
        (sample.packet_loss_fraction, LOSS_FRACTION),
        (sample.retransmission_fraction, LOSS_FRACTION),
        (sample.jitter_milliseconds, JITTER_MILLISECONDS),
    ];
    if measured.iter().any(|(value, limit)| value.is_some_and(|value| value >= *limit)) {
        return Some(true);
    }
    if let (Some(available), Some(demand), Some(delay), Some(previous)) = (
        sample.available_outgoing_bits_per_second,
        sample.media_demand_bits_per_second,
        sample.packet_send_delay_milliseconds,
        previous_send_delay,
    ) {
        return Some(available < demand && delay >= SEND_DELAY_MILLISECONDS && delay > previous);
    }
    measured.iter().any(|(value, _)| value.is_some()).then_some(false)
}

#[derive(Default)]
pub struct Network {
    counters: Option<Counters>,
    unhealthy_samples: [Option<u64>; SLOW_SAMPLES - 1],
    healthy_samples: u32,
    previous_send_delay: Option<f64>,
    slow: bool,
}

impl Network {
    pub fn slow(&self) -> bool {
        self.slow
    }

    pub fn sample(&mut self, now: u64, counters: Option<Counters>) -> Option<Statistics> {
        let statistics = counters.as_ref().map(|current| Statistics::between(self.counters.as_ref(), current));
        let verdict = statistics.as_ref().and_then(|sample| unhealthy(sample, self.previous_send_delay));
        self.previous_send_delay = statistics.as_ref().and_then(|sample| sample.packet_send_delay_milliseconds);
        self.counters = counters;
        self.healthy_samples = if self.slow && verdict == Some(false) { self.healthy_samples + 1 } else { 0 };
        if self.slow {
            self.slow = self.healthy_samples < HEALTHY_SAMPLES;
        } else if verdict == Some(true) {
            for sample in &mut self.unhealthy_samples {
                *sample = sample.filter(|at| now.saturating_sub(*at) < WINDOW_NS);
            }
            match self.unhealthy_samples.iter_mut().find(|sample| sample.is_none()) {
                Some(free) => *free = Some(now),
                None => {
                    self.unhealthy_samples = Default::default();
                    self.slow = true;
                }
            }
        }
        statistics
    }
}
