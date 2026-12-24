use SkydiveCore::network::{Counters, Inbound, Network, Outbound, ReceiverReport};
use std::collections::VecDeque;
use std::time::{Duration, Instant};
use str0m::media::Mid;
use str0m::stats::{MediaEgressStats, MediaIngressStats, PeerStats};

pub const INTERVAL: Duration = Duration::from_secs(1);
const AUDIO_CLOCK: f64 = 48_000.0;
const CLOCK_JUMP: f64 = 450_000.0;
const VIDEO_CLOCK: f64 = 90_000.0;

#[derive(Default)]
pub struct Departures {
    ssrc: Option<u32>,
    waiting: VecDeque<(u16, Instant)>,
    sent: u64,
    delay: Duration,
}

impl Departures {
    pub fn new(ssrc: Option<u32>) -> Self {
        Self {
            ssrc,
            ..Self::default()
        }
    }

    pub fn queued(&mut self, sequence: u64, now: Instant) {
        self.waiting.push_back((sequence as u16, now));
    }

    pub fn sent(&mut self, packet: &[u8], now: Instant) {
        let Some(&[flags, kind, high, low, _, _, _, _, a, b, c, d]) = packet.first_chunk() else {
            return;
        };
        let rtcp = (64..96).contains(&(kind & 0x7f));
        if flags >> 6 != 2 || rtcp || self.ssrc != Some(u32::from_be_bytes([a, b, c, d])) {
            return;
        }
        let sequence = u16::from_be_bytes([high, low]);
        let first = self.waiting.iter().position(|(waiting, _)| *waiting == sequence);
        if let Some((_, since)) = first.and_then(|index| self.waiting.drain(..=index).last()) {
            self.sent += 1;
            self.delay += now.saturating_duration_since(since);
        }
    }
}

struct Received {
    ssrc: u32,
    first: u64,
    last: u64,
    packets: u64,
    arrival: Instant,
    clock: u32,
    jitter: f64,
}

impl Received {
    fn new(ssrc: u32, sequence: u64, clock: u32, at: Instant) -> Self {
        Self {
            ssrc,
            first: sequence,
            last: sequence,
            packets: 0,
            arrival: at,
            clock,
            jitter: 0.0,
        }
    }

    fn arrived(&mut self, sequence: u64, clock: u32, at: Instant) {
        self.packets += 1;
        self.first = self.first.min(sequence);
        if sequence <= self.last {
            return;
        }
        self.last = sequence;
        if clock != self.clock {
            let elapsed = at.saturating_duration_since(self.arrival).as_secs_f64() * AUDIO_CLOCK;
            let spacing = f64::from(clock.wrapping_sub(self.clock) as i32);
            let difference = (elapsed - spacing).abs();
            if difference < CLOCK_JUMP {
                self.jitter += (difference - self.jitter) / 16.0;
            }
        }
        self.arrival = at;
        self.clock = clock;
    }
}

pub struct NetworkMonitor {
    started: Instant,
    audio: Mid,
    network: Network,
    received: Option<Received>,
    sample: Option<Counters>,
    slow: bool,
}

impl NetworkMonitor {
    pub fn new(audio: Mid, now: Instant) -> Self {
        Self {
            started: now,
            audio,
            network: Network::default(),
            received: None,
            sample: None,
            slow: false,
        }
    }

    pub fn audio_received(&mut self, ssrc: u32, sequence: u64, clock: u32, at: Instant) {
        self.received.take_if(|received| received.ssrc != ssrc);
        self.received
            .get_or_insert_with(|| Received::new(ssrc, sequence, clock, at))
            .arrived(sequence, clock, at);
    }

    pub fn connection(&mut self, stats: &PeerStats, estimating: bool) {
        let pair = stats.selected_candidate_pair.as_ref();
        self.sample = Some(Counters {
            timestamp: self.seconds(stats.timestamp),
            rtt_milliseconds: pair
                .and_then(|pair| pair.current_round_trip_time)
                .map(|rtt| rtt.as_secs_f64() * 1000.0),
            available_outgoing_bits_per_second: stats
                .bwe_tx
                .filter(|_| estimating)
                .map(|bitrate| bitrate.as_f64()),
            ..Counters::default()
        });
    }

