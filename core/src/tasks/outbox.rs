use std::collections::BTreeSet;

use serde_json::{Value, json};

use super::Failure;
use super::model::{Action, Data, Entry, Intent, Pending, PendingKind, encode};

pub const SUBMISSION_BYTES: usize = 8192;

fn enqueue(data: &mut Data, id: &str, kind: PendingKind, payload: String) -> Result<(), Failure> {
    if id.is_empty() {
        return Err(Failure::InvalidOperation);
    }
    if let Some(prior) = data.pending.get(id) {
        let same = prior.value.kind == kind && prior.value.payload == payload;
        return if same { Ok(()) } else { Err(Failure::ConflictingOperation) };
    }
    let sequence = data.head.next_sequence;
    data.head.next_sequence = sequence.checked_add(1).ok_or(Failure::InvalidOperation)?;
    let row = Pending { sequence, id: id.to_owned(), kind, payload, accepted: false };
    data.pending.insert(id.to_owned(), Entry::new(row));
    Ok(())
}

pub fn submit(data: &mut Data, id: &str, text: &str) -> Result<(), Failure> {
    if text.is_empty() || text.len() > SUBMISSION_BYTES {
        return Err(Failure::InvalidOperation);
    }
    if data.submitted(id) {
        return Ok(());
    }
    enqueue(data, id, PendingKind::Submission, text.to_owned())
}

pub fn intend(data: &mut Data, id: &str, action: Action, tasks: Vec<i64>) -> Result<(), Failure> {
    enqueue(data, id, PendingKind::Intent, encode(&Intent { action, task_ids: tasks }))
}

pub fn accept(data: &mut Data, id: &str) {
    if !data.has_submission(Some(id)) {
        return;
    }
    if data.submitted(id) {
        data.pending.remove(id);
        return;
    }
    let mut row = data.pending[id].value.clone();
    row.accepted = true;
    data.pending.insert(id.to_owned(), Entry::new(row));
}

pub fn withdraw(data: &mut Data, id: &str) -> bool {
    let withdrawn = data.has_submission(Some(id)) && !data.pending[id].value.accepted && !data.submitted(id);
    if withdrawn {
        data.pending.remove(id);
    }
    withdrawn
}

pub fn drop_given_up(data: &mut Data, given_up: &BTreeSet<String>) {
    data.pending.retain(|id, row| row.value.kind != PendingKind::Submission || !given_up.contains(id));
}

pub fn pending(data: &Data, limit: usize) -> Value {
    let mut rows: Vec<&Pending> = data.pending.values().map(|row| &row.value).collect();
    rows.sort_by_key(|row| row.sequence);
    rows.iter()
        .filter(|row| {
            row.kind == PendingKind::Intent || (1..=SUBMISSION_BYTES).contains(&row.payload.len())
        })
        .take(limit)
        .map(|row| match row.intent() {
            Some(intent) => json!({"id": row.id, "kind": "intent", "action": intent.action, "taskIds": intent.task_ids}),
            None => json!({"id": row.id, "kind": "submission", "text": row.payload, "accepted": row.accepted}),
        })
        .collect()
}
