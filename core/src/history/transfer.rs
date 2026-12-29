use std::io::{self, Write};
use std::ops::Range;

use flate2::{Compression, write::GzEncoder};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};

use super::json::{self as j, Object};
use super::session::{CHUNK_BYTES, PAGE_BYTES};

const BLOCKS: i64 = 256;
pub const GZIP_STREAM: &str = "gzip-binary-v1";
const STREAM_HEADER_BYTES: usize = 24;
const STREAM_SLICE_BYTES: usize = 262_144;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Broken;

pub fn sha256_hex(bytes: &[u8]) -> String {
    Sha256::digest(bytes).iter().map(|byte| format!("{byte:02x}")).collect()
}

pub fn valid_attachment_id(id: &str) -> bool {
    id.len() == 64 && id.bytes().all(|byte| byte.is_ascii_digit() || (b'a'..=b'f').contains(&byte))
}

fn block(value: Option<&Value>) -> Option<Vec<u8>> {
    j::string(value).and_then(j::base64_decode).filter(|bytes| (1..=CHUNK_BYTES).contains(&bytes.len()))
}

fn blocks(bytes: &[u8], head: &Value, [index, count]: [&str; 2]) -> Vec<Value> {
    let total = bytes.len().div_ceil(CHUNK_BYTES);
    bytes
        .chunks(CHUNK_BYTES)
        .enumerate()
        .map(|(number, data)| {
            let mut event = head.clone();
            event[index] = number.into();
            event[count] = total.into();
            event["data"] = j::base64_encode(data).into();
            event
        })
        .collect()
}

#[derive(Clone, Debug)]
struct Partial {
    id: String,
    count: i64,
    next: i64,
    bytes: Vec<u8>,
}

#[derive(Clone, Debug, Default)]
pub struct Updates {
    current: Option<Partial>,
}

impl Updates {
    pub fn waiting(&self) -> bool {
        self.current.is_some()
    }

    pub fn receive(&mut self, event: &Object) -> Result<Option<Value>, Broken> {
        let update = event.get("update").filter(|value| !value.is_null());
        let chunk = event.get("chunk").filter(|value| !value.is_null());
        match (update, chunk) {
            (Some(update), None) if self.current.is_none() => Ok(Some(update.clone())),
            (None, Some(Value::Object(chunk))) => self.append(chunk),
            _ => Err(Broken),
        }
    }

    fn append(&mut self, chunk: &Object) -> Result<Option<Value>, Broken> {
        let id = j::string(chunk.get("update_id")).filter(|id| !id.is_empty()).ok_or(Broken)?;
        let count = j::integer(chunk.get("count")).filter(|count| (1..=BLOCKS).contains(count)).ok_or(Broken)?;
        let index = j::integer(chunk.get("index")).filter(|index| (0..count).contains(index)).ok_or(Broken)?;
        let bytes = block(chunk.get("data")).ok_or(Broken)?;
        let partial =
            self.current.get_or_insert_with(|| Partial { id: id.to_owned(), count, next: 0, bytes: Vec::new() });
        if partial.id != id || partial.count != count || partial.next != index {
            return Err(Broken);
        }
        partial.bytes.extend_from_slice(&bytes);
        partial.next += 1;
        if partial.next < count {
            return Ok(None);
        }
        let bytes = self.current.take().ok_or(Broken)?.bytes;
        let update: Value = serde_json::from_slice(&bytes).map_err(|_| Broken)?;
        if update["update_id"] == id { Ok(Some(update)) } else { Err(Broken) }
    }
}

#[derive(Clone, Debug)]
pub struct Download {
    update: String,
    remaining: Vec<(String, i64)>,
    transfer: String,
    count: Option<i64>,
    next: i64,
    bytes: Vec<u8>,
    pub received: Vec<(String, Vec<u8>)>,
}

impl Download {
    pub fn new(update: &str, mut files: Vec<(String, i64)>) -> Self {
        files.reverse();
        Self {
            update: update.to_owned(),
            remaining: files,
            transfer: String::new(),
            count: None,
            next: 0,
            bytes: Vec::new(),
            received: Vec::new(),
        }
    }

