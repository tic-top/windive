use std::collections::BTreeMap;
use std::sync::Arc;

use serde::{Deserialize, Serialize, de::DeserializeOwned};
use serde_json::Value;

use super::Failure;
use crate::history::json as j;
use crate::history::transfer::valid_attachment_id;
use crate::history::{valid_item, valid_item_id};

pub(super) const RESTORE_PAGE_BYTES: usize = 0x80_0000;
pub(super) const SNAPSHOT_BYTES: usize = 7 * 1024 * 1024;
pub(super) const ATTACHMENT_BYTES: i64 = 0x80_0000;

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Source {
    Typed,
    SpokenSummary,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum TaskState {
    Active,
    Queued,
    Done,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Task {
    pub id: i64,
    pub title: String,
    pub request: String,
    pub source: Source,
    pub state: TaskState,
    pub hidden: bool,
    pub created: f64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub changed: Option<f64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub activated: Option<f64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub deactivated: Option<f64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reason: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub submission_id: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub last_accessed: Option<f64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub origin_item_id: Option<String>,
}

pub const STOP_REASONS: [&str; 3] = ["paused", "appQuit", "unexpectedExit"];
const SUCCESS: &str = "success";

impl Task {
    pub fn was_stopped(&self) -> bool {
        self.reason.as_deref().is_some_and(|reason| STOP_REASONS.contains(&reason))
    }

    pub fn finished_plainly(&self) -> bool {
        self.reason.as_deref().is_none_or(|reason| reason == SUCCESS)
    }

    pub fn status(&self) -> &'static str {
        match self.state {
            TaskState::Active => "active",
            TaskState::Queued => "queued",
            TaskState::Done if self.was_stopped() => "paused",
            TaskState::Done => "done",
        }
    }
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct File {
    pub id: String,
    pub ciphertext: String,
    pub revision: i64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub owner_task_id: Option<i64>,
    pub referenced_task_ids: Vec<i64>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub referenced_item_ids: Vec<String>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Kind {
    UserText,
    AssistantText,
    Reasoning,
    Command,
    CommandResult,
    Observation,
    ImageHeader,
    SystemPrompt,
}

impl Kind {
    pub fn reference_only(self) -> bool {
        matches!(self, Self::Observation | Self::ImageHeader | Self::SystemPrompt)
    }

    pub fn conversation(self) -> bool {
        matches!(self, Self::UserText | Self::AssistantText)
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub enum MediaType {
    #[serde(rename = "image/jpeg")]
    Jpeg,
    #[serde(rename = "audio/wav")]
    Wav,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Attachment {
    pub id: String,
    pub media_type: MediaType,
    pub byte_count: i64,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Item {
    pub id: String,
    pub kind: Kind,
    pub task_ids: Vec<i64>,
    pub created: f64,
    pub expires_at: f64,
    pub revision: i64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub text: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub ciphertext: Option<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub attachments: Vec<Attachment>,
}

impl Item {
    pub fn validate(&self) -> Result<(), Failure> {
        if !valid_item_id(&self.id)
            || !valid_item(&self.id, &self.task_ids, self.revision, self.created, self.expires_at)
        {
            return Err(Failure::InvalidItem);
        }
        let sealed = self.ciphertext.as_deref().is_some_and(|text| !text.is_empty());
        let body = match self.kind {
            Kind::UserText => self.text.is_some() && self.ciphertext.is_none(),
            Kind::Observation => self.text.is_none() && (self.ciphertext.is_none() || sealed),
            _ => self.text.is_none() && sealed,
        };
        let attachments = self.attachments.len() <= 2
            && (self.attachments.is_empty() || self.kind == Kind::Observation)
            && self.attachments.iter().enumerate().all(|(index, attachment)| {
                (1..=ATTACHMENT_BYTES).contains(&attachment.byte_count)
                    && valid_attachment_id(&attachment.id)
                    && self.attachments[..index].iter().all(|prior| prior.media_type != attachment.media_type)
            });
        if body && attachments { Ok(()) } else { Err(Failure::InvalidItem) }
    }
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct SessionRow {
    pub number: i64,
    pub id: Option<String>,
    pub confirmed: bool,
    pub activity: Option<i64>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Writer {
    pub epoch: String,
    pub pid: i64,
    pub process: String,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Receipt {
    pub id: String,
    pub digest: String,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Head {
    pub revision: i64,
    pub next_task_id: i64,
    pub last_update_id: Option<String>,
    pub receipt: Option<Receipt>,
    pub epoch: Option<String>,
    pub writer: Option<Writer>,
    pub session: SessionRow,
    pub next_sequence: i64,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub dropped: Vec<String>,
}

impl Default for Head {
    fn default() -> Self {
        Self {
            revision: 0,
            next_task_id: 1,
            last_update_id: None,
            receipt: None,
            epoch: None,
            writer: None,
            session: SessionRow::default(),
            next_sequence: 1,
            dropped: Vec::new(),
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum PendingKind {
    Submission,
    Intent,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Action {
    Resume,
    Dismiss,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Intent {
    pub action: Action,
    #[serde(rename = "taskIDs")]
    pub task_ids: Vec<i64>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Pending {
    pub sequence: i64,
    pub id: String,
    pub kind: PendingKind,
    pub payload: String,
    pub accepted: bool,
}

impl Pending {
    pub fn intent(&self) -> Option<Intent> {
        (self.kind == PendingKind::Intent).then(|| serde_json::from_str(&self.payload).ok()).flatten()
    }
}

#[derive(Clone, Debug, PartialEq)]
pub struct Entry<T> {
    pub value: T,
    pub record: String,
}

impl<T: Serialize> Entry<T> {
    pub fn new(value: T) -> Arc<Self> {
        let record = encode(&value);
        Arc::new(Self { value, record })
    }

    pub fn wire_bytes(&self) -> usize {
        self.record.len()
    }
}

pub(super) type Table<K, T> = BTreeMap<K, Arc<Entry<T>>>;

pub(super) fn encode<T: Serialize>(value: &T) -> String {
    let value = serde_json::to_value(value).expect("ledger records are plain JSON");
    String::from_utf8(j::canonical(&value)).expect("JSON is UTF-8")
}

pub(super) fn decode<T: DeserializeOwned>(value: &Value) -> Option<T> {
    serde_json::from_slice(&j::canonical(value)).ok()
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct Data {
    pub head: Head,
    pub tasks: Table<i64, Task>,
    pub files: Table<String, File>,
    pub items: Table<String, Item>,
    pub pending: Table<String, Pending>,
}

impl Data {
    pub fn has_submission(&self, id: Option<&str>) -> bool {
        id.and_then(|id| self.pending.get(id)).is_some_and(|row| row.value.kind == PendingKind::Submission)
    }

    pub fn intent_targets(&self) -> Vec<i64> {
        self.pending.values().filter_map(|row| row.value.intent()).flat_map(|intent| intent.task_ids).collect()
    }

    pub fn cited(&self, item: &str) -> bool {
        self.files.values().any(|file| file.value.referenced_item_ids.iter().any(|id| id == item))
    }

    pub fn submitted(&self, submission: &str) -> bool {
        self.tasks.values().any(|task| task.value.submission_id.as_deref() == Some(submission))
    }

    pub fn wire_bytes(&self) -> usize {
        fn sum<'a>(sizes: impl Iterator<Item = usize> + 'a) -> usize {
            sizes.map(|size| size + 1).sum::<usize>().saturating_sub(1)
        }
        sum(self.tasks.values().map(|row| row.wire_bytes())) + sum(self.files.values().map(|row| row.wire_bytes()))
    }
}
