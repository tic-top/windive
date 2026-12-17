use SkydiveCore::application::{Application, call};
use serde_json::{Value, json};

pub struct Session {
    application: Application,
    id: String,
    generation: u64,
}

impl Session {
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
