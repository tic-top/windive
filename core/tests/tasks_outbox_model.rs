use std::collections::BTreeSet;

use SkydiveCore::tasks::{Store, api};
use serde_json::{Map, Value, json};

const NOW: f64 = 1_000_000_000.0;

struct Rng(u64);

impl Rng {
    fn next(&mut self) -> u64 {
        self.0 ^= self.0 << 13;
        self.0 ^= self.0 >> 7;
        self.0 ^= self.0 << 17;
        self.0
    }

    fn below(&mut self, count: usize) -> usize {
        (self.next() % count as u64) as usize
    }
}

struct Host {
    store: Store,
    rows: Map<String, Value>,
    epoch: u32,
}

impl Host {
    fn call(&mut self, request: Value) -> (Value, Vec<Value>) {
        let response = api::call(Some(&mut self.store), &request, NOW);
        assert!(response["error"].is_null(), "{request} {response}");
        let mut replies = response["replies"].as_array().cloned().unwrap_or_default();
        if !response["persist"].is_null() {
            let change = &response["persist"];
            for (key, value) in change["put"].as_object().unwrap() {
                self.rows.insert(key.clone(), value.clone());
            }
            for key in change["delete"].as_array().unwrap() {
                self.rows.remove(key.as_str().unwrap());
            }
            let settled = api::call(Some(&mut self.store), &json!({"op": "settle", "committed": true}), NOW);
            if response["settles"] == true {
                replies.extend(settled["replies"].as_array().cloned().unwrap_or_default());
            }
        }
        (response, replies)
    }

    fn restart(&mut self) {
        self.store = Store::default();
        let rows = Value::Object(self.rows.clone());
        self.call(json!({"op": "load", "rows": rows}));
        self.begin();
    }

    fn begin(&mut self) {
        self.epoch += 1;
        let epoch = format!("e{}", self.epoch);
        self.call(json!({"op": "begin", "epoch": epoch, "pid": 7, "process": "p", "otherWriterAlive": false,
            "updateId": format!("prune-{epoch}"), "outbox": true}));
    }
}

fn texts(replies: &[Value]) -> Vec<String> {
    replies
        .iter()
        .filter(|reply| reply["type"] == "input.text.append")
        .map(|reply| reply["submission_id"].as_str().unwrap().to_owned())
        .collect()
}

struct Run {
    host: Host,
    rng: Rng,
    submitted: Vec<String>,
    counter: usize,
    accepted: BTreeSet<String>,
    settled: BTreeSet<String>,
    gone: BTreeSet<String>,
    emitted: Vec<String>,
    connected: bool,
    next_task: i64,
    log: Vec<String>,
}

impl Run {
    fn new(seed: u64) -> Self {
        let mut host = Host { store: Store::default(), rows: Map::new(), epoch: 0 };
        host.begin();
        Self {
            host,
            rng: Rng(seed),
            submitted: Vec::new(),
            counter: 0,
            accepted: BTreeSet::new(),
            settled: BTreeSet::new(),
            gone: BTreeSet::new(),
            emitted: Vec::new(),
            connected: false,
            next_task: 1,
            log: Vec::new(),
        }
    }

    fn emit(&mut self, ids: Vec<String>) {
        for id in ids {
            assert!(!self.emitted.contains(&id), "{id} went out twice on one connection\n{}", self.log.join("\n"));
            assert!(!self.settled.contains(&id), "{id} went out after it settled\n{}", self.log.join("\n"));
            assert!(!self.gone.contains(&id), "{id} went out after it was withdrawn\n{}", self.log.join("\n"));
            self.emitted.push(id);
        }
    }

    fn submit(&mut self) {
        self.counter += 1;
        let id = format!("s{}", self.counter);
        self.log.push(format!("submit {id}"));
        let (_, replies) = self.host.call(json!({"op": "submit", "id": id, "text": format!("text {id}")}));
        if self.connected {
            self.submitted.push(id);
            self.emit(texts(&replies));
        } else if replies.is_empty() {
            self.submitted.push(id);
        } else {
            self.log.push(format!("send to a lost peer failed, withdraw {id}"));
            self.host.call(json!({"op": "withdraw", "id": id}));
        }
    }

    fn connect(&mut self) {
        self.log.push("connect".into());
        self.host.call(json!({"op": "claim", "allowResume": true, "sessionId": "00000001-0000-4000-8000-000000000000"}));
        let (offer, _) = self.host.call(json!({"op": "offer", "restore": "pagedTasks"}));
        let fields = &offer["ok"];
        let carried: Vec<String> = fields["input"]
            .as_array()
            .map_or(&[][..], Vec::as_slice)
            .iter()
            .map(|message| message["submission_id"].as_str().unwrap().to_owned())
            .collect();
        self.emitted.clear();
        self.connected = false;
        self.emit(carried);
        let created = json!({"type": "session.created", "session": {"id": "live",
            "state_revision": fields["state_snapshot"]["revision"], "window_index": 0, "history": fields["history"]}});
        let (_, replies) = self.host.call(json!({"op": "receive", "transferId": "t", "event": created}));
        self.connected = true;
        self.emit(texts(&replies));
    }

