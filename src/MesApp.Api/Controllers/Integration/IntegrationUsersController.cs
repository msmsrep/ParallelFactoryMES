using System.Security.Claims;
using MesApp.Api.Localization;
using MesApp.Core.Abstractions;
using MesApp.Core.Constants;
using MesApp.Core.Contracts.Integration;
using MesApp.Core.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace MesApp.Api.Controllers.Integration;

/// <summary>
/// 連携API の利用者の確認（Spec.md 3.8 連携API。docs-dev/ApsIntegrationTasks.md APSI-07。関連アプリ APS の spec.md 7.3 の 7）。
/// <para>
/// 関連アプリが MES の利用者でログインさせるために、利用者名とパスワードを MES のログインと同じ判定
/// （無効な利用者は通さない・ロックアウト中は通さない・間違いはロックアウトの失敗回数に数える）で確かめる。
/// トークン・リフレッシュトークン・Cookie は出さない（画面用の <c>api/auth/login</c> を使わせると、使われないリフレッシュトークンが溜まるため）。
/// </para>
/// <para>
/// APIキーでだけ呼べる（画面のログインの JWT は通さない。パスワードを試す口を画面の利用者に開かない）。
/// キーの利用者に生産管理者かシステム管理者のロールが要る。判定の結果は 200 で返し、401・403 はキーが通らないときだけにする。
/// 「利用者がいない・無効・パスワードが違う」は <c>Invalid</c> にまとめ、どれかは返さない（利用者名を当てられないように）。
/// ロックアウト中も、パスワードが違えば <c>Invalid</c> にする（<c>LockedOut</c> はパスワードが合ったときだけ）
/// </para>
/// </summary>
[ApiController]
[Route("api/integration/v1/users")]
[Authorize(AuthenticationSchemes = ApiKeyAuthentication.Scheme)]
[ApiExplorerSettings(GroupName = IntegrationOpenApi.DocumentName)]
public class IntegrationUsersController(
    UserManager<AppUser> userManager,
    SignInManager<AppUser> signInManager,
    IAuditLogger auditLogger) : ControllerBase
{
    /// <summary>利用者がいないときにも同じ手間のハッシュの照合をして、応答時間から利用者の有無を当てられないようにする</summary>
    private static string? _dummyHash;

    /// <summary>利用者名とパスワードを確かめる（本文は <see cref="IntegrationUserVerifyRequest"/>）</summary>
    [HttpPost("verify")]
    [Authorize(Roles = MesRoleGroups.ProductionManage)]
    [ProducesResponseType<IntegrationUserVerifyResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IntegrationUserVerifyResponse>> Verify(IntegrationUserVerifyRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.UserName) || request.Password is null)
        {
            return this.BadRequestProblem(ApiText.T("userName と password を指定してください。"));
        }

        var apiKeyName = User.FindFirstValue(MesClaimTypes.ApiKeyName);
        var user = await userManager.FindByNameAsync(request.UserName.Trim());
        if (user is null || !user.IsActive)
        {
            _dummyHash ??= userManager.PasswordHasher.HashPassword(new AppUser(), Guid.NewGuid().ToString("N"));
            userManager.PasswordHasher.VerifyHashedPassword(new AppUser(), _dummyHash, request.Password);
            await auditLogger.LogAsync("Auth", "IntegrationVerifyFailed", "User", user?.Id,
                detail: new { apiKeyName, userName = request.UserName, result = IntegrationUserVerifyResults.Invalid }, ct: ct);
            return Result(IntegrationUserVerifyResults.Invalid);
        }

        // lockoutOnFailure: true → 画面のログインと同じ失敗回数に数える（Spec.md 7.4 総当たり対策）
        var signIn = await signInManager.CheckPasswordSignInAsync(user, request.Password, lockoutOnFailure: true);
        string result;
        if (signIn.IsLockedOut)
        {
            // ロックアウト中は Identity がパスワードを照合しないので、ここで照合して合ったときだけ LockedOut を返す。
            // 間違いにも LockedOut を返すと、5回間違えた後の応答（と照合を省いた応答時間）で利用者の有無が分かる。
            // この照合は失敗回数に数えない（ロックアウト中の間違いを数えないのは画面のログインと同じ）
            result = await userManager.CheckPasswordAsync(user, request.Password)
                ? IntegrationUserVerifyResults.LockedOut
                : IntegrationUserVerifyResults.Invalid;
        }
        else if (!signIn.Succeeded)
        {
            result = IntegrationUserVerifyResults.Invalid;
        }
        else
        {
            result = user.MustChangePassword ? IntegrationUserVerifyResults.MustChangePassword : IntegrationUserVerifyResults.Verified;
        }

        await auditLogger.LogAsync("Auth",
            result == IntegrationUserVerifyResults.Verified ? "IntegrationVerify" : "IntegrationVerifyFailed",
            "User", user.Id, detail: new { apiKeyName, result }, ct: ct);
        if (result is IntegrationUserVerifyResults.Invalid or IntegrationUserVerifyResults.LockedOut)
        {
            return Result(result);
        }

        var roles = await userManager.GetRolesAsync(user);
        return new IntegrationUserVerifyResponse(
            result, user.UserName, user.DisplayName, [.. roles.Order(StringComparer.Ordinal)]);
    }

    private static IntegrationUserVerifyResponse Result(string result) => new(result, null, null, []);
}
