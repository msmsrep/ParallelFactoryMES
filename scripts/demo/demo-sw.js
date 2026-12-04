// 見るだけのデモサイトの Service Worker（docs-dev/DemoSiteTasks.md DEMO-01）
// 画面から API（<base>/api/...）への通信を横取りし、録っておいた応答（api-snapshot.json）で答える。サーバーは無い。
// - GET：録った応答を返す（パスとクエリが一致 → クエリ違い → 無ければ 404）
// - auth/refresh・auth/login：録った管理者の TokenResponse を返す（開いた瞬間にログイン済みになる）
// - それ以外の書き込み：400 の ProblemDetails「デモ版のため保存できません。」（画面は Title をそのまま表示する）
// api-snapshot.json の形：
//   { "token": TokenResponse, "responses": { "ja": { "<キー>": 応答 }, "en": { ... } } }
//   キーは "api/work-orders?page=1" のように <base> からの相対パス＋クエリ。
//   応答は { "status": 200, "type": "application/json", "body": "<本文>" }。本文が2進なら "base64": true
'use strict';

const BASE = new URL('./', self.location).pathname;   // 例：/ParallelFactoryMES/demo/
const API = BASE + 'api/';
// 録った応答の版（Build-Demo.ps1 が demo-sw.js?v=<ハッシュ> として登録させる）。
// 版が変われば別の Service Worker として入れ替わるので、前の版の応答を記憶したまま答え続けない
const VERSION = new URL(self.location).searchParams.get('v') || 'dev';

let snapshotPromise = null;
function loadSnapshot() {
    if (!snapshotPromise) {
        snapshotPromise = fetch(BASE + 'api-snapshot.json?v=' + encodeURIComponent(VERSION), { cache: 'no-cache' })
            .then(r => {
                if (!r.ok) throw new Error('api-snapshot.json: ' + r.status);
                return r.json();
            })
            .catch(e => { snapshotPromise = null; throw e; });
    }
    return snapshotPromise;
}

self.addEventListener('install', () => self.skipWaiting());
self.addEventListener('activate', event => event.waitUntil(self.clients.claim()));
// demo-boot.js から：強制再読込などで制御が外れたページを制御し直す
self.addEventListener('message', event => {
    if (event.data === 'claim') event.waitUntil(self.clients.claim());
});

self.addEventListener('fetch', event => {
    const url = new URL(event.request.url);
    if (url.origin !== self.location.origin || !url.pathname.startsWith(API)) return;
    event.respondWith(handle(event.request, url));
});

const TEXT = {
    ja: {
        readOnly: 'デモ版のため保存できません。',
        noData: 'デモ版には、この画面のデータがありません。',
        broken: 'デモ版のデータを読み込めませんでした。',
        password: 'デモ版ではパスワードを変更できません。',
    },
    en: {
        readOnly: 'This is a demo. Changes cannot be saved.',
        noData: 'The demo has no data for this screen.',
        broken: 'The demo data could not be loaded.',
        password: 'The password cannot be changed in the demo.',
    },
};

async function handle(request, url) {
    const lang = (request.headers.get('Accept-Language') || '').toLowerCase().startsWith('en') ? 'en' : 'ja';
    const text = TEXT[lang];
    const path = url.pathname.substring(BASE.length);   // 例：api/work-orders
    const method = request.method.toUpperCase();

    let snapshot;
    try {
        snapshot = await loadSnapshot();
    } catch {
        return problem(500, text.broken);
    }

    if (method === 'POST' && (path === 'api/auth/refresh' || path === 'api/auth/login')) {
        return json(200, JSON.stringify(snapshot.token));
    }
    if (method === 'POST' && path === 'api/auth/logout') {
        return new Response(null, { status: 204 });
    }
    if (method === 'POST' && path === 'api/auth/change-password') {
        return problem(400, text.password);
    }
    if (method !== 'GET' && method !== 'HEAD') {
        return problem(400, text.readOnly);
    }

    const hit = find(snapshot.responses?.[lang], path, url.search)
        ?? find(snapshot.responses?.[lang === 'en' ? 'ja' : 'en'], path, url.search);
    return hit ? toResponse(hit) : problem(404, text.noData);
}

// パスとクエリが一致 → クエリを外したパス → 同じパスでクエリ違いの最初の1件
function find(table, path, search) {
    if (!table) return null;
    if (table[path + search]) return table[path + search];
    if (table[path]) return table[path];
    const prefix = path + '?';
    for (const key in table) {
        if (key.startsWith(prefix)) return table[key];
    }
    return null;
}

function toResponse(entry) {
    let body = entry.body ?? null;
    if (body !== null && entry.base64) {
        body = Uint8Array.from(atob(body), c => c.charCodeAt(0));
    }
    const headers = entry.type ? { 'Content-Type': entry.type } : {};
    if (entry.disposition) headers['Content-Disposition'] = entry.disposition;
    return new Response(entry.status === 204 ? null : body, { status: entry.status ?? 200, headers });
}

function json(status, body) {
    return new Response(body, { status, headers: { 'Content-Type': 'application/json; charset=utf-8' } });
}

function problem(status, title) {
    return new Response(JSON.stringify({ title, status }), {
        status,
        headers: { 'Content-Type': 'application/problem+json; charset=utf-8' },
    });
}
