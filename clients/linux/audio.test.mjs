import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import { test } from 'node:test'
import { fileURLToPath } from 'node:url'
import { play, tone, transmitAudio } from './audio.mjs'

test('PCM split at arbitrary byte boundaries retains stereo samples and a 48 kHz clock', async () => {
  const controller = new AbortController()
  const generated = tone(controller.signal)
  const frame = (await generated.next()).value
  await generated.return()
  assert.equal(frame.length, 3840)
  for (let offset = 0; offset < frame.length; offset += 4) {
    assert.equal(frame.readInt16LE(offset), frame.readInt16LE(offset + 2))
  }
  const input = Buffer.concat([frame, Buffer.alloc(3840), frame, frame])
  const packets = []
  await transmitAudio([input.subarray(0, 957), input.subarray(957, 9600), input.subarray(9600)], packet => {
    packets.push(packet)
    if (packets.length === 3) controller.abort()
  }, controller.signal)
  assert.deepEqual(packets.map(packet => packet.type), ['pcm', 'pcm', 'pcm'])
  assert.deepEqual(packets.map(packet => packet.timestamp), [0, 960, 1920])
  assert.deepEqual(packets.map(packet => play(packet.samples)), [true, false, true])
  assert.deepEqual(Buffer.concat(packets.map(packet => Buffer.from(packet.samples, 'base64'))), input.subarray(0, 11520))
})

test('partial frames are never transmitted and unexpected microphone loss stops sharing', async () => {
  const send = () => assert.fail('partial microphone frame')
  await assert.rejects(transmitAudio([Buffer.alloc(3839)], send, new AbortController().signal), /Microphone stream ended/)
  await transmitAudio([Buffer.alloc(3840)], send, AbortSignal.abort())
})

test('playback skips congested output without delaying the control channel', () => {
  const samples = Buffer.alloc(3840, 1)
  const writes = []
  const sink = { writableLength: 6 * 3840, write: data => writes.push(data) }
  play(samples.toString('base64'), sink)
  assert.equal(writes.length, 0)
  sink.writableLength = 0
  play(samples.toString('base64'), sink)
  assert.deepEqual(writes, [samples])
  for (const length of [0, 3, 23044]) {
    assert.throws(() => play(Buffer.alloc(length).toString('base64'), sink), /Invalid stereo PCM/)
  }
})

test('voice cannot send synthetic media off loopback or silently change the audio device', () => {
  const cli = fileURLToPath(new URL('windive.mjs', import.meta.url))
  for (const [options, expected] of [
    [[], /local gateway/], [['--listen'], /already includes playback/], [['--audio-backend', 'invalid'], /pipewire or alsa/],
    [['--check', 'test'], /--check ID alone/], [['--check', ''], /--check ID alone/]
  ]) {
    const result = spawnSync(process.execPath, [cli, '--pattern', '--voice', '--signal', 'https://example.invalid/', ...options],
      { encoding: 'utf8', timeout: 3000 })
    assert.equal(result.status, 1)
    assert.match(result.stderr, expected)
  }
})
