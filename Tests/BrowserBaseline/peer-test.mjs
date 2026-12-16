import assert from "node:assert/strict";
import {randomUUID} from "node:crypto";
import {readFileSync} from "node:fs";
import {runInNewContext} from "node:vm";
import {setImmediate as tick} from "node:timers/promises";

const source = ["Commands.js", "Peer.js"].map(name => readFileSync(new URL(name, import.meta.url), "utf8")).join("\n");
const summarize = runInNewContext(`${source}\nrtcSummary`);
const linkSample = runInNewContext(`${source}\nlinkSample`);
const stableSummary = runInNewContext(`${source}\nstableSummary`);
const report = new Map([
    ["unused", {availableOutgoingBitrate:99999999}],
    ["transport", {selectedCandidatePairId:"selected"}],
    ["selected", {availableOutgoingBitrate:4200000, currentRoundTripTime:0.002}]
]);
const link = linkSample(report, {transportId:"transport", targetBitrate:2100000});
assert.deepEqual(structuredClone(link), {availableKbps:4200, rttMs:2, targetKbps:2100});
assert.equal(linkSample(report, {}).availableKbps, null);
assert.equal(stableSummary([link, {}]).targetKbps, null);
assert.equal(stableSummary([{mse:650.25}]).textPsnrDb, 20);
const startRate = runInNewContext(`${source}\nloopbackStartRate`);
const lines = "a=fmtp:111 minptime=10\r\na=fmtp:102 profile-level-id=42e01f";
assert.equal(startRate({sdp:lines + "\r\n"}).sdp, lines + ";x-google-start-bitrate=12000\r\n");
assert.throws(() => startRate({sdp:"a=fmtp:111 minptime=10"}), /No H264/);
const before = {
    source:{id:"canvas", timestamp:500, frames:10},
    out:{id:"send", timestamp:1000, framesEncoded:7, framesSent:6, totalEncodeTime:0.2,
        bytesSent:100, packetsSent:10, totalPacketSendDelay:1, retransmittedPacketsSent:1},
    input:{id:"receive", timestamp:1200, framesDecoded:5, framesReceived:6, packetsLost:0, framesDropped:0}
};
const after = {
    source:{id:"canvas", timestamp:1500, frames:70},
    out:{id:"send", timestamp:3000, framesEncoded:107, framesSent:102, totalEncodeTime:0.55,
        bytesSent:500100, packetsSent:510, totalPacketSendDelay:1.25, retransmittedPacketsSent:3,
        frameWidth:1600, frameHeight:1000, encoderImplementation:"test", qualityLimitationReason:"cpu"},
    input:{id:"receive", timestamp:3200, framesDecoded:95, framesReceived:98, packetsLost:0,
        framesDropped:2, frameWidth:1600, frameHeight:1000},
    codec:"video/H264"
};
assert.deepEqual(structuredClone(summarize(before, after)), {
    bytes:500000, kbps:2000, packets:500, retransmitted:2, retransmittedBytes:null,
    lost:0, received:null, waitMs:250, waitPerPacketMs:0.5, framesReceived:92,
    framesDecoded:90, framesDropped:2, receiveFps:46, qp:null,
    captureFps:60, encodeFps:50, sendFps:48, decodeFps:45, encodeMs:3.5,
    encoded:"1600x1000", decoded:"1600x1000", encoder:"test", codec:"video/H264",
    limitation:"cpu", resolutionChanges:null
});
assert.equal(summarize(before, before).encodeMs, null);
assert.equal(summarize(before, {...after, source:undefined}).captureFps, null);
assert.equal(summarize(before, {...after, out:{...after.out, id:"new"}}).sendFps, null);

