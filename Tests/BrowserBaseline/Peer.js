function loopbackStartRate(answer) {
    const sdp = answer.sdp.split("\r\n").map(line =>
        line.startsWith("a=fmtp:") && line.includes("profile-level-id=") ?
            line + ";x-google-start-bitrate=12000" : line).join("\r\n");
    if (sdp === answer.sdp) throw Error("No H264 fmtp");
    return {type:"answer", sdp};
}

function rtcSummary(before, after) {
    const delta = (key, field) => {
        const start = before[key], end = after[key];
        if (!Number.isFinite(start?.[field]) || !Number.isFinite(end?.[field])) return null;
        const value = end?.[field] - start?.[field];
        return end?.id === start?.id && Number.isFinite(value) && value >= 0 ? value : null;
    };
    const round = value => Number.isFinite(value) ? Number(value.toFixed(2)) : null;
    function fps(key, field) {
        const frames = delta(key, field);
        const ms = delta(key, "timestamp");
        return frames !== null && ms > 0 ? round(frames * 1000 / ms) : null;
    }
    const count = delta("out", "framesEncoded");
    const seconds = delta("out", "totalEncodeTime");
    const bytes = delta("out", "bytesSent");
    const elapsed = delta("out", "timestamp");
    const wait = delta("out", "totalPacketSendDelay");
    const packets = delta("out", "packetsSent");
    const size = entry => entry?.frameWidth && entry.frameHeight ? `${entry.frameWidth}x${entry.frameHeight}` : null;
    return {
        bytes, kbps: bytes !== null && elapsed > 0 ? round(bytes * 8 / elapsed) : null,
        packets, retransmitted: delta("out", "retransmittedPacketsSent"),
        retransmittedBytes: delta("out", "retransmittedBytesSent"),
        lost: delta("input", "packetsLost"), received: delta("input", "packetsReceived"),
        waitMs: wait === null ? null : round(wait * 1000),
        waitPerPacketMs: wait !== null && packets ? round(wait * 1000 / packets) : null,
        framesReceived: delta("input", "framesReceived"), framesDecoded: delta("input", "framesDecoded"),
        framesDropped: delta("input", "framesDropped"), receiveFps: fps("input", "framesReceived"),
        qp: count && delta("out", "qpSum") !== null ? round(delta("out", "qpSum") / count) : null,
        captureFps: fps("source", "frames"), encodeFps: fps("out", "framesEncoded"),
        sendFps: fps("out", "framesSent"), decodeFps: fps("input", "framesDecoded"),
        encodeMs: count && seconds !== null ? round(1000 * seconds / count) : null,
        encoded: size(after.out), decoded: size(after.input),
        encoder: after.out.encoderImplementation ?? null, codec: after.codec ?? null,
        limitation: after.out.qualityLimitationReason ?? null,
        resolutionChanges: delta("out", "qualityLimitationResolutionChanges")
    };
}

function textPattern(ctx) {
    ctx.fillStyle = "#14263b";
    ctx.fillRect(0, 0, 1600, 1000);
    ctx.fillStyle = "#e1e6ef";
    ctx.font = "22px monospace";
    for (let row = 0; row < 25; row++)
        ctx.fillText(`OpenSkydive   ${row}    WebRTC   H.264   0123456789    Synthetic display`, 90, 34 + row * 40);
}

function textQuality() {
    const canvas = document.createElement("canvas");
    canvas.width = 960;
    canvas.height = 120;
    const ctx = canvas.getContext("2d", {willReadFrequently:true});
    ctx.translate(-100, -120);
    textPattern(ctx);
    ctx.resetTransform();
    const reference = ctx.getImageData(0, 0, 960, 120).data;
    return video => {
        const scale = video.videoWidth / 1600;
        ctx.drawImage(video, 100 * scale, 120 * scale, 960 * scale, 120 * scale, 0, 0, 960, 120);
        const pixels = ctx.getImageData(0, 0, 960, 120).data;
        let sum = 0;
        for (let index = 0; index < pixels.length; index += 4)
            for (let channel = 0; channel < 3; channel++)
                sum += (pixels[index + channel] - reference[index + channel]) ** 2;
        return sum / (960 * 120 * 3);
    };
}

