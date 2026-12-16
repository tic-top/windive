#!/usr/bin/env node
// Compares the macOS and Windows dry-run input traces of the equivalence fixtures
// (core/tests/fixtures/equivalence). Each trace lists, per fixture step, the core's neutral
// action, whether the adapter failed, the pointer afterwards and the OS input it recorded.
// Rules for known platform differences come from known-differences.json; nothing else is
// excused. Prints the first differing step per seed and exits 1 on any difference.
//
//   node tools/equivalence-check.mjs <fixtures-dir> <macos-traces-dir> <windows-traces-dir>
import { readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';

const [fixtures, macDir, winDir] = process.argv.slice(2);
if (!winDir) {
  console.error('usage: node tools/equivalence-check.mjs <fixtures-dir> <macos-traces-dir> <windows-traces-dir>');
  process.exit(2);
}
const rules = JSON.parse(readFileSync(join(fixtures, 'known-differences.json'), 'utf8')).compare;
const modifiers = new Set(rules.modifiers);
const name = (key) => rules.names[key] ?? key;
const json = (value) => JSON.stringify(value);

function sortKeys(value) {
  if (Array.isArray(value)) return value.map(sortKeys);
  if (value && typeof value === 'object')
    return Object.fromEntries(Object.keys(value).sort().map((key) => [key, sortKeys(value[key])]));
  return value;
}

/** Windows wheel delta back in points (known-differences `wheel`; the probe uses 3 lines per notch). */
const wheelPoints = (delta) => Math.round((delta * rules.wheel.windows_points_per_notch) / rules.wheel.windows_delta_per_notch);

/** Non-keyboard events: buttons, wheel (in points), drag path (last point per run) and sleeps. */
function pointerEvents(step, platform) {
  const out = [];
  for (let event of step.events) {
    if ('key' in event || 'text' in event || rules.ignore.some((kind) => kind in event)) continue;
    if (platform === 'windows' && event.wheel) event = { ...event, wheel: event.wheel.map(wheelPoints) };
    const kind = Object.keys(event).find((key) => rules.collapse_repeated.includes(key));
    if (kind && out.length && kind in out.at(-1)) out[out.length - 1] = event;
    else out.push(event);
  }
  const sorted = out.map((event) => json(sortKeys(event)));
  return rules.unordered_in.includes(step.action?.kind) ? sorted.sort() : sorted;
}

/** Keyboard events folded into presses, holds, unholds and text; `held` carries across steps. */
function strokes(step, held) {
  const down = new Set(held);
  const open = [];
  const out = [];
  for (const event of step.events) {
    if ('text' in event) {
      if (out.at(-1)?.text !== undefined) out.at(-1).text += event.text;
      else out.push({ text: event.text });
      continue;
    }
    if (!('key' in event)) continue;
    const key = name(event.key);
    if (event.down) {
      const mods = new Set([...(event.mods ?? []).map(name), ...[...down].filter((item) => modifiers.has(item))]);
      mods.delete(key);
      open.push({ key, mods: [...mods].sort(), closed: false, slot: out.length });
      out.push(null);
      down.add(key);
    } else {
      const entry = open.findLast((item) => item.key === key && !item.closed);
      if (entry) entry.closed = true;
      else out.push({ unhold: key });
      down.delete(key);
    }
  }
  for (const entry of open) {
    const chordPart = modifiers.has(entry.key) && entry.closed &&
      open.some((other) => other !== entry && other.mods.includes(entry.key));
    out[entry.slot] = chordPart ? null : entry.closed ? { press: entry.key, mods: entry.mods } : { hold: entry.key };
  }
  held.clear();
  for (const key of down) held.add(key);
  return out.filter(Boolean);
}

/** What `strokes` should be for the core action this platform got. */
function expected(action, held) {
  const heldMods = [...held].filter((key) => modifiers.has(key));
  const press = (key, mods) => ({ press: key, mods: [...new Set([...mods, ...heldMods])].filter((m) => m !== key).sort() });
  if (!action) return [];
  if (action.kind === 'text') return action.text ? [{ text: action.text }] : [];
  if (action.kind === 'release') return [...held].sort().map((key) => ({ unhold: key }));
  if (action.kind !== 'key' && action.kind !== 'hold') return [];
  const key = action.key;
  if (key.character !== undefined) {
    const lower = key.character.toLowerCase();
    return [press(lower, key.character !== lower ? ['shift'] : [])];
  }
  const out = [];
  for (const chord of key.chords) {
    // The trace action is already settled by the core (held keys dropped from the chords).
    const names = chord.map(name);
    if (action.kind === 'hold') { out.push(...names.map((item) => ({ hold: item }))); continue; }
    const mods = names.filter((item) => modifiers.has(item));
    const mains = names.filter((item) => !modifiers.has(item));
    if (mains.length) out.push(...mains.map((item) => press(item, mods)));
    else out.push(...mods.map((item) => press(item, mods)));
  }
  return out;
}

const normalize = (list) => {
  const unholds = list.filter((item) => item.unhold).map(json).sort();
  return [...list.filter((item) => !item.unhold).map(json), ...unholds];
};

let failures = 0;
const seeds = readdirSync(fixtures).filter((file) => /^(seed|official|rules)-[\w-]+\.json$/.test(file)).sort();
for (const file of seeds) {
  const fixture = JSON.parse(readFileSync(join(fixtures, file), 'utf8'));
  const mac = JSON.parse(readFileSync(join(macDir, file), 'utf8'));
  const win = JSON.parse(readFileSync(join(winDir, file), 'utf8'));
  const held = { macos: new Set(), windows: new Set() };
  let difference = null;
  const steps = Math.max(mac.steps.length, win.steps.length, fixture.steps.length);
  for (let i = 0; i < steps && !difference; i++) {
    const m = mac.steps[i], w = win.steps[i];
    const fail = (field, macValue, winValue) => { difference = { i, field, macValue, winValue }; };
    if (!m || !w) { fail('step count', mac.steps.length, win.steps.length); break; }
    const { key: _mk, ...macAction } = m.action ?? {};
    const { key: _wk, ...winAction } = w.action ?? {};
    const before = { macos: new Set(held.macos), windows: new Set(held.windows) };
    const mStrokes = strokes(m, held.macos), wStrokes = strokes(w, held.windows);
    if ((m.error === null) !== (w.error === null)) fail('error', m.error, w.error);
    else if (json(sortKeys(macAction)) !== json(sortKeys(winAction))) fail('action', m.action, w.action);
    else if (json(pointerEvents(m, 'macos')) !== json(pointerEvents(w, 'windows')))
      fail('pointer events', pointerEvents(m, 'macos'), pointerEvents(w, 'windows'));
    else if (json(m.pointer) !== json(w.pointer)) fail('pointer', m.pointer, w.pointer);
    // Names differ by keymap (cmd on macOS is ctrl on Windows); the count of held keys may not.
    else if (held.macos.size !== held.windows.size) fail('held keys after step', [...held.macos], [...held.windows]);
    else if (m.error === null) {
      // Each adapter must send exactly its own core action (the keymap decides the keys).
      const mWant = expected(m.action, before.macos), wWant = expected(w.action, before.windows);
      if (json(normalize(mStrokes)) !== json(normalize(mWant))) fail('macOS keys vs its core action', mStrokes, mWant);
      else if (json(normalize(wStrokes)) !== json(normalize(wWant))) fail('Windows keys vs its core action', wStrokes, wWant);
    }
    // What the recording says should happen (official-*.json; core/tests/fixtures/equivalence/README.md).
    const expect = fixture.steps[i]?.expect;
    if (expect && !difference) {
      for (const [platform, step, keys] of [['macOS', m, held.macos], ['Windows', w, held.windows]]) {
        if (difference) break;
        if (expect.status && (step.error === null) !== (expect.status === 'succeeded'))
          fail(`${platform} vs recorded result`, step.error, expect.status);
        else if (expect.held_modifiers && keys.size !== expect.held_modifiers.length)
          fail(`${platform} held keys vs recorded held_modifiers`, [...keys], expect.held_modifiers);
        else if (expect.click_in) {
          const [x, y, width, height] = expect.click_in;
          const at = step.events.find((event) => event.button && event.down)?.at;
          if (!at || at[0] < x || at[0] >= x + width || at[1] < y || at[1] >= y + height)
            fail(`${platform} click vs test card target`, at ?? null, expect.click_in);
        }
      }
    }
  }
  if (difference) {
    failures++;
    const step = fixture.steps[difference.i];
    console.log(`✗ ${file} step ${difference.i}: ${difference.field} differs`);
    console.log(`  command  ${json(step?.command)}`);
    console.log(`  macOS    ${json(difference.macValue)}`);
    console.log(`  Windows  ${json(difference.winValue)}`);
  } else console.log(`✓ ${file} · ${mac.steps.length} steps identical${fixture.source ? ' and as recorded' : ''}`);
}
process.exit(failures ? 1 : 0);
