//! Replays one language-neutral history fixture (tests/fixtures/history,
//! format in its README) through [`api::call`], checks every expectation, and
//! returns the transcript of calls it made.
//!
//! Hosts use the transcript to check their own path: they send each recorded
//! request through their JSON codec and the C ABI, on handles named like the
//! transcript's `history`, and compare the responses (see the Swift and C#
//! history probes). Transfer ids are deterministic (seed 0), so a replay
//! reproduces every response.

use std::collections::HashMap;
use std::io::Read;

use flate2::read::GzDecoder;
use serde_json::{json, Map, Value};

use super::api;
use super::json::{base64_decode, base64_encode, canonical, is_uuid};
use super::{History, CHUNK_BYTES};

/// Wall clock used when a step gives no `now`: later than every fixture expiry.
const DEFAULT_NOW: f64 = 1_800_000_000.0;

type Step = Result<(), String>;

struct Runner {
    lets: Map<String, Value>,
    histories: HashMap<String, History>,
    continuations: HashMap<String, Value>,
    snapshots: HashMap<String, Value>,
    vars: HashMap<String, String>,
    transcript: Vec<Value>,
}

/// Equality where numbers compare by value (`10` == `10.0`).
pub fn same(a: &Value, b: &Value) -> bool {
    match (a, b) {
        (Value::Number(x), Value::Number(y)) => x.as_f64() == y.as_f64(),
        (Value::Array(x), Value::Array(y)) => x.len() == y.len() && x.iter().zip(y).all(|(x, y)| same(x, y)),
        (Value::Object(x), Value::Object(y)) => {
            x.len() == y.len() && x.iter().all(|(key, value)| y.get(key).is_some_and(|other| same(value, other)))
        }
        _ => a == b,
    }
}

fn short(value: &Value) -> String {
    let text = value.to_string();
    if text.len() <= 400 {
        return text;
    }
    let end = (0..=400).rev().find(|&index| text.is_char_boundary(index)).unwrap_or(0);
    format!("{}…", &text[..end])
}

fn split(bytes: &[u8], spec: &Value) -> Result<Vec<Vec<u8>>, String> {
    if spec == "halves" {
        let middle = bytes.len() / 2;
        return Ok(vec![bytes[..middle].to_vec(), bytes[middle..].to_vec()]);
    }
    if let Some(block) = spec.get("block").and_then(Value::as_u64) {
        return Ok(bytes.chunks(block.max(1) as usize).map(<[u8]>::to_vec).collect());
    }
    let field = |key: &str| spec.get(key).and_then(Value::as_u64).map(|v| v as usize);
    let (Some(total), Some(first), Some(rest)) = (field("pad_total"), field("first"), field("rest")) else {
        return Err(format!("bad split {spec}"));
    };
    if bytes.len() > total || first > total {
        return Err("pad_total smaller than the encoded update".into());
    }
    let mut padded = vec![b' '; total - bytes.len()];
    padded.extend_from_slice(bytes);
    let mut chunks = vec![padded[..first].to_vec()];
    chunks.extend(padded[first..].chunks(rest.max(1)).map(<[u8]>::to_vec));
    Ok(chunks)
}

fn bytes_spec(spec: &Value) -> Result<Vec<u8>, String> {
    if let Some(text) = spec.get("utf8").and_then(Value::as_str) {
        return Ok(text.as_bytes().to_vec());
    }
    let byte = spec.get("byte").and_then(Value::as_u64).ok_or("bytes spec needs utf8 or byte")?;
    let count = spec.get("count").and_then(Value::as_u64).ok_or("byte needs count")?;
    Ok(vec![byte as u8; count as usize])
}

fn str_field<'a>(step: &'a Value, key: &str) -> Result<&'a str, String> {
    step.get(key).and_then(Value::as_str).ok_or_else(|| format!("missing {key}"))
}

