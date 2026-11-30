import fs from 'node:fs';
const PORT = Number(process.argv[2] || 9224);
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
      setTimeout(() => { if (this.pending.has(id)) { this.pending.delete(id); rej(new Error('timeout ' + method)); } }, 20000);
    });
  }
  async eval(expr) {
    const r = await this.send('Runtime.evaluate', { expression: expr, awaitPromise: true, returnByValue: true });
    if (r.exceptionDetails) throw new Error(JSON.stringify(r.exceptionDetails));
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

async function shot(name) {
  const r = await cdp.send('Page.captureScreenshot', { format: 'png' });
  fs.writeFileSync(`${OUT}\\${name}`, Buffer.from(r.data, 'base64'));
  console.log('saved', name);
}

console.log('title:', await cdp.eval('document.querySelector(".lib-title").childNodes[0].nodeValue.trim()'));

await cdp.eval("document.getElementById('accountChip').click(); 'ok'");
await sleep(1600);
console.log('on items:', await cdp.eval('[...document.querySelectorAll(".acc-item")].map(n=>n.dataset.i+":"+n.classList.contains("on")).join(",")'));
console.log('--plat:', await cdp.eval('getComputedStyle(document.getElementById("accModal")).getPropertyValue("--plat")'));
console.log('avatar:', await cdp.eval('getComputedStyle(document.getElementById("accAvatar")).backgroundImage.slice(0,70)'));
await shot('acc-01-open.png');

await cdp.eval("document.querySelector('.acc-item[data-i=\"1\"]').click(); 'ok'");
await sleep(90);
await shot('acc-grow-a.png');
await sleep(260);
await shot('acc-grow-b.png');
await sleep(400);
await shot('acc-grow-c.png');
await sleep(800);
await shot('acc-02-kugou.png');
console.log('after switch:', await cdp.eval('document.querySelector(".lib-title").childNodes[0].nodeValue.trim()'));

await cdp.eval("document.querySelector('.acc-item[data-i=\"2\"]').click(); 'ok'");
await sleep(1000);
await shot('acc-03-netease.png');

await cdp.eval("document.getElementById('accBtn').click(); 'ok'");
await sleep(900);
await shot('acc-04-logged-out.png');

await cdp.eval("document.documentElement.dataset.theme='dark'; 'ok'");
await sleep(1200);
await shot('acc-05-dark.png');

ws.close();
console.log('done');
process.exit(0);
