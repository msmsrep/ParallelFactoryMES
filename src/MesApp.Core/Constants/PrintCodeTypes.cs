namespace MesApp.Core.Constants;

/// <summary>
/// 帳票に印字する読み取り用のコードの種類（Spec.md 3.8 帳票・ラベル発行基盤）。
/// <para>
/// 現場のリーダーに合わせて工場で1つ選ぶ（設定 <c>Printing:CodeType</c>）。値は設定ファイルに書かれるので消さない・変えない。
/// どの種類でも中身は番号の文字列だけにする（読み取り側の画面は種類を問わず同じに動く）。
/// </para>
/// </summary>
public static class PrintCodeTypes
{
    /// <summary>Code128（既定）。数字の続く番号を短く表せ、英小文字も扱える</summary>
    public const string Code128 = "Code128";

    /// <summary>QR コード。2次元コードに対応したリーダー・カメラでだけ読める</summary>
    public const string QrCode = "QrCode";

    /// <summary>Code128 と QR コードを両方印字する（リーダーが混在する現場向け）</summary>
    public const string Both = "Both";

    /// <summary>Code39（以前の既定）。Code128 を読めない古いリーダー向けに残す。英小文字は大文字になる</summary>
    public const string Code39 = "Code39";

    /// <summary>設定できる値の一覧</summary>
    public static readonly IReadOnlyList<string> All = [Code128, QrCode, Both, Code39];
}
