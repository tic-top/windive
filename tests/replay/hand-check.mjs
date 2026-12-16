// Hands-on check of pointer hover, wheel distance and the model arrow on a real desktop, played by the
// replay gateway (node tests/replay/gateway.mjs --script tests/replay/hand-check.mjs). A person runs it in person:
// tests/replay/hand-check.ps1 (Windows) or tests/replay/hand-check.sh (macOS); what to watch is in clients/windows/README.md.
//
// The gateway serves `page` on /; the page reports where its viewport is on screen (POST /layout), so
// targets given as viewport fractions become frame pixels of the client's latest frame.

/** Targets as [x, y] fractions of the page's viewport; the page draws the same table. */
export const targets = {
  B1: [0.10, 0.24], B2: [0.28, 0.24], B3: [0.46, 0.24], B4: [0.64, 0.24],
  scroll: [0.20, 0.66], Final: [0.70, 0.66],
  ...Object.fromEntries([1, 2, 3, 4, 5, 6, 7, 8].map((n) => [`T${n}`, [0.06 + (n - 1) * 0.095, 0.86]])),
};
const HOVER_PAUSE_MS = 250; // under the 350 ms idle return: the pointer must stay with the model
const IDLE_MS = 1500; // over 350 ms: the pointer goes back to the user
const WALK_PAUSE_MS = 900; // with the move about 1 s a step: time to move the mouse at T3
/** Where the OpenSkydive control window goes (viewport fractions: left, top, right, bottom): no target
 *  is under it. A window over a target takes its hover (run 2: B1, B2 under the control window). */
export const parking = [0.08, 0.31, 0.74, 0.595];

/** Frame pixel of a target: viewport fraction → screen fraction (page layout) → frame. */
function point(name, { size, layout }) {
  if (!size) throw new Error("no frame size yet (no SPS from the client)");
  const [fx, fy] = targets[name];
  const l = layout ?? { x: 0, y: 0, width: 1, height: 1, screenWidth: 1, screenHeight: 1 };
  const clamp = (v, max) => Math.min(max - 1, Math.max(0, Math.round(v)));
  return { x: clamp(((l.x + fx * l.width) / l.screenWidth) * size.width, size.width),
           y: clamp(((l.y + fy * l.height) / l.screenHeight) * size.height, size.height) };
}

let ids = 0;
const batch = (seq, commands) => ({
  type: "computer.commands", batch_seq: seq,
  updates: commands.map((command) => ({ command, command_id: `cmd_hand_check_${seq}_${++ids}`, input_video_capture_ntp_ms: 0, op: "ready" })),
});
// Which target each move goes to, for the page's verdict (GET /status `commands[].target`); not sent.
const names = new WeakMap();
export const targetOf = (command) => names.get(command) ?? null;
const move = (name, ctx) => {
  const { x, y } = point(name, ctx);
  const command = { type: "computer.move", x: { absolute: x }, y: { absolute: y } };
  names.set(command, name);
  return command;
};
const sleep = (ms) => ({ type: "computer.sleep", ms });

export const steps = [
  { delay: 0.2, phase: "准备：松开鼠标，手离开触控板，3 秒后模型开始移动",
    build: () => ({ type: "input.accepted", client_event_id: "", delivery: "inference_transport" }) },
  { delay: 3, build: (ctx) => batch(1, [
    move("B1", ctx), sleep(HOVER_PAUSE_MS), move("B2", ctx), sleep(HOVER_PAUSE_MS),
    move("B3", ctx), sleep(HOVER_PAUSE_MS), move("B4", ctx), sleep(HOVER_PAUSE_MS),
    move("scroll", ctx), { type: "computer.scroll", dx: 0, dy: -120 }, sleep(IDLE_MS),
    move("Final", ctx), sleep(IDLE_MS),
  ]) },
  { delay: 4, phase: "接管：模型每秒走一格 T1–T8；走到 T3 时两指在触控板上轻轻滚一下（没有触控板就动一下鼠标），然后松手",
    build: (ctx) => batch(2, Object.keys(targets).filter((name) => name.startsWith("T"))
      .flatMap((name, i) => (i ? [sleep(WALK_PAUSE_MS), move(name, ctx)] : [move(name, ctx)]))) },
  { delay: 2.5, phase: "结束：核对下方结论，然后关掉 OpenSkydive 窗口", close: true },
];

