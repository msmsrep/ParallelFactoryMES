using MesApp.Api.Localization;
using MesApp.Api.Services.Webhooks;
using MesApp.Core.Abstractions;
using MesApp.Core.Constants;
using MesApp.Core.Contracts.Integration;
using MesApp.Core.Contracts.Quality;
using MesApp.Core.Entities;
using MesApp.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace MesApp.Api.Services;

/// <summary>
/// 不適合・逸脱の処理（Spec.md 3.3：B-40-30 逸脱・品質不具合の記録、C-30 不適合対応・特別採用）。
/// 記録・対応指示・対応実績・承認の状態遷移と、不適合の連鎖（Spec.md 5.7：
/// ロットの在庫ステータス変更・リワーク指図の自動起票）をここにまとめる。
/// <para>保存と監査ログまで行う。状態は Controller で代入せず本サービス経由で変更する。</para>
/// </summary>
public sealed class NonconformanceService(
    MesAppDbContext db,
    NumberingService numbering,
    LotStatusService lotStatus,
    NonconformancePhotoSettings photoSettings,
    WebhookPublisher webhooks,
    IAuditLogger auditLogger)
{
    /// <summary>
    /// 逸脱・品質不具合の記録（B-40-30-01〜02）。
    /// reportNo を渡すとその番号で登録する（CSV取込で後続の行から不適合を指すため。空なら自動採番）
    /// </summary>
    public async Task<Outcome<NonconformanceReport>> CreateAsync(
        NonconformanceCreateRequest request, string? reportNo, string? userId, CancellationToken ct)
    {
        if (request.LotId is int lotId && !await db.Lots.AnyAsync(l => l.Id == lotId, ct))
        {
            return Outcome<NonconformanceReport>.Invalid(ApiText.T("存在しないロットIDです。"));
        }
        if (request.WorkOrderId is int workOrderId
            && !await db.WorkOrders.AnyAsync(w => w.Id == workOrderId, ct))
        {
            return Outcome<NonconformanceReport>.Invalid(ApiText.T("存在しない作業指示IDです。"));
        }
        if (request.InspectionOrderId is int inspectionOrderId
            && !await db.InspectionOrders.AnyAsync(i => i.Id == inspectionOrderId, ct))
        {
            return Outcome<NonconformanceReport>.Invalid(ApiText.T("存在しない検査指示IDです。"));
        }

        if (string.IsNullOrWhiteSpace(reportNo))
        {
            reportNo = await numbering.NextNonconformanceNoAsync(ct);
        }
        else if (NumberingService.IsAutoNumberFormat(reportNo, NumberingService.NonconformanceNoPrefix))
        {
            return Outcome<NonconformanceReport>.Invalid(
                ApiText.T("不適合番号 '{0}' は自動採番の形式（{1}〜）と重なるため指定できません。", reportNo, NumberingService.NonconformanceNoPrefix));
        }
        else if (await db.NonconformanceReports.AnyAsync(x => x.ReportNo == reportNo, ct))
        {
            return Outcome<NonconformanceReport>.Conflict(ApiText.T("不適合番号 '{0}' は既に存在します。", reportNo));
        }

        var report = new NonconformanceReport
        {
            ReportNo = reportNo,
            Source = request.Source,
            LotId = request.LotId,
            WorkOrderId = request.WorkOrderId,
            InspectionOrderId = request.InspectionOrderId,
            Content = request.Content,
            CauseCategory = request.CauseCategory,
            CauseDetail = request.CauseDetail,
            ReportedByUserId = userId,
        };
        db.NonconformanceReports.Add(report);
        await webhooks.EnqueueAsync(WebhookEventTypes.NonconformanceCreated, CreatedNotice(db, report), ct);
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Quality", "NonconformanceCreate", nameof(NonconformanceReport),
            report.Id.ToString(), detail: $"reportNo={report.ReportNo}, source={report.Source}", ct: ct);
        return Outcome<NonconformanceReport>.Ok(report);
    }

    /// <summary>
    /// Webhook <c>nonconformance.created</c> の本文（Spec.md 3.8 Webhook）。画面・実績CSV からの起票と、
    /// 検査の不合格からの自動起票（<see cref="InspectionService"/>）で同じものを使う。
    /// 対象のロット・作業指示は ID で持っているので、番号とコードを引く
    /// </summary>
    public static Func<CancellationToken, Task<(string Summary, object Data)?>> CreatedNotice(
        MesAppDbContext db, NonconformanceReport report) => async ct =>
    {
        var lot = report.LotId is { } lotId
            ? await db.Lots.AsNoTracking().Where(l => l.Id == lotId)
                .Select(l => new { l.LotNumber, ProductCode = l.Product!.Code }).FirstOrDefaultAsync(ct)
            : null;
        var workOrder = report.WorkOrderId is { } workOrderId
            ? await db.WorkOrders.AsNoTracking().Where(w => w.Id == workOrderId)
                .Select(w => new { w.WorkOrderNo, ProductCode = w.Product!.Code }).FirstOrDefaultAsync(ct)
            : null;
        // 送る文は保存される値なので訳さない
        var target = lot is not null ? $"ロット {lot.LotNumber}" : workOrder is not null ? $"作業指示 {workOrder.WorkOrderNo}" : null;
        return ($"不適合 {report.ReportNo} を起票しました{(target is null ? "" : $"（{target}）")}。",
            new NonconformanceCreatedData(report.ReportNo, report.Source, lot?.LotNumber,
                lot?.ProductCode ?? workOrder?.ProductCode, workOrder?.WorkOrderNo));
    };

    /// <summary>
    /// 対応指示（C-30-20-01）。保留→ロット保留、廃棄→ロット廃棄予定、
    /// リワーク→リワーク指図の自動起票（対象ロットの由来指図が特定できる場合）、特採→承認待ち。
    /// </summary>
    public async Task<Outcome<NonconformanceReport>> InstructAsync(
        int id, NonconformanceActionRequest request, string? userId, CancellationToken ct)
    {
        var report = await db.NonconformanceReports
            .Include(n => n.Lot).ThenInclude(l => l!.SourceWorkOrder)
            .FirstOrDefaultAsync(n => n.Id == id, ct);
        if (report is null)
        {
            return Outcome<NonconformanceReport>.NotFound(ApiText.T("存在しない不適合IDです。"));
        }
        if (report.Status is NonconformanceStatus.Closed)
        {
            return Outcome<NonconformanceReport>.Conflict(ApiText.T("クローズ済みの不適合には対応指示できません。"));
        }

        report.Action = request.Action;
        report.ActionInstruction = request.Instruction;
        report.ActionInstructedByUserId = userId;
        report.ActionInstructedAt = DateTimeOffset.UtcNow;
        report.Status = NonconformanceStatus.ActionInstructed;

        // 不適合の連鎖（Spec.md 5.7）
        switch (request.Action)
        {
            case NonconformanceAction.Hold when report.Lot is not null:
                await lotStatus.ChangeStatusAsync(report.Lot, LotStockStatus.OnHold,
                    LotStatusChangeSource.Nonconformance,
                    $"不適合 {report.ReportNo} の保留指示（{request.Instruction}）",
                    userId, nonconformanceReportId: report.Id, ct: ct);
                break;
            case NonconformanceAction.Discard when report.Lot is not null:
                await lotStatus.ChangeStatusAsync(report.Lot, LotStockStatus.ToBeDiscarded,
                    LotStatusChangeSource.Nonconformance,
                    $"不適合 {report.ReportNo} の廃棄指示（{request.Instruction}）",
                    userId, nonconformanceReportId: report.Id, ct: ct);
                break;
            case NonconformanceAction.Rework when report.Lot is not null:
                await AddReworkOrderAsync(report, userId, ct);
                break;
        }

        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Quality", "NonconformanceInstruct", nameof(NonconformanceReport),
            id.ToString(), detail: $"reportNo={report.ReportNo}, action={request.Action}", ct: ct);
        return Outcome<NonconformanceReport>.Ok(report);
    }

    /// <summary>対応実行記録（C-30-20-02）</summary>
    public async Task<Outcome<NonconformanceReport>> RecordActionAsync(
        int id, NonconformanceActionRecordRequest request, string? userId, CancellationToken ct)
    {
        var report = await db.NonconformanceReports.FirstOrDefaultAsync(n => n.Id == id, ct);
        if (report is null)
        {
            return Outcome<NonconformanceReport>.NotFound(ApiText.T("存在しない不適合IDです。"));
        }
        if (report.Status != NonconformanceStatus.ActionInstructed)
        {
            return Outcome<NonconformanceReport>.Conflict(ApiText.T("対応指示済みの不適合のみ対応実績を記録できます。"));
        }

        report.ActionRecord = request.Record;
        report.ActionCompletedByUserId = userId;
        report.ActionCompletedAt = DateTimeOffset.UtcNow;
        report.Status = NonconformanceStatus.ActionCompleted;
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Quality", "NonconformanceAction", nameof(NonconformanceReport),
            id.ToString(), detail: $"reportNo={report.ReportNo}", ct: ct);
        return Outcome<NonconformanceReport>.Ok(report);
    }

    /// <summary>
    /// 逸脱承認・特別採用の承認（C-30-20-03）。特採の場合は対象ロットを正常へ戻し次工程進行を許可する。
    /// </summary>
    public async Task<Outcome<NonconformanceReport>> ApproveAsync(
        int id, string? userId, CancellationToken ct)
    {
        var report = await db.NonconformanceReports.Include(n => n.Lot)
            .FirstOrDefaultAsync(n => n.Id == id, ct);
        if (report is null)
        {
            return Outcome<NonconformanceReport>.NotFound(ApiText.T("存在しない不適合IDです。"));
        }
        if (report.Status is NonconformanceStatus.Open)
        {
            return Outcome<NonconformanceReport>.Conflict(ApiText.T("対応指示前の不適合は承認できません。"));
        }
        if (report.Status is NonconformanceStatus.Closed)
        {
            return Outcome<NonconformanceReport>.Conflict(ApiText.T("既にクローズ済みです。"));
        }

        report.ApprovedByUserId = userId;
        report.ApprovedAt = DateTimeOffset.UtcNow;
        report.Status = NonconformanceStatus.Closed;

        // 特採：承認記録付きで次工程進行（Spec.md 5.7）
        if (report.Action == NonconformanceAction.SpecialAcceptance && report.Lot is not null)
        {
            await lotStatus.ChangeStatusAsync(report.Lot, LotStockStatus.Normal,
                LotStatusChangeSource.Nonconformance,
                $"不適合 {report.ReportNo} の特採承認による解放",
                userId, nonconformanceReportId: report.Id, ct: ct);
        }
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Quality", "NonconformanceApprove", nameof(NonconformanceReport),
            id.ToString(), detail: $"reportNo={report.ReportNo}, action={report.Action}", ct: ct);
        return Outcome<NonconformanceReport>.Ok(report);
    }

    /// <summary>
    /// 写真の追加（B-40-30-02）。形式は拡張子や申告ではなく中身で決める。
    /// 枚数と状態は、不適合の行を押さえてから確かめる（同時に送られた写真で上限を超えたり、クローズと入れ違いに付いたりしないように）
    /// </summary>
    public async Task<Outcome<NonconformancePhoto>> AddPhotoAsync(
        int id, byte[] content, string? userId, CancellationToken ct)
    {
        if (content.Length > photoSettings.MaxSizeBytes)
        {
            return Outcome<NonconformancePhoto>.Invalid(PhotoTooLargeMessage);
        }
        if (DetectPhotoType(content) is not { } contentType)
        {
            return Outcome<NonconformancePhoto>.Invalid(ApiText.T("写真は JPEG か PNG の画像だけを保存できます。"));
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await LockForPhotoAsync(id, ct) is { } failure)
        {
            return failure;
        }
        if (await db.NonconformancePhotos.CountAsync(p => p.NonconformanceReportId == id, ct) >= photoSettings.MaxCount)
        {
            return Outcome<NonconformancePhoto>.Conflict(
                ApiText.T("写真は1件の不適合に {0} 枚まで保存できます。", photoSettings.MaxCount));
        }

        var photo = new NonconformancePhoto
        {
            NonconformanceReportId = id,
            Content = content,
            ContentType = contentType,
            SizeBytes = content.Length,
            UploadedByUserId = userId,
        };
        db.NonconformancePhotos.Add(photo);
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Quality", "NonconformancePhotoAdd", nameof(NonconformanceReport),
            id.ToString(), detail: new { photoId = photo.Id, photo.ContentType, photo.SizeBytes }, ct: ct);
        await transaction.CommitAsync(ct);
        return Outcome<NonconformancePhoto>.Ok(photo);
    }

    /// <summary>
    /// 写真の削除（B-40-30-02。クローズ前だけ）。削除してよい人かどうかは呼び出し側で確かめる。
    /// 画像は残らないので、何を消したかを監査ログに残す
    /// </summary>
    public async Task<Outcome<NonconformancePhoto>> DeletePhotoAsync(int id, int photoId, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await LockForPhotoAsync(id, ct) is { } failure)
        {
            return failure;
        }
        // 消すだけなので画像本体は読まない
        var photo = await db.NonconformancePhotos.AsNoTracking()
            .Where(p => p.Id == photoId && p.NonconformanceReportId == id)
            .Select(p => new NonconformancePhoto
            {
                Id = p.Id,
                NonconformanceReportId = p.NonconformanceReportId,
                ContentType = p.ContentType,
                SizeBytes = p.SizeBytes,
                UploadedByUserId = p.UploadedByUserId,
                UploadedAt = p.UploadedAt,
            })
            .FirstOrDefaultAsync(ct);
        if (photo is null)
        {
            return Outcome<NonconformancePhoto>.NotFound(ApiText.T("写真が存在しません。"));
        }
        await db.NonconformancePhotos.Where(p => p.Id == photoId).ExecuteDeleteAsync(ct);
        await auditLogger.LogAsync("Quality", "NonconformancePhotoDelete", nameof(NonconformanceReport),
            id.ToString(),
            detail: new { photoId, photo.ContentType, photo.SizeBytes, photo.UploadedByUserId, photo.UploadedAt }, ct: ct);
        await transaction.CommitAsync(ct);
        return Outcome<NonconformancePhoto>.Ok(photo);
    }

    /// <summary>サイズの超過を伝える文（本体を読む前に断るときも同じ文にする）</summary>
    public string PhotoTooLargeMessage => ApiText.T("写真が大きすぎます（1枚 {0} MB まで）。", photoSettings.MaxSizeMB);

    /// <summary>
    /// 写真を変える前に、不適合の行を更新して押さえる（値は変えない）。トランザクションが終わるまで、
    /// ほかの写真の追加・削除とクローズを待たせる。写真を変えられないときは理由を返す
    /// </summary>
    private async Task<Outcome<NonconformancePhoto>?> LockForPhotoAsync(int id, CancellationToken ct)
    {
        var locked = await db.NonconformanceReports
            .Where(n => n.Id == id && n.Status != NonconformanceStatus.Closed)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.Status, n => n.Status), ct);
        if (locked > 0)
        {
            return null;
        }
        return await db.NonconformanceReports.AnyAsync(n => n.Id == id, ct)
            ? Outcome<NonconformancePhoto>.Conflict(ApiText.T("クローズ済みの不適合の写真は変更できません。"))
            : Outcome<NonconformancePhoto>.NotFound(ApiText.T("存在しない不適合IDです。"));
    }

    /// <summary>先頭のバイト列から画像の形式を決める。JPEG / PNG でなければ null</summary>
    private static string? DetectPhotoType(ReadOnlySpan<byte> content) =>
        content.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? "image/jpeg"
        : content.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) ? "image/png"
        : null;

    /// <summary>リワーク指図の自動起票（B-70-10-01。由来指図が特定できる場合のみ）</summary>
    private async Task AddReworkOrderAsync(NonconformanceReport report, string? userId, CancellationToken ct)
    {
        var sourceOrderId = report.Lot!.SourceWorkOrder?.ManufacturingOrderId;
        if (sourceOrderId is null)
        {
            return;
        }
        var rework = new ManufacturingOrder
        {
            OrderNo = await numbering.NextOrderNoAsync(ct),
            ProductId = report.Lot.ProductId,
            Quantity = report.Lot.InitialQuantity,
            OrderType = ManufacturingOrderType.Rework,
            SourceOrderId = sourceOrderId,
            Note = $"不適合 {report.ReportNo} のリワーク",
            CreatedByUserId = userId,
        };
        db.ManufacturingOrders.Add(rework);
        report.ReworkOrder = rework;
    }
}