    pub fn incoming(&mut self, stats: &MediaIngressStats) {
        let (Some(sample), Some(received)) = (&mut self.sample, &self.received) else {
            return;
        };
        if stats.mid != self.audio {
            return;
        }
        let expected = received.last - received.first + 1;
        sample.inbound.audio = Some(Inbound {
            received: received.packets,
            lost: Some(expected as i64 - received.packets as i64),
            jitter: Some(received.jitter / AUDIO_CLOCK),
        });
    }

    pub fn outgoing(&mut self, stats: &MediaEgressStats, departures: &Departures) {
        let at = self.seconds(stats.timestamp);
        let Some(sample) = &mut self.sample else {
            return;
        };
        let (clock, report, outbound) = if stats.mid == self.audio {
            let reports = &mut sample.receiver_reports;
            (AUDIO_CLOCK, &mut reports.audio, &mut sample.outbound.audio)
        } else {
            let reports = &mut sample.receiver_reports;
            (VIDEO_CLOCK, &mut reports.video, &mut sample.outbound.video)
        };
        *report = stats
            .loss
            .zip(stats.remote.as_ref())
            .map(|(lost, remote)| ReceiverReport {
                timestamp: at,
                fraction_lost: Some(lost.into()),
                jitter: Some(f64::from(remote.jitter) / clock),
            });
        *outbound = Some(Outbound {
            packets: stats.packets,
            retransmitted_packets: stats.packets.checked_sub(departures.sent),
            bytes: stats.bytes,
            target_bitrate: None,
            total_send_delay: Some(departures.delay.as_secs_f64()),
        });
    }

    pub fn change(&mut self) -> Option<bool> {
        let sample = self.sample.take()?;
        let now = (sample.timestamp * 1e9) as u64;
        self.network.sample(now, Some(sample));
        let slow = self.network.slow();
        (slow != std::mem::replace(&mut self.slow, slow)).then_some(slow)
    }

