using MesApp.Core.Abstractions;
using MesApp.Core.Entities;
using MesApp.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace MesApp.Api.Services;

/// <summary>
/// 在庫調整・棚卸差異の承認のしきい値（docs-dev/InventoryApprovalTasks.md 決定事項1-2）で判定する、
/// 今の製造日にロット×ロケーションへすぐに反映した差の合計。数量調整と棚卸の確定の両方がこれで判定する。
/// </summary>
/// <remarks>
/// 数量調整（<see cref="InventoryTransaction.IsQuantityAdjustment"/>）と棚卸調整（StocktakeAdjust）の両方を数える。片方だけを数えると、
/// しきい値以下の調整と棚卸を交互に、または棚卸を作り直して繰り返すことで承認を避けられるため。
/// 区分が同じ「調整」でも受入取消・製造実績の訂正は数えない（別の業務の操作で、数えると打ち消して承認を避けられたり、
/// 取消の後の小さな調整まで承認待ちになったりする）。
/// その日に承認（調整の申請の承認・承認待ちを経た棚卸の確定）があったら、直近の承認より後の分だけを数え、
/// 承認した分そのものも除く（承認者は申請に出た差を見て認めているので、そこまでを数え直すと
/// 承認の後の小さな訂正まで承認待ちになる）。承認の日時は、その在庫トランザクションより前に記録する。
/// </remarks>
public sealed class AdjustmentDayTotalService(MesAppDbContext db, IBusinessDateService businessDate)
{
    /// <summary>今の製造日にこのロット×ロケーションへすぐに反映した調整・棚卸調整の差の合計（符号つき）</summary>
    public async Task<decimal> GetAsync(int lotId, int locationId, CancellationToken ct)
    {
        var (start, end) = businessDate.GetRange(businessDate.Today);
        // SQLite は DateTimeOffset の比較を SQL にできないので、日時の絞り込みはメモリで行う（半開区間）
        var adjustApprovals = (await db.InventoryAdjustmentRequests.AsNoTracking()
                .Where(r => r.LotId == lotId && r.LocationId == locationId
                    && r.Status == InventoryAdjustmentRequestStatus.Approved)
                .Select(r => new { r.ProcessedAt, Delta = r.AfterQuantity - r.BeforeQuantity })
                .ToListAsync(ct))
            .Where(r => r.ProcessedAt >= start && r.ProcessedAt < end)
            .Select(r => (At: r.ProcessedAt!.Value, Note: (string?)null, r.Delta));
        // 承認待ちを経て確定した棚卸（承認者が確定する。確定の日時はその棚卸調整より前に記録する）
        var stocktakeApprovals = (await db.Stocktakes.AsNoTracking()
                .Where(s => s.Status == StocktakeStatus.Finalized && s.ApprovalRequestedAt != null
                    && s.Lines.Any(l => l.LotId == lotId && l.LocationId == locationId && l.IsAdjusted))
                .Select(s => new { s.FinalizedAt, s.StocktakeNo })
                .ToListAsync(ct))
            .Where(s => s.FinalizedAt >= start && s.FinalizedAt < end)
            .Select(s => (At: s.FinalizedAt!.Value, Note: (string?)StocktakeNote(s.StocktakeNo), Delta: 0m));
        var approvals = adjustApprovals.Concat(stocktakeApprovals).ToList();
        var from = approvals.Count == 0 ? start : approvals.Max(a => a.At);

        var applied = (await db.InventoryTransactions.AsNoTracking()
                .Where(t => t.LotId == lotId
                    && ((t.Type == InventoryTransactionType.Adjust && t.IsQuantityAdjustment)
                        || t.Type == InventoryTransactionType.StocktakeAdjust)
                    && (t.ToLocationId == locationId || t.FromLocationId == locationId))
                .Select(t => new { t.Timestamp, t.Quantity, t.ToLocationId, t.Type, t.Note })
                .ToListAsync(ct))
            .Where(t => t.Timestamp >= from && t.Timestamp < end)
            .Select(t => new { t.Type, t.Note, Signed = t.ToLocationId == locationId ? t.Quantity : -t.Quantity })
            .ToList();

        var total = applied.Sum(t => t.Signed);
        foreach (var approval in approvals.Where(a => a.At == from))
        {
            total -= approval.Note is null
                // 調整の申請の承認は申請の差がそのまま反映される
                ? approval.Delta
                // 棚卸の承認の差は承認の時点の在庫で決まるので、その棚卸の棚卸調整から取る
                : applied.Where(t => t.Type == InventoryTransactionType.StocktakeAdjust && t.Note == approval.Note)
                    .Sum(t => t.Signed);
        }
        return total;
    }

    /// <summary>棚卸調整の在庫トランザクションの備考（保存される値なので訳さない）</summary>
    public static string StocktakeNote(string stocktakeNo) => $"棚卸 {stocktakeNo}";
}
