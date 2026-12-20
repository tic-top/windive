function click(sequence, horizontal, vertical) {
  const commands = [
    { type: 'computer.move', x: { absolute: horizontal }, y: { absolute: vertical } },
    { type: 'computer.click', button: 'left' }
  ]
  return {
    type: 'computer.commands', batch_seq: sequence,
    updates: commands.map((command, index) => ({
      command, command_id: `probe_${sequence}_${index}`, input_video_capture_ntp_ms: 0, op: 'ready'
    }))
  }
}

export const steps = [
  { delay: 0.2, build: () => ({ type: 'input.accepted', delivery: 'inference_transport' }) },
  { delay: 0.3, build: () => click(1, 480, 337) },
  { delay: process.argv.includes('--stats') ? 11 : 0.5, build: () => click(2, 207, 175) },
  { delay: 3, close: true }
]
