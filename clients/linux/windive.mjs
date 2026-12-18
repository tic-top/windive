import { spawn, spawnSync } from 'node:child_process'
import { randomUUID } from 'node:crypto'
import { once } from 'node:events'
import { existsSync } from 'node:fs'
import { join, resolve } from 'node:path'
import { createInterface } from 'node:readline'
import { setTimeout as delay } from 'node:timers/promises'
import { fileURLToPath } from 'node:url'
import { parseArgs } from 'node:util'
import { audioDevice, play, tone, transmitAudio } from './audio.mjs'

const adjacent = fileURLToPath(new URL('.', import.meta.url))
const directory = resolve(process.env.WINDIVE_BIN || (existsSync(join(adjacent, 'windive-rtc'))
  ? adjacent : join(adjacent, '../../.build/tailrtc/target/release')))
export const capturePath = join(directory, 'windive-capture')
const direct = import.meta.main ?? (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url))
const { values, tokens } = parseArgs({ args: direct ? process.argv.slice(2) : [], tokens: true, options: {
  list: { type: 'boolean' }, check: { type: 'string' }, display: { type: 'string' }, pattern: { type: 'boolean' },
  voice: { type: 'boolean' }, listen: { type: 'boolean' }, 'audio-backend': { type: 'string', default: 'pipewire' },
  signal: { type: 'string' }, prompt: { type: 'string' }, help: { type: 'boolean' }
} })
const playback = values.voice || values.listen

export async function* pictures(stream) {
  const header = Buffer.alloc(12)
  let target = header, filled = 0
  for await (const chunk of stream) {
    let offset = 0
    while (offset < chunk.length) {
      const copied = chunk.copy(target, filled, offset)
      offset += copied
      filled += copied
      if (filled < target.length) continue
      filled = 0
      if (target === header) {
        const length = header.readUInt32LE(0)
        if (!length || length > 8 * 1024 * 1024) throw Error('Invalid capture length')
        target = Buffer.allocUnsafe(length)
      } else {
        yield { stamp: Number(header.readBigUInt64LE(4)), frame: target }
        target = header
      }
    }
  }
  throw Error('Selected display capture ended')
}

const nowUs = () => Number(process.hrtime.bigint() / 1000n)

async function* pattern(signal) {
  const frame = Buffer.from('AAAAAWdCwAraewEQAAADABAAAAeA8SJqAAAAAWjOD8gAAAFliIQ6EYoAAjFxwABDyjgACAXg', 'base64')
  while (!signal.aborted) {
    yield { stamp: nowUs(), frame }
    await delay(50, undefined, { signal })
  }
}

function configuration() {
  if (!values.signal || (!values.voice && !values.prompt?.trim()) || Boolean(values.display) === Boolean(values.pattern)) {
    throw Error('Specify --signal URL, --prompt TEXT or --voice, and exactly one of --display ID or --pattern')
  }
  if (values.voice && values.listen) throw Error('--voice already includes playback')
  if (!['pipewire', 'alsa'].includes(values['audio-backend'])) throw Error('Specify --audio-backend pipewire or alsa')
  if (Buffer.byteLength(values.prompt ?? '') > 8192) throw Error('Prompt exceeds 8192 bytes')
  const endpoint = new URL(values.signal)
  const local = ['127.0.0.1', 'localhost', '[::1]'].includes(endpoint.hostname)
  if (endpoint.username || endpoint.password || endpoint.hash || endpoint.search ||
      !(endpoint.protocol === 'https:' || (local && endpoint.protocol === 'http:'))) {
    throw Error('Use a credential-free HTTPS gateway or a loopback HTTP gateway')
  }
  if (!local && values.pattern) throw Error('Synthetic replay requires a local gateway')
  if (values.display && process.platform !== 'linux') throw Error('Native capture requires Linux')
  return { endpoint, local }
}