function linkSample(send, out) {
    const transport = send.get(out.transportId);
    const pair = send.get(transport?.selectedCandidatePairId);
    const scale = (value, factor) => Number.isFinite(value) ? value * factor : null;
    return {availableKbps:scale(pair?.availableOutgoingBitrate, 0.001),
        rttMs:scale(pair?.currentRoundTripTime, 1000), targetKbps:scale(out.targetBitrate, 0.001)};
}

function stableSummary(parts) {
    const mean = key => {
        const values = parts.map(item => item[key]).filter(Number.isFinite);
        return values.length === parts.length && values.length ?
            Number((values.reduce((sum, value) => sum + value, 0) / values.length).toFixed(3)) : null;
    };
    const mse = mean("mse");
    return {samples:parts.length, availableKbps:mean("availableKbps"), rttMs:mean("rttMs"),
        targetKbps:mean("targetKbps"), kbps:mean("kbps"), sendFps:mean("sendFps"),
        decodeFps:mean("decodeFps"), textPsnrDb:mse > 0 ? Number((10 * Math.log10(65025 / mse)).toFixed(2)) : null};
}

async function measureLoopback(peer, other, video, track, painted, steady) {
    const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
    async function snapshot() {
        const [send, receive] = await Promise.all([peer.getStats(), other.getStats()]);
        const find = (report, type) => [...report.values()].find(entry => entry.type === type && entry.kind === "video");
        const out = find(send, "outbound-rtp");
        const input = find(receive, "inbound-rtp");
        if (!out || !input) throw Error("Missing loopback video stats");
        return {out, input, link:linkSample(send, out), source: send.get(out.mediaSourceId) ?? find(send, "media-source"),
            codec: send.get(out.codecId)?.mimeType, painted: painted()};
    }
    const deadline = performance.now() + 8000;
    while (video.readyState < 2) {
        if (performance.now() > deadline) throw Error("No decoded loopback video");
        await delay(50);
    }
    await delay(steady ? 10000 : 2000);
    const quality = steady ? textQuality() : null;
    const parts = [], groups = new Map();
    const first = await snapshot();
    let previous = first;
    const limits = {}, sizes = new Set();
    const sample = document.createElement("canvas").getContext("2d", {willReadFrequently:true});
    let last, changes = 0;
    for (let index = 0; index < (steady ? 20 : 8); index++) {
        await delay(1000);
        const current = await snapshot();
        const part = rtcSummary(previous, current);
        const sampleSize = `${video.videoWidth}x${video.videoHeight}`;
        const stable = part.encoded === sampleSize && part.decoded === sampleSize &&
            `${previous.out.frameWidth}x${previous.out.frameHeight}` === sampleSize &&
            `${previous.input.frameWidth}x${previous.input.frameHeight}` === sampleSize &&
            !(part.resolutionChanges > 0);
        const key = stable ? sampleSize : "transition";
        const point = {...part, ...current.link, mse:quality?.(video)};
        parts.push(point);
        if (!groups.has(key)) groups.set(key, []);
        groups.get(key).push(point);
        const reason = part.limitation ?? "unknown";
        limits[reason] = (limits[reason] ?? 0) + 1;
        sizes.add(part.encoded);
        sample.drawImage(video, 0, 0, 16, 16, 0, 0, 1, 1);
        const marker = sample.getImageData(0, 0, 1, 1).data[0];
        if (last !== undefined && Math.abs(marker - last) > 8) changes++;
        last = marker;
        previous = current;
    }
    const result = rtcSummary(first, previous);
    const settings = track.getSettings();
    return {...result, source:`${settings.width}x${settings.height}`, hint:track.contentHint,
        paintFps:Number(((previous.painted - first.painted) * 1000 / (previous.out.timestamp - first.out.timestamp)).toFixed(2)),
        link:stableSummary(parts), groups:Object.fromEntries([...groups].map(([key, values]) => [key, stableSummary(values)])),
        limits, sizes:[...sizes], changes};
}

