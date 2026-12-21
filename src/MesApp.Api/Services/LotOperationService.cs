using MesApp.Api.Localization;
using MesApp.Core.Abstractions;
using MesApp.Core.Entities;
using MesApp.Core.Localization;
using MesApp.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace MesApp.Api.Services;

/// <summary>
/// 数量調整の結果。<paramref name="Pending"/> があれば差がしきい値を超えたので在庫は動かさず、承認待ちの申請を作った
/// </summary>
public sealed record AdjustResult(Lot Lot, InventoryAdjustmentRequest? Pending);

/// <summary>
/// ロットに対する在庫操作（D-10-30）：移動・調整・ステータス変更・分割・統合・振替・廃棄・返品・払出戻し。
/// 数量の移し替えとロット系譜（H-30-10）の記録をまとめる。
/// 保存・監査ログまで行い、ロットの生成を伴う分割・振替はここでトランザクションを張る。
/// </summary>
public sealed class LotOperationService(
    MesAppDbContext db,
    InventoryService inventory,
    LotStatusService lotStatus,
    NumberingService numbering,
    IBusinessDateService businessDate,
    IAuditLogger auditLogger)
{
    /// <summary>在庫移動（D-10-30-02）</summary>
    public async Task<Outcome<Lot>> MoveAsync(
        int lotId, int fromLocationId, int toLocationId, decimal quantity, string? userId, CancellationToken ct)
    {
        var lot = await db.Lots.FirstOrDefaultAsync(l => l.Id == lotId, ct);
        if (lot is null)
        {
            return Outcome<Lot>.Invalid(ApiText.T("存在しないロットIDです。"));
        }
        // 同じ場所への移動は数量が変わらないのに在庫トランザクションと監査ログだけが残る（搬送指示と同じ判定）
        if (fromLocationId == toLocationId)
        {
            return Outcome<Lot>.Invalid(ApiText.T("移動元と移動先が同一です。"));
        }
        if (!await db.Locations.AnyAsync(l => l.Id == toLocationId && l.IsActive, ct))
        {
            return Outcome<Lot>.Invalid(ApiText.T("存在しない（または無効な）移動先ロケーションです。"));
        }
        try
        {
            await inventory.MoveAsync(lot, fromLocationId, toLocationId, quantity,
                InventoryTransactionType.Move, userId, ct: ct);
        }
        catch (InventoryException ex)
        {
            return Outcome<Lot>.Invalid(ex.Message);
        }
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Inventory", "Move", nameof(Lot), lot.Id.ToString(),
            detail: $"lot={lot.LotNumber}, qty={quantity}", ct: ct);
        return Outcome<Lot>.Ok(lot);
    }

    /// <summary>
    /// 数量調整（実在庫との差異訂正 D-10-30-04。理由必須・変更前後を監査ログに残す）。
    /// 同じ製造日にこのロット×ロケーションへした調整の差の合計（今回を含む。決定事項1-2）の絶対値が
    /// 品目の <see cref="Product.AdjustApprovalThreshold"/> を超えると在庫は動かさず、承認待ちの申請を作る
    /// （docs-dev/InventoryApprovalTasks.md 決定事項1・2）。同じロット×ロケーションに承認待ちがあれば調整させない（決定事項3-1）
    /// </summary>
    public async Task<Outcome<AdjustResult>> AdjustAsync(
        int lotId, int locationId, decimal newQuantity, string? reason, string? userId, CancellationToken ct)
    {
        var lot = await db.Lots.Include(l => l.Product).FirstOrDefaultAsync(l => l.Id == lotId, ct);
        if (lot is null)
        {
            return Outcome<AdjustResult>.Invalid(ApiText.T("存在しないロットIDです。"));
        }
        var stock = await db.InventoryStocks.FirstOrDefaultAsync(
            s => s.LotId == lotId && s.LocationId == locationId, ct);
        // 在庫行が無い場所への調整は在庫を新しく作る。存在しない・無効なロケーションには作らせない
        // （既にある在庫の訂正は、ロケーションを無効化したあとでもできるようにしておく）
        if (stock is null && !await db.Locations.AnyAsync(l => l.Id == locationId && l.IsActive, ct))
        {
            return Outcome<AdjustResult>.Invalid(ApiText.T("存在しない（または無効な）ロケーションIDです。"));
        }
        var current = stock?.Quantity ?? 0;
        var delta = newQuantity - current;
        if (delta == 0)
        {
            return Outcome<AdjustResult>.Invalid(ApiText.T("現在数量と同じため調整は不要です。"));
        }
        if (await db.InventoryAdjustmentRequests.AnyAsync(r => r.LotId == lotId && r.LocationId == locationId
                && r.Status == InventoryAdjustmentRequestStatus.Pending, ct))
        {
            return Outcome<AdjustResult>.Conflict(
                ApiText.T("ロット '{0}' のこのロケーションの在庫には承認待ちの調整があります。承認か却下を待ってください。", lot.LotNumber));
        }

        // しきい値以下の調整を繰り返して承認を避けられないよう、同じ製造日の調整を合計して判定する（決定事項1-2）
        var dayTotal = lot.Product!.AdjustApprovalThreshold is null
            ? delta
            : await DayTotalDeltaAsync(lotId, locationId, ct) + delta;
        if (lot.Product.AdjustApprovalThreshold is { } threshold && Math.Abs(dayTotal) > threshold)
        {
            var request = new InventoryAdjustmentRequest
            {
                LotId = lotId,
                LocationId = locationId,
                BeforeQuantity = current,
                AfterQuantity = newQuantity,
                DayTotalDelta = dayTotal,
                Reason = reason ?? string.Empty,
                RequestedByUserId = userId,
            };
            db.InventoryAdjustmentRequests.Add(request);
            await db.SaveChangesAsync(ct);
            await auditLogger.LogAsync("Inventory", "AdjustRequest", nameof(InventoryAdjustmentRequest), request.Id.ToString(),
                detail: new { lot = lot.LotNumber, locationId, before = current, after = newQuantity, dayTotal, reason, threshold }, ct: ct);
            return Outcome<AdjustResult>.Ok(new AdjustResult(lot, request));
        }

        if (await ApplyAdjustmentAsync(lot, locationId, current, newQuantity, reason, userId, ct) is { } error)
        {
            return Outcome<AdjustResult>.Invalid(error);
        }
        return Outcome<AdjustResult>.Ok(new AdjustResult(lot, null));
    }

    /// <summary>
    /// 今の製造日に、このロット×ロケーションへすぐに反映した調整（在庫トランザクション Adjust）の差の合計。
    /// 承認があった日は、直近の承認より後の調整だけを数える（承認者は申請に出た合計を見て認めているので、
    /// そこまでの分を数え直すと承認の後の小さな訂正まで承認待ちになる。承認した調整そのものも除く）。
    /// 棚卸調整（StocktakeAdjust）は棚卸の確定で別に判定するので含めない
    /// </summary>
    private async Task<decimal> DayTotalDeltaAsync(int lotId, int locationId, CancellationToken ct)
    {
        var (start, end) = businessDate.GetRange(businessDate.Today);
        // SQLite は DateTimeOffset の比較を SQL にできないので、日時の絞り込みはメモリで行う（半開区間）
        var approved = (await db.InventoryAdjustmentRequests.AsNoTracking()
                .Where(r => r.LotId == lotId && r.LocationId == locationId
                    && r.Status == InventoryAdjustmentRequestStatus.Approved)
                .Select(r => new { r.ProcessedAt, r.BeforeQuantity, r.AfterQuantity })
                .ToListAsync(ct))
            .Where(r => r.ProcessedAt >= start && r.ProcessedAt < end)
            .ToList();
        // 承認した調整の在庫トランザクションは承認の日時（ProcessedAt）の後に作られるので、ここから数えて差し引く
        var from = approved.Count == 0 ? start : approved.Max(r => r.ProcessedAt!.Value);
        var applied = (await db.InventoryTransactions.AsNoTracking()
                .Where(t => t.LotId == lotId && t.Type == InventoryTransactionType.Adjust
                    && (t.ToLocationId == locationId || t.FromLocationId == locationId))
                .Select(t => new { t.Timestamp, t.Quantity, t.ToLocationId })
                .ToListAsync(ct))
            .Where(t => t.Timestamp >= from && t.Timestamp < end)
            .Sum(t => t.ToLocationId == locationId ? t.Quantity : -t.Quantity);
        var approvedSinceFrom = approved.Where(r => r.ProcessedAt >= from).Sum(r => r.AfterQuantity - r.BeforeQuantity);
        return applied - approvedSinceFrom;
    }

    /// <summary>調整の申請の承認。今の在庫が申請時と同じときだけ反映する（決定事項2-1）。申請者本人は承認できない（決定事項5-1）</summary>
    public async Task<Outcome<InventoryAdjustmentRequest>> ApproveAdjustmentAsync(int requestId, string? userId, CancellationToken ct)
    {
        var (request, failure) = await LoadPendingAsync(requestId, ct);
        if (failure is not null)
        {
            return failure;
        }
        if (request!.RequestedByUserId == userId)
        {
            return Outcome<InventoryAdjustmentRequest>.Conflict(ApiText.T("申請した本人は承認・却下できません。"));
        }
        var current = await db.InventoryStocks
            .Where(s => s.LotId == request.LotId && s.LocationId == request.LocationId)
            .Select(s => (decimal?)s.Quantity).FirstOrDefaultAsync(ct) ?? 0;
        if (current != request.BeforeQuantity)
        {
            return Outcome<InventoryAdjustmentRequest>.Conflict(ApiText.T(
                "申請の後に在庫が変わりました（申請時 {0}、今 {1}）。却下して申請し直してください。", request.BeforeQuantity, current));
        }

        request.Status = InventoryAdjustmentRequestStatus.Approved;
        request.ProcessedByUserId = userId;
        request.ProcessedAt = DateTimeOffset.UtcNow;
        if (await ApplyAdjustmentAsync(request.Lot!, request.LocationId, current, request.AfterQuantity,
                request.Reason, userId, ct, requestId: request.Id) is { } error)
        {
            return Outcome<InventoryAdjustmentRequest>.Invalid(error);
        }
        return Outcome<InventoryAdjustmentRequest>.Ok(request);
    }

    /// <summary>調整の申請の却下（理由必須。在庫は変わらない）。申請者本人は却下できない（取り下げる）</summary>
    public async Task<Outcome<InventoryAdjustmentRequest>> RejectAdjustmentAsync(
        int requestId, string? reason, string? userId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return Outcome<InventoryAdjustmentRequest>.Invalid(ApiText.T("却下の理由を入力してください。"));
        }
        var (request, failure) = await LoadPendingAsync(requestId, ct);
        if (failure is not null)
        {
            return failure;
        }
        if (request!.RequestedByUserId == userId)
        {
            return Outcome<InventoryAdjustmentRequest>.Conflict(ApiText.T("申請した本人は承認・却下できません。"));
        }
        return await CloseAsync(request, InventoryAdjustmentRequestStatus.Rejected, reason, userId, "AdjustReject", ct);
    }

    /// <summary>調整の申請の取下げ（申請者本人だけ。在庫は変わらない）</summary>
    public async Task<Outcome<InventoryAdjustmentRequest>> WithdrawAdjustmentAsync(
        int requestId, string? reason, string? userId, CancellationToken ct)
    {
        var (request, failure) = await LoadPendingAsync(requestId, ct);
        if (failure is not null)
        {
            return failure;
        }
        if (request!.RequestedByUserId != userId)
        {
            return Outcome<InventoryAdjustmentRequest>.Conflict(ApiText.T("取り下げられるのは申請した本人だけです。"));
        }
        return await CloseAsync(request, InventoryAdjustmentRequestStatus.Withdrawn, reason, userId, "AdjustWithdraw", ct);
    }

    private async Task<(InventoryAdjustmentRequest? Request, Outcome<InventoryAdjustmentRequest>? Failure)> LoadPendingAsync(
        int requestId, CancellationToken ct)
    {
        var request = await db.InventoryAdjustmentRequests.Include(r => r.Lot)
            .FirstOrDefaultAsync(r => r.Id == requestId, ct);
        if (request is null)
        {
            return (null, Outcome<InventoryAdjustmentRequest>.NotFound(ApiText.T("調整の申請が存在しません。")));
        }
        if (request.Status != InventoryAdjustmentRequestStatus.Pending)
        {
            return (null, Outcome<InventoryAdjustmentRequest>.Conflict(
                ApiText.T("状態 '{0}' の申請は処理できません（承認待ちのみ）。", EnumLabels.Of(request.Status))));
        }
        return (request, null);
    }

    private async Task<Outcome<InventoryAdjustmentRequest>> CloseAsync(InventoryAdjustmentRequest request,
        InventoryAdjustmentRequestStatus status, string? note, string? userId, string action, CancellationToken ct)
    {
        request.Status = status;
        request.ProcessedByUserId = userId;
        request.ProcessedAt = DateTimeOffset.UtcNow;
        request.ProcessNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Inventory", action, nameof(InventoryAdjustmentRequest), request.Id.ToString(),
            detail: new
            {
                lot = request.Lot!.LotNumber,
                locationId = request.LocationId,
                before = request.BeforeQuantity,
                after = request.AfterQuantity,
                reason = request.ProcessNote,
            }, ct: ct);
        return Outcome<InventoryAdjustmentRequest>.Ok(request);
    }

    /// <summary>調整を在庫へ反映して保存し、監査ログを残す。在庫の不足などで反映できなければその理由を返す</summary>
    private async Task<string?> ApplyAdjustmentAsync(Lot lot, int locationId, decimal current, decimal newQuantity,
        string? reason, string? userId, CancellationToken ct, int? requestId = null)
    {
        var delta = newQuantity - current;
        try
        {
            if (delta > 0)
            {
                await inventory.AddAsync(lot, locationId, delta,
                    InventoryTransactionType.Adjust, userId, note: reason, ct: ct);
            }
            else
            {
                await inventory.RemoveAsync(lot, locationId, -delta,
                    InventoryTransactionType.Adjust, userId, note: reason, ct: ct);
            }
        }
        catch (InventoryException ex)
        {
            return ex.Message;
        }
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Inventory", "Adjust", nameof(Lot), lot.Id.ToString(),
            detail: new
            {
                lot = lot.LotNumber,
                locationId,
                before = current,
                after = newQuantity,
                reason,
                requestId,
            }, ct: ct);
        return null;
    }

    /// <summary>在庫ステータス変更（保留・検査待ち・不良・廃棄予定等。D-10-30-08。ロット単位）</summary>
    public async Task<Outcome<Lot>> ChangeStatusAsync(
        int lotId, LotStockStatus status, string? reason, string? userId, CancellationToken ct)
    {
        var lot = await db.Lots.FirstOrDefaultAsync(l => l.Id == lotId, ct);
        if (lot is null)
        {
            return Outcome<Lot>.Invalid(ApiText.T("存在しないロットIDです。"));
        }
        var before = lot.StockStatus;
        await lotStatus.ChangeStatusAsync(lot, status, LotStatusChangeSource.Manual, reason, userId, ct: ct);
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Inventory", "StatusChange", nameof(Lot), lot.Id.ToString(),
            detail: new
            {
                lot = lot.LotNumber,
                before = before.ToString(),
                after = status.ToString(),
                reason,
            }, ct: ct);
        return Outcome<Lot>.Ok(lot);
    }

    /// <summary>在庫廃棄（D-50-30-01）</summary>
    public Task<Outcome<Lot>> DiscardAsync(
        int lotId, int locationId, decimal quantity, string? reason, string? userId, CancellationToken ct) =>
        RemoveSimpleAsync(lotId, locationId, quantity,
            InventoryTransactionType.Discard, "Discard", reason, userId, ct);

    /// <summary>返品（D-10-10-05。サプライヤーへの返品による在庫引落し）</summary>
    public Task<Outcome<Lot>> ReturnAsync(
        int lotId, int locationId, decimal quantity, string? reason, string? userId, CancellationToken ct) =>
        RemoveSimpleAsync(lotId, locationId, quantity,
            InventoryTransactionType.Return, "Return", reason, userId, ct);

    /// <summary>払出戻し（D-20-20-03。工程に払い出した部材の在庫戻し）</summary>
    public async Task<Outcome<Lot>> IssueReturnAsync(
        int lotId, int locationId, decimal quantity, int? workOrderId, string? userId, CancellationToken ct)
    {
        var lot = await db.Lots.FirstOrDefaultAsync(l => l.Id == lotId, ct);
        if (lot is null)
        {
            return Outcome<Lot>.Invalid(ApiText.T("存在しないロットIDです。"));
        }
        if (!await db.Locations.AnyAsync(l => l.Id == locationId && l.IsActive, ct))
        {
            return Outcome<Lot>.Invalid(ApiText.T("存在しない（または無効な）ロケーションIDです。"));
        }
        await inventory.AddAsync(lot, locationId, quantity,
            InventoryTransactionType.IssueReturn, userId, workOrderId: workOrderId, ct: ct);
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Inventory", "IssueReturn", nameof(Lot), lot.Id.ToString(),
            detail: $"lot={lot.LotNumber}, qty={quantity}", ct: ct);
        return Outcome<Lot>.Ok(lot);
    }

    /// <summary>ロケーションから数量を引き落とすだけの操作（廃棄・返品で共通）</summary>
    private async Task<Outcome<Lot>> RemoveSimpleAsync(
        int lotId, int locationId, decimal quantity,
        InventoryTransactionType type, string auditAction, string? reason,
        string? userId, CancellationToken ct)
    {
        var lot = await db.Lots.FirstOrDefaultAsync(l => l.Id == lotId, ct);
        if (lot is null)
        {
            return Outcome<Lot>.Invalid(ApiText.T("存在しないロットIDです。"));
        }
        try
        {
            await inventory.RemoveAsync(lot, locationId, quantity, type, userId, note: reason, ct: ct);
        }
        catch (InventoryException ex)
        {
            return Outcome<Lot>.Invalid(ex.Message);
        }
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Inventory", auditAction, nameof(Lot), lot.Id.ToString(),
            detail: $"lot={lot.LotNumber}, qty={quantity}, reason={reason}", ct: ct);
        return Outcome<Lot>.Ok(lot);
    }

    /// <summary>ロット分割（新ロットは親ロットの系譜・期限を引き継ぐ）</summary>
    public async Task<Outcome<Lot>> SplitAsync(
        int lotId, int locationId, decimal quantity, string? newLotNumber, string? userId, CancellationToken ct)
    {
        var lot = await db.Lots.Include(l => l.Product).FirstOrDefaultAsync(l => l.Id == lotId, ct);
        if (lot is null)
        {
            return Outcome<Lot>.Invalid(ApiText.T("存在しないロットIDです。"));
        }

        return await DeriveAsync(lot, lot.Product!, locationId, quantity, newLotNumber,
            InventoryTransactionType.Split, LotRelationType.Split, "分割", userId,
            (newLot) => auditLogger.LogAsync("Inventory", "Split", nameof(Lot), lot.Id.ToString(),
                detail: new { from = lot.LotNumber, to = newLot.LotNumber, quantity }, ct: ct),
            ct);
    }

    /// <summary>ロット統合（同一品目・同一ロケーションの在庫を統合先ロットへ移す）</summary>
    public async Task<Outcome<Lot>> MergeAsync(
        int sourceLotId, int targetLotId, int locationId, string? userId, CancellationToken ct)
    {
        var source = await db.Lots.FirstOrDefaultAsync(l => l.Id == sourceLotId, ct);
        var target = await db.Lots.FirstOrDefaultAsync(l => l.Id == targetLotId, ct);
        if (source is null || target is null)
        {
            return Outcome<Lot>.Invalid(ApiText.T("存在しないロットIDです。"));
        }
        if (source.Id == target.Id)
        {
            return Outcome<Lot>.Invalid(ApiText.T("統合元と統合先が同一ロットです。"));
        }
        if (source.ProductId != target.ProductId)
        {
            return Outcome<Lot>.Invalid(ApiText.T("品目が異なるロットは統合できません。"));
        }

        var stock = await db.InventoryStocks.FirstOrDefaultAsync(
            s => s.LotId == source.Id && s.LocationId == locationId, ct);
        if (stock is null || stock.Quantity <= 0)
        {
            return Outcome<Lot>.Invalid(ApiText.T("統合元の在庫がありません。"));
        }
        var quantity = stock.Quantity;

        try
        {
            await inventory.RemoveAsync(source, locationId, quantity,
                InventoryTransactionType.Merge, userId, note: $"統合 -> {target.LotNumber}", ct: ct);
            await inventory.AddAsync(target, locationId, quantity,
                InventoryTransactionType.Merge, userId, note: $"統合元 {source.LotNumber}", ct: ct);
            // 統合先ロットは親を複数持ちうるため、系譜はLot.ParentLotIdではなくLotGenealogyへ残す
            AddGenealogy(source.Id, target.Id, LotRelationType.Merge, quantity, userId);
        }
        catch (InventoryException ex)
        {
            return Outcome<Lot>.Invalid(ex.Message);
        }
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Inventory", "Merge", nameof(Lot), target.Id.ToString(),
            detail: new { from = source.LotNumber, to = target.LotNumber, quantity }, ct: ct);
        return Outcome<Lot>.Ok(target);
    }

    /// <summary>品目振替・ロット振替（新しいロットを生成して数量を移す）</summary>
    public async Task<Outcome<Lot>> TransferAsync(
        int lotId, int locationId, decimal quantity, int? newProductId, string? newLotNumber,
        string? userId, CancellationToken ct)
    {
        if (newProductId is null && string.IsNullOrWhiteSpace(newLotNumber))
        {
            return Outcome<Lot>.Invalid(ApiText.T("新品目ID（品目振替）または新ロット番号（ロット振替）を指定してください。"));
        }
        var lot = await db.Lots.Include(l => l.Product).FirstOrDefaultAsync(l => l.Id == lotId, ct);
        if (lot is null)
        {
            return Outcome<Lot>.Invalid(ApiText.T("存在しないロットIDです。"));
        }

        var newProduct = lot.Product!;
        if (newProductId is int productId && productId != lot.ProductId)
        {
            var found = await db.Products.FirstOrDefaultAsync(p => p.Id == productId && p.IsActive, ct);
            if (found is null)
            {
                return Outcome<Lot>.Invalid(ApiText.T("存在しない（または無効な）振替先品目IDです。"));
            }
            newProduct = found;
        }

        return await DeriveAsync(lot, newProduct, locationId, quantity, newLotNumber,
            InventoryTransactionType.Transfer, LotRelationType.Transfer, "振替", userId,
            (newLot) => auditLogger.LogAsync("Inventory", "LotTransfer", nameof(Lot), lot.Id.ToString(),
                detail: new
                {
                    from = new { lot = lot.LotNumber, product = lot.Product!.Code },
                    to = new { lot = newLot.LotNumber, product = newProduct.Code },
                    quantity,
                }, ct: ct),
            ct);
    }

    /// <summary>
    /// 親ロットから新ロットを生成して数量を移す（分割・振替で共通）。
    /// 新ロットは親ロットの由来・製造日・期限・ステータス・グレードを引き継ぐ
    /// </summary>
    private async Task<Outcome<Lot>> DeriveAsync(
        Lot lot, Product newProduct, int locationId, decimal quantity, string? newLotNumber,
        InventoryTransactionType transactionType, LotRelationType relationType, string label,
        string? userId, Func<Lot, Task> audit, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(newLotNumber))
        {
            newLotNumber = await numbering.NextLotNumberAsync(newProduct.Code, ct);
        }
        else if (await db.Lots.AnyAsync(l => l.LotNumber == newLotNumber, ct))
        {
            return Outcome<Lot>.Conflict(ApiText.T("ロット番号 '{0}' は既に存在します。", newLotNumber));
        }

        var newLot = new Lot
        {
            LotNumber = newLotNumber,
            ProductId = newProduct.Id,
            InitialQuantity = quantity,
            OriginType = lot.OriginType,
            ManufacturedOn = lot.ManufacturedOn,
            ExpiresOn = lot.ExpiresOn,
            StockStatus = lot.StockStatus,
            Grade = lot.Grade,
            ParentLotId = lot.Id,
            Product = newProduct,
        };
        db.Lots.Add(newLot);

        // newLot.Idの確定に一度SaveChangesが要るため保存が2回に分かれる。
        // 途中で失敗すると元ロットから減った在庫が新ロットに入らず消えるので、トランザクションでまとめる。
        // 呼び出し側が既に張っていれば（実績CSVの取込）それに乗る（入れ子のトランザクションは張れない）
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct)
            : null;
        try
        {
            await inventory.RemoveAsync(lot, locationId, quantity,
                transactionType, userId, note: $"{label} -> {newLotNumber}", ct: ct);
            await db.SaveChangesAsync(ct); // newLot.Id確定＋在庫減算の確定
            await inventory.AddAsync(newLot, locationId, quantity,
                transactionType, userId, note: $"{label}元 {lot.LotNumber}", ct: ct);
            AddGenealogy(lot.Id, newLot.Id, relationType, quantity, userId);
        }
        catch (InventoryException ex)
        {
            return Outcome<Lot>.Invalid(ex.Message);
        }
        await db.SaveChangesAsync(ct);
        await audit(newLot);
        if (transaction is not null)
        {
            await transaction.CommitAsync(ct);
        }
        return Outcome<Lot>.Ok(newLot);
    }

    /// <summary>
    /// ロット系譜の記録（分割・統合・振替）。トレーサビリティ（H-30-10）は
    /// Lot.ParentLotIdではなくこの関係を辿るため、由来が生じる操作では必ず残す
    /// </summary>
    private void AddGenealogy(
        int parentLotId, int childLotId, LotRelationType relationType, decimal quantity, string? userId) =>
        db.LotGenealogies.Add(new LotGenealogy
        {
            ParentLotId = parentLotId,
            ChildLotId = childLotId,
            RelationType = relationType,
            Quantity = quantity,
            PerformedByUserId = userId,
        });
}
