const PORT = Number(process.argv[2] || 9260);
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
    const r = await this.send('Runtime.evaluate', {
      expression: expr, awaitPromise: true, returnByValue: true, timeout: 15000
    });
    if (r.exceptionDetails) return 'ERR ' + (r.exceptionDetails.exception?.description || '');
    return r.result?.value;
  }
}

const list = await (await fetch(`http://127.0.0.1:${PORT}/json/list`)).json();
const page = list.find(t => t.type === 'page' && (t.url || '').includes('ams.local'));
const ws = new WebSocket(page.webSocketDebuggerUrl);
await new Promise(r => ws.onopen = r);
const cdp = new CDP(ws);
await cdp.send('Runtime.enable');
await sleep(1500);

const measure = (ms) => cdp.eval(`new Promise((done) => {
  let frames = 0; const t0 = performance.now();
  function tick(){
    frames++;
    if (performance.now() - t0 < ${ms}) requestAnimationFrame(tick);
    else done(Math.round(frames * 1000 / (performance.now() - t0)));
  }
  requestAnimationFrame(tick);
})`);

console.log('fps idle        :', await measure(1200));

await cdp.eval("document.getElementById('accountChip').click(); 'ok'");
await sleep(1500);
console.log('fps modal open  :', await measure(1200));

// rapid switching — the reported freeze scenario
const t0 = Date.now();
for (let i = 0; i < 8; i++) {
  const k = i % 4;
  await cdp.eval(`document.querySelector('.acc-item[data-i="${k}"]').click(); 'ok'`);
  await sleep(180);
}
console.log('8 switches took :', Date.now() - t0, 'ms');
console.log('fps after bursts:', await measure(1200));

console.log('long tasks (>50ms):', await cdp.eval(`JSON.stringify(performance.getEntriesByType('longtask') ? [] : [])`));

process.exit(0);
