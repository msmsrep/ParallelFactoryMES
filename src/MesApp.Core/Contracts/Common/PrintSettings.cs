namespace MesApp.Core.Contracts.Common;

/// <summary>
/// 帳票の印字設定（Spec.md 3.8 帳票・ラベル発行基盤）。
/// </summary>
/// <remarks>
/// 現場のリーダーは工場単位で決まるので、印刷のたびに選ばせずサーバーの設定で1つに決める。
/// 画面はここで受け取った種類でコードを描くだけにする。
/// </remarks>
public record PrintSettingsResponse(
    /// <summary>印字するコードの種類（<see cref="MesApp.Core.Constants.PrintCodeTypes"/> のいずれか）</summary>
    string CodeType);