/** The verdict rows from the gateway's `status` (GET /status: every command with the Date.now() ms it was sent and
 *  its result arrived, and the NACK arrival times) and the page's records `seen` (mouseenters, pointer jumps and
 *  leaves, mousemoves, wheels, all Date.now() ms; target boxes in viewport pixels). null while nothing was sent.
 *  The page runs it live and `--judge` runs it on page.jsonl afterwards, so it uses nothing outside itself. */
export function judge(status, seen) {
  const commands = status.commands ?? [];
  const first = commands[0];
  if (!first) return null;
  const since = (t) => (t == null ? "—" : Math.round(t) + " ms");
  const after = (list, from, to = Infinity) => list.filter((r) => r.t > from && r.t <= to);
  const one = commands.filter((c) => c.batch === 1), walk = commands.filter((c) => c.batch === 2);
  const at = one.findIndex((c) => c.type === "computer.scroll");
  const scroll = one[at], beforeScroll = one[at - 1], idle = one[at + 1], final = one[at + 2], finalIdle = one[at + 3];
  const jumps = seen.jumps ?? [], moves = seen.moves ?? [], entered = seen.entered ?? [], wheels = seen.wheels ?? [];
  const leaves = jumps.filter((j) => j.how === "leave");

  // Hover: every target a move went to (status succeeded) is entered, in command order, after the first model
  // command. Entries on the way are allowed (Final → T1 passes T2; after a handback the next move starts from the
  // model's last target). An entry is a mouseenter, or the reported path crossing into a box between two
  // mousemoves under 60 ms apart (a fast step can jump over a box edge).
  const crossed = [];
  for (let k = 1; k < moves.length; k++) {
    const a = moves[k - 1], b = moves[k];
    if (b.t - a.t > 60) continue;
    for (const [name, [l, t, r, bottom]] of Object.entries(seen.rects ?? {})) {
      const inside = (x, y) => x >= l && x <= r && y >= t && y <= bottom;
      if (inside(a.x, a.y)) continue;
      for (let s = 1; s <= 16; s++) {
        if (inside(a.x + ((b.x - a.x) * s) / 16, a.y + ((b.y - a.y) * s) / 16)) { crossed.push({ name, t: b.t }); break; }
      }
    }
  }
  const entries = [...after(entered, first.sentMs), ...after(crossed, first.sentMs)].sort((p, q) => p.t - q.t);
  const moved = commands.filter((c) => c.type === "computer.move" && c.target && c.target !== "scroll");
  const order = [], missing = [];
  let from = first.sentMs;
  for (const c of moved.filter((c) => c.status === "succeeded")) {
    const e = entries.find((e) => e.name === c.target && e.t >= from);
    if (e) { from = e.t; order.push(c.target); } else missing.push(c);
  }
  // A missed target with the pointer off the page meanwhile (a leave, or no page event at all) was under a window.
  const offPage = (c) => {
    const i = commands.indexOf(c), start = i > 0 && commands[i - 1].resultMs ? commands[i - 1].resultMs : c.sentMs, end = c.resultMs + 300;
    return after(leaves, start, end).length > 0 || [entered, moves, jumps].every((list) => after(list, start, end).length === 0);
  };
  const covered = missing.filter(offPage).map((c) => c.target);
  // Jump-back: while the model holds the pointer (B1 to the scroll point, 250 ms rests under the 350 ms idle
  // return), the pointer goes back to the user: after a pause over 300 ms, it lands where the user left it, or
  // leaves the page (the user's pointer is on another window). The handbacks between the 1 s T-steps are expected.
  const user = [...moves, ...jumps.filter((j) => j.how !== "leave")].filter((m) => m.t <= first.sentMs).sort((p, q) => p.t - q.t).at(-1);
  const holdFrom = one[0]?.resultMs, holdTo = beforeScroll?.resultMs;
  const back = holdFrom && holdTo ? jumps.filter((j) => j.t > holdFrom && j.t <= holdTo && j.t - j.prevT > 300 &&
    (j.how === "leave" || !user || Math.hypot(j.x - user.x, j.y - user.y) < 40)).length : 0;
  const hover = moved.length && moved.every((c) => c.resultMs) ? missing.length === 0 && back === 0 : null;

  // Scroll: the model's wheel events are the ones between the move to the scroll point and the scroll's result
  // (+100 ms for the page to see it); other wheel events before the walk are someone else's (the walk's own are
  // the takeover's).
  const win = scroll?.resultMs ? [beforeScroll?.resultMs ?? scroll.sentMs, scroll.resultMs + 100] : null;
  const model = win ? wheels.filter((w) => w.t >= win[0] && w.t <= win[1]) : [];
  const other = after(wheels, first.sentMs, walk[0]?.sentMs ?? Infinity).filter((w) => !model.includes(w));
  const sum = (list) => Math.round(list.reduce((n, w) => n + (w.deltaMode === 0 ? w.deltaY : NaN), 0));
  const modelPx = win ? sum(model) : null;
  // Return: the first jump or leave after the model's scroll (before the move to Final), and after Final;
  // idle counts from the model's last pointer action the page saw (its wheel event or last mousemove).
  // A jump within 150 ms of the previous mousemove is a step of the model's own motion, not a return.
  const scrollT = model[0]?.t ?? scroll?.resultMs;
  const r1 = scrollT && idle?.resultMs ? after(jumps, scrollT, idle.resultMs).find((j) => j.t - Math.max(j.prevT, scrollT) > 150) : null;
  const r2 = final?.resultMs ? after(jumps, final.resultMs, (finalIdle?.resultMs ?? Infinity) + 200).find((j) => j.t - j.prevT > 150) : null;
  const idle1 = r1 ? r1.t - Math.max(r1.prevT, scrollT) : null, idle2 = r2 ? r2.t - r2.prevT : null;
  const inRange = (ms) => ms != null && ms >= 300 && ms <= 700;
  const returned = idle?.resultMs && finalIdle?.resultMs ? inRange(idle1) && inRange(idle2) : null;
  // Takeover: after the user's NACK during the walk, the rest of the walk is skipped:user_input (the client
  // sends those receipts with the NACK) and no T target is entered any more. A touchpad scroll shows as wheel
  // events in the walk; on both clients it must pause and NACK like a mouse.
  const nack = (status.nackMs ?? []).find((t) => walk[0] && t > walk[0].sentMs);
  const skipped = walk.filter((c) => c.code === "user_input" && nack && c.resultMs >= nack - 1000);
  const done = walk.length > 0 && walk.every((c) => c.resultMs);
  const lastWalk = Math.max(...walk.map((c) => c.resultMs ?? -Infinity));
  const tAfter = nack ? after(entered, nack + 100).filter((e) => e.name.startsWith("T")).map((e) => e.name) : [];
  const takeover = nack ? skipped.length > 0 && tAfter.length === 0 : done ? false : null;
  const walkCounts = walk.reduce((n, c) => { const k = c.status ? (c.code ? c.status + ":" + c.code : c.status) : "pending"; n[k] = (n[k] ?? 0) + 1; return n; }, {});
  const walkWheels = walk[0] ? after(wheels, walk[0].sentMs, nack ? nack + 200 : Infinity).length : 0;
  return { rows: [
    [hover, "悬停：依次进入 " + (order.join(" → ") || "—") +
       (missing.length ? "；没进入 " + missing.map((c) => c.target).join("、") : "") +
       (covered.length ? "（" + covered.join("、") + " 时指针不在页面上：被窗口挡住，把 OpenSkydive 控制窗拖进虚线框重跑）" : "") +
       (back ? "；中途跳回 " + back + " 次" : "")],
    [modelPx == null ? null : modelPx >= 110 && modelPx <= 130 && model.length === 1,
     "滚动：模型 " + (modelPx ?? "—") + " px（" + model.length + " 个 wheel 事件" +
       (model.length ? "，deltaMode " + [...new Set(model.map((w) => ["px", "line", "page"][w.deltaMode]))].join("/") : "") + "，要 1 个、110–130 px）" +
       (model.length > 1 ? "（模型滚动时混进了别的滚轮输入，手离开触控板重跑）" : "") +
       (other.length ? "；其他滚轮 " + other.length + " 个 " + sum(other) + " px（触控板？手离开触控板）" : "")],
    [returned, "交还：滚动后 " + (r1 ? since(idle1) : "未见") + "，终点后 " + (r2 ? since(idle2) : "未见") + "（要 300–700 ms）"],
    [takeover, "接管：第 2 批 " + JSON.stringify(walkCounts) + "，NACK " + (nack ? "在第 2 批开始后 " + since(nack - walk[0].sentMs) : "未见") +
       (nack ? "，之后 skipped:user_input " + skipped.length + " 条" + (tAfter.length ? "，仍进入 " + tAfter.join(" ") : "") : "") +
       (walkWheels ? (nack ? "；由滚动接管（" : "；走动中有滚动但没有接管（") + walkWheels + " 个 wheel 事件）" : "") +
       (!nack && done && !walkWheels ? "（走完才动：走到 T3 时滚一下触控板或动鼠标）" : "") +
       (nack && lastWalk < nack - 1000 ? "（NACK 在走完之后）" : "")],
  ] };
}

