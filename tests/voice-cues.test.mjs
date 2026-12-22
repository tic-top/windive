import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { test } from 'node:test'
import { voiceCue, voiceCueFile } from '../tools/voice-cues.mjs'

const transcript = JSON.parse(readFileSync(new URL('../core/tests/fixtures/application/voice-cues.json', import.meta.url)))
const { microphoneDelay } = transcript.map(step => step.expect.voiceCue).find(cue => cue?.sound === 'start')

for (const [name, seconds] of [['start', 0.7], ['end', 0.749]]) {
  test(`the ${name} cue is the script's output, ${seconds} s long and near silent once the microphone opens`, () => {
    const file = readFileSync(voiceCueFile(name))
    assert.deepEqual(file, voiceCue(name))
    const samples = Array.from({ length: (file.length - 44) / 2 }, (_, index) => file.readInt16LE(44 + index * 2))
    const loudest = part => Math.max(...part.map(Math.abs)) / 32768
    assert.equal(samples.length, Math.round(seconds * 48000))
    assert.ok(loudest(samples) <= 0.1)
    assert.ok(loudest(samples.slice(Math.floor(microphoneDelay * 48000))) <= 0.0012)
    assert.ok(Math.abs(samples[0]) <= 1 && Math.abs(samples.at(-1)) <= 1)
  })
}
