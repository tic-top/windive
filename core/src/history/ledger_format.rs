use serde_json::{Value, json};

use super::json::{base64_decode, base64_encode};

const APPLICATION_ID: u32 = 0x534B4C34;
const USER_VERSION: u32 = 4;
const MARKER: [u8; 1] = [0];
const KEY_BYTES: usize = 32;
const SLOT_BYTES: usize = 32;
const NONCE_BYTES: usize = 12;
const TAG_BYTES: usize = 16;
const DOMAIN: &str = "openskydive-ledger-v4/";

fn aad(slot: &[u8]) -> String {
    let mut bytes = format!("{DOMAIN}row/").into_bytes();
    bytes.extend_from_slice(slot);
    base64_encode(&bytes)
}

pub(super) fn contract() -> Value {
    let marker_bytes = MARKER.len();
    let overhead = NONCE_BYTES + TAG_BYTES;
    json!({
        "applicationId": APPLICATION_ID,
        "userVersion": USER_VERSION,
        "initializeSQL": format!(
            "CREATE TABLE state(slot BLOB PRIMARY KEY NOT NULL CHECK(length(slot) IN ({marker_bytes},{SLOT_BYTES})), \
             sealed BLOB NOT NULL CHECK(length(sealed)>={overhead})) WITHOUT ROWID; \
             PRAGMA application_id=0x{APPLICATION_ID:08X}; PRAGMA user_version={USER_VERSION};"
        ),
        "readSQL": "SELECT sealed FROM state WHERE slot = ?",
        "writeSQL": "INSERT OR REPLACE INTO state(slot, sealed) VALUES (?, ?)",
        "markerSlot": base64_encode(&MARKER),
        "markerAAD": aad(&MARKER),
        "keyBytes": KEY_BYTES,
        "nonceBytes": NONCE_BYTES,
        "tagBytes": TAG_BYTES,
        "encryptionLabel": base64_encode(format!("{DOMAIN}encryption").as_bytes()),
        "indexLabel": base64_encode(format!("{DOMAIN}index").as_bytes()),
    })
}

pub(super) fn row_aad(token: &str) -> Option<Value> {
    if token.len() != SLOT_BYTES.div_ceil(3) * 4 {
        return None;
    }
    let slot = base64_decode(token)?;
    (slot.len() == SLOT_BYTES).then(|| json!({"aad": aad(&slot)}))
}
