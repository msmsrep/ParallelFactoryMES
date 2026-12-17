using MesApp.Core.Constants;

namespace MesApp.Api.Services;

/// <summary>
/// 帳票の印字設定（Spec.md 3.8 帳票・ラベル発行基盤）。設定 <c>Printing:CodeType</c> を起動時に一度だけ読む（変更には再起動が要る）。
/// </summary>
/// <remarks>
/// 現場のリーダーは工場単位で決まるので、印刷のたびに選ばせずここで1つに決める。
/// 知らない値は既定（Code128）へ落として警告する。例外にすると起動は成功して帳票を開くたびに失敗し、
/// 原因にたどり着きにくい（製造日の境界時刻と同じ扱い）。
/// </remarks>
public class PrintSettingsService
{
    public const string CodeTypeKey = "Printing:CodeType";

    public PrintSettingsService(IConfiguration configuration, ILogger<PrintSettingsService> logger)
    {
        CodeType = Resolve(configuration.GetValue<string?>(CodeTypeKey), logger);
    }

    /// <summary>印字するコードの種類（<see cref="PrintCodeTypes"/> のいずれか）</summary>
    public string CodeType { get; }

    private static string Resolve(string? raw, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return PrintCodeTypes.Code128;
        }
        var match = PrintCodeTypes.All.FirstOrDefault(t => string.Equals(t, raw.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            logger.LogWarning(
                "{Key} の値 '{Value}' は使えないため {Default} を使います（使える値: {Allowed}）。",
                CodeTypeKey, raw, PrintCodeTypes.Code128, string.Join(", ", PrintCodeTypes.All));
            return PrintCodeTypes.Code128;
        }
        return match;
    }
}
