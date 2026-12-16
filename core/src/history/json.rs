//! Value checks shared by the history modules. They mirror how the Swift
//! client reads `[String: Any]` decoded by `JSONSerialization`:
//! `RealtimeHistory.integer`, `identifier`, the `NSNumber`-but-not-`Bool`
//! checks and the sorted-key re-encoding used for digests and stored pages.

use base64::Engine as _;
use base64::engine::{DecodePaddingMode, GeneralPurpose, GeneralPurposeConfig};
use serde_json::{Map, Number, Value};

pub type Object = Map<String, Value>;

/// An integer: a JSON number without fraction or exponent that fits `i64`.
/// Booleans, floats (`1.0`, `1e2`) and strings are rejected, like
/// `RealtimeHistory.integer` (NSNumber, not CFBoolean, objCType not f/d).
/// Like Swift `Codable` `Int`, as the original decodes these fields (macOS baseline:
/// `task_id:Int`, `state_revision:Int?`, `window_index:Int?`):
/// an integral float such as `1.0` or `1e0` is that integer.
pub fn integer(value: Option<&Value>) -> Option<i64> {
    const LIMIT: f64 = 9_223_372_036_854_775_808.0; // 2^63
    match value {
        Some(Value::Number(number)) => number.as_i64().or_else(|| {
            number.as_f64().filter(|f| f.fract() == 0.0 && (-LIMIT..LIMIT).contains(f)).map(|f| f as i64)
        }),
        _ => None,
    }
}

/// Any JSON number (integer or float), but not a boolean.
pub fn number(value: Option<&Value>) -> Option<f64> {
    match value {
        Some(Value::Number(number)) => number.as_f64(),
        _ => None,
    }
}

pub fn string(value: Option<&Value>) -> Option<&str> {
    match value {
        Some(Value::String(text)) => Some(text),
        _ => None,
    }
}

pub(crate) fn session_id<'a>(value: Option<&'a Value>, expected: Option<&Value>) -> Option<&'a str> {
    string(value).filter(|id| !id.is_empty() && expected.is_none_or(|answer| answer.as_str() == Some(*id)))
}

/// Absent or JSON null (`event[key] == nil || event[key] is NSNull`).
pub fn missing(value: Option<&Value>) -> bool {
    matches!(value, None | Some(Value::Null))
}

/// `Set(keys).isSubset(of: allowed)`.
pub fn only(object: &Object, allowed: &[&str]) -> bool {
    object.keys().all(|key| allowed.contains(&key.as_str()))
}

/// Foundation's `CharacterSet.controlCharacters` is Unicode Cc and Cf.
pub(crate) fn is_format(character: char) -> bool {
    matches!(character as u32,
        0x00AD | 0x0600..=0x0605 | 0x061C | 0x06DD | 0x070F | 0x0890..=0x0891 | 0x08E2 | 0x180E
        | 0x200B..=0x200F | 0x202A..=0x202E | 0x2060..=0x2064 | 0x2066..=0x206F | 0xFEFF
        | 0xFFF9..=0xFFFB | 0x110BD | 0x110CD | 0x13430..=0x1343F | 0x1BCA0..=0x1BCA3
        | 0x1D173..=0x1D17A | 0xE0001 | 0xE0020..=0xE007F)
}

/// Non-empty and free of whitespace, newlines and control/format characters
/// (`whitespacesAndNewlines ∪ controlCharacters`).
pub fn plain_token(text: &str) -> bool {
    !text.is_empty() && !text.chars().any(|c| c.is_whitespace() || c.is_control() || is_format(c))
}

/// `RealtimeHistory.identifier`: a plain token of at most 512 UTF-8 bytes.
pub fn identifier(value: Option<&Value>) -> Option<&str> {
    string(value).filter(|text| text.len() <= 512 && plain_token(text))
}

/// Foundation `Data(base64Encoded:)`: standard alphabet, padding required,
/// no whitespace; non-zero trailing bits are tolerated.
const BASE64: GeneralPurpose = GeneralPurpose::new(
    &base64::alphabet::STANDARD,
    GeneralPurposeConfig::new()
        .with_decode_padding_mode(DecodePaddingMode::RequireCanonical)
        .with_decode_allow_trailing_bits(true),
);

pub fn base64_decode(text: &str) -> Option<Vec<u8>> {
    BASE64.decode(text).ok()
}

/// JWT segments (RFC 7515 base64url): URL-safe alphabet, with or without
/// padding, no whitespace; non-zero trailing bits are tolerated as above.
const BASE64URL: GeneralPurpose = GeneralPurpose::new(
    &base64::alphabet::URL_SAFE,
    GeneralPurposeConfig::new()
        .with_decode_padding_mode(DecodePaddingMode::Indifferent)
        .with_decode_allow_trailing_bits(true),
);

pub fn base64url_decode(text: &str) -> Option<Vec<u8>> {
    BASE64URL.decode(text).ok()
}

pub fn base64_encode(bytes: &[u8]) -> String {
    base64::engine::general_purpose::STANDARD.encode(bytes)
}

