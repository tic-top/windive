import assert from 'node:assert/strict'
import childProcess from 'node:child_process'
import { EventEmitter } from 'node:events'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { syncBuiltinESMExports } from 'node:module'
import { tmpdir } from 'node:os'
import { dirname, join } from 'node:path'
import test from 'node:test'

test('Windows development builds reuse only successful, intact outputs', async context => {
  const root = mkdtempSync(join(tmpdir(), 'skydive build '))
  const project = readFileSync(new URL('../clients/windows/OpenSkydive.csproj', import.meta.url), 'utf8')
  const original = process.cwd()
  const argv = process.argv
  const external = process.env.WINDIVE_RTC_EXTERNAL_BUILD
  delete process.env.WINDIVE_RTC_EXTERNAL_BUILD
  context.after(() => {
    process.chdir(original)
    process.argv = argv
    if (external === undefined) delete process.env.WINDIVE_RTC_EXTERNAL_BUILD
    else process.env.WINDIVE_RTC_EXTERNAL_BUILD = external
    context.mock.restoreAll()
    syncBuiltinESMExports()
    rmSync(root, { recursive: true, force: true })
  })
  const cwd = join(root, 'clients/windows')
  mkdirSync(cwd, { recursive: true })
  process.chdir(cwd)
  const write = (path, text = '') => {
    mkdirSync(dirname(path), { recursive: true })
    writeFileSync(path, text)
  }
  const shared = ['../../Brand/SkydiveAppIcon.ico', '../../updates/windows-public.pem', '../../LICENSE', '../../NOTICE',
    '../../Brand/voice-start.wav', '../../Brand/voice-end.wav', '../../core/tests/fixtures/controls/composer.json']
  for (const path of shared) assert.ok(project.includes(path), path)
  for (const file of [...shared, 'third_party/tailremote/LICENSE', '../../core/Cargo.toml', '../../core/Cargo.lock', '../../core/build.rs',
    '../../core/src/lib.rs', '../../core/include/SkydiveCore.h',
    'BuildNative.cmd', 'BuildDev.mjs', 'UI/App.cs',
    'BuildRtc.cmd', 'BuildTarget.cmd', '../tailrtc/src/peer.rs', '../tailrtc/Cargo.toml', '../tailrtc/Cargo.lock',
    '../tailrtc/build.rs', '../tailrtc/build.mjs', '../tailrtc/packetizer.c',
    'Capture/GpuVideo.cpp', 'Probes/GpuProbe.cpp', 'Gpu.mak']) write(file)
  write('OpenSkydive.csproj', project)

  let calls = []
  let fail = false
  context.mock.method(childProcess, 'spawn', (command, args) => {
    const child = new EventEmitter()
    if (command === 'dotnet') {
      calls.push(args.includes('--no-restore') ? 'publish' : 'restore+publish')
      write('obj/project.assets.json')
      const out = args[args.indexOf('-o') + 1]
      for (const name of ['OpenSkydive.exe', 'OpenSkydive.dll', 'dependency.dll']) write(join(out, name))
    } else {
      assert.equal(command, 'cmd.exe')
      assert.equal(args[2], 'call')
      calls.push(args[3] === '.\\BuildCore.cmd' ? 'core' : args[3] === '.\\BuildRtc.cmd' ? 'rtc' : args[4])
      assert.equal(args.at(-1), '--dev')
      if (args[3] === '.\\BuildCore.cmd') write(join(args.at(-2), 'SkydiveCore.dll'))
      if (args[3] === '.\\BuildRtc.cmd') write(join(args.at(-2), 'windive-rtc.exe'))
      if (args[4] === 'NativeVideo') {
        write(join(args.at(-2), 'NativeVideo.exe'))
      }
    }
    queueMicrotask(() => child.emit('exit', fail ? 1 : 0))
    return child
  })
  syncBuiltinESMExports()
  let iteration = 0
  const build = async (desktop = true, runtime = 'win-x64') => {
    process.argv = [process.execPath, 'BuildDev.mjs', 'publish', '-r', runtime, `-p:DesktopApp=${desktop}`]
    calls = []
    await import(`../clients/windows/BuildDev.mjs?test=${++iteration}`)
    return calls
  }
  const full = ['core', 'VideoObjects', 'restore+publish', 'rtc', 'NativeVideo']
  assert.deepEqual(await build(), full)
  assert.deepEqual(await build(), [])
  assert.deepEqual(await build(true, 'win-arm64'), full)
  assert.deepEqual(await build(true, 'win-arm64'), [])
  write('../tailrtc/src/peer.rs', 'new protocol')
  assert.deepEqual(await build(), ['rtc'])
  assert.deepEqual(await build(true, 'win-arm64'), ['rtc'])
  process.env.WINDIVE_RTC_EXTERNAL_BUILD = '1'
  write('../tailrtc/src/peer.rs', 'another protocol')
  assert.deepEqual(await build(), [])
  assert.deepEqual(await build(true, 'win-arm64'), [])
  delete process.env.WINDIVE_RTC_EXTERNAL_BUILD
  assert.deepEqual(await build(), ['rtc'])
  assert.deepEqual(await build(true, 'win-arm64'), ['rtc'])
  rmSync('bin/dev-desktop-arm64/NativeVideo.exe')
  assert.deepEqual(await build(), [])
  assert.deepEqual(await build(true, 'win-arm64'), ['core', 'VideoObjects', 'publish', 'rtc', 'NativeVideo'])
  await assert.rejects(build(true, 'win-x86'), /Expected win-x64 or win-arm64/)
  for (const path of [...shared, 'third_party/tailremote/LICENSE']) {
    write(path, 'updated')
    assert.deepEqual(await build(), ['publish'], path)
  }
  write('UI/App.cs', 'changed')
  assert.deepEqual(await build(), ['publish'])
  write('UI/New.cs')
  assert.deepEqual(await build(), ['publish'])
  rmSync('UI/New.cs')
  assert.deepEqual(await build(), ['publish'])
  write('OpenSkydive.csproj', 'new dependency')
  assert.deepEqual(await build(), ['restore+publish'])
  write('obj/project.assets.json', 'other runtime')
  assert.deepEqual(await build(), ['restore+publish'])
  for (const path of ['../../core/src/lib.rs', '../../core/include/SkydiveCore.h', 'Probes/GpuProbe.cpp', 'Gpu.mak']) {
    write(path, 'changed')
    assert.deepEqual(await build(), path.startsWith('../../core')
      ? ['core', 'VideoObjects', 'rtc', 'NativeVideo'] : ['core', 'VideoObjects', 'NativeVideo'])
  }
  assert.deepEqual(await build(false), full)
  assert.deepEqual(await build(), [])
  rmSync('bin/dev-desktop-x64/dependency.dll')
  assert.ok((await build()).includes('publish'))
  write('UI/App.cs', 'bad edit')
  fail = true
  await assert.rejects(build(), /exited with 1/)
  assert.equal(existsSync('obj/dev-desktop-x64.json'), false)
  assert.equal(existsSync('obj/dev-desktop-arm64.json'), true)
  fail = false
  assert.deepEqual(await build(), full)
})
