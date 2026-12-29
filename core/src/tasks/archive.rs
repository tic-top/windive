use std::cmp::Ordering;

use serde_json::{Map, Value, json};

use super::Failure;
use super::model::{Data, Entry, File, Item, SNAPSHOT_BYTES, Task, TaskState};
use crate::history::json::{self as j, Object};
use crate::history::transfer::{Pages, array, page_ranges};

const RECENT_TASKS: usize = 10;
const SNAPSHOT_VERSION: i64 = 1;
const ITEMS_OVERHEAD: usize = 11;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Restore {
    Checkpoint,
    PagedTasks,
    PagedWithSequence,
    Paged,
    Complete,
}

impl Restore {
    pub const ALL: [Self; 5] =
        [Self::Checkpoint, Self::PagedTasks, Self::PagedWithSequence, Self::Paged, Self::Complete];

    pub fn name(self) -> &'static str {
        match self {
            Self::Checkpoint => "checkpoint",
            Self::PagedTasks => "pagedTasks",
            Self::PagedWithSequence => "pagedWithSequence",
            Self::Paged => "paged",
            Self::Complete => "complete",
        }
    }

    pub fn parse(name: &str) -> Option<Self> {
        Self::ALL.into_iter().find(|restore| restore.name() == name)
    }

    pub fn after(self, code: &str, message: &str, retried: bool, deferred_files: bool) -> Option<Self> {
        match code {
            "invalid_session" if message == "Unsupported field in session.state_snapshot." => {
                (self == Self::PagedTasks).then_some(Self::PagedWithSequence)
            }
            "invalid_session" => match self {
                Self::PagedTasks | Self::PagedWithSequence if message == "Unsupported field in session.history." => {
                    Some(Self::Paged)
                }
                Self::Paged if deferred_files => Some(Self::Complete),
                _ => None,
            },
            "state_resync_required" => (self == Self::Checkpoint).then_some(Self::Paged),
            "history_already_started" => (!retried).then_some(self),
            _ => None,
        }
    }
}

fn latest(task: &Task) -> f64 {
    [task.changed, task.activated, task.deactivated].into_iter().flatten().fold(task.created, f64::max)
}

fn accessed(task: &Task) -> f64 {
    task.last_accessed.unwrap_or_else(|| latest(task))
}

fn newest(a: f64, b: f64) -> Ordering {
    b.partial_cmp(&a).unwrap_or(Ordering::Equal)
}

pub fn recency(a: &Task, b: &Task) -> Ordering {
    let running = |task: &Task| task.state == TaskState::Active && task.deactivated.is_none();
    running(b)
        .cmp(&running(a))
        .then_with(|| newest(latest(a), latest(b)))
        .then_with(|| newest(a.activated.unwrap_or(0.0), b.activated.unwrap_or(0.0)))
        .then_with(|| a.id.cmp(&b.id))
}

pub fn deferrable<'a>(tasks: impl Iterator<Item = &'a Task>) -> Vec<i64> {
    let mut ordered: Vec<&Task> = tasks.collect();
    ordered.sort_by(|a, b| recency(a, b));
    let recent: Vec<i64> =
        ordered.iter().filter(|task| !task.hidden).take(RECENT_TASKS).map(|task| task.id).collect();
    ordered.retain(|task| task.state == TaskState::Done && !recent.contains(&task.id));
    ordered.sort_by(|a, b| newest(accessed(a), accessed(b)).then_with(|| a.id.cmp(&b.id)));
    ordered.iter().map(|task| task.id).collect()
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
struct Folder {
    task: i64,
    count: usize,
    wire: usize,
}

fn chronological(data: &Data) -> Vec<&Entry<Item>> {
    let mut items: Vec<&Entry<Item>> = data.items.values().map(AsRef::as_ref).collect();
    items.sort_by(|a, b| b.value.created.total_cmp(&a.value.created).then_with(|| a.value.id.cmp(&b.value.id)));
    items
}

fn pages<'a>(groups: &[Vec<&'a str>]) -> Vec<Vec<u8>> {
    let size = |group: &Vec<&'a str>| group.iter().map(|record| record.len() + 1).sum::<usize>() - 1;
    let sizes: Vec<usize> = groups.iter().map(size).collect();
    page_ranges(&sizes)
        .into_iter()
        .map(|range| array(groups[range].iter().flatten().map(|record| record.as_bytes())))
        .collect()
}

