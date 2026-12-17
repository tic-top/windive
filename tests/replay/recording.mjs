export const causeTypes = new Set(["input.text.append", "computer.command.results", "input.audio.commit", "computer.input.nack"]);

export function replaySteps(recorded) {
  const recordedStart = recorded.find(r => r.kind === "meta" && r.ntp_ms_at_start)?.ntp_ms_at_start;
  const counts = new Map();
  const references = new Map();
  const steps = [];
  let cause;
  for (const { kind, event, t } of recorded) {
    const type = event?.type;
    if (kind === "out" && causeTypes.has(type)) {
      const ordinal = (counts.get(type) ?? 0) + 1;
      counts.set(type, ordinal);
      cause = { type, ordinal, t };
      if (event.event_id) references.set(event.event_id, `${type}#${ordinal}`);
      continue;
    }
    if (kind !== "in" || !type || type === "session.closed") continue;
    if (type === "session.created") {
      cause = { type, ordinal: 1, t };
      continue;
    }
    if (!cause || (cause.type === "session.created" && type !== "error")) continue;
    const ages = (event.updates ?? []).map(u => u.input_video_capture_ntp_ms).filter(Boolean)
      .map(ntp => t - (recordedStart ? (ntp - recordedStart) / 1000 : null)).filter(Number.isFinite);
    steps.push({ event, causeType: cause.type, ordinal: cause.ordinal, delay: t - cause.t,
      frameAge: ages.length ? Math.min(...ages) : null, reference: references.get(event.error?.client_event_id) });
  }
  return steps;
}

export function replayEvent(step, sent) {
  const event = structuredClone(step.event);
  delete event.event_id;
  if (event.type === "input.accepted" && event.client_event_id) {
    event.client_event_id = sent.get(`${step.causeType}#${step.ordinal}`).event.event_id;
  }
  if (event.type === "error" && event.error?.client_event_id) {
    event.error.client_event_id = sent.get(step.reference)?.event.event_id ?? "unmatched";
  }
  return event;
}
