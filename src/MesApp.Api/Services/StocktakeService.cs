using MesApp.Core.Localization;
using MesApp.Api.Localization;
using MesApp.Core.Abstractions;
using MesApp.Core.Contracts.Inventory;
using MesApp.Core.Entities;
using MesApp.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace MesApp.Api.Services;

/// <summary>
/// 棚卸（D-50-10）：指示作成（理論在庫のスナップショット）→実棚数登録→確定（差異調整）。
/// <para>保存と監査ログまで行う。状態は Controller で代入せず本サービス経由で変更する。</para>
/// </summary>
public sealed class StocktakeService(
    MesAppDbContext db,
    InventoryService inventory,
    NumberingService numbering,
    AdjustmentDayTotalService dayTotals,
    IAuditLogger auditLogger)
{
    /// <summary>
    /// 棚卸指示の作成（D-50-10-01。現在庫（数量&gt;0）のスナップショットを明細化）。
    /// stocktakeNo を渡すとその番号で登録する（CSV取込で後続の行から棚卸を指すため。空なら自動採番）
    /// </summary>
    public async Task<Outcome<Stocktake>> CreateAsync(
        StocktakeCreateRequest request, string? stocktakeNo, string? userId, CancellationToken ct)
    {
        if (request.TargetLocationId is int locationId
            && !await db.Locations.AnyAsync(l => l.Id == locationId, ct))
        {
            return Outcome<Stocktake>.Invalid(ApiText.T("存在しないロケーションIDです。"));
        }

        var stocksQuery = db.InventoryStocks.AsNoTracking().Where(s => s.Quantity > 0);
        if (request.TargetLocationId is not null)
        {
            stocksQuery = stocksQuery.Where(s => s.LocationId == request.TargetLocationId);
        }
        var stocks = await stocksQuery.ToListAsync(ct);
        if (stocks.Count == 0)
        {
            return Outcome<Stocktake>.Invalid(ApiText.T("対象在庫がありません。"));
        }

        if (string.IsNullOrWhiteSpace(stocktakeNo))
        {
            stocktakeNo = await numbering.NextStocktakeNoAsync(ct);
        }
        else if (NumberingService.IsAutoNumberFormat(stocktakeNo, NumberingService.StocktakeNoPrefix))
        {
            return Outcome<Stocktake>.Invalid(
                ApiText.T("棚卸番号 '{0}' は自動採番の形式（{1}〜）と重なるため指定できません。", stocktakeNo, NumberingService.StocktakeNoPrefix));
        }
        else if (await db.Stocktakes.AnyAsync(x => x.StocktakeNo == stocktakeNo, ct))
        {
            return Outcome<Stocktake>.Conflict(ApiText.T("棚卸番号 '{0}' は既に存在します。", stocktakeNo));
        }

        var stocktake = new Stocktake
        {
            StocktakeNo = stocktakeNo,
            TargetLocationId = request.TargetLocationId,
            CreatedByUserId = userId,
            Lines = stocks.Select(s => new StocktakeLine
            {
                ProductId = s.ProductId,
                LotId = s.LotId,
                LocationId = s.LocationId,
                TheoreticalQuantity = s.Quantity,
            }).ToList(),
        };
        db.Stocktakes.Add(stocktake);
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Inventory", "StocktakeCreate", nameof(Stocktake), stocktake.Id.ToString(),
            detail: $"stocktakeNo={stocktake.StocktakeNo}, lines={stocktake.Lines.Count}", ct: ct);
        return Outcome<Stocktake>.Ok(stocktake);
    }

    /// <summary>実棚数の登録（D-50-10-02。部分登録可・上書き可）</summary>
    public async Task<Outcome<Stocktake>> RegisterCountsAsync(
        int id, StocktakeCountRequest request, CancellationToken ct)
    {
        var stocktake = await db.Stocktakes.Include(s => s.Lines)
            .FirstOrDefaultAsync(s => s.Id == id, ct);
        if (stocktake is null)
        {
            return Outcome<Stocktake>.NotFound(ApiText.T("存在しない棚卸IDです。"));
        }
        if (stocktake.Status != StocktakeStatus.Instructed)
        {
            return Outcome<Stocktake>.Conflict(ApiText.T("状態 '{0}' の棚卸には登録できません。", EnumLabels.Of(stocktake.Status)));
        }

        var lineById = stocktake.Lines.ToDictionary(l => l.Id);
        // 実棚数は差異調整（＝在庫の増減）の根拠になるので、上書き前の値も残す（Spec.md 7.6）
        var changes = new List<object>();
        foreach (var count in request.Counts)
        {
            if (!lineById.TryGetValue(count.LineId, out var line))
            {
                return Outcome<Stocktake>.Invalid(ApiText.T("存在しない明細ID {0} が含まれています。", count.LineId));
            }
            changes.Add(new
            {
                lineId = line.Id,
                theoretical = line.TheoreticalQuantity,
                before = line.CountedQuantity,
                after = count.CountedQuantity,
            });
            line.CountedQuantity = count.CountedQuantity;
        }
        Touch(stocktake);
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Inventory", "StocktakeCount", nameof(Stocktake), id.ToString(),
            detail: new { stocktakeNo = stocktake.StocktakeNo, counts = changes }, ct: ct);
        return Outcome<Stocktake>.Ok(stocktake);
    }

    /// <summary>
    /// 棚卸確定（D-50-10-05）。実棚入力済みの明細について現在庫との差異を棚卸調整で反映する（D-50-10-04）。
    /// どれか1つの明細で、同じ製造日にそのロット×ロケーションへした調整・棚卸調整の差の合計（この明細の差 = 実棚 − 今の在庫 を含む。
    /// <see cref="AdjustmentDayTotalService"/>）の絶対値が品目の <see cref="Product.AdjustApprovalThreshold"/> を超えると、
    /// 在庫は動かさずに承認待ち（<see cref="StocktakeStatus.PendingApproval"/>）にする（docs-dev/InventoryApprovalTasks.md 決定事項1-2・2-2）。
    /// 明細ごとの差だけで判定すると、棚卸を作り直してしきい値以下の差を繰り返し確定することで承認を避けられる。
    /// 呼び出し側は戻り値の状態で、確定したか承認待ちにしたかを見分ける
    /// </summary>
    public async Task<Outcome<Stocktake>> FinalizeAsync(int id, string? userId, CancellationToken ct)
    {
        var stocktake = await LoadWithLinesAsync(id, ct);
        if (stocktake is null)
        {
            return Outcome<Stocktake>.NotFound(ApiText.T("存在しない棚卸IDです。"));
        }
        if (stocktake.Status != StocktakeStatus.Instructed)
        {
            return Outcome<Stocktake>.Conflict(ApiText.T("状態 '{0}' の棚卸は確定できません。", EnumLabels.Of(stocktake.Status)));
        }
        if (stocktake.Lines.All(l => l.CountedQuantity is null))
        {
            return Outcome<Stocktake>.Invalid(ApiText.T("実棚数が1件も登録されていません。"));
        }

        var exceeded = new List<object>();
        foreach (var line in stocktake.Lines)
        {
            line.ApprovalDayTotalDelta = null;
            if (line.CountedQuantity is null || line.Product!.AdjustApprovalThreshold is not { } threshold)
            {
                continue;
            }
            var current = await CurrentQuantityAsync(line, ct);
            var delta = line.CountedQuantity.Value - current;
            if (delta == 0)
            {
                continue;
            }
            var dayTotal = await dayTotals.GetAsync(line.LotId, line.LocationId, ct) + delta;
            line.ApprovalDayTotalDelta = dayTotal;
            if (Math.Abs(dayTotal) > threshold)
            {
                exceeded.Add(new { lot = line.Lot!.LotNumber, line.LocationId, before = current, after = line.CountedQuantity, dayTotal, threshold });
            }
        }
        if (exceeded.Count > 0)
        {
            stocktake.Status = StocktakeStatus.PendingApproval;
            stocktake.ApprovalRequestedByUserId = userId;
            stocktake.ApprovalRequestedAt = DateTimeOffset.UtcNow;
            stocktake.RejectionReason = null;
            Touch(stocktake);
            await db.SaveChangesAsync(ct);
            await auditLogger.LogAsync("Inventory", "StocktakeApprovalRequest", nameof(Stocktake), id.ToString(),
                detail: new { stocktakeNo = stocktake.StocktakeNo, exceeded }, ct: ct);
            return Outcome<Stocktake>.Ok(stocktake);
        }
        // 却下のあと、しきい値以内に直して確定し直したときは承認を経ていないので、前回の申請者を残さない
        stocktake.ApprovalRequestedByUserId = null;
        stocktake.ApprovalRequestedAt = null;
        return await ApplyAsync(stocktake, userId, "StocktakeFinalize", ct);
    }

    /// <summary>承認待ちの棚卸の承認。承認の時点の現在庫と実棚の差で反映して確定する（決定事項2-2）。確定の操作をした本人は承認できない。
    /// concurrencyStamp は承認者が見ていた棚卸の版で、今と違えば承認しない（決定事項2-3）</summary>
    public async Task<Outcome<Stocktake>> ApproveAsync(int id, string concurrencyStamp, string? userId, CancellationToken ct)
    {
        var stocktake = await LoadWithLinesAsync(id, ct);
        if (CheckDecision(stocktake, concurrencyStamp, userId) is { } failure)
        {
            return failure;
        }
        return await ApplyAsync(stocktake!, userId, "StocktakeApprove", ct);
    }

    /// <summary>承認待ちの棚卸の却下（理由必須）。指示に戻し、実棚を直して確定し直せるようにする。在庫は変わらない</summary>
    public async Task<Outcome<Stocktake>> RejectAsync(
        int id, string? reason, string concurrencyStamp, string? userId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return Outcome<Stocktake>.Invalid(ApiText.T("却下の理由を入力してください。"));
        }
        var stocktake = await LoadWithLinesAsync(id, ct);
        if (CheckDecision(stocktake, concurrencyStamp, userId) is { } failure)
        {
            return failure;
        }
        stocktake!.Status = StocktakeStatus.Instructed;
        stocktake.RejectionReason = reason.Trim();
        Touch(stocktake);
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Inventory", "StocktakeReject", nameof(Stocktake), id.ToString(),
            detail: new
            {
                stocktakeNo = stocktake.StocktakeNo,
                before = StocktakeStatus.PendingApproval,
                after = stocktake.Status,
                reason = stocktake.RejectionReason,
            }, ct: ct);
        return Outcome<Stocktake>.Ok(stocktake);
    }

    /// <summary>
    /// 承認待ちの棚卸の取下げ（確定の操作をした本人だけ。理由は任意）。指示に戻し、実棚を直して確定し直したり取り消したりできるようにする。
    /// 在庫は変わらない（調整の申請の取下げと同じ。docs-dev/InventoryApprovalTasks.md 決定事項2-2）
    /// </summary>
    public async Task<Outcome<Stocktake>> WithdrawAsync(int id, string? reason, string? userId, CancellationToken ct)
    {
        var stocktake = await LoadWithLinesAsync(id, ct);
        if (stocktake is null)
        {
            return Outcome<Stocktake>.NotFound(ApiText.T("存在しない棚卸IDです。"));
        }
        if (stocktake.Status != StocktakeStatus.PendingApproval)
        {
            return Outcome<Stocktake>.Conflict(
                ApiText.T("状態 '{0}' の棚卸は取り下げられません（承認待ちのみ）。", EnumLabels.Of(stocktake.Status)));
        }
        if (stocktake.ApprovalRequestedByUserId != userId)
        {
            return Outcome<Stocktake>.Conflict(ApiText.T("取り下げられるのは確定の操作をした本人だけです。"));
        }
        stocktake.Status = StocktakeStatus.Instructed;
        stocktake.ApprovalRequestedByUserId = null;
        stocktake.ApprovalRequestedAt = null;
        stocktake.RejectionReason = null;
        Touch(stocktake);
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Inventory", "StocktakeWithdraw", nameof(Stocktake), id.ToString(),
            detail: new
            {
                stocktakeNo = stocktake.StocktakeNo,
                before = StocktakeStatus.PendingApproval,
                after = stocktake.Status,
                reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
            }, ct: ct);
        return Outcome<Stocktake>.Ok(stocktake);
    }

    private static Outcome<Stocktake>? CheckDecision(Stocktake? stocktake, string concurrencyStamp, string? userId)
    {
        if (stocktake is null)
        {
            return Outcome<Stocktake>.NotFound(ApiText.T("存在しない棚卸IDです。"));
        }
        if (stocktake.Status != StocktakeStatus.PendingApproval)
        {
            return Outcome<Stocktake>.Conflict(
                ApiText.T("状態 '{0}' の棚卸は承認・却下できません（承認待ちのみ）。", EnumLabels.Of(stocktake.Status)));
        }
        if (stocktake.ApprovalRequestedByUserId == userId)
        {
            return Outcome<Stocktake>.Conflict(ApiText.T("申請した本人は承認・却下できません。"));
        }
        if (stocktake.ConcurrencyStamp != concurrencyStamp)
        {
            // 承認者が画面を開いた後に、取り下げて実棚を直し、確定し直した。見ていない実棚を承認させない
            return Outcome<Stocktake>.Conflict(
                ApiText.T("棚卸の内容が、開いた後に変わりました。今の実棚を確認してから、もう一度実行してください。"));
        }
        return null;
    }

    /// <summary>棚卸か明細を変えたら版を書き換える（同時の操作は保存のときに競合になる。決定事項2-3）</summary>
    private static void Touch(Stocktake stocktake) => stocktake.ConcurrencyStamp = Guid.NewGuid().ToString("N");

    private Task<Stocktake?> LoadWithLinesAsync(int id, CancellationToken ct) =>
        db.Stocktakes
            .Include(s => s.Lines).ThenInclude(l => l.Lot)
            .Include(s => s.Lines).ThenInclude(l => l.Product)
            .FirstOrDefaultAsync(s => s.Id == id, ct);

    private async Task<decimal> CurrentQuantityAsync(StocktakeLine line, CancellationToken ct) =>
        (await db.InventoryStocks.FirstOrDefaultAsync(s => s.LotId == line.LotId && s.LocationId == line.LocationId, ct))
            ?.Quantity ?? 0;

    /// <summary>実棚入力済みの明細の差異を棚卸調整で在庫へ反映し、確定にする（確定・承認で共通）</summary>
    private async Task<Outcome<Stocktake>> ApplyAsync(Stocktake stocktake, string? userId, string action, CancellationToken ct)
    {
        // 確定の日時は棚卸調整より前に記録する（同じ製造日の合計で、承認を経た棚卸の調整を見分けるため。AdjustmentDayTotalService）
        var finalizedAt = DateTimeOffset.UtcNow;
        var note = AdjustmentDayTotalService.StocktakeNote(stocktake.StocktakeNo);
        foreach (var line in stocktake.Lines.Where(l => l.CountedQuantity is not null))
        {
            // 差異は確定時点の現在庫と実棚の差で調整する（棚卸中の在庫変動があっても実棚に合わせる）
            var stock = await db.InventoryStocks.FirstOrDefaultAsync(
                s => s.LotId == line.LotId && s.LocationId == line.LocationId, ct);
            var current = stock?.Quantity ?? 0;
            var delta = line.CountedQuantity!.Value - current;
            if (delta == 0)
            {
                continue;
            }
            if (delta > 0)
            {
                await inventory.AddAsync(line.Lot!, line.LocationId, delta,
                    InventoryTransactionType.StocktakeAdjust, userId,
                    note: note, ct: ct);
            }
            else
            {
                await inventory.RemoveAsync(line.Lot!, line.LocationId, -delta,
                    InventoryTransactionType.StocktakeAdjust, userId,
                    note: note, ct: ct);
            }
            line.IsAdjusted = true;
        }

        stocktake.Status = StocktakeStatus.Finalized;
        stocktake.FinalizedAt = finalizedAt;
        stocktake.FinalizedByUserId = userId;
        Touch(stocktake);
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Inventory", action, nameof(Stocktake), stocktake.Id.ToString(),
            detail: $"stocktakeNo={stocktake.StocktakeNo}, " +
                    $"adjusted={stocktake.Lines.Count(l => l.IsAdjusted)}", ct: ct);
        return Outcome<Stocktake>.Ok(stocktake);
    }

    /// <summary>棚卸の取消（確定前のみ）</summary>
    public async Task<Outcome<Stocktake>> CancelAsync(int id, CancellationToken ct)
    {
        var stocktake = await db.Stocktakes.FindAsync([id], ct);
        if (stocktake is null)
        {
            return Outcome<Stocktake>.NotFound(ApiText.T("存在しない棚卸IDです。"));
        }
        if (stocktake.Status != StocktakeStatus.Instructed)
        {
            return Outcome<Stocktake>.Conflict(ApiText.T("状態 '{0}' の棚卸は取消できません。", EnumLabels.Of(stocktake.Status)));
        }
        var before = stocktake.Status;
        stocktake.Status = StocktakeStatus.Canceled;
        Touch(stocktake);
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Inventory", "StocktakeCancel", nameof(Stocktake), id.ToString(),
            detail: new { stocktakeNo = stocktake.StocktakeNo, before, after = stocktake.Status }, ct: ct);
        return Outcome<Stocktake>.Ok(stocktake);
    }
}
