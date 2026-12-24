//! Attachment transfer for history updates whose observations carry files.
//! Swift: `RealtimeArchive` (RealtimeArchive.swift).
//!
//! An update announcing attachments is staged; the client requests each file
//! in turn (`memory.attachment.request`), receives it in base64 blocks
//! (`memory.attachment.chunk`), checks its SHA-256 against the manifest id and
//! commits the update once every file arrived.

use std::collections::HashSet;

use serde_json::Value;

use super::Failure;
use super::items::task_ids;
use super::json::{self as j, Object};
use super::session::valid_item;
use super::transfer::valid_attachment_id;

const ATTACHMENT_BYTES: usize = 8_388_608;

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

pub fn manifests(items: &[Value]) -> Result<Vec<(String, i64)>, Failure> {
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
            remaining.push((id.to_owned(), size));
        }
    }
    Ok(remaining)
}

#[cfg(test)]
mod tests {
    use serde_json::json;

    use super::*;

    #[test]
    fn attachment_sizes_at_both_limits() {
        let limit = ATTACHMENT_BYTES as i64;
        for (size, valid) in [(0, false), (1, true), (limit, true), (limit + 1, false)] {
            let id = "a".repeat(64);
            let item = json!({"id": "session4/window1/item000001", "kind": "observation", "task_ids": [1], "revision": 1,
                "created": 1, "expires_at": 10, "ciphertext": "sealed",
                "attachments": [{"id": id, "media_type": "image/jpeg", "byte_count": size}]});
            let expected = if valid { Ok(vec![(id, size)]) } else { Err(Failure::InvalidAttachment) };
            assert_eq!(manifests(&[item]), expected, "attachment length {size}");
        }
    }
}
