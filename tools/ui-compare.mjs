// Puts the macOS and Windows `--ui-snapshots` side by side: one row per state, macOS on the left, Windows (and
// Windows at 100% from `--dpi-unaware`, when present) on the right, every image at its logical size (macOS points,
// Windows device-independent pixels) read from the PNG's pHYs chunk, and "missing" where a side has no file.
// Usage: node tools/ui-compare.mjs [snapshots-dir] [output.html]
// Defaults: docs/ui-snapshots and docs/ui-compare.html. Image paths in the page are relative to it.
import { existsSync, mkdirSync, readFileSync, readdirSync, writeFileSync } from 'node:fs'
import { dirname, join, relative, resolve, sep } from 'node:path'
import { fileURLToPath } from 'node:url'

const root = fileURLToPath(new URL('..', import.meta.url))

// `base` is the DPI of one logical pixel: macOS points are 72 per inch, Windows DIPs 96.
// `scale` is used when a PNG records no DPI.
export const columns = [
  { dir: 'macos', title: 'macOS', base: 72, scale: 2 },
  { dir: 'windows', title: 'Windows', base: 96, scale: 1 },
  { dir: 'windows-100', title: 'Windows 100%', base: 96, scale: 1 }
]

// The probes' order (clients/macos/Probes/UISnapshots.swift, clients/windows/Probes/UISnapshots.cs); other names
// follow alphabetically.
export const order = [
  'setup-welcome', 'setup-permissions', 'setup-shortcut', 'setup-microphone', 'setup-microphone-denied', 'setup-ready',
  'composer-idle', 'composer-hover', 'composer-typing', 'composer-working', 'composer-hover-working',
  'composer-compact', 'composer-paused', 'composer-starting', 'composer-voice', 'composer-voice-working',
  'composer-voice-stopped', 'composer-notice', 'composer-coach', 'composer-takeover', 'composer-takeover-compact',
  'composer-menu', 'settings', 'confirmation', 'composer-idle-dark', 'setup-welcome-dark', 'settings-dark'
]

// Width, height and DPI (null when not recorded) of a PNG, from its IHDR and pHYs chunks.
export function pngInfo(file) {
  const data = readFileSync(file)
  if (data.length < 24 || data.toString('latin1', 1, 4) !== 'PNG') throw Error(`Not a PNG: ${file}`)
  const info = { width: data.readUInt32BE(16), height: data.readUInt32BE(20), dpi: null }
  for (let at = 8; at + 8 <= data.length;) {
    const length = data.readUInt32BE(at), type = data.toString('latin1', at + 4, at + 8)
    if (type === 'pHYs' && data[at + 16] === 1) info.dpi = data.readUInt32BE(at + 8) * 0.0254
    if (type === 'IDAT' || type === 'IEND') break
    at += 12 + length
  }
  return info
}

const escape = text => String(text).replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' })[c])

// Reads `snapshots` and writes the page to `output`; returns its rows.
export function compare(snapshots = join(root, 'docs/ui-snapshots'), output = join(root, 'docs/ui-compare.html')) {
  const shown = columns.filter((column, index) => index < 2 || existsSync(join(snapshots, column.dir)))
  const files = shown.map(column => {
    const dir = join(snapshots, column.dir)
    return new Set(existsSync(dir) ? readdirSync(dir).filter(name => name.endsWith('.png')).map(name => name.slice(0, -4)) : [])
  })
  const names = [...new Set(files.flatMap(set => [...set]))].sort((a, b) => {
    const [x, y] = [order.indexOf(a), order.indexOf(b)]
    return x >= 0 && y >= 0 ? x - y : x >= 0 ? -1 : y >= 0 ? 1 : a.localeCompare(b)
  })
  const page = dirname(resolve(output))
  const rows = names.map(name => ({
    name,
    cells: shown.map((column, index) => {
      if (!files[index].has(name)) return null
      const file = join(snapshots, column.dir, `${name}.png`)
      const { width, height, dpi } = pngInfo(file)
      const scale = dpi ? dpi / column.base : column.scale
      return {
        src: relative(page, file).split(sep).join('/'),
        width: Math.round(width / scale), height: Math.round(height / scale), pixels: `${width}×${height}`, scale
      }
    })
  }))
  const cell = (item, column) => item
    ? `<td><img src="${escape(item.src)}" width="${item.width}" height="${item.height}" alt="${escape(column.title)}">` +
      `<div class="size">${item.width}×${item.height} @${+item.scale.toFixed(2)}x (${item.pixels} px)</div></td>`
    : '<td class="missing">missing</td>'
  const html = `<!doctype html>
<html lang="en">
<meta charset="utf-8">
<title>OpenSkydive UI snapshots: macOS and Windows</title>
<style>
  body { font: 13px -apple-system, "Segoe UI", sans-serif; margin: 24px; color: #1d2f42; background: #fff; }
  table { border-collapse: collapse; }
  th, td { border-top: 1px solid #d5dee8; padding: 12px 16px 12px 0; text-align: left; vertical-align: top; }
  thead th { position: sticky; top: 0; background: #fff; z-index: 1; }
  th.state { font-family: ui-monospace, Consolas, monospace; font-weight: 600; white-space: nowrap; }
  img { display: block; max-width: none; }
  .size { color: #6b7f93; font-size: 11px; margin-top: 4px; }
  .missing { color: #b0413e; font-style: italic; }
</style>
<h1>UI snapshots</h1>
<p>Each image at its logical size (macOS points, Windows device-independent pixels).
Regenerate with <code>node tools/ui-compare.mjs</code> after <code>--ui-snapshots</code> on each client.</p>
<table>
<thead><tr><th>State</th>${shown.map(column => `<th>${escape(column.title)}</th>`).join('')}</tr></thead>
<tbody>
${rows.map(row => `<tr><th class="state">${escape(row.name)}</th>${row.cells.map((item, index) => cell(item, shown[index])).join('')}</tr>`).join('\n')}
</tbody>
</table>
</html>
`
  mkdirSync(page, { recursive: true })
  writeFileSync(output, html)
  return rows
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const [snapshots, output] = process.argv.slice(2)
  const target = output ? resolve(output) : join(root, 'docs/ui-compare.html')
  const rows = compare(snapshots ? resolve(snapshots) : undefined, target)
  const missing = rows.filter(row => row.cells.some(item => !item)).length
  console.log(`Wrote ${rows.length} states (${missing} missing on a side) to ${relative(process.cwd(), target) || target}`)
}
