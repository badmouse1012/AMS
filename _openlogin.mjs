const PORT = Number(process.argv[2] || 9336);
const sleep = (ms) => new Promise(r => setTimeout(r, ms));
let page = null;
for (let i = 0; i < 80; i++) {
  try {
    const list = await (await fetch(`http://127.0.0.1:${PORT}/json/list`)).json();
    const p = list.find(t => t.type === 'page' && (t.url || '').includes('ams.local'));
    if (p) { page = p; break; }
  } catch {}
  await sleep(200);
}
if (!page) { console.log('NO PAGE'); process.exit(1); }
const ws = new WebSocket(page.webSocketDebuggerUrl);
await new Promise((res, rej) => { ws.onopen = res; ws.onerror = rej; });
let id = 0; const pending = new Map();
ws.onmessage = (e) => { const m = JSON.parse(e.data); if (m.id && pending.has(m.id)) { pending.get(m.id).res(m.result); pending.delete(m.id); } };
const send = (method, params = {}) => new Promise((res) => { const i = ++id; pending.set(i, { res }); ws.send(JSON.stringify({ id: i, method, params })); });
const ev = async (x) => (await send('Runtime.evaluate', { expression: x, returnByValue: true })).result?.value;
for (let i = 0; i < 100; i++) { if (await ev("!!document.querySelector('#railPlaylists')")) break; await sleep(200); }
await sleep(700);
await ev("document.querySelector('#accountChip').click()");
await sleep(500);
await ev(`document.querySelector('.acc-item[data-i="2"]').click()`);
await sleep(400);
await ev("document.querySelector('#accBtn').click()");
await sleep(2200);
await ev("document.getElementById('qrAltBtn')?.click()");
await sleep(500);
const ok = await ev("!document.getElementById('cookieWrap').hidden");
console.log('cookie mode:', ok);
await ev("document.getElementById('cookieOpen').click()");
console.log('clicked open-login-window');
process.exit(0);
