use std::collections::BTreeSet;

use super::Failure;
use super::model::{Action, Data, Entry, Item, PendingKind, TaskState};
use super::mutation::remove_task;

pub const RETENTION_SECONDS: f64 = 2_592_000.0;

fn kept_tasks(data: &Data, cutoff: Option<f64>) -> BTreeSet<i64> {
    let mut kept: BTreeSet<i64> = data
        .tasks
        .values()
        .map(|row| &row.value)
        .filter(|task| {
            task.state != TaskState::Done
                || cutoff.is_none() && task.was_stopped()
                || cutoff.is_some_and(|cutoff| task.last_accessed.unwrap_or(task.created) > cutoff)
                || data.has_submission(task.submission_id.as_deref())
        })
        .map(|task| task.id)
        .collect();
    let shared = data.files.values().filter(|file| file.value.owner_task_id.is_none());
    kept.extend(shared.flat_map(|file| file.value.referenced_task_ids.iter().copied()));
    kept.extend(data.intent_targets());
    let mut frontier: Vec<i64> = kept.iter().copied().collect();
    while let Some(id) = frontier.pop() {
        let owned = data.files.values().filter(|file| file.value.owner_task_id == Some(id));
        for target in owned.flat_map(|file| file.value.referenced_task_ids.iter().copied()) {
            if kept.insert(target) {
                frontier.push(target);
            }
        }
    }
    kept
}

fn prune_tasks(data: &mut Data, cutoff: Option<f64>) -> bool {
    let kept = kept_tasks(data, cutoff);
    let expired: Vec<i64> = data.tasks.keys().copied().filter(|id| !kept.contains(id)).collect();
    for id in &expired {
        remove_task(data, *id);
    }
    !expired.is_empty()
}

fn prune_items(data: &mut Data, expired: impl Fn(&Item) -> bool) -> bool {
    let cited: BTreeSet<String> =
        data.files.values().flat_map(|file| file.value.referenced_item_ids.iter().cloned()).collect();
    let count = data.items.len();
    data.items.retain(|id, row| cited.contains(id) || !expired(&row.value));
    data.items.len() != count
}

fn advance(data: &mut Data, update_id: &str) -> Result<(), Failure> {
    data.head.revision = data.head.revision.checked_add(1).ok_or(Failure::RevisionExhausted)?;
    data.head.last_update_id = Some(update_id.to_owned());
    Ok(())
}

pub fn begin(data: &mut Data, recovering: bool, now: f64, update_id: &str) -> Result<(), Failure> {
    let cutoff = now - RETENTION_SECONDS;
    let tasks = prune_tasks(data, Some(cutoff));
    let items = prune_items(data, |item| {
        item.kind.reference_only() || item.expires_at <= now || item.kind.conversation() && item.created <= cutoff
    });
    let recovered = recovering && recover(data, now);
    if tasks || items || recovered { advance(data, update_id) } else { Ok(()) }
}

pub fn clear_shared(data: &mut Data, update_id: &str) -> Result<(), Failure> {
    let count = data.files.len();
    data.files.retain(|_, file| file.value.owner_task_id.is_some());
    let files = data.files.len() != count;
    let tasks = prune_tasks(data, None);
    let items = prune_items(data, |_| true);
    if files || tasks || items { advance(data, update_id) } else { Ok(()) }
}

fn recover(data: &mut Data, now: f64) -> bool {
    let interrupted: Vec<i64> = data
        .tasks
        .values()
        .filter(|row| row.value.state != TaskState::Done && !data.has_submission(row.value.submission_id.as_deref()))
        .map(|row| row.value.id)
        .collect();
    for id in &interrupted {
        let mut task = data.tasks[id].value.clone();
        if task.state == TaskState::Active {
            task.deactivated = Some(now);
        }
        task.state = TaskState::Done;
        task.hidden = false;
        task.changed = Some(now);
        task.reason = Some("unexpectedExit".into());
        data.tasks.insert(*id, Entry::new(task));
    }
    !interrupted.is_empty()
}

pub fn withdraw_operations(data: &mut Data) {
    data.pending.retain(|_, row| {
        row.value.kind != PendingKind::Submission
            && !row.value.intent().is_some_and(|intent| intent.action == Action::Resume)
    });
}
