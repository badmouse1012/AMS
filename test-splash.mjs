import fs from 'node:fs';
const PORT = Number(process.argv[2] || 9295);
const sleep = (ms) => new Promise(r => setTimeout(r, ms));

// poll for the CDP endpoint, then capture immediately (splash still on screen)
let page = null;
for (let i = 0; i < 120; i++) {
  try {
    const list = await (await fetch(`http://127.0.0.1:${PORT}/json/list`)).json();
    const p = list.find(t => t.type === 'page' && (t.url || '').includes('ams.local'));
    if (p) { page = p; break; }
  } catch {}
  await sleep(120);
}
if (!page) { console.log('no page'); process.exit(1); }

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
    if (r.exceptionDetails) return 'ERR ' + (r.exceptionDetails.exception?.description || '');
    return r.result?.value;
  }
}

const ws = new WebSocket(page.webSocketDebuggerUrl);
await new Promise(r => ws.onopen = r);
const cdp = new CDP(ws);
try { await cdp.send('Page.enable'); } catch {}
try { await cdp.send('Runtime.enable'); } catch {}

const shot = async (name) => {
  try {
    const r = await cdp.send('Page.captureScreenshot', { format: 'png' });
    fs.writeFileSync(`C:\\DSH\\AMS\\preview\\${name}`, Buffer.from(r.data, 'base64'));
    console.log('saved', name);
  } catch (e) { console.log('shot failed', name, e.message); }
};

const state = async (tag) => {
  const s = await cdp.eval(`JSON.stringify({
    booting: document.body.classList.contains('booting'),
    splash: !!document.getElementById('splash'),
    out: document.getElementById('splash')?.classList.contains('out') || false,
    videoTime: document.getElementById('splashVideo')?.currentTime?.toFixed(2),
    videoPaused: document.getElementById('splashVideo')?.paused,
    appOpacity: getComputedStyle(document.querySelector('.app')).opacity
  })`);
  console.log(tag, s);
};

await state('t0 ');
await shot('boot-01-splash.png');
await sleep(900);
await state('t+0.9');
await shot('boot-02-splash.png');
await sleep(1200);
await state('t+2.1');
await shot('boot-03-transition.png');
await sleep(1800);
await state('t+3.9');
await shot('boot-04-app.png');
await sleep(2000);
await state('t+5.9');
await shot('boot-05-done.png');

process.exit(0);
