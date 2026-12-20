import assert from 'node:assert/strict'
import { fork, spawn } from 'node:child_process'
import { once } from 'node:events'
import { existsSync } from 'node:fs'
import { mkdtemp, readFile, rm } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'

const windows = process.platform === 'win32'
const root = fileURLToPath(new URL('../', import.meta.url))
const replay = join(root, 'tests/replay')
const linux = process.argv[2] === '--linux-view'
const binary = linux ? process.execPath : process.argv[2] ?? join(root, windows ? 'dist/win-x64/OpenSkydive.exe' : 'dist/OpenSkydive.app/Contents/MacOS/OpenSkydive')
const flags = windows ? ['--realtime', '--pattern'] : ['--anonymous', '--realtime-probe', '--test-pattern']
const stats = process.argv[3] === '--stats'
const fixture = join(replay, 'fixtures/official-pattern-1')
const scenario = !linux && !stats && existsSync(fixture)
  ? ['--trace', fixture, '--verify-stime']
  : ['--script', join(replay, 'sd-probe-scenario.mjs')]
const output = await mkdtemp(join(tmpdir(), 'openskydive-sd-'))
const gateway = fork(join(replay, 'gateway.mjs'),
  [...scenario, '--out', output, '--port', '0', '--once', '--loopback', ...(stats ? ['--stats'] : [])], { timeout: 75000 })
const gatewayExit = once(gateway, 'exit')
let client
try {
  const [endpoint] = await Promise.race([once(gateway, 'message'), gatewayExit])
  assert.match(endpoint, /^http:\/\/127\.0\.0\.1:\d+\/realtime\/sd$/, 'local SD gateway did not start')
  const env = { ...process.env, SKYDIVE_SIGNAL: endpoint }
  delete env.SKYDIVE_TRACE
  const argumentsList = linux ? [join(root, 'clients/linux/windive.mjs'), '--signal', endpoint, '--pattern', '--prompt', 'Synthetic replay'] : flags
  client = spawn(binary, argumentsList, { env, stdio: 'inherit', timeout: 65000 })
  const [status, signal] = await once(client, 'exit')
  assert.equal(status, 0, `SD client failed: ${signal ?? status}`)
  assert.equal((await gatewayExit)[0], 0, 'SD gateway failed')

  const trace = await readFile(join(output, 'events.jsonl'), 'utf8')
  const rows = trace.trim().split('\n').map(line => JSON.parse(line))
  const events = (kind, type) => rows.filter(row => row.kind === kind && row.event?.type === type).map(row => row.event)
  const offer = rows.find(row => row.offer_session)?.offer_session
  assert.equal(offer?.computer?.platform, linux ? 'linux' : windows ? 'windows' : 'macos')
  if (linux) assert.deepEqual(offer.computer.keyboard.keys, [])
  assert.equal(offer.model, undefined)
  const session = rows.find(row => row.answer_session_id)?.answer_session_id
  assert.ok(session)
  assert.equal(events('in', 'session.created')[0]?.session.id, session)
  assert.equal(events('in', 'error').length, 0, 'SD returned an error during replay')
  assert.ok(rows.some(row => row.kind === 'frame' && row.key && row.bytes && row.ntp_source === 'stime'), 'missing timed H.264 keyframe')
  if (stats) {
    const frames = rows.filter(row => row.kind === 'frame' && row.bytes && row.ntp_source === 'stime')
    const measured = frames.filter(row => row.t >= frames[0].t + 2)
    const seconds = measured.at(-1)?.t - measured[0]?.t
    assert.ok(seconds >= 8 && measured.length > 1, 'No sustained H.264 delivery')
    console.log(JSON.stringify({ received: measured.length, seconds, receiveFps: measured.length / seconds }))
  }
  const task = events('out', 'input.text.append')[0]
  assert.ok(task?.event_id)
  assert.equal(events('in', 'input.accepted')[0]?.client_event_id, task.event_id)
  const batches = events('in', 'computer.commands')
  assert.deepEqual(batches.map(batch => batch.batch_seq), [1, 2])
  const results = events('out', 'computer.command.results').flatMap(event => event.results)
  for (const update of linux ? batches.flatMap(batch => batch.updates) : batches[0].updates) {
    const replies = results.filter(result => result.command_id === update.command_id)
    assert.equal(replies.length, 1, `expected one receipt for ${update.command_id}`)
    assert.equal(replies[0].status, linux ? 'failed' : 'succeeded')
    if (linux) assert.equal(replies[0].code, 'unsupported')
    else assert.ok(Number.isFinite(replies[0].timestamp))
  }
  console.log(linux ? 'PASS Linux host replay: session, STIME, text, read-only command rejection' :
    'PASS local SD replay: session, synthetic H.264, input acknowledgement, command receipts and second target')
} finally {
  client?.kill()
  gateway.kill()
  await gatewayExit
  await rm(output, { recursive: true, force: true })
}
