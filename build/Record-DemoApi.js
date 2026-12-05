// 見るだけのデモサイトに載せる API の応答を録る（docs-dev/DemoSiteTasks.md DEMO-02）。
//
//   node build/Record-DemoApi.js --out <api-snapshot.json> [--base http://localhost:5213] [--password xxxx]
//                                [--user admin] [--browser <Edge/Chrome の実行ファイル>] [--port 9225]
//   node build/Record-DemoApi.js --check <組み立てたデモの URL> --out <録った api-snapshot.json>
//
// --check：組み立てたデモ（scripts/Build-Demo.ps1 の出力を静的サーバーに置いたもの）を録画と同じ順で巡回し、
//   Service Worker が答えられなかった GET（録れていない応答）を一覧にする。1件でもあれば終了コード 1
//
// 前提：空のDBで起動したアプリ（--base）。
// 1. 初期管理者を作る（--password を省けば乱数で作り、どこにも出さない）。サンプル（samples/ の 01〜）を取り込み、
//    ガイドの walkthrough と同じく承認・工程展開・差立を済ませ、稼働監視用に設備イベントを送る
// 2. ヘッドレスのブラウザで、日本語・英語それぞれについて全画面を巡回する。
//    画面（Pages/ の @page）＋個別画面（製造指図・作業指示・検査・ロット・出荷などの全件）＋各画面のタブ＋表の1行目のボタン
// 3. 画面が呼んだ GET /api/... の応答を CDP で全部記録し、Service Worker（scripts/demo/demo-sw.js）の形で書き出す
//
// 巡回中、API への書き込み（GET 以外。ログイン系を除く）はブラウザ側で 400 にして止める。
// 表のボタン（無効化・削除など）を押してもDBは変わらない。止めた書き込みは最後に一覧で出す（画面を開いただけで
// POST する画面があれば、デモでも「保存できません」になる合図）。
const fs = require('fs');
const os = require('os');
const path = require('path');
const crypto = require('crypto');
const { spawn, execFileSync } = require('child_process');

const arg = (name, fallback) => {
    const i = process.argv.indexOf('--' + name);
    return i >= 0 ? process.argv[i + 1] : fallback;
};