const rectangles = [];
const startProbe = runInNewContext(`${source}\nstartPeer`, {
    RTCPeerConnection:class { createDataChannel() { return {}; } },
    document:{createElement(tag) {
        assert.equal(tag, "canvas");
        return {
            getContext:() => ({
                setTransform() {}, fillText() {},
                fillRect(left, top) { if (top === 360) rectangles.push(left); }
            }),
            toDataURL:() => "data:image/png;base64,dGVzdA=="
        };
    }}
});
let syntheticCount = 0;
await startProbe({nativeEncoder:"--amf", stats:true, pattern:true, width:800, height:500}, {
    synthetic(value) {
        assert.equal(value, "dGVzdA==");
        syntheticCount++;
    }
});
assert.equal(syntheticCount, 60);
assert.equal(new Set(rectangles).size, 60);

async function session(noFirst = false, displaySurface = "monitor") {
    const sent = [], actions = [], exits = [], timings = [];
    const channel = {send: json => sent.push(JSON.parse(json))};
    const track = {readyState:"live", stop() { this.readyState = "ended"; },
        getSettings: () => ({displaySurface, width:1600, height:1000})};
    const stream = {getVideoTracks: () => [track]};
    let callback, timeout, signals = 0;
    const video = {
        async play() {},
        requestVideoFrameCallback(handler) { callback = handler; return 1; },
        cancelVideoFrameCallback() { callback = undefined; }
    };
    class Connection {
        iceGatheringState = "complete";
        createDataChannel(label, config) {
            assert.equal(config.negotiated, true);
            assert.equal(config.id, 0);
            return channel;
        }
        addTransceiver() { return {setCodecPreferences() {}}; }
        createOffer() { return {sdp:"offer"}; }
        setLocalDescription(description) { this.localDescription = description; }
        setRemoteDescription(description) { assert.equal(description.sdp, "answer"); }
    }
    const start = runInNewContext(`${source}\nstartPeer`, {
        RTCPeerConnection:Connection, Audio:class {}, crypto:{randomUUID}, performance,
        setTimeout(handler, delay) {
            if (delay < 1999 || delay > 2001) return setTimeout(handler, delay);
            timeout = () => handler();
            return timeout;
        },
        clearTimeout(handle) {
            if (handle === timeout) timeout = undefined;
            else clearTimeout(handle);
        },
        RTCRtpSender:{getCapabilities: () => ({codecs:[{mimeType:"video/H264"}, {mimeType:"audio/opus"}]})},
        document:{createElement: tag => tag === "video" ? video : {}},
        navigator:{mediaDevices:{getDisplayMedia: () => stream}}
    });
    let cursor = {x:800, y:400};
    const bridge = {
        timing: sample => timings.push(sample),
        signal(offer) {
            signals++;
            assert.equal(offer.transport.dcid, 0);
            return {session:{id:"test"}, transport:{type:"webrtc",sdp:"answer"}};
        },
        cursor: () => cursor,
        action(action) {
            actions.push(structuredClone(action));
            if (action.type === "move") cursor = {x:action.x, y:action.y};
            return true;
        },
        done(success, message) { exits.push({success,message}); }
    };
    const starting = start({task:"test",width:2560,height:1600,timing:true}, bridge);
    if (displaySurface !== "monitor") {
        await assert.rejects(starting, /Select the primary monitor/);
        assert.equal(signals, 0);
        assert.equal(track.readyState, "ended");
        return;
    }
    await tick();
    assert.equal(signals, 0);
    if (noFirst) {
        timeout();
        await starting;
        assert.equal(signals, 0);
        assert.match(exits[0].message, /no first frame/);
        assert.equal(track.readyState, "ended");
        return;
    }
    callback(performance.now(), {presentationTime:0});
    await starting;
    async function receive(event) {
        channel.onmessage({data:JSON.stringify(event)});
        await tick();
    }
    await receive({type:"session.created",session:{id:"test"}});
    assert.equal(sent.shift().type, "input.text.append");
    let id = 0;
    return {
        actions, sent, exits, track, bridge, channel, timings,
        watchdog: () => timeout,
        commands: (...commands) => receive({type:"computer.commands",updates:commands.map(command =>
            ({op:"ready",command_id:String(++id),input_video_capture_ntp_ms:id === 1 ? 0 : Date.now()+2208988800000-17,command}))}),
        async frame(timestamp) {
            const handler = callback;
            callback = undefined;
            assert.ok(handler);
            handler(performance.now(), {captureTime:timestamp});
            await tick();
        }
    };
}

