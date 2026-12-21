using MesApp.Api.Localization;
using MesApp.Api.Policies;
using MesApp.Core.Constants;
using MesApp.Core.Contracts.Masters;
using MesApp.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace MesApp.Api.Services;

/// <summary>
/// マスタCSVの取込。コード（自然キー）で既存を検索し、あれば更新・無ければ新規登録する。
/// 1行でもエラーがあれば全件ロールバックし、行番号付きのエラー一覧を返す（部分反映はしない）。
/// </summary>
public sealed partial class MasterCsvService
{
    private sealed class ImportCounter
    {
        public int Created { get; set; }
        public int Updated { get; set; }

        /// <summary>取り込めたが伝えたいこと（エラーと違いロールバックしない。<c>CsvImportResult.Warnings</c>）</summary>
        public List<CsvImportError> Warnings { get; } = [];

        /// <summary>
        /// 保存の後に書く個別の監査ログ（対象の種類・ID・内容）。監査ログは書くたびに保存するため、
        /// 取込の途中で書くと検証前の変更まで保存してしまう。全行の検証が通って保存した後にまとめて書く
        /// </summary>
        public List<(string TargetType, string TargetId, object Detail)> Audits { get; } = [];
    }

    public async Task<CsvImportResult> ImportAsync(
        CsvKindInfo kind, string csvText, bool dryRun, CancellationToken ct)
    {
        var bundle = await ImportBundleAsync([new CsvBundleFile<CsvKindInfo>(kind.Kind, kind, csvText)], dryRun, ct);
        return bundle.Files[0].Result;
    }

    /// <summary>
    /// 複数ファイルの一括取込。全ファイルを1つのトランザクションで順に取り込み、
    /// どれか1つでもエラーがあれば全ファイルを取り消す（<see cref="CsvBundle"/>）
    /// </summary>
    public Task<CsvBundleImportResult> ImportBundleAsync(
        IReadOnlyList<CsvBundleFile<CsvKindInfo>> files, bool dryRun, CancellationToken ct) =>
        CsvBundle.ImportAsync(db, files, kind => kind, dryRun, ImportOneAsync, ct);

    /// <summary>
    /// 生産計画の期間置換（連携API <c>production-plans/replace</c>。docs-dev/ApsIntegrationTasks.md APSI-05）。
    /// 範囲（製造日の両端を含む。品目・工程で絞れる）の計画を消して、本文の CSV を取り込む。
    /// 削除と取込は1つのトランザクションで、取込に失敗すれば削除も戻る。本文に範囲・絞り込みの外の行があれば
    /// 何も消さずに全体をエラーにする（範囲の外の計画に触れないため）。列の解釈は CSV 取込と同じ
    /// </summary>
    public async Task<(CsvImportResult Result, int Deleted)> ReplaceProductionPlansAsync(
        string csvText, DateOnly from, DateOnly to, string? productCode, string? processCode, bool dryRun, CancellationToken ct)
    {
        var kind = MasterCsvKinds.Find(MasterCsvKinds.ProductionPlans)!;
        var deleted = 0;
        var bundle = await CsvBundle.ImportAsync(db, [new CsvBundleFile<CsvKindInfo>(kind.Kind, kind, csvText)],
            k => k, dryRun, async (k, table, errors, c) =>
            {
                foreach (var row in table.Rows)
                {
                    // 日付の形式の誤りは取込の検証に任せる（ここで二重にエラーを出さない）
                    var date = new CsvRowReader(table, row, []).DateOrNull("BusinessDate", null);
                    var outside = date is { } d && (d < from || d > to)
                        || productCode is not null && table.Value(row, "ProductCode") != productCode
                        || processCode is not null && table.Value(row, "ProcessCode") != processCode;
                    if (outside)
                    {
                        errors.Add(new CsvImportError(row.Line,
                            ApiText.T("置き換える範囲（製造日 {0:yyyy-MM-dd}〜{1:yyyy-MM-dd}・品目・工程の絞り込み）の外の行です。", from, to)));
                    }
                }
                if (errors.Count > 0)
                {
                    return new CsvFileImportCount(0, 0);
                }

                var query = db.ProductionPlans.Where(p => p.BusinessDate >= from && p.BusinessDate <= to);
                if (productCode is not null)
                {
                    query = query.Where(p => p.Product!.Code == productCode);
                }
                if (processCode is not null)
                {
                    query = query.Where(p => p.Process!.Code == processCode);
                }
                var existing = await query.ToListAsync(c);
                db.ProductionPlans.RemoveRange(existing);
                await db.SaveChangesAsync(c);
                deleted = existing.Count;

                var count = await ImportOneAsync(k, table, errors, c);
                if (errors.Count == 0)
                {
                    await auditLogger.LogAsync("Master", "Replace", kind.Kind, null,
                        detail: new { from, to, productCode, processCode, deleted, created = count.Created }, ct: c);
                }
                return count;
            }, ct);
        var result = bundle.Files[0].Result;
        return (result, result.Succeeded ? deleted : 0);
    }

    /// <summary>1ファイル分を取り込み、エラーが無ければ保存して監査ログを残す（トランザクションは呼び出し側）</summary>
    private async Task<CsvFileImportCount> ImportOneAsync(
        CsvKindInfo kind, CsvTable table, List<CsvImportError> errors, CancellationToken ct)
    {
        var counter = new ImportCounter();
        switch (kind.Kind)
        {
            case MasterCsvKinds.Products:
                await ImportProductsAsync(table, errors, counter, ct);
                break;
            case MasterCsvKinds.Processes:
                await ImportProcessesAsync(table, errors, counter, ct);
                break;
            case MasterCsvKinds.Equipments:
                await ImportEquipmentsAsync(table, errors, counter, ct);
                break;
            case MasterCsvKinds.EquipmentParts:
                await ImportEquipmentPartsAsync(table, errors, counter, ct);
                break;
            case MasterCsvKinds.Tools:
                await ImportToolsAsync(table, errors, counter, ct);
                break;
            case MasterCsvKinds.WorkCenters:
                await ImportWorkCentersAsync(table, errors, counter, ct);
                break;
            case MasterCsvKinds.Locations:
                await ImportLocationsAsync(table, errors, counter, ct);
                break;
            case MasterCsvKinds.InspectionItems:
                await ImportInspectionItemsAsync(table, errors, counter, ct);
                break;
            case MasterCsvKinds.ControlItems:
                await ImportControlItemsAsync(table, errors, counter, ct);
                break;
            case MasterCsvKinds.Checklists:
                await ImportChecklistsAsync(table, errors, counter, ct);
                break;
            case MasterCsvKinds.DefectReasons:
                await ImportDefectReasonsAsync(table, errors, counter, ct);
                break;
            case MasterCsvKinds.Skills:
                await ImportSkillsAsync(table, errors, counter, ct);
                break;
            case MasterCsvKinds.Bom:
                await ImportBomAsync(table, errors, counter, ct);
                break;
            case MasterCsvKinds.Routing:
                await ImportRoutingAsync(table, errors, counter, ct);
                break;
            case MasterCsvKinds.WorkProcedures:
                await ImportWorkProceduresAsync(table, errors, counter, ct);
                break;
            case MasterCsvKinds.MaintenanceProcedures:
                await ImportMaintenanceProceduresAsync(table, errors, counter, ct);
                break;
            case MasterCsvKinds.InspectionDevices:
                await ImportInspectionDevicesAsync(table, errors, counter, ct);
                break;
            case MasterCsvKinds.EquipmentAlarmCodes:
                await ImportEquipmentAlarmCodesAsync(table, errors, counter, ct);
                break;
            case MasterCsvKinds.Shifts:
                await ImportShiftsAsync(table, errors, counter, ct);
                break;
            case MasterCsvKinds.Users:
                await ImportUsersAsync(table, errors, counter, ct);
                break;
            case MasterCsvKinds.UserSkills:
                await ImportUserSkillsAsync(table, errors, counter, ct);
                break;
            case MasterCsvKinds.ProductionPlans:
                await ImportProductionPlansAsync(table, errors, counter, ct);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }

        if (errors.Count == 0)
        {
            await db.SaveChangesAsync(ct);
            await auditLogger.LogAsync("Master", "CsvImport", kind.Kind, null,
                detail: $"rows={table.Rows.Count}, created={counter.Created}, updated={counter.Updated}", ct: ct);
            foreach (var (targetType, targetId, detail) in counter.Audits)
            {
                await auditLogger.LogAsync("Master", "Update", targetType, targetId, detail: detail, ct: ct);
            }
        }
        return new CsvFileImportCount(counter.Created, counter.Updated) { Warnings = counter.Warnings };
    }

    // ---- 単票マスタ ----

