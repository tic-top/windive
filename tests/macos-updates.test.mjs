import assert from 'node:assert/strict'
import { execFileSync, spawnSync } from 'node:child_process'
import { createHash, verify as verifySignature } from 'node:crypto'
import { appendFileSync, copyFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, symlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import test from 'node:test'
import { fileURLToPath } from 'node:url'

const root = fileURLToPath(new URL('..', import.meta.url))
const app = join(root, 'dist/OpenSkydive.app')
const sparkle = join(root, '.build/artifacts/sparkle/Sparkle/bin')
const pack = join(root, 'tools/pack-macos-updates.sh')

test('initialization leaves a partial signing directory untouched', context => {
  const keys = mkdtempSync(join(tmpdir(), 'windive-keys-'))
  context.after(() => rmSync(keys, { recursive: true, force: true }))
  writeFileSync(join(keys, 'windows.key'), 'existing')
  const result = spawnSync(process.execPath, [join(root, 'tools/init-update-keys.mjs')], {
    env: { ...process.env, WINDIVE_KEYS_DIR: keys }, encoding: 'utf8'
  })
  assert.notEqual(result.status, 0)
  assert.match(result.stderr, /Signing directory is not empty/)
  assert.deepEqual(readdirSync(keys), ['windows.key'])
  assert.equal(readFileSync(join(keys, 'windows.key'), 'utf8'), 'existing')
})

test('macOS bundle checks signed Windive feeds and verifies the archive before extraction', { skip: process.platform !== 'darwin' }, () => {
  const plist = JSON.parse(execFileSync('plutil', ['-convert', 'json', '-o', '-', join(app, 'Contents/Info.plist')]))
  assert.equal(plist.SUFeedURL, 'https://github.com/tic-top/windive/releases/latest/download/appcast.xml')
  assert.equal(plist.SUPublicEDKey, readFileSync(join(root, 'updates/macos-public.txt'), 'utf8').trim())
  for (const key of ['SURequireSignedFeed', 'SURequireFeedBundleIdentifier', 'SUVerifyUpdateBeforeExtraction',
    'SUEnableAutomaticChecks', 'SUAutomaticallyUpdate']) assert.equal(plist[key], true, key)
  for (const key of ['SUAllowsKeyRotationBeforeExtraction', 'SUAllowsPackageUpdates']) assert.equal(plist[key], false, key)
  execFileSync('codesign', ['--verify', '--deep', '--strict', app])
  const entitlements = execFileSync('codesign', ['-d', '--entitlements', '-', '--xml', app])
  const rights = JSON.parse(execFileSync('plutil', ['-convert', 'json', '-o', '-', '-'], { input: entitlements }))
  assert.equal(rights['com.apple.security.device.audio-input'], true)
  for (const executable of ['MacOS/OpenSkydive', 'Helpers/CaptureBackdrop.app/Contents/MacOS/CaptureBackdrop']) {
    const loads = execFileSync('otool', ['-arch', 'all', '-l', join(app, 'Contents', executable)], { encoding: 'utf8' })
    for (const match of loads.matchAll(/cmd LC_RPATH\s+cmdsize \d+\s+path (.*?) \(offset/g)) {
      assert.ok(['/usr/lib/swift', '@executable_path/../Frameworks'].includes(match[1]), match[1])
    }
  }
})

test('Sparkle signs a synthetic macOS release and rejects tampered XML and ZIP files', { skip: process.platform !== 'darwin' }, context => {
  const work = mkdtempSync(join(tmpdir(), 'windive-update-'))
  context.after(() => rmSync(work, { recursive: true, force: true }))
  const keys = join(work, 'keys')
  const env = { ...process.env, WINDIVE_KEYS_DIR: keys, FIXTURE_APP: app }
  delete env.WINDIVE_MAC_IDENTITY
  delete env.WINDIVE_NOTARY_PROFILE
  execFileSync(process.execPath, [join(root, 'tools/init-update-keys.mjs')], { env })
  mkdirSync(join(work, 'tools'))
  copyFileSync(pack, join(work, 'tools/pack-macos-updates.sh'))
  copyFileSync(join(root, 'tools/package-macos.sh'), join(work, 'tools/package-macos.sh'))
  symlinkSync(join(root, '.build'), join(work, '.build'))
  writeFileSync(join(work, 'build.sh'), `#!/bin/bash
set -eu
app="$WINDIVE_MAC_OUTPUT/OpenSkydive.app"
ditto "$FIXTURE_APP" "$app"
plist="$app/Contents/Info.plist"
plutil -replace SUPublicEDKey -string "$(cat "$WINDIVE_KEYS_DIR/macos-public.txt")" "$plist"
plutil -replace CFBundleVersion -string "$WINDIVE_BUILD" "$plist"
plutil -replace CFBundleShortVersionString -string "$WINDIVE_VERSION" "$plist"
codesign --force --sign - "$app"
`, { mode: 0o700 })
  const output = join(work, 'test output')
  execFileSync('bash', ['tools/pack-macos-updates.sh', '0.0.1', '1234', output], { env, cwd: work })
  const feed = join(output, 'appcast.xml')
  const archive = join(output, 'Windive-macos-universal.zip')
  const xml = readFileSync(feed, 'utf8')
  assert.match(xml, /<sparkle:bundleIdentifier>local\.openskydive\.desktop<\/sparkle:bundleIdentifier>/)
  assert.match(xml, /<sparkle:version>1234<\/sparkle:version>/)
  assert.ok(xml.includes('https://github.com/tic-top/windive/releases/download/v0.0.1/Windive-macos-universal.zip'))
  const signature = xml.match(/sparkle:edSignature="([^"]+)"/)[1]
  const verify = (...args) => spawnSync(join(sparkle, 'sign_update'), ['--ed-key-file', join(keys, 'macos.key'), '--verify', ...args]).status
  assert.equal(verify(feed), 0)
  assert.equal(verify(archive, signature), 0)
  const prepare = join(work, 'tools/prepare-updates.mjs')
  copyFileSync(join(root, 'tools/prepare-updates.mjs'), prepare)
  symlinkSync(keys, join(work, 'updates'))
  const windows = join(work, 'windows')
  const assets = join(work, 'assets')
  mkdirSync(windows)
  const packageName = 'Windive-0.0.1-full.nupkg'
  const payload = Buffer.from('synthetic package')
  writeFileSync(join(windows, packageName), payload)
  writeFileSync(join(windows, 'Windive-win-Setup.exe'), 'synthetic installer')
  const asset = { PackageId: 'Windive', Type: 'Full', Version: '0.0.1', FileName: packageName,
    SHA1: createHash('sha1').update(payload).digest('hex').toUpperCase(),
    SHA256: createHash('sha256').update(payload).digest('hex').toUpperCase(), Size: payload.length }
  const index = join(windows, 'releases.win.json')
  const serialize = () => writeFileSync(index, JSON.stringify({ Assets: [asset] }) + '\r\n')
  const assemble = () => spawnSync(process.execPath, [prepare, '0.0.1', output, windows, assets], { env, encoding: 'utf8' })
  serialize()
  const result = assemble()
  assert.equal(result.status, 0, result.stderr)
  assert.equal(readdirSync(assets).length, 8)
  const windowsSignature = Buffer.from(readFileSync(join(assets, 'releases.win.json.sig'), 'utf8'), 'base64')
  assert.ok(verifySignature('sha256', readFileSync(index), readFileSync(join(keys, 'windows-public.pem')), windowsSignature))
  assert.notEqual(assemble().status, 0)
  rmSync(assets, { recursive: true })
  const diskImage = 'Windive-macos-universal.dmg'
  const imageBytes = Buffer.from('synthetic disk image')
  writeFileSync(join(output, diskImage), imageBytes)
  const withImage = assemble()
  assert.equal(withImage.status, 0, withImage.stderr)
  assert.equal(readdirSync(assets).length, 10)
  assert.deepEqual(readFileSync(join(assets, diskImage)), imageBytes)
  assert.equal(readFileSync(join(assets, `${diskImage}.sha256`), 'utf8'),
    `${createHash('sha256').update(imageBytes).digest('hex')}  ${diskImage}\n`)
  rmSync(assets, { recursive: true })
  asset.Version = '0.0.2'
  serialize()
  assert.match(assemble().stderr, /Invalid Velopack/)
  asset.Version = '0.0.1'
  serialize()
  appendFileSync(join(windows, packageName), 'changed')
  assert.match(assemble().stderr, /Invalid Velopack/)
  assert.equal(existsSync(assets), false)
  appendFileSync(archive, 'changed')
  assert.match(assemble().stderr, /Invalid Sparkle/)
  writeFileSync(feed, xml.replace('1234', '5678'))
  assert.notEqual(verify(archive, signature), 0)
  assert.notEqual(verify(feed), 0)
})
