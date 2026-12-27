// 画面の明るさ（Spec.md 7.10）。最初の描画の前に決めるため、app.js と分けて <head> で読む
// （CSP がインラインのスクリプトを許さないので index.html には書けない）。
// 選択はブラウザごとに保存する。保存領域が使えなければ既定のライトで動く
window.mesAppTheme = (() => {
    const key = 'mesapp.theme';
    const osDark = window.matchMedia('(prefers-color-scheme: dark)');
    const normalize = (mode) => (mode === 'dark' || mode === 'auto' ? mode : 'light');
    const load = () => {
        try { return normalize(localStorage.getItem(key)); } catch { return 'light'; }
    };
    let mode = load();
    const apply = () => {
        const dark = mode === 'dark' || (mode === 'auto' && osDark.matches);
        document.documentElement.dataset.theme = dark ? 'dark' : 'light';
    };
    // 「端末に合わせる」のときは、使っている途中で端末の設定が変わっても追従する
    osDark.addEventListener('change', apply);
    apply();
    return {
        get: () => mode,
        set: (value) => {
            mode = normalize(value);
            try { localStorage.setItem(key, mode); } catch { /* 保存できなくても切替自体は続ける */ }
            apply();
        },
    };
})();
