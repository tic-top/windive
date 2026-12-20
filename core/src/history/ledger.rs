use std::collections::{BTreeMap, VecDeque};

use serde::{Deserialize, Serialize};
use serde_json::{Value, json};

use super::archive::{ATTACHMENT_BYTES, valid_attachment_id};
use super::vfs::{Edit, Files};
use super::{Continuation, Scope, json as j, sha256_hex};

const SNAPSHOT_BYTES: usize = 48 * 1024 * 1024;
const CONTINUATION_BYTES: usize = 8 * 1024 * 1024;
const RECENT_RECEIPTS: usize = 64;
const MUTATIONS: usize = 256;
const ATTACHMENT_COUNT: usize = 256;
const VERSION: u8 = 1;

#[derive(Clone, Copy)]
pub(super) enum Rejection {
    InvalidRequest,
    ScopeMismatch,
    InvalidSnapshot,
    InvalidPath,
    ForbiddenPath,
    PatchConflict,
    InvalidAttachment,
    InvalidContinuation,
    LimitExceeded,
    ReusedUpdateId,
}

impl Rejection {
    fn name(self) -> &'static str {
        match self {
            Self::InvalidRequest => "invalidRequest",
            Self::ScopeMismatch => "scopeMismatch",
            Self::InvalidSnapshot => "invalidSnapshot",
            Self::InvalidPath => "invalidPath",
            Self::ForbiddenPath => "forbiddenPath",
            Self::PatchConflict => "patchConflict",
            Self::InvalidAttachment => "invalidAttachment",
            Self::InvalidContinuation => "invalidContinuation",
            Self::LimitExceeded => "limitExceeded",
            Self::ReusedUpdateId => "reusedUpdateId",
        }
    }
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Receipt {
    id: String,
    digest: String,
    revision: i64,
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Snapshot {
    version: u8,
    scope: Scope,
    revision: i64,
    files: Files,
    continuation: Option<String>,
    attachments: BTreeMap<String, String>,
    receipts: VecDeque<Receipt>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Change {
    expected_revision: i64,
    update_id: String,
    mutations: Vec<Mutation>,
}

#[derive(Deserialize)]
#[serde(tag = "type", rename_all = "camelCase", deny_unknown_fields)]
enum Mutation {
    Write { path: String, text: String },
    Append { path: String, text: String },
    Patch { path: String, edits: Vec<Edit> },
    SaveHistory { continuation: String },
    PutAttachment { id: String, data: String },
    DeleteAttachment { id: String },
    Clear,
}

fn scope(request: &Value) -> Result<Scope, Rejection> {
    Scope::new(request["account"].as_str(), request["target"].as_str().ok_or(Rejection::ScopeMismatch)?)
        .ok_or(Rejection::ScopeMismatch)
}

fn task(request: &Value) -> Result<Option<i64>, Rejection> {
    if request["taskId"].is_null() {
        return Ok(None);
    }
    request["taskId"].as_i64().filter(|id| *id > 0).map(Some).ok_or(Rejection::InvalidRequest)
}

fn owned_continuation(blob: &str, scope: &Scope) -> Result<Continuation, Rejection> {
    if blob.len() > CONTINUATION_BYTES {
        return Err(Rejection::LimitExceeded);
    }
    let continuation: Continuation = serde_json::from_str(blob).map_err(|_| Rejection::InvalidContinuation)?;
    if &continuation.owner != scope || continuation.snapshot.scope.as_ref() != Some(scope) {
        return Err(Rejection::ScopeMismatch);
    }
    Ok(continuation)
}

impl Snapshot {
    fn open(scope: Scope, blob: &Value) -> Result<Self, Rejection> {
        if blob.is_null() {
            return Ok(Self {
                version: VERSION,
                scope,
                revision: 0,
                files: Files::default(),
                continuation: None,
                attachments: BTreeMap::new(),
                receipts: VecDeque::new(),
            });
        }
        let blob = blob.as_str().filter(|blob| blob.len() <= SNAPSHOT_BYTES).ok_or(Rejection::InvalidSnapshot)?;
        let snapshot: Self = serde_json::from_str(blob).map_err(|_| Rejection::InvalidSnapshot)?;
        if snapshot.scope != scope {
            return Err(Rejection::ScopeMismatch);
        }
        if snapshot.version != VERSION
            || snapshot.revision < 1
            || snapshot.receipts.len() > RECENT_RECEIPTS
            || snapshot.receipts.back().is_none_or(|receipt| receipt.revision != snapshot.revision)
        {
            return Err(Rejection::InvalidSnapshot);
        }
        Ok(snapshot)
    }

    fn query(&self, query: &Value, task: Option<i64>) -> Result<Value, Rejection> {
        let fields = query.as_object().ok_or(Rejection::InvalidRequest)?;
        let result = match query["type"].as_str() {
            Some("snapshot") if task.is_none() && j::only(fields, &["type"]) => self
                .continuation
                .as_deref()
                .map(|blob| {
                    let continuation = owned_continuation(blob, &self.scope)?;
                    Ok(json!({
                        "continuation": blob,
                        "canResumeRemotely": continuation.can_resume_remotely(),
                        "hasTaskNotes": continuation.has_task_notes(),
                        "historyItemCount": continuation.history_item_count(),
                    }))
                })
                .transpose()?
                .unwrap_or(Value::Null),
            Some("attachment") if task.is_none() && j::only(fields, &["type", "id"]) => {
                let id =
                    query["id"].as_str().filter(|id| valid_attachment_id(id)).ok_or(Rejection::InvalidAttachment)?;
                json!(self.attachments.get(id))
            }
            _ => {
                self.files.query(serde_json::from_value(query.clone()).map_err(|_| Rejection::InvalidRequest)?, task)?
            }
        };
        Ok(json!({"status":"ok", "revision":self.revision, "result":result}))
    }

    fn mutate(&mut self, mutation: Mutation, task: Option<i64>) -> Result<(), Rejection> {
        match mutation {
            Mutation::Write { path, text } => self.files.write(path, text, task),
            Mutation::Append { path, text } => self.files.append(path, text, task),
            Mutation::Patch { path, edits } => self.files.patch(path, edits, task),
            Mutation::SaveHistory { continuation } => {
                owned_continuation(&continuation, &self.scope)?;
                self.continuation = Some(continuation);
                Ok(())
            }
            Mutation::PutAttachment { id, data } => {
                let invalid = Rejection::InvalidAttachment;
                if !valid_attachment_id(&id) || data.len() > ATTACHMENT_BYTES.div_ceil(3) * 4 {
                    return Err(invalid);
                }
                let bytes =
                    j::base64_decode(&data).filter(|b| (1..=ATTACHMENT_BYTES).contains(&b.len())).ok_or(invalid)?;
                if sha256_hex(&bytes) != id {
                    return Err(invalid);
                }
                if self.attachments.len() >= ATTACHMENT_COUNT && !self.attachments.contains_key(&id) {
                    return Err(Rejection::LimitExceeded);
                }
                self.attachments.insert(id, j::base64_encode(&bytes));
                Ok(())
            }
            Mutation::DeleteAttachment { id } => {
                if !valid_attachment_id(&id) {
                    return Err(Rejection::InvalidAttachment);
                }
                self.attachments.remove(&id);
                Ok(())
            }
            Mutation::Clear => {
                if task.is_some() {
                    return Err(Rejection::InvalidRequest);
                }
                self.files = Files::default();
                self.continuation = None;
                self.attachments.clear();
                Ok(())
            }
        }
    }

    fn commit(mut self, change: &Value, task: Option<i64>) -> Result<Value, Rejection> {
        let change_bytes = j::canonical(change);
        if change_bytes.len() > SNAPSHOT_BYTES {
            return Err(Rejection::LimitExceeded);
        }
        let Change { expected_revision, update_id, mutations } =
            serde_json::from_slice(&change_bytes).map_err(|_| Rejection::InvalidRequest)?;
        if expected_revision < 0
            || update_id.len() > 512
            || !j::plain_token(&update_id)
            || mutations.is_empty()
            || mutations.len() > MUTATIONS
            || (mutations.len() > 1 && mutations.iter().any(|entry| matches!(entry, Mutation::Clear)))
        {
            return Err(Rejection::InvalidRequest);
        }
        let mut digest_input = task.unwrap_or_default().to_be_bytes().to_vec();
        digest_input.extend_from_slice(&change_bytes);
        let digest = sha256_hex(&digest_input);
        if let Some(receipt) = self.receipts.iter().find(|receipt| receipt.id == update_id) {
            if receipt.digest != digest {
                return Err(Rejection::ReusedUpdateId);
            }
            return Ok(json!({"status":"duplicate", "updateId":update_id, "revision":receipt.revision}));
        }
        if expected_revision != self.revision {
            return Ok(json!({"status":"conflict", "updateId":update_id, "revision":self.revision}));
        }
        for mutation in mutations {
            self.mutate(mutation, task)?;
        }
        self.revision = self.revision.checked_add(1).ok_or(Rejection::LimitExceeded)?;
        if self.receipts.len() == RECENT_RECEIPTS {
            self.receipts.pop_front();
        }
        self.receipts.push_back(Receipt { id: update_id.clone(), digest, revision: self.revision });
        let snapshot = serde_json::to_string(&self).map_err(|_| Rejection::InvalidSnapshot)?;
        if snapshot.len() > SNAPSHOT_BYTES {
            return Err(Rejection::LimitExceeded);
        }
        Ok(json!({"status":"committed", "updateId":update_id, "revision":self.revision, "snapshot":snapshot}))
    }
}

fn dispatch(op: &str, request: &Value) -> Result<Value, Rejection> {
    let scope = scope(request)?;
    if op == "ledgerScope" {
        let encoded = serde_json::to_vec(&scope).map_err(|_| Rejection::InvalidRequest)?;
        return Ok(
            json!({"status":"ok", "accountTag":sha256_hex(&scope.account), "scopeToken":j::base64_encode(&encoded)}),
        );
    }
    let snapshot = Snapshot::open(scope, &request["snapshot"])?;
    let task = task(request)?;
    if op == "ledgerQuery" {
        snapshot.query(&request["query"], task)
    } else {
        snapshot.commit(&request["change"], task)
    }
}

pub(super) fn call(op: &str, request: &Value) -> Value {
    dispatch(op, request).unwrap_or_else(|error| json!({"status":"rejected", "reason":error.name()}))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn attachment_sizes_at_both_limits() {
        let owner = Scope::new(Some("synthetic"), "offline").unwrap();
        let mut snapshot = Snapshot::open(owner, &Value::Null).unwrap_or_else(|_| panic!("empty snapshot"));
        for (length, valid) in [(0, false), (1, true), (ATTACHMENT_BYTES, true), (ATTACHMENT_BYTES + 1, false)] {
            let bytes = vec![17; length];
            let id = sha256_hex(&bytes);
            let result = snapshot.mutate(Mutation::PutAttachment { id, data: j::base64_encode(&bytes) }, None);
            if valid {
                assert!(result.is_ok(), "attachment length {length}");
            } else {
                assert!(matches!(result, Err(Rejection::InvalidAttachment)), "attachment length {length}");
            }
        }
        assert_eq!(snapshot.attachments.len(), 2);
    }
}
