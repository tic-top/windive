#!/usr/bin/env node
// Compare session traces (SKYDIVE_TRACE or replay gateway output) in one self-contained HTML page:
// a metrics table, a timeline, and a synced player that decodes each video.h264 with WebCodecs.
//
//   node tests/replay/compare.mjs --out ~/src/skydive-trace-compare.html \
//     "官方 #1=tests/replay/fixtures/official-pattern-1" "Mac 回放=traces/replay-mac-1" "Windows 回放=traces/replay-win-1"

import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";

const argv = process.argv.slice(2);
const outIndex = argv.indexOf("--out");
const out = outIndex >= 0 ? argv.splice(outIndex, 2)[1].replace(/^~(?=\/)/, os.homedir())
  : fileURLToPath(new URL("../../traces/compare.html", import.meta.url));
if (!argv.length) {
  console.error('usage: node tests/replay/compare.mjs [--out page.html] "label=trace dir" ...');
  process.exit(2);
}

const median = (values) => {
  const sorted = [...values].sort((a, b) => a - b);
  return sorted.length ? sorted[Math.floor(sorted.length / 2)] : null;
};

function analyze(label, dir) {
  const records = fs.readFileSync(path.join(dir, "events.jsonl"), "utf8").trim().split("\n").map((l) => JSON.parse(l));
  const meta = Object.assign({}, ...records.filter((r) => r.kind === "meta"));
  const gateway = meta.client === "replay-gateway";
  const platform = meta.offer_session?.computer?.platform ?? "?";
  const frames = records.filter((r) => r.kind === "frame").map((r) => ({
    t: r.t, bytes: r.bytes, key: !!r.key, ntp: r.capture_ntp_ms, off: r.offset, enc: r.encode_ms }));
  const text = records.find((r) => r.kind === "out" && r.event?.type === "input.text.append");
  const t0 = text?.t ?? 0;
  const rel = (t) => +(1000 * (t - t0)).toFixed(1);
  const events = [];
  const batches = [];
  const results = [];
  for (const r of records) {
    const type = r.event?.type;
    if (!type) continue;
    if (r.kind === "out" && type === "input.text.append") events.push({ kind: "text", t: rel(r.t), label: "发出任务文字" });
    if (r.kind === "in" && type === "input.accepted") events.push({ kind: "accepted", t: rel(r.t), label: "input.accepted" });
    if (r.kind === "out" && type === "computer.command.results") {
      results.push(r.t);
      events.push({ kind: "results", t: rel(r.t), label: `回执 ×${r.event.results?.length ?? 0}` });
    }
    if (r.kind === "in" && type === "session.closed") events.push({ kind: "closed", t: rel(r.t), label: `session.closed (${r.event.reason})` });
    if (r.kind === "in" && type === "computer.commands") {
      const updates = r.event.updates ?? [];
      const ntp = updates.map((u) => u.input_video_capture_ntp_ms).find(Boolean);
      const move = updates.find((u) => u.command?.type === "computer.move")?.command;
      const frameIndex = ntp == null ? -1 : frames.reduce((best, f, i) =>
        best < 0 || Math.abs(f.ntp - ntp) < Math.abs(frames[best].ntp - ntp) ? i : best, -1);
      const frame = frames[frameIndex];
      const exact = frame && frame.ntp === ntp;
      const ago = frame ? frames.filter((f) => f.t > frame.t && f.t <= r.t).length : null;
      const batch = { t: rel(r.t), rawT: r.t, types: updates.map((u) => u.command?.type?.replace("computer.", "")),
                      x: move?.x?.absolute, y: move?.y?.absolute, frameT: frame ? rel(frame.t) : null, exact,
                      frameAgeMs: frame ? +(1000 * (r.t - frame.t)).toFixed(0) : null, framesAgo: ago };
      batches.push(batch);
      events.push({ kind: "commands", t: batch.t, label: batch.types.join("+"), frameT: batch.frameT, x: batch.x, y: batch.y });
    }
  }
  // First non-key frame after a result whose size jumps above the recent baseline: the click showing on screen.
  const changes = results.map((rt) => {
    const before = frames.filter((f) => f.t <= rt && !f.key).slice(-10).map((f) => f.bytes);
    const base = median(before) ?? 0;
    const hit = frames.find((f) => f.t > rt && !f.key && f.bytes > Math.max(base * 2, base + 150));
    return hit ? +(1000 * (hit.t - rt)).toFixed(0) : null;
  });
  const span = frames.length > 1 ? frames.at(-1).t - frames[0].t : 0;
  const intervals = frames.slice(1).map((f, i) => f.t - frames[i].t);
  const keys = frames.filter((f) => f.key).map((f) => f.t);
  const keyGaps = keys.slice(1).map((t, i) => t - keys[i]);
  const totalBytes = frames.reduce((s, f) => s + f.bytes, 0);
  const encodes = frames.map((f) => f.enc).filter((v) => v != null);
  const accepted = events.find((e) => e.kind === "accepted");
  const metrics = {
    perspective: gateway ? `网关收到（客户端 ${platform}）` : `客户端编码输出（${platform}）`,
    frames: frames.length,
    fps: intervals.length ? +(1 / median(intervals)).toFixed(1) : null,
    pBytes: median(frames.filter((f) => !f.key).map((f) => f.bytes)),
    keyBytes: median(frames.filter((f) => f.key).map((f) => f.bytes)),
    keyGap: keyGaps.length ? +median(keyGaps).toFixed(2) : null,
    kbps: span ? +((totalBytes * 8) / span / 1000).toFixed(1) : null,
    encodeMs: encodes.length ? +(encodes.reduce((a, b) => a + b, 0) / encodes.length).toFixed(2) : null,
    accepted: accepted?.t ?? null,
    batch1: batches[0]?.t ?? null,
    exec1: batches[0] && results[0] ? +(1000 * (results[0] - batches[0].rawT)).toFixed(1) : null,
    batch2: batches[1] && results[0] ? +(1000 * (batches[1].rawT - results[0])).toFixed(0) : null,
    exec2: batches[1] && results[1] ? +(1000 * (results[1] - batches[1].rawT)).toFixed(1) : null,
    age1: batches[0] ? `${batches[0].frameAgeMs} ms / ${batches[0].framesAgo} 帧${batches[0].exact ? "" : "（近似）"}` : "—",
    age2: batches[1] ? `${batches[1].frameAgeMs} ms / ${batches[1].framesAgo} 帧${batches[1].exact ? "" : "（近似）"}` : "—",
    change1: changes[0],
  };
  const video = fs.existsSync(path.join(dir, "video.h264")) ? fs.readFileSync(path.join(dir, "video.h264")).toString("base64") : "";
  return { label, dir, metrics, events, batches,
           frames: frames.map((f) => ({ t: rel(f.t), b: f.bytes, k: f.key ? 1 : 0, o: f.off })), video };
}

