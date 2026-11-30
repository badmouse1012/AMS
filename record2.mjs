import { execFileSync } from 'node:child_process';
import fs from 'node:fs';

const PORT = Number(process.argv[2] || 9232);
const DIR = 'C:\\DSH\\_frames2';
fs.rmSync(DIR, { recursive: true, force: true });
fs.mkdirSync(DIR, { recursive: true });

const sleep = (ms) => new Promise(r => setTimeout(r, ms));

async function findPage() {
  for (let i = 0; i < 60; i++) {
    try {
      const list = await (await fetch(`http://127.0.0.1:${PORT}/json/list`)).json();
      const p = list.find(t => t.type === 'page' && (t.url || '').includes('ams.local'));
      if (p) return p;
    } catch {}
    await sleep(300);
  }
  throw new Error('no page');
}

class CDP {
  constructor(ws) {
    this.ws = ws; this.id = 0; this.pending = new Map();
    ws.onmessage = (ev) => {
      const m = JSON.parse(ev.data);
      if (m.id && this.pending.has(m.id)) {
        const { res, rej } = this.pending.get(m.id);
        this.pending.delete(m.id);
        m.error ? rej(new Error(JSON.stringify(m.error))) : res(m.result);
      }
    };
  }
  send(method, params = {}) {
    const id = ++this.id;
    return new Promise((res, rej) => {
      this.pending.set(id, { res, rej });
      this.ws.send(JSON.stringify({ id, method, params }));
    });
  }
  async eval(expr) {
    const r = await this.send('Runtime.evaluate', { expression: expr, awaitPromise: true, returnByValue: true });
    return r.result?.value;
  }
}

const page = await findPage();
const ws = new WebSocket(page.webSocketDebuggerUrl);
await new Promise((res, rej) => { ws.onopen = res; ws.onerror = rej; });
const cdp = new CDP(ws);
await cdp.send('Page.enable');
await cdp.send('Runtime.enable');
await sleep(2200);

await cdp.eval("document.getElementById('accountChip').click(); 'ok'");
await sleep(1300);

// slow the wire growth down so the recording can actually show it
await cdp.eval("document.documentElement.style.setProperty('--wire-dur','1.7s'); 'ok'");

const rect = await cdp.eval(`(() => {
  const r = document.querySelector('.acc-panel').getBoundingClientRect();
  return JSON.stringify({ x: r.x, y: r.y, w: r.width, h: r.height });
})()`);
const box = JSON.parse(rect);
const pad = 26;
const clip = {
  x: Math.max(0, box.x - pad),
  y: Math.max(0, box.y - pad),
  width: box.w + pad * 2,
  height: box.h + pad * 2,
  scale: 1
};
console.log('clip', JSON.stringify(clip));

function grab(name) {
  return cdp.send('Page.captureScreenshot', { format: 'jpeg', quality: 94, clip }).then((r) => {
    fs.writeFileSync(`${DIR}\\${name}`, Buffer.from(r.data, 'base64'));
  });
}

const t0 = Date.now();
const stamps = [];
let idx = 0;

await cdp.eval("document.querySelector('.acc-item[data-i=\"1\"]').click(); 'ok'");

for (let i = 0; i < 26; i++) {
  const t = Date.now() - t0;
  await grab(`f${String(idx).padStart(4, '0')}.jpg`);
  stamps.push([idx, t]);
  idx++;
}

// small pause, then switch again
await sleep(500);
const t2 = Date.now();
await cdp.eval("document.querySelector('.acc-item[data-i=\"3\"]').click(); 'ok'");
for (let i = 0; i < 20; i++) {
  const t = (Date.now() - t0);
  await grab(`f${String(idx).padStart(4, '0')}.jpg`);
  stamps.push([idx, t]);
  idx++;
}

// write concat list using real timestamps
const lines = [];
for (let i = 0; i < stamps.length; i++) {
  const start = stamps[i][1] / 1000;
  const end = i + 1 < stamps.length ? stamps[i + 1][1] / 1000 : start + 0.14;
  const dur = Math.max(0.04, end - start);
  lines.push(`file '${DIR}\\f${String(i).padStart(4, '0')}.jpg'`);
  lines.push(`duration ${dur.toFixed(3)}`);
}
lines.push(`file '${DIR}\\f${String(stamps.length - 1).padStart(4, '0')}.jpg'`);
fs.writeFileSync(`${DIR}\\list.txt`, lines.join('\n'));
console.log('frames', idx, 'span', (stamps[stamps.length - 1][1] / 1000).toFixed(2) + 's');

const ff = 'C:\\DSH\\_tmp_ff\\ffmpeg.exe';
execFileSync(ff, [
  '-y', '-hide_banner', '-loglevel', 'error',
  '-f', 'concat', '-safe', '0', '-i', `${DIR}\\list.txt`,
  '-vf', 'fps=13,scale=780:-1:flags=lanczos,split[a][b];[a]palettegen=max_colors=170:stats_mode=diff[p];[b][p]paletteuse=dither=sierra2_4a',
  'C:\\DSH\\AMS\\preview\\acc-wires.gif'
], { stdio: 'inherit' });
console.log('gif ok', fs.statSync('C:\\DSH\\AMS\\preview\\acc-wires.gif').size);
process.exit(0);
