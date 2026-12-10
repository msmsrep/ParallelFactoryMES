using System.Text.Json;
using MesApp.Api.Localization;
using MesApp.Api.Services;
using MesApp.Core.Contracts.Integration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace MesApp.Api.Controllers.Integration;

/// <summary>
/// 連携API の生産計画の期間置換（Spec.md 3.8 連携API。docs-dev/ApsIntegrationTasks.md APSI-05。A-30-10-01 ← 関連アプリ APS）。
/// <para>
/// CSV 取込はキーで上書きするだけで行を消せないため、計画を組み直した側が「消えたキー」を数量0で打ち消す必要があった。
/// この口は範囲の計画を丸ごと本文に置き換える。権限は生産計画の CSV 取込と同じ（<see cref="CsvIntake.CanWrite"/>）
/// </para>
/// </summary>
[ApiController]
[Route("api/integration/v1")]
[Authorize(AuthenticationSchemes = ApiKeyAuthentication.IntegrationSchemes)]
[ApiExplorerSettings(GroupName = IntegrationOpenApi.DocumentName)]
public class IntegrationProductionPlansController(
    MasterCsvService masters,
    IdempotencyService idempotency,
    IOptions<JsonOptions> jsonOptions) : ControllerBase
{
    /// <summary>
    /// 製造日 from〜to（両端を含む。productCode・processCode で絞れる）の計画を消して、本文の production-plans CSV に置き換える。
    /// 本文に範囲の外の行があれば何も変えずに 422
    /// </summary>
    [HttpPost("production-plans/replace")]
    [RequestSizeLimit(CsvImport.MaxUploadBytes)]
    [ProducesResponseType<ProductionPlanReplaceResult>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProductionPlanReplaceResult>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Replace(
        [FromQuery] DateOnly? from, [FromQuery] DateOnly? to,
        [FromQuery] string? productCode = null, [FromQuery] string? processCode = null,
        [FromQuery] bool dryRun = false, CancellationToken ct = default)
    {
        if (from is not { } start || to is not { } end)
        {
            return this.BadRequestProblem(ApiText.T("置き換える製造日の範囲（from・to）を指定してください。"));
        }
        if (start > end)
        {
            return this.BadRequestProblem(ApiText.T("from は to 以前の日付にしてください。"));
        }
        var kind = CsvIntake.Find(MasterCsvKinds.ProductionPlans, CsvIntakeArea.Master)!;
        if (!CsvIntake.CanWrite(User, kind))
        {
            return Forbid();
        }
        if (await CsvImport.ReadUploadBytesAsync(Request, ct) is not { } bytes)
        {
            return this.BadRequestProblem(ApiText.T("CSVファイルが選択されていないか、内容が空です。"));
        }
        return await IdempotentRequest.RunAsync(this, idempotency, jsonOptions.Value.JsonSerializerOptions, bytes, dryRun, async () =>
        {
            var (result, deleted) = await masters.ReplaceProductionPlansAsync(
                CsvFile.Decode(bytes), start, end, Blank(productCode), Blank(processCode), dryRun, ct);
            return (result.Succeeded ? StatusCodes.Status200OK : StatusCodes.Status422UnprocessableEntity,
                new ProductionPlanReplaceResult(start, end, deleted, result));
        });
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
