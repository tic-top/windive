import { spawn } from 'node:child_process'
import { mkdtempSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const usage = '用法 node tools/repeat.mjs <次数> -- <命令> [参数...]'

export function parse(args) {
  const separator = args.indexOf('--')
  const count = Number(args[0])
  if (separator !== 1 || !Number.isInteger(count) || count < 1 || args.length < 3) throw Error(usage)
  return { count, program: args[2], args: args.slice(3) }
}

function once(program, args) {
  const start = performance.now()
  return new Promise(accept => {
    const child = spawn(program, args, { stdio: ['ignore', 'pipe', 'pipe'] })
    const output = []
    child.stdout.on('data', chunk => output.push(chunk))
    child.stderr.on('data', chunk => output.push(chunk))
    child.on('error', error => accept({ code: error.code, output: Buffer.from(error.message), seconds: (performance.now() - start) / 1000 }))
    child.on('close', (code, signal) =>
      accept({ code: signal ?? code, output: Buffer.concat(output), seconds: (performance.now() - start) / 1000 }))
  })
}

export async function repeat({ count, program, args }, run = once, log = console.log, directory = () => mkdtempSync(join(tmpdir(), 'skydive-repeat-'))) {
  const runs = []
  let logs
  for (let index = 1; index <= count; index++) {
    const result = await run(program, args)
    runs.push(result)
    let note = ''
    if (result.code !== 0) {
      logs ??= directory()
      const file = join(logs, `run-${index}.log`)
      writeFileSync(file, result.output)
      note = `，输出在 ${file}`
    }
    log(`${result.code === 0 ? 'PASS' : 'FAIL'} ${index}/${count} ${result.seconds.toFixed(3)}s${result.code === 0 ? '' : ` 退出 ${result.code}`}${note}`)
  }
  const seconds = runs.map(result => result.seconds).sort((a, b) => a - b)
  const failures = runs.filter(result => result.code !== 0).length
  const median = seconds[Math.floor((seconds.length - 1) / 2)]
  log(`${failures ? 'FAIL' : 'PASS'} ${count} 次，失败 ${failures} 次，耗时最短 ${seconds[0].toFixed(3)}s，中位 ${median.toFixed(3)}s，最长 ${seconds.at(-1).toFixed(3)}s`)
  return failures
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  try {
    process.exitCode = await repeat(parse(process.argv.slice(2))) ? 1 : 0
  } catch (error) {
    console.error(error.message)
    process.exitCode = 2
  }
}
