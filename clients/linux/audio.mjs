import { spawn, spawnSync } from 'node:child_process'
import { endianness } from 'node:os'
import { setTimeout as delay } from 'node:timers/promises'

const frameSamples = 960
const frameBytes = frameSamples * 4

export function audioDevice(backend, record) {
  const stdio = record ? ['ignore', 'pipe', 'inherit'] : ['pipe', 'ignore', 'inherit']
  if (backend === 'alsa') {
    return spawn(record ? 'arecord' : 'aplay', ['-q', '-t', 'raw', '-f', 'S16_LE', '-c', '2', '-r', '48000',
      '--period-time=20000', '--buffer-time=80000'], { stdio })
  }
  if (endianness() !== 'LE') throw Error('Use --audio-backend alsa on big-endian hosts')
  const help = spawnSync('pw-cat', ['--help'], { encoding: 'utf8', timeout: 2000 })
  if (help.status !== 0) throw Error('Install pw-cat or use --audio-backend alsa')
  const raw = `${help.stdout}${help.stderr}`.includes('--raw') ? ['--raw'] : []
  return spawn('pw-cat', [record ? '--record' : '--playback', ...raw, '--rate=48000', '--channels=2',
    '--format=s16', '--latency=20ms', '-'], { stdio })
}

export async function* tone(signal) {
  const samples = Buffer.alloc(frameBytes)
  for (let index = 0; index < frameSamples; index++) {
    const value = Math.round(4000 * Math.sin(index * 2 * Math.PI * 500 / 48000))
    samples.writeInt16LE(value, index * 4)
    samples.writeInt16LE(value, index * 4 + 2)
  }
  while (!signal.aborted) {
    yield samples
    await delay(20, undefined, { signal })
  }
}

export async function transmitAudio(stream, send, signal) {
  let frame = Buffer.allocUnsafe(frameBytes)
  let filled = 0, timestamp = 0
  for await (const chunk of stream) {
    let offset = 0
    while (offset < chunk.length) {
      if (signal.aborted) return
      const copied = chunk.copy(frame, filled, offset)
      filled += copied
      offset += copied
      if (filled !== frame.length) continue
      await send({ type: 'pcm', samples: frame, timestamp })
      frame = Buffer.allocUnsafe(frameBytes)
      timestamp = (timestamp + frameSamples) >>> 0
      filled = 0
    }
  }
  if (!signal.aborted) throw Error('Microphone stream ended')
}

export function play(pcm, sink) {
  if (!Buffer.isBuffer(pcm) || !pcm.length || pcm.length % 4 || pcm.length > 5760 * 4) throw Error('Invalid stereo PCM output')
  if (!sink) return pcm.some(byte => byte !== 0)
  if (sink.writableLength < 6 * frameBytes) sink.write(pcm)
}