const BASE = arg('base', 'http://localhost:5213');
const USER = arg('user', 'admin');
const PASSWORD = arg('password', null) || crypto.randomBytes(18).toString('base64url') + 'aA1!';
const OUT = arg('out', null);
const CHECK = arg('check', null);
const BROWSER = arg('browser', process.platform === 'win32'
    ? 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe' : 'google-chrome');
const PORT = Number(arg('port', '9225'));
const ROOT = path.join(__dirname, '..');
const LANGS = ['ja', 'en'];
const WAIT_PAGE = 2500;   // 画面を開いてから API がそろうまで
const WAIT_CLICK = 1200;  // タブ・ボタンを押してから
const sleep = ms => new Promise(r => setTimeout(r, ms));

if (!OUT) {
    console.error('--out を指定してください（録った応答を書き出すファイル）。');
    process.exit(1);
}

// ---- API（データの準備） ----
let token = null;
async function api(method, url, body, { form, allowFail } = {}) {
    const headers = token ? { Authorization: 'Bearer ' + token } : {};
    let payload;
    if (form) {
        payload = form;
    } else if (body !== undefined) {
        headers['Content-Type'] = 'application/json';
        payload = JSON.stringify(body);
    }
    const res = await fetch(BASE + url, { method, headers, body: payload });
    const text = await res.text();
    if (!res.ok && !allowFail) throw new Error(`${method} ${url}: ${res.status} ${text.slice(0, 300)}`);
    try { return { ok: res.ok, data: text ? JSON.parse(text) : null }; } catch { return { ok: res.ok, data: text }; }
}
const items = r => (r && r.data && (r.data.items || (Array.isArray(r.data) ? r.data : null))) || [];

function zip(dir, files, dest) {
    // Windows では System32 の tar（bsdtar。-a で ZIP）。Git Bash の GNU tar は C: をホスト名と解釈して失敗する
    const tar = process.platform === 'win32'
        ? path.join(process.env.SystemRoot || 'C:\\Windows', 'System32', 'tar.exe') : null;
    if (tar) execFileSync(tar, ['-a', '-cf', dest, '-C', dir, ...files]);
    else execFileSync('zip', ['-q', '-j', dest, ...files.map(f => path.join(dir, f))]);
}

async function prepare() {
    const status = await api('GET', '/api/setup/status');
    if (status.data.setupRequired) {
        await api('POST', '/api/setup/initialize', { userName: USER, password: PASSWORD, displayName: 'システム管理者' });
        console.log('初期管理者を作りました: ' + USER);
    }
    const login = await api('POST', '/api/auth/login', { userName: USER, password: PASSWORD });
    token = login.data.accessToken;

    if (items(await api('GET', '/api/products')).length === 0) {
        const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'mes-demo-zip-'));
        for (const [kind, url] of [['master-csv', '/api/masters/csv/bundle'], ['actual-csv', '/api/actuals/csv/bundle']]) {
            const dir = path.join(ROOT, 'samples', kind);
            const files = fs.readdirSync(dir).filter(f => f.endsWith('.csv'));
            const dest = path.join(tmp, kind + '.zip');
            zip(dir, files, dest);
            const form = new FormData();
            form.append('file', new Blob([fs.readFileSync(dest)]), kind + '.zip');
            await api('POST', url, undefined, { form });
            console.log(`取り込みました: samples/${kind}（${files.length} ファイル）`);
        }
        fs.rmSync(tmp, { recursive: true, force: true });
    } else {
        console.log('品目が登録済みなので、サンプルの取込は飛ばします。');
    }

    // ガイドの walkthrough と同じ状態にする（build/Capture-GuideScreens.js の prepare と同じ手順）
    const orders = items(await api('GET', '/api/manufacturing-orders?pageSize=200'));
    const order = no => orders.find(o => o.orderNo === no);
    for (const no of ['SMP-SF-001', 'SMP-FG-001']) {
        if (!order(no)) continue;
        for (const wo of items(await api('GET', `/api/work-orders?manufacturingOrderId=${order(no).id}&pageSize=200`))) {
            await api('POST', `/api/work-orders/${wo.id}/approve`, undefined, { allowFail: true });
        }
    }
    for (const io of items(await api('GET', '/api/inspection-orders?pageSize=200'))) {
        await api('POST', `/api/inspection-orders/${io.id}/approve`, undefined, { allowFail: true });
    }
    const fg2 = order('SMP-FG-002');
    if (fg2) {
        await api('POST', `/api/manufacturing-orders/${fg2.id}/expand`, { lotNumber: null }, { allowFail: true });
        const wo10 = items(await api('GET', `/api/work-orders?manufacturingOrderId=${fg2.id}&pageSize=200`))
            .find(w => w.workOrderNo.endsWith('-10'));
        const op002 = items(await api('GET', '/api/users')).find(u => u.userName === 'op002');
        const eq02 = items(await api('GET', '/api/equipments')).find(e => e.assetNo === 'EQ-02');
        if (wo10 && op002 && eq02) {
            await api('PUT', `/api/work-orders/${wo10.id}/dispatch`,
                { assignedUserId: op002.id, assignedEquipmentId: eq02.id, dispatchOrder: 1 }, { allowFail: true });
        }
    }
    await sendEquipmentEvents();
    console.log('承認・工程展開・差立と、設備イベントの送信を済ませました。');
}