async function startPeer(options, bridge) {
    const peer = new RTCPeerConnection({bundlePolicy: "max-bundle"});
    const channel = peer.createDataChannel("", {negotiated: true, id: 0});
    const canvas = document.createElement("canvas");
    canvas.width = options.stats ? options.width : 640;
    canvas.height = options.stats ? options.height : 480;
    let painted = 0;
    let blue = false;
    function paint() {
        const ctx = canvas.getContext("2d");
        if (options.stats) {
            painted++;
            ctx.setTransform(canvas.width / 1600, 0, 0, canvas.height / 1000, 0, 0);
            textPattern(ctx);
            ctx.fillStyle = "#32d7ab";
            ctx.fillRect(painted * 13 % 1400, 360, 200, 220);
            ctx.fillStyle = `rgb(${32 + painted * 7 % 191},80,100)`;
            ctx.fillRect(0, 0, 80, 80);
            return;
        }
        ctx.fillStyle = "#e1e6ef";
        ctx.fillRect(0, 0, 640, 480);
        ctx.fillStyle = blue ? "blue" : "green";
        ctx.fillRect(...(blue ? [145, 130, 125, 90] : [410, 295, 140, 85]));
    }
    if (options.nativeEncoder) {
        for (let index = 0; index < 60; index++) {
            paint();
            await bridge.synthetic(canvas.toDataURL("image/png").split(",")[1]);
        }
        return;
    }
    const stream = options.pattern ? canvas.captureStream(options.captureRate) :
        await navigator.mediaDevices.getDisplayMedia({video: {displaySurface: "monitor", frameRate: 60}, audio: false});
    if (options.pattern) {
        paint();
        setInterval(paint, 1000 / 60);
    }
    const track = stream.getVideoTracks()[0];
    if (options.motion) track.contentHint = "motion";
    const settings = track.getSettings();
    if (!options.pattern && (settings.displaySurface !== "monitor" ||
        !(settings.width > 0 && settings.height > 0) ||
        Math.abs(settings.width / settings.height - options.width / options.height) > 0.01)) {
        track.stop();
        throw Error("Select the primary monitor");
    }
    const preview = document.createElement("video");
    preview.muted = true;
    preview.srcObject = stream;
    let watchdog, monitorCallback, waiting, deadline;
    let lastFrame = -Infinity;
    let ended = false;
    const stallMs = 2000;
    function stalled() {
        abort(lastFrame === -Infinity ? "Monitor capture: no first frame within 2 seconds" :
            "Monitor capture: no new frame for 2 seconds");
    }
    function clearMonitor() {
        clearTimeout(watchdog);
        if (monitorCallback !== undefined) preview.cancelVideoFrameCallback(monitorCallback);
        waiting?.resolve();
        waiting = undefined;
    }
    function armMonitor() {
        clearTimeout(watchdog);
        const now = performance.now();
        deadline = Math.min(now + stallMs, waiting?.until ?? Infinity);
        watchdog = setTimeout(stalled, Math.max(0, deadline - now));
    }
    function observe(now, metadata) {
        if (ended) return;
        if (performance.now() >= deadline) return stalled();
        const stamp = metadata.captureTime ?? metadata.presentationTime;
        if (Number.isFinite(stamp) && stamp > lastFrame) {
            lastFrame = stamp;
            if (waiting && stamp >= waiting.boundary) {
                waiting.resolve();
                waiting = undefined;
            }
            armMonitor();
        }
        monitorCallback = preview.requestVideoFrameCallback(observe);
    }
    const incoming = new Audio();
    peer.ontrack = event => {
        if (event.track.kind === "audio") {
            incoming.srcObject = new MediaStream([event.track]);
            incoming.play().catch(() => {});
        }
    };
    for (const [kind, codec] of [["audio", "audio/opus"], ["video", "video/H264"]]) {
        const codecs = RTCRtpSender.getCapabilities(kind).codecs.filter(item => item.mimeType === codec);
        if (!codecs.length) throw Error(`Unavailable codec ${codec}`);
        peer.addTransceiver(kind === "video" ? track : kind, {direction: "sendrecv", streams: [stream]})
            .setCodecPreferences(codecs);
    }
    const send = event => channel.send(JSON.stringify({...event, event_id: crypto.randomUUID()}));
    let session;
    let ready = false;
    let pointer = {x: 0, y: 0};
    function nextFrame() {
        if (!options.pattern) return new Promise(resolve => {
            const boundary = performance.now();
            waiting = {resolve, boundary, until: boundary + stallMs};
        });
        return new Promise(resolve => {
            const boundary = performance.now();
            let callback;
            function inspect(now, metadata) {
                if ((metadata.captureTime ?? metadata.presentationTime) < boundary) {
                    callback = preview.requestVideoFrameCallback(inspect);
                    return;
                }
                clearTimeout(timer);
                resolve();
            }
            const timer = setTimeout(() => {
                preview.cancelVideoFrameCallback(callback);
                resolve();
            }, 50);
            callback = preview.requestVideoFrameCallback(inspect);
        });
    }
    const runner = commandRunner({send, nextFrame, timing: options.timing ? bridge.timing : undefined,
        done: () => {
            clearMonitor();
            if (!options.loopback) setTimeout(() => bridge.done(true, "Completed"), 100);
        },
        async perform(command) {
            const frame = track.getSettings();
            if (track.readyState !== "live" || frame.width !== settings.width || frame.height !== settings.height)
                throw Error("Capture changed");
            const cursor = options.pattern ? pointer : await bridge.cursor();
            if (runner.stopped) return false;
            if (!options.pattern && performance.now() >= deadline) throw Error("Monitor capture: stale frame");
            const action = translateCommand(command, cursor, frame, options);
            if (action.type === "finish") {
                if (options.pattern) throw Error("Incomplete test");
                await bridge.action({type: "release"});
                return true;
            }
            if (action.type === "sleep") {
                await new Promise(resolve => setTimeout(resolve, action.ms));
            } else if (!options.pattern) {
                const result = await bridge.action(action);
                if (result?.unsupported) throw Error("Unsupported action");
            } else if (action.type === "move") {
                pointer = action;
            } else if (action.type === "click") {
                const [left, top, width, height] = blue ? [145, 130, 125, 90] : [410, 295, 140, 85];
                if (pointer.x < left || pointer.x >= left + width || pointer.y < top || pointer.y >= top + height)
                    throw Error("Missed target");
                if (blue) return true;
                blue = true;
                paint();
            } else throw Error("Unexpected pattern command");
            return false;
        }
    });
    bridge.interrupt = () => { ended = true; clearMonitor(); runner.interrupt(); };
    function abort(reason) {
        if (ended) return;
        ended = true;
        clearMonitor();
        track.stop();
        try { runner.fail(); } finally { bridge.done(false, reason); }
    }
    track.onended = () => abort("Screen sharing stopped");
    channel.onclose = () => abort("Control disconnected");
    peer.onconnectionstatechange = () => {
        if (["failed", "disconnected", "closed"].includes(peer.connectionState)) abort("Peer disconnected");
    };
    if (options.pattern) await preview.play();
    else {
        const firstFrame = new Promise(resolve => { waiting = {resolve, boundary: -Infinity}; });
        armMonitor();
        monitorCallback = preview.requestVideoFrameCallback(observe);
        preview.play().catch(error => abort(error.message));
        await firstFrame;
        if (ended) return;
    }
    async function handle(event) {
        if (event.type === "error") throw Error(event.error?.message || "Session error");
        if (event.type === "session.created") {
            if (ready || event.session.id !== session) throw Error("Session mismatch");
            ready = true;
            send({type: "input.text.append", source: "typed", text: options.task});
        }
        if (!ready || event.type !== "computer.commands") return;
        await runner.accept(event.updates);
    }
    channel.onmessage = event => {
        Promise.resolve().then(() => handle(JSON.parse(event.data))).catch(error => abort(error.message));
    };
    await peer.setLocalDescription(await peer.createOffer());
    async function gathered(connection) {
        if (connection.iceGatheringState !== "complete") {
            await new Promise(resolve => {
                connection.onicegatheringstatechange = () => {
                    if (connection.iceGatheringState === "complete") resolve();
                };
                setTimeout(resolve, 3000);
            });
        }
        return connection.localDescription;
    }
    const offer = await gathered(peer);
    if (ended) return;
    if (options.loopback) {
        session = "local";
        const other = new RTCPeerConnection({bundlePolicy: "max-bundle"});
        const control = other.createDataChannel("", {negotiated: true, id: 0});
        const video = document.createElement("video");
        video.muted = true;
        other.ontrack = event => {
            if (event.track.kind !== "video") return;
            video.srcObject = new MediaStream([event.track]);
            video.play().catch(error => bridge.done(false, error.message));
        };
        if (options.stats) {
            await other.setRemoteDescription(offer);
            await other.setLocalDescription(await other.createAnswer());
            const answer = await gathered(other);
            await peer.setRemoteDescription(options.start12 ? loopbackStartRate(answer) : answer);
            const sender = peer.getSenders().find(item => item.track === track);
            if (options.maintain) {
                const params = sender.getParameters();
                params.degradationPreference = "maintain-resolution";
                await sender.setParameters(params);
            }
            const preference = sender.getParameters().degradationPreference ?? null;
            const result = await measureLoopback(peer, other, video, track, () => painted, options.steady);
            bridge.done(result.changes > 0 && result.sendFps > 0 && result.decodeFps > 0 &&
                result.codec?.toLowerCase() === "video/h264",
                JSON.stringify({captureRate:options.captureRate, start12:options.start12, preference, ...result}));
            return;
        }
        control.onopen = () => control.send(JSON.stringify({type: "session.created", session: {id: session}}));
        const sample = document.createElement("canvas").getContext("2d");
        let receipts = 0;
        control.onmessage = async event => {
            const message = JSON.parse(event.data);
            if (message.type === "computer.command.results") {
                const result = message.results[0];
                if (result.command_id !== String(receipts++) || result.status !== "succeeded" ||
                    !Number.isFinite(result.timestamp)) return bridge.done(false, "Receipt mismatch");
                if (receipts === 4) return bridge.done(true, "H264 decoded both targets, four receipts");
                if (receipts % 2) return;
            } else if (message.type !== "input.text.append") return;
            const [left, top] = receipts ? [207, 175] : [480, 337];
            const deadline = performance.now() + 6000;
            function inspect() {
                sample.drawImage(video, 0, 0, 160, 120);
                const pixel = sample.getImageData(left >> 2, top >> 2, 1, 1).data;
                if (pixel[receipts ? 2 : 1] - pixel[0] < 70) {
                    if (performance.now() < deadline) video.requestVideoFrameCallback(inspect);
                    return;
                }
                clearTimeout(timeout);
                const commands = [{type: "computer.move", x: {absolute: left}, y: {absolute: top}}, {type: "computer.click"}];
                control.send(JSON.stringify({type: "computer.commands", updates: commands.map((command, index) =>
                    ({command, command_id: String(receipts + index), op: "ready"}))}));
                return;
            }
            const timeout = setTimeout(() => bridge.done(false, "No decoded target"), 6000);
            if (video.readyState >= 2) inspect();
            else video.requestVideoFrameCallback(inspect);
        };
        await other.setRemoteDescription(offer);
        await other.setLocalDescription(await other.createAnswer());
        await peer.setRemoteDescription(await gathered(other));
    } else {
        const answer = await bridge.signal({session: {type: "skydive", computer: {
            platform: "windows", reasoning_effort: "medium", command_extensions: [], keyboard: {keys: []},
            timing: {sleep_mode: "relative", client_monotonic: true, client_action_freshness: false}
        }}, transport: {type: "webrtc", dcid: 0, sdp: offer.sdp}});
        if (ended) return;
        session = answer.session.id;
        if (!session || answer.transport.type !== "webrtc") throw Error("Bad answer");
        await peer.setRemoteDescription({type: "answer", sdp: answer.transport.sdp});
    }
}
