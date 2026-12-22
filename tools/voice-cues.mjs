import { writeFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const rate = 48000
const noteSeconds = 0.13
const noteGap = 0.075
const peak = 0.06
const tail = 0.0012
const cues = {
  start: { seconds: 0.7, notes: [660, 880] },
  end: { seconds: 0.749, notes: [880, 660] },
}

function note(time, frequency) {
  if (time < 0 || time >= noteSeconds) return 0
  return Math.sin(Math.PI * time / noteSeconds) ** 2 * Math.sin(2 * Math.PI * frequency * time)
}

function ring(time, seconds, frequency) {
  const swell = Math.sin(Math.PI * Math.min(1, time / (2 * noteGap)) / 2) ** 2
  const fade = Math.cos(Math.PI * time / seconds / 2) ** 2
  return swell * fade * Math.sin(2 * Math.PI * frequency * time)
}

export function voiceCue(name) {
  const { seconds, notes: [first, second] } = cues[name]
  const samples = Math.round(rate * seconds)
  const file = Buffer.alloc(44 + samples * 2)
  file.write('RIFF', 0)
  file.writeUInt32LE(36 + samples * 2, 4)
  file.write('WAVEfmt ', 8)
  file.writeUInt32LE(16, 16)
  file.writeUInt16LE(1, 20)
  file.writeUInt16LE(1, 22)
  file.writeUInt32LE(rate, 24)
  file.writeUInt32LE(rate * 2, 28)
  file.writeUInt16LE(2, 32)
  file.writeUInt16LE(16, 34)
  file.write('data', 36)
  file.writeUInt32LE(samples * 2, 40)
  for (let index = 0; index < samples; index++) {
    const time = index / rate
    const level = peak * (note(time, first) + note(time - noteGap, second)) + tail * ring(time, seconds, second)
    file.writeInt16LE(Math.round(level * 32767), 44 + index * 2)
  }
  return file
}

export const voiceCueFile = name => fileURLToPath(new URL(`../Brand/voice-${name}.wav`, import.meta.url))

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  for (const name of Object.keys(cues)) writeFileSync(voiceCueFile(name), voiceCue(name))
}