const live = await session();
await live.commands(
    {type:"computer.click"}, {type:"computer.click"},
    {type:"computer.drag",button:"left"}, {type:"computer.move",x:{relative:20},y:{absolute:999}},
    {type:"computer.release"}, {type:"computer.scroll",dx:0,dy:-120}, {type:"computer.text",text:"sample"},
    {type:"computer.hold",key:"shift"}, {type:"computer.press",key:"tab"}, {type:"computer.release"}
);
assert.equal(live.sent.length, 9);
await live.frame(-1);
assert.equal(live.sent.length, 9);
await live.frame(performance.now());
assert.equal(live.sent.length, 10);
assert.equal(live.timings.length, 10);
assert.equal(live.timings[0].captureAgeMs, null);
assert.ok(live.timings[1].captureAgeMs >= 17);
assert.ok(live.timings.every(sample => sample.performMs >= 0 && sample.queueMs >= 0 && sample.frameWaitMs >= 0));
assert.deepEqual(live.actions.map(item => item.type),
    ["click","click","drag","move","release","scroll","type","hold","keypress","release"]);
assert.deepEqual(live.actions[5], {type:"scroll", x:832, y:1599, scroll_x:0, scroll_y:120});
assert.deepEqual(live.actions[8].keys, ["tab"]);
assert.ok(live.sent.every((message,index) => message.results[0].command_id === String(index+1)
    && message.results[0].status === "succeeded" && Number.isFinite(message.results[0].timestamp)));
await live.commands({type:"computer.stop"}, {type:"computer.click"});
assert.equal(live.actions.at(-1).type, "release");
assert.equal(live.sent.at(-1).results[0].status, "skipped");

const interrupted = await session();
await interrupted.commands({type:"computer.hold",key:"shift"},{type:"computer.sleep",ms:30},{type:"computer.press",key:"tab"});
interrupted.bridge.interrupt();
await new Promise(resolve => setTimeout(resolve, 60));
assert.deepEqual(interrupted.actions, [{type:"hold",key:"shift"}]);
assert.deepEqual(interrupted.sent.map(message => message.results[0].code), [undefined,"user_input","user_input"]);
const disconnected = await session();
await disconnected.commands({type:"computer.drag",button:"left"});
disconnected.channel.onclose();
await disconnected.commands({type:"computer.click"});
assert.equal(disconnected.actions.length, 1);
assert.equal(disconnected.exits[0].success, false);
const changed = await session();
changed.track.getSettings = () => ({width:800,height:500});
await changed.commands({type:"computer.click"});
assert.equal(changed.actions.length, 0);
assert.equal(changed.sent[0].results[0].code, "unsupported");
assert.equal(changed.exits[0].success, false);
await session(true);
await session(false, "window");
const stalled = await session();
const original = stalled.watchdog();
await stalled.frame(0);
assert.equal(stalled.watchdog(), original);
await stalled.frame(performance.now());
assert.notEqual(stalled.watchdog(), original);
await stalled.commands({type:"computer.click"});
await new Promise(resolve => setTimeout(resolve, 70));
assert.equal(stalled.sent.length, 0);
stalled.watchdog()();
await stalled.commands({type:"computer.click"});
assert.equal(stalled.actions.length, 1);
assert.equal(stalled.sent[0].results[0].status, "skipped");
assert.equal(stalled.sent[0].results[0].code, "unsupported");
assert.equal(stalled.track.readyState, "ended");
assert.match(stalled.exits[0].message, /no new frame/);
assert.equal(stalled.watchdog(), undefined);
assert.equal(interrupted.watchdog(), undefined);
assert.equal(live.watchdog(), undefined);
console.log("PASS peer replay, stale frame rejection, finish, interruption, disconnect, geometry change, monitor startup and stall");
