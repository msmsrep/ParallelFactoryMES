// Parallel Factory MES クライアント用JS（帳票印刷・バーコード/QRスキャン・CSVダウンロード・写真。Spec.md 3.8）
window.mesApp = {
    // 表示言語（Spec.md 7.9）。ブラウザごとに保存する。保存領域が使えなければ既定の言語で動く
    culture: {
        get: () => {
            try { return localStorage.getItem('mesapp.culture'); } catch { return null; }
        },
        set: (name) => {
            try { localStorage.setItem('mesapp.culture', name); } catch { /* 保存できなくても切替自体は続ける */ }
        },
        setDocumentLang: (name) => { document.documentElement.lang = name; },
    },

    // メニューの「すべて表示」（Spec.md 6.1）。端末ごとに保存し、工場で選んだ機能は変えない
    menu: {
        getShowAll: () => {
            try { return localStorage.getItem('mesapp.showAllMenus') === '1'; } catch { return false; }
        },
        setShowAll: (value) => {
            try { localStorage.setItem('mesapp.showAllMenus', value ? '1' : '0'); } catch { /* 保存できなくても切替自体は続ける */ }
        },
    },

    // 帳票・ラベル出力（ブラウザの印刷ダイアログ経由でPDF保存も可能）
    print: () => window.print(),

    // マスタのラベルの実寸（CSSのpx）。並びは [コードの幅, コードの高さ, 全体の幅, 全体の高さ]
    measureLabels: container => [...container.querySelectorAll('.code-label')].map(label => {
        const whole = label.getBoundingClientRect();
        const code = label.querySelector('.code-label-code').getBoundingClientRect();
        return [code.width, code.height, whole.width, whole.height];
    }),

    // APIから取得したファイル（Base64）をダウンロードさせる（マスタのCSV出力）
    downloadFile: (fileName, base64, contentType) => {
        const binary = atob(base64);
        const bytes = new Uint8Array(binary.length);
        for (let i = 0; i < binary.length; i++) {
            bytes[i] = binary.charCodeAt(i);
        }
        const url = URL.createObjectURL(new Blob([bytes], { type: contentType || 'text/csv' }));
        const link = document.createElement('a');
        link.href = url;
        link.download = fileName;
        document.body.appendChild(link);
        link.click();
        document.body.removeChild(link);
        setTimeout(() => URL.revokeObjectURL(url), 1000);
    },

    // 不適合の写真（Spec.md 3.3）。画像の処理はブラウザに任せ、サーバーには収まった画像だけを送る
    photos: {
        createUrl: (bytes, contentType) => URL.createObjectURL(new Blob([bytes], { type: contentType })),
        revokeUrl: url => URL.revokeObjectURL(url),

        // 上限（バイト）に収まる JPEG にする。画像として読めない・収まらないときは null。
        // 描き直すので、撮影場所などの付帯情報は残らない。向きは描くときに反映される
        compress: async (bytes, maxBytes) => {
            let bitmap;
            try {
                bitmap = await createImageBitmap(new Blob([bytes]), { imageOrientation: 'from-image' });
            } catch {
                return null;
            }
            try {
                const canvas = document.createElement('canvas');
                // 端末によっては大きな canvas を描けない（約1,600万画素まで）ので、先にそこまで縮める
                let scale = Math.min(1, Math.sqrt(16000000 / (bitmap.width * bitmap.height)));
                // 長辺が320を切ると傷などが見分けられないので、そこで諦める
                while (Math.max(bitmap.width, bitmap.height) * scale >= 320) {
                    canvas.width = Math.max(1, Math.round(bitmap.width * scale));
                    canvas.height = Math.max(1, Math.round(bitmap.height * scale));
                    const context = canvas.getContext('2d');
                    context.fillStyle = '#fff'; // JPEG は透明を持てない（塗らないと黒くなる）
                    context.fillRect(0, 0, canvas.width, canvas.height);
                    context.drawImage(bitmap, 0, 0, canvas.width, canvas.height);
                    for (const quality of [0.85, 0.7]) {
                        const blob = await new Promise(resolve => canvas.toBlob(resolve, 'image/jpeg', quality));
                        if (blob && blob.size <= maxBytes) {
                            return new Uint8Array(await blob.arrayBuffer());
                        }
                    }
                    scale *= 0.8;
                }
                return null;
            } finally {
                bitmap.close();
            }
        },
    },

    // カメラでのバーコード・QRコードの読み取り（Spec.md 3.8）。同時に開くカメラは1つだけ
    scanner: {
        _current: null,
        _detector: null,

        // 'ok'＝使える、'insecure'＝HTTP接続のためブラウザが使わせない、'none'＝カメラが無い
        check: async () => {
            if (!window.isSecureContext) {
                return 'insecure';
            }
            try {
                const devices = await navigator.mediaDevices.enumerateDevices();
                return devices.some(d => d.kind === 'videoinput') ? 'ok' : 'none';
            } catch {
                return 'none';
            }
        },

        // 開始できたら 'ok'、できなければ理由を返す（文言は CameraScan.razor が決める）
        start: async function (videoId, dotNetRef) {
            const previous = this._current;
            const session = { videoId, dotNetRef, stream: null };
            this._current = session;
            if (previous) {
                this._release(previous);
                // 別の欄で開いていたカメラを閉じたことを、その欄の表示に伝える
                previous.dotNetRef.invokeMethodAsync('OnStopped').catch(() => { /* 破棄済みの欄 */ });
            }
            if (!window.isSecureContext) {
                return this._fail(session, 'insecure');
            }

            let detector;
            const video = document.getElementById(videoId);
            try {
                session.stream = await navigator.mediaDevices.getUserMedia({
                    video: { facingMode: 'environment', width: { ideal: 1280 }, height: { ideal: 720 } }
                });
                if (this._current !== session) {
                    // 許可を待つ間に止められた・別の欄で開かれた
                    this._release(session);
                    return 'cancelled';
                }
                video.srcObject = session.stream;
                await video.play();
            } catch (e) {
                const reason = e?.name === 'NotAllowedError' ? 'denied'
                    : e?.name === 'NotFoundError' ? 'none'
                    : 'failed';
                return this._fail(session, reason);
            }
            try {
                detector = await this._getDetector();
            } catch {
                return this._fail(session, 'library');
            }
            if (this._current !== session) {
                return 'cancelled';
            }

            // 1次元コードは写りかけのときに別の値に読めることがあるので、2回続けて同じ値になったら確定する
            let last = null;
            const loop = async () => {
                if (this._current !== session) {
                    return;
                }
                let value = null;
                try {
                    value = (await detector.detect(video))[0]?.rawValue || null;
                } catch {
                    // 検出の失敗は無視して次のコマへ
                }
                if (this._current !== session) {
                    return;
                }
                if (value && value === last) {
                    this.stop(videoId);
                    await dotNetRef.invokeMethodAsync('OnScanned', value);
                    return;
                }
                last = value;
                setTimeout(loop, 150);
            };
            loop();
            return 'ok';
        },

        // 自分が開いたカメラだけを止める（別の欄が開き直した後に呼ばれても、そちらは止めない）
        stop: function (videoId) {
            if (this._current?.videoId === videoId) {
                this._release(this._current);
                this._current = null;
            }
        },

        _release: session => {
            session.stream?.getTracks().forEach(t => t.stop());
            session.stream = null;
        },

        _fail: function (session, reason) {
            this._release(session);
            if (this._current !== session) {
                return 'cancelled';
            }
            this._current = null;
            return reason;
        },

        _getDetector: function () {
            this._detector ??= this._createDetector().catch(e => {
                this._detector = null; // 読み込みに失敗したら次に開いたときにやり直す
                throw e;
            });
            return this._detector;
        },

        // 帳票に印字するコードをすべて読めるブラウザの標準機能があればそれを使い、
        // 無ければ同梱のライブラリ（約1MB）を読み込む。CSP のため配信元は自分のオリジンに限る（Spec.md 7.4）
        _createDetector: async () => {
            if ('BarcodeDetector' in window) {
                try {
                    const formats = await BarcodeDetector.getSupportedFormats();
                    if (['qr_code', 'code_128', 'code_39'].every(f => formats.includes(f))) {
                        return new BarcodeDetector();
                    }
                } catch {
                    // 標準機能が動かない環境。ライブラリに任せる
                }
            }
            const urlOf = name => new URL('lib/barcode-detector/' + name, document.baseURI).href;
            await new Promise((resolve, reject) => {
                const script = document.createElement('script');
                script.src = urlOf('ponyfill.js');
                script.onload = resolve;
                script.onerror = () => { script.remove(); reject(new Error('ponyfill.js')); };
                document.head.appendChild(script);
            });
            await BarcodeDetectionAPI.prepareZXingModule({
                overrides: { locateFile: urlOf },
                fireImmediately: true
            });
            return new BarcodeDetectionAPI.BarcodeDetector();
        }
    }
};
