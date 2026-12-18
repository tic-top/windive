use crate::packetizer::{encoded, packetize};
use crate::{
    audio::{Decoder, Encoder},
    session::Session,
};
use base64::prelude::*;
use serde::Deserialize;
use serde_json::{Value, json};
use std::io::{self, BufRead, Read, Write};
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

#[derive(Deserialize)]
#[serde(
    tag = "type",
    rename_all = "camelCase",
    rename_all_fields = "camelCase",
    deny_unknown_fields
)]
enum Command {
    Answer {
        sdp: String,
        session_id: Option<String>,
    },
    Data {
        text: String,
    },
    Outbound {
        id: String,
        request: Value,
    },
    Audio {
        opus: String,
        timestamp: u32,
    },
    Pcm {
        samples: String,
        timestamp: u32,
    },
    Encoded {
        annex_b: String,
        timestamp_us: u64,
    },
    Captured {
        annex_b: String,
        capture_ntp_us: u64,
        submitted_us: i64,
        display_us: i64,
    },
    Video {
        annex_b: String,
        timestamp: u32,
        capture: u64,
        submitted_us: i64,
        display_us: i64,
        view: Option<[u8; 10]>,
    },
    Close,
}

fn emit(event: Value) -> Result<()> {
    let mut output = io::stdout().lock();
    writeln!(output, "{event}")?;
    output.flush()?;
    Ok(())
}

fn read_commands() -> mpsc::Receiver<std::result::Result<Command, &'static str>> {
    let (sender, receiver) = mpsc::sync_channel(2);
    std::thread::spawn(move || {
        let mut input = io::stdin().lock();
        let mut line = Vec::new();
        loop {
            line.clear();
            match input
                .by_ref()
                .take(12 * 1024 * 1024)
                .read_until(b'\n', &mut line)
            {
                Ok(0) => break,
                Ok(_) if line.ends_with(b"\n") => {
                    let command = serde_json::from_slice(&line).map_err(|_| "invalid command");
                    if sender.send(command).is_err() {
                        break;
                    }
                }
                _ => {
                    let _ = sender.send(Err("incomplete or oversized command"));
                    break;
                }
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
}

impl Track {
    fn negotiated(rtc: &Rtc, mid: Mid, codec: Codec, direction: Direction) -> Result<Self> {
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
        Ok(Self {
            mid,
            payload,
            sequence: 1,
            last_timestamp: None,
        })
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
            "--help" => {
                println!(
                    "windive-rtc [--bind LOCAL_IP|auto] [--recv-audio-only|--duplex] [--pcm-output] [--no-video] [--linux-view]\nJSON lines on stdin/stdout; loopback only by default"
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
    let mut config = Rtc::builder()
        .clear_codecs()
        .enable_opus(true, false)
        .set_rtp_mode(true)
        .set_sctp_max_message_size(65536);
    config
        .codec_config()
        .add_h264(102.into(), None, true, 0x42e02a);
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
    let (answer, session_id) = match commands.recv_timeout(Duration::from_secs(30)) {
        Ok(Ok(Command::Answer { sdp, session_id })) => {
            (SdpAnswer::from_sdp_string(&sdp)?, session_id)
        }
        Ok(Ok(Command::Close)) | Err(mpsc::RecvTimeoutError::Disconnected) => return Ok(()),
        _ => return Err("expected an SDP answer within 30s".into()),
    };
    if linux_view && session_id.is_none() {
        return Err("Linux view requires session ID verification".into());
    }
    rtc.sdp_api().accept_answer(pending, answer)?;
    let mut session = session_id
        .map(|id| Session::start(id, audio_direction.is_sending()))
        .transpose()?;
    let mut encoder = audio_direction
        .is_sending()
        .then(Encoder::new)
        .transpose()?;
    let mut decoder = pcm_output.then(Decoder::new).transpose()?;
    let mut audio = Track::negotiated(&rtc, audio_mid, Codec::Opus, audio_direction)?;
    let mut video = video_mid
        .map(|mid| Track::negotiated(&rtc, mid, Codec::H264, Direction::SendOnly))
        .transpose()?;
    let mut ready = false;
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
                continue;
            }
            Output::Event(event) => {
                match event {
                    Event::ChannelOpen(id, _) if id == channel => {
                        ready = true;
                        emit(json!({"type":"ready"}))?;
                    }
                    Event::ChannelData(message) if message.id == channel && !message.binary => {
                        let text = String::from_utf8(message.data)?;
                        let mut event = json!({"type":"data", "text":text});
                        if let Some(session) = &mut session {
                            event["state"] = session.server(&text)?;
                        }
                        emit(event)?;
                    }
                    Event::RtpPacket(packet)
                        if ready && packet.header.payload_type == audio.payload =>
                    {
                        let timestamp = packet.header.timestamp;
                        if let Some(decoder) = &mut decoder {
                            if let Some((timestamp, samples)) =
                                decoder.decode_rtp(&packet.header, &packet.payload)
                            {
                                emit(
                                    json!({"type":"playback", "samples":BASE64_STANDARD.encode(samples), "timestamp":timestamp}),
                                )?;
                            }
                        } else {
                            emit(
                                json!({"type":"audio", "opus":BASE64_STANDARD.encode(&packet.payload), "timestamp":timestamp}),
                            )?;
                        }
                    }
                    Event::KeyframeRequest(_) if ready => emit(json!({"type":"keyframe"}))?,
                    Event::ChannelClose(id) if id == channel => return Err("channel closed".into()),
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
        match commands.try_recv() {
            Ok(Ok(Command::Close)) | Err(TryRecvError::Disconnected) => return Ok(()),
            Err(TryRecvError::Empty) => {}
            Ok(command) => {
                if !ready {
                    return Err("wait for ready before sending media or data".into());
                }
                let mut send = |text: String| -> Result<()> {
                    if text.len() > 65536
                        || !rtc
                            .channel(channel)
                            .ok_or("not open")?
                            .write(false, text.as_bytes())?
                    {
                        return Err("data message not queued".into());
                    }
                    Ok(())
                };
                match command? {
                    Command::Data { text } => send(text)?,
                    Command::Outbound { id, request } => {
                        send(
                            session
                                .as_mut()
                                .ok_or("no session")?
                                .outbound(id, request)?,
                        )?;
                    }
                    Command::Audio { opus, timestamp } => {
                        let payload = BASE64_STANDARD.decode(opus)?;
                        if !audio_direction.is_sending() || !(1..=1200).contains(&payload.len()) {
                            return Err("invalid Opus packet or direction".into());
                        }
                        audio.send(&mut rtc, timestamp, vec![payload], false)?;
                    }
                    Command::Pcm { samples, timestamp } => {
                        let encoder = encoder.as_mut().ok_or("audio is receive-only")?;
                        let packet = encoder.encode(&BASE64_STANDARD.decode(samples)?)?;
                        audio.send(&mut rtc, timestamp, vec![packet], false)?;
                    }
                    Command::Encoded {
                        annex_b,
                        timestamp_us,
                    } => {
                        let packets = encoded(&BASE64_STANDARD.decode(annex_b)?)?;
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
                        let packets = packetize(
                            &BASE64_STANDARD.decode(annex_b)?,
                            capture,
                            submitted_us,
                            display_us,
                            None,
                        )?;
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
                        let frame = BASE64_STANDARD.decode(annex_b)?;
                        let packets = packetize(
                            &frame,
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
