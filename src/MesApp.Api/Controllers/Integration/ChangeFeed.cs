using MesApp.Api.Localization;
using Microsoft.AspNetCore.Mvc;

namespace MesApp.Api.Controllers.Integration;

/// <summary>
/// 書き換わる行を「最後に変わった時刻（UTC のティック）・ID」の順に続きから読むための共通の処理
/// （連携APIの製造指図・作業指示のフィード。docs-dev/ApsIntegrationTasks.md APSI-02・03）。
/// 位置は <c>ChangeStamp</c>（整数）で比べる：SQLite は <see cref="DateTimeOffset"/> の大小を SQL にできないため
/// </summary>
internal static class ChangeFeed
{
    public const int DefaultLimit = ProductionResultsController.DefaultLimit;
    public const int MaxLimit = ProductionResultsController.MaxLimit;

    /// <summary>問い合わせの位置（省略時は先頭）をティックにする。不正なら ProblemDetails を返す</summary>
    public static (long SinceStamp, ActionResult? Error) Parse(
        ControllerBase controller, DateTimeOffset? updatedSince, long afterId, int limit)
    {
        if (afterId < 0)
        {
            return (0, controller.BadRequestProblem(ApiText.T("afterId は0以上で指定してください。")));
        }
        if (limit is < 1 or > MaxLimit)
        {
            return (0, controller.BadRequestProblem(ApiText.T("limit は1以上{0}以下で指定してください。", MaxLimit)));
        }
        return (updatedSince is { } since ? Math.Max(0, since.UtcTicks) : 0, null);
    }

    /// <summary>ティックを応答の時刻（UTC）に戻す</summary>
    public static DateTimeOffset ToTime(long stamp) => new(stamp, TimeSpan.Zero);
}
