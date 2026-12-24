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

function* sources(dir) {
  for (const entry of readdirSync(join(root, dir), { withFileTypes: true })) {
    const file = `${dir}/${entry.name}`
    if (entry.isDirectory() && !['bin', 'obj', 'target'].includes(entry.name)) yield* sources(file)
    if (entry.isFile() && /\.(swift|cs|cpp|rs|h)$/.test(file)) yield file
  }
}

const rawType = /\bevent\s*\[\s*"type"\s*\]|\bmessage\s*\.\s*(?:Try)?GetProperty\s*\(\s*"type"\s*\)?/
const serverEvent = /"(?:session\.(?:created|closed|close)|computer\.(?:commands|command\.results|safety\.(?:started|finished)|inspect\.started|label\.updated)|input\.(?:accepted|text\.append)|memory\.[\w.]+|telemetry\.frame|tool\.call)"|\bcase\s+"error"/
const inbound = new RegExp(`${rawType.source}|${serverEvent.source}`)
const fix = '把 SD 消息构造和分派放到 core/src/application，原生层只执行 ApplicationCore 的效果。'
const mediaTypes = /\b(?:SkydiveRealtimePeer|SkydiveRealtimeSignal|ChatGPTSession|RealtimeScreenCapture|RealtimeInspection|NativePeer|NativePeerTransport|IRealtimePeer|TailRtcPeer|NativeVideo|NativeAudioInput|GraphicsCapture|ScreenCaptureKit|AVCaptureDevice|LiveKitWebRTC|SIPSorcery)\b/
const mediaCalls = /\b(?:peer|capture)\s*\??\.|\bapplication\s*\.\s*dispatch\b|\bDesktop\s*\.\s*(?:requestCapture|requestControl|canCapture|canControl)\b/i
const directIO = new RegExp(`${mediaTypes.source}|${mediaCalls.source}`, 'i')
const window = /\b(?:NSWindow|NSPanel|NSView|NSApp|NSApplication|SwiftUI|System\.Windows\.Forms|Form|MessageBox|Application\.Run|ComposerPanel|FloatingComposer|SetupWindow)\b/
const mac = 'clients/macos'
const win = 'clients/windows'
for (const dir of ['core/src', 'core/include', mac, win]) {
  for (const file of sources(dir)) {
    const text = source(file)
    check(file, text, /SKYDIVE_(?:CHAT_URL|MODEL|OFFER_SESSION_PATCH)\b|local_model|LocalModel|Magpie|chat\/completions/i,
      '客户端只连接 SD；将模型适配移到外部服务，用 SKYDIVE_SIGNAL 指定地址。')
    if (!file.startsWith('clients/')) continue
    check(file, text, /\b(?:LiveKitWebRTC|LKRTCPeerConnection|SIPSorcery|WINDIVE_UNIFIED|WindiveTailRTC)\b|"--tailrtc"/,
      '桌面产品只使用 windive-rtc；独立回环对端放到 tests。')
    check(file, text, /\bTopMost\s*=/,
      '应用在后台时 TopMost 常常不生效，还会抢焦点；置顶窗口继承 clients/windows/UI/TopmostForm.cs。')
    const layer = file.split('/')[2]
    if (['Session', 'UI', 'Input'].includes(layer)) {
      check(file, text, /\b(?:physicalKeys|physicalButtons|quietUntil|ResumeWhenReleased|TogglePause|AnyInputHeld)\b|"windows\.(?:pause|paused|resume)"/,
        '持键、静默和暂停由 Rust Application 控制，原生层上报按放事件并读取控制快照。')
    }
    if (layer === 'UI') check(file, text, directIO, '界面只发出会话意图，通过 SessionController 控制采集和传输。')
    if (layer === 'Session') check(file, text, window, '窗口和控件留在 UI 或 App，会话只发布状态。')
    if (['App', 'UI', 'Session'].includes(layer) && file !== `${win}/Session/WindowsLatency.cs`) {
      check(file, text, inbound, fix)
    }
  }
}
for (const file of [`${mac}/Transport/TailRtcPeer.swift`, `${win}/Transport/TailRtcPeer.cs`,
  'clients/linux/rtc.mjs', 'clients/linux/windive.mjs', 'clients/linux/audio.mjs', 'clients/tailrtc/src/ipc.rs', 'clients/tailrtc/src/peer.rs']) {
  check(file, source(file), /base64/i, 'RTC 音视频走二进制帧，不用 Base64。')
}
for (const [client, language] of [[mac, 'swift'], [win, 'cs']]) {
  for (const role of ['SessionController', 'EffectExecutor', 'CommandRunner', 'ViewState']) {
    const file = `${client}/${role === 'ViewState' ? 'UI' : 'Session'}/${role}.${language}`
    if (!new RegExp(`\\b(?:class|enum|struct|record)\\s+${role}\\b`).test(source(file))) {
      failures.push(`${file}: 请保持两端 ${role} 的命名和分层一致。`)
    }
  }
}
for (const file of [`${mac}/Transport/SkydiveRealtime.swift`, `${win}/Capture/RealtimeInspection.cs`, `${win}/Input/NativeCommands.cs`]) {
  check(file, source(file), serverEvent, fix)
}
const inspection = `${mac}/Capture/RealtimeInspection.swift`
const receive = source(inspection).match(/^    func receive\(_ event:[\s\S]*?^    }/m)
if (receive) check(inspection, receive[0], serverEvent, fix, receive.input.slice(0, receive.index).split('\n').length)
else failures.push(`${inspection}: 未找到 receive，请更新检查帧入口范围。`)
for (const file of [`${mac}/Input/RealtimeCommands.swift`, `${mac}/Input/RealtimeEvents.swift`,
  `${win}/Input/NativeCommands.cs`, `${win}/Session/CommandRunner.cs`]) {
  const text = source(file)
  const method = text.match(/^    (?:@MainActor )?(?:mutating func route|func permits|bool Permits|async Task<[^>]+> RouteDisplay)\([\s\S]*?^    }/m)
  if (!method) failures.push(`${file}: 未找到审核或多屏路由入口，请更新架构检查。`)
  else check(file, method[0], /"computer\.(?:move|click|drag|sleep|wait)"/,
    '用 CommandCore.reviewPermits 或 displayIntent，勿在审核和多屏路由中复制命令列表。', text.slice(0, method.index).split('\n').length)
}

if (failures.length) {
  console.error(failures.join('\n'))
  process.exitCode = 1
} else console.log('PASS 客户端分层、SD 事件分派、审核和多屏路由')
