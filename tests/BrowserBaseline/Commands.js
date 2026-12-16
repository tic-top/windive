function translateCommand(command, cursor, frame, screen) {
    function axis(value, position, pixels, extent) {
        if (!Number.isSafeInteger(position) || position < 0 || position >= extent ||
            !Number.isSafeInteger(pixels) || pixels < 1 || !Number.isSafeInteger(extent)) throw Error("Invalid screen");
        const absolute = value?.absolute;
        const relative = value?.relative;
        if ((absolute === undefined) === (relative === undefined) ||
            !Number.isSafeInteger(absolute ?? relative)) throw Error("Invalid axis");
        if (relative === 0) return position;
        const pixel = absolute ?? Math.floor(position * pixels / extent) + relative;
        if (pixel < 0 || pixel >= pixels) throw Error("Outside screen");
        return Math.floor((pixel + 0.5) * extent / pixels);
    }
    function wheel(value) {
        if (!Number.isSafeInteger(value)) throw Error("Invalid scroll");
        return Math.max(-1600, Math.min(1600, value));
    }
    switch (command.type) {
        case "computer.move":
            return {type: "move", x: axis(command.x, cursor.x, frame.width, screen.width),
                y: axis(command.y, cursor.y, frame.height, screen.height)};
        case "computer.click":
            return {type: "click", x: cursor.x, y: cursor.y, button: command.button ?? "left"};
        case "computer.scroll":
            return {type: "scroll", x: cursor.x, y: cursor.y, scroll_x: wheel(command.dx), scroll_y: -wheel(command.dy)};
        case "computer.drag":
            return {type: "drag", button: command.button ?? "left"};
        case "computer.hold":
            return {type: "hold", key: command.key};
        case "computer.release":
            return {type: "release"};
        case "computer.press":
        case "computer.hotkey": {
            const name = command.key ?? command.name ?? command.character;
            if (typeof name !== "string" || !name) throw Error("Missing key");
            return {type: "keypress", keys: name.split("+").map(key => key.trim())};
        }
        case "computer.text":
        case "computer.type":
            if (typeof command.text !== "string" || !command.text.length) throw Error("Missing text");
            return {type: "type", text: command.text};
        case "computer.sleep":
            if (!Number.isSafeInteger(command.ms)) throw Error("Invalid delay");
            return {type: "sleep", ms: Math.max(0, Math.min(5000, command.ms))};
        case "computer.stop":
        case "computer.hangup":
        case "computer.task.finish":
            return {type: "finish"};
        default: throw Error("Unsupported command");
    }
}

function captureAgeMs(ntp, receivedUnixMs) {
    const epochOffset = 2208988800000;
    if (!Number.isSafeInteger(ntp) || ntp < epochOffset) return null;
    const age = receivedUnixMs - (ntp - epochOffset);
    return age < 0 ? null : age;
}

function commandRunner({send, perform, nextFrame, done, timing}) {
    const seen = new Set();
    const pending = new Set();
    let queue = Promise.resolve();
    let stopped = false;
    let dragging = false;
    let holding = false;
    function receipt(id, code) {
        if (!pending.delete(id)) return;
        const result = code ? {command_id: id, status: "skipped", code} :
            {command_id: id, status: "succeeded", timestamp: performance.now()};
        send({type: "computer.command.results", results: [result]});
    }
    function stop(code) {
        stopped = true;
        for (const id of pending) receipt(id, code);
    }
    function accept(updates) {
        if (stopped) return queue;
        const received = performance.now();
        const receivedUnixMs = Date.now();
        for (const update of updates) {
            const id = update.command_id;
            if (update.op !== "ready" || typeof id !== "string" || !id || seen.has(id)) continue;
            if (seen.size >= 100) {
                stop("unsupported");
                throw Error("Command limit reached");
            }
            seen.add(id);
            pending.add(id);
            const age = captureAgeMs(update.input_video_capture_ntp_ms, receivedUnixMs);
            queue = queue.then(async () => {
                if (stopped) return;
                const started = performance.now();
                let finish, performed;
                try {
                    const type = update.command.type;
                    if (dragging && (type === "computer.click" || type === "computer.drag"))
                        throw Error("Already dragging");
                    finish = await perform(update.command);
                    performed = performance.now();
                    if (type === "computer.drag") dragging = true;
                    if (type === "computer.hold") holding = true;
                    if (type === "computer.release") dragging = holding = false;
                    if (!stopped && !finish && pending.size === 1 && !dragging && !holding &&
                        type !== "computer.move" && type !== "computer.sleep") await nextFrame();
                } catch (error) {
                    if (stopped) return;
                    stop("unsupported");
                    throw error;
                }
                if (stopped) return;
                const completed = performance.now();
                receipt(id);
                timing?.({captureAgeMs:age, queueMs:started - received,
                    performMs:performed - started, frameWaitMs:completed - performed});
                if (finish) {
                    stop("unsupported");
                    done();
                }
            });
        }
        return queue;
    }
    return {accept, interrupt: () => stop("user_input"), fail: () => stop("unsupported"), get stopped() { return stopped; }};
}