impl Runner {
    /// Expands macros and substitutes `${var}` strings.
    fn expand(&self, value: &Value) -> Result<Value, String> {
        Ok(match value {
            Value::String(text) => match text.strip_prefix("${").and_then(|rest| rest.strip_suffix('}')) {
                Some(name) => json!(self.vars.get(name).ok_or_else(|| format!("unbound ${{{name}}}"))?),
                None => value.clone(),
            },
            Value::Array(items) => Value::Array(items.iter().map(|item| self.expand(item)).collect::<Result<_, _>>()?),
            Value::Object(object) if object.len() == 1 && object.keys().next().is_some_and(|k| k.starts_with('$')) => {
                let (key, argument) = object.iter().next().expect("one key");
                self.expand_macro(key, argument)?
            }
            Value::Object(object) => Value::Object(
                object.iter().map(|(k, v)| Ok((k.clone(), self.expand(v)?))).collect::<Result<_, String>>()?,
            ),
            _ => value.clone(),
        })
    }

    fn expand_macro(&self, key: &str, argument: &Value) -> Result<Value, String> {
        let malformed = || format!("malformed {key}");
        Ok(match key {
            "$let" => {
                let name = argument.as_str().ok_or_else(malformed)?;
                self.expand(self.lets.get(name).ok_or_else(|| format!("unknown let {name}"))?)?
            }
            "$continuation" => self.continuation(argument)?["continuation"].clone(),
            "$repeat" => {
                let text = self.expand(&argument[0])?;
                let count = argument[1].as_u64().ok_or_else(malformed)?;
                json!(text.as_str().ok_or_else(malformed)?.repeat(count as usize))
            }
            "$concat" => {
                let parts = self.expand(argument)?;
                let parts = parts.as_array().ok_or_else(malformed)?;
                json!(parts.iter().map(|part| part.as_str().ok_or_else(malformed)).collect::<Result<String, _>>()?)
            }
            "$base64" => json!(base64_encode(&bytes_spec(&self.expand(argument)?)?)),
            "$merge" => {
                let mut merged = Map::new();
                for part in self.expand(argument)?.as_array().ok_or_else(malformed)? {
                    merged.extend(part.as_object().ok_or_else(malformed)?.clone());
                }
                Value::Object(merged)
            }
            "$without" => {
                let mut object = self.expand(&argument[0])?.as_object().ok_or_else(malformed)?.clone();
                for key in argument[1].as_array().ok_or_else(malformed)? {
                    object.remove(key.as_str().ok_or_else(malformed)?);
                }
                Value::Object(object)
            }
            "$chunk_data" => {
                let spec = self.expand(argument)?;
                let chunks = split(&canonical(&spec["json"]), &spec["split"])?;
                let index = spec["index"].as_u64().ok_or_else(malformed)? as usize;
                json!(base64_encode(chunks.get(index).ok_or_else(malformed)?))
            }
            _ => return Err(format!("unknown macro {key}")),
        })
    }

    /// Like `expand`, but leaves unbound `${var}` strings for `matches` to bind.
    fn expand_expected(&self, value: &Value) -> Result<Value, String> {
        Ok(match value {
            Value::String(text) if text.starts_with("${") && text.ends_with('}') => {
                match self.vars.get(&text[2..text.len() - 1]) {
                    Some(bound) => json!(bound),
                    None => value.clone(),
                }
            }
            Value::Array(items) => {
                Value::Array(items.iter().map(|item| self.expand_expected(item)).collect::<Result<_, _>>()?)
            }
            Value::Object(object) if object.len() == 1 && object.keys().next().is_some_and(|k| k.starts_with('$')) => {
                self.expand(value)?
            }
            Value::Object(object) => Value::Object(
                object.iter().map(|(k, v)| Ok((k.clone(), self.expand_expected(v)?))).collect::<Result<_, String>>()?,
            ),
            _ => value.clone(),
        })
    }

    /// Compares `actual` with an expected value whose `${var}` strings bind
    /// (to UUID-shaped strings) on first use.
    fn matches(&mut self, expected: &Value, actual: &Value) -> bool {
        match (expected, actual) {
            (Value::String(text), Value::String(found)) if text.starts_with("${") && text.ends_with('}') => {
                let name = &text[2..text.len() - 1];
                match self.vars.get(name) {
                    Some(bound) => bound == found,
                    None if is_uuid(found) => {
                        self.vars.insert(name.to_owned(), found.clone());
                        true
                    }
                    None => false,
                }
            }
            (Value::Array(x), Value::Array(y)) => {
                x.len() == y.len() && x.iter().zip(y).all(|(x, y)| self.matches(x, y))
            }
            (Value::Object(x), Value::Object(y)) => {
                x.len() == y.len()
                    && x.iter().all(|(key, value)| y.get(key).is_some_and(|other| self.matches(value, other)))
            }
            _ => same(expected, actual),
        }
    }

