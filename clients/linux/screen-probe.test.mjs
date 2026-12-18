import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { test } from 'node:test'
import { checkPixels, isolatedEnvironment, sample, testPattern, verifyScreen } from './screen-probe.mjs'

const env = { XDG_RUNTIME_DIR: '/tmp/windive-screen-abcd1234', HYPRLAND_INSTANCE_SIGNATURE: 'isolated', WAYLAND_DISPLAY: 'wayland-8' }
const card = { pid: 777, title: 'test-pattern' }
const monitor = { name: 'HEADLESS-1', id: 0, width: 1280, height: 720, scale: 1, transform: 0, refreshRate: 59.94 }
const client = { ...card, monitor: 0, mapped: true, hidden: false, fullscreen: 2, size: [1280, 720] }
const fixture = {
  instances: [{ instance: 'isolated', wl_socket: 'wayland-8' }], monitors: [monitor],
  layers: { 'HEADLESS-1': { levels: { 0: [], 1: [], 2: [], 3: [] } } }, clients: [client]
}

test('only one isolated Wayland instance, a dedicated headless output and our full-screen card are allowed', () => {
  const child = isolatedEnvironment({ ...env, DISPLAY: ':1', SKYDIVE_SIGNAL: 'https://example.invalid' })
  assert.equal(child.SDL_VIDEODRIVER, 'wayland')
  assert.equal(child.DISPLAY, undefined)
  assert.equal(child.SKYDIVE_SIGNAL, undefined)
  for (const override of [{ XDG_RUNTIME_DIR: '/run/user/1000' }, { WAYLAND_SOCKET: '3' }, { WAYLAND_DISPLAY: '../wayland-0' }]) {
    assert.throws(() => isolatedEnvironment({ ...env, ...override }), /dedicated/)
  }
  const query = override => (name, argument) => {
    if (name === 'monitors') assert.equal(argument, 'all')
    return { ...fixture, ...override }[name]
  }
  assert.equal(verifyScreen(query({ clients: [] }), env).name, 'HEADLESS-1')
  assert.throws(() => verifyScreen(query({}), env), /not empty/)
  assert.equal(verifyScreen(query({}), env, card).refresh, 60)
  for (const override of [{ monitors: [{ ...monitor, name: 'DP-1' }] }, { monitors: [monitor, monitor] },
    { layers: { 'HEADLESS-1': { levels: { 2: [{}] } } } }, { instances: [{ ...fixture.instances[0], wl_socket: 'wayland-0' }] },
    { clients: [{ ...client, pid: 123 }] }, { clients: [client, client] }, { clients: [{ ...client, title: 'other' }] }]) {
    assert.throws(() => verifyScreen(query(override), env, card))
  }
  for (const override of [{ hidden: true }, { mapped: false }, { fullscreen: 0 }, { size: [0, 0] }]) {
    assert.equal(verifyScreen(query({ clients: [{ ...client, ...override }] }), env, card), null)
  }
})

function encode(input, count) {
  return execFileSync('ffmpeg', ['-v', 'error', '-f', 'lavfi', '-i', input, '-frames:v', String(count), '-c:v', 'libx264',
    '-profile:v', 'baseline', '-preset', 'ultrafast', '-tune', 'zerolatency', '-g', '600', '-x264-params', 'aud=1:scenecut=0',
    '-force_key_frames', '2.15', '-f', 'h264', 'pipe:1'], { timeout: 10000, maxBuffer: 8 << 20 })
}

test('fragmented live framing, monotonic PTS, Rust target cap, post-K IDR and decoded pixel transitions', async () => {
  const pattern = testPattern({ width: 320, height: 180, refresh: 60 })
  const wire = encode(pattern, 306)
  const aud = Buffer.from([0, 0, 0, 1, 9])
  const units = []
  for (let start = 0; start < wire.length;) {
    const next = wire.indexOf(aud, start + aud.length)
    const end = next < 0 ? wire.length : next
    units.push(wire.subarray(start, end))
    start = end
  }
  assert.equal(units.length, 306)
  let now, keys = 0
  function* chunks({ fps = 60, initial = 0, duplicate = false, future = false, missingIdr = false, backlog = false } = {}) {
    for (const [index, unit] of units.slice(initial).entries()) {
      const stamp = 1000000 + Math.round((duplicate ? 0 : index) * 1e6 / fps)
      now = stamp + (future ? -10 : backlog && index > 160 ? 600000 : 2000)
      const data = missingIdr && index > 0 ? units[1] : unit
      const header = Buffer.alloc(12)
      header.writeUInt32LE(data.length)
      header.writeBigUInt64LE(BigInt(stamp), 4)
      yield header.subarray(0, 3)
      yield Buffer.concat([header.subarray(3), data.subarray(0, 5)])
      yield data.subarray(5)
    }
  }
  const run = settings => sample(chunks(settings), 120, () => ++keys, () => now)
  const result = await run({})
  assert.equal(keys, 1)
  assert.equal(result.fps, 60)
  assert.equal(result.target, 60)
  assert.equal(result.frames, 301)
  assert.equal(result.ageP95Ms, 2)
  assert.equal(result.recoveryMs, 150)
  assert.ok(result.transitions >= 9)
  await assert.rejects(run({ initial: 1 }), /not IDR/)
  await assert.rejects(run({ duplicate: true }), /PTS/)
  await assert.rejects(run({ future: true }), /PTS/)
  await assert.rejects(run({ missingIdr: true }), /late IDR/)
  await assert.rejects(run({ backlog: true }), /backlog/)
  await assert.rejects(run({ fps: 40 }), /cadence/)
  await assert.rejects(sample([Buffer.alloc(12)], 60, () => {}, () => 0), /Invalid capture length/)
  assert.throws(() => checkPixels(encode('color=red:size=320x180:rate=60', 5), 5), /Wrong synthetic/)
  assert.throws(() => checkPixels(encode(pattern, 10), 10), /Frozen/)
})
