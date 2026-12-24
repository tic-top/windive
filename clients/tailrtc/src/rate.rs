use SkydiveCore::capture::encoder::START_BITRATE;
use str0m::bwe::{Bitrate, BweKind};
use str0m::{Rtc, RtcConfig};

pub const START: u64 = START_BITRATE as u64;

pub fn negotiated(answer: &str) -> bool {
    answer
        .split("\nm=")
        .find(|section| section.starts_with("video"))
        .is_some_and(|section| section.contains("transport-cc"))
}

pub fn estimating(config: RtcConfig) -> RtcConfig {
    config
        .enable_bwe(Some(Bitrate::bps(START)))
        .set_bwe_smoothing(false)
}

pub fn available(kind: &BweKind) -> Option<u64> {
    match kind {
        BweKind::Twcc {
            estimate,
            can_probe: true,
        } => Some(estimate.as_u64()),
        _ => None,
    }
}

pub fn seek(rtc: &mut Rtc, maximum: u64) {
    rtc.bwe().set_bitrate(Bitrate::ZERO, Bitrate::bps(maximum));
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::VecDeque;
    use std::net::SocketAddr;
    use std::time::{Duration, Instant};
    use str0m::format::Codec;
    use str0m::media::{Direction, MediaKind, Mid, Pt};
    use str0m::net::{Protocol, Receive};
    use str0m::rtp::RtpWrite;
    use str0m::{Candidate, Event, Input, Output};

    #[test]
    fn only_video_feedback_enables_the_estimate() {
        let answer = |audio: &str, video: &str| {
            format!("v=0\r\nm=audio 9\r\n{audio}\r\nm=video 9\r\n{video}\r\nm=application 9\r\n")
        };
        let feedback = "a=rtcp-fb:102 transport-cc";
        assert!(negotiated(&answer("", feedback)));
        assert!(!negotiated(&answer(feedback, "a=rtcp-fb:102 nack pli")));
        assert!(!negotiated("v=0\r\nm=audio 9\r\n"));
    }

    const DELAY: Duration = Duration::from_millis(15);
    const QUEUE: Duration = Duration::from_millis(300);
    const FRAME: Duration = Duration::from_millis(16);

    struct Peer {
        rtc: Rtc,
        address: SocketAddr,
        arriving: VecDeque<(Instant, SocketAddr, Vec<u8>)>,
        wake: Instant,
    }

    impl Peer {
        fn new(start: Instant, port: u16, estimate: bool) -> Self {
            let mut config = Rtc::builder().clear_codecs().set_rtp_mode(true);
            if estimate {
                config = estimating(config);
            }
            config
                .codec_config()
                .add_h264(102.into(), None, true, 0x42e034);
            let mut rtc = config.build(start);
            let address = SocketAddr::from(([10, 0, 0, 1], port));
            rtc.add_local_candidate(Candidate::host(address, "udp").unwrap());
            Self {
                rtc,
                address,
                arriving: VecDeque::new(),
                wake: start,
            }
        }
    }

    struct Link {
        capacity: u64,
        free: Instant,
    }

    impl Link {
        fn deliver(&mut self, now: Instant, bytes: usize) -> Option<Instant> {
            let start = self.free.max(now);
            if start - now > QUEUE {
                return None;
            }
            self.free = start + Duration::from_nanos(bytes as u64 * 8_000_000_000 / self.capacity);
            Some(self.free + DELAY)
        }
    }

    struct Session {
        now: Instant,
        sender: Peer,
        receiver: Peer,
        link: Link,
        mid: Mid,
        payload: Pt,
        sequence: u64,
        timestamp: u32,
        estimate: Option<u64>,
        received: usize,
    }

    impl Session {
        fn connect(capacity: u64) -> Self {
            let now = Instant::now();
            let mut sender = Peer::new(now, 5000, true);
            let mut receiver = Peer::new(now, 6000, false);
            let mut offer = sender.rtc.sdp_api();
            let mid = offer.add_media(MediaKind::Video, Direction::SendOnly, None, None, None);
            let (offer, pending) = offer.apply().unwrap();
            let answer = receiver.rtc.sdp_api().accept_offer(offer).unwrap();
            sender.rtc.sdp_api().accept_answer(pending, answer).unwrap();
            let payload = sender
                .rtc
                .codec_config()
                .find(|params| params.spec().codec == Codec::H264)
                .unwrap()
                .pt();
            Self {
                now,
                sender,
                receiver,
                link: Link {
                    capacity,
                    free: now,
                },
                mid,
                payload,
                sequence: 1,
                timestamp: 0,
                estimate: None,
                received: 0,
            }
        }

        fn drain(&mut self, sending: bool) {
            loop {
                let (peer, other) = if sending {
                    (&mut self.sender, &mut self.receiver)
                } else {
                    (&mut self.receiver, &mut self.sender)
                };
                match peer.rtc.poll_output().unwrap() {
                    Output::Timeout(wake) => {
                        peer.wake = wake;
                        return;
                    }
                    Output::Transmit(packet) => {
                        let arrival = if sending {
                            self.link.deliver(self.now, packet.contents.len())
                        } else {
                            Some(self.now + DELAY)
                        };
                        if let Some(arrival) = arrival {
                            other.arriving.push_back((
                                arrival,
                                packet.source,
                                packet.contents.to_vec(),
                            ));
                        }
                    }
                    Output::Event(Event::EgressBitrateEstimate(kind)) => {
                        self.estimate = available(&kind).or(self.estimate);
                    }
                    Output::Event(Event::RtpPacket(packet)) => {
                        self.received += packet.payload.len()
                    }
                    Output::Event(_) => {}
                }
            }
        }

        fn send(&mut self, mut bytes: usize) {
            self.timestamp += 1440;
            let mut direct = self.sender.rtc.direct_api();
            let Some(stream) = direct.stream_tx_by_mid(self.mid, None) else {
                return;
            };
            while bytes > 0 {
                let size = bytes.min(1100);
                bytes -= size;
                stream.write_rtp(
                    RtpWrite::new(
                        self.payload,
                        self.sequence.into(),
                        self.timestamp,
                        self.now,
                        vec![0; size],
                    )
                    .marker(bytes == 0)
                    .nackable(true),
                );
                self.sequence += 1;
            }
        }

        fn run(&mut self, duration: Duration, maximum: u64) {
            let end = self.now + duration;
            let mut frame = self.now;
            while self.now < end {
                self.drain(true);
                self.drain(false);
                if self.now >= frame {
                    frame += FRAME;
                    if self.sender.rtc.is_connected() {
                        let bitrate = self.estimate.unwrap_or(maximum).min(maximum);
                        self.send((bitrate * FRAME.as_millis() as u64 / 8000) as usize);
                        self.drain(true);
                    }
                }
                self.now = (self.now + Duration::from_micros(500)).min(end);
                for sending in [true, false] {
                    while let Some(input) = self.due(sending) {
                        input.unwrap();
                        self.drain(sending);
                    }
                }
            }
        }

        fn due(&mut self, sending: bool) -> Option<Result<(), str0m::error::RtcError>> {
            let peer = if sending {
                &mut self.sender
            } else {
                &mut self.receiver
            };
            if peer
                .arriving
                .front()
                .is_some_and(|(arrival, ..)| *arrival <= self.now)
            {
                let (_, source, contents) = peer.arriving.pop_front()?;
                let receive = Receive {
                    proto: Protocol::Udp,
                    source,
                    destination: peer.address,
                    contents: contents.as_slice().try_into().unwrap(),
                };
                return Some(peer.rtc.handle_input(Input::Receive(self.now, receive)));
            }
            (peer.wake <= self.now).then(|| {
                peer.wake = self.now + Duration::from_secs(1);
                peer.rtc.handle_input(Input::Timeout(self.now))
            })
        }
    }

    fn settled(capacity: u64) -> u64 {
        let mut session = Session::connect(capacity);
        seek(&mut session.sender.rtc, 8_000_000);
        session.run(Duration::from_secs(20), 8_000_000);
        assert!(session.received > 0);
        session.estimate.unwrap()
    }

    #[test]
    fn estimate_follows_the_link() {
        str0m::crypto::from_feature_flags().install_process_default();
        let narrow = settled(1_000_000);
        let wide = settled(50_000_000);
        println!("narrow {narrow} wide {wide}");
        assert!((200_000..1_300_000).contains(&narrow), "{narrow}");
        assert!(wide >= 8_000_000, "{wide}");
    }
}