    fn lose(&mut self) {
        self.log.push("lose".into());
        self.connected = false;
        if self.rng.below(4) == 0 {
            self.log.push("end keeping the text".into());
            self.host.call(json!({"op": "end", "forgetSession": false, "keepPending": true}));
            self.host.restart();
        }
    }

    fn accept(&mut self) {
        let waiting: Vec<String> = self.emitted.iter().filter(|id| !self.accepted.contains(*id) || self.rng.below(2) == 0).cloned().collect();
        if waiting.is_empty() {
            return;
        }
        let id = waiting[self.rng.below(waiting.len())].clone();
        self.log.push(format!("accepted {id}"));
        let event = json!({"type": "input.accepted", "delivery": "inference_transport", "client_event_id": id, "submission_id": id});
        let (_, replies) = self.host.call(json!({"op": "receive", "transferId": "t", "event": event}));
        self.accepted.insert(id);
        self.emit(texts(&replies));
    }

    fn update(&mut self) {
        let ready: Vec<String> = self.emitted.iter().filter(|id| self.accepted.contains(*id)).cloned().collect();
        if ready.is_empty() {
            return;
        }
        let id = ready[self.rng.below(ready.len())].clone();
        self.update_for(&id);
    }

    fn refuse(&mut self) {
        let open: Vec<String> = self.emitted.iter().filter(|id| !self.settled.contains(*id)).cloned().collect();
        if open.is_empty() {
            return;
        }
        let id = open[self.rng.below(open.len())].clone();
        self.log.push(format!("refused {id}"));
        let (_, replies) = self.host.call(json!({"op": "refused", "id": id}));
        self.gone.insert(id);
        self.emit(texts(&replies));
    }

    fn stop(&mut self) {
        self.log.push("stop".into());
        self.host.call(json!({"op": "end", "forgetSession": false, "keepPending": false}));
        self.host.restart();
        self.connected = false;
        for id in self.submitted.clone() {
            if !self.settled.contains(&id) {
                self.gone.insert(id);
            }
        }
    }

    fn step(&mut self) {
        match (self.connected, self.rng.below(24)) {
            (_, 0..=5) => self.submit(),
            (false, _) => self.connect(),
            (true, 6..=9) => self.accept(),
            (true, 10..=15) => self.update(),
            (true, 16) => self.refuse(),
            (true, 17) => self.stop(),
            (true, _) => self.lose(),
        }
    }

    fn drain(&mut self) {
        for _ in 0..(self.submitted.len() + 3) {
            self.connect();
            loop {
                let before = (self.accepted.len(), self.settled.len(), self.emitted.len());
                let ids = self.emitted.clone();
                for id in ids {
                    if self.settled.contains(&id) || self.gone.contains(&id) {
                        continue;
                    }
                    if !self.accepted.contains(&id) || self.rng.below(2) == 0 {
                        let event = json!({"type": "input.accepted", "delivery": "inference_transport",
                            "client_event_id": id, "submission_id": id});
                        let (_, replies) = self.host.call(json!({"op": "receive", "transferId": "t", "event": event}));
                        self.accepted.insert(id.clone());
                        self.emit(texts(&replies));
                    }
                    self.emitted.retain(|known| known != &id);
                    self.emitted.push(id.clone());
                    self.update_for(&id);
                }
                if before == (self.accepted.len(), self.settled.len(), self.emitted.len()) {
                    break;
                }
            }
        }
    }

    fn update_for(&mut self, id: &str) {
        if self.settled.contains(id) || self.gone.contains(id) {
            return;
        }
        let (state, _) = self.host.call(json!({"op": "state"}));
        let revision = state["state"]["revision"].as_i64().unwrap();
        let task = self.next_task;
        self.next_task += 1;
        let event = json!({"type": "memory.update", "event_id": "e", "update": {"update_id": format!("u{task}"),
            "base_revision": revision, "next_task_id": task + 1,
            "upsert_tasks": [{"id": task, "title": "T", "request": "r", "source": "typed", "state": "active",
                "hidden": false, "created": 999999001, "submission_id": id}],
            "delete_task_ids": [], "upsert_files": [], "delete_file_ids": [], "upsert_items": [], "delete_item_ids": []}});
        let (_, replies) = self.host.call(json!({"op": "receive", "transferId": "t", "event": event}));
        self.log.push(format!("task for {id}"));
        self.settled.insert(id.to_owned());
        self.emit(texts(&replies));
    }
}

#[test]
fn texts_never_go_out_twice_and_are_never_lost() {
    let seeds = std::env::var("OUTBOX_MODEL_SEEDS").ok().and_then(|count| count.parse().ok()).unwrap_or(400u64);
    for seed in 1..=seeds {
        let mut run = Run::new(seed.wrapping_mul(0x9E37_79B9_7F4A_7C15));
        for _ in 0..80 {
            run.step();
        }
        run.drain();
        let (pending, _) = run.host.call(json!({"op": "pending"}));
        assert_eq!(pending["ok"], json!([]), "seed {seed} left texts behind\n{}", run.log.join("\n"));
        for id in &run.submitted {
            assert!(
                run.settled.contains(id) || run.gone.contains(id),
                "seed {seed}: {id} was lost\n{}",
                run.log.join("\n")
            );
        }
    }
}
