import fs from 'node:fs';
const PORT = Number(process.argv[2] || 9222);
const OUT = process.argv[3] || 'C:\\DSH\\AMS\\preview\\plat-check.png';
const sleep = (ms) => new Promise(r => setTimeout(r, ms));

async function findPage() {
  for (let i = 0; i < 50; i++) {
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
    if (r.exceptionDetails) return 'ERR: ' + (r.exceptionDetails.exception?.description || JSON.stringify(r.exceptionDetails));
    return r.result?.value;
  }
}

const page = await findPage();
const ws = new WebSocket(page.webSocketDebuggerUrl);
await new Promise((res, rej) => { ws.onopen = res; ws.onerror = rej; });
const cdp = new CDP(ws);
await cdp.send('Page.enable');
await cdp.send('Runtime.enable');
await sleep(2000);

async function shot(name) {
  const r = await cdp.send('Page.captureScreenshot', { format: 'png' });
  fs.writeFileSync(`C:\\DSH\\AMS\\preview\\${name}`, Buffer.from(r.data, 'base64'));
  console.log('saved', name);
}

const report = async (tag) => {
  const s = await cdp.eval(`JSON.stringify({
    plat: document.getElementById('acName').textContent,
    title: document.querySelector('.lib-title').childNodes[0].nodeValue.trim(),
    songs: document.querySelectorAll('.song').length,
    first: document.querySelector('.song .song-title')?.textContent,
    hint: document.getElementById('dockHint').textContent,
    rail: [...document.querySelectorAll('#railList .rail-item em')].map(n=>n.textContent).join(','),
    now: document.getElementById('nowTitle').textContent,
    t: document.getElementById('tCur').textContent,
    playing: document.getElementById('playBtn').classList.contains('is-playing')
  })`);
  console.log(tag, s);
};

await report('QQ    ');
await shot('plat-01-qq.png');

await cdp.eval("document.getElementById('accountChip').click(); 'ok'");
await sleep(1400);
await cdp.eval("document.querySelector('.acc-item[data-i=\"1\"]').click(); 'ok'");
await sleep(1500);
await report('KUGOU ');
await shot('plat-02-kugou.png');

await cdp.eval("document.querySelector('.acc-item[data-i=\"2\"]').click(); 'ok'");
await sleep(1500);
await report('NETEASE');
await shot('plat-03-netease.png');

await cdp.eval("document.querySelector('.acc-item[data-i=\"3\"]').click(); 'ok'");
await sleep(1500);
await report('SPOTIFY');
await shot('plat-04-spotify.png');

// back to qq — should restore its own position (not 0)
await cdp.eval("document.querySelector('.acc-item[data-i=\"0\"]').click(); 'ok'");
await sleep(1500);
await report('QQ back');
await cdp.eval("document.getElementById('accClose').click(); 'ok'");
await sleep(600);
await shot('plat-05-back-qq.png');

process.exit(0);