    pub fn waiting(&self) -> bool {
        !self.remaining.is_empty()
    }

    pub fn request(&mut self, transfer: String) -> Option<Value> {
        let (id, _) = self.remaining.last()?;
        self.transfer = transfer;
        self.count = None;
        self.next = 0;
        self.bytes.clear();
        Some(json!({"type": "memory.attachment.request", "transfer_id": self.transfer,
            "attachment_id": id, "update_id": self.update}))
    }

    pub fn matches(&self, event: &Object) -> bool {
        !self.transfer.is_empty()
            && j::string(event.get("transfer_id")) == Some(self.transfer.as_str())
            && self.remaining.last().is_some_and(|(id, _)| j::string(event.get("attachment_id")) == Some(id.as_str()))
    }

    pub fn append(&mut self, event: &Object) -> Result<bool, Broken> {
        if !self.matches(event) {
            return Err(Broken);
        }
        let size = self.remaining.last().ok_or(Broken)?.1;
        let index = j::integer(event.get("index")).ok_or(Broken)?;
        let count = j::integer(event.get("count")).ok_or(Broken)?;
        let bytes = block(event.get("data")).ok_or(Broken)?;
        let ordered = index == self.next
            && (1..=BLOCKS).contains(&count)
            && index < count
            && self.count.is_none_or(|prior| prior == count);
        let missing = size - self.bytes.len() as i64 - bytes.len() as i64;
        let left = count - index - 1;
        if !ordered || !(left..=left * CHUNK_BYTES as i64).contains(&missing) {
            return Err(Broken);
        }
        self.count = Some(count);
        self.next += 1;
        self.bytes.extend_from_slice(&bytes);
        if self.next < count {
            return Ok(false);
        }
        let (id, _) = self.remaining.pop().ok_or(Broken)?;
        if sha256_hex(&self.bytes) != id {
            return Err(Broken);
        }
        self.received.push((id, std::mem::take(&mut self.bytes)));
        Ok(true)
    }
}

pub fn unavailable(transfer: &str, attachment: &str) -> Value {
    json!({"type": "memory.attachment.unavailable", "transfer_id": transfer, "attachment_id": attachment})
}

pub fn upload(transfer: &str, attachment: &str, bytes: &[u8]) -> Vec<Value> {
    let head = json!({"type": "memory.attachment.chunk", "transfer_id": transfer, "attachment_id": attachment});
    blocks(bytes, &head, ["index", "count"])
}

pub fn page_ranges(sizes: &[usize]) -> Vec<Range<usize>> {
    let mut ranges: Vec<Range<usize>> = Vec::new();
    let mut size = 0;
    for (index, wire) in sizes.iter().enumerate() {
        match ranges.last_mut() {
            Some(range) if size + wire < PAGE_BYTES - 2 => {
                range.end = index + 1;
                size += wire + 1;
            }
            _ => {
                ranges.push(index..index + 1);
                size = *wire;
            }
        }
    }
    ranges
}

pub fn array<'a>(records: impl Iterator<Item = &'a [u8]>) -> Vec<u8> {
    let mut out = vec![b'['];
    for (index, record) in records.enumerate() {
        if index > 0 {
            out.push(b',');
        }
        out.extend_from_slice(record);
    }
    out.push(b']');
    out
}

fn stream_message(revision: i64, page: usize, number: usize, count: usize, chunk: &[u8]) -> Vec<u8> {
    let mut message = Vec::with_capacity(STREAM_HEADER_BYTES + chunk.len());
    message.extend_from_slice(&(revision as u64).to_be_bytes());
    message.extend_from_slice(&(page as u64).to_be_bytes());
    message.extend_from_slice(&(number as u32).to_be_bytes());
    message.extend_from_slice(&(count as u32).to_be_bytes());
    message.extend_from_slice(chunk);
    message
}

#[derive(Debug)]
enum Packing {
    Compressing { encoder: GzEncoder<Vec<u8>>, taken: usize },
    Sending { compressed: Vec<u8>, sent: usize },
}

