import fs from 'node:fs';

const PORT = 9222;
const OUT = 'C:\\DSH\\AMS\\preview';
const sleep = (ms) => new Promise(r => setTimeout(r, ms));

async function findPage() {
  for (let i = 0; i < 40; i++) {
    try {
      const list = await (await fetch(`http://127.0.0.1:${PORT}/json/list`)).json();
      const p = list.find(t => t.type === 'page' && (t.url || '').includes('ams.local'));
      if (p) return p;
    } catch {}
    await sleep(300);
  }
  throw new Error('page not found');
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
      setTimeout(() => { if (this.pending.has(id)) { this.pending.delete(id); rej(new Error('timeout ' + method)); } }, 30000);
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

const before = await cdp.eval('innerWidth + "x" + innerHeight');
console.log('viewport before:', before);

async function shot(name) {
  const r = await cdp.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: false });
  fs.writeFileSync(`${OUT}\\${name}`, Buffer.from(r.data, 'base64'));
  console.log('saved', name);
}

await shot('ams-01-light.png');

await cdp.eval("document.getElementById('themeSwitch').click(); 'ok'");
await sleep(1500);
await shot('ams-02-dark.png');

await cdp.eval("document.getElementById('widgetToggle').click(); 'ok'");
await sleep(1500);
await shot('ams-03-pill-dark.png');

await cdp.eval("document.getElementById('themeSwitch').click(); 'ok'");
await sleep(1400);
await shot('ams-04-pill-light.png');

// widget closed + switch track for colour test
await cdp.eval("document.getElementById('widgetToggle').click(); 'ok'");
await sleep(900);
await cdp.eval("document.querySelectorAll('.song')[2].click(); 'ok'");
await sleep(1500);
await shot('ams-05-sunset.png');

// window controls through the host bridge
await cdp.eval("window.chrome.webview.postMessage('max'); 'ok'");
await sleep(1400);
const maxed = await cdp.eval('innerWidth + "x" + innerHeight');
console.log('viewport after max:', maxed);

await cdp.eval("window.chrome.webview.postMessage('max'); 'ok'");
await sleep(1200);
const back = await cdp.eval('innerWidth + "x" + innerHeight');
console.log('viewport after restore:', back);

// restore UI to light + first track
await cdp.eval("document.getElementById('themeSwitch').click(); 'ok'");
await sleep(1200);

ws.close();
console.log('done');
process.exit(0);