/// Sorted-key compact JSON, the encoding the Swift client produces with
/// `[.sortedKeys, .withoutEscapingSlashes]`. Floats with an integral value
/// below 2^53 are written as integers (`1.0` → `1`), as Foundation does.
pub fn canonical(value: &Value) -> Vec<u8> {
    serde_json::to_vec(&normalized(value)).expect("serializing a Value cannot fail")
}

fn normalized(value: &Value) -> Value {
    match value {
        Value::Number(number) if !number.is_i64() && !number.is_u64() => {
            let float = number.as_f64().unwrap_or(f64::NAN);
            if float.fract() == 0.0 && float.abs() < 9_007_199_254_740_992.0 {
                Value::Number(Number::from(float as i64))
            } else {
                value.clone()
            }
        }
        Value::Array(items) => Value::Array(items.iter().map(normalized).collect()),
        // serde_json's default Map is a BTreeMap, so keys serialize sorted.
        Value::Object(object) => Value::Object(object.iter().map(|(k, v)| (k.clone(), normalized(v))).collect()),
        _ => value.clone(),
    }
}

/// A JSON number from an `f64`, written as an integer when integral.
pub fn float(value: f64) -> Value {
    if value.fract() == 0.0 && value.abs() < 9_007_199_254_740_992.0 {
        Value::from(value as i64)
    } else {
        Number::from_f64(value).map_or(Value::Null, Value::Number)
    }
}

/// `UUID(uuidString:)`: 8-4-4-4-12 hex digits, either case.
pub fn is_uuid(text: &str) -> bool {
    let bytes = text.as_bytes();
    bytes.len() == 36
        && bytes.iter().enumerate().all(|(index, byte)| match index {
            8 | 13 | 18 | 23 => *byte == b'-',
            _ => byte.is_ascii_hexdigit(),
        })
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn integers_exclude_bools_and_fractions() {
        assert_eq!(integer(Some(&json!(3))), Some(3));
        assert_eq!(integer(Some(&json!(-1))), Some(-1));
        assert_eq!(integer(Some(&json!(1.0))), Some(1));
        assert_eq!(integer(Some(&serde_json::from_str::<Value>("1e0").unwrap())), Some(1));
        for value in [json!(true), json!(1.5), json!("1"), json!(null), json!(u64::MAX), json!(1e20)] {
            assert_eq!(integer(Some(&value)), None, "{value}");
        }
        assert_eq!(number(Some(&json!(true))), None);
        assert_eq!(number(Some(&json!(1.5))), Some(1.5));
    }

    #[test]
    fn tokens_reject_space_control_and_format() {
        assert!(plain_token("abc-1/é"));
        for bad in ["", "a b", "a\tb", "a\u{7}", "a\u{200b}", "a\u{feff}", "a\u{2028}", "a\u{a0}"] {
            assert!(!plain_token(bad), "{bad:?}");
        }
        assert!(identifier(Some(&json!("x".repeat(512)))).is_some());
        assert!(identifier(Some(&json!("x".repeat(513)))).is_none());
    }

    #[test]
    fn base64_matches_foundation() {
        assert_eq!(base64_decode("YWJj"), Some(b"abc".to_vec()));
        assert_eq!(base64_decode(""), Some(vec![]));
        assert_eq!(base64_decode("!"), None);
        assert_eq!(base64_decode("YWI"), None);
        assert_eq!(base64_decode("YW Jj"), None);
        assert_eq!(base64url_decode("Pz8-fg"), Some(b"??>~".to_vec()));
        assert_eq!(base64url_decode("YWI="), Some(b"ab".to_vec()));
        assert_eq!(base64url_decode("YWI"), Some(b"ab".to_vec()));
        assert_eq!(base64url_decode("Pz8+fg"), None, "standard alphabet");
    }

    #[test]
    fn canonical_sorts_and_writes_integral_floats_as_integers() {
        let value = json!({"b": 1.0, "a": [2.5, "x/y"], "c": {"z": 1, "y": true}});
        assert_eq!(canonical(&value), br#"{"a":[2.5,"x/y"],"b":1,"c":{"y":true,"z":1}}"#);
    }

    #[test]
    fn uuid_shape() {
        assert!(is_uuid("01234567-89ab-4def-8123-456789ABCDEF"));
        assert!(!is_uuid("01234567-89ab-4def-8123-456789abcde"));
        assert!(!is_uuid("01234567x89ab-4def-8123-456789abcdef"));
    }
}

/// Serde helper: byte vectors as standard base64 strings.
pub mod bytes {
    use serde::{Deserialize, Deserializer, Serializer, de::Error};

    pub fn serialize<S: Serializer>(bytes: &[u8], serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_str(&super::base64_encode(bytes))
    }

    pub fn deserialize<'de, D: Deserializer<'de>>(deserializer: D) -> Result<Vec<u8>, D::Error> {
        let text = String::deserialize(deserializer)?;
        super::base64_decode(&text).ok_or_else(|| D::Error::custom("invalid base64"))
    }
}
