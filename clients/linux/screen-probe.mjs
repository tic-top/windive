import { execFileSync, spawn } from 'node:child_process'
import { randomUUID } from 'node:crypto'
import { isDeepStrictEqual } from 'node:util'
import { lstatSync, realpathSync } from 'node:fs'
import { join, resolve } from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'
import { fileURLToPath } from 'node:url'
import { capturePath, pictures } from './windive.mjs'

class Unavailable extends Error {}

export function isolatedEnvironment(source) {
  const { XDG_RUNTIME_DIR, WAYLAND_DISPLAY, HYPRLAND_INSTANCE_SIGNATURE, PATH } = source
  if (!/^\/tmp\/windive-screen-[a-zA-Z0-9]{8,}$/.test(XDG_RUNTIME_DIR) || !/^wayland-\d+$/.test(WAYLAND_DISPLAY) ||
      !HYPRLAND_INSTANCE_SIGNATURE || source.WAYLAND_SOCKET !== undefined) throw new Unavailable('Need a dedicated Hyprland test runtime')
  return { XDG_RUNTIME_DIR, WAYLAND_DISPLAY, HYPRLAND_INSTANCE_SIGNATURE, PATH, HOME: XDG_RUNTIME_DIR,
    SDL_VIDEODRIVER: 'wayland', SDL_AUDIODRIVER: 'dummy', SDL_RENDER_DRIVER: 'software' }
}

export function verifyScreen(query, env, card) {
  const instances = query('instances')
  const monitors = query('monitors', 'all')
  if (instances.length !== 1 || instances[0].instance !== env.HYPRLAND_INSTANCE_SIGNATURE ||
      instances[0].wl_socket !== env.WAYLAND_DISPLAY || monitors.length !== 1) throw new Unavailable('Need one isolated output')
  const monitor = monitors[0]
  const { name, width, height, refreshRate, scale } = monitor
  if (!/^HEADLESS-\d+$/.test(name) || monitor.disabled || scale !== 1 || monitor.transform !== 0 ||
      ![width, height].every(value => Number.isInteger(value) && value >= 320 && value <= 4096 && !(value % 2)) ||
      !Number.isFinite(refreshRate) || refreshRate < 24 || refreshRate > 240) throw new Unavailable('Need one unrotated HEADLESS output at scale 1')
  const levels = query('layers')[name]?.levels
  if (!levels || ![0, 1, 2, 3].every(level => Array.isArray(levels[level]) && !levels[level].length)) throw new Unavailable('Test output has overlays')
  const clients = query('clients')
  if (!card && clients.length) throw new Unavailable('Test output is not empty')
  if (card) {
    const client = clients[0]
    if (clients.length > 1 || (client && (client.pid !== card.pid || client.title !== card.title || client.monitor !== monitor.id))) {
      throw Error('Unexpected window on test output')
    }
    if (!client?.mapped || client.hidden || !client.fullscreen || client.size[0] !== width || client.size[1] !== height) return null
  }
  return { name, width, height, refresh: Math.round(refreshRate) }
}

export function testPattern({ width, height, refresh }) {
  return `testsrc2=size=${width}x${height}:rate=${refresh},drawbox=w=iw/2:h=ih/2:c=magenta:t=fill,` +
    `drawbox=x=iw/2:w=iw/2:h=ih/2:c=cyan:t=fill,drawbox=y=ih/2:w=iw/2:h=ih/2:c=lime:t=fill:enable='lt(mod(t,1),0.5)',` +
    `drawbox=y=ih/2:w=iw/2:h=ih/2:c=blue:t=fill:enable='gte(mod(t,1),0.5)'`
}

export function checkPixels(data, frames) {
  const pixels = execFileSync('ffmpeg', ['-v', 'error', '-xerror', '-f', 'h264', '-i', 'pipe:0', '-vf', 'scale=32:18:flags=area',
    '-fps_mode', 'passthrough', '-pix_fmt', 'rgb24', '-f', 'rawvideo', 'pipe:1'], { input: data, timeout: 15000, maxBuffer: 2 << 20 })
  const stride = 32 * 18 * 3
  if (!frames || pixels.length !== frames * stride) throw Error('Decoded frame count mismatch')
  let previous, transitions = 0
  for (let offset = 0; offset < pixels.length; offset += stride) {
    const near = (column, row, rgb) => rgb.every((value, index) => Math.abs(value - pixels[offset + (row * 32 + column) * 3 + index]) < 65)
    if (!near(8, 4, [255, 0, 255]) || !near(24, 4, [0, 255, 255])) throw Error('Wrong synthetic card or orientation')
    const green = near(8, 13, [0, 255, 0])
    if (!green && !near(8, 13, [0, 0, 255])) throw Error('Unexpected synthetic color')
    if (previous !== undefined && previous !== green) ++transitions
    previous = green
  }
  if (transitions < 4) throw Error('Frozen or incomplete test pattern')
  return transitions
}

function isIdr(frame) {
  let baseline = false, parameters = false
  const start = Buffer.from([0, 0, 1])
  for (let offset = frame.indexOf(start); offset >= 0; offset = frame.indexOf(start, offset + 3)) {
    const type = frame[offset + 3] & 31
    if (type === 7) baseline = frame[offset + 4] === 66
    if (type === 8) parameters = true
    if (type === 1) return false
    if (type === 5 && baseline && parameters) return true
    if (type === 5) break
  }
  throw Error('Invalid Annex B or missing Baseline SPS/PPS')
}

