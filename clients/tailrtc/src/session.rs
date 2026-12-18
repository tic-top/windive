use SkydiveCore::application::{Application, call};
use serde_json::{Value, json};

pub struct Session {
    application: Application,
    id: String,
    generation: u64,
}

impl Session {
    pub fn linux_offer(sdp: &str) -> Result<Value, &'static str> {
        let request = json!({"op":"offer", "platform":"linux", "minimal":true, "sdp":sdp});
        SkydiveCore::session_api::session_call(None, &request)
            .get_mut("ok")
            .map(Value::take)
            .ok_or("invalid Linux offer")
    }

    pub fn outbound(&mut self, id: String, request: Value) -> Result<String, &'static str> {
        if !matches!(
            request["op"].as_str(),
            Some("text" | "result" | "closeMessage")
        ) {
            return Err("unsupported outbound event");
        }
        let mut response = call(None, &request);
        let message = response.get_mut("ok").ok_or("invalid outbound event")?;
        if request["op"] == "text" {
            let state = call(
                Some(&mut self.application),
                &json!({"version":1,"op":"submit",
                "generation":self.generation,"id":id}),
            );
            if state["ok"]["task"] != "submitting" || state["ok"]["ignored"] == true {
                return Err("cannot submit before session confirmation");
            }
        }
        message["event_id"] = id.into();
        Ok(message.to_string())
    }

    pub fn start(id: String, voice: bool) -> Result<Self, &'static str> {
        if id.is_empty() {
            return Err("missing session ID");
        }
        let mut application = Application::default();
        let start = call(
            Some(&mut application),
            &json!({"version":1,"op":"start","voice":voice}),
        );
        let generation = start["ok"]["generation"]
            .as_u64()
            .ok_or("could not start session")?;
        Ok(Self {
            application,
            id,
            generation,
        })
    }

    pub fn server(&mut self, text: &str) -> Result<Value, &'static str> {
        let event: Value = serde_json::from_str(text).map_err(|_| "expected a Skydive event")?;
        let request = json!({"version":1, "op":"server", "event":event,
            "generation":self.generation, "expectedSessionId":self.id});
        let mut reply = call(Some(&mut self.application), &request);
        reply
            .get_mut("ok")
            .map(Value::take)
            .ok_or("Skydive rejected the event")
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn unverified_sessions_fail_closed() {
        let mut session = Session::start("expected".into(), false).unwrap();
        assert!(
            session
                .server(r#"{"type":"session.created","session":{"id":"different"}}"#)
                .is_err()
        );
        let mut session = Session::start("expected".into(), false).unwrap();
        assert!(session.server(r#"{"type":"input.accepted"}"#).is_err());
    }
}
