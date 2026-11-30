import { spawn } from 'node:child_process';
import fs from 'node:fs';

const EDGE = 'C:\\DSH\\AMS\\dist\\AMS.exe';
const PORT = 9231;
const FRAMES = 'C:\\DSH\\_frames';
fs.rmSync(FRAMES, { recursive: true, force: true });
fs.mkdirSync(FRAMES, { recursive: true });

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
    this.ws = ws; this.id = 0; this.pending = new Map(); this.handlers = {};
    ws.onmessage = (ev) => {
      const m = JSON.parse(ev.data);
      if (m.id && this.pending.has(m.id)) {
        const { res, rej } = this.pending.get(m.id);
        this.pending.delete(m.id);
        m.error ? rej(new Error(JSON.stringify(m.error))) : res(m.result);
      } else if (m.method) (this.handlers[m.method] || []).forEach(f => f(m.params));
    };
  }
  on(m, f) { (this.handlers[m] = this.handlers[m] || []).push(f); }
  send(method, params = {}) {
    const id = ++this.id;
    return new Promise((res, rej) => {
      this.pending.set(id, { res, rej });
      this.ws.send(JSON.stringify({ id, method, params }));
      setTimeout(() => { if (this.pending.has(id)) { this.pending.delete(id); rej(new Error('timeout ' + method)); } }, 20000);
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

let n = 0;
const t0 = Date.now();
const times = [];
cdp.on('Page.screencastFrame', async (p) => {
  fs.writeFileSync(`${FRAMES}\\f${String(n).padStart(5, '0')}.jpg`, Buffer.from(p.data, 'base64'));
  times.push([n, Date.now() - t0]);
  n++;
  try { await cdp.send('Page.screencastFrameAck', { sessionId: p.sessionId }); } catch {}
});

await cdp.eval("document.getElementById('accountChip').click(); 'ok'");
await sleep(1200);

await cdp.send('Page.startScreencast', { format: 'jpeg', quality: 92, maxWidth: 1500, maxHeight: 930, everyNthFrame: 1 });
await sleep(500);

await cdp.eval("document.querySelector('.acc-item[data-i=\"1\"]').click(); 'ok'");
await sleep(1600);
await cdp.eval("document.querySelector('.acc-item[data-i=\"3\"]').click(); 'ok'");
await sleep(1500);

await cdp.send('Page.stopScreencast').catch(() => {});
await sleep(200);

fs.writeFileSync('C:\\DSH\\_frames\\times.json', JSON.stringify(times));
console.log('frames', n, 'duration', times.length ? times[times.length - 1][1] : 0);

ws.close();
process.exit(0);
