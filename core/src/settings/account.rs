use serde_json::{Value, json};

use super::{Outcome, bad, text};
use crate::history::json::base64url_decode;
use crate::session_info::account_id;
use crate::ui::copy;

const EARLY_REFRESH_SECONDS: f64 = 60.0;
const SIGN_IN_HOST: &str = "auth.openai.com";

fn usable(token: &str, now: f64) -> bool {
    let mut parts = token.split('.').skip(1);
    let claims = parts.next().and_then(base64url_decode).and_then(|data| serde_json::from_slice::<Value>(&data).ok());
    let expires = claims.as_ref().and_then(|claims| claims["exp"].as_f64());
    expires.is_some_and(|expires| expires.is_finite() && now + EARLY_REFRESH_SECONDS < expires)
}

fn signed_out() -> (&'static str, String) {
    ("signedOut", copy::text("notice.signedOut", &[]))
}

pub fn credentials(request: &Value) -> Outcome {
    let phase = text(request, "phase")?;
    let refused = match &request["refused"] {
        Value::Null => false,
        value => value.as_bool().ok_or_else(|| bad("refused must be a boolean"))?,
    };
    if phase == "start" {
        return Ok(json!({"next": if refused { "refresh" } else { "read" }}));
    }
    let now = request["now"].as_f64().filter(|now| now.is_finite()).ok_or_else(|| bad("missing now"))?;
    let status = request["status"].as_object().ok_or(("invalidResponse", copy::text("notice.noLoginSession", &[])))?;
    let method = status.get("authMethod").and_then(Value::as_str);
    let token = status.get("authToken").and_then(Value::as_str).map(str::trim).filter(|token| !token.is_empty());
    match method {
        Some("chatgpt" | "chatgptAuthTokens") => {}
        Some("apikey") => return Err(("apiKey", copy::text("notice.apiKey", &[]))),
        _ => return Err(signed_out()),
    }
    let account = token.and_then(account_id);
    if let (Some(known), Some(current)) = (request["account"].as_str(), account.as_deref())
        && known != current
    {
        return Err(("accountChanged", copy::text("account.changed", &[])));
    }
    match (phase, token) {
        (phase @ ("read" | "refresh" | "reread"), Some(token)) if phase == "refresh" || usable(token, now) => {
            Ok(json!({"next": "use", "token": token, "account": account, "answered": refused}))
        }
        ("read", _) => Ok(json!({"next": "refresh", "account": account})),
        ("refresh", None) => Ok(json!({"next": "restart"})),
        ("reread", _) => Err(signed_out()),
        _ => Err(bad("phase must be start, read, refresh or reread")),
    }
}

pub fn state(request: &Value) -> Outcome {
    let state = match request["outcome"].as_str() {
        None => "checking",
        Some("use") => "connected",
        Some("apiKey") => "apiKey",
        Some("signedOut") => "signedOut",
        Some(_) => "unavailable",
    };
    let action = match state {
        "checking" | "connected" => None,
        "unavailable" => Some("retry"),
        _ => Some("signIn"),
    };
    Ok(json!({
        "state": state,
        "label": copy::text(&format!("account.{state}"), &[]),
        "action": action,
        "actionTitle": action.map(|action| copy::text(&format!("account.action.{action}"), &[])),
    }))
}

fn sign_in_page(url: &str) -> bool {
    let Some((scheme, rest)) = url.split_once("://") else { return false };
    let authority = rest.split(['/', '?', '#']).next().unwrap_or("");
    let host = authority.strip_suffix(":443").unwrap_or(authority);
    let printable = url.bytes().all(|byte| byte.is_ascii_graphic() && byte != b'\\');
    printable && scheme.eq_ignore_ascii_case("https") && host.eq_ignore_ascii_case(SIGN_IN_HOST)
}

pub fn login_started(request: &Value) -> Outcome {
    let result = &request["result"];
    match (result["loginId"].as_str(), result["authUrl"].as_str()) {
        (Some(id), Some(url)) if !id.is_empty() && sign_in_page(url) => Ok(json!({"loginId": id, "authUrl": url})),
        _ => Err(("invalidResponse", copy::text("account.pageFailed", &[]))),
    }
}

pub fn login_event(request: &Value) -> Outcome {
    let id = text(request, "loginId")?;
    let message = &request["message"];
    let params = &message["params"];
    if message["method"] != "account/login/completed" || params["loginId"].as_str() != Some(id) {
        return Ok(json!({"done": false}));
    }
    if params["success"] == true {
        return Ok(json!({"done": true}));
    }
    let reason = params["error"].as_str().filter(|reason| !reason.is_empty()).map(str::to_owned);
    Err(("loginFailed", reason.unwrap_or_else(|| copy::text("account.loginFailed", &[]))))
}
