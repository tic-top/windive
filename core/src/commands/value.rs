//! JSON value reads with the semantics the macOS client had on
//! `JSONSerialization` output, which the command protocol was written against:
//! a number is any JSON number but never a boolean, and an integer is a number
//! whose value converts to the integer type exactly (`NSNumber as? Int`), so
//! `3` and `3.0` are integers and `3.5` is not.

use serde_json::{Map, Value};

pub type Object = Map<String, Value>;

/// A finite JSON number, not a boolean.
pub fn number(value: Option<&Value>) -> Option<f64> {
    match value {
        Some(Value::Number(number)) => number.as_f64().filter(|value| value.is_finite()),
        _ => None,
    }
}

/// `NSNumber as? Int64`: an integral number representable as `i64`.
pub fn integer(value: Option<&Value>) -> Option<i64> {
    let Some(Value::Number(number)) = value else { return None };
    if let Some(value) = number.as_i64() {
        return Some(value);
    }
    if number.is_u64() {
        return None;
    }
    let value = number.as_f64()?;
    // -2^63 is exact; 2^63 is the first value past i64::MAX.
    (value.fract() == 0.0 && (-9_223_372_036_854_775_808.0..9_223_372_036_854_775_808.0).contains(&value))
        .then_some(value as i64)
}

/// `NSNumber as? UInt64`: an integral number representable as `u64`.
pub fn unsigned(value: Option<&Value>) -> Option<u64> {
    let Some(Value::Number(number)) = value else { return None };
    if let Some(value) = number.as_u64() {
        return Some(value);
    }
    if number.is_i64() {
        return None;
    }
    let value = number.as_f64()?;
    (value.fract() == 0.0 && (0.0..18_446_744_073_709_551_616.0).contains(&value)).then_some(value as u64)
}

pub fn string(value: Option<&Value>) -> Option<&str> {
    match value {
        Some(Value::String(text)) => Some(text),
        _ => None,
    }
}

/// Absent or JSON null (`dictionary[key] == nil` after dropping `NSNull`).
pub fn missing(value: Option<&Value>) -> bool {
    matches!(value, None | Some(Value::Null))
}

/// The object without its null members (`filter { !($0.value is NSNull) }`).
pub fn without_nulls(object: &Object) -> Object {
    object.iter().filter(|(_, value)| !value.is_null()).map(|(key, value)| (key.clone(), value.clone())).collect()
}

/// Unicode White_Space, which is what Foundation's `whitespacesAndNewlines` holds.
pub fn is_space(character: char) -> bool {
    character.is_whitespace()
}

/// Foundation `CharacterSet.controlCharacters`: Unicode Cc and Cf.
pub fn is_control(character: char) -> bool {
    character.is_control() || crate::history::json::is_format(character)
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn integers_follow_nsnumber_bridging() {
        assert_eq!(integer(Some(&json!(3))), Some(3));
        assert_eq!(integer(Some(&json!(3.0))), Some(3));
        assert_eq!(integer(Some(&json!(-2.0))), Some(-2));
        assert_eq!(integer(Some(&json!(3.5))), None);
        assert_eq!(integer(Some(&json!(true))), None);
        assert_eq!(integer(Some(&json!("3"))), None);
        assert_eq!(integer(Some(&json!(u64::MAX))), None);
        assert_eq!(integer(Some(&json!(1e19))), None);
        assert_eq!(unsigned(Some(&json!(u64::MAX))), Some(u64::MAX));
        assert_eq!(unsigned(Some(&json!(-1))), None);
        assert_eq!(unsigned(Some(&json!(17.0))), Some(17));
        assert_eq!(number(Some(&json!(false))), None);
    }
}
