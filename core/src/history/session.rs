//! The server-side history session a checkpoint resumes, and the page format
//! used to send stored items back (`memory.history.page`).
//!
//! Swift: `RealtimeHistory.Session`, `UserText`, `validItemID`, `validItem`,
//! `makePages`, `packPages`.

use std::collections::HashSet;

use serde_json::{Value, json};

use super::Failure;
use super::json::{self as j, Object};

/// Total bytes of history a checkpoint may carry.
pub const ARCHIVE_BYTES: usize = 8 * 1024 * 1024;
/// Bytes per `memory.history.page` page (a JSON array).
pub const PAGE_BYTES: usize = 262_144;
/// Bytes per chunk, for update chunks, page chunks and attachment blocks.
pub const CHUNK_BYTES: usize = 32_768;

/// `session.history` as echoed by the server.
#[derive(Clone, Debug, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
pub struct Session {
    pub id: String,
    pub number: i64,
    pub resume: bool,
    pub retention_days: i64,
    pub remaining_items: i64,
    pub last_item_sequence: Option<i64>,
}

const SESSION_KEYS: [&str; 6] = ["id", "number", "resume", "retention_days", "remaining_items", "last_item_sequence"];

impl Session {
    /// Decodes `session.history`; unknown keys or wrong types yield `None`
    /// (Swift: `JSONDecoder().decode(Session.self, …)` after a key check).
    pub fn decode(fields: &Object) -> Option<Self> {
        if !j::only(fields, &SESSION_KEYS) {
            return None;
        }
        let last = fields.get("last_item_sequence");
        Some(Self {
            id: j::string(fields.get("id"))?.to_owned(),
            number: j::integer(fields.get("number"))?,
            resume: fields.get("resume")?.as_bool()?,
            retention_days: j::integer(fields.get("retention_days"))?,
            remaining_items: j::integer(fields.get("remaining_items"))?,
            last_item_sequence: if j::missing(last) { None } else { Some(j::integer(last)?) },
        })
    }

    pub fn encode(&self) -> Value {
        let mut fields = json!({
            "id": self.id, "number": self.number, "resume": self.resume,
            "retention_days": self.retention_days, "remaining_items": self.remaining_items,
        });
        if let Some(sequence) = self.last_item_sequence {
            fields["last_item_sequence"] = json!(sequence);
        }
        fields
    }

    pub(crate) fn validate_restore(&self, revision: i64) -> Result<(), Failure> {
        let valid = self.resume
            && self.number > 0
            && revision >= 0
            && self.remaining_items >= 0
            && self.last_item_sequence.unwrap_or(0) >= 0
            && j::is_uuid(&self.id)
            && [14, 30].contains(&self.retention_days);
        if valid { Ok(()) } else { Err(Failure::InvalidArchive) }
    }

    /// The `history` and `state_checkpoint` fields a resumed session offers.
    pub fn checkpoint_fields(&self, revision: i64, last_update_id: Option<&str>) -> Result<Value, Failure> {
        self.validate_restore(revision)?;
        if self.remaining_items != 0 || last_update_id == Some("") {
            return Err(Failure::InvalidArchive);
        }
        let mut state = json!({ "revision": revision });
        if let Some(id) = last_update_id {
            state["last_update_id"] = json!(id);
        }
        Ok(json!({ "history": self.encode(), "state_checkpoint": state }))
    }
}

/// A user prompt restored from the server's selected history.
#[derive(Clone, Debug, PartialEq)]
pub struct UserText {
    pub history_id: String,
    pub id: String,
    pub task_ids: Vec<i64>,
    pub created: f64,
    pub expires_at: f64,
    pub revision: i64,
    pub text: String,
}

impl UserText {
    fn encode(&self) -> Vec<u8> {
        j::canonical(&json!({
            "id": self.id, "kind": "user_text", "task_ids": self.task_ids, "created": j::float(self.created),
            "expires_at": j::float(self.expires_at), "revision": self.revision, "text": self.text,
        }))
    }
}

