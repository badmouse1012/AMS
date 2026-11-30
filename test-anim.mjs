import fs from 'node:fs';
const PORT = Number(process.argv[2] || 9290);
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

// switch to "recent" and catch the stagger at a few moments
await cdp.eval("document.querySelector('.rail-item[data-view=\"recent\"]').click(); 'ok'");
await sleep(70);
await shot('anim-01-early.png');
await sleep(180);
await shot('anim-02-mid.png');
await sleep(280);
await shot('anim-03-late.png');
await sleep(900);
await shot('anim-04-done.png');

// and a different view to confirm it repeats
await cdp.eval("document.querySelector('.rail-item[data-view=\"fav\"]').click(); 'ok'");
await sleep(200);
await shot('anim-05-fav.png');

console.log('rows:', await cdp.eval("document.querySelectorAll('.song').length"));
console.log('title:', await cdp.eval("document.querySelector('.lib-title').childNodes[0].nodeValue.trim()"));
process.exit(0);