export const page = `<!doctype html>
<html lang="zh"><head><meta charset="utf-8"><title>OpenSkydive 手动检查</title>
<style>
html,body{margin:0;font:14px system-ui,"Microsoft YaHei",sans-serif;background:#fff}
#ruler{position:absolute;left:0;top:0;width:44px;height:8000px;
  background:repeating-linear-gradient(to bottom,#999 0 1px,transparent 1px 10px),
             repeating-linear-gradient(to bottom,#000 0 2px,transparent 2px 100px);
  background-size:12px 100%,26px 100%;background-repeat:no-repeat}
.mark{position:absolute;left:28px;font-size:10px;color:#333;transform:translateY(-50%)}
#line{position:fixed;left:0;width:80px;top:50vh;border-top:2px solid red}
#top{position:fixed;left:60px;right:22vw;top:0;height:18vh;background:#f4f4f4;padding:6px 12px;box-sizing:border-box;
  border-bottom:1px solid #ccc;overflow:hidden}
#phase{font-size:20px;font-weight:600;margin-bottom:4px}
#verdict div{white-space:nowrap}
#y{position:fixed;left:84px;top:50vh;transform:translateY(-50%);color:red;font-size:12px}
#log{position:fixed;right:0;top:0;width:22vw;height:100vh;overflow:auto;background:#111;color:#ddd;
  font:12px ui-monospace,Consolas,monospace;padding:6px;box-sizing:border-box;white-space:pre-wrap;margin:0}
.t{position:fixed;width:12vw;height:11vh;display:flex;align-items:center;justify-content:center;transform:translate(-50%,-50%);
  border:2px solid #446;border-radius:8px;background:#e8ecf8;font-size:20px;user-select:none}
.t.small{width:7vw;height:8vh}
.t:hover{background:#ffcf40;border-color:#a60}
.t.seen{outline:3px solid #2a2}
#park{position:fixed;left:${parking[0] * 100}vw;top:${parking[1] * 100}vh;width:${(parking[2] - parking[0]) * 100}vw;
  height:${(parking[3] - parking[1]) * 100}vh;border:2px dashed #bbb;box-sizing:border-box;color:#aaa;font-size:16px;
  display:flex;align-items:flex-end;justify-content:center;padding:6px;pointer-events:none}
#spot{position:fixed;transform:translate(-50%,-50%);color:#888;font-size:13px;border:1px dashed #aaa;padding:10px}
</style></head><body>
<div id="ruler"></div><div id="line"></div><div id="park">OpenSkydive 控制窗放这里，别挡住方块</div>
<div id="top"><div id="phase">等待 OpenSkydive：把控制窗拖进中间的虚线框，选显示器，点 Share 和 Send，然后松开鼠标、手离开触控板</div><div id="verdict"></div><div id="y"></div></div>
<pre id="log"></pre>
<script>
const targets = ${JSON.stringify(targets)};
const $ = (id) => document.getElementById(id);
history.scrollRestoration = "manual";
let rest = 0; // scrollY before the next wheel burst
for (let y = 0; y < 8000; y += 100) {
  const m = document.createElement("div"); m.className = "mark"; m.style.top = y + "px"; m.textContent = y; $("ruler").append(m);
}
for (const [name, [x, y]] of Object.entries(targets)) {
  const el = document.createElement("div");
  el.style.left = x * 100 + "vw"; el.style.top = y * 100 + "vh";
  if (name === "scroll") { el.id = "spot"; el.textContent = "滚动点"; document.body.append(el); continue; }
  el.className = name.startsWith("T") ? "t small" : "t"; el.textContent = name === "Final" ? "终点" : name; el.dataset.name = name;
  el.addEventListener("mouseenter", () => enter(name, el));
  document.body.append(el);
}
const post = (route, record) => fetch(route, { method: "POST", body: JSON.stringify(record) }).catch(() => {});
const stamp = () => Math.round(performance.now()); // ms since the page loaded
function log(text) {
  $("log").textContent += String(stamp()).padStart(6) + " ms  " + text + "\\n";
  $("log").scrollTop = 1e9;
  post("/log", { kind: "log", t: stamp(), text });
}
function layout() {
  const full = Math.abs(innerWidth - screen.width) < 2 && Math.abs(innerHeight - screen.height) < 2;
  const border = Math.max(0, (outerWidth - innerWidth) / 2);
  const l = full ? { x: 0, y: 0 } : { x: screenX + border, y: screenY + outerHeight - innerHeight - border };
  Object.assign(l, { width: innerWidth, height: innerHeight, screenWidth: screen.width, screenHeight: screen.height, full });
  post("/layout", l);
  $("phase").dataset.full = full;
}
addEventListener("load", () => { scrollTo(0, 3000); rest = scrollY; layout(); });
addEventListener("resize", layout);

// Everything is kept with its wall-clock time (Date.now(), the gateway's clock on this machine) and judged
// against the command times the gateway reports (/status) by judge() below, the same function
// \`node tests/replay/hand-check.mjs --judge <out>\` runs on <out>/page.jsonl and <out>/status.json afterwards.
// Records go to the gateway (/log, page.jsonl) in batches.
const seen = { entered: [], jumps: [], moves: [], wheels: [], rects: {} };
let outbox = [];
const keep = (what, record) => { outbox.push({ what, ...record }); return record; };
function flush() {
  if (outbox.length) post("/log", { kind: "records", t: stamp(), list: outbox });
  outbox = [];
}
let lastMove = null;
const wall = () => Date.now();
function boxes() {
  const rects = {};
  for (const el of document.querySelectorAll(".t")) {
    const r = el.getBoundingClientRect();
    rects[el.dataset.name] = [r.left, r.top, r.right, r.bottom].map(Math.round);
  }
  seen.rects = rects;
  keep("rects", { t: wall(), rects });
}
addEventListener("load", boxes);
addEventListener("resize", boxes);
function enter(name, el) {
  const prev = seen.entered.at(-1);
  seen.entered.push(keep("enter", { name, t: wall() }));
  el.classList.add("seen");
  log("进入 " + name + (prev ? "（距进入 " + prev.name + " " + (wall() - prev.t) + " ms）" : ""));
  verdict();
}
function jumped(how, x, y) {
  seen.jumps.push(keep("jump", { t: wall(), how, x, y, prevT: lastMove ? lastMove.t : -Infinity }));
  log((how === "leave" ? "指针离开页面" : "指针跳到 (" + x + "," + y + ")") + (lastMove ? "，距上一个 mousemove " + (wall() - lastMove.t) + " ms" : ""));
  verdict();
}
addEventListener("mousemove", (e) => {
  if (lastMove && Math.hypot(e.clientX - lastMove.x, e.clientY - lastMove.y) > 60) jumped("jump", e.clientX, e.clientY);
  lastMove = { x: e.clientX, y: e.clientY, t: wall() };
  seen.moves.push(keep("move", lastMove));
});
document.documentElement.addEventListener("mouseleave", () => jumped("leave"));
// Wheel: every event is kept for the verdict; the log shows each burst's scrollY change once it settles
// (Chromium animates, so the baseline is where the page rested before the burst).
let burst = null, settle = 0;
const later = () => { clearTimeout(settle); settle = setTimeout(settled, 900); };
addEventListener("wheel", (e) => {
  seen.wheels.push(keep("wheel", { t: wall(), deltaY: e.deltaY, deltaMode: e.deltaMode }));
  burst ??= { deltas: [] };
  burst.deltas.push(+e.deltaY.toFixed(2) + ["px", "line", "page"][e.deltaMode]);
  later();
}, { passive: true });
addEventListener("scroll", () => {
  $("y").textContent = "scrollY " + Math.round(scrollY);
  if (burst || scrollY !== rest) { burst ??= { deltas: [] }; later(); }
});
function settled() {
  log("滚动 " + Math.round(scrollY - rest) + " px（wheel deltaY " + (burst.deltas.join(" ") || "—") + "）");
  rest = scrollY;
  burst = null;
  verdict();
}
let status = {};
async function poll() {
  flush();
  try {
    status = await (await fetch("/status", { cache: "no-store" })).json();
    if (status.phase) $("phase").textContent = status.phase;
  } catch { $("phase").textContent = "网关已退出：核对下方结论"; return; }
  verdict();
  setTimeout(poll, 300);
}
poll();

${judge.toString()}

let reported = "";
function verdict() {
  const mark = (ok) => (ok == null ? "…" : ok ? "✓" : "✗");
  const judged = judge(status, seen);
  const rows = judged ? judged.rows.map(([ok, text]) => mark(ok) + " " + text) : ["… 等待模型的第一条命令"];
  if ($("phase").dataset.full === "false") rows.push("! 页面不是全屏，坐标按窗口位置估算；按 F11 更准");
  $("verdict").innerHTML = rows.map(() => "<div></div>").join("");
  [...$("verdict").children].forEach((d, k) => (d.textContent = rows[k]));
  const text = rows.join(" | ");
  if (text !== reported) { reported = text; post("/log", { kind: "verdict", t: stamp(), text }); }
}
verdict();
</script></body></html>
`;