    private async Task ImportProductsAsync(
        CsvTable table, List<CsvImportError> errors, ImportCounter counter, CancellationToken ct)
    {
        var byCode = await db.Products.ToDictionaryAsync(p => p.Code, StringComparer.Ordinal, ct);
        // 既定ロケーションの条件は単票APIと共通
        var locationIds = await ProductStructurePolicy.AssignableDefaultLocations(db.Locations.AsNoTracking())
            .ToDictionaryAsync(l => l.Code, l => l.Id, StringComparer.Ordinal, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var row in table.Rows)
        {
            var reader = new CsvRowReader(table, row, errors);
            var code = reader.RequiredText("Code", 50);
            if (reader.Failed || !CheckUnique(reader, seen, code, "品目コード"))
            {
                continue;
            }

            var isNew = !byCode.TryGetValue(code, out var product);
            product ??= new Product { Code = code };

            var name = reader.RequiredText("Name", 200);
            var unit = reader.RequiredText("Unit", 20);
            var specification = reader.Text("Specification", product.Specification);
            var type = reader.Enum("Type", product.Type, CsvEnumLabels.ProductTypes);
            var defectRate = reader.Number("StandardDefectRate", product.StandardDefectRate, 0, 99.99m);
            var defaultLocationId = reader.Reference(
                "DefaultLocationCode", product.DefaultLocationId, locationIds, "ロケーション");
            var isActive = reader.Bool("IsActive", product.IsActive);
            // 列を省けば今の値のまま、空欄なら承認しない（null）
            var threshold = reader.NumberOrNull("AdjustApprovalThreshold", product.AdjustApprovalThreshold, 0.000001m);
            if (reader.Failed)
            {
                continue;
            }

            product.Name = name;
            product.Unit = unit;
            product.Specification = specification;
            product.Type = type;
            product.StandardDefectRate = defectRate;
            product.DefaultLocationId = defaultLocationId;
            product.IsActive = isActive;
            product.AdjustApprovalThreshold = threshold;
            product.UpdatedAt = DateTimeOffset.UtcNow;

            if (isNew)
            {
                db.Products.Add(product);
                byCode[code] = product;
                counter.Created++;
            }
            else
            {
                counter.Updated++;
            }
        }
    }

    private async Task ImportProcessesAsync(
        CsvTable table, List<CsvImportError> errors, ImportCounter counter, CancellationToken ct)
    {
        var byCode = await db.Processes.ToDictionaryAsync(p => p.Code, StringComparer.Ordinal, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var row in table.Rows)
        {
            var reader = new CsvRowReader(table, row, errors);
            var code = reader.RequiredText("Code", 50);
            if (reader.Failed || !CheckUnique(reader, seen, code, "工程コード"))
            {
                continue;
            }

            var isNew = !byCode.TryGetValue(code, out var process);
            process ??= new ProcessMaster { Code = code };

            var name = reader.RequiredText("Name", 200);
            var category = reader.Enum("Category", process.Category, CsvEnumLabels.MakeOrBuys);
            var isActive = reader.Bool("IsActive", process.IsActive);
            if (reader.Failed)
            {
                continue;
            }

            process.Name = name;
            process.Category = category;
            process.IsActive = isActive;

            if (isNew)
            {
                db.Processes.Add(process);
                byCode[code] = process;
                counter.Created++;
            }
            else
            {
                counter.Updated++;
            }
        }
    }

    private async Task ImportEquipmentsAsync(
        CsvTable table, List<CsvImportError> errors, ImportCounter counter, CancellationToken ct)
    {
        var byAssetNo = await db.Equipments.ToDictionaryAsync(e => e.AssetNo, StringComparer.Ordinal, ct);
        var workCenters = await db.WorkCenters.AsNoTracking()
            .ToDictionaryAsync(w => w.Code, StringComparer.Ordinal, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var row in table.Rows)
        {
            var reader = new CsvRowReader(table, row, errors);
            var assetNo = reader.RequiredText("AssetNo", 50);
            if (reader.Failed || !CheckUnique(reader, seen, assetNo, "資産番号"))
            {
                continue;
            }

            var isNew = !byAssetNo.TryGetValue(assetNo, out var equipment);
            equipment ??= new Equipment { AssetNo = assetNo };

            var name = reader.RequiredText("Name", 200);
            var site = reader.Text("Site", equipment.Site, 200);
            var workCenter = ResolveWorkCenter(
                reader, table, "WorkCenterCode", equipment.WorkCenterId, workCenters, out var workCenterKept);
            var status = reader.Enum("Status", equipment.Status, CsvEnumLabels.EquipmentStatuses);
            var maintenanceType = reader.Enum("MaintenanceType", equipment.MaintenanceType, CsvEnumLabels.MaintenanceTypes);
            var threshold = reader.NumberOrNull("MaintenanceThreshold", equipment.MaintenanceThreshold, 0);
            var parts = reader.Text("MaintenanceParts", equipment.MaintenanceParts);
            var isActive = reader.Bool("IsActive", equipment.IsActive);
            var collectsEvents = reader.Bool("CollectsEvents", equipment.CollectsEvents);
            if (reader.Failed)
            {
                continue;
            }

            // 設備は作業区（最下段）にだけ紐付ける。判定は単票APIと同じ（Spec.md 5.1 Equipment）
            if (!workCenterKept && WorkCenterHierarchyPolicy.CheckEquipmentPlacement(workCenter) is { } placement)
            {
                reader.Fail(placement);
                continue;
            }

            equipment.Name = name;
            equipment.Site = site;
            if (!workCenterKept)
            {
                equipment.WorkCenterId = workCenter?.Id;
            }
            if (isNew)
            {
                equipment.Status = status;
            }
            else
            {
                // 登録済みの設備の状態の変化は Webhook equipment.status-changed を積む（画面・保全実績と同じ経路）
                await equipmentStatus.ChangeAsync(equipment, status, EquipmentStatusChangeSource.MasterCsv, ct);
            }
            equipment.MaintenanceType = maintenanceType;
            equipment.MaintenanceThreshold = threshold;
            equipment.MaintenanceParts = parts;
            equipment.IsActive = isActive;
            equipment.CollectsEvents = collectsEvents;

            if (isNew)
            {
                db.Equipments.Add(equipment);
                byAssetNo[assetNo] = equipment;
                counter.Created++;
            }
            else
            {
                counter.Updated++;
            }
        }
    }

    /// <summary>
    /// 設備の保全部品。単票APIと同じく設備ごとの一括置換にする
    /// （行単位の追加だと、CSVから削除したつもりの部品が残る）
    /// </summary>
    private async Task ImportEquipmentPartsAsync(
        CsvTable table, List<CsvImportError> errors, ImportCounter counter, CancellationToken ct)
    {
        var equipmentIds = await db.Equipments.AsNoTracking()
            .ToDictionaryAsync(e => e.AssetNo, e => e.Id, StringComparer.Ordinal, ct);
        var productIds = await db.Products.AsNoTracking()
            .ToDictionaryAsync(p => p.Code, p => p.Id, StringComparer.Ordinal, ct);

        foreach (var group in GroupRows(table, "EquipmentAssetNo", errors))
        {
            var groupReader = new CsvRowReader(table, group.First(), errors);
            var assetNo = groupReader.RequiredText("EquipmentAssetNo");
            if (!equipmentIds.TryGetValue(assetNo, out var equipmentId))
            {
                groupReader.Fail(ApiText.T("設備 '{0}' は登録されていません。先に設備マスタを取り込んでください。", assetNo));
                continue;
            }

            var parts = new List<EquipmentPart>();
            var seenProducts = new HashSet<int>();
            var failed = false;
            foreach (var row in group)
            {
                var reader = new CsvRowReader(table, row, errors);
                var productId = reader.Reference("ProductCode", null, productIds, "部品の品目");
                var category = reader.Enum("Category", MaintenancePartCategory.Consumable,
                    CsvEnumLabels.MaintenancePartCategories);
                var quantity = reader.Number("QuantityPer", 0m, 0);
                var note = reader.Text("Note", null, 500);
                if (productId is null && !reader.Failed)
                {
                    reader.Fail(ApiText.T("ProductCode（部品の品目コード）は必須です。"));
                }
                if (productId is { } id && !seenProducts.Add(id))
                {
                    reader.Fail(ApiText.T("設備 '{0}' に同じ品目が複数行あります。", assetNo));
                }
                if (reader.Failed)
                {
                    failed = true;
                    continue;
                }
                parts.Add(new EquipmentPart
                {
                    EquipmentId = equipmentId,
                    ProductId = productId!.Value,
                    Category = category,
                    QuantityPer = quantity,
                    Note = note,
                });
            }
            if (failed)
            {
                continue;
            }

            var existing = await db.EquipmentParts.Where(p => p.EquipmentId == equipmentId).ToListAsync(ct);
            db.EquipmentParts.RemoveRange(existing);
            db.EquipmentParts.AddRange(parts);
            if (existing.Count == 0)
            {
                counter.Created++;
            }
            else
            {
                counter.Updated++;
            }
        }
    }

