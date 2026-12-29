using MesApp.Api.Localization;
using MesApp.Api.Services;
using MesApp.Core.Constants;
using MesApp.Core.Contracts.Onboarding;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MesApp.Api.Controllers;

/// <summary>
/// 導入ナビ：使う機能の選択と導入の進み具合（Spec.md 3.8。業務プロセスには当たらない共通基盤）。
/// 選択は案内であって権限ではない。ほかの API の権限と業務の判定は、選択を見ない。
/// </summary>
[ApiController]
[Route("api/onboarding")]
[Authorize]
public class OnboardingController(OnboardingService onboarding) : ControllerBase
{
    /// <summary>使う機能の選択。工場で1つ</summary>
    [HttpGet("selection")]
    public async Task<ActionResult<OnboardingSelectionResponse>> GetSelection(CancellationToken ct) =>
        await onboarding.GetSelectionAsync(ct);

    /// <summary>使う機能の選択を保存する。送った一覧で置き換える</summary>
    [HttpPut("selection")]
    [Authorize(Roles = MesRoleGroups.UserAdmin)]
    public async Task<ActionResult<OnboardingSelectionResponse>> SaveSelection(
        SaveOnboardingSelectionRequest request, CancellationToken ct)
    {
        if (await onboarding.SaveSelectionAsync(request.Features, ct) is { } error)
        {
            return this.BadRequestProblem(error);
        }
        return await onboarding.GetSelectionAsync(ct);
    }

    /// <summary>選んだ機能の手順の進み具合。未選択なら必須の機能（base）の手順を返す</summary>
    [HttpGet("progress")]
    public async Task<ActionResult<OnboardingProgressResponse>> GetProgress(CancellationToken ct) =>
        await onboarding.GetProgressAsync(ct);

    /// <summary>
    /// 登録したマスタの名前が入った「使い方」に要る値。品目を省くと、工順のある品目のうちコード順で最初のものを返す
    /// </summary>
    [HttpGet("usage")]
    public async Task<ActionResult<OnboardingUsageResponse>> GetUsage([FromQuery] int? productId, CancellationToken ct) =>
        await onboarding.GetUsageAsync(productId, ct) is { } usage
            ? usage
            : this.NotFoundProblem(ApiText.T("品目ID {0} は、有効な製品・半製品として登録されていません。", productId!.Value));
}
