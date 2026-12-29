use std::cmp::Ordering;
use std::collections::{BTreeMap, BTreeSet};

use super::Failure;
use super::archive::envelope;
use super::model::{Action, Data, Entry, Item, PendingKind, Task, TaskState};
use super::mutation::remove_task;
use crate::history::json as j;

pub const RETENTION_SECONDS: f64 = 2_592_000.0;
const EVICTION_BYTES: i64 = 0x38_0000;

fn age(task: &Task) -> f64 {
    let seen = task.last_accessed.unwrap_or(task.created);
    match task.changed {
        Some(changed) if task.was_stopped() && seen <= changed => changed,
        _ => seen,
    }
}

fn excess(data: &Data) -> i64 {
    let used = j::canonical(&envelope(data)).len() + data.wire_bytes();
    i64::try_from(used).unwrap_or(i64::MAX) - EVICTION_BYTES
}

fn components(out: &[Vec<usize>]) -> Vec<usize> {
    let mut into = vec![Vec::new(); out.len()];
    for (from, targets) in out.iter().enumerate() {
        for &to in targets {
            into[to].push(from);
        }
    }
    let mut seen = vec![false; out.len()];
    let mut finished = Vec::with_capacity(out.len());
    for start in 0..out.len() {
        let mut stack = vec![(start, false)];
        while let Some((node, done)) = stack.pop() {
            if done {
                finished.push(node);
            } else if !seen[node] {
                seen[node] = true;
                stack.push((node, true));
                stack.extend(out[node].iter().map(|&next| (next, false)));
            }
        }
    }
    let mut label: Vec<usize> = (0..out.len()).collect();
    let mut placed = vec![false; out.len()];
    for &root in finished.iter().rev() {
        let mut members = Vec::new();
        let mut stack = vec![root];
        while let Some(node) = stack.pop() {
            if !placed[node] {
                placed[node] = true;
                members.push(node);
                stack.extend(&into[node]);
            }
        }
        if let Some(&top) = members.iter().max() {
            for member in members {
                label[member] = top;
            }
        }
    }
    label
}

#[derive(Default)]
struct Group {
    ids: Vec<i64>,
    bytes: i64,
    protected: bool,
    references: Vec<usize>,
    owners: usize,
}

impl Group {
    fn ready(&self) -> bool {
        !self.ids.is_empty() && self.owners == 0 && !self.protected
    }
}

fn evicted_tasks(data: &Data, cutoff: Option<f64>) -> BTreeSet<i64> {
    select(data, cutoff, cutoff.map_or(0, |_| excess(data)))
}

fn select(data: &Data, cutoff: Option<f64>, mut excess: i64) -> BTreeSet<i64> {
    let mut candidates = BTreeSet::new();
    let mut expired = BTreeSet::new();
    for task in data.tasks.values().map(|row| &row.value).filter(|task| task.state == TaskState::Done) {
        let (lapsed, eligible) = match cutoff {
            None => (task.finished_plainly(), false),
            Some(cutoff) => (age(task) <= cutoff, excess > 0 && task.finished_plainly()),
        };
        if lapsed {
            expired.insert(task.id);
        }
        if lapsed || eligible {
            candidates.insert(task.id);
        }
    }
    if candidates.is_empty() {
        return BTreeSet::new();
    }
    let mut protected: BTreeSet<i64> = data.intent_targets().into_iter().collect();
    let shared = data.files.values().filter(|file| file.value.owner_task_id.is_none());
    protected.extend(shared.flat_map(|file| file.value.referenced_task_ids.iter().copied()));
    protected.extend(data.tasks.values().map(|row| &row.value).filter_map(|task| {
        (!candidates.contains(&task.id) || data.has_submission(task.submission_id.as_deref())).then_some(task.id)
    }));
    let mut order: Vec<&Task> = data.tasks.values().map(|row| &row.value).collect();
    order.sort_by(|a, b| age(a).partial_cmp(&age(b)).unwrap_or(Ordering::Equal).then(a.id.cmp(&b.id)));
    let index: BTreeMap<i64, usize> = order.iter().enumerate().map(|(at, task)| (task.id, at)).collect();
    let mut bytes = vec![0_i64; order.len()];
    let mut out = vec![Vec::new(); order.len()];
    let sized = |size: usize| i64::try_from(size).unwrap_or(i64::MAX).saturating_add(1);
    for (id, row) in &data.tasks {
        if excess > 0 {
            bytes[index[id]] = sized(row.wire_bytes());
        }
    }
    for file in data.files.values() {
        let Some(owner) = file.value.owner_task_id else { continue };
        let Some(&owner) = index.get(&owner) else { return BTreeSet::new() };
        if excess > 0 {
            bytes[owner] = bytes[owner].saturating_add(sized(file.wire_bytes()));
        }
        for id in &file.value.referenced_task_ids {
            let Some(&target) = index.get(id) else { return BTreeSet::new() };
            out[owner].push(target);
        }
    }
    let label = components(&out);
    let mut groups: Vec<Group> = order.iter().map(|_| Group::default()).collect();
    for (at, task) in order.iter().enumerate() {
        let own = label[at];
        groups[own].ids.push(task.id);
        groups[own].bytes = groups[own].bytes.saturating_add(bytes[at]);
        groups[own].protected |= protected.contains(&task.id);
        for &next in &out[at] {
            let other = label[next];
            if other != own {
                groups[own].references.push(other);
                groups[other].owners += 1;
            }
        }
    }
    let mut ready: BTreeSet<usize> = (0..groups.len()).filter(|&at| groups[at].ready()).collect();
    let mut evicted = BTreeSet::new();
    while let Some(&next) = ready.first() {
        if excess <= 0 && !groups[next].ids.iter().all(|id| expired.contains(id)) {
            break;
        }
        ready.remove(&next);
        evicted.extend(groups[next].ids.iter().copied());
        excess = excess.saturating_sub(groups[next].bytes);
        for other in std::mem::take(&mut groups[next].references) {
            groups[other].owners -= 1;
            if groups[other].ready() {
                ready.insert(other);
            }
        }
    }
    evicted
}

