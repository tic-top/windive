use serde_json::{Value, json};

use super::Failure;
use crate::history::json::{base64_encode, plain_token};
use crate::history::sha256_hex;

const APPLICATION_ID: u32 = 0x534B_5441;
const USER_VERSION: u32 = 4;
const DOMAIN: &str = "openskydive-tasks/";
const SLOT_BYTES: usize = 32;
const NONCE_BYTES: usize = 12;
const TAG_BYTES: usize = 16;
const MARKER: [u8; 1] = [0];
const SUFFIX: &str = ".sqlite";

fn domain(name: &str) -> String {
    base64_encode(format!("{DOMAIN}{name}").as_bytes())
}

fn table(name: &str) -> String {
    let overhead = NONCE_BYTES + TAG_BYTES;
    format!(
        "CREATE TABLE {name}(slot BLOB PRIMARY KEY NOT NULL CHECK(length(slot) IN ({},{SLOT_BYTES})), \
         sealed BLOB NOT NULL CHECK(length(sealed)>={overhead})) WITHOUT ROWID;",
        MARKER.len()
    )
}

fn format() -> Value {
    json!({
        "applicationId": APPLICATION_ID,
        "userVersion": USER_VERSION,
        "initializeSQL": format!(
            "{} {} {} PRAGMA application_id={APPLICATION_ID}; PRAGMA user_version={USER_VERSION};",
            table("marker"), table("rows"), table("blobs")
        ),
        "readSQL": "SELECT sealed FROM marker WHERE slot = ?",
        "writeSQL": "INSERT OR REPLACE INTO marker(slot, sealed) VALUES (?, ?)",
        "markerSlot": base64_encode(&MARKER),
        "markerAAD": domain("marker"),
        "keyBytes": 32,
        "nonceBytes": NONCE_BYTES,
        "tagBytes": TAG_BYTES,
        "encryptionLabel": domain("encryption"),
        "indexLabel": domain("index"),
    })
}

fn statements(table: &str) -> Value {
    json!({
        "aadPrefix": domain(&format!("{table}/")),
        "list": format!("SELECT slot, sealed FROM {table}"),
        "read": format!("SELECT sealed FROM {table} WHERE slot = ?"),
        "write": format!("INSERT OR REPLACE INTO {table}(slot, sealed) VALUES (?, ?)"),
        "delete": format!("DELETE FROM {table} WHERE slot = ?"),
    })
}

pub fn contract(account: &str, target: &str) -> Result<Value, Failure> {
    if !plain_token(account) || !plain_token(target) {
        return Err(Failure::BadRequest);
    }
    let owner = json!([account, target]).to_string();
    Ok(json!({
        "format": format(),
        "rows": statements("rows"),
        "blobs": statements("blobs"),
        "file": format!("{}{SUFFIX}", sha256_hex(owner.as_bytes())),
        "keyTag": sha256_hex(account.as_bytes()),
        "owner": base64_encode(owner.as_bytes()),
    }))
}

pub fn forget() -> Value {
    json!({
        "suffix": SUFFIX,
        "sidecars": ["-wal", "-shm"],
        "keptMarker": "enabled",
        "resetMarker": ".reset",
        "keyLock": "keys.lock",
        "sql": "PRAGMA secure_delete=ON; BEGIN IMMEDIATE; DELETE FROM rows; DELETE FROM blobs; COMMIT; \
            PRAGMA wal_checkpoint(TRUNCATE);",
    })
}
