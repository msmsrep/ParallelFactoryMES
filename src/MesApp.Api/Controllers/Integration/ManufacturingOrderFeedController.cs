using MesApp.Core.Contracts.Integration;
using MesApp.Core.Entities;
using MesApp.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MesApp.Api.Controllers.Integration;

/// <summary>
/// 連携API の製造指図のフィード（Spec.md 3.8 連携API。docs-dev/ApsIntegrationTasks.md APSI-02。A-20 → 関連アプリ APS）。
/// <para>
/// 指図は承認・展開・完了・取消・変更で書き換わるので、最後に変わった時刻と ID の順に「前回の続きから」返す
/// （<see cref="IntegrationChangeFeed{T}"/>）。同じ指図は変わるたびに出直す。参照は認証済みなら誰でも（既存の参照系と同じ）
/// </para>
/// </summary>
[ApiController]
[Route("api/integration/v1")]
[Authorize(AuthenticationSchemes = ApiKeyAuthentication.IntegrationSchemes)]
[ApiExplorerSettings(GroupName = IntegrationOpenApi.DocumentName)]
public class ManufacturingOrderFeedController(MesAppDbContext db) : ControllerBase
{
    /// <summary>
    /// 製造指図を、最後に変わった時刻（updatedSince 以降）と ID（同じ時刻なら afterId より後）の順に返す。
    /// status は複数指定できる（status=Draft&amp;status=Approved）
    /// </summary>
    [HttpGet("manufacturing-orders")]
    public async Task<ActionResult<IntegrationChangeFeed<ManufacturingOrderFeedItem>>> List(
        [FromQuery] DateTimeOffset? updatedSince = null,
        [FromQuery] long afterId = 0,
        [FromQuery] ManufacturingOrderStatus[]? status = null,
        [FromQuery] string? productCode = null,
        [FromQuery] int limit = ChangeFeed.DefaultLimit,
        CancellationToken ct = default)
    {
        var (since, error) = ChangeFeed.Parse(this, updatedSince, afterId, limit);
        if (error is not null)
        {
            return error;
        }
        var query = db.ManufacturingOrders.AsNoTracking()
            .Where(o => o.ChangeStamp > since || (o.ChangeStamp == since && o.Id > afterId));
        if (status is { Length: > 0 })
        {
            query = query.Where(o => status.Contains(o.Status));
        }
        if (!string.IsNullOrWhiteSpace(productCode))
        {
            query = query.Where(o => o.Product!.Code == productCode);
        }
        var rows = await query
            .OrderBy(o => o.ChangeStamp).ThenBy(o => o.Id)
            .Take(limit + 1)
            .Select(o => new
            {
                o.Id,
                o.ChangeStamp,
                o.OrderNo,
                ProductCode = o.Product!.Code,
                o.Quantity,
                o.DueDate,
                o.OrderType,
                SourceOrderNo = o.SourceOrder != null ? o.SourceOrder.OrderNo : null,
                o.Status,
                OutputLotNumber = o.OutputLot != null ? o.OutputLot.LotNumber : null,
                o.Note,
                o.ApprovedAt,
                o.ReleasedAt,
                o.CompletedAt,
                o.CanceledAt,
                o.CreatedAt,
                o.UpdatedAt,
            })
            .ToListAsync(ct);

        var page = rows.Take(limit).ToList();
        var items = page.Select(o => new ManufacturingOrderFeedItem(
            o.Id, o.OrderNo, o.ProductCode, o.Quantity, o.DueDate, o.OrderType.ToString(), o.SourceOrderNo,
            o.Status.ToString(), o.OutputLotNumber, o.Note,
            o.ApprovedAt, o.ReleasedAt, o.CompletedAt, o.CanceledAt, o.CreatedAt,
            // 位置（ChangeStamp）と同じ値で返す（PostgreSQL の時刻はマイクロ秒までなので UpdatedAt とずれる）。
            // 位置を持つ前から変わっていない行は UpdatedAt
            o.ChangeStamp > 0 ? ChangeFeed.ToTime(o.ChangeStamp) : o.UpdatedAt)).ToList();
        return page.Count == 0
            ? new IntegrationChangeFeed<ManufacturingOrderFeedItem>(items, ChangeFeed.ToTime(since), afterId, false)
            : new IntegrationChangeFeed<ManufacturingOrderFeedItem>(
                items, ChangeFeed.ToTime(page[^1].ChangeStamp), page[^1].Id, rows.Count > limit);
    }
}
