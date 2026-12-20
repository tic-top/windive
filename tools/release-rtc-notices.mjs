import { execFileSync } from 'node:child_process'
import { readdirSync, readFileSync, writeFileSync } from 'node:fs'
import { dirname, isAbsolute, join } from 'node:path'
import { fileURLToPath } from 'node:url'

const root = fileURLToPath(new URL('..', import.meta.url))
const output = process.argv[2]
if (process.argv.length !== 3 || !isAbsolute(output)) throw Error('Usage: node tools/release-rtc-notices.mjs <absolute output file>')
const windowsTarget = process.env.CARGO_BUILD_TARGET || 'x86_64-pc-windows-msvc'
if (process.platform === 'win32' && !['x86_64-pc-windows-msvc', 'aarch64-pc-windows-msvc'].includes(windowsTarget)) {
  throw Error('Expected Windows x64 or ARM64 RTC target')
}
const targets = { darwin: ['aarch64-apple-darwin', 'x86_64-apple-darwin'], win32: [windowsTarget] }[process.platform]
if (!targets) throw Error('Expected macOS or Windows')

const read = path => new TextDecoder('utf8', { fatal: true }).decode(readFileSync(path)).replaceAll('\r\n', '\n').trim()
const upstream = execFileSync(process.execPath, ['clients/tailrtc/build.mjs', '--fetch-only'], {
  cwd: root, encoding: 'utf8', env: { ...process.env, TAILREMOTE_DIR: join(root, '.build/tailrtc/upstream',
    read(join(root, 'NOTICE')).match(/LewisOrton\/tailremote\/tree\/([a-f0-9]{40})/)[1]) }
}).trim()
const packages = new Map()
for (const target of targets) {
  const metadata = JSON.parse(execFileSync('cargo', ['metadata', '--manifest-path', 'clients/tailrtc/Cargo.toml',
    '--format-version', '1', '--filter-platform', target, '--locked', '--offline'], {
    cwd: root, encoding: 'utf8', maxBuffer: 32 * 1024 * 1024
  }))
  for (const crate of metadata.packages) {
    if (!crate.source && ['windive-rtc', 'skydive-core'].includes(crate.name)) continue
    if (!crate.source?.startsWith('registry+') || !crate.license) throw Error(`Review RTC dependency: ${crate.name}`)
    packages.set(`${crate.name} ${crate.version}`, crate)
  }
}

const notices = new Map()
const apacheOnly = new Set(['asn1-rs-impl 0.2.0', 'is 0.12.1', 'opus-decoder 0.1.1', 'str0m-proto 0.8.0', 'str0m-rust-crypto 0.7.0'])
const index = []
for (const label of [...packages.keys()].sort()) {
  const crate = packages.get(label)
  const directory = dirname(crate.manifest_path)
  const files = readdirSync(directory, { withFileTypes: true })
    .filter(entry => entry.isFile() && /^(?:licen[cs]e|unlicense|notice|copying|copyright)(?:[._-]|$)/i.test(entry.name))
    .map(entry => entry.name).sort()
  if (crate.name === 'crc-catalog') files.push('LICENSES/Apache-2.0.txt', 'LICENSES/MIT.txt')
  if (crate.name === 'aws-lc-sys') files.push('aws-lc/LICENSE', 'aws-lc/third_party/fiat/LICENSE')
  const texts = files.map(file => read(join(directory, file)))
  if (apacheOnly.has(label) && ['MIT OR Apache-2.0', 'MIT/Apache-2.0'].includes(crate.license)) {
    texts.push(read(join(root, 'LICENSE')))
  } else if (!files.some(file => /^(?:licen[cs]e|copying)/i.test(file))) {
    throw Error(`Review missing license for ${label}`)
  }
  const references = new Set()
  for (const text of texts) {
    if (!text) throw Error(`Empty license for ${label}`)
    if (!notices.has(text)) notices.set(text, notices.size + 1)
    references.add(notices.get(text))
  }
  index.push(`${label} | ${crate.license} | notices ${[...references].join(', ')}`)
}

const document = [
  'Windive RTC - licenses and third-party notices',
  read(join(root, 'NOTICE')),
  'TailRemote: GNU Affero General Public License v3.0', read(join(upstream, 'LICENSE')),
  'TailRemote upstream notices (including Opus / RFC 6716; not all upstream components are bundled)',
  read(join(upstream, 'THIRD_PARTY_LICENSES.md')),
  'Opus algorithms referenced by opus-decoder: libopus COPYING', read(join(root, 'tools/license-opus.txt')),
  `Rust dependencies including build tools (${targets.join(', ')})`, index.join('\n'),
  ...Array.from(notices, ([text, number]) => `---- Notice ${number} ----\n${text}`)
].join('\n\n') + '\n'
if (/\0|srv_[a-z0-9]{10,}|-----BEGIN [A-Z ]*PRIVATE KEY-----|[A-Z]:[\\/]Users[\\/]|\/(?:Users|home)\/[^/\s]+\//i.test(document)) {
  throw Error('Unexpected private reference in RTC notices')
}
writeFileSync(output, document, 'utf8')
console.log(`RTC notices: ${packages.size} Rust dependencies, ${notices.size} distinct texts, TailRemote and Opus`)