// node tests/replay/hand-check.mjs --summary <out>: the client's own diagnostics from <out>/client/events.jsonl
// (SKYDIVE_TRACE, set by hand-check.ps1): wheel deltas sent, handback decisions, physical input by device.
if (process.argv[2] === "--summary") {
  const fs = await import("node:fs");
  const file = `${process.argv[3]}/client/events.jsonl`;
  if (!fs.existsSync(file)) { console.log(`client trace: none (${file})`); process.exit(0); }
  const notes = fs.readFileSync(file, "utf8").trim().split("\n").map((line) => JSON.parse(line)).filter((r) => r.kind === "note");
  const at = (r) => `${r.t.toFixed(3)} s`;
  const xy = (p) => (p ? p.join(",") : "—");
  for (const r of notes) {
    if (r.what === "wheel") console.log(`${at(r)} wheel ${r.axis} ${r.points} pt → ` + (r.delta != null
      ? `delta ${r.delta} (lines ${r.lines}, carry ${r.carryBefore} → ${r.carry})` : `${r.pixels} px`));
    if (r.what === "handback") console.log(`${at(r)} handback ${r.outcome}${r.reason ? ` (${r.reason})` : ""}` +
      (r.sinceActionMs != null ? ` ${r.sinceActionMs} ms after the action` : "") + "; " +
      `pointer ${xy(r.position)}, expected ${xy(r.expected)}, user ${xy(r.user)}`);
    if (r.what === "pointer_moved") console.log(`${at(r)} pointer moved: ${xy(r.position)}, expected ${xy(r.expected)}`);
    if (r.what === "input_monitor") console.log(`${at(r)} input monitor: mouse+keyboard ${r.mouseAndKeyboard}, touchpad ${r.touchpad}`);
  }
  const devices = new Map();
  for (const r of notes.filter((n) => n.what === "input")) {
    const what = r.activity ?? (r.wheel != null ? "wheel" : r.device === "injected" ? "buttons" : "report");
    const key = `${r.device} ${what} → ${r.outcome}`;
    const d = devices.get(key) ?? { count: 0, first: r.t, last: r.t, name: r.name };
    d.count += r.count; d.last = r.t;
    devices.set(key, d);
  }
  for (const [key, d] of devices) console.log(`input ${key}: ${d.count} events, ${d.first.toFixed(3)}–${d.last.toFixed(3)} s${d.name ? ` (${d.name})` : ""}`);
}

