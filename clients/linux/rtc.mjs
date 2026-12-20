import { on, once } from 'node:events'

const controlLimit = 1024 * 1024
const videoLimit = 8 * 1024 * 1024
const utf8 = new TextDecoder('utf-8', { fatal: true })

export async function* packets(chunks, headerSize, bodyLength) {
  const header = Buffer.alloc(headerSize)
  let target = header, filled = 0
  for await (const chunk of chunks) {
    let offset = 0
    while (offset < chunk.length) {
      const copied = chunk.copy(target, filled, offset)
      offset += copied
      filled += copied
      if (filled < target.length) continue
      filled = 0
      if (target === header) target = Buffer.allocUnsafe(bodyLength(header))
      else {
        yield { header, body: target }
        target = header
      }
    }
  }
  if (filled || target !== header) throw Error('Truncated media pipe')
}

function prefix(type, size, payloadSize) {
  const header = Buffer.allocUnsafe(5 + size)
  header[0] = type
  header.writeUInt32LE(size + payloadSize, 1)
  return header
}

export function control(message) {
  if (!['outbound', 'answer', 'close'].includes(message.type)) throw Error('Invalid RTC command')
  const body = Buffer.from(JSON.stringify(message))
  if (body.length > controlLimit) throw Error('Oversized RTC command')
  return Buffer.concat([prefix(0, 0, body.length), body])
}

export async function sendRtc(output, message, signal) {
  signal.throwIfAborted()
  let body
  if (message.type === 'captured') {
    body = message.annexB
    if (!Buffer.isBuffer(body) || !body.length || body.length > videoLimit) throw Error('Invalid capture length')
    const header = prefix(4, 24, body.length)
    header.writeBigUInt64LE(BigInt(message.captureNtpUs), 5)
    header.writeBigInt64LE(BigInt(message.submittedUs), 13)
    header.writeBigInt64LE(BigInt(message.displayUs), 21)
    output.write(header)
  } else if (message.type === 'pcm') {
    body = message.samples
    if (!Buffer.isBuffer(body) || body.length !== 3840) throw Error('Invalid microphone frame')
    const header = prefix(2, 4, body.length)
    header.writeUInt32LE(message.timestamp, 5)
    output.write(header)
  } else body = control(message)
  if (!output.write(body)) await once(output, 'drain', { signal })
}

function eventLength(header) {
  const length = header.readUInt32LE(1)
  if (header[0] === 0 && length > 0 && length <= controlLimit) return length
  if (header[0] === 2 && length > 4 && length <= 23044 && length % 4 === 0) return length
  if (header[0] === 3 && length > 4 && length <= 4 + 1275) return length
  throw Error('Invalid RTC event header')
}

async function* chunks(input, signal) {
  for await (const [chunk] of on(input, 'data', { signal, close: ['end', 'close'], highWaterMark: 16, lowWaterMark: 4 })) {
    yield chunk
  }
}

export async function* rtcEvents(input, signal) {
  for await (const { header, body } of packets(chunks(input, signal), 5, eventLength)) {
    if (header[0] === 0) {
      const event = JSON.parse(utf8.decode(body))
      if (!['offer', 'ready', 'data', 'keyframe'].includes(event.type)) throw Error('Invalid RTC control event')
      yield event
    } else if (header[0] === 2) {
      yield { type: 'playback', timestamp: body.readUInt32LE(), samples: body.subarray(4) }
    } else {
      yield { type: 'audio', timestamp: body.readUInt32LE(), opus: body.subarray(4) }
    }
  }
}
