//! Replays one language-neutral commands fixture (tests/fixtures/commands,
//! format in its README) through [`api::call`], checks every expectation, and
//! returns the transcript of calls it made: `[{session, request, response}]`.
//!
//! Hosts replay the transcript through their own JSON codec and the C ABI, on
//! handles named like the transcript's `session` (`null`: stateless), and
//! compare every response exactly (numbers by value).

use std::collections::HashMap;

use serde_json::{Value, json};

use super::{Session, api};
use crate::history::fixture::same;

fn short(value: &Value) -> String {
    let text = value.to_string();
    if text.len() <= 400 {
        return text;
    }
    let end = (0..=400).rev().find(|&index| text.is_char_boundary(index)).unwrap_or(0);
    format!("{}…", &text[..end])
}

fn substitute(value: &Value, index: usize) -> Value {
    match value {
        Value::String(text) if text == "{#}" => json!(index),
        Value::String(text) => json!(text.replace("{i}", &index.to_string())),
        Value::Array(items) => items.iter().map(|item| substitute(item, index)).collect(),
        Value::Object(object) => Value::Object(object.iter().map(|(k, v)| (k.clone(), substitute(v, index))).collect()),
        _ => value.clone(),
    }
}

/// Expands `$repeat`, `$text` and `$concat` macros.
pub fn expand(value: &Value) -> Result<Value, String> {
    Ok(match value {
        Value::Array(items) => Value::Array(items.iter().map(expand).collect::<Result<_, _>>()?),
        Value::Object(object) if object.len() == 1 && object.keys().next().is_some_and(|k| k.starts_with('$')) => {
            let (key, argument) = object.iter().next().expect("one key");
            let malformed = || format!("malformed {key}: {}", short(argument));
            match key.as_str() {
                "$repeat" => {
                    let count = argument[1].as_u64().ok_or_else(malformed)? as usize;
                    let start = argument.get(2).and_then(Value::as_u64).unwrap_or(0) as usize;
                    let template = expand(&argument[0])?;
                    Value::Array((start..start + count).map(|index| substitute(&template, index)).collect())
                }
                "$text" => {
                    let count = argument[1].as_u64().ok_or_else(malformed)? as usize;
                    json!(argument[0].as_str().ok_or_else(malformed)?.repeat(count))
                }
                "$concat" => {
                    let mut joined = Vec::new();
                    for part in argument.as_array().ok_or_else(malformed)? {
                        match expand(part)? {
                            Value::Array(items) => joined.extend(items),
                            _ => return Err(malformed()),
                        }
                    }
                    Value::Array(joined)
                }
                _ => return Err(format!("unknown macro {key}")),
            }
        }
        Value::Object(object) => {
            Value::Object(object.iter().map(|(k, v)| Ok((k.clone(), expand(v)?))).collect::<Result<_, String>>()?)
        }
        _ => value.clone(),
    })
}

/// `actual` has every key of `expected` (recursively; arrays element-wise,
/// same length); numbers compare by value.
pub fn contains(expected: &Value, actual: &Value) -> bool {
    match (expected, actual) {
        (Value::Object(x), Value::Object(y)) => {
            x.iter().all(|(key, value)| y.get(key).is_some_and(|other| contains(value, other)))
        }
        (Value::Array(x), Value::Array(y)) => x.len() == y.len() && x.iter().zip(y).all(|(x, y)| contains(x, y)),
        _ => same(expected, actual),
    }
}

/// Runs `fixture` and returns its transcript.
pub fn transcript(fixture: &Value) -> Result<Vec<Value>, String> {
    replay::<Session>(fixture, api::call)
}

/// Runs `fixture` against any handle type whose `call` takes `None` for the
/// stateless ops, and returns its transcript (the inspection fixtures share
/// this format).
pub fn replay<S: Default>(fixture: &Value, call: impl Fn(Option<&mut S>, &Value) -> Value) -> Result<Vec<Value>, String> {
    let name = fixture.get("name").and_then(Value::as_str).unwrap_or("fixture");
    let steps = fixture.get("steps").and_then(Value::as_array).ok_or_else(|| format!("{name}: missing steps"))?;
    let mut sessions: HashMap<String, S> = HashMap::new();
    let mut calls = Vec::new();
    for (number, step) in steps.iter().enumerate() {
        let fail = |message: String| format!("{name} step {number}: {message}");
        let on = match step.get("on") {
            None | Some(Value::Null) => None,
            Some(Value::String(name)) => Some(name.clone()),
            Some(other) => return Err(fail(format!("bad on {other}"))),
        };
        let request = expand(step.get("request").ok_or_else(|| fail("missing request".into()))?).map_err(fail)?;
        if request.get("op").and_then(Value::as_str) == Some("fixtureTranscript") {
            return Err(fail("fixtures cannot nest".into()));
        }
        let expected = step.get("expect").map(expand).transpose().map_err(fail)?;
        let each = step.get("each").and_then(Value::as_u64);
        let times = each.or_else(|| step.get("repeat").and_then(Value::as_u64)).unwrap_or(1) as usize;
        for index in 0..times {
            let (request, expected) = match each {
                Some(_) => (substitute(&request, index), expected.as_ref().map(|e| substitute(e, index))),
                None => (request.clone(), expected.clone()),
            };
            let session = on.as_ref().map(|name| sessions.entry(name.clone()).or_default());
            let response = call(session, &request);
            if let Some(expected) = &expected
                && !contains(expected, &response)
            {
                return Err(fail(format!("expected {} got {}", short(expected), short(&response))));
            }
            if response.get("error").and_then(Value::as_str) == Some("badRequest") && expected.is_none() {
                return Err(fail(format!("bad request {}", short(&response))));
            }
            calls.push(json!({"session": on, "request": request, "response": response}));
        }
    }
    Ok(calls)
}
