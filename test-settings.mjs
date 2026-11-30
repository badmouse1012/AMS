import fs from 'node:fs';
const PORT = Number(process.argv[2] || 9280);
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
    if (r.exceptionDetails) return 'ERR ' + (r.exceptionDetails.exception?.description || '');
    return r.result?.value;
  }
}

const list = await (await fetch(`http://127.0.0.1:${PORT}/json/list`)).json();
const page = list.find(t => t.type === 'page' && (t.url || '').includes('ams.local'));
const ws = new WebSocket(page.webSocketDebuggerUrl);
await new Promise(r => ws.onopen = r);
const cdp = new CDP(ws);
await cdp.send('Page.enable');
await cdp.send('Runtime.enable');
await sleep(2200);

const shot = async (name) => {
  const r = await cdp.send('Page.captureScreenshot', { format: 'png' });
  fs.writeFileSync(`C:\\DSH\\AMS\\preview\\${name}`, Buffer.from(r.data, 'base64'));
  console.log('saved', name);
};

console.log('gear present:', await cdp.eval("!!document.getElementById('gearBtn')"));
await shot('set-01-main.png');

// open settings (dynamic island morph)
await cdp.eval("document.getElementById('gearBtn').click(); 'ok'");
await sleep(160);
await shot('set-02-morph-mid.png');
await sleep(620);
await shot('set-03-open.png');

// scan a real folder to prove the host bridge works
console.log('bridge:', await cdp.eval("typeof window.chrome?.webview?.postMessage"));
await cdp.eval("window.chrome.webview.postMessage(JSON.stringify({cmd:'scan', path:'C:/Windows/Media'})); 'ok'");
await sleep(1800);
console.log('scanned files:', await cdp.eval("document.getElementById('setCount').textContent"));
await shot('set-04-scanned.png');

// switch to local view
await cdp.eval("document.querySelector('.rail-item[data-view=\"local\"]').click(); 'ok'");
await sleep(500);
await cdp.eval("document.getElementById('setClose').click(); 'ok'");
await sleep(900);
console.log('local rows:', await cdp.eval("document.querySelectorAll('.song.local').length"));
console.log('lib title:', await cdp.eval("document.querySelector('.lib-title').childNodes[0].nodeValue.trim()"));
await shot('set-05-local-list.png');

// back to all
await cdp.eval("document.querySelector('.rail-item[data-view=\"all\"]').click(); 'ok'");
await sleep(700);
await shot('set-06-back-all.png');

process.exit(0);