    private async Task ImportToolsAsync(
        CsvTable table, List<CsvImportError> errors, ImportCounter counter, CancellationToken ct)
    {
        var byCode = await db.Tools.ToDictionaryAsync(t => t.Code, StringComparer.Ordinal, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // 状態の手変更を画面と同じ条件で判定するため、引当中の治工具を先に集めておく
        var openIssueToolIds = (await db.ToolIssues
                .Where(i => i.Status == ToolIssueStatus.Allocated || i.Status == ToolIssueStatus.Issued)
                .Select(i => i.ToolId)
                .ToListAsync(ct))
            .ToHashSet();

        foreach (var row in table.Rows)
        {
            var reader = new CsvRowReader(table, row, errors);
            var code = reader.RequiredText("Code", 50);
            if (reader.Failed || !CheckUnique(reader, seen, code, "治工具コード"))
            {
                continue;
            }

            var isNew = !byCode.TryGetValue(code, out var tool);
            tool ??= new Tool { Code = code };

            var name = reader.RequiredText("Name", 200);
            var toolType = reader.Text("ToolType", tool.ToolType, 100);
            var lifeCount = reader.IntOrNull("LifeThresholdCount", tool.LifeThresholdCount, 0);
            var lifeHours = reader.NumberOrNull("LifeThresholdHours", tool.LifeThresholdHours, 0);
            var status = reader.Enum("Status", tool.Status, CsvEnumLabels.ToolStatuses);
            var isActive = reader.Bool("IsActive", tool.IsActive);
            if (!reader.Failed && ToolIssuePolicy.CheckManualStatus(code, isNew ? null : tool.Status, status,
                    !isNew && openIssueToolIds.Contains(tool.Id)) is { } statusError)
            {
                reader.Fail(statusError);
            }
            if (reader.Failed)
            {
                continue;
            }

            tool.Name = name;
            tool.ToolType = toolType;
            tool.LifeThresholdCount = lifeCount;
            tool.LifeThresholdHours = lifeHours;
            tool.Status = status;
            tool.IsActive = isActive;

            if (isNew)
            {
                db.Tools.Add(tool);
                byCode[code] = tool;
                counter.Created++;
            }
            else
            {
                counter.Updated++;
            }
        }
    }

    private async Task ImportDefectReasonsAsync(
        CsvTable table, List<CsvImportError> errors, ImportCounter counter, CancellationToken ct)
    {
        var byCode = await db.DefectReasons.ToDictionaryAsync(r => r.Code, StringComparer.Ordinal, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var row in table.Rows)
        {
            var reader = new CsvRowReader(table, row, errors);
            var code = reader.RequiredText("Code", 50);
            if (reader.Failed || !CheckUnique(reader, seen, code, "不良理由コード"))
            {
                continue;
            }

            var isNew = !byCode.TryGetValue(code, out var reason);
            reason ??= new DefectReason { Code = code };

            var name = reader.RequiredText("Name", 200);
            var category = reader.Enum("Category", reason.Category, CsvEnumLabels.DefectReasonCategories);
            var isActive = reader.Bool("IsActive", reason.IsActive);
            if (reader.Failed)
            {
                continue;
            }

            reason.Name = name;
            reason.Category = category;
            reason.IsActive = isActive;

            if (isNew)
            {
                db.DefectReasons.Add(reason);
                byCode[code] = reason;
                counter.Created++;
            }
            else
            {
                counter.Updated++;
            }
        }
    }

    /// <summary>
    /// 作業区の取込。上位をコードで参照するため2周する。
    /// 1周目で全行の実体を用意し（同じファイル内で上位が後に書かれていても引けるようにする）、
    /// 2周目で上位を結び付けて階層の妥当性を <see cref="WorkCenterHierarchyPolicy"/> で検証する。
    /// 判定を単票APIと共有するので、フォームからは作れない階層がCSVからだけ通ることがない。
    /// </summary>
    /// <summary>
    /// CSVの作業区コード列を解決する。列が無いときは現在値を保つ（<paramref name="kept"/> が true）。
    /// 列があって空欄なら「紐付けを外す」意味になるため null を返す。
    /// </summary>
    private static WorkCenter? ResolveWorkCenter(
        CsvRowReader reader, CsvTable table, string column, int? currentId,
        IReadOnlyDictionary<string, WorkCenter> byCode, out bool kept)
    {
        if (!table.HasColumn(column))
        {
            kept = true;
            return currentId is null ? null : byCode.Values.FirstOrDefault(w => w.Id == currentId);
        }
        kept = false;
        var code = reader.Text(column, null, 50);
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }
        if (byCode.TryGetValue(code, out var found))
        {
            return found;
        }
        reader.Fail(ApiText.T("作業区 '{0}' は登録されていません（{1}）。", code, column));
        return null;
    }

