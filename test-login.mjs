import fs from 'node:fs';
const PORT = Number(process.argv[2] || 9270);
const MODE = process.argv[3] || 'full';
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
await sleep(2000);

const shot = async (name) => {
  const r = await cdp.send('Page.captureScreenshot', { format: 'png' });
  fs.writeFileSync(`C:\\DSH\\AMS\\preview\\${name}`, Buffer.from(r.data, 'base64'));
  console.log('saved', name);
};

const state = async (tag) => {
  const s = await cdp.eval(`JSON.stringify({
    cookies: document.cookie.split('; ').filter(c=>c.startsWith('ams_sess_')).map(c=>c.split('=')[0]).join(','),
    cardUser: document.getElementById('accUser').textContent,
    cardState: document.getElementById('accState').textContent,
    cardHint: document.getElementById('accHint').textContent,
    btn: document.getElementById('accBtn').textContent,
    list: [...document.querySelectorAll('.acc-item .pi-text em')].map(e=>e.textContent).join(' | ')
  })`);
  console.log(tag, s);
};

if (MODE === 'full') {
  // start from a clean slate
  await cdp.eval(`(() => {
    ['qq','kugou','netease','spotify'].forEach(id => {
      document.cookie = 'ams_sess_' + id + '=; max-age=0; path=/';
    });
    return 'cleared';
  })()`);
  await sleep(400);
  await cdp.eval('location.reload(); "ok"');
  await sleep(2600);

  await cdp.eval("document.getElementById('accountChip').click(); 'ok'");
  await sleep(1300);
  await state('logged-out ');
  await shot('login-01-logged-out.png');

  // try to log into netease (index 2) which starts logged out
  await cdp.eval("document.querySelector('.acc-item[data-i=\"2\"]').click(); 'ok'");
  await sleep(900);
  await cdp.eval("document.getElementById('accBtn').click(); 'ok'");
  await sleep(700);
  await shot('login-02-dialog.png');

  await cdp.eval(`(() => {
    const u = document.getElementById('loginUser');
    const p = document.getElementById('loginPass');
    u.value = '林小舟'; u.dispatchEvent(new Event('input', {bubbles:true}));
    p.value = 'demo1234'; p.dispatchEvent(new Event('input', {bubbles:true}));
    return 'filled';
  })()`);
  await sleep(300);
  await shot('login-03-filled.png');

  await cdp.eval("document.getElementById('loginForm').requestSubmit(); 'ok'");
  await sleep(1400);
  await state('after login');
  await shot('login-04-logged-in.png');

  await cdp.eval("document.getElementById('accClose').click(); 'ok'");
  await sleep(700);
  await shot('login-05-main.png');
} else {
  await cdp.eval("document.getElementById('accountChip').click(); 'ok'");
  await sleep(1400);
  await state('after restart');
  await shot('login-06-after-restart.png');
}

process.exit(0);
