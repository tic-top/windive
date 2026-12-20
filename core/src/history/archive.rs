//! Attachment transfer for history updates whose observations carry files.
//! Swift: `RealtimeArchive` (RealtimeArchive.swift).
//!
//! An update announcing attachments is staged; the client requests each file
//! in turn (`memory.attachment.request`), receives it in base64 blocks
//! (`memory.attachment.chunk`), checks its SHA-256 against the manifest id and
//! commits the update once every file arrived.

use std::collections::{BTreeMap, HashSet};

use serde_json::{Value, json};
use sha2::{Digest, Sha256};

use super::Failure;
use super::items::task_ids;
use super::json::{self as j, Object};
use super::session::{CHUNK_BYTES, valid_item};

pub(super) const ATTACHMENT_BYTES: usize = 8_388_608;

pub(super) fn valid_attachment_id(id: &str) -> bool {
    id.len() == 64 && id.bytes().all(|byte| byte.is_ascii_digit() || (b'a'..=b'f').contains(&byte))
}

#[derive(Clone, Debug)]
struct Manifest {
    id: String,
    size: usize,
}

#[derive(Clone, Debug)]
pub struct Archive {
    update_id: String,
    /// Files still to fetch, last element first.
    remaining: Vec<Manifest>,
    transfer_id: String,
    count: Option<i64>,
    next_index: i64,
    bytes: Vec<u8>,
    pub(crate) sealed: BTreeMap<String, Vec<u8>>,
}

pub fn sha256_hex(bytes: &[u8]) -> String {
    Sha256::digest(bytes).iter().map(|byte| format!("{byte:02x}")).collect()
}

fn valid_observation(item: &Object) -> bool {
    let ciphertext_ok = match item.get("ciphertext") {
        None | Some(Value::Null) => true,
        Some(value) => j::string(Some(value)).is_some_and(|text| !text.is_empty()),
    };
    let (Some(id), Some(revision), Some(created), Some(expires_at), Some(tasks)) = (
        j::string(item.get("id")),
        j::integer(item.get("revision")),
        j::number(item.get("created")),
        j::number(item.get("expires_at")),
        task_ids(item.get("task_ids")),
    ) else {
        return false;
    };
    j::string(item.get("kind")) == Some("observation")
        && j::missing(item.get("text"))
        && ciphertext_ok
        && valid_item(id, &tasks, revision, created, expires_at)
}

impl Archive {
    pub fn new(update_id: &str, items: &[Value]) -> Result<Self, Failure> {
        let invalid = Failure::InvalidAttachment;
        let mut ids = HashSet::new();
        let mut total = 0usize;
        let mut remaining = Vec::new();
        for item in items.iter().filter_map(Value::as_object) {
            let Some(manifests) = item.get("attachments") else { continue };
            let manifests = manifests.as_array().filter(|m| m.len() <= 2).ok_or(invalid)?;
            let manifests: Vec<&Object> =
                manifests.iter().map(Value::as_object).collect::<Option<_>>().ok_or(invalid)?;
            if manifests.is_empty() {
                continue;
            }
            if !valid_observation(item) {
                return Err(invalid);
            }
            let mut types = HashSet::new();
            for manifest in manifests {
                let media = j::string(manifest.get("media_type")).ok_or(invalid)?;
                let id = j::string(manifest.get("id")).ok_or(invalid)?;
                let size = j::integer(manifest.get("byte_count")).ok_or(invalid)?;
                let valid = ["image/jpeg", "audio/wav"].contains(&media)
                    && types.insert(media)
                    && valid_attachment_id(id)
                    && ids.insert(id)
                    && ids.len() <= 256
                    && (1..=ATTACHMENT_BYTES as i64).contains(&size)
                    && total + size as usize <= 33_554_432;
                if !valid {
                    return Err(invalid);
                }
                total += size as usize;
                remaining.push(Manifest { id: id.to_owned(), size: size as usize });
            }
        }
        remaining.reverse();
        Ok(Self {
            update_id: update_id.to_owned(),
            remaining,
            transfer_id: String::new(),
            count: None,
            next_index: 0,
            bytes: Vec::new(),
            sealed: BTreeMap::new(),
        })
    }

    /// The request for the next file, with a fresh transfer id, or `None` when
    /// every file arrived.
    pub fn next_request(&mut self, transfer_id: String) -> Option<Value> {
        let manifest = self.remaining.last()?;
        self.transfer_id = transfer_id;
        self.next_index = 0;
        self.count = None;
        self.bytes.clear();
        Some(json!({
            "type": "memory.attachment.request", "transfer_id": self.transfer_id,
            "attachment_id": manifest.id, "update_id": self.update_id,
        }))
    }

    pub fn has_pending(&self) -> bool {
        !self.remaining.is_empty()
    }

    pub fn matches(&self, event: &Object) -> bool {
        let Some(manifest) = self.remaining.last() else { return false };
        !self.transfer_id.is_empty()
            && j::string(event.get("transfer_id")) == Some(self.transfer_id.as_str())
            && j::string(event.get("attachment_id")) == Some(manifest.id.as_str())
    }

    /// Appends one block. `Ok(true)` when the current file is complete and
    /// verified, `Ok(false)` when more blocks follow.
    pub fn append(&mut self, event: &Object) -> Result<bool, Failure> {
        let invalid = Failure::InvalidAttachment;
        if !self.matches(event) {
            return Err(invalid);
        }
        let manifest = self.remaining.last().ok_or(invalid)?;
        let keys = ["type", "event_id", "transfer_id", "attachment_id", "index", "count", "data"];
        let index = j::integer(event.get("index")).ok_or(invalid)?;
        let blocks = j::integer(event.get("count")).ok_or(invalid)?;
        let encoded = j::string(event.get("data")).filter(|data| data.len() <= 43_692).ok_or(invalid)?;
        let block = j::base64_decode(encoded).ok_or(invalid)?;
        let valid = j::only(event, &keys)
            && index == self.next_index
            && (1..=256).contains(&blocks)
            && self.count.is_none_or(|count| count == blocks)
            && index < blocks
            && !block.is_empty()
            && block.len() <= CHUNK_BYTES
            && block.len() <= manifest.size - self.bytes.len();
        if !valid {
            return Err(invalid);
        }
        let missing = (manifest.size - self.bytes.len() - block.len()) as i64;
        let left = blocks - index - 1;
        if !(left..=left * CHUNK_BYTES as i64).contains(&missing) {
            return Err(invalid);
        }
        self.count = Some(blocks);
        self.bytes.extend_from_slice(&block);
        self.next_index += 1;
        if self.next_index != blocks {
            return Ok(false);
        }
        if sha256_hex(&self.bytes) != manifest.id {
            return Err(invalid);
        }
        let manifest = self.remaining.pop().ok_or(invalid)?;
        self.sealed.insert(manifest.id, std::mem::take(&mut self.bytes));
        Ok(true)
    }
}