async function run() {
  const { endpoint, local } = configuration()
  const options = ['--linux-view']
  if (!local) options.push('--bind', 'auto')
  if (values.voice) options.push('--duplex')
  if (playback) options.push('--pcm-output')
  const rtc = spawn(join(directory, 'windive-rtc'), options, {
    stdio: ['pipe', 'pipe', 'inherit'], env: {}, detached: process.platform !== 'win32'
  })
  const lifetime = new AbortController()
  const { signal } = lifetime
  let capture, microphone, speaker, started = false, finished = false, played = false
  const fail = error => lifetime.abort(error)
  const interrupted = Error('Stopped')
  const stop = () => fail(interrupted)
  const watch = child => {
    child.on('error', fail)
    child.stdin?.on('error', fail)
    child.stdout?.on('error', fail)
    child.once('exit', () => { if (!finished) fail(Error('Media process ended')) })
  }
  watch(rtc)
  const handshake = setTimeout(() => fail(Error('No verified session within 60 seconds')), 60000)
  const send = async message => {
    if (!rtc.stdin.write(`${JSON.stringify(message)}\n`)) await once(rtc.stdin, 'drain', { signal })
  }
  const command = request => ({ type: 'outbound', id: randomUUID(), request: { version: 1, ...request } })
  const outbound = request => send(command(request))
  async function stream() {
    const origin = nowUs()
    const ntp = (Date.now() + 2208988800000) * 1000
    if (!values.pattern) {
      capture = spawn(capturePath, ['--display', values.display], { stdio: ['pipe', 'pipe', 'inherit'] })
      watch(capture)
    }
    let last = 0
    for await (const { stamp, frame } of capture ? pictures(capture.stdout) : pattern(signal)) {
      if (signal.aborted) return
      const submittedUs = nowUs() - origin
      if (!Number.isSafeInteger(stamp) || stamp < origin || stamp - origin > submittedUs) throw Error('Invalid capture clock')
      if (stamp <= last) continue
      const displayUs = stamp - origin
      await send({ type: 'captured', annexB: frame.toString('base64'), captureNtpUs: ntp + displayUs, submittedUs, displayUs })
      if (!last && !signal.aborted) {
        if (values.voice) {
          if (!values.pattern) {
            microphone = audioDevice(values['audio-backend'], true)
            watch(microphone)
            console.error('Microphone on. Ctrl+C stops sharing.')
          }
          transmitAudio(values.pattern ? tone(signal) : microphone.stdout, send, signal).catch(fail)
        }
        if (values.prompt?.trim()) await outbound({ op: 'text', text: values.prompt })
      }
      last = stamp
    }
  }
  process.once('SIGINT', stop)
  process.once('SIGTERM', stop)
  try {
    const events = createInterface({ input: rtc.stdout, signal })
    for await (const line of events) {
      const event = JSON.parse(line)
      if (event.type === 'offer') {
        const reply = await fetch(endpoint, { method: 'POST', headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify(event.request), redirect: 'error', credentials: 'omit',
          signal: AbortSignal.any([signal, AbortSignal.timeout(25000)]) })
        if (!reply.ok) throw Error(`Signaling HTTP ${reply.status}`)
        const answer = await reply.json()
        if (answer.transport?.type !== 'webrtc' || !answer.transport.sdp || !answer.session?.id) throw Error('Invalid answer')
        await send({ type: 'answer', sdp: answer.transport.sdp, sessionId: answer.session.id })
      } else if (event.type === 'playback' && started && playback) {
        if (!values.pattern && !speaker) {
          speaker = audioDevice(values['audio-backend'], false)
          watch(speaker)
        }
        if (play(event.samples, speaker?.stdin) && values.pattern && !played) {
          played = true
          console.error('Received non-silent synthetic playback')
        }
      } else if (event.type === 'keyframe') {
        capture?.stdin.write('K')
      } else if (event.type === 'data') {
        const { connection, effects, info, safetyFailure } = event.state
        if (safetyFailure || effects.includes('failure')) throw Error('Session stopped by service')
        if (connection === 'closing') { finished = true; break }
        if (!started && effects.includes('ready')) {
          clearTimeout(handshake)
          started = true
          console.error('Session verified. View only. Ctrl+C stops sharing.')
          stream().catch(fail)
        }
        if (effects.includes('label')) console.log(JSON.stringify(info.label))
        if (effects.includes('receipt')) console.error('Prompt accepted')
        if (effects.includes('commands')) {
          for (const update of JSON.parse(event.text).updates) {
            if (update.op === 'ready') await outbound({ op: 'result', id: update.command_id,
              status: 'failed', code: 'unsupported', heldModifiers: [] })
          }
        }
      }
    }
    if (!finished && signal.reason !== interrupted) throw signal.reason ?? Error('RTC ended before session.closed')
  } catch (error) {
    if (signal.reason !== interrupted) throw error
  } finally {
    clearTimeout(handshake)
    process.off('SIGINT', stop)
    process.off('SIGTERM', stop)
    lifetime.abort()
    for (const child of [microphone, speaker, capture, rtc]) {
      if (!child?.pid || child.exitCode !== null || child.signalCode !== null) continue
      if (child === microphone || child === speaker) child.kill()
      else if (child === rtc && started && !finished) child.stdin.end(`${JSON.stringify(command({ op: 'closeMessage' }))}\n`)
      else child.stdin.end()
      setTimeout(() => child.kill('SIGKILL'), 1000).unref()
    }
  }
}

if (direct) try {
  if (values.help) console.log('node clients/linux/windive.mjs --list | --check ID | --signal URL (--prompt TEXT [--listen] | --voice [--prompt TEXT]) (--display ID | --pattern) [--audio-backend pipewire|alsa]')
  else if (values.check !== undefined) {
    if (!values.check || tokens.length !== 1) throw Error('Use --check ID alone, without session options')
    if (process.platform !== 'linux') throw Error('Hardware check requires Linux')
    const result = spawnSync(capturePath, ['--check', values.check], { stdio: 'inherit', timeout: 15000 })
    if (result.error) throw result.error
    process.exitCode = result.status ?? 1
  } else if (values.list) process.exitCode = spawnSync(capturePath, ['--list'], { stdio: 'inherit' }).status ?? 1
  else await run()
} catch (error) {
  console.error(error.message)
  process.exitCode = 1
}