    private async Task ImportWorkCentersAsync(
        CsvTable table, List<CsvImportError> errors, ImportCounter counter, CancellationToken ct)
    {
        var byCode = await db.WorkCenters.ToDictionaryAsync(w => w.Code, StringComparer.Ordinal, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var staged = new List<(CsvRowReader Reader, WorkCenter Entity, string? ParentCode, bool IsNew)>();

        // 1周目：実体を用意し、上位以外の項目を埋める
        foreach (var row in table.Rows)
        {
            var reader = new CsvRowReader(table, row, errors);
            var code = reader.RequiredText("Code", 50);
            if (reader.Failed || !CheckUnique(reader, seen, code, "作業区コード"))
            {
                continue;
            }

            var isNew = !byCode.TryGetValue(code, out var workCenter);
            workCenter ??= new WorkCenter { Code = code };

            var name = reader.Text("Name", workCenter.Name, 200) ?? workCenter.Name;
            var level = reader.Enum("Level", workCenter.Level, CsvEnumLabels.WorkCenterLevels);
            var parentCode = reader.Text("ParentCode", null, 50);
            var isActive = reader.Bool("IsActive", workCenter.IsActive);
            if (reader.Failed)
            {
                continue;
            }
            if (string.IsNullOrWhiteSpace(name))
            {
                reader.Fail(ApiText.T("Name は必須です。"));
                continue;
            }

            workCenter.Name = name;
            workCenter.Level = level;
            workCenter.IsActive = isActive;

            if (isNew)
            {
                db.WorkCenters.Add(workCenter);
                byCode[code] = workCenter;
            }
            staged.Add((reader, workCenter, parentCode, isNew));
        }

        // 2周目：上位を結び付けて階層を検証する
        var all = byCode.Values.ToList();
        foreach (var (reader, workCenter, parentCode, isNew) in staged)
        {
            WorkCenter? parent = null;
            if (!string.IsNullOrWhiteSpace(parentCode))
            {
                if (!byCode.TryGetValue(parentCode, out parent))
                {
                    reader.Fail(ApiText.T("上位の作業区 '{0}' は登録されていません（ParentCode）。", parentCode));
                    continue;
                }
            }
            // 列が無いときは現在の上位を保つ（列単位の部分更新を既存マスタと揃える）
            else if (!table.HasColumn("ParentCode") && workCenter.ParentId is { } currentParentId)
            {
                parent = all.FirstOrDefault(x => x.Id == currentParentId);
            }

            var selfId = isNew ? (int?)null : workCenter.Id;
            if (WorkCenterHierarchyPolicy.Check(workCenter.Code, workCenter.Level, parent, selfId, all) is { } reason)
            {
                reader.Fail(reason);
                continue;
            }

            // 新規の上位はまだIdを持たないため、ナビゲーションで結ぶ（保存時にEFがIdを埋める）
            workCenter.Parent = parent;
            workCenter.ParentId = parent?.Id;

            if (isNew)
            {
                counter.Created++;
            }
            else
            {
                counter.Updated++;
            }
        }
    }

    private async Task ImportLocationsAsync(
        CsvTable table, List<CsvImportError> errors, ImportCounter counter, CancellationToken ct)
    {
        var byCode = await db.Locations.ToDictionaryAsync(l => l.Code, StringComparer.Ordinal, ct);
        var workCenters = await db.WorkCenters.AsNoTracking()
            .ToDictionaryAsync(w => w.Code, StringComparer.Ordinal, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var row in table.Rows)
        {
            var reader = new CsvRowReader(table, row, errors);
            var code = reader.RequiredText("Code", 50);
            if (reader.Failed || !CheckUnique(reader, seen, code, "ロケーションコード"))
            {
                continue;
            }

            var isNew = !byCode.TryGetValue(code, out var location);
            location ??= new Location { Code = code };

            var areaType = reader.Enum("AreaType", location.AreaType, CsvEnumLabels.LocationAreaTypes);
            var workCenter = ResolveWorkCenter(
                reader, table, "WorkCenterCode", location.WorkCenterId, workCenters, out var workCenterKept);
            var shelfNo = reader.Text("ShelfNo", location.ShelfNo, 50);
            var isActive = reader.Bool("IsActive", location.IsActive);
            if (reader.Failed)
            {
                continue;
            }

            // 倉庫は工場直下に置かれることがあるため段は問わない（Spec.md 5.1 Location）
            if (!workCenterKept && WorkCenterHierarchyPolicy.CheckLocationPlacement(workCenter) is { } placement)
            {
                reader.Fail(placement);
                continue;
            }

            location.AreaType = areaType;
            location.ShelfNo = shelfNo;
            if (!workCenterKept)
            {
                location.WorkCenterId = workCenter?.Id;
            }
            location.IsActive = isActive;

            if (isNew)
            {
                db.Locations.Add(location);
                byCode[code] = location;
                counter.Created++;
            }
            else
            {
                counter.Updated++;
            }
        }
    }

    private async Task ImportInspectionItemsAsync(
        CsvTable table, List<CsvImportError> errors, ImportCounter counter, CancellationToken ct)
    {
        var byCode = await db.InspectionItems.ToDictionaryAsync(i => i.Code, StringComparer.Ordinal, ct);
        var productIds = await ProductIdsAsync(ct);
        var processIds = await db.Processes.AsNoTracking()
            .ToDictionaryAsync(p => p.Code, p => p.Id, StringComparer.Ordinal, ct);
        var skillIds = await db.Skills.AsNoTracking()
            .ToDictionaryAsync(s => s.Code, s => s.Id, StringComparer.Ordinal, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var row in table.Rows)
        {
            var reader = new CsvRowReader(table, row, errors);
            var code = reader.RequiredText("Code", 50);
            if (reader.Failed || !CheckUnique(reader, seen, code, "検査項目コード"))
            {
                continue;
            }

            var isNew = !byCode.TryGetValue(code, out var item);
            item ??= new InspectionItem { Code = code };

            var name = reader.RequiredText("Name", 200);
            var productId = reader.Reference("TargetProductCode", item.TargetProductId, productIds, "対象品目");
            var processId = reader.Reference("TargetProcessCode", item.TargetProcessId, processIds, "対象工程");
            var type = reader.Enum("Type", item.Type, CsvEnumLabels.InspectionTypes);
            var lower = reader.NumberOrNull("LowerLimit", item.LowerLimit);
            var upper = reader.NumberOrNull("UpperLimit", item.UpperLimit);
            var standard = reader.NumberOrNull("StandardValue", item.StandardValue);
            var method = reader.Text("Method", item.Method, 200);
            var sampling = reader.IntOrNull("SamplingCount", item.SamplingCount, 0);
            var requiredSkillId = reader.Reference("RequiredSkillCode", item.RequiredSkillId, skillIds, "スキル・資格");
            var isActive = reader.Bool("IsActive", item.IsActive);
            // 判定条件は単票APIと共通（片方だけ通る状態を作らない。Spec.md 7.4）
            if (!reader.Failed
                && InspectionItemPolicy.CheckDefinition(type, productId, processId, lower, upper, standard) is { } invalid)
            {
                reader.Fail(invalid);
            }
            if (reader.Failed)
            {
                continue;
            }

            // 基準そのものが変わる更新は版数を上げる（C-10-10-03）
            var criteriaChanged = !isNew &&
                (item.Type != type || item.LowerLimit != lower || item.UpperLimit != upper
                 || item.StandardValue != standard || item.Method != method || item.SamplingCount != sampling
                 || item.RequiredSkillId != requiredSkillId);

            item.Name = name;
            item.TargetProductId = productId;
            item.TargetProcessId = processId;
            item.Type = type;
            item.LowerLimit = lower;
            item.UpperLimit = upper;
            item.StandardValue = standard;
            item.Method = method;
            item.SamplingCount = sampling;
            item.RequiredSkillId = requiredSkillId;
            item.IsActive = isActive;
            if (criteriaChanged)
            {
                item.Version++;
            }

            if (isNew)
            {
                db.InspectionItems.Add(item);
                byCode[code] = item;
                counter.Created++;
            }
            else
            {
                counter.Updated++;
            }
        }
    }

    private async Task ImportSkillsAsync(
        CsvTable table, List<CsvImportError> errors, ImportCounter counter, CancellationToken ct)
    {
        var byCode = await db.Skills.ToDictionaryAsync(s => s.Code, StringComparer.Ordinal, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var row in table.Rows)
        {
            var reader = new CsvRowReader(table, row, errors);
            var code = reader.RequiredText("Code", 50);
            if (reader.Failed || !CheckUnique(reader, seen, code, "スキル・資格コード"))
            {
                continue;
            }

            var isNew = !byCode.TryGetValue(code, out var skill);
            skill ??= new SkillMaster { Code = code };

            var name = reader.RequiredText("Name", 200);
            var type = reader.Enum("Type", skill.Type, CsvEnumLabels.SkillTypes);
            var requiresExpiry = reader.Bool("RequiresExpiry", skill.RequiresExpiry);
            var isActive = reader.Bool("IsActive", skill.IsActive);
            if (reader.Failed)
            {
                continue;
            }

            skill.Name = name;
            skill.Type = type;
            skill.RequiresExpiry = requiresExpiry;
            skill.IsActive = isActive;

            if (isNew)
            {
                db.Skills.Add(skill);
                byCode[code] = skill;
                counter.Created++;
            }
            else
            {
                counter.Updated++;
            }
        }
    }

    // ---- 明細を持つマスタ（同一キーの行をまとめて一括置換）----

    private async Task ImportControlItemsAsync(
        CsvTable table, List<CsvImportError> errors, ImportCounter counter, CancellationToken ct)
    {
        var byCode = await db.ControlItems.ToDictionaryAsync(i => i.Code, StringComparer.Ordinal, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // 工順から紐付けている項目を無効化できないのは単票APIと同じ。行ごとに引けるよう先にまとめて読む
        // （工順は別種別のCSVなので、この取込の途中で紐付けが変わることはない）
        var referencingProducts = (await db.RoutingControlItems.AsNoTracking()
                .Select(l => new { l.ControlItemId, ProductCode = l.Routing!.Product!.Code })
                .Distinct()
                .ToListAsync(ct))
            .GroupBy(x => x.ControlItemId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyCollection<string>)g.Select(x => x.ProductCode).ToList());

        foreach (var row in table.Rows)
        {
            var reader = new CsvRowReader(table, row, errors);
            var code = reader.RequiredText("Code", 50);
            if (reader.Failed || !CheckUnique(reader, seen, code, "工程管理項目コード"))
            {
                continue;
            }

            var isNew = !byCode.TryGetValue(code, out var item);
            item ??= new ControlItem { Code = code };

            var name = reader.RequiredText("Name", 200);
            var unit = reader.Text("Unit", item.Unit, 30);
            var target = reader.NumberOrNull("TargetValue", item.TargetValue);
            var lower = reader.NumberOrNull("LowerLimit", item.LowerLimit);
            var upper = reader.NumberOrNull("UpperLimit", item.UpperLimit);
            var isActive = reader.Bool("IsActive", item.IsActive);
            if (!isNew && item.IsActive && !isActive
                && MasterDeactivationPolicy.CheckControlItem(
                    code, referencingProducts.GetValueOrDefault(item.Id, [])) is { } inUse)
            {
                reader.Fail(inUse);
            }
            if (reader.Failed)
            {
                continue;
            }
            // 判定条件は単票APIと同じにする（片方だけ通る状態を作らない。Spec.md 7.4）
            if (lower is { } l && upper is { } u && l > u)
            {
                reader.Fail(ApiText.T("許容下限は許容上限以下で指定してください。"));
                continue;
            }
            if (target is { } tv && ((lower is { } lo && tv < lo) || (upper is { } up && tv > up)))
            {
                reader.Fail(ApiText.T("指示値が許容範囲の外にあります。"));
                continue;
            }

            item.Name = name;
            item.Unit = unit;
            item.TargetValue = target;
            item.LowerLimit = lower;
            item.UpperLimit = upper;
            item.IsActive = isActive;

            if (isNew)
            {
                db.ControlItems.Add(item);
                byCode[code] = item;
                counter.Created++;
            }
            else
            {
                item.Version++; // 条件の改訂
                counter.Updated++;
            }
        }
    }

    private async Task ImportChecklistsAsync(
        CsvTable table, List<CsvImportError> errors, ImportCounter counter, CancellationToken ct)
    {
        var byCode = await db.Checklists.Include(c => c.Items)
            .ToDictionaryAsync(c => c.Code, StringComparer.Ordinal, ct);

        foreach (var group in GroupRows(table, "Code", errors))
        {
            var headerReader = new CsvRowReader(table, group.First(), errors);
            var code = headerReader.RequiredText("Code", 50);
            var isNew = !byCode.TryGetValue(code, out var checklist);
            checklist ??= new Checklist { Code = code };

            var name = headerReader.RequiredText("Name", 200);
            var category = headerReader.Enum("Category", checklist.Category, CsvEnumLabels.ChecklistCategories);
            var isActive = headerReader.Bool("IsActive", checklist.IsActive);

            var items = new List<ChecklistItem>();
            var sequences = new HashSet<int>();
            var failed = headerReader.Failed;
            foreach (var row in group)
            {
                var reader = new CsvRowReader(table, row, errors);
                var sequenceText = table.Value(row, "Sequence");
                var text = table.Value(row, "Text");
                if (sequenceText is null && text is null)
                {
                    continue; // 項目なしの見出し行
                }

                var sequence = reader.IntOrNull("Sequence", null, 1);
                var itemText = reader.RequiredText("Text", 500);
                var isRequired = reader.Bool("IsRequired", true);
                if (sequence is null)
                {
                    reader.Fail(ApiText.T("Sequence（項目の表示順）は1以上の整数で指定してください。"));
                }
                else if (!sequences.Add(sequence.Value))
                {
                    reader.Fail(ApiText.T("チェックリスト '{0}' の項目の表示順 {1} が重複しています。", code, sequence));
                }
                if (reader.Failed)
                {
                    failed = true;
                    continue;
                }
                items.Add(new ChecklistItem { Sequence = sequence!.Value, Text = itemText, IsRequired = isRequired });
            }
            if (failed)
            {
                continue;
            }

            checklist.Name = name;
            checklist.Category = category;
            checklist.IsActive = isActive;
            checklist.Items.Clear();
            checklist.Items.AddRange(items);

            if (isNew)
            {
                db.Checklists.Add(checklist);
                byCode[code] = checklist;
                counter.Created++;
            }
            else
            {
                counter.Updated++;
            }
        }
    }

    private async Task ImportBomAsync(
        CsvTable table, List<CsvImportError> errors, ImportCounter counter, CancellationToken ct)
    {
        var productIds = await ProductIdsAsync(ct);
        var existing = await db.BomItems.ToListAsync(ct);
        // 循環の判定に使う明細。取り込んだ親品目の分はその都度置き換え、後の行が前の行と循環するのも捕まえる
        var edges = existing.GroupBy(b => b.ParentProductId)
            .ToDictionary(g => g.Key, g => g.Select(b => b.ChildProductId).ToList());
        var codeById = productIds.ToDictionary(p => p.Value, p => p.Key);

        foreach (var group in GroupRows(table, "ParentProductCode", errors))
        {
            var parentReader = new CsvRowReader(table, group.First(), errors);
            var parentCode = parentReader.RequiredText("ParentProductCode");
            if (!productIds.TryGetValue(parentCode, out var parentId))
            {
                parentReader.Fail(ApiText.T("親品目 '{0}' は登録されていません。先に品目マスタを取り込んでください。", parentCode));
                continue;
            }

            var lines = new List<BomItem>();
            var children = new HashSet<int>();
            var failed = false;
            foreach (var row in group)
            {
                var reader = new CsvRowReader(table, row, errors);
                var childCode = reader.RequiredText("ChildProductCode");
                var childId = reader.Reference("ChildProductCode", null, productIds, "子品目");
                var quantity = reader.NumberOrNull("QuantityPer", null, 0.000001m);
                var makeOrBuy = reader.Enum("MakeOrBuy", MakeOrBuy.InHouse, CsvEnumLabels.MakeOrBuys);
                var alternativeGroup = reader.Text("AlternativeGroup", null, 50);
                var isAlternative = reader.Bool("IsAlternative", false);
                var routingSequence = reader.IntOrNull("RoutingSequence", null, 1);
                if (quantity is null && !reader.Failed)
                {
                    reader.Fail(ApiText.T("QuantityPer（必要数量）は必須です。"));
                }
                if (childId == parentId)
                {
                    reader.Fail(ApiText.T("品目 '{0}' 自身をMBOMの子品目にはできません。", childCode));
                }
                else if (childId is not null && !children.Add(childId.Value))
                {
                    reader.Fail(ApiText.T("親品目 '{0}' に子品目 '{1}' が重複しています。", parentCode, childCode));
                }
                if (reader.Failed)
                {
                    failed = true;
                    continue;
                }
                lines.Add(new BomItem
                {
                    ParentProductId = parentId,
                    ChildProductId = childId!.Value,
                    QuantityPer = quantity!.Value,
                    MakeOrBuy = makeOrBuy,
                    AlternativeGroup = ProductStructurePolicy.NormalizeAlternativeGroup(alternativeGroup),
                    IsAlternative = isAlternative,
                    RoutingSequence = routingSequence,
                });
            }
            if (failed)
            {
                continue;
            }
            if (ProductStructurePolicy.CheckAlternativeGroups(
                    lines.Select(l => (codeById[l.ChildProductId], l.AlternativeGroup, l.IsAlternative))) is { } alternativeError)
            {
                parentReader.Fail(ApiText.T("親品目 '{0}'：{1}", parentCode, alternativeError));
                continue;
            }
            if (ProductStructurePolicy.FindBomCycle(edges, parentId, lines.Select(l => l.ChildProductId)) is { } cycle)
            {
                parentReader.Fail(ApiText.T("MBOMが循環します（{0}）。", string.Join(" → ", cycle.Select(id => codeById[id]))));
                continue;
            }
            edges[parentId] = [.. lines.Select(l => l.ChildProductId)];

            var current = existing.Where(b => b.ParentProductId == parentId).ToList();
            // 設計変更の追跡（A-40-10-05）は単票APIと同じ形で残す。CSVから改訂すると中身が追えない、にしない
            counter.Audits.Add(("Bom", parentId.ToString(), ProductStructureService.BomChangeDetail(current, lines, codeById)));
            db.BomItems.RemoveRange(current);
            db.BomItems.AddRange(lines);
            if (current.Count > 0)
            {
                counter.Updated++;
            }
            else
            {
                counter.Created++;
            }
        }
    }

    private async Task ImportWorkProceduresAsync(
        CsvTable table, List<CsvImportError> errors, ImportCounter counter, CancellationToken ct)
    {
        var byNo = await db.WorkProcedures.ToDictionaryAsync(p => p.ProcedureNo, StringComparer.Ordinal, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // 参照中の手順書を無効化できないのは単票APIと同じ。行ごとに引けるよう先にまとめて読む
        // （工順は別種別のCSVなので、この取込の途中で参照関係が変わることはない）
        var referencingProducts = (await db.Routings.AsNoTracking()
                .Where(r => r.WorkProcedureId != null)
                .Select(r => new { ProcedureId = r.WorkProcedureId!.Value, ProductCode = r.Product!.Code })
                .Distinct()
                .ToListAsync(ct))
            .GroupBy(x => x.ProcedureId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyCollection<string>)g.Select(x => x.ProductCode).ToList());

        foreach (var row in table.Rows)
        {
            var reader = new CsvRowReader(table, row, errors);
            var procedureNo = reader.RequiredText("ProcedureNo", 50);
            if (reader.Failed || !CheckUnique(reader, seen, procedureNo, "手順書番号"))
            {
                continue;
            }

            var isNew = !byNo.TryGetValue(procedureNo, out var procedure);
            procedure ??= new WorkProcedure { ProcedureNo = procedureNo };

            var title = reader.RequiredText("Title", 200);
            var steps = reader.Text("Steps", procedure.Steps, 4000) ?? string.Empty;
            var reference = reader.Text("Reference", procedure.Reference, 500);
            var isActive = reader.Bool("IsActive", procedure.IsActive);
            if (!reader.Failed && string.IsNullOrWhiteSpace(steps) && string.IsNullOrWhiteSpace(reference))
            {
                reader.Fail(ApiText.T("Steps（手順ステップ）かReference（手順書の所在）のどちらかを指定してください。"));
            }
            if (!isNew && procedure.IsActive && !isActive
                && MasterDeactivationPolicy.CheckWorkProcedure(
                    procedureNo, referencingProducts.GetValueOrDefault(procedure.Id, [])) is { } inUse)
            {
                reader.Fail(inUse);
            }
            if (reader.Failed)
            {
                continue;
            }

            procedure.Title = title;
            procedure.Steps = steps;
            procedure.Reference = reference;
            procedure.IsActive = isActive;

            if (isNew)
            {
                db.WorkProcedures.Add(procedure);
                byNo[procedureNo] = procedure;
                counter.Created++;
            }
            else
            {
                procedure.Version++; // 取込による改訂も版数を上げる（I-30-40-02）
                counter.Updated++;
            }
        }
    }

    /// <summary>
    /// 保全手順書（E-10-20）。更新は版数を上げる（単票APIの更新と同じ。E-20-30-06）。
    /// 単票APIは無効化を制限していないため、ここでも参照中の手順書の無効化を拒否しない
    /// （保全指示は手順書を版数ごと固定せず、無効な手順書は新しい指示で選べなくなるだけ）
    /// </summary>
    private async Task ImportMaintenanceProceduresAsync(
        CsvTable table, List<CsvImportError> errors, ImportCounter counter, CancellationToken ct)
    {
        var byNo = await db.MaintenanceProcedures.ToDictionaryAsync(p => p.ProcedureNo, StringComparer.Ordinal, ct);
        var equipmentIds = await db.Equipments.AsNoTracking()
            .ToDictionaryAsync(e => e.AssetNo, e => e.Id, StringComparer.Ordinal, ct);
        var toolIds = await db.Tools.AsNoTracking()
            .ToDictionaryAsync(t => t.Code, t => t.Id, StringComparer.Ordinal, ct);
        var skillIds = await db.Skills.AsNoTracking()
            .ToDictionaryAsync(s => s.Code, s => s.Id, StringComparer.Ordinal, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var row in table.Rows)
        {
            var reader = new CsvRowReader(table, row, errors);
            var procedureNo = reader.RequiredText("ProcedureNo", 50);
            if (reader.Failed || !CheckUnique(reader, seen, procedureNo, "手順書番号"))
            {
                continue;
            }

            var isNew = !byNo.TryGetValue(procedureNo, out var procedure);
            procedure ??= new MaintenanceProcedure { ProcedureNo = procedureNo };

            var title = reader.RequiredText("Title", 200);
            var equipmentId = reader.Reference("TargetEquipmentAssetNo", procedure.TargetEquipmentId, equipmentIds, "設備");
            var toolId = reader.Reference("TargetToolCode", procedure.TargetToolId, toolIds, "治工具");
            var skillId = reader.Reference("RequiredSkillCode", procedure.RequiredSkillId, skillIds, "スキル・資格");
            var steps = reader.RequiredText("Steps", 4000);
            var isActive = reader.Bool("IsActive", procedure.IsActive);
            if (reader.Failed)
            {
                continue;
            }

            procedure.Title = title;
            procedure.TargetEquipmentId = equipmentId;
            procedure.TargetToolId = toolId;
            procedure.RequiredSkillId = skillId;
            procedure.Steps = steps;
            procedure.IsActive = isActive;

            if (isNew)
            {
                db.MaintenanceProcedures.Add(procedure);
                byNo[procedureNo] = procedure;
                counter.Created++;
            }
            else
            {
                procedure.Version++; // 取込による見直しも版数を上げる（E-20-30-06）
                counter.Updated++;
            }
        }
    }

    private async Task ImportRoutingAsync(
        CsvTable table, List<CsvImportError> errors, ImportCounter counter, CancellationToken ct)
    {
        var productIds = await ProductIdsAsync(ct);
        var processIds = await db.Processes.AsNoTracking()
            .ToDictionaryAsync(p => p.Code, p => p.Id, StringComparer.Ordinal, ct);
        var skillIds = await db.Skills.AsNoTracking()
            .ToDictionaryAsync(s => s.Code, s => s.Id, StringComparer.Ordinal, ct);
        var equipmentIds = await db.Equipments.AsNoTracking()
            .ToDictionaryAsync(e => e.AssetNo, e => e.Id, StringComparer.Ordinal, ct);
        var toolIds = await db.Tools.AsNoTracking()
            .ToDictionaryAsync(t => t.Code, t => t.Id, StringComparer.Ordinal, ct);
        var checklistIds = await db.Checklists.AsNoTracking()
            .ToDictionaryAsync(c => c.Code, c => c.Id, StringComparer.Ordinal, ct);
        // 無効な手順書は候補に入れない（単票APIと共通の条件）
        var workProcedureIds = await ProductStructurePolicy.AssignableWorkProcedures(db.WorkProcedures.AsNoTracking())
            .ToDictionaryAsync(p => p.ProcedureNo, p => p.Id, StringComparer.Ordinal, ct);
        // 工順の作業区は最下段のみ（単票APIと共通の条件。Spec.md 5.7）。
        // 候補をここで絞ることで、上位の段を書いた行は「登録されていません」として弾かれる
        var workCenterIds = await ProductStructurePolicy.AssignableWorkCenters(db.WorkCenters.AsNoTracking())
            .ToDictionaryAsync(w => w.Code, w => w.Id, StringComparer.Ordinal, ct);
        // 無効な工程管理項目は候補に入れない（単票APIと共通の条件）
        var controlItemIds = await ProductStructurePolicy.AssignableControlItems(db.ControlItems.AsNoTracking())
            .ToDictionaryAsync(i => i.Code, i => i.Id, StringComparer.Ordinal, ct);
        var existing = await db.Routings.ToListAsync(ct);

        foreach (var group in GroupRows(table, "ProductCode", errors))
        {
            var productReader = new CsvRowReader(table, group.First(), errors);
            var productCode = productReader.RequiredText("ProductCode");
            if (!productIds.TryGetValue(productCode, out var productId))
            {
                productReader.Fail(ApiText.T("品目 '{0}' は登録されていません。先に品目マスタを取り込んでください。", productCode));
                continue;
            }

            var steps = new List<Routing>();
            var sequences = new HashSet<int>();
            var failed = false;
            foreach (var row in group)
            {
                var reader = new CsvRowReader(table, row, errors);
                var sequence = reader.IntOrNull("Sequence", null, 1);
                var processId = reader.Reference("ProcessCode", null, processIds, "工程");
                var work = reader.Number("StandardWorkMinutes", 0m, 0);
                var setup = reader.Number("StandardSetupMinutes", 0m, 0);
                var skillId = reader.Reference("RequiredSkillCode", null, skillIds, "スキル・資格");
                var equipmentId = reader.Reference("EquipmentAssetNo", null, equipmentIds, "設備");
                var candidateIds = ParseCodeList(reader, table, row, "EquipmentAssetNos", equipmentIds, ApiText.T("候補設備"));
                var linkedControlItemIds = ParseCodeList(
                    reader, table, row, "ControlItemCodes", controlItemIds, ApiText.T("工程管理項目"));
                var toolId = reader.Reference("ToolCode", null, toolIds, "治工具");
                var checklistId = reader.Reference("ChecklistCode", null, checklistIds, "チェックリスト");
                var workCenterId = reader.Reference("WorkCenterCode", null, workCenterIds, "作業区");
                var controlItems = reader.Text("ControlItems", null, 1000);
                var workProcedureId = reader.Reference("WorkProcedureNo", null, workProcedureIds, "作業手順書");
                if (sequence is null && !reader.Failed)
                {
                    reader.Fail(ApiText.T("Sequence（工程順序）は1以上の整数で指定してください。"));
                }
                if (processId is null && !reader.Failed)
                {
                    reader.Fail(ApiText.T("ProcessCode（工程コード）は必須です。"));
                }
                if (sequence is not null && !sequences.Add(sequence.Value))
                {
                    reader.Fail(ApiText.T("品目 '{0}' の工程順序 {1} が重複しています。", productCode, sequence));
                }
                if (reader.Failed)
                {
                    failed = true;
                    continue;
                }
                steps.Add(new Routing
                {
                    ProductId = productId,
                    Sequence = sequence!.Value,
                    ProcessId = processId!.Value,
                    StandardWorkMinutes = work,
                    StandardSetupMinutes = setup,
                    RequiredSkillId = skillId,
                    EquipmentId = equipmentId,
                    EquipmentCandidates =
                    [
                        .. ProductStructurePolicy.CandidateEquipmentIds(candidateIds, equipmentId)
                            .Select(x => new RoutingEquipment { EquipmentId = x }),
                    ],
                    ToolId = toolId,
                    WorkCenterId = workCenterId,
                    ChecklistId = checklistId,
                    ControlItems = controlItems,
                    ControlItemLinks =
                    [
                        .. linkedControlItemIds.Distinct().Select(x => new RoutingControlItem { ControlItemId = x }),
                    ],
                    WorkProcedureId = workProcedureId,
                });
            }
            if (failed)
            {
                continue;
            }

            var current = existing.Where(r => r.ProductId == productId).ToList();
            db.Routings.RemoveRange(current);
            db.Routings.AddRange(steps);
            if (current.Count > 0)
            {
                counter.Updated++;
            }
            else
            {
                counter.Created++;
            }
        }
    }

    // ---- ユーザー（システム管理者のみ）----

    /// <summary>
    /// 工順CSVのセミコロン区切りのコード列（候補設備の資産番号・工程管理項目コード）を解決する。
    /// 候補に無いコード（未登録・無効）はその行の誤りにする
    /// </summary>
    private static List<int> ParseCodeList(
        CsvRowReader reader, CsvTable table, CsvRecord row, string column,
        IReadOnlyDictionary<string, int> idsByCode, string label)
    {
        if (!table.HasColumn(column))
        {
            return [];
        }
        var raw = table.Value(row, column);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }
        var result = new List<int>();
        foreach (var code in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (idsByCode.TryGetValue(code, out var id))
            {
                result.Add(id);
            }
            else
            {
                reader.Fail(ApiText.T("{0} '{1}' は登録されていません（{2}）。", label, code, column));
            }
        }
        return result;
    }

