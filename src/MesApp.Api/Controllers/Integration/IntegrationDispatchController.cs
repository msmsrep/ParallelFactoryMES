using System.Security.Claims;
using System.Text.Json;
using MesApp.Api.Localization;
using MesApp.Api.Services;
using MesApp.Core.Constants;
using MesApp.Core.Contracts.Integration;
using MesApp.Core.Contracts.Production;
using MesApp.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MesApp.Api.Controllers.Integration;

/// <summary>
/// 連携API の差立の受け口（Spec.md 3.8 連携API。docs-dev/ApsIntegrationTasks.md APSI-04。B-10-20-02〜03 ← 関連アプリ APS）。
/// <para>
/// 作業指示ごとに画面の差立と同じ <see cref="WorkOrderDispatchService"/> を通し（状態・設備の状態・候補設備・スキル照合）、
/// 1件ごとの採否を返す（全件拒否でも 200。設備イベントの受信と同じ）。差立の規則は MES だけが持ち、送る側は結果を受け取るだけにする。
/// <c>atomic=true</c> は1件でも拒否なら全件を戻し、<c>dryRun=true</c> は判定だけして必ず戻す（Webhook も積まれない）。
/// <c>Idempotency-Key</c> で送り直しの二重処理を防ぐ
/// </para>
/// </summary>
[ApiController]
[Route("api/integration/v1")]
[Authorize(AuthenticationSchemes = ApiKeyAuthentication.IntegrationSchemes)]
[ApiExplorerSettings(GroupName = IntegrationOpenApi.DocumentName)]
public class IntegrationDispatchController(
    MesAppDbContext db,
    WorkOrderDispatchService dispatcher,
    IdempotencyService idempotency,
    IOptions<JsonOptions> jsonOptions) : ControllerBase
{
    public const int MaxItems = 1000;

    /// <summary>作業指示番号・設備・着手順の配列を差立する（本文は <see cref="IntegrationDispatchRequest"/>）</summary>
    [HttpPost("work-orders/dispatch")]
    [Authorize(Roles = MesRoleGroups.ProductionManage)]
    [Consumes("application/json")]
    [ProducesResponseType<IntegrationDispatchResult>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Dispatch(
        [FromQuery] bool atomic = false, [FromQuery] bool dryRun = false, CancellationToken ct = default)
    {
        // 本文は Idempotency-Key のハッシュにも使うので、自分で読む
        using var buffer = new MemoryStream();
        await Request.Body.CopyToAsync(buffer, ct);
        var body = buffer.ToArray();
        IntegrationDispatchRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<IntegrationDispatchRequest>(body, jsonOptions.Value.JsonSerializerOptions);
        }
        catch (JsonException)
        {
            request = null;
        }
        if (request?.Items is not { Count: > 0 } items || items.Any(i => i is null))
        {
            return this.BadRequestProblem(ApiText.T("items に差立する作業指示を1件以上指定してください。"));
        }
        if (items.Count > MaxItems)
        {
            return this.BadRequestProblem(ApiText.T("items は{0}件以内にしてください。", MaxItems));
        }
        return await IdempotentRequest.RunAsync(this, idempotency, jsonOptions.Value.JsonSerializerOptions, body, dryRun,
            async () => (StatusCodes.Status200OK, await DispatchAsync(items, atomic, dryRun, ct)));
    }

    private async Task<IntegrationDispatchResult> DispatchAsync(
        List<IntegrationDispatchItem> items, bool atomic, bool dryRun, CancellationToken ct)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var numbers = items.Select(i => i.WorkOrderNo).Distinct().ToList();
        var assetNos = items.Select(i => i.EquipmentAssetNo).Distinct().ToList();
        var equipmentIds = await db.Equipments.AsNoTracking()
            .Where(e => assetNos.Contains(e.AssetNo))
            .ToDictionaryAsync(e => e.AssetNo, e => e.Id, StringComparer.Ordinal, ct);

        // 全件を戻せるよう、atomic・dryRun のときだけ1つのトランザクションにする。
        // そうでなければ1件ずつ保存する（拒否は変更の前に判定されるので、拒否した件は何も残さない）
        await using var transaction = atomic || dryRun ? await db.Database.BeginTransactionAsync(ct) : null;
        var results = new List<IntegrationDispatchItemResult>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            IntegrationDispatchItemResult Reject(string code, string message) => new(index, item.WorkOrderNo, false, code, message);
            if (!seen.Add(item.WorkOrderNo))
            {
                results.Add(Reject(WorkOrderDispatchService.Codes.Duplicate,
                    ApiText.T("作業指示 '{0}' が同じ要求に2回以上あります。", item.WorkOrderNo)));
                continue;
            }
            var workOrder = await db.WorkOrders.FirstOrDefaultAsync(w => w.WorkOrderNo == item.WorkOrderNo, ct);
            if (workOrder is null)
            {
                results.Add(Reject(WorkOrderDispatchService.Codes.WorkOrderNotFound,
                    ApiText.T("作業指示 '{0}' は登録されていません。", item.WorkOrderNo)));
                continue;
            }
            if (!equipmentIds.TryGetValue(item.EquipmentAssetNo ?? string.Empty, out var equipmentId))
            {
                results.Add(Reject(WorkOrderDispatchService.Codes.EquipmentNotFound,
                    ApiText.T("設備 '{0}' は登録されていません。", item.EquipmentAssetNo ?? string.Empty)));
                continue;
            }
            // 割当作業者は今の値のまま（送る側が決めるのは設備と着手順だけ）
            var outcome = await dispatcher.DispatchAsync(workOrder,
                new DispatchRequest(workOrder.AssignedUserId, equipmentId, item.DispatchOrder), userId, ct);
            results.Add(outcome.Failed
                ? Reject(outcome.Code ?? WorkOrderDispatchService.Codes.InvalidStatus, outcome.Error ?? string.Empty)
                : new IntegrationDispatchItemResult(index, item.WorkOrderNo, true, null, null));
        }

        var rejected = results.Count(r => !r.Accepted);
        var applied = !dryRun && !(atomic && rejected > 0);
        if (transaction is not null)
        {
            if (applied)
            {
                await transaction.CommitAsync(ct);
            }
            else
            {
                await transaction.RollbackAsync(ct);
                // 戻した変更を追跡に残さない（同じ要求の中で後から保存しないため）
                db.ChangeTracker.Clear();
            }
        }
        return new IntegrationDispatchResult(applied, dryRun, results.Count - rejected, rejected, results);
    }
}
