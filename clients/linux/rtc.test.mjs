import assert from 'node:assert/strict'
import { PassThrough, Readable, Writable } from 'node:stream'
import { test } from 'node:test'
import { control, rtcEvents, sendRtc } from './rtc.mjs'

function header(type, length) {
  const bytes = Buffer.alloc(5)
  bytes[0] = type
  bytes.writeUInt32LE(length, 1)
  return bytes
}

const decode = chunks => Array.fromAsync(rtcEvents(Readable.from(chunks), new AbortController().signal))

test('binary video and microphone writes stay ordered under backpressure without copying their payloads', async () => {
  const writes = []
  const output = new Writable({ highWaterMark: 1, write(data, encoding, done) {
    writes.push(data)
    setImmediate(done)
  } })
  const { signal } = new AbortController()
  const frame = Buffer.alloc(8 * 1024 * 1024, 0xff)
  const samples = Buffer.alloc(3840, 0xa5)
  const command = { type: 'outbound', request: { op: 'text', text: '共享\n测试' } }
  await Promise.all([
    sendRtc(output, { type: 'captured', captureNtpUs: 0xffeeddccbbaa9988n, submittedUs: 23, displayUs: 19, annexB: frame }, signal),
    sendRtc(output, { type: 'pcm', samples, timestamp: 0xffffffff }, signal),
    sendRtc(output, command, signal)
  ])
  assert.equal(writes.length, 5)
  assert.deepEqual(writes[0].subarray(0, 5), header(4, frame.length + 24))
  assert.equal(writes[0].readBigUInt64LE(5), 0xffeeddccbbaa9988n)
  assert.equal(writes[0].readBigInt64LE(13), 23n)
  assert.equal(writes[0].readBigInt64LE(21), 19n)
  assert.equal(writes[1], frame)
  assert.deepEqual(writes[2], Buffer.concat([header(2, 3844), Buffer.alloc(4, 0xff)]))
  assert.equal(writes[3], samples)
  const json = Buffer.from(JSON.stringify(command))
  assert.deepEqual(writes[4], Buffer.concat([header(0, json.length), json]))
})

test('RTC downlink decodes split and coalesced events, including variable-length stereo playback', async () => {
  const body = Buffer.from('{"type":"data","text":"回环"}')
  const samples = Buffer.from([0, 255, 10, 13, 3, 2, 1, 0])
  const opus = Buffer.alloc(1275, 0xf8)
  const bytes = Buffer.concat([header(0, body.length), body,
    header(2, samples.length + 4), Buffer.alloc(4, 0xff), samples,
    header(3, opus.length + 4), Buffer.alloc(4), opus])
  const expected = [{ type: 'data', text: '回环' }, { type: 'playback', timestamp: 0xffffffff, samples },
    { type: 'audio', timestamp: 0, opus }]
  assert.deepEqual(await decode([bytes]), expected)
  assert.deepEqual(await decode([...bytes].map(byte => Buffer.from([byte]))), expected)
})

test('RTC rejects old media JSON, malformed UTF-8, partial bodies and impossible lengths before allocation', async () => {
  const old = Buffer.from('{"type":"playback","samples":"AQIDBA=="}')
  for (const chunk of [Buffer.from('{"type":"ready"}\n'), Buffer.concat([header(0, old.length), old]),
    Buffer.from([0, 1]), header(0, 0), header(0, 1024 * 1024 + 1), header(1, 12), header(2, 4),
    header(2, 9), header(2, 23048), header(3, 4), header(3, 1280), header(4, 0xffffffff)]) {
    await assert.rejects(decode([chunk]), /Invalid RTC|Truncated/)
  }
  await assert.rejects(decode([header(2, 3844), Buffer.alloc(3843)]), /Truncated/)
  const invalid = Buffer.from('{"type":"data","text":"?"}')
  invalid[invalid.indexOf('?')] = 255
  await assert.rejects(decode([header(0, invalid.length), invalid]), /utf-8/)
  const output = { write: () => assert.fail('invalid message emitted bytes') }
  await assert.rejects(sendRtc(output, { type: 'pcm', samples: Buffer.alloc(3839) }, new AbortController().signal), /Invalid microphone/)
  await assert.rejects(sendRtc(output, { type: 'captured', annexB: Buffer.alloc(8 * 1024 * 1024 + 1) }, new AbortController().signal), /Invalid capture/)
  assert.throws(() => control({ type: 'answer', sdp: 'a'.repeat(1024 * 1024) }), /Oversized/)
})

test('canceling a stalled RTC receive does not destroy the pipe before local close', async () => {
  const input = new PassThrough()
  const controller = new AbortController()
  const pending = rtcEvents(input, controller.signal).next()
  input.write(header(2, 3844))
  controller.abort()
  await assert.rejects(pending, { name: 'AbortError' })
  assert.equal(input.destroyed, false)
  input.destroy()
})
