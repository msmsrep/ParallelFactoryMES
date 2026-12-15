using MesApp.Core.Contracts.Integration;
using MesApp.Core.Entities;
using MesApp.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MesApp.Api.Controllers.Integration;

/// <summary>
/// 連携API の作業指示のフィード（Spec.md 3.8 連携API。docs-dev/ApsIntegrationTasks.md APSI-03。
/// B-10-20 差立・B-40-10 実績 → 関連アプリ APS）。
/// <para>
/// 作業指示は状態・差立・実績の記録と訂正で変わるので、最後に変わった時刻と ID の順に「前回の続きから」返す
/// （<see cref="IntegrationChangeFeed{T}"/>）。良品・不良・廃棄の累計は応答の時点で生産実績（訂正後の今の値）を足し上げる。
/// 取り消した作業指示も返す。参照は認証済みなら誰でも（既存の参照系と同じ）
/// </para>
/// </summary>
[ApiController]
[Route("api/integration/v1")]
[Authorize(AuthenticationSchemes = ApiKeyAuthentication.IntegrationSchemes)]
[ApiExplorerSettings(GroupName = IntegrationOpenApi.DocumentName)]
public class WorkOrderFeedController(MesAppDbContext db) : ControllerBase
{
    /// <summary>
    /// 作業指示を、最後に変わった時刻（updatedSince 以降）と ID（同じ時刻なら afterId より後）の順に返す。
    /// status は複数指定できる（status=Dispatched&amp;status=Started）
    /// </summary>
    [HttpGet("work-orders")]
    public async Task<ActionResult<IntegrationChangeFeed<WorkOrderFeedItem>>> List(
        [FromQuery] DateTimeOffset? updatedSince = null,
        [FromQuery] long afterId = 0,
        [FromQuery] string? orderNo = null,
        [FromQuery] WorkOrderStatus[]? status = null,
        [FromQuery] int limit = ChangeFeed.DefaultLimit,
        CancellationToken ct = default)
    {
        var (since, error) = ChangeFeed.Parse(this, updatedSince, afterId, limit);
        if (error is not null)
        {
            return error;
        }
        var query = db.WorkOrders.AsNoTracking()
            .Where(w => w.ChangeStamp > since || (w.ChangeStamp == since && w.Id > afterId));
        if (!string.IsNullOrWhiteSpace(orderNo))
        {
            query = query.Where(w => w.ManufacturingOrder!.OrderNo == orderNo);
        }
        if (status is { Length: > 0 })
        {
            query = query.Where(w => status.Contains(w.Status));
        }
        var rows = await query
            .OrderBy(w => w.ChangeStamp).ThenBy(w => w.Id)
            .Take(limit + 1)
            .Select(w => new
            {
                w.Id,
                w.ChangeStamp,
                w.WorkOrderNo,
                w.ManufacturingOrder!.OrderNo,
                w.ManufacturingOrder.OrderType,
                w.RoutingSequence,
                ProductCode = w.Product!.Code,
                ProcessCode = w.Process!.Code,
                WorkCenterCode = w.WorkCenter != null ? w.WorkCenter.Code : null,
                EquipmentAssetNo = w.AssignedEquipment != null ? w.AssignedEquipment.AssetNo : null,
                w.DispatchOrder,
                w.Status,
                w.PlannedQuantity,
                w.CreatedAt,
            })
            .ToListAsync(ct);
        var page = rows.Take(limit).ToList();
        if (page.Count == 0)
        {
            return new IntegrationChangeFeed<WorkOrderFeedItem>([], ChangeFeed.ToTime(since), afterId, false);
        }

        // 累計と着手・完了の日時は、ページの作業指示の分だけまとめて読んでメモリで集める
        // （SQLite は decimal の合計・日時の最大を SQL にできないため。作業指示ごとに問い合わせない）
        var ids = page.Select(w => w.Id).ToList();
        var totals = (await db.ProductionRecords.AsNoTracking()
                .Where(r => ids.Contains(r.WorkOrderId))
                .Select(r => new
                {
                    r.WorkOrderId, r.GoodQuantity, r.DefectQuantity, r.ScrapQuantity, r.ReworkQuantity, r.StartedAt, r.EndedAt,
                })
                .ToListAsync(ct))
            .GroupBy(r => r.WorkOrderId)
            .ToDictionary(g => g.Key, g => (
                Good: g.Sum(r => r.GoodQuantity), Defect: g.Sum(r => r.DefectQuantity),
                Scrap: g.Sum(r => r.ScrapQuantity), Rework: g.Sum(r => r.ReworkQuantity),
                FirstStartedAt: (DateTimeOffset?)g.Min(r => r.StartedAt), LastEndedAt: g.Max(r => r.EndedAt)));
        var histories = (await db.WorkOrderStatusHistories.AsNoTracking()
                .Where(h => ids.Contains(h.WorkOrderId))
                .Select(h => new { h.WorkOrderId, h.ToStatus, h.ChangedAt })
                .ToListAsync(ct))
            .ToLookup(h => h.WorkOrderId);

        var items = page.Select(w =>
        {
            var history = histories[w.Id].ToList();
            var total = totals.GetValueOrDefault(w.Id);
            // 着手・完了の日時は実際に作業した時刻に寄せる。状態履歴の ChangedAt は「操作した時刻」なので、
            // 実績を後から記録すると（未着手から一気に完了になり Started が残らない・完了が記録した時刻になる）作業の時刻とずれる。
            // 着手は「状態履歴の最初の着手」と「生産実績の最初の開始」の早いほう。
            // 完了は、完了したことのある作業指示なら「生産実績の最後の終了」、終了時刻の入った実績が無ければ状態履歴の最後の完了。
            // 状態履歴そのものは操作の業務履歴のまま変えない（Spec.md 5.2）
            var startedByHistory = history.Where(h => h.ToStatus == WorkOrderStatus.Started).Select(h => (DateTimeOffset?)h.ChangedAt).Min();
            var completedByHistory = history.Where(h => h.ToStatus == WorkOrderStatus.Completed).Select(h => (DateTimeOffset?)h.ChangedAt).Max();
            var started = new[] { startedByHistory, total.FirstStartedAt }.Where(t => t is not null).Min();
            var completed = completedByHistory is null ? null : total.LastEndedAt ?? completedByHistory;
            // 位置（ChangeStamp）と同じ値で返す。位置を持つ前から変わっていない行は、作成か最後の状態の変化の時刻
            var updatedAt = w.ChangeStamp > 0
                ? ChangeFeed.ToTime(w.ChangeStamp)
                : history.Select(h => h.ChangedAt).Append(w.CreatedAt).Max();
            return new WorkOrderFeedItem(
                w.Id, w.WorkOrderNo, w.OrderNo, w.OrderType.ToString(), w.RoutingSequence,
                w.ProductCode, w.ProcessCode, w.WorkCenterCode, w.EquipmentAssetNo, w.DispatchOrder,
                w.Status.ToString(), w.PlannedQuantity, started, completed,
                total.Good, total.Defect, total.Scrap, total.Rework, w.CreatedAt, updatedAt);
        }).ToList();
        return new IntegrationChangeFeed<WorkOrderFeedItem>(
            items, ChangeFeed.ToTime(page[^1].ChangeStamp), page[^1].Id, rows.Count > limit);
    }
}
