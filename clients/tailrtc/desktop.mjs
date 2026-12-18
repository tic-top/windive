import { execFileSync } from 'node:child_process'
import { copyFileSync, cpSync, existsSync, mkdirSync, readFileSync } from 'node:fs'
import { join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

process.chdir(fileURLToPath(new URL('../../', import.meta.url)))
const mac = process.platform === 'darwin'
const windows = process.platform === 'win32'
if (!mac && !windows && process.platform !== 'linux') throw Error('Unsupported host')
const arch = windows ? process.env.VSCMD_ARG_TGT_ARCH?.toLowerCase() : process.arch
if (windows && !['x64', 'arm64'].includes(arch)) throw Error('Build from a VS developer prompt targeting x64 or ARM64')
const output = resolve('dist/unified', mac ? 'macos-universal' : `${windows ? 'win' : 'linux'}-${arch}`)
const target = resolve('.build/tailrtc/target')
const env = { ...process.env, CARGO_TARGET_DIR: target }
delete env.CARGO_BUILD_TARGET
if (windows) env.CARGO_BUILD_TARGET = arch === 'arm64' ? 'aarch64-pc-windows-msvc' : 'x86_64-pc-windows-msvc'
const release = join(target, env.CARGO_BUILD_TARGET || '', 'release')
const run = (tool, args, environment = process.env) => execFileSync(tool, args, { env: environment, stdio: 'inherit' })
const rtc = environment => run(process.execPath, ['clients/tailrtc/build.mjs'], environment)
const licenses = directory => {
  for (const name of ['TailRemote-AGPL-3.0.txt', 'TailRemote-ThirdParty.md']) {
    copyFileSync(join(release, name), join(directory, name))
  }
}

mkdirSync(output, { recursive: true })
rtc(env)
if (mac) {
  const other = process.arch === 'arm64' ? 'x86_64-apple-darwin' : 'aarch64-apple-darwin'
  const cross = resolve('.build/tailrtc', process.arch === 'arm64' ? 'intel' : 'arm')
  rtc({ ...env, CARGO_BUILD_TARGET: other, CARGO_TARGET_DIR: cross })
  if (process.env.WINDIVE_MAC_OUTPUT || process.env.WINDIVE_MAC_IDENTITY) throw Error('Use a local development shell, not the release environment')
  run('bash', ['build.sh'])
  const app = join(output, 'Windive RTC.app')
  const plist = join(app, 'Contents/Info.plist')
  const helper = join(app, 'Contents/MacOS/windive-rtc')
  run('ditto', ['dist/OpenSkydive.app', app])
  run('plutil', ['-replace', 'CFBundleIdentifier', '-string', 'local.windive.unified', plist])
  run('plutil', ['-replace', 'CFBundleName', '-string', 'Windive RTC', plist])
  run('plutil', ['-remove', 'SUFeedURL', plist])
  run('plutil', ['-insert', 'WindiveTailRTC', '-bool', 'YES', plist])
  licenses(join(app, 'Contents/Resources'))
  run('lipo', ['-create', join(release, 'windive-rtc'), join(cross, other, 'release/windive-rtc'), '-output', helper])
  for (const architecture of ['arm64', 'x86_64']) run('lipo', [helper, '-verify_arch', architecture])
  run('codesign', ['--force', '--sign', '-', helper])
  run('codesign', ['--force', '--sign', '-', app])
  run('codesign', ['--verify', '--deep', '--strict', app])
} else {
  if (windows) {
    run('cmd.exe', ['/d', '/c', 'call', 'clients\\windows\\BuildNative.cmd', '--dev', '--desktop'], { ...process.env, Platform: arch })
    if (!existsSync(`clients/windows/obj/dev-desktop-${arch}.json`)) throw Error(`Incomplete Windows ${arch} build`)
    cpSync(`clients/windows/bin/dev-desktop-${arch}`, output, { recursive: true })
    copyFileSync(join(release, 'windive-rtc.exe'), join(output, 'windive-rtc.exe'))
    copyFileSync('clients/tailrtc/Windive-RTC.cmd', join(output, 'Windive-RTC.cmd'))
    for (const name of ['OpenSkydive.exe', 'coreclr.dll', 'SkydiveCore.dll', 'NativeVideo.exe', 'windive-rtc.exe']) {
      const file = readFileSync(join(output, name))
      const header = file.readUInt32LE(0x3c)
      if (file.readUInt32LE(header) !== 0x4550 || file.readUInt16LE(header + 4) !== (arch === 'arm64' ? 0xaa64 : 0x8664)) {
        throw Error(`${name} is not a Windows ${arch} binary`)
      }
    }
  } else {
    run('bash', ['clients/linux/build-capture.sh'])
    for (const name of ['windive-rtc', 'windive-capture']) copyFileSync(join(release, name), join(output, name))
    for (const name of ['windive.mjs', 'audio.mjs']) copyFileSync(join('clients/linux', name), join(output, name))
  }
  licenses(output)
  copyFileSync('LICENSE', join(output, 'Windive-LICENSE.txt'))
}
console.log(output)
