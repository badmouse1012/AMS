import fs from 'node:fs';
const PORT = Number(process.argv[2] || 9330);
const sleep = (ms) => new Promise(r => setTimeout(r, ms));

let page = null;
for (let i = 0; i < 80; i++) {
  try {
    const list = await (await fetch(`http://127.0.0.1:${PORT}/json/list`)).json();
    const p = list.find(t => t.type === 'page' && (t.url || '').includes('ams.local'));
    if (p) { page = p; break; }
  } catch { }
  await sleep(150);
}
if (!page) { console.log('NO PAGE'); process.exit(1); }

const ws = new WebSocket(page.webSocketDebuggerUrl);
await new Promise((res, rej) => { ws.onopen = res; ws.onerror = () => rej(new Error('ws fail')); });
let id = 0;
const pending = new Map();
ws.onmessage = (e) => {
  const m = JSON.parse(e.data);
  if (m.id && pending.has(m.id)) {
    const { res, rej } = pending.get(m.id);
    pending.delete(m.id);
    m.error ? rej(new Error(JSON.stringify(m.error))) : res(m.result);
  }
};
function send(method, params = {}) {
  const i = ++id;
  return new Promise((res, rej) => {
    pending.set(i, { res, rej });
    ws.send(JSON.stringify({ id: i, method, params }));
    setTimeout(() => { if (pending.has(i)) { pending.delete(i); rej(new Error('timeout')); } }, 8000);
  });
}
async function ev(expr) {
  const r = await send('Runtime.evaluate', { expression: expr, returnByValue: true });
  return r.result?.value;
}

for (let i = 0; i < 100; i++) {
  if (await ev("!!document.querySelector('#railPlaylists')")) break;
  await sleep(200);
}
await sleep(800);

await ev("document.querySelector('#accountChip').click()");
await sleep(500);
await ev(`document.querySelector('.acc-item[data-i="2"]').click()`);
await sleep(400);
await ev("document.querySelector('#accBtn').click()");
await sleep(2500);

console.log('hint:', await ev("document.querySelector('#qrHint').textContent"));
console.log('qr ready:', await ev("(document.querySelector('#qrImg').src||'').length > 1000"));
ws.close();
process.exit(0);
