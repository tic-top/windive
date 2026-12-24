use crate::health::{IceHealth, IceState};
use crate::ipc::{self, Command, emit};
use crate::network::{self, Departures, NetworkMonitor};
use crate::outflow::Outflow;
use crate::packetizer::{encoded, packetize};
use crate::{
    audio::{Decoder, Encoder},
    rate,
    recorder::{Recorder, Request},
    session::Session,
};
use SkydiveCore::reservation::refusal;
use serde_json::json;
use std::io;
use std::net::{IpAddr, Ipv4Addr, UdpSocket};
use std::sync::mpsc::{self, TryRecvError};
use std::time::{Duration, Instant};
use str0m::change::SdpAnswer;
use str0m::channel::ChannelConfig;
use str0m::format::Codec;
use str0m::media::{Direction, MediaKind, Mid, Pt};
use str0m::net::{Protocol, Receive};
use str0m::rtp::RtpWrite;
use str0m::{Candidate, Event, IceConnectionState, Input, Output, Rtc};

type Result<T> = std::result::Result<T, Box<dyn std::error::Error>>;

fn read_commands() -> mpsc::Receiver<io::Result<Command>> {
    let (sender, receiver) = mpsc::sync_channel(2);
    std::thread::spawn(move || {
        let mut input = io::stdin().lock();
        while let Some(command) = ipc::read(&mut input).transpose() {
            let failed = command.is_err();
            if sender.send(command).is_err() || failed {
                break;
            }
        }
    });
    receiver
}

struct Track {
    mid: Mid,
    payload: Pt,
    sequence: u64,
    last_timestamp: Option<u32>,
    departures: Departures,
}

impl Track {
    fn negotiated(rtc: &mut Rtc, mid: Mid, codec: Codec, direction: Direction) -> Result<Self> {
        let media = rtc.media(mid).ok_or("missing media")?;
        if media.direction() != direction
            && !(codec == Codec::Opus
                && direction == Direction::RecvOnly
                && media.direction() == Direction::Inactive)
        {
            return Err(format!("unexpected {codec:?} direction {:?}", media.direction()).into());
        }
        let payload = rtc
            .codec_config()
            .find(|params| {
                params.spec().codec == codec && media.remote_pts().contains(&params.pt())
            })
            .ok_or("no matching codec")?
            .pt();
        let ssrc = rtc
            .direct_api()
            .stream_tx_by_mid(mid, None)
            .map(|stream| *stream.ssrc());
        Ok(Self {
            mid,
            payload,
            sequence: 1,
            last_timestamp: None,
            departures: Departures::new(ssrc),
        })
    }

    fn unpace(&self, rtc: &mut Rtc) -> Result<()> {
        rtc.direct_api()
            .stream_tx_by_mid(self.mid, None)
            .ok_or("missing sender")?
            .set_unpaced(true);
        Ok(())
    }

    fn send(
        &mut self,
        rtc: &mut Rtc,
        timestamp: u32,
        packets: Vec<Vec<u8>>,
        video: bool,
    ) -> Result<()> {
        if self
            .last_timestamp
            .is_some_and(|last| timestamp.wrapping_sub(last) as i32 <= 0)
        {
            if video {
                return Ok(());
            }
            return Err("non-increasing RTP timestamp".into());
        }
        let now = Instant::now();
        let mut direct = rtc.direct_api();
        let stream = direct
            .stream_tx_by_mid(self.mid, None)
            .ok_or("missing sender")?;
        let count = packets.len();
        for (index, payload) in packets.into_iter().enumerate() {
            let packet = RtpWrite::new(self.payload, self.sequence.into(), timestamp, now, payload)
                .marker(if video {
                    index + 1 == count
                } else {
                    self.last_timestamp
                        .is_none_or(|last| timestamp.wrapping_sub(last) > 960)
                })
                .nackable(video);
            stream.write_rtp(packet);
            self.departures.queued(self.sequence, now);
            self.sequence += 1;
        }
        self.last_timestamp = Some(timestamp);
        Ok(())
    }
}

fn route_address() -> io::Result<IpAddr> {
    let route = UdpSocket::bind((Ipv4Addr::UNSPECIFIED, 0))?;
    route.connect((Ipv4Addr::new(192, 0, 2, 1), 9))?;
    Ok(route.local_addr()?.ip())
}

