use SkydiveCore::history::json::base64_decode;
use serde::Deserialize;
use std::collections::VecDeque;
use std::io;
use str0m::channel::Channel;

const TEXT_BACKLOG: usize = 0xffff;
const BINARY_BACKLOG: usize = 0x8018;
const EVENTS: usize = 256;
const MESSAGE_BYTES: usize = 65_536;

pub trait Wire {
    fn buffered(&mut self) -> usize;
    fn write(&mut self, message: &Message) -> io::Result<bool>;
}

impl Wire for Channel<'_> {
    fn buffered(&mut self) -> usize {
        self.buffered_amount()
    }

    fn write(&mut self, message: &Message) -> io::Result<bool> {
        Channel::write(self, message.binary, &message.bytes).map_err(io::Error::other)
    }
}

#[derive(Clone, Debug, PartialEq)]
pub struct Message {
    binary: bool,
    bytes: Vec<u8>,
}

#[derive(Deserialize)]
struct Page {
    binary: String,
}

impl Message {
    fn text(text: String) -> io::Result<Self> {
        Self::sized(false, text.into_bytes())
    }

    fn history(text: String) -> io::Result<Self> {
        match serde_json::from_str::<Page>(&text) {
            Ok(page) => Self::sized(true, base64_decode(&page.binary).unwrap_or_default()),
            Err(_) => Self::text(text),
        }
    }

    fn sized(binary: bool, bytes: Vec<u8>) -> io::Result<Self> {
        if !(1..=MESSAGE_BYTES).contains(&bytes.len()) {
            return Err(io::Error::other("data message not queued"));
        }
        Ok(Self { binary, bytes })
    }

    fn fits(&self, buffered: usize) -> bool {
        if self.binary {
            buffered + self.bytes.len() <= BINARY_BACKLOG
        } else {
            buffered <= TEXT_BACKLOG
        }
    }
}

#[derive(Default)]
pub struct Outflow {
    events: VecDeque<Message>,
    history: VecDeque<Message>,
}

impl Outflow {
    pub fn event(&mut self, text: String) -> io::Result<()> {
        if self.events.len() >= EVENTS {
            return Err(io::Error::other("data message not queued"));
        }
        self.events.push_back(Message::text(text)?);
        Ok(())
    }

    pub fn history(&mut self, text: String) -> io::Result<()> {
        self.history.push_back(Message::history(text)?);
        Ok(())
    }

    pub fn flush(&mut self, wire: &mut impl Wire) -> io::Result<bool> {
        if let Some(event) = self.events.front() {
            let sent = wire.write(event)?;
            if sent {
                self.events.pop_front();
            }
            return Ok(sent);
        }
        let Some(message) = self.history.front() else {
            return Ok(false);
        };
        let sent = message.fits(wire.buffered()) && wire.write(message)?;
        if sent {
            self.history.pop_front();
        }
        Ok(sent)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const CAPACITY: usize = 131_072;

    #[derive(Default)]
    struct Pipe {
        buffered: usize,
        written: Vec<Message>,
    }

    impl Wire for Pipe {
        fn buffered(&mut self) -> usize {
            self.buffered
        }

        fn write(&mut self, message: &Message) -> io::Result<bool> {
            if self.buffered + message.bytes.len() > CAPACITY {
                return Ok(false);
            }
            self.buffered += message.bytes.len();
            self.written.push(message.clone());
            Ok(true)
        }
    }

    fn drain(outflow: &mut Outflow, pipe: &mut Pipe) -> usize {
        std::iter::from_fn(|| outflow.flush(pipe).unwrap().then_some(())).count()
    }

    fn page(size: usize) -> String {
        let bytes = SkydiveCore::history::json::base64_encode(&vec![7; size]);
        format!(r#"{{"type":"memory.history.stream","event_id":"e","binary":"{bytes}"}}"#)
    }

    #[test]
    fn binary_messages_wait_for_an_empty_backlog() {
        let (mut outflow, mut pipe) = (Outflow::default(), Pipe::default());
        for _ in 0..3 {
            outflow.history(page(0x8018)).unwrap();
        }
        assert_eq!(drain(&mut outflow, &mut pipe), 1);
        pipe.buffered = 1;
        assert_eq!(drain(&mut outflow, &mut pipe), 0);
        pipe.buffered = 0;
        assert_eq!(drain(&mut outflow, &mut pipe), 1);
        assert!(pipe.written.iter().all(|message| message.binary && message.bytes == [7; 0x8018]));
    }

    #[test]
    fn text_pages_wait_until_64_kib_remain_and_events_go_first() {
        let (mut outflow, mut pipe) = (Outflow::default(), Pipe::default());
        for _ in 0..4 {
            outflow.history("x".repeat(43_800)).unwrap();
        }
        assert_eq!(drain(&mut outflow, &mut pipe), 2);
        pipe.buffered = 0x10000;
        assert_eq!(drain(&mut outflow, &mut pipe), 0);
        outflow.event("now".into()).unwrap();
        assert_eq!(drain(&mut outflow, &mut pipe), 1);
        assert_eq!(pipe.written.last().unwrap().bytes, b"now");
        pipe.buffered = 0xffff;
        assert_eq!(drain(&mut outflow, &mut pipe), 1);
    }

    #[test]
    fn a_full_channel_delays_events_and_oversized_messages_fail() {
        let (mut outflow, mut pipe) = (Outflow::default(), Pipe::default());
        for _ in 0..3 {
            outflow.event("x".repeat(65_536)).unwrap();
        }
        assert_eq!(drain(&mut outflow, &mut pipe), 2);
        pipe.buffered = 0;
        assert_eq!(drain(&mut outflow, &mut pipe), 1);
        assert!(outflow.event("x".repeat(65_537)).is_err());
        assert!(outflow.history(page(0)).is_err());
        for _ in 0..256 {
            outflow.event("x".into()).unwrap();
        }
        assert!(outflow.event("x".into()).is_err());
    }
}
