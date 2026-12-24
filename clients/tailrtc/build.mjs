import { execFileSync } from 'node:child_process'
import { createHash } from 'node:crypto'
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, renameSync, rmSync, writeFileSync } from 'node:fs'
import { basename, dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const revision = '1337acd67440b6a2463724e3be6c0294875066b2'
const hashes = {
  'shared/TailOpus.c': '1767156f0d45cea1378e78caacd0304fb5fb43622777c9e33ac035b18fb10c4f',
  'shared/TailOpus.h': 'fe4c66dd5112a7b3d6fb099c369ad3dd1a7a4c1f2748f71df9303b55db3f4732',
  'THIRD_PARTY_LICENSES.md': 'b6c8fe848127422c5cdbb2d9019bc80b5313f46e4617057236a1afa709038bcc',
  'tailrtc/src/rtp_rtcp.c': 'a350ad0b1aa083dac4b598e673db3ac2b81611bbb18036f7ecd0cecc411b45ea',
  'tailrtc/src/tailrtc_internal.h': 'fbec7efde170725f01bcb0a19fc88e47dbce8f701fa17de0518dd6c117a3be50',
  'tailrtc/src/tailrtc_platform.h': 'becca7ad968c3617c473ccc91d6f2a531dd993d04ecf1525a3d9bf228f4ba667',
  'tailrtc/src/tailrtc_bwe.h': '9bcfe2ea259fa83d89600c21a63cea2ae34ccc492c58423a83acc18efbb5c88d',
  'tailrtc/include/tailrtc.h': 'b8af1d75d0e6439849240bd8a8ddd821204c784603f94a5b89c37ca5387bafb1',
  LICENSE: '0d96a4ff68ad6d4b6f1f30f713b18d5184912ba8dd389f86aa7710db079abcb0'
}
const directory = dirname(fileURLToPath(import.meta.url))
const build = resolve(directory, '../../.build/tailrtc')
const cache = join(build, 'upstream', revision)
const target = resolve(process.env.CARGO_TARGET_DIR || join(build, 'target'))
const manifest = join(directory, 'Cargo.toml')
const mode = process.argv[2]
if (process.argv.length > 3 || ![undefined, '--test', '--fetch-only'].includes(mode)) {
  throw Error('Usage: node clients/tailrtc/build.mjs [--test | --fetch-only]')
}

async function source(path) {
  if (process.env.TAILREMOTE_DIR) return readFileSync(join(process.env.TAILREMOTE_DIR, path), 'utf8')
  if (existsSync(join(cache, path))) return readFileSync(join(cache, path), 'utf8')
  const url = `https://raw.githubusercontent.com/LewisOrton/tailremote/${revision}/${path}`
  const response = await fetch(url, { signal: AbortSignal.timeout(30000) })
  if (!response.ok) throw Error(`${url}: HTTP ${response.status}`)
  return response.text()
}

function prepareDecoder() {
  const platform = process.env.CARGO_BUILD_TARGET || execFileSync('rustc', ['-vV'], { encoding: 'utf8' }).match(/^host: (\S+)/m)[1]
  const metadata = JSON.parse(execFileSync('cargo', ['metadata', '--locked', '--manifest-path', manifest, '--format-version=1', '--filter-platform', platform], { maxBuffer: 16 << 20 }))
  const decoder = metadata.packages.find(pkg => pkg.name === 'opus-decoder' && pkg.version === '0.1.1')
  if (!decoder) throw Error('Review opus-decoder debug file writes before changing versions')
  const registry = dirname(dirname(decoder.manifest_path))
  const name = `${decoder.name}-${decoder.version}`
  const archive = readFileSync(resolve(registry, '../../cache', basename(registry), `${name}.crate`))
  if (createHash('sha256').update(archive).digest('hex') !== '15ae32c275dabb0cd2c863460bf349e9abc3568ba2abf0f9eb7b7d2edeeed07e') {
    throw Error(`SHA-256 mismatch for ${name}`)
  }
  const key = createHash('sha256').update(archive).update(readFileSync(fileURLToPath(import.meta.url))).digest('hex').slice(0, 16)
  const prepared = join(build, `decoder-${key}`)
  const override = `paths=[${JSON.stringify(join(prepared, name).replaceAll('\\', '/'))}]`
  if (existsSync(prepared)) return override
  const scratch = mkdtempSync(join(build, 'decoder-'))
  try {
    stripLogging(archive, scratch, name)
    try {
      renameSync(scratch, prepared)
    } catch (error) {
      if (!existsSync(prepared)) throw error
    }
  } finally {
    rmSync(scratch, { recursive: true, force: true })
  }
  return override
}

function stripLogging(archive, scratch, name) {
  execFileSync('tar', ['-xzf', '-', '-C', scratch, `${name}/Cargo.toml`, `${name}/src`], { input: archive })
  const root = join(scratch, name)
  const logging = {
    'mod.rs': [[866, 880], [930, 950], [954, 968], [1149, 1173], [1305, 1326], [1352, 1369], [1386, 1406],
      [1515, 1535], [1550, 1564], [1581, 1595], [1611, 1637], [2080, 2094], [2110, 2136], [2196, 2219],
      [2362, 2396], [2521, 2544], [2561, 2587], [2749, 2774], [2917, 2946], [3328, 3342], [3377, 3398]],
    'bands.rs': [[750, 764], [2066, 2098], [2127, 2145]],
    'mdct.rs': [[79, 109], [271, 301], [371, 402], [409, 433], [435, 461]]
  }
  for (const [file, ranges] of Object.entries(logging)) {
    const path = join(root, 'src/celt', file)
    const lines = readFileSync(path, 'utf8').split('\n')
    for (const [start, end] of ranges) {
      const block = lines.slice(start - 1, end).join('\n')
      if (!block.includes('.cursor') || !block.includes('std::io::Write::write_all')) throw Error(`Unexpected ${file}:${start}`)
      lines.fill('', start - 1, end)
    }
    const cleaned = lines.join('\n')
    if (/\.cursor|OpenOptions|write_all/.test(cleaned)) throw Error(`Unexpected file logging in ${file}`)
    writeFileSync(path, cleaned)
  }
}

await Promise.all(Object.entries(hashes).map(async ([path, expected]) => {
  const contents = (await source(path)).replaceAll('\r\n', '\n')
  if (createHash('sha256').update(contents).digest('hex') !== expected) {
    throw Error(`SHA-256 mismatch for ${path}. Set TAILREMOTE_DIR to a clean TailRemote checkout at ${revision}.`)
  }
  const output = join(cache, path)
  if (!existsSync(output) || readFileSync(output, 'utf8') !== contents) {
    mkdirSync(dirname(output), { recursive: true })
    writeFileSync(output, contents)
  }
}))

if (mode === '--fetch-only') {
  console.log(cache)
} else {
  const output = join(target, process.env.CARGO_BUILD_TARGET || '', 'release')
  const peer = join(output, process.platform === 'win32' ? 'windive-rtc.exe' : 'windive-rtc')
  const override = prepareDecoder()
  const cargo = command => execFileSync('cargo', [command, '--release', '--locked', '--manifest-path', manifest, '--config', override], {
    env: { ...process.env, TAILREMOTE_DIR: cache, CARGO_TARGET_DIR: target }, stdio: 'inherit'
  })
  if (mode !== '--test' || process.env.OpenSkydiveRtcBuilt !== '1') cargo('build')
  const binary = readFileSync(peer)
  if (['.cursor', 'debug-bea564.log', 'debug-9a4e1c.log'].some(marker => binary.includes(marker))) throw Error('Unexpected Opus debug path in RTC binary')
  if (mode === '--test') cargo('test')
  copyFileSync(join(cache, 'LICENSE'), join(output, 'TailRemote-AGPL-3.0.txt'))
  copyFileSync(join(cache, 'THIRD_PARTY_LICENSES.md'), join(output, 'TailRemote-ThirdParty.md'))
  if (mode === '--test') {
    const artifacts = join(build, 'interop')
    execFileSync('dotnet', ['build', join(directory, 'interop'), '--artifacts-path', artifacts], { stdio: 'inherit' })
    execFileSync('dotnet', [join(artifacts, 'bin/TailRtcInterop/debug/TailRtcInterop.dll'), peer], { stdio: 'inherit' })
  }
}
