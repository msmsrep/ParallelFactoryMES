using MesApp.Api.Localization;
using MesApp.Api.Policies;
using MesApp.Core.Abstractions;
using MesApp.Core.Constants;
using MesApp.Core.Contracts.Onboarding;
using MesApp.Core.Entities;
using MesApp.Core.Onboarding;
using MesApp.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace MesApp.Api.Services;

/// <summary>
/// 導入ナビの選択の保存と、進み具合の判定（Spec.md 3.8。docs-dev/OnboardingTasks.md ONB-01）。
/// <para>
/// 進み具合は保存せず、登録データから毎回判定する（CSV・連携API・フォルダ連携で入れても反映されるように）。
/// 「完了」は最初の1件を通せる最低限がそろったこと。足りないものが残っていても「確認」で名前を挙げるだけにする。
/// </para>
/// <para>
/// 業務で止まる条件（消費工程のずれ・スキル）は、工程展開・着手と同じ Policy で判定する。ここに書き写さない。
/// </para>
/// </summary>
public sealed class OnboardingService(
    MesAppDbContext db, IBusinessDateService businessDate, WorkOrderApprovalSettings approvalSettings, IAuditLogger auditLogger)
{
    /// <summary>「確認」1つにつき返す件数。品目が多い工場で応答が膨らまないようにする（残りは総数で分かる）</summary>
    public const int MaxCheckItems = 10;

    // ---- 選択 ----

    public async Task<OnboardingSelectionResponse> GetSelectionAsync(CancellationToken ct)
    {
        var features = OnboardingCatalog.Normalize(
            await db.OnboardingSelections.AsNoTracking().Select(s => s.FeatureKey).ToListAsync(ct));
        return new OnboardingSelectionResponse(features.Count > 0, features);
    }

    /// <summary>選択を保存する。保存できないときは理由を返す</summary>
    public async Task<string?> SaveSelectionAsync(IReadOnlyCollection<string> requested, CancellationToken ct)
    {
        var unknown = requested.Where(k => !OnboardingCatalog.IsFeature(k)).Distinct().ToList();
        if (unknown.Count > 0)
        {
            return ApiText.T("存在しない機能です：{0}", string.Join(", ", unknown));
        }
        if (!requested.Contains(OnboardingCatalog.Base))
        {
            return ApiText.T("「{0}」は必ず選んでください。",
                OnboardingCatalog.Text(OnboardingCatalog.Features.First(f => f.Key == OnboardingCatalog.Base).Title));
        }

        var after = OnboardingCatalog.Normalize(requested);
        var rows = await db.OnboardingSelections.ToListAsync(ct);
        var existing = rows.Select(r => r.FeatureKey).ToHashSet(StringComparer.Ordinal);
        var before = OnboardingCatalog.Normalize(existing);

        // 選んだままの機能の行は残す（SelectedAt で「後から足した機能」を見分けるため）
        db.OnboardingSelections.RemoveRange(rows.Where(r => !after.Contains(r.FeatureKey)));
        var now = DateTimeOffset.UtcNow;
        db.OnboardingSelections.AddRange(after.Where(k => !existing.Contains(k))
            .Select(k => new OnboardingSelection { FeatureKey = k, SelectedAt = now }));
        await db.SaveChangesAsync(ct);
        await auditLogger.LogAsync("Onboarding", "Update", nameof(OnboardingSelection),
            detail: new { before, after, reason = (string?)null }, ct: ct);
        return null;
    }

    // ---- 進み具合 ----

    /// <summary>選んだ機能の手順の進み具合。未選択なら必須の機能（base）の手順を返す</summary>
    public async Task<OnboardingProgressResponse> GetProgressAsync(CancellationToken ct)
    {
        var rows = (await db.OnboardingSelections.AsNoTracking().ToListAsync(ct))
            .Where(r => OnboardingCatalog.IsFeature(r.FeatureKey)).ToList();
        var stockAddedAt = await StockManagementAddedLaterAsync(rows, ct);

        var steps = new List<OnboardingStepProgress>();
        foreach (var step in OnboardingCatalog.StepsFor(
                     rows.Count > 0 ? [.. rows.Select(r => r.FeatureKey)] : [OnboardingCatalog.Base]))
        {
            if (step.OnlyWhenAddedLater && stockAddedAt is null)
            {
                continue;
            }
            if (step.IsGuidance)
            {
                steps.Add(new OnboardingStepProgress(step.Key, OnboardingStepStatus.Guidance, []));
                continue;
            }
            var completed = await IsCompletedAsync(step.Key, stockAddedAt, ct);
            var checks = new List<OnboardingCheckResult>();
            foreach (var check in step.Checks ?? [])
            {
                // 最初の1件が止まっている段階を挙げるもの。通った後は日々の仕掛りが並ぶだけになるので出さない
                if (completed && step.Phase == OnboardingStepPhase.FirstRun)
                {
                    break;
                }
                if (await CheckAsync(check.Key, ct) is { Total: > 0 } result)
                {
                    checks.Add(result);
                }
            }
            steps.Add(new OnboardingStepProgress(step.Key,
                completed ? OnboardingStepStatus.Completed : OnboardingStepStatus.Incomplete, checks));
        }
        return new OnboardingProgressResponse(rows.Count > 0, steps);
    }

    /// <summary>
    /// 実績だけで始めた後に、在庫を扱う機能（materials・shipping）を足したときの、足した日時。当てはまらなければ null。
    /// 足す前に積まれた在庫は誰も見ていなかったので、使い始める前に現物と合わせてもらう
    /// </summary>
    private async Task<DateTimeOffset?> StockManagementAddedLaterAsync(
        IReadOnlyCollection<OnboardingSelection> rows, CancellationToken ct)
    {
        var stockRows = rows.Where(r => r.FeatureKey is OnboardingCatalog.Materials or OnboardingCatalog.Shipping).ToList();
        if (stockRows.Count == 0 || rows.FirstOrDefault(r => r.FeatureKey == OnboardingCatalog.Base) is not { } baseRow)
        {
            return null;
        }
        var addedAt = stockRows.Min(r => r.SelectedAt);
        if (addedAt <= baseRow.SelectedAt)
        {
            return null;
        }
        // 日時の比較・並べ替えは SQLite でできないため、最初の1件を ID の順に取って比べる
        var firstMovement = await db.InventoryTransactions.AsNoTracking()
            .OrderBy(t => t.Id).Select(t => (DateTimeOffset?)t.Timestamp).FirstOrDefaultAsync(ct);
        return firstMovement < addedAt ? addedAt : null;
    }

    private IQueryable<Product> ProducedProducts =>
        db.Products.AsNoTracking().Where(p => p.IsActive
            && (p.Type == ProductType.Product || p.Type == ProductType.SemiFinished));

    private IQueryable<ManufacturingOrder> Orders =>
        db.ManufacturingOrders.AsNoTracking().Where(o => o.Status != ManufacturingOrderStatus.Canceled);

    /// <summary>手順が完了しているか。無効なマスタは数えない</summary>
    private async Task<bool> IsCompletedAsync(string stepKey, DateTimeOffset? stockAddedAt, CancellationToken ct) =>
        stepKey switch
        {
            "processes" => await db.Processes.AnyAsync(p => p.IsActive, ct),
            "products" => await ProducedProducts.AnyAsync(ct),
            "routing" => await ProducedProducts.AnyAsync(p => db.Routings.Any(r => r.ProductId == p.Id), ct),
            "materials" => await db.Products.AnyAsync(p => p.IsActive && p.Type == ProductType.Material, ct),
            "bom" => await ProducedProducts.AnyAsync(p => db.BomItems.Any(b => b.ParentProductId == p.Id), ct),
            "locations" => await db.Locations.AnyAsync(l => l.IsActive, ct),
            // 搬送元と搬送先に分かれていること
            "location-areas" => await db.Locations.Where(l => l.IsActive)
                .Select(l => l.AreaType).Distinct().CountAsync(ct) >= 2,
            "users" => await db.Users.AnyAsync(u => u.IsActive, ct),
            "equipments" => await db.Equipments.AnyAsync(e => e.IsActive, ct),
            "inspection-items" => await db.InspectionItems.AnyAsync(i => i.IsActive, ct),
            "defect-reasons" => await db.DefectReasons.AnyAsync(r => r.IsActive, ct),
            "tools" => await db.Tools.AnyAsync(t => t.IsActive, ct),
            "maintenance-plans" => await db.MaintenancePlans.AnyAsync(p => p.Status != MaintenancePlanStatus.Canceled, ct),
            "standard-times" => await ProducedProducts.AnyAsync(
                p => db.Routings.Any(r => r.ProductId == p.Id && r.StandardWorkMinutes > 0), ct),
            "shifts" => await db.Shifts.AnyAsync(s => s.IsActive, ct),
            "production-plans" => await db.ProductionPlans.AnyAsync(ct),
            "shipment-judges" => await HasActiveUserInAsync(MesRoleGroups.QaManage, ct),
            "reconcile-stock" => (await db.Stocktakes.AsNoTracking()
                .Where(s => s.Status == StocktakeStatus.Finalized && s.FinalizedAt != null)
                .Select(s => s.FinalizedAt!.Value).ToListAsync(ct)).Any(at => at >= stockAddedAt),

            "first-receiving" => await db.InventoryTransactions.AnyAsync(t => t.Type == InventoryTransactionType.Receipt, ct),
            "first-order" => await Orders.AnyAsync(ct),
            "first-expansion" => await Orders.AnyAsync(o => o.ReleasedAt != null, ct),
            "first-dispatch" => await db.WorkOrderStatusHistories
                .AnyAsync(h => h.Source == WorkOrderStatusChangeSource.Dispatch, ct),
            "first-completion" => await Orders.AnyAsync(o => o.Status == ManufacturingOrderStatus.Completed, ct),
            "first-inspection" => await db.InspectionOrders.AnyAsync(o => o.JudgedAt != null, ct),
            "first-shipment-judgment" => await db.ShipmentJudgments.AnyAsync(j => j.ApprovedAt != null, ct),
            "first-shipping" => await db.ShippingOrders.AnyAsync(o => o.Status == ShippingOrderStatus.Completed, ct),
            "first-transfer" => await db.TransferOrders.AnyAsync(o => o.Status == TransferOrderStatus.Completed, ct),
            "first-work-time" => await db.WorkTimeRecords.AnyAsync(ct),
            "first-tool-usage" => await db.ToolUsages.AnyAsync(ct),
            "first-maintenance" => await db.MaintenanceRecords.AnyAsync(ct),
            // 定義に手順を足して判定を書き忘れたとき。テストが全手順を通して見つける
            _ => throw new InvalidOperationException($"手順 '{stepKey}' の完了の条件がありません。"),
        };

    private Task<OnboardingCheckResult> CheckAsync(string checkKey, CancellationToken ct)
    {
        // OnboardingCatalog の「確認」はキーの定数を持たないので、定義の側の値と比べる
        if (checkKey == OnboardingCatalog.ProductsWithoutRouting.Key)
        {
            return ProductsAsync(checkKey, ProducedProducts.Where(p => !db.Routings.Any(r => r.ProductId == p.Id)), ct);
        }
        if (checkKey == OnboardingCatalog.ProductsWithoutBom.Key)
        {
            return ProductsAsync(checkKey, ProducedProducts.Where(p => !db.BomItems.Any(b => b.ParentProductId == p.Id)), ct);
        }
        if (checkKey == OnboardingCatalog.ProductsWithoutFinalInspection.Key)
        {
            var inspected = InspectionItemPolicy.ProductsWithCriteria(db.InspectionItems, InspectionType.FinalProduct);
            return ProductsAsync(checkKey,
                ProducedProducts.Where(p => p.Type == ProductType.Product && !inspected.Contains(p.Id)), ct);
        }
        if (checkKey == OnboardingCatalog.ProcessesWithoutQualifiedUser.Key)
        {
            return ProcessesWithoutQualifiedUserAsync(ProducedProducts, ct);
        }
        if (checkKey == OnboardingCatalog.MaterialsWithUnknownSequence.Key)
        {
            return MaterialsWithUnknownSequenceAsync(ProducedProducts, ct);
        }
        if (checkKey == OnboardingCatalog.OnlyAdministrators.Key)
        {
            return OnlyAdministratorsAsync(checkKey, ct);
        }
        if (checkKey == OnboardingCatalog.OrdersAwaitingApproval.Key)
        {
            return OrdersAsync(checkKey, ManufacturingOrderStatus.Draft, ct);
        }
        if (checkKey == OnboardingCatalog.OrdersAwaitingExpansion.Key)
        {
            return OrdersAsync(checkKey, ManufacturingOrderStatus.Approved, ct);
        }
        if (checkKey == OnboardingCatalog.WorkOrdersNotStarted.Key)
        {
            return WorkOrdersAsync(checkKey, [WorkOrderStatus.Created, WorkOrderStatus.Dispatched], ct);
        }
        if (checkKey == OnboardingCatalog.WorkOrdersInProgress.Key)
        {
            return WorkOrdersAsync(checkKey, [WorkOrderStatus.Started], ct);
        }
        if (checkKey == OnboardingCatalog.WorkOrdersAwaitingApproval.Key)
        {
            return WorkOrdersAsync(checkKey, [WorkOrderStatus.Completed], ct);
        }
        throw new InvalidOperationException($"「確認」'{checkKey}' の条件がありません。");
    }

    private static async Task<OnboardingCheckResult> ProductsAsync(
        string checkKey, IQueryable<Product> products, CancellationToken ct) =>
        new(checkKey, await products.CountAsync(ct),
            await products.OrderBy(p => p.Code).Take(MaxCheckItems)
                .Select(p => new OnboardingCheckItem(p.Code, p.Name, null)).ToListAsync(ct));

    private async Task<OnboardingCheckResult> OrdersAsync(
        string checkKey, ManufacturingOrderStatus status, CancellationToken ct)
    {
        var orders = db.ManufacturingOrders.AsNoTracking().Where(o => o.Status == status);
        return new OnboardingCheckResult(checkKey, await orders.CountAsync(ct),
            await orders.OrderBy(o => o.OrderNo).Take(MaxCheckItems)
                .Select(o => new OnboardingCheckItem(o.OrderNo, o.Product!.Name, null)).ToListAsync(ct));
    }

    private async Task<OnboardingCheckResult> WorkOrdersAsync(
        string checkKey, WorkOrderStatus[] statuses, CancellationToken ct)
    {
        var workOrders = db.WorkOrders.AsNoTracking().Where(w => statuses.Contains(w.Status)
            && w.ManufacturingOrder!.Status == ManufacturingOrderStatus.Released);
        return new OnboardingCheckResult(checkKey, await workOrders.CountAsync(ct),
            await workOrders.OrderBy(w => w.WorkOrderNo).Take(MaxCheckItems)
                .Select(w => new OnboardingCheckItem(w.WorkOrderNo, w.Process!.Name, w.ManufacturingOrder!.OrderNo))
                .ToListAsync(ct));
    }

    /// <summary>工程展開で断られる部材。工順がまだ無い品目は「工順の無い製品・半製品」で挙がるので、ここでは挙げない</summary>
    private async Task<OnboardingCheckResult> MaterialsWithUnknownSequenceAsync(
        IQueryable<Product> products, CancellationToken ct)
    {
        var checkKey = OnboardingCatalog.MaterialsWithUnknownSequence.Key;
        var sequences = (await db.Routings.AsNoTracking()
                .Where(r => products.Any(p => p.Id == r.ProductId))
                .Select(r => new { r.ProductId, r.Sequence }).ToListAsync(ct))
            .GroupBy(r => r.ProductId)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Sequence).ToHashSet());
        var lines = await db.BomItems.AsNoTracking()
            .Where(b => b.RoutingSequence != null && products.Any(p => p.Id == b.ParentProductId))
            .Select(b => new
            {
                b.ParentProductId,
                b.RoutingSequence,
                b.ChildProduct!.Code,
                b.ChildProduct.Name,
                ParentCode = b.ParentProduct!.Code,
            })
            .ToListAsync(ct);
        return ToResult(checkKey, lines
            .Where(b => sequences.TryGetValue(b.ParentProductId, out var known)
                        && ProductStructurePolicy.IsUnknownConsumptionSequence(b.RoutingSequence, known))
            .Select(b => new OnboardingCheckItem(b.Code, b.Name, b.ParentCode)));
    }

    /// <summary>必要スキルを満たす有効な利用者が1人もいない工程（着手で必ず断られる）</summary>
    private async Task<OnboardingCheckResult> ProcessesWithoutQualifiedUserAsync(
        IQueryable<Product> products, CancellationToken ct)
    {
        var checkKey = OnboardingCatalog.ProcessesWithoutQualifiedUser.Key;
        var required = await db.Routings.AsNoTracking()
            .Where(r => r.RequiredSkillId != null && products.Any(p => p.Id == r.ProductId))
            .Select(r => new { SkillId = r.RequiredSkillId!.Value, r.Process!.Code, r.Process.Name })
            .Distinct()
            .ToListAsync(ct);
        if (required.Count == 0)
        {
            return ToResult(checkKey, []);
        }
        var skillIds = required.Select(r => r.SkillId).Distinct().ToList();
        var skills = await db.Skills.AsNoTracking().Where(s => skillIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);
        var held = await db.UserSkills.AsNoTracking().Include(s => s.User)
            .Where(s => skillIds.Contains(s.SkillId) && s.User!.IsActive).ToListAsync(ct);
        var today = businessDate.Today;
        var qualified = held
            .Where(s => SkillQualificationPolicy.Check(s.User!.DisplayName, skills[s.SkillId], s, today) is null)
            .Select(s => s.SkillId).ToHashSet();
        return ToResult(checkKey, required.Where(r => !qualified.Contains(r.SkillId))
            .Select(r => new OnboardingCheckItem(r.Code, r.Name, skills[r.SkillId].Code)));
    }

    /// <summary>有効な利用者がシステム管理者だけか。人の名前は挙げず、管理者の人数だけを返す</summary>
    private async Task<OnboardingCheckResult> OnlyAdministratorsAsync(string checkKey, CancellationToken ct)
    {
        var active = await db.Users.CountAsync(u => u.IsActive, ct);
        var administrators = await ActiveUsersIn(MesRoles.SystemAdmin).CountAsync(ct);
        return new OnboardingCheckResult(checkKey, active == administrators ? administrators : 0, []);
    }

    private Task<bool> HasActiveUserInAsync(string roleGroup, CancellationToken ct) =>
        ActiveUsersIn(roleGroup.Split(',')).AnyAsync(ct);

    private IQueryable<AppUser> ActiveUsersIn(params string[] roles) =>
        db.Users.AsNoTracking().Where(u => u.IsActive && db.UserRoles.Any(ur => ur.UserId == u.Id
            && db.Roles.Any(r => r.Id == ur.RoleId && roles.Contains(r.Name!))));

    // ---- 使い方 ----

    /// <summary>
    /// 品目の工順・部材・検査基準の名前（使い方の手順に入れる値）。有効な製品・半製品でなければ null。
    /// 品目を省くと、工順のある品目を優先してコード順の最初を選ぶ
    /// </summary>
    public async Task<OnboardingUsageResponse?> GetUsageAsync(int? productId, CancellationToken ct)
    {
        var features = (await GetSelectionAsync(ct)).Features;
        if (features.Count == 0)
        {
            features = [OnboardingCatalog.Base];
        }
        var usesMaterials = features.Contains(OnboardingCatalog.Materials);
        var usesInspection = features.Contains(OnboardingCatalog.Inspection);

        var products = productId is { } id
            ? ProducedProducts.Where(p => p.Id == id)
            : ProducedProducts.OrderBy(p => db.Routings.Any(r => r.ProductId == p.Id) ? 0 : 1).ThenBy(p => p.Code);
        var product = await products
            .Select(p => new OnboardingUsageProduct(p.Id, p.Code, p.Name, p.Unit, p.Type)).FirstOrDefaultAsync(ct);
        if (product is null)
        {
            return productId is not null
                ? null
                : new OnboardingUsageResponse(features, null, [], [], [], approvalSettings.AutoApprove,
                    [new OnboardingUsageGap("products", null)]);
        }

        var routing = await db.Routings.AsNoTracking().AsSplitQuery()
            .Include(r => r.Process).Include(r => r.RequiredSkill).Include(r => r.WorkProcedure).Include(r => r.Checklist)
            .Include(r => r.Equipment).Include(r => r.EquipmentCandidates).ThenInclude(e => e.Equipment)
            .Include(r => r.ControlItemLinks).ThenInclude(l => l.ControlItem)
            .Where(r => r.ProductId == product.Id).OrderBy(r => r.Sequence).ToListAsync(ct);

        var processes = new List<OnboardingUsageProcess>();
        foreach (var step in routing)
        {
            processes.Add(new OnboardingUsageProcess(step.Sequence, step.Process!.Code, step.Process.Name,
                step.RequiredSkill?.Name, step.WorkProcedure?.Title, step.Checklist?.Name,
                [.. step.EquipmentCandidates.Select(e => e.Equipment!).Append(step.Equipment)
                    .Where(e => e is { IsActive: true }).DistinctBy(e => e!.Id)
                    .OrderBy(e => e!.AssetNo, StringComparer.Ordinal).Select(e => e!.Name)],
                usesInspection
                    ? [.. step.ControlItemLinks.Select(l => l.ControlItem!)
                        .OrderBy(c => c.Code, StringComparer.Ordinal).Select(c => c.Name)]
                    : [],
                usesInspection
                    ? await InspectionItemNamesAsync(InspectionType.InProcess, product.Id, step.ProcessId, ct)
                    : []));
        }

        var materials = new List<OnboardingUsageMaterial>();
        if (usesMaterials)
        {
            var finalSequence = routing.LastOrDefault()?.Sequence;
            foreach (var line in await db.BomItems.AsNoTracking().Include(b => b.ChildProduct)
                         .Where(b => b.ParentProductId == product.Id).OrderBy(b => b.ChildProduct!.Code).ToListAsync(ct))
            {
                var child = line.ChildProduct!;
                materials.Add(new OnboardingUsageMaterial(child.Code, child.Name, child.Unit, child.Type, line.QuantityPer,
                    line.IsAlternative, line.RoutingSequence ?? finalSequence,
                    usesInspection ? await InspectionItemNamesAsync(InspectionType.Receiving, child.Id, null, ct) : []));
            }
        }

        var finalInspection = usesInspection
            ? await InspectionItemNamesAsync(InspectionType.FinalProduct, product.Id, null, ct)
            : [];
        return new OnboardingUsageResponse(features, product, processes, materials, finalInspection,
            approvalSettings.AutoApprove,
            await UsageGapsAsync(product, routing.Count > 0, usesMaterials, materials.Count > 0,
                usesInspection, finalInspection.Count > 0, ct));
    }

    /// <summary>この品目に足りないもの。導入の手順の順に並べる</summary>
    private async Task<List<OnboardingUsageGap>> UsageGapsAsync(OnboardingUsageProduct product, bool hasRouting,
        bool usesMaterials, bool hasBom, bool usesInspection, bool hasFinalInspection, CancellationToken ct)
    {
        var target = ProducedProducts.Where(p => p.Id == product.Id);
        var gaps = new List<OnboardingUsageGap>();
        if (!hasRouting)
        {
            gaps.Add(new OnboardingUsageGap("routing", null));
        }
        else if (await ProcessesWithoutQualifiedUserAsync(target, ct) is { Total: > 0 } unqualified)
        {
            gaps.Add(new OnboardingUsageGap("routing", unqualified));
        }
        if (usesMaterials && !hasBom)
        {
            gaps.Add(new OnboardingUsageGap("bom", null));
        }
        // MBOM のずれは、材料の機能を選んでいなくても工程展開で断られる
        else if (await MaterialsWithUnknownSequenceAsync(target, ct) is { Total: > 0 } unknown)
        {
            gaps.Add(new OnboardingUsageGap("bom", unknown));
        }
        if (!await db.Locations.AnyAsync(l => l.IsActive, ct))
        {
            gaps.Add(new OnboardingUsageGap("locations", null));
        }
        // 「確認」と同じく、完成品検査の基準を求めるのは製品だけ
        if (usesInspection && !hasFinalInspection && product.Type == ProductType.Product)
        {
            gaps.Add(new OnboardingUsageGap("inspection-items", null));
        }
        return gaps;
    }

    /// <summary>検査指示を発行したときに選ばれる基準の名前（発行と同じ Policy で選ぶ）</summary>
    private Task<List<string>> InspectionItemNamesAsync(
        InspectionType type, int productId, int? processId, CancellationToken ct) =>
        db.InspectionItems.AsNoTracking().Where(InspectionItemPolicy.Applicable(type, productId, processId))
            .OrderBy(i => i.Code).Select(i => i.Name).ToListAsync(ct);

    private static OnboardingCheckResult ToResult(string checkKey, IEnumerable<OnboardingCheckItem> items)
    {
        var sorted = items.OrderBy(i => i.Code, StringComparer.Ordinal)
            .ThenBy(i => i.RelatedCode, StringComparer.Ordinal).ToList();
        return new OnboardingCheckResult(checkKey, sorted.Count, [.. sorted.Take(MaxCheckItems)]);
    }
}