const traces = argv.map((spec) => {
  const at = spec.indexOf("=");
  return analyze(spec.slice(0, at), spec.slice(at + 1));
});

const rows = [
  ["perspective", "帧时间取自"],
  ["frames", "帧数"], ["fps", "帧率（中位间隔）"], ["pBytes", "差分帧字节（中位）"], ["keyBytes", "关键帧字节（中位）"],
  ["keyGap", "关键帧间隔 s"], ["kbps", "码率 kbps"], ["encodeMs", "平均编码 ms"],
  ["accepted", "文字 → input.accepted ms"], ["batch1", "文字 → 第 1 批命令 ms"], ["age1", "第 1 批所用帧的帧龄"],
  ["exec1", "第 1 批命令 → 回执 ms（客户端执行）"], ["change1", "回执 → 画面变化帧 ms"],
  ["batch2", "回执 → 第 2 批命令 ms"], ["age2", "第 2 批所用帧的帧龄"], ["exec2", "第 2 批命令 → 回执 ms"],
];
const table = `<table><thead><tr><th></th>${traces.map((t) => `<th>${t.label}</th>`).join("")}</tr></thead><tbody>${
  rows.map(([key, name]) => `<tr><td>${name}</td>${traces.map((t) => `<td>${t.metrics[key] ?? "—"}</td>`).join("")}</tr>`).join("")
}</tbody></table>`;

