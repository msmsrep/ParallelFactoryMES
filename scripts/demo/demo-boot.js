// 見るだけのデモサイトの起動（docs-dev/DemoSiteTasks.md DEMO-01）
// Service Worker（demo-sw.js）がこのページの通信を横取りし始めてから Blazor を起動する。
// 先に起動すると、最初の API 呼び出し（auth/refresh）が Pages に届いて 404 になり、ログイン画面に落ちる。
(async () => {
    'use strict';
    const base = new URL(document.baseURI).pathname;   // 例：/ParallelFactoryMES/demo/

    // ?lang=en|ja：表示言語を決めてから起動する（英語版ガイドからのリンク用。アプリは保存が無ければ日本語で開く）。
    // 保存先はアプリと同じ localStorage の mesapp.culture（wwwroot/js/app.js）
    const params = new URLSearchParams(location.search);
    const lang = params.get('lang');
    if (lang === 'en' || lang === 'ja') {
        try { localStorage.setItem('mesapp.culture', lang); } catch { }
        params.delete('lang');
        const rest = params.toString();
        history.replaceState(null, '', location.pathname + (rest ? '?' + rest : '') + location.hash);
    }

    // 404.html から来た深いリンク（?p=<元のパス>）を元の URL に戻す。デモの中のパスだけ受け付ける
    const original = params.get('p');
    if (original && original.startsWith(base)) {
        history.replaceState(null, '', original);
    }

    // 「デモ版」の帯。画面の配置を崩さないよう右下に重ねる
    const en = (() => { try { return (localStorage.getItem('mesapp.culture') || '').startsWith('en'); } catch { return false; } })();
    const badge = document.createElement('div');
    badge.textContent = en ? 'Demo (view only — changes are not saved)' : 'デモ版（見るだけ。保存はできません）';
    badge.setAttribute('role', 'note');
    badge.style.cssText = 'position:fixed;right:12px;bottom:12px;z-index:10000;padding:6px 12px;border-radius:6px;'
        + 'background:#125F4B;color:#fff;font-size:12px;opacity:.85;pointer-events:none;';
    document.body.appendChild(badge);

    const fail = message => {
        const app = document.getElementById('app');
        if (app) app.textContent = message;
    };
    if (!('serviceWorker' in navigator)) {
        fail(en ? 'This browser cannot run the demo (Service Worker is not available).'
                : 'このブラウザではデモを動かせません（Service Worker が使えません）。');
        return;
    }

    try {
        // __DEMO_VERSION__ は Build-Demo.ps1 が録った応答のハッシュに置き換える（応答を差し替えたら Service Worker も入れ替わる）
        const scriptUrl = base + 'demo-sw.js?v=__DEMO_VERSION__';
        const registration = await navigator.serviceWorker.register(scriptUrl, { scope: base });
        await navigator.serviceWorker.ready;
        const current = navigator.serviceWorker.controller;
        if (current && !current.scriptURL.endsWith(scriptUrl)) {
            // 前の版の Service Worker がまだこのページを握っている。新しい版に替わるのを待つ（skipWaiting で即座に替わる）
            await new Promise(resolve => {
                navigator.serviceWorker.addEventListener('controllerchange', resolve, { once: true });
                setTimeout(resolve, 3000);
            });
        }
        if (!navigator.serviceWorker.controller) {
            // 初回訪問（有効になった直後）や強制再読込では、まだ制御されていない。制御が始まるのを待つ
            const controlled = new Promise(resolve =>
                navigator.serviceWorker.addEventListener('controllerchange', resolve, { once: true }));
            registration.active?.postMessage('claim');
            const ok = await Promise.race([controlled.then(() => true), new Promise(r => setTimeout(() => r(false), 3000))]);
            if (!ok) {
                // それでも制御されなければ1回だけ読み込み直す（無限に繰り返さない）
                let reloaded = false;
                try { reloaded = sessionStorage.getItem('mesapp.demo.reloaded') === '1'; sessionStorage.setItem('mesapp.demo.reloaded', '1'); } catch { }
                if (!reloaded) { location.reload(); return; }
                fail(en ? 'The demo could not start. Please reload the page.' : 'デモを起動できませんでした。ページを読み込み直してください。');
                return;
            }
        }
        try { sessionStorage.removeItem('mesapp.demo.reloaded'); } catch { }
    } catch (e) {
        console.error(e);
        fail(en ? 'The demo could not start.' : 'デモを起動できませんでした。');
        return;
    }

    Blazor.start();
})();