    /// <summary>
    /// 停止原因の対応表。キーは（設備の資産番号, アラーム番号）で、資産番号が空なら全設備共通。
    /// 共通の行どうしの重複は一意索引では止まらないので、既存の行を全部読んでキーで突き合わせる（単票APIと同じ判定）
    /// </summary>
    private async Task ImportEquipmentAlarmCodesAsync(
        CsvTable table, List<CsvImportError> errors, ImportCounter counter, CancellationToken ct)
    {
        var equipmentIds = await db.Equipments.AsNoTracking()
            .ToDictionaryAsync(e => e.AssetNo, e => e.Id, StringComparer.Ordinal, ct);
        var existing = await db.EquipmentAlarmCodes.Include(a => a.Equipment).ToListAsync(ct);
        var byKey = existing.ToDictionary(a => AlarmKey(a.Equipment?.AssetNo, a.AlarmCode), StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var row in table.Rows)
        {
            var reader = new CsvRowReader(table, row, errors);
            var assetNo = reader.Text("EquipmentAssetNo", null, 50);
            var alarmCode = reader.RequiredText("AlarmCode", 50);
            if (reader.Failed)
            {
                continue;
            }
            var key = AlarmKey(assetNo, alarmCode);
            if (!CheckUnique(reader, seen, assetNo is null ? alarmCode : $"{assetNo} / {alarmCode}", "アラーム番号"))
            {
                continue;
            }
            int? equipmentId = null;
            if (assetNo is not null)
            {
                if (!equipmentIds.TryGetValue(assetNo, out var id))
                {
                    reader.Fail(ApiText.T("設備 '{0}' は登録されていません。先に設備マスタを取り込んでください。", assetNo));
                    continue;
                }
                equipmentId = id;
            }

            var isNew = !byKey.TryGetValue(key, out var alarm);
            alarm ??= new EquipmentAlarmCode { EquipmentId = equipmentId, AlarmCode = alarmCode };
            var stopCause = reader.RequiredText("StopCause", 500);
            var isActive = reader.Bool("IsActive", alarm.IsActive);
            if (reader.Failed)
            {
                continue;
            }

            alarm.StopCause = stopCause;
            alarm.IsActive = isActive;
            if (isNew)
            {
                db.EquipmentAlarmCodes.Add(alarm);
                byKey[key] = alarm;
                counter.Created++;
            }
            else
            {
                counter.Updated++;
            }
        }
    }