    /// One call, recorded. `history` names the handle (`None`: stateless).
    fn call(&mut self, history: Option<&str>, request: Value, now: f64) -> Result<Value, String> {
        let response = match history {
            Some(name) => {
                let history = self.histories.get_mut(name).ok_or_else(|| format!("unknown history {name}"))?;
                api::call(Some(history), &request, now)
            }
            None => api::call(None, &request, now),
        };
        if response["error"] == "badRequest" {
            return Err(format!("bad request {}: {}", short(&request), response["message"]));
        }
        self.transcript.push(json!({"history": history, "request": request, "now": now, "response": response}));
        Ok(response)
    }

    /// Checks the step's `error` against the response, returning `ok` on success.
    fn outcome(step: &Value, response: &Value) -> Result<Option<Value>, String> {
        let expected = step.get("error").and_then(Value::as_str);
        let found = response.get("error").and_then(Value::as_str);
        if expected != found {
            return Err(format!("expected error {expected:?}, got {}", short(response)));
        }
        Ok(found.is_none().then(|| response["ok"].clone()))
    }

    fn now(step: &Value) -> f64 {
        step.get("now").and_then(Value::as_f64).unwrap_or(DEFAULT_NOW)
    }

    fn on(step: &Value) -> Result<String, String> {
        str_field(step, "on").map(str::to_owned)
    }

    fn scope(step: &Value) -> Value {
        json!({"account": step.get("account").cloned().unwrap_or(Value::Null), "target": step["target"]})
    }

    fn continuation(&self, name: &Value) -> Result<Value, String> {
        let name = name.as_str().ok_or("continuation name")?;
        self.continuations.get(name).cloned().ok_or_else(|| format!("unknown continuation {name}"))
    }

    /// Opens the history `as` (creating the handle when new).
    fn open(&mut self, step: &Value, mut request: Value) -> Step {
        let name = str_field(step, "as")?.to_owned();
        self.histories.entry(name.clone()).or_default();
        request["op"] = json!("open");
        let response = self.call(Some(&name), request, Self::now(step))?;
        Self::outcome(step, &response).map(|_| ())
    }