    fn seconds(&self, at: Instant) -> f64 {
        at.saturating_duration_since(self.started).as_secs_f64()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use str0m::bwe::Bitrate;
    use str0m::net::Protocol;
    use str0m::stats::{CandidatePairStats, CandidateStats, RemoteIngressStats};

    struct Feed {
        started: Instant,
        monitor: NetworkMonitor,
        ticks: u64,
    }

    impl Feed {
        fn new() -> Self {
            let started = Instant::now();
            Self {
                started,
                monitor: NetworkMonitor::new(Mid::from("a"), started),
                ticks: 0,
            }
        }

        fn begin(&mut self, rtt: Option<u64>) -> Instant {
            self.begin_estimating(rtt, None)
        }

        fn begin_estimating(&mut self, rtt: Option<u64>, available: Option<u64>) -> Instant {
            self.ticks += 1;
            let timestamp = self.started + INTERVAL * self.ticks as u32;
            let side = CandidateStats {
                addr: "127.0.0.1:9".parse().unwrap(),
            };
            let stats = PeerStats {
                peer_bytes_rx: 0,
                peer_bytes_tx: 0,
                bytes_rx: 0,
                bytes_tx: 0,
                timestamp,
                bwe_tx: Some(Bitrate::bps(available.unwrap_or(1))),
                egress_loss_fraction: None,
                ingress_loss_fraction: None,
                rtt: None,
                selected_candidate_pair: Some(CandidatePairStats {
                    protocol: Protocol::Udp,
                    local: side.clone(),
                    remote: side,
                    current_round_trip_time: rtt.map(Duration::from_millis),
                    total_round_trip_time: Duration::ZERO,
                    responses_received: 0,
                }),
            };
            self.monitor.connection(&stats, available.is_some());
            timestamp
        }

        fn video(&mut self, timestamp: Instant, packets: u64, departures: &Departures, loss: Option<f32>, jitter: u32) {
            self.monitor.outgoing(
                &MediaEgressStats {
                    mid: Mid::from("v"),
                    rid: None,
                    bytes: packets * 1000,
                    packets,
                    firs: 0,
                    plis: 0,
                    nacks: 0,
                    rtt: None,
                    loss,
                    timestamp,
                    remote: Some(RemoteIngressStats {
                        jitter,
                        maximum_sequence_number: packets.into(),
                        packets_lost: 0,
                    }),
                },
                departures,
            );
        }

        fn audio(&mut self, timestamp: Instant) {
            self.monitor.incoming(&MediaIngressStats {
                mid: Mid::from("a"),
                rid: None,
                bytes: 1,
                packets: 1,
                firs: 0,
                plis: 0,
                nacks: 0,
                jitter: u32::MAX,
                rtt: None,
                loss: None,
                timestamp,
                remote: None,
            });
        }
    }

    fn packet(kind: u8, sequence: u16, ssrc: u32) -> Vec<u8> {
        let mut packet = vec![0x80, kind];
        packet.extend(sequence.to_be_bytes());
        packet.extend([0; 4]);
        packet.extend(ssrc.to_be_bytes());
        packet.extend([0; 20]);
        packet
    }

    fn departed(packets: u64) -> Departures {
        Departures {
            sent: packets,
            ..Departures::new(Some(7))
        }
    }

    fn changes(count: u64, mut tick: impl FnMut(&mut Feed, u64)) -> Vec<Option<bool>> {
        let mut feed = Feed::new();
        (0..count)
            .map(|index| {
                tick(&mut feed, index);
                feed.monitor.change()
            })
            .collect()
    }

    #[test]
    fn only_changes_are_reported() {
        let result = changes(9, |feed, index| {
            feed.begin(Some(if index < 3 { 250 } else { 20 }));
        });
        let mut expected = vec![None; 9];
        expected[2] = Some(true);
        expected[7] = Some(false);
        assert_eq!(result, expected);
        assert_eq!(Feed::new().monitor.change(), None);
    }

    #[test]
    fn resent_packets_and_receiver_reports_are_converted() {
        let slow = [None, None, None, Some(true)];
        let healthy = [None; 4];
        let resent = |share: u64| {
            changes(4, move |feed, index| {
                let at = feed.begin(None);
                feed.video(at, index * 100 + 1, &departed(index * (100 - share) + 1), None, 0);
            })
        };
        assert_eq!(resent(5), slow);
        assert_eq!(resent(4), healthy);
        let reported = |loss: f32, jitter: u32| {
            changes(4, move |feed, index| {
                let at = feed.begin(None);
                let loss = (index > 0).then_some(loss);
                feed.video(at, index * 100 + 1, &departed(index * 100 + 1), loss, jitter);
            })
        };
        assert_eq!(reported(0.06, 0), slow);
        assert_eq!(reported(0.04, 4_499), healthy);
        assert_eq!(reported(0.0, 4_500), slow);
    }

    #[test]
    fn departures_measure_the_first_transmission_of_each_packet() {
        let start = Instant::now();
        let after = |milliseconds| start + Duration::from_millis(milliseconds);
        let mut departures = Departures::new(Some(7));
        for sequence in [65_535, 65_536, 65_537] {
            departures.queued(sequence, start);
        }
        departures.sent(&packet(102, 65_535, 8), after(10));
        departures.sent(&packet(200, 65_535, 7), after(10));
        departures.sent(&packet(102, 65_535, 7)[..11], after(10));
        assert_eq!((departures.sent, departures.delay), (0, Duration::ZERO));
        departures.sent(&packet(102, 65_535, 7), after(20));
        departures.sent(&packet(102, 65_535, 7), after(25));
        departures.sent(&packet(230, 0, 7), after(30));
        assert_eq!((departures.sent, departures.delay), (2, Duration::from_millis(50)));
        departures.sent(&packet(102, 1, 7), after(40));
        assert_eq!((departures.sent, departures.delay), (3, Duration::from_millis(90)));
        assert!(departures.waiting.is_empty());
    }

    #[test]
    fn a_growing_queue_above_the_estimate_is_slow() {
        let queueing = |estimate: Option<u64>, growth: u64| {
            changes(5, move |feed, index| {
                let at = feed.begin_estimating(None, estimate);
                let delay = 60 + (0..index).map(|sample| 100 * (60 + growth * sample)).sum::<u64>();
                let departures = Departures {
                    delay: Duration::from_millis(delay),
                    ..departed(index * 100 + 1)
                };
                feed.video(at, index * 100 + 1, &departures, None, 0);
            })
        };
        let mut slow = vec![None; 5];
        slow[4] = Some(true);
        assert_eq!(queueing(Some(700_000), 10), slow);
        assert_eq!(queueing(Some(900_000), 10), [None; 5]);
        assert_eq!(queueing(Some(700_000), 0), [None; 5]);
        assert_eq!(queueing(None, 10), [None; 5]);
    }

    fn heard(count: u64, spacing: u64, mut delay: impl FnMut(u64) -> Option<u64>) -> Vec<Option<bool>> {
        changes(count, move |feed, index| {
            let packets = 1_000 / spacing;
            for packet in index * packets..(index + 1) * packets {
                if let Some(late) = delay(packet) {
                    let at = feed.started + Duration::from_millis(packet * spacing + late);
                    let clock = ((packet * spacing * 48) as u32).wrapping_sub(48_000);
                    feed.monitor.audio_received(9, packet, clock, at);
                }
            }
            let at = feed.begin(None);
            feed.audio(at);
        })
    }

    #[test]
    fn missing_audio_packets_are_converted() {
        let missing = |step: u64| heard(4, 20, move |packet| (packet % step != 1).then_some(0));
        assert_eq!(missing(10), [None, None, None, Some(true)]);
        assert_eq!(missing(25), [None; 4]);
    }

    #[test]
    fn the_jitter_threshold_holds_for_100_ms_packets() {
        let swinging = |late: u64| heard(8, 100, move |packet| Some(packet % 2 * late));
        let slow = swinging(60);
        assert_eq!(slow.iter().flatten().collect::<Vec<_>>(), [&true]);
        assert_eq!(swinging(45), [None; 8]);
    }

    #[test]
    fn one_jitter_spike_never_becomes_slow() {
        let spikes = (100..350).flat_map(|first| [1_000, 2_000, 3_000].map(|stall| (first, stall)));
        for (first, stall) in spikes {
            let spike = heard(18, 20, move |packet| {
                let released = first + stall / 20;
                Some(if packet < first { 0 } else { released.saturating_sub(packet) * 20 })
            });
            assert_eq!(spike, [None; 18], "{stall} ms at packet {first}");
        }
    }

    #[test]
    fn a_timestamp_jump_leaves_the_jitter_alone() {
        let at = Instant::now();
        let after = |jump: i32| {
            let mut monitor = NetworkMonitor::new(Mid::from("a"), at);
            monitor.audio_received(9, 1, 0, at);
            monitor.audio_received(9, 2, jump as u32, at);
            monitor.audio_received(9, 3, (jump as u32).wrapping_add(960), at + Duration::from_millis(20));
            monitor.received.unwrap().jitter
        };
        assert_eq!((after(450_000), after(-450_000), after(1 << 30)), (0.0, 0.0, 0.0));
        assert!(after(449_999) > 26_000.0);
        assert!(after(-449_999) > 26_000.0);
    }

    #[test]
    fn a_new_audio_stream_starts_over() {
        let at = Instant::now();
        let mut monitor = NetworkMonitor::new(Mid::from("a"), at);
        monitor.audio_received(9, 70_000, 0, at);
        monitor.audio_received(9, 70_001, 0, at + Duration::from_millis(20));
        monitor.audio_received(9, 70_002, 48_000, at + Duration::from_millis(20));
        monitor.audio_received(10, 5, 7, at + Duration::from_millis(40));
        monitor.audio_received(10, 6, 967, at + Duration::from_millis(60));
        let received = monitor.received.unwrap();
        assert_eq!((received.first, received.last, received.packets, received.jitter), (5, 6, 2, 0.0));
    }

    #[test]
    fn a_reordered_packet_leaves_the_jitter_alone() {
        let at = Instant::now();
        let mut monitor = NetworkMonitor::new(Mid::from("a"), at);
        for (sequence, clock, milliseconds) in [(1, 0, 0), (3, 1_920, 40), (2, 960, 900), (4, 2_880, 60)] {
            monitor.audio_received(9, sequence, clock, at + Duration::from_millis(milliseconds));
        }
        let received = monitor.received.unwrap();
        assert_eq!((received.packets, received.jitter), (4, 0.0));
    }
}
