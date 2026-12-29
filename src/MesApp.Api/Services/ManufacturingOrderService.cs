using MesApp.Core.Localization;
using MesApp.Api.Localization;
using MesApp.Api.Policies;
using MesApp.Api.Services.Webhooks;
using MesApp.Core.Abstractions;
using MesApp.Core.Constants;
using MesApp.Core.Contracts.Integration;
using MesApp.Core.Contracts.Production;
using MesApp.Core.Entities;
using MesApp.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace MesApp.Api.Services;

/// <summary>製造指図の業務処理の結果（Errorがあれば未反映。IsConflictは状態・番号の衝突）</summary>
public sealed record OrderOutcome(ManufacturingOrder? Order, string? Error, bool IsConflict = false)
{
    public static OrderOutcome Ok(ManufacturingOrder order) => new(order, null);
    public static OrderOutcome Invalid(string error) => new(null, error);
    public static OrderOutcome Conflict(string error) => new(null, error, IsConflict: true);
}

/// <summary>
/// 製造指図の登録・承認・変更・取消・工程展開・完了判定（A-20-10-01、A-20-20-01/02、B-10-10-01/05、B-40-10-10）。
/// 指図の状態はここでだけ変更する。
/// 単票API（<c>ManufacturingOrdersController</c>）と実績CSV取込（<c>ActualCsvService</c>）の両方から呼ぶ。
/// 保存と監査ログまで行う。トランザクションは呼び出し側が張る（<see cref="ReceivingService"/> と同じ）。
/// </summary>
public sealed class ManufacturingOrderService(
    MesAppDbContext db,
    NumberingService numbering,
    IBusinessDateService businessDate,
    WorkOrderStatusService workOrderStatus,
    WebhookPublisher webhooks,
    IAuditLogger auditLogger)
{
    /// <summary>
    /// 指図登録（A-20-10-01 手動登録、B-10-10-04 突発、B-70-10-01 リワーク）。
    /// orderNo を渡すとその番号で登録する（CSV取込で後続の実績から指図を指すため。空なら自動採番）
    /// </summary>
    public async Task<OrderOutcome> CreateAsync(
        CreateManufacturingOrderRequest request, string? orderNo, string? userId, CancellationToken ct)
    {
        var product = await db.Products.FirstOrDefaultAsync(p => p.Id == request.ProductId, ct);
        if (product is null || !product.IsActive)
        {
            return OrderOutcome.Invalid(ApiText.T("存在しない（または無効な）品目IDです。"));
        }

        ManufacturingOrder? source = null;
        if (request.OrderType == ManufacturingOrderType.Rework)
        {
            if (request.SourceOrderId is null)
            {
                return OrderOutcome.Invalid(ApiText.T("リワーク指図には元指図ID（sourceOrderId）が必要です。"));
            }
            source = await db.ManufacturingOrders.FindAsync([request.SourceOrderId.Value], ct);
            if (source is null)
            {
                return OrderOutcome.Invalid(ApiText.T("元指図が存在しません。"));
            }
        }
        else if (request.SourceOrderId is not null)
        {
            return OrderOutcome.Invalid(ApiText.T("元指図IDはリワーク指図でのみ指定できます。"));
        }

        if (string.IsNullOrWhiteSpace(orderNo))
        {
            orderNo = await numbering.NextOrderNoAsync(ct);
        }
        else if (NumberingService.IsAutoNumberFormat(orderNo, NumberingService.OrderNoPrefix))
        {
            return OrderOutcome.Invalid(
                ApiText.T("指図番号 '{0}' は自動採番の形式（{1}〜）と重なるため指定できません。", orderNo, NumberingService.OrderNoPrefix));
        }
        else if (await db.ManufacturingOrders.AnyAsync(o => o.OrderNo == orderNo, ct))
        {
            return OrderOutcome.Conflict(ApiText.T("指図番号 '{0}' は既に存在します。", orderNo));
        }

        var order = new ManufacturingOrder
        {
            OrderNo = orderNo,
            ProductId = product.Id,
            Quantity = request.Quantity,
            DueDate = request.DueDate,
            OrderType = request.OrderType,
            SourceOrderId = source?.Id,
            Note = request.Note,
            CreatedByUserId = userId,
        };
        db.ManufacturingOrders.Add(order);
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Production", "Create", nameof(ManufacturingOrder), order.Id.ToString(),
            detail: $"orderNo={order.OrderNo}, type={order.OrderType}", ct: ct);
        order.Product = product;
        return OrderOutcome.Ok(order);
    }

    /// <summary>指図承認（A-20-20-01。単段階承認：Spec.md 3.9）</summary>
    public async Task<OrderOutcome> ApproveAsync(ManufacturingOrder order, string? userId, CancellationToken ct)
    {
        if (order.Status != ManufacturingOrderStatus.Draft)
        {
            return OrderOutcome.Conflict(ApiText.T("状態 '{0}' の指図は承認できません。", EnumLabels.Of(order.Status)));
        }

        var from = order.Status;
        order.Status = ManufacturingOrderStatus.Approved;
        order.ApprovedByUserId = userId;
        var now = DateTimeOffset.UtcNow;
        order.ApprovedAt = now;
        order.Touch(now);
        await EnqueueStatusChangedAsync(order, from, ct);
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Production", "Approve", nameof(ManufacturingOrder), order.Id.ToString(),
            detail: $"orderNo={order.OrderNo}", ct: ct);
        return OrderOutcome.Ok(order);
    }

    /// <summary>
    /// 指図変更（A-20-20-02）。未承認・承認済みの指図のみ変更でき、承認済みを変更したときは
    /// 承認を取り消して未承認へ戻す（変更後の内容で承認し直させるため）
    /// </summary>
    public async Task<OrderOutcome> UpdateAsync(
        ManufacturingOrder order, UpdateManufacturingOrderRequest request, CancellationToken ct)
    {
        if (order.Status is not (ManufacturingOrderStatus.Draft or ManufacturingOrderStatus.Approved))
        {
            return OrderOutcome.Conflict(
                ApiText.T("状態 '{0}' の指図は変更できません（展開済み以降は取消のみ可能です）。", EnumLabels.Of(order.Status)));
        }

        var reapproval = order.Status == ManufacturingOrderStatus.Approved;
        order.Quantity = request.Quantity;
        order.DueDate = request.DueDate;
        order.Note = request.Note;
        if (reapproval)
        {
            order.Status = ManufacturingOrderStatus.Draft;
            order.ApprovedByUserId = null;
            order.ApprovedAt = null;
            // 承認の取り消しも状態の変化として知らせる（承認済みと思って計画している受け側があるため）
            await EnqueueStatusChangedAsync(order, ManufacturingOrderStatus.Approved, ct);
        }
        order.Touch(DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Production", "Update", nameof(ManufacturingOrder), order.Id.ToString(),
            detail: $"orderNo={order.OrderNo}, reapprovalRequired={reapproval}", ct: ct);
        return OrderOutcome.Ok(order);
    }

    /// <summary>
    /// 指図取消（A-20-20-02）。完了・取消済み以外の指図を取り消し、未完了の作業指示も連動して取り消す。
    /// order は WorkOrders を読み込んだ追跡中のエンティティを渡す。
    /// </summary>
    public async Task<OrderOutcome> CancelAsync(ManufacturingOrder order, string? userId, CancellationToken ct)
    {
        if (order.Status is ManufacturingOrderStatus.Completed or ManufacturingOrderStatus.Canceled)
        {
            return OrderOutcome.Conflict(ApiText.T("状態 '{0}' の指図は取消できません。", EnumLabels.Of(order.Status)));
        }

        var from = order.Status;
        order.Status = ManufacturingOrderStatus.Canceled;
        var now = DateTimeOffset.UtcNow;
        order.CanceledAt = now;
        order.Touch(now);
        await EnqueueStatusChangedAsync(order, from, ct);
        foreach (var workOrder in order.WorkOrders.Where(w =>
                     w.Status is not (WorkOrderStatus.Completed or WorkOrderStatus.Approved)))
        {
            await workOrderStatus.ChangeStatusAsync(workOrder, WorkOrderStatus.Canceled,
                WorkOrderStatusChangeSource.OrderCancel, userId,
                $"指図 {order.OrderNo} の取消に連動", ct: ct);
        }
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Production", "Cancel", nameof(ManufacturingOrder), order.Id.ToString(),
            detail: $"orderNo={order.OrderNo}", ct: ct);
        return OrderOutcome.Ok(order);
    }

    /// <summary>
    /// 作業指示の承認（B-40-10-10）に続く指図の完了判定。承認した作業指示以外がすべて承認済みか取消なら
    /// 指図を完了にし、完了にしたかどうかを返す。
    /// 作業指示の承認と同じ保存で反映するため、SaveChanges は呼び出し側が行う。
    /// </summary>
    public Task<bool> CompleteIfAllWorkOrdersDoneAsync(
        ManufacturingOrder order, int approvedWorkOrderId, DateTimeOffset now, CancellationToken ct) =>
        CompleteIfAllWorkOrdersDoneAsync(order, [approvedWorkOrderId], now, ct);

    /// <summary>
    /// 複数の作業指示を同じ保存で承認したとき（全工程の完了による自動承認）の指図の完了判定。
    /// 承認した作業指示は未保存なので、DB の状態ではなく引数で除く
    /// </summary>
    public async Task<bool> CompleteIfAllWorkOrdersDoneAsync(
        ManufacturingOrder order, IReadOnlyCollection<int> approvedWorkOrderIds, DateTimeOffset now, CancellationToken ct)
    {
        var allDone = !await db.WorkOrders.AnyAsync(w =>
            w.ManufacturingOrderId == order.Id
            && !approvedWorkOrderIds.Contains(w.Id)
            && w.Status != WorkOrderStatus.Approved && w.Status != WorkOrderStatus.Canceled, ct);
        if (allDone)
        {
            var from = order.Status;
            order.Status = ManufacturingOrderStatus.Completed;
            order.CompletedAt = now;
            order.Touch(now);
            await EnqueueStatusChangedAsync(order, from, ct);
        }
        return allDone;
    }

    /// <summary>
    /// 指図の状態の変化を Webhook <c>manufacturing-order.status-changed</c> で知らせる（Spec.md 3.8 Webhook）。
    /// 完了・取消に加え、承認・承認の取り消し・展開でも送る（改訂170。関連アプリ APS が再計画のきっかけにする。
    /// docs-dev/ApsIntegrationTasks.md APSI-06）。受け側は toStatus で絞る
    /// </summary>
    private Task EnqueueStatusChangedAsync(ManufacturingOrder order, ManufacturingOrderStatus from, CancellationToken ct) =>
        webhooks.EnqueueAsync(WebhookEventTypes.ManufacturingOrderStatusChanged, async c =>
        {
            var productCode = order.Product?.Code
                ?? await db.Products.Where(p => p.Id == order.ProductId).Select(p => p.Code).FirstAsync(c);
            // 送る文は保存される値なので訳さない（区分は原文の表示名）
            return ($"製造指図 {order.OrderNo} が「{EnumLabels.OriginalOf(order.Status)}」になりました。",
                new ManufacturingOrderStatusChangedData(order.OrderNo, order.OrderType, productCode, order.Quantity, from, order.Status));
        }, ct);

    /// <summary>
    /// 工程展開（B-10-10-01：工順に基づき工程単位の作業指示に展開）＋産出ロット採番（B-10-10-05：
    /// 自動＝品目コード-日付-連番、または手入力）。承認済みの指図のみ展開できる。
    /// order は Product を読み込んだ追跡中のエンティティを渡す。
    /// </summary>
    public async Task<OrderOutcome> ExpandAsync(ManufacturingOrder order, string? lotNumber, CancellationToken ct)
    {
        if (order.Status != ManufacturingOrderStatus.Approved)
        {
            return OrderOutcome.Conflict(ApiText.T("状態 '{0}' の指図は展開できません（承認済みの指図のみ）。", EnumLabels.Of(order.Status)));
        }

        var routing = await db.Routings
            .Include(r => r.WorkProcedure)
            .Include(r => r.ControlItemLinks).ThenInclude(l => l.ControlItem)
            .Where(r => r.ProductId == order.ProductId)
            .OrderBy(r => r.Sequence)
            .ToListAsync(ct);
        if (routing.Count == 0)
        {
            return OrderOutcome.Invalid(ApiText.T("品目 '{0}' に工順（BOP）が登録されていません。", order.Product!.Code));
        }

        // MBOMの消費工程は工順の工程順序で指す。MBOMと工順は別々に改訂できるため、ずれはここで止める
        // （見過ごすと、どの作業指示のバックフラッシュでも引かれない部材ができる）
        var bom = await db.BomItems
            .Include(b => b.ChildProduct)
            .Where(b => b.ParentProductId == order.ProductId)
            .ToListAsync(ct);
        var sequences = routing.Select(r => r.Sequence).ToHashSet();
        if (bom.FirstOrDefault(b => ProductStructurePolicy.IsUnknownConsumptionSequence(b.RoutingSequence, sequences)) is { } orphan)
        {
            return OrderOutcome.Invalid(ApiText.T(
                "MBOMの部材 '{0}' の消費工程（工程順序 {1}）が品目 '{2}' の工順にありません。MBOMか工順を直してください。",
                orphan.ChildProduct!.Code, orphan.RoutingSequence!.Value, order.Product!.Code));
        }
        var finalSequence = routing[^1].Sequence;

        // 産出ロット採番（手入力があれば一意性を確認して使用）
        if (string.IsNullOrWhiteSpace(lotNumber))
        {
            lotNumber = await numbering.NextLotNumberAsync(order.Product!.Code, ct);
        }
        else if (await db.Lots.AnyAsync(l => l.LotNumber == lotNumber, ct))
        {
            return OrderOutcome.Conflict(ApiText.T("ロット番号 '{0}' は既に存在します。", lotNumber));
        }

        var lot = new Lot
        {
            LotNumber = lotNumber,
            ProductId = order.ProductId,
            InitialQuantity = 0, // 実績計上（Phase 3）で確定
            OriginType = LotOriginType.Production,
            ManufacturedOn = businessDate.Today,
            StockStatus = LotStockStatus.Normal,
        };
        db.Lots.Add(lot);

        // 工順（BOP）は展開時点の値を作業指示へ写して固定する（Spec.md 5.7）。
        // 以降に工順が改訂されても、この指図の標準時間・必要スキル・管理項目は変わらない
        // 工程管理項目も同じ理由で展開時点の値を写す（B-30-30-04）。どの項目を載せるかは工順の工程ごとの紐付けに従う
        // （I-30-20-10。紐付け中の項目は無効化できないため、ここで有効かを見直す必要はない）

        foreach (var step in routing)
        {
            var workOrder = new WorkOrder
            {
                WorkOrderNo = $"{order.OrderNo}-{step.Sequence:00}",
                ManufacturingOrder = order,
                ProductId = order.ProductId,
                ProcessId = step.ProcessId,
                RoutingSequence = step.Sequence,
                PlannedQuantity = order.Quantity,
                StandardWorkMinutes = step.StandardWorkMinutes,
                StandardSetupMinutes = step.StandardSetupMinutes,
                RequiredSkillId = step.RequiredSkillId,
                WorkCenterId = step.WorkCenterId,
                ControlItems = step.ControlItems,
                RoutingChecklistId = step.ChecklistId,
                WorkProcedureId = step.WorkProcedureId,
                // 手順の本文は写さない。改訂した手順は仕掛中の指示にも届くべきなので
                // 表示はマスタの現在値を使い、ここには「計画時の版数」だけを残す
                WorkProcedureVersion = step.WorkProcedure?.Version,
            };
            workOrder.ControlItemSnapshots =
            [
                .. step.ControlItemLinks
                    .Select(l => l.ControlItem!)
                    .OrderBy(i => i.Code, StringComparer.Ordinal)
                    .Select(i => new WorkOrderControlItem
                    {
                        ControlItemId = i.Id,
                        ItemCode = i.Code,
                        ItemName = i.Name,
                        Unit = i.Unit,
                        ItemVersion = i.Version,
                        TargetValue = i.TargetValue,
                        LowerLimit = i.LowerLimit,
                        UpperLimit = i.UpperLimit,
                    }),
            ];
            db.WorkOrders.Add(workOrder);
        }

        // MBOMも展開時点で予定材料として固定する。以降の投入照合（B-30-20-01）と
        // バックフラッシュ（B-40-10-09）はこの予定材料を基準にする。
        // 消費工程が未指定の行は最終工程に解決して入れ、以降は工順の改訂に左右されないようにする
        foreach (var item in bom)
        {
            db.ManufacturingOrderMaterials.Add(new ManufacturingOrderMaterial
            {
                ManufacturingOrder = order,
                ChildProductId = item.ChildProductId,
                QuantityPer = item.QuantityPer,
                PlannedQuantity = PlannedMaterialQuantity(item.QuantityPer, order.Quantity, order.Product!.StandardDefectRate),
                AlternativeGroup = item.AlternativeGroup,
                IsAlternative = item.IsAlternative,
                RoutingSequence = item.RoutingSequence ?? finalSequence,
            });
        }

        order.OutputLot = lot;
        var fromStatus = order.Status;
        order.Status = ManufacturingOrderStatus.Released;
        var releasedAt = DateTimeOffset.UtcNow;
        order.ReleasedAt = releasedAt;
        order.Touch(releasedAt);
        await EnqueueStatusChangedAsync(order, fromStatus, ct);
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Production", "Expand", nameof(ManufacturingOrder), order.Id.ToString(),
            detail: new
            {
                orderNo = order.OrderNo,
                lot = lotNumber,
                workOrders = routing.Count,
                materials = bom.Count,
            }, ct: ct);
        return OrderOutcome.Ok(order);
    }

    /// <summary>
    /// 予定材料の数量（A-40-10-04）。親品目の標準不良率ぶん割り増す：原単位×指図数量÷(1－率)。
    /// 不良品も部材を消費するため、良品を指図数量だけ得るには不良になる分の部材も要る。
    /// 割り切れない値は列の精度（小数6桁）で切り上げる（切り捨てると欠品側にずれる）
    /// </summary>
    internal static decimal PlannedMaterialQuantity(decimal quantityPer, decimal orderQuantity, decimal defectRatePercent)
    {
        var quantity = quantityPer * orderQuantity / (1m - defectRatePercent / 100m);
        return Math.Ceiling(quantity * 1_000_000m) / 1_000_000m;
    }
}
