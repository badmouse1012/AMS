const PORT = Number(process.argv[2] || 9222);
const sleep = (ms) => new Promise(r => setTimeout(r, ms));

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

const list = await (await fetch(`http://127.0.0.1:${PORT}/json/list`)).json();
const page = list.find(t => t.type === 'page' && (t.url || '').includes('ams.local'));
const ws = new WebSocket(page.webSocketDebuggerUrl);
await new Promise(r => ws.onopen = r);
const cdp = new CDP(ws);
await cdp.send('Runtime.enable');
await sleep(1200);

await cdp.eval("document.getElementById('accountChip').click(); 'ok'");
await sleep(1200);
await cdp.eval("document.querySelector('.acc-item[data-i=\"0\"]').click(); 'ok'");
await sleep(1200);
await cdp.eval("document.getElementById('accClose').click(); 'ok'");
await sleep(500);
await cdp.eval("snapshotActive(); savePlatformState(); 'ok'");
await sleep(300);
console.log('reset:', await cdp.eval("document.getElementById('acName').textContent + ' / ' + document.getElementById('nowTitle').textContent"));
await cdp.eval("window.chrome.webview.postMessage('close'); 'ok'");
await sleep(600);
process.exit(0);
