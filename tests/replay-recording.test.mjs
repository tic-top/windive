import assert from 'node:assert/strict'
import test from 'node:test'
import { replaySteps, replayEvent } from './replay/recording.mjs'

const incoming = (t, type, fields) => ({ t, kind: 'in', event: { type, ...fields } })
const outgoing = (t, type, id) => ({ t, kind: 'out', event: { type, event_id: id } })
const failure = (t, id) => incoming(t, 'error', {
  event_id: 'old-server-id', error: { code: 'internal_error', ...(id && { client_event_id: id }) }
})

test('replay delivers an early error relative to session creation without a client request', () => {
  const steps = replaySteps([incoming(0, 'session.created'), failure(0.125), incoming(1, 'session.closed')])
  assert.equal(steps.length, 1)
  const [step] = steps
  assert.deepEqual([step.causeType, step.ordinal, step.delay], ['session.created', 1, 0.125])
  assert.deepEqual(replayEvent(step, new Map()), { type: 'error', error: { code: 'internal_error' } })
})

test('an error after text acceptance keeps its delay and uses the current session’s prompt ID', () => {
  const steps = replaySteps([
    incoming(0, 'session.created'), outgoing(1, 'input.text.append', 'original'),
    incoming(1.25, 'input.accepted', { client_event_id: 'original' }), failure(1.375, 'original')
  ])
  assert.deepEqual(steps.map(s => [s.event.type, s.delay]), [['input.accepted', 0.25], ['error', 0.375]])
  for (const id of ['first', 'second']) {
    const sent = new Map([['input.text.append#1', { event: { event_id: id } }]])
    assert.equal(replayEvent(steps[0], sent).client_event_id, id)
    assert.equal(replayEvent(steps[1], sent).error.client_event_id, id)
  }
})

test('an error can reference a receipt earlier than the one that triggers its delivery', () => {
  const steps = replaySteps([
    incoming(0, 'session.created'), outgoing(1, 'computer.command.results', 'a'),
    outgoing(2, 'computer.command.results', 'b'), failure(2.75, 'a'), failure(3, 'unknown')
  ])
  const sent = new Map([
    ['computer.command.results#1', { event: { event_id: 'live-a' } }],
    ['computer.command.results#2', { event: { event_id: 'live-b' } }]
  ])
  assert.equal(steps.length, 2)
  assert.deepEqual([steps[0].causeType, steps[0].ordinal, steps[0].delay], ['computer.command.results', 2, 0.75])
  assert.equal(replayEvent(steps[0], sent).error.client_event_id, 'live-a')
  assert.equal(replayEvent(steps[1], sent).error.client_event_id, 'unmatched')
})