/// `^session[1-9][0-9]{0,18}/window(0|[1-9][0-9]{0,18})/item[0-9]{6}$`, at
/// most 64 bytes, and not item 0.
pub fn valid_item_id(id: &str) -> bool {
    fn digits(text: &str, min: usize, max: usize) -> bool {
        (min..=max).contains(&text.len()) && text.bytes().all(|b| b.is_ascii_digit())
    }
    fn counter(text: &str) -> bool {
        text == "0" || (digits(text, 1, 19) && !text.starts_with('0'))
    }
    if id.len() > 64 || id.ends_with("item000000") {
        return false;
    }
    let mut parts = id.split('/');
    let (Some(session), Some(window), Some(item), None) = (parts.next(), parts.next(), parts.next(), parts.next())
    else {
        return false;
    };
    matches!(session.strip_prefix("session"), Some(n) if counter(n) && n != "0")
        && matches!(window.strip_prefix("window"), Some(n) if counter(n))
        && matches!(item.strip_prefix("item"), Some(n) if digits(n, 6, 6))
}

pub fn valid_item(id: &str, task_ids: &[i64], revision: i64, created: f64, expires_at: f64) -> bool {
    let unique = task_ids.iter().collect::<HashSet<_>>().len() == task_ids.len();
    valid_item_id(id)
        && revision > 0
        && created.is_finite()
        && expires_at.is_finite()
        && created <= expires_at
        && task_ids.len() <= 4096
        && task_ids.iter().all(|&task| task > 0)
        && unique
}

/// Newest first, then by id.
pub(crate) fn newest_first(a: (f64, &str), b: (f64, &str)) -> std::cmp::Ordering {
    if a.0 == b.0 { a.1.cmp(b.1) } else { b.0.total_cmp(&a.0) }
}

pub fn make_pages(records: &[UserText], number: i64) -> Result<Vec<Vec<u8>>, Failure> {
    let prefix = format!("session{number}/");
    let mut sorted: Vec<&UserText> = records.iter().collect();
    sorted.sort_by(|a, b| newest_first((a.created, &a.id), (b.created, &b.id)));
    let mut seen = HashSet::new();
    let mut encoded = Vec::with_capacity(sorted.len());
    for record in sorted {
        let valid = record.id.starts_with(&prefix)
            && seen.insert(record.id.as_str())
            && valid_item(&record.id, &record.task_ids, record.revision, record.created, record.expires_at)
            && !record.text.is_empty()
            && record.text.len() <= PAGE_BYTES;
        if !valid {
            return Err(Failure::InvalidArchive);
        }
        encoded.push(record.encode());
    }
    pack_pages(encoded.iter().map(Vec::as_slice))
}

/// Packs encoded records into JSON-array pages of at most [`PAGE_BYTES`],
/// [`ARCHIVE_BYTES`] in total.
pub(crate) fn pack_pages<'a>(records: impl IntoIterator<Item = &'a [u8]>) -> Result<Vec<Vec<u8>>, Failure> {
    let mut pages = Vec::new();
    let mut page = vec![b'['];
    let mut remaining = ARCHIVE_BYTES;
    for bytes in records {
        if bytes.len() > PAGE_BYTES - 2 || bytes.len() + 2 > remaining {
            return Err(Failure::InvalidArchive);
        }
        remaining -= bytes.len() + 2;
        if page.len() + bytes.len() + 2 > PAGE_BYTES {
            page.push(b']');
            pages.push(std::mem::replace(&mut page, vec![b'[']));
        }
        if page.len() > 1 {
            page.push(b',');
        }
        page.extend_from_slice(bytes);
    }
    if page.len() > 1 {
        page.push(b']');
        pages.push(page);
    }
    Ok(pages)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn item_ids() {
        for good in ["session1/window0/item000001", "session42/window7/item123456"] {
            assert!(valid_item_id(good), "{good}");
        }
        for bad in [
            "session1/window0/item000000",
            "session1/window00/item000001",
            "session0/window0/item000001",
            "session01/window0/item000001",
            "session1/window0/item00001",
            "session1/window0/item0000011",
            "session1/window0/item000001/",
            "session1/window-1/item000001",
            "session12345678901234567890/window0/item000001",
        ] {
            assert!(!valid_item_id(bad), "{bad}");
        }
    }

    #[test]
    fn user_text_encoding_is_canonical() {
        let text = UserText {
            history_id: "h".into(),
            id: "session3/window0/item000001".into(),
            task_ids: vec![1],
            created: 1.0,
            expires_at: 11.0,
            revision: 1,
            text: "x".into(),
        };
        assert_eq!(
            text.encode(),
            br#"{"created":1,"expires_at":11,"id":"session3/window0/item000001","kind":"user_text","revision":1,"task_ids":[1],"text":"x"}"#
        );
    }
}
