use std::collections::{BTreeMap, BTreeSet};

use serde::{Deserialize, Serialize};
use serde_json::Value;

use super::Failure;
use super::model::{Attachment, Data, Entry, File, Item, PendingKind, RESTORE_PAGE_BYTES, Receipt, Task, TaskState, decode};
use crate::history::json as j;
use crate::history::sha256_hex;

const UPDATE_ATTACHMENT_BYTES: i64 = 32 * 1024 * 1024;

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Mutation {
    pub update_id: String,
    pub base_revision: i64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub origin_event_id: Option<String>,
    pub next_task_id: i64,
    pub upsert_tasks: Vec<Task>,
    pub delete_task_ids: Vec<i64>,
    pub upsert_files: Vec<File>,
    pub delete_file_ids: Vec<String>,
    #[serde(default)]
    pub upsert_items: Vec<Item>,
    #[serde(default)]
    pub delete_item_ids: Vec<String>,
    #[serde(skip)]
    pub dropped: Vec<String>,
}

pub fn parse(update: &Value) -> Result<(Mutation, String), Failure> {
    let mutation: Mutation = decode(update).filter(|m: &Mutation| !m.update_id.is_empty()).ok_or(Failure::InvalidUpdate)?;
    Ok((mutation, sha256_hex(&j::canonical(update))))
}

fn cites(file: &File, items: &[String]) -> bool {
    file.referenced_item_ids.iter().any(|id| items.contains(id))
}

impl Mutation {
    pub fn shed(&mut self, data: &Data) {
        let fits = |item: &Item| Entry::new(item.clone()).wire_bytes() + 2 <= RESTORE_PAGE_BYTES;
        if data.head.dropped.is_empty() && self.upsert_items.iter().all(fits) {
            return;
        }
        let cited_before = self.cited(data, &[]);
        self.dropped = self.upsert_items.iter().filter(|item| !fits(item)).map(|item| item.id.clone()).collect();
        self.upsert_items.retain(fits);
        let missing = loop {
            let missing = self.missing(data);
            let cited = self.cited(data, &missing);
            let bare: Vec<String> = data
                .items
                .values()
                .map(|entry| &entry.value)
                .chain(&self.upsert_items)
                .filter(|item| item.kind.reference_only() && !cited.contains(&item.id))
                .filter(|item| cited_before.contains(&item.id) || data.head.dropped.contains(&item.id))
                .filter(|item| !missing.contains(&item.id) && !self.delete_item_ids.contains(&item.id))
                .map(|item| item.id.clone())
                .collect();
            if bare.is_empty() {
                break missing;
            }
            self.upsert_items.retain(|item| !bare.contains(&item.id));
            self.dropped.extend(bare);
        };
        self.upsert_files.retain(|file| !cites(file, &missing));
    }

    fn cited(&self, data: &Data, missing: &[String]) -> BTreeSet<String> {
        let replaced = |id: &String| self.upsert_files.iter().any(|file| file.id == *id);
        data.files
            .values()
            .map(|entry| &entry.value)
            .filter(|file| !replaced(&file.id))
            .chain(&self.upsert_files)
            .filter(|file| !self.delete_file_ids.contains(&file.id) && !cites(file, missing))
            .filter(|file| file.owner_task_id.is_none_or(|owner| !self.delete_task_ids.contains(&owner)))
            .flat_map(|file| file.referenced_item_ids.iter().cloned())
            .collect()
    }

