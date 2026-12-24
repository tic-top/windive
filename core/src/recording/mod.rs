use serde_json::{Map, Value, json};

pub mod journal;
mod outline;
pub mod mixer;
pub mod movie;
pub mod parts;
pub mod sps;

const VERSION: u64 = 1;
pub const TRAILING_DEFAULT: f64 = 0.5;
pub const TRAILING_MAXIMUM: f64 = 60.0;
pub const ROTATION_DEFAULT: f64 = 5.0;
pub const ROTATION_MAXIMUM: f64 = 1440.0;
pub const FREE_FLOOR_BYTES: u64 = 2_000_000_000;

pub fn space_left(free_bytes: u64) -> bool {
    free_bytes >= FREE_FLOOR_BYTES
}

#[inline(never)]
pub fn trailing_seconds(value: f64) -> f64 {
    if value.is_finite() { value.clamp(0.0, TRAILING_MAXIMUM) } else { TRAILING_DEFAULT }
}

#[inline(never)]
pub fn rotation_minutes(value: f64) -> f64 {
    if value.is_finite() { value.clamp(1.0, ROTATION_MAXIMUM) } else { ROTATION_DEFAULT }
}

fn number(request: &Value, name: &str) -> f64 {
    request[name].as_f64().unwrap_or(f64::NAN)
}

fn file_name(now: &Value, id: &str) -> Option<String> {
    let field = |name: &str, low: u64, high: u64| now[name].as_u64().filter(|value| (low..=high).contains(value));
    let short = id.get(..8).filter(|short| short.bytes().all(|byte| byte.is_ascii_hexdigit()))?;
    Some(format!(
        "Skydive-{:04}-{:02}-{:02}_{:02}-{:02}-{:02}-{}.mp4",
        field("year", 1, 9999)?,
        field("month", 1, 12)?,
        field("day", 1, 31)?,
        field("hour", 0, 23)?,
        field("minute", 0, 59)?,
        field("second", 0, 60)?,
        short.to_ascii_uppercase()
    ))
}

fn join(folder: &str, name: &str) -> Option<String> {
    let separator = if folder.contains('\\') { '\\' } else { '/' };
    let trimmed = folder.trim_end_matches(separator);
    (!folder.is_empty()).then(|| format!("{trimmed}{separator}{name}"))
}

fn plan(request: &Value) -> Option<Value> {
    if !request["saveVideo"].as_bool()? {
        return Some(Value::Null);
    }
    let path = join(request["folder"].as_str()?, &file_name(&request["now"], request["id"].as_str()?)?)?;
    let microphone = request["includeMicrophone"].as_bool()?;
    let trailing = trailing_seconds(number(request, "trailingSeconds"));
    let rotation = request["rotate"].as_bool()?.then(|| rotation_minutes(number(request, "rotationMinutes")) * 60.0);
    let mut opening = match &request["details"] {
        Value::Object(details) => details.clone(),
        Value::Null => Map::new(),
        _ => return None,
    };
    opening.insert("recording_audio".into(), json!("transceiver_mix"));
    opening.insert("recording_microphone".into(), json!(microphone));
    opening.insert("recording_trailing_seconds".into(), json!(trailing));
    opening.insert("recording_rotation_seconds".into(), json!(rotation));
    Some(json!({
        "path": path,
        "trailingSeconds": trailing,
        "command": {
            "type": "record", "path": path, "microphone": microphone,
            "rotationSeconds": rotation, "opening": opening
        }
    }))
}

pub fn call(request: &Value) -> Value {
    if request["version"].as_u64() != Some(VERSION) {
        return json!({"error": "unsupportedVersion"});
    }
    let reply = match request["op"].as_str() {
        Some("plan") => plan(request).map(|plan| json!({"plan": plan})),
        _ => None,
    };
    reply.unwrap_or_else(|| json!({"error": "badRequest"}))
}