// 稼働監視の画面が空にならないよう、EQ-06（設備イベントで収集する設備）の状態の変化を送る
// （build/Capture-GuideScreens.js の prepareIntegration と同じ。Webhook の送信先は作らない）
async function sendEquipmentEvents() {
    const admin = items(await api('GET', '/api/users')).find(u => u.userName === USER);
    const key = await api('POST', '/api/api-keys', { name: '設備ゲートウェイ', userId: admin.id, expiresAt: null }, { allowFail: true });
    if (!key.ok) { console.warn('APIキーを発行できなかったので、設備イベントは送りません。'); return; }
    const now = Date.now(), at = min => new Date(now - min * 60000).toISOString();
    const events = [
        { min: 58, state: 'Running' }, { min: 41, state: 'Stopped', alarmCode: 'A-101' }, { min: 36, state: 'Running' },
        { min: 17, state: 'Setup' }, { min: 11, state: 'Running' }, { min: 3, state: 'Stopped', alarmCode: 'A-102' },
    ].map((e, i) => ({ equipmentCode: 'EQ-06', eventId: `demo-${now}-${i}`, occurredAt: at(e.min), state: e.state, alarmCode: e.alarmCode }));
    const res = await fetch(BASE + '/api/integration/v1/equipment-events', {
        method: 'POST', headers: { 'X-Api-Key': key.data.plainKey, 'Content-Type': 'application/json' },
        body: JSON.stringify({ events }),
    });
    if (!res.ok) console.warn('設備イベントを送れませんでした: ' + res.status);
}

// 巡回する画面。Pages/ の @page から、引数の無いものはそのまま、{Id} 付きは実在する ID を全部
async function routes() {
    const found = new Set();
    const walk = dir => {
        for (const e of fs.readdirSync(dir, { withFileTypes: true })) {
            const p = path.join(dir, e.name);
            if (e.isDirectory()) walk(p);
            else if (e.name.endsWith('.razor')) {
                for (const m of fs.readFileSync(p, 'utf8').matchAll(/@page\s+"([^"]*)"/g)) found.add(m[1]);
            }
        }
    };
    walk(path.join(ROOT, 'src', 'MesApp.Client.Web', 'Pages'));

    const skip = new Set(['/login', '/setup', '/change-password']);
    const ids = async (url, pick = x => x.id) => items(await api('GET', url, undefined, { allowFail: true })).map(pick).filter(x => x != null);
    const lists = {
        'manufacturing-orders': await ids('/api/manufacturing-orders?pageSize=200'),
        'work-orders': await ids('/api/work-orders?pageSize=500'),
        'inspections': await ids('/api/inspection-orders?pageSize=500'),
        'lot': [...new Set(await ids('/api/inventory/stocks?pageSize=500', s => s.lotId))],
        'shipping': await ids('/api/shipping-orders?pageSize=500'),
        'shipment-judgment': await ids('/api/shipment-judgments?pageSize=500'),
        'stocktake': await ids('/api/stocktakes?pageSize=500'),
    };
    const result = [];
    for (const route of [...found].sort()) {
        if (skip.has(route)) continue;
        if (!route.includes('{')) { result.push(route.substring(1)); continue; }
        // 例：/print/work-order/{Id:int} → work-orders の全件
        const key = route.startsWith('/manufacturing-orders/') ? 'manufacturing-orders'
            : route.startsWith('/work-orders/') || route === '/print/work-order/{Id:int}' ? 'work-orders'
            : route.startsWith('/inspections/') || route === '/print/inspection/{Id:int}' ? 'inspections'
            : route.split('/')[2];
        const list = lists[key];
        if (!list) { console.warn('ID の取り方が分からない画面を飛ばします: ' + route); continue; }
        for (const id of list) result.push(route.substring(1).replace(/\{[^}]+\}/, id));
    }
    return result;
}

