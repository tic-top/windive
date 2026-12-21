import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { randomUUID } from 'node:crypto'
import { once } from 'node:events'
import { createServer } from 'node:http'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'

const { MediaStreamTrack, RTCPeerConnection, useH264, useOPUS } = createRequire(new URL('../../tests/replay/package.json', import.meta.url))('werift')
const linux = process.argv[2] === '--linux-view'
const interrupt = linux && process.argv.includes('--interrupt')
const buffered = !linux && process.argv.includes('--buffer-startup')
const video = linux || process.argv.includes('--test-pattern')
const executable = linux ? process.execPath : process.argv[2]
if (!executable) throw Error('voice-probe.mjs --linux-view | PATH_TO_MAC_CLIENT [--test-pattern]')
const id = `voice_${randomUUID()}`
const peer = new RTCPeerConnection({ iceServers: [], iceUseDefaultStunServer: false, iceInterfaceAddresses: { udp4: '127.0.0.1' }, iceUseIpv6: false,
  codecs: { audio: [useOPUS()], video: [useH264({ parameters: 'level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e034' })] } })
const channel = peer.createDataChannel('', { negotiated: true, id: 0 })
const echo = new MediaStreamTrack({ kind: 'audio' })
peer.addTransceiver(echo, { direction: 'sendrecv' })
const timestamps = []
let verified = false, closed = false, offered = false, videoReceived = false
function send(event) {
  channel.send(JSON.stringify({ event_id: randomUUID(), ...event }))
}
function close(reason) {
  send({ type: 'session.closed', reason })
  closed = true
}
channel.stateChanged.subscribe(state => {
  if (state !== 'open') return
  setTimeout(() => {
    send({ type: 'session.created', session: { id } })
    verified = true
  }, 250)
})
channel.onMessage.subscribe(data => {
  if (JSON.parse(data.toString()).type === 'session.close') close('client_closed')
})
peer.onTrack.subscribe(track => {
  track.onReceiveRtp.subscribe(packet => {
    assert.ok(verified, 'media sent before session.created')
    if (track.kind === 'video') { videoReceived = true; return }
    assert.equal(packet.payload[0], 0xfc, 'expected a TailOpus frame')
    const resumed = !timestamps.length || ((packet.header.timestamp - timestamps.at(-1)) >>> 0) > 960
    assert.equal(packet.header.marker, resumed, 'expected RTP marker only at voice start or resume')
    timestamps.push(packet.header.timestamp)
    if (linux && timestamps.length <= 20) {
      echo.writeRtp(packet)
      if (timestamps.length === 20) setTimeout(() => interrupt ? client.kill('SIGINT') : close('server_closed'), 250)
    }
  })
})
const server = createServer(async (request, response) => {
  if (offered || request.method !== 'POST' || request.url !== '/realtime/sd' || request.headers.authorization ||
      request.headers.cookie || request.headers['chatgpt-account-id']) return response.writeHead(400).end()
  offered = true
  let body = ''
  for await (const chunk of request) body += chunk
  const { transport, session } = JSON.parse(body)
  assert.equal(session.computer.platform, linux ? 'linux' : 'macos')
  assert.equal(transport.dcid, 0)
  assert.equal(/^m=video /m.test(transport.sdp), video)
  await peer.setRemoteDescription({ type: 'offer', sdp: transport.sdp })
  await peer.setLocalDescription(await peer.createAnswer())
  response.writeHead(200, { 'content-type': 'application/json' })
  response.end(JSON.stringify({ session: { id }, transport: { type: 'webrtc', sdp: peer.localDescription.sdp } }))
})
server.listen(0, '127.0.0.1')
await once(server, 'listening')
const endpoint = `http://127.0.0.1:${server.address().port}/realtime/sd`
const args = linux ? [fileURLToPath(new URL('../linux/windive.mjs', import.meta.url)), '--pattern', '--voice', '--signal', endpoint]
  : ['--tailrtc-audio-probe', ...(video ? ['--test-pattern'] : []), ...(buffered ? ['--buffer-startup'] : [])]
const env = { ...process.env, SKYDIVE_SIGNAL: endpoint }
delete env.SKYDIVE_TRACE
const client = spawn(executable, args, { env, timeout: 40000, stdio: ['ignore', 'inherit', 'pipe'] })
let diagnostics = ''
client.stderr.setEncoding('utf8').on('data', text => { diagnostics += text })
try {
  const [status] = await once(client, 'close')
  assert.equal(status, 0, diagnostics)
  assert.ok(closed && timestamps.length >= 20, 'incomplete voice session')
  const gaps = timestamps.slice(1).map((stamp, index) => (stamp - timestamps[index]) >>> 0).filter(delta => delta !== 960)
  if (linux) {
    assert.deepEqual(gaps, [])
    assert.ok(videoReceived)
    assert.match(diagnostics, /Received non-silent synthetic playback/)
  } else {
    if (buffered) assert.ok(timestamps.length >= 68, 'missing buffered audio before session.created')
    assert.equal(gaps.length, 1)
    assert.ok(gaps[0] >= 9600 && gaps[0] < 48000, 'expected one mute interval')
  }
  console.log(`PASS ${linux ? 'Linux echo' : 'Mac mute/resume'}: video=${video}, ${timestamps.length} TailOpus packets, gaps=${JSON.stringify(gaps)}`)
} finally {
  client.kill()
  server.close()
  await peer.close()
}