#[derive(Debug)]
pub struct Archive {
    pub restore: Restore,
    pub revision: i64,
    pub history: Value,
    pub state: Map<String, Value>,
    pub deferred_files: bool,
    pages: Pages,
}

fn last_sequence(data: &Data, number: i64) -> i64 {
    let prefix = format!("session{number}/window0/item");
    let sequence = |id: &str| id.strip_prefix(&prefix).and_then(|text| text.parse::<i64>().ok());
    let items = data.items.keys().filter_map(|id| sequence(id));
    let origins = data.tasks.values().filter_map(|task| sequence(task.value.origin_item_id.as_deref()?));
    items.chain(origins).max().unwrap_or(0)
}

fn folders(data: &Data, deferred: &[i64]) -> Vec<Folder> {
    deferred
        .iter()
        .filter_map(|&task| {
            let owned: Vec<_> =
                data.files.values().filter(|file| file.value.owner_task_id == Some(task)).collect();
            (!owned.is_empty()).then(|| Folder {
                task,
                count: owned.len(),
                wire: owned.iter().map(|file| file.wire_bytes()).sum(),
            })
        })
        .collect()
}

pub(super) fn envelope(data: &Data) -> Value {
    let mut snapshot = json!({
        "version": SNAPSHOT_VERSION,
        "revision": data.head.revision,
        "next_task_id": data.head.next_task_id,
        "tasks": [],
        "files": [],
    });
    if let Some(id) = &data.head.last_update_id {
        snapshot["last_update_id"] = id.clone().into();
    }
    snapshot
}

fn raw(text: &str) -> Value {
    serde_json::from_str(text).expect("ledger records are JSON")
}