const payload = JSON.stringify(traces.map(({ label, metrics, events, batches, frames, video }) => ({ label, metrics, events, batches, frames, video })));
const html = `<!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Skydive 轨迹对比</title><style>
:root{--bg:#f6f7f9;--card:#fff;--fg:#1d2330;--mut:#667085;--line:#e3e6ec}
@media (prefers-color-scheme:dark){:root{--bg:#0f1218;--card:#171b23;--fg:#e6e8ee;--mut:#98a2b3;--line:#2a303c}}
body{margin:0;background:var(--bg);color:var(--fg);font:14px/1.55 -apple-system,BlinkMacSystemFont,"PingFang SC",sans-serif}
main{max-width:1180px;margin:0 auto;padding:28px 20px 60px}h1{font-size:22px;margin:0 0 4px}.sub{color:var(--mut);margin:0 0 18px}
.card{background:var(--card);border:1px solid var(--line);border-radius:14px;padding:20px 22px;margin:0 0 18px}
.q{font-size:13px;color:var(--mut);font-weight:600;margin:0}.a{font-size:17px;font-weight:650;margin:2px 0 14px}
table{border-collapse:collapse;width:100%;font-size:13px}td,th{border-bottom:1px solid var(--line);padding:6px 8px;text-align:right}
td:first-child,th:first-child{text-align:left;color:var(--mut)}th{font-weight:650}
.players{display:grid;grid-template-columns:repeat(auto-fit,minmax(320px,1fr));gap:14px}
.players figure{margin:0}.players canvas{width:100%;border:1px solid var(--line);border-radius:8px;background:#000}
.players figcaption{font-size:12px;color:var(--mut);margin-top:4px;min-height:34px}
.ctl{display:flex;gap:10px;align-items:center;margin:0 0 12px}.ctl input{flex:1}button{font:inherit;padding:4px 12px;border-radius:8px;border:1px solid var(--line);background:var(--card);color:var(--fg);cursor:pointer}
svg text{fill:var(--fg)}.m{fill:var(--mut)}.note{font-size:12px;color:var(--mut);margin:10px 0 0}
</style></head><body><main>
<h1>Skydive 轨迹对比</h1>
<p class="sub">同一张 640×480 合成卡、同一条任务。官方轨迹来自真实 /realtime/sd 会话；回放轨迹由本机回放网关按官方的时间间隔重放同样的命令。时间都以"发出任务文字"为 0。生成于 ${new Date().toISOString().slice(0, 16).replace("T", " ")}。</p>
<section class="card"><p class="q">① 各端的关键数字</p><p class="a">同一串命令，各客户端的执行、出帧和码流有什么差别？</p>${table}
<p class="note">帧龄 = 命令到达时，命令所引用那一帧已经过去多久。官方行反映的是官方模型的取帧时机；回放行由网关按官方帧龄挑帧，用来核对客户端能否接受并正确执行。"回执 → 画面变化帧"取回执之后第一个明显变大的差分帧（排除关键帧）。</p></section>
<section class="card"><p class="q">② 时间线</p><p class="a">每一格竖条是一帧（高度 = 字节数，红色 = 关键帧）；橙色虚线连到命令所引用的那一帧。</p><svg id="tl"></svg></section>
<section class="card"><p class="q">③ 同步播放</p><p class="a">拖动或播放，看各端在同一时刻画面上发生了什么；十字是命令的点击位置。</p>
<div class="ctl"><button id="play">▶ 播放</button><input id="slider" type="range" min="-500" max="5000" step="5" value="-500"><span id="now" style="width:80px;text-align:right">-500 ms</span></div>
<div class="players" id="players"></div><p class="note" id="codec"></p></section>
</main><script>
const traces=${payload};
const css=(n)=>getComputedStyle(document.documentElement).getPropertyValue(n).trim();
const NS="http://www.w3.org/2000/svg";
function el(p,tag,a,txt){const e=document.createElementNS(NS,tag);for(const k in a)e.setAttribute(k,a[k]);if(txt!=null)e.textContent=txt;p.appendChild(e);return e;}
const tMin=-500,tMax=Math.max(1500,...traces.flatMap(t=>t.events.map(e=>e.t)))+400;
document.getElementById("slider").min=tMin;document.getElementById("slider").max=tMax;
// timeline
(function(){const s=document.getElementById("tl"),W=1120,x0=130,lane=92,H=traces.length*lane+40;s.setAttribute("viewBox","0 0 "+W+" "+H);
const X=t=>x0+(W-x0-10)*(t-tMin)/(tMax-tMin);
for(let t=0;t<=tMax;t+=500){el(s,"line",{x1:X(t),y1:10,x2:X(t),y2:H-24,stroke:css("--line")});el(s,"text",{x:X(t),y:H-8,"font-size":11,"text-anchor":"middle",class:"m"},t+"ms");}
const color={text:"#64748b",accepted:"#16a34a",commands:"#f97316",results:"#a855f7",closed:"#94a3b8"};
traces.forEach((tr,i)=>{const y=14+i*lane,base=y+44;
 el(s,"text",{x:0,y:y+30,"font-size":13,"font-weight":600},tr.label);
 const maxB=Math.max(...tr.frames.map(f=>f.b));
 tr.frames.forEach(f=>{if(f.t<tMin||f.t>tMax)return;const h=Math.max(1.5,40*Math.log10(1+f.b)/Math.log10(1+maxB));el(s,"rect",{x:X(f.t)-1,y:base-h,width:2,height:h,fill:f.k?"#ef4444":"#3b82f6",opacity:.85});});
 tr.events.forEach((e,j)=>{const x=X(e.t);el(s,"line",{x1:x,y1:y,x2:x,y2:base+8,stroke:color[e.kind],"stroke-width":2});
  el(s,"text",{x:x+3,y:base+20+(j%2)*12,"font-size":10,fill:color[e.kind],style:"fill:"+color[e.kind]},e.label+" "+Math.round(e.t));
  if(e.kind==="commands"&&e.frameT!=null){el(s,"path",{d:"M"+x+","+(y+4)+" C"+(x-20)+","+(y-6)+" "+(X(e.frameT)+20)+","+(y-6)+" "+X(e.frameT)+","+(base-2),fill:"none",stroke:"#f97316","stroke-dasharray":"4 3"});el(s,"circle",{cx:X(e.frameT),cy:base-2,r:3.5,fill:"#f97316"});}
 });});})();
// players
const players=traces.map(tr=>{const fig=document.createElement("figure");const c=document.createElement("canvas");c.width=640;c.height=480;const cap=document.createElement("figcaption");cap.innerHTML="<b>"+tr.label+"</b>";fig.append(c,cap);document.getElementById("players").append(fig);return {tr,c,cap,bitmaps:[]};});
async function decode(p){if(!p.tr.video||!("VideoDecoder" in window)){document.getElementById("codec").textContent="此浏览器不支持 WebCodecs，无法解码 H.264；请用 Chrome 或 Edge 打开。";return;}
 const bytes=Uint8Array.from(atob(p.tr.video),ch=>ch.charCodeAt(0));const out=[];
 const dec=new VideoDecoder({output:async f=>{out.push(createImageBitmap(f).then(b=>{f.close();return b;}));},error:e=>{document.getElementById("codec").textContent="解码失败："+e.message;}});
 dec.configure({codec:"avc1.42e01f",optimizeForLatency:true});
 const fr=p.tr.frames;fr.forEach((f,i)=>{const end=i+1<fr.length?fr[i+1].o:bytes.length;dec.decode(new EncodedVideoChunk({type:f.k?"key":"delta",timestamp:Math.round((f.t+10000)*1000),data:bytes.subarray(f.o,end)}));});
 await dec.flush();p.bitmaps=await Promise.all(out);
 const note=document.getElementById("codec");note.dataset.n=(+(note.dataset.n||0))+p.bitmaps.length;note.textContent="WebCodecs 已解码 "+note.dataset.n+" 帧";
 draw(+document.getElementById("slider").value);}
function draw(t){document.getElementById("now").textContent=Math.round(t)+" ms";
 for(const p of players){const g=p.c.getContext("2d");let idx=-1;p.tr.frames.forEach((f,i)=>{if(f.t<=t)idx=i;});
  g.fillStyle="#111";g.fillRect(0,0,640,480);if(idx>=0&&p.bitmaps[idx])g.drawImage(p.bitmaps[idx],0,0,640,480);
  const cmds=p.tr.events.filter(e=>e.kind==="commands"&&e.t<=t&&t-e.t<900&&e.x!=null);
  for(const e of cmds){g.strokeStyle="#ef4444";g.lineWidth=3;g.beginPath();g.moveTo(e.x-18,e.y);g.lineTo(e.x+18,e.y);g.moveTo(e.x,e.y-18);g.lineTo(e.x,e.y+18);g.stroke();g.beginPath();g.arc(e.x,e.y,10,0,7);g.stroke();}
  const last=p.tr.events.filter(e=>e.t<=t).at(-1);
  p.cap.innerHTML="<b>"+p.tr.label+"</b> · 帧 "+(idx+1)+"/"+p.tr.frames.length+(last?" · 最近事件："+last.label+" @"+Math.round(last.t)+"ms":"");}}
document.getElementById("slider").oninput=e=>draw(+e.target.value);
let timer=null;document.getElementById("play").onclick=()=>{if(timer){clearInterval(timer);timer=null;document.getElementById("play").textContent="▶ 播放";return;}
 const s=document.getElementById("slider");if(+s.value>=tMax)s.value=tMin;document.getElementById("play").textContent="⏸ 暂停";
 const started=performance.now(),from=+s.value;timer=setInterval(()=>{const v=from+(performance.now()-started);s.value=Math.min(v,tMax);draw(+s.value);if(v>=tMax){clearInterval(timer);timer=null;document.getElementById("play").textContent="▶ 播放";}},33);};
players.forEach(p=>decode(p).catch(e=>{document.getElementById("codec").textContent="解码失败："+e.message;}));draw(tMin);
</script></body></html>`;
fs.mkdirSync(path.dirname(out), { recursive: true });
fs.writeFileSync(out, html);
console.log(out);
for (const t of traces) console.log(t.label, JSON.stringify(t.metrics));