impl Default for Packing {
    fn default() -> Self {
        Self::Compressing { encoder: GzEncoder::new(Vec::new(), Compression::fast()), taken: 0 }
    }
}

#[derive(Debug, Default)]
struct Stream {
    page: usize,
    packing: Packing,
    room: Option<i64>,
}

#[derive(Debug, Default)]
pub struct Pages {
    pub revision: i64,
    bodies: Vec<Vec<u8>>,
    first_history: usize,
    next: usize,
    stream: Option<Stream>,
}

impl Pages {
    pub fn new(revision: i64, bodies: Vec<Vec<u8>>) -> Self {
        Self { revision, bodies, first_history: 0, next: 0, stream: None }
    }

    pub fn with_history_from(self, first_history: usize) -> Self {
        Self { first_history, ..self }
    }

    pub fn is_empty(&self) -> bool {
        self.bodies.is_empty()
    }

    pub fn is_streaming(&self) -> bool {
        self.stream.is_some()
    }

    pub fn answer(&mut self, event: &Object, index: usize) -> Vec<Value> {
        if index == 0 && j::string(event.get("stream")) == Some(GZIP_STREAM) {
            self.next = self.bodies.len();
            self.stream = Some(Stream { room: j::integer(event.get("max_bytes")), ..Stream::default() });
            Vec::new()
        } else {
            self.send(index)
        }
    }

    pub fn stream(&mut self) -> io::Result<(Vec<Value>, bool)> {
        let mut messages = Vec::new();
        let mut budget = STREAM_SLICE_BYTES;
        while let Some(stream) = &mut self.stream {
            let Some(body) = self.bodies.get(stream.page) else {
                self.stream = None;
                break;
            };
            if budget == 0 {
                break;
            }
            match &mut stream.packing {
                Packing::Compressing { taken: 0, .. }
                    if stream.page >= self.first_history
                        && stream.room.is_some_and(|room| room < body.len() as i64) =>
                {
                    let message = stream_message(self.revision, stream.page, 0, 0, &[]);
                    messages.push(json!({"type": "memory.history.stream", "binary": j::base64_encode(&message)}));
                    self.stream = None;
                }
                Packing::Compressing { encoder, taken } => {
                    let slice = &body[*taken..body.len().min(*taken + budget)];
                    encoder.write_all(slice)?;
                    budget -= slice.len();
                    *taken += slice.len();
                    if *taken == body.len() {
                        encoder.try_finish()?;
                        let compressed = std::mem::take(encoder.get_mut());
                        stream.packing = Packing::Sending { compressed, sent: 0 };
                    }
                }
                Packing::Sending { compressed, sent } => {
                    let count = compressed.len().div_ceil(CHUNK_BYTES);
                    let chunk = &compressed[*sent * CHUNK_BYTES..compressed.len().min((*sent + 1) * CHUNK_BYTES)];
                    let message = stream_message(self.revision, stream.page, *sent, count, chunk);
                    messages.push(json!({"type": "memory.history.stream", "binary": j::base64_encode(&message)}));
                    budget = budget.saturating_sub(chunk.len());
                    *sent += 1;
                    if *sent == count {
                        let room = stream.room.map(|room| room.saturating_sub(compressed.len() as i64).max(0));
                        *stream = Stream { page: stream.page + 1, room, ..Stream::default() };
                    }
                }
            }
        }
        Ok((messages, self.stream.is_some()))
    }

    pub fn index(&self, event: &Object) -> Option<usize> {
        let index = j::integer(event.get("page_index")).and_then(|index| usize::try_from(index).ok())?;
        let limit = event.get("max_bytes");
        let known = j::integer(event.get("origin_revision")) == Some(self.revision)
            && index < self.bodies.len()
            && (j::missing(limit) || j::integer(limit).is_some());
        (known && (index == self.next || index + 1 == self.next)).then_some(index)
    }

    fn send(&mut self, index: usize) -> Vec<Value> {
        self.next = index + 1;
        let head = json!({"type": "memory.history.page", "origin_revision": self.revision, "page_index": index});
        blocks(&self.bodies[index], &head, ["chunk_index", "chunk_count"])
    }
}

