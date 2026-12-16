import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
import {runInThisContext} from "node:vm";

const source = readFileSync(new URL("./Commands.js", import.meta.url), "utf8");
const {translateCommand, commandRunner, captureAgeMs} = runInThisContext(`(() => {${source}\nreturn {translateCommand, commandRunner, captureAgeMs}})()`);
assert.equal(captureAgeMs(0, 1700000000000), null);
assert.equal(captureAgeMs(undefined, 1700000000000), null);
assert.equal(captureAgeMs(1700000000000, 1700000000000), null);
assert.equal(captureAgeMs(3908988799983, 1700000000000), 17);
assert.equal(captureAgeMs(3908988800001, 1700000000000), null);
const frame = {width: 1600, height: 1000};
const screen = {width: 2560, height: 1600};
const cursor = {x: 800, y: 400};
const translate = (type, fields = {}) => translateCommand({type: `computer.${type}`, ...fields}, cursor, frame, screen);
assert.deepEqual(translate("move", {x: {relative: 20}, y: {relative: 0}}), {type:"move", x:832, y:400});
assert.deepEqual(translate("move", {x: {absolute: 1599}, y: {absolute: 999}}), {type:"move", x:2559, y:1599});
for (const axis of [{absolute:1600}, {relative:-501}, {absolute:1.5}, {absolute:0,relative:1}, {}])
    assert.throws(() => translate("move", {x:axis, y:{absolute:0}}));
assert.deepEqual(translate("scroll", {dx:0, dy:-120}), {type:"scroll", x:800, y:400, scroll_x:0, scroll_y:120});
assert.deepEqual(translate("text", {text:"sample"}), {type:"type", text:"sample"});
assert.deepEqual(translate("hotkey", {name:"ctrl+a"}).keys, ["ctrl","a"]);
assert.deepEqual(translate("press", {character:"a"}).keys, ["a"]);
assert.equal(translate("sleep", {ms:6000}).ms, 5000);
assert.equal(translate("sleep", {ms:-10}).ms, 0);
assert.throws(() => translate("unknown"));

function update(command, index) {
    return {command_id:String(index), op:"ready", command};
}
function fixture(nextFrame = async () => {}) {
    const actions = [], receipts = [];
    const runner = commandRunner({
        send(event) {
            assert.equal(event.type, "computer.command.results");
            receipts.push(event.results[0]);
        },
        perform(command) {
            const action = translateCommand(command, cursor, frame, screen);
            actions.push(action);
            return action.type === "finish";
        },
        nextFrame, done() {}
    });
    return {actions, receipts, runner};
}
const sequence = [
    {type:"computer.click"}, {type:"computer.click"}, {type:"computer.drag",button:"left"},
    {type:"computer.move",x:{absolute:200},y:{absolute:150}}, {type:"computer.release"},
    {type:"computer.hold",key:"shift"}, {type:"computer.press",key:"tab"}, {type:"computer.release"},
    {type:"computer.task.finish"}, {type:"computer.click"}
].map(update);
const normal = fixture();
await normal.runner.accept([{...sequence[0],op:"delta"}, sequence[0], ...sequence]);
assert.deepEqual(normal.actions.map(action => action.type),
    ["click","click","drag","move","release","hold","keypress","release","finish"]);
assert.equal(normal.actions[5].key, "shift");
assert.deepEqual(normal.actions[6].keys, ["tab"]);
assert.deepEqual(normal.receipts.map(result => result.command_id), sequence.map(item => item.command_id));
assert.ok(normal.receipts.slice(0,9).every(result => result.status === "succeeded" && Number.isFinite(result.timestamp)));
assert.equal(normal.receipts[9].status, "skipped");
let resume;
const barrier = new Promise(resolve => { resume = resolve; });
const cancelled = fixture(() => barrier);
const pending = cancelled.runner.accept([sequence[0]]);
await new Promise(resolve => setImmediate(resolve));
assert.equal(cancelled.receipts.length, 0);
const queued = cancelled.runner.accept(sequence.slice(2,4));
cancelled.runner.interrupt();
resume();
await Promise.all([pending, queued]);
assert.equal(cancelled.actions.length, 1);
assert.equal(cancelled.receipts.length, 3);
assert.ok(cancelled.receipts.every(result => result.code === "user_input" && !("timestamp" in result)));
let waits = 0;
const batched = fixture(() => { waits++; });
await batched.runner.accept(sequence.slice(0,2));
assert.equal(waits, 1);
await batched.runner.accept(sequence.slice(2,4));
assert.equal(waits, 1);
await batched.runner.accept([sequence[4]]);
assert.equal(waits, 2);
await batched.runner.accept(sequence.slice(5,7));
assert.equal(waits, 2);
await batched.runner.accept([sequence[7]]);
assert.equal(waits, 3);
const dragging = fixture();
await assert.rejects(dragging.runner.accept([sequence[2], sequence[1]]));
assert.equal(dragging.actions.length, 1);
const interrupted = fixture();
await interrupted.runner.accept([sequence[2]]);
interrupted.runner.interrupt();
await interrupted.runner.accept(sequence.slice(3,5));
assert.equal(interrupted.actions.length, 1);
const invalid = fixture();
await assert.rejects(invalid.runner.accept([update({type:"computer.unknown"}, 0), sequence[1]]));
assert.deepEqual(invalid.receipts.map(result => result.code), ["unsupported", "unsupported"]);
const limit = fixture();
assert.throws(() => limit.runner.accept(Array.from({length:101}, (_, index) => update(sequence[0].command,index))));
assert.equal(limit.receipts.length, 100);
assert.equal(limit.actions.length, 0);
console.log("PASS coordinates, action mapping, order, deduplication, frame barrier, interruption, receipts, limit");
