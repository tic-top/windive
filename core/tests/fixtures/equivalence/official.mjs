#!/usr/bin/env node
// Turns recorded sessions with the official service (replay/fixtures/official-*, and the local
// traces/official-* when present) into equivalence fixtures (official-<name>.json): the
// service's commands in order, with what the recording says should come out of each:
// the client's recorded result status, held_modifiers after the batch, and for the test
// card the rectangle a click must land in. core/tests/fixtures/equivalence/README.md says what the recordings lack.
//
//   node official.mjs <out-dir> <recording-dir>...
import { readFileSync, writeFileSync, existsSync } from 'node:fs';
import { basename, join } from 'node:path';

// The synthetic test card (Realtime.cs pattern mode, OpenSkydive --test-pattern): 640x480,
// the green rectangle first, then the blue one.
const CARD = { frame: [640, 480], targets: [[410, 295, 140, 85], [145, 130, 125, 90]] };

// `--action-pattern` against the official service was not
// recorded; its documented order is kept here. Only the order and dy=-120 are evidence: the
// coordinates are placeholders on the card, and the expected results are the documented
// outcome (every action applied, nothing left held).
const ACTION_PATTERN = [
  { type: 'computer.move', x: { absolute: 320 }, y: { absolute: 240 } },
  { type: 'computer.click', button: 'left' },
  { type: 'computer.click', button: 'left' },
  { type: 'computer.click', button: 'right' },
  { type: 'computer.drag', button: 'left' },
  { type: 'computer.move', x: { absolute: 400 }, y: { absolute: 300 } },
  { type: 'computer.release' },
  { type: 'computer.scroll', dx: 0, dy: -120 },
  { type: 'computer.text', text: 'Skydive' },
  { type: 'computer.hold', key: 'shift' },
  { type: 'computer.press', key: 'tab' },
  { type: 'computer.release' },
];

const [outDir, ...recordings] = process.argv.slice(2);
{
  const steps = ACTION_PATTERN.map((command) => ({ command, expect: { status: 'succeeded' } }));
  steps.at(-1).expect.held_modifiers = [];
  const fixture = {
    source: 'Synthetic desktop client fixtures',
    geometry: { origin: [0, 0], points: CARD.frame, scale: 1, frame: CARD.frame },
    steps,
  };
  writeFileSync(join(outDir, 'official-action-pattern.json'), JSON.stringify(fixture, null, 1) + '\n');
}
for (const dir of recordings) {
  const file = join(dir, 'events.jsonl');
  if (!existsSync(file)) continue;
  const lines = readFileSync(file, 'utf8').trim().split('\n').map((line) => JSON.parse(line));
  const pattern = lines.some((line) => line.arguments?.includes('--test-pattern'));
  const steps = [];
  let clicks = 0;
  for (const [index, line] of lines.entries()) {
    if (line.kind !== 'in' || line.event?.type !== 'computer.commands') continue;
    const results = lines.slice(index + 1).find((next) => next.kind === 'out' && next.event?.type === 'computer.command.results')?.event;
    const batch = [];
    for (const update of line.event.updates) {
      if (update.op !== 'ready') continue;
      const expect = {};
      const result = results?.results.find((item) => item.command_id === update.command_id);
      if (result) expect.status = result.status;
      if (pattern && update.command.type === 'computer.click') {
        const [x, y, width, height] = CARD.targets[Math.min(clicks++, CARD.targets.length - 1)];
        expect.click_in = [x, y, width, height];
      }
      batch.push({ command: update.command, expect });
    }
    if (results && batch.length) batch.at(-1).expect.held_modifiers = results.held_modifiers;
    steps.push(...batch);
  }
  if (!steps.length) continue;
  const [width, height] = CARD.frame;
  const fixture = {
    source: `${basename(dir)}/events.jsonl`,
    geometry: { origin: [0, 0], points: [width, height], scale: 1, frame: [width, height] },
    steps,
  };
  writeFileSync(join(outDir, `official-${basename(dir).replace(/^official-/, '')}.json`), JSON.stringify(fixture, null, 1) + '\n');
}