    private static string AlarmKey(string? assetNo, string alarmCode) => $"{assetNo}\u001f{alarmCode}"; // 区切りはコードに現れない制御文字

    private async Task ImportInspectionDevicesAsync(
        CsvTable table, List<CsvImportError> errors, ImportCounter counter, CancellationToken ct)
    {
        var byCode = await db.InspectionDevices.ToDictionaryAsync(d => d.Code, StringComparer.Ordinal, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var row in table.Rows)
        {
            var reader = new CsvRowReader(table, row, errors);
            var code = reader.RequiredText("Code", 30);
            if (reader.Failed || !CheckUnique(reader, seen, code, "検査機コード"))
            {
                continue;
            }

            var isNew = !byCode.TryGetValue(code, out var device);
            device ??= new InspectionDevice { Code = code };

            var name = reader.RequiredText("Name", 200);
            var serialNo = reader.Text("SerialNo", device.SerialNo, 100);
            var location = reader.Text("Location", device.Location, 200);
            var calibratedOn = reader.DateOrNull("CalibratedOn", device.CalibratedOn);
            var dueOn = reader.DateOrNull("CalibrationDueOn", device.CalibrationDueOn);
            var cycle = reader.IntOrNull("CalibrationCycleDays", device.CalibrationCycleDays, 1);
            var note = reader.Text("Note", device.Note, 500);
            var isActive = reader.Bool("IsActive", device.IsActive);
            if (reader.Failed)
            {
                continue;
            }

            device.Name = name;
            device.SerialNo = serialNo;
            device.Location = location;
            device.CalibratedOn = calibratedOn;
            device.CalibrationDueOn = dueOn;
            device.CalibrationCycleDays = cycle;
            device.Note = note;
            device.IsActive = isActive;

            if (isNew)
            {
                db.InspectionDevices.Add(device);
                byCode[code] = device;
                counter.Created++;
            }
            else
            {
                counter.Updated++;
            }
        }
    }

