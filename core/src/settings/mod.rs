pub mod account;
pub mod shortcut;
pub mod store;

use serde_json::{Value, json};

use crate::commands::fixture::{contains, expand};
use crate::session_info::Platform;

pub type Outcome = Result<Value, (&'static str, String)>;

fn bad(message: impl Into<String>) -> (&'static str, String) {
    ("badRequest", message.into())
}

fn platform(request: &Value) -> Result<Platform, (&'static str, String)> {
    request["platform"].as_str().and_then(Platform::parse).ok_or_else(|| bad("platform must be macos or windows"))
}

fn text<'a>(request: &'a Value, key: &str) -> Result<&'a str, (&'static str, String)> {
    request[key].as_str().ok_or_else(|| bad(format!("missing {key}")))
}

fn transcript(fixture: &Value) -> Outcome {
    let steps = fixture["steps"].as_array().ok_or_else(|| bad("missing steps"))?;
    let mut calls = Vec::new();
    for (number, step) in steps.iter().enumerate() {
        let fail = |message: String| ("fixture", format!("step {number}: {message}"));
        let request = expand(&step["request"]).map_err(fail)?;
        if request["op"] == "fixtureTranscript" {
            return Err(fail("fixtures cannot nest".into()));
        }
        let expected = expand(&step["expect"]).map_err(fail)?;
        let response = call(&request);
        if !contains(&expected, &response) {
            return Err(fail(format!("expected {expected} got {response}")));
        }
        calls.push(json!({"request": request, "response": response}));
    }
    Ok(calls.into())
}

pub fn call(request: &Value) -> Value {
    let op = request["op"].as_str().unwrap_or("");
    let result = match op {
        "load" => platform(request).and_then(|platform| store::load(platform, request)),
        "change" => platform(request).and_then(|platform| store::change(platform, request)),
        "shortcut" => platform(request).and_then(|platform| shortcut::describe(platform, request)),
        "shortcutStart" => platform(request).and_then(|platform| shortcut::start(platform, request)),
        "shortcutFailure" => platform(request).and_then(|platform| shortcut::failure(platform, request)),
        "credentials" => account::credentials(request),
        "accountState" => account::state(request),
        "loginStarted" => account::login_started(request),
        "loginEvent" => account::login_event(request),
        "fixtureTranscript" => transcript(&request["fixture"]),
        _ => Err(bad(format!("unknown op {op:?}"))),
    };
    match result {
        Ok(value) => json!({"ok": value}),
        Err((code, message)) => json!({"error": code, "message": message}),
    }
}
