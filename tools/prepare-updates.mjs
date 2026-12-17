import { execFileSync } from 'node:child_process'
import { createHash, createPublicKey, sign, verify } from 'node:crypto'
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, renameSync, rmSync, writeFileSync } from 'node:fs'
import { homedir } from 'node:os'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'

const root = fileURLToPath(new URL('..', import.meta.url))
const keys = process.env.WINDIVE_KEYS_DIR || join(homedir(), '.config/windive/signing')
const [version, mac, windows, output] = process.argv.slice(2)
if (process.argv.length !== 6 || !/^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/.test(version) || existsSync(output)) {
  throw new Error('Usage: node tools/prepare-updates.mjs <x.y.z> <mac-assets> <windows-assets> <new-directory>')
}

const archive = 'Windive-macos-universal.zip'
const diskImage = 'Windive-macos-universal.dmg'
const installer = 'Windive-win-Setup.exe'
const packageName = `Windive-${version}-full.nupkg`
const index = 'releases.win.json'
const digest = bytes => createHash('sha256').update(bytes).digest('hex')

function verifyMac(directory) {
  const feed = join(directory, 'appcast.xml')
  execFileSync(join(root, '.build/artifacts/sparkle/Sparkle/bin/sign_update'),
    ['--ed-key-file', join(keys, 'macos.key'), '--verify', feed])
  const xpath = expression => execFileSync('/usr/bin/xmllint', ['--nonet', '--xpath', expression, feed], { encoding: 'utf8' }).trim()
  const item = '/rss/channel/item'
  const data = readFileSync(join(directory, archive))
  const publicKey = createPublicKey({ format: 'jwk', key: {
    kty: 'OKP', crv: 'Ed25519', x: Buffer.from(readFileSync(join(root, 'updates/macos-public.txt'), 'utf8'), 'base64').toString('base64url')
  } })
  const signature = xpath(`string(${item}/enclosure/@*[local-name()="edSignature"])`)
  if (xpath(`count(${item})`) !== '1' || xpath(`count(${item}/enclosure)`) !== '1' ||
      xpath(`string(${item}/*[local-name()="shortVersionString"])`) !== version ||
      xpath(`string(${item}/enclosure/@url)`) !== `https://github.com/tic-top/windive/releases/download/v${version}/${archive}` ||
      xpath(`string(${item}/enclosure/@length)`) !== String(data.length) ||
      !verify(null, data, publicKey, Buffer.from(signature, 'base64'))) throw new Error('Invalid Sparkle version, URL or archive signature')
  writeFileSync(join(directory, `${archive}.sha256`), `${digest(data)}  ${archive}\n`)
}

function signWindows(directory) {
  const bytes = readFileSync(join(directory, index))
  const { Assets: assets } = JSON.parse(bytes.toString('utf8'))
  const packageBytes = readFileSync(join(directory, packageName))
  const setup = readFileSync(join(directory, installer))
  if (!Array.isArray(assets) || assets.length !== 1 || assets[0].Type !== 'Full' || assets[0].PackageId !== 'Windive' ||
      assets[0].Version !== version || assets[0].FileName !== packageName || assets[0].Size !== packageBytes.length ||
      packageBytes.length === 0 || assets[0].SHA256.toLowerCase() !== digest(packageBytes) || !setup.length) {
    throw new Error('Invalid Velopack installer, version or package digest')
  }
  const signature = sign('sha256', bytes, readFileSync(join(keys, 'windows.key')))
  if (!verify('sha256', bytes, readFileSync(join(root, 'updates/windows-public.pem')), signature)) {
    throw new Error('Signing key does not match the embedded Windows key')
  }
  writeFileSync(join(directory, `${index}.sig`), signature.toString('base64') + '\n')
  writeFileSync(join(directory, `${installer}.sha256`), `${digest(setup)}  ${installer}\n`)
}

mkdirSync(dirname(output), { recursive: true })
const work = mkdtempSync(join(dirname(output), '.windive-'))
try {
  for (const name of [archive, 'appcast.xml']) copyFileSync(join(mac, name), join(work, name))
  for (const name of [installer, index, packageName]) copyFileSync(join(windows, name), join(work, name))
  verifyMac(work)
  if (existsSync(join(mac, diskImage))) {
    copyFileSync(join(mac, diskImage), join(work, diskImage))
    writeFileSync(join(work, `${diskImage}.sha256`), `${digest(readFileSync(join(work, diskImage)))}  ${diskImage}\n`)
  }
  signWindows(work)
  renameSync(work, output)
  console.log(`Ready for Windive v${version}: ${output} (local only)`)
} finally {
  rmSync(work, { recursive: true, force: true })
}
