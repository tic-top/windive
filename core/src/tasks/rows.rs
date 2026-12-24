use std::sync::Arc;

use serde::{Serialize, de::DeserializeOwned};
use serde_json::{Map, Value, json};

use super::Failure;
use super::model::{Data, Entry, Table, encode};

const HEAD: &str = "state";

#[derive(Clone, Debug, Default, PartialEq)]
pub struct Persist {
    pub expect: Option<String>,
    pub put: Map<String, Value>,
    pub delete: Vec<String>,
    pub blobs: Vec<(String, Vec<u8>)>,
    pub delete_blobs: Vec<String>,
}

impl Persist {
    pub fn is_empty(&self) -> bool {
        self.put.is_empty() && self.delete.is_empty() && self.blobs.is_empty() && self.delete_blobs.is_empty()
    }

    pub fn encode(&self) -> Value {
        let blobs: Map<String, Value> = self
            .blobs
            .iter()
            .map(|(id, bytes)| (id.clone(), crate::history::json::base64_encode(bytes).into()))
            .collect();
        json!({"head": HEAD, "expect": self.expect, "put": self.put, "delete": self.delete,
            "blobs": blobs, "deleteBlobs": self.delete_blobs})
    }
}

fn compare<K: Ord + Clone + ToString, T>(prefix: &str, prior: &Table<K, T>, next: &Table<K, T>, out: &mut Persist) {
    for (id, row) in next {
        if prior.get(id).is_none_or(|old| !Arc::ptr_eq(old, row) && old.record != row.record) {
            out.put.insert(format!("{prefix}/{}", id.to_string()), row.record.clone().into());
        }
    }
    for id in prior.keys().filter(|id| !next.contains_key(id)) {
        out.delete.push(format!("{prefix}/{}", id.to_string()));
    }
}

pub fn blobs(data: &Data) -> Vec<String> {
    let mut ids: Vec<String> = data
        .items
        .values()
        .flat_map(|item| item.value.attachments.iter().map(|attachment| attachment.id.clone()))
        .collect();
    ids.sort();
    ids.dedup();
    ids
}

pub fn difference(prior: &Data, next: &Data, stored: bool, incoming: Vec<(String, Vec<u8>)>) -> Persist {
    let head = encode(&prior.head);
    let mut out = Persist { expect: stored.then_some(head), blobs: incoming, ..Persist::default() };
    if !stored || prior.head != next.head {
        out.put.insert(HEAD.into(), encode(&next.head).into());
    }
    compare("task", &prior.tasks, &next.tasks, &mut out);
    compare("file", &prior.files, &next.files, &mut out);
    compare("item", &prior.items, &next.items, &mut out);
    compare("pending", &prior.pending, &next.pending, &mut out);
    let kept = blobs(next);
    out.delete_blobs = blobs(prior).into_iter().filter(|id| kept.binary_search(id).is_err()).collect();
    out
}

fn row<T: Serialize + DeserializeOwned>(text: &str) -> Result<Arc<Entry<T>>, Failure> {
    serde_json::from_str(text).map(Entry::new).map_err(|_| Failure::InvalidStore)
}

pub fn load(rows: &Map<String, Value>) -> Result<Data, Failure> {
    let mut data = Data::default();
    for (key, value) in rows {
        let text = value.as_str().ok_or(Failure::InvalidStore)?;
        if key == HEAD {
            data.head = serde_json::from_str(text).map_err(|_| Failure::InvalidStore)?;
            continue;
        }
        let (table, id) = key.split_once('/').ok_or(Failure::InvalidStore)?;
        let matches = match table {
            "task" => {
                let task = row::<super::model::Task>(text)?;
                let matches = task.value.id.to_string() == id;
                data.tasks.insert(task.value.id, task);
                matches
            }
            "file" => {
                let file = row::<super::model::File>(text)?;
                let matches = file.value.id == id;
                data.files.insert(id.to_owned(), file);
                matches
            }
            "item" => {
                let item = row::<super::model::Item>(text)?;
                let matches = item.value.id == id;
                data.items.insert(id.to_owned(), item);
                matches
            }
            "pending" => {
                let pending = row::<super::model::Pending>(text)?;
                let matches = pending.value.id == id;
                data.pending.insert(id.to_owned(), pending);
                matches
            }
            _ => false,
        };
        if !matches {
            return Err(Failure::InvalidStore);
        }
    }
    if !rows.is_empty() && !rows.contains_key(HEAD) {
        return Err(Failure::InvalidStore);
    }
    Ok(data)
}