    fn run(&mut self, step: &Value) -> Step {
        let op = str_field(step, "op")?;
        match op {
            "new" => {
                let request = match step.get("target") {
                    None => json!({"mode": "new"}),
                    Some(_) => {
                        let mut request = Self::scope(step);
                        request["mode"] = json!("owner");
                        request["retain"] = json!(step.get("retain").and_then(Value::as_bool).unwrap_or(false));
                        request
                    }
                };
                self.open(step, request)
            }
            "resume" => {
                let mut request = Self::scope(step);
                request["mode"] = json!("resume");
                request["sessionId"] = step["session_id"].clone();
                request["continuation"] = self.continuation(&step["continuation"])?["continuation"].clone();
                self.open(step, request)
            }
            "restore" => {
                let request = json!({
                    "mode": "restoring", "sessionId": step["session_id"], "history": self.expand(&step["history"])?,
                    "revision": step["revision"], "userText": self.expand(&step["user_text"])?,
                });
                self.open(step, request)
            }
            "receive" => self.receive(step),
            "chunked" => self.chunked(step),
            "record" => {
                let request = json!({"op": "recordSelectedText", "text": self.expand(&step["text"])?, "sessionId": step["session_id"]});
                let response = self.call(Some(&Self::on(step)?), request, Self::now(step))?;
                Self::outcome(step, &response).map(|_| ())
            }
            "snapshot" => {
                let snapshot = match step.get("continuation") {
                    Some(name) => {
                        let request = json!({"op": "continuationSnapshot", "continuation": self.continuation(name)?["continuation"]});
                        self.call(None, request, DEFAULT_NOW)?["ok"].clone()
                    }
                    None => self.call(Some(&Self::on(step)?), json!({"op": "snapshot"}), DEFAULT_NOW)?["ok"].clone(),
                };
                if snapshot.is_null() {
                    return Err("no snapshot".into());
                }
                self.snapshots.insert(str_field(step, "as")?.to_owned(), snapshot);
                Ok(())
            }
            "restore_local" => {
                let name = str_field(step, "snapshot")?;
                let snapshot = self.snapshots.get(name).cloned().ok_or_else(|| format!("unknown snapshot {name}"))?;
                let request =
                    json!({"op": "restoreLocal", "snapshot": snapshot, "from": step["from"], "into": step["into"]});
                let response = self.call(Some(&Self::on(step)?), request, Self::now(step))?;
                Self::outcome(step, &response).map(|_| ())
            }
            "continuation" => self.make_continuation(step),
            "session_fields" => {
                let mut request = Self::scope(step);
                request["op"] = json!("sessionFields");
                request["continuation"] = self.continuation(&step["continuation"])?["continuation"].clone();
                let response = self.call(None, request, DEFAULT_NOW)?;
                self.expect_value(step, &response, "session fields")
            }
            "checkpoint_fields" => {
                let request = json!({
                    "op": "checkpointFields", "history": self.expand(&step["history"])?, "revision": step["revision"],
                    "lastUpdateId": step.get("last_update_id").cloned().unwrap_or(Value::Null),
                });
                let response = self.call(None, request, DEFAULT_NOW)?;
                self.expect_value(step, &response, "checkpoint fields")
            }
            "make_pages" => {
                let request =
                    json!({"op": "makePages", "number": step["number"], "userText": self.expand(&step["user_text"])?});
                let response = self.call(None, request, DEFAULT_NOW)?;
                if let (Some(pages), Some(sizes)) = (Self::outcome(step, &response)?, step.get("page_bytes")) {
                    let found: Vec<usize> = pages
                        .as_array()
                        .ok_or("pages")?
                        .iter()
                        .map(|page| page.as_str().and_then(base64_decode).map_or(0, |bytes| bytes.len()))
                        .collect();
                    let expected: Vec<usize> = sizes
                        .as_array()
                        .ok_or("page_bytes")?
                        .iter()
                        .map(|s| s.as_u64().unwrap_or(0) as usize)
                        .collect();
                    if found != expected {
                        return Err(format!("page sizes {found:?}, expected {expected:?}"));
                    }
                }
                Ok(())
            }
            "apply_task" => {
                let mut request = json!({"op": "applyTask", "type": step["type"]});
                if let Some(id) = step.get("task_id") {
                    request["taskId"] = self.expand(id)?;
                }
                let response = self.call(Some(&Self::on(step)?), request, Self::now(step))?;
                let found = Self::outcome(step, &response)?;
                if let (Some(found), Some(expected)) = (found, step.get("result"))
                    && &found != expected
                {
                    return Err(format!("apply_task returned {found}"));
                }
                Ok(())
            }
            "show_stored" | "leave_store" => {
                let request = if op == "show_stored" {
                    json!({"op": "showStored", "tasks": step["tasks"]})
                } else {
                    json!({"op": "leaveStore", "event": step["event"], "forget": step["forget"]})
                };
                self.call(Some(&Self::on(step)?), request, Self::now(step)).map(|_| ())
            }
            "close" | "clear_selected_text" | "invalidate" => {
                let name = match op {
                    "close" => "close",
                    "clear_selected_text" => "clearSelectedText",
                    _ => "invalidateContinuation",
                };
                self.call(Some(&Self::on(step)?), json!({"op": name}), Self::now(step)).map(|_| ())
            }
            "take_attachment" => {
                let request = json!({"op": "takeAttachment", "id": step["id"]});
                let response = self.call(Some(&Self::on(step)?), request, Self::now(step))?;
                let expected = self.expand(&step["expect"])?;
                if response["ok"] != expected {
                    return Err(format!("attachment {}: unexpected bytes", step["id"]));
                }
                Ok(())
            }
            "check" => self.check(step),
            _ => Err(format!("unknown op {op}")),
        }
    }

