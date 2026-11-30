import fs from 'node:fs';
const PORT = Number(process.argv[2] || 9222);
const MODE = process.argv[3] || 'check';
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
    return r.result?.value;
  }
}

const page = await findPage();
const ws = new WebSocket(page.webSocketDebuggerUrl);
await new Promise((res, rej) => { ws.onopen = res; ws.onerror = rej; });
const cdp = new CDP(ws);
await cdp.send('Runtime.enable');
await sleep(1800);

const report = async () => cdp.eval(`JSON.stringify({
  plat: document.getElementById('acName').textContent,
  songs: document.querySelectorAll('.song').length,
  first: document.querySelector('.song .song-title')?.textContent,
  now: document.getElementById('nowTitle').textContent,
  t: document.getElementById('tCur').textContent,
  stored: (() => { try { const p = JSON.parse(localStorage.getItem('ams.platforms.v2')); return p.active + ':' + p.list.map(x=>x.state.cur).join('/'); } catch(e){ return 'none'; } })()
})`);

if (MODE === 'save') {
  await cdp.eval("document.getElementById('accountChip').click(); 'ok'");
  await sleep(1200);
  await cdp.eval("document.querySelector('.acc-item[data-i=\"3\"]').click(); 'ok'");
  await sleep(1400);
  console.log('before close:', await report());
  await cdp.eval("window.chrome.webview.postMessage('close'); 'ok'");
  await sleep(800);
  process.exit(0);
} else {
  console.log('after restart:', await report());
  process.exit(0);
}