impl Archive {
    pub fn build(data: &Data, restore: Restore, history: &Value) -> Result<Self, Failure> {
        let mut history = history.clone();
        let mut state = Map::new();
        if restore == Restore::Checkpoint {
            if history["resume"] != true {
                return Err(Failure::CheckpointNeedsResume);
            }
            let mut checkpoint = json!({"revision": data.head.revision});
            if let Some(id) = &data.head.last_update_id {
                checkpoint["last_update_id"] = id.clone().into();
            }
            state.insert("state_checkpoint".into(), checkpoint);
            return Ok(Self {
                restore,
                revision: data.head.revision,
                history,
                state,
                deferred_files: false,
                pages: Pages::default(),
            });
        }
        let paged = restore != Restore::Complete;
        let old: Vec<i64> = if paged { deferrable(data.tasks.values().map(|row| &row.value)) } else { Vec::new() };
        let folders = folders(data, &old);
        let targets = data.intent_targets();
        let mut later: Vec<&Entry<Task>> = Vec::new();
        if restore == Restore::PagedTasks {
            later = old
                .iter()
                .map(|id| data.tasks[id].as_ref())
                .filter(|row| {
                    !targets.contains(&row.value.id) && !data.has_submission(row.value.submission_id.as_deref())
                })
                .collect();
            later.sort_by_key(|row| std::cmp::Reverse(row.value.id));
        }
        let later_ids: Vec<i64> = later.iter().map(|row| row.value.id).collect();
        let folder_ids: Vec<i64> = folders.iter().map(|folder| folder.task).collect();
        let inline = |file: &File| file.owner_task_id.is_none_or(|owner| !folder_ids.contains(&owner));
        let mut snapshot = envelope(data);
        snapshot["tasks"] = data
            .tasks
            .values()
            .filter(|row| !later_ids.contains(&row.value.id))
            .map(|row| raw(&row.record))
            .collect::<Vec<_>>()
            .into();
        snapshot["files"] =
            data.files.values().filter(|row| inline(&row.value)).map(|row| raw(&row.record)).collect::<Vec<_>>().into();
        if !later.is_empty() {
            snapshot["deferred_tasks"] = json!({
                "ids": later_ids,
                "visible_count": later.iter().filter(|row| !row.value.hidden).count(),
                "submission_ids": later.iter().filter_map(|row| row.value.submission_id.clone()).collect::<Vec<_>>(),
                "wire_bytes": later.iter().map(|row| row.wire_bytes()).sum::<usize>(),
            });
        }
        if !folders.is_empty() {
            snapshot["deferred_files"] = folders
                .iter()
                .map(|folder| json!({"task_id": folder.task, "count": folder.count, "wire_bytes": folder.wire}))
                .collect();
        }
        let items = chronological(data);
        let mut remaining = items.len();
        if !paged && !items.is_empty() {
            let used = j::canonical(&snapshot).len() + ITEMS_OVERHEAD;
            let mut budget = SNAPSHOT_BYTES.checked_sub(used).ok_or(Failure::SnapshotTooLarge)?;
            let mut included = Vec::new();
            for item in &items {
                let size = item.wire_bytes() + usize::from(!included.is_empty());
                if size > budget {
                    break;
                }
                budget -= size;
                included.push(raw(&item.record));
            }
            remaining -= included.len();
            if !included.is_empty() {
                snapshot["items"] = included.into();
            }
        }
        if j::canonical(&snapshot).len() > SNAPSHOT_BYTES {
            return Err(Failure::SnapshotTooLarge);
        }
        state.insert("state_snapshot".into(), snapshot);
        history["remaining_items"] = remaining.into();
        if matches!(restore, Restore::PagedTasks | Restore::PagedWithSequence) && history["resume"] == true {
            let number = j::integer(history.get("number")).ok_or(Failure::InvalidStore)?;
            history["last_item_sequence"] = last_sequence(data, number).into();
        }
        let tasks: Vec<_> = later.iter().map(|row| vec![row.record.as_str()]).collect();
        let owned = |folder: &Folder| {
            let files = data.files.values().filter(|file| file.value.owner_task_id == Some(folder.task));
            files.map(|file| file.record.as_str()).collect::<Vec<_>>()
        };
        let folders_owned: Vec<_> = folders.iter().map(owned).collect();
        let older: Vec<_> = items[items.len() - remaining..].iter().map(|item| vec![item.record.as_str()]).collect();
        let ahead = [pages(&tasks), pages(&folders_owned)].concat();
        let first_history = ahead.len();
        let pages = [ahead, pages(&older)].concat();
        Ok(Self {
            restore,
            revision: data.head.revision,
            history,
            state,
            deferred_files: !folders.is_empty(),
            pages: Pages::new(data.head.revision, pages).with_history_from(first_history),
        })
    }

    pub fn fields(&self) -> Value {
        let mut fields = self.state.clone();
        fields.insert("history".into(), self.history.clone());
        fields.into()
    }

    pub fn page(&mut self, event: &Object) -> Result<Vec<Value>, Failure> {
        let index = self.pages.index(event).ok_or(Failure::UnknownPage)?;
        Ok(self.pages.answer(event, index))
    }

    pub fn stream(&mut self) -> Result<(Vec<Value>, bool), Failure> {
        self.pages.stream().map_err(|_| Failure::UnknownPage)
    }

    pub fn confirms(&self, session: &Object) -> bool {
        let echoed = session.get("history").and_then(Value::as_object);
        let same = |key: &str| {
            let (ours, theirs) = (self.history.get(key), echoed.and_then(|history| history.get(key)));
            j::missing(ours) && j::missing(theirs) || ours.map(j::canonical) == theirs.map(j::canonical)
        };
        j::integer(session.get("state_revision")) == Some(self.revision)
            && ["id", "number", "resume", "retention_days", "remaining_items", "last_item_sequence"]
                .into_iter()
                .all(same)
    }
}
