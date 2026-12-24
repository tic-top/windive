//! Stored history items a checkpoint carries so the next session can page
//! them back. Swift: `RealtimeHistory.ItemStore` (RealtimeArchive.swift).

use std::collections::{BTreeMap, HashSet};

use serde_json::Value;

use super::Failure;
use super::json::{self as j};
use super::session::{ARCHIVE_BYTES, PAGE_BYTES, newest_first, pack_pages, valid_item, valid_item_id};

#[derive(Clone, Debug, PartialEq, serde::Serialize, serde::Deserialize)]
struct Record {
    id: String,
    kind: String,
    created: f64,
    expires_at: f64,
    revision: i64,
    #[serde(with = "super::json::bytes")]
    body: Vec<u8>,
}

#[derive(Clone, Debug, Default, PartialEq, serde::Serialize, serde::Deserialize)]
pub struct ItemStore {
    records: BTreeMap<String, Record>,
}

const ITEM_KEYS: [&str; 9] =
    ["id", "kind", "task_ids", "created", "expires_at", "revision", "text", "ciphertext", "attachments"];

/// The task ids of an item, if `task_ids` is an array of at most 4096 integers.
pub(crate) fn task_ids(value: Option<&Value>) -> Option<Vec<i64>> {
    let tasks = value?.as_array().filter(|tasks| tasks.len() <= 4096)?;
    tasks.iter().map(|task| j::integer(Some(task))).collect()
}

impl ItemStore {
    pub fn count(&self) -> usize {
        self.records.len()
    }

    pub fn prune(&mut self, now: f64) {
        self.records.retain(|_, record| record.expires_at > now);
    }

    /// Applies upserts and deletions for history session `number`. On error the
    /// store may be partly changed; callers apply to a copy.
    pub fn apply(&mut self, items: &[Value], deleting: &[String], number: i64, now: f64) -> Result<(), Failure> {
        let invalid = Failure::InvalidArchive;
        if items.len() > 4096 || deleting.len() > 4096 {
            return Err(invalid);
        }
        let prefix = format!("session{number}/");
        let mut changed = HashSet::new();
        for id in deleting {
            if !id.starts_with(&prefix) || !valid_item_id(id) || !changed.insert(id.clone()) {
                return Err(invalid);
            }
            self.records.remove(id);
        }
        for item in items {
            let item = item.as_object().ok_or(invalid)?;
            let id = j::string(item.get("id")).filter(|id| id.starts_with(&prefix)).ok_or(invalid)?;
            if !changed.insert(id.to_owned()) {
                return Err(invalid);
            }
            let kind = j::string(item.get("kind")).ok_or(invalid)?;
            let revision = j::integer(item.get("revision")).ok_or(invalid)?;
            let created = j::number(item.get("created")).ok_or(invalid)?;
            let expires_at = j::number(item.get("expires_at")).ok_or(invalid)?;
            let tasks = item.get("task_ids").and_then(Value::as_array).filter(|t| t.len() <= 4096).ok_or(invalid)?;
            let attachments_ok = match item.get("attachments") {
                None => true,
                Some(value) => value.as_array().is_some_and(Vec::is_empty),
            };
            if !j::only(item, &ITEM_KEYS) || !attachments_ok {
                return Err(invalid);
            }
            let ids: Vec<i64> = tasks.iter().filter_map(|task| j::integer(Some(task))).collect();
            if ids.len() != tasks.len() || !valid_item(id, &ids, revision, created, expires_at) {
                return Err(invalid);
            }
            if let Some(prior) = self.records.get(id)
                && (prior.kind != kind || prior.created != created || prior.revision >= revision)
            {
                return Err(invalid);
            }
            let non_empty = |key: &str| j::string(item.get(key)).is_some_and(|text| !text.is_empty());
            let valid_kind = match kind {
                "user_text" => non_empty("text") && j::missing(item.get("ciphertext")),
                "assistant_text" | "reasoning" | "command" | "command_result" => {
                    non_empty("ciphertext") && j::missing(item.get("text"))
                }
                _ => false,
            };
            if !valid_kind {
                return Err(invalid);
            }
            let body = j::canonical(&Value::Object(item.clone()));
            if body.len() > PAGE_BYTES - 2 {
                return Err(invalid);
            }
            let record = Record { id: id.to_owned(), kind: kind.to_owned(), created, expires_at, revision, body };
            self.records.insert(record.id.clone(), record);
        }
        self.prune(now);
        let total: usize = self.records.values().map(|record| record.body.len() + 2).sum();
        if self.records.len() > 4096 || total > ARCHIVE_BYTES {
            return Err(invalid);
        }
        Ok(())
    }

    /// Pages newest first, and the earliest expiry among the records.
    pub fn pages(&self) -> Result<(Vec<Vec<u8>>, f64), Failure> {
        let mut ordered: Vec<&Record> = self.records.values().collect();
        ordered.sort_by(|a, b| newest_first((a.created, &a.id), (b.created, &b.id)));
        let expires_at = ordered.iter().map(|record| record.expires_at).fold(f64::INFINITY, f64::min);
        Ok((pack_pages(&ordered.iter().map(|record| record.body.as_slice()).collect::<Vec<_>>())?, expires_at))
    }
}