// node tests/replay/hand-check.mjs --judge <out>: the page's verdict again, from <out>/page.jsonl (its records) and
// <out>/status.json (the gateway's command times), e.g. after changing judge().
// node tests/replay/hand-check.mjs --self-test: judge() on recorded runs in tests/replay/fixtures/hand-check-*, against the
// verdict marks in their expect.json.
if (process.argv[2] === "--judge" || process.argv[2] === "--self-test") {
  const fs = await import("node:fs");
  const path = await import("node:path");
  const verdictOf = (dir) => {
    const seen = { entered: [], jumps: [], moves: [], wheels: [], rects: {} };
    const lists = { enter: seen.entered, jump: seen.jumps, move: seen.moves, wheel: seen.wheels };
    for (const line of fs.readFileSync(path.join(dir, "page.jsonl"), "utf8").trim().split("\n")) {
      const record = JSON.parse(line);
      for (const { what, ...r } of record.kind === "records" ? record.list : []) {
        if (what === "rects") seen.rects = r.rects;
        else lists[what]?.push(r);
      }
    }
    const judged = judge(JSON.parse(fs.readFileSync(path.join(dir, "status.json"), "utf8")), seen);
    return judged ? judged.rows : [];
  };
  const mark = (ok) => (ok == null ? "…" : ok ? "✓" : "✗");
  if (process.argv[2] === "--judge") {
    for (const [ok, text] of verdictOf(process.argv[3])) console.log(mark(ok) + " " + text);
  } else {
    const { fileURLToPath } = await import("node:url");
    const root = path.join(path.dirname(fileURLToPath(import.meta.url)), "fixtures");
    let failed = 0;
    for (const name of fs.readdirSync(root).filter((n) => n.startsWith("hand-check-"))) {
      const rows = verdictOf(path.join(root, name));
      const expect = JSON.parse(fs.readFileSync(path.join(root, name, "expect.json"), "utf8"));
      rows.forEach(([ok, text], i) => {
        const good = mark(ok) === expect.marks[i] && (expect.contains[i] ?? []).every((part) => text.includes(part));
        if (!good) failed++;
        console.log(`${good ? "ok  " : "FAIL"} ${name}: ${mark(ok)} ${text}`);
      });
      if (rows.length !== expect.marks.length) { failed++; console.log(`FAIL ${name}: ${rows.length} rows`); }
    }
    if (failed) process.exit(1);
  }
}
