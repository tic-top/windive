import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import test from 'node:test'
import { fileURLToPath } from 'node:url'
import { deflateSync } from 'node:zlib'

const root = fileURLToPath(new URL('..', import.meta.url))

const table = Array.from({ length: 256 }, (_, n) => {
  for (let k = 0; k < 8; k++) n = n & 1 ? 0xedb88320 ^ (n >>> 1) : n >>> 1
  return n >>> 0
})
const crc = bytes => (bytes.reduce((c, byte) => table[(c ^ byte) & 0xff] ^ (c >>> 8), 0xffffffff) ^ 0xffffffff) >>> 0

// A blank grey PNG of `width` × `height` pixels at `dpi` (no pHYs when null).
function png(width, height, dpi) {
  const chunk = (type, data) => {
    const body = Buffer.concat([Buffer.from(type, 'latin1'), data])
    const out = Buffer.alloc(body.length + 8)
    out.writeUInt32BE(data.length, 0)
    body.copy(out, 4)
    out.writeUInt32BE(crc(body), body.length + 4)
    return out
  }
  const header = Buffer.alloc(13)
  header.writeUInt32BE(width, 0)
  header.writeUInt32BE(height, 4)
  header[8] = 8 // 8-bit grey
  const physical = Buffer.alloc(9)
  if (dpi) {
    physical.writeUInt32BE(Math.round(dpi / 0.0254), 0)
    physical.writeUInt32BE(Math.round(dpi / 0.0254), 4)
    physical[8] = 1
  }
  const rows = Buffer.alloc((width + 1) * height, 0xcc)
  for (let y = 0; y < height; y++) rows[y * (width + 1)] = 0
  return Buffer.concat([Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]), chunk('IHDR', header),
    ...(dpi ? [chunk('pHYs', physical)] : []), chunk('IDAT', deflateSync(rows)), chunk('IEND', Buffer.alloc(0))])
}

test('ui-compare shows each state at one logical scale, macOS left, and marks a missing side', context => {
  const work = mkdtempSync(join(tmpdir(), 'ui-compare-'))
  context.after(() => rmSync(work, { recursive: true, force: true }))
  const snapshots = join(work, 'ui-snapshots')
  const files = {
    'macos/composer-idle.png': png(1018, 232, 144), // 509 × 116 pt at 2x
    'macos/composer-idle-dark.png': png(1018, 232, 144),
    'windows/composer-idle.png': png(764, 174, 144), // 509 × 116 DIP at 150%
    'windows/composer-takeover.png': png(509, 116, null),
    'windows-100/composer-idle.png': png(509, 116, 96)
  }
  for (const [path, data] of Object.entries(files)) {
    mkdirSync(join(snapshots, path, '..'), { recursive: true })
    writeFileSync(join(snapshots, path), data)
  }
  const output = join(work, 'out', 'compare.html')
  const result = spawnSync(process.execPath, [join(root, 'tools/ui-compare.mjs'), snapshots, output], { encoding: 'utf8' })
  assert.equal(result.status, 0, result.stderr)
  assert.match(result.stdout, /Wrote 3 states/)
  const html = readFileSync(output, 'utf8')
  assert.match(html, /<th>macOS<\/th><th>Windows<\/th><th>Windows 100%<\/th>/)
  const rows = Object.fromEntries([...html.matchAll(/<tr><th class="state">([^<]+)<\/th>(.*?)<\/tr>/g)].map(match => [match[1], match[2]]))
  assert.deepEqual(Object.keys(rows), ['composer-idle', 'composer-takeover', 'composer-idle-dark'])
  const images = row => [...row.matchAll(/<td(?: class="missing")?>(?:<img src="([^"]+)" width="(\d+)" height="(\d+)"|missing)/g)]
    .map(match => match[1] ? `${match[1]} ${match[2]}x${match[3]}` : 'missing')
  assert.deepEqual(images(rows['composer-idle']), ['../ui-snapshots/macos/composer-idle.png 509x116',
    '../ui-snapshots/windows/composer-idle.png 509x116', '../ui-snapshots/windows-100/composer-idle.png 509x116'])
  assert.deepEqual(images(rows['composer-takeover']), ['missing', '../ui-snapshots/windows/composer-takeover.png 509x116', 'missing'])
  assert.deepEqual(images(rows['composer-idle-dark']), ['../ui-snapshots/macos/composer-idle-dark.png 509x116', 'missing', 'missing'])
  assert.doesNotMatch(html, new RegExp(work.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')), 'Image paths must be relative to the page')
})
