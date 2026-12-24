import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { randomUUID } from 'node:crypto'
import { createSocket } from 'node:dgram'
import { once } from 'node:events'
import { createServer } from 'node:http'
import { createRequire } from 'node:module'

const { MediaStreamTrack, RTCPeerConnection, useH264, useOPUS } = createRequire(new URL('../tests/replay/package.json', import.meta.url))('werift')
const executable = process.argv[2] ?? 'dist/OpenSkydive.app/Contents/MacOS/OpenSkydive'
const scenarios = {
  off: { offers: [], session: null },
  hidden: { offers: [], session: null },
  used: { offers: ['reserved'], session: 0, within: 4 },
  ended: { offers: ['reserved', 'reserved', 'reserved'], session: 1, within: 4 },
  waiting: { offers: ['reserved'], session: 0, within: 6 },
  renewed: { offers: ['reserved', 'reserved'], session: 1, within: 4 },
  changed: { offers: ['reserved', 'ordinary'], session: 1, within: 4 },
  sized: { offers: ['reserved'], session: 0, within: 4, sizes: [512] },
  resized: { offers: ['reserved', 'ordinary'], session: 1, within: 4, sizes: [512, 256] },
  refused401: { offers: ['reserved', 'ordinary'], session: 1, within: 4, code: 401 },
  refused500: { offers: ['reserved', 'ordinary'], session: 1, within: 4, code: 500 },
  silent: { offers: ['reserved', 'ordinary'], session: 1, after: 5, within: 9, code: 0 }
}

function refusal(request, code) {
  const reply = Buffer.alloc(28)
  reply.writeUInt16BE(0x0111, 0)
  reply.writeUInt16BE(8, 2)
  request.copy(reply, 4, 4, 20)
  reply.writeUInt16BE(9, 20)
  reply.writeUInt16BE(4, 22)
  reply[26] = Math.floor(code / 100)
  reply[27] = code % 100
  return reply
}

async function deadEnd(code) {
  const socket = createSocket('udp4')
  socket.on('message', (packet, from) => {
    if (code && packet.readUInt16BE(0) === 1) socket.send(refusal(packet, code), from.port, from.address)
  })
  socket.bind(0, '127.0.0.1')
  await once(socket, 'listening')
  return socket
}

async function answer(sdp, id) {
  const peer = new RTCPeerConnection({ iceServers: [], iceUseDefaultStunServer: false, iceInterfaceAddresses: { udp4: '127.0.0.1' }, iceUseIpv6: false,
    codecs: { audio: [useOPUS()], video: [useH264({ parameters: 'level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e034' })] } })
  const channel = peer.createDataChannel('', { negotiated: true, id: 0 })
  peer.addTransceiver(new MediaStreamTrack({ kind: 'audio' }), { direction: 'sendrecv' })
  const send = event => channel.send(JSON.stringify({ event_id: randomUUID(), ...event }))
  channel.stateChanged.subscribe(state => { if (state === 'open') send({ type: 'session.created', session: { id } }) })
  channel.onMessage.subscribe(data => {
    if (JSON.parse(data.toString()).type === 'session.close') send({ type: 'session.closed', reason: 'client_closed' })
  })
  await peer.setRemoteDescription({ type: 'offer', sdp })
  await peer.setLocalDescription(await peer.createAnswer())
  return { peer, sdp: peer.localDescription.sdp }
}

async function play(name, { offers, session, code, within, after = 0, sizes = [] }) {
  const requests = [], peers = [], sockets = []
  const server = createServer(async (request, response) => {
    let body = ''
    for await (const chunk of request) body += chunk
    const offer = JSON.parse(body), index = requests.length
    requests.push(offer)
    const reserved = offer.transport.instant_connect === true
    if (name === 'waiting') await new Promise(accept => setTimeout(accept, 1500))
    const { peer, sdp } = await answer(offer.transport.sdp, `${name}-${index}`)
    let routed = sdp
    if (reserved && code !== undefined) {
      await peer.close()
      const socket = await deadEnd(code)
      sockets.push(socket)
      routed = sdp.replace(/(a=candidate:\S+ \d udp \d+ )\S+ \d+/gi, `$1127.0.0.1 ${socket.address().port}`)
      assert.notEqual(routed, sdp)
    } else peers.push(peer)
    const lease = name === 'renewed' && index === 0 ? 12 : 120
    response.writeHead(201, { 'content-type': 'application/json',
      ...(reserved ? { 'OpenAI-Cache-Expires-At': new Date(Date.now() + lease * 1000).toISOString().replace(/\.\d+/, '') } : {}) })
    response.end(JSON.stringify({ session: { id: `${name}-${index}` }, transport: { type: 'webrtc', sdp: routed } }))
  })
  server.listen(0, '127.0.0.1')
  await once(server, 'listening')
  const env = { ...process.env, SKYDIVE_SIGNAL: `http://127.0.0.1:${server.address().port}/realtime/sd` }
  delete env.SKYDIVE_TRACE
  const client = spawn(executable, ['--reservation-probe', name], { env, timeout: 40000, stdio: ['ignore', 'pipe', 'inherit'] })
  let output = ''
  client.stdout.setEncoding('utf8').on('data', text => { output += text })
  try {
    const [status] = await once(client, 'close')
    assert.equal(status, 0, output)
    const result = JSON.parse(output.match(/^RESULT (.+)$/m)?.[1] ?? '{}')
    assert.deepEqual(requests.map(offer => offer.transport.instant_connect === true ? 'reserved' : 'ordinary'), offers, name)
    sizes.forEach((size, index) => assert.match(requests[index].session.context, new RegExp(`\\b${size}\\b`), name))
    assert.equal(result.session ?? null, session === null ? null : `${name}-${session}`, name)
    if (session !== null) assert.ok(result.seconds >= after && result.seconds < within, `${name}: ${result.seconds} s`)
    console.log(`PASS reservation ${name}: ${offers.join(' → ') || 'no request'}${session === null ? '' : `, connected in ${result.seconds.toFixed(2)} s`}`)
  } finally {
    client.kill()
    server.close()
    for (const socket of sockets) socket.close()
    for (const peer of peers) await peer.close()
  }
}

const only = process.argv[3]
for (const [name, scenario] of Object.entries(scenarios)) if (!only || only === name) await play(name, scenario)
process.exit(0)