fn rtp_clock(timestamp_us: u64) -> u32 {
    (u128::from(timestamp_us) * 9 / 100) as u32
}

pub fn run() -> Result<()> {
    let mut arguments = std::env::args().skip(1);
    let mut address = IpAddr::V4(Ipv4Addr::LOCALHOST);
    let mut recv_only = false;
    let mut duplex = false;
    let mut pcm_output = false;
    let mut no_video = false;
    let mut linux_view = false;
    let mut ice_events = false;
    let mut rate_events = false;
    let mut reserved = false;
    while let Some(option) = arguments.next() {
        match option.as_str() {
            "--bind" => {
                address = match arguments.next().ok_or("missing local IP")?.as_str() {
                    "auto" => route_address()?,
                    local => local.parse()?,
                }
            }
            "--recv-audio-only" => recv_only = true,
            "--duplex" => duplex = true,
            "--pcm-output" => pcm_output = true,
            "--linux-view" => linux_view = true,
            "--no-video" => no_video = true,
            "--ice-events" => ice_events = true,
            "--rate-events" => rate_events = true,
            "--reserve" => reserved = true,
            "--help" => {
                println!(
                    "windive-rtc [--bind LOCAL_IP|auto] [--recv-audio-only|--duplex] [--pcm-output] [--no-video] [--linux-view] [--ice-events] [--rate-events] [--reserve]\nBinary frames on stdin/stdout; loopback only by default"
                );
                return Ok(());
            }
            _ => return Err("unknown option; see --help".into()),
        }
    }
    if recv_only && duplex {
        return Err("conflicting audio directions".into());
    }
    let audio_direction = if recv_only || (linux_view && !duplex) {
        Direction::RecvOnly
    } else {
        Direction::SendRecv
    };
    if address.is_unspecified() || address.is_multicast() {
        return Err("bind a specific local interface".into());
    }
    let socket = UdpSocket::bind((address, 0))?;
    let local = socket.local_addr()?;
    let report =
        (std::env::var("WINDIVE_VIDEO_STATS").as_deref() == Ok("1") && !no_video && !linux_view)
            .then(|| {
                let (tx, rx) = mpsc::sync_channel::<serde_json::Value>(1);
                std::thread::spawn(move || {
                    use std::io::Write;
                    for value in rx {
                        if writeln!(io::stderr(), "video-stats-v1 {value}").is_err() {
                            break;
                        }
                    }
                });
                tx
            });
    let mut config = Rtc::builder()
        .clear_codecs()
        .enable_opus(true, false)
        .set_rtp_mode(true)
        .set_stats_interval((report.is_some() || ice_events).then_some(network::INTERVAL))
        .set_sctp_max_message_size(65536);
    if rate_events && !no_video {
        config = rate::estimating(config);
    }
    config
        .codec_config()
        .add_h264(102.into(), None, true, 0x42e034);
    let mut rtc = config.build(Instant::now());
    rtc.add_local_candidate(Candidate::host(local, "udp")?)
        .ok_or("invalid local candidate")?;
    let mut negotiation = rtc.sdp_api();
    let audio_mid = negotiation.add_media(MediaKind::Audio, audio_direction, None, None, None);
    let video_mid = (!no_video)
        .then(|| negotiation.add_media(MediaKind::Video, Direction::SendOnly, None, None, None));
    let channel = negotiation.add_channel_with_config(ChannelConfig {
        negotiated: Some(0),
        ..Default::default()
    });
    let (offer, pending) = negotiation.apply().ok_or("no SDP offer")?;
    let sdp = offer.to_sdp_string();
    if linux_view {
        emit(json!({"type":"offer", "request":Session::linux_offer(&sdp)?}))?;
    } else {
        emit(json!({"type":"offer", "sdp":sdp}))?;
    }
    let commands = read_commands();
    let first = if reserved {
        commands.recv().map_err(mpsc::RecvTimeoutError::from)
    } else {
        commands.recv_timeout(Duration::from_secs(30))
    };
    let (answer, session_id) = match first {
        Ok(Ok(Command::Answer { sdp, session_id })) => {
            (SdpAnswer::from_sdp_string(&sdp)?, session_id)
        }
        Ok(Ok(Command::Close)) | Err(mpsc::RecvTimeoutError::Disconnected) => return Ok(()),
        _ => return Err("expected an SDP answer within 30s".into()),
    };
    if linux_view && session_id.is_none() {
        return Err("Linux view requires session ID verification".into());
    }
    let feedback = rate::negotiated(&answer.to_sdp_string());
    rtc.sdp_api().accept_answer(pending, answer)?;
    let mut session = session_id
        .map(|id| Session::start(id, audio_direction.is_sending()))
        .transpose()?;
    let mut encoder = audio_direction
        .is_sending()
        .then(Encoder::new)
        .transpose()?;
    let mut decoder = pcm_output.then(Decoder::new).transpose()?;
    let mut listener = None;
    let mut recorder: Option<Recorder> = None;
    let mut audio = Track::negotiated(&mut rtc, audio_mid, Codec::Opus, audio_direction)?;
    let mut video = video_mid
        .map(|mid| Track::negotiated(&mut rtc, mid, Codec::H264, Direction::SendOnly))
        .transpose()?;
    let mut ready = false;
    let mut checking = reserved;
    let mut health = IceHealth::default();
    let mut outflow = Outflow::default();
    let mut monitor = ice_events.then(|| NetworkMonitor::new(audio_mid, Instant::now()));
    let estimating = rate_events && video.is_some() && feedback;
    let mut estimate = estimating.then_some(rate::START);
    if !estimating && let Some(video) = &video {
        video.unpace(&mut rtc)?;
    }
    let deadline = Instant::now() + Duration::from_secs(30);
    let mut buffer = [0; 65536];
    loop {
        let timeout = match rtc.poll_output()? {
            Output::Transmit(packet) => {
                if packet.source != local {
                    return Err("unknown ICE source".into());
                }
                if address.is_loopback() != packet.destination.ip().is_loopback() {
                    continue;
                }
                socket.send_to(&packet.contents, packet.destination)?;
                let now = Instant::now();
                health.sent(packet.destination, &packet.contents, now);
                for track in std::iter::once(&mut audio).chain(&mut video) {
                    track.departures.sent(&packet.contents, now);
                }
                continue;
            }
            Output::Event(event) => {
                match event {
                    Event::PeerStats(stats) if ready => {
                        if let Some(monitor) = &mut monitor {
                            monitor.connection(&stats, estimating);
                        }
                    }
                    Event::MediaIngressStats(stats) if ready => {
                        if let Some(monitor) = &mut monitor {
                            monitor.incoming(&stats);
                        }
                    }
                    Event::MediaEgressStats(stats) if ready => {
                        let track = video
                            .as_ref()
                            .filter(|video| video.mid == stats.mid)
                            .unwrap_or(&audio);
                        if let Some(monitor) = &mut monitor {
                            monitor.outgoing(&stats, &track.departures);
                        }
                        if let Some(tx) = report.as_ref().filter(|_| Some(stats.mid) == video_mid) {
                            let remote = stats.remote.as_ref();
                            let _ = tx.try_send(json!({
                                "sequence":remote.map(|r| *r.maximum_sequence_number),
                                "jitterMs":remote.map(|r| f64::from(r.jitter) / 90.0),
                                "lost":remote.map(|r| r.packets_lost),
                                "lossPercent":stats.loss.map(|v| 100.0 * v),
                                "rttMs":stats.rtt.map(|r| r.as_secs_f64() * 1000.0),
                                "bytes":stats.bytes,
                                "packets":stats.packets
                            }));
                        }
                    }
                    Event::ChannelOpen(id, _) if id == channel => {
                        ready = true;
                        emit(json!({"type":"ready"}))?;
                        if let Some(bitrate) = estimate {
                            emit(json!({"type":"rate", "bitrate":bitrate}))?;
                        }
                    }
                    Event::ChannelData(message) if message.id == channel && !message.binary => {
                        let text = String::from_utf8(message.data)?;
                        if let Some(recorder) = &mut recorder {
                            recorder.event("server_event", &text);
                        }
                        let mut event = json!({"type":"data", "text":text});
                        if let Some(session) = &mut session {
                            event["state"] = session.server(&text)?;
                        }
                        emit(event)?;
                    }
                    Event::RtpPacket(packet)
                        if ready && packet.header.payload_type == audio.payload =>
                    {
                        if let Some(monitor) = &mut monitor {
                            monitor.audio_received(
                                *packet.header.ssrc,
                                *packet.seq_no,
                                packet.header.timestamp,
                                packet.timestamp,
                            );
                        }
                        let timestamp = packet.header.timestamp;
                        if let Some(decoder) = &mut decoder {
                            if let Some((timestamp, samples)) =
                                decoder.decode_rtp(&packet.header, &packet.payload)
                            {
                                if let Some(recorder) = &mut recorder {
                                    recorder.remote(timestamp, &samples);
                                }
                                ipc::playback(timestamp, &samples)?;
                            }
                        } else {
                            if let (Some(recorder), Some(listener)) =
                                (&mut recorder, &mut listener)
                                && let Some((timestamp, samples)) =
                                    Decoder::decode_rtp(listener, &packet.header, &packet.payload)
                            {
                                recorder.remote(timestamp, &samples);
                            }
                            ipc::audio(timestamp, &packet.payload)?;
                        }
                    }
                    Event::EgressBitrateEstimate(kind) => {
                        estimate = rate::available(&kind).or(estimate);
                        if let Some(bitrate) = estimate.filter(|_| ready) {
                            emit(json!({"type":"rate", "bitrate":bitrate}))?;
                        }
                    }
                    Event::KeyframeRequest(_) if ready => emit(json!({"type":"keyframe"}))?,
                    Event::ChannelClose(id) if id == channel => return Err("channel closed".into()),
                    Event::IceConnectionStateChange(
                        IceConnectionState::Connected | IceConnectionState::Completed,
                    ) => checking = false,
                    Event::Closed
                    | Event::IceConnectionStateChange(IceConnectionState::Disconnected) => {
                        return Err("peer disconnected".into());
                    }
                    _ => {}
                }
                continue;
            }
            Output::Timeout(instant) => instant,
        };
        if !ready && Instant::now() >= deadline {
            return Err("data channel 0 did not open".into());
        }
        if let Some(slow) = monitor.as_mut().and_then(NetworkMonitor::change) {
            emit(json!({"type":"network", "slow":slow}))?;
        }
        if ready {
            match health.update(Instant::now()) {
                Some(IceState::Failed) => return Err("peer disconnected".into()),
                Some(state) if ice_events => emit(json!({"type":"ice", "state":state.name()}))?,
                _ => {}
            }
        }
        if let Some(failure) = recorder.as_mut().and_then(Recorder::failure) {
            recorder = None;
            emit(json!({"type":"recordingFailed", "reason":failure.reason(), "message":failure.to_string()}))?;
        }
        if ready && outflow.flush(&mut rtc.channel(channel).ok_or("not open")?)? {
            continue;
        }
        match commands.try_recv() {
            Ok(Ok(Command::Close)) | Err(TryRecvError::Disconnected) => return Ok(()),
            Err(TryRecvError::Empty) => {}
            Ok(command) => {
                if !ready {
                    return Err("wait for ready before sending media or data".into());
                }
                match command? {
                    Command::Data { text } => {
                        if let Some(recorder) = &mut recorder {
                            recorder.event("client_event", &text);
                        }
                        outflow.event(text)?;
                    }
                    Command::History { text } => {
                        if let Some(recorder) = &mut recorder {
                            recorder.event("client_event", &text);
                        }
                        outflow.history(text)?;
                    }
                    Command::Record {
                        path,
                        microphone,
                        rotation_seconds,
                        opening,
                    } => {
                        if recorder.is_some() {
                            return Err("recording already started".into());
                        }
                        recorder = Some(Recorder::start(Request {
                            path,
                            microphone,
                            rotation_seconds,
                            opening,
                        }));
                        listener = (!pcm_output).then(Decoder::new).transpose()?;
                    }
                    Command::Finish { seconds } => {
                        drop(rtc);
                        if let Some(recorder) = recorder {
                            recorder.tail(&commands, seconds)?;
                        }
                        return Ok(());
                    }
                    Command::Outbound { id, request } => {
                        outflow.event(
                            session
                                .as_mut()
                                .ok_or("no session")?
                                .outbound(id, request)?,
                        )?;
                    }
                    Command::Audio { opus, timestamp } => {
                        if !audio_direction.is_sending() {
                            return Err("audio is receive-only".into());
                        }
                        audio.send(&mut rtc, timestamp, vec![opus], false)?;
                    }
                    Command::Pcm { samples, timestamp } => {
                        let encoder = encoder.as_mut().ok_or("audio is receive-only")?;
                        let packet = encoder.encode(&samples)?;
                        if let Some(recorder) = &mut recorder {
                            recorder.microphone(timestamp, &samples);
                        }
                        audio.send(&mut rtc, timestamp, vec![packet], false)?;
                    }
                    Command::Encoded {
                        annex_b,
                        timestamp_us,
                    } => {
                        let packets = encoded(&annex_b)?;
                        if let Some(recorder) = &mut recorder {
                            recorder.video(&annex_b, timestamp_us);
                        }
                        video.as_mut().ok_or("no video track")?.send(
                            &mut rtc,
                            rtp_clock(timestamp_us),
                            packets,
                            true,
                        )?;
                    }
                    Command::Captured {
                        annex_b,
                        capture_ntp_us,
                        submitted_us,
                        display_us,
                    } => {
                        let nanos = capture_ntp_us
                            .checked_mul(1000)
                            .ok_or("invalid capture time")?;
                        let (capture, _) = SkydiveCore::inspection::geometry::capture_time(nanos);
                        let packets = packetize(&annex_b, capture, submitted_us, display_us, None)?;
                        video.as_mut().ok_or("no video track")?.send(
                            &mut rtc,
                            rtp_clock(capture_ntp_us),
                            packets,
                            true,
                        )?;
                    }
                    Command::Video {
                        annex_b,
                        timestamp,
                        capture,
                        submitted_us,
                        display_us,
                        view,
                    } => {
                        let packets = packetize(
                            &annex_b,
                            capture,
                            submitted_us,
                            display_us,
                            view.as_ref().map(|bytes| bytes.as_slice()),
                        )?;
                        video
                            .as_mut()
                            .ok_or("no video track")?
                            .send(&mut rtc, timestamp, packets, true)?;
                    }
                    Command::VideoRate { maximum } => rate::seek(&mut rtc, maximum),
                    Command::Answer { .. } => return Err("answer already applied".into()),
                    Command::Close => return Ok(()),
                }
                continue;
            }
        }
        let wait = timeout
            .saturating_duration_since(Instant::now())
            .min(Duration::from_millis(3));
        if !wait.is_zero() {
            socket.set_read_timeout(Some(wait))?;
            match socket.recv_from(&mut buffer) {
                Ok((length, source)) => {
                    if address.is_loopback() != source.ip().is_loopback() {
                        continue;
                    }
                    if checking && let Some(code) = refusal(&buffer[..length]) {
                        emit(json!({"type":"refused", "code":code}))?;
                        return Ok(());
                    }
                    health.received(source, &buffer[..length], Instant::now());
                    if let Ok(contents) = buffer[..length].try_into() {
                        let incoming = Receive {
                            proto: Protocol::Udp,
                            source,
                            destination: local,
                            contents,
                        };
                        rtc.handle_input(Input::Receive(Instant::now(), incoming))?;
                    }
                    continue;
                }
                Err(error)
                    if matches!(
                        error.kind(),
                        io::ErrorKind::WouldBlock | io::ErrorKind::TimedOut
                    ) => {}
                Err(error) => return Err(error.into()),
            }
        }
        rtc.handle_input(Input::Timeout(Instant::now()))?;
    }
}

#[test]
fn capture_clock_preserves_the_low_32_bits() {
    let ntp_ms = 4_005_123_456_789_u64;
    assert_eq!(rtp_clock(ntp_ms * 1_000), (ntp_ms * 90) as u32);
    assert_eq!(rtp_clock(1_000_000), 90_000);
    assert_eq!(rtp_clock(1_000_011), 90_000);
    assert_eq!(rtp_clock(1_000_012), 90_001);
}