    fn expect_value(&self, step: &Value, response: &Value, what: &str) -> Step {
        if let (Some(found), Some(expect)) = (Self::outcome(step, response)?, step.get("expect")) {
            let expect = self.expand(expect)?;
            if !same(&expect, &found) {
                return Err(format!("{what}: expected {expect}, found {found}"));
            }
        }
        Ok(())
    }

    fn make_continuation(&mut self, step: &Value) -> Step {
        let mut request = Self::scope(step);
        request["op"] = json!("makeContinuation");
        if let Some(kind) = step.get("exitKind") {
            request["exitKind"] = kind.clone();
        }
        if step.get("error").is_some() {
            let on = Self::on(step)?;
            let history = self.histories.get_mut(&on).ok_or_else(|| format!("unknown history {on}"))?;
            let response = api::call(Some(history), &request, Self::now(step));
            self.transcript.push(json!({
                "history": on, "request": request, "now": Self::now(step), "response": response
            }));
            return Self::outcome(step, &response).map(|_| ());
        }
        let made = self.call(Some(&Self::on(step)?), request, Self::now(step))?["ok"].clone();
        match (step.get("expect"), &made) {
            (Some(Value::Null), Value::Object(_)) => return Err("expected no continuation".into()),
            (Some(Value::Object(expect)), Value::Null) => return Err(format!("expected continuation {expect:?}")),
            (Some(Value::Object(expect)), Value::Object(_)) => {
                let found = json!({
                    "can_resume": made["canResumeRemotely"], "has_task_notes": made["hasTaskNotes"],
                    "items": made["historyItemCount"], "exit_kind": made["exitKind"],
                    "texts": made["texts"], "tasks": made["tasks"],
                });
                for (key, value) in expect {
                    if !same(value, &found[key]) {
                        return Err(format!("continuation {key}: expected {value}, found {}", found[key]));
                    }
                }
            }
            _ => {}
        }
        if let Some(name) = step.get("as").and_then(Value::as_str) {
            if made.is_null() {
                return Err("no continuation to save".into());
            }
            self.continuations.insert(name.to_owned(), made);
        }
        Ok(())
    }

    fn receive(&mut self, step: &Value) -> Step {
        let on = Self::on(step)?;
        let event = self.expand(&step["event"])?;
        let now = Self::now(step);
        let response = self.call(Some(&on), json!({"op": "receive", "event": event}), now)?;
        let Some(replies) = Self::outcome(step, &response)? else { return Ok(()) };
        if let Some(expected) = step.get("replies") {
            let expected = self.expand_expected(expected)?;
            if !self.matches(&expected, &replies) {
                return Err(format!("replies: expected {expected}, found {}", short(&replies)));
            }
        }
        let mut list = replies.as_array().ok_or("replies")?.clone();
        if step.get("stream").is_some() {
            let mut during = step.get("during");
            loop {
                let slice = self.call(Some(&on), json!({"op": "stream"}), now)?["ok"].clone();
                list.extend(slice["replies"].as_array().ok_or("stream replies")?.iter().cloned());
                if slice["more"] != true {
                    break;
                }
                if let Some(event) = during.take() {
                    let event = self.expand(event)?;
                    let response = self.call(Some(&on), json!({"op": "receive", "event": event}), now)?;
                    Self::outcome(&json!({}), &response)?;
                }
            }
            if during.is_some() {
                return Err("the stream ended before the event".into());
            }
        }
        if let Some(expected) = step.get("reply_count").and_then(Value::as_u64)
            && list.len() as u64 != expected
        {
            return Err(format!("expected {expected} replies, found {}", list.len()));
        }
        if step.get("repeat").and_then(Value::as_bool) == Some(true) {
            let again = self.call(Some(&on), json!({"op": "receive", "event": event}), now)?;
            if again["ok"] != replies {
                return Err("repeat returned different replies".into());
            }
        }
        if let Some(size) = step.get("chunk_bytes_each").and_then(Value::as_u64) {
            for reply in &list {
                let data = reply["data"].as_str().and_then(base64_decode).ok_or("chunk data")?;
                if data.len() as u64 != size {
                    return Err(format!("chunk of {} bytes, expected {size}", data.len()));
                }
            }
        }
        if let Some(pages) = step.get("pages") {
            self.check_pages(pages, &list)?;
        }
        if let Some(stream) = step.get("stream") {
            self.check_stream(stream, &list)?;
        }
        if let Some(issue) = step.get("issue") {
            Self::check_issue(&response, issue)?;
        }
        Ok(())
    }

