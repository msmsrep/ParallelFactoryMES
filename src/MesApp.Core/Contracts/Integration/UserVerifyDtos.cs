namespace MesApp.Core.Contracts.Integration;

/// <summary>連携API の利用者の確認（Spec.md 3.8 連携API。docs-dev/ApsIntegrationTasks.md APSI-07）。確かめる利用者名とパスワード</summary>
public record IntegrationUserVerifyRequest(string UserName, string Password);

/// <summary>
/// 利用者の確認の結果。<paramref name="Result"/> は <see cref="IntegrationUserVerifyResults"/> の名前（外部との約束）。
/// 利用者名・表示名・ロールは <c>Verified</c> と <c>MustChangePassword</c> のときだけ入る
/// </summary>
/// <param name="UserName">MES に登録した表記の利用者名</param>
/// <param name="Roles">ロールの名前（MesRoles）の一覧。名前の順</param>
public record IntegrationUserVerifyResponse(
    string Result,
    string? UserName,
    string? DisplayName,
    List<string> Roles);

/// <summary>利用者の確認の結果の名前。<b>外部との約束</b>なので、足すだけで消さない・変えない</summary>
public static class IntegrationUserVerifyResults
{
    /// <summary>パスワードが合い、ログインできる</summary>
    public const string Verified = "Verified";

    /// <summary>利用者がいない・無効・パスワードが違う（どれかは返さない）</summary>
    public const string Invalid = "Invalid";

    /// <summary>パスワードは合ったが、ロックアウト中（パスワードが違えば Invalid。利用者の有無を当てられないように）</summary>
    public const string LockedOut = "LockedOut";

    /// <summary>パスワードは合ったが、初期パスワードのまま（MES で変えるまでログインさせない）</summary>
    public const string MustChangePassword = "MustChangePassword";
}