fn prune_tasks(data: &mut Data, cutoff: Option<f64>) -> bool {
    let evicted = evicted_tasks(data, cutoff);
    for id in &evicted {
        remove_task(data, *id);
    }
    !evicted.is_empty()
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
    let recovered = recovering && recover(data, now);
    let tasks = prune_tasks(data, Some(cutoff));
    let items = prune_items(data, |item| {
        item.kind.reference_only() || item.expires_at <= now || item.kind.conversation() && item.created <= cutoff
    });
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

#[cfg(test)]
mod tests {
    use super::*;
    use crate::tasks::model::{File, Pending, Source};

    struct Draw(u64);

    impl Draw {
        fn next(&mut self, bound: u64) -> u64 {
            self.0 ^= self.0 << 13;
            self.0 ^= self.0 >> 7;
            self.0 ^= self.0 << 17;
            self.0 % bound
        }

        fn chance(&mut self, percent: u64) -> bool {
            self.next(100) < percent
        }
    }

    const REASONS: [Option<&str>; 6] =
        [None, Some("success"), Some("paused"), Some("appQuit"), Some("unexpectedExit"), Some("cancelled")];

    fn store(draw: &mut Draw) -> Data {
        let mut data = Data::default();
        let count = 1 + draw.next(9) as i64;
        let moment = |draw: &mut Draw| 1_000_000_000.0 + draw.next(40) as f64 * 100_000.0;
        for id in 1..=count {
            let state = match draw.next(6) {
                0 => TaskState::Active,
                1 => TaskState::Queued,
                _ => TaskState::Done,
            };
            let task = Task {
                id,
                title: "t".into(),
                request: "r".into(),
                source: Source::Typed,
                state,
                hidden: false,
                created: moment(draw),
                changed: draw.chance(50).then(|| moment(draw)),
                activated: None,
                deactivated: None,
                reason: REASONS[draw.next(6) as usize].map(str::to_owned),
                submission_id: draw.chance(15).then(|| format!("s{id}")),
                last_accessed: draw.chance(40).then(|| moment(draw)),
                origin_item_id: None,
            };
            data.tasks.insert(id, Entry::new(task));
        }
        for number in 0..draw.next(8) {
            let owner_task_id = draw.chance(75).then(|| 1 + draw.next(count as u64) as i64);
            let referenced_task_ids = (0..draw.next(3)).map(|_| 1 + draw.next(count as u64) as i64).collect();
            let file = File {
                id: format!("f{number}"),
                ciphertext: "x".repeat(1 + draw.next(50) as usize),
                revision: 1,
                owner_task_id,
                referenced_task_ids,
                referenced_item_ids: Vec::new(),
            };
            data.files.insert(file.id.clone(), Entry::new(file));
        }
        let waiting: Vec<i64> = (1..=count).filter(|_| draw.chance(20)).collect();
        for (sequence, id) in waiting.into_iter().enumerate() {
            let (kind, key, payload) = if draw.chance(50) {
                (PendingKind::Submission, format!("s{id}"), "text".to_owned())
            } else {
                (PendingKind::Intent, format!("i{id}"), format!("{{\"action\":\"dismiss\",\"taskIDs\":[{id}]}}"))
            };
            let pending = Pending { sequence: sequence as i64, id: key.clone(), kind, payload, accepted: false };
            data.pending.insert(key, Entry::new(pending));
        }
        data
    }

    fn closure(data: &Data, cutoff: Option<f64>) -> BTreeSet<i64> {
        let mut kept: BTreeSet<i64> = data
            .tasks
            .values()
            .map(|row| &row.value)
            .filter(|task| {
                task.state != TaskState::Done
                    || cutoff.is_none() && !task.finished_plainly()
                    || cutoff.is_some_and(|cutoff| age(task) > cutoff)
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
        data.tasks.keys().copied().filter(|id| !kept.contains(id)).collect()
    }

    #[test]
    fn eviction_never_takes_what_is_still_needed() {
        let mut draw = Draw(0x9E37_79B9_7F4A_7C15);
        for _ in 0..20_000 {
            let data = store(&mut draw);
            let cutoff = draw.chance(80).then(|| 1_000_000_000.0 + draw.next(40) as f64 * 100_000.0);
            let excess = if cutoff.is_some() && draw.chance(60) { draw.next(2_000) as i64 } else { 0 };
            let evicted = select(&data, cutoff, excess);
            let protected: BTreeSet<i64> = data
                .intent_targets()
                .into_iter()
                .chain(
                    data.files
                        .values()
                        .filter(|file| file.value.owner_task_id.is_none())
                        .flat_map(|file| file.value.referenced_task_ids.clone()),
                )
                .collect();
            for id in &evicted {
                let task = &data.tasks[id].value;
                assert_eq!(task.state, TaskState::Done);
                assert!(!data.has_submission(task.submission_id.as_deref()));
                assert!(!protected.contains(id));
                assert!(task.finished_plainly() || cutoff.is_some_and(|cutoff| age(task) <= cutoff));
            }
            let mut left = data.clone();
            for id in &evicted {
                remove_task(&mut left, *id);
            }
            for file in left.files.values() {
                assert!(file.value.referenced_task_ids.iter().all(|id| left.tasks.contains_key(id)));
            }
            if excess <= 0 {
                assert_eq!(evicted, closure(&data, cutoff));
            }
        }
    }
}
