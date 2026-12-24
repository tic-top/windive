use serde_json::{Map, Value, json};

#[derive(Default)]
pub struct Journal {
    sequence: u64,
    started_us: Option<u64>,
}

fn timestamp(unix_us: u64) -> String {
    let seconds = unix_us / 1_000_000;
    let (days, rest) = ((seconds / 86_400) as i64, seconds % 86_400);
    let shifted = days + 719_468;
    let era = shifted.div_euclid(146_097);
    let day_of_era = shifted.rem_euclid(146_097);
    let year_of_era = (day_of_era - day_of_era / 1460 + day_of_era / 36_524 - day_of_era / 146_096) / 365;
    let day_of_year = day_of_era - (365 * year_of_era + year_of_era / 4 - year_of_era / 100);
    let slot = (5 * day_of_year + 2) / 153;
    let day = day_of_year - (153 * slot + 2) / 5 + 1;
    let month = if slot < 10 { slot + 3 } else { slot - 9 };
    let year = year_of_era + era * 400 + i64::from(month <= 2);
    format!(
        "{year:04}-{month:02}-{day:02}T{:02}:{:02}:{:02}.{:06}Z",
        rest / 3600,
        rest / 60 % 60,
        rest % 60,
        unix_us % 1_000_000
    )
}

pub fn logged(event: Value) -> Value {
    match event["type"].as_str() {
        Some(kind) if kind.starts_with("memory.") => super::outline::outline(kind, &event),
        _ => event,
    }
}

impl Journal {
    pub fn line(&mut self, kind: &str, fields: Map<String, Value>, unix_us: u64) -> String {
        let started = *self.started_us.get_or_insert(unix_us);
        let mut entry = fields;
        entry.insert("type".into(), json!(kind));
        entry.insert("sequence".into(), json!(self.sequence));
        entry.insert("timestamp".into(), json!(timestamp(unix_us)));
        entry.insert("timestamp_us".into(), json!(unix_us));
        entry.insert("elapsed_ms".into(), json!(unix_us.saturating_sub(started) as f64 / 1000.0));
        self.sequence += 1;
        Value::Object(entry).to_string() + "\n"
    }
}