// ---- CDP ----
let seq = 0;
const handlers = [];
function send(ws, method, params) {
    return new Promise((resolve, reject) => {
        const id = ++seq;
        const timer = setTimeout(() => { pending.delete(id); reject(new Error(method + ': 60秒待っても応答がありません')); }, 60000);
        pending.set(id, { resolve, reject, timer, method });
        ws.send(JSON.stringify({ id, method, params: params || {} }));
    });
}
const pending = new Map();
function attach(ws) {
    ws.addEventListener('message', ev => {
        const m = JSON.parse(ev.data);
        if (m.id && pending.has(m.id)) {
            const p = pending.get(m.id);
            pending.delete(m.id);
            clearTimeout(p.timer);
            m.error ? p.reject(new Error(p.method + ': ' + JSON.stringify(m.error))) : p.resolve(m.result);
        } else if (m.method) {
            for (const h of handlers) h(m.method, m.params);
        }
    });
}
const evalJs = (ws, expression) =>
    send(ws, 'Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true }).then(r => r.result && r.result.value);
async function waitFor(ws, expression, label, timeout = 60000) {
    const start = Date.now();
    for (;;) {
        if (await evalJs(ws, expression).catch(() => false)) return;
        if (Date.now() - start > timeout) throw new Error('待っても現れませんでした: ' + label);
        await sleep(500);
    }
}
// 画面内のリンクを押して遷移する（URL直開きでもセッションは Cookie から戻るが、読み込み直しを避けて速くする）
const go = (ws, href) => evalJs(ws, `(() => {
    const a = document.createElement('a'); a.href = ${JSON.stringify(href)}; document.body.appendChild(a);
    a.click(); a.remove(); return true; })()`);

// ---- 記録 ----
const snapshot = { token: null, pages: [], responses: { ja: {}, en: {} } };
const misses = new Map();    // --check：答えられなかった GET（キー → 言語）
const blocked = new Map();   // 止めた書き込み（メソッド＋パス → 回数）
let lang = 'ja';

function record(ws) {
    const requests = new Map();   // requestId → { method, key, status, type }
    handlers.push(async (method, params) => {
        if (method === 'Fetch.requestPaused') {
            // 書き込みは止める（ログイン系は通す）。止めた応答は Service Worker と同じ「保存できません」の形
            const u = new URL(params.request.url);
            const m = params.request.method;
            const auth = u.pathname.startsWith('/api/auth/');
            if (m === 'GET' || m === 'HEAD' || auth) {
                send(ws, 'Fetch.continueRequest', { requestId: params.requestId }).catch(() => { });
            } else {
                const k = m + ' ' + u.pathname.replace(/\/\d+(?=\/|$)/g, '/{id}');
                blocked.set(k, (blocked.get(k) || 0) + 1);
                send(ws, 'Fetch.fulfillRequest', {
                    requestId: params.requestId, responseCode: 400,
                    responseHeaders: [{ name: 'Content-Type', value: 'application/problem+json' }],
                    body: Buffer.from(JSON.stringify({ title: '録画中のため保存しません。', status: 400 })).toString('base64'),
                }).catch(() => { });
            }
            return;
        }
        if (method === 'Network.requestWillBeSent') {
            const u = new URL(params.request.url);
            const appPath = CHECK ? new URL(CHECK.replace(/\/?$/, '/')).pathname : '/';
            if (!u.pathname.startsWith(appPath + 'api/') || params.request.method !== 'GET') return;
            requests.set(params.requestId, { key: u.pathname.substring(appPath.length) + u.search, lang });
        } else if (method === 'Network.responseReceived') {
            const r = requests.get(params.requestId);
            if (!r) return;
            r.status = params.response.status;
            const h = params.response.headers;
            r.type = h['content-type'] || h['Content-Type'] || null;
            r.disposition = h['content-disposition'] || h['Content-Disposition'] || null;
            if (CHECK) {
                // 応答が届いた時点で決める。読み込みに失敗した画面は要求を中断し、loadingFinished が来ないため。
                // 録画で 404 だったもの（手順書が無い作業指示など）は、そのまま 404 が正しい
                requests.delete(params.requestId);
                const recorded = snapshot.responses.ja[r.key] || snapshot.responses.ja[r.key.split('?')[0]];
                if (r.status === 404 && !(recorded && recorded.status === 404)) misses.set(r.key, r.lang);
            }
        } else if (method === 'Network.loadingFinished') {
            const r = requests.get(params.requestId);
            if (!r) return;
            requests.delete(params.requestId);
            if (r.status === 401) return;
            try {
                const b = await send(ws, 'Network.getResponseBody', { requestId: params.requestId });
                const entry = { status: r.status, type: r.type, body: b.body };
                if (b.base64Encoded) entry.base64 = true;
                if (r.disposition) entry.disposition = r.disposition;
                snapshot.responses[r.lang][r.key] = entry;
            } catch { /* 本文が取れない（中断された）要求は記録しない */ }
        }
    });
}

// 開いている画面のタブ（.tabs の button）と、表の1行目のボタンを順に押す。タブの中のタブ（入れ子）も押す
async function exercise(ws, href) {
    const tabCount = await evalJs(ws, `document.querySelectorAll('main .tabs').length`);
    const clickRows = async () => {
        const n = await evalJs(ws, `document.querySelectorAll('main table tbody tr:first-child button').length`);
        for (let i = 0; i < n; i++) {
            const clicked = await evalJs(ws, `(() => {
                const b = document.querySelectorAll('main table tbody tr:first-child button')[${i}];
                if (!b || b.disabled) return false; b.click(); return true; })()`);
            if (!clicked) continue;
            await sleep(WAIT_CLICK);
            // ボタンで別の画面に移ったら戻す
            if (await evalJs(ws, `location.pathname.substring(new URL(document.baseURI).pathname.length) !== ${JSON.stringify(href)}`)) {
                await go(ws, href);
                await sleep(WAIT_PAGE);
                return;
            }
        }
    };
    if (!tabCount) { await clickRows(); return; }
    const outer = await evalJs(ws, `document.querySelectorAll('main .tabs')[0].querySelectorAll('button').length`);
    for (let i = 0; i < outer; i++) {
        await evalJs(ws, `(document.querySelectorAll('main .tabs')[0].querySelectorAll('button')[${i}].click(), true)`);
        await sleep(WAIT_CLICK + 800);
        const inner = await evalJs(ws, `(() => { const t = document.querySelectorAll('main .tabs'); return t.length > 1 ? t[1].querySelectorAll('button').length : 0; })()`);
        for (let j = 0; j < inner; j++) {
            await evalJs(ws, `(() => { const t = document.querySelectorAll('main .tabs')[1]; t && t.querySelectorAll('button')[${j}].click(); return true; })()`);
            await sleep(WAIT_CLICK + 800);
            await clickRows();
        }
        if (!inner) await clickRows();
    }
}

(async () => {
    let pages;
    if (CHECK) {
        Object.assign(snapshot, JSON.parse(fs.readFileSync(OUT, 'utf8')));
        pages = snapshot.pages;
        console.log(`デモを確かめます: ${CHECK}（${pages.length} 画面、言語ごと）`);
    } else {
        await prepare();
        pages = await routes();
        snapshot.pages = pages;
        console.log(`巡回する画面: ${pages.length}（言語ごと）`);
        // トークンは録画時の管理者のもの。中身は画面側で読まないのでダミーにし、初期パスワード誘導は出さない
        const login = await api('POST', '/api/auth/login', { userName: USER, password: PASSWORD });
        snapshot.token = { ...login.data, accessToken: 'demo', user: { ...login.data.user, mustChangePassword: false } };
    }
    const appUrl = (CHECK || BASE).replace(/\/?$/, '/');

    const profile = fs.mkdtempSync(path.join(os.tmpdir(), 'mes-demo-record-'));
    const browser = spawn(BROWSER, ['--headless=new', `--remote-debugging-port=${PORT}`, `--user-data-dir=${profile}`,
        '--no-first-run', '--disable-extensions', '--disable-sync', '--no-sandbox', '--window-size=1440,900', 'about:blank'],
    { stdio: 'ignore' });
    try {
        let targets;
        for (let i = 0; i < 40 && !targets; i++) {
            try { targets = await (await fetch(`http://127.0.0.1:${PORT}/json/list`)).json(); } catch { await sleep(500); }
        }
        if (!targets) throw new Error('ブラウザのデバッグポートに接続できませんでした。');
        const target = targets.find(t => t.type === 'page' && t.url === 'about:blank') || targets.find(t => t.type === 'page');
        const ws = new WebSocket(target.webSocketDebuggerUrl);
        await new Promise(r => ws.addEventListener('open', r));
        attach(ws);
        record(ws);
        // 画面の確認ダイアログ（confirm）は閉じる
        handlers.push((method) => { if (method === 'Page.javascriptDialogOpening') send(ws, 'Page.handleJavaScriptDialog', { accept: false }).catch(() => { }); });
        await send(ws, 'Page.enable');
        await send(ws, 'Runtime.enable');
        await send(ws, 'Emulation.setFocusEmulationEnabled', { enabled: true });
        await send(ws, 'Network.enable', { maxResourceBufferSize: 50 * 1024 * 1024, maxTotalBufferSize: 200 * 1024 * 1024 });
        if (!CHECK) await send(ws, 'Fetch.enable', { patterns: [{ urlPattern: BASE + '/api/*', requestStage: 'Request' }] });

        for (const l of LANGS) {
            lang = l;
            await send(ws, 'Page.navigate', { url: appUrl });
            await waitFor(ws, `document.readyState === 'complete'`, '読み込み');
            await evalJs(ws, `(localStorage.setItem('mesapp.culture', ${JSON.stringify(l)}), true)`);
            await send(ws, 'Page.reload');
            await sleep(3000);
            // 最初の言語ではログインする。次の言語はリフレッシュ Cookie でセッションが戻る
            if (await evalJs(ws, `location.pathname.includes('login') || document.querySelectorAll('input[type=password]').length > 0`)) {
                await evalJs(ws, `(() => {
                    const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;
                    const inputs = document.querySelectorAll('input');
                    const fill = (el, v) => { set.call(el, v); for (const t of ['input', 'change']) el.dispatchEvent(new Event(t, { bubbles: true })); };
                    fill(inputs[0], ${JSON.stringify(USER)});
                    fill(inputs[1], ${JSON.stringify(PASSWORD)});
                    return true; })()`);
                await sleep(300);
                await evalJs(ws, `(document.querySelector('button.btn').click(), true)`);
            }
            await waitFor(ws, `!!document.querySelector('a[href="manufacturing-orders"]')`, 'ログイン後');
            await sleep(1500);

            let n = 0;
            for (const href of pages) {
                await go(ws, href);
                await sleep(WAIT_PAGE);
                await exercise(ws, href);
                if (++n % 20 === 0) console.log(`  ${l}: ${n}/${pages.length}`);
            }
            console.log(`${l}: ${pages.length} 画面を巡回しました` + (CHECK ? '' : `（応答 ${Object.keys(snapshot.responses[l]).length} 件）`));
        }
        ws.close();
    } finally {
        if (process.platform === 'win32') {
            try { execFileSync('taskkill', ['/PID', String(browser.pid), '/T', '/F'], { stdio: 'ignore' }); } catch { /* 止まっている */ }
        } else {
            browser.kill();
        }
        await sleep(1500);
        try { fs.rmSync(profile, { recursive: true, force: true }); } catch { /* 一時プロファイルの残骸 */ }
    }

    if (CHECK) {
        if (!misses.size) { console.log('デモは録った応答だけで全画面に答えられました。'); return; }
        console.log(`録れていない GET が ${misses.size} 件あります（デモではこの画面・操作が「読み込みに失敗」になる）:\n`
            + [...misses].map(([k, l]) => `  ${l} ${k}`).join('\n'));
        process.exit(1);
    }

    // 日英で本文が同じ応答は英語側を省く（Service Worker は英語に無ければ日本語を返す）
    let same = 0;
    for (const [k, v] of Object.entries(snapshot.responses.en)) {
        const ja = snapshot.responses.ja[k];
        if (ja && ja.body === v.body && ja.status === v.status) { delete snapshot.responses.en[k]; same++; }
    }
    fs.mkdirSync(path.dirname(path.resolve(OUT)), { recursive: true });
    fs.writeFileSync(OUT, JSON.stringify(snapshot));
    const size = fs.statSync(OUT).size / 1024 / 1024;
    console.log(`書き出しました: ${OUT}（${size.toFixed(1)} MB。日本語 ${Object.keys(snapshot.responses.ja).length} 件、英語だけ違う ${Object.keys(snapshot.responses.en).length} 件、同じで省いた ${same} 件）`);
    const errors = Object.entries(snapshot.responses.ja).filter(([, v]) => v.status >= 400);
    if (errors.length) console.log('エラーで返った GET（そのまま録ってある）:\n' + errors.map(([k, v]) => `  ${v.status} ${k}`).join('\n'));
    if (blocked.size) console.log('巡回中に止めた書き込み（画面を開いただけで送るものが無いか確かめる）:\n'
        + [...blocked].map(([k, c]) => `  ${k}（${c} 回）`).join('\n'));
})().catch(e => { console.error('失敗しました: ' + e.message); process.exit(1); });
