import assert from 'node:assert/strict'
import { mkdtempSync, readFileSync, rmSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import test from 'node:test'
import { parse, repeat } from '../tools/repeat.mjs'

test('the count and the command are separated by --', () => {
  assert.deepEqual(parse(['5', '--', 'dotnet', 'run', '--project', 'tests/NativePeer']),
    { count: 5, program: 'dotnet', args: ['run', '--project', 'tests/NativePeer'] })
  for (const args of [[], ['5'], ['5', '--'], ['0', '--', 'true'], ['x', '--', 'true'], ['5', 'true'], ['2.5', '--', 'true']]) {
    assert.throws(() => parse(args), /用法/)
  }
})

test('every run is reported and a failure keeps its output instead of stopping the series', async context => {
  const directory = mkdtempSync(join(tmpdir(), 'skydive repeat '))
  context.after(() => rmSync(directory, { recursive: true, force: true }))
  const results = [{ code: 0, seconds: 2 }, { code: 1, seconds: 9, output: Buffer.from('step "x" failed') }, { code: 0, seconds: 1 }]
  const calls = []
  const lines = []
  const failures = await repeat({ count: 3, program: 'dotnet', args: ['run'] },
    async (program, args) => { calls.push([program, ...args]); return { output: Buffer.alloc(0), ...results[calls.length - 1] } },
    line => lines.push(line), () => directory)
  assert.equal(failures, 1)
  assert.equal(calls.length, 3)
  assert.equal(lines[1], `FAIL 2/3 9.000s 退出 1，输出在 ${join(directory, 'run-2.log')}`)
  assert.equal(readFileSync(join(directory, 'run-2.log'), 'utf8'), 'step "x" failed')
  assert.equal(lines.at(-1), 'FAIL 3 次，失败 1 次，耗时最短 1.000s，中位 2.000s，最长 9.000s')
})

test('a real command runs the requested number of times', async () => {
  const lines = []
  assert.equal(await repeat({ count: 2, program: process.execPath, args: ['-e', ''] }, undefined, line => lines.push(line)), 0)
  assert.match(lines.at(-1), /^PASS 2 次，失败 0 次/)
})
