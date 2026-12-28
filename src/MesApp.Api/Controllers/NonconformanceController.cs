using System.Linq.Expressions;
using System.Security.Claims;
using MesApp.Api.Localization;
using MesApp.Api.Services;
using MesApp.Core.Contracts.Common;
using MesApp.Core.Contracts.Quality;
using MesApp.Core.Entities;
using MesApp.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MesApp.Api.Controllers;

/// <summary>
/// 不適合・逸脱管理（Spec.md 3.3：B-40-30 逸脱・品質不具合の記録、C-30 不適合対応・特別採用）。
/// 対応指示は不適合の連鎖（Spec.md 5.7）に従い、保留/廃棄はロットの在庫ステータスへ、
/// リワークはリワーク指図の自動起票へ、特採は承認記録付きのロット解放へ接続する。
/// <para>
/// 不適合の発見・対応実績の記録はロールで絞らない（Spec.md 7.4 の意図的な例外）。
/// 気づいた人がその場で上げられることを優先する。指示・承認は別途ロールで絞る。
/// </para>
/// </summary>
[ApiController]
[Route("api/nonconformances")]
[Authorize]
public class NonconformanceController(
    MesAppDbContext db,
    NonconformanceService nonconformances,
    NonconformancePhotoSettings photoSettings) : ControllerBase
{
    private string? CurrentUserId => User.FindFirstValue(ClaimTypes.NameIdentifier);

    /// <summary>一覧（C-30-10-01。状態・発生元でフィルタ可能）</summary>
    [HttpGet]
    public async Task<ActionResult<PagedResult<NonconformanceResponse>>> List(
        [FromQuery] PageQuery paging,
        [FromQuery] NonconformanceStatus? status = null,
        [FromQuery] NonconformanceSource? source = null,
        CancellationToken ct = default)
    {
        var query = BaseQuery();
        if (status is not null)
        {
            query = query.Where(n => n.Status == status);
        }
        if (source is not null)
        {
            query = query.Where(n => n.Source == source);
        }
        var reports = await query.OrderByDescending(n => n.Id).ToPagedResultAsync(paging, ct);
        var ids = reports.Items.Select(n => n.Id).ToList();
        var photoCounts = await db.NonconformancePhotos.AsNoTracking()
            .Where(p => ids.Contains(p.NonconformanceReportId))
            .GroupBy(p => p.NonconformanceReportId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        return reports.Map(n => ToResponse(n, photoCounts.GetValueOrDefault(n.Id)));
    }

    [HttpGet("{id:int}")]
    public async Task<ActionResult<NonconformanceResponse>> Get(int id, CancellationToken ct)
    {
        var report = await BaseQuery().FirstOrDefaultAsync(n => n.Id == id, ct);
        return report is null ? NotFound() : ToResponse(report, await CountPhotosAsync(id, ct));
    }

    /// <summary>逸脱・品質不具合の記録（B-40-30-01〜02。現場作業者も登録可能）</summary>
    [HttpPost]
    public async Task<ActionResult<NonconformanceResponse>> Create(
        NonconformanceCreateRequest request, CancellationToken ct)
    {
        var outcome = await nonconformances.CreateAsync(request, null, CurrentUserId, ct);
        if (outcome.Failed)
        {
            return ToProblem(outcome);
        }
        var id = outcome.Value!.Id;
        return CreatedAtAction(nameof(Get), new { id }, await ToResponseAsync(id, ct));
    }

    /// <summary>
    /// 対応指示（C-30-20-01）。保留→ロット保留、廃棄→ロット廃棄予定、
    /// リワーク→リワーク指図の自動起票（対象ロットの由来指図が特定できる場合）、特採→承認待ち。
    /// </summary>
    [HttpPost("{id:int}/instruct")]
    [Authorize(Roles = MesRoleGroups.QualityManage)]
    public async Task<ActionResult<NonconformanceResponse>> InstructAction(
        int id, NonconformanceActionRequest request, CancellationToken ct) =>
        await ToResponseAsync(await nonconformances.InstructAsync(id, request, CurrentUserId, ct), id, ct);

    /// <summary>
    /// 対応実行記録（C-30-20-02）。ロールで絞らない（Spec.md 7.4 の意図的な例外。対応を実施した現場がその場で記録する。
    /// 指示と承認は品質管理に限るので、記録だけではクローズしない）
    /// </summary>
    [HttpPost("{id:int}/record-action")]
    public async Task<ActionResult<NonconformanceResponse>> RecordAction(
        int id, NonconformanceActionRecordRequest request, CancellationToken ct) =>
        await ToResponseAsync(await nonconformances.RecordActionAsync(id, request, CurrentUserId, ct), id, ct);

    /// <summary>
    /// 逸脱承認・特別採用の承認（C-30-20-03）。特採の場合は対象ロットを正常へ戻し次工程進行を許可する。
    /// </summary>
    [HttpPost("{id:int}/approve")]
    [Authorize(Roles = MesRoleGroups.QualityManage)]
    public async Task<ActionResult<NonconformanceResponse>> Approve(int id, CancellationToken ct) =>
        await ToResponseAsync(await nonconformances.ApproveAsync(id, CurrentUserId, ct), id, ct);

    /// <summary>写真の上限（設定 NonconformancePhotos）。画面が保存の前に確かめるために使う</summary>
    [HttpGet("photo-settings")]
    public NonconformancePhotoSettingsResponse PhotoSettings() =>
        new(photoSettings.MaxCount, photoSettings.MaxSizeBytes);

    /// <summary>写真の一覧（B-40-30-02。登録順）。画像本体は読まない</summary>
    [HttpGet("{id:int}/photos")]
    public async Task<ActionResult<List<NonconformancePhotoResponse>>> ListPhotos(int id, CancellationToken ct)
    {
        if (!await db.NonconformanceReports.AnyAsync(n => n.Id == id, ct))
        {
            return NotFound();
        }
        return await PhotoResponses(p => p.NonconformanceReportId == id).ToListAsync(ct);
    }

    /// <summary>写真の画像本体（B-40-30-02）</summary>
    [HttpGet("{id:int}/photos/{photoId:int}")]
    public async Task<IActionResult> GetPhoto(int id, int photoId, CancellationToken ct)
    {
        var photo = await db.NonconformancePhotos.AsNoTracking()
            .Where(p => p.Id == photoId && p.NonconformanceReportId == id)
            .Select(p => new { p.Content, p.ContentType })
            .FirstOrDefaultAsync(ct);
        if (photo is null)
        {
            return NotFound();
        }
        // 共用のタブレットのブラウザに、ログアウトや削除の後まで写真を残さない
        Response.Headers.CacheControl = "no-store";
        return File(photo.Content, photo.ContentType);
    }

    /// <summary>
    /// 写真の追加（B-40-30-02。multipart/form-data のファイル、または画像そのものをボディに送る。1回に1枚）。
    /// 起票と同じくロールで絞らない（Spec.md 7.4 の意図的な例外）
    /// </summary>
    [HttpPost("{id:int}/photos")]
    [RequestSizeLimit(NonconformancePhotoSettings.MaxRequestBytes)]
    public async Task<ActionResult<NonconformancePhotoResponse>> AddPhoto(int id, CancellationToken ct)
    {
        // 明らかに大きいものは、読み込む前に断る
        if (Request.ContentLength > photoSettings.MaxSizeBytes + NonconformancePhotoSettings.RequestOverheadBytes)
        {
            return this.BadRequestProblem(nonconformances.PhotoTooLargeMessage);
        }
        if (await CsvImport.ReadUploadBytesAsync(Request, ct) is not { } content)
        {
            return this.BadRequestProblem(ApiText.T("写真が選択されていないか、内容が空です。"));
        }
        var outcome = await nonconformances.AddPhotoAsync(id, content, CurrentUserId, ct);
        if (outcome.Failed)
        {
            return ToProblem(outcome);
        }
        var photoId = outcome.Value!.Id;
        return CreatedAtAction(nameof(GetPhoto), new { id, photoId },
            await PhotoResponses(p => p.Id == photoId).FirstAsync(ct));
    }

    /// <summary>
    /// 写真の削除（B-40-30-02。クローズ前だけ）。品質管理のほか、撮り間違いを現場で直せるよう登録した本人もできる
    /// </summary>
    [HttpDelete("{id:int}/photos/{photoId:int}")]
    public async Task<IActionResult> DeletePhoto(int id, int photoId, CancellationToken ct)
    {
        var photo = await db.NonconformancePhotos.AsNoTracking()
            .Where(p => p.Id == photoId && p.NonconformanceReportId == id)
            .Select(p => new { p.UploadedByUserId })
            .FirstOrDefaultAsync(ct);
        if (photo is null)
        {
            return NotFound();
        }
        var isUploader = photo.UploadedByUserId is not null && photo.UploadedByUserId == CurrentUserId;
        if (!isUploader && !MesRoleGroups.IsInGroup(User, MesRoleGroups.QualityManage))
        {
            return Forbid();
        }
        var outcome = await nonconformances.DeletePhotoAsync(id, photoId, ct);
        return outcome.Failed ? ToProblem(outcome) : NoContent();
    }

    private IQueryable<NonconformancePhotoResponse> PhotoResponses(
        Expression<Func<NonconformancePhoto, bool>> filter) =>
        db.NonconformancePhotos.AsNoTracking()
            .Where(filter)
            .OrderBy(p => p.Id)
            .Select(p => new NonconformancePhotoResponse(p.Id, p.ContentType, p.SizeBytes,
                p.UploadedByUserId, p.UploadedBy!.DisplayName, p.UploadedAt));

    private async Task<ActionResult<NonconformanceResponse>> ToResponseAsync(
        Outcome<NonconformanceReport> outcome, int id, CancellationToken ct) =>
        outcome.Failed ? ToProblem(outcome) : await ToResponseAsync(id, ct);

    /// <summary>応答は関連を読み直して返す（サービスが返すのは追跡中の本体のみのため）</summary>
    private async Task<NonconformanceResponse> ToResponseAsync(int id, CancellationToken ct) =>
        ToResponse(await BaseQuery().FirstAsync(n => n.Id == id, ct), await CountPhotosAsync(id, ct));

    private Task<int> CountPhotosAsync(int id, CancellationToken ct) =>
        db.NonconformancePhotos.CountAsync(p => p.NonconformanceReportId == id, ct);

    private ActionResult ToProblem<T>(Outcome<T> outcome) => outcome.Kind switch
    {
        OutcomeError.NotFound => NotFound(),
        OutcomeError.Conflict => this.ConflictProblem(outcome.Error),
        _ => this.BadRequestProblem(outcome.Error),
    };

    private IQueryable<NonconformanceReport> BaseQuery() =>
        db.NonconformanceReports.AsNoTracking()
            .Include(n => n.Lot)
            .Include(n => n.WorkOrder)
            .Include(n => n.ReworkOrder)
            .Include(n => n.ReportedBy);

    private static NonconformanceResponse ToResponse(NonconformanceReport n, int photoCount) =>
        new(n.Id, n.ReportNo, n.Source, n.Status,
            n.LotId, n.Lot?.LotNumber, n.WorkOrderId, n.WorkOrder?.WorkOrderNo,
            n.InspectionOrderId, n.Content, n.CauseCategory, n.CauseDetail,
            n.Action, n.ActionInstruction, n.ActionInstructedAt,
            n.ReworkOrderId, n.ReworkOrder?.OrderNo,
            n.ActionRecord, n.ActionCompletedAt,
            n.ApprovedByUserId, n.ApprovedAt,
            n.ReportedByUserId, n.ReportedBy?.DisplayName, n.CreatedAt, photoCount);
}