    fn check_pages(&self, spec: &Value, replies: &[Value]) -> Step {
        let mut body = Vec::new();
        for (offset, reply) in replies.iter().enumerate() {
            let data = reply["data"].as_str().and_then(base64_decode).ok_or("bad base64")?;
            let mut wire = reply.clone();
            wire["event_id"] = json!("01234567-89ab-4def-8123-456789abcdef");
            let valid = reply["type"] == "memory.history.page"
                && same(&reply["origin_revision"], &spec["origin_revision"])
                && same(&reply["page_index"], &spec["page_index"])
                && reply["chunk_index"] == offset
                && reply["chunk_count"] == replies.len()
                && data.len() <= CHUNK_BYTES
                && serde_json::to_vec(&wire).map_or(usize::MAX, |w| w.len()) <= 65_536;
            if !valid {
                return Err(format!("bad page chunk {offset}: {}", short(reply)));
            }
            body.extend_from_slice(&data);
        }
        self.check_items(spec, &spec["items"], &body)
    }

    fn check_stream(&self, spec: &Value, replies: &[Value]) -> Step {
        let mut pages: Vec<Vec<u8>> = Vec::new();
        let mut next = 0;
        let mut stopped = None;
        for reply in replies {
            let message = reply["binary"].as_str().and_then(base64_decode).ok_or("bad base64")?;
            let (header, chunk) = message.split_at_checked(24).ok_or("short stream header")?;
            let long = |at: usize| u64::from_be_bytes(std::array::from_fn(|byte| header[at + byte]));
            let short = |at: usize| u32::from_be_bytes(std::array::from_fn(|byte| header[at + byte]));
            let revision = spec["origin_revision"].as_u64().ok_or("origin_revision")?;
            if stopped.is_some() {
                return Err("stream continued after a stop".into());
            }
            if next == 0 && short(16) == 0 && short(20) == 0 && chunk.is_empty() {
                if long(0) != revision || long(8) != pages.len() as u64 {
                    return Err(format!("bad stream stop {:?}", (long(0), long(8))));
                }
                stopped = Some(long(8));
                continue;
            }
            if next == 0 {
                pages.push(Vec::new());
            }
            let found = (long(0), long(8), short(16));
            if found != (revision, pages.len() as u64 - 1, next) || chunk.is_empty() || chunk.len() > CHUNK_BYTES {
                return Err(format!("bad stream header {found:?}"));
            }
            pages.last_mut().ok_or("no page")?.extend_from_slice(chunk);
            next = if next + 1 == short(20) { 0 } else { next + 1 };
        }
        if stopped != spec.get("stopped_at").and_then(Value::as_u64) {
            return Err(format!("stream stopped at {stopped:?}, expected {}", spec["stopped_at"]));
        }
        let expected = spec["pages"].as_array().ok_or("pages")?;
        if next != 0 || pages.len() != expected.len() {
            return Err(format!("stream has {} pages, expected {}", pages.len(), expected.len()));
        }
        for (items, page) in expected.iter().zip(pages) {
            let mut body = Vec::new();
            GzDecoder::new(page.as_slice()).read_to_end(&mut body).map_err(|_| "page is not gzip")?;
            self.check_items(spec, items, &body)?;
        }
        Ok(())
    }

