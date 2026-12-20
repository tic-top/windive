import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import { cpSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { basename, join } from 'node:path'
import test from 'node:test'
import { fileURLToPath } from 'node:url'

const repo = fileURLToPath(new URL('..', import.meta.url))

test('client boundaries cover new files on both platforms', context => {
  const root = mkdtempSync(join(tmpdir(), 'skydive-architecture-'))
  context.after(() => rmSync(root, { recursive: true, force: true }))
  for (const dir of ['clients', 'core/src', 'core/include']) {
    cpSync(join(repo, dir), join(root, dir), {
      recursive: true,
      filter: path => !['obj', 'bin', 'target'].includes(basename(path))
    })
  }
  const run = () => spawnSync(process.execPath, [join(repo, 'tools/architecture-check.mjs'), root], { encoding: 'utf8' })
  const clean = run()
  assert.equal(clean.status, 0, clean.stderr)
  const regressions = {
    'windows/Transport/Legacy.cs': 'using SIPSorcery.Net;',
    'macos/Transport/Legacy.swift': 'import LiveKitWebRTC',
    'macos/Transport/TailRtcPeer.swift': 'image.buffer.base64EncodedString()',
    'windows/Transport/TailRtcPeer.cs': 'reply.GetProperty("opus").GetBytesFromBase64()',
    'linux/rtc.mjs': "frame.toString('base64')",
    'tailrtc/src/peer.rs': 'BASE64_STANDARD.decode(annex_b)?',
    'windows/Session/Held.cs': 'if (AnyInputHeld()) return;',
    'macos/Session/Held.swift': 'private var physicalKeys = Set<UInt16>()',
    'windows/UI/Controls.cs': 'if (Live) _ = Apply(application.Dispatch("stop"));',
    'windows/UI/Audio.cs': 'peer?.SetMicrophoneEnabled(false);',
    'macos/UI/Preview.swift': 'capture?.updateSubmission(stopped: true, focused: false)',
    'macos/UI/Permissions.swift': 'Desktop.requestCapture()',
    'macos/UI/Login.swift': 'let login = try await ChatGPTSession.read()',
    'macos/UI/Prompt.swift': 'try controller.peer?.sendText(text)',
    'windows/Session/Window.cs': 'sealed partial class Realtime : Form {}',
    'macos/Session/Panel.swift': 'let window: NSWindow',
    'macos/Session/Events.swift': 'let type = event["type"]'
  }
  for (const [file, code] of Object.entries(regressions)) writeFileSync(join(root, 'clients', file), code)
  const broken = run()
  assert.equal(broken.status, 1)
  for (const file of Object.keys(regressions)) assert.ok(broken.stderr.includes(`${file}:1 `), broken.stderr)
})