    fn missing(&self, data: &Data) -> Vec<String> {
        let settled = |id: &String| {
            self.delete_item_ids.contains(id) || self.upsert_items.iter().any(|item| item.id == *id)
        };
        let mut missing: Vec<String> = data.head.dropped.iter().filter(|id| !settled(id)).cloned().collect();
        missing.extend(self.dropped.iter().cloned());
        missing.sort();
        missing.dedup();
        missing
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Check {
    Duplicate,
    Fresh,
}

pub fn check(data: &Data, mutation: &Mutation, digest: &str) -> Result<Check, Failure> {
    if let Some(receipt) = data.head.receipt.as_ref().filter(|receipt| receipt.id == mutation.update_id) {
        return if receipt.digest == digest { Ok(Check::Duplicate) } else { Err(Failure::ConflictingRetry) };
    }
    let allocated = mutation.next_task_id >= data.head.next_task_id
        && mutation.upsert_tasks.iter().all(|task| task.id < mutation.next_task_id);
    if mutation.base_revision != data.head.revision || mutation.base_revision == i64::MAX || !allocated {
        return Err(Failure::InvalidRevision);
    }
    Ok(Check::Fresh)
}

fn stored_attachments(data: &Data) -> BTreeMap<&str, (&str, &Attachment)> {
    data.items
        .values()
        .flat_map(|item| item.value.attachments.iter().map(|entry| (entry.id.as_str(), (item.value.id.as_str(), entry))))
        .collect()
}

pub fn required_attachments(data: &Data, mutation: &Mutation) -> Result<Vec<(String, i64)>, Failure> {
    let stored = stored_attachments(data);
    let mut seen = BTreeSet::new();
    let mut required = Vec::new();
    let mut total = 0;
    for item in &mutation.upsert_items {
        item.validate()?;
        for attachment in &item.attachments {
            if !seen.insert(attachment.id.as_str()) {
                return Err(Failure::InvalidAttachment);
            }
            match stored.get(attachment.id.as_str()) {
                Some((owner, prior)) if *owner == item.id && *prior == attachment => {}
                Some(_) => return Err(Failure::InvalidAttachment),
                None => {
                    total += attachment.byte_count;
                    required.push((attachment.id.clone(), attachment.byte_count));
                }
            }
        }
    }
    if total > UPDATE_ATTACHMENT_BYTES { Err(Failure::InvalidAttachment) } else { Ok(required) }
}

fn settle_operations(data: &mut Data, mutation: &Mutation) {
    for task in &mutation.upsert_tasks {
        let Some(id) = &task.submission_id else { continue };
        let settled = data.pending.get(id).is_some_and(|row| {
            row.value.kind == PendingKind::Submission && (row.value.accepted || task.state == TaskState::Done)
        });
        if settled {
            data.pending.remove(id);
        }
    }
    if let Some(id) = &mutation.origin_event_id
        && data.pending.get(id).is_some_and(|row| row.value.kind == PendingKind::Intent)
    {
        data.pending.remove(id);
    }
}

fn apply_items(data: &mut Data, mutation: &Mutation) -> Result<(), Failure> {
    for id in &mutation.delete_item_ids {
        data.items.remove(id);
    }
    for item in &mutation.upsert_items {
        item.validate()?;
        if item.kind.reference_only() && !data.cited(&item.id) {
            return Err(Failure::UncitedItem);
        }
        let stale = data.items.get(&item.id).is_some_and(|prior| {
            prior.value.revision >= item.revision
                || prior.value.kind != item.kind
                || prior.value.created != item.created
        });
        if stale {
            return Err(Failure::StaleItem);
        }
        data.items.insert(item.id.clone(), Entry::new(item.clone()));
    }
    Ok(())
}

fn consistent(data: &Data) -> bool {
    data.files.values().all(|file| {
        file.value.owner_task_id.is_none_or(|owner| data.tasks.contains_key(&owner))
            && file.value.referenced_task_ids.iter().all(|id| data.tasks.contains_key(id))
            && file.value.referenced_item_ids.iter().all(|id| data.items.contains_key(id))
    })
}

pub fn apply(data: &mut Data, mutation: &Mutation, digest: &str) -> Result<(), Failure> {
    for task in &mutation.upsert_tasks {
        if task.id <= 0 {
            return Err(Failure::InvalidRevision);
        }
        data.tasks.insert(task.id, Entry::new(task.clone()));
    }
    settle_operations(data, mutation);
    for file in &mutation.upsert_files {
        let owned = file.owner_task_id.is_none_or(|owner| data.tasks.contains_key(&owner));
        if file.id.is_empty() || file.revision < 1 || file.ciphertext.is_empty() || !owned {
            return Err(Failure::InvalidFile);
        }
        if data.files.get(&file.id).is_some_and(|prior| prior.value.revision >= file.revision) {
            return Err(Failure::StaleFile);
        }
        data.files.insert(file.id.clone(), Entry::new(file.clone()));
    }
    for id in &mutation.delete_file_ids {
        data.files.remove(id);
    }
    for id in &mutation.delete_task_ids {
        remove_task(data, *id);
    }
    apply_items(data, mutation)?;
    let missing = mutation.missing(data);
    data.items.retain(|id, _| !missing.contains(id));
    data.files.retain(|_, file| !cites(&file.value, &missing));
    data.head.dropped = missing;
    if !consistent(data) {
        return Err(Failure::BrokenReference);
    }
    data.head.revision += 1;
    data.head.next_task_id = mutation.next_task_id;
    data.head.last_update_id = Some(mutation.update_id.clone());
    data.head.receipt = Some(Receipt { id: mutation.update_id.clone(), digest: digest.to_owned() });
    Ok(())
}

pub(super) fn remove_task(data: &mut Data, id: i64) {
    data.tasks.remove(&id);
    data.files.retain(|_, file| file.value.owner_task_id != Some(id));
}