export async function sample(stream, refresh, keyframe, now) {
  const frames = [], ages = []
  const target = Math.min(refresh, 60)
  let first, warm, request, recoveryMs, previous = 0, bytes = 0
  for await (const { stamp, frame } of pictures(stream)) {
    const arrived = now()
    if (!Number.isSafeInteger(stamp) || stamp <= previous || stamp > arrived) throw Error('Invalid capture PTS')
    previous = stamp
    first ??= stamp
    bytes += frame.length
    if (bytes > (32 << 20) || frames.length >= 600) throw Error('Capture budget exceeded')
    const idr = isIdr(frame)
    if (!frames.length && !idr) throw Error('First picture is not IDR')
    frames.push(frame)
    if (stamp - first < 1000000) continue
    warm ??= stamp
    ages.push((arrived - stamp) / 1000)
    const span = stamp - warm
    if (!request && span >= 1000000) {
      request = now()
      keyframe()
    }
    if (request && idr && stamp > request) recoveryMs ??= (arrived - request) / 1000
    if (span < 4000000) continue
    const fps = (ages.length - 1) * 1e6 / span
    if (fps < target * 0.8 || fps > target + 1) throw Error(`Capture cadence ${fps.toFixed(2)} fps, target ${target}`)
    if (recoveryMs == null || recoveryMs > 500) throw Error('Missing or late IDR after K')
    const transitions = checkPixels(Buffer.concat(frames), frames.length)
    ages.sort((left, right) => left - right)
    const ageP95Ms = ages[Math.ceil(ages.length * 0.95) - 1]
    if (ageP95Ms >= 500) throw Error('Capture backlog exceeds 500 ms')
    return { target, fps, frames: frames.length, transitions, recoveryMs, ageP95Ms }
  }
}

async function main() {
  if (process.argv.length !== 3 || process.argv[2] !== '--isolated-headless') throw Error('Usage: node clients/linux/screen-probe.mjs --isolated-headless')
  if (process.platform !== 'linux') throw new Unavailable('Linux only')
  const env = isolatedEnvironment(process.env)
  const runtime = env.XDG_RUNTIME_DIR
  const info = lstatSync(runtime)
  if (info.uid !== process.getuid() || (info.mode & 0o777) !== 0o700 || realpathSync(runtime) !== runtime ||
      !lstatSync(join(runtime, env.WAYLAND_DISPLAY)).isSocket()) throw new Unavailable('Expected private Wayland socket')
  const query = (...args) => JSON.parse(execFileSync('hyprctl', ['-j', ...args], { env, encoding: 'utf8', timeout: 2000 }))
  const screen = verifyScreen(query, env)
  const check = execFileSync(capturePath, ['--check', screen.name], { env, timeout: 15000, encoding: 'utf8' })
  if (!/^PASS wlr-screencopy v\d+, (vaapi|nvenc)_h264, /.test(check)) throw Error('Hardware preflight failed')
  const title = `Windive-${randomUUID()}`
  const player = spawn('ffplay', ['-v', 'error', '-nostats', '-an', '-fs', '-window_title', title, '-f', 'lavfi', testPattern(screen)],
    { env, stdio: ['ignore', 'ignore', 'inherit'], timeout: 30000, killSignal: 'SIGKILL' })
  let capture, guard, failure
  const stop = error => {
    failure ??= error
    capture?.kill('SIGKILL')
    player.kill('SIGKILL')
  }
  const interrupt = () => stop(Error('Interrupted'))
  player.on('error', stop)
  process.once('SIGINT', interrupt)
  process.once('SIGTERM', interrupt)
  const ready = () => {
    if (failure) throw failure
    if (player.exitCode !== null || player.signalCode) throw Error('Synthetic player stopped')
    const active = verifyScreen(query, env, { pid: player.pid, title })
    if (active && !isDeepStrictEqual(screen, active)) throw Error('Test output changed')
    return Boolean(active)
  }
  try {
    for (let attempt = 0; !ready(); ++attempt) {
      if (attempt >= 30) throw Error('Synthetic player not fullscreen')
      await delay(100)
    }
    await delay(250)
    if (!ready()) throw Error('Synthetic player hidden')
    capture = spawn(capturePath, ['--display', screen.name], { env, stdio: ['pipe', 'pipe', 'inherit'], timeout: 15000, killSignal: 'SIGKILL' })
    capture.on('error', stop)
    capture.stdin.on('error', stop)
    guard = setInterval(() => {
      try { if (!ready()) throw Error('Synthetic player hidden') } catch (error) { stop(error) }
    }, 500)
    const exit = new Promise(done => capture.once('close', done))
    const metrics = await sample(capture.stdout.iterator({ destroyOnReturn: false }), screen.refresh,
      () => capture.stdin.write('K'), () => Number(process.hrtime.bigint() / 1000n))
    clearInterval(guard)
    capture.stdout.resume()
    capture.stdin.end()
    const code = await exit
    if (code !== 0 || !ready()) throw Error('Capture ended unexpectedly')
    console.log(check.trim(), '\nPASS isolated capture', JSON.stringify(metrics))
  } catch (error) {
    if (capture && (failure ?? error) instanceof Unavailable) throw Error('Test session no longer isolated')
    throw failure ?? error
  } finally {
    clearInterval(guard)
    stop()
    process.off('SIGINT', interrupt)
    process.off('SIGTERM', interrupt)
  }
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main().catch(error => {
    const skipped = error instanceof Unavailable || error.code === 'ENOENT'
    console.error(skipped ? 'SKIP' : 'FAIL', error.message)
    process.exitCode = skipped ? 77 : 1
  })
}
