import { readFileSync, readdirSync } from 'node:fs'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'

const root = process.argv[2] ?? fileURLToPath(new URL('..', import.meta.url))
const failures = []

function source(file) {
  const text = readFileSync(join(root, file), 'utf8')
  return text.replace(/("(?:\\.|[^"\\\n])*")|\/\/[^\n]*|\/\*[\s\S]*?\*\//g,
    (token, literal) => literal ?? token.replace(/[^\n]/g, ' '))
}

function check(file, text, pattern, fix, firstLine = 1) {
  const match = pattern.exec(text)
  if (!match) return
  const line = firstLine + text.slice(0, match.index).split('\n').length - 1
  failures.push(`${file}:${line} ${match[0]} — ${fix}`)
}

function checkClient(dir) {
  for (const entry of readdirSync(join(root, dir), { withFileTypes: true })) {
    const file = `${dir}/${entry.name}`
    if (entry.isDirectory() && !['bin', 'obj', 'target'].includes(entry.name)) checkClient(file)
    if (entry.isFile() && /\.(swift|cs|cpp|rs|h)$/.test(file) && !/Probe\./.test(entry.name)) {
      check(file, source(file), /SKYDIVE_(?:CHAT_URL|MODEL|OFFER_SESSION_PATCH)\b|local_model|LocalModel|Magpie|chat\/completions/i,
        '客户端只连接 SD；将模型适配移到外部服务，用 SKYDIVE_SIGNAL 指定地址。')
    }
  }
}

for (const dir of ['core/src', 'core/include', 'Sources/OpenSkydive', 'Windows']) checkClient(dir)

const swift = 'Sources/OpenSkydive/OpenSkydiveApp.swift'
const windows = 'Windows/Realtime.cs'
const runState = source(swift).match(/^[^\n]*\bclass\s+RunState\b[\s\S]*?^}/m)
if (!runState) failures.push(`${swift}: 未找到 RunState，请更新架构检查的入口范围。`)
const rawType = /\bevent\s*\[\s*"type"\s*\]|\bmessage\s*\.\s*(?:Try)?GetProperty\s*\(\s*"type"\s*\)?/
const serverEvent = /"(?:session\.(?:created|closed|close)|computer\.(?:commands|command\.results|safety\.(?:started|finished)|inspect\.started|label\.updated)|input\.(?:accepted|text\.append)|memory\.[\w.]+|telemetry\.frame|tool\.call)"|\bcase\s+"error"/
const inbound = new RegExp(`${rawType.source}|${serverEvent.source}`)
const fix = '把 SD 消息构造和分派放到 core/src/application，原生层只执行 ApplicationCore 的效果。'
if (runState) check(swift, runState[0], inbound, fix, runState.input.slice(0, runState.index).split('\n').length)
check(windows, source(windows), inbound, fix)
for (const file of ['Sources/OpenSkydive/SkydiveRealtime.swift', 'Sources/OpenSkydive/RealtimeHistory.swift',
  'Windows/RealtimeHistory.cs', 'Windows/RealtimeInspection.cs', 'Windows/NativeCommands.cs']) {
  check(file, source(file), serverEvent, fix)
}
const inspection = 'Sources/OpenSkydive/RealtimeInspection.swift'
const receive = source(inspection).match(/^    func receive\(_ event:[\s\S]*?^    }/m)
if (receive) check(inspection, receive[0], serverEvent, fix, receive.input.slice(0, receive.index).split('\n').length)
else failures.push(`${inspection}: 未找到 receive，请更新检查帧入口范围。`)
for (const file of ['Sources/OpenSkydive/RealtimeCommands.swift', 'Sources/OpenSkydive/RealtimeEvents.swift',
  'Windows/NativeCommands.cs', windows]) {
  const text = source(file)
  const method = text.match(/^    (?:@MainActor )?(?:mutating func route|func permits|bool Permits|async Task<[^>]+> RouteDisplay)\([\s\S]*?^    }/m)
  if (!method) failures.push(`${file}: 未找到审核或多屏路由入口，请更新架构检查。`)
  else check(file, method[0], /"computer\.(?:move|click|drag|sleep|wait)"/,
    '用 CommandCore.reviewPermits 或 displayIntent，勿在审核和多屏路由中复制命令列表。', text.slice(0, method.index).split('\n').length)
}

if (failures.length) {
  console.error(failures.join('\n'))
  process.exitCode = 1
} else console.log('PASS SD-only：无内置模型路径，原生会话入口不按 SD 原始事件分支')