    private async Task ImportShiftsAsync(
        CsvTable table, List<CsvImportError> errors, ImportCounter counter, CancellationToken ct)
    {
        var byCode = await db.Shifts.ToDictionaryAsync(s => s.Code, StringComparer.Ordinal, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // 所属者がいる直を無効化できないのは単票APIと同じ。行ごとに引けるよう先にまとめて数える
        // （ユーザーは別種別のCSVなので、この取込の途中で所属が変わることはない）
        var assignedUsers = await db.Users.AsNoTracking()
            .Where(u => u.IsActive && u.ShiftId != null)
            .GroupBy(u => u.ShiftId!.Value)
            .Select(g => new { ShiftId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.ShiftId, x => x.Count, ct);

        foreach (var row in table.Rows)
        {
            var reader = new CsvRowReader(table, row, errors);
            var code = reader.RequiredText("Code", 20);
            if (reader.Failed || !CheckUnique(reader, seen, code, "シフトコード"))
            {
                continue;
            }

            var isNew = !byCode.TryGetValue(code, out var shift);
            shift ??= new Shift { Code = code };

            var name = reader.RequiredText("Name", 100);
            var start = ParseTime(reader, "StartTime", isNew ? null : shift.StartTime);
            var end = ParseTime(reader, "EndTime", isNew ? null : shift.EndTime);
            var isActive = reader.Bool("IsActive", shift.IsActive);
            if (reader.Failed || start is not { } startTime || end is not { } endTime)
            {
                if (!reader.Failed)
                {
                    reader.Fail(ApiText.T("StartTime（開始時刻）とEndTime（終了時刻）は HH:mm で指定してください。"));
                }
                continue;
            }
            // 時間帯の重なりは単票APIと同じ条件で弾く（重なると実績の直が一意に決まらない）
            var others = byCode.Values.Where(s => s.IsActive && !ReferenceEquals(s, shift)).ToList();
            if (isActive && ShiftSchedulePolicy.Check(startTime, endTime, others) is { } scheduleError)
            {
                reader.Fail(scheduleError);
                continue;
            }
            if (!isNew && shift.IsActive && !isActive
                && MasterDeactivationPolicy.CheckShift(
                    code, assignedUsers.GetValueOrDefault(shift.Id)) is { } inUse)
            {
                reader.Fail(inUse);
                continue;
            }

            // 製造日の境界またぎは単票APIと同じく拒否せず警告で伝える（Spec.md 5.7）。
            // CSVだけ黙って通すと、取込で入れた直に限って登録時に気づけない
            if (isActive && ShiftSchedulePolicy.CheckBusinessDateBoundary(
                    startTime, endTime, businessDate.BoundaryHour) is { } boundaryWarning)
            {
                counter.Warnings.Add(new CsvImportError(
                    reader.Line, ApiText.T("直 '{0}'：{1}", code, boundaryWarning)));
            }

            shift.Name = name;
            shift.StartTime = startTime;
            shift.EndTime = endTime;
            shift.IsActive = isActive;

            if (isNew)
            {
                db.Shifts.Add(shift);
                byCode[code] = shift;
                counter.Created++;
            }
            else
            {
                counter.Updated++;
            }
        }
    }

    /// <summary>HH:mm の時刻列を読む（空欄なら既定値。TimeOnlyを読む列はここだけ）</summary>
    private static TimeOnly? ParseTime(CsvRowReader reader, string column, TimeOnly? fallback)
    {
        var text = reader.Text(column, null, 10);
        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }
        if (TimeOnly.TryParse(text, out var parsed))
        {
            return parsed;
        }
        reader.Fail(ApiText.T("{0} は HH:mm 形式で指定してください（'{1}'）。", column, text));
        return null;
    }

    private async Task ImportUsersAsync(
        CsvTable table, List<CsvImportError> errors, ImportCounter counter, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 作業場所は段を問わない（Spec.md 5.7）
        var workCenters = await db.WorkCenters.AsNoTracking()
            .ToDictionaryAsync(w => w.Code, StringComparer.Ordinal, ct);
        // 無効な直は所属先にしない（単票APIと同じ条件）
        var shiftIds = await db.Shifts.AsNoTracking().Where(s => s.IsActive)
            .ToDictionaryAsync(s => s.Code, s => s.Id, StringComparer.Ordinal, ct);

        foreach (var row in table.Rows)
        {
            var reader = new CsvRowReader(table, row, errors);
            var userName = reader.RequiredText("UserName", 100);
            if (reader.Failed || !CheckUnique(reader, seen, userName, "ユーザー名"))
            {
                continue;
            }

            var user = await userManager.FindByNameAsync(userName);
            var isNew = user is null;
            var displayName = reader.RequiredText("DisplayName", 100);
            var isActive = reader.Bool("IsActive", user?.IsActive ?? true);
            var password = reader.Text("InitialPassword", null);
            var workCenter = ResolveWorkCenter(
                reader, table, "WorkCenterCode", user?.WorkCenterId, workCenters, out var workCenterKept);
            // 列が無ければ現状維持、空欄なら解除（作業場所と同じ扱い）
            var departmentKept = !table.HasColumn("Department");
            var department = departmentKept ? user?.Department : reader.Text("Department", null, 100);
            var shiftKept = !table.HasColumn("ShiftCode");
            var shiftId = shiftKept
                ? user?.ShiftId
                : reader.Reference("ShiftCode", null, shiftIds, "直");
            // Roles列が無ければ現状維持、空欄なら全ロール解除
            var roles = table.HasColumn("Roles") ? ParseRoles(reader, table.Value(row, "Roles")) : null;
            if (reader.Failed)
            {
                continue;
            }
            if (!workCenterKept && WorkCenterHierarchyPolicy.CheckLocationPlacement(workCenter) is { } wcReason)
            {
                reader.Fail(wcReason);
                continue;
            }

            if (isNew)
            {
                if (password is null)
                {
                    reader.Fail(ApiText.T("新規ユーザー '{0}' には InitialPassword（初期パスワード）が必要です。", userName));
                    continue;
                }
                user = new AppUser
                {
                    UserName = userName,
                    DisplayName = displayName,
                    IsActive = isActive,
                    WorkCenterId = workCenterKept ? null : workCenter?.Id,
                    Department = department,
                    ShiftId = shiftId,
                    // 管理者が発行した初期パスワードは初回ログイン時に変更を強制する
                    MustChangePassword = true,
                };
                var created = await userManager.CreateAsync(user, password);
                if (!ReportIdentityErrors(reader, created, userName))
                {
                    continue;
                }
                if (roles is not null && roles.Count > 0)
                {
                    await userManager.AddToRolesAsync(user, roles);
                }
                counter.Created++;
                continue;
            }

            var deactivated = user!.IsActive && !isActive;
            user.DisplayName = displayName;
            user.IsActive = isActive;
            if (!workCenterKept)
            {
                user.WorkCenterId = workCenter?.Id;
            }
            if (!departmentKept)
            {
                user.Department = department;
            }
            if (!shiftKept)
            {
                user.ShiftId = shiftId;
            }
            await userManager.UpdateAsync(user);

            var rolesChanged = false;
            if (roles is not null)
            {
                var currentRoles = await userManager.GetRolesAsync(user);
                rolesChanged = !currentRoles.ToHashSet().SetEquals(roles);
                await userManager.RemoveFromRolesAsync(user, currentRoles.Except(roles));
                await userManager.AddToRolesAsync(user, roles.Except(currentRoles));
            }
            // 単票APIと同じく、無効化・ロール変更は発行済みのアクセストークンにも即時に効かせる（Spec.md 7.4。
            // パスワードの指定は ResetPasswordAsync がスタンプを更新する）
            if (deactivated || rolesChanged)
            {
                await userManager.UpdateSecurityStampAsync(user);
            }
            if (password is not null)
            {
                // CSVでパスワードを指定した場合はリセット扱い（次回ログイン時に変更を強制）
                var token = await userManager.GeneratePasswordResetTokenAsync(user);
                var reset = await userManager.ResetPasswordAsync(user, token, password);
                if (!ReportIdentityErrors(reader, reset, userName))
                {
                    continue;
                }
                user.MustChangePassword = true;
                await userManager.UpdateAsync(user);
            }
            if (deactivated || password is not null)
            {
                // 無効化・パスワード変更時は既存セッションを失効させる（Spec.md 7.4）
                await refreshTokenService.RevokeAllForUserAsync(user.Id, ct);
            }
            counter.Updated++;
        }

        // 「Aを降格してからBを昇格する」順序を誤って弾かないよう、全行を適用したあとに確認する。
        // エラーを立てれば取込全体がロールバックされる
        if (errors.Count == 0 && !await LastAdminPolicy.HasActiveAdminAsync(userManager))
        {
            errors.Add(new CsvImportError(0, LastAdminPolicy.NoAdminRemains));
        }
    }

    private async Task ImportUserSkillsAsync(
        CsvTable table, List<CsvImportError> errors, ImportCounter counter, CancellationToken ct)
    {
        var userIds = await db.Users.AsNoTracking()
            .Where(u => u.UserName != null)
            .ToDictionaryAsync(u => u.UserName!, u => u.Id, StringComparer.OrdinalIgnoreCase, ct);
        var skillIds = await db.Skills.AsNoTracking()
            .ToDictionaryAsync(s => s.Code, s => s.Id, StringComparer.Ordinal, ct);
        var existing = await db.UserSkills.ToListAsync(ct);

        foreach (var group in GroupRows(table, "UserName", errors))
        {
            var userReader = new CsvRowReader(table, group.First(), errors);
            var userName = userReader.RequiredText("UserName");
            if (!userIds.TryGetValue(userName, out var userId))
            {
                userReader.Fail(ApiText.T("ユーザー '{0}' は登録されていません。先にユーザーを取り込んでください。", userName));
                continue;
            }

            var assignments = new List<UserSkill>();
            var skills = new HashSet<int>();
            var failed = false;
            foreach (var row in group)
            {
                var reader = new CsvRowReader(table, row, errors);
                var skillCode = reader.RequiredText("SkillCode");
                var skillId = reader.Reference("SkillCode", null, skillIds, "スキル・資格");
                var acquiredOn = reader.DateOrNull("AcquiredOn", null);
                var expiresOn = reader.DateOrNull("ExpiresOn", null);
                if (skillId is not null && !skills.Add(skillId.Value))
                {
                    reader.Fail(ApiText.T("ユーザー '{0}' にスキル '{1}' が重複しています。", userName, skillCode));
                }
                if (reader.Failed)
                {
                    failed = true;
                    continue;
                }
                assignments.Add(new UserSkill
                {
                    UserId = userId,
                    SkillId = skillId!.Value,
                    AcquiredOn = acquiredOn,
                    ExpiresOn = expiresOn,
                });
            }
            if (failed)
            {
                continue;
            }

            var current = existing.Where(s => s.UserId == userId).ToList();
            db.UserSkills.RemoveRange(current);
            db.UserSkills.AddRange(assignments);
            if (current.Count > 0)
            {
                counter.Updated++;
            }
            else
            {
                counter.Created++;
            }
        }
    }

    // ---- 生産計画（Spec.md 3.8・5.2 ProductionPlan。A-30-10-01） ----

    /// <summary>
    /// 製造日・品目・工程・作業区をキーに、同じキーの計画は計画数量を上書きし、無ければ追加する。
    /// 作業区の空欄も1つのキーとして扱い、作業区なしの計画を二重に作らない。
    /// 数量とキーの判定は単票APIと同じ <see cref="ProductionPlanPolicy"/> を使う
    /// </summary>
    private async Task ImportProductionPlansAsync(
        CsvTable table, List<CsvImportError> errors, ImportCounter counter, CancellationToken ct)
    {
        var productIds = await ProductIdsAsync(ct);
        var processIds = await db.Processes.AsNoTracking()
            .ToDictionaryAsync(p => p.Code, p => p.Id, StringComparer.Ordinal, ct);
        var workCenters = await db.WorkCenters.AsNoTracking().ToListAsync(ct);
        var workCenterIds = workCenters.ToDictionary(w => w.Code, w => w.Id, StringComparer.Ordinal);
        var hasNote = table.HasColumn("Note");
        var seen = new HashSet<ProductionPlanPolicy.PlanKey>();
        var staged = new List<(CsvRecord Row, string ProductCode, string ProcessCode,
            ProductionPlanPolicy.PlanKey Key, decimal Quantity, string? Note)>();

        // 1周目：行を読んでキーを決める
        foreach (var row in table.Rows)
        {
            var reader = new CsvRowReader(table, row, errors);
            reader.RequiredText("BusinessDate");
            var businessDate = reader.DateOrNull("BusinessDate", null);
            var productCode = reader.RequiredText("ProductCode", 50);
            var productId = reader.Reference("ProductCode", null, productIds, "品目");
            var processCode = reader.RequiredText("ProcessCode", 50);
            var processId = reader.Reference("ProcessCode", null, processIds, "工程");
            var workCenterId = reader.Reference("WorkCenterCode", null, workCenterIds, "作業区");
            reader.RequiredText("PlannedQuantity");
            var quantity = reader.NumberOrNull("PlannedQuantity", null);
            var note = reader.Text("Note", null, 500);
            if (reader.Failed || businessDate is not { } date || productId is not { } pid
                || processId is not { } prid || quantity is not { } qty)
            {
                continue;
            }
            if (ProductionPlanPolicy.CheckQuantity(qty) is { } quantityError)
            {
                reader.Fail(quantityError);
                continue;
            }

            var key = new ProductionPlanPolicy.PlanKey(date, pid, prid, workCenterId);
            if (!seen.Add(key))
            {
                reader.Fail(ApiText.T("製造日 {0:yyyy-MM-dd} の品目 '{1}'・工程 '{2}'・作業区 '{3}' の計画が複数行にあります。",
                    date, productCode, processCode, table.Value(row, "WorkCenterCode") ?? "-"));
                continue;
            }
            staged.Add((row, productCode!, processCode!, key, qty, note));
        }
        if (staged.Count == 0)
        {
            return;
        }

        // 2周目：既存の計画（ファイルに出てくる製造日の範囲だけ）と突き合わせて上書き・追加する
        var from = staged.Min(s => s.Key.BusinessDate);
        var to = staged.Max(s => s.Key.BusinessDate);
        var byKey = (await db.ProductionPlans
                .Where(p => p.BusinessDate >= from && p.BusinessDate <= to)
                .ToListAsync(ct))
            .GroupBy(ProductionPlanPolicy.KeyOf)
            .ToDictionary(g => g.Key, g => g.First());

        // 取り込んだ後に同じ製造日・品目・工程で並ぶ作業区（既存＋ファイル。上書きではキーは変わらない）の範囲が
        // 重なれば、その行を拒否する（単票APIと同じ規則。予実で二重に数えないため）
        var afterImport = byKey.Keys.Concat(staged.Select(s => s.Key)).Distinct()
            .GroupBy(k => (k.BusinessDate, k.ProductId, k.ProcessId))
            .ToDictionary(g => g.Key, g => g.Select(k => k.WorkCenterId).ToList());
        var codeById = workCenters.ToDictionary(w => w.Id, w => w.Code);
        foreach (var s in staged)
        {
            var others = afterImport[(s.Key.BusinessDate, s.Key.ProductId, s.Key.ProcessId)]
                .Where(other => other != s.Key.WorkCenterId);
            foreach (var other in others.Where(other => ProductionPlanPolicy.Overlaps(s.Key.WorkCenterId, other, workCenters)))
            {
                new CsvRowReader(table, s.Row, errors).Fail(ProductionPlanPolicy.Overlapped(
                    s.Key.BusinessDate, s.ProductCode, s.ProcessCode,
                    s.Key.WorkCenterId is { } id ? codeById[id] : null,
                    other is { } otherId ? codeById[otherId] : null));
                break;
            }
        }
        if (errors.Count > 0)
        {
            return;
        }

        foreach (var (_, _, _, key, quantity, note) in staged)
        {
            if (byKey.TryGetValue(key, out var plan))
            {
                var newNote = hasNote ? note : plan.Note;
                // 取り込み直しただけの行は更新日時を動かさない（出力→取込の往復で差分を出さない）
                if (plan.PlannedQuantity != quantity || plan.Note != newNote)
                {
                    plan.PlannedQuantity = quantity;
                    plan.Note = newNote;
                    plan.UpdatedAt = DateTimeOffset.UtcNow;
                }
                counter.Updated++;
                continue;
            }

            db.ProductionPlans.Add(new ProductionPlan
            {
                BusinessDate = key.BusinessDate,
                ProductId = key.ProductId,
                ProcessId = key.ProcessId,
                WorkCenterId = key.WorkCenterId,
                PlannedQuantity = quantity,
                Note = note,
            });
            counter.Created++;
        }
    }

    // ---- 共通ヘルパー ----

    private async Task<Dictionary<string, int>> ProductIdsAsync(CancellationToken ct) =>
        await db.Products.AsNoTracking().ToDictionaryAsync(p => p.Code, p => p.Id, StringComparer.Ordinal, ct);

    /// <summary>同一キーの行をファイル出現順にまとめる（キーが空欄の行はエラー）</summary>
    private static List<List<CsvRecord>> GroupRows(CsvTable table, string keyColumn, List<CsvImportError> errors)
    {
        var groups = new List<List<CsvRecord>>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in table.Rows)
        {
            var key = table.Value(row, keyColumn);
            if (key is null)
            {
                errors.Add(new CsvImportError(row.Line, ApiText.T("{0} は必須です。", keyColumn)));
                continue;
            }
            if (!index.TryGetValue(key, out var position))
            {
                position = groups.Count;
                index[key] = position;
                groups.Add([]);
            }
            groups[position].Add(row);
        }
        return groups;
    }

    private static bool CheckUnique(CsvRowReader reader, HashSet<string> seen, string key, string label)
    {
        if (seen.Add(key))
        {
            return true;
        }
        reader.Fail(ApiText.T("{0} '{1}' が複数行にあります。", ApiText.T(label), key));
        return false;
    }

    private static List<string> ParseRoles(CsvRowReader reader, string? value)
    {
        if (value is null)
        {
            return [];
        }
        var roles = value.Split([';', ',', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(r => MesRoles.All.FirstOrDefault(known => string.Equals(known, r, StringComparison.OrdinalIgnoreCase)) ?? r)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var unknown = roles.Except(MesRoles.All, StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
        {
            reader.Fail(ApiText.T("不明なロールが含まれています：{0}（指定可能：{1}）",
                string.Join(", ", unknown), string.Join(" / ", MesRoles.All)));
        }
        return roles;
    }

    private static bool ReportIdentityErrors(
        CsvRowReader reader, Microsoft.AspNetCore.Identity.IdentityResult result, string userName)
    {
        if (result.Succeeded)
        {
            return true;
        }
        foreach (var error in result.Errors)
        {
            reader.Fail(ApiText.T("ユーザー '{0}'：{1}", userName, error.Description));
        }
        return false;
    }
}
