// 画面の明るさとテーマカラー（Spec.md 7.10）。最初の描画の前に決めるため、app.js と分けて <head> で読む
// （CSP がインラインのスクリプトを許さないので index.html には書けない）。
// 選択はブラウザごとに保存する。保存領域が使えなければ既定（ライト・緑）で動く
window.mesAppTheme = (() => {
    // 先頭が既定。知らない値が保存されていたら既定にする
    const modes = ['light', 'dark', 'auto'];
    const colors = ['green', 'blue', 'purple', 'gray'];
    const pick = (allowed, value) => (allowed.includes(value) ? value : allowed[0]);
    const load = (key) => {
        try { return localStorage.getItem(key); } catch { return null; }
    };
    const save = (key, value) => {
        try { localStorage.setItem(key, value); } catch { /* 保存できなくても切替自体は続ける */ }
    };
    const osDark = window.matchMedia('(prefers-color-scheme: dark)');
    let mode = pick(modes, load('mesapp.theme'));
    let color = pick(colors, load('mesapp.color'));
    const apply = () => {
        const dark = mode === 'dark' || (mode === 'auto' && osDark.matches);
        document.documentElement.dataset.theme = dark ? 'dark' : 'light';
        document.documentElement.dataset.color = color;
    };
    // 「端末に合わせる」のときは、使っている途中で端末の設定が変わっても追従する
    osDark.addEventListener('change', apply);
    apply();
    return {
        get: () => mode,
        set: (value) => {
            mode = pick(modes, value);
            save('mesapp.theme', mode);
            apply();
        },
        getColor: () => color,
        setColor: (value) => {
            color = pick(colors, value);
            save('mesapp.color', color);
            apply();
        },
    };
})();