#[cfg(test)]
mod tests {
    use std::io::Read;

    use flate2::read::GzDecoder;

    use super::*;

    fn noise(length: usize) -> Vec<u8> {
        let mut seed = Sha256::digest(b"page");
        let mut noise = Vec::new();
        while noise.len() < length {
            noise.extend_from_slice(&seed);
            seed = Sha256::digest(seed);
        }
        noise
    }

    #[test]
    fn stream_splits_each_compressed_page_into_32_kib_messages() {
        let noise = noise(100_000);
        let mut pages = Pages::new(0x0102_0304_0506_0708, vec![noise.clone(), b"[]".to_vec()]);
        let event = json!({"page_index": 0, "origin_revision": 0x0102_0304_0506_0708_i64, "stream": "gzip-binary-v1"});
        assert!(pages.answer(event.as_object().unwrap(), 0).is_empty());
        let (replies, more) = pages.stream().unwrap();
        assert!(!more && pages.stream().unwrap() == (Vec::new(), false));
        let messages: Vec<_> = replies.iter().map(|reply| j::base64_decode(reply["binary"].as_str().unwrap()).unwrap()).collect();
        assert_eq!(messages.iter().map(Vec::len).take(3).collect::<Vec<_>>(), [32_792; 3]);
        assert_eq!(messages.len(), 5);
        assert_eq!(messages[1][..24], [1, 2, 3, 4, 5, 6, 7, 8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 4]);
        assert_eq!(messages[4][8..24], [0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 1]);
        let compressed = messages[..4].iter().flat_map(|message| &message[24..]).copied().collect::<Vec<_>>();
        let mut body = Vec::new();
        GzDecoder::new(compressed.as_slice()).read_to_end(&mut body).unwrap();
        assert!(body == noise);
    }

    #[test]
    fn stream_pages_are_gzip_at_the_fastest_level() {
        let body = format!("[\"{}\"]", "page ".repeat(200)).into_bytes();
        let mut pages = Pages::new(1, vec![body.clone()]);
        let event = json!({"page_index": 0, "origin_revision": 1, "stream": "gzip-binary-v1"});
        assert!(pages.answer(event.as_object().unwrap(), 0).is_empty());
        let (replies, _) = pages.stream().unwrap();
        let message = j::base64_decode(replies[0]["binary"].as_str().unwrap()).unwrap();
        assert_eq!(message[24..27], [0x1f, 0x8b, 8]);
        assert_eq!(message[24 + 8], 4);
        assert!(message.len() - 24 < body.len() / 4);
    }

    #[test]
    fn a_large_history_streams_in_slices_of_at_most_256_kib() {
        let body = noise(1_000_000);
        let mut pages = Pages::new(1, vec![body.clone(), b"[]".to_vec()]);
        let event = json!({"page_index": 0, "origin_revision": 1, "stream": "gzip-binary-v1"});
        assert!(pages.answer(event.as_object().unwrap(), 0).is_empty());
        let mut slices = Vec::new();
        loop {
            let (replies, more) = pages.stream().unwrap();
            slices.push(replies);
            if !more {
                break;
            }
        }
        assert!(slices.len() >= 8 && slices.iter().all(|slice| slice.len() <= 8));
        let messages: Vec<_> = slices.iter().flatten().map(|reply| j::base64_decode(reply["binary"].as_str().unwrap()).unwrap()).collect();
        let numbers: Vec<_> = messages.iter().map(|message| u32::from_be_bytes(message[16..20].try_into().unwrap())).collect();
        assert!(numbers[..numbers.len() - 1].iter().enumerate().all(|(index, &number)| number as usize == index));
        let compressed = messages[..messages.len() - 1].iter().flat_map(|message| &message[24..]).copied().collect::<Vec<_>>();
        let mut found = Vec::new();
        GzDecoder::new(compressed.as_slice()).read_to_end(&mut found).unwrap();
        assert!(found == body);
    }
}