    fn check_items(&self, spec: &Value, expected: &Value, body: &[u8]) -> Step {
        let items: Vec<Value> = serde_json::from_slice(body).map_err(|_| "page is not a JSON array")?;
        let expected = self.expand(expected)?;
        let expected = expected.as_array().ok_or("items")?;
        if items.len() != expected.len() {
            return Err(format!("page has {} items, expected {}", items.len(), expected.len()));
        }
        for (item, expect) in items.iter().zip(expected) {
            for (key, value) in expect.as_object().ok_or("item")? {
                if !same(value, &item[key]) {
                    return Err(format!("page item {key} differs"));
                }
            }
            for key in spec.get("absent").and_then(Value::as_array).into_iter().flatten() {
                if item.get(key.as_str().unwrap_or_default()).is_some() {
                    return Err(format!("page item has {key}"));
                }
            }
            if let Some(keys) = spec.get("item_keys").and_then(Value::as_u64) {
                let count = item.as_object().map_or(0, Map::len);
                if count as u64 != keys {
                    return Err(format!("page item has {count} keys"));
                }
            }
        }
        Ok(())
    }

    fn check_issue(response: &Value, issue: &Value) -> Step {
        let found = &response["state"]["lastIssue"];
        if found != issue {
            return Err(format!("issue {found}, expected {issue}"));
        }
        Ok(())
    }

    fn chunked(&mut self, step: &Value) -> Step {
        let on = Self::on(step)?;
        let update = self.expand(&step["update"])?;
        let chunks = split(&canonical(&update), &step["split"])?;
        let now = Self::now(step);
        for (index, bytes) in chunks.iter().enumerate() {
            let event = json!({"type": "memory.update", "chunk": {
                "update_id": step["update_id"], "index": index, "count": chunks.len(), "data": base64_encode(bytes),
            }});
            let response = self.call(Some(&on), json!({"op": "receive", "event": event}), now)?;
            if response["ok"] != json!([]) {
                return Err(format!("chunk {index}: {}", short(&response)));
            }
            Self::check_issue(&response, &Value::Null)?;
            if index + 1 < chunks.len() {
                for nested in step.get("between").and_then(Value::as_array).into_iter().flatten() {
                    self.run(nested)?;
                }
            }
        }
        Ok(())
    }

    fn check(&mut self, step: &Value) -> Step {
        let state = self.call(Some(&Self::on(step)?), json!({"op": "state"}), DEFAULT_NOW)?["state"].clone();
        let tasks = state["tasks"].as_array().cloned().unwrap_or_default();
        let snapshot = &state["localSnapshot"];
        let found = json!({
            "tasks": tasks.iter().map(|t| json!([t["id"], t["title"], t["state"]])).collect::<Vec<_>>(),
            "task_ids": tasks.iter().map(|t| t["id"].clone()).collect::<Vec<_>>(),
            "task_states": tasks.iter().map(|t| t["state"].clone()).collect::<Vec<_>>(),
            "previous_task_ids": state["previousTasks"].as_array().into_iter().flatten().map(|t| t["id"].clone()).collect::<Vec<_>>(),
            "texts": if snapshot.is_null() { Value::Null } else { snapshot["texts"].clone() },
            "session_id": if snapshot.is_null() { Value::Null } else { snapshot["sessionId"].clone() },
            "issue": state["lastIssue"],
            "attachments": state["attachmentIds"],
        });
        for (key, expected) in step.as_object().ok_or("check")? {
            if key == "op" || key == "on" {
                continue;
            }
            let expected = self.expand(expected)?;
            if !found.get(key).is_some_and(|value| same(&expected, value)) {
                return Err(format!("{key}: expected {}, found {}", short(&expected), short(&found[key])));
            }
        }
        Ok(())
    }
}

/// Runs `fixture` and returns its transcript: `[{history, request, now,
/// response}]`, `history` being the handle name or `null` for stateless ops.
pub fn transcript(fixture: &Value) -> Result<Vec<Value>, String> {
    let name = fixture.get("name").and_then(Value::as_str).unwrap_or("fixture").to_owned();
    let mut runner = Runner {
        lets: fixture.get("let").and_then(Value::as_object).cloned().unwrap_or_default(),
        histories: HashMap::new(),
        continuations: HashMap::new(),
        snapshots: HashMap::new(),
        vars: HashMap::new(),
        transcript: Vec::new(),
    };
    let steps = fixture.get("steps").and_then(Value::as_array).ok_or_else(|| format!("{name}: no steps"))?;
    for (index, step) in steps.iter().enumerate() {
        runner.run(step).map_err(|message| format!("{name} step {index}: {message}"))?;
    }
    Ok(runner.transcript)
}
