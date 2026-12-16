namespace MesApp.Api;

/// <summary>
/// ブラウザ向けのセキュリティヘッダを全応答に付ける（Spec.md 7.4）。
/// HTTPかHTTPSか・リバースプロキシの有無に関係なく効くものだけを付け、HSTS・HTTPSリダイレクトは付けない（改訂27の方針）。
/// </summary>
public static class SecurityHeaders
{
    /// <summary>
    /// Blazor WebAssembly が動く最小の許可。スクリプトは同じオリジンの配信物だけ（WASMの実行に 'wasm-unsafe-eval' が要る）、
    /// 通信も同じオリジンのAPIだけ。スタイルは画面の style 属性が多いので 'unsafe-inline' を許す（スクリプトは許さない）。
    /// 画像は favicon とバーコードの data: と、CSV ダウンロードの blob: を許す
    /// </summary>
    internal const string ContentSecurityPolicy =
        "default-src 'self'; " +
        "script-src 'self' 'wasm-unsafe-eval'; " +
        "style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data: blob:; " +
        "connect-src 'self'; " +
        "object-src 'none'; " +
        "base-uri 'self'; " +
        "form-action 'self'; " +
        "frame-ancestors 'none'";

    /// <summary>カメラはバーコード読み取り（Spec.md 3.8）のため自分のオリジンにだけ許す</summary>
    internal const string PermissionsPolicy = "camera=(self), microphone=(), geolocation=(), payment=(), usb=()";

    public static void UseSecurityHeaders(this WebApplication app)
    {
        app.Use((context, next) =>
        {
            // 例外ハンドラは応答のヘッダを消してから書き直すので、送り出す直前に付ける
            context.Response.OnStarting(static state =>
            {
                var headers = ((HttpContext)state).Response.Headers;
                headers.TryAdd("Content-Security-Policy", ContentSecurityPolicy);
                headers.TryAdd("X-Content-Type-Options", "nosniff");
                headers.TryAdd("X-Frame-Options", "DENY");
                headers.TryAdd("Referrer-Policy", "same-origin");
                headers.TryAdd("Permissions-Policy", PermissionsPolicy);
                return Task.CompletedTask;
            }, context);
            return next(context);
        });
    }
}
